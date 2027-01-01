using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace AirBridge.Core.Security;

/// <summary>
/// Per-device self-signed certificate (ECDSA P-256). It is used for mutual TLS on every transfer
/// connection; trust is established by the pairing code, not by a CA.
/// </summary>
public sealed class DeviceCertificate : IDisposable
{
    public X509Certificate2 Certificate { get; }
    public string Fingerprint { get; }

    private DeviceCertificate(X509Certificate2 cert)
    {
        Certificate = cert;
        Fingerprint = FingerprintOf(cert);
    }

    public static string FingerprintOf(X509Certificate cert) =>
        Convert.ToHexString(SHA256.HashData(cert.GetRawCertData())).ToLowerInvariant();

    public static DeviceCertificate LoadOrCreate(string deviceName)
    {
        AppPaths.EnsureUserDir();
        if (File.Exists(AppPaths.CertificateFile))
        {
            try
            {
                var pfx = Dpapi.Unprotect(File.ReadAllBytes(AppPaths.CertificateFile));
                var loaded = X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.Exportable);
                if (loaded.NotAfter > DateTime.Now.AddDays(30)) return new DeviceCertificate(loaded);
                loaded.Dispose();
            }
            catch { /* corrupt/unreadable - regenerate below */ }
        }

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest($"CN=AirBridge-{deviceName}", key, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection
        {
            new Oid("1.3.6.1.5.5.7.3.1"),   // server auth
            new Oid("1.3.6.1.5.5.7.3.2"),   // client auth
        }, false));
        using var selfSigned = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(10));
        byte[] pfxBytes = selfSigned.Export(X509ContentType.Pfx);
        File.WriteAllBytes(AppPaths.CertificateFile, Dpapi.Protect(pfxBytes));

        // Re-import: SChannel needs a cert whose private key is attached to a key container (not ephemeral).
        return new DeviceCertificate(X509CertificateLoader.LoadPkcs12(pfxBytes, null, X509KeyStorageFlags.Exportable));
    }

    public void Dispose() => Certificate.Dispose();
}

public static class PairingCode
{
    /// <summary>
    /// Six-digit short-authentication-string derived from BOTH certificates' fingerprints and both nonces.
    /// Both PCs compute it independently; a man-in-the-middle presents different certificates to each
    /// side, so the codes shown on the two screens would differ.
    /// </summary>
    public static string Compute(string fingerprintA, string fingerprintB, string nonceSender, string nonceReceiver)
    {
        var fps = new[] { fingerprintA, fingerprintB }.OrderBy(x => x, StringComparer.Ordinal).ToArray();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{fps[0]}|{fps[1]}|{nonceSender}|{nonceReceiver}"));
        uint n = BinaryPrimitives.ReadUInt32BigEndian(hash) % 1_000_000;
        return n.ToString("D6");
    }

    public static string Format(string code) => code.Length == 6 ? $"{code[..3]} {code[3..]}" : code;

    /// <summary>Binds a PC to a number without showing it yet.</summary>
    public static string Commit(string nonce) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(nonce)));

    public static string NewNonce() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
}
