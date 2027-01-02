using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;

namespace DeskHub.Mobile;

internal static class PcControlService
{
    const uint CF_UNICODETEXT = 13;
    const uint CF_DIB = 8;
    const uint CF_HDROP = 15;
    const uint GMEM_MOVEABLE = 0x0002;
    const uint WM_SYSCOMMAND = 0x0112;
    const nint HWND_BROADCAST = 0xFFFF;
    const nint SC_MONITORPOWER = 0xF170;
    const int SM_CXSCREEN = 0;
    const int SM_CYSCREEN = 1;
    const int SM_XVIRTUALSCREEN = 76;
    const int SM_YVIRTUALSCREEN = 77;
    const int SM_CXVIRTUALSCREEN = 78;
    const int SM_CYVIRTUALSCREEN = 79;
    const uint SRCCOPY = 0x00CC0020;
    const uint INPUT_MOUSE = 0;
    const uint INPUT_KEYBOARD = 1;
    const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    const uint KEYEVENTF_KEYUP = 0x0002;
    const uint KEYEVENTF_UNICODE = 0x0004;
    const uint MOUSEEVENTF_MOVE = 0x0001;
    const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    const uint MOUSEEVENTF_LEFTUP = 0x0004;
    const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
    const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
    const uint MOUSEEVENTF_WHEEL = 0x0800;
    const uint MOUSEEVENTF_HWHEEL = 0x1000;
    const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;
    const uint MOUSEEVENTF_ABSOLUTE = 0x8000;
    const uint QDC_ALL_PATHS = 0x00000001;
    const uint QDC_ONLY_ACTIVE_PATHS = 0x00000002;
    const uint QDC_DATABASE_CURRENT = 0x00000004;
    const uint DISPLAYCONFIG_TOPOLOGY_INTERNAL = 0x00000001;
    const uint DISPLAYCONFIG_TOPOLOGY_CLONE = 0x00000002;
    const uint DISPLAYCONFIG_TOPOLOGY_EXTEND = 0x00000004;
    const uint DISPLAYCONFIG_TOPOLOGY_EXTERNAL = 0x00000008;
    const uint SDC_TOPOLOGY_CLONE = 0x00000002;
    const uint SDC_TOPOLOGY_EXTEND = 0x00000004;
    const uint SDC_APPLY = 0x00000080;
    const int ERROR_INSUFFICIENT_BUFFER = 122;
    const int ERROR_ACCESS_DENIED = 5;

    static readonly Guid CLSID_MMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    static readonly Guid IID_IMMDeviceEnumerator = new("A95664D2-9614-4F35-A746-DE8DB63617E6");
    static readonly Guid IID_IAudioEndpointVolume = new("5CDF2C82-841E-4546-9722-0CF74078229A");
    static readonly Guid IID_IAudioMeterInformation = new("C02216F6-8C67-4B5B-9D00-D008E73E0064");
    static readonly Guid IID_IAsyncInfo = new("00000036-0000-0000-C000-000000000046");
    static readonly Guid IID_SmtcManagerStatics = new("2050C4EE-11A0-57DE-AED7-C97C70338245");

    [DllImport("user32.dll")] static extern bool OpenClipboard(nint hWndNewOwner);
    [DllImport("user32.dll")] static extern bool CloseClipboard();
    [DllImport("user32.dll")] static extern bool EmptyClipboard();
    [DllImport("user32.dll")] static extern nint GetClipboardData(uint uFormat);
    [DllImport("user32.dll")] static extern nint SetClipboardData(uint uFormat, nint hMem);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern uint RegisterClipboardFormatW(string lpszFormat);
    [DllImport("user32.dll")] static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vKey);
    [DllImport("user32.dll")] static extern bool LockWorkStation();
    [DllImport("powrprof.dll", SetLastError = true)] static extern bool SetSuspendState(bool hibernate, bool forceCritical, bool disableWakeEvent);
    [DllImport("user32.dll")] static extern nint OpenInputDesktop(uint dwFlags, bool fInherit, uint dwDesiredAccess);
    [DllImport("user32.dll")] static extern bool CloseDesktop(nint hDesktop);
    [DllImport("user32.dll")] static extern bool PostMessageW(nint hWnd, uint msg, nint wParam, nint lParam);
    [DllImport("user32.dll")] static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPathArrayElements, out uint numModeInfoArrayElements);
    [DllImport("user32.dll")] static extern int QueryDisplayConfig(uint flags, ref uint numPathArrayElements, [Out] DISPLAYCONFIG_PATH_INFO[] pathArray, ref uint numModeInfoArrayElements, [Out] DISPLAYCONFIG_MODE_INFO[] modeInfoArray, out uint currentTopologyId);
    [DllImport("user32.dll")] static extern int QueryDisplayConfig(uint flags, ref uint numPathArrayElements, [Out] DISPLAYCONFIG_PATH_INFO[] pathArray, ref uint numModeInfoArrayElements, [Out] DISPLAYCONFIG_MODE_INFO[] modeInfoArray, nint currentTopologyId);
    [DllImport("user32.dll")] static extern int SetDisplayConfig(uint numPathArrayElements, nint pathArray, uint numModeInfoArrayElements, nint modeInfoArray, uint flags);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int nIndex);
    [DllImport("user32.dll")] static extern nint SetThreadDpiAwarenessContext(nint dpiContext);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT lpPoint);
    [DllImport("user32.dll")] static extern bool SetCursorPos(int X, int Y);
    [DllImport("user32.dll")] static extern nint GetDC(nint hWnd);

    [StructLayout(LayoutKind.Sequential)]
    struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    struct LUID { public uint LowPart; public int HighPart; }

    [StructLayout(LayoutKind.Sequential)]
    struct DISPLAYCONFIG_RATIONAL { public uint Numerator; public uint Denominator; }

    [StructLayout(LayoutKind.Sequential)]
    struct DISPLAYCONFIG_PATH_SOURCE_INFO
    {
        public LUID adapterId;
        public uint id;
        public uint modeInfoIdx;
        public uint statusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct DISPLAYCONFIG_PATH_TARGET_INFO
    {
        public LUID adapterId;
        public uint id;
        public uint modeInfoIdx;
        public uint outputTechnology;
        public uint rotation;
        public uint scaling;
        public DISPLAYCONFIG_RATIONAL refreshRate;
        public uint scanLineOrdering;
        public int targetAvailable;
        public uint statusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct DISPLAYCONFIG_PATH_INFO
    {
        public DISPLAYCONFIG_PATH_SOURCE_INFO sourceInfo;
        public DISPLAYCONFIG_PATH_TARGET_INFO targetInfo;
        public uint flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct DISPLAYCONFIG_MODE_INFO
    {
        public uint infoType;
        public uint id;
        public LUID adapterId;
        public ulong data0, data1, data2, data3, data4, data5;
    }

    static readonly object DisplaySwitchLock = new();
    [DllImport("user32.dll")] static extern int ReleaseDC(nint hWnd, nint hDC);
    [DllImport("user32.dll", SetLastError = true)] static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);
    [DllImport("user32.dll")] static extern uint MapVirtualKeyW(uint uCode, uint uMapType);
    [DllImport("comdlg32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool GetOpenFileNameW(ref OPENFILENAME lpofn);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern uint DragQueryFileW(nint hDrop, uint iFile, StringBuilder? lpszFile, uint cch);

    [DllImport("kernel32.dll")] static extern nint GlobalAlloc(uint uFlags, nuint dwBytes);
    [DllImport("kernel32.dll")] static extern nint GlobalLock(nint hMem);
    [DllImport("kernel32.dll")] static extern bool GlobalUnlock(nint hMem);
    [DllImport("kernel32.dll")] static extern nint GlobalFree(nint hMem);
    [DllImport("kernel32.dll")] static extern nuint GlobalSize(nint hMem);
    [DllImport("shlwapi.dll")] static extern nint SHCreateMemStream(byte[] pInit, uint cbInit);
    [DllImport("gdiplus.dll")] static extern int GdiplusStartup(out nint token, ref GdiplusStartupInput input, nint output);
    [DllImport("gdiplus.dll")] static extern int GdipCreateBitmapFromStream(nint stream, out nint bitmap);
    [DllImport("gdiplus.dll")] static extern int GdipDisposeImage(nint image);
    [DllImport("gdiplus.dll")] static extern int GdipGetImageWidth(nint image, out uint width);
    [DllImport("gdiplus.dll")] static extern int GdipGetImageHeight(nint image, out uint height);
    [DllImport("gdiplus.dll")] static extern int GdipBitmapLockBits(nint bitmap, ref GdipRectI rect, uint flags, int format, out GdipBitmapData lockedBitmapData);
    [DllImport("gdiplus.dll")] static extern int GdipBitmapUnlockBits(nint bitmap, ref GdipBitmapData lockedBitmapData);

    [StructLayout(LayoutKind.Sequential)]
    struct GdiplusStartupInput
    {
        public uint GdiplusVersion;
        public nint DebugEventCallback;
        public int SuppressBackgroundThread;
        public int SuppressExternalCodecs;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct GdipRectI { public int X, Y, Width, Height; }

    [StructLayout(LayoutKind.Sequential)]
    struct GdipBitmapData
    {
        public uint Width;
        public uint Height;
        public int Stride;
        public int PixelFormat;
        public nint Scan0;
        public nuint Reserved;
    }

    static readonly object GdiPlusLock = new();
    static nint gdiPlusToken;
    static bool gdiPlusReady;

    static bool EnsureGdiPlus()
    {
        if (gdiPlusReady) return gdiPlusToken != 0;
        lock (GdiPlusLock)
        {
            if (gdiPlusReady) return gdiPlusToken != 0;
            gdiPlusReady = true;
            try
            {
                var input = new GdiplusStartupInput { GdiplusVersion = 1 };
                if (GdiplusStartup(out var token, ref input, 0) == 0) gdiPlusToken = token;
            }
            catch { gdiPlusToken = 0; }
            return gdiPlusToken != 0;
        }
    }

    [DllImport("gdi32.dll")] static extern nint CreateCompatibleDC(nint hdc);
    [DllImport("gdi32.dll")] static extern nint CreateCompatibleBitmap(nint hdc, int nWidth, int nHeight);
    [DllImport("gdi32.dll")] static extern nint SelectObject(nint hdc, nint hgdiobj);
    [DllImport("gdi32.dll")] static extern bool BitBlt(nint hdcDest, int xDest, int yDest, int width, int height, nint hdcSrc, int xSrc, int ySrc, uint rop);
    [DllImport("gdi32.dll")] static extern int GetDIBits(nint hdc, nint hbmp, uint uStartScan, uint cScanLines, byte[]? lpvBits, ref BITMAPINFO lpbi, uint uUsage);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(nint hObject);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(nint hdc);

    [DllImport("ole32.dll")] static extern int CoInitializeEx(nint pvReserved, uint dwCoInit);
    [DllImport("ole32.dll")] static extern void CoUninitialize();
    [DllImport("ole32.dll")] static extern int CoCreateInstance(ref Guid rclsid, nint pUnkOuter, uint dwClsContext, ref Guid riid, out nint ppv);

    [DllImport("combase.dll")] static extern int RoInitialize(int initType);
    [DllImport("combase.dll")] static extern void RoUninitialize();
    [DllImport("combase.dll", CharSet = CharSet.Unicode)] static extern int WindowsCreateString(string sourceString, uint length, out nint hstring);
    [DllImport("combase.dll")] static extern int WindowsDeleteString(nint hstring);
    [DllImport("combase.dll")] static extern int RoGetActivationFactory(nint activatableClassId, ref Guid iid, out nint factory);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int QueryInterfaceFn(nint self, ref Guid riid, out nint ppv);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate uint ReleaseFn(nint self);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int GetDefaultAudioEndpointFn(nint self, int dataFlow, int role, out nint ppEndpoint);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int ActivateFn(nint self, ref Guid iid, uint clsCtx, nint activationParams, out nint ppInterface);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int SetMasterVolumeLevelScalarFn(nint self, float fLevel, ref Guid eventContext);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int GetMasterVolumeLevelScalarFn(nint self, out float pfLevel);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int SetMuteFn(nint self, int bMute, ref Guid eventContext);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int GetMuteFn(nint self, out int pbMute);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int GetPeakValueFn(nint self, out float pfPeak);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int OutPtrFn(nint self, out nint result);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int OutIntFn(nint self, out int value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int OutUIntFn(nint self, out uint value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int VectorGetAtFn(nint self, uint index, out nint item);

    [StructLayout(LayoutKind.Sequential)]
    struct INPUT
    {
        public uint type;
        public INPUTUNION U;
    }

    [StructLayout(LayoutKind.Explicit)]
    struct INPUTUNION
    {
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public MOUSEINPUT mi;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MOUSEINPUT
    {
        public int dx, dy;
        public uint mouseData, dwFlags, time;
        public nint dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public nint dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct OPENFILENAME
    {
        public int lStructSize;
        public nint hwndOwner;
        public nint hInstance;
        public string? lpstrFilter;
        public nint lpstrCustomFilter;
        public int nMaxCustFilter;
        public int nFilterIndex;
        public nint lpstrFile;
        public int nMaxFile;
        public nint lpstrFileTitle;
        public int nMaxFileTitle;
        public string? lpstrInitialDir;
        public string? lpstrTitle;
        public int Flags;
        public short nFileOffset;
        public short nFileExtension;
        public string? lpstrDefExt;
        public nint lCustData;
        public nint lpfnHook;
        public string? lpTemplateName;
        public nint pvReserved;
        public int dwReserved;
        public int FlagsEx;
    }

    internal static string? PickSingleFile(string filter, string title)
    {
        string? picked = null;
        var t = new Thread(() =>
        {
            const int maxChars = 4096;
            nint buf = Marshal.AllocHGlobal(maxChars * 2);
            try
            {
                Marshal.WriteInt16(buf, 0);
                var ofn = new OPENFILENAME
                {
                    lStructSize = Marshal.SizeOf<OPENFILENAME>(),
                    lpstrFilter = filter,
                    lpstrFile = buf,
                    nMaxFile = maxChars,
                    lpstrTitle = title,
                    Flags = 0x00080000 | 0x00001000 | 0x00000008 // EXPLORER | FILEMUSTEXIST | NOCHANGEDIR
                };
                if (GetOpenFileNameW(ref ofn))
                    picked = Marshal.PtrToStringUni(buf);
            }
            finally { Marshal.FreeHGlobal(buf); }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.IsBackground = true;
        t.Start();
        t.Join();
        return string.IsNullOrWhiteSpace(picked) ? null : picked;
    }

    internal static string[] PickMultipleFiles() =>
        PickMultipleWithFilter(
            "所有文件 (*.*)\0*.*\0图片与视频\0*.png;*.jpg;*.jpeg;*.webp;*.gif;*.mp4\0\0",
            "选择要发送到 MobileHub 的文件或照片（可多选）");

    internal static string[] PickMultipleImages() =>
        PickMultipleWithFilter(
            "图片文件 (*.png;*.jpg;*.webp;*.gif;*.bmp)\0*.png;*.jpg;*.jpeg;*.webp;*.gif;*.bmp\0所有文件 (*.*)\0*.*\0\0",
            "选择要发送到 MobileHub 的图片（可多选）");

    static string[] PickMultipleWithFilter(string filter, string title)
    {
        string[] picked = [];
        var t = new Thread(() =>
        {
            const int maxChars = 65536;
            nint buf = Marshal.AllocHGlobal(maxChars * 2);
            try
            {
                Marshal.WriteInt16(buf, 0);
                var ofn = new OPENFILENAME
                {
                    lStructSize = Marshal.SizeOf<OPENFILENAME>(),
                    lpstrFilter = filter,
                    lpstrFile = buf,
                    nMaxFile = maxChars,
                    lpstrTitle = title,
                    Flags = 0x00080000 | 0x00000200 | 0x00001000 | 0x00000008 // EXPLORER | ALLOWMULTISELECT | FILEMUSTEXIST | NOCHANGEDIR
                };
                if (!GetOpenFileNameW(ref ofn)) return;
                List<string> parts = [];
                int offset = 0;
                while (offset < maxChars)
                {
                    string? s = Marshal.PtrToStringUni(buf + offset * 2);
                    if (string.IsNullOrEmpty(s)) break;
                    parts.Add(s);
                    offset += s.Length + 1;
                }
                if (parts.Count == 1)
                {
                    picked = [parts[0]];
                }
                else if (parts.Count > 1)
                {
                    string dir = parts[0];
                    picked = parts.Skip(1).Select(name => Path.Combine(dir, name)).ToArray();
                }
            }
            finally { Marshal.FreeHGlobal(buf); }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.IsBackground = true;
        t.Start();
        t.Join();
        return picked;
    }

    internal static readonly object ClipLock = new();
    internal static Action<int>? ClipboardCaptureSuppressor;
    internal static bool EnableDesktopSync;

    static bool SendInputsInternal(INPUT[] inputs)
    {
        if (inputs.Length == 0) return true;
        int cb = Marshal.SizeOf<INPUT>();
        uint sent = SendInput((uint)inputs.Length, inputs, cb);
        if (sent == 0 && EnableDesktopSync)
        {
            try
            {
                if (DesktopStreamNative.DesktopSyncInputDesktop(out _) != 0)
                    sent = SendInput((uint)inputs.Length, inputs, cb);
            }
            catch { }
        }
        return sent > 0;
    }

    internal static uint ClipboardSequence() => GetClipboardSequenceNumber();

    internal static (string[] Files, byte[]? ImagePng, int ImageWidth, int ImageHeight) ReadClipboardMedia()
    {
        lock (ClipLock)
        {
            for (int attempt = 0; attempt < 5; attempt++)
            {
                if (!OpenClipboard(0)) { Thread.Sleep(15); continue; }
                try
                {
                    nint hDrop = GetClipboardData(CF_HDROP);
                    if (hDrop != 0)
                    {
                        uint count = DragQueryFileW(hDrop, 0xFFFFFFFF, null, 0);
                        if (count > 0 && count <= 200)
                        {
                            List<string> list = [];
                            for (uint i = 0; i < count; i++)
                            {
                                uint len = DragQueryFileW(hDrop, i, null, 0);
                                if (len == 0 || len > 4096) continue;
                                var sb = new StringBuilder((int)len + 2);
                                if (DragQueryFileW(hDrop, i, sb, (uint)sb.Capacity) > 0)
                                {
                                    string p = sb.ToString();
                                    if (File.Exists(p)) list.Add(p);
                                }
                            }
                            if (list.Count > 0) return ([.. list], null, 0, 0);
                        }
                    }

                    nint hDib = GetClipboardData(CF_DIB);
                    if (hDib != 0)
                    {
                        nuint size = GlobalSize(hDib);
                        if (size > 40 && size <= 32 * 1024 * 1024)
                        {
                            nint ptr = GlobalLock(hDib);
                            if (ptr != 0)
                            {
                                try
                                {
                                    var dib = new byte[(int)size];
                                    Marshal.Copy(ptr, dib, 0, dib.Length);
                                    int w = BitConverter.ToInt32(dib, 4);
                                    int h = Math.Abs(BitConverter.ToInt32(dib, 8));
                                    var png = TryConvertDibToPng(dib);
                                    if (png != null) return ([], png, w, h);
                                }
                                finally { GlobalUnlock(hDib); }
                            }
                        }
                    }
                    return ([], null, 0, 0);
                }
                finally { CloseClipboard(); }
            }
            return ([], null, 0, 0);
        }
    }

    internal static (string? Text, byte[]? ImagePng, uint Sequence) ReadClipboard()
    {
        var (text, png, _, _, seq) = ReadClipboardDetailed();
        return (text, png, seq);
    }

    internal static (string? Text, byte[]? ImagePng, int ImageWidth, int ImageHeight, uint Sequence) ReadClipboardDetailed()
    {
        lock (ClipLock)
        {
            uint seq = GetClipboardSequenceNumber();
            for (int attempt = 0; attempt < 5; attempt++)
            {
                if (!OpenClipboard(0)) { Thread.Sleep(15); continue; }
                try
                {
                    nint hText = GetClipboardData(CF_UNICODETEXT);
                    if (hText != 0)
                    {
                        nint ptr = GlobalLock(hText);
                        if (ptr != 0)
                        {
                            try
                            {
                                string? text = Marshal.PtrToStringUni(ptr);
                                return (text, null, 0, 0, seq);
                            }
                            finally { GlobalUnlock(hText); }
                        }
                    }
                    nint hDib = GetClipboardData(CF_DIB);
                    if (hDib != 0)
                    {
                        nuint size = GlobalSize(hDib);
                        if (size > 40 && size <= 32 * 1024 * 1024)
                        {
                            nint ptr = GlobalLock(hDib);
                            if (ptr != 0)
                            {
                                try
                                {
                                    var dib = new byte[(int)size];
                                    Marshal.Copy(ptr, dib, 0, dib.Length);
                                    int w = BitConverter.ToInt32(dib, 4);
                                    int h = Math.Abs(BitConverter.ToInt32(dib, 8));
                                    var png = TryConvertDibToPng(dib);
                                    if (png != null) return (null, png, w, h, seq);
                                }
                                finally { GlobalUnlock(hDib); }
                            }
                        }
                    }
                    return (null, null, 0, 0, seq);
                }
                finally { CloseClipboard(); }
            }
            return (null, null, 0, 0, seq);
        }
    }

    internal static byte[]? BuildDibFromPng(byte[] pngBytes)
    {
        if (pngBytes.Length == 0 || !EnsureGdiPlus()) return null;
        nint stream = 0, bmp = 0;
        try
        {
            stream = SHCreateMemStream(pngBytes, (uint)pngBytes.Length);
            if (stream == 0) return null;
            if (GdipCreateBitmapFromStream(stream, out bmp) != 0 || bmp == 0) return null;
            if (GdipGetImageWidth(bmp, out uint uw) != 0 || GdipGetImageHeight(bmp, out uint uh) != 0 || uw == 0 || uh == 0 || uw > 8192 || uh > 8192)
                return null;
            int w = (int)uw, h = (int)uh;
            var rect = new GdipRectI { X = 0, Y = 0, Width = w, Height = h };
            const int pixelFormat32bppArgb = 0x26200A;
            if (GdipBitmapLockBits(bmp, ref rect, 1, pixelFormat32bppArgb, out var data) != 0)
                return null;
            try
            {
                int rowBytes = w * 4;
                int pixelBytes = rowBytes * h;
                var dib = new byte[40 + pixelBytes];
                BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(0, 4), 40);          // biSize
                BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(4, 4), w);           // biWidth
                BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(8, 4), h);           // biHeight (bottom-up for maximum app compatibility)
                BinaryPrimitives.WriteUInt16LittleEndian(dib.AsSpan(12, 2), 1);         // biPlanes
                BinaryPrimitives.WriteUInt16LittleEndian(dib.AsSpan(14, 2), 32);        // biBitCount
                BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(16, 4), 0);          // BI_RGB
                BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(20, 4), pixelBytes); // biSizeImage
                for (int y = 0; y < h; y++)
                {
                    int dstOffset = 40 + (h - 1 - y) * rowBytes;
                    Marshal.Copy(data.Scan0 + y * data.Stride, dib, dstOffset, rowBytes);
                }
                return dib;
            }
            finally { GdipBitmapUnlockBits(bmp, ref data); }
        }
        catch { return null; }
        finally
        {
            if (bmp != 0) GdipDisposeImage(bmp);
            ReleaseCom(stream);
        }
    }

    internal static byte[]? BuildDropFilesPayload(IReadOnlyList<string> filePaths)
    {
        if (filePaths == null || filePaths.Count == 0) return null;
        List<string> resolved = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in filePaths)
        {
            if (string.IsNullOrWhiteSpace(raw) || !File.Exists(raw)) continue;
            string full;
            try { full = Path.GetFullPath(raw); }
            catch { continue; }
            if (seen.Add(full)) resolved.Add(full);
        }
        if (resolved.Count == 0) return null;

        var sb = new StringBuilder();
        foreach (var p in resolved)
        {
            sb.Append(p);
            sb.Append('\0');
        }
        sb.Append('\0');
        byte[] pathBytes = Encoding.Unicode.GetBytes(sb.ToString());
        var dropBytes = new byte[20 + pathBytes.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(dropBytes.AsSpan(0, 4), 20); // DROPFILES.pFiles
        BinaryPrimitives.WriteInt32LittleEndian(dropBytes.AsSpan(16, 4), 1);  // fWide = TRUE
        Buffer.BlockCopy(pathBytes, 0, dropBytes, 20, pathBytes.Length);
        return dropBytes;
    }

    internal static bool WriteClipboardFiles(IReadOnlyList<string> filePaths)
    {
        var dropBytes = BuildDropFilesPayload(filePaths);
        if (dropBytes == null) return false;
        uint dropEffectFmt = RegisterClipboardFormatW("Preferred DropEffect");

        lock (ClipLock)
        {
            for (int attempt = 0; attempt < 5; attempt++)
            {
                if (!OpenClipboard(0)) { Thread.Sleep(15); continue; }
                nint hDrop = 0, hEffect = 0;
                try
                {
                    if (!EmptyClipboard()) return false;

                    hDrop = GlobalAlloc(GMEM_MOVEABLE, (nuint)dropBytes.Length);
                    if (hDrop == 0) return false;
                    nint pDrop = GlobalLock(hDrop);
                    if (pDrop == 0) return false;
                    try { Marshal.Copy(dropBytes, 0, pDrop, dropBytes.Length); }
                    finally { GlobalUnlock(hDrop); }
                    if (SetClipboardData(CF_HDROP, hDrop) == 0) return false;
                    hDrop = 0;

                    if (dropEffectFmt != 0)
                    {
                        hEffect = GlobalAlloc(GMEM_MOVEABLE, 4);
                        if (hEffect != 0)
                        {
                            nint pEffect = GlobalLock(hEffect);
                            if (pEffect != 0)
                            {
                                try { Marshal.WriteInt32(pEffect, 1); } // DROPEFFECT_COPY
                                finally { GlobalUnlock(hEffect); }
                                if (SetClipboardData(dropEffectFmt, hEffect) != 0) hEffect = 0;
                            }
                        }
                    }
                    return true;
                }
                finally
                {
                    if (hDrop != 0) GlobalFree(hDrop);
                    if (hEffect != 0) GlobalFree(hEffect);
                    CloseClipboard();
                }
            }
            return false;
        }
    }

    internal static bool WriteClipboardImage(byte[] pngBytes, string? filePath = null)
    {
        var dib = BuildDibFromPng(pngBytes);
        if (dib == null) return false;

        byte[]? dropBytes = !string.IsNullOrWhiteSpace(filePath)
            ? BuildDropFilesPayload([filePath])
            : null;

        lock (ClipLock)
        {
            for (int attempt = 0; attempt < 5; attempt++)
            {
                if (!OpenClipboard(0)) { Thread.Sleep(15); continue; }
                nint hDib = 0, hDrop = 0;
                try
                {
                    if (!EmptyClipboard()) return false;

                    hDib = GlobalAlloc(GMEM_MOVEABLE, (nuint)dib.Length);
                    if (hDib == 0) return false;
                    nint pDib = GlobalLock(hDib);
                    if (pDib == 0) return false;
                    try { Marshal.Copy(dib, 0, pDib, dib.Length); }
                    finally { GlobalUnlock(hDib); }
                    if (SetClipboardData(CF_DIB, hDib) == 0) return false;
                    hDib = 0; // Ownership transferred to Windows clipboard

                    if (dropBytes != null)
                    {
                        hDrop = GlobalAlloc(GMEM_MOVEABLE, (nuint)dropBytes.Length);
                        if (hDrop != 0)
                        {
                            nint pDrop = GlobalLock(hDrop);
                            if (pDrop != 0)
                            {
                                try { Marshal.Copy(dropBytes, 0, pDrop, dropBytes.Length); }
                                finally { GlobalUnlock(hDrop); }
                                if (SetClipboardData(CF_HDROP, hDrop) != 0) hDrop = 0;
                            }
                        }
                    }
                    return true;
                }
                finally
                {
                    if (hDib != 0) GlobalFree(hDib);
                    if (hDrop != 0) GlobalFree(hDrop);
                    CloseClipboard();
                }
            }
            return false;
        }
    }

    internal static bool WriteClipboardText(string text, bool autoPaste = false)
    {
        bool ok = false;
        lock (ClipLock)
        {
            var bytes = Encoding.Unicode.GetBytes(text + "\0");
            for (int attempt = 0; attempt < 5; attempt++)
            {
                if (!OpenClipboard(0)) { Thread.Sleep(15); continue; }
                try
                {
                    EmptyClipboard();
                    nint hGlobal = GlobalAlloc(GMEM_MOVEABLE, (nuint)bytes.Length);
                    if (hGlobal == 0) return false;
                    nint ptr = GlobalLock(hGlobal);
                    if (ptr == 0) return false;
                    try { Marshal.Copy(bytes, 0, ptr, bytes.Length); }
                    finally { GlobalUnlock(hGlobal); }
                    ok = SetClipboardData(CF_UNICODETEXT, hGlobal) != 0;
                    break;
                }
                finally { CloseClipboard(); }
            }
        }
        if (ok && autoPaste)
        {
            Thread.Sleep(80);
            SendHotkey("Ctrl+V");
        }
        return ok;
    }

    internal static bool OpenUrl(string url)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme is not ("http" or "https")) return false;
        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            return true;
        }
        catch { return false; }
    }

    internal static bool IsWorkstationLocked()
    {
        const uint DESKTOP_SWITCHDESKTOP = 0x0100;
        nint hDesk = OpenInputDesktop(0, false, DESKTOP_SWITCHDESKTOP);
        if (hDesk == 0) return true;
        CloseDesktop(hDesk);
        return false;
    }

    internal static void LockScreen() => LockWorkStation();

    internal static (bool Ok, bool AlreadyLocked) TryLockScreen()
    {
        if (IsWorkstationLocked()) return (true, true);
        return (LockWorkStation(), false);
    }

    internal static void TurnOffDisplay() => PostMessageW(HWND_BROADCAST, WM_SYSCOMMAND, SC_MONITORPOWER, 2);

    internal static bool TryTurnOffDisplay() => PostMessageW(HWND_BROADCAST, WM_SYSCOMMAND, SC_MONITORPOWER, 2);

    internal static string GetDisplayMode()
    {
        try
        {
            if (TryQueryDisplayConfig(QDC_DATABASE_CURRENT, out var paths, out uint pathCount, out uint topo))
            {
                if (topo == DISPLAYCONFIG_TOPOLOGY_CLONE && pathCount >= 2) return "clone";
                if (topo == DISPLAYCONFIG_TOPOLOGY_EXTEND && pathCount >= 2) return "extend";
                if (topo == DISPLAYCONFIG_TOPOLOGY_INTERNAL) return "internal";
                if (topo == DISPLAYCONFIG_TOPOLOGY_EXTERNAL) return "external";
                if (pathCount >= 2) return ClassifyActivePaths(paths, pathCount);
                if (pathCount == 1) return "single";
            }
            if (TryQueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, out var activePaths, out uint activeCount, out _))
            {
                if (activeCount >= 2) return ClassifyActivePaths(activePaths, activeCount);
                if (activeCount == 1) return "single";
            }
        }
        catch { }
        return "unknown";
    }

    internal static (bool Ok, string Mode, string Message) SwitchDisplayMode(string requestedMode)
    {
        lock (DisplaySwitchLock)
        {
            string current = GetDisplayMode();
            string req = (requestedMode ?? "").Trim().ToLowerInvariant();
            string target = req switch
            {
                "clone" => "clone",
                "extend" => "extend",
                "" or "toggle" => current == "clone" ? "extend" : "clone",
                _ => ""
            };
            if (target.Length == 0)
                return (false, current, "不支持的显示器模式");

            if (current == target)
                return (true, current, target == "clone" ? "当前已是屏幕复制" : "当前已是屏幕扩展");

            int targets = CountAvailableDisplayTargets();
            if (targets is >= 0 and < 2)
                return (false, "single", "当前仅检测到一台显示器，无法切换");

            uint flag = target == "clone" ? SDC_TOPOLOGY_CLONE : SDC_TOPOLOGY_EXTEND;
            int err;
            try
            {
                err = SetDisplayConfig(0, 0, 0, 0, SDC_APPLY | flag);
            }
            catch (Exception ex)
            {
                return (false, current, $"切换显示器模式失败：{ex.Message}");
            }

            if (err == 0)
            {
                string actual = GetDisplayMode();
                if (actual != target)
                {
                    Thread.Sleep(150);
                    actual = GetDisplayMode();
                }
                string reported = actual is "clone" or "extend" ? actual : target;
                return (true, reported, reported == "clone" ? "已切换为屏幕复制" : "已切换为屏幕扩展");
            }
            if (err == ERROR_ACCESS_DENIED)
                return (false, current, "当前处于锁屏或受保护界面，无法切换显示器模式");
            return (false, current, $"切换显示器模式失败（错误码 {err}）");
        }
    }

    static bool TryQueryDisplayConfig(uint flags, out DISPLAYCONFIG_PATH_INFO[] paths, out uint pathCount, out uint topologyId)
    {
        paths = [];
        pathCount = 0;
        topologyId = 0;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            int szErr = GetDisplayConfigBufferSizes(flags, out uint numPaths, out uint numModes);
            if (szErr != 0) return false;
            if (numPaths == 0)
            {
                paths = [];
                pathCount = 0;
                return true;
            }
            var p = new DISPLAYCONFIG_PATH_INFO[numPaths];
            var m = new DISPLAYCONFIG_MODE_INFO[Math.Max(1u, numModes)];
            int qErr = (flags & QDC_DATABASE_CURRENT) != 0
                ? QueryDisplayConfig(flags, ref numPaths, p, ref numModes, m, out topologyId)
                : QueryDisplayConfig(flags, ref numPaths, p, ref numModes, m, 0);
            if (qErr == 0)
            {
                paths = p;
                pathCount = numPaths;
                return true;
            }
            if (qErr != ERROR_INSUFFICIENT_BUFFER) return false;
        }
        return false;
    }

    static string ClassifyActivePaths(DISPLAYCONFIG_PATH_INFO[] paths, uint count)
    {
        var sources = new HashSet<(uint Low, int High, uint Id)>();
        uint n = Math.Min(count, (uint)paths.Length);
        for (uint i = 0; i < n; i++)
        {
            var src = paths[i].sourceInfo;
            sources.Add((src.adapterId.LowPart, src.adapterId.HighPart, src.id));
        }
        return sources.Count < n ? "clone" : "extend";
    }

    static int CountAvailableDisplayTargets()
    {
        try
        {
            if (!TryQueryDisplayConfig(QDC_ALL_PATHS, out var paths, out uint count, out _))
                return -1;
            var targets = new HashSet<(uint Low, int High, uint Id)>();
            uint n = Math.Min(count, (uint)paths.Length);
            for (uint i = 0; i < n; i++)
            {
                var tgt = paths[i].targetInfo;
                if (tgt.targetAvailable != 0)
                    targets.Add((tgt.adapterId.LowPart, tgt.adapterId.HighPart, tgt.id));
            }
            return targets.Count;
        }
        catch { return -1; }
    }

    internal static bool Sleep()
    {
        try { return SetSuspendState(hibernate: false, forceCritical: false, disableWakeEvent: false); }
        catch { return false; }
    }

    internal static bool Shutdown() => RunShutdownCommand("/s /t 0");

    internal static bool Restart() => RunShutdownCommand("/r /t 0");

    static bool RunShutdownCommand(string args)
    {
        try
        {
            using var proc = Process.Start(new ProcessStartInfo("shutdown.exe", args)
            {
                UseShellExecute = false,
                CreateNoWindow = true
            });
            return proc != null;
        }
        catch { return false; }
    }

    internal static void SendMediaKey(string action)
    {
        ushort vk = action switch
        {
            "play_pause" => 0xB3,
            "next" => 0xB0,
            "prev" => 0xB1,
            "stop" => 0xB2,
            "mute" => 0xAD,
            "vol_down" => 0xAE,
            "vol_up" => 0xAF,
            _ => 0
        };
        if (vk == 0) return;
        SendKeyCombo([vk]);
    }

    internal static bool TryGetNormalizedCursor(int monitorLeft, int monitorTop, int monitorWidth, int monitorHeight, out double nx, out double ny)
    {
        nx = 0.5;
        ny = 0.5;
        if (monitorWidth <= 0 || monitorHeight <= 0) return false;
        nint prevDpi = SetThreadDpiAwarenessContext((nint)(-4)); // PER_MONITOR_AWARE_V2
        try
        {
            if (!GetCursorPos(out var pt)) return false;
            nx = Math.Clamp((pt.X - monitorLeft) / (double)Math.Max(1, monitorWidth - 1), 0.0, 1.0);
            ny = Math.Clamp((pt.Y - monitorTop) / (double)Math.Max(1, monitorHeight - 1), 0.0, 1.0);
            return true;
        }
        finally
        {
            if (prevDpi != 0) SetThreadDpiAwarenessContext(prevDpi);
        }
    }

    internal static bool MoveMouseNormalized(int monitorLeft, int monitorTop, int monitorWidth, int monitorHeight, double nx, double ny)
    {
        if (monitorWidth <= 0 || monitorHeight <= 0) return false;
        nint prevDpi = SetThreadDpiAwarenessContext((nint)(-4)); // PER_MONITOR_AWARE_V2
        try
        {
            double cx = Math.Clamp(nx, 0.0, 1.0);
            double cy = Math.Clamp(ny, 0.0, 1.0);
            int px = monitorLeft + (int)Math.Round(cx * Math.Max(1, monitorWidth - 1));
            int py = monitorTop + (int)Math.Round(cy * Math.Max(1, monitorHeight - 1));

            int vx = GetSystemMetrics(SM_XVIRTUALSCREEN);
            int vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
            int vw = Math.Max(1, GetSystemMetrics(SM_CXVIRTUALSCREEN));
            int vh = Math.Max(1, GetSystemMetrics(SM_CYVIRTUALSCREEN));

            int absX = Math.Clamp((int)Math.Round((px - vx) * 65535.0 / Math.Max(1, vw - 1)), 0, 65535);
            int absY = Math.Clamp((int)Math.Round((py - vy) * 65535.0 / Math.Max(1, vh - 1)), 0, 65535);

            var input = new INPUT
            {
                type = INPUT_MOUSE,
                U = new INPUTUNION
                {
                    mi = new MOUSEINPUT
                    {
                        dx = absX,
                        dy = absY,
                        dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK
                    }
                }
            };
            bool ok = SendInputsInternal([input]);
            // Also call SetCursorPos so physical pixel coordinate stays exact across mixed-DPI monitors.
            SetCursorPos(px, py);
            return ok;
        }
        finally
        {
            if (prevDpi != 0) SetThreadDpiAwarenessContext(prevDpi);
        }
    }

    internal static bool MoveMouseRelative(int dx, int dy)
    {
        var input = new INPUT
        {
            type = INPUT_MOUSE,
            U = new INPUTUNION
            {
                mi = new MOUSEINPUT
                {
                    dx = dx,
                    dy = dy,
                    dwFlags = MOUSEEVENTF_MOVE
                }
            }
        };
        return SendInputsInternal([input]);
    }

    internal static bool SendMouseButton(string button, string action)
    {
        if (string.Equals(button, "x1", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(button, "x2", StringComparison.OrdinalIgnoreCase))
        {
            uint xBtn = string.Equals(button, "x2", StringComparison.OrdinalIgnoreCase) ? 2u : 1u;
            INPUT MakeX(uint flags) => new()
            {
                type = INPUT_MOUSE,
                U = new INPUTUNION { mi = new MOUSEINPUT { mouseData = xBtn, dwFlags = flags } }
            };
            const uint MOUSEEVENTF_XDOWN = 0x0080;
            const uint MOUSEEVENTF_XUP = 0x0100;
            return action.ToLowerInvariant() switch
            {
                "down" => SendInputsInternal([MakeX(MOUSEEVENTF_XDOWN)]),
                "up" => SendInputsInternal([MakeX(MOUSEEVENTF_XUP)]),
                _ => SendInputsInternal([MakeX(MOUSEEVENTF_XDOWN), MakeX(MOUSEEVENTF_XUP)]),
            };
        }
        var (downFlag, upFlag) = button.ToLowerInvariant() switch
        {
            "right" => (MOUSEEVENTF_RIGHTDOWN, MOUSEEVENTF_RIGHTUP),
            "middle" => (MOUSEEVENTF_MIDDLEDOWN, MOUSEEVENTF_MIDDLEUP),
            _ => (MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_LEFTUP),
        };
        INPUT MakeMouse(uint flags) => new()
        {
            type = INPUT_MOUSE,
            U = new INPUTUNION { mi = new MOUSEINPUT { dwFlags = flags } }
        };

        switch (action.ToLowerInvariant())
        {
            case "down":
                return SendInputsInternal([MakeMouse(downFlag)]);
            case "up":
                return SendInputsInternal([MakeMouse(upFlag)]);
            case "dblclick":
            {
                bool a = SendInputsInternal([MakeMouse(downFlag), MakeMouse(upFlag)]);
                Thread.Sleep(35);
                bool b = SendInputsInternal([MakeMouse(downFlag), MakeMouse(upFlag)]);
                return a && b;
            }
            default:
                return SendInputsInternal([MakeMouse(downFlag), MakeMouse(upFlag)]);
        }
    }

    internal static bool SendMouseWheel(int dx, int dy)
    {
        bool ok = true;
        if (dy != 0)
        {
            var input = new INPUT
            {
                type = INPUT_MOUSE,
                U = new INPUTUNION
                {
                    mi = new MOUSEINPUT
                    {
                        mouseData = unchecked((uint)dy),
                        dwFlags = MOUSEEVENTF_WHEEL
                    }
                }
            };
            ok &= SendInputsInternal([input]);
        }
        if (dx != 0)
        {
            var input = new INPUT
            {
                type = INPUT_MOUSE,
                U = new INPUTUNION
                {
                    mi = new MOUSEINPUT
                    {
                        mouseData = unchecked((uint)dx),
                        dwFlags = MOUSEEVENTF_HWHEEL
                    }
                }
            };
            ok &= SendInputsInternal([input]);
        }
        return ok;
    }

    internal static bool SendUnicodeText(string text, bool pressEnter = false, bool allowClipboardFallback = true)
    {
        bool ok = true;
        if (!string.IsNullOrEmpty(text))
        {
            if (allowClipboardFallback && text.Length > 120)
            {
                // Long voice-dictated paragraph: paste via clipboard and restore previous text afterwards.
                ClipboardCaptureSuppressor?.Invoke(800);
                var (prevText, _, _) = ReadClipboard();
                WriteClipboardText(text, autoPaste: true);
                if (prevText != null)
                {
                    Thread.Sleep(90);
                    ClipboardCaptureSuppressor?.Invoke(600);
                    WriteClipboardText(prevText, autoPaste: false);
                }
            }
            else
            {
                List<INPUT> batch = new(Math.Min(text.Length, 128) * 2);
                for (int i = 0; i < text.Length; i++)
                {
                    char ch = text[i];
                    if (ch == '\r')
                    {
                        if (i + 1 < text.Length && text[i + 1] == '\n') i++;
                        batch.Add(MakeKey(0x0D, false));
                        batch.Add(MakeKey(0x0D, true));
                    }
                    else if (ch == '\n')
                    {
                        batch.Add(MakeKey(0x0D, false));
                        batch.Add(MakeKey(0x0D, true));
                    }
                    else if (ch == '\t')
                    {
                        batch.Add(MakeKey(0x09, false));
                        batch.Add(MakeKey(0x09, true));
                    }
                    else
                    {
                        batch.Add(new INPUT
                        {
                            type = INPUT_KEYBOARD,
                            U = new INPUTUNION { ki = new KEYBDINPUT { wVk = 0, wScan = ch, dwFlags = KEYEVENTF_UNICODE } }
                        });
                        batch.Add(new INPUT
                        {
                            type = INPUT_KEYBOARD,
                            U = new INPUTUNION { ki = new KEYBDINPUT { wVk = 0, wScan = ch, dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP } }
                        });
                    }
                    if (batch.Count >= 128)
                    {
                        ok &= SendInputsInternal(batch.ToArray());
                        batch.Clear();
                    }
                }
                if (batch.Count > 0)
                {
                    ok &= SendInputsInternal(batch.ToArray());
                }
            }
        }
        if (pressEnter)
        {
            ok &= SendKeyCombo([0x0D]);
        }
        return ok;
    }

    internal static void PasteAfterClipboardWrite(bool shiftInsert)
    {
        Thread.Sleep(15);
        if (shiftInsert)
        {
            if ((GetAsyncKeyState(0x10) & 0x8000) != 0) SendKeyEvent("INSERT", "tap");
            else SendHotkey("SHIFT+INSERT");
        }
        else
        {
            if ((GetAsyncKeyState(0x11) & 0x8000) != 0) SendKeyEvent("V", "tap");
            else SendHotkey("CTRL+V");
        }
    }

    internal static bool SendKeyEvent(string key, string action = "tap", IReadOnlyList<string>? mods = null)
    {
        ushort mainVk = ResolveVirtualKey(key);
        if (mainVk == 0) return false;

        if (string.Equals(action, "down", StringComparison.OrdinalIgnoreCase))
            return SendInputsInternal([MakeKey(mainVk, false)]);
        if (string.Equals(action, "up", StringComparison.OrdinalIgnoreCase))
            return SendInputsInternal([MakeKey(mainVk, true)]);

        List<ushort> seq = [];
        if (mods != null)
        {
            foreach (var m in mods)
            {
                ushort mvk = ResolveVirtualKey(m);
                if (mvk != 0 && !seq.Contains(mvk)) seq.Add(mvk);
            }
        }
        if (!seq.Contains(mainVk)) seq.Add(mainVk);
        return SendKeyCombo(seq);
    }

    internal static ushort ResolveVirtualKey(string raw) => raw.Trim().ToUpperInvariant() switch
    {
        "CTRL" or "CONTROL" or "LCTRL" => 0xA2,
        "RCTRL" => 0xA3,
        "ALT" or "LALT" => 0xA4,
        "RALT" => 0xA5,
        "SHIFT" or "LSHIFT" => 0xA0,
        "RSHIFT" => 0xA1,
        "WIN" or "LWIN" or "SUPER" or "META" => 0x5B,
        "RWIN" => 0x5C,
        "MENU" or "APPS" => 0x5D,
        "TAB" => 0x09,
        "ENTER" or "RETURN" => 0x0D,
        "ESC" or "ESCAPE" => 0x1B,
        "SPACE" => 0x20,
        "BACKSPACE" or "BACK" or "BS" => 0x08,
        "CAPSLOCK" or "CAPS" => 0x14,
        "PAUSE" => 0x13,
        "PRTSC" or "PRINTSCREEN" => 0x2C,
        "INSERT" or "INS" => 0x2D,
        "DELETE" or "DEL" => 0x2E,
        "HOME" => 0x24,
        "END" => 0x23,
        "PGUP" or "PAGEUP" => 0x21,
        "PGDN" or "PAGEDOWN" => 0x22,
        "LEFT" or "←" => 0x25,
        "UP" or "↑" => 0x26,
        "RIGHT" or "→" => 0x27,
        "DOWN" or "↓" => 0x28,
        "F1" => 0x70, "F2" => 0x71, "F3" => 0x72, "F4" => 0x73,
        "F5" => 0x74, "F6" => 0x75, "F7" => 0x76, "F8" => 0x77,
        "F9" => 0x78, "F10" => 0x79, "F11" => 0x7A, "F12" => 0x7B,
        "`" or "~" => 0xC0,
        "-" or "_" => 0xBD,
        "=" or "+" => 0xBB,
        "[" or "{" => 0xDB,
        "]" or "}" => 0xDD,
        "\\" or "|" => 0xDC,
        ";" or ":" => 0xBA,
        "'" or "\"" => 0xDE,
        "," or "<" => 0xBC,
        "." or ">" => 0xBE,
        "/" or "?" => 0xBF,
        "NUMLOCK" => 0x90,
        "SCROLLLOCK" => 0x91,
        "NUM0" => 0x60, "NUM1" => 0x61, "NUM2" => 0x62, "NUM3" => 0x63, "NUM4" => 0x64,
        "NUM5" => 0x65, "NUM6" => 0x66, "NUM7" => 0x67, "NUM8" => 0x68, "NUM9" => 0x69,
        "NUM*" or "MULTIPLY" => 0x6A, "NUM+" or "ADD" => 0x6B, "NUM-" or "SUBTRACT" => 0x6D,
        "NUM." or "DECIMAL" => 0x6E, "NUM/" or "DIVIDE" => 0x6F,
        var s when s.StartsWith("VK:", StringComparison.Ordinal) && ushort.TryParse(s[3..], out ushort vkNum) && vkNum is > 0 and <= 0xFE => vkNum,
        var s when s.Length == 1 && char.IsAsciiLetterOrDigit(s[0]) => (ushort)char.ToUpperInvariant(s[0]),
        _ => 0
    };

    internal static bool SendHotkey(string combo)
    {
        if (string.IsNullOrWhiteSpace(combo)) return false;
        List<ushort> keys = [];
        foreach (var raw in combo.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            ushort vk = ResolveVirtualKey(raw);
            if (vk == 0) return false;
            keys.Add(vk);
        }
        if (keys.Count == 0) return false;
        return SendKeyCombo(keys);
    }

    static bool SendKeyCombo(IReadOnlyList<ushort> vks)
    {
        if (vks.Count <= 1)
        {
            var single = new INPUT[] { MakeKey(vks[0], false), MakeKey(vks[0], true) };
            return SendInputsInternal(single);
        }
        // Stagger modifier-down -> key-down -> key-up -> modifier-up with hardware scan codes
        // so Electron, Chromium, WeChat, and native Win32 inputs reliably receive combos.
        var modsDown = new INPUT[vks.Count - 1];
        for (int i = 0; i < vks.Count - 1; i++) modsDown[i] = MakeKey(vks[i], false);
        bool ok = SendInputsInternal(modsDown);
        Thread.Sleep(15);

        ushort mainKey = vks[^1];
        ok &= SendInputsInternal([MakeKey(mainKey, false)]);
        Thread.Sleep(18);
        ok &= SendInputsInternal([MakeKey(mainKey, true)]);
        Thread.Sleep(12);

        var modsUp = new INPUT[vks.Count - 1];
        for (int i = 0; i < vks.Count - 1; i++) modsUp[i] = MakeKey(vks[vks.Count - 2 - i], true);
        ok &= SendInputsInternal(modsUp);
        return ok;
    }

    static INPUT MakeKey(ushort vk, bool up)
    {
        uint flags = up ? KEYEVENTF_KEYUP : 0;
        if (vk is 0x5B or 0x5C or 0x5D or 0xA3 or 0xA5 or 0x21 or 0x22 or 0x23 or 0x24 or 0x25 or 0x26 or 0x27 or 0x28 or 0x2C or 0x2D or 0x2E or 0xAD or 0xAE or 0xAF or 0xB0 or 0xB1 or 0xB2 or 0xB3)
            flags |= KEYEVENTF_EXTENDEDKEY;
        ushort scan = (ushort)MapVirtualKeyW(vk, 0);
        return new INPUT
        {
            type = INPUT_KEYBOARD,
            U = new INPUTUNION { ki = new KEYBDINPUT { wVk = vk, wScan = scan, dwFlags = flags } }
        };
    }

    static T VTable<T>(nint comPtr, int slot) where T : Delegate
    {
        nint vtbl = Marshal.ReadIntPtr(comPtr);
        nint fn = Marshal.ReadIntPtr(vtbl, slot * IntPtr.Size);
        return Marshal.GetDelegateForFunctionPointer<T>(fn);
    }

    static void ReleaseCom(nint comPtr)
    {
        if (comPtr != 0) VTable<ReleaseFn>(comPtr, 2)(comPtr);
    }

    static TResult WithEndpointVolume<TResult>(Func<nint, TResult> fn, TResult fallback)
    {
        int hrInit = CoInitializeEx(0, 0x0); // COINIT_MULTITHREADED
        bool uninit = hrInit >= 0;
        nint enumerator = 0, device = 0, volume = 0;
        try
        {
            var clsid = CLSID_MMDeviceEnumerator;
            var iidEnum = IID_IMMDeviceEnumerator;
            if (CoCreateInstance(ref clsid, 0, 23, ref iidEnum, out enumerator) < 0 || enumerator == 0)
                return fallback;
            var getDefault = VTable<GetDefaultAudioEndpointFn>(enumerator, 4);
            if (getDefault(enumerator, 0, 0, out device) < 0 || device == 0)
                return fallback;
            var activate = VTable<ActivateFn>(device, 3);
            var iidVol = IID_IAudioEndpointVolume;
            if (activate(device, ref iidVol, 23, 0, out volume) < 0 || volume == 0)
                return fallback;
            return fn(volume);
        }
        catch { return fallback; }
        finally
        {
            ReleaseCom(volume);
            ReleaseCom(device);
            ReleaseCom(enumerator);
            if (uninit) CoUninitialize();
        }
    }

    internal static (int Volume, bool Muted) GetMasterVolume() => WithEndpointVolume(vol =>
    {
        var getScalar = VTable<GetMasterVolumeLevelScalarFn>(vol, 9);
        var getMute = VTable<GetMuteFn>(vol, 15);
        float scalar = 0.5f;
        int muted = 0;
        getScalar(vol, out scalar);
        getMute(vol, out muted);
        return (Math.Clamp((int)Math.Round(scalar * 100f), 0, 100), muted != 0);
    }, (50, false));

    internal static (int Volume, bool Muted) SetMasterVolume(int percent) => WithEndpointVolume(vol =>
    {
        int clamped = Math.Clamp(percent, 0, 100);
        var setScalar = VTable<SetMasterVolumeLevelScalarFn>(vol, 7);
        var setMute = VTable<SetMuteFn>(vol, 14);
        var ctx = Guid.Empty;
        setScalar(vol, clamped / 100f, ref ctx);
        if (clamped > 0) setMute(vol, 0, ref ctx);
        var getMute = VTable<GetMuteFn>(vol, 15);
        getMute(vol, out int muted);
        return (clamped, muted != 0);
    }, (percent, false));

    internal static (bool Ok, int Volume, bool Muted) TrySetMasterVolume(int percent) => WithEndpointVolume(vol =>
    {
        int clamped = Math.Clamp(percent, 0, 100);
        var setScalar = VTable<SetMasterVolumeLevelScalarFn>(vol, 7);
        var setMute = VTable<SetMuteFn>(vol, 14);
        var getMute = VTable<GetMuteFn>(vol, 15);
        var ctx = Guid.Empty;
        if (setScalar(vol, clamped / 100f, ref ctx) < 0) return (false, clamped, false);
        if (clamped > 0) setMute(vol, 0, ref ctx);
        int muted = 0;
        getMute(vol, out muted);
        return (true, clamped, muted != 0);
    }, (false, Math.Clamp(percent, 0, 100), false));

    internal static (bool Ok, int Volume, bool Muted) SetMute(bool mute) => WithEndpointVolume(vol =>
    {
        var setMute = VTable<SetMuteFn>(vol, 14);
        var getScalar = VTable<GetMasterVolumeLevelScalarFn>(vol, 9);
        var ctx = Guid.Empty;
        if (setMute(vol, mute ? 1 : 0, ref ctx) < 0) return (false, 50, mute);
        float scalar = 0.5f;
        getScalar(vol, out scalar);
        return (true, Math.Clamp((int)Math.Round(scalar * 100f), 0, 100), mute);
    }, (false, 50, mute));

    internal static (int Volume, bool Muted) ToggleMute() => WithEndpointVolume(vol =>
    {
        var getMute = VTable<GetMuteFn>(vol, 15);
        var setMute = VTable<SetMuteFn>(vol, 14);
        var getScalar = VTable<GetMasterVolumeLevelScalarFn>(vol, 9);
        getMute(vol, out int muted);
        int next = muted == 0 ? 1 : 0;
        var ctx = Guid.Empty;
        setMute(vol, next, ref ctx);
        getScalar(vol, out float scalar);
        return (Math.Clamp((int)Math.Round(scalar * 100f), 0, 100), next != 0);
    }, (50, false));

    /// <summary>
    /// Detects whether media is currently playing on Windows.
    /// Uses Windows SMTC (GlobalSystemMediaTransportControls) as primary source of truth,
    /// falling back to default speaker WASAPI peak level when no SMTC session is registered.
    /// </summary>
    internal static bool GetMediaPlaybackState()
    {
        var (playing, hasSession) = TryGetSmtcPlaybackState();
        if (hasSession) return playing;
        return IsDefaultRenderAudioActive();
    }

    static (bool Playing, bool HasSession) TryGetSmtcPlaybackState()
    {
        const string className = "Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager";
        int hrInit = RoInitialize(1); // RO_INIT_MULTITHREADED
        bool uninit = hrInit >= 0; // S_OK or S_FALSE
        nint hstr = 0, factory = 0, asyncOp = 0, asyncInfo = 0, manager = 0, currentSession = 0, sessions = 0;
        try
        {
            if (WindowsCreateString(className, (uint)className.Length, out hstr) < 0 || hstr == 0)
                return (false, false);
            var iidStatics = IID_SmtcManagerStatics;
            if (RoGetActivationFactory(hstr, ref iidStatics, out factory) < 0 || factory == 0)
                return (false, false);
            if (VTable<OutPtrFn>(factory, 6)(factory, out asyncOp) < 0 || asyncOp == 0)
                return (false, false);

            var iidAsync = IID_IAsyncInfo;
            if (VTable<QueryInterfaceFn>(asyncOp, 0)(asyncOp, ref iidAsync, out asyncInfo) < 0 || asyncInfo == 0)
                return (false, false);

            var getStatus = VTable<OutIntFn>(asyncInfo, 7);
            int status = 0;
            for (int i = 0; i < 60; i++)
            {
                if (getStatus(asyncInfo, out status) < 0) return (false, false);
                if (status != 0) break; // 0 = Started, 1 = Completed
                Thread.Sleep(4);
            }
            if (status != 1) return (false, false);

            if (VTable<OutPtrFn>(asyncOp, 8)(asyncOp, out manager) < 0 || manager == 0)
                return (false, false);

            bool hasSession = false;
            if (VTable<OutPtrFn>(manager, 6)(manager, out currentSession) >= 0 && currentSession != 0)
            {
                hasSession = true;
                if (IsSmtcSessionPlaying(currentSession)) return (true, true);
            }

            if (VTable<OutPtrFn>(manager, 7)(manager, out sessions) >= 0 && sessions != 0)
            {
                if (VTable<OutUIntFn>(sessions, 7)(sessions, out uint count) >= 0 && count > 0)
                {
                    hasSession = true;
                    var getAt = VTable<VectorGetAtFn>(sessions, 6);
                    uint limit = Math.Min(count, 16u);
                    for (uint i = 0; i < limit; i++)
                    {
                        nint item = 0;
                        try
                        {
                            if (getAt(sessions, i, out item) >= 0 && item != 0 && IsSmtcSessionPlaying(item))
                                return (true, true);
                        }
                        finally { ReleaseCom(item); }
                    }
                }
            }
            return (false, hasSession);
        }
        catch { return (false, false); }
        finally
        {
            ReleaseCom(sessions);
            ReleaseCom(currentSession);
            ReleaseCom(manager);
            ReleaseCom(asyncInfo);
            ReleaseCom(asyncOp);
            ReleaseCom(factory);
            if (hstr != 0) WindowsDeleteString(hstr);
            if (uninit) RoUninitialize();
        }
    }

    static bool IsSmtcSessionPlaying(nint session)
    {
        nint info = 0;
        try
        {
            // IGlobalSystemMediaTransportControlsSession::GetPlaybackInfo = slot 9
            if (VTable<OutPtrFn>(session, 9)(session, out info) < 0 || info == 0) return false;
            // IGlobalSystemMediaTransportControlsSessionPlaybackInfo::get_PlaybackStatus = slot 7
            // 4 == GlobalSystemMediaTransportControlsSessionPlaybackStatus_Playing
            if (VTable<OutIntFn>(info, 7)(info, out int pbStatus) < 0) return false;
            return pbStatus == 4;
        }
        finally { ReleaseCom(info); }
    }

    static bool IsDefaultRenderAudioActive()
    {
        int hrInit = CoInitializeEx(0, 0x0);
        bool uninit = hrInit >= 0;
        nint enumerator = 0, device = 0, meter = 0;
        try
        {
            var clsid = CLSID_MMDeviceEnumerator;
            var iidEnum = IID_IMMDeviceEnumerator;
            if (CoCreateInstance(ref clsid, 0, 23, ref iidEnum, out enumerator) < 0 || enumerator == 0)
                return false;
            if (VTable<GetDefaultAudioEndpointFn>(enumerator, 4)(enumerator, 0, 0, out device) < 0 || device == 0)
                return false;
            var iidMeter = IID_IAudioMeterInformation;
            if (VTable<ActivateFn>(device, 3)(device, ref iidMeter, 23, 0, out meter) < 0 || meter == 0)
                return false;
            if (VTable<GetPeakValueFn>(meter, 3)(meter, out float peak) < 0)
                return false;
            return peak > 0.002f;
        }
        catch { return false; }
        finally
        {
            ReleaseCom(meter);
            ReleaseCom(device);
            ReleaseCom(enumerator);
            if (uninit) CoUninitialize();
        }
    }

    internal static byte[]? CapturePrimaryScreenPng()
    {
        int width = GetSystemMetrics(SM_CXSCREEN);
        int height = GetSystemMetrics(SM_CYSCREEN);
        if (width <= 0 || height <= 0) return null;
        nint screenDc = GetDC(0);
        if (screenDc == 0) return null;
        nint memDc = 0, bmp = 0, old = 0;
        try
        {
            memDc = CreateCompatibleDC(screenDc);
            bmp = CreateCompatibleBitmap(screenDc, width, height);
            old = SelectObject(memDc, bmp);
            if (!BitBlt(memDc, 0, 0, width, height, screenDc, 0, 0, SRCCOPY)) return null;
            var bi = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = width,
                    biHeight = -height, // top-down
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0 // BI_RGB
                }
            };
            var bgra = new byte[width * height * 4];
            if (GetDIBits(memDc, bmp, 0, (uint)height, bgra, ref bi, 0) == 0) return null;
            return EncodeBgraToPng(bgra, width, height);
        }
        finally
        {
            if (old != 0 && memDc != 0) SelectObject(memDc, old);
            if (bmp != 0) DeleteObject(bmp);
            if (memDc != 0) DeleteDC(memDc);
            ReleaseDC(0, screenDc);
        }
    }

    internal static byte[]? TryConvertDibToPng(byte[] dib)
    {
        if (dib.Length < 40) return null;
        int headerSize = BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(0, 4));
        int width = BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(4, 4));
        int rawHeight = BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(8, 4));
        int bpp = BinaryPrimitives.ReadUInt16LittleEndian(dib.AsSpan(14, 2));
        int compression = BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(16, 4));
        int height = Math.Abs(rawHeight);
        if (headerSize < 40 || width <= 0 || height <= 0 || width > 8192 || height > 8192) return null;
        if (bpp is not (24 or 32) || compression is not (0 or 3)) return null;
        int pixelOffset = headerSize + (compression == 3 && headerSize == 40 ? 12 : 0);
        int stride = ((width * bpp + 31) / 32) * 4;
        if (pixelOffset + stride * height > dib.Length) return null;
        var bgra = new byte[width * height * 4];
        bool bottomUp = rawHeight > 0;
        for (int y = 0; y < height; y++)
        {
            int srcRow = bottomUp ? (height - 1 - y) : y;
            int srcOff = pixelOffset + srcRow * stride;
            int dstOff = y * width * 4;
            if (bpp == 32)
            {
                Buffer.BlockCopy(dib, srcOff, bgra, dstOff, width * 4);
            }
            else
            {
                for (int x = 0; x < width; x++)
                {
                    bgra[dstOff + x * 4 + 0] = dib[srcOff + x * 3 + 0];
                    bgra[dstOff + x * 4 + 1] = dib[srcOff + x * 3 + 1];
                    bgra[dstOff + x * 4 + 2] = dib[srcOff + x * 3 + 2];
                    bgra[dstOff + x * 4 + 3] = 255;
                }
            }
        }
        return EncodeBgraToPng(bgra, width, height);
    }

    internal static byte[] EncodeBgraToPng(byte[] bgra, int width, int height)
    {
        using var output = new MemoryStream();
        output.Write([137, 80, 78, 71, 13, 10, 26, 10]);

        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0, 4), width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4, 4), height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 2; // RGB
        WriteChunk(output, "IHDR"u8, ihdr);

        using var zmem = new MemoryStream();
        using (var zlib = new ZLibStream(zmem, CompressionLevel.Fastest, leaveOpen: true))
        {
            var row = new byte[1 + width * 3];
            row[0] = 0;
            for (int y = 0; y < height; y++)
            {
                int src = y * width * 4;
                int dst = 1;
                for (int x = 0; x < width; x++)
                {
                    row[dst++] = bgra[src + 2]; // R
                    row[dst++] = bgra[src + 1]; // G
                    row[dst++] = bgra[src + 0]; // B
                    src += 4;
                }
                zlib.Write(row);
            }
        }
        WriteChunk(output, "IDAT"u8, zmem.ToArray());
        WriteChunk(output, "IEND"u8, []);
        return output.ToArray();
    }

    static void WriteChunk(Stream output, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
        output.Write(len);
        output.Write(type);
        output.Write(data);
        uint crc = Crc32(type, data);
        BinaryPrimitives.WriteUInt32BigEndian(len, crc);
        output.Write(len);
    }

    static readonly uint[] CrcTable = BuildCrcTable();
    static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }

    static uint Crc32(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        uint c = 0xFFFFFFFFu;
        foreach (byte x in a) c = CrcTable[(c ^ x) & 0xFF] ^ (c >> 8);
        foreach (byte x in b) c = CrcTable[(c ^ x) & 0xFF] ^ (c >> 8);
        return c ^ 0xFFFFFFFFu;
    }
}
