using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using KYNOVELT.Core;
using KYNOVELT.Tools;

namespace KYNOVELT.Desktop;

internal sealed partial class WorkspaceViewModel
{
    private bool visionIntent;
    private bool allowVisionFollowUp;
    private BitmapSource? visionImagePreview;
    private string visionStatus = "Vision uses a reviewed image from the authorized practice window.";
    private string? visionObservationDetails, visionReply;

    public bool VisionIntent => visionIntent;
    public bool AllowVisionFollowUp
    {
        get => allowVisionFollowUp;
        set { if (Editable && Set(ref allowVisionFollowUp, value)) Changed(nameof(VisionTransferLimit)); }
    }
    public string VisionTransferLimit => allowVisionFollowUp
        ? "Up to two images. KYNOVELT asks before each transfer and captures the second only after verifying the first action."
        : "KYNOVELT captures one image and asks before sharing it.";
    public bool CanBeginVisionObjective => CanBeginGraphicalObjective && profile is { IsChatGpt: false } && profile.Config.Capabilities.Vision;
    public bool IsReviewingVisionImage => CanReview && pending?.Action.Tool == VisionShareTool.Definition.Name;
    public string ReviewApprovalLabel => IsReviewingVisionImage ? "Approve image sharing" : "Approve";
    public BitmapSource? VisionImagePreview => visionImagePreview;
    public string VisionStatus => IsReviewingVisionImage ? "Screenshot awaiting sharing approval." : visionStatus;
    public string? VisionObservationDetails => visionObservationDetails;
    public string? VisionReply => visionReply;
    public bool HasVisionReply => visionReply != null;
    public string VisionAvailability => profile switch
    {
        null => "Select a BYOK profile to use vision.",
        { IsChatGpt: true } => "Image requests are disabled on the ChatGPT plan route.",
        _ when !profile.Config.Capabilities.Vision => "Confirm image-input support for this exact model in Settings.",
        _ when !profile.Config.Capabilities.NativeFunctions => "Enable native functions for grounded visual actions.",
        _ => "Image input configured · live support unverified"
    };
    public string? VisionRouteDetails => profile == null ? null :
        $"{profile.DisplayName} · {profile.Config.Model}\n{profile.Config.Destination.AbsoluteUri}";

    internal void BeginVisionObjective()
    {
        ui.VerifyAccess();
        if (!CanBeginVisionObjective) return;
        visionIntent = graphicalIntent = true;
        Navigate("Conversation");
    }

    private async Task<VisionObservation> CaptureVisionAsync(GraphicalSession session, CancellationToken token)
    {
        visionImagePreview = null;
        visionReply = null;
        visionObservationDetails = null;
        visionStatus = "Capturing the authorized practice window.";
        Refresh();
        var frame = await session.CaptureVisualAsync(token);
        using var processing = CancellationTokenSource.CreateLinkedTokenSource(token);
        processing.CancelAfter(TimeSpan.FromSeconds(3));
        var processingToken = processing.Token;
        (AgentPng Png, BitmapSource Bitmap) encoded;
        var work = Task.Run(() =>
        {
            try { return VisionImageEncoder.Encode(frame, processingToken); }
            finally { Array.Clear(frame.Pixels.Bgr32); }
        });
        try
        {
            encoded = await work.WaitAsync(processingToken);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new RejectedRequest("The bounded screenshot encoder timed out.");
        }
        finally
        {
            if (!work.IsCompleted || work.IsFaulted)
                _ = work.ContinueWith(failed => _ = failed.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
        }
        token.ThrowIfCancellationRequested();
        var observation = new VisionObservation(Guid.NewGuid(), frame.State, encoded.Png, frame.State.CapturedAt.AddSeconds(90));
        visionImagePreview = encoded.Bitmap;
        visionObservationDetails = observation.Describe();
        visionStatus = "Screenshot captured locally. Awaiting the exact transfer review.";
        Refresh();
        return observation;
    }

    private async Task<VisionObservation?> CaptureVisionFollowUpAsync(GraphicalSession session, CancellationToken token)
    {
        var capture = await ui.InvokeAsync(async () =>
        {
            token.ThrowIfCancellationRequested();
            if (paused) return null;
            if (!ForegroundGraphics || !ReferenceEquals(session, graphicalSession))
                throw new RejectedRequest("A fresh foreground scope is required for another observation.");
            try { return await CaptureVisionAsync(session, token); }
            catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or FormatException or IOException or System.Runtime.InteropServices.COMException)
            { throw new RejectedRequest("The second authorized observation could not be captured."); }
        }, System.Windows.Threading.DispatcherPriority.Normal, token);
        return await capture.ConfigureAwait(false);
    }

    private void ClearVisionImage()
    {
        visionImagePreview = null;
        visionIntent = false;
        allowVisionFollowUp = false;
    }
}

internal static class VisionImageEncoder
{
    internal static (AgentPng Png, BitmapSource Bitmap) Encode(UiVisualCapture frame, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var pixels = frame.Pixels;
        var geometry = frame.State.Geometry;
        if (pixels.Width is < 1 or > AgentPng.MaxWidth || pixels.Height is < 1 or > AgentPng.MaxHeight ||
            geometry.Width != pixels.Width || geometry.Height != pixels.Height || pixels.Bgr32.Length != pixels.Width * pixels.Height * 4)
            throw new RejectedRequest("The captured image does not match the authorized client dimensions.");
        var field = frame.State.Controls.SingleOrDefault(o => o.Node.Id == "practice-text")?.Node;
        if (field == null || field.Offscreen) throw new RejectedRequest("The sample text field could not be reliably masked.");
        var bounds = Rect.Parse(field.Bounds);
        double left = bounds.Left - geometry.ClientX, top = bounds.Top - geometry.ClientY;
        double right = bounds.Right - geometry.ClientX, bottom = bounds.Bottom - geometry.ClientY;
        if (!(left >= 0 && top >= 0 && right <= pixels.Width && bottom <= pixels.Height && right - left >= 2 && bottom - top >= 2))
            throw new RejectedRequest("The sample text mask falls outside the captured client area.");
        int x1 = Math.Max(0, (int)Math.Floor(left) - 2), x2 = Math.Min(pixels.Width, (int)Math.Ceiling(right) + 2);
        int y1 = Math.Max(0, (int)Math.Floor(top) - 2), y2 = Math.Min(pixels.Height, (int)Math.Ceiling(bottom) + 2);
        var masked = (byte[])pixels.Bgr32.Clone();
        try
        {
            for (int row = y1; row < y2; row++)
            {
                token.ThrowIfCancellationRequested();
                masked.AsSpan((row * pixels.Width + x1) * 4, (x2 - x1) * 4).Fill(78);
            }
            BitmapSource bitmap = BitmapSource.Create(pixels.Width, pixels.Height, pixels.Dpi, pixels.Dpi, PixelFormats.Bgr32,
                null, masked, pixels.Width * 4);
            double scale = Math.Min(1, Math.Min(1200d / pixels.Width, 800d / pixels.Height));
            if (scale < 1) bitmap = new TransformedBitmap(bitmap, new ScaleTransform(scale, scale));
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var pngBytes = new MemoryStream();
            encoder.Save(pngBytes);
            token.ThrowIfCancellationRequested();
            var png = new AgentPng(pngBytes.GetBuffer().AsSpan(0, (int)pngBytes.Length));
            pngBytes.Position = 0;
            var decoded = new PngBitmapDecoder(pngBytes, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
            if (decoded.PixelWidth != png.Width || decoded.PixelHeight != png.Height)
                throw new RejectedRequest("The preview could not confirm the encoded PNG dimensions.");
            decoded.Freeze();
            return (png, decoded);
        }
        finally { Array.Clear(masked); }
    }
}
