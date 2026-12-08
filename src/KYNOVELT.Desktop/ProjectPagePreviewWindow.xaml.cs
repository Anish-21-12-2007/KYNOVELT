using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using Microsoft.Web.WebView2.Core;

namespace KYNOVELT.Desktop;

public partial class ProjectPagePreviewWindow : Window
{
    private readonly WorkspaceViewModel workspace;
    private readonly PreparedEditorPage page;
    private readonly ProjectPageRenderer renderer;
    private readonly CancellationTokenSource lifetime = new();
    private bool closed;

    internal ProjectPagePreviewWindow(WorkspaceViewModel workspace, PreparedEditorPage page)
    {
        this.workspace = workspace;
        this.page = page;
        InitializeComponent();
        DataContext = workspace;
        renderer = new(Browser);
        SourcePath.Text = page.Snapshot.RelativePath;
        DigestText.Text = "Saved file SHA-256: " + page.Snapshot.FileSha256 +
            "\n" + $"Preview SHA-256: {page.Snapshot.PreviewSha256}";
        workspace.PropertyChanged += WorkspaceChanged;
        Loaded += BeginRender;
        Closed += EndRender;
    }

    private async void BeginRender(object sender, RoutedEventArgs args)
    {
        Loaded -= BeginRender;
        Browser.Visibility = Visibility.Visible;
        WaitingText.Visibility = Visibility.Collapsed;
        try
        {
            var evidence = await renderer.RenderAsync(page.Snapshot, page.BrowserData, lifetime.Token);
            if (closed) return;
            RenderStatus.Text = "Rendered · browser read-back matched the snapshot";
            RenderDetails.Text = $"{evidence.Width} × {evidence.Height} viewport · {page.Snapshot.StyleSheets} style sheet(s) · " +
                $"{evidence.LoadedImages}/{evidence.Images} image(s) loaded · {page.Snapshot.Omitted} unsupported item(s) omitted" +
                $"\nTitle: {(evidence.Title.Length != 0 ? evidence.Title : "(none)")} · First H1: {(evidence.Heading.Length != 0 ? evidence.Heading : "(none)")}";
        }
        catch (Exception error) when (error is IOException or COMException or ArgumentException or InvalidOperationException or
            WebView2RuntimeNotFoundException or TimeoutException or OperationCanceledException or JsonException or KeyNotFoundException)
        {
            if (closed) return;
            renderer.Dispose();
            Browser.Visibility = Visibility.Collapsed;
            WaitingText.Visibility = Visibility.Visible;
            RenderStatus.Text = "Render not verified";
            WaitingText.Text = error switch
            {
                WebView2RuntimeNotFoundException => "The Microsoft Edge WebView2 runtime is unavailable. No external browser was opened.",
                TimeoutException => "The private WebView2 browser did not start within 25 seconds. Close this preview and try again.",
                OperationCanceledException => "The preview was stopped or did not render in time.",
                _ => "The local browser could not independently verify this snapshot."
            };
        }
    }

    private void WorkspaceChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (!closed && !workspace.MayRetainPagePreview(page.Workspace)) Close();
    }

    private void ClosePreview(object sender, RoutedEventArgs args) => Close();

    private void EndRender(object? sender, EventArgs args)
    {
        closed = true;
        workspace.PropertyChanged -= WorkspaceChanged;
        lifetime.Cancel();
        renderer.Dispose();
        lifetime.Dispose();
    }
}
