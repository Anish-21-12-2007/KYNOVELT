namespace KYNOVELT.Tools;

internal static class InteractiveActionSafety
{
    private static readonly string[] ProtectedSurfaces =
    [
        "password manager", "windows security", "user account control", "credential manager",
        "two-factor authentication", "two-step verification", "verification code",
        "online banking", "internet banking", "bank account", "payment details", "passwords and autofill",
        "routing number", "available balance", "card number", "one-time password", "one-time passcode",
        "keepass", "bitwarden", "1password", "lastpass", "dashlane",
        "bitlocker", "registry editor", "disk management", "windows defender firewall"
    ];

    private static readonly string[] ImpactfulControls =
    [
        "delete", "remove account", "uninstall", "format disk", "erase", "empty recycle bin",
        "run as administrator", "disable protection", "send payment", "transfer money",
        "place order", "complete purchase", "pay now", "sign in", "log in"
    ];

    internal static bool IsProtectedSurface(string? label) =>
        label != null && ProtectedSurfaces.Any(term => label.Contains(term, StringComparison.OrdinalIgnoreCase));

    internal static bool IsImpactfulControl(string? label) =>
        label != null && (IsProtectedSurface(label) ||
            ImpactfulControls.Any(term => label.TrimStart().StartsWith(term, StringComparison.OrdinalIgnoreCase)));
}
