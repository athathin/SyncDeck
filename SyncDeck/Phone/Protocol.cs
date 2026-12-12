using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace SyncDeck.Phone;

/// <summary>
/// The pure parts of the phone connection: which addresses count as the home network, tokens, the pairing link and reading a
/// request. No sockets and no windows, so they can be tested.
/// </summary>
internal static class Protocol
{
    /// <summary>The port SyncDeck answers on: TCP (TLS) for the app, UDP for "where is SyncDeck?".</summary>
    public static readonly int Port =
        int.TryParse(Environment.GetEnvironmentVariable("SYNCDECK_PORT"), out var p) && p is > 1024 and < 65536 ? p : 47860;   // tests use another

    /// <summary>What the app broadcasts (UDP) to find SyncDeck on the network; SyncDeck answers with its info.</summary>
    public const string DiscoverMessage = "SyncDeck-Discover-1";

    /// <summary>
    /// True for addresses of the home network: loopback, the private ranges (10.x, 172.16–31.x, 192.168.x), link-local,
    /// 100.64/10 (carrier / VPN networks like Tailscale) and IPv6's local ranges. Anything from the internet is refused.
    /// </summary>
    public static bool IsHomeNetwork(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address)) return true;

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            return b[0] == 10
                || (b[0] == 172 && b[1] is >= 16 and <= 31)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 169 && b[1] == 254)
                || (b[0] == 100 && b[1] is >= 64 and <= 127);
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var b = address.GetAddressBytes();
            return address.IsIPv6LinkLocal || (b[0] & 0xFE) == 0xFC;
        }

        return false;
    }

    /// <summary>The Host header names this PC by an address or a plain name, never a web domain (stops DNS rebinding).</summary>
    public static bool IsAcceptableHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        host = host.Trim();

        if (host.StartsWith('['))
        {
            var end = host.IndexOf(']');
            return end > 1 && IPAddress.TryParse(host[1..end], out _);
        }

        var colon = host.LastIndexOf(':');
        if (colon >= 0) host = host[..colon];

        if (IPAddress.TryParse(host, out _)) return true;
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return true;
        if (host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)) host = host[..^".local".Length];
        return host.Length is > 0 and <= 63 && host.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');
    }

    public static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();

    public static string NewSecret() => Base64Url(RandomNumberGenerator.GetBytes(18));

    /// <summary>Six random digits (the code typed on the phone when the QR code can't be scanned).</summary>
    public static string NewCode() => RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");

    public static string HashToken(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    /// <summary>Compares two secrets in constant time.</summary>
    public static bool SameSecret(string? a, string? b) =>
        a is not null && b is not null &&
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    /// <summary>
    /// What the pairing QR code holds: syncdeck://pair?v=1&amp;pc=…&amp;hosts=192.168.1.20,10.0.0.5&amp;port=47860&amp;fp=…&amp;s=…
    /// fp = the certificate's SHA-256 fingerprint (the app trusts only that certificate from then on), s = the one-time secret.
    /// </summary>
    public static string PairingLink(string pc, IEnumerable<string> hosts, int port, string fingerprint, string secret) =>
        "syncdeck://pair?v=1" +
        "&pc=" + Uri.EscapeDataString(pc) +
        "&hosts=" + Uri.EscapeDataString(string.Join(",", hosts)) +
        "&port=" + port +
        "&fp=" + fingerprint +
        "&s=" + secret;

    public static string Base64Url(byte[] data) => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>A device's name as shown here: trimmed, at most 40 characters, no control characters.</summary>
    public static string CleanDeviceName(string? name)
    {
        var clean = new string((name ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (clean.Length > 40) clean = clean[..40].TrimEnd();
        return clean.Length == 0 ? "Unknown device" : clean;
    }

    /// <summary>The token sent as "Authorization: Bearer …", or null.</summary>
    public static string? BearerToken(string? value)
    {
        const string prefix = "Bearer ";
        return value is not null && value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && value.Length > prefix.Length
            ? value[prefix.Length..].Trim()
            : null;
    }
}
