using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;

namespace GtnhBackupManager;

/// <summary>
/// Manages single-instance mutex, Named Pipe UI-wake IPC, Windows HKCU Run startup registry,
/// and a lightweight native Win32 system tray icon (zero WinForms / zero external packages).
/// </summary>
public static class SilentDaemonHost
{
    public const string SingleInstanceMutexName = @"Local\MinecraftTimeMachine_SingleInstance_v3";
    public const string DefaultPipeName = "MinecraftTimeMachine_WakePipe_v3";
    private const string RunSubKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "MinecraftTimeMachine";

    public static bool TrySignalExistingInstance(string command, string pipeName = DefaultPipeName, int timeoutMs = 1500)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.Out);
            client.Connect(timeoutMs);
            var bytes = Encoding.UTF8.GetBytes(command.Trim() + "\n");
            client.Write(bytes, 0, bytes.Length);
            client.Flush();
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static Task RunPipeServerAsync(Action<string> onCommand, CancellationToken ct, string pipeName = DefaultPipeName)
    {
        return Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    using var server = new NamedPipeServerStream(
                        pipeName,
                        PipeDirection.In,
                        1,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous);

                    await server.WaitForConnectionAsync(ct);
                    using var reader = new StreamReader(server, Encoding.UTF8, leaveOpen: true);
                    var line = await reader.ReadLineAsync();
                    if (!string.IsNullOrWhiteSpace(line))
                    {
                        try { onCommand(line.Trim()); } catch { }
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    try { await Task.Delay(300, ct); } catch { break; }
                }
            }
        }, ct);
    }

    public static bool GetRunAtStartupEnabled()
    {
        try
        {
            if (RegOpenKeyExW(HKEY_CURRENT_USER, RunSubKey, 0, KEY_READ, out var hKey) != 0)
            {
                return false;
            }
            try
            {
                uint type = 0;
                uint size = 0;
                var rc = RegQueryValueExW(hKey, RunValueName, IntPtr.Zero, ref type, IntPtr.Zero, ref size);
                return rc == 0 && size > 0;
            }
            finally
            {
                RegCloseKey(hKey);
            }
        }
        catch
        {
            return false;
        }
    }

    public static bool SetRunAtStartup(bool enabled, string exePath)
    {
        try
        {
            if (RegCreateKeyExW(HKEY_CURRENT_USER, RunSubKey, 0, null, 0, KEY_SET_VALUE | KEY_READ, IntPtr.Zero, out var hKey, out _) != 0)
            {
                return false;
            }
            try
            {
                if (!enabled)
                {
                    var delRc = RegDeleteValueW(hKey, RunValueName);
                    return delRc == 0 || delRc == 2; // ERROR_FILE_NOT_FOUND == 2
                }

                var cmdValue = $"\"{exePath}\" --silent";
                var bytes = Encoding.Unicode.GetBytes(cmdValue + "\0");
                var rc = RegSetValueExW(hKey, RunValueName, 0, REG_SZ, bytes, (uint)bytes.Length);
                return rc == 0;
            }
            finally
            {
                RegCloseKey(hKey);
            }
        }
        catch
        {
            return false;
        }
    }

    public sealed class Win32TrayIcon : IDisposable
    {
        private const int WM_DESTROY = 0x0002;
        private const int WM_CLOSE = 0x0010;
        private const int WM_APP = 0x8000;
        private const int WM_TRAYICON = WM_APP + 1;
        private const int WM_LBUTTONDBLCLK = 0x0203;
        private const int WM_RBUTTONUP = 0x0205;

        private const uint NIM_ADD = 0x00000000;
        private const uint NIM_DELETE = 0x00000002;
        private const uint NIF_MESSAGE = 0x00000001;
        private const uint NIF_ICON = 0x00000002;
        private const uint NIF_TIP = 0x00000004;

        private const uint TPM_RETURNCMD = 0x0100;
        private const uint TPM_RIGHTBUTTON = 0x0002;
        private const uint MF_STRING = 0x00000000;
        private const uint MF_SEPARATOR = 0x00000800;

        private const uint CMD_OPEN_UI = 1001;
        private const uint CMD_TRIGGER_BACKUP = 1002;
        private const uint CMD_TOGGLE_PAUSE = 1003;
        private const uint CMD_EXIT = 1004;

        private readonly Action _onOpenUi;
        private readonly Action _onTriggerBackup;
        private readonly Func<bool> _onTogglePause;
        private readonly Func<bool> _isPaused;
        private readonly Action _onExit;

        private Thread? _thread;
        private IntPtr _hwnd = IntPtr.Zero;
        private IntPtr _hIcon = IntPtr.Zero;
        private WndProcDelegate? _wndProcRef;
        private bool _disposed;

        public Win32TrayIcon(
            Action onOpenUi,
            Action onTriggerBackup,
            Func<bool> onTogglePause,
            Func<bool> isPaused,
            Action onExit)
        {
            _onOpenUi = onOpenUi;
            _onTriggerBackup = onTriggerBackup;
            _onTogglePause = onTogglePause;
            _isPaused = isPaused;
            _onExit = onExit;
        }

        public void Start()
        {
            if (_thread != null) return;
            _thread = new Thread(RunMessageLoop)
            {
                IsBackground = true,
                Name = "Win32TrayThread"
            };
            if (OperatingSystem.IsWindows())
            {
                _thread.SetApartmentState(ApartmentState.STA);
            }
            _thread.Start();
        }

        private void RunMessageLoop()
        {
            try
            {
                var hInst = GetModuleHandleW(null);
                var className = "McTimeMachineTrayWnd_" + Guid.NewGuid().ToString("N")[..8];
                _wndProcRef = WndProc;

                var wc = new WNDCLASSEXW
                {
                    cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                    lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcRef),
                    hInstance = hInst,
                    lpszClassName = className
                };

                if (RegisterClassExW(ref wc) == 0) return;

                _hwnd = CreateWindowExW(
                    0,
                    className,
                    "Minecraft时光机",
                    0,
                    0, 0, 0, 0,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    hInst,
                    IntPtr.Zero);

                if (_hwnd == IntPtr.Zero) return;

                var exePath = Environment.ProcessPath;
                if (!string.IsNullOrEmpty(exePath))
                {
                    var smallIcons = new IntPtr[1];
                    if (ExtractIconExW(exePath, 0, null, smallIcons, 1) > 0 && smallIcons[0] != IntPtr.Zero)
                    {
                        _hIcon = smallIcons[0];
                    }
                }
                if (_hIcon == IntPtr.Zero)
                {
                    _hIcon = LoadIconW(IntPtr.Zero, new IntPtr(32512)); // IDI_APPLICATION
                }

                var nid = CreateNotifyData(_hwnd, _hIcon, "Minecraft时光机 · 后台静默守护中");
                Shell_NotifyIconW(NIM_ADD, ref nid);

                while (GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
                {
                    TranslateMessage(ref msg);
                    DispatchMessageW(ref msg);
                }

                nid = CreateNotifyData(_hwnd, IntPtr.Zero, string.Empty);
                Shell_NotifyIconW(NIM_DELETE, ref nid);
            }
            catch { }
        }

        private IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            if (msg == WM_TRAYICON)
            {
                var evt = unchecked((int)(lParam.ToInt64() & 0xFFFF));
                if (evt == WM_LBUTTONDBLCLK)
                {
                    Task.Run(_onOpenUi);
                }
                else if (evt == WM_RBUTTONUP)
                {
                    ShowContextMenu(hwnd);
                }
                return IntPtr.Zero;
            }
            if (msg == WM_CLOSE)
            {
                DestroyWindow(hwnd);
                return IntPtr.Zero;
            }
            if (msg == WM_DESTROY)
            {
                PostQuitMessage(0);
                return IntPtr.Zero;
            }
            return DefWindowProcW(hwnd, msg, wParam, lParam);
        }

        private void ShowContextMenu(IntPtr hwnd)
        {
            var menu = CreatePopupMenu();
            if (menu == IntPtr.Zero) return;

            try
            {
                AppendMenuW(menu, MF_STRING, new UIntPtr(CMD_OPEN_UI), "打开主界面");
                AppendMenuW(menu, MF_STRING, new UIntPtr(CMD_TRIGGER_BACKUP), "立即执行自动备份");
                AppendMenuW(menu, MF_STRING, new UIntPtr(CMD_TOGGLE_PAUSE), _isPaused() ? "恢复自动备份" : "暂停自动备份");
                AppendMenuW(menu, MF_SEPARATOR, UIntPtr.Zero, string.Empty);
                AppendMenuW(menu, MF_STRING, new UIntPtr(CMD_EXIT), "彻底退出");

                GetCursorPos(out var pt);
                SetForegroundWindow(hwnd);
                var cmd = TrackPopupMenu(menu, TPM_RETURNCMD | TPM_RIGHTBUTTON, pt.X, pt.Y, 0, hwnd, IntPtr.Zero);
                switch (cmd)
                {
                    case CMD_OPEN_UI:
                        Task.Run(_onOpenUi);
                        break;
                    case CMD_TRIGGER_BACKUP:
                        Task.Run(_onTriggerBackup);
                        break;
                    case CMD_TOGGLE_PAUSE:
                        Task.Run(() => _onTogglePause());
                        break;
                    case CMD_EXIT:
                        Task.Run(_onExit);
                        break;
                }
            }
            finally
            {
                DestroyMenu(menu);
            }
        }

        private static NOTIFYICONDATAW CreateNotifyData(IntPtr hwnd, IntPtr hIcon, string tip)
        {
            return new NOTIFYICONDATAW
            {
                cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
                hWnd = hwnd,
                uID = 1,
                uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
                uCallbackMessage = WM_TRAYICON,
                hIcon = hIcon,
                szTip = tip
            };
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_hwnd != IntPtr.Zero)
            {
                try { PostMessageW(_hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero); } catch { }
            }
        }
    }

    private static readonly IntPtr HKEY_CURRENT_USER = new(unchecked((int)0x80000001));
    private const uint KEY_READ = 0x20019;
    private const uint KEY_SET_VALUE = 0x0002;
    private const uint REG_SZ = 1;

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegOpenKeyExW(IntPtr hKey, string lpSubKey, uint ulOptions, uint samDesired, out IntPtr phkResult);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegCreateKeyExW(IntPtr hKey, string lpSubKey, uint reserved, string? lpClass, uint dwOptions, uint samDesired, IntPtr lpSecurityAttributes, out IntPtr phkResult, out uint lpdwDisposition);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegQueryValueExW(IntPtr hKey, string lpValueName, IntPtr lpReserved, ref uint lpType, IntPtr lpData, ref uint lpcbData);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegSetValueExW(IntPtr hKey, string lpValueName, uint reserved, uint dwType, byte[] lpData, uint cbData);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegDeleteValueW(IntPtr hKey, string lpValueName);

    [DllImport("advapi32.dll")]
    private static extern int RegCloseKey(IntPtr hKey);

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public POINT pt;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowExW(uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle, int x, int y, int nWidth, int nHeight, IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern int GetMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessageW(ref MSG lpMsg);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int nExitCode);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadIconW(IntPtr hInstance, IntPtr lpIconName);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconExW(string lpszFile, int nIconIndex, IntPtr[]? phiconLarge, IntPtr[]? phiconSmall, uint nIcons);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AppendMenuW(IntPtr hMenu, uint uFlags, UIntPtr uIDNewItem, string lpNewItem);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenu(IntPtr hMenu, uint uFlags, int x, int y, int nReserved, IntPtr hWnd, IntPtr prcRect);
}
