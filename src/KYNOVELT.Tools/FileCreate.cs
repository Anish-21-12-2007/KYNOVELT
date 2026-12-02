using KYNOVELT.Core;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace KYNOVELT.Tools;

public interface IResultVerifier
{
    Task<bool> MatchesAsync(string path, ReadOnlyMemory<byte> expected, CancellationToken cancellation);
}

public sealed class FileVerifier : IResultVerifier
{
    public async Task<bool> MatchesAsync(string path, ReadOnlyMemory<byte> expected, CancellationToken cancellation)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
            4096, FileOptions.Asynchronous);
        if (input.Length != expected.Length) return false;
        var actual = new byte[expected.Length];
        await input.ReadExactlyAsync(actual, cancellation);
        return expected.Span.SequenceEqual(actual);
    }
}

public sealed partial class FileCreate(Workspace workspace, IResultVerifier verifier) : ITool
{
    public const string Name = "file.create";
    public const int MaxContentBytes = 16 * 1024;
    public const int MaxArgumentsBytes = FileCreationSchema.MaxArgumentsBytes;
    public ToolSchema Schema => FileCreationSchema.Definition;
    public Risk Risk => Risk.Routine;
    public string WorkspaceRoot => workspace.Root;

    [GeneratedRegex(@"\A[A-Za-z0-9_-][A-Za-z0-9 ._-]{0,119}\z", RegexOptions.CultureInvariant)]
    private static partial Regex LeafName();

    [GeneratedRegex(@"\A(CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Device();

    internal static void ValidateLeaf(string name)
    {
        if (!LeafName().IsMatch(name) || name.EndsWith('.') || name.EndsWith(' ')
            || Device().IsMatch(name.Split('.')[0].TrimEnd()))
            throw new RejectedRequest("Invalid or reserved Windows file name.");
    }

    public ActionDetails Validate(string arguments)
    {
        if (Encoding.UTF8.GetByteCount(arguments) > MaxArgumentsBytes)
            throw new RejectedRequest("Tool arguments exceed 128 KiB.");
        try
        {
            using var document = JsonDocument.Parse(arguments, FileCreationSchema.JsonOptions);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.GetPropertyCount() != 2
                || !root.TryGetProperty("fileName", out var file) || file.ValueKind != JsonValueKind.String
                || !root.TryGetProperty("content", out var text) || text.ValueKind != JsonValueKind.String)
                throw new RejectedRequest("Expected exactly two strings, fileName and content.");

            var name = file.GetString()!;
            var content = text.GetString()!;
            ValidateLeaf(name);
            if (Encoding.UTF8.GetByteCount(content) > MaxContentBytes)
                throw new RejectedRequest("Content exceeds 16 KiB of UTF-8.");

            var target = Path.GetFullPath(Path.Combine(workspace.Root, name));
            workspace.CheckAvailable(target);
            return new(workspace.Root, target, content);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            throw new RejectedRequest("Malformed tool arguments.");
        }
    }

    public async Task<ToolResult> ExecuteAsync(ActionDetails proposal, ActionExecutionContext context)
    {
        var cancellation = context.Cancellation;
        var bytes = Encoding.UTF8.GetBytes(proposal.Payload);
        cancellation.ThrowIfCancellationRequested();
        using var ioDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        ioDeadline.CancelAfter(TimeSpan.FromSeconds(15));
        using var output = workspace.CreateNew(proposal.Target);
        try
        {
            await output.WriteAsync(bytes, ioDeadline.Token);
            await output.FlushAsync(ioDeadline.Token);
            if (await verifier.MatchesAsync(proposal.Target, bytes, ioDeadline.Token))
                return new(ExecutionStatus.Verified, $"Created and independently verified {bytes.Length} UTF-8 bytes.",
                    new FileReadbackEvidence(proposal.Target, bytes.Length,
                        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))));
            return new(ExecutionStatus.Unverified, "File created. Read-back contents differ.");
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or UnauthorizedAccessException)
        {
            return new(ExecutionStatus.Unverified, "File created. Writing or verification was interrupted. Inspect the target.");
        }
    }
}
