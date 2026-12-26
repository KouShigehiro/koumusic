using System.Windows;
using QRCoder;

namespace KouMusic;

public partial class LoginWindow : Window
{
    private readonly Services.NetEaseClient _client;
    private CancellationTokenSource? _cancellation;
    private string? _key;

    public bool LoginSucceeded { get; private set; }

    public LoginWindow(Services.NetEaseClient client)
    {
        InitializeComponent();
        _client = client;
        Loaded += OnLoaded;
        Closed += OnClosed;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e) => await StartLoginAsync();

    private async Task StartLoginAsync()
    {
        _cancellation?.Cancel();
        _cancellation = new CancellationTokenSource();
        var token = _cancellation.Token;
        try
        {
            StatusText.Text = "正在获取二维码…";
            RefreshButton.IsEnabled = false;
            var session = await _client.CreateQrLoginAsync(token);
            _key = session.Key;
            QrImage.Source = CreateQrImage(session.Url);
            StatusText.Text = "打开网易云音乐 App，扫码并确认登录";
            DetailText.Text = "二维码仅用于官方账户授权，本软件不会收集密码。";
            RefreshButton.IsEnabled = true;
            _ = PollAsync(token);
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            StatusText.Text = "二维码获取失败";
            DetailText.Text = error.Message;
            RefreshButton.IsEnabled = true;
        }
    }

    internal static System.Windows.Media.Imaging.BitmapImage CreateQrImage(string text)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(text, QRCodeGenerator.ECCLevel.M);
        var qrCode = new PngByteQRCode(data);
        var bytes = qrCode.GetGraphic(8, [24, 24, 27], [255, 255, 255]);
        using var stream = new System.IO.MemoryStream(bytes);
        var image = new System.Windows.Media.Imaging.BitmapImage();
        image.BeginInit();
        image.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();
        return image;
    }

    private async Task PollAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested && _key is not null)
        {
            try
            {
                var result = await _client.PollQrLoginAsync(_key, token);
                switch (result.Status)
                {
                    case Models.QrLoginStatus.Scanned:
                        StatusText.Text = "扫码成功，请在手机上确认";
                        break;
                    case Models.QrLoginStatus.Expired:
                        StatusText.Text = "二维码已过期，请刷新";
                        DetailText.Text = "点击右下角“刷新二维码”继续。";
                        return;
                    case Models.QrLoginStatus.Success:
                        StatusText.Text = "登录成功";
                        LoginSucceeded = true;
                        DialogResult = true;
                        return;
                }
                await Task.Delay(1500, token);
            }
            catch (OperationCanceledException) { return; }
            catch
            {
                await Task.Delay(3000, token);
            }
        }
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await StartLoginAsync();
    private void Close_Click(object sender, RoutedEventArgs e) => DialogResult = false;
    private void TitleBar_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e) => DragMove();
    private void OnClosed(object? sender, EventArgs e) => _cancellation?.Cancel();
}
