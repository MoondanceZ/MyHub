using System.Buffers.Binary;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace DeskHub;

// Watch only WASAPI session state on VB-CABLE. No keyboard hook, microphone
// stream, process name or window tracking. COM objects stay on one MTA thread.
internal sealed class CaptureMonitor(Action<int> changed)
{
    [DllImport("DeskHub.Panel.dll", ExactSpelling = true)] static extern nint OpenCaptureSessions();
    [DllImport("DeskHub.Panel.dll", ExactSpelling = true)] static extern int CaptureState(nint handle);
    [DllImport("DeskHub.Panel.dll", ExactSpelling = true)] static extern int CaptureWait(nint handle, int timeoutMs);
    [DllImport("DeskHub.Panel.dll", ExactSpelling = true)] static extern void CloseCaptureSessions(nint handle);
    volatile bool stopped;
    internal void Start() => new Thread(Run) { IsBackground = true, Name = "VB-CABLE sessions" }.Start();
    internal void Stop() => stopped = true;
    void Run()
    {
        while (!stopped)
        {
            nint handle = 0;
            try
            {
                handle = OpenCaptureSessions();
                while (!stopped && handle != 0)
                {
                    int state = CaptureState(handle);
                    if (state < 0) break;
                    changed(state);
                    // Event-driven wait: wakes immediately (<1ms) on WASAPI session/state change,
                    // keeping 30ms keepalive cadence while recording and 1000ms idle fallback.
                    CaptureWait(handle, state == 1 ? 30 : 1000);
                }
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException) { }
            finally { if (handle != 0) CloseCaptureSessions(handle); }
            if (stopped) break;
            changed(-1);
            Thread.Sleep(2000);
        }
    }
}

internal sealed partial class BridgeServer
{
    CaptureMonitor? watcher;
    bool armed, appOwner, mobileMicActive;
    internal event Action<bool>? MobileCaptureRequested;
    uint controlSequence, startId;
    long requestedAt, renewedAt;
    TcpClient? requestedMic;
    byte[]? controlKey;
    string micNote = "";
    internal string MicNote { get { lock (gate) return micNote; } }
    internal bool AppRecording { get { lock (gate) return requestedMic != null && requestedMic == owner; } }

    internal void WatchCapture(bool enabled)
    {
        lock (gate)
        {
            if (disposed || enabled == (watcher != null)) return;
            armed = false;
            micNote = "";
            if (!enabled)
            {
                watcher?.Stop();
                watcher = null;
                EndMic();
                return;
            }
            CaptureMonitor? current = null;
            current = new CaptureMonitor(state =>
            {
                lock (gate)
                {
                    if (disposed || watcher != current) return;
                    ObserveLocked(state, Environment.TickCount64, null);
                }
            });
            watcher = current;
            watcher.Start();
        }
    }

    bool SendMic(byte operation)
    {
        if (requestedMic == null || controlKey == null || !displays.TryGetValue(requestedMic, out var display)) return false;
        var packet = new byte[42];
        packet[0] = 9;
        packet[4] = 37;
        packet[5] = operation;
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(6), ++controlSequence);
        HMACSHA256.HashData(controlKey, packet.AsSpan(5, 5), packet.AsSpan(10));
        return display.Queue.Writer.TryWrite(packet);
    }

    void EndMic()
    {
        if (mobileMicActive)
        {
            mobileMicActive = false;
            MobileCaptureRequested?.Invoke(false);
        }
        if (requestedMic == null) return;
        SendMic(18);
        CryptographicOperations.ZeroMemory(controlKey!);
        controlKey = null;
        requestedMic = null;
    }

    // Only a new idle -> active edge may start the device.
    // Ignore sessions opened by our own simulated hotkey or already active
    // at enable/reconnect. A long-lived session cannot restart a local stop.
    internal void ObserveCapture(int state, long now, string? keyFolder = null)
    {
        lock (gate) if (!disposed) ObserveLocked(state, now, keyFolder);
    }

    void ObserveLocked(int state, long now, string? keyFolder)
    {
        void Note(string value)
        {
            if (micNote == value) return;
            micNote = value;
            notify(null);
        }
        if (state != 1)
        {
            armed = state == 0;
            EndMic();
            Note(state < 0 ? "无法读取 CABLE Output 状态，正在重试" : "");
            return;
        }
        if (requestedMic != null)
        {
            if (now - requestedAt >= 120000 || (owner == null && now - requestedAt >= 1200))
            {
                Note(owner == null ? "设备未响应，请结束录音后重试" : "已达 2 分钟，请重新开始录音");
                EndMic();
            }
            else if (now - renewedAt >= 200)
            {
                if (!SendMic(17)) EndMic();
                renewedAt = now;
            }
            return;
        }
        if (!armed) return;
        armed = false;
        if (owner != null || phone != null) return;
        if (panels.Count == 0)
        {
            if (MobileCaptureRequested != null)
            {
                mobileMicActive = true;
                MobileCaptureRequested.Invoke(true);
                Note("已通知 MobileHub 自动收音");
                return;
            }
            Note("请连接一台已配对设备，再重新开始录音");
            return;
        }
        if (panels.Count != 1) { Note("请仅连接一台已配对设备，再重新开始录音"); return; }
        var (client, panel) = panels.First();
        if (!panel.SupportsMic || !ProfileSwitch.Available(panel.SwitchId, keyFolder))
        { Note("请更新固件并在 AI 助手中完成配对"); return; }
        if (panel.Switching || panel.PairStage is 7 or 8 or 9) return;
        try { controlKey = ProfileSwitch.MicKey(panel.SwitchId, panel.Challenge, keyFolder); }
        catch (Exception e) when (e is CryptographicException or IOException or UnauthorizedAccessException or ArgumentException)
        { Note("无法读取配对凭据，请重新配对"); return; }
        requestedMic = client;
        requestedAt = renewedAt = now;
        if (!SendMic(16)) { EndMic(); return; }
        startId = controlSequence;
    }
}
