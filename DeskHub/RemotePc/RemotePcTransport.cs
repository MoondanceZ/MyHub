using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using DeskHub.Mobile;

namespace DeskHub.RemotePc;

internal sealed record DecodedVideoFrame(
    DesktopVideoCodec Codec,
    DesktopFrameFlags Flags,
    byte MonitorIndex,
    uint Sequence,
    uint TimestampMs,
    ushort Width,
    ushort Height,
    byte[] Payload);

/// <summary>
/// PC-to-PC 3-tier adaptive remote desktop client transport:
///   1) LAN WebSocket direct (ws://ip:port/ws/desktop)
///   2) WAN UDP P2P direct (CloudHub signaling + X25519/HMAC mutual auth + STUN + 2.5s punch + XOR FEC + ARQ)
///   3) WAN CloudHub E2EE Relay fallback (ChaCha20-Poly1305 over CloudHub session WS)
/// Shares exact wire format with DeskHub Host & MobileHub Dart client.
/// </summary>
internal sealed class AdaptivePcDesktopClient : IAsyncDisposable
{
    const int CtrlFragMax = 1040;
    const int UdpIdleTimeoutMs = 12_000;

    static readonly HttpClient SharedHttp = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(8)
    };

    readonly RemotePcEndpoint endpoint;
    readonly CancellationTokenSource lifetimeCts = new();

    ClientWebSocket? ws;
    readonly SemaphoreSlim wsSendLock = new(1, 1);
    readonly Channel<(string Json, bool Reliable)> ctrlOutbox =
        Channel.CreateBounded<(string, bool)>(new BoundedChannelOptions(128)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.DropOldest,
        });
    readonly SemaphoreSlim ctrlSendSignal = new(0, int.MaxValue);
    string? latestMouseMoveJson;
    Task? ctrlSendTask;

    WanSessionKeys? wanKeys;
    UdpClient? udp;
    IPEndPoint? peerEndPoint;
    readonly object peerGate = new();
    long sendNonce;
    int nextCtrlSeq;
    int nextUnreliableSeq;
    uint lastHostCtrlSeq;
    long lastPeerRxMs;
    long lastNackSentMs;

    sealed class PendingCtrl
    {
        public uint Seq;
        public List<byte[]> Payloads = [];
        public long LastSentMs;
        public int Retries;
    }

    sealed class IncomingCtrlFragSlot
    {
        public byte[]?[] Frags = [];
        public long CreatedAtMs;
    }

    readonly ConcurrentDictionary<uint, PendingCtrl> unackedCtrl = new();
    readonly Dictionary<uint, IncomingCtrlFragSlot> incomingCtrlFrags = [];
    readonly HashSet<uint> seenReliableHostSeqs = [];
    readonly WanVideoFrameAssembler assembler = new();

    Task? pumpTask;
    Task? maintTask;
    int closedFlag;
    int disposed;

    internal event Action<string>? StageChanged;
    internal event Action<DecodedVideoFrame>? VideoFrameReceived;
    internal event Action<string>? ControlReceived;
    internal event Action<string?>? Closed;

    internal string ActiveTransportKind { get; private set; } = "lan_ws";
    internal int? MaxBitrateKbps { get; private set; }
    internal bool IsConnected => Volatile.Read(ref closedFlag) == 0 && Volatile.Read(ref disposed) == 0;

    internal AdaptivePcDesktopClient(RemotePcEndpoint endpoint)
    {
        this.endpoint = endpoint;
        ctrlSendTask = Task.Run(() => RunControlSendLoopAsync(lifetimeCts.Token));
    }

    internal async Task ConnectAsync(CancellationToken ct = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetimeCts.Token);
        var token = linked.Token;

        bool forceLan = string.Equals(endpoint.PreferredMode, "lan", StringComparison.OrdinalIgnoreCase);
        bool forceWan = string.Equals(endpoint.PreferredMode, "wan", StringComparison.OrdinalIgnoreCase);

        // Tier 1: LAN WebSocket
        if (!forceWan && endpoint.HasLan)
        {
            StageChanged?.Invoke($"正在连接局域网主机 {endpoint.LanIp}…");
            int lanTimeoutMs = (!forceLan && endpoint.HasWan) ? 1000 : 6000;
            try
            {
                var lanWs = new ClientWebSocket();
                lanWs.Options.KeepAliveInterval = TimeSpan.FromSeconds(10);
                lanWs.Options.SetRequestHeader("Authorization", $"Bearer {endpoint.Token}");
                var uri = new Uri($"ws://{endpoint.LanIp}:{endpoint.LanPort}/ws/desktop");
                using var tCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                tCts.CancelAfter(lanTimeoutMs);
                await lanWs.ConnectAsync(uri, tCts.Token);

                ws = lanWs;
                ActiveTransportKind = "lan_ws";
                MaxBitrateKbps = null;
                StageChanged?.Invoke("局域网直连已建立");
                pumpTask = Task.Run(() => RunLanReceiveLoopAsync(lanWs, lifetimeCts.Token));
                return;
            }
            catch
            {
                if (forceLan || !endpoint.HasWan)
                    throw new InvalidOperationException($"无法连接局域网主机 {endpoint.LanIp}:{endpoint.LanPort}");
            }
        }

        if (!endpoint.HasWan)
            throw new InvalidOperationException("未配置 CloudHub 云端中继，且局域网不可达");

        await ConnectWanAsync(token);
    }

    async Task ConnectWanAsync(CancellationToken ct)
    {
        StageChanged?.Invoke("正在通过 CloudHub 建立公网握手…");
        string relayBase = endpoint.RelayUrl.Trim().TrimEnd('/');
        string relayToken = endpoint.RelayToken.Trim();

        var (sessionId, serverUdpPort, maxRelayKbps, stunServers, effectiveBase) =
            await CreateWanSessionAsync(relayBase, relayToken, ct);

        var wsUri = BuildWsUri(
            effectiveBase,
            $"/ws/remote/session/{Uri.EscapeDataString(sessionId)}?role=client&token={Uri.EscapeDataString(relayToken)}");

        var sigWs = new ClientWebSocket();
        sigWs.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
        sigWs.Options.SetRequestHeader("Authorization", $"Bearer {relayToken}");
        using (var connCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            connCts.CancelAfter(TimeSpan.FromSeconds(8));
            await sigWs.ConnectAsync(wsUri, connCts.Token);
        }
        ws = sigWs;

        var sigInbox = Channel.CreateUnbounded<string>();
        int switchedToRelay = 0;

        // Start reader that routes JSON signaling messages before relay switch, and encrypted frames afterwards
        var wsReaderTask = Task.Run(async () =>
        {
            var buf = new byte[64 * 1024];
            using var ms = new MemoryStream();
            try
            {
                while (!lifetimeCts.IsCancellationRequested && sigWs.State == WebSocketState.Open)
                {
                    ms.SetLength(0);
                    WebSocketReceiveResult res;
                    do
                    {
                        res = await sigWs.ReceiveAsync(buf, lifetimeCts.Token);
                        if (res.MessageType == WebSocketMessageType.Close)
                        {
                            sigInbox.Writer.TryComplete();
                            if (Volatile.Read(ref switchedToRelay) != 0) FireClosed("云端中继已关闭");
                            return;
                        }
                        if (res.Count > 0) ms.Write(buf, 0, res.Count);
                    } while (!res.EndOfMessage && ms.Length <= 8 * 1024 * 1024);

                    if (Volatile.Read(ref switchedToRelay) != 0)
                    {
                        if (res.MessageType == WebSocketMessageType.Text)
                        {
                            string txt = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                            if (txt.Contains("\"peer_left\"", StringComparison.Ordinal))
                            {
                                FireClosed("目标电脑已断开会话");
                                return;
                            }
                        }
                        else if (res.MessageType == WebSocketMessageType.Binary)
                        {
                            HandleRelayEnvelope(ms.GetBuffer().AsSpan(0, (int)ms.Length));
                        }
                        continue;
                    }

                    if (res.MessageType == WebSocketMessageType.Text)
                    {
                        sigInbox.Writer.TryWrite(Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length));
                    }
                    else if (res.MessageType == WebSocketMessageType.Binary)
                    {
                        ActiveTransportKind = "wan_relay";
                        Volatile.Write(ref switchedToRelay, 1);
                        HandleRelayEnvelope(ms.GetBuffer().AsSpan(0, (int)ms.Length));
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (Volatile.Read(ref switchedToRelay) != 0) FireClosed("云端中继断开：" + ex.Message);
            }
            finally
            {
                sigInbox.Writer.TryComplete();
                if (Volatile.Read(ref switchedToRelay) != 0) FireClosed(null);
            }
        });

        try
        {
            // 1. Mutual X25519 + HMAC(pairToken) handshake
            StageChanged?.Invoke("正在进行端到端加密认证…");
            var (privKey, pubKey) = WanCrypto.GenerateX25519KeyPair();
            var clientNonce = RandomNumberGenerator.GetBytes(16);
            string clientPubB64 = Convert.ToBase64String(pubKey);
            string clientNonceB64 = Convert.ToBase64String(clientNonce);
            string clientProof = WanCrypto.ComputeClientProof(
                endpoint.Token, sessionId, endpoint.ClientDeviceId, clientPubB64, clientNonceB64);

            await SendWsTextRawAsync(sigWs, RemoteDesktopFramePacket.WriteJson(w =>
            {
                w.WriteStartObject();
                w.WriteString("type", "sig_hello");
                w.WriteString("deviceId", endpoint.ClientDeviceId);
                w.WriteString("deviceName", endpoint.ClientDeviceName);
                w.WriteString("clientPub", clientPubB64);
                w.WriteString("clientNonce", clientNonceB64);
                w.WriteString("authProof", clientProof);
                w.WriteEndObject();
            }), ct);

            string? welcomeJson = await WaitSignalAsync(sigInbox.Reader,
                s => s.Contains("\"sig_welcome\"", StringComparison.Ordinal) || s.Contains("\"sig_reject\"", StringComparison.Ordinal),
                TimeSpan.FromSeconds(10), ct);
            if (welcomeJson == null)
                throw new InvalidOperationException("等待目标电脑响应握手超时");

            using var wDoc = JsonDocument.Parse(welcomeJson);
            var wRoot = wDoc.RootElement;
            string wType = Str(wRoot, "type");
            if (wType == "sig_reject")
                throw new InvalidOperationException(Str(wRoot, "reason") is { Length: > 0 } r ? r : "目标电脑拒绝了连接请求（请检查是否被解绑）");

            string hostId = Str(wRoot, "hostId");
            if (hostId.Length == 0) hostId = endpoint.HostId;
            string hostPubB64 = Str(wRoot, "hostPub");
            string hostNonceB64 = Str(wRoot, "hostNonce");
            string hostProof = Str(wRoot, "authProof");

            string expectedHostProof = WanCrypto.ComputeHostProof(
                endpoint.Token, sessionId, hostId, hostPubB64, hostNonceB64, clientNonceB64);
            if (!WanCrypto.VerifyProof(expectedHostProof, hostProof))
                throw new InvalidOperationException("目标电脑身份签名校验失败，已中止连接");

            var keys = WanCrypto.DeriveSessionKeys(
                privKey,
                Convert.FromBase64String(hostPubB64),
                endpoint.Token,
                Convert.FromBase64String(hostNonceB64),
                clientNonce,
                sessionId);
            wanKeys = keys;

            // 2. Bind UDP socket, STUN NAT discovery, exchange candidates, punch for 2.5s
            StageChanged?.Invoke("正在探测 NAT 并尝试 UDP P2P 打洞…");
            var sock = new UdpClient(0);
            WanProtocol.ConfigureUdpSocket(sock);
            udp = sock;

            var myCandidates = new List<WanCandidate>();
            var stunTargets = new List<(string Host, int Port)>();
            if (!string.IsNullOrWhiteSpace(wsUri.Host) && serverUdpPort > 0)
                stunTargets.Add((wsUri.Host, serverUdpPort));
            foreach (var st in stunServers)
            {
                var parts = st.Split(':');
                if (parts.Length == 2 && int.TryParse(parts[1], out int sp) && sp > 0)
                    stunTargets.Add((parts[0].Trim(), sp));
            }
            if (stunTargets.Count == 0)
            {
                stunTargets.Add(("stun.miwifi.com", 3478));
                stunTargets.Add(("stun.cloudflare.com", 3478));
            }

            foreach (var (sh, sp) in stunTargets)
            {
                var mapped = await WanProtocol.QueryStunAsync(sock, sh, sp, 650, ct);
                if (mapped != null)
                {
                    myCandidates.Add(new WanCandidate("srflx", mapped.Address.ToString(), mapped.Port));
                    break;
                }
            }
            int localPort = ((IPEndPoint)sock.Client.LocalEndPoint!).Port;
            foreach (var ip in WanProtocol.GetLocalIpv4Addresses())
                myCandidates.Add(new WanCandidate("host", ip, localPort));

            await SendWsTextRawAsync(sigWs, RemoteDesktopFramePacket.WriteJson(w =>
            {
                w.WriteStartObject();
                w.WriteString("type", "sig_candidates");
                w.WritePropertyName("candidates");
                w.WriteStartArray();
                foreach (var c in myCandidates)
                {
                    w.WriteStartObject();
                    w.WriteString("kind", c.Kind);
                    w.WriteString("ip", c.Ip);
                    w.WriteNumber("port", c.Port);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteEndObject();
            }), ct);

            var hostCandidates = new ConcurrentBag<IPEndPoint>();
            var punchConfirmed = new TaskCompletionSource<IPEndPoint>(TaskCreationOptions.RunContinuationsAsynchronously);
            var relayActivated = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var punchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            long punchNonce = 0;

            // Drain incoming sig_candidates & relay_active messages concurrently
            var sigCollectTask = Task.Run(async () =>
            {
                try
                {
                    while (await sigInbox.Reader.WaitToReadAsync(punchCts.Token))
                    {
                        while (sigInbox.Reader.TryRead(out var msg))
                        {
                            try
                            {
                                using var d = JsonDocument.Parse(msg);
                                var r = d.RootElement;
                                string t = Str(r, "type");
                                if (t == "sig_candidates" && r.TryGetProperty("candidates", out var arr) && arr.ValueKind == JsonValueKind.Array)
                                {
                                    foreach (var item in arr.EnumerateArray())
                                    {
                                        string ipStr = Str(item, "ip");
                                        int p = item.TryGetProperty("port", out var pe) && pe.TryGetInt32(out int pv) ? pv : 0;
                                        if (IPAddress.TryParse(ipStr, out var addr) && p is > 0 and <= 65535)
                                            hostCandidates.Add(new IPEndPoint(addr, p));
                                    }
                                }
                                else if (t == "relay_active")
                                {
                                    int cap = r.TryGetProperty("maxBitrateKbps", out var ce) && ce.TryGetInt32(out int cv) ? cv : maxRelayKbps;
                                    relayActivated.TrySetResult(cap);
                                }
                            }
                            catch { }
                        }
                    }
                }
                catch { }
            });

            // Listen for PunchPing / PunchPong on UDP socket
            var udpPunchRecvTask = Task.Run(async () =>
            {
                try
                {
                    while (!punchCts.IsCancellationRequested)
                    {
                        var res = await sock.ReceiveAsync(punchCts.Token);
                        if (!WanProtocol.TryDecodeUdpPacket(res.Buffer, keys.SessionTag, WanProtocol.DirPunch, keys.PunchKey,
                                out var pType, out _, out var plain))
                            continue;
                        if (pType == WanUdpPacketType.PunchPing)
                        {
                            ulong pn = (ulong)Interlocked.Increment(ref punchNonce);
                            var pong = WanProtocol.EncodeUdpPacket(keys.SessionTag, WanUdpPacketType.PunchPong, pn, WanProtocol.DirPunch, keys.PunchKey, plain);
                            try { await sock.SendAsync(pong, pong.Length, res.RemoteEndPoint); } catch { }
                            hostCandidates.Add(res.RemoteEndPoint);
                        }
                        else if (pType == WanUdpPacketType.PunchPong)
                        {
                            punchConfirmed.TrySetResult(res.RemoteEndPoint);
                            return;
                        }
                    }
                }
                catch { }
            });

            // Send periodic PunchPing bursts for up to 2.5s
            var punchSendTask = Task.Run(async () =>
            {
                long deadline = Environment.TickCount64 + 2500;
                while (!punchCts.IsCancellationRequested && Environment.TickCount64 < deadline &&
                       !punchConfirmed.Task.IsCompleted && !relayActivated.Task.IsCompleted)
                {
                    var seen = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var ep in hostCandidates)
                    {
                        if (!seen.Add(ep.ToString())) continue;
                        var body = new byte[9];
                        BinaryPrimitives.WriteInt64BigEndian(body.AsSpan(0, 8), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                        body[8] = 2; // client
                        ulong pn = (ulong)Interlocked.Increment(ref punchNonce);
                        var pkt = WanProtocol.EncodeUdpPacket(keys.SessionTag, WanUdpPacketType.PunchPing, pn, WanProtocol.DirPunch, keys.PunchKey, body);
                        try { await sock.SendAsync(pkt, pkt.Length, ep); } catch { }
                    }
                    try { await Task.Delay(120, punchCts.Token); } catch { break; }
                }
            });

            var winner = await Task.WhenAny(punchConfirmed.Task, relayActivated.Task, Task.Delay(2600, ct));
            punchCts.Cancel();
            try { await Task.WhenAll(sigCollectTask, udpPunchRecvTask, punchSendTask).WaitAsync(TimeSpan.FromMilliseconds(400)); } catch { }

            if (winner == punchConfirmed.Task && punchConfirmed.Task.IsCompletedSuccessfully)
            {
                // Tier 2 succeeded: UDP P2P Direct!
                var peer = await punchConfirmed.Task;
                lock (peerGate) peerEndPoint = peer;
                ActiveTransportKind = "wan_direct";
                MaxBitrateKbps = 14000;
                lastPeerRxMs = Environment.TickCount64;
                StageChanged?.Invoke("UDP P2P 直连成功（端到端加密）");

                try
                {
                    await SendWsTextRawAsync(sigWs, """{"type":"p2p_established"}""", CancellationToken.None);
                    await sigWs.CloseAsync(WebSocketCloseStatus.NormalClosure, "p2p", CancellationToken.None);
                }
                catch { }
                ws = null;

                pumpTask = Task.Run(() => RunUdpReceiveLoopAsync(sock, keys, lifetimeCts.Token));
                maintTask = Task.Run(() => RunUdpMaintLoopAsync(lifetimeCts.Token));
                return;
            }

            // Tier 3 fallback: CloudHub E2EE Relay
            StageChanged?.Invoke("NAT 受限，切换 CloudHub 端到端加密中继…");
            try { sock.Close(); } catch { }
            udp = null;

            if (!relayActivated.Task.IsCompleted)
            {
                await SendWsTextRawAsync(sigWs, """{"type":"enter_relay"}""", ct);
                string? relJson = await WaitSignalAsync(sigInbox.Reader,
                    s => s.Contains("\"relay_active\"", StringComparison.Ordinal),
                    TimeSpan.FromSeconds(4), ct);
                if (relJson != null)
                {
                    try
                    {
                        using var rd = JsonDocument.Parse(relJson);
                        if (rd.RootElement.TryGetProperty("maxBitrateKbps", out var ce) && ce.TryGetInt32(out int cv))
                            maxRelayKbps = cv;
                    }
                    catch { }
                }
            }
            else
            {
                maxRelayKbps = await relayActivated.Task;
            }

            if (sigWs.State != WebSocketState.Open)
                throw new InvalidOperationException("云端中继通道已关闭");

            ActiveTransportKind = "wan_relay";
            Volatile.Write(ref switchedToRelay, 1);
            MaxBitrateKbps = Math.Min(maxRelayKbps, 3500);
            StageChanged?.Invoke("CloudHub 云端中继已建立（端到端加密）");
            pumpTask = wsReaderTask;
        }
        catch
        {
            try { sigWs.Dispose(); } catch { }
            ws = null;
            try { udp?.Close(); } catch { }
            udp = null;
            throw;
        }
    }

    async Task RunLanReceiveLoopAsync(ClientWebSocket socket, CancellationToken ct)
    {
        var buf = new byte[64 * 1024];
        using var ms = new MemoryStream();
        try
        {
            while (!ct.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                ms.SetLength(0);
                WebSocketReceiveResult res;
                do
                {
                    res = await socket.ReceiveAsync(buf, ct);
                    if (res.MessageType == WebSocketMessageType.Close)
                    {
                        FireClosed(null);
                        return;
                    }
                    if (res.Count > 0) ms.Write(buf, 0, res.Count);
                } while (!res.EndOfMessage && ms.Length <= 12 * 1024 * 1024);

                if (res.MessageType == WebSocketMessageType.Binary)
                {
                    EmitDecodedFrame(ms.GetBuffer().AsSpan(0, (int)ms.Length));
                }
                else if (res.MessageType == WebSocketMessageType.Text)
                {
                    ControlReceived?.Invoke(Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length));
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { FireClosed("局域网连接中断：" + ex.Message); }
        finally { FireClosed(null); }
    }

    void HandleRelayEnvelope(ReadOnlySpan<byte> data)
    {
        var keys = wanKeys;
        if (keys == null) return;
        if (!WanProtocol.TryDecodeRelayEnvelope(data, keys.SessionTag, WanProtocol.DirHostToClient, keys.HostToClientKey,
                out byte channel, out var plain))
            return;
        if (channel == WanProtocol.RelayChannelVideo || channel == WanProtocol.RelayChannelAudio)
            EmitDecodedFrame(plain);
        else if (channel == WanProtocol.RelayChannelControl)
            ControlReceived?.Invoke(Encoding.UTF8.GetString(plain));
    }

    async Task RunUdpReceiveLoopAsync(UdpClient sock, WanSessionKeys keys, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var res = await sock.ReceiveAsync(ct);
                if (!WanProtocol.TryDecodeUdpPacket(res.Buffer, keys.SessionTag, WanProtocol.DirHostToClient, keys.HostToClientKey,
                        out var type, out _, out var plain))
                    continue;

                Volatile.Write(ref lastPeerRxMs, Environment.TickCount64);
                lock (peerGate) peerEndPoint = res.RemoteEndPoint;

                switch (type)
                {
                    case WanUdpPacketType.VideoShard:
                    case WanUdpPacketType.VideoFec:
                        var frame = assembler.AddPacket(type, plain, out bool gap);
                        if (frame != null) EmitDecodedFrame(frame);
                        if (gap) SendVideoNackIdr();
                        break;
                    case WanUdpPacketType.AudioData:
                        EmitDecodedFrame(plain);
                        break;
                    case WanUdpPacketType.CtrlData:
                        HandleIncomingUdpCtrl(plain);
                        break;
                    case WanUdpPacketType.CtrlAck:
                        if (plain.Length >= 4)
                        {
                            uint ackSeq = BinaryPrimitives.ReadUInt32BigEndian(plain.AsSpan(0, 4));
                            unackedCtrl.TryRemove(ackSeq, out _);
                        }
                        break;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex) { FireClosed("P2P 连接断开：" + ex.Message); }
        finally { FireClosed(null); }
    }

    async Task RunUdpMaintLoopAsync(CancellationToken ct)
    {
        long lastKa = Environment.TickCount64;
        try
        {
            while (!ct.IsCancellationRequested && IsConnected)
            {
                await Task.Delay(80, ct);
                long now = Environment.TickCount64;
                if (now - Volatile.Read(ref lastPeerRxMs) > UdpIdleTimeoutMs)
                {
                    FireClosed("P2P 连接超时");
                    return;
                }
                foreach (var kv in unackedCtrl)
                {
                    var e = kv.Value;
                    if (now - e.LastSentMs < 90) continue;
                    if (++e.Retries > 25)
                    {
                        unackedCtrl.TryRemove(kv.Key, out _);
                        continue;
                    }
                    e.LastSentMs = now;
                    foreach (var p in e.Payloads) SendUdpEncrypted(WanUdpPacketType.CtrlData, p);
                }
                if (now - lastKa >= 2500)
                {
                    lastKa = now;
                    var ka = new byte[8];
                    BinaryPrimitives.WriteInt64BigEndian(ka, now);
                    SendUdpEncrypted(WanUdpPacketType.KeepAlive, ka);
                }
            }
        }
        catch { }
    }

    void HandleIncomingUdpCtrl(byte[] plain)
    {
        if (plain.Length < 10) return;
        uint seq = BinaryPrimitives.ReadUInt32BigEndian(plain.AsSpan(0, 4));
        uint peerAck = BinaryPrimitives.ReadUInt32BigEndian(plain.AsSpan(4, 4));
        byte fragIdx = plain[8];
        byte fragCount = plain[9];
        if (peerAck > 0)
        {
            foreach (var k in unackedCtrl.Keys)
                if (k <= peerAck) unackedCtrl.TryRemove(k, out _);
        }
        if (fragCount == 0 || fragIdx >= fragCount) return;

        var ack = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(ack, seq);
        SendUdpEncrypted(WanUdpPacketType.CtrlAck, ack);

        uint watermark = Volatile.Read(ref lastHostCtrlSeq);
        if (seq <= watermark || seenReliableHostSeqs.Contains(seq)) return;

        string json;
        if (fragCount == 1)
        {
            json = Encoding.UTF8.GetString(plain, 10, plain.Length - 10);
        }
        else
        {
            long now = Environment.TickCount64;
            if (!incomingCtrlFrags.TryGetValue(seq, out var slot) || slot.Frags.Length != fragCount)
            {
                slot = new IncomingCtrlFragSlot { Frags = new byte[fragCount][], CreatedAtMs = now };
                incomingCtrlFrags[seq] = slot;
            }
            slot.Frags[fragIdx] = plain[10..];
            if (slot.Frags.Any(f => f == null)) return;

            incomingCtrlFrags.Remove(seq);
            int total = slot.Frags.Sum(f => f!.Length);
            var joined = new byte[total];
            int off = 0;
            foreach (var f in slot.Frags)
            {
                Buffer.BlockCopy(f!, 0, joined, off, f!.Length);
                off += f.Length;
            }
            json = Encoding.UTF8.GetString(joined);
        }

        if (seq == watermark + 1)
        {
            watermark = seq;
            while (seenReliableHostSeqs.Remove(watermark + 1)) watermark++;
            Volatile.Write(ref lastHostCtrlSeq, watermark);
        }
        else
        {
            seenReliableHostSeqs.Add(seq);
            if (seenReliableHostSeqs.Count > 64)
            {
                uint minAllowed = seq > 64 ? seq - 64 : 0;
                seenReliableHostSeqs.RemoveWhere(s => s <= minAllowed);
                if (minAllowed > watermark) Volatile.Write(ref lastHostCtrlSeq, minAllowed);
            }
        }

        if (incomingCtrlFrags.Count > 0)
        {
            long now = Environment.TickCount64;
            List<uint>? staleFrags = null;
            foreach (var kv in incomingCtrlFrags)
                if (now - kv.Value.CreatedAtMs > 5000) { staleFrags ??= []; staleFrags.Add(kv.Key); }
            if (staleFrags != null)
                foreach (var k in staleFrags) incomingCtrlFrags.Remove(k);
        }

        ControlReceived?.Invoke(json);
    }

    void SendVideoNackIdr()
    {
        long now = Environment.TickCount64;
        if (now - lastNackSentMs < 200) return;
        lastNackSentMs = now;
        var nack = new byte[5];
        nack[4] = 1;
        SendUdpEncrypted(WanUdpPacketType.VideoNack, nack);
    }

    void SendUdpEncrypted(WanUdpPacketType type, ReadOnlySpan<byte> plaintext)
    {
        var sock = udp;
        var keys = wanKeys;
        IPEndPoint? peer;
        lock (peerGate) peer = peerEndPoint;
        if (!IsConnected || sock == null || keys == null || peer == null) return;
        ulong nonce = (ulong)Interlocked.Increment(ref sendNonce);
        int totalLen = WanProtocol.UdpHeaderSize + plaintext.Length + WanCrypto.TagSize;
        byte[] rented = ArrayPool<byte>.Shared.Rent(totalLen);
        try
        {
            WanProtocol.EncodeUdpPacketInto(keys.SessionTag, type, nonce, WanProtocol.DirClientToHost, keys.ClientToHostKey, plaintext, rented);
            sock.Send(rented, totalLen, peer);
        }
        catch { }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    // Never encrypt or block on socket I/O inside Win32 WndProc / WH_KEYBOARD_LL:
    // coalesce high-frequency mouse_move to latest-wins and dispatch all control sends on the background sender loop.
    internal void SendControl(string json, bool reliable = true)
    {
        if (!IsConnected) return;
        if (!reliable && json.Contains("\"mouse_move\"", StringComparison.Ordinal))
        {
            Volatile.Write(ref latestMouseMoveJson, json);
            ctrlSendSignal.Release();
            return;
        }
        if (ctrlOutbox.Writer.TryWrite((json, reliable)))
            ctrlSendSignal.Release();
    }

    async Task SendControlNowAsync(string json, bool reliable, CancellationToken ct)
    {
        if (!IsConnected) return;
        var kind = ActiveTransportKind;
        if (kind == "lan_ws")
        {
            var sock = ws;
            if (sock == null || sock.State != WebSocketState.Open) return;
            var bytes = Encoding.UTF8.GetBytes(json);
            await wsSendLock.WaitAsync(ct);
            try
            {
                if (sock.State == WebSocketState.Open)
                    await sock.SendAsync(bytes, WebSocketMessageType.Text, true, ct);
            }
            catch { }
            finally { wsSendLock.Release(); }
            return;
        }

        if (kind == "wan_relay")
        {
            var sock = ws;
            var keys = wanKeys;
            if (sock == null || sock.State != WebSocketState.Open || keys == null) return;
            var utf8 = Encoding.UTF8.GetBytes(json);
            ulong nonce = (ulong)Interlocked.Increment(ref sendNonce);
            int totalLen = WanProtocol.UdpHeaderSize + utf8.Length + WanCrypto.TagSize;
            byte[] rented = ArrayPool<byte>.Shared.Rent(totalLen);
            try
            {
                WanProtocol.EncodeRelayEnvelopeInto(
                    keys.SessionTag, WanProtocol.RelayChannelControl, nonce, WanProtocol.DirClientToHost,
                    keys.ClientToHostKey, utf8, rented);
                await wsSendLock.WaitAsync(ct);
                try
                {
                    if (sock.State == WebSocketState.Open)
                        await sock.SendAsync(new ReadOnlyMemory<byte>(rented, 0, totalLen), WebSocketMessageType.Binary, true, ct);
                }
                catch { }
                finally { wsSendLock.Release(); }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
            return;
        }

        if (kind == "wan_direct")
        {
            var utf8 = Encoding.UTF8.GetBytes(json);
            if (!reliable && utf8.Length <= CtrlFragMax)
            {
                // Unreliable mouse_move / ping / wheel uses separate CtrlUnreliable channel (no CtrlAck, never blocks clicks/keys!)
                uint uSeq = (uint)Interlocked.Increment(ref nextUnreliableSeq);
                byte[] payload = ArrayPool<byte>.Shared.Rent(4 + utf8.Length);
                try
                {
                    BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(0, 4), uSeq);
                    Buffer.BlockCopy(utf8, 0, payload, 4, utf8.Length);
                    SendUdpEncrypted(WanUdpPacketType.CtrlUnreliable, payload.AsSpan(0, 4 + utf8.Length));
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(payload);
                }
                return;
            }

            uint seq = (uint)Interlocked.Increment(ref nextCtrlSeq);
            int fragCount = Math.Max(1, (utf8.Length + CtrlFragMax - 1) / CtrlFragMax);
            if (fragCount > 250) return;
            uint ackSnap = Volatile.Read(ref lastHostCtrlSeq);
            var payloads = new List<byte[]>(fragCount);
            for (int i = 0; i < fragCount; i++)
            {
                int off = i * CtrlFragMax;
                int len = Math.Min(CtrlFragMax, utf8.Length - off);
                var payload = new byte[10 + len];
                BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(0, 4), seq);
                BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(4, 4), ackSnap);
                payload[8] = (byte)i;
                payload[9] = (byte)fragCount;
                Buffer.BlockCopy(utf8, off, payload, 10, len);
                payloads.Add(payload);
            }
            // Insert BEFORE sending so fast ACKs never race ahead of dictionary insertion
            unackedCtrl[seq] = new PendingCtrl
            {
                Seq = seq,
                Payloads = payloads,
                LastSentMs = Environment.TickCount64
            };
            foreach (var payload in payloads)
                SendUdpEncrypted(WanUdpPacketType.CtrlData, payload);
        }
    }

    async Task RunControlSendLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await ctrlSendSignal.WaitAsync(ct);

                // Always prioritize discrete clicks / keystrokes / configure / keyframe requests ahead of mouse_move
                while (ctrlOutbox.Reader.TryRead(out var item))
                {
                    await SendControlNowAsync(item.Json, item.Reliable, ct);
                }

                var moveJson = Interlocked.Exchange(ref latestMouseMoveJson, null);
                if (moveJson != null)
                {
                    await SendControlNowAsync(moveJson, reliable: false, ct);
                }
            }
        }
        catch { }
    }

    async Task SendWsTextRawAsync(ClientWebSocket socket, string json, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        await wsSendLock.WaitAsync(ct);
        try
        {
            if (socket.State == WebSocketState.Open)
                await socket.SendAsync(bytes, WebSocketMessageType.Text, true, ct);
        }
        finally { wsSendLock.Release(); }
    }

    void EmitDecodedFrame(ReadOnlySpan<byte> rawPacket)
    {
        if (!RemoteDesktopFramePacket.TryDecodeHeader(
                rawPacket, out var codec, out var flags, out var monIdx, out var seq, out var tsMs, out var w, out var h, out var payloadLen))
            return;
        if (RemoteDesktopFramePacket.HeaderSize + payloadLen > rawPacket.Length) return;
        var payload = rawPacket.Slice(RemoteDesktopFramePacket.HeaderSize, payloadLen).ToArray();
        VideoFrameReceived?.Invoke(new DecodedVideoFrame(codec, flags, monIdx, seq, tsMs, w, h, payload));
    }

    void FireClosed(string? reason)
    {
        if (Interlocked.Exchange(ref closedFlag, 1) != 0) return;
        Closed?.Invoke(reason);
    }

    async Task<(string SessionId, int UdpPort, int MaxRelayKbps, string[] StunServers, string EffectiveBase)> CreateWanSessionAsync(
        string relayBase, string relayToken, CancellationToken ct)
    {
        string bodyJson = RemoteDesktopFramePacket.WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteString("hostId", endpoint.HostId);
            w.WriteString("deviceId", endpoint.ClientDeviceId);
            w.WriteString("deviceName", endpoint.ClientDeviceName);
            w.WriteString("kind", "desktop");
            w.WriteEndObject();
        });

        async Task<HttpResponseMessage> PostAsync(string baseUrl)
        {
            var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/remote/sessions?token={Uri.EscapeDataString(relayToken)}");
            req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {relayToken}");
            req.Content = new StringContent(bodyJson, Encoding.UTF8, "application/json");
            return await SharedHttp.SendAsync(req, ct);
        }

        string effectiveBase = relayBase;
        using var resp1 = await PostAsync(effectiveBase);
        HttpResponseMessage resp = resp1;
        HttpResponseMessage? resp2 = null;
        if ((int)resp.StatusCode is 301 or 302 or 307 or 308 or 405 && effectiveBase.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            effectiveBase = "https://" + effectiveBase["http://".Length..];
            resp2 = await PostAsync(effectiveBase);
            resp = resp2;
        }
        try
        {
            string body = await resp.Content.ReadAsStringAsync(ct);
            if ((int)resp.StatusCode == 401) throw new InvalidOperationException("CloudHub 设备 Token 鉴权失败");
            if ((int)resp.StatusCode == 404) throw new InvalidOperationException("目标电脑当前未连接 CloudHub");
            if (!resp.IsSuccessStatusCode) throw new InvalidOperationException($"CloudHub 创建会话失败 ({(int)resp.StatusCode})");

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (!root.TryGetProperty("ok", out var okEl) || okEl.ValueKind != JsonValueKind.True)
                throw new InvalidOperationException(Str(root, "error") is { Length: > 0 } e ? e : "会话创建失败");

            string sid = Str(root, "sessionId");
            if (sid.Length == 0) throw new InvalidOperationException("CloudHub 未返回有效会话 ID");
            int udpPort = root.TryGetProperty("udpPort", out var up) && up.TryGetInt32(out int uv) ? uv : endpoint.RelayUdpPort;
            int maxKbps = root.TryGetProperty("maxRelayKbps", out var mk) && mk.TryGetInt32(out int mv) ? mv : 3500;
            List<string> stuns = [];
            if (root.TryGetProperty("stunServers", out var ss) && ss.ValueKind == JsonValueKind.Array)
            {
                foreach (var s in ss.EnumerateArray())
                    if (s.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(s.GetString()))
                        stuns.Add(s.GetString()!.Trim());
            }
            return (sid, udpPort, maxKbps, stuns.ToArray(), effectiveBase);
        }
        finally
        {
            resp2?.Dispose();
        }
    }

    static Uri BuildWsUri(string relayBase, string pathAndQuery)
    {
        var b = new Uri(relayBase);
        string scheme = b.Scheme is "https" or "wss" ? "wss" : "ws";
        string portPart = b.IsDefaultPort ? "" : $":{b.Port}";
        string prefix = b.AbsolutePath.TrimEnd('/');
        return new Uri($"{scheme}://{b.Host}{portPart}{prefix}{pathAndQuery}");
    }

    static async Task<string?> WaitSignalAsync(ChannelReader<string> reader, Func<string, bool> pred, TimeSpan timeout, CancellationToken ct)
    {
        using var tCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        tCts.CancelAfter(timeout);
        try
        {
            while (await reader.WaitToReadAsync(tCts.Token))
            {
                while (reader.TryRead(out var msg))
                    if (pred(msg)) return msg;
            }
        }
        catch { }
        return null;
    }

    static string Str(JsonElement obj, string prop) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String
            ? (el.GetString() ?? "").Trim()
            : "";

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        Volatile.Write(ref closedFlag, 1);
        ctrlOutbox.Writer.TryComplete();
        try { ctrlSendSignal.Release(); } catch { }
        try { lifetimeCts.Cancel(); } catch { }
        try
        {
            if (ws is { State: WebSocketState.Open })
                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None).WaitAsync(TimeSpan.FromMilliseconds(300));
        }
        catch { }
        try { ws?.Dispose(); } catch { }
        try { udp?.Close(); } catch { }
        try { if (ctrlSendTask != null) await ctrlSendTask.WaitAsync(TimeSpan.FromMilliseconds(300)); } catch { }
        try { if (pumpTask != null) await pumpTask.WaitAsync(TimeSpan.FromMilliseconds(400)); } catch { }
        try { if (maintTask != null) await maintTask.WaitAsync(TimeSpan.FromMilliseconds(300)); } catch { }
        lifetimeCts.Dispose();
        wsSendLock.Dispose();
        ctrlSendSignal.Dispose();
    }
}
