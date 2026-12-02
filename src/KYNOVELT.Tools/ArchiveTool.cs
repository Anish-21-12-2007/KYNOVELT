using System.IO.Compression;
using System.Text.Json;
using KYNOVELT.Core;
using Microsoft.Win32.SafeHandles;

namespace KYNOVELT.Tools;

public sealed partial class FilesystemTool
{
    private const int MaxZipEntries = 128;

    private static bool IsDirectorySource(string name) =>
        name.StartsWith("directory.", StringComparison.Ordinal) || name == "archive.create";

    private static void RequireZipPath(string path)
    {
        if (!string.Equals(Path.GetExtension(path), ".zip", StringComparison.OrdinalIgnoreCase))
            throw new RejectedRequest("Choose a .zip archive path.");
    }

    private ToolResult ExecuteArchive(string name, Plan plan, Shape sourceShape, SafeFileHandle source, EntryInfo before,
        EntryLease lease, CancellationToken token, Action changed)
    {
        if (name == "archive.inspect")
        {
            var shape = ReadZip(sourceShape.Files.Single().Bytes, token);
            string? data = JsonSerializer.Serialize(shape.Directories.Select(p => p + "/").Concat(shape.Files.Select(f => f.Relative)));
            if (data.Length > 2200 || knownCredential(data) || EntryContent.LooksSecret(data))
                data = null;
            return new(ExecutionStatus.Verified, $"Validated {shape.Files.Count} files and {shape.Directories.Count} folders in the archive.",
                new FilesystemEvidence(plan.Source, "Checked ZIP paths and independently decompressed every bounded entry",
                    before.Identity, sourceShape.Hash, null), ModelData: data);
        }

        var destination = plan.Destination!;
        var parent = scope.Parent(lease, destination);
        RequireIdentity(parent, plan.DestinationParent!);
        EnsureMissing(parent, destination);
        if (name == "archive.create")
        {
            byte[] bytes = CreateZip(sourceShape, token);
            if (ReadZip(bytes, token).Hash != sourceShape.Hash)
                throw new RejectedRequest("The source tree could not be encoded as a safe ZIP.");
            var created = Create(parent, destination, false, bytes, token, changed);
            using var reopened = Open(parent, destination, false, WindowsEntries.Read, FileShare.Read);
            RequireIdentity(reopened, created.Identity);
            byte[] observed = EntryContent.Read(reopened, EntryContent.MaxFile, token);
            if (!observed.AsSpan().SequenceEqual(bytes) || ReadZip(observed, token).Hash != sourceShape.Hash ||
                Snapshot(source, plan.Source, true, token).Hash != sourceShape.Hash)
                return Uncertain("Archive exists. The reopened archive or source tree did not match the reviewed contents.");
            return new(ExecutionStatus.Verified, "Created and independently verified the ZIP archive.",
                new FilesystemEvidence(destination, "Reopened archive and compared decompressed manifest and source hash",
                    created.Identity, EntryContent.Hash(observed), null));
        }

        var extracted = ReadZip(sourceShape.Files.Single().Bytes, token);
        foreach (string relative in extracted.Directories.Concat(extracted.Files.Select(f => f.Relative)))
            _ = scope.Resolve(Path.GetRelativePath(scope.Root, Path.Combine(destination, relative)));
        var createdTree = CopyTree(extracted, parent, destination, true, token, changed);
        var verified = Verify(parent, destination, true, createdTree.Identity, extracted.Hash, token);
        return new(ExecutionStatus.Verified, "Extracted the ZIP into a new folder and independently verified its contents.",
            new FilesystemEvidence(destination, "Reopened extracted tree and compared the ZIP manifest and file hashes",
                verified.Identity, extracted.Hash, null));
    }

    private static byte[] CreateZip(Shape shape, CancellationToken token)
    {
        using var bytes = new MemoryStream();
        using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (string directory in shape.Directories)
            {
                token.ThrowIfCancellationRequested();
                zip.CreateEntry(directory.Replace('\\', '/') + "/");
            }
            foreach (var file in shape.Files)
            {
                token.ThrowIfCancellationRequested();
                using var target = zip.CreateEntry(file.Relative.Replace('\\', '/')).Open();
                target.Write(file.Bytes);
            }
        }
        if (bytes.Length > EntryContent.MaxFile)
            throw new RejectedRequest("The ZIP exceeds the supported size.");
        return bytes.ToArray();
    }

    private static readonly uint[] ZipCrcTable = Enumerable.Range(0, 256).Select(value =>
    {
        uint crc = (uint)value;
        for (int bit = 0; bit < 8; bit++)
            crc = (crc & 1) == 0 ? crc >> 1 : (crc >> 1) ^ 0xedb88320;
        return crc;
    }).ToArray();

    private static uint Crc32(ReadOnlySpan<byte> content)
    {
        uint crc = uint.MaxValue;
        foreach (byte next in content)
            crc = (crc >> 8) ^ ZipCrcTable[(crc ^ next) & 0xff];
        return ~crc;
    }

    private static Shape ReadZip(byte[] bytes, CancellationToken token)
    {
        try
        {
            using var storage = new MemoryStream(bytes, writable: false);
            using var zip = new ZipArchive(storage, ZipArchiveMode.Read);
            if (zip.Entries.Count > MaxZipEntries)
                throw new RejectedRequest("The ZIP exceeds 128 entries.");

            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var folders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var files = new Dictionary<string, TreeFile>(StringComparer.OrdinalIgnoreCase);
            int remaining = EntryContent.MaxFile;
            foreach (var entry in zip.Entries)
            {
                token.ThrowIfCancellationRequested();
                bool directory = entry.FullName.EndsWith('/');
                int unixKind = (entry.ExternalAttributes >> 16) & 0xf000;
                bool reparse = (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0;
                if (reparse || unixKind is not (0 or 0x4000 or 0x8000) ||
                    (unixKind == 0x4000 && !directory) || (unixKind == 0x8000 && directory))
                    throw new RejectedRequest("ZIP links and special entries are outside the archive surface.");
                string normalized = directory ? entry.FullName[..^1] : entry.FullName;
                if (normalized.Contains('\\') || normalized.Length > 200)
                    throw new RejectedRequest("ZIP names must use relative slash-separated paths.");
                var parts = normalized.Split('/');
                if (parts.Length > 5)
                    throw new RejectedRequest("ZIP depth exceeds five levels.");
                foreach (string leaf in parts)
                {
                    FileCreate.ValidateLeaf(leaf);
                    AuthorizedWorkspace.CheckProtectedName(leaf);
                }
                string path = string.Join('\\', parts);
                if (!names.Add(path))
                    throw new RejectedRequest("The ZIP contains duplicate or overlapping paths.");
                for (int i = 1; i < parts.Length; i++)
                    AddFolder(string.Join('\\', parts[..i]));
                if (directory)
                {
                    if (entry.Length != 0 || entry.Crc32 != 0) throw new RejectedRequest("ZIP directories cannot contain data.");
                    AddFolder(path);
                    continue;
                }
                if (folders.ContainsKey(path) || entry.Length < 0 || entry.Length > remaining)
                    throw new RejectedRequest("The ZIP has conflicting names or exceeds the expansion limit.");
                var output = new byte[(int)entry.Length];
                using var input = entry.Open();
                int position = 0;
                while (position < output.Length)
                {
                    token.ThrowIfCancellationRequested();
                    int read = input.Read(output, position, Math.Min(32 * 1024, output.Length - position));
                    if (read == 0) throw new InvalidDataException("Truncated ZIP entry.");
                    position += read;
                }
                if (input.ReadByte() != -1 || Crc32(output) != entry.Crc32)
                    throw new InvalidDataException("ZIP entry integrity mismatch.");
                remaining -= output.Length;
                files.Add(path, new(path, output));
                CheckCount();
            }
            var directories = folders.Values.OrderBy(p => p.Count(c => c == '\\')).ThenBy(p => p, StringComparer.Ordinal).ToArray();
            var fileList = files.Values.OrderBy(f => f.Relative, StringComparer.Ordinal).ToArray();
            var manifest = JsonSerializer.SerializeToUtf8Bytes(new
            {
                folders = directories.Order(StringComparer.Ordinal).ToArray(),
                files = fileList.Select(x => new { x.Relative, hash = EntryContent.Hash(x.Bytes) })
            });
            return new(EntryContent.Hash(manifest), directories, fileList);

            void AddFolder(string path)
            {
                if (files.ContainsKey(path) || (folders.TryGetValue(path, out string? existing) && existing != path))
                    throw new RejectedRequest("ZIP file and folder paths collide.");
                folders.TryAdd(path, path);
                CheckCount();
            }
            void CheckCount()
            {
                if (folders.Count + files.Count > MaxZipEntries)
                    throw new RejectedRequest("The expanded ZIP exceeds 128 entries.");
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
        {
            throw new RejectedRequest("The ZIP is malformed or uses an unsupported format.");
        }
    }
}
