using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace DeskHub;

internal static unsafe class UiSupport
{
    const uint CfUnicodeText = 13;
    const uint GmemMoveable = 0x0002;
    const uint RrfRtRegDword = 0x00000010;
    const int SwRestore = 9;
    static readonly IntPtr HkeyCurrentUser = unchecked((IntPtr)(long)0x80000001);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    static extern int RegGetValueW(IntPtr hkey, string subKey, string value, uint flags, IntPtr type, out int data, ref int size);

    [DllImport("user32.dll")]
    static extern bool EnumWindows(delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int> lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll")]
    static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
    [DllImport("user32.dll")]
    static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")]
    static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")]
    static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")]
    static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")]
    static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")]
    static extern bool BringWindowToTop(IntPtr hWnd);
    [DllImport("user32.dll")]
    static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);
    [DllImport("user32.dll")]
    static extern short GetAsyncKeyState(int vKey);
    [DllImport("kernel32.dll")]
    static extern uint GetCurrentThreadId();

    internal static bool IsAltPressed() => (GetAsyncKeyState(0x12) & 0x8000) != 0;

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool OpenClipboard(IntPtr hWndNewOwner);
    [DllImport("user32.dll", SetLastError = true)]
    static extern bool EmptyClipboard();
    [DllImport("user32.dll", SetLastError = true)]
    static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);
    [DllImport("user32.dll", SetLastError = true)]
    static extern bool CloseClipboard();
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr GlobalLock(IntPtr hMem);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GlobalUnlock(IntPtr hMem);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr GlobalFree(IntPtr hMem);

    internal static bool SystemUsesDarkTheme()
    {
        int size = sizeof(int);
        return RegGetValueW(HkeyCurrentUser,
            @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
            "AppsUseLightTheme", RrfRtRegDword, IntPtr.Zero, out int value, ref size) == 0 && value == 0;
    }

    internal static bool CopyText(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        if (!OpenClipboard(IntPtr.Zero)) return false;
        IntPtr mem = IntPtr.Zero;
        try
        {
            if (!EmptyClipboard()) return false;
            var chars = text.ToCharArray();
            int bytes = (chars.Length + 1) * sizeof(char);
            mem = GlobalAlloc(GmemMoveable, (UIntPtr)bytes);
            if (mem == IntPtr.Zero) return false;
            IntPtr ptr = GlobalLock(mem);
            if (ptr == IntPtr.Zero) return false;
            try
            {
                Marshal.Copy(chars, 0, ptr, chars.Length);
                Marshal.WriteInt16(ptr, chars.Length * sizeof(char), 0);
            }
            finally { GlobalUnlock(mem); }
            if (SetClipboardData(CfUnicodeText, mem) == IntPtr.Zero) return false;
            mem = IntPtr.Zero; // Ownership transferred to the clipboard.
            return true;
        }
        finally
        {
            if (mem != IntPtr.Zero) GlobalFree(mem);
            CloseClipboard();
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static int FindProcessWindowCallback(IntPtr hwnd, IntPtr lParam)
    {
        GetWindowThreadProcessId(hwnd, out uint wpid);
        if (wpid == (uint)Environment.ProcessId && IsWindowVisible(hwnd))
        {
            *(IntPtr*)lParam = hwnd;
            return 0;
        }
        return 1;
    }

    internal static void EnsureForeground() => EnsureForeground(IntPtr.Zero);

    internal static void EnsureForeground(IntPtr target)
    {
        try
        {
            if (target == IntPtr.Zero)
                EnumWindows(&FindProcessWindowCallback, (IntPtr)(&target));
            if (target == IntPtr.Zero) return;
            if (IsIconic(target)) ShowWindow(target, SwRestore);
            if (SetForegroundWindow(target)) return;

            IntPtr fg = GetForegroundWindow();
            uint fgThread = fg != IntPtr.Zero ? GetWindowThreadProcessId(fg, out _) : 0;
            uint curThread = GetCurrentThreadId();
            bool attached = fgThread != 0 && fgThread != curThread && AttachThreadInput(curThread, fgThread, true);
            try
            {
                BringWindowToTop(target);
                SetForegroundWindow(target);
            }
            finally
            {
                if (attached) AttachThreadInput(curThread, fgThread, false);
            }
        }
        catch { }
    }

    internal static void RestoreForegroundWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        try
        {
            if (!IsWindowVisible(hwnd)) return;
            SetForegroundWindow(hwnd);
        }
        catch { }
    }
}
