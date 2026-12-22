using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SyncDeck.Services;

namespace SyncDeck;

/// <summary>
/// SyncDeck's window: the pages on the left (Folders, Calls, Photos, Sent &amp; received, Restore bin, Phones, Settings), the page on the right.
/// Every page is drawn again from the data when something changes.
/// </summary>
internal sealed partial class MainWindow : Window
{
    private readonly Grid _right = new();
    private readonly StackPanel _nav = new() { Margin = new Thickness(10, 0, 10, 10) };
    private string _page = "Folders";
    private readonly System.Windows.Threading.DispatcherTimer _redrawSoon = new() { Interval = TimeSpan.FromMilliseconds(150) };

    public static readonly string[] Pages = ["Folders", "Calls", "Photos", "Sent", "Bin", "Phones", "Settings"];

    /// <summary>The Calls page's dialler, kept between redraws (what's typed and the scroll stay).</summary>
    private readonly CallsPanel _calls = new();

    /// <summary>The Photos page, kept between redraws (the scroll stays, and pictures aren't loaded again).</summary>
    private readonly PhotosPanel _photos = new();
    private UIElement? _photosPage;

    public MainWindow()
    {
        Title = "SyncDeck";
        Width = 1080;
        Height = 760;
        MinWidth = 780;
        MinHeight = 520;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = Ui.R("Bg");
        Foreground = Ui.R("Text");
        FontFamily = new FontFamily("Segoe UI");
        UseLayoutRounding = true;
        Icon = BitmapFrame.Create(new Uri("pack://application:,,,/Assets/icon.ico"));
        App.DarkTitleBar(this);

        var body = new Grid();
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(240) });
        body.ColumnDefinitions.Add(new ColumnDefinition());
        body.Children.Add(new Border { Background = Ui.R("Panel"), BorderBrush = Ui.R("Line"), BorderThickness = new Thickness(0, 0, 1, 0), Child = Sidebar() });
        Grid.SetColumn(_right, 1);
        body.Children.Add(_right);
        Content = body;

        _page = Pages.Contains(Store.Current.Page) && Store.Current.Page != "Settings" ? Store.Current.Page : "Folders";
        void Soon() => Dispatcher.BeginInvoke(() => { _redrawSoon.Stop(); _redrawSoon.Start(); });
        Folders.Changed += Soon;
        Bin.Changed += Soon;
        Transfers.Changed += Soon;
        Phone.Phones.Changed += Soon;
        Store.Changed += Soon;
        _redrawSoon.Tick += (_, _) =>
        {
            _redrawSoon.Stop();
            if (IsVisible) Redraw();
        };
        IsVisibleChanged += (_, _) => { if (IsVisible) Redraw(); else _photos.Leave(); };
        // minimized, the Photos page rests: no pictures in the memory, and the phone isn't kept busy
        StateChanged += (_, _) => { if (WindowState == WindowState.Minimized) _photos.Leave(); else if (_page == "Photos") Redraw(); };

        void Key(Key key, Action run) => InputBindings.Add(new KeyBinding(new Command(run), key, ModifierKeys.Control));
        for (var i = 0; i < Pages.Length; i++)
        {
            var page = Pages[i];
            Key(System.Windows.Input.Key.D1 + i, () => Go(page));
        }
        Key(System.Windows.Input.Key.N, AddFolder);
        Redraw();
    }

    public void Go(string page)
    {
        if (page == "Settings")
        {
            // (the settings are a window of their own, the same in every Deck app)
            ShowSettings();
            return;
        }
        _page = Pages.Contains(page) ? page : "Folders";
        Store.Update(s => s.Page = _page);
        Redraw();
    }

    public void Redraw()
    {
        FillNav();
        if (_page == "Photos" && IsVisible && WindowState != WindowState.Minimized)
        {
            // (it follows the phone by itself: drawing the window again leaves it as it is)
            _photosPage ??= PhotosPage();
            if (!_right.Children.Contains(_photosPage))
            {
                _right.Children.Clear();
                _right.Children.Add(_photosPage);
            }
            _photos.Enter();
            return;
        }
        _photos.Leave();
        _right.Children.Clear();
        UIElement page;
        try
        {
            page = _page switch
            {
                "Calls" => CallsPage(),
                "Sent" => SentPage(),
                "Bin" => BinPage(),
                "Phones" => PhonesPage(),
                _ => FoldersPage()
            };
        }
        catch (Exception e)
        {
            Log.Write(e, "Page " + _page);
            page = Page(_page, Ui.Muted("This page couldn't be shown: " + e.Message + " (details in error.log in the data folder).", 14));
        }
        _right.Children.Add(page);
    }

    // ---------- the left side ----------

    private UIElement Sidebar()
    {
        var dock = new DockPanel();
        var title = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(20, 18, 12, 18) };
        title.Children.Add(new Image { Source = new BitmapImage(new Uri("pack://application:,,,/Assets/icon-256.png")), Width = 28, Height = 28 });
        title.Children.Add(new TextBlock { Text = "SyncDeck", FontSize = 20, FontWeight = FontWeights.SemiBold, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
        DockPanel.SetDock(title, Dock.Top);
        dock.Children.Add(title);

        var bottom = new StackPanel { Margin = new Thickness(10, 8, 10, 12) };
        bottom.Children.Add(NavButton("", "Settings", () => Go("Settings"), false));
        bottom.Children.Add(Ui.Muted("SyncDeck " + App.VersionText + "  ·  only on your home Wi-Fi", 11.5, new Thickness(12, 8, 0, 0)));
        var bottomBorder = new Border { BorderBrush = Ui.R("Line"), BorderThickness = new Thickness(0, 1, 0, 0), Child = bottom };
        DockPanel.SetDock(bottomBorder, Dock.Bottom);
        dock.Children.Add(bottomBorder);
        dock.Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _nav });
        return dock;
    }


    private void FillNav()
    {
        _nav.Children.Clear();
        var folders = Folders.All().Count;
        var waiting = Transfers.Waiting().Count;
        var bin = Bin.All().Count;
        var phones = Phone.Phones.All().Count;
        _nav.Children.Add(NavButton("", "Folders", () => Go("Folders"), _page == "Folders", folders > 0 ? folders.ToString() : null));
        _nav.Children.Add(NavButton(TrayMenu.CallGlyph, "Calls", () => Go("Calls"), _page == "Calls"));
        _nav.Children.Add(NavButton("\uE91B", "Photos", () => Go("Photos"), _page == "Photos"));
        _nav.Children.Add(NavButton("", "Sent & received", () => Go("Sent"), _page == "Sent", waiting > 0 ? waiting + " waiting" : null));
        _nav.Children.Add(NavButton("", "Restore bin", () => Go("Bin"), _page == "Bin", bin > 0 ? bin.ToString() : null));
        _nav.Children.Add(NavButton("", "Phones", () => Go("Phones"), _page == "Phones", phones > 0 ? phones.ToString() : null));
    }

    private static Button NavButton(string glyph, string label, Action click, bool current, string? count = null)
    {
        var row = new DockPanel();
        if (count is not null)
        {
            var c = new TextBlock { Text = count, FontSize = 12, Foreground = Ui.R("Muted"), VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(c, Dock.Right);
            row.Children.Add(c);
        }
        var icon = Ui.Glyph(glyph, 15, current ? Ui.R("Text") : Ui.R("Muted"));
        icon.Width = 22;
        row.Children.Add(icon);
        row.Children.Add(new TextBlock { Text = label, FontSize = 14, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
        var b = new Button
        {
            Content = row,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(12, 9, 12, 9),
            Margin = new Thickness(0, 0, 0, 2),
            Background = current ? Ui.R("Card") : Brushes.Transparent
        };
        Ui.AutomationName(b, label);
        b.Click += (_, _) => click();
        return b;
    }

    /// <summary>Calls: the dialler fills the page (its list scrolls by itself, so no page scrolling around it).</summary>
    private UIElement CallsPage()
    {
        if (_calls.Parent is Panel old) old.Children.Remove(_calls);
        _calls.Refresh();
        var dock = new DockPanel { Margin = new Thickness(32, 24, 32, 20), MaxWidth = 760, HorizontalAlignment = HorizontalAlignment.Left };
        var title = Ui.PageTitle("Calls");
        title.Margin = new Thickness(0, 0, 0, 12);
        DockPanel.SetDock(title, Dock.Top);
        dock.Children.Add(title);
        dock.Children.Add(_calls);
        return dock;
    }

    private UIElement PhotosPage()
    {
        var dock = new DockPanel { Margin = new Thickness(32, 24, 32, 16) };
        var title = Ui.PageTitle("Photos");
        title.Margin = new Thickness(0, 0, 0, 12);
        DockPanel.SetDock(title, Dock.Top);
        dock.Children.Add(title);
        dock.Children.Add(_photos);
        return dock;
    }

    /// <summary>Shows the Calls page with the cursor in its search box.</summary>
    public void ShowCalls()
    {
        Go("Calls");
        _calls.FocusSearch();
    }

    // ---------- shared page pieces ----------

    /// <summary>A page: a title row (with buttons on the right), then its content, scrolling.</summary>
    private static UIElement Page(string title, UIElement content, params UIElement[] buttons)
    {
        var dock = new DockPanel { Margin = new Thickness(32, 24, 32, 0) };
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 16) };
        var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        foreach (var b in buttons)
        {
            if (b is FrameworkElement fe) fe.Margin = new Thickness(8, 0, 0, 0);
            right.Children.Add(b);
        }
        DockPanel.SetDock(right, Dock.Right);
        head.Children.Add(right);
        head.Children.Add(Ui.PageTitle(title));
        DockPanel.SetDock(head, Dock.Top);
        dock.Children.Add(head);
        if (content is FrameworkElement { MaxWidth: < double.PositiveInfinity } narrow)
        {
            var column = new Grid();
            column.ColumnDefinitions.Add(new ColumnDefinition { MaxWidth = narrow.MaxWidth });
            column.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0, GridUnitType.Star) });
            narrow.MaxWidth = double.PositiveInfinity;
            narrow.HorizontalAlignment = HorizontalAlignment.Stretch;
            column.Children.Add(narrow);
            content = column;
        }
        if (content is FrameworkElement f) f.Margin = new Thickness(0, 0, 0, 28);
        dock.Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = content });
        return dock;
    }

    private static Button AccentButton(string glyph, string text, Action click)
    {
        var b = new Button { Content = Ui.IconText(glyph, text, Brushes.White, 13), Style = Ui.S("AccentButton"), Padding = new Thickness(14, 8, 14, 8) };
        Ui.AutomationName(b, text);
        b.Click += (_, _) => click();
        return b;
    }

    private static Button PlainButton(string glyph, string text, Action click)
    {
        var b = new Button { Content = Ui.IconText(glyph, text, null, 13), Padding = new Thickness(12, 8, 12, 8) };
        Ui.AutomationName(b, text);
        b.Click += (_, _) => click();
        return b;
    }

    private static TextBlock Section(string text) => new()
    {
        Text = text,
        FontSize = 13,
        FontWeight = FontWeights.SemiBold,
        Foreground = Ui.R("Muted"),
        Margin = new Thickness(2, 18, 0, 8)
    };

    /// <summary>A row: an icon, a title and a quiet line under it, buttons on the right.</summary>
    private static Border Row(string glyph, string title, string detail, Brush? detailBrush, params Button[] buttons)
    {
        var dock = new DockPanel();
        var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        foreach (var b in buttons) right.Children.Add(b);
        DockPanel.SetDock(right, Dock.Right);
        dock.Children.Add(right);
        var icon = Ui.Glyph(glyph, 18);
        icon.Margin = new Thickness(0, 0, 14, 0);
        DockPanel.SetDock(icon, Dock.Left);
        dock.Children.Add(icon);
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = title, FontSize = 14, TextTrimming = TextTrimming.CharacterEllipsis });
        var line = Ui.Muted(detail, 12.5, new Thickness(0, 2, 0, 0));
        line.TextWrapping = TextWrapping.NoWrap;
        line.TextTrimming = TextTrimming.CharacterEllipsis;
        if (detailBrush is not null) line.Foreground = detailBrush;
        text.Children.Add(line);
        dock.Children.Add(text);
        var card = Ui.CardBorder(dock, new Thickness(16, 10, 10, 10));
        card.Margin = new Thickness(0, 0, 0, 6);
        return card;
    }
}
