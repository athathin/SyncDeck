using System.IO;
using System.Text.Json;
using SyncDeck.Services;

namespace SyncDeck.Phone;

/// <summary>
/// Each phone's contacts (names and numbers only), sent by the phone when calls from the PC are on, so "Call from the phone"
/// can find people by name. Kept in contacts.json in the data folder; a phone's list is replaced whole each time.
/// </summary>
internal static class Contacts
{
    public sealed record Number(string N, string? Label)
    {
        private string? _digits;
        /// <summary>Just the digits, to match typed digits against (worked out once, not saved).</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public string Digits => _digits ??= new string(N.Where(char.IsDigit).ToArray());
    }

    public sealed record Contact(string Name, List<Number> Numbers)
    {
        private string[]? _words;
        /// <summary>The name's words, each of which a search may start (worked out once, not saved).</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public string[] Words => _words ??= Name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
    }

    private sealed class Saved
    {
        public Dictionary<string, List<Contact>> Phones { get; set; } = [];
    }

    private static readonly object Gate = new();
    private static Saved? _saved;
    private static string FilePath => Path.Combine(Paths.Data, "contacts.json");

    public const int MaxContacts = 5000;

    public static void Replace(string phoneId, List<Contact>? list)
    {
        var clean = (list ?? [])
            .Where(c => !string.IsNullOrWhiteSpace(c.Name) && c.Numbers is { Count: > 0 })
            .Select(c => new Contact(Cut(c.Name, 100), c.Numbers.Where(n => !string.IsNullOrWhiteSpace(n.N)).Take(10)
                .Select(n => new Number(Cut(n.N, 40), n.Label is null ? null : Cut(n.Label, 30))).ToList()))
            .Where(c => c.Numbers.Count > 0)
            .Take(MaxContacts);
        lock (Gate)
        {
            Load().Phones[phoneId] = Sorted(clean);
            Save();
        }
    }

    /// <summary>Name order, kept so (sorted when a list comes or is read, not at every key typed).</summary>
    private static List<Contact> Sorted(IEnumerable<Contact> list) => [.. list.OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase)];

    /// <summary>Writes the lists out. Under the lock.</summary>
    private static void Save()
    {
        try { Paths.WriteAtomic(FilePath, JsonSerializer.Serialize(_saved, Paths.Json)); }
        catch (Exception e) { Log.Write(e, "Contacts"); }
    }

    public static List<Contact> Of(string phoneId)
    {
        lock (Gate) return Load().Phones.TryGetValue(phoneId, out var list) ? list : [];
    }

    public static void Forget(string phoneId)
    {
        lock (Gate)
        {
            if (Load().Phones.Remove(phoneId)) Save();
        }
    }

    /// <summary>
    /// People matching what was typed (all of them unless <paramref name="max"/> says otherwise): by any word of the name starting
    /// with it, or by digits in the number. Each number is its own row (name, number, label). Typed digits that match nobody still
    /// give a row to call that number.
    /// </summary>
    public static List<(string Name, string Number, string? Label)> Find(List<Contact> contacts, string typed, int max = int.MaxValue)
    {
        typed = typed.Trim();
        var digits = new string(typed.Where(char.IsDigit).ToArray());
        var rows = new List<(string, string, string?)>();
        foreach (var c in contacts)   // already in name order
        {
            var byName = typed.Length == 0 ||
                         c.Name.StartsWith(typed, StringComparison.CurrentCultureIgnoreCase) ||
                         c.Words.Any(w => w.StartsWith(typed, StringComparison.CurrentCultureIgnoreCase));
            foreach (var n in c.Numbers)
            {
                var byNumber = digits.Length >= 3 && n.Digits.Contains(digits);
                if (byName || byNumber) rows.Add((c.Name, n.N, n.Label));
                if (rows.Count >= max) return rows;
            }
        }
        if (rows.Count == 0 && LooksLikeNumber(typed)) rows.Add(("", typed, null));
        return rows;
    }

    /// <summary>Something that can be dialled: digits with + ( ) - space, # and * (at least three digits).</summary>
    public static bool LooksLikeNumber(string s) =>
        s.Count(char.IsDigit) >= 3 && s.All(c => char.IsDigit(c) || c is '+' or ' ' or '-' or '(' or ')' or '#' or '*');

    private static string Cut(string s, int max)
    {
        s = new string(s.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return s.Length > max ? s[..max] : s;
    }

    private static Saved Load()
    {
        if (_saved is not null) return _saved;
        try
        {
            if (File.Exists(FilePath)) _saved = DeckUpdates.SafeFile.Load(FilePath, f => JsonSerializer.Deserialize<Saved>(File.ReadAllText(f)));
            // name order (a file from before it was kept sorted, or edited by hand)
            if (_saved is not null)
                foreach (var id in _saved.Phones.Keys.ToList()) _saved.Phones[id] = Sorted(_saved.Phones[id]);
        }
        catch (Exception e) { Log.Write(e, "Contacts"); }
        return _saved ??= new Saved();
    }

    /// <summary>Forgets what was read (tests switch the data folder).</summary>
    internal static void Reset() { lock (Gate) _saved = null; }
}
