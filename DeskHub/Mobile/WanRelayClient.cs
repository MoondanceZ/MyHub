using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace DeskHub.Mobile;

/// <summary>
/// Maintains DeskHub's outbound presence connection to CloudHub (/ws/remote/host)
/// and orchestrates incoming WAN sessions:
///   A) kind == "control": persistent E2EE MobileHub control/telemetry channel over CloudHub WS
///   B) kind == "desktop": 3-tier Remote Desktop (X25519 + HMAC auth -> STUN + 2.5s UDP P2P punch -> Relay fallback)
/// </summary>
internal sealed class WanRelayClient : IDisposable
{
    readonly Func<(bool Enabled, string Url, string Token, int UdpPort)> getConfig;
    readonly Func<string> getHostId;
    readonly Func<string> getHostName;
    readonly Func<bool> getAllowRemoteControl;
    readonly Func<DesktopMonitorInfo[]> getMonitors;
    readonly Func<string, TrustedMobileDevice?> findTrustedDeviceById;
    readonly Func<string, string, string, (bool Ok, string Error, string Token, string HostId, string Name, string Ip, int Port)>? tryCloudPairWithPin;
    readonly RemoteDesktopService remoteDesktop;
    readonly Func<TrustedMobileDevice, Func<string, CancellationToken, Task>, Func<byte[], CancellationToken, Task>, ChannelReader<string>, ChannelReader<byte[]>, ChannelReader<byte[]>, CancellationToken, Task>? serveControlTunnel;
    readonly bool testing;

    readonly object gate = new();
    CancellationTokenSource? loopCts;
    ClientWebSocket? activeHostSocket;
    readonly SemaphoreSlim hostSendLock = new(1, 1);
    readonly ConcurrentDictionary<string, byte> activeInvites = new();
    int disposed;

    internal event Action? Changed;

    internal bool Connected { get; private set; }
    internal string StatusText { get; private set; } = "未启用";

    internal WanRelayClient(
        Func<(bool Enabled, string Url, string Token, int UdpPort)> getConfig,
        Func<string> getHostId,
        Func<string> getHostName,
        Func<bool> getAllowRemoteControl,
        Func<DesktopMonitorInfo[]> getMonitors,
        Func<string, TrustedMobileDevice?> findTrustedDeviceById,
        Func<string, string, string, (bool Ok, string Error, string Token, string HostId, string Name, string Ip, int Port)>? tryCloudPairWithPin,
        RemoteDesktopService remoteDesktop,
        Func<TrustedMobileDevice, Func<string, CancellationToken, Task>, Func<byte[], CancellationToken, Task>, ChannelReader<string>, ChannelReader<byte[]>, ChannelReader<byte[]>, CancellationToken, Task>? serveControlTunnel,
        bool testing)
    {
        this.getConfig = getConfig;
        this.getHostId = getHostId;
        this.getHostName = getHostName;
        this.getAllowRemoteControl = getAllowRemoteControl;
        this.getMonitors = getMonitors;
        this.findTrustedDeviceById = findTrustedDeviceById;
        this.tryCloudPairWithPin = tryCloudPairWithPin;
        this.remoteDesktop = remoteDesktop;
        this.serveControlTunnel = serveControlTunnel;
        this.testing = testing;
    }

    internal void StartOrRestart()
    {
        if (Volatile.Read(ref disposed) != 0) return;
        StopLoop();

        var cfg = getConfig();
        if (testing || !cfg.Enabled || string.IsNullOrWhiteSpace(cfg.Url) || string.IsNullOrWhiteSpace(cfg.Token))
        {
            SetStatus(false, cfg.Enabled ? "请填写 CloudHub 地址与 Token" : "未启用");
            return;
        }

        if (!TryBuildWebSocketUri(cfg.Url, "/ws/remote/host", out _))
        {
            SetStatus(false, "CloudHub 地址格式无效");
            return;
        }

        var cts = new CancellationTokenSource();
        lock (gate) loopCts = cts;
        SetStatus(false, "正在连接 CloudHub…");
        _ = Task.Run(() => RunHostLoopAsync(cts.Token), cts.Token);
    }

    internal void NotifyStateChanged()
    {
        var ws = Volatile.Read(ref activeHostSocket);
        if (ws == null || ws.State != WebSocketState.Open) return;
        _ = Task.Run(async () =>
        {
            try { await SendHostStateAsync(ws, CancellationToken.None); }
            catch { }
        });
    }

    void StopLoop()
    {
        CancellationTokenSource? oldCts;
        ClientWebSocket? oldWs;
        lock (gate)
        {
            oldCts = loopCts;
            loopCts = null;
            oldWs = activeHostSocket;
            activeHostSocket = null;
        }
        try { oldCts?.Cancel(); } catch { }
        try { oldCts?.Dispose(); } catch { }
        try { oldWs?.Dispose(); } catch { }
    }

    void SetStatus(bool connected, string text)
    {
        bool changed = Connected != connected || StatusText != text;
        Connected = connected;
        StatusText = text;
        if (changed) Changed?.Invoke();
    }

    async Task RunHostLoopAsync(CancellationToken ct)
    {
        int backoffMs = 2000;
        while (!ct.IsCancellationRequested && Volatile.Read(ref disposed) == 0)
        {
            var cfg = getConfig();
            if (!cfg.Enabled || string.IsNullOrWhiteSpace(cfg.Url) || string.IsNullOrWhiteSpace(cfg.Token))
            {
                SetStatus(false, "未启用");
                return;
            }

            string hostId = getHostId();
            string hostName = getHostName();
            string tok = cfg.Token.Trim();
            string query = $"?hostId={Uri.EscapeDataString(hostId)}&name={Uri.EscapeDataString(hostName)}&token={Uri.EscapeDataString(tok)}";
            if (!TryBuildWebSocketUri(cfg.Url, "/ws/remote/host" + query, out var wsUri))
            {
                SetStatus(false, "CloudHub 地址格式无效");
                return;
            }

            using var ws = new ClientWebSocket();
            ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
            ws.Options.SetRequestHeader("Authorization", $"Bearer {tok}");

            try
            {
                using var connCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                connCts.CancelAfter(TimeSpan.FromSeconds(8));
                await ws.ConnectAsync(wsUri, connCts.Token);

                lock (gate) activeHostSocket = ws;
                backoffMs = 2000;
                SetStatus(true, $"云端在线 · {wsUri.Host}");

                await SendHostStateAsync(ws, ct);

                var recvBuf = new byte[16 * 1024];
                using var ms = new MemoryStream();
                while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
                {
                    ms.SetLength(0);
                    WebSocketReceiveResult res;
                    do
                    {
                        res = await ws.ReceiveAsync(recvBuf, ct);
                        if (res.MessageType == WebSocketMessageType.Close) goto disconnected;
                        ms.Write(recvBuf, 0, res.Count);
                        if (ms.Length > 256 * 1024) break;
                    } while (!res.EndOfMessage);

                    if (res.MessageType != WebSocketMessageType.Text) continue;
                    string json = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                    HandleHostControlMessage(json, cfg, ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (WebSocketException ex)
            {
                SetStatus(false, ex.Message.Contains("401") ? "Token 鉴权失败" : "重连云端中继中…");
            }
            catch
            {
                SetStatus(false, "重连云端中继中…");
            }

            disconnected:
            lock (gate)
            {
                if (ReferenceEquals(activeHostSocket, ws)) activeHostSocket = null;
            }
            if (ct.IsCancellationRequested) break;
            try { await Task.Delay(backoffMs, ct); } catch { break; }
            backoffMs = Math.Min(15_000, backoffMs * 2);
        }
    }

    async Task SendHostStateAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var monitors = getMonitors();
        var lanIps = WanProtocol.GetLocalIpv4Addresses();
        string json = RemoteDesktopFramePacket.WriteJson(w =>
        {
            w.WriteStartObject();
            w.WriteString("type", "register");
            w.WriteString("hostId", getHostId());
            w.WriteString("name", getHostName());
            w.WriteBoolean("allowRemoteControl", getAllowRemoteControl());
            w.WritePropertyName("lanIps");
            w.WriteStartArray();
            foreach (var ip in lanIps) w.WriteStringValue(ip);
            w.WriteEndArray();
            w.WritePropertyName("monitors");
            RemoteDesktopFramePacket.WriteMonitorArray(w, monitors);
            w.WriteEndObject();
        });

        await hostSendLock.WaitAsync(ct);
        try
        {
            if (ws.State == WebSocketState.Open)
                await ws.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, ct);
        }
        finally { hostSendLock.Release(); }
    }

    void HandleHostControlMessage(string json, (bool Enabled, string Url, string Token, int UdpPort) cfg, CancellationToken ct)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var typeEl) || typeEl.ValueKind != JsonValueKind.String) return;
            string msgType = typeEl.GetString() ?? "";

            if (msgType == "cloud_pair_request")
            {
                string reqId = root.TryGetProperty("reqId", out var rEl) ? rEl.GetString() ?? "" : "";
                string pin = root.TryGetProperty("pin", out var pinEl) ? pinEl.GetString() ?? "" : "";
                string devId = root.TryGetProperty("deviceId", out var dEl) ? dEl.GetString() ?? "" : "";
                string devName = root.TryGetProperty("deviceName", out var nEl) ? nEl.GetString() ?? "MobileHub" : "MobileHub";
                if (string.IsNullOrWhiteSpace(reqId)) return;
                _ = Task.Run(async () =>
                {
                    (bool ok, string err, string tok, string hid, string nm, string ip, int port) = tryCloudPairWithPin != null
                        ? tryCloudPairWithPin(pin, devId, devName)
                        : (false, "当前版本不支持云端配对", "", "", "", "", 8765);
                    string replyJson = RemoteDesktopFramePacket.WriteJson(w =>
                    {
                        w.WriteStartObject();
                        w.WriteString("type", "cloud_pair_response");
                        w.WriteString("reqId", reqId);
                        w.WriteBoolean("ok", ok);
                        if (ok)
                        {
                            w.WriteString("token", tok);
                            w.WriteString("hostId", hid);
                            w.WriteString("name", nm);
                            w.WriteString("ip", ip);
                            w.WriteNumber("port", port);
                        }
                        else
                        {
                            w.WriteString("error", err);
                        }
                        w.WriteEndObject();
                    });
                    var ws = Volatile.Read(ref activeHostSocket);
                    if (ws == null || ws.State != WebSocketState.Open) return;
                    await hostSendLock.WaitAsync(ct);
                    try
                    {
                        if (ws.State == WebSocketState.Open)
                            await ws.SendAsync(Encoding.UTF8.GetBytes(replyJson), WebSocketMessageType.Text, true, ct);
                    }
                    catch { }
                    finally { hostSendLock.Release(); }
                }, ct);
                return;
            }

            if (msgType != "session_invite") return;

            string sessionId = root.TryGetProperty("sessionId", out var sEl) ? sEl.GetString() ?? "" : "";
            string kind = root.TryGetProperty("kind", out var kdEl) ? (kdEl.GetString() ?? "desktop") : "desktop";
            int udpPort = root.TryGetProperty("udpPort", out var pEl) && pEl.TryGetInt32(out var pv) && pv > 0 ? pv : cfg.UdpPort;
            int maxRelayKbps = root.TryGetProperty("maxRelayKbps", out var kEl) && kEl.TryGetInt32(out var kv) && kv > 0 ? kv : 3500;
            List<string> extraStun = [];
            if (root.TryGetProperty("stunServers", out var stEl) && stEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in stEl.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                        extraStun.Add(item.GetString()!);
                }
            }

            if (string.IsNullOrWhiteSpace(sessionId) || !activeInvites.TryAdd(sessionId, 0)) return;
            _ = Task.Run(async () =>
            {
                try
                {
                    await HandleSessionInviteAsync(sessionId, kind, cfg.Url, cfg.Token, udpPort, maxRelayKbps, extraStun, ct);
                }
                catch { }
                finally { activeInvites.TryRemove(sessionId, out _); }
            }, ct);
        }
        catch { }
    }

    async Task HandleSessionInviteAsync(
        string sessionId,
        string kind,
        string relayUrl,
        string relayToken,
        int serverUdpPort,
        int maxRelayKbps,
        List<string> extraStunServers,
        CancellationToken outerCt)
    {
        string cleanTok = relayToken.Trim();
        if (!TryBuildWebSocketUri(relayUrl, $"/ws/remote/session/{Uri.EscapeDataString(sessionId)}?role=host&token={Uri.EscapeDataString(cleanTok)}", out var roomUri))
            return;

        var roomWs = new ClientWebSocket();
        roomWs.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
        roomWs.Options.SetRequestHeader("Authorization", $"Bearer {cleanTok}");

        UdpClient? udp = null;
        bool transferredSocket = false;
        bool transferredUdp = false;

        try
        {
            using var hsCts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
            hsCts.CancelAfter(TimeSpan.FromSeconds(15));
            await roomWs.ConnectAsync(roomUri, hsCts.Token);

            // Step 1: Wait for client's sig_hello and authenticate with pairToken
            TrustedMobileDevice? device = null;
            byte[]? clientPub = null;
            byte[]? clientNonce = null;
            string clientNonceB64 = "";

            while (!hsCts.IsCancellationRequested && roomWs.State == WebSocketState.Open)
            {
                var msg = await ReceiveTextMessageAsync(roomWs, hsCts.Token);
                if (msg == null) return;

                using var doc = JsonDocument.Parse(msg);
                var root = doc.RootElement;
                string t = root.TryGetProperty("type", out var tEl) ? tEl.GetString() ?? "" : "";
                if (t == "peer_left") return;
                if (t != "sig_hello") continue;

                string devId = root.TryGetProperty("deviceId", out var dEl) ? dEl.GetString() ?? "" : "";
                string pubB64 = root.TryGetProperty("clientPub", out var pubEl) ? pubEl.GetString() ?? "" : "";
                clientNonceB64 = root.TryGetProperty("clientNonce", out var nEl) ? nEl.GetString() ?? "" : "";
                string proof = root.TryGetProperty("authProof", out var apEl) ? apEl.GetString() ?? "" : "";

                device = findTrustedDeviceById(devId);
                if (device == null)
                {
                    await SendTextMessageAsync(roomWs, """{"type":"sig_reject","reason":"设备未与本机配对，请先局域网扫码配对"}""", hsCts.Token);
                    return;
                }

                string expected = WanCrypto.ComputeClientProof(device.Token, sessionId, devId, pubB64, clientNonceB64);
                if (!WanCrypto.VerifyProof(expected, proof))
                {
                    await SendTextMessageAsync(roomWs, """{"type":"sig_reject","reason":"配对凭证校验失败"}""", hsCts.Token);
                    return;
                }

                clientPub = Convert.FromBase64String(pubB64);
                clientNonce = Convert.FromBase64String(clientNonceB64);
                if (clientPub.Length != 32 || clientNonce.Length != 16) return;
                break;
            }

            if (device == null || clientPub == null || clientNonce == null) return;

            // Step 2: Generate ephemeral X25519 keypair, send sig_welcome, derive session keys
            var (hostPriv, hostPub) = WanCrypto.GenerateX25519KeyPair();
            var hostNonce = RandomNumberGenerator.GetBytes(16);
            string hostPubB64 = Convert.ToBase64String(hostPub);
            string hostNonceB64 = Convert.ToBase64String(hostNonce);
            string hostProof = WanCrypto.ComputeHostProof(device.Token, sessionId, getHostId(), hostPubB64, hostNonceB64, clientNonceB64);

            var keys = WanCrypto.DeriveSessionKeys(hostPriv, clientPub, device.Token, hostNonce, clientNonce, sessionId);

            string welcomeJson = RemoteDesktopFramePacket.WriteJson(w =>
            {
                w.WriteStartObject();
                w.WriteString("type", "sig_welcome");
                w.WriteString("hostId", getHostId());
                w.WriteString("hostName", getHostName());
                w.WriteString("hostPub", hostPubB64);
                w.WriteString("hostNonce", hostNonceB64);
                w.WriteString("authProof", hostProof);
                w.WriteEndObject();
            });
            await SendTextMessageAsync(roomWs, welcomeJson, hsCts.Token);

            // Fast path for persistent E2EE MobileHub control/telemetry tunnel (no STUN/UDP needed)
            if (string.Equals(kind, "control", StringComparison.OrdinalIgnoreCase))
            {
                if (serveControlTunnel != null)
                {
                    await RunE2eeControlTunnelAsync(roomWs, device, keys, outerCt);
                }
                return;
            }

            // Step 3: Gather UDP candidates via CloudHub STUN + backup STUN + local LAN IPs
            udp = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
            WanProtocol.ConfigureUdpSocket(udp);
            int localUdpPort = ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
            var myCandidates = new List<WanCandidate>();

            var srflx = await DiscoverReflexiveEndpointAsync(udp, roomUri.Host, serverUdpPort, extraStunServers, hsCts.Token);
            if (srflx != null)
                myCandidates.Add(new WanCandidate("srflx", srflx.Address.ToString(), srflx.Port));
            foreach (var ip in WanProtocol.GetLocalIpv4Addresses())
                myCandidates.Add(new WanCandidate("host", ip, localUdpPort));

            string candJson = RemoteDesktopFramePacket.WriteJson(w =>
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
            });
            await SendTextMessageAsync(roomWs, candJson, hsCts.Token);

            // Step 4: Concurrently receive peer candidates / relay trigger AND run 2.5s UDP hole-punching
            var peerCandidates = new ConcurrentBag<IPEndPoint>();
            bool relayRequested = false;
            int effectiveRelayKbps = maxRelayKbps;

            using var punchCts = CancellationTokenSource.CreateLinkedTokenSource(hsCts.Token);
            IPEndPoint? punchedPeer = null;

            var sigTask = Task.Run(async () =>
            {
                try
                {
                    while (!punchCts.IsCancellationRequested && roomWs.State == WebSocketState.Open)
                    {
                        var txt = await ReceiveTextMessageAsync(roomWs, punchCts.Token);
                        if (txt == null) break;
                        using var doc = JsonDocument.Parse(txt);
                        var root = doc.RootElement;
                        string t = root.TryGetProperty("type", out var tEl) ? tEl.GetString() ?? "" : "";
                        if (t == "sig_candidates" && root.TryGetProperty("candidates", out var arr) && arr.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var c in arr.EnumerateArray())
                            {
                                string ipStr = c.TryGetProperty("ip", out var iEl) ? iEl.GetString() ?? "" : "";
                                int port = c.TryGetProperty("port", out var pEl) && pEl.TryGetInt32(out var pv) ? pv : 0;
                                if (IPAddress.TryParse(ipStr, out var ip) && port is > 0 and <= 65535)
                                    peerCandidates.Add(new IPEndPoint(ip, port));
                            }
                        }
                        else if (t == "relay_active")
                        {
                            relayRequested = true;
                            if (root.TryGetProperty("maxBitrateKbps", out var kEl) && kEl.TryGetInt32(out var kv) && kv > 0)
                                effectiveRelayKbps = Math.Min(effectiveRelayKbps, kv);
                            punchCts.Cancel();
                            return;
                        }
                        else if (t == "peer_left")
                        {
                            punchCts.Cancel();
                            return;
                        }
                    }
                }
                catch { }
            }, punchCts.Token);

            var punchTask = Task.Run(async () =>
            {
                long punchNonce = 0;
                long deadline = Environment.TickCount64 + 2800;
                bool gotPong = false;

                var recvPunchTask = Task.Run(async () =>
                {
                    try
                    {
                        while (!punchCts.IsCancellationRequested)
                        {
                            var res = await udp.ReceiveAsync(punchCts.Token);
                            if (!WanProtocol.TryDecodeUdpPacket(
                                    res.Buffer,
                                    keys.SessionTag,
                                    WanProtocol.DirPunch,
                                    keys.PunchKey,
                                    out var pktType,
                                    out _,
                                    out var pPlain))
                            {
                                continue;
                            }

                            if (pktType == WanUdpPacketType.PunchPing)
                            {
                                punchedPeer ??= res.RemoteEndPoint;
                                ulong n = (ulong)Interlocked.Increment(ref punchNonce);
                                var pong = WanProtocol.EncodeUdpPacket(keys.SessionTag, WanUdpPacketType.PunchPong, n, WanProtocol.DirPunch, keys.PunchKey, pPlain);
                                await udp.SendAsync(pong, pong.Length, res.RemoteEndPoint);
                                // Also add observed endpoint so we punch back immediately
                                peerCandidates.Add(res.RemoteEndPoint);
                            }
                            else if (pktType == WanUdpPacketType.PunchPong)
                            {
                                punchedPeer = res.RemoteEndPoint;
                                gotPong = true;
                                punchCts.Cancel();
                                return;
                            }
                        }
                    }
                    catch { }
                }, punchCts.Token);

                try
                {
                    while (!punchCts.IsCancellationRequested && Environment.TickCount64 < deadline && !gotPong)
                    {
                        var targets = peerCandidates.Distinct().ToArray();
                        if (targets.Length > 0)
                        {
                            var pingBody = new byte[9];
                            BinaryPrimitives.WriteInt64BigEndian(pingBody.AsSpan(0, 8), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                            pingBody[8] = 1; // host
                            foreach (var ep in targets)
                            {
                                ulong n = (ulong)Interlocked.Increment(ref punchNonce);
                                var pkt = WanProtocol.EncodeUdpPacket(keys.SessionTag, WanUdpPacketType.PunchPing, n, WanProtocol.DirPunch, keys.PunchKey, pingBody);
                                try { await udp.SendAsync(pkt, pkt.Length, ep); } catch { }
                            }
                        }
                        await Task.Delay(120, punchCts.Token);
                    }
                }
                catch { }
                finally
                {
                    try { await recvPunchTask.WaitAsync(TimeSpan.FromMilliseconds(150)); } catch { }
                }
            }, punchCts.Token);

            await Task.WhenAny(punchTask, sigTask);
            if (punchedPeer == null && !relayRequested)
            {
                // Punch timed out -> enter CloudHub fallback relay
                try
                {
                    if (roomWs.State == WebSocketState.Open)
                        await SendTextMessageAsync(roomWs, """{"type":"enter_relay"}""", hsCts.Token);
                }
                catch { }
                try { await sigTask.WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
            }
            else
            {
                try { punchCts.Cancel(); } catch { }
                try { await Task.WhenAll(punchTask, sigTask).WaitAsync(TimeSpan.FromMilliseconds(300)); } catch { }
            }

            // Step 5: Launch RemoteDesktopService on the chosen transport!
            if (punchedPeer != null && !relayRequested)
            {
                try
                {
                    if (roomWs.State == WebSocketState.Open)
                    {
                        await SendTextMessageAsync(roomWs, """{"type":"p2p_established"}""", CancellationToken.None);
                        using var closeCts = new CancellationTokenSource(300);
                        await roomWs.CloseAsync(WebSocketCloseStatus.NormalClosure, "p2p_ready", closeCts.Token);
                    }
                }
                catch { }

                transferredUdp = true;
                await using var p2pTransport = new UdpP2pDesktopTransport(
                    transportId: $"p2p_{sessionId[..Math.Min(8, sessionId.Length)]}",
                    deviceId: device.Id,
                    deviceName: device.Name,
                    udp: udp,
                    peerEndPoint: punchedPeer,
                    keys: keys);

                await remoteDesktop.RunSessionAsync(p2pTransport, getAllowRemoteControl, getHostId(), getHostName(), outerCt);
            }
            else if (relayRequested && roomWs.State == WebSocketState.Open)
            {
                transferredSocket = true;
                await using var relayTransport = new RelayDesktopTransport(
                    transportId: $"relay_{sessionId[..Math.Min(8, sessionId.Length)]}",
                    deviceId: device.Id,
                    deviceName: device.Name,
                    remoteAddress: roomUri.Host,
                    socket: roomWs,
                    keys: keys,
                    maxRelayKbps: effectiveRelayKbps);

                await remoteDesktop.RunSessionAsync(relayTransport, getAllowRemoteControl, getHostId(), getHostName(), outerCt);
            }
        }
        finally
        {
            if (!transferredUdp)
            {
                try { udp?.Dispose(); } catch { }
            }
            if (!transferredSocket)
            {
                try { roomWs.Dispose(); } catch { }
            }
        }
    }

    async Task RunE2eeControlTunnelAsync(
        ClientWebSocket roomWs,
        TrustedMobileDevice device,
        WanSessionKeys keys,
        CancellationToken outerCt)
    {
        using var sendLock = new SemaphoreSlim(1, 1);
        long sendNonce = 0;

        // Immediately enter CloudHub binary E2EE relay mode for lightweight control JSON
        await SendTextMessageAsync(roomWs, """{"type":"enter_relay"}""", outerCt);

        var incoming = Channel.CreateBounded<string>(new BoundedChannelOptions(64)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = true
        });
        var incomingVoice = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(64)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = true
        });
        var incomingFile = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(24)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = true
        });

        using var tunnelCts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
        var ct = tunnelCts.Token;

        async Task SendEncryptedJsonAsync(string json, CancellationToken sendCt)
        {
            if (roomWs.State != WebSocketState.Open) return;
            ulong nonce = (ulong)Interlocked.Increment(ref sendNonce);
            var env = WanProtocol.EncodeRelayEnvelope(
                keys.SessionTag,
                WanProtocol.RelayChannelControl,
                nonce,
                WanProtocol.DirHostToClient,
                keys.HostToClientKey,
                Encoding.UTF8.GetBytes(json));
            await sendLock.WaitAsync(sendCt);
            try
            {
                if (roomWs.State == WebSocketState.Open)
                    await roomWs.SendAsync(env, WebSocketMessageType.Binary, true, sendCt);
            }
            finally { sendLock.Release(); }
        }

        async Task SendEncryptedFileAsync(byte[] fileFrame, CancellationToken sendCt)
        {
            if (roomWs.State != WebSocketState.Open) return;
            ulong nonce = (ulong)Interlocked.Increment(ref sendNonce);
            var env = WanProtocol.EncodeRelayEnvelope(
                keys.SessionTag,
                WanProtocol.RelayChannelFile,
                nonce,
                WanProtocol.DirHostToClient,
                keys.HostToClientKey,
                fileFrame);
            await sendLock.WaitAsync(sendCt);
            try
            {
                if (roomWs.State == WebSocketState.Open)
                    await roomWs.SendAsync(env, WebSocketMessageType.Binary, true, sendCt);
            }
            finally { sendLock.Release(); }
        }

        var recvTask = Task.Run(async () =>
        {
            var buf = new byte[32 * 1024];
            using var ms = new MemoryStream();
            try
            {
                while (!ct.IsCancellationRequested && roomWs.State == WebSocketState.Open)
                {
                    ms.SetLength(0);
                    WebSocketReceiveResult res;
                    do
                    {
                        res = await roomWs.ReceiveAsync(buf, ct);
                        if (res.MessageType == WebSocketMessageType.Close) return;
                        if (ms.Length + res.Count <= 4 * 1024 * 1024)
                            ms.Write(buf, 0, res.Count);
                    } while (!res.EndOfMessage);

                    if (res.MessageType == WebSocketMessageType.Text)
                    {
                        string txt = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                        if (txt.Contains("\"peer_left\"", StringComparison.Ordinal)) return;
                        continue;
                    }

                    var span = ms.GetBuffer().AsSpan(0, (int)ms.Length);
                    if (WanProtocol.TryDecodeRelayEnvelope(
                            span,
                            keys.SessionTag,
                            WanProtocol.DirClientToHost,
                            keys.ClientToHostKey,
                            out byte channel,
                            out var plain))
                    {
                        if (channel == WanProtocol.RelayChannelControl)
                            incoming.Writer.TryWrite(Encoding.UTF8.GetString(plain));
                        else if (channel == WanProtocol.RelayChannelVoice && plain.Length >= 2)
                            incomingVoice.Writer.TryWrite(plain);
                        else if (channel == WanProtocol.RelayChannelFile && plain.Length >= 6)
                            await incomingFile.Writer.WriteAsync(plain, ct);
                    }
                }
            }
            catch { }
            finally
            {
                incoming.Writer.TryComplete();
                incomingVoice.Writer.TryComplete();
                incomingFile.Writer.TryComplete();
                try { tunnelCts.Cancel(); } catch { }
            }
        }, ct);

        try
        {
            await serveControlTunnel!(device, SendEncryptedJsonAsync, SendEncryptedFileAsync, incoming.Reader, incomingVoice.Reader, incomingFile.Reader, ct);
        }
        catch { }
        finally
        {
            try { tunnelCts.Cancel(); } catch { }
            try { await recvTask.WaitAsync(TimeSpan.FromMilliseconds(400)); } catch { }
        }
    }

    static async Task<IPEndPoint?> DiscoverReflexiveEndpointAsync(
        UdpClient udp,
        string relayHost,
        int serverUdpPort,
        List<string> extraStunServers,
        CancellationToken ct)
    {
        var targets = new List<(string Host, int Port)>();
        if (!string.IsNullOrWhiteSpace(relayHost) && serverUdpPort > 0)
            targets.Add((relayHost, serverUdpPort));
        foreach (var entry in extraStunServers)
        {
            var parts = entry.Split(':');
            if (parts.Length == 2 && int.TryParse(parts[1], out int p) && p > 0)
                targets.Add((parts[0].Trim(), p));
        }
        if (targets.Count == 0)
        {
            targets.Add(("stun.miwifi.com", 3478));
            targets.Add(("stun.cloudflare.com", 3478));
        }

        foreach (var (host, port) in targets)
        {
            var ep = await WanProtocol.QueryStunAsync(udp, host, port, timeoutMs: 700, ct);
            if (ep != null) return ep;
        }
        return null;
    }

    internal static bool TryBuildWebSocketUri(string rawBaseUrl, string pathAndQuery, out Uri wsUri)
    {
        wsUri = null!;
        var trimmed = (rawBaseUrl ?? "").Trim().TrimEnd('/');
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var httpUri)) return false;
        if (httpUri.Scheme is not ("http" or "https" or "ws" or "wss")) return false;
        string wsScheme = httpUri.Scheme is "https" or "wss" ? "wss" : "ws";
        var basePart = $"{wsScheme}://{httpUri.Host}{(httpUri.IsDefaultPort ? "" : ":" + httpUri.Port)}{httpUri.AbsolutePath.TrimEnd('/')}";
        return Uri.TryCreate(basePart + pathAndQuery, UriKind.Absolute, out wsUri!);
    }

    static Task SendTextMessageAsync(ClientWebSocket ws, string json, CancellationToken ct) =>
        ws.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, ct);

    static async Task<string?> ReceiveTextMessageAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buf = new byte[16 * 1024];
        using var ms = new MemoryStream();
        while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            var res = await ws.ReceiveAsync(buf, ct);
            if (res.MessageType == WebSocketMessageType.Close) return null;
            if (res.MessageType != WebSocketMessageType.Text) continue;
            ms.Write(buf, 0, res.Count);
            if (ms.Length > 256 * 1024) return null;
            if (res.EndOfMessage)
                return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
        }
        return null;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        StopLoop();
        hostSendLock.Dispose();
    }
}
