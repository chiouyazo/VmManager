using System.Net;

namespace VmManager.Agent.Services;

public static class PublicUrl
{
    /// <summary>Returns the configured public base URL, or <paramref name="fallback"/> when none is configured.</summary>
    public static string Resolve(AppSettings settings, string fallback)
    {
        ArgumentNullException.ThrowIfNull(settings);
        string configured = settings.EffectiveSecurity.PublicBaseUrl?.Trim() ?? "";
        return (configured.Length > 0 ? configured : fallback).TrimEnd('/');
    }

    public static string Encode(string? value) => WebUtility.HtmlEncode(value ?? "");
}
