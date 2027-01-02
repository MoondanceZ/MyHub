using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace DeskHub.Mobile;

internal enum WanUdpPacketType : byte
{
    PunchPing = 0x01,
    PunchPong = 0x02,
    CtrlData = 0x10,
    CtrlAck = 0x11,
    CtrlUnreliable = 0x12, // High-frequency unreliable input (mouse_move/ping): separate seq space, no CtrlAck
    VideoShard = 0x20,
    VideoFec = 0x21,
    VideoNack = 0x22,
    AudioData = 0x28,
    KeepAlive = 0x30,
}

internal sealed record WanCandidate(string Kind, string Ip, int Port);

/// <summary>
/// Wire codec for RFC 5389 STUN discovery, encrypted UDP P2P datagrams,
/// XOR FEC video frame sharding/reassembly, and E2EE CloudHub relay envelopes.
/// </summary>
internal static class WanProtocol
{
    public const int UdpHeaderSize = 13; // 4B sessionTag + 1B type + 8B pktNonce
    public const int ShardHeaderSize = 15; // 4B frameId + 2B idx + 2B dataCount + 2B fecCount + 1B flags + 4B totalLen
    public const int ShardPayloadSize = 1140; // keeps total UDP datagram <= 1184B (well below 1280B MTU)
    public const int FecStripeSize = 6; // 1 XOR parity shard per up to 6 data shards (~16.7% overhead, 0ms single-loss recovery)

    public const byte DirHostToClient = 1;
    public const byte DirClientToHost = 2;
    public const byte DirPunch = 3;

    public const byte RelayChannelControl = 1;
    public const byte RelayChannelVideo = 2;
    public const byte RelayChannelVoice = 3;
    public const byte RelayChannelAudio = 4;
    public const byte RelayChannelFile = 5;

    const uint StunMagicCookie = 0x2112A442;
    const ushort StunBindingRequest = 0x0001;
    const ushort StunBindingResponse = 0x0101;
    const ushort StunAttrMappedAddress = 0x0001;
    const ushort StunAttrXorMappedAddress = 0x0020;

    // --- RFC 5389 STUN Client ---

    public static byte[] BuildStunBindingRequest(out byte[] txId12)
    {
        txId12 = RandomNumberGenerator.GetBytes(12);
        var req = new byte[20];
        BinaryPrimitives.WriteUInt16BigEndian(req.AsSpan(0, 2), StunBindingRequest);
        BinaryPrimitives.WriteUInt16BigEndian(req.AsSpan(2, 2), 0);
        BinaryPrimitives.WriteUInt32BigEndian(req.AsSpan(4, 4), StunMagicCookie);
        txId12.CopyTo(req.AsSpan(8, 12));
        return req;
    }

    public static bool TryParseStunBindingResponse(ReadOnlySpan<byte> data, ReadOnlySpan<byte> expectedTxId12, out IPEndPoint? endpoint)
    {
        endpoint = null;
        if (data.Length < 20) return false;
        ushort msgType = BinaryPrimitives.ReadUInt16BigEndian(data[..2]);
        ushort msgLen = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(2, 2));
        uint cookie = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(4, 4));
        if (msgType != StunBindingResponse || cookie != StunMagicCookie) return false;
        if (expectedTxId12.Length == 12 && !data.Slice(8, 12).SequenceEqual(expectedTxId12)) return false;

        int end = Math.Min(data.Length, 20 + msgLen);
        int pos = 20;
        IPEndPoint? fallbackMapped = null;

        while (pos + 4 <= end)
        {
            ushort attrType = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2));
            ushort attrLen = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos + 2, 2));
            int valStart = pos + 4;
            if (valStart + attrLen > end) break;

            if (attrType == StunAttrXorMappedAddress && attrLen >= 8)
            {
                byte family = data[valStart + 1];
                ushort xPort = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(valStart + 2, 2));
                int port = xPort ^ (int)(StunMagicCookie >> 16);
                if (family == 0x01 && attrLen >= 8)
                {
                    uint xIp = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(valStart + 4, 4));
                    var ipBytes = new byte[4];
                    BinaryPrimitives.WriteUInt32BigEndian(ipBytes, xIp ^ StunMagicCookie);
                    endpoint = new IPEndPoint(new IPAddress(ipBytes), port);
                    return true;
                }
            }
            else if (attrType == StunAttrMappedAddress && attrLen >= 8 && data[valStart + 1] == 0x01)
            {
                int port = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(valStart + 2, 2));
                var ip = new IPAddress(data.Slice(valStart + 4, 4));
                fallbackMapped = new IPEndPoint(ip, port);
            }

            pos = valStart + ((attrLen + 3) & ~3);
        }

        if (fallbackMapped != null)
        {
            endpoint = fallbackMapped;
            return true;
        }
        return false;
    }

    const int SioUdpConnReset = -1744830452;

    /// <summary>
    /// Configures large kernel UDP buffers (2 MB) and disables Windows SIO_UDP_CONNRESET
    /// so transient ICMP Port Unreachable responses during NAT hole-punching never kill the socket.
    /// </summary>
    public static void ConfigureUdpSocket(UdpClient udp, int bufferBytes = 2 * 1024 * 1024)
    {
        try { udp.Client.SendBufferSize = bufferBytes; } catch { }
        try { udp.Client.ReceiveBufferSize = bufferBytes; } catch { }
        try { udp.Client.IOControl((IOControlCode)SioUdpConnReset, [0, 0, 0, 0], null); } catch { }
    }

    public static async Task<IPEndPoint?> QueryStunAsync(
        UdpClient udp,
        string host,
        int port,
        int timeoutMs,
        CancellationToken ct)
    {
        try
        {
            var addrs = await Dns.GetHostAddressesAsync(host, ct);
            var ipv4 = addrs.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
            if (ipv4 == null) return null;

            var target = new IPEndPoint(ipv4, port);
            var req = BuildStunBindingRequest(out var txId);
            await udp.SendAsync(req, req.Length, target);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeoutMs);

            int resendDelayMs = Math.Max(200, timeoutMs / 2);
            bool resent = false;
            Task<UdpReceiveResult>? pendingRecv = null;

            while (!timeoutCts.IsCancellationRequested)
            {
                pendingRecv ??= udp.ReceiveAsync(timeoutCts.Token).AsTask();
                if (!resent)
                {
                    var delayTask = Task.Delay(resendDelayMs, timeoutCts.Token);
                    var done = await Task.WhenAny(pendingRecv, delayTask);
                    if (done == delayTask)
                    {
                        resent = true;
                        if (!timeoutCts.IsCancellationRequested)
                            await udp.SendAsync(req, req.Length, target);
                        continue;
                    }
                }

                var res = await pendingRecv;
                pendingRecv = null;
                if (TryParseStunBindingResponse(res.Buffer, txId, out var mapped) && mapped != null)
                    return mapped;
            }
        }
        catch { }
        return null;
    }

    public static List<string> GetLocalIpv4Addresses()
    {
        var result = new List<string>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var ip = ua.Address.ToString();
                    if (ip.StartsWith("169.254.") || ip.StartsWith("127.")) continue;
                    if (!result.Contains(ip)) result.Add(ip);
                }
            }
        }
        catch { }
        return result;
    }

    // --- Encrypted UDP Packet Framing ---

    public static int EncodeUdpPacketInto(
        uint sessionTag,
        WanUdpPacketType type,
        ulong pktNonce,
        byte direction,
        ReadOnlySpan<byte> key32,
        ReadOnlySpan<byte> plaintext,
        Span<byte> dest)
    {
        int totalLen = UdpHeaderSize + plaintext.Length + WanCrypto.TagSize;
        var header = dest[..UdpHeaderSize];
        BinaryPrimitives.WriteUInt32BigEndian(header[..4], sessionTag);
        header[4] = (byte)type;
        BinaryPrimitives.WriteUInt64BigEndian(header.Slice(5, 8), pktNonce);

        Span<byte> nonce12 = stackalloc byte[WanCrypto.NonceSize];
        WanCrypto.BuildNonce12(direction, pktNonce, nonce12);

        WanCrypto.EncryptInto(key32, nonce12, plaintext, header, dest.Slice(UdpHeaderSize, plaintext.Length + WanCrypto.TagSize));
        return totalLen;
    }

    public static byte[] EncodeUdpPacket(
        uint sessionTag,
        WanUdpPacketType type,
        ulong pktNonce,
        byte direction,
        ReadOnlySpan<byte> key32,
        ReadOnlySpan<byte> plaintext)
    {
        var datagram = new byte[UdpHeaderSize + plaintext.Length + WanCrypto.TagSize];
        EncodeUdpPacketInto(sessionTag, type, pktNonce, direction, key32, plaintext, datagram);
        return datagram;
    }

    public static bool TryDecodeUdpPacket(
        ReadOnlySpan<byte> datagram,
        uint expectedSessionTag,
        byte expectedDirection,
        ReadOnlySpan<byte> key32,
        out WanUdpPacketType type,
        out ulong pktNonce,
        out byte[] plaintext)
    {
        type = default;
        pktNonce = 0;
        plaintext = [];
        if (datagram.Length < UdpHeaderSize + WanCrypto.TagSize) return false;
        uint tag = BinaryPrimitives.ReadUInt32BigEndian(datagram[..4]);
        if (tag != expectedSessionTag) return false;

        type = (WanUdpPacketType)datagram[4];
        pktNonce = BinaryPrimitives.ReadUInt64BigEndian(datagram.Slice(5, 8));

        Span<byte> nonce12 = stackalloc byte[WanCrypto.NonceSize];
        WanCrypto.BuildNonce12(expectedDirection, pktNonce, nonce12);

        return WanCrypto.TryDecrypt(key32, nonce12, datagram[UdpHeaderSize..], datagram[..UdpHeaderSize], out plaintext);
    }

    // --- Relay WebSocket E2EE Envelope ---

    public static int EncodeRelayEnvelopeInto(
        uint sessionTag,
        byte channel,
        ulong seqNonce,
        byte direction,
        ReadOnlySpan<byte> key32,
        ReadOnlySpan<byte> plaintext,
        Span<byte> dest)
    {
        int totalLen = UdpHeaderSize + plaintext.Length + WanCrypto.TagSize;
        var header = dest[..UdpHeaderSize];
        BinaryPrimitives.WriteUInt32BigEndian(header[..4], sessionTag);
        header[4] = channel;
        BinaryPrimitives.WriteUInt64BigEndian(header.Slice(5, 8), seqNonce);

        Span<byte> nonce12 = stackalloc byte[WanCrypto.NonceSize];
        WanCrypto.BuildNonce12(direction, seqNonce, nonce12);

        WanCrypto.EncryptInto(key32, nonce12, plaintext, header, dest.Slice(UdpHeaderSize, plaintext.Length + WanCrypto.TagSize));
        return totalLen;
    }

    public static byte[] EncodeRelayEnvelope(
        uint sessionTag,
        byte channel,
        ulong seqNonce,
        byte direction,
        ReadOnlySpan<byte> key32,
        ReadOnlySpan<byte> plaintext)
    {
        var envelope = new byte[UdpHeaderSize + plaintext.Length + WanCrypto.TagSize];
        EncodeRelayEnvelopeInto(sessionTag, channel, seqNonce, direction, key32, plaintext, envelope);
        return envelope;
    }

    public static bool TryDecodeRelayEnvelope(
        ReadOnlySpan<byte> envelope,
        uint expectedSessionTag,
        byte expectedDirection,
        ReadOnlySpan<byte> key32,
        out byte channel,
        out byte[] plaintext)
    {
        channel = 0;
        plaintext = [];
        if (envelope.Length < UdpHeaderSize + WanCrypto.TagSize) return false;
        if (BinaryPrimitives.ReadUInt32BigEndian(envelope[..4]) != expectedSessionTag) return false;

        channel = envelope[4];
        ulong seqNonce = BinaryPrimitives.ReadUInt64BigEndian(envelope.Slice(5, 8));

        Span<byte> nonce12 = stackalloc byte[WanCrypto.NonceSize];
        WanCrypto.BuildNonce12(expectedDirection, seqNonce, nonce12);

        return WanCrypto.TryDecrypt(key32, nonce12, envelope[UdpHeaderSize..], envelope[..UdpHeaderSize], out plaintext);
    }

    // --- E2EE Cloud File Transfer Binary Chunk Framing (RelayChannelFile = 5) ---
    // Layout: [1B txIdLen (1..32)][txId ASCII bytes][4B BE chunkSeq][raw chunk bytes]

    public static byte[] EncodeFileChunk(string txId, uint chunkSeq, ReadOnlySpan<byte> data)
    {
        var idBytes = System.Text.Encoding.ASCII.GetBytes(txId);
        if (idBytes.Length is < 1 or > 32)
            throw new ArgumentOutOfRangeException(nameof(txId));
        var buf = new byte[1 + idBytes.Length + 4 + data.Length];
        buf[0] = (byte)idBytes.Length;
        Buffer.BlockCopy(idBytes, 0, buf, 1, idBytes.Length);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(1 + idBytes.Length, 4), chunkSeq);
        if (data.Length > 0)
            data.CopyTo(buf.AsSpan(1 + idBytes.Length + 4));
        return buf;
    }

    public static bool TryDecodeFileChunk(
        ReadOnlySpan<byte> payload,
        out string txId,
        out uint chunkSeq,
        out ReadOnlySpan<byte> data)
    {
        txId = "";
        chunkSeq = 0;
        data = default;
        if (payload.Length < 6) return false;
        int idLen = payload[0];
        if (idLen is < 1 or > 32 || 1 + idLen + 4 > payload.Length) return false;
        txId = System.Text.Encoding.ASCII.GetString(payload.Slice(1, idLen));
        chunkSeq = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(1 + idLen, 4));
        data = payload[(1 + idLen + 4)..];
        return true;
    }

    // --- Video Frame Sharding + XOR FEC (Moonlight-inspired 0ms single-loss recovery) ---

    public static List<(WanUdpPacketType Type, byte[] Payload)> SplitVideoFrameWithFec(
        uint frameId,
        bool isKeyFrame,
        ReadOnlySpan<byte> framePacket)
    {
        int totalLen = framePacket.Length;
        int dataShards = Math.Max(1, (totalLen + ShardPayloadSize - 1) / ShardPayloadSize);
        int fecShards = (dataShards + FecStripeSize - 1) / FecStripeSize;
        byte flags = isKeyFrame ? (byte)1 : (byte)0;

        var result = new List<(WanUdpPacketType, byte[])>(dataShards + fecShards);

        for (int i = 0; i < dataShards; i++)
        {
            int offset = i * ShardPayloadSize;
            int sliceLen = Math.Min(ShardPayloadSize, totalLen - offset);
            var payload = new byte[ShardHeaderSize + sliceLen];
            WriteShardHeader(payload, frameId, (ushort)i, (ushort)dataShards, (ushort)fecShards, flags, (uint)totalLen);
            framePacket.Slice(offset, sliceLen).CopyTo(payload.AsSpan(ShardHeaderSize));
            result.Add((WanUdpPacketType.VideoShard, payload));
        }

        // Build 1 XOR parity shard per stripe of up to FecStripeSize data shards
        for (int f = 0; f < fecShards; f++)
        {
            int start = f * FecStripeSize;
            int end = Math.Min(dataShards, start + FecStripeSize);
            int parityLen = 0;
            for (int s = start; s < end; s++)
            {
                int sliceLen = Math.Min(ShardPayloadSize, totalLen - s * ShardPayloadSize);
                if (sliceLen > parityLen) parityLen = sliceLen;
            }
            var parity = new byte[ShardHeaderSize + parityLen];
            WriteShardHeader(parity, frameId, (ushort)f, (ushort)dataShards, (ushort)fecShards, flags, (uint)totalLen);

            for (int s = start; s < end; s++)
            {
                int offset = s * ShardPayloadSize;
                int sliceLen = Math.Min(ShardPayloadSize, totalLen - offset);
                XorInto(parity.AsSpan(ShardHeaderSize, sliceLen), framePacket.Slice(offset, sliceLen));
            }
            result.Add((WanUdpPacketType.VideoFec, parity));
        }

        return result;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void XorInto(Span<byte> dst, ReadOnlySpan<byte> src)
    {
        int len = Math.Min(dst.Length, src.Length);
        ref byte dRef = ref MemoryMarshal.GetReference(dst);
        ref byte sRef = ref MemoryMarshal.GetReference(src);
        int i = 0;
        while (i + 8 <= len)
        {
            ulong a = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref dRef, i));
            ulong b = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref sRef, i));
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref dRef, i), a ^ b);
            i += 8;
        }
        for (; i < len; i++)
            Unsafe.Add(ref dRef, i) ^= Unsafe.Add(ref sRef, i);
    }

    static void WriteShardHeader(
        Span<byte> buf,
        uint frameId,
        ushort index,
        ushort dataShards,
        ushort fecShards,
        byte flags,
        uint totalFrameLen)
    {
        BinaryPrimitives.WriteUInt32BigEndian(buf.Slice(0, 4), frameId);
        BinaryPrimitives.WriteUInt16BigEndian(buf.Slice(4, 2), index);
        BinaryPrimitives.WriteUInt16BigEndian(buf.Slice(6, 2), dataShards);
        BinaryPrimitives.WriteUInt16BigEndian(buf.Slice(8, 2), fecShards);
        buf[10] = flags;
        BinaryPrimitives.WriteUInt32BigEndian(buf.Slice(11, 4), totalFrameLen);
    }

    public static bool TryParseShardHeader(
        ReadOnlySpan<byte> payload,
        out uint frameId,
        out ushort index,
        out ushort dataShards,
        out ushort fecShards,
        out byte flags,
        out int totalFrameLen)
    {
        frameId = 0;
        index = 0;
        dataShards = 0;
        fecShards = 0;
        flags = 0;
        totalFrameLen = 0;
        if (payload.Length < ShardHeaderSize) return false;
        frameId = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(0, 4));
        index = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(4, 2));
        dataShards = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(6, 2));
        fecShards = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(8, 2));
        flags = payload[10];
        totalFrameLen = (int)BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(11, 4));
        return dataShards > 0 && totalFrameLen > 0 && totalFrameLen <= 8 * 1024 * 1024;
    }
}

/// <summary>
/// Reassembles sharded UDP video frames with instant XOR FEC single-shard loss recovery per stripe.
/// </summary>
internal sealed class WanVideoFrameAssembler
{
    sealed class FrameSlot
    {
        public uint FrameId;
        public int DataShards;
        public int FecShards;
        public int TotalLen;
        public byte Flags;
        public long CreatedAtMs;
        public byte[]?[] Data = [];
        public byte[]?[] Parity = [];
        public int ReceivedDataCount;
    }

    readonly Dictionary<uint, FrameSlot> slots = [];
    uint lastCompletedFrameId;

    public byte[]? AddPacket(WanUdpPacketType type, ReadOnlySpan<byte> payload, out bool unrecoverableGap)
    {
        unrecoverableGap = false;
        if (!WanProtocol.TryParseShardHeader(payload, out var frameId, out var index, out var dataShards, out var fecShards, out var flags, out var totalLen))
            return null;

        if (frameId <= lastCompletedFrameId && lastCompletedFrameId - frameId < 10000)
            return null;

        if (!slots.TryGetValue(frameId, out var slot))
        {
            slot = new FrameSlot
            {
                FrameId = frameId,
                DataShards = dataShards,
                FecShards = fecShards,
                TotalLen = totalLen,
                Flags = flags,
                CreatedAtMs = Environment.TickCount64,
                Data = new byte[dataShards][],
                Parity = new byte[Math.Max(1, (int)fecShards)][],
            };
            slots[frameId] = slot;
        }

        var body = payload[WanProtocol.ShardHeaderSize..].ToArray();
        int touchedStripe = -1;
        if (type == WanUdpPacketType.VideoShard)
        {
            if (index < slot.Data.Length && slot.Data[index] == null)
            {
                slot.Data[index] = body;
                slot.ReceivedDataCount++;
                touchedStripe = index / WanProtocol.FecStripeSize;
            }
        }
        else if (type == WanUdpPacketType.VideoFec)
        {
            if (index < slot.Parity.Length && slot.Parity[index] == null)
            {
                slot.Parity[index] = body;
                touchedStripe = index;
            }
        }

        // O(1) FEC recovery on the touched stripe only (instead of O(N) scan of all stripes per shard)
        if (touchedStripe >= 0)
            TryRecoverStripe(slot, touchedStripe);

        byte[]? completed = null;
        if (slot.ReceivedDataCount == slot.DataShards)
        {
            completed = Assemble(slot);
            if (lastCompletedFrameId != 0 && frameId > lastCompletedFrameId + 1)
                unrecoverableGap = true;
            lastCompletedFrameId = frameId;
            PruneOlderThan(frameId);
        }
        else
        {
            // Give keyframes generous arrival budget (220ms) and P-frames 90ms so WAN jitter never evicts in-flight IDRs.
            long now = Environment.TickCount64;
            List<uint>? stale = null;
            foreach (var kv in slots)
            {
                if (kv.Key == frameId) continue;
                int maxAgeMs = (kv.Value.Flags & 1) != 0 ? 220 : 90;
                if (now - kv.Value.CreatedAtMs > maxAgeMs)
                {
                    stale ??= [];
                    stale.Add(kv.Key);
                }
            }
            if (stale != null)
            {
                foreach (var k in stale) slots.Remove(k);
                unrecoverableGap = true;
            }

            // If slot count still exceeds cap (8), evict ONLY the oldest frame IDs rather than wiping newer frames.
            while (slots.Count > 8)
            {
                uint oldestKey = uint.MaxValue;
                foreach (var k in slots.Keys)
                {
                    if (k != frameId && k < oldestKey) oldestKey = k;
                }
                if (oldestKey == uint.MaxValue) break;
                slots.Remove(oldestKey);
                unrecoverableGap = true;
            }
        }

        return completed;
    }

    static void TryRecoverStripe(FrameSlot slot, int f)
    {
        if (f < 0 || f >= slot.FecShards || f >= slot.Parity.Length) return;
        var parity = slot.Parity[f];
        if (parity == null) return;

        int start = f * WanProtocol.FecStripeSize;
        int end = Math.Min(slot.DataShards, start + WanProtocol.FecStripeSize);
        int missingIdx = -1;
        int missingCount = 0;
        for (int s = start; s < end; s++)
        {
            if (slot.Data[s] == null)
            {
                missingIdx = s;
                missingCount++;
                if (missingCount > 1) return;
            }
        }
        if (missingCount != 1 || missingIdx < 0) return;

        int expectedLen = Math.Min(WanProtocol.ShardPayloadSize, slot.TotalLen - missingIdx * WanProtocol.ShardPayloadSize);
        if (expectedLen <= 0 || expectedLen > parity.Length) return;

        var recovered = new byte[expectedLen];
        Buffer.BlockCopy(parity, 0, recovered, 0, expectedLen);
        for (int s = start; s < end; s++)
        {
            if (s == missingIdx) continue;
            var d = slot.Data[s]!;
            WanProtocol.XorInto(recovered, d);
        }

        slot.Data[missingIdx] = recovered;
        slot.ReceivedDataCount++;
    }

    static byte[] Assemble(FrameSlot slot)
    {
        var output = new byte[slot.TotalLen];
        int pos = 0;
        for (int i = 0; i < slot.DataShards; i++)
        {
            var chunk = slot.Data[i]!;
            int copy = Math.Min(chunk.Length, slot.TotalLen - pos);
            Buffer.BlockCopy(chunk, 0, output, pos, copy);
            pos += copy;
        }
        return output;
    }

    void PruneOlderThan(uint completedId)
    {
        List<uint>? remove = null;
        foreach (var k in slots.Keys)
        {
            if (k <= completedId)
            {
                remove ??= [];
                remove.Add(k);
            }
        }
        if (remove != null)
        {
            foreach (var k in remove) slots.Remove(k);
        }
    }
}
