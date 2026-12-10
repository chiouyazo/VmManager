using VmManager.Agent.Services;

namespace VmManager.Agent.Endpoints;

public static class RdpEndpoints
{
    public static IEndpointRouteBuilder MapRdpEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints
            .MapGet(
                "/api/rdp-sessions",
                (HttpContext context, RdpSessionStore sessionStore, AuthorizationService auth) =>
                {
                    bool seeAll = auth.HasPermission(context.User, Permission.UsersManage);
                    string caller = context.User.Identity?.Name ?? "";
                    IEnumerable<RdpSession> sessions = sessionStore
                        .GetAllSessions()
                        .Where(s =>
                            seeAll
                            || string.Equals(s.Username, caller, StringComparison.OrdinalIgnoreCase)
                        );
                    return Results.Ok(
                        sessions.Select(s => new
                        {
                            s.VmName,
                            s.Username,
                            s.State,
                            s.CreatedAt,
                            s.CompletedAt,
                        })
                    );
                }
            )
            .RequireAuthorization();

        return endpoints;
    }
}
