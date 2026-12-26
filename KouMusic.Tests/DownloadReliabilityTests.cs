using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using KouMusic.Models;
using KouMusic.Services;
using Xunit;
using Xunit.Abstractions;

namespace KouMusic.Tests;

public sealed class DownloadReliabilityTests
{
    private readonly ITestOutputHelper _output;

    public DownloadReliabilityTests(ITestOutputHelper output) => _output = output;

    private static byte[] CreatePayload(int size, int seed = 17)
    {
        var payload = new byte[size];
        new Random(seed).NextBytes(payload);
        return payload;
    }

    private static string Hash(byte[] data) => Convert.ToHexString(SHA256.HashData(data));

    [Fact]
    public void QualityFallbackChain_OrdersLowerLevels()
    {
        Assert.Equal(new[] { "lossless", "exhigh", "higher", "standard" }, NetEaseClient.BuildQualityFallbackChain("lossless"));
        Assert.Equal(new[] { "jymaster", "hires", "lossless", "exhigh", "higher", "standard" },
            NetEaseClient.BuildQualityFallbackChain("jymaster"));
        Assert.Equal(new[] { "standard" }, NetEaseClient.BuildQualityFallbackChain("standard"));
    }

    [Fact]
    public void Cancel_PausedTask_TransitionsToCanceled()
    {
        using var client = new NetEaseClient();
        var manager = new DownloadManager(client, new AppSettings { DownloadDirectory = Path.GetTempPath() }, null, startSpeedTimer: false);
        var task = new DownloadTask { Song = new SongItem { Name = "暂停任务" }, State = DownloadState.Paused };
        manager.Tasks.Add(task);
        manager.Cancel(task);
        Assert.Equal(DownloadState.Canceled, task.State);
        Assert.True(task.IsFinished);
    }

    [Fact]
    public async Task SegmentedDownload_ServerIgnoresRangeOnSegments_FallsBackWithoutCorruption()
    {
        var payload = CreatePayload(4 * 1024 * 1024);
        using var server = new TestHttpServer(IPAddress.Loopback, payload, supportsRange: true, limitRate: false, probeOnlyRange: true);
        using var transport = new DualStackHttpClient();
        var directory = Path.Combine(Path.GetTempPath(), "KouMusicTests", "dl-probeonly-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var destination = Path.Combine(directory, "fallback.bin");
            var outcome = await HttpDownloadEngine.DownloadAsync(transport, server.Url(), destination, 4, false, null, null, CancellationToken.None);
            _output.WriteLine($"服务端忽略分片 Range：分片={outcome.Segmented}，大小={outcome.TotalBytes}，请求数={server.RequestCount}");
            Assert.False(outcome.Segmented);
            Assert.Equal(payload.Length, outcome.TotalBytes);
            Assert.Equal(Hash(payload), Hash(await File.ReadAllBytesAsync(destination)));
        }
        finally { TryDeleteDirectory(directory); }
    }

    [Fact]
    public async Task Resume_WithOversizedPartial_RestartsFromScratch()
    {
        var payload = CreatePayload(1024 * 1024, 23);
        using var server = new TestHttpServer(IPAddress.Loopback, payload, limitRate: false);
        using var transport = new DualStackHttpClient();
        var directory = Path.Combine(Path.GetTempPath(), "KouMusicTests", "dl-416-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var destination = Path.Combine(directory, "resume.bin");
            await File.WriteAllBytesAsync(destination, payload.Concat(new byte[64 * 1024]).ToArray());
            var outcome = await HttpDownloadEngine.DownloadAsync(transport, server.Url(), destination, 2, true, null, null, CancellationToken.None);
            _output.WriteLine($"超长残留分片续传：结果大小={outcome.TotalBytes}，请求数={server.RequestCount}");
            Assert.Equal(payload.Length, outcome.TotalBytes);
            Assert.Equal(Hash(payload), Hash(await File.ReadAllBytesAsync(destination)));
        }
        finally { TryDeleteDirectory(directory); }
    }

    [Fact]
    public async Task SongUrl_PlainApiFallback_WorksWhenEapiFails()
    {
        using var client = new NetEaseClient();
        if (!client.RestoreSession()) { _output.WriteLine("未保存登录会话，跳过在线回退测试。"); return; }
        try { await client.GetAccountAsync(); }
        catch { _output.WriteLine("登录会话已失效，跳过在线回退测试。"); return; }
        client.DisableEapiForTests = true;
        var info = await client.GetSongUrlAsync(536624791, "lossless");
        _output.WriteLine($"EAPI 失败时回退接口返回：level={info.Level} type={info.Type} size={info.Size} md5={info.Md5}");
        Assert.False(string.IsNullOrWhiteSpace(info.Url));
        Assert.True(info.Size > 0);
        Assert.Equal(32, info.Md5.Length);
    }

    [Fact]
    public async Task GlassCandy_DownloadsSuccessfully()
    {
        using var client = new NetEaseClient();
        if (!client.RestoreSession()) { _output.WriteLine("未保存登录会话，跳过《玻璃糖》在线下载测试。"); return; }
        try { await client.GetAccountAsync(); }
        catch { _output.WriteLine("登录会话已失效，跳过《玻璃糖》在线下载测试。"); return; }

        var songs = await client.SearchSongsAsync("玻璃糖 徐梦圆");
        var song = songs.FirstOrDefault(item => item.Name == "玻璃糖" && item.Artists.Contains("徐梦圆", StringComparison.Ordinal));
        Assert.NotNull(song);

        var directory = Path.Combine(Path.GetTempPath(), "KouMusicTests", "glasscandy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var settings = new AppSettings { DownloadDirectory = directory, ConcurrentDownloads = 2 };
            var manager = new DownloadManager(client, settings, null, startSpeedTimer: false);
            Assert.Equal(1, manager.AddSongs([song!], "lossless"));
            var deadline = DateTime.UtcNow.AddMinutes(3);
            while (manager.Tasks.Any(task => !task.IsFinished) && DateTime.UtcNow < deadline)
                await Task.Delay(200);
            var task = manager.Tasks.Single();
            _output.WriteLine($"《{task.Song.Name}》状态={task.State}，音质={task.ActualQuality}，协议={task.NetworkProtocol}，大小={task.SizeText}，错误={task.Error}");
            Assert.True(task.State == DownloadState.Completed, $"《玻璃糖》下载失败：{task.State} {task.Error}");
            Assert.True(string.IsNullOrWhiteSpace(task.Error));
            Assert.True(File.Exists(task.OutputPath), "输出文件不存在");
            var file = new FileInfo(task.OutputPath);
            Assert.True(file.Length > 1024 * 1024, $"输出文件过小：{file.Length} 字节");
            var header = new byte[4];
            await using (var stream = File.OpenRead(task.OutputPath)) await stream.ReadExactlyAsync(header);
            var magic = Encoding.ASCII.GetString(header);
            _output.WriteLine($"文件头：{magic}（{file.Length} 字节）");
            Assert.True(magic == "fLaC" || magic == "ID3" || header[0] == 0xFF, $"音频文件头异常：{magic}");
        }
        finally { TryDeleteDirectory(directory); }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { Directory.Delete(path, true); } catch { }
    }
}
