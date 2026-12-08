using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using KYNOVELT.Core;

namespace KYNOVELT.Tools;

public sealed class WorkspacePreviewServer : IEmergencyStop, IDisposable
{
    public const int MaxAssetBytes = 32 * 1024 * 1024;
    private const int MaxRequestHeaderBytes = 16 * 1024;

    private static readonly Dictionary<string, string> MimeTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".html"] = "text/html; charset=utf-8",
        [".htm"] = "text/html; charset=utf-8",
        [".css"] = "text/css; charset=utf-8",
        [".js"] = "application/javascript; charset=utf-8",
        [".mjs"] = "application/javascript; charset=utf-8",
        [".cjs"] = "application/javascript; charset=utf-8",
        [".json"] = "application/json; charset=utf-8",
        [".svg"] = "image/svg+xml",
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".webp"] = "image/webp",
        [".gif"] = "image/gif",
        [".ico"] = "image/x-icon",
        [".wasm"] = "application/wasm",
        [".glb"] = "model/gltf-binary",
        [".gltf"] = "model/gltf+json; charset=utf-8",
        [".txt"] = "text/plain; charset=utf-8",
        [".woff2"] = "font/woff2"
    };

    private readonly object gate = new();
    private readonly AuthorizedWorkspace workspace;
    private readonly Func<string, bool> containsSecret;
    private int activeClients;
    private TcpListener? listener;
    private CancellationTokenSource? serverCts;
    private Task? acceptTask;
    private bool emergencyStopped;
    private bool disposed;

    public WorkspacePreviewServer(AuthorizedWorkspace workspace, Func<string, bool>? containsSecret = null)
    {
        this.workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        this.containsSecret = containsSecret ?? (_ => false);
    }

    public AuthorizedWorkspace Workspace => workspace;
    public string WorkspaceRoot => workspace.Root;
    public Uri? BaseUri { get; private set; }
    public int Port { get; private set; }
    public bool IsRunning { get { lock (gate) return listener != null && !emergencyStopped && !disposed; } }
    public bool IsEmergencyStopped { get { lock (gate) return emergencyStopped; } }

    public Uri Start()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (emergencyStopped)
                throw new RejectedRequest("Emergency stop is active.", FailureKind.Cancelled);
            if (listener != null && BaseUri != null)
                return BaseUri;

            using var lease = new EntryLease();
            workspace.Pin(lease);

            var tcp = new TcpListener(IPAddress.Loopback, 0);
            tcp.Start();
            int port = ((IPEndPoint)tcp.LocalEndpoint).Port;
            var cts = new CancellationTokenSource();

            listener = tcp;
            serverCts = cts;
            Port = port;
            var origin = new Uri($"http://127.0.0.1:{port}/{Convert.ToHexString(RandomNumberGenerator.GetBytes(24))}/", UriKind.Absolute);
            BaseUri = origin;
            acceptTask = Task.Run(() => AcceptLoopAsync(tcp, origin, cts.Token));
            return BaseUri;
        }
    }

    public Uri GetUri(string? relativePath = null)
    {
        var baseUri = Start();
        if (string.IsNullOrWhiteSpace(relativePath))
            return baseUri;

        string clean = NormalizeRequestPath(relativePath.Trim(), allowEmptyToIndex: false);
        _ = workspace.Resolve(clean.Replace('/', '\\'));
        return new Uri(baseUri, clean);
    }

    public void Stop()
    {
        TcpListener? tcp;
        CancellationTokenSource? cts;
        lock (gate)
        {
            if (disposed && listener == null) return;
            emergencyStopped = true;
            tcp = listener;
            cts = serverCts;
            listener = null;
            serverCts = null;
            BaseUri = null;
            Port = 0;
        }

        try { cts?.Cancel(); } catch { }
        try { tcp?.Stop(); } catch { }
        try { cts?.Dispose(); } catch { }
    }

    public void ResetEmergencyStop()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            emergencyStopped = false;
        }
    }

    public void Dispose()
    {
        Task? pendingAccept;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            pendingAccept = acceptTask;
            acceptTask = null;
        }

        Stop();
        if (pendingAccept != null)
        {
            try { pendingAccept.Wait(TimeSpan.FromMilliseconds(500)); } catch { }
        }
    }

    private async Task AcceptLoopAsync(TcpListener tcp, Uri origin, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            TcpClient? client = null;
            try
            {
                client = await tcp.AcceptTcpClientAsync(token).ConfigureAwait(false);
                if (Interlocked.Increment(ref activeClients) > 6)
                {
                    Interlocked.Decrement(ref activeClients);
                    client.Dispose();
                    continue;
                }
                _ = ServeClientAsync(client, origin, token);
            }
            catch (OperationCanceledException) { client?.Dispose(); break; }
            catch (ObjectDisposedException) { client?.Dispose(); break; }
            catch (SocketException) { client?.Dispose(); if (token.IsCancellationRequested) break; }
            catch { client?.Dispose(); }
        }
    }

    private async Task ServeClientAsync(TcpClient client, Uri origin, CancellationToken token)
    {
        try { await HandleClientAsync(client, origin, token).ConfigureAwait(false); }
        finally { Interlocked.Decrement(ref activeClients); }
    }

    private async Task HandleClientAsync(TcpClient client, Uri origin, CancellationToken serverToken)
    {
        using var owned = client;
        owned.ReceiveTimeout = 5000;
        owned.SendTimeout = 5000;

        try
        {
            using var stream = owned.GetStream();
            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
            readCts.CancelAfter(TimeSpan.FromSeconds(5));

            string? headerText = await ReadHttpHeaderAsync(stream, readCts.Token).ConfigureAwait(false);
            if (string.IsNullOrEmpty(headerText))
            {
                await WriteStatusAsync(stream, 400, "Bad Request", "Empty request.", isHead: false, readCts.Token).ConfigureAwait(false);
                return;
            }

            string[] lines = headerText.Split(["\r\n", "\n"], StringSplitOptions.None);
            string firstLine = lines[0];
            string[] parts = firstLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 3 || parts[2] != "HTTP/1.1")
            {
                await WriteStatusAsync(stream, 400, "Bad Request", "Malformed request line.", isHead: false, readCts.Token).ConfigureAwait(false);
                return;
            }

            string method = parts[0].ToUpperInvariant();
            if (method is not ("GET" or "HEAD"))
            {
                await WriteStatusAsync(stream, 405, "Method Not Allowed", "Only GET and HEAD are supported.", isHead: false, readCts.Token).ConfigureAwait(false);
                return;
            }

            bool isHead = method == "HEAD";
            string rawTarget = parts[1];
            int queryIndex = rawTarget.IndexOfAny(['?', '#']);
            string pathPart = queryIndex >= 0 ? rawTarget[..queryIndex] : rawTarget;
            var hosts = lines.Skip(1).Where(line => line.StartsWith("Host:", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (hosts.Length != 1 || hosts[0][5..].Trim() != origin.Authority ||
                !pathPart.StartsWith(origin.AbsolutePath, StringComparison.Ordinal) ||
                lines.Any(line => line.StartsWith("Origin:", StringComparison.OrdinalIgnoreCase) &&
                    line[7..].Trim() != origin.GetLeftPart(UriPartial.Authority)) ||
                lines.Any(line => line.StartsWith("Sec-Fetch-Site:", StringComparison.OrdinalIgnoreCase) &&
                    line[15..].Trim() is not ("none" or "same-origin")))
            {
                await WriteStatusAsync(stream, 403, "Forbidden", "Preview session is not authorized.", isHead, readCts.Token).ConfigureAwait(false);
                return;
            }
            pathPart = pathPart[origin.AbsolutePath.Length..];

            var (statusCode, statusText, mimeType, bodyBytes, errorMessage) = ResolveAsset(pathPart, serverToken);
            if (statusCode != 200 || bodyBytes == null)
            {
                await WriteStatusAsync(stream, statusCode, statusText, errorMessage ?? statusText, isHead, readCts.Token).ConfigureAwait(false);
                return;
            }

            string responseHeader =
                "HTTP/1.1 200 OK\r\n" +
                $"Content-Type: {mimeType}\r\n" +
                $"Content-Length: {bodyBytes.Length}\r\n" +
                "X-Content-Type-Options: nosniff\r\n" +
                "Referrer-Policy: no-referrer\r\n" +
                "Cross-Origin-Resource-Policy: same-origin\r\n" +
                "Permissions-Policy: camera=(), microphone=(), geolocation=(), display-capture=(), payment=()\r\n" +
                "Content-Security-Policy: default-src 'none'; sandbox allow-scripts allow-same-origin; script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; font-src 'self'; media-src 'self'; connect-src 'self'; frame-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'; worker-src 'none'\r\n" +
                "Cache-Control: no-store\r\n" +
                "Connection: close\r\n\r\n";

            byte[] headerBytes = Encoding.ASCII.GetBytes(responseHeader);
            await stream.WriteAsync(headerBytes, readCts.Token).ConfigureAwait(false);
            if (!isHead && bodyBytes.Length > 0)
                await stream.WriteAsync(bodyBytes, readCts.Token).ConfigureAwait(false);
            await stream.FlushAsync(readCts.Token).ConfigureAwait(false);
        }
        catch { }
    }

    private (int StatusCode, string StatusText, string MimeType, byte[]? Bytes, string? ErrorMessage) ResolveAsset(
        string rawPath,
        CancellationToken token)
    {
        if (IsEmergencyStopped)
            return (503, "Service Unavailable", "text/plain; charset=utf-8", null, "Emergency stop is active.");

        string relative;
        try
        {
            relative = NormalizeRequestPath(rawPath, allowEmptyToIndex: true);
        }
        catch (RejectedRequest ex)
        {
            return (403, "Forbidden", "text/plain; charset=utf-8", null, ex.Message);
        }

        string? resolvedPath;
        try
        {
            string winRel = relative.Replace('/', '\\');
            resolvedPath = workspace.Resolve(winRel);
        }
        catch (RejectedRequest ex)
        {
            return (403, "Forbidden", "text/plain; charset=utf-8", null, ex.Message);
        }

        // If the URL omitted trailing slash for an existing directory inside workspace, map to index.html.
        if (Directory.Exists(resolvedPath))
        {
            string subIndexRel = relative.TrimEnd('/') + "/index.html";
            try
            {
                resolvedPath = workspace.Resolve(subIndexRel.Replace('/', '\\'));
            }
            catch (RejectedRequest ex)
            {
                return (403, "Forbidden", "text/plain; charset=utf-8", null, ex.Message);
            }
        }

        try
        {
            if (!MimeTypes.TryGetValue(Path.GetExtension(resolvedPath), out var mime) || ProjectIndexer.IsSecretFileName(resolvedPath) ||
                containsSecret(relative) || EntryContent.LooksSecret(relative))
                throw new RejectedRequest("Unsupported or private preview asset.");
            using var lease = new EntryLease();
            var parent = workspace.Parent(lease, resolvedPath);
            using var file = WindowsEntries.Open(parent, Path.GetFileName(resolvedPath), WindowsEntries.Read,
                directory: false, optional: true, share: FileShare.Read);
            if (file == null)
                return (404, "Not Found", "text/plain; charset=utf-8", null, "File not found.");

            var info = EntryLease.Check(file, resolvedPath, directory: false);
            WindowsEntries.RequireDefaultStream(file);

            if (info.Length > MaxAssetBytes)
                return (413, "Payload Too Large", "text/plain; charset=utf-8", null, "Asset exceeds maximum preview size.");

            bool text = mime.Contains("charset=", StringComparison.Ordinal) || mime == "image/svg+xml";
            byte[] bytes = EntryContent.Read(file, text ? 4 * 1024 * 1024 : MaxAssetBytes, token);
            if (text)
            {
                string decoded = EntryContent.Decode(bytes).Text;
                if (containsSecret(decoded) || EntryContent.LooksSecret(decoded)) throw new RejectedRequest("Private content is not served.");
            }
            return (200, "OK", mime, bytes, null);
        }
        catch (RejectedRequest ex)
        {
            return (403, "Forbidden", "text/plain; charset=utf-8", null, ex.Message);
        }
        catch (FileNotFoundException)
        {
            return (404, "Not Found", "text/plain; charset=utf-8", null, "File not found.");
        }
        catch (DirectoryNotFoundException)
        {
            return (404, "Not Found", "text/plain; charset=utf-8", null, "Directory not found.");
        }
        catch (IOException)
        {
            return (404, "Not Found", "text/plain; charset=utf-8", null, "Unable to open requested workspace file.");
        }
        catch (UnauthorizedAccessException)
        {
            return (403, "Forbidden", "text/plain; charset=utf-8", null, "Access denied.");
        }
    }

    private static string NormalizeRequestPath(string rawPath, bool allowEmptyToIndex)
    {
        if (string.IsNullOrEmpty(rawPath))
            return allowEmptyToIndex ? "index.html" : throw new RejectedRequest("Empty path.");

        if (rawPath.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            rawPath.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            rawPath.StartsWith("//", StringComparison.Ordinal))
        {
            throw new RejectedRequest("Absolute or protocol-relative URLs are not permitted.");
        }

        string decoded;
        try
        {
            decoded = Uri.UnescapeDataString(rawPath);
        }
        catch (UriFormatException)
        {
            throw new RejectedRequest("Invalid URL encoding.");
        }

        if (decoded.Length > 260 || decoded.IndexOfAny(['\\', ':', '\0']) >= 0 || decoded.Any(char.IsControl))
            throw new RejectedRequest("Invalid characters in request path.");

        string trimmed = decoded.TrimStart('/');
        if (trimmed.Length == 0)
            return allowEmptyToIndex ? "index.html" : throw new RejectedRequest("Path cannot be empty.");

        if (trimmed.EndsWith('/'))
        {
            if (!allowEmptyToIndex)
                throw new RejectedRequest("Expected a file path.");
            trimmed += "index.html";
        }

        string[] segments = trimmed.Split('/');
        foreach (string seg in segments)
        {
            if (seg.Length == 0 || seg is "." or "..")
                throw new RejectedRequest("Path traversal segments are not permitted.");
        }

        return string.Join('/', segments);
    }

    private static async Task<string?> ReadHttpHeaderAsync(NetworkStream stream, CancellationToken token)
    {
        byte[] buf = new byte[4096];
        using var ms = new MemoryStream();
        while (ms.Length < MaxRequestHeaderBytes)
        {
            int read = await stream.ReadAsync(buf, token).ConfigureAwait(false);
            if (read <= 0) break;
            ms.Write(buf, 0, read);
            string text = Encoding.ASCII.GetString(ms.GetBuffer(), 0, (int)ms.Length);
            int idx = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (idx >= 0) return text[..idx];
            int lfIdx = text.IndexOf("\n\n", StringComparison.Ordinal);
            if (lfIdx >= 0) return text[..lfIdx];
        }
        return null;
    }

    private static async Task WriteStatusAsync(
        NetworkStream stream,
        int code,
        string statusText,
        string body,
        bool isHead,
        CancellationToken token)
    {
        byte[] bodyBytes = Encoding.UTF8.GetBytes(body);
        string header =
            $"HTTP/1.1 {code} {statusText}\r\n" +
            "Content-Type: text/plain; charset=utf-8\r\n" +
            $"Content-Length: {bodyBytes.Length}\r\n" +
            "X-Content-Type-Options: nosniff\r\n" +
            "Cache-Control: no-store\r\n" +
            "Connection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(header), token).ConfigureAwait(false);
        if (!isHead)
            await stream.WriteAsync(bodyBytes, token).ConfigureAwait(false);
        await stream.FlushAsync(token).ConfigureAwait(false);
    }
}
