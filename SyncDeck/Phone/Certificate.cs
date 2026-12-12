using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace SyncDeck.Phone;

/// <summary>
/// SyncDeck's own certificate for the encrypted connection with the phone. Made once and kept in the user's certificate store
/// (Current User › Personal). Nobody trusts it on its own: the phone learns its fingerprint from the pairing QR code and from then
/// on talks only to this certificate ("pinning").
/// </summary>
internal static class Certificate
{
    private const string Subject = "CN=SyncDeck";
    private static X509Certificate2? _cert;
    private static readonly object Gate = new();

    public static X509Certificate2 Get()
    {
        lock (Gate)
            return _cert ??= Find() ?? Create();
    }

    /// <summary>SHA-256 fingerprint, base64url (as the QR code carries it).</summary>
    public static string Fingerprint() => Protocol.Base64Url(SHA256.HashData(Get().RawData));

    private static X509Certificate2? Find()
    {
        try
        {
            using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
            store.Open(OpenFlags.ReadOnly);
            return store.Certificates
                .Find(X509FindType.FindBySubjectDistinguishedName, Subject, validOnly: false)
                .Where(c => c.HasPrivateKey && c.NotAfter > DateTime.Now.AddDays(30))
                .OrderByDescending(c => c.NotAfter)
                .FirstOrDefault();
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    private static X509Certificate2 Create()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest(Subject, key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], critical: false));

        using var made = request.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddYears(20));

        // Windows' TLS needs a saved key, not one that only lives in memory: through a PFX into the user's store
        var cert = X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pkcs12), null,
                                                    X509KeyStorageFlags.PersistKeySet | X509KeyStorageFlags.UserKeySet);
        cert.FriendlyName = "SyncDeck (encrypted connection with the phone app)";

        try
        {
            using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
            store.Open(OpenFlags.ReadWrite);
            store.Add(cert);
        }
        catch (CryptographicException)
        {
            // not saved: works until SyncDeck closes; phones would have to pair again after that
        }

        return cert;
    }
}
