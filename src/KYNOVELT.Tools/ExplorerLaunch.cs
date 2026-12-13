using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using KYNOVELT.Core;

namespace KYNOVELT.Tools;

// Ask the desktop Explorer instance to execute the reviewed binary using its
// own standard token. Never fall back to inheriting an elevated browser token.
internal static class ExplorerLaunch
{
    internal static bool Required(ApprovedApplicationEntry app, bool elevatedRequest, bool administrator) =>
        administrator && !elevatedRequest && app.Kind == ApplicationKind.Desktop &&
        Path.GetFileName(app.ExecutablePath).Equals("chrome.exe", StringComparison.OrdinalIgnoreCase);

    internal static void Open(PinnedExecutable exe, IReadOnlyList<string> arguments, CancellationToken token)
    {
        if (!Path.GetFileName(exe.Path).Equals("chrome.exe", StringComparison.OrdinalIgnoreCase))
            throw new RejectedRequest("Only Chrome uses this launch route.");
        WithDesktopShell(shell =>
        {
            CommandCatalog.VerifyPinned(exe);
            token.ThrowIfCancellationRequested();
            ((dynamic)shell).ShellExecute(exe.Path, WindowsProcessNative.BuildArguments(arguments),
                Path.GetDirectoryName(exe.Path)!, "open", 1);
        });
    }

    internal static void WithDesktopShell(Action<object> use)
    {
        object? windows = null, desktop = null, browser = null, view = null, folder = null, shell = null;
        try
        {
            windows = Activator.CreateInstance(Type.GetTypeFromCLSID(new("9BA05972-F6A8-11CF-A442-00A0C90A8F39"), true)!)!;
            object location = 0, root = 0;
            desktop = ((IShellWindows)windows).FindWindowSW(ref location, ref root, 8, out int hwnd, 1);
            if (desktop == null || !StandardExplorer((nint)hwnd))
                throw new RejectedRequest("No standard Windows desktop shell is available. Start KYNOVELT normally to open Chrome.");
            Guid service = new("4C96BE40-915C-11CF-99D3-00AA004AE837");
            Guid browserId = typeof(IShellBrowser).GUID;
            ((IServices)desktop).QueryService(ref service, ref browserId, out browser);
            ((IShellBrowser)browser).QueryActiveShellView(out view);
            Guid dispatch = new("00020400-0000-0000-C000-000000000046");
            ((IShellView)view).GetItemObject(0, ref dispatch, out folder);
            shell = ((dynamic)folder).Application;
            use(shell);
        }
        finally
        {
            foreach (var item in new[] { shell, folder, view, browser, desktop, windows })
                if (item != null && Marshal.IsComObject(item)) Marshal.ReleaseComObject(item);
        }
    }

    private static bool StandardExplorer(nint hwnd)
    {
        if (hwnd == 0 || GetWindowThreadProcessId(hwnd, out uint pid) == 0) return false;
        using var process = OpenProcess(0x1000, false, pid);
        if (process.IsInvalid || !WindowsProcessNative.QueryFullProcessImageName(process).Equals(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"),
            StringComparison.OrdinalIgnoreCase) || !OpenProcessToken(process, 8, out var access)) return false;
        using (access)
        using (var identity = new WindowsIdentity(access.DangerousGetHandle()))
        using (var self = WindowsIdentity.GetCurrent())
            return self.User != null && identity.User != null && self.User.Equals(identity.User) &&
                GetTokenInformation(access, 20 /* TokenElevation */, out int elevated, sizeof(int), out _) && elevated == 0;
    }

    // COM declarations preserve the inherited vtable slots before each used method.
    [ComImport, Guid("85CB6900-4D95-11CF-960C-0080C7F4EE85"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface IShellWindows
    {
        void Count(); void Item(); void NewEnum(); void Register(); void RegisterPending();
        void Revoke(); void OnNavigate(); void OnActivated();
        [return: MarshalAs(UnmanagedType.IDispatch)]
        object FindWindowSW([In, MarshalAs(UnmanagedType.Struct)] ref object location,
            [In, MarshalAs(UnmanagedType.Struct)] ref object root, int type, out int hwnd, int flags);
    }

    [ComImport, Guid("6D5140C1-7436-11CE-8034-00AA006009FA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IServices
    {
        void QueryService(ref Guid service, ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object result);
    }

    [ComImport, Guid("000214E2-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellBrowser
    {
        void GetWindow(); void Help(); void InsertMenus(); void SetMenu(); void RemoveMenus(); void SetStatusText();
        void EnableModeless(); void Translate(); void Browse(); void GetStream(); void GetControl(); void SendControl();
        void QueryActiveShellView([MarshalAs(UnmanagedType.IUnknown)] out object view);
    }

    [ComImport, Guid("000214E3-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellView
    {
        void GetWindow(); void Help(); void Translate(); void EnableModeless(); void Activate(); void Refresh();
        void Create(); void Destroy(); void GetInfo(); void AddPages(); void Save(); void SelectItem();
        void GetItemObject(uint item, ref Guid iid, [MarshalAs(UnmanagedType.IDispatch)] out object result);
    }

    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("kernel32")] private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("advapi32")] private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int kind,
        out int value, int length, out int size);
    [DllImport("advapi32")] private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);
}
