using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using KouMusic.Models;
using KouMusic.Services;
using Xunit;
using Xunit.Abstractions;

namespace KouMusic.Tests;

public sealed class DownloadSpeedSamplingTests
{
    private readonly ITestOutputHelper _output;

    public DownloadSpeedSamplingTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public async Task SpeedSampler_UpdatesOncePerSecondWithAdaptiveUnit()
    {
        using var client = new NetEaseClient();
        var settings = new AppSettings { DownloadDirectory = Path.GetTempPath(), ConcurrentDownloads = 2 };
        var manager = new DownloadManager(client, settings, null, startSpeedTimer: false);
        var task = new DownloadTask
        {
            Song = new SongItem { Name = "速度测试", Artists = "Kou" },
            State = DownloadState.Downloading
        };
        manager.Tasks.Add(task);

        manager.SampleSpeeds();
        Assert.Equal("", task.Speed);
        task.DownloadedBytes = 1024 * 1024;
        await Task.Delay(1000);
        manager.SampleSpeeds();
        _output.WriteLine($"1 秒增长 1MB 后的速度显示：{task.Speed}");
        Assert.Matches(@"^\d+\.\d (KB|MB)/s$", task.Speed);
        var parts = task.Speed.Split(' ');
        var value = double.Parse(parts[0]);
        var bytesPerSecond = parts[1] == "MB/s" ? value * 1024 * 1024 : value * 1024;
        Assert.InRange(bytesPerSecond, 850 * 1024, 1250 * 1024);

        task.DownloadedBytes = 1024 * 1024 + 512 * 1024;
        await Task.Delay(1000);
        manager.SampleSpeeds();
        _output.WriteLine($"再增长 512KB 后的速度显示：{task.Speed}");
        Assert.Matches(@"^\d+\.\d (B|KB|MB)/s$", task.Speed);

        task.State = DownloadState.Paused;
        manager.SampleSpeeds();
        Assert.Equal("", task.Speed);
        task.State = DownloadState.Completed;
        manager.SampleSpeeds();
        Assert.Equal("", task.Speed);
        manager.Tasks.Remove(task);
    }

    [Fact]
    public async Task TotalSpeed_SumsOnlyDownloadingTasks()
    {
        using var client = new NetEaseClient();
        var settings = new AppSettings { DownloadDirectory = Path.GetTempPath(), ConcurrentDownloads = 2 };
        var manager = new DownloadManager(client, settings, null, startSpeedTimer: false);
        var first = new DownloadTask { Song = new SongItem { Name = "任务一" }, State = DownloadState.Downloading };
        var second = new DownloadTask { Song = new SongItem { Name = "任务二" }, State = DownloadState.Downloading };
        var paused = new DownloadTask { Song = new SongItem { Name = "已暂停" }, State = DownloadState.Paused };
        manager.Tasks.Add(first);
        manager.Tasks.Add(second);
        manager.Tasks.Add(paused);

        manager.SampleSpeeds();
        Assert.Equal(0d, manager.TotalSpeedBytesPerSecond);
        Assert.Equal("0.0 B/s", manager.TotalSpeedText);

        first.DownloadedBytes = 1024 * 1024;
        second.DownloadedBytes = 512 * 1024;
        paused.DownloadedBytes = 2 * 1024 * 1024;
        await Task.Delay(1000);
        manager.SampleSpeeds();
        _output.WriteLine($"双任务总速度：{manager.TotalSpeedText}（{manager.TotalSpeedBytesPerSecond:0} B/s）");
        Assert.InRange(manager.TotalSpeedBytesPerSecond, 1.2 * 1024 * 1024, 1.9 * 1024 * 1024);
        Assert.Equal(DownloadTask.FormatSpeed(manager.TotalSpeedBytesPerSecond), manager.TotalSpeedText);

        second.State = DownloadState.Paused;
        first.DownloadedBytes += 1024 * 1024;
        await Task.Delay(1000);
        manager.SampleSpeeds();
        _output.WriteLine($"暂停一个任务后的总速度：{manager.TotalSpeedText}");
        Assert.Equal("", second.Speed);
        Assert.InRange(manager.TotalSpeedBytesPerSecond, 850 * 1024, 1250 * 1024);

        first.State = DownloadState.Completed;
        manager.SampleSpeeds();
        Assert.Equal(0d, manager.TotalSpeedBytesPerSecond);
        Assert.Equal("0.0 B/s", manager.TotalSpeedText);
        manager.Tasks.Clear();
    }
}

[Collection("WpfUi")]
public sealed class DownloadPageStateTests
{
    private static MainWindow CreateWindow()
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
        window.NavDownloads.IsChecked = true;
        return window;
    }

    private static DownloadTask CreateTask(string name, DownloadState state) => new()
    {
        Song = new SongItem { Name = name, Artists = "ああああ" },
        State = state
    };

    [Fact]
    public void DownloadCenter_SplitsIntoThreeSubPagesAndUpdatesByState()
    {
        var result = WpfTestHost.Run(() =>
        {
            var window = CreateWindow();
            var manager = window.Downloads;
            manager.Tasks.Clear();
            var queued = CreateTask("等待中的歌曲", DownloadState.Queued);
            var downloading = CreateTask("正在下载的歌曲", DownloadState.Downloading);
            downloading.Progress = 42;
            downloading.DownloadedBytes = 4_000_000;
            downloading.TotalBytes = 9_500_000;
            downloading.Speed = "1.8 MB/s";
            downloading.NetworkProtocol = "IPv6";
            downloading.ActualQuality = "无损音质";
            var decoding = CreateTask("正在解码的歌曲", DownloadState.Decoding);
            var paused = CreateTask("暂停中的歌曲", DownloadState.Paused);
            paused.Progress = 18;
            paused.DownloadedBytes = 1_500_000;
            paused.TotalBytes = 8_000_000;
            var completed = CreateTask("已经下载的歌曲", DownloadState.Completed);
            completed.Progress = 100;
            var failed = CreateTask("下载失败的歌曲", DownloadState.Failed);
            failed.Error = "网络连接失败";
            var canceled = CreateTask("已取消的歌曲", DownloadState.Canceled);
            foreach (var task in new[] { queued, downloading, decoding, paused, completed, failed, canceled })
                manager.Tasks.Add(task);
            window.UpdateLayout();
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

            var initialCounts = (window.ActiveTaskList.Items.Count, window.PausedTaskList.Items.Count, window.CompletedTaskList.Items.Count);
            var initialTabCounts = (window.ActiveTabCount.Text, window.PausedTabCount.Text, window.CompletedTabCount.Text);
            var summary = window.ActiveCountText.Text;
            var initialPanels = (window.ActiveTasksPanel.Visibility, window.PausedTasksPanel.Visibility, window.CompletedTasksPanel.Visibility);

            window.DownloadTabPaused.IsChecked = true;
            var pausedPanels = (window.ActiveTasksPanel.Visibility, window.PausedTasksPanel.Visibility, window.CompletedTasksPanel.Visibility);
            window.DownloadTabCompleted.IsChecked = true;
            var completedPanels = (window.ActiveTasksPanel.Visibility, window.PausedTasksPanel.Visibility, window.CompletedTasksPanel.Visibility);

            // 暂停中 -> 下载中
            paused.State = DownloadState.Downloading;
            var afterResume = (window.ActiveTaskList.Items.Count, window.PausedTaskList.Items.Count, window.CompletedTaskList.Items.Count);
            // 下载中 -> 暂停中
            downloading.State = DownloadState.Paused;
            var afterPause = (window.ActiveTaskList.Items.Count, window.PausedTaskList.Items.Count, window.CompletedTaskList.Items.Count);
            // 解码中 -> 已完成
            decoding.State = DownloadState.Completed;
            var afterComplete = (window.ActiveTaskList.Items.Count, window.PausedTaskList.Items.Count, window.CompletedTaskList.Items.Count);
            // 暂停任务取消后归入已结束
            manager.Cancel(downloading);
            var canceledState = downloading.State;
            var afterCancel = (window.ActiveTaskList.Items.Count, window.PausedTaskList.Items.Count, window.CompletedTaskList.Items.Count);
            // 清除已结束
            manager.ClearCompleted();
            var afterClear = (window.ActiveTaskList.Items.Count, window.PausedTaskList.Items.Count, window.CompletedTaskList.Items.Count);
            var completedEmptyVisible = window.NoCompletedTasksPanel.Visibility;
            var activeEmptyVisible = window.NoActiveTasksPanel.Visibility;

            window.DownloadTabActive.IsChecked = true;
            window.UpdateLayout();
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            var bitmap = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(window);
            var directory = Path.Combine(Path.GetTempPath(), "KouMusicTests");
            Directory.CreateDirectory(directory);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var stream = File.Create(Path.Combine(directory, "downloads-page.png"))) encoder.Save(stream);

            manager.Tasks.Clear();
            window.Close();
            return (initialCounts, initialTabCounts, summary, initialPanels, pausedPanels, completedPanels,
                afterResume, afterPause, afterComplete, canceledState, afterCancel, afterClear, completedEmptyVisible, activeEmptyVisible);
        });

        Assert.Equal((3, 1, 3), result.initialCounts);
        Assert.Equal(("3", "1", "3"), result.initialTabCounts);
        Assert.Contains("4 个进行中", result.summary);
        Assert.Contains("1 个已完成", result.summary);
        Assert.Equal((Visibility.Visible, Visibility.Collapsed, Visibility.Collapsed), result.initialPanels);
        Assert.Equal((Visibility.Collapsed, Visibility.Visible, Visibility.Collapsed), result.pausedPanels);
        Assert.Equal((Visibility.Collapsed, Visibility.Collapsed, Visibility.Visible), result.completedPanels);
        Assert.Equal((4, 0, 3), result.afterResume);
        Assert.Equal((3, 1, 3), result.afterPause);
        Assert.Equal((2, 1, 4), result.afterComplete);
        Assert.Equal(DownloadState.Canceled, result.canceledState);
        Assert.Equal((2, 0, 5), result.afterCancel);
        Assert.Equal((2, 0, 0), result.afterClear);
        Assert.Equal(Visibility.Visible, result.completedEmptyVisible);
        Assert.Equal(Visibility.Collapsed, result.activeEmptyVisible);
    }

    [Fact]
    public void DownloadCenter_ShowsLiveTotalSpeedNextToTitle()
    {
        var result = WpfTestHost.Run(() =>
        {
            var window = CreateWindow();
            var manager = window.Downloads;
            manager.Tasks.Clear();
            var title = "下载中心";
            var initialText = window.TotalSpeedText.Text;
            var task = new DownloadTask { Song = new SongItem { Name = "速度测试" }, State = DownloadState.Downloading };
            manager.Tasks.Add(task);
            window.UpdateLayout();
            // 等待 1 秒采样基线建立后，再模拟持续下载增长。
            var baselineDeadline = DateTime.UtcNow.AddMilliseconds(1200);
            WpfTestHost.PumpUntil(() => DateTime.UtcNow >= baselineDeadline, TimeSpan.FromSeconds(3));
            task.DownloadedBytes = 2 * 1024 * 1024;

            var updated = WpfTestHost.PumpUntil(() => manager.TotalSpeedBytesPerSecond > 0, TimeSpan.FromSeconds(5));
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            var activeText = window.TotalSpeedText.Text;

            task.State = DownloadState.Paused;
            var reset = WpfTestHost.PumpUntil(() => manager.TotalSpeedBytesPerSecond <= 0, TimeSpan.FromSeconds(3));
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            var pausedText = window.TotalSpeedText.Text;

            manager.Tasks.Clear();
            window.Close();
            return (title, initialText, updated, activeText, reset, pausedText);
        });

        Assert.Equal("下载中心", result.title);
        Assert.Equal("总速度 0.0 B/s", result.initialText);
        Assert.True(result.updated, "总速度未在 1 秒刷新周期内更新");
        Assert.StartsWith("总速度 ", result.activeText);
        Assert.Matches(@"^总速度 \d+\.\d (B|KB|MB|GB)/s$", result.activeText);
        Assert.NotEqual("总速度 0.0 B/s", result.activeText);
        Assert.True(result.reset, "任务暂停后总速度未归零");
        Assert.Equal("总速度 0.0 B/s", result.pausedText);
    }
}
