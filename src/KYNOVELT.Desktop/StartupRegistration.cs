using System.IO;
using System.Security;
using Microsoft.Win32;
using KYNOVELT.Storage;

namespace KYNOVELT.Desktop;

internal sealed class RegistryStartupRegistration(string? registrySubKeyPath = null, string valueName = "KYNOVELT")
    : IStartupRegistration
{
    internal const string DefaultRunSubKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    internal const string TrayLaunchArg = "--tray";
    private const string DesktopExecutableName = "KYNOVELT.Desktop.exe";

    private static bool IsDesktopPath(string? path) =>
        string.Equals(Path.GetFileName(path), DesktopExecutableName, StringComparison.OrdinalIgnoreCase);

    private readonly string subKeyPath = string.IsNullOrWhiteSpace(registrySubKeyPath) ? DefaultRunSubKey : registrySubKeyPath;

    public static string BuildCommandLine(string executablePath, bool startHidden)
    {
        string full = Path.GetFullPath(executablePath);
        return startHidden ? $"\"{full}\" {TrayLaunchArg}" : $"\"{full}\"";
    }

    internal void MigrateLegacy(string? executablePath, ApplicationSettings settings)
    {
        if (!IsDesktopPath(executablePath)) return;
        const string legacyValue = "AURA";
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(subKeyPath, writable: true);
            if (key?.GetValue(legacyValue) is not string command) return;
            var parts = command.Split('"');
            if (parts.Length != 3 || parts[0].Length != 0 || (parts[2] != "" && parts[2] != $" {TrayLaunchArg}") ||
                !Path.IsPathFullyQualified(parts[1]) ||
                !string.Equals(Path.GetFileName(parts[1]), "Aura.Desktop.exe", StringComparison.OrdinalIgnoreCase))
                return;

            if (settings.LaunchAtStartup && key.GetValue(valueName) == null &&
                !SetEnabled(true, executablePath, settings.StartHiddenInTray).Enabled)
                return;

            key.DeleteValue(legacyValue, throwOnMissingValue: false);
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            // Normal startup remains available. Settings reports registration status.
        }
    }

    public StartupState Query(string? executablePath, bool expectedStartHidden)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(subKeyPath, writable: false);
            string? raw = key?.GetValue(valueName) as string;
            if (string.IsNullOrWhiteSpace(raw))
                return new(false, false, false, "Disabled", null);

            bool hasTrayArg = raw.Contains($" {TrayLaunchArg}", StringComparison.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(executablePath))
                return new(true, false, hasTrayArg, "Registered (executable path unverified)", raw);

            string expected = BuildCommandLine(executablePath, expectedStartHidden);
            string alternate = BuildCommandLine(executablePath, !expectedStartHidden);
            if (string.Equals(raw.Trim(), expected, StringComparison.OrdinalIgnoreCase))
                return new(true, true, hasTrayArg, $"Enabled ({(hasTrayArg ? "starts hidden in tray" : "starts normally")})", raw);

            if (string.Equals(raw.Trim(), alternate, StringComparison.OrdinalIgnoreCase))
                return new(true, true, hasTrayArg, $"Enabled (visibility setting differs: {raw})", raw);

            return new(true, false, hasTrayArg, "Enabled, but registered path differs from current executable.", raw);
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            return new(false, false, false, "Startup registration unavailable.", null);
        }
    }

    public StartupState SetEnabled(bool enabled, string? executablePath, bool startHidden)
    {
        if (!IsDesktopPath(executablePath))
            return new(false, false, false, "Windows startup requires the KYNOVELT desktop executable.", null);
        try
        {
            if (!enabled)
            {
                using var key = Registry.CurrentUser.OpenSubKey(subKeyPath, writable: true);
                key?.DeleteValue(valueName, throwOnMissingValue: false);
                return new(false, true, false, "Disabled", null);
            }

            if (!File.Exists(executablePath))
                return new(false, false, false, "Valid KYNOVELT executable (.exe) is required for Windows startup.", null);

            string command = BuildCommandLine(executablePath!, startHidden);
            using var writeKey = Registry.CurrentUser.CreateSubKey(subKeyPath, writable: true)
                ?? throw new IOException("Could not open current-user Run key.");
            writeKey.SetValue(valueName, command, RegistryValueKind.String);
            return Query(executablePath, startHidden);
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            return new(false, false, false, "Could not update Windows startup registration.", null);
        }
    }
}

internal sealed class InMemoryStartupRegistration : IStartupRegistration
{
    private string? command;

    public StartupState Query(string? executablePath, bool expectedStartHidden)
    {
        if (string.IsNullOrWhiteSpace(command))
            return new(false, false, false, "Disabled (session fixture)", null);
        bool tray = command.Contains($" {RegistryStartupRegistration.TrayLaunchArg}", StringComparison.OrdinalIgnoreCase);
        return new(true, true, tray, "Enabled (isolated fixture)", command);
    }

    public StartupState SetEnabled(bool enabled, string? executablePath, bool startHidden)
    {
        if (!enabled)
        {
            command = null;
            return new(false, true, false, "Disabled (session fixture)", null);
        }
        string exe = string.IsNullOrWhiteSpace(executablePath) ? @"C:\Program Files\KYNOVELT\KYNOVELT.Desktop.exe" : executablePath;
        command = RegistryStartupRegistration.BuildCommandLine(exe, startHidden);
        return Query(exe, startHidden);
    }
}
