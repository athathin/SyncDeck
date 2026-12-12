using System.IO;
using System.Text.Json;

namespace SyncDeck.Services;

/// <summary>A file the phone removed or replaced, kept for a while so it can be put back.</summary>
internal sealed class BinItem
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>Where it was ("C:\Users\…\Photos\a.jpg"), and where Restore puts it.</summary>
    public string Original { get; set; } = "";
    public string Folder { get; set; } = "";
    /// <summary>"Removed on Pixel 8" / "Replaced by a newer copy from Pixel 8".</summary>
    public string Reason { get; set; } = "";
    public DateTime AtUtc { get; set; }
    public long Size { get; set; }
}

/// <summary>
/// The restore bin: nothing the phone removes or overwrites on this PC is gone at once. It's moved into the data folder
/// (bin\files\&lt;id&gt;) and listed in bin.json; after <see cref="Settings.BinDays"/> days it is deleted for good.
/// </summary>
internal static class Bin
{
    private static readonly object Gate = new();
    private static List<BinItem>? _items;

    public static event Action? Changed;

    public static List<BinItem> All()
    {
        lock (Gate) return Load().OrderByDescending(i => i.AtUtc).ToList();
    }

    public static long TotalSize()
    {
        lock (Gate) return Load().Sum(i => i.Size);
    }

    /// <summary>Moves a file into the bin. False when it couldn't be moved (it's then left where it is).</summary>
    public static bool Put(string fullPath, string folderName, string reason)
    {
        var info = new FileInfo(fullPath);
        if (!info.Exists) return true;
        var item = new BinItem
        {
            Id = DateTime.UtcNow.ToString("yyyyMMddHHmmss") + "-" + Guid.NewGuid().ToString("N")[..8],
            Name = info.Name,
            Original = info.FullName,
            Folder = folderName,
            Reason = reason,
            AtUtc = DateTime.UtcNow,
            Size = info.Length
        };
        try
        {
            File.Move(fullPath, Path.Combine(Paths.BinFiles, item.Id));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Write(e, "Bin " + fullPath);
            return false;
        }
        lock (Gate)
        {
            Load().Add(item);
            Save();
        }
        Changed?.Invoke();
        return true;
    }

    /// <summary>Puts a file back where it was (next to a newer copy, as "name (2).ext", if one is there now). Returns where.</summary>
    public static string? Restore(string id)
    {
        BinItem? item;
        lock (Gate) item = Load().FirstOrDefault(i => i.Id == id);
        if (item is null) return null;
        var target = Tree.FreeName(item.Original);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var stored = Path.Combine(Paths.BinFiles, item.Id);
            if (!File.Exists(stored))
            {
                Forget(id);
                return null;
            }
            File.Move(stored, target);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Write(e, "Restore " + item.Original);
            return null;
        }
        Forget(id);
        return target;
    }

    public static void Delete(string id)
    {
        try { File.Delete(Path.Combine(Paths.BinFiles, id)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Write(e, "Bin delete"); return; }
        Forget(id);
    }

    public static void Empty()
    {
        foreach (var item in All()) Delete(item.Id);
        // anything left over from an older index
        try
        {
            foreach (var f in Directory.EnumerateFiles(Paths.BinFiles))
                try { File.Delete(f); } catch { }
        }
        catch { }
    }

    /// <summary>Deletes what has been in the bin longer than the chosen number of days.</summary>
    public static void Purge(int days)
    {
        var cutoff = DateTime.UtcNow.AddDays(-Math.Max(1, days));
        foreach (var item in All().Where(i => i.AtUtc < cutoff)) Delete(item.Id);
    }

    private static void Forget(string id)
    {
        lock (Gate)
        {
            if (Load().RemoveAll(i => i.Id == id) > 0) Save();
        }
        Changed?.Invoke();
    }

    internal static void Reset() { lock (Gate) _items = null; }

    private static List<BinItem> Load()
    {
        if (_items is not null) return _items;
        try { _items = File.Exists(Paths.BinIndex) ? JsonSerializer.Deserialize<List<BinItem>>(File.ReadAllText(Paths.BinIndex)) : null; }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { Log.Write(e, "Bin index"); }
        return _items ??= [];
    }

    private static void Save()
    {
        try { Paths.WriteAtomic(Paths.BinIndex, JsonSerializer.Serialize(_items, Paths.Json)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Write(e, "Bin index"); }
    }
}
