import 'dart:async';
import 'dart:io';
import 'dart:math';
import 'dart:typed_data';

import 'wan_crypto.dart';

class WanUdpPacketType {
  static const int punchPing = 0x01;
  static const int punchPong = 0x02;
  static const int ctrlData = 0x10;
  static const int ctrlAck = 0x11;
  static const int ctrlUnreliable = 0x12;
  static const int videoShard = 0x20;
  static const int videoFec = 0x21;
  static const int videoNack = 0x22;
  static const int audioData = 0x28;
  static const int keepAlive = 0x30;
}

class WanCandidate {
  const WanCandidate({required this.kind, required this.ip, required this.port});

  final String kind;
  final String ip;
  final int port;

  Map<String, dynamic> toJson() => {'kind': kind, 'ip': ip, 'port': port};
}

class DecodedUdpPacket {
  const DecodedUdpPacket({
    required this.type,
    required this.pktNonce,
    required this.plaintext,
  });

  final int type;
  final int pktNonce;
  final Uint8List plaintext;
}

class DecodedRelayEnvelope {
  const DecodedRelayEnvelope({
    required this.channel,
    required this.plaintext,
  });

  final int channel;
  final Uint8List plaintext;
}

class WanProtocol {
  static const int udpHeaderSize = 13;
  static const int shardHeaderSize = 15;
  static const int shardPayloadSize = 1140;
  static const int fecStripeSize = 6;

  static const int dirHostToClient = 1;
  static const int dirClientToHost = 2;
  static const int dirPunch = 3;

  static const int relayChannelControl = 1;
  static const int relayChannelVideo = 2;
  static const int relayChannelVoice = 3;
  static const int relayChannelAudio = 4;
  static const int relayChannelFile = 5;

  static const int _stunMagicCookie = 0x2112A442;
  static const int _stunBindingRequest = 0x0001;
  static const int _stunBindingResponse = 0x0101;
  static const int _stunAttrMappedAddress = 0x0001;
  static const int _stunAttrXorMappedAddress = 0x0020;

  // --- RFC 5389 STUN Client ---

  static ({Uint8List packet, Uint8List txId}) buildStunBindingRequest() {
    final txId = WanCrypto.randomBytes(12);
    final req = Uint8List(20);
    final bd = ByteData.sublistView(req);
    bd.setUint16(0, _stunBindingRequest, Endian.big);
    bd.setUint16(2, 0, Endian.big);
    bd.setUint32(4, _stunMagicCookie, Endian.big);
    req.setRange(8, 20, txId);
    return (packet: req, txId: txId);
  }

  static ({InternetAddress address, int port})? tryParseStunBindingResponse(
    Uint8List data,
    Uint8List expectedTxId,
  ) {
    if (data.length < 20) return null;
    final bd = ByteData.sublistView(data);
    final msgType = bd.getUint16(0, Endian.big);
    final msgLen = bd.getUint16(2, Endian.big);
    final cookie = bd.getUint32(4, Endian.big);
    if (msgType != _stunBindingResponse || cookie != _stunMagicCookie) return null;
    for (int i = 0; i < 12; i++) {
      if (data[8 + i] != expectedTxId[i]) return null;
    }

    final end = min(data.length, 20 + msgLen);
    int pos = 20;
    ({InternetAddress address, int port})? fallback;

    while (pos + 4 <= end) {
      final attrType = bd.getUint16(pos, Endian.big);
      final attrLen = bd.getUint16(pos + 2, Endian.big);
      final valStart = pos + 4;
      if (valStart + attrLen > end) break;

      if (attrType == _stunAttrXorMappedAddress && attrLen >= 8) {
        final family = data[valStart + 1];
        final xPort = bd.getUint16(valStart + 2, Endian.big);
        final port = xPort ^ (_stunMagicCookie >>> 16);
        if (family == 0x01) {
          final xIp = bd.getUint32(valStart + 4, Endian.big) ^ _stunMagicCookie;
          final ipBytes = Uint8List(4);
          ByteData.sublistView(ipBytes).setUint32(0, xIp, Endian.big);
          return (address: InternetAddress.fromRawAddress(ipBytes), port: port);
        }
      } else if (attrType == _stunAttrMappedAddress && attrLen >= 8 && data[valStart + 1] == 0x01) {
        final port = bd.getUint16(valStart + 2, Endian.big);
        final ipBytes = Uint8List.fromList(data.sublist(valStart + 4, valStart + 8));
        fallback = (address: InternetAddress.fromRawAddress(ipBytes), port: port);
      }

      pos = valStart + ((attrLen + 3) & ~3);
    }
    return fallback;
  }

  static Future<List<String>> getLocalIpv4Addresses() async {
    final ips = <String>[];
    try {
      final ifaces = await NetworkInterface.list(
        includeLoopback: false,
        type: InternetAddressType.IPv4,
      );
      for (final iface in ifaces) {
        for (final addr in iface.addresses) {
          final ip = addr.address;
          if (ip.startsWith('127.') || ip.startsWith('169.254.')) continue;
          if (!ips.contains(ip)) ips.add(ip);
        }
      }
    } catch (_) {}
    return ips;
  }

  // --- Encrypted UDP Packet Codec ---

  static Uint8List encodeUdpPacket({
    required int sessionTag,
    required int type,
    required int pktNonce,
    required int direction,
    required Uint8List key32,
    required Uint8List plaintext,
  }) {
    final header = Uint8List(udpHeaderSize);
    final bd = ByteData.sublistView(header);
    bd.setUint32(0, sessionTag, Endian.big);
    header[4] = type & 0xFF;
    bd.setUint32(5, (pktNonce ~/ 0x100000000) & 0xFFFFFFFF, Endian.big);
    bd.setUint32(9, pktNonce & 0xFFFFFFFF, Endian.big);

    final nonce12 = WanCrypto.buildNonce12(direction, pktNonce);
    final cipher = WanCrypto.encrypt(key32, nonce12, plaintext, aad: header);
    final out = Uint8List(udpHeaderSize + cipher.length);
    out.setRange(0, udpHeaderSize, header);
    out.setRange(udpHeaderSize, out.length, cipher);
    return out;
  }

  static DecodedUdpPacket? tryDecodeUdpPacket({
    required Uint8List datagram,
    required int expectedSessionTag,
    required int expectedDirection,
    required Uint8List key32,
  }) {
    if (datagram.length < udpHeaderSize + WanCrypto.tagSize) return null;
    final bd = ByteData.sublistView(datagram);
    final tag = bd.getUint32(0, Endian.big);
    if (tag != expectedSessionTag) return null;
    final type = datagram[4];
    final hi = bd.getUint32(5, Endian.big);
    final lo = bd.getUint32(9, Endian.big);
    final pktNonce = hi * 0x100000000 + lo;

    final header = Uint8List.sublistView(datagram, 0, udpHeaderSize);
    final cipher = Uint8List.sublistView(datagram, udpHeaderSize);
    final nonce12 = WanCrypto.buildNonce12(expectedDirection, pktNonce);
    final plain = WanCrypto.tryDecrypt(key32, nonce12, cipher, aad: header);
    if (plain == null) return null;
    return DecodedUdpPacket(type: type, pktNonce: pktNonce, plaintext: plain);
  }

  // --- Relay E2EE Envelope Codec ---

  static Uint8List encodeRelayEnvelope({
    required int sessionTag,
    required int channel,
    required int seqNonce,
    required int direction,
    required Uint8List key32,
    required Uint8List plaintext,
  }) =>
      encodeUdpPacket(
        sessionTag: sessionTag,
        type: channel,
        pktNonce: seqNonce,
        direction: direction,
        key32: key32,
        plaintext: plaintext,
      );

  static DecodedRelayEnvelope? tryDecodeRelayEnvelope({
    required Uint8List envelope,
    required int expectedSessionTag,
    required int expectedDirection,
    required Uint8List key32,
  }) {
    final decoded = tryDecodeUdpPacket(
      datagram: envelope,
      expectedSessionTag: expectedSessionTag,
      expectedDirection: expectedDirection,
      key32: key32,
    );
    if (decoded == null) return null;
    return DecodedRelayEnvelope(channel: decoded.type, plaintext: decoded.plaintext);
  }

  // --- E2EE Cloud File Transfer Binary Chunk Framing (relayChannelFile = 5) ---
  // Layout: [1B txIdLen (1..32)][txId ASCII bytes][4B BE chunkSeq][raw chunk bytes]

  static Uint8List encodeFileChunk({
    required String txId,
    required int chunkSeq,
    required Uint8List data,
  }) {
    final idLen = txId.length;
    if (idLen < 1 || idLen > 32) {
      throw ArgumentError.value(txId, 'txId', 'must be 1..32 ASCII chars');
    }
    final out = Uint8List(1 + idLen + 4 + data.length);
    out[0] = idLen;
    for (int i = 0; i < idLen; i++) {
      out[1 + i] = txId.codeUnitAt(i) & 0x7F;
    }
    ByteData.sublistView(out, 1 + idLen, 5 + idLen).setUint32(0, chunkSeq, Endian.big);
    if (data.isNotEmpty) {
      out.setRange(5 + idLen, out.length, data);
    }
    return out;
  }

  static ({String txId, int chunkSeq, Uint8List data})? tryDecodeFileChunk(Uint8List payload) {
    if (payload.length < 6) return null;
    final idLen = payload[0];
    if (idLen < 1 || idLen > 32 || 1 + idLen + 4 > payload.length) return null;
    final txId = String.fromCharCodes(payload.sublist(1, 1 + idLen));
    final chunkSeq = ByteData.sublistView(payload, 1 + idLen, 5 + idLen).getUint32(0, Endian.big);
    final data = Uint8List.sublistView(payload, 5 + idLen);
    return (txId: txId, chunkSeq: chunkSeq, data: data);
  }

  // --- Video Sharding + XOR FEC (also used by tests) ---

  static List<({int type, Uint8List payload})> splitVideoFrameWithFec({
    required int frameId,
    required bool isKeyFrame,
    required Uint8List framePacket,
  }) {
    final totalLen = framePacket.length;
    final dataShards = max(1, (totalLen + shardPayloadSize - 1) ~/ shardPayloadSize);
    final fecShards = (dataShards + fecStripeSize - 1) ~/ fecStripeSize;
    final flags = isKeyFrame ? 1 : 0;

    final out = <({int type, Uint8List payload})>[];
    for (int i = 0; i < dataShards; i++) {
      final offset = i * shardPayloadSize;
      final len = min(shardPayloadSize, totalLen - offset);
      final buf = Uint8List(shardHeaderSize + len);
      _writeShardHeader(buf, frameId, i, dataShards, fecShards, flags, totalLen);
      buf.setRange(shardHeaderSize, buf.length, framePacket, offset);
      out.add((type: WanUdpPacketType.videoShard, payload: buf));
    }

    for (int f = 0; f < fecShards; f++) {
      final start = f * fecStripeSize;
      final end = min(dataShards, start + fecStripeSize);
      int parityLen = 0;
      for (int s = start; s < end; s++) {
        final len = min(shardPayloadSize, totalLen - s * shardPayloadSize);
        if (len > parityLen) parityLen = len;
      }
      final parity = Uint8List(shardHeaderSize + parityLen);
      _writeShardHeader(parity, frameId, f, dataShards, fecShards, flags, totalLen);
      for (int s = start; s < end; s++) {
        final offset = s * shardPayloadSize;
        final len = min(shardPayloadSize, totalLen - offset);
        for (int b = 0; b < len; b++) {
          parity[shardHeaderSize + b] ^= framePacket[offset + b];
        }
      }
      out.add((type: WanUdpPacketType.videoFec, payload: parity));
    }
    return out;
  }

  static void _writeShardHeader(
    Uint8List buf,
    int frameId,
    int index,
    int dataShards,
    int fecShards,
    int flags,
    int totalLen,
  ) {
    final bd = ByteData.sublistView(buf);
    bd.setUint32(0, frameId, Endian.big);
    bd.setUint16(4, index, Endian.big);
    bd.setUint16(6, dataShards, Endian.big);
    bd.setUint16(8, fecShards, Endian.big);
    buf[10] = flags;
    bd.setUint32(11, totalLen, Endian.big);
  }
}

class _FrameSlot {
  _FrameSlot({
    required this.frameId,
    required this.dataShards,
    required this.fecShards,
    required this.flags,
    required this.totalLen,
    required this.createdAtMs,
  })  : data = List<Uint8List?>.filled(dataShards, null),
        parity = List<Uint8List?>.filled(max(1, fecShards), null);

  final int frameId;
  final int dataShards;
  final int fecShards;
  final int flags;
  final int totalLen;
  final int createdAtMs;
  final List<Uint8List?> data;
  final List<Uint8List?> parity;
  int receivedDataCount = 0;

  bool get isKeyFrame => (flags & 1) != 0;
}

class AssembledFrameResult {
  const AssembledFrameResult({this.frame, this.unrecoverableGap = false});
  final Uint8List? frame;
  final bool unrecoverableGap;
}

/// Reassembles UDP video shards with instant O(1) single-shard XOR FEC recovery per stripe.
class WanVideoFrameAssembler {
  static const int _keyFrameTimeoutMs = 220;
  static const int _deltaFrameTimeoutMs = 90;
  static const int _maxConcurrentSlots = 8;

  final Map<int, _FrameSlot> _slots = {};
  int _lastCompletedFrameId = 0;

  AssembledFrameResult addPacket(int type, Uint8List payload) {
    if (payload.length < WanProtocol.shardHeaderSize) {
      return const AssembledFrameResult();
    }
    final bd = ByteData.sublistView(payload);
    final frameId = bd.getUint32(0, Endian.big);
    final index = bd.getUint16(4, Endian.big);
    final dataShards = bd.getUint16(6, Endian.big);
    final fecShards = bd.getUint16(8, Endian.big);
    final flags = payload[10];
    final totalLen = bd.getUint32(11, Endian.big);
    if (dataShards <= 0 || totalLen <= 0 || totalLen > 8 * 1024 * 1024) {
      return const AssembledFrameResult();
    }

    if (frameId <= _lastCompletedFrameId && _lastCompletedFrameId - frameId < 10000) {
      return const AssembledFrameResult();
    }

    final nowMs = DateTime.now().millisecondsSinceEpoch;
    final slot = _slots.putIfAbsent(
      frameId,
      () => _FrameSlot(
        frameId: frameId,
        dataShards: dataShards,
        fecShards: fecShards,
        flags: flags,
        totalLen: totalLen,
        createdAtMs: nowMs,
      ),
    );

    final body = Uint8List.sublistView(payload, WanProtocol.shardHeaderSize);
    int stripeIdx = -1;
    if (type == WanUdpPacketType.videoShard) {
      if (index < slot.data.length && slot.data[index] == null) {
        slot.data[index] = body;
        slot.receivedDataCount++;
        stripeIdx = index ~/ WanProtocol.fecStripeSize;
      }
    } else if (type == WanUdpPacketType.videoFec) {
      if (index < slot.parity.length && slot.parity[index] == null) {
        slot.parity[index] = body;
        stripeIdx = index;
      }
    }

    if (stripeIdx >= 0) {
      _tryRecoverStripe(slot, stripeIdx);
    }

    bool gap = false;
    Uint8List? completed;
    if (slot.receivedDataCount == slot.dataShards) {
      completed = _assemble(slot);
      if (_lastCompletedFrameId != 0 && frameId > _lastCompletedFrameId + 1) {
        gap = true;
      }
      _lastCompletedFrameId = frameId;
      _slots.removeWhere((k, _) => k <= frameId);
    } else {
      final stale = <int>[];
      _slots.forEach((k, v) {
        if (k == frameId) return;
        final timeout = v.isKeyFrame ? _keyFrameTimeoutMs : _deltaFrameTimeoutMs;
        if (nowMs - v.createdAtMs > timeout) {
          stale.add(k);
        }
      });
      if (stale.isNotEmpty) {
        for (final k in stale) {
          _slots.remove(k);
        }
        gap = true;
      }
      // If still over capacity, evict ONLY the oldest non-current slot(s) rather than wiping all
      while (_slots.length > _maxConcurrentSlots) {
        int? oldestKey;
        for (final k in _slots.keys) {
          if (k == frameId) continue;
          if (oldestKey == null || k < oldestKey) {
            oldestKey = k;
          }
        }
        if (oldestKey == null) break;
        _slots.remove(oldestKey);
        gap = true;
      }
    }

    return AssembledFrameResult(frame: completed, unrecoverableGap: gap);
  }

  void _tryRecoverStripe(_FrameSlot slot, int stripeIdx) {
    if (stripeIdx < 0 || stripeIdx >= slot.fecShards || stripeIdx >= slot.parity.length) return;
    final parity = slot.parity[stripeIdx];
    if (parity == null) return;
    final start = stripeIdx * WanProtocol.fecStripeSize;
    final end = min(slot.dataShards, start + WanProtocol.fecStripeSize);
    int missingIdx = -1;
    int missingCount = 0;
    for (int s = start; s < end; s++) {
      if (slot.data[s] == null) {
        missingIdx = s;
        missingCount++;
        if (missingCount > 1) return;
      }
    }
    if (missingCount != 1 || missingIdx < 0) return;

    final expectedLen = min(WanProtocol.shardPayloadSize, slot.totalLen - missingIdx * WanProtocol.shardPayloadSize);
    if (expectedLen <= 0 || expectedLen > parity.length) return;

    final recovered = Uint8List(expectedLen);
    recovered.setRange(0, expectedLen, parity, 0);
    for (int s = start; s < end; s++) {
      if (s == missingIdx) continue;
      final d = slot.data[s]!;
      final len = min(expectedLen, d.length);
      for (int b = 0; b < len; b++) {
        recovered[b] ^= d[b];
      }
    }
    slot.data[missingIdx] = recovered;
    slot.receivedDataCount++;
  }

  Uint8List _assemble(_FrameSlot slot) {
    final out = Uint8List(slot.totalLen);
    int pos = 0;
    for (int i = 0; i < slot.dataShards; i++) {
      final chunk = slot.data[i]!;
      final copy = min(chunk.length, slot.totalLen - pos);
      out.setRange(pos, pos + copy, chunk);
      pos += copy;
    }
    return out;
  }

  void reset() {
    _slots.clear();
    _lastCompletedFrameId = 0;
  }
}
