using System.IO;
using System.Windows;
using System.Windows.Controls;
using SyncDeck.Services;

namespace SyncDeck;

/// <summary>Adding or changing a synced folder: its name, the folder on this PC, which way it syncs.</summary>
internal sealed class FolderDialog : Window
{
    public sealed record Answer(string Name, string Path, string Direction, bool MirrorDeletes);

    private readonly TextBox _name = new();
    private readonly TextBox _path = new() { IsReadOnly = true };
    private readonly RadioButton _both = new() { Content = "Both ways: the PC and the phone stay the same", GroupName = "dir", Margin = new Thickness(0, 0, 0, 6) };
    private readonly RadioButton _toPhone = new() { Content = "PC → phone only: the phone gets a copy (music, documents to take along)", GroupName = "dir", Margin = new Thickness(0, 0, 0, 6) };
    private readonly RadioButton _toPc = new() { Content = "Phone → PC only: a backup of a phone folder", GroupName = "dir", Margin = new Thickness(0, 0, 0, 6) };
    private readonly CheckBox _mirror = new() { Margin = new Thickness(0, 6, 0, 0) };
    private readonly TextBlock _problem = new() { Foreground = Ui.R("Danger"), FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0), Visibility = Visibility.Collapsed };

    private FolderDialog(Window owner, SyncFolder? folder)
    {
        SizeToContent = SizeToContent.WidthAndHeight;
        var panel = new StackPanel { Width = 480 };
        panel.Children.Add(Ui.Heading(folder is null ? "Add a folder" : "Change " + folder.Name));
        panel.Children.Add(Ui.Muted("The phone app shows this folder; there you pick the phone folder it matches.", margin: new Thickness(0, 6, 0, 14)));

        panel.Children.Add(Label("Folder on this PC"));
        var pathRow = new DockPanel();
        var browse = new Button { Content = "Browse…", Margin = new Thickness(8, 0, 0, 0) };
        browse.Click += (_, _) => Browse();
        DockPanel.SetDock(browse, Dock.Right);
        pathRow.Children.Add(browse);
        pathRow.Children.Add(_path);
        Ui.AutomationName(_path, "Folder on this PC");
        panel.Children.Add(pathRow);

        panel.Children.Add(Label("Name (shown on the phone)", 14));
        Ui.AutomationName(_name, "Name");
        panel.Children.Add(_name);

        panel.Children.Add(Label("Which way", 14));
        panel.Children.Add(_both);
        panel.Children.Add(_toPhone);
        panel.Children.Add(_toPc);
        _mirror.Content = "Also remove files the other side removed (into a restore bin)";
        panel.Children.Add(_mirror);
        var mirrorNote = Ui.Muted("Off: the copy only ever gets files added or updated, so removing a photo on the phone keeps it on the PC.", 12, new Thickness(24, 4, 0, 0));
        panel.Children.Add(mirrorNote);
        void Directions()
        {
            var oneWay = _both.IsChecked != true;
            _mirror.IsEnabled = oneWay;
            mirrorNote.Visibility = oneWay ? Visibility.Visible : Visibility.Collapsed;
        }
        _both.Checked += (_, _) => Directions();
        _toPhone.Checked += (_, _) => Directions();
        _toPc.Checked += (_, _) => Directions();
        panel.Children.Add(_problem);

        if (folder is not null)
        {
            _name.Text = folder.Name;
            _path.Text = folder.Path;
            (folder.Direction switch { Direction.ToPhone => _toPhone, Direction.ToPc => _toPc, _ => _both }).IsChecked = true;
            _mirror.IsChecked = folder.MirrorDeletes;
            if (folder.Kind == "camera")
            {
                _both.IsEnabled = _toPhone.IsEnabled = false;
            }
        }
        else _both.IsChecked = true;
        Directions();

        var (buttons, ok, _) = Dialog.Buttons(folder is null ? "Add" : "Save", "Cancel");
        ok.Click += (_, _) =>
        {
            var problem = Check();
            if (problem is null) DialogResult = true;
            else
            {
                _problem.Text = problem;
                _problem.Visibility = Visibility.Visible;
            }
        };
        panel.Children.Add(buttons);
        Dialog.Card(this, owner, folder is null ? "Add a folder" : "Change folder", panel);
        Loaded += (_, _) =>
        {
            if (folder is null) Dispatcher.BeginInvoke(Browse, System.Windows.Threading.DispatcherPriority.Background);
            else _name.Focus();
        };
    }

    private static TextBlock Label(string text, double top = 0) =>
        new() { Text = text, FontSize = 12.5, Foreground = Ui.R("Muted"), Margin = new Thickness(0, top, 0, 6) };

    private void Browse()
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Pick the folder to sync" };
        if (_path.Text.Length > 0 && Directory.Exists(_path.Text)) dialog.InitialDirectory = _path.Text;
        if (dialog.ShowDialog(this) != true) return;
        var oldDefault = _path.Text.Length == 0 ? "" : Path.GetFileName(Path.TrimEndingDirectorySeparator(_path.Text));
        _path.Text = dialog.FolderName;
        if (_name.Text.Length == 0 || _name.Text == oldDefault) _name.Text = Path.GetFileName(Path.TrimEndingDirectorySeparator(dialog.FolderName));
        _name.Focus();
        _name.SelectAll();
    }

    private string? Check()
    {
        var path = _path.Text.Trim();
        if (path.Length == 0) return "Pick a folder on this PC.";
        if (!Directory.Exists(path)) return "That folder isn't there.";
        var full = Path.GetFullPath(path).TrimEnd('\\');
        if (full.Length <= 3) return "A whole drive can't be synced: pick a folder on it.";
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('\\');
        if (string.Equals(full, profile, StringComparison.OrdinalIgnoreCase)) return "Your whole user folder is too much: pick a folder inside it.";
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (full.StartsWith(windows, StringComparison.OrdinalIgnoreCase) || full.StartsWith(Paths.Data, StringComparison.OrdinalIgnoreCase))
            return "That folder belongs to Windows or SyncDeck itself.";
        return null;
    }

    public static Answer? Ask(Window owner, SyncFolder? folder)
    {
        var d = new FolderDialog(owner, folder);
        if (d.ShowDialog() != true) return null;
        var direction = d._toPhone.IsChecked == true ? Direction.ToPhone : d._toPc.IsChecked == true ? Direction.ToPc : Direction.Both;
        return new Answer(d._name.Text.Trim(), d._path.Text.Trim(), direction, direction != Direction.Both && d._mirror.IsChecked == true);
    }
}
