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
public sealed class ArtistPageIntegrationTests
{
    private readonly ITestOutputHelper _output;

    public ArtistPageIntegrationTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void ArtistPage_LoadsAllAlbumsAndSongs()
    {
        if (Environment.GetEnvironmentVariable("KOU_LIVE_TEST") != "1") return;
        var directory = Path.Combine(Path.GetTempPath(), "KouMusicTests");
        Directory.CreateDirectory(directory);
        var report = WpfTestHost.Run(() =>
        {
            var window = new MainWindow
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = 0,
                Top = 0,
                ShowInTaskbar = false
            };
            window.Show();
            window.NavArtist.IsChecked = true;
            Assert.True(window.ArtistPage.IsVisible, "作者页未显示");

            window.ArtistSearchBox.Text = "张学友";
            window.SearchArtistsButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(WpfTestHost.PumpUntil(() => window.ArtistList.Items.Count > 0, TimeSpan.FromSeconds(25)),
                $"作者搜索结果为空；状态：{window.ArtistStatusText.Text}；提示：{window.ToastText.Text}");
            Assert.True(WpfTestHost.PumpUntil(() => window.AlbumList.Items.Count > 50, TimeSpan.FromSeconds(90)),
                $"全量专辑未加载完成，当前 {window.AlbumList.Items.Count} 张");
            var albumCount = window.AlbumList.Items.Count;
            Assert.True(WpfTestHost.PumpUntil(() => window.AlbumSongsList.Items.Count > 0, TimeSpan.FromSeconds(40)), "专辑曲目为空");
            var songCount = window.AlbumSongsList.Items.Count;
            var songTitle = window.AlbumSongsTitle.Text;
            var songCountText = window.AlbumSongCountText.Text;
            var status = window.ArtistStatusText.Text;

            var bitmap = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(window);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var stream = File.Create(Path.Combine(directory, "artist-page.png"))) encoder.Save(stream);

            window.Close();
            return (albumCount, songCount, songTitle, songCountText, status);
        });
        _output.WriteLine($"专辑 {report.albumCount} 张，当前曲目 {report.songCount} 首（{report.songCountText}），标题：{report.songTitle}，状态：{report.status}");
        Assert.True(report.albumCount >= 100, $"专辑数量不足：{report.albumCount}");
        Assert.True(report.songCount > 3, $"曲目数量不足：{report.songCount}");
        Assert.Contains("首", report.songCountText);
    }
}
