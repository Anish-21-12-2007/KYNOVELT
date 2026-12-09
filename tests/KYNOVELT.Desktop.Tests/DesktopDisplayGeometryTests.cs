using System.Diagnostics;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using KYNOVELT.Core;
using KYNOVELT.Tools;

namespace KYNOVELT.Desktop.Tests;

public sealed class DesktopDisplayGeometryTests
{
    private static readonly DesktopDisplayGeometry SpanningWindow = new(
        Window: new(-608, -102, 616, 758),
        Client: new(-600, -60, 600, 750),
        LogicalClient: new(-400, -40, 400, 500),
        WindowDpi: 144,
        MonitorHandle: 9,
        Monitor: new(-1920, -200, 0, 1080),
        MonitorScalePercent: 150,
        VirtualDesktop: new(-1920, -200, 2560, 1440),
        IntersectingMonitors: 2,
        MonitorTopology: "synthetic monitor layout");

    [Fact]
    public void MixedObservationIsDiscardedWithoutDisclosingDocumentOrPopupContent()
    {
        var original = new DesktopTarget.Geometry(10, 20, 300, 400, 96, 1, "first private title", Coordinates: SpanningWindow);
        DesktopTarget.RequireStableObservation(original, original with { });
        foreach (var (changed, category) in new[]
        {
            (original with { Document = "second private title" }, "document title"),
            (original with { PopupTitleHash = "private popup marker" }, "popup identity"),
            (original with { Left = 11 }, "window bounds"),
            (original with { Coordinates = SpanningWindow with { MonitorHandle = 11 } }, "display or client geometry")
        })
        {
            var failure = Assert.Throws<RejectedRequest>(() => DesktopTarget.RequireStableObservation(original, changed));
            Assert.Contains(category, failure.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("private", failure.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void DisplayLeaseComparisonRejectsStalePhysicalAndLogicalGeometry()
    {
        var observed = new DesktopTarget.Geometry(-608, -102, 616, 758, 144, 9, "fixture", Coordinates: SpanningWindow);
        DesktopDisplayGeometry[] changed =
        [
            SpanningWindow with { Window = SpanningWindow.Window with { Left = -607 } },
            SpanningWindow with { Client = SpanningWindow.Client with { Top = -59 } },
            SpanningWindow with { Client = SpanningWindow.Client with { Right = 601 } },
            SpanningWindow with { LogicalClient = null },
            SpanningWindow with { WindowDpi = 120 },
            SpanningWindow with { MonitorHandle = 10 },
            SpanningWindow with { Monitor = SpanningWindow.Monitor with { Top = -199 } },
            SpanningWindow with { MonitorScalePercent = 175 },
            SpanningWindow with { VirtualDesktop = SpanningWindow.VirtualDesktop with { Left = -2000 } },
            SpanningWindow with { VirtualDesktop = SpanningWindow.VirtualDesktop with { Right = 2720 } },
            SpanningWindow with { IntersectingMonitors = 1 },
            SpanningWindow with { MonitorTopology = "second display was repositioned" }
        ];
        Assert.Equal(observed, observed with { Coordinates = SpanningWindow with { } });
        Assert.All(changed, display => Assert.NotEqual(observed, observed with { Coordinates = display }));
    }

    [Fact]
    public void DisplayEvidenceSeparatesPhysicalClientLogicalClientAndImageScales()
    {
        var display = SpanningWindow with { WindowDpi = 96 };
        var transform = new FrameTransform(800, 400, display.Client.Width, display.Client.Height,
            display.Client.Left, display.Client.Top, (uint)display.WindowDpi, display.MonitorHandle.ToInt64(),
            display.Monitor.Left, display.Monitor.Top, display.Monitor.Right, display.Monitor.Bottom, 3);

        var evidence = JsonSerializer.SerializeToElement(display.Describe(transform));
        Assert.Equal("physicalPixels", evidence.GetProperty("units").GetString());
        Assert.Equal(-600, evidence.GetProperty("physicalClient").GetProperty("Left").GetInt32());
        Assert.Equal(-400, evidence.GetProperty("logicalClient").GetProperty("Left").GetInt32());
        Assert.Equal(-1920, evidence.GetProperty("virtualDesktop").GetProperty("Left").GetInt32());
        Assert.Equal(96, evidence.GetProperty("windowDpi").GetInt32());
        Assert.Equal(150, evidence.GetProperty("monitor").GetProperty("scalePercent").GetInt32());
        Assert.Equal(144, evidence.GetProperty("monitor").GetProperty("estimatedEffectiveDpi").GetDouble());
        Assert.False(evidence.GetProperty("monitor").TryGetProperty("handle", out _));
        Assert.Equal(2, evidence.GetProperty("intersectingMonitors").GetInt32());
        Assert.Equal(1.5, evidence.GetProperty("imageToClientScale").GetProperty("x").GetDouble());
        Assert.Equal(2.025, evidence.GetProperty("imageToClientScale").GetProperty("y").GetDouble(), 3);

        foreach (var imagePoint in new[] { (0, 0), (399, 201), (759, 350), (799, 399) })
        {
            var physicalPoint = transform.ImageToScreen(imagePoint.Item1, imagePoint.Item2);
            Assert.Equal(imagePoint, transform.ScreenToImage(physicalPoint.ScreenX, physicalPoint.ScreenY));
            var desktop = display.VirtualDesktop;
            var (absoluteX, absoluteY) = DesktopCoordinateInput.NormalizeVirtualDesktopPoint(
                physicalPoint.ScreenX, physicalPoint.ScreenY, desktop.Left, desktop.Top, desktop.Width, desktop.Height);
            Assert.Equal(physicalPoint, (desktop.Left + absoluteX * desktop.Width / 65536,
                desktop.Top + absoluteY * desktop.Height / 65536));
        }
        Assert.True(transform.ImageToScreen(0, 0).ScreenX < 0);
        Assert.True(transform.ImageToScreen(799, 399).ScreenX >= 0);
    }

    [Fact]
    public void CaptureGeometryRejectsMismatchedClientDpiAndMonitor()
    {
        var window = new UiWindow(3, 4, DateTime.UnixEpoch, "fixture", "fixture", "fixture", "fixture", 144,
            "fixture", "fixture", false);
        var capture = new UiCaptureGeometry(window, -600, -60, 1200, 810, 9, -1920, -200, 0, 1080);
        Assert.True(SpanningWindow.Matches(capture));
        Assert.False(SpanningWindow.Matches(capture with { ClientX = -599 }));
        Assert.False(SpanningWindow.Matches(capture with { Width = 1199 }));
        Assert.False(SpanningWindow.Matches(capture with { Window = window with { Dpi = 96 } }));
        Assert.False(SpanningWindow.Matches(capture with { MonitorHandle = 10 }));
        Assert.False(SpanningWindow.Matches(capture with { MonitorRight = 3 }));
    }
}

public partial class WorkspaceTests
{
    [Fact]
    public Task NativeWindowGeometryMatchesWpfClientPositionAndChangesAfterMoveAndResize() => OnDesktop(async () =>
    {
        var content = new Border();
        // The suite shuts down its process-wide WPF Application independently of this fixture.
        // Use a real WPF presentation source whose HWND lifetime belongs to this test.
        var parameters = new HwndSourceParameters("KYNOVELT display geometry fixture", 380, 240)
        {
            PositionX = 64,
            PositionY = 64,
            WindowStyle = unchecked((int)0x90000000), // WS_POPUP | WS_VISIBLE
            ExtendedWindowStyle = 0x08000080 // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
        };
        HwndSource fixture;
        using (new ThreadDpiScope())
            fixture = new HwndSource(parameters);
        using var source = fixture;
        source.RootVisual = content;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        nint handle = source.Handle;
        Assert.NotEqual(nint.Zero, handle);
        Assert.Same(source, PresentationSource.FromVisual(content));
        var before = Read();

        using (new ThreadDpiScope())
            Assert.True(SetWindowPos(handle, 0, before.Window.Left + 40, before.Window.Top, before.Window.Width + 50,
                before.Window.Height, 0x0014)); // SWP_NOACTIVATE | SWP_NOZORDER
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var after = Read();

        Assert.True(after.Client.Left > before.Client.Left);
        Assert.True(after.Client.Width > before.Client.Width);
        Assert.NotEqual(before, after);
        Console.WriteLine(FormattableString.Invariant(
            $"Native fixture window DPI {after.WindowDpi}, monitor scale {after.MonitorScalePercent}, intersecting displays {after.IntersectingMonitors}, client {after.Client.Width}x{after.Client.Height}, virtual desktop {after.VirtualDesktop.Width}x{after.VirtualDesktop.Height}."));

        DesktopDisplayGeometry Read()
        {
            using var dpi = new ThreadDpiScope();
            long started = Stopwatch.GetTimestamp();
            var display = DesktopDisplayGeometry.Read(handle);
            Console.WriteLine(FormattableString.Invariant(
                $"Native display sample took {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F2} ms on this fixture."));
            var origin = content.PointToScreen(new Point());
            var end = content.PointToScreen(new Point(content.ActualWidth, content.ActualHeight));
            Assert.InRange(Math.Abs(display.Client.Left - origin.X), 0, 1);
            Assert.InRange(Math.Abs(display.Client.Top - origin.Y), 0, 1);
            Assert.InRange(Math.Abs(display.Client.Right - end.X), 0, 1);
            Assert.InRange(Math.Abs(display.Client.Bottom - end.Y), 0, 1);
            Assert.True(display.VirtualDesktop.Contains(display.Monitor));
            Assert.True(DesktopDisplayGeometry.IsDisplayedPoint(display.Client.Left, display.Client.Top));
            Assert.False(DesktopDisplayGeometry.IsDisplayedPoint(display.VirtualDesktop.Right, display.VirtualDesktop.Bottom));
            return display;
        }
    });
}
