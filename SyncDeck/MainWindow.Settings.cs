using System.Windows;
using System.Windows.Controls;
using SyncDeck.Services;
using K = DeckUpdates.SettingsKit;

namespace SyncDeck;

/// <summary>Settings sections: General (start, syncing, restore bin), Phone (clipboard, notifications, calls) and Files (quick send, camera backup).</summary>
internal sealed partial class MainWindow
{
    private static readonly int[] BinChoices = [7, 14, 30, 60, 90];

    /// <summary>The settings window (the same in every Deck app).</summary>
    public void ShowSettings() => K.Show(this, null,
        new DeckUpdates.SettingsSection("General", "", GeneralSettings),
        new DeckUpdates.SettingsSection("Phone", "", PhoneSettings),
        new DeckUpdates.SettingsSection("Files", "", FileSettings));

    private UIElement GeneralSettings()
    {
        var s = Store.Current;
        var days = new ComboBox { Width = 220, HorizontalAlignment = HorizontalAlignment.Left, ItemsSource = BinChoices.Select(d => d + " days").ToList() };
        Ui.AutomationName(days, "Keep removed files");
        days.SelectedIndex = Array.IndexOf(BinChoices, s.BinDays) is var i and >= 0 ? i : 2;
        days.SelectionChanged += (_, _) => { if (days.SelectedIndex >= 0) Store.Update(x => x.BinDays = BinChoices[days.SelectedIndex]); };
        return K.Stack(
            K.Heading("Starting SyncDeck", first: true),
            K.Switch("Start SyncDeck with Windows (in the tray)", "Phones can only sync while SyncDeck runs, so it's best started with Windows. Closing the window keeps it in the tray; Exit is in the tray menu.",
                App.StartsWithWindows, v => { if (!App.IsTestCopy) App.StartsWithWindows = v; }),
            K.Heading("Syncing"),
            K.Switch("Pause folder syncing", "While paused, phones don't sync folders (quick send and the clipboard keep working). Also in the tray menu.", s.Paused, v => Store.Update(x => x.Paused = v)),
            K.Card("Restore bin", "How long files a phone removed or replaced on this PC are kept before they're deleted for good.", days),
            K.Heading("This PC"),
            K.Card("Data folder", "SyncDeck's settings, the list of folders and phones, and the restore bin. Nothing goes over the internet, except the look for new versions.", null,
                K.CardButton("Open", () => App.OpenFolder(Paths.Data))),
            K.Card("Keys in the window", "Ctrl+1 Folders  ·  Ctrl+2 Calls  ·  Ctrl+3 Photos  ·  Ctrl+4 Sent & received  ·  Ctrl+5 Restore bin  ·  Ctrl+6 Phones  ·  Ctrl+7 Settings  ·  Ctrl+N add a folder"));
    }

    private UIElement PhoneSettings()
    {
        var s = Store.Current;
        return K.Stack(
            K.Heading("Clipboard", first: true),
            K.Switch("Share the clipboard with the phone",
                "Text you copy here can be pasted on the phone, and text sent from the phone (its \"Send clipboard\" tile, button or Share) lands on this PC's clipboard. " +
                "Only text. What password managers mark as private never leaves this PC. On the phone, text from the PC arrives while the app is open or \"Stay connected\" is on.",
                s.ShareClipboard, v => Store.Update(x => x.ShareClipboard = v)),
            K.Heading("Notifications and calls"),
            K.Switch("Show the phone's notifications on this PC",
                "When it's turned on in the phone app (Settings › Notifications on the PC), the phone's notifications show up here with their buttons; " +
                "you can reply to messages, and closing one here clears it on the phone. Works while the phone is on the home Wi-Fi with \"Stay connected\" on. " +
                "Windows' Do not disturb silences them like any other." + (Toasts.Ready ? "" : " (Windows notifications couldn't be set up on this PC: see the data folder's error.log.)"),
                s.ShowPhoneNotifications, v =>
                {
                    Store.Update(x => x.ShowPhoneNotifications = v);
                    Hub.Wake();   // the phone stops (or starts) sending them right away
                }),
            K.Switch("Show calls to the phone on this PC",
                "When \"Calls on the PC\" is on in the phone app, a call ringing on the phone rings here too: answer it (then talk on the phone or its earbuds), " +
                "decline it, or decline with a text message.",
                s.ShowPhoneCalls, v =>
                {
                    Store.Update(x => x.ShowPhoneCalls = v);
                    Hub.Wake();
                }),
            K.Card("Calls from the PC", "The Calls page (Ctrl+2, or the tray menu) starts calls; the phone makes them.", null, K.CardButton("Open Calls", App.Current.OpenCall)),
            K.Heading("Photos"),
            K.Switch("Show this PC's pictures on the phone",
                "The phone app's Photos page shows the photos and videos in the folder below, and can save, share or delete them (deleted ones go into the restore bin here). " +
                "Pictures kept only in OneDrive, not on this PC, are left out.",
                s.SharePictures, v => Store.Update(x => x.SharePictures = v)),
            FolderCard("Pictures the phone sees", "This folder and the folders in it.", s.PicturesPath, "Change the pictures folder", () =>
            {
                var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Pictures the phone sees", InitialDirectory = Store.Current.PicturesPath };
                if (dialog.ShowDialog(K.Open ?? this) == true) Store.Update(x => x.PicturesFolder = dialog.FolderName);
            }));
    }

    private UIElement FileSettings()
    {
        var s = Store.Current;
        return K.Stack(
            K.Heading("Quick send", first: true),
            FolderCard("Files from the phone", "Files shared from the phone are saved in this folder.", s.ReceivedPath, "Change the received files folder", () =>
            {
                var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Where files from the phone go", InitialDirectory = Store.Current.ReceivedPath };
                if (dialog.ShowDialog(K.Open ?? this) == true) Store.Update(x => x.ReceivedFolder = dialog.FolderName);
            }),
            K.Switch("Show a note when files arrive", null, s.NotifyReceived, v => Store.Update(x => x.NotifyReceived = v)),
            K.Switch("Show a note when the phone has the files you sent", null, s.NotifySent, v => Store.Update(x => x.NotifySent = v)),
            K.Switch("\"Send to phone\" in Explorer's right-click menu", null, s.SendToMenu, v =>
            {
                Store.Update(x => x.SendToMenu = v);
                if (!App.IsTestCopy) Shell.Register(v);
            }),
            K.Heading("Camera backup"),
            FolderCard("Camera backups",
                "When camera backup is turned on in the phone app, its photos and videos go into a folder for that phone in here. Changing this affects phones that turn it on later; " +
                "a running backup's folder can be changed with its pencil on the Folders page.",
                s.CameraPath, "Change the camera backup folder", () =>
                {
                    var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Where phones' camera backups go" };
                    if (System.IO.Directory.Exists(Store.Current.CameraPath)) dialog.InitialDirectory = Store.Current.CameraPath;
                    if (dialog.ShowDialog(K.Open ?? this) == true) Store.Update(x => x.CameraFolder = dialog.FolderName);
                }));
    }

    /// <summary>A card with a folder's path and Change… / Open.</summary>
    private static UIElement FolderCard(string title, string note, string path, string changeName, Action change)
    {
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
        var changeButton = K.CardButton("Change…", () => { change(); K.Refresh(); });
        Ui.AutomationName(changeButton, changeName);
        buttons.Children.Add(changeButton);
        var open = K.CardButton("Open", () => App.OpenFolder(path));
        open.Margin = new Thickness(8, 0, 0, 0);
        buttons.Children.Add(open);
        return K.Card(title, note, K.Stack(new TextBlock { Text = path, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis }, buttons));
    }
}
