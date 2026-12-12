using System.Text.RegularExpressions;
using KYNOVELT.Core;

namespace KYNOVELT.Tools;

// Parse a command into literal argument tokens. Never feed provider-authored
// PowerShell expressions, expansion, redirections or command chains to a shell.
internal sealed record DeveloperCommand(PinnedExecutable Shell, string[] Arguments, bool Review)
{
    private static readonly Regex Words = new("""(?:"[^"]*"|'[^']*'|[^\s"']+)\s*""", RegexOptions.CultureInvariant);
    private static readonly Regex Protected = new(
        @"(?:^|[\\/\s:=])(?:\.ssh|\.aws|\.azure|\.codex|\.gnupg|\.kube|\.env|AppData|ProgramData|Windows|Program Files(?: \(x86\))?|AI_REF{1,2}ERENCES|Credentials|Cookies|Login Data|Local State|id_rsa|id_ed25519|NTUSER\.DAT)(?:[\\/\s.'"":]|$)|(?:HKLM|HKCU|HKCR|HKU|HKEY_|Registry:)|(?:^|\s)(?:format|diskpart|reg(?:\.exe)?|Remove-Item|del|rd|rmdir|rm|Invoke-Expression|iex|Start-Process|runas)(?:\s|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static DeveloperCommand Prepare(DeveloperPaths paths, string command, string cwd, string shell)
    {
        command = command.Trim();
        if (command.Length is 0 or > 4096 || command.Any(char.IsControl) || Protected.IsMatch(command) ||
            command.Contains("..", StringComparison.Ordinal) || command.Contains(@"\\", StringComparison.Ordinal) ||
            command.IndexOfAny(['$','&','|','<','>','%','^','\u0060','\u2018','\u2019','\u201A','\u201B']) >= 0)
            throw new RejectedRequest("Protected locations, destructive commands and shell expansion are unavailable.");
        var powershell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        var pwsh = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"PowerShell\7\pwsh.exe");
        if (shell is "cmd" or "cmd.exe")
        {
            if (!Regex.IsMatch(command, @"^(?:echo [\w .,:/-]+|ver|exit /b [0-9]+)$", RegexOptions.IgnoreCase))
                throw new RejectedRequest("Use the default shell for developer commands. cmd supports literal echo, ver and exit /b.");
            return new(CommandCatalog.PinExecutable(Path.Combine(Environment.SystemDirectory, "cmd.exe")),
                ["/d", "/c", command], false);
        }
        if (shell is not ("" or "pwsh" or "powershell" or "powershell.exe" or "pwsh.exe"))
            throw new RejectedRequest("Select pwsh, powershell or cmd.");
        var host = CommandCatalog.PinExecutable(shell.StartsWith("powershell", StringComparison.Ordinal) ||
            !File.Exists(pwsh) ? powershell : pwsh);
        string[] statements = command.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (statements.Length is 0 or > 8) throw new RejectedRequest("Use a single developer command.");
        var script = new List<string> { "$ErrorActionPreference='Stop'", "[Console]::OutputEncoding=[Text.UTF8Encoding]::new($false)" };
        bool review = false;
        static string Quote(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";
        string Resolve(string path) => paths.Resolve(Path.IsPathFullyQualified(path) || path.StartsWith('~') ||
            Regex.IsMatch(path, @"^(desktop|documents|pictures|downloads)([\\/]|$)", RegexOptions.IgnoreCase)
                ? path : Path.Combine(cwd, path), true).Absolute;
        foreach (var line in statements)
        {
            var matches = Words.Matches(line);
            if (matches.Count == 0 || matches.Sum(m => m.Length) != line.Length) throw new RejectedRequest("Unmatched command quotes.");
            string[] args = matches.Select(m => m.Value.Trim().Trim('"', '\'')).ToArray();
            string name = args[0].ToLowerInvariant();
            string value = string.Join(' ', args.Skip(1));
            if (name is "echo" or "write-output" or "write-host") script.Add("Write-Output " + Quote(value));
            else if (name == "write-error") script.Add("[Console]::Error.WriteLine(" + Quote(value) + ")");
            else if (name == "exit" && int.TryParse(value, out int exit)) script.Add($"exit {exit}");
            else if (name is "start-sleep" or "sleep" && args.Length is 2 or 3 &&
                int.TryParse(args[^1], out int seconds) && seconds is >= 0 and <= 3600)
                script.Add("Start-Sleep " + (args.Length == 3 && args[1].Equals("-Milliseconds", StringComparison.OrdinalIgnoreCase)
                    ? "-Milliseconds " : "-Seconds ") + seconds);
            else if (name is "pwd" or "get-location") script.Add("Get-Location");
            else if (name is "cat" or "type" or "get-content" or "mkdir" or "md" or "copy" or "cp" or "move" or "mv")
                throw new RejectedRequest("Use the corresponding verified file tool for this operation.");
            else
            {
                if (statements.Length != 1 || name is not ("dotnet" or "git" or "node" or "npm" or "npx" or "python" or "python3" or "pip" or "pip3"))
                    throw new RejectedRequest("Unsupported command. Use one installed developer tool without shell operators.");
                string[] tail = args.Skip(1).ToArray();
                if (tail.Any(arg => (name != "dotnet" && arg.StartsWith("-c", StringComparison.Ordinal)) ||
                    (name == "node" && (arg.StartsWith("-p", StringComparison.Ordinal) || arg.StartsWith("--print", StringComparison.Ordinal))) ||
                    arg.StartsWith("-e", StringComparison.Ordinal) || arg.StartsWith("--eval", StringComparison.Ordinal) ||
                    arg.StartsWith("--exec", StringComparison.Ordinal) || arg.StartsWith("--upload-pack", StringComparison.Ordinal) ||
                    arg.StartsWith("--config-env", StringComparison.Ordinal) ||
                    arg.StartsWith('@') && name is not ("npm" or "npx")))
                    throw new RejectedRequest("Inline programs and command overrides are unavailable.");
                for (int i = 0; i < tail.Length; i++)
                {
                    string item = tail[i];
                    if (item.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || item.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!Uri.TryCreate(item, UriKind.Absolute, out var url) || url.UserInfo.Length != 0) throw new RejectedRequest("Invalid URL.");
                        review = true;
                        continue;
                    }
                    if (Regex.IsMatch(item, @"[=:][A-Za-z]:[\\/]") || item.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
                        throw new RejectedRequest("Supply the path as a separate local argument.");
                    if (item.StartsWith('~') || Path.IsPathRooted(item) || item.Contains('\\')) tail[i] = Resolve(item);
                }
                string verb = tail.FirstOrDefault()?.ToLowerInvariant() ?? "";
                if (name == "git" && verb is not ("status" or "log" or "diff" or "show" or "branch" or "rev-parse" or "ls-files" or "init" or "add" or "commit" or "fetch" or "pull" or "switch" or "restore" or "checkout" or "push" or "clone" or "--version"))
                    throw new RejectedRequest("This Git subcommand is outside the supported developer operations.");
                review |= name == "git" && verb is "push" or "checkout" or "restore" or "commit" or "pull" or "switch" ||
                    tail.Any(a => a is "--force" or "-f" or "--global" or "-g" or "publish" or "uninstall");
                if (name is "python" or "python3" && tail.Contains("http.server"))
                {
                    if (paths.IsHome(cwd) || tail is not ["-m", "http.server", ..])
                        throw new RejectedRequest("Use python -m http.server in a specific site directory.");
                    var options = tail.Skip(2).ToList();
                    int bind = options.IndexOf("--bind");
                    if (bind >= 0 && options.ElementAtOrDefault(bind + 1) is "localhost" or "127.0.0.1" or "::1")
                        options.RemoveRange(bind, 2);
                    if (options.Count > 1 || options.Count == 1 &&
                        (!int.TryParse(options[0], out var port) || port is < 1 or > 65535))
                        throw new RejectedRequest("Specify an optional port and use the site folder as cwd. Only loopback is allowed.");
                    tail = ["-m", "http.server", ..options, "--bind", "127.0.0.1"];
                }
                if (name is "python" or "python3" && tail is ["-m", ..] && tail.ElementAtOrDefault(1) is not
                    ("http.server" or "pip" or "pytest" or "unittest" or "compileall" or "venv")) review = true;
                if (tail.Any(a => a.StartsWith("--host", StringComparison.OrdinalIgnoreCase) ||
                    a.StartsWith("--script-shell", StringComparison.OrdinalIgnoreCase) ||
                    a.StartsWith("--registry", StringComparison.OrdinalIgnoreCase) ||
                    a.StartsWith("--config", StringComparison.OrdinalIgnoreCase) && name != "dotnet")) review = true;
                string binary = name is "npm" or "npx" ? "node" : name;
                var program = FindProgram(binary);
                string bin = Path.GetDirectoryName(program.Path)!;
                if (name is "npm" or "npx")
                {
                    string cli = Path.Combine(bin, "node_modules", "npm", "bin", name + "-cli.js");
                    CommandCatalog.EnsureNoReparseSegments(cli);
                    if (!File.Exists(cli)) throw new RejectedRequest("The installed Node toolchain is missing npm.");
                    tail = [cli, ..tail];
                }
                if (name == "git") tail = ["--no-pager", ..tail];
                // Launch the exact pinned developer executable, so the job, output
                // handles and exit status belong directly to the requested program.
                return new(program, tail, review);
            }
        }
        return new(host, ["-NoLogo", "-NonInteractive", "-NoProfile", "-Command", string.Join("; ", script)], review);
    }

    private static PinnedExecutable FindProgram(string name)
    {
        var directories = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';');
        foreach (string raw in directories)
        {
            string dir = raw.Trim(' ', '"');
            if (!Path.IsPathFullyQualified(dir) || dir.StartsWith('\\') || dir.Contains("WindowsApps", StringComparison.OrdinalIgnoreCase) ||
                AuthorizedWorkspace.Within(dir, Path.GetTempPath())) continue;
            string path = Path.Combine(dir, name + ".exe");
            if (File.Exists(path)) return CommandCatalog.PinExecutable(path);
        }
        throw new RejectedRequest("The requested developer tool was not found on the installed PATH.");
    }
}
