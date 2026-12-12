using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SyncDeck.Services;

namespace SyncDeck;

/// <summary>The pages: Folders, Sent &amp; received, Restore bin, Phones.</summary>
internal sealed partial class MainWindow
{
    // ---------- folders ----------

    private UIElement FoldersPage()
    {
        var page = new StackPanel { MaxWidth = 860 };
        var s = Store.Current;
        var phones = Phone.Phones.All();
        var folders = Folders.All();

        if (s.Paused)
        {
            var resume = Ui.SmallButton("Resume", "Resume syncing");
            resume.Foreground = Ui.R("Text");
            resume.Click += (_, _) => Store.Update(x => x.Paused = false);
            page.Children.Add(Row("", "Folder syncing is paused", "Phones don't sync folders until you resume. Quick send and the clipboard still work.", Ui.R("Warn"), resume));
        }
        if (!Phone.Server.Running)
            page.Children.Add(Row("", "The phone connection couldn't start", $"Another program may be using port {Phone.Protocol.Port}. Restart SyncDeck to try again.", Ui.R("Danger")));
        if (phones.Count == 0)
        {
            var pair = Ui.SmallButton("Pair a phone", "Pair a phone");
            pair.Foreground = Ui.R("Text");
            pair.Click += (_, _) => PairPhone();
            page.Children.Add(Row("", "No phone is paired yet", "Install SyncDeck on the phone (Apps\\Android\\SyncDeck.apk), then pair it here.", null, pair));
        }

        if (folders.Count == 0)
        {
            page.Children.Add(Ui.Card("Sync a folder",
                "Pick a folder on this PC and the phone keeps a copy of it, over your home Wi-Fi only. Each folder goes both ways, or only from the PC to the phone, or only from the phone to the PC. " +
                "On the phone you choose which folder it matches (or let SyncDeck make one). Anything a sync removes or replaces on this PC goes into the restore bin first, for "
                + s.BinDays + " days. The phone's camera backup is turned on in the phone app.",
                AccentButton("", "Add a folder", AddFolder)));
            return Page("Folders", page);
        }

        foreach (var f in folders.OrderBy(f => f.Kind == "camera").ThenBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase))
            page.Children.Add(FolderCard(f, phones));

        page.Children.Add(Ui.Muted("Phones sync when they're on the same Wi-Fi as this PC: every 15 minutes or so, at once when something changes while the app is open or \"Stay connected\" is on, and with Sync now on the phone.", 12.5, new Thickness(2, 10, 0, 0)));
        return Page("Folders", page, AccentButton("", "Add a folder", AddFolder));
    }

    private Border FolderCard(SyncFolder f, List<Phone.Phones.Phone> phones)
    {
        var panel = new StackPanel();
        var head = new DockPanel();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top };
        var open = Ui.IconButton("", "Open " + f.Name, () => App.OpenFolder(f.Path), tip: "Open the folder");
        var edit = Ui.IconButton("", "Change " + f.Name, () => EditFolder(f), tip: "Change");
        var remove = Ui.IconButton("", "Stop syncing " + f.Name, () => RemoveFolder(f), tip: "Stop syncing");
        buttons.Children.Add(open);
        buttons.Children.Add(edit);
        buttons.Children.Add(remove);
        DockPanel.SetDock(buttons, Dock.Right);
        head.Children.Add(buttons);
        var icon = Ui.Glyph(f.Kind == "camera" ? "" : "", 22, Ui.R("AccentHover"));
        icon.Margin = new Thickness(0, 0, 14, 0);
        icon.VerticalAlignment = VerticalAlignment.Top;
        DockPanel.SetDock(icon, Dock.Left);
        head.Children.Add(icon);
        var titles = new StackPanel();
        var nameRow = new WrapPanel();
        nameRow.Children.Add(new TextBlock { Text = f.Name, FontSize = 16, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) });
        nameRow.Children.Add(Chip(Direction.Label(f.Direction) + (f.Direction != Direction.Both && f.MirrorDeletes ? ", removals too" : "")));
        if (f.Kind == "camera") nameRow.Children.Add(Chip("Camera backup"));
        titles.Children.Add(nameRow);
        var path = Ui.Muted(f.Path, 12.5, new Thickness(0, 3, 0, 0));
        path.TextWrapping = TextWrapping.NoWrap;
        path.TextTrimming = TextTrimming.CharacterEllipsis;
        titles.Children.Add(path);
        head.Children.Add(titles);
        panel.Children.Add(head);

        var lines = new StackPanel { Margin = new Thickness(36, 10, 0, 0) };
        if (!Directory.Exists(f.Path))
            lines.Children.Add(new TextBlock { Text = "This folder isn't there (moved, or its drive is unplugged): phones can't sync it.", Foreground = Ui.R("Danger"), FontSize = 12.5, TextWrapping = TextWrapping.Wrap });
        var reports = f.Last.Where(r => phones.Any(p => p.Id == r.Key)).Select(r => r.Value).OrderByDescending(r => r.AtUtc).ToList();
        if (reports.Count == 0)
            lines.Children.Add(Ui.Muted(phones.Count == 0 ? "Waiting for a phone to be paired." : "Not synced yet: open SyncDeck on the phone and pick the phone folder for it.", 12.5));
        foreach (var r in reports)
        {
            var parts = new List<string> { r.Phone, Text.Ago(r.AtUtc), Text.Files(r.Files) };
            if (r.Up > 0) parts.Add($"{r.Up} came here");
            if (r.Down > 0) parts.Add($"{r.Down} went to the phone");
            if (r.Removed > 0) parts.Add($"{r.Removed} removed");
            if (r.Conflicts > 0) parts.Add($"{r.Conflicts} changed on both (both kept)");
            var text = string.Join("  ·  ", parts);
            var line = Ui.Muted(text, 12.5);
            if (r.Error is { Length: > 0 } || r.Errors > 0)
            {
                line.Text = text + "  ·  " + (r.Error ?? (r.Errors == 1 ? "1 file couldn't sync" : $"{r.Errors} files couldn't sync"));
                line.Foreground = Ui.R("Warn");
            }
            lines.Children.Add(line);
        }
        panel.Children.Add(lines);
        var card = Ui.CardBorder(panel, new Thickness(18, 16, 12, 16));
        card.Margin = new Thickness(0, 0, 0, 10);
        return card;
    }

    private static Border Chip(string text) => new()
    {
        Background = Ui.R("Card"),
        CornerRadius = new CornerRadius(10),
        Padding = new Thickness(9, 2, 9, 3),
        Margin = new Thickness(0, 0, 6, 0),
        VerticalAlignment = VerticalAlignment.Center,
        Child = new TextBlock { Text = text, FontSize = 11.5, Foreground = Ui.R("Muted") }
    };

    private void AddFolder()
    {
        if (FolderDialog.Ask(this, null) is not { } answer) return;
        if (Folders.All().FirstOrDefault(x => Overlaps(x.Path, answer.Path)) is { } clash)
        {
            Dialog.Tell(this, "That folder is already synced", $"It is, or holds, or is inside \"{clash.Name}\" ({clash.Path}). One folder can only be synced once.");
            return;
        }
        try
        {
            Folders.Add(answer.Name, answer.Path, answer.Direction, answer.MirrorDeletes);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Dialog.Tell(this, "Couldn't add the folder", e.Message);
        }
        Go("Folders");
    }

    private static bool Overlaps(string a, string b)
    {
        a = Path.GetFullPath(a).TrimEnd('\\') + "\\";
        b = Path.GetFullPath(b).TrimEnd('\\') + "\\";
        return a.StartsWith(b, StringComparison.OrdinalIgnoreCase) || b.StartsWith(a, StringComparison.OrdinalIgnoreCase);
    }

    private void EditFolder(SyncFolder f)
    {
        if (FolderDialog.Ask(this, f) is not { } answer) return;
        if (!string.Equals(Path.GetFullPath(answer.Path), Path.GetFullPath(f.Path), StringComparison.OrdinalIgnoreCase) &&
            Folders.All().FirstOrDefault(x => x.Id != f.Id && Overlaps(x.Path, answer.Path)) is { } clash)
        {
            Dialog.Tell(this, "That folder is already synced", $"It is, or holds, or is inside \"{clash.Name}\" ({clash.Path}).");
            return;
        }
        Folders.Update(f.Id, x =>
        {
            x.Name = answer.Name;
            x.Path = Path.GetFullPath(answer.Path);
            if (x.Kind != "camera") x.Direction = answer.Direction;
            x.MirrorDeletes = answer.MirrorDeletes;
        });
    }

    private void RemoveFolder(SyncFolder f)
    {
        if (!Dialog.Confirm(this, "Stop syncing " + f.Name + "?",
            "The files stay on this PC and on the phone; they just aren't kept in step any more. You can add the folder again later.", "Stop syncing")) return;
        Folders.Remove(f.Id);
    }

    // ---------- sent & received ----------

    private UIElement SentPage()
    {
        var page = new StackPanel { MaxWidth = 860 };
        var waiting = Transfers.Waiting();
        var history = Transfers.All().Where(t => t.Dir == "in" || t.Done).Take(150).ToList();

        page.Children.Add(Ui.Muted("Share files from any app on the phone with SyncDeck and they land in " + Store.Current.ReceivedPath +
            ". To send files to the phone: \"Send files…\" here or in the tray menu, or right-click files in Explorer › Send to phone (in Windows 11 under \"Show more options\"). " +
            "The phone saves them in Download/SyncDeck.", 13, new Thickness(0, 0, 0, 6)));

        if (waiting.Count > 0)
        {
            page.Children.Add(Section($"Waiting for the phone ({waiting.Count})"));
            foreach (var t in waiting)
            {
                var cancel = Ui.SmallButton("Cancel", "Cancel " + t.Name);
                var id = t.Id;
                cancel.Click += (_, _) => Transfers.Cancel(id);
                page.Children.Add(Row("", t.Name, $"{Text.Size(t.Size)}  ·  queued {Text.Ago(t.AtUtc)}", null, cancel));
            }
        }

        page.Children.Add(Section("History"));
        if (history.Count == 0) page.Children.Add(Ui.Muted("Nothing sent or received yet.", 13));
        foreach (var t in history)
        {
            var show = Ui.SmallButton("Show", "Show " + t.Name);
            var path = t.Path;
            show.Click += (_, _) => App.ShowInFolder(path);
            var incoming = t.Dir == "in";
            var detail = incoming
                ? $"From {t.Phone}  ·  {Text.Size(t.Size)}  ·  {Text.Ago(t.AtUtc)}"
                : $"To {t.Phone}  ·  {Text.Size(t.Size)}  ·  {Text.Ago(t.DoneUtc ?? t.AtUtc)}";
            if (incoming)
            {
                var open = Ui.SmallButton("Open", "Open " + t.Name);
                open.Click += (_, _) => App.OpenFile(path);
                page.Children.Add(Row("", t.Name, detail, null, open, show));
            }
            else page.Children.Add(Row("", t.Name, detail, null, show));
        }

        var clear = PlainButton("", "Clear history", () => Transfers.ClearHistory());
        var received = PlainButton("", "Received files", () => App.OpenFolder(Store.Current.ReceivedPath));
        var send = AccentButton("", "Send files…", () => App.Current.PickAndSend());
        return Page("Sent & received", page, clear, received, send);
    }

    // ---------- restore bin ----------

    private UIElement BinPage()
    {
        var page = new StackPanel { MaxWidth = 860 };
        var items = Bin.All();
        var days = Store.Current.BinDays;
        page.Children.Add(Ui.Muted($"Files a phone removed or replaced on this PC wait here for {days} days (Settings changes how long), then they're deleted for good. " +
            "Restore puts a file back where it was; if a file with its name is there now, it comes back next to it as \"name (2)\". " +
            "Files removed on the phone because the PC removed them wait in the phone app's own bin.", 13, new Thickness(0, 0, 0, 6)));
        if (items.Count == 0)
        {
            page.Children.Add(Ui.Muted("The bin is empty.", 13, new Thickness(0, 14, 0, 0)));
            return Page("Restore bin", page);
        }
        page.Children.Add(Section($"{Text.Files(items.Count)}  ·  {Text.Size(items.Sum(i => i.Size))}"));
        foreach (var i in items.Take(400))
        {
            var restore = Ui.SmallButton("Restore", "Restore " + i.Name);
            restore.Foreground = Ui.R("Text");
            var delete = Ui.SmallButton("Delete", "Delete " + i.Name + " for good");
            var id = i.Id;
            restore.Click += (_, _) =>
            {
                if (Bin.Restore(id) is { } where) App.ShowInFolder(where);
                else Dialog.Tell(this, "Couldn't restore the file", "It may be open in another program, or its folder can't be written. Details are in error.log in the data folder.");
            };
            delete.Click += (_, _) => Bin.Delete(id);
            page.Children.Add(Row("", i.Name, $"{i.Folder}  ·  {i.Reason}  ·  {Text.Ago(i.AtUtc)}  ·  {Text.Size(i.Size)}", null, restore, delete));
        }
        if (items.Count > 400) page.Children.Add(Ui.Muted($"…and {items.Count - 400} older ones.", 12.5, new Thickness(2, 6, 0, 0)));
        var empty = new Button { Content = Ui.IconText("", "Empty the bin", null, 13), Padding = new Thickness(12, 8, 12, 8), Style = Ui.S("DangerButton") };
        Ui.AutomationName(empty, "Empty the bin");
        empty.Click += (_, _) =>
        {
            if (Dialog.Confirm(this, "Empty the restore bin?", $"{Text.Files(items.Count)} ({Text.Size(items.Sum(i => i.Size))}) will be deleted for good.", "Empty the bin")) Bin.Empty();
        };
        return Page("Restore bin", page, empty);
    }

    // ---------- phones ----------

    private UIElement PhonesPage()
    {
        var page = new StackPanel { MaxWidth = 760 };
        var panel = new StackPanel();
        var phones = Phone.Phones.All();
        if (!Phone.Server.Running)
            panel.Children.Add(new TextBlock { Text = "The phone connection couldn't start: another program may be using port " + Phone.Protocol.Port + ".", Foreground = Ui.R("Danger"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) });
        foreach (var p in phones)
        {
            var remove = Ui.SmallButton("Remove", "Remove phone " + p.Name);
            var id = p.Id;
            var name = p.Name;
            remove.Click += (_, _) =>
            {
                if (!Dialog.Confirm(this, "Remove this phone?", $"{name} won't be able to sync, send or receive until it's paired again. Files already on it stay there.", "Remove")) return;
                Phone.Phones.Remove(id);
                Phone.Contacts.Forget(id);
            };
            var seen = p.LastSeenUtc is { } s ? "last seen " + Text.Ago(s) : "not seen yet";
            panel.Children.Add(Row("", p.Name, $"Paired {p.PairedUtc.ToLocalTime():d MMM yyyy}  ·  {seen}", null, remove));
        }
        if (phones.Count == 0) panel.Children.Add(Ui.Muted("No phone is paired yet.", 13, new Thickness(0, 0, 0, 8)));
        var pair = new Button { Content = "Pair a phone", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 8, 0, 0), Style = Ui.S("AccentButton") };
        Ui.AutomationName(pair, "Pair a phone");
        pair.Click += (_, _) => PairPhone();
        panel.Children.Add(pair);
        page.Children.Add(Ui.Card("Paired phones",
            "Install SyncDeck on the phone (the APK is in Apps\\Android\\SyncDeck.apk), open it and scan the code shown by Pair a phone. " +
            "The connection is encrypted, works only on your home network, and the phone only talks to this PC. The first time, Windows may ask whether SyncDeck may use the network: allow it on private networks.",
            panel));
        return Page("Phones", page);
    }

    private void PairPhone()
    {
        new PairPhoneWindow(this).ShowDialog();
        Redraw();
    }
}
