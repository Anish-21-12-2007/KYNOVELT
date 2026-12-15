using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using KYNOVELT.Core;
using KYNOVELT.Desktop.Controls;
using KYNOVELT.Storage;
using KYNOVELT.Tools;

namespace KYNOVELT.Desktop;

public partial class MainWindow : Window
{
    private readonly WorkspaceViewModel vm;
    private bool exiting, disposed;
    private WorkWindow? workWindow;
    private VoiceModeWindow? voiceWindow;
    private ComputerUseBadgeWindow? computerUseBadge;
    private ComputerUseAuraWindow? computerUseAura;

    public MainWindow() : this(null) { }

    internal MainWindow(WorkspaceViewModel? workspace)
    {
        InitializeComponent();
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        Height = Math.Min(Height, SystemParameters.WorkArea.Height);
        vm = workspace ?? OpenWorkspace();
        DataContext = vm;
        if (Application.Current is App app) app.SetDark(vm.Dark);

        vm.RestoreRequested += RestoreFromBackground;
        vm.YieldDesktopRequested += YieldDesktop;
        vm.FloatingWorkRequested += ShowFloatingWork;
        vm.FocusWorkInputRequested += FocusWorkInput;
        vm.VoiceModeWindowRequested += ShowVoiceModeWindow;
        vm.VoiceDraftPlaced += ReturnFromVoiceDraft;
        vm.BrowserNavigateRequested += NavigateWorkbenchBrowser;
        vm.TerminalOutputPosted += OnTerminalOutputPosted;
        vm.PropertyChanged += OnWorkspaceChanged;

        WorkbenchXterm.InputReceived += OnWorkbenchXtermInput;
        WorkbenchXterm.Resized += OnWorkbenchXtermResized;
        if (!string.IsNullOrEmpty(vm.TerminalBufferText))
            WorkbenchXterm.WriteOutput(vm.TerminalBufferText);

        Loaded += (_, _) =>
        {
            SyncWorkBar();
            ApplyResponsiveLayout();
            SyncMonacoHost();
        };
        vm.HideRequested += HideToTray;
        vm.ExitRequested += RequestExplicitExit;
        vm.ChatGptWelcomeRequested += ShowChatGptWelcome;
        StateChanged += OnStateChanged;
        SizeChanged += (_, _) => ApplyResponsiveLayout();
    }

    private double sidebarWidth = 240;

    private void ApplyResponsiveLayout()
    {
        FloatingBarLabel.Visibility = ActualWidth < 1020 ? Visibility.Collapsed : Visibility.Visible;
        // Preserve the user's preference when the secondary pane leaves too little room for chat.
        bool compactSplit = vm.IsWorkbenchOpen && ActualWidth < 1100;
        LeftSidebar.Visibility = compactSplit ? Visibility.Collapsed : Visibility.Visible;
        double target = vm.IsSidebarOpen ? (ActualWidth < 960 ? 196 : 240) : 0;
        if (sidebarWidth != target)
        {
            double previous = LeftSidebar.ActualWidth;
            sidebarWidth = target;
            LeftSidebar.Width = target;
            LeftSidebar.BeginAnimation(WidthProperty, IsLoaded && Motion.Enabled && !vm.IsLiteProfile && WindowState != WindowState.Minimized
                ? new System.Windows.Media.Animation.DoubleAnimation(previous, target, TimeSpan.FromMilliseconds(255))
                    { EasingFunction = target > 0
                        ? new System.Windows.Media.Animation.BackEase { Amplitude = .3, EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
                        : new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseInOut },
                        FillBehavior = System.Windows.Media.Animation.FillBehavior.Stop }
                : null);
        }
        if (vm.IsWorkbenchOpen)
        {
            WorkbenchDock.MaxWidth = Math.Clamp(ActualWidth - (compactSplit ? 0 : target) - 402, 320, 640);
            WorkbenchDock.Width = Math.Max(ActualWidth * 0.42, 320);
        }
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
                    store: store, backgroundServices: services, automaticAppDiscovery: ApplicationCatalog.DiscoverInstalled);
            }
            catch { store.Dispose(); throw; }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var fallback = new WorkspaceViewModel(
                System.Windows.Threading.Dispatcher.CurrentDispatcher,
                backgroundServices: services, automaticAppDiscovery: ApplicationCatalog.DiscoverInstalled);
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
        workWindow?.Hide();
        voiceWindow?.Close();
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

    private bool barAvailable;
    private void OnWorkspaceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is "" or null or nameof(WorkspaceViewModel.WorkBarAvailable) or nameof(WorkspaceViewModel.IsRecording)) SyncWorkBar();
        if (e.PropertyName is "" or null or nameof(WorkspaceViewModel.IsComputerUseAuraActive))
        {
            if (vm.IsComputerUseAuraActive)
            {
                computerUseAura ??= new ComputerUseAuraWindow { DataContext = vm };
                computerUseAura.ShowOnForegroundMonitor();
            }
            else computerUseAura?.FadeOut();
        }
        if (e.PropertyName is "" or null or nameof(WorkspaceViewModel.CanReview) && vm.CanReview) SurfacePendingReview();
        if (e.PropertyName is "" or null or nameof(WorkspaceViewModel.ShowWorkbench) or nameof(WorkspaceViewModel.IsWorkbenchOpen) or nameof(WorkspaceViewModel.IsSidebarOpen) or nameof(WorkspaceViewModel.Page)) ApplyResponsiveLayout();
        if (e.PropertyName is "" or null or nameof(WorkspaceViewModel.SelectedEditorTab) or nameof(WorkspaceViewModel.SelectedProjectChange) or nameof(WorkspaceViewModel.ProjectGitDiffText))
            SyncMonacoHost();
    }

    private void SyncMonacoHost()
    {
        if (disposed || exiting) return;
        if (vm.SelectedEditorTab is { } tab)
        {
            if (tab.Prepared != null)
                WorkbenchMonaco.ShowDiff(tab.Original.Text, tab.Buffer.Text, $"{tab.RelativePath} (Disk)", $"{tab.RelativePath} (Draft)");
            else
                WorkbenchMonaco.OpenFile(tab.RelativePath, tab.Buffer.Text, readOnly: true);
        }
        else if (vm.SelectedProjectChange?.Diff is { UnifiedText.Length: > 0 } diff)
        {
            WorkbenchMonaco.ShowRawDiffLines(diff.UnifiedText.Split('\n').Select(l => l.TrimEnd('\r')));
        }
        else if (!string.IsNullOrWhiteSpace(vm.ProjectGitDiffText))
        {
            WorkbenchMonaco.ShowRawDiffLines(vm.ProjectGitDiffText.Split('\n').Select(l => l.TrimEnd('\r')));
        }
        else if (vm.IsWorkbenchOpen)
        {
            WorkbenchMonaco.OpenFile("untitled.txt", "", readOnly: true);
        }
    }

    private void NavigateWorkbenchBrowser(string url)
    {
        if (disposed || exiting) return;
        vm.SelectedWorkbenchTab = 3;
        if (!vm.ShowWorkbench) vm.ShowWorkbench = true;
        _ = WorkbenchBrowser.NavigateAsync(url);
    }

    private void OnTerminalOutputPosted(string text)
    {
        if (!disposed && !exiting)
            WorkbenchXterm.WriteOutput(text);
    }

    private void OnWorkbenchXtermInput(string data)
    {
        if (!disposed && !exiting && IsActive && WorkbenchXterm.IsVisible)
            _ = vm.SendPtyInputAsync(data);
    }

    private void OnWorkbenchXtermResized(int cols, int rows)
    {
        if (!disposed && !exiting)
            vm.ResizePty(cols, rows);
    }

    private void ClearWorkbenchTerminal(object sender, RoutedEventArgs e)
    {
        vm.TerminalBufferText = "";
        WorkbenchXterm.Clear();
    }

    private void StartWorkbenchShell(object sender, RoutedEventArgs e)
    {
        vm.StartInteractivePtyShell(() => MessageBox.Show(this,
            $"Open PowerShell in {vm.InteractiveShellDirectory}?\n\nCommands you enter run with your Windows permissions. The starting directory does not restrict what the shell can access.",
            "Open interactive PowerShell", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes);
    }

    private void OpenModelMenu(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        var menu = new ContextMenu();
        if (vm.Profiles.Count > 0)
        {
            foreach (var p in vm.Profiles)
            {
                var item = new MenuItem
                {
                    Header = p.Label,
                    IsCheckable = true,
                    IsChecked = ReferenceEquals(p, vm.ActiveProfile),
                    IsEnabled = vm.Editable
                };
                item.Click += (_, _) => vm.ActiveProfile = p;
                menu.Items.Add(item);
            }
            menu.Items.Add(new Separator());
        }
        if (vm.HasChatGptAccount && vm.ChatGptModels.Count > 0)
        {
            var chatGptSub = new MenuItem { Header = "ChatGPT plan models", IsEnabled = vm.Editable };
            foreach (var m in vm.ChatGptModels.Take(12))
            {
                var modelItem = new MenuItem
                {
                    Header = m.DisplayName,
                    IsCheckable = true,
                    IsChecked = ReferenceEquals(m, vm.ChatGptSelectedModel) && vm.UsingChatGpt
                };
                modelItem.Click += (_, _) =>
                {
                    vm.ChatGptSelectedModel = m;
                    vm.UseChatGpt();
                };
                chatGptSub.Items.Add(modelItem);
            }
            menu.Items.Add(chatGptSub);
            menu.Items.Add(new Separator());
        }
        else if (!vm.HasChatGptAccount)
        {
            var signIn = new MenuItem { Header = "Sign in with ChatGPT…", IsEnabled = vm.Editable };
            signIn.Click += (_, _) => { if (vm.QuickContinueChatGptCommand.CanExecute(null)) vm.QuickContinueChatGptCommand.Execute(null); };
            menu.Items.Add(signIn);
        }
        var settingsItem = new MenuItem { Header = "Provider settings…", IsEnabled = vm.Editable };
        settingsItem.Click += (_, _) =>
        {
            vm.SettingsTabIndex = 0;
            vm.Settings.Execute(null);
        };
        menu.Items.Add(settingsItem);
        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void MinimizeToWorkBar(object sender, RoutedEventArgs e)
    {
        if (!vm.CanMinimizeToWorkBar) return;
        if (vm.DesktopCompanionActive && workWindow is { IsVisible: true })
        {
            workWindow.Hide();
            vm.SetDesktopCompanionActive(voiceWindow is { IsVisible: true });
            RestoreFromBackground();
            return;
        }
        EnterDesktopCompanion();
        FocusWorkInput();
    }

    private void OpenModeMenu(object sender, RoutedEventArgs e)
    {
        var b = (Button)sender;
        b.ContextMenu.PlacementTarget = b;
        b.ContextMenu.Placement = PlacementMode.Bottom;
        b.ContextMenu.IsOpen = true;
    }

    internal void SelectMode(object sender, RoutedEventArgs e) =>
        vm.SelectMode(Enum.Parse<PermissionMode>((string)((MenuItem)sender).Tag),
            () => MessageBox.Show(this,
                "Allow routine actions, including opening and closing apps and creating or reading files in user folders you name? Full desktop screenshots, including the taskbar, notifications and other apps, and enabled workspace reads can go to the selected AI provider without another prompt. Developer commands run as your Windows user without a sandbox. File contents and command output can go to the selected provider. Recognized protected windows are masked. High-impact actions require approval.",
                "Activate Full Access?", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes);

    private void ShowVoiceModeWindow()
    {
        if (disposed || exiting) return;
        EnterDesktopCompanion();
        if (voiceWindow == null)
        {
            voiceWindow = new VoiceModeWindow { DataContext = vm, AutoListen = true };
            voiceWindow.TypingRequested += () =>
            {
                ShowFloatingWork();
                FocusWorkInput();
            };
            voiceWindow.Closed += (_, _) =>
            {
                voiceWindow = null;
                if (!exiting && !disposed && workWindow is not { IsVisible: true })
                    vm.SetDesktopCompanionActive(false);
            };
        }
        if (!voiceWindow.IsVisible) voiceWindow.Show();
    }

    private bool YieldDesktop()
    {
        if (!IsLoaded || !IsVisible || disposed || exiting || WindowState == WindowState.Minimized ||
            !vm.WorkBarAvailable || vm.CanReview) return false;
        EnterDesktopCompanion();
        return WindowState == WindowState.Minimized;
    }

    private void EnterDesktopCompanion()
    {
        if (!vm.ComputerUseEnabled && vm.Editable) vm.ComputerUseEnabled = true;
        vm.SetDesktopCompanionActive(true);
        if (!vm.DesktopCompanionActive) return;
        WindowState = WindowState.Minimized;
        ShowFloatingWork();
    }

    private void SyncComputerUseBadge()
    {
        if (!vm.IsRecording && (!vm.DesktopCompanionActive || !vm.WorkBarAvailable))
        {
            computerUseBadge?.Hide();
            return;
        }
        if (computerUseBadge == null)
        {
            computerUseBadge = new ComputerUseBadgeWindow { DataContext = vm };
            computerUseBadge.ToggleRequested += () =>
            {
                if (workWindow is { IsVisible: true } && voiceWindow is not { IsVisible: true })
                    RestoreFromBackground();
                else
                {
                    ShowFloatingWork();
                    FocusWorkInput();
                }
            };
        }
        computerUseBadge.SetRecording(vm.IsRecording);
        if (!computerUseBadge.IsVisible) computerUseBadge.Show();
    }

    private void ReturnFromVoiceDraft()
    {
        voiceWindow?.Close();
        Activate();
    }

    private void SurfacePendingReview()
    {
        if (!IsLoaded || disposed || exiting || !vm.CanReview) return;
        if ((WindowState == WindowState.Minimized || !IsVisible) && vm.WorkBarAvailable)
            ShowFloatingWork();
        if (IsVisible)
        {
            nint hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != 0 && (WindowState == WindowState.Minimized || GetForegroundWindow() != hwnd))
            {
                var info = new FlashInfo { Size = (uint)Marshal.SizeOf<FlashInfo>(), Hwnd = hwnd, Flags = 0x0E, Count = 3, Timeout = 0 };
                FlashWindowEx(ref info);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FlashInfo { public uint Size; public nint Hwnd; public uint Flags, Count, Timeout; }
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool FlashWindowEx(ref FlashInfo info);

    private void SyncWorkBar()
    {
        if (!IsLoaded || disposed || exiting) return;
        SyncComputerUseBadge();
        if (workWindow != null)
        {
            workWindow.Topmost = true;
            if (workWindow.IsVisible) workWindow.ClampToActiveMonitor();
        }
        if (barAvailable == vm.WorkBarAvailable) return;
        barAvailable = vm.WorkBarAvailable;
        if (!barAvailable) workWindow?.Hide();
        else if (WindowState == WindowState.Minimized) ShowFloatingWork();
        if (!barAvailable && !vm.DesktopCompanionActive && WindowState == WindowState.Minimized)
            voiceWindow?.Close();
    }

    private void ShowFloatingWork()
    {
        if (disposed || exiting) return;
        if (!vm.WorkBarAvailable) return;
        if (workWindow == null)
        {
            workWindow = new WorkWindow { DataContext = vm };
            workWindow.IsVisibleChanged += (_, _) =>
            {
                if (!exiting && !disposed && workWindow is { IsVisible: false } && voiceWindow is not { IsVisible: true })
                    vm.SetDesktopCompanionActive(false);
            };
            workWindow.Closed += (_, _) =>
            {
                workWindow = null;
                if (!exiting && !disposed) vm.OnWorkBarHidden();
            };
        }
        workWindow.Topmost = true;
        if (!workWindow.IsVisible) workWindow.Show();
        if (workWindow.WindowState == WindowState.Minimized) workWindow.WindowState = WindowState.Normal;
        workWindow.ClampToActiveMonitor();
    }

    private void FocusWorkInput()
    {
        if (workWindow is { IsVisible: true } bar && bar.Activate()) bar.TaskInput.Focus();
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
        if (WindowState == WindowState.Minimized && vm.WorkBarAvailable) ShowFloatingWork();
        else if (WindowState == WindowState.Normal || WindowState == WindowState.Maximized)
        {
            workWindow?.Hide();
            vm.SetDesktopCompanionActive(voiceWindow is { IsVisible: true });
        }
    }

    private void ReturnToChat(object sender, MouseButtonEventArgs e) { if (vm.Editable) vm.Chat.Execute(null); }

    private void ShowCurrentConversation(object sender, RoutedEventArgs e)
    {
        if (!vm.IsSidebarOpen) vm.ToggleSidebarCommand.Execute(null);
        ThreadList.ScrollIntoView(vm.SelectedThread);
        if (ThreadList.IsEnabled) ThreadList.Focus();
    }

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

        if (!exiting && vm.HasDirtyEditor)
        {
            var discard = MessageBox.Show(this, "Unsaved editor drafts will be lost if you exit. Exit without saving?",
                "Unsaved editor drafts", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (discard != MessageBoxResult.Yes)
            {
                vm.CancelExplicitExitRequest();
                e.Cancel = true;
                return;
            }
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
        vm.YieldDesktopRequested -= YieldDesktop;
        vm.FloatingWorkRequested -= ShowFloatingWork;
        vm.FocusWorkInputRequested -= FocusWorkInput;
        vm.VoiceModeWindowRequested -= ShowVoiceModeWindow;
        vm.VoiceDraftPlaced -= ReturnFromVoiceDraft;
        vm.BrowserNavigateRequested -= NavigateWorkbenchBrowser;
        vm.TerminalOutputPosted -= OnTerminalOutputPosted;
        vm.PropertyChanged -= OnWorkspaceChanged;
        WorkbenchXterm.InputReceived -= OnWorkbenchXtermInput;
        WorkbenchXterm.Resized -= OnWorkbenchXtermResized;
        WorkbenchXterm.DisposeHost();
        WorkbenchMonaco.DisposeHost();
        WorkbenchBrowser.DisposeHost();
        voiceWindow?.Close();
        workWindow?.Close();
        computerUseBadge?.Close();
        computerUseAura?.Close();
        vm.HideRequested -= HideToTray;
        vm.ExitRequested -= RequestExplicitExit;
        vm.ChatGptWelcomeRequested -= ShowChatGptWelcome;
        await vm.DisposeAsync();
        WebHudEnvironment.CleanupCache();
        disposed = true;
        _ = Dispatcher.BeginInvoke(Close);
    }
}
