using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows.Data;
using System.Windows.Input;
using KYNOVELT.Core;
using KYNOVELT.Providers;
using KYNOVELT.Storage;
using KYNOVELT.Tools;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace KYNOVELT.Desktop;

internal abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Changed([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value; Changed(name); return true;
    }
}
internal sealed class Command(Action run, Func<bool>? enabled = null) : ICommand
{
    public bool CanExecute(object? parameter) => enabled?.Invoke() ?? true;
    public void Execute(object? parameter) { if (CanExecute(parameter)) run(); }
    public event EventHandler? CanExecuteChanged
    {
        add => CommandManager.RequerySuggested += value;
        remove => CommandManager.RequerySuggested -= value;
    }
}
internal sealed record Message(string Author, string Text)
{
    public string Time { get; init; } = DateTime.Now.ToString("HH:mm");
    public ConversationRole? ContextRole { get; init; }
    public string? ContextSummary { get; init; }
    public bool IsUser => string.Equals(Author, "You", StringComparison.Ordinal);
    public bool IsModel => Author.EndsWith(" · model", StringComparison.Ordinal);
    public bool IsAssistantSummary => string.Equals(Author, "KYNOVELT", StringComparison.Ordinal);
    public bool IsAssistant => IsModel || IsAssistantSummary;
    public bool IsExecution => !IsUser && !IsAssistant;
    public RunItem? Run { get; init; }
    public string ActivityLabel => Run?.ActivityLabel ??
        (Author.StartsWith("Execution", StringComparison.Ordinal) ? "Task update" : Author);
    public string DisplayText => IsAssistant ? AssistantReply.DisplaySavedReply(Text, IsAssistantSummary) : Text;
    public IReadOnlyList<ReplyPart> ReplyParts => ReplyPart.Parse(DisplayText);
    public override string ToString() => IsExecution ? ActivityLabel : DisplayText;
}
internal sealed record ReplyPart(string Text, bool IsCode, string Language = "")
{
    public bool IsProse => !IsCode;
    public IReadOnlyList<Block> MarkdownBlocks { get; init; } = [];
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder().DisableHtml().Build();

    public string FirstParagraph => MarkdownBlocks.SelectMany(block => block.Descendants<LeafBlock>())
        .Prepend(MarkdownBlocks.FirstOrDefault() as LeafBlock)
        .FirstOrDefault(block => block?.Inline != null)?.Inline is { } inline
        ? string.Concat(inline.Descendants().Select(part => part switch
        {
            LiteralInline literal => literal.Content.ToString(),
            CodeInline code => code.Content,
            HtmlEntityInline entity => entity.Transcoded.ToString(),
            AutolinkInline link => link.Url,
            LineBreakInline => " ",
            _ => ""
        })).Trim()
        : "";

    public static IReadOnlyList<ReplyPart> Parse(string text)
    {
        var parts = new List<ReplyPart>();
        var prose = new List<Block>();
        foreach (var block in Markdown.Parse(text, Pipeline))
        {
            if (block is CodeBlock code)
            {
                AddProse();
                string? language = (code as FencedCodeBlock)?.Info;
                parts.Add(new(code.Lines.ToString(), true,
                    language is { Length: > 0 and <= 24 } && language.All(c => char.IsAsciiLetterOrDigit(c) || c is '#' or '+' or '-')
                        ? language : "Code"));
            }
            else prose.Add(block);
        }
        AddProse();
        return parts;

        void AddProse()
        {
            if (prose.Count == 0) return;
            parts.Add(new(text[prose[0].Span.Start..(prose[^1].Span.End + 1)], false) { MarkdownBlocks = prose.ToArray() });
            prose.Clear();
        }
    }
}

internal sealed class ThreadItem : Observable
{
    private string title = "New conversation";
    private bool isActive;
    public AgentSession Session { get; init; } = new();
    public string BarDraft { get; set; } = "";
    public string Title { get => title; set => Set(ref title, value); }
    public bool IsActive { get => isActive; set => Set(ref isActive, value); }
    public ObservableCollection<Message> Messages { get; } = [];
    public ObservableCollection<RunItem> Runs { get; } = [];
    public string Draft { get; set; } = "";
}
internal sealed class RunItem(string title, string model, Guid id) : Observable
{
    public string Title { get; } = title;
    public string Model { get; } = model;
    public string Plan { get; init; } = "";
    public bool HasPlan => Plan.Length != 0;
    public Guid Id { get; } = id;
    public string Time { get; init; } = DateTime.Now.ToString("HH:mm");
    public DateTimeOffset? Started { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? Finished { get; set; }
    public ObservableCollection<string> Events { get; } = [];
    public ObservableCollection<ActionCard> Steps { get; } = [];
    public ActionCard? LatestStep => Steps.LastOrDefault();
    public IReadOnlyList<ActionCard> RecentSteps => Steps.TakeLast(4).ToArray();
    private string progress = "";
    public string Progress { get => progress; set => Set(ref progress, value); }
    public ActionCard Step(Guid id, string name)
    {
        var step = Steps.FirstOrDefault(s => s.Id == id);
        if (step != null) return step;
        step = new(id, name);
        Steps.Add(step);
        Changed(nameof(LatestStep));
        Changed(nameof(RecentSteps));
        return step;
    }
    private string state = "Requesting provider", detail = "", evidence = "", proposal = "";
    public string State { get => state; set { if (Set(ref state, value)) Changed(nameof(DisplayState)); } }
    private ObjectiveState? objectiveStatus;
    public ObjectiveState? ObjectiveStatus
    {
        get => objectiveStatus;
        set { if (Set(ref objectiveStatus, value)) Changed(nameof(DisplayState)); }
    }
    public string DisplayState => ObjectiveStatus switch
    {
        ObjectiveState.PartiallyCompleted => "Partially completed",
        ObjectiveState.Completed => "Objective verified",
        ObjectiveState.Blocked => "Blocked",
        ObjectiveState.Failed when State is "Verified" or "CompletedWithFailures" => "Objective failed",
        ObjectiveState.Unverified => "Objective unverified",
        _ => Describe(State)
    };
    public string ActivityLabel
    {
        get
        {
            var verified = Steps.Where(step => step.IsVerified).ToArray();
            if (Steps.Count == 1 && verified.Length == 1) return verified[0].CompactSummary;
            if (Steps.Count > 0 && verified.Length == Steps.Count) return $"Completed {Steps.Count} actions";
            if (verified.Length > 0) return $"Completed {verified.Length} of {Steps.Count} actions";
            return DisplayState switch
            {
                "Partially completed" => "Task needs attention",
                "Text reply" => "Reply received",
                _ => DisplayState
            };
        }
    }
    public static string Describe(string value) => value switch
    {
        "AwaitingApproval" => "Awaiting approval",
        "ApprovalTimedOut" => "Approval timed out",
        "TimedOut" => "Provider timed out",
        "ProviderFailed" => "Provider failed",
        "FileFailed" => "File operation failed",
        "ExecutionFailed" => "Execution failed",
        "ConversationalReply" => "Text reply",
        "LimitReached" => "Execution limit reached",
        "CompletedWithFailures" => "Ended with action failures",
        _ => value
    };
    public string Detail { get => detail; set => Set(ref detail, value); }
    public string Evidence { get => evidence; set => Set(ref evidence, value); }
    public string Proposal { get => proposal; set => Set(ref proposal, value); }
    public void Observe(ApprovalRequest r)
    {
        var a = r.Action;
        var arguments = a.Details.ReviewPreview ?? JsonSerializer.Serialize(new
        {
            fileName = System.IO.Path.GetFileName(a.Details.Target),
            content = a.Details.Payload
        });
        if (a.Tool.EndsWith(".trash", StringComparison.Ordinal))
            arguments = arguments.Replace(" (new protected record)", "\\" + a.ActionId.ToString("N") + ".object", StringComparison.Ordinal);
        string header = $"{a.Tool}  ·  {a.Risk}";
        string policy = $"Policy   {WorkspaceViewModel.Label(r.Mode)} / {r.Decision}";
        Proposal = a.Details.ReviewPreview == null ?
            $"{header}\nScope   {a.Details.ResourceScope}\nTarget   {a.Details.Target}\nArguments   {arguments}\n{policy}" :
            $"{header}\n{arguments}\n{policy}";
        var step = Step(a.ActionId, a.Tool);
        step.Target = a.Details.Target;
        step.Preview = Proposal;
    }
}

internal sealed class ActionCard(Guid id, string name) : Observable
{
    private string state = "Proposed", target = "", detail = "", evidence = "", preview = "";
    public Guid Id { get; } = id;
    public string Name { get; } = name;
    public DateTimeOffset At { get; init; } = DateTimeOffset.UtcNow;
    private DateTimeOffset? startedAt;
    private DateTimeOffset? endedAt;
    // Short, stable labels come from the tool identifier, never the proposed arguments.
    private (string Title, string Glyph) Group => Name switch
    {
        "fs.patch" or "file.edit" or "project.patch" => ("Patch", "\uE70F"),
        "desktop.start_screen_recording" or "desktop.stop_screen_recording" => ("Record", "\uE714"),
        "desktop.capture_screen" or "window.observe" or "screen.observe" or "screen.capture" or "vision.observe" => ("Vision", "\uE7B3"),
        "desktop.close_app" or "desktop.close_window" or "desktop.launch_app" => ("App", "\uECAA"),
        _ when Name.StartsWith("cli.", StringComparison.Ordinal) || Name.StartsWith("terminal.", StringComparison.Ordinal) => ("CLI", "\uE756"),
        _ when Name.StartsWith("application.", StringComparison.Ordinal) => ("App", "\uECAA"),
        _ when Name.StartsWith("ui.", StringComparison.Ordinal) => ("UIA", "\uE7C9"),
        _ when Name.StartsWith("fs.", StringComparison.Ordinal) || Name.StartsWith("file.", StringComparison.Ordinal) => ("File", "\uE8A5"),
        _ when Name.StartsWith("project.", StringComparison.Ordinal) => ("Project", "\uE8B7"),
        _ when Name.StartsWith("browser.", StringComparison.Ordinal) => ("Web", "\uE774"),
        _ when Name.StartsWith("desktop.", StringComparison.Ordinal) || Name.StartsWith("window.", StringComparison.Ordinal) => ("Desktop", "\uE7F4"),
        _ => ("Action", "\uE945")
    };
    public string StepLabel => Group.Title;
    public string StepIcon => Group.Glyph;
    public string ElapsedLabel => startedAt is { } start
        ? $"{Math.Max(0, ((endedAt ?? DateTimeOffset.UtcNow) - start).TotalMilliseconds):N0} ms" : "";
    internal void UpdateElapsed(ActionState status, DateTimeOffset timestamp)
    {
        if (status == ActionState.Running) startedAt ??= timestamp;
        if (status is ActionState.Verified or ActionState.Failed or ActionState.Cancelled or ActionState.Unverified)
            endedAt = timestamp;
        Tick();
    }
    internal void Tick() => Changed(nameof(ElapsedLabel));
    public string State
    {
        get => state;
        set
        {
            if (Set(ref state, value))
            {
                Changed(nameof(IsVerified));
                Changed(nameof(IsFailed));
                Changed(nameof(IsAwaitingApproval));
                Changed(nameof(IsActiveStep));
                Changed(nameof(CompactIcon));
                Changed(nameof(CompactSummary));
            }
        }
    }
    public bool IsVerified => State is "Verified" or "Completed" or "Answered" or "Action verified";
    public bool IsFailed => State is "Failed" or "Denied" or "Rejected" or "Cancelled" or "Blocked" or "File operation failed" or "Execution failed" or "Approval timed out";
    public bool IsAwaitingApproval => State is "Awaiting approval" or "AwaitingApproval";
    public bool IsActiveStep => State is "Running" or "Approved";
    public string Target
    {
        get => target;
        set
        {
            if (Set(ref target, value)) { Changed(nameof(CompactSummary)); Changed(nameof(TimelineTarget)); Changed(nameof(HasTimelineTarget)); }
        }
    }
    public string TimelineTarget => Name.StartsWith("file.", StringComparison.Ordinal) ||
        Name is "terminal.run" or "project.patch" ? Target : "";
    public bool HasTimelineTarget => !string.IsNullOrWhiteSpace(TimelineTarget) && TimelineTarget != Name;
    public string Detail { get => detail; set => Set(ref detail, value); }
    public string Evidence { get => evidence; set { if (Set(ref evidence, value)) Changed(nameof(HasDetails)); } }
    public string Preview { get => preview; set { if (Set(ref preview, value)) Changed(nameof(HasDetails)); } }
    public bool HasDetails => !string.IsNullOrWhiteSpace(Target) || !string.IsNullOrWhiteSpace(Detail) || !string.IsNullOrWhiteSpace(Evidence);
    public string CompactIcon => IsVerified ? "✓" : IsFailed ? "✕" : IsAwaitingApproval ? "!" : "⋯";
    private string badge = "", commandOutput = "";
    public string Badge { get => badge; set { if (Set(ref badge, value)) Changed(nameof(CompactSummary)); } }
    public string CommandOutput { get => commandOutput; set { if (Set(ref commandOutput, value)) Changed(nameof(HasCommandOutput)); } }
    public bool HasCommandOutput => CommandOutput.Length != 0;
    public string CompactSummary => Badge.Length > 0 ? Badge : FormatCompactSummary(Name, Target, IsVerified);

    private static string FormatCompactSummary(string tool, string rawTarget, bool verified)
    {
        if (tool.StartsWith("cli.", StringComparison.Ordinal)) return "CLI · " + (rawTarget.Length > 0 ? rawTarget : "Command");
        if (tool == "application.list") return "List apps";
        if (tool is "window.list" or "desktop.list_windows") return "List windows";

        string shortTarget = string.Equals(rawTarget, tool, StringComparison.OrdinalIgnoreCase) ? "" : rawTarget ?? "";
        if (!string.IsNullOrWhiteSpace(shortTarget))
        {
            string trimmed = shortTarget.Trim().TrimEnd('\\', '/');
            int slash = trimmed.LastIndexOfAny(['\\', '/']);
            if (slash >= 0 && slash < trimmed.Length - 1)
                shortTarget = trimmed[(slash + 1)..];
            if (shortTarget.Length > 36)
                shortTarget = shortTarget[..33] + "…";
        }
        if (shortTarget.StartsWith("catalog:", StringComparison.OrdinalIgnoreCase) ||
            shortTarget.StartsWith("desktop://", StringComparison.OrdinalIgnoreCase))
            shortTarget = "";
        string verb = tool switch
        {
            "application.launch" => verified ? "Opened" : "Open",
            "application.focus" => verified ? "Focused" : "Focus",
            "application.close" or "desktop.close_app" or "desktop.close_window" => verified ? "Closed" : "Close",
            "fs.list" => "List folder",
            "fs.glob" => "Find files",
            "fs.grep" => "Search text",
            "fs.read" => "Read",
            "fs.write" => verified ? "Wrote" : "Write",
            "fs.patch" => "Patch",
            "fs.mkdir" => verified ? "Created folder" : "Create folder",
            "fs.move" => "Move",
            "fs.copy" => "Copy",
            "fs.delete" => "Remove",
            "file.create" => verified ? "Created" : "Create",
            "file.edit" or "project.patch" => verified ? "Edited" : "Edit",
            "file.read" or "project.read" => verified ? "Read" : "Read",
            "file.trash" => verified ? "Removed" : "Remove",
            "file.restore" => verified ? "Restored" : "Restore",
            "terminal.run" => verified ? "Ran" : "Run",
            "browser.navigate" => verified ? "Opened" : "Open",
            "browser.inspect" => verified ? "Inspected" : "Inspect",
            "browser.act" => verified ? "Interacted" : "Interact",
            "ui.click" or "pointer.act" => verified ? "Clicked" : "Click",
            "ui.type" or "window.enter_text" => verified ? "Entered text in" : "Enter text in",
            "keyboard.act" => verified ? "Used keyboard in" : "Use keyboard in",
            "desktop.press_keys" => verified ? "Sent" : "Send shortcut",
            "desktop.capture_screen" => "Capture monitor",
            "desktop.start_screen_recording" => verified ? "Started recording" : "Record screen",
            "desktop.stop_screen_recording" => verified ? "Saved recording" : "Stop recording",
            "desktop.verify" => verified ? "Checked desktop results" : "Check desktop results",
            "desktop.click" or "desktop.double_click" => verified ? "Clicked" : "Click",
            "desktop.right_click" => verified ? "Right-clicked" : "Right-click",
            "desktop.drag" => verified ? "Dragged" : "Drag",
            "desktop.move" => "Move pointer",
            "desktop.scroll" => "Scroll",
            "window.invoke" => verified ? "Activated control in" : "Activate control in",
            "window.set_state" => verified ? "Updated control in" : "Update control in",
            "ui.tree" => "Inspect controls",
            "terminal.status" or "process.status" => "Check process",
            "directory.list" => "List folder",
            "file.metadata" => "Check file",
            "project.overview" => "Inspect project",
            "project.search_text" => "Search project",
            "project.git_diff" => "Review changes",
            "window.focus" or "desktop.focus_window" or "desktop.switch_window" => shortTarget.Length == 0 ? "Focus window" : "Focus",
            "window.observe" => "Observe window",
            "screen.observe" => "Capture",
            "vision.authorize_image" => "Review screenshot",
            "objective.verify" => verified ? "Verified" : "Verify",
            "work.ask_user" => "Clarification",
            _ => ToolTitle(tool)
        };
        return string.IsNullOrWhiteSpace(shortTarget) ? verb : $"{verb} {shortTarget}";
    }
    internal static string ToolTitle(string tool)
    {
        string title = tool switch
        {
            "application.launch" => "Opening app",
            "desktop.list_windows" or "window.list" => "Finding windows",
            "desktop.focus_window" or "desktop.switch_window" or "window.focus" => "Focusing window",
            "desktop.close_app" or "desktop.close_window" => "Closing window",
            "window.observe" or "ui.tree" => "Inspecting controls",
            "screen.observe" => "Capturing window",
            "keyboard.act" => "Using keyboard",
            "desktop.press_keys" => "Sending Windows shortcut",
            "desktop.capture_screen" => "Capturing monitor",
            "desktop.verify" => "Checking desktop results",
            "desktop.click" or "desktop.double_click" => "Clicking",
            "desktop.right_click" => "Right-clicking",
            "desktop.drag" => "Dragging",
            "desktop.move" => "Moving pointer",
            "desktop.scroll" => "Scrolling",
            "pointer.act" => "Using pointer",
            "file.read" => "Reading file",
            "project.search_text" => "Searching project",
            _ => tool.Replace('.', ' ').Replace('_', ' ').Trim()
        };
        return title.Length == 0 ? "Action" : char.ToUpperInvariant(title[0]) + title[1..];
    }

}
internal sealed record MenuChoice(string Label, bool Available = true)
{
    public override string ToString() => Label;
}

internal sealed class ProviderForm : Observable
{
    public IReadOnlyList<ProviderChoice> Presets => ProviderPreset.Choices;
    public IReadOnlyList<ApiProtocol> Protocols => ProviderPreset.Protocols(Kind);
    private ProviderKind kind = ProviderKind.OpenAI;
    private string model = "", timeout = "120";
    private bool tools, remember, vision;
    private string displayName = "", maxTokens = "", thinkingLevel = "Default";
    private ApiProtocol protocol;
    public ProviderForm() => Reset();
    public string DisplayName { get => displayName; set => Set(ref displayName, value); }
    public bool Remember { get => remember; set => Set(ref remember, value); }
    public string MaxTokens { get => maxTokens; set => Set(ref maxTokens, value); }
    public bool ShowsMaxTokens => Protocol == ApiProtocol.AnthropicMessages;
    public string ThinkingLevel { get => thinkingLevel; set => Set(ref thinkingLevel, value ?? "Default"); }
    public string[] ThinkingLevels => ["Default", .. ProviderConfiguration.GeminiThinkingLevels(Protocol, ProviderPreset.For(Kind).BaseUrl, Model)];
    public bool ShowsThinking => ThinkingLevels.Length > 1;
    public string? ModelCatalogDestination => ModelCatalog.GetDestination(Kind);
    public void Reset()
    {
        Kind = ProviderKind.OpenAI;
        var defaults = ProviderPreset.For(Kind);
        Protocol = defaults.Protocol;
        Model = ""; DisplayName = ""; Timeout = "120"; Remember = false; Tools = true; Vision = false; MaxTokens = ""; ThinkingLevel = "Default";
    }
    public void Load(SavedProfile p)
    {
        Kind = p.Kind;
        Protocol = p.Config.Protocol; Model = p.Config.Model; DisplayName = p.DisplayName;
        Timeout = ((int)p.Config.Timeout.TotalSeconds).ToString(); Remember = p.Remember;
        Tools = p.Config.Capabilities.NativeFunctions; MaxTokens = p.Config.AnthropicMaxTokens?.ToString() ?? "";
        Vision = p.Config.Capabilities.Vision;
        ThinkingLevel = p.Config.GeminiThinkingLevel ?? "Default";
    }
    public ProviderKind Kind
    {
        get => kind;
        set
        {
            if (!ProviderPreset.IsSupported(value) || !Set(ref kind, value)) return;
            var p = ProviderPreset.For(Kind);
            Model = ""; Protocol = p.Protocol;
            Tools = true; Remember = false; MaxTokens = "";
            Changed(nameof(Protocols)); Changed(nameof(Destination));
            Changed(nameof(ModelCatalogDestination));
        }
    }
    public string Model { get => model; set { if (Set(ref model, value)) UpdateModelOptions(); } }
    public string Timeout { get => timeout; set { if (Set(ref timeout, value)) Changed(nameof(Destination)); } }
    public ApiProtocol Protocol
    {
        get => protocol;
        set
        {
            if (!Set(ref protocol, value)) return;
            UpdateModelOptions();
            Changed(nameof(ShowsMaxTokens));
        }
    }
    private void UpdateModelOptions()
    {
        Vision = ModelCatalog.SupportsImageByDefault(Kind, Model);
        ThinkingLevel = "Default";
        Changed(nameof(ThinkingLevels)); Changed(nameof(ShowsThinking)); Changed(nameof(Destination));
    }
    public bool Tools { get => tools; set => Set(ref tools, value); }
    public bool Vision { get => vision; set => Set(ref vision, value); }
    public ProviderConfiguration Build()
    {
        if (!int.TryParse(Timeout, out int seconds)) throw new ArgumentException("Enter a timeout of 1–120 seconds.");
        var p = ProviderPreset.For(Kind);
        if (!Protocols.Contains(Protocol)) throw new ArgumentException("Select a protocol supported by this preset.");
        int? cap = null;
        if (ShowsMaxTokens && !string.IsNullOrWhiteSpace(MaxTokens))
        {
            if (!int.TryParse(MaxTokens, out int tokens) || tokens is < 1 or > 8192)
                throw new ArgumentException("Enter an output token limit of 1–8192.");
            cap = tokens;
        }
        return ProviderConfiguration.From(p.Name, p.BaseUrl, Model.Trim(), seconds, Protocol)
            with
            {
                Capabilities = new ModelCapabilities(true, Tools, [.. ThinkingLevels.Skip(1)]) { Vision = Vision },
                AnthropicMaxTokens = cap, GeminiThinkingLevel = ThinkingLevel == "Default" ? null : ThinkingLevel
            };
    }
    public string Destination
    {
        get { try { return Build().Destination.AbsoluteUri; } catch (ArgumentException) { return "Complete the provider fields to preview the destination."; } }
    }
}
internal interface IDesktopConnection : IAiProvider, IDisposable
{
    Task CheckAsync(CancellationToken token);
}
internal sealed class DesktopConnection(ProviderConnection connection) : IDesktopConnection, IStreamingAgentProvider
{
    public Task<ProviderReply> RequestAsync(string text, CancellationToken token) => connection.RequestAsync(text, token);
    public Task CheckAsync(CancellationToken token) => connection.CheckConnectionAsync(token);
    public Task<AgentReply> ContinueAsync(AgentRequest request, CancellationToken token) => connection.ContinueAsync(request, token);
    public Task<AgentReply> ContinueStreamingAsync(AgentRequest request, Action<ProviderTextDelta> onDelta, CancellationToken token) =>
        connection.ContinueStreamingAsync(request, onDelta, token);
    public void Dispose() => connection.Dispose();
}
internal sealed class SessionProfile : IDisposable
{
    private readonly SessionCredential? credential;
    private string? sessionKey;
    public SessionProfile(SavedProfile saved, string? key, SessionCredential? credential, IDesktopConnection? connection)
    {
        Saved = saved;
        Connection = connection;
        this.credential = credential;
        sessionKey = key;
        Status = key != null ? "Configured · untested" : saved.Remember ? "Stored key unavailable" : "API key required";
    }
    public SavedProfile Saved { get; }
    public ProviderConfiguration Config => Saved.Config;
    internal IDesktopConnection? Connection { get; }
    public bool IsChatGpt => Connection is ChatGptConnection;
    public string DisplayName => Saved.DisplayName;
    public string Label => $"{DisplayName} / {Config.Model}";
    public string Status { get; set; }
    public string ConnectionCheckFeedback { get; set; } = "";
    public string CredentialStatus => sessionKey == null ? "No usable key" : Saved.Remember ? "Remembered on this PC" : "Session-only key";
    internal string? KeyForTrustedSettings => sessionKey;
    internal bool CanTranscribeAudio => credential != null && Saved.Kind == ProviderKind.OpenAI &&
        !IsChatGpt && OpenAiAudioTranscription.IsSupported(Config);
    internal Task<string?> TranscribeAudioAsync(EncodedAudio audio, CancellationToken token, string? terms = null) =>
        CanTranscribeAudio ? OpenAiAudioTranscription.TranscribeAsync(Config, credential!, audio, token, terms) : Task.FromResult<string?>(null);
    public bool ContainsCredential(string text) => credential?.MatchesContent(text) == true ||
        Connection is ChatGptConnection plan && plan.ContainsSecret(text);
    public void Dispose() { Connection?.Dispose(); credential?.Dispose(); sessionKey = null; }
}

internal sealed class ProjectContextSelectionItem : Observable
{
    private readonly Action onChanged;
    private bool isSelected;
    private int startLine = 1;
    private int endLine = 200;

    public ProjectContextSelectionItem(ProjectIndexedFile file, bool isSecretCandidate, Action onChanged)
    {
        RelativePath = file.RelativePath;
        Bytes = file.Bytes;
        IsSecretCandidate = isSecretCandidate;
        this.onChanged = onChanged;
    }

    public string RelativePath { get; }
    public long Bytes { get; }
    public bool IsSecretCandidate { get; }
    public bool CanSelect => !IsSecretCandidate;
    public string DisplayLabel => IsSecretCandidate
        ? $"{RelativePath} ({Bytes:N0} B · withheld)"
        : $"{RelativePath} ({Bytes:N0} B)";

    public bool IsSelected
    {
        get => isSelected;
        set
        {
            if (!CanSelect && value) return;
            if (Set(ref isSelected, value)) onChanged();
        }
    }

    public int StartLine
    {
        get => startLine;
        set { if (Set(ref startLine, Math.Max(1, value))) onChanged(); }
    }

    public int EndLine
    {
        get => endLine;
        set { if (Set(ref endLine, Math.Max(StartLine, value))) onChanged(); }
    }

    internal void RestoreSelection(int first, int last)
    {
        startLine = first;
        endLine = last;
        isSelected = true;
    }
}

public sealed class VerificationStageConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is VerificationStage stage ? WorkspaceViewModel.FormatVerificationStage(stage) : value?.ToString() ?? "";

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}
