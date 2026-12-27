using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using Microsoft.Win32;
using SyncDeck.Phone;
using SyncDeck.Services;
using WinNotes = global::Windows.UI.Notifications;
using WinXml = global::Windows.Data.Xml.Dom;

namespace SyncDeck;

/// <summary>
/// The phone's notifications as Windows notifications: the app's icon (or the contact's picture), its buttons and a reply box.
/// Closing one here dismisses it on the phone; a button or a reply is done on the phone. SyncDeck registers its own app id
/// for this (HKCU\Software\Classes\AppUserModelId), so the notifications say "SyncDeck" without an installer.
/// </summary>
internal static class Toasts
{
    private const string Group = "phone";
    private static string Aumid => App.IsTestCopy ? "Athathin.SyncDeck.Test" : "Athathin.SyncDeck";

    private static readonly object Gate = new();
    private static WinNotes.ToastNotifier? _notifier;
    /// <summary>The notifications shown (by tag), kept so their events stay wired.</summary>
    private static readonly Dictionary<string, (WinNotes.ToastNotification Toast, string Phone, string Key, Mirror.Note Note)> Shown = [];

    public static bool Ready => _notifier is not null;

    /// <summary>The send arrow next to the reply box (a button with a picture sits beside the box, and Enter presses it).</summary>
    private static string? _sendIcon;

    public static void Start()
    {
        try
        {
            Register();
            _sendIcon = SendIcon();
            SetCurrentProcessExplicitAppUserModelID(Aumid);
            _notifier = WinNotes.ToastNotificationManager.CreateToastNotifier(Aumid);
            ClearAll();   // what's left from the last run can't be answered any more
            Mirror.ForgetImages();
            Mirror.Posted += Show;
            Mirror.Removed += (phone, key) => Remove(Mirror.Tag(phone, key));
            Mirror.Cleared += phone =>
            {
                List<string> tags;
                lock (Gate) tags = Shown.Where(s => s.Value.Phone == phone).Select(s => s.Key).ToList();
                foreach (var t in tags) Remove(t);
            };
        }
        catch (Exception e)
        {
            _notifier = null;
            Log.Write(e, "Notifications");
        }
    }

    /// <summary>Takes SyncDeck's phone notifications out of Windows' notification list (at exit, and at start).</summary>
    public static void ClearAll()
    {
        lock (Gate) Shown.Clear();
        try { WinNotes.ToastNotificationManager.History.Clear(Aumid); }
        catch (Exception e) { Log.Write(e, "Notifications"); }
    }

    /// <summary>The app id's name and icon, as Windows shows them on each notification.</summary>
    private static void Register()
    {
        var icon = Path.Combine(Paths.Data, "notification-icon.png");
        if (!File.Exists(icon))
        {
            using var source = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Assets/icon-256.png"))!.Stream;
            using var target = File.Create(icon);
            source.CopyTo(target);
        }
        using var key = Registry.CurrentUser.CreateSubKey(@"Software\Classes\AppUserModelId\" + Aumid);
        key.SetValue("DisplayName", App.IsTestCopy ? "SyncDeck (test)" : "SyncDeck");
        key.SetValue("IconUri", icon);
        key.SetValue("IconBackgroundColor", "FF2F80ED");
        key.SetValue("ShowInSettings", 1, RegistryValueKind.DWord);
    }

    /// <summary>Draws the send arrow (SyncDeck's blue, readable on light and dark notifications) once per start.</summary>
    private static string? SendIcon()
    {
        try
        {
            var path = Path.Combine(Paths.Data, "notification-send.png");
            var visual = new System.Windows.Media.DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                var plane = System.Windows.Media.Geometry.Parse("M 6,8 L 58,32 L 6,56 L 12,35 L 36,32 L 12,29 Z");
                dc.DrawGeometry(new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x2F, 0x80, 0xED)), null, plane);
            }
            var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(64, 64, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            bitmap.Render(visual);
            var png = new System.Windows.Media.Imaging.PngBitmapEncoder();
            png.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
            using (var file = File.Create(path)) png.Save(file);
            return path;
        }
        catch (Exception e)
        {
            Log.Write(e, "Send icon");
            return null;
        }
    }

    /// <summary>
    /// SyncDeck's own note (files arrived, files delivered...) as a Windows notification; a click runs <paramref name="click"/>
    /// on the UI thread. False when notifications can't be shown here (the caller falls back to the tray balloon).
    /// </summary>
    public static bool Plain(string title, string text, Action? click)
    {
        if (_notifier is null) return false;
        try
        {
            var e = System.Security.SecurityElement.Escape;
            var doc = new WinXml.XmlDocument();
            doc.LoadXml($"<toast><visual><binding template=\"ToastGeneric\"><text>{e(title)}</text><text>{e(text)}</text></binding></visual></toast>");
            var toast = new WinNotes.ToastNotification(doc) { Group = "syncdeck", Tag = Guid.NewGuid().ToString("N")[..16] };
            if (click is not null)
                toast.Activated += (_, _) => System.Windows.Application.Current?.Dispatcher.BeginInvoke(click);
            _notifier.Show(toast);
            return true;
        }
        catch (Exception x)
        {
            Log.Write(x, "Notification");
            return false;
        }
    }

    private static void Show(string phoneId, string phoneName, Mirror.Note n)
    {
        if (_notifier is null) return;
        var tag = Mirror.Tag(phoneId, n.Key);
        if (n.Call is { Ongoing: true })
        {
            Remove(tag);   // picked up: it doesn't ring any more
            return;
        }
        try
        {
            var picture = Mirror.SaveImage(n.Picture, tag) ?? Mirror.SaveImage(n.Icon, "app-" + Mirror.Tag("", n.App));
            var doc = new WinXml.XmlDocument();
            doc.LoadXml(Xml(n, phoneName, picture, round: n.Picture is not null && picture is not null, _sendIcon, tag));
            n = n with { Icon = null, Picture = null };   // they are files now; the rest is kept for as long as it's shown
            var toast = new WinNotes.ToastNotification(doc)
            {
                Tag = tag,
                Group = Group,
                // a changed notification that shouldn't ring again (only alert once, or your own reply) goes straight to the list
                SuppressPopup = !n.Alert,
                ExpiresOnReboot = true
            };
            toast.Activated += (_, args) => Activated(phoneId, n, args as WinNotes.ToastActivatedEventArgs);
            toast.Dismissed += (_, args) =>
            {
                if (args.Reason != WinNotes.ToastDismissalReason.UserCanceled) return;   // timed out: it stays in the list
                Forget(tag, toast);
                if (n.Call is null) Mirror.Queue(phoneId, Mirror.Do.Dismiss, n.Key);   // closing a ringing call here just stops the note
            };
            lock (Gate)
            {
                Shown[tag] = (toast, phoneId, n.Key, n);
                if (Shown.Count > 300) Prune();
            }
            _notifier.Show(toast);
        }
        catch (Exception e) { Log.Write(e, "Notification"); }
    }

    private static void Activated(string phoneId, Mirror.Note n, WinNotes.ToastActivatedEventArgs? args)
    {
        if (args is null) return;
        var tag = Mirror.Tag(phoneId, n.Key);
        var a = Arguments(args.Arguments);
        if (n.Call is not null && a.TryGetValue("act", out var callAct))
        {
            if (callAct is Mirror.Do.Answer or Mirror.Do.Decline) Mirror.Queue(phoneId, callAct, n.Key);
            else if (callAct == Mirror.Do.Text && args.UserInput.TryGetValue("message", out var m) && m is string message && !string.IsNullOrWhiteSpace(message))
                Mirror.Queue(phoneId, Mirror.Do.Text, n.Key, -1, message.Trim());
            else return;
            Remove(tag);
            return;
        }
        if (!a.TryGetValue("act", out var act) || !a.TryGetValue("i", out var iText) || !int.TryParse(iText, out var i)) return;   // a click on the text
        if (act == Mirror.Do.Reply)
        {
            var text = args.UserInput.TryGetValue("reply", out var value) ? value as string : null;
            if (string.IsNullOrWhiteSpace(text)) return;
            Mirror.Queue(phoneId, Mirror.Do.Reply, n.Key, i, text.Trim());
        }
        else if (act == Mirror.Do.Action)
        {
            Mirror.Queue(phoneId, Mirror.Do.Action, n.Key, i);
        }
        lock (Gate) Shown.Remove(tag);
    }

    /// <summary>
    /// A reply another program on this PC took (BarDeck shows these notifications too): <paramref name="tag"/> as the
    /// notification's own "launch" says it. False when there is nothing (any more) to reply to.
    /// </summary>
    public static bool Reply(string tag, string text) => Ask(tag, a => a.Reply, text);

    /// <summary>The same for a button that wants no text: <paramref name="button"/> is the "i" of its arguments.</summary>
    public static bool Press(string tag, int button) => Ask(tag, a => !a.Reply && a.I == button, null);

    private static bool Ask(string tag, Func<Mirror.NoteAction, bool> which, string? text)
    {
        (WinNotes.ToastNotification Toast, string Phone, string Key, Mirror.Note Note) shown;
        lock (Gate)
        {
            if (!Shown.TryGetValue(tag, out shown)) return false;
        }
        if (shown.Note.Actions?.FirstOrDefault(which) is not { } action || Status.Connected != shown.Phone) return false;
        Mirror.Queue(shown.Phone, text is null ? Mirror.Do.Action : Mirror.Do.Reply, shown.Key, action.I, text);
        Remove(tag);
        return true;
    }

    /// <summary>Lets go of notifications Windows no longer lists (cleared from the list, or timed out of it). Under the lock.</summary>
    private static void Prune()
    {
        try
        {
            var live = WinNotes.ToastNotificationManager.History.GetHistory(Aumid).Select(t => t.Tag).ToHashSet();
            foreach (var gone in Shown.Keys.Where(t => !live.Contains(t)).ToList()) Shown.Remove(gone);
        }
        catch (Exception e) { Log.Write(e, "Notifications"); }
    }

    private static void Forget(string tag, WinNotes.ToastNotification toast)
    {
        lock (Gate)
        {
            if (Shown.TryGetValue(tag, out var s) && ReferenceEquals(s.Toast, toast)) Shown.Remove(tag);
        }
    }

    private static void Remove(string tag)
    {
        lock (Gate) Shown.Remove(tag);
        try { WinNotes.ToastNotificationManager.History.Remove(tag, Group, Aumid); }
        catch (Exception e) { Log.Write(e, "Notification"); }
    }

    /// <summary>"act=reply&amp;i=2" → { act: reply, i: 2 }.</summary>
    public static Dictionary<string, string> Arguments(string? text)
    {
        var result = new Dictionary<string, string>();
        foreach (var part in (text ?? "").Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            if (eq > 0) result[Uri.UnescapeDataString(part[..eq])] = Uri.UnescapeDataString(part[(eq + 1)..]);
        }
        return result;
    }

    /// <summary>
    /// The notification's XML: title, text, "App · Phone", the picture, buttons, and a reply box when one button takes a reply.
    /// Its "launch" also tells other programs that show it what can be done: t (for --reply and --press), reply=1, missed=1, call=number.
    /// </summary>
    public static string Xml(Mirror.Note n, string phoneName, string? picture, bool round, string? sendIcon = null, string? tag = null)
    {
        if (n.Call is { } call) return CallXml(n, call, phoneName, picture, sendIcon);
        var x = new StringBuilder();
        var launch = "act=open";
        if (tag is not null) launch += "&t=" + tag + (n.Actions?.Any(a => a.Reply) == true ? "&reply=1" : "");
        if (n.Missed) launch += "&missed=1" + (n.Number is null ? "" : "&call=" + Uri.EscapeDataString(n.Number));
        x.Append("<toast launch=\"").Append(E(launch)).Append('"');
        if (n.When > 0) x.Append(" displayTimestamp=\"").Append(DateTimeOffset.FromUnixTimeMilliseconds(n.When).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ")).Append('"');
        x.Append("><visual><binding template=\"ToastGeneric\">");
        x.Append("<text hint-maxLines=\"1\">").Append(E(n.Title ?? n.AppName)).Append("</text>");
        if (n.Text is not null) x.Append("<text>").Append(E(n.Text)).Append("</text>");
        x.Append("<text placement=\"attribution\">").Append(E(n.AppName + " · " + phoneName)).Append("</text>");
        if (picture is not null)
            x.Append("<image placement=\"appLogoOverride\"").Append(round ? " hint-crop=\"circle\"" : "")
             .Append(" src=\"").Append(FileUri(picture)).Append("\"/>");
        x.Append("</binding></visual>");
        var actions = n.Actions ?? [];
        if (actions.Count > 0)
        {
            x.Append("<actions>");
            if (actions.FirstOrDefault(a => a.Reply) is { } reply)
                x.Append("<input id=\"reply\" type=\"text\" placeHolderContent=\"").Append(E(reply.Title)).Append("\"/>");
            foreach (var a in actions)
            {
                x.Append("<action content=\"").Append(E(a.Reply ? "Send" : a.Title)).Append("\" arguments=\"")
                 .Append(E((a.Reply ? "act=reply" : "act=action") + "&i=" + a.I)).Append('"');
                if (a.Reply) x.Append(" hint-inputId=\"reply\"");
                if (a.Reply && sendIcon is not null) x.Append(" imageUri=\"").Append(FileUri(sendIcon)).Append('"');
                x.Append(" activationType=\"foreground\"/>");
            }
            x.Append("</actions>");
        }
        if (!n.Alert) x.Append("<audio silent=\"true\"/>");
        x.Append("</toast>");
        return x.ToString();
    }

    /// <summary>
    /// A phone ringing: Windows' incoming-call look (stays up and rings until the phone stops ringing), the caller and number,
    /// Answer and Decline, and a box to decline with a text message when the phone can send one.
    /// </summary>
    private static string CallXml(Mirror.Note n, Mirror.Call call, string phoneName, string? picture, string? sendIcon)
    {
        var who = n.Title ?? call.Number ?? "Unknown caller";
        var x = new StringBuilder();
        x.Append("<toast scenario=\"incomingCall\" useButtonStyle=\"true\" launch=\"act=open\"><visual><binding template=\"ToastGeneric\">");
        x.Append("<text hint-maxLines=\"1\">").Append(E(who)).Append("</text>");
        var line = call.Number is { } number && number != who ? "Calling your phone · " + number : "Calling your phone";
        x.Append("<text>").Append(E(line)).Append("</text>");
        x.Append("<text placement=\"attribution\">").Append(E(n.AppName + " · " + phoneName)).Append("</text>");
        if (picture is not null)
            x.Append("<image placement=\"appLogoOverride\" hint-crop=\"circle\" src=\"").Append(FileUri(picture)).Append("\"/>");
        x.Append("</binding></visual><actions>");
        if (call.CanText)
        {
            x.Append("<input id=\"message\" type=\"text\" placeHolderContent=\"Decline with a message\"/>");
            x.Append("<action content=\"Decline and send\" arguments=\"act=text\" hint-inputId=\"message\" activationType=\"foreground\"");
            if (sendIcon is not null) x.Append(" imageUri=\"").Append(FileUri(sendIcon)).Append('"');
            x.Append("/>");
        }
        if (call.CanAnswer) x.Append("<action content=\"Answer\" arguments=\"act=answer\" activationType=\"foreground\" hint-buttonStyle=\"Success\"/>");
        x.Append("<action content=\"Decline\" arguments=\"act=decline\" activationType=\"foreground\" hint-buttonStyle=\"Critical\"/>");
        x.Append("</actions><audio src=\"ms-winsoundevent:Notification.Looping.Call\" loop=\"true\"/></toast>");
        return x.ToString();
    }

    private static string E(string? s) => SecurityElement.Escape(s ?? "") ?? "";

    /// <summary>A file as the notification XML wants it: file:///C:/… (escaped).</summary>
    private static string FileUri(string path) => E(new Uri(path).AbsoluteUri);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void SetCurrentProcessExplicitAppUserModelID(string appId);
}
