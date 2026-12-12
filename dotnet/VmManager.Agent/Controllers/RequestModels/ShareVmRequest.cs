namespace VmManager.Agent.Controllers.RequestModels;

public record ShareVmRequest(string Username, HashSet<string> Permissions);
