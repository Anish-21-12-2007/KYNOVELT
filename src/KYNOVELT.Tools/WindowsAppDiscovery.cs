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
    private static readonly HashSet<string> BlockedExecutables = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd", "powershell", "powershell_ise", "pwsh", "wscript", "cscript", "mshta", "rundll32", "regsvr32",
        "regedit", "reg", "mmc", "msiexec", "installutil", "schtasks", "sc", "wt", "conhost", "openconsole",
        "consent", "credentialuibroker", "systemsettings", "control", "runas", "cmdkey", "net", "net1",
        "python", "pythonw", "node", "wsl", "bash", "git-bash", "dotnet", "msbuild", "winget", "sapisvr",
        "kynovelt.desktop", "aura.desktop", "taskmgr", "lockapp", "logonui", "secHealthUI",
        "keepass", "keepassxc", "1password", "bitwarden", "lastpass", "dashlane", "enpass"
    };

    internal static ApplicationCatalog Discover(CancellationToken token,
        Action<Action<string, string>, CancellationToken>? readPackages = null)
    {
        var entries = new List<ApprovedApplicationEntry>();
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string packageRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps") +
            Path.DirectorySeparatorChar;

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

        (readPackages ?? ReadPackages)((name, id) =>
        {
            string key = Id(id);
            if (!IsPackageIdentity(id) || !IsDisplayName(name) || paths.Contains(id) || !ids.Add(key)) return;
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

        AddDirect("windows-powershell", "Windows PowerShell",
            Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
            "Windows System32", ApplicationKind.Console);
        var webLinks = new List<(string Name, Uri Uri)>();
        ReadShortcuts((name, path, directory) => AddDirect(Id(path), name, path, "Windows shortcut",
            shortcutDirectory: directory), token, addWeb: (name, uri) => webLinks.Add((name, uri)));
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        foreach (string root in new[] { local, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) }.Where(p => p.Length > 0))
        {
            AddDesktop("Visual Studio Code", Path.Combine(root, "Microsoft VS Code", "Code.exe"));
            AddDesktop("Visual Studio Code", Path.Combine(root, "Programs", "Microsoft VS Code", "Code.exe"));
            AddDesktop("Antigravity", Path.Combine(root, "Antigravity", "Antigravity.exe"));
            AddDesktop("Antigravity", Path.Combine(root, "Programs", "Antigravity", "Antigravity.exe"));
            AddDesktop("Google Chrome", Path.Combine(root, "Google", "Chrome", "Application", "chrome.exe"));
            AddDesktop("Microsoft Edge", Path.Combine(root, "Microsoft", "Edge", "Application", "msedge.exe"));
            string epic = Path.Combine(root, "Epic Games");
            if (!Directory.Exists(epic)) continue;
            try
            {
                foreach (string engine in Directory.EnumerateDirectories(epic, "UE_*"))
                    AddDesktop($"Unreal Engine {Path.GetFileName(engine)[3..]}",
                        Path.Combine(engine, "Engine", "Binaries", "Win64", "UnrealEditor.exe"));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        AddDesktop("File Explorer", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"));
        foreach (RegistryHive hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
            foreach (RegistryView view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                    using var uninstall = baseKey.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall");
                    foreach (var key in uninstall?.GetSubKeyNames() ?? [])
                    {
                        token.ThrowIfCancellationRequested();
                        using var product = uninstall!.OpenSubKey(key);
                        if (product?.GetValue("DisplayName") is not string label ||
                            product.GetValue("DisplayIcon") is not string icon) continue;
                        var path = System.Text.RegularExpressions.Regex.Replace(icon, @",\s*-?\d+$", "").Trim(' ', '"');
                        string leaf = Path.GetFileNameWithoutExtension(path);
                        if (!leaf.StartsWith("unins", StringComparison.OrdinalIgnoreCase) &&
                            !leaf.Contains("setup", StringComparison.OrdinalIgnoreCase) &&
                            !leaf.Equals("update", StringComparison.OrdinalIgnoreCase))
                            AddDirect(Id(path), label, path, "Installed applications");
                    }
                    using var appPaths = baseKey.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\App Paths");
                    if (appPaths == null) continue;
                    foreach (string key in appPaths.GetSubKeyNames())
                    {
                        token.ThrowIfCancellationRequested();
                        using var pathKey = appPaths.OpenSubKey(key);
                        if (pathKey?.GetValue(null) is string value)
                            AddDirect(Id(value), Path.GetFileNameWithoutExtension(key), value.Trim(' ', '"'), "Registered App Paths");
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or SecurityException) { }
            }

        string[] installations = [Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)];
        var browser = entries.FirstOrDefault(e => e.Available && e.Kind == ApplicationKind.Desktop &&
            Path.GetFileName(e.ExecutablePath).ToLowerInvariant() is "msedge.exe" or "chrome.exe" &&
            installations.Any(root => root.Length > 3 && AuthorizedWorkspace.Within(e.ExecutablePath, root)));
        if (browser != null)
            foreach (var (name, uri) in webLinks)
            {
                var id = Id(name + uri.AbsoluteUri);
                if (!IsDisplayName(name) || !ids.Add(id)) continue;
                entries.Add(browser with { Id = id, DisplayName = name, Source = "HTTPS shortcut",
                    ApprovedByUser = false, Shortcut = uri });
            }

        return new ApplicationCatalog(entries);

        void AddDesktop(string name, string path) => AddDirect(Id(path), name, path, "Known installation location");

        void AddNative(string id, string name, IEnumerable<string> candidates)
        {
            foreach (string path in candidates)
            {
                if (AddDirect(id, name, path, "Installed native CLI", ApplicationKind.Console))
                    return;
            }
        }

        bool AddDirect(string id, string name, string path, string source, ApplicationKind kind = ApplicationKind.Desktop,
            string? shortcutDirectory = null)
        {
            token.ThrowIfCancellationRequested();
            if (!IsDisplayName(name) || !Path.IsPathFullyQualified(path) ||
                !Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith(packageRoot, StringComparison.OrdinalIgnoreCase) ||
                (id != "windows-powershell" && BlockedExecutables.Contains(Path.GetFileNameWithoutExtension(path))) ||
                ApplicationCatalog.ContainsUnsafeProtocol(path) || paths.Contains(path) || ids.Contains(id))
                return false;
            try
            {
                var pinned = CommandCatalog.PinExecutable(path);
                if (ApplicationCatalog.ContainsUnsafeProtocol(pinned.Path) ||
                    pinned.Path.StartsWith(packageRoot, StringComparison.OrdinalIgnoreCase) || !paths.Add(pinned.Path)) return false;
                ids.Add(id);
                entries.Add(new(id, name, pinned.Path, pinned.Sha256, false, source, true, Kind: kind) { ShortcutDirectory = shortcutDirectory });
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or RejectedRequest or ArgumentException)
            {
                return false;
            }
        }
    }

    // Resolve one GUI executable by exact basename, never a command line, script,
    // working-directory search or relative PATH entry. Pin it like a shortcut target.
    internal static ApprovedApplicationEntry? FromPath(string query)
    {
        if (query.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) query = query[..^4];
        if (query.Equals("VS Code", StringComparison.OrdinalIgnoreCase) ||
            query.Equals("Visual Studio Code", StringComparison.OrdinalIgnoreCase) ||
            query.Equals("vscode", StringComparison.OrdinalIgnoreCase)) query = "Code";
        if (query.Length is < 1 or > 80 || !query.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ||
            BlockedExecutables.Contains(query)) return null;
        foreach (string entry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
        {
            string directory = entry.Trim(' ', '"');
            if (!Path.IsPathFullyQualified(directory) || directory.StartsWith('\\') ||
                AuthorizedWorkspace.Within(directory, Environment.GetFolderPath(Environment.SpecialFolder.Windows)) ||
                AuthorizedWorkspace.Within(directory, Path.GetTempPath())) continue;
            try
            {
                string path = Path.Combine(directory, query + ".exe");
                // VS Code adds its bin directory to PATH. Resolve the GUI directly, never code.cmd.
                if (query.Equals("Code", StringComparison.OrdinalIgnoreCase) && !File.Exists(path) &&
                    Path.GetFileName(directory.TrimEnd(Path.DirectorySeparatorChar)).Equals("bin", StringComparison.OrdinalIgnoreCase) &&
                    Directory.GetParent(directory)?.FullName is { } parent)
                    path = Path.Combine(parent, "Code.exe");
                if (!File.Exists(path) || ApplicationCatalog.ContainsUnsafeProtocol(path)) continue;
                using var file = File.OpenRead(path);
                using var pe = new System.Reflection.PortableExecutable.PEReader(file);
                if (pe.PEHeaders.PEHeader?.Subsystem != System.Reflection.PortableExecutable.Subsystem.WindowsGui) continue;
                var pinned = CommandCatalog.PinExecutable(path);
                return new(Id(pinned.Path), query, pinned.Path, pinned.Sha256, false, "Installed PATH application", true);
            }
            catch (Exception e) when (e is RejectedRequest or BadImageFormatException or IOException or UnauthorizedAccessException or ArgumentException) { }
        }
        return null;
    }

    internal static bool IsPackageIdentity(string? value)
    {
        if (value is not { Length: > 10 and <= 128 } || value.Count(c => c == '!') != 1 ||
            !value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '!')) return false;
        string family = value.Split('!')[0];
        int split = family.LastIndexOf('_');
        return split > 0 && family.Length - split == 14 &&
            !family.StartsWith("MicrosoftWindows.Client", StringComparison.OrdinalIgnoreCase) &&
            !family.Contains("Microsoft.SecHealthUI", StringComparison.OrdinalIgnoreCase) &&
            (!family.StartsWith("Microsoft.WindowsTerminal", StringComparison.OrdinalIgnoreCase) ||
             value.Equals("Microsoft.WindowsTerminal_8wekyb3d8bbwe!App", StringComparison.OrdinalIgnoreCase)) &&
            !family.StartsWith("Microsoft.WindowsStore", StringComparison.OrdinalIgnoreCase) &&
            !family.StartsWith("Microsoft.AAD", StringComparison.OrdinalIgnoreCase) &&
            !family.Contains("AccountsControl", StringComparison.OrdinalIgnoreCase) &&
            !family.Contains("Credential", StringComparison.OrdinalIgnoreCase) &&
            !family.Contains("ShellExperienceHost", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsDisplayName(string name) => name.Length is > 0 and <= 90 && !name.Any(char.IsControl);
    private static string Id(string target) =>
        "app-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(target.ToUpperInvariant())))[..16].ToLowerInvariant();

    internal static void ReadShortcuts(Action<string, string> add, CancellationToken token, string? fixtureRoot = null, Action<string, Uri>? addWeb = null) =>
        ReadShortcuts((name, path, _) => add(name, path), token, fixtureRoot, addWeb);

    internal static void ReadShortcuts(Action<string, string, string?> add, CancellationToken token,
        string? fixtureRoot = null, Action<string, Uri>? addWeb = null)
    {
        object? shell = null;
        try
        {
            shell = CreateCom("WScript.Shell");
            foreach (var folder in new[] { Environment.SpecialFolder.DesktopDirectory, Environment.SpecialFolder.CommonDesktopDirectory,
                Environment.SpecialFolder.Programs, Environment.SpecialFolder.CommonPrograms })
            {
                if (fixtureRoot != null && folder != Environment.SpecialFolder.DesktopDirectory) continue;
                string root = fixtureRoot ?? Environment.GetFolderPath(folder);
                if (root.Length == 0 || !Directory.Exists(root)) continue;
                var paths = Directory.EnumerateFiles(root, "*", new EnumerationOptions
                {
                    RecurseSubdirectories = folder is Environment.SpecialFolder.Programs or Environment.SpecialFolder.CommonPrograms, IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint
                });
                foreach (string path in paths)
                {
                    token.ThrowIfCancellationRequested();
                    object? link = null;
                    try
                    {
                        if (path.EndsWith(".url", StringComparison.OrdinalIgnoreCase))
                        {
                            if (new FileInfo(path).Length > 16384) continue;
                            string? line = File.ReadLines(path).FirstOrDefault(l => l.StartsWith("URL=", StringComparison.OrdinalIgnoreCase));
                            if (line == null || !Uri.TryCreate(line[4..], UriKind.Absolute, out var uri)) continue;
                            if (uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0 && uri.Query.Length == 0 &&
                                uri.Fragment.Length == 0 && uri.AbsoluteUri.Length <= 512 && !EntryContent.LooksSecret(uri.AbsoluteUri))
                                addWeb?.Invoke(Path.GetFileNameWithoutExtension(path), uri);
                            else if (uri.IsFile && !uri.IsUnc && uri.Host.Length == 0 && uri.LocalPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                                add(Path.GetFileNameWithoutExtension(path), uri.LocalPath, null);
                            continue;
                        }
                        if (!path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) continue;
                        link = ((dynamic)shell).CreateShortcut(path);
                        string target = ((dynamic)link).TargetPath;
                        string args = ((dynamic)link).Arguments;
                        if (!string.IsNullOrWhiteSpace(args) || string.IsNullOrWhiteSpace(target)) continue;
                        target = Environment.ExpandEnvironmentVariables(target);
                        if (!Path.IsPathFullyQualified(target) || target.StartsWith('\\') ||
                            !target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
                        string directory = Environment.ExpandEnvironmentVariables((string?)((dynamic)link).WorkingDirectory ?? "");
                        // Never inherit an unrelated search directory from a shortcut for an elevated program.
                        string installation = Path.GetDirectoryName(target)!;
                        directory = Path.IsPathFullyQualified(directory) && !directory.StartsWith('\\')
                            ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)) : installation;
                        if (!AuthorizedWorkspace.Within(directory, installation) || !Directory.Exists(directory))
                            directory = installation;
                        CommandCatalog.EnsureNoReparseSegments(directory);
                        add(Path.GetFileNameWithoutExtension(path), target, directory);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or RejectedRequest
                        or COMException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { }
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
            int count = (int)((dynamic)items).Count;
            for (int i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                object? item = null;
                try
                {
                    item = ((dynamic)items).Item(i);
                    string name = ((dynamic)item).Name;
                    string path = ((dynamic)item).Path;
                    if (!IsPackageIdentity(path) && ((dynamic)item).ExtendedProperty("System.AppUserModel.ID") is string id)
                        path = id;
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

    internal static int? RequestPackageLaunch(string appUserModelId, CancellationToken token)
    {
        if (!IsPackageIdentity(appUserModelId)) throw new RejectedRequest("Invalid Windows package identity.");
        token.ThrowIfCancellationRequested();
        object activator = Activator.CreateInstance(Type.GetTypeFromCLSID(new("45BA127D-10A8-46EA-8AB7-56EA9078943C"), true)!)!;
        uint pid;
        try
        {
            // Windows only delegates this privilege if the caller currently holds it.
            CoAllowSetForegroundWindow(activator, 0);
            token.ThrowIfCancellationRequested();
            int hr = ((IApplicationActivationManager)activator).ActivateApplication(appUserModelId, null, 2, out pid);
            if (hr < 0) throw new COMException("Windows rejected package activation.", hr);
            return pid is > 0 and <= int.MaxValue ? (int)pid : null;
        }
        finally { Release(activator); }

    }

    internal static int? RequestDesktopPackage(string id, CancellationToken token)
    {
        try { return RequestPackageLaunch(id, token); }
        catch (COMException error) when (error.HResult is not (unchecked((int)0x80070005) or unchecked((int)0x800704C7)))
        {
            // Explorer is only a launcher. The desktop handoff must find the actual package HWND.
            token.ThrowIfCancellationRequested();
            var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            using var launcher = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(explorer)
                { UseShellExecute = false, ArgumentList = { @"shell:AppsFolder\" + id } });
            return null;
        }
    }

    internal static async Task<int?> ActivatePackageAsync(string appUserModelId, CancellationToken token)
    {
        if (RequestPackageLaunch(appUserModelId, token) is not int pid) return null;
        using var process = OpenProcess(0x1000, false, (uint)pid);
        if (process.IsInvalid) return null;
        for (int i = 0; i < 22; i++)
        {
            token.ThrowIfCancellationRequested();
            var buffer = new StringBuilder(128);
            uint length = 128;
            if (GetApplicationUserModelId(process, ref length, buffer) == 0 &&
                string.Equals(buffer.ToString(), appUserModelId, StringComparison.OrdinalIgnoreCase) &&
                WindowsProcessNative.TryGetExitCode(process, out _) == false)
                return pid;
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

    [DllImport("ole32.dll")]
    private static extern int CoAllowSetForegroundWindow([MarshalAs(UnmanagedType.IUnknown)] object activator, nint reserved);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetApplicationUserModelId(SafeProcessHandle process, ref uint length, StringBuilder modelId);
}
