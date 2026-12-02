using System.Net;
using System.Net.Sockets;
using System.Text;

namespace KYNOVELT.Providers;

// Bind the ephemeral socket before opening the browser. Only the exact origin-form
// callback on this loopback host is eligible for OAuth transaction validation.
internal sealed class ChatGptLoopback : IDisposable
{
    private const string Path = "/auth/callback";
    private readonly TcpListener listener = new(IPAddress.Loopback, 0) { ExclusiveAddressUse = true };
    public Uri Redirect { get; }

    public ChatGptLoopback()
    {
        listener.Start(4);
        Redirect = new($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}{Path}");
    }

    public async Task<(string Code, string Client)> ReceiveAsync(ChatGptAttempt attempt, CancellationToken token, ChatGptDiagnostics? diagnostics = null)
    {
        bool reportedRoute = false, reportedTransaction = false;
        while (true)
        {
            using var socket = await listener.AcceptTcpClientAsync(token);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(3));
            try
            {
                using var stream = socket.GetStream();
                string header = await ReadHeaderAsync(stream, deadline.Token);
                var query = GetQuery(header, Redirect.Authority);
                try
                {
                    var result = query == null ? null : attempt.Accept(query);
                    await TryRespondAsync(stream, result != null, deadline.Token);
                    if (result is { } callback) return callback;
                    if (query == null && !reportedRoute || query != null && !reportedTransaction)
                    {
                        diagnostics?.RejectedCallback(query != null);
                        if (query == null) reportedRoute = true;
                        else reportedTransaction = true;
                    }
                }
                catch (ChatGptFailure)
                {
                    await TryRespondAsync(stream, false, deadline.Token);
                    throw;
                }
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            catch (IOException) { }
        }
    }

    internal static string? GetQuery(string header, string authority)
    {
        var lines = header.Split("\r\n", StringSplitOptions.None);
        var request = lines[0].Split(' ');
        if (request.Length != 3 || request[0] != "GET" || request[2] != "HTTP/1.1" ||
            !request[1].StartsWith(Path + "?", StringComparison.Ordinal) || request[1].Contains('#')) return null;
        var hosts = lines.Skip(1).Where(s => s.StartsWith("Host:", StringComparison.OrdinalIgnoreCase)).ToArray();
        return hosts.Length == 1 && hosts[0][5..].Trim() == authority ? request[1][(Path.Length + 1)..] : null;
    }

    private static async Task<string> ReadHeaderAsync(Stream stream, CancellationToken token)
    {
        var headers = new byte[8192];
        int offset = 0;
        while (offset < headers.Length)
        {
            int read = await stream.ReadAsync(headers.AsMemory(offset), token);
            if (read == 0) break;
            offset += read;
            int end = headers.AsSpan(0, offset).IndexOf("\r\n\r\n"u8);
            if (end >= 0) return Encoding.ASCII.GetString(headers, 0, end);
        }
        return "";
    }

    private static async Task RespondAsync(Stream stream, bool accepted, CancellationToken token)
    {
        var body = accepted ? "Authorization received. Return to KYNOVELT for verification." :
            "This callback was not accepted. Return to KYNOVELT.";
        string status = accepted ? "200 OK" : "400 Bad Request";
        string response = $"HTTP/1.1 {status}\r\nContent-Type: text/plain; charset=utf-8\r\n" +
            $"Cache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nConnection: close\r\nContent-Length: {body.Length}\r\n\r\n{body}";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(response), token);
    }

    private static async Task TryRespondAsync(Stream stream, bool accepted, CancellationToken token)
    {
        try { await RespondAsync(stream, accepted, token); }
        catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
    }

    public void Dispose() => listener.Stop();
}
