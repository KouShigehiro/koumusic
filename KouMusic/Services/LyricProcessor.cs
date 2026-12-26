using System.Text.RegularExpressions;
using KouMusic.Models;

namespace KouMusic.Services;

public static class LyricProcessor
{
    private static readonly Regex TimestampRegex = new(
        @"\[(?<minutes>\d+):(?<seconds>\d{1,2})(?:[.:](?<fraction>\d+))?\]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex HeaderLineRegex = new(
        @"^\s*\[[A-Za-z][A-Za-z0-9_-]*:[^\]\r\n]*\]\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static string Process(LyricResult lyrics, TagEditorSettings settings)
    {
        ArgumentNullException.ThrowIfNull(lyrics);
        return Process(lyrics.Original, lyrics.Translated, settings);
    }

    public static string Process(string? original, string? translated, TagEditorSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        string text;
        if (settings.LyricFormat == 0)
            text = NormalizeNewLines(original);
        else if (settings.LyricFormat == 2)
            text = NormalizeNewLines(string.IsNullOrWhiteSpace(translated) ? original : translated);
        else
        {
            var includeOriginal = !settings.DontDownloadOriginal || string.IsNullOrWhiteSpace(translated);
            var includeTranslation = settings.DownloadTranslation && !string.IsNullOrWhiteSpace(translated);
            text = includeOriginal && includeTranslation
                ? Combine(original, translated, settings.LyricConnector)
                : includeTranslation
                    ? NormalizeNewLines(translated)
                    : includeOriginal
                        ? NormalizeNewLines(original)
                        : "";
        }

        if (settings.ReformatTimestamps) text = NormalizeTimestamps(text);
        if (settings.RemoveHeaderTags) text = RemoveHeaderTags(text);
        if (settings.RemoveTimestamps) text = RemoveTimestamps(text);
        if (settings.RemoveBlankLines) text = RemoveBlankLines(text);
        return text;
    }

    public static string Combine(string? original, string? translated, string connector = "\n", bool interleave = false)
    {
        original = NormalizeNewLines(original);
        translated = NormalizeNewLines(translated);
        if (string.IsNullOrWhiteSpace(original)) return translated;
        if (string.IsNullOrWhiteSpace(translated)) return original;
        if (!interleave) return original + (connector ?? "\n") + translated;

        var originalLines = original.Split('\n');
        var translatedLines = translated.Split('\n');
        var lines = new List<string>(originalLines.Length + translatedLines.Length);
        for (var index = 0; index < Math.Max(originalLines.Length, translatedLines.Length); index++)
        {
            if (index < originalLines.Length) lines.Add(originalLines[index]);
            if (index < translatedLines.Length) lines.Add(translatedLines[index]);
        }
        return string.Join("\n", lines);
    }

    public static string NormalizeTimestamps(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        return TimestampRegex.Replace(NormalizeNewLines(text), match =>
        {
            if (!long.TryParse(match.Groups["minutes"].Value, out var minutes) ||
                !long.TryParse(match.Groups["seconds"].Value, out var seconds)) return match.Value;
            var fraction = match.Groups["fraction"].Value;
            var milliseconds = 0;
            if (fraction.Length > 0)
            {
                var normalizedFraction = fraction.Length > 3 ? fraction[..3] : fraction.PadRight(3, '0');
                _ = int.TryParse(normalizedFraction, out milliseconds);
            }

            try
            {
                var totalMilliseconds = checked((minutes * 60 + seconds) * 1000 + milliseconds);
                var totalMinutes = totalMilliseconds / 60000;
                var remaining = totalMilliseconds % 60000;
                return $"[{totalMinutes:00}:{remaining / 1000:00}.{remaining % 1000:000}]";
            }
            catch (OverflowException)
            {
                return match.Value;
            }
        });
    }

    public static string RemoveTimestamps(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var value = TimestampRegex.Replace(NormalizeNewLines(text), "");
        return string.Join("\n", value.Split('\n').Select(line => line.TrimStart()));
    }

    public static string RemoveBlankLines(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        return string.Join("\n", NormalizeNewLines(text).Split('\n').Where(line => !string.IsNullOrWhiteSpace(line)));
    }

    public static string RemoveHeaderTags(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        return string.Join("\n", NormalizeNewLines(text).Split('\n').Where(line => !HeaderLineRegex.IsMatch(line)));
    }

    private static string NormalizeNewLines(string? text) =>
        string.IsNullOrEmpty(text) ? "" : text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
}
