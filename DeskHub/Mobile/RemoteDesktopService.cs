using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace DeskHub.Mobile;

internal static class DesktopStreamNative
{
    const string DllName = "DeskHub.Panel.dll";

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct DesktopMonitorNative
    {
        public int Index;
        public int Left;
        public int Top;
        public int Width;
        public int Height;
        public int RefreshHz;
        public int IsPrimary;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string FriendlyName;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct DesktopStreamInfoNative
    {
        public int Codec;
        public int MonitorIndex;
        public int MonitorLeft;
        public int MonitorTop;
        public int MonitorWidth;
        public int MonitorHeight;
        public int OutWidth;
        public int OutHeight;
        public int Fps;
        public int BitrateKbps;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string EncoderName;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct DesktopFrameMetaNative
    {
        public int Codec;
        public uint Flags;
        public int Width;
        public int Height;
        public int Size;
        public int Changed;
    }

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int DesktopSupportsHevc();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int DesktopSyncInputDesktop(out int outIsSecure);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int DesktopGetInputDesktopState(out int outIsSecure);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int DesktopEnumMonitors([Out] DesktopMonitorNative[]? outList, int maxCount);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern nint DesktopSessionCreate();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void DesktopSessionDestroy(nint handle);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int DesktopSessionConfigure(
        nint handle,
        int monitorIndex,
        int maxWidth,
        int maxHeight,
        int fps,
        int bitrateKbps,
        int preferH264,
        int showCursor,
        out DesktopStreamInfoNative outInfo);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void DesktopSessionRequestKeyFrame(nint handle);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void DesktopSessionSetBitrate(nint handle, int bitrateKbps);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void DesktopSessionSetShowCursor(nint handle, int showCursor);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int DesktopSessionCapture(
        nint handle,
        int timeoutMs,
        [Out] byte[] outBuf,
        int outCap,
        out DesktopFrameMetaNative outMeta);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern nint DesktopAudioCaptureCreate();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int DesktopAudioCaptureRead(
        nint handle,
        int timeoutMs,
        [Out] byte[] outBuf,
        int outCap,
        out int outRate,
        out int outChannels);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void DesktopAudioCaptureDestroy(nint handle);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern nint DesktopAudioPlayerCreate();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void DesktopAudioPlayerPush(
        nint handle,
        int codec,
        int sampleRate,
        int channels,
        [In] byte[] data,
        int size);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void DesktopAudioPlayerClear(nint handle);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void DesktopAudioPlayerDestroy(nint handle);
}

internal sealed class RemoteDesktopService : IDisposable
{
    readonly bool testing;
    readonly ConcurrentDictionary<string, CancellationTokenSource> activeSessions = new();
    int disposed;

    internal event Action? Changed;

    internal int ActiveSessionCount => activeSessions.Count;

    internal RemoteDesktopService(bool testing)
    {
        this.testing = testing;
    }

    internal DesktopMonitorInfo[] GetMonitors()
    {
        if (testing)
        {
            return
            [
                new DesktopMonitorInfo(0, 0, 0, 1920, 1080, 60, true, @"\\.\DISPLAY1", "测试主显示器"),
                new DesktopMonitorInfo(1, 1920, 0, 1920, 1080, 60, false, @"\\.\DISPLAY2", "测试副显示器"),
            ];
        }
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
                    r.Index,
                    r.Left,
                    r.Top,
                    r.Width,
                    r.Height,
                    r.RefreshHz > 0 ? r.RefreshHz : 60,
                    r.IsPrimary != 0,
                    r.DeviceName ?? "",
                    string.IsNullOrWhiteSpace(r.FriendlyName) ? $"显示器 {i + 1}" : r.FriendlyName.Trim());
            }
            return result;
        }
        catch
        {
            return [];
        }
    }

    internal void DisconnectAllSessions()
    {
        foreach (var kv in activeSessions)
        {
            try { kv.Value.Cancel(); } catch { }
        }
    }

    internal async Task RunSessionAsync(
        IRemoteDesktopTransport transport,
        Func<bool> allowControl,
        string hostId,
        string hostName,
        CancellationToken serverCt)
    {
        if (Volatile.Read(ref disposed) != 0) return;

        using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(serverCt);
        activeSessions[transport.TransportId] = sessionCts;
        Changed?.Invoke();

        var state = new SessionState
        {
            Options = BuildInitialOptions(transport),
            NeedsConfigure = true,
            NeedsKeyFrame = true,
        };

        try
        {
            transport.StartSendLoop(sessionCts.Token);
            if (!testing && !allowControl())
            {
                transport.TryEnqueueControl(BuildErrorJson("remote_control_disabled", "对方电脑已关闭允许被控"));
                try { await Task.Delay(150, sessionCts.Token); } catch { }
                return;
            }
            var monitors = GetMonitors();
            state.Monitors = monitors;
            if (monitors.Length > 0) state.ActiveMonitor = monitors[0];

            bool supportsHevc = testing || TryCheckHevcSupport();
            bool privilegedActive = !testing && PrivilegedRemoteClient.IsWorkerActive();
            lock (state.Gate) state.PrivilegedCaptureActive = privilegedActive;
            transport.TryEnqueueControl(BuildHelloJson(hostId, hostName, transport.TransportKind, monitors, state.Options, supportsHevc, privilegedActive));

            var captureDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var captureThread = new Thread(() =>
            {
                try
                {
                    CaptureLoop(transport, state, sessionCts.Token);
                }
                finally
                {
                    captureDone.TrySetResult();
                }
            })
            {
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal,
                Name = $"DeskHub.RemoteDesktop.{transport.TransportId}",
            };
            captureThread.SetApartmentState(ApartmentState.MTA);
            captureThread.Start();

            var audioDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var audioThread = new Thread(() =>
            {
                try
                {
                    AudioCaptureLoop(transport, state, sessionCts.Token);
                }
                finally
                {
                    audioDone.TrySetResult();
                }
            })
            {
                IsBackground = true,
                Name = $"DeskHub.RemoteAudio.{transport.TransportId}",
            };
            audioThread.SetApartmentState(ApartmentState.MTA);
            audioThread.Start();

            while (!sessionCts.IsCancellationRequested && transport.IsOpen)
            {
                string? json = await transport.ReceiveControlAsync(sessionCts.Token);
                if (json == null) break;
                HandleControlMessage(transport, state, allowControl, json);
            }

            sessionCts.Cancel();
            try { await captureDone.Task.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
            try { await audioDone.Task.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
        }
        catch { }
        finally
        {
            activeSessions.TryRemove(transport.TransportId, out _);
            await transport.DisposeAsync();
            Changed?.Invoke();
        }
    }

    sealed class SessionState
    {
        internal readonly object Gate = new();
        internal DesktopStreamOptions Options = new();
        internal DesktopMonitorInfo[] Monitors = [];
        internal DesktopMonitorInfo? ActiveMonitor;
        internal bool NeedsConfigure = true;
        internal bool NeedsCursorUpdate;
        internal bool IsConfigured;
        internal bool NeedsKeyFrame = true;
        internal bool Paused;
        internal int OutWidth;
        internal int OutHeight;
        internal DesktopVideoCodec ActiveCodec = DesktopVideoCodec.H264;
        internal string EncoderName = "";
        internal bool PrivilegedCaptureActive;
        internal long LastUipiWarnMs;
    }

    void AudioCaptureLoop(IRemoteDesktopTransport transport, SessionState state, CancellationToken ct)
    {
        if (testing) return;
        nint audioHandle = 0;
        byte[] adpcmBuf = new byte[2048];
        uint seq = 0;
        var clock = Stopwatch.StartNew();

        try
        {
            while (!ct.IsCancellationRequested && transport.IsOpen)
            {
                bool wantAudio;
                lock (state.Gate)
                {
                    wantAudio = state.Options.Audio && !state.Paused;
                }

                if (!wantAudio)
                {
                    if (audioHandle != 0)
                    {
                        DesktopStreamNative.DesktopAudioCaptureDestroy(audioHandle);
                        audioHandle = 0;
                    }
                    Thread.Sleep(60);
                    continue;
                }

                if (audioHandle == 0)
                {
                    try { audioHandle = DesktopStreamNative.DesktopAudioCaptureCreate(); }
                    catch { audioHandle = 0; }
                    if (audioHandle == 0)
                    {
                        Thread.Sleep(250);
                        continue;
                    }
                }

                int bytes = DesktopStreamNative.DesktopAudioCaptureRead(
                    audioHandle,
                    40,
                    adpcmBuf,
                    adpcmBuf.Length,
                    out int rate,
                    out int channels);
                if (bytes > 0)
                {
                    var pkt = RemoteDesktopFramePacket.Encode(
                        DesktopVideoCodec.AudioAdpcm,
                        DesktopFrameFlags.None,
                        0,
                        ++seq,
                        (uint)clock.ElapsedMilliseconds,
                        (ushort)Math.Clamp(rate, 8000, 65535),
                        (ushort)Math.Clamp(channels, 1, 8),
                        adpcmBuf.AsSpan(0, bytes));
                    transport.TryEnqueueAudio(pkt);
                }
                else if (bytes < 0)
                {
                    DesktopStreamNative.DesktopAudioCaptureDestroy(audioHandle);
                    audioHandle = 0;
                    Thread.Sleep(120);
                }
            }
        }
        catch { }
        finally
        {
            if (audioHandle != 0)
            {
                try { DesktopStreamNative.DesktopAudioCaptureDestroy(audioHandle); } catch { }
            }
        }
    }

    void CaptureLoop(IRemoteDesktopTransport transport, SessionState state, CancellationToken ct)
    {
        if (testing)
        {
            RunTestingCaptureLoop(transport, state, ct);
            return;
        }

        IDesktopCaptureBackend backend = PrivilegedRemoteClient.CreateBestCaptureBackend();
        lock (state.Gate) state.PrivilegedCaptureActive = backend.IsPrivileged;

        byte[] frameBuf = new byte[4 * 1024 * 1024];
        uint seq = 0;
        var sw = Stopwatch.StartNew();
        long nextFrameTick = 0;
        long lastKeyRecoveryMs = 0;
        long lastBackendUpgradeCheckMs = 0;
        bool awaitingKeyFrameOnSender = false;
        int activeMonitorHz = 60;

        // Live AIMD dynamic bitrate adaptation (TailRemote-inspired smooth congestion avoidance)
        int maxConfiguredKbps = 10000;
        int liveBitrateKbps = 10000;
        long lastAbrEvalMs = 0;
        long lastCongestionMs = 0;

        try
        {
            while (!ct.IsCancellationRequested && transport.IsOpen)
            {
                // If user enabled the SYSTEM service while a session is already live on local fallback,
                // seamlessly hot-upgrade to the privileged backend without dropping the remote session!
                if (!backend.IsPrivileged && sw.ElapsedMilliseconds - lastBackendUpgradeCheckMs >= 3000)
                {
                    lastBackendUpgradeCheckMs = sw.ElapsedMilliseconds;
                    if (PrivilegedRemoteClient.IsWorkerActive())
                    {
                        var upgraded = PrivilegedRemoteClient.CreateBestCaptureBackend();
                        if (upgraded.IsPrivileged)
                        {
                            backend.Dispose();
                            backend = upgraded;
                            lock (state.Gate)
                            {
                                state.PrivilegedCaptureActive = true;
                                state.NeedsConfigure = true;
                                state.NeedsKeyFrame = true;
                            }
                        }
                        else
                        {
                            upgraded.Dispose();
                        }
                    }
                }

                DesktopStreamOptions opts;
                bool doConfig;
                bool doCursorUpdate;
                bool doKey;
                bool paused;
                lock (state.Gate)
                {
                    opts = state.Options;
                    doConfig = state.NeedsConfigure;
                    doCursorUpdate = state.NeedsCursorUpdate;
                    doKey = state.NeedsKeyFrame;
                    paused = state.Paused;
                    if (doConfig)
                    {
                        state.NeedsConfigure = false;
                        state.NeedsCursorUpdate = false;
                    }
                    else if (doCursorUpdate)
                    {
                        state.NeedsCursorUpdate = false;
                    }
                    if (doKey) state.NeedsKeyFrame = false;
                }

                if (paused)
                {
                    Thread.Sleep(60);
                    continue;
                }

                if (doConfig)
                {
                    var monitors = backend.EnumMonitors();
                    if (monitors.Length == 0) monitors = GetMonitors();
                    int codecPref = string.Equals(opts.Codec, "jpeg", StringComparison.OrdinalIgnoreCase)
                        ? 0
                        : string.Equals(opts.Codec, "hevc", StringComparison.OrdinalIgnoreCase)
                            ? 2
                            : 1;
                    int rc = backend.Configure(
                        opts.MonitorIndex,
                        opts.MaxWidth,
                        opts.MaxHeight,
                        opts.Fps,
                        opts.BitrateKbps,
                        codecPref,
                        opts.ShowCursor,
                        out var info);
                    if (rc == -10 && backend.IsPrivileged)
                    {
                        // Privileged worker pipe broke (service restarted/uninstalled) -> switch cleanly
                        backend.Dispose();
                        Thread.Sleep(150);
                        backend = PrivilegedRemoteClient.CreateBestCaptureBackend();
                        lock (state.Gate)
                        {
                            state.PrivilegedCaptureActive = backend.IsPrivileged;
                            state.NeedsConfigure = true;
                        }
                        continue;
                    }
                    if (rc <= 0)
                    {
                        if (!backend.IsPrivileged) MaybeNotifyUipiBlock(transport, state);
                        transport.TryEnqueueControl(BuildErrorJson("capture_config_failed", "初始化显示器画面失败，正在重试"));
                        Thread.Sleep(400);
                        lock (state.Gate) state.NeedsConfigure = true;
                        continue;
                    }

                    lock (state.Gate)
                    {
                        state.Monitors = monitors;
                        state.ActiveMonitor = monitors.FirstOrDefault(m => m.Index == info.MonitorIndex)
                            ?? new DesktopMonitorInfo(info.MonitorIndex, info.MonitorLeft, info.MonitorTop,
                                info.MonitorWidth, info.MonitorHeight, 60, info.MonitorIndex == 0, "", $"显示器 {info.MonitorIndex + 1}");
                        activeMonitorHz = Math.Clamp(state.ActiveMonitor.RefreshHz, 30, 240);
                        state.OutWidth = info.OutWidth;
                        state.OutHeight = info.OutHeight;
                        state.ActiveCodec = info.Codec switch
                        {
                            5 => DesktopVideoCodec.Hevc,
                            1 => DesktopVideoCodec.H264,
                            _ => DesktopVideoCodec.Jpeg,
                        };
                        state.EncoderName = string.IsNullOrWhiteSpace(info.EncoderName)
                            ? (state.ActiveCodec == DesktopVideoCodec.Hevc ? "H.265" : "H.264")
                            : info.EncoderName.Trim();
                        state.PrivilegedCaptureActive = backend.IsPrivileged;
                        state.IsConfigured = true;
                    }
                    maxConfiguredKbps = Math.Clamp(opts.BitrateKbps, 500, 45000);
                    liveBitrateKbps = maxConfiguredKbps;
                    lastAbrEvalMs = sw.ElapsedMilliseconds;
                    lastCongestionMs = 0;
                    transport.TryEnqueueControl(BuildStreamStateJson(state, paused: false));
                    backend.RequestKeyFrame();
                    awaitingKeyFrameOnSender = false;
                    nextFrameTick = Stopwatch.GetTimestamp();
                }
                else if (doCursorUpdate)
                {
                    backend.SetShowCursor(opts.ShowCursor);
                    transport.TryEnqueueControl(BuildStreamStateJson(state, paused: false));
                }
                else if (doKey)
                {
                    backend.RequestKeyFrame();
                }

                int targetFps = Math.Clamp(opts.Fps, 10, 60);
                double frameIntervalMs = 1000.0 / targetFps;
                long frameIntervalTicks = (long)(Stopwatch.Frequency / (double)targetFps);

                // Periodic & event-driven AIMD dynamic bitrate adaptation (live MFT update, zero pipeline rebuild)
                long abrNowMs = sw.ElapsedMilliseconds;
                int nackBurst = transport.ConsumeVideoNackCount();
                int pendingVid = transport.PendingVideoCount;
                int lastSendMs = transport.LastVideoSendMs;
                bool congested = nackBurst > 0 || pendingVid >= 2 || lastSendMs > Math.Max(32, (int)(frameIntervalMs * 2.2));
                if (congested && (nackBurst > 0 || abrNowMs - lastAbrEvalMs >= 400))
                {
                    lastAbrEvalMs = abrNowMs;
                    lastCongestionMs = abrNowMs;
                    int minKbps = Math.Max(600, maxConfiguredKbps / 4);
                    int nextKbps = Math.Max(minKbps, (int)(liveBitrateKbps * (nackBurst > 0 ? 0.75 : 0.85)));
                    if (nextKbps < liveBitrateKbps)
                    {
                        liveBitrateKbps = nextKbps;
                        backend.SetBitrate(liveBitrateKbps);
                    }
                }
                else if (!congested && liveBitrateKbps < maxConfiguredKbps &&
                         abrNowMs - lastAbrEvalMs >= 700 &&
                         abrNowMs - lastCongestionMs >= 1800 &&
                         pendingVid == 0 && lastSendMs <= (int)frameIntervalMs)
                {
                    lastAbrEvalMs = abrNowMs;
                    int step = Math.Max(250, maxConfiguredKbps / 12);
                    liveBitrateKbps = Math.Min(maxConfiguredKbps, liveBitrateKbps + step);
                    backend.SetBitrate(liveBitrateKbps);
                }

                // Backpressure pacing: never block recovery IDR behind stale queued P-frames.
                if (!doConfig && !doKey && !awaitingKeyFrameOnSender && pendingVid >= 2)
                {
                    Thread.Sleep(4);
                    continue;
                }

                // High-resolution start-anchored pacing: when targetFps >= monitor refresh rate,
                // let DXGI AcquireNextFrame naturally sync to DWM VSync (zero beat-frequency judder).
                if (targetFps < activeMonitorHz)
                {
                    long nowTick = Stopwatch.GetTimestamp();
                    if (nowTick < nextFrameTick)
                    {
                        double waitMs = (nextFrameTick - nowTick) * 1000.0 / Stopwatch.Frequency;
                        if (waitMs >= 2.0)
                            Thread.Sleep((int)Math.Min(frameIntervalMs, waitMs - 1.0));
                        while (Stopwatch.GetTimestamp() < nextFrameTick && !ct.IsCancellationRequested)
                            Thread.SpinWait(20);
                    }
                }

                long frameStartTick = Stopwatch.GetTimestamp();
                int capTimeout = Math.Clamp((int)Math.Ceiling(frameIntervalMs), 10, 50);
                int got = backend.Capture(capTimeout, ref frameBuf, out var meta);
                if (got == 0)
                {
                    // No screen change; keep capture responsive while saving CPU/bandwidth.
                    nextFrameTick = Stopwatch.GetTimestamp();
                    continue;
                }
                if (got == -10 && backend.IsPrivileged)
                {
                    backend.Dispose();
                    Thread.Sleep(150);
                    backend = PrivilegedRemoteClient.CreateBestCaptureBackend();
                    lock (state.Gate)
                    {
                        state.PrivilegedCaptureActive = backend.IsPrivileged;
                        state.NeedsConfigure = true;
                    }
                    continue;
                }
                if (got == -2)
                {
                    // Frame larger than current buffer (e.g. 4K original keyframe): grow once up to 12 MB
                    // and gate deltas until a fresh IDR arrives so the decoder never references a skipped frame.
                    if (frameBuf.Length < 12 * 1024 * 1024)
                    {
                        frameBuf = new byte[Math.Min(12 * 1024 * 1024, frameBuf.Length * 2)];
                    }
                    awaitingKeyFrameOnSender = true;
                    lastKeyRecoveryMs = sw.ElapsedMilliseconds;
                    transport.ClearPendingVideo();
                    backend.RequestKeyFrame();
                    continue;
                }
                if (got < 0)
                {
                    // DXGI access lost / display mode switch / UAC screen transition / transient encoder error: cleanly reinitialize.
                    if (!backend.IsPrivileged) MaybeNotifyUipiBlock(transport, state);
                    Thread.Sleep(150);
                    lock (state.Gate) state.NeedsConfigure = true;
                    continue;
                }

                // Anchor next frame to frameStartTick so capture+encode duration never halves effective FPS!
                nextFrameTick = frameStartTick + frameIntervalTicks;
                if (meta.Size <= 0 || meta.Size > frameBuf.Length) continue;

                var codec = meta.Codec switch
                {
                    5 => DesktopVideoCodec.Hevc,
                    1 => DesktopVideoCodec.H264,
                    _ => DesktopVideoCodec.Jpeg,
                };
                var flags = (DesktopFrameFlags)meta.Flags;
                byte monIdx;
                bool codecChanged = false;
                lock (state.Gate)
                {
                    monIdx = (byte)Math.Clamp(state.ActiveMonitor?.Index ?? opts.MonitorIndex, 0, 255);
                    if (state.ActiveCodec != codec)
                    {
                        state.ActiveCodec = codec;
                        codecChanged = true;
                    }
                }
                if (codecChanged)
                {
                    transport.TryEnqueueControl(BuildStreamStateJson(state, paused: false));
                }

                bool isKey = (flags & DesktopFrameFlags.KeyFrame) != 0;
                bool isInterFrameCodec = codec == DesktopVideoCodec.H264 || codec == DesktopVideoCodec.Hevc;
                if (isInterFrameCodec)
                {
                    if (isKey)
                    {
                        awaitingKeyFrameOnSender = false;
                    }
                    else if (awaitingKeyFrameOnSender)
                    {
                        // Suppress poisoned P-frames referencing an earlier dropped frame until the next IDR arrives.
                        long tNow = sw.ElapsedMilliseconds;
                        if (tNow - lastKeyRecoveryMs >= 250)
                        {
                            lastKeyRecoveryMs = tNow;
                            backend.RequestKeyFrame();
                        }
                        continue;
                    }
                }

                var packet = RemoteDesktopFramePacket.Encode(
                    codec,
                    flags,
                    monIdx,
                    ++seq,
                    (uint)(sw.ElapsedMilliseconds & 0xFFFF_FFFF),
                    (ushort)Math.Clamp(meta.Width, 0, ushort.MaxValue),
                    (ushort)Math.Clamp(meta.Height, 0, ushort.MaxValue),
                    frameBuf.AsSpan(0, meta.Size));

                if (!transport.TryEnqueueVideo(packet, isKey) && isInterFrameCodec)
                {
                    // Queue full: clear stale queued P-frames, step down bitrate immediately, and emit fresh IDR.
                    long tNow = sw.ElapsedMilliseconds;
                    bool firstDrop = !awaitingKeyFrameOnSender;
                    awaitingKeyFrameOnSender = true;
                    lastCongestionMs = tNow;
                    transport.ClearPendingVideo();
                    int minKbps = Math.Max(600, maxConfiguredKbps / 4);
                    int nextKbps = Math.Max(minKbps, (int)(liveBitrateKbps * 0.8));
                    if (nextKbps < liveBitrateKbps)
                    {
                        liveBitrateKbps = nextKbps;
                        backend.SetBitrate(liveBitrateKbps);
                    }
                    if (firstDrop || tNow - lastKeyRecoveryMs >= 250)
                    {
                        lastKeyRecoveryMs = tNow;
                        backend.RequestKeyFrame();
                    }
                }
            }
        }
        finally
        {
            backend.Dispose();
        }
    }

    void RunTestingCaptureLoop(IRemoteDesktopTransport transport, SessionState state, CancellationToken ct)
    {
        uint seq = 0;
        var sw = Stopwatch.StartNew();
        while (!ct.IsCancellationRequested && transport.IsOpen)
        {
            bool doConfig;
            bool paused;
            DesktopStreamOptions opts;
            lock (state.Gate)
            {
                doConfig = state.NeedsConfigure;
                paused = state.Paused;
                opts = state.Options;
                if (doConfig)
                {
                    state.NeedsConfigure = false;
                    state.OutWidth = Math.Min(1920, opts.MaxWidth);
                    state.OutHeight = Math.Min(1080, opts.MaxHeight);
                    state.ActiveCodec = DesktopVideoCodec.Jpeg;
                    state.EncoderName = "Test Synthetic";
                }
            }
            if (doConfig)
            {
                transport.TryEnqueueControl(BuildStreamStateJson(state, paused));
            }
            if (!paused)
            {
                var packet = RemoteDesktopFramePacket.Encode(
                    DesktopVideoCodec.Jpeg,
                    DesktopFrameFlags.KeyFrame,
                    (byte)opts.MonitorIndex,
                    ++seq,
                    (uint)sw.ElapsedMilliseconds,
                    (ushort)state.OutWidth,
                    (ushort)state.OutHeight,
                    [0xFF, 0xD8, 0xFF, 0xD9]);
                transport.TryEnqueueVideo(packet, isKeyFrame: true);
            }
            Thread.Sleep(50);
        }
    }

    void HandleControlMessage(IRemoteDesktopTransport transport, SessionState state, Func<bool> allowControl, string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var typeEl) || typeEl.ValueKind != JsonValueKind.String) return;
            string type = typeEl.GetString() ?? "";

            switch (type)
            {
                case "ping":
                {
                    long ts = root.TryGetProperty("ts", out var tsEl) && tsEl.TryGetInt64(out var v) ? v : 0;
                    transport.TryEnqueueControl(RemoteDesktopFramePacket.WriteJson(w =>
                    {
                        w.WriteStartObject();
                        w.WriteString("type", "pong");
                        w.WriteNumber("ts", ts);
                        w.WriteNumber("serverTime", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                        w.WriteEndObject();
                    }));
                    break;
                }
                case "configure":
                {
                    lock (state.Gate)
                    {
                        var cur = state.Options;
                        int monIdx = root.TryGetProperty("monitorIndex", out var mEl) && mEl.TryGetInt32(out var mv) ? mv : cur.MonitorIndex;
                        string quality = root.TryGetProperty("quality", out var qEl) && qEl.ValueKind == JsonValueKind.String ? qEl.GetString() ?? cur.Quality : cur.Quality;
                        int? fps = root.TryGetProperty("fps", out var fEl) && fEl.TryGetInt32(out var fv) ? fv : cur.Fps;
                        int? maxW = root.TryGetProperty("maxWidth", out var wEl) && wEl.TryGetInt32(out var wv) ? wv : null;
                        int? maxH = root.TryGetProperty("maxHeight", out var hEl) && hEl.TryGetInt32(out var hv) ? hv : null;
                        int? kbps = root.TryGetProperty("bitrateKbps", out var bEl) && bEl.TryGetInt32(out var bv) ? bv : null;
                        string codec = root.TryGetProperty("codec", out var cEl) && cEl.ValueKind == JsonValueKind.String ? cEl.GetString() ?? cur.Codec : cur.Codec;
                        bool showCursor = root.TryGetProperty("showCursor", out var scEl) && scEl.ValueKind is JsonValueKind.True or JsonValueKind.False
                            ? scEl.GetBoolean()
                            : cur.ShowCursor;
                        bool audio = root.TryGetProperty("audio", out var auEl) && auEl.ValueKind is JsonValueKind.True or JsonValueKind.False
                            ? auEl.GetBoolean()
                            : cur.Audio;

                        var nextOpts = DesktopStreamOptions.FromQualityPreset(monIdx, quality, fps, maxW, maxH, kbps, codec, showCursor, audio);
                        if (transport.MaxBitrateKbps is int capKbps && capKbps > 0)
                        {
                            int clampedBitrate = Math.Min(nextOpts.BitrateKbps, capKbps);
                            int clampedMaxW = capKbps <= 4500 ? Math.Min(nextOpts.MaxWidth, 1920) : nextOpts.MaxWidth;
                            int clampedMaxH = capKbps <= 4500 ? Math.Min(nextOpts.MaxHeight, 1080) : nextOpts.MaxHeight;
                            int clampedFps = capKbps <= 4500 ? Math.Min(nextOpts.Fps, 30) : nextOpts.Fps;
                            nextOpts = nextOpts with
                            {
                                BitrateKbps = clampedBitrate,
                                MaxWidth = clampedMaxW,
                                MaxHeight = clampedMaxH,
                                Fps = clampedFps,
                            };
                        }
                        bool videoUnchanged = state.IsConfigured &&
                            cur.MonitorIndex == nextOpts.MonitorIndex &&
                            cur.MaxWidth == nextOpts.MaxWidth &&
                            cur.MaxHeight == nextOpts.MaxHeight &&
                            cur.Fps == nextOpts.Fps &&
                            cur.BitrateKbps == nextOpts.BitrateKbps &&
                            string.Equals(cur.Codec, nextOpts.Codec, StringComparison.OrdinalIgnoreCase);
                        bool onlyCursorChanged = videoUnchanged && cur.ShowCursor != nextOpts.ShowCursor;
                        bool unchanged = videoUnchanged && cur.ShowCursor == nextOpts.ShowCursor;
                        bool audioChanged = cur.Audio != nextOpts.Audio;
                        state.Options = nextOpts;
                        if (onlyCursorChanged)
                        {
                            state.NeedsCursorUpdate = true;
                        }
                        else if (!unchanged)
                        {
                            state.NeedsConfigure = true;
                            state.NeedsKeyFrame = true;
                        }
                        else if (audioChanged)
                        {
                            transport.TryEnqueueControl(BuildStreamStateJson(state, state.Paused));
                        }
                    }
                    break;
                }
                case "request_keyframe":
                    lock (state.Gate) state.NeedsKeyFrame = true;
                    break;
                case "pause":
                {
                    bool paused = root.TryGetProperty("paused", out var pEl) && pEl.ValueKind == JsonValueKind.True;
                    lock (state.Gate)
                    {
                        state.Paused = paused;
                        if (!paused) state.NeedsKeyFrame = true;
                    }
                    transport.TryEnqueueControl(BuildStreamStateJson(state, paused));
                    break;
                }
                case "mouse_move":
                {
                    if (testing || !allowControl()) return;
                    bool relative = root.TryGetProperty("relative", out var rEl) && rEl.ValueKind == JsonValueKind.True;
                    if (relative)
                    {
                        int dx = root.TryGetProperty("dx", out var dxEl) && dxEl.TryGetInt32(out var vx) ? vx : 0;
                        int dy = root.TryGetProperty("dy", out var dyEl) && dyEl.TryGetInt32(out var vy) ? vy : 0;
                        if (dx != 0 || dy != 0)
                        {
                            DispatchInput(
                                () => PrivilegedRemoteClient.TryMoveMouseRelative(dx, dy),
                                () => PcControlService.MoveMouseRelative(dx, dy),
                                checkUipiOnLocal: false,
                                transport, state);
                        }
                    }
                    else if (root.TryGetProperty("nx", out var nxEl) && nxEl.TryGetDouble(out var nx) &&
                             root.TryGetProperty("ny", out var nyEl) && nyEl.TryGetDouble(out var ny))
                    {
                        var mon = GetActiveMonitor(state);
                        if (mon != null)
                        {
                            DispatchInput(
                                () => PrivilegedRemoteClient.TryMoveMouseNormalized(mon.Left, mon.Top, mon.Width, mon.Height, nx, ny),
                                () => PcControlService.MoveMouseNormalized(mon.Left, mon.Top, mon.Width, mon.Height, nx, ny),
                                checkUipiOnLocal: false,
                                transport, state);
                        }
                    }
                    break;
                }
                case "mouse_button":
                {
                    if (testing || !allowControl()) return;
                    string btn = root.TryGetProperty("button", out var bEl) ? bEl.GetString() ?? "left" : "left";
                    string act = root.TryGetProperty("action", out var aEl) ? aEl.GetString() ?? "click" : "click";
                    double nx = 0, ny = 0;
                    bool hasPos = root.TryGetProperty("nx", out var nxEl) && nxEl.TryGetDouble(out nx) &&
                                  root.TryGetProperty("ny", out var nyEl) && nyEl.TryGetDouble(out ny);
                    var mon = hasPos ? GetActiveMonitor(state) : null;
                    DispatchInput(
                        () =>
                        {
                            if (mon != null && !PrivilegedRemoteClient.TryMoveMouseNormalized(mon.Left, mon.Top, mon.Width, mon.Height, nx, ny))
                                return false;
                            return PrivilegedRemoteClient.TrySendMouseButton(btn, act);
                        },
                        () =>
                        {
                            if (mon != null) PcControlService.MoveMouseNormalized(mon.Left, mon.Top, mon.Width, mon.Height, nx, ny);
                            return PcControlService.SendMouseButton(btn, act);
                        },
                        checkUipiOnLocal: true,
                        transport, state);
                    break;
                }
                case "mouse_wheel":
                {
                    if (testing || !allowControl()) return;
                    int dx = root.TryGetProperty("dx", out var dxEl) && dxEl.TryGetInt32(out var vx) ? vx : 0;
                    int dy = root.TryGetProperty("dy", out var dyEl) && dyEl.TryGetInt32(out var vy) ? vy : 0;
                    double nx = 0, ny = 0;
                    bool hasPos = root.TryGetProperty("nx", out var nxEl) && nxEl.TryGetDouble(out nx) &&
                                  root.TryGetProperty("ny", out var nyEl) && nyEl.TryGetDouble(out ny);
                    var mon = hasPos ? GetActiveMonitor(state) : null;
                    if (dx != 0 || dy != 0)
                    {
                        DispatchInput(
                            () =>
                            {
                                if (mon != null && !PrivilegedRemoteClient.TryMoveMouseNormalized(mon.Left, mon.Top, mon.Width, mon.Height, nx, ny))
                                    return false;
                                return PrivilegedRemoteClient.TrySendMouseWheel(dx, dy);
                            },
                            () =>
                            {
                                if (mon != null) PcControlService.MoveMouseNormalized(mon.Left, mon.Top, mon.Width, mon.Height, nx, ny);
                                return PcControlService.SendMouseWheel(dx, dy);
                            },
                            checkUipiOnLocal: true,
                            transport, state);
                    }
                    break;
                }
                case "key_event":
                {
                    if (testing || !allowControl()) return;
                    string key = root.TryGetProperty("key", out var kEl) ? kEl.GetString() ?? "" : "";
                    string action = root.TryGetProperty("action", out var aEl) ? aEl.GetString() ?? "tap" : "tap";
                    List<string>? mods = null;
                    if (root.TryGetProperty("mods", out var modsEl) && modsEl.ValueKind == JsonValueKind.Array)
                    {
                        mods = [];
                        foreach (var item in modsEl.EnumerateArray())
                        {
                            if (item.ValueKind == JsonValueKind.String)
                            {
                                var s = item.GetString();
                                if (!string.IsNullOrWhiteSpace(s)) mods.Add(s);
                            }
                        }
                    }
                    if (!string.IsNullOrWhiteSpace(key))
                    {
                        DispatchInput(
                            () => PrivilegedRemoteClient.TrySendKeyEvent(key, action, mods),
                            () => PcControlService.SendKeyEvent(key, action, mods),
                            checkUipiOnLocal: true,
                            transport, state);
                    }
                    break;
                }
                case "hotkey":
                {
                    if (testing || !allowControl()) return;
                    string combo = root.TryGetProperty("combo", out var cEl) ? cEl.GetString() ?? "" : "";
                    if (!string.IsNullOrWhiteSpace(combo))
                    {
                        string compact = combo.Replace(" ", "", StringComparison.Ordinal);
                        if (string.Equals(compact, "Ctrl+Alt+Del", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(compact, "Ctrl+Alt+Delete", StringComparison.OrdinalIgnoreCase))
                        {
                            if (!PrivilegedRemoteClient.TrySendCtrlAltDel())
                                transport.TryEnqueueControl(BuildUipiBlockedJson("service_required", "Ctrl+Alt+Del"));
                        }
                        else
                        {
                            DispatchInput(
                                () => PrivilegedRemoteClient.TrySendHotkey(combo),
                                () => PcControlService.SendHotkey(combo),
                                checkUipiOnLocal: true,
                                transport, state);
                        }
                    }
                    break;
                }
                case "send_sas":
                {
                    if (!allowControl()) return;
                    if (testing)
                    {
                        transport.TryEnqueueControl(BuildUipiBlockedJson("service_required", "Ctrl+Alt+Del"));
                        break;
                    }
                    if (!PrivilegedRemoteClient.TrySendCtrlAltDel())
                        transport.TryEnqueueControl(BuildUipiBlockedJson("service_required", "Ctrl+Alt+Del"));
                    break;
                }
                case "text_input":
                {
                    if (testing || !allowControl()) return;
                    string text = root.TryGetProperty("text", out var tEl) ? tEl.GetString() ?? "" : "";
                    bool enter = root.TryGetProperty("enter", out var eEl) && eEl.ValueKind == JsonValueKind.True;
                    if (text.Length > 0 || enter)
                    {
                        DispatchInput(
                            () => PrivilegedRemoteClient.TrySendUnicodeText(text, enter),
                            () => PcControlService.SendUnicodeText(text, enter),
                            checkUipiOnLocal: true,
                            transport, state);
                    }
                    break;
                }
                case "clipboard_push":
                {
                    if (testing || !allowControl()) return;
                    string text = root.TryGetProperty("text", out var tEl) && tEl.ValueKind == JsonValueKind.String ? tEl.GetString() ?? "" : "";
                    string imgB64 = root.TryGetProperty("imageBase64", out var iEl) && iEl.ValueKind == JsonValueKind.String ? iEl.GetString() ?? "" : "";
                    bool suppressHistory = !root.TryGetProperty("suppressHistory", out var shEl) || shEl.ValueKind != JsonValueKind.False;
                    string pasteAfter = root.TryGetProperty("pasteAfter", out var paEl) && paEl.ValueKind == JsonValueKind.String
                        ? (paEl.GetString() ?? "").Trim().ToLowerInvariant()
                        : "";
                    bool legacyAutoPaste = root.TryGetProperty("autoPaste", out var aEl) && aEl.ValueKind == JsonValueKind.True;

                    // Offload clipboard I/O & PNG decoding off the control receive loop so mouse/key/pong never stall.
                    _ = Task.Run(() =>
                    {
                        bool wrote = false;
                        if (!string.IsNullOrEmpty(text))
                        {
                            if (suppressHistory) PcControlService.ClipboardCaptureSuppressor?.Invoke(600);
                            wrote = PcControlService.WriteClipboardText(text, autoPaste: false);
                        }
                        else if (!string.IsNullOrEmpty(imgB64) && imgB64.Length <= 5_600_000)
                        {
                            try
                            {
                                byte[] png = Convert.FromBase64String(imgB64);
                                if (png.Length is > 0 and <= 4 * 1024 * 1024)
                                {
                                    if (suppressHistory) PcControlService.ClipboardCaptureSuppressor?.Invoke(600);
                                    wrote = PcControlService.WriteClipboardImage(png);
                                }
                            }
                            catch { }
                        }

                        if (wrote)
                        {
                            if (pasteAfter == "shift_insert")
                                PcControlService.PasteAfterClipboardWrite(shiftInsert: true);
                            else if (pasteAfter == "ctrl_v" || legacyAutoPaste)
                                PcControlService.PasteAfterClipboardWrite(shiftInsert: false);
                        }
                    });
                    break;
                }
                case "clipboard_pull":
                {
                    if (testing || !allowControl()) return;
                    _ = Task.Run(() =>
                    {
                        var (text, _, _) = PcControlService.ReadClipboard();
                        transport.TryEnqueueControl(RemoteDesktopFramePacket.WriteJson(w =>
                        {
                            w.WriteStartObject();
                            w.WriteString("type", "clipboard_data");
                            w.WriteString("text", text ?? "");
                            w.WriteEndObject();
                        }));
                    });
                    break;
                }
            }
        }
        catch { }
    }

    static void DispatchInput(
        Func<bool> privilegedFn,
        Func<bool> localFn,
        bool checkUipiOnLocal,
        IRemoteDesktopTransport transport,
        SessionState state)
    {
        if (privilegedFn()) return;
        bool ok = localFn();
        if (!ok || checkUipiOnLocal)
            MaybeNotifyUipiBlock(transport, state);
    }

    static void MaybeNotifyUipiBlock(IRemoteDesktopTransport transport, SessionState state)
    {
        long now = Environment.TickCount64;
        lock (state.Gate)
        {
            if (now - state.LastUipiWarnMs < 2000) return;
        }
        var block = PrivilegedRemoteProtocol.DetectForegroundUipiBlock();
        if (!block.Blocked) return;
        lock (state.Gate)
        {
            if (now - state.LastUipiWarnMs < 2000) return;
            state.LastUipiWarnMs = now;
        }
        transport.TryEnqueueControl(BuildUipiBlockedJson(block.Reason, block.ProcessName));
    }

    static string BuildUipiBlockedJson(string reason, string processName) =>
        RemoteDesktopFramePacket.WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteString("type", "uipi_blocked");
            w.WriteString("reason", reason);
            w.WriteString("processName", processName);
            w.WriteEndObject();
        });

    static DesktopMonitorInfo? GetActiveMonitor(SessionState state)
    {
        lock (state.Gate) return state.ActiveMonitor;
    }

    static DesktopStreamOptions BuildInitialOptions(IRemoteDesktopTransport transport)
    {
        if (transport.TransportKind == "wan_relay")
        {
            int cap = Math.Clamp(transport.MaxBitrateKbps ?? 3500, 800, 6000);
            return DesktopStreamOptions.FromQualityPreset(0, "balanced", fps: 30, bitrateKbps: Math.Min(cap, 3500), codec: "hevc", showCursor: false);
        }
        if (transport.TransportKind == "wan_direct")
        {
            return DesktopStreamOptions.FromQualityPreset(0, "ultra_eco", fps: 60, bitrateKbps: 10000, codec: "hevc", showCursor: false);
        }
        return DesktopStreamOptions.FromQualityPreset(0, "ultra", fps: 60, showCursor: false);
    }

    static bool TryCheckHevcSupport()
    {
        try { return DesktopStreamNative.DesktopSupportsHevc() != 0; }
        catch { return false; }
    }

    static string BuildHelloJson(string hostId, string hostName, string transportKind, DesktopMonitorInfo[] monitors, DesktopStreamOptions opts, bool supportsHevc, bool privilegedServiceActive) =>
        RemoteDesktopFramePacket.WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteString("type", "hello");
            w.WriteNumber("protocolVersion", RemoteDesktopFramePacket.Version);
            w.WriteString("hostId", hostId);
            w.WriteString("hostName", hostName);
            w.WriteString("transport", transportKind);
            w.WriteBoolean("privilegedServiceActive", privilegedServiceActive);
            w.WritePropertyName("capabilities");
            w.WriteStartObject();
            w.WritePropertyName("codecs");
            w.WriteStartArray();
            if (supportsHevc) w.WriteStringValue("hevc");
            w.WriteStringValue("h264");
            w.WriteStringValue("jpeg");
            w.WriteEndArray();
            w.WriteNumber("maxFps", 60);
            w.WriteBoolean("supportsMultiMonitor", true);
            w.WriteBoolean("supportsUnicodeInput", true);
            w.WriteBoolean("supportsCursor", true);
            w.WriteBoolean("supportsAudio", true);
            w.WriteBoolean("supportsSas", true);
            w.WriteEndObject();
            w.WritePropertyName("monitors");
            RemoteDesktopFramePacket.WriteMonitorArray(w, monitors);
            w.WriteNumber("activeMonitor", opts.MonitorIndex);
            w.WritePropertyName("config");
            w.WriteStartObject();
            w.WriteString("quality", opts.Quality);
            w.WriteNumber("fps", opts.Fps);
            w.WriteNumber("maxWidth", opts.MaxWidth);
            w.WriteNumber("maxHeight", opts.MaxHeight);
            w.WriteNumber("bitrateKbps", opts.BitrateKbps);
            w.WriteString("codec", opts.Codec);
            w.WriteBoolean("showCursor", opts.ShowCursor);
            w.WriteBoolean("audio", opts.Audio);
            w.WriteEndObject();
            w.WriteEndObject();
        });

    string BuildStreamStateJson(SessionState state, bool paused) =>
        RemoteDesktopFramePacket.WriteJson(w =>
        {
            DesktopMonitorInfo[] monitors;
            DesktopMonitorInfo? active;
            DesktopStreamOptions opts;
            DesktopVideoCodec codec;
            string encName;
            int outW, outH;
            bool privActive;
            lock (state.Gate)
            {
                monitors = state.Monitors;
                active = state.ActiveMonitor;
                opts = state.Options;
                codec = state.ActiveCodec;
                encName = state.EncoderName;
                outW = state.OutWidth;
                outH = state.OutHeight;
                privActive = state.PrivilegedCaptureActive;
            }
            w.WriteStartObject();
            w.WriteString("type", "stream_state");
            w.WriteBoolean("privilegedServiceActive", privActive);
            w.WriteNumber("monitorIndex", active?.Index ?? opts.MonitorIndex);
            w.WriteString("codec", codec switch
            {
                DesktopVideoCodec.Hevc => "hevc",
                DesktopVideoCodec.H264 => "h264",
                _ => "jpeg",
            });
            w.WriteString("encoderName", encName);
            w.WriteNumber("width", outW);
            w.WriteNumber("height", outH);
            w.WriteNumber("fps", opts.Fps);
            w.WriteNumber("bitrateKbps", opts.BitrateKbps);
            w.WriteString("quality", opts.Quality);
            w.WriteBoolean("showCursor", opts.ShowCursor);
            w.WriteBoolean("audio", opts.Audio);
            w.WriteBoolean("paused", paused);
            if (!testing && active != null &&
                PcControlService.TryGetNormalizedCursor(active.Left, active.Top, active.Width, active.Height, out var cx, out var cy))
            {
                w.WriteNumber("cursorX", cx);
                w.WriteNumber("cursorY", cy);
            }
            w.WritePropertyName("monitors");
            RemoteDesktopFramePacket.WriteMonitorArray(w, monitors);
            w.WriteEndObject();
        });

    static string BuildErrorJson(string code, string message) =>
        RemoteDesktopFramePacket.WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteString("type", "error");
            w.WriteString("code", code);
            w.WriteString("message", message);
            w.WriteEndObject();
        });

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        foreach (var kv in activeSessions)
        {
            try { kv.Value.Cancel(); } catch { }
        }
        activeSessions.Clear();
    }
}
