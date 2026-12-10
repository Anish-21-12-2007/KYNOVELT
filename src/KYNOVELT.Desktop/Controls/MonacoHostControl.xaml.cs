using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace KYNOVELT.Desktop.Controls;

public partial class MonacoHostControl : UserControl
{
    private WebView2? monacoWebView;
    private bool initializing, webViewReady, disposed, isDiffMode;
    private string pendingPath = "untitled.txt", pendingContent = "", pendingLanguage = "";
    private string pendingOrig = "", pendingMod = "", pendingOrigLabel = "Original", pendingModLabel = "Modified";
    private bool pendingReadOnly = true;

    public MonacoHostControl()
    {
        InitializeComponent();
        Loaded += OnVisibilityOrLoadChanged;
        IsVisibleChanged += (_, _) => OnVisibilityOrLoadChanged(this, EventArgs.Empty);
    }

    public event Action<string, string>? ContentChanged;
    public event Action<string, string>? SaveRequested;

    public bool IsDiffMode
    {
        get => isDiffMode;
        set
        {
            isDiffMode = value;
            UpdateFallbackMode();
        }
    }

    public void OpenFile(string path, string content, string? language = null, bool readOnly = true)
    {
        isDiffMode = false;
        pendingPath = string.IsNullOrWhiteSpace(path) ? "untitled.txt" : path;
        pendingContent = content ?? "";
        pendingLanguage = language ?? "";
        pendingReadOnly = readOnly;

        FallbackEditor.IsReadOnly = readOnly;
        if (FallbackEditor.Text != pendingContent)
            FallbackEditor.Text = pendingContent;
        UpdateFallbackMode();

        if (webViewReady && monacoWebView?.CoreWebView2 != null)
        {
            PostJson(new
            {
                type = "openFile",
                path = pendingPath,
                content = pendingContent,
                language = pendingLanguage,
                readOnly = pendingReadOnly
            });
        }
    }

    public void ShowDiff(string original, string modified, string originalLabel = "Original", string modifiedLabel = "Modified", string? language = null)
    {
        isDiffMode = true;
        pendingOrig = original ?? "";
        pendingMod = modified ?? "";
        pendingOrigLabel = originalLabel;
        pendingModLabel = modifiedLabel;
        pendingLanguage = language ?? "";

        FallbackDiffList.ItemsSource = BuildUnifiedDiffLines(pendingOrig, pendingMod, originalLabel, modifiedLabel);
        UpdateFallbackMode();

        if (webViewReady && monacoWebView?.CoreWebView2 != null)
        {
            PostJson(new
            {
                type = "showDiff",
                original = pendingOrig,
                modified = pendingMod,
                originalLabel = pendingOrigLabel,
                modifiedLabel = pendingModLabel,
                language = pendingLanguage,
                sideBySide = true,
                readOnly = true
            });
        }
    }

    public void ShowRawDiffLines(IEnumerable<string> lines)
    {
        isDiffMode = true;
        var parsed = lines.Select(line =>
        {
            bool added = line.StartsWith('+') && !line.StartsWith("+++", StringComparison.Ordinal);
            bool removed = line.StartsWith('-') && !line.StartsWith("---", StringComparison.Ordinal);
            bool header = line.StartsWith("@@", StringComparison.Ordinal) || line.StartsWith("diff ", StringComparison.Ordinal) ||
                          line.StartsWith("+++", StringComparison.Ordinal) || line.StartsWith("---", StringComparison.Ordinal);
            return new HudDiffLine(added ? "+" : removed ? "-" : " ", line, added, removed, header);
        }).ToList();

        FallbackDiffList.ItemsSource = parsed;
        UpdateFallbackMode();

        if (webViewReady && monacoWebView?.CoreWebView2 != null)
        {
            string orig = string.Join("\n", lines.Where(l => !l.StartsWith('+') || l.StartsWith("+++", StringComparison.Ordinal)));
            string mod = string.Join("\n", lines.Where(l => !l.StartsWith('-') || l.StartsWith("---", StringComparison.Ordinal)));
            PostJson(new
            {
                type = "showDiff",
                original = orig,
                modified = mod,
                originalLabel = "Base",
                modifiedLabel = "Proposed",
                language = "plaintext",
                sideBySide = true,
                readOnly = true
            });
        }
    }

    private void UpdateFallbackMode()
    {
        FallbackEditor.Visibility = isDiffMode ? Visibility.Collapsed : Visibility.Visible;
        FallbackDiffList.Visibility = isDiffMode ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnVisibilityOrLoadChanged(object? sender, EventArgs e)
    {
        if (!webViewReady && !initializing && !disposed && IsLoaded && IsVisible && WebHudEnvironment.HasModule("monaco"))
            _ = InitializeWebViewAsync();
    }

    private async Task InitializeWebViewAsync()
    {
        if (initializing || webViewReady || disposed || !IsVisible) return;
        initializing = true;
        try
        {
            var env = await WebHudEnvironment.GetEnvironmentAsync();
            if (env == null || disposed || !IsVisible) return;

            monacoWebView ??= new WebView2 { DefaultBackgroundColor = System.Drawing.Color.Transparent };
            if (!WebViewContainer.Children.Contains(monacoWebView))
                WebViewContainer.Children.Add(monacoWebView);

            await monacoWebView.EnsureCoreWebView2Async(env);
            if (disposed || monacoWebView.CoreWebView2 == null) return;

            var core = monacoWebView.CoreWebView2;
            if (!WebHudEnvironment.ConfigureLocalHudWebView(core, "monaco")) return;

            core.WebMessageReceived += OnMonacoMessage;
            monacoWebView.Source = new Uri($"https://{WebHudEnvironment.VirtualHost}/monaco/index.html");
        }
        catch
        {
            // Keep AvalonEdit / WPF Diff fallback active
        }
        finally
        {
            initializing = false;
        }
    }

    private void OnMonacoMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (disposed || !WebHudEnvironment.IsModuleDocument(e.Source, "monaco")) return;
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            if (!doc.RootElement.TryGetProperty("type", out var typeProp)) return;
            string? type = typeProp.GetString();
            if (type == "ready")
            {
                webViewReady = true;
                WebViewContainer.Visibility = Visibility.Visible;
                FallbackHost.Visibility = Visibility.Collapsed;
                if (isDiffMode)
                    ShowDiff(pendingOrig, pendingMod, pendingOrigLabel, pendingModLabel, pendingLanguage);
                else
                    OpenFile(pendingPath, pendingContent, pendingLanguage, pendingReadOnly);
            }
            else if (type == "contentChanged")
            {
                string path = doc.RootElement.TryGetProperty("path", out var p) ? p.GetString() ?? "" : "";
                string content = doc.RootElement.TryGetProperty("content", out var c) ? c.GetString() ?? "" : "";
                ContentChanged?.Invoke(path, content);
            }
            else if (type == "saveRequested")
            {
                string path = doc.RootElement.TryGetProperty("path", out var p) ? p.GetString() ?? "" : "";
                string content = doc.RootElement.TryGetProperty("content", out var c) ? c.GetString() ?? "" : "";
                SaveRequested?.Invoke(path, content);
            }
        }
        catch
        {
            // Ignore malformed message
        }
    }

    private void PostJson(object payload)
    {
        if (disposed || monacoWebView?.CoreWebView2 == null) return;
        try
        {
            monacoWebView.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(payload));
        }
        catch
        {
            // Ignore transient disposal
        }
    }

    private static List<HudDiffLine> BuildUnifiedDiffLines(string original, string modified, string origLabel, string modLabel)
    {
        var result = new List<HudDiffLine>
        {
            new("H", $"--- {origLabel}", false, false, true),
            new("H", $"+++ {modLabel}", false, false, true)
        };
        var origLines = original.Replace("\r\n", "\n").Split('\n');
        var modLines = modified.Replace("\r\n", "\n").Split('\n');
        int max = Math.Max(origLines.Length, modLines.Length);
        for (int i = 0; i < max; i++)
        {
            string? o = i < origLines.Length ? origLines[i] : null;
            string? m = i < modLines.Length ? modLines[i] : null;
            if (o == m && o != null)
                result.Add(new(" ", "  " + o, false, false, false));
            else
            {
                if (o != null) result.Add(new("-", "- " + o, false, true, false));
                if (m != null) result.Add(new("+", "+ " + m, true, false, false));
            }
        }
        return result;
    }

    internal void DisposeHost()
    {
        disposed = true;
        try
        {
            if (monacoWebView?.CoreWebView2 != null)
                monacoWebView.CoreWebView2.WebMessageReceived -= OnMonacoMessage;
            monacoWebView?.Dispose();
        }
        catch
        {
            // Ignore teardown race
        }
    }
}
