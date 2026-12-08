using System.Text.RegularExpressions;

namespace KYNOVELT.Storage;

internal static partial class SecretGuard
{
    public static void EnsureNonSecret(string? value, string fieldName)
    {
        if (string.IsNullOrEmpty(value)) return;
        if (ContainsSecretPattern(value))
            throw new ArgumentException($"Field '{fieldName}' appears to contain secret or credential material, which cannot be stored in non-secret memory or skill stores.", fieldName);
    }

    public static bool ContainsSecretPattern(string value) =>
        PrivateKeyRegex().IsMatch(value) ||
        BearerRegex().IsMatch(value) ||
        ProviderTokenRegex().IsMatch(value) ||
        JwtRegex().IsMatch(value) ||
        AssignmentSecretRegex().IsMatch(value);

    public static void EnsureSafeDirectory(string path)
    {
        Directory.CreateDirectory(path);
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException($"Directory '{path}' cannot be a reparse point.");
    }

    public static void EnsureNotReparseFile(string path)
    {
        if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException($"File '{path}' cannot be a reparse point.");
    }

    [GeneratedRegex(@"-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----", RegexOptions.CultureInvariant)]
    private static partial Regex PrivateKeyRegex();

    [GeneratedRegex(@"(?i)\bBearer\s+[A-Za-z0-9._\-]{16,}", RegexOptions.CultureInvariant)]
    private static partial Regex BearerRegex();

    [GeneratedRegex(@"\b(?:sk-[A-Za-z0-9_\-]{16,}|gh[pousr]_[A-Za-z0-9]{20,}|AIza[0-9A-Za-z\-_]{25,}|xox[baprs]-[0-9A-Za-z\-]{10,})", RegexOptions.CultureInvariant)]
    private static partial Regex ProviderTokenRegex();

    [GeneratedRegex(@"\beyJ[A-Za-z0-9_\-]{10,}\.[A-Za-z0-9_\-]{10,}\.[A-Za-z0-9_\-]{10,}\b", RegexOptions.CultureInvariant)]
    private static partial Regex JwtRegex();

    [GeneratedRegex(@"(?i)\b(?:api[_-]?key|access[_-]?token|refresh[_-]?token|client[_-]?secret|password)\s*[:=]\s*[""']?[A-Za-z0-9._\-/+=]{16,}[""']?", RegexOptions.CultureInvariant)]
    private static partial Regex AssignmentSecretRegex();
}
