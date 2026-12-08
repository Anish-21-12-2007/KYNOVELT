using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace KYNOVELT.Desktop;

internal sealed class Win32TrayHost : ITrayHost
{
    private const uint TrayIconId = 1;
    private const uint TrayCallbackMessage = 0x8001; // WM_APP + 1
    private const uint NimAdd = 0x00000000;
    private const uint NimModify = 0x00000001;
    private const uint NimDelete = 0x00000002;
    private const uint NimSetVersion = 0x00000004;
    private const uint NotifyIconVersion4 = 4;
    private const uint NifMessage = 0x00000001;
    private const uint NifIcon = 0x00000002;
    private const uint NifTip = 0x00000004;
    private const uint NifInfo = 0x00000010;
    private const uint NifShowTip = 0x00000080;
    private const uint NiifInfo = 0x00000001;

    private const int WmLButtonDblClk = 0x0203;
    private const int WmLButtonUp = 0x0202;
    private const int NinSelect = 0x0400;
    private const int NinKeySelect = 0x0401;
    private const int WmRButtonUp = 0x0205;
    private const int WmContextMenu = 0x007B;
    private const int NinBalloonUserClick = 0x0405;
    private const int WmNull = 0x0000;

    private const uint MfString = 0x00000000;
    private const uint MfSeparator = 0x00000800;
    private const uint MfGrayed = 0x00000001;
    private const uint TpmRightButton = 0x0002;
    private const uint TpmReturnCmd = 0x0100;

    private const int CmdOpen = 1001;
    private const int CmdReview = 1002;
    private const int CmdPauseToggle = 1003;
    private const int CmdEmergencyStop = 1004;
    private const int CmdExit = 1005;

    private HwndSource? source;
    private nint iconHandle;
    private bool ownsIconHandle;
    private uint taskbarCreatedMessage;
    private bool iconAdded;
    private bool disposed;
    private ExecutionLifecycleState currentState = ExecutionLifecycleState.Idle;
    private bool paused;
    private bool pendingApproval;
    private string currentTooltip = "KYNOVELT — Idle";

    public bool IsAvailable => iconAdded && !disposed;
    public string StatusDetail { get; private set; } = "System tray not initialized";

    public event Action? OpenRequested;
    public event Action? ReviewApprovalRequested;
    public event Action? PauseToggleRequested;
    public event Action? EmergencyStopRequested;
    public event Action? ExitRequested;

    public bool Initialize()
    {
        if (disposed) return false;
        if (iconAdded) return true;

        try
        {
            var parameters = new HwndSourceParameters("KYNOVELT_TrayHost")
            {
                Width = 0,
                Height = 0,
                WindowStyle = 0,
                // Context menus and the TaskbarCreated broadcast need a top-level window.
                ParentWindow = IntPtr.Zero
            };
            source = new HwndSource(parameters);
            source.AddHook(WndProc);

            taskbarCreatedMessage = RegisterWindowMessageW("TaskbarCreated");
            iconHandle = LoadProcessOrDefaultIcon(out ownsIconHandle);

            if (!AddIcon())
            {
                StatusDetail = "Windows notification area unavailable; keeping main window controllable.";
                CleanupWindow();
                return false;
            }

            StatusDetail = "System tray active";
            return true;
        }
        catch (Exception ex) when (ex is ExternalException or InvalidOperationException)
        {
            StatusDetail = "Windows notification area unavailable; keeping main window controllable.";
            CleanupWindow();
            return false;
        }
    }

    public void UpdateState(ExecutionLifecycleState executionState, bool isPaused, bool hasPendingApproval, string statusSummary)
    {
        currentState = executionState;
        paused = isPaused;
        pendingApproval = hasPendingApproval;
        string clean = string.IsNullOrWhiteSpace(statusSummary) ? executionState.ToString() : statusSummary.Trim();
        string tip = $"KYNOVELT — {clean}";
        currentTooltip = tip.Length <= 127 ? tip : tip[..127];

        if (!IsAvailable || source == null) return;
        var data = CreateNotifyData(NifTip);
        data.szTip = currentTooltip;
        Shell_NotifyIconW(NimModify, ref data);
    }

    public void ShowGenericNotification(string title, string body)
    {
        if (!IsAvailable || source == null) return;
        string safeTitle = SanitizeSingleLine(title, 63);
        string safeBody = SanitizeSingleLine(body, 255);
        if (safeTitle.Length == 0 || safeBody.Length == 0) return;

        var data = CreateNotifyData(NifInfo);
        data.szInfoTitle = safeTitle;
        data.szInfo = safeBody;
        data.dwInfoFlags = NiifInfo;
        Shell_NotifyIconW(NimModify, ref data);
    }

    private bool AddIcon()
    {
        if (source == null) return false;
        var data = CreateNotifyData(NifMessage | NifIcon | NifTip | NifShowTip);
        data.uCallbackMessage = TrayCallbackMessage;
        data.hIcon = iconHandle;
        data.szTip = currentTooltip;
        iconAdded = Shell_NotifyIconW(NimAdd, ref data);
        if (iconAdded)
        {
            data.uTimeoutOrVersion = NotifyIconVersion4;
            Shell_NotifyIconW(NimSetVersion, ref data);
        }
        return iconAdded;
    }

    private NotifyIconData CreateNotifyData(uint flags) => new()
    {
        cbSize = (uint)Marshal.SizeOf<NotifyIconData>(),
        hWnd = source!.Handle,
        uID = TrayIconId,
        uFlags = flags
    };

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (taskbarCreatedMessage != 0 && (uint)msg == taskbarCreatedMessage)
        {
            AddIcon();
            handled = true;
            return IntPtr.Zero;
        }

        if ((uint)msg == TrayCallbackMessage)
        {
            int eventId = unchecked((int)(lParam.ToInt64() & 0xFFFF));
            if (eventId is WmLButtonUp or WmLButtonDblClk or NinSelect or NinKeySelect)
            {
                OpenRequested?.Invoke();
                handled = true;
            }
            else if (eventId == NinBalloonUserClick)
            {
                if (pendingApproval) ReviewApprovalRequested?.Invoke();
                else OpenRequested?.Invoke();
                handled = true;
            }
            else if (eventId is WmRButtonUp or WmContextMenu)
            {
                ShowContextMenu();
                handled = true;
            }
        }

        return IntPtr.Zero;
    }

    private void ShowContextMenu()
    {
        if (source == null || disposed) return;
        nint menu = CreatePopupMenu();
        if (menu == 0) return;
        try
        {
            string statusLine = $"Status: {DescribeState(currentState)}";
            AppendMenuW(menu, MfString, (nuint)CmdOpen, "Open KYNOVELT");
            AppendMenuW(menu, MfString | MfGrayed, 0, statusLine);
            AppendMenuW(menu, MfSeparator, 0, null);
            AppendMenuW(menu, MfString | (pendingApproval ? 0u : MfGrayed), (nuint)CmdReview, "Review pending approval");
            AppendMenuW(menu, MfString | (currentState is ExecutionLifecycleState.Stopped or ExecutionLifecycleState.ShuttingDown ? MfGrayed : 0u),
                (nuint)CmdPauseToggle, paused ? "Resume availability" : "Pause new objectives");
            AppendMenuW(menu, MfString | (currentState is ExecutionLifecycleState.Stopped or ExecutionLifecycleState.ShuttingDown ? MfGrayed : 0u),
                (nuint)CmdEmergencyStop, "Emergency stop");
            AppendMenuW(menu, MfSeparator, 0, null);
            AppendMenuW(menu, MfString, (nuint)CmdExit, "Exit KYNOVELT");

            if (!GetCursorPos(out var pt)) return;
            SetForegroundWindow(source.Handle);
            uint cmd = TrackPopupMenuEx(menu, TpmRightButton | TpmReturnCmd, pt.X, pt.Y, source.Handle, IntPtr.Zero);
            PostMessageW(source.Handle, WmNull, IntPtr.Zero, IntPtr.Zero);

            switch ((int)cmd)
            {
                case CmdOpen: OpenRequested?.Invoke(); break;
                case CmdReview: ReviewApprovalRequested?.Invoke(); break;
                case CmdPauseToggle: PauseToggleRequested?.Invoke(); break;
                case CmdEmergencyStop: EmergencyStopRequested?.Invoke(); break;
                case CmdExit: ExitRequested?.Invoke(); break;
            }
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    private static string DescribeState(ExecutionLifecycleState state) => state switch
    {
        ExecutionLifecycleState.Idle => "Idle",
        ExecutionLifecycleState.ExecutingTask => "Executing authorized task",
        ExecutionLifecycleState.WaitingForApproval => "Waiting for approval",
        ExecutionLifecycleState.Paused => "Paused for new objectives",
        ExecutionLifecycleState.Stopped => "Emergency stopped",
        ExecutionLifecycleState.ShuttingDown => "Shutting down",
        _ => state.ToString()
    };

    private static string SanitizeSingleLine(string value, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        string cleaned = new string(value.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return cleaned.Length <= maxLen ? cleaned : cleaned[..maxLen];
    }

    private static nint LoadProcessOrDefaultIcon(out bool owns)
    {
        owns = false;
        string? exe = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(exe))
        {
            nint[] small = [0];
            uint extracted = ExtractIconExW(exe, 0, null, small, 1);
            if (extracted > 0 && small[0] != 0)
            {
                owns = true;
                return small[0];
            }
        }
        return LoadIconW(0, 32512); // IDI_APPLICATION
    }

    private void CleanupWindow()
    {
        if (iconAdded && source != null)
        {
            var data = CreateNotifyData(0);
            Shell_NotifyIconW(NimDelete, ref data);
            iconAdded = false;
        }
        if (ownsIconHandle && iconHandle != 0)
        {
            DestroyIcon(iconHandle);
            iconHandle = 0;
            ownsIconHandle = false;
        }
        if (source != null)
        {
            source.RemoveHook(WndProc);
            source.Dispose();
            source = null;
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        CleanupWindow();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PointStruct { public int X, Y; }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NotifyIconData lpData);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint ExtractIconExW(string lpszFile, int nIconIndex, nint[]? phiconLarge, nint[]? phiconSmall, uint nIcons);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint LoadIconW(nint hInstance, nint lpIconName);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(nint hIcon);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll")]
    private static extern nint CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool AppendMenuW(nint hMenu, uint uFlags, nuint uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(nint hMenu);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out PointStruct lpPoint);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenuEx(nint hMenu, uint uFlags, int x, int y, IntPtr hwnd, IntPtr lptpm);

    [DllImport("user32.dll")]
    private static extern bool PostMessageW(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
}
