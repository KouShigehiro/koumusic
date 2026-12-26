using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Xunit;
using Xunit.Abstractions;

namespace KouMusic.Tests;

[Collection("WpfUi")]
public sealed class ArtistInputTests
{
    private readonly ITestOutputHelper _output;

    public ArtistInputTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void ArtistPage_InputsAreVisibleAndInteractive()
    {
        var report = WpfTestHost.Run(() =>
        {
            var window = new MainWindow
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = 0,
                Top = 0,
                ShowInTaskbar = false,
                Width = 1280,
                Height = 800
            };
            window.Show();
            window.NavArtist.IsChecked = true;
            window.UpdateLayout();
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

            var wideSearch = window.ArtistSearchBox.ActualWidth;
            var wideFilter = window.AlbumFilterBox.ActualWidth;
            var placeholderVisible = window.ArtistSearchPlaceholder.Visibility == Visibility.Visible;
            var filterPlaceholderVisible = window.AlbumFilterPlaceholder.Visibility == Visibility.Visible;

            window.ArtistSearchBox.Text = "ああああ";
            window.AlbumFilterBox.Text = "Hello";
            window.UpdateLayout();
            var placeholderHidden = window.ArtistSearchPlaceholder.Visibility == Visibility.Collapsed;
            var filterPlaceholderHidden = window.AlbumFilterPlaceholder.Visibility == Visibility.Collapsed;
            var clearVisible = window.ClearArtistSearchButton.Visibility == Visibility.Visible;

            window.Width = 1040;
            window.UpdateLayout();
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            var narrowSearch = window.ArtistSearchBox.ActualWidth;
            var narrowFilter = window.AlbumFilterBox.ActualWidth;

            var bitmap = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(window);
            var directory = Path.Combine(Path.GetTempPath(), "KouMusicTests");
            Directory.CreateDirectory(directory);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var stream = File.Create(Path.Combine(directory, "artist-inputs.png"))) encoder.Save(stream);

            window.ClearArtistSearchButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var cleared = window.ArtistSearchBox.Text.Length == 0 && window.ClearArtistSearchButton.Visibility == Visibility.Collapsed;

            window.Close();
            return (wideSearch, narrowSearch, wideFilter, narrowFilter, placeholderVisible, placeholderHidden,
                filterPlaceholderVisible, filterPlaceholderHidden, clearVisible, cleared);
        });

        _output.WriteLine($"作者输入框宽度：1280={report.wideSearch:0} / 1040={report.narrowSearch:0}；专辑筛选框：1280={report.wideFilter:0} / 1040={report.narrowFilter:0}");
        Assert.True(report.wideSearch >= 180, $"作者输入框过窄：{report.wideSearch:0}");
        Assert.True(report.narrowSearch >= 120, $"窄屏作者输入框过窄：{report.narrowSearch:0}");
        Assert.True(report.wideFilter >= 90, $"专辑筛选框过窄：{report.wideFilter:0}");
        Assert.True(report.narrowFilter >= 90, $"窄屏专辑筛选框过窄：{report.narrowFilter:0}");
        Assert.True(report.placeholderVisible, "作者输入框占位提示未显示");
        Assert.True(report.placeholderHidden, "输入后占位提示未隐藏");
        Assert.True(report.filterPlaceholderVisible, "专辑筛选占位提示未显示");
        Assert.True(report.filterPlaceholderHidden, "专辑筛选输入后占位提示未隐藏");
        Assert.True(report.clearVisible, "有内容时清空按钮未显示");
        Assert.True(report.cleared, "清空按钮未生效");
    }

    [Fact]
    public void ArtistAlbumFilter_NarrowsLoadedAlbums()
    {
        if (Environment.GetEnvironmentVariable("KOU_LIVE_TEST") != "1") return;
        var report = WpfTestHost.Run(() =>
        {
            var window = new MainWindow { WindowStartupLocation = WindowStartupLocation.Manual, Left = 0, Top = 0, ShowInTaskbar = false };
            window.Show();
            window.NavArtist.IsChecked = true;
            window.ArtistSearchBox.Text = "ああああ";
            window.SearchArtistsButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(WpfTestHost.PumpUntil(() => window.ArtistList.Items.Count > 0, TimeSpan.FromSeconds(20)), "作者搜索失败");
            Assert.True(WpfTestHost.PumpUntil(() => window.AlbumList.Items.Count >= 59, TimeSpan.FromSeconds(90)),
                $"专辑未加载完整：{window.AlbumList.Items.Count}");

            var total = window.AlbumList.Items.Count;
            window.AlbumFilterBox.Text = "Hello";
            window.UpdateLayout();
            var filtered = window.AlbumList.Items.Count;
            var allMatch = window.AlbumList.Items.Cast<KouMusic.Models.AlbumItem>()
                .All(album => album.Name.Contains("Hello", StringComparison.OrdinalIgnoreCase) ||
                              album.ArtistName.Contains("Hello", StringComparison.OrdinalIgnoreCase) ||
                              album.Company.Contains("Hello", StringComparison.OrdinalIgnoreCase));
            var countText = window.AlbumCountText.Text;

            window.ClearAlbumFilterButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            window.UpdateLayout();
            var restored = window.AlbumList.Items.Count;

            window.Close();
            return (total, filtered, allMatch, countText, restored);
        });
        _output.WriteLine($"专辑总数 {report.total}，筛选 Hello 后 {report.filtered}（{report.countText}），清空后 {report.restored}");
        Assert.Equal(59, report.total);
        Assert.True(report.filtered > 0 && report.filtered < report.total, $"筛选结果异常：{report.filtered}");
        Assert.True(report.allMatch, "筛选结果包含不匹配专辑");
        Assert.Contains("/", report.countText);
        Assert.Equal(report.total, report.restored);
    }
}
