namespace SyncDeck.Phone;

/// <summary>
/// Pairing a phone works only while the pairing window is open on the PC: it shows a QR code (with a long secret) and a
/// six-digit code for typing by hand. Five wrong codes and a new one is made; both stop working after five minutes.
/// </summary>
internal static class Pairing
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    private const int MaxFailures = 5;

    private static readonly object Gate = new();
    private static string? _secret;
    private static string? _code;
    private static DateTime _untilUtc;
    private static int _failures;

    /// <summary>A phone paired (its name). Raised on a server thread.</summary>
    public static event Action<string>? Paired;

    /// <summary>The code was used up by wrong guesses and replaced. Raised on a server thread.</summary>
    public static event Action? CodeChanged;

    public static (string Secret, string Code, DateTime UntilUtc) Start()
    {
        lock (Gate)
        {
            _secret = Protocol.NewSecret();
            _code = Protocol.NewCode();
            _untilUtc = DateTime.UtcNow + Lifetime;
            _failures = 0;
            return (_secret, _code, _untilUtc);
        }
    }

    public static (string Secret, string Code)? Current
    {
        get
        {
            lock (Gate)
                return _secret is not null && _code is not null && DateTime.UtcNow < _untilUtc ? (_secret, _code) : null;
        }
    }

    public static void Stop()
    {
        lock (Gate)
        {
            _secret = null;
            _code = null;
        }
    }

    /// <summary>Checks the secret (QR) or code (typed). On success pairing ends and the phone's new token is returned.</summary>
    public static (string? Token, string? Error) TryPair(string? deviceName, string? secret, string? code)
    {
        bool replaced = false;
        string? token = null;
        string? error = null;
        var name = Protocol.CleanDeviceName(deviceName);

        lock (Gate)
        {
            if (_secret is null || _code is null || DateTime.UtcNow >= _untilUtc)
                error = "Pairing isn't open on the PC. In SyncDeck on the PC: Settings › Phone › Pair a phone.";
            else if (Protocol.SameSecret(secret, _secret) || Protocol.SameSecret(code, _code))
            {
                token = Phones.Add(name);
                _secret = null;
                _code = null;
            }
            else
            {
                error = "That code isn't right.";
                if (++_failures >= MaxFailures)
                {
                    _code = Protocol.NewCode();
                    _failures = 0;
                    replaced = true;
                    error = "Too many wrong codes: the PC shows a new one now.";
                }
            }
        }

        if (token is not null) Paired?.Invoke(name);
        if (replaced) CodeChanged?.Invoke();
        return (token, error);
    }
}
