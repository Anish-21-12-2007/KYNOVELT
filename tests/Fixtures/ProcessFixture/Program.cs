using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace ProcessFixture;

internal static class Program
{
    private const uint WmClose = 0x0010;
    private const uint WmDestroy = 0x0002;
    private const uint WsOverlappedWindow = 0x00CF0000;
    private const uint WsVisible = 0x10000000;
    private const int SwShowNoActivate = 4;
    private const int CwUseDefault = unchecked((int)0x80000000);

    private delegate nint WndProcDelegate(nint hWnd, uint msg, nuint wParam, nint lParam);

    private static bool ignoreClose;
    private static readonly WndProcDelegate KeepAliveWndProc = WindowProc;

    [STAThread]
    public static int Main(string[] args)
    {
        if (args is ["--hide-crash-restore-bubble", "--no-first-run", "--disable-session-crashed-bubble", "--profile-directory=Profile 7", "https://www.google.com/search?q=C%23%20tips"] &&
            File.Exists(Path.Combine(AppContext.BaseDirectory, "test-navigation.fixture")))
        {
            File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "received.fixture"), string.Join('\n', args));
            return DesktopObjectiveWindow.Run(browser: false, checkbox: true);
        }

        if (args.Length == 0 || args is ["--hide-crash-restore-bubble", "--no-first-run", "--disable-session-crashed-bubble"])
        {
            string marker = Path.Combine(AppContext.BaseDirectory, "launch-window.fixture");
            if (File.Exists(marker))
                return File.ReadAllText(marker) switch
                {
                    "desktop-code" => DesktopObjectiveWindow.Run(browser: false),
                    "desktop-tab-dialog" => DesktopObjectiveWindow.Run(browser: false, closePrompt: "Close all tabs?"),
                    "desktop-save-dialog" => DesktopObjectiveWindow.Run(browser: false, closePrompt: "Close all tabs? Unsaved changes will be lost."),
                    "desktop-chrome" => DesktopObjectiveWindow.Run(browser: true),
                    _ => RunWindow(["--window", "KYNOVELT isolated provider launch fixture"])
                };
            Console.Error.WriteLine("ProcessFixture requires a mode argument.");
            return 2;
        }

        return args[0] switch
        {
            "--echo" => RunEcho(args),
            "--stderr" => RunStderr(args),
            "--sleep" => RunSleep(args),
            "--spawn-child" => RunSpawnChild(args),
            "--large-output" => RunLargeOutput(args),
            "--secret-output" => RunSecretOutput(),
            "--env-dump" => RunEnvDump(),
            "--codex-rpc" => CodexRpcFixture.Run(args.Skip(1).FirstOrDefault()),
            "--window" => RunWindow(args),
            "--site-preview" => DesktopObjectiveWindow.ShowLocalSite(),
            "--gesture-window" => GestureWindow.Run(args),
            "--checkbox-window" => DesktopObjectiveWindow.Run(browser: false, checkbox: true),
            _ => UnknownMode(args[0])
        };
    }

    private static int UnknownMode(string mode)
    {
        Console.Error.WriteLine($"Unknown mode: {mode}");
        return 2;
    }

    private static int RunEcho(string[] args)
    {
        string text = args.Length > 1 ? string.Join(' ', args.Skip(1)) : "";
        Console.WriteLine(text);
        return 0;
    }

    private static int RunStderr(string[] args)
    {
        string text = args.Length > 1 ? args[1] : "";
        int exitCode = 0;
        for (int i = 2; i < args.Length - 1; i++)
        {
            if (args[i] == "--exit" && int.TryParse(args[i + 1], out int parsed))
                exitCode = parsed;
        }

        Console.WriteLine($"stdout:{text}");
        Console.Error.WriteLine($"stderr:{text}");
        return exitCode;
    }

    private static int RunSleep(string[] args)
    {
        int ms = args.Length > 1 && int.TryParse(args[1], out int parsed) && parsed >= 0 ? parsed : 1000;
        Thread.Sleep(ms);
        Console.WriteLine("done");
        return 0;
    }

    private static int RunSpawnChild(string[] args)
    {
        int ms = args.Length > 1 && int.TryParse(args[1], out int parsed) && parsed >= 0 ? parsed : 10000;
        string? exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath))
        {
            Console.Error.WriteLine("Missing ProcessPath.");
            return 3;
        }

        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        if (Path.GetFileNameWithoutExtension(exePath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            psi.ArgumentList.Add(typeof(Program).Assembly.Location);
        psi.ArgumentList.Add("--sleep");
        psi.ArgumentList.Add(ms.ToString());

        using var child = Process.Start(psi);
        if (child == null)
        {
            Console.Error.WriteLine("Failed to start child process.");
            return 4;
        }

        if (args.Length == 3 && args[2] == "--signal") File.WriteAllText("child.pid", child.Id.ToString());
        Console.WriteLine($"child_pid={child.Id}");
        Console.Out.Flush();
        child.WaitForExit();
        Console.WriteLine($"child_exit={child.ExitCode}");
        return child.ExitCode;
    }

    private static int RunLargeOutput(string[] args)
    {
        long totalBytes = args.Length > 1 && long.TryParse(args[1], out long parsed) && parsed >= 0 ? parsed : 70000;
        using var stdout = Console.OpenStandardOutput();
        byte[] line = new byte[100];
        Array.Fill(line, (byte)'A');
        line[99] = (byte)'\n';

        long remaining = totalBytes;
        while (remaining > 0)
        {
            int chunk = (int)Math.Min(remaining, line.Length);
            stdout.Write(line, 0, chunk);
            remaining -= chunk;
        }
        stdout.Flush();
        return 0;
    }

    private static int RunSecretOutput()
    {
        Console.WriteLine("safe-prefix-line");
        Console.WriteLine("Authorization: Bearer synthetic_bearer_token_1234567890abcdef");
        Console.WriteLine("token=sk-synthetic_openai_key_1234567890abcdef");
        Console.WriteLine("OPENAI_API_KEY=sk-synthetic_env_key_1234567890abcdef");
        Console.WriteLine("api_key=synthetic_key_value_123456");
        Console.WriteLine("safe-suffix-line");
        return 0;
    }

    private static int RunEnvDump()
    {
        var entries = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string key)
                entries[key] = entry.Value as string ?? "";
        }

        foreach (var pair in entries)
            Console.WriteLine($"ENV:{pair.Key}={pair.Value}");

        return 0;
    }

    private static int RunWindow(string[] args)
    {
        string title = args.Length > 1 ? args[1] : "ProcessFixture Window";
        ignoreClose = args.Any(a => string.Equals(a, "--ignore-close", StringComparison.OrdinalIgnoreCase));

        nint hInstance = GetModuleHandleW(null);
        string className = $"AuraProcessFixtureWindow_{Environment.ProcessId}";

        var wndClass = new WndClassExW
        {
            cbSize = (uint)Marshal.SizeOf<WndClassExW>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(KeepAliveWndProc),
            hInstance = hInstance,
            lpszClassName = className
        };

        ushort atom = RegisterClassExW(ref wndClass);
        if (atom == 0)
        {
            Console.Error.WriteLine($"RegisterClassExW failed: {Marshal.GetLastWin32Error()}");
            return 5;
        }

        nint hwnd = CreateWindowExW(
            0,
            className,
            title,
            WsOverlappedWindow | WsVisible,
            CwUseDefault,
            CwUseDefault,
            320,
            200,
            0,
            0,
            hInstance,
            0);

        if (hwnd == 0)
        {
            Console.Error.WriteLine($"CreateWindowExW failed: {Marshal.GetLastWin32Error()}");
            return 6;
        }

        ShowWindow(hwnd, SwShowNoActivate);
        UpdateWindow(hwnd);

        while (GetMessageW(out var msg, 0, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }

        return 0;
    }

    private static nint WindowProc(nint hWnd, uint msg, nuint wParam, nint lParam)
    {
        if (msg == WmClose)
        {
            if (ignoreClose)
                return 0;

            DestroyWindow(hWnd);
            return 0;
        }

        if (msg == WmDestroy)
        {
            PostQuitMessage(0);
            return 0;
        }

        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClassExW
    {
        public uint cbSize;
        public uint style;
        public nint lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public nint hInstance;
        public nint hIcon;
        public nint hCursor;
        public nint hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public nint hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg
    {
        public nint hwnd;
        public uint message;
        public nuint wParam;
        public nint lParam;
        public uint time;
        public int ptX;
        public int ptY;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint GetModuleHandleW(string? lpModuleName);

    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WndClassExW lpwcx);

    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowExW(
        uint dwExStyle,
        string lpClassName,
        string lpWindowName,
        uint dwStyle,
        int x,
        int y,
        int nWidth,
        int nHeight,
        nint hWndParent,
        nint hMenu,
        nint hInstance,
        nint lpParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(nint hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateWindow(nint hWnd);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern int GetMessageW(out Msg lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TranslateMessage(ref Msg lpMsg);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint DispatchMessageW(ref Msg lpMsg);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int nExitCode);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint DefWindowProcW(nint hWnd, uint msg, nuint wParam, nint lParam);
}
