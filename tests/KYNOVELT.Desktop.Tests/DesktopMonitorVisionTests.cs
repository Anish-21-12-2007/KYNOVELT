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
