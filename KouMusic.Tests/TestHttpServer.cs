using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace KouMusic.Tests;

/// <summary>
/// 本地测试用 HTTP 服务，支持 Range 请求，可绑定 IPv4 或 IPv6 回环地址。
/// </summary>
internal sealed class TestHttpServer : IDisposable
{
    private readonly TcpListener _listener;
    private readonly byte[] _payload;
    private readonly AddressFamily _family;
    private readonly CancellationTokenSource _cts = new();

    public int Port { get; }
    public bool SupportsRange { get; }
    public int RequestCount;

    public TestHttpServer(IPAddress address, byte[] payload, bool supportsRange = true, bool limitRate = true, bool probeOnlyRange = false)
    {
        _payload = payload;
        _family = address.AddressFamily;
        SupportsRange = supportsRange;
        LimitRate = limitRate;
        ProbeOnlyRange = probeOnlyRange;
        _listener = new TcpListener(address, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(AcceptLoopAsync);
    }

    public bool LimitRate { get; }
    public bool ProbeOnlyRange { get; }

    public string Url(string path = "song.bin") =>
        _family == AddressFamily.InterNetworkV6
            ? $"http://[::1]:{Port}/{path}"
            : $"http://127.0.0.1:{Port}/{path}";

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
            catch { return; }
            _ = Task.Run(() => HandleAsync(client));
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        try
        {
            using (client)
            await using (var stream = client.GetStream())
            {
                var headerBuilder = new StringBuilder();
                var buffer = new byte[1024];
                while (!headerBuilder.ToString().Contains("\r\n\r\n"))
                {
                    var read = await stream.ReadAsync(buffer, _cts.Token);
                    if (read <= 0) return;
                    headerBuilder.Append(Encoding.ASCII.GetString(buffer, 0, read));
                }
                Interlocked.Increment(ref RequestCount);
                var header = headerBuilder.ToString();
                var rangeMatch = Regex.Match(header, @"Range:\s*bytes=(\d+)-(\d*)", RegexOptions.IgnoreCase);
                long start = 0;
                long end = _payload.Length - 1;
                var partial = false;
                if (rangeMatch.Success && SupportsRange)
                {
                    start = long.Parse(rangeMatch.Groups[1].Value);
                    if (rangeMatch.Groups[2].Value.Length > 0) end = long.Parse(rangeMatch.Groups[2].Value);
                    if (start >= _payload.Length)
                    {
                        var rejected = $"HTTP/1.1 416 Range Not Satisfiable\r\nContent-Range: bytes */{_payload.Length}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                        await stream.WriteAsync(Encoding.ASCII.GetBytes(rejected), _cts.Token);
                        await stream.FlushAsync(_cts.Token);
                        return;
                    }
                    if (ProbeOnlyRange && RequestCount > 1)
                    {
                        start = 0;
                        end = _payload.Length - 1;
                    }
                    else
                    {
                        partial = true;
                        if (end >= _payload.Length) end = _payload.Length - 1;
                    }
                }
                var length = end - start + 1;
                var head = new StringBuilder();
                head.Append(partial ? "HTTP/1.1 206 Partial Content\r\n" : "HTTP/1.1 200 OK\r\n");
                head.Append("Content-Type: application/octet-stream\r\n");
                head.Append($"Content-Length: {length}\r\n");
                head.Append(SupportsRange ? "Accept-Ranges: bytes\r\n" : "");
                if (partial) head.Append($"Content-Range: bytes {start}-{end}/{_payload.Length}\r\n");
                head.Append("Connection: close\r\n\r\n");
                await stream.WriteAsync(Encoding.ASCII.GetBytes(head.ToString()), _cts.Token);

                const int chunk = 64 * 1024;
                var offset = start;
                while (offset <= end)
                {
                    var count = (int)Math.Min(chunk, end - offset + 1);
                    await stream.WriteAsync(_payload.AsMemory((int)offset, count), _cts.Token);
                    offset += count;
                    if (LimitRate) await Task.Delay(4, _cts.Token);
                }
                await stream.FlushAsync(_cts.Token);
            }
        }
        catch
        {
            // 客户端中断或取消时忽略。
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener.Stop(); } catch { }
        _cts.Dispose();
    }
}
