namespace VmManager.Agent.Controllers.RequestModels;

public record UpdatePermissionsRequest(HashSet<string> Permissions, bool? IsAdmin);
