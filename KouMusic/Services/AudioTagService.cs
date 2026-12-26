using System.Buffers.Binary;
using System.IO;
using System.Text;
using KouMusic.Models;
using TagLib.Id3v2;
using TagFile = TagLib.File;

namespace KouMusic.Services;

public sealed class AudioTagService
{
    private const string LyricistField = "LYRICIST";
    private static readonly byte[] PngSignature = [137, 80, 78, 71, 13, 10, 26, 10];

    public AudioTagItem Read(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("音频路径不能为空。", nameof(path));
        using var file = TagFile.Create(path);
        var item = ReadItem(path, file);
        item.IsDirty = false;
        return item;
    }

    public Task<AudioTagItem> ReadAsync(string path, CancellationToken cancellationToken = default) =>
        Task.Run(() => Read(path), cancellationToken);

    public void Save(AudioTagItem item, TagEditorSettings settings)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(settings);
        if (string.IsNullOrWhiteSpace(item.FilePath)) throw new ArgumentException("音频路径不能为空。", nameof(item));
        var path = Path.GetFullPath(item.FilePath);
        if (!File.Exists(path)) throw new FileNotFoundException("找不到音频文件。", path);
        ValidateCover(item.CoverData, settings);

        var directory = Path.GetDirectoryName(path) ?? throw new InvalidOperationException("无法确定音频所在目录。");
        var extension = Path.GetExtension(path);
        var temporaryPath = Path.Combine(directory, $".{Guid.NewGuid():N}{extension}");
        var originalCreationTime = File.GetCreationTime(path);
        var originalLastWriteTime = File.GetLastWriteTime(path);
        var originalLastAccessTime = File.GetLastAccessTime(path);

        // 所有修改先在原目录的临时副本上完成，回读成功后才原子替换源文件。
        File.Copy(path, temporaryPath, false);
        try
        {
            WriteTags(temporaryPath, item, settings);
            VerifySavedFile(temporaryPath, item, settings);
            if (settings.KeepFileTimestamp)
            {
                File.SetCreationTime(temporaryPath, originalCreationTime);
                File.SetLastWriteTime(temporaryPath, originalLastWriteTime);
                File.SetLastAccessTime(temporaryPath, originalLastAccessTime);
            }
            File.Replace(temporaryPath, path, null, true);
            item.FilePath = path;
            item.LastWriteTime = File.GetLastWriteTime(path);
            item.IsDirty = false;
            if (settings.SaveLrcWithTags && !string.IsNullOrWhiteSpace(item.Lyrics))
                SaveLrc(item, settings);
        }
        finally
        {
            TryDelete(temporaryPath);
        }
    }

    public Task SaveAsync(AudioTagItem item, TagEditorSettings settings, CancellationToken cancellationToken = default) =>
        SaveAsync([item], settings, null, cancellationToken);

    public async Task SaveAsync(
        IEnumerable<AudioTagItem> items,
        TagEditorSettings settings,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(settings);
        var list = items.ToArray();
        if (list.Length == 0)
        {
            progress?.Report(100);
            return;
        }

        var errors = new List<Exception>();
        for (var index = 0; index < list.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = list[index] ?? throw new ArgumentException("批量标签列表不能包含空项。", nameof(items));
            try
            {
                await Task.Run(() => Save(item, settings), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception error)
            {
                errors.Add(new InvalidOperationException($"{item.FileName}：{error.Message}", error));
            }
            progress?.Report((index + 1) * 100d / list.Length);
        }

        if (errors.Count > 0) throw new AggregateException("部分音频标签或 LRC 文件保存失败。", errors);
    }

    public void PreserveMissing(string path, string? title, string? artists, string? album, byte[]? cover)
    {
        var item = Read(path);
        var changed = false;
        if (string.IsNullOrWhiteSpace(item.Title) && !string.IsNullOrWhiteSpace(title))
        {
            item.Title = title;
            changed = true;
        }
        if (string.IsNullOrWhiteSpace(item.Artist) && !string.IsNullOrWhiteSpace(artists))
        {
            item.Artist = artists;
            changed = true;
        }
        if (string.IsNullOrWhiteSpace(item.Album) && !string.IsNullOrWhiteSpace(album))
        {
            item.Album = album;
            changed = true;
        }
        if (!item.HasCover && cover is { Length: > 0 })
        {
            item.CoverData = cover.ToArray();
            changed = true;
        }
        if (changed) Save(item, new TagEditorSettings());
    }

    public static void ValidateCover(byte[]? cover, TagEditorSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (cover is not { Length: > 0 }) return;
        if (settings.PictureSizeLimitKB > 0 && cover.LongLength > settings.PictureSizeLimitKB * 1024L)
            throw new InvalidDataException($"封面大小超过 {settings.PictureSizeLimitKB} KB 限制。");

        var image = ReadImageInfo(cover);
        if (image.Width <= 0 || image.Height <= 0) throw new InvalidDataException("封面分辨率无效。");
        var requestedFormat = (settings.PictureFormat ?? "AUTO").Trim().TrimStart('.').ToUpperInvariant();
        if (requestedFormat == "JPG") requestedFormat = "JPEG";
        if (requestedFormat is not ("" or "AUTO" or "ORIGINAL") && !requestedFormat.Equals(image.Format, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"封面实际格式为 {image.Format}，与设置的 {requestedFormat} 不一致；不会自动进行有损转换。");
        if (settings.PictureResolutionLimit > 0 &&
            (image.Width > settings.PictureResolutionLimit || image.Height > settings.PictureResolutionLimit))
            throw new InvalidDataException($"封面分辨率 {image.Width}×{image.Height} 超过 {settings.PictureResolutionLimit} 像素限制；不会自动缩小。");
    }

    private static AudioTagItem ReadItem(string path, TagFile file)
    {
        var id3 = file.GetTag(TagLib.TagTypes.Id3v2, false) as TagLib.Id3v2.Tag;
        var tag = id3 ?? file.Tag;
        var xiph = file.GetTag(TagLib.TagTypes.Xiph, false) as TagLib.Ogg.XiphComment;
        var lyricist = id3 is null ? "" : string.Join(";", id3.GetFrames<UserTextInformationFrame>()
            .Where(frame => LyricistField.Equals(frame.Description, StringComparison.OrdinalIgnoreCase))
            .SelectMany(frame => frame.Text).Where(value => !string.IsNullOrWhiteSpace(value)));
        if (string.IsNullOrWhiteSpace(lyricist) && xiph is not null)
            lyricist = string.Join(";", xiph.GetField(LyricistField).Where(value => !string.IsNullOrWhiteSpace(value)));

        var picture = tag.Pictures?.FirstOrDefault(value => value.Type == TagLib.PictureType.FrontCover)
                      ?? tag.Pictures?.FirstOrDefault();
        var properties = file.Properties;
        return new AudioTagItem
        {
            FilePath = path,
            TagTypes = file.TagTypesOnDisk.ToString(),
            Title = tag.Title ?? "",
            Artist = JoinValues(tag.Performers),
            Album = tag.Album ?? "",
            AlbumArtist = JoinValues(tag.AlbumArtists),
            Composer = JoinValues(tag.Composers),
            Lyricist = lyricist,
            Genre = JoinValues(tag.Genres),
            Comment = tag.Comment ?? "",
            Lyrics = tag.Lyrics ?? "",
            Year = tag.Year,
            Track = tag.Track,
            TrackCount = tag.TrackCount,
            Disc = tag.Disc,
            DiscCount = tag.DiscCount,
            CoverData = picture?.Data?.ToArray(),
            BitsPerSample = properties.BitsPerSample,
            Channels = properties.AudioChannels,
            SampleRate = properties.AudioSampleRate,
            Bitrate = properties.AudioBitrate,
            Duration = properties.Duration,
            LastWriteTime = File.GetLastWriteTime(path)
        };
    }

    private static void WriteTags(string path, AudioTagItem item, TagEditorSettings settings)
    {
        using var file = TagFile.Create(path);
        var id3 = file.GetTag(TagLib.TagTypes.Id3v2, false) as TagLib.Id3v2.Tag;
        var isMp3 = file is TagLib.Mpeg.AudioFile || path.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase);
        var isWave = file is TagLib.Riff.File || path.EndsWith(".wav", StringComparison.OrdinalIgnoreCase);
        if (isMp3 || isWave)
        {
            id3 = file.GetTag(TagLib.TagTypes.Id3v2, true) as TagLib.Id3v2.Tag
                  ?? throw new InvalidDataException("无法创建音频的 ID3v2 标签。");
            id3.Version = settings.Id3Version == 4 ? (byte)4 : (byte)3;
        }

        var tag = id3 ?? file.Tag;
        tag.Title = item.Title ?? "";
        tag.Performers = SplitValues(item.Artist, settings.ArtistSeparator);
        tag.Album = item.Album ?? "";
        tag.AlbumArtists = SplitValues(item.AlbumArtist, settings.ArtistSeparator);
        tag.Composers = SplitValues(item.Composer, settings.ArtistSeparator);
        tag.Genres = SplitValues(item.Genre, settings.ArtistSeparator);
        tag.Year = item.Year;
        tag.Track = item.Track;
        tag.TrackCount = item.TrackCount;
        tag.Disc = item.Disc;
        tag.DiscCount = item.DiscCount;
        tag.Comment = item.Comment ?? "";
        tag.Lyrics = item.Lyrics ?? "";
        tag.Pictures = item.CoverData is { Length: > 0 }
            ? [new TagLib.Picture(new TagLib.ByteVector(item.CoverData))
            {
                Type = TagLib.PictureType.FrontCover,
                Description = "Cover"
            }]
            : [];

        if (id3 is not null)
            WriteId3Lyricist(id3, item.Lyricist ?? "");
        else
        {
            var xiph = file.GetTag(TagLib.TagTypes.Xiph, false) as TagLib.Ogg.XiphComment;
            if (xiph is not null)
            {
                if (string.IsNullOrEmpty(item.Lyricist)) xiph.RemoveField(LyricistField);
                else xiph.SetField(LyricistField, [item.Lyricist]);
            }
        }
        file.Save();
    }

    private static void WriteId3Lyricist(TagLib.Id3v2.Tag tag, string lyricist)
    {
        foreach (var frame in tag.GetFrames<UserTextInformationFrame>()
                     .Where(frame => LyricistField.Equals(frame.Description, StringComparison.OrdinalIgnoreCase)).ToArray())
            tag.RemoveFrame(frame);
        if (!string.IsNullOrEmpty(lyricist))
            tag.AddFrame(new UserTextInformationFrame(LyricistField,
                tag.Version == 4 ? TagLib.StringType.UTF8 : TagLib.StringType.UTF16) { Text = [lyricist] });
    }

    private static void VerifySavedFile(string path, AudioTagItem expected, TagEditorSettings settings)
    {
        if (new FileInfo(path).Length == 0) throw new InvalidDataException("标签保存后的文件为空，已取消替换。");
        using var file = TagFile.Create(path);
        var actual = ReadItem(path, file);
        EnsureEqual(expected.Title ?? "", actual.Title, "标题", path);
        EnsureEqual(expected.Album ?? "", actual.Album, "专辑", path);
        EnsureEqual(expected.Comment ?? "", actual.Comment, "注释", path);
        EnsureEqual(expected.Lyrics ?? "", actual.Lyrics, "歌词", path);
        EnsureValuesEqual(SplitValues(expected.Artist, settings.ArtistSeparator), SplitValues(actual.Artist, "/"), "艺术家", path);
        EnsureValuesEqual(SplitValues(expected.AlbumArtist, settings.ArtistSeparator), SplitValues(actual.AlbumArtist, "/"), "专辑艺术家", path);
        EnsureValuesEqual(SplitValues(expected.Composer, settings.ArtistSeparator), SplitValues(actual.Composer, "/"), "作曲家", path);
        EnsureValuesEqual(SplitValues(expected.Genre, settings.ArtistSeparator), SplitValues(actual.Genre, "/"), "风格", path);
        if (expected.Year != actual.Year || expected.Track != actual.Track || expected.TrackCount != actual.TrackCount ||
            expected.Disc != actual.Disc || expected.DiscCount != actual.DiscCount)
            throw new InvalidDataException($"标签回读校验失败（年份、音轨或碟号）：{path}");

        var supportsCustomLyricist = file.GetTag(TagLib.TagTypes.Id3v2, false) is not null ||
                                     file.GetTag(TagLib.TagTypes.Xiph, false) is not null;
        if (supportsCustomLyricist) EnsureEqual(expected.Lyricist ?? "", actual.Lyricist, "作词家", path);
        if (expected.CoverData is { Length: > 0 })
        {
            if (actual.CoverData is not { Length: > 0 } || !expected.CoverData.AsSpan().SequenceEqual(actual.CoverData))
                throw new InvalidDataException($"封面回读校验失败：{path}");
        }
        else if (actual.HasCover)
            throw new InvalidDataException($"未能清除旧封面，已取消替换：{path}");
    }

    private static void SaveLrc(AudioTagItem item, TagEditorSettings settings)
    {
        var directory = string.IsNullOrWhiteSpace(settings.SaveLrcDirectory)
            ? Path.GetDirectoryName(item.FilePath) ?? ""
            : settings.SaveLrcDirectory;
        if (string.IsNullOrWhiteSpace(directory)) throw new InvalidOperationException("无法确定 LRC 保存目录。");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, Path.GetFileNameWithoutExtension(item.FilePath) + ".lrc");
        File.WriteAllText(path, item.Lyrics, GetLrcEncoding(settings.LrcEncoding));
    }

    private static Encoding GetLrcEncoding(string? name)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var normalized = (name ?? "UTF-8").Trim().ToUpperInvariant();
        return normalized switch
        {
            "" or "UTF-8" or "UTF8" => new UTF8Encoding(false),
            "UTF-8 BOM" or "UTF-8-BOM" or "UTF8-BOM" => new UTF8Encoding(true),
            "UTF-16" or "UNICODE" => Encoding.Unicode,
            "ASCII" => Encoding.ASCII,
            _ => Encoding.GetEncoding(name!)
        };
    }

    private static string[] SplitValues(string? value, string? separator)
    {
        if (string.IsNullOrWhiteSpace(value)) return [];
        if (string.IsNullOrEmpty(separator)) return [value.Trim()];
        return value.Split(separator, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    }

    private static string JoinValues(IEnumerable<string>? values) =>
        values is null ? "" : string.Join("/", values.Where(value => !string.IsNullOrWhiteSpace(value)));

    private static void EnsureEqual(string expected, string actual, string field, string path)
    {
        if (!expected.Equals(actual, StringComparison.Ordinal))
            throw new InvalidDataException($"{field}回读校验失败：{path}");
    }

    private static void EnsureValuesEqual(string[] expected, string[] actual, string field, string path)
    {
        if (!expected.SequenceEqual(actual, StringComparer.Ordinal))
            throw new InvalidDataException($"{field}回读校验失败（预期“{string.Join("/", expected)}”，实际“{string.Join("/", actual)}”）：{path}");
    }

    private static (int Width, int Height, string Format) ReadImageInfo(byte[] data)
    {
        if (data.Length >= 24 && data.AsSpan(0, 8).SequenceEqual(PngSignature))
            return (CheckedDimension(BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(16, 4))),
                CheckedDimension(BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(20, 4))), "PNG");
        if (data.Length >= 10 && data[0] == 0xFF && data[1] == 0xD8)
        {
            var dimensions = ReadJpegDimensions(data);
            return (dimensions.Width, dimensions.Height, "JPEG");
        }
        if (data.Length >= 10 && data.AsSpan(0, 6).SequenceEqual("GIF87a"u8) ||
            data.Length >= 10 && data.AsSpan(0, 6).SequenceEqual("GIF89a"u8))
            return (BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(6, 2)),
                BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(8, 2)), "GIF");
        if (data.Length >= 26 && data[0] == (byte)'B' && data[1] == (byte)'M')
        {
            var height = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(22, 4));
            if (height == int.MinValue) throw new InvalidDataException("封面 BMP 分辨率无效。");
            return (BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(18, 4)), Math.Abs(height), "BMP");
        }
        if (data.Length >= 30 && data.AsSpan(0, 4).SequenceEqual("RIFF"u8) && data.AsSpan(8, 4).SequenceEqual("WEBP"u8))
        {
            var dimensions = ReadWebPDimensions(data);
            return (dimensions.Width, dimensions.Height, "WEBP");
        }
        throw new InvalidDataException("无法识别封面格式，仅支持 JPEG、PNG、GIF、BMP 和 WebP。");
    }

    private static (int Width, int Height) ReadJpegDimensions(byte[] data)
    {
        var offset = 2;
        while (offset + 3 < data.Length)
        {
            while (offset < data.Length && data[offset] != 0xFF) offset++;
            while (offset < data.Length && data[offset] == 0xFF) offset++;
            if (offset >= data.Length) break;
            var marker = data[offset++];
            if (marker is 0xD8 or 0x01 || marker is >= 0xD0 and <= 0xD7) continue;
            if (marker is 0xD9 or 0xDA || offset + 2 > data.Length) break;
            var length = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset, 2));
            if (length < 2 || offset + length > data.Length) break;
            if (marker is 0xC0 or 0xC1 or 0xC2 or 0xC3 or 0xC5 or 0xC6 or 0xC7 or
                0xC9 or 0xCA or 0xCB or 0xCD or 0xCE or 0xCF)
            {
                if (length < 7) break;
                return (BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset + 5, 2)),
                    BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset + 3, 2)));
            }
            offset += length;
        }
        throw new InvalidDataException("无法读取 JPEG 封面分辨率。");
    }

    private static (int Width, int Height) ReadWebPDimensions(byte[] data)
    {
        var offset = 12;
        while (offset + 8 <= data.Length)
        {
            var fourCc = data.AsSpan(offset, 4);
            var length = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset + 4, 4)));
            var payload = offset + 8;
            if (length < 0 || payload + length > data.Length) break;
            if (fourCc.SequenceEqual("VP8X"u8) && length >= 10)
                return (1 + ReadUInt24LittleEndian(data.AsSpan(payload + 4, 3)),
                    1 + ReadUInt24LittleEndian(data.AsSpan(payload + 7, 3)));
            if (fourCc.SequenceEqual("VP8 "u8) && length >= 10 &&
                data[payload + 3] == 0x9D && data[payload + 4] == 0x01 && data[payload + 5] == 0x2A)
                return (BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(payload + 6, 2)) & 0x3FFF,
                    BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(payload + 8, 2)) & 0x3FFF);
            if (fourCc.SequenceEqual("VP8L"u8) && length >= 5 && data[payload] == 0x2F)
            {
                var b1 = data[payload + 1];
                var b2 = data[payload + 2];
                var b3 = data[payload + 3];
                var b4 = data[payload + 4];
                return (1 + b1 + ((b2 & 0x3F) << 8), 1 + (b2 >> 6) + (b3 << 2) + ((b4 & 0x0F) << 10));
            }
            offset = payload + length + (length & 1);
        }
        throw new InvalidDataException("无法读取 WebP 封面分辨率。");
    }

    private static int ReadUInt24LittleEndian(ReadOnlySpan<byte> data) => data[0] | data[1] << 8 | data[2] << 16;

    private static int CheckedDimension(uint value)
    {
        if (value == 0 || value > int.MaxValue) throw new InvalidDataException("封面分辨率无效。");
        return (int)value;
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
