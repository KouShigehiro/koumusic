using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using KouMusic.Models;
using KouMusic.Services;
using Microsoft.Win32;

namespace KouMusic;

public partial class MainWindow : Window
{
    private static readonly Brush ActiveSpeedBrush = CreateFrozenBrush(Color.FromRgb(155, 209, 255));
    private static readonly Brush IdleSpeedBrush = CreateFrozenBrush(Color.FromRgb(133, 133, 139));

    private static Brush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
    private readonly NetEaseClient _client = new();
    private readonly AppSettings _settings;
    private readonly DownloadManager _downloads;
    private readonly ICollectionView _activeDownloadView;
    private readonly ICollectionView _pausedDownloadView;
    private readonly ICollectionView _completedDownloadView;
    private readonly ObservableCollection<SongItem> _searchSongs = [];
    private readonly ObservableCollection<SongItem> _playlistSongs = [];
    private readonly ObservableCollection<ArtistItem> _artists = [];
    private readonly ObservableCollection<AlbumItem> _albums = [];
    private readonly ObservableCollection<AlbumItem> _visibleAlbums = [];
    private readonly ObservableCollection<SongItem> _albumSongs = [];
    private readonly DispatcherTimer _toastTimer;
    private AccountProfile? _account;
    private TagEditorWindow? _tagEditor;
    private int _playlistRequest;
    private int _artistRequest;
    private long _currentAlbumId;
    private ArtistCatalog? _catalog;

    internal DownloadManager Downloads => _downloads;

    public MainWindow()
    {
        InitializeComponent();
        _settings = SettingsStore.Load();
        _downloads = new DownloadManager(_client, _settings, SynchronizationContext.Current);
        _downloads.TasksChanged += Downloads_TasksChanged;
        _downloads.SpeedUpdated += (_, _) => UpdateTotalSpeed();
        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _toastTimer.Tick += (_, _) => { ToastText.Text = "就绪"; _toastTimer.Stop(); };

        SearchSongsList.ItemsSource = _searchSongs;
        PlaylistSongsList.ItemsSource = _playlistSongs;
        ArtistList.ItemsSource = _artists;
        AlbumList.ItemsSource = _visibleAlbums;
        AlbumSongsList.ItemsSource = _albumSongs;
        _activeDownloadView = CreateDownloadView(IsActiveDownload);
        _pausedDownloadView = CreateDownloadView(IsPausedDownload);
        _completedDownloadView = CreateDownloadView(IsFinishedDownload);
        ActiveTaskList.ItemsSource = _activeDownloadView;
        PausedTaskList.ItemsSource = _pausedDownloadView;
        CompletedTaskList.ItemsSource = _completedDownloadView;
        RecentTasksList.ItemsSource = _downloads.Tasks;
        _downloads.Tasks.CollectionChanged += DownloadTasks_CollectionChanged;
        foreach (var task in _downloads.Tasks) task.PropertyChanged += DownloadTask_PropertyChanged;
        var ncmView = new CollectionViewSource { Source = _downloads.Tasks }.View;
        ncmView.Filter = item => item is DownloadTask { IsLocalDecode: true };
        NcmTaskList.ItemsSource = ncmView;
        var qualities = QualityOption.All.ToList();
        SearchQualityCombo.ItemsSource = qualities;
        PlaylistQualityCombo.ItemsSource = qualities;
        ArtistQualityCombo.ItemsSource = qualities;
        DefaultQualityCombo.ItemsSource = qualities;
        var selected = QualityOption.FromLevel(_settings.DefaultQuality);
        SearchQualityCombo.SelectedItem = selected;
        PlaylistQualityCombo.SelectedItem = selected;
        ArtistQualityCombo.SelectedItem = selected;
        DefaultQualityCombo.SelectedItem = selected;
        ConcurrencyCombo.ItemsSource = Enumerable.Range(1, 8);
        ConcurrencyCombo.SelectedItem = _settings.ConcurrentDownloads;
        ApplySettingsToForm();
        var ncmOutput = TagSettingsStore.Load().NcmOutputFormat;
        NcmOutputCombo.SelectedItem = NcmOutputCombo.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(item => string.Equals(item.Tag as string, ncmOutput, StringComparison.OrdinalIgnoreCase)) ?? NcmOutputCombo.Items[0];
        UpdateTaskSummary();
        Loaded += MainWindow_Loaded;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        if (!_client.RestoreSession()) return;
        Toast("正在恢复网易云账户…");
        try
        {
            await LoadAccountAsync(false);
            Toast("已恢复登录状态");
        }
        catch
        {
            _client.Logout();
            UpdateAccountUi();
            Toast("登录状态已失效，请重新扫码登录");
        }
    }

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { IsChecked: true } button && button.Tag is string page)
            ShowPage(page);
    }

    private void ShowPage(string page)
    {
        HomePage.Visibility = page == "Home" ? Visibility.Visible : Visibility.Collapsed;
        SearchPage.Visibility = page == "Search" ? Visibility.Visible : Visibility.Collapsed;
        ArtistPage.Visibility = page == "Artist" ? Visibility.Visible : Visibility.Collapsed;
        PlaylistPage.Visibility = page == "Playlists" ? Visibility.Visible : Visibility.Collapsed;
        DownloadsPage.Visibility = page == "Downloads" ? Visibility.Visible : Visibility.Collapsed;
        DecoderPage.Visibility = page == "Decoder" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPage.Visibility = page == "Settings" ? Visibility.Visible : Visibility.Collapsed;
        UIElement? current = page switch
        {
            "Home" => HomePage,
            "Search" => SearchPage,
            "Artist" => ArtistPage,
            "Playlists" => PlaylistPage,
            "Downloads" => DownloadsPage,
            "Decoder" => DecoderPage,
            "Settings" => SettingsPage,
            _ => null
        };
        if (current is not null)
        {
            var animation = new DoubleAnimation(0.25, 1, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            };
            current.BeginAnimation(OpacityProperty, animation);
        }
        if (page == "Playlists" && _account is null) PlaylistEmptyPanel.Visibility = Visibility.Visible;
        if (page == "Downloads") UpdateTaskSummary();
    }

    private void SearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) _ = SearchAsync();
    }

    private async void Search_Click(object sender, RoutedEventArgs e) => await SearchAsync();

    private async Task SearchAsync()
    {
        var keyword = SearchBox.Text.Trim();
        if (keyword.Length == 0)
        {
            Toast("请输入歌曲、艺人或专辑名称");
            return;
        }
        NavHome.IsChecked = false;
        ShowPage("Search");
        SearchBox.IsEnabled = false;
        SearchResultCount.Text = "正在搜索…";
        try
        {
            var songs = await _client.SearchSongsAsync(keyword);
            ReplaceCollection(_searchSongs, songs);
            SearchResultCount.Text = $"{songs.Count} 首歌曲";
            Toast(songs.Count > 0 ? $"找到 {songs.Count} 首歌曲" : "没有找到匹配的歌曲");
        }
        catch (Exception error)
        {
            SearchResultCount.Text = "搜索失败";
            Toast(FriendlyError(error));
        }
        finally
        {
            SearchBox.IsEnabled = true;
        }
    }

    private void GoSearch_Click(object sender, RoutedEventArgs e)
    {
        ShowPage("Search");
        SearchBox.Focus();
    }

    private async void AddLink_Click(object sender, RoutedEventArgs e)
    {
        ShowPage("Search");
        await Task.Delay(50);
        SongLinkBox.Focus();
    }

    private async void AddLinkDownload_Click(object sender, RoutedEventArgs e)
    {
        var id = ParseSongId(SongLinkBox.Text);
        if (id is null)
        {
            Toast("未识别歌曲 ID，请粘贴有效歌曲链接");
            return;
        }
        try
        {
            Toast("正在读取歌曲信息…");
            var songs = await _client.GetSongsByIdsAsync([id.Value]);
            if (songs.Count == 0)
            {
                Toast("未找到这首歌曲");
                return;
            }
            ReplaceCollection(_searchSongs, songs);
            SearchResultCount.Text = "通过链接添加";
            QueueDownloads(songs, SelectedQuality(SearchQualityCombo));
            SongLinkBox.Clear();
        }
        catch (Exception error) { Toast(FriendlyError(error)); }
    }

    private static long? ParseSongId(string input)
    {
        input = input.Trim();
        if (long.TryParse(input, out var id) && id > 0) return id;
        var match = Regex.Match(input, @"(?:[?&]id=|song/)(\d+)", RegexOptions.IgnoreCase);
        return match.Success && long.TryParse(match.Groups[1].Value, out id) ? id : null;
    }

    private void DownloadSong_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: SongItem song })
            QueueDownloads([song], SelectedQuality(SearchQualityCombo));
    }

    private void DownloadSelectedSearch_Click(object sender, RoutedEventArgs e)
    {
        var songs = SearchSongsList.SelectedItems.Cast<SongItem>().ToList();
        if (songs.Count == 0) Toast("请先选择要下载的歌曲");
        else QueueDownloads(songs, SelectedQuality(SearchQualityCombo));
    }

    private void DownloadAllSearch_Click(object sender, RoutedEventArgs e)
    {
        if (_searchSongs.Count == 0) Toast("当前没有可下载的搜索结果");
        else QueueDownloads(_searchSongs, SelectedQuality(SearchQualityCombo));
    }

    private void QueueDownloads(IEnumerable<SongItem> songs, string quality)
    {
        var count = _downloads.AddSongs(songs, quality);
        Toast(count > 0 ? $"已添加 {count} 个下载任务" : "所选歌曲已在任务列表中");
        UpdateTaskSummary();
    }

    private static string SelectedQuality(ComboBox combo) =>
        (combo.SelectedItem as QualityOption)?.Level ?? "lossless";

    private void ArtistSearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) _ = LoadArtistsAsync();
        else if (e.Key == Key.Escape) ClearArtistSearch_Click(sender, e);
    }

    private void ArtistSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        ClearArtistSearchButton.Visibility = ArtistSearchBox.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (ArtistSearchBox.Text.Length > 0 && ArtistStatusText.Text == "请输入作者名称") ArtistStatusText.Text = "按回车或点击“搜索作者”开始检索";
    }

    private void ClearArtistSearch_Click(object sender, RoutedEventArgs e)
    {
        ArtistSearchBox.Clear();
        ArtistSearchBox.Focus();
        ArtistStatusText.Text = "输入作者名后搜索";
    }

    private void SearchArtists_Click(object sender, RoutedEventArgs e) => _ = LoadArtistsAsync();

    private async Task LoadArtistsAsync()
    {
        var keyword = ArtistSearchBox.Text.Trim();
        if (keyword.Length == 0)
        {
            ArtistStatusText.Text = "请输入作者名称";
            ArtistSearchBox.Focus();
            Toast("请输入作者名称后再搜索");
            return;
        }
        _artistRequest++;
        var request = _artistRequest;
        ArtistStatusText.Text = "正在搜索作者…";
        ShowPage("Artist");
        try
        {
            var artists = await _client.SearchArtistsAsync(keyword);
            if (request != _artistRequest) return;
            ReplaceCollection(_artists, artists);
            ArtistCountText.Text = artists.Count > 0 ? $"{artists.Count} 位" : "";
            ArtistEmptyPanel.Visibility = artists.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            ArtistStatusText.Text = artists.Count > 0 ? "选择左侧作者以加载全部专辑" : "没有找到匹配的作者";
            if (artists.Count > 0) ArtistList.SelectedIndex = 0;
        }
        catch (Exception error)
        {
            ArtistStatusText.Text = "作者搜索失败";
            Toast(FriendlyError(error));
        }
    }

    private async void ArtistList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ArtistList.SelectedItem is not ArtistItem artist) return;
        _catalog = null;
        _albums.Clear();
        _albumSongs.Clear();
        AlbumEmptyText.Visibility = Visibility.Visible;
        AlbumSongEmptyText.Visibility = Visibility.Visible;
        AlbumSongsTitle.Text = "专辑曲目";
        AlbumSongCountText.Text = "";
        AlbumCountText.Text = "";
        DownloadAlbumButton.IsEnabled = false;
        DownloadSongsButton.IsEnabled = false;
        HotSongsButton.IsEnabled = false;
        DownloadArtistAllButton.IsEnabled = false;

        _artistRequest++;
        var request = _artistRequest;
        ArtistStatusText.Text = $"正在获取 {artist.Name} 的热门歌曲…";
        try
        {
            var hotSongs = await _client.GetArtistHotSongsAsync(artist.Id);
            if (request != _artistRequest) return;
            ReplaceCollection(_albumSongs, hotSongs);
            AlbumSongsTitle.Text = $"{artist.Name} 的热门歌曲";
            AlbumSongCountText.Text = hotSongs.Count > 0 ? $"{hotSongs.Count} 首" : "";
            HotSongsButton.IsEnabled = hotSongs.Count > 0;
            DownloadSongsButton.IsEnabled = hotSongs.Count > 0;
            AlbumSongEmptyText.Visibility = hotSongs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception error)
        {
            if (request == _artistRequest) Toast(FriendlyError(error));
        }
        await LoadAlbumsAsync(artist, request);
    }

    private async Task LoadAlbumsAsync(ArtistItem artist, int request)
    {
        ArtistStatusText.Text = $"正在获取 {artist.Name} 的全部专辑…";
        var progress = new Progress<string>(message =>
        {
            if (request == _artistRequest) ArtistStatusText.Text = $"{message}（{artist.Name}）";
        });
        try
        {
            var albums = await _client.GetAllArtistAlbumsAsync(artist.Id, progress);
            if (request != _artistRequest) return;
            ReplaceCollection(_albums, albums);
            ApplyAlbumFilter();
            AlbumEmptyText.Visibility = albums.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            DownloadArtistAllButton.IsEnabled = albums.Count > 0;
            ArtistStatusText.Text = albums.Count > 0
                ? $"已加载 {albums.Count} 张专辑，选择专辑查看全部曲目"
                : "该作者没有可用的专辑数据";
            if (albums.Count > 0) AlbumList.SelectedIndex = 0;
        }
        catch (Exception error)
        {
            if (request != _artistRequest) return;
            ArtistStatusText.Text = "专辑数据获取失败";
            Toast(FriendlyError(error));
        }
    }

    private async void AlbumList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (AlbumList.SelectedItem is not AlbumItem album)
        {
            DownloadAlbumButton.IsEnabled = false;
            return;
        }
        DownloadAlbumButton.IsEnabled = true;
        _currentAlbumId = album.Id;
        var request = ++_artistRequest;
        AlbumSongsTitle.Text = $"{album.Name}";
        AlbumSongCountText.Text = "正在读取曲目…";
        AlbumSongEmptyText.Visibility = Visibility.Collapsed;
        _albumSongs.Clear();
        DownloadSongsButton.IsEnabled = false;
        try
        {
            var detail = await _client.GetAlbumDetailAsync(album.Id);
            if (request != _artistRequest) return;
            ReplaceCollection(_albumSongs, detail.Songs);
            AlbumSongsTitle.Text = string.IsNullOrWhiteSpace(detail.Album.ArtistName)
                ? album.Name
                : $"{album.Name} · {detail.Album.ArtistName}";
            AlbumSongCountText.Text = $"{detail.Songs.Count} 首";
            AlbumSongEmptyText.Text = detail.Songs.Count == 0 ? "这张专辑暂时没有可用的曲目" : "";
            AlbumSongEmptyText.Visibility = detail.Songs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            DownloadSongsButton.IsEnabled = detail.Songs.Count > 0;
            ArtistStatusText.Text = $"已加载《{album.Name}》的 {detail.Songs.Count} 首曲目";
        }
        catch (Exception error)
        {
            if (request != _artistRequest) return;
            AlbumSongCountText.Text = "读取失败";
            AlbumSongEmptyText.Visibility = Visibility.Visible;
            Toast(FriendlyError(error));
        }
    }

    private async void ShowHotSongs_Click(object sender, RoutedEventArgs e)
    {
        if (ArtistList.SelectedItem is not ArtistItem artist) return;
        var request = ++_artistRequest;
        AlbumSongsTitle.Text = $"{artist.Name} 的热门歌曲";
        AlbumSongCountText.Text = "正在读取…";
        try
        {
            var hotSongs = await _client.GetArtistHotSongsAsync(artist.Id);
            if (request != _artistRequest) return;
            ReplaceCollection(_albumSongs, hotSongs);
            AlbumSongCountText.Text = $"{hotSongs.Count} 首";
            AlbumSongEmptyText.Visibility = hotSongs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            DownloadSongsButton.IsEnabled = hotSongs.Count > 0;
            ArtistStatusText.Text = $"已加载 {hotSongs.Count} 首热门歌曲";
        }
        catch (Exception error) { Toast(FriendlyError(error)); }
    }

    private async void DownloadSelectedAlbum_Click(object sender, RoutedEventArgs e)
    {
        var albums = AlbumList.SelectedItems.Cast<AlbumItem>().ToList();
        if (albums.Count == 0) return;
        if (albums.Count == 1 && _albumSongs.Count > 0 && _currentAlbumId == albums[0].Id)
        {
            QueueDownloads(_albumSongs, SelectedQuality(ArtistQualityCombo));
            Toast($"已将《{albums[0].Name}》的 {_albumSongs.Count} 首曲目加入下载队列");
            return;
        }
        DownloadAlbumButton.IsEnabled = false;
        ArtistStatusText.Text = $"正在读取 {albums.Count} 张专辑的全部曲目…";
        try
        {
            var songs = new List<SongItem>();
            var seen = new HashSet<long>();
            for (var index = 0; index < albums.Count; index++)
            {
                ArtistStatusText.Text = $"正在读取 {index + 1}/{albums.Count}：{albums[index].Name}";
                var detail = await _client.GetAlbumDetailAsync(albums[index].Id);
                foreach (var song in detail.Songs)
                    if (seen.Add(song.Id)) songs.Add(song);
            }
            if (songs.Count == 0)
            {
                Toast("所选专辑没有可下载的曲目");
                return;
            }
            QueueDownloads(songs, SelectedQuality(ArtistQualityCombo));
            ArtistStatusText.Text = $"已将 {albums.Count} 张专辑的 {songs.Count} 首曲目加入下载队列";
            Toast($"已加入 {songs.Count} 首曲目，下载完成后自动补全标签、封面与歌词");
        }
        catch (Exception error) { Toast(FriendlyError(error)); }
        finally { DownloadAlbumButton.IsEnabled = true; }
    }

    private void DownloadAlbumSongs_Click(object sender, RoutedEventArgs e)
    {
        if (_albumSongs.Count == 0)
        {
            Toast("当前没有可下载的曲目");
            return;
        }
        QueueDownloads(_albumSongs, SelectedQuality(ArtistQualityCombo));
    }

    private async void DownloadArtistAll_Click(object sender, RoutedEventArgs e)
    {
        if (ArtistList.SelectedItem is not ArtistItem artist || _albums.Count == 0) return;
        if (MessageBox.Show(this, $"将抓取 {artist.Name} 全部 {_albums.Count} 张专辑的曲目并加入下载队列，可能耗时较长，是否继续？",
                "下载全部专辑歌曲", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;

        DownloadArtistAllButton.IsEnabled = false;
        var progress = new Progress<string>(message => ArtistStatusText.Text = message);
        try
        {
            _catalog = await _client.GetArtistCatalogAsync(artist.Id, progress);
            UnifyCatalogAlbums(_catalog);
            var songs = _catalog.AllSongs;
            if (songs.Count == 0)
            {
                Toast("没有获取到任何曲目，请稍后重试");
                return;
            }
            QueueDownloads(songs, SelectedQuality(ArtistQualityCombo));
            ArtistStatusText.Text = $"已加入 {songs.Count} 首曲目（{_albums.Count} 张专辑）";
            Toast($"已将 {artist.Name} 的 {songs.Count} 首曲目加入下载队列");
        }
        catch (Exception error) { Toast(FriendlyError(error)); }
        finally { DownloadArtistAllButton.IsEnabled = true; }
    }

    private void UnifyCatalogAlbums(ArtistCatalog catalog)
    {
        if (catalog.Albums.Count == 0) return;
        ReplaceCollection(_albums, catalog.Albums);
        ApplyAlbumFilter();
        AlbumEmptyText.Visibility = Visibility.Collapsed;
    }

    private void AlbumFilter_TextChanged(object sender, TextChangedEventArgs e)
    {
        ClearAlbumFilterButton.Visibility = AlbumFilterBox.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        ApplyAlbumFilter();
    }

    private void AlbumFilterBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            AlbumFilterBox.Clear();
            ArtistSearchBox.Focus();
        }
    }

    private void ClearAlbumFilter_Click(object sender, RoutedEventArgs e)
    {
        AlbumFilterBox.Clear();
        AlbumFilterBox.Focus();
    }

    private void ApplyAlbumFilter()
    {
        var keyword = AlbumFilterBox.Text.Trim();
        var filtered = keyword.Length == 0
            ? _albums.ToList()
            : _albums.Where(album => album.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                                     album.ArtistName.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                                     album.Company.Contains(keyword, StringComparison.OrdinalIgnoreCase)).ToList();
        var selected = AlbumList.SelectedItems.Cast<AlbumItem>().Select(album => album.Id).ToHashSet();
        ReplaceCollection(_visibleAlbums, filtered);
        AlbumList.SelectedItems.Clear();
        foreach (var album in filtered.Where(album => selected.Contains(album.Id))) AlbumList.SelectedItems.Add(album);
        AlbumCountText.Text = _albums.Count == 0
            ? ""
            : keyword.Length == 0 ? $"共 {_albums.Count} 张" : $"{filtered.Count} / {_albums.Count} 张";
        if (_albums.Count == 0)
        {
            AlbumEmptyText.Text = "选择作者后加载全部专辑";
            AlbumEmptyText.Visibility = Visibility.Visible;
        }
        else if (filtered.Count == 0)
        {
            AlbumEmptyText.Text = $"没有名称包含“{keyword}”的专辑";
            AlbumEmptyText.Visibility = Visibility.Visible;
        }
        else
        {
            AlbumEmptyText.Visibility = Visibility.Collapsed;
        }
    }

    private async void Account_Click(object sender, RoutedEventArgs e)
    {
        if (_account is not null)
        {
            BrowsePlaylists_Click(sender, e);
            return;
        }
        await ShowLoginAsync();
    }

    private async void SwitchAccount_Click(object sender, RoutedEventArgs e) => await ShowLoginAsync();

    private async Task ShowLoginAsync()
    {
        var login = new LoginWindow(_client) { Owner = this };
        if (login.ShowDialog() != true) return;
        try
        {
            await LoadAccountAsync(true);
            Toast($"欢迎，{_account?.Nickname}");
        }
        catch (Exception error) { Toast(FriendlyError(error)); }
    }

    private async Task LoadAccountAsync(bool loadPlaylists)
    {
        _account = await _client.GetAccountAsync();
        UpdateAccountUi();
        if (loadPlaylists || PlaylistList.ItemsSource is null) await RefreshPlaylistsAsync();
    }

    private void UpdateAccountUi()
    {
        var loggedIn = _account is not null;
        AccountName.Text = loggedIn ? _account!.Nickname : "登录网易云";
        AccountInitial.Text = loggedIn && _account!.Nickname.Length > 0 ? _account.Nickname[..1].ToUpperInvariant() : "?";
        SettingsAccountName.Text = loggedIn ? $"{_account!.Nickname} · UID {_account.UserId}" : "尚未登录";
        VipBadge.Visibility = loggedIn && _account!.VipType > 0 ? Visibility.Visible : Visibility.Collapsed;
        PlaylistEmptyPanel.Visibility = loggedIn ? Visibility.Collapsed : Visibility.Visible;
        if (!loggedIn)
        {
            PlaylistList.ItemsSource = null;
            _playlistSongs.Clear();
            PlaylistSubtitle.Text = "登录后同步你的专属歌单";
        }
    }

    private async void RefreshPlaylists_Click(object sender, RoutedEventArgs e)
    {
        if (_account is null) await ShowLoginAsync();
        else await RefreshPlaylistsAsync();
    }

    private async Task RefreshPlaylistsAsync()
    {
        if (_account is null) return;
        PlaylistSubtitle.Text = "正在同步歌单…";
        try
        {
            var playlists = await _client.GetUserPlaylistsAsync(_account.UserId);
            PlaylistList.ItemsSource = playlists;
            PlaylistEmptyPanel.Visibility = playlists.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            PlaylistSubtitle.Text = $"{playlists.Count} 个歌单 · {_account.Nickname}";
            if (playlists.Count > 0 && PlaylistList.SelectedItem is null) PlaylistList.SelectedIndex = 0;
            Toast("歌单已同步");
        }
        catch (Exception error)
        {
            PlaylistSubtitle.Text = "歌单同步失败";
            Toast(FriendlyError(error));
        }
    }

    private async void PlaylistList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PlaylistList.SelectedItem is not PlaylistItem playlist) return;
        var request = ++_playlistRequest;
        PlaylistTrackCount.Text = "正在读取歌曲…";
        try
        {
            var songs = await _client.GetPlaylistSongsAsync(playlist.Id);
            if (request != _playlistRequest) return;
            ReplaceCollection(_playlistSongs, songs);
            PlaylistTrackCount.Text = $"{songs.Count} 首歌曲";
        }
        catch (Exception error)
        {
            if (request == _playlistRequest) PlaylistTrackCount.Text = FriendlyError(error);
        }
    }

    private async void BrowsePlaylists_Click(object sender, RoutedEventArgs e)
    {
        NavPlaylists.IsChecked = true;
        ShowPage("Playlists");
        if (_account is null) await ShowLoginAsync();
        else if (PlaylistList.ItemsSource is null) await RefreshPlaylistsAsync();
    }

    private void DownloadSelectedPlaylist_Click(object sender, RoutedEventArgs e)
    {
        var songs = PlaylistSongsList.SelectedItems.Cast<SongItem>().ToList();
        if (songs.Count == 0) Toast("请先在歌单中选择歌曲");
        else QueueDownloads(songs, SelectedQuality(PlaylistQualityCombo));
    }

    private void DownloadAllPlaylist_Click(object sender, RoutedEventArgs e)
    {
        if (_playlistSongs.Count == 0) Toast("当前歌单没有可下载的歌曲");
        else QueueDownloads(_playlistSongs, SelectedQuality(PlaylistQualityCombo));
    }

    private void Logout_Click(object sender, RoutedEventArgs e)
    {
        _client.Logout();
        _account = null;
        UpdateAccountUi();
        Toast("已退出网易云账户");
    }

    private void GoDownloads_Click(object sender, RoutedEventArgs e)
    {
        NavDownloads.IsChecked = true;
        ShowPage("Downloads");
    }

    private void Downloads_TasksChanged(object? sender, EventArgs e) => UpdateTaskSummary();

    private static bool IsActiveDownload(DownloadTask task) =>
        task.State is DownloadState.Queued or DownloadState.Downloading or DownloadState.Decoding;

    private static bool IsPausedDownload(DownloadTask task) => task.State == DownloadState.Paused;

    private static bool IsFinishedDownload(DownloadTask task) =>
        task.State is DownloadState.Completed or DownloadState.Failed or DownloadState.Canceled;

    private ICollectionView CreateDownloadView(Func<DownloadTask, bool> predicate)
    {
        var view = new CollectionViewSource { Source = _downloads.Tasks }.View;
        view.Filter = item => item is DownloadTask task && predicate(task);
        return view;
    }

    private void DownloadTasks_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems is not null)
            foreach (DownloadTask task in e.OldItems) task.PropertyChanged -= DownloadTask_PropertyChanged;
        if (e.NewItems is not null)
            foreach (DownloadTask task in e.NewItems) task.PropertyChanged += DownloadTask_PropertyChanged;
        UpdateTaskSummary();
    }

    private void DownloadTask_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DownloadTask.State)) UpdateTaskSummary();
    }

    private void DownloadTab_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { IsChecked: true, Tag: string tab }) return;
        if (ActiveTasksPanel is null) return;
        ShowDownloadTab(tab);
    }

    private void ShowDownloadTab(string tab)
    {
        ActiveTasksPanel.Visibility = tab == "Active" ? Visibility.Visible : Visibility.Collapsed;
        PausedTasksPanel.Visibility = tab == "Paused" ? Visibility.Visible : Visibility.Collapsed;
        CompletedTasksPanel.Visibility = tab == "Completed" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateTotalSpeed()
    {
        var bytesPerSecond = _downloads.TotalSpeedBytesPerSecond;
        TotalSpeedText.Text = $"总速度 {DownloadTask.FormatSpeed(bytesPerSecond)}";
        TotalSpeedText.Foreground = bytesPerSecond > 0.5 ? ActiveSpeedBrush : IdleSpeedBrush;
    }

    private void UpdateTaskSummary()
    {
        var active = _downloads.Tasks.Count(IsActiveDownload);
        var paused = _downloads.Tasks.Count(IsPausedDownload);
        var finished = _downloads.Tasks.Count(IsFinishedDownload);
        var complete = _downloads.Tasks.Count(t => t.State == DownloadState.Completed);
        var unfinished = active + paused;
        DownloadBadge.Visibility = unfinished > 0 ? Visibility.Visible : Visibility.Collapsed;
        DownloadBadgeText.Text = unfinished > 99 ? "99+" : unfinished.ToString();
        ActiveCountText.Text = $"{unfinished} 个进行中 · {complete} 个已完成";
        DownloadSummary.Text = active > 0 ? $"正在处理 {active} 个任务，下载完成后自动整理" : "管理下载、解码与文件整理";
        NoRecentText.Visibility = _downloads.Tasks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ActiveTabCount.Text = active.ToString();
        PausedTabCount.Text = paused.ToString();
        CompletedTabCount.Text = finished.ToString();
        ActivePageSummary.Text = active > 0 ? $"{active} 个任务" : "";
        PausedPageSummary.Text = paused > 0 ? $"{paused} 个任务" : "";
        CompletedPageSummary.Text = finished > 0 ? $"{finished} 个任务" : "";
        NoActiveTasksPanel.Visibility = active == 0 ? Visibility.Visible : Visibility.Collapsed;
        NoPausedTasksPanel.Visibility = paused == 0 ? Visibility.Visible : Visibility.Collapsed;
        NoCompletedTasksPanel.Visibility = finished == 0 ? Visibility.Visible : Visibility.Collapsed;
        _activeDownloadView.Refresh();
        _pausedDownloadView.Refresh();
        _completedDownloadView.Refresh();
        UpdateTotalSpeed();
        var ncmTasks = _downloads.Tasks.Where(t => t.IsLocalDecode).ToList();
        var ncmActive = ncmTasks.Count(t => !t.IsFinished);
        NcmQueueSummary.Text = ncmTasks.Count == 0 ? "暂无任务" : $"{ncmActive} 个处理中 · {ncmTasks.Count(t => t.State == DownloadState.Completed)} 个已完成";
    }

    private void TaskPrimaryAction_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: DownloadTask task }) return;
        switch (task.State)
        {
            case DownloadState.Paused: _downloads.Resume(task); break;
            case DownloadState.Failed:
            case DownloadState.Canceled: _downloads.Retry(task); break;
            case DownloadState.Completed: break;
            default: _downloads.Pause(task); break;
        }
    }

    private void CancelTask_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: DownloadTask task }) return;
        if (task.IsFinished || task.State == DownloadState.Paused || task.PauseRequested) _downloads.Remove(task);
        else _downloads.Cancel(task);
    }

    private void OpenTask_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: DownloadTask task }) _downloads.OpenFolder(task);
    }

    private void PauseAll_Click(object sender, RoutedEventArgs e) => _downloads.PauseAll();
    private void ResumeAll_Click(object sender, RoutedEventArgs e) => _downloads.ResumeAll();
    private void ClearCompleted_Click(object sender, RoutedEventArgs e) => _downloads.ClearCompleted();
    private void OpenFolder_Click(object sender, RoutedEventArgs e) => _downloads.OpenFolder();

    private void ImportNcm_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择 NCM 文件",
            Filter = "网易云加密音频 (*.ncm)|*.ncm|所有文件 (*.*)|*.*",
            Multiselect = true,
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) == true) AddNcmFiles(dialog.FileNames);
    }

    private void ImportNcmFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "选择包含 NCM 文件的文件夹", Multiselect = false };
        if (dialog.ShowDialog(this) == true) AddNcmFiles([dialog.FolderName]);
    }

    private void ScanNcm_Click(object sender, RoutedEventArgs e)
    {
        if (!Directory.Exists(_settings.DownloadDirectory))
        {
            Toast("下载目录尚不存在，请先下载音乐或在设置中修改目录");
            return;
        }
        AddNcmFiles([_settings.DownloadDirectory]);
    }

    private void NcmDropZone_DragOver(object sender, DragEventArgs e)
    {
        var paths = e.Data.GetDataPresent(DataFormats.FileDrop) ? e.Data.GetData(DataFormats.FileDrop) as string[] : null;
        var valid = paths?.Any(path => Directory.Exists(path) || path.EndsWith(".ncm", StringComparison.OrdinalIgnoreCase)) == true;
        e.Effects = valid ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void NcmDropZone_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files) AddNcmFiles(files);
    }

    private void AddNcmFiles(IEnumerable<string> files)
    {
        var paths = ExpandNcmPaths(files);
        var count = _downloads.AddNcmFiles(paths, SelectedNcmOutputFormat());
        if (count == 0)
        {
            Toast(paths.Count == 0 ? "所选位置没有找到 NCM 文件" : "这些文件已在解密队列中");
            return;
        }
        NavDecoder.IsChecked = true;
        ShowPage("Decoder");
        Toast($"已添加 {count} 个解密任务，原始文件保持不变");
        UpdateTaskSummary();
    }

    private static IReadOnlyList<string> ExpandNcmPaths(IEnumerable<string> paths)
    {
        var result = new List<string>();
        foreach (var path in paths)
        {
            try
            {
                if (File.Exists(path) && path.EndsWith(".ncm", StringComparison.OrdinalIgnoreCase)) result.Add(Path.GetFullPath(path));
                else if (Directory.Exists(path))
                    result.AddRange(Directory.EnumerateFiles(path, "*.ncm", SearchOption.AllDirectories));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        return result.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private string SelectedNcmOutputFormat() =>
        (NcmOutputCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "Original";

    private void NcmOutput_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        var settings = TagSettingsStore.Load();
        settings.NcmOutputFormat = SelectedNcmOutputFormat();
        TagSettingsStore.Save(settings);
    }

    private void OpenNcmOutput_Click(object sender, RoutedEventArgs e)
    {
        var directory = Path.Combine(_settings.DownloadDirectory, "NCM 解码");
        Directory.CreateDirectory(directory);
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{directory}\"") { UseShellExecute = true });
    }

    private void OpenTagEditor_Click(object sender, RoutedEventArgs e) => OpenTagEditor();

    private void EditDecodedTag_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: DownloadTask task } && File.Exists(task.OutputPath)) OpenTagEditor([task.OutputPath]);
    }

    private void OpenTagEditor(IEnumerable<string>? files = null)
    {
        if (_tagEditor is null)
        {
            _tagEditor = new TagEditorWindow(_client, files) { Owner = this };
            _tagEditor.Closed += (_, _) => _tagEditor = null;
            _tagEditor.Show();
        }
        else
        {
            if (files is not null) _tagEditor.AddFiles(files);
            _tagEditor.Activate();
        }
    }

    private void BrowseFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "选择音乐保存目录", Multiselect = false };
        if (Directory.Exists(DownloadPathText.Text)) dialog.InitialDirectory = DownloadPathText.Text;
        if (dialog.ShowDialog(this) == true) DownloadPathText.Text = dialog.FolderName;
    }

    private void SaveSettings_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var path = DownloadPathText.Text.Trim();
            if (string.IsNullOrWhiteSpace(path)) throw new InvalidOperationException("请选择音乐保存目录。");
            Directory.CreateDirectory(path);
            _settings.DownloadDirectory = path;
            _settings.ConcurrentDownloads = ConcurrencyCombo.SelectedItem is int count ? count : 4;
            _settings.DefaultQuality = SelectedQuality(DefaultQualityCombo);
            _settings.AutoDecode = AutoDecodeCheck.IsChecked == true;
            _settings.OrganizeByArtist = OrganizeCheck.IsChecked == true;
            _settings.WriteMetadata = MetadataCheck.IsChecked == true;
            _settings.WriteLyrics = LyricsCheck.IsChecked == true;
            _settings.PreferIpv6 = Ipv6Check.IsChecked == true;
            _downloads.UpdateNetworkPreference(_settings.PreferIpv6);
            SettingsStore.Save(_settings);
            _downloads.SetConcurrency(_settings.ConcurrentDownloads);
            var quality = QualityOption.FromLevel(_settings.DefaultQuality);
            SearchQualityCombo.SelectedItem = quality;
            PlaylistQualityCombo.SelectedItem = quality;
            Toast("设置已保存并应用");
        }
        catch (Exception error) { Toast(FriendlyError(error)); }
    }

    private void ApplySettingsToForm()
    {
        DownloadPathText.Text = _settings.DownloadDirectory;
        AutoDecodeCheck.IsChecked = _settings.AutoDecode;
        OrganizeCheck.IsChecked = _settings.OrganizeByArtist;
        MetadataCheck.IsChecked = _settings.WriteMetadata;
        LyricsCheck.IsChecked = _settings.WriteLyrics;
        Ipv6Check.IsChecked = _settings.PreferIpv6;
    }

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
        foreach (var task in _downloads.Tasks.Where(t => !t.IsFinished).ToArray()) _downloads.Cancel(task);
        _client.Dispose();
        base.OnClosing(e);
    }

    private void Toast(string message)
    {
        ToastText.Text = message;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private static string FriendlyError(Exception error) => error switch
    {
        NetEaseApiException => error.Message,
        HttpRequestException => "网络连接失败，请检查网络后重试",
        TaskCanceledException => "请求超时，请稍后重试",
        _ => error.Message
    };

    private static void ReplaceCollection<T>(ObservableCollection<T> collection, IEnumerable<T> items)
    {
        collection.Clear();
        foreach (var item in items) collection.Add(item);
    }
}
