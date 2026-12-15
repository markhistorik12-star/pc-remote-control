using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace PCRemote.Agent.Services;

public sealed class TlsCertificateService : IDisposable
{
    private readonly string _configDir;
    private readonly string _pfxPath;
    private readonly string _keyPath;

    public X509Certificate2 Certificate { get; }
    public string FingerprintSha256 { get; }

    public TlsCertificateService(string? customConfigDir = null)
    {
        _configDir = string.IsNullOrWhiteSpace(customConfigDir)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PCRemoteHub")
            : customConfigDir;

        Directory.CreateDirectory(_configDir);
        AgentConfigService.TryHardenDirectoryAcl(_configDir);

        _pfxPath = Path.Combine(_configDir, "tls.pfx");
        _keyPath = Path.Combine(_configDir, "tls.key");

        Certificate = LoadOrCreateCertificate();
        FingerprintSha256 = Certificate.GetCertHashString(HashAlgorithmName.SHA256).ToUpperInvariant();
    }

    private X509Certificate2 LoadOrCreateCertificate()
    {
        if (File.Exists(_pfxPath) && File.Exists(_keyPath))
        {
            try
            {
                var password = File.ReadAllText(_keyPath).Trim();
                var loaded = new X509Certificate2(
                    _pfxPath,
                    password,
                    X509KeyStorageFlags.Exportable | X509KeyStorageFlags.EphemeralKeySet);

                // Reuse existing certificate if it still has at least 30 days of validity left
                if (loaded.HasPrivateKey && loaded.NotAfter > DateTime.UtcNow.AddDays(30))
                {
                    return loaded;
                }
                loaded.Dispose();
            }
            catch
            {
                // Regenerate cleanly if corrupted or unreadable
            }
        }

        return GenerateAndPersistCertificate();
    }

    private X509Certificate2 GenerateAndPersistCertificate()
    {
        var password = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var subject = new X500DistinguishedName("CN=PC Remote Hub Local Agent");
        var req = new CertificateRequest(subject, ecdsa, HashAlgorithmName.SHA256);

        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new("1.3.6.1.5.5.7.3.1") }, // Server Authentication
            true));

        var sanBuilder = new SubjectAlternativeNameBuilder();
        sanBuilder.AddDnsName("localhost");
        sanBuilder.AddIpAddress(IPAddress.Loopback);
        sanBuilder.AddIpAddress(IPAddress.IPv6Loopback);

        var machineName = Environment.MachineName;
        if (!string.IsNullOrWhiteSpace(machineName))
        {
            try { sanBuilder.AddDnsName(machineName); } catch { }
        }

        var primaryIp = AgentConfigService.GetPrimaryLanIp();
        if (IPAddress.TryParse(primaryIp, out var lanIp))
        {
            sanBuilder.AddIpAddress(lanIp);
        }

        req.CertificateExtensions.Add(sanBuilder.Build());

        var now = DateTimeOffset.UtcNow;
        using var created = req.CreateSelfSigned(now.AddDays(-1), now.AddYears(10));
        var pfxBytes = created.Export(X509ContentType.Pfx, password);

        File.WriteAllText(_keyPath, password);
        File.WriteAllBytes(_pfxPath, pfxBytes);

        // Reload with EphemeralKeySet so Kestrel can use the private key without leaving machine keys behind
        return new X509Certificate2(
            pfxBytes,
            password,
            X509KeyStorageFlags.Exportable | X509KeyStorageFlags.EphemeralKeySet);
    }

    public void Dispose()
    {
        Certificate.Dispose();
    }
}
