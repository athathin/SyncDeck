using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SyncDeck.Phone;
using SyncDeck.Services;
using QRCoder;

namespace SyncDeck;

/// <summary>
/// "Pair a phone" (Settings › Phone): a QR code for SyncDeck's phone app to scan, and a six-digit code to type when
/// scanning isn't possible. Pairing only works while this is open, five minutes at most. A <see cref="Dialog"/>-style card.
/// </summary>
internal sealed class PairPhoneWindow : Window
{
    private readonly Image _qr = new() { Width = 240, Height = 240 };
    private readonly TextBlock _code = new() { FontSize = 32, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, FontFamily = new FontFamily("Cascadia Mono, Consolas") };
    private readonly TextBlock _timer = new() { FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 8, 0, 0), Foreground = Ui.R("Muted") };
    private readonly TextBlock _done = new() { FontSize = 17, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 12, 0, 0), Foreground = Ui.R("Good") };
    private readonly Button _renew = new() { Content = "Make a new code", HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 10, 0, 0), Visibility = Visibility.Collapsed };
    private readonly StackPanel _codes = new();
    private readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromSeconds(1) };
    private DateTime _untilUtc;

    public PairPhoneWindow(Window owner)
    {
        SizeToContent = SizeToContent.WidthAndHeight;
        var muted = Ui.R("Muted");
        var panel = new StackPanel { Width = 380 };
        panel.Children.Add(new TextBlock { Text = "Pair a phone", FontSize = 18, FontWeight = FontWeights.SemiBold });
        panel.Children.Add(new TextBlock
        {
            Text = "Open SyncDeck on your phone and scan this code. The phone must be on the same Wi-Fi as this PC.",
            TextWrapping = TextWrapping.Wrap, Foreground = muted, FontSize = 13, Margin = new Thickness(0, 6, 0, 16)
        });
        _codes.Children.Add(new Border { Background = Brushes.White, CornerRadius = new CornerRadius(12), Padding = new Thickness(10), HorizontalAlignment = HorizontalAlignment.Center, Child = _qr });
        _codes.Children.Add(new TextBlock { Text = "Can't scan? Type this code in the app:", Foreground = muted, FontSize = 13, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 16, 0, 4) });
        _codes.Children.Add(_code);
        _codes.Children.Add(_timer);
        panel.Children.Add(_codes);
        _renew.Click += (_, _) => StartPairing();
        panel.Children.Add(_renew);
        panel.Children.Add(_done);

        var addresses = Server.HomeAddresses();
        panel.Children.Add(new TextBlock
        {
            Text = !Server.Running ? "The phone connection couldn't start (is another program using port " + Protocol.Port + "?)."
                : addresses.Count == 0 ? "This PC doesn't seem to be on a home network, so the phone may not find it."
                : $"This PC: {Environment.MachineName}  ·  {string.Join(", ", addresses)}",
            Foreground = !Server.Running || addresses.Count == 0 ? Ui.R("Danger") : muted,
            FontSize = 12, TextWrapping = TextWrapping.Wrap, HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center,
            Margin = new Thickness(0, 16, 0, 0)
        });

        var close = new Button { Content = "Close", HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0), IsCancel = true, MinWidth = 84 };
        close.Click += (_, _) => Close();
        panel.Children.Add(close);
        Dialog.Card(this, owner, "Pair a phone", panel);

        _tick.Tick += (_, _) => UpdateTimer();
        Pairing.Paired += OnPaired;
        Pairing.CodeChanged += OnCodeChanged;
        Closed += (_, _) =>
        {
            _tick.Stop();
            Pairing.Paired -= OnPaired;
            Pairing.CodeChanged -= OnCodeChanged;
            Pairing.Stop();
        };
        StartPairing();
    }

    private void StartPairing()
    {
        var (secret, code, until) = Pairing.Start();
        _untilUtc = until;
        string fingerprint;
        try { fingerprint = Certificate.Fingerprint(); }
        catch (Exception ex) { Log.Write(ex, "Phone certificate"); fingerprint = ""; }

        var link = Protocol.PairingLink(Environment.MachineName, Server.HomeAddresses(), Protocol.Port, fingerprint, secret);
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(link, QRCodeGenerator.ECCLevel.M);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = new MemoryStream(new PngByteQRCode(data).GetGraphic(8));
        image.EndInit();
        image.Freeze();
        _qr.Source = image;
        RenderOptions.SetBitmapScalingMode(_qr, BitmapScalingMode.NearestNeighbor);

        ShowCode(code);
        _codes.Visibility = Visibility.Visible;
        _renew.Visibility = Visibility.Collapsed;
        _tick.Start();
        UpdateTimer();
    }

    private void ShowCode(string code) => _code.Text = $"{code[..3]} {code[3..]}";

    private void UpdateTimer()
    {
        var left = _untilUtc - DateTime.UtcNow;
        if (left <= TimeSpan.Zero)
        {
            _tick.Stop();
            Pairing.Stop();
            _codes.Visibility = Visibility.Collapsed;
            _renew.Visibility = Visibility.Visible;
            return;
        }
        _timer.Text = $"Works for {left.Minutes}:{left.Seconds:00} more";
    }

    private void OnCodeChanged() => Dispatcher.BeginInvoke(() =>
    {
        if (Pairing.Current is { } current) ShowCode(current.Code);
    });

    private void OnPaired(string name) => Dispatcher.BeginInvoke(async () =>
    {
        _tick.Stop();
        _codes.Visibility = Visibility.Collapsed;
        _renew.Visibility = Visibility.Collapsed;
        _done.Text = $"✓  {name} is paired";
        _done.Visibility = Visibility.Visible;
        await Task.Delay(1800);
        Close();
    });
}
