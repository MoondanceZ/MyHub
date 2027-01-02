using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using DeskHub.Mobile;

namespace DeskHub.RemotePc;

internal static unsafe class DesktopViewerNative
{
    const string DllName = "DeskHub.Panel.dll";

    internal const int EvtMouseMove = 1;
    internal const int EvtMouseButton = 2;
    internal const int EvtMouseWheel = 3;
    internal const int EvtKey = 4;
    internal const int EvtClosed = 5;
    internal const int EvtSelectMonitor = 6;
    internal const int EvtSetQuality = 7;
    internal const int EvtSetFps = 8;
    internal const int EvtSetCodec = 9;
    internal const int EvtSetCursor = 10;
    internal const int EvtShortcut = 11;
    internal const int EvtClipboardPush = 12;
    internal const int EvtClipboardPull = 13;
    internal const int EvtReconnect = 14;
    internal const int EvtReleaseKeys = 15;
    internal const int EvtFocusGained = 16;
    internal const int EvtSetAudio = 17;

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    internal static extern nint DesktopViewerCreate(
        string title,
        int width,
        int height,
        delegate* unmanaged[Cdecl]<nint, int, int, int, double, double, void> callback,
        nint userData);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void DesktopViewerDestroy(nint handle);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int DesktopViewerIsOpen(nint handle);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void DesktopViewerBringToFront(nint handle);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void DesktopViewerPushFrame(
        nint handle,
        int codec,
        uint flags,
        int width,
        int height,
        byte* data,
        int size);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    internal static extern void DesktopViewerSetStatus(
        nint handle,
        string statusText,
        string badgeText,
        int connected);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    internal static extern void DesktopViewerSetMonitors(
        nint handle,
        string monitorsSpec,
        int activeIndex);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void DesktopViewerSetConfigState(
        nint handle,
        int qualityIdx,
        int fps,
        int codecIdx,
        int showCursor,
        int captureHotkeys);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void DesktopViewerSetAudioState(
        nint handle,
        int enabled);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern nint DesktopAudioPlayerCreate();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void DesktopAudioPlayerPush(
        nint handle,
        int codec,
        int sampleRate,
        int channels,
        byte* data,
        int size);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void DesktopAudioPlayerClear(nint handle);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void DesktopAudioPlayerDestroy(nint handle);
}

internal sealed class RemotePcSession : IDisposable
{
    static readonly string[] QualityPresets = ["smooth", "balanced", "ultra_eco", "ultra", "original"];
    static readonly string[] CodecPresets = ["auto", "hevc", "h264", "jpeg"];

    readonly RemotePcEndpoint endpoint;
    readonly Action<string, string, ToastLevel>? notify;
    readonly Action<RemotePcSession> onClosed;
    readonly Action<string, string, int, string, bool> onSavePrefs;

    GCHandle selfHandle;
    nint viewerHandle;
    nint audioPlayerHandle;
    AdaptivePcDesktopClient? transport;
    readonly CancellationTokenSource sessionCts = new();
    readonly object stateGate = new();
    readonly HashSet<int> heldVks = [];

    int activeMonitor;
    string quality;
    int fps;
    string codec;
    bool showCursor;
    bool audioEnabled = true;
    string activeCodecLabel = "H.264";
    int currentFps;
    int currentRttMs;
    int framesThisSec;
    long lastStatsTick = Environment.TickCount64;
    long lastPingSentMs;
    uint sessionStartClipSeq;
    uint lastPushedClipSeq;
    uint? lastVideoSeq;
    DesktopVideoCodec lastVideoCodec;
    ushort lastVideoW;
    ushort lastVideoH;
    bool awaitingKeyFrame = true;
    long lastKeyReqMs;
    string? lastServerError;
    int disposed;

    internal string HostId => endpoint.HostId;
    internal string HostName => endpoint.HostName;
    internal string TransportKind => transport?.ActiveTransportKind ?? "";
    internal bool IsOpen => Volatile.Read(ref disposed) == 0 && viewerHandle != 0 && DesktopViewerNative.DesktopViewerIsOpen(viewerHandle) != 0;

    internal RemotePcSession(
        RemotePcEndpoint endpoint,
        Action<string, string, ToastLevel>? notify,
        Action<RemotePcSession> onClosed,
        Action<string, string, int, string, bool> onSavePrefs)
    {
        this.endpoint = endpoint;
        this.notify = notify;
        this.onClosed = onClosed;
        this.onSavePrefs = onSavePrefs;
        quality = endpoint.Quality;
        fps = Math.Clamp(endpoint.Fps, 15, 60);
        codec = endpoint.Codec;
        showCursor = endpoint.ShowCursor;
    }

    internal unsafe bool Start()
    {
        selfHandle = GCHandle.Alloc(this);
        viewerHandle = DesktopViewerNative.DesktopViewerCreate(
            $"{endpoint.HostName} - DeskHub 远程桌面",
            1280,
            780,
            &OnViewerEventNative,
            GCHandle.ToIntPtr(selfHandle));

        if (viewerHandle == 0)
        {
            if (selfHandle.IsAllocated) selfHandle.Free();
            return false;
        }

        audioPlayerHandle = DesktopViewerNative.DesktopAudioPlayerCreate();
        PushConfigStateToViewer();
        DesktopViewerNative.DesktopViewerSetAudioState(viewerHandle, audioEnabled ? 1 : 0);
        _ = Task.Run(() => ConnectAndRunAsync(sessionCts.Token));
        return true;
    }

    internal void BringToFront()
    {
        if (viewerHandle != 0 && Volatile.Read(ref disposed) == 0)
            DesktopViewerNative.DesktopViewerBringToFront(viewerHandle);
    }

    async Task ConnectAndRunAsync(CancellationToken ct)
    {
        AdaptivePcDesktopClient? client = null;
        try
        {
            client = new AdaptivePcDesktopClient(endpoint);
            transport = client;
            client.StageChanged += stage =>
            {
                if (viewerHandle != 0 && Volatile.Read(ref disposed) == 0)
                    DesktopViewerNative.DesktopViewerSetStatus(viewerHandle, stage, "", 0);
            };
            client.VideoFrameReceived += OnVideoFrame;
            client.ControlReceived += OnControlJson;
            client.Closed += reason =>
            {
                if (Volatile.Read(ref disposed) != 0) return;
                if (audioPlayerHandle != 0)
                    DesktopViewerNative.DesktopAudioPlayerClear(audioPlayerHandle);
                string msg = !string.IsNullOrWhiteSpace(lastServerError)
                    ? lastServerError!
                    : string.IsNullOrWhiteSpace(reason) ? "远程桌面连接已断开" : reason;
                if (viewerHandle != 0)
                    DesktopViewerNative.DesktopViewerSetStatus(viewerHandle, msg, "已断开", 0);
            };

            lastServerError = null;
            await client.ConnectAsync(ct);
            if (ct.IsCancellationRequested || Volatile.Read(ref disposed) != 0) return;

            lock (stateGate)
            {
                sessionStartClipSeq = PcControlService.ClipboardSequence();
                lastPushedClipSeq = 0;
                lastVideoSeq = null;
                awaitingKeyFrame = true;
            }
            SendConfigure();
            UpdateStatusBadge();

            // Periodic RTT ping & FPS telemetry refresh
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            int sec = 0;
            while (!ct.IsCancellationRequested && client.IsConnected && IsOpen)
            {
                await timer.WaitForNextTickAsync(ct);
                sec++;
                int measured = Interlocked.Exchange(ref framesThisSec, 0);
                currentFps = measured;
                if (sec % 2 == 0)
                {
                    lastPingSentMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    client.SendControl(RemoteDesktopFramePacket.WriteJson(w =>
                    {
                        w.WriteStartObject();
                        w.WriteString("type", "ping");
                        w.WriteNumber("ts", lastPingSentMs);
                        w.WriteEndObject();
                    }), reliable: false);
                }
                UpdateStatusBadge();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (Volatile.Read(ref disposed) == 0 && viewerHandle != 0)
                DesktopViewerNative.DesktopViewerSetStatus(viewerHandle, "连接失败：" + ex.Message, "连接失败", 0);
            notify?.Invoke(endpoint.HostName, "连接失败：" + ex.Message, ToastLevel.Error);
        }
    }

    unsafe void OnVideoFrame(DecodedVideoFrame frame)
    {
        if (Volatile.Read(ref disposed) != 0 || viewerHandle == 0 || frame.Payload.Length == 0) return;
        if (frame.Codec == DesktopVideoCodec.AudioAdpcm)
        {
            if (audioEnabled && audioPlayerHandle != 0)
            {
                fixed (byte* ptr = frame.Payload)
                {
                    DesktopViewerNative.DesktopAudioPlayerPush(
                        audioPlayerHandle,
                        (int)frame.Codec,
                        frame.Width,
                        frame.Height,
                        ptr,
                        frame.Payload.Length);
                }
            }
            return;
        }
        bool isInterFrame = frame.Codec is DesktopVideoCodec.H264 or DesktopVideoCodec.Hevc;
        if (isInterFrame)
        {
            bool isKey = (frame.Flags & DesktopFrameFlags.KeyFrame) != 0;
            bool dropCorrupt = false;
            bool needKeyReq = false;
            lock (stateGate)
            {
                if (lastVideoSeq.HasValue &&
                    (frame.Codec != lastVideoCodec || frame.Width != lastVideoW || frame.Height != lastVideoH))
                {
                    awaitingKeyFrame = true;
                    lastVideoSeq = null;
                }

                if (isKey)
                {
                    awaitingKeyFrame = false;
                    lastVideoSeq = frame.Sequence;
                    lastVideoCodec = frame.Codec;
                    lastVideoW = frame.Width;
                    lastVideoH = frame.Height;
                }
                else
                {
                    bool seqOk = lastVideoSeq.HasValue && frame.Sequence == unchecked(lastVideoSeq.Value + 1);
                    if (awaitingKeyFrame || !seqOk)
                    {
                        awaitingKeyFrame = true;
                        dropCorrupt = true;
                        long reqNow = Environment.TickCount64;
                        if (reqNow - lastKeyReqMs >= 250)
                        {
                            lastKeyReqMs = reqNow;
                            needKeyReq = true;
                        }
                    }
                    else
                    {
                        lastVideoSeq = frame.Sequence;
                    }
                }
            }
            if (needKeyReq)
            {
                transport?.SendControl("""{"type":"request_keyframe"}""", reliable: true);
            }
            if (dropCorrupt) return;
        }

        Interlocked.Increment(ref framesThisSec);
        activeCodecLabel = frame.Codec switch
        {
            DesktopVideoCodec.Hevc => "HEVC",
            DesktopVideoCodec.H264 => "H.264",
            _ => "JPEG"
        };
        fixed (byte* ptr = frame.Payload)
        {
            DesktopViewerNative.DesktopViewerPushFrame(
                viewerHandle,
                (int)frame.Codec,
                (uint)frame.Flags,
                frame.Width,
                frame.Height,
                ptr,
                frame.Payload.Length);
        }
    }

    void OnControlJson(string json)
    {
        if (Volatile.Read(ref disposed) != 0) return;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string type = root.TryGetProperty("type", out var tEl) && tEl.ValueKind == JsonValueKind.String ? tEl.GetString() ?? "" : "";
            switch (type)
            {
                case "pong":
                    if (root.TryGetProperty("ts", out var tsEl) && tsEl.TryGetInt64(out long ts) && ts > 0)
                        currentRttMs = (int)Math.Clamp(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - ts, 1, 9999);
                    UpdateStatusBadge();
                    break;

                case "hello":
                case "stream_state":
                    if (root.TryGetProperty("monitorIndex", out var miEl) && miEl.TryGetInt32(out int mi))
                        activeMonitor = mi;
                    else if (root.TryGetProperty("activeMonitor", out var amEl) && amEl.TryGetInt32(out int am))
                        activeMonitor = am;

                    if (root.TryGetProperty("codec", out var cEl) && cEl.ValueKind == JsonValueKind.String)
                    {
                        activeCodecLabel = (cEl.GetString() ?? "").ToLowerInvariant() switch
                        {
                            "hevc" => "HEVC",
                            "h264" => "H.264",
                            "jpeg" => "JPEG",
                            _ => activeCodecLabel
                        };
                    }
                    if (root.TryGetProperty("monitors", out var mons) && mons.ValueKind == JsonValueKind.Array)
                    {
                        var lines = new List<string>();
                        foreach (var m in mons.EnumerateArray())
                        {
                            int idx = m.TryGetProperty("index", out var ie) && ie.TryGetInt32(out int iv) ? iv : lines.Count;
                            bool primary = m.TryGetProperty("isPrimary", out var pe) && pe.ValueKind == JsonValueKind.True;
                            int w = m.TryGetProperty("width", out var we) && we.TryGetInt32(out int wv) ? wv : 0;
                            int h = m.TryGetProperty("height", out var he) && he.TryGetInt32(out int hv) ? hv : 0;
                            string label = primary ? $"显示器 {idx + 1} (主屏 · {w}×{h})" : $"显示器 {idx + 1} ({w}×{h})";
                            lines.Add($"{idx}|{label}");
                        }
                        if (viewerHandle != 0 && lines.Count > 0)
                            DesktopViewerNative.DesktopViewerSetMonitors(viewerHandle, string.Join('\n', lines), activeMonitor);
                    }
                    UpdateStatusBadge();
                    break;

                case "clipboard_data":
                    if (root.TryGetProperty("text", out var txtEl) && txtEl.ValueKind == JsonValueKind.String)
                    {
                        string text = txtEl.GetString() ?? "";
                        if (!string.IsNullOrEmpty(text))
                        {
                            PcControlService.WriteClipboardText(text, autoPaste: false);
                            notify?.Invoke(endpoint.HostName, "已拉取远端电脑剪贴板到本地", ToastLevel.Info);
                        }
                        else
                        {
                            notify?.Invoke(endpoint.HostName, "远端电脑剪贴板暂无文本内容", ToastLevel.Warn);
                        }
                    }
                    break;

                case "error":
                    string err = root.TryGetProperty("message", out var me) && me.ValueKind == JsonValueKind.String ? me.GetString() ?? "发生错误" : "发生错误";
                    lastServerError = err;
                    if (viewerHandle != 0)
                        DesktopViewerNative.DesktopViewerSetStatus(viewerHandle, err, "异常", 0);
                    break;
            }
        }
        catch { }
    }

    void UpdateStatusBadge()
    {
        if (viewerHandle == 0 || Volatile.Read(ref disposed) != 0) return;
        var t = transport;
        if (t == null || !t.IsConnected) return;
        string mode = t.ActiveTransportKind switch
        {
            "lan_ws" => "局域网",
            "wan_direct" => "P2P直连",
            "wan_relay" => "云端中继",
            _ => "已连接"
        };
        string rttPart = currentRttMs > 0 ? $" · {currentRttMs}ms" : "";
        string badge = $"{mode} · {activeCodecLabel} · {currentFps}fps{rttPart}";
        DesktopViewerNative.DesktopViewerSetStatus(viewerHandle, "已连接", badge, 1);
    }

    void PushConfigStateToViewer()
    {
        if (viewerHandle == 0 || Volatile.Read(ref disposed) != 0) return;
        int qIdx = Math.Max(0, Array.IndexOf(QualityPresets, quality));
        int cIdx = Math.Max(0, Array.IndexOf(CodecPresets, codec));
        DesktopViewerNative.DesktopViewerSetConfigState(viewerHandle, qIdx, fps, cIdx, showCursor ? 1 : 0, -1);
    }

    void SendConfigure(bool videoParamsChanged = true)
    {
        var t = transport;
        if (t == null || !t.IsConnected) return;
        if (videoParamsChanged)
        {
            lock (stateGate)
            {
                lastVideoSeq = null;
                awaitingKeyFrame = true;
            }
        }
        t.SendControl(RemoteDesktopFramePacket.WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteString("type", "configure");
            w.WriteNumber("monitorIndex", activeMonitor);
            w.WriteString("quality", quality);
            w.WriteNumber("fps", fps);
            w.WriteString("codec", codec);
            w.WriteBoolean("showCursor", showCursor);
            w.WriteBoolean("audio", audioEnabled);
            w.WriteEndObject();
        }));
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnViewerEventNative(nint userData, int kind, int a, int b, double fx, double fy)
    {
        if (userData == 0) return;
        try
        {
            var handle = GCHandle.FromIntPtr(userData);
            if (handle.Target is RemotePcSession self)
                self.HandleViewerEvent(kind, a, b, fx, fy);
        }
        catch { }
    }

    void HandleViewerEvent(int kind, int a, int b, double fx, double fy)
    {
        if (Volatile.Read(ref disposed) != 0 && kind != DesktopViewerNative.EvtClosed) return;
        var t = transport;

        switch (kind)
        {
            case DesktopViewerNative.EvtMouseMove:
                t?.SendControl(RemoteDesktopFramePacket.WriteJson(w =>
                {
                    w.WriteStartObject();
                    w.WriteString("type", "mouse_move");
                    w.WriteNumber("nx", fx);
                    w.WriteNumber("ny", fy);
                    w.WriteEndObject();
                }), reliable: false);
                break;

            case DesktopViewerNative.EvtMouseButton:
            {
                string btn = a switch { 1 => "right", 2 => "middle", 3 => "x1", 4 => "x2", _ => "left" };
                string act = b != 0 ? "down" : "up";
                t?.SendControl(RemoteDesktopFramePacket.WriteJson(w =>
                {
                    w.WriteStartObject();
                    w.WriteString("type", "mouse_button");
                    w.WriteString("button", btn);
                    w.WriteString("action", act);
                    w.WriteNumber("nx", fx);
                    w.WriteNumber("ny", fy);
                    w.WriteEndObject();
                }));
                break;
            }

            case DesktopViewerNative.EvtMouseWheel:
                t?.SendControl(RemoteDesktopFramePacket.WriteJson(w =>
                {
                    w.WriteStartObject();
                    w.WriteString("type", "mouse_wheel");
                    w.WriteNumber("dx", a);
                    w.WriteNumber("dy", b);
                    w.WriteNumber("nx", fx);
                    w.WriteNumber("ny", fy);
                    w.WriteEndObject();
                }), reliable: false);
                break;

            case DesktopViewerNative.EvtKey:
            {
                bool down = b != 0;
                bool ctrlHeld;
                bool shiftHeld;
                bool altHeld;
                lock (stateGate)
                {
                    if (down) heldVks.Add(a);
                    else heldVks.Remove(a);
                    ctrlHeld = heldVks.Contains(0x11) || heldVks.Contains(0xA2) || heldVks.Contains(0xA3);
                    shiftHeld = heldVks.Contains(0x10) || heldVks.Contains(0xA0) || heldVks.Contains(0xA1);
                    altHeld = heldVks.Contains(0x12) || heldVks.Contains(0xA4) || heldVks.Contains(0xA5);
                }

                // If user copies/cuts inside the target PC, record current local clipboard sequence
                // so a subsequent Ctrl+V on the target PC won't overwrite the target's freshly copied content.
                if (down && ctrlHeld && !altHeld && a is 0x43 /* C */ or 0x58 /* X */ or 0x2D /* INSERT */)
                {
                    uint curSeq = PcControlService.ClipboardSequence();
                    lock (stateGate) lastPushedClipSeq = curSeq;
                }

                // Seamless local-copy -> remote-paste:
                // Fast-check ClipboardSequence synchronously (~10us); only if local clipboard changed,
                // offload reading/PNG-encoding/sending to a background thread so WM_KEYDOWN never blocks UI!
                if (down && !altHeld && ((a == 0x56 /* V */ && ctrlHeld) || (a == 0x2D /* INSERT */ && shiftHeld && !ctrlHeld)))
                {
                    if (TryStageLocalClipboardToRemoteAsync(a == 0x2D ? "shift_insert" : "ctrl_v"))
                        break;
                }

                string keyName = MapVkToProtocolKey(a);
                if (keyName.Length > 0)
                {
                    t?.SendControl(RemoteDesktopFramePacket.WriteJson(w =>
                    {
                        w.WriteStartObject();
                        w.WriteString("type", "key_event");
                        w.WriteString("key", keyName);
                        w.WriteString("action", down ? "down" : "up");
                        w.WriteEndObject();
                    }));
                }
                break;
            }

            case DesktopViewerNative.EvtFocusGained:
                // Offload clipboard inspection off WM_ACTIVATE so window focus switch stays instantaneous.
                TryStageLocalClipboardToRemoteAsync(pasteAfter: null);
                break;

            case DesktopViewerNative.EvtReleaseKeys:
            {
                int[] toRelease;
                lock (stateGate)
                {
                    if (heldVks.Count == 0) return;
                    toRelease = [.. heldVks];
                    heldVks.Clear();
                }
                foreach (int vk in toRelease)
                {
                    string keyName = MapVkToProtocolKey(vk);
                    if (keyName.Length == 0) continue;
                    t?.SendControl(RemoteDesktopFramePacket.WriteJson(w =>
                    {
                        w.WriteStartObject();
                        w.WriteString("type", "key_event");
                        w.WriteString("key", keyName);
                        w.WriteString("action", "up");
                        w.WriteEndObject();
                    }));
                }
                break;
            }

            case DesktopViewerNative.EvtSelectMonitor:
                activeMonitor = Math.Max(0, a);
                SendConfigure();
                break;

            case DesktopViewerNative.EvtSetQuality:
                if (a >= 0 && a < QualityPresets.Length)
                {
                    quality = QualityPresets[a];
                    PushConfigStateToViewer();
                    SendConfigure();
                    onSavePrefs(endpoint.HostId, quality, fps, codec, showCursor);
                }
                break;

            case DesktopViewerNative.EvtSetFps:
                fps = Math.Clamp(a, 15, 60);
                PushConfigStateToViewer();
                SendConfigure();
                onSavePrefs(endpoint.HostId, quality, fps, codec, showCursor);
                break;

            case DesktopViewerNative.EvtSetCodec:
                if (a >= 0 && a < CodecPresets.Length)
                {
                    codec = CodecPresets[a];
                    PushConfigStateToViewer();
                    SendConfigure();
                    onSavePrefs(endpoint.HostId, quality, fps, codec, showCursor);
                }
                break;

            case DesktopViewerNative.EvtSetCursor:
                showCursor = a != 0;
                PushConfigStateToViewer();
                SendConfigure(videoParamsChanged: false);
                onSavePrefs(endpoint.HostId, quality, fps, codec, showCursor);
                break;

            case DesktopViewerNative.EvtSetAudio:
                audioEnabled = a != 0;
                if (!audioEnabled && audioPlayerHandle != 0)
                    DesktopViewerNative.DesktopAudioPlayerClear(audioPlayerHandle);
                if (viewerHandle != 0)
                    DesktopViewerNative.DesktopViewerSetAudioState(viewerHandle, audioEnabled ? 1 : 0);
                SendConfigure(videoParamsChanged: false);
                break;

            case DesktopViewerNative.EvtShortcut:
            {
                string combo = a switch
                {
                    1 => "WIN",
                    2 => "ALT+TAB",
                    3 => "WIN+D",
                    4 => "CTRL+SHIFT+ESC",
                    5 => "WIN+L",
                    6 => "WIN+E",
                    7 => "ALT+F4",
                    _ => ""
                };
                if (combo.Length > 0)
                {
                    t?.SendControl(RemoteDesktopFramePacket.WriteJson(w =>
                    {
                        w.WriteStartObject();
                        w.WriteString("type", "hotkey");
                        w.WriteString("combo", combo);
                        w.WriteEndObject();
                    }));
                }
                break;
            }

            case DesktopViewerNative.EvtClipboardPush:
                TryStageLocalClipboardToRemoteAsync(pasteAfter: null, forceEvenIfUnchanged: true);
                break;

            case DesktopViewerNative.EvtClipboardPull:
                t?.SendControl("""{"type":"clipboard_pull"}""");
                break;

            case DesktopViewerNative.EvtReconnect:
                _ = Task.Run(async () =>
                {
                    if (audioPlayerHandle != 0)
                        DesktopViewerNative.DesktopAudioPlayerClear(audioPlayerHandle);
                    var old = transport;
                    transport = null;
                    if (old != null) await old.DisposeAsync();
                    if (Volatile.Read(ref disposed) == 0)
                        await ConnectAndRunAsync(sessionCts.Token);
                });
                break;

            case DesktopViewerNative.EvtClosed:
                _ = Task.Run(() =>
                {
                    Dispose();
                    onClosed(this);
                });
                break;
        }
    }

    bool TryStageLocalClipboardToRemoteAsync(string? pasteAfter, bool forceEvenIfUnchanged = false)
    {
        var t = transport;
        if (t == null || !t.IsConnected) return false;

        uint seq = PcControlService.ClipboardSequence();
        lock (stateGate)
        {
            if (!forceEvenIfUnchanged)
            {
                if (seq == lastPushedClipSeq) return false;
                if (pasteAfter == null && seq == sessionStartClipSeq) return false;
            }
            lastPushedClipSeq = seq;
        }

        _ = Task.Run(() =>
        {
            if (Volatile.Read(ref disposed) != 0 || !t.IsConnected) return;
            var (text, png, _) = PcControlService.ReadClipboard();
            bool isUdp = t.ActiveTransportKind == "wan_direct";

            string? sendText = null;
            string? sendImgB64 = null;

            if (!string.IsNullOrEmpty(text))
            {
                int maxChars = isUdp ? 60_000 : 512_000;
                sendText = text.Length <= maxChars ? text : text[..maxChars];
            }
            else if (png is { Length: > 0 })
            {
                // Keep base64 payload safely under CloudHub's 4 MB relay limit (~2.7 MB raw PNG)
                int maxPngBytes = isUdp ? 150 * 1024 : 2700 * 1024;
                if (png.Length <= maxPngBytes)
                    sendImgB64 = Convert.ToBase64String(png);
                else
                    return;
            }
            else
            {
                // Clipboard had no supported text/image: fall back to sending the original paste shortcut
                if (!string.IsNullOrEmpty(pasteAfter))
                {
                    t.SendControl(RemoteDesktopFramePacket.WriteJson(w =>
                    {
                        w.WriteStartObject();
                        w.WriteString("type", "hotkey");
                        w.WriteString("combo", pasteAfter == "shift_insert" ? "SHIFT+INSERT" : "CTRL+V");
                        w.WriteEndObject();
                    }));
                }
                return;
            }

            t.SendControl(RemoteDesktopFramePacket.WriteJson(w =>
            {
                w.WriteStartObject();
                w.WriteString("type", "clipboard_push");
                if (sendText != null) w.WriteString("text", sendText);
                if (sendImgB64 != null) w.WriteString("imageBase64", sendImgB64);
                w.WriteBoolean("suppressHistory", true);
                if (!string.IsNullOrEmpty(pasteAfter)) w.WriteString("pasteAfter", pasteAfter);
                w.WriteEndObject();
            }));
        });
        return !string.IsNullOrEmpty(pasteAfter);
    }

    static string MapVkToProtocolKey(int vk) => vk switch
    {
        0xA2 or 0x11 => "CTRL",
        0xA3 => "RCTRL",
        0xA4 or 0x12 => "ALT",
        0xA5 => "RALT",
        0xA0 or 0x10 => "SHIFT",
        0xA1 => "RSHIFT",
        0x5B => "WIN",
        0x5C => "RWIN",
        0x5D => "APPS",
        0x09 => "TAB",
        0x0D => "ENTER",
        0x1B => "ESC",
        0x20 => "SPACE",
        0x08 => "BACKSPACE",
        0x14 => "CAPSLOCK",
        0x13 => "PAUSE",
        0x2C => "PRINTSCREEN",
        0x2D => "INSERT",
        0x2E => "DELETE",
        0x24 => "HOME",
        0x23 => "END",
        0x21 => "PAGEUP",
        0x22 => "PAGEDOWN",
        0x25 => "LEFT",
        0x26 => "UP",
        0x27 => "RIGHT",
        0x28 => "DOWN",
        >= 0x70 and <= 0x7B => $"F{vk - 0x6F}",
        >= 0x30 and <= 0x39 => ((char)vk).ToString(),
        >= 0x41 and <= 0x5A => ((char)vk).ToString(),
        0xC0 => "`",
        0xBD => "-",
        0xBB => "=",
        0xDB => "[",
        0xDD => "]",
        0xDC => "\\",
        0xBA => ";",
        0xDE => "'",
        0xBC => ",",
        0xBE => ".",
        0xBF => "/",
        >= 1 and <= 0xFE => $"VK:{vk}",
        _ => ""
    };

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        try { sessionCts.Cancel(); } catch { }
        var t = Interlocked.Exchange(ref transport, null);
        if (t != null) _ = Task.Run(async () => { try { await t.DisposeAsync(); } catch { } });
        nint h = Interlocked.Exchange(ref viewerHandle, 0);
        if (h != 0) DesktopViewerNative.DesktopViewerDestroy(h);
        nint ah = Interlocked.Exchange(ref audioPlayerHandle, 0);
        if (ah != 0) DesktopViewerNative.DesktopAudioPlayerDestroy(ah);
        if (selfHandle.IsAllocated) selfHandle.Free();
        sessionCts.Dispose();
    }
}
