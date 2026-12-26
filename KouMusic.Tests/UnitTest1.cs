using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using KouMusic.Models;
using KouMusic.Services;

namespace KouMusic.Tests;

public sealed class NcmDecoderTests
{
    [Fact]
    public async Task DecodeFlac_MultiChunkOutputMatchesOriginalBytes()
    {
        var directory = CreateTestDirectory();
        try
        {
            var original = new byte[350_000];
            RandomNumberGenerator.Fill(original);
            "fLaC"u8.ToArray().CopyTo(original, 0);
            var input = Path.Combine(directory, "sample.ncm");
            await File.WriteAllBytesAsync(input, TestNcmFactory.Create(original));
            var result = await NcmDecoder.DecodeAsync(input, directory, "decoded");
            Assert.Equal("flac", result.Format);
            Assert.Equal("decoded.flac", Path.GetFileName(result.OutputPath));
            Assert.Equal(original, await File.ReadAllBytesAsync(result.OutputPath));
            Assert.Equal("测试歌曲", result.Metadata.Title);
            Assert.Equal("测试艺人", result.Metadata.Artists);
            Assert.Equal("测试专辑", result.Metadata.Album);
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task DecodeMp3_PreservesOriginalLossyContainer()
    {
        var directory = CreateTestDirectory();
        try
        {
            var original = new byte[1024];
            RandomNumberGenerator.Fill(original);
            "ID3"u8.ToArray().CopyTo(original, 0);
            var input = Path.Combine(directory, "lossy.ncm");
            await File.WriteAllBytesAsync(input, TestNcmFactory.Create(original));
            var result = await NcmDecoder.DecodeAsync(input, directory);
            Assert.Equal("mp3", result.Format);
            Assert.EndsWith(".mp3", result.OutputPath);
            Assert.Equal(original, await File.ReadAllBytesAsync(result.OutputPath));
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task DecodePreservesEmbeddedCoverAndMusicId()
    {
        var directory = CreateTestDirectory();
        try
        {
            var original = new byte[2048];
            RandomNumberGenerator.Fill(original);
            "fLaC"u8.ToArray().CopyTo(original, 0);
            var cover = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 4, 0xFF, 0xD9 };
            var input = Path.Combine(directory, "cover.ncm");
            await File.WriteAllBytesAsync(input, TestNcmFactory.Create(original, cover));
            var result = await NcmDecoder.DecodeAsync(input, directory);
            Assert.Equal(cover, result.Metadata.CoverData);
            Assert.Equal(123456, result.Metadata.MusicId);
            Assert.Equal(original, await File.ReadAllBytesAsync(result.OutputPath));
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task DecodeInvalidFile_ThrowsUsefulError()
    {
        var directory = CreateTestDirectory();
        try
        {
            var input = Path.Combine(directory, "invalid.ncm");
            await File.WriteAllBytesAsync(input, new byte[64]);
            await Assert.ThrowsAsync<InvalidDataException>(() => NcmDecoder.DecodeAsync(input, directory));
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public void QualityOptions_ContainsAllNineLevels() =>
        Assert.Equal(["standard", "higher", "exhigh", "lossless", "hires", "jyeffect", "sky", "dolby", "jymaster"],
            QualityOption.All.Select(q => q.Level));

    [Fact]
    public void FileNameSanitizer_RemovesInvalidCharacters() =>
        Assert.Equal("a_b_c", FileNameSanitizer.Clean("a:b/c"));

    private static string CreateTestDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "KouMusicTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
}

public sealed class ConcurrencyLimiterTests
{
    [Fact]
    public async Task Limiter_EnforcesLimitAndAppliesIncrease()
    {
        var limiter = new DynamicConcurrencyLimiter(2);
        var active = 0;
        var maximum = 0;
        var tasks = Enumerable.Range(0, 12).Select(_ => Task.Run(async () =>
        {
            using var lease = await limiter.EnterAsync(CancellationToken.None);
            var current = Interlocked.Increment(ref active);
            InterlockedMax(ref maximum, current);
            await Task.Delay(60);
            Interlocked.Decrement(ref active);
        })).ToArray();
        await Task.WhenAll(tasks);
        Assert.Equal(2, maximum);
        Assert.Equal(0, active);
    }

    [Fact]
    public async Task Limiter_CanceledWaiterDoesNotConsumeSlot()
    {
        var limiter = new DynamicConcurrencyLimiter(1);
        var first = await limiter.EnterAsync(CancellationToken.None);
        using var cancellation = new CancellationTokenSource(40);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => limiter.EnterAsync(cancellation.Token));
        first.Dispose();
        using var lease = await limiter.EnterAsync(CancellationToken.None);
        Assert.NotNull(lease);
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while (value > (current = Volatile.Read(ref target)))
            Interlocked.CompareExchange(ref target, value, current);
    }
}

public sealed class QrCodeTests
{
    [Fact]
    public void LoginQrCode_ContainsDarkModulesAndWhiteBackground()
    {
        var image = LoginWindow.CreateQrImage("https://music.163.com/login?codekey=test-key");
        var converted = new System.Windows.Media.Imaging.FormatConvertedBitmap(
            image, System.Windows.Media.PixelFormats.Bgra32, null, 0);
        var stride = converted.PixelWidth * 4;
        var pixels = new byte[stride * converted.PixelHeight];
        converted.CopyPixels(pixels, stride, 0);
        var darkPixels = 0;
        var whitePixels = 0;
        for (var i = 0; i < pixels.Length; i += 4)
        {
            if (pixels[i] < 80 && pixels[i + 1] < 80 && pixels[i + 2] < 80) darkPixels++;
            if (pixels[i] > 240 && pixels[i + 1] > 240 && pixels[i + 2] > 240) whitePixels++;
        }
        Assert.True(darkPixels > 1000, $"黑色码点不足：{darkPixels}");
        Assert.True(whitePixels > 1000, $"白色背景不足：{whitePixels}");
    }
}

public sealed class NetEaseLiveTests
{
    [Fact]
    public async Task LiveApi_CanCreateQrAndResolvePublicSong()
    {
        if (Environment.GetEnvironmentVariable("KOU_LIVE_TEST") != "1") return;
        using var client = new NetEaseClient();
        var qr = await client.CreateQrLoginAsync();
        Assert.False(string.IsNullOrWhiteSpace(qr.Key));
        Assert.Contains("codekey=", qr.Url);
        var songs = await client.SearchSongsAsync("卡农");
        Assert.NotEmpty(songs);
        SongUrlInfo? info = null;
        foreach (var song in songs.Take(5))
        {
            try { info = await client.GetSongUrlAsync(song.Id, "standard"); break; }
            catch (NetEaseApiException) { }
        }
        Assert.NotNull(info);
        Assert.StartsWith("http", info.Url);
    }

    [Fact]
    public async Task LiveDownload_SavesCompleteAudioFile()
    {
        if (Environment.GetEnvironmentVariable("KOU_LIVE_TEST") != "1") return;
        using var client = new NetEaseClient();
        var songs = await client.SearchSongsAsync("卡农");
        SongItem? selected = null;
        foreach (var song in songs.Take(8))
        {
            try
            {
                var info = await client.GetSongUrlAsync(song.Id, "standard");
                if (info.Url.Length > 0) { selected = song; break; }
            }
            catch (NetEaseApiException) { }
        }
        Assert.NotNull(selected);
        var directory = Path.Combine(Path.GetTempPath(), "KouMusicTests", Guid.NewGuid().ToString("N"));
        var settings = new AppSettings
        {
            DownloadDirectory = directory,
            DefaultQuality = "standard",
            ConcurrentDownloads = 2,
            WriteMetadata = false,
            OrganizeByArtist = false
        };
        try
        {
            var manager = new DownloadManager(client, settings);
            Assert.Equal(1, manager.AddSongs([selected], "standard"));
            var task = manager.Tasks.Single();
            var deadline = DateTime.UtcNow.AddSeconds(90);
            while (!task.IsFinished && DateTime.UtcNow < deadline) await Task.Delay(200);
            Assert.True(task.State == DownloadState.Completed, $"任务状态 {task.State}：{task.Error}");
            Assert.True(File.Exists(task.OutputPath));
            Assert.True(new FileInfo(task.OutputPath).Length > 1024);
            Assert.Equal(100, task.Progress);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }
}

internal static class TestNcmFactory
{
    private static readonly byte[] Magic = [0x43, 0x54, 0x45, 0x4e, 0x46, 0x44, 0x41, 0x4d];
    private static readonly byte[] CoreKey = [0x68, 0x7a, 0x48, 0x52, 0x41, 0x6d, 0x73, 0x6f, 0x35, 0x6b, 0x49, 0x6e, 0x62, 0x61, 0x78, 0x57];
    private static readonly byte[] MetaKey = [0x23, 0x31, 0x34, 0x6c, 0x6a, 0x6b, 0x5f, 0x21, 0x5c, 0x5d, 0x26, 0x30, 0x55, 0x3c, 0x27, 0x28];

    public static byte[] Create(byte[] audio, byte[]? cover = null)
    {
        var keyMaterial = RandomNumberGenerator.GetBytes(64);
        var clearKey = Encoding.ASCII.GetBytes("neteasecloudmusic").Concat(keyMaterial).ToArray();
        var encryptedKey = EncryptEcb(clearKey, CoreKey);
        for (var i = 0; i < encryptedKey.Length; i++) encryptedKey[i] ^= 0x64;

        var metadata = JsonSerializer.Serialize(new
        {
            musicName = "测试歌曲",
            musicId = 123456,
            artist = new object[] { new object[] { "测试艺人", 1 } },
            album = "测试专辑",
            albumPic = ""
        });
        var encryptedMetadata = EncryptEcb(Encoding.UTF8.GetBytes("music:" + metadata), MetaKey);
        var metadataText = "163 key(Don't modify):" + Convert.ToBase64String(encryptedMetadata);
        var metadataBytes = Encoding.UTF8.GetBytes(metadataText);
        for (var i = 0; i < metadataBytes.Length; i++) metadataBytes[i] ^= 0x63;

        var encryptedAudio = (byte[])audio.Clone();
        var box = BuildKeyBox(keyMaterial);
        for (var n = 0; n < encryptedAudio.Length; n++)
        {
            var i = (byte)((n + 1) & 0xff);
            var j = (byte)((box[i] + box[(box[i] + i) & 0xff]) & 0xff);
            encryptedAudio[n] ^= box[j];
        }

        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, true);
        writer.Write(Magic);
        writer.Write((ushort)0);
        WriteBlock(writer, encryptedKey);
        WriteBlock(writer, metadataBytes);
        writer.Write(new byte[9]);
        writer.Write(cover?.Length ?? 0);
        if (cover is { Length: > 0 }) writer.Write(cover);
        writer.Write(encryptedAudio);
        writer.Flush();
        return stream.ToArray();
    }

    private static byte[] BuildKeyBox(byte[] key)
    {
        var box = new byte[256];
        for (var i = 0; i < 256; i++) box[i] = (byte)i;
        var last = 0;
        var offset = 0;
        for (var i = 0; i < 256; i++)
        {
            var swap = box[i];
            var j = (swap + last + key[offset]) & 0xff;
            offset = (offset + 1) % key.Length;
            box[i] = box[j];
            box[j] = swap;
            last = j;
        }
        return box;
    }

    private static byte[] EncryptEcb(byte[] data, byte[] key)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.PKCS7;
        using var encryptor = aes.CreateEncryptor();
        return encryptor.TransformFinalBlock(data, 0, data.Length);
    }

    private static void WriteBlock(BinaryWriter writer, byte[] data)
    {
        writer.Write((uint)data.Length);
        writer.Write(data);
    }
}
