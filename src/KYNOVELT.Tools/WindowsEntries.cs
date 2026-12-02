using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace KYNOVELT.Tools;

internal static class WindowsEntries
{
    internal const uint Read = 1, Write = 2, Delete = 0x10000;
    private const uint Attributes = 0x80, Synchronize = 0x100000;
    internal static SafeFileHandle Drive(string path)
    {
        var handle = CreateFileW(path, Read | Attributes, FileShare.ReadWrite, 0, 3, 0x02200000, 0);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            throw Error("Open workspace volume");
        }
        return handle;
    }

    internal static unsafe SafeFileHandle? Open(SafeFileHandle parent, string leaf, uint access, bool? directory,
        bool create = false, bool optional = false, FileShare share = FileShare.ReadWrite)
    {
        fixed (char* chars = leaf)
        {
            var name = new UnicodeName { Length = checked((ushort)(leaf.Length * 2)), MaximumLength = checked((ushort)(leaf.Length * 2)), Buffer = chars };
            var attributes = new ObjectAttributes { Length = (uint)sizeof(ObjectAttributes),
                Root = parent.DangerousGetHandle(), Name = &name, Flags = 0x1040 };
            uint options = 0x00200020u | (directory == true ? 1u : directory == false ? 0x40u : 0u);
            int status = NtCreateFile(out var handle, access | Attributes | Synchronize, ref attributes, out _, 0,
                directory == true ? 0u : 0x80u, share, create ? 2u : 1u, options, 0, 0);
            GC.KeepAlive(parent);
            if (status >= 0) return handle;
            handle.Dispose();
            if (optional && status == unchecked((int)0xc0000034)) return null;
            throw new IOException("Windows refused a bounded workspace entry operation.",
                new Win32Exception((int)RtlNtStatusToDosError(status)));
        }
    }

    internal static EntryInfo Inspect(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandle(handle, out var info)) throw Error("Inspect workspace entry");
        bool directory = info.Attributes.HasFlag(FileAttributes.Directory);
        if ((info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Encrypted)) != 0 ||
            (!directory && info.Links != 1))
            throw new IOException("Unsupported reparse point, offline or encrypted entry, or multiply linked file.");
        if (directory)
        {
            var flags = new byte[4];
            if (!GetFileInformationByHandleEx(handle, 23, flags, (uint)flags.Length) || BitConverter.ToUInt32(flags) != 0)
                throw new IOException("Case-sensitive or unsupported directory.");
        }
        return new(directory, ((long)info.SizeHigh << 32) | info.SizeLow,
            ((long)info.WriteHigh << 32) | info.WriteLow, info.Volume, ((ulong)info.IdHigh << 32) | info.IdLow);
    }

    internal static void RequireDefaultStream(SafeFileHandle handle, bool directory = false)
    {
        var data = new byte[8192];
        if (!GetFileInformationByHandleEx(handle, 7, data, (uint)data.Length))
        {
            if (directory && Marshal.GetLastWin32Error() == 38) return;
            throw Error("Inspect file streams");
        }
        int length = BitConverter.ToInt32(data, 4);
        if (directory && length == 0 && BitConverter.ToInt32(data, 0) == 0) return;
        if (BitConverter.ToInt32(data, 0) != 0 || length != 14 ||
            Encoding.Unicode.GetString(data, 24, length) != "::$DATA")
            throw new IOException("Files with additional streams are outside the workspace tool surface.");
    }

    internal static string Canonical(SafeFileHandle handle)
    {
        var path = new char[1024];
        uint length = GetFinalPathNameByHandleW(handle, path, (uint)path.Length, 0);
        if (length < 7 || length >= path.Length || !path.AsSpan(0, 4).SequenceEqual(@"\\?\"))
            throw Error("Resolve canonical workspace entry");
        return new string(path, 4, (int)length - 4);
    }

    internal static unsafe void Rename(SafeFileHandle file, SafeFileHandle destination, string leaf)
    {
        // FILE_RENAME_INFORMATION with ReplaceIfExists left false.
        int rootOffset = IntPtr.Size == 8 ? 8 : 4;
        int lengthOffset = rootOffset + IntPtr.Size;
        var buffer = new byte[lengthOffset + 4 + (leaf.Length + 1) * 2];
        fixed (byte* bytes = buffer)
        {
            *(nint*)(bytes + rootOffset) = destination.DangerousGetHandle();
            *(uint*)(bytes + lengthOffset) = (uint)leaf.Length * 2;
            leaf.AsSpan().CopyTo(new Span<char>(bytes + lengthOffset + 4, leaf.Length));
            int status = NtSetInformationFile(file, out _, buffer, (uint)buffer.Length, 10);
            if (status < 0)
                throw new IOException("Windows refused the protected rename.",
                    new Win32Exception((int)RtlNtStatusToDosError(status)));
        }
        GC.KeepAlive(destination);
    }

    private static IOException Error(string operation) => new(operation + " failed.", new Win32Exception(Marshal.GetLastWin32Error()));

    internal static void RemoveJournalFile(SafeFileHandle file)
    {
        int status = NtSetInformationFile(file, out _, [1], 1, 13);
        if (status < 0)
            throw new IOException("Windows refused journal cleanup.", new Win32Exception((int)RtlNtStatusToDosError(status)));
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct UnicodeName { public ushort Length, MaximumLength; public char* Buffer; }
    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct ObjectAttributes { public uint Length; public nint Root; public UnicodeName* Name; public uint Flags; public nint Security, Quality; }
    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatus { public nint Status, Information; }
    [StructLayout(LayoutKind.Sequential)]
    private struct HandleInfo
    {
        public FileAttributes Attributes;
        public uint CreateLow, CreateHigh, AccessLow, AccessHigh, WriteLow, WriteHigh, Volume, SizeHigh, SizeLow, Links, IdHigh, IdLow;
    }

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtCreateFile(out SafeFileHandle handle, uint access, ref ObjectAttributes attributes,
        out IoStatus status, nint allocation, uint fileAttributes, FileShare sharing, uint disposition, uint options, nint ea, uint eaLength);
    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern uint RtlNtStatusToDosError(int status);
    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare sharing, nint security, uint disposition, uint flags, nint template);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out HandleInfo information);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass, [Out] byte[] buffer, uint length);
    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtSetInformationFile(SafeFileHandle file, out IoStatus status, byte[] buffer, uint length, int infoClass);
    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, [Out] char[] path, uint length, uint flags);
}

internal sealed record EntryInfo(bool Directory, long Length, long Written, uint Volume, ulong FileId)
{
    public string Identity => $"{Volume:X8}:{FileId:X16}";
}
