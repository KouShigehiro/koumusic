using System.Globalization;
using System.IO;
using System.Text;
using KouMusic.Models;

namespace KouMusic.Services;

public sealed record TagMatchData(SongItem Song, byte[]? Cover, LyricResult Lyrics);

public static class TagMatchService
{
    public static async Task<TagMatchData?> FindAsync(
        NetEaseClient client,
        AudioTagItem item,
        TagEditorSettings settings,
        bool includeCover,
        bool includeLyrics,
        CancellationToken cancellationToken = default)
    {
        var title = string.IsNullOrWhiteSpace(item.Title) ? Path.GetFileNameWithoutExtension(item.FilePath) : item.Title;
        var parts = new List<string>();
        if (settings.SearchUseTitle && !string.IsNullOrWhiteSpace(title)) parts.Add(title);
        if (settings.SearchUseArtist && !string.IsNullOrWhiteSpace(item.Artist)) parts.Add(item.Artist);
        if (settings.SearchUseAlbum && !string.IsNullOrWhiteSpace(item.Album)) parts.Add(item.Album);
        if (parts.Count == 0) parts.Add(title);
        var songs = await client.SearchSongsAsync(string.Join(' ', parts), cancellationToken);
        var match = songs.Take(Math.Clamp(settings.SearchResultLimit, 1, 50))
            .Select(song => new { Song = song, Score = Score(item, title, song) })
            .OrderByDescending(result => result.Score)
            .FirstOrDefault();
        if (match is null || match.Score < 0.42) return null;

        var coverTask = includeCover
            ? client.GetCoverAsync(match.Song.CoverUrl, cancellationToken)
            : Task.FromResult<byte[]?>(null);
        var lyricTask = includeLyrics ? GetLyricsSafelyAsync(client, match.Song.Id, cancellationToken) : Task.FromResult(new LyricResult("", ""));
        await Task.WhenAll(coverTask, lyricTask);
        return new TagMatchData(match.Song, await coverTask, await lyricTask);
    }

    private static async Task<LyricResult> GetLyricsSafelyAsync(NetEaseClient client, long songId, CancellationToken token)
    {
        try { return await client.GetLyricsAsync(songId, token); }
        catch (NetEaseApiException) { return new LyricResult("", ""); }
    }

    private static double Score(AudioTagItem item, string title, SongItem song)
    {
        var titleScore = Similarity(title, song.Name);
        var artistScore = string.IsNullOrWhiteSpace(item.Artist) ? 0.65 : Similarity(item.Artist, song.Artists);
        var albumScore = string.IsNullOrWhiteSpace(item.Album) ? 0.5 : Similarity(item.Album, song.Album);
        var score = titleScore * 0.68 + artistScore * 0.25 + albumScore * 0.07;
        if (Normalize(title) == Normalize(song.Name)) score += 0.15;
        if (item.Duration.TotalSeconds > 0 && song.DurationMs > 0 &&
            Math.Abs(item.Duration.TotalSeconds - song.DurationMs / 1000d) <= 3) score += 0.08;
        return score;
    }

    public static double Similarity(string? left, string? right)
    {
        var a = Normalize(left);
        var b = Normalize(right);
        if (a.Length == 0 || b.Length == 0) return 0;
        if (a == b) return 1;
        if (a.Contains(b, StringComparison.Ordinal) || b.Contains(a, StringComparison.Ordinal))
            return Math.Min(a.Length, b.Length) / (double)Math.Max(a.Length, b.Length) * 0.95;
        var distance = Levenshtein(a, b);
        return 1 - distance / (double)Math.Max(a.Length, b.Length);
    }

    private static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var result = new StringBuilder(value.Length);
        foreach (var rune in value.ToLowerInvariant().EnumerateRunes())
            if (Rune.IsLetterOrDigit(rune)) result.Append(rune.ToString());
        return result.ToString();
    }

    private static int Levenshtein(string left, string right)
    {
        var previous = new int[right.Length + 1];
        var current = new int[right.Length + 1];
        for (var j = 0; j <= right.Length; j++) previous[j] = j;
        for (var i = 1; i <= left.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= right.Length; j++)
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1),
                    previous[j - 1] + (left[i - 1] == right[j - 1] ? 0 : 1));
            (previous, current) = (current, previous);
        }
        return previous[right.Length];
    }
}
