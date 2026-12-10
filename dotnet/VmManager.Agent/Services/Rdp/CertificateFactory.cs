using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Logging;
using VmManager.Contracts.Interfaces;

namespace VmManager.Agent.Services.Rdp;

public sealed class CertificateFactory
{
    private readonly ConcurrentDictionary<string, X509Certificate2> _byHost = new(
        StringComparer.OrdinalIgnoreCase
    );
    private readonly X509Certificate2 _default;
    private readonly string _certDir;
    private readonly ILogger<CertificateFactory> _logger;

    public CertificateFactory(IAppPaths paths, ILogger<CertificateFactory> logger)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
        _certDir = Path.Combine(paths.AppDataDir, "rdp-certs");
        _default = LoadOrCreate("_default", "VmManager RDP Proxy", null);
    }

    /// <summary>Default certificate (no SNI available, e.g. IP-only connections).</summary>
    public X509Certificate2 GetCertificate() => _default;

    /// <summary>
    /// Returns a certificate whose CN + SAN match <paramref name="sniHostname"/>.
    /// Falls back to the default certificate when no SNI hostname was provided.
    /// </summary>
    public X509Certificate2 GetCertificateForHost(string? sniHostname)
    {
        if (string.IsNullOrWhiteSpace(sniHostname))
            return _default;
        return _byHost.GetOrAdd(sniHostname, h => LoadOrCreate(FileKey(h), h, h));
    }

    private X509Certificate2 LoadOrCreate(string fileKey, string commonName, string? dnsSan)
    {
        string path = Path.Combine(_certDir, "rdp-" + fileKey + ".pfx");

        try
        {
            if (File.Exists(path))
            {
                X509Certificate2 loaded = X509CertificateLoader.LoadPkcs12(
                    File.ReadAllBytes(path),
                    null,
                    X509KeyStorageFlags.Exportable
                );
                if (loaded.NotAfter > DateTime.Now.AddDays(1))
                    return loaded;
                _logger.LogWarning(
                    "RDP certificate for '{Name}' expired ({NotAfter}); regenerating",
                    commonName,
                    loaded.NotAfter
                );
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Failed to load RDP certificate from {Path}; regenerating",
                path
            );
        }

        X509Certificate2 cert = Build(commonName, dnsSan);
        try
        {
            Directory.CreateDirectory(_certDir);
            File.WriteAllBytes(path, cert.Export(X509ContentType.Pfx));
            _logger.LogInformation(
                "Generated RDP certificate for '{Name}' (SAN={San}, thumbprint {Thumbprint})",
                commonName,
                dnsSan ?? "(none)",
                cert.Thumbprint
            );
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Failed to persist RDP certificate to {Path}; using in-memory certificate",
                path
            );
        }
        return cert;
    }

    private static X509Certificate2 Build(string commonName, string? dnsSan)
    {
        using RSA rsa = RSA.Create(2048);
        CertificateRequest request = new CertificateRequest(
            "CN=" + commonName,
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1
        );

        if (!string.IsNullOrWhiteSpace(dnsSan))
        {
            SubjectAlternativeNameBuilder san = new SubjectAlternativeNameBuilder();
            san.AddDnsName(dnsSan);
            request.CertificateExtensions.Add(san.Build());
        }

        X509Certificate2 generated = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddMinutes(-5),
            DateTimeOffset.UtcNow.AddYears(5)
        );

        // Round-trip through PFX so the private key is exportable/usable for the TLS
        // server handshake (and for persisting to disk).
        return X509CertificateLoader.LoadPkcs12(
            generated.Export(X509ContentType.Pfx),
            null,
            X509KeyStorageFlags.Exportable
        );
    }

    private static string FileKey(string hostname)
    {
        char[] safe = hostname
            .Select(c => (char.IsLetterOrDigit(c) || c == '-' || c == '.') ? c : '_')
            .ToArray();
        return new string(safe);
    }
}
