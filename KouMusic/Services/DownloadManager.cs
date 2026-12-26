using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using KouMusic.Models;

namespace KouMusic.Services;

public sealed class DownloadManager
{
    private readonly NetEaseClient _client;
    private readonly AppSettings _settings;
    private readonly DynamicConcurrencyLimiter _limiter;
    private readonly AudioTagService _tagService = new();
    private readonly AudioConversionService _conversionService = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, AlbumDetail?> _albumCache = new();
    private DualStackHttpClient _transport;
    private bool _preferIpv6;
    private readonly Timer _speedTimer;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, (long Bytes, DateTime At)> _speedSamples = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, double> _taskSpeeds = new();
    private readonly SynchronizationContext? _uiContext;
    private double _totalSpeedBytesPerSecond;

    public ObservableCollection<DownloadTask> Tasks { get; } = [];
    public event EventHandler? TasksChanged;
    public event EventHandler? SpeedUpdated;

    public double TotalSpeedBytesPerSecond => _totalSpeedBytesPerSecond;
    public string TotalSpeedText => DownloadTask.FormatSpeed(_totalSpeedBytesPerSecond);

    public DownloadManager(NetEaseClient client, AppSettings settings, SynchronizationContext? uiContext = null)
        : this(client, settings, uiContext, true)
    {
    }

    internal DownloadManager(NetEaseClient client, AppSettings settings, SynchronizationContext? uiContext, bool startSpeedTimer)
    {
        _client = client;
        _settings = settings;
        _uiContext = uiContext;
        _limiter = new DynamicConcurrencyLimiter(settings.ConcurrentDownloads);
        _transport = new DualStackHttpClient(settings.PreferIpv6);
        _preferIpv6 = settings.PreferIpv6;
        _speedTimer = startSpeedTimer
            ? new Timer(_ => PostSpeedSample(), null, 1000, 1000)
            : new Timer(_ => { }, null, Timeout.Infinite, Timeout.Infinite);
    }

    private void PostSpeedSample()
    {
        if (_uiContext is null)
        {
            try { SampleSpeeds(); } catch { }
            return;
        }
        try
        {
            _uiContext.Post(_ =>
            {
                try { SampleSpeeds(); } catch { }
            }, null);
        }
        catch
        {
            // 窗口关闭后 UI 上下文不可用时忽略采样。
        }
    }

    public void UpdateNetworkPreference(bool preferIpv6)
    {
        if (_preferIpv6 == preferIpv6) return;
        _preferIpv6 = preferIpv6;
        _transport = new DualStackHttpClient(preferIpv6);
    }

    internal void SampleSpeeds()
    {
        var now = DateTime.UtcNow;
        double total = 0;
        foreach (var task in Tasks.ToArray())
        {
            if (task.State != DownloadState.Downloading)
            {
                _speedSamples.TryRemove(task.Id, out _);
                _taskSpeeds.TryRemove(task.Id, out _);
                if (!string.IsNullOrEmpty(task.Speed)) Update(task, () => task.Speed = "");
                continue;
            }
            var bytes = task.DownloadedBytes;
            if (_speedSamples.TryGetValue(task.Id, out var previous))
            {
                var seconds = Math.Max((now - previous.At).TotalSeconds, 0.2);
                var speed = Math.Max(0, (bytes - previous.Bytes) / seconds);
                _taskSpeeds[task.Id] = speed;
                Update(task, () => task.Speed = DownloadTask.FormatSpeed(speed));
            }
            _speedSamples[task.Id] = (bytes, now);
            if (_taskSpeeds.TryGetValue(task.Id, out var current)) total += current;
        }
        _totalSpeedBytesPerSecond = total;
        OnUi(() => SpeedUpdated?.Invoke(this, EventArgs.Empty));
    }

    public void SetConcurrency(int count) => _limiter.SetLimit(Math.Clamp(count, 1, 8));

    public int AddSongs(IEnumerable<SongItem> songs, string quality)
    {
        var count = 0;
        foreach (var song in songs)
        {
            if (Tasks.Any(t => !t.IsLocalDecode && t.Song.Id == song.Id && t.State is DownloadState.Queued or DownloadState.Downloading or DownloadState.Paused or DownloadState.Decoding))
                continue;
            var task = new DownloadTask { Song = song, RequestedQuality = quality, State = DownloadState.Queued };
            Tasks.Insert(0, task);
            count++;
            _ = RunTaskAsync(task);
        }
        if (count > 0) TasksChanged?.Invoke(this, EventArgs.Empty);
        return count;
    }

    public int AddNcmFiles(IEnumerable<string> paths, string outputFormat = "Original")
    {
        var count = 0;
        foreach (var path in paths.Where(File.Exists))
        {
            var fullPath = Path.GetFullPath(path);
            if (Tasks.Any(t => t.SourcePath.Equals(fullPath, StringComparison.OrdinalIgnoreCase) && !t.IsFinished)) continue;
            var task = new DownloadTask
            {
                Song = new SongItem { Name = Path.GetFileNameWithoutExtension(fullPath), Artists = "本地 NCM", Album = "原音轨解封装" },
                SourcePath = fullPath,
                RequestedOutputFormat = outputFormat,
                TotalBytes = new FileInfo(fullPath).Length,
                State = DownloadState.Queued
            };
            Tasks.Insert(0, task);
            count++;
            _ = RunTaskAsync(task);
        }
        if (count > 0) TasksChanged?.Invoke(this, EventArgs.Empty);
        return count;
    }

    public void Pause(DownloadTask task)
    {
        if (task.State is not (DownloadState.Queued or DownloadState.Downloading or DownloadState.Decoding)) return;
        task.PauseRequested = true;
        try { task.Cancellation.Cancel(); } catch { }
    }

    public void Resume(DownloadTask task)
    {
        if (task.State != DownloadState.Paused) return;
        task.Cancellation.Dispose();
        task.Cancellation = new CancellationTokenSource();
        task.PauseRequested = false;
        task.Error = "";
        task.State = DownloadState.Queued;
        _ = RunTaskAsync(task);
    }

    public void Cancel(DownloadTask task)
    {
        if (task.IsFinished) return;
        task.PauseRequested = false;
        try { task.Cancellation.Cancel(); } catch { }
        if (task.State is DownloadState.Queued or DownloadState.Paused)
            Update(task, () => { task.State = DownloadState.Canceled; task.Speed = ""; });
    }

    public void Retry(DownloadTask task)
    {
        if (!task.CanRetry) return;
        task.Cancellation.Dispose();
        task.Cancellation = new CancellationTokenSource();
        task.PauseRequested = false;
        task.Error = "";
        task.Speed = "";
        task.Progress = 0;
        task.DownloadedBytes = 0;
        task.State = DownloadState.Queued;
        _ = RunTaskAsync(task);
    }

    public void Remove(DownloadTask task)
    {
        Cancel(task);
        _speedSamples.TryRemove(task.Id, out _);
        _taskSpeeds.TryRemove(task.Id, out _);
        Tasks.Remove(task);
        TasksChanged?.Invoke(this, EventArgs.Empty);
    }

    public void PauseAll()
    {
        foreach (var task in Tasks.ToArray()) Pause(task);
    }

    public void ResumeAll()
    {
        foreach (var task in Tasks.Where(t => t.State == DownloadState.Paused).ToArray()) Resume(task);
    }

    public void ClearCompleted()
    {
        foreach (var task in Tasks.Where(t => t.IsFinished).ToArray())
        {
            _speedSamples.TryRemove(task.Id, out _);
            _taskSpeeds.TryRemove(task.Id, out _);
            Tasks.Remove(task);
        }
        TasksChanged?.Invoke(this, EventArgs.Empty);
    }

    public void OpenFolder(DownloadTask? task = null)
    {
        var path = task?.OutputPath;
        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
        else
        {
            Directory.CreateDirectory(_settings.DownloadDirectory);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_settings.DownloadDirectory}\"") { UseShellExecute = true });
        }
    }

    private async Task RunTaskAsync(DownloadTask task)
    {
        DynamicConcurrencyLimiter.Lease? lease = null;
        try
        {
            lease = await _limiter.EnterAsync(task.Cancellation.Token);
            task.Cancellation.Token.ThrowIfCancellationRequested();
            if (task.IsLocalDecode) await DecodeLocalAsync(task);
            else await DownloadSongAsync(task);
        }
        catch (OperationCanceledException) when (task.Cancellation.IsCancellationRequested)
        {
            if (task.PauseRequested)
            {
                Update(task, () => { task.State = DownloadState.Paused; task.Speed = ""; });
            }
            else
            {
                if (task.IsLocalDecode) TryDelete(task.OutputPath);
                TryDelete(task.PartPath);
                Update(task, () => { task.State = DownloadState.Canceled; task.Speed = ""; });
            }
        }
        catch (Exception error)
        {
            Update(task, () =>
            {
                task.State = DownloadState.Failed;
                task.Error = FriendlyError(error);
                task.Speed = "";
            });
        }
        finally
        {
            lease?.Dispose();
            OnUi(() => TasksChanged?.Invoke(this, EventArgs.Empty));
        }
    }

    private const int DownloadMaxAttempts = 3;

    private async Task DownloadSongAsync(DownloadTask task)
    {
        var token = task.Cancellation.Token;
        Update(task, () => { task.State = DownloadState.Downloading; task.Error = ""; });
        Directory.CreateDirectory(_settings.DownloadDirectory);
        var partsDirectory = Path.Combine(_settings.DownloadDirectory, ".parts");
        Directory.CreateDirectory(partsDirectory);
        task.PartPath = Path.Combine(partsDirectory, task.Id.ToString("N") + ".part");

        SongUrlInfo? info = null;
        Exception? lastError = null;
        for (var attempt = 1; attempt <= DownloadMaxAttempts; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                // 每次重试都重新获取下载地址，避免接口抖动或 CDN 链接过期导致失败。
                var resolved = await _client.GetSongUrlAsync(task.Song.Id, task.RequestedQuality, token);
                info = resolved;
                Update(task, () =>
                {
                    task.ActualQuality = resolved.QualityName;
                    task.TotalBytes = resolved.Size;
                    task.Error = "";
                });
                var existing = File.Exists(task.PartPath) ? new FileInfo(task.PartPath).Length : 0;
                if (existing > 0) Update(task, () => task.DownloadedBytes = existing);
                _speedSamples[task.Id] = (existing, DateTime.UtcNow);
                await DownloadToPartAsync(task, info.Url, token);
                await VerifyDownloadedPartAsync(task, info, token);
                lastError = null;
                break;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception error)
            {
                lastError = error;
                if (attempt >= DownloadMaxAttempts) break;
                Update(task, () => task.Error = FriendlyError(error));
                await Task.Delay(TimeSpan.FromMilliseconds(500 * attempt), token);
            }
        }
        if (lastError is not null) throw lastError;
        if (info is null) throw new InvalidDataException("未获取到下载地址。");
        token.ThrowIfCancellationRequested();

        Update(task, () => { task.State = DownloadState.Decoding; task.Speed = ""; });
        var outputDirectory = GetOutputDirectory(task.Song.Artists, task.Song.Album);
        Directory.CreateDirectory(outputDirectory);
        string outputPath;
        NcmMetadata? ncmMetadata = null;
        if (NcmDecoder.IsNcm(task.PartPath) && _settings.AutoDecode)
        {
            var result = await NcmDecoder.DecodeAsync(task.PartPath, outputDirectory,
                task.Song.Name,
                new Progress<double>(value => Update(task, () => task.Progress = value)), token);
            outputPath = result.OutputPath;
            ncmMetadata = result.Metadata;
            task.OutputPath = outputPath;
            TryDelete(task.PartPath);
        }
        else
        {
            var extension = await DetectAudioExtensionAsync(task.PartPath, info.Type, token);
            outputPath = GetAvailablePath(outputDirectory, FileNameSanitizer.Clean(task.Song.Name), extension);
            File.Move(task.PartPath, outputPath);
            task.OutputPath = outputPath;
        }

        if (_settings.WriteMetadata)
        {
            var cover = ncmMetadata?.CoverData ?? await _client.GetCoverAsync(task.Song.CoverUrl, token);
            await CompleteMetadataAsync(outputPath, task.Song, cover, token);
        }
        Update(task, () =>
        {
            task.OutputPath = outputPath;
            task.Progress = 100;
            task.State = DownloadState.Completed;
            task.Speed = "";
        });
    }

    private async Task DecodeLocalAsync(DownloadTask task)
    {
        var token = task.Cancellation.Token;
        var outputFormat = string.IsNullOrWhiteSpace(task.RequestedOutputFormat) ? "Original" : task.RequestedOutputFormat;
        var converting = !outputFormat.Equals("Original", StringComparison.OrdinalIgnoreCase);
        Update(task, () => { task.State = DownloadState.Decoding; task.Progress = 0; task.Error = ""; });
        var destination = Path.Combine(_settings.DownloadDirectory, "NCM 解码");
        var result = await NcmDecoder.DecodeAsync(task.SourcePath, destination, task.Song.Name,
            new Progress<double>(value => Update(task, () => task.Progress = converting ? value * 0.65 : value)), token);
        task.OutputPath = result.OutputPath;
        if (_settings.WriteMetadata)
        {
            var cover = result.Metadata.CoverData ?? await _client.GetCoverAsync(result.Metadata.CoverUrl, token);
            var song = string.IsNullOrWhiteSpace(task.Song.Artists) || task.Song.Artists == "本地 NCM"
                ? new SongItem { Name = result.Metadata.Title, Artists = result.Metadata.Artists, Album = result.Metadata.Album, Id = result.Metadata.MusicId }
                : task.Song;
            await CompleteMetadataAsync(result.OutputPath, song, cover, token);
        }

        var outputPath = result.OutputPath;
        var outputFormatName = result.Format;
        if (converting)
        {
            Update(task, () => task.ActualQuality = $"正在转换为 {outputFormat.ToUpperInvariant()}");
            var converted = await _conversionService.ConvertAsync(result.OutputPath, destination, null, outputFormat,
                new Progress<double>(value => Update(task, () => task.Progress = 65 + value * 0.35)), token);
            var tags = _tagService.Read(result.OutputPath);
            tags.FilePath = converted.OutputPath;
            _tagService.Save(tags, TagSettingsStore.Load());
            TryDelete(result.OutputPath);
            outputPath = converted.OutputPath;
            outputFormatName = converted.Format;
        }

        var finalPath = outputPath;
        var finalFormat = outputFormatName;
        Update(task, () =>
        {
            task.ActualQuality = converting ? $"{finalFormat.ToUpperInvariant()} · 已转换" :
                finalFormat.Equals("flac", StringComparison.OrdinalIgnoreCase) ? "无损 FLAC" : finalFormat.ToUpperInvariant();
            task.OutputPath = finalPath;
            task.DownloadedBytes = new FileInfo(finalPath).Length;
            task.TotalBytes = task.DownloadedBytes;
            task.Progress = 100;
            task.State = DownloadState.Completed;
        });
    }

    internal async Task CompleteMetadataAsync(string path, SongItem song, byte[]? fallbackCover, CancellationToken token)
    {
        try
        {
            var settings = TagSettingsStore.Load();
            var tags = _tagService.Read(path);
            if (string.IsNullOrWhiteSpace(tags.Title)) tags.Title = song.Name;
            var artists = string.IsNullOrWhiteSpace(song.Artists) || song.Artists == "本地 NCM" ? "" : song.Artists;
            if (string.IsNullOrWhiteSpace(tags.Artist)) tags.Artist = artists;
            if (string.IsNullOrWhiteSpace(tags.Album) && song.Album != "未知专辑") tags.Album = song.Album;
            if (string.IsNullOrWhiteSpace(tags.AlbumArtist)) tags.AlbumArtist = artists;

            var album = await GetAlbumDetailCachedAsync(song.AlbumId, token);
            if (tags.Year == 0) tags.Year = song.Year > 0 ? song.Year : (uint?)(album?.Album.PublishTime?.Year) ?? 0;
            if (tags.Track == 0) tags.Track = song.Track > 0 ? song.Track : album?.Songs.FirstOrDefault(track => track.Id == song.Id)?.Track ?? 0;
            if (tags.TrackCount == 0 && album is { Songs.Count: > 0 }) tags.TrackCount = (uint)album.Songs.Count;
            if (tags.Disc == 0) tags.Disc = song.Disc;
            if (string.IsNullOrWhiteSpace(tags.Album) && album is not null) tags.Album = album.Album.Name;

            if (!tags.HasCover)
            {
                var cover = fallbackCover is { Length: > 0 }
                    ? fallbackCover
                    : await _client.GetCoverAsync(string.IsNullOrWhiteSpace(song.CoverUrl) ? album?.Album.CoverUrl ?? "" : song.CoverUrl, token);
                if (cover is { Length: > 0 }) tags.CoverData = cover;
            }

            if (_settings.WriteLyrics && string.IsNullOrWhiteSpace(tags.Lyrics) && song.Id > 0)
            {
                var lyrics = await _client.GetLyricsAsync(song.Id, token);
                var processed = LyricProcessor.Process(lyrics, settings);
                if (!string.IsNullOrWhiteSpace(processed)) tags.Lyrics = processed;
            }

            _tagService.Save(tags, settings);
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            // 标签补全失败不影响已下载音轨的完整性。
        }
    }

    private async Task<AlbumDetail?> GetAlbumDetailCachedAsync(long albumId, CancellationToken token)
    {
        if (albumId <= 0) return null;
        if (_albumCache.TryGetValue(albumId, out var cached)) return cached;
        try
        {
            var detail = await _client.GetAlbumDetailAsync(albumId, token);
            _albumCache[albumId] = detail;
            return detail;
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            _albumCache[albumId] = null;
            return null;
        }
    }

    private static async Task VerifyDownloadedPartAsync(DownloadTask task, SongUrlInfo info, CancellationToken token)
    {
        var partPath = task.PartPath;
        if (!File.Exists(partPath)) throw new InvalidDataException("下载文件未生成。");
        var length = new FileInfo(partPath).Length;
        if (length <= 0) throw new InvalidDataException("下载内容为空。");
        // NCM 容器文件的接口 MD5 / 大小对应解密后的音轨，跳过原始容器校验。
        if (NcmDecoder.IsNcm(partPath)) return;
        if (info.Size > 0 && length != info.Size)
        {
            TryDelete(partPath);
            throw new InvalidDataException($"下载文件大小异常（期望 {info.Size} 字节，实际 {length} 字节）。");
        }
        if (info.Md5.Length == 32)
        {
            await using var stream = File.OpenRead(partPath);
            var hash = Convert.ToHexString(await MD5.HashDataAsync(stream, token)).ToLowerInvariant();
            if (!hash.Equals(info.Md5, StringComparison.OrdinalIgnoreCase))
            {
                TryDelete(partPath);
                throw new InvalidDataException("下载文件校验失败，请重试。");
            }
        }
    }

    private async Task DownloadToPartAsync(DownloadTask task, string url, CancellationToken token)
    {
        var resume = File.Exists(task.PartPath) && new FileInfo(task.PartPath).Length > 0;
        var outcome = await HttpDownloadEngine.DownloadAsync(
            _transport,
            url,
            task.PartPath,
            Math.Max(2, _settings.ConcurrentDownloads),
            resume,
            new Progress<long>(bytes => Update(task, () =>
            {
                task.DownloadedBytes = bytes;
                var total = task.TotalBytes;
                if (total > 0) task.Progress = Math.Clamp(bytes * 100d / total, 0, 99);
                if (!string.IsNullOrWhiteSpace(_transport.LastProtocol)) task.NetworkProtocol = _transport.LastProtocol;
            })),
            (downloaded, total) => Update(task, () =>
            {
                if (total > 0) task.TotalBytes = total;
                task.DownloadedBytes = downloaded;
                if (!string.IsNullOrWhiteSpace(_transport.LastProtocol)) task.NetworkProtocol = _transport.LastProtocol;
            }),
            token);
        Update(task, () =>
        {
            task.TotalBytes = outcome.TotalBytes;
            task.DownloadedBytes = outcome.TotalBytes;
            task.Progress = 100;
            if (!string.IsNullOrWhiteSpace(_transport.LastProtocol)) task.NetworkProtocol = _transport.LastProtocol;
        });
    }

    private string GetOutputDirectory(string artists, string album)
    {
        if (!_settings.OrganizeByArtist) return _settings.DownloadDirectory;
        var artist = FileNameSanitizer.Clean(artists.Split('/')[0]);
        var albumName = FileNameSanitizer.Clean(album);
        if (string.IsNullOrWhiteSpace(artist)) artist = "未知艺人";
        if (string.IsNullOrWhiteSpace(albumName)) albumName = "未知专辑";
        return Path.Combine(_settings.DownloadDirectory, artist, albumName);
    }

    private static async Task<string> DetectAudioExtensionAsync(string path, string fallback, CancellationToken token)
    {
        var header = new byte[16];
        await using var stream = File.OpenRead(path);
        var count = await stream.ReadAsync(header, token);
        var extension = NcmDecoder.DetectFormat(header.AsSpan(0, count));
        if (extension == "mp3" && !string.IsNullOrWhiteSpace(fallback)) return fallback.TrimStart('.').ToLowerInvariant();
        return extension;
    }

    private static string GetAvailablePath(string directory, string baseName, string extension)
    {
        if (string.IsNullOrWhiteSpace(baseName)) baseName = "未命名歌曲";
        var path = Path.Combine(directory, $"{baseName}.{extension}");
        var index = 2;
        while (File.Exists(path)) path = Path.Combine(directory, $"{baseName} ({index++}).{extension}");
        return path;
    }

    private static string FriendlyError(Exception error) => error switch
    {
        NetEaseApiException => error.Message,
        HttpRequestException => "网络连接失败，请检查网络或稍后重试。",
        TaskCanceledException => "请求超时，请稍后重试。",
        TimeoutException => "请求超时，请稍后重试。",
        UnauthorizedAccessException => "无法写入下载目录，请检查文件夹权限。",
        IOException => error.Message,
        InvalidDataException => error.Message,
        _ => error.Message
    };

    private static void TryDelete(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private void Update(DownloadTask task, Action action) => OnUi(action);

    private void OnUi(Action action)
    {
        if (_uiContext is null || SynchronizationContext.Current == _uiContext) action();
        else _uiContext.Post(_ => action(), null);
    }
}

internal sealed class DynamicConcurrencyLimiter
{
    private readonly object _sync = new();
    private readonly Queue<TaskCompletionSource<bool>> _waiters = new();
    private int _limit;
    private int _active;

    public DynamicConcurrencyLimiter(int limit) => _limit = Math.Clamp(limit, 1, 8);

    public async Task<Lease> EnterAsync(CancellationToken token)
    {
        TaskCompletionSource<bool>? waiter = null;
        lock (_sync)
        {
            if (_active < _limit) _active++;
            else
            {
                waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiters.Enqueue(waiter);
            }
        }
        if (waiter is not null)
        {
            await using (token.Register(() => waiter.TrySetCanceled(token)))
            {
                await waiter.Task.ConfigureAwait(false);
            }
        }
        return new Lease(this);
    }

    public void SetLimit(int limit)
    {
        lock (_sync)
        {
            _limit = limit;
            while (_active < _limit && _waiters.Count > 0)
            {
                if (_waiters.Dequeue().TrySetResult(true)) _active++;
            }
        }
    }

    private void Release()
    {
        lock (_sync)
        {
            _active = Math.Max(0, _active - 1);
            while (_active < _limit && _waiters.Count > 0)
            {
                if (_waiters.Dequeue().TrySetResult(true)) _active++;
            }
        }
    }

    internal sealed class Lease(DynamicConcurrencyLimiter owner) : IDisposable
    {
        private DynamicConcurrencyLimiter? _owner = owner;
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Release();
    }
}
