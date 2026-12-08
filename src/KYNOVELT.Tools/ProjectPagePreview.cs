using System.Net;
using System.Text;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using KYNOVELT.Core;

namespace KYNOVELT.Tools;

internal sealed record ProjectPageSnapshot(string RelativePath, string FileSha256, string PreviewSha256, string Marker,
    string Html, int StyleSheets, int Images, int Omitted);

internal static class ProjectPagePreview
{
    internal const int MaximumNodes = 4000;
    internal const int MaximumSnapshotBytes = 900 * 1024;
    private const int MaximumStyleBytes = 128 * 1024;
    private const int MaximumImageBytes = 192 * 1024;
    private const int MaximumTotalImageBytes = 384 * 1024;
    private const int MaximumResources = 24;
    private const string ContentPolicy = "default-src 'none'; style-src 'unsafe-inline'; img-src data:; base-uri 'none'; form-action 'none'; frame-src 'none'; object-src 'none'";

    private static readonly HashSet<string> Elements = new(StringComparer.Ordinal)
    {
        "a", "abbr", "address", "article", "aside", "b", "blockquote", "br", "caption", "cite", "code", "col", "colgroup",
        "dd", "del", "details", "div", "dl", "dt", "em", "figcaption", "figure", "footer", "h1", "h2", "h3", "h4", "h5", "h6",
        "header", "hr", "i", "img", "ins", "kbd", "li", "main", "mark", "nav", "ol", "p", "pre", "q", "s", "samp",
        "section", "small", "span", "strong", "sub", "summary", "sup", "table", "tbody", "td", "tfoot", "th", "thead", "time",
        "tr", "u", "ul", "var", "wbr"
    };

    private static readonly HashSet<string> Void = new(StringComparer.Ordinal) { "br", "col", "hr", "img", "wbr" };
    private static readonly HashSet<string> Attributes = new(StringComparer.Ordinal)
    {
        "id", "class", "style", "lang", "dir", "title", "alt", "height", "width", "scope", "rowspan", "colspan", "span",
        "open", "start", "reversed", "datetime", "aria-label", "aria-hidden", "role"
    };

    internal static bool Supports(string relativePath) =>
        Path.GetExtension(relativePath).ToLowerInvariant() is ".html" or ".htm";

    internal static ProjectPageSnapshot Prepare(AuthorizedWorkspace workspace, ProjectEditorDocument original,
        Func<string, bool>? knownCredential = null, CancellationToken token = default, string? siteRoot = null)
    {
        if (!Supports(original.RelativePath)) throw new RejectedRequest("Choose a saved HTML file.");
        var current = ProjectEditor.Open(workspace, original.RelativePath, knownCredential, token);
        if (!original.SameVersion(current))
            throw new RejectedRequest("The saved page changed. Check disk and reload it before previewing.");
        if (siteRoot != null && !AuthorizedWorkspace.Within(current.Path, siteRoot))
            throw new RejectedRequest("The selected page is outside the website entry folder.");
        return new Projection(workspace, current, knownCredential, token, siteRoot).Build();
    }

    private sealed class Projection(AuthorizedWorkspace scope, ProjectEditorDocument source,
        Func<string, bool>? knownCredential, CancellationToken token, string? siteRoot)
    {
        private readonly StringBuilder html = new();
        private int visited, styles, styleBytes, images, imageBytes, omitted, reads;

        public ProjectPageSnapshot Build()
        {
            var page = new HtmlParser().ParseDocument(source.Text);
            var marker = Guid.NewGuid().ToString("N");
            Append("<!doctype html><html");
            if (page.DocumentElement is { } root) CopyAttributes(root, basicOnly: true);
            Append("><head><meta charset=\"utf-8\"><meta http-equiv=\"Content-Security-Policy\" content=\"" + ContentPolicy +
                "\"><meta name=\"referrer\" content=\"no-referrer\"><meta name=\"kynovelt-preview\" content=\"" + marker +
                "\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">");
            Append("<title>" + Encode(page.Title ?? "") + "</title>");
            if (page.Head is { } head)
                foreach (var item in head.Children)
                    AppendStyleOrOmit(item);
            Append("</head><body");
            if (page.Body is { } body) CopyAttributes(body);
            Append(">");
            if (page.Body is { } content)
                foreach (var child in content.ChildNodes) AddNode(child, 1);
            Append("</body></html>");
            var projected = html.ToString();
            byte[] bytes = Encoding.UTF8.GetBytes(projected);
            if (bytes.Length > MaximumSnapshotBytes) throw new RejectedRequest("The browser preview is too large.");
            return new(source.RelativePath, source.Sha256, EntryContent.Hash(bytes), marker, projected, styles, images, omitted);
        }

        private void AppendStyleOrOmit(IElement item)
        {
            Visit(1);
            if (item.LocalName == "title") return;
            if (item.LocalName == "meta" && item.GetAttribute("http-equiv") == null) return;
            if (item.LocalName == "style") { AddStyle(item.TextContent); return; }
            if (item.LocalName == "link" && string.Equals(item.GetAttribute("rel"), "stylesheet", StringComparison.OrdinalIgnoreCase))
            {
                if (TryRead(item.GetAttribute("href"), [".css"], MaximumStyleBytes, out var loaded))
                {
                    try
                    {
                        var text = EntryContent.Decode(loaded).Text;
                        ProjectEditor.DemandSafeText(text, knownCredential);
                        AddStyle(text);
                        return;
                    }
                    catch (RejectedRequest) { }
                }
            }
            omitted++;
        }

        private void AddStyle(string css)
        {
            int length = Encoding.UTF8.GetByteCount(css);
            if (length > MaximumStyleBytes - styleBytes)
                throw new RejectedRequest("The page's stylesheets exceed the preview byte limit.");
            styleBytes += length;
            styles++;
            Append("<style>" + css.Replace("<", "\\3c ", StringComparison.Ordinal) + "</style>");
        }

        private void AddNode(INode node, int depth)
        {
            Visit(depth);
            if (node is IText text) { Append(Encode(text.Data)); return; }
            if (node is not IElement item) return;
            if (item.NamespaceUri != "http://www.w3.org/1999/xhtml" || !Elements.Contains(item.LocalName))
            {
                omitted++;
                return;
            }

            string tag = item.LocalName;
            string? image = tag == "img" ? ResolveImage(item.GetAttribute("src")) : null;
            Append("<" + tag);
            CopyAttributes(item);
            if (image != null) Append(" src=\"" + image + "\"");
            if (tag == "a" && item.GetAttribute("href") is { Length: > 1 } href)
            {
                if (href[0] == '#' && href[1..].All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
                    Append(" href=\"" + href + "\"");
                else omitted++;
            }
            Append(">");
            if (Void.Contains(tag)) return;
            foreach (var child in item.ChildNodes) AddNode(child, depth + 1);
            Append("</" + tag + ">");
        }

        private void CopyAttributes(IElement item, bool basicOnly = false)
        {
            foreach (var attribute in item.Attributes)
                if (Attributes.Contains(attribute.LocalName) && (!basicOnly || attribute.LocalName is "lang" or "dir" or "class" or "id" or "style") &&
                    attribute.Value.Length <= 4096)
                    Append(" " + attribute.LocalName + "=\"" + Encode(attribute.Value) + "\"");
                else if (attribute.LocalName is not ("href" or "src")) omitted++;
        }

        private string? ResolveImage(string? resource)
        {
            if (TryRead(resource, [".png", ".jpg", ".jpeg", ".gif", ".webp"], MaximumImageBytes, out var bytes) &&
                bytes.Length <= MaximumTotalImageBytes - imageBytes && ImageMime(bytes) is { } mime)
            {
                imageBytes += bytes.Length;
                images++;
                return $"data:{mime};base64,{Convert.ToBase64String(bytes)}";
            }
            omitted++;
            return null;
        }

        private bool TryRead(string? resource, string[] extensions, int limit, out byte[] bytes)
        {
            bytes = [];
            if (resource is not { Length: > 0 and <= 180 } || reads >= MaximumResources) return false;
            string relative;
            if (siteRoot != null)
            {
                if (!ProjectWebsite.TryLocalPath(scope, siteRoot, source.RelativePath, resource.Trim(),
                    knownCredential ?? (_ => false), out relative)) return false;
            }
            else
            {
                string value = Uri.UnescapeDataString(resource.Trim());
                if (value.StartsWith("./", StringComparison.Ordinal)) value = value[2..];
                if (value.Length == 0 || value[0] == '/' || value.IndexOfAny(['\\', ':', '#', '?', '%']) >= 0 ||
                    value.Split('/').Any(part => part is "." or ".." or "")) return false;
                relative = Path.Combine(Path.GetDirectoryName(source.RelativePath) ?? "", value);
            }
            if (!extensions.Contains(Path.GetExtension(relative), StringComparer.OrdinalIgnoreCase)) return false;

            reads++;
            try
            {
                string path = ProjectIndexer.ResolveProjectPath(scope, relative);
                if (ProjectIndexer.IsSecretFileName(relative) || knownCredential?.Invoke(relative) == true) return false;
                using var lease = new EntryLease();
                using var file = WindowsEntries.Open(scope.Parent(lease, path), Path.GetFileName(path), WindowsEntries.Read, false,
                    share: FileShare.Read)!;
                EntryLease.Check(file, path, false);
                WindowsEntries.RequireDefaultStream(file);
                bytes = EntryContent.Read(file, limit, token);
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or RejectedRequest or ArgumentException)
            {
                return false;
            }
        }

        private void Visit(int depth)
        {
            token.ThrowIfCancellationRequested();
            if (++visited > MaximumNodes || depth > 64) throw new RejectedRequest("The page exceeds the preview DOM limits.");
        }

        private void Append(string text)
        {
            if (text.Length > MaximumSnapshotBytes - html.Length) throw new RejectedRequest("The browser preview is too large.");
            html.Append(text);
        }
    }

    private static string Encode(string text) => WebUtility.HtmlEncode(text);

    internal static string? ImageMime(byte[] bytes)
    {
        var image = bytes.AsSpan();
        if (image.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) return "image/png";
        if (image.StartsWith(new byte[] { 255, 216, 255 })) return "image/jpeg";
        if (image.StartsWith("GIF87a"u8) || image.StartsWith("GIF89a"u8)) return "image/gif";
        if (image.Length >= 12 && image.StartsWith("RIFF"u8) && image[8..].StartsWith("WEBP"u8)) return "image/webp";
        return null;
    }
}
