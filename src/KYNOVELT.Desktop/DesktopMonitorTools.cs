using System.Text.Json;
using KYNOVELT.Core;
using KYNOVELT.Tools;

namespace KYNOVELT.Desktop;

internal sealed partial class DesktopCoordinateTools
{
    private const int MonitorObservationLifetimeSeconds = 45;
    private readonly DesktopWindowNavigation? monitorNavigation;
    private MonitorObservation? latestMonitor;
    private readonly bool allowScreenshotSave;

    private sealed record MonitorObservation(Guid Task, VisionObservation Observation, DesktopMonitorCapture.Frame Frame,
        bool Approved = false);

    private static readonly ToolSchema MonitorCaptureSchema = new("desktop.capture_screen", "desktop_capture_screen",
        "Capture a fresh masked screenshot of the active Windows monitor. Use this tool when asked to take a screenshot. Full Access attaches eligible pixels to the next model request. Use obs, imageWidth, and imageHeight for desktop pointer actions in visible app content. Use a fresh frame after changes.",
        """{"type":"object","properties":{"saveToDisk":{"type":"boolean","description":"Save a PNG to Pictures only when the user asks to take or save a screenshot. Defaults to false."}},"additionalProperties":false}""", AllowRepeatedExecution: true, RequiresExclusiveTurn: true);

    private static readonly IReadOnlyDictionary<string, (ToolSchema Schema, string Gesture)> MonitorPointerSchemas =
        new Dictionary<string, (ToolSchema, string)>(StringComparer.Ordinal)
        {
            ["desktop.click"] = (MonitorPointerSchema("click", "Click once"), "click"),
            ["desktop.double_click"] = (MonitorPointerSchema("double_click", "Double-click"), "doubleClick"),
            ["desktop.right_click"] = (MonitorPointerSchema("right_click", "Right-click"), "rightClick"),
            ["desktop.move"] = (MonitorPointerSchema("move", "Move the pointer"), "move"),
            ["desktop.drag"] = (MonitorPointerSchema("drag", "Drag to a second image pixel", drag: true), "drag"),
            ["desktop.scroll"] = (MonitorPointerSchema("scroll", "Scroll vertically", scroll: true), "scroll")
        };

    private static ToolSchema MonitorPointerSchema(string name, string verb, bool scroll = false, bool drag = false) => new(
        $"desktop.{name}", $"desktop_{name}",
        $"{verb} at an image pixel in the latest approved monitor PNG. Coordinates are zero-based from the upper-left of that image. " +
        "Pass the exact imageWidth and imageHeight from desktop_capture_screen. Points must be within visible, eligible content of the same app window." +
        (scroll ? " Positive delta scrolls up. Negative delta scrolls down." : ""),
        scroll
            ? """{"type":"object","properties":{"obs":{"type":"string"},"imageX":{"type":"integer"},"imageY":{"type":"integer"},"imageWidth":{"type":"integer"},"imageHeight":{"type":"integer"},"delta":{"type":"integer","minimum":-1200,"maximum":1200}},"required":["obs","imageX","imageY","imageWidth","imageHeight","delta"],"additionalProperties":false}"""
            : drag
                ? """{"type":"object","properties":{"obs":{"type":"string"},"imageX":{"type":"integer"},"imageY":{"type":"integer"},"imageWidth":{"type":"integer"},"imageHeight":{"type":"integer"},"toX":{"type":"integer"},"toY":{"type":"integer"}},"required":["obs","imageX","imageY","imageWidth","imageHeight","toX","toY"],"additionalProperties":false}"""
                : """{"type":"object","properties":{"obs":{"type":"string"},"imageX":{"type":"integer"},"imageY":{"type":"integer"},"imageWidth":{"type":"integer"},"imageHeight":{"type":"integer"}},"required":["obs","imageX","imageY","imageWidth","imageHeight"],"additionalProperties":false}""",
        AllowRepeatedExecution: true, RequiresExclusiveTurn: true);

    private static IEnumerable<ToolSchema> BuildMonitorDeclarations(ComputerUseCapabilities caps, bool enabled)
    {
        if (!enabled) yield break;
        yield return MonitorCaptureSchema;
        foreach (var tool in MonitorPointerSchemas.Values)
            if (IsPointerOpAllowed(tool.Gesture, caps)) yield return tool.Schema;
    }

    private MonitorObservation RequireMonitorObservation(Guid id, bool approved)
    {
        var monitor = Volatile.Read(ref latestMonitor);
        if (operations.IsRevoked)
            throw new RejectedRequest("Desktop access was revoked.", FailureKind.ScopeOrPermission);
        if (monitor == null || monitor.Observation.Id != id || approved && !monitor.Approved ||
            clock.GetUtcNow() >= monitor.Observation.ExpiresAt)
            throw new RejectedRequest("This monitor frame is stale or unapproved. Capture the monitor again.", FailureKind.DesktopFocusChanged);
        return monitor;
    }

    private bool IsApprovedMonitorObservation(Guid id) =>
        Volatile.Read(ref latestMonitor) is { Approved: true } monitor && monitor.Observation.Id == id &&
        clock.GetUtcNow() < monitor.Observation.ExpiresAt;

    private void AuthorizeMonitorObservation(VisionObservation observation, CancellationToken token)
    {
        var current = RequireMonitorObservation(observation.Id, approved: false);
        if (!ReferenceEquals(current.Observation, observation))
            throw new RejectedRequest("The monitor image changed after review.", FailureKind.DesktopFocusChanged);
        var frame = current.Frame;
        token.ThrowIfCancellationRequested();
        EnsureMonitorGeometry(frame.Monitor);
        Volatile.Write(ref latestMonitor, current with { Approved = true });
    }

    private ScreenRecord? FindMonitorScreenRecord(Guid id, DesktopTarget target)
    {
        var current = Volatile.Read(ref latestMonitor);
        if (current is not { Approved: true } || current.Observation.Id != id ||
            clock.GetUtcNow() >= current.Observation.ExpiresAt) return null;
        var window = current.Frame.Windows.FirstOrDefault(window => window.Target == target);
        if (window == null) return null;
        var observation = current.Observation;
        return new(id, id.ToString("N"), target, window.Geometry, window.CaptureGeometry,
            observation.Transform! with { Generation = window.Generation }, window.PixelHash, observation.State.CapturedAt,
            RequiresOrdinarySurface: true, IsMonitor: true);
    }

    private static bool RemainsBound(DesktopMonitorCapture.PrimaryWindow primary)
    {
        try { return primary.Target.Require() == primary.Geometry && primary.Target.Generation == primary.Generation; }
        catch (RejectedRequest) { return false; }
    }

    private static void EnsureMonitorGeometry(DesktopDisplayGeometry.MonitorGeometry monitor)
    {
        using var dpi = new ThreadDpiScope();
        if (DesktopDisplayGeometry.ReadMonitor(monitor.Handle) != monitor)
            throw new RejectedRequest("The monitor geometry changed. Capture again.", FailureKind.DesktopFocusChanged);
    }

    private sealed class MonitorCaptureTool(DesktopCoordinateTools owner) : ITool
    {
        private ActionDetails? accepted;
        public ToolSchema Schema => MonitorCaptureSchema;
        public Risk Risk => Risk.Sensitive;

        public ActionDetails Validate(string arguments)
        {
            accepted = null;
            if (owner.operations.IsRevoked || !owner.operations.AllowsRoutineFullAccess)
                throw new RejectedRequest("Active-monitor capture requires Full Access.", FailureKind.ScopeOrPermission);
            if (arguments.Length > 64) throw new RejectedRequest("Expected only an optional saveToDisk flag.");
            using var json = JsonDocument.Parse(arguments, FileCreationSchema.JsonOptions);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() > 1 ||
                root.EnumerateObject().Any(p => p.Name != "saveToDisk" || p.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)))
                throw new RejectedRequest("Expected only an optional saveToDisk flag.");
            bool save = root.TryGetProperty("saveToDisk", out var flag) && flag.GetBoolean();
            if (save && !owner.allowScreenshotSave)
                throw new RejectedRequest("Saving a screenshot requires a direct user request.", FailureKind.ScopeOrPermission);
            return accepted = new(owner.operations.Scope, "Active Windows monitor", arguments,
                save ? "Capture the monitor and save the reviewed PNG in Pictures." :
                    "Capture the eligible Windows app content on the active monitor for the selected vision provider.");
        }

        public async Task<ToolResult> ExecuteAsync(ActionDetails details, ActionExecutionContext context)
        {
            if (details != accepted || owner.operations.IsRevoked || owner.monitorNavigation == null)
                throw new RejectedRequest("Monitor capture authority changed.", FailureKind.ScopeOrPermission);
            accepted = null;
            Volatile.Write(ref owner.latestMonitor, null);
            Volatile.Write(ref owner.pendingVisionObservation, null);
            try
            {
                var frame = await owner.worker.RunAsync(ct =>
                {
                    try { return DesktopMonitorCapture.Capture(owner.monitorNavigation, owner.Sensitive, ct); }
                    catch (RejectedRequest rejected) when (rejected.Failure == FailureKind.DesktopFocusChanged)
                    {
                        if (ct.WaitHandle.WaitOne(150)) ct.ThrowIfCancellationRequested();
                        return DesktopMonitorCapture.Capture(owner.monitorNavigation, owner.Sensitive, ct);
                    }
                }, context.Cancellation, TimeSpan.FromSeconds(12)).ConfigureAwait(false);
                context.Cancellation.ThrowIfCancellationRequested();
                if (owner.operations.IsRevoked) throw new RejectedRequest("Desktop access was revoked.", FailureKind.ScopeOrPermission);
                if (!frame.NonBlank)
                {
                    System.Diagnostics.Trace.TraceInformation(
                        $"desktop.capture_screen {frame.Png.Width}x{frame.Png.Height} byteLength={frame.Png.ByteCount} nonBlankPixelCheck=false attachedToModelRequest=false");
                    throw new RejectedRequest("No eligible app pixels were visible. Focus an app and capture again.", FailureKind.DesktopFocusChanged);
                }
                var id = Guid.NewGuid();
                var captured = owner.clock.GetUtcNow();
                var monitor = frame.Monitor;
                var bounds = monitor.Bounds;
                var transform = DesktopMonitorCapture.Transform(monitor, frame.Png.Width, frame.Png.Height, frame.Foreground?.Generation ?? 0);
                var geometry = DesktopMonitorCapture.Describe(monitor);
                var observation = new VisionObservation(id, new(id, captured, geometry, [], Transform: transform), frame.Png,
                    captured.AddSeconds(MonitorObservationLifetimeSeconds), transform, IsMonitor: true);
                Volatile.Write(ref owner.latestMonitor, new(context.Identity.TaskId, observation, frame));
                Volatile.Write(ref owner.pendingVisionObservation, observation);
                owner.stageVisionObservation?.Invoke(observation);
                owner.onLocalFrameCaptured?.Invoke(frame.Png, $"Active monitor · {frame.Png.Width}×{frame.Png.Height}");
                using var args = JsonDocument.Parse(details.Payload);
                bool save = args.RootElement.TryGetProperty("saveToDisk", out var flag) && flag.GetBoolean();
                string? savedInPictures = null;
                if (save)
                {
                    try
                    {
                        savedInPictures = DesktopMonitorCapture.SaveScreenshot(frame.Png,
                            System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Pictures"),
                            context.Cancellation);
                    }
                    catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException)
                    {
                        return new(ExecutionStatus.ExecutionFailed, "Monitor captured, but the PNG could not be saved and verified in Pictures.",
                            Failure: FailureKind.Verification);
                    }
                }
                return new(ExecutionStatus.Verified, save ? $"Saved screenshot in Pictures\\{savedInPictures}." : "Captured the masked active monitor.",
                    new UiEvidence(details.Target, "Physical monitor geometry and independently captured masked application surfaces", 0,
                        Schema.Name, "Monitor observed"), ModelData: JsonSerializer.Serialize(new
                        {
                            obs = id,
                            imageWidth = frame.Png.Width,
                            imageHeight = frame.Png.Height,
                            monitor = new { left = bounds.Left, top = bounds.Top, right = bounds.Right, bottom = bounds.Bottom, dpi = monitor.Dpi },
                            target = frame.Foreground?.Target.Id,
                            application = frame.Foreground?.Target.Identity.Application,
                            visibleApps = frame.VisibleApps,
                            savedInPictures,
                            imagePendingReview = true
                        }));
            }
            catch (RejectedRequest rejected)
            {
                return new(ExecutionStatus.Rejected, rejected.Message, Failure: rejected.Failure);
            }
            catch (Exception error) when (error is TimeoutException or InvalidOperationException or System.Runtime.InteropServices.COMException)
            {
                return new(ExecutionStatus.Rejected, "Windows could not capture the monitor. Try a fresh capture.", Failure: FailureKind.DesktopFocusChanged);
            }
        }
    }

    private sealed class MonitorPointerTool(DesktopCoordinateTools owner, ToolSchema schema, string gesture) : ITool
    {
        private readonly PointerActTool pointer = new(owner);
        private ActionDetails? reviewed, inner;
        private Guid observation;
        public ToolSchema Schema => schema;
        public Risk Risk => pointer.Risk;

        public ActionDetails Validate(string arguments)
        {
            reviewed = inner = null;
            if (!IsPointerOpAllowed(gesture, owner.capabilities) || arguments.Length > 512)
                throw new RejectedRequest("This monitor pointer action is unavailable.");
            using var json = JsonDocument.Parse(arguments, FileCreationSchema.JsonOptions);
            var root = json.RootElement;
            int count = gesture switch { "drag" => 7, "scroll" => 6, _ => 5 };
            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != count ||
                !root.TryGetProperty("obs", out var obs) || obs.ValueKind != JsonValueKind.String || !obs.TryGetGuid(out observation))
                throw new RejectedRequest("Use a reviewed monitor frame and exact image coordinates.");
            int x = ReadInt("imageX"), y = ReadInt("imageY"), width = ReadInt("imageWidth"), height = ReadInt("imageHeight");
            var frame = owner.RequireMonitorObservation(observation, approved: true);
            var transform = frame.Observation.Transform!;
            if (width != transform.ImageWidth || height != transform.ImageHeight || !transform.ContainsImagePoint(x, y))
                throw new RejectedRequest("The coordinates or dimensions do not match the approved image.");
            var (screenX, screenY) = transform.ImageToScreen(x, y);
            var window = frame.Frame.WindowAt(screenX, screenY) ??
                throw new RejectedRequest("The point is outside eligible app content in the image.", FailureKind.DesktopFocusChanged);
            if (!RemainsBound(window))
                throw new RejectedRequest("The app at the reviewed point changed. Capture the monitor again.", FailureKind.DesktopFocusChanged);
            var payload = new Dictionary<string, object>
            {
                ["target"] = window.Target.Id, ["obs"] = observation, ["op"] = gesture, ["space"] = "image",
                ["at"] = new { x, y }
            };
            if (gesture == "scroll") payload["delta"] = ReadInt("delta");
            if (gesture == "drag")
            {
                int toX = ReadInt("toX"), toY = ReadInt("toY");
                if (!transform.ContainsImagePoint(toX, toY))
                    throw new RejectedRequest("The drag endpoint is outside the approved image.");
                var (endX, endY) = transform.ImageToScreen(toX, toY);
                if (frame.Frame.WindowAt(endX, endY) != window)
                    throw new RejectedRequest("The drag must stay within one eligible window.");
                payload["to"] = new { x = toX, y = toY };
            }
            inner = pointer.Validate(JsonSerializer.Serialize(payload));
            return reviewed = inner with { Payload = arguments };

            int ReadInt(string key) => root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number &&
                value.TryGetInt32(out int number) ? number : throw new RejectedRequest($"Expected integer '{key}'.");
        }

        public Task<ToolResult> ExecuteAsync(ActionDetails details, ActionExecutionContext context)
        {
            if (details != reviewed || inner is not { } pointerDetails)
                throw new RejectedRequest("This pointer proposal does not match the reviewed monitor frame.");
            reviewed = inner = null;
            try
            {
                var monitor = owner.RequireMonitorObservation(observation, approved: true);
                if (monitor.Task != context.Identity.TaskId)
                    throw new RejectedRequest("The monitor frame belongs to a different task.", FailureKind.ScopeOrPermission);
                EnsureMonitorGeometry(monitor.Frame.Monitor);
                return pointer.ExecuteAsync(pointerDetails, context);
            }
            catch (RejectedRequest rejected)
            {
                return Task.FromResult(new ToolResult(ExecutionStatus.Rejected, rejected.Message, Failure: rejected.Failure));
            }
        }
    }
}
