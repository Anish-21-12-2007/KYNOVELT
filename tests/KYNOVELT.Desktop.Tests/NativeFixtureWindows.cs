using System.Diagnostics;
using System.Runtime.InteropServices;
using KYNOVELT.Core;

namespace KYNOVELT.Desktop.Tests;

public partial class WorkspaceTests
{
    private const uint PopupStyle = 0x80000000, MultilineButton = 0x2000;
    private const uint Topmost = 0x08, ToolWindow = 0x80, NoActivate = 0x08000000, KeepOwnerOrder = 0x0200;
    private const uint ShowWithoutActivation = 0x0040 | 0x0010;

    private sealed class NativeInputOwner(string application)
    {
        private FixturePopup? prompt;

        internal nint Show()
        {
            prompt ??= OpenFixturePopup($"KYNOVELT native input test: bring the scratch {application} window forward, " +
                "or click here once to request activation. Leave the scratch window active.", 12, 12, 420, 135, handoff: true);
            return prompt.Handle;
        }

        internal void Close()
        {
            prompt?.Dispose();
            prompt = null;
        }
    }

    private static async Task<FixturePopup> CoverFixturePointAsync(nint fixtureWindow, int screenX, int screenY, int size)
    {
        Assert.NotEqual(nint.Zero, fixtureWindow);
        var cover = OpenFixturePopup("KYNOVELT occlusion fixture", screenX - size / 2, screenY - size / 2, size, size, owner: fixtureWindow);
        try
        {
            var point = new FixturePoint { X = screenX, Y = screenY };
            var wait = Stopwatch.StartNew();
            nint hit;
            do
            {
                using (new ThreadDpiScope()) hit = FixtureHitTest(point);
                if (hit == cover.Handle) break;
                await Task.Delay(20);
            } while (wait.Elapsed < TimeSpan.FromSeconds(2));
            if (cover.Handle != hit)
            {
                using var dpi = new ThreadDpiScope();
                NativeForegroundTestWindowThread(hit, out uint hitProcess);
                GetWindowRect(cover.Handle, out var bounds);
                int cloakStatus = DwmGetWindowAttribute(cover.Handle, 14, out int cloaked, sizeof(int));
                Assert.Fail($"WindowFromPoint({screenX},{screenY}): expected cover HWND 0x{cover.Handle:X}, got 0x{hit:X} (PID {hitProcess}). " +
                    $"Physical hit 0x{WindowFromPhysicalPoint(point):X}; bounds {bounds.Left},{bounds.Top},{bounds.Right},{bounds.Bottom}; " +
                    $"style 0x{GetWindowLongW(cover.Handle, -16):X8}, extended 0x{GetWindowLongW(cover.Handle, -20):X8}; cloak {cloaked} (HRESULT {cloakStatus}).");
            }
            Assert.NotEqual(cover.Handle, GetForegroundWindow());
            return cover;
        }
        catch
        {
            cover.Dispose();
            throw;
        }
    }

    private static async Task WaitForInputHandoffAsync(DesktopTarget target, CancellationToken token)
    {
        var quiet = Stopwatch.StartNew();
        var deadline = Stopwatch.StartNew();
        uint? lastStamp = null;
        var state = new LastInputState { Size = (uint)Marshal.SizeOf<LastInputState>() };
        do
        {
            token.ThrowIfCancellationRequested();
            Assert.True(GraphicalWindows.NormalDesktop() && target.IsCurrentForeground(target.Require()),
                "The unlocked scratch target must remain foreground during input handoff.");
            Assert.True(GetLastInputInfo(ref state), "Windows did not report the last input time.");
            bool neutral = true;
            try { DesktopCoordinateInput.EnsureNoHeldModifiersOrButtons(); }
            catch (RejectedRequest) { neutral = false; }
            if (!neutral || state.Tick != lastStamp) quiet.Restart();
            else if (quiet.Elapsed >= TimeSpan.FromSeconds(1)) return;
            lastStamp = state.Tick;
            await Task.Delay(40, token);
        } while (deadline.Elapsed < TimeSpan.FromSeconds(5));
        Assert.Fail("No quiet, released input handoff on the scratch window. No test input was sent.");
    }

    private static FixturePopup OpenFixturePopup(string title, int left, int top, int width, int height, bool handoff = false, nint owner = 0)
    {
        using var dpi = new ThreadDpiScope();
        var handle = CreateWindowExW(ToolWindow | (handoff ? 0 : NoActivate | Topmost), "BUTTON", title,
            PopupStyle | MultilineButton, left, top, width, height, owner, 0, 0, 0);
        if (handle == 0) Assert.Fail($"CreateWindowExW for a scratch popup failed: Win32 {Marshal.GetLastPInvokeError()}.");
        var popup = new FixturePopup(handle, CurrentFixtureThread());
        try
        {
            Assert.Equal(CurrentFixtureThread(), NativeForegroundTestWindowThread(handle, out uint process));
            Assert.Equal((uint)Environment.ProcessId, process);
            Assert.Equal(owner, FixtureOwner(handle, 4));
            if (!SetWindowPos(handle, new nint(-1), left, top, width, height, ShowWithoutActivation | KeepOwnerOrder))
                Assert.Fail($"SetWindowPos on owned {title} HWND 0x{handle:X} failed: Win32 {Marshal.GetLastPInvokeError()}.");
            if (!handoff) Assert.True((GetWindowLongW(handle, -20) & Topmost) != 0, "The test cover did not enter the topmost window band.");
            Assert.True(GetWindowRect(handle, out var bounds));
            Assert.Equal((left, top, left + width, top + height), (bounds.Left, bounds.Top, bounds.Right, bounds.Bottom));
            return popup;
        }
        catch
        {
            popup.Dispose();
            throw;
        }
    }

    private sealed class FixturePopup(nint handle, uint thread) : IDisposable
    {
        internal nint Handle { get; private set; } = handle;

        public void Dispose()
        {
            if (Handle == 0) return;
            Assert.Equal(thread, CurrentFixtureThread());
            Assert.Equal(thread, NativeForegroundTestWindowThread(Handle, out uint process));
            Assert.Equal((uint)Environment.ProcessId, process);
            if (!DestroyWindow(Handle)) Assert.Fail($"DestroyWindow on a scratch popup failed: Win32 {Marshal.GetLastPInvokeError()}.");
            Handle = 0;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FixturePoint { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputState { public uint Size, Tick; }
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool GetLastInputInfo(ref LastInputState state);
    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowExW(uint extendedStyle, string className, string title, uint style,
        int left, int top, int width, int height, nint parent, nint menu, nint instance, nint parameter);
    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool DestroyWindow(nint handle);
    [DllImport("user32.dll", EntryPoint = "WindowFromPoint", ExactSpelling = true)]
    private static extern nint FixtureHitTest(FixturePoint point);
    [DllImport("user32.dll", EntryPoint = "GetWindow", ExactSpelling = true)]
    private static extern nint FixtureOwner(nint handle, uint command);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint WindowFromPhysicalPoint(FixturePoint point);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetWindowLongW(nint handle, int index);
    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmGetWindowAttribute(nint handle, int attribute, out int value, int size);
    [DllImport("kernel32.dll", EntryPoint = "GetCurrentThreadId", ExactSpelling = true)]
    private static extern uint CurrentFixtureThread();
    [DllImport("user32.dll", EntryPoint = "SetForegroundWindow", ExactSpelling = true)]
    private static extern bool RequestFixtureForeground(nint handle);
}
