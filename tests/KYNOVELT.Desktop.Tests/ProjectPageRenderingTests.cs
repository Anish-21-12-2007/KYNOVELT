using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Threading;
using KYNOVELT.Core;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Xunit.Abstractions;

namespace KYNOVELT.Desktop.Tests;

[Collection(nameof(DesktopWindowCollection))]
public sealed partial class ProjectWorkspaceTests(ITestOutputHelper output)
{
    [Fact]
    public Task SavedSitePreviewRendersRealDomCssAndImageInPrivateBrowser() =>
        WpfTestProcess.RunAsync(WpfScenario.PrivatePreview, 65, output);

    internal static async Task VerifyPrivatePreviewAsync()
    {
        using var store = new TempStoreFixture();
        using var project = new TempProjectFixture();
        using var loopback = new TcpListener(IPAddress.Loopback, 0);
        loopback.Start();
        string endpoint = "http://127.0.0.1:" + ((IPEndPoint)loopback.LocalEndpoint).Port + "/outside.css";
        project.WriteFile("index.html", $$"""
            <!doctype html><html><head><title>Harbor · field notes</title>
            <link rel="stylesheet" href="style.css">
            <link rel="preconnect" href="{{endpoint}}">
            <style>@import url("{{endpoint}}");</style>
            </head><body>
            <main><p class="eyebrow">KYNOVELT / PROJECT PREVIEW</p><h1>Harbor field notes</h1>
            <p>A saved project page rendered with its local stylesheet.</p>
            <img alt="Local fixture pixel" src="pixel.png" width="12" height="12"></main>
            <script>document.title = 'Script should not run';</script>
            </body></html>
            """);
        project.WriteFile("style.css", """
            body { margin: 0; padding: 48px; background: #12202e; color: #e8f3f7; font: 16px Segoe UI, sans-serif; }
            main { border: 1px solid #3a5f69; border-radius: 18px; padding: 36px; max-width: 610px; background: #182c3d; }
            .eyebrow { font-size: 12px; letter-spacing: .15em; color: #a7c8d1; }
            h1 { color: rgb(94, 224, 196); font-size: 46px; margin: 16px 0 12px; }
            """);
        File.WriteAllBytes(Path.Combine(project.Root, "pixel.png"),
            Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jfWQAAAAASUVORK5CYII="));

        await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, store: store.Open());
        Assert.True(await vm.OpenProjectFolderAsync(project.Root, writable: false));
        vm.Editor.Execute(null);
        var tab = Assert.IsType<EditorTab>(await vm.OpenEditorFileAsync("index.html"));
        Assert.True(vm.CanPreviewEditorPage(tab));
        var prepared = Assert.IsType<PreparedEditorPage>(await vm.PrepareEditorPageAsync(tab));
        Assert.Equal(tab.Original.Sha256, prepared.Snapshot.FileSha256);
        Assert.Equal(2, prepared.Snapshot.StyleSheets);
        Assert.Equal(1, prepared.Snapshot.Images);

        var control = new WebView2();
        var window = new Window { Title = "KYNOVELT synthetic saved page preview", Width = 860, Height = 580,
            ShowInTaskbar = false, ShowActivated = false, Content = control };
        using var renderer = new ProjectPageRenderer(control);
        var rendered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.ContentRendered += (_, _) => rendered.TrySetResult();
        var exited = new TaskCompletionSource<CoreWebView2BrowserProcessExitedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        CoreWebView2Environment? environment = null;
        long browserId = 0;
        void BrowserExited(object? sender, CoreWebView2BrowserProcessExitedEventArgs args) => exited.TrySetResult(args);
        control.CoreWebView2InitializationCompleted += (_, args) =>
        {
            if (!args.IsSuccess) return;
            environment = control.CoreWebView2.Environment;
            browserId = control.CoreWebView2.BrowserProcessId;
            environment.BrowserProcessExited += BrowserExited;
        };
        try
        {
            window.Show();
            await rendered.Task.WaitAsync(TimeSpan.FromSeconds(8));
            Assert.True(control.IsLoaded && control.Handle != IntPtr.Zero, "The private renderer needs a realized HWND.");
            var evidence = await renderer.RenderAsync(prepared.Snapshot, prepared.BrowserData, default);
            Assert.NotNull(environment);
            Assert.Equal(prepared.BrowserData, Path.TrimEndingDirectorySeparator(environment.UserDataFolder), ignoreCase: true);
            Assert.True(control.CoreWebView2.Profile.IsInPrivateModeEnabled);
            Assert.False(control.CoreWebView2.Settings.IsScriptEnabled);
            Assert.False(control.CoreWebView2.Settings.IsWebMessageEnabled);
            Assert.Equal("Harbor · field notes", evidence.Title);
            Assert.Equal("Harbor field notes", evidence.Heading);
            Assert.Equal("rgb(94, 224, 196)", evidence.HeadingColor);
            Assert.Equal(1, evidence.LoadedImages);
            Assert.Equal(1, evidence.Images);
            Assert.False(loopback.Pending());
            Console.WriteLine($"Saved page browser: {control.CoreWebView2.Environment.BrowserVersionString} · {evidence.Width}x{evidence.Height} · verified H1, CSS and local raster.");
            string? captureDirectory = Environment.GetEnvironmentVariable("KYNOVELT_TEST_PAGE_PREVIEW_CAPTURE_DIRECTORY");
            if (!string.IsNullOrWhiteSpace(captureDirectory))
            {
                Directory.CreateDirectory(captureDirectory);
                await using var capture = File.Create(Path.Combine(captureDirectory, "saved-page.png"));
                await control.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, capture);
            }
            vm.EmergencyStop();
            Assert.False(vm.MayRetainPagePreview(prepared.Workspace));
        }
        finally
        {
            renderer.Dispose();
            window.Close();
            if (environment != null)
            {
                try
                {
                    var termination = await exited.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    Assert.Equal(browserId, (long)termination.BrowserProcessId);
                    Assert.Equal(CoreWebView2BrowserProcessExitKind.Normal, termination.BrowserProcessExitKind);
                    Console.WriteLine($"Private browser {browserId}: normal exit and profile released.");
                }
                finally { environment.BrowserProcessExited -= BrowserExited; }
            }
        }
    }
}
