using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using SyncDeck.Services;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

using DeckUpdates;

namespace SyncDeck;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (FolderWindow.Asked(args)) return 0;
        Updater.Init("SyncDeck", Paths.Data, args, enabled: Environment.GetEnvironmentVariable("SYNCDECK_DATA") is not { Length: > 0 });

        if (args.Contains("--quit", StringComparer.OrdinalIgnoreCase)) { QuitRunning(); return 0; }

        // "SyncDeck.exe --send <file>…" (Explorer's "Send to phone", once per picked file)
        var sendIndex = Array.FindIndex(args, a => a.Equals("--send", StringComparison.OrdinalIgnoreCase));
        var toSend = sendIndex >= 0 ? args.Skip(sendIndex + 1).Where(a => !a.StartsWith("--")).ToList() : [];

        var asked = Asked.Is(args);   // "--dial <number>", "--answer", "--decline", "--reply <tag> <text>", "--press <tag> <button>"
        if (asked) Asked.Leave(args);

        // one SyncDeck per Windows user and data folder: a second start hands its files over (or brings the window up)
        var key = Environment.GetEnvironmentVariable("SYNCDECK_DATA") is { Length: > 0 } data
            ? "-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(data.ToLowerInvariant())))[..12]
            : "";
        using var mutex = new Mutex(false, @"Local\SyncDeck-SingleInstance" + key);
        using var show = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\SyncDeck-Show" + key);
        bool first;
        try { first = mutex.WaitOne(0); }
        catch (AbandonedMutexException) { first = true; }
        if (!first)
        {
            if (toSend.Count > 0) App.HandOver(toSend);
            else if (!asked) show.Set();
            return 0;
        }
        try
        {
            var hidden = asked || args.Contains("--tray", StringComparer.OrdinalIgnoreCase) || toSend.Count > 0;
            new App(hidden, show, toSend).Run();
        }
        finally { mutex.ReleaseMutex(); }
        return 0;
    }

    /// <summary>"SyncDeck.exe --quit": asks the running SyncDeck (same data folder) to exit and waits up to 15 s for it to be gone.</summary>
    private static void QuitRunning()
    {
        var me = Environment.ProcessId;
        bool Running() => Process.GetProcessesByName("SyncDeck").Any(p => p.Id != me);
        if (!Running()) return;
        File.WriteAllText(Paths.QuitRequest, DateTime.UtcNow.ToString("O"));
        var until = DateTime.UtcNow.AddSeconds(15);
        while (Running() && DateTime.UtcNow < until) Thread.Sleep(200);
        try { File.Delete(Paths.QuitRequest); } catch { }
    }
}

/// <summary>SyncDeck: folders kept in step between this PC and the phone over the home Wi-Fi, quick send, and a shared clipboard.</summary>
internal sealed class App : Application
{
    public static string VersionText =>
        Assembly.GetExecutingAssembly().GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{v.Build}" : "0.0.0";

    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    private readonly bool _startHidden;
    private readonly EventWaitHandle _show;
    private readonly List<string> _firstSend;
    private Forms.NotifyIcon? _tray;
    private Forms.ToolStripMenuItem? _pauseItem;
    private MainWindow? _window;
    private bool _toldAboutTray;
    private bool _exiting;
    private FileSystemWatcher? _quitWatcher;
    private FileSystemWatcher? _sendWatcher;
    private MessageWindow? _clipboardWindow;
    private Action? _balloonClick;
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromMinutes(1) };
    private readonly DispatcherTimer _sendSoon = new() { Interval = TimeSpan.FromMilliseconds(700) };
    private DateTime _lastPurge;

    public new static App Current => (App)Application.Current;

    /// <summary>A copy started with its own data folder (tests): it doesn't touch Windows' start list or Explorer's menu.</summary>
    public static bool IsTestCopy => Environment.GetEnvironmentVariable("SYNCDECK_DATA") is { Length: > 0 };

    public App(bool startHidden, EventWaitHandle show, List<string> send)
    {
        _startHidden = startHidden;
        _show = show;
        _firstSend = send;
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/SyncDeck;component/Theme.xaml") });
        // a new version installs first (and restarts as it); otherwise the start goes on
        Updater.Start(this, Asked.Rest(e.Args), quiet: _startHidden, then: Begin);
    }

    private void Begin()
    {
        Ui.DarkTextMenus();
        DispatcherUnhandledException += (_, args) =>
        {
            Log.Write(args.Exception, "UI");
            args.Handled = true;
        };
        TaskScheduler.UnobservedTaskException += (_, args) => { Log.Write(args.Exception, "Task"); args.SetObserved(); };

        // the first start turns Start with Windows on (asked for); after that the switch in Settings decides.
        // A test copy (its own SYNCDECK_DATA) leaves Windows' start list and Explorer's menu to the real one.
        if (!IsTestCopy)
        {
            if (!Store.Current.StartupChosen)
            {
                StartsWithWindows = true;
                Store.Update(s => s.StartupChosen = true);
            }
            Shell.Register(Store.Current.SendToMenu);
        }

        Toasts.Start();   // before any window: it sets SyncDeck's app id

        _window = new MainWindow();
        _window.Closing += (_, args) =>
        {
            if (_exiting) return;
            args.Cancel = true;
            _window.Hide();
            if (!_toldAboutTray)
            {
                _toldAboutTray = true;
                Note("SyncDeck is still running", "Your phone can keep syncing. Click the tray icon to open it, right-click to exit.");
            }
        };

        CreateTray();
        Folders.StartWatching();
        Phone.Status.Start();
        Phone.Server.Start();
        Phone.Server.Received += (phone, files) => Dispatcher.BeginInvoke(() => Arrived(phone, files));
        Phone.Server.Delivered += (phone, files) => Dispatcher.BeginInvoke(() => Delivered(phone, files));
        Phone.Server.ClipboardText += text => Dispatcher.BeginInvoke(() => PutOnClipboard(text));
        ListenToClipboard();
        if (!_startHidden) ShowWindow();
        Updater.AfterStart(() => _window, quit: Quit);
        WatchForQuit();
        WatchForSends();
        Asked.Watch(Dispatcher, Do);
        Phone.Mirror.MayNotOpen += _ => Dispatcher.BeginInvoke(() => Note("The phone has to allow that button",
            "It opens an app. On the phone: SyncDeck › Settings › Notifications & calls › Allow."));
        if (_firstSend.Count > 0) Dispatcher.BeginInvoke(() => QueueForPhone(_firstSend), DispatcherPriority.ApplicationIdle);

        Folders.Changed += () => Dispatcher.BeginInvoke(UpdateTray);
        Store.Changed += () => Dispatcher.BeginInvoke(UpdateTray);
        UpdateTray();
        _clock.Tick += (_, _) => Tick();
        _clock.Start();
        Dispatcher.BeginInvoke(Tick, DispatcherPriority.ApplicationIdle);

        new Thread(() =>
        {
            while (true)
            {
                try { _show.WaitOne(); }
                catch (ObjectDisposedException) { return; }
                Dispatcher.BeginInvoke(ShowWindow);
            }
        }) { IsBackground = true, Name = "SyncDeck show" }.Start();
    }

    /// <summary>Every minute: the tray's "last synced" text; every six hours: old files leave the restore bin.</summary>
    private void Tick()
    {
        UpdateTray();
        Phone.Status.Write();
        if (DateTime.UtcNow - _lastPurge < TimeSpan.FromHours(6)) return;
        _lastPurge = DateTime.UtcNow;
        var days = Store.Current.BinDays;
        Task.Run(() =>
        {
            try { Bin.Purge(days); Phone.PhonePhotos.Purge(); }
            catch (Exception e) { Log.Write(e, "Bin purge"); }
        });
    }

    /// <summary>What BarDeck asks for: an answer to the call coming in, the end of the one in progress, a reply, a pressed button, or a call.</summary>
    private void Do(string[] args)
    {
        string Rest(int from) => string.Join(' ', args.Skip(from)).Trim();
        switch (args[0].ToLowerInvariant())
        {
            case "--answer" when Phone.Status.Call is { Rings: true } call:
                Phone.Mirror.Queue(call.PhoneId, Phone.Mirror.Do.Answer, call.Key);
                break;
            case "--decline" when Phone.Status.Call is { } call:
                Phone.Mirror.Queue(call.PhoneId, Phone.Mirror.Do.Decline, call.Key);
                break;
            case "--reply" when Rest(2) is { Length: > 0 } text && !Toasts.Reply(args[1], text):
                Note("The reply was not sent", "That message isn't on the phone any more, or the phone is not connected.");
                break;
            case "--press" when args.Length > 2 && int.TryParse(args[2], out var button) && !Toasts.Press(args[1], button):
                Note("That was not done", "The notification isn't on the phone any more, or the phone is not connected.");
                break;
            case "--dial" when Rest(1) is { Length: > 0 } number:
                if (Phone.Status.Connected is { } phone) Phone.Mirror.Queue(phone, Phone.Mirror.Do.Dial, "", -1, number);
                else Note("The phone isn't connected", "It has to be on the home Wi-Fi with \"Stay connected\" on to call from here.");
                break;
        }
    }

    // ---------- the tray ----------

    private void CreateTray()
    {
        var iconStream = GetResourceStream(new Uri("pack://application:,,,/Assets/icon.ico"))!.Stream;
        var menu = new Forms.ContextMenuStrip();
        TrayMenu.Style(menu);
        menu.Items.Add(TrayMenu.Item("Open SyncDeck", TrayMenu.OpenGlyph, (_, _) => ShowWindow()));
        menu.Items.Add(TrayMenu.Item("Send files to the phone…", TrayMenu.SendGlyph, (_, _) => PickAndSend()));
        menu.Items.Add(TrayMenu.Item("Call from the phone…", TrayMenu.CallGlyph, (_, _) => OpenCall()));
        menu.Items.Add(TrayMenu.Item("Received files", TrayMenu.FolderGlyph, (_, _) => OpenFolder(Store.Current.ReceivedPath)));
        menu.Items.Add(TrayMenu.Separator());
        _pauseItem = TrayMenu.Item("Pause folder syncing", TrayMenu.PauseGlyph, (_, _) => Store.Update(s => s.Paused = !s.Paused), Store.Current.Paused);
        menu.Items.Add(_pauseItem);
        menu.Items.Add(TrayMenu.Separator());
        menu.Items.Add(TrayMenu.Item("Exit", TrayMenu.ExitGlyph, (_, _) => Quit()));
        TrayMenu.Fit(menu);
        _tray = new Forms.NotifyIcon
        {
            Icon = new System.Drawing.Icon(iconStream, Forms.SystemInformation.SmallIconSize),
            Text = "SyncDeck",
            ContextMenuStrip = menu,
            Visible = true
        };
        _tray.MouseClick += (_, args) =>
        {
            if (args.Button == Forms.MouseButtons.Left) ShowWindow();
        };
        _tray.BalloonTipClicked += (_, _) =>
        {
            var act = _balloonClick ?? ShowWindow;
            _balloonClick = null;
            act();
        };
        _tray.BalloonTipClosed += (_, _) => _balloonClick = null;
    }

    /// <summary>The tray icon's tooltip: how many folders, and when a phone last synced (Windows allows 127 characters).</summary>
    private void UpdateTray()
    {
        if (_tray is null) return;
        var s = Store.Current;
        if (_pauseItem is not null) TrayMenu.SetChecked(_pauseItem, s.Paused);
        var folders = Folders.All();
        var lines = new List<string> { "SyncDeck" };
        if (s.Paused) lines.Add("Folder syncing is paused");
        else if (folders.Count == 0) lines.Add("No folders synced yet");
        else
        {
            lines.Add(folders.Count == 1 ? "1 folder" : $"{folders.Count} folders");
            var last = folders.SelectMany(f => f.Last.Values).OrderByDescending(r => r.AtUtc).FirstOrDefault();
            lines.Add(last is null ? "Not synced with a phone yet" : $"{last.Phone} synced {Text.Ago(last.AtUtc)}");
        }
        var waiting = Transfers.Waiting().Count;
        if (waiting > 0) lines.Add(waiting == 1 ? "1 file waiting for the phone" : $"{waiting} files waiting for the phone");
        var text = string.Join("\n", lines);
        _tray.Text = text.Length > 127 ? text[..126] + "…" : text;
    }

    /// <summary>A note from the tray icon (Windows shows it as a notification); a click runs <paramref name="click"/>.</summary>
    public void Note(string title, string text, Action? click = null)
    {
        if (Toasts.Plain(title, text, click)) return;
        if (_tray is null) return;
        _balloonClick = click;
        _tray.ShowBalloonTip(5000, title, text, Forms.ToolTipIcon.None);
    }

    // ---------- quick send ----------

    private void Arrived(string phone, List<string> files)
    {
        _window?.Redraw();
        if (!Store.Current.NotifyReceived || files.Count == 0) return;
        var title = files.Count == 1 ? $"{Path.GetFileName(files[0])} from {phone}" : $"{files.Count} files from {phone}";
        Note(title, "Saved in " + Store.Current.ReceivedPath + ". Click to show.", () =>
        {
            if (files.Count == 1) ShowInFolder(files[0]);
            else OpenFolder(Path.GetDirectoryName(files[0])!);
        });
    }

    private void Delivered(string phone, List<string> files)
    {
        _window?.Redraw();
        UpdateTray();
        if (!Store.Current.NotifySent || files.Count == 0) return;
        var title = files.Count == 1 ? $"{Path.GetFileName(files[0])} is on {phone}" : $"{files.Count} files are on {phone}";
        Note(title, "Saved in Download/SyncDeck on the phone. Click to see what was sent.", () => ShowPage("Sent"));
    }

    /// <summary>Picks files in a dialog and queues them for the phone.</summary>
    public void PickAndSend()
    {
        var dialog = new OpenFileDialog { Title = "Send to the phone", Multiselect = true };
        if (dialog.ShowDialog() != true) return;
        QueueForPhone(dialog.FileNames);
    }

    /// <summary>Queues files for the phone and says so.</summary>
    public void QueueForPhone(IEnumerable<string> paths)
    {
        var n = Transfers.Send(paths);
        if (n == 0) return;
        _window?.Redraw();
        var phones = Phone.Phones.All();
        var text = phones.Count == 0
            ? "No phone is paired yet: pair one in Settings › Phone."
            : "It picks them up the next time it's on the home Wi-Fi (at once when SyncDeck is open there or \"Stay connected\" is on).";
        Note(n == 1 ? "1 file waiting for the phone" : $"{n} files waiting for the phone", text, () => ShowPage("Sent"));
    }

    /// <summary>A second SyncDeck.exe (Explorer, one per picked file) leaves its files as a request file for the running one.</summary>
    public static void HandOver(List<string> files)
    {
        try
        {
            Directory.CreateDirectory(Paths.SendRequests);
            var path = Path.Combine(Paths.SendRequests, Guid.NewGuid().ToString("N") + ".txt");
            File.WriteAllLines(path + ".tmp", files);
            File.Move(path + ".tmp", path);
        }
        catch (Exception e) { Log.Write(e, "Send hand-over"); }
    }

    private void WatchForSends()
    {
        try
        {
            Directory.CreateDirectory(Paths.SendRequests);
            _sendWatcher = new FileSystemWatcher(Paths.SendRequests, "*.txt") { EnableRaisingEvents = true };
            _sendWatcher.Created += (_, _) => Dispatcher.BeginInvoke(RestartSendTimer);
            _sendWatcher.Renamed += (_, _) => Dispatcher.BeginInvoke(RestartSendTimer);
            _sendTimerTick = () =>
            {
                _sendSoon.Stop();
                var files = new List<string>();
                foreach (var req in Directory.EnumerateFiles(Paths.SendRequests, "*.txt").ToList())
                {
                    try
                    {
                        files.AddRange(File.ReadAllLines(req).Where(l => l.Length > 0));
                        File.Delete(req);
                    }
                    catch (IOException) { }
                }
                if (files.Count > 0) QueueForPhone(files);
            };
            _sendSoon.Tick += (_, _) => _sendTimerTick();
            RestartSendTimer();   // requests left before this start
        }
        catch (Exception e) { Log.Write(e, "Send watcher"); }
    }

    private Action _sendTimerTick = () => { };

    /// <summary>Explorer starts one SyncDeck per picked file: they're gathered for a moment and queued together.</summary>
    private void RestartSendTimer()
    {
        _sendSoon.Stop();
        _sendSoon.Start();
    }

    // ---------- the clipboard ----------

    private void ListenToClipboard()
    {
        try
        {
            _clipboardWindow = new MessageWindow("SyncDeck clipboard", (msg, _) =>
            {
                if (msg == Native.WmClipboardUpdate) Dispatcher.BeginInvoke(ClipboardChanged, DispatcherPriority.Background);
            });
            Native.AddClipboardFormatListener(_clipboardWindow.Handle);
        }
        catch (Exception e) { Log.Write(e, "Clipboard listener"); }
    }

    private void ClipboardChanged()
    {
        if (!Store.Current.ShareClipboard) return;
        try
        {
            // password managers mark what they copy as private: it stays on this PC
            if (Clipboard.ContainsData("ExcludeClipboardContentFromMonitorProcessing")) return;
            if (Clipboard.GetDataObject() is { } data && data.GetDataPresent("CanUploadToCloudClipboard") &&
                data.GetData("CanUploadToCloudClipboard") is MemoryStream ms && ms.Length >= 4 && BitConverter.ToInt32(ms.ToArray(), 0) == 0) return;
            if (!Clipboard.ContainsText()) return;
            Clip.CopiedOnPc(Clipboard.GetText());
        }
        catch (Exception e) when (e is System.Runtime.InteropServices.COMException or System.Runtime.InteropServices.ExternalException)
        {
            // another program holds the clipboard; its next change will come
        }
    }

    private static void PutOnClipboard(string text)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                Clipboard.SetText(text);
                return;
            }
            catch (System.Runtime.InteropServices.ExternalException) { Thread.Sleep(60); }
        }
        Log.Write("Couldn't put the phone's text on the clipboard (another program holds it).");
    }

    // ---------- the window ----------

    /// <summary>"SyncDeck.exe --quit" leaves a request file: exit when it appears.</summary>
    private void WatchForQuit()
    {
        try
        {
            try { File.Delete(Paths.QuitRequest); } catch { }
            _quitWatcher = new FileSystemWatcher(Paths.Data, "*.request") { EnableRaisingEvents = true };
            void Seen(object _, FileSystemEventArgs e) => Dispatcher.BeginInvoke(() =>
            {
                if (!_exiting && string.Equals(e.FullPath, Paths.QuitRequest, StringComparison.OrdinalIgnoreCase)) Quit();
            });
            _quitWatcher.Created += Seen;
            _quitWatcher.Changed += Seen;
        }
        catch (Exception e) { Log.Write(e, "Quit watcher"); }
    }

    /// <summary>"Call from the phone": the window comes up with the dialling card over it.</summary>
    public void OpenCall()
    {
        ShowWindow();
        _window?.ShowCalls();
    }

    public void ShowWindow()
    {
        if (_window is null || _exiting) return;
        _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    public void ShowPage(string page)
    {
        ShowWindow();
        _window?.Go(page);
    }

    public MainWindow? Window => _window;

    public void Quit()
    {
        _exiting = true;
        _clock.Stop();
        Phone.Server.Stop();
        Phone.Status.Stop();
        if (Toasts.Ready) Toasts.ClearAll();
        Folders.StopWatching();
        if (_clipboardWindow is not null)
        {
            Native.RemoveClipboardFormatListener(_clipboardWindow.Handle);
            _clipboardWindow.Dispose();
        }
        _sendWatcher?.Dispose();
        _quitWatcher?.Dispose();
        if (_tray is not null)
        {
            _tray.Visible = false;
            _tray.Dispose();
        }
        _window?.Close();
        Shutdown();
    }

    /// <summary>Gives a window Windows' dark title bar.</summary>
    public static void DarkTitleBar(Window window) =>
        window.SourceInitialized += (_, _) => Native.DarkTitleBar(new WindowInteropHelper(window).Handle);

    public static void OpenFolder(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception e) { Log.Write(e, "Open folder"); }
    }

    public static void ShowInFolder(string file)
    {
        try
        {
            if (File.Exists(file)) FolderWindow.Show(file);
            else OpenFolder(Path.GetDirectoryName(file)!);
        }
        catch (Exception e) { Log.Write(e, "Show in folder"); }
    }

    public static void OpenFile(string file)
    {
        try { Process.Start(new ProcessStartInfo(file) { UseShellExecute = true }); }
        catch (Exception e) { Log.Write(e, "Open file"); }
    }

    // ---------- start with Windows (HKCU Run, "--tray") ----------

    public static bool StartsWithWindows
    {
        get
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunKey);
                return key?.GetValue("SyncDeck") is string;
            }
            catch { return false; }
        }
        set
        {
            try
            {
                using var key = Registry.CurrentUser.CreateSubKey(RunKey);
                if (value && Environment.ProcessPath is { } exe) key.SetValue("SyncDeck", $"\"{exe}\" --tray");
                else key.DeleteValue("SyncDeck", throwOnMissingValue: false);
            }
            catch (Exception e) { Log.Write(e, "Start with Windows"); }
        }
    }
}

/// <summary>"Send to phone" in Explorer's right-click menu (files and folders; HKCU, no admin needed).</summary>
internal static class Shell
{
    private static readonly string[] Keys = [@"Software\Classes\*\shell\SyncDeck.Send", @"Software\Classes\Directory\shell\SyncDeck.Send"];

    public static void Register(bool on)
    {
        try
        {
            foreach (var path in Keys)
            {
                if (!on || Environment.ProcessPath is not { } exe)
                {
                    Registry.CurrentUser.DeleteSubKeyTree(path, throwOnMissingSubKey: false);
                    continue;
                }
                using var key = Registry.CurrentUser.CreateSubKey(path);
                key.SetValue("", "Send to phone");
                key.SetValue("Icon", $"\"{exe}\",0");
                key.SetValue("MultiSelectModel", "Player");
                using var command = key.CreateSubKey("command");
                command.SetValue("", $"\"{exe}\" --send \"%1\"");
            }
        }
        catch (Exception e) { Log.Write(e, "Explorer menu"); }
    }
}

/// <summary>Shared wording for times and sizes.</summary>
internal static class Text
{
    public static string Ago(DateTime utc)
    {
        var span = DateTime.UtcNow - utc;
        if (span < TimeSpan.FromMinutes(1)) return "just now";
        if (span < TimeSpan.FromHours(1)) return $"{(int)span.TotalMinutes} min ago";
        var local = utc.ToLocalTime();
        if (local.Date == DateTime.Today) return "today " + local.ToString("HH:mm");
        if (local.Date == DateTime.Today.AddDays(-1)) return "yesterday " + local.ToString("HH:mm");
        return local.ToString(local.Year == DateTime.Now.Year ? "d MMM HH:mm" : "d MMM yyyy");
    }

    public static string Size(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        < 1024L * 1024 * 1024 => $"{bytes / 1024.0 / 1024:0.#} MB",
        _ => $"{bytes / 1024.0 / 1024 / 1024:0.##} GB"
    };

    public static string Files(int n) => n == 1 ? "1 file" : $"{n:N0} files";
}
