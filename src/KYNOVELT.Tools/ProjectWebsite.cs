using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using KYNOVELT.Core;
using Microsoft.Win32.SafeHandles;

namespace KYNOVELT.Tools;

internal sealed record WebsiteIssue(string Page, string Problem, string? Target)
{
    public string Display => Target == null ? $"{Page} · {Problem}" : $"{Page} · {Problem} · {Target}";
}

internal sealed record WebsiteReport(string Entry, IReadOnlyList<string> Pages, int Stylesheets, int Images,
    int ExternalLinks, IReadOnlyList<WebsiteIssue> Issues, int IssueCount, string Snapshot)
{
    public bool Ready => IssueCount == 0;
}

internal sealed record WebsitePreview(WebsiteReport Report, string? SelectedPage, ProjectPageSnapshot? Page, string? RenderNotice);

internal static partial class ProjectWebsite
{
    private const int MaximumPages = 12;
    private const int MaximumFiles = 36;
    private const int MaximumReferences = 128;
    private const int MaximumElements = 16_000;
    private const int MaximumBytes = 3 * 1024 * 1024;
    private const int MaximumIssues = 16;
    private static readonly StringComparer Paths = StringComparer.Ordinal;
    private static readonly HashSet<string> Active = new(StringComparer.Ordinal)
        { "script", "form", "iframe", "frame", "embed", "object", "base", "video", "audio", "picture", "svg", "canvas", "template" };
    private static readonly HashSet<string> RasterExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".png", ".jpg", ".jpeg", ".gif", ".webp" };

    [GeneratedRegex(@"(?:\b(?:url|(?:-webkit-)?image-set|src)\s*\(|@\s*import\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex CssResource();

    internal static string ResolveEntry(AuthorizedWorkspace scope, string entry, Func<string, bool> containsSecret)
    {
        if (string.IsNullOrWhiteSpace(entry) || !ProjectPagePreview.Supports(entry))
            throw new RejectedRequest("Choose a saved HTML entry page.");
        if (entry.Length > 180 || IsPrivate(entry, containsSecret))
            throw new RejectedRequest("The website entry path is outside the supported review surface.");
        return ProjectIndexer.ResolveProjectPath(scope, entry);
    }

    internal static WebsiteReport Check(AuthorizedWorkspace scope, string entry, Func<string, bool> containsSecret,
        CancellationToken token = default)
    {
        string path = ResolveEntry(scope, entry, containsSecret);
        using var scan = new Scan(scope, Path.GetDirectoryName(path)!, containsSecret, token);
        return scan.Run(Relative(scope, path));
    }

    internal static WebsitePreview PreparePreview(AuthorizedWorkspace scope, string entry, string selectedPage,
        ProjectEditorDocument? expectedEntry, Func<string, bool> containsSecret, CancellationToken token)
    {
        string path = ResolveEntry(scope, entry, containsSecret);
        string root = Path.GetDirectoryName(path)!;
        using var scan = new Scan(scope, root, containsSecret, token);
        var report = scan.Run(Relative(scope, path));
        if (expectedEntry != null && !expectedEntry.SameVersion(ProjectEditor.Open(scope, entry, containsSecret, token)))
            throw new RejectedRequest("The entry changed on disk. Reload the saved file before opening its website preview.");
        string? chosen = report.Pages.Contains(selectedPage, Paths) ? selectedPage : report.Pages.FirstOrDefault();
        if (chosen == null) return new(report, null, null, null);
        try
        {
            // The scan holds the observed files against writes until the projection is frozen.
            var original = ProjectEditor.Open(scope, chosen, containsSecret, token);
            return new(report, chosen, ProjectPagePreview.Prepare(scope, original, containsSecret, token, root), null);
        }
        catch (RejectedRequest error) { return new(report, chosen, null, error.Message); }
    }

    private static string Relative(AuthorizedWorkspace scope, string path) =>
        Path.GetRelativePath(scope.Root, path).Replace('\\', '/');

    private static bool IsPrivate(string path, Func<string, bool> containsSecret) =>
        ProjectIndexer.IsSecretFileName(path) || EntryContent.LooksSecret(path) || containsSecret(path);

    internal static bool TryLocalPath(AuthorizedWorkspace scope, string root, string page, string candidate,
        Func<string, bool> containsSecret, out string path)
    {
        path = "";
        candidate = Uri.UnescapeDataString(candidate);
        if (candidate.StartsWith('/') || candidate.IndexOfAny(['\\', ':', '%', '?', '#']) >= 0 ||
            candidate.Any(char.IsControl))
            return false;
        try
        {
            string current = Path.Combine(scope.Root, page);
            string full = candidate.Length == 0 ? current : Path.GetFullPath(candidate, Path.GetDirectoryName(current)!);
            string relative = Relative(scope, full);
            if (!AuthorizedWorkspace.Within(full, root) || relative.Length > 180 || IsPrivate(relative, containsSecret))
                return false;
            ProjectIndexer.ResolveProjectPath(scope, relative);
            path = relative;
            return true;
        }
        catch (Exception error) when (error is ArgumentException or RejectedRequest or IOException)
        {
            return false;
        }
    }

    private sealed class Scan(AuthorizedWorkspace scope, string root, Func<string, bool> containsSecret, CancellationToken token)
        : IDisposable
    {
        private readonly EntryLease lease = new();
        private readonly List<SafeFileHandle> files = [];
        private readonly Dictionary<string, string> stamps = new(Paths);
        private readonly Dictionary<string, HashSet<string>?> pages = new(Paths);
        private readonly Dictionary<string, bool> styles = new(Paths);
        private readonly Dictionary<string, bool> images = new(Paths);
        private readonly List<(string From, string Path, string Fragment)> anchors = [];
        private readonly Queue<string> pending = new();
        private readonly List<WebsiteIssue> issues = [];
        private int bytes, references, elements, issueCount, externalLinks;

        internal WebsiteReport Run(string entry)
        {
            Enqueue(entry);
            while (pending.TryDequeue(out string? page))
            {
                token.ThrowIfCancellationRequested();
                InspectPage(page);
            }

            foreach (var (from, path, fragment) in anchors)
                if (pages.TryGetValue(path, out var ids) && ids != null && !ids.Contains(fragment))
                    AddIssue(from, "Missing fragment", path + "#" + fragment);

            var readable = pages.Where(pair => pair.Value != null).Select(pair => pair.Key).ToArray();
            var observed = new
            {
                entry, readable, files = stamps.OrderBy(pair => pair.Key, Paths).ToArray(),
                issues, issueCount, externalLinks
            };
            string snapshot = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(observed)));
            return new(entry, readable, styles.Count(pair => pair.Value), images.Count(pair => pair.Value),
                externalLinks, issues.AsReadOnly(), issueCount, snapshot);
        }

        private void InspectPage(string page)
        {
            var source = ReadText(page, EntryContent.MaxTextFile);
            if (source == null)
            {
                AddIssue(page, "Page missing, unreadable, or outside limits");
                return;
            }

            var document = new HtmlParser().ParseDocument(source);
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var node in document.All)
            {
                token.ThrowIfCancellationRequested();
                if (++elements > MaximumElements)
                    throw new RejectedRequest("The site exceeds the HTML inspection limit.");
                string tag = node.LocalName;
                if (Active.Contains(tag) || node.HasAttribute("srcset") ||
                    node.Attributes.Any(attribute => attribute.LocalName.StartsWith("on", StringComparison.OrdinalIgnoreCase)) ||
                    tag == "meta" && node.HasAttribute("http-equiv"))
                    AddIssue(page, "Active or unsupported HTML feature");

                if (node.Id is { Length: > 0 } id) ids.Add(id);
                if (tag == "a" && node.GetAttribute("name") is { Length: > 0 } name) ids.Add(name);
                if (node.GetAttribute("style") is { } inline) InspectStyle(page, inline);
                switch (tag)
                {
                    case "a":
                    case "area":
                        if (node.GetAttribute("href") is { } href) InspectLink(page, href);
                        break;
                    case "link":
                        string? rel = node.GetAttribute("rel");
                        if (string.Equals(rel, "stylesheet", StringComparison.OrdinalIgnoreCase))
                            InspectAsset(page, node.GetAttribute("href"), isStyle: true);
                        else if (string.Equals(rel, "icon", StringComparison.OrdinalIgnoreCase))
                            InspectAsset(page, node.GetAttribute("href"), isStyle: false);
                        else if (node.HasAttribute("href"))
                            AddIssue(page, "Unsupported link resource");
                        break;
                    case "img":
                        InspectAsset(page, node.GetAttribute("src"), isStyle: false);
                        break;
                    case "style":
                        InspectStyle(page, node.TextContent);
                        break;
                }
            }
            pages[page] = ids;
        }

        private void Enqueue(string path)
        {
            if (pages.ContainsKey(path)) return;
            if (pages.Count >= MaximumPages)
                throw new RejectedRequest("The site exceeds the page inspection limit.");
            pages.Add(path, null);
            pending.Enqueue(path);
        }

        private void InspectLink(string page, string href)
        {
            CountReference();
            if (Uri.TryCreate(href.Trim(), UriKind.Absolute, out Uri? external) && external.Scheme is "http" or "https" or "mailto" or "tel")
            {
                externalLinks++;
                return;
            }
            if (!TryResolve(page, href, allowFragment: true, out string path, out string fragment) ||
                !ProjectPagePreview.Supports(path))
            {
                AddIssue(page, "Unsupported or out-of-site link");
                return;
            }
            Enqueue(path);
            if (fragment.Length > 0) anchors.Add((page, path, fragment));
        }

        private void InspectAsset(string page, string? value, bool isStyle)
        {
            CountReference();
            if (!TryResolve(page, value, allowFragment: false, out string path, out _) ||
                (isStyle ? !Path.GetExtension(path).Equals(".css", StringComparison.OrdinalIgnoreCase)
                    : !RasterExtensions.Contains(Path.GetExtension(path))))
            {
                AddIssue(page, isStyle ? "Unsupported stylesheet reference" : "Unsupported image reference");
                return;
            }

            var found = isStyle ? styles : images;
            if (!found.TryGetValue(path, out bool valid))
            {
                if (isStyle)
                {
                    var css = ReadText(path, 128 * 1024);
                    valid = css != null;
                    if (css != null) InspectStyle(path, css);
                }
                else
                {
                    var raster = ReadBytes(path, 192 * 1024);
                    valid = raster != null && ProjectPagePreview.ImageMime(raster) != null;
                }
                found.Add(path, valid);
            }
            if (!valid)
                AddIssue(page, isStyle ? "Stylesheet missing or unreadable" : "Image missing, unreadable, or invalid", path);
        }

        private void InspectStyle(string page, string css)
        {
            if (css.Contains('\\') || CssResource().IsMatch(css))
                AddIssue(page, "CSS resource references or escapes require separate verification");
        }

        private bool TryResolve(string page, string? value, bool allowFragment, out string path, out string fragment)
        {
            path = fragment = "";
            if (value == null || value.Length > 180) return false;
            string candidate = value.Trim();
            int hash = candidate.IndexOf('#');
            if (hash >= 0)
            {
                if (!allowFragment) return false;
                fragment = Uri.UnescapeDataString(candidate[(hash + 1)..]);
                if (fragment.Length > 64 || fragment.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')) ||
                    IsPrivate(fragment, containsSecret))
                    return false;
                candidate = candidate[..hash];
            }
            return (candidate.Length != 0 || allowFragment) &&
                TryLocalPath(scope, root, page, candidate, containsSecret, out path);
        }

        private void CountReference()
        {
            if (++references > MaximumReferences)
                throw new RejectedRequest("The site exceeds the link and resource inspection limit.");
        }

        private void AddIssue(string page, string problem, string? target = null)
        {
            issueCount++;
            if (issues.Count < MaximumIssues) issues.Add(new(page, problem, target));
        }

        private string? ReadText(string relative, int limit)
        {
            var content = ReadBytes(relative, limit);
            if (content == null) return null;
            try
            {
                var (text, _, _) = EntryContent.Decode(content);
                ProjectEditor.DemandSafeText(text, containsSecret);
                return text;
            }
            catch (RejectedRequest) { return null; }
        }

        private byte[]? ReadBytes(string relative, int limit)
        {
            token.ThrowIfCancellationRequested();
            if (stamps.Count >= MaximumFiles)
                throw new RejectedRequest("The site exceeds the file inspection limit.");
            SafeFileHandle? handle = null;
            try
            {
                string path = ProjectIndexer.ResolveProjectPath(scope, relative);
                var parent = scope.Parent(lease, path);
                handle = WindowsEntries.Open(parent, Path.GetFileName(path), WindowsEntries.Read, false, share: FileShare.Read)!;
                var entry = EntryLease.Check(handle, path, false);
                WindowsEntries.RequireDefaultStream(handle);
                var data = EntryContent.Read(handle, Math.Min(limit, MaximumBytes - bytes), token);
                bytes += data.Length;
                stamps.Add(relative, entry.Identity + ":" + EntryContent.Hash(data));
                files.Add(handle);
                handle = null;
                return data;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or RejectedRequest)
            {
                return null;
            }
            finally { handle?.Dispose(); }
        }

        public void Dispose()
        {
            foreach (var file in files) file.Dispose();
            lease.Dispose();
        }
    }
}
