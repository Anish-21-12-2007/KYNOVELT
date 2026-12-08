using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Text;
using KYNOVELT.Core;
using KYNOVELT.Storage;
using KYNOVELT.Tools;

namespace KYNOVELT.Desktop;

internal sealed class ProjectRows<T> : ObservableCollection<T>
{
    public void ReplaceAll(IEnumerable<T> values)
    {
        CheckReentrancy();
        Items.Clear();
        foreach (var value in values) Items.Add(value);
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}

internal sealed partial class WorkspaceViewModel
{
    internal const int ProjectContextMaxBytes = 32 * 1024;

    private readonly Dictionary<string, Dictionary<Guid, AgentAction>> projectSessionActions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Dictionary<long, ExecutionEvent>> projectSessionEvents = new(StringComparer.OrdinalIgnoreCase);

    private AuthorizedWorkspace? lastProjectWorkspace;
    private SessionProfile? lastProjectProfile;
    private ThreadItem? lastProjectThread;

    private ProjectDetectionResult? currentProjectDetection;
    private ProjectIndexSnapshot? currentProjectIndex;
    private ProjectIndexedFile? selectedProjectFile;
    private ProjectFilePreview? projectPreview;
    private string projectSearchQuery = "";
    private string projectSearchSummary = "";
    private bool includeProjectContext;
    private IReadOnlyList<string> lastContextExcluded = [];
    private long? lastBuiltContextBytes;
    private ProjectChangeRecord? selectedProjectChange;
    private GitStatusResult? projectGitStatus;
    private GitFileChange? selectedGitChange;
    private string projectGitDiffText = "";
    private string projectGitDiffSummary = "";
    private string projectNotice = "";
    private string newProjectFolderName = "";
    private string newProjectTemplate = "DotNet";
    private string activeProjectTab = "Explorer";
    private bool deferProjectSnapshot;

    public ProjectRows<ProjectTreeNode> ProjectTreeItems { get; } = [];
    public ProjectRows<ProjectIndexedFile> ProjectFiles { get; } = [];
    public ObservableCollection<ProjectTextMatch> ProjectSearchResults { get; } = [];
    public ProjectRows<ProjectContextSelectionItem> ProjectContextSelections { get; } = [];
    public ObservableCollection<ProjectChangeRecord> ProjectChanges { get; } = [];

    public IReadOnlyList<string> ProjectTemplates { get; } = ["DotNet", "Python", "JavaScript", "Generic"];

    public IProjectWorkspaceContext? CurrentProjectContext { get; private set; }
    public ProjectDetectionResult? CurrentProjectDetection { get => currentProjectDetection; private set => Set(ref currentProjectDetection, value); }
    public ProjectFilePreview? ProjectPreview { get => projectPreview; private set => Set(ref projectPreview, value); }
    public GitStatusResult? ProjectGitStatus { get => projectGitStatus; private set => Set(ref projectGitStatus, value); }

    public string ActiveProjectTab
    {
        get => activeProjectTab;
        private set
        {
            if (!Set(ref activeProjectTab, value)) return;
            Changed(nameof(InProjectExplorerTab));
            Changed(nameof(InProjectSearchTab));
            Changed(nameof(InProjectChangesTab));
            Changed(nameof(InProjectGitContextTab));
        }
    }

    public bool InProjectExplorerTab => activeProjectTab == "Explorer";
    public bool InProjectSearchTab => activeProjectTab == "Search";
    public bool InProjectChangesTab => activeProjectTab == "Changes";
    public bool InProjectGitContextTab => activeProjectTab == "GitContext";

    public void SelectProjectTab(string tab)
    {
        if (tab is "Explorer" or "Search" or "Changes" or "GitContext")
            ActiveProjectTab = tab;
    }

    public ProjectIndexedFile? SelectedProjectFile
    {
        get => selectedProjectFile;
        set
        {
            if (Set(ref selectedProjectFile, value))
                Changed(nameof(HasSelectedProjectFile));
        }
    }

    public bool HasSelectedProjectFile => selectedProjectFile != null;

    public string ProjectSearchQuery
    {
        get => projectSearchQuery;
        set => Set(ref projectSearchQuery, value ?? "");
    }

    public string ProjectSearchSummary
    {
        get => projectSearchSummary;
        private set => Set(ref projectSearchSummary, value);
    }

    public bool HasProjectSearchResults => ProjectSearchResults.Count > 0;
    public bool NoProjectSearchResults => ProjectSearchResults.Count == 0;

    public bool CanConfigureProjectContext => Editable && !stopped && ActiveWorkspace != null;

    public bool IncludeProjectContext
    {
        get => includeProjectContext;
        set
        {
            if (value && !CanConfigureProjectContext)
            {
                Changed();
                return;
            }
            if (Set(ref includeProjectContext, value))
                NotifyProjectContextLabels();
        }
    }

    public string ProjectContextDestination =>
        profile?.Config.Destination.AbsoluteUri ?? "No active provider destination";

    public string ProjectContextBytesLabel
    {
        get
        {
            var selected = ProjectContextSelections.Where(s => s.IsSelected && !s.IsSecretCandidate).ToArray();
            if (selected.Length == 0)
                return $"0 / {ProjectContextMaxBytes:N0} bytes (0 files selected)";
            long estimated = selected.Sum(s => s.Bytes);
            string built = lastBuiltContextBytes is { } b ? $" · last snapshot {b:N0} B" : "";
            return $"{estimated:N0} / {ProjectContextMaxBytes:N0} bytes ({selected.Length} file(s) selected){built}";
        }
    }

    public string ProjectContextExcludedLabel
    {
        get
        {
            var parts = new List<string>();
            if (lastContextExcluded.Count > 0)
                parts.Add("Excluded from context: " + string.Join(", ", lastContextExcluded));
            if (currentProjectIndex is { ExcludedDirectories.Count: > 0 } idx)
                parts.Add("Excluded folders: " + string.Join(", ", idx.ExcludedDirectories));
            if (currentProjectIndex is { SkippedBinaryOrProtected: > 0 } skipped)
                parts.Add($"{skipped.SkippedBinaryOrProtected} binary/protected entry(s) skipped");
            if (parts.Count == 0)
                parts.Add("Secret files (.env, keys, credentials) are excluded automatically.");
            return string.Join(" · ", parts);
        }
    }

    public bool HasProjectContextSelections => ProjectContextSelections.Count > 0;

    public ProjectChangeRecord? SelectedProjectChange
    {
        get => selectedProjectChange;
        set
        {
            if (Set(ref selectedProjectChange, value))
                NotifySelectedProjectChange();
        }
    }

    public bool HasProjectChanges => ProjectChanges.Count > 0;
    public bool NoProjectChanges => ProjectChanges.Count == 0;
    public bool HasSelectedProjectChange => selectedProjectChange != null;
    public bool CanRestoreSelectedProjectChange =>
        Editable && !stopped && ActiveWorkspace is { Writable: true } &&
        selectedProjectChange is { RecoveryAvailable: true, RecoveryId: not null };

    public string SelectedProjectChangeStageLabel =>
        selectedProjectChange is { } c ? FormatVerificationStage(c.Stage) : "";

    public string SelectedProjectChangeCountsLabel =>
        selectedProjectChange?.Diff is { } d
            ? $"+{d.AddedCount} / -{d.RemovedCount}{(d.Truncated ? " (truncated)" : "")}"
            : "No line diff";

    public string SelectedProjectChangeRecoveryLabel =>
        selectedProjectChange switch
        {
            null => "",
            { RecoveryAvailable: true, RecoveryId: { } id } => $"Recovery available ({id})",
            { RecoveryId: { } id } => $"Recovery record {id} (not available for restoration)",
            _ => "No recovery record"
        };

    public string SelectedProjectChangeDiffText =>
        selectedProjectChange == null
            ? ""
            : selectedProjectChange.Diff?.UnifiedText is { Length: > 0 } text
                ? text
                : selectedProjectChange.DiffError ?? "No unified text diff recorded for this change.";

    public GitFileChange? SelectedGitChange
    {
        get => selectedGitChange;
        set
        {
            if (Set(ref selectedGitChange, value))
                Changed(nameof(HasSelectedGitChange));
        }
    }

    public bool HasSelectedGitChange => selectedGitChange != null;
    public bool HasProjectGitStatus => projectGitStatus != null;
    public bool HasProjectGitChanges => projectGitStatus is { Changes.Count: > 0 };
    public bool HasProjectGitCommits => projectGitStatus is { RecentCommits.Count: > 0 };
    public IReadOnlyList<GitFileChange> ProjectGitChanges => projectGitStatus?.Changes ?? [];
    public IReadOnlyList<GitCommitSummary> ProjectGitCommits => projectGitStatus?.RecentCommits ?? [];

    public string ProjectGitBranchLabel => projectGitStatus switch
    {
        null => "Not inspected",
        { Available: false } => projectGitStatus.UnavailableReason ?? "Git is unavailable",
        { IsRepository: false } => projectGitStatus.UnavailableReason ?? "Not a Git repository",
        { RootVerified: false } => projectGitStatus.UnavailableReason ?? "Git repository root does not match workspace",
        _ => $"{(string.IsNullOrWhiteSpace(projectGitStatus.Branch) ? "(unknown)" : projectGitStatus.Branch)}{(projectGitStatus.DetachedHead ? " (detached)" : "")}"
    };

    public string ProjectGitDiffText
    {
        get => projectGitDiffText;
        private set => Set(ref projectGitDiffText, value);
    }

    public string ProjectGitDiffSummary
    {
        get => projectGitDiffSummary;
        private set => Set(ref projectGitDiffSummary, value);
    }

    public string ProjectNotice
    {
        get => projectNotice;
        private set => Set(ref projectNotice, value);
    }

    public string BuildTestPolicyText => ProjectDetector.DisabledBuildTestSummary;

    public string NewProjectFolderName
    {
        get => newProjectFolderName;
        set
        {
            if (Set(ref newProjectFolderName, value ?? ""))
                Changed(nameof(CanCreateStarterProject));
        }
    }

    public string NewProjectTemplate
    {
        get => newProjectTemplate;
        set => Set(ref newProjectTemplate, string.IsNullOrWhiteSpace(value) ? "DotNet" : value);
    }

    public bool HasWritableWorkspace => ActiveWorkspace is { Writable: true };
    public bool NoWorkspace => ActiveWorkspace == null;
    public bool CanCreateStarterProject => Editable && !stopped && HasWritableWorkspace && !string.IsNullOrWhiteSpace(newProjectFolderName);

    public bool HasProjectDetection => currentProjectDetection != null;
    public string ProjectKindLabel => currentProjectDetection?.PrimaryKind ?? "No project analyzed";
    public string ProjectLanguagesLabel => currentProjectDetection is { Languages.Count: > 0 } d ? string.Join(", ", d.Languages) : "None";
    public string ProjectFrameworksLabel => currentProjectDetection is { Frameworks.Count: > 0 } d ? string.Join(", ", d.Frameworks) : "None";
    public string ProjectMarkersLabel => currentProjectDetection is { Markers.Count: > 0 } d ? string.Join(", ", d.Markers) : "None";
    public string ProjectWarningsLabel => currentProjectDetection is { Warnings.Count: > 0 } d ? string.Join(" · ", d.Warnings) : "";
    public bool HasProjectWarnings => !string.IsNullOrWhiteSpace(ProjectWarningsLabel);

    public string ProjectIndexSummaryLabel => currentProjectIndex == null
        ? "No indexed files"
        : $"{currentProjectIndex.Files.Count} indexed file(s){(currentProjectIndex.Truncated ? " (capped)" : "")} · {currentProjectIndex.ExcludedDirectories.Count} excluded folder(s)";

    public bool HasProjectPreview => projectPreview != null;
    public string ProjectPreviewContent => projectPreview?.Content ?? "";
    public string ProjectPreviewHeader => projectPreview is { } p
        ? $"{p.RelativePath} · Lines {p.StartLine}–{p.StartLine + Math.Max(0, p.LineCount - 1)} of {p.TotalLines} · {p.TotalBytes:N0} B · {p.EncodingName}{(p.HasBom ? " (BOM)" : "")} · SHA-256 {p.Sha256}"
        : "Select a file to inspect with 1-based line numbers.";

    public string ProjectPreviewNotice => projectPreview switch
    {
        { SecretWithheld: true } => "Preview withheld: suspected credentials or session secret detected.",
        { Redacted: true } => "Sensitive patterns were scrubbed from this local preview.",
        { Truncated: true } => "Preview truncated at local size/line limit.",
        _ => ""
    };

    public bool HasProjectPreviewNotice => !string.IsNullOrWhiteSpace(ProjectPreviewNotice);

    internal static string FormatVerificationStage(VerificationStage stage) => stage switch
    {
        VerificationStage.Proposed => "Proposed",
        VerificationStage.Approved => "Approved",
        VerificationStage.Applied => "Applied",
        VerificationStage.FilesystemVerified => "Filesystem verified",
        VerificationStage.BuildVerified => "Build verified",
        VerificationStage.TestVerified => "Test verified",
        VerificationStage.PartiallyCompleted => "Partially completed",
        VerificationStage.Rejected => "Rejected",
        _ => "Uncertain"
    };

    private void InitializeProject()
    {
        lastProjectWorkspace = activeWorkspace;
        lastProjectProfile = profile;
        lastProjectThread = thread;
    }

    private void ResetProjectContextConsent()
    {
        if (includeProjectContext)
        {
            includeProjectContext = false;
            Changed(nameof(IncludeProjectContext));
        }
        lastContextExcluded = [];
        lastBuiltContextBytes = null;
        NotifyProjectContextLabels();
    }

    private void SyncProjectState()
    {
        bool profileChanged = !ReferenceEquals(lastProjectProfile, profile);
        bool threadChanged = !ReferenceEquals(lastProjectThread, thread);
        bool workspaceChanged = !ReferenceEquals(lastProjectWorkspace, activeWorkspace);

        if (profileChanged)
        {
            lastProjectProfile = profile;
            ResetProjectContextConsent();
        }
        if (threadChanged)
        {
            lastProjectThread = thread;
            ResetProjectContextConsent();
        }
        if (workspaceChanged)
        {
            lastProjectWorkspace = activeWorkspace;
            ClearEditorWorkspace();
            ResetProjectContextConsent();
            ClearProjectInspectionData();
            if (!deferProjectSnapshot && activeWorkspace != null)
                LoadProjectSnapshotCore(activeWorkspace);
        }
    }

    private void ClearProjectInspectionData()
    {
        CurrentProjectContext = null;
        CurrentProjectDetection = null;
        currentProjectIndex = null;
        ProjectTreeItems.Clear();
        ProjectFiles.Clear();
        SelectedProjectFile = null;
        ProjectSearchResults.Clear();
        ProjectSearchSummary = "";
        ProjectPreview = null;
        ProjectContextSelections.Clear();
        ProjectChanges.Clear();
        SelectedProjectChange = null;
        ProjectGitStatus = null;
        SelectedGitChange = null;
        ProjectGitDiffText = "";
        ProjectGitDiffSummary = "";
        NotifyProjectMetadata();
    }

    internal bool OpenProjectFolder(string path, bool writable) => GrantProjectFolder(path, writable) &&
        PublishOpenedProject(ActiveWorkspace!);

    private bool GrantProjectFolder(string path, bool writable)
    {
        ui.VerifyAccess();
        if (!Editable || stopped || string.IsNullOrWhiteSpace(path)) return false;

        deferProjectSnapshot = true;
        try
        {
            if (!GrantWorkspace(path, writable))
            {
                ProjectNotice = WorkspaceNotice;
                return false;
            }
        }
        finally { deferProjectSnapshot = false; }
        ProjectNotice = "";
        return true;
    }

    private bool PublishOpenedProject(AuthorizedWorkspace scope)
    {
        if (!LoadProjectSnapshotCore(scope))
            return false;

        if (CurrentProjectDetection != null)
            UpsertRecentProject(scope, CurrentProjectDetection);

        Refresh();
        return true;
    }

    internal async Task<bool> OpenProjectFolderAsync(string path, bool writable)
    {
        if (!GrantProjectFolder(path, writable))
            return false;

        bool opened = false;
        await RunProjectInspectionAsync("Opening project", async (scope, token) =>
        {
            var (detection, index, tree) = await Task.Run(() => ReadProjectSnapshot(scope, token), token);
            PublishProjectSnapshot(scope, detection, index, tree);
            UpsertRecentProject(scope, detection);
            opened = true;
        });
        if (!opened) return false;
        await RefreshProjectGitAsync();
        return true;
    }

    internal bool OpenRecentProject(SavedProject? item, bool writable)
    {
        ui.VerifyAccess();
        if (!Editable || stopped || item == null) return false;
        return OpenProjectFolder(item.RootPath, writable);
    }

    internal Task<bool> OpenRecentProjectAsync(SavedProject? item, bool writable) =>
        item == null ? Task.FromResult(false) : OpenProjectFolderAsync(item.RootPath, writable);

    internal bool CreateStarterProjectUnderWorkspace(string folderName, string templateKind)
    {
        ui.VerifyAccess();
        if (!Editable || stopped) return false;
        if (ActiveWorkspace is not { Writable: true } scope)
        {
            ProjectNotice = "Creating a starter project requires a writable workspace.";
            return false;
        }

        try
        {
            var result = ProjectDetector.CreateStarterProject(scope, folderName, templateKind);
            NewProjectFolderName = "";
            ProjectNotice = $"Created starter {result.TemplateKind} project in '{result.RelativePath}' ({result.CreatedFiles.Count} file(s)).";
            LoadProjectSnapshotCore(scope);
            if (CurrentProjectDetection != null)
                UpsertRecentProject(scope, CurrentProjectDetection);
            Refresh();
            return true;
        }
        catch (Exception ex) when (ex is RejectedRequest or IOException or UnauthorizedAccessException)
        {
            ProjectNotice = ex is RejectedRequest ? ex.Message : "Could not create the starter project in the workspace.";
            return false;
        }
    }

    internal void RefreshProjectWorkspace()
    {
        ui.VerifyAccess();
        if (ActiveWorkspace is not { } scope) return;
        LoadProjectSnapshotCore(scope);
        Refresh();
    }

    internal Task RefreshProjectWorkspaceAsync() => RunProjectInspectionAsync("Refreshing project", async (scope, token) =>
    {
        var (detection, index, tree) = await Task.Run(() => ReadProjectSnapshot(scope, token), token);
        PublishProjectSnapshot(scope, detection, index, tree);
    });

    private static (ProjectDetectionResult Detection, ProjectIndexSnapshot Index, IReadOnlyList<ProjectTreeNode> Tree)
        ReadProjectSnapshot(AuthorizedWorkspace scope, CancellationToken token = default)
    {
        var detection = ProjectDetector.Detect(scope, token);
        var index = ProjectIndexer.BuildIndex(scope, token);
        token.ThrowIfCancellationRequested();
        return (detection, index, ProjectIndexer.BuildTree(index));
    }

    private bool LoadProjectSnapshotCore(AuthorizedWorkspace scope)
    {
        try
        {
            var (detection, index, tree) = ReadProjectSnapshot(scope);
            PublishProjectSnapshot(scope, detection, index, tree);
            return true;
        }
        catch (Exception ex) when (ex is RejectedRequest or IOException or UnauthorizedAccessException)
        {
            ProjectNotice = ex is RejectedRequest ? ex.Message : "Could not inspect the selected project workspace.";
            return false;
        }
    }

    private void PublishProjectSnapshot(AuthorizedWorkspace scope, ProjectDetectionResult detection, ProjectIndexSnapshot index,
        IReadOnlyList<ProjectTreeNode> tree)
    {
        CurrentProjectDetection = detection;
        currentProjectIndex = index;
        CurrentProjectContext = new ProjectContextBuilder(scope, detection, ContainsSessionSecret);

        string? previousFile = selectedProjectFile?.RelativePath;
        var prior = ProjectContextSelections.Where(item => item.IsSelected)
            .ToDictionary(item => item.RelativePath, StringComparer.OrdinalIgnoreCase);
        ProjectTreeItems.ReplaceAll(tree);
        ProjectFiles.ReplaceAll(index.Files);
        var context = index.Files.Where(file => file.IsTextCandidate).Select(file =>
        {
            var item = new ProjectContextSelectionItem(file, IsSecretFileName(file.RelativePath), NotifyProjectContextLabels);
            if (item.CanSelect && prior.TryGetValue(file.RelativePath, out var selected))
                item.RestoreSelection(selected.StartLine, selected.EndLine);
            return item;
        });
        ProjectContextSelections.ReplaceAll(context);
        SelectedProjectFile = previousFile == null ? null :
            ProjectFiles.FirstOrDefault(file => file.RelativePath.Equals(previousFile, StringComparison.OrdinalIgnoreCase));
        RefreshProjectChanges();
        NotifyProjectMetadata();
    }

    internal Task PreviewProjectFileAsync(string relativePath, int startLine = 1, int lineCount = 200)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return Task.CompletedTask;
        return RunProjectInspectionAsync("Reading project preview", async (scope, token) =>
        {
            var preview = await Task.Run(() =>
                ProjectIndexer.ReadPreviewWithLineNumbers(scope, relativePath, startLine, lineCount, ContainsSessionSecret, token), token);
            ProjectPreview = preview;
            NotifyProjectPreview();
        });
    }

    internal Task SearchProjectTextAsync()
    {
        string query = ProjectSearchQuery.Trim();
        if (string.IsNullOrWhiteSpace(query))
        {
            ProjectSearchResults.Clear();
            ProjectSearchSummary = "Enter search text.";
            Changed(nameof(HasProjectSearchResults));
            Changed(nameof(NoProjectSearchResults));
            return Task.CompletedTask;
        }

        return RunProjectInspectionAsync("Searching project files", async (scope, token) =>
        {
            var search = await Task.Run(() =>
                ProjectIndexer.SearchText(scope, query, ".", null, ProjectIndexer.DefaultSearchLimit, ContainsSessionSecret, token), token);
            ProjectSearchResults.Clear();
            foreach (var match in search.Matches)
                ProjectSearchResults.Add(match);
            ProjectSearchSummary = $"Scanned {search.FilesScanned} file(s), found {search.Matches.Count} match(es), withheld {search.RedactedCount} secret file(s){(search.Truncated ? " (truncated)" : "")}.";
            Changed(nameof(HasProjectSearchResults));
            Changed(nameof(NoProjectSearchResults));
        });
    }

    internal Task RefreshProjectGitAsync() => RunProjectInspectionAsync("Inspecting Git status", async (scope, token) =>
    {
        var git = new ProjectGitService(commandCatalog, ContainsSessionSecret);
        var status = await Task.Run(() => git.InspectStatusAsync(scope, processRegistry, token), token);
        ProjectGitStatus = status;
        SelectedGitChange = status.Changes.FirstOrDefault();
        if (!status.Available || !status.IsRepository || !status.RootVerified)
            ProjectNotice = status.UnavailableReason ?? "";
        NotifyGitProperties();
    });

    internal Task LoadProjectGitDiffAsync(string? relativePath, bool staged) => RunProjectInspectionAsync("Inspecting Git diff", async (scope, token) =>
    {
        var git = new ProjectGitService(commandCatalog, ContainsSessionSecret);
        var diff = await Task.Run(() => git.InspectDiffAsync(scope, processRegistry, relativePath, staged, ContainsSessionSecret, token), token);
        ProjectGitDiffText = string.IsNullOrEmpty(diff.DiffText)
            ? (diff.Error ?? "No differences.")
            : diff.DiffText;
        ProjectGitDiffSummary = !diff.Available || !diff.RootVerified
            ? (diff.Error ?? "Git diff unavailable.")
            : $"{(staged ? "Staged" : "Working tree")} diff · {diff.Bytes:N0} B{(diff.Truncated ? " (truncated)" : "")}{(diff.Redacted ? " · sensitive patterns scrubbed" : "")}";
        if (!string.IsNullOrWhiteSpace(diff.Error))
            ProjectNotice = diff.Error;
    });

    internal async Task RestoreProjectChangeAsync(ProjectChangeRecord? record)
    {
        if (record is not { RecoveryAvailable: true, RecoveryId: { } recoveryId })
        {
            ProjectNotice = "No recoverable backup is available for the selected change.";
            return;
        }
        RefreshRecoveryRecords();
        var match = RecoveryRecords.FirstOrDefault(r => r.Id == recoveryId);
        if (match == null)
        {
            ProjectNotice = "Recovery record was not found in the local recovery journal.";
            return;
        }
        await RestoreWorkspaceAsync(match);
        RefreshProjectWorkspace();
    }

    internal void ClearProjectContextSelections()
    {
        foreach (var item in ProjectContextSelections)
            item.IsSelected = false;
        lastContextExcluded = [];
        lastBuiltContextBytes = null;
        NotifyProjectContextLabels();
    }

    internal async Task<ProjectContextSnapshot?> BuildSelectedProjectContextAsync(
        AuthorizedWorkspace scope,
        string approvedDestination,
        CancellationToken token)
    {
        var selections = ProjectContextSelections
            .Where(s => s.IsSelected && !s.IsSecretCandidate)
            .Select(s => (s.RelativePath, s.StartLine, s.EndLine))
            .ToArray();
        if (selections.Length == 0)
            return null;

        var builder = CurrentProjectContext ?? new ProjectContextBuilder(scope, CurrentProjectDetection, ContainsSessionSecret);
        var snapshot = await Task.Run(() => builder.BuildBoundedContextAsync(selections, ProjectContextMaxBytes, approvedDestination, token), token);
        lastContextExcluded = snapshot.ExcludedFiles;
        lastBuiltContextBytes = snapshot.TotalBytes;
        NotifyProjectContextLabels();
        return snapshot;
    }

    internal static string FormatBoundedProjectContextObjective(ProjectContextSnapshot snapshot, string instruction)
    {
        if (snapshot.Items.Count == 0)
            return instruction;

        var sb = new StringBuilder();
        sb.Append($"[Selected project context · Destination: {snapshot.ApprovedDestination} · Kind: {snapshot.DetectedKind} · {snapshot.TotalBytes} bytes]");
        if (snapshot.Frameworks.Count > 0)
            sb.Append($" · Frameworks: {string.Join(", ", snapshot.Frameworks)}");
        sb.AppendLine();
        foreach (var item in snapshot.Items)
        {
            sb.AppendLine($"--- {item.RelativePath} (lines {item.StartLine}-{item.EndLine}) ---");
            sb.AppendLine(item.Content);
        }
        if (snapshot.ExcludedFiles.Count > 0)
            sb.AppendLine($"[Excluded secret/over-budget files: {string.Join(", ", snapshot.ExcludedFiles)}]");
        sb.AppendLine("[End selected project context]");
        sb.AppendLine();
        sb.AppendLine("User instruction:");
        sb.Append(instruction);
        return sb.ToString();
    }

    private void RecordSessionProjectAction(string scopeRoot, AgentAction action)
    {
        if (!projectSessionActions.TryGetValue(scopeRoot, out var map))
        {
            map = [];
            projectSessionActions[scopeRoot] = map;
        }
        map[action.Id] = action;
    }

    private void RecordSessionProjectEvents(string scopeRoot, IReadOnlyList<ExecutionEvent> events)
    {
        if (!projectSessionEvents.TryGetValue(scopeRoot, out var map))
        {
            map = [];
            projectSessionEvents[scopeRoot] = map;
        }
        foreach (var ev in events)
            map[ev.Sequence] = ev;
    }

    internal void RefreshProjectChanges()
    {
        Guid? currentChangeId = selectedProjectChange?.ChangeId;
        ProjectChanges.Clear();
        if (ActiveWorkspace is not { } scope)
        {
            SelectedProjectChange = null;
            NotifyProjectChangeLists();
            return;
        }

        IReadOnlyList<AgentAction>? actions = projectSessionActions.TryGetValue(scope.Root, out var actionMap)
            ? actionMap.Values.ToArray()
            : null;
        IReadOnlyList<ExecutionEvent>? events = projectSessionEvents.TryGetValue(scope.Root, out var eventMap)
            ? eventMap.Values.OrderBy(e => e.Sequence).ToArray()
            : null;

        try
        {
            var records = ProjectChangeTracker.Collect(scope, recoveryJournal, actions, events, ContainsSessionSecret);
            foreach (var record in records)
                ProjectChanges.Add(record);
            SelectedProjectChange = currentChangeId is { } id
                ? ProjectChanges.FirstOrDefault(c => c.ChangeId == id) ?? ProjectChanges.FirstOrDefault()
                : ProjectChanges.FirstOrDefault();
        }
        catch (Exception ex) when (ex is RejectedRequest or IOException or UnauthorizedAccessException)
        {
            ProjectNotice = ex is RejectedRequest ? ex.Message : "Could not load tracked project changes.";
            SelectedProjectChange = null;
        }

        NotifyProjectChangeLists();
    }

    private Task RunProjectInspectionAsync(string activityText, Func<AuthorizedWorkspace, CancellationToken, Task> inspect)
    {
        if (!CanBrowseWorkspace || ActiveWorkspace is not { } scope) return Task.CompletedTask;
        return operation = Inspect();

        async Task Inspect()
        {
            Begin(activityText);
            ProjectNotice = "";
            try { await inspect(scope, cancel!.Token); }
            catch (RejectedRequest error) { ProjectNotice = error.Message; }
            catch (OperationCanceledException) { ProjectNotice = "Project operation cancelled."; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { ProjectNotice = "Windows could not verify the local project entry."; }
            finally { End(); }
        }
    }

    private void NotifyProjectMetadata()
    {
        Changed(nameof(HasProjectDetection));
        Changed(nameof(ProjectKindLabel));
        Changed(nameof(ProjectLanguagesLabel));
        Changed(nameof(ProjectFrameworksLabel));
        Changed(nameof(ProjectMarkersLabel));
        Changed(nameof(ProjectWarningsLabel));
        Changed(nameof(HasProjectWarnings));
        Changed(nameof(ProjectIndexSummaryLabel));
        Changed(nameof(HasWritableWorkspace));
        Changed(nameof(NoWorkspace));
        Changed(nameof(CanCreateStarterProject));
        Changed(nameof(CanConfigureProjectContext));
        Changed(nameof(HasProjectContextSelections));
        NotifyProjectPreview();
        NotifyProjectContextLabels();
        NotifyGitProperties();
    }

    private void NotifyProjectPreview()
    {
        Changed(nameof(HasProjectPreview));
        Changed(nameof(ProjectPreviewContent));
        Changed(nameof(ProjectPreviewHeader));
        Changed(nameof(ProjectPreviewNotice));
        Changed(nameof(HasProjectPreviewNotice));
    }

    private void NotifyProjectContextLabels()
    {
        Changed(nameof(ProjectContextDestination));
        Changed(nameof(ProjectContextBytesLabel));
        Changed(nameof(ProjectContextExcludedLabel));
    }

    private void NotifyProjectChangeLists()
    {
        Changed(nameof(HasProjectChanges));
        Changed(nameof(NoProjectChanges));
        NotifySelectedProjectChange();
    }

    private void NotifySelectedProjectChange()
    {
        Changed(nameof(HasSelectedProjectChange));
        Changed(nameof(CanRestoreSelectedProjectChange));
        Changed(nameof(SelectedProjectChangeStageLabel));
        Changed(nameof(SelectedProjectChangeCountsLabel));
        Changed(nameof(SelectedProjectChangeRecoveryLabel));
        Changed(nameof(SelectedProjectChangeDiffText));
    }

    internal static bool IsSecretFileName(string relativePath)
    {
        string fileName = Path.GetFileName(relativePath).ToLowerInvariant();
        if (fileName == ".env" || fileName.StartsWith(".env.", StringComparison.Ordinal))
            return true;

        string ext = Path.GetExtension(fileName);
        if (ext is ".pem" or ".pfx" or ".p12" or ".dpapi" or ".key" or ".kdbx")
            return true;

        return fileName is "secrets.json" or "credentials.json" or "auth.json" or "tokens.json" or
               "secrets.yaml" or "secrets.yml" or "secrets.toml";
    }

    private void NotifyGitProperties()
    {
        Changed(nameof(HasProjectGitStatus));
        Changed(nameof(ProjectGitBranchLabel));
        Changed(nameof(ProjectGitChanges));
        Changed(nameof(ProjectGitCommits));
        Changed(nameof(HasProjectGitChanges));
        Changed(nameof(HasProjectGitCommits));
        Changed(nameof(HasSelectedGitChange));
    }
}
