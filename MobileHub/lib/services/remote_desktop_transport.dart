import 'dart:async';
import 'dart:convert';
import 'dart:io';
import 'dart:typed_data';

import '../models/remote_desktop_models.dart';

/// Transport-agnostic client interface for remote desktop sessions.
/// V1 uses [WebSocketDesktopTransport] over LAN ws://; V2 can plug in a WAN WSS Relay
/// or WebRTC DataChannel transport with zero changes to the UI or decoder.
abstract class RemoteDesktopTransport {
  DesktopEndpoint get endpoint;
  bool get isConnected;
  String get activeTransportKind => 'lan_ws';
  int? get maxBitrateKbps => null;
  Stream<DesktopFramePacket> get videoFrames;
  Stream<Map<String, dynamic>> get controlMessages;
  Stream<String?> get closed;
  Stream<String> get stageChanges => const Stream.empty();

  Future<void> connect();
  void sendControl(Map<String, dynamic> message);
  Future<void> disconnect();
}

class WebSocketDesktopTransport implements RemoteDesktopTransport {
  WebSocketDesktopTransport(this.endpoint);

  @override
  final DesktopEndpoint endpoint;

  final StreamController<DesktopFramePacket> _videoCtrl =
      StreamController<DesktopFramePacket>.broadcast();
  final StreamController<Map<String, dynamic>> _controlCtrl =
      StreamController<Map<String, dynamic>>.broadcast();
  final StreamController<String?> _closedCtrl =
      StreamController<String?>.broadcast();

  WebSocket? _ws;
  StreamSubscription<dynamic>? _sub;
  bool _disposed = false;

  @override
  bool get isConnected => !_disposed && _ws?.readyState == WebSocket.open;

  @override
  String get activeTransportKind => 'lan_ws';

  @override
  int? get maxBitrateKbps => null;

  @override
  Stream<String> get stageChanges => const Stream.empty();

  @override
  Stream<DesktopFramePacket> get videoFrames => _videoCtrl.stream;

  @override
  Stream<Map<String, dynamic>> get controlMessages => _controlCtrl.stream;

  @override
  Stream<String?> get closed => _closedCtrl.stream;

  @override
  Future<void> connect() async {
    if (_disposed) return;
    final ws = await WebSocket.connect(
      endpoint.uri.toString(),
      headers: {
        'Authorization': 'Bearer ${endpoint.token}',
      },
    ).timeout(const Duration(seconds: 6));
    if (_disposed) {
      await ws.close();
      return;
    }
    ws.pingInterval = const Duration(seconds: 10);
    _ws = ws;
    _sub = ws.listen(
      _onData,
      onError: (Object err) => _handleClosed('连接异常：$err'),
      onDone: () => _handleClosed(null),
      cancelOnError: true,
    );
  }

  void _onData(dynamic data) {
    if (_disposed) return;
    if (data is Uint8List) {
      final pkt = DesktopFramePacket.tryDecode(data);
      if (pkt != null && !_videoCtrl.isClosed) {
        _videoCtrl.add(pkt);
      }
      return;
    }
    if (data is List<int>) {
      final pkt = DesktopFramePacket.tryDecode(Uint8List.fromList(data));
      if (pkt != null && !_videoCtrl.isClosed) {
        _videoCtrl.add(pkt);
      }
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

  void _handleClosed(String? reason) {
    _ws = null;
    if (!_closedCtrl.isClosed) {
      _closedCtrl.add(reason);
    }
  }

  @override
  void sendControl(Map<String, dynamic> message) {
    final ws = _ws;
    if (_disposed || ws == null || ws.readyState != WebSocket.open) return;
    try {
      ws.add(jsonEncode(message));
    } catch (_) {}
  }

  @override
  Future<void> disconnect() async {
    if (_disposed) return;
    _disposed = true;
    await _sub?.cancel();
    _sub = null;
    final ws = _ws;
    _ws = null;
    if (ws != null) {
      try {
        await ws.close();
      } catch (_) {}
    }
    await _videoCtrl.close();
    await _controlCtrl.close();
    await _closedCtrl.close();
  }
}
