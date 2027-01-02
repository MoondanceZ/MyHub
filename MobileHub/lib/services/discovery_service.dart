import 'dart:async';
import 'dart:convert';
import 'dart:io';

import '../models/hub_models.dart';

class DiscoveryService {
  static const int discoveryPort = 48766;

  RawDatagramSocket? _socket;
  Timer? _probeTimer;
  Duration _probeInterval = const Duration(seconds: 4);
  final Set<String> _knownIps = {};
  final Map<String, DiscoveredHost> _hosts = {};
  final StreamController<List<DiscoveredHost>> _controller =
      StreamController<List<DiscoveredHost>>.broadcast();

  Stream<List<DiscoveredHost>> get stream => _controller.stream;
  List<DiscoveredHost> get currentHosts => _sortedHosts();
  bool get isRunning => _probeTimer != null;

  Future<void> start({Duration interval = const Duration(seconds: 4)}) async {
    _probeInterval = interval;
    if (_socket != null) {
      _restartTimer();
      sendProbe();
      return;
    }
    try {
      _socket = await RawDatagramSocket.bind(
        InternetAddress.anyIPv4,
        discoveryPort,
        reuseAddress: true,
        reusePort: false,
      );
      _socket!.broadcastEnabled = true;
      _socket!.listen(_onEvent, onError: (_) {});
    } catch (_) {
      // Fallback to ephemeral port if 48766 is busy
      try {
        _socket = await RawDatagramSocket.bind(InternetAddress.anyIPv4, 0);
        _socket!.broadcastEnabled = true;
        _socket!.listen(_onEvent, onError: (_) {});
      } catch (_) {
        return;
      }
    }
    sendProbe();
    _restartTimer();
  }

  void _restartTimer() {
    _probeTimer?.cancel();
    _probeTimer = Timer.periodic(_probeInterval, (_) {
      _pruneStale();
      sendProbe();
    });
  }

  void setProbing({
    required bool enabled,
    Duration interval = const Duration(seconds: 4),
  }) {
    if (!enabled) {
      stop();
      return;
    }
    if (_socket != null && _probeTimer != null && _probeInterval == interval) {
      return;
    }
    unawaited(start(interval: interval));
  }

  void setKnownHostIps(Iterable<String> ips) {
    _knownIps
      ..clear()
      ..addAll(ips.map((e) => e.trim()).where((e) => e.isNotEmpty && e != '127.0.0.1'));
  }

  void sendProbe({Iterable<String> extraIps = const []}) {
    final sock = _socket;
    if (sock == null) return;
    final payload = utf8.encode('{"type":"mobilehub-discover"}');
    try {
      sock.send(payload, InternetAddress('255.255.255.255'), discoveryPort);
    } catch (_) {}
    final targets = <String>{..._knownIps, ...extraIps};
    for (final ip in targets) {
      final addr = InternetAddress.tryParse(ip.trim());
      if (addr == null || addr.isLoopback) continue;
      try {
        sock.send(payload, addr, discoveryPort);
      } catch (_) {}
    }
  }

  void _onEvent(RawSocketEvent event) {
    if (event != RawSocketEvent.read) return;
    final dg = _socket?.receive();
    if (dg == null) return;
    try {
      final map = jsonDecode(utf8.decode(dg.data));
      if (map is! Map<String, dynamic>) return;
      final type = map['type']?.toString() ?? '';
      if (type != 'mobilehub-announce' && type != 'mobilehub-beacon') return;
      final hostId = (map['hostId'] ?? dg.address.address).toString();
      final ip = (map['ip'] ?? dg.address.address).toString();
      if (ip.isEmpty || ip == '127.0.0.1') return;
      final name = (map['name'] ?? 'DeskHub').toString();
      final port = (map['port'] as num?)?.toInt() ?? 8765;
      final version = (map['version'] ?? '').toString();
      final prev = _hosts[hostId];
      final changed = prev == null ||
          prev.name != name ||
          prev.ip != ip ||
          prev.port != port ||
          prev.version != version;
      _hosts[hostId] = DiscoveredHost(
        hostId: hostId,
        name: name,
        ip: ip,
        port: port,
        version: version,
        lastSeenMs: DateTime.now().millisecondsSinceEpoch,
      );
      if (changed) {
        _controller.add(_sortedHosts());
      }
    } catch (_) {}
  }

  void _pruneStale() {
    final now = DateTime.now().millisecondsSinceEpoch;
    final staleMs = (_probeInterval.inMilliseconds * 4).clamp(15000, 90000);
    final before = _hosts.length;
    _hosts.removeWhere((_, h) => now - h.lastSeenMs > staleMs);
    if (_hosts.length != before) {
      _controller.add(_sortedHosts());
    }
  }

  List<DiscoveredHost> _sortedHosts() {
    final list = _hosts.values.toList();
    list.sort((a, b) => b.lastSeenMs.compareTo(a.lastSeenMs));
    return list;
  }

  void stop() {
    _probeTimer?.cancel();
    _probeTimer = null;
    _socket?.close();
    _socket = null;
  }

  void dispose() {
    stop();
    _controller.close();
  }

  static ParsedQrPayload? parsePairingQr(String raw) {
    final trimmed = raw.trim();
    if (trimmed.isEmpty) return null;
    final uri = Uri.tryParse(trimmed);
    if (uri == null) return null;

    if (uri.scheme == 'mobilehub' && uri.host == 'connect') {
      final host = uri.queryParameters['host']?.trim() ?? '';
      if (host.isEmpty) return null;
      return ParsedQrPayload(
        host: host,
        port: int.tryParse(uri.queryParameters['port'] ?? '') ?? 8765,
        hostId: uri.queryParameters['hostId']?.trim() ?? '',
        name: uri.queryParameters['name']?.trim() ?? 'DeskHub',
        pairToken: uri.queryParameters['pairToken']?.trim() ?? '',
      );
    }
    return null;
  }
}
