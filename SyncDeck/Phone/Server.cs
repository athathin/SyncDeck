using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SyncDeck.Services;

namespace SyncDeck.Phone;

/// <summary>
/// The server SyncDeck's phone app talks to (Kestrel): TLS only (SyncDeck's own pinned certificate), home-network addresses
/// only, and everything except /api/info and /api/pair only for paired phones. The phone does the syncing; the PC lists its
/// folders, hands out and takes in files, and keeps what the phone removes or replaces in the restore bin.
///
///   GET    /api/info                                → { app, api, pc, version, port, fingerprint }
///   POST   /api/pair { device, secret | code }      → { token, pc }   (only while "Pair a phone" is open)
///   POST   /api/unpair
///   GET    /api/state[?wait=rev]                    → folders, clipboard, files waiting (with wait: when something moves, or 50 s)
///   POST   /api/folders { name, direction, kind }   → a new folder (made under the user's folders)
///   POST   /api/folders/{id} { direction?, mirrorDeletes? }    DELETE /api/folders/{id} (the files stay)
///   GET    /api/folders/{id}/list                   → { rev, path, entries: [{ p, s, m }], unread: [p] }
///   GET    /api/folders/{id}/file?p=                → the file (ranges work), X-Mtime
///   GET    /api/folders/{id}/hash?p=                → { sha256 }   (to tell same-size files apart without copying them)
///   PUT    /api/folders/{id}/file?p=&amp;m=&amp;expect=    → { s, m }   (409 when the PC's file isn't what the phone expected)
///   DELETE /api/folders/{id}/file?p=&amp;expect=         (into the bin)
///   POST   /api/folders/{id}/report { … }           how the sync went
///   POST   /api/send?name=                          a file shared from the phone (saved in the received folder)
///   POST   /api/clip { text }                       text for the PC's clipboard
///   GET    /api/outbox/{id}   POST /api/outbox/{id}/done
///   POST   /api/notify { key, app, appName, title, text, when, alert, icon, picture, actions }   a phone notification
///   POST   /api/notify/remove { key }   POST /api/notify/clear   (gone on the phone)
///   POST   /api/contacts { contacts: [{ name, numbers: [{ n, label }] }] }   the phone's contacts, for calling from the PC
///   POST   /api/calls { calls: [{ name, number, kind, at }] }   the phone's last calls, the newest first; kind: in, out, missed or declined
///   POST   /api/notify/done { ids, failed }                 commands from the state (dismiss / action / reply) the phone carried out
///   POST   /api/photos { photos: [{ id, name, s, m, t, v, d }] }   the phone's photos, while the Photos page is open
///   GET    /api/photos/next                         → { go, asks: [{ id, kind, photo }] }   what the page wants (waits up to 25 s)
///   PUT    /api/photos/{ask}   POST /api/photos/{ask}/failed { error }      the phone's answer
///   GET    /api/pictures                            → { folder, cloud, items: [{ id, name, s, m, v }] }   this PC's pictures
///   GET    /api/pictures/{id}/thumb   GET /api/pictures/{id}/file   DELETE /api/pictures/{id} (into the bin)
/// UDP: "SyncDeck-Discover-1" on the same port is answered with the /api/info JSON.
/// </summary>
internal sealed class Server : IAsyncDisposable
{
    private static readonly TimeSpan LongPoll = TimeSpan.FromSeconds(50);

    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static Server? _running;
    private readonly WebApplication _web;
    private readonly UdpClient? _discovery;
    private readonly CancellationTokenSource _stop = new();
    private static readonly SemaphoreSlim Writing = new(1, 1);

    /// <summary>Files arrived from a phone (quick send): the window shows a note. (phone name, saved paths)</summary>
    public static event Action<string, List<string>>? Received;

    /// <summary>Files sent from this PC reached a phone (quick send): a note says so. (phone name, the files' paths here)</summary>
    public static event Action<string, List<string>>? Delivered;

    /// <summary>Text arrived from a phone for the clipboard (the window's thread puts it there).</summary>
    public static event Action<string>? ClipboardText;

    public static void Start()
    {
        if (_running is not null) return;
        try { _running = new Server(); }
        catch (Exception e) { Log.Write(e, "Phone server"); }
    }

    public static void Stop()
    {
        var s = _running;
        _running = null;
        if (s is null) return;
        try { s.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(3)); }
        catch { }
    }

    public static bool Running => _running is not null;

    private Server()
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.AddServerHeader = false;
            k.Limits.MaxRequestBodySize = null;   // videos
            k.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(60);
            k.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(15);
            k.ListenAnyIP(Protocol.Port, l =>
            {
                l.Protocols = HttpProtocols.Http1;
                l.UseHttps(Certificate.Get());
            });
        });
        _web = builder.Build();
        _web.Use(Guard);
        Map(_web);
        _web.StartAsync().GetAwaiter().GetResult();   // throws when the port is taken

        try { _discovery = new UdpClient(new IPEndPoint(IPAddress.Any, Protocol.Port)); }
        catch (SocketException) { _discovery = null; }   // the QR code still gives the address
        if (_discovery is not null) _ = DiscoveryLoopAsync(_discovery);
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _discovery?.Dispose();
        try { await _web.StopAsync(TimeSpan.FromSeconds(2)); } catch { }
        await _web.DisposeAsync();
    }

    /// <summary>This PC's IPv4 addresses on the home network, the network with a router first.</summary>
    public static List<string> HomeAddresses()
    {
        var found = new List<(string Address, bool HasGateway)>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                var props = nic.GetIPProperties();
                var hasGateway = props.GatewayAddresses.Any(g => !g.Address.Equals(IPAddress.Any) && g.Address.AddressFamily == AddressFamily.InterNetwork);
                foreach (var address in props.UnicastAddresses.Select(u => u.Address))
                {
                    if (address.AddressFamily != AddressFamily.InterNetwork || !Protocol.IsHomeNetwork(address)) continue;
                    if (address.GetAddressBytes() is [169, 254, ..]) continue;
                    found.Add((address.ToString(), hasGateway));
                }
            }
        }
        catch (NetworkInformationException) { }
        return [.. found.OrderByDescending(f => f.HasGateway).Select(f => f.Address).Distinct()];
    }

    // ---------- who may talk ----------

    private const string PhoneKey = "phone";

    /// <summary>Home network and a plain host name only; a paired phone's token for everything but info and pairing.</summary>
    private static async Task Guard(HttpContext c, Func<Task> next)
    {
        if (c.Connection.RemoteIpAddress is not { } remote || !Protocol.IsHomeNetwork(remote))
        {
            c.Abort();
            return;
        }
        c.Response.Headers.CacheControl = "no-store";
        c.Response.Headers["X-Content-Type-Options"] = "nosniff";
        if (!Protocol.IsAcceptableHost(c.Request.Host.Value))
        {
            await Fail(c, 400, "Use this PC's address.");
            return;
        }
        var path = c.Request.Path.Value ?? "";
        if (path is not "/api/info" and not "/api/pair")
        {
            var phone = Phones.Find(Protocol.BearerToken(c.Request.Headers.Authorization));
            if (phone is null)
            {
                await Fail(c, 401, "This phone isn't paired with SyncDeck on this PC.");
                return;
            }
            c.Items[PhoneKey] = phone;
        }
        await next();
    }

    private static Phones.Phone Caller(HttpContext c) => (Phones.Phone)c.Items[PhoneKey]!;

    private static Task Fail(HttpContext c, int status, string message)
    {
        c.Response.StatusCode = status;
        return c.Response.WriteAsJsonAsync(new { error = message }, Json);
    }

    private static Task Ok(HttpContext c, object value) => c.Response.WriteAsJsonAsync(value, value.GetType(), Json);

    private static async Task<T?> Body<T>(HttpContext c) where T : class
    {
        try { return await JsonSerializer.DeserializeAsync<T>(c.Request.Body, Json, c.RequestAborted); }
        catch (JsonException) { return null; }
    }

    // ---------- what each address does ----------

    private void Map(WebApplication app)
    {
        app.MapGet("/api/info", (HttpContext c) => Ok(c, Info()));
        app.MapPost("/api/pair", Pair);
        app.MapPost("/api/unpair", (HttpContext c) =>
        {
            Phones.Remove(Caller(c).Id);
            Contacts.Forget(Caller(c).Id);
            Status.Forget(Caller(c).Id);
            return Ok(c, new { ok = true });
        });
        app.MapGet("/api/state", StateAsync);

        app.MapPost("/api/folders", NewFolder);
        app.MapPost("/api/folders/{id}", ChangeFolder);
        app.MapDelete("/api/folders/{id}", (HttpContext c, string id) =>
        {
            Folders.Remove(id);
            return Ok(c, new { ok = true });
        });
        app.MapGet("/api/folders/{id}/list", ListFolder);
        app.MapGet("/api/folders/{id}/file", GetFile);
        app.MapGet("/api/folders/{id}/hash", HashFile);
        app.MapPut("/api/folders/{id}/file", PutFile);
        app.MapDelete("/api/folders/{id}/file", DeleteFile);
        app.MapPost("/api/folders/{id}/report", Report);

        app.MapPost("/api/send", ReceiveSent);
        app.MapPost("/api/clip", ClipFromPhone);
        app.MapGet("/api/outbox/{id}", (HttpContext c, string id) =>
        {
            if (Transfers.Get(id) is not { Dir: "out" } t || !File.Exists(t.Path)) return Fail(c, 404, "That file isn't waiting any more.");
            return Results.File(t.Path, "application/octet-stream", enableRangeProcessing: true).ExecuteAsync(c);
        });
        app.MapPost("/api/outbox/{id}/done", (HttpContext c, string id) =>
        {
            var t = Transfers.Get(id);
            var first = t is { Done: false };
            Transfers.Delivered(id, Caller(c).Name);
            if (first) NoteDelivery(Caller(c).Name, t!.Path);
            return Ok(c, new { ok = true });
        });

        MapPhotos(app);
        app.MapPost("/api/notify", NotifyFromPhone);
        app.MapPost("/api/notify/remove", async (HttpContext c) =>
        {
            if (await Body<KeyBody>(c) is { Key: { Length: > 0 } key }) Mirror.Remove(Caller(c), key);
            await Ok(c, new { ok = true });
        });
        app.MapPost("/api/notify/clear", (HttpContext c) =>
        {
            Mirror.Clear(Caller(c));
            return Ok(c, new { ok = true });
        });
        app.MapPost("/api/contacts", async (HttpContext c) =>
        {
            if (await Body<ContactsBody>(c) is not { Contacts: { } list })
            {
                await Fail(c, 400, "No contacts.");
                return;
            }
            Contacts.Replace(Caller(c).Id, list);
            await Ok(c, new { ok = true });
        });
        app.MapPost("/api/calls", async (HttpContext c) =>
        {
            if (await Body<CallsBody>(c) is { Calls: { } list }) Status.Recent(Caller(c).Id, list);
            await Ok(c, new { ok = true });
        });
        app.MapPost("/api/notify/done", async (HttpContext c) =>
        {
            if (await Body<IdsBody>(c) is { Ids: { } ids } body) Mirror.Done(Caller(c).Id, ids, body.Failed);
            await Ok(c, new { ok = true });
        });
    }

    private void MapPhotos(WebApplication app)
    {
        // the phone's photos, for the Photos page here
        app.MapPost("/api/photos", async (HttpContext c) =>
        {
            if (await Body<PhotosBody>(c) is not { Photos: { } photos })
            {
                await Fail(c, 400, "No photos.");
                return;
            }
            PhonePhotos.Replace(Caller(c).Id, photos);
            await Ok(c, new { ok = true });
        });
        app.MapGet("/api/photos/next", async (HttpContext c) =>
        {
            using var gone = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, c.RequestAborted);
            try
            {
                var (asks, go) = await PhonePhotos.Next(Caller(c).Id, gone.Token);
                await Ok(c, new { go, asks });
            }
            catch (OperationCanceledException) { if (_stop.IsCancellationRequested) c.Abort(); }
        });
        app.MapPut("/api/photos/{ask}", async (HttpContext c, string ask) =>
        {
            if (await PhonePhotos.Answer(Caller(c).Id, ask, c.Request.Body, c.Request.ContentLength, c.RequestAborted)) await Ok(c, new { ok = true });
            else await Fail(c, 410, "The PC doesn't need that any more.");
        });
        app.MapPost("/api/photos/{ask}/failed", async (HttpContext c, string ask) =>
        {
            PhonePhotos.Failed(Caller(c).Id, ask, (await Body<ErrorBody>(c))?.Error);
            await Ok(c, new { ok = true });
        });

        // this PC's pictures, for the Photos page on the phone
        app.MapGet("/api/pictures", async (HttpContext c) =>
        {
            if (!await Shared(c)) return;
            var (items, cloud) = await Task.Run(Pictures.All);
            await Ok(c, new { folder = Store.Current.PicturesPath, cloud, items });
        });
        app.MapGet("/api/pictures/{id}/thumb", async (HttpContext c, string id) =>
        {
            if (await Picture(c, id) is not { } path) return;
            if (await Pictures.Thumb(path) is not { } jpeg)
            {
                await Fail(c, 404, "Windows has no small picture of that file.");
                return;
            }
            c.Response.ContentType = "image/jpeg";
            c.Response.ContentLength = jpeg.Length;
            await c.Response.Body.WriteAsync(jpeg, c.RequestAborted);
        });
        app.MapGet("/api/pictures/{id}/file", async (HttpContext c, string id) =>
        {
            if (await Picture(c, id) is not { } path) return;
            await Results.File(path, "application/octet-stream", enableRangeProcessing: true).ExecuteAsync(c);
        });
        app.MapDelete("/api/pictures/{id}", async (HttpContext c, string id) =>
        {
            if (await Picture(c, id) is not { } path) return;
            if (!await Task.Run(() => Bin.Put(path, "Pictures", "Removed on " + Caller(c).Name)))
            {
                await Fail(c, 423, "The file is open in another program on the PC.");
                return;
            }
            Pictures.Forget();
            await Ok(c, new { ok = true });
        });
    }

    private sealed record PhotosBody(List<PhonePhotos.Photo>? Photos);
    private sealed record ErrorBody(string? Error);

    /// <summary>Whether phones may see this PC's pictures; when not, the phone was told.</summary>
    private static async Task<bool> Shared(HttpContext c)
    {
        if (Store.Current.SharePictures) return true;
        await Fail(c, 403, "The PC isn't showing its pictures: turn on \"Show this PC's pictures on the phone\" in SyncDeck's Settings there.");
        return false;
    }

    private static async Task<string?> Picture(HttpContext c, string id)
    {
        if (!await Shared(c)) return null;
        if (await Task.Run(() => Pictures.Find(id)) is { } path) return path;
        await Fail(c, 404, "That picture isn't on the PC any more.");
        return null;
    }

    private static object Info() => new
    {
        app = "SyncDeck",
        api = 1,
        pc = Environment.MachineName,
        version = typeof(Server).Assembly.GetName().Version?.ToString(3),
        port = Protocol.Port,
        fingerprint = Fingerprint()
    };

    private static string? Fingerprint()
    {
        try { return Certificate.Fingerprint(); }
        catch { return null; }
    }

    private sealed record PairBody(string? Device, string? Secret, string? Code);

    private static async Task Pair(HttpContext c)
    {
        if (await Body<PairBody>(c) is not { } body)
        {
            await Fail(c, 400, "Send the phone's name and the code.");
            return;
        }
        var (token, error) = Pairing.TryPair(body.Device, body.Secret, body.Code);
        if (token is null) await Fail(c, 401, error ?? "Pairing failed.");
        else await Ok(c, new { token, pc = Environment.MachineName });
    }

    // ---------- the state the phone follows ----------

    public sealed record FolderView(string Id, string Name, string Direction, bool MirrorDeletes, string Kind, string? Owner, string Rev, string PcPath);
    public sealed record WaitingView(string Id, string Name, long Size);
    public sealed record ClipView(string Id, string Text, string From, long At);
    public sealed record StateView(string Rev, string Pc, string? Version, bool Paused, bool ShareClipboard,
                                   List<FolderView> Folders, ClipView? Clip, List<WaitingView> Waiting,
                                   bool Notifications, bool Calls, bool OngoingCalls, bool RecentCalls, List<Mirror.Command> Commands);

    /// <summary>What the phone needs to know now; its revision is a hash of all of it.</summary>
    public static StateView State(string phoneId)
    {
        var s = Store.Current;
        var folders = Folders.All()
            .Where(f => f.Owner is null || f.Owner == phoneId)
            .Select(f => new FolderView(f.Id, f.Name, f.Direction, f.MirrorDeletes, f.Kind, f.Owner, Folders.Revision(f.Id).ToString("x"), f.Path))
            .ToList();
        var clip = s.ShareClipboard && Clip.Current is { } cur
            ? new ClipView(cur.Id, cur.Text, cur.From, Tree.Ms(cur.AtUtc))
            : null;
        var waiting = Transfers.Waiting().Select(t => new WaitingView(t.Id, t.Name, t.Size)).ToList();
        var notes = s.ShowPhoneNotifications && Toasts.Ready;
        var calls = s.ShowPhoneCalls && Toasts.Ready;
        var commands = Mirror.For(phoneId);
        var key = new StringBuilder();
        key.Append(s.Paused).Append('|').Append(s.ShareClipboard).Append('|').Append(clip?.Id).Append('|').Append(notes).Append(calls).Append('|');
        foreach (var cmd in commands) key.Append(cmd.Id).Append(',');
        key.Append('|');
        foreach (var f in folders) key.Append(f.Id).Append(f.Name).Append(f.Direction).Append(f.MirrorDeletes).Append(f.Rev).Append(';');
        foreach (var w in waiting) key.Append(w.Id).Append(',');
        var rev = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key.ToString())))[..16].ToLowerInvariant();
        return new StateView(rev, Environment.MachineName, typeof(Server).Assembly.GetName().Version?.ToString(3), s.Paused, s.ShareClipboard, folders, clip, waiting,
                             notes, calls, OngoingCalls: calls, RecentCalls: calls, commands);
    }

    private async Task StateAsync(HttpContext c)
    {
        var phone = Caller(c);
        var wait = c.Request.Query["wait"].ToString();
        using var asking = Status.Asking(phone.Id, c.Request.Query["battery"].ToString(), c.Request.Query["charging"].ToString());
        var changed = Hub.Next;   // (taken before looking: a change in between still wakes this)
        var now = State(phone.Id);
        if (wait.Length > 0 && wait == now.Rev)
        {
            var until = DateTime.UtcNow + LongPoll;
            using var gone = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, c.RequestAborted);
            while (DateTime.UtcNow < until)
            {
                var left = until - DateTime.UtcNow;
                if (left <= TimeSpan.Zero) break;
                try { await Task.WhenAny(changed, Task.Delay(left, gone.Token)); }
                catch (OperationCanceledException) { }
                if (gone.IsCancellationRequested)
                {
                    // SyncDeck closing: cut the connection (an empty "OK" would look like an answer to the phone)
                    if (_stop.IsCancellationRequested) c.Abort();
                    return;
                }
                if (Phones.Find(Protocol.BearerToken(c.Request.Headers.Authorization)) is null)
                {
                    await Fail(c, 401, "This phone isn't paired with SyncDeck on this PC.");
                    return;
                }
                changed = Hub.Next;
                now = State(phone.Id);
                if (now.Rev != wait) break;
            }
        }
        await Ok(c, now);
    }

    // ---------- folders ----------

    private sealed record NewFolderBody(string? Name, string? Direction, string? Kind, bool? MirrorDeletes);
    private sealed record ChangeFolderBody(string? Direction, bool? MirrorDeletes, string? Name);

    private static async Task NewFolder(HttpContext c)
    {
        var phone = Caller(c);
        if (await Body<NewFolderBody>(c) is not { } body)
        {
            await Fail(c, 400, "Name the folder.");
            return;
        }
        var camera = body.Kind == "camera";
        if (camera && Folders.All().FirstOrDefault(f => f.Kind == "camera" && f.Owner == phone.Id) is { } existing)
        {
            await Ok(c, new { id = existing.Id });
            return;
        }
        var name = camera ? "Camera (" + phone.Name + ")" : (body.Name ?? "").Trim();
        var safe = string.Concat(name.Select(ch => Tree.ValidName(ch.ToString()) || ch == ' ' ? ch : '-')).Trim().TrimEnd('.');
        if (safe.Length == 0)
        {
            await Fail(c, 400, "Name the folder.");
            return;
        }
        var parent = camera ? Store.Current.CameraPath : Store.Current.PhoneFoldersPath;
        var path = camera ? Path.Combine(parent, Protocol.CleanDeviceName(phone.Name).Replace(':', '-')) : Tree.FreeName(Path.Combine(parent, safe));
        try
        {
            var f = Folders.Add(name, path, camera ? Direction.ToPc : body.Direction ?? Direction.Both, body.MirrorDeletes ?? false,
                                camera ? "camera" : "", camera ? phone.Id : null);
            await Ok(c, new { id = f.Id });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            await Fail(c, 500, "The PC couldn't make the folder: " + e.Message);
        }
    }

    private static async Task ChangeFolder(HttpContext c, string id)
    {
        if (Folders.Get(id) is null)
        {
            await Fail(c, 404, "That folder isn't synced on the PC any more.");
            return;
        }
        if (await Body<ChangeFolderBody>(c) is not { } body)
        {
            await Fail(c, 400, "Nothing to change.");
            return;
        }
        Folders.Update(id, f =>
        {
            if (body.Direction is not null && f.Kind != "camera") f.Direction = body.Direction;
            if (body.MirrorDeletes is { } m) f.MirrorDeletes = m;
            if (!string.IsNullOrWhiteSpace(body.Name) && f.Kind != "camera") f.Name = body.Name;
        });
        await Ok(c, new { ok = true });
    }

    private static async Task ListFolder(HttpContext c, string id)
    {
        if (Folders.Get(id) is not { } f)
        {
            await Fail(c, 404, "That folder isn't synced on the PC any more.");
            return;
        }
        var there = Directory.Exists(f.Path);
        Folders.Found(id, there);
        if (!there)
        {
            await Fail(c, 409, Missing(f));
            return;
        }
        var rev = Folders.Revision(id).ToString("x");
        var unread = new List<string>();
        var entries = await Task.Run(() => Tree.List(f.Path, unread));
        if (unread.Contains(""))
        {
            await Fail(c, 423, $"The PC couldn't read the folder {f.Path}.");
            return;
        }
        await Ok(c, new { rev, path = f.Path, entries, unread });
    }

    private static string Missing(SyncFolder f) => $"The folder {f.Path} isn't there on the PC (was it moved, or is its drive unplugged?).";

    /// <summary>The folder and the PC path of ?p=, or an answer already sent.</summary>
    private static async Task<(SyncFolder F, string Full, string Rel)?> Target(HttpContext c, string id)
    {
        if (Folders.Get(id) is not { } f)
        {
            await Fail(c, 404, "That folder isn't synced on the PC any more.");
            return null;
        }
        // (a file saved now would make the folder again, nearly empty: the next sync would take the rest as removed)
        if (!Directory.Exists(f.Path))
        {
            await Fail(c, 409, Missing(f));
            return null;
        }
        var rel = c.Request.Query["p"].ToString();
        if (Tree.Resolve(f.Path, rel) is not { } full)
        {
            await Fail(c, 422, "Windows can't hold that name.");
            return null;
        }
        return (f, full, rel);
    }

    private static async Task GetFile(HttpContext c, string id)
    {
        if (await Target(c, id) is not { } t) return;
        var info = new FileInfo(t.Full);
        if (!info.Exists)
        {
            await Fail(c, 404, "That file isn't there any more.");
            return;
        }
        c.Response.Headers["X-Mtime"] = Tree.Ms(info.LastWriteTimeUtc).ToString();
        await Results.File(t.Full, "application/octet-stream", enableRangeProcessing: true).ExecuteAsync(c);
    }

    private static async Task HashFile(HttpContext c, string id)
    {
        if (await Target(c, id) is not { } t) return;
        if (!File.Exists(t.Full))
        {
            await Fail(c, 404, "That file isn't there any more.");
            return;
        }
        try
        {
            await using var input = new FileStream(t.Full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, useAsync: true);
            var hash = await SHA256.HashDataAsync(input, c.RequestAborted);
            await Ok(c, new { sha256 = Convert.ToHexString(hash).ToLowerInvariant() });
        }
        catch (IOException e)
        {
            await Fail(c, 423, "The PC couldn't read the file: " + e.Message);
        }
    }

    private static async Task PutFile(HttpContext c, string id)
    {
        var phone = Caller(c);
        if (await Target(c, id) is not { } t) return;
        if (!t.F.PhoneMayWrite)
        {
            await Fail(c, 403, "This folder only goes from the PC to the phone.");
            return;
        }
        var expect = c.Request.Query["expect"].ToString();
        long.TryParse(c.Request.Query["m"], out var mtime);
        var length = c.Request.ContentLength;
        var dir = Path.GetDirectoryName(t.Full)!;
        string temp;
        try
        {
            Directory.CreateDirectory(dir);
            temp = Path.Combine(dir, Tree.PartPrefix + Guid.NewGuid().ToString("N")[..10] + ".part");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            await Fail(c, 500, "The PC couldn't make the folder: " + e.Message);
            return;
        }

        try
        {
            // the file comes in next to where it goes, and only takes its place once it's all here
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
            {
                await c.Request.Body.CopyToAsync(output, 1 << 16, c.RequestAborted);
                if (length is { } want && output.Length != want) throw new IOException("The file didn't arrive whole.");
            }

            await Writing.WaitAsync(c.RequestAborted);
            try
            {
                var now = Tree.State(t.Full);
                if (expect.Length > 0 && expect != "any" && expect != now)
                {
                    File.Delete(temp);
                    await Fail(c, 409, "The file changed on the PC in the meantime.");
                    return;
                }
                if (now != "none" && !Bin.Put(t.Full, t.F.Name, "Replaced by a copy from " + phone.Name))
                {
                    File.Delete(temp);
                    await Fail(c, 423, "The file is open in another program on the PC.");
                    return;
                }
                File.Move(temp, t.Full);
                if (mtime > 0) File.SetLastWriteTimeUtc(t.Full, Tree.FromMs(mtime));
            }
            finally { Writing.Release(); }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            try { File.Delete(temp); } catch { }
            if (c.RequestAborted.IsCancellationRequested) return;
            await Fail(c, 500, "The PC couldn't save the file: " + e.Message);
            return;
        }
        Folders.Touch(id);
        var info = new FileInfo(t.Full);
        await Ok(c, new { s = info.Length, m = Tree.Ms(info.LastWriteTimeUtc) });
    }

    private static async Task DeleteFile(HttpContext c, string id)
    {
        var phone = Caller(c);
        if (await Target(c, id) is not { } t) return;
        if (!t.F.PhoneMayRemove)
        {
            await Fail(c, 403, "Removing files on the phone doesn't remove them on the PC for this folder.");
            return;
        }
        var expect = c.Request.Query["expect"].ToString();
        await Writing.WaitAsync(c.RequestAborted);
        try
        {
            var now = Tree.State(t.Full);
            if (now == "none")
            {
                await Ok(c, new { ok = true });
                return;
            }
            if (expect.Length > 0 && expect != "any" && expect != now)
            {
                await Fail(c, 409, "The file changed on the PC in the meantime.");
                return;
            }
            if (!Bin.Put(t.Full, t.F.Name, "Removed on " + phone.Name))
            {
                await Fail(c, 423, "The file is open in another program on the PC.");
                return;
            }
            Tree.PruneEmpty(t.F.Path, Path.GetDirectoryName(t.Full));
        }
        finally { Writing.Release(); }
        Folders.Touch(id);
        await Ok(c, new { ok = true });
    }

    private static async Task Report(HttpContext c, string id)
    {
        var phone = Caller(c);
        if (await Body<SyncReport>(c) is not { } r)
        {
            await Fail(c, 400, "Nothing to report.");
            return;
        }
        r.Phone = phone.Name;
        r.AtUtc = DateTime.UtcNow;
        r.Error = r.Error is { Length: > 300 } e ? e[..300] : r.Error;
        Folders.Report(id, phone.Id, r);
        await Ok(c, new { ok = true });
    }

    // ---------- quick send and the clipboard ----------

    private static readonly object Arrivals = new();
    private static readonly Dictionary<string, List<string>> Arrived = [];
    private static Timer? _arrivalNote;

    private static async Task ReceiveSent(HttpContext c)
    {
        var phone = Caller(c);
        var name = Path.GetFileName((c.Request.Query["name"].ToString()).Replace('/', '\\'));
        name = string.Concat(name.Select(ch => Array.IndexOf(Path.GetInvalidFileNameChars(), ch) >= 0 ? '_' : ch)).Trim().TrimEnd('.');
        if (name.Length == 0 || !Tree.ValidName(name)) name = "From " + Protocol.CleanDeviceName(phone.Name) + " " + DateTime.Now.ToString("yyyy-MM-dd HHmmss");
        var folder = Store.Current.ReceivedPath;
        string temp;
        try
        {
            Directory.CreateDirectory(folder);
            temp = Path.Combine(folder, Tree.PartPrefix + Guid.NewGuid().ToString("N")[..10] + ".part");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            await Fail(c, 500, "The PC couldn't make the folder for received files: " + e.Message);
            return;
        }
        string target;
        try
        {
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
            {
                await c.Request.Body.CopyToAsync(output, 1 << 16, c.RequestAborted);
                if (c.Request.ContentLength is { } want && output.Length != want) throw new IOException("The file didn't arrive whole.");
            }
            lock (Arrivals)
            {
                target = Tree.FreeName(Path.Combine(folder, name));
                File.Move(temp, target);
            }
            if (long.TryParse(c.Request.Query["m"], out var m) && m > 0) File.SetLastWriteTimeUtc(target, Tree.FromMs(m));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            try { File.Delete(temp); } catch { }
            if (!c.RequestAborted.IsCancellationRequested) await Fail(c, 500, "The PC couldn't save the file: " + e.Message);
            return;
        }
        Transfers.Received(target, phone.Name);
        NoteArrival(phone.Name, target);
        await Ok(c, new { ok = true, name = Path.GetFileName(target) });
    }

    /// <summary>Several files shared at once make one note, once they've all come (3 s quiet).</summary>
    private static void NoteArrival(string phone, string path)
    {
        lock (Arrivals)
        {
            if (!Arrived.TryGetValue(phone, out var list)) Arrived[phone] = list = [];
            list.Add(path);
            _arrivalNote ??= new Timer(_ =>
            {
                Dictionary<string, List<string>> batch;
                lock (Arrivals)
                {
                    batch = new(Arrived);
                    Arrived.Clear();
                }
                foreach (var (who, files) in batch) Received?.Invoke(who, files);
            });
            _arrivalNote.Change(3000, Timeout.Infinite);
        }
    }

    private static readonly Dictionary<string, List<string>> Fetched = [];
    private static Timer? _deliveryNote;

    /// <summary>Like <see cref="NoteArrival"/>: the files a phone fetches in one go make one note.</summary>
    private static void NoteDelivery(string phone, string path)
    {
        lock (Arrivals)
        {
            if (!Fetched.TryGetValue(phone, out var list)) Fetched[phone] = list = [];
            list.Add(path);
            _deliveryNote ??= new Timer(_ =>
            {
                Dictionary<string, List<string>> batch;
                lock (Arrivals)
                {
                    batch = new(Fetched);
                    Fetched.Clear();
                }
                foreach (var (who, files) in batch) Delivered?.Invoke(who, files);
            });
            _deliveryNote.Change(3000, Timeout.Infinite);
        }
    }

    private sealed record ClipBody(string? Text);

    private static async Task ClipFromPhone(HttpContext c)
    {
        var phone = Caller(c);
        if (await Body<ClipBody>(c) is not { Text: { Length: > 0 } text } || text.Length > Clip.MaxLength)
        {
            await Fail(c, 400, "No text to copy.");
            return;
        }
        Clip.FromPhone(text, phone.Name);
        ClipboardText?.Invoke(text);
        await Ok(c, new { ok = true });
    }

    // ---------- the phone's notifications ----------

    private sealed record KeyBody(string? Key);
    private sealed record IdsBody(List<string>? Ids, List<string>? Failed);
    private sealed record CallsBody(List<Status.Past>? Calls);
    private sealed record ContactsBody(List<Contacts.Contact>? Contacts);

    private static async Task NotifyFromPhone(HttpContext c)
    {
        var phone = Caller(c);
        if (await Body<Mirror.Note>(c) is not { } note)
        {
            await Fail(c, 400, "That isn't a notification.");
            return;
        }
        Mirror.Post(phone, note);
        await Ok(c, new { ok = true, shown = Store.Current.ShowPhoneNotifications && Toasts.Ready });
    }

    // ---------- "where is SyncDeck?" ----------

    private async Task DiscoveryLoopAsync(UdpClient udp)
    {
        var answer = JsonSerializer.SerializeToUtf8Bytes(Info(), Json);
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                var received = await udp.ReceiveAsync(_stop.Token);
                if (!Protocol.IsHomeNetwork(received.RemoteEndPoint.Address)) continue;
                if (Encoding.ASCII.GetString(received.Buffer) != Protocol.DiscoverMessage) continue;
                await udp.SendAsync(answer, received.RemoteEndPoint, _stop.Token);
            }
            catch (Exception) when (_stop.IsCancellationRequested) { return; }
            catch (SocketException) { }
        }
    }
}
