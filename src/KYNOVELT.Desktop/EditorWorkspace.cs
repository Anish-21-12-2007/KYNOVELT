using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using ICSharpCode.AvalonEdit.Document;
using KYNOVELT.Core;
using KYNOVELT.Tools;

namespace KYNOVELT.Desktop;

internal sealed class EditorTab : Observable
{
    public TextDocument Buffer { get; }
    public ProjectEditorDocument Original { get; private set; }
    public ProjectEditorSave? Prepared { get; private set; }
    private bool conflict;
    public bool Conflict { get => conflict; set { if (Set(ref conflict, value) && value) SetPreview(null); } }
    public string RelativePath => Original.RelativePath;
    public string Caption => (IsDirty ? "● " : "") + Path.GetFileName(RelativePath);
    public bool IsDirty => !Buffer.UndoStack.IsOriginalFile;
    public IReadOnlyList<string> DiffRows { get; private set; } = [];

    public EditorTab(ProjectEditorDocument document)
    {
        Original = document;
        Buffer = new(document.Text);
        Buffer.UndoStack.MarkAsOriginalFile();
        Buffer.TextChanged += (_, _) => SetPreview(null);
        Buffer.UndoStack.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(Buffer.UndoStack.IsOriginalFile)) Changed("");
        };
    }

    public void Replace(ProjectEditorDocument document, bool retainUndo = false)
    {
        Original = document;
        if (Buffer.Text != document.Text) Buffer.Text = document.Text;
        if (!retainUndo) Buffer.UndoStack.ClearAll();
        Buffer.UndoStack.MarkAsOriginalFile();
        Conflict = false;
        SetPreview(null);
    }

    public void SetPreview(ProjectEditorSave? prepared)
    {
        if (Prepared == prepared) return;
        Prepared = prepared;
        DiffRows = prepared?.Diff.UnifiedText.Split('\n', StringSplitOptions.RemoveEmptyEntries) ?? [];
        Changed("");
    }
}

internal sealed record ProjectCliEntry(string Label, string Command, string Output);
internal sealed record PreparedEditorPage(AuthorizedWorkspace Workspace, ProjectPageSnapshot Snapshot, string BrowserData);
internal sealed record PreparedEditorWebsite(WebsiteReport Report, string? SelectedPage, PreparedEditorPage? Page, string? RenderNotice);

internal sealed partial class WorkspaceViewModel
{
    private const int MaxEditorTabs = 8;
    private EditorTab? editorTab;
    private string editorNotice = "";
    private string cliInput = "";
    private string cliNotice = "";
    private ProjectCliEntry? selectedCliEntry;

    public Command Editor { get; }
    internal event Action<int>? EditorLineRequested;
    public bool InEditor => page == "Editor";
    public ObservableCollection<EditorTab> EditorTabs { get; } = [];
    public ObservableCollection<ProjectCliEntry> CliHistory { get; } = [];
    public bool HasDirtyEditor => EditorTabs.Any(tab => tab.IsDirty);
    public bool CanWriteEditor => CanBrowseWorkspace && ActiveWorkspace is { Writable: true } && recoveryJournal != null;
    public bool CanRunProjectCli => CanBrowseWorkspace && !paused && !string.IsNullOrWhiteSpace(CliInput);
    public string CliInput { get => cliInput; set { if (Set(ref cliInput, value)) Changed(nameof(CanRunProjectCli)); } }
    public string CliNotice { get => cliNotice; private set => Set(ref cliNotice, value); }
    public ProjectCliEntry? SelectedCliEntry { get => selectedCliEntry; set => Set(ref selectedCliEntry, value); }
    public string EditorNotice { get => editorNotice; private set => Set(ref editorNotice, value); }

    internal bool MayRetainPagePreview(AuthorizedWorkspace workspace) =>
        ReferenceEquals(ActiveWorkspace, workspace) && InEditor && ForegroundGraphics && !sessionGraphicalRestricted && !stopped && !closing;

    internal bool CanPreviewEditorPage(EditorTab? tab) => CanBrowseWorkspace && ActiveWorkspace is { } workspace &&
        MayRetainPagePreview(workspace) && store is { NeedsReset: false } &&
        tab is { IsDirty: false, Conflict: false } && ProjectPagePreview.Supports(tab.RelativePath);

    internal async Task<PreparedEditorPage?> PrepareEditorPageAsync(EditorTab tab)
    {
        if (!CanPreviewEditorPage(tab) || !ReferenceEquals(tab, SelectedEditorTab)) return null;
        PreparedEditorPage? result = null;
        await RunProjectInspectionAsync("Preparing the saved page preview", async (scope, token) =>
        {
            var snapshot = await Task.Run(() => ProjectPagePreview.Prepare(scope, tab.Original, ContainsSessionSecret, token), token);
            var browserData = store!.GetPreviewBrowserDirectory();
            token.ThrowIfCancellationRequested();
            result = new(scope, snapshot, browserData);
            EditorNotice = "Prepared the saved version for local rendering. Unsaved text and external resources are not included.";
        });
        return result;
    }

    internal async Task<PreparedEditorWebsite?> PrepareEditorWebsiteAsync(AuthorizedWorkspace workspace, string entry,
        string selectedPage, EditorTab? expected = null)
    {
        if (!MayRetainPagePreview(workspace) || store is not { NeedsReset: false } ||
            expected != null && (!CanPreviewEditorPage(expected) || !ReferenceEquals(expected, SelectedEditorTab))) return null;
        var original = expected?.Original;
        PreparedEditorWebsite? result = null;
        await RunProjectInspectionAsync("Checking saved website", async (scope, token) =>
        {
            var prepared = await Task.Run(() => ProjectWebsite.PreparePreview(scope, entry, selectedPage,
                original, ContainsSessionSecret, token), token);
            token.ThrowIfCancellationRequested();
            if (MayRetainPagePreview(scope))
                result = new(prepared.Report, prepared.SelectedPage, prepared.Page is { } snapshot
                    ? new(scope, snapshot, store!.GetPreviewBrowserDirectory()) : null, prepared.RenderNotice);
        });
        return result;
    }

    public EditorTab? SelectedEditorTab
    {
        get => editorTab;
        set
        {
            if (!Editable || value != null && !EditorTabs.Contains(value)) return;
            Set(ref editorTab, value);
        }
    }

    private bool GuardEditorDrafts()
    {
        if (!HasDirtyEditor) return true;
        EditorNotice = Feedback = WorkspaceNotice = ProjectNotice =
            "Save or discard the open editor drafts before changing projects or conversations.";
        return false;
    }

    private void ClearEditorWorkspace()
    {
        editorTab = null;
        EditorTabs.Clear();
        EditorNotice = "";
        CliInput = CliNotice = "";
        CliHistory.Clear();
        SelectedCliEntry = null;
        Changed(nameof(SelectedEditorTab));
    }

    internal async Task OpenEditorAtAsync(string path, int line)
    {
        if (await OpenEditorFileAsync(path) == null) return;
        Navigate("Editor");
        EditorLineRequested?.Invoke(line);
    }

    internal async Task<EditorTab?> OpenEditorFileAsync(string path)
    {
        if (!CanBrowseWorkspace) return null;
        var tab = EditorTabs.FirstOrDefault(item => item.RelativePath.Equals(path.Replace('/', '\\'), StringComparison.OrdinalIgnoreCase));
        if (tab != null)
        {
            SelectedEditorTab = tab;
            await CheckEditorDiskAsync(tab);
            return tab;
        }
        if (EditorTabs.Count >= MaxEditorTabs)
        {
            EditorNotice = $"Close a tab before opening another file (maximum {MaxEditorTabs}).";
            return null;
        }

        await RunProjectInspectionAsync("Opening source file", async (scope, token) =>
        {
            var document = await Task.Run(() => ProjectEditor.Open(scope, path, ContainsSessionSecret, token), token);
            tab = new(document);
            EditorTabs.Add(tab);
            editorTab = tab;
            Changed(nameof(SelectedEditorTab));
            EditorNotice = $"Opened {document.Bytes:N0} bytes · {document.Format}";
        });
        return tab;
    }

    internal Task CheckEditorDiskAsync(EditorTab tab, bool reload = false, bool discard = false,
        ProjectPatchEvidence? expected = null)
    {
        if (!EditorTabs.Contains(tab) || reload && tab.IsDirty && !discard && expected == null) return Task.CompletedTask;
        return RunProjectInspectionAsync(reload ? "Reloading source file" : "Checking file version", async (scope, token) =>
        {
            ProjectEditorDocument disk;
            try { disk = await Task.Run(() => ProjectEditor.Open(scope, tab.RelativePath, ContainsSessionSecret, token), token); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or RejectedRequest)
            {
                tab.Conflict = true;
                EditorNotice = "The current file could not be verified. The draft was retained.";
                throw;
            }
            if (expected != null && !disk.MatchesWrite(expected))
            {
                tab.Conflict = true;
                EditorNotice = "Save verified, but disk changed again. The draft was retained.";
            }
            else if (reload)
            {
                tab.Replace(disk, retainUndo: expected != null);
                EditorNotice = expected == null ? "Reloaded the current verified disk version." : "Saved and verified · recovery available under Projects → Changes.";
            }
            else
            {
                tab.Conflict = !tab.Original.SameVersion(disk);
                EditorNotice = tab.Conflict ? "File changed on disk. Reload to replace the draft, or keep it and compare manually." :
                    "Disk identity and bytes match the version opened in the editor.";
            }
        });
    }

    internal void CloseEditorTab(EditorTab tab, bool discard)
    {
        if (!Editable || !EditorTabs.Contains(tab) || tab.IsDirty && !discard) return;
        int index = EditorTabs.IndexOf(tab);
        bool selected = tab == editorTab;
        EditorTabs.RemoveAt(index);
        if (selected) SelectedEditorTab = EditorTabs.ElementAtOrDefault(Math.Min(index, EditorTabs.Count - 1));
        EditorNotice = tab.IsDirty ? "Draft discarded; disk was not changed." : "";
    }

    internal Task PreviewEditorSaveAsync(EditorTab tab)
    {
        if (!CanWriteEditor || !EditorTabs.Contains(tab) || !tab.IsDirty || tab.Conflict || !tab.Original.CanEditFormat)
            return Task.CompletedTask;
        string draft = tab.Buffer.Text;
        var journal = recoveryJournal!;
        return RunProjectInspectionAsync("Preparing exact file diff", async (scope, token) =>
        {
            var prepared = await Task.Run(() =>
            {
                var save = new ProjectEditorSave(scope, journal, tab.Original, draft, ContainsSessionSecret, token);
                save.Validate("{}", token);
                return save;
            }, token);
            tab.SetPreview(prepared);
            EditorNotice = $"Exact diff ready · +{prepared.Diff.AddedCount} / -{prepared.Diff.RemovedCount}. Save opens an approval.";
        });
    }

    internal async Task SaveEditorAsync(EditorTab tab)
    {
        if (!CanWriteEditor || paused || !EditorTabs.Contains(tab) || tab.Conflict ||
            tab.Prepared is not { } save || ActiveWorkspace is not { } scope) return;
        var tools = new RegisteredTools((save.Schema, () => save));
        EditorNotice = "Submitting the exact preview for approval.";
        var run = RunLocalStepsAsync("Save editor draft", [new("editor-save", save.Schema.Name, "{}")], tools,
            scope.Root, refreshProject: false, recordConversation: false);
        operation = run;
        var result = await run;
        if (result?.Evidence is ProjectPatchEvidence evidence && EditorTabs.Contains(tab))
        {
            EditorNotice = "Save verified. Checking the editor's base version.";
            await CheckEditorDiskAsync(tab, reload: true, expected: evidence);
        }
        else
        {
            tab.SetPreview(null);
            EditorNotice = (result?.Message ?? "Save did not complete.") + " The draft was retained.";
            if (result?.Status is ExecutionStatus.Rejected or ExecutionStatus.FileFailed or ExecutionStatus.Unverified)
            {
                string outcome = EditorNotice;
                await CheckEditorDiskAsync(tab);
                EditorNotice = outcome + " " + EditorNotice;
            }
        }
    }

    internal void SelectEditorContext(EditorTab tab, int first, int last)
    {
        if (!CanConfigureProjectContext || tab.IsDirty || tab.Conflict || !EditorTabs.Contains(tab))
        {
            EditorNotice = "Only saved source can be selected for reviewed context.";
            return;
        }
        var selection = ProjectContextSelections.FirstOrDefault(item =>
            item.CanSelect && item.RelativePath.Equals(tab.RelativePath, StringComparison.OrdinalIgnoreCase));
        if (selection == null || first < 1 || last < first || last > tab.Buffer.LineCount || last - first >= 500)
        {
            EditorNotice = "Select up to 500 lines of an indexed, supported source file.";
            return;
        }
        selection.StartLine = first;
        selection.EndLine = last;
        selection.IsSelected = true;
        EditorNotice = $"Selected {tab.RelativePath}:{first}–{last} for context. Enable explicit sharing in Projects → Git & context for the next objective.";
    }

    internal async Task RunProjectCliAsync()
    {
        if (!CanRunProjectCli || ActiveWorkspace is not { } scope) return;
        ProjectCommand command;
        ToolRequest call;
        RegisteredTools tools;
        string input = CliInput.Trim();
        try
        {
            command = ProjectCommandRouter.Parse(CliInput, ContainsSessionSecret);
            (call, tools) = ProjectCommandRouter.Prepare(command, scope, processRegistry, commandCatalog, ContainsSessionSecret);
        }
        catch (RejectedRequest error)
        {
            CliNotice = error.Message;
            CliInput = "";
            return;
        }
        CliNotice = "Running a local typed operation.";
        CliInput = "";
        var run = RunLocalStepsAsync("Project CLI · " + ProjectCommandRouter.Label(command.Kind), [call],
            tools, scope.Root, refreshProject: false, recordConversation: false);
        operation = run;
        var result = await run;
        if (!ReferenceEquals(scope, ActiveWorkspace)) return;
        if (CliHistory.Count >= 20) CliHistory.RemoveAt(CliHistory.Count - 1);
        var status = RunItem.Describe((result?.Status ?? ExecutionStatus.Unverified).ToString());
        string output = FormatCliOutput(command.Kind, result);
        var item = new ProjectCliEntry($"{DateTimeOffset.Now:HH:mm:ss} · {status} · {ProjectCommandRouter.Label(command.Kind)}", input, output);
        CliHistory.Insert(0, item);
        SelectedCliEntry = item;
        CliNotice = status + " · " + (result?.Message ?? "No verified result.");
    }

    private static string FormatCliOutput(ProjectCommandKind kind, ToolResult? result)
    {
        string message = result?.Message ?? "No result.";
        if (result?.ModelData is not { } data) return message;
        using var json = JsonDocument.Parse(data);
        if (kind is ProjectCommandKind.GitDiff or ProjectCommandKind.GitDiffStaged &&
            json.RootElement.TryGetProperty("diff", out var diff))
        {
            string text = diff.GetString() ?? "";
            return message + "\n\n" + (text.Length == 0 ? "No supported changes." : text);
        }
        if (kind == ProjectCommandKind.Search && json.RootElement.TryGetProperty("matches", out var matches))
        {
            var rows = matches.EnumerateArray().Select(match =>
                $"{match.GetProperty("RelativePath").GetString()}:{match.GetProperty("LineNumber").GetInt32()}  {match.GetProperty("Preview").GetString()}");
            return message + (json.RootElement.GetProperty("truncated").GetBoolean() ? " (bounds reached)" : "") +
                "\n\n" + string.Join('\n', rows);
        }
        return message + "\n\n" + JsonSerializer.Serialize(json.RootElement, new JsonSerializerOptions { WriteIndented = true });
    }
}
