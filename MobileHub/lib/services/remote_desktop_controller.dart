import 'dart:async';
import 'dart:convert';
import 'dart:io';

import 'package:flutter/foundation.dart';
import 'package:flutter/services.dart';
import 'package:shared_preferences/shared_preferences.dart';

import '../models/remote_desktop_models.dart';
import 'native_bridge.dart';
import 'remote_desktop_transport.dart';
import 'wan_desktop_transport.dart';

enum RemoteDesktopState { connecting, connected, reconnecting, disconnected, error }

typedef DesktopTransportFactory = RemoteDesktopTransport Function(DesktopEndpoint endpoint);
typedef HardwareVideoSink = void Function(DesktopFramePacket packet);

class RemoteDesktopController extends ChangeNotifier {
  RemoteDesktopController({
    required this.endpoint,
    int initialMonitorIndex = 0,
    List<RemoteMonitorInfo> initialMonitors = const [],
    DesktopTransportFactory? transportFactory,
    bool enableNativeDecoder = true,
    @visibleForTesting HardwareVideoSink? hardwareVideoSink,
  })  : _activeMonitorIndex = initialMonitorIndex,
        _monitors = List<RemoteMonitorInfo>.from(initialMonitors),
        _transportFactory = transportFactory ?? AdaptiveDesktopTransport.new,
        _enableNativeDecoder = enableNativeDecoder,
        _hardwareVideoSink = hardwareVideoSink;

  static const MethodChannel _decoderChannel =
      MethodChannel('com.deskhub.mobile_hub/desktop_decoder');
  static const BasicMessageChannel<ByteData?> _mediaBinChannel =
      BasicMessageChannel<ByteData?>(
    'com.deskhub.mobile_hub/desktop_media_bin',
    BinaryCodec(),
  );

  static const List<DesktopMacroEntry> defaultMacros = [
    DesktopMacroEntry(combo: 'Alt+C', label: '剪切板'),
    DesktopMacroEntry(combo: 'Ctrl+Shift+A', label: '飞书截图'),
    DesktopMacroEntry(combo: 'Ctrl+C', label: '复制'),
    DesktopMacroEntry(combo: 'Ctrl+V', label: '粘贴'),
    DesktopMacroEntry(combo: 'Ctrl+Z', label: '撤销'),
    DesktopMacroEntry(combo: 'Ctrl+S', label: '保存'),
    DesktopMacroEntry(combo: 'Alt+Tab', label: '切换窗口'),
    DesktopMacroEntry(combo: 'Win+D', label: '显示桌面'),
    DesktopMacroEntry(combo: 'Win+Shift+S', label: '区域截图'),
    DesktopMacroEntry(combo: 'Ctrl+Shift+Esc', label: '任务管理'),
  ];

  static const List<String> modOrder = ['Ctrl', 'Shift', 'Alt', 'Win'];

  final DesktopEndpoint endpoint;
  final DesktopTransportFactory _transportFactory;
  final bool _enableNativeDecoder;
  final HardwareVideoSink? _hardwareVideoSink;

  RemoteDesktopTransport? _transport;
  StreamSubscription<DesktopFramePacket>? _videoSub;
  StreamSubscription<Map<String, dynamic>>? _ctrlSub;
  StreamSubscription<String?>? _closeSub;
  StreamSubscription<String>? _stageSub;
  String _connectionStage = '';
  String _activeTransportKind = 'lan_ws';
  Timer? _pingTimer;
  Timer? _statsTimer;
  Timer? _reconnectTimer;
  Timer? _moveFlushTimer;
  Timer? _renderWatchdogTimer;
  bool _renderedInEpoch = false;
  int _watchdogAttempts = 0;

  bool _disposed = false;
  bool _manualClose = false;
  int _reconnectAttempts = 0;

  // Decoder & video output state
  int? _textureId;
  bool _hasVideoFrame = false;
  Uint8List? _jpegFrame;
  bool _usingJpeg = false;
  int? _lastVideoSeq;
  int? _lastVideoCodec;
  int _lastVideoWidth = 0;
  int _lastVideoHeight = 0;
  bool _awaitingKeyFrame = true;
  int _lastKeyReqMs = 0;
  int _droppedCorruptFrames = 0;

  // Stream & settings state
  RemoteDesktopState _state = RemoteDesktopState.connecting;
  String? _errorMessage;
  List<RemoteMonitorInfo> _monitors;
  int _activeMonitorIndex;
  DesktopQualityPreset _quality = DesktopQualityPreset.ultra;
  int _targetFps = 60;
  bool _preferHevc = false;
  bool _hostSupportsHevc = false;
  bool _hostSupportsAudio = false;
  bool _privilegedServiceActive = false;
  bool _clientSupportsHevc = true;
  final ValueNotifier<String?> uipiWarning = ValueNotifier<String?>(null);
  Timer? _uipiWarnTimer;
  bool _audioEnabled = true;
  DesktopTouchMode _touchMode = DesktopTouchMode.virtualMouse;
  bool _showCursor = true;
  bool _cursorSeeded = false;
  bool _showStatusHud = true;
  bool _imeLiveMode = true;
  bool _pauseOnBackground = true;
  bool _showLandscapeQuickFabs = true;
  bool _keyboardGlass = true;
  bool _paused = false;

  // Virtual Mouse normalized cursor state (0..1 on active monitor) stored in a dedicated
  // ValueNotifier so 120Hz aiming & edge-push transforms NEVER rebuild the outer page tree!
  final ValueNotifier<Offset> virtualCursor = ValueNotifier<Offset>(const Offset(0.5, 0.5));
  double? _pendingAbsNx;
  double? _pendingAbsNy;
  Timer? _absMoveFlushTimer;

  // Stats accumulators (isolated in ValueNotifier so 1Hz FPS/kbps & 2Hz RTT updates
  // never trigger full RemoteDesktopPage tree rebuilds)
  DesktopStreamStats _stats = const DesktopStreamStats();
  final ValueNotifier<DesktopStreamStats> statsListenable =
      ValueNotifier<DesktopStreamStats>(const DesktopStreamStats());
  int _framesInWindow = 0;
  int _bytesInWindow = 0;

  // Coalesced relative mouse delta
  double _pendingDx = 0;
  double _pendingDy = 0;

  // Sticky modifiers + custom macros
  final Map<String, StickyModState> _stickyMods = {
    'Ctrl': StickyModState.off,
    'Shift': StickyModState.off,
    'Alt': StickyModState.off,
    'Win': StickyModState.off,
  };
  List<DesktopMacroEntry> _customMacros = [];
  SharedPreferences? _prefs;

  // Getters
  RemoteDesktopState get state => _state;
  String? get errorMessage => _errorMessage;
  String get connectionStage => _connectionStage;
  String get activeTransportKind => _activeTransportKind;
  String get transportBadgeLabel => switch (_activeTransportKind) {
        'wan_direct' => 'P2P',
        'wan_relay' => '中继',
        _ => 'LAN',
      };
  int? get textureId => _textureId;
  bool get hasVideoFrame => _hasVideoFrame;
  Uint8List? get jpegFrame => _jpegFrame;
  bool get usingJpeg => _usingJpeg;
  @visibleForTesting
  int get droppedCorruptFrames => _droppedCorruptFrames;
  @visibleForTesting
  bool get awaitingKeyFrame => _awaitingKeyFrame;
  List<RemoteMonitorInfo> get monitors => List.unmodifiable(_monitors);
  int get activeMonitorIndex => _activeMonitorIndex;
  RemoteMonitorInfo? get activeMonitor {
    for (final m in _monitors) {
      if (m.index == _activeMonitorIndex) return m;
    }
    return _monitors.isNotEmpty ? _monitors.first : null;
  }

  DesktopQualityPreset get quality => _quality;
  int get targetFps => _targetFps;
  bool get preferHevc => _preferHevc;
  bool get hostSupportsHevc => _hostSupportsHevc;
  bool get hostSupportsAudio => _hostSupportsAudio;
  bool get privilegedServiceActive => _privilegedServiceActive;
  bool get clientSupportsHevc => _clientSupportsHevc;
  bool get audioEnabled => _audioEnabled;
  DesktopTouchMode get touchMode => _touchMode;
  bool get showCursor => _showCursor;
  bool get effectiveShowCursor => virtualMouseActive ? false : _showCursor;
  bool get showStatusHud => _showStatusHud;
  bool get imeLiveMode => _imeLiveMode;
  bool get pauseOnBackground => _pauseOnBackground;
  bool get showLandscapeQuickFabs => _showLandscapeQuickFabs;
  bool get keyboardGlass => _keyboardGlass;
  bool get paused => _paused;
  double get cursorNx => virtualCursor.value.dx;
  double get cursorNy => virtualCursor.value.dy;
  bool get virtualMouseActive => _touchMode == DesktopTouchMode.virtualMouse;
  DesktopStreamStats get stats => _stats;
  Map<String, StickyModState> get stickyMods => Map.unmodifiable(_stickyMods);
  List<DesktopMacroEntry> get allMacros => [...defaultMacros, ..._customMacros];

  double get aspectRatio {
    if (_stats.width > 0 && _stats.height > 0) {
      return _stats.width / _stats.height;
    }
    final m = activeMonitor;
    if (m != null && m.width > 0 && m.height > 0) {
      return m.width / m.height;
    }
    return 16 / 9;
  }

  List<String> get activeModLabels => [
        for (final m in modOrder)
          if (_stickyMods[m] != StickyModState.off)
            _stickyMods[m] == StickyModState.locked ? '$m(锁)' : m,
      ];

  void _updateStats(DesktopStreamStats next, {bool notifyPage = false}) {
    _stats = next;
    statsListenable.value = next;
    if (notifyPage) {
      notifyListeners();
    }
  }

  Duration get _mouseMoveInterval =>
      _activeTransportKind == 'lan_ws'
          ? const Duration(milliseconds: 8)
          : const Duration(milliseconds: 16);

  void _sendBinaryVideo(DesktopFramePacket pkt) {
    final payload = pkt.payload;
    final buf = Uint8List(14 + payload.length);
    final bd = ByteData.sublistView(buf);
    buf[0] = 1; // video
    buf[1] = (pkt.isHevc ? 1 : 0) | (pkt.isKeyFrame ? 2 : 0);
    bd.setUint16(2, pkt.width & 0xFFFF, Endian.big);
    bd.setUint16(4, pkt.height & 0xFFFF, Endian.big);
    bd.setInt64(6, pkt.timestampMs * 1000, Endian.big);
    buf.setRange(14, buf.length, payload);
    unawaited(_mediaBinChannel.send(bd).catchError((_) => null));
  }

  void _sendBinaryAudio(DesktopFramePacket pkt) {
    final payload = pkt.payload;
    final buf = Uint8List(14 + payload.length);
    final bd = ByteData.sublistView(buf);
    buf[0] = 2; // audio
    buf[1] = 0;
    bd.setUint32(2, pkt.width > 0 ? pkt.width : 48000, Endian.big);
    bd.setUint16(6, pkt.height > 0 ? pkt.height : 2, Endian.big);
    buf.setRange(14, buf.length, payload);
    unawaited(_mediaBinChannel.send(bd).catchError((_) => null));
  }

  Future<void> start() async {
    await _loadPrefs();
    if (_enableNativeDecoder && !kIsWeb && Platform.isAndroid) {
      unawaited(NativeBridge.setRemoteDesktopLocks(true));
      _decoderChannel.setMethodCallHandler(_handleDecoderCallback);
      try {
        _clientSupportsHevc =
            await _decoderChannel.invokeMethod<bool>('supportsHevc') ?? true;
      } catch (_) {
        _clientSupportsHevc = true;
      }
      try {
        final id = await _decoderChannel.invokeMethod<int>('create', {
          'width': _quality.maxWidth,
          'height': _quality.maxHeight,
        });
        _textureId = id;
      } catch (_) {
        _textureId = null;
      }
    }
    await _openTransport();
    if (_disposed) return;
    _statsTimer?.cancel();
    _statsTimer = Timer.periodic(const Duration(seconds: 1), (_) {
      if (_disposed) return;
      final measuredFps = _framesInWindow;
      final measuredKbps = (_bytesInWindow * 8) ~/ 1000;
      _framesInWindow = 0;
      _bytesInWindow = 0;
      _updateStats(
        _stats.copyWith(
          measuredFps: measuredFps,
          measuredKbps: measuredKbps,
        ),
        notifyPage: false,
      );
    });
  }

  Future<void> _loadPrefs() async {
    try {
      _prefs = await SharedPreferences.getInstance();
      _quality = DesktopQualityPreset.fromId(_prefs?.getString('rd_quality_v2'));
      _targetFps = _prefs?.getInt('rd_fps') ?? 60;
      _preferHevc = _prefs?.getBool('rd_prefer_hevc') ?? false;
      _audioEnabled = _prefs?.getBool('rd_audio_enabled') ?? true;
      final savedMode = _prefs?.getString('rd_touch_mode_v2');
      _touchMode = switch (savedMode) {
        'direct' => DesktopTouchMode.direct,
        'trackpad' => DesktopTouchMode.trackpad,
        _ => DesktopTouchMode.virtualMouse,
      };
      _showCursor = _prefs?.getBool('rd_show_cursor') ?? true;
      _imeLiveMode = _prefs?.getBool('rd_ime_live') ?? true;
      _pauseOnBackground = _prefs?.getBool('rd_pause_bg') ?? true;
      _showLandscapeQuickFabs = _prefs?.getBool('rd_land_fabs') ?? true;
      _showStatusHud = _prefs?.getBool('rd_show_status_hud') ?? true;
      _keyboardGlass = _prefs?.getBool('rd_kb_glass') ?? true;

      final rawMacros = _prefs?.getString('rd_custom_macros');
      if (rawMacros != null && rawMacros.isNotEmpty) {
        final decoded = jsonDecode(rawMacros);
        if (decoded is List) {
          _customMacros = decoded
              .whereType<Map<String, dynamic>>()
              .map(DesktopMacroEntry.fromJson)
              .where((m) => m.combo.isNotEmpty)
              .toList();
        }
      }
    } catch (_) {}
  }

  Future<void> _openTransport() async {
    if (_disposed || _manualClose) return;
    _state = _reconnectAttempts == 0
        ? RemoteDesktopState.connecting
        : RemoteDesktopState.reconnecting;
    _errorMessage = null;
    notifyListeners();

    await _closeTransportOnly();
    _resetVideoSync();

    final transport = _transportFactory(endpoint);
    _transport = transport;
    _videoSub = transport.videoFrames.listen(_onVideoFrame);
    _ctrlSub = transport.controlMessages.listen(_onControlMessage);
    _closeSub = transport.closed.listen(_onTransportClosed);
    _stageSub = transport.stageChanges.listen((stage) {
      if (_disposed) return;
      _connectionStage = stage;
      notifyListeners();
    });

    try {
      await transport.connect();
      if (_disposed) {
        await transport.disconnect();
        return;
      }
      _activeTransportKind = transport.activeTransportKind;
      _reconnectAttempts = 0;
      _state = RemoteDesktopState.connected;
      _sendConfigure();
      _startPingTimer();
      notifyListeners();
    } catch (e) {
      _errorMessage = '连接远程桌面失败：$e';
      _scheduleReconnect();
    }
  }

  Future<void> _closeTransportOnly() async {
    _pingTimer?.cancel();
    _pingTimer = null;
    await _videoSub?.cancel();
    await _ctrlSub?.cancel();
    await _closeSub?.cancel();
    await _stageSub?.cancel();
    _videoSub = null;
    _ctrlSub = null;
    _closeSub = null;
    _stageSub = null;
    final t = _transport;
    _transport = null;
    if (t != null) {
      await t.disconnect();
    }
    _resetNativeAudio();
  }

  void _resetNativeAudio() {
    if (_enableNativeDecoder && !kIsWeb && Platform.isAndroid) {
      unawaited(_decoderChannel.invokeMethod('resetAudio').catchError((_) {}));
    }
  }

  void _startPingTimer() {
    _pingTimer?.cancel();
    _pingTimer = Timer.periodic(const Duration(seconds: 2), (_) {
      _transport?.sendControl({
        'type': 'ping',
        'ts': DateTime.now().millisecondsSinceEpoch,
      });
    });
  }

  void _onTransportClosed(String? reason) {
    if (_disposed || _manualClose) return;
    _errorMessage = reason ?? '远程桌面连接已断开';
    _scheduleReconnect();
  }

  void _scheduleReconnect() {
    if (_disposed || _manualClose) return;
    _reconnectTimer?.cancel();
    _reconnectAttempts++;
    if (_reconnectAttempts > 8) {
      _state = RemoteDesktopState.error;
      notifyListeners();
      return;
    }
    _state = RemoteDesktopState.reconnecting;
    notifyListeners();
    final delayMs = (_reconnectAttempts <= 2 ? 900 : 2000);
    _reconnectTimer = Timer(Duration(milliseconds: delayMs), () {
      if (!_disposed && !_manualClose) {
        unawaited(_openTransport());
      }
    });
  }

  Future<void> reconnectNow() async {
    _reconnectAttempts = 0;
    _manualClose = false;
    await _openTransport();
  }

  void _onControlMessage(Map<String, dynamic> msg) {
    if (_disposed) return;
    final type = msg['type']?.toString() ?? '';
    switch (type) {
      case 'hello':
        _parseMonitors(msg['monitors']);
        final hostTransport = msg['transport']?.toString();
        if (hostTransport != null && hostTransport.isNotEmpty) {
          _activeTransportKind = hostTransport;
        }
        if (msg['privilegedServiceActive'] is bool) {
          _privilegedServiceActive = msg['privilegedServiceActive'] == true;
          if (_privilegedServiceActive) dismissUipiWarning();
        }
        final caps = msg['capabilities'];
        if (caps is Map) {
          if (caps['codecs'] is List) {
            final codecs = (caps['codecs'] as List).map((e) => e.toString().toLowerCase()).toList();
            _hostSupportsHevc = codecs.contains('hevc');
          }
          if (caps['supportsAudio'] == true) {
            _hostSupportsAudio = true;
          }
        }
        if (_activeTransportKind != 'lan_ws' && _hostSupportsHevc && _clientSupportsHevc && !_preferHevc) {
          _preferHevc = true;
          _sendConfigure();
        }
        _updateStats(_stats.copyWith(targetFps: _targetFps), notifyPage: true);
        break;
      case 'stream_state':
        _parseMonitors(msg['monitors']);
        final monIdx = (msg['monitorIndex'] as num?)?.toInt();
        if (monIdx != null) _activeMonitorIndex = monIdx;
        final codec = msg['codec']?.toString() ?? _stats.codec;
        final w = (msg['width'] as num?)?.toInt() ?? _stats.width;
        final h = (msg['height'] as num?)?.toInt() ?? _stats.height;
        final fps = (msg['fps'] as num?)?.toInt() ?? _targetFps;
        final kbps = (msg['bitrateKbps'] as num?)?.toInt() ?? _quality.bitrateKbps;
        final enc = msg['encoderName']?.toString() ?? _stats.encoderName;
        final cx = (msg['cursorX'] as num?)?.toDouble();
        final cy = (msg['cursorY'] as num?)?.toDouble();
        if (!_cursorSeeded && cx != null && cy != null) {
          _cursorSeeded = true;
          virtualCursor.value = Offset(cx.clamp(0.0, 1.0), cy.clamp(0.0, 1.0));
        }
        _paused = msg['paused'] == true;
        if (msg['privilegedServiceActive'] is bool) {
          _privilegedServiceActive = msg['privilegedServiceActive'] == true;
          if (_privilegedServiceActive) dismissUipiWarning();
        }
        _usingJpeg = codec == 'jpeg' || _textureId == null;
        _updateStats(
          _stats.copyWith(
            codec: codec,
            encoderName: enc,
            width: w,
            height: h,
            targetFps: fps,
            bitrateKbps: kbps,
            paused: _paused,
          ),
          notifyPage: true,
        );
        break;
      case 'pong':
        final ts = (msg['ts'] as num?)?.toInt() ?? 0;
        if (ts > 0) {
          final rtt = (DateTime.now().millisecondsSinceEpoch - ts).clamp(1, 9999);
          _updateStats(_stats.copyWith(rttMs: rtt), notifyPage: false);
        }
        break;
      case 'uipi_blocked':
        final reason = msg['reason']?.toString() ?? '';
        final proc = msg['processName']?.toString() ?? '';
        final warning = switch (reason) {
          'secure_desktop' => '当前为 Windows 安全桌面 / 锁屏，请在电脑端 DeskHub 开启「系统级远程操控服务」',
          'service_required' => '发送 Ctrl+Alt+Del 需在电脑端 DeskHub 开启「系统级远程操控服务」',
          _ => proc.isNotEmpty
              ? '前台「$proc」以管理员运行，输入已被系统拦截；请在 DeskHub 开启「系统级远程操控服务」'
              : '当前窗口以管理员权限运行，输入已被系统拦截；请在 DeskHub 开启「系统级远程操控服务」',
        };
        uipiWarning.value = warning;
        _uipiWarnTimer?.cancel();
        _uipiWarnTimer = Timer(const Duration(seconds: 6), () {
          if (!_disposed) uipiWarning.value = null;
        });
        break;
      case 'error':
        _errorMessage = msg['message']?.toString() ?? '远端采集发生错误';
        notifyListeners();
        break;
    }
  }

  void _parseMonitors(dynamic raw) {
    if (raw is! List) return;
    final parsed = raw
        .whereType<Map<String, dynamic>>()
        .map(RemoteMonitorInfo.fromJson)
        .toList();
    if (parsed.isNotEmpty) {
      _monitors = parsed;
    }
  }

  void _resetVideoSync({bool awaitingKey = true}) {
    _lastVideoSeq = null;
    _lastVideoCodec = null;
    _lastVideoWidth = 0;
    _lastVideoHeight = 0;
    _awaitingKeyFrame = awaitingKey;
  }

  void _requestKeyFrameThrottled({int minIntervalMs = 250}) {
    final now = DateTime.now().millisecondsSinceEpoch;
    if (now - _lastKeyReqMs < minIntervalMs) return;
    _lastKeyReqMs = now;
    _transport?.sendControl({'type': 'request_keyframe'});
  }

  void _onVideoFrame(DesktopFramePacket pkt) {
    if (_disposed) return;
    _bytesInWindow += pkt.payload.length + DesktopFramePacket.headerSize;

    if (pkt.isAudio) {
      if (_audioEnabled && !_paused && _enableNativeDecoder && !kIsWeb && Platform.isAndroid) {
        _sendBinaryAudio(pkt);
      }
      return;
    }

    final hasHardwareOutput = _textureId != null || _hardwareVideoSink != null;
    if (pkt.isHardwareVideo && hasHardwareOutput) {
      // Strictly gate inter-frame H.264/HEVC packets on contiguous sequence numbers so a dropped
      // P-frame never poisons MediaCodec's DPB reference buffer (causes green/grey scrolling smear).
      final streamChanged = _lastVideoCodec != null &&
          (_lastVideoCodec != pkt.codec ||
              _lastVideoWidth != pkt.width ||
              _lastVideoHeight != pkt.height);
      if (streamChanged) {
        _awaitingKeyFrame = true;
        _lastVideoSeq = null;
      }

      if (pkt.isKeyFrame) {
        _awaitingKeyFrame = false;
        _lastVideoSeq = pkt.sequence;
        _lastVideoCodec = pkt.codec;
        _lastVideoWidth = pkt.width;
        _lastVideoHeight = pkt.height;
      } else {
        final expectedSeq = _lastVideoSeq != null ? ((_lastVideoSeq! + 1) & 0xFFFFFFFF) : null;
        if (_awaitingKeyFrame || expectedSeq == null || pkt.sequence != expectedSeq) {
          _awaitingKeyFrame = true;
          _droppedCorruptFrames++;
          _requestKeyFrameThrottled();
          return;
        }
        _lastVideoSeq = pkt.sequence;
      }

      _framesInWindow++;
      final sizeChanged = pkt.width != _stats.width || pkt.height != _stats.height;
      if (sizeChanged && pkt.width > 0 && pkt.height > 0) {
        _updateStats(_stats.copyWith(width: pkt.width, height: pkt.height), notifyPage: false);
      }

      _usingJpeg = false;
      final firstFrame = !_hasVideoFrame;
      _hasVideoFrame = true;
      if (_hardwareVideoSink != null) {
        _hardwareVideoSink!(pkt);
      } else {
        _sendBinaryVideo(pkt);
      }
      if (firstFrame || sizeChanged) notifyListeners();
    } else if (pkt.isJpeg) {
      _framesInWindow++;
      final sizeChanged = pkt.width != _stats.width || pkt.height != _stats.height;
      if (sizeChanged && pkt.width > 0 && pkt.height > 0) {
        _updateStats(_stats.copyWith(width: pkt.width, height: pkt.height), notifyPage: false);
      }
      _usingJpeg = true;
      _hasVideoFrame = true;
      _jpegFrame = Uint8List.fromList(pkt.payload);
      notifyListeners();
    } else if (pkt.isHardwareVideo && !hasHardwareOutput) {
      // No hardware decoder (non-Android test host): request JPEG stream automatically.
      _transport?.sendControl({
        'type': 'configure',
        'monitorIndex': _activeMonitorIndex,
        'quality': _quality.id,
        'fps': _targetFps,
        'maxWidth': _quality.maxWidth,
        'maxHeight': _quality.maxHeight,
        'bitrateKbps': _quality.bitrateKbps,
        'codec': 'jpeg',
        'showCursor': effectiveShowCursor,
        'audio': _audioEnabled && !_paused,
      });
    }
  }

  Future<dynamic> _handleDecoderCallback(MethodCall call) async {
    if (_disposed) return null;
    switch (call.method) {
      case 'onSurfaceAvailable':
        _renderedInEpoch = false;
        _resetVideoSync();
        _armRenderWatchdog();
        requestKeyFrame();
        break;
      case 'onFrameRendered':
        _renderedInEpoch = true;
        _watchdogAttempts = 0;
        _renderWatchdogTimer?.cancel();
        _renderWatchdogTimer = null;
        break;
      case 'onKeyFrameNeeded':
        _awaitingKeyFrame = true;
        _lastVideoSeq = null;
        _requestKeyFrameThrottled();
        break;
      case 'onDecoderError':
        final args = call.arguments is Map ? Map<String, dynamic>.from(call.arguments as Map) : const <String, dynamic>{};
        handleDecoderError(args['codec']?.toString() ?? 'h264', args['reason']?.toString());
        break;
    }
    return null;
  }

  /// Handles hardware decoder errors reported by Android MediaCodec.
  /// If HEVC fails to initialize or render, automatically falls back to H.264 so the screen never stays black.
  void handleDecoderError(String failingCodec, [String? reason]) {
    if (_disposed) return;
    _renderedInEpoch = false;
    _resetVideoSync();
    if (failingCodec.toLowerCase() == 'hevc' && _preferHevc) {
      _preferHevc = false;
      unawaited(_prefs?.setBool('rd_prefer_hevc', false));
      _sendConfigure();
      notifyListeners();
      return;
    }
    requestKeyFrame();
    _armRenderWatchdog();
  }

  void _armRenderWatchdog() {
    _renderWatchdogTimer?.cancel();
    if (_disposed || _textureId == null || _usingJpeg || _paused) return;
    _watchdogAttempts = 0;
    _renderWatchdogTimer = Timer.periodic(const Duration(milliseconds: 1400), (t) {
      if (_disposed || _renderedInEpoch || _paused || _usingJpeg || _state != RemoteDesktopState.connected) {
        t.cancel();
        _renderWatchdogTimer = null;
        return;
      }
      _watchdogAttempts++;
      if (_watchdogAttempts == 1) {
        requestKeyFrame();
      } else if (_watchdogAttempts == 2 && _preferHevc) {
        handleDecoderError('hevc', 'render_timeout');
      } else if (_watchdogAttempts <= 4) {
        _sendConfigure();
      } else {
        t.cancel();
        _renderWatchdogTimer = null;
      }
    });
  }

  void _sendConfigure({bool cursorOnly = false, bool audioOnly = false}) {
    final skipVideoWatchdog = cursorOnly || audioOnly;
    if (!skipVideoWatchdog) {
      _renderedInEpoch = false;
      _resetVideoSync();
    }
    final codecPref = _textureId != null
        ? (_preferHevc && _clientSupportsHevc ? 'hevc' : 'auto')
        : 'jpeg';
    _transport?.sendControl({
      'type': 'configure',
      'monitorIndex': _activeMonitorIndex,
      'quality': _quality.id,
      'fps': _targetFps,
      'maxWidth': _quality.maxWidth,
      'maxHeight': _quality.maxHeight,
      'bitrateKbps': _quality.bitrateKbps,
      'codec': codecPref,
      'showCursor': effectiveShowCursor,
      'audio': _audioEnabled && !_paused,
    });
    if (!skipVideoWatchdog) {
      _armRenderWatchdog();
    }
  }

  void setAudioEnabled(bool v) {
    if (_audioEnabled == v) return;
    _audioEnabled = v;
    unawaited(_prefs?.setBool('rd_audio_enabled', v));
    if (!v) {
      _resetNativeAudio();
    }
    _sendConfigure(audioOnly: true);
    notifyListeners();
  }

  void toggleAudio() => setAudioEnabled(!_audioEnabled);

  void setPreferHevc(bool v) {
    if (_preferHevc == v) return;
    _preferHevc = v;
    unawaited(_prefs?.setBool('rd_prefer_hevc', v));
    _sendConfigure();
    notifyListeners();
  }

  void selectMonitor(int index) {
    if (index == _activeMonitorIndex) return;
    _activeMonitorIndex = index;
    _sendConfigure();
    notifyListeners();
  }

  void cycleMonitor() {
    if (_monitors.length <= 1) return;
    final pos = _monitors.indexWhere((m) => m.index == _activeMonitorIndex);
    final next = _monitors[(pos + 1) % _monitors.length];
    selectMonitor(next.index);
  }

  void setQuality(DesktopQualityPreset preset) {
    if (_quality == preset) return;
    _quality = preset;
    unawaited(_prefs?.setString('rd_quality_v2', preset.id));
    _sendConfigure();
    notifyListeners();
  }

  void setTargetFps(int fps) {
    final clamped = fps.clamp(15, 60);
    if (_targetFps == clamped) return;
    _targetFps = clamped;
    unawaited(_prefs?.setInt('rd_fps', clamped));
    _sendConfigure();
    notifyListeners();
  }

  void setTouchMode(DesktopTouchMode mode) {
    if (_touchMode == mode) return;
    final prevShowCursor = effectiveShowCursor;
    _touchMode = mode;
    final tag = switch (mode) {
      DesktopTouchMode.virtualMouse => 'virtual_mouse',
      DesktopTouchMode.direct => 'direct',
      DesktopTouchMode.trackpad => 'trackpad',
    };
    unawaited(_prefs?.setString('rd_touch_mode_v2', tag));
    if (effectiveShowCursor != prevShowCursor) {
      _sendConfigure(cursorOnly: true);
    }
    notifyListeners();
  }

  void toggleVirtualMouse() {
    setTouchMode(_touchMode == DesktopTouchMode.virtualMouse
        ? DesktopTouchMode.direct
        : DesktopTouchMode.virtualMouse);
  }

  void toggleTouchMode() {
    final next = switch (_touchMode) {
      DesktopTouchMode.virtualMouse => DesktopTouchMode.direct,
      DesktopTouchMode.direct => DesktopTouchMode.trackpad,
      DesktopTouchMode.trackpad => DesktopTouchMode.virtualMouse,
    };
    setTouchMode(next);
  }

  /// Moves the virtual mouse arrow purely locally on the phone (120Hz, zero network traffic,
  /// zero outer-page rebuilds via [virtualCursor]).
  /// PC cursor stays untouched until the user clicks, scrolls, or holds left-button drag.
  void setLocalVirtualCursor(double nx, double ny) {
    final cx = nx.clamp(0.0, 1.0);
    final cy = ny.clamp(0.0, 1.0);
    final cur = virtualCursor.value;
    if (cx == cur.dx && cy == cur.dy) return;
    virtualCursor.value = Offset(cx, cy);
  }

  void nudgeLocalVirtualCursor(double dNx, double dNy) {
    final cur = virtualCursor.value;
    setLocalVirtualCursor(cur.dx + dNx, cur.dy + dNy);
  }

  void moveVirtualCursor(double nx, double ny, {bool immediate = false}) {
    final cx = nx.clamp(0.0, 1.0);
    final cy = ny.clamp(0.0, 1.0);
    virtualCursor.value = Offset(cx, cy);
    sendTouchMoveNormalized(cx, cy, immediate: immediate);
  }

  /// Sends coalesced absolute cursor motion directly to the PC WITHOUT relocating
  /// the floating virtual mouse body, so direct touch dragging and virtual mouse
  /// aiming can coexist cleanly on the same screen.
  void sendTouchMoveNormalized(double nx, double ny, {bool immediate = false}) {
    final cx = nx.clamp(0.0, 1.0);
    final cy = ny.clamp(0.0, 1.0);
    if (immediate) {
      _absMoveFlushTimer?.cancel();
      _absMoveFlushTimer = null;
      _pendingAbsNx = null;
      _pendingAbsNy = null;
      sendMouseMoveNormalized(cx, cy);
      return;
    }
    _pendingAbsNx = cx;
    _pendingAbsNy = cy;
    _absMoveFlushTimer ??= Timer(_mouseMoveInterval, () {
      _absMoveFlushTimer = null;
      final x = _pendingAbsNx;
      final y = _pendingAbsNy;
      _pendingAbsNx = null;
      _pendingAbsNy = null;
      if (x != null && y != null) {
        sendMouseMoveNormalized(x, y);
      }
    });
  }

  void nudgeVirtualCursor(double dNx, double dNy) {
    final cur = virtualCursor.value;
    moveVirtualCursor(cur.dx + dNx, cur.dy + dNy);
  }

  void flushPendingCursorMove() {
    if (_absMoveFlushTimer == null && _pendingAbsNx == null) return;
    _absMoveFlushTimer?.cancel();
    _absMoveFlushTimer = null;
    final x = _pendingAbsNx;
    final y = _pendingAbsNy;
    _pendingAbsNx = null;
    _pendingAbsNy = null;
    if (x != null && y != null) {
      sendMouseMoveNormalized(x, y);
    }
  }

  void _clearPendingCursorMove() {
    _absMoveFlushTimer?.cancel();
    _absMoveFlushTimer = null;
    _pendingAbsNx = null;
    _pendingAbsNy = null;
  }

  void setShowCursor(bool v) {
    if (_showCursor == v) return;
    final prevEffective = effectiveShowCursor;
    _showCursor = v;
    unawaited(_prefs?.setBool('rd_show_cursor', v));
    if (effectiveShowCursor != prevEffective) {
      _sendConfigure(cursorOnly: true);
    }
    notifyListeners();
  }

  void setShowStatusHud(bool v) {
    if (_showStatusHud == v) return;
    _showStatusHud = v;
    unawaited(_prefs?.setBool('rd_show_status_hud', v));
    notifyListeners();
  }

  void toggleStatusHud() => setShowStatusHud(!_showStatusHud);

  void setImeLiveMode(bool v) {
    if (_imeLiveMode == v) return;
    _imeLiveMode = v;
    unawaited(_prefs?.setBool('rd_ime_live', v));
    notifyListeners();
  }

  void setPauseOnBackground(bool v) {
    if (_pauseOnBackground == v) return;
    _pauseOnBackground = v;
    unawaited(_prefs?.setBool('rd_pause_bg', v));
    notifyListeners();
  }

  void setShowLandscapeQuickFabs(bool v) {
    if (_showLandscapeQuickFabs == v) return;
    _showLandscapeQuickFabs = v;
    unawaited(_prefs?.setBool('rd_land_fabs', v));
    notifyListeners();
  }

  void setKeyboardGlass(bool v) {
    if (_keyboardGlass == v) return;
    _keyboardGlass = v;
    unawaited(_prefs?.setBool('rd_kb_glass', v));
    notifyListeners();
  }

  void setPaused(bool paused) {
    if (_paused == paused) return;
    _paused = paused;
    if (_enableNativeDecoder && !kIsWeb && Platform.isAndroid) {
      unawaited(NativeBridge.setRemoteDesktopLocks(!paused));
    }
    _transport?.sendControl({'type': 'pause', 'paused': paused});
    if (!paused) {
      _renderedInEpoch = false;
      _resetVideoSync();
      requestKeyFrame();
      _armRenderWatchdog();
    } else {
      _renderWatchdogTimer?.cancel();
      _renderWatchdogTimer = null;
      _resetNativeAudio();
    }
    notifyListeners();
  }

  void requestKeyFrame() {
    _lastKeyReqMs = DateTime.now().millisecondsSinceEpoch;
    _transport?.sendControl({'type': 'request_keyframe'});
  }

  // ===== Mouse & Keyboard Input Dispatch =====

  void sendMouseMoveRelative(double dx, double dy) {
    _pendingDx += dx;
    _pendingDy += dy;
    _moveFlushTimer ??= Timer(_mouseMoveInterval, () {
      _moveFlushTimer = null;
      final ix = _pendingDx.round();
      final iy = _pendingDy.round();
      _pendingDx -= ix;
      _pendingDy -= iy;
      if (ix != 0 || iy != 0) {
        _transport?.sendControl({
          'type': 'mouse_move',
          'relative': true,
          'dx': ix,
          'dy': iy,
        });
      }
    });
  }

  void sendMouseMoveNormalized(double nx, double ny) {
    _transport?.sendControl({
      'type': 'mouse_move',
      'relative': false,
      'nx': nx.clamp(0.0, 1.0),
      'ny': ny.clamp(0.0, 1.0),
    });
  }

  void sendMouseButton(
    String button,
    String action, {
    double? nx,
    double? ny,
  }) {
    if (nx != null && ny != null) {
      _clearPendingCursorMove();
    } else {
      flushPendingCursorMove();
    }
    final msg = <String, dynamic>{
      'type': 'mouse_button',
      'button': button,
      'action': action,
    };
    if (nx != null && ny != null) {
      msg['nx'] = nx.clamp(0.0, 1.0);
      msg['ny'] = ny.clamp(0.0, 1.0);
    }
    _transport?.sendControl(msg);
  }

  void sendMouseWheel({int dx = 0, int dy = 0, double? nx, double? ny}) {
    if (dx == 0 && dy == 0) return;
    if (nx != null && ny != null) {
      _clearPendingCursorMove();
    }
    final msg = <String, dynamic>{
      'type': 'mouse_wheel',
      'dx': dx,
      'dy': dy,
    };
    if (nx != null && ny != null) {
      msg['nx'] = nx.clamp(0.0, 1.0);
      msg['ny'] = ny.clamp(0.0, 1.0);
    }
    _transport?.sendControl(msg);
  }

  void sendUnicodeText(String text, {bool enter = false}) {
    if (text.isEmpty && !enter) return;
    _transport?.sendControl({
      'type': 'text_input',
      'text': text,
      'enter': enter,
    });
  }

  void sendHotkey(String combo) {
    if (combo.trim().isEmpty) return;
    _transport?.sendControl({
      'type': 'hotkey',
      'combo': combo.trim(),
    });
  }

  void sendCtrlAltDel() {
    _transport?.sendControl({'type': 'send_sas'});
  }

  void dismissUipiWarning() {
    _uipiWarnTimer?.cancel();
    _uipiWarnTimer = null;
    if (uipiWarning.value != null) {
      uipiWarning.value = null;
    }
  }

  void sendKeyEvent(String key, {String action = 'tap', List<String>? mods}) {
    _transport?.sendControl({
      'type': 'key_event',
      'key': key,
      'action': action,
      if (mods != null && mods.isNotEmpty) 'mods': mods,
    });
  }

  // ===== Sticky Modifiers & Virtual PC Keyboard =====

  void toggleStickyMod(String mod) {
    if (!_stickyMods.containsKey(mod)) return;
    _stickyMods[mod] = _stickyMods[mod] == StickyModState.off
        ? StickyModState.once
        : StickyModState.off;
    notifyListeners();
  }

  void lockStickyMod(String mod) {
    if (!_stickyMods.containsKey(mod)) return;
    _stickyMods[mod] = _stickyMods[mod] == StickyModState.locked
        ? StickyModState.off
        : StickyModState.locked;
    notifyListeners();
  }

  void clearStickyMods() {
    for (final k in modOrder) {
      _stickyMods[k] = StickyModState.off;
    }
    notifyListeners();
  }

  /// Sends [key] combined with all currently armed sticky modifiers.
  /// Automatically releases single-shot sticky modifiers while keeping double-tap locked ones.
  /// Returns a human-readable summary of what was sent.
  String pressVirtualKey(String key) {
    final armed = [
      for (final m in modOrder)
        if (_stickyMods[m] != StickyModState.off) m,
    ];
    if (key.contains('+')) {
      sendHotkey(key);
    } else if (armed.isEmpty) {
      sendKeyEvent(key, action: 'tap');
    } else {
      sendKeyEvent(key, action: 'tap', mods: armed);
    }

    bool changed = false;
    for (final m in modOrder) {
      if (_stickyMods[m] == StickyModState.once) {
        _stickyMods[m] = StickyModState.off;
        changed = true;
      }
    }
    if (changed) notifyListeners();
    return armed.isEmpty || key.contains('+') ? key : '${armed.join(' + ')} + $key';
  }

  Future<void> addCustomMacro(String combo, String label) async {
    final cleanCombo = combo.trim();
    if (cleanCombo.isEmpty) return;
    final cleanLabel = label.trim().isEmpty ? cleanCombo : label.trim();
    _customMacros.removeWhere((m) => m.combo.toLowerCase() == cleanCombo.toLowerCase());
    _customMacros.add(DesktopMacroEntry(combo: cleanCombo, label: cleanLabel, custom: true));
    await _prefs?.setString(
      'rd_custom_macros',
      jsonEncode(_customMacros.map((m) => m.toJson()).toList()),
    );
    notifyListeners();
  }

  Future<void> removeCustomMacro(String combo) async {
    _customMacros.removeWhere((m) => m.combo == combo);
    await _prefs?.setString(
      'rd_custom_macros',
      jsonEncode(_customMacros.map((m) => m.toJson()).toList()),
    );
    notifyListeners();
  }

  @override
  void dispose() {
    _disposed = true;
    _manualClose = true;
    _pingTimer?.cancel();
    _statsTimer?.cancel();
    _reconnectTimer?.cancel();
    _moveFlushTimer?.cancel();
    _absMoveFlushTimer?.cancel();
    _renderWatchdogTimer?.cancel();
    _uipiWarnTimer?.cancel();
    virtualCursor.dispose();
    statsListenable.dispose();
    uipiWarning.dispose();
    if (_enableNativeDecoder && !kIsWeb && Platform.isAndroid) {
      unawaited(NativeBridge.setRemoteDesktopLocks(false));
      _decoderChannel.setMethodCallHandler(null);
    }
    unawaited(_closeTransportOnly());
    if (_textureId != null) {
      unawaited(_decoderChannel.invokeMethod('dispose'));
      _textureId = null;
    }
    super.dispose();
  }
}
