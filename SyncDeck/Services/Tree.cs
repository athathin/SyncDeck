using System.IO;

namespace SyncDeck.Services;

/// <summary>One file of a synced folder as the phone sees it: path inside the folder ("a/b.jpg"), size, last change (Unix ms, UTC).</summary>
internal sealed record Entry(string P, long S, long M);

/// <summary>
/// Reading a synced folder and turning the phone's paths into this PC's paths, safely: a path from the phone can never leave the
/// folder, and names Windows can't hold are refused. The phone app skips the same files (Sync.kt: skip).
/// </summary>
internal static class Tree
{
    /// <summary>Temporary files SyncDeck writes while a file arrives (never listed, never synced).</summary>
    public const string PartPrefix = ".syncdeck-";

    private static readonly HashSet<string> SkippedFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "desktop.ini", "thumbs.db", "ehthumbs.db", ".ds_store", ".nomedia.syncdeck"
    };

    private static readonly HashSet<string> SkippedFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "$recycle.bin", "system volume information", ".thumbnails", ".trash", ".trashes", ".syncdeck"
    };

    private static readonly string[] SkippedEndings = [".tmp", ".crdownload", ".partial", ".!ut"];
    private static readonly string[] SkippedStarts = [PartPrefix, "~$", ".~lock.", ".trashed-", ".pending-"];

    /// <summary>Files that are someone's temporary or system bookkeeping, not the user's: never synced.</summary>
    public static bool SkipFile(string name) =>
        SkippedFiles.Contains(name) ||
        SkippedStarts.Any(s => name.StartsWith(s, StringComparison.OrdinalIgnoreCase)) ||
        SkippedEndings.Any(e => name.EndsWith(e, StringComparison.OrdinalIgnoreCase));

    public static bool SkipFolder(string name) => SkippedFolders.Contains(name) || name.StartsWith(PartPrefix, StringComparison.OrdinalIgnoreCase);

    public static long Ms(DateTime utc) => new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();

    public static DateTime FromMs(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime;

    /// <summary>
    /// Every file under <paramref name="root"/> (not following links, skipping system and temporary files). Folders that couldn't
    /// be read go in <paramref name="unread"/> ("" for the root itself): their files are unknown, not gone.
    /// </summary>
    public static List<Entry> List(string root, List<string>? unread = null)
    {
        var found = new List<Entry>();
        var top = new DirectoryInfo(root);
        if (!top.Exists)
        {
            unread?.Add("");
            return found;
        }
        var pending = new Stack<(DirectoryInfo Dir, string Rel)>();
        pending.Push((top, ""));
        var options = new EnumerationOptions { IgnoreInaccessible = false, AttributesToSkip = FileAttributes.System | FileAttributes.ReparsePoint, RecurseSubdirectories = false };
        while (pending.Count > 0)
        {
            var (dir, rel) = pending.Pop();
            IEnumerable<FileSystemInfo> items;
            try { items = dir.EnumerateFileSystemInfos("*", options).ToList(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                unread?.Add(rel);
                continue;
            }
            foreach (var item in items)
            {
                var path = rel.Length == 0 ? item.Name : rel + "/" + item.Name;
                if (item is DirectoryInfo sub)
                {
                    if (!SkipFolder(sub.Name)) pending.Push((sub, path));
                }
                else if (item is FileInfo file && !SkipFile(file.Name))
                {
                    found.Add(new Entry(path, file.Length, Ms(file.LastWriteTimeUtc)));
                }
            }
        }
        return found;
    }

    /// <summary>The file's state as the phone compares it ("size:ms"), or "none" when there is no such file.</summary>
    public static string State(string fullPath)
    {
        var info = new FileInfo(fullPath);
        return info.Exists ? $"{info.Length}:{Ms(info.LastWriteTimeUtc)}" : "none";
    }

    private static readonly char[] Invalid = Path.GetInvalidFileNameChars();
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    /// <summary>Whether Windows can hold this name (one part of a path).</summary>
    public static bool ValidName(string name) =>
        name.Length is > 0 and <= 255 &&
        name is not "." and not ".." &&
        name.IndexOfAny(Invalid) < 0 &&
        !name.EndsWith(' ') && !name.EndsWith('.') &&
        !Reserved.Contains(Path.GetFileNameWithoutExtension(name).TrimEnd());

    /// <summary>
    /// The full path of "a/b.jpg" inside <paramref name="root"/>, or null when the path isn't valid on Windows, is a skipped
    /// name, or would point outside the folder.
    /// </summary>
    public static string? Resolve(string root, string? rel)
    {
        if (string.IsNullOrEmpty(rel) || rel.Length > 4000) return null;
        var parts = rel.Split('/');
        if (parts.Any(p => !ValidName(p))) return null;
        if (SkipFile(parts[^1]) || parts[..^1].Any(SkipFolder)) return null;
        var full = Path.GetFullPath(Path.Combine([root, .. parts]));
        var top = Path.GetFullPath(root).TrimEnd('\\') + "\\";
        return full.StartsWith(top, StringComparison.OrdinalIgnoreCase) ? full : null;
    }

    /// <summary>"photo.jpg" → "photo (2).jpg" (then 3, 4…) until the name is free in its folder.</summary>
    public static string FreeName(string fullPath)
    {
        if (!File.Exists(fullPath) && !Directory.Exists(fullPath)) return fullPath;
        var dir = Path.GetDirectoryName(fullPath)!;
        var stem = Path.GetFileNameWithoutExtension(fullPath);
        var ext = Path.GetExtension(fullPath);
        for (var n = 2; ; n++)
        {
            var candidate = Path.Combine(dir, $"{stem} ({n}){ext}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;
        }
    }

    /// <summary>Removes the folders left empty above a removed file, up to (not including) the synced folder.</summary>
    public static void PruneEmpty(string root, string? dir)
    {
        var top = Path.GetFullPath(root).TrimEnd('\\');
        while (dir is not null && dir.Length > top.Length && dir.StartsWith(top, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                if (Directory.EnumerateFileSystemEntries(dir).Any()) return;
                Directory.Delete(dir);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }
            dir = Path.GetDirectoryName(dir);
        }
    }
}
