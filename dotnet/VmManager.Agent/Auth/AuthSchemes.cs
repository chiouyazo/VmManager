namespace VmManager.Agent.Auth;

public static class AuthSchemes
{
    public const string Basic = "Basic";
    public const string Cookie = "Cookies";
    public const string Smart = "Smart";
    public const string CookieName = "vmm.auth";
    public const string MustChangePasswordClaim = "MustChangePassword";
    public const string PasswordStampClaim = "VmManager.PasswordStamp";
    public const string Bearer = "Bearer";
    public const string TokenIdClaim = "VmManager.TokenId";
    public const string CanSetOwnerClaim = "VmManager.CanSetOwner";
}
