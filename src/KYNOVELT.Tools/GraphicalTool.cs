using System.Text;
using System.Text.Json;
using KYNOVELT.Core;

namespace KYNOVELT.Tools;

internal enum UiEffect { Observe, SetValue, Invoke, Toggle, Select, Scroll }

internal sealed record UiWindow(long Handle, int ProcessId, DateTime CreatedUtc, string ImagePath, string ImageHash,
    string Title, string ClassName, int Dpi, string Bounds, string Display, bool Foreground);

internal sealed record UiNode(string Id, string Name, string Role, string Runtime, string Parent, string Bounds,
    UiEffect Effect, bool Enabled, bool Offscreen, string Stamp, string DisplayState);

internal sealed record UiObservation(string Reference, UiNode Node);
internal sealed record UiReadback(string Summary, string Method, bool Matched);
internal sealed record UiCaptureGeometry(UiWindow Window, int ClientX, int ClientY, int Width, int Height,
    long MonitorHandle = 0, int MonitorLeft = 0, int MonitorTop = 0, int MonitorRight = 0, int MonitorBottom = 0);
internal sealed record UiPixels(int Width, int Height, int Dpi, byte[] Bgr32, UiCaptureGeometry? Geometry = null);
internal sealed record UiVisualState(Guid SnapshotId, DateTimeOffset CapturedAt, UiCaptureGeometry Geometry,
    IReadOnlyList<UiObservation> Controls, string? MaskedPixelHash = null, FrameTransform? Transform = null);
internal sealed record UiVisualCapture(UiPixels Pixels, UiVisualState State);
internal sealed record UiEvidence(string Target, string Checked, int ProcessId, string Control, string Outcome)
    : VerificationEvidence(Checked, Target);

internal interface IGraphicalTarget
{
    IReadOnlyList<UiNode> Inspect(UiWindow window, CancellationToken token);
    UiReadback Apply(UiWindow window, UiNode expected, string? text, int? position, Action beforeEffect, CancellationToken token);
    UiPixels Capture(UiWindow window, CancellationToken token);
    UiCaptureGeometry CaptureGeometry(UiWindow window) => throw new RejectedRequest("The target does not support visual observations.");
}

// One MTA worker may be in flight per desktop host. A timed-out OS call retains the slot until it actually returns.
internal sealed class GraphicalWorker
{
    private int running;

    internal async Task<T> RunAsync<T>(Func<CancellationToken, T> work, CancellationToken token, TimeSpan? timeout = null)
    {
        token.ThrowIfCancellationRequested();
        if (Interlocked.CompareExchange(ref running, 1, 0) != 0)
            throw new RejectedRequest("The graphical worker is still occupied. Wait for Windows to finish the previous operation.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout ?? TimeSpan.FromSeconds(5));
        var workerToken = deadline.Token;
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new Thread(() =>
        {
            try
            {
                workerToken.ThrowIfCancellationRequested();
                var result = work(workerToken);
                Volatile.Write(ref running, 0);
                completion.TrySetResult(result);
            }
            catch (Exception e)
            {
                Volatile.Write(ref running, 0);
                completion.TrySetException(e);
            }
        }) { IsBackground = true, Name = "KYNOVELT graphical worker" };
        try { worker.SetApartmentState(ApartmentState.MTA); worker.Start(); }
        catch { Volatile.Write(ref running, 0); throw; }
        try { return await completion.Task.WaitAsync(workerToken).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("The Windows graphical operation exceeded its deadline.");
        }
        finally
        {
            // Observe exceptions from an OS call that finishes after the caller stops waiting.
            _ = completion.Task.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }
}

internal sealed class GraphicalSession(UiWindow window, IGraphicalTarget target, GraphicalWorker worker, bool desktopWindow = false)
{
    private readonly object gate = new();
    private readonly CancellationTokenSource revoked = new();
    private IReadOnlyList<UiObservation> observations = [];
    internal UiWindow Window { get; } = window;
    internal bool DesktopWindow => desktopWindow;
    internal string Scope { get; } = $"ui://{Guid.NewGuid():N}";
    internal bool Revoked => revoked.IsCancellationRequested;

    internal void Revoke()
    {
        lock (gate) { revoked.Cancel(); observations = []; }
    }

    internal void InvalidateObservations()
    {
        lock (gate) observations = [];
    }

    internal async Task<IReadOnlyList<UiObservation>> InspectAsync(CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(revoked.Token, token);
        var nodes = await worker.RunAsync(ct => target.Inspect(Window, ct), linked.Token).ConfigureAwait(false);
        var refs = Array.AsReadOnly(nodes.Select(n => new UiObservation(Guid.NewGuid().ToString("N"), n)).ToArray());
        lock (gate)
        {
            linked.Token.ThrowIfCancellationRequested();
            return observations = refs;
        }
    }

    internal UiObservation RequireReference(string reference, UiEffect effect)
    {
        lock (gate)
        {
            if (Revoked) throw new RejectedRequest("Graphical access was revoked.");
            return observations.SingleOrDefault(o => o.Reference == reference && o.Node.Effect == effect && o.Node.Enabled && !o.Node.Offscreen)
                ?? throw new RejectedRequest("The element reference is stale, disabled, ambiguous or lacks the requested pattern. Inspect the window again.");
        }
    }

    internal async Task<UiReadback> ApplyAsync(UiObservation observation, string? text, int? position,
        Action beforeEffect, CancellationToken token)
    {
        lock (gate)
        {
            if (RequireReference(observation.Reference, observation.Node.Effect) != observation)
                throw new RejectedRequest("The reviewed element observation changed.");
            observations = [];
        }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(revoked.Token, token);
        return await worker.RunAsync(ct => target.Apply(Window, observation.Node, text, position, beforeEffect, ct), linked.Token).ConfigureAwait(false);
    }

    internal async Task<UiPixels> CaptureAsync(CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(revoked.Token, token);
        return await worker.RunAsync(ct => target.Capture(Window, ct), linked.Token).ConfigureAwait(false);
    }

    internal async Task<UiVisualCapture> CaptureVisualAsync(CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(revoked.Token, token);
        var visual = await worker.RunAsync(ct =>
        {
            var prior = target.Inspect(Window, ct);
            var pixels = target.Capture(Window, ct);
            var capturedAt = DateTimeOffset.UtcNow;
            var current = target.Inspect(Window, ct);
            if (!prior.SequenceEqual(current) || pixels.Geometry == null || pixels.Geometry != target.CaptureGeometry(Window))
                throw new RejectedRequest("The target changed while capturing the visual observation.");
            var references = Array.AsReadOnly(current.Select(n => new UiObservation(Guid.NewGuid().ToString("N"), n)).ToArray());
            var hash = desktopWindow ? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(pixels.Bgr32)) : null;
            return new UiVisualCapture(pixels, new(Guid.NewGuid(), capturedAt, pixels.Geometry, references, hash));
        }, linked.Token).ConfigureAwait(false);
        lock (gate)
        {
            linked.Token.ThrowIfCancellationRequested();
            observations = visual.State.Controls;
        }
        return visual;
    }

    internal async Task VerifyVisualAsync(UiVisualState state, CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(revoked.Token, token);
        lock (gate)
        {
            linked.Token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(observations, state.Controls)) throw new RejectedRequest("Visual control references were replaced.");
        }
        await worker.RunAsync(ct =>
        {
            if (target.CaptureGeometry(Window) != state.Geometry ||
                !target.Inspect(Window, ct).SequenceEqual(state.Controls.Select(o => o.Node)) ||
                target.CaptureGeometry(Window) != state.Geometry)
                throw new RejectedRequest("The observed window geometry or control state changed. Capture a fresh image.");
            if (desktopWindow)
            {
                var fresh = target.Capture(Window,ct);
                try
                {
                    if (fresh.Geometry != state.Geometry || Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(fresh.Bgr32)) != state.MaskedPixelHash)
                        throw new RejectedRequest("The visible window content changed after image review.");
                }
                finally { Array.Clear(fresh.Bgr32); }
            }
            return true;
        }, linked.Token).ConfigureAwait(false);
        linked.Token.ThrowIfCancellationRequested();
    }
}

internal sealed class GraphicalTool(GraphicalSession session, ToolSchema schema, UiEffect effect, Func<string, bool> knownSecret) : ITool
{
    private sealed record Proposal(UiObservation? Observation, string? Text, int? Position);
    private const string Element = "\"element\":{\"type\":\"string\"}";
    private static readonly (ToolSchema Schema, UiEffect Effect)[] Catalog =
    [
        (Define("ui.tree", "Inspect the authorized practice window and return fresh control references.", "", "", repeat: true), UiEffect.Observe),
        (Define("ui.set_value", "Set the practice text field to the exact plain text, up to 120 characters.", Element + ",\"text\":{\"type\":\"string\"}", "\"element\",\"text\""), UiEffect.SetValue),
        (Define("ui.invoke", "Invoke the practice button to increment its local counter.", Element, "\"element\""), UiEffect.Invoke),
        (Define("ui.toggle", "Flip the state of the practice checkbox.", Element, "\"element\""), UiEffect.Toggle),
        (Define("ui.select", "Select a choice in the practice list.", Element, "\"element\""), UiEffect.Select),
        (Define("ui.scroll", "Set the practice panel vertical scroll percentage from 0 to 100.", Element + ",\"percent\":{\"type\":\"integer\"}", "\"element\",\"percent\""), UiEffect.Scroll)
    ];

    private static ToolSchema Define(string name, string description, string properties, string required, bool repeat = false) =>
        new(name, name.Replace('.', '_'), description, $$"""{"type":"object","properties":{ {{properties}} },"required":[{{required}}],"additionalProperties":false}""",
            FeedbackBytes: 6144, AllowRepeatedExecution: repeat);

    internal static RegisteredTools Register(GraphicalSession session, Func<string, bool>? knownSecret = null) =>
        new(Catalog.Where(entry => !session.DesktopWindow || entry.Effect is UiEffect.Toggle or UiEffect.Select or UiEffect.Scroll)
            .Select(entry => {
                var selected = session.DesktopWindow ? entry.Schema with { Description = $"Apply the observed {entry.Effect} pattern to a reviewed enrolled-window control." } : entry.Schema;
                return (selected, (Func<ITool>)(() => new GraphicalTool(session, selected, entry.Effect, knownSecret ?? (_ => false))));
            }).ToArray());

    public ToolSchema Schema => schema;
    public Risk Risk => session.DesktopWindow ? Risk.HighImpact : effect == UiEffect.Observe ? Risk.Routine : Risk.Sensitive;

    public ActionDetails Validate(string arguments)
    {
        if (session.Revoked || Encoding.UTF8.GetByteCount(arguments) > 2048)
            throw new RejectedRequest("Graphical access is unavailable or the proposal exceeds its size limit.");

        using var document = JsonDocument.Parse(arguments, FileCreationSchema.JsonOptions);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new RejectedRequest("Expected graphical action arguments as an object.");
        string[] keys = effect switch
        {
            UiEffect.Observe => [], UiEffect.SetValue => ["element", "text"], UiEffect.Scroll => ["element", "percent"], _ => ["element"]
        };
        if (!root.EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal).SetEquals(keys))
            throw new RejectedRequest("Unexpected or missing graphical action arguments.");

        UiObservation? observation = null;
        string? text = null;
        int? position = null;
        if (effect != UiEffect.Observe)
        {
            var element = root.GetProperty("element");
            if (element.ValueKind != JsonValueKind.String || !Guid.TryParseExact(element.GetString(), "N", out _))
                throw new RejectedRequest("Use a reference from the latest authorized tree.");
            observation = session.RequireReference(element.GetString()!, effect);
        }
        if (effect == UiEffect.SetValue)
        {
            var value = root.GetProperty("text");
            text = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            if (text is not { Length: >= 1 and <= 120 } || text.Any(c => char.IsControl(c) ||
                char.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.Format or System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator) ||
                knownSecret(text) || EntryContent.LooksSecret(text))
                throw new RejectedRequest("Practice text must be nonsecret, single-line and at most 120 characters.");
        }
        if (effect == UiEffect.Scroll)
        {
            var percent = root.GetProperty("percent");
            if (percent.ValueKind != JsonValueKind.Number || !percent.TryGetInt32(out int number) || number is < 0 or > 100)
                throw new RejectedRequest("Expected an integer scroll percentage from 0 to 100.");
            position = number;
        }
        var window = session.Window;
        string control = observation?.Node.Name ?? "Authorized control tree";
        string expected = effect switch
        {
            UiEffect.SetValue => $"Exact text {JsonSerializer.Serialize(text)}",
            UiEffect.Invoke => "Press count increases by one",
            UiEffect.Toggle => observation!.Node.DisplayState == "On" ? "Checkbox off" : "Checkbox on",
            UiEffect.Select => $"{control} selected",
            UiEffect.Scroll => $"Vertical scroll at approximately {position}%",
            _ => "Bounded accessibility metadata returned without text values or pixels"
        };
        string application = session.DesktopWindow ? window.Title : "KYNOVELT practice window";
        string preview = $"Application  {application}\nControl  {control}\nExpected result  {expected}\n" +
            $"Observed state  {observation?.Node.DisplayState ?? "Window metadata"}\nWindow  {window.Title} · HWND 0x{window.Handle:X}\n" +
            $"Process  PID {window.ProcessId} · started {window.CreatedUtc:O}\nExecutable  {window.ImagePath}\n" +
            $"Class  {window.ClassName}\nScope  {session.Scope}";
        return new ActionDetails(session.Scope, control, JsonSerializer.Serialize(new Proposal(observation, text, position)), preview);
    }

    public async Task<ToolResult> ExecuteAsync(ActionDetails details, ActionExecutionContext context)
    {
        if (details.ResourceScope != session.Scope || session.Revoked)
            return new(ExecutionStatus.Rejected, "Graphical access was revoked or the scope changed.", Failure: FailureKind.ScopeOrPermission);
        int attempted = 0;
        try
        {
            if (effect == UiEffect.Observe)
            {
                var observations = await session.InspectAsync(context.Cancellation).ConfigureAwait(false);
                var references = observations.ToDictionary(o => o.Node.Runtime, o => o.Reference, StringComparer.Ordinal);
                string data = JsonSerializer.Serialize(observations.Select(o => new
                {
                    element = o.Reference, control = o.Node.Name, role = o.Node.Role, id = o.Node.Id,
                    parent = references.GetValueOrDefault(o.Node.Parent), bounds = o.Node.Bounds,
                    pattern = o.Node.Effect.ToString(), enabled = o.Node.Enabled, offscreen = o.Node.Offscreen, state = o.Node.DisplayState
                }));
                return new(ExecutionStatus.Verified, $"Observed {observations.Count} supported controls.",
                    new UiEvidence(details.Target, "Bounded UI Automation tree read", session.Window.ProcessId, details.Target, "Controls observed"), ModelData: data);
            }
            var proposal = JsonSerializer.Deserialize<Proposal>(details.Payload)!;
            if (proposal.Observation?.Node.Effect != effect)
                throw new RejectedRequest("The validated action does not match the requested pattern.");
            var result = await session.ApplyAsync(proposal.Observation, proposal.Text, proposal.Position,
                () => Volatile.Write(ref attempted, 1), context.Cancellation).ConfigureAwait(false);
            return result.Matched
                ? new(ExecutionStatus.Verified, result.Summary, new UiEvidence(details.Target, result.Method,
                    session.Window.ProcessId, details.Target, result.Summary))
                : new(ExecutionStatus.Unverified, result.Summary, Failure: FailureKind.Verification);
        }
        catch (Exception e) when (e is RejectedRequest or TimeoutException or OperationCanceledException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            if (Volatile.Read(ref attempted) != 0)
                return new(ExecutionStatus.Unverified, "The UI action may have run. KYNOVELT could not verify its final effect.", Failure: FailureKind.Verification);
            return e switch
            {
                RejectedRequest => new(ExecutionStatus.Rejected, e.Message, Failure: FailureKind.Validation),
                OperationCanceledException when session.Revoked && !context.Cancellation.IsCancellationRequested =>
                    new(ExecutionStatus.Rejected, "Graphical access was revoked before the interaction.", Failure: FailureKind.ScopeOrPermission),
                OperationCanceledException => new(ExecutionStatus.Cancelled, "Graphical action cancelled before the interaction.", Failure: FailureKind.Cancelled),
                TimeoutException => new(ExecutionStatus.ExecutionFailed, "The graphical worker timed out before the interaction.", Failure: FailureKind.Execution),
                _ => new(ExecutionStatus.ExecutionFailed, "Windows could not access the authorized control.", Failure: FailureKind.Execution)
            };
        }
    }
}
