namespace Netora.WebUI.Navigation;

/// <param name="ManagerOnly">Hidden from Staff. The pages and the API refuse Staff as well.</param>
public sealed record NavItem(string Key, string Path, string Icon, string Label, string? Group = null, bool ManagerOnly = false);

public static class NavItems
{
    public static readonly IReadOnlyList<NavItem> All = new NavItem[]
    {
        new("dashboard", "/dashboard", "home", "Dashboard"),
        new("customers", "/customers", "users", "Customers"),
        new("pppoe", "/pppoe", "wifi", "PPPoE Management"),
        new("nap", "/nap-boxes", "layers", "NAP Boxes", "Network"),
        new("plans", "/plans", "tag", "Internet Plans", "Network"),
        new("onu", "/onu-history", "calendar", "ONU History", "Network"),
        new("diagnostics", "/diagnostics", "pulse", "Diagnostics", "Network"),
        new("approvals", "/approvals", "clipboard", "Pending Approvals", "Operations"),
        new("reports", "/reports", "file", "Reports", "Operations"),
        new("notifications", "/notifications", "bell", "Notifications", "Operations"),
        new("audit", "/audit", "file", "Audit Trail", "Administration", ManagerOnly: true),
        new("users", "/users", "users", "User Management", "Administration", ManagerOnly: true),
        new("settings", "/settings", "settings", "Settings", "Administration", ManagerOnly: true),
        new("backups", "/backups", "upload", "Backups", "Administration", ManagerOnly: true),
    };
}
