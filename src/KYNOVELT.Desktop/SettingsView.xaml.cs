using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using KYNOVELT.Providers;

namespace KYNOVELT.Desktop;

public sealed class InverseBool : IValueConverter
{
    public object Convert(object value, Type type, object parameter, CultureInfo culture) =>
        type == typeof(Visibility) ? (value is false ? Visibility.Visible : Visibility.Collapsed) : value is false;
    public object ConvertBack(object value, Type type, object parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class SettingsTabMatchConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is int index && parameter is string target && int.TryParse(target, out int expected))
            return index == expected ? Visibility.Visible : Visibility.Collapsed;
        return Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

public partial class SettingsView : UserControl
{
    public SettingsView()
    {
        InitializeComponent();
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is WorkspaceViewModel previous)
                previous.Form.PropertyChanged -= ClearKey;
            if (e.NewValue is WorkspaceViewModel vm)
                vm.Form.PropertyChanged += ClearKey;
            KeyInput.Clear();
        };
        IsVisibleChanged += (_, _) => { if (!IsVisible) KeyInput.Clear(); };
    }
    private WorkspaceViewModel Vm => (WorkspaceViewModel)DataContext;

    private void ChangeOwnerMode(object sender, RoutedEventArgs e)
    {
        var toggle = (CheckBox)sender;
        Vm.SetOwnerOverride(toggle.IsChecked == true, () => MessageBox.Show(Window.GetWindow(this),
            "Enable Full Access and skip app, desktop, file, close and CLI reviews, including high-impact operations? Commands can change files and share data without further confirmation. This preference is saved locally and applies whenever you select Full Access.",
            "Enable Owner Mode?", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes);
        toggle.SetCurrentValue(CheckBox.IsCheckedProperty, Vm.OwnerOverride);
    }

    private void RestartElevated(object sender, RoutedEventArgs e)
    {
        if (!Vm.CanRestartElevated || Environment.ProcessPath is not { } exe ||
            !System.IO.Path.GetFileName(exe).Equals("KYNOVELT.Desktop.exe", StringComparison.OrdinalIgnoreCase) &&
            !System.IO.Path.GetFileName(exe).Equals("KYNOVELT.exe", StringComparison.OrdinalIgnoreCase)) return;
        try
        {
            using var next = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe)
            {
                UseShellExecute = true, Verb = "runas", ArgumentList = { "--restart-from", Environment.ProcessId.ToString() }
            });
            if (next != null) Application.Current.Shutdown();
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            MessageBox.Show(Window.GetWindow(this), ex.NativeErrorCode == 1223 ? "Windows elevation was cancelled." :
                "Windows could not restart KYNOVELT as administrator.");
        }
    }

    private void SelectSettingsTab(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string raw } && int.TryParse(raw, out int index))
            Vm.SettingsTabIndex = index;
    }

    private void ClearKey(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(ProviderForm.Kind) or nameof(ProviderForm.Protocol))) return;
        KeyInput.Clear();
        Vm.ProviderRouteChanged();
    }
    private void Apply(object sender, RoutedEventArgs e)
    {
        try { Vm.Configure(KeyInput.Password); }
        finally { KeyInput.Clear(); }
    }
    private void NewProfile(object sender, RoutedEventArgs e) { KeyInput.Clear(); Vm.NewProfile(); }
    private void Edit(object sender, RoutedEventArgs e) { KeyInput.Clear(); Vm.EditActive(); }
    private async void RefreshModels(object sender, RoutedEventArgs e) => await Vm.RefreshModelsAsync(KeyInput.Password);
    private void SelectModel(object sender, SelectionChangedEventArgs e)
    {
        if (Catalog.SelectedItem is CatalogModel model) Vm.PickModel(model);
    }
    private void ChangeTheme(object sender, RoutedEventArgs e)
    {
        var toggle = (CheckBox)sender;
        if (Vm.SetTheme(toggle.IsChecked == true)) ((App)Application.Current).SetDark(Vm.Dark);
        else toggle.SetCurrentValue(CheckBox.IsCheckedProperty, Vm.Dark);
    }
    private bool Confirm(string title, string prompt) => MessageBox.Show(Window.GetWindow(this), prompt, title,
        MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
    private void RemoveKey(object sender, RoutedEventArgs e)
    {
        if (Confirm("Remove API key?", "Remove the active profile's key from this session and local storage?"))
        { KeyInput.Clear(); Vm.RemoveCredential(); }
    }
    private void DeleteProfile(object sender, RoutedEventArgs e)
    {
        if (Confirm("Delete active profile?", "Delete this profile and its credential from KYNOVELT?"))
        { KeyInput.Clear(); Vm.DeleteProfile(); }
    }
    private void DeleteConversation(object sender, RoutedEventArgs e)
    {
        if (Confirm("Delete conversation?", $"Delete “{Vm.SelectedThread.Title}” and its task records?")) Vm.DeleteHistory(false);
    }
    private async void ConnectChatGpt(object sender, RoutedEventArgs e) => await SignIn(Vm.HasChatGptAccount, Vm.ChatGptSelected?.Status == ChatGptStatus.IdentityOnly);
    private async void AddChatGptAccount(object sender, RoutedEventArgs e) => await SignIn(false, false);
    private async void ReconnectChatGpt(object sender, RoutedEventArgs e) => await SignIn(true, false);
    private async void EnableChatGptPlan(object sender, RoutedEventArgs e) => await SignIn(true, true);
    private async Task SignIn(bool returning, bool consent)
    {
        await Vm.SignInAndDiscoverChatGptAsync(returning, consent,
            WorkspaceViewModel.OpenChatGptBrowser, () =>
            {
                if (MessageBox.Show(Window.GetWindow(this),
                    "Eligible requests using your ChatGPT plan can use your allowance or credits. Review usage in ChatGPT settings.\n\nOpen ChatGPT usage settings in your browser now?",
                    "ChatGPT plan authorized", MessageBoxButton.YesNo, MessageBoxImage.Information, MessageBoxResult.No) == MessageBoxResult.Yes)
                    Vm.OpenChatGptUsage();
            });
    }
    private void CopyConnectionDiagnostics(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(Vm.ChatGptDiagnosticReport); }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            MessageBox.Show(Window.GetWindow(this), "The clipboard is busy. Try copying the connection report again.", "Connection diagnostics");
        }
    }
    private void ManageChatGptUsage(object sender, RoutedEventArgs e) => Vm.OpenChatGptUsage();
    private async void RefreshChatGptModels(object sender, RoutedEventArgs e) => await Vm.RefreshChatGptModelsAsync();
    private async void TestChatGpt(object sender, RoutedEventArgs e) => await Vm.TestChatGptAsync();
    private void UseChatGpt(object sender, RoutedEventArgs e) => Vm.UseChatGpt();
    private async void DisconnectChatGpt(object sender, RoutedEventArgs e)
    {
        if (Confirm("Disconnect ChatGPT?", "End the renewable session and remove local tokens for this registration?"))
            await Vm.DisconnectChatGptAsync(false);
    }
    private async void ForgetChatGpt(object sender, RoutedEventArgs e)
    {
        if (Confirm("Forget local ChatGPT account?", "Delete this registration and its credentials from KYNOVELT on this PC? Manage remote access in ChatGPT settings."))
            await Vm.DisconnectChatGptAsync(true);
    }
    private void ClearHistory(object sender, RoutedEventArgs e)
    {
        if (Confirm("Clear conversation history?", "Delete every local conversation and its task records?")) Vm.DeleteHistory(true);
    }
    private void ClearData(object sender, RoutedEventArgs e)
    {
        if (Confirm("Clear stored app data?", "Delete KYNOVELT's profiles, saved credentials, conversations, task history and preferences on this PC? Files in the recovery journal are retained."))
        {
            KeyInput.Clear();
            if (Vm.ClearLocal()) ((App)Application.Current).SetDark(Vm.Dark);
        }
    }
}
