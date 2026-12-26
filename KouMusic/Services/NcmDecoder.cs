using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace KouMusic.Services;

public sealed class NcmMetadata
{
    public long MusicId { get; set; }
    public string Title { get; set; } = "";
    public string Artists { get; set; } = "";
    public string Album { get; set; } = "";
    public string CoverUrl { get; set; } = "";
    public byte[]? CoverData { get; set; }
}

public sealed record NcmDecodeResult(string OutputPath, string Format, NcmMetadata Metadata);

public static class NcmDecoder
{
    private static readonly byte[] Magic = [0x43, 0x54, 0x45, 0x4e, 0x46, 0x44, 0x41, 0x4d];
    private static readonly byte[] CoreKey = [0x68, 0x7a, 0x48, 0x52, 0x41, 0x6d, 0x73, 0x6f, 0x35, 0x6b, 0x49, 0x6e, 0x62, 0x61, 0x78, 0x57];
    private static readonly byte[] MetaKey = [0x23, 0x31, 0x34, 0x6c, 0x6a, 0x6b, 0x5f, 0x21, 0x5c, 0x5d, 0x26, 0x30, 0x55, 0x3c, 0x27, 0x28];

    public static bool IsNcm(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            Span<byte> header = stackalloc byte[8];
            return stream.ReadAtLeast(header, 8, false) == 8 && header.SequenceEqual(Magic);
        }
        catch
        {
            return false;
        }
    }

    public static async Task<NcmDecodeResult> DecodeAsync(
        string inputPath,
        string destinationDirectory,
        string? preferredBaseName = null,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        await using var input = new FileStream(inputPath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, true);
        var magic = await ReadExactAsync(input, 8, cancellationToken);
        if (!magic.SequenceEqual(Magic)) throw new InvalidDataException("不是有效的 NCM 文件。");
        input.Seek(2, SeekOrigin.Current);

        var encryptedKey = await ReadBlockAsync(input, cancellationToken);
        for (var i = 0; i < encryptedKey.Length; i++) encryptedKey[i] ^= 0x64;
        var key = DecryptEcb(encryptedKey, CoreKey);
        if (key.Length < 17) throw new InvalidDataException("NCM 密钥数据损坏。");
        var keyBox = BuildKeyBox(key[17..]);

        var encryptedMetadata = await ReadBlockAsync(input, cancellationToken);
        var metadata = DecodeMetadata(encryptedMetadata);
        input.Seek(9, SeekOrigin.Current);

        var coverLengthBytes = await ReadExactAsync(input, 4, cancellationToken);
        var coverLength = BinaryPrimitives.ReadUInt32LittleEndian(coverLengthBytes);
        if (coverLength > 64 * 1024 * 1024) throw new InvalidDataException("NCM 封面数据异常。");
        metadata.CoverData = coverLength > 0
            ? await ReadExactAsync(input, checked((int)coverLength), cancellationToken)
            : null;

        var baseName = preferredBaseName;
        if (string.IsNullOrWhiteSpace(baseName))
            baseName = FileNameSanitizer.Clean(metadata.Title);
        if (string.IsNullOrWhiteSpace(baseName))
            baseName = Path.GetFileNameWithoutExtension(inputPath);

        Directory.CreateDirectory(destinationDirectory);
        var audioStart = input.Position;
        var audioLength = input.Length - audioStart;
        if (audioLength <= 0) throw new InvalidDataException("NCM 文件不包含音轨。");

        var buffer = new byte[128 * 1024];
        var read = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken);
        if (read == 0) throw new InvalidDataException("NCM 音轨为空。");
        DecryptAudioChunk(buffer.AsSpan(0, read), keyBox, 0);
        var format = DetectFormat(buffer.AsSpan(0, read));
        var outputPath = GetAvailablePath(destinationDirectory, baseName, format);
        var output = new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, true);
        try
        {
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            long processed = read;
            long offset = read;
            while ((read = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)) > 0)
            {
                DecryptAudioChunk(buffer.AsSpan(0, read), keyBox, offset);
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                processed += read;
                offset += read;
                progress?.Report(Math.Clamp(processed * 100d / audioLength, 0, 100));
            }
            await output.FlushAsync(cancellationToken);
        }
        catch
        {
            await output.DisposeAsync();
            try { File.Delete(outputPath); } catch { }
            throw;
        }
        await output.DisposeAsync();
        progress?.Report(100);
        return new NcmDecodeResult(outputPath, format, metadata);
    }

    public static string DetectFormat(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 4 && data[..4].SequenceEqual("fLaC"u8)) return "flac";
        if (data.Length >= 4 && data[..4].SequenceEqual("OggS"u8)) return "ogg";
        if (data.Length >= 12 && data[4..8].SequenceEqual("ftyp"u8)) return "m4a";
        return "mp3";
    }

    private static NcmMetadata DecodeMetadata(byte[] encrypted)
    {
        if (encrypted.Length == 0) return new NcmMetadata();
        try
        {
            for (var i = 0; i < encrypted.Length; i++) encrypted[i] ^= 0x63;
            var text = Encoding.UTF8.GetString(encrypted);
            const string prefix = "163 key(Don't modify):";
            if (text.StartsWith(prefix, StringComparison.Ordinal)) text = text[prefix.Length..];
            var decoded = DecryptEcb(Convert.FromBase64String(text), MetaKey);
            var json = Encoding.UTF8.GetString(decoded);
            if (json.StartsWith("music:", StringComparison.Ordinal)) json = json[6..];
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var artists = new List<string>();
            if (root.TryGetProperty("artist", out var artistElement) && artistElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var artist in artistElement.EnumerateArray())
                {
                    if (artist.ValueKind == JsonValueKind.Array && artist.GetArrayLength() > 0)
                        artists.Add(artist[0].GetString() ?? "");
                }
            }
            return new NcmMetadata
            {
                MusicId = root.TryGetProperty("musicId", out var id) && id.TryGetInt64(out var musicId) ? musicId : 0,
                Title = root.TryGetProperty("musicName", out var title) ? title.GetString() ?? "" : "",
                Artists = string.Join(" / ", artists.Where(a => !string.IsNullOrWhiteSpace(a))),
                Album = root.TryGetProperty("album", out var album) ? album.GetString() ?? "" : "",
                CoverUrl = root.TryGetProperty("albumPic", out var cover) ? cover.GetString() ?? "" : ""
            };
        }
        catch
        {
            return new NcmMetadata();
        }
    }

    private static byte[] BuildKeyBox(byte[] key)
    {
        var box = new byte[256];
        for (var i = 0; i < 256; i++) box[i] = (byte)i;
        var lastByte = 0;
        var keyOffset = 0;
        for (var i = 0; i < 256; i++)
        {
            var swap = box[i];
            var j = (swap + lastByte + key[keyOffset]) & 0xff;
            keyOffset = (keyOffset + 1) % key.Length;
            box[i] = box[j];
            box[j] = swap;
            lastByte = j;
        }
        return box;
    }

    private static void DecryptAudioChunk(Span<byte> data, byte[] keyBox, long streamOffset)
    {
        for (var n = 0; n < data.Length; n++)
        {
            var i = (byte)((streamOffset + n + 1) & 0xff);
            var j = (byte)((keyBox[i] + keyBox[(keyBox[i] + i) & 0xff]) & 0xff);
            data[n] ^= keyBox[j];
        }
    }

    private static byte[] DecryptEcb(byte[] data, byte[] key)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.PKCS7;
        using var decryptor = aes.CreateDecryptor();
        return decryptor.TransformFinalBlock(data, 0, data.Length);
    }

    private static async Task<byte[]> ReadBlockAsync(Stream stream, CancellationToken token)
    {
        var length = BinaryPrimitives.ReadUInt32LittleEndian(await ReadExactAsync(stream, 4, token));
        if (length > 16 * 1024 * 1024) throw new InvalidDataException("NCM 数据块异常。");
        return await ReadExactAsync(stream, checked((int)length), token);
    }

    private static async Task<byte[]> ReadExactAsync(Stream stream, int count, CancellationToken token)
    {
        var data = new byte[count];
        await stream.ReadExactlyAsync(data, token);
        return data;
    }

    private static string GetAvailablePath(string directory, string baseName, string extension)
    {
        baseName = FileNameSanitizer.Clean(baseName);
        var path = Path.Combine(directory, baseName + "." + extension);
        var index = 2;
        while (File.Exists(path))
            path = Path.Combine(directory, $"{baseName} ({index++}).{extension}");
        return path;
    }
}

public static class FileNameSanitizer
{
    public static string Clean(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var invalid = Path.GetInvalidFileNameChars();
        var text = new string(value.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim().TrimEnd('.');
        return text.Length > 120 ? text[..120].Trim() : text;
    }
}
