using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using KYNOVELT.Core;
using KYNOVELT.Providers;
using KYNOVELT.Tools;

namespace KYNOVELT.Desktop.Tests;

public partial class WorkspaceTests
{
    [Theory]
    [InlineData("approve", PermissionMode.AskMe)]
    [InlineData("deny", PermissionMode.FullAccess)]
    [InlineData("cancel", PermissionMode.ApproveForMe)]
    [InlineData("emergency", PermissionMode.FullAccess)]
    [InlineData("injection", PermissionMode.FullAccess)]
    public Task ActualVisionCaptureUsesOfflineTransportAndTrustedGraphicalDispatcher(string choice, PermissionMode mode) => OnDesktop(async () =>
    {
        using var local = new LocalStoreTests.Fixture();
        using var handler = new VisionTransport(choice == "injection");
        await using var vm = VisionDesktop(handler, local.Open());
        await AuthorizePracticeAsync(vm);
        Assert.True(vm.CanBeginVisionObjective, vm.VisionAvailability);
        Assert.True(vm.SelectMode(mode, () => true));
        vm.BeginVisionObjective();
        vm.Input = "Use the screenshot to identify and toggle the sample checkbox.";
        var run = vm.SubmitAsync();
        string? reviewed = null;
        try
        {
            await WaitForFirstVisionReview(vm, run);
            var request = Assert.IsType<ApprovalRequest>(vm.Pending);
            Assert.Equal(VisionShareTool.Definition.Name, request.Action.Tool);
            Assert.Equal(Risk.HighImpact, request.Action.Risk);
            Assert.Equal(mode, request.Mode);
            Assert.Equal(0, handler.Calls);
            Assert.True(vm.IsReviewingVisionImage);
            reviewed = ReviewPng(vm, request);
            switch (choice)
            {
                case "deny": Assert.True(vm.Decide(request, false)); break;
                case "cancel": vm.CancelCurrent(); break;
                case "emergency": vm.EmergencyStop(); break;
                default: Assert.True(vm.Decide(request, true)); break;
            }
            Assert.False(vm.Decide(request, true));
            if (choice == "approve")
            {
                await WaitForReview(vm);
                Assert.Equal(1, handler.Calls);
                Assert.Equal("ui.toggle", vm.Pending!.Action.Tool);
                Assert.Contains("Grounded observation", vm.Pending.Action.Details.ReviewPreview);
                Assert.True(vm.Decide(vm.Pending, true));
            }
            await run;
        }
        finally { if (!run.IsCompleted) { vm.CancelCurrent(); await run; } }

        if (choice is "approve" or "injection")
        {
            Assert.Equal(1, handler.Calls);
            Assert.Equal(reviewed, handler.ImageDigest);
            Assert.Equal("https://api.openai.com/v1/chat/completions", handler.Destination?.AbsoluteUri);
            Assert.False(handler.TransferToolOffered);
            Assert.Equal(choice == "approve" ? "Verified" : "Rejected", vm.Inspected!.State);
            if (choice == "approve") Assert.Contains("Separate UI Automation state read-back", vm.Inspected.Evidence);
            await vm.InspectGraphicalWindowAsync();
            Assert.Equal(choice == "approve" ? "On" : "Off", vm.GraphicalControls.Single(o => o.Node.Id == "practice-check").Node.DisplayState);
        }
        else
        {
            Assert.Equal(0, handler.Calls);
            Assert.Equal(choice == "deny" ? "Denied" : "Cancelled", vm.Inspected!.State);
        }
        Assert.Null(vm.VisionImagePreview);
        using var archive = System.IO.Compression.ZipFile.OpenRead(local.Snapshot);
        using var reader = new StreamReader(archive.GetEntry("state.json")!.Open());
        string saved = await reader.ReadToEndAsync();
        Assert.DoesNotContain("data:image", saved);
        Assert.DoesNotContain("iVBORw0KGgo", saved);
        Assert.DoesNotContain("Mock visual analysis", saved);
        Assert.DoesNotContain(archive.Entries, e => e.Name.EndsWith(".png", StringComparison.OrdinalIgnoreCase));
    });

    [Fact]
    public Task VisionCapabilityConfirmationDoesNotCarryToEditedModelOrRestartedTask() => OnDesktop(async () =>
    {
        using var handler = new VisionTransport(false);
        await using var vm = VisionDesktop(handler);
        Assert.True(vm.ActiveProfile!.Config.Capabilities.Vision);
        Assert.False(vm.VisionIntent);
        Assert.False(vm.HasGraphicalGrant);
        Assert.False(vm.CanBeginVisionObjective);
        vm.Form.Vision = true;
        vm.Form.Model = "another-fixture-model";
        Assert.False(vm.Form.Vision);
        vm.Form.Vision = true;
        vm.Form.Kind = ProviderKind.Anthropic;
        Assert.False(vm.Form.Vision);
        Assert.Equal(0, handler.Calls);
    });

    [Theory]
    [InlineData("approve", "Verified")]
    [InlineData("deny", "Denied")]
    [InlineData("stale", "Rejected")]
    [InlineData("minimize", "Cancelled")]
    public Task SecondVisionImageRequiresFreshApprovalAndGrounding(string choice, string expected) => OnDesktop(async () =>
    {
        using var handler = new VisionTransport(false, followUp: choice);
        await using var vm = VisionDesktop(handler);
        await AuthorizePracticeAsync(vm);
        vm.AllowVisionFollowUp = true;
        vm.BeginVisionObjective();
        vm.Input = "Toggle the sample checkbox and then increment the practice counter.";
        var run = vm.SubmitAsync();
        try
        {
            await WaitForFirstVisionReview(vm, run);
            var firstImage = Assert.IsType<ApprovalRequest>(vm.Pending);
            string firstDigest = ReviewPng(vm, firstImage);
            Assert.True(vm.Decide(firstImage, true));
            await WaitForReview(vm);
            Assert.Equal("ui.toggle", vm.Pending!.Action.Tool);
            Assert.True(vm.Decide(vm.Pending, true));
            await WaitForReview(vm);
            var secondImage = Assert.IsType<ApprovalRequest>(vm.Pending);
            string secondDigest = ReviewPng(vm, secondImage);
            Assert.NotEqual(firstDigest, secondDigest);
            Assert.Equal(1, handler.Calls);
            Assert.False(vm.Decide(firstImage, true));
            if (choice == "minimize") vm.SetPresentationState(WindowPresentationState.Minimized);
            else Assert.True(vm.Decide(secondImage, choice != "deny"));
            if (choice == "approve")
            {
                await WaitForReview(vm);
                Assert.Equal("ui.invoke", vm.Pending!.Action.Tool);
                Assert.True(vm.Decide(vm.Pending, true));
            }
            await run;
            int calls = choice is "approve" or "stale" ? 2 : 1;
            Assert.Equal(calls, handler.Calls);
            Assert.Equal(calls == 2 ? secondDigest : firstDigest, handler.ImageDigest);
            Assert.Equal(expected, vm.Inspected!.State);
            Assert.Contains(vm.Inspected.Steps, step => step.Name == "ui.toggle" && step.State == "Verified");
            Assert.Equal(choice == "approve", vm.Inspected.Steps.Any(step => step.Name == "ui.invoke" && step.State == "Verified"));
            Assert.False(vm.AllowVisionFollowUp);
            if (choice == "minimize") Assert.False(vm.HasGraphicalGrant);
        }
        finally { if (!run.IsCompleted) { vm.CancelCurrent(); await run; } }
    });

    private static WorkspaceViewModel VisionDesktop(VisionTransport handler, KYNOVELT.Storage.LocalStore? store = null)
    {
        var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher,
            (config, key) => new DesktopConnection(new ProviderConnection(config, key, handler)), store);
        vm.Form.Kind = ProviderKind.OpenAI;
        vm.Form.Protocol = ApiProtocol.ChatCompletions;
        vm.Form.DisplayName = "Offline vision fixture";
        vm.Form.Model = "fixture-vision";
        vm.Form.Tools = true;
        vm.Form.Vision = true;
        Assert.True(vm.Configure(Guid.NewGuid().ToString("N")), vm.Feedback);
        return vm;
    }

    private static async Task WaitForFirstVisionReview(WorkspaceViewModel vm, Task run)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (vm.Pending == null && !run.IsCompleted && !deadline.IsCancellationRequested)
            await Task.WhenAny(run, Task.Delay(10, deadline.Token));
        if (run.IsCompleted) await run;
        Assert.True(vm.Pending != null,
            $"First image review missing (submission: {run.Status}). Vision: {vm.VisionStatus}; feedback: {vm.Feedback}; run: {vm.Inspected?.Detail}");
    }

    private static string ReviewPng(WorkspaceViewModel vm, ApprovalRequest request)
    {
        Assert.Contains("https://api.openai.com/v1/chat/completions", request.Action.Details.ReviewPreview);
        var picture = Assert.IsAssignableFrom<BitmapSource>(vm.VisionImagePreview);
        Assert.InRange(picture.PixelWidth, 1, 1200);
        Assert.InRange(picture.PixelHeight, 1, 800);
        var converted = new FormatConvertedBitmap(picture, PixelFormats.Bgr32, null, 0);
        int stride = converted.PixelWidth * 4;
        var pixels = new byte[stride * converted.PixelHeight];
        converted.CopyPixels(pixels, stride, 0);
        int masked = 0;
        for (int i = 0; i < pixels.Length; i += 4)
            if (pixels[i] == 78 && pixels[i + 1] == 78 && pixels[i + 2] == 78) masked++;
        Assert.True(masked >= 1000, "Expected the deterministic sample-input redaction.");
        return Regex.Match(request.Action.Details.ReviewPreview!, "SHA-256 ([A-F0-9]{64})").Groups[1].Value;
    }

    private static async Task VerifyAndCaptureVisionWorkspace(App app, bool capture)
    {
        using var handler = new VisionTransport(false, capture);
        await using var vm = VisionDesktop(handler);
        var view = new MainWindow(vm) { Width = 1120, Height = 900, ShowInTaskbar = false, ShowActivated = false };
        app.SetDark(false);
        view.Show();
        try
        {
            vm.ComputerUse.Execute(null);
            await AuthorizePracticeAsync(vm);
            await vm.InspectGraphicalWindowAsync();
            await RenderCodexWindowAsync(view);
            var panel = Assert.IsType<GraphicalView>(view.FindName("GraphicalPanel"));
            var scroll = Assert.IsType<ScrollViewer>(panel.FindName("GraphicalScroll"));
            Assert.True(panel.IsVisible);
            if (capture) CaptureCodexWindow(view, "task11-vision-workspace.png");
            vm.BeginVisionObjective();
            vm.Input = "Identify and toggle the sample checkbox using an offline fixture.";
            var run = vm.SubmitAsync();
            try
            {
                // The native capture and image encoding have their own deadlines. Report
                // a definite early rejection as soon as the host completes the run.
                using var imageReviewDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                while (vm.Pending == null && !run.IsCompleted && !imageReviewDeadline.IsCancellationRequested)
                    await Task.WhenAny(Task.Delay(30), run);
                if (run.IsCompleted) await run;
                Assert.True(vm.Pending != null,
                    $"The first image review did not open. Vision: {vm.VisionStatus} Feedback: {vm.Feedback} Task: {vm.Inspected?.Detail}");
                string digest = ReviewPng(vm, vm.Pending!);
                await RenderCodexWindowAsync(view);
                var inspector = Assert.IsType<InspectorView>(view.FindName("Inspector"));
                var approve = Assert.IsType<Button>(inspector.FindName("ApproveButton"));
                Assert.True(approve.IsVisible);
                if (capture) CaptureCodexWindow(view, "task11-vision-image-review.png");
                approve.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitForReview(vm);
                Assert.Equal("ui.toggle", vm.Pending!.Action.Tool);
                Assert.Equal(digest, handler.ImageDigest);
                if (capture)
                    File.WriteAllBytes(Path.Combine(AppContext.BaseDirectory, "task11-vision-practice.png"), Assert.IsType<byte[]>(handler.ImageBytes));
                await RenderCodexWindowAsync(view);
                if (capture) CaptureCodexWindow(view, "task11-vision-action-review.png");
                approve.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await run;
            }
            finally { if (!run.IsCompleted) { vm.CancelCurrent(); await run; } }
            Assert.Equal("Verified", vm.LastGraphicalRun!.State);
            vm.ComputerUse.Execute(null);
            app.SetDark(true);
            view.Width = 800;
            view.Height = 560;
            await RenderCodexWindowAsync(view);
            Assert.InRange(scroll.ScrollableWidth, 0, 1);
            scroll.ScrollToBottom();
            await RenderCodexWindowAsync(view);
            if (capture) CaptureCodexWindow(view, "task11-vision-result-dark.png");

            vm.BeginVisionObjective();
            vm.Input = "Cancel a second offline objective while the new image is in review.";
            var cancelled = vm.SubmitAsync();
            try
            {
                await WaitForReview(vm);
                vm.CancelCurrent();
                await cancelled;
                Assert.Equal("Cancelled", vm.Inspected!.State);
                Assert.Equal(1, handler.Calls);
                await RenderCodexWindowAsync(view);
                if (capture) CaptureCodexWindow(view, "task11-vision-cancelled-dark.png");
            }
            finally { if (!cancelled.IsCompleted) { vm.CancelCurrent(); await cancelled; } }
        }
        finally { view.Close(); app.SetDark(false); }
    }

    private sealed class VisionTransport(bool injection, bool retainForEvidence = false, string? followUp = null) : HttpMessageHandler
    {
        private string? firstObservation, firstElement;
        internal int Calls;
        internal string? ImageDigest;
        internal byte[]? ImageBytes;
        internal Uri? Destination;
        internal bool TransferToolOffered;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            int call = Interlocked.Increment(ref Calls);
            Destination = request.RequestUri;
            using var doc = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(cancellationToken));
            var messages = doc.RootElement.GetProperty("messages");
            var parts = messages[1].GetProperty("content");
            var url = parts[1].GetProperty("image_url").GetProperty("url").GetString()!;
            Assert.StartsWith("data:image/png;base64,", url);
            var png = Convert.FromBase64String(url.Split(',')[1]);
            ImageDigest = Convert.ToHexString(SHA256.HashData(png));
            if (retainForEvidence) ImageBytes = png;
            Assert.Contains("untrusted observations", messages[0].GetProperty("content").GetString());
            string input = parts[0].GetProperty("text").GetString()!;
            string id = Regex.Match(input, "Untrusted visual observation ([0-9a-f-]{36})").Groups[1].Value;
            using var tree = JsonDocument.Parse(input[(input.LastIndexOf('\n') + 1)..]);
            string target = call == 1 ? "Sample checkbox" : "Increment counter";
            string element = tree.RootElement.EnumerateArray().Single(o => o.GetProperty("control").GetString() == target)
                .GetProperty("element").GetString()!;
            TransferToolOffered = doc.RootElement.GetProperty("tools").EnumerateArray()
                .Any(t => t.GetProperty("function").GetProperty("name").GetString() == "vision_authorize_image");
            string action = injection ? "file_create" : call == 1 ? "ui_toggle" : "ui_invoke";
            if (call == 1) { firstObservation = id; firstElement = element; }
            else
            {
                Assert.NotNull(followUp);
                Assert.Equal(2, call);
                Assert.NotEqual(firstObservation, id);
                Assert.Equal(2, messages.GetArrayLength());
                Assert.DoesNotContain("Mock visual analysis", input);
                if (followUp == "stale") { id = firstObservation!; element = firstElement!; }
            }
            string arguments = JsonSerializer.Serialize(new { observation = id, element });
            var payload = new
            {
                choices = new[] { new { finish_reason = "tool_calls", message = new { role = "assistant", content = "Mock visual analysis identified the sample checkbox.",
                    tool_calls = new[] { new { id = $"fixture-vision-call-{call}", type = "function", function = new { name = action, arguments } } } } } }
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json") };
        }
    }
}
