using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace KouMusic.Models;

public sealed record QualityOption(string Level, string Name, string Description, bool Vip = false)
{
    public string DisplayName => Vip ? $"{Name}  ·  VIP" : Name;
    public override string ToString() => DisplayName;

    public static readonly IReadOnlyList<QualityOption> All =
    [
        new("standard", "标准音质", "128 kbps MP3"),
        new("higher", "较高音质", "192 kbps MP3"),
        new("exhigh", "极高音质", "320 kbps MP3"),
        new("lossless", "无损音质", "FLAC · CD 品质", true),
        new("hires", "高解析度无损", "Hi-Res FLAC", true),
        new("jyeffect", "高清臻音", "高清臻音", true),
        new("sky", "沉浸环绕声", "沉浸环绕声", true),
        new("dolby", "臻音全景声", "杜比全景声", true),
        new("jymaster", "超清母带", "Master 品质", true)
    ];

    public static QualityOption FromLevel(string? level) =>
        All.FirstOrDefault(q => q.Level == level) ?? All[0];
}

public sealed class SongItem
{
    public long Id { get; set; }
    public long AlbumId { get; set; }
    public string Name { get; set; } = "";
    public string Artists { get; set; } = "未知艺人";
    public string Album { get; set; } = "未知专辑";
    public long DurationMs { get; set; }
    public uint Year { get; set; }
    public uint Track { get; set; }
    public uint Disc { get; set; }
    public string CoverUrl { get; set; } = "";
    public string DisplayId => Id > 0 ? Id.ToString() : "本地";
    public string Duration => DurationMs > 0
        ? $"{TimeSpan.FromMilliseconds(DurationMs):m\\:ss}"
        : "--:--";
}

public sealed class ArtistItem
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public string AvatarUrl { get; set; } = "";
    public string AliasText { get; set; } = "";
    public int AlbumCount { get; set; }
    public int MusicCount { get; set; }
    public string Subtitle => string.Join(" · ", new[]
    {
        AliasText,
        AlbumCount > 0 ? $"{AlbumCount} 张专辑" : "",
        MusicCount > 0 ? $"{MusicCount} 首歌曲" : ""
    }.Where(value => !string.IsNullOrWhiteSpace(value)));
    public string Initial => Name.Length > 0 ? Name[..1] : "?";
}

public sealed class AlbumItem
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public string CoverUrl { get; set; } = "";
    public string ArtistName { get; set; } = "";
    public string Company { get; set; } = "";
    public DateTime? PublishTime { get; set; }
    public int Size { get; set; }
    public string PublishText => PublishTime?.ToString("yyyy-MM-dd") ?? "--";
    public string SizeText => Size > 0 ? $"{Size} 首" : "";
    public string CompanyText => string.IsNullOrWhiteSpace(Company) ? "未标注发行方" : Company;
    public string BulkSongCountText => Size > 0 ? $"{Size} 首" : "";
}

public sealed class AlbumDetail
{
    public AlbumItem Album { get; set; } = new();
    public IReadOnlyList<SongItem> Songs { get; set; } = [];
    public string Description { get; set; } = "";
}

public sealed record ArtistAlbumPage(IReadOnlyList<AlbumItem> Albums, bool More);

public sealed class ArtistCatalog
{
    public ArtistItem Artist { get; set; } = new();
    public IReadOnlyList<AlbumItem> Albums { get; set; } = [];
    public IReadOnlyDictionary<long, IReadOnlyList<SongItem>> AlbumSongs { get; set; } =
        new Dictionary<long, IReadOnlyList<SongItem>>();
    public IReadOnlyList<SongItem> AllSongs
    {
        get
        {
            var result = new List<SongItem>();
            var seen = new HashSet<long>();
            foreach (var album in Albums)
            {
                if (!AlbumSongs.TryGetValue(album.Id, out var songs)) continue;
                foreach (var song in songs)
                    if (seen.Add(song.Id)) result.Add(song);
            }
            return result;
        }
    }
}

public sealed class PlaylistItem
{    public long Id { get; set; }
    public string Name { get; set; } = "";
    public string CoverUrl { get; set; } = "";
    public int TrackCount { get; set; }
    public string Creator { get; set; } = "";
    public string Description => $"{TrackCount} 首歌曲 · {Creator}";
}

public sealed class AccountProfile
{
    public long UserId { get; set; }
    public string Nickname { get; set; } = "";
    public string AvatarUrl { get; set; } = "";
    public int VipType { get; set; }
    public string VipLabel => VipType > 0 ? "VIP" : "";
}

public sealed record QrLoginSession(string Key, string Url);

public enum QrLoginStatus
{
    Waiting,
    Scanned,
    Success,
    Expired
}

public sealed record QrLoginResult(QrLoginStatus Status, string Message, int Code);

public sealed class SongUrlInfo
{
    public long Id { get; set; }
    public string Url { get; set; } = "";
    public string Level { get; set; } = "standard";
    public string Type { get; set; } = "mp3";
    public long Size { get; set; }
    public int Bitrate { get; set; }
    public string Md5 { get; set; } = "";
    public string QualityName => QualityOption.FromLevel(Level).Name;
}

public enum DownloadState
{
    Queued,
    Downloading,
    Paused,
    Decoding,
    Completed,
    Failed,
    Canceled
}

public sealed class DownloadTask : INotifyPropertyChanged
{
    private DownloadState _state;
    private double _progress;
    private long _downloadedBytes;
    private long _totalBytes;
    private string _speed = "";
    private string _networkProtocol = "";
    private string _actualQuality = "";
    private string _error = "";
    private string _outputPath = "";

    public Guid Id { get; } = Guid.NewGuid();
    public SongItem Song { get; init; } = new();
    public string RequestedQuality { get; init; } = "lossless";
    public string RequestedOutputFormat { get; init; } = "Original";
    public string SourcePath { get; init; } = "";
    public bool IsLocalDecode => !string.IsNullOrEmpty(SourcePath);
    public CancellationTokenSource Cancellation { get; set; } = new();
    public bool PauseRequested { get; set; }
    public string PartPath { get; set; } = "";

    public DownloadState State
    {
        get => _state;
        set { _state = value; OnPropertyChanged(); OnPropertyChanged(nameof(StateText)); OnPropertyChanged(nameof(IsActive)); OnPropertyChanged(nameof(IsFinished)); OnPropertyChanged(nameof(CanRetry)); }
    }

    public double Progress
    {
        get => _progress;
        set { _progress = value; OnPropertyChanged(); OnPropertyChanged(nameof(ProgressText)); }
    }

    public long DownloadedBytes
    {
        get => _downloadedBytes;
        set { _downloadedBytes = value; OnPropertyChanged(); OnPropertyChanged(nameof(SizeText)); }
    }

    public long TotalBytes
    {
        get => _totalBytes;
        set { _totalBytes = value; OnPropertyChanged(); OnPropertyChanged(nameof(SizeText)); }
    }

    public string Speed
    {
        get => _speed;
        set { _speed = value; OnPropertyChanged(); }
    }

    public string ActualQuality
    {
        get => _actualQuality;
        set { _actualQuality = value; OnPropertyChanged(); }
    }

    public string Error
    {
        get => _error;
        set { _error = value; OnPropertyChanged(); }
    }

    public string OutputPath
    {
        get => _outputPath;
        set { _outputPath = value; OnPropertyChanged(); }
    }

    public string RequestedQualityName => QualityOption.FromLevel(RequestedQuality).Name;
    public string StateText => State switch
    {
        DownloadState.Queued => "等待中",
        DownloadState.Downloading => "正在下载",
        DownloadState.Paused => "暂停中",
        DownloadState.Decoding => "解码与整理中",
        DownloadState.Completed => "已下载",
        DownloadState.Failed => "失败",
        DownloadState.Canceled => "已取消",
        _ => ""
    };
    public string ProgressText => $"{Progress:0}%";
    public string SizeText => TotalBytes > 0
        ? $"{FormatBytes(DownloadedBytes)} / {FormatBytes(TotalBytes)}"
        : FormatBytes(DownloadedBytes);
    public bool IsActive => State is DownloadState.Downloading or DownloadState.Decoding;
    public bool IsFinished => State is DownloadState.Completed or DownloadState.Failed or DownloadState.Canceled;
    public bool CanRetry => State is DownloadState.Failed or DownloadState.Canceled;

    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "0 MB";
        string[] units = ["B", "KB", "MB", "GB"];
        var index = Math.Min((int)(Math.Log(bytes, 1024)), units.Length - 1);
        return $"{bytes / Math.Pow(1024, index):0.0} {units[index]}";
    }

    public static string FormatSpeed(double bytesPerSecond)
    {
        if (double.IsNaN(bytesPerSecond) || bytesPerSecond <= 0) return "0.0 B/s";
        if (bytesPerSecond < 1024) return $"{bytesPerSecond:0.0} B/s";
        if (bytesPerSecond < 1024 * 1024) return $"{bytesPerSecond / 1024:0.0} KB/s";
        if (bytesPerSecond < 1024 * 1024 * 1024) return $"{bytesPerSecond / (1024 * 1024):0.0} MB/s";
        return $"{bytesPerSecond / (1024 * 1024 * 1024):0.00} GB/s";
    }

    public string NetworkProtocol
    {
        get => _networkProtocol;
        set { _networkProtocol = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasNetworkProtocol)); }
    }

    public bool HasNetworkProtocol => !string.IsNullOrWhiteSpace(NetworkProtocol);

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
