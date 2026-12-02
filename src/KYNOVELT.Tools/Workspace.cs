using KYNOVELT.Core;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace KYNOVELT.Tools;

// Keep directory identities open through review and verification. Inspect the
// entries themselves, then create relative to the workspace's directory handle.
public sealed class Workspace : IDisposable
{
    private readonly List<SafeFileHandle> pins = [];
    private Workspace() { }
    public string Root { get; private set; } = "";

    public static Workspace Create()
    {
        var workspace = new Workspace();
        try
        {
            var temp = new DirectoryInfo(Path.GetTempPath());
            var ancestors = new Stack<DirectoryInfo>();
            for (DirectoryInfo? dir = temp; dir != null; dir = dir.Parent)
                ancestors.Push(dir);
            if (new DriveInfo(temp.Root.FullName).DriveType != DriveType.Fixed)
                throw new IOException("A local fixed drive is required.");
            foreach (var directory in ancestors)
                workspace.Pin(directory.FullName);

            workspace.Root = Directory.CreateTempSubdirectory("KYNOVELT-").FullName;
            workspace.Pin(workspace.Root);
            return workspace;
        }
        catch
        {
            workspace.Dispose();
            throw;
        }
    }

    public AuthorizedWorkspace OpenIsolatedFiles()
    {
        ObjectDisposedException.ThrowIf(pins.Count == 0, this);
        return AuthorizedWorkspace.OpenIsolated(this);
    }

    private void Pin(string directory)
    {
        const uint listDirectory = 1, readAttributes = 0x80, openExisting = 3;
        const uint backupSemantics = 0x02000000, openReparsePoint = 0x00200000;
        var handle = CreateFileW(directory, listDirectory | readAttributes, FileShare.Read, IntPtr.Zero,
            openExisting, backupSemantics | openReparsePoint, IntPtr.Zero);
        pins.Add(handle);
        if (handle.IsInvalid || !GetFileInformationByHandleEx(handle, 9, out var info, 8)
            || !info.Attributes.HasFlag(FileAttributes.Directory)
            || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("Unable to reserve a plain local workspace directory.");
    }

    internal void CheckAvailable(string target)
    {
        ObjectDisposedException.ThrowIf(pins.Count == 0, this);
        if (!string.Equals(Path.GetDirectoryName(target), Root, StringComparison.OrdinalIgnoreCase))
            throw new RejectedRequest("The target must be a direct child of the workspace.");
        try { _ = File.GetAttributes(target); }
        catch (FileNotFoundException) { return; }
        throw new RejectedRequest("Target already exists or is a reparse point.");
    }

    public void Dispose()
    {
        for (int i = pins.Count - 1; i >= 0; --i) pins[i].Dispose();
        pins.Clear();
    }

    // The final create never walks the displayed absolute path. An entry added
    // during review (including a dangling link) collides with FILE_CREATE.
    internal unsafe FileStream CreateNew(string target)
    {
        CheckAvailable(target);
        string leaf = Path.GetFileName(target);
        FileCreate.ValidateLeaf(leaf);
        fixed (char* chars = leaf)
        {
            var name = new UnicodeName { Length = (ushort)(leaf.Length * 2),
                MaximumLength = (ushort)(leaf.Length * 2), Buffer = chars };
            const uint caseInsensitive = 0x40, dontReparse = 0x1000;
            var attributes = new ObjectAttributes { Length = (uint)sizeof(ObjectAttributes),
                RootDirectory = pins[^1].DangerousGetHandle(), Name = &name, Flags = caseInsensitive | dontReparse };
            const uint genericWrite = 0x40000000, fileCreate = 2, nonDirectory = 0x40, openReparsePoint = 0x00200000;
            int status = NtCreateFile(out var handle, genericWrite, ref attributes, out _, IntPtr.Zero,
                (uint)FileAttributes.Normal, FileShare.Read, fileCreate, nonDirectory | openReparsePoint, IntPtr.Zero, 0);
            GC.KeepAlive(this);
            if (status < 0)
            {
                handle.Dispose();
                throw new IOException("Windows refused exclusive creation in the workspace.");
            }
            try { return new FileStream(handle, FileAccess.Write, 4096, isAsync: true); }
            catch { handle.Dispose(); throw; }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct UnicodeName { public ushort Length, MaximumLength; public char* Buffer; }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct ObjectAttributes
    {
        public uint Length;
        public IntPtr RootDirectory;
        public UnicodeName* Name;
        public uint Flags;
        public IntPtr SecurityDescriptor, SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatus { public IntPtr Status, Information; }

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtCreateFile(out SafeFileHandle handle, uint access,
        ref ObjectAttributes attributes, out IoStatus ioStatus, IntPtr allocationSize,
        uint fileAttributes, FileShare sharing, uint disposition, uint options, IntPtr ea, uint eaLength);

    [StructLayout(LayoutKind.Sequential)]
    private struct AttributeTag { public FileAttributes Attributes; public uint ReparseTag; }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare sharing,
        IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass,
        out AttributeTag info, uint size);
}
