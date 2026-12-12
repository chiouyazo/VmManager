namespace VmManager.Agent.Controllers.RequestModels;

public record ChangeOwnPasswordRequest(string CurrentPassword, string NewPassword);
