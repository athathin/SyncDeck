using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Security.Cryptography;
using System.Text;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.FileProperties;
using Windows.Storage.Streams;

namespace SyncDeck.Services;

/// <summary>Which files count as photos and videos.</summary>
internal static class Media
{
    private static readonly HashSet<string> Images = new(StringComparer.OrdinalIgnoreCase)
        { ".jpg", ".jpeg", ".png", ".gif", ".webp", ".bmp", ".heic", ".heif", ".avif", ".dng", ".tif", ".tiff" };
    private static readonly HashSet<string> Videos = new(StringComparer.OrdinalIgnoreCase)
        { ".mp4", ".mov", ".mkv", ".webm", ".3gp", ".avi", ".m4v", ".wmv" };

    public static bool IsImage(string name) => Images.Contains(Path.GetExtension(name));
    public static bool IsVideo(string name) => Videos.Contains(Path.GetExtension(name));
    public static bool Is(string name) => IsImage(name) || IsVideo(name);
}

/// <summary>
/// This PC's pictures for the phone's Photos page: the photos and videos in one folder (Windows' Pictures unless changed) and
/// the folders in it. The phone knows them by id only, never by path, so it can't ask for anything else.
/// </summary>
internal static class Pictures
{
    public sealed record Item(string Id, string Name, long S, long M, bool V);

    /// <summary>Kept only in OneDrive or the like (offline, recall on open, recall on access): reading one would download it.</summary>
    private const System.IO.FileAttributes CloudOnly = (System.IO.FileAttributes)(0x1000 | 0x40000 | 0x400000);

    private static readonly object Gate = new();
    private static readonly SemaphoreSlim Drawing = new(3, 3);
    private static (string Folder, long At, List<Item> Items, Dictionary<string, string> Paths, int Cloud)? _seen;

    /// <summary>The pictures, newest first, and how many were left out because they're only in the cloud. Looked up again after 5 s.</summary>
    public static (List<Item> Items, int Cloud) All()
    {
        lock (Gate)
        {
            var s = Look();
            return (s.Items, s.Cloud);
        }
    }

    /// <summary>Where picture <paramref name="id"/> is, or null when it's gone.</summary>
    public static string? Find(string id)
    {
        lock (Gate)
        {
            // (an id the last look knew is still good: looking again for every small picture would be slow)
            var known = _seen is { } s && s.Folder == Store.Current.PicturesPath ? s : Look();
            return known.Paths.TryGetValue(id, out var path) && File.Exists(path) ? path : null;
        }
    }

    /// <summary>The next look reads the folder again.</summary>
    public static void Forget() { lock (Gate) _seen = null; }

    private static (string Folder, long At, List<Item> Items, Dictionary<string, string> Paths, int Cloud) Look()
    {
        var current = Store.Current;
        var folder = current.PicturesPath;
        if (_seen is { } s && s.Folder == folder && Environment.TickCount64 - s.At < 5_000) return s;
        var items = new List<Item>();
        var paths = new Dictionary<string, string>();
        var cloud = 0;
        // the phone's own photos, backed up here, aren't shown to it again
        var backup = Path.GetFullPath(current.CameraPath).TrimEnd('\\') + "\\";
        if (Directory.Exists(folder))
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, MaxRecursionDepth = 12 };   // (hidden and system files are skipped)
            foreach (var f in new DirectoryInfo(folder).EnumerateFiles("*", options))
            {
                if (!Media.Is(f.Name) || f.Name.StartsWith('.') || f.FullName.StartsWith(backup, StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    if ((f.Attributes & CloudOnly) != 0)
                    {
                        cloud++;
                        continue;
                    }
                    var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(f.FullName.ToLowerInvariant())))[..20].ToLowerInvariant();
                    if (paths.TryAdd(id, f.FullName)) items.Add(new Item(id, f.Name, f.Length, Tree.Ms(f.LastWriteTimeUtc), Media.IsVideo(f.Name)));
                }
                catch (IOException) { }   // gone since it was listed
            }
        }
        items.Sort((a, b) => b.M.CompareTo(a.M));
        var now = (folder, Environment.TickCount64, items, paths, cloud);
        _seen = now;
        return now;
    }

    /// <summary>A small JPEG of a photo or video, turned the right way up (Windows makes it, and keeps it); null when there's none.</summary>
    public static async Task<byte[]?> Thumb(string path, uint size = 360)
    {
        await Drawing.WaitAsync();
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(path);
            using var picture = await file.GetThumbnailAsync(ThumbnailMode.SingleItem, size, ThumbnailOptions.ResizeThumbnail);
            if (picture is null || picture.Type == ThumbnailType.Icon) return null;
            var decoder = await BitmapDecoder.CreateAsync(picture);
            using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore);
            using var stream = new InMemoryRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, stream);
            encoder.SetSoftwareBitmap(bitmap);
            await encoder.FlushAsync();
            var bytes = new byte[stream.Size];
            stream.Seek(0);
            await stream.ReadAsync(bytes.AsBuffer(), (uint)bytes.Length, InputStreamOptions.None);
            return bytes;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or COMException or ArgumentException) { return null; }
        finally { Drawing.Release(); }
    }
}
