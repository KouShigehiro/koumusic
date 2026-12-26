using System.IO;
using System.Text;
using System.Text.Json;
using KouMusic.Models;

namespace KouMusic.Services;

public static class TagSettingsStore
{
    private static readonly string DataDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KouMusic");
    private static readonly string SettingsPath = Path.Combine(DataDirectory, "tag-settings.json");
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static TagEditorSettings Load()
    {
        try
        {
            return File.Exists(SettingsPath)
                ? JsonSerializer.Deserialize<TagEditorSettings>(File.ReadAllText(SettingsPath, Encoding.UTF8)) ?? new TagEditorSettings()
                : new TagEditorSettings();
        }
        catch
        {
            return new TagEditorSettings();
        }
    }

    public static void Save(TagEditorSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        Directory.CreateDirectory(DataDirectory);
        File.WriteAllText(SettingsPath, JsonSerializer.Serialize(settings, JsonOptions), new UTF8Encoding(false));
    }
}
