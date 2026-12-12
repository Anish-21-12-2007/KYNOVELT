using KYNOVELT.Core;

namespace KYNOVELT.Desktop.Tests;

public sealed partial class DesktopMonitorVisionTests
{
    [Theory]
    [InlineData(1920, 1080, 96, 482, 275)]
    [InlineData(1920, 1080, 120, 482, 275)]
    [InlineData(1920, 1080, 144, 482, 275)]
    [InlineData(2560, 1440, 96, 643, 367)]
    [InlineData(2560, 1440, 120, 643, 367)]
    [InlineData(2560, 1440, 144, 643, 367)]
    public void DownscaledPixelsMapToPhysicalSendInputCoordinates(int width, int height, int dpi, int expectedX, int expectedY)
    {
        var monitor = new DesktopDisplayGeometry.MonitorGeometry(1, new(-width, -100, 0, height - 100),
            new(-width, -100, 1920, height + 40), dpi);
        FrameTransform frame = DesktopMonitorCapture.Transform(monitor, 1280, 720, 1);
        var physical = frame.ImageToScreen(321, 183);
        Assert.Equal((-width + expectedX, -100 + expectedY), physical);
        var desktop = monitor.VirtualDesktop;
        var normalized = DesktopCoordinateInput.NormalizeVirtualDesktopPoint(physical.ScreenX, physical.ScreenY,
            desktop.Left, desktop.Top, desktop.Width, desktop.Height);
        Assert.Equal(physical.ScreenX, desktop.Left + (int)Math.Floor(normalized.Dx * (double)desktop.Width / 65536));
        Assert.Equal(physical.ScreenY, desktop.Top + (int)Math.Floor(normalized.Dy * (double)desktop.Height / 65536));
        Assert.Throws<RejectedRequest>(() => frame.ImageToScreen(1280, 0));
    }

    [Theory]
    [InlineData(0x08080020, false, 255, 0, true)]
    [InlineData(0x00080000, true, 0, 2, true)]
    [InlineData(0x08000000, false, 255, 0, false)]
    [InlineData(0x00080000, true, 255, 2, false)]
    public void PassiveOverlaysDoNotOccludeButVisibleContentStillDoes(int style, bool attributes, byte alpha, uint flags, bool passive) =>
        Assert.Equal(passive, DesktopMonitorCapture.IsPassiveOverlay(style, attributes, alpha, flags));

    [Theory]
    [InlineData("Take a screenshot", true)]
    [InlineData("Open Chrome and save a screenshot.", true)]
    [InlineData("Please take a screenshot but don't save it", false)]
    [InlineData("Look at the screen", false)]
    [InlineData("Explain how to take a screenshot", false)]
    public void ScreenshotSavingRequiresDirectInstruction(string request, bool allowed) =>
        Assert.Equal(allowed, DesktopMonitorCapture.RequestsSave(request));

    [Fact]
    public void SpanningBrowserPreservesMasksOnlyInsideTheObservedMonitor()
    {
        var monitor = new DesktopDisplayGeometry.MonitorGeometry(1, new(-1920, 0, 0, 1080), new(-1920, 0, 1920, 1080), 144);
        var geometry = DesktopMonitorCapture.Describe(monitor) with { ClientX = -300, ClientY = -8, Width = 1200 };
        var clipped = DesktopTarget.ClipMonitorRegions(geometry, [(285, 3, 400, 60), (320, 100, 380, 120)], monitor.Bounds);
        Assert.Equal(300, clipped.Geometry.Width);
        Assert.Equal(0, clipped.Geometry.ClientY);
        Assert.Equal((285, 0, 300, 52), Assert.Single(clipped.Masks));
    }

    [Theory]
    [InlineData("Open Microsoft Edge, then open VS Code, then close Microsoft Edge", "msedge", true)]
    [InlineData("Close Chrome", "chrome", true)]
    [InlineData("Please quit Mozilla Firefox.", "firefox", true)]
    [InlineData("Close Brave", "brave", true)]
    [InlineData("Don't close Chrome", "chrome", false)]
    [InlineData("Close Edge", "chrome", false)]
    [InlineData("Close Chrome settings", "chrome", false)]
    [InlineData("Close Notepad", "notepad", false)]
    public void OnlyExplicitBrowserCloseCanConfirmTabs(string instruction, string browser, bool permitted) =>
        Assert.Equal(permitted, DesktopWindowNavigation.ExplicitBrowserClose(instruction, browser));

    [Fact]
    public void FullMonitorKeepsUnenrolledPixelsAndMasksOnlyProtectedBounds()
    {
        var monitor = new DesktopPixelBounds(-10, 0, 10, 10);
        byte[] pixels = Enumerable.Repeat((byte)201, 20 * 10 * 4).ToArray();
        DesktopMonitorCapture.MaskProtected(pixels, monitor, []);
        Assert.All(pixels, value => Assert.Equal(201, value));
        Assert.True(DesktopMonitorCapture.ProtectedWindow("Bitwarden", "", ""));
        Assert.True(DesktopMonitorCapture.ProtectedWindow("chrome", "Online banking", "Chrome_WidgetWin_1"));
        Assert.False(DesktopMonitorCapture.ProtectedWindow("chrome", "Who's using Chrome?", "Chrome_WidgetWin_1"));
        DesktopMonitorCapture.MaskProtected(pixels, monitor, [
            new(1, 1, monitor, Passive: true),
            new(2, 2, new(-2, 1, 4, 9), Protected: true),
            new(3, 3, monitor)
        ]);
        Assert.Equal(38, pixels[(1 * 20 + 8) * 4]);
        Assert.Equal(201, pixels[(1 * 20 + 7) * 4]);
        Assert.Equal(201, pixels[(1 * 20 + 14) * 4]);
    }

    [Fact]
    public void ProtectedForegroundLayerMasksTheUnderlyingApplicationPixels()
    {
        var monitor = new DesktopPixelBounds(-3, -2, 1, 1);
        var canvas = new byte[4 * 3 * 4];
        var source = Enumerable.Repeat((byte)127, 4 * 4 * 4).ToArray();
        DesktopMonitorCapture.Paint(canvas, monitor, new(-4, -3, 0, 1), source);
        DesktopMonitorCapture.Paint(canvas, monitor, new(-2, -1, 2, 1), null);
        Assert.Equal(127, canvas[0]);
        Assert.Equal(38, canvas[(1 * 4 + 1) * 4]);
        Assert.Equal(127, canvas[(2 * 4 + 0) * 4]);
        Assert.Equal(0, canvas[(0 * 4 + 3) * 4]);
    }

    [Theory]
    [InlineData("Code.exe", "Chrome_WidgetWin_1", "I", true)]
    [InlineData("chrome.exe", "Chrome_WidgetWin_1", "I", false)]
    [InlineData("Code.exe", "OtherWindow", "I", false)]
    [InlineData("Code.exe", "Chrome_WidgetWin_1", "Delete", false)]
    public void CopilotShortcutIsLimitedToTheVsCodeWindow(string image, string windowClass, string key, bool allowed)
    {
        Assert.Equal(allowed, DesktopCoordinateTools.TryResolveVsCodeChatShortcut(image, windowClass,
            ["Ctrl", "Alt"], key, out var modifiers, out var vk));
        if (allowed)
        {
            Assert.Equal(new ushort[] { 0x11, 0x12 }, modifiers);
            Assert.Equal((ushort)'I', vk);
        }
    }
}
