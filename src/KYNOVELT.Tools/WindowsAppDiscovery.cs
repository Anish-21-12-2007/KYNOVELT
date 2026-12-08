using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using KYNOVELT.Core;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace KYNOVELT.Tools;

internal static class WindowsAppDiscovery
{
    private const int Limit = 96;

    private static readonly HashSet<string> BlockedExecutables = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd", "powershell", "powershell_ise", "pwsh", "wscript", "cscript", "mshta", "rundll32", "regsvr32",
        "regedit", "reg", "mmc", "msiexec", "installutil", "schtasks", "sc", "wt", "conhost", "openconsole",
        "consent", "credentialuibroker", "systemsettings", "control", "runas", "cmdkey", "net", "net1",
        "python", "pythonw", "node", "wsl", "bash", "git-bash", "dotnet", "msbuild", "winget", "sapisvr",
        "kynovelt.desktop", "aura.desktop"
    };

    internal static ApplicationCatalog Discover(CancellationToken token)
    {
        var entries = new List<ApprovedApplicationEntry>();
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string npm = Path.Combine(roaming, "npm", "node_modules");
        AddNative("codex-cli", "Codex", CodexInstallation.CandidatePaths(roaming));
        AddNative("claude-code-cli", "Claude Code",
        [
            Path.Combine(home, ".local", "bin", "claude.exe"),
            Path.Combine(npm, "@anthropic-ai", "claude-code", "bin", "claude.exe"),
            Path.Combine(npm, "@anthropic-ai", "claude-code", "node_modules", "@anthropic-ai", "claude-code-win32-x64", "claude.exe")
        ]);
        if (CommandCatalog.DiscoverBlenderExecutable() is { } blenderExe)
            AddDirect("blender", "Blender", blenderExe, "Installed Blender 3D", ApplicationKind.Desktop);

        ReadPackages((name, id) =>
        {
            string key = Id(id);
            if (entries.Count >= 40 || !IsPackageIdentity(id) || !IsDisplayName(name) || paths.Contains(id) || !ids.Add(key)) return;
            paths.Add(id);
            entries.Add(new(key, name, "", "", false, "Installed Windows package", true,
                Kind: ApplicationKind.Packaged, AppUserModelId: id));
        }, token);

        foreach (var entry in ApplicationCatalog.DiscoverDefault().Entries)
        {
            if (entries.Any(e => e.Kind == ApplicationKind.Packaged && e.DisplayName.Equals(entry.DisplayName, StringComparison.OrdinalIgnoreCase)))
                continue;
            if (!paths.Contains(entry.ExecutablePath) && ids.Add(entry.Id))
            {
                paths.Add(entry.ExecutablePath);
                entries.Add(entry);
            }
        }

        ReadShortcuts((name, path) => AddDirect(Id(path), name, path, "Start Menu shortcut"), token);
        foreach (RegistryHive hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
            foreach (RegistryView view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                    using var appPaths = baseKey.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\App Paths");
                    if (appPaths == null) continue;
                    foreach (string key in appPaths.GetSubKeyNames().Take(160))
                    {
                        if (entries.Count == Limit) break;
                        token.ThrowIfCancellationRequested();
                        using var pathKey = appPaths.OpenSubKey(key);
                        if (pathKey?.GetValue(null) is string value)
                            AddDirect(Id(value), Path.GetFileNameWithoutExtension(key), value.Trim(' ', '"'), "Registered App Paths");
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or SecurityException) { }
            }

        return new ApplicationCatalog(entries);

        void AddNative(string id, string name, IEnumerable<string> candidates)
        {
            foreach (string path in candidates)
            {
                if (AddDirect(id, name, path, "Installed native CLI", ApplicationKind.Console))
                    return;
            }
        }

        bool AddDirect(string id, string name, string path, string source, ApplicationKind kind = ApplicationKind.Desktop)
        {
            token.ThrowIfCancellationRequested();
            if (entries.Count == Limit || !IsDisplayName(name) || !Path.IsPathFullyQualified(path) ||
                !Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
                BlockedExecutables.Contains(Path.GetFileNameWithoutExtension(path)) ||
                ApplicationCatalog.ContainsUnsafeProtocol(path) || paths.Contains(path) || ids.Contains(id))
                return false;
            try
            {
                var pinned = CommandCatalog.PinExecutable(path);
                if (ApplicationCatalog.ContainsUnsafeProtocol(pinned.Path) || !paths.Add(pinned.Path)) return false;
                ids.Add(id);
                entries.Add(new(id, name, pinned.Path, pinned.Sha256, false, source, true, Kind: kind));
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or RejectedRequest or ArgumentException)
            {
                return false;
            }
        }
    }

    internal static bool IsPackageIdentity(string? value)
    {
        if (value is not { Length: > 10 and <= 128 } || value.Count(c => c == '!') != 1 ||
            !value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '!')) return false;
        string family = value.Split('!')[0];
        int split = family.LastIndexOf('_');
        return split > 0 && family.Length - split == 14 &&
            !family.StartsWith("MicrosoftWindows.Client", StringComparison.OrdinalIgnoreCase) &&
            !family.StartsWith("windows.immersivecontrolpanel", StringComparison.OrdinalIgnoreCase) &&
            !family.Contains("Microsoft.SecHealthUI", StringComparison.OrdinalIgnoreCase) &&
            !family.StartsWith("Microsoft.WindowsTerminal", StringComparison.OrdinalIgnoreCase) &&
            !family.StartsWith("Microsoft.WindowsStore", StringComparison.OrdinalIgnoreCase) &&
            !family.StartsWith("Microsoft.AAD", StringComparison.OrdinalIgnoreCase) &&
            !family.Contains("ShellExperienceHost", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsDisplayName(string name) => name.Length is > 0 and <= 90 && !name.Any(char.IsControl);
    private static string Id(string target) =>
        "app-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(target.ToUpperInvariant())))[..16].ToLowerInvariant();

    private static void ReadShortcuts(Action<string, string> add, CancellationToken token)
    {
        object? shell = null;
        try
        {
            shell = CreateCom("WScript.Shell");
            foreach (var folder in new[] { Environment.SpecialFolder.Programs, Environment.SpecialFolder.CommonPrograms })
            {
                string root = Environment.GetFolderPath(folder);
                if (root.Length == 0 || !Directory.Exists(root)) continue;
                var paths = Directory.EnumerateFiles(root, "*.lnk", new EnumerationOptions
                {
                    RecurseSubdirectories = true, MaxRecursionDepth = 3, IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint
                });
                foreach (string path in paths.Take(160))
                {
                    token.ThrowIfCancellationRequested();
                    object? link = null;
                    try
                    {
                        link = ((dynamic)shell).CreateShortcut(path);
                        string target = ((dynamic)link).TargetPath;
                        string args = ((dynamic)link).Arguments;
                        if (string.IsNullOrWhiteSpace(args) && !string.IsNullOrWhiteSpace(target))
                            add(Path.GetFileNameWithoutExtension(path), target);
                    }
                    catch (Exception e) when (e is COMException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { }
                    finally { Release(link); }
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or COMException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { }
        finally { Release(shell); }
    }

    private static void ReadPackages(Action<string, string> add, CancellationToken token)
    {
        object? shell = null, folder = null, items = null;
        try
        {
            shell = CreateCom("Shell.Application");
            folder = ((dynamic)shell).NameSpace("shell:::{4234d49b-0245-4df3-b780-3893943456e1}");
            if (folder == null) return;
            items = ((dynamic)folder).Items();
            int count = Math.Min(250, (int)((dynamic)items).Count);
            for (int i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                object? item = null;
                try
                {
                    item = ((dynamic)items).Item(i);
                    string name = ((dynamic)item).Name;
                    string path = ((dynamic)item).Path;
                    if (name != null && path != null) add(name, path);
                }
                catch (Exception e) when (e is COMException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { }
                finally { Release(item); }
            }
        }
        catch (Exception e) when (e is COMException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { }
        finally { Release(items); Release(folder); Release(shell); }
    }

    private static object CreateCom(string progId) => Activator.CreateInstance(Type.GetTypeFromProgID(progId, throwOnError: true)!)!;
    private static void Release(object? item)
    {
        if (item != null && Marshal.IsComObject(item)) Marshal.ReleaseComObject(item);
    }

    internal static async Task<int?> ActivatePackageAsync(string appUserModelId, CancellationToken token)
    {
        if (!IsPackageIdentity(appUserModelId)) throw new RejectedRequest("Invalid Windows package identity.");
        token.ThrowIfCancellationRequested();
        object activator = Activator.CreateInstance(Type.GetTypeFromCLSID(new("45BA127D-10A8-46EA-8AB7-56EA9078943C"), true)!)!;
        uint pid;
        try
        {
            int hr = ((IApplicationActivationManager)activator).ActivateApplication(appUserModelId, null, 0, out pid);
            if (hr < 0 || pid == 0) return null;
        }
        finally { Release(activator); }

        using var process = OpenProcess(0x1000, false, pid);
        if (process.IsInvalid) return null;
        for (int i = 0; i < 22; i++)
        {
            token.ThrowIfCancellationRequested();
            var buffer = new StringBuilder(128);
            uint length = 128;
            if (GetApplicationUserModelId(process, ref length, buffer) == 0 &&
                string.Equals(buffer.ToString(), appUserModelId, StringComparison.OrdinalIgnoreCase) &&
                WindowsProcessNative.TryGetExitCode(process, out _) == false)
                return (int)pid;
            await Task.Delay(100, token).ConfigureAwait(false);
        }
        return null;
    }

    [ComImport, Guid("2e941141-7f97-4756-ba1d-9decde894a3d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IApplicationActivationManager
    {
        [PreserveSig]
        int ActivateApplication([MarshalAs(UnmanagedType.LPWStr)] string appUserModelId,
            [MarshalAs(UnmanagedType.LPWStr)] string? arguments, uint options, out uint processId);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint pid);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetApplicationUserModelId(SafeProcessHandle process, ref uint length, StringBuilder modelId);
}
