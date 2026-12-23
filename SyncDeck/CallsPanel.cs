using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using SyncDeck.Phone;

namespace SyncDeck;

/// <summary>
/// The Calls page's dialler: a search box (name or number), every contact of the phone in a smoothly scrolling list, and Call.
/// The phone makes the call; you talk on the phone or its earbuds. Kept alive between redraws so typing isn't lost.
/// </summary>
internal sealed class CallsPanel : DockPanel
{
    public sealed record Row(string Name, string Number, string? Label)
    {
        public string Shown => Name.Length > 0 ? Name : "Call " + Number;
        public string Detail => Name.Length == 0 ? "" : Label is null ? Number : Number + "  ·  " + Label;
        public string Initial => Name.Length > 0 ? Name[..1].ToUpperInvariant() : "#";
        public string CallName => "Call " + (Name.Length > 0 ? Name + ", " + Number : Number);
    }

    private readonly TextBox _search = new() { FontSize = 15, Padding = new Thickness(10, 8, 40, 8) };   // room on the right for ×
    /// <summary>The × at the end of the search box: empties it.</summary>
    private readonly Button _clear = new()
    {
        Content = Ui.Glyph("\uE711", 12, Ui.R("Muted")),
        Width = 30, Height = 30, Padding = new Thickness(0), Margin = new Thickness(0, 0, 6, 0),
        Background = Brushes.Transparent, BorderThickness = new Thickness(0),
        HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
        Visibility = Visibility.Collapsed, ToolTip = "Clear", Cursor = Cursors.Hand, Focusable = false
    };
    private readonly ListBox _list = new() { Background = Brushes.Transparent, BorderThickness = new Thickness(0), Margin = new Thickness(0, 12, 0, 0) };
    private readonly TextBlock _note = new() { FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) };
    private readonly TextBlock _about = Ui.Muted("", 13, new Thickness(0, 0, 0, 12));
    private readonly Button _call;
    private Phones.Phone? _phone;
    private List<Contacts.Contact> _contacts = [];
    /// <summary>The call asked of the phone and not confirmed yet: its command id, who, which phone.</summary>
    private (string Id, string Who, string PhoneId, string PhoneName)? _asking;
    private readonly System.Windows.Threading.DispatcherTimer _tooSlow = new() { Interval = TimeSpan.FromSeconds(15) };

    public CallsPanel()
    {
        LastChildFill = true;
        DockPanel.SetDock(_about, Dock.Top);
        Children.Add(_about);

        var searchRow = new DockPanel();
        _call = new Button { Content = Ui.IconText(TrayMenu.CallGlyph, "Call", Brushes.White, 14), Style = Ui.S("AccentButton"), Padding = new Thickness(18, 8, 18, 8), Margin = new Thickness(10, 0, 0, 0) };
        Ui.AutomationName(_call, "Call");
        _call.Click += (_, _) => Dial(_list.SelectedItem as Row);
        DockPanel.SetDock(_call, Dock.Right);
        searchRow.Children.Add(_call);
        Ui.AutomationName(_search, "Name or number");
        _search.TextChanged += (_, _) =>
        {
            _clear.Visibility = _search.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            Fill();
        };
        _search.PreviewKeyDown += SearchKeys;
        Ui.AutomationName(_clear, "Clear the search");
        _clear.Click += (_, _) => { _search.Clear(); _search.Focus(); };
        var box = new Grid();
        box.Children.Add(_search);
        box.Children.Add(_clear);
        searchRow.Children.Add(box);
        DockPanel.SetDock(searchRow, Dock.Top);
        Children.Add(searchRow);

        DockPanel.SetDock(_note, Dock.Bottom);
        Children.Add(_note);

        // "Calling" only once the phone says it took the call over; if it doesn't in time, the call is taken back
        Mirror.Delivered += (phoneId, ids, failed) => Dispatcher.BeginInvoke(() =>
        {
            if (_asking is not { } a || a.PhoneId != phoneId || !ids.Contains(a.Id)) return;
            _asking = null;
            _tooSlow.Stop();
            if (failed.Contains(a.Id))
                Say($"{a.PhoneName} couldn't start the call. In the phone app, check Settings › Calls on the PC (calling must be allowed).", "Warn");
            else
                Say($"Calling {a.Who} on {a.PhoneName}: pick up the phone (or earbuds) to talk.", "Good");
        });
        _tooSlow.Tick += (_, _) =>
        {
            _tooSlow.Stop();
            if (_asking is not { } a) return;
            _asking = null;
            if (Mirror.Cancel(a.PhoneId, a.Id))
                Say($"{a.PhoneName} didn't answer, so nothing was called. Is \"Stay connected\" on in the phone app, and is the phone on the home Wi-Fi?", "Warn");
        };

        // every contact, drawn as it scrolls into view, moving by pixels rather than whole rows
        VirtualizingPanel.SetIsVirtualizing(_list, true);
        VirtualizingPanel.SetVirtualizationMode(_list, VirtualizationMode.Recycling);
        VirtualizingPanel.SetScrollUnit(_list, ScrollUnit.Pixel);
        ScrollViewer.SetHorizontalScrollBarVisibility(_list, ScrollBarVisibility.Disabled);
        _list.ItemTemplate = RowTemplate((_, e) =>
        {
            // the round call button on a row: that person, at once
            if ((e.OriginalSource as FrameworkElement)?.DataContext is not Row row) return;
            _list.SelectedItem = row;
            Dial(row);
            e.Handled = true;
        });
        _list.ItemContainerStyle = RowStyle();
        _list.FocusVisualStyle = null;
        _list.MouseDoubleClick += (_, e) => { if (e.OriginalSource is DependencyObject d && ItemsControl.ContainerFromElement(_list, d) is ListBoxItem) Dial(_list.SelectedItem as Row); };
        _list.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Dial(_list.SelectedItem as Row); e.Handled = true; } };
        Ui.AutomationName(_list, "Contacts");
        Children.Add(_list);
    }

    /// <summary>Picks up the phone and its contacts as they are now (the page is shown again, or contacts came).</summary>
    public void Refresh()
    {
        var phone = CallingPhone();
        var contacts = phone is null ? [] : Contacts.Of(phone.Id);
        // the window redraws for many reasons (a sync, a file): only new contacts or another phone change the list
        if (phone?.Id == _phone?.Id && ReferenceEquals(contacts, _contacts) && _list.ItemsSource is not null) return;
        _phone = phone;
        _contacts = contacts;
        _about.Text = _phone is null
            ? "Pair your phone first (Settings › Phone › Pair a phone): calls are made by the phone."
            : _contacts.Count > 0
                ? $"Calls go out from {_phone.Name}: talk on the phone or its earbuds. {_contacts.Count} contacts. Type a name or a number, Enter calls."
                : $"Calls go out from {_phone.Name}. Type a number. To find people by name, turn on \"Calls on the PC\" in the phone app (it sends its contacts here).";
        _search.IsEnabled = _call.IsEnabled = _phone is not null;
        Fill();
    }

    public void FocusSearch() => Dispatcher.BeginInvoke(() => { _search.Focus(); _search.SelectAll(); }, System.Windows.Threading.DispatcherPriority.Input);

    /// <summary>The phone calls go through: the one seen last among those that sent contacts, else the one seen last.</summary>
    public static Phones.Phone? CallingPhone()
    {
        var phones = Phones.All().OrderByDescending(p => p.LastSeenUtc ?? p.PairedUtc).ToList();
        return phones.FirstOrDefault(p => Contacts.Of(p.Id).Count > 0) ?? phones.FirstOrDefault();
    }

    private void Fill()
    {
        var rows = Contacts.Find(_contacts, _search.Text).Select(r => new Row(r.Name, r.Number, r.Label)).ToList();
        _list.ItemsSource = rows;
        if (rows.Count > 0)
        {
            _list.SelectedIndex = 0;
            _list.ScrollIntoView(rows[0]);
        }
        if (_asking is null) _note.Text = "";   // typing doesn't hide how a call is going
    }

    private void SearchKeys(object sender, KeyEventArgs e)
    {
        var count = _list.Items.Count;
        switch (e.Key)
        {
            case Key.Down when count > 0:
                _list.SelectedIndex = Math.Min(_list.SelectedIndex + 1, count - 1);
                break;
            case Key.Up when count > 0:
                _list.SelectedIndex = Math.Max(_list.SelectedIndex - 1, 0);
                break;
            case Key.Enter:
                Dial(_list.SelectedItem as Row);
                break;
            case Key.Escape:
                _search.Clear();
                break;
            default:
                return;
        }
        if (_list.SelectedItem is { } item) _list.ScrollIntoView(item);
        e.Handled = true;
    }

    /// <summary>Calls <paramref name="row"/>, or the number typed when no one is picked.</summary>
    private void Dial(Row? row)
    {
        if (_phone is null) return;
        var typed = _search.Text.Trim();
        var number = row?.Number ?? (Contacts.LooksLikeNumber(typed) ? typed : null);
        if (number is null)
        {
            Say("Pick someone, or type a number.", "Warn");
            return;
        }
        // a call still being asked for is taken back: only the newest one goes
        if (_asking is { } old) Mirror.Cancel(old.PhoneId, old.Id);
        var who = row is { Name.Length: > 0 } ? row.Name + " (" + number + ")" : number;
        if (Mirror.Queue(_phone.Id, Mirror.Do.Dial, "", -1, number) is not { } id) return;
        _asking = (id, who, _phone.Id, _phone.Name);
        _tooSlow.Stop();
        _tooSlow.Start();
        Say($"Asking {_phone.Name} to call {who}…", "Muted");
    }

    private void Say(string text, string color)
    {
        _note.Foreground = Ui.R(color);
        _note.Text = text;
    }

    /// <summary>Rows look like the sidebar's buttons: rounded, a soft highlight on hover, the card color when picked.</summary>
    private static Style RowStyle()
    {
        var border = new FrameworkElementFactory(typeof(Border), "Bg");
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
        border.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        border.SetValue(Border.PaddingProperty, new Thickness(6, 0, 6, 0));
        border.AppendChild(new FrameworkElementFactory(typeof(ContentPresenter)));
        var template = new ControlTemplate(typeof(ListBoxItem)) { VisualTree = border };
        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty, Ui.R("Panel"), "Bg"));
        var picked = new Trigger { Property = ListBoxItem.IsSelectedProperty, Value = true };
        picked.Setters.Add(new Setter(Border.BackgroundProperty, Ui.R("Card"), "Bg"));
        template.Triggers.Add(hover);
        template.Triggers.Add(picked);
        var style = new Style(typeof(ListBoxItem));
        style.Setters.Add(new Setter(Control.TemplateProperty, template));
        style.Setters.Add(new Setter(FrameworkElement.FocusVisualStyleProperty, null));
        style.Setters.Add(new Setter(Control.CursorProperty, Cursors.Hand));
        style.Setters.Add(new Setter(FrameworkElement.MarginProperty, new Thickness(0, 0, 8, 2)));
        return style;
    }

    /// <summary>A row: a round initial, the name, the number with its label under it, and a round call button on the right.</summary>
    private static DataTemplate RowTemplate(RoutedEventHandler call)
    {
        var row = new FrameworkElementFactory(typeof(DockPanel));
        row.SetValue(MarginProperty, new Thickness(4, 6, 4, 6));

        var button = new FrameworkElementFactory(typeof(Button));
        button.SetValue(DockPanel.DockProperty, Dock.Right);
        button.SetValue(WidthProperty, 38.0);
        button.SetValue(HeightProperty, 34.0);
        button.SetValue(Control.PaddingProperty, new Thickness(0));
        button.SetValue(Control.BackgroundProperty, Brushes.Transparent);
        button.SetValue(FrameworkElement.ToolTipProperty, "Call");
        button.SetBinding(System.Windows.Automation.AutomationProperties.NameProperty, new System.Windows.Data.Binding(nameof(Row.CallName)));
        button.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        var glyph = new FrameworkElementFactory(typeof(TextBlock));
        glyph.SetValue(TextBlock.TextProperty, TrayMenu.CallGlyph);
        glyph.SetValue(TextBlock.FontFamilyProperty, Ui.Icons);
        glyph.SetValue(TextBlock.FontSizeProperty, 16.0);
        glyph.SetValue(TextBlock.ForegroundProperty, Ui.R("AccentHover"));
        button.AppendChild(glyph);
        button.AddHandler(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, call);
        row.AppendChild(button);

        var circle = new FrameworkElementFactory(typeof(Border));
        circle.SetValue(WidthProperty, 34.0);
        circle.SetValue(HeightProperty, 34.0);
        circle.SetValue(Border.CornerRadiusProperty, new CornerRadius(17));
        circle.SetValue(Border.BackgroundProperty, Ui.R("Line"));
        circle.SetValue(MarginProperty, new Thickness(0, 0, 12, 0));
        var initial = new FrameworkElementFactory(typeof(TextBlock));
        initial.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(Row.Initial)));
        initial.SetValue(TextBlock.FontSizeProperty, 14.0);
        initial.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
        initial.SetValue(TextBlock.ForegroundProperty, Ui.R("AccentHover"));
        initial.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
        initial.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        circle.AppendChild(initial);
        row.AppendChild(circle);

        var text = new FrameworkElementFactory(typeof(StackPanel));
        text.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        var name = new FrameworkElementFactory(typeof(TextBlock));
        name.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(Row.Shown)));
        name.SetValue(TextBlock.FontSizeProperty, 14.5);
        name.SetValue(TextBlock.ForegroundProperty, Ui.R("Text"));
        text.AppendChild(name);
        var detail = new FrameworkElementFactory(typeof(TextBlock));
        detail.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(Row.Detail)));
        detail.SetValue(TextBlock.FontSizeProperty, 12.0);
        detail.SetValue(TextBlock.ForegroundProperty, Ui.R("Muted"));
        text.AppendChild(detail);
        row.AppendChild(text);

        return new DataTemplate { VisualTree = row };
    }
}
