using System.IO;
using System.Security.Cryptography;
using System.Text;
using SyncDeck.Services;

namespace SyncDeck.Phone;

/// <summary>
/// The phone's notifications on this PC. The phone sends each one it shows (and says when it goes away); the window side
/// (<see cref="Toasts"/>) shows them. What's done to them here (dismissed, a button, a reply) waits as a command for that phone,
/// which it reads with the state it follows and confirms with /api/notify/done.
/// </summary>
internal static class Mirror
{
    /// <summary>A button of a phone notification: its place in the notification's actions, its label, and whether it takes a typed reply.</summary>
    public sealed record NoteAction(int I, string Title, bool Reply);

    /// <summary>
    /// One notification as the phone sends it. Icon and Picture are PNGs in base64 (app icon; contact picture). Missed: it is
    /// about a call nobody took, from Number when the phone knows it.
    /// </summary>
    public sealed record Note(string Key, string App, string AppName, string? Title, string? Text, long When, bool Alert,
                              string? Icon, string? Picture, List<NoteAction>? Actions, Call? Call = null, bool Missed = false, string? Number = null);

    /// <summary>
    /// A phone ringing (the note is its call notification): who's calling, their number when the phone knows it, whether it can
    /// answer from here (CanAnswer) and send a text when declining (CanText). Ongoing: a call in progress instead, for Lasted ms
    /// by now (-1: nobody has picked up yet).
    /// </summary>
    public sealed record Call(string? Number, bool CanAnswer, bool CanText, bool Ongoing = false, long Lasted = -1);

    /// <summary>
    /// What the phone should do: "dismiss" a notification, "action" (press button Action), "reply" (Text into button Action);
    /// for a call "answer", "decline" (also hangs up) or "text" (decline, then send Text); "dial" calls the number in Text; "photos" starts sending photos.
    /// </summary>
    public sealed record Command(string Id, string Kind, string Key, int Action, string? Text);

    /// <summary>The kinds of <see cref="Command"/> (the phone app knows the same words).</summary>
    public static class Do
    {
        public const string Dismiss = "dismiss", Action = "action", Reply = "reply";
        public const string Answer = "answer", Decline = "decline", Text = "text", Dial = "dial";
        /// <summary>The Photos page is open: send the photos and keep asking what's wanted (<see cref="PhonePhotos"/>).</summary>
        public const string Photos = "photos";

        /// <summary>About a ringing call: the same one asked twice is one too many.</summary>
        public static bool IsCall(string kind) => kind is Answer or Decline or Text;
    }

    /// <summary>
    /// How long a command waits for the phone before it's old news: a call to start or a ringing call to answer only makes sense
    /// right away (a call starting minutes later would be a surprise); closing or replying to a notification can wait a little.
    /// </summary>
    private static TimeSpan Life(string kind) => kind switch
    {
        Do.Dial => TimeSpan.FromSeconds(20),
        Do.Photos => TimeSpan.FromSeconds(30),
        Do.Answer or Do.Decline or Do.Text => TimeSpan.FromSeconds(45),
        _ => TimeSpan.FromMinutes(2)
    };

    private static readonly object Gate = new();
    private static readonly Dictionary<string, List<(Command C, DateTime Until)>> Pending = [];

    /// <summary>A phone picked up these commands: (phone id, command ids, those of them it couldn't carry out). Any thread.</summary>
    public static event Action<string, IReadOnlyCollection<string>, IReadOnlyCollection<string>>? Delivered;

    /// <summary>A pressed button wanted to open its app, which Android didn't let SyncDeck do on that phone: (phone id).</summary>
    public static event Action<string>? MayNotOpen;

    /// <summary>A notification came or changed: (phone id, phone name, note). Any thread.</summary>
    public static event Action<string, string, Note>? Posted;

    /// <summary>A notification went away on the phone: (phone id, key). Any thread.</summary>
    public static event Action<string, string>? Removed;

    /// <summary>The phone went quiet about notifications (turned them off, or its listener stopped): (phone id).</summary>
    public static event Action<string>? Cleared;

    public const int MaxText = 4000;

    /// <summary>A note as it may be shown: texts trimmed, at most three buttons, at most one reply box.</summary>
    public static Note? Clean(Note? n)
    {
        if (n is null || string.IsNullOrWhiteSpace(n.Key) || n.Key.Length > 400) return null;
        static string? Cut(string? s, int max)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            s = new string(s.Where(c => !char.IsControl(c) || c == '\n').ToArray()).Trim();
            return s.Length > max ? s[..max].TrimEnd() + "…" : s;
        }
        var actions = new List<NoteAction>();
        foreach (var a in n.Actions ?? [])
        {
            if (Cut(a.Title, 40) is not { } title || a.I is < 0 or > 20) continue;
            if (a.Reply && actions.Any(x => x.Reply)) continue;
            actions.Add(a with { Title = title });
            if (actions.Count == 3) break;
        }
        var title2 = Cut(n.Title, 200);
        var text = Cut(n.Text, MaxText);
        if (title2 is null && text is null) return null;
        return n with
        {
            App = Cut(n.App, 200) ?? "",
            AppName = Cut(n.AppName, 60) ?? Cut(n.App, 60) ?? "Phone",
            Title = title2,
            Text = text,
            Actions = actions,
            Number = n.Missed ? Cut(n.Number, 40) : null,
            Call = n.Call is { } call ? call with { Number = Cut(call.Number, 40) } : null
        };
    }

    public static void Post(Phones.Phone phone, Note note)
    {
        if (note.Call is null ? !Store.Current.ShowPhoneNotifications : !Store.Current.ShowPhoneCalls) return;
        if (Clean(note) is not { } n) return;
        Posted?.Invoke(phone.Id, phone.Name, n);
    }

    public static void Remove(Phones.Phone phone, string key)
    {
        lock (Gate)
        {
            // a command for a notification that's gone would find nothing
            if (Pending.TryGetValue(phone.Id, out var list)) list.RemoveAll(x => x.C.Key == key);
        }
        Removed?.Invoke(phone.Id, key);
    }

    public static void Clear(Phones.Phone phone)
    {
        lock (Gate) Pending.Remove(phone.Id);
        Cleared?.Invoke(phone.Id);
    }

    /// <summary>
    /// Something done here for the phone to repeat; the phone hears of it at once (its state changes). The command's id (to see it
    /// delivered, or take it back), or null when the same was asked already.
    /// </summary>
    public static string? Queue(string phoneId, string kind, string key, int action = -1, string? text = null)
    {
        var command = new Command(Guid.NewGuid().ToString("N")[..12], kind, key, action, text);
        lock (Gate)
        {
            if (!Pending.TryGetValue(phoneId, out var list)) Pending[phoneId] = list = [];
            if ((kind is Do.Dismiss or Do.Photos || Do.IsCall(kind)) && list.Any(x => x.C.Kind == kind && x.C.Key == key)) return null;
            list.Add((command, DateTime.UtcNow + Life(kind)));
        }
        Hub.Wake();
        return command.Id;
    }

    /// <summary>Takes back a command the phone hasn't picked up (it was too slow): true when it was still waiting.</summary>
    public static bool Cancel(string phoneId, string id)
    {
        lock (Gate)
            return Pending.TryGetValue(phoneId, out var list) && list.RemoveAll(x => x.C.Id == id) > 0;
    }

    /// <summary>The commands waiting for a phone (old ones are dropped).</summary>
    public static List<Command> For(string phoneId)
    {
        lock (Gate)
        {
            if (!Pending.TryGetValue(phoneId, out var list)) return [];
            list.RemoveAll(x => DateTime.UtcNow > x.Until);
            return list.Select(x => x.C).ToList();
        }
    }

    public static void Done(string phoneId, IEnumerable<string> ids, IEnumerable<string>? failed = null)
    {
        var set = ids.ToHashSet();
        var not = (failed ?? []).ToHashSet();
        var shut = false;
        lock (Gate)
        {
            if (Pending.TryGetValue(phoneId, out var list))
            {
                shut = list.Any(x => x.C.Kind == Do.Action && not.Contains(x.C.Id));
                list.RemoveAll(x => set.Contains(x.C.Id));
            }
        }
        if (shut) MayNotOpen?.Invoke(phoneId);
        Delivered?.Invoke(phoneId, set, not);
    }

    /// <summary>Windows' tag for a phone's notification (at most 64 characters): the same notification always gets the same one.</summary>
    public static string Tag(string phoneId, string key) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(phoneId + "\n" + key)))[..20].ToLowerInvariant();

    /// <summary>Where pictures of phone notifications are kept while shown (emptied at each start).</summary>
    public static string ImageFolder
    {
        get
        {
            var dir = Path.Combine(Paths.Data, "note images");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    /// <summary>What each saved picture holds (a hash of it): an app's icon comes with every notification, it's written once.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> Saved = new();

    /// <summary>Saves a base64 PNG under <paramref name="name"/>; the path, or null when there's none or it isn't a PNG.</summary>
    public static string? SaveImage(string? base64, string name)
    {
        if (string.IsNullOrEmpty(base64) || base64.Length > 2_000_000) return null;
        var path = Path.Combine(ImageFolder, name + ".png");
        if (Saved.TryGetValue(name, out var hash) && hash == base64.GetHashCode() && File.Exists(path)) return path;
        try
        {
            var bytes = Convert.FromBase64String(base64);
            if (bytes.Length < 8 || bytes[0] != 0x89 || bytes[1] != (byte)'P' || bytes[2] != (byte)'N' || bytes[3] != (byte)'G') return null;
            File.WriteAllBytes(path, bytes);
            Saved[name] = base64.GetHashCode();
            return path;
        }
        catch (Exception e) when (e is FormatException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static void ForgetImages()
    {
        try
        {
            Saved.Clear();
            foreach (var f in Directory.EnumerateFiles(ImageFolder, "*.png")) File.Delete(f);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
