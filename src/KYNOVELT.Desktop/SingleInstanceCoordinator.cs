using System.IO;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace KYNOVELT.Desktop;

internal sealed class SingleInstanceCoordinator : IDisposable
{
    internal const string ActivateToken = "ACTIVATE";
    internal const int MaxActivationMessageBytes = 64;

    private readonly Mutex mutex;
    private readonly string pipeName;
    private readonly CancellationTokenSource cancel = new();
    private readonly Task? serverLoop;
    private bool disposed;

    public event Action? ActivationRequested;

    private SingleInstanceCoordinator(Mutex mutex, string pipeName)
    {
        this.mutex = mutex;
        this.pipeName = pipeName;
        serverLoop = Task.Run(() => ListenAsync(cancel.Token));
    }

    public static bool IsPracticeProcessArgs(string[] args) =>
        args.Length == 2 &&
        args[0] == GraphicalWindows.PracticeSwitch &&
        Guid.TryParseExact(args[1], "N", out _);

    public static bool TryAcquirePrimary(
        string[] args,
        out SingleInstanceCoordinator? coordinator,
        string? scopeSuffix = null)
    {
        coordinator = null;
        if (IsPracticeProcessArgs(args))
            return true;

        string id = BuildUserScopeId(scopeSuffix);
        string mutexName = $"Local\\KYNOVELT.SingleInstance.{id}";
        string pipe = $"KYNOVELT.Activate.{id}";

        var mtx = new Mutex(initiallyOwned: true, mutexName, out bool createdNew);
        if (createdNew)
        {
            coordinator = new SingleInstanceCoordinator(mtx, pipe);
            return true;
        }

        mtx.Dispose();
        TrySignalPrimary(pipe);
        return false;
    }

    internal static T WithLegacyInstanceGuard<T>(Func<T> migrate)
    {
        using var legacy = new Mutex(false, $"Local\\AURA.SingleInstance.{BuildUserScopeId()}");
        bool held;
        try { held = legacy.WaitOne(0); }
        catch (AbandonedMutexException) { held = true; }
        if (!held) throw new IOException("Close the previous desktop application before migrating its local data.");
        try { return migrate(); }
        finally { legacy.ReleaseMutex(); }
    }

    internal static bool TrySignalPrimary(string pipeName, int timeoutMs = 1000)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            client.Connect(timeoutMs);
            byte[] payload = Encoding.UTF8.GetBytes(ActivateToken + "\n");
            client.Write(payload, 0, payload.Length);
            client.Flush();
            return true;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static bool ValidateActivationPayload(ReadOnlySpan<byte> utf8Bytes)
    {
        if (utf8Bytes.IsEmpty || utf8Bytes.Length > MaxActivationMessageBytes)
            return false;
        string text = Encoding.UTF8.GetString(utf8Bytes).TrimEnd('\r', '\n');
        return string.Equals(text, ActivateToken, StringComparison.Ordinal);
    }

    private async Task ListenAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                using var server = new NamedPipeServerStream(
                    pipeName,
                    PipeDirection.In,
                    maxNumberOfServerInstances: 1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                await server.WaitForConnectionAsync(token);

                using var readDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                readDeadline.CancelAfter(TimeSpan.FromMilliseconds(500));

                byte[] buffer = new byte[MaxActivationMessageBytes + 1];
                int total = 0;
                while (total < buffer.Length)
                {
                    int read = await server.ReadAsync(buffer.AsMemory(total, buffer.Length - total), readDeadline.Token);
                    if (read == 0) break;
                    total += read;
                    if (buffer.AsSpan(0, total).IndexOf((byte)'\n') >= 0) break;
                }

                if (total <= MaxActivationMessageBytes && ValidateActivationPayload(buffer.AsSpan(0, total)))
                    ActivationRequested?.Invoke();
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
            {
                // Bounded ignore of transient/malformed client connections.
            }
        }
    }

    internal static string BuildUserScopeId(string? suffix = null)
    {
        string sid = WindowsIdentity.GetCurrent().User?.Value ?? Environment.UserName;
        string raw = string.IsNullOrWhiteSpace(suffix) ? sid : $"{sid}:{suffix}";
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(hash)[..24];
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        cancel.Cancel();
        try { serverLoop?.Wait(TimeSpan.FromMilliseconds(400)); }
        catch { }
        cancel.Dispose();
        try { mutex.ReleaseMutex(); }
        catch { }
        mutex.Dispose();
    }
}
