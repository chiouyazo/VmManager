using Microsoft.AspNetCore.DataProtection;

namespace VmManager.Agent.Services;

/// <summary>Encrypts secrets stored in data files. Plain legacy values stay readable and are protected on the next write.</summary>
public sealed class SecretProtector
{
    public const string Prefix = "enc:v1:";

    private readonly IDataProtector _protector;

    public SecretProtector(IDataProtectionProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        _protector = provider.CreateProtector("VmManager.Secrets.v1");
    }

    public string Protect(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.StartsWith(Prefix, StringComparison.Ordinal))
            return value ?? "";
        return Prefix + _protector.Protect(value);
    }

    public string Unprotect(string? value)
    {
        if (string.IsNullOrEmpty(value) || !value.StartsWith(Prefix, StringComparison.Ordinal))
            return value ?? "";
        try
        {
            return _protector.Unprotect(value[Prefix.Length..]);
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return "";
        }
    }
}
