using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using KYNOVELT.Core;
using KYNOVELT.Providers;
using KYNOVELT.Tools;

namespace KYNOVELT.Desktop.Tests;

public partial class WorkspaceTests
{
    [Fact]
    public Task UnifiedAgent_CreatesRepairsOpensAndVisuallyChecksOneTask() => OnDesktop(async () =>
    {
        using var root = new TerminalFixtureScope();
        using var store = new TerminalFixtureScope();
        foreach (var file in Directory.GetFiles(Path.GetDirectoryName(root.FixtureExePath)!, "ProcessFixture.*"))
            File.Copy(file, Path.Combine(root.WorkspaceRoot, Path.GetFileName(file)));
        int turn = 0, polls = 0;
        string jobId = "";
        Exception? error = null;
        ImageRoute route = default!;
        const string command = "dotnet ProcessFixture.dll --site-preview";
        const string summary = "Created the site, fixed the title, and checked the blue preview.";
        Process? child = null;
        var provider = new AgentFixture((request, _) => FixtureReply(() =>
        {
            foreach (var name in new[] { "fs.write", "fs.patch", "cli.run", "cli.background_start", "desktop.capture_screen", "window.observe" })
                Assert.Contains(request.Tools, t => t.Name == name);
            switch (++turn)
            {
                case 1: return ActionReply("fs.write", new { path = "site/index.html", content = "<h1>Draft</h1>" }, turn);
                case 2: return ActionReply("fs.write", new { path = "site/style.css", content = "body {background:#275297}" }, turn);
                case 3: return ActionReply("fs.write", new { path = "site/app.js", content = "console.log('fixture')" }, turn);
                case 4: return ActionReply("cli.run", new { command, timeoutSeconds = 8 }, turn);
                case 5:
                    var failure = Assert.Single(request.Exchanges.Last().Results);
                    Assert.False(failure.Verified, failure.Data);
                    using (var doc = JsonDocument.Parse(failure.Data!))
                        Assert.Equal(3, doc.RootElement.GetProperty("exitCode").GetInt32());
                    return ActionReply("fs.patch", new { path = "site/index.html", oldText = "Draft", newText = "Ready" }, turn);
                case 6:
                    Assert.Contains("sha256", LastData(request).ToString());
                    return ActionReply("cli.background_start", new { command, timeoutSeconds = 30 }, turn);
                case 7:
                    jobId = LastData(request).GetProperty("jobId").GetString()!;
                    return ActionReply("cli.background_logs", new { jobId }, turn);
                case 8:
                    var stdout = LastData(request).GetProperty("stdout").GetString()!;
                    if (!stdout.Contains("Preview ready ", StringComparison.Ordinal))
                    {
                        Thread.Sleep(200);
                        turn--;
                        return ActionReply("cli.background_logs", new { jobId }, 100 + polls++);
                    }
                    child = Process.GetProcessById(int.Parse(stdout.Trim().Split(' ')[^1]));
                    return ActionReply("desktop.capture_screen", new { }, turn);
                case 9:
                    var png = new AgentPng(Convert.FromBase64String(request.Image!.Consume(route, request)));
                    var preview = new FormatConvertedBitmap(VisionImageEncoder.DecodePreview(png), PixelFormats.Bgr32, null, 0);
                    var pixels = new byte[preview.PixelWidth * preview.PixelHeight * 4];
                    preview.CopyPixels(pixels, preview.PixelWidth * 4, 0);
                    int blue = 0;
                    for (int i = 0; i < pixels.Length; i += 4)
                        if (pixels[i] == 151 && pixels[i + 1] == 82 && pixels[i + 2] == 39) blue++;
                    Assert.True(blue > 1500, "The rendered fixture wasn't in the attached monitor frame.");
                    return ActionReply("cli.background_stop", new { jobId }, turn);
                default:
                    Assert.False(LastData(request).GetProperty("running").GetBoolean());
                    return new AgentReply(summary, []);
            }
        }, e => error = e));
        await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, (_, _) => provider, new KYNOVELT.Storage.LocalStore(store.WorkspaceRoot),
            automaticAppDiscovery: _ => new ApplicationCatalog([]));
        FillProfile(vm, ProviderKind.OpenAI, "Offline unified fixture");
        vm.Form.Model = "gpt-6-luna";
        vm.Form.Tools = vm.Form.Vision = true;
        Assert.True(vm.Configure(Guid.NewGuid().ToString("N")), vm.Feedback);
        route = vm.ActiveProfile!.Config.ImageRoute;
        vm.ComputerUseEnabled = true;
        Assert.True(vm.GrantWorkspace(root.WorkspaceRoot, true));
        Assert.True(vm.SelectMode(PermissionMode.FullAccess, () => true));
        vm.Input = "Scaffold the mini site, then open its local preview and verify the blue canvas.";
        Assert.Empty(await RunObjectiveFixture(vm));
        Assert.True(error == null && turn == 10, error + "\n" + WindowRunSummary(vm));
        Assert.Equal(summary, Assert.Single(vm.SelectedThread.Messages, m => m.IsAssistant).DisplayText);
        Assert.Contains(vm.Inspected!.Steps, s => s.Badge.StartsWith("Patch · index.html", StringComparison.Ordinal));
        Assert.Contains(vm.Inspected.Steps, s => s.Badge.StartsWith("Vision · Captured", StringComparison.Ordinal));
        Assert.Contains(vm.Inspected.Steps, s => s.Badge.Contains("exit 3", StringComparison.Ordinal));
        Assert.NotNull(child);
        Assert.True(child.WaitForExit(3000));
        child.Dispose();
    }, timeoutSeconds: 55);
}
