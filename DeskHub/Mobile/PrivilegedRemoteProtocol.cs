using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace DeskHub.Mobile;

internal enum CapturePipeOp : byte
{
    Ping = 1,
    SupportsHevc = 2,
    EnumMonitors = 3,
    Configure = 4,
    Capture = 5,
    RequestKeyFrame = 6,
    SetBitrate = 7,
    SetShowCursor = 8,
    Shutdown = 9,

    ReplyOk = 100,
    ReplyError = 255,
}

internal enum InputPipeOp : byte
{
    Ping = 1,
    MoveMouseRelative = 2,
    MoveMouseNormalized = 3,
    SendMouseButton = 4,
    SendMouseWheel = 5,
    SendKeyEvent = 6,
    SendHotkey = 7,
    SendUnicodeText = 8,
    SendCtrlAltDel = 9,

    ReplyOk = 100,
    ReplyError = 255,
}

internal readonly record struct UipiBlockInfo(bool Blocked, string Reason, string ProcessName);

internal static class PrivilegedRemoteProtocol
{
    internal const string ServiceName = "DeskHubRemoteService";
    internal const string ServiceDisplayName = "DeskHub 系统级远程操控服务";
    internal const string ServiceDescription = "为 DeskHub 远程桌面提供系统级桌面采集与输入支持（支持管理员窗口、UAC 弹窗与锁屏界面）。";
    internal const string InstallDir = @"C:\Program Files\DeskHubService";
    internal const string ServiceExeName = "DeskHubRemoteSvc.exe";
    internal const string VersionFileName = "service.version";
    internal const string OwnerSidFileName = "owner.sid";

    internal const string CapturePipeName = @"\\.\pipe\DeskHub.RemoteCapture.v1";
    internal const string InputPipeName = @"\\.\pipe\DeskHub.RemoteInput.v1";
    internal const string SasEventName = @"Global\DeskHub.SendSAS";

    internal const int MaxCaptureFrameBytes = 16 * 1024 * 1024;
    internal const int MaxInputPayloadBytes = 64 * 1024;

    static readonly Regex SidRegex = new(@"^S-1-[0-9\-]+$", RegexOptions.Compiled);

    const uint SDDL_REVISION_1 = 1;
    const uint PIPE_ACCESS_DUPLEX = 0x00000003;
    const uint PIPE_TYPE_BYTE = 0x00000000;
    const uint PIPE_READMODE_BYTE = 0x00000000;
    const uint PIPE_WAIT = 0x00000000;
    const uint PIPE_REJECT_REMOTE_CLIENTS = 0x00000008;
    const uint GENERIC_READ = 0x80000000;
    const uint GENERIC_WRITE = 0x40000000;
    const uint OPEN_EXISTING = 3;
    const uint FILE_ATTRIBUTE_NORMAL = 0x80;
    const uint TOKEN_QUERY = 0x0008;
    const int TokenUser = 1;
    const int TokenElevation = 20;
    const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    const int ERROR_ACCESS_DENIED = 5;
    const int ERROR_PIPE_BUSY = 231;

    [StructLayout(LayoutKind.Sequential)]
    internal struct SECURITY_ATTRIBUTES
    {
        public int nLength;
        public nint lpSecurityDescriptor;
        [MarshalAs(UnmanagedType.Bool)]
        public bool bInheritHandle;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(
        string stringSecurityDescriptor,
        uint stringSDRevision,
        out nint securityDescriptor,
        out uint securityDescriptorSize);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool ConvertSidToStringSidW(nint pSid, out nint stringSid);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern nint LocalFree(nint hMem);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern nint CreateNamedPipeW(
        string lpName,
        uint dwOpenMode,
        uint dwPipeMode,
        uint nMaxInstances,
        uint nOutBufferSize,
        uint nInBufferSize,
        uint nDefaultTimeOut,
        ref SECURITY_ATTRIBUTES lpSecurityAttributes);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool ConnectNamedPipe(SafeFileHandle hNamedPipe, nint lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool DisconnectNamedPipe(SafeFileHandle hNamedPipe);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern nint CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        nint lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        nint hTemplateFile);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool WaitNamedPipeW(string lpNamedPipeName, uint nTimeOut);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern nint CreateEventW(
        ref SECURITY_ATTRIBUTES lpEventAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool bManualReset,
        [MarshalAs(UnmanagedType.Bool)] bool bInitialState,
        string lpName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern nint OpenEventW(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, string lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool SetEvent(nint hEvent);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool CloseHandle(nint hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern nint GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern nint OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool QueryFullProcessImageNameW(nint hProcess, uint dwFlags, char[] lpExeName, ref uint lpdwSize);

    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool OpenProcessToken(nint processHandle, uint desiredAccess, out nint tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool GetTokenInformation(nint tokenHandle, int tokenInformationClass, nint tokenInformation, uint tokenInformationLength, out uint returnLength);

    [DllImport("user32.dll")]
    static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    internal static bool IsValidSid(string? sid) =>
        !string.IsNullOrWhiteSpace(sid) && sid.Length <= 128 && SidRegex.IsMatch(sid.Trim());

    /// <summary>
    /// Builds a strict DACL SDDL string granting Full Access to SYSTEM &amp; Administrators,
    /// and Read+Write ONLY to the authorized local owner SID (denying all other local/remote accounts).
    /// </summary>
    internal static string BuildPipeSddl(string? ownerSid)
    {
        if (IsValidSid(ownerSid))
            return $"D:(A;;GA;;;SY)(A;;GA;;;BA)(A;;GRGW;;;{ownerSid!.Trim()})";
        return "D:(A;;GA;;;SY)(A;;GA;;;BA)";
    }

    internal static string BuildEventSddl(string? ownerSid)
    {
        if (IsValidSid(ownerSid))
            return $"D:(A;;GA;;;SY)(A;;GA;;;BA)(A;;0x001F0003;;;{ownerSid!.Trim()})";
        return "D:(A;;GA;;;SY)(A;;GA;;;BA)";
    }

    internal static string? GetTokenUserSid(nint token)
    {
        if (token == 0) return null;
        GetTokenInformation(token, TokenUser, 0, 0, out uint len);
        if (len == 0) return null;
        nint buf = Marshal.AllocHGlobal((int)len);
        try
        {
            if (!GetTokenInformation(token, TokenUser, buf, len, out _)) return null;
            nint sidPtr = Marshal.ReadIntPtr(buf);
            if (!ConvertSidToStringSidW(sidPtr, out nint strPtr) || strPtr == 0) return null;
            try { return Marshal.PtrToStringUni(strPtr); }
            finally { LocalFree(strPtr); }
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    internal static string? GetCurrentUserSid()
    {
        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, out nint token))
            return null;
        try { return GetTokenUserSid(token); }
        finally { CloseHandle(token); }
    }

    internal static bool IsCurrentProcessSystem() =>
        string.Equals(GetCurrentUserSid(), "S-1-5-18", StringComparison.OrdinalIgnoreCase);

    internal static bool IsCurrentProcessElevated()
    {
        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, out nint token))
            return false;
        try
        {
            nint buf = Marshal.AllocHGlobal(4);
            try
            {
                if (!GetTokenInformation(token, TokenElevation, buf, 4, out _)) return false;
                return Marshal.ReadInt32(buf) != 0;
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        finally { CloseHandle(token); }
    }

    internal static SafeFileHandle CreateSecureNamedPipeServer(string pipeName, string sddl, uint outBufBytes, uint inBufBytes, uint maxInstances = 4)
    {
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, SDDL_REVISION_1, out nint sd, out _))
            throw new InvalidOperationException($"SDDL parse failed ({Marshal.GetLastWin32Error()})");
        try
        {
            var sa = new SECURITY_ATTRIBUTES
            {
                nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(),
                lpSecurityDescriptor = sd,
                bInheritHandle = false,
            };
            nint h = CreateNamedPipeW(
                pipeName,
                PIPE_ACCESS_DUPLEX,
                PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT | PIPE_REJECT_REMOTE_CLIENTS,
                maxInstances,
                outBufBytes,
                inBufBytes,
                0,
                ref sa);
            var handle = new SafeFileHandle(h, ownsHandle: true);
            if (handle.IsInvalid)
            {
                int err = Marshal.GetLastWin32Error();
                handle.Dispose();
                throw new IOException($"CreateNamedPipeW failed ({err}) for {pipeName}");
            }
            return handle;
        }
        finally
        {
            LocalFree(sd);
        }
    }

    internal static nint CreateSecureEvent(string eventName, string sddl)
    {
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, SDDL_REVISION_1, out nint sd, out _))
            return 0;
        try
        {
            var sa = new SECURITY_ATTRIBUTES
            {
                nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(),
                lpSecurityDescriptor = sd,
                bInheritHandle = false,
            };
            return CreateEventW(ref sa, bManualReset: false, bInitialState: false, eventName);
        }
        finally
        {
            LocalFree(sd);
        }
    }

    internal static SafeFileHandle? TryConnectNamedPipeClient(string pipeName, int timeoutMs = 200)
    {
        long deadline = Environment.TickCount64 + Math.Max(20, timeoutMs);
        while (true)
        {
            nint h = CreateFileW(
                pipeName,
                GENERIC_READ | GENERIC_WRITE,
                0,
                0,
                OPEN_EXISTING,
                FILE_ATTRIBUTE_NORMAL,
                0);
            if (h != -1 && h != 0)
            {
                return new SafeFileHandle(h, ownsHandle: true);
            }
            int err = Marshal.GetLastWin32Error();
            if (err != ERROR_PIPE_BUSY) return null;
            int remaining = (int)(deadline - Environment.TickCount64);
            if (remaining <= 0) return null;
            WaitNamedPipeW(pipeName, (uint)Math.Min(remaining, 100));
        }
    }

    internal static void WriteFrame(Stream stream, byte op, ReadOnlySpan<byte> payload)
    {
        Span<byte> header = stackalloc byte[5];
        header[0] = op;
        BinaryPrimitives.WriteInt32LittleEndian(header[1..], payload.Length);
        stream.Write(header);
        if (!payload.IsEmpty)
            stream.Write(payload);
        stream.Flush();
    }

    internal static bool TryReadExact(Stream stream, Span<byte> dest)
    {
        int read = 0;
        while (read < dest.Length)
        {
            int n = stream.Read(dest[read..]);
            if (n <= 0) return false;
            read += n;
        }
        return true;
    }

    internal static bool TryReadFrame(Stream stream, ref byte[] buffer, int maxPayloadBytes, out byte op, out int length)
    {
        op = 0;
        length = 0;
        Span<byte> header = stackalloc byte[5];
        if (!TryReadExact(stream, header)) return false;
        op = header[0];
        int len = BinaryPrimitives.ReadInt32LittleEndian(header[1..]);
        if (len < 0 || len > maxPayloadBytes) return false;
        if (len > buffer.Length)
            buffer = new byte[Math.Min(maxPayloadBytes, Math.Max(len, buffer.Length * 2))];
        if (len > 0 && !TryReadExact(stream, buffer.AsSpan(0, len))) return false;
        length = len;
        return true;
    }

    internal static void WriteString(BinaryWriter w, string? value)
    {
        var bytes = string.IsNullOrEmpty(value) ? [] : Encoding.UTF8.GetBytes(value);
        w.Write(bytes.Length);
        if (bytes.Length > 0) w.Write(bytes);
    }

    internal static string ReadString(BinaryReader r, int maxBytes = 8192)
    {
        int len = r.ReadInt32();
        if (len <= 0 || len > maxBytes) return "";
        return Encoding.UTF8.GetString(r.ReadBytes(len));
    }

    /// <summary>
    /// Detects whether Windows UIPI (User Interface Privilege Isolation) or a Secure Desktop
    /// (UAC / Lock Screen) is currently blocking standard-user SendInput calls.
    /// </summary>
    internal static UipiBlockInfo DetectForegroundUipiBlock()
    {
        if (IsCurrentProcessElevated())
            return new UipiBlockInfo(false, "", "");

        try
        {
            if (DesktopStreamNative.DesktopGetInputDesktopState(out int isSec) == 0 || isSec != 0)
            {
                return new UipiBlockInfo(true, "secure_desktop", "Windows 安全桌面 / 锁屏");
            }
        }
        catch { }

        nint hwnd = GetForegroundWindow();
        if (hwnd == 0) return new UipiBlockInfo(false, "", "");
        GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0 || pid == (uint)Environment.ProcessId) return new UipiBlockInfo(false, "", "");

        nint hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProc == 0)
        {
            int err = Marshal.GetLastWin32Error();
            if (err == ERROR_ACCESS_DENIED)
                return new UipiBlockInfo(true, "elevated_window", "管理员程序");
            return new UipiBlockInfo(false, "", "");
        }

        try
        {
            string procName = QueryProcessName(hProc);
            if (!OpenProcessToken(hProc, TOKEN_QUERY, out nint tok))
            {
                int err = Marshal.GetLastWin32Error();
                if (err == ERROR_ACCESS_DENIED)
                    return new UipiBlockInfo(true, "elevated_window", string.IsNullOrEmpty(procName) ? "管理员程序" : procName);
                return new UipiBlockInfo(false, "", "");
            }

            try
            {
                nint buf = Marshal.AllocHGlobal(4);
                try
                {
                    if (GetTokenInformation(tok, TokenElevation, buf, 4, out _) && Marshal.ReadInt32(buf) != 0)
                    {
                        return new UipiBlockInfo(true, "elevated_window", string.IsNullOrEmpty(procName) ? "管理员窗口" : procName);
                    }
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            finally { CloseHandle(tok); }
        }
        finally { CloseHandle(hProc); }

        return new UipiBlockInfo(false, "", "");
    }

    static string QueryProcessName(nint hProc)
    {
        var chars = new char[512];
        uint size = (uint)chars.Length;
        if (!QueryFullProcessImageNameW(hProc, 0, chars, ref size) || size == 0) return "";
        string full = new(chars, 0, (int)size);
        return Path.GetFileNameWithoutExtension(full);
    }
}
