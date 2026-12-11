using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using KYNOVELT.Core;

namespace KYNOVELT.Tools;

public sealed record BrowserNavigateResult(
    string Url,
    string Title,
    string Engine,
    bool Headless);

public sealed record BrowserInteractiveElement(
    string Tag,
    string Role,
    string Id,
    string Name,
    string Text,
    string Href,
    string ValuePreview,
    string Selector,
    bool Disabled = false,
    string? InputType = null);

public sealed record BrowserInspectResult(
    string Url,
    string Title,
    string ReadyState,
    string SummaryText,
    int ElementCount,
    bool OutputRedacted,
    IReadOnlyList<BrowserInteractiveElement>? InteractiveElements = null,
    IReadOnlyList<string>? ConsoleErrors = null);

public sealed record BrowserActionResult(
    string Action,
    string Target,
    string Url,
    string Title,
    bool Executed,
    bool IndependentlyVerified = false);

public sealed record BrowserScreenshotResult(
    string Url,
    string Title,
    int ByteCount,
    string Sha256,
    byte[] PngBytes);

// Live browser automation backed by Microsoft Edge CDP (and Playwright detection),
// contained in the session Job Object and bound to Emergency Stop.
public sealed class BrowserAutomationService : IEmergencyStop, IDisposable
{
    private readonly object gate = new();
    private readonly ProcessSessionRegistry? registry;
    internal Uri? ApprovedPage { get; }
    public bool AllowSameLoopbackOrigin { get; }
    public bool AllowHttpsNavigation { get; }
    public IReadOnlyList<Uri> ApprovedOrigins { get; }
    public WorkspacePreviewServer? PreviewServer { get; }
    internal bool IsOriginScoped => AllowSameLoopbackOrigin || PreviewServer != null || ApprovedOrigins.Count > 0 || AllowHttpsNavigation;
    internal bool IsScoped => ApprovedPage != null || PreviewServer != null || ApprovedOrigins.Count > 0 || AllowHttpsNavigation;

    private readonly List<string> capturedConsoleErrors = [];
    private SafeJobHandle? ownedJob;
    private LaunchedProcess? edgeProcess;
    private string? profileDirectory;
    private ClientWebSocket? cdpSocket;
    private int cdpMessageId;
    private int debugPort;
    private bool headlessMode = true;
    private bool emergencyStopped;
    private bool disposed;

    public BrowserAutomationService(
        ProcessSessionRegistry? registry = null,
        Uri? approvedPage = null,
        bool allowSameLoopbackOrigin = false,
        bool allowHttpsNavigation = false,
        IEnumerable<Uri>? approvedOrigins = null,
        WorkspacePreviewServer? previewServer = null)
    {
        this.registry = registry;
        ApprovedPage = approvedPage == null ? null : ValidateLocalWorkPage(approvedPage.AbsoluteUri);
        AllowSameLoopbackOrigin = allowSameLoopbackOrigin;
        AllowHttpsNavigation = allowHttpsNavigation;
        PreviewServer = previewServer;

        var normalizedOrigins = new List<Uri>();
        if (approvedOrigins != null)
        {
            foreach (var origin in approvedOrigins)
            {
                if (origin == null) continue;
                var valid = ValidateBrowserUri(origin.AbsoluteUri);
                normalizedOrigins.Add(new Uri(valid.GetLeftPart(UriPartial.Authority) + "/", UriKind.Absolute));
            }
        }
        ApprovedOrigins = normalizedOrigins.AsReadOnly();
    }

    public string? EdgeExecutablePath => DiscoverEdgeExecutable();
    public bool IsPlaywrightAvailable => DetectPlaywrightCli();
    public bool IsConnected => cdpSocket is { State: WebSocketState.Open };
    public bool IsEmergencyStopped { get { lock (gate) return emergencyStopped; } }
    public byte[]? LatestScreenshotPng { get; private set; }
    public string? CurrentUrl { get; private set; }
    public string? CurrentTitle { get; private set; }
    public IReadOnlyList<string> ConsoleErrors { get { lock (gate) return capturedConsoleErrors.ToArray(); } }

    public event Action? StateChanged;

    public static string? DiscoverEdgeExecutable()
    {
        foreach (string candidate in new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft", "Edge", "Application", "msedge.exe")
        })
        {
            try
            {
                if (File.Exists(candidate))
                    return CommandCatalog.PinExecutable(candidate).Path;
            }
            catch { }
        }
        return null;
    }

    public static bool DetectPlaywrightCli()
    {
        try
        {
            string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string globalPw = Path.Combine(roaming, "npm", "node_modules", "playwright");
            if (Directory.Exists(globalPw)) return true;
        }
        catch { }
        return false;
    }

    public static Uri ValidateBrowserUri(string rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
            throw new RejectedRequest("A target URL is required.");
        if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri))
            throw new RejectedRequest("Invalid URL.");
        if (uri.Scheme is not ("https" or "http"))
            throw new RejectedRequest("Only http and https URLs are permitted in BrowserAutomation.");
        if (uri.UserInfo.Length != 0)
            throw new RejectedRequest("Embedded credentials in URLs are not permitted.");
        if (uri.Scheme == "http" && !uri.IsLoopback)
            throw new RejectedRequest("Plain http URLs are restricted to loopback (localhost / 127.0.0.1); use https for remote hosts.");
        if (uri.Host.Equals("169.254.169.254", StringComparison.OrdinalIgnoreCase) ||
            uri.Host.StartsWith("169.254.", StringComparison.Ordinal))
            throw new RejectedRequest("Cloud metadata and link-local endpoints are blocked.");
        return uri;
    }

    public static Uri ValidateLocalWorkPage(string rawUrl)
    {
        var uri = ValidateBrowserUri(rawUrl);
        if (!uri.IsLoopback || uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.AbsoluteUri.Length > 320)
            throw new RejectedRequest("Work browser access requires one local development page URL without a query or fragment.");
        return uri;
    }

    public static bool IsSameLoopbackOrigin(Uri origin, Uri candidate)
    {
        ArgumentNullException.ThrowIfNull(origin);
        ArgumentNullException.ThrowIfNull(candidate);
        return origin.Scheme == Uri.UriSchemeHttp &&
            candidate.Scheme == Uri.UriSchemeHttp &&
            origin.IsLoopback &&
            candidate.IsLoopback &&
            origin.UserInfo.Length == 0 &&
            candidate.UserInfo.Length == 0 &&
            string.Equals(origin.Host, candidate.Host, StringComparison.OrdinalIgnoreCase) &&
            origin.Port == candidate.Port;
    }

    public static bool IsSameHttpsOrigin(Uri origin, Uri candidate)
    {
        ArgumentNullException.ThrowIfNull(origin);
        ArgumentNullException.ThrowIfNull(candidate);
        return origin.Scheme == Uri.UriSchemeHttps &&
            candidate.Scheme == Uri.UriSchemeHttps &&
            origin.UserInfo.Length == 0 &&
            candidate.UserInfo.Length == 0 &&
            string.Equals(origin.Host, candidate.Host, StringComparison.OrdinalIgnoreCase) &&
            origin.Port == candidate.Port;
    }

    internal Uri ResolveNavigationUri(string? rawOrRelativeUrl)
    {
        Uri? anchor = ApprovedPage ?? PreviewServer?.BaseUri ?? ApprovedOrigins.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(rawOrRelativeUrl))
        {
            return anchor ?? throw new RejectedRequest("A target URL is required.");
        }

        string trimmed = rawOrRelativeUrl.Trim();
        if (PreviewServer?.BaseUri is { } preview && anchor != null && IsSameLoopbackOrigin(preview, anchor) &&
            trimmed.StartsWith('/') && !trimmed.StartsWith("//", StringComparison.Ordinal) && !trimmed.StartsWith(preview.AbsolutePath, StringComparison.Ordinal))
            return PreviewServer.GetUri(trimmed);
        if (anchor != null && !trimmed.Contains("://", StringComparison.Ordinal) &&
            !trimmed.StartsWith("file:", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.StartsWith("data:", StringComparison.OrdinalIgnoreCase) &&
            Uri.TryCreate(anchor, trimmed, out var relative))
        {
            return ValidateBrowserUri(relative.AbsoluteUri);
        }

        return ValidateBrowserUri(trimmed);
    }

    internal void DemandApprovedPage(Uri page)
    {
        _ = ValidateBrowserUri(page.AbsoluteUri);

        if (!IsScoped)
            return;

        if (PreviewServer?.BaseUri is { } serverBase && IsSameLoopbackOrigin(serverBase, page))
        {
            if (page.AbsolutePath.StartsWith(serverBase.AbsolutePath, StringComparison.Ordinal)) return;
            throw new RejectedRequest("Navigation is outside this preview session.", FailureKind.ScopeOrPermission);
        }

        foreach (var origin in ApprovedOrigins)
        {
            if ((origin.Scheme == Uri.UriSchemeHttp && IsSameLoopbackOrigin(origin, page)) ||
                (origin.Scheme == Uri.UriSchemeHttps && IsSameHttpsOrigin(origin, page)))
            {
                return;
            }
        }

        if (AllowHttpsNavigation && page.Scheme == Uri.UriSchemeHttps)
            return;

        if (ApprovedPage != null)
        {
            if (AllowSameLoopbackOrigin && IsSameLoopbackOrigin(ApprovedPage, page))
                return;
            if (!AllowSameLoopbackOrigin && string.Equals(ApprovedPage.AbsoluteUri, page.AbsoluteUri, StringComparison.Ordinal))
                return;
        }

        throw new RejectedRequest("This page is outside the browser grant.", FailureKind.ScopeOrPermission);
    }

    public async Task<BrowserNavigateResult> NavigateAsync(string url, bool headless = true, CancellationToken cancellation = default)
    {
        var uri = ResolveNavigationUri(url);
        DemandApprovedPage(uri);
        await EnsureConnectedAsync(headless, cancellation).ConfigureAwait(false);
        lock (gate) capturedConsoleErrors.Clear();

        await SendCdpAsync("Page.enable", new { }, cancellation).ConfigureAwait(false);
        await SendCdpAsync("Runtime.enable", new { }, cancellation).ConfigureAwait(false);
        await SendCdpAsync("Log.enable", new { }, cancellation).ConfigureAwait(false);
        await SendCdpAsync("Page.addScriptToEvaluateOnNewDocument", new { source = ErrorCaptureBootstrapScript }, cancellation).ConfigureAwait(false);
        var navigation = await SendCdpAsync("Page.navigate", new { url = uri.AbsoluteUri }, cancellation).ConfigureAwait(false);
        if (navigation.TryGetProperty("errorText", out var error) && error.ValueKind == JsonValueKind.String)
            throw new RejectedRequest("The managed browser did not load the requested page.", FailureKind.Execution);

        // Wait briefly for initial DOM completion.
        for (int i = 0; i < 20; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            var ready = await EvaluateStringAsync("document.readyState", cancellation).ConfigureAwait(false);
            if (ready is "interactive" or "complete") break;
            await Task.Delay(150, cancellation).ConfigureAwait(false);
        }

        string? currentUrl = await EvaluateStringAsync("window.location.href", cancellation).ConfigureAwait(false);
        if (!Uri.TryCreate(currentUrl, UriKind.Absolute, out var observed))
            throw new RejectedRequest("The browser did not independently observe the requested page.", FailureKind.Verification);
        DemandApprovedPage(observed);
        if (ApprovedPage != null && !AllowSameLoopbackOrigin && !string.Equals(observed.AbsoluteUri, uri.AbsoluteUri, StringComparison.Ordinal))
            throw new RejectedRequest("The browser did not independently observe the requested page.", FailureKind.Verification);
        string title = await EvaluateStringAsync("document.title", cancellation).ConfigureAwait(false) ?? "";
        CurrentUrl = currentUrl;
        var (safeTitle, _) = ProcessExecutionService.ScrubOutput(title);
        CurrentTitle = safeTitle;
        StateChanged?.Invoke();
        return new BrowserNavigateResult(observed.AbsoluteUri, safeTitle, "Edge CDP", headlessMode);
    }

    private const string ErrorCaptureBootstrapScript = """
        (() => {
          if (window.__kynoveltErrorHookInstalled) return;
          window.__kynoveltErrorHookInstalled = true;
          window.__kynoveltErrors = [];
          const push = (msg) => {
            try {
              const s = String(msg || '').replace(/\s+/g, ' ').trim().slice(0, 400);
              if (s && window.__kynoveltErrors.length < 32 && !window.__kynoveltErrors.includes(s)) {
                window.__kynoveltErrors.push(s);
              }
            } catch {}
          };
          window.addEventListener('error', (ev) => {
            const loc = ev && ev.filename ? ` (${ev.filename}:${ev.lineno || 0})` : '';
            push(`Uncaught error: ${(ev && ev.message) || 'Script error'}${loc}`);
          });
          window.addEventListener('unhandledrejection', (ev) => {
            const r = ev && ev.reason;
            push(`Unhandled rejection: ${r && r.message ? r.message : String(r || 'unknown')}`);
          });
          const origError = console.error;
          console.error = function(...args) {
            try {
              push('console.error: ' + args.map(a => typeof a === 'object' ? (a && a.message ? a.message : JSON.stringify(a)) : String(a)).join(' '));
            } catch {}
            return origError ? origError.apply(this, args) : undefined;
          };
        })();
        """;

    public async Task<BrowserInspectResult> InspectAsync(string? selector = null, int maxChars = 4000, CancellationToken cancellation = default)
    {
        EnsureActiveSession();
        maxChars = Math.Clamp(maxChars, 128, 16384);
        string script = BuildInspectScript(selector, maxChars);

        string raw = await EvaluateStringAsync(script, cancellation).ConfigureAwait(false)
            ?? throw new RejectedRequest("Failed to inspect live browser DOM.");
        var parsed = ParseInspectPayload(raw);
        if (!Uri.TryCreate(parsed.Url, UriKind.Absolute, out var observed))
            throw new RejectedRequest("No live page was observed.", FailureKind.Verification);
        DemandApprovedPage(observed);

        // Merge CDP-captured console/runtime errors with DOM-captured errors.
        var mergedErrors = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        lock (gate)
        {
            foreach (string err in capturedConsoleErrors)
            {
                if (mergedErrors.Count >= 32) break;
                if (seen.Add(err)) mergedErrors.Add(err);
            }
        }
        if (parsed.ConsoleErrors != null)
        {
            foreach (string err in parsed.ConsoleErrors)
            {
                if (mergedErrors.Count >= 32) break;
                if (seen.Add(err)) mergedErrors.Add(err);
            }
        }

        var result = parsed with
        {
            ConsoleErrors = mergedErrors.AsReadOnly()
        };

        CurrentUrl = result.Url;
        CurrentTitle = result.Title;
        StateChanged?.Invoke();

        return result;
    }

    internal static string BuildInspectScript(string? selector, int maxChars, int maxElements = 32)
    {
        maxChars = Math.Clamp(maxChars, 128, 16384);
        maxElements = Math.Clamp(maxElements, 1, 64);
        string selectorJson = JsonSerializer.Serialize(selector ?? "");

        return $$"""
            (() => {
              const sel = {{selectorJson}};
              const root = sel ? document.querySelector(sel) : (document.body || document.documentElement);
              const text = root ? (root.innerText || root.textContent || '') : '';
              const count = sel ? document.querySelectorAll(sel).length : document.querySelectorAll('*').length;
              const isVisible = (el) => {
                if (!el || el.nodeType !== 1) return false;
                if (el.tagName === 'INPUT' && (el.type || '').toLowerCase() === 'hidden') return false;
                const style = window.getComputedStyle ? window.getComputedStyle(el) : null;
                if (style && (style.display === 'none' || style.visibility === 'hidden')) return false;
                return true;
              };
              const esc = (v) => (typeof CSS !== 'undefined' && CSS.escape)
                ? CSS.escape(String(v))
                : String(v).replace(/[^a-zA-Z0-9_-]/g, '\\$&');
              const attrEsc = (v) => String(v).replace(/\\/g, '\\\\').replace(/"/g, '\\"');
              const isUnique = (q) => {
                try { return document.querySelectorAll(q).length === 1; } catch { return false; }
              };
              const buildSelector = (el) => {
                if (el.id) {
                  const byId = '#' + esc(el.id);
                  if (byId.length <= 200 && isUnique(byId)) return byId;
                }
                const tag = (el.tagName || 'div').toLowerCase();
                for (const attr of ['name', 'data-testid', 'data-test', 'aria-label', 'placeholder', 'type']) {
                  const val = el.getAttribute(attr);
                  if (val && val.length <= 80) {
                    const cand = `${tag}[${attr}="${attrEsc(val)}"]`;
                    if (cand.length <= 200 && isUnique(cand)) return cand;
                  }
                }
                const parts = [];
                let cur = el;
                for (let depth = 0; cur && cur.nodeType === 1 && cur.tagName !== 'HTML' && depth < 4; depth++) {
                  if (cur.id) {
                    const idPart = '#' + esc(cur.id);
                    if (isUnique(idPart)) {
                      parts.unshift(idPart);
                      break;
                    }
                  }
                  const curTag = (cur.tagName || 'div').toLowerCase();
                  let seg = curTag;
                  if (cur.parentElement) {
                    const sameTag = Array.from(cur.parentElement.children).filter(c => c.tagName === cur.tagName);
                    if (sameTag.length > 1) {
                      seg += `:nth-of-type(${sameTag.indexOf(cur) + 1})`;
                    }
                  }
                  parts.unshift(seg);
                  const joined = parts.join(' > ');
                  if (joined.length <= 200 && isUnique(joined)) return joined;
                  cur = cur.parentElement;
                }
                const finalSel = parts.join(' > ').slice(0, 200);
                return finalSel || tag;
              };
              const interactiveQuery = 'a[href], button, input, select, textarea, [role="button"], [role="link"], [role="textbox"], [role="combobox"], [role="menuitem"], [role="tab"], [role="checkbox"], [role="radio"], [contenteditable="true"], [tabindex]:not([tabindex="-1"])';
              const candidates = [];
              if (root) {
                if (typeof root.matches === 'function' && root.matches(interactiveQuery)) candidates.push(root);
                if (typeof root.querySelectorAll === 'function') {
                  for (const node of root.querySelectorAll(interactiveQuery)) {
                    candidates.push(node);
                    if (candidates.length >= {{maxElements}} * 2) break;
                  }
                }
              }
              const elements = [];
              for (const el of candidates) {
                if (elements.length >= {{maxElements}}) break;
                if (!isVisible(el)) continue;
                const tag = (el.tagName || '').toLowerCase();
                const inputType = tag === 'input' ? ((el.getAttribute('type') || 'text').toLowerCase()) : null;
                const role = el.getAttribute('role') || (
                  tag === 'a' ? 'link' :
                  tag === 'button' ? 'button' :
                  tag === 'select' ? 'combobox' :
                  tag === 'textarea' ? 'textbox' :
                  tag === 'input' ? (inputType || 'textbox') : '');
                let valuePreview = '';
                if (tag === 'input' && inputType !== 'password') {
                  valuePreview = String(el.value || '').slice(0, 80);
                } else if (tag === 'textarea') {
                  valuePreview = String(el.value || '').slice(0, 80);
                } else if (tag === 'select' && el.selectedIndex >= 0 && el.options && el.options[el.selectedIndex]) {
                  const opt = el.options[el.selectedIndex];
                  valuePreview = String(opt.text || opt.value || '').trim().slice(0, 80);
                }
                const rawText = tag === 'input' && inputType === 'password'
                  ? ''
                  : (el.innerText || el.textContent || (tag === 'input' && inputType !== 'password' ? el.value : '') || '');
                elements.push({
                  tag: tag,
                  role: String(role || '').slice(0, 40),
                  id: String(el.id || '').slice(0, 80),
                  name: String(el.getAttribute('name') || el.getAttribute('aria-label') || el.getAttribute('placeholder') || '').slice(0, 80),
                  text: String(rawText).replace(/\s+/g, ' ').trim().slice(0, 120),
                  href: tag === 'a' ? String(el.getAttribute('href') || '').slice(0, 240) : '',
                  valuePreview: valuePreview,
                  selector: buildSelector(el),
                  disabled: Boolean(el.disabled || el.getAttribute('aria-disabled') === 'true'),
                  inputType: inputType
                });
              }
              return JSON.stringify({
                url: window.location.href,
                title: document.title || '',
                readyState: document.readyState || '',
                count: count,
                text: text.slice(0, {{maxChars}}),
                elements: elements,
                consoleErrors: Array.isArray(window.__kynoveltErrors) ? window.__kynoveltErrors.slice(0, 32) : []
              });
            })()
            """;
    }

    internal static BrowserInspectResult ParseInspectPayload(string raw)
    {
        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement;
        string url = root.GetProperty("url").GetString() ?? "";
        string title = root.GetProperty("title").GetString() ?? "";
        string readyState = root.GetProperty("readyState").GetString() ?? "";
        int count = root.GetProperty("count").GetInt32();
        string text = root.GetProperty("text").GetString() ?? "";

        var (scrubbedText, textRedacted) = ProcessExecutionService.ScrubOutput(text);
        var (scrubbedTitle, titleRedacted) = ProcessExecutionService.ScrubOutput(title);
        bool anyRedacted = textRedacted || titleRedacted;

        var interactive = new List<BrowserInteractiveElement>();
        if (root.TryGetProperty("elements", out var elArray) && elArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in elArray.EnumerateArray().Take(64))
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                string tag = BoundStr(item, "tag", 32);
                string role = BoundStr(item, "role", 40);
                var (id, idRed) = ScrubBound(item, "id", 80);
                var (name, nameRed) = ScrubBound(item, "name", 80);
                var (elText, elTextRed) = ScrubBound(item, "text", 120);
                var (href, hrefRed) = ScrubBound(item, "href", 240);
                var (valPreview, valRed) = ScrubBound(item, "valuePreview", 80);
                string selector = BoundStr(item, "selector", 200);
                bool disabled = item.TryGetProperty("disabled", out var disProp) && disProp.ValueKind == JsonValueKind.True;
                string? inputType = item.TryGetProperty("inputType", out var itProp) && itProp.ValueKind == JsonValueKind.String
                    ? Bound(itProp.GetString() ?? "", 32)
                    : null;

                anyRedacted |= idRed || nameRed || elTextRed || hrefRed || valRed;
                interactive.Add(new BrowserInteractiveElement(
                    tag, role, id, name, elText, href, valPreview, selector, disabled, inputType));
            }
        }

        var consoleErrors = new List<string>();
        if (root.TryGetProperty("consoleErrors", out var errArray) && errArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in errArray.EnumerateArray().Take(32))
            {
                if (item.ValueKind != JsonValueKind.String) continue;
                string rawErr = Bound(item.GetString() ?? "", 400);
                if (rawErr.Length == 0) continue;
                var (scrubbedErr, red) = ProcessExecutionService.ScrubOutput(rawErr);
                anyRedacted |= red;
                if (!consoleErrors.Contains(scrubbedErr, StringComparer.Ordinal))
                    consoleErrors.Add(Bound(scrubbedErr, 400));
            }
        }

        return new BrowserInspectResult(
            url,
            scrubbedTitle,
            readyState,
            scrubbedText,
            count,
            anyRedacted,
            interactive.AsReadOnly(),
            consoleErrors.AsReadOnly());

        static string Bound(string value, int max) =>
            value.Length <= max ? value : value[..max];

        static string BoundStr(JsonElement obj, string prop, int max) =>
            obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String
                ? Bound(el.GetString() ?? "", max)
                : "";

        static (string Value, bool Redacted) ScrubBound(JsonElement obj, string prop, int max)
        {
            string rawVal = BoundStr(obj, prop, max);
            if (rawVal.Length == 0) return ("", false);
            var (scrubbed, red) = ProcessExecutionService.ScrubOutput(rawVal);
            return (Bound(scrubbed, max), red);
        }
    }

    public async Task<BrowserActionResult> ActAsync(
        string action,
        string? selector = null,
        string? text = null,
        int deltaY = 0,
        CancellationToken cancellation = default,
        BrowserInteractiveElement? observedElement = null,
        string? expectedText = null)
    {
        EnsureActiveSession();
        string normalized = (action ?? "").Trim().ToLowerInvariant();
        string script = BuildActionScript(normalized, selector, text, deltaY);
        string? before = null;
        if (IsScoped)
        {
            if (normalized != "scroll" && observedElement == null)
                throw new RejectedRequest("Observe this control before requesting an action.");
            if (normalized is "click" or "press_enter" && string.IsNullOrWhiteSpace(expectedText))
                throw new RejectedRequest("Specify the new visible text that will verify this action.");
            before = await ReadScopedActionStateAsync(normalized, selector, expectedText, cancellation).ConfigureAwait(false);
            if (before == null)
                throw new RejectedRequest("The reviewed page or control changed.", FailureKind.ScopeOrPermission);
            if (normalized is "click" or "press_enter" && before == "true")
                throw new RejectedRequest("Expected text is already visible. Specify a new effect.", FailureKind.Verification);
            if (observedElement != null)
                script = GuardObservedElement(script, observedElement, normalized, IsOriginScoped);
        }

        string outcome = await EvaluateStringAsync(script, cancellation).ConfigureAwait(false) ?? "FAILED";
        if (outcome == "MISSING")
            throw new RejectedRequest($"Selector '{selector}' was not found on the current page.");
        if (outcome == "NOT_SELECT")
            throw new RejectedRequest($"Element '{selector}' is not a <select> dropdown.");
        if (outcome == "OPTION_MISSING")
            throw new RejectedRequest($"Option '{text}' was not found in <select> '{selector}'.");
        if (outcome == "STALE")
            throw new RejectedRequest("The reviewed control changed or is unavailable.", FailureKind.ScopeOrPermission);
        if (outcome != "OK" && IsScoped)
            return new BrowserActionResult(normalized, selector ?? "page", CurrentUrl ?? ApprovedPage?.AbsoluteUri ?? "", "", false);
        if (outcome != "OK")
            throw new RejectedRequest("Browser action did not complete.");

        bool verified = false;
        if (IsScoped)
        {
            try
            {
                string? after = await ReadScopedActionStateAsync(normalized, selector, expectedText, cancellation).ConfigureAwait(false);
                verified = normalized switch
                {
                    "type" => after != null && after == text,
                    "select" => after != null && JsonSerializer.Deserialize<string[]>(after)?.Contains(text!, StringComparer.OrdinalIgnoreCase) == true,
                    "click" or "press_enter" => after == "true",
                    "scroll" => after != null && before != after,
                    _ => false
                };
            }
            catch (Exception e) when (e is RejectedRequest or WebSocketException or JsonException or InvalidOperationException) { }
            string observedUrl = await EvaluateStringAsync("window.location.href", cancellation).ConfigureAwait(false) ?? CurrentUrl ?? ApprovedPage?.AbsoluteUri ?? "";
            if (Uri.TryCreate(observedUrl, UriKind.Absolute, out var afterUri))
            {
                DemandApprovedPage(afterUri);
                CurrentUrl = observedUrl;
            }
            string afterTitle = await EvaluateStringAsync("document.title", cancellation).ConfigureAwait(false) ?? CurrentTitle ?? "";
            var (safeAfterTitle, _) = ProcessExecutionService.ScrubOutput(afterTitle);
            CurrentTitle = safeAfterTitle;
            StateChanged?.Invoke();
            return new BrowserActionResult(normalized, selector ?? "page", CurrentUrl ?? ApprovedPage?.AbsoluteUri ?? "", safeAfterTitle, true, verified);
        }

        string url = await EvaluateStringAsync("window.location.href", cancellation).ConfigureAwait(false) ?? CurrentUrl ?? "";
        string rawTitle = await EvaluateStringAsync("document.title", cancellation).ConfigureAwait(false) ?? CurrentTitle ?? "";
        var (title, _) = ProcessExecutionService.ScrubOutput(rawTitle);
        CurrentUrl = url;
        CurrentTitle = title;
        StateChanged?.Invoke();

        string targetLabel = !string.IsNullOrWhiteSpace(selector)
            ? selector!
            : normalized == "scroll" ? $"scroll({deltaY})" : normalized;
        return new BrowserActionResult(normalized, targetLabel, url, title, Executed: true);
    }

    private Task<string?> ReadScopedActionStateAsync(string action, string? selector, string? expectedText, CancellationToken cancellation)
    {
        string sel = JsonSerializer.Serialize(selector ?? "");
        string phrase = JsonSerializer.Serialize(expectedText ?? "");
        string script = action switch
        {
            "type" => $"document.querySelector({sel})?.value ?? null",
            "select" => $"(() => {{ const el = document.querySelector({sel}); const opt = el?.selectedOptions?.[0]; return opt ? JSON.stringify([opt.value, opt.text.trim()]) : null; }})()",
            "click" or "press_enter" => $"document.body?.innerText.includes({phrase}) ?? false",
            "scroll" => "window.scrollY",
            _ => "null"
        };
        return EvaluateStringAsync(script, cancellation);
    }

    private static string GuardObservedElement(string script, BrowserInteractiveElement observed, string action, bool allowSameOrigin)
    {
        string selector = JsonSerializer.Serialize(observed.Selector);
        string tag = JsonSerializer.Serialize(observed.Tag);
        string inputType = JsonSerializer.Serialize(observed.InputType ?? "");
        string role = JsonSerializer.Serialize(observed.Role);
        string caption = JsonSerializer.Serialize(observed.Text);
        bool matchCaption = observed.Text.Length is > 0 and < 120 && observed.Tag is not ("input" or "textarea" or "select");
        string compareCaption = matchCaption && action is ("click" or "press_enter")
            ? $"if ((el.innerText || el.getAttribute('aria-label') || '').trim() !== {caption}) return 'STALE';"
            : "";
        string protectTyping = action == "type"
            ? "if (!(el.tagName === 'TEXTAREA' || (el.tagName === 'INPUT' && ['text','search','email','url','tel','number'].includes(el.type))) || el.readOnly) return 'STALE';"
            : "";
        string linkGuard = allowSameOrigin
            ? "if (link && new URL(link.href, window.location.href).origin !== window.location.origin) return 'STALE';"
            : "if (link && link.href !== window.location.href) return 'STALE';";
        string formGuard = allowSameOrigin
            ? "if (el.form && new URL(el.formAction || el.form.action || window.location.href, window.location.href).origin !== window.location.origin) return 'STALE';"
            : "if (el.form && (el.formAction || el.form.action || window.location.href) !== window.location.href) return 'STALE';";
        return $$"""
            (() => {
              const matches = document.querySelectorAll({{selector}});
              const el = matches.length === 1 ? matches[0] : null;
              if (!el || el.tagName.toLowerCase() !== {{tag}} || el.disabled || el.getClientRects().length === 0 ||
                  el.type === 'password' || /password|one-time-code|cc-number|cc-csc|token|secret/i.test([el.name,el.id,el.autocomplete].join(' '))) return 'STALE';
              if (el.tagName === 'INPUT' && el.type !== {{inputType}}) return 'STALE';
              const link = el.closest('a[href]');
              {{linkGuard}}
              {{formGuard}}
              if ((el.getAttribute('role') || '') && el.getAttribute('role') !== {{role}}) return 'STALE';
              {{compareCaption}}
              {{protectTyping}}
              return ({{script}});
            })()
            """;
    }

    internal static string BuildActionScript(string normalized, string? selector, string? text, int deltaY)
    {
        string selJson = JsonSerializer.Serialize(selector ?? "");
        string textJson = JsonSerializer.Serialize(text ?? "");

        return normalized switch
        {
            "click" when !string.IsNullOrWhiteSpace(selector) => $$"""
                (() => {
                  const el = document.querySelector({{selJson}});
                  if (!el) return 'MISSING';
                  el.scrollIntoView({ block: 'center' });
                  el.click();
                  return 'OK';
                })()
                """,
            "type" when !string.IsNullOrWhiteSpace(selector) => $$"""
                (() => {
                  const el = document.querySelector({{selJson}});
                  if (!el) return 'MISSING';
                  el.focus();
                  if ('value' in el) {
                    el.value = {{textJson}};
                    el.dispatchEvent(new Event('input', { bubbles: true }));
                    el.dispatchEvent(new Event('change', { bubbles: true }));
                  } else {
                    el.textContent = {{textJson}};
                  }
                  return 'OK';
                })()
                """,
            "press_enter" => $$"""
                (() => {
                  const sel = {{selJson}};
                  const el = sel ? document.querySelector(sel) : (document.activeElement || document.body);
                  if (!el) return 'MISSING';
                  if (typeof el.focus === 'function') el.focus();
                  const opts = { key: 'Enter', code: 'Enter', keyCode: 13, which: 13, bubbles: true, cancelable: true };
                  const notCancelled = el.dispatchEvent(new KeyboardEvent('keydown', opts));
                  el.dispatchEvent(new KeyboardEvent('keypress', opts));
                  el.dispatchEvent(new KeyboardEvent('keyup', opts));
                  if (notCancelled && el.form && typeof el.form.requestSubmit === 'function') {
                    el.form.requestSubmit();
                  } else if (notCancelled && el.tagName === 'BUTTON') {
                    el.click();
                  }
                  return 'OK';
                })()
                """,
            "select" when !string.IsNullOrWhiteSpace(selector) && !string.IsNullOrWhiteSpace(text) => $$"""
                (() => {
                  const el = document.querySelector({{selJson}});
                  if (!el) return 'MISSING';
                  if (el.tagName !== 'SELECT' || !el.options) return 'NOT_SELECT';
                  const wanted = {{textJson}};
                  const wantedLower = wanted.toLowerCase();
                  let matched = null;
                  for (const opt of el.options) {
                    if (opt.value === wanted || (opt.text || '').trim() === wanted) {
                      matched = opt;
                      break;
                    }
                  }
                  if (!matched) {
                    for (const opt of el.options) {
                      if ((opt.value || '').toLowerCase() === wantedLower || (opt.text || '').trim().toLowerCase() === wantedLower) {
                        matched = opt;
                        break;
                      }
                    }
                  }
                  if (!matched) return 'OPTION_MISSING';
                  el.focus();
                  el.value = matched.value;
                  matched.selected = true;
                  el.dispatchEvent(new Event('input', { bubbles: true }));
                  el.dispatchEvent(new Event('change', { bubbles: true }));
                  return 'OK';
                })()
                """,
            "scroll" => $$"""
                (() => {
                  window.scrollBy(0, {{deltaY}});
                  return 'OK';
                })()
                """,
            _ => throw new RejectedRequest("Unsupported browser action or missing selector/value.")
        };
    }

    public async Task<BrowserActionResult> ScrollAsync(
        int deltaX = 0,
        int deltaY = 0,
        string? selector = null,
        CancellationToken cancellation = default)
    {
        EnsureActiveSession();
        if (deltaX is < -2000 or > 2000 || deltaY is < -2000 or > 2000 || (deltaX == 0 && deltaY == 0 && string.IsNullOrWhiteSpace(selector)))
            throw new RejectedRequest("Provide bounded scroll deltas (-2000..2000) or a CSS selector.");

        string current = await EvaluateStringAsync("window.location.href", cancellation).ConfigureAwait(false)
            ?? throw new RejectedRequest("No live page was observed.", FailureKind.Verification);
        if (Uri.TryCreate(current, UriKind.Absolute, out var currentUri))
            DemandApprovedPage(currentUri);

        string selJson = JsonSerializer.Serialize(selector ?? "");
        string script = $$"""
            (() => {
              const sel = {{selJson}};
              if (sel) {
                const el = document.querySelector(sel);
                if (!el) return 'MISSING';
                if (typeof el.scrollBy === 'function') el.scrollBy({{deltaX}}, {{deltaY}});
                else el.scrollIntoView({ block: 'center', inline: 'center' });
              } else {
                window.scrollBy({{deltaX}}, {{deltaY}});
              }
              return 'OK';
            })()
            """;

        string outcome = await EvaluateStringAsync(script, cancellation).ConfigureAwait(false) ?? "FAILED";
        if (outcome == "MISSING")
            throw new RejectedRequest($"Selector '{selector}' was not found on the current page.");
        if (outcome != "OK")
            throw new RejectedRequest("Browser scroll did not complete.");

        string title = await EvaluateStringAsync("document.title", cancellation).ConfigureAwait(false) ?? CurrentTitle ?? "";
        var (safeTitle, _) = ProcessExecutionService.ScrubOutput(title);
        CurrentUrl = current;
        CurrentTitle = safeTitle;
        StateChanged?.Invoke();

        string targetLabel = !string.IsNullOrWhiteSpace(selector) ? selector! : $"scroll({deltaX},{deltaY})";
        return new BrowserActionResult("scroll", targetLabel, current, safeTitle, Executed: true, IndependentlyVerified: true);
    }

    public async Task<BrowserActionResult> SendKeyAsync(
        string key,
        string? selector = null,
        IReadOnlyList<string>? modifiers = null,
        int holdMs = 0,
        CancellationToken cancellation = default)
    {
        EnsureActiveSession();
        var (cdpKey, code, virtualKey, modifierMask) = ValidateKeySpec(key, modifiers);
        holdMs = Math.Clamp(holdMs, 0, 1000);

        string current = await EvaluateStringAsync("window.location.href", cancellation).ConfigureAwait(false)
            ?? throw new RejectedRequest("No live page was observed.", FailureKind.Verification);
        if (Uri.TryCreate(current, UriKind.Absolute, out var currentUri))
            DemandApprovedPage(currentUri);

        if (!string.IsNullOrWhiteSpace(selector))
        {
            string selJson = JsonSerializer.Serialize(selector);
            string focusOutcome = await EvaluateStringAsync($$"""
                (() => {
                  const el = document.querySelector({{selJson}});
                  if (!el) return 'MISSING';
                  if (typeof el.focus === 'function') el.focus();
                  return 'OK';
                })()
                """, cancellation).ConfigureAwait(false) ?? "FAILED";
            if (focusOutcome == "MISSING")
                throw new RejectedRequest($"Selector '{selector}' was not found on the current page.");
            if (focusOutcome != "OK")
                throw new RejectedRequest("Failed to focus target element for key input.");
        }

        string? textPayload = cdpKey.Length == 1 ? cdpKey : cdpKey == "Enter" ? "\r" : null;
        var downParams = new Dictionary<string, object>
        {
            ["type"] = textPayload != null ? "keyDown" : "rawKeyDown",
            ["key"] = cdpKey,
            ["code"] = code,
            ["windowsVirtualKeyCode"] = virtualKey,
            ["nativeVirtualKeyCode"] = virtualKey,
            ["modifiers"] = modifierMask
        };
        if (textPayload != null) downParams["text"] = textPayload;

        await SendCdpAsync("Input.dispatchKeyEvent", downParams, cancellation).ConfigureAwait(false);
        if (holdMs > 0)
            await Task.Delay(holdMs, cancellation).ConfigureAwait(false);

        await SendCdpAsync("Input.dispatchKeyEvent", new
        {
            type = "keyUp",
            key = cdpKey,
            code,
            windowsVirtualKeyCode = virtualKey,
            nativeVirtualKeyCode = virtualKey,
            modifiers = modifierMask
        }, cancellation).ConfigureAwait(false);

        string afterUrl = await EvaluateStringAsync("window.location.href", cancellation).ConfigureAwait(false) ?? current;
        if (Uri.TryCreate(afterUrl, UriKind.Absolute, out var afterUri))
            DemandApprovedPage(afterUri);
        string title = await EvaluateStringAsync("document.title", cancellation).ConfigureAwait(false) ?? CurrentTitle ?? "";
        var (safeTitle, _) = ProcessExecutionService.ScrubOutput(title);
        CurrentUrl = afterUrl;
        CurrentTitle = safeTitle;
        StateChanged?.Invoke();

        string targetLabel = !string.IsNullOrWhiteSpace(selector) ? $"{selector}:{cdpKey}" : cdpKey;
        return new BrowserActionResult("key", targetLabel, afterUrl, safeTitle, Executed: true, IndependentlyVerified: true);
    }

    internal static (string Key, string Code, int VirtualKey, int ModifierMask) ValidateKeySpec(
        string? rawKey,
        IReadOnlyList<string>? modifiers = null)
    {
        if (string.IsNullOrEmpty(rawKey) || rawKey.Length > 24)
            throw new RejectedRequest("Specify an allowlisted key (ArrowUp/Down/Left/Right, Space, Enter, Escape, Tab, WASD/letters, digits, F1-F12).");

        string trimmed = rawKey == " " ? " " : rawKey.Trim();
        int mask = 0;
        if (modifiers != null)
        {
            foreach (string mod in modifiers)
            {
                mask |= (mod ?? "").Trim().ToLowerInvariant() switch
                {
                    "alt" => 1,
                    "control" or "ctrl" => 2,
                    "shift" => 8,
                    _ => throw new RejectedRequest($"Unsupported key modifier '{mod}'. Use Shift, Control, or Alt.")
                };
            }
        }

        if (trimmed.Length == 1)
        {
            char c = trimmed[0];
            if (c == ' ') return (" ", "Space", 32, mask);
            if (c is >= 'a' and <= 'z' or >= 'A' and <= 'Z')
            {
                char upper = char.ToUpperInvariant(c);
                return (trimmed, $"Key{upper}", upper, mask);
            }
            if (c is >= '0' and <= '9')
                return (trimmed, $"Digit{c}", c, mask);
            throw new RejectedRequest($"Unsupported key '{rawKey}'.");
        }

        return trimmed.ToLowerInvariant() switch
        {
            "arrowup" => ("ArrowUp", "ArrowUp", 38, mask),
            "arrowdown" => ("ArrowDown", "ArrowDown", 40, mask),
            "arrowleft" => ("ArrowLeft", "ArrowLeft", 37, mask),
            "arrowright" => ("ArrowRight", "ArrowRight", 39, mask),
            "space" => (" ", "Space", 32, mask),
            "enter" => ("Enter", "Enter", 13, mask),
            "escape" or "esc" => ("Escape", "Escape", 27, mask),
            "tab" => ("Tab", "Tab", 9, mask),
            "backspace" => ("Backspace", "Backspace", 8, mask),
            "delete" => ("Delete", "Delete", 46, mask),
            "home" => ("Home", "Home", 36, mask),
            "end" => ("End", "End", 35, mask),
            "pageup" => ("PageUp", "PageUp", 33, mask),
            "pagedown" => ("PageDown", "PageDown", 34, mask),
            "f1" => ("F1", "F1", 112, mask),
            "f2" => ("F2", "F2", 113, mask),
            "f3" => ("F3", "F3", 114, mask),
            "f4" => ("F4", "F4", 115, mask),
            "f5" => ("F5", "F5", 116, mask),
            "f6" => ("F6", "F6", 117, mask),
            "f7" => ("F7", "F7", 118, mask),
            "f8" => ("F8", "F8", 119, mask),
            "f9" => ("F9", "F9", 120, mask),
            "f10" => ("F10", "F10", 121, mask),
            "f11" => ("F11", "F11", 122, mask),
            "f12" => ("F12", "F12", 123, mask),
            _ => throw new RejectedRequest($"Unsupported key '{rawKey}'.")
        };
    }

    public async Task<BrowserScreenshotResult> CaptureScreenshotAsync(bool fullPage = false, CancellationToken cancellation = default)
    {
        EnsureActiveSession();
        var result = await SendCdpAsync("Page.captureScreenshot", new { format = "png", captureBeyondViewport = fullPage }, cancellation).ConfigureAwait(false);
        string b64 = result.GetProperty("data").GetString()
            ?? throw new RejectedRequest("Browser screenshot returned no image data.");
        byte[] png = Convert.FromBase64String(b64);
        string hash = Convert.ToHexString(SHA256.HashData(png));
        string url = await EvaluateStringAsync("window.location.href", cancellation).ConfigureAwait(false) ?? CurrentUrl ?? "";
        string title = await EvaluateStringAsync("document.title", cancellation).ConfigureAwait(false) ?? CurrentTitle ?? "";
        LatestScreenshotPng = png;
        CurrentUrl = url;
        CurrentTitle = title;
        StateChanged?.Invoke();
        return new BrowserScreenshotResult(url, title, png.Length, hash, png);
    }

    public async Task CloseAsync()
    {
        ClientWebSocket? socket;
        LaunchedProcess? proc;
        SafeJobHandle? job;
        string? dir;

        lock (gate)
        {
            socket = cdpSocket;
            cdpSocket = null;
            proc = edgeProcess;
            edgeProcess = null;
            job = ownedJob;
            ownedJob = null;
            dir = profileDirectory;
            profileDirectory = null;
            debugPort = 0;
            capturedConsoleErrors.Clear();
        }

        if (socket != null)
        {
            try
            {
                if (socket.State == WebSocketState.Open)
                    await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Closed", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch { }
            socket.Dispose();
        }

        if (proc != null)
        {
            try { WindowsProcessNative.Terminate(proc.ProcessHandle, 0); } catch { }
            proc.ProcessHandle.Dispose();
            proc.StdoutRead?.Dispose();
            proc.StderrRead?.Dispose();
            proc.StdinWrite?.Dispose();
        }

        job?.Dispose();
        CleanupProfileDir(dir);
        StateChanged?.Invoke();
    }

    public void Stop()
    {
        lock (gate)
        {
            if (disposed) return;
            emergencyStopped = true;
            capturedConsoleErrors.Clear();
        }

        LaunchedProcess? proc;
        SafeJobHandle? job;
        ClientWebSocket? socket;
        string? dir;
        lock (gate)
        {
            socket = cdpSocket;
            cdpSocket = null;
            proc = edgeProcess;
            edgeProcess = null;
            job = ownedJob;
            ownedJob = null;
            dir = profileDirectory;
            profileDirectory = null;
        }

        try { socket?.Abort(); socket?.Dispose(); } catch { }
        if (proc != null)
        {
            try { WindowsProcessNative.Terminate(proc.ProcessHandle, 1); } catch { }
            proc.ProcessHandle.Dispose();
        }
        try { if (job != null) WindowsProcessNative.TerminateJob(job, 1); job?.Dispose(); } catch { }
        CleanupProfileDir(dir);
        StateChanged?.Invoke();
    }

    public void ResetEmergencyStop()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            emergencyStopped = false;
        }
    }

    private void EnsureActiveSession()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (emergencyStopped)
                throw new RejectedRequest("Emergency stop is active.", FailureKind.Cancelled);
            if (cdpSocket is not { State: WebSocketState.Open })
                throw new RejectedRequest("No live browser session is open. Navigate to a URL first.");
        }
    }

    private async Task EnsureConnectedAsync(bool headless, CancellationToken cancellation)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (emergencyStopped)
                throw new RejectedRequest("Emergency stop is active.", FailureKind.Cancelled);
            if (cdpSocket is { State: WebSocketState.Open } && headlessMode == headless)
                return;
        }

        await CloseAsync().ConfigureAwait(false);

        string exePath = DiscoverEdgeExecutable()
            ?? throw new RejectedRequest("Microsoft Edge (msedge.exe) was not found for live browser automation.", FailureKind.Capability);
        var pinned = CommandCatalog.PinExecutable(exePath);

        int port = FindFreePort();
        string tempProfile = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"kynovelt-edge-{Guid.NewGuid():N}")).FullName;
        var job = registry != null ? null : WindowsProcessNative.CreateSessionJobObject(activeProcessLimit: 24);
        var effectiveJob = registry?.AcquireJobHandle() ?? job!;

        var args = new List<string>
        {
            $"--remote-debugging-port={port}",
            "--remote-debugging-address=127.0.0.1",
            $"--user-data-dir={tempProfile}",
            "--no-first-run",
            "--no-default-browser-check",
            "--disable-background-networking",
            "--disable-sync",
            "about:blank"
        };
        if (headless) args.Insert(0, "--headless=new");

        LaunchedProcess? launched = null;
        ClientWebSocket? ws = null;
        bool installed = false;
        try
        {
            launched = WindowsProcessNative.LaunchPinnedProcess(pinned, args, tempProfile, effectiveJob,
                createNoWindow: headless, redirectStreams: false, cancellation: cancellation);
            string wsUrl = await WaitForPageWebSocketUrlAsync(port, cancellation).ConfigureAwait(false)
                ?? throw new RejectedRequest("Edge CDP endpoint did not become ready in time.");
            ws = new ClientWebSocket();
            ws.Options.Proxy = new WebProxy();
            await ws.ConnectAsync(new Uri(wsUrl), cancellation).ConfigureAwait(false);

            lock (gate)
            {
                cancellation.ThrowIfCancellationRequested();
                if (disposed || emergencyStopped)
                    throw new RejectedRequest("Browser access ended during launch.", FailureKind.Cancelled);
                edgeProcess = launched;
                ownedJob = job;
                profileDirectory = tempProfile;
                cdpSocket = ws;
                debugPort = port;
                headlessMode = headless;
                installed = true;
            }
        }
        finally
        {
            if (!installed)
            {
                ws?.Dispose();
                if (launched != null)
                {
                    try { WindowsProcessNative.Terminate(launched.ProcessHandle, 1); } catch { }
                    launched.ProcessHandle.Dispose();
                }
                job?.Dispose();
                CleanupProfileDir(tempProfile);
            }
        }
    }

    private async Task<string?> EvaluateStringAsync(string expression, CancellationToken cancellation)
    {
        if (ApprovedPage != null && !IsOriginScoped)
            expression = $"(window.location.href === {JsonSerializer.Serialize(ApprovedPage.AbsoluteUri)}) ? ({expression}) : null";
        var res = await SendCdpAsync("Runtime.evaluate", new
        {
            expression,
            returnByValue = true,
            awaitPromise = false
        }, cancellation).ConfigureAwait(false);

        if (res.TryGetProperty("result", out var r) && r.TryGetProperty("value", out var v))
        {
            return v.ValueKind switch
            {
                JsonValueKind.String => v.GetString(),
                JsonValueKind.Null or JsonValueKind.Undefined => null,
                _ => v.GetRawText()
            };
        }
        return null;
    }

    private async Task<JsonElement> SendCdpAsync(string method, object parameters, CancellationToken cancellation)
    {
        ClientWebSocket socket;
        lock (gate)
        {
            socket = cdpSocket ?? throw new RejectedRequest("Browser CDP socket is disconnected.");
        }
        int id = Interlocked.Increment(ref cdpMessageId);
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(new { id, method, @params = parameters });
        await socket.SendAsync(payload, WebSocketMessageType.Text, true, cancellation).ConfigureAwait(false);

        var buffer = new byte[64 * 1024];
        using var ms = new MemoryStream();
        while (!cancellation.IsCancellationRequested)
        {
            ms.SetLength(0);
            WebSocketReceiveResult recv;
            do
            {
                recv = await socket.ReceiveAsync(buffer, cancellation).ConfigureAwait(false);
                if (recv.MessageType == WebSocketMessageType.Close)
                    throw new RejectedRequest("Browser CDP connection closed.");
                ms.Write(buffer, 0, recv.Count);
                if (ms.Length > 8 * 1024 * 1024)
                    throw new RejectedRequest("Browser CDP response exceeded limit.");
            }
            while (!recv.EndOfMessage);

            using var doc = JsonDocument.Parse(ms.ToArray());
            var root = doc.RootElement;
            if (root.TryGetProperty("id", out var respId) && respId.TryGetInt32(out int rid) && rid == id)
            {
                if (root.TryGetProperty("error", out _))
                    throw new RejectedRequest("The managed browser rejected the operation.", FailureKind.Execution);
                return root.TryGetProperty("result", out var result) ? result.Clone() : default;
            }
            CaptureCdpEventError(root);
        }
        throw new OperationCanceledException(cancellation);
    }

    private void CaptureCdpEventError(JsonElement root)
    {
        if (!root.TryGetProperty("method", out var methodProp) || methodProp.ValueKind != JsonValueKind.String)
            return;
        string? method = methodProp.GetString();
        if (!root.TryGetProperty("params", out var p) || p.ValueKind != JsonValueKind.Object)
            return;

        string? message = null;
        if (method == "Runtime.exceptionThrown" && p.TryGetProperty("exceptionDetails", out var details) && details.ValueKind == JsonValueKind.Object)
        {
            string text = details.TryGetProperty("text", out var t) ? t.GetString() ?? "Uncaught exception" : "Uncaught exception";
            string? desc = details.TryGetProperty("exception", out var exc) && exc.TryGetProperty("description", out var d) ? d.GetString() : null;
            int line = details.TryGetProperty("lineNumber", out var ln) && ln.TryGetInt32(out int l) ? l + 1 : 0;
            message = line > 0 ? $"{text} (line {line}): {desc ?? ""}".TrimEnd(':', ' ') : $"{text}: {desc ?? ""}".TrimEnd(':', ' ');
        }
        else if (method == "Runtime.consoleAPICalled" && p.TryGetProperty("type", out var ct) && ct.GetString() is "error" or "assert")
        {
            if (p.TryGetProperty("args", out var argsProp) && argsProp.ValueKind == JsonValueKind.Array)
            {
                var parts = new List<string>();
                foreach (var a in argsProp.EnumerateArray().Take(6))
                {
                    if (a.TryGetProperty("value", out var v)) parts.Add(v.ToString());
                    else if (a.TryGetProperty("description", out var d)) parts.Add(d.GetString() ?? "");
                }
                if (parts.Count > 0)
                    message = "console." + ct.GetString() + ": " + string.Join(' ', parts);
            }
        }
        else if (method == "Log.entryAdded" && p.TryGetProperty("entry", out var entry) && entry.ValueKind == JsonValueKind.Object &&
                 entry.TryGetProperty("level", out var lvl) && lvl.GetString() == "error")
        {
            string txt = entry.TryGetProperty("text", out var lt) ? lt.GetString() ?? "" : "";
            string url = entry.TryGetProperty("url", out var lu) ? lu.GetString() ?? "" : "";
            if (!string.IsNullOrWhiteSpace(txt))
                message = string.IsNullOrWhiteSpace(url) ? txt : $"{txt} ({url})";
        }

        if (string.IsNullOrWhiteSpace(message)) return;
        string bounded = message.Length <= 400 ? message : message[..400];
        var (scrubbed, _) = ProcessExecutionService.ScrubOutput(bounded);
        lock (gate)
        {
            if (capturedConsoleErrors.Count < 32 && !capturedConsoleErrors.Contains(scrubbed, StringComparer.Ordinal))
                capturedConsoleErrors.Add(scrubbed);
        }
    }

    private static async Task<string?> WaitForPageWebSocketUrlAsync(int port, CancellationToken cancellation)
    {
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
            { Timeout = TimeSpan.FromSeconds(2) };
        string endpoint = $"http://127.0.0.1:{port}/json/list";
        for (int i = 0; i < 25; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            try
            {
                string json = await http.GetStringAsync(endpoint, cancellation).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                foreach (var item in doc.RootElement.EnumerateArray())
                {
                    if (item.TryGetProperty("type", out var t) && t.GetString() == "page" &&
                        item.TryGetProperty("webSocketDebuggerUrl", out var ws) &&
                        ws.GetString() is { Length: > 0 } url &&
                        Uri.TryCreate(url, UriKind.Absolute, out var target) && target.Scheme == "ws" &&
                        target.Host == "127.0.0.1" && target.Port == port && target.UserInfo.Length == 0 &&
                        target.Query.Length == 0 && target.Fragment.Length == 0 &&
                        target.AbsolutePath.StartsWith("/devtools/page/", StringComparison.Ordinal))
                    {
                        return url;
                    }
                }
            }
            catch (HttpRequestException) { }
            await Task.Delay(120, cancellation).ConfigureAwait(false);
        }
        return null;
    }

    private static int FindFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static void CleanupProfileDir(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return;
        try
        {
            if (Directory.Exists(dir) && (File.GetAttributes(dir) & FileAttributes.ReparsePoint) == 0)
                Directory.Delete(dir, recursive: true);
        }
        catch { }
    }

    public void Dispose()
    {
        Stop();
        lock (gate) disposed = true;
    }
}

public sealed class BrowserAutomationTool : ITool
{
    private readonly BrowserAutomationService service;
    private readonly WorkspacePreviewServer? previewServer;
    private readonly string browserScope;
    private readonly Func<string, bool> knownCredential;
    private readonly Spec spec;
    private readonly BrowserReview? review;
    private readonly bool allowRoutineFullAccess;
    private Risk scopedRisk = Risk.HighImpact;

    private sealed class BrowserReview(string destination, IReadOnlySet<string>? allowedActions)
    {
        internal string Destination { get; } = destination;
        internal IReadOnlySet<string>? AllowedActions { get; } = allowedActions;
        internal (string Id, BrowserInspectResult Page)? Last { get; set; }
    }

    private BrowserAutomationTool(BrowserAutomationService service, WorkspacePreviewServer? previewServer,
        string browserScope, Func<string, bool> knownCredential, Spec spec, BrowserReview? review, bool allowRoutineFullAccess)
    {
        this.service = service;
        this.previewServer = previewServer;
        this.browserScope = browserScope;
        this.knownCredential = knownCredential;
        this.spec = spec;
        this.review = review;
        this.allowRoutineFullAccess = allowRoutineFullAccess;
    }

    public ToolSchema Schema => spec.Schema;
    public Risk Risk => review != null ? scopedRisk : spec.Risk;

    public static RegisteredTools Register(
        BrowserAutomationService service,
        string browserScope,
        Func<string, bool>? knownCredential = null,
        string? reviewDestination = null,
        IReadOnlySet<string>? allowedActions = null,
        WorkspacePreviewServer? previewServer = null,
        bool allowScreenshotWhenScoped = false, bool allowRoutineFullAccess = false)
    {
        ArgumentNullException.ThrowIfNull(service);
        ArgumentException.ThrowIfNullOrWhiteSpace(browserScope);
        var check = knownCredential ?? (_ => false);
        var effectiveServer = previewServer ?? service.PreviewServer;
        bool isScoped = service.IsScoped || effectiveServer != null;
        var review = !isScoped ? null : new BrowserReview(
            reviewDestination ?? "selected provider", allowedActions);
        bool allowNavigateUrl = !isScoped || service.IsOriginScoped || effectiveServer != null;
        var specs = BuildSpecs(review != null, allowNavigateUrl).Where(spec =>
            (effectiveServer != null || spec.Schema.Name != "browser.serve_workspace") &&
            (review == null ||
             ((allowScreenshotWhenScoped || spec.Schema.Name != "browser.screenshot") &&
              (spec.Schema.Name is not ("browser.act" or "browser.scroll" or "browser.key") || allowedActions?.Count != 0))));
        return new RegisteredTools(specs.Select(s => (s.Schema, (Func<ITool>)(() =>
            new BrowserAutomationTool(service, effectiveServer, browserScope, check, s, review, allowRoutineFullAccess)))).ToArray());
    }

    private sealed record Spec(ToolSchema Schema, Risk Risk, string[] AllowedFields, string[] RequiredFields);

    private static Spec Declare(string name, string description, Risk risk, bool allowRepeated, int feedbackBytes,
        string parametersJson, string[] allowedFields, string[] requiredFields) =>
        new(new ToolSchema(name, name.Replace('.', '_'), description, parametersJson, "native-functions", feedbackBytes, allowRepeated),
            risk, allowedFields, requiredFields);

    private static Spec[] BuildSpecs(bool scoped, bool allowNavigateUrl) =>
    [
        Declare("browser.serve_workspace",
            "Start or query the built-in loopback static preview server for the authorized workspace and return its http://127.0.0.1 URL.",
            Risk.Sensitive, allowRepeated: true, feedbackBytes: 1024,
            """{"type":"object","properties":{"entryPath":{"type":"string"}},"additionalProperties":false}""",
            ["entryPath"], []),

        Declare("browser.navigate",
            !allowNavigateUrl
                ? "Open the exact local development page the user enrolled for this Work task."
                : scoped
                    ? "Navigate the managed Edge browser to the enrolled loopback/HTTPS origin (omit url for the root page, or pass a relative path or approved-origin URL)."
                    : "Navigate the managed Edge CDP browser to an https or loopback http URL.",
            Risk.Sensitive, allowRepeated: true, feedbackBytes: 2048,
            !allowNavigateUrl
                ? """{"type":"object","properties":{},"additionalProperties":false}"""
                : scoped
                    ? """{"type":"object","properties":{"url":{"type":"string"},"headless":{"type":"boolean"}},"additionalProperties":false}"""
                    : """{"type":"object","properties":{"url":{"type":"string"},"headless":{"type":"boolean"}},"required":["url"],"additionalProperties":false}""",
            !allowNavigateUrl ? [] : ["url", "headless"],
            scoped ? [] : ["url"]),

        Declare("browser.inspect",
            scoped ? "Read the enrolled page, consoleErrors, and structured controls. Keep the returned observation ID for one later action."
                : "Inspect the live DOM text, title, ready state, consoleErrors, matching selector count, and structured interactive elements on the current browser page.",
            Risk.Routine, allowRepeated: true, feedbackBytes: 16384,
            """{"type":"object","properties":{"selector":{"type":"string"},"maxChars":{"type":"integer"}},"additionalProperties":false}""",
            ["selector", "maxChars"], []),

        Declare("browser.act",
            scoped ? "Act on the latest browser.inspect observation. Use an observed selector for controls and new expectedText for click or press_enter. Scroll deltaY is limited to 1,000."
                : "Perform a semantic browser interaction (click, type, press_enter, select, or scroll) on the current live page.",
            Risk.Sensitive, allowRepeated: true, feedbackBytes: 2048,
            scoped
                ? """{"type":"object","properties":{"action":{"type":"string","enum":["click","type","press_enter","select","scroll"]},"observation":{"type":"string"},"selector":{"type":"string"},"text":{"type":"string"},"value":{"type":"string"},"deltaY":{"type":"integer"},"expectedText":{"type":"string"}},"required":["action","observation"],"additionalProperties":false}"""
                : """{"type":"object","properties":{"action":{"type":"string","enum":["click","type","press_enter","select","scroll"]},"selector":{"type":"string"},"text":{"type":"string"},"value":{"type":"string"},"deltaY":{"type":"integer"}},"required":["action"],"additionalProperties":false}""",
            scoped ? ["action", "selector", "text", "value", "deltaY", "observation", "expectedText"] : ["action", "selector", "text", "value", "deltaY"],
            scoped ? ["action", "observation"] : ["action"]),

        Declare("browser.scroll",
            "Scroll the current browser page or a matching CSS container by deltaX/deltaY pixels (-2000..2000).",
            Risk.Sensitive, allowRepeated: true, feedbackBytes: 1024,
            """{"type":"object","properties":{"deltaY":{"type":"integer"},"deltaX":{"type":"integer"},"selector":{"type":"string"}},"additionalProperties":false}""",
            ["deltaY", "deltaX", "selector"], []),

        Declare("browser.key",
            "Send an allowlisted keyboard event (ArrowUp/Down/Left/Right, Space, Enter, Escape, Tab, letters, digits, F1-F12) to the active browser page or focused selector.",
            Risk.Sensitive, allowRepeated: true, feedbackBytes: 1024,
            """{"type":"object","properties":{"key":{"type":"string"},"selector":{"type":"string"},"modifiers":{"type":"array","items":{"type":"string"}},"holdMs":{"type":"integer"}},"required":["key"],"additionalProperties":false}""",
            ["key", "selector", "modifiers", "holdMs"], ["key"]),

        Declare("browser.screenshot",
            "Capture a live PNG screenshot of the current managed browser page for local verification.",
            Risk.Routine, allowRepeated: true, feedbackBytes: 1024,
            """{"type":"object","properties":{"fullPage":{"type":"boolean"}},"additionalProperties":false}""",
            ["fullPage"], []),

        Declare("browser.close",
            "Close the managed live browser automation session.",
            Risk.Routine, allowRepeated: false, feedbackBytes: 1024,
            """{"type":"object","properties":{},"additionalProperties":false}""",
            [], [])
    ];

    public ActionDetails Validate(string arguments) => Validate(arguments, CancellationToken.None);

    public ActionDetails Validate(string arguments, CancellationToken token)
    {
        scopedRisk = Risk.HighImpact;
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(arguments) || Encoding.UTF8.GetByteCount(arguments) > FileCreationSchema.MaxArgumentsBytes || knownCredential(arguments))
            throw new RejectedRequest("Browser tool arguments are invalid or contain a session credential.");

        using var doc = JsonDocument.Parse(arguments, FileCreationSchema.JsonOptions);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new RejectedRequest("Expected JSON object arguments.");

        foreach (var prop in root.EnumerateObject())
        {
            if (!spec.AllowedFields.Contains(prop.Name, StringComparer.Ordinal))
                throw new RejectedRequest($"Unknown argument '{prop.Name}'.");
            if (prop.Value.ValueKind == JsonValueKind.String &&
                (knownCredential(prop.Value.GetString()!) || (review != null && EntryContent.LooksSecret(prop.Value.GetString()!))))
                throw new RejectedRequest("Session credentials are outside browser tool arguments.");
            if (prop.Value.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in prop.Value.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String)
                        throw new RejectedRequest($"Argument '{prop.Name}' must contain only strings.");
                    string val = item.GetString()!;
                    if (knownCredential(val) || (review != null && EntryContent.LooksSecret(val)))
                        throw new RejectedRequest("Session credentials are outside browser tool arguments.");
                }
            }
        }
        foreach (var req in spec.RequiredFields)
        {
            if (!root.TryGetProperty(req, out _))
                throw new RejectedRequest($"Required argument '{req}' is missing.");
        }

        bool routine = Schema.Name is "browser.navigate" or "browser.inspect" or "browser.scroll" or "browser.close" ||
            Schema.Name == "browser.screenshot" && previewServer != null;
        string target = Schema.Name;
        string preview = $"Browser tool: {Schema.Name}";
        if (Schema.Name == "browser.serve_workspace")
        {
            if (previewServer == null)
                throw new RejectedRequest("Workspace preview server is unavailable without a workspace grant.", FailureKind.ScopeOrPermission);
            string? entryPath = Text(root, "entryPath");
            if (!string.IsNullOrWhiteSpace(entryPath))
            {
                string clean = entryPath.Trim().TrimStart('/');
                _ = previewServer.Workspace.Resolve(clean.Replace('/', '\\'));
                target = clean;
                preview = $"Serve authorized workspace static files (entry '{clean}') on loopback http://127.0.0.1";
            }
            else
            {
                target = previewServer.WorkspaceRoot;
                preview = $"Serve authorized workspace static files ({previewServer.WorkspaceRoot}) on loopback http://127.0.0.1";
            }
        }
        else if (Schema.Name == "browser.navigate")
        {
            string? requestedUrl = Text(root, "url");
            Uri url = (!service.IsOriginScoped && previewServer == null)
                ? (service.ApprovedPage ?? BrowserAutomationService.ValidateBrowserUri(requestedUrl ?? ""))
                : service.ResolveNavigationUri(requestedUrl);
            service.DemandApprovedPage(url);
            target = url.AbsoluteUri;
            preview = $"Navigate managed Edge browser to {url.AbsoluteUri}";
        }
        else if (Schema.Name == "browser.scroll")
        {
            if (review?.AllowedActions is { } allowed && !allowed.Contains("scroll"))
                throw new RejectedRequest("Scrolling is disabled by the user's capability controls.", FailureKind.ScopeOrPermission);
            int dx = root.TryGetProperty("deltaX", out var dxProp) && dxProp.TryGetInt32(out int x) ? x : 0;
            int dy = root.TryGetProperty("deltaY", out var dyProp) && dyProp.TryGetInt32(out int y) ? y : 0;
            string? selector = Text(root, "selector");
            if (dx is < -2000 or > 2000 || dy is < -2000 or > 2000 || (dx == 0 && dy == 0 && string.IsNullOrWhiteSpace(selector)))
                throw new RejectedRequest("Provide bounded scroll deltas (-2000..2000) or a CSS selector.");
            target = !string.IsNullOrWhiteSpace(selector) ? selector : $"scroll({dx},{dy})";
            preview = $"Scroll browser page ({target})";
        }
        else if (Schema.Name == "browser.key")
        {
            if (review?.AllowedActions is { } allowed &&
                !allowed.Contains("key") && !allowed.Contains("type") && !allowed.Contains("press_enter"))
            {
                throw new RejectedRequest("Keyboard input is disabled by the user's capability controls.", FailureKind.ScopeOrPermission);
            }
            string key = Text(root, "key") ?? "";
            string[]? modifiers = root.TryGetProperty("modifiers", out var mProp) && mProp.ValueKind == JsonValueKind.Array
                ? mProp.EnumerateArray().Select(x => x.GetString()!).ToArray()
                : null;
            var specKey = BrowserAutomationService.ValidateKeySpec(key, modifiers);
            routine = !key.Equals("Delete", StringComparison.OrdinalIgnoreCase) &&
                      !key.Equals("Backspace", StringComparison.OrdinalIgnoreCase);
            if (root.TryGetProperty("holdMs", out var hProp) && (!hProp.TryGetInt32(out int ms) || ms is < 0 or > 1000))
                throw new RejectedRequest("holdMs must be between 0 and 1000 milliseconds.");
            string? selector = Text(root, "selector");
            target = !string.IsNullOrWhiteSpace(selector) ? $"{selector}:{specKey.Key}" : specKey.Key;
            preview = $"Send keyboard input '{specKey.Key}' to {(string.IsNullOrWhiteSpace(selector) ? "active browser element" : selector)}";
        }
        else if (Schema.Name == "browser.act")
        {
            string action = (root.GetProperty("action").GetString() ?? "").Trim().ToLowerInvariant();
            if (action is not ("click" or "type" or "press_enter" or "select" or "scroll"))
                throw new RejectedRequest($"Unsupported browser action '{action}'.");
            if (review?.AllowedActions is { } allowed && !allowed.Contains(action))
                throw new RejectedRequest("This browser action is disabled by the user's capability controls.", FailureKind.ScopeOrPermission);
            string? selector = root.TryGetProperty("selector", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
            if (action is "click" or "type" or "select" && string.IsNullOrWhiteSpace(selector))
                throw new RejectedRequest($"Browser action '{action}' requires a CSS selector.");
            if (action == "select")
            {
                string? selection = root.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()
                    : root.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
                if (string.IsNullOrWhiteSpace(selection))
                    throw new RejectedRequest("Browser action 'select' requires a target option value or text.");
            }
            target = !string.IsNullOrWhiteSpace(selector) ? selector! : action;
            preview = $"Execute browser '{action}' on '{target}'";
            if (review != null)
            {
                var observed = RequireReviewObservation(root, action, selector);
                routine = action == "scroll" || (observed != null &&
                    observed.InputType is not ("password" or "file") &&
                    !InteractiveActionSafety.IsImpactfulControl(observed.Text) &&
                    !InteractiveActionSafety.IsImpactfulControl(observed.Name));
                string? expected = Text(root, "expectedText");
                if (action is "click" or "press_enter" && (string.IsNullOrWhiteSpace(expected) || expected.Length > 160))
                    throw new RejectedRequest("Specify up to 160 characters of newly visible text to verify this action.");
                string? input = Text(root, "text") ?? Text(root, "value");
                if (input?.Length > 512 || (action == "type" && input == null))
                    throw new RejectedRequest("Use a bounded text or selection value.");
                if (action == "scroll" && (!root.TryGetProperty("deltaY", out var delta) || !delta.TryGetInt32(out int change) ||
                    change is 0 or < -1000 or > 1000))
                    throw new RejectedRequest("Provide a signed, nonzero scroll delta within 1,000 pixels.");
                preview += observed == null ? "" : $"\nReviewed control: {observed.Tag} {JsonSerializer.Serialize(observed.Text)}";
                if (input != null) preview += $"\nInput: {JsonSerializer.Serialize(input)}";
                if (expected != null) preview += $"\nExpected new text: {JsonSerializer.Serialize(expected)}";
                if (action == "scroll") preview += $"\nPixels: {root.GetProperty("deltaY").GetInt32()}";
            }
        }
        else if (Schema.Name == "browser.inspect")
        {
            string? selector = root.TryGetProperty("selector", out var s) ? s.GetString() : null;
            target = string.IsNullOrWhiteSpace(selector) ? (service.CurrentUrl ?? "current-page") : selector;
            preview = $"Inspect live DOM ({target})";
        }

        if (review != null)
        {
            string scopeAnchor = service.ApprovedPage?.AbsoluteUri ?? previewServer?.BaseUri?.AbsoluteUri ?? service.ApprovedOrigins.FirstOrDefault()?.AbsoluteUri ?? service.CurrentUrl ?? "browser://session";
            target = scopeAnchor + " · " + target;
            preview = $"Page: {scopeAnchor}\n{preview}\nResults to: {review.Destination}";
            if (allowRoutineFullAccess && routine && !InteractiveActionSafety.IsProtectedSurface(review.Last?.Page.Title))
                scopedRisk = Risk.Sensitive;
        }
        return new ActionDetails(browserScope, target, root.GetRawText(), preview);
    }

    private static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private BrowserInteractiveElement? RequireReviewObservation(JsonElement root, string action, string? selector)
    {
        if (review?.Last is not { } prior || prior.Id != Text(root, "observation"))
            throw new RejectedRequest("Observe the enrolled page again before acting.", FailureKind.ScopeOrPermission);
        if (action == "scroll") return null;
        var observed = prior.Page.InteractiveElements?.FirstOrDefault(e => e.Selector == selector && !e.Disabled);
        return observed ?? throw new RejectedRequest("The selected control was absent or disabled in the latest observation.");
    }

    public async Task<ToolResult> ExecuteAsync(ActionDetails details, ActionExecutionContext context)
    {
        context.Cancellation.ThrowIfCancellationRequested();
        if (details.ResourceScope != browserScope)
            return new ToolResult(ExecutionStatus.Rejected, "Browser scope mismatch.", Failure: FailureKind.ScopeOrPermission);

        try
        {
            using var doc = JsonDocument.Parse(details.Payload, FileCreationSchema.JsonOptions);
            var root = doc.RootElement;

            switch (Schema.Name)
            {
                case "browser.serve_workspace":
                {
                    if (previewServer == null)
                        return new ToolResult(ExecutionStatus.Rejected, "Workspace preview server is unavailable.", Failure: FailureKind.ScopeOrPermission);
                    string? entryPath = Text(root, "entryPath");
                    var baseUri = previewServer.Start();
                    var entryUri = previewServer.GetUri(entryPath);
                    var evidence = new BrowserVerificationEvidence(details.Target, "Loopback workspace preview server", entryUri.AbsoluteUri, previewServer.WorkspaceRoot);
                    return new ToolResult(ExecutionStatus.Verified, $"Serving workspace at {entryUri.AbsoluteUri}.", evidence,
                        ModelData: JsonSerializer.Serialize(new { url = entryUri.AbsoluteUri, baseUrl = baseUri.AbsoluteUri, entryPath = entryPath ?? "" }));
                }
                case "browser.navigate":
                {
                    if (review != null) review.Last = null;
                    string? requestedUrl = Text(root, "url");
                    string url = (!service.IsOriginScoped && previewServer == null)
                        ? (service.ApprovedPage?.AbsoluteUri ?? requestedUrl!)
                        : service.ResolveNavigationUri(requestedUrl).AbsoluteUri;
                    bool headless = review != null || !root.TryGetProperty("headless", out var h) || h.GetBoolean();
                    var res = await service.NavigateAsync(url, headless, context.Cancellation).ConfigureAwait(false);
                    string title = knownCredential(res.Title) || EntryContent.LooksSecret(res.Title) ? "" : res.Title;
                    var evidence = new BrowserVerificationEvidence(details.Target, "Live Edge CDP navigation", res.Url, title);
                    return new ToolResult(ExecutionStatus.Verified, $"Navigated to {res.Url}.", evidence,
                        ModelData: JsonSerializer.Serialize(new { url = res.Url, title, engine = res.Engine, headless = res.Headless }));
                }
                case "browser.inspect":
                {
                    string? selector = root.TryGetProperty("selector", out var s) ? s.GetString() : null;
                    int maxChars = root.TryGetProperty("maxChars", out var mc) ? mc.GetInt32() : 4000;
                    var res = await service.InspectAsync(selector, maxChars, context.Cancellation).ConfigureAwait(false);
                    var evidence = new BrowserVerificationEvidence(details.Target, "Live DOM inspection", res.Url, res.Title);
                    string modelData = SerializeInspectModelData(res, Schema.FeedbackBytes - (review != null ? 128 : 0));
                    if (knownCredential(modelData) || (review != null && EntryContent.LooksSecret(modelData)))
                    {
                        if (review != null) review.Last = null;
                        return new ToolResult(ExecutionStatus.Rejected, "Browser observations contained protected material.",
                            Failure: FailureKind.ScopeOrPermission);
                    }
                    if (review != null)
                    {
                        string id = Guid.NewGuid().ToString("N");
                        review.Last = (id, res);
                        modelData = "{\"observation\":\"" + id + "\",\"page\":" + modelData + "}";
                    }
                    return new ToolResult(ExecutionStatus.Verified, $"Inspected DOM ({res.ElementCount} elements).", evidence,
                        ModelData: modelData);
                }
                case "browser.act":
                {
                    string action = root.GetProperty("action").GetString()!;
                    string? selector = root.TryGetProperty("selector", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
                    string? text = root.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
                    string? value = root.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                    string? effectiveText = string.Equals(action.Trim(), "select", StringComparison.OrdinalIgnoreCase)
                        ? (value ?? text)
                        : (text ?? value);
                    int deltaY = root.TryGetProperty("deltaY", out var d) ? d.GetInt32() : 0;
                    BrowserInteractiveElement? observed = null;
                    if (review != null)
                    {
                        observed = RequireReviewObservation(root, action.Trim().ToLowerInvariant(), selector);
                        review.Last = null;
                    }
                    var res = await service.ActAsync(action, selector, effectiveText, deltaY, context.Cancellation,
                        observed, Text(root, "expectedText")).ConfigureAwait(false);
                    if (review != null && !res.IndependentlyVerified)
                        return new ToolResult(ExecutionStatus.Unverified, "The browser action's expected effect could not be verified.",
                            Failure: FailureKind.Verification);
                    var evidence = new BrowserVerificationEvidence(details.Target, $"Browser {res.Action}", res.Url, res.Title);
                    return new ToolResult(ExecutionStatus.Verified, $"Executed browser '{res.Action}' on {res.Target}.", evidence,
                        ModelData: JsonSerializer.Serialize(new { action = res.Action, target = res.Target, url = res.Url, title = res.Title }));
                }
                case "browser.scroll":
                {
                    if (review != null) review.Last = null;
                    int dx = root.TryGetProperty("deltaX", out var dxProp) && dxProp.TryGetInt32(out int x) ? x : 0;
                    int dy = root.TryGetProperty("deltaY", out var dyProp) && dyProp.TryGetInt32(out int y) ? y : 0;
                    string? selector = Text(root, "selector");
                    var res = await service.ScrollAsync(dx, dy, selector, context.Cancellation).ConfigureAwait(false);
                    var evidence = new BrowserVerificationEvidence(details.Target, "Browser scroll", res.Url, res.Title);
                    return new ToolResult(ExecutionStatus.Verified, $"Scrolled browser ({res.Target}).", evidence,
                        ModelData: JsonSerializer.Serialize(new { action = res.Action, target = res.Target, url = res.Url, title = res.Title }));
                }
                case "browser.key":
                {
                    if (review != null) review.Last = null;
                    string key = Text(root, "key") ?? "";
                    string? selector = Text(root, "selector");
                    string[]? modifiers = root.TryGetProperty("modifiers", out var mProp) && mProp.ValueKind == JsonValueKind.Array
                        ? mProp.EnumerateArray().Select(x => x.GetString()!).ToArray()
                        : null;
                    int holdMs = root.TryGetProperty("holdMs", out var hProp) && hProp.TryGetInt32(out int ms) ? ms : 0;
                    var res = await service.SendKeyAsync(key, selector, modifiers, holdMs, context.Cancellation).ConfigureAwait(false);
                    var evidence = new BrowserVerificationEvidence(details.Target, "Browser key input", res.Url, res.Title);
                    return new ToolResult(ExecutionStatus.Verified, $"Sent key '{res.Target}' to browser.", evidence,
                        ModelData: JsonSerializer.Serialize(new { action = res.Action, target = res.Target, url = res.Url, title = res.Title }));
                }
                case "browser.screenshot":
                {
                    bool fullPage = root.TryGetProperty("fullPage", out var f) && f.GetBoolean();
                    var res = await service.CaptureScreenshotAsync(fullPage, context.Cancellation).ConfigureAwait(false);
                    var evidence = new BrowserVerificationEvidence(details.Target, "Live Edge CDP screenshot", res.Url, res.Title);
                    return new ToolResult(ExecutionStatus.Verified, $"Captured live browser PNG ({res.ByteCount} bytes).", evidence,
                        ModelData: JsonSerializer.Serialize(new { url = res.Url, title = res.Title, byteCount = res.ByteCount, sha256 = res.Sha256 }));
                }
                case "browser.close":
                {
                    if (review != null) review.Last = null;
                    await service.CloseAsync().ConfigureAwait(false);
                    var evidence = new BrowserVerificationEvidence(details.Target, "Closed browser session", null, null);
                    return new ToolResult(ExecutionStatus.Verified, "Managed browser session closed.", evidence,
                        ModelData: """{"closed":true}""");
                }
                default:
                    return new ToolResult(ExecutionStatus.Rejected, "Unsupported browser tool.", Failure: FailureKind.Validation);
            }
        }
        catch (OperationCanceledException) when (context.Cancellation.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is RejectedRequest or InvalidOperationException or Win32Exception or JsonException or IOException)
        {
            return new ToolResult(ExecutionStatus.ExecutionFailed, ex.Message, Failure: FailureKind.Execution);
        }
    }

    internal static string SerializeInspectModelData(BrowserInspectResult res, int maxBytes = 16384)
    {
        var elements = (res.InteractiveElements ?? []).ToList();
        var consoleErrors = (res.ConsoleErrors ?? []).ToList();
        string text = res.SummaryText;

        string BuildJson() => JsonSerializer.Serialize(new
        {
            url = res.Url,
            title = res.Title,
            readyState = res.ReadyState,
            elementCount = res.ElementCount,
            redacted = res.OutputRedacted,
            consoleErrors,
            text,
            elements = elements.Select(e => new
            {
                tag = e.Tag,
                role = e.Role,
                id = e.Id,
                name = e.Name,
                text = e.Text,
                href = e.Href,
                valuePreview = e.ValuePreview,
                selector = e.Selector,
                disabled = e.Disabled,
                inputType = e.InputType
            })
        });

        string json = BuildJson();
        if (Encoding.UTF8.GetByteCount(json) <= maxBytes) return json;

        if (text.Length > 2048)
        {
            text = text[..2048];
            json = BuildJson();
        }
        while (elements.Count > 0 && Encoding.UTF8.GetByteCount(json) > maxBytes)
        {
            elements.RemoveAt(elements.Count - 1);
            json = BuildJson();
        }
        while (consoleErrors.Count > 0 && Encoding.UTF8.GetByteCount(json) > maxBytes)
        {
            consoleErrors.RemoveAt(consoleErrors.Count - 1);
            json = BuildJson();
        }
        if (Encoding.UTF8.GetByteCount(json) > maxBytes && text.Length > 256)
        {
            text = text[..256];
            json = BuildJson();
        }
        return json;
    }
}
