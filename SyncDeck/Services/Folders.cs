using System.IO;
using System.Text.Json;

namespace SyncDeck.Services;

/// <summary>Which way a folder syncs.</summary>
internal static class Direction
{
    /// <summary>Both ways: the two sides stay the same.</summary>
    public const string Both = "both";
    /// <summary>The PC's files go to the phone; nothing comes back.</summary>
    public const string ToPhone = "toPhone";
    /// <summary>The phone's files come to the PC; nothing goes back.</summary>
    public const string ToPc = "toPc";

    public static string Clean(string? d) => d is ToPhone or ToPc ? d : Both;

    public static string Label(string d) => d switch
    {
        ToPhone => "PC → phone",
        ToPc => "Phone → PC",
        _ => "Both ways"
    };
}

/// <summary>How the last sync of a folder with one phone went (told by the phone).</summary>
internal sealed class SyncReport
{
    public string Phone { get; set; } = "";
    public DateTime AtUtc { get; set; }
    public int Files { get; set; }
    public int Up { get; set; }
    public int Down { get; set; }
    public int Removed { get; set; }
    public int Conflicts { get; set; }
    public int Errors { get; set; }
    public string? Error { get; set; }
}

/// <summary>A folder on this PC kept in step with a folder on the phone.</summary>
internal sealed class SyncFolder
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public string Direction { get; set; } = Services.Direction.Both;
    /// <summary>One-way folders: files removed on the sending side are removed on the other side too (into its bin).</summary>
    public bool MirrorDeletes { get; set; }
    /// <summary>"" (a folder you chose) or "camera" (a phone's camera backup).</summary>
    public string Kind { get; set; } = "";
    /// <summary>The phone a camera backup belongs to (its id), so other phones don't offer it.</summary>
    public string? Owner { get; set; }
    public DateTime CreatedUtc { get; set; }
    /// <summary>The last sync with each phone, by phone id.</summary>
    public Dictionary<string, SyncReport> Last { get; set; } = [];

    /// <summary>The phone may send files here.</summary>
    public bool PhoneMayWrite => Direction != Services.Direction.ToPhone;

    /// <summary>The phone may remove files here.</summary>
    public bool PhoneMayRemove => Direction == Services.Direction.Both || (Direction == Services.Direction.ToPc && MirrorDeletes);
}

/// <summary>
/// The synced folders (folders.json), and a revision per folder that moves whenever a file in it changes (a watcher), so a
/// phone waiting for news learns at once that there's something to sync. Used from the server's threads and the window: locked.
/// </summary>
internal static class Folders
{
    private static readonly object Gate = new();
    private static List<SyncFolder>? _all;
    private static readonly Dictionary<string, long> Revisions = [];
    private static readonly Dictionary<string, FileSystemWatcher> Watchers = [];
    private static readonly Dictionary<string, Timer> Settling = [];
    private static long _counter = DateTime.UtcNow.Ticks;

    /// <summary>A folder was added, changed, removed or synced (any thread): the window redraws.</summary>
    public static event Action? Changed;

    public static List<SyncFolder> All()
    {
        lock (Gate) return Load().Select(Copy).ToList();
    }

    public static SyncFolder? Get(string id)
    {
        lock (Gate) return Load().FirstOrDefault(f => f.Id == id) is { } f ? Copy(f) : null;
    }

    /// <summary>The revision of a folder's files (moves when anything in it changes).</summary>
    public static long Revision(string id)
    {
        lock (Gate) return Revisions.GetValueOrDefault(id);
    }

    public static SyncFolder Add(string name, string path, string direction, bool mirrorDeletes, string kind = "", string? owner = null)
    {
        var folder = new SyncFolder
        {
            Id = Guid.NewGuid().ToString("N")[..10],
            Name = CleanName(name, path),
            Path = System.IO.Path.GetFullPath(path),
            Direction = Services.Direction.Clean(direction),
            MirrorDeletes = mirrorDeletes,
            Kind = kind,
            Owner = owner,
            CreatedUtc = DateTime.UtcNow
        };
        Directory.CreateDirectory(folder.Path);
        lock (Gate)
        {
            Load().Add(folder);
            Save();
            Revisions[folder.Id] = ++_counter;
            Watch(folder);
        }
        Notify();
        return Copy(folder);
    }

    public static void Update(string id, Action<SyncFolder> change)
    {
        lock (Gate)
        {
            if (Load().FirstOrDefault(f => f.Id == id) is not { } f) return;
            var oldPath = f.Path;
            change(f);
            f.Direction = Services.Direction.Clean(f.Direction);
            f.Name = CleanName(f.Name, f.Path);
            Save();
            Revisions[id] = ++_counter;
            if (!string.Equals(oldPath, f.Path, StringComparison.OrdinalIgnoreCase)) Watch(f);
        }
        Notify();
    }

    /// <summary>Stops syncing a folder. Its files stay where they are.</summary>
    public static void Remove(string id)
    {
        lock (Gate)
        {
            if (Load().RemoveAll(f => f.Id == id) == 0) return;
            Save();
            Unwatch(id);
            Revisions.Remove(id);
        }
        Notify();
    }

    /// <summary>The phone tells how a sync went.</summary>
    public static void Report(string id, string phoneId, SyncReport report)
    {
        lock (Gate)
        {
            if (Load().FirstOrDefault(f => f.Id == id) is not { } f) return;
            f.Last[phoneId] = report;
            Save();
        }
        Changed?.Invoke();
    }

    /// <summary>A removed phone's reports go with it.</summary>
    public static void ForgetPhone(string phoneId)
    {
        lock (Gate)
        {
            var any = false;
            foreach (var f in Load()) any |= f.Last.Remove(phoneId);
            if (any) Save();
        }
        Changed?.Invoke();
    }

    /// <summary>Starts watching every folder (at start).</summary>
    public static void StartWatching()
    {
        lock (Gate)
            foreach (var f in Load())
            {
                Revisions.TryAdd(f.Id, ++_counter);
                Watch(f);
            }
    }

    public static void StopWatching()
    {
        lock (Gate)
            foreach (var id in Watchers.Keys.ToList()) Unwatch(id);
    }

    /// <summary>Marks a folder changed now (a file written for the phone; the watcher would say so a little later).</summary>
    public static void Touch(string id)
    {
        lock (Gate)
        {
            if (!Revisions.ContainsKey(id)) return;
            Revisions[id] = ++_counter;
        }
        Hub.Wake();
    }

    /// <summary>Told by each listing whether the folder is there: one that came back (a drive plugged in) is watched again.</summary>
    public static void Found(string id, bool there)
    {
        lock (Gate)
        {
            if (!there) Unwatch(id);
            else if (!Watchers.ContainsKey(id) && Load().FirstOrDefault(f => f.Id == id) is { } f) Watch(f);
        }
    }

    private static void Watch(SyncFolder f)
    {
        Unwatch(f.Id);
        try
        {
            // A folder that was moved or renamed is not made again: an empty one in its place would look like every file in it
            // was removed, and the phone would remove them too. (Phone → PC never removes anything on the phone.)
            if (f.Direction == Services.Direction.ToPc) Directory.CreateDirectory(f.Path);
            else if (!Directory.Exists(f.Path)) return;
            var w = new FileSystemWatcher(f.Path)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                InternalBufferSize = 64 * 1024
            };
            var id = f.Id;
            void Seen(object? _, FileSystemEventArgs e)
            {
                if (System.IO.Path.GetFileName(e.FullPath).StartsWith(Tree.PartPrefix, StringComparison.OrdinalIgnoreCase)) return;
                Settle(id);
            }
            w.Created += Seen;
            w.Changed += Seen;
            w.Deleted += Seen;
            w.Renamed += (s, e) => Seen(s, e);
            w.Error += (_, _) => Settle(id);
            w.EnableRaisingEvents = true;
            Watchers[f.Id] = w;
        }
        catch (Exception e) { Log.Write(e, "Watch " + f.Path); }
    }

    private static void Unwatch(string id)
    {
        if (Watchers.Remove(id, out var w)) w.Dispose();
        if (Settling.Remove(id, out var t)) t.Dispose();
    }

    /// <summary>Many events come for one copy: the revision moves once things are quiet for two seconds.</summary>
    private static void Settle(string id)
    {
        lock (Gate)
        {
            if (!Settling.TryGetValue(id, out var timer))
            {
                timer = new Timer(_ =>
                {
                    lock (Gate)
                    {
                        if (!Revisions.ContainsKey(id)) return;
                        Revisions[id] = ++_counter;
                    }
                    Hub.Wake();
                    Changed?.Invoke();
                });
                Settling[id] = timer;
            }
            timer.Change(2000, Timeout.Infinite);
        }
    }

    private static string CleanName(string name, string path)
    {
        var clean = new string((name ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (clean.Length == 0) clean = System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(path));
        if (clean.Length == 0) clean = "Folder";
        return clean.Length > 60 ? clean[..60].TrimEnd() : clean;
    }

    private static void Notify()
    {
        Hub.Wake();
        Changed?.Invoke();
    }

    /// <summary>Forgets what was read (tests switch the data folder).</summary>
    internal static void Reset()
    {
        lock (Gate)
        {
            foreach (var id in Watchers.Keys.ToList()) Unwatch(id);
            _all = null;
            Revisions.Clear();
        }
    }

    private static List<SyncFolder> Load()
    {
        if (_all is not null) return _all;
        try
        {
            _all = File.Exists(Paths.Folders) ? JsonSerializer.Deserialize<List<SyncFolder>>(File.ReadAllText(Paths.Folders)) : null;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            Log.Write(e, "Folders");
            try { File.Copy(Paths.Folders, Paths.Folders + ".broken-" + DateTime.Now.ToString("yyyyMMdd-HHmmss")); } catch { }
            _all = null;
        }
        return _all ??= [];
    }

    private static void Save()
    {
        try { Paths.WriteAtomic(Paths.Folders, JsonSerializer.Serialize(_all, Paths.Json)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Write(e, "Folders"); }
    }

    private static SyncFolder Copy(SyncFolder f) => JsonSerializer.Deserialize<SyncFolder>(JsonSerializer.Serialize(f))!;
}

/// <summary>Wakes the phones' long polls when anything they show moved (folders, the clipboard, files to fetch).</summary>
internal static class Hub
{
    private static TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public static Task Next => Volatile.Read(ref _changed).Task;

    public static void Wake() =>
        Interlocked.Exchange(ref _changed, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
}
