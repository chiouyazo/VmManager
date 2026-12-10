namespace VmManager.Agent.Services;

public static class PasswordPolicy
{
    public const int MaxLength = 256;

    public static string? Validate(string? password, SecuritySettings security)
    {
        ArgumentNullException.ThrowIfNull(security);
        if (string.IsNullOrWhiteSpace(password))
            return "Password cannot be empty";
        if (password.Length > MaxLength)
            return $"Password may have at most {MaxLength} characters";
        if (password.Length < security.MinPasswordLength)
            return $"Password must have at least {security.MinPasswordLength} characters";
        return null;
    }
}
