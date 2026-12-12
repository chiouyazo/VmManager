using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using VmManager.Agent.Services.Helper;
using VmManager.Agent.Services.Rdp.WebTunnel;

namespace VmManager.Agent.Auth;

public static class VmHostRequest
{
    public static readonly TimeSpan SessionLifetime = TimeSpan.FromHours(8);

    public static bool IsVmHost(HttpContext context)
    {
        return context
                .RequestServices.GetRequiredService<IOptionsMonitor<GuacOptions>>()
                .CurrentValue.Mode != GuacdMode.Disabled
            && context
                .RequestServices.GetRequiredService<VmAccessResolverService>()
                .ResolveVmNameFromHost(context.Request.Host.Host) != null;
    }

    public static AuthenticationProperties SessionProperties(HttpContext context)
    {
        if (!IsVmHost(context))
            return new AuthenticationProperties { IsPersistent = true };

        TimeProvider time = context.RequestServices.GetRequiredService<TimeProvider>();
        return new AuthenticationProperties
        {
            IsPersistent = false,
            AllowRefresh = false,
            ExpiresUtc = time.GetUtcNow() + SessionLifetime,
        };
    }
}
