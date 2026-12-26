using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace KouMusic.Services;

/// <summary>
/// 支持 IPv4 / IPv6 双栈的 HTTP 客户端，连接时按偏好地址族排序并自动回退。
/// </summary>
public sealed class DualStackHttpClient : IDisposable
{
    private readonly bool _preferIpv6;
    private readonly object _gate = new();
    private string _lastProtocol = "";
    private string _lastAddress = "";

    public HttpClient Client { get; }

    public string LastProtocol
    {
        get { lock (_gate) return _lastProtocol; }
    }

    public string LastAddress
    {
        get { lock (_gate) return _lastAddress; }
    }

    public DualStackHttpClient(bool preferIpv6 = false)
    {
        _preferIpv6 = preferIpv6;
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            MaxConnectionsPerServer = 8,
            AllowAutoRedirect = true
        };
        handler.ConnectCallback = ConnectAsync;
        Client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        // 与官方客户端保持一致的基础请求头，避免部分 CDN 节点因 UA / Referer 校验拒绝下载。
        Client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        Client.DefaultRequestHeaders.Referrer = new Uri("https://music.163.com/");
        Client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("zh-CN,zh;q=0.9");
    }

    private async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken token)
    {
        var host = context.DnsEndPoint.Host;
        var port = context.DnsEndPoint.Port;
        IPAddress[] addresses;
        if (IPAddress.TryParse(host, out var literal))
            addresses = [literal];
        else
            addresses = await Dns.GetHostAddressesAsync(host, token).ConfigureAwait(false);
        if (addresses.Length == 0) throw new IOException($"无法解析主机 {host} 的 IP 地址。");

        var preferred = _preferIpv6 ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork;
        var ordered = addresses
            .Where(address => address.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)
            .OrderBy(address => address.AddressFamily == preferred ? 0 : 1)
            .ToArray();

        Exception? failure = null;
        foreach (var address in ordered)
        {
            token.ThrowIfCancellationRequested();
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, port), token).ConfigureAwait(false);
                lock (_gate)
                {
                    _lastProtocol = address.AddressFamily == AddressFamily.InterNetworkV6 ? "IPv6" : "IPv4";
                    _lastAddress = address.ToString();
                }
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception error) when (error is SocketException or OperationCanceledException)
            {
                socket.Dispose();
                if (error is OperationCanceledException && token.IsCancellationRequested) throw;
                failure = error;
            }
        }
        throw failure ?? new IOException("目标地址不可达。");
    }

    public void Dispose() => Client.Dispose();
}

public sealed record HttpDownloadOutcome(long TotalBytes, bool Segmented);

/// <summary>
/// 下载执行器：优先使用 HTTP Range 分片并发下载，服务端不支持范围请求时自动退化为单流下载。
/// </summary>
public static class HttpDownloadEngine
{
    private const long SegmentThresholdBytes = 2 * 1024 * 1024;
    private const long MinimumSegmentBytes = 512 * 1024;

    public static async Task<HttpDownloadOutcome> DownloadAsync(
        DualStackHttpClient transport,
        string url,
        string destinationPath,
        int maxParallel,
        bool resumeExisting,
        IProgress<long>? bytesProgress,
        Action<long, long>? totals,
        CancellationToken token)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
        if (resumeExisting && File.Exists(destinationPath) && new FileInfo(destinationPath).Length > 0)
            return await DownloadSingleStreamAsync(transport, url, destinationPath, true, bytesProgress, totals, token);

        var probe = await ProbeAsync(transport, url, token);
        if (probe.SupportsRange && probe.Total > SegmentThresholdBytes)
        {
            var segments = (int)Math.Clamp(Math.Min(maxParallel, probe.Total / MinimumSegmentBytes), 1, 8);
            if (segments > 1)
            {
                try
                {
                    return await DownloadSegmentedAsync(transport, url, destinationPath, probe.Total, segments, bytesProgress, totals, token);
                }
                catch (OperationCanceledException) { throw; }
                catch
                {
                    TryDelete(destinationPath);
                }
            }
        }
        return await DownloadSingleStreamAsync(transport, url, destinationPath, false, bytesProgress, totals, token);
    }

    private static async Task<(bool SupportsRange, long Total)> ProbeAsync(DualStackHttpClient transport, string url, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Range = new RangeHeaderValue(0, 0);
        using var response = await transport.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (response.StatusCode == HttpStatusCode.PartialContent)
        {
            var total = response.Content.Headers.ContentRange?.Length ?? 0;
            if (total <= 0) total = ParseTotalFromContentRange(response.Content.Headers.ContentRange?.ToString());
            return (true, total);
        }
        return (false, response.Content.Headers.ContentLength ?? 0);
    }

    private static long ParseTotalFromContentRange(string? header)
    {
        if (string.IsNullOrWhiteSpace(header)) return 0;
        var match = Regex.Match(header, @"/(\d+)$");
        return match.Success && long.TryParse(match.Groups[1].Value, out var total) ? total : 0;
    }

    private static async Task<HttpDownloadOutcome> DownloadSegmentedAsync(
        DualStackHttpClient transport,
        string url,
        string destinationPath,
        long total,
        int segments,
        IProgress<long>? bytesProgress,
        Action<long, long>? totals,
        CancellationToken token)
    {
        var rangeSize = total / segments;
        var segmentPaths = new string[segments];
        var segmentLast = new long[segments];
        var progressReporter = new ThrottledProgress(bytesProgress, totals, total);
        long reported = 0;
        try
        {
            var tasks = new Task[segments];
            for (var index = 0; index < segments; index++)
            {
                var start = index * rangeSize;
                var end = index == segments - 1 ? total - 1 : start + rangeSize - 1;
                var segmentPath = destinationPath + $".seg{index}";
                segmentPaths[index] = segmentPath;
                var slot = index;
                tasks[index] = DownloadSegmentAsync(transport, url, segmentPath, start, end, bytes =>
                {
                    var previous = Interlocked.Exchange(ref segmentLast[slot], bytes);
                    var current = Interlocked.Add(ref reported, bytes - previous);
                    progressReporter.Report(current);
                }, token);
            }
            await Task.WhenAll(tasks);
            await using (var output = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024, true))
            {
                foreach (var path in segmentPaths)
                {
                    await using var segment = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, true);
                    await segment.CopyToAsync(output, token);
                }
                await output.FlushAsync(token);
            }
            totals?.Invoke(total, total);
            bytesProgress?.Report(total);
            return new HttpDownloadOutcome(total, true);
        }
        catch (OperationCanceledException)
        {
            TryDelete(destinationPath);
            throw;
        }
        catch
        {
            TryDelete(destinationPath);
            throw;
        }
        finally
        {
            foreach (var path in segmentPaths.Where(path => path is not null))
            {
                TryDelete(path);
            }
        }
    }

    private static async Task DownloadSegmentAsync(
        DualStackHttpClient transport,
        string url,
        string segmentPath,
        long start,
        long end,
        Action<long> onProgress,
        CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Range = new RangeHeaderValue(start, end);
        using var response = await transport.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (response.StatusCode != HttpStatusCode.PartialContent)
            throw new InvalidDataException($"服务端未按分片返回内容（HTTP {(int)response.StatusCode}）。");
        var contentRange = response.Content.Headers.ContentRange;
        if (contentRange is { HasRange: true } && contentRange.From != start)
            throw new InvalidDataException("服务端返回的分片范围不正确。");
        await using var source = await response.Content.ReadAsStreamAsync(token);
        await using var destination = new FileStream(segmentPath, FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024, true);
        var buffer = new byte[128 * 1024];
        long written = 0;
        int read;
        while ((read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), token)) > 0)
        {
            await destination.WriteAsync(buffer.AsMemory(0, read), token);
            written += read;
            onProgress(written);
        }
        await destination.FlushAsync(token);
        var expected = end - start + 1;
        if (written != expected)
            throw new EndOfStreamException($"分片大小异常：期望 {expected} 字节，实际 {written} 字节。");
    }

    private static async Task<HttpDownloadOutcome> DownloadSingleStreamAsync(
        DualStackHttpClient transport,
        string url,
        string destinationPath,
        bool resume,
        IProgress<long>? bytesProgress,
        Action<long, long>? totals,
        CancellationToken token)
    {
        var existing = resume && File.Exists(destinationPath) ? new FileInfo(destinationPath).Length : 0;
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (existing > 0) request.Headers.Range = new RangeHeaderValue(existing, null);
        using var response = await transport.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (existing > 0 && response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            // 本地残留分片已超出服务端文件范围，丢弃后从头下载。
            response.Dispose();
            TryDelete(destinationPath);
            return await DownloadSingleStreamAsync(transport, url, destinationPath, false, bytesProgress, totals, token);
        }
        response.EnsureSuccessStatusCode();
        var resuming = existing > 0 && response.StatusCode == HttpStatusCode.PartialContent;
        if (!resuming) existing = 0;
        var contentLength = response.Content.Headers.ContentLength ?? 0;
        var total = contentLength > 0 ? existing + contentLength : 0;
        totals?.Invoke(existing, total);
        var reporter = new ThrottledProgress(bytesProgress, null, total);

        await using var source = await response.Content.ReadAsStreamAsync(token);
        await using var destination = new FileStream(destinationPath, resuming ? FileMode.Append : FileMode.Create,
            FileAccess.Write, FileShare.None, 128 * 1024, true);
        var buffer = new byte[128 * 1024];
        long downloaded = existing;
        int read;
        while ((read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), token)) > 0)
        {
            await destination.WriteAsync(buffer.AsMemory(0, read), token);
            downloaded += read;
            reporter.Report(downloaded);
        }
        await destination.FlushAsync(token);
        if (total > 0 && downloaded < total)
            throw new EndOfStreamException("下载连接提前结束，请重试以继续下载。");
        totals?.Invoke(downloaded, total > 0 ? total : downloaded);
        bytesProgress?.Report(downloaded);
        return new HttpDownloadOutcome(downloaded, false);
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private sealed class ThrottledProgress(IProgress<long>? progress, Action<long, long>? totals, long total)
    {
        private readonly object _gate = new();
        private readonly Stopwatch _watch = Stopwatch.StartNew();
        private long _last;

        public void Report(long bytes)
        {
            lock (_gate)
            {
                if (_watch.ElapsedMilliseconds < 200) return;
                _watch.Restart();
                if (bytes <= _last) return;
                _last = bytes;
                progress?.Report(bytes);
                if (totals is not null) totals(bytes, total);
            }
        }
    }
}
