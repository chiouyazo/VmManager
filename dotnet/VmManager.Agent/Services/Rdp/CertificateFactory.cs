using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Logging;
using VmManager.Contracts.Interfaces;

namespace VmManager.Agent.Services.Rdp;

public sealed class CertificateFactory
{
    public const int MaxCachedHosts = 256;
    private const int MaxHostnameLength = 253;

    private readonly object _createGate = new object();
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
    public X509Certificate2 GetCertificateForHost(
        string? sniHostname,
        Func<string, bool> isKnownHost
    )
    {
        ArgumentNullException.ThrowIfNull(isKnownHost);
        if (string.IsNullOrWhiteSpace(sniHostname) || !IsValidHostname(sniHostname))
            return _default;
        if (_byHost.TryGetValue(sniHostname, out X509Certificate2? cached))
            return cached;
        if (!isKnownHost(sniHostname))
            return _default;

        lock (_createGate)
        {
            if (_byHost.TryGetValue(sniHostname, out cached))
                return cached;
            if (_byHost.Count >= MaxCachedHosts)
            {
                _logger.LogWarning(
                    "RDP certificate cache full ({Max}); using default certificate for '{Host}'",
                    MaxCachedHosts,
                    sniHostname
                );
                return _default;
            }
            X509Certificate2 created = LoadOrCreate(FileKey(sniHostname), sniHostname, sniHostname);
            _byHost[sniHostname] = created;
            return created;
        }
    }

    public static bool IsValidHostname(string hostname)
    {
        if (hostname.Length is 0 or > MaxHostnameLength)
            return false;
        if (IPAddress.TryParse(hostname, out _))
            return false;
        foreach (string label in hostname.Split('.'))
        {
            if (label.Length is 0 or > 63 || label[0] == '-' || label[^1] == '-')
                return false;
            foreach (char c in label)
            {
                if (!char.IsAsciiLetterOrDigit(c) && c != '-')
                    return false;
            }
        }
        return true;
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
