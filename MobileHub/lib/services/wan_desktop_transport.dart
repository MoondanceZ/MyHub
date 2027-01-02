import 'dart:async';
import 'dart:convert';
import 'dart:io';
import 'dart:math';
import 'dart:typed_data';

import '../models/remote_desktop_models.dart';
import 'remote_desktop_transport.dart';
import 'wan_crypto.dart';
import 'wan_protocol.dart';

class _PendingCtrl {
  _PendingCtrl(this.seq, this.payloads, this.lastSentMs);
  final int seq;
  final List<Uint8List> payloads;
  int lastSentMs;
  int retries = 0;
}

/// Three-tier adaptive remote desktop transport:
///   1) LAN WebSocket (fast 900ms probe when WAN fallback exists)
///   2) WAN UDP P2P Direct (CloudHub signaling + X25519/HMAC mutual auth + STUN + 2.5s punch + XOR FEC)
///   3) WAN CloudHub Relay Fallback (E2EE ChaCha20-Poly1305 over existing CloudHub session WS)
class AdaptiveDesktopTransport implements RemoteDesktopTransport {
  AdaptiveDesktopTransport(this.endpoint);

  static const int _ctrlFragMax = 1040;
  static const int _udpIdleTimeoutMs = 12000;

  @override
  final DesktopEndpoint endpoint;

  final StreamController<DesktopFramePacket> _videoCtrl =
      StreamController<DesktopFramePacket>.broadcast();
  final StreamController<Map<String, dynamic>> _controlCtrl =
      StreamController<Map<String, dynamic>>.broadcast();
  final StreamController<String?> _closedCtrl =
      StreamController<String?>.broadcast();
  final StreamController<String> _stageCtrl =
      StreamController<String>.broadcast();

  String _activeKind = 'lan_ws';
  int? _maxBitrateKbps;
  bool _connected = false;
  bool _disposed = false;

  // Active LAN or Relay WebSocket
  WebSocket? _ws;
  StreamSubscription<dynamic>? _wsSub;

  // Active WAN crypto & UDP P2P state
  WanSessionKeys? _keys;
  RawDatagramSocket? _udp;
  StreamSubscription<RawSocketEvent>? _udpSub;
  InternetAddress? _peerAddr;
  int _peerPort = 0;
  int _sendNonce = 0;
  int _nextCtrlSeq = 0;
  int _nextUnreliableCtrlSeq = 0;
  int _lastHostCtrlSeq = 0;
  int _lastPeerRxMs = 0;
  int _lastNackSentMs = 0;
  Timer? _udpMaintTimer;
  final Map<int, _PendingCtrl> _unackedCtrl = {};
  final Set<int> _seenHostCtrlSeqs = <int>{};
  final Map<int, List<Uint8List?>> _incomingCtrlFrags = {};
  final Map<int, int> _incomingCtrlFragAtMs = {};
  final WanVideoFrameAssembler _assembler = WanVideoFrameAssembler();

  @override
  bool get isConnected => !_disposed && _connected;

  @override
  String get activeTransportKind => _activeKind;

  @override
  int? get maxBitrateKbps => _maxBitrateKbps;

  @override
  Stream<DesktopFramePacket> get videoFrames => _videoCtrl.stream;

  @override
  Stream<Map<String, dynamic>> get controlMessages => _controlCtrl.stream;

  @override
  Stream<String?> get closed => _closedCtrl.stream;

  @override
  Stream<String> get stageChanges => _stageCtrl.stream;

  void _emitStage(String msg) {
    if (!_disposed && !_stageCtrl.isClosed) {
      _stageCtrl.add(msg);
    }
  }

  @override
  Future<void> connect() async {
    if (_disposed) return;

    // Tier 1: Try LAN WebSocket first when LAN host info is present
    if (endpoint.hasLan) {
      _emitStage('正在连接局域网主机…');
      final lanTimeout = endpoint.hasWan
          ? const Duration(milliseconds: 900)
          : const Duration(seconds: 6);
      try {
        final ws = await WebSocket.connect(
          endpoint.uri.toString(),
          headers: {'Authorization': 'Bearer ${endpoint.token}'},
        ).timeout(lanTimeout);

        if (_disposed) {
          await ws.close();
          return;
        }
        ws.pingInterval = const Duration(seconds: 10);
        _ws = ws;
        _activeKind = 'lan_ws';
        _maxBitrateKbps = null;
        _connected = true;
        _wsSub = ws.listen(
          _onLanData,
          onError: (Object err) => _handleClosed('局域网连接中断：$err'),
          onDone: () => _handleClosed(null),
          cancelOnError: true,
        );
        return;
      } catch (lanErr) {
        if (!endpoint.hasWan) {
          rethrow;
        }
        // Fall through cleanly to Tier 2/3 WAN handshake!
      }
    }

    if (!endpoint.hasWan) {
      throw StateError('未配置 CloudHub 云端中继，无法在非局域网下连接');
    }

    await _connectWan();
  }

  Future<void> _connectWan() async {
    _emitStage('正在通过 CloudHub 建立公网握手…');
    final relayBase = endpoint.relayUrl.trim().replaceAll(RegExp(r'/+$'), '');
    final relayToken = endpoint.relayToken.trim();

    // 1. Create remote session via CloudHub REST API (auto-handles http->https redirect)
    final (sessionInfo, effectiveBase) = await _createWanSession(relayBase, relayToken);
    if (_disposed) return;

    final sessionId = sessionInfo['sessionId']?.toString() ?? '';
    if (sessionId.isEmpty) {
      throw StateError('CloudHub 未返回有效会话 ID');
    }
    final serverUdpPort =
        (sessionInfo['udpPort'] as num?)?.toInt() ?? endpoint.relayUdpPort;
    int maxRelayKbps = (sessionInfo['maxRelayKbps'] as num?)?.toInt() ?? 3500;
    final stunList = (sessionInfo['stunServers'] as List?)
            ?.map((e) => e.toString())
            .where((s) => s.isNotEmpty)
            .toList() ??
        <String>[];

    // 2. Join signaling/relay session room WS
    final wsUri = _buildWsUri(
      effectiveBase,
      '/ws/remote/session/$sessionId?role=client&token=${Uri.encodeQueryComponent(relayToken)}',
    );
    final ws = await WebSocket.connect(
      wsUri.toString(),
      headers: {'Authorization': 'Bearer $relayToken'},
    ).timeout(const Duration(seconds: 8));
    if (_disposed) {
      await ws.close();
      return;
    }
    ws.pingInterval = const Duration(seconds: 15);
    _ws = ws;

    final sigCtrl = StreamController<Map<String, dynamic>>.broadcast();
    bool switchedToRelayMode = false;
    final wsDone = Completer<void>();

    _wsSub = ws.listen(
      (dynamic data) {
        if (_disposed) return;
        if (switchedToRelayMode) {
          _onRelayWsData(data);
          return;
        }
        if (data is String) {
          try {
            final decoded = jsonDecode(data);
            if (decoded is Map<String, dynamic> && !sigCtrl.isClosed) {
              sigCtrl.add(decoded);
            }
          } catch (_) {}
        } else if (data is Uint8List || data is List<int>) {
          // Host started sending relay frames early
          switchedToRelayMode = true;
          _onRelayWsData(data);
        }
      },
      onError: (Object err) {
        if (!wsDone.isCompleted) wsDone.complete();
        if (switchedToRelayMode) _handleClosed('云端中继断开：$err');
      },
      onDone: () {
        if (!wsDone.isCompleted) wsDone.complete();
        if (switchedToRelayMode) _handleClosed(null);
      },
      cancelOnError: false,
    );

    try {
      // 3. Mutual X25519 + HMAC(pairToken) Authentication
      _emitStage('正在进行端到端加密认证…');
      final kp = WanCrypto.generateX25519KeyPair();
      final clientNonce = WanCrypto.randomBytes(16);
      final clientPubB64 = base64Encode(kp.publicKey);
      final clientNonceB64 = base64Encode(clientNonce);
      final clientProof = WanCrypto.computeClientProof(
        pairToken: endpoint.token,
        sessionId: sessionId,
        deviceId: endpoint.deviceId,
        clientPubBase64: clientPubB64,
        clientNonceBase64: clientNonceB64,
      );

      ws.add(jsonEncode({
        'type': 'sig_hello',
        'deviceId': endpoint.deviceId,
        'deviceName': endpoint.deviceName,
        'clientPub': clientPubB64,
        'clientNonce': clientNonceB64,
        'authProof': clientProof,
      }));

      final welcome = await _waitForSignal(
        sigCtrl.stream,
        (m) => m['type'] == 'sig_welcome' || m['type'] == 'sig_reject',
        const Duration(seconds: 10),
      );
      if (welcome == null) {
        throw StateError('等待电脑响应握手超时');
      }
      if (welcome['type'] == 'sig_reject') {
        throw StateError(welcome['reason']?.toString() ?? '电脑拒绝了连接请求');
      }

      final hostId = welcome['hostId']?.toString() ?? endpoint.hostId;
      final hostPubB64 = welcome['hostPub']?.toString() ?? '';
      final hostNonceB64 = welcome['hostNonce']?.toString() ?? '';
      final hostProof = welcome['authProof']?.toString() ?? '';

      final expectedHostProof = WanCrypto.computeHostProof(
        pairToken: endpoint.token,
        sessionId: sessionId,
        hostId: hostId,
        hostPubBase64: hostPubB64,
        hostNonceBase64: hostNonceB64,
        clientNonceBase64: clientNonceB64,
      );
      if (!WanCrypto.verifyProof(expectedHostProof, hostProof)) {
        throw StateError('电脑身份签名校验失败，已中止连接');
      }

      final hostPub = Uint8List.fromList(base64Decode(hostPubB64));
      final hostNonce = Uint8List.fromList(base64Decode(hostNonceB64));
      final keys = WanCrypto.deriveSessionKeys(
        myPrivateKey: kp.privateKey,
        peerPublicKey: hostPub,
        pairToken: endpoint.token,
        hostNonce16: hostNonce,
        clientNonce16: clientNonce,
        sessionId: sessionId,
      );
      _keys = keys;

      // 4. Open UDP socket, query STUN, exchange candidates, and punch for up to 2.5s
      _emitStage('正在探测 NAT 并尝试 UDP P2P 打洞…');
      final udp = await RawDatagramSocket.bind(InternetAddress.anyIPv4, 0);
      _configureUdpSocketBuffers(udp);
      _udp = udp;

      final hostCandidates = <({InternetAddress addr, int port})>[];
      final relayReadyCompleter = Completer<int>();
      final punchConfirmed = Completer<({InternetAddress addr, int port})>();

      // Listen for host candidates & relay fallback messages while punching
      final sigSub = sigCtrl.stream.listen((msg) {
        final t = msg['type']?.toString() ?? '';
        if (t == 'sig_candidates' && msg['candidates'] is List) {
          for (final item in msg['candidates'] as List) {
            if (item is Map) {
              final ipStr = item['ip']?.toString() ?? '';
              final port = (item['port'] as num?)?.toInt() ?? 0;
              final addr = InternetAddress.tryParse(ipStr);
              if (addr != null && port > 0 && port <= 65535) {
                hostCandidates.add((addr: addr, port: port));
              }
            }
          }
        } else if (t == 'relay_active') {
          final cap = (msg['maxBitrateKbps'] as num?)?.toInt() ?? maxRelayKbps;
          if (!relayReadyCompleter.isCompleted) relayReadyCompleter.complete(cap);
        }
      });

      // STUN discovery on the exact same UDP socket we will punch with!
      // IMPORTANT: Dart RawDatagramSocket is a single-subscription stream, so we
      // attach ONE listener for the entire socket lifetime and flip p2pDataMode
      // once UDP punch succeeds (avoiding "Bad state: Stream has already been listened to").
      final myCandidates = <WanCandidate>[];
      Completer<({InternetAddress address, int port})?>? stunWaiter;
      Uint8List? activeStunTxId;
      int punchNonce = 0;
      bool p2pDataMode = false;

      _udpSub = udp.listen(
        (event) {
          if (event != RawSocketEvent.read || _disposed) return;
          while (true) {
            final dg = udp.receive();
            if (dg == null) break;

            if (p2pDataMode) {
              _onUdpDatagram(dg, keys);
              continue;
            }

            // Check STUN response if waiting
            final waiter = stunWaiter;
            final txId = activeStunTxId;
            if (waiter != null && !waiter.isCompleted && txId != null) {
              final mapped = WanProtocol.tryParseStunBindingResponse(dg.data, txId);
              if (mapped != null) {
                waiter.complete(mapped);
                continue;
              }
            }

            // Check authenticated punch ping/pong
            final decoded = WanProtocol.tryDecodeUdpPacket(
              datagram: dg.data,
              expectedSessionTag: keys.sessionTag,
              expectedDirection: WanProtocol.dirPunch,
              key32: keys.punchKey,
            );
            if (decoded == null) continue;

            if (decoded.type == WanUdpPacketType.punchPing) {
              // Immediately reflect PunchPong back to observed endpoint
              punchNonce++;
              final pong = WanProtocol.encodeUdpPacket(
                sessionTag: keys.sessionTag,
                type: WanUdpPacketType.punchPong,
                pktNonce: punchNonce,
                direction: WanProtocol.dirPunch,
                key32: keys.punchKey,
                plaintext: decoded.plaintext,
              );
              udp.send(pong, dg.address, dg.port);
              hostCandidates.add((addr: dg.address, port: dg.port));
            } else if (decoded.type == WanUdpPacketType.punchPong) {
              if (!punchConfirmed.isCompleted) {
                punchConfirmed.complete((addr: dg.address, port: dg.port));
              }
            }
          }
        },
        onError: (Object err) {
          if (p2pDataMode) _handleClosed('P2P UDP 异常：$err');
        },
        onDone: () {
          if (p2pDataMode) _handleClosed('P2P UDP 已关闭');
        },
      );

      // Discover reflexive public IP:Port via CloudHub STUN first, then public backup STUN
      final stunTargets = <({String host, int port})>[];
      if (wsUri.host.isNotEmpty && serverUdpPort > 0) {
        stunTargets.add((host: wsUri.host, port: serverUdpPort));
      }
      for (final entry in stunList) {
        final parts = entry.split(':');
        if (parts.length == 2) {
          final p = int.tryParse(parts[1]) ?? 0;
          if (p > 0) stunTargets.add((host: parts[0].trim(), port: p));
        }
      }
      if (stunTargets.isEmpty) {
        stunTargets.add((host: 'stun.miwifi.com', port: 3478));
        stunTargets.add((host: 'stun.cloudflare.com', port: 3478));
      }

      for (final st in stunTargets) {
        try {
          final resolved = await InternetAddress.lookup(st.host)
              .timeout(const Duration(milliseconds: 500));
          final ipv4 = resolved.where((a) => a.type == InternetAddressType.IPv4).firstOrNull;
          if (ipv4 == null) continue;

          final req = WanProtocol.buildStunBindingRequest();
          activeStunTxId = req.txId;
          final curWaiter = Completer<({InternetAddress address, int port})?>();
          stunWaiter = curWaiter;
          udp.send(req.packet, ipv4, st.port);

          final mapped = await curWaiter.future
              .timeout(const Duration(milliseconds: 650), onTimeout: () => null);
          if (mapped != null) {
            myCandidates.add(WanCandidate(
              kind: 'srflx',
              ip: mapped.address.address,
              port: mapped.port,
            ));
            break;
          }
        } catch (_) {}
      }
      activeStunTxId = null;
      stunWaiter = null;

      final localIps = await WanProtocol.getLocalIpv4Addresses();
      for (final ip in localIps) {
        myCandidates.add(WanCandidate(kind: 'host', ip: ip, port: udp.port));
      }

      ws.add(jsonEncode({
        'type': 'sig_candidates',
        'candidates': myCandidates.map((c) => c.toJson()).toList(),
      }));

      // Run 2.5s concurrent UDP punch burst
      final punchDeadline = DateTime.now().millisecondsSinceEpoch + 2500;
      Timer? punchTimer;
      punchTimer = Timer.periodic(const Duration(milliseconds: 120), (t) {
        if (_disposed ||
            punchConfirmed.isCompleted ||
            relayReadyCompleter.isCompleted ||
            DateTime.now().millisecondsSinceEpoch >= punchDeadline) {
          t.cancel();
          return;
        }
        final seen = <String>{};
        for (final ep in List.of(hostCandidates)) {
          final key = '${ep.addr.address}:${ep.port}';
          if (!seen.add(key)) continue;
          final body = Uint8List(9);
          final bd = ByteData.sublistView(body);
          final now = DateTime.now().millisecondsSinceEpoch;
          bd.setUint32(0, (now ~/ 0x100000000) & 0xFFFFFFFF, Endian.big);
          bd.setUint32(4, now & 0xFFFFFFFF, Endian.big);
          body[8] = 2; // client
          punchNonce++;
          final pkt = WanProtocol.encodeUdpPacket(
            sessionTag: keys.sessionTag,
            type: WanUdpPacketType.punchPing,
            pktNonce: punchNonce,
            direction: WanProtocol.dirPunch,
            key32: keys.punchKey,
            plaintext: body,
          );
          try {
            udp.send(pkt, ep.addr, ep.port);
          } catch (_) {}
        }
      });

      final outcome = await Future.any<String>([
        punchConfirmed.future.then((_) => 'p2p'),
        relayReadyCompleter.future.then((_) => 'relay'),
        Future<String>.delayed(const Duration(milliseconds: 2600), () => 'timeout'),
      ]);
      punchTimer.cancel();
      await sigSub.cancel();

      if (outcome == 'p2p' && punchConfirmed.isCompleted) {
        // Tier 2 succeeded: UDP P2P Direct!
        final peer = await punchConfirmed.future;
        _peerAddr = peer.addr;
        _peerPort = peer.port;
        _activeKind = 'wan_direct';
        _maxBitrateKbps = 14000;
        _connected = true;
        _lastPeerRxMs = DateTime.now().millisecondsSinceEpoch;
        p2pDataMode = true;
        _emitStage('UDP P2P 直连成功');

        // Close CloudHub signaling WS so cloud server carries 0 bytes!
        try {
          ws.add(jsonEncode({'type': 'p2p_established'}));
          await _wsSub?.cancel();
          _wsSub = null;
          await ws.close();
          _ws = null;
        } catch (_) {}

        await sigCtrl.close();
        _startUdpSessionLoops(udp, keys);
        return;
      }

      // Tier 3 fallback: CloudHub E2EE Relay!
      _emitStage('NAT 受限，自动切换云端中继…');
      await _udpSub?.cancel();
      _udpSub = null;
      try {
        udp.close();
      } catch (_) {}
      _udp = null;

      if (!relayReadyCompleter.isCompleted) {
        ws.add(jsonEncode({'type': 'enter_relay'}));
        final cap = await _waitForSignal(
          sigCtrl.stream,
          (m) => m['type'] == 'relay_active',
          const Duration(seconds: 4),
        );
        if (cap != null && cap['maxBitrateKbps'] is num) {
          maxRelayKbps = (cap['maxBitrateKbps'] as num).toInt();
        }
      } else {
        maxRelayKbps = await relayReadyCompleter.future;
      }

      switchedToRelayMode = true;
      await sigCtrl.close();

      if (ws.readyState != WebSocket.open) {
        throw StateError('云端中继通道已关闭');
      }

      _activeKind = 'wan_relay';
      _maxBitrateKbps = min(maxRelayKbps, 3500);
      _connected = true;
      _emitStage('云端中继已建立（端到端加密）');
    } catch (e) {
      await sigCtrl.close();
      await _cleanupInternal();
      rethrow;
    }
  }

  void _startUdpSessionLoops(RawDatagramSocket udp, WanSessionKeys keys) {
    // _udpSub is already listening on udp and switched into p2pDataMode.
    int lastKeepAliveMs = DateTime.now().millisecondsSinceEpoch;
    _udpMaintTimer = Timer.periodic(const Duration(milliseconds: 80), (_) {
      if (_disposed || !_connected) return;
      final now = DateTime.now().millisecondsSinceEpoch;
      if (now - _lastPeerRxMs > _udpIdleTimeoutMs) {
        _handleClosed('P2P 连接超时');
        return;
      }

      // Retransmit unacked reliable control messages
      final expired = <int>[];
      _unackedCtrl.forEach((seq, entry) {
        if (now - entry.lastSentMs < 90) return;
        if (++entry.retries > 25) {
          expired.add(seq);
          return;
        }
        entry.lastSentMs = now;
        for (final p in entry.payloads) {
          _sendUdpEncrypted(WanUdpPacketType.ctrlData, p);
        }
      });
      for (final seq in expired) {
        _unackedCtrl.remove(seq);
      }

      // Prune stale incomplete incoming control fragments
      if (_incomingCtrlFragAtMs.isNotEmpty) {
        final staleFrags = <int>[];
        _incomingCtrlFragAtMs.forEach((seq, ts) {
          if (now - ts > 3000) staleFrags.add(seq);
        });
        for (final seq in staleFrags) {
          _incomingCtrlFragAtMs.remove(seq);
          _incomingCtrlFrags.remove(seq);
        }
      }

      if (now - lastKeepAliveMs >= 2500) {
        lastKeepAliveMs = now;
        final ka = Uint8List(8);
        final bd = ByteData.sublistView(ka);
        bd.setUint32(0, (now ~/ 0x100000000) & 0xFFFFFFFF, Endian.big);
        bd.setUint32(4, now & 0xFFFFFFFF, Endian.big);
        _sendUdpEncrypted(WanUdpPacketType.keepAlive, ka);
      }
    });
  }

  void _onUdpDatagram(Datagram dg, WanSessionKeys keys) {
    final decoded = WanProtocol.tryDecodeUdpPacket(
      datagram: dg.data,
      expectedSessionTag: keys.sessionTag,
      expectedDirection: WanProtocol.dirHostToClient,
      key32: keys.hostToClientKey,
    );
    if (decoded == null) return;

    _lastPeerRxMs = DateTime.now().millisecondsSinceEpoch;
    _peerAddr = dg.address;
    _peerPort = dg.port;

    switch (decoded.type) {
      case WanUdpPacketType.videoShard:
      case WanUdpPacketType.videoFec:
        final res = _assembler.addPacket(decoded.type, decoded.plaintext);
        if (res.frame != null) {
          final pkt = DesktopFramePacket.tryDecode(res.frame!);
          if (pkt != null && !_videoCtrl.isClosed) {
            _videoCtrl.add(pkt);
          }
        }
        if (res.unrecoverableGap) {
          _sendVideoNackIdr();
        }
        break;
      case WanUdpPacketType.audioData:
        final pkt = DesktopFramePacket.tryDecode(decoded.plaintext);
        if (pkt != null && !_videoCtrl.isClosed) {
          _videoCtrl.add(pkt);
        }
        break;
      case WanUdpPacketType.ctrlData:
        _handleIncomingUdpCtrl(decoded.plaintext);
        break;
      case WanUdpPacketType.ctrlUnreliable:
        if (decoded.plaintext.length > 4) {
          _emitControlBytes(Uint8List.sublistView(decoded.plaintext, 4));
        }
        break;
      case WanUdpPacketType.ctrlAck:
        if (decoded.plaintext.length >= 4) {
          final ackSeq = ByteData.sublistView(decoded.plaintext).getUint32(0, Endian.big);
          _unackedCtrl.remove(ackSeq);
        }
        break;
      case WanUdpPacketType.keepAlive:
        break;
    }
  }

  void _handleIncomingUdpCtrl(Uint8List plain) {
    if (plain.length < 10) return;
    final bd = ByteData.sublistView(plain);
    final seq = bd.getUint32(0, Endian.big);
    final peerAck = bd.getUint32(4, Endian.big);
    final fragIdx = plain[8];
    final fragCount = plain[9];
    if (peerAck > 0) {
      _unackedCtrl.remove(peerAck);
    }
    if (fragCount <= 0 || fragIdx >= fragCount) return;

    final ack = Uint8List(4);
    ByteData.sublistView(ack).setUint32(0, seq, Endian.big);
    _sendUdpEncrypted(WanUdpPacketType.ctrlAck, ack);

    if (_seenHostCtrlSeqs.contains(seq)) return;
    if (_lastHostCtrlSeq > 64 && seq <= _lastHostCtrlSeq - 64) return;

    if (fragCount == 1) {
      _recordSeenHostCtrlSeq(seq);
      _emitControlBytes(Uint8List.sublistView(plain, 10));
      return;
    }

    final frags = _incomingCtrlFrags.putIfAbsent(seq, () {
      _incomingCtrlFragAtMs[seq] = DateTime.now().millisecondsSinceEpoch;
      return List<Uint8List?>.filled(fragCount, null);
    });
    if (frags.length != fragCount) return;
    frags[fragIdx] = Uint8List.sublistView(plain, 10);
    if (frags.any((f) => f == null)) return;

    _incomingCtrlFrags.remove(seq);
    _incomingCtrlFragAtMs.remove(seq);
    _recordSeenHostCtrlSeq(seq);
    final builder = BytesBuilder(copy: false);
    for (final f in frags) {
      builder.add(f!);
    }
    _emitControlBytes(builder.takeBytes());
  }

  void _recordSeenHostCtrlSeq(int seq) {
    _seenHostCtrlSeqs.add(seq);
    if (seq > _lastHostCtrlSeq) {
      _lastHostCtrlSeq = seq;
    }
    if (_seenHostCtrlSeqs.length > 96) {
      final floor = _lastHostCtrlSeq - 64;
      _seenHostCtrlSeqs.removeWhere((s) => s <= floor);
    }
  }

  static void _configureUdpSocketBuffers(RawDatagramSocket udp) {
    try {
      final level = Platform.isWindows ? 0xFFFF : 1; // SOL_SOCKET
      final rcvOpt = Platform.isWindows ? 0x1002 : 8; // SO_RCVBUF
      final sndOpt = Platform.isWindows ? 0x1001 : 7; // SO_SNDBUF
      final bufVal = Uint8List(4);
      ByteData.sublistView(bufVal).setInt32(0, 4 * 1024 * 1024, Endian.host);
      udp.setRawOption(RawSocketOption(level, rcvOpt, bufVal));
      final sndVal = Uint8List(4);
      ByteData.sublistView(sndVal).setInt32(0, 512 * 1024, Endian.host);
      udp.setRawOption(RawSocketOption(level, sndOpt, sndVal));
    } catch (_) {
      // Best-effort OS kernel buffer sizing
    }
  }

  void _emitControlBytes(Uint8List utf8Bytes) {
    try {
      final decoded = jsonDecode(utf8.decode(utf8Bytes));
      if (decoded is Map<String, dynamic> && !_controlCtrl.isClosed) {
        _controlCtrl.add(decoded);
      }
    } catch (_) {}
  }

  void _sendVideoNackIdr() {
    final now = DateTime.now().millisecondsSinceEpoch;
    if (now - _lastNackSentMs < 350) return;
    _lastNackSentMs = now;
    final nack = Uint8List(5);
    nack[4] = 1; // request immediate IDR keyframe
    _sendUdpEncrypted(WanUdpPacketType.videoNack, nack);
  }

  void _sendUdpEncrypted(int type, Uint8List plaintext) {
    final udp = _udp;
    final keys = _keys;
    final addr = _peerAddr;
    if (_disposed || udp == null || keys == null || addr == null || _peerPort <= 0) return;
    _sendNonce++;
    final datagram = WanProtocol.encodeUdpPacket(
      sessionTag: keys.sessionTag,
      type: type,
      pktNonce: _sendNonce,
      direction: WanProtocol.dirClientToHost,
      key32: keys.clientToHostKey,
      plaintext: plaintext,
    );
    try {
      udp.send(datagram, addr, _peerPort);
    } catch (_) {}
  }

  void _onLanData(dynamic data) {
    if (_disposed) return;
    if (data is Uint8List) {
      final pkt = DesktopFramePacket.tryDecode(data);
      if (pkt != null && !_videoCtrl.isClosed) _videoCtrl.add(pkt);
      return;
    }
    if (data is List<int>) {
      final pkt = DesktopFramePacket.tryDecode(Uint8List.fromList(data));
      if (pkt != null && !_videoCtrl.isClosed) _videoCtrl.add(pkt);
      return;
    }
    if (data is String) {
      try {
        final decoded = jsonDecode(data);
        if (decoded is Map<String, dynamic> && !_controlCtrl.isClosed) {
          _controlCtrl.add(decoded);
        }
      } catch (_) {}
    }
  }

  void _onRelayWsData(dynamic data) {
    if (_disposed) return;
    final keys = _keys;
    if (keys == null) return;

    if (data is String) {
      if (data.contains('"peer_left"')) {
        _handleClosed('电脑端已断开会话');
      }
      return;
    }

    final bytes = data is Uint8List
        ? data
        : (data is List<int> ? Uint8List.fromList(data) : null);
    if (bytes == null) return;

    final env = WanProtocol.tryDecodeRelayEnvelope(
      envelope: bytes,
      expectedSessionTag: keys.sessionTag,
      expectedDirection: WanProtocol.dirHostToClient,
      key32: keys.hostToClientKey,
    );
    if (env == null) return;

    if (env.channel == WanProtocol.relayChannelVideo ||
        env.channel == WanProtocol.relayChannelAudio) {
      final pkt = DesktopFramePacket.tryDecode(env.plaintext);
      if (pkt != null && !_videoCtrl.isClosed) _videoCtrl.add(pkt);
    } else if (env.channel == WanProtocol.relayChannelControl) {
      _emitControlBytes(env.plaintext);
    }
  }

  @override
  void sendControl(Map<String, dynamic> message) {
    if (_disposed || !_connected) return;
    final jsonStr = jsonEncode(message);

    if (_activeKind == 'lan_ws') {
      final ws = _ws;
      if (ws != null && ws.readyState == WebSocket.open) {
        try {
          ws.add(jsonStr);
        } catch (_) {}
      }
      return;
    }

    if (_activeKind == 'wan_relay') {
      final ws = _ws;
      final keys = _keys;
      if (ws != null && ws.readyState == WebSocket.open && keys != null) {
        _sendNonce++;
        final env = WanProtocol.encodeRelayEnvelope(
          sessionTag: keys.sessionTag,
          channel: WanProtocol.relayChannelControl,
          seqNonce: _sendNonce,
          direction: WanProtocol.dirClientToHost,
          key32: keys.clientToHostKey,
          plaintext: Uint8List.fromList(utf8.encode(jsonStr)),
        );
        try {
          ws.add(env);
        } catch (_) {}
      }
      return;
    }

    if (_activeKind == 'wan_direct') {
      final utf8Bytes = Uint8List.fromList(utf8.encode(jsonStr));
      final type = message['type']?.toString() ?? '';

      // Route high-frequency unreliable control (mouse_move / ping) onto a dedicated
      // CtrlUnreliable channel with its own sequence space so packet drops or reordering
      // never interfere with reliable clicks, keys, or configure messages.
      if ((type == 'mouse_move' || type == 'ping') && utf8Bytes.length <= _ctrlFragMax) {
        _nextUnreliableCtrlSeq++;
        final payload = Uint8List(4 + utf8Bytes.length);
        ByteData.sublistView(payload).setUint32(0, _nextUnreliableCtrlSeq, Endian.big);
        payload.setRange(4, payload.length, utf8Bytes);
        _sendUdpEncrypted(WanUdpPacketType.ctrlUnreliable, payload);
        return;
      }

      _nextCtrlSeq++;
      final seq = _nextCtrlSeq;
      final fragCount = max(1, (utf8Bytes.length + _ctrlFragMax - 1) ~/ _ctrlFragMax);
      if (fragCount > 250) return;

      final payloads = <Uint8List>[];
      for (int i = 0; i < fragCount; i++) {
        final offset = i * _ctrlFragMax;
        final len = min(_ctrlFragMax, utf8Bytes.length - offset);
        final payload = Uint8List(10 + len);
        final bd = ByteData.sublistView(payload);
        bd.setUint32(0, seq, Endian.big);
        bd.setUint32(4, _lastHostCtrlSeq, Endian.big);
        payload[8] = i;
        payload[9] = fragCount;
        payload.setRange(10, 10 + len, utf8Bytes, offset);
        payloads.add(payload);
      }

      // Insert before sending so an immediate ACK never races ahead of registration.
      _unackedCtrl[seq] = _PendingCtrl(seq, payloads, DateTime.now().millisecondsSinceEpoch);
      for (final p in payloads) {
        _sendUdpEncrypted(WanUdpPacketType.ctrlData, p);
      }
    }
  }

  Future<(Map<String, dynamic>, String)> _createWanSession(String relayBase, String relayToken) async {
    Future<HttpClientResponse> postTo(HttpClient client, String base) async {
      final uri = Uri.parse(
        '$base/api/remote/sessions?token=${Uri.encodeQueryComponent(relayToken)}',
      );
      final req = await client.postUrl(uri);
      req.followRedirects = false;
      req.headers.set(HttpHeaders.authorizationHeader, 'Bearer $relayToken');
      req.headers.contentType = ContentType.json;
      req.write(jsonEncode({
        'hostId': endpoint.hostId,
        'deviceId': endpoint.deviceId,
        'deviceName': endpoint.deviceName,
        'kind': 'desktop',
      }));
      return req.close().timeout(const Duration(seconds: 6));
    }

    final client = HttpClient()..connectionTimeout = const Duration(seconds: 6);
    try {
      var effectiveBase = relayBase;
      var resp = await postTo(client, effectiveBase);
      if ((resp.statusCode == 301 || resp.statusCode == 302 || resp.statusCode == 307 || resp.statusCode == 308 || resp.statusCode == 405) &&
          effectiveBase.startsWith('http://')) {
        await resp.drain<void>();
        effectiveBase = 'https://${effectiveBase.substring('http://'.length)}';
        resp = await postTo(client, effectiveBase);
      }
      final body = await resp.transform(utf8.decoder).join();
      if (resp.statusCode == 401) {
        throw StateError('CloudHub 设备 Token 鉴权失败');
      }
      if (resp.statusCode == 404) {
        throw StateError('目标电脑当前未连接 CloudHub 云端中继');
      }
      if (resp.statusCode != 200) {
        throw StateError('CloudHub 创建会话失败 (${resp.statusCode})');
      }
      final decoded = jsonDecode(body);
      if (decoded is Map<String, dynamic> && decoded['ok'] == true) {
        return (decoded, effectiveBase);
      }
      throw StateError(decoded is Map ? (decoded['error']?.toString() ?? '会话创建失败') : '会话创建失败');
    } finally {
      client.close(force: true);
    }
  }

  static Uri _buildWsUri(String relayBase, String pathAndQuery) {
    final base = Uri.parse(relayBase);
    final scheme = (base.scheme == 'https' || base.scheme == 'wss') ? 'wss' : 'ws';
    final portPart = base.hasPort ? ':${base.port}' : '';
    final prefix = base.path.endsWith('/') ? base.path.substring(0, base.path.length - 1) : base.path;
    return Uri.parse('$scheme://${base.host}$portPart$prefix$pathAndQuery');
  }

  static Future<Map<String, dynamic>?> _waitForSignal(
    Stream<Map<String, dynamic>> stream,
    bool Function(Map<String, dynamic>) predicate,
    Duration timeout,
  ) async {
    try {
      return await stream.firstWhere(predicate).timeout(timeout);
    } catch (_) {
      return null;
    }
  }

  void _handleClosed(String? reason) {
    if (!_connected && _disposed) return;
    _connected = false;
    _udpMaintTimer?.cancel();
    _udpMaintTimer = null;
    if (!_closedCtrl.isClosed) {
      _closedCtrl.add(reason);
    }
  }

  Future<void> _cleanupInternal() async {
    _connected = false;
    _udpMaintTimer?.cancel();
    _udpMaintTimer = null;
    await _wsSub?.cancel();
    _wsSub = null;
    final ws = _ws;
    _ws = null;
    if (ws != null) {
      try {
        await ws.close();
      } catch (_) {}
    }
    await _udpSub?.cancel();
    _udpSub = null;
    final udp = _udp;
    _udp = null;
    if (udp != null) {
      try {
        udp.close();
      } catch (_) {}
    }
    _unackedCtrl.clear();
    _seenHostCtrlSeqs.clear();
    _incomingCtrlFrags.clear();
    _incomingCtrlFragAtMs.clear();
    _nextUnreliableCtrlSeq = 0;
    _assembler.reset();
  }

  @override
  Future<void> disconnect() async {
    if (_disposed) return;
    _disposed = true;
    await _cleanupInternal();
    await _videoCtrl.close();
    await _controlCtrl.close();
    await _closedCtrl.close();
    await _stageCtrl.close();
  }
}
