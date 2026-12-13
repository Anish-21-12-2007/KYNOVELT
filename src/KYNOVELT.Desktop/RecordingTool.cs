using System.Text.Json;
using KYNOVELT.Core;
using KYNOVELT.Tools;

namespace KYNOVELT.Desktop;

internal sealed class RecordingTool(string scope, ScreenRecorder recorder, bool start,
    Func<bool> allowed, Func<string, bool> sensitive) : ITool
{
    internal static readonly ToolSchema Start = new("desktop.start_screen_recording", "desktop_start_screen_recording",
        "Start a local silent MP4 of the active monitor or an even-sized physical screen rectangle. Only on a direct user request. Recording continues across turns until stopped.",
        """{"type":"object","properties":{"x":{"type":"integer"},"y":{"type":"integer"},"width":{"type":"integer"},"height":{"type":"integer"}},"additionalProperties":false}""",
        RequiresExclusiveTurn: true);
    internal static readonly ToolSchema Stop = new("desktop.stop_screen_recording", "desktop_stop_screen_recording",
        "Stop KYNOVELT recording, finalize the MP4 and read back the first video sample.",
        """{"type":"object","properties":{},"additionalProperties":false}""", RequiresExclusiveTurn: true);
    public ToolSchema Schema => start ? Start : Stop;
    public Risk Risk => start ? Risk.HighImpact : Risk.Routine;
    private ActionDetails? reviewed;
    private Guid session;
    private DesktopDisplayGeometry.MonitorGeometry? monitor;
    private DesktopPixelBounds area;
    internal Func<CancellationToken, byte[]>? FixtureFrames { get; init; }

    public ActionDetails Validate(string arguments)
    {
        reviewed = null;
        if (!allowed() || recorder.Active == start)
            throw new RejectedRequest(start ? "Recording unavailable or already running." : "No active recording.");
        if (arguments.Length > 240) throw new RejectedRequest("Unexpected recording arguments.");
        using var doc = JsonDocument.Parse(arguments, FileCreationSchema.JsonOptions);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new RejectedRequest("Expected recording options.");
        int count = root.EnumerateObject().Count();
        if (count != 0 && (!start || count != 4)) throw new RejectedRequest("Use x, y, width and height together.");
        if (!start)
        {
            session = recorder.Session;
            return reviewed = new(scope, "KYNOVELT recording", session.ToString("N"), "Stop and verify the local MP4.");
        }
        using var dpi = new ThreadDpiScope();
        monitor = DesktopDisplayGeometry.ReadActiveMonitor();
        area = monitor.Bounds;
        if (count != 0)
        {
            int Read(string key) => root.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.Number &&
                prop.TryGetInt32(out var n) && n is >= -100000 and <= 100000 ? n : throw new RejectedRequest("Invalid capture region.");
            int x = Read("x"), y = Read("y");
            area = new(x, y, x + Read("width"), y + Read("height"));
        }
        if (!monitor.VirtualDesktop.Contains(area) || area.Width is < 16 or > GraphicalWindows.MaxRawWidth ||
            area.Height is < 16 or > GraphicalWindows.MaxRawHeight || (area.Width | area.Height) % 2 != 0)
            throw new RejectedRequest("Choose an even-sized region inside the desktop, up to 3840 × 2160.");
        string target = $"{area.Width} × {area.Height} at ({area.Left}, {area.Top})";
        return reviewed = new(scope, target, arguments,
            $"Record everything visible in {target} until stopped. Silent MP4 in Videos / KYNOVELT Recordings.");
    }

    public async Task<ToolResult> ExecuteAsync(ActionDetails details, ActionExecutionContext context)
    {
        if (reviewed != details || !allowed() || recorder.Active == start)
            throw new RejectedRequest("Recording authorization or state changed.");
        reviewed = null;
        context.Cancellation.ThrowIfCancellationRequested();
        try
        {
            string path = start
                ? await recorder.StartAsync(area, FixtureFrames ?? Capture, context.Cancellation)
                : await recorder.StopAsync(session).WaitAsync(TimeSpan.FromSeconds(12), context.Cancellation);
            string summary = start ? "Recording started. Use Stop in the HUD to save." : $"Saved {path}";
            return new(ExecutionStatus.Verified, summary, new UiEvidence(details.Target,
                start ? "Media Foundation accepted a video sample" : "Independent MP4 video sample read-back",
                0, Schema.Name, summary), ModelData: JsonSerializer.Serialize(new { recording = start, path }));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new(ExecutionStatus.Unverified, recorder.Failure ?? "Recording could not be verified.",
                Failure: FailureKind.Verification);
        }
    }

    private byte[] Capture(CancellationToken token)
    {
        using var dpi = new ThreadDpiScope();
        if (monitor == null || DesktopDisplayGeometry.ReadMonitor(monitor.Handle) != monitor)
            throw new RejectedRequest("Monitor changed.");
        var geometry = DesktopMonitorCapture.Describe(monitor with { Bounds = area });
        var before = DesktopMonitorCapture.ReadLayers(area, sensitive, token);
        var pixels = GraphicalWindows.CaptureClient(() => geometry, token, composited: true).Bgr32;
        DesktopMonitorCapture.MaskProtected(pixels, area, before);
        DesktopMonitorCapture.MaskProtected(pixels, area, DesktopMonitorCapture.ReadLayers(area, sensitive, token));
        return pixels;
    }
}
