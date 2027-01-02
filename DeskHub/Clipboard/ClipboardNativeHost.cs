using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace DeskHub.Clipboard;

// Dedicated Win32 message-only window thread hosting both:
// 1) AddClipboardFormatListener (WM_CLIPBOARDUPDATE) for 0%-CPU clipboard monitoring
// 2) RegisterHotKey (WM_HOTKEY) for global quick-picker hotkey invocation
// Uses [UnmanagedCallersOnly] for 100% Native AOT compatibility.
internal sealed unsafe class ClipboardNativeHost : IDisposable
{
    const int HotkeyId = 0x4448; // 'DH'
    const uint WmDestroy = 0x0002;
    const uint WmClose = 0x0010;
    const uint WmHotkey = 0x0312;
    const uint WmClipboardUpdate = 0x031D;
    const uint WmAppSetHotkey = 0x8001;
    const string WindowClassName = "DeskHubClipboardMsgWindow";
    static readonly IntPtr HwndMessage = new(-3);

    static readonly ConcurrentDictionary<IntPtr, ClipboardNativeHost> Instances = new();
    static readonly object ClassLock = new();
    static ushort classAtom;

    readonly object hotkeyGate = new();
    readonly ManualResetEventSlim ready = new(false);
    Thread? thread;
    IntPtr hwnd;
    bool disposed;
    bool hotkeyRegistered;
    bool pendingEnable;
    uint pendingMods;
    uint pendingVk;
    TaskCompletionSource<bool>? pendingHotkeyTcs;

    internal event Action? ClipboardUpdated;
    internal event Action? HotkeyPressed;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WndClassExW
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
    struct Msg
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int ptX;
        public int ptY;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PointStruct
    {
        public int X;
        public int Y;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern ushort RegisterClassExW(ref WndClassExW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr CreateWindowExW(
        int dwExStyle, string lpClassName, string lpWindowName, int dwStyle,
        int x, int y, int nWidth, int nHeight,
        IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    static extern int GetMessageW(out Msg lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    static extern bool TranslateMessage(ref Msg lpMsg);

    [DllImport("user32.dll")]
    static extern IntPtr DispatchMessageW(ref Msg lpMsg);

    [DllImport("user32.dll")]
    static extern void PostQuitMessage(int nExitCode);

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll")]
    static extern bool GetCursorPos(out PointStruct lpPoint);

    [DllImport("user32.dll")]
    static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    static extern IntPtr SetThreadDpiAwarenessContext(IntPtr dpiContext);

    internal static (int X, int Y) GetCursorPhysicalPoint()
    {
        IntPtr prev = SetThreadDpiAwarenessContext(new IntPtr(-4)); // PER_MONITOR_AWARE_V2
        try
        {
            return GetCursorPos(out var pt) ? (pt.X, pt.Y) : (0, 0);
        }
        finally
        {
            if (prev != IntPtr.Zero) SetThreadDpiAwarenessContext(prev);
        }
    }

    internal static IntPtr CaptureForegroundWindow() => GetForegroundWindow();

    internal void Start()
    {
        if (disposed || thread != null) return;
        thread = new Thread(MessageLoop)
        {
            IsBackground = true,
            Name = "DeskHub.ClipboardNative"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        ready.Wait(TimeSpan.FromSeconds(2));
    }

    internal bool SetHotkey(string? hotkeyText, bool enabled)
    {
        if (disposed) return false;
        IntPtr target = hwnd;
        if (target == IntPtr.Zero) return !enabled;

        uint mods = 0, vk = 0;
        if (enabled)
        {
            if (!ClipboardHotkey.TryParse(hotkeyText, out var chord)) return false;
            mods = chord.Modifiers | ClipboardHotkey.ModNoRepeat;
            vk = chord.VirtualKey;
        }

        TaskCompletionSource<bool> tcs;
        lock (hotkeyGate)
        {
            pendingHotkeyTcs?.TrySetCanceled();
            tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
            pendingEnable = enabled;
            pendingMods = mods;
            pendingVk = vk;
            pendingHotkeyTcs = tcs;
        }

        if (!PostMessageW(target, WmAppSetHotkey, IntPtr.Zero, IntPtr.Zero))
            return false;

        try
        {
            return tcs.Task.Wait(TimeSpan.FromSeconds(1.5)) && tcs.Task.Result;
        }
        catch
        {
            return false;
        }
    }

    void MessageLoop()
    {
        try
        {
            EnsureClassRegistered();
            IntPtr hInstance = GetModuleHandleW(null);
            IntPtr window = CreateWindowExW(
                0, WindowClassName, string.Empty, 0,
                0, 0, 0, 0, HwndMessage, IntPtr.Zero, hInstance, IntPtr.Zero);
            if (window == IntPtr.Zero)
            {
                ready.Set();
                return;
            }

            hwnd = window;
            Instances[window] = this;
            AddClipboardFormatListener(window);
            ready.Set();

            while (GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessageW(ref msg);
            }
        }
        catch
        {
            ready.Set();
        }
        finally
        {
            IntPtr h = hwnd;
            hwnd = IntPtr.Zero;
            if (h != IntPtr.Zero) Instances.TryRemove(h, out _);
            lock (hotkeyGate)
            {
                pendingHotkeyTcs?.TrySetResult(false);
                pendingHotkeyTcs = null;
            }
        }
    }

    static void EnsureClassRegistered()
    {
        if (classAtom != 0) return;
        lock (ClassLock)
        {
            if (classAtom != 0) return;
            IntPtr hInstance = GetModuleHandleW(null);
            delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr, IntPtr> proc = &StaticWndProc;
            var wc = new WndClassExW
            {
                cbSize = (uint)Marshal.SizeOf<WndClassExW>(),
                hInstance = hInstance,
                lpszClassName = WindowClassName,
                lpfnWndProc = (IntPtr)proc
            };
            ushort atom = RegisterClassExW(ref wc);
            if (atom == 0 && Marshal.GetLastWin32Error() != 1410) // ERROR_CLASS_ALREADY_EXISTS
                throw new InvalidOperationException($"RegisterClassExW failed: {Marshal.GetLastWin32Error()}");
            classAtom = atom != 0 ? atom : (ushort)1;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static IntPtr StaticWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (Instances.TryGetValue(hWnd, out var host))
            return host.HandleMessage(hWnd, msg, wParam, lParam);
        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    IntPtr HandleMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WmClipboardUpdate:
                try { ClipboardUpdated?.Invoke(); } catch { }
                return IntPtr.Zero;

            case WmHotkey when wParam.ToInt32() == HotkeyId:
                try { HotkeyPressed?.Invoke(); } catch { }
                return IntPtr.Zero;

            case WmAppSetHotkey:
                ApplyPendingHotkey(hWnd);
                return IntPtr.Zero;

            case WmClose:
                DestroyWindow(hWnd);
                return IntPtr.Zero;

            case WmDestroy:
                if (hotkeyRegistered)
                {
                    UnregisterHotKey(hWnd, HotkeyId);
                    hotkeyRegistered = false;
                }
                RemoveClipboardFormatListener(hWnd);
                PostQuitMessage(0);
                return IntPtr.Zero;

            default:
                return DefWindowProcW(hWnd, msg, wParam, lParam);
        }
    }

    void ApplyPendingHotkey(IntPtr hWnd)
    {
        bool enable;
        uint mods;
        uint vk;
        TaskCompletionSource<bool>? tcs;
        lock (hotkeyGate)
        {
            enable = pendingEnable;
            mods = pendingMods;
            vk = pendingVk;
            tcs = pendingHotkeyTcs;
            pendingHotkeyTcs = null;
        }

        if (hotkeyRegistered)
        {
            UnregisterHotKey(hWnd, HotkeyId);
            hotkeyRegistered = false;
        }

        bool ok = true;
        if (enable && vk != 0)
        {
            hotkeyRegistered = RegisterHotKey(hWnd, HotkeyId, mods, vk);
            ok = hotkeyRegistered;
        }

        tcs?.TrySetResult(ok);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        IntPtr target = hwnd;
        if (target != IntPtr.Zero)
        {
            PostMessageW(target, WmClose, IntPtr.Zero, IntPtr.Zero);
        }
        try { thread?.Join(1000); } catch { }
        ready.Dispose();
    }
}
