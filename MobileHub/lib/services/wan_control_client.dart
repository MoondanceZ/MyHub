import 'dart:async';
import 'dart:convert';
import 'dart:io';
import 'dart:typed_data';

import 'wan_crypto.dart';
import 'wan_protocol.dart';

/// Persistent end-to-end encrypted MobileHub control/telemetry channel over CloudHub.
/// Reuses CloudHub's /api/remote/sessions (kind="control") + /ws/remote/session/{id}
/// and the exact same X25519 + HMAC(pairToken) + ChaCha20-Poly1305 encryption as Remote Desktop.
class WanControlClient {
  WanControlClient._(this._ws);

  final WebSocket _ws;
  WanSessionKeys? _keys;
  StreamSubscription<dynamic>? _sub;
  final StreamController<String> _msgCtrl = StreamController<String>.broadcast();
  final StreamController<({String txId, int chunkSeq, Uint8List data})> _fileCtrl =
      StreamController<({String txId, int chunkSeq, Uint8List data})>.broadcast();
  final StreamController<void> _doneCtrl = StreamController<void>.broadcast();
  final List<String> _pendingBeforeListen = [];
  bool _hasMessageListener = false;
  int _sendNonce = 0;
  bool _closed = false;

  Stream<String> get messages => _msgCtrl.stream;
  Stream<({String txId, int chunkSeq, Uint8List data})> get fileChunks => _fileCtrl.stream;
  Stream<void> get done => _doneCtrl.stream;
  bool get isOpen => !_closed && _ws.readyState == WebSocket.open;

  /// Attaches a message listener and immediately replays any E2EE messages
  /// (such as DeskHub's initial `hello` snapshot) that arrived during handshake.
  StreamSubscription<String> listenMessages(void Function(String) onMessage) {
    _hasMessageListener = true;
    final sub = _msgCtrl.stream.listen(onMessage);
    if (_pendingBeforeListen.isNotEmpty) {
      final buffered = List<String>.from(_pendingBeforeListen);
      _pendingBeforeListen.clear();
      for (final msg in buffered) {
        onMessage(msg);
      }
    }
    return sub;
  }

  static Future<WanControlClient> connect({
    required String relayUrl,
    required String relayToken,
    required String hostId,
    required String pairToken,
    required String deviceId,
    required String deviceName,
    Duration timeout = const Duration(seconds: 10),
  }) async {
    final cleanBase = relayUrl.trim().replaceAll(RegExp(r'/+$'), '');
    final cleanTok = relayToken.trim();

    // 1. Create a CloudHub control session (with automatic http->https retry on redirect)
    final sessionInfo = await _createControlSession(
      cleanBase,
      cleanTok,
      hostId: hostId,
      deviceId: deviceId,
      deviceName: deviceName,
      timeout: timeout,
    );
    final effectiveBase = sessionInfo.$2;
    final sessionId = sessionInfo.$1['sessionId']?.toString() ?? '';
    if (sessionId.isEmpty) {
      throw StateError('CloudHub 未返回控制会话 ID');
    }

    // 2. Join rendezvous room WebSocket (single-subscription stream!)
    final wsUri = buildCloudWsUri(
      effectiveBase,
      '/ws/remote/session/${Uri.encodeComponent(sessionId)}?role=client&token=${Uri.encodeQueryComponent(cleanTok)}',
    );
    final ws = await WebSocket.connect(
      wsUri.toString(),
      headers: {'Authorization': 'Bearer $cleanTok'},
    ).timeout(timeout);
    ws.pingInterval = const Duration(seconds: 35);

    final client = WanControlClient._(ws);
    final sigCtrl = StreamController<Map<String, dynamic>>.broadcast();
    final earlyFrames = <Uint8List>[];
    bool handshakeDone = false;

    client._sub = ws.listen(
      (dynamic data) {
        if (handshakeDone) {
          client._onData(data);
          return;
        }
        if (data is String) {
          try {
            final decoded = jsonDecode(data);
            if (decoded is Map<String, dynamic> && !sigCtrl.isClosed) {
              sigCtrl.add(decoded);
            }
          } catch (_) {}
        } else if (data is Uint8List) {
          earlyFrames.add(data);
        } else if (data is List<int>) {
          earlyFrames.add(Uint8List.fromList(data));
        }
      },
      onError: (_) {
        if (!sigCtrl.isClosed) sigCtrl.close();
        if (handshakeDone) client._finish();
      },
      onDone: () {
        if (!sigCtrl.isClosed) sigCtrl.close();
        if (handshakeDone) client._finish();
      },
      cancelOnError: false,
    );

    try {
      // 3. Mutual X25519 + HMAC(pairToken) authentication
      final kp = WanCrypto.generateX25519KeyPair();
      final clientNonce = WanCrypto.randomBytes(16);
      final clientPubB64 = base64Encode(kp.publicKey);
      final clientNonceB64 = base64Encode(clientNonce);
      final clientProof = WanCrypto.computeClientProof(
        pairToken: pairToken,
        sessionId: sessionId,
        deviceId: deviceId,
        clientPubBase64: clientPubB64,
        clientNonceBase64: clientNonceB64,
      );

      ws.add(jsonEncode({
        'type': 'sig_hello',
        'deviceId': deviceId,
        'deviceName': deviceName,
        'clientPub': clientPubB64,
        'clientNonce': clientNonceB64,
        'authProof': clientProof,
      }));

      Map<String, dynamic>? welcome;
      try {
        welcome = await sigCtrl.stream
            .firstWhere((m) => m['type'] == 'sig_welcome' || m['type'] == 'sig_reject' || m['type'] == 'peer_left')
            .timeout(timeout);
      } catch (_) {
        welcome = null;
      }

      if (welcome == null) {
        throw StateError('等待电脑云端响应超时');
      }
      if (welcome['type'] == 'sig_reject') {
        throw StateError(welcome['reason']?.toString() ?? '电脑拒绝了云端连接');
      }
      if (welcome['type'] == 'peer_left') {
        throw StateError('电脑已断开握手');
      }

      final respHostId = welcome['hostId']?.toString() ?? hostId;
      final hostPubB64 = welcome['hostPub']?.toString() ?? '';
      final hostNonceB64 = welcome['hostNonce']?.toString() ?? '';
      final hostProof = welcome['authProof']?.toString() ?? '';

      final expectedHostProof = WanCrypto.computeHostProof(
        pairToken: pairToken,
        sessionId: sessionId,
        hostId: respHostId,
        hostPubBase64: hostPubB64,
        hostNonceBase64: hostNonceB64,
        clientNonceBase64: clientNonceB64,
      );
      if (!WanCrypto.verifyProof(expectedHostProof, hostProof)) {
        throw StateError('电脑端身份校验失败');
      }

      final hostPub = base64Decode(hostPubB64);
      final hostNonce = base64Decode(hostNonceB64);
      client._keys = WanCrypto.deriveSessionKeys(
        myPrivateKey: kp.privateKey,
        peerPublicKey: hostPub,
        pairToken: pairToken,
        hostNonce16: hostNonce,
        clientNonce16: clientNonce,
        sessionId: sessionId,
      );

      // Tell CloudHub room to enter binary relay mode (if host hasn't already)
      ws.add(jsonEncode({'type': 'enter_relay'}));

      handshakeDone = true;
      await sigCtrl.close();

      // Replay any encrypted frames (e.g., initial hello) that arrived before mode switch
      for (final frame in earlyFrames) {
        client._onData(frame);
      }
      return client;
    } catch (_) {
      await sigCtrl.close();
      await client.close();
      rethrow;
    }
  }

  bool sendJson(Map<String, dynamic> data) {
    final keys = _keys;
    if (!isOpen || keys == null) return false;
    try {
      final utf8Bytes = Uint8List.fromList(utf8.encode(jsonEncode(data)));
      final nonce = ++_sendNonce;
      final env = WanProtocol.encodeRelayEnvelope(
        sessionTag: keys.sessionTag,
        channel: WanProtocol.relayChannelControl,
        seqNonce: nonce,
        direction: WanProtocol.dirClientToHost,
        key32: keys.clientToHostKey,
        plaintext: utf8Bytes,
      );
      _ws.add(env);
      return true;
    } catch (_) {
      return false;
    }
  }

  bool sendVoicePcm(Uint8List pcm) {
    final keys = _keys;
    if (!isOpen || keys == null || pcm.isEmpty) return false;
    try {
      final nonce = ++_sendNonce;
      final env = WanProtocol.encodeRelayEnvelope(
        sessionTag: keys.sessionTag,
        channel: WanProtocol.relayChannelVoice,
        seqNonce: nonce,
        direction: WanProtocol.dirClientToHost,
        key32: keys.clientToHostKey,
        plaintext: pcm,
      );
      _ws.add(env);
      return true;
    } catch (_) {
      return false;
    }
  }

  bool sendFileChunk({
    required String txId,
    required int chunkSeq,
    required Uint8List data,
  }) {
    final keys = _keys;
    if (!isOpen || keys == null) return false;
    try {
      final frame = WanProtocol.encodeFileChunk(
        txId: txId,
        chunkSeq: chunkSeq,
        data: data,
      );
      final nonce = ++_sendNonce;
      final env = WanProtocol.encodeRelayEnvelope(
        sessionTag: keys.sessionTag,
        channel: WanProtocol.relayChannelFile,
        seqNonce: nonce,
        direction: WanProtocol.dirClientToHost,
        key32: keys.clientToHostKey,
        plaintext: frame,
      );
      _ws.add(env);
      return true;
    } catch (_) {
      return false;
    }
  }

  void _onData(dynamic data) {
    final keys = _keys;
    if (_closed || keys == null) return;
    if (data is String) {
      if (data.contains('"peer_left"')) {
        _finish();
      }
      return;
    }
    final bytes = data is Uint8List
        ? data
        : (data is List<int> ? Uint8List.fromList(data) : null);
    if (bytes == null) return;

    final decoded = WanProtocol.tryDecodeRelayEnvelope(
      envelope: bytes,
      expectedSessionTag: keys.sessionTag,
      expectedDirection: WanProtocol.dirHostToClient,
      key32: keys.hostToClientKey,
    );
    if (decoded != null && decoded.channel == WanProtocol.relayChannelControl) {
      try {
        final text = utf8.decode(decoded.plaintext);
        if (!_msgCtrl.isClosed) {
          if (_hasMessageListener) {
            _msgCtrl.add(text);
          } else {
            _pendingBeforeListen.add(text);
          }
        }
      } catch (_) {}
    } else if (decoded != null && decoded.channel == WanProtocol.relayChannelFile) {
      final chunk = WanProtocol.tryDecodeFileChunk(decoded.plaintext);
      if (chunk != null && !_fileCtrl.isClosed) {
        _fileCtrl.add(chunk);
      }
    }
  }

  void _finish() {
    if (_closed) return;
    _closed = true;
    unawaited(_sub?.cancel());
    _sub = null;
    if (!_doneCtrl.isClosed) {
      _doneCtrl.add(null);
      _doneCtrl.close();
    }
    if (!_msgCtrl.isClosed) {
      _msgCtrl.close();
    }
    if (!_fileCtrl.isClosed) {
      _fileCtrl.close();
    }
  }

  Future<void> close() async {
    if (_closed) return;
    _closed = true;
    await _sub?.cancel();
    _sub = null;
    try {
      await _ws.close();
    } catch (_) {}
    if (!_doneCtrl.isClosed) _doneCtrl.close();
    if (!_msgCtrl.isClosed) _msgCtrl.close();
    if (!_fileCtrl.isClosed) _fileCtrl.close();
  }

  static Uri buildCloudWsUri(String relayBase, String pathAndQuery) {
    final base = Uri.parse(relayBase);
    final scheme = (base.scheme == 'https' || base.scheme == 'wss') ? 'wss' : 'ws';
    final portPart = base.hasPort ? ':${base.port}' : '';
    final prefix = base.path.endsWith('/') ? base.path.substring(0, base.path.length - 1) : base.path;
    return Uri.parse('$scheme://${base.host}$portPart$prefix$pathAndQuery');
  }

  static Future<(Map<String, dynamic>, String)> _createControlSession(
    String relayBase,
    String relayToken, {
    required String hostId,
    required String deviceId,
    required String deviceName,
    required Duration timeout,
  }) async {
    Future<HttpClientResponse> postTo(HttpClient client, String base) async {
      final uri = Uri.parse(
        '$base/api/remote/sessions?token=${Uri.encodeQueryComponent(relayToken)}',
      );
      final req = await client.postUrl(uri);
      req.followRedirects = false;
      req.headers.set(HttpHeaders.authorizationHeader, 'Bearer $relayToken');
      req.headers.contentType = ContentType.json;
      req.write(jsonEncode({
        'hostId': hostId,
        'deviceId': deviceId,
        'deviceName': deviceName,
        'kind': 'control',
      }));
      return req.close().timeout(timeout);
    }

    final client = HttpClient()..connectionTimeout = timeout;
    try {
      var effectiveBase = relayBase;
      var resp = await postTo(client, effectiveBase);

      // Handle HTTP->HTTPS redirect cleanly without turning POST into GET or dropping auth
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
        throw StateError('目标电脑当前未连接 CloudHub');
      }
      if (resp.statusCode != 200) {
        throw StateError('CloudHub 创建控制会话失败 (${resp.statusCode})');
      }
      final decoded = jsonDecode(body);
      if (decoded is Map<String, dynamic> && decoded['ok'] == true) {
        return (decoded, effectiveBase);
      }
      throw StateError(decoded is Map ? (decoded['error']?.toString() ?? '控制会话创建失败') : '控制会话创建失败');
    } finally {
      client.close(force: true);
    }
  }
}
