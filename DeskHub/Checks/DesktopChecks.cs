using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using DeskHub.Mobile;

static class DesktopChecks
{
    internal static async Task Run(Action<bool, string> assert)
    {
        // 1. Binary 20-byte packet round-trip & malformed rejection
        RunWanChecks(assert);
        RunPrivilegedServiceChecks(assert);
        byte[] samplePayload = [0, 0, 0, 1, 0x67, 0x42, 0x00, 0x1F, 0, 0, 0, 1, 0x68, 0xCE, 0x38, 0x80];
        var wire = RemoteDesktopFramePacket.Encode(
            DesktopVideoCodec.H264,
            DesktopFrameFlags.KeyFrame | DesktopFrameFlags.Config,
            monitorIndex: 1,
            sequence: 42,
            timestampMs: 98765,
            width: 1920,
            height: 1080,
            samplePayload);
        assert(wire.Length == 20 + samplePayload.Length, "Desktop packet exact header+payload size");
        assert(RemoteDesktopFramePacket.TryDecodeHeader(
            wire, out var codec, out var flags, out var monIdx, out var seq, out var ts, out var w, out var h, out var len)
            && codec == DesktopVideoCodec.H264
            && flags == (DesktopFrameFlags.KeyFrame | DesktopFrameFlags.Config)
            && monIdx == 1 && seq == 42 && ts == 98765 && w == 1920 && h == 1080 && len == samplePayload.Length,
            "Desktop packet header round-trip");
        wire[0] = 2;
        assert(!RemoteDesktopFramePacket.TryDecodeHeader(wire, out _, out _, out _, out _, out _, out _, out _, out _),
            "Reject unsupported protocol version");
        wire[0] = 1;
        assert(!RemoteDesktopFramePacket.TryDecodeHeader(wire.AsSpan(0, wire.Length - 1), out _, out _, out _, out _, out _, out _, out _, out _),
            "Reject truncated desktop packet");

        // Verify 2K eco preset & HEVC codec option round-trip
        var ecoOpts = DesktopStreamOptions.FromQualityPreset(0, "ultra_eco", codec: "hevc");
        assert(ecoOpts.MaxWidth == 2560 && ecoOpts.MaxHeight == 1440 && ecoOpts.BitrateKbps == 10000 && ecoOpts.Codec == "hevc",
            "2K eco preset uses native 2560x1440 @ 10Mbps and accepts HEVC codec");

        var hevcWire = RemoteDesktopFramePacket.Encode(
            DesktopVideoCodec.Hevc,
            DesktopFrameFlags.KeyFrame | DesktopFrameFlags.Config,
            0, 7, 1234, 2560, 1440, samplePayload);
        assert(RemoteDesktopFramePacket.TryDecodeHeader(
            hevcWire, out var hCodec, out _, out _, out _, out _, out _, out _, out _)
            && hCodec == DesktopVideoCodec.Hevc,
            "Desktop packet round-trips HEVC codec id (5)");

        // Verify IMA-ADPCM audio packet round-trip + native WASAPI/WinMM audio handles
        var audioPayload = new byte[967];
        audioPayload[0] = 0x10;
        audioPayload[1] = 0x02;
        audioPayload[4] = 0xF0;
        audioPayload[5] = 0xFD;
        var audioWire = RemoteDesktopFramePacket.Encode(
            DesktopVideoCodec.AudioAdpcm,
            DesktopFrameFlags.None,
            0, 11, 2000, 48000, 2, audioPayload);
        assert(RemoteDesktopFramePacket.TryDecodeHeader(
            audioWire, out var aCodec, out _, out _, out var aSeq, out _, out var aRate, out var aCh, out var aLen)
            && aCodec == DesktopVideoCodec.AudioAdpcm
            && aSeq == 11 && aRate == 48000 && aCh == 2 && aLen == 967,
            "Desktop packet round-trips AudioAdpcm codec id (6) with 48kHz stereo metadata");

        nint audioCap = DesktopStreamNative.DesktopAudioCaptureCreate();
        assert(audioCap != 0, "Create native WASAPI loopback audio capture handle");
        if (audioCap != 0)
        {
            var capOut = new byte[2048];
            int capBytes = DesktopStreamNative.DesktopAudioCaptureRead(audioCap, 40, capOut, capOut.Length, out int capRate, out int capCh);
            assert(capBytes >= 0 && capRate == 48000 && capCh == 2, $"Native audio capture read succeeds (bytes={capBytes}, rate={capRate}, ch={capCh})");
            DesktopStreamNative.DesktopAudioCaptureDestroy(audioCap);
        }

        nint audioPlay = DesktopStreamNative.DesktopAudioPlayerCreate();
        assert(audioPlay != 0, "Create native WinMM desktop audio player handle");
        if (audioPlay != 0)
        {
            DesktopStreamNative.DesktopAudioPlayerPush(
                audioPlay, (int)DesktopVideoCodec.AudioAdpcm, 48000, 2, audioPayload, audioPayload.Length);
            DesktopStreamNative.DesktopAudioPlayerClear(audioPlay);
            DesktopStreamNative.DesktopAudioPlayerDestroy(audioPlay);
        }

        // 2. Virtual key mapping for full PC keyboard
        foreach (var k in new[] { "Ctrl", "Shift", "Alt", "Win", "Esc", "Tab", "Enter", "Backspace", "Delete", "Home", "End", "PgUp", "PgDn", "PrtSc", "F1", "F12", "Left", "Up", "Right", "Down", "`", "-", "=", "[", "]", "\\", ";", "'", ",", ".", "/", "A", "Z", "0", "9" })
        {
            assert(PcControlService.ResolveVirtualKey(k) != 0, $"VK mapping for {k}");
        }

        // 3. Live native DXGI monitor enumeration + Media Foundation H.264 + WIC JPEG capture
        using var liveSvc = new RemoteDesktopService(testing: false);
        var monitors = liveSvc.GetMonitors();
        Console.WriteLine($"Enumerated {monitors.Length} monitor(s):");
        foreach (var m in monitors)
        {
            Console.WriteLine($"  [{m.Index}] {m.DisplayLabel} {m.Width}x{m.Height}@{m.RefreshHz}Hz ({m.Left},{m.Top}) {m.FriendlyName}");
        }
        assert(monitors.Length >= 1 && monitors[0].Width > 0 && monitors[0].Height > 0, "Enumerate real Windows display monitors");

        nint native = DesktopStreamNative.DesktopSessionCreate();
        assert(native != 0, "Create native desktop capture session");
        try
        {
            var buf = new byte[4 * 1024 * 1024];

            // Test H.264 hardware/software encoder path at native 2K ultra clarity
            int cfgRc = DesktopStreamNative.DesktopSessionConfigure(
                native, 0, 2560, 1440, 60, 16000, preferH264: 1, showCursor: 1, out var h264Info);
            assert(cfgRc == 1 && h264Info.OutWidth > 0 && h264Info.OutHeight > 0,
                $"Configure desktop stream ({h264Info.EncoderName}, {h264Info.OutWidth}x{h264Info.OutHeight}, codec={h264Info.Codec})");

            int h264Got = 0;
            DesktopStreamNative.DesktopFrameMetaNative h264Meta = default;
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < 15 && h264Got <= 0; i++)
            {
                if (i > 0) DesktopStreamNative.DesktopSessionRequestKeyFrame(native);
                h264Got = DesktopStreamNative.DesktopSessionCapture(native, 100, buf, buf.Length, out h264Meta);
            }
            sw.Stop();
            Console.WriteLine($"H.264/Primary capture: rc={h264Got} codec={h264Meta.Codec} size={h264Meta.Size}B flags=0x{h264Meta.Flags:X} in {sw.ElapsedMilliseconds}ms");
            assert(h264Got == 1 && h264Meta.Size > 32, "Capture & encode primary stream frame");
            if (h264Meta.Codec == 1)
            {
                bool hasStartCode = (buf[0] == 0 && buf[1] == 0 && ((buf[2] == 0 && buf[3] == 1) || buf[2] == 1));
                assert(hasStartCode && (h264Meta.Flags & 1) != 0, "H.264 keyframe has valid Annex-B start code & IDR flag");

                // Steady-state multi-frame + forced IDR check
                int steadyFrames = 0;
                int forcedIdrCount = 0;
                var steadySw = Stopwatch.StartNew();
                for (int f = 0; f < 6; f++)
                {
                    if (f == 3) DesktopStreamNative.DesktopSessionRequestKeyFrame(native);
                    int r = DesktopStreamNative.DesktopSessionCapture(native, 50, buf, buf.Length, out var fm);
                    if (r == 1 && fm.Size > 0)
                    {
                        steadyFrames++;
                        if (f >= 3 && (fm.Flags & 1) != 0) forcedIdrCount++;
                    }
                }
                steadySw.Stop();
                Console.WriteLine($"Steady-state H.264: {steadyFrames} frames (forcedIdr={forcedIdrCount}) in {steadySw.ElapsedMilliseconds}ms");
                assert(forcedIdrCount >= 1, "Mid-stream forced IDR keyframe recovers cleanly");
            }

            // Switch to second monitor if available
            if (monitors.Length > 1)
            {
                int mon2Rc = DesktopStreamNative.DesktopSessionConfigure(
                    native, 1, 1920, 1080, 60, 5000, preferH264: 1, showCursor: 1, out var mon2Info);
                assert(mon2Rc == 1 && mon2Info.MonitorIndex == 1 && mon2Info.OutWidth > 0,
                    $"Switch live capture to monitor 2 ({mon2Info.EncoderName}, {mon2Info.OutWidth}x{mon2Info.OutHeight})");
                int mon2Got = 0;
                DesktopStreamNative.DesktopFrameMetaNative mon2Meta = default;
                for (int i = 0; i < 15 && mon2Got <= 0; i++)
                {
                    DesktopStreamNative.DesktopSessionRequestKeyFrame(native);
                    mon2Got = DesktopStreamNative.DesktopSessionCapture(native, 100, buf, buf.Length, out mon2Meta);
                }
                assert(mon2Got == 1 && mon2Meta.Size > 32, $"Capture frame from monitor 2 ({mon2Meta.Size}B)");
            }

            // Test HEVC hardware probe + codecPref=2 (uses HEVC if GPU supports it, else gracefully falls back to H.264)
            int hevcAvail = DesktopStreamNative.DesktopSupportsHevc();
            Console.WriteLine($"Hardware HEVC MFT detected: {hevcAvail != 0}");
            int hevcCfg = DesktopStreamNative.DesktopSessionConfigure(
                native, 0, 2560, 1440, 60, 10000, preferH264: 2, showCursor: 1, out var hevcInfo);
            assert(hevcCfg == 1 && (hevcInfo.Codec == 5 || hevcInfo.Codec == 1),
                $"Configure 2K eco + HEVC pref ({hevcInfo.EncoderName}, {hevcInfo.OutWidth}x{hevcInfo.OutHeight}, codec={hevcInfo.Codec})");
            int hevcGot = 0;
            DesktopStreamNative.DesktopFrameMetaNative hevcMeta = default;
            for (int i = 0; i < 15 && hevcGot <= 0; i++)
            {
                DesktopStreamNative.DesktopSessionRequestKeyFrame(native);
                hevcGot = DesktopStreamNative.DesktopSessionCapture(native, 100, buf, buf.Length, out hevcMeta);
            }
            Console.WriteLine($"2K eco / HEVC-pref capture: rc={hevcGot} codec={hevcMeta.Codec} size={hevcMeta.Size}B flags=0x{hevcMeta.Flags:X}");
            assert(hevcGot == 1 && hevcMeta.Size > 32 && (hevcMeta.Flags & 1) != 0,
                "Capture keyframe under 2K eco + HEVC pref");
            if (hevcMeta.Codec == 5)
            {
                int hevcSteady = 0;
                int hevcForcedIdr = 0;
                int hevcConfigOnIdr = 0;
                for (int f = 0; f < 6; f++)
                {
                    if (f == 3) DesktopStreamNative.DesktopSessionRequestKeyFrame(native);
                    int r = DesktopStreamNative.DesktopSessionCapture(native, 50, buf, buf.Length, out var fm);
                    if (r == 1 && fm.Size > 0)
                    {
                        hevcSteady++;
                        if (f >= 3 && (fm.Flags & 1) != 0)
                        {
                            hevcForcedIdr++;
                            if ((fm.Flags & 2) != 0) hevcConfigOnIdr++;
                        }
                    }
                }
                Console.WriteLine($"Steady-state HEVC: {hevcSteady} frames (forcedIdr={hevcForcedIdr}, configOnIdr={hevcConfigOnIdr})");
                assert(hevcForcedIdr >= 1 && hevcConfigOnIdr >= 1,
                    "Mid-stream HEVC forced IDR carries VPS/SPS/PPS config flag");
            }

            // Test WAN Relay constrained bitrate path (4500 kbps -> PeakConstrainedVBR) on both H.264 & HEVC
            int wanCfg = DesktopStreamNative.DesktopSessionConfigure(
                native, 0, 1920, 1080, 30, 4500, preferH264: 2, showCursor: 1, out var wanInfo);
            assert(wanCfg == 1 && (wanInfo.Codec == 5 || wanInfo.Codec == 1),
                $"Configure WAN Relay 4500kbps stream ({wanInfo.EncoderName}, {wanInfo.OutWidth}x{wanInfo.OutHeight}, codec={wanInfo.Codec})");
            int wanGot = 0;
            DesktopStreamNative.DesktopFrameMetaNative wanMeta = default;
            for (int i = 0; i < 15 && wanGot <= 0; i++)
            {
                DesktopStreamNative.DesktopSessionRequestKeyFrame(native);
                wanGot = DesktopStreamNative.DesktopSessionCapture(native, 100, buf, buf.Length, out wanMeta);
            }
            Console.WriteLine($"WAN Relay 4500kbps capture: rc={wanGot} codec={wanMeta.Codec} size={wanMeta.Size}B flags=0x{wanMeta.Flags:X}");
            assert(wanGot == 1 && wanMeta.Size > 15000 && (wanMeta.Flags & 1) != 0,
                "WAN Relay PeakConstrainedVBR produces crisp uncrushed IDR keyframe");

            // Test JPEG fallback path explicitly
            int jpegCfg = DesktopStreamNative.DesktopSessionConfigure(
                native, 0, 1280, 720, 30, 3500, preferH264: 0, showCursor: 1, out var jpegInfo);
            assert(jpegCfg == 1 && jpegInfo.Codec == 2, $"Configure JPEG fallback ({jpegInfo.EncoderName})");
            int jpegGot = 0;
            DesktopStreamNative.DesktopFrameMetaNative jpegMeta = default;
            for (int i = 0; i < 10 && jpegGot <= 0; i++)
            {
                DesktopStreamNative.DesktopSessionRequestKeyFrame(native);
                jpegGot = DesktopStreamNative.DesktopSessionCapture(native, 100, buf, buf.Length, out jpegMeta);
            }
            Console.WriteLine($"JPEG fallback capture: rc={jpegGot} size={jpegMeta.Size}B");
            // A solid-black 1280x720 DXGI uninitialized frame compresses to ~15KB; real desktop content is >25KB.
            assert(jpegGot == 1 && jpegMeta.Size > 25000 && buf[0] == 0xFF && buf[1] == 0xD8,
                "Capture & encode non-black valid WIC JPEG first frame (no DXGI LastPresentTime==0 black frame)");
        }
        finally
        {
            DesktopStreamNative.DesktopSessionDestroy(native);
        }

        // 4. Transport-agnostic session test (simulating LAN or WAN transport)
        using var testSvc = new RemoteDesktopService(testing: true);
        var fakeTransport = new FakeTransport();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var sessionTask = testSvc.RunSessionAsync(fakeTransport, () => true, "host-1", "TEST-PC", cts.Token);

        // Wait for hello & first frame
        var deadline = Stopwatch.StartNew();
        while (deadline.ElapsedMilliseconds < 2000 && (fakeTransport.ControlsSent.Count < 2 || fakeTransport.VideosSent.Count < 1))
        {
            await Task.Delay(20);
        }
        assert(fakeTransport.ControlsSent.Any(j => j.Contains("\"type\":\"hello\"") && j.Contains("\"supportsAudio\":true") && j.Contains("\"supportsSas\":true")), "Session sends hello with capabilities, supportsAudio, supportsSas & monitors");
        assert(fakeTransport.ControlsSent.Any(j => j.Contains("\"type\":\"stream_state\"") && j.Contains("\"privilegedServiceActive\":")), "Session sends stream_state with privilegedServiceActive");
        assert(fakeTransport.VideosSent.Count >= 1, "Session emits framed video packets");

        // Send ping + pause + configure (including audio toggle) + send_sas through transport
        fakeTransport.EnqueueIncoming("""{"type":"ping","ts":123456}""");
        fakeTransport.EnqueueIncoming("""{"type":"configure","monitorIndex":1,"quality":"ultra","fps":30,"audio":true}""");
        fakeTransport.EnqueueIncoming("""{"type":"pause","paused":true}""");
        fakeTransport.EnqueueIncoming("""{"type":"send_sas"}""");
        await Task.Delay(180);
        assert(fakeTransport.ControlsSent.Any(j => j.Contains("\"type\":\"pong\"") && j.Contains("123456")), "Session responds to ping with pong");
        assert(fakeTransport.ControlsSent.Any(j => j.Contains("\"audio\":true")), "Session honors audio enable in configure");
        assert(fakeTransport.ControlsSent.Any(j => j.Contains("\"paused\":true")), "Session honors pause command");
        assert(fakeTransport.ControlsSent.Any(j => j.Contains("\"type\":\"uipi_blocked\"") && j.Contains("\"service_required\"")), "Session reports service_required when send_sas requested without privileged service");

        fakeTransport.CloseIncoming();
        await sessionTask.WaitAsync(TimeSpan.FromSeconds(3));
        assert(testSvc.ActiveSessionCount == 0, "Session cleans up cleanly after transport close");

        // 5. FIFO video queue preserves P-frame chains (never overwrites intermediate deltas) & resets cleanly on IDR
        await RunVideoQueueChecksAsync(assert);
    }

    static async Task RunVideoQueueChecksAsync(Action<bool, string> assert)
    {
        var ws = new RecordingWebSocket();
        await using var transport = new WebSocketDesktopTransport(
            "q-test", "lan_ws", "dev-q", "QueuePhone", "127.0.0.1", ws);

        // Enqueue 4 deltas: all accepted in FIFO order; 5th delta rejected without overwriting older P-frames
        assert(transport.TryEnqueueVideo([1], isKeyFrame: false), "Video queue accepts delta #1");
        assert(transport.TryEnqueueVideo([2], isKeyFrame: false), "Video queue accepts delta #2");
        assert(transport.TryEnqueueVideo([3], isKeyFrame: false), "Video queue accepts delta #3");
        assert(transport.TryEnqueueVideo([4], isKeyFrame: false), "Video queue accepts delta #4");
        assert(transport.PendingVideoCount == 4, "PendingVideoCount tracks exact FIFO depth");
        assert(!transport.TryEnqueueVideo([5], isKeyFrame: false), "Video queue rejects 5th delta instead of dropping P1");
        assert(transport.PendingVideoCount == 4, "Queue depth stays 4 after overflow rejection");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        transport.StartSendLoop(cts.Token);
        var waitSw = Stopwatch.StartNew();
        while (waitSw.ElapsedMilliseconds < 1500 && ws.SentBinaryCount < 4) await Task.Delay(10);
        var fifoOrder = ws.SnapshotFirstBytes();
        assert(fifoOrder.SequenceEqual(new byte[] { 1, 2, 3, 4 }),
            $"Video FIFO order preserved intact ({string.Join(",", fifoOrder)})");

        // A fresh IDR keyframe supersedes stale queued deltas cleanly
        var ws2 = new RecordingWebSocket();
        await using var transport2 = new WebSocketDesktopTransport(
            "q-test-idr", "lan_ws", "dev-q", "QueuePhone", "127.0.0.1", ws2);
        assert(transport2.TryEnqueueVideo([10], isKeyFrame: false), "Enqueue stale delta #10");
        assert(transport2.TryEnqueueVideo([11], isKeyFrame: false), "Enqueue stale delta #11");
        assert(transport2.TryEnqueueVideo([99], isKeyFrame: true), "Fresh IDR supersedes queued deltas");
        assert(transport2.PendingVideoCount == 1, "Queue contains only fresh IDR");
        transport2.StartSendLoop(cts.Token);
        waitSw.Restart();
        while (waitSw.ElapsedMilliseconds < 1500 && ws2.SentBinaryCount < 1) await Task.Delay(10);
        await Task.Delay(30);
        var idrOnly = ws2.SnapshotFirstBytes();
        assert(idrOnly.SequenceEqual(new byte[] { 99 }), "IDR queue replacement sends only clean IDR");
    }

    sealed class RecordingWebSocket : WebSocket
    {
        readonly List<byte[]> sentBinary = [];
        WebSocketState state = WebSocketState.Open;

        public int SentBinaryCount { get { lock (sentBinary) return sentBinary.Count; } }
        public byte[] SnapshotFirstBytes() { lock (sentBinary) return sentBinary.Select(b => b[0]).ToArray(); }

        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => state;
        public override string? SubProtocol => null;
        public override void Abort() => state = WebSocketState.Aborted;
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            state = WebSocketState.Closed;
            return Task.CompletedTask;
        }
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            state = WebSocketState.CloseSent;
            return Task.CompletedTask;
        }
        public override void Dispose() => state = WebSocketState.Closed;
        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken) =>
            Task.FromResult(new WebSocketReceiveResult(0, WebSocketMessageType.Close, true));
        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            if (messageType == WebSocketMessageType.Binary)
            {
                lock (sentBinary) sentBinary.Add(buffer.ToArray());
            }
            return Task.CompletedTask;
        }
    }

    sealed class FakeTransport : IRemoteDesktopTransport
    {
        readonly System.Threading.Channels.Channel<string> incoming = System.Threading.Channels.Channel.CreateUnbounded<string>();
        internal readonly List<string> ControlsSent = [];
        internal readonly List<byte[]> VideosSent = [];
        internal readonly List<byte[]> AudiosSent = [];
        bool open = true;

        public string TransportId => "fake-1";
        public string TransportKind => "wan_relay"; // validates WAN transport kind propagation
        public string DeviceId => "dev-1";
        public string DeviceName => "TestPhone";
        public string RemoteAddress => "127.0.0.1";
        public bool IsOpen => open;

        public void EnqueueIncoming(string json) => incoming.Writer.TryWrite(json);
        public void CloseIncoming() => incoming.Writer.TryComplete();
        public void StartSendLoop(CancellationToken ct) { }

        public bool TryEnqueueControl(string json)
        {
            lock (ControlsSent) ControlsSent.Add(json);
            return true;
        }

        public bool TryEnqueueVideo(byte[] packet, bool isKeyFrame)
        {
            lock (VideosSent) VideosSent.Add(packet);
            return true;
        }

        public bool TryEnqueueAudio(byte[] packet)
        {
            lock (AudiosSent) AudiosSent.Add(packet);
            return true;
        }

        public async Task<string?> ReceiveControlAsync(CancellationToken ct)
        {
            if (await incoming.Reader.WaitToReadAsync(ct) && incoming.Reader.TryRead(out var msg))
                return msg;
            return null;
        }

        public ValueTask DisposeAsync()
        {
            open = false;
            return ValueTask.CompletedTask;
        }
    }

    internal static void RunWanChecks(Action<bool, string> assert)
    {
        // 1. RFC 7748 Section 6.1 X25519 official test vectors
        var alicePriv = Convert.FromHexString("77076d0a7318a57d3c16c17251b26645df4c2f87ebc0992ab177fba51db92c2a");
        var bobPriv = Convert.FromHexString("5dab087e624a8a4b79e17f8b83800ee66f3bb1292618b6fd1c2f8b27ff88e0eb");
        var alicePub = WanCrypto.X25519PublicFromPrivate(alicePriv);
        var bobPub = WanCrypto.X25519PublicFromPrivate(bobPriv);
        assert(Convert.ToHexString(alicePub).Equals("8520f0098930a754748b7ddcb43ef75a0dbf3a0d26381af4eba4a98eaa9b4e6a", StringComparison.OrdinalIgnoreCase),
            "RFC 7748 X25519 Alice public key");
        assert(Convert.ToHexString(bobPub).Equals("de9edb7d7b7dc1b4d35b61c2ece435373f8343c85b78674dadfc7e146f882b4f", StringComparison.OrdinalIgnoreCase),
            "RFC 7748 X25519 Bob public key");
        var s1 = WanCrypto.X25519(alicePriv, bobPub);
        var s2 = WanCrypto.X25519(bobPriv, alicePub);
        assert(Convert.ToHexString(s1).Equals("4a5d9d5ba4ce2de1728e3bf480350f25e07e21c947d19e3376f09b3c1e161742", StringComparison.OrdinalIgnoreCase) && s1.SequenceEqual(s2),
            "RFC 7748 X25519 shared secret");

        // 2. RFC 8439 Section 2.8.2 ChaCha20-Poly1305 AEAD official test vector
        var key = Convert.FromHexString("808182838485868788898a8b8c8d8e8f909192939495969798999a9b9c9d9e9f");
        var nonce = Convert.FromHexString("070000004041424344454647");
        var aad = Convert.FromHexString("50515253c0c1c2c3c4c5c6c7");
        var pt = Encoding.UTF8.GetBytes("Ladies and Gentlemen of the class of '99: If I could offer you only one tip for the future, sunscreen would be it.");
        const string expectedSealed =
            "d31a8d34648e60db7b86afbc53ef7ec2a4aded51296e08fea9e2b5a736ee62d6" +
            "3dbea45e8ca9671282fafb69da92728b1a71de0a9e060b2905d6a5b67ecd3b36" +
            "92ddbd7f2d778b8c9803aee328091b58fab324e4fad675945585808b4831d7bc" +
            "3ff4def08e4b7a9de576d26586cec64b6116" +
            "1ae10b594f09e26a7e902ecbd0600691";
        var sealedBytes = WanCrypto.Encrypt(key, nonce, pt, aad);
        assert(Convert.ToHexString(sealedBytes).Equals(expectedSealed, StringComparison.OrdinalIgnoreCase),
            "RFC 8439 ChaCha20-Poly1305 ciphertext + Poly1305 tag");
        assert(WanCrypto.TryDecrypt(key, nonce, sealedBytes, aad, out var dec) && dec.SequenceEqual(pt),
            "RFC 8439 ChaCha20-Poly1305 decrypt round-trip");
        var tampered = sealedBytes.ToArray();
        tampered[^1] ^= 0x01;
        assert(!WanCrypto.TryDecrypt(key, nonce, tampered, aad, out _),
            "ChaCha20-Poly1305 rejects tampered tag");

        // 3. Session key derivation & UDP / Relay E2EE round-trip (matches Dart wan_transport_test.dart)
        var hostNonce = Convert.FromHexString("0102030405060708090a0b0c0d0e0f10");
        var clientNonce = Convert.FromHexString("1112131415161718191a1b1c1d1e1f20");
        var hostKeys = WanCrypto.DeriveSessionKeys(alicePriv, bobPub, "pair_token_secret_123456", hostNonce, clientNonce, "sess_deadbeef00112233");
        var clientKeys = WanCrypto.DeriveSessionKeys(bobPriv, alicePub, "pair_token_secret_123456", hostNonce, clientNonce, "sess_deadbeef00112233");
        assert(hostKeys.HostToClientKey.SequenceEqual(clientKeys.HostToClientKey) && hostKeys.SessionTag == clientKeys.SessionTag,
            "HKDF-SHA256 X25519+pairToken session key agreement");
        Console.WriteLine($"  Cross-lang sessionTag=0x{hostKeys.SessionTag:X8} h2c[0..3]={Convert.ToHexString(hostKeys.HostToClientKey[..4])}");

        var env = WanProtocol.EncodeRelayEnvelope(hostKeys.SessionTag, WanProtocol.RelayChannelControl, 9, WanProtocol.DirHostToClient, hostKeys.HostToClientKey, Encoding.UTF8.GetBytes("""{"type":"pong"}"""));
        assert(WanProtocol.TryDecodeRelayEnvelope(env, clientKeys.SessionTag, WanProtocol.DirHostToClient, clientKeys.HostToClientKey, out var ch, out var envPlain)
            && ch == WanProtocol.RelayChannelControl && Encoding.UTF8.GetString(envPlain) == """{"type":"pong"}""",
            "Relay E2EE envelope round-trip");

        // 4. UDP video sharding + XOR FEC single-shard loss recovery per stripe
        var frame = new byte[10240];
        for (int i = 0; i < frame.Length; i++) frame[i] = (byte)((i * 31 + 17) & 0xFF);
        var shards = WanProtocol.SplitVideoFrameWithFec(100, isKeyFrame: true, frame);
        var dataShards = shards.Where(s => s.Type == WanUdpPacketType.VideoShard).ToList();
        var fecShards = shards.Where(s => s.Type == WanUdpPacketType.VideoFec).ToList();
        assert(dataShards.Count == 9 && fecShards.Count == 2, "Video sharding generates 9 data + 2 XOR FEC shards for 10KB frame");
        var asm = new WanVideoFrameAssembler();
        byte[]? recovered = null;
        for (int i = 0; i < dataShards.Count; i++)
        {
            if (i == 2 || i == 8) continue; // drop 1 shard from each stripe!
            var r = asm.AddPacket(dataShards[i].Type, dataShards[i].Payload, out _);
            assert(r == null, $"Incomplete frame before FEC parity (shard {i})");
        }
        foreach (var f in fecShards)
        {
            var r = asm.AddPacket(f.Type, f.Payload, out _);
            if (r != null) recovered = r;
        }
        assert(recovered != null && recovered.SequenceEqual(frame), "XOR FEC recovers 2 lost shards across 2 stripes bit-for-bit");

        // 5. STUN Binding Response parsing
        var stunReq = WanProtocol.BuildStunBindingRequest(out var txId);
        var stunResp = new byte[32];
        stunResp[0] = 0x01; stunResp[1] = 0x01;
        stunResp[2] = 0x00; stunResp[3] = 0x0C;
        stunResp[4] = 0x21; stunResp[5] = 0x12; stunResp[6] = 0xA4; stunResp[7] = 0x42;
        Buffer.BlockCopy(txId, 0, stunResp, 8, 12);
        stunResp[20] = 0x00; stunResp[21] = 0x20;
        stunResp[22] = 0x00; stunResp[23] = 0x08;
        stunResp[25] = 0x01;
        ushort xPort = (ushort)(45678 ^ 0x2112);
        stunResp[26] = (byte)(xPort >> 8); stunResp[27] = (byte)(xPort & 0xFF);
        uint xIp = 0xCB007112u ^ 0x2112A442u;
        stunResp[28] = (byte)(xIp >> 24); stunResp[29] = (byte)(xIp >> 16); stunResp[30] = (byte)(xIp >> 8); stunResp[31] = (byte)(xIp & 0xFF);
        assert(WanProtocol.TryParseStunBindingResponse(stunResp, txId, out var mapped)
            && mapped != null && mapped.Address.Equals(IPAddress.Parse("203.0.113.18")) && mapped.Port == 45678,
            "STUN XOR-MAPPED-ADDRESS IPv4 decoding");

        // 6. E2EE cloud file chunk framing round-trip (matches Dart WanProtocol.encodeFileChunk)
        var chunkPayload = new byte[] { 0x10, 0x20, 0x30, 0x40, 0x55 };
        var encodedChunk = WanProtocol.EncodeFileChunk("cd42", 7, chunkPayload);
        assert(WanProtocol.TryDecodeFileChunk(encodedChunk, out var decTxId, out var decSeq, out var decData)
            && decTxId == "cd42" && decSeq == 7 && decData.SequenceEqual(chunkPayload),
            "Cloud file chunk binary framing round-trip");
        assert(!WanProtocol.TryDecodeFileChunk(new byte[] { 0x05, 0x61 }, out _, out _, out _),
            "Cloud file chunk rejects truncated header");
    }

    static void RunPrivilegedServiceChecks(Action<bool, string> assert)
    {
        // 1. Strict owner-SID validation & SDDL generation (rejects SDDL injection!)
        assert(PrivilegedRemoteProtocol.IsValidSid("S-1-5-21-123456789-987654321-111111-1001"), "Valid Windows user SID accepted");
        assert(!PrivilegedRemoteProtocol.IsValidSid("S-1-5-21-1001)(A;;GA;;;WD"), "Injected SDDL string rejected");
        assert(!PrivilegedRemoteProtocol.IsValidSid(""), "Empty SID rejected");

        string sddlWithOwner = PrivilegedRemoteProtocol.BuildPipeSddl("S-1-5-21-1-2-3-1001");
        assert(sddlWithOwner == "D:(A;;GA;;;SY)(A;;GA;;;BA)(A;;GRGW;;;S-1-5-21-1-2-3-1001)", "Pipe SDDL grants SYSTEM/Admin/Owner only");
        string sddlFallback = PrivilegedRemoteProtocol.BuildPipeSddl("invalid)(sid");
        assert(sddlFallback == "D:(A;;GA;;;SY)(A;;GA;;;BA)", "Invalid SID falls back to SYSTEM/Admin only SDDL");

        // 2. Binary Named Pipe frame round-trip
        using var ms = new MemoryStream();
        byte[] sample = [1, 2, 3, 4, 0xAA, 0xBB, 0xCC];
        PrivilegedRemoteProtocol.WriteFrame(ms, (byte)CapturePipeOp.Configure, sample);
        PrivilegedRemoteProtocol.WriteFrame(ms, (byte)InputPipeOp.SendCtrlAltDel, []);
        ms.Position = 0;
        byte[] readBuf = new byte[4]; // intentionally smaller to verify auto-grow
        assert(PrivilegedRemoteProtocol.TryReadFrame(ms, ref readBuf, 1024, out byte op1, out int len1)
            && op1 == (byte)CapturePipeOp.Configure && len1 == sample.Length && readBuf.AsSpan(0, len1).SequenceEqual(sample),
            "Privileged pipe frame round-trip with payload & buffer auto-grow");
        assert(PrivilegedRemoteProtocol.TryReadFrame(ms, ref readBuf, 1024, out byte op2, out int len2)
            && op2 == (byte)InputPipeOp.SendCtrlAltDel && len2 == 0,
            "Privileged pipe empty-payload frame round-trip");

        // 3. Native C++ cross-desktop state export & foreground UIPI detection smoke test
        int deskRc = DesktopStreamNative.DesktopGetInputDesktopState(out int isSec);
        assert(deskRc >= 0 && (isSec == 0 || isSec == 1), $"Native DesktopGetInputDesktopState succeeds (rc={deskRc}, isSecure={isSec})");
        var uipi = PrivilegedRemoteProtocol.DetectForegroundUipiBlock();
        Console.WriteLine($"Current foreground UIPI probe: blocked={uipi.Blocked}, reason='{uipi.Reason}', proc='{uipi.ProcessName}'");
        string? curSid = PrivilegedRemoteProtocol.GetCurrentUserSid();
        assert(PrivilegedRemoteProtocol.IsValidSid(curSid), $"Current user SID resolved ({curSid})");
    }
}
