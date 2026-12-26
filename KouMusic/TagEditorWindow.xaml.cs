using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using KouMusic.Models;
using KouMusic.Services;
using Microsoft.Win32;

namespace KouMusic;

public partial class TagEditorWindow : Window
{
    private const string MixedValue = "〈多个值〉";
    private readonly NetEaseClient _client;
    private readonly AudioTagService _tagService = new();
    private readonly ObservableCollection<AudioTagItem> _files = [];
    private readonly Stack<UndoBatch> _undo = new();
    private readonly CancellationTokenSource _closingCancellation = new();
    private TagEditorSettings _settings;
    private bool _busy;

    public TagEditorWindow(NetEaseClient client, IEnumerable<string>? initialFiles = null)
    {
        InitializeComponent();
        var workArea = SystemParameters.WorkArea;
        Width = Math.Min(Width, workArea.Width);
        Height = Math.Min(Height, workArea.Height);
        _client = client;
        _settings = TagSettingsStore.Load();
        AudioList.ItemsSource = _files;
        Loaded += async (_, _) =>
        {
            if (initialFiles is not null) await AddFilesAsync(initialFiles);
            if (AudioList.Items.Count > 0) AudioList.SelectedIndex = 0;
        };
    }

    public void AddFiles(IEnumerable<string> paths) => _ = AddFilesAsync(paths);

    private async Task AddFilesAsync(IEnumerable<string> paths)
    {
        if (_busy) { Status("请等待当前任务完成"); return; }
        var candidates = ExpandAudioPaths(paths).Where(path => !_files.Any(item =>
            item.FilePath.Equals(path, StringComparison.OrdinalIgnoreCase))).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (candidates.Count == 0) { Status("没有新的受支持音频文件"); return; }
        SetBusy(true);
        var errors = new List<string>();
        var added = 0;
        try
        {
            for (var i = 0; i < candidates.Count; i++)
            {
                var path = candidates[i];
                WorkProgress.Value = i * 100d / candidates.Count;
                Status($"正在读取标签 {i + 1}/{candidates.Count}：{Path.GetFileName(path)}");
                try
                {
                    var item = await _tagService.ReadAsync(path, _closingCancellation.Token);
                    if (_settings.MinimumDurationSeconds > 0 && item.Duration.TotalSeconds < _settings.MinimumDurationSeconds) continue;
                    _files.Add(item);
                    added++;
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    errors.Add($"{Path.GetFileName(path)}：{error.Message}");
                }
            }
        }
        finally { SetBusy(false); }
        EmptyPanel.Visibility = _files.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        FileSummary.Text = $"{_files.Count} 个文件 · {_files.Count(item => item.IsDirty)} 个未保存";
        if (_files.Count > 0 && AudioList.SelectedItems.Count == 0) AudioList.SelectedIndex = _files.Count - added;
        WorkProgress.Value = 100;
        Status(errors.Count == 0 ? $"已添加 {added} 个文件" : $"已添加 {added} 个文件，{errors.Count} 个读取失败：{string.Join("；", errors.Take(2))}");
    }

    private IReadOnlyList<string> ExpandAudioPaths(IEnumerable<string> paths)
    {
        var extensions = _settings.AllowedExtensions.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(extension => extension.StartsWith('.') ? extension : "." + extension).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        foreach (var path in paths)
        {
            try
            {
                if (File.Exists(path) && extensions.Contains(Path.GetExtension(path))) result.Add(Path.GetFullPath(path));
                else if (Directory.Exists(path))
                    result.AddRange(Directory.EnumerateFiles(path, "*.*", SearchOption.AllDirectories)
                        .Where(file => extensions.Contains(Path.GetExtension(file))));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        return result;
    }

    private void AddFiles_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "添加音频文件",
            Filter = "音频文件|*.flac;*.mp3;*.m4a;*.mp4;*.ogg;*.opus;*.wav;*.aiff;*.aif;*.wma;*.ape;*.wv|所有文件|*.*",
            Multiselect = true
        };
        if (dialog.ShowDialog(this) == true) AddFiles(dialog.FileNames);
    }

    private void AddFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "添加音频文件夹" };
        if (dialog.ShowDialog(this) == true) AddFiles([dialog.FolderName]);
    }

    private void AudioList_SelectionChanged(object sender, SelectionChangedEventArgs e) => RefreshSelection();

    private void RefreshSelection()
    {
        var items = SelectedItems();
            var single = items.Count == 1 ? items[0] : null;
            SelectionSummary.Text = items.Count switch { 0 => "未选择文件", 1 => items[0].FileName, _ => $"已选择 {items.Count} 个文件，勾选要批量覆盖的字段" };
            SetFieldChecks(items.Count == 1);
            SetText(TitleBox, items, item => item.Title);
            SetText(ArtistBox, items, item => item.Artist);
            SetText(AlbumBox, items, item => item.Album);
            SetText(AlbumArtistBox, items, item => item.AlbumArtist);
            SetText(ComposerBox, items, item => item.Composer);
            SetText(LyricistBox, items, item => item.Lyricist);
            SetText(GenreBox, items, item => item.Genre);
            SetText(CommentBox, items, item => item.Comment);
            SetText(LyricsBox, items, item => item.Lyrics);
            SetText(YearBox, items, item => DisplayNumber(item.Year));
            SetText(TrackBox, items, item => DisplayNumber(item.Track));
            SetText(TrackCountBox, items, item => DisplayNumber(item.TrackCount));
            SetText(DiscBox, items, item => DisplayNumber(item.Disc));
            SetText(DiscCountBox, items, item => DisplayNumber(item.DiscCount));
            if (single is not null)
            {
                ShowCover(single.CoverData);
                TechnicalInfo.Text = $"{single.TagTypes} · {single.SampleRateText} · {single.BitrateText} · {single.Channels} 声道";
            }
            else
            {
                var covers = items.Select(item => item.CoverData).Where(cover => cover is { Length: > 0 }).ToList();
                ShowCover(covers.Count > 0 && covers.Count == items.Count && covers.All(cover => cover!.SequenceEqual(covers[0]!)) ? covers[0] : null);
                TechnicalInfo.Text = items.Count > 0 ? $"已选择 {items.Count} 个文件" : "";
            }
            ApplyButton.IsEnabled = items.Count > 0;
    }

    private static string DisplayNumber(uint value) => value == 0 ? "" : value.ToString();

    private static void SetText(TextBox box, IReadOnlyList<AudioTagItem> items, Func<AudioTagItem, string> selector)
    {
        if (items.Count == 0) { box.Clear(); return; }
        var first = selector(items[0]);
        box.Text = items.Skip(1).All(item => selector(item) == first) ? first : MixedValue;
    }

    private void SetFieldChecks(bool value)
    {
        SelectTitle.IsChecked = value;
        SelectArtist.IsChecked = value;
        SelectAlbum.IsChecked = value;
        SelectAlbumArtist.IsChecked = value;
        SelectComposer.IsChecked = value;
        SelectLyricist.IsChecked = value;
        SelectGenre.IsChecked = value;
        SelectYear.IsChecked = value;
        SelectTrack.IsChecked = value;
        SelectDisc.IsChecked = value;
        SelectComment.IsChecked = value;
        SelectLyrics.IsChecked = value;
        SelectCover.IsChecked = value;
    }

    private void ApplySelection_Click(object sender, RoutedEventArgs e) => ApplySelection(true);

    private bool ApplySelection(bool recordUndo)
    {
        var items = SelectedItems();
        if (items.Count == 0) return false;
        try
        {
            if (recordUndo) PushUndo(items);
            foreach (var item in items)
            {
                if (SelectTitle.IsChecked == true) item.Title = EditableText(TitleBox);
                if (SelectArtist.IsChecked == true) item.Artist = EditableText(ArtistBox);
                if (SelectAlbum.IsChecked == true) item.Album = EditableText(AlbumBox);
                if (SelectAlbumArtist.IsChecked == true) item.AlbumArtist = EditableText(AlbumArtistBox);
                if (SelectComposer.IsChecked == true) item.Composer = EditableText(ComposerBox);
                if (SelectLyricist.IsChecked == true) item.Lyricist = EditableText(LyricistBox);
                if (SelectGenre.IsChecked == true) item.Genre = EditableText(GenreBox);
                if (SelectComment.IsChecked == true) item.Comment = EditableText(CommentBox);
                if (SelectLyrics.IsChecked == true) item.Lyrics = EditableText(LyricsBox);
                if (SelectYear.IsChecked == true) item.Year = ReadUInt(YearBox, "年份", 9999);
                if (SelectTrack.IsChecked == true)
                {
                    item.Track = ReadUInt(TrackBox, "音轨号", 65535);
                    item.TrackCount = ReadUInt(TrackCountBox, "音轨总数", 65535);
                }
                if (SelectDisc.IsChecked == true)
                {
                    item.Disc = ReadUInt(DiscBox, "碟号", 65535);
                    item.DiscCount = ReadUInt(DiscCountBox, "碟片总数", 65535);
                }
            }
            FileSummary.Text = $"{_files.Count} 个文件 · {_files.Count(item => item.IsDirty)} 个未保存";
            AudioList.Items.Refresh();
            Status($"已将勾选字段应用到 {items.Count} 个文件，点击保存写入磁盘");
            return true;
        }
        catch (InvalidOperationException error)
        {
            MessageBox.Show(this, error.Message, "标签值无效", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }

    private static string EditableText(TextBox box) => box.Text == MixedValue ? "" : box.Text;

    private static uint ReadUInt(TextBox box, string name, uint maximum)
    {
        if (string.IsNullOrWhiteSpace(box.Text) || box.Text == MixedValue) return 0;
        if (!uint.TryParse(box.Text, out var value) || value > maximum)
            throw new InvalidOperationException($"{name}必须是 0–{maximum} 之间的整数。");
        return value;
    }

    private async void SaveSelected_Click(object sender, RoutedEventArgs e)
    {
        if (!ApplySelection(false)) { Status("请先选择要保存的文件"); return; }
        await SaveItemsAsync(SelectedItems());
    }

    private async void SaveAll_Click(object sender, RoutedEventArgs e)
    {
        if (AudioList.SelectedItems.Count > 0 && !ApplySelection(false)) return;
        var items = _files.Where(item => item.IsDirty).ToList();
        if (items.Count == 0) { Status("没有需要保存的标签修改"); return; }
        await SaveItemsAsync(items);
    }

    private async Task SaveItemsAsync(IReadOnlyList<AudioTagItem> items)
    {
        if (_busy || items.Count == 0) return;
        SetBusy(true);
        try
        {
            var progress = new Progress<double>(value => WorkProgress.Value = value);
            await _tagService.SaveAsync(items, _settings, progress, _closingCancellation.Token);
            foreach (var item in items) { item.IsDirty = false; item.LastWriteTime = _settings.KeepFileTimestamp ? item.LastWriteTime : File.GetLastWriteTime(item.FilePath); }
            RefreshSelection();
            FileSummary.Text = $"{_files.Count} 个文件 · {_files.Count(item => item.IsDirty)} 个未保存";
            Status($"已安全保存 {items.Count} 个音频文件的标签");
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            var detail = error is AggregateException aggregate
                ? string.Join("\n", aggregate.InnerExceptions.Take(3).Select(inner => inner.Message))
                : error.Message;
            MessageBox.Show(this, detail, "保存标签失败", MessageBoxButton.OK, MessageBoxImage.Error);
            RefreshSelection();
            FileSummary.Text = $"{_files.Count} 个文件 · {_files.Count(item => item.IsDirty)} 个未保存";
            Status("部分文件保存失败；成功项已保留，失败项的源文件未被删除");
        }
        finally { SetBusy(false); }
    }

    private void ChangeCover_Click(object sender, RoutedEventArgs e)
    {
        var items = SelectedItems();
        if (items.Count == 0) return;
        var dialog = new OpenFileDialog { Title = "选择封面图片", Filter = "图片文件|*.jpg;*.jpeg;*.png;*.webp;*.bmp|所有文件|*.*" };
        if (dialog.ShowDialog(this) != true) return;
        try { SetCover(items, File.ReadAllBytes(dialog.FileName)); }
        catch (Exception error) { MessageBox.Show(this, error.Message, "无法使用封面", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void SetCover(IReadOnlyList<AudioTagItem> items, byte[]? cover)
    {
        if (cover is { Length: > 0 })
        {
            if (cover.Length > _settings.PictureSizeLimitKB * 1024L) throw new InvalidDataException("图片超过选项中设置的大小上限。");
            using var stream = new MemoryStream(cover, false);
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var frame = decoder.Frames[0];
            if (_settings.PictureResolutionLimit > 0 && (frame.PixelWidth > _settings.PictureResolutionLimit || frame.PixelHeight > _settings.PictureResolutionLimit))
                throw new InvalidDataException("图片宽高超过选项中设置的分辨率上限。");
        }
        PushUndo(items);
        foreach (var item in items) item.CoverData = cover?.ToArray();
        SelectCover.IsChecked = true;
        ShowCover(cover);
        FileSummary.Text = $"{_files.Count} 个文件 · {_files.Count(item => item.IsDirty)} 个未保存";
        Status(cover is null ? "已移除选中文件的封面，保存后生效" : "已更换选中文件的封面，保存后生效");
    }

    private void RemoveCover_Click(object sender, RoutedEventArgs e)
    {
        var items = SelectedItems();
        if (items.Count > 0) SetCover(items, null);
    }

    private void ShowCover(byte[]? data)
    {
        CoverImage.Source = null;
        if (data is { Length: > 0 })
        {
            try
            {
                using var stream = new MemoryStream(data, false);
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.StreamSource = stream;
                image.EndInit();
                image.Freeze();
                CoverImage.Source = image;
            }
            catch { }
        }
        CoverPlaceholder.Visibility = CoverImage.Source is null ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Cover_DragOver(object sender, DragEventArgs e)
    {
        var files = e.Data.GetData(DataFormats.FileDrop) as string[];
        e.Effects = files?.Length == 1 && File.Exists(files[0]) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void Cover_Drop(object sender, DragEventArgs e)
    {
        var items = SelectedItems();
        if (items.Count == 0 || e.Data.GetData(DataFormats.FileDrop) is not string[] { Length: 1 } files) return;
        try { SetCover(items, File.ReadAllBytes(files[0])); }
        catch (Exception error) { MessageBox.Show(this, error.Message, "无法使用封面", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void ImportLyrics_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "导入歌词", Filter = "歌词文件|*.lrc;*.txt|所有文件|*.*" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            LyricsBox.Text = File.ReadAllText(dialog.FileName, GetLrcEncoding());
            SelectLyrics.IsChecked = true;
            Status("歌词已载入编辑框，点击应用并保存");
        }
        catch (Exception error) { MessageBox.Show(this, error.Message, "读取歌词失败", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void ExportLyrics_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedItems().FirstOrDefault();
        if (item is null) { Status("请先选择一个文件"); return; }
        var dialog = new SaveFileDialog { Title = "导出 LRC", Filter = "LRC 歌词|*.lrc|文本文件|*.txt", FileName = Path.GetFileNameWithoutExtension(item.FilePath) + ".lrc", AddExtension = true };
        if (dialog.ShowDialog(this) != true) return;
        File.WriteAllText(dialog.FileName, LyricsBox.Text == MixedValue ? item.Lyrics : LyricsBox.Text, GetLrcEncoding());
        Status("歌词文件已导出");
    }

    private Encoding GetLrcEncoding()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return _settings.LrcEncoding switch
        {
            "UTF-8 BOM" => new UTF8Encoding(true),
            "GBK" => Encoding.GetEncoding("GBK"),
            "Unicode" => new UnicodeEncoding(false, true),
            _ => new UTF8Encoding(false)
        };
    }

    private void ClearLyrics_Click(object sender, RoutedEventArgs e)
    {
        LyricsBox.Clear();
        SelectLyrics.IsChecked = true;
    }

    private async void AutoMatch_Click(object sender, RoutedEventArgs e)
    {
        var items = SelectedItems();
        if (items.Count == 0 || _busy) { Status("请先选择要自动匹配的文件"); return; }
        if (_settings.AutoMatchFields == TagFields.None) { Status("请先在选项中选择自动匹配字段"); return; }
        PushUndo(items);
        SetBusy(true);
        var matched = 0;
        var processed = 0;
        try
        {
            await Parallel.ForEachAsync(items, new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Clamp(_settings.AutoMatchThreads, 1, 8),
                CancellationToken = _closingCancellation.Token
            }, async (item, token) =>
            {
                try
                {
                    var result = await TagMatchService.FindAsync(_client, item, _settings,
                        _settings.AutoMatchFields.HasFlag(TagFields.Cover), _settings.AutoMatchFields.HasFlag(TagFields.Lyrics), token);
                    if (result is not null)
                    {
                        await Dispatcher.InvokeAsync(() => ApplyMatch(item, result));
                        Interlocked.Increment(ref matched);
                    }
                }
                catch (Exception error) when (error is not OperationCanceledException) { }
                var current = Interlocked.Increment(ref processed);
                await Dispatcher.InvokeAsync(() =>
                {
                    WorkProgress.Value = current * 100d / items.Count;
                    Status($"正在自动匹配 {current}/{items.Count}，已匹配 {matched} 个");
                });
            });
            RefreshSelection();
            AudioList.Items.Refresh();
            Status(matched == items.Count ? $"全部 {matched} 个文件匹配完成，请检查后保存" : $"已匹配 {matched}/{items.Count} 个文件；未匹配项保持不变");
        }
        catch (OperationCanceledException) { }
        finally { SetBusy(false); }
    }

    private void ApplyMatch(AudioTagItem item, TagMatchData match)
    {
        var fields = _settings.AutoMatchFields;
        var overwrite = _settings.OverwriteExisting;
        if (fields.HasFlag(TagFields.Title) && (overwrite || string.IsNullOrWhiteSpace(item.Title))) item.Title = match.Song.Name;
        if (fields.HasFlag(TagFields.Artist) && (overwrite || string.IsNullOrWhiteSpace(item.Artist)))
            item.Artist = string.Join(_settings.ArtistSeparator, match.Song.Artists.Split('/', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
        if (fields.HasFlag(TagFields.Album) && (overwrite || string.IsNullOrWhiteSpace(item.Album))) item.Album = match.Song.Album;
        if (fields.HasFlag(TagFields.Year) && match.Song.Year > 0 && (overwrite || item.Year == 0)) item.Year = match.Song.Year;
        if (fields.HasFlag(TagFields.Track) && match.Song.Track > 0 && (overwrite || item.Track == 0)) item.Track = match.Song.Track;
        if (fields.HasFlag(TagFields.Disc) && match.Song.Disc > 0 && (overwrite || item.Disc == 0)) item.Disc = match.Song.Disc;
        if (fields.HasFlag(TagFields.Cover) && match.Cover is { Length: > 0 } && (overwrite || !item.HasCover)) item.CoverData = match.Cover;
        if (fields.HasFlag(TagFields.Lyrics) && (overwrite || string.IsNullOrWhiteSpace(item.Lyrics)))
        {
            var lyrics = LyricProcessor.Process(match.Lyrics, _settings);
            if (!string.IsNullOrWhiteSpace(lyrics)) item.Lyrics = lyrics;
        }
    }

    private async void DownloadLyrics_Click(object sender, RoutedEventArgs e)
    {
        var items = SelectedItems();
        if (items.Count == 0 || _busy) { Status("请先选择要下载歌词的文件"); return; }
        PushUndo(items);
        SetBusy(true);
        var downloaded = 0;
        try
        {
            for (var i = 0; i < items.Count; i++)
            {
                var item = items[i];
                Status($"正在下载歌词 {i + 1}/{items.Count}：{item.FileName}");
                WorkProgress.Value = i * 100d / items.Count;
                var match = await TagMatchService.FindAsync(_client, item, _settings, false, true, _closingCancellation.Token);
                if (match is null) continue;
                var lyrics = LyricProcessor.Process(match.Lyrics, _settings);
                if (!string.IsNullOrWhiteSpace(lyrics)) { item.Lyrics = lyrics; downloaded++; }
            }
            RefreshSelection();
            AudioList.Items.Refresh();
            Status($"已下载 {downloaded}/{items.Count} 个文件的歌词，保存后写入音频");
        }
        catch (Exception error) when (error is not OperationCanceledException) { Status("歌词下载失败：" + error.Message); }
        finally { SetBusy(false); }
    }

    private void Options_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new TagOptionsWindow(_settings) { Owner = this };
        if (dialog.ShowDialog() == true)
        {
            _settings = TagSettingsStore.Load();
            Status("选项已保存并应用");
        }
    }

    private void PushUndo(IEnumerable<AudioTagItem> items)
    {
        var snapshots = items.Select(item => new KeyValuePair<string, AudioTagItem>(item.FilePath, item.Snapshot())).ToList();
        if (snapshots.Count > 0) _undo.Push(new UndoBatch(snapshots));
    }

    private void Undo_Click(object sender, RoutedEventArgs e)
    {
        if (_undo.Count == 0) { Status("没有可撤销的修改"); return; }
        var batch = _undo.Pop();
        foreach (var (path, snapshot) in batch.Snapshots)
            _files.FirstOrDefault(item => item.FilePath.Equals(path, StringComparison.OrdinalIgnoreCase))?.Restore(snapshot);
        RefreshSelection();
        AudioList.Items.Refresh();
        FileSummary.Text = $"{_files.Count} 个文件 · {_files.Count(item => item.IsDirty)} 个未保存";
        Status("已撤销上一批内存修改；若已保存到磁盘，请再次保存以写回");
    }

    private void RemoveSelected_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in SelectedItems()) _files.Remove(item);
        AfterListChanged();
    }

    private void ClearFiles_Click(object sender, RoutedEventArgs e)
    {
        if (_files.Any(item => item.IsDirty) && MessageBox.Show(this, "列表中有未保存的标签修改，仍要清空吗？", "清空列表", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        _files.Clear();
        _undo.Clear();
        AfterListChanged();
    }

    private void AfterListChanged()
    {
        EmptyPanel.Visibility = _files.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        FileSummary.Text = $"{_files.Count} 个文件 · {_files.Count(item => item.IsDirty)} 个未保存";
        RefreshSelection();
        Status("文件仅从列表移除，磁盘文件未删除");
    }

    private void OpenDirectory_Click(object sender, RoutedEventArgs e)
    {
        var item = SelectedItems().FirstOrDefault() ?? _files.FirstOrDefault();
        if (item is null) return;
        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{item.FilePath}\"") { UseShellExecute = true });
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        var paths = e.Data.GetDataPresent(DataFormats.FileDrop) ? e.Data.GetData(DataFormats.FileDrop) as string[] : null;
        e.Effects = paths?.Any(path => Directory.Exists(path) || File.Exists(path)) == true ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths) AddFiles(paths);
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Z && Keyboard.Modifiers == ModifierKeys.Control) { Undo_Click(sender, e); e.Handled = true; }
        else if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control) { SaveSelected_Click(sender, e); e.Handled = true; }
        else if (e.Key == Key.A && Keyboard.Modifiers == ModifierKeys.Control && !IsTextEntry(Keyboard.FocusedElement)) { AudioList.SelectAll(); e.Handled = true; }
    }

    private static bool IsTextEntry(IInputElement? element) => element is TextBox;

    private IReadOnlyList<AudioTagItem> SelectedItems() => AudioList.SelectedItems.Cast<AudioTagItem>().ToList();

    private void SetBusy(bool busy)
    {
        _busy = busy;
        Cursor = busy ? Cursors.AppStarting : Cursors.Arrow;
        AddFilesButton.IsEnabled = !busy;
        SaveButton.IsEnabled = !busy;
        AutoMatchButton.IsEnabled = !busy;
        AudioList.IsEnabled = !busy;
        ApplyButton.IsEnabled = !busy && AudioList.SelectedItems.Count > 0;
        if (!busy && WorkProgress.Value >= 100) WorkProgress.Value = 0;
    }

    private void Status(string text) => StatusText.Text = text;

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2) Maximize_Click(sender, e);
        else if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Maximize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (_busy)
        {
            e.Cancel = true;
            Status("后台任务正在运行，请完成后再关闭窗口");
            return;
        }
        if (AudioList.SelectedItems.Count > 0) ApplySelection(false);
        if (_files.Any(item => item.IsDirty) && MessageBox.Show(this, "还有未保存的标签修改，确定关闭吗？", "关闭标签编辑器", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            e.Cancel = true;
            return;
        }
        _closingCancellation.Cancel();
        base.OnClosing(e);
    }

    private sealed record UndoBatch(IReadOnlyList<KeyValuePair<string, AudioTagItem>> Snapshots);
}
