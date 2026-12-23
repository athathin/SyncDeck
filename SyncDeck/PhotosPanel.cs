using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using SyncDeck.Phone;
using SyncDeck.Services;
using Photo = SyncDeck.Phone.PhonePhotos.Photo;

namespace SyncDeck;

/// <summary>
/// The Photos page: the phone's photos and videos, newest first, by month. A click opens one, the right-click menu has the rest
/// (open with, copy, save as, share, delete), and photos can be dragged into another program. Several are selected with the tick
/// on each, Ctrl or Shift; then the bar on top, the menu and dragging are about all of them. Small pictures come from the phone as
/// they scroll into view; a whole file only when something is done with it.
/// </summary>
internal sealed class PhotosPanel : DockPanel
{
    private const double CellSize = 146, Gap = 6;

    /// <summary>A line of the list: a month's title, or photos side by side.</summary>
    private sealed record Line(PhotosPanel Owner, string? Title, IReadOnlyList<Photo> Photos);

    private readonly ListBox _list = new() { Background = Brushes.Transparent, BorderThickness = new Thickness(0), Focusable = false };
    private readonly TextBlock _about = Ui.Muted("", 13, new Thickness(0, 0, 0, 12));
    private readonly TextBlock _note = new() { FontSize = 12.5, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 8, 0, 0), MinHeight = 18 };
    private readonly ComboBox _which = new() { Width = 220, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 12) };
    private readonly DispatcherTimer _check = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly HashSet<Cell> _cells = [];

    private List<Phones.Phone> _phones = [];
    private Phones.Phone? _phone;
    /// <summary>The list of phones is being filled in: what it selects meanwhile isn't the user's choice.</summary>
    private bool _filling;
    private List<Photo> _photos = [];
    /// <summary>Where the arrow keys are.</summary>
    private Photo? _picked;
    /// <summary>The ids of the photos selected, and the one a Shift+click selects from.</summary>
    private readonly HashSet<string> _chosen = [];
    private Photo? _from;
    private readonly Border _bar;
    private readonly TextBlock _barText = new() { FontSize = 13.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 12, 0) };
    private readonly StackPanel _barButtons = new() { Orientation = Orientation.Horizontal };
    private readonly Button _stop = Ui.SmallButton("Stop", "Stop");
    /// <summary>Something is being done with several photos: one such thing at a time, and it can be stopped between two.</summary>
    private CancellationTokenSource? _work;
    private string? _workPhone;
    private int _columns;
    private bool _open;
    /// <summary>The "photos" command sent last: its id, when, and whether the phone took it or said no.</summary>
    private string? _asked;
    private long _askedAt;
    private long? _takenAt;
    private bool _refused;

    public PhotosPanel()
    {
        LastChildFill = true;
        Focusable = true;
        FocusVisualStyle = null;
        Background = Brushes.Transparent;
        SetDock(_about, Dock.Top);
        Children.Add(_about);
        SetDock(_which, Dock.Top);
        Ui.AutomationName(_which, "Phone");
        _which.SelectionChanged += (_, _) => { if (!_filling && _which.SelectedIndex >= 0 && _which.SelectedIndex < _phones.Count) Use(_phones[_which.SelectedIndex]); };
        Children.Add(_which);
        _bar = Bar();
        SetDock(_bar, Dock.Top);
        Children.Add(_bar);
        SetDock(_note, Dock.Bottom);
        Children.Add(_note);

        VirtualizingPanel.SetIsVirtualizing(_list, true);
        VirtualizingPanel.SetVirtualizationMode(_list, VirtualizationMode.Recycling);
        VirtualizingPanel.SetScrollUnit(_list, ScrollUnit.Pixel);
        VirtualizingPanel.SetCacheLength(_list, new VirtualizationCacheLength(0.5));   // half a page ahead: fewer pictures held and asked for
        ScrollViewer.SetHorizontalScrollBarVisibility(_list, ScrollBarVisibility.Disabled);
        _list.ItemTemplate = new DataTemplate { VisualTree = new FrameworkElementFactory(typeof(LineView)) };
        var style = new Style(typeof(ListBoxItem));
        style.Setters.Add(new Setter(Control.TemplateProperty, new ControlTemplate(typeof(ListBoxItem)) { VisualTree = new FrameworkElementFactory(typeof(ContentPresenter)) }));
        style.Setters.Add(new Setter(FocusableProperty, false));
        _list.ItemContainerStyle = style;
        Ui.AutomationName(_list, "Photos on the phone");
        Children.Add(_list);

        _list.SizeChanged += (_, _) => { if (Columns() != _columns) Lay(); };
        PreviewKeyDown += Keys;
        _check.Tick += (_, _) => Check();
        PhonePhotos.Changed += id => Dispatcher.BeginInvoke(() => { if (_open && _phone?.Id == id && _work is null) Load(); });   // (after deleting several, once)
        Mirror.Delivered += (phone, ids, failed) => Dispatcher.BeginInvoke(() =>
        {
            if (_phone?.Id != phone || _asked is null || !ids.Contains(_asked)) return;
            _takenAt = Environment.TickCount64;
            _refused = failed.Contains(_asked);
            _asked = null;
            Check();
        });
    }

    // ---------- the page comes and goes ----------

    /// <summary>The page is on the screen: the phone is asked for its photos.</summary>
    public void Enter()
    {
        var phones = Phones.All().OrderByDescending(p => p.LastSeenUtc ?? p.PairedUtc).ToList();
        if (_open && phones.Select(p => p.Id).SequenceEqual(_phones.Select(p => p.Id))) return;
        var first = !_open;
        _open = true;
        // a phone paired while this page has been around is the one to show; else the one shown last
        var use = (_phones.Count > 0 ? phones.FirstOrDefault(p => _phones.All(o => o.Id != p.Id)) : null)
                  ?? phones.FirstOrDefault(p => p.Id == _phone?.Id) ?? phones.FirstOrDefault();
        _phones = phones;
        _which.Visibility = phones.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        _filling = true;
        _which.ItemsSource = phones.Select(p => p.Name).ToList();
        _which.SelectedIndex = use is null ? -1 : phones.IndexOf(use);
        _filling = false;
        // (not left to SelectionChanged: a phone with the same name as before doesn't count as a change)
        _phone = null;
        Use(use);
        _check.Start();
        if (first) Dispatcher.BeginInvoke(() => Focus(), DispatcherPriority.Input);
    }

    /// <summary>The page was left, or the window hidden: the phone rests, and the pictures leave the memory.</summary>
    public void Leave()
    {
        if (!_open) return;
        _open = false;
        _check.Stop();
        if (_work is null) PhonePhotos.Show(null);   // (what is being saved goes on, then the phone rests)
        _list.ItemsSource = null;
        _columns = 0;
        foreach (var c in _cells.ToList()) c.Free();
        _cells.Clear();
        _photos = [];
        Choose(null);
        FreeMemory();
    }

    /// <summary>Pictures live outside .NET's own memory, so it doesn't notice how much they hold: tidied when they're let go of.</summary>
    private void FreeMemory() => Dispatcher.InvokeAsync(() => GC.Collect(2, GCCollectionMode.Aggressive, true, true), DispatcherPriority.ApplicationIdle);

    private void Use(Phones.Phone? phone)
    {
        if (phone is not null && phone.Id == _phone?.Id) return;
        _phone = phone;
        _picked = null;
        if (_workPhone != phone?.Id) _work?.Cancel();
        Choose(null);
        _asked = null;
        _takenAt = null;
        _refused = false;
        Say("");
        PhonePhotos.Show(phone?.Id);
        Load();
        Ask();
        Check();
    }

    private void Ask()
    {
        if (_phone is null || PhonePhotos.Connected(_phone.Id)) return;
        _askedAt = Environment.TickCount64;
        if (Mirror.Queue(_phone.Id, Mirror.Do.Photos, "") is { } id) _asked = id;
    }

    /// <summary>Says how it stands with the phone, and asks again when it went away.</summary>
    private void Check()
    {
        if (!_open) return;
        if (_phone is null)
        {
            _about.Text = "Pair your phone first (Settings › Phone › Pair a phone): its photos show up here.";
            return;
        }
        var count = _photos.Count(p => !p.V);
        var videos = _photos.Count - count;
        var have = _photos.Count == 0 ? "" : $"{count:N0} photos and {videos:N0} videos";
        if (PhonePhotos.Connected(_phone.Id))
        {
            _refused = false;
            _takenAt = null;
            _about.Text = have.Length > 0 ? $"{have} on {_phone.Name}. Click opens one; right-click for more, or tick several." : $"Getting the list of photos from {_phone.Name}…";
            return;
        }
        var now = Environment.TickCount64;
        if (_refused)
            _about.Text = $"{_phone.Name} isn't showing its photos: in the phone app, turn on Settings › PC › \"Show this phone's photos on the PC\", and give it All files access.";
        else if (_takenAt is { } t && now - t > 10_000)
            _about.Text = $"SyncDeck on {_phone.Name} needs an update to show its photos here (0.3.0 or newer).";
        else if (_takenAt is null && now - _askedAt > 8_000 || _photos.Count > 0)
            _about.Text = (have.Length > 0 ? $"{have} on {_phone.Name}, as last seen. " : "") +
                          $"Waiting for {_phone.Name}: it needs to be on the home Wi-Fi, with \"Stay connected\" on in the phone app.";
        else
            _about.Text = $"Asking {_phone.Name} for its photos…";
        if (now - _askedAt > 32_000) Ask();
    }

    // ---------- the grid ----------

    private int Columns() => Math.Max(1, (int)((_list.ActualWidth - 14) / (CellSize + Gap)));

    private void Load()
    {
        _photos = _phone is null ? [] : PhonePhotos.Of(_phone.Id);
        if (_picked is not null) _picked = _photos.FirstOrDefault(p => p.Id == _picked.Id);
        if (_chosen.Count > 0)
        {
            _chosen.IntersectWith(_photos.Select(p => p.Id));
            ShowBar();
        }
        Lay();
        Check();
    }

    private void Lay()
    {
        if (!_open || _list.ActualWidth < 1) return;
        _columns = Columns();
        var scroll = Descendant<ScrollViewer>(_list);
        var at = scroll?.VerticalOffset ?? 0;
        var lines = new List<Line>();
        foreach (var month in _photos.GroupBy(p => MonthOf(p)))
        {
            lines.Add(new Line(this, month.Key, []));
            lines.AddRange(month.Chunk(_columns).Select(c => new Line(this, null, c)));
        }
        _list.ItemsSource = lines;
        if (at > 0) Dispatcher.BeginInvoke(() => scroll?.ScrollToVerticalOffset(at), DispatcherPriority.Loaded);
    }

    private static string MonthOf(Photo p) => DateTimeOffset.FromUnixTimeMilliseconds(Math.Clamp(p.T, 0, 4_000_000_000_000)).LocalDateTime.ToString("MMMM yyyy");

    private static T? Descendant<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T found || (found = Descendant<T>(child)!) is not null) return found;
        }
        return null;
    }

    private void Pick(Photo? photo, bool show = false)
    {
        _picked = photo;
        foreach (var c in _cells) c.Mark();
        if (show && photo is not null && _list.ItemsSource is List<Line> lines && lines.FirstOrDefault(l => l.Photos.Contains(photo)) is { } line) _list.ScrollIntoView(line);
    }

    private void Keys(object sender, KeyEventArgs e)
    {
        if (_which.IsKeyboardFocusWithin || _bar.IsKeyboardFocusWithin) return;
        var ctrl = Keyboard.Modifiers == ModifierKeys.Control;
        if (Keyboard.Modifiers != ModifierKeys.None && !(ctrl && e.Key is Key.C or Key.A)) return;
        var at = _picked is null ? -1 : _photos.IndexOf(_picked);
        int? to = e.Key switch
        {
            Key.Left => at - 1,
            Key.Right => at + 1,
            Key.Up => at - _columns,
            Key.Down => at < 0 ? 0 : at + _columns,
            Key.Home => 0,
            Key.End => _photos.Count - 1,
            _ => null
        };
        if (to is { } i)
        {
            if (_photos.Count > 0) Pick(_photos[Math.Clamp(i, 0, _photos.Count - 1)], show: true);
        }
        else if (_picked is { } p && e.Key == Key.Enter) Open(p);
        else if (ctrl && e.Key == Key.A) Choose(_photos);
        else if (e.Key == Key.Escape && _chosen.Count > 0) Choose(null);
        else if (_picked is { } s && e.Key == Key.Space) Toggle(s);
        else if (ctrl && e.Key == Key.C && Now() is { Count: > 0 } c) Copy(c);
        else if (e.Key == Key.Delete && Now() is { Count: > 0 } d) Delete(d);
        else return;
        e.Handled = true;
    }

    // ---------- what can be done with a photo ----------

    /// <summary>The menu of a photo; of all the selected ones when it's one of them.</summary>
    private ContextMenu MenuFor(Photo p)
    {
        var menu = new ContextMenu();
        var all = With(p);
        var many = all.Count > 1 ? $" {all.Count} items" : "";
        if (all.Count == 1)
        {
            menu.Items.Add(Ui.Item("Open", () => Open(p), glyph: "\uE8B9"));
            menu.Items.Add(Ui.Item("Open with…", () => OpenWith(p), glyph: "\uE7AC"));
        }
        menu.Items.Add(Ui.Item("Copy" + many, () => Copy(all), glyph: "\uE8C8", keys: "Ctrl+C"));
        menu.Items.Add(Ui.Item(all.Count > 1 ? $"Save{many} to…" : "Save as…", () => Save(all), glyph: "\uE74E"));
        menu.Items.Add(Ui.Item("Share" + many, () => Share(all), glyph: "\uE72D"));
        menu.Items.Add(Ui.Item("Delete" + many, () => Delete(all), glyph: "\uE74D", keys: "Del"));
        if (!_chosen.Contains(p.Id)) menu.Items.Add(Ui.Item("Select", () => Toggle(p), glyph: "\uE762"));
        return menu;
    }

    // ---------- selecting several ----------

    private Border Bar()
    {
        var dock = new DockPanel();
        Button Do(string glyph, string text, Action<List<Photo>> run)
        {
            var b = new Button { Content = Ui.IconText(glyph, text, null, 13), Padding = new Thickness(11, 6, 11, 6), Margin = new Thickness(0, 0, 6, 0) };
            Ui.AutomationName(b, text + " the selected photos");
            b.Click += (_, _) => run(Chosen());
            return b;
        }
        _barButtons.Children.Add(Do("\uE74E", "Save to…", Save));
        _barButtons.Children.Add(Do("\uE8C8", "Copy", Copy));
        _barButtons.Children.Add(Do("\uE72D", "Share", Share));
        _barButtons.Children.Add(Do("\uE74D", "Delete", Delete));
        var none = Ui.IconButton("\uE711", "Select none", () => Choose(null), 12, "Select none (Esc)");
        _barButtons.Children.Add(none);
        _stop.Click += (_, _) => _work?.Cancel();
        var right = new StackPanel { Orientation = Orientation.Horizontal };
        right.Children.Add(_stop);
        right.Children.Add(_barButtons);
        SetDock(right, Dock.Right);
        dock.Children.Add(right);
        dock.Children.Add(_barText);
        var bar = Ui.CardBorder(dock, new Thickness(12, 7, 8, 7));
        bar.Margin = new Thickness(0, 0, 14, 10);
        bar.Visibility = Visibility.Collapsed;
        return bar;
    }

    private void ShowBar()
    {
        var working = _work is not null;
        _bar.Visibility = _chosen.Count > 0 || working ? Visibility.Visible : Visibility.Collapsed;
        _barText.Text = _chosen.Count > 0 ? $"{_chosen.Count:N0} selected" : "";
        _stop.Visibility = working ? Visibility.Visible : Visibility.Collapsed;
        _barButtons.Visibility = working ? Visibility.Collapsed : Visibility.Visible;
        foreach (var c in _cells) c.Mark();
    }

    /// <summary>The selected photos, in the page's order.</summary>
    private List<Photo> Chosen() => _photos.Where(p => _chosen.Contains(p.Id)).ToList();

    /// <summary>What a key is about: the selected photos, else the one the arrow keys are on.</summary>
    private List<Photo> Now() => _chosen.Count > 0 ? Chosen() : _picked is { } p ? [p] : [];

    /// <summary>What the mouse is about: <paramref name="p"/>, and the others selected when it's selected too.</summary>
    private List<Photo> With(Photo p) => _chosen.Contains(p.Id) ? Chosen() : [p];

    /// <summary>Selects exactly these (null: none).</summary>
    private void Choose(IEnumerable<Photo>? photos)
    {
        _chosen.Clear();
        if (photos is not null) _chosen.UnionWith(photos.Select(p => p.Id));
        else _from = null;
        ShowBar();
    }

    private void Toggle(Photo p)
    {
        if (!_chosen.Remove(p.Id)) _chosen.Add(p.Id);
        _from = p;
        ShowBar();
    }

    /// <summary>A click on a photo: opens it; with Ctrl, or while some are selected, selects it (or no longer); with Shift all up to it.</summary>
    private void Click(Photo p)
    {
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            var a = _from is null ? -1 : _photos.FindIndex(x => x.Id == _from.Id);
            var b = _photos.FindIndex(x => x.Id == p.Id);
            if (a < 0) a = b;
            if (b < 0) return;
            _chosen.UnionWith(_photos.Skip(Math.Min(a, b)).Take(Math.Abs(a - b) + 1).Select(x => x.Id));
            _from ??= p;
            ShowBar();
        }
        else if (_chosen.Count > 0 || Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) Toggle(p);
        else Open(p);
    }

    private Window Owner => Window.GetWindow(this) ?? Application.Current.MainWindow!;

    private void Say(string text, string color = "Muted")
    {
        _note.Foreground = Ui.R(color);
        _note.Text = text;
    }

    /// <summary>Runs something that needs the whole file: gets it (saying how far it is), then hands over its path here.</summary>
    private async void Get(Photo p, Func<string, Task> run)
    {
        if (_phone is not { } phone) return;
        try
        {
            var file = await Fetch(phone, p);
            Say("");
            await run(file);
        }
        catch (IOException e) { Say($"{p.Name}: {e.Message}", "Warn"); }
        catch (Exception e)
        {
            Log.Write(e, "Photo");
            Say($"{p.Name}: {e.Message}", "Warn");
        }
    }

    private Task<string> Fetch(Phones.Phone phone, Photo p)
    {
        var shown = 0L;
        var task = PhonePhotos.Fetch(phone.Id, p, done =>
        {
            var now = Environment.TickCount64;
            if (now - Interlocked.Read(ref shown) < 150) return;
            Interlocked.Exchange(ref shown, now);
            Dispatcher.BeginInvoke(() => { if (done < 1) Say($"Getting {p.Name} from {phone.Name}: {done:P0} of {Text.Size(p.S)}"); });
        });
        if (!task.IsCompleted) Say($"Getting {p.Name} from {phone.Name}…");
        return task;
    }

    private void Open(Photo p) => Get(p, file =>
    {
        App.OpenFile(file);
        return Task.CompletedTask;
    });

    private void OpenWith(Photo p) => Get(p, file =>
    {
        Process.Start(new ProcessStartInfo(file) { UseShellExecute = true, Verb = "openas" });
        return Task.CompletedTask;
    });

    /// <summary>
    /// Several photos, one after the other: each is fetched and handed to <paramref name="each"/>, then <paramref name="done"/> gets
    /// the files that came. One that fails doesn't stop the others; the note at the end says how many did and why. Stop ends it.
    /// </summary>
    private async void GetAll(List<Photo> photos, Func<Photo, string, Task>? each, Func<List<string>, Task<string?>> done)
    {
        if (_phone is not { } phone || photos.Count == 0 || Busy()) return;
        using var work = _work = new CancellationTokenSource();
        _workPhone = phone.Id;
        ShowBar();
        var files = new List<string>();
        var failed = 0;
        string? why = null;
        try
        {
            for (var i = 0; i < photos.Count && !work.IsCancellationRequested; i++)
            {
                var p = photos[i];
                if (photos.Count > 1) Say($"{i + 1} of {photos.Count}: {p.Name}");
                try
                {
                    var file = await (photos.Count > 1 ? PhonePhotos.Fetch(phone.Id, p) : Fetch(phone, p));
                    if (each is not null) await each(p, file);
                    files.Add(file);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    failed++;
                    why = $"{p.Name}: {e.Message}";
                    if (!PhonePhotos.Connected(phone.Id)) break;   // the phone went away: the others would only wait too
                }
            }
            var stopped = work.IsCancellationRequested;
            // (stopped: what was saved stays saved, but half a selection isn't copied or shared)
            var said = files.Count > 0 && (!stopped || each is not null) ? await done(files) : null;
            if (failed > 0) Say($"{files.Count} of {photos.Count} done. {why}", "Warn");
            else if (stopped) Say($"Stopped after {files.Count} of {photos.Count}.");
            else Say(said ?? "", "Good");
        }
        catch (Exception e)
        {
            Log.Write(e, "Photos");
            Say(e.Message, "Warn");
        }
        finally
        {
            Worked();
            if (_open && _phone is not null && !ReferenceEquals(PhonePhotos.Of(_phone.Id), _photos)) Load();
            ShowBar();
        }
    }

    private void Worked()
    {
        _work = null;
        _workPhone = null;
        if (!_open) PhonePhotos.Show(null);
    }

    private bool Busy()
    {
        if (_work is null) return false;
        Say("Still busy with the photos before: wait a moment, or press Stop.", "Warn");
        return true;
    }

    private static string Names(List<Photo> photos) => photos.Count == 1 ? photos[0].Name : $"{photos.Count} items";

    private void Copy(List<Photo> photos) => GetAll(photos, null, files =>
    {
        Clipboard.SetDataObject(DataOf(files, picture: true), copy: true);
        FreeMemory();
        return Task.FromResult<string?>(photos.Count == 1 ? $"{photos[0].Name} is copied: paste it in a folder, a message or a picture editor." : $"{files.Count} items are copied: paste them in a folder or a message.");
    });

    /// <summary>The files, and for a single photo also the picture itself (for programs that paste pictures, not files).</summary>
    private static DataObject DataOf(List<string> files, bool picture)
    {
        var data = new DataObject();
        data.SetFileDropList([.. files]);
        if (!picture || files.Count != 1 || !Media.IsImage(files[0])) return data;
        var file = files[0];
        try
        {
            // turned the way it was taken; at most 4096 across, so copying stays quick
            using var stream = File.OpenRead(file);
            var frame = BitmapFrame.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            var turn = (frame.Metadata as BitmapMetadata)?.GetQuery("/app1/ifd/{ushort=274}") is ushort o ? o switch { 3 => 180, 6 => 90, 8 => 270, _ => 0 } : 0;
            var scale = Math.Min(1, 4096.0 / Math.Max(frame.PixelWidth, frame.PixelHeight));
            var change = new TransformGroup { Children = { new ScaleTransform(scale, scale), new RotateTransform(turn) } };
            data.SetImage(new CachedBitmap(new TransformedBitmap(frame, change), BitmapCreateOptions.None, BitmapCacheOption.OnLoad));
        }
        catch (Exception e) when (e is NotSupportedException or IOException or ArgumentException or InvalidOperationException or OverflowException
                                      or System.Runtime.InteropServices.COMException) { }   // a kind Windows can't read here: the file is enough
        return data;
    }

    /// <summary>One photo: where and under what name. Several: into a folder, next to what's there ("name (2)" when a name is taken).</summary>
    private void Save(List<Photo> photos)
    {
        if (photos.Count == 0 || _phone is not { } phone || Busy()) return;
        string? folder = null, single = null;
        if (photos.Count == 1)
        {
            var ext = Path.GetExtension(photos[0].Name);
            var dialog = new SaveFileDialog { Title = "Save as", FileName = photos[0].Name, DefaultExt = ext, AddExtension = true, Filter = $"{ext.TrimStart('.').ToUpperInvariant()} file|*{ext}|All files|*.*" };
            if (dialog.ShowDialog(Owner) != true) return;
            single = dialog.FileName;
        }
        else
        {
            var dialog = new OpenFolderDialog { Title = $"Save {photos.Count} items to" };
            if (dialog.ShowDialog(Owner) != true) return;
            folder = dialog.FolderName;
        }
        var had = photos.Where(p => PhonePhotos.Has(phone.Id, p)).Select(p => p.Id).ToHashSet();
        GetAll(photos, async (p, file) =>
        {
            await Task.Run(() => File.Copy(file, single ?? Tree.FreeName(Path.Combine(folder!, p.Name)), overwrite: single is not null));
            if (!had.Contains(p.Id)) PhonePhotos.LetGo(phone.Id, p);
        }, files => Task.FromResult<string?>(single is not null ? $"Saved as {single}" : $"{files.Count} items are saved in {folder}"));
    }

    private void Share(List<Photo> photos) => GetAll(photos, null, async files =>
    {
        var items = new List<Windows.Storage.IStorageItem>();
        foreach (var file in files) items.Add(await Windows.Storage.StorageFile.GetFileFromPathAsync(file));
        var window = new WindowInteropHelper(Owner).Handle;
        var manager = Windows.ApplicationModel.DataTransfer.DataTransferManagerInterop.GetForWindow(window);
        void Give(Windows.ApplicationModel.DataTransfer.DataTransferManager m, Windows.ApplicationModel.DataTransfer.DataRequestedEventArgs e)
        {
            m.DataRequested -= Give;
            e.Request.Data.Properties.Title = Names(photos);
            e.Request.Data.SetStorageItems(items);
        }
        manager.DataRequested += Give;
        Windows.ApplicationModel.DataTransfer.DataTransferManagerInterop.ShowShareUIForWindow(window);
        return null;
    });

    private async void Delete(List<Photo> photos)
    {
        if (_phone is not { } phone || photos.Count == 0 || Busy()) return;
        var (they, wait) = photos.Count == 1 ? ("is", "It waits") : ("are", "They wait");
        if (!Dialog.Confirm(Owner, photos.Count == 1 ? "Delete from the phone?" : $"Delete {photos.Count} items from the phone?",
                $"{Names(photos)} {they} removed from {phone.Name}. {wait} in the bin of the phone's SyncDeck app for 30 days, and can be put back there.", "Delete")) return;
        if (Busy()) return;
        using var work = _work = new CancellationTokenSource();
        _workPhone = phone.Id;
        ShowBar();
        var at = _photos.FindIndex(p => p.Id == photos[0].Id);
        var gone = 0;
        string? why = null;
        try
        {
            foreach (var p in photos)
            {
                if (work.IsCancellationRequested) break;
                Say(photos.Count == 1 ? $"Deleting {p.Name}…" : $"Deleting {gone + 1} of {photos.Count}: {p.Name}");
                try
                {
                    await PhonePhotos.Delete(phone.Id, p);
                    gone++;
                }
                catch (IOException e)
                {
                    why = $"{p.Name}: {e.Message}";
                    if (!PhonePhotos.Connected(phone.Id)) break;
                }
            }
        }
        finally { Worked(); }
        if (why is not null) Say($"{gone} of {photos.Count} deleted. {why}", "Warn");
        else if (gone < photos.Count) Say($"Stopped after {gone} of {photos.Count}.");
        else Say($"{Names(photos)} {they} in the phone's SyncDeck bin.", "Good");
        if (_open && _phone?.Id == phone.Id)
        {
            Load();
            if (_photos.Count > 0 && at >= 0) Pick(_photos[Math.Min(at, _photos.Count - 1)]);
        }
        ShowBar();
    }

    // ---------- the pieces of the grid ----------

    /// <summary>One line, filled again each time the list hands it other photos.</summary>
    private sealed class LineView : StackPanel
    {
        public LineView()
        {
            Orientation = Orientation.Horizontal;
            DataContextChanged += (_, _) => Fill();
        }

        private void Fill()
        {
            foreach (var old in Children.OfType<Cell>()) old.Free();
            Children.Clear();
            if (DataContext is not Line line) return;
            if (line.Title is not null)
                Children.Add(new TextBlock { Text = line.Title, FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = Ui.R("Text"), Margin = new Thickness(2, 12, 0, 8) });
            foreach (var photo in line.Photos)
            {
                var cell = new Cell(line.Owner, photo);
                line.Owner._cells.Add(cell);
                Children.Add(cell);
            }
        }
    }

    /// <summary>One photo in the grid.</summary>
    private sealed class Cell : Border
    {
        private readonly PhotosPanel _owner;
        private readonly Photo _photo;
        private readonly CancellationTokenSource _gone = new();
        private readonly Border _picture = new() { CornerRadius = new CornerRadius(6) };
        /// <summary>The round tick in the corner: shown under the mouse, and on every photo while some are selected.</summary>
        private readonly Border _tick;
        private readonly TextBlock _tickMark = Ui.Glyph("\uE73E", 11, Brushes.White);
        private Point? _down;

        public Cell(PhotosPanel owner, Photo photo)
        {
            _owner = owner;
            _photo = photo;
            Width = Height = CellSize;
            Margin = new Thickness(0, 0, Gap, Gap);
            CornerRadius = new CornerRadius(8);
            BorderThickness = new Thickness(2);
            Background = Ui.R("Panel");
            Cursor = Cursors.Hand;
            ToolTip = $"{photo.Name}\n{DateTimeOffset.FromUnixTimeMilliseconds(Math.Clamp(photo.T, 0, 4_000_000_000_000)).LocalDateTime:d MMM yyyy HH:mm}  ·  {Text.Size(photo.S)}";
            Ui.AutomationName(this, photo.Name);
            var grid = new Grid();
            grid.Children.Add(_picture);
            if (photo.V)
            {
                var length = TimeSpan.FromMilliseconds(photo.D);
                var badge = Ui.IconText("\uE768", photo.D > 0 ? length.ToString(length.TotalHours >= 1 ? @"h\:mm\:ss" : @"m\:ss") : "Video", Brushes.White, 11);
                grid.Children.Add(new Border
                {
                    Child = badge, Background = new SolidColorBrush(Color.FromArgb(170, 0, 0, 0)), CornerRadius = new CornerRadius(8), Padding = new Thickness(7, 2, 7, 2),
                    Margin = new Thickness(5), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom
                });
            }
            _tickMark.HorizontalAlignment = HorizontalAlignment.Center;
            _tick = new Border
            {
                Width = 24, Height = 24, CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(1.5), BorderBrush = Brushes.White, Margin = new Thickness(6),
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Child = _tickMark, ToolTip = "Select"
            };
            _tick.MouseLeftButtonDown += (_, e) =>
            {
                _owner.Focus();
                if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) _owner.Click(_photo);
                else _owner.Toggle(_photo);
                e.Handled = true;
            };
            grid.Children.Add(_tick);
            Child = grid;
            MouseEnter += (_, _) => Mark();
            MouseLeave += (_, e) =>
            {
                if (_down is not null && e.LeftButton == MouseButtonState.Pressed) Drag();   // a quick one, out of here already
                _down = null;
                Mark();
            };
            Mark();
            _ = Picture();
        }

        protected override System.Windows.Automation.Peers.AutomationPeer OnCreateAutomationPeer() => new System.Windows.Automation.Peers.FrameworkElementAutomationPeer(this);

        public void Mark()
        {
            var chosen = _owner._chosen.Contains(_photo.Id);
            BorderBrush = chosen ? Ui.R("Accent") : _owner._picked?.Id == _photo.Id ? Ui.R("Muted") : Brushes.Transparent;
            _picture.Opacity = chosen ? 0.75 : 1;
            _tick.Visibility = chosen || IsMouseOver || _owner._chosen.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            _tick.Background = chosen ? Ui.R("Accent") : TickBack;
            _tickMark.Visibility = chosen ? Visibility.Visible : Visibility.Hidden;
        }

        private static readonly Brush TickBack = Ui.Hex("#80000000");

        /// <summary>Scrolled away: a small picture not asked for yet isn't any more.</summary>
        public void Free()
        {
            _gone.Cancel();
            _owner._cells.Remove(this);
        }

        private async Task Picture()
        {
            if (_owner._phone is not { } phone) return;
            try
            {
                await Task.Delay(60, _gone.Token);   // (what only flies by isn't asked for)
                if (await PhonePhotos.Thumb(phone.Id, _photo, _gone.Token) is not { } file || _gone.IsCancellationRequested)
                {
                    if (!_gone.IsCancellationRequested) _picture.Child = Center(Ui.Glyph(_photo.V ? "\uE714" : "\uE8B9", 28));
                    return;
                }
                var bytes = await File.ReadAllBytesAsync(file, _gone.Token);
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.StreamSource = new MemoryStream(bytes);
                image.EndInit();
                image.Freeze();
                _picture.Background = new ImageBrush(image) { Stretch = Stretch.UniformToFill };
            }
            catch (OperationCanceledException) { }
            catch (Exception e) when (e is IOException or NotSupportedException or UnauthorizedAccessException) { _picture.Child = Center(Ui.Glyph("\uE8B9", 28)); }
        }

        private static TextBlock Center(TextBlock t)
        {
            t.HorizontalAlignment = HorizontalAlignment.Center;
            return t;
        }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            _owner.Focus();
            _owner.Pick(_photo);
            _down = e.ClickCount == 1 ? e.GetPosition(this) : null;   // (a double-click opens once too)
            e.Handled = true;
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            if (_down is null) return;   // it was a drag, or began elsewhere
            _down = null;
            _owner.Click(_photo);
        }

        /// <summary>Dragged: the file is fetched first (quick for a photo), and the drag starts if the button is still down.</summary>
        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (_down is not { } from || e.LeftButton != MouseButtonState.Pressed) return;
            var moved = e.GetPosition(this) - from;
            if (Math.Abs(moved.X) < 6 && Math.Abs(moved.Y) < 6) return;
            Drag();
        }

        private void Drag()
        {
            _down = null;
            _owner.GetAll(_owner.With(_photo), null, files =>
            {
                if (Mouse.LeftButton == MouseButtonState.Pressed) DragDrop.DoDragDrop(_owner, DataOf(files, picture: false), DragDropEffects.Copy);
                return Task.FromResult<string?>(null);
            });
        }

        protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
        {
            _owner.Focus();
            _owner.Pick(_photo);
            var menu = _owner.MenuFor(_photo);
            menu.PlacementTarget = this;
            menu.IsOpen = true;
            e.Handled = true;
        }
    }
}
