using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using KouMusic.Models;

namespace KouMusic;

public sealed class StateColorConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value switch
    {
        DownloadState.Completed => new SolidColorBrush(Color.FromRgb(48, 209, 88)),
        DownloadState.Failed => new SolidColorBrush(Color.FromRgb(255, 105, 97)),
        DownloadState.Canceled => new SolidColorBrush(Color.FromRgb(142, 142, 147)),
        DownloadState.Paused => new SolidColorBrush(Color.FromRgb(255, 214, 10)),
        _ => new SolidColorBrush(Color.FromRgb(250, 88, 106))
    };

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class StateToActionConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value switch
    {
        DownloadState.Paused => "继续",
        DownloadState.Failed or DownloadState.Canceled => "重试",
        DownloadState.Completed => "完成",
        _ => "暂停"
    };

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class StateToEnabledConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is not DownloadState.Completed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class CompletedToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is DownloadState.Completed ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class ActionableToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is DownloadState.Completed ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class EmptyToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        string.IsNullOrWhiteSpace(value as string) ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
