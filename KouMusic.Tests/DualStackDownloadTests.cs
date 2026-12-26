using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using KouMusic.Models;
using KouMusic.Services;
using Xunit;
using Xunit.Abstractions;

namespace KouMusic.Tests;

public sealed class DownloadStatusAndSpeedTests
{
    private readonly ITestOutputHelper _output;

    public DownloadStatusAndSpeedTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void StateText_CoversThreeCoreStates()
    {
        var task = new DownloadTask();
        task.State = DownloadState.Downloading;
        Assert.Equal("正在下载", task.StateText);
        task.State = DownloadState.Completed;
        Assert.Equal("已下载", task.StateText);
        task.State = DownloadState.Paused;
        Assert.Equal("暂停中", task.StateText);
        task.State = DownloadState.Queued;
        Assert.Equal("等待中", task.StateText);
        task.State = DownloadState.Failed;
        Assert.Equal("失败", task.StateText);
        task.State = DownloadState.Canceled;
        Assert.Equal("已取消", task.StateText);
        Assert.True(task.IsFinished);
        Assert.False(task.IsActive);
    }

    [Theory]
    [InlineData(0d, "0.0 B/s")]
    [InlineData(512d, "512.0 B/s")]
    [InlineData(1023.94d, "1023.9 B/s")]
    [InlineData(1024d, "1.0 KB/s")]
    [InlineData(2048d, "2.0 KB/s")]
    [InlineData(1536 * 1024d, "1.5 MB/s")]
    [InlineData(5.55 * 1024 * 1024d, "5.6 MB/s")]
    public void FormatSpeed_UsesAdaptiveUnitsWithOneDecimal(double bytesPerSecond, string expected) =>
        Assert.Equal(expected, DownloadTask.FormatSpeed(bytesPerSecond));
}

public sealed class DualStackDownloadTests
{
    private readonly ITestOutputHelper _output;

    public DualStackDownloadTests(ITestOutputHelper output) => _output = output;

    private static byte[] CreatePayload(int size, int seed = 7)
    {
        var payload = new byte[size];
        new Random(seed).NextBytes(payload);
        return payload;
    }

    private static string Hash(byte[] data) => Convert.ToHexString(SHA256.HashData(data));

    [Fact]
    public async Task Ipv4_SegmentedDownload_MatchesSourceAndReportsProtocol()
    {
        var payload = CreatePayload(6 * 1024 * 1024);
        using var server = new TestHttpServer(IPAddress.Loopback, payload);
        using var transport = new DualStackHttpClient(preferIpv6: false);
        var directory = Path.Combine(Path.GetTempPath(), "KouMusicTests", "dl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var destination = Path.Combine(directory, "ipv4.bin");
            var reports = new List<long>();
            var outcome = await HttpDownloadEngine.DownloadAsync(transport, server.Url(), destination, 4, false,
                new Progress<long>(bytes => { lock (reports) reports.Add(bytes); }), null, CancellationToken.None);
            _output.WriteLine($"IPv4 下载：{outcome.TotalBytes} 字节，分片={outcome.Segmented}，协议={transport.LastProtocol}，请求数={server.RequestCount}，进度回调={reports.Count}");
            Assert.True(outcome.Segmented, "IPv4 下载未启用分片");
            Assert.Equal(payload.Length, outcome.TotalBytes);
            Assert.Equal(Hash(payload), Hash(await File.ReadAllBytesAsync(destination)));
            Assert.Equal("IPv4", transport.LastProtocol);
            Assert.True(server.RequestCount >= 3, $"分片请求数过少：{server.RequestCount}");
        }
        finally { TryDeleteDirectory(directory); }
    }

    [Fact]
    public async Task Ipv6_Download_WorksAndIsDetected()
    {
        if (!Socket.OSSupportsIPv6) { _output.WriteLine("系统不支持 IPv6，跳过。"); return; }
        var payload = CreatePayload(3 * 1024 * 1024, 11);
        TestHttpServer server;
        try { server = new TestHttpServer(IPAddress.IPv6Loopback, payload); }
        catch (SocketException error)
        {
            _output.WriteLine($"IPv6 回环不可用，跳过：{error.Message}");
            return;
        }
        using (server)
        using (var transport = new DualStackHttpClient(preferIpv6: true))
        {
            var directory = Path.Combine(Path.GetTempPath(), "KouMusicTests", "dl6-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                var destination = Path.Combine(directory, "ipv6.bin");
                var outcome = await HttpDownloadEngine.DownloadAsync(transport, server.Url(), destination, 4, false, null, null, CancellationToken.None);
                var bytes = await File.ReadAllBytesAsync(destination);
                _output.WriteLine($"IPv6 下载：{outcome.TotalBytes} 字节，分片={outcome.Segmented}，协议={transport.LastProtocol}，地址={transport.LastAddress}");
                Assert.Equal(3 * 1024 * 1024, outcome.TotalBytes);
                Assert.Equal("IPv6", transport.LastProtocol);
                Assert.True(transport.LastAddress.Contains(':'), "协议地址不是 IPv6 形式");
                Assert.Equal(Hash(bytes), Hash(payload));
            }
            finally { TryDeleteDirectory(directory); }
        }
    }

    [Fact]
    public async Task DualStack_FallsBackWhenPreferredFamilyUnavailable()
    {
        if (!Socket.OSSupportsIPv6) { _output.WriteLine("系统不支持 IPv6，跳过。"); return; }
        var payload = CreatePayload(1024 * 1024, 3);
        using var server = new TestHttpServer(IPAddress.Loopback, payload); // 仅 IPv4 监听
        using var transport = new DualStackHttpClient(preferIpv6: true);   // 优先 IPv6，应回退
        var directory = Path.Combine(Path.GetTempPath(), "KouMusicTests", "dl-fallback-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var destination = Path.Combine(directory, "fallback.bin");
            var outcome = await HttpDownloadEngine.DownloadAsync(transport, server.Url(), destination, 2, false, null, null, CancellationToken.None);
            _output.WriteLine($"回退下载：{outcome.TotalBytes} 字节，协议={transport.LastProtocol}");
            Assert.Equal(payload.Length, outcome.TotalBytes);
            Assert.Equal("IPv4", transport.LastProtocol);
        }
        finally { TryDeleteDirectory(directory); }
    }

    [Fact]
    public async Task Resume_ContinuesFromExistingPartialFile()
    {
        var payload = CreatePayload(2 * 1024 * 1024, 5);
        using var server = new TestHttpServer(IPAddress.Loopback, payload, limitRate: false);
        using var transport = new DualStackHttpClient();
        var directory = Path.Combine(Path.GetTempPath(), "KouMusicTests", "dl-resume-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var destination = Path.Combine(directory, "resume.bin");
            var half = payload.Length / 2;
            await File.WriteAllBytesAsync(destination, payload[..half]);
            var outcome = await HttpDownloadEngine.DownloadAsync(transport, server.Url(), destination, 2, true, null, null, CancellationToken.None);
            _output.WriteLine($"断点续传：已有 {half} 字节，结果 {outcome.TotalBytes} 字节，分片={outcome.Segmented}");
            Assert.False(outcome.Segmented);
            Assert.Equal(Hash(payload), Hash(await File.ReadAllBytesAsync(destination)));
        }
        finally { TryDeleteDirectory(directory); }
    }

    [Fact]
    public async Task NoRangeSupport_FallsBackToSingleStream()
    {
        var payload = CreatePayload(3 * 1024 * 1024, 9);
        using var server = new TestHttpServer(IPAddress.Loopback, payload, supportsRange: false, limitRate: false);
        using var transport = new DualStackHttpClient();
        var directory = Path.Combine(Path.GetTempPath(), "KouMusicTests", "dl-norange-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var destination = Path.Combine(directory, "single.bin");
            var outcome = await HttpDownloadEngine.DownloadAsync(transport, server.Url(), destination, 4, false, null, null, CancellationToken.None);
            _output.WriteLine($"不支持 Range：{outcome.TotalBytes} 字节，分片={outcome.Segmented}，请求数={server.RequestCount}");
            Assert.False(outcome.Segmented);
            Assert.Equal(Hash(payload), Hash(await File.ReadAllBytesAsync(destination)));
        }
        finally { TryDeleteDirectory(directory); }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { Directory.Delete(path, true); } catch { }
    }
}
