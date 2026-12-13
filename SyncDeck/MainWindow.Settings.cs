using System.Windows;
using System.Windows.Controls;
using SyncDeck.Services;

namespace SyncDeck;

/// <summary>The Settings page.</summary>
internal sealed partial class MainWindow
{
    private static readonly int[] BinChoices = [7, 14, 30, 60, 90];

    private UIElement SettingsPage()
    {
        var page = new StackPanel { MaxWidth = 760 };
        var s = Store.Current;

        // syncing
        var pause = Ui.Switch("Pause folder syncing", s.Paused, v => Store.Update(x => x.Paused = v));
        page.Children.Add(Ui.Card("Syncing", "While paused, phones don't sync folders (quick send and the clipboard keep working). Also in the tray menu.", pause));

        // clipboard
        var clip = Ui.Switch("Share the clipboard with the phone", s.ShareClipboard, v => Store.Update(x => x.ShareClipboard = v));
        page.Children.Add(Ui.Card("Clipboard",
            "Text you copy here can be pasted on the phone, and text sent from the phone (its \"Send clipboard\" tile, button or Share) lands on this PC's clipboard. " +
            "Only text. What password managers mark as private never leaves this PC. On the phone, text from the PC arrives while the app is open or \"Stay connected\" is on.",
            clip));

        // the phone's notifications
        var notes = Ui.Switch("Show the phone's notifications on this PC", s.ShowPhoneNotifications, v =>
        {
            Store.Update(x => x.ShowPhoneNotifications = v);
            Hub.Wake();   // the phone stops (or starts) sending them right away
        });
        page.Children.Add(Ui.Card("Phone notifications",
            "When it's turned on in the phone app (Settings › Notifications on the PC), the phone's notifications show up here with their buttons; " +
            "you can reply to messages, and closing one here clears it on the phone. Works while the phone is on the home Wi-Fi with \"Stay connected\" on. " +
            "Windows' Do not disturb silences them like any other." + (Toasts.Ready ? "" : " (Windows notifications couldn't be set up on this PC: see the data folder's error.log.)"),
            notes));

        var calls = Ui.Switch("Show calls to the phone on this PC", s.ShowPhoneCalls, v =>
        {
            Store.Update(x => x.ShowPhoneCalls = v);
            Hub.Wake();
        });
        var dial = new Button { Content = "Open Calls", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 14, 0, 0) };
        dial.Click += (_, _) => App.Current.OpenCall();
        var callPanel = new StackPanel();
        callPanel.Children.Add(calls);
        callPanel.Children.Add(dial);
        page.Children.Add(Ui.Card("Phone calls",
            "When \"Calls on the PC\" is on in the phone app, a call ringing on the phone rings here too: answer it (then talk on the phone or its earbuds), " +
            "decline it, or decline with a text message. Calls can also be started from here: the Calls page (Ctrl+2, or the tray menu); the phone makes them.",
            callPanel));

        // received files
        var folderText = Ui.Muted(s.ReceivedPath, 13);
        folderText.Foreground = Ui.R("Text");
        var change = new Button { Content = "Change…" };
        change.Click += (_, _) =>
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Where files from the phone go", InitialDirectory = Store.Current.ReceivedPath };
            if (dialog.ShowDialog(this) == true) Store.Update(x => x.ReceivedFolder = dialog.FolderName);
        };
        var open = new Button { Content = "Open", Margin = new Thickness(8, 0, 0, 0) };
        open.Click += (_, _) => App.OpenFolder(Store.Current.ReceivedPath);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
        buttons.Children.Add(change);
        buttons.Children.Add(open);
        var notify = Ui.Switch("Show a note when files arrive", s.NotifyReceived, v => Store.Update(x => x.NotifyReceived = v));
        notify.Margin = new Thickness(0, 14, 0, 0);
        var notifySent = Ui.Switch("Show a note when the phone has the files you sent", s.NotifySent, v => Store.Update(x => x.NotifySent = v));
        notifySent.Margin = new Thickness(0, 10, 0, 0);
        var menu = Ui.Switch("\"Send to phone\" in Explorer's right-click menu", s.SendToMenu, v =>
        {
            Store.Update(x => x.SendToMenu = v);
            if (!App.IsTestCopy) Shell.Register(v);
        });
        menu.Margin = new Thickness(0, 10, 0, 0);
        var received = new StackPanel();
        received.Children.Add(folderText);
        received.Children.Add(buttons);
        received.Children.Add(notify);
        received.Children.Add(notifySent);
        received.Children.Add(menu);
        page.Children.Add(Ui.Card("Quick send", "Files shared from the phone are saved in this folder:", received));

        // camera backups
        var cameraText = Ui.Muted(s.CameraPath, 13);
        cameraText.Foreground = Ui.R("Text");
        var cameraChange = new Button { Content = "Change…" };
        Ui.AutomationName(cameraChange, "Change the camera backup folder");
        cameraChange.Click += (_, _) =>
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Where phones' camera backups go" };
            if (System.IO.Directory.Exists(Store.Current.CameraPath)) dialog.InitialDirectory = Store.Current.CameraPath;
            if (dialog.ShowDialog(this) == true) Store.Update(x => x.CameraFolder = dialog.FolderName);
        };
        var cameraOpen = new Button { Content = "Open", Margin = new Thickness(8, 0, 0, 0) };
        cameraOpen.Click += (_, _) => App.OpenFolder(Store.Current.CameraPath);
        var cameraButtons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
        cameraButtons.Children.Add(cameraChange);
        cameraButtons.Children.Add(cameraOpen);
        var camera = new StackPanel();
        camera.Children.Add(cameraText);
        camera.Children.Add(cameraButtons);
        page.Children.Add(Ui.Card("Camera backup",
            "When camera backup is turned on in the phone app, its photos and videos go into a folder for that phone in here. Changing this affects phones that turn it on later; " +
            "a running backup's folder can be changed with its pencil on the Folders page.", camera));

        // restore bin
        var days = new ComboBox { Width = 220, HorizontalAlignment = HorizontalAlignment.Left, ItemsSource = BinChoices.Select(d => d + " days").ToList() };
        Ui.AutomationName(days, "Keep removed files");
        days.SelectedIndex = Math.Max(0, Array.IndexOf(BinChoices, s.BinDays));
        if (Array.IndexOf(BinChoices, s.BinDays) < 0) days.SelectedIndex = 2;
        days.SelectionChanged += (_, _) => { if (days.SelectedIndex >= 0) Store.Update(x => x.BinDays = BinChoices[days.SelectedIndex]); };
        page.Children.Add(Ui.Card("Restore bin", "How long files a phone removed or replaced on this PC are kept before they're deleted for good:", days));

        // this PC
        var startup = Ui.Switch("Start SyncDeck with Windows (in the tray)", App.StartsWithWindows, v => { if (!App.IsTestCopy) App.StartsWithWindows = v; });
        var data = new Button { Content = "Open the data folder", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 14, 0, 0) };
        data.Click += (_, _) => App.OpenFolder(Paths.Data);
        var pc = new StackPanel();
        pc.Children.Add(startup);
        pc.Children.Add(data);
        page.Children.Add(Ui.Card("Updates", "New versions of SyncDeck, from its GitHub page.", DeckUpdates.UpdatesPanel.Create(this)));
        page.Children.Add(Ui.Card("This PC",
            "Phones can only sync while SyncDeck runs, so it's best started with Windows. Closing the window keeps it in the tray; Exit is in the tray menu. " +
            "SyncDeck's settings, the list of folders and phones, and the restore bin are in its data folder. Nothing goes over the internet, except the look for new versions (Updates).", pc));

        page.Children.Add(Ui.Card("Keys", "In the window:", Ui.Muted("Ctrl+1 Folders  ·  Ctrl+2 Calls  ·  Ctrl+3 Sent & received  ·  Ctrl+4 Restore bin  ·  Ctrl+5 Phones  ·  Ctrl+6 Settings  ·  Ctrl+N add a folder", 12.5)));
        return Page("Settings", page);
    }
}
