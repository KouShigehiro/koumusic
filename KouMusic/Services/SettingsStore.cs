using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace KouMusic.Services;

public sealed class AppSettings
{
    public string DownloadDirectory { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), "KouMusic");
    public int ConcurrentDownloads { get; set; } = 4;
    public string DefaultQuality { get; set; } = "lossless";
    public bool AutoDecode { get; set; } = true;
    public bool OrganizeByArtist { get; set; } = true;
    public bool WriteMetadata { get; set; } = true;
    public bool WriteLyrics { get; set; } = true;
    public bool PreferIpv6 { get; set; }
}

public sealed class CookieEntry
{
    public string Name { get; set; } = "";
    public string Value { get; set; } = "";
    public string Domain { get; set; } = "music.163.com";
    public string Path { get; set; } = "/";
    public bool Secure { get; set; }
}

public static class SettingsStore
{
    private static readonly string DataDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KouMusic");
    private static readonly string SettingsPath = Path.Combine(DataDirectory, "settings.json");
    private static readonly string SessionPath = Path.Combine(DataDirectory, "session.dat");
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static AppSettings Load()
    {
        try
        {
            if (!File.Exists(SettingsPath)) return new AppSettings();
            var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsPath)) ?? new AppSettings();
            settings.ConcurrentDownloads = Math.Clamp(settings.ConcurrentDownloads, 1, 8);
            if (string.IsNullOrWhiteSpace(settings.DownloadDirectory))
                settings.DownloadDirectory = new AppSettings().DownloadDirectory;
            return settings;
        }
        catch
        {
            return new AppSettings();
        }
    }

    public static void Save(AppSettings settings)
    {
        Directory.CreateDirectory(DataDirectory);
        File.WriteAllText(SettingsPath, JsonSerializer.Serialize(settings, JsonOptions), Encoding.UTF8);
    }

    public static void SaveCookies(IEnumerable<CookieEntry> cookies)
    {
        Directory.CreateDirectory(DataDirectory);
        var json = JsonSerializer.Serialize(cookies);
        var encrypted = ProtectedData.Protect(Encoding.UTF8.GetBytes(json), null, DataProtectionScope.CurrentUser);
        File.WriteAllBytes(SessionPath, encrypted);
    }

    public static IReadOnlyList<CookieEntry> LoadCookies()
    {
        try
        {
            if (!File.Exists(SessionPath)) return [];
            var json = Encoding.UTF8.GetString(ProtectedData.Unprotect(
                File.ReadAllBytes(SessionPath), null, DataProtectionScope.CurrentUser));
            return JsonSerializer.Deserialize<List<CookieEntry>>(json) ?? [];
        }
        catch
        {
            return [];
        }
    }

    public static void ClearCookies()
    {
        if (File.Exists(SessionPath)) File.Delete(SessionPath);
    }
}
