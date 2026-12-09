using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Input;
using KYNOVELT.Core;
using KYNOVELT.Security;
using KYNOVELT.Tools;

namespace KYNOVELT.Desktop;

internal sealed class ApplicationCatalogItem : Observable
{
    private readonly ApprovedApplicationEntry entry;
    private readonly Func<string, bool, bool> setApproval;
    private readonly Func<bool> canEdit;
    private bool isApproved;

    public ApplicationCatalogItem(
        ApprovedApplicationEntry entry,
        Func<string, bool, bool> setApproval,
        Func<bool> canEdit)
    {
        this.entry = entry;
        this.setApproval = setApproval;
        this.canEdit = canEdit;
        isApproved = entry.ApprovedByUser;
    }

    public string Id => entry.Id;
    public string DisplayName => entry.DisplayName;
    public string ExecutablePath => entry.AppUserModelId ?? entry.ExecutablePath;
    public string Sha256 => entry.Sha256;
    public bool Available => entry.Available;
    public string Source => entry.Source;
    public string AvailabilityLabel => entry.Available ? "Available" : "Unavailable";
    public string Sha256Display => string.IsNullOrWhiteSpace(entry.Sha256) ? "Unavailable" : entry.Sha256;
    public bool CanApprove => Available && canEdit();

    public bool IsApproved
    {
        get => isApproved;
        set
        {
            if (!CanApprove)
            {
                Changed();
                return;
            }
            if (isApproved == value) return;
            if (setApproval(entry.Id, value))
            {
                isApproved = value;
                Changed();
            }
            else
            {
                Changed();
            }
        }
    }

    public void NotifyCanApproveChanged() => Changed(nameof(CanApprove));
}

internal sealed partial class WorkspaceViewModel
{
    private ProcessSessionRegistry processRegistry = new();
    private CommandCatalog commandCatalog = CommandCatalog.CreateDefault();
    private ApplicationCatalog applicationCatalog = ApplicationCatalog.DiscoverDefault();
    private ProcessExecutionService processService = null!;
    private readonly CancellationTokenSource applicationDiscoveryLifetime = new();
    private readonly SessionApplicationApprovals applicationApprovals = new();
    private Task<ApplicationCatalog>? applicationDiscovery;

    private bool allowTerminalExecution;
    private bool shareTerminalOutput;
    private bool allowApplicationControl;
    private string terminalNotice = "";
    private TrackedProcessSnapshot? selectedProcess;

    public ObservableCollection<CommandCatalogEntry> CommandCatalogEntries { get; } = [];
    public ObservableCollection<ApplicationCatalogItem> ApplicationCatalogItems { get; } = [];
    private string appFilter = "";
    public string AppFilter
    {
        get => appFilter;
        set { if (Set(ref appFilter, value)) Changed(nameof(VisibleApplications)); }
    }
    public IEnumerable<ApplicationCatalogItem> VisibleApplications => ApplicationCatalogItems.Where(a =>
        a.Id.Contains(AppFilter.Trim(), StringComparison.OrdinalIgnoreCase) ||
        a.DisplayName.Contains(AppFilter.Trim(), StringComparison.OrdinalIgnoreCase));

    public ObservableCollection<TrackedProcessSnapshot> TrackedProcesses { get; } = [];

    public Command ApprovePending { get; private set; } = null!;
    public Command DenyPending { get; private set; } = null!;
    public Command AlwaysAllowApplication { get; private set; } = null!;
    public bool ShowApplicationLaunchReview => CanReview && pending?.Action.Tool == "application.launch";
    public bool CanAlwaysAllowApplication => automaticAppDiscovery != null && CanReview &&
        pending is { } request && authority?.CanRememberApplication(request.Action) == true;

    public string IsolationLimitationsSummary =>
        "A Windows Job Object limits process lifetime and count. It does not isolate files, network, registry or credentials.";

    public string TerminalWorkingDirectoryLabel => ActiveWorkspace?.Root ?? "Temporary session workspace";
    public string TerminalNotice { get => terminalNotice; private set => Set(ref terminalNotice, value); }
    public bool CanConfigureTerminal => Editable && !stopped;
    public bool CanShareTerminalOutput => CanConfigureTerminal && allowTerminalExecution;

    public bool AllowTerminalExecution
    {
        get => allowTerminalExecution;
        set
        {
            if (!CanConfigureTerminal) return;
            if (!Set(ref allowTerminalExecution, value)) return;
            if (!value && shareTerminalOutput)
            {
                shareTerminalOutput = false;
                Changed(nameof(ShareTerminalOutput));
            }
            Changed(nameof(CanShareTerminalOutput));
            Changed(nameof(DevToolchainCapabilityLabel));
            Changed(nameof(HasAnyDevCapability));
            Changed(nameof(ActiveScopeSummary));
            Changed(nameof(HasActiveScopes));
            CommandManager.InvalidateRequerySuggested();
        }
    }

    public bool ShareTerminalOutput
    {
        get => shareTerminalOutput;
        set
        {
            if (!CanConfigureTerminal) return;
            bool next = value && allowTerminalExecution;
            Set(ref shareTerminalOutput, next);
        }
    }

    public bool AllowApplicationControl
    {
        get => allowApplicationControl;
        set
        {
            if (!CanConfigureTerminal) return;
            if (Set(ref allowApplicationControl, value))
                CommandManager.InvalidateRequerySuggested();
        }
    }

    public TrackedProcessSnapshot? SelectedProcess
    {
        get => selectedProcess;
        set
        {
            if (Set(ref selectedProcess, value))
                NotifySelectedProcessProperties();
        }
    }

    public bool HasSelectedProcess => selectedProcess != null;
    public bool NoSelectedProcess => selectedProcess == null;
    public bool HasTrackedProcesses => TrackedProcesses.Count > 0;
    public bool NoTrackedProcesses => !HasTrackedProcesses;
    public bool SelectedProcessIsApplication => selectedProcess?.IsApplication == true;
    public bool CanControlSelectedProcess => Editable && !stopped && selectedProcess != null;
    public bool CanFocusSelectedApplication => CanControlSelectedProcess && selectedProcess is { IsApplication: true, LifecycleState: "Running" };
    public bool CanCloseSelectedApplication => CanControlSelectedProcess && selectedProcess is { IsApplication: true, LifecycleState: "Running" };
    public bool CanStopSelectedProcess => CanControlSelectedProcess && selectedProcess is { LifecycleState: "Running" };

    public string SelectedProcessExitCodeText =>
        selectedProcess?.ExitCode is { } code ? code.ToString() : "Running / n/a";

    public string SelectedProcessJobStatus =>
        selectedProcess == null ? "" : selectedProcess.InJobObject ? "In session Job Object (lifecycle only)" : "Not in Job Object";

    public string SelectedProcessStdoutHeader => FormatStreamHeader("Stdout",
        selectedProcess?.StdoutBytes ?? 0,
        selectedProcess?.StdoutTruncated ?? false,
        selectedProcess?.OutputRedacted ?? false);

    public string SelectedProcessStderrHeader => FormatStreamHeader("Stderr",
        selectedProcess?.StderrBytes ?? 0,
        selectedProcess?.StderrTruncated ?? false,
        selectedProcess?.OutputRedacted ?? false);

    internal ProcessSessionRegistry TerminalRegistry => processRegistry;
    internal CommandCatalog ActiveCommandCatalog => commandCatalog;
    internal ApplicationCatalog ActiveApplicationCatalog => applicationCatalog;

    public Command RefreshInstalledApps { get; private set; } = null!;

    private void InitializeTerminal()
    {
        RefreshInstalledApps = new(() => _ = DiscoverInstalledAppsAsync(), () => CanConfigureTerminal);
        ApprovePending = new(() => Decide(pending, true), () => CanReview);
        DenyPending = new(() => Decide(pending, false), () => CanReview);
        AlwaysAllowApplication = new(() => CompleteReview(pending, true, null, rememberApplication: true),
            () => CanAlwaysAllowApplication && ForegroundGraphics);
        processService = new ProcessExecutionService(processRegistry, ContainsSessionSecret);
        processRegistry.Changed += OnProcessRegistryChanged;
        RebuildTerminalCatalogs();
        SyncTrackedProcesses();
    }

    private async Task DiscoverInstalledAppsAsync()
    {
        if (!CanConfigureTerminal || applicationDiscovery is { IsCompleted: false }) return;
        var token = applicationDiscoveryLifetime.Token;
        var previous = applicationCatalog;
        TerminalNotice = "Discovering installed Windows applications.";
        applicationDiscovery = Task.Run(() =>
        {
            try { return (automaticAppDiscovery ?? ApplicationCatalog.DiscoverInstalled)(token); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or RejectedRequest or
                InvalidOperationException or System.Security.SecurityException or System.Runtime.InteropServices.COMException)
            { return previous; }
        }, token);
        try
        {
            var discovered = await applicationDiscovery;
            token.ThrowIfCancellationRequested();
            if (closing || !ReferenceEquals(previous, applicationCatalog)) return;
            var approved = applicationCatalog.Entries.Where(e => e.ApprovedByUser).ToArray();
            foreach (var entry in discovered.Entries)
                if (approved.Any(a => a.Id == entry.Id && a.Kind == entry.Kind &&
                    a.ExecutablePath == entry.ExecutablePath && a.Sha256 == entry.Sha256 &&
                    a.AppUserModelId == entry.AppUserModelId))
                    discovered.SetApproval(entry.Id, true);
            applicationCatalog = discovered;
            RebuildTerminalCatalogs();
            TerminalNotice = ReferenceEquals(previous, discovered)
                ? "Windows application discovery could not finish. The previous catalog is still available."
                : $"Found {applicationCatalog.Entries.Count(e => e.Available)} installed applications.";
        }
        catch (OperationCanceledException) { TerminalNotice = "Application discovery cancelled."; }
        catch (Exception) { TerminalNotice = "Windows application discovery could not finish. The previous catalog is still available."; }
    }

    private void RebuildTerminalCatalogs()
    {
        CommandCatalogEntries.Clear();
        foreach (var entry in commandCatalog.Entries)
            CommandCatalogEntries.Add(entry);

        ApplicationCatalogItems.Clear();
        foreach (var entry in applicationCatalog.Entries)
            ApplicationCatalogItems.Add(new ApplicationCatalogItem(entry, SetApplicationApproval, () => CanConfigureTerminal));
        Changed(nameof(VisibleApplications));
    }

    private bool SetApplicationApproval(string appId, bool approved)
    {
        if (!CanConfigureTerminal) return false;
        try
        {
            TerminalNotice = "";
            var updated = applicationCatalog.SetApproval(appId, approved);
            if (updated && !approved && enrolledWindows.Any(w => !w.Identity.BuiltIn)) RevokeDesktopWindows();
            return updated;
        }
        catch (RejectedRequest ex)
        {
            TerminalNotice = ex.Message;
            return false;
        }
    }

    private void NotifyTerminalStateChanged()
    {
        foreach (var item in ApplicationCatalogItems)
            item.NotifyCanApproveChanged();
        NotifySelectedProcessProperties();
    }

    private void NotifySelectedProcessProperties()
    {
        Changed(nameof(HasSelectedProcess));
        Changed(nameof(NoSelectedProcess));
        Changed(nameof(SelectedProcessIsApplication));
        Changed(nameof(CanControlSelectedProcess));
        Changed(nameof(CanFocusSelectedApplication));
        Changed(nameof(CanCloseSelectedApplication));
        Changed(nameof(CanStopSelectedProcess));
        Changed(nameof(SelectedProcessExitCodeText));
        Changed(nameof(SelectedProcessJobStatus));
        Changed(nameof(SelectedProcessStdoutHeader));
        Changed(nameof(SelectedProcessStderrHeader));
        CommandManager.InvalidateRequerySuggested();
    }

    private static string FormatStreamHeader(string label, long bytes, bool truncated, bool redacted)
    {
        var details = new List<string> { $"{bytes:N0} bytes" };
        if (truncated) details.Add("truncated at 64 KiB local cap");
        if (redacted) details.Add("sensitive patterns scrubbed");
        return $"{label} ({string.Join(" · ", details)})";
    }

    private void OnProcessRegistryChanged()
    {
        if (closing || ui.HasShutdownStarted) return;
        try
        {
            if (ui.CheckAccess()) SyncTrackedProcesses();
            else _ = ui.BeginInvoke(SyncTrackedProcesses);
        }
        catch (Exception) when (closing || ui.HasShutdownStarted)
        {
        }
    }

    private void SyncTrackedProcesses()
    {
        if (closing || processRegistry.IsDisposed) return;

        Guid? currentId = selectedProcess?.AuraProcessId;
        var snapshots = processRegistry.Snapshot().Reverse().ToList();

        TrackedProcesses.Clear();
        foreach (var snapshot in snapshots)
            TrackedProcesses.Add(snapshot);

        Changed(nameof(HasTrackedProcesses));
        Changed(nameof(NoTrackedProcesses));

        TrackedProcessSnapshot? next = currentId is { } id
            ? snapshots.FirstOrDefault(s => s.AuraProcessId == id)
            : null;
        next ??= snapshots.FirstOrDefault();

        if (!Equals(selectedProcess, next))
        {
            selectedProcess = next;
            Changed(nameof(SelectedProcess));
        }
        NotifySelectedProcessProperties();
    }

    internal void UseTerminalCatalogs(
        CommandCatalog? commands = null,
        ApplicationCatalog? applications = null,
        ProcessSessionRegistry? registry = null)
    {
        ui.VerifyAccess();
        if (!Editable) return;

        if (commands != null) commandCatalog = commands;
        if (applications != null) { applicationCatalog = applications; applicationDiscovery = null; }
        if (registry != null && !ReferenceEquals(registry, processRegistry))
        {
            processRegistry.Changed -= OnProcessRegistryChanged;
            processRegistry.Dispose();
            processRegistry = registry;
            processRegistry.Changed += OnProcessRegistryChanged;
            processService = new ProcessExecutionService(processRegistry, ContainsSessionSecret);
        }

        RebuildTerminalCatalogs();
        SyncTrackedProcesses();
        Refresh();
    }

    internal Task RefreshProcessStatusAsync() => RunLocalProcessControlAsync("Refreshing process status", async (selected, token) =>
    {
        var outcome = await Task.Run(() => processService.QueryStatusAsync(selected.AuraProcessId, token), token);
        TerminalNotice = outcome.OutcomeDetail;
    });

    internal Task FocusSelectedApplicationAsync()
    {
        if (SelectedProcess is not { IsApplication: true }) return Task.CompletedTask;
        return RunLocalProcessControlAsync("Focusing application", async (selected, token) =>
        {
            var outcome = await Task.Run(() => processService.FocusApplicationAsync(selected.AuraProcessId, token), token);
            TerminalNotice = outcome.Outcome;
        });
    }

    internal Task CloseSelectedApplicationAsync()
    {
        if (SelectedProcess is not { IsApplication: true }) return Task.CompletedTask;
        return RunLocalProcessControlAsync("Closing application", async (selected, token) =>
        {
            var outcome = await Task.Run(() => processService.CloseApplicationAsync(selected.AuraProcessId, waitMs: 2500, token), token);
            TerminalNotice = outcome.Outcome;
        });
    }

    internal Task StopSelectedProcessAsync(Func<bool>? confirmStop = null)
    {
        if (!CanControlSelectedProcess || SelectedProcess is not { LifecycleState: "Running" }) return Task.CompletedTask;
        if (confirmStop != null && !confirmStop()) return Task.CompletedTask;
        return RunLocalProcessControlAsync("Stopping process", async (selected, token) =>
        {
            var outcome = await Task.Run(() => processService.StopProcessAsync(selected.AuraProcessId, token), token);
            TerminalNotice = outcome.Outcome;
        });
    }

    private Task RunLocalProcessControlAsync(string activityText, Func<TrackedProcessSnapshot, CancellationToken, Task> action)
    {
        ui.VerifyAccess();
        if (!CanControlSelectedProcess || SelectedProcess is not { } selected) return Task.CompletedTask;
        return operation = ExecuteControl();

        async Task ExecuteControl()
        {
            Begin(activityText);
            TerminalNotice = "";
            try { await action(selected, cancel!.Token); }
            catch (RejectedRequest ex) { TerminalNotice = ex.Message; }
            catch (OperationCanceledException) { TerminalNotice = "Process operation cancelled."; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
            { TerminalNotice = ex.Message; }
            finally { End(); }
        }
    }
}
