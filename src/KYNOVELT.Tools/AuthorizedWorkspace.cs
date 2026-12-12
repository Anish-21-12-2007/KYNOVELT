using System.Text;
using KYNOVELT.Core;
using Microsoft.Win32.SafeHandles;

namespace KYNOVELT.Tools;

public sealed class AuthorizedWorkspace
{
    private static readonly StringComparison IgnoreCase = StringComparison.OrdinalIgnoreCase;
    private readonly string identity;
    public string Root { get; }
    public bool Writable { get; }
    internal bool IsProfileRoot { get; private init; }
    internal static AuthorizedWorkspace OpenProfile() =>
        new(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), true, true) { IsProfileRoot = true };
    internal string? UserFolder { get; private init; }
    internal static AuthorizedWorkspace OpenNamed(string root, string alias) =>
        new(root, writable: true, internalArea: false) { UserFolder = alias };
    internal string Identity => identity;

    private AuthorizedWorkspace(string path, bool writable, bool internalArea)
    {
        Root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        Writable = writable;
        string volume = Path.GetPathRoot(Root)!;
        if (Root.Length > 240 || !Path.IsPathFullyQualified(path) || volume.Length != 3 || volume[1] != ':' ||
            !char.IsAsciiLetter(volume[0]) || Root == volume ||
            (path.Length > 2 && path[2] != '\\' && path[2] != '/') ||
            !string.Equals(Root, Path.TrimEndingDirectorySeparator(path.Replace('/', '\\')), IgnoreCase))
            throw new RejectedRequest("Choose a canonical local folder below the volume root.");
        var drive = new DriveInfo(volume);
        if (drive.DriveType != DriveType.Fixed || !string.Equals(drive.DriveFormat, "NTFS", IgnoreCase))
            throw new RejectedRequest("Workspace folders require fixed local NTFS.");
        if (!internalArea)
        {
            if (Root.Split('\\').Any(IsReferenceDirectory))
                throw new RejectedRequest("The owner's reference collection cannot be granted as a workspace.");
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (Within(profile, Root)) throw new RejectedRequest("Choose a specific workspace below the user profile.");
            foreach (string blocked in ProtectedRoots())
                if (Within(Root, blocked) || Within(blocked, Root))
                    throw new RejectedRequest("Choose a specific folder outside protected application and authentication locations.");
            string temporary = Path.TrimEndingDirectorySeparator(Path.GetTempPath());
            if (!Root.Equals(temporary, IgnoreCase) && !Within(Root, temporary))
                foreach (string part in Root[volume.Length..].Split('\\')) CheckProtectedName(part);
            else if (Root.Equals(temporary, IgnoreCase))
                throw new RejectedRequest("Choose a specific folder below the temporary directory.");
            else
                foreach (string part in Path.GetRelativePath(temporary, Root).Split('\\')) CheckProtectedName(part);
        }
        using var lease = new EntryLease();
        var handle = lease.AbsoluteDirectory(Root);
        identity = WindowsEntries.Inspect(handle).Identity;
    }

    public static AuthorizedWorkspace Open(string path, bool writable) => new(path, writable, false);
    internal static AuthorizedWorkspace OpenIsolated(Workspace workspace) => new(workspace.Root, true, true);
    internal static AuthorizedWorkspace OpenRecovery(string path) => new(path, true, true);

    public string Resolve(string path, bool allowRoot = false)
    {
        if (UserFolder is { } alias)
        {
            path = path.Replace('/', '\\');
            foreach (var prefix in new[] { Root, alias, "~\\" + alias, "%USERPROFILE%\\" + alias,
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), alias) })
            {
                if (path.Equals(prefix, IgnoreCase)) { path = "."; break; }
                if (path.StartsWith(prefix + "\\", IgnoreCase)) { path = path[(prefix.Length + 1)..]; break; }
            }
        }
        if (allowRoot && path == ".") return Root;
        if (ProjectIndexer.IsResearchPath(path))
            throw new RejectedRequest("The owner's reference collection is outside the workspace tools.");
        var parts = path.Replace('/', '\\').Split('\\');
        if (parts.Length > 12 || path.Length == 0) throw new RejectedRequest("Workspace path depth exceeds the supported limit.");
        foreach (var part in parts)
        {
            FileCreate.ValidateLeaf(part);
            CheckProtectedName(part);
        }
        var target = Path.Combine(Root, string.Join('\\', parts));
        if ((IsProfileRoot || UserFolder != null) && parts.Any(IsReferenceDirectory) ||
            IsProfileRoot && ProtectedRoots().Any(root => Within(target, root)))
            throw new RejectedRequest("This location is outside the user file tools.");
        if (target.Length > 240) throw new RejectedRequest("Workspace paths are limited to 240 characters.");
        return target;
    }

    internal static bool Within(string path, string root) => path.Equals(root, IgnoreCase) ||
        path.StartsWith(Path.TrimEndingDirectorySeparator(root) + "\\", IgnoreCase);

    private static IEnumerable<string> ProtectedRoots()
    {
        string Home(Environment.SpecialFolder folder) => Environment.GetFolderPath(folder);
        string profile = Home(Environment.SpecialFolder.UserProfile);
        return new[] { Home(Environment.SpecialFolder.Windows), Home(Environment.SpecialFolder.ProgramFiles),
            Home(Environment.SpecialFolder.ProgramFilesX86), Home(Environment.SpecialFolder.CommonApplicationData),
            Home(Environment.SpecialFolder.ApplicationData), Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory),
            // Temp workspaces remain usable, while the remainder of Local AppData is protected by name.
            Path.Combine(Home(Environment.SpecialFolder.LocalApplicationData), "AURA"),
            Path.Combine(Home(Environment.SpecialFolder.LocalApplicationData), "KYNOVELT"),
            Path.Combine(profile, ".ssh"), Path.Combine(profile, ".aws"), Path.Combine(profile, ".azure"),
            Path.Combine(profile, ".codex"), Path.Combine(profile, ".claude"), Path.Combine(profile, ".gemini"),
            Path.Combine(profile, ".kube"), Path.Combine(profile, ".gnupg") }
            .Where(x => x.Length > 3);
    }

    internal static bool IsReferenceDirectory(string name) =>
        name.Equals("AI_REFERENCES", IgnoreCase) || name.Equals("AI_REFFERENCES", IgnoreCase);

    internal static void CheckProtectedName(string value)
    {
        string leaf = value.ToLowerInvariant();
        if (leaf.StartsWith('.') || leaf is "appdata" or "windows" or "program files" or "program files (x86)" or
            "programdata" or "windowsapps" or "credentials" or "credential" or "secrets" or "secret" or "workspace.aura" or "workspace.kynovelt" or
            "auth.json" or "tokens.json" or "credentials.json" or "secrets.json" or "ntuser.dat" or "login data" or "local state" ||
            leaf.StartsWith("id_rsa") || leaf.StartsWith("id_ed25519") || (leaf.StartsWith("aura-") || leaf.StartsWith("kynovelt-")) && leaf.EndsWith(".stage") ||
            new[] { ".pem", ".pfx", ".p12", ".dpapi", ".key", ".kdbx" }.Contains(Path.GetExtension(leaf)))
            throw new RejectedRequest("A protected file or folder name is outside the workspace tool surface.");
    }

    internal SafeFileHandle Pin(EntryLease lease)
    {
        var handle = lease.AbsoluteDirectory(Root);
        if (WindowsEntries.Inspect(handle).Identity != identity) throw new RejectedRequest("Workspace identity changed. Choose it again.");
        return handle;
    }

    internal SafeFileHandle Parent(EntryLease lease, string absolute)
    {
        if (!Within(absolute, Root) || absolute.Equals(Root, IgnoreCase))
            throw new RejectedRequest("The entry must be inside the granted folder.");
        var handle = Pin(lease);
        string path = Root;
        string relative = Path.GetRelativePath(Root, Path.GetDirectoryName(absolute)!);
        if (relative == ".") return handle;
        foreach (string directory in relative.Split('\\'))
        {
            path = Path.Combine(path, directory);
            handle = lease.ChildDirectory(handle, directory, path);
        }
        return handle;
    }

    internal SafeFileHandle Directory(EntryLease lease, string path) =>
        path.Equals(Root, IgnoreCase) ? Pin(lease) : lease.ChildDirectory(Parent(lease, path), Path.GetFileName(path), path);

    public IReadOnlyList<WorkspaceEntry> Browse(string relative, CancellationToken token = default)
    {
        using var lease = new EntryLease();
        string path = Resolve(relative, true);
        var directory = Directory(lease, path);
        return EntryEnumeration.Read(this, directory, path, new(1, 80), token);
    }

    public string Preview(string relative, CancellationToken token = default)
    {
        string path = Resolve(relative);
        using var lease = new EntryLease();
        using var handle = WindowsEntries.Open(Parent(lease, path), Path.GetFileName(path), WindowsEntries.Read,
            false, share: FileShare.Read)!;
        EntryLease.Check(handle, path, false);
        var bytes = EntryContent.Read(handle, 256 * 1024, token);
        return EntryContent.Page(bytes, 1, 100);
    }
}

internal sealed class EntryLease : IDisposable
{
    private readonly List<SafeFileHandle> held = [];
    internal SafeFileHandle AbsoluteDirectory(string path)
    {
        string root = Path.GetPathRoot(path)!;
        var handle = WindowsEntries.Drive(root);
        held.Add(handle);
        Check(handle, root, true);
        string current = root;
        foreach (var name in path[root.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, name);
            handle = ChildDirectory(handle, name, current);
        }
        return handle;
    }

    internal SafeFileHandle ChildDirectory(SafeFileHandle parent, string leaf, string path)
    {
        var handle = WindowsEntries.Open(parent, leaf, WindowsEntries.Read, true)!;
        held.Add(handle);
        Check(handle, path, true);
        return handle;
    }

    internal static EntryInfo Check(SafeFileHandle handle, string expected, bool? directory = null)
    {
        var info = WindowsEntries.Inspect(handle);
        if ((directory != null && info.Directory != directory) ||
            !WindowsEntries.Canonical(handle).Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new RejectedRequest("Windows resolved a different entry or an unsupported path alias.");
        return info;
    }

    public void Dispose()
    {
        for (int i = held.Count - 1; i >= 0; --i) held[i].Dispose();
        held.Clear();
    }
}
