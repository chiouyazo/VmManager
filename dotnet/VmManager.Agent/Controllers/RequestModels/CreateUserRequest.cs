namespace VmManager.Agent.Controllers.RequestModels;

public record CreateUserRequest(
    string Username,
    string Password,
    HashSet<string> Permissions,
    bool IsAdmin
);
