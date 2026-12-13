using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using KYNOVELT.Core;
using KYNOVELT.Tools;

namespace KYNOVELT.Desktop;

internal sealed partial class DesktopCoordinateTools : IToolRegistry, IDesktopObjectiveObserver
{
    private const int ObservationLifetimeSeconds = 90;

    private static readonly ToolSchema ScreenObserveSchema = new(
        "screen.observe",
        "screen_observe",
        "Capture and mask the authorized window client area locally, compute reversible image-to-client-to-screen coordinates, and return bounded observation metadata. The host authorizes image transfer according to the user's permission mode. Use window_observe for accessibility metadata.",
        """{"type":"object","properties":{"target":{"type":"string"}},"required":["target"],"additionalProperties":false}""",
        FeedbackBytes: 18000,
        AllowRepeatedExecution: true);

    private static readonly ToolSchema PointerActSchema = new(
        "pointer.act",
        "pointer_act",
        "Perform one reviewed pointer gesture (click, doubleClick, rightClick, hover, move, scroll, or drag) inside an observed foreground enrolled window. Scroll uses vertical delta (positive up) by default or horizontal (positive right). A slider drag can specify its expected numeric value. Use space=image for captured PNG pixels, space=client for physical pixels from the client origin, or space=screen for absolute virtual-desktop physical pixels, including negative monitor coordinates. Use points inside the observed window. After a target switch, observe the returned target before sending further input. If the effect is uncertain or the scroll is blocked at a boundary, observe again.",
        """{"type":"object","properties":{"target":{"type":"string"},"obs":{"type":"string"},"op":{"type":"string","enum":["click","doubleClick","rightClick","hover","move","scroll","drag"]},"at":{"type":"object","properties":{"x":{"type":"integer"},"y":{"type":"integer"}},"required":["x","y"],"additionalProperties":false},"to":{"type":"object","properties":{"x":{"type":"integer"},"y":{"type":"integer"}},"required":["x","y"],"additionalProperties":false},"delta":{"type":"integer"},"axis":{"type":"string","enum":["vertical","horizontal"]},"expectedValue":{"type":"number"},"space":{"type":"string","enum":["image","client","screen"]}},"required":["target","obs","op","at"],"additionalProperties":false}""",
        FeedbackBytes: 18000,
        AllowRepeatedExecution: true);

    private static readonly ToolSchema KeyboardActSchema = new(
        "keyboard.act",
        "keyboard_act",
        "Send grounded keyboard text, navigation/action key (including Enter, Escape, Tab, F5, arrows, PageUp/PageDown, Home/End), or an allowed app-local shortcut (Ctrl+L and Ctrl+T in Chrome/Edge, Ctrl+W to close a tab in Full Access, Ctrl+Alt+I to open Chat in Visual Studio Code). Switch apps with desktop_list_windows and desktop_focus_window. Typing an HTTP(S) URL into an identified browser address bar also submits Enter. Check the result before any further input. Send input to an observed non-credential enrolled window surface and verify post-action state.",
        """{"type":"object","properties":{"target":{"type":"string"},"obs":{"type":"string"},"op":{"type":"string","enum":["type","key","shortcut"]},"element":{"type":"string"},"text":{"type":"string"},"key":{"type":"string"},"modifiers":{"type":"array","items":{"type":"string"}}},"required":["target","obs","op"],"additionalProperties":false}""",
        FeedbackBytes: 18000,
        AllowRepeatedExecution: true);

    private sealed record ScreenRecord(
        Guid ObsId,
        string FrameId,
        DesktopTarget Target,
        DesktopTarget.Geometry Geometry,
        UiCaptureGeometry VisualGeometry,
        FrameTransform Transform,
        string MaskedPixelHash,
        DateTimeOffset CapturedAt,
        bool RequiresOrdinarySurface,
        bool IsMonitor = false);

    private IReadOnlyList<DesktopTarget> windows => operations.Targets;
    private readonly bool automaticTargets;
    private readonly GraphicalWorker worker;
    private readonly DesktopOperations operations;
    private readonly Func<string, bool> containsSecret;
    private readonly AuthorizedWorkspace? workspace;
    private readonly Action<VisionObservation>? stageVisionObservation;
    private readonly TimeProvider clock;
    private readonly Action<AgentPng, string>? onLocalFrameCaptured;
    private readonly Func<DesktopTarget, CancellationToken, DesktopTarget?>? followForeground;
    private readonly ComputerUseCapabilities capabilities;
    private readonly object gate = new();
    private readonly Dictionary<Guid, ScreenRecord> screenObservations = [];
    private VisionObservation? pendingVisionObservation;

    internal DesktopCoordinateTools(
        IReadOnlyList<DesktopTarget> windows,
        GraphicalWorker worker,
        DesktopOperations operations,
        Func<string, bool> containsSecret,
        AuthorizedWorkspace? workspace = null,
        Action<VisionObservation>? stageVisionObservation = null,
        TimeProvider? clock = null,
        Action<AgentPng, string>? onLocalFrameCaptured = null,
        ComputerUseCapabilities? capabilities = null,
        bool automaticTargets = false,
        Func<DesktopTarget, CancellationToken, DesktopTarget?>? followForeground = null,
        DesktopWindowNavigation? monitorNavigation = null,
        bool allowScreenshotSave = false)
    {
        this.automaticTargets = automaticTargets;
        this.followForeground = followForeground;
        this.worker = worker;
        this.operations = operations;
        this.containsSecret = containsSecret;
        this.workspace = workspace;
        this.stageVisionObservation = stageVisionObservation;
        this.clock = clock ?? TimeProvider.System;
        this.onLocalFrameCaptured = onLocalFrameCaptured;
        this.capabilities = capabilities ?? operations.Capabilities;
        this.monitorNavigation = monitorNavigation;
        this.allowScreenshotSave = allowScreenshotSave;
        Declarations = [.. BuildDeclarations(automaticTargets ? 1 : windows.Count, this.capabilities),
            .. BuildMonitorDeclarations(this.capabilities, monitorNavigation != null)];
    }

    public IReadOnlyList<ToolSchema> Declarations { get; }

    internal static IReadOnlyList<ToolSchema> BuildDeclarations(int windowCount, ComputerUseCapabilities caps)
    {
        if (windowCount == 0) return [];
        var list = new List<ToolSchema>(3) { ScreenObserveSchema };
        if (caps.CanClick || caps.CanScroll) list.Add(PointerActSchema);
        if (caps.CanType) list.Add(KeyboardActSchema);
        return list.AsReadOnly();
    }

    internal static bool IsPointerOpAllowed(string op, ComputerUseCapabilities caps) => op switch
    {
        "scroll" => caps.CanScroll,
        "click" or "doubleClick" or "rightClick" or "hover" or "move" or "drag" => caps.CanClick,
        _ => false
    };

    public ITool Resolve(string name)
    {
        if (monitorNavigation != null && name == MonitorCaptureSchema.Name) return new MonitorCaptureTool(this);
        if (monitorNavigation != null && MonitorPointerSchemas.TryGetValue(name, out var pointer))
            return new MonitorPointerTool(this, pointer.Schema, pointer.Gesture);
        if (!automaticTargets && windows.Count == 0) throw new RejectedRequest("Unsupported tool.");
        return name switch
        {
            "screen.observe" => new ScreenObserveTool(this),
            "pointer.act" when capabilities.CanClick || capabilities.CanScroll => new PointerActTool(this),
            "keyboard.act" when capabilities.CanType => new KeyboardActTool(this),
            "pointer.act" or "keyboard.act" => throw new RejectedRequest($"'{name}' is disabled by Computer Use capabilities.", FailureKind.ScopeOrPermission),
            _ => throw new RejectedRequest("Unsupported tool.")
        };
    }

    internal ContinuationVisionReviewTool CreateImageReviewTool() =>
        new(operations.Scope, () => operations.IsRevoked, VerifyStagedVisualAsync, clock, operations.AllowsRoutineFullAccess);

    internal Func<AgentRequest, CancellationToken, Task<ApprovedAgentImage?>> CreateTurnImageReview(
        ContinuationVisionReviewTool reviewTool,
        IActionPolicy policy,
        IApprovalChannel approval,
        TimeSpan approvalWindow,
        DateTimeOffset taskDeadline,
        ImageRoute route,
        Guid profileId,
        string profileLabel,
        string objective,
        Action<VisionObservation?>? onObservationPreview = null,
        Action<AgentAction>? onActionRecorded = null)
    {
        return async (request, token) =>
        {
            var staged = Interlocked.Exchange(ref pendingVisionObservation, null);
            if (staged == null) return null;
            if (operations.IsRevoked)
                throw new RejectedRequest("Window access was revoked.", FailureKind.ScopeOrPermission);
            staged.EnsureCurrent(clock);
            ApprovalRequest? approvalRequest = null;
            try
            {
                var call = reviewTool.PrepareTurn(staged, request, route, profileId, profileLabel, objective);
                var details = reviewTool.Validate(call.Arguments);
                var actionId = Guid.NewGuid();
                var actionIdentity = new ActionIdentity(request.TaskId, actionId);
                var binding = new ActionBinding(request.TaskId, actionId, reviewTool.Schema.Name, reviewTool.Risk, details);
                token.ThrowIfCancellationRequested();
                approvalRequest = policy.Evaluate(binding, approvalWindow);

                if (approvalRequest.Decision == PolicyDecision.Deny)
                {
                    var denied = new ToolResult(ExecutionStatus.Denied, "Permission denied for screenshot sharing.", Failure: FailureKind.ScopeOrPermission, Identity: actionIdentity);
                    onActionRecorded?.Invoke(new AgentAction(reviewTool.Schema.Name, denied));
                    throw new RejectedRequest(denied.Message);
                }

                ApprovalResponse? receipt = null;
                if (approvalRequest.Decision == PolicyDecision.Review)
                {
                    onObservationPreview?.Invoke(staged);
                    using var timer = new CancellationTokenSource(approvalWindow, clock);
                    using var reviewCts = CancellationTokenSource.CreateLinkedTokenSource(token, timer.Token);
                    try
                    {
                        receipt = await approval.ReviewAsync(approvalRequest, reviewCts.Token).WaitAsync(reviewCts.Token).ConfigureAwait(false);
                        reviewCts.Token.ThrowIfCancellationRequested();
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested && timer.IsCancellationRequested)
                    {
                        var timedOut = new ToolResult(ExecutionStatus.ApprovalTimedOut, "Screenshot sharing approval timed out.", Failure: FailureKind.ApprovalExpired, Identity: actionIdentity);
                        onActionRecorded?.Invoke(new AgentAction(reviewTool.Schema.Name, timedOut));
                        throw new RejectedRequest(timedOut.Message);
                    }

                    if (approvalRequest.ExpiresAt <= clock.GetUtcNow())
                    {
                        var expired = new ToolResult(ExecutionStatus.ApprovalTimedOut, "Screenshot sharing approval expired.", Failure: FailureKind.ApprovalExpired, Identity: actionIdentity);
                        onActionRecorded?.Invoke(new AgentAction(reviewTool.Schema.Name, expired));
                        throw new RejectedRequest(expired.Message);
                    }
                    if (receipt == null)
                    {
                        var denied = new ToolResult(ExecutionStatus.Denied, "User denied screenshot sharing.", Failure: FailureKind.UserDenied, Identity: actionIdentity);
                        onActionRecorded?.Invoke(new AgentAction(reviewTool.Schema.Name, denied));
                        throw new RejectedRequest(denied.Message);
                    }
                }

                if (!policy.Consume(approvalRequest, binding, receipt))
                {
                    var denied = new ToolResult(ExecutionStatus.Denied, "Screenshot sharing permission could not be confirmed.", Failure: FailureKind.ScopeOrPermission, Identity: actionIdentity);
                    onActionRecorded?.Invoke(new AgentAction(reviewTool.Schema.Name, denied));
                    throw new RejectedRequest(denied.Message);
                }

                var approvalResult = await reviewTool.ExecuteAsync(details, new ActionExecutionContext(actionIdentity, taskDeadline, token)).ConfigureAwait(false);
                approvalResult = approvalResult with { Identity = actionIdentity };
                onActionRecorded?.Invoke(new AgentAction(reviewTool.Schema.Name, approvalResult));
                if (approvalResult.Status == ExecutionStatus.Cancelled)
                    throw new OperationCanceledException(token);
                if (approvalResult.Status != ExecutionStatus.Verified)
                    throw new RejectedRequest(approvalResult.Message, approvalResult.Failure);
                var image = await reviewTool.TakeTurnImageAsync(request, token).ConfigureAwait(false);
                if (approvalRequest.Decision == PolicyDecision.Permit)
                    image.TransportEncoder = VisionImageEncoder.EncodeForTransport;
                return image;
            }
            finally
            {
                if (approvalRequest != null) policy.Close(approvalRequest);
                reviewTool.ClearPending();
                onObservationPreview?.Invoke(null);
            }
        };
    }

    private Task VerifyStagedVisualAsync(VisionObservation observation, CancellationToken token) =>
        worker.RunAsync(ct =>
        {
            using var dpiScope = new ThreadDpiScope();
            if (operations.IsRevoked)
                throw new RejectedRequest("Window access was revoked.", FailureKind.ScopeOrPermission);
            if (observation.IsMonitor)
            {
                AuthorizeMonitorObservation(observation, ct);
                return true;
            }
            ScreenRecord? rec;
            lock (gate)
            {
                screenObservations.TryGetValue(observation.Id, out rec);
            }
            if (rec == null || rec.Target.IsDisposed || clock.GetUtcNow() - rec.CapturedAt > TimeSpan.FromSeconds(ObservationLifetimeSeconds))
                throw new RejectedRequest("The visual observation expired or was replaced. Capture a fresh image.");
            VerifyScreenPixels(rec, ct);
            return true;
        }, token);

    private void VerifyScreenPixels(ScreenRecord rec, CancellationToken ct)
    {
        using var dpi = new ThreadDpiScope();
        var monitor = rec.IsMonitor ? RequireMonitorObservation(rec.ObsId, approved: true).Frame : null;
        if (rec.Target.Require() != rec.Geometry || rec.Target.Generation != rec.Transform.Generation)
            throw new RejectedRequest("The observed window geometry or generation changed. Capture a fresh image.");
        var fresh = monitor == null
            ? rec.Target.CaptureMasked(ct, rec.RequiresOrdinarySurface ? Sensitive : null)
            : DesktopMonitorCapture.RecaptureRegion(monitor.Monitor, rec.VisualGeometry, Sensitive, ct);
        try
        {
            if (rec.Target.Require() != rec.Geometry || fresh.Geometry != rec.VisualGeometry ||
                !string.Equals(Convert.ToHexString(SHA256.HashData(fresh.Bgr32)), rec.MaskedPixelHash, StringComparison.Ordinal))
                throw new RejectedRequest("The visible window content changed after image review.",
                    rec.IsMonitor ? FailureKind.DesktopFocusChanged : FailureKind.Validation);
        }
        finally { Array.Clear(fresh.Bgr32); }
    }

    private DesktopTarget ObserveActionTarget(DesktopTarget source, CancellationToken token, bool mayOpenWindow = false)
    {
        if (followForeground == null) return source;
        bool chromePicker = mayOpenWindow && DesktopTarget.IsChromePicker(source.Identity.Image, source.Identity.Title);
        if (source.MightBeForeground() && !chromePicker) return source;
        var successor = DesktopWindowNavigation.WaitForForegroundSuccessor(source, followForeground, token,
            mayOpenWindow ? TimeSpan.FromSeconds(4) : TimeSpan.Zero, whileSourceIsForeground: chromePicker);
        if (successor != null) return successor;
        if (source.MightBeForeground()) return source;
        throw new RejectedRequest(
                "Input was submitted and the foreground changed. List and focus the new window before continuing.",
                FailureKind.DesktopFocusChanged);
    }

    private bool Sensitive(string value) => containsSecret(value) || EntryContent.LooksSecret(value);

    public string DescribeCheck(string kind, string reference) => kind == "controlState"
        ? operations.Describe(reference) : ResolveTarget(reference).Identity.Application +
            (kind switch { "chromeProfile" => " · Chrome profile", "titleContains" => " · Window title", "windowOpened" => " · Opened",
                "windowClosed" => " · Closed", _ => " · Open window" });

    public RequirementState CheckDesktop(string kind, string reference, string? expected, string? observation,
        Guid task, CancellationToken token)
    {
        if (kind == "controlState") return operations.Check(reference, expected!, token);
        if (kind is "windowOpened" or "windowClosed")
            return operations.HasWindowEvent(reference, closing: kind == "windowClosed")
                ? RequirementState.Verified : RequirementState.Unverifiable;
        try
        {
            var target = ResolveTarget(reference);
            return worker.RunAsync(ct =>
            {
                using var dpi = new ThreadDpiScope();
                if (operations.IsRevoked) return RequirementState.Unverifiable;
                var geometry = target.Require();
                if (!target.IsOrdinarySurface(geometry)) return RequirementState.Unverifiable;
                if (kind == "windowOpen") return RequirementState.Verified;
                bool requestedProfile = operations.RequestedChromeProfile is { } name &&
                    name.Equals(expected, StringComparison.OrdinalIgnoreCase) &&
                    target.Identity.ProcessName.Equals("chrome", StringComparison.OrdinalIgnoreCase) && !target.IsChromeProfilePicker;
                if (requestedProfile && operations.ConfirmChromeProfile(target)) return RequirementState.Verified;
                if (kind == "chromeProfile" && !requestedProfile) return RequirementState.Unverifiable;
                if (observation == null || !TryResolveObservation(observation, target, out var id, out var seen, out long generation, out _) ||
                    seen != geometry || generation != target.Generation)
                    return RequirementState.Unverifiable;
                if (Volatile.Read(ref latestMonitor) is { } latest && id == latest.Observation.Id && latest.Task != task)
                    return RequirementState.Unverifiable;
                if (kind == "chromeProfile")
                {
                    // Visual confirmation must refer to this task's current approved post-launch frame.
                    return latestMonitor is { Approved: true } frame && frame.Task == task && frame.Observation.Id == id &&
                        frame.Frame.Foreground?.Target == target && operations.ConfirmVisualProfile(target)
                        ? RequirementState.Verified : RequirementState.Unverifiable;
                }
                string title = target.ReadTitle(geometry);
                if (Sensitive(title) || InteractiveActionSafety.IsProtectedSurface(title))
                    return RequirementState.Unverifiable;
                return title.Contains(expected!, StringComparison.OrdinalIgnoreCase) ? RequirementState.Verified : RequirementState.Failed;
            }, token).GetAwaiter().GetResult();
        }
        catch (Exception error) when (error is RejectedRequest or TimeoutException or InvalidOperationException or
            System.Runtime.InteropServices.COMException)
        { return RequirementState.Unverifiable; }
    }

    private DesktopTarget ResolveTarget(string targetId)
    {
        var target = windows.SingleOrDefault(w => w.Id == targetId)
            ?? throw new RejectedRequest("Unknown target. List enrolled windows.");
        if (target.IsDisposed)
            throw new RejectedRequest("Window access was revoked.", FailureKind.ScopeOrPermission);
        return target;
    }

    private void StoreScreenRecord(ScreenRecord record)
    {
        var now = clock.GetUtcNow();
        lock (gate)
        {
            foreach (Guid expired in screenObservations.Values
                .Where(r => now - r.CapturedAt > TimeSpan.FromSeconds(ObservationLifetimeSeconds) || r.Target.IsDisposed)
                .Select(r => r.ObsId)
                .ToArray())
            {
                screenObservations.Remove(expired);
            }
            if (screenObservations.Count >= 64)
            {
                foreach (Guid oldest in screenObservations.Values
                    .OrderBy(r => r.CapturedAt)
                    .Take(screenObservations.Count - 63)
                    .Select(r => r.ObsId)
                    .ToArray())
                {
                    screenObservations.Remove(oldest);
                }
            }
            screenObservations[record.ObsId] = record;
        }
    }

    private bool TryResolveObservation(string obsRaw, DesktopTarget target,
        out Guid obsId, out DesktopTarget.Geometry geometry, out long generation, out FrameTransform? transform)
    {
        obsId = default;
        geometry = null!;
        generation = 0;
        transform = null;
        if (operations.IsRevoked || target.IsDisposed || string.IsNullOrWhiteSpace(obsRaw))
            return false;

        if (Guid.TryParse(obsRaw, out var parsed))
        {
            ScreenRecord? rec;
            lock (gate) screenObservations.TryGetValue(parsed, out rec);
            rec ??= FindMonitorScreenRecord(parsed, target);
            if (rec != null)
            {
                if (rec.Target != target || rec.Target.IsDisposed ||
                    clock.GetUtcNow() - rec.CapturedAt > TimeSpan.FromSeconds(ObservationLifetimeSeconds) ||
                    rec.IsMonitor && !IsApprovedMonitorObservation(rec.ObsId))
                    return false;
                obsId = rec.ObsId;
                geometry = rec.Geometry;
                generation = rec.Transform.Generation;
                transform = rec.Transform;
                return true;
            }
        }

        if (operations.TryGetObservation(obsRaw, out var opTarget, out var opGeom, out var opObsId, out var opGen) &&
            opTarget == target)
        {
            obsId = opObsId;
            geometry = opGeom;
            generation = opGen;
            return true;
        }

        return false;
    }

    private string BuildPostActionPayload(DesktopTarget target, DesktopTarget.Sample postSample,
        string? focusedRole = null)
    {
        string baseJson = operations.RecordPostActionSample(target, postSample);
        var node = JsonNode.Parse(baseJson)!.AsObject();
        if (operations.ConfirmedChromeProfile != null && operations.ConfirmChromeProfile(target))
            node["chromeProfileVerified"] = true;
        if (node["obs"] != null)
            node["postObs"] = node["obs"]!.DeepClone();
        if (!string.IsNullOrWhiteSpace(focusedRole))
            node["focusedRole"] = focusedRole;
        string enriched = node.ToJsonString();
        return Encoding.UTF8.GetByteCount(enriched) <= 16000 && !Sensitive(enriched) ? enriched : baseJson;
    }

    private static string ResolveWorkspaceDialogPath(AuthorizedWorkspace authorized, string requested)
    {
        if (!authorized.Writable) throw new RejectedRequest("Saving a file requires a writable authorized workspace.");
        if (string.IsNullOrWhiteSpace(requested)) throw new RejectedRequest("File dialog path cannot be empty.");
        string trimmed = requested.Trim();
        if (trimmed.StartsWith("\\\\", StringComparison.Ordinal) || trimmed.Contains("..", StringComparison.Ordinal) ||
            trimmed.IndexOfAny(['\0', '*', '?', '"', '<', '>', '|']) >= 0)
            throw new RejectedRequest("File dialog paths must be safe relative or workspace-contained paths.");

        string relative;
        if (Path.IsPathRooted(trimmed))
        {
            if (!Path.IsPathFullyQualified(trimmed))
                throw new RejectedRequest("File dialog paths must remain inside the authorized writable workspace.");
            string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed));
            if (!AuthorizedWorkspace.Within(full, authorized.Root) || full.Equals(authorized.Root, StringComparison.OrdinalIgnoreCase))
                throw new RejectedRequest("File dialog paths must remain inside the authorized writable workspace.");
            relative = Path.GetRelativePath(authorized.Root, full);
        }
        else
        {
            if (trimmed.Contains(':', StringComparison.Ordinal))
                throw new RejectedRequest("External drive paths are not permitted in file dialogs.");
            relative = trimmed;
        }

        string resolved = authorized.Resolve(relative);
        CommandCatalog.EnsureNoReparseSegments(authorized.Root);
        CommandCatalog.EnsureNoReparseSegments(resolved);
        return resolved;
    }

    private sealed class ScreenObserveTool(DesktopCoordinateTools owner) : ITool
    {
        public ToolSchema Schema => ScreenObserveSchema;
        public Risk Risk => Risk.Routine;
        private DesktopTarget? target;
        private ActionDetails? accepted;

        public ActionDetails Validate(string arguments)
        {
            accepted = null;
            target = null;
            if (owner.operations.IsRevoked)
                throw new RejectedRequest("Window access was revoked. Refresh and re-enroll a window.", FailureKind.ScopeOrPermission);
            if (Encoding.UTF8.GetByteCount(arguments) > 512)
                throw new RejectedRequest("Observation arguments exceed their limit.");
            using var doc = JsonDocument.Parse(arguments, FileCreationSchema.JsonOptions);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal).SetEquals(["target"]) ||
                root.GetProperty("target").ValueKind != JsonValueKind.String)
                throw new RejectedRequest("Invalid screen.observe arguments.");

            target = owner.ResolveTarget(root.GetProperty("target").GetString()!);
            string preview = $"{target.Identity.Application} · PID {target.Identity.Pid} · HWND 0x{target.Identity.Handle:X}\n" +
                "Capture and mask the local client area and return coordinate geometry metadata without uploading pixels.";
            return accepted = new ActionDetails(owner.operations.Scope, target.Identity.Application, arguments, preview);
        }

        public async Task<ToolResult> ExecuteAsync(ActionDetails details, ActionExecutionContext context)
        {
            if (accepted != details || details.ResourceScope != owner.operations.Scope ||
                owner.operations.IsRevoked || target == null || target.IsDisposed)
                return new(ExecutionStatus.Rejected, "Window access was revoked. Refresh and re-enroll a window.", Failure: FailureKind.ScopeOrPermission);
            accepted = null;

            try
            {
                var (payload, stagedObservation, localPng, localSummary) = await owner.worker.RunAsync(ct =>
                {
                    using var dpiScope = new ThreadDpiScope();
                    if (owner.operations.IsRevoked || target.IsDisposed)
                        throw new RejectedRequest("Window access was revoked.", FailureKind.ScopeOrPermission);
                    var geometry = target.Require();
                    bool requiresOrdinarySurface = owner.operations.AllowsRoutineFullAccess && owner.stageVisionObservation != null;
                    var pixels = target.CaptureMasked(ct, requiresOrdinarySurface ? owner.Sensitive : null);
                    try
                    {
                        var postGeometry = target.Require();
                        if (postGeometry != geometry)
                            throw new RejectedRequest("Window geometry changed during capture. Observe again.");
                        long gen = target.Generation;
                        var (png, transform, pixelHash) = VisionImageEncoder.EncodeMaskedPixelsOnly(pixels, gen, ct);
                        var obsId = Guid.NewGuid();
                        string frameId = Guid.NewGuid().ToString("N");
                        var capturedAt = owner.clock.GetUtcNow();
                        var visualGeom = pixels.Geometry!;
                        owner.StoreScreenRecord(new ScreenRecord(obsId, frameId, target, postGeometry, visualGeom, transform, pixelHash, capturedAt, requiresOrdinarySurface));

                        VisionObservation? staged = null;
                        if (owner.stageVisionObservation != null)
                        {
                            var state = new UiVisualState(obsId, capturedAt, visualGeom, [], pixelHash, transform);
                            staged = new VisionObservation(obsId, state, png, capturedAt.AddSeconds(ObservationLifetimeSeconds), transform);
                        }

                        string appLabel = owner.Sensitive(target.Identity.Application) ? "Authorized window" : target.Identity.Application;
                        string summary = $"{appLabel} · {transform.ImageWidth}×{transform.ImageHeight} (client {transform.ClientWidth}×{transform.ClientHeight} @ {transform.Dpi} DPI)";

                        string json = JsonSerializer.Serialize(new
                        {
                            obs = obsId,
                            target = target.Id,
                            frame = frameId,
                            generation = gen,
                            size = new { width = transform.ImageWidth, height = transform.ImageHeight },
                            originalSize = new { width = transform.ClientWidth, height = transform.ClientHeight },
                            clientOrigin = new { x = transform.ClientScreenX, y = transform.ClientScreenY },
                            dpi = transform.Dpi,
                            display = postGeometry.Coordinates?.Describe(transform),
                            monitor = new
                            {
                                left = transform.MonitorLeft,
                                top = transform.MonitorTop,
                                right = transform.MonitorRight,
                                bottom = transform.MonitorBottom
                            }
                        });
                        return (json, staged, png, summary);
                    }
                    finally
                    {
                        Array.Clear(pixels.Bgr32);
                    }
                }, context.Cancellation).ConfigureAwait(false);

                if (!owner.operations.IsRevoked && !target.IsDisposed)
                {
                    owner.onLocalFrameCaptured?.Invoke(localPng, localSummary);
                    if (stagedObservation != null && owner.stageVisionObservation != null)
                    {
                        Volatile.Write(ref owner.pendingVisionObservation, stagedObservation);
                        owner.stageVisionObservation(stagedObservation);
                    }
                }

                return new(ExecutionStatus.Verified, "Captured local window frame and reversible coordinate transform.",
                    new UiEvidence(details.Target, "Masked local screen observation", target.Identity.Pid, Schema.Name, "Frame observed"),
                    ModelData: payload);
            }
            catch (OperationCanceledException) { return new(ExecutionStatus.Cancelled, "Screen observation cancelled.", Failure: FailureKind.Cancelled); }
            catch (RejectedRequest e)
            {
                return new(ExecutionStatus.Rejected, e.Message,
                    Failure: owner.operations.IsRevoked ? FailureKind.ScopeOrPermission : FailureKind.Validation);
            }
            catch (Exception e) when (e is TimeoutException or InvalidOperationException or System.Runtime.InteropServices.COMException or IOException)
            {
                return new(ExecutionStatus.ExecutionFailed, "Windows could not capture the authorized window.", Failure: FailureKind.Execution);
            }
        }
    }

    private sealed class PointerActTool(DesktopCoordinateTools owner) : ITool
    {
        public ToolSchema Schema => PointerActSchema;
        public Risk Risk => prepared?.Risk ?? Risk.HighImpact;

        private sealed record PreparedPointer(
            DesktopTarget Target,
            DesktopTarget.Geometry Geometry,
            Guid ObsId,
            long Generation,
            string Op,
            int ScreenAtX,
            int ScreenAtY,
            int? ScreenToX,
            int? ScreenToY,
            int? Delta,
            bool Horizontal,
            double? ExpectedValue,
            Risk Risk,
            bool Monitor);

        private PreparedPointer? prepared;
        private ActionDetails? accepted;

        public ActionDetails Validate(string arguments)
        {
            accepted = null;
            prepared = null;
            if (owner.operations.IsRevoked)
                throw new RejectedRequest("Window access was revoked. Refresh and re-enroll a window.", FailureKind.ScopeOrPermission);
            if (!owner.capabilities.CanClick && !owner.capabilities.CanScroll)
                throw new RejectedRequest("Pointer actions are disabled by Computer Use capabilities.", FailureKind.ScopeOrPermission);
            if (Encoding.UTF8.GetByteCount(arguments) > 1024)
                throw new RejectedRequest("Pointer arguments exceed their limit.");

            using var doc = JsonDocument.Parse(arguments, FileCreationSchema.JsonOptions);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new RejectedRequest("Invalid pointer arguments.");

            var keys = root.EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
            if (!keys.Contains("target") || !keys.Contains("obs") || !keys.Contains("op") || !keys.Contains("at") ||
                keys.Any(k => k is not ("target" or "obs" or "op" or "at" or "to" or "delta" or "axis" or "expectedValue" or "space")))
                throw new RejectedRequest("Unexpected or missing pointer arguments.");

            string targetId = ReadRequiredString(root, "target");
            string obsRaw = ReadRequiredString(root, "obs");
            string op = ReadRequiredString(root, "op");
            if (op is not ("click" or "doubleClick" or "rightClick" or "hover" or "move" or "scroll" or "drag"))
                throw new RejectedRequest("Unsupported pointer operation.");
            if (!IsPointerOpAllowed(op, owner.capabilities))
                throw new RejectedRequest($"Pointer '{op}' actions are disabled by Computer Use capabilities.", FailureKind.ScopeOrPermission);

            bool hasTo = root.TryGetProperty("to", out var toElem);
            bool hasDelta = root.TryGetProperty("delta", out var deltaElem);
            if (op == "drag" && !hasTo) throw new RejectedRequest("Drag requires a destination 'to' coordinate.");
            if (op != "drag" && hasTo) throw new RejectedRequest("'to' is allowed only for drag.");
            if (op == "scroll" && !hasDelta) throw new RejectedRequest("Scroll requires a non-zero 'delta'.");
            if (op != "scroll" && hasDelta) throw new RejectedRequest("'delta' is allowed only for scroll.");

            bool horizontal = false;
            if (keys.Contains("axis"))
            {
                string axis = ReadRequiredString(root, "axis");
                if (op != "scroll" || axis is not ("vertical" or "horizontal"))
                    throw new RejectedRequest("'axis' must be vertical or horizontal and is allowed only for scroll.");
                horizontal = axis == "horizontal";
            }
            double? expectedValue = null;
            if (root.TryGetProperty("expectedValue", out var expected))
            {
                if (op != "drag" || expected.ValueKind != JsonValueKind.Number || !expected.TryGetDouble(out double value) || !double.IsFinite(value))
                    throw new RejectedRequest("'expectedValue' must be a finite number and is allowed only for drag.");
                expectedValue = value;
            }

            int? delta = null;
            if (hasDelta)
            {
                if (deltaElem.ValueKind != JsonValueKind.Number || !deltaElem.TryGetInt32(out int d) || d == 0 || d < -1200 || d > 1200)
                    throw new RejectedRequest("Scroll 'delta' must be a non-zero integer between -1200 and 1200.");
                delta = d;
            }

            var (atX, atY) = ReadPoint(root.GetProperty("at"));
            (int X, int Y)? toPt = hasTo ? ReadPoint(toElem) : null;

            string? explicitSpace = null;
            if (root.TryGetProperty("space", out var spaceElem))
            {
                if (spaceElem.ValueKind != JsonValueKind.String)
                    throw new RejectedRequest("Invalid coordinate space.");
                explicitSpace = spaceElem.GetString();
                if (explicitSpace is not ("image" or "client" or "screen"))
                    throw new RejectedRequest("Coordinate space must be 'image', 'client', or 'screen'.");
            }

            var target = owner.ResolveTarget(targetId);
            if(target.Identity.Application=="Explorer")
                throw new RejectedRequest("Explorer input requires a workspace-bound shell view. Use the authorized filesystem tools.",FailureKind.ScopeOrPermission);
            if (!owner.TryResolveObservation(obsRaw, target, out var obsId, out var obsGeom, out long obsGen, out var transform))
                throw new RejectedRequest("Observation expired, unknown, or belongs to another window. Observe again.");

            string space = explicitSpace ?? (transform != null ? "image" : "client");
            if (space == "image" && transform == null)
                throw new RejectedRequest("Image coordinate space requires an active screen.observe frame.");

            var (currentGeom, currentGen, clientBounds) = owner.worker.RunAsync(_ =>
            {
                using var dpiScope = new ThreadDpiScope();
                var g = target.Require();
                return (g, target.Generation, target.GetClientBounds(g));
            }, default).GetAwaiter().GetResult();

            if (currentGeom != obsGeom || currentGen != obsGen)
                throw new RejectedRequest("Target window geometry or state changed after observation. Observe again.");

            int screenAtX, screenAtY;
            int? screenToX = null, screenToY = null;
            if (space == "image")
            {
                var t = transform!;
                if (!t.ContainsImagePoint(atX, atY))
                    throw new RejectedRequest("Pointer 'at' coordinate is outside the observed image.");
                (screenAtX, screenAtY) = t.ImageToScreen(atX, atY);
                if (toPt is { } to)
                {
                    if (!t.ContainsImagePoint(to.X, to.Y))
                        throw new RejectedRequest("Pointer 'to' coordinate is outside the observed image.");
                    var (tx, ty) = t.ImageToScreen(to.X, to.Y);
                    screenToX = tx;
                    screenToY = ty;
                }
            }
            else if (space == "screen")
            {
                (screenAtX, screenAtY) = (atX, atY);
                if (toPt is { } to) (screenToX, screenToY) = (to.X, to.Y);
            }
            else
            {
                if (atX < 0 || atX >= clientBounds.Width || atY < 0 || atY >= clientBounds.Height)
                    throw new RejectedRequest("Pointer 'at' coordinate is outside the client bounds.");
                screenAtX = clientBounds.X + atX;
                screenAtY = clientBounds.Y + atY;
                if (toPt is { } to)
                {
                    if (to.X < 0 || to.X >= clientBounds.Width || to.Y < 0 || to.Y >= clientBounds.Height)
                        throw new RejectedRequest("Pointer 'to' coordinate is outside the client bounds.");
                    screenToX = clientBounds.X + to.X;
                    screenToY = clientBounds.Y + to.Y;
                }
            }

            if (screenAtX < clientBounds.X || screenAtX >= clientBounds.X + clientBounds.Width ||
                screenAtY < clientBounds.Y || screenAtY >= clientBounds.Y + clientBounds.Height)
                throw new RejectedRequest("Mapped pointer 'at' coordinate falls outside target bounds.");
            if (screenToX is { } stx && screenToY is { } sty &&
                (stx < clientBounds.X || stx >= clientBounds.X + clientBounds.Width ||
                 sty < clientBounds.Y || sty >= clientBounds.Y + clientBounds.Height))
                throw new RejectedRequest("Mapped pointer 'to' coordinate falls outside target bounds.");
            if (screenToX == screenAtX && screenToY == screenAtY)
                throw new RejectedRequest("Drag requires a distinct destination.");

            Risk risk = Risk.HighImpact;
            bool monitor = owner.IsApprovedMonitorObservation(obsId);
            if (owner.operations.AllowsRoutineFullAccess && target.IsOrdinarySurface(obsGeom))
            {
                if (monitor)
                {
                    risk = owner.worker.RunAsync(_ =>
                    {
                        using var dpi = new ThreadDpiScope();
                        bool RequiresReview(int x, int y) => InteractiveActionSafety.IsImpactfulControl(
                            DesktopCoordinateInput.HitTestEligible(target, obsGeom, x, y,
                                owner.Sensitive, requireForeground: false).Current.Name);
                        return RequiresReview(screenAtX, screenAtY) ||
                            op == "drag" && RequiresReview(screenToX!.Value, screenToY!.Value)
                                ? Risk.HighImpact : Risk.Sensitive;
                    }, default).GetAwaiter().GetResult();
                }
                else if (op is "click" or "doubleClick")
                {
                    if (target.MightBeForeground() && owner.worker.RunAsync(_ =>
                        !InteractiveActionSafety.IsImpactfulControl(DesktopCoordinateInput.HitTestEligible(
                            target, obsGeom, screenAtX, screenAtY, owner.Sensitive).Current.Name), default).GetAwaiter().GetResult())
                        risk = Risk.Sensitive;
                }
                else if (op != "drag") risk = Risk.Sensitive;
            }

            prepared = new PreparedPointer(target, obsGeom, obsId, obsGen, op, screenAtX, screenAtY,
                screenToX, screenToY, delta, horizontal, expectedValue, risk, monitor);
            string destText = screenToX is { } x2 && screenToY is { } y2 ? $" -> screen ({x2},{y2})" : "";
            string deltaText = delta is { } d2 ? $" · {(horizontal ? "horizontal" : "vertical")} delta {d2}" : "";
            string valueText = expectedValue is { } ev ? FormattableString.Invariant($" · expected slider value {ev:R}") : "";
            string preview = $"{target.Identity.Application} · PID {target.Identity.Pid} · HWND 0x{target.Identity.Handle:X}\n" +
                $"Pointer {op} ({space}) at ({atX},{atY}) -> screen ({screenAtX},{screenAtY}){destText}{deltaText}{valueText}\n" +
                $"Observation {obsId:D} · Generation {obsGen}";
            return accepted = new ActionDetails(owner.operations.Scope, target.Identity.Application, arguments, preview);
        }

        public async Task<ToolResult> ExecuteAsync(ActionDetails details, ActionExecutionContext context)
        {
            if (accepted != details || prepared == null || details.ResourceScope != owner.operations.Scope ||
                owner.operations.IsRevoked || prepared.Target.IsDisposed)
                return new(ExecutionStatus.Rejected, "Window access was revoked or the reviewed pointer action changed.", Failure: FailureKind.ScopeOrPermission);
            if (!IsPointerOpAllowed(prepared.Op, owner.capabilities))
                return new(ExecutionStatus.Rejected, $"Pointer '{prepared.Op}' is disabled by Computer Use capabilities.", Failure: FailureKind.ScopeOrPermission);
            var plan = prepared;
            accepted = null;
            prepared = null;
            int attempted = 0;
            int submitted = 0;
            bool measureEffect = plan.Op is "scroll" or "drag";

            try
            {
                var (postData, effect) = await owner.worker.RunAsync(ct =>
                {
                    using var dpiScope = new ThreadDpiScope();
                    if (owner.operations.IsRevoked || plan.Target.IsDisposed)
                        throw new RejectedRequest("Window access was revoked.", FailureKind.ScopeOrPermission);
                    if (!owner.TryResolveObservation(plan.ObsId.ToString("D"), plan.Target, out _, out var curGeom, out long curGen, out _) ||
                        curGeom != plan.Geometry || curGen != plan.Generation ||
                        plan.Target.Require() != plan.Geometry || plan.Target.Generation != plan.Generation)
                        throw new RejectedRequest("Observation expired or target changed before pointer action. Observe again.",
                            owner.IsApprovedMonitorObservation(plan.ObsId) ? FailureKind.DesktopFocusChanged : FailureKind.Validation);

                    if (plan.Geometry.ActivePopupHandle != 0)
                        throw new RejectedRequest("Use the reviewed semantic file-dialog controls.", FailureKind.ScopeOrPermission);
                    ScreenRecord? frame;
                    lock (owner.gate) owner.screenObservations.TryGetValue(plan.ObsId, out frame);
                    frame ??= owner.FindMonitorScreenRecord(plan.ObsId, plan.Target);
                    void RequireAccess()
                    {
                        if (owner.operations.IsRevoked)
                            throw new RejectedRequest("Window access was revoked.", FailureKind.ScopeOrPermission);
                    }

                    string? pickerCard = null;
                    void ConfirmObservedSurface()
                    {
                        ct.ThrowIfCancellationRequested();
                        RequireAccess();
                        if (plan.Risk == Risk.Sensitive &&
                            (!plan.Target.IsOrdinarySurface(plan.Geometry) ||
                             ((plan.Monitor || plan.Op is "click" or "doubleClick") && InteractiveActionSafety.IsImpactfulControl(
                                 DesktopCoordinateInput.HitTestEligible(plan.Target, plan.Geometry,
                                     plan.ScreenAtX, plan.ScreenAtY, owner.Sensitive, requireForeground: !plan.Monitor).Current.Name))))
                            throw new RejectedRequest("The pointer target now requires explicit review.", FailureKind.ScopeOrPermission);
                        if (owner.operations.RequestedChromeProfile != null && plan.Op is ("click" or "doubleClick") &&
                            plan.Target.IsChromeProfilePicker)
                            pickerCard = DesktopCoordinateInput.HitTestEligible(plan.Target, plan.Geometry,
                                plan.ScreenAtX, plan.ScreenAtY, owner.Sensitive, requireForeground: !plan.Monitor).Current.Name;
                        if (frame != null) owner.VerifyScreenPixels(frame, ct);
                        else
                        {
                            plan.Target.Inspect(owner.Sensitive, ct);
                            if (plan.Target.Generation != plan.Generation)
                                throw new RejectedRequest("The observed controls changed before pointer input.");
                        }
                    }
                    DesktopPointerReadback.Measurement? before = null;
                    var endX = plan.ScreenToX ?? plan.ScreenAtX;
                    var endY = plan.ScreenToY ?? plan.ScreenAtY;
                    DesktopPointerReadback.Measurement? ReadValue(int x, int y)
                    {
                        RequireAccess();
                        return DesktopPointerReadback.Read(plan.Target, plan.Geometry, x, y, plan.Op, plan.Horizontal,
                            owner.Sensitive, ct, requireForeground: !plan.Monitor);
                    }

                    void BindEffect()
                    {
                        before = ReadValue(plan.ScreenAtX, plan.ScreenAtY);
                        if (plan.Op == "drag" && before != null && !before.SameControl(ReadValue(endX, endY)))
                            before = null;
                        if (plan.ExpectedValue is { } expected &&
                            (before == null || expected < before.Minimum || expected > before.Maximum))
                            throw new RejectedRequest("The expected value requires one writable slider at both drag points and a value within its range.");
                    }

                    if (!plan.Monitor && plan.Op is ("rightClick" or "hover" or "move"))
                    {
                        SendExtendedPointerAction(
                            plan.Target,
                            plan.Geometry,
                            owner.windows,
                            plan.Op,
                            plan.ScreenAtX,
                            plan.ScreenAtY,
                            owner.Sensitive,
                            ConfirmObservedSurface,
                            RequireAccess,
                            () =>
                            {
                                if (Interlocked.Exchange(ref attempted, 1) == 0)
                                    plan.Target.InvalidateObservations();
                            },
                            ct);
                    }
                    else
                    {
                        DesktopCoordinateInput.SendPointerAction(
                            plan.Target,
                            plan.Geometry,
                            owner.windows,
                            plan.Op,
                            plan.ScreenAtX,
                            plan.ScreenAtY,
                            plan.ScreenToX,
                            plan.ScreenToY,
                            plan.Delta,
                            plan.Horizontal,
                            owner.Sensitive,
                            ConfirmObservedSurface,
                            RequireAccess,
                            BindEffect,
                            () =>
                            {
                                if (Interlocked.Exchange(ref attempted, 1) == 0)
                                    plan.Target.InvalidateObservations();
                            },
                            ct, monitor: plan.Monitor, routine: plan.Monitor && plan.Risk == Risk.Sensitive);
                    }
                    Volatile.Write(ref submitted, 1);

                    PointerEffect? measured = null;
                    if (measureEffect)
                    {
                        int? direction = plan.Delta is { } delta ? Math.Sign(delta) * (plan.Horizontal ? 1 : -1) : null;
                        measured = DesktopPointerReadback.Verify(before, () => ReadValue(endX, endY), direction, plan.ExpectedValue, ct);
                        if (measured.Outcome != PointerEffectOutcome.Changed) return ((string?)null, measured);
                    }
                    else if (ct.WaitHandle.WaitOne(plan.Monitor ? 260 : 120)) ct.ThrowIfCancellationRequested();
                    RequireAccess();
                    var observed = plan.Op is "click" or "doubleClick"
                        ? owner.ObserveActionTarget(plan.Target, ct, mayOpenWindow: true) : plan.Target;
                    var postSample = observed.Inspect(owner.Sensitive, ct);
                    if (pickerCard != null) owner.operations.ConfirmChromeProfile(observed, pickerCard);
                    return (owner.BuildPostActionPayload(observed, postSample), measured);
                }, context.Cancellation).ConfigureAwait(false);

                if (effect is { Outcome: not PointerEffectOutcome.Changed })
                    return new ToolResult(ExecutionStatus.Unverified, EffectSummary(effect.Outcome), Failure: FailureKind.Verification)
                    {
                        PointerEffect = effect
                    };
                return new ToolResult(ExecutionStatus.Verified,
                    measureEffect ? $"Verified the intended control changed after pointer {plan.Op}." : $"Pointer {plan.Op} executed and post-action window state observed.",
                    new UiEvidence(details.Target, measureEffect ? "Independent scoped UIA value comparison" : "Grounded coordinate pointer input and UIA readback",
                        plan.Target.Identity.Pid, Schema.Name, plan.Op), ModelData: postData)
                {
                    PointerEffect = effect,
                    RefreshMonitor = plan.Monitor && plan.Op is ("click" or "doubleClick") &&
                        plan.Target.Identity.ProcessName.Equals("chrome", StringComparison.OrdinalIgnoreCase)
                };
            }
            catch (RejectedRequest changed) when (changed.Failure == FailureKind.DesktopFocusChanged)
            {
                return new(ExecutionStatus.Unverified, changed.Message, Failure: changed.Failure);
            }
            catch (DesktopForegroundRequired blocked) when (Volatile.Read(ref attempted) == 0)
            {
                return await owner.operations.ResolveForegroundHandoffAsync(blocked, context).ConfigureAwait(false);
            }
            catch (Exception e) when (e is RejectedRequest or TimeoutException or OperationCanceledException or InvalidOperationException or
                System.Runtime.InteropServices.COMException or System.Windows.Automation.ElementNotAvailableException or DesktopForegroundRequired)
            {
                if (Volatile.Read(ref attempted) != 0)
                    return new ToolResult(ExecutionStatus.Unverified, "Pointer input may have reached the target. Observe again before continuing.", Failure: FailureKind.Verification)
                    {
                        PointerEffect = measureEffect ? new(Volatile.Read(ref submitted) != 0 ? PointerDelivery.Submitted : PointerDelivery.PartialOrUnknown,
                            PointerEffectOutcome.Unknown) : null
                    };
                if (e is OperationCanceledException)
                    return new(ExecutionStatus.Cancelled, "Pointer action cancelled before input.", Failure: FailureKind.Cancelled);
                if (owner.operations.IsRevoked)
                    return new(ExecutionStatus.Rejected, "Window access was revoked.", Failure: FailureKind.ScopeOrPermission);
                return e switch
                {
                    RejectedRequest rejected => new(ExecutionStatus.Rejected, rejected.Message, Failure: rejected.Failure),
                    _ => new(ExecutionStatus.ExecutionFailed, "Windows could not perform the pointer action.", Failure: FailureKind.Execution)
                };
            }
        }

        private static string EffectSummary(PointerEffectOutcome outcome) => outcome switch
        {
            PointerEffectOutcome.Boundary => "The intended scroll control was already at the requested boundary. No change was verified.",
            PointerEffectOutcome.Unchanged => "The observed control did not change after pointer input.",
            PointerEffectOutcome.UnexpectedChange => "The observed control changed without meeting the requested effect.",
            _ => "Windows accepted the pointer input. The intended effect could not be verified. Observe again before continuing."
        };
    }

    private sealed class KeyboardActTool(DesktopCoordinateTools owner) : ITool
    {
        public ToolSchema Schema => KeyboardActSchema;
        public Risk Risk => prepared?.Risk ?? Risk.HighImpact;

        private static DesktopTarget.Sample ReadAfterKeyboard(PreparedKeyboard plan, DesktopCoordinateTools owner, CancellationToken token)
        {
            bool openingSaveAs = plan.Op == "shortcut" && plan.KeyVk == 'S' &&
                plan.ModifierVks.Contains((ushort)0x11) && plan.ModifierVks.Contains((ushort)0x10);
            if (!openingSaveAs) return plan.Target.Inspect(owner.Sensitive, token);
            // A Windows common dialog can appear between UIA reads. Repeat only observation.
            var timer = System.Diagnostics.Stopwatch.StartNew();
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (owner.operations.IsRevoked) throw new RejectedRequest("Window access was revoked.", FailureKind.ScopeOrPermission);
                try
                {
                    var sample = plan.Target.Inspect(owner.Sensitive, token);
                    if (sample.Geometry.ActivePopupHandle != 0) return sample;
                }
                catch (Exception e) when (timer.ElapsedMilliseconds < 1300 &&
                    e is RejectedRequest or System.Windows.Automation.ElementNotAvailableException) { }
                if (timer.ElapsedMilliseconds >= 1300)
                    throw new RejectedRequest("Windows did not expose a stable owned Save As dialog.");
                if (token.WaitHandle.WaitOne(70)) token.ThrowIfCancellationRequested();
            }
        }

        private sealed record PreparedKeyboard(
            DesktopTarget Target,
            DesktopTarget.Geometry Geometry,
            Guid ObsId,
            long Generation,
            string Op,
            DesktopTarget.Node? ElementNode,
            bool ElementIsFileDialog,
            bool BrowserUrl,
            string? Text,
            ushort KeyVk,
            bool KeyExtended,
            ushort[] ModifierVks,
            string DisplaySummary,
            Risk Risk);

        private PreparedKeyboard? prepared;
        private ActionDetails? accepted;

        public ActionDetails Validate(string arguments)
        {
            accepted = null;
            prepared = null;
            if (owner.operations.IsRevoked)
                throw new RejectedRequest("Window access was revoked. Refresh and re-enroll a window.", FailureKind.ScopeOrPermission);
            if (!owner.capabilities.CanType)
                throw new RejectedRequest("Keyboard actions are disabled by Computer Use capabilities.", FailureKind.ScopeOrPermission);
            if (Encoding.UTF8.GetByteCount(arguments) > 4096)
                throw new RejectedRequest("Keyboard arguments exceed their limit.");

            using var doc = JsonDocument.Parse(arguments, FileCreationSchema.JsonOptions);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new RejectedRequest("Invalid keyboard arguments.");

            var keys = root.EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
            if (!keys.Contains("target") || !keys.Contains("obs") || !keys.Contains("op") ||
                keys.Any(k => k is not ("target" or "obs" or "op" or "element" or "text" or "key" or "modifiers")))
                throw new RejectedRequest("Unexpected or missing keyboard arguments.");

            string targetId = ReadRequiredString(root, "target");
            string obsRaw = ReadRequiredString(root, "obs");
            string op = ReadRequiredString(root, "op");
            if (op is not ("type" or "key" or "shortcut"))
                throw new RejectedRequest("Unsupported keyboard operation.");

            string? elementToken = root.TryGetProperty("element", out var elProp)
                ? (elProp.ValueKind == JsonValueKind.String ? elProp.GetString() : throw new RejectedRequest("Invalid 'element' token."))
                : null;

            var target = owner.ResolveTarget(targetId);
            if(target.Identity.Application=="Explorer")
                throw new RejectedRequest("Explorer input requires a workspace-bound shell view. Use the authorized filesystem tools.",FailureKind.ScopeOrPermission);
            if (DesktopCoordinateInput.IsBlockedSinkTarget(target))
                throw new RejectedRequest("Keyboard input is blocked for terminals, shell surfaces, protected apps, and unsupported browser surfaces.");

            if (!owner.TryResolveObservation(obsRaw, target, out var obsId, out var obsGeom, out long obsGen, out _))
                throw new RejectedRequest("Observation expired, unknown, or belongs to another window. Observe again.");

            var (currentGeom, currentGen) = owner.worker.RunAsync(_ =>
            {
                using var dpiScope = new ThreadDpiScope();
                return (target.Require(), target.Generation);
            }, default).GetAwaiter().GetResult();

            if (currentGeom != obsGeom || currentGen != obsGen)
                throw new RejectedRequest("Target window geometry or state changed after observation. Observe again.");

            DesktopTarget.Node? elementNode = null;
            bool elementIsFileDialog = false;
            if (elementToken != null)
            {
                if (!owner.operations.TryGetElement(elementToken, out var elTarget, out var elGeom, out var node, out var elObsId, out long elGen) ||
                    elTarget != target || elGeom != obsGeom || elObsId != obsId || elGen != obsGen || !node.Enabled)
                    throw new RejectedRequest("The reviewed element reference is stale, disabled, or belongs to another observation.");
                if (DesktopCoordinateInput.IsBlockedSinkNode(node, owner.Sensitive, DesktopCoordinateInput.UsesChromiumControls(target)))
                    throw new RejectedRequest("Keyboard input is blocked for credential, password, terminal, or browser controls.");
                elementNode = node;
                elementIsFileDialog = target.IsFileDialog(obsGeom, node);
            }

            string? text = null;
            ushort keyVk = 0;
            bool keyExtended = false;
            ushort[] modifierVks = [];
            string summary;
            Risk risk = Risk.HighImpact;

            if (op == "type")
            {
                if (keys.Contains("key") || keys.Contains("modifiers"))
                    throw new RejectedRequest("'key' and 'modifiers' are not allowed for op='type'.");
                if (!root.TryGetProperty("text", out var textProp) || textProp.ValueKind != JsonValueKind.String)
                    throw new RejectedRequest("'type' requires a string 'text' argument.");
                text = textProp.GetString()!;
                if (owner.Sensitive(text))
                    throw new RejectedRequest("Sensitive content is not permitted in keyboard input.");

                if (elementIsFileDialog)
                {
                    if (owner.workspace == null || !owner.workspace.Writable)
                        throw new RejectedRequest("A writable authorized workspace is required to enter a file dialog path.");
                    text = ResolveWorkspaceDialogPath(owner.workspace, text);
                    if (!DesktopTarget.OrdinaryText(text) || owner.Sensitive(text))
                        throw new RejectedRequest("Resolved file dialog path exceeds bounds or contains invalid characters.");
                }
                else
                {
                    bool allowMultiline = elementNode != null && owner.worker.RunAsync(ct =>
                        target.IsMultilineEdit(obsGeom, elementNode, owner.Sensitive, ct), default).GetAwaiter().GetResult();
                    bool valid = allowMultiline ? DesktopTarget.MultilineOrdinaryText(text) : DesktopTarget.OrdinaryText(text);
                    if (!valid)
                        throw new RejectedRequest("Keyboard text must be bounded ordinary nonsecret text.");
                    if (elementNode != null && elementNode.Pattern != "text" && elementNode.Role is not ("Edit" or "Document" or "ComboBox"))
                        throw new RejectedRequest("The specified element is not an editable text control.");
                }

                summary = elementIsFileDialog
                    ? $"Type workspace-contained path {JsonSerializer.Serialize(text)}"
                    : $"Type {text.Length} character(s)";
            }
            else if (op == "key")
            {
                if (keys.Contains("text") || keys.Contains("modifiers"))
                    throw new RejectedRequest("'text' and 'modifiers' are not allowed for op='key'.");
                string keyName = ReadRequiredString(root, "key");
                if (!TryResolveExtendedSingleKey(keyName, out keyVk, out keyExtended))
                    throw new RejectedRequest("Unsupported or blocked key name.");
                bool nav = DesktopCoordinateInput.IsSimpleNavigationKey(keyName);
                risk = nav && target.Identity.BuiltIn ? Risk.Sensitive : Risk.HighImpact;
                summary = $"Press key {keyName}";
            }
            else
            {
                if (keys.Contains("text"))
                    throw new RejectedRequest("'text' is not allowed for op='shortcut'.");
                string keyName = ReadRequiredString(root, "key");
                if (!root.TryGetProperty("modifiers", out var modsProp) || modsProp.ValueKind != JsonValueKind.Array)
                    throw new RejectedRequest("'shortcut' requires a non-empty 'modifiers' array.");
                var mods = new List<string>();
                foreach (var m in modsProp.EnumerateArray())
                {
                    if (m.ValueKind != JsonValueKind.String)
                        throw new RejectedRequest("Modifiers must be strings.");
                    mods.Add(m.GetString()!);
                }
                if (!TryResolveVsCodeChatShortcut(target.Identity.Image, target.Identity.WindowClass, mods, keyName, out modifierVks, out keyVk) &&
                    !TryResolveAppLocalShortcut(mods, keyName, out modifierVks, out keyVk, out keyExtended))
                    throw new RejectedRequest("Unsupported or blocked keyboard shortcut.");
                if (DesktopCoordinateInput.IsSupportedBrowser(target) &&
                    (modifierVks.Length != 1 || modifierVks[0] != 0x11 ||
                     (keyVk is not ('L' or 'T') && !(keyVk == 'W' && owner.operations.AllowsRoutineFullAccess))))
                    throw new RejectedRequest("Browser shortcuts support Ctrl+L and Ctrl+T, plus Ctrl+W in Full Access.");
                if (modifierVks.Contains((ushort)0x10) && keyVk == 'S' &&
                    (owner.workspace?.Writable != true || !string.Equals(target.Identity.Application, "Notepad", StringComparison.OrdinalIgnoreCase) || !target.Identity.BuiltIn))
                    throw new RejectedRequest("Save As requires enrolled Notepad and a writable workspace.", FailureKind.ScopeOrPermission);
                summary = $"Press shortcut {string.Join("+", mods)}+{keyName}";
            }

            if (owner.operations.AllowsRoutineFullAccess && !elementIsFileDialog && target.IsOrdinarySurface(obsGeom) &&
                keyVk is not (0x2E or 0x08) && !(modifierVks.Contains((ushort)0x10) && keyVk == 'S') &&
                !InteractiveActionSafety.IsImpactfulControl(elementNode?.Label))
                risk = Risk.Sensitive;

            bool browserUrl = op == "type" && DesktopCoordinateInput.IsSupportedBrowser(target) &&
                Uri.TryCreate(text, UriKind.Absolute, out var url) && url.Scheme is "http" or "https" && url.UserInfo.Length == 0;
            if (browserUrl) summary += " and press Enter if focused in the address bar";
            prepared = new PreparedKeyboard(target, obsGeom, obsId, obsGen, op, elementNode, elementIsFileDialog, browserUrl,
                text, keyVk, keyExtended, modifierVks, summary, risk);
            string preview = $"{target.Identity.Application} · PID {target.Identity.Pid} · HWND 0x{target.Identity.Handle:X}\n" +
                $"{summary}\nObservation {obsId:D} · Generation {obsGen}";
            return accepted = new ActionDetails(owner.operations.Scope, target.Identity.Application, arguments, preview);
        }

        public async Task<ToolResult> ExecuteAsync(ActionDetails details, ActionExecutionContext context)
        {
            if (accepted != details || prepared == null || details.ResourceScope != owner.operations.Scope ||
                owner.operations.IsRevoked || prepared.Target.IsDisposed)
                return new(ExecutionStatus.Rejected, "Window access was revoked or the reviewed keyboard action changed.", Failure: FailureKind.ScopeOrPermission);
            if (!owner.capabilities.CanType)
                return new(ExecutionStatus.Rejected, "Keyboard actions are disabled by Computer Use capabilities.", Failure: FailureKind.ScopeOrPermission);
            var plan = prepared;
            accepted = null;
            prepared = null;
            int attempted = 0;

            try
            {
                string postData = await owner.worker.RunAsync(ct =>
                {
                    using var dpiScope = new ThreadDpiScope();
                    if (owner.operations.IsRevoked || plan.Target.IsDisposed)
                        throw new RejectedRequest("Window access was revoked.", FailureKind.ScopeOrPermission);
                    if (!owner.TryResolveObservation(plan.ObsId.ToString("D"), plan.Target, out _, out var curGeom, out long curGen, out _) ||
                        curGeom != plan.Geometry || curGen != plan.Generation ||
                        plan.Target.Require() != plan.Geometry || plan.Target.Generation != plan.Generation)
                        throw new RejectedRequest("Observation expired or target changed before keyboard action. Observe again.");

                    if (plan.Geometry.ActivePopupHandle != 0)
                        throw new RejectedRequest("Use the reviewed semantic file-dialog controls.", FailureKind.ScopeOrPermission);
                    if (!plan.Target.Focus(owner.windows, ct) || plan.Target.Require() != plan.Geometry)
                        throw new RejectedRequest("Target window must be foreground and unchanged for keyboard input.");

                    bool submitted = plan.KeyVk == 0x0D;
                    string textToSend = plan.Text ?? "";
                    if (plan.Op == "type")
                    {
                        if (plan.ElementNode != null)
                        {
                            DesktopCoordinateInput.FocusControlElement(plan.Target, plan.Geometry, plan.ElementNode, owner.Sensitive, ct);
                            if (ct.WaitHandle.WaitOne(20)) ct.ThrowIfCancellationRequested();
                        }
                        var focus = DesktopCoordinateInput.InspectFocusedSurface(plan.Target, plan.Geometry, owner.Sensitive);
                        if (focus.Role is not ("Edit" or "Document" or "ComboBox") || plan.ElementNode != null && plan.ElementNode.Runtime != focus.Runtime)
                            throw new RejectedRequest("The reviewed editor does not have focus.");
                        bool focusedIsFileDialog = focus.FileDialog;
                        if (focusedIsFileDialog && !plan.ElementIsFileDialog)
                        {
                            if (owner.workspace == null || !owner.workspace.Writable)
                                throw new RejectedRequest("A writable authorized workspace is required to enter a file dialog path.");
                            textToSend = ResolveWorkspaceDialogPath(owner.workspace, textToSend);
                            if (!DesktopTarget.OrdinaryText(textToSend) || owner.Sensitive(textToSend))
                                throw new RejectedRequest("Resolved file dialog path exceeds bounds or contains invalid characters.");
                        }
                        bool navigate = plan.BrowserUrl && DesktopCoordinateInput.IsAddressBarFocused(focus.Runtime);
                        DesktopCoordinateInput.SendKeyboardText(textToSend, () => RecheckFocus(focus),
                            () => Interlocked.Exchange(ref attempted, 1), ct);
                        if (navigate)
                        {
                            DesktopCoordinateInput.SendKeyPress(0x0D, false, () =>
                            {
                                RecheckFocus(focus);
                                if (!DesktopCoordinateInput.IsAddressBarFocused(focus.Runtime))
                                    throw new RejectedRequest("Browser address bar focus changed.");
                            }, () => Interlocked.Exchange(ref attempted, 1), ct);
                            submitted = true;
                        }
                    }
                    else
                    {
                        var focus = DesktopCoordinateInput.InspectFocusedSurface(plan.Target, plan.Geometry, owner.Sensitive);
                        if (plan.Op == "key")
                            DesktopCoordinateInput.SendKeyPress(plan.KeyVk, plan.KeyExtended, () => RecheckFocus(focus),
                                () => Interlocked.Exchange(ref attempted, 1), ct);
                        else
                            DesktopCoordinateInput.SendShortcutPress(plan.ModifierVks, plan.KeyVk, plan.KeyExtended, () => RecheckFocus(focus),
                                () => Interlocked.Exchange(ref attempted, 1), ct);
                    }

                    void RecheckFocus((string Role, string Runtime, bool FileDialog, bool Impactful) focus)
                    {
                        if (owner.operations.IsRevoked)
                            throw new RejectedRequest("Window access was revoked.", FailureKind.ScopeOrPermission);
                        if (plan.Risk == Risk.Sensitive && owner.operations.AllowsRoutineFullAccess &&
                            (focus.FileDialog || focus.Impactful || !plan.Target.IsOrdinarySurface(plan.Geometry)))
                            throw new RejectedRequest("The focused control requires explicit review.", FailureKind.ScopeOrPermission);
                        if (DesktopCoordinateInput.InspectFocusedSurface(plan.Target, plan.Geometry, owner.Sensitive) != focus)
                            throw new RejectedRequest("The focused control changed. Observe again.");
                    }

                    int settle = submitted && DesktopCoordinateInput.IsSupportedBrowser(plan.Target)
                        ? 850 : owner.monitorNavigation != null ? 300 : 120;
                    if (ct.WaitHandle.WaitOne(settle)) ct.ThrowIfCancellationRequested();
                    var observed = owner.ObserveActionTarget(plan.Target, ct, mayOpenWindow: submitted);
                    var postSample = observed == plan.Target
                        ? ReadAfterKeyboard(plan, owner, ct) : observed.Inspect(owner.Sensitive, ct);
                    string? postFocusedRole = null;
                    try
                    {
                        postFocusedRole = DesktopCoordinateInput.InspectFocusedSurface(
                            observed, postSample.Geometry, owner.Sensitive).Role;
                    }
                    catch (Exception e) when (e is RejectedRequest or DesktopForegroundRequired or System.Windows.Automation.ElementNotAvailableException) { }
                    return owner.BuildPostActionPayload(observed, postSample, postFocusedRole);
                }, context.Cancellation).ConfigureAwait(false);

                return new(ExecutionStatus.Verified, $"Keyboard {plan.Op} executed and post-action window state observed.",
                    new UiEvidence(details.Target, "Grounded keyboard input and UIA readback", plan.Target.Identity.Pid, Schema.Name, plan.DisplaySummary),
                    ModelData: postData);
            }
            catch (RejectedRequest changed) when (changed.Failure == FailureKind.DesktopFocusChanged)
            {
                return new(ExecutionStatus.Unverified, changed.Message, Failure: changed.Failure);
            }
            catch (DesktopForegroundRequired blocked) when (Volatile.Read(ref attempted) == 0)
            {
                return await owner.operations.ResolveForegroundHandoffAsync(blocked, context).ConfigureAwait(false);
            }
            catch (Exception e) when (e is RejectedRequest or TimeoutException or OperationCanceledException or InvalidOperationException or
                System.Runtime.InteropServices.COMException or System.Windows.Automation.ElementNotAvailableException or DesktopForegroundRequired)
            {
                if (Volatile.Read(ref attempted) != 0)
                    return new(ExecutionStatus.Unverified, "Keyboard input may have reached the target. " +
                        (e is RejectedRequest ? e.Message : $"Readback failed ({e.GetType().Name}).") +
                        " Observe again before continuing.", Failure: FailureKind.Verification);
                if (e is OperationCanceledException)
                    return new(ExecutionStatus.Cancelled, "Keyboard action cancelled before input.", Failure: FailureKind.Cancelled);
                if (owner.operations.IsRevoked)
                    return new(ExecutionStatus.Rejected, "Window access was revoked.", Failure: FailureKind.ScopeOrPermission);
                return e switch
                {
                    RejectedRequest rejected => new(ExecutionStatus.Rejected, rejected.Message, Failure: rejected.Failure),
                    _ => new(ExecutionStatus.ExecutionFailed, "Windows could not perform the keyboard action.", Failure: FailureKind.Execution)
                };
            }
        }
    }

    internal static bool TryResolveExtendedSingleKey(string key, out ushort vk, out bool extended)
    {
        if (DesktopCoordinateInput.TryResolveSingleKey(key, out vk, out extended))
            return true;
        if (string.Equals(key, "F5", StringComparison.OrdinalIgnoreCase))
        {
            vk = 0x74;
            extended = false;
            return true;
        }
        vk = 0;
        extended = false;
        return false;
    }

    internal static bool TryResolveAppLocalShortcut(IReadOnlyList<string> modifiers, string key,
        out ushort[] modifierVks, out ushort keyVk, out bool keyExtended)
    {
        modifierVks = [];
        keyVk = 0;
        keyExtended = false;
        if (modifiers.Count is < 1 or > 2) return false;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var vks = new List<ushort>(2);
        bool hasCtrl = false, hasShift = false;
        foreach (string raw in modifiers)
        {
            if (string.IsNullOrWhiteSpace(raw)) return false;
            string norm = raw.Trim();
            if (norm.Equals("Win", StringComparison.OrdinalIgnoreCase) ||
                norm.Equals("LWin", StringComparison.OrdinalIgnoreCase) ||
                norm.Equals("RWin", StringComparison.OrdinalIgnoreCase) ||
                norm.Equals("Windows", StringComparison.OrdinalIgnoreCase) ||
                norm.Equals("Meta", StringComparison.OrdinalIgnoreCase) ||
                norm.Equals("Super", StringComparison.OrdinalIgnoreCase) ||
                norm.Equals("Alt", StringComparison.OrdinalIgnoreCase) ||
                norm.Equals("Menu", StringComparison.OrdinalIgnoreCase))
                return false;

            if (norm.Equals("Ctrl", StringComparison.OrdinalIgnoreCase) ||
                norm.Equals("Control", StringComparison.OrdinalIgnoreCase))
            {
                if (!seen.Add("Ctrl")) return false;
                hasCtrl = true;
                vks.Add(0x11);
            }
            else if (norm.Equals("Shift", StringComparison.OrdinalIgnoreCase))
            {
                if (!seen.Add("Shift")) return false;
                hasShift = true;
                vks.Add(0x10);
            }
            else
            {
                return false;
            }
        }

        if (key.Equals("Insert", StringComparison.OrdinalIgnoreCase) ||
            key.Equals("Ins", StringComparison.OrdinalIgnoreCase))
            return false;

        if (TryResolveExtendedSingleKey(key, out keyVk, out keyExtended))
        {
            // Resolved from named keys.
        }
        else if (key.Length == 1 && key[0] is >= 'A' and <= 'Z')
        {
            keyVk = key[0];
        }
        else if (key.Length == 1 && key[0] is >= 'a' and <= 'z')
        {
            keyVk = (ushort)(key[0] - 'a' + 'A');
        }
        else if (key.Length == 1 && key[0] is >= '0' and <= '9')
        {
            keyVk = key[0];
        }
        else
        {
            return false;
        }

        bool ctrlShortcut = hasCtrl && !hasShift &&
            keyVk is 'C' or 'V' or 'X' or 'A' or 'Z' or 'Y' or 'S' or 'F' or 'L' or 'T' or 'W';
        bool ctrlShiftShortcut = hasCtrl && hasShift &&
            (keyVk is 'S' or 'Z' or 'T' || string.Equals(key, "Tab", StringComparison.OrdinalIgnoreCase));
        bool shiftNav = !hasCtrl && hasShift &&
            key is "Left" or "Right" or "Up" or "Down" or "Home" or "End" or "Tab" or "PageUp" or "PageDown";

        if (!ctrlShortcut && !ctrlShiftShortcut && !shiftNav)
            return false;

        modifierVks = vks.ToArray();
        return true;
    }

    internal static bool TryResolveVsCodeChatShortcut(string executable, string windowClass, IReadOnlyList<string> modifiers,
        string key, out ushort[] virtualModifiers, out ushort virtualKey)
    {
        virtualModifiers = [];
        virtualKey = 0;
        if (!string.Equals(Path.GetFileName(executable), "Code.exe", StringComparison.OrdinalIgnoreCase) ||
            !windowClass.StartsWith("Chrome_WidgetWin_", StringComparison.Ordinal) || modifiers.Count != 2 ||
            !modifiers.Contains("Alt", StringComparer.OrdinalIgnoreCase) ||
            !modifiers.Any(modifier => modifier.Equals("Ctrl", StringComparison.OrdinalIgnoreCase) ||
                modifier.Equals("Control", StringComparison.OrdinalIgnoreCase)) ||
            !key.Equals("I", StringComparison.OrdinalIgnoreCase))
            return false;
        virtualModifiers = [0x11, 0x12];
        virtualKey = 'I';
        return true;
    }

    private static void SendExtendedPointerAction(
        DesktopTarget target,
        DesktopTarget.Geometry expectedGeometry,
        IReadOnlyList<DesktopTarget> enrolled,
        string op,
        int screenAtX,
        int screenAtY,
        Func<string, bool> sensitive,
        Action validateObservation,
        Action requireAccess,
        Action beforeEffect,
        CancellationToken token)
    {
        const uint MouseEventfMove = 0x0001;
        const uint MouseEventfRightDown = 0x0008;
        const uint MouseEventfRightUp = 0x0010;
        const uint MouseEventfVirtualDesk = 0x4000;
        const uint MouseEventfAbsolute = 0x8000;
        const uint AbsoluteDesktop = MouseEventfAbsolute | MouseEventfVirtualDesk;

        using var dpiScope = new ThreadDpiScope();
        DesktopCoordinateInput.EnsureNoHeldModifiersOrButtons();
        if (target.Require() != expectedGeometry)
            throw new RejectedRequest("Target window changed before pointer input. Observe again.");
        if (!target.Focus(enrolled, token) || target.Require() != expectedGeometry)
            throw new RejectedRequest("Target window must be foreground and unchanged for pointer input.");

        validateObservation();
        var desktop = expectedGeometry.Coordinates?.VirtualDesktop ??
            throw new RejectedRequest("Reviewed virtual desktop geometry is unavailable. Observe again.");

        VerifyUnoccludedTargetPoint(target, expectedGeometry, screenAtX, screenAtY, sensitive, requireAccess, token);
        var (dx, dy) = DesktopCoordinateInput.NormalizeVirtualDesktopPoint(
            screenAtX, screenAtY, desktop.Left, desktop.Top, desktop.Width, desktop.Height);

        var inputGate = new object();
        bool rightDown = false;
        using var onCancel = token.Register(() => ReleaseRightButton());
        try
        {
            lock (inputGate)
            {
                if (op is "hover" or "move") beforeEffect();
                SendMouse(dx, dy, MouseEventfMove | AbsoluteDesktop);
            }
            WaitForPointCursor(screenAtX, screenAtY, token);
            if (op is "hover" or "move") return;

            // rightClick
            VerifyUnoccludedTargetPoint(target, expectedGeometry, screenAtX, screenAtY, sensitive, requireAccess, token);
            DesktopCoordinateInput.EnsureNoHeldModifiersOrButtons();
            lock (inputGate)
            {
                token.ThrowIfCancellationRequested();
                beforeEffect();
                SendMouse(0, 0, MouseEventfRightDown);
                rightDown = true;
            }
            token.ThrowIfCancellationRequested();
            lock (inputGate)
            {
                SendMouse(0, 0, MouseEventfRightUp);
                rightDown = false;
            }
        }
        finally
        {
            if (!ReleaseRightButton())
                throw new RejectedRequest("Windows could not confirm submission of the held right pointer release.");
        }

        bool ReleaseRightButton()
        {
            lock (inputGate)
            {
                if (!rightDown) return true;
                for (int i = 0; i < 3; i++)
                {
                    if (!TrySendMouse(0, 0, MouseEventfRightUp)) continue;
                    rightDown = false;
                    return true;
                }
                return false;
            }
        }
    }

    private static void VerifyUnoccludedTargetPoint(
        DesktopTarget target,
        DesktopTarget.Geometry geometry,
        int screenX,
        int screenY,
        Func<string, bool> sensitive,
        Action requireAccess,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        requireAccess();
        if (!DesktopDisplayGeometry.IsDisplayedPoint(screenX, screenY) ||
            !DesktopCoordinateInput.IsOwnedUnoccludedPoint(target, geometry, screenX, screenY))
            throw new RejectedRequest("Target point is occluded by another window or outside the active window surface.");
        DesktopCoordinateInput.HitTestEligible(target, geometry, screenX, screenY, sensitive);
    }

    private static void WaitForPointCursor(int x, int y, CancellationToken token)
    {
        for (int i = 0; i < 8; i++)
        {
            token.ThrowIfCancellationRequested();
            if (GetCursorPos(out var pt) && pt.X == x && pt.Y == y) return;
            if (token.WaitHandle.WaitOne(5)) token.ThrowIfCancellationRequested();
        }
        if (!GetCursorPos(out var actual) || actual.X != x || actual.Y != y)
            throw new RejectedRequest("Pointer position changed before input. Observe again.");
    }

    private static void SendMouse(int dx, int dy, uint flags)
    {
        if (!TrySendMouse(dx, dy, flags))
            throw new RejectedRequest("Windows rejected the pointer input.");
    }

    private static bool TrySendMouse(int dx, int dy, uint flags)
    {
        var input = new PointerInput
        {
            type = 0,
            u = new PointerInputUnion
            {
                mi = new PointerMouseInput { dx = dx, dy = dy, dwFlags = flags }
            }
        };
        return SendPointerInput(1, [input], Marshal.SizeOf<PointerInput>()) == 1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PointerPoint { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PointerInput
    {
        public uint type;
        public PointerInputUnion u;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct PointerInputUnion
    {
        [FieldOffset(0)] public PointerMouseInput mi;
        [FieldOffset(0)] public PointerKeybdInput ki;
        [FieldOffset(0)] public PointerHardwareInput hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PointerMouseInput
    {
        public int dx, dy;
        public uint mouseData, dwFlags, time;
        public nint dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PointerKeybdInput
    {
        public ushort wVk, wScan;
        public uint dwFlags, time;
        public nint dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PointerHardwareInput
    {
        public uint uMsg;
        public ushort wParamL, wParamH;
    }

    [DllImport("user32.dll", EntryPoint = "SendInput")]
    private static extern uint SendPointerInput(uint nInputs, [In] PointerInput[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out PointerPoint point);

    private static string ReadRequiredString(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var prop) || prop.ValueKind != JsonValueKind.String)
            throw new RejectedRequest($"Missing or invalid '{name}' argument.");
        string? value = prop.GetString();
        if (string.IsNullOrWhiteSpace(value))
            throw new RejectedRequest($"'{name}' cannot be empty.");
        return value;
    }

    private static (int X, int Y) ReadPoint(JsonElement elem)
    {
        if (elem.ValueKind != JsonValueKind.Object)
            throw new RejectedRequest("Point coordinates must be an object with integer x and y.");
        var keys = elem.EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        if (!keys.SetEquals(["x", "y"]) ||
            !elem.TryGetProperty("x", out var xProp) || xProp.ValueKind != JsonValueKind.Number || !xProp.TryGetInt32(out int x) ||
            !elem.TryGetProperty("y", out var yProp) || yProp.ValueKind != JsonValueKind.Number || !yProp.TryGetInt32(out int y))
            throw new RejectedRequest("Point coordinates must contain exact integer x and y.");
        return (x, y);
    }
}
