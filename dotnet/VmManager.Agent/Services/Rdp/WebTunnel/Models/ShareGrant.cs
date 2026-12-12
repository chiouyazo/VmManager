namespace VmManager.Agent.Services.Rdp.Web.Models;

public sealed record ShareGrant(string SessionId, bool ReadOnly, DateTimeOffset ExpiresAt);
