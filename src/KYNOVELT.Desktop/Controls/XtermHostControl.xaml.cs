using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Web.WebView2.Core;

namespace KYNOVELT.Desktop.Controls;

public partial class XtermHostControl : UserControl
{
    private readonly StringBuilder fallbackBuffer = new();
    private bool initializing, webViewReady, disposed;

    public XtermHostControl()
    {
        InitializeComponent();
        Loaded += OnLoaded;
    }

    public event Action<string>? InputReceived;
    public event Action<int, int>? Resized;

    public static readonly DependencyProperty InputEnabledProperty = DependencyProperty.Register(
        nameof(InputEnabled), typeof(bool), typeof(XtermHostControl),
        new PropertyMetadata(false, (host, _) => ((XtermHostControl)host).UpdateInputState()));

    public bool InputEnabled
    {
        get => (bool)GetValue(InputEnabledProperty);
        set => SetValue(InputEnabledProperty, value);
    }

    private void UpdateInputState()
    {
        if (!InputEnabled) FallbackInput?.Clear();
        if (webViewReady)
            PostJson(new { type = "inputEnabled", enabled = InputEnabled });
    }

    public void WriteOutput(string data)
    {
        if (string.IsNullOrEmpty(data)) return;

        fallbackBuffer.Append(data);
        if (fallbackBuffer.Length > 64_000)
            fallbackBuffer.Remove(0, fallbackBuffer.Length - 48_000);
        FallbackConsole.Text = fallbackBuffer.ToString();
        FallbackConsole.ScrollToEnd();

        if (webViewReady && XtermWebView.CoreWebView2 != null)
            PostJson(new { type = "write", data });
    }

    public void WriteLine(string line)
    {
        WriteOutput((line ?? "") + "\r\n");
    }

    public void Clear()
    {
        fallbackBuffer.Clear();
        FallbackConsole.Clear();
        if (webViewReady && XtermWebView.CoreWebView2 != null)
            PostJson(new { type = "clear" });
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!webViewReady && !initializing && IsVisible && WebHudEnvironment.HasModule("xterm"))
            _ = InitializeWebViewAsync();
    }

    private async Task InitializeWebViewAsync()
    {
        if (initializing || webViewReady || disposed) return;
        initializing = true;
        try
        {
            var env = await WebHudEnvironment.GetEnvironmentAsync();
            if (env == null || disposed) return;
            await XtermWebView.EnsureCoreWebView2Async(env);
            if (disposed || XtermWebView.CoreWebView2 == null) return;

            var core = XtermWebView.CoreWebView2;
            if (!WebHudEnvironment.ConfigureLocalHudWebView(core, "xterm")) return;

            core.WebMessageReceived += OnTerminalMessage;
            XtermWebView.Source = new Uri($"https://{WebHudEnvironment.VirtualHost}/xterm/index.html");
        }
        catch
        {
            // Keep WPF terminal buffer fallback active
        }
        finally
        {
            initializing = false;
        }
    }

    private void OnTerminalMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (disposed || !WebHudEnvironment.IsModuleDocument(e.Source, "xterm")) return;
        try
        {
            string json = e.WebMessageAsJson;
            if (json.Length > 200_000) return;
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("type", out var typeProp)) return;
            string? type = typeProp.GetString();
            if (type == "ready" && !webViewReady)
            {
                webViewReady = true;
                XtermWebView.Visibility = Visibility.Visible;
                FallbackConsole.Visibility = Visibility.Collapsed;
                FallbackInputBar.Visibility = Visibility.Collapsed;
                if (fallbackBuffer.Length > 0)
                    PostJson(new { type = "write", data = fallbackBuffer.ToString() });
                UpdateInputState();
                PostJson(new { type = "fit" });
            }
            else if (InputEnabled && webViewReady && type == "input" && doc.RootElement.TryGetProperty("data", out var dataProp))
            {
                string? data = dataProp.GetString();
                if (data is { Length: > 0 and <= 32_768 })
                    InputReceived?.Invoke(data);
            }
            else if (type == "resize" &&
                     doc.RootElement.TryGetProperty("cols", out var c) &&
                     doc.RootElement.TryGetProperty("rows", out var r))
            {
                Resized?.Invoke(c.GetInt32(), r.GetInt32());
            }
        }
        catch
        {
            // Ignore malformed message
        }
    }

    private void SendFallbackInput(object sender, RoutedEventArgs e) => SubmitFallback();

    private void FallbackInputKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            SubmitFallback();
            e.Handled = true;
        }
    }

    private void SubmitFallback()
    {
        string text = FallbackInput.Text;
        if (!InputEnabled || string.IsNullOrWhiteSpace(text)) return;
        FallbackInput.Clear();
        InputReceived?.Invoke(text + "\r");
    }

    private void PostJson(object payload)
    {
        if (disposed || XtermWebView.CoreWebView2 == null) return;
        try
        {
            XtermWebView.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(payload));
        }
        catch
        {
            // Ignore transient disposal
        }
    }

    internal void DisposeHost()
    {
        disposed = true;
        try
        {
            if (XtermWebView.CoreWebView2 != null)
                XtermWebView.CoreWebView2.WebMessageReceived -= OnTerminalMessage;
            XtermWebView.Dispose();
        }
        catch
        {
            // Ignore teardown race
        }
    }
}
