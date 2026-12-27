using System.IO;
using System.Text.Json;

namespace SyncDeck.Services;

/// <summary>One file sent with quick send: from the phone to this PC ("in") or waiting for / fetched by the phone ("out").</summary>
internal sealed class Transfer
{
    public string Id { get; set; } = "";
    public string Dir { get; set; } = "out";
    /// <summary>The name the other side saves it as; may hold a folder ("Holiday/a.jpg") when a folder was sent.</summary>
    public string Name { get; set; } = "";
    /// <summary>The file on this PC (sent from, or saved to).</summary>
    public string Path { get; set; } = "";
    public long Size { get; set; }
    public string Phone { get; set; } = "";
    public DateTime AtUtc { get; set; }
    /// <summary>Out: the phone has it.</summary>
    public bool Done { get; set; }
    public DateTime? DoneUtc { get; set; }
}

/// <summary>
/// Quick send, both ways: the files waiting for the phone ("Send to phone" in Explorer or in SyncDeck) and the history of what
/// came and went (transfers.json, the last 300).
/// </summary>
internal static class Transfers
{
    private const int Keep = 300;
    /// <summary>A sent file the phone hasn't fetched in this long is dropped from the waiting list.</summary>
    private static readonly TimeSpan Expire = TimeSpan.FromDays(7);
    private static readonly object Gate = new();
    private static List<Transfer>? _all;

    public static event Action? Changed;

    public static List<Transfer> All()
    {
        lock (Gate) return Load().OrderByDescending(t => t.AtUtc).ToList();
    }

    /// <summary>The files the phone should fetch.</summary>
    public static List<Transfer> Waiting()
    {
        lock (Gate)
            return Load().Where(t => t.Dir == "out" && !t.Done && DateTime.UtcNow - t.AtUtc < Expire && File.Exists(t.Path))
                         .OrderBy(t => t.AtUtc).ToList();
    }

    public static Transfer? Get(string id)
    {
        lock (Gate) return Load().FirstOrDefault(t => t.Id == id);
    }

    /// <summary>Queues files (and every file inside folders) for the phone. Returns how many were queued.</summary>
    public static int Send(IEnumerable<string> paths)
    {
        var added = 0;
        lock (Gate)
        {
            var list = Load();
            foreach (var raw in paths)
            {
                string path;
                try { path = System.IO.Path.GetFullPath(raw.Trim().Trim('"')); }
                catch { continue; }
                if (File.Exists(path)) added += Queue(list, path, System.IO.Path.GetFileName(path));
                else if (Directory.Exists(path))
                {
                    var top = new DirectoryInfo(path);
                    foreach (var e in Tree.List(path))
                        added += Queue(list, System.IO.Path.Combine(path, e.P.Replace('/', '\\')), top.Name + "/" + e.P);
                }
            }
            if (added > 0) Save();
        }
        if (added > 0)
        {
            Hub.Wake();
            Changed?.Invoke();
        }
        return added;
    }

    private static int Queue(List<Transfer> list, string path, string name)
    {
        // the same file sent twice while still waiting goes once
        if (list.Any(t => t.Dir == "out" && !t.Done && string.Equals(t.Path, path, StringComparison.OrdinalIgnoreCase))) return 0;
        list.Add(new Transfer
        {
            Id = Guid.NewGuid().ToString("N")[..12],
            Dir = "out",
            Name = name,
            Path = path,
            Size = new FileInfo(path).Length,
            AtUtc = DateTime.UtcNow
        });
        return 1;
    }

    /// <summary>The phone has the file.</summary>
    public static void Delivered(string id, string phone)
    {
        lock (Gate)
        {
            if (Load().FirstOrDefault(t => t.Id == id) is not { } t || t.Done) return;
            t.Done = true;
            t.DoneUtc = DateTime.UtcNow;
            t.Phone = phone;
            Save();
        }
        Hub.Wake();
        Changed?.Invoke();
    }

    /// <summary>Takes a file off the waiting list without sending it.</summary>
    public static void Cancel(string id)
    {
        lock (Gate)
        {
            if (Load().RemoveAll(t => t.Id == id && !t.Done) == 0) return;
            Save();
        }
        Hub.Wake();
        Changed?.Invoke();
    }

    /// <summary>A file came from the phone and was saved at <paramref name="path"/>.</summary>
    public static void Received(string path, string phone)
    {
        lock (Gate)
        {
            Load().Add(new Transfer
            {
                Id = Guid.NewGuid().ToString("N")[..12],
                Dir = "in",
                Name = System.IO.Path.GetFileName(path),
                Path = path,
                Size = new FileInfo(path).Length,
                Phone = phone,
                AtUtc = DateTime.UtcNow,
                Done = true,
                DoneUtc = DateTime.UtcNow
            });
            Save();
        }
        Changed?.Invoke();
    }

    public static void ClearHistory()
    {
        lock (Gate)
        {
            Load().RemoveAll(t => t.Dir == "in" || t.Done);
            Save();
        }
        Changed?.Invoke();
    }

    internal static void Reset() { lock (Gate) _all = null; }

    private static List<Transfer> Load()
    {
        if (_all is not null) return _all;
        try { _all = File.Exists(Paths.Transfers) ? DeckUpdates.SafeFile.Load(Paths.Transfers, f => JsonSerializer.Deserialize<List<Transfer>>(File.ReadAllText(f))) : null; }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { Log.Write(e, "Transfers"); }
        return _all ??= [];
    }

    private static void Save()
    {
        var list = _all!;
        if (list.Count > Keep)
        {
            // the oldest finished ones go first; waiting ones stay
            foreach (var old in list.Where(t => t.Done).OrderBy(t => t.AtUtc).Take(list.Count - Keep).ToList()) list.Remove(old);
        }
        try { Paths.WriteAtomic(Paths.Transfers, JsonSerializer.Serialize(list, Paths.Json)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Write(e, "Transfers"); }
    }
}

/// <summary>
/// The shared clipboard: the last text copied on the PC (the phone puts it on its clipboard) or sent from the phone (put on
/// the PC's). Only text, kept in memory only.
/// </summary>
internal static class Clip
{
    public const int MaxLength = 200_000;
    private static readonly object Gate = new();
    private static ClipText? _current;
    private static string? _fromPhone;

    public sealed record ClipText(string Id, string Text, string From, DateTime AtUtc);

    public static ClipText? Current
    {
        get { lock (Gate) return _current; }
    }

    /// <summary>Text was copied on the PC. Ignored when it's what the phone just sent (no echo back).</summary>
    public static void CopiedOnPc(string text)
    {
        if (text.Length == 0 || text.Length > MaxLength) return;
        lock (Gate)
        {
            if (text == _fromPhone || text == _current?.Text) return;
            _fromPhone = null;
            _current = new ClipText(Guid.NewGuid().ToString("N")[..12], text, "pc", DateTime.UtcNow);
        }
        Hub.Wake();
    }

    /// <summary>The phone sent text: it becomes the current one (the caller puts it on the PC's clipboard).</summary>
    public static void FromPhone(string text, string phone)
    {
        lock (Gate)
        {
            _fromPhone = text;
            _current = new ClipText(Guid.NewGuid().ToString("N")[..12], text, phone, DateTime.UtcNow);
        }
        Hub.Wake();
    }

    internal static void Reset() { lock (Gate) { _current = null; _fromPhone = null; } }
}
