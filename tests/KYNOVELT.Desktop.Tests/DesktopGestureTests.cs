using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using KYNOVELT.Core;
using KYNOVELT.Security;
using KYNOVELT.Tools;
using Microsoft.Win32.SafeHandles;

namespace KYNOVELT.Desktop.Tests;

public partial class WorkspaceTests
{
    [Fact]
    public Task NativeWheelAndDragVerifyIntentAndReleaseInput() => OnDesktop(WithNativeGestureWindow, 85);

    private static async Task VerifyFullAccessPhysicalInput(GestureSession fixture)
    {
        var p = fixture.Points;
        var start = (p.DragX, p.DragY);
        var end = (p.EndX, p.DragY);
        var desktop = fixture.Target.Require().Coordinates!.VirtualDesktop;
        Assert.Throws<RejectedRequest>(() => PhysicalGesture.Create(false, "drag", desktop, start, end, null));
        // Exercise actual SendInput with no enrolled window passed to the gesture path.
        foreach (var op in new[] { "click", "drag" })
        {
            var plan = PhysicalGesture.Create(true, op, desktop, start, op == "drag" ? end : start, null);
            var worker = new GraphicalWorker();
            var result = await worker.RunAsync(ct => plan.Execute(new("fixture", "Physical desktop", op, op), op,
                () =>
                {
                    if (!fixture.Target.MightBeForeground()) throw new RejectedRequest("Fixture lost focus.");
                }, _ => false, true, ct), default);
            Assert.True(result.Status == ExecutionStatus.Verified, result.Message);
            int expected = op == "click" ? 1 : 2;
            await WaitForNativeGesture(() => fixture.UpCount == expected, "Fixture missed a physical button release.");
            Assert.Equal(expected, fixture.DownCount);
        }
        Assert.Equal(80, fixture.State.Slider);
        Assert.False(NativeLeftButtonHeld());
    }

    private static async Task VerifyNativeWheel(GestureSession gesture)
    {
        var before = gesture.State;
        Assert.Equal(new GestureState(0, 0, 0, 20, 20), before);

        var boundary = await gesture.Wheel(await gesture.Observe(), "vertical", 120);
        Assert.True(boundary.Status == ExecutionStatus.Unverified, boundary.Message);
        Assert.Equal(PointerEffectOutcome.Boundary, Assert.IsType<PointerEffect>(boundary.PointerEffect).Outcome);
        Assert.Equal(before, gesture.State);

        var vertical = await gesture.Wheel(await gesture.Observe(), "vertical", -120);
        var verticalEffect = AssertVerifiedGesture(vertical);
        Assert.True(verticalEffect.After > verticalEffect.Before);
        await WaitForNativeGesture(() => gesture.State.Vertical > before.Vertical, "Vertical scroll offset did not increase.");
        var verticallyScrolled = gesture.State;
        Assert.Equal(before.Horizontal, verticallyScrolled.Horizontal);
        Assert.Equal(before.Outer, verticallyScrolled.Outer);

        var horizontal = await gesture.Wheel(await gesture.Observe(), "horizontal", 120);
        var horizontalEffect = AssertVerifiedGesture(horizontal);
        Assert.True(horizontalEffect.After > horizontalEffect.Before);
        await WaitForNativeGesture(() => gesture.State.Horizontal > verticallyScrolled.Horizontal, "Horizontal scroll offset did not increase.");
        Assert.Equal(verticallyScrolled.Vertical, gesture.State.Vertical);
        Assert.Equal(before.Outer, gesture.State.Outer);
        Assert.Equal(before.Slider, gesture.State.Slider);
    }

    private static async Task VerifyNativeDrag(GestureSession gesture, int expectedValue, bool matches)
    {
        var before = gesture.State;
        var result = await gesture.Drag(await gesture.Observe(), expectedValue);
        if (matches)
            AssertVerifiedGesture(result);
        else
        {
            Assert.True(result.Status == ExecutionStatus.Unverified, result.Message);
            Assert.Equal(PointerEffectOutcome.UnexpectedChange, Assert.IsType<PointerEffect>(result.PointerEffect).Outcome);
        }
        await WaitForNativeGesture(() => gesture.UpCount == 1 && gesture.State.Slider == 80,
            "The scratch window did not read back a complete drag to slider value 80.");
        Assert.Equal(20, result.PointerEffect!.Before);
        Assert.Equal(80, result.PointerEffect.After);
        Assert.Equal(1, gesture.DownCount);
        Assert.Equal(before.OtherSlider, gesture.State.OtherSlider);
        Assert.Equal(before.Vertical, gesture.State.Vertical);
        Assert.False(NativeLeftButtonHeld());
    }

    private static async Task RejectUnsafeNativeGestures(GestureSession gesture)
    {
        var before = gesture.State;
        var observation = await gesture.Observe();
        var geometry = gesture.Target.Require();
        var hwnd = gesture.Target.Identity.Handle;
        using (new ThreadDpiScope())
            Assert.True(SetWindowPos(hwnd, 0, geometry.Left + 12, geometry.Top, 0, 0, 0x0015));
        await WaitForSettledGeometry(gesture.Target);
        var stale = await gesture.Wheel(observation, "vertical", -120);
        Assert.Equal(ExecutionStatus.Rejected, stale.Status);
        var staleDrag = await gesture.Drag(observation, 80);
        Assert.Equal(ExecutionStatus.Rejected, staleDrag.Status);
        Assert.Equal(before, gesture.State);

        using (new ThreadDpiScope())
            Assert.True(SetWindowPos(hwnd, 0, geometry.Left, geometry.Top, 0, 0, 0x0015));
        await WaitForSettledGeometry(gesture.Target);
        observation = await gesture.Observe();
        var invalid = await gesture.Drag(observation, 80, toX: -1);
        Assert.Equal(ExecutionStatus.Rejected, invalid.Status);
        var other = await gesture.Drag(observation, 80, toX: gesture.Points.OtherX - observation.OriginX,
            toY: gesture.Points.OtherY - observation.OriginY);
        Assert.True(other.Status == ExecutionStatus.Rejected, other.Message);
        Assert.Contains("one writable slider", other.Message, StringComparison.Ordinal);
        Assert.Equal(0, gesture.DownCount);

        Assert.True(DesktopCoordinateInput.IsOwnedUnoccludedPoint(gesture.Target, gesture.Target.Require(),
            gesture.Points.WheelX, gesture.Points.WheelY));
        using (await CoverFixturePointAsync(hwnd, gesture.Points.WheelX, gesture.Points.WheelY, 55))
        {
            Assert.True(gesture.Target.IsCurrentForeground(gesture.Target.Require()));
            Assert.False(DesktopCoordinateInput.IsOwnedUnoccludedPoint(gesture.Target, gesture.Target.Require(),
                gesture.Points.WheelX, gesture.Points.WheelY));
            var occluded = await gesture.Wheel(observation, "vertical", -120);
            Assert.True(occluded.Status == ExecutionStatus.Rejected, occluded.Message);
            Assert.Contains("occluded", occluded.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(before, gesture.State);
        }
        Assert.True(DesktopCoordinateInput.IsOwnedUnoccludedPoint(gesture.Target, gesture.Target.Require(),
            gesture.Points.WheelX, gesture.Points.WheelY));

        observation = await gesture.Observe();
        gesture.Approval.BeforeApprove = request =>
        {
            if (request.Action.Tool == "pointer.act")
                gesture.Operations.Revoke();
        };
        var revoked = await gesture.Wheel(observation, "vertical", -120);
        Assert.Equal(ExecutionStatus.Rejected, revoked.Status);
        Assert.Equal(FailureKind.ScopeOrPermission, revoked.Failure);
        Assert.Equal(before, gesture.State);
    }

    private enum GestureInterruption { Cancel, EmergencyStop, Revoke }

    private static async Task InterruptNativeDrag(GestureSession gesture, GestureInterruption interruption)
    {
        var before = gesture.State;
        var observation = await gesture.Observe();
        using var cancellation = new CancellationTokenSource();
        using var finished = new ManualResetEvent(false);
        var intervention = Task.Factory.StartNew(() =>
        {
            if (WaitHandle.WaitAny([gesture.DragStarted, finished], TimeSpan.FromSeconds(8)) != 0) return false;
            switch (interruption)
            {
                case GestureInterruption.Cancel: cancellation.Cancel(); break;
                case GestureInterruption.EmergencyStop: gesture.Execution.Stop(); break;
                case GestureInterruption.Revoke: gesture.Operations.Revoke(); break;
            }
            return true;
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        ToolResult result;
        try { result = await gesture.Drag(observation, 80, cancellationToken: cancellation.Token); }
        finally { finished.Set(); }
        Assert.True(await intervention, $"The native target did not receive a mouse-down. {result.Status}: {result.Message}");
        Assert.True(result.Status == ExecutionStatus.Unverified, result.Message);
        Assert.Equal(PointerDelivery.PartialOrUnknown, Assert.IsType<PointerEffect>(result.PointerEffect).Delivery);
        await WaitForNativeGesture(() => gesture.UpCount == 1 && !NativeLeftButtonHeld(), "Interrupted drag did not release the OS left button.");
        Assert.Equal(1, gesture.DownCount);
        Assert.InRange(gesture.State.Slider, before.Slider, 70);
        Assert.Equal(before.OtherSlider, gesture.State.OtherSlider);
        if (interruption == GestureInterruption.EmergencyStop)
        {
            Assert.Equal(TaskState.Stopped, gesture.Execution.State);
            var next = await gesture.Dispatch("window.observe", new { target = gesture.Target.Id });
            Assert.Equal(ExecutionStatus.Cancelled, next.Status);
        }
        if (interruption == GestureInterruption.Revoke)
        {
            var next = await gesture.Dispatch("window.observe", new { target = gesture.Target.Id });
            Assert.Equal(ExecutionStatus.Rejected, next.Status);
            Assert.Equal(FailureKind.ScopeOrPermission, next.Failure);
        }
    }

    private static PointerEffect AssertVerifiedGesture(ToolResult result)
    {
        Assert.True(result.Status == ExecutionStatus.Verified, result.Message);
        Assert.NotNull(result.Evidence);
        var effect = Assert.IsType<PointerEffect>(result.PointerEffect);
        Assert.Equal(PointerDelivery.Submitted, effect.Delivery);
        Assert.Equal(PointerEffectOutcome.Changed, effect.Outcome);
        Assert.NotNull(effect.Before);
        Assert.NotNull(effect.After);
        return effect;
    }

    private static async Task WithNativeGestureWindow()
    {
        Assert.True(GraphicalWindows.NormalDesktop(), "Native gesture tests require an unlocked Windows Default desktop.");
        string eventName = $@"Local\KYNOVELT-Gesture-{Guid.NewGuid():N}";
        using var dragStarted = new EventWaitHandle(false, EventResetMode.ManualReset, eventName);
        using var reset = new EventWaitHandle(false, EventResetMode.AutoReset, eventName + "-reset");
        string path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ProcessFixture.exe"));
        var start = new ProcessStartInfo(path) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add("--gesture-window");
        start.ArgumentList.Add(eventName);
        start.ArgumentList.Add(eventName + "-reset");
        using var process = Process.Start(start)!;
        var ready = new TaskCompletionSource<GesturePoints>(TaskCreationOptions.RunContinuationsAsynchronously);
        var telemetry = new GestureTelemetry();
        process.OutputDataReceived += (_, e) => telemetry.Read(e.Data, ready);
        process.BeginOutputReadLine();
        var error = process.StandardError.ReadToEndAsync();
        NativeInputOwner? owner = null;
        try
        {
            GesturePoints points = await ready.Task.WaitAsync(TimeSpan.FromSeconds(8));
            await WaitForNativeGesture(() => telemetry.State != null, "The scratch fixture did not publish its initial state.");
            process.Refresh();
            using var target = BindOwnedGestureTarget(process, path);
            await WaitForSettledGeometry(target);
            owner = CreateInputOwner("gesture fixture");
            using (var focusDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(23)))
                await ConfirmTestForegroundAsync(owner, target, focusDeadline.Token);

            // Keep the user-approved fixture foreground across scenarios. Each scenario still has
            // its own task, grant, approval channel and freshly observed geometry.
            await Run(VerifyNativeWheel);
            await Run(VerifyFullAccessPhysicalInput);
            await Run(s => VerifyNativeDrag(s, 80, matches: true));
            await Run(s => VerifyNativeDrag(s, 90, matches: false));
            await Run(RejectUnsafeNativeGestures);
            foreach (var interruption in Enum.GetValues<GestureInterruption>())
                await Run(s => InterruptNativeDrag(s, interruption));

            async Task Run(Func<GestureSession, Task> exercise)
            {
                dragStarted.Reset();
                int resetMarker = Volatile.Read(ref telemetry.ResetCount);
                reset.Set();
                await WaitForNativeGesture(() => Volatile.Read(ref telemetry.ResetCount) > resetMarker,
                    "The scratch fixture did not confirm that it reset.");
                Interlocked.Exchange(ref telemetry.DownCount, 0);
                Interlocked.Exchange(ref telemetry.UpCount, 0);

                var worker = new GraphicalWorker();
                var operations = new DesktopOperations([target], worker, "synthetic fixture", _ => false);
                var coordinates = new DesktopCoordinateTools([target], worker, operations, _ => false);
                var registry = new CompositeToolRegistry([operations.Register(), coordinates]);
                var authority = new UserAuthority(registry.Declarations.Select(tool => new ScopeGrant(tool.Name, operations.Scope)));
                var approval = new GestureApproval(authority, operations.Scope);
                using var execution = new ExecutionTask(registry, authority.Policy, approval, ExecutionBudget.Default);
                var session = new GestureSession(target, operations, execution, approval, dragStarted, points, telemetry);
                var focus = await session.Dispatch("window.focus", new { target = target.Id });
                Assert.True(focus.Status == ExecutionStatus.Verified, focus.Message);
                await exercise(session);
            }
        }
        catch (TimeoutException) when (process.HasExited)
        {
            Assert.Fail($"The scratch gesture fixture exited with {process.ExitCode}. {await error}");
        }
        finally
        {
            owner?.Close();
            if (!process.HasExited)
            {
                process.CloseMainWindow();
                if (!process.WaitForExit(2000))
                {
                    process.Kill();
                    process.WaitForExit(2000);
                }
            }
        }
    }

    private static DesktopTarget BindOwnedGestureTarget(Process process, string image)
    {
        // The production picker recognizes built-ins and approved Program Files apps.
        // Bind this test-owned executable directly, keeping the ordinary runtime identity checks.
        nint window = process.MainWindowHandle;
        Assert.NotEqual(nint.Zero, window);
        Assert.NotEqual(0u, NativeForegroundTestWindowThread(window, out uint pid));
        Assert.Equal((uint)process.Id, pid);
        var buffer = new System.Text.StringBuilder(256);
        Assert.True(ReadGestureWindowClass(window, buffer, buffer.Capacity) > 0);
        var processHandle = OpenGestureProcess(0x1000, false, pid);
        if (processHandle.IsInvalid)
        {
            processHandle.Dispose();
            throw new InvalidOperationException("Could not hold the scratch gesture process.");
        }
        var identity = new DesktopCandidate(window, process.Id, process.StartTime.ToUniversalTime(), image,
            "Gesture fixture", buffer.ToString(), process.MainWindowTitle, BuiltIn: false);
        var target = CreateBoundGestureTarget(identity, processHandle, null, default, "");
        try
        {
            Assert.True(TagGestureWindow(window, ReadGestureMarker(target), new nint(1)));
            target.Require();
            return target;
        }
        catch
        {
            target.Dispose();
            throw;
        }
    }

    private static async Task WaitForNativeGesture(Func<bool> condition, string failure)
    {
        var wait = Stopwatch.StartNew();
        while (!condition() && wait.Elapsed < TimeSpan.FromSeconds(2))
            await Task.Delay(20);
        Assert.True(condition(), failure);
    }

    private sealed class GestureApproval(UserAuthority authority, string scope) : IApprovalChannel
    {
        internal Action<ApprovalRequest>? BeforeApprove { get; set; }

        public Task<ApprovalResponse?> ReviewAsync(ApprovalRequest request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Assert.Equal(scope, request.Action.Details.ResourceScope);
            if (request.Action.Tool == "pointer.act")
            {
                Assert.Equal(Risk.HighImpact, request.Action.Risk);
                Assert.NotEmpty(request.Action.Details.ReviewPreview!);
            }
            BeforeApprove?.Invoke(request);
            return Task.FromResult(authority.Approve(request));
        }
    }

    private sealed class GestureSession(DesktopTarget target, DesktopOperations operations, ExecutionTask execution,
        GestureApproval approval, EventWaitHandle dragStarted, GesturePoints points, GestureTelemetry telemetry)
    {
        internal DesktopTarget Target => target;
        internal DesktopOperations Operations => operations;
        internal ExecutionTask Execution => execution;
        internal GestureApproval Approval => approval;
        internal EventWaitHandle DragStarted => dragStarted;
        internal GesturePoints Points => points;
        internal GestureState State => telemetry.State!;
        internal int DownCount => Volatile.Read(ref telemetry.DownCount);
        internal int UpCount => Volatile.Read(ref telemetry.UpCount);

        internal Task<ToolResult> Dispatch(string tool, object arguments, CancellationToken token = default) =>
            execution.DispatchAsync(new(Guid.NewGuid().ToString("N"), tool, JsonSerializer.Serialize(arguments)), token);

        internal async Task<GestureObservation> Observe()
        {
            var result = await Dispatch("window.observe", new { target = target.Id });
            Assert.True(result.Status == ExecutionStatus.Verified, result.Message);
            using var data = JsonDocument.Parse(result.ModelData!);
            var metadata = data.RootElement;
            var origin = metadata.GetProperty("clientRect");
            return new(metadata.GetProperty("obs").GetGuid(), origin.GetProperty("x").GetInt32(), origin.GetProperty("y").GetInt32());
        }

        internal Task<ToolResult> Wheel(GestureObservation obs, string axis, int delta) =>
            Dispatch("pointer.act", new
            {
                target = target.Id, obs = obs.Id, op = "scroll", axis, delta, space = "client",
                at = new { x = points.WheelX - obs.OriginX, y = points.WheelY - obs.OriginY }
            });

        internal Task<ToolResult> Drag(GestureObservation obs, int expectedValue, int? toX = null, int? toY = null,
            CancellationToken cancellationToken = default) =>
            Dispatch("pointer.act", new
            {
                target = target.Id, obs = obs.Id, op = "drag", expectedValue, space = "client",
                at = new { x = points.DragX - obs.OriginX, y = points.DragY - obs.OriginY },
                to = new { x = toX ?? (points.EndX - obs.OriginX), y = toY ?? (points.DragY - obs.OriginY) }
            }, cancellationToken);
    }

    private sealed class GestureTelemetry
    {
        private GestureState? state;
        internal GestureState? State => Volatile.Read(ref state);
        internal int DownCount;
        internal int UpCount;
        internal int ResetCount;

        internal void Read(string? line, TaskCompletionSource<GesturePoints> ready)
        {
            if (line == null) return;
            if (line == "down") Interlocked.Increment(ref DownCount);
            if (line == "up") Interlocked.Increment(ref UpCount);
            if (line == "reset") Interlocked.Increment(ref ResetCount);
            var items = line.Split(' ');
            if (items.Length == 8 && items[0] == "ready")
                ready.TrySetResult(new(ParsePoint(1), ParsePoint(2), ParsePoint(3), ParsePoint(4), ParsePoint(5), ParsePoint(6), ParsePoint(7)));
            if (items.Length == 6 && items[0] == "state")
                Volatile.Write(ref state, new(ParseState(1), ParseState(2), ParseState(3), ParseState(4), ParseState(5)));

            int ParsePoint(int index) => int.Parse(items[index], CultureInfo.InvariantCulture);
            double ParseState(int index) => double.Parse(items[index], CultureInfo.InvariantCulture);
        }
    }

    private sealed record GesturePoints(int WheelX, int WheelY, int DragX, int DragY, int EndX, int OtherX, int OtherY);
    private sealed record GestureState(double Vertical, double Horizontal, double Outer, double Slider, double OtherSlider);
    private sealed record GestureObservation(Guid Id, int OriginX, int OriginY);

    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    private static extern DesktopTarget CreateBoundGestureTarget(DesktopCandidate identity, SafeProcessHandle process,
        SafeProcessHandle? host, DateTime hostStarted, string hostImage);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "marker")]
    private static extern ref string ReadGestureMarker(DesktopTarget target);
    [DllImport("kernel32.dll", EntryPoint = "OpenProcess")]
    private static extern SafeProcessHandle OpenGestureProcess(uint rights, bool inherits, uint processId);
    [DllImport("user32.dll", EntryPoint = "GetClassNameW", CharSet = CharSet.Unicode)]
    private static extern int ReadGestureWindowClass(nint handle, System.Text.StringBuilder text, int capacity);
    [DllImport("user32.dll", EntryPoint = "SetPropW", CharSet = CharSet.Unicode)]
    private static extern bool TagGestureWindow(nint handle, string marker, nint value);
    [DllImport("user32.dll", EntryPoint = "GetAsyncKeyState")]
    private static extern short GestureKeyState(int key);
    private static bool NativeLeftButtonHeld() => GestureKeyState(0x01) < 0;
}
