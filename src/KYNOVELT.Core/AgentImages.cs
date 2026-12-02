using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace KYNOVELT.Core;

public sealed record ImageRoute(Guid CredentialId, string Provider, string Model, string Destination);

// Raw bytes are inaccessible to model output, ordinary JSON serialization and saved history.
public sealed class AgentPng
{
    public const int MaxBytes = 384 * 1024;
    public const int MaxWidth = 1600;
    public const int MaxHeight = 1000;
    private readonly byte[] bytes;
    public int Width { get; }
    public int Height { get; }
    public int ByteCount => bytes.Length;
    public string Sha256 { get; }
    public string MediaType => "image/png";

    public AgentPng(ReadOnlySpan<byte> encoded)
    {
        if (encoded.Length is < 45 or > MaxBytes) throw new RejectedRequest("PNG size is outside the vision limit.");
        bytes = encoded.ToArray();
        var data = bytes.AsSpan();
        if (!data[..8].SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ||
            BinaryPrimitives.ReadUInt32BigEndian(data[8..]) != 13 || !data.Slice(12, 4).SequenceEqual("IHDR"u8))
            throw new RejectedRequest("Invalid PNG header.");
        Width = BinaryPrimitives.ReadInt32BigEndian(data[16..]);
        Height = BinaryPrimitives.ReadInt32BigEndian(data[20..]);
        if (Width is < 1 or > MaxWidth || Height is < 1 or > MaxHeight || data[24] != 8 || data[25] is not (2 or 6) ||
            data[26] != 0 || data[27] != 0 || data[28] != 0)
            throw new RejectedRequest("Unsupported PNG geometry or encoding.");
        int offset = 8;
        using var compressed = new MemoryStream();
        while (offset <= data.Length - 12)
        {
            uint length = BinaryPrimitives.ReadUInt32BigEndian(data[offset..]);
            if (length > data.Length - offset - 12) break;
            int end = offset + (int)length + 12;
            var chunk = data.Slice(offset + 4, (int)length + 4);
            if (Crc(chunk) != BinaryPrimitives.ReadUInt32BigEndian(data[(end - 4)..])) break;
            if (chunk[..4].SequenceEqual("IDAT"u8)) compressed.Write(chunk[4..]);
            if (chunk[..4].SequenceEqual("IEND"u8))
            {
                if (end != data.Length || length != 0 || compressed.Length == 0) break;
                VerifyScanlines(compressed, data[25] == 2 ? 3 : 4);
                Sha256 = Convert.ToHexString(SHA256.HashData(bytes));
                return;
            }
            offset = end;
        }
        throw new RejectedRequest("Invalid or incomplete PNG chunks.");
    }

    private void VerifyScanlines(MemoryStream stream, int channels)
    {
        try
        {
            stream.Position = 0;
            using var decoded = new ZLibStream(stream, CompressionMode.Decompress);
            byte[] line = new byte[1 + Width * channels];
            for (int y = 0; y < Height; y++)
            {
                decoded.ReadExactly(line);
                if (line[0] > 4) throw new InvalidDataException();
            }
            if (decoded.ReadByte() != -1) throw new InvalidDataException();
        }
        catch (Exception e) when (e is EndOfStreamException or InvalidDataException)
        { throw new RejectedRequest("PNG pixels do not match the declared geometry."); }
    }

    private static uint Crc(ReadOnlySpan<byte> data)
    {
        uint crc = uint.MaxValue;
        foreach (byte value in data)
        {
            crc ^= value;
            for (int bit = 0; bit < 8; bit++) crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xEDB88320u : 0u);
        }
        return ~crc;
    }

    public byte[] CopyBytes() => (byte[])bytes.Clone();
    internal string Encode() => Convert.ToBase64String(bytes);
}

public sealed class ApprovedAgentImage
{
    private readonly AgentPng png;
    private readonly ImageRoute route;
    private readonly string requestDigest;
    private readonly DateTimeOffset expires;
    private readonly TimeProvider clock;
    private int consumed;
    private int transportStarted;
    internal ApprovedAgentImage(AgentPng png, Guid observationId, Guid taskId, ImageRoute route, string requestDigest,
        DateTimeOffset expires, TimeProvider clock)
    {
        this.png = png;
        ObservationId = observationId;
        TaskId = taskId;
        this.route = route;
        this.requestDigest = requestDigest;
        this.expires = expires;
        this.clock = clock;
    }

    public Guid ObservationId { get; }
    public Guid TaskId { get; }
    public string Sha256 => png.Sha256;
    public int ByteCount => png.ByteCount;
    public bool TransportStarted => Volatile.Read(ref transportStarted) == 1;

    public string Consume(ImageRoute actual, AgentRequest request)
    {
        if (clock.GetUtcNow() >= expires || actual != route || request.TaskId != TaskId || request.Image != this || request.Exchanges.Count != 0 ||
            Digest(request) != requestDigest || Interlocked.Exchange(ref consumed, 1) != 0)
            throw new ProviderFailure("The image approval does not match this exact request, or it was already used.", FailureKind.ScopeOrPermission);
        return png.Encode();
    }

    public void BeginTransport(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (Volatile.Read(ref consumed) != 1 || clock.GetUtcNow() >= expires ||
            Interlocked.CompareExchange(ref transportStarted, 1, 0) != 0)
            throw new ProviderFailure("The image approval expired or the transfer already started.", FailureKind.ScopeOrPermission);
    }

    public static string Digest(AgentRequest request) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request)));
}

// Called only by the trusted host's single-image execution path.
public interface IAgentImageReview
{
    ToolRequest Prepare(AgentRequest request);
    Task<ApprovedAgentImage> TakeAsync(AgentRequest request, CancellationToken token);
    Task<string?> AdvanceAsync(string verifiedAction, CancellationToken token) => Task.FromResult<string?>(null);
}
