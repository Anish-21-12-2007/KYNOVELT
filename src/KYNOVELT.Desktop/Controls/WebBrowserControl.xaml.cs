using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace KYNOVELT.Desktop.Controls;

public partial class WebBrowserControl : UserControl
{
    private bool initializing, webViewReady, disposed;
    private string pendingUrl = "";

    public WebBrowserControl()
    {
        InitializeComponent();
    }

    public async Task NavigateAsync(string url)
    {
        if (string.IsNullOrWhiteSpace(url) || disposed) return;
        string trimmed = url.Trim();
        if (!trimmed.Contains("://", StringComparison.Ordinal) && !trimmed.StartsWith("about:", StringComparison.OrdinalIgnoreCase))
            trimmed = "https://" + trimmed;

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            (uri.Scheme is not ("https" or "http" or "about")))
        {
            StatusLabel.Text = "Only http://, https://, or about: URLs are permitted in Live Preview.";
            return;
        }

        UrlInput.Text = uri.AbsoluteUri;
        pendingUrl = uri.AbsoluteUri;

        if (!webViewReady)
            await EnsureInitializedAsync();

        if (webViewReady && BrowserWebView.CoreWebView2 != null && !disposed)
        {
            PlaceholderPanel.Visibility = Visibility.Collapsed;
            BrowserWebView.Visibility = Visibility.Visible;
            BrowserWebView.Source = uri;
        }
    }

    private async Task EnsureInitializedAsync()
    {
        if (initializing || webViewReady || disposed) return;
        initializing = true;
        try
        {
            var env = await WebHudEnvironment.GetEnvironmentAsync();
            if (env == null || disposed) return;
            var profile = env.CreateCoreWebView2ControllerOptions();
            profile.IsInPrivateModeEnabled = true;
            profile.ProfileName = "KYNOVELTManualBrowser";
            await BrowserWebView.EnsureCoreWebView2Async(env, profile);
            if (disposed || BrowserWebView.CoreWebView2 == null) return;

            var core = BrowserWebView.CoreWebView2;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = true;
            core.Settings.IsWebMessageEnabled = false;
            core.Settings.AreHostObjectsAllowed = false;
            core.NewWindowRequested += (_, args) => args.Handled = true;
            core.LaunchingExternalUriScheme += (_, args) => args.Cancel = true;
            core.NavigationStarting += (_, args) =>
            {
                if (!Uri.TryCreate(args.Uri, UriKind.Absolute, out var target) ||
                    target.Scheme is not ("https" or "http" or "about" or "data") ||
                    target.Host.Equals(WebHudEnvironment.VirtualHost, StringComparison.OrdinalIgnoreCase))
                {
                    args.Cancel = true;
                }
            };
            core.SourceChanged += (_, _) =>
            {
                if (BrowserWebView.Source != null)
                    UrlInput.Text = BrowserWebView.Source.AbsoluteUri;
            };
            webViewReady = true;
        }
        catch
        {
            StatusLabel.Text = "WebView2 Runtime unavailable for interactive browser preview.";
        }
        finally
        {
            initializing = false;
        }
    }

    private void NavigateClicked(object sender, RoutedEventArgs e) => _ = NavigateAsync(UrlInput.Text);

    private void UrlKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            _ = NavigateAsync(UrlInput.Text);
            e.Handled = true;
        }
    }

    private void GoBack(object sender, RoutedEventArgs e)
    {
        if (webViewReady && BrowserWebView.CanGoBack) BrowserWebView.GoBack();
    }

    private void GoForward(object sender, RoutedEventArgs e)
    {
        if (webViewReady && BrowserWebView.CanGoForward) BrowserWebView.GoForward();
    }

    private void RefreshPage(object sender, RoutedEventArgs e)
    {
        if (webViewReady) BrowserWebView.Reload();
        else if (!string.IsNullOrWhiteSpace(pendingUrl)) _ = NavigateAsync(pendingUrl);
    }

    private void LoadHudWelcome(object sender, RoutedEventArgs e)
    {
        string target = string.IsNullOrWhiteSpace(UrlInput.Text) || UrlInput.Text == "about:blank"
            ? "http://localhost:3000"
            : UrlInput.Text;
        _ = NavigateAsync(target);
    }

    private void PopoutClicked(object sender, RoutedEventArgs e)
    {
        if (Uri.TryCreate(UrlInput.Text, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http")
        {
            try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); }
            catch { /* Ignore launch errors */ }
        }
    }

    internal void DisposeHost()
    {
        disposed = true;
        try { BrowserWebView.Dispose(); }
        catch { /* Ignore teardown race */ }
    }
}
