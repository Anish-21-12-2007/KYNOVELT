using System.IO;
using System.Text;
using System.Text.Json;
using KYNOVELT.Tools;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace KYNOVELT.Desktop;

internal sealed record PageRenderEvidence(string Title, string Heading, int Width, int Height, int LoadedImages, int Images, string HeadingColor);

internal sealed class ProjectPageRenderer(WebView2 browser) : IDisposable
{
    private const string ObserveDom = """
        (() => {
          const heading = document.querySelector('h1');
          return {
            marker: document.querySelector('meta[name="kynovelt-preview"]')?.content,
            ready: document.readyState,
            title: document.title.slice(0, 160),
            heading: (heading?.textContent ?? '').trim().slice(0, 240),
            headingColor: heading ? getComputedStyle(heading).color : '',
            width: innerWidth, height: innerHeight,
            loadedImages: Array.from(document.images).filter(i => i.complete && i.naturalWidth > 0).length,
            images: document.images.length
          };
        })()
        """;

    private bool started, disposed, allowDocument;
    private ulong? navigationId;

    internal async Task<PageRenderEvidence> RenderAsync(ProjectPageSnapshot page, string browserData, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (started) throw new InvalidOperationException("Open a fresh preview to render another snapshot.");
        started = true;
        var options = new CoreWebView2EnvironmentOptions("--disable-background-networking --disable-component-update --no-first-run")
        {
            AreBrowserExtensionsEnabled = false
        };
        CoreWebView2Environment environment;
        using (var startup = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            startup.CancelAfter(TimeSpan.FromSeconds(25));
            try
            {
                environment = await CoreWebView2Environment.CreateAsync(userDataFolder: browserData, options: options).WaitAsync(startup.Token);
                startup.Token.ThrowIfCancellationRequested();
                var controllerOptions = environment.CreateCoreWebView2ControllerOptions();
                controllerOptions.IsInPrivateModeEnabled = true;
                controllerOptions.ProfileName = "KYNOVELTStaticPreview";
                await browser.EnsureCoreWebView2Async(environment, controllerOptions).WaitAsync(startup.Token);
                startup.Token.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException error) when (!token.IsCancellationRequested)
            {
                throw new TimeoutException("The private WebView2 controller did not start within 25 seconds.", error);
            }
        }
        var core = browser.CoreWebView2;
        if (!core.Profile.IsInPrivateModeEnabled)
            throw new InvalidOperationException("The browser did not open a private preview profile.");

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        var ct = limit.Token;
        string documentUri = $"https://kynovelt-preview.invalid/{page.Marker}/index.html";
        bool documentServed = false;
        var completed = new TaskCompletionSource<CoreWebView2NavigationCompletedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        core.Settings.IsScriptEnabled = false;
        core.Settings.IsWebMessageEnabled = false;
        core.Settings.AreHostObjectsAllowed = false;
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.Settings.AreBrowserAcceleratorKeysEnabled = false;
        core.Settings.IsBuiltInErrorPageEnabled = false;
        core.Settings.IsPasswordAutosaveEnabled = false;
        core.Settings.IsGeneralAutofillEnabled = false;
        core.NavigationStarting += (_, args) =>
        {
            if (allowDocument && args.Uri == documentUri)
            {
                allowDocument = false;
                navigationId = args.NavigationId;
            }
            else args.Cancel = true;
        };
        core.NavigationCompleted += (_, args) =>
        {
            if (navigationId == args.NavigationId) completed.TrySetResult(args);
        };
        core.FrameNavigationStarting += (_, args) => args.Cancel = true;
        core.NewWindowRequested += (_, args) => args.Handled = true;
        core.PermissionRequested += (_, args) => args.State = CoreWebView2PermissionState.Deny;
        core.DownloadStarting += (_, args) => { args.Handled = true; args.Cancel = true; };
        core.LaunchingExternalUriScheme += (_, args) => args.Cancel = true;
        core.BasicAuthenticationRequested += (_, args) => args.Cancel = true;
        core.ClientCertificateRequested += (_, args) => { args.Cancel = true; args.Handled = true; };
        core.ProcessFailed += (_, _) => completed.TrySetException(new IOException("The embedded browser was interrupted."));
        foreach (string filter in new[] { "http://*", "https://*", "file://*" })
            core.AddWebResourceRequestedFilter(filter, CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.All);
        core.WebResourceRequested += (_, args) =>
        {
            if (!disposed && !ct.IsCancellationRequested && !documentServed && navigationId.HasValue &&
                args.ResourceContext == CoreWebView2WebResourceContext.Document &&
                args.Request.Uri == documentUri && args.Request.Method == "GET")
            {
                documentServed = true;
                args.Response = environment.CreateWebResourceResponse(new MemoryStream(Encoding.UTF8.GetBytes(page.Html), writable: false),
                    200, "OK", "Content-Type: text/html; charset=utf-8\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff");
            }
            else args.Response = environment.CreateWebResourceResponse(null, 403, "Preview blocked", "Content-Type: text/plain");
        };

        ct.ThrowIfCancellationRequested();
        allowDocument = true;
        core.Navigate(documentUri);
        CoreWebView2NavigationCompletedEventArgs navigation;
        try { navigation = await completed.Task.WaitAsync(ct); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new IOException($"Browser navigation timed out (target admitted: {navigationId.HasValue}, document served: {documentServed}).");
        }
        if (!navigation.IsSuccess || !documentServed)
            throw new IOException("The embedded browser could not render the prepared preview.");
        using var data = JsonDocument.Parse(await core.ExecuteScriptAsync(ObserveDom).WaitAsync(ct));
        var result = data.RootElement;
        if (result.ValueKind != JsonValueKind.Object || result.GetProperty("marker").GetString() != page.Marker ||
            result.GetProperty("ready").GetString() != "complete" || core.Source != documentUri)
            throw new IOException("The browser did not observe the prepared snapshot.");
        int width = result.GetProperty("width").GetInt32();
        int height = result.GetProperty("height").GetInt32();
        if (width <= 0 || height <= 0) throw new IOException("The browser has no rendered viewport.");
        return new(result.GetProperty("title").GetString()!, result.GetProperty("heading").GetString()!, width, height,
            result.GetProperty("loadedImages").GetInt32(), result.GetProperty("images").GetInt32(),
            result.GetProperty("headingColor").GetString()!);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        browser.Dispose();
    }
}
