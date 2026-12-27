using System.IO;
using System.Text.Json;
using SyncDeck.Services;

namespace SyncDeck.Phone;

/// <summary>
/// How the phones are, for other programs on this PC (BarDeck shows it): status.json, there while SyncDeck runs. It says which
/// phone is connected, its battery, its last calls, and who is calling or being talked to; it is written only when something in it changed.
/// </summary>
internal static class Status
{
    /// <summary>A call that is over: kind is "in", "out", "missed" or "declined"; At in ms from the phone, in seconds in the file.</summary>
    public sealed record Past(string? Name, string? Number, string? Kind, long At);
    private sealed record PhoneEntry(string Id, string Name, bool Connected, int? Battery, bool Charging, long Seen, List<Past> Calls);
    private sealed record CallEntry(string Name, string Number, bool CanAnswer, bool Ongoing, long Since);
    private sealed record Entry(int Pid, List<PhoneEntry> Phones, CallEntry? Call);

    private sealed class Line
    {
        /// <summary>Requests of the phone that wait for news right now: one is always open while it stays connected.</summary>
        public int Open;
        public DateTime Last, Since;
        public int? Battery;
        public bool Charging;
        /// <summary>Only in memory: the phone sends them again when it connects.</summary>
        public List<Past> Calls = [];
        public bool Here => Open > 0 || DateTime.UtcNow - Last < Patience;
    }

    /// <summary>Between two requests, and while a Wi-Fi changes, a phone is not gone yet.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(40);

    private static readonly object Gate = new();
    private static readonly Dictionary<string, Line> Lines = [];
    /// <summary>Ringing or in progress, the newest last: somebody can call during a call.</summary>
    private static readonly List<(string PhoneId, string Key, CallEntry Call)> Calls = [];
    private static string _written = "";
    private static bool _on;

    private static string FilePath => Path.Combine(Paths.Data, "status.json");

    /// <summary>The call other programs see: the one ringing, else the one in progress.</summary>
    private static (string PhoneId, string Key, CallEntry Call)? Current =>
        Calls.Count == 0 ? null : Calls.OrderBy(c => c.Call.Ongoing).First();

    /// <summary>The call to answer or to end: which phone, the key of its notification, and whether it still rings.</summary>
    public static (string PhoneId, string Key, bool Rings)? Call
    {
        get { lock (Gate) return Current is { } c ? (c.PhoneId, c.Key, !c.Call.Ongoing) : null; }
    }

    /// <summary>The phone that is connected (the one that came last).</summary>
    public static string? Connected
    {
        get { lock (Gate) return Lines.Where(l => l.Value.Here).OrderByDescending(l => l.Value.Since).Select(l => l.Key).FirstOrDefault(); }
    }

    public static void Start()
    {
        lock (Gate) _on = true;
        Mirror.Posted += (phone, _, note) =>
        {
            lock (Gate)
            {
                var known = Calls.RemoveAll(c => c.PhoneId == phone && c.Key == note.Key) > 0;
                if (note.Call is { } call)
                {
                    var since = call is { Ongoing: true, Lasted: >= 0 } ? DateTimeOffset.UtcNow.ToUnixTimeSeconds() - call.Lasted / 1000 : 0;
                    Calls.Add((phone, note.Key, new CallEntry(note.Title ?? "", call.Number ?? "", call.CanAnswer, call.Ongoing, since)));
                }
                else if (!known) return;
            }
            Write();
        };
        Mirror.Removed += (phone, key) => Hush(r => r.PhoneId == phone && r.Key == key);
        Mirror.Cleared += phone => Hush(r => r.PhoneId == phone);
        Phones.Changed += Write;
        Write();
    }

    public static void Stop()
    {
        lock (Gate)
        {
            _on = false;
            try { File.Delete(FilePath); } catch { }
        }
    }

    private static void Hush(Predicate<(string PhoneId, string Key, CallEntry Call)> which)
    {
        lock (Gate)
        {
            if (Calls.RemoveAll(which) == 0) return;
        }
        Write();
    }

    /// <summary>The last calls of a phone, the newest first; they replace those from before.</summary>
    public static void Recent(string phone, List<Past> calls)
    {
        static string Cut(string? s, int n) => s is null ? "" : s.Length > n ? s[..n] : s;
        lock (Gate)
        {
            if (!Lines.TryGetValue(phone, out var line)) Lines[phone] = line = new Line();
            line.Calls = [.. calls.Where(c => c is { Kind: "in" or "out" or "missed" or "declined" }).Take(20)
                               .Select(c => new Past(Cut(c.Name, 100), Cut(c.Number, 40), c.Kind, c.At / 1000))];
        }
        Write();
    }

    /// <summary>A phone that isn't paired any more: nothing of it stays.</summary>
    public static void Forget(string phone)
    {
        lock (Gate) Lines.Remove(phone);
        Write();
    }

    /// <summary>A phone asks for news; dispose when it has its answer. <paramref name="battery"/> and charging as it says them.</summary>
    public static IDisposable Asking(string phone, string battery, string charging)
    {
        lock (Gate)
        {
            if (!Lines.TryGetValue(phone, out var line)) Lines[phone] = line = new Line();
            if (!line.Here) line.Since = DateTime.UtcNow;
            line.Open++;
            if (int.TryParse(battery, out var b) && b is >= 0 and <= 100) (line.Battery, line.Charging) = (b, charging == "1");
        }
        Write();
        return new Done(phone);
    }

    private sealed class Done(string phone) : IDisposable
    {
        public void Dispose()
        {
            lock (Gate)
            {
                if (!Lines.TryGetValue(phone, out var line)) return;
                line.Open--;
                line.Last = DateTime.UtcNow;
            }
        }
    }

    /// <summary>Writes the file if it would say something new. Also called every minute: a phone goes without a word.</summary>
    public static void Write()
    {
        try
        {
            var phones = Phones.All();
            lock (Gate)
            {
                if (!_on) return;
                var list = phones.Select(p =>
                {
                    var line = Lines.GetValueOrDefault(p.Id);
                    var here = line?.Here == true;
                    var seen = line is not null ? here ? line.Since : line.Last : p.LastSeenUtc ?? default;
                    return new PhoneEntry(p.Id, p.Name, here, here ? line!.Battery : null, here && line!.Charging,
                                          seen == default ? 0 : new DateTimeOffset(DateTime.SpecifyKind(seen, DateTimeKind.Utc)).ToUnixTimeSeconds(),
                                          Store.Current.ShowPhoneCalls ? line?.Calls ?? [] : []);
                }).ToList();
                // the calls of a phone that is gone are not known any more
                Calls.RemoveAll(c => !list.Any(p => p.Id == c.PhoneId && p.Connected));
                var text = JsonSerializer.Serialize(new Entry(Environment.ProcessId, list, Current?.Call));
                if (text == _written && File.Exists(FilePath)) return;
                File.WriteAllText(FilePath + ".tmp", text);
                File.Move(FilePath + ".tmp", FilePath, overwrite: true);
                _written = text;
            }
        }
        catch (Exception e) { Log.Write(e, "Status"); }
    }
}
