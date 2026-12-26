using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;

namespace KouMusic.Models;

[Flags]
public enum TagFields
{
    None = 0,
    Title = 1,
    Artist = 2,
    Album = 4,
    Year = 8,
    Track = 16,
    Disc = 32,
    Genre = 64,
    AlbumArtist = 128,
    Composer = 256,
    Lyricist = 512,
    Comment = 1024,
    Lyrics = 2048,
    Cover = 4096,
    TrackCount = 8192,
    DiscCount = 16384,
    All = Title | Artist | Album | Year | Track | Disc | Genre | AlbumArtist | Composer |
          Lyricist | Comment | Lyrics | Cover | TrackCount | DiscCount
}

public sealed class AudioTagItem : INotifyPropertyChanged
{
    private string _title = "", _artist = "", _album = "", _albumArtist = "", _composer = "", _lyricist = "", _genre = "", _comment = "", _lyrics = "";
    private uint _year, _track, _trackCount, _disc, _discCount;
    private byte[]? _coverData;
    private bool _isDirty;

    public string FilePath { get; set; } = "";
    public string FileName => Path.GetFileName(FilePath);
    public string DirectoryName => Path.GetDirectoryName(FilePath) ?? "";
    public string TagTypes { get; set; } = "";
    public int BitsPerSample { get; set; }
    public int Channels { get; set; }
    public int SampleRate { get; set; }
    public int Bitrate { get; set; }
    public TimeSpan Duration { get; set; }
    public DateTime LastWriteTime { get; set; }
    public string DurationText => Duration.TotalSeconds > 0 ? $"{Duration:mm\\:ss}" : "--:--";
    public string SampleRateText => SampleRate > 0 ? $"{SampleRate / 1000d:0.0} kHz" : "";
    public string BitrateText => Bitrate > 0 ? $"{Bitrate} kbps" : "";
    public bool HasCover => CoverData is { Length: > 0 };

    public string Title { get => _title; set => Set(ref _title, value); }
    public string Artist { get => _artist; set => Set(ref _artist, value); }
    public string Album { get => _album; set => Set(ref _album, value); }
    public string AlbumArtist { get => _albumArtist; set => Set(ref _albumArtist, value); }
    public string Composer { get => _composer; set => Set(ref _composer, value); }
    public string Lyricist { get => _lyricist; set => Set(ref _lyricist, value); }
    public string Genre { get => _genre; set => Set(ref _genre, value); }
    public string Comment { get => _comment; set => Set(ref _comment, value); }
    public string Lyrics { get => _lyrics; set => Set(ref _lyrics, value); }
    public uint Year { get => _year; set => Set(ref _year, value); }
    public uint Track { get => _track; set => Set(ref _track, value); }
    public uint TrackCount { get => _trackCount; set => Set(ref _trackCount, value); }
    public uint Disc { get => _disc; set => Set(ref _disc, value); }
    public uint DiscCount { get => _discCount; set => Set(ref _discCount, value); }
    public byte[]? CoverData
    {
        get => _coverData;
        set { _coverData = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasCover)); IsDirty = true; }
    }
    public bool IsDirty { get => _isDirty; set { _isDirty = value; OnPropertyChanged(); } }

    public AudioTagItem Snapshot() => new()
    {
        FilePath = FilePath,
        TagTypes = TagTypes,
        Title = Title,
        Artist = Artist,
        Album = Album,
        AlbumArtist = AlbumArtist,
        Composer = Composer,
        Lyricist = Lyricist,
        Genre = Genre,
        Comment = Comment,
        Lyrics = Lyrics,
        Year = Year,
        Track = Track,
        TrackCount = TrackCount,
        Disc = Disc,
        DiscCount = DiscCount,
        CoverData = CoverData?.ToArray(),
        BitsPerSample = BitsPerSample,
        Channels = Channels,
        SampleRate = SampleRate,
        Bitrate = Bitrate,
        Duration = Duration,
        LastWriteTime = LastWriteTime,
        IsDirty = this.IsDirty
    };

    public void Restore(AudioTagItem snapshot)
    {
        Title = snapshot.Title;
        Artist = snapshot.Artist;
        Album = snapshot.Album;
        AlbumArtist = snapshot.AlbumArtist;
        Composer = snapshot.Composer;
        Lyricist = snapshot.Lyricist;
        Genre = snapshot.Genre;
        Comment = snapshot.Comment;
        Lyrics = snapshot.Lyrics;
        Year = snapshot.Year;
        Track = snapshot.Track;
        TrackCount = snapshot.TrackCount;
        Disc = snapshot.Disc;
        DiscCount = snapshot.DiscCount;
        CoverData = snapshot.CoverData?.ToArray();
        IsDirty = snapshot.IsDirty;
    }

    private void Set<T>(ref T field, T value)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        IsDirty = true;
        OnPropertyChanged();
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class TagEditorSettings
{
    public string ArtistSeparator { get; set; } = "/";
    public int Id3Version { get; set; } = 3;
    public int PictureSizeLimitKB { get; set; } = 10000;
    public int PictureResolutionLimit { get; set; } = 4000;
    public string PictureFormat { get; set; } = "AUTO";
    public bool SearchUseTitle { get; set; } = true;
    public bool SearchUseArtist { get; set; } = true;
    public bool SearchUseAlbum { get; set; } = true;
    public int SearchResultLimit { get; set; } = 50;
    public bool DownloadTranslation { get; set; } = true;
    public bool DontDownloadOriginal { get; set; }
    public int LyricFormat { get; set; } = 1;
    public string LyricConnector { get; set; } = "\n";
    public bool ReformatTimestamps { get; set; } = true;
    public bool RemoveTimestamps { get; set; }
    public bool RemoveBlankLines { get; set; }
    public bool RemoveHeaderTags { get; set; }
    public string LrcEncoding { get; set; } = "UTF-8";
    public string SaveLrcDirectory { get; set; } = "";
    public bool SaveLrcWithTags { get; set; }
    public bool KeepFileTimestamp { get; set; }
    public bool IgnoreMp4Video { get; set; } = true;
    public int MinimumDurationSeconds { get; set; }
    public string AllowedExtensions { get; set; } = ".flac;.mp3;.m4a;.mp4;.ogg;.opus;.wav;.aiff;.aif;.wma;.ape;.wv";
    public string NcmOutputFormat { get; set; } = "Original";
    public int AutoMatchThreads { get; set; } = 4;
    public bool OverwriteExisting { get; set; }
    public TagFields AutoMatchFields { get; set; } = TagFields.Title | TagFields.Artist | TagFields.Album |
        TagFields.Year | TagFields.Track | TagFields.Disc | TagFields.Cover | TagFields.Lyrics;
}

public sealed record LyricResult(string Original, string Translated);

public sealed record AudioConversionResult(string OutputPath, string Format, bool Converted);
