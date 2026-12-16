namespace Mabiz.Api.MediaIntegration;

public static class MabizRoleScopePolicy
{
    public static IReadOnlySet<string> For(string role, bool serverToken = false) => role switch
    {
        "Viewer" => new HashSet<string>(["read"]),
        "Editor" => new HashSet<string>(["read", "upload", "manage"]),
        "Admin" => new HashSet<string>(["read", "upload", "manage", "export"]),
        "Owner" => new HashSet<string>(serverToken ? ["read", "upload", "manage", "export", "erase", "quota"] : ["read", "upload", "manage", "export"]),
        "PlatformStaff" => new HashSet<string>(["read", "moderate"]),
        _ => new HashSet<string>()
    };
}
