using System.ComponentModel;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using KYNOVELT.Core;

namespace KYNOVELT.Desktop;

internal sealed partial class WorkspaceViewModel
{
    private readonly List<DesktopTarget> enrolledWindows = [];
    private SessionProfile? windowProfile;
    public IReadOnlyList<DesktopCandidate> WindowChoices { get; private set; } = [];
    public DesktopCandidate? WindowChoice
    {
        get => previewChoice;
        set
        {
            if (previewChoice == value) return;
            previewChoice = value;
            DesktopPreview = null;
            Changed(nameof(DesktopPreview));
            Changed(nameof(MiniPreviewImage));
            Changed(nameof(HasMiniPreview));
            Changed(nameof(CanReviewDesktopImage));
        }
    }
    public BitmapSource? DesktopPreview { get; private set; }
    private DesktopCandidate? previewChoice;
    public string WindowNotice { get; private set; } = "";
    public string EnrolledWindowNames => string.Join(", ", enrolledWindows.Select(w => w.Identity.Application + " · " + w.Identity.Pid));
    public bool HasEnrolledWindows => enrolledWindows.Count != 0;
    public bool CanPickWindow => Editable && !stopped && !paused && ForegroundGraphics && ComputerUseEnabled;

    internal ComputerUseCapabilities CurrentComputerUseCapabilities => new(
        TakeControl: AllowTakeControl,
        AllowClick: AllowPointerClick,
        AllowType: AllowKeyboardType,
        AllowScroll: AllowScroll,
        ViewOnly: ViewOnlyMode);

    internal void UpdateLocalScreenPreview(AgentPng png, string targetSummary, Func<bool>? stillCurrent = null)
    {
        ArgumentNullException.ThrowIfNull(png);
        var bitmap = VisionImageEncoder.DecodePreview(png);
        string pointerText = string.IsNullOrWhiteSpace(targetSummary) ? "Target frame locked" : targetSummary;
        DispatchUi(() =>
        {
            if (closing || stopped || sessionGraphicalRestricted ||
                PresentationState == WindowPresentationState.HiddenInTray || stillCurrent?.Invoke() == false) return;
            DesktopPreview = bitmap;
            ActiveTargetPointerText = pointerText;
            WindowNotice = $"Local frame · {pointerText} · {DateTime.Now:T}";
            Changed(nameof(DesktopPreview));
            Changed(nameof(MiniPreviewImage));
            Changed(nameof(HasMiniPreview));
            Changed(nameof(WindowNotice));
        });
    }

    private void OnComputerUseCapabilitiesChanged()
    {
        DesktopPreview = null;
        ActiveTargetPointerText = "No target lock";
        Changed(nameof(DesktopPreview));
        Changed(nameof(MiniPreviewImage));
        Changed(nameof(HasMiniPreview));
        Changed(nameof(ComputerUseCapabilitySummary));
        Changed(nameof(CapabilityBadgeLabel));
        if (!activeGraphicalWork) return;
        activeDesktopOperations?.Revoke();
        StopBrowserService();
        execution?.Stop();
        CancelCurrent();
        Feedback = "Computer Use permissions changed. Run the task again to use the new permissions.";
    }

    internal async Task RefreshDesktopWindowsAsync()
    {
        if (!CanPickWindow) return;
        WindowChoice = null; WindowChoices = [];
        var apps = applicationCatalog.Entries;
        await GraphicalOperationAsync("Finding eligible windows", async ct =>
        {
            var list = await graphicalWorker.RunAsync(t => DesktopTarget.Discover(apps, t), ct);
            ct.ThrowIfCancellationRequested();
            WindowChoices = list; WindowNotice = list.Count == 0 ? "No eligible desktop window found. Open a local app such as Calculator, Notepad, File Explorer, or Character Map." : "Select the exact window to enroll.";
        });
        Refresh();
    }

    internal void EnrollDesktopWindow()
    {
        if (!CanPickWindow || WindowChoice is not { } candidate || !WindowChoices.Contains(candidate)) return;
        if (profile?.Connection is not IAgentProvider || !profile.Config.Capabilities.NativeFunctions)
        { WindowNotice = "Select a connected model with local actions enabled before enrolling a window."; Refresh(); return; }
        if (windowProfile != null && windowProfile != profile) RevokeDesktopWindows();
        if (enrolledWindows.Any(w => w.Identity.Handle == candidate.Handle) || enrolledWindows.Count >= 4)
        { WindowNotice = "Window already enrolled or the four-window limit was reached."; Refresh(); return; }
        try
        {
            enrolledWindows.Add(DesktopTarget.Enroll(candidate, applicationCatalog.Entries));
            windowProfile = profile;
            WindowNotice = $"Enrolled for {profile.Label}. Review each accessibility disclosure in the workspace.";
        }
        catch (Exception e) when (e is RejectedRequest or Win32Exception or InvalidOperationException or UnauthorizedAccessException)
        { WindowNotice = "Windows could not confirm the selected instance. Refresh windows."; }
        Refresh();
    }

    internal async Task PreviewDesktopWindowAsync()
    {
        if (!CanPickWindow || WindowChoice == null) return;
        var target = enrolledWindows.SingleOrDefault(w => w.Identity == WindowChoice);
        if (target == null) { WindowNotice = "Enroll this window before capturing its client area."; Refresh(); return; }
        DesktopPreview = null;
        await GraphicalOperationAsync("Capturing the enrolled client area", async ct =>
        {
            try
            {
                var pixels = await graphicalWorker.RunAsync(target.CaptureMasked, ct);
                try
                {
                    ct.ThrowIfCancellationRequested();
                    if (!enrolledWindows.Contains(target) || WindowChoice != target.Identity) throw new RejectedRequest("The selected window changed.");
                    var bitmap = BitmapSource.Create(pixels.Width, pixels.Height, pixels.Dpi, pixels.Dpi, PixelFormats.Bgr32, null, pixels.Bgr32, pixels.Width * 4);
                    bitmap.Freeze(); DesktopPreview = bitmap;
                    ActiveTargetPointerText = $"{target.Identity.Application} · {pixels.Width}×{pixels.Height} px · {pixels.Dpi} DPI";
                    WindowNotice = $"Local preview · {target.Identity.Application} · {pixels.Width} × {pixels.Height} px · {pixels.Dpi} DPI · {DateTime.Now:T}";
                }
                finally { Array.Clear(pixels.Bgr32); }
            }
            catch (RejectedRequest e) { WindowNotice = e.Message; }
        });
        Refresh();
    }

    internal void RefreshDesktopWindowStatus() => Refresh();

    internal void RevokeDesktopWindows()
    {
        bool stop = enrolledWindows.Count != 0 && busy && execution != null;
        windowProfile = null;
        DesktopPreview = null;
        ActiveTargetPointerText = "No target lock";
        if (desktopVision != null) ClearVisionImage();
        foreach (var target in enrolledWindows) target.Dispose();
        enrolledWindows.Clear();
        if (stop) { execution!.Stop(); CancelCurrent(); }
        WindowChoices = []; WindowChoice = null; WindowNotice = "";
    }
}
