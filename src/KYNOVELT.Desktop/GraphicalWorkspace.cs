using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using KYNOVELT.Core;
using KYNOVELT.Tools;

namespace KYNOVELT.Desktop;

internal sealed record GraphicalTreeItem(UiObservation Observation, IReadOnlyList<GraphicalTreeItem> Children);

internal sealed partial class WorkspaceViewModel
{
    private readonly GraphicalWorker graphicalWorker = new();
    private GraphicalWindows? graphicalTarget;
    private UiWindow? graphicalCandidate;
    private GraphicalSession? graphicalSession;
    private bool graphicalIntent;
    private IReadOnlyList<UiObservation> graphicalControls = [];
    private UiObservation? graphicalSelectedControl;
    private string graphicalStatus = "Graphical access is off.";
    private string? graphicalCaptureDescription;
    private BitmapSource? graphicalPreview;
    private RunItem? lastGraphicalRun;

    public Command ComputerUse { get; }
    public Command RevokeGraphical { get; }
    public bool InComputerUse => page == "Computer use";
    public bool GraphicalIntent => graphicalIntent;
    public bool CanOpenPractice => Editable && !stopped && !paused && ForegroundGraphics && graphicalTarget == null && !CanRevokeCalculator;
    public bool CanClosePractice => graphicalTarget != null;
    public bool CanAuthorizeGraphical => Editable && !stopped && !paused && ForegroundGraphics && graphicalCandidate != null && graphicalSession == null;
    public bool HasGraphicalGrant => graphicalSession is { Revoked: false };
    public bool CanInspectGraphical => Editable && !stopped && !paused && ForegroundGraphics && HasGraphicalGrant;
    public bool CanBeginGraphicalObjective => ComputerUseEnabled && CanInspectGraphical && !paused && profile?.Connection is IAgentProvider && profile.Config.Capabilities.NativeFunctions;
    public string GraphicalStatus => graphicalStatus;
    public string? GraphicalCaptureDescription => graphicalCaptureDescription;
    public BitmapSource? GraphicalPreview => graphicalPreview;
    public bool HasGraphicalPreview => graphicalPreview != null;
    public IReadOnlyList<UiObservation> GraphicalControls => graphicalControls;
    public IReadOnlyList<GraphicalTreeItem> GraphicalTree => Branch("");
    public RunItem? LastGraphicalRun => lastGraphicalRun;
    public bool HasGraphicalRun => lastGraphicalRun != null;
    public string GraphicalWindowDetails => graphicalCandidate is { } w
        ? $"{w.Title}\nPID {w.ProcessId} · HWND 0x{w.Handle:X}\nStarted {w.CreatedUtc.ToLocalTime():g}\n{w.ImagePath}\n" +
          $"{w.ClassName}\n{w.Bounds} · {w.Dpi} DPI · {w.Display}\n{(w.Foreground ? "Foreground at inspection" : "Not foreground at inspection")}\nSHA-256 {w.ImageHash}"
        : "No practice window selected.";

    public UiObservation? GraphicalSelectedControl
    {
        get => graphicalSelectedControl;
        set
        {
            if (value != null && !graphicalControls.Contains(value)) return;
            if (Set(ref graphicalSelectedControl, value)) Changed(nameof(GraphicalControlDetails));
        }
    }

    public string? GraphicalControlDetails => graphicalSelectedControl?.Node is { } node
        ? $"{node.Role} · {node.Id} · {node.Effect}\nBounds {node.Bounds}\n" +
          $"{(node.Enabled ? "Enabled" : "Disabled")} · {(node.Offscreen ? "Off screen" : "Visible")} · {node.DisplayState}"
        : null;

    private IReadOnlyList<GraphicalTreeItem> Branch(string parent) => graphicalControls.Where(o => o.Node.Parent == parent)
        .Select(o => new GraphicalTreeItem(o, Branch(o.Node.Runtime))).ToArray();

    internal Task OpenGraphicalPracticeAsync()
    {
        ui.VerifyAccess();
        if (!CanOpenPractice) return Task.CompletedTask;
        return operation = GraphicalOperationAsync("Opening practice window", async token =>
        {
            string path = Path.Combine(AppContext.BaseDirectory, "KYNOVELT.Desktop.exe");
            GraphicalWindows? started = null;
            try
            {
                started = await Task.Run(() => GraphicalWindows.Start(path, token), token);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(7));
                UiWindow? found;
                while ((found = started.Discover().SingleOrDefault()) == null)
                    await Task.Delay(70, deadline.Token);
                token.ThrowIfCancellationRequested();
                graphicalTarget = started;
                graphicalCandidate = found;
                graphicalStatus = "Window discovered. Review its identity before granting access.";
                started = null;
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new TimeoutException("The practice window did not become available.");
            }
            finally { started?.Dispose(); }
        });
    }

    internal void AuthorizeGraphicalWindow()
    {
        ui.VerifyAccess();
        if (!CanAuthorizeGraphical || graphicalTarget == null || graphicalCandidate == null) return;
        try
        {
            graphicalCandidate = graphicalTarget.RequireWindow(graphicalCandidate);
            graphicalSession = new GraphicalSession(graphicalCandidate, graphicalTarget, graphicalWorker);
            EnableComputerUsePreference();
            graphicalStatus = "Practice window authorized for this KYNOVELT session.";
        }
        catch (RejectedRequest e) { graphicalStatus = e.Message; }
        Refresh();
    }

    internal Task InspectGraphicalWindowAsync()
    {
        ui.VerifyAccess();
        if (!CanInspectGraphical || graphicalSession is not { } session) return Task.CompletedTask;
        return operation = GraphicalOperationAsync("Inspecting practice controls", async token =>
        {
            var observed = await session.InspectAsync(token);
            token.ThrowIfCancellationRequested();
            graphicalCandidate = graphicalTarget!.RequireWindow(session.Window);
            GraphicalSelectedControl = null;
            graphicalControls = observed;
            graphicalStatus = $"Observed {observed.Count} supported controls in the authorized window.";
        });
    }

    internal Task CaptureGraphicalPreviewAsync()
    {
        ui.VerifyAccess();
        if (!CanInspectGraphical || graphicalSession is not { } session) return Task.CompletedTask;
        return operation = GraphicalOperationAsync("Capturing practice preview", async token =>
        {
            graphicalPreview = null;
            graphicalCaptureDescription = null;
            Refresh();
            var pixels = await session.CaptureAsync(token);
            token.ThrowIfCancellationRequested();
            var bitmap = BitmapSource.Create(pixels.Width, pixels.Height, pixels.Dpi, pixels.Dpi,
                PixelFormats.Bgr32, null, pixels.Bgr32, pixels.Width * 4);
            bitmap.Freeze();
            graphicalPreview = bitmap;
            graphicalCaptureDescription = $"Local client-area preview · {pixels.Width} × {pixels.Height} px · {pixels.Dpi} DPI";
            graphicalStatus = "Captured the authorized practice client area.";
        });
    }

    internal void BeginGraphicalObjective()
    {
        ui.VerifyAccess();
        if (!CanBeginGraphicalObjective) return;
        visionIntent = calculatorIntent = false;
        graphicalIntent = true;
        Navigate("Conversation");
    }

    internal void LeaveGraphicalObjective()
    {
        ui.VerifyAccess();
        if (!Editable) return;
        graphicalIntent = visionIntent = calculatorIntent = false;
        Refresh();
    }

    internal void CloseGraphicalPractice()
    {
        ui.VerifyAccess();
        RevokeGraphicalAccess();
        graphicalTarget?.Dispose();
        graphicalTarget = null;
        graphicalCandidate = null;
        graphicalStatus = "Practice window closed. Graphical access is off.";
        Refresh();
    }

    private void RevokeGraphicalAccess()
    {
        ui.VerifyAccess();
        if (graphicalSession != null && activeGraphicalWork && dedicatedGraphicalWork)
        {
            if (graphicalIntent) execution?.Stop();
            CancelCurrent();
        }
        graphicalSession?.Revoke();
        graphicalSession = null;
        graphicalIntent = false;
        ClearVisionImage();
        visionReply = visionObservationDetails = null;
        graphicalControls = [];
        GraphicalSelectedControl = null;
        graphicalPreview = null;
        graphicalCaptureDescription = null;
        graphicalStatus = "Graphical access is off.";
        Refresh();
    }

    public ComputerUseCapabilities ApplyComputerUseCapabilityToggles(
        bool allowTakeControl,
        bool allowClick,
        bool allowType,
        bool allowScroll,
        bool viewOnly)
    {
        ui.VerifyAccess();
        if (viewOnly)
        {
            allowTakeControl = false;
            allowClick = false;
            allowType = false;
            allowScroll = false;
        }

        bool changed =
            Set(ref this.allowTakeControl, allowTakeControl, nameof(AllowTakeControl)) |
            Set(ref allowPointerClick, allowClick, nameof(AllowPointerClick)) |
            Set(ref allowKeyboardType, allowType, nameof(AllowKeyboardType)) |
            Set(ref this.allowScroll, allowScroll, nameof(AllowScroll)) |
            Set(ref viewOnlyMode, viewOnly, nameof(ViewOnlyMode));

        if (changed)
            OnComputerUseCapabilitiesChanged();
        else
            Changed(nameof(ComputerUseCapabilitySummary));

        Changed(nameof(CapabilityBadgeLabel));
        Changed(nameof(CanBeginGraphicalObjective));
        return CurrentComputerUseCapabilities;
    }

    internal static IReadOnlySet<string> AllowedBrowserActionsFor(ComputerUseCapabilities capabilities)
    {
        ArgumentNullException.ThrowIfNull(capabilities);
        var actions = new HashSet<string>(StringComparer.Ordinal);
        if (capabilities.CanClick) actions.UnionWith(["click", "select"]);
        if (capabilities.CanType) actions.UnionWith(["type", "press_enter"]);
        if (capabilities.CanScroll) actions.Add("scroll");
        return actions;
    }

    private async Task GraphicalOperationAsync(string label, Func<CancellationToken, Task> body)
    {
        activeGraphicalWork = true;
        dedicatedGraphicalWork = true;
        Begin(label);
        try { await body(cancel!.Token); }
        catch (OperationCanceledException) { graphicalStatus = "Graphical operation cancelled."; }
        catch (Exception e) when (e is RejectedRequest or TimeoutException) { graphicalStatus = e.Message; }
        catch (Exception e) when (e is IOException or Win32Exception or InvalidOperationException or UnauthorizedAccessException or COMException)
        { graphicalStatus = "Windows could not complete the requested graphical operation."; }
        finally { activeGraphicalWork = false; dedicatedGraphicalWork = false; End(); }
    }
}
