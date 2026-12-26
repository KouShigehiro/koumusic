using System.IO;
using System.Windows;
using System.Windows.Controls;
using KouMusic.Models;
using KouMusic.Services;
using Microsoft.Win32;

namespace KouMusic;

public partial class TagOptionsWindow : Window
{
    private readonly TagEditorSettings _settings;

    public TagOptionsWindow(TagEditorSettings settings)
    {
        InitializeComponent();
        var workArea = SystemParameters.WorkArea;
        Width = Math.Min(Width, workArea.Width);
        Height = Math.Min(Height, workArea.Height);
        _settings = settings;
        LoadForm(settings);
    }

    private void LoadForm(TagEditorSettings settings)
    {
        ArtistSeparatorBox.Text = settings.ArtistSeparator;
        SelectTag(Id3VersionCombo, settings.Id3Version.ToString());
        PictureSizeBox.Text = settings.PictureSizeLimitKB.ToString();
        PictureResolutionBox.Text = settings.PictureResolutionLimit.ToString();
        SelectTag(PictureFormatCombo, settings.PictureFormat);
        KeepTimestampCheck.IsChecked = settings.KeepFileTimestamp;
        IgnoreMp4Check.IsChecked = settings.IgnoreMp4Video;
        MinimumDurationBox.Text = settings.MinimumDurationSeconds.ToString();
        AllowedExtensionsBox.Text = settings.AllowedExtensions;

        SearchTitleCheck.IsChecked = settings.SearchUseTitle;
        SearchArtistCheck.IsChecked = settings.SearchUseArtist;
        SearchAlbumCheck.IsChecked = settings.SearchUseAlbum;
        SearchLimitBox.Text = settings.SearchResultLimit.ToString();
        AutoMatchThreadsBox.Text = settings.AutoMatchThreads.ToString();
        OverwriteExistingCheck.IsChecked = settings.OverwriteExisting;
        LoadMatchFields(settings.AutoMatchFields);

        DownloadTranslationCheck.IsChecked = settings.DownloadTranslation;
        DontDownloadOriginalCheck.IsChecked = settings.DontDownloadOriginal;
        SelectTag(LyricFormatCombo, settings.LyricFormat.ToString());
        LyricConnectorBox.Text = settings.LyricConnector.Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t");
        ReformatTimestampsCheck.IsChecked = settings.ReformatTimestamps;
        RemoveTimestampsCheck.IsChecked = settings.RemoveTimestamps;
        RemoveBlankLinesCheck.IsChecked = settings.RemoveBlankLines;
        RemoveHeaderTagsCheck.IsChecked = settings.RemoveHeaderTags;
        SelectTag(LrcEncodingCombo, settings.LrcEncoding);
        SaveLrcDirectoryBox.Text = settings.SaveLrcDirectory;
        SaveLrcWithTagsCheck.IsChecked = settings.SaveLrcWithTags;
    }

    private void LoadMatchFields(TagFields fields)
    {
        MatchTitleCheck.IsChecked = fields.HasFlag(TagFields.Title);
        MatchArtistCheck.IsChecked = fields.HasFlag(TagFields.Artist);
        MatchAlbumCheck.IsChecked = fields.HasFlag(TagFields.Album);
        MatchYearCheck.IsChecked = fields.HasFlag(TagFields.Year);
        MatchTrackCheck.IsChecked = fields.HasFlag(TagFields.Track);
        MatchDiscCheck.IsChecked = fields.HasFlag(TagFields.Disc);
        MatchCoverCheck.IsChecked = fields.HasFlag(TagFields.Cover);
        MatchLyricsCheck.IsChecked = fields.HasFlag(TagFields.Lyrics);
    }

    private TagFields SelectedMatchFields()
    {
        var fields = TagFields.None;
        if (MatchTitleCheck.IsChecked == true) fields |= TagFields.Title;
        if (MatchArtistCheck.IsChecked == true) fields |= TagFields.Artist;
        if (MatchAlbumCheck.IsChecked == true) fields |= TagFields.Album;
        if (MatchYearCheck.IsChecked == true) fields |= TagFields.Year;
        if (MatchTrackCheck.IsChecked == true) fields |= TagFields.Track;
        if (MatchDiscCheck.IsChecked == true) fields |= TagFields.Disc;
        if (MatchCoverCheck.IsChecked == true) fields |= TagFields.Cover;
        if (MatchLyricsCheck.IsChecked == true) fields |= TagFields.Lyrics;
        return fields;
    }

    private void OK_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            _settings.ArtistSeparator = ArtistSeparatorBox.Text;
            _settings.Id3Version = int.Parse(SelectedTag(Id3VersionCombo));
            _settings.PictureSizeLimitKB = ReadNumber(PictureSizeBox, "封面大小上限", 1, 102400);
            _settings.PictureResolutionLimit = ReadNumber(PictureResolutionBox, "封面分辨率上限", 0, 100000);
            _settings.PictureFormat = SelectedTag(PictureFormatCombo);
            _settings.KeepFileTimestamp = KeepTimestampCheck.IsChecked == true;
            _settings.IgnoreMp4Video = IgnoreMp4Check.IsChecked == true;
            _settings.MinimumDurationSeconds = ReadNumber(MinimumDurationBox, "最短时长", 0, 86400);
            if (string.IsNullOrWhiteSpace(AllowedExtensionsBox.Text)) throw new InvalidOperationException("请至少保留一个音频扩展名。");
            _settings.AllowedExtensions = AllowedExtensionsBox.Text.Trim();

            if (SearchTitleCheck.IsChecked != true && SearchArtistCheck.IsChecked != true && SearchAlbumCheck.IsChecked != true)
                throw new InvalidOperationException("自动匹配至少需要使用标题、艺术家或专辑中的一项。");
            _settings.SearchUseTitle = SearchTitleCheck.IsChecked == true;
            _settings.SearchUseArtist = SearchArtistCheck.IsChecked == true;
            _settings.SearchUseAlbum = SearchAlbumCheck.IsChecked == true;
            _settings.SearchResultLimit = ReadNumber(SearchLimitBox, "搜索结果数量", 1, 50);
            _settings.AutoMatchThreads = ReadNumber(AutoMatchThreadsBox, "并发匹配任务数", 1, 8);
            _settings.OverwriteExisting = OverwriteExistingCheck.IsChecked == true;
            _settings.AutoMatchFields = SelectedMatchFields();
            if (_settings.AutoMatchFields == TagFields.None) throw new InvalidOperationException("请至少选择一个自动写入字段。");

            _settings.DownloadTranslation = DownloadTranslationCheck.IsChecked == true;
            _settings.DontDownloadOriginal = DontDownloadOriginalCheck.IsChecked == true;
            _settings.LyricFormat = int.Parse(SelectedTag(LyricFormatCombo));
            _settings.LyricConnector = LyricConnectorBox.Text.Replace("\\r\\n", "\n").Replace("\\n", "\n").Replace("\\r", "\r").Replace("\\t", "\t");
            _settings.ReformatTimestamps = ReformatTimestampsCheck.IsChecked == true;
            _settings.RemoveTimestamps = RemoveTimestampsCheck.IsChecked == true;
            _settings.RemoveBlankLines = RemoveBlankLinesCheck.IsChecked == true;
            _settings.RemoveHeaderTags = RemoveHeaderTagsCheck.IsChecked == true;
            _settings.LrcEncoding = SelectedTag(LrcEncodingCombo);
            _settings.SaveLrcDirectory = SaveLrcDirectoryBox.Text.Trim();
            _settings.SaveLrcWithTags = SaveLrcWithTagsCheck.IsChecked == true;
            TagSettingsStore.Save(_settings);
            DialogResult = true;
        }
        catch (Exception error) when (error is FormatException or InvalidOperationException or OverflowException)
        {
            MessageBox.Show(this, error.Message, "选项无效", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private static int ReadNumber(TextBox box, string name, int minimum, int maximum)
    {
        if (!int.TryParse(box.Text, out var value) || value < minimum || value > maximum)
            throw new InvalidOperationException($"{name}必须是 {minimum}–{maximum} 之间的整数。");
        return value;
    }

    private static void SelectTag(ComboBox combo, string? tag)
    {
        foreach (var item in combo.Items.OfType<ComboBoxItem>())
            if (string.Equals(item.Tag as string, tag, StringComparison.OrdinalIgnoreCase)) { combo.SelectedItem = item; return; }
        combo.SelectedIndex = 0;
    }

    private static string SelectedTag(ComboBox combo) => (combo.SelectedItem as ComboBoxItem)?.Tag as string ?? "";

    private void BrowseLrcDirectory_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "选择 LRC 保存目录" };
        if (Directory.Exists(SaveLrcDirectoryBox.Text)) dialog.InitialDirectory = SaveLrcDirectoryBox.Text;
        if (dialog.ShowDialog(this) == true) SaveLrcDirectoryBox.Text = dialog.FolderName;
    }

    private void Defaults_Click(object sender, RoutedEventArgs e) => LoadForm(new TagEditorSettings());
    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
