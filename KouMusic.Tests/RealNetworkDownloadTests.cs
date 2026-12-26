using System.IO;
using KouMusic.Models;
using KouMusic.Services;
using Xunit;
using Xunit.Abstractions;

namespace KouMusic.Tests;

public sealed class RealNetworkDownloadTests
{
    private readonly ITestOutputHelper _output;

    public RealNetworkDownloadTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public async Task RealSong_ReportsProtocolAndSpeed()
    {
        if (Environment.GetEnvironmentVariable("KOU_LIVE_TEST") != "1") return;
        using var client = new NetEaseClient();
        var artists = await client.SearchArtistsAsync("ああああ");
        var artist = artists.First(item => item.Name == "ああああ");
        var albums = await client.GetAllArtistAlbumsAsync(artist.Id, null);
        var album = albums.First(item => item.Size is > 3 and < 6);
        var detail = await client.GetAlbumDetailAsync(album.Id);
        var songs = detail.Songs.Take(2).ToList();

        var directory = Path.Combine(Path.GetTempPath(), "KouMusicTests", "real-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var settings = new AppSettings { DownloadDirectory = directory, WriteMetadata = false, ConcurrentDownloads = 2 };
            var manager = new DownloadManager(client, settings);
            Assert.Equal(songs.Count, manager.AddSongs(songs, "standard"));
            var protocols = new HashSet<string>();
            var speeds = new List<string>();
            var deadline = DateTime.UtcNow.AddMinutes(3);
            while (manager.Tasks.Any(task => !task.IsFinished) && DateTime.UtcNow < deadline)
            {
                foreach (var task in manager.Tasks)
                {
                    if (!string.IsNullOrWhiteSpace(task.NetworkProtocol)) protocols.Add(task.NetworkProtocol);
                    if (!string.IsNullOrWhiteSpace(task.Speed)) speeds.Add($"{task.Song.Name}:{task.Speed}");
                }
                await Task.Delay(250);
            }
            foreach (var task in manager.Tasks)
            {
                _output.WriteLine($"{task.Song.Name} => {task.StateText}，协议={task.NetworkProtocol}，速度采样={task.Speed}，大小={task.SizeText}");
                Assert.True(task.State == DownloadState.Completed, $"{task.Song.Name} 下载失败：{task.Error}");
                Assert.True(task.NetworkProtocol is "IPv4" or "IPv6", "未识别网络协议");
                Assert.True(File.Exists(task.OutputPath), "输出文件不存在");
            }
            _output.WriteLine($"识别到协议：{string.Join("/", protocols)}；速度采样 {speeds.Count} 次：{string.Join("；", speeds.Take(4))}");
        }
        finally
        {
            try { Directory.Delete(directory, true); } catch { }
        }
    }
}
