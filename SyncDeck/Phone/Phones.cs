using System.IO;
using System.Text.Json;

namespace SyncDeck.Phone;

using SyncDeck.Services;

/// <summary>
/// The phones allowed to use SyncDeck, saved in %AppData%\SyncDeck\phones.json. Only a hash of each phone's secret is kept.
/// Used from the server's threads and the window: every access is locked.
/// </summary>
internal static class Phones
{
    public const int MaxDevices = 20;

    public sealed class Phone
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string TokenHash { get; set; } = "";
        public DateTime PairedUtc { get; set; }
        public DateTime? LastSeenUtc { get; set; }
    }

    private static string FilePath => Path.Combine(Paths.Data, "phones.json");
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly object Gate = new();
    private static List<Phone>? _devices;

    /// <summary>A phone was added, removed or used. Raised on any thread.</summary>
    public static event Action? Changed;

    public static List<Phone> All()
    {
        lock (Gate)
            return Load().OrderByDescending(d => d.PairedUtc)
                         .Select(d => new Phone { Id = d.Id, Name = d.Name, PairedUtc = d.PairedUtc, LastSeenUtc = d.LastSeenUtc })
                         .ToList();
    }

    /// <summary>Adds a phone and returns its secret (given to it once). The least used one goes when the list is full.</summary>
    public static string Add(string name)
    {
        var token = Protocol.NewToken();
        lock (Gate)
        {
            var devices = Load();
            while (devices.Count >= MaxDevices)
                devices.Remove(devices.MinBy(d => d.LastSeenUtc ?? d.PairedUtc)!);

            devices.Add(new Phone
            {
                Id = Guid.NewGuid().ToString("N")[..12],
                Name = name,
                TokenHash = Protocol.HashToken(token),
                PairedUtc = DateTime.UtcNow
            });
            Save();
        }

        Changed?.Invoke();
        return token;
    }

    /// <summary>The phone this secret belongs to (and notes it was used), or null.</summary>
    public static Phone? Find(string? token)
    {
        if (string.IsNullOrEmpty(token)) return null;
        var hash = Protocol.HashToken(token);
        Phone? found;
        var noteUse = false;

        lock (Gate)
        {
            found = Load().FirstOrDefault(d => Protocol.SameSecret(d.TokenHash, hash));
            if (found is null) return null;

            if (found.LastSeenUtc is not { } seen || DateTime.UtcNow - seen > TimeSpan.FromMinutes(5))
            {
                found.LastSeenUtc = DateTime.UtcNow;
                Save();
                noteUse = true;
            }
        }

        if (noteUse) Changed?.Invoke();
        return found;
    }

    public static void Remove(string id)
    {
        lock (Gate)
        {
            if (Load().RemoveAll(d => d.Id == id) == 0) return;
            Save();
        }

        Services.Hub.Wake();
        Services.Folders.ForgetPhone(id);
        PhonePhotos.Forget(id);
        Changed?.Invoke();
    }

    private static List<Phone> Load()
    {
        if (_devices is not null) return _devices;
        try
        {
            _devices = File.Exists(FilePath) ? DeckUpdates.SafeFile.Load(FilePath, f => JsonSerializer.Deserialize<List<Phone>>(File.ReadAllText(f))) : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _devices = null;
        }
        return _devices ??= [];
    }

    private static void Save()
    {
        try { Paths.WriteAtomic(FilePath, JsonSerializer.Serialize(_devices, JsonOptions)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
