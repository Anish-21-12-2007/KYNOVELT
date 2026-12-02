using System.Collections.Concurrent;
using System.Text.Json;

namespace KYNOVELT.Tools;

internal sealed class CodexRpcException(string message) : IOException(message);

// Core stdio framing is shared with offline protocol tests. The production session owns the method allowlist.
internal sealed class CodexRpc
{
    internal const int MaxFrameBytes = 256 * 1024;
    internal const int MaxPending = 8;
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(12);
    private readonly Stream input;
    private readonly Stream output;
    private readonly Action abort;
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> pending = new();
    private readonly SemaphoreSlim slots = new(MaxPending, MaxPending);
    private readonly SemaphoreSlim writer = new(1, 1);
    private readonly CancellationTokenSource lifetime = new();
    private int nextId;
    private int ended;

    internal CodexRpc(Stream input, Stream output, Action abort)
    {
        this.input = input;
        this.output = output;
        this.abort = abort;
        Reader = Task.Run(ReadAsync);
    }

    internal Task Reader { get; }
    internal bool Closed => Volatile.Read(ref ended) != 0;
    internal event Action<string, JsonElement>? Notification;

    internal async Task<JsonElement> RequestAsync(string method, object? parameters, CancellationToken token,
        TimeSpan? timeout = null)
    {
        token.ThrowIfCancellationRequested();
        if (!slots.Wait(0)) throw new CodexRpcException("Too many pending Codex requests.");
        int id = Interlocked.Increment(ref nextId);
        var response = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending.TryAdd(id, response);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
        deadline.CancelAfter(timeout ?? DefaultTimeout);
        try
        {
            object payload = parameters == null ? new { id, method } : new { id, method, @params = parameters };
            await WriteAsync(payload, deadline.Token).ConfigureAwait(false);
            return await response.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Fail();
            token.ThrowIfCancellationRequested();
            throw new CodexRpcException("Codex disconnected or the request deadline expired.");
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            if (e is CodexRpcRejectedException) throw;
            Fail();
            throw new CodexRpcException("Codex disconnected or sent an invalid protocol message.");
        }
        finally
        {
            pending.TryRemove(id, out _);
            slots.Release();
        }
    }

    internal Task InitializedAsync(CancellationToken token) => WriteAsync(new { method = "initialized" }, token);

    internal void Stop() => Fail();

    private async Task WriteAsync(object message, CancellationToken token)
    {
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(message);
        if (body.Length >= MaxFrameBytes) throw new CodexRpcException("Codex request exceeds the protocol limit.");
        Array.Resize(ref body, body.Length + 1);
        body[^1] = (byte)'\n';
        await writer.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            if (Closed) throw new CodexRpcException("Codex disconnected.");
            // Anonymous Windows pipes use synchronous handles. The owner closes the Job Object on timeout.
            await input.WriteAsync(body.AsMemory(), token).AsTask().WaitAsync(token).ConfigureAwait(false);
        }
        finally { writer.Release(); }
    }

    private async Task ReadAsync()
    {
        byte[] chunk = new byte[8192];
        byte[] line = new byte[MaxFrameBytes];
        int length = 0;
        try
        {
            int read;
            while ((read = await output.ReadAsync(chunk.AsMemory(), lifetime.Token).ConfigureAwait(false)) != 0)
            {
                for (int i = 0; i < read; i++)
                {
                    if (chunk[i] == (byte)'\n')
                    {
                        await ReceiveAsync(line.AsMemory(0, length)).ConfigureAwait(false);
                        length = 0;
                    }
                    else
                    {
                        if (length == line.Length) throw new CodexRpcException("Codex frame exceeds the protocol limit.");
                        line[length++] = chunk[i];
                    }
                }
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException or JsonException or InvalidOperationException)
        {
            // Expose only a stable protocol or transport status. Frames and stderr can contain credentials.
        }
        finally { Fail(); }
    }

    private async Task ReceiveAsync(ReadOnlyMemory<byte> frame)
    {
        using var document = JsonDocument.Parse(frame, new JsonDocumentOptions { MaxDepth = 32, AllowDuplicateProperties = false });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new CodexRpcException("Invalid Codex envelope.");
        if (root.TryGetProperty("jsonrpc", out var version) && (version.ValueKind != JsonValueKind.String || version.GetString() != "2.0"))
            throw new CodexRpcException("Invalid Codex protocol version.");
        bool hasId = root.TryGetProperty("id", out var id);
        bool hasResult = root.TryGetProperty("result", out var result);
        bool hasError = root.TryGetProperty("error", out var error);
        if (root.TryGetProperty("method", out var method))
        {
            if (hasError || hasResult || method.ValueKind != JsonValueKind.String || method.GetString() is not { Length: > 0 and <= 160 } name)
                throw new CodexRpcException("Invalid Codex method envelope.");
            if (!hasId)
            {
                Notification?.Invoke(name, root.TryGetProperty("params", out var parameters) ? parameters : default);
                return;
            }
            if (id.ValueKind == JsonValueKind.Number && !id.TryGetInt64(out _) ||
                id.ValueKind == JsonValueKind.String && id.GetString()!.Length is 0 or > 128 ||
                id.ValueKind is not (JsonValueKind.String or JsonValueKind.Number))
                throw new CodexRpcException("Invalid Codex server request ID.");
            // No approvals, external tools, token refresh or interactive requests are enabled on this connection.
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(2));
            await WriteAsync(new { id, error = new { code = -32601, message = "Request not enabled by KYNOVELT." } }, deadline.Token)
                .ConfigureAwait(false);
            return;
        }
        if (!hasId || id.ValueKind != JsonValueKind.Number || !id.TryGetInt32(out int key) || hasResult == hasError)
            throw new CodexRpcException("Invalid Codex response envelope.");
        int errorCode = hasError ? ReadCode(error) : 0;
        if (!pending.TryRemove(key, out var completion)) return;
        if (hasError)
        {
            completion.TrySetException(new CodexRpcRejectedException(errorCode));
            return;
        }
        completion.TrySetResult(result.Clone());
    }

    private static int ReadCode(JsonElement error) => error.ValueKind == JsonValueKind.Object &&
        error.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.Number && code.TryGetInt32(out int value) &&
        error.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String
        ? value : throw new CodexRpcException("Invalid Codex error envelope.");

    private void Fail()
    {
        if (Interlocked.Exchange(ref ended, 1) != 0) return;
        lifetime.Cancel();
        abort();
        foreach (var entry in pending)
            entry.Value.TrySetCanceled(lifetime.Token);
    }
}

internal sealed class CodexRpcRejectedException(int code) : IOException(code switch
{
    -32001 => "Codex is busy. Start a new session to retry.",
    _ => "Codex rejected the request."
});
