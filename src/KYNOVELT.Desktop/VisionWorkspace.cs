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
    private GraphicalSession? desktopVision;
    public bool CanReviewDesktopImage => CanPickWindow && profile is { Config.Capabilities: { Vision: true, NativeFunctions: true } } && enrolledWindows.Any(w => w.Identity == WindowChoice);
    internal void BeginDesktopVision()
    {
        if (!CanReviewDesktopImage) return;
        var target=enrolledWindows.Single(w=>w.Identity==WindowChoice);
        try
        {
            desktopVision?.Revoke();
            desktopVision=new GraphicalSession(target.VisualGeometry().Window,new DesktopVisualTarget(target,s=>ContainsSessionSecret(s)||EntryContent.LooksSecret(s)),graphicalWorker,true);
            visionIntent=true; graphicalIntent=calculatorIntent=false; Navigate("Conversation");
        }
        catch(RejectedRequest e) {WindowNotice=e.Message; Refresh();}
    }
    public bool CanBeginVisionObjective => CanBeginGraphicalObjective && profile != null && profile.Config.Capabilities.Vision;
    public bool IsReviewingVisionImage => CanReview && pending?.Action.Tool == VisionShareTool.Definition.Name;
    public string ReviewApprovalLabel => IsReviewingVisionImage ? "Approve image sharing" :
        pending?.Action.Tool == "application.launch" ? "Allow Once" : "Approve";
    public BitmapSource? VisionImagePreview => visionImagePreview;
    public string VisionStatus => IsReviewingVisionImage ? "Screenshot awaiting sharing approval." : visionStatus;
    public string? VisionObservationDetails => visionObservationDetails;
    public string? VisionReply => visionReply;
    public bool HasVisionReply => visionReply != null;
    public string VisionAvailability => profile switch
    {
        null => "Select a provider profile or ChatGPT plan model to use vision.",
        { IsChatGpt: true } when !profile.Config.Capabilities.Vision => "Selected ChatGPT plan model does not advertise image input.",
        { IsChatGpt: true } when !profile.Config.Capabilities.NativeFunctions => "Enable local actions for the ChatGPT plan model in Settings.",
        { IsChatGpt: true } => "ChatGPT plan image input configured · each image transfer requires approval",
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
        desktopVision?.Revoke(); desktopVision=null;
        visionIntent = graphicalIntent = true;
        Navigate("Conversation");
    }

    private async Task<VisionObservation> CaptureVisionAsync(GraphicalSession session, CancellationToken token)
    {
        visionImagePreview = null;
        visionReply = null;
        visionObservationDetails = null;
        visionStatus = "Capturing the authorized window.";
        Refresh();
        var frame = await session.CaptureVisualAsync(token);
        using var processing = CancellationTokenSource.CreateLinkedTokenSource(token);
        processing.CancelAfter(TimeSpan.FromSeconds(3));
        var processingToken = processing.Token;
        (AgentPng Png, BitmapSource Bitmap) encoded;
        var work = Task.Run(() =>
        {
            try { return session.DesktopWindow ? VisionImageEncoder.EncodeReviewedWindow(frame, processingToken) : VisionImageEncoder.Encode(frame, processingToken); }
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
        var transform = VisionImageEncoder.CreateTransform(frame.State.Geometry, encoded.Png.Width, encoded.Png.Height, generation: 0);
        var visualState = frame.State with { Transform = transform };
        var observation = new VisionObservation(Guid.NewGuid(), visualState, encoded.Png, visualState.CapturedAt.AddSeconds(90), transform);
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
            if (!ForegroundGraphics || !(ReferenceEquals(session, graphicalSession) || ReferenceEquals(session, desktopVision)))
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
        desktopVision?.Revoke(); desktopVision=null;
        visionIntent = false;
        allowVisionFollowUp = false;
    }
}

internal static class VisionImageEncoder
{
    internal const int MaxAgentImageWidth = 1200;
    internal const int MaxAgentImageHeight = 800;

    internal static (AgentPng Png, BitmapSource Bitmap) Encode(UiVisualCapture frame, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var pixels = frame.Pixels;
        var geometry = frame.State.Geometry;
        if (pixels.Width is < 1 or > GraphicalWindows.MaxRawWidth || pixels.Height is < 1 or > GraphicalWindows.MaxRawHeight ||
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
            return EncodePixels(pixels, masked, token);
        }
        finally { Array.Clear(masked); }
    }

    internal static (AgentPng Png, BitmapSource Bitmap) EncodeReviewedWindow(UiVisualCapture frame, CancellationToken token)
    {
        var pixels = frame.Pixels;
        if (pixels.Geometry != frame.State.Geometry ||
            pixels.Width is < 1 or > GraphicalWindows.MaxRawWidth || pixels.Height is < 1 or > GraphicalWindows.MaxRawHeight ||
            pixels.Bgr32.Length != pixels.Width * pixels.Height * 4 || frame.State.MaskedPixelHash == null ||
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(pixels.Bgr32)) != frame.State.MaskedPixelHash)
            throw new RejectedRequest("The masked window capture does not match the reviewed frame.");
        return EncodePixels(pixels, pixels.Bgr32, token);
    }

    internal static (AgentPng Png, FrameTransform Transform, string MaskedPixelHash) EncodeMaskedPixelsOnly(
        UiPixels pixels, long generation, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var geometry = pixels.Geometry ?? throw new RejectedRequest("Capture geometry is unavailable.");
        if (pixels.Width is < 1 or > GraphicalWindows.MaxRawWidth || pixels.Height is < 1 or > GraphicalWindows.MaxRawHeight ||
            geometry.Width != pixels.Width || geometry.Height != pixels.Height ||
            pixels.Bgr32.Length != pixels.Width * pixels.Height * 4)
            throw new RejectedRequest("The captured image does not match the authorized client dimensions.");
        string pixelHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(pixels.Bgr32));
        var png = EncodePngScaled(pixels, pixels.Bgr32, token);
        var transform = CreateTransform(geometry, png.Width, png.Height, generation);
        return (png, transform, pixelHash);
    }

    internal static FrameTransform CreateTransform(UiCaptureGeometry geometry, int imageWidth, int imageHeight, long generation) =>
        new(imageWidth, imageHeight, geometry.Width, geometry.Height, geometry.ClientX, geometry.ClientY,
            (uint)Math.Max(96, geometry.Window.Dpi), geometry.MonitorHandle,
            geometry.MonitorLeft, geometry.MonitorTop, geometry.MonitorRight, geometry.MonitorBottom, generation);

    internal static byte[] EncodeLocalScreenshot(UiPixels pixels)
    {
        var source = BitmapSource.Create(pixels.Width, pixels.Height, pixels.Dpi, pixels.Dpi, PixelFormats.Bgr32,
            null, pixels.Bgr32, pixels.Width * 4);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var output = new MemoryStream();
        encoder.Save(output);
        return output.ToArray();
    }

    internal static byte[] EncodeForTransport(AgentPng png)
    {
        var frame = new FormatConvertedBitmap(DecodePreview(png), PixelFormats.Bgr24, null, 0);
        var encoder = new JpegBitmapEncoder { QualityLevel = 78 };
        encoder.Frames.Add(BitmapFrame.Create(frame));
        using var output = new MemoryStream();
        encoder.Save(output);
        return output.ToArray();
    }

    internal static BitmapSource DecodePreview(AgentPng png)
    {
        using var stream = new MemoryStream(png.CopyBytes(), writable: false);
        var decoded = new PngBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
        if (decoded.PixelWidth != png.Width || decoded.PixelHeight != png.Height)
            throw new RejectedRequest("The preview could not confirm the encoded PNG dimensions.");
        decoded.Freeze();
        return decoded;
    }

    internal static AgentPng EncodeMaskedMonitor(UiPixels pixels, CancellationToken token) =>
        EncodePngScaled(pixels, pixels.Bgr32, token, 1280);

    private static AgentPng EncodePngScaled(UiPixels pixels, byte[] masked, CancellationToken token, int maxWidth = MaxAgentImageWidth)
    {
        token.ThrowIfCancellationRequested();
        double dpi = Math.Max(96, pixels.Dpi);
        BitmapSource source = BitmapSource.Create(pixels.Width, pixels.Height, dpi, dpi, PixelFormats.Bgr32,
            null, masked, pixels.Width * 4);
        double scale = Math.Min(1.0, Math.Min((double)maxWidth / pixels.Width, (double)MaxAgentImageHeight / pixels.Height));

        for (int attempt = 0; attempt < 8; attempt++)
        {
            token.ThrowIfCancellationRequested();
            BitmapSource candidate = scale < 1.0
                ? new TransformedBitmap(source, new ScaleTransform(scale, scale))
                : source;
            if (candidate.PixelWidth > maxWidth || candidate.PixelHeight > MaxAgentImageHeight)
            {
                double clampScale = Math.Min((double)maxWidth / Math.Max(1, candidate.PixelWidth),
                    (double)MaxAgentImageHeight / Math.Max(1, candidate.PixelHeight)) * scale;
                candidate = new TransformedBitmap(source, new ScaleTransform(clampScale, clampScale));
                scale = clampScale;
            }
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(candidate));
            using var pngBytes = new MemoryStream();
            encoder.Save(pngBytes);
            token.ThrowIfCancellationRequested();
            if (pngBytes.Length <= AgentPng.MaxBytes &&
                candidate.PixelWidth >= 1 && candidate.PixelWidth <= maxWidth &&
                candidate.PixelHeight is >= 1 and <= MaxAgentImageHeight)
            {
                return new AgentPng(pngBytes.GetBuffer().AsSpan(0, (int)pngBytes.Length));
            }
            if (candidate.PixelWidth <= 160 || candidate.PixelHeight <= 120)
                break;
            scale *= 0.82;
        }
        throw new RejectedRequest("The captured screenshot exceeds the bounded PNG size limit even after scaling.");
    }

    private static (AgentPng Png, BitmapSource Bitmap) EncodePixels(UiPixels pixels, byte[] masked, CancellationToken token)
    {
        var png = EncodePngScaled(pixels, masked, token);
        var decoded = DecodePreview(png);
        return (png, decoded);
    }

}
