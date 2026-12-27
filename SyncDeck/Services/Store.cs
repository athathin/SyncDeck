using System.IO;
using System.Text.Json;

namespace SyncDeck.Services;

internal static class Paths
{
    private static (string? Env, string Dir)? _data;

    /// <summary>%AppData%\SyncDeck, or SYNCDECK_DATA (tests). Created the first time it's asked for.</summary>
    public static string Data
    {
        get
        {
            var env = Environment.GetEnvironmentVariable("SYNCDECK_DATA");
            if (_data is { } d && d.Env == env) return d.Dir;
            var dir = string.IsNullOrWhiteSpace(env)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SyncDeck")
                : env;
            Directory.CreateDirectory(dir);
            _data = (env, dir);
            return dir;
        }
    }

    /// <summary>Writes a file whole or not at all (a temp file, then moved over it): a crash never leaves half a file.</summary>
    public static void WriteAtomic(string path, string text)
    {
        var temp = path + ".tmp";
        File.WriteAllText(temp, text);
        File.Move(temp, path, overwrite: true);
    }

    public static string Settings => Path.Combine(Data, "settings.json");
    public static string Folders => Path.Combine(Data, "folders.json");
    public static string Transfers => Path.Combine(Data, "transfers.json");
    public static string BinIndex => Path.Combine(Data, "bin.json");

    /// <summary>Where removed and replaced files wait (bin\files\&lt;id&gt;).</summary>
    public static string BinFiles
    {
        get
        {
            var dir = Path.Combine(Data, "bin", "files");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    public static string ErrorLog => Path.Combine(Data, "error.log");
    /// <summary>Left by "SyncDeck.exe --quit"; the running SyncDeck exits when it appears.</summary>
    public static string QuitRequest => Path.Combine(Data, "quit.request");

    /// <summary>Files handed over by "Send to phone" in Explorer while SyncDeck runs (one line per file).</summary>
    public static string SendRequests => Path.Combine(Data, "send");

    public static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    /// <summary>The user's Downloads folder (Windows knows where it is; it can be moved).</summary>
    public static string Downloads
    {
        get
        {
            try
            {
                if (Native.KnownFolder(new Guid("374DE290-123F-4565-9164-39C4925E467B")) is { Length: > 0 } dl) return dl;
            }
            catch { }
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        }
    }
}

internal static class Log
{
    private static readonly object Gate = new();

    public static void Write(Exception error, string where) => Write($"{where}: {error}");

    public static void Write(string text)
    {
        try
        {
            lock (Gate)
            {
                var path = Paths.ErrorLog;
                if (File.Exists(path) && new FileInfo(path).Length > 512 * 1024) File.Delete(path);
                File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {text}{Environment.NewLine}");
            }
        }
        catch { }
    }
}

/// <summary>SyncDeck's settings (settings.json in the data folder).</summary>
internal sealed class Settings
{
    /// <summary>Files sent from the phone ("Share › SyncDeck") are saved here ("" = Downloads\From phone).</summary>
    public string ReceivedFolder { get; set; } = "";
    /// <summary>Text copied on the PC goes to the phone, and text sent from the phone lands on the PC's clipboard.</summary>
    public bool ShareClipboard { get; set; } = true;
    /// <summary>Removed and replaced files are kept this many days in the restore bin.</summary>
    public int BinDays { get; set; } = 30;
    /// <summary>"Send to phone" in Explorer's right-click menu.</summary>
    public bool SendToMenu { get; set; } = true;
    /// <summary>Folder syncing is paused (quick send and the clipboard still work).</summary>
    public bool Paused { get; set; }
    /// <summary>A note in the corner when files arrive from the phone.</summary>
    public bool NotifyReceived { get; set; } = true;
    /// <summary>A note in the corner when a phone has picked up files sent from this PC.</summary>
    public bool NotifySent { get; set; } = true;
    /// <summary>Notifications from phones (where the phone app has it turned on) show up on this PC.</summary>
    public bool ShowPhoneNotifications { get; set; } = true;
    /// <summary>A phone ringing shows here with Answer / Decline (where the phone app has call alerts on).</summary>
    public bool ShowPhoneCalls { get; set; } = true;
    /// <summary>Paired phones may see (and open, save, remove) the pictures in <see cref="PicturesPath"/>.</summary>
    public bool SharePictures { get; set; } = true;
    /// <summary>The folder whose pictures phones see ("" = Windows' Pictures folder).</summary>
    public string PicturesFolder { get; set; } = "";
    /// <summary>The page the window opens on last.</summary>
    public string Page { get; set; } = "Folders";
    /// <summary>Phones' camera backups go in a folder per phone under this one ("" = the default, see <see cref="CameraPath"/>).</summary>
    public string CameraFolder { get; set; } = "";
    /// <summary>Set once Start with Windows was turned on at the first start (so turning it off sticks).</summary>
    public bool StartupChosen { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public string ReceivedPath => string.IsNullOrWhiteSpace(ReceivedFolder) ? Path.Combine(Paths.Downloads, "From phone") : ReceivedFolder;

    [System.Text.Json.Serialization.JsonIgnore]
    public string PicturesPath =>
        !string.IsNullOrWhiteSpace(PicturesFolder) ? PicturesFolder
        : Environment.GetEnvironmentVariable("SYNCDECK_DATA") is { Length: > 0 } test ? Path.Combine(test, "pictures")
        : WindowsPictures;

    private static string WindowsPictures =>
        Native.KnownFolder(new Guid("33E28130-4E1E-4676-835A-98395C3BC3BB")) ?? Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);

    /// <summary>Folders started on a phone are made here (SYNCDECK_DATA tests keep them in the data folder).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string PhoneFoldersPath =>
        Environment.GetEnvironmentVariable("SYNCDECK_DATA") is { Length: > 0 } test
            ? Path.Combine(test, "phone folders")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "SyncDeck");

    /// <summary>
    /// Pictures\Phone camera; but when Windows keeps Pictures inside OneDrive (it would upload the photos), the user's SyncDeck
    /// folder instead: SyncDeck is meant to keep them at home.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string CameraPath
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(CameraFolder)) return CameraFolder;
            if (Environment.GetEnvironmentVariable("SYNCDECK_DATA") is { Length: > 0 } test) return Path.Combine(test, "Phone camera");
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var pictures = WindowsPictures;
            var cloud = new[] { "OneDrive", "Dropbox", "Google Drive" }.Any(c => pictures.Contains("\\" + c, StringComparison.OrdinalIgnoreCase));
            return cloud || pictures.Length == 0 ? Path.Combine(profile, "SyncDeck", "Phone camera") : Path.Combine(pictures, "Phone camera");
        }
    }
}

internal static class Store
{
    private static readonly object Gate = new();
    private static Settings? _current;

    /// <summary>The settings changed (any thread).</summary>
    public static event Action? Changed;

    /// <summary>A copy of the settings as they are now.</summary>
    public static Settings Current
    {
        get
        {
            lock (Gate)
            {
                _current ??= Load();
                return Copy(_current);
            }
        }
    }

    public static void Update(Action<Settings> change)
    {
        lock (Gate)
        {
            var s = Copy(_current ??= Load());
            change(s);
            _current = s;
            try { Paths.WriteAtomic(Paths.Settings, JsonSerializer.Serialize(s, Paths.Json)); }
            catch (Exception e) { Log.Write(e, "Settings"); }
        }
        Changed?.Invoke();
    }

    /// <summary>Forgets the settings read (tests switch the data folder).</summary>
    internal static void Reset() { lock (Gate) _current = null; }

    private static Settings Load()
    {
        try
        {
            if (File.Exists(Paths.Settings))
                return DeckUpdates.SafeFile.Load(Paths.Settings, f => JsonSerializer.Deserialize<Settings>(File.ReadAllText(f))) ?? new Settings();
        }
        catch (Exception e) { Log.Write(e, "Settings"); }
        return new Settings();
    }

    private static Settings Copy(Settings s) => JsonSerializer.Deserialize<Settings>(JsonSerializer.Serialize(s))!;
}
