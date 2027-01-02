using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace DeskHub.Mobile;

internal readonly record struct PrivilegedServiceStatus(
    bool Installed,
    bool Running,
    bool WorkerReachable,
    bool NeedsSync,
    string InstalledVersion)
{
    internal bool Ready => Installed && Running && WorkerReachable;
}

internal interface IDesktopCaptureBackend : IDisposable
{
    bool IsPrivileged { get; }
    bool SupportsHevc();
    DesktopMonitorInfo[] EnumMonitors();
    int Configure(int monitorIndex, int maxWidth, int maxHeight, int fps, int bitrateKbps, int codecPref, bool showCursor, out DesktopStreamNative.DesktopStreamInfoNative outInfo);
    int Capture(int timeoutMs, ref byte[] outBuf, out DesktopStreamNative.DesktopFrameMetaNative outMeta);
    void RequestKeyFrame();
    void SetBitrate(int bitrateKbps);
    void SetShowCursor(bool showCursor);
}

internal sealed class LocalDesktopCaptureBackend : IDesktopCaptureBackend
{
    nint handle;

    public bool IsPrivileged => false;

    public bool SupportsHevc()
    {
        try { return DesktopStreamNative.DesktopSupportsHevc() != 0; }
        catch { return false; }
    }

    public DesktopMonitorInfo[] EnumMonitors()
    {
        try
        {
            var raw = new DesktopStreamNative.DesktopMonitorNative[8];
            int count = DesktopStreamNative.DesktopEnumMonitors(raw, raw.Length);
            if (count <= 0) return [];
            var result = new DesktopMonitorInfo[count];
            for (int i = 0; i < count; i++)
            {
                var r = raw[i];
                result[i] = new DesktopMonitorInfo(
                    r.Index, r.Left, r.Top, r.Width, r.Height,
                    r.RefreshHz > 0 ? r.RefreshHz : 60,
                    r.IsPrimary != 0,
                    r.DeviceName ?? "",
                    string.IsNullOrWhiteSpace(r.FriendlyName) ? $"显示器 {i + 1}" : r.FriendlyName.Trim());
            }
            return result;
        }
        catch { return []; }
    }

    public int Configure(int monitorIndex, int maxWidth, int maxHeight, int fps, int bitrateKbps, int codecPref, bool showCursor, out DesktopStreamNative.DesktopStreamInfoNative outInfo)
    {
        if (handle == 0) handle = DesktopStreamNative.DesktopSessionCreate();
        if (handle == 0)
        {
            outInfo = default;
            return -1;
        }
        return DesktopStreamNative.DesktopSessionConfigure(handle, monitorIndex, maxWidth, maxHeight, fps, bitrateKbps, codecPref, showCursor ? 1 : 0, out outInfo);
    }

    public int Capture(int timeoutMs, ref byte[] outBuf, out DesktopStreamNative.DesktopFrameMetaNative outMeta)
    {
        if (handle == 0)
        {
            outMeta = default;
            return -1;
        }
        return DesktopStreamNative.DesktopSessionCapture(handle, timeoutMs, outBuf, outBuf.Length, out outMeta);
    }

    public void RequestKeyFrame()
    {
        if (handle != 0) DesktopStreamNative.DesktopSessionRequestKeyFrame(handle);
    }

    public void SetBitrate(int bitrateKbps)
    {
        if (handle != 0) DesktopStreamNative.DesktopSessionSetBitrate(handle, bitrateKbps);
    }

    public void SetShowCursor(bool showCursor)
    {
        if (handle != 0) DesktopStreamNative.DesktopSessionSetShowCursor(handle, showCursor ? 1 : 0);
    }

    public void Dispose()
    {
        nint h = Interlocked.Exchange(ref handle, 0);
        if (h != 0) DesktopStreamNative.DesktopSessionDestroy(h);
    }
}

internal sealed class PrivilegedDesktopCaptureBackend : IDesktopCaptureBackend
{
    readonly FileStream stream;
    byte[] respBuf = new byte[4 * 1024 * 1024 + 32];
    int disposed;

    internal PrivilegedDesktopCaptureBackend(FileStream stream)
    {
        this.stream = stream;
    }

    public bool IsPrivileged => true;

    public bool SupportsHevc()
    {
        try
        {
            PrivilegedRemoteProtocol.WriteFrame(stream, (byte)CapturePipeOp.SupportsHevc, []);
            if (PrivilegedRemoteProtocol.TryReadFrame(stream, ref respBuf, 64, out byte op, out int len) &&
                op == (byte)CapturePipeOp.ReplyOk && len >= 1)
                return respBuf[0] != 0;
        }
        catch { }
        return false;
    }

    public DesktopMonitorInfo[] EnumMonitors()
    {
        try
        {
            PrivilegedRemoteProtocol.WriteFrame(stream, (byte)CapturePipeOp.EnumMonitors, []);
            if (!PrivilegedRemoteProtocol.TryReadFrame(stream, ref respBuf, 64 * 1024, out byte op, out int len) ||
                op != (byte)CapturePipeOp.ReplyOk || len < 4)
                return [];
            using var ms = new MemoryStream(respBuf, 0, len, writable: false);
            using var r = new BinaryReader(ms, Encoding.UTF8);
            int count = Math.Clamp(r.ReadInt32(), 0, 16);
            var list = new DesktopMonitorInfo[count];
            for (int i = 0; i < count; i++)
            {
                int idx = r.ReadInt32();
                int left = r.ReadInt32();
                int top = r.ReadInt32();
                int w = r.ReadInt32();
                int h = r.ReadInt32();
                int hz = r.ReadInt32();
                int prim = r.ReadInt32();
                string dev = PrivilegedRemoteProtocol.ReadString(r, 256);
                string friendly = PrivilegedRemoteProtocol.ReadString(r, 256);
                list[i] = new DesktopMonitorInfo(idx, left, top, w, h, hz > 0 ? hz : 60, prim != 0, dev,
                    string.IsNullOrWhiteSpace(friendly) ? $"显示器 {i + 1}" : friendly.Trim());
            }
            return list;
        }
        catch { return []; }
    }

    public int Configure(int monitorIndex, int maxWidth, int maxHeight, int fps, int bitrateKbps, int codecPref, bool showCursor, out DesktopStreamNative.DesktopStreamInfoNative outInfo)
    {
        outInfo = default;
        try
        {
            Span<byte> req = stackalloc byte[25];
            BinaryPrimitives.WriteInt32LittleEndian(req[0..4], monitorIndex);
            BinaryPrimitives.WriteInt32LittleEndian(req[4..8], maxWidth);
            BinaryPrimitives.WriteInt32LittleEndian(req[8..12], maxHeight);
            BinaryPrimitives.WriteInt32LittleEndian(req[12..16], fps);
            BinaryPrimitives.WriteInt32LittleEndian(req[16..20], bitrateKbps);
            BinaryPrimitives.WriteInt32LittleEndian(req[20..24], codecPref);
            req[24] = showCursor ? (byte)1 : (byte)0;
            PrivilegedRemoteProtocol.WriteFrame(stream, (byte)CapturePipeOp.Configure, req);
            if (!PrivilegedRemoteProtocol.TryReadFrame(stream, ref respBuf, 64 * 1024, out byte op, out int len) ||
                op != (byte)CapturePipeOp.ReplyOk || len < 4)
                return -10; // pipe broken

            using var ms = new MemoryStream(respBuf, 0, len, writable: false);
            using var r = new BinaryReader(ms, Encoding.UTF8);
            int rc = r.ReadInt32();
            if (rc <= 0 || len < 44) return rc;
            outInfo = new DesktopStreamNative.DesktopStreamInfoNative
            {
                Codec = r.ReadInt32(),
                MonitorIndex = r.ReadInt32(),
                MonitorLeft = r.ReadInt32(),
                MonitorTop = r.ReadInt32(),
                MonitorWidth = r.ReadInt32(),
                MonitorHeight = r.ReadInt32(),
                OutWidth = r.ReadInt32(),
                OutHeight = r.ReadInt32(),
                Fps = r.ReadInt32(),
                BitrateKbps = r.ReadInt32(),
                EncoderName = PrivilegedRemoteProtocol.ReadString(r, 256),
            };
            return rc;
        }
        catch { return -10; }
    }

    public int Capture(int timeoutMs, ref byte[] outBuf, out DesktopStreamNative.DesktopFrameMetaNative outMeta)
    {
        outMeta = default;
        try
        {
            Span<byte> req = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(req, timeoutMs);
            PrivilegedRemoteProtocol.WriteFrame(stream, (byte)CapturePipeOp.Capture, req);
            if (!PrivilegedRemoteProtocol.TryReadFrame(stream, ref respBuf, PrivilegedRemoteProtocol.MaxCaptureFrameBytes, out byte op, out int len) ||
                op != (byte)CapturePipeOp.ReplyOk || len < 28)
                return -10;

            int got = BinaryPrimitives.ReadInt32LittleEndian(respBuf.AsSpan(0, 4));
            outMeta = new DesktopStreamNative.DesktopFrameMetaNative
            {
                Codec = BinaryPrimitives.ReadInt32LittleEndian(respBuf.AsSpan(4, 4)),
                Flags = BinaryPrimitives.ReadUInt32LittleEndian(respBuf.AsSpan(8, 4)),
                Width = BinaryPrimitives.ReadInt32LittleEndian(respBuf.AsSpan(12, 4)),
                Height = BinaryPrimitives.ReadInt32LittleEndian(respBuf.AsSpan(16, 4)),
                Size = BinaryPrimitives.ReadInt32LittleEndian(respBuf.AsSpan(20, 4)),
                Changed = BinaryPrimitives.ReadInt32LittleEndian(respBuf.AsSpan(24, 4)),
            };
            if (got > 0 && outMeta.Size > 0)
            {
                if (28 + outMeta.Size > len) return -1;
                if (outBuf.Length < outMeta.Size)
                    outBuf = new byte[Math.Min(12 * 1024 * 1024, Math.Max(outMeta.Size, outBuf.Length * 2))];
                if (outBuf.Length < outMeta.Size) return -2;
                Buffer.BlockCopy(respBuf, 28, outBuf, 0, outMeta.Size);
            }
            return got;
        }
        catch { return -10; }
    }

    public void RequestKeyFrame()
    {
        try
        {
            PrivilegedRemoteProtocol.WriteFrame(stream, (byte)CapturePipeOp.RequestKeyFrame, []);
            PrivilegedRemoteProtocol.TryReadFrame(stream, ref respBuf, 64, out _, out _);
        }
        catch { }
    }

    public void SetBitrate(int bitrateKbps)
    {
        try
        {
            Span<byte> req = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(req, bitrateKbps);
            PrivilegedRemoteProtocol.WriteFrame(stream, (byte)CapturePipeOp.SetBitrate, req);
            PrivilegedRemoteProtocol.TryReadFrame(stream, ref respBuf, 64, out _, out _);
        }
        catch { }
    }

    public void SetShowCursor(bool showCursor)
    {
        try
        {
            PrivilegedRemoteProtocol.WriteFrame(stream, (byte)CapturePipeOp.SetShowCursor, [showCursor ? (byte)1 : (byte)0]);
            PrivilegedRemoteProtocol.TryReadFrame(stream, ref respBuf, 64, out _, out _);
        }
        catch { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        try { PrivilegedRemoteProtocol.WriteFrame(stream, (byte)CapturePipeOp.Shutdown, []); } catch { }
        try { stream.Dispose(); } catch { }
    }
}

internal static class PrivilegedRemoteClient
{
    const uint SC_MANAGER_CONNECT = 0x0001;
    const uint SERVICE_QUERY_STATUS = 0x0004;
    const uint SERVICE_RUNNING = 0x00000004;

    [StructLayout(LayoutKind.Sequential)]
    struct SERVICE_STATUS
    {
        public uint dwServiceType, dwCurrentState, dwControlsAccepted, dwWin32ExitCode, dwServiceSpecificExitCode, dwCheckPoint, dwWaitHint;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern nint OpenSCManagerW(string? lpMachineName, string? lpDatabaseName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern nint OpenServiceW(nint hSCManager, string lpServiceName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool QueryServiceStatus(nint hService, out SERVICE_STATUS lpServiceStatus);

    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool CloseServiceHandle(nint hSCObject);

    static readonly object InputLock = new();
    static FileStream? inputStream;
    static byte[] inputReplyBuf = new byte[128];
    static long nextReconnectAllowedMs;

    static long cachedStatusMs;
    static PrivilegedServiceStatus cachedStatus;

    internal static void InvalidateCache()
    {
        Volatile.Write(ref cachedStatusMs, 0);
        lock (InputLock)
        {
            nextReconnectAllowedMs = 0;
            try { inputStream?.Dispose(); } catch { }
            inputStream = null;
        }
    }

    internal static PrivilegedServiceStatus GetStatus(string? currentAppVersion = null, bool forceRefresh = false)
    {
        long now = Environment.TickCount64;
        if (!forceRefresh && now - Volatile.Read(ref cachedStatusMs) < 1500)
            return cachedStatus;

        bool installed = false;
        bool running = false;
        nint scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
        if (scm != 0)
        {
            try
            {
                nint svc = OpenServiceW(scm, PrivilegedRemoteProtocol.ServiceName, SERVICE_QUERY_STATUS);
                if (svc != 0)
                {
                    installed = true;
                    try
                    {
                        if (QueryServiceStatus(svc, out var st) && st.dwCurrentState == SERVICE_RUNNING)
                            running = true;
                    }
                    finally { CloseServiceHandle(svc); }
                }
            }
            finally { CloseServiceHandle(scm); }
        }

        string installedVer = ReadInstalledServiceVersion();

        bool workerOk = running && PingInputWorker();
        bool needsSync = installed && !string.IsNullOrWhiteSpace(currentAppVersion) &&
                         !string.IsNullOrWhiteSpace(installedVer) &&
                         !string.Equals(installedVer, currentAppVersion.Trim(), StringComparison.OrdinalIgnoreCase);

        var stObj = new PrivilegedServiceStatus(installed, running, workerOk, needsSync, installedVer);
        cachedStatus = stObj;
        Volatile.Write(ref cachedStatusMs, now);
        return stObj;
    }

    internal static string ReadInstalledServiceVersion()
    {
        try
        {
            string svcExe = Path.Combine(PrivilegedRemoteProtocol.InstallDir, PrivilegedRemoteProtocol.ServiceExeName);
            if (File.Exists(svcExe))
            {
                var info = FileVersionInfo.GetVersionInfo(svcExe);
                string raw = (info.ProductVersion ?? "").Trim();
                int plus = raw.IndexOf('+');
                if (plus > 0) raw = raw[..plus].Trim();
                if (!string.IsNullOrWhiteSpace(raw)) return raw;
            }
        }
        catch { }

        try
        {
            string verFile = Path.Combine(PrivilegedRemoteProtocol.InstallDir, PrivilegedRemoteProtocol.VersionFileName);
            if (File.Exists(verFile)) return File.ReadAllText(verFile, Encoding.UTF8).Trim();
        }
        catch { }
        return "";
    }

    internal static bool IsWorkerActive()
    {
        if (Environment.TickCount64 - Volatile.Read(ref cachedStatusMs) < 1500)
            return cachedStatus.WorkerReachable;
        return GetStatus().WorkerReachable;
    }

    internal static IDesktopCaptureBackend CreateBestCaptureBackend()
    {
        var handle = PrivilegedRemoteProtocol.TryConnectNamedPipeClient(PrivilegedRemoteProtocol.CapturePipeName, timeoutMs: 220);
        if (handle != null)
        {
            try
            {
                var fs = new FileStream(handle, FileAccess.ReadWrite, 64 * 1024, isAsync: false);
                var backend = new PrivilegedDesktopCaptureBackend(fs);
                return backend;
            }
            catch
            {
                handle.Dispose();
            }
        }
        return new LocalDesktopCaptureBackend();
    }

    internal static bool PingInputWorker()
    {
        lock (InputLock)
        {
            return SendInputCommandLocked(InputPipeOp.Ping, [], out _);
        }
    }

    internal static bool TryMoveMouseRelative(int dx, int dy)
    {
        Span<byte> buf = stackalloc byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(buf[0..4], dx);
        BinaryPrimitives.WriteInt32LittleEndian(buf[4..8], dy);
        lock (InputLock) return SendInputCommandLocked(InputPipeOp.MoveMouseRelative, buf, out _);
    }

    internal static bool TryMoveMouseNormalized(int left, int top, int width, int height, double nx, double ny)
    {
        Span<byte> buf = stackalloc byte[32];
        BinaryPrimitives.WriteInt32LittleEndian(buf[0..4], left);
        BinaryPrimitives.WriteInt32LittleEndian(buf[4..8], top);
        BinaryPrimitives.WriteInt32LittleEndian(buf[8..12], width);
        BinaryPrimitives.WriteInt32LittleEndian(buf[12..16], height);
        BinaryPrimitives.WriteDoubleLittleEndian(buf[16..24], nx);
        BinaryPrimitives.WriteDoubleLittleEndian(buf[24..32], ny);
        lock (InputLock) return SendInputCommandLocked(InputPipeOp.MoveMouseNormalized, buf, out _);
    }

    internal static bool TrySendMouseButton(string button, string action)
    {
        using var ms = new MemoryStream(64);
        using (var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            PrivilegedRemoteProtocol.WriteString(w, button);
            PrivilegedRemoteProtocol.WriteString(w, action);
        }
        lock (InputLock) return SendInputCommandLocked(InputPipeOp.SendMouseButton, ms.GetBuffer().AsSpan(0, (int)ms.Length), out _);
    }

    internal static bool TrySendMouseWheel(int dx, int dy)
    {
        Span<byte> buf = stackalloc byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(buf[0..4], dx);
        BinaryPrimitives.WriteInt32LittleEndian(buf[4..8], dy);
        lock (InputLock) return SendInputCommandLocked(InputPipeOp.SendMouseWheel, buf, out _);
    }

    internal static bool TrySendKeyEvent(string key, string action, IReadOnlyList<string>? mods)
    {
        using var ms = new MemoryStream(128);
        using (var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            PrivilegedRemoteProtocol.WriteString(w, key);
            PrivilegedRemoteProtocol.WriteString(w, action);
            int count = Math.Min(mods?.Count ?? 0, 8);
            w.Write((byte)count);
            for (int i = 0; i < count; i++)
                PrivilegedRemoteProtocol.WriteString(w, mods![i]);
        }
        lock (InputLock) return SendInputCommandLocked(InputPipeOp.SendKeyEvent, ms.GetBuffer().AsSpan(0, (int)ms.Length), out _);
    }

    internal static bool TrySendHotkey(string combo)
    {
        var bytes = Encoding.UTF8.GetBytes(combo);
        lock (InputLock) return SendInputCommandLocked(InputPipeOp.SendHotkey, bytes, out _);
    }

    internal static bool TrySendUnicodeText(string text, bool enter)
    {
        var txtBytes = string.IsNullOrEmpty(text) ? [] : Encoding.UTF8.GetBytes(text);
        var buf = new byte[1 + txtBytes.Length];
        buf[0] = enter ? (byte)1 : (byte)0;
        if (txtBytes.Length > 0) Buffer.BlockCopy(txtBytes, 0, buf, 1, txtBytes.Length);
        lock (InputLock) return SendInputCommandLocked(InputPipeOp.SendUnicodeText, buf, out _);
    }

    internal static bool TrySendCtrlAltDel()
    {
        lock (InputLock)
        {
            if (SendInputCommandLocked(InputPipeOp.SendCtrlAltDel, [], out int replyLen) && replyLen >= 1)
                return inputReplyBuf[0] != 0;
            return false;
        }
    }

    static bool SendInputCommandLocked(InputPipeOp op, ReadOnlySpan<byte> payload, out int replyLen)
    {
        replyLen = 0;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            if (inputStream == null)
            {
                long now = Environment.TickCount64;
                if (now < nextReconnectAllowedMs) return false;
                var h = PrivilegedRemoteProtocol.TryConnectNamedPipeClient(PrivilegedRemoteProtocol.InputPipeName, timeoutMs: 80);
                if (h == null)
                {
                    nextReconnectAllowedMs = now + 1500;
                    return false;
                }
                inputStream = new FileStream(h, FileAccess.ReadWrite, 4096, isAsync: false);
            }

            try
            {
                PrivilegedRemoteProtocol.WriteFrame(inputStream, (byte)op, payload);
                if (PrivilegedRemoteProtocol.TryReadFrame(inputStream, ref inputReplyBuf, 128, out byte rOp, out int rLen) &&
                    rOp == (byte)InputPipeOp.ReplyOk)
                {
                    replyLen = rLen;
                    return true;
                }
            }
            catch { }

            try { inputStream?.Dispose(); } catch { }
            inputStream = null;
            nextReconnectAllowedMs = 0;
        }
        nextReconnectAllowedMs = Environment.TickCount64 + 1500;
        return false;
    }

    internal static async Task<(bool Ok, string Message)> InstallOrSyncElevatedAsync(string appVersion)
    {
        string? exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            return (false, "无法定位 DeskHub.exe 路径");
        string sourceDir = Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory;
        string? sid = PrivilegedRemoteProtocol.GetCurrentUserSid();
        string args = $"--install-rd-service --source-dir \"{sourceDir}\" --version \"{appVersion}\"";
        if (PrivilegedRemoteProtocol.IsValidSid(sid))
            args += $" --owner-sid \"{sid}\"";

        var (ok, code, err) = await RunElevatedSelfAsync(exePath, args);
        InvalidateCache();
        if (!ok) return (false, err);
        if (code != 0) return (false, $"安装系统级远程操控服务失败（错误码 {code}）");

        // Give worker up to 3s to come online in active console session
        for (int i = 0; i < 12; i++)
        {
            if (GetStatus(appVersion, forceRefresh: true).Ready)
                return (true, "系统级远程操控服务已就绪（支持管理员窗口、UAC 弹窗与锁屏界面）");
            await Task.Delay(250);
        }
        return (true, "系统级远程操控服务已启动，正在等待会话通道就绪");
    }

    internal static async Task<(bool Ok, string Message)> StopElevatedAsync()
    {
        string? exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            return (false, "无法定位 DeskHub.exe 路径");
        var (ok, code, err) = await RunElevatedSelfAsync(exePath, "--stop-rd-service");
        InvalidateCache();
        if (!ok) return (false, err);
        return code == 0
            ? (true, "已停用系统级远程操控服务，已切回普通用户模式")
            : (false, $"停用服务失败（错误码 {code}）");
    }

    internal static async Task<(bool Ok, string Message)> UninstallElevatedAsync()
    {
        string? exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            return (false, "无法定位 DeskHub.exe 路径");
        var (ok, code, err) = await RunElevatedSelfAsync(exePath, "--uninstall-rd-service");
        InvalidateCache();
        if (!ok) return (false, err);
        return code == 0
            ? (true, "已卸载系统级远程操控服务，已切回普通用户模式")
            : (false, $"卸载服务失败（错误码 {code}）");
    }

    static Task<(bool Ok, int ExitCode, string Error)> RunElevatedSelfAsync(string exePath, string arguments) =>
        Task.Run(() =>
        {
            try
            {
                using var proc = Process.Start(new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = arguments,
                    UseShellExecute = true,
                    Verb = "runas",
                    WindowStyle = ProcessWindowStyle.Hidden,
                });
                if (proc == null) return (false, -1, "无法拉起管理员授权进程");
                if (!proc.WaitForExit(30_000)) return (false, -1, "服务配置超时");
                return (true, proc.ExitCode, "");
            }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                return (false, 1223, "已取消管理员授权");
            }
            catch (Exception ex)
            {
                return (false, -1, "请求管理员权限失败：" + ex.Message);
            }
        });
}
