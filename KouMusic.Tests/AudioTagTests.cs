using System.Diagnostics;
using System.IO;
using System.Text;
using KouMusic.Models;
using KouMusic.Services;

namespace KouMusic.Tests;

public sealed class AudioTagServiceTests
{
    private static readonly byte[] Cover = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAusB9Y9Z6UcAAAAASUVORK5CYII=");

    [Fact]
    public async Task FlacRoundTrip_PreservesAllSupportedFieldsAndTimestamp()
    {
        var directory = CreateDirectory();
        try
        {
            var path = await CreateAudioAsync(directory, "flac");
            var expected = FullItem(path);
            var timestamp = new DateTime(2020, 2, 3, 4, 5, 6, DateTimeKind.Local);
            File.SetLastWriteTime(path, timestamp);
            var service = new AudioTagService();
            service.Save(expected, new TagEditorSettings { KeepFileTimestamp = true, SaveLrcWithTags = true });
            var actual = service.Read(path);
            AssertFullItem(expected, actual);
            Assert.Equal(timestamp, File.GetLastWriteTime(path), TimeSpan.FromSeconds(1));
            Assert.True(File.Exists(Path.Combine(directory, "sample.lrc")));
            Assert.Contains("测试歌词", File.ReadAllText(Path.Combine(directory, "sample.lrc")));
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task Mp3RoundTrip_UsesRequestedId3VersionAndCustomLyricist()
    {
        var directory = CreateDirectory();
        try
        {
            var path = await CreateAudioAsync(directory, "mp3");
            var expected = FullItem(path);
            var service = new AudioTagService();
            service.Save(expected, new TagEditorSettings { Id3Version = 4 });
            var actual = service.Read(path);
            AssertFullItem(expected, actual);
            using var file = TagLib.File.Create(path);
            var id3 = Assert.IsType<TagLib.Id3v2.Tag>(file.GetTag(TagLib.TagTypes.Id3v2));
            Assert.Equal(4, id3.Version);
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task PreserveMissing_DoesNotReplaceExistingTagsOrCover()
    {
        var directory = CreateDirectory();
        try
        {
            var path = await CreateAudioAsync(directory, "flac");
            var service = new AudioTagService();
            var original = FullItem(path);
            service.Save(original, new TagEditorSettings());
            var otherCover = (byte[])Cover.Clone();
            otherCover[^1] ^= 0x01;
            service.PreserveMissing(path, "新标题", "新艺人", "新专辑", otherCover);
            var actual = service.Read(path);
            AssertFullItem(original, actual);
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task InvalidCover_DoesNotChangeOriginalFile()
    {
        var directory = CreateDirectory();
        try
        {
            var path = await CreateAudioAsync(directory, "flac");
            var before = await File.ReadAllBytesAsync(path);
            var item = FullItem(path);
            item.CoverData = [1, 2, 3, 4];
            var service = new AudioTagService();
            Assert.Throws<InvalidDataException>(() => service.Save(item, new TagEditorSettings()));
            Assert.Equal(before, await File.ReadAllBytesAsync(path));
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public void SnapshotRestore_RestoresAllFieldsAndDirtyState()
    {
        var item = FullItem("C:\\music\\sample.flac");
        item.IsDirty = true;
        var snapshot = item.Snapshot();
        item.Title = "被修改";
        item.CoverData = null;
        item.IsDirty = false;
        item.Restore(snapshot);
        Assert.Equal(snapshot.Title, item.Title);
        Assert.Equal(snapshot.CoverData, item.CoverData);
        Assert.True(item.IsDirty);
    }

    private static AudioTagItem FullItem(string path) => new()
    {
        FilePath = path,
        Title = "完整标题",
        Artist = "艺人甲/艺人乙",
        Album = "完整专辑",
        AlbumArtist = "专辑艺人",
        Composer = "作曲家",
        Lyricist = "作词家",
        Genre = "流行/摇滚",
        Comment = "完整注释",
        Lyrics = "[00:01.000]测试歌词",
        Year = 2026,
        Track = 3,
        TrackCount = 12,
        Disc = 1,
        DiscCount = 2,
        CoverData = Cover.ToArray()
    };

    private static void AssertFullItem(AudioTagItem expected, AudioTagItem actual)
    {
        Assert.Equal(expected.Title, actual.Title);
        Assert.Equal(expected.Artist, actual.Artist);
        Assert.Equal(expected.Album, actual.Album);
        Assert.Equal(expected.AlbumArtist, actual.AlbumArtist);
        Assert.Equal(expected.Composer, actual.Composer);
        Assert.Equal(expected.Lyricist, actual.Lyricist);
        Assert.Equal(expected.Genre, actual.Genre);
        Assert.Equal(expected.Comment, actual.Comment);
        Assert.Equal(expected.Lyrics, actual.Lyrics);
        Assert.Equal(expected.Year, actual.Year);
        Assert.Equal(expected.Track, actual.Track);
        Assert.Equal(expected.TrackCount, actual.TrackCount);
        Assert.Equal(expected.Disc, actual.Disc);
        Assert.Equal(expected.DiscCount, actual.DiscCount);
        Assert.Equal(expected.CoverData, actual.CoverData);
        Assert.False(actual.IsDirty);
    }

    internal static async Task<string> CreateAudioAsync(string directory, string extension)
    {
        var path = Path.Combine(directory, "sample." + extension);
        var startInfo = new ProcessStartInfo(AudioConversionService.FfmpegPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true
        };
        foreach (var argument in new[] { "-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i",
                     "sine=frequency=1000:duration=1", "-c:a", extension == "mp3" ? "libmp3lame" : "flac", path })
            startInfo.ArgumentList.Add(argument);
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("无法启动 FFmpeg 测试生成器。");
        var errors = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, errors);
        Assert.True(new FileInfo(path).Length > 500);
        return path;
    }

    internal static string CreateDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "KouMusicTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
}

public sealed class LyricProcessorTests
{
    [Fact]
    public void Process_CombinesAndNormalizesLyrics()
    {
        var settings = new TagEditorSettings
        {
            LyricFormat = 1,
            LyricConnector = "\n",
            ReformatTimestamps = true,
            RemoveBlankLines = true,
            RemoveHeaderTags = true,
            DownloadTranslation = true
        };
        var result = LyricProcessor.Process("[ar:测试]\r\n[0:1.2]原文\r\n\r\n", "[00:01.20]译文", settings);
        Assert.Equal("[00:01.200]原文\n[00:01.200]译文", result);
    }

    [Fact]
    public void Process_RemovesTimestampsWhenRequested()
    {
        var result = LyricProcessor.Process("[00:01.00]  原文", "", new TagEditorSettings
        {
            LyricFormat = 0,
            ReformatTimestamps = false,
            RemoveTimestamps = true
        });
        Assert.Equal("原文", result);
    }
}

public sealed class TagMatchLiveTests
{
    [Fact]
    public async Task LiveAutoMatch_ReturnsSongCoverAndLyrics()
    {
        if (Environment.GetEnvironmentVariable("KOU_LIVE_TEST") != "1") return;
        using var client = new NetEaseClient();
        var item = new AudioTagItem
        {
            FilePath = Path.Combine(Path.GetTempPath(), "晴天.flac"),
            Title = "晴天",
            Artist = "周杰伦",
            Album = "叶惠美",
            Duration = TimeSpan.FromSeconds(269)
        };
        var result = await TagMatchService.FindAsync(client, item, new TagEditorSettings(), true, true);
        Assert.NotNull(result);
        Assert.True(result.Song.Id > 0);
        Assert.Equal("晴天", result.Song.Name);
        Assert.Contains("周杰伦", result.Song.Artists);
        Assert.False(string.IsNullOrWhiteSpace(result.Lyrics.Original));
    }
}

public sealed class AudioConversionTests
{
    [Fact]
    public async Task ConvertToWav_CreatesValidAudioAndKeepsSource()
    {
        var directory = AudioTagServiceTests.CreateDirectory();
        try
        {
            var source = await AudioTagServiceTests.CreateAudioAsync(directory, "flac");
            var before = await File.ReadAllBytesAsync(source);
            var service = new AudioConversionService();
            var progress = new List<double>();
            var result = await service.ConvertAsync(source, directory, "converted", "Wav", new Progress<double>(progress.Add));
            Assert.True(result.Converted);
            Assert.Equal("wav", result.Format);
            Assert.True(File.Exists(result.OutputPath));
            Assert.Equal(before, await File.ReadAllBytesAsync(source));
            using var file = TagLib.File.Create(result.OutputPath);
            Assert.InRange(file.Properties.Duration.TotalSeconds, 0.8, 1.3);
            Assert.Equal(100, progress[^1]);
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task LocalNcmEndToEnd_DecodesConvertsAndTransfersEmbeddedMetadata()
    {
        var directory = AudioTagServiceTests.CreateDirectory();
        try
        {
            var sourceAudio = await AudioTagServiceTests.CreateAudioAsync(directory, "flac");
            var ncmPath = Path.Combine(directory, "encrypted.ncm");
            var cover = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAusB9Y9Z6UcAAAAASUVORK5CYII=");
            await File.WriteAllBytesAsync(ncmPath, TestNcmFactory.Create(await File.ReadAllBytesAsync(sourceAudio), cover));
            var settings = new AppSettings { DownloadDirectory = directory, WriteMetadata = true, ConcurrentDownloads = 1 };
            using var client = new NetEaseClient();
            var manager = new DownloadManager(client, settings);
            Assert.Equal(1, manager.AddNcmFiles([ncmPath], "Wav"));
            var task = manager.Tasks.Single();
            var deadline = DateTime.UtcNow.AddSeconds(45);
            while (!task.IsFinished && DateTime.UtcNow < deadline) await Task.Delay(100);
            Assert.True(task.State == DownloadState.Completed, $"状态 {task.State}：{task.Error}");
            Assert.EndsWith(".wav", task.OutputPath);
            Assert.True(File.Exists(ncmPath));
            var output = new AudioTagService().Read(task.OutputPath);
            Assert.Equal("测试歌曲", output.Title);
            Assert.Equal("测试艺人", output.Artist);
            Assert.Equal("测试专辑", output.Album);
            Assert.Equal(cover, output.CoverData);
        }
        finally { Directory.Delete(directory, true); }
    }
}
