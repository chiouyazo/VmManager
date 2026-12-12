namespace VmManager.Agent.Services;

public sealed class UserAuthorizationException : InvalidOperationException
{
    public UserAuthorizationException(string message)
        : base(message) { }
}
