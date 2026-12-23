using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using SyncDeck.Services;

namespace SyncDeck.Phone;

/// <summary>
/// The phone's photos on this PC. While the Photos page is open the phone keeps a session going (started by the "photos"
/// command): it sends the list of its photos, then keeps asking /api/photos/next what's wanted (small pictures, a whole file,
/// a removal) and answers each. Only small pictures stay here; whole files are kept a day, for the programs that opened them.
/// </summary>
internal static partial class PhonePhotos
{
    /// <summary>A photo or video on the phone: its id there, size, last change and when it was taken (Unix ms), length of a video (ms).</summary>
    public sealed record Photo(string Id, string Name, long S, long M, long T, bool V, long D = 0)
    {
        /// <summary>Changes when the photo is edited, so an old picture of it is never shown.</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public string Key => Id + "-" + M;
    }

    /// <summary>One thing wanted from the phone: "thumb", "full" or "delete" of photo <paramref name="Photo"/>.</summary>
    public sealed record Ask(string Id, string Kind, string Photo);

    private const string Thumbnail = "thumb", Full = "full", Remove = "delete";
    public const int MaxPhotos = 100_000;

    private sealed class Wanted(string phone, Ask ask, string? target, Action<double>? progress)
    {
        public readonly string Phone = phone;
        public readonly Ask Ask = ask;
        /// <summary>Where the answer is saved (null: there's nothing to save).</summary>
        public readonly string? Target = target;
        public readonly Action<double>? Progress = progress;
        public readonly TaskCompletionSource Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public volatile bool Handed;
        public long Moved = Environment.TickCount64;
    }

    private static readonly object Gate = new();
    private static readonly List<Wanted> Asks = [];
    private static readonly Dictionary<string, List<Photo>> Lists = [];
    private static readonly Dictionary<string, Task<string>> Fetching = [];
    private static readonly Dictionary<string, (int Now, long Last)> Polls = [];
    private static TaskCompletionSource _wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static volatile string? _open;

    /// <summary>A phone sent its list of photos: (phone id). Any thread.</summary>
    public static event Action<string>? Changed;

    [GeneratedRegex("^[0-9]{1,20}$")]
    private static partial Regex GoodId();

    private static string Folder(string phone) => Path.Combine(Paths.Data, "photos", phone);
    private static string ListFile(string phone) => Path.Combine(Folder(phone), "list.json");
    private static string ThumbFile(string phone, Photo p) => Path.Combine(Folder(phone), "thumbs", p.Key + ".jpg");
    private static string FullFile(string phone, Photo p) => Path.Combine(Folder(phone), "files", p.Key, p.Name);

    // ---------- the window's side ----------

    /// <summary>The Photos page shows this phone (null: it was left): the phone's session goes on while it does.</summary>
    public static void Show(string? phone)
    {
        if (_open == phone) return;
        _open = phone;
        if (phone is not null) Task.Run(Purge);
        Wake();
    }

    /// <summary>The phone is listening for what's wanted (or did a moment ago).</summary>
    public static bool Connected(string phone)
    {
        lock (Gate) return Polls.TryGetValue(phone, out var p) && (p.Now > 0 || Environment.TickCount64 - p.Last < 8_000);
    }

    /// <summary>The photos the phone sent last, newest first (kept between starts).</summary>
    public static List<Photo> Of(string phone)
    {
        lock (Gate)
        {
            if (Lists.TryGetValue(phone, out var list)) return list;
            try
            {
                var file = ListFile(phone);
                list = File.Exists(file) ? Clean(JsonSerializer.Deserialize<List<Photo>>(File.ReadAllText(file), Server.Json)) : [];
            }
            catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { list = []; }
            return Lists[phone] = list;
        }
    }

    /// <summary>The small picture of a photo (a JPEG on this PC), asked of the phone the first time; null when there's none.</summary>
    public static async Task<string?> Thumb(string phone, Photo photo, CancellationToken cancel)
    {
        var file = ThumbFile(phone, photo);
        if (File.Exists(file)) return file;
        try
        {
            await Get(new Wanted(phone, NewAsk(Thumbnail, photo), file, null), cancel);
            return file;
        }
        catch (Exception e) when (e is IOException or OperationCanceledException) { return null; }
    }

    /// <summary>The whole file, from the phone unless it's here already. Throws an IOException that says what went wrong.</summary>
    public static Task<string> Fetch(string phone, Photo photo, Action<double>? progress = null)
    {
        var file = FullFile(phone, photo);
        lock (Gate)
        {
            if (File.Exists(file)) return Task.FromResult(file);
            if (Fetching.TryGetValue(file, out var going)) return going;
            return Fetching[file] = Run();
        }

        async Task<string> Run()
        {
            await Task.Yield();
            try
            {
                await Get(new Wanted(phone, NewAsk(Full, photo), file, progress), CancellationToken.None);
                return file;
            }
            finally { lock (Gate) Fetching.Remove(file); }
        }
    }

    /// <summary>The whole file is on this PC already.</summary>
    public static bool Has(string phone, Photo photo) => File.Exists(FullFile(phone, photo));

    /// <summary>Lets go of a whole file kept here (it was saved elsewhere: no need for it twice).</summary>
    public static void LetGo(string phone, Photo photo)
    {
        try { Directory.Delete(Path.GetDirectoryName(FullFile(phone, photo))!, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // (the daily tidying gets it)
    }

    /// <summary>Removes a photo on the phone (into SyncDeck's bin there). Throws an IOException that says what went wrong.</summary>
    public static async Task Delete(string phone, Photo photo)
    {
        await Get(new Wanted(phone, NewAsk(Remove, photo), null, null), CancellationToken.None);
        lock (Gate) Lists[phone] = Of(phone).Where(p => p.Id != photo.Id).ToList();
        Changed?.Invoke(phone);
    }

    private static Ask NewAsk(string kind, Photo photo) => new(Guid.NewGuid().ToString("N")[..12], kind, photo.Id);

    /// <summary>Asks and waits; gives up when the phone doesn't take it, or stops sending in the middle.</summary>
    private static async Task Get(Wanted w, CancellationToken cancel)
    {
        lock (Gate) Asks.Add(w);
        Wake();
        try
        {
            while (!w.Done.Task.IsCompleted)
            {
                await Task.WhenAny(w.Done.Task, Task.Delay(2_000, cancel));
                if (w.Done.Task.IsCompleted) break;
                cancel.ThrowIfCancellationRequested();
                // (what waits behind other things isn't late as long as the phone is there)
                if (!w.Handed && Connected(w.Phone)) continue;
                if (Environment.TickCount64 - Interlocked.Read(ref w.Moved) > (w.Handed ? 60_000 : 20_000))
                    throw new IOException("The phone isn't answering. Is it on the home Wi-Fi, with \"Stay connected\" on?");
            }
            await w.Done.Task;
        }
        finally { lock (Gate) Asks.Remove(w); }
    }

    // ---------- the phone's side (the server's threads) ----------

    /// <summary>What the phone should do next: waits up to 25 s for something. Go = false: nobody is looking any more, stop asking.</summary>
    public static async Task<(List<Ask> Asks, bool Go)> Next(string phone, CancellationToken gone)
    {
        var rests = false;   // told to stop: it isn't listening any more, so the page asks it anew when it's back
        lock (Gate) Polls[phone] = (Polls.GetValueOrDefault(phone).Now + 1, Environment.TickCount64);
        try
        {
            var until = Environment.TickCount64 + 25_000;
            while (true)
            {
                var wake = Volatile.Read(ref _wake).Task;
                lock (Gate)
                {
                    // a file or a removal first; then small pictures, the newest asked first (what's on the screen now)
                    var next = Asks.Where(w => w.Phone == phone && !w.Handed).Reverse()
                                   .OrderBy(w => w.Ask.Kind == Thumbnail).Take(12).ToList();
                    foreach (var w in next)
                    {
                        w.Handed = true;
                        Interlocked.Exchange(ref w.Moved, Environment.TickCount64);
                    }
                    if (next.Count > 0) return (next.Select(w => w.Ask).ToList(), true);
                    if (_open != phone && !Asks.Any(w => w.Phone == phone))
                    {
                        rests = true;
                        return ([], false);
                    }
                }
                var left = until - Environment.TickCount64;
                if (left <= 0) return ([], true);
                await Task.WhenAny(wake, Task.Delay((int)left, gone));
                gone.ThrowIfCancellationRequested();
            }
        }
        finally
        {
            lock (Gate) Polls[phone] = (Polls[phone].Now - 1, rests ? long.MinValue / 2 : Environment.TickCount64);
        }
    }

    /// <summary>The phone's answer to an ask, saved whole or not at all. False: nobody is waiting for it any more.</summary>
    public static async Task<bool> Answer(string phone, string ask, Stream body, long? length, CancellationToken gone)
    {
        if (Find(phone, ask) is not { } w) return false;
        if (w.Target is null)
        {
            w.Done.TrySetResult();
            return true;
        }
        var temp = Path.Combine(Folder(phone), Guid.NewGuid().ToString("N")[..10] + ".part");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(w.Target)!);
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
            {
                var buffer = new byte[1 << 17];
                long done = 0;
                int n;
                while ((n = await body.ReadAsync(buffer, gone)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, n), gone);
                    done += n;
                    Interlocked.Exchange(ref w.Moved, Environment.TickCount64);
                    if (length is > 0) w.Progress?.Invoke((double)done / length.Value);
                }
                if (length is { } want && done != want) throw new IOException("The file didn't arrive whole.");
            }
            File.Move(temp, w.Target, overwrite: true);
            w.Done.TrySetResult();
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            try { File.Delete(temp); } catch { }
            w.Done.TrySetException(e as IOException ?? new IOException(e is OperationCanceledException ? "The connection to the phone was cut." : e.Message));
            return true;
        }
    }

    public static void Failed(string phone, string ask, string? error) =>
        Find(phone, ask)?.Done.TrySetException(new IOException(string.IsNullOrWhiteSpace(error) ? "The phone couldn't do that." : error.Length > 300 ? error[..300] : error));

    private static Wanted? Find(string phone, string ask)
    {
        lock (Gate) return Asks.FirstOrDefault(w => w.Phone == phone && w.Ask.Id == ask);
    }

    /// <summary>The phone's list of photos, as it is now.</summary>
    public static void Replace(string phone, List<Photo> photos)
    {
        var list = Clean(photos);
        lock (Gate)
        {
            Lists[phone] = list;
            try
            {
                Directory.CreateDirectory(Folder(phone));
                Paths.WriteAtomic(ListFile(phone), JsonSerializer.Serialize(list, Server.Json));
                // small pictures of photos that are gone (or changed) go too
                var thumbs = Path.Combine(Folder(phone), "thumbs");
                if (Directory.Exists(thumbs))
                {
                    var keep = list.Select(p => p.Key).ToHashSet();
                    foreach (var f in Directory.EnumerateFiles(thumbs).ToList())
                        if (!keep.Contains(Path.GetFileNameWithoutExtension(f))) File.Delete(f);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Write(e, "Phone photos"); }
        }
        Changed?.Invoke(phone);
    }

    /// <summary>
    /// Only what can be a photo or video, with a name Windows can hold: these files are opened with a double-click here, so
    /// nothing else (a program, say) may come in this way.
    /// </summary>
    internal static List<Photo> Clean(List<Photo>? photos)
    {
        var list = new List<Photo>();
        var seen = new HashSet<string>();
        foreach (var p in photos ?? [])
        {
            if (p?.Id is null || p.Name is null || !GoodId().IsMatch(p.Id) || !Media.Is(p.Name) || !seen.Add(p.Id)) continue;
            var name = string.Concat(p.Name.Select(ch => Array.IndexOf(Path.GetInvalidFileNameChars(), ch) >= 0 ? '_' : ch)).Trim();
            if (name.Length > 120) name = name[..100] + Path.GetExtension(name);
            if (!Tree.ValidName(name)) name = "Photo " + p.Id + Path.GetExtension(name);
            list.Add(p with { Name = name });
            if (list.Count == MaxPhotos) break;
        }
        list.Sort((a, b) => b.T.CompareTo(a.T));
        return list;
    }

    // ---------- tidying ----------

    /// <summary>A phone was removed: its pictures here go too.</summary>
    public static void Forget(string phone)
    {
        lock (Gate) Lists.Remove(phone);
        try { if (Directory.Exists(Folder(phone))) Directory.Delete(Folder(phone), recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Write(e, "Phone photos"); }
    }

    /// <summary>Whole files fetched more than a day ago are deleted (one still open in a program goes next time).</summary>
    public static void Purge()
    {
        var root = Path.Combine(Paths.Data, "photos");
        if (!Directory.Exists(root)) return;
        try
        {
            foreach (var phone in Directory.EnumerateDirectories(root))
            {
                foreach (var part in Directory.EnumerateFiles(phone, "*.part"))
                    if (File.GetLastWriteTimeUtc(part) < DateTime.UtcNow.AddHours(-1)) try { File.Delete(part); } catch { }
                var files = Path.Combine(phone, "files");
                if (!Directory.Exists(files)) continue;
                foreach (var dir in Directory.EnumerateDirectories(files))
                    if (Directory.GetLastWriteTimeUtc(dir) < DateTime.UtcNow.AddDays(-1)) try { Directory.Delete(dir, recursive: true); } catch { }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Write(e, "Phone photos"); }
    }

    private static void Wake() =>
        Interlocked.Exchange(ref _wake, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
}
