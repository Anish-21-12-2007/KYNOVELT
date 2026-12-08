using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using KYNOVELT.Tools;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace KYNOVELT.Desktop;

public partial class WebsitePane : UserControl
{
    private WorkspaceViewModel? workspace;
    private AuthorizedWorkspace? scope;
    private string entry = "";
    private bool updatingPageList, loading;
    private int revision;
    private CancellationTokenSource? renderLifetime;
    private ProjectPageRenderer? renderer;
    private WebView2? browser;
    private PreparedEditorPage? prepared;

    internal event Action? LayoutChanged;
    internal bool IsOpen => scope != null;

    public WebsitePane()
    {
        InitializeComponent();
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible && IsOpen) ClosePreview();
        };
    }

    internal async Task OpenAsync(WorkspaceViewModel owner, EditorTab tab)
    {
        if (!owner.CanPreviewEditorPage(tab) || owner.ActiveWorkspace is not { } active) return;
        ClosePreview();
        workspace = owner;
        scope = active;
        entry = tab.RelativePath.Replace('\\', '/');
        workspace.PropertyChanged += WorkspaceChanged;
        SitePath.Text = entry;
        SitePath.ToolTip = entry;
        Visibility = Visibility.Visible;
        LayoutChanged?.Invoke();
        await LoadAsync(entry, tab);
    }

    private async Task LoadAsync(string selected, EditorTab? expected = null)
    {
        if (loading || workspace is not { } owner || scope is not { } active ||
            !owner.MayRetainPagePreview(active) || !owner.CanBrowseWorkspace) return;
        int request = ++revision;
        loading = true;
        UpdateActions();
        DisposeRenderer();
        SetStatus("Checking saved files…", "Muted");
        SiteCounts.Text = RenderedStatus.Text = "";
        Placeholder.Visibility = Visibility.Visible;
        Placeholder.Text = "Preparing saved page…";
        IssuePanel.Visibility = Visibility.Collapsed;
        try
        {
            var result = await owner.PrepareEditorWebsiteAsync(active, entry, selected, expected);
            if (request != revision || !owner.MayRetainPagePreview(active)) return;
            if (result == null)
            {
                SetStatus("Site check unavailable", "Alert");
                Placeholder.Text = string.IsNullOrWhiteSpace(owner.ProjectNotice) ? "Refresh after the project is available." : owner.ProjectNotice;
                return;
            }

            var report = result.Report;
            SetStatus(report.Ready ? "Local references verified" : $"{report.IssueCount} site issue(s)", report.Ready ? "Accent" : "Alert");
            SiteCounts.Text = $"{report.Pages.Count} page(s) · {report.Stylesheets} stylesheet(s) · {report.Images} image(s)" +
                (report.ExternalLinks > 0 ? $" · {report.ExternalLinks} external link(s) unchecked" : "");
            IssueItems.ItemsSource = report.Issues;
            IssuePanel.Visibility = report.IssueCount == 0 ? Visibility.Collapsed : Visibility.Visible;
            IssuePanel.IsExpanded = report.IssueCount != 0;
            IssuePanel.Header = report.IssueCount > report.Issues.Count
                ? $"Findings ({report.Issues.Count} of {report.IssueCount})" : "Findings";
            updatingPageList = true;
            Pages.ItemsSource = report.Pages;
            Pages.SelectedItem = result.SelectedPage;
            updatingPageList = false;
            if (result.Page is not { } page)
            {
                Placeholder.Text = result.RenderNotice ?? "This site has no saved page available to render.";
                return;
            }

            prepared = page;
            var renderToken = new CancellationTokenSource();
            renderLifetime = renderToken;
            var control = new WebView2();
            AutomationProperties.SetName(control, "Rendered saved website");
            browser = control;
            renderer = new(control);
            BrowserHost.Children.Insert(0, control);
            Placeholder.Visibility = Visibility.Collapsed;
            RenderedStatus.Text = "Rendering saved HTML…";
            var observed = await renderer.RenderAsync(page.Snapshot, page.BrowserData, renderToken.Token);
            if (request != revision) return;
            RenderedStatus.Text = $"Browser read-back · {observed.Width} × {observed.Height} · {observed.LoadedImages}/{observed.Images} images" +
                (page.Snapshot.Omitted > 0 ? $" · {page.Snapshot.Omitted} preview omissions" : "");
            RenderedStatus.ToolTip = $"{observed.Title}\n{observed.Heading}\nSaved file SHA-256 {page.Snapshot.FileSha256}";
        }
        catch (Exception error) when (error is IOException or COMException or ArgumentException or InvalidOperationException or
            WebView2RuntimeNotFoundException or OperationCanceledException or JsonException or KeyNotFoundException)
        {
            if (request != revision) return;
            DisposeRenderer();
            Placeholder.Visibility = Visibility.Visible;
            Placeholder.Text = error is WebView2RuntimeNotFoundException
                ? "Microsoft Edge WebView2 Runtime is required." : "The saved page could not be verified in the browser.";
            RenderedStatus.Text = "Render unavailable";
        }
        finally
        {
            if (request == revision)
            {
                loading = false;
                UpdateActions();
            }
        }
    }

    private async void PageChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!updatingPageList && Pages.SelectedItem is string selected)
            await LoadAsync(selected);
    }

    private async void RefreshClicked(object sender, RoutedEventArgs args) => await LoadAsync((Pages.SelectedItem as string) ?? entry);

    private void ExpandClicked(object sender, RoutedEventArgs args)
    {
        if (workspace is not { } owner || prepared is not { } page || Window.GetWindow(this) is not { } window ||
            !owner.MayRetainPagePreview(page.Workspace)) return;
        ClosePreview();
        var preview = new ProjectPagePreviewWindow(owner, page) { Owner = window };
        preview.ShowDialog();
    }

    private void CloseClicked(object sender, RoutedEventArgs args) => ClosePreview();

    private void WorkspaceChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (workspace == null || scope == null) return;
        if (!workspace.MayRetainPagePreview(scope)) ClosePreview();
        else UpdateActions();
    }

    internal void ClosePreview()
    {
        revision++;
        loading = false;
        if (workspace != null) workspace.PropertyChanged -= WorkspaceChanged;
        workspace = null;
        scope = null;
        DisposeRenderer();
        Visibility = Visibility.Collapsed;
        Pages.ItemsSource = null;
        IssueItems.ItemsSource = null;
        LayoutChanged?.Invoke();
    }

    private void DisposeRenderer()
    {
        renderLifetime?.Cancel();
        if (browser != null) BrowserHost.Children.Remove(browser);
        renderer?.Dispose();
        renderLifetime?.Dispose();
        browser = null;
        renderer = null;
        prepared = null;
        renderLifetime = null;
        RenderedStatus.ToolTip = null;
    }

    private void SetStatus(string text, string brush)
    {
        SiteStatus.Text = text;
        SiteStatus.SetResourceReference(TextBlock.ForegroundProperty, brush);
    }

    private void UpdateActions()
    {
        bool available = !loading && workspace?.CanBrowseWorkspace == true;
        Pages.IsEnabled = RefreshButton.IsEnabled = available;
        ExpandButton.IsEnabled = available && prepared != null;
    }
}
