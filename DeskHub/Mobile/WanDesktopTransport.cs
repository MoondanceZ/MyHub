using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;

namespace DeskHub.Mobile;

/// <summary>
/// Encrypted UDP P2P transport (wan_direct):
/// - Reliable lightweight ARQ for JSON control messages (zero TCP head-of-line blocking)
/// - MTU-safe video sharding + XOR FEC (1 parity per 6 shards) + NACK->IDR fast recovery
/// - Per-datagram ChaCha20-Poly1305 AEAD using X25519+pairToken derived session keys
/// </summary>
internal sealed class UdpP2pDesktopTransport : IRemoteDesktopTransport
{
    const int CtrlFragPayloadMax = 1040;
    const int IdleTimeoutMs = 12_000;

    readonly UdpClient udp;
    readonly WanSessionKeys keys;
    readonly Action? onDispose;
    IPEndPoint peerEndPoint;
    readonly object peerGate = new();

    readonly Channel<string> controlOutbox = Channel.CreateBounded<string>(new BoundedChannelOptions(64)
    {
        FullMode = BoundedChannelFullMode.DropOldest,
        SingleReader = true,
    });
    readonly Channel<byte[]> audioOutbox = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(8)
    {
        FullMode = BoundedChannelFullMode.DropOldest,
        SingleReader = true,
    });
    readonly Channel<string> controlInbox = Channel.CreateBounded<string>(new BoundedChannelOptions(128)
    {
        FullMode = BoundedChannelFullMode.DropOldest,
    });

    const int MaxVideoQueueDepth = 4;
    readonly object videoGate = new();
    readonly Queue<(byte[] Packet, bool IsKeyFrame)> videoQueue = new(MaxVideoQueueDepth);
    readonly SemaphoreSlim sendSignal = new(0, int.MaxValue);

    sealed class PendingCtrlEntry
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

    readonly ConcurrentDictionary<uint, PendingCtrlEntry> unackedCtrl = new();
    readonly Dictionary<uint, IncomingCtrlFragSlot> incomingCtrlFrags = [];
    readonly HashSet<uint> seenReliableClientSeqs = [];
    uint nextCtrlSeq;
    uint lastClientCtrlSeq;
    uint lastUnreliableCtrlSeq;
    uint nextFrameId;
    long sendNonce;
    long lastPeerRxMs = Environment.TickCount64;
    long lastNackInjectMs;
    int lastVideoSendMs;
    int pendingVideoNacks;

    Task sendTask = Task.CompletedTask;
    Task recvTask = Task.CompletedTask;
    Task maintTask = Task.CompletedTask;
    int disposed;

    internal UdpP2pDesktopTransport(
        string transportId,
        string deviceId,
        string deviceName,
        UdpClient udp,
        IPEndPoint peerEndPoint,
        WanSessionKeys keys,
        Action? onDispose = null)
    {
        TransportId = transportId;
        DeviceId = deviceId;
        DeviceName = deviceName;
        this.udp = udp;
        this.peerEndPoint = peerEndPoint;
        this.keys = keys;
        this.onDispose = onDispose;
        RemoteAddress = peerEndPoint.ToString();
    }

    public string TransportId { get; }
    public string TransportKind => "wan_direct";
    public string DeviceId { get; }
    public string DeviceName { get; }
    public string RemoteAddress { get; }
    public int? MaxBitrateKbps => 14000; // Allow crisp 2K/1080p over direct UDP while avoiding home uplink saturation
    public int PendingVideoCount { get { lock (videoGate) return videoQueue.Count; } }
    public int LastVideoSendMs => Volatile.Read(ref lastVideoSendMs);
    public int ConsumeVideoNackCount() => Interlocked.Exchange(ref pendingVideoNacks, 0);
    public void ClearPendingVideo() { lock (videoGate) videoQueue.Clear(); }
    public bool IsOpen => Volatile.Read(ref disposed) == 0;

    IPEndPoint CurrentPeer { get { lock (peerGate) return peerEndPoint; } }

    public bool TryEnqueueControl(string json)
    {
        if (!IsOpen) return false;
        bool ok = controlOutbox.Writer.TryWrite(json);
        if (ok) sendSignal.Release();
        return ok;
    }

    public bool TryEnqueueAudio(byte[] packet)
    {
        if (!IsOpen) return false;
        bool ok = audioOutbox.Writer.TryWrite(packet);
        if (ok) sendSignal.Release();
        return ok;
    }

    public bool TryEnqueueVideo(byte[] packet, bool isKeyFrame)
    {
        if (!IsOpen) return false;
        lock (videoGate)
        {
            if (isKeyFrame)
            {
                videoQueue.Clear();
                videoQueue.Enqueue((packet, true));
            }
            else
            {
                if (videoQueue.Count >= MaxVideoQueueDepth) return false;
                videoQueue.Enqueue((packet, false));
            }
        }
        sendSignal.Release();
        return true;
    }

    public void StartSendLoop(CancellationToken ct)
    {
        sendTask = Task.Run(() => SendLoopAsync(ct), ct);
        recvTask = Task.Run(() => RecvLoopAsync(ct), ct);
        maintTask = Task.Run(() => MaintenanceLoopAsync(ct), ct);
    }

    public async Task<string?> ReceiveControlAsync(CancellationToken ct)
    {
        try
        {
            while (await controlInbox.Reader.WaitToReadAsync(ct))
            {
                if (controlInbox.Reader.TryRead(out var msg))
                    return msg;
            }
        }
        catch { }
        return null;
    }

    async Task SendUdpEncryptedAsync(WanUdpPacketType type, ReadOnlyMemory<byte> plaintext)
    {
        if (!IsOpen) return;
        ulong nonce = (ulong)Interlocked.Increment(ref sendNonce);
        int totalLen = WanProtocol.UdpHeaderSize + plaintext.Length + WanCrypto.TagSize;
        byte[] rented = ArrayPool<byte>.Shared.Rent(totalLen);
        try
        {
            WanProtocol.EncodeUdpPacketInto(keys.SessionTag, type, nonce, WanProtocol.DirHostToClient, keys.HostToClientKey, plaintext.Span, rented);
            await udp.SendAsync(new ReadOnlyMemory<byte>(rented, 0, totalLen), CurrentPeer);
        }
        catch { }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    async Task DrainControlAndAudioAsync()
    {
        while (controlOutbox.Reader.TryRead(out var json))
        {
            if (!IsOpen) return;
            await SendReliableControlAsync(json);
        }

        while (audioOutbox.Reader.TryRead(out var audio))
        {
            if (!IsOpen) return;
            await SendUdpEncryptedAsync(WanUdpPacketType.AudioData, audio);
        }
    }

    static void PaceMicroseconds(int microseconds)
    {
        if (microseconds <= 0) return;
        long start = Stopwatch.GetTimestamp();
        long targetTicks = (long)(Stopwatch.Frequency * (microseconds / 1_000_000.0));
        while (Stopwatch.GetTimestamp() - start < targetTicks)
            Thread.SpinWait(20);
    }

    async Task SendLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && IsOpen)
            {
                await sendSignal.WaitAsync(ct);

                await DrainControlAndAudioAsync();
                if (!IsOpen) return;

                byte[]? video = null;
                bool isKey = false;
                lock (videoGate)
                {
                    if (videoQueue.Count > 0)
                        (video, isKey) = videoQueue.Dequeue();
                }

                if (video != null && IsOpen)
                {
                    long frameStart = Stopwatch.GetTimestamp();
                    uint fid = Interlocked.Increment(ref nextFrameId);
                    var shards = WanProtocol.SplitVideoFrameWithFec(fid, isKey, video);
                    // Sub-millisecond micro-pacing (200us per 12 shards, total pacing capped at <= 6ms)
                    // avoids Windows Task.Delay(1) 15.6ms sleep stalls while preventing NAT/router burst tail-drops.
                    int totalSlices = shards.Count > 18 ? (shards.Count - 1) / 12 : 0;
                    int slicePauseUs = totalSlices > 0 ? Math.Clamp(6000 / totalSlices, 60, 220) : 0;
                    int burst = 0;
                    foreach (var (pktType, payload) in shards)
                    {
                        if (!IsOpen || ct.IsCancellationRequested) return;
                        await SendUdpEncryptedAsync(pktType, payload);
                        if (++burst % 12 == 0 && slicePauseUs > 0 && burst < shards.Count)
                        {
                            // Keep RTT pings & audio flowing even during large 2K/4K IDR bursts
                            await DrainControlAndAudioAsync();
                            PaceMicroseconds(slicePauseUs);
                        }
                    }
                    int elapsedMs = (int)Stopwatch.GetElapsedTime(frameStart).TotalMilliseconds;
                    Volatile.Write(ref lastVideoSendMs, elapsedMs);
                }
            }
        }
        catch { }
    }

    async Task SendReliableControlAsync(string json)
    {
        var utf8 = Encoding.UTF8.GetBytes(json);
        uint seq = Interlocked.Increment(ref nextCtrlSeq);
        int fragCount = Math.Max(1, (utf8.Length + CtrlFragPayloadMax - 1) / CtrlFragPayloadMax);
        if (fragCount > 250) return;

        var entry = new PendingCtrlEntry { Seq = seq, LastSentMs = Environment.TickCount64 };
        uint ackSnapshot = Volatile.Read(ref lastClientCtrlSeq);

        for (int i = 0; i < fragCount; i++)
        {
            int offset = i * CtrlFragPayloadMax;
            int len = Math.Min(CtrlFragPayloadMax, utf8.Length - offset);
            var payload = new byte[10 + len];
            BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(0, 4), seq);
            BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(4, 4), ackSnapshot);
            payload[8] = (byte)i;
            payload[9] = (byte)fragCount;
            Buffer.BlockCopy(utf8, offset, payload, 10, len);
            entry.Payloads.Add(payload);
        }

        // Insert BEFORE sending so fast LAN/low-RTT ACKs never race ahead of dictionary insertion.
        unackedCtrl[seq] = entry;
        foreach (var payload in entry.Payloads)
            await SendUdpEncryptedAsync(WanUdpPacketType.CtrlData, payload);
    }

    async Task RecvLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && IsOpen)
            {
                var res = await udp.ReceiveAsync(ct);
                if (!WanProtocol.TryDecodeUdpPacket(
                        res.Buffer,
                        keys.SessionTag,
                        WanProtocol.DirClientToHost,
                        keys.ClientToHostKey,
                        out var pktType,
                        out _,
                        out var plain))
                {
                    // Also answer late punch pings so client confirms path cleanly
                    if (WanProtocol.TryDecodeUdpPacket(res.Buffer, keys.SessionTag, WanProtocol.DirPunch, keys.PunchKey, out var punchType, out _, out var pPlain) &&
                        punchType == WanUdpPacketType.PunchPing)
                    {
                        Volatile.Write(ref lastPeerRxMs, Environment.TickCount64);
                        ulong nonce = (ulong)Interlocked.Increment(ref sendNonce);
                        var pong = WanProtocol.EncodeUdpPacket(keys.SessionTag, WanUdpPacketType.PunchPong, nonce, WanProtocol.DirPunch, keys.PunchKey, pPlain);
                        try { await udp.SendAsync(pong, pong.Length, res.RemoteEndPoint); } catch { }
                    }
                    continue;
                }

                Volatile.Write(ref lastPeerRxMs, Environment.TickCount64);
                lock (peerGate) peerEndPoint = res.RemoteEndPoint;

                switch (pktType)
                {
                    case WanUdpPacketType.CtrlData:
                        await HandleIncomingCtrlAsync(plain);
                        break;
                    case WanUdpPacketType.CtrlUnreliable:
                        HandleIncomingUnreliableCtrl(plain);
                        break;
                    case WanUdpPacketType.CtrlAck:
                        if (plain.Length >= 4)
                            AckExact(BinaryPrimitives.ReadUInt32BigEndian(plain.AsSpan(0, 4)));
                        break;
                    case WanUdpPacketType.VideoNack:
                        if (plain.Length >= 5 && plain[4] == 1)
                        {
                            Interlocked.Increment(ref pendingVideoNacks);
                            long now = Environment.TickCount64;
                            if (now - Volatile.Read(ref lastNackInjectMs) >= 180)
                            {
                                Volatile.Write(ref lastNackInjectMs, now);
                                controlInbox.Writer.TryWrite("""{"type":"request_keyframe"}""");
                            }
                        }
                        break;
                    case WanUdpPacketType.KeepAlive:
                        // Already updated lastPeerRxMs
                        break;
                }
            }
        }
        catch { }
        finally
        {
            controlInbox.Writer.TryComplete();
        }
    }

    void HandleIncomingUnreliableCtrl(byte[] plain)
    {
        // Layout: [4B BE unreliableSeq][UTF-8 JSON]
        if (plain.Length <= 4) return;
        uint seq = BinaryPrimitives.ReadUInt32BigEndian(plain.AsSpan(0, 4));
        if (seq <= lastUnreliableCtrlSeq && lastUnreliableCtrlSeq - seq < 10000) return;
        lastUnreliableCtrlSeq = seq;
        string json = Encoding.UTF8.GetString(plain, 4, plain.Length - 4);
        controlInbox.Writer.TryWrite(json);
    }

    async Task HandleIncomingCtrlAsync(byte[] plain)
    {
        if (plain.Length < 10) return;
        uint seq = BinaryPrimitives.ReadUInt32BigEndian(plain.AsSpan(0, 4));
        uint peerAck = BinaryPrimitives.ReadUInt32BigEndian(plain.AsSpan(4, 4));
        int fragIdx = plain[8];
        int fragCount = plain[9];
        if (peerAck > 0) AckUpTo(peerAck);
        if (fragCount <= 0 || fragIdx >= fragCount) return;

        // Always send exact-seq ACK immediately (idempotent)
        var ack = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(ack, seq);
        await SendUdpEncryptedAsync(WanUdpPacketType.CtrlAck, ack);

        // Allow small out-of-order window (up to 64 reliable packets) so reordering never drops clicks/keys
        uint watermark = Volatile.Read(ref lastClientCtrlSeq);
        if (seq <= watermark || seenReliableClientSeqs.Contains(seq)) return;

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
            for (int i = 0; i < fragCount; i++)
                if (slot.Frags[i] == null) return;

            incomingCtrlFrags.Remove(seq);
            using var ms = new MemoryStream();
            foreach (var f in slot.Frags) ms.Write(f!);
            json = Encoding.UTF8.GetString(ms.ToArray());
        }

        // Advance contiguous watermark when possible, retaining out-of-order seqs in dedup set
        if (seq == watermark + 1)
        {
            watermark = seq;
            while (seenReliableClientSeqs.Remove(watermark + 1))
                watermark++;
            Volatile.Write(ref lastClientCtrlSeq, watermark);
        }
        else
        {
            seenReliableClientSeqs.Add(seq);
            if (seenReliableClientSeqs.Count > 64)
            {
                uint minAllowed = seq > 64 ? seq - 64 : 0;
                seenReliableClientSeqs.RemoveWhere(s => s <= minAllowed);
                if (minAllowed > watermark) Volatile.Write(ref lastClientCtrlSeq, minAllowed);
            }
        }

        // Prune abandoned multi-fragment control entries (> 5s old)
        if (incomingCtrlFrags.Count > 0)
        {
            long now = Environment.TickCount64;
            List<uint>? staleFrags = null;
            foreach (var kv in incomingCtrlFrags)
            {
                if (now - kv.Value.CreatedAtMs > 5000)
                {
                    staleFrags ??= [];
                    staleFrags.Add(kv.Key);
                }
            }
            if (staleFrags != null)
            {
                foreach (var k in staleFrags) incomingCtrlFrags.Remove(k);
            }
        }

        controlInbox.Writer.TryWrite(json);
    }

    void AckExact(uint ackSeq)
    {
        unackedCtrl.TryRemove(ackSeq, out _);
    }

    void AckUpTo(uint ackSeq)
    {
        foreach (var k in unackedCtrl.Keys)
        {
            if (k <= ackSeq) unackedCtrl.TryRemove(k, out _);
        }
    }

    async Task MaintenanceLoopAsync(CancellationToken ct)
    {
        long lastKeepAlive = Environment.TickCount64;
        try
        {
            while (!ct.IsCancellationRequested && IsOpen)
            {
                await Task.Delay(80, ct);
                long now = Environment.TickCount64;

                if (now - Volatile.Read(ref lastPeerRxMs) > IdleTimeoutMs)
                {
                    controlInbox.Writer.TryComplete();
                    return;
                }

                // Retransmit unacked reliable control messages
                foreach (var kv in unackedCtrl)
                {
                    var entry = kv.Value;
                    if (now - entry.LastSentMs < 90) continue;
                    if (++entry.Retries > 25)
                    {
                        unackedCtrl.TryRemove(kv.Key, out _);
                        continue;
                    }
                    entry.LastSentMs = now;
                    foreach (var payload in entry.Payloads)
                    {
                        await SendUdpEncryptedAsync(WanUdpPacketType.CtrlData, payload);
                    }
                }

                if (now - lastKeepAlive >= 2500)
                {
                    lastKeepAlive = now;
                    var ka = new byte[8];
                    BinaryPrimitives.WriteInt64BigEndian(ka, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                    await SendUdpEncryptedAsync(WanUdpPacketType.KeepAlive, ka);
                }
            }
        }
        catch { }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        controlOutbox.Writer.TryComplete();
        audioOutbox.Writer.TryComplete();
        controlInbox.Writer.TryComplete();
        try { sendSignal.Release(); } catch { }
        try { udp.Dispose(); } catch { }
        try { await Task.WhenAll(sendTask, recvTask, maintTask).WaitAsync(TimeSpan.FromMilliseconds(500)); } catch { }
        try { sendSignal.Dispose(); } catch { }
        try { onDispose?.Invoke(); } catch { }
    }
}

/// <summary>
/// End-to-end encrypted CloudHub fallback relay transport (wan_relay).
/// Reuses the existing CloudHub session WebSocket after entering relay mode and enforces a server-safe bitrate cap.
/// </summary>
internal sealed class RelayDesktopTransport : IRemoteDesktopTransport
{
    readonly WebSocket socket;
    readonly WanSessionKeys keys;
    readonly Action? onDispose;
    readonly Channel<string> controlOutbox = Channel.CreateBounded<string>(new BoundedChannelOptions(64)
    {
        FullMode = BoundedChannelFullMode.DropOldest,
        SingleReader = true,
    });
    readonly Channel<byte[]> audioOutbox = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(8)
    {
        FullMode = BoundedChannelFullMode.DropOldest,
        SingleReader = true,
    });
    const int MaxVideoQueueDepth = 4;
    readonly object videoGate = new();
    readonly Queue<(byte[] Packet, bool IsKeyFrame)> videoQueue = new(MaxVideoQueueDepth);
    readonly SemaphoreSlim sendSignal = new(0, int.MaxValue);
    readonly byte[] recvBuf = new byte[64 * 1024];
    readonly MemoryStream recvStream = new();
    long sendNonce;
    int lastVideoSendMs;
    Task sendTask = Task.CompletedTask;
    int disposed;

    internal RelayDesktopTransport(
        string transportId,
        string deviceId,
        string deviceName,
        string remoteAddress,
        WebSocket socket,
        WanSessionKeys keys,
        int maxRelayKbps,
        Action? onDispose = null)
    {
        TransportId = transportId;
        DeviceId = deviceId;
        DeviceName = deviceName;
        RemoteAddress = remoteAddress;
        this.socket = socket;
        this.keys = keys;
        MaxBitrateKbps = Math.Clamp(maxRelayKbps, 800, 12000);
        this.onDispose = onDispose;
    }

    public string TransportId { get; }
    public string TransportKind => "wan_relay";
    public string DeviceId { get; }
    public string DeviceName { get; }
    public string RemoteAddress { get; }
    public int? MaxBitrateKbps { get; }
    public int PendingVideoCount { get { lock (videoGate) return videoQueue.Count; } }
    public int LastVideoSendMs => Volatile.Read(ref lastVideoSendMs);
    public void ClearPendingVideo() { lock (videoGate) videoQueue.Clear(); }
    public bool IsOpen => Volatile.Read(ref disposed) == 0 && socket.State == WebSocketState.Open;

    public bool TryEnqueueControl(string json)
    {
        if (!IsOpen) return false;
        bool ok = controlOutbox.Writer.TryWrite(json);
        if (ok) sendSignal.Release();
        return ok;
    }

    public bool TryEnqueueAudio(byte[] packet)
    {
        if (!IsOpen) return false;
        bool ok = audioOutbox.Writer.TryWrite(packet);
        if (ok) sendSignal.Release();
        return ok;
    }

    public bool TryEnqueueVideo(byte[] packet, bool isKeyFrame)
    {
        if (!IsOpen) return false;
        lock (videoGate)
        {
            if (isKeyFrame)
            {
                videoQueue.Clear();
                videoQueue.Enqueue((packet, true));
            }
            else
            {
                if (videoQueue.Count >= MaxVideoQueueDepth) return false;
                videoQueue.Enqueue((packet, false));
            }
        }
        sendSignal.Release();
        return true;
    }

    public void StartSendLoop(CancellationToken ct)
    {
        sendTask = Task.Run(() => SendLoopAsync(ct), ct);
    }

    async Task SendRelayEnvelopePooledAsync(byte channel, ReadOnlyMemory<byte> plaintext, CancellationToken ct)
    {
        ulong nonce = (ulong)Interlocked.Increment(ref sendNonce);
        int totalLen = WanProtocol.UdpHeaderSize + plaintext.Length + WanCrypto.TagSize;
        byte[] rented = ArrayPool<byte>.Shared.Rent(totalLen);
        try
        {
            WanProtocol.EncodeRelayEnvelopeInto(
                keys.SessionTag,
                channel,
                nonce,
                WanProtocol.DirHostToClient,
                keys.HostToClientKey,
                plaintext.Span,
                rented);
            await socket.SendAsync(new ReadOnlyMemory<byte>(rented, 0, totalLen), WebSocketMessageType.Binary, true, ct);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    async Task SendLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                await sendSignal.WaitAsync(ct);

                while (controlOutbox.Reader.TryRead(out var json))
                {
                    if (socket.State != WebSocketState.Open) return;
                    await SendRelayEnvelopePooledAsync(WanProtocol.RelayChannelControl, Encoding.UTF8.GetBytes(json), ct);
                }

                while (audioOutbox.Reader.TryRead(out var audio))
                {
                    if (socket.State != WebSocketState.Open) return;
                    await SendRelayEnvelopePooledAsync(WanProtocol.RelayChannelAudio, audio, ct);
                }

                byte[]? video = null;
                lock (videoGate)
                {
                    if (videoQueue.Count > 0)
                        video = videoQueue.Dequeue().Packet;
                }
                if (video != null && socket.State == WebSocketState.Open)
                {
                    long t0 = Stopwatch.GetTimestamp();
                    await SendRelayEnvelopePooledAsync(WanProtocol.RelayChannelVideo, video, ct);
                    int elapsedMs = (int)Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                    Volatile.Write(ref lastVideoSendMs, elapsedMs);
                }
            }
        }
        catch { }
    }

    public async Task<string?> ReceiveControlAsync(CancellationToken ct)
    {
        recvStream.SetLength(0);
        try
        {
            while (!ct.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                var res = await socket.ReceiveAsync(recvBuf, ct);
                if (res.MessageType == WebSocketMessageType.Close) return null;
                if (res.MessageType == WebSocketMessageType.Text)
                {
                    // CloudHub room notifications like peer_left
                    recvStream.Write(recvBuf, 0, res.Count);
                    if (!res.EndOfMessage) continue;
                    string txt = Encoding.UTF8.GetString(recvStream.GetBuffer(), 0, (int)recvStream.Length);
                    recvStream.SetLength(0);
                    if (txt.Contains("\"peer_left\"", StringComparison.Ordinal)) return null;
                    continue;
                }

                recvStream.Write(recvBuf, 0, res.Count);
                if (recvStream.Length > 6 * 1024 * 1024)
                {
                    recvStream.SetLength(0);
                    continue;
                }
                if (!res.EndOfMessage) continue;

                var span = recvStream.GetBuffer().AsSpan(0, (int)recvStream.Length);
                bool ok = WanProtocol.TryDecodeRelayEnvelope(
                    span,
                    keys.SessionTag,
                    WanProtocol.DirClientToHost,
                    keys.ClientToHostKey,
                    out byte channel,
                    out var plain);
                recvStream.SetLength(0);

                if (ok && channel == WanProtocol.RelayChannelControl)
                {
                    return Encoding.UTF8.GetString(plain);
                }
            }
        }
        catch { }
        return null;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        controlOutbox.Writer.TryComplete();
        audioOutbox.Writer.TryComplete();
        try { sendSignal.Release(); } catch { }
        try
        {
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var closeCts = new CancellationTokenSource(400);
                await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "session_end", closeCts.Token);
            }
        }
        catch { }
        try { await sendTask.WaitAsync(TimeSpan.FromMilliseconds(500)); } catch { }
        try { socket.Dispose(); } catch { }
        try { sendSignal.Dispose(); } catch { }
        recvStream.Dispose();
        try { onDispose?.Invoke(); } catch { }
    }
}
