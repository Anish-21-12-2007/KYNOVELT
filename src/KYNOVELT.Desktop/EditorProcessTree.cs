using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace KYNOVELT.Desktop;

// Hold same-image Electron descendants through close. A terminal, extension host or
// another user's unrelated Code process must never become a close target.
internal sealed class EditorProcessTree : IDisposable
{
    private readonly List<Process> children = [];
    private bool complete;
    internal bool Exited => complete && children.All(process => process.HasExited);

    internal static EditorProcessTree Capture(IReadOnlyList<DesktopCandidate> reviewed)
    {
        var tree = new EditorProcessTree();
        var parents = reviewed.DistinctBy(item => item.Pid).ToDictionary(item => item.Pid, item => item.Started);
        string image = reviewed[0].Image;
        using var snapshot = CreateToolhelp32Snapshot(2, 0);
        if (snapshot.IsInvalid) return tree;
        var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
        if (!Process32FirstW(snapshot, ref entry)) return tree;
        var candidates = new List<(int Pid, int Parent)>();
        do
        {
            if (entry.Name.Equals(Path.GetFileName(image), StringComparison.OrdinalIgnoreCase))
                candidates.Add((entry.Pid, entry.Parent));
        } while (Process32NextW(snapshot, ref entry));
        tree.complete = Marshal.GetLastWin32Error() == 18; // ERROR_NO_MORE_FILES
        for (int depth = 0; depth < 16; depth++)
        {
            int before = parents.Count;
            foreach (var (pid, parent) in candidates)
            {
                if (!parents.TryGetValue(parent, out var born) || parents.ContainsKey(pid)) continue;
                Process? child = null;
                try
                {
                    child = Process.GetProcessById(pid);
                    var started = child.StartTime.ToUniversalTime();
                    if (started < born || !string.Equals(child.MainModule?.FileName, image, StringComparison.OrdinalIgnoreCase))
                        continue;
                    _ = child.Handle;
                    tree.children.Add(child);
                    parents.Add(pid, started);
                    child = null;
                }
                catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) { }
                catch (System.ComponentModel.Win32Exception) { tree.complete = false; }
                finally { child?.Dispose(); }
            }
            if (before == parents.Count) break;
        }
        return tree;
    }

    public void Dispose()
    {
        foreach (var child in children) child.Dispose();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size, Usage;
        public int Pid;
        public nuint Heap;
        public uint Module, Threads;
        public int Parent, Priority;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Name;
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool Process32FirstW(SafeFileHandle snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool Process32NextW(SafeFileHandle snapshot, ref ProcessEntry entry);
}
