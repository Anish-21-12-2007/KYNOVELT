using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using KYNOVELT.Core;
using Microsoft.Win32.SafeHandles;

namespace KYNOVELT.Tools;

public sealed record WorkspaceEntry(string RelativePath, bool Directory, long Bytes, DateTimeOffset Modified);

internal sealed record EntryFilter(int Depth, int Limit, string? Name = null, string? Extension = null,
    long? MinBytes = null, long? MaxBytes = null, DateTimeOffset? ModifiedAfter = null, bool OnlyFiles = false);

internal static class EntryEnumeration
{
    internal static IReadOnlyList<WorkspaceEntry> Read(AuthorizedWorkspace scope, SafeFileHandle root, string start,
        EntryFilter filter, CancellationToken token)
    {
        var result = new List<WorkspaceEntry>();
        int inspected = 0;
        Walk(root, start, 1);
        return result;

        void Walk(SafeFileHandle parent, string directory, int depth)
        {
            foreach (string path in System.IO.Directory.EnumerateFileSystemEntries(directory))
            {
                token.ThrowIfCancellationRequested();
                if (++inspected > 1000 || result.Count >= filter.Limit) return;
                string name = Path.GetFileName(path);
                string relative = Path.GetRelativePath(scope.Root, path);
                try
                {
                    if (scope.Resolve(relative) != path) continue;
                    using var entry = WindowsEntries.Open(parent, name, WindowsEntries.Read, null)!;
                    var info = EntryLease.Check(entry, path);
                    var modified = new DateTimeOffset(DateTime.FromFileTimeUtc(info.Written));
                    if ((!filter.OnlyFiles || !info.Directory) &&
                        (filter.Name == null || name.Contains(filter.Name, StringComparison.OrdinalIgnoreCase)) &&
                        (filter.Extension == null || Path.GetExtension(name).Equals(filter.Extension, StringComparison.OrdinalIgnoreCase)) &&
                        (filter.MinBytes == null || info.Length >= filter.MinBytes) &&
                        (filter.MaxBytes == null || info.Length <= filter.MaxBytes) &&
                        (filter.ModifiedAfter == null || modified >= filter.ModifiedAfter))
                        result.Add(new(relative, info.Directory, info.Length, modified));
                    if (info.Directory && depth < filter.Depth) Walk(entry, path, depth + 1);
                }
                catch (RejectedRequest) { }
                catch (IOException) { }
            }
        }
    }
}

internal static partial class EntryContent
{
    internal const int MaxTextFile = 256 * 1024, MaxFile = 8 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static byte[] Read(SafeFileHandle handle, int limit, CancellationToken token)
    {
        WindowsEntries.RequireDefaultStream(handle);
        long length = RandomAccess.GetLength(handle);
        if (length < 0 || length > limit) throw new RejectedRequest("File exceeds the tool's byte limit.");
        var data = new byte[(int)length];
        int at = 0;
        while (at < data.Length)
        {
            token.ThrowIfCancellationRequested();
            int read = RandomAccess.Read(handle, data.AsSpan(at, Math.Min(65536, data.Length - at)), at);
            if (read == 0) throw new IOException("The file changed during read-back.");
            at += read;
        }
        token.ThrowIfCancellationRequested();
        return data;
    }

    internal static void Write(SafeFileHandle handle, byte[] data, CancellationToken token)
    {
        for (int offset = 0; offset < data.Length; offset += 65536)
        {
            token.ThrowIfCancellationRequested();
            RandomAccess.Write(handle, data.AsSpan(offset, Math.Min(data.Length - offset, 65536)), offset);
        }
        RandomAccess.FlushToDisk(handle);
    }

    internal static string Hash(byte[] data) => Convert.ToHexString(SHA256.HashData(data));

    internal static (string Text, Encoding Encoding, bool Bom) Decode(byte[] data)
    {
        Encoding chosen = Utf8;
        int skip = 0;
        if (data.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) { chosen = new UTF8Encoding(true, true); skip = 3; }
        else if (data.AsSpan().StartsWith(new byte[] { 0xff, 0xfe })) { chosen = new UnicodeEncoding(false, true, true); skip = 2; }
        else if (data.AsSpan().StartsWith(new byte[] { 0xfe, 0xff })) { chosen = new UnicodeEncoding(true, true, true); skip = 2; }
        try
        {
            var text = chosen.GetString(data, skip, data.Length - skip);
            if (text.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t')))
                throw new RejectedRequest("Binary or unsupported text contents.");
            return (text, chosen, skip != 0);
        }
        catch (DecoderFallbackException) { throw new RejectedRequest("Binary data or unsupported text encoding."); }
    }

    internal static string Page(byte[] data, int start, int count)
    {
        string text = Decode(data).Text;
        if (LooksSecret(text)) throw new RejectedRequest("Preview withheld because the file appears to contain credentials.");
        var lines = text.ReplaceLineEndings("\n").Split('\n');
        return Limit(string.Join('\n', lines.Skip(start - 1).Take(count)), 3000);
    }

    internal static string Limit(string value, int length) => value.Length <= length ? value : value[..length] + "\n[truncated]";
    internal static bool LooksSecret(string value) => SecretPattern().IsMatch(value);

    [GeneratedRegex(@"-----BEGIN [A-Z ]*PRIVATE KEY-----|(?:sk-|gh[pousr]_|github_pat_|AIza)[A-Za-z0-9_\-]{20,}|eyJ[A-Za-z0-9_\-]{15,}\.[A-Za-z0-9_\-]{15,}\.[A-Za-z0-9_\-]{10,}|(?:api[_ -]?key|access[_ -]?token|refresh[_ -]?token|password)\s*[""']?\s*[:=]\s*[""']?[^\s""',]{8,}",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex SecretPattern();
}
