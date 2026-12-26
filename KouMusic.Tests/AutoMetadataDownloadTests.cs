using System.IO;
using KouMusic.Models;
using KouMusic.Services;
using Xunit;
using Xunit.Abstractions;

namespace KouMusic.Tests;

public sealed class AutoMetadataDownloadTests
{
    private readonly ITestOutputHelper _output;

    public AutoMetadataDownloadTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public async Task BatchAlbumDownload_CompletesTagsCoverAndLyrics()
    {
        if (Environment.GetEnvironmentVariable("KOU_LIVE_TEST") != "1") return;
        using var client = new NetEaseClient();
        var artists = await client.SearchArtistsAsync("ああああ");
        var artist = artists.First(item => item.Name == "ああああ");
        var albums = await client.GetAllArtistAlbumsAsync(artist.Id, null);
        var album = albums.First(item => item.Size is > 2 and < 6);
        var detail = await client.GetAlbumDetailAsync(album.Id);
        var songs = detail.Songs.Take(2).ToList();
        Assert.NotEmpty(songs);

        var directory = Path.Combine(Path.GetTempPath(), "KouMusicTests", "album-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var settings = new AppSettings
            {
                DownloadDirectory = directory,
                WriteMetadata = true,
                WriteLyrics = true,
                ConcurrentDownloads = 2
            };
            var manager = new DownloadManager(client, settings);
            var added = manager.AddSongs(songs, "standard");
            Assert.Equal(songs.Count, added);
            var deadline = DateTime.UtcNow.AddMinutes(3);
            while (manager.Tasks.Any(task => !task.IsFinished) && DateTime.UtcNow < deadline)
                await Task.Delay(300);
            foreach (var task in manager.Tasks)
                _output.WriteLine($"{task.Song.Name} => {task.State} {task.OutputPath} {task.Error}");
            Assert.All(manager.Tasks, task => Assert.True(task.State == DownloadState.Completed,
                $"{task.Song.Name} 下载失败：{task.State} {task.Error}"));

            var service = new AudioTagService();
            var reports = manager.Tasks.Select(task =>
            {
                var tags = service.Read(task.OutputPath);
                _output.WriteLine($"{tags.FileName}：标题={tags.Title} 艺人={tags.Artist} 专辑={tags.Album} 年份={tags.Year} 音轨={tags.Track}/{tags.TrackCount} 封面={(tags.HasCover ? tags.CoverData!.Length + " 字节" : "无")} 歌词={(string.IsNullOrWhiteSpace(tags.Lyrics) ? "无" : tags.Lyrics.Length + " 字符")}");
                return tags;
            }).ToList();

            Assert.All(reports, tags =>
            {
                Assert.False(string.IsNullOrWhiteSpace(tags.Title));
                Assert.Contains("ああああ", tags.Artist);
                Assert.Equal(album.Name, tags.Album);
                Assert.True(tags.Year > 0, "年份未补全");
                Assert.True(tags.Track > 0, "音轨号未补全");
                Assert.True(tags.HasCover, "封面未补全");
            });
        }
        finally
        {
            try { Directory.Delete(directory, true); } catch { }
        }
    }

    [Fact]
    public async Task CompleteMetadata_WritesLyricsWhenServerHasThem()
    {
        if (Environment.GetEnvironmentVariable("KOU_LIVE_TEST") != "1") return;
        var directory = Path.Combine(Path.GetTempPath(), "KouMusicTests", "lyrics-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var path = await AudioTagServiceTests.CreateAudioAsync(directory, "flac");
            using var client = new NetEaseClient();
            var settings = new AppSettings { DownloadDirectory = directory, WriteMetadata = true, WriteLyrics = true };
            var manager = new DownloadManager(client, settings);
            var found = await client.SearchSongsAsync("晴天 周杰伦");
            var song = found.FirstOrDefault(item => item.Id == 186016) ?? found.First(item => item.Name.Contains("晴天"));
            await manager.CompleteMetadataAsync(path, song, null, CancellationToken.None);
            var tags = new AudioTagService().Read(path);
            _output.WriteLine($"标题={tags.Title} 艺人={tags.Artist} 专辑={tags.Album} 年份={tags.Year} 音轨={tags.Track} 封面={(tags.HasCover ? "有" : "无")} 歌词={tags.Lyrics.Length} 字符");
            Assert.Contains("晴天", tags.Title);
            Assert.False(string.IsNullOrWhiteSpace(tags.Artist));
            Assert.False(string.IsNullOrWhiteSpace(tags.Album));
            Assert.True(tags.Year > 0, "年份未补全");
            Assert.True(tags.Track > 0, "音轨号未补全");
            Assert.True(tags.HasCover, "封面未补全");
            Assert.Contains("[", tags.Lyrics);
            Assert.True(tags.Lyrics.Length > 200, "歌词内容过短");
        }
        finally
        {
            try { Directory.Delete(directory, true); } catch { }
        }
    }
}
