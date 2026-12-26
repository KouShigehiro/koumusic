using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Xunit;

namespace KouMusic.Tests;

[Collection("WpfUi")]
public sealed class SearchBoxRenderTests
{
    [Fact]
    public void SearchBox_TypedTextIsRenderedAndPlaceholderHidden()
    {
        var output = Path.Combine(Path.GetTempPath(), "KouMusicTests", "searchbox-render.png");
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        var message = WpfTestHost.Run(() =>
        {
            var window = new MainWindow
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = 0,
                Top = 0,
                ShowInTaskbar = false
            };
            window.Show();
            window.UpdateLayout();
            var box = window.SearchBox;
            Assert.Equal(Visibility.Visible, window.SearchPlaceholder.Visibility);

            box.Text = "Jay2000";
            window.UpdateLayout();
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

            var placeholderVisibility = window.SearchPlaceholder.Visibility;
            var bitmap = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(window);
            var origin = box.TransformToAncestor(window).Transform(new Point(0, 0));
            var width = (int)box.ActualWidth;
            var height = (int)box.ActualHeight;
            var pixels = new byte[bitmap.PixelWidth * bitmap.PixelHeight * 4];
            bitmap.CopyPixels(pixels, bitmap.PixelWidth * 4, 0);
            var bright = 0;
            for (var y = Math.Max(0, (int)origin.Y); y < Math.Min(bitmap.PixelHeight, (int)origin.Y + height); y++)
            {
                for (var x = Math.Max(0, (int)origin.X); x < Math.Min(bitmap.PixelWidth, (int)origin.X + width); x++)
                {
                    var offset = (y * bitmap.PixelWidth + x) * 4;
                    if (pixels[offset + 2] > 200 && pixels[offset + 1] > 200 && pixels[offset] > 200) bright++;
                }
            }

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var stream = File.Create(output)) encoder.Save(stream);
            window.Close();
            return (placeholderVisibility, bright, width, height);
        });
        Assert.Equal(Visibility.Collapsed, message.placeholderVisibility);
        Assert.True(message.bright > 80, $"搜索框内白色文字像素过少：{message.bright}（区域 {message.width}×{message.height}）");
    }
}
