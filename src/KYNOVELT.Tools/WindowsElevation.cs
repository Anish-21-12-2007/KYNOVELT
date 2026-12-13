using System.Diagnostics;
using System.Security.Principal;
using KYNOVELT.Core;

namespace KYNOVELT.Tools;

internal static class WindowsElevation
{
    internal static bool Requested(string text) =>
        System.Text.RegularExpressions.Regex.IsMatch(text, @"(?i)\b(?:as (?:an? )?admin(?:istrator)?|elevated|with admin(?:istrator)? (?:rights|privileges))\b") &&
        !System.Text.RegularExpressions.Regex.IsMatch(text, @"(?i)\b(?:not|no|without|never|don['’]?t)\b");

    internal static bool RequestedFor(string instruction, ApprovedApplicationEntry app)
    {
        if (!Requested(instruction)) return false;
        static string Key(string value) => new(value.Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());
        string[] aliases = [app.Id, app.DisplayName, Path.GetFileNameWithoutExtension(app.ExecutablePath)];
        if (Path.GetFileName(app.ExecutablePath).Equals("Code.exe", StringComparison.OrdinalIgnoreCase))
            aliases = [.. aliases, "VS Code"];
        return System.Text.RegularExpressions.Regex.Split(instruction, @"(?i)\b(?:and|then|also)\b|[,;\r\n]")
            .Any(part => Requested(part) && aliases.Select(Key).Any(name => name.Length >= 3 && Key(part).Contains(name, StringComparison.Ordinal)));
    }

    internal static bool IsAdministrator
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    internal static ProcessStartInfo StartInfo(PinnedExecutable executable, IEnumerable<string> args, string folder)
    {
        if (!Path.IsPathFullyQualified(executable.Path) || !executable.Path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            throw new RejectedRequest("Administrator launch requires a resolved executable.");
        var info = new ProcessStartInfo(executable.Path)
        {
            UseShellExecute = true, Verb = "runas", WorkingDirectory = folder
        };
        foreach (string arg in args) info.ArgumentList.Add(arg);
        return info;
    }

    internal static Process Request(PinnedExecutable executable, IEnumerable<string> args, string folder, CancellationToken token)
    {
        CommandCatalog.VerifyPinned(executable);
        token.ThrowIfCancellationRequested();
        return Process.Start(StartInfo(executable, args, folder)) ??
            throw new RejectedRequest("Windows did not return an administrator process.");
    }
}
