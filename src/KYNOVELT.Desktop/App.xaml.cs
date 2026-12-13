using System.Windows;
using System.Windows.Interop;

namespace KYNOVELT.Desktop;

public partial class App : Application
{
    private readonly bool launchWorkspace;
    private SingleInstanceCoordinator? singleInstance;

    public App() : this(launchWorkspace: true) { }

    internal App(bool launchWorkspace) => this.launchWorkspace = launchWorkspace;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (!launchWorkspace) return;

        if (SingleInstanceCoordinator.IsPracticeProcessArgs(e.Args))
        {
            Guid marker = Guid.ParseExact(e.Args[1], "N");
            ShutdownMode = ShutdownMode.OnMainWindowClose;
            MainWindow = new GraphicalPracticeWindow(marker);
            MainWindow.Show();
            return;
        }

        if (e.Args is ["--restart-from", var previous] && int.TryParse(previous, out var pid) && pid != Environment.ProcessId)
        {
            try
            {
                using var old = System.Diagnostics.Process.GetProcessById(pid);
                if (old.MainModule?.FileName == Environment.ProcessPath) old.WaitForExit(15000);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }

        if (!SingleInstanceCoordinator.TryAcquirePrimary(e.Args, out singleInstance))
        {
            Shutdown(0);
            return;
        }

        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        var vm = KYNOVELT.Desktop.MainWindow.OpenWorkspace(BackgroundServices.Production());
        var window = new KYNOVELT.Desktop.MainWindow(vm);
        MainWindow = window;
        window.Closed += (_, _) => Shutdown();

        if (singleInstance != null)
        {
            singleInstance.ActivationRequested += () =>
                Dispatcher.BeginInvoke(() => window.RestoreFromBackground());
        }

        bool startHidden = e.Args.Contains(RegistryStartupRegistration.TrayLaunchArg, StringComparer.OrdinalIgnoreCase) &&
                           vm.StartHiddenInTray &&
                           vm.TrayAvailable;
        if (startHidden)
        {
            _ = new WindowInteropHelper(window).EnsureHandle();
            window.HideToTray();
        }
        else
        {
            window.Show();
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        singleInstance?.Dispose();
        singleInstance = null;
        base.OnExit(e);
    }

    internal void SetDark(bool dark)
    {
        var dictionaries = Resources.MergedDictionaries;
        var palette = dictionaries.Single(d => d.Contains("Rail"));
        dictionaries[dictionaries.IndexOf(palette)] = new ResourceDictionary
        {
            Source = new Uri($"/KYNOVELT.Desktop;component/Themes/{(dark ? "Dark" : "Light")}.xaml", UriKind.Relative)
        };
        // .NET 10 marks the built-in WPF Fluent theme switch as experimental.
#pragma warning disable WPF0001
        ThemeMode = dark ? ThemeMode.Dark : ThemeMode.Light;
#pragma warning restore WPF0001
    }
}
