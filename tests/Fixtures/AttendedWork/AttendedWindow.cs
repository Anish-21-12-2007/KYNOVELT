#if ATTENDED_WINDOW || STANDALONE_FIELD_CHECK
global using System;
global using System.Collections.Generic;
global using System.IO;
global using System.Linq;
#endif

#if ATTENDED_WINDOW
using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Threading;
using KYNOVELT.Core;
using KYNOVELT.Desktop;
using KYNOVELT.Providers;
using KYNOVELT.Storage;

namespace KYNOVELT.Acceptance;

internal static class AttendedWindow
{
    private const string Destination = "https://api.openai.com/v1/responses";
    private static readonly string[] Libraries = ["Core", "Desktop", "Providers", "Security", "Storage", "Tools", "Voice"];

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length < 2 || args[1] is not ("Release" or "Debug")) return 2;
        foreach (string library in Libraries)
        {
            string file = $"KYNOVELT.{library}.dll";
            string digest = Hash(Path.Combine(AppContext.BaseDirectory, file));
            if (digest != Hash(Path.Combine("src", "KYNOVELT.Desktop", "bin", args[1], "net10.0-windows", file)) ||
                digest != Hash(Path.Combine("tests", "KYNOVELT.Desktop.Tests", "bin", args[1], "net10.0-windows", file)))
            {
                Console.Error.WriteLine($"Build mismatch: {file}. No window opened.");
                return 3;
            }
            Console.WriteLine($"{file} SHA256={digest}");
        }
        if (args is ["pins", _]) return 0;
        if (args is not ["open", _, var key, var cutoff] || !Guid.TryParseExact(key, "N", out var session) ||
            !DateTimeOffset.TryParseExact(cutoff, "yyyy-MM-ddTHH:mm:ss'Z'", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var deadline) ||
            deadline <= DateTimeOffset.UtcNow || deadline - DateTimeOffset.UtcNow > TimeSpan.FromHours(1)) return 2;
        return Open(session, deadline);
    }

    private static string Hash(string path)
    {
        using var input = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(input));
    }

    private static int Open(Guid session, DateTimeOffset deadline)
    {
        string bundle = Path.GetFileName(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory));
        string field = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonDocuments), bundle, $"KYNOVELT-field-{session:N}");
        if (!Directory.Exists(field)) return 2;
        using var evidence = new StreamWriter(new FileStream(Path.Combine(AppContext.BaseDirectory, $"witness-{session:N}.txt"),
            FileMode.CreateNew, FileAccess.Write, FileShare.Read)) { AutoFlush = true };
        void Note(string line) => evidence.WriteLine($"{DateTimeOffset.UtcNow:O} {line}");
        string isolated = Directory.CreateTempSubdirectory("KYNOVELT-attended-state-").FullName;
        string temporary = Directory.CreateDirectory(Path.Combine(isolated, "temp")).FullName;
        Environment.SetEnvironmentVariable("TMP", temporary);
        Environment.SetEnvironmentVariable("TEMP", temporary);
        Environment.SetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER", Path.Combine(isolated, "webview"));
        var app = new App(launchWorkspace: false) { ShutdownMode = ShutdownMode.OnMainWindowClose };
        app.InitializeComponent();
        var oauth = new ChatGptOAuth();
        var workspace = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, store: new LocalStore(Path.Combine(isolated, "app")), chatGptOAuth: oauth);
        var window = new MainWindow(workspace) { Title = "KYNOVELT | Attended field repair", WindowStartupLocation = WindowStartupLocation.CenterScreen };
        app.MainWindow = window;
        workspace.Input = Program.Objective;
        workspace.Settings.Execute(null);
        var observed = new HashSet<string>(StringComparer.Ordinal);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        void Once(string key, string line) { if (observed.Add(key)) Note(line); }
        timer.Tick += (_, _) =>
        {
            if (DateTimeOffset.UtcNow >= deadline)
            {
                timer.Stop();
                Note("Deadline reached; requesting production emergency stop and close.");
                workspace.Emergency.Execute(null);
                window.Close();
                return;
            }
            if (workspace.Inspected is not { Started: { } started } run || run.Title != Program.Objective ||
                !workspace.UsingChatGpt || workspace.ActiveProfile?.Config.Destination.AbsoluteUri != Destination ||
                workspace.WorkspaceGrants.Count != 1 || workspace.ActiveWorkspace is not { Writable: true } grant ||
                !string.Equals(grant.Root, field, StringComparison.OrdinalIgnoreCase)) return;
            string model = workspace.ActiveProfile.Config.Model;
            Once($"start:{run.Id}", $"Work task={run.Id:D} model={(Regex.IsMatch(model, @"\A[a-zA-Z0-9._-]{1,100}\z") ? model : "unlisted-label")} destination={Destination} synthetic-grant=matched");
            foreach (string line in oauth.Diagnostics.Report().Split('\n'))
            {
                var match = Regex.Match(line, @"\A(\S+) \+\d+ms Inference (HTTP \d{3}|requestBytes=\d+ tools=\d+ minimal=(?:True|False)|event=response\.completed eventBytes=\d+)\z");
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
#endif
