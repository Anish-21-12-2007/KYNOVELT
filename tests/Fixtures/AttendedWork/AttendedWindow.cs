using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Threading;
using KYNOVELT.Core;
using KYNOVELT.Desktop;
using KYNOVELT.Providers;
using KYNOVELT.Storage;
using KYNOVELT.Tools;
using Microsoft.Win32.SafeHandles;

namespace KYNOVELT.Acceptance;

internal static class AttendedWindow
{
    private const string Destination = ChatGptPlanClient.ResponsesDestination;
    private static readonly string[] Libraries = ["Core", "Desktop", "Providers", "Security", "Storage", "Tools", "Voice"];

    internal static int Run(string[] args)
    {
        Guid session = default;
        DateTimeOffset deadline = default;
        bool pinsOnly = args is ["pins", _, _];
        if (!pinsOnly && !(args is ["open", _, _, var id, var cutoff] && Guid.TryParseExact(id, "N", out session) &&
            DateTimeOffset.TryParseExact(cutoff, "yyyy-MM-ddTHH:mm:ss'Z'", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out deadline) &&
            deadline > DateTimeOffset.UtcNow && deadline - DateTimeOffset.UtcNow <= TimeSpan.FromHours(1)))
        {
            Console.Error.WriteLine("--attended-work pins <desktop-dir> <tests-dir> | open <desktop-dir> <tests-dir> <session-id> <UTC-deadline>");
            return 2;
        }
        using var directories = new EntryLease();
        var held = new Stack<FileStream>();
        try
        {
            var host = BuildDirectory(AppContext.BaseDirectory);
            var desktop = BuildDirectory(args[1]);
            var tests = BuildDirectory(args[2]);
            if (string.Equals(desktop.Path, tests.Path, StringComparison.OrdinalIgnoreCase)) throw new IOException();
            foreach (string library in Libraries) Verify($"KYNOVELT.{library}.dll", desktop, tests);
            Verify("KYNOVELT.Desktop.Tests.dll", tests);
            if (pinsOnly) return 0;
            try { return Open(session, deadline); }
            catch (Exception)
            {
                Console.Error.WriteLine("Attended host failed. No live result is certified. Inspect only the synthetic session for incomplete cleanup.");
                return 1;
            }

            (string Path, SafeFileHandle Handle) BuildDirectory(string path)
            {
                if (!Path.IsPathFullyQualified(path)) throw new IOException();
                string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
                if (Path.GetPathRoot(full)?.Length != 3 || full.Split('\\').Contains("AI_REFERENCES", StringComparer.OrdinalIgnoreCase)) throw new IOException();
                return (full, directories.AbsoluteDirectory(full));
            }

            void Verify(string name, params (string Path, SafeFileHandle Handle)[] builds)
            {
                string expected = Digest(host);
                if (builds.Any(build => Digest(build) != expected)) throw new IOException();
                Console.WriteLine($"{name} SHA256={expected}");

                string Digest((string Path, SafeFileHandle Handle) build)
                {
                    var handle = WindowsEntries.Open(build.Handle, name, WindowsEntries.Read, false, share: FileShare.Read)!;
                    var input = new FileStream(handle, FileAccess.Read);
                    held.Push(input);
                    EntryLease.Check(handle, Path.Combine(build.Path, name), false);
                    return Convert.ToHexString(SHA256.HashData(input));
                }
            }
        }
        catch (Exception)
        {
            Console.Error.WriteLine("Build pin verification failed: expected distinct local build directories and exact readable binaries. No window opened.");
            return 3;
        }
        finally { while (held.TryPop(out var input)) input.Dispose(); }
    }

    private static int Open(Guid session, DateTimeOffset deadline)
    {
        string sessionRoot = AttendedField.SessionDirectory(session);
        using var lease = new EntryLease();
        var parent = lease.AbsoluteDirectory(sessionRoot);
        var field = AuthorizedWorkspace.Open(AttendedField.WorkspaceDirectory(sessionRoot), writable: false);
        field.Pin(lease);
        if (!AttendedField.IsPrepared(field, session) || deadline <= DateTimeOffset.UtcNow) return 2;
        using var evidence = new StreamWriter(new FileStream(Path.Combine(sessionRoot, "witness.txt"),
            FileMode.CreateNew, FileAccess.Write, FileShare.Read)) { AutoFlush = true };
        void Note(string line) => evidence.WriteLine($"{DateTimeOffset.UtcNow:O} {line}");
        string isolated = Path.Combine(sessionRoot, ".private");
        using var fresh = WindowsEntries.Open(parent, ".private", WindowsEntries.Read, true, create: true)!;
        EntryLease.Check(fresh, isolated, true);
        try
        {
            Environment.SetEnvironmentVariable("TMP", sessionRoot);
            Environment.SetEnvironmentVariable("TEMP", sessionRoot);
            Environment.SetEnvironmentVariable("CODEX_HOME", Path.Combine(isolated, "codex"));
            Environment.SetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER", Path.Combine(isolated, "webview"));
            Environment.SetEnvironmentVariable("WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS", null);
            return Show(field, isolated, deadline, Note);
        }
        finally
        {
            string storePath = Path.Combine(isolated, "app");
            if (Directory.Exists(storePath)) RemovePrivateDirectory(storePath);
            fresh.Dispose();
            RemovePrivateDirectory(isolated);
            Note("Isolated application state removed.");
        }

        void RemovePrivateDirectory(string path)
        {
            if (path != isolated && path != Path.Combine(isolated, "app")) throw new IOException();
            using (var verified = new EntryLease()) verified.AbsoluteDirectory(path);
            Directory.Delete(path, recursive: true);
        }
    }

    private static int Show(AuthorizedWorkspace field, string isolated, DateTimeOffset deadline, Action<string> Note)
    {
        var app = new App(launchWorkspace: false) { ShutdownMode = ShutdownMode.OnMainWindowClose };
        app.InitializeComponent();
        using var oauth = new ChatGptOAuth();
        using var store = new LocalStore(Path.Combine(isolated, "app"));
        var workspace = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, store: store, chatGptOAuth: oauth,
            connect: (_, _) => throw new ArgumentException("Only a session-only ChatGPT plan connection is available in this fixture."),
            listModels: (_, _, _, _) => throw new ArgumentException("BYOK catalogs are disabled in this fixture."),
            probeCodex: _ => throw new IOException("Native Codex is disabled in this fixture."),
            backgroundServices: BackgroundServices.Headless());
        bool stopping = false;
        void Stop(string reason)
        {
            if (stopping) return;
            stopping = true;
            Note(reason);
            workspace.EmergencyStop();
            app.Dispatcher.BeginInvoke(new Action(workspace.RequestExitApplication));
        }
        workspace.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(workspace.RememberChatGpt) && workspace.RememberChatGpt) workspace.RememberChatGpt = false;
            if (workspace.ModeLabel != WorkspaceViewModel.Label(PermissionMode.AskMe)) Stop("Stopped: Ask Me is required.");
        };
        workspace.Form.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(workspace.Form.Remember) && workspace.Form.Remember) workspace.Form.Remember = false;
        };
        workspace.WorkspaceGrants.CollectionChanged += (_, _) =>
        {
            if (workspace.WorkspaceGrants.Any(grant => !Matches(grant))) Stop("Stopped: workspace selection did not match the prepared writable field.");
        };
        bool Matches(AuthorizedWorkspace grant) => grant.Writable && grant.Identity == field.Identity &&
            string.Equals(grant.Root, field.Root, StringComparison.OrdinalIgnoreCase);
        var window = new MainWindow(workspace) { Title = "KYNOVELT | Attended field repair", WindowStartupLocation = WindowStartupLocation.CenterScreen };
        app.MainWindow = window;
        workspace.Input = AttendedField.Objective;
        workspace.Settings.Execute(null);
        var observed = new HashSet<string>(StringComparer.Ordinal);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        void Once(string key, string line) { if (observed.Add(key)) Note(line); }
        timer.Tick += (_, _) =>
        {
            if (DateTimeOffset.UtcNow >= deadline)
            {
                timer.Stop();
                Stop("Deadline reached; requesting production emergency stop and close.");
                return;
            }
            if (!workspace.InWorkMode || workspace.Inspected is not { Started: { } started } run || run.Title != AttendedField.Objective ||
                !workspace.UsingChatGpt || workspace.ActiveProfile?.Config.Destination.AbsoluteUri != Destination ||
                workspace.WorkspaceGrants.Count != 1 || workspace.ActiveWorkspace is not { } grant || !Matches(grant) ||
                workspace.ModeLabel != WorkspaceViewModel.Label(PermissionMode.AskMe)) return;
            Once($"start:{run.Id}", $"Work task={run.Id:D} model-sha256={AttendedField.Digest(workspace.ActiveProfile.Config.Model)} destination={Destination} synthetic-grant=matched");
            foreach (string line in oauth.Diagnostics.Report().Split('\n'))
            {
                var match = Regex.Match(line.TrimEnd('\r'), @"\A(\S+) \+\d+ms Inference (HTTP \d{3}|requestBytes=\d+ tools=\d+ minimal=(?:True|False)|event=response\.completed eventBytes=\d+)\z");
                if (match.Success && DateTimeOffset.TryParse(match.Groups[1].Value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var when) && when >= started)
                    Once($"{run.Id}:{line}", $"{run.Id:D} transport: {match.Groups[2].Value}");
            }
            foreach (var step in run.Steps)
            {
                string name = step.Name is "directory.list" or "file.metadata" or "file.read" or "file.search" or "file.validate_manifest" or
                    "file.create" or "file.edit" or "project.overview" or "project.search_text" or "project.patch" or
                    "website.check" or "source.check" or "objective.verify" or "work.ask_user" ? step.Name : "other";
                string state = Enum.TryParse<ActionState>(step.State, out var action) && Enum.IsDefined(action) ? action.ToString() :
                    Enum.TryParse<ExecutionStatus>(step.State, out var result) && Enum.IsDefined(result) ? result.ToString() : "other";
                Once($"{run.Id}:{step.Id}:{state}", $"{run.Id:D} dispatcher={name} action={step.Id:D} state={state}");
            }
            if (!workspace.Busy && run.Finished.HasValue)
                Once($"end:{run.Id}", $"{run.Id:D} ended state={(Enum.TryParse<ExecutionStatus>(run.State, out var status) && Enum.IsDefined(status) ? status.ToString() : "other")} objective={run.ObjectiveStatus}");
        };
        window.Loaded += (_, _) => { Note("Fresh WPF host opened; no grant, sign-in or task submitted by host."); timer.Start(); };
        window.Closed += (_, _) => { timer.Stop(); Note("Window closed."); };
        return app.Run(window);
    }
}
