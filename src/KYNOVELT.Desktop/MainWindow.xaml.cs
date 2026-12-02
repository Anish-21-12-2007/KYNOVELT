using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using KYNOVELT.Storage;

namespace KYNOVELT.Desktop;

public partial class MainWindow : Window
{
    private readonly WorkspaceViewModel vm;
    private bool exiting, disposed;
    private WorkWindow? workWindow;

    public MainWindow() : this(null) { }

    internal MainWindow(WorkspaceViewModel? workspace)
    {
        InitializeComponent();
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        vm = workspace ?? OpenWorkspace();
        DataContext = vm;
        if (vm.Dark && Application.Current is App app) app.SetDark(true);

        vm.RestoreRequested += RestoreFromBackground;
        vm.FloatingWorkRequested += ShowFloatingWork;
        vm.HideRequested += HideToTray;
        vm.ExitRequested += RequestExplicitExit;
        vm.ChatGptWelcomeRequested += ShowChatGptWelcome;
        StateChanged += OnStateChanged;
        SizeChanged += (_, _) =>
        {
            RailWidth.Width = new GridLength(ActualWidth < 1000 ? 184 : 214);
            Inspector.Width = ActualWidth < 880 ? 213 : ActualWidth < 1000 ? 280 : 310;
        };
    }

    internal static WorkspaceViewModel OpenWorkspace(BackgroundServices? background = null)
    {
        var services = background ?? BackgroundServices.Production();
        try
        {
            var store = !Directory.Exists(LocalStore.DefaultRoot) && Directory.Exists(LocalStore.LegacyRoot)
                ? SingleInstanceCoordinator.WithLegacyInstanceGuard(LocalStore.OpenDefault)
                : LocalStore.OpenDefault();
            try
            {
                if (!store.NeedsReset && services.Startup is RegistryStartupRegistration registration)
                    registration.MigrateLegacy(Environment.ProcessPath, store.State.Behavior ?? ApplicationSettings.Default);
                return new WorkspaceViewModel(System.Windows.Threading.Dispatcher.CurrentDispatcher,
                    store: store, backgroundServices: services);
            }
            catch { store.Dispose(); throw; }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var fallback = new WorkspaceViewModel(
                System.Windows.Threading.Dispatcher.CurrentDispatcher,
                backgroundServices: services);
            fallback.ReportStorageUnavailable();
            return fallback;
        }
    }

    internal void HideToTray()
    {
        if (disposed || exiting) return;
        ShowInTaskbar = false;
        Hide();
        vm.SetPresentationState(WindowPresentationState.HiddenInTray);
    }

    internal void RestoreFromBackground()
    {
        if (disposed || exiting) return;
        ShowInTaskbar = true;
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        vm.SetPresentationState(WindowPresentationState.Foreground);
    }

    private void ShowFloatingWork()
    {
        if (disposed || exiting) return;
        if (workWindow == null)
        {
            workWindow = new WorkWindow { DataContext = vm };
            workWindow.Closed += (_, _) => workWindow = null;
        }
        if (!workWindow.IsVisible) workWindow.Show();
        if (workWindow.WindowState == WindowState.Minimized) workWindow.WindowState = WindowState.Normal;
    }

    private void RequestExplicitExit()
    {
        if (disposed || exiting) return;
        Close();
    }

    private void ShowChatGptWelcome() => MessageBox.Show(
        this,
        "Eligible requests using your ChatGPT plan can use your allowance or credits. Review usage in ChatGPT settings.",
        "ChatGPT plan authorized",
        MessageBoxButton.OK,
        MessageBoxImage.Information);

    private void OnStateChanged(object? sender, EventArgs e)
    {
        if (disposed || exiting || !IsVisible) return;
        vm.SetPresentationState(WindowState == WindowState.Minimized
            ? WindowPresentationState.Minimized
            : WindowPresentationState.Foreground);
    }

    private void ReturnToChat(object sender, MouseButtonEventArgs e) { if (vm.Editable) vm.Chat.Execute(null); }
    private void ThreadKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && vm.Editable) { vm.Chat.Execute(null); e.Handled = true; }
    }
    private void DeleteConversation(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (!vm.Editable || ((Button)sender).DataContext is not ThreadItem target) return;
        if (MessageBox.Show(this, $"Delete “{target.Title}” and its task records from this PC?",
            "Delete conversation?", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes)
            vm.DeleteConversation(target);
    }

    private void OpenRun(object sender, RoutedEventArgs e) { if (((Button)sender).DataContext is RunItem run) vm.ShowRun(run); }

    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (disposed) return;

        if (!vm.ExplicitExitRequested && vm.CloseToTray && vm.CanHideToTray)
        {
            if (!vm.TrayHideExplained)
            {
                var confirmHide = MessageBox.Show(
                    this,
                    "KYNOVELT is configured to stay running in the Windows system tray when closed.\n\n" +
                    "Graphical objectives stop when KYNOVELT is hidden. Other authorized tasks can continue within their budgets and wait for foreground review. Choose Exit KYNOVELT to shut down completely.\n\n" +
                    "Hide KYNOVELT to the system tray?",
                    "Keep KYNOVELT running in the system tray?",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Information,
                    MessageBoxResult.Yes);
                if (confirmHide != MessageBoxResult.Yes)
                {
                    e.Cancel = true;
                    return;
                }
                vm.ConfirmTrayHideExplained();
            }

            e.Cancel = true;
            HideToTray();
            return;
        }

        if (!vm.ExplicitExitRequested && (vm.Busy || vm.CanReview))
        {
            var confirmExit = MessageBox.Show(
                this,
                "An active task or pending approval is open. Exit KYNOVELT and cancel remaining work?",
                "Exit KYNOVELT?",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No);
            if (confirmExit != MessageBoxResult.Yes)
            {
                e.Cancel = true;
                return;
            }
        }

        e.Cancel = true;
        if (exiting) return;
        exiting = true;
        IsEnabled = false;
        vm.RestoreRequested -= RestoreFromBackground;
        vm.FloatingWorkRequested -= ShowFloatingWork;
        workWindow?.Close();
        vm.HideRequested -= HideToTray;
        vm.ExitRequested -= RequestExplicitExit;
        vm.ChatGptWelcomeRequested -= ShowChatGptWelcome;
        await vm.DisposeAsync();
        disposed = true;
        _ = Dispatcher.BeginInvoke(Close);
    }
}
