using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using Xunit.Abstractions;

namespace KYNOVELT.Desktop.Tests;

[CollectionDefinition(nameof(DesktopWindowCollection), DisableParallelization = true)]
public sealed class DesktopWindowCollection;

internal enum WpfScenario { IdleStartup, VisualInterfaces, CompanionLifecycle, WorkspaceControls, PrivatePreview }

internal static class WpfTestProcess
{
    private const string Switch = "--wpf-fixture";
    private static string Receipt(WpfScenario scenario) => $"WPF fixture completed: {scenario}";

    [STAThread]
    private static int Main(string[] args)
    {
        if (args is ["--attended-work", .. var attended]) return KYNOVELT.Acceptance.AttendedWindow.Run(attended);
        if (args is not [Switch, var name] || !Enum.TryParse<WpfScenario>(name, out var scenario) || !Enum.IsDefined(scenario) || name != scenario.ToString())
            return 2;
        try
        {
            var app = new App(launchWorkspace: false) { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            foreach (var theme in new[] { "Light", "Controls" })
                app.Resources.MergedDictionaries.Add(new ResourceDictionary
                {
                    Source = new Uri($"/KYNOVELT.Desktop;component/Themes/{theme}.xaml", UriKind.Relative)
                });
            var body = app.Dispatcher.InvokeAsync<Task>(async () =>
            {
                try
                {
                    await (scenario switch
                    {
                        WpfScenario.IdleStartup => RealWorldDesktopAndVisualE2ETests.VerifyIdleStartupAsync(app),
                        WpfScenario.VisualInterfaces => RealWorldDesktopAndVisualE2ETests.VerifyVisualInterfacesAsync(app),
                        WpfScenario.CompanionLifecycle => RealWorldDesktopAndVisualE2ETests.VerifyCompanionLifecycleAsync(app),
                        WpfScenario.WorkspaceControls => WorkspaceTests.VerifyWorkspaceControlsAsync(app),
                        WpfScenario.PrivatePreview => ProjectWorkspaceTests.VerifyPrivatePreviewAsync(),
                        _ => throw new ArgumentOutOfRangeException(nameof(scenario))
                    });
                }
                finally { app.Shutdown(); }
            }, DispatcherPriority.Normal).Task.Unwrap();
            app.Run();
            if (!body.IsCompleted) throw new InvalidOperationException("The STA dispatcher exited before verification completed.");
            body.GetAwaiter().GetResult();
            Console.WriteLine(Receipt(scenario));
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    internal static async Task RunAsync(WpfScenario scenario, int timeoutSeconds, ITestOutputHelper output)
    {
        var dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ??
            Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..", "dotnet.exe"));
        var start = new ProcessStartInfo(dotnet)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList = { typeof(WpfTestProcess).Assembly.Location, Switch, scenario.ToString() }
        };
        start.Environment.Remove("WEBVIEW2_USER_DATA_FOLDER");
        start.Environment.Remove("WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS");
        using var process = Process.Start(start) ?? throw new IOException("Could not launch the WPF fixture.");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        var stdout = process.StandardOutput.ReadToEndAsync(deadline.Token);
        var stderr = process.StandardError.ReadToEndAsync(deadline.Token);
        try
        {
            await Task.WhenAll(process.WaitForExitAsync(deadline.Token), stdout, stderr).WaitAsync(deadline.Token);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            throw new TimeoutException($"{scenario} did not exit within {timeoutSeconds} seconds.");
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
        string transcript = await stdout;
        output.WriteLine(transcript);
        string errors = await stderr;
        if (errors.Length != 0) output.WriteLine(errors);
        Assert.True(process.ExitCode == 0 && transcript.TrimEnd().EndsWith(Receipt(scenario), StringComparison.Ordinal),
            $"{scenario} exited with {process.ExitCode} without a successful verification.\n{errors}\n{transcript}");
    }
}
