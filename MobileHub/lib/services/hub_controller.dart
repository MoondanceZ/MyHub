import 'dart:async';
import 'dart:convert';
import 'dart:io';
import 'dart:math';

import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import 'package:permission_handler/permission_handler.dart';
import 'package:shared_preferences/shared_preferences.dart';

import '../models/hub_models.dart';
import '../models/remote_desktop_models.dart';
import 'discovery_service.dart';
import 'native_bridge.dart';
import 'voice_bridge_client.dart';
import 'wan_control_client.dart';

enum HubConnectionState { disconnected, connecting, connected }

enum HubTransportMode { none, lan, cloud }

class _CloudDownloadTx {
  _CloudDownloadTx(this.txId);
  final String txId;
  final Completer<Map<String, dynamic>> metaCompleter = Completer<Map<String, dynamic>>();
  final Completer<Map<String, dynamic>> endCompleter = Completer<Map<String, dynamic>>();
  void Function(int seq, Uint8List data)? onChunk;
  bool aborted = false;
  bool userCanceled = false;
  String? abortReason;

  void abort(String reason, {bool byUser = false}) {
    aborted = true;
    abortReason = reason;
    if (byUser) userCanceled = true;
    if (!metaCompleter.isCompleted) {
      metaCompleter.complete({'ok': false, 'error': reason});
    }
    if (!endCompleter.isCompleted) {
      endCompleter.complete({'ok': false, 'error': reason});
    }
  }
}

class _CloudUploadTx {
  _CloudUploadTx(this.txId);
  final String txId;
  final Completer<Map<String, dynamic>> readyCompleter = Completer<Map<String, dynamic>>();
  final Completer<Map<String, dynamic>> doneCompleter = Completer<Map<String, dynamic>>();
  int ackedSeq = 0;
  Completer<void>? ackWaiter;
  bool aborted = false;
  bool userCanceled = false;
  String? abortReason;

  void onAck(int seq) {
    if (seq > ackedSeq) ackedSeq = seq;
    final w = ackWaiter;
    ackWaiter = null;
    if (w != null && !w.isCompleted) w.complete();
  }

  void abort(String reason, {bool byUser = false}) {
    aborted = true;
    abortReason = reason;
    if (byUser) userCanceled = true;
    final w = ackWaiter;
    ackWaiter = null;
    if (w != null && !w.isCompleted) w.completeError(HttpException(reason));
    if (!readyCompleter.isCompleted) {
      readyCompleter.complete({'ok': false, 'error': reason});
    }
    if (!doneCompleter.isCompleted) {
      doneCompleter.complete({'ok': false, 'error': reason});
    }
  }
}

class HubController extends ChangeNotifier {
  HubController() {
    voice.addListener(_onVoiceChanged);
  }

  bool _lastVoiceStreaming = false;

  void _onVoiceChanged() {
    if (voice.streaming != _lastVoiceStreaming) {
      _lastVoiceStreaming = voice.streaming;
      if (_lastVoiceStreaming) {
        _acquireTransferWakeLock('实时语音桥接');
      } else {
        _releaseTransferWakeLock();
      }
    }
    notifyListeners();
  }

  final DiscoveryService discovery = DiscoveryService();
  final VoiceBridgeClient voice = VoiceBridgeClient();

  SharedPreferences? _prefs;
  String _deviceId = '';
  String _deviceName = 'MobileHub Android';

  // Persisted settings
  ThemeMode _themeMode = ThemeMode.light; // default Cloud Blue
  final ValueNotifier<ThemeMode> themeModeListenable = ValueNotifier<ThemeMode>(ThemeMode.light);
  final ValueNotifier<int> telemetryTick = ValueNotifier<int>(0);
  final ValueNotifier<int> rttListenable = ValueNotifier<int>(0);
  bool _isInBackground = false;
  int _activeTabIndex = 0;
  int _discoveryBoostCount = 0;
  bool _autoAcceptFiles = true;
  bool _keepAlive = true;
  bool _vibrateOnTalk = true;
  bool _autoPasteClipboard = true;
  bool _aiNotify = true;
  int _aiContextFilter = 0; // 0 = 全部上下文, 1 = 仅对话, 2 = 仅命令/工具
  String _downloadsDir = '';
  List<PairedHost> _pairedHosts = [];

  // Connection state
  HubConnectionState _connState = HubConnectionState.disconnected;
  HubTransportMode _transportMode = HubTransportMode.none;
  PairedHost? _activeHost;
  WebSocket? _ws;
  WanControlClient? _wanControl;
  StreamSubscription<String>? _wanControlMsgSub;
  StreamSubscription<({String txId, int chunkSeq, Uint8List data})>? _wanControlFileSub;
  StreamSubscription<void>? _wanControlDoneSub;
  final Map<String, _CloudDownloadTx> _cloudDownloads = {};
  final Map<String, _CloudUploadTx> _cloudUploads = {};
  final Map<String, String> _activeCloudTxByTaskId = {};
  final Set<String> _activeDownloadTaskIds = {};
  final Map<String, TransferRecord> _interruptedDownloads = {};
  int _cloudTxSeq = 0;
  final Map<String, Uint8List> _cloudThumbCache = {};
  final Set<String> _cloudThumbInFlight = {};
  final Set<String> _cloudThumbFailed = {};
  final List<TransferRecord> _cloudThumbQueue = [];
  int _cloudThumbActive = 0;
  final Map<String, Completer<Map<String, dynamic>>> _pendingRemoteRpc = {};
  int _remoteReqSeq = 0;
  int _lastLanUpgradeAttemptMs = 0;
  Timer? _pingTimer;
  Timer? _reconnectTimer;
  bool _manualDisconnect = false;
  bool _autoReconnecting = false;
  bool _connectInFlight = false;
  bool _disposed = false;
  int _reconnectAttempts = 0;
  int _lastPongMs = 0;
  int _rttMs = 0;
  String? _statusMessage;

  // Live synced DeskHub state
  List<DiscoveredHost> _discovered = [];
  VoiceBridgeState _voiceState = const VoiceBridgeState();
  TelemetrySnapshot _telemetry = const TelemetrySnapshot();
  final List<double> _cpuHistory = [];
  final List<double> _gpuHistory = [];
  int _pcVolume = 50;
  bool _pcMuted = false;
  bool _pcMediaPlaying = false;
  String _pcDisplayMode = '';
  bool _allowRemoteControl = true;
  List<RemoteMonitorInfo> _pcMonitors = [];
  bool _wanHostOnline = false;
  bool _wanChecking = false;
  String _wanHostId = '';
  List<RemoteMonitorInfo> _wanMonitors = [];
  List<Map<String, dynamic>> _cloudOnlineHosts = [];
  bool _cloudHostsLoading = false;
  String _savedCloudUrl = '';
  String _savedCloudToken = '';
  bool _preferCloudTransport = false;
  Timer? _wanProbeTimer;
  String _pcClipboardText = '';
  Uint8List? _pcClipboardImage;
  String _phoneClipboardText = '';
  static const int maxClipboardHistory = 5;
  List<ClipboardEntry> _clipboardHistory = [];
  int _aiUnread = 0;
  AiQuotaModel _aiQuota = const AiQuotaModel();
  List<AiSessionRow> _aiRows = [];
  bool _aiSessionsSynced = false;
  List<MacroItem> _macros = const [
    MacroItem(id: 'lock', label: '锁屏', action: 'lock', payload: ''),
    MacroItem(id: 'screen_off', label: '息屏', action: 'screen_off', payload: ''),
    MacroItem(id: 'mute', label: '一键静音', action: 'mute', payload: ''),
    MacroItem(id: 'display_mode', label: '屏幕复制', action: 'display_mode', payload: ''),
    MacroItem(id: 'desktop', label: '显示桌面', action: 'hotkey', payload: 'Win+D'),
    MacroItem(id: 'sleep', label: '睡眠', action: 'sleep', payload: ''),
    MacroItem(id: 'restart', label: '重启', action: 'restart', payload: ''),
    MacroItem(id: 'shutdown', label: '关机', action: 'shutdown', payload: ''),
  ];
  static const int maxTransferHistory = 100;
  List<TransferRecord> _transfers = [];
  final List<TransferTask> _transferTasks = [];
  final Map<String, HttpClient> _activeHttpClients = {};
  final Set<String> _canceledTaskIds = {};
  final Set<String> _deletedTransferIds = {};
  AssistantInfoModel _assistantInfo = const AssistantInfoModel();
  final List<ChatTurn> _chatHistory = [];
  bool _assistantBusy = false;

  // Callbacks to UI
  void Function(String msg)? onToast;
  void Function(int tabIndex)? onRequestTab;
  SharedPayload? _pendingSharedPayload;

  // Getters
  bool _remoteDesktopActive = false;
  ThemeMode get themeMode => _themeMode;
  bool get isInBackground => _isInBackground;
  int get activeTabIndex => _activeTabIndex;
  bool get wantTelemetry => !_isInBackground && !_remoteDesktopActive && _activeTabIndex == 3;
  String get themeLabel => switch (_themeMode) {
        ThemeMode.system => '跟随系统',
        ThemeMode.light => '云蓝浅色',
        ThemeMode.dark => '夜间深色',
      };
  bool get autoAcceptFiles => _autoAcceptFiles;
  bool get keepAlive => _keepAlive;
  bool get vibrateOnTalk => _vibrateOnTalk;
  bool get autoPasteClipboard => _autoPasteClipboard;
  bool get aiNotify => _aiNotify;
  int get aiContextFilter => _aiContextFilter;
  String get downloadsDir => _downloadsDir;
  List<PairedHost> get pairedHosts => List.unmodifiable(_pairedHosts);
  HubConnectionState get connState => _connState;
  HubTransportMode get transportMode => _transportMode;
  bool get isConnected => _connState == HubConnectionState.connected;
  bool get isLanConnected => isConnected && _transportMode == HubTransportMode.lan;
  bool get isCloudConnected => isConnected && _transportMode == HubTransportMode.cloud;
  bool get isConnecting => _connState == HubConnectionState.connecting;
  bool get isAutoReconnecting => _autoReconnecting;
  PairedHost? get activeHost => _activeHost;
  int get rttMs => _rttMs;
  String? get statusMessage => _statusMessage;
  List<DiscoveredHost> get discovered => List.unmodifiable(_discovered);
  VoiceBridgeState get voiceState => _voiceState;
  TelemetrySnapshot get telemetry => _telemetry;
  List<double> get cpuHistory => List.unmodifiable(_cpuHistory);
  List<double> get gpuHistory => List.unmodifiable(_gpuHistory);
  int get pcVolume => _pcVolume;
  bool get pcMuted => _pcMuted;
  bool get pcMediaPlaying => _pcMediaPlaying;
  String get pcDisplayMode => _pcDisplayMode;
  String get nextDisplayModeTarget => switch (_pcDisplayMode) {
        'clone' || 'internal' || 'external' => 'extend',
        'extend' => 'clone',
        _ => 'toggle',
      };
  String get displayModeActionLabel => switch (_pcDisplayMode) {
        'clone' || 'internal' || 'external' => '屏幕扩展',
        _ => '屏幕复制',
      };
  bool get allowRemoteControl => _allowRemoteControl;

  @visibleForTesting
  void applyDisplayModeForTest(String mode) {
    _pcDisplayMode = mode;
    notifyListeners();
  }

  @visibleForTesting
  void applyAiRowsForTest(List<AiSessionRow> rows) {
    _aiRows = List.of(rows);
    _aiSessionsSynced = true;
    notifyListeners();
  }

  @visibleForTesting
  void setConnStateForTest(HubConnectionState state, {bool autoReconnecting = false}) {
    _connState = state;
    _autoReconnecting = autoReconnecting;
    notifyListeners();
  }
  List<RemoteMonitorInfo> get pcMonitors => List.unmodifiable(_pcMonitors);
  PairedHost? get wanCandidateHost =>
      _activeHost ?? (_pairedHosts.isNotEmpty ? _pairedHosts.first : null);
  bool get hasWanRelayConfigured => wanCandidateHost?.hasWanRelay ?? false;
  bool get wanHostOnline =>
      _wanHostOnline && wanCandidateHost?.hostId == _wanHostId;
  bool get wanChecking => _wanChecking;
  List<Map<String, dynamic>> get cloudOnlineHosts => List.unmodifiable(_cloudOnlineHosts);
  bool get cloudHostsLoading => _cloudHostsLoading;
  String get savedCloudUrl => _savedCloudUrl;
  String get savedCloudToken => _savedCloudToken;
  bool get hasSavedCloudCredentials => _savedCloudUrl.isNotEmpty && _savedCloudToken.isNotEmpty;
  List<RemoteMonitorInfo> get effectiveMonitors =>
      _pcMonitors.isNotEmpty ? List.unmodifiable(_pcMonitors) : List.unmodifiable(_wanMonitors);

  /// Builds a transport-agnostic [DesktopEndpoint] for the active or paired host.
  /// Automatically uses LAN WebSocket when LAN-connected, or CloudHub WAN (UDP P2P -> Relay)
  /// when cloud-connected or outside the LAN.
  DesktopEndpoint? buildDesktopEndpoint({
    DesktopTransportMode preferredMode = DesktopTransportMode.lanWs,
  }) {
    final host = _activeHost ?? (_pairedHosts.isNotEmpty ? _pairedHosts.first : null);
    if (host == null || host.token.isEmpty) return null;
    final hasLanIp = host.ip.isNotEmpty;
    final useWan = !isLanConnected && host.hasWanRelay;
    if (!hasLanIp && !host.hasWanRelay) return null;

    final effectiveMode = useWan
        ? DesktopTransportMode.wanDirect
        : preferredMode;
    final uri = hasLanIp
        ? Uri(
            scheme: 'ws',
            host: host.ip,
            port: host.port,
            path: '/ws/desktop',
            queryParameters: {'token': host.token},
          )
        : Uri();
    return DesktopEndpoint(
      mode: effectiveMode,
      uri: uri,
      token: host.token,
      hostId: host.hostId,
      hostName: host.name,
      deviceId: _deviceId,
      deviceName: _deviceName,
      relayUrl: host.relayEnabled ? host.relayUrl : '',
      relayToken: host.relayEnabled ? host.relayToken : '',
      relayUdpPort: host.relayUdpPort,
      preferWanOnly: useWan,
    );
  }

  Future<bool> checkWanHostOnline({PairedHost? host}) async {
    final target = host ?? wanCandidateHost;
    if (_disposed || target == null || !target.hasWanRelay) {
      _wanHostOnline = false;
      _wanChecking = false;
      notifyListeners();
      return false;
    }
    _wanChecking = true;
    notifyListeners();
    final client = HttpClient()..connectionTimeout = const Duration(seconds: 5);
    try {
      final base = target.relayUrl.trim().replaceAll(RegExp(r'/+$'), '');
      final tok = target.relayToken.trim();
      final uri = Uri.parse(
        '$base/api/remote/hosts/${Uri.encodeComponent(target.hostId)}/status?token=${Uri.encodeQueryComponent(tok)}',
      );
      final req = await client.getUrl(uri);
      req.headers.set(HttpHeaders.authorizationHeader, 'Bearer $tok');
      final resp = await req.close().timeout(const Duration(seconds: 5));
      final body = await resp.transform(utf8.decoder).join();
      if (resp.statusCode == 200) {
        final decoded = jsonDecode(body);
        if (decoded is Map<String, dynamic> && decoded['ok'] == true) {
          _wanHostId = target.hostId;
          _wanHostOnline = decoded['online'] == true;
          if (_wanHostOnline) {
            if (decoded['allowRemoteControl'] is bool) {
              _allowRemoteControl = decoded['allowRemoteControl'] == true;
            }
            if (decoded['monitors'] is List) {
              _wanMonitors = (decoded['monitors'] as List)
                  .whereType<Map<String, dynamic>>()
                  .map(RemoteMonitorInfo.fromJson)
                  .toList();
            }
          }
          return _wanHostOnline;
        }
      }
      _wanHostOnline = false;
      return false;
    } catch (_) {
      _wanHostOnline = false;
      return false;
    } finally {
      client.close(force: true);
      _wanChecking = false;
      if (!_disposed) notifyListeners();
    }
  }

  Future<void> updateHostRelayConfig(
    String hostId, {
    required bool enabled,
    required String url,
    required String token,
    int udpPort = 8096,
  }) async {
    final idx = _pairedHosts.indexWhere((h) => h.hostId == hostId);
    if (idx < 0) return;
    final updated = _pairedHosts[idx].copyWith(
      relayEnabled: enabled,
      relayUrl: url.trim().replaceAll(RegExp(r'/+$'), ''),
      relayToken: token.trim(),
      relayUdpPort: udpPort > 0 ? udpPort : 8096,
    );
    _pairedHosts[idx] = updated;
    if (_activeHost?.hostId == hostId) _activeHost = updated;
    await _savePairedHosts();
    notifyListeners();
    if (updated.hasWanRelay) {
      _rememberCloudCredentials(updated.relayUrl, updated.relayToken);
      unawaited(checkWanHostOnline(host: updated));
      unawaited(refreshCloudOnlineHosts());
      if (!isConnected && !_connectInFlight) {
        unawaited(connectHost(updated, silent: true));
      }
    } else {
      _wanHostOnline = false;
      notifyListeners();
    }
  }

  void _rememberCloudCredentials(String url, String token) {
    final u = url.trim().replaceAll(RegExp(r'/+$'), '');
    final t = token.trim();
    if (u.isEmpty || t.isEmpty) return;
    if (_savedCloudUrl == u && _savedCloudToken == t) return;
    _savedCloudUrl = u;
    _savedCloudToken = t;
    unawaited(_prefs?.setString('cloudhub_url', u));
    unawaited(_prefs?.setString('cloudhub_token', t));
  }

  /// Parses a DeskHub remote match code such as `a3f91c2b8e047d51-839201` into `(hostId, pin)`.
  static (String hostId, String pin)? parseRemoteMatchCode(String raw) {
    var text = raw.trim();
    if (text.isEmpty) return null;
    for (final prefix in const ['myhub://', 'deskhub://', 'myhub:', 'MYHUB:']) {
      if (text.toLowerCase().startsWith(prefix.toLowerCase())) {
        text = text.substring(prefix.length).trim();
        break;
      }
    }
    final parts = text.split(RegExp(r'[-#:/\s]+')).where((s) => s.isNotEmpty).toList();
    if (parts.length == 2 &&
        RegExp(r'^[A-Za-z0-9_]{6,64}$').hasMatch(parts[0]) &&
        RegExp(r'^\d{6}$').hasMatch(parts[1])) {
      return (parts[0], parts[1]);
    }
    return null;
  }

  /// Checks CloudHub online status ONLY for already-paired PCs via `/api/remote/hosts/{hostId}/status`.
  /// Never enumerates unpaired remote computers on CloudHub.
  Future<void> refreshCloudOnlineHosts() async {
    String fallbackUrl = _savedCloudUrl;
    String fallbackToken = _savedCloudToken;
    if (fallbackUrl.isEmpty || fallbackToken.isEmpty) {
      final withRelay = _pairedHosts.where((h) => h.hasWanRelay).firstOrNull;
      if (withRelay != null) {
        fallbackUrl = withRelay.relayUrl;
        fallbackToken = withRelay.relayToken;
        _rememberCloudCredentials(fallbackUrl, fallbackToken);
      }
    }

    final targets = _pairedHosts.where((h) {
      final u = h.hasWanRelay ? h.relayUrl : fallbackUrl;
      final t = h.hasWanRelay ? h.relayToken : fallbackToken;
      return h.hostId.isNotEmpty && u.trim().isNotEmpty && t.trim().isNotEmpty;
    }).toList();

    if (targets.isEmpty) {
      _cloudOnlineHosts = [];
      _cloudHostsLoading = false;
      if (!_disposed) notifyListeners();
      return;
    }

    _cloudHostsLoading = true;
    if (!_disposed) notifyListeners();

    final onlineList = <Map<String, dynamic>>[];
    await Future.wait(targets.map((h) async {
      final rawUrl = (h.hasWanRelay ? h.relayUrl : fallbackUrl).trim().replaceAll(RegExp(r'/+$'), '');
      final tok = (h.hasWanRelay ? h.relayToken : fallbackToken).trim();
      final status = await _fetchSingleCloudHostStatus(relayUrl: rawUrl, relayToken: tok, hostId: h.hostId);
      if (status != null && status['online'] == true) {
        onlineList.add(status);
      }
    }));

    if (_disposed) return;
    _cloudHostsLoading = false;
    _cloudOnlineHosts = onlineList;
    final candidate = wanCandidateHost;
    if (candidate != null) {
      final hit = onlineList.where((h) => h['hostId']?.toString() == candidate.hostId).firstOrNull;
      _wanHostId = candidate.hostId;
      _wanHostOnline = hit != null;
    }
    notifyListeners();
  }

  Future<Map<String, dynamic>?> _fetchSingleCloudHostStatus({
    required String relayUrl,
    required String relayToken,
    required String hostId,
  }) async {
    final client = HttpClient()..connectionTimeout = const Duration(seconds: 5);
    try {
      Future<HttpClientResponse> getFrom(String base) async {
        final uri = Uri.parse(
          '$base/api/remote/hosts/${Uri.encodeComponent(hostId)}/status?token=${Uri.encodeQueryComponent(relayToken)}',
        );
        final req = await client.getUrl(uri);
        req.followRedirects = false;
        req.headers.set(HttpHeaders.authorizationHeader, 'Bearer $relayToken');
        return req.close().timeout(const Duration(seconds: 5));
      }

      var effectiveBase = relayUrl;
      var resp = await getFrom(effectiveBase);
      if ((resp.statusCode == 301 || resp.statusCode == 302 || resp.statusCode == 307 || resp.statusCode == 308) &&
          effectiveBase.startsWith('http://')) {
        await resp.drain<void>();
        effectiveBase = 'https://${effectiveBase.substring('http://'.length)}';
        resp = await getFrom(effectiveBase);
      }
      final body = await resp.transform(utf8.decoder).join();
      if (resp.statusCode != 200) return null;
      final decoded = jsonDecode(body);
      if (decoded is Map<String, dynamic> && decoded['ok'] == true) {
        if (effectiveBase.isNotEmpty) _rememberCloudCredentials(effectiveBase, relayToken);
        return decoded;
      }
      return null;
    } catch (_) {
      return null;
    } finally {
      client.close(force: true);
    }
  }

  void _applySyncedRelayMap(String hostId, dynamic relayRaw) {
    if (relayRaw is! Map) return;
    final idx = _pairedHosts.indexWhere((h) => h.hostId == hostId);
    if (idx < 0) return;
    final enabled = relayRaw['enabled'] == true;
    final url = (relayRaw['url'] ?? '').toString().trim().replaceAll(RegExp(r'/+$'), '');
    final token = (relayRaw['token'] ?? '').toString().trim();
    final udpPort = (relayRaw['udpPort'] as num?)?.toInt() ?? 8096;
    final cur = _pairedHosts[idx];
    if (cur.relayEnabled == enabled &&
        cur.relayUrl == url &&
        cur.relayToken == token &&
        cur.relayUdpPort == udpPort) {
      return;
    }
    final updated = cur.copyWith(
      relayEnabled: enabled,
      relayUrl: url,
      relayToken: token,
      relayUdpPort: udpPort,
    );
    _pairedHosts[idx] = updated;
    if (_activeHost?.hostId == hostId) _activeHost = updated;
    if (updated.hasWanRelay) {
      _rememberCloudCredentials(updated.relayUrl, updated.relayToken);
    }
    unawaited(_savePairedHosts());
  }
  String get pcClipboardText => _pcClipboardText;
  Uint8List? get pcClipboardImage => _pcClipboardImage;
  String get phoneClipboardText => _phoneClipboardText;
  List<ClipboardEntry> get clipboardHistory => List.unmodifiable(_clipboardHistory);
  int get aiUnread => _aiUnread;
  int get aiWaitingCount => _aiRows.where((r) => r.isWaiting).length;
  int get aiRunningCount => _aiRows.where((r) => r.isRunning).length;
  AiQuotaModel get aiQuota => _aiQuota;
  List<AiSessionRow> get aiRows => List.unmodifiable(_aiRows);
  bool get aiSessionsSynced => _aiSessionsSynced;
  List<MacroItem> get macros => List.unmodifiable(_macros);
  List<TransferRecord> get transfers => List.unmodifiable(_transfers);
  List<TransferTask> get transferTasks => List.unmodifiable(_transferTasks);
  int get activeTransferCount => _transferTasks
      .where((t) =>
          t.status == TransferTaskStatus.queued ||
          t.status == TransferTaskStatus.transferring)
      .length;
  AssistantInfoModel get assistantInfo => _assistantInfo;
  List<ChatTurn> get chatHistory => List.unmodifiable(_chatHistory);
  bool get assistantBusy => _assistantBusy;

  Future<void> init() async {
    _prefs = await SharedPreferences.getInstance();
    _deviceId = _prefs!.getString('device_id') ?? _generateId();
    await _prefs!.setString('device_id', _deviceId);
    _deviceName = _prefs!.getString('device_name') ??
        (Platform.isAndroid ? 'Android 手机' : 'MobileHub');

    final themeStr = _prefs!.getString('theme_mode') ?? 'light';
    _themeMode = switch (themeStr) {
      'dark' => ThemeMode.dark,
      'system' => ThemeMode.system,
      _ => ThemeMode.light,
    };
    themeModeListenable.value = _themeMode;
    _autoAcceptFiles = _prefs!.getBool('auto_accept_files') ?? true;
    _keepAlive = _prefs!.getBool('keep_alive') ?? true;
    _vibrateOnTalk = _prefs!.getBool('vibrate_on_talk') ?? true;
    _autoPasteClipboard = _prefs!.getBool('auto_paste_clipboard') ?? true;
    _aiNotify = _prefs!.getBool('ai_notify') ?? true;
    _aiContextFilter = (_prefs!.getInt('ai_context_filter') ?? 0).clamp(0, 2);
    _savedCloudUrl = _prefs!.getString('cloudhub_url') ?? '';
    _savedCloudToken = _prefs!.getString('cloudhub_token') ?? '';
    _downloadsDir = await NativeBridge.getDownloadsDir();

    final hostsRaw = _prefs!.getString('paired_hosts');
    if (hostsRaw != null && hostsRaw.isNotEmpty) {
      try {
        final decoded = jsonDecode(hostsRaw);
        if (decoded is List) {
          _pairedHosts = decoded
              .whereType<Map<String, dynamic>>()
              .map(PairedHost.fromJson)
              .toList();
        }
      } catch (_) {}
    }

    final clipRaw = _prefs!.getString('clipboard_history');
    if (clipRaw != null && clipRaw.isNotEmpty) {
      try {
        final decoded = jsonDecode(clipRaw);
        if (decoded is List) {
          _clipboardHistory = decoded
              .whereType<Map<String, dynamic>>()
              .map(ClipboardEntry.fromJson)
              .where((e) => e.text.isNotEmpty)
              .take(maxClipboardHistory)
              .toList();
        }
      } catch (_) {}
    }

    final deletedIds = _prefs!.getStringList('deleted_transfer_ids');
    if (deletedIds != null && deletedIds.isNotEmpty) {
      _deletedTransferIds
        ..clear()
        ..addAll(deletedIds.where((id) => id.isNotEmpty));
    }

    final xferRaw = _prefs!.getString('transfer_history');
    if (xferRaw != null && xferRaw.isNotEmpty) {
      try {
        final decoded = jsonDecode(xferRaw);
        if (decoded is List) {
          _transfers = decoded
              .whereType<Map<String, dynamic>>()
              .map(TransferRecord.fromJson)
              .where((t) => !_deletedTransferIds.contains(t.id))
              .take(maxTransferHistory)
              .toList();
        }
      } catch (_) {}
    }

    discovery.stream.listen((hosts) {
      _discovered = hosts;
      _handleDiscoveredHosts(hosts);
      notifyListeners();
    });
    discovery.setKnownHostIps(_pairedHosts.map((h) => h.ip));
    _syncDiscoveryPolicy();

    await NativeBridge.init(_handleSharedPayload);

    if (Platform.isAndroid) {
      unawaited(Permission.notification.request());
    }
    unawaited(refreshPhoneClipboard());

    // Auto-reconnect to most recent trusted PC if available
    if (_pairedHosts.isNotEmpty) {
      final recent = List<PairedHost>.from(_pairedHosts)
        ..sort((a, b) => b.lastConnectedAt.compareTo(a.lastConnectedAt));
      unawaited(connectHost(recent.first, silent: true));
      if (recent.first.hasWanRelay) {
        unawaited(checkWanHostOnline(host: recent.first));
      }
    }
    _wanProbeTimer?.cancel();
    _wanProbeTimer = Timer.periodic(const Duration(seconds: 30), (_) {
      if (!_disposed && !_isInBackground && !isConnected && hasWanRelayConfigured) {
        unawaited(checkWanHostOnline());
      }
    });
    notifyListeners();
  }

  @visibleForTesting
  Future<void> initStorageForTest() async {
    _prefs = await SharedPreferences.getInstance();
    _aiContextFilter = (_prefs!.getInt('ai_context_filter') ?? 0).clamp(0, 2);
    final deletedIds = _prefs!.getStringList('deleted_transfer_ids');
    _deletedTransferIds
      ..clear()
      ..addAll((deletedIds ?? const <String>[]).where((id) => id.isNotEmpty));
    final xferRaw = _prefs!.getString('transfer_history');
    if (xferRaw != null && xferRaw.isNotEmpty) {
      final decoded = jsonDecode(xferRaw);
      if (decoded is List) {
        _transfers = decoded
            .whereType<Map<String, dynamic>>()
            .map(TransferRecord.fromJson)
            .where((t) => !_deletedTransferIds.contains(t.id))
            .take(maxTransferHistory)
            .toList();
      }
    }
    notifyListeners();
  }

  @visibleForTesting
  void mergeRemoteTransfersForTest(List<TransferRecord> remote) {
    _mergeTransferHistory(remote);
    notifyListeners();
  }

  String _generateId() {
    final rng = Random.secure();
    return List.generate(12, (_) => rng.nextInt(256).toRadixString(16).padLeft(2, '0')).join();
  }

  Future<void> setThemeMode(ThemeMode mode) async {
    _themeMode = mode;
    themeModeListenable.value = mode;
    final key = switch (mode) {
      ThemeMode.dark => 'dark',
      ThemeMode.system => 'system',
      ThemeMode.light => 'light',
    };
    await _prefs?.setString('theme_mode', key);
    notifyListeners();
  }

  Future<void> setAutoAcceptFiles(bool v) async {
    _autoAcceptFiles = v;
    await _prefs?.setBool('auto_accept_files', v);
    notifyListeners();
  }

  Future<void> setKeepAlive(bool v) async {
    _keepAlive = v;
    await _prefs?.setBool('keep_alive', v);
    if (!v) {
      await NativeBridge.stopKeepAlive();
    } else if (isConnected && _activeHost != null) {
      await NativeBridge.startKeepAlive('已连接 ${_activeHost!.name}', '${_activeHost!.ip} · 局域网在线');
    }
    notifyListeners();
  }

  Future<void> setVibrateOnTalk(bool v) async {
    _vibrateOnTalk = v;
    await _prefs?.setBool('vibrate_on_talk', v);
    notifyListeners();
  }

  Future<void> setAutoPasteClipboard(bool v) async {
    _autoPasteClipboard = v;
    await _prefs?.setBool('auto_paste_clipboard', v);
    notifyListeners();
  }

  Future<void> setAiNotify(bool v) async {
    _aiNotify = v;
    await _prefs?.setBool('ai_notify', v);
    notifyListeners();
  }

  Future<void> setAiContextFilter(int mode) async {
    final clean = mode.clamp(0, 2);
    if (_aiContextFilter == clean) return;
    _aiContextFilter = clean;
    await _prefs?.setInt('ai_context_filter', clean);
    notifyListeners();
  }

  Future<void> _savePairedHosts() async {
    await _prefs?.setString(
      'paired_hosts',
      jsonEncode(_pairedHosts.map((h) => h.toJson()).toList()),
    );
  }

  PairedHost? findPairedByHostId(String hostId) {
    for (final h in _pairedHosts) {
      if (h.hostId == hostId) return h;
    }
    return null;
  }

  Future<void> removePairedHost(String hostId) async {
    if (_activeHost?.hostId == hostId) {
      await disconnect();
    }
    _pairedHosts.removeWhere((h) => h.hostId == hostId);
    await _savePairedHosts();
    notifyListeners();
  }

  Future<void> _upsertPairedHost(PairedHost host) async {
    final updated = host.copyWith(lastConnectedAt: DateTime.now().millisecondsSinceEpoch);
    // Deduplicate by hostId as well as same ip:port (e.g. after clean PC reinstall)
    _pairedHosts.removeWhere((h) =>
        h.hostId == host.hostId ||
        (h.ip == host.ip && h.port == host.port));
    _pairedHosts.insert(0, updated);
    await _savePairedHosts();
  }

  // Pairing via QR code
  Future<String?> pairWithQr(String rawQr) async {
    final parsed = DiscoveryService.parsePairingQr(rawQr);
    if (parsed == null) return '无法识别的二维码，请扫描 DeskHub 连接码';

    if (parsed.pairToken.isEmpty) {
      return '该二维码不含配对令牌，请使用 PIN 码配对';
    }
    _connState = HubConnectionState.connecting;
    _statusMessage = '正在扫码配对 ${parsed.name}...';
    notifyListeners();

    try {
      final res = await _postJson(
        parsed.host,
        parsed.port,
        '/api/pair/qr',
        {
          'pairToken': parsed.pairToken,
          'deviceId': _deviceId,
          'deviceName': _deviceName,
        },
      );
      if (res['ok'] != true) {
        _connState = HubConnectionState.disconnected;
        notifyListeners();
        return res['error']?.toString() ?? '扫码配对失败';
      }
      final relay = res['relay'] is Map ? res['relay'] as Map : null;
      final host = PairedHost(
        hostId: res['hostId']?.toString() ?? parsed.hostId,
        name: res['name']?.toString() ?? parsed.name,
        ip: parsed.host,
        port: (res['port'] as num?)?.toInt() ?? parsed.port,
        token: res['token']?.toString() ?? '',
        relayEnabled: relay?['enabled'] == true,
        relayUrl: (relay?['url'] ?? '').toString(),
        relayToken: (relay?['token'] ?? '').toString(),
        relayUdpPort: (relay?['udpPort'] as num?)?.toInt() ?? 8096,
      );
      await _upsertPairedHost(host);
      await connectHost(host);
      return null;
    } catch (e) {
      _connState = HubConnectionState.disconnected;
      notifyListeners();
      return '连接电脑失败：$e';
    }
  }

  // Pairing via 6-digit PIN
  Future<String?> pairWithPin({
    required String ip,
    int port = 8765,
    required String pin,
  }) async {
    _connState = HubConnectionState.connecting;
    _statusMessage = '正在核对配对码...';
    notifyListeners();
    try {
      final res = await _postJson(
        ip,
        port,
        '/api/pair/pin',
        {
          'pin': pin.trim(),
          'deviceId': _deviceId,
          'deviceName': _deviceName,
        },
      );
      if (res['ok'] != true) {
        _connState = HubConnectionState.disconnected;
        notifyListeners();
        return res['error']?.toString() ?? '配对码不正确';
      }
      final relay = res['relay'] is Map ? res['relay'] as Map : null;
      final host = PairedHost(
        hostId: res['hostId']?.toString() ?? ip,
        name: res['name']?.toString() ?? 'DeskHub',
        ip: ip,
        port: (res['port'] as num?)?.toInt() ?? port,
        token: res['token']?.toString() ?? '',
        relayEnabled: relay?['enabled'] == true,
        relayUrl: (relay?['url'] ?? '').toString(),
        relayToken: (relay?['token'] ?? '').toString(),
        relayUdpPort: (relay?['udpPort'] as num?)?.toInt() ?? 8096,
      );
      await _upsertPairedHost(host);
      await connectHost(host);
      return null;
    } catch (e) {
      _connState = HubConnectionState.disconnected;
      notifyListeners();
      return '连接失败：$e';
    }
  }

  /// Fetches online DeskHub hosts registered on a CloudHub server for remote cloud pairing.
  Future<(List<Map<String, dynamic>> Hosts, String EffectiveUrl, int UdpPort, String? Error)>
      fetchCloudOnlineHosts({
    required String relayUrl,
    required String relayToken,
  }) async {
    final cleanBase = relayUrl.trim().replaceAll(RegExp(r'/+$'), '');
    final cleanTok = relayToken.trim();
    if (cleanBase.isEmpty || cleanTok.isEmpty) {
      return (const <Map<String, dynamic>>[], cleanBase, 8096, '请填写 CloudHub 地址和设备 Token');
    }
    final client = HttpClient()..connectionTimeout = const Duration(seconds: 6);
    try {
      Future<HttpClientResponse> getFrom(String base) async {
        final uri = Uri.parse(
          '$base/api/remote/hosts?token=${Uri.encodeQueryComponent(cleanTok)}',
        );
        final req = await client.getUrl(uri);
        req.followRedirects = false;
        req.headers.set(HttpHeaders.authorizationHeader, 'Bearer $cleanTok');
        return req.close().timeout(const Duration(seconds: 6));
      }

      var effectiveBase = cleanBase;
      var resp = await getFrom(effectiveBase);
      if ((resp.statusCode == 301 || resp.statusCode == 302 || resp.statusCode == 307 || resp.statusCode == 308) &&
          effectiveBase.startsWith('http://')) {
        await resp.drain<void>();
        effectiveBase = 'https://${effectiveBase.substring('http://'.length)}';
        resp = await getFrom(effectiveBase);
      }
      final body = await resp.transform(utf8.decoder).join();
      if (resp.statusCode == 401) {
        return (const <Map<String, dynamic>>[], effectiveBase, 8096, 'CloudHub 设备 Token 鉴权失败');
      }
      if (resp.statusCode != 200) {
        return (const <Map<String, dynamic>>[], effectiveBase, 8096, '查询失败 (HTTP ${resp.statusCode})');
      }
      final decoded = jsonDecode(body);
      if (decoded is Map<String, dynamic> && decoded['ok'] == true) {
        final udpPort = (decoded['udpPort'] as num?)?.toInt() ?? 8096;
        final hosts = (decoded['hosts'] as List?)
                ?.whereType<Map<String, dynamic>>()
                .toList() ??
            <Map<String, dynamic>>[];
        return (hosts, effectiveBase, udpPort, null);
      }
      return (const <Map<String, dynamic>>[], effectiveBase, 8096, 'CloudHub 返回格式异常');
    } catch (e) {
      return (const <Map<String, dynamic>>[], cleanBase, 8096, '连接 CloudHub 失败：$e');
    } finally {
      client.close(force: true);
    }
  }

  /// Pairs with an online DeskHub PC remotely through CloudHub using its 6-digit PIN.
  Future<String?> pairViaCloud({
    required String relayUrl,
    required String relayToken,
    required String hostId,
    required String pin,
    int udpPort = 8096,
  }) async {
    final cleanBase = relayUrl.trim().replaceAll(RegExp(r'/+$'), '');
    final cleanTok = relayToken.trim();
    if (cleanBase.isEmpty || cleanTok.isEmpty) return '请先填写 CloudHub 地址与设备 Token';
    if (hostId.trim().isEmpty) return '请输入目标电脑的设备代码（Host ID）或粘贴远程匹配码';
    if (pin.trim().length != 6) return '请输入 6 位数字配对码';

    _connState = HubConnectionState.connecting;
    _statusMessage = '正在通过 CloudHub 云端配对…';
    notifyListeners();

    final client = HttpClient()..connectionTimeout = const Duration(seconds: 8);
    try {
      Future<HttpClientResponse> postTo(String base) async {
        final uri = Uri.parse(
          '$base/api/remote/pair?token=${Uri.encodeQueryComponent(cleanTok)}',
        );
        final req = await client.postUrl(uri);
        req.followRedirects = false;
        req.headers.set(HttpHeaders.authorizationHeader, 'Bearer $cleanTok');
        req.headers.contentType = ContentType.json;
        req.write(jsonEncode({
          'hostId': hostId.trim(),
          'pin': pin.trim(),
          'deviceId': _deviceId,
          'deviceName': _deviceName,
        }));
        return req.close().timeout(const Duration(seconds: 10));
      }

      var effectiveBase = cleanBase;
      var resp = await postTo(effectiveBase);
      if ((resp.statusCode == 301 || resp.statusCode == 302 || resp.statusCode == 307 || resp.statusCode == 308 || resp.statusCode == 405) &&
          effectiveBase.startsWith('http://')) {
        await resp.drain<void>();
        effectiveBase = 'https://${effectiveBase.substring('http://'.length)}';
        resp = await postTo(effectiveBase);
      }

      final body = await resp.transform(utf8.decoder).join();
      final decoded = body.isNotEmpty ? jsonDecode(body) : null;
      if (resp.statusCode != 200 || decoded is! Map<String, dynamic> || decoded['ok'] != true) {
        _connState = HubConnectionState.disconnected;
        notifyListeners();
        final errMsg = decoded is Map ? decoded['error']?.toString() : null;
        return errMsg ?? (resp.statusCode == 401 ? 'CloudHub Token 鉴权失败' : '云端配对失败 (${resp.statusCode})');
      }

      final host = PairedHost(
        hostId: decoded['hostId']?.toString() ?? hostId.trim(),
        name: decoded['name']?.toString() ?? 'DeskHub',
        ip: decoded['ip']?.toString() ?? '',
        port: (decoded['port'] as num?)?.toInt() ?? 8765,
        token: decoded['token']?.toString() ?? '',
        relayEnabled: true,
        relayUrl: effectiveBase,
        relayToken: cleanTok,
        relayUdpPort: (decoded['udpPort'] as num?)?.toInt() ?? udpPort,
      );
      _rememberCloudCredentials(effectiveBase, cleanTok);
      await _upsertPairedHost(host);
      unawaited(refreshCloudOnlineHosts());
      await connectHost(host, forceCloud: true);
      return null;
    } catch (e) {
      _connState = HubConnectionState.disconnected;
      notifyListeners();
      return '云端配对异常：$e';
    } finally {
      client.close(force: true);
    }
  }

  void _handleDiscoveredHosts(List<DiscoveredHost> hosts) {
    if (_disposed || _pairedHosts.isEmpty) return;
    bool hostsChanged = false;
    PairedHost? matchedForReconnect;
    for (final d in hosts) {
      final idx = _pairedHosts.indexWhere((p) => p.hostId == d.hostId);
      if (idx < 0) continue;
      final existing = _pairedHosts[idx];
      if (existing.ip != d.ip ||
          existing.port != d.port ||
          existing.name != d.name) {
        final updated = existing.copyWith(
          name: d.name,
          ip: d.ip,
          port: d.port,
        );
        _pairedHosts[idx] = updated;
        if (_activeHost?.hostId == updated.hostId) {
          _activeHost = updated;
        }
        hostsChanged = true;
      }
      if (_activeHost == null || _activeHost!.hostId == _pairedHosts[idx].hostId) {
        matchedForReconnect ??= _pairedHosts[idx];
      }
    }
    if (hostsChanged) {
      unawaited(_savePairedHosts());
    }
    if (!_manualDisconnect &&
        !_connectInFlight &&
        matchedForReconnect != null) {
      if (!isConnected) {
        _activeHost = matchedForReconnect;
        _reconnectAttempts = 0;
        _scheduleReconnect(immediate: true);
      } else if (isCloudConnected && !_preferCloudTransport) {
        // Seamlessly upgrade back from CloudHub to LAN direct when phone rejoins home Wi-Fi
        // (unless the user explicitly chose CloudHub connection)
        final now = DateTime.now().millisecondsSinceEpoch;
        if (now - _lastLanUpgradeAttemptMs > 10000) {
          _lastLanUpgradeAttemptMs = now;
          unawaited(connectHost(matchedForReconnect, silent: true));
        }
      }
    }
  }

  void setActiveTab(int index) {
    if (_disposed || _activeTabIndex == index) return;
    _activeTabIndex = index;
    _sendClientState();
  }

  void setDiscoveryBoost(bool active) {
    if (_disposed) return;
    if (active) {
      _discoveryBoostCount++;
    } else if (_discoveryBoostCount > 0) {
      _discoveryBoostCount--;
    }
    _syncDiscoveryPolicy();
  }

  void setAppForeground(bool foreground) {
    if (_disposed) return;
    final nextBg = !foreground;
    if (_isInBackground == nextBg) {
      if (foreground) onAppResumed();
      return;
    }
    _isInBackground = nextBg;
    voice.setBackgroundMode(_isInBackground);
    _syncDiscoveryPolicy();
    _reschedulePingTimer();
    _sendClientState();
    if (foreground) {
      onAppResumed();
      notifyListeners();
    } else {
      notifyListeners();
    }
  }

  void _sendClientState() {
    if (!isConnected) return;
    _sendWs({
      'type': 'client_state',
      'foreground': !_isInBackground,
      'wantTelemetry': wantTelemetry,
    });
  }

  /// Pauses background 1Hz PC telemetry while the fullscreen remote desktop session
  /// is active so LAN/cloud sockets and Flutter UI don't compete with video frames.
  void setRemoteDesktopActive(bool active) {
    if (_disposed || _remoteDesktopActive == active) return;
    _remoteDesktopActive = active;
    _sendClientState();
  }

  void _syncDiscoveryPolicy() {
    if (_disposed) return;
    if (_isInBackground) {
      discovery.setProbing(enabled: false);
      return;
    }
    if (_discoveryBoostCount > 0) {
      discovery.setProbing(enabled: true, interval: const Duration(seconds: 4));
      return;
    }
    if (isLanConnected) {
      discovery.setProbing(enabled: false);
      return;
    }
    if (isCloudConnected && !_preferCloudTransport) {
      discovery.setProbing(enabled: true, interval: const Duration(seconds: 20));
      return;
    }
    if (!isConnected && !_manualDisconnect) {
      discovery.setProbing(enabled: true, interval: const Duration(seconds: 5));
      return;
    }
    discovery.setProbing(enabled: false);
  }

  void _reschedulePingTimer() {
    _pingTimer?.cancel();
    _pingTimer = null;
    if (_disposed || !isConnected) return;
    if (_transportMode == HubTransportMode.lan) {
      final ws = _ws;
      if (ws == null) return;
      final period = _isInBackground ? const Duration(seconds: 30) : const Duration(seconds: 10);
      final staleMs = _isInBackground ? 75000 : 26000;
      _pingTimer = Timer.periodic(period, (_) {
        if (_disposed || _ws != ws) return;
        final now = DateTime.now().millisecondsSinceEpoch;
        if (now - _lastPongMs > staleMs) {
          _forceDropAndReconnect();
          return;
        }
        _sendWs({'type': 'ping', 'ts': now});
        if (!_isInBackground && _activeHost != null && !voice.socketConnected) {
          unawaited(voice.connect(_activeHost!.ip, _activeHost!.port, token: _activeHost!.token));
        }
      });
    } else if (_transportMode == HubTransportMode.cloud) {
      final cloud = _wanControl;
      if (cloud == null) return;
      final period = _isInBackground ? const Duration(seconds: 30) : const Duration(seconds: 12);
      final staleMs = _isInBackground ? 78000 : 32000;
      _pingTimer = Timer.periodic(period, (_) {
        if (_disposed || _wanControl != cloud) return;
        final now = DateTime.now().millisecondsSinceEpoch;
        if (now - _lastPongMs > staleMs) {
          _forceDropAndReconnect();
          return;
        }
        _sendWs({'type': 'ping', 'ts': now});
      });
    }
  }

  void onAppResumed() {
    if (_disposed) return;
    unawaited(refreshPhoneClipboard());
    if (_manualDisconnect) return;
    if (isConnected) {
      final now = DateTime.now().millisecondsSinceEpoch;
      final alive = isCloudConnected
          ? (_wanControl?.isOpen ?? false)
          : (_ws != null && _ws!.readyState == WebSocket.open);
      final maxIdleMs = isCloudConnected ? 78000 : 75000;
      if (!alive || (now - _lastPongMs > maxIdleMs)) {
        _forceDropAndReconnect();
        return;
      }
      _sendWs({'type': 'ping', 'ts': now});
      if (isLanConnected && _activeHost != null && !voice.socketConnected) {
        unawaited(voice.connect(_activeHost!.ip, _activeHost!.port, token: _activeHost!.token));
      }
      return;
    }
    if (hasWanRelayConfigured) {
      unawaited(checkWanHostOnline());
    }
    final target = _activeHost ?? (_pairedHosts.isNotEmpty ? _pairedHosts.first : null);
    if (target != null && !_connectInFlight) {
      _activeHost = target;
      _reconnectAttempts = 0;
      _scheduleReconnect(immediate: true);
    }
  }

  void _forceDropAndReconnect() {
    unawaited(_closeSocketOnly());
    _connState = HubConnectionState.disconnected;
    _transportMode = HubTransportMode.none;
    _rttMs = 0;
    rttListenable.value = 0;
    _pcMediaPlaying = false;
    notifyListeners();
    _scheduleReconnect(immediate: true);
  }

  void _scheduleReconnect({bool immediate = false}) {
    if (_disposed || _manualDisconnect || isConnected) {
      _autoReconnecting = false;
      return;
    }
    final target = _activeHost ?? (_pairedHosts.isNotEmpty ? _pairedHosts.first : null);
    if (target == null) {
      _autoReconnecting = false;
      return;
    }
    _activeHost = target;
    _autoReconnecting = true;
    _reconnectTimer?.cancel();

    final backoffSecs = _isInBackground
        ? const [10, 20, 45, 90, 120]
        : const [2, 3, 5, 8, 15, 25];
    final delay = immediate
        ? const Duration(milliseconds: 300)
        : Duration(seconds: backoffSecs[_reconnectAttempts.clamp(0, backoffSecs.length - 1)]);
    _statusMessage = immediate
        ? '正在重新连接 ${target.name}...'
        : '连接已断开，${delay.inSeconds} 秒后自动重连 (第 ${_reconnectAttempts + 1} 次)...';
    notifyListeners();

    _reconnectTimer = Timer(delay, () {
      if (_disposed || _manualDisconnect || isConnected) return;
      final latestTarget = _activeHost ?? target;
      _reconnectAttempts++;
      unawaited(connectHost(
        latestTarget,
        silent: true,
        fromAutoReconnect: true,
        forceCloud: _preferCloudTransport,
      ));
    });
  }

  Future<bool> connectHost(
    PairedHost host, {
    bool silent = false,
    bool fromAutoReconnect = false,
    bool forceCloud = false,
  }) async {
    if (_disposed) return false;
    if (_connectInFlight && fromAutoReconnect) return false;
    _connectInFlight = true;
    _manualDisconnect = false;
    _preferCloudTransport = forceCloud;
    _reconnectTimer?.cancel();
    if (!fromAutoReconnect) {
      _reconnectAttempts = 0;
    }
    await _closeSocketOnly();

    _activeHost = host;
    _connState = HubConnectionState.connecting;
    _statusMessage = forceCloud
        ? '正在通过 CloudHub 云端连接 ${host.name}…'
        : (fromAutoReconnect
            ? '正在自动重连 ${host.name} (第 $_reconnectAttempts 次)...'
            : '正在连接 ${host.name}...');
    notifyListeners();

    try {
      // Phase 1: Try fast LAN WebSocket first when LAN IP is available and not forced to CloudHub
      if (!forceCloud && host.ip.isNotEmpty) {
        final lanTimeout = host.hasWanRelay
            ? const Duration(milliseconds: 1800)
            : const Duration(seconds: 5);
        try {
          final wsUrl =
              'ws://${host.ip}:${host.port}/ws?token=${Uri.encodeQueryComponent(host.token)}';
          final ws = await WebSocket.connect(wsUrl).timeout(lanTimeout);
          if (_disposed || _manualDisconnect) {
            try { await ws.close(); } catch (_) {}
            return false;
          }
          _ws = ws;
          _transportMode = HubTransportMode.lan;
          _connState = HubConnectionState.connected;
          _autoReconnecting = false;
          _reconnectAttempts = 0;
          _lastPongMs = DateTime.now().millisecondsSinceEpoch;
          _statusMessage = null;
          await _upsertPairedHost(host);

          ws.listen(
            _onWsMessage,
            onError: (_) => _onWsClosed(ws),
            onDone: () => _onWsClosed(ws),
          );

          _reschedulePingTimer();
          _sendClientState();
          _syncDiscoveryPolicy();
          _sendWs({'type': 'ping', 'ts': DateTime.now().millisecondsSinceEpoch});
          if (_pendingSharedPayload != null) {
            final pending = _pendingSharedPayload!;
            _pendingSharedPayload = null;
            unawaited(Future.microtask(() => _dispatchSharedPayload(pending)));
          }

          // Connect authenticated low-latency voice WS channel on the same unified port (:8765)
          unawaited(voice.connect(host.ip, host.port, token: host.token));
          unawaited(fetchAssistantInfo());

          if (_keepAlive) {
            unawaited(NativeBridge.startKeepAlive(
              '已连接 ${host.name}',
              '${host.ip} · 局域网语音与 AI 提醒在线',
            ));
          }
          notifyListeners();
          _resumeInterruptedDownloads();
          if (!silent) {
            onToast?.call('已连接到 ${host.name}');
          }
          return true;
        } catch (_) {
          if (!host.hasWanRelay) rethrow;
          // LAN unreachable -> seamlessly fall through to Phase 2 CloudHub E2EE tunnel!
        }
      }

      // Phase 2: CloudHub E2EE Control & Telemetry Tunnel (works on 4G/5G/external Wi-Fi AND forced cloud on Wi-Fi)
      if (host.hasWanRelay && !_disposed && !_manualDisconnect) {
        _statusMessage = forceCloud
            ? '正在连接 CloudHub 云端通道…'
            : '局域网不可达，正在连接 CloudHub 云端…';
        notifyListeners();

        final cloud = await WanControlClient.connect(
          relayUrl: host.relayUrl,
          relayToken: host.relayToken,
          hostId: host.hostId,
          pairToken: host.token,
          deviceId: _deviceId,
          deviceName: _deviceName,
          timeout: const Duration(seconds: 9),
        );
        if (_disposed || _manualDisconnect) {
          await cloud.close();
          return false;
        }

        _wanControl = cloud;
        _transportMode = HubTransportMode.cloud;
        _connState = HubConnectionState.connected;
        _autoReconnecting = false;
        _reconnectAttempts = 0;
        _lastPongMs = DateTime.now().millisecondsSinceEpoch;
        _wanHostId = host.hostId;
        _wanHostOnline = true;
        _statusMessage = null;
        await _upsertPairedHost(host);

        _wanControlMsgSub = cloud.listenMessages(_onWsMessage);
        _wanControlFileSub = cloud.fileChunks.listen(_onCloudFileChunk);
        _wanControlDoneSub = cloud.done.listen((_) => _onWanControlClosed(cloud));

        // Attach E2EE cloud voice streaming directly over the existing CloudHub control tunnel
        await voice.attachCloudTransport(
          sendControl: cloud.sendJson,
          sendPcm: cloud.sendVoicePcm,
          isOpen: () => identical(_wanControl, cloud) && cloud.isOpen,
        );

        _reschedulePingTimer();
        _sendClientState();
        _syncDiscoveryPolicy();
        _sendWs({'type': 'ping', 'ts': DateTime.now().millisecondsSinceEpoch});

        if (_keepAlive) {
          unawaited(NativeBridge.startKeepAlive(
            '云端已连 ${host.name}',
            'CloudHub 端到端加密 · 实时观察与远控在线',
          ));
        }
        notifyListeners();
        _resumeInterruptedDownloads();
        if (!silent) {
          onToast?.call('已通过 CloudHub 云端连接到 ${host.name}');
        }
        return true;
      }

      throw StateError('无法连接电脑');
    } catch (e) {
      _connState = HubConnectionState.disconnected;
      _transportMode = HubTransportMode.none;
      _rttMs = 0;
      rttListenable.value = 0;
      _statusMessage = silent ? null : '连接失败，将持续自动重连';
      notifyListeners();
      if (!silent) onToast?.call('连接 ${host.name} 失败，将持续自动重连');
      if (!_manualDisconnect && !_disposed) {
        _scheduleReconnect();
      }
      return false;
    } finally {
      _connectInFlight = false;
    }
  }

  Future<void> disconnect() async {
    _manualDisconnect = true;
    _preferCloudTransport = false;
    _autoReconnecting = false;
    _reconnectAttempts = 0;
    _reconnectTimer?.cancel();
    _reconnectTimer = null;
    await _closeSocketOnly();
    await voice.disconnect();
    await NativeBridge.stopKeepAlive();
    _connState = HubConnectionState.disconnected;
    _aiSessionsSynced = false;
    _statusMessage = null;
    _rttMs = 0;
    rttListenable.value = 0;
    _pcMediaPlaying = false;
    _syncDiscoveryPolicy();
    notifyListeners();
  }

  Future<void> _closeSocketOnly() async {
    _pingTimer?.cancel();
    _pingTimer = null;
    final old = _ws;
    _ws = null;
    try {
      await old?.close();
    } catch (_) {}

    await _wanControlMsgSub?.cancel();
    _wanControlMsgSub = null;
    await _wanControlFileSub?.cancel();
    _wanControlFileSub = null;
    await _wanControlDoneSub?.cancel();
    _wanControlDoneSub = null;
    final oldCloud = _wanControl;
    _wanControl = null;
    _abortAllCloudFileTxs('连接已断开');
    voice.detachCloudTransport();
    try {
      await oldCloud?.close();
    } catch (_) {}

    _transportMode = HubTransportMode.none;
    for (final c in _pendingRemoteRpc.values) {
      if (!c.isCompleted) c.complete({'ok': false, 'message': '连接已断开'});
    }
    _pendingRemoteRpc.clear();
  }

  void _onWanControlClosed(WanControlClient closedClient) {
    if (_wanControl != null && !identical(_wanControl, closedClient)) {
      return;
    }
    _pingTimer?.cancel();
    _pingTimer = null;
    _wanControl = null;
    _abortAllCloudFileTxs('云端连接已断开');
    voice.detachCloudTransport();
    unawaited(_wanControlMsgSub?.cancel());
    _wanControlMsgSub = null;
    unawaited(_wanControlFileSub?.cancel());
    _wanControlFileSub = null;
    unawaited(_wanControlDoneSub?.cancel());
    _wanControlDoneSub = null;
    _transportMode = HubTransportMode.none;
    if (_connState == HubConnectionState.disconnected && _autoReconnecting) return;
    _connState = HubConnectionState.disconnected;
    _rttMs = 0;
    rttListenable.value = 0;
    _pcMediaPlaying = false;
    _syncDiscoveryPolicy();
    notifyListeners();
    if (!_manualDisconnect && !_disposed && _activeHost != null) {
      _scheduleReconnect();
    }
  }

  void _onWsClosed([WebSocket? closedSocket]) {
    if (closedSocket != null && _ws != null && !identical(_ws, closedSocket)) {
      return;
    }
    _pingTimer?.cancel();
    _pingTimer = null;
    _ws = null;
    if (_transportMode == HubTransportMode.lan) {
      _transportMode = HubTransportMode.none;
    }
    if (_connState == HubConnectionState.disconnected && _autoReconnecting) return;
    _connState = HubConnectionState.disconnected;
    _rttMs = 0;
    rttListenable.value = 0;
    _pcMediaPlaying = false;
    _syncDiscoveryPolicy();
    notifyListeners();
    if (!_manualDisconnect && !_disposed && _activeHost != null) {
      _scheduleReconnect();
    }
  }

  void _sendWs(Map<String, dynamic> data) {
    if (_transportMode == HubTransportMode.cloud) {
      _wanControl?.sendJson(data);
      return;
    }
    final ws = _ws;
    if (ws == null || ws.readyState != WebSocket.open) return;
    try {
      ws.add(jsonEncode(data));
    } catch (_) {}
  }

  void _onWsMessage(dynamic raw) {
    if (raw is! String) return;
    _lastPongMs = DateTime.now().millisecondsSinceEpoch;
    try {
      final map = jsonDecode(raw);
      if (map is! Map<String, dynamic>) return;
      switch (map['type']?.toString()) {
        case 'pong':
          final ts = (map['ts'] as num?)?.toInt() ?? 0;
          if (ts > 0) {
            final nextRtt = (DateTime.now().millisecondsSinceEpoch - ts).clamp(1, 999);
            final changedMeaningfully = _rttMs == 0 || (nextRtt - _rttMs).abs() >= 8;
            _rttMs = nextRtt;
            if (!_isInBackground && changedMeaningfully) {
              rttListenable.value = nextRtt;
            }
          }
          break;
        case 'remote_result':
        case 'session_activity_result':
        case 'session_suggest_result':
        case 'session_attach_chunk_result':
        case 'session_attach_preview_result':
        case 'session_visual_result':
        case 'session_launch_catalog_result':
        case 'session_launch_result':
        case 'session_reply_result':
        case 'session_queue_action_result':
        case 'session_completions_result':
          final reqId = map['reqId']?.toString() ?? '';
          if (reqId.isNotEmpty) {
            final completer = _pendingRemoteRpc.remove(reqId);
            if (completer != null && !completer.isCompleted) {
              completer.complete(map);
            }
          }
          break;
        case 'hello':
          _allowRemoteControl = map['allowRemoteControl'] != false;
          _pcVolume = (map['volume'] as num?)?.toInt() ?? _pcVolume;
          _pcMuted = map['muted'] == true;
          _pcMediaPlaying = map['mediaPlaying'] == true;
          final helloDisplayMode = (map['displayMode'] ?? '').toString();
          if (helloDisplayMode.isNotEmpty) {
            _pcDisplayMode = helloDisplayMode;
          }
          _pcClipboardText = (map['clipboardText'] ?? '').toString();
          final helloClipSource = (map['clipboardSource'] ?? 'pc').toString();
          if (_pcClipboardText.isNotEmpty) {
            _recordClipboard(ClipboardEntry(
              source: helloClipSource == 'phone' ? 'phone' : 'pc',
              timestamp: DateTime.now().millisecondsSinceEpoch,
              text: _pcClipboardText,
            ));
          }
          if (map['voice'] is Map<String, dynamic>) {
            _voiceState = VoiceBridgeState.fromJson(map['voice']);
          }
          if (map['telemetry'] is Map<String, dynamic>) {
            _applyTelemetry(TelemetrySnapshot.fromJson(map['telemetry']));
          }
          if (map['sessions'] is Map<String, dynamic>) {
            _applySessions(map['sessions']);
          }
          if (map['macros'] is List) {
            _macros = (map['macros'] as List)
                .whereType<Map<String, dynamic>>()
                .map(MacroItem.fromJson)
                .toList();
          }
          if (map['monitors'] is List) {
            _pcMonitors = (map['monitors'] as List)
                .whereType<Map<String, dynamic>>()
                .map(RemoteMonitorInfo.fromJson)
                .toList();
          }
          if (map['relay'] is Map && _activeHost != null) {
            _applySyncedRelayMap(_activeHost!.hostId, map['relay']);
          }
          if (map['transfers'] is List) {
            final incoming = (map['transfers'] as List)
                .whereType<Map<String, dynamic>>()
                .map(TransferRecord.fromJson)
                .toList();
            _mergeTransferHistory(incoming);
          }
          notifyListeners();
          break;
        case 'relay_config':
          if (map['relay'] is Map && _activeHost != null) {
            _applySyncedRelayMap(_activeHost!.hostId, map['relay']);
            notifyListeners();
          }
          break;
        case 'telemetry':
          if (map['telemetry'] is Map<String, dynamic>) {
            _applyTelemetry(TelemetrySnapshot.fromJson(map['telemetry']));
            if (wantTelemetry) {
              telemetryTick.value++;
            }
          }
          break;
        case 'sessions':
          if (map['sessions'] is Map<String, dynamic>) {
            _applySessions(map['sessions']);
            if (!_isInBackground) {
              notifyListeners();
            }
          }
          break;
        case 'ai_alert':
          _aiUnread = (map['unread'] as num?)?.toInt() ?? _aiUnread;
          if (_aiNotify && map['items'] is List && (map['items'] as List).isNotEmpty) {
            final first = (map['items'] as List).first;
            if (first is Map<String, dynamic>) {
              final label = first['label']?.toString() ?? 'AI 会话';
              final state = first['state']?.toString() ?? '有更新';
              final title = first['title']?.toString() ?? '';
              unawaited(NativeBridge.showAlert(
                title: '$label · $state',
                body: title,
                vibrate: true,
              ));
            }
          }
          notifyListeners();
          break;
        case 'clipboard':
          _pcClipboardText = (map['text'] ?? '').toString();
          final clipSource = (map['source'] ?? 'pc').toString() == 'phone' ? 'phone' : 'pc';
          final img = map['imageBase64']?.toString();
          if (img != null && img.isNotEmpty) {
            try {
              _pcClipboardImage = base64Decode(img);
              _recordClipboard(ClipboardEntry(
                source: clipSource,
                timestamp: DateTime.now().millisecondsSinceEpoch,
                imageBytes: _pcClipboardImage,
              ));
            } catch (_) {
              _pcClipboardImage = null;
            }
          } else if (_pcClipboardText.isNotEmpty) {
            _pcClipboardImage = null;
            _recordClipboard(ClipboardEntry(
              source: clipSource,
              timestamp: DateTime.now().millisecondsSinceEpoch,
              text: _pcClipboardText,
            ));
          }
          notifyListeners();
          break;
        case 'voice_state':
          if (map['voice'] is Map<String, dynamic>) {
            _voiceState = VoiceBridgeState.fromJson(map['voice']);
            notifyListeners();
          }
          break;
        case 'voice_error':
          final errMsg = map['message']?.toString() ?? '';
          if (errMsg.isNotEmpty) {
            voice.setRemoteError(errMsg);
          }
          break;
        case 'volume_state':
          _pcVolume = (map['volume'] as num?)?.toInt() ?? _pcVolume;
          _pcMuted = map['muted'] == true;
          notifyListeners();
          break;
        case 'media_state':
          _pcMediaPlaying = map['playing'] == true;
          notifyListeners();
          break;
        case 'display_state':
          final nextMode = (map['displayMode'] ?? '').toString();
          if (nextMode.isNotEmpty) {
            _pcDisplayMode = nextMode;
          }
          if (map['monitors'] is List) {
            _pcMonitors = (map['monitors'] as List)
                .whereType<Map<String, dynamic>>()
                .map(RemoteMonitorInfo.fromJson)
                .toList();
          }
          notifyListeners();
          break;
        case 'file_received':
          if (map['item'] is Map<String, dynamic>) {
            final item = TransferRecord.fromJson(map['item']);
            _upsertTransferHistory(item);
            notifyListeners();
          }
          break;
        case 'text_message':
          if (map['item'] is Map<String, dynamic>) {
            final item = TransferRecord.fromJson(map['item']);
            _upsertTransferHistory(item);
            if (item.direction == 'pc_to_phone') {
              onToast?.call('收到电脑消息');
              unawaited(NativeBridge.showAlert(
                title: '收到电脑消息',
                body: item.name,
                vibrate: true,
              ));
            }
            notifyListeners();
          }
          break;
        case 'file_offer':
          if (map['item'] is Map<String, dynamic>) {
            final item = TransferRecord.fromJson(map['item']);
            _handleIncomingOffers([item]);
          }
          break;
        case 'file_batch_offer':
          if (map['items'] is List) {
            final items = (map['items'] as List)
                .whereType<Map<String, dynamic>>()
                .map(TransferRecord.fromJson)
                .toList();
            if (items.isNotEmpty) {
              _handleIncomingOffers(items);
            }
          }
          break;
        case 'transfer_cancel':
          final id = (map['id'] ?? '').toString();
          if (id.isNotEmpty) {
            _handleRemoteTransferCancel(id);
          }
          break;
        case 'cloud_file_meta':
          final txId = (map['txId'] ?? '').toString();
          final tx = _cloudDownloads[txId];
          if (tx != null && !tx.metaCompleter.isCompleted) {
            tx.metaCompleter.complete(map);
          }
          break;
        case 'cloud_file_end':
          final txId = (map['txId'] ?? '').toString();
          final tx = _cloudDownloads[txId];
          if (tx != null && !tx.endCompleter.isCompleted) {
            tx.endCompleter.complete(map);
          }
          break;
        case 'cloud_file_put_ready':
          final txId = (map['txId'] ?? '').toString();
          final tx = _cloudUploads[txId];
          if (tx != null && !tx.readyCompleter.isCompleted) {
            tx.readyCompleter.complete(map);
          }
          break;
        case 'cloud_file_ack':
          final txId = (map['txId'] ?? '').toString();
          final seq = (map['ackedSeq'] as num?)?.toInt() ?? 0;
          _cloudUploads[txId]?.onAck(seq);
          break;
        case 'cloud_file_put_done':
          final txId = (map['txId'] ?? '').toString();
          final tx = _cloudUploads[txId];
          if (tx != null && !tx.doneCompleter.isCompleted) {
            tx.doneCompleter.complete(map);
          }
          break;
        case 'cloud_file_cancel':
          final txId = (map['txId'] ?? '').toString();
          _cloudDownloads.remove(txId)?.abort('对方已取消传输', byUser: true);
          _cloudUploads.remove(txId)?.abort('对方已取消传输', byUser: true);
          break;
        case 'auto_mic_cmd':
          final action = map['action']?.toString() ?? '';
          if (action == 'start') {
            unawaited(voice.startStreaming(isAutoCapture: true));
          } else if (action == 'stop' && voice.autoCapturing) {
            unawaited(voice.stopStreaming());
          }
          break;
      }
    } catch (_) {}
  }

  void _applyTelemetry(TelemetrySnapshot snap) {
    _telemetry = snap;
    if (snap.cpu != null) {
      _cpuHistory.add(snap.cpu!);
      if (_cpuHistory.length > 24) _cpuHistory.removeAt(0);
    }
    if (snap.gpu != null) {
      _gpuHistory.add(snap.gpu!);
      if (_gpuHistory.length > 24) _gpuHistory.removeAt(0);
    }
  }

  void _applySessions(Map<String, dynamic> data) {
    _aiSessionsSynced = true;
    _aiUnread = (data['unread'] as num?)?.toInt() ?? 0;
    if (data['quota'] is Map<String, dynamic>) {
      _aiQuota = AiQuotaModel.fromJson(data['quota']);
    }
    if (data['rows'] is List) {
      _aiRows = (data['rows'] as List)
          .whereType<Map<String, dynamic>>()
          .map(AiSessionRow.fromJson)
          .toList();
    }
  }

  // Voice Controls
  void setPcAutoMic(bool enabled) {
    _sendWs({'type': 'set_auto_mic', 'enabled': enabled});
  }

  static String _imageFingerprint(Uint8List b) {
    if (b.isEmpty) return '';
    return '${b.length}:${b.first}:${b[b.length ~/ 2]}:${b.last}';
  }

  Future<void> refreshPhoneClipboard() async {
    try {
      final data = await Clipboard.getData(Clipboard.kTextPlain);
      final text = (data?.text ?? '').trim();
      if (text.isEmpty) return;
      if (text == _phoneClipboardText) return;
      _phoneClipboardText = text;
      final existsAsPc = _clipboardHistory.any((e) => !e.isImage && e.text == text && e.source == 'pc');
      if (!existsAsPc) {
        _recordClipboard(ClipboardEntry(
          source: 'phone',
          timestamp: DateTime.now().millisecondsSinceEpoch,
          text: text,
        ));
      }
      notifyListeners();
    } catch (_) {}
  }

  void _recordClipboard(ClipboardEntry entry) {
    if (!entry.isImage && entry.text.trim().isEmpty) return;
    if (entry.isImage) {
      final sig = _imageFingerprint(entry.imageBytes!);
      _clipboardHistory.removeWhere(
        (e) => e.isImage && _imageFingerprint(e.imageBytes!) == sig,
      );
      _clipboardHistory.insert(0, entry);
    } else {
      final clean = entry.text.trim();
      final existingIdx = _clipboardHistory.indexWhere((e) => !e.isImage && e.text == clean);
      String finalSource = entry.source;
      if (existingIdx >= 0) {
        // Preserve original 'phone' tag if PC echoes back the same text on reconnect/poll
        if (_clipboardHistory[existingIdx].source == 'phone' && entry.source == 'pc') {
          finalSource = 'phone';
        }
        _clipboardHistory.removeAt(existingIdx);
      }
      _clipboardHistory.insert(
        0,
        ClipboardEntry(
          source: finalSource,
          timestamp: entry.timestamp,
          text: clean,
        ),
      );
      if (finalSource == 'phone') {
        _phoneClipboardText = clean;
      }
    }
    if (_clipboardHistory.length > maxClipboardHistory) {
      _clipboardHistory = _clipboardHistory.take(maxClipboardHistory).toList();
    }
    final textOnly = _clipboardHistory.where((e) => !e.isImage).map((e) => e.toJson()).toList();
    unawaited(_prefs?.setString('clipboard_history', jsonEncode(textOnly)));
  }

  Future<void> saveClipboardImage(Uint8List bytes) async {
    if (bytes.isEmpty) return;
    try {
      final stagingDir = await NativeBridge.getStagingDir();
      final now = DateTime.now();
      final stamp =
          '${now.year}${now.month.toString().padLeft(2, '0')}${now.day.toString().padLeft(2, '0')}_${now.hour.toString().padLeft(2, '0')}${now.minute.toString().padLeft(2, '0')}${now.second.toString().padLeft(2, '0')}';
      final name = 'Clip_$stamp.png';
      final tmp = File('$stagingDir${Platform.pathSeparator}$name');
      await tmp.writeAsBytes(bytes, flush: true);
      final saved = await NativeBridge.saveToPublicDownloads(
        tempPath: tmp.path,
        fileName: name,
        mime: 'image/png',
      );
      if (saved.ok) {
        onToast?.call('截图已保存到 Download/MobileHub/${saved.displayName ?? name}');
      } else {
        onToast?.call(saved.error ?? '保存截图失败');
      }
    } catch (e) {
      onToast?.call('保存截图失败：$e');
    }
  }

  // Clipboard Controls
  Future<void> pushClipboardToPc({
    String? overrideText,
    bool? autoPaste,
    bool openUrl = false,
    bool recordInChat = false,
  }) async {
    if (!isConnected) {
      onToast?.call('请先连接电脑');
      return;
    }
    String text = overrideText ?? '';
    if (text.isEmpty) {
      final data = await Clipboard.getData(Clipboard.kTextPlain);
      text = data?.text ?? '';
    }
    if (text.isEmpty) {
      onToast?.call('手机剪贴板为空');
      return;
    }
    final paste = autoPaste ?? _autoPasteClipboard;
    _sendWs({
      'type': 'clipboard_push',
      'text': text,
      'autoPaste': paste,
      'openUrl': openUrl,
      'recordInChat': recordInChat,
    });
    _recordClipboard(ClipboardEntry(
      source: 'phone',
      timestamp: DateTime.now().millisecondsSinceEpoch,
      text: text,
    ));
    notifyListeners();
    onToast?.call(
      openUrl
          ? '已在电脑打开链接'
          : recordInChat
              ? (paste ? '已发送并粘贴到电脑光标处' : '已发送到电脑')
              : (paste ? '已推送并粘贴到电脑光标处' : '已推送到电脑剪贴板'),
    );
  }

  Future<void> copyTextToPhone(String text) async {
    if (text.isEmpty) {
      onToast?.call('暂无可复制的文本');
      return;
    }
    await Clipboard.setData(ClipboardData(text: text));
    _phoneClipboardText = text.trim();
    notifyListeners();
    onToast?.call('已复制到手机剪贴板');
  }

  Future<void> copyPcClipboardToPhone() async {
    if (_pcClipboardText.isNotEmpty) {
      await copyTextToPhone(_pcClipboardText);
      return;
    }
    final firstText = _clipboardHistory.where((e) => !e.isImage && e.text.isNotEmpty).firstOrNull;
    if (firstText != null) {
      await copyTextToPhone(firstText.text);
      return;
    }
    onToast?.call('电脑剪贴板暂无文本');
  }

  String? resolveRemoteThumbUrl(String thumbUrl) {
    final host = _activeHost;
    if (!isConnected || isCloudConnected || host == null || thumbUrl.isEmpty) return null;
    return 'http://${host.ip}:${host.port}$thumbUrl';
  }

  Uint8List? getCloudThumbBytes(String itemId) => _cloudThumbCache[itemId];

  void ensureCloudThumb(TransferRecord item) {
    if (!isCloudConnected || item.id.isEmpty || item.thumbUrl.isEmpty) return;
    if (_cloudThumbCache.containsKey(item.id) ||
        _cloudThumbInFlight.contains(item.id) ||
        _cloudThumbFailed.contains(item.id)) {
      return;
    }
    _cloudThumbInFlight.add(item.id);
    _cloudThumbQueue.add(item);
    _pumpCloudThumbQueue();
  }

  void _pumpCloudThumbQueue() {
    while (_cloudThumbActive < 2 && _cloudThumbQueue.isNotEmpty && isCloudConnected) {
      final next = _cloudThumbQueue.removeAt(0);
      _cloudThumbActive++;
      unawaited(_loadSingleCloudThumb(next));
    }
  }

  Future<void> _loadSingleCloudThumb(TransferRecord item) async {
    try {
      final bytes = await fetchCloudBytes(item.id, thumb: true, maxBytes: 2 * 1024 * 1024);
      if (bytes != null && bytes.isNotEmpty) {
        _cloudThumbCache[item.id] = bytes;
        if (_cloudThumbCache.length > 60) {
          _cloudThumbCache.remove(_cloudThumbCache.keys.first);
        }
        if (!_disposed) notifyListeners();
      } else {
        _cloudThumbFailed.add(item.id);
      }
    } catch (_) {
      _cloudThumbFailed.add(item.id);
    } finally {
      _cloudThumbInFlight.remove(item.id);
      _cloudThumbActive = max(0, _cloudThumbActive - 1);
      _pumpCloudThumbQueue();
    }
  }

  Future<Uint8List?> fetchCloudBytes(
    String fileId, {
    bool thumb = false,
    int maxBytes = 12 * 1024 * 1024,
  }) async {
    final cloud = _wanControl;
    if (!isCloudConnected || cloud == null || !cloud.isOpen || fileId.isEmpty) return null;
    final txId = 'ct${++_cloudTxSeq}';
    final tx = _CloudDownloadTx(txId);
    _cloudDownloads[txId] = tx;
    final builder = BytesBuilder(copy: false);
    int expectedSeq = 1;
    int chunksSinceAck = 0;
    Timer? idleTimer;

    void bumpIdle() {
      idleTimer?.cancel();
      idleTimer = Timer(const Duration(seconds: 20), () {
        tx.abort('cloud_bytes_timeout');
      });
    }

    tx.onChunk = (seq, data) {
      if (tx.aborted) return;
      bumpIdle();
      if (seq != expectedSeq || builder.length + data.length > maxBytes) {
        tx.abort('invalid_chunk');
        return;
      }
      expectedSeq++;
      builder.add(data);
      if (!thumb) {
        chunksSinceAck++;
        if (chunksSinceAck >= 4) {
          chunksSinceAck = 0;
          cloud.sendJson({'type': 'cloud_file_ack', 'txId': txId, 'ackedSeq': seq});
        }
      }
    };

    try {
      bumpIdle();
      cloud.sendJson({
        'type': 'cloud_file_get',
        'txId': txId,
        'fileId': fileId,
        'offset': 0,
        'thumb': thumb,
      });
      final meta = await tx.metaCompleter.future.timeout(const Duration(seconds: 12));
      if (meta['ok'] != true) return null;
      final size = (meta['size'] as num?)?.toInt() ?? 0;
      if (size <= 0 || size > maxBytes) {
        cloud.sendJson({'type': 'cloud_file_cancel', 'txId': txId});
        return null;
      }
      final end = await tx.endCompleter.future.timeout(const Duration(seconds: 30));
      if (end['ok'] != true) return null;
      final out = builder.takeBytes();
      return out.isEmpty ? null : out;
    } catch (_) {
      return null;
    } finally {
      idleTimer?.cancel();
      _cloudDownloads.remove(txId);
    }
  }

  void _onCloudFileChunk(({String txId, int chunkSeq, Uint8List data}) chunk) {
    _cloudDownloads[chunk.txId]?.onChunk?.call(chunk.chunkSeq, chunk.data);
  }

  void _abortAllCloudFileTxs(String reason) {
    for (final tx in _cloudDownloads.values.toList()) {
      tx.abort(reason, byUser: false);
    }
    _cloudDownloads.clear();
    for (final tx in _cloudUploads.values.toList()) {
      tx.abort(reason, byUser: false);
    }
    _cloudUploads.clear();
    _activeCloudTxByTaskId.clear();
    _cloudThumbInFlight.clear();
    _cloudThumbQueue.clear();
    _cloudThumbActive = 0;
  }

  void _cancelCloudTxForTask(String taskId) {
    final txId = _activeCloudTxByTaskId.remove(taskId);
    if (txId == null) return;
    _cloudDownloads.remove(txId)?.abort('已取消', byUser: true);
    _cloudUploads.remove(txId)?.abort('已取消', byUser: true);
    _wanControl?.sendJson({'type': 'cloud_file_cancel', 'txId': txId});
  }

  Map<String, String> get authHeaders {
    final host = _activeHost;
    if (host == null || host.token.isEmpty) return const {};
    return {'Authorization': 'Bearer ${host.token}'};
  }

  void _saveTransferHistory() {
    if (_transfers.length > maxTransferHistory) {
      _transfers = _transfers.take(maxTransferHistory).toList();
    }
    unawaited(_prefs?.setString(
      'transfer_history',
      jsonEncode(_transfers.map((t) => t.toJson()).toList()),
    ));
  }

  void _upsertTransferHistory(TransferRecord item) {
    final existingIdx = _transfers.indexWhere((t) => t.id == item.id);
    final existing = existingIdx >= 0 ? _transfers[existingIdx] : null;
    final preservedLocal = existing?.localPath;
    final preservedName = (existing != null &&
            existing.localPath != null &&
            existing.localPath!.isNotEmpty &&
            existing.name.isNotEmpty)
        ? existing.name
        : item.name;
    if (existingIdx >= 0) _transfers.removeAt(existingIdx);
    _transfers.insert(
      0,
      item.copyWith(name: preservedName, localPath: item.localPath ?? preservedLocal),
    );
    _saveTransferHistory();
  }

  void _saveDeletedTransferIds() {
    while (_deletedTransferIds.length > 500) {
      _deletedTransferIds.remove(_deletedTransferIds.first);
    }
    unawaited(_prefs?.setStringList(
      'deleted_transfer_ids',
      _deletedTransferIds.toList(),
    ));
  }

  void _mergeTransferHistory(List<TransferRecord> remote) {
    final localById = <String, TransferRecord>{};
    for (final t in _transfers) {
      if (t.localPath != null && t.localPath!.isNotEmpty) {
        localById[t.id] = t;
      }
    }
    final merged = <String, TransferRecord>{};
    for (final r in remote) {
      if (_deletedTransferIds.contains(r.id)) continue;
      final prev = localById[r.id];
      final candidate = r.copyWith(
        name: (prev != null && prev.name.isNotEmpty) ? prev.name : r.name,
        localPath: r.localPath ?? prev?.localPath,
      );
      final resolved = _resolveExistingLocalPath(candidate);
      merged[r.id] = resolved != null ? candidate.copyWith(localPath: resolved) : candidate;
    }
    for (final l in _transfers) {
      if (_deletedTransferIds.contains(l.id)) continue;
      merged.putIfAbsent(l.id, () => l);
    }
    final list = merged.values.toList()
      ..sort((a, b) => b.timestamp.compareTo(a.timestamp));
    _transfers = list.take(maxTransferHistory).toList();
    _saveTransferHistory();
  }

  List<TransferTask> get liveTransferTasks => _transferTasks
      .where((t) =>
          t.status == TransferTaskStatus.queued ||
          t.status == TransferTaskStatus.transferring ||
          t.status == TransferTaskStatus.failed)
      .toList();

  void cancelTransferTask(String taskId) {
    final idx = _transferTasks.indexWhere((t) => t.id == taskId);
    final task = idx >= 0 ? _transferTasks[idx] : null;
    _canceledTaskIds.add(taskId);
    _interruptedDownloads.remove(taskId);
    if (task != null && task.remoteId.isNotEmpty) {
      _canceledTaskIds.add(task.remoteId);
    }
    _activeHttpClients.remove(taskId)?.close(force: true);
    _cancelCloudTxForTask(taskId);
    if (idx >= 0) {
      _transferTasks.removeAt(idx);
    }
    final cancelId = (task != null && task.remoteId.isNotEmpty) ? task.remoteId : taskId;
    _sendWs({'type': 'transfer_cancel', 'id': cancelId});
    notifyListeners();
    onToast?.call('已取消传输');
  }

  void _handleRemoteTransferCancel(String id) {
    _canceledTaskIds.add(id);
    final matching = _transferTasks
        .where((t) => t.id == id || t.remoteId == id || t.id == 'pc_$id')
        .toList();
    for (final t in matching) {
      _canceledTaskIds.add(t.id);
      _interruptedDownloads.remove(t.id);
      _activeHttpClients.remove(t.id)?.close(force: true);
      _cancelCloudTxForTask(t.id);
      _transferTasks.removeWhere((x) => x.id == t.id);
    }
    _transfers.removeWhere((t) => t.id == id && (t.localPath == null || !File(t.localPath!).existsSync()));
    _saveTransferHistory();
    notifyListeners();
  }

  void dismissTransferTask(String id) {
    _interruptedDownloads.remove(id);
    _transferTasks.removeWhere((t) => t.id == id);
    notifyListeners();
  }

  void clearFinishedTransferTasks() {
    _transferTasks.removeWhere((t) =>
        t.status == TransferTaskStatus.completed ||
        t.status == TransferTaskStatus.failed);
    notifyListeners();
  }

  void _updateTransferTask(String id, TransferTask Function(TransferTask) transform) {
    final idx = _transferTasks.indexWhere((t) => t.id == id);
    if (idx < 0) return;
    _transferTasks[idx] = transform(_transferTasks[idx]);
    notifyListeners();
  }

  void _trimTransferTasks() {
    while (_transferTasks.length > 30) {
      final idx = _transferTasks.lastIndexWhere((t) =>
          t.status == TransferTaskStatus.completed ||
          t.status == TransferTaskStatus.failed);
      if (idx >= 0) {
        _transferTasks.removeAt(idx);
      } else {
        break;
      }
    }
  }

  // Multi-file & photo batch upload (per-file progress + start & completion alerts)
  Future<bool> uploadFile(File file, {String source = 'file'}) async {
    return uploadFiles([file], source: source);
  }

  Future<bool> uploadFiles(List<File> files, {String source = 'file'}) async {
    final host = _activeHost;
    if (!isConnected || host == null) {
      onToast?.call('请先连接电脑');
      return false;
    }
    final validEntries = <(File file, String name, int size)>[];
    int totalBatchBytes = 0;
    for (final f in files) {
      if (!await f.exists()) continue;
      final size = await f.length();
      final name = f.uri.pathSegments.isNotEmpty ? f.uri.pathSegments.last : 'file.bin';
      validEntries.add((f, name, size));
      totalBatchBytes += size;
    }
    if (validEntries.isEmpty) return false;

    final batchId = _generateId().substring(0, 12);
    final batchCount = validEntries.length;
    final tasks = <TransferTask>[];
    for (int i = 0; i < validEntries.length; i++) {
      final (file, name, size) = validEntries[i];
      final task = TransferTask(
        id: '${batchId}_$i',
        name: name,
        direction: 'phone_to_pc',
        source: source,
        totalBytes: size,
        status: TransferTaskStatus.queued,
        localPath: file.path,
      );
      tasks.add(task);
    }
    // Insert in reverse so first file appears at top
    for (final t in tasks.reversed) {
      _transferTasks.insert(0, t);
    }
    _trimTransferTasks();
    notifyListeners();

    final kindLabel = source == 'photo' ? '照片' : source == 'scan' ? '文档' : '文件';
    final startTitle = batchCount > 1 ? '正在发送 $batchCount 个$kindLabel到电脑' : '正在发送$kindLabel到电脑';
    final startBody = batchCount > 1
        ? '${validEntries.first.$2} 等 $batchCount 项 (${formatBytes(totalBatchBytes)})'
        : '${validEntries.first.$2} (${formatBytes(validEntries.first.$3)})';
    onToast?.call('$startTitle：$startBody');
    unawaited(NativeBridge.showAlert(title: startTitle, body: startBody, vibrate: true));

    int nextIdx = 0;
    int okCount = 0;
    int failCount = 0;

    Future<void> worker() async {
      while (true) {
        final i = nextIdx++;
        if (i >= validEntries.length) break;
        final (file, name, total) = validEntries[i];
        final taskId = tasks[i].id;
        final ok = await _uploadSingleTask(
          host: host,
          file: file,
          name: name,
          total: total,
          source: source,
          batchId: batchId,
          batchCount: batchCount,
          taskId: taskId,
        );
        if (ok) {
          okCount++;
        } else {
          failCount++;
        }
      }
    }

    final workerCount = min(2, validEntries.length);
    await Future.wait(List.generate(workerCount, (_) => worker()));

    final doneTitle = failCount == 0
        ? (batchCount > 1 ? '已发送 $okCount 个$kindLabel到电脑' : '$kindLabel已发送到电脑')
        : '发送完成（成功 $okCount，失败 $failCount）';
    final doneBody = batchCount > 1
        ? '${validEntries.first.$2} 等共 ${formatBytes(totalBatchBytes)}'
        : '${validEntries.first.$2} (${formatBytes(validEntries.first.$3)})';
    onToast?.call(doneTitle);
    unawaited(NativeBridge.showAlert(title: doneTitle, body: doneBody, vibrate: true));
    return failCount == 0;
  }

  Future<bool> _uploadSingleTask({
    required PairedHost host,
    required File file,
    required String name,
    required int total,
    required String source,
    required String batchId,
    required int batchCount,
    required String taskId,
  }) async {
    if (isCloudConnected && _wanControl != null) {
      return _uploadSingleTaskCloud(
        file: file,
        name: name,
        total: total,
        source: source,
        batchId: batchId,
        batchCount: batchCount,
        taskId: taskId,
      );
    }
    _updateTransferTask(taskId, (t) => t.copyWith(status: TransferTaskStatus.transferring));
    final uri = Uri(
      scheme: 'http',
      host: host.ip,
      port: host.port,
      path: '/api/files/upload',
      queryParameters: {
        'name': name,
        'source': source,
        'batchId': batchId,
        'batchCount': '$batchCount',
      },
    );
    if (_canceledTaskIds.contains(taskId)) return false;
    _acquireTransferWakeLock(name);
    final client = HttpClient();
    _activeHttpClients[taskId] = client;
    try {
      final req = await client.postUrl(uri);
      req.headers.set('Authorization', 'Bearer ${host.token}');
      req.contentLength = total;
      int sent = 0;
      int lastNotifyMs = 0;
      final sw = Stopwatch()..start();
      await for (final chunk in file.openRead()) {
        if (_canceledTaskIds.contains(taskId)) {
          client.close(force: true);
          return false;
        }
        req.add(chunk);
        sent += chunk.length;
        final nowMs = sw.elapsedMilliseconds;
        if (nowMs - lastNotifyMs >= 80 || sent >= total) {
          lastNotifyMs = nowMs;
          final secs = max(0.05, nowMs / 1000.0);
          _updateTransferTask(
            taskId,
            (t) => t.copyWith(
              transferredBytes: sent,
              bytesPerSec: sent / secs,
              status: TransferTaskStatus.transferring,
            ),
          );
        }
      }
      final resp = await req.close();
      final body = await resp.transform(utf8.decoder).join();
      if (resp.statusCode == 200) {
        try {
          final parsed = jsonDecode(body);
          if (parsed is Map<String, dynamic> && parsed['id'] != null) {
            final rid = parsed['id'].toString();
            final idx = _transfers.indexWhere((t) => t.id == rid);
            if (idx >= 0) {
              _transfers[idx] = _transfers[idx].copyWith(localPath: file.path);
              _saveTransferHistory();
            } else {
              _upsertTransferHistory(TransferRecord(
                id: rid,
                direction: 'phone_to_pc',
                name: parsed['name']?.toString() ?? name,
                size: total,
                mime: '',
                timestamp: DateTime.now().millisecondsSinceEpoch,
                source: source,
                downloadUrl: '/api/files/$rid',
                thumbUrl: '/api/files/$rid/thumb',
                localPath: file.path,
              ));
            }
          }
        } catch (_) {}
        _updateTransferTask(
          taskId,
          (t) => t.copyWith(
            transferredBytes: total,
            status: TransferTaskStatus.completed,
            localPath: file.path,
          ),
        );
        return true;
      }
      _updateTransferTask(
        taskId,
        (t) => t.copyWith(status: TransferTaskStatus.failed, error: body),
      );
      return false;
    } catch (e) {
      if (_canceledTaskIds.contains(taskId)) return false;
      _updateTransferTask(
        taskId,
        (t) => t.copyWith(status: TransferTaskStatus.failed, error: e.toString()),
      );
      return false;
    } finally {
      _activeHttpClients.remove(taskId);
      client.close(force: true);
      _releaseTransferWakeLock();
    }
  }

  Future<bool> _uploadSingleTaskCloud({
    required File file,
    required String name,
    required int total,
    required String source,
    required String batchId,
    required int batchCount,
    required String taskId,
  }) async {
    if (_canceledTaskIds.contains(taskId)) return false;
    final cloud = _wanControl;
    if (cloud == null || !cloud.isOpen) {
      _updateTransferTask(taskId, (t) => t.copyWith(status: TransferTaskStatus.failed, error: '云端未连接'));
      return false;
    }
    _updateTransferTask(taskId, (t) => t.copyWith(status: TransferTaskStatus.transferring));
    _acquireTransferWakeLock(name);

    final txId = 'cu${++_cloudTxSeq}';
    final tx = _CloudUploadTx(txId);
    _cloudUploads[txId] = tx;
    _activeCloudTxByTaskId[taskId] = txId;

    try {
      cloud.sendJson({
        'type': 'cloud_file_put',
        'txId': txId,
        'name': name,
        'size': total,
        'source': source,
        'batchId': batchId,
        'batchCount': batchCount,
      });

      final ready = await tx.readyCompleter.future.timeout(const Duration(seconds: 15));
      if (ready['ok'] != true) {
        throw HttpException(ready['error']?.toString() ?? '电脑拒绝接收文件');
      }
      final chunkSize = ((ready['chunkSize'] as num?)?.toInt() ?? 65536).clamp(16384, 262144);
      final window = ((ready['window'] as num?)?.toInt() ?? 8).clamp(2, 16);

      int seq = 0;
      int sent = 0;
      int lastNotifyMs = 0;
      final sw = Stopwatch()..start();
      final pending = BytesBuilder(copy: false);

      Future<void> flushBlock(Uint8List block) async {
        final nextSeq = ++seq;
        while (nextSeq - tx.ackedSeq > window) {
          if (tx.aborted || _canceledTaskIds.contains(taskId) || !cloud.isOpen) {
            throw HttpException(tx.abortReason ?? '传输已取消');
          }
          tx.ackWaiter ??= Completer<void>();
          await tx.ackWaiter!.future.timeout(const Duration(seconds: 30));
        }
        if (tx.aborted || _canceledTaskIds.contains(taskId) || !cloud.isOpen) {
          throw HttpException(tx.abortReason ?? '传输已取消');
        }
        if (!cloud.sendFileChunk(txId: txId, chunkSeq: nextSeq, data: block)) {
          throw const HttpException('云端通道已断开');
        }
        sent += block.length;
        final nowMs = sw.elapsedMilliseconds;
        if (nowMs - lastNotifyMs >= 80 || sent >= total) {
          lastNotifyMs = nowMs;
          final secs = max(0.05, nowMs / 1000.0);
          _updateTransferTask(
            taskId,
            (t) => t.copyWith(
              transferredBytes: sent,
              bytesPerSec: sent / secs,
              status: TransferTaskStatus.transferring,
            ),
          );
        }
      }

      await for (final raw in file.openRead()) {
        if (tx.userCanceled || _canceledTaskIds.contains(taskId)) {
          cloud.sendJson({'type': 'cloud_file_cancel', 'txId': txId});
          return false;
        }
        if (tx.aborted) {
          throw HttpException(tx.abortReason ?? '云端上传中断');
        }
        pending.add(raw);
        while (pending.length >= chunkSize) {
          final all = pending.takeBytes();
          await flushBlock(Uint8List.sublistView(all, 0, chunkSize));
          if (all.length > chunkSize) {
            pending.add(Uint8List.sublistView(all, chunkSize));
          }
        }
      }
      if (pending.isNotEmpty) {
        await flushBlock(pending.takeBytes());
      }

      cloud.sendJson({
        'type': 'cloud_file_end',
        'txId': txId,
        'ok': true,
        'total': total,
      });

      final done = await tx.doneCompleter.future.timeout(const Duration(seconds: 30));
      if (done['ok'] == true) {
        final rid = done['id']?.toString() ?? '';
        if (rid.isNotEmpty) {
          final idx = _transfers.indexWhere((t) => t.id == rid);
          if (idx >= 0) {
            _transfers[idx] = _transfers[idx].copyWith(localPath: file.path);
            _saveTransferHistory();
          } else {
            _upsertTransferHistory(TransferRecord(
              id: rid,
              direction: 'phone_to_pc',
              name: done['name']?.toString() ?? name,
              size: total,
              mime: '',
              timestamp: DateTime.now().millisecondsSinceEpoch,
              source: source,
              downloadUrl: '/api/files/$rid',
              thumbUrl: '/api/files/$rid/thumb',
              localPath: file.path,
            ));
          }
        }
        _updateTransferTask(
          taskId,
          (t) => t.copyWith(
            transferredBytes: total,
            status: TransferTaskStatus.completed,
            localPath: file.path,
          ),
        );
        return true;
      }
      throw HttpException(done['error']?.toString() ?? '云端上传失败');
    } catch (e) {
      if (tx.userCanceled || _canceledTaskIds.contains(taskId)) return false;
      _updateTransferTask(
        taskId,
        (t) => t.copyWith(status: TransferTaskStatus.failed, error: e.toString()),
      );
      return false;
    } finally {
      _cloudUploads.remove(txId);
      _activeCloudTxByTaskId.remove(taskId);
      _releaseTransferWakeLock();
    }
  }

  void handleIncomingOffersForTest(List<TransferRecord> items) =>
      _handleIncomingOffers(items);

  void _handleIncomingOffers(List<TransferRecord> items) {
    if (items.isEmpty) return;
    int totalBytes = 0;
    for (final item in items) {
      totalBytes += item.size;
      _upsertTransferHistory(item);
    }

    final count = items.length;
    final body = count > 1
        ? '${items.first.name} 等 $count 项 (${formatBytes(totalBytes)})'
        : '${items.first.name} (${formatBytes(items.first.size)})';

    if (!_autoAcceptFiles) {
      notifyListeners();
      final waitTitle = count > 1 ? '电脑发来 $count 个文件（待手动接收）' : '电脑发来文件（待手动接收）';
      onToast?.call('$waitTitle：$body');
      unawaited(NativeBridge.showAlert(title: waitTitle, body: body, vibrate: true));
      return;
    }

    final tasks = <TransferTask>[];
    for (final item in items) {
      tasks.add(TransferTask(
        id: 'pc_${item.id}',
        name: item.name,
        direction: 'pc_to_phone',
        source: item.source,
        totalBytes: item.size,
        status: TransferTaskStatus.queued,
        remoteId: item.id,
        downloadUrl: item.downloadUrl,
        thumbUrl: item.thumbUrl,
      ));
    }
    for (final t in tasks.reversed) {
      _transferTasks.removeWhere((x) => x.id == t.id);
      _transferTasks.insert(0, t);
    }
    _trimTransferTasks();
    notifyListeners();

    final startTitle = count > 1 ? '电脑正在发送 $count 个文件' : '电脑正在发送文件';
    onToast?.call('$startTitle：$body');
    unawaited(NativeBridge.showAlert(title: startTitle, body: body, vibrate: true));
    unawaited(_downloadBatch(items, tasks, totalBytes));
  }

  Future<void> _downloadBatch(
    List<TransferRecord> items,
    List<TransferTask> tasks,
    int totalBytes,
  ) async {
    int nextIdx = 0;
    int okCount = 0;
    int failCount = 0;
    Future<void> worker() async {
      while (true) {
        final i = nextIdx++;
        if (i >= items.length) break;
        final saved = await _downloadSingleTask(items[i], tasks[i].id);
        if (saved != null) {
          okCount++;
        } else {
          failCount++;
        }
      }
    }

    await Future.wait(List.generate(min(2, items.length), (_) => worker()));
    final count = items.length;
    final doneTitle = failCount == 0
        ? (count > 1 ? '已接收电脑的 $okCount 个文件' : '已收到电脑文件')
        : '接收完成（成功 $okCount，失败 $failCount）';
    final firstIdx = _transfers.indexWhere((t) => t.id == items.first.id);
    final firstDisplayName = firstIdx >= 0 ? _transfers[firstIdx].name : items.first.name;
    final doneBody = count > 1
        ? '$firstDisplayName 等共 ${formatBytes(totalBytes)}'
        : '$firstDisplayName (${formatBytes(items.first.size)})';
    onToast?.call(doneTitle);
    unawaited(NativeBridge.showAlert(title: doneTitle, body: doneBody, vibrate: true));
  }

  Future<bool> isBatteryOptIgnored() => NativeBridge.isIgnoringBatteryOptimizations();

  Future<void> requestBatteryOptIgnore() async {
    await NativeBridge.requestIgnoreBatteryOptimizations();
  }

  int _transferLockCount = 0;

  void _acquireTransferWakeLock(String fileName) {
    _transferLockCount++;
    if (_transferLockCount == 1) {
      unawaited(NativeBridge.startKeepAlive(
        '正在跨端传输文件',
        '息屏保活已开启 · $fileName',
        transferLock: true,
      ));
    }
  }

  void _releaseTransferWakeLock() {
    if (_transferLockCount > 0) _transferLockCount--;
    if (_transferLockCount == 0) {
      if (_keepAlive && isConnected && _activeHost != null) {
        unawaited(NativeBridge.startKeepAlive(
          '已连接 ${_activeHost!.name}',
          '${_activeHost!.ip} · 语音与 AI 提醒在线',
          transferLock: false,
        ));
      } else if (_keepAlive && _autoReconnecting && _activeHost != null) {
        unawaited(NativeBridge.startKeepAlive(
          '正在重连 ${_activeHost!.name}',
          '局域网断开，正在持续尝试自动重连…',
          transferLock: false,
        ));
      } else {
        unawaited(NativeBridge.stopKeepAlive());
      }
    }
  }

  void _resumeInterruptedDownloads() {
    if (_disposed || !isConnected || _interruptedDownloads.isEmpty) return;
    final pending = _interruptedDownloads.entries.toList();
    _interruptedDownloads.clear();
    for (final entry in pending) {
      final taskId = entry.key;
      final item = entry.value;
      if (_canceledTaskIds.contains(taskId) || _canceledTaskIds.contains(item.id)) continue;
      if (_activeDownloadTaskIds.contains(taskId)) continue;
      unawaited(downloadTransfer(item));
    }
  }

  Future<bool> _waitForReconnect(
    Duration timeout,
    bool Function() isCanceled,
  ) async {
    if (isConnected) return true;
    if (isCanceled() || _disposed || _manualDisconnect) return false;
    if (!_autoReconnecting && !_connectInFlight && _activeHost != null) {
      _scheduleReconnect();
    }
    final completer = Completer<bool>();
    Timer? timer;
    late final VoidCallback onChange;
    void finish(bool ok) {
      if (completer.isCompleted) return;
      timer?.cancel();
      removeListener(onChange);
      completer.complete(ok);
    }
    onChange = () {
      if (isCanceled() || _disposed || _manualDisconnect) {
        finish(false);
      } else if (isConnected) {
        finish(true);
      }
    };
    addListener(onChange);
    timer = Timer(timeout, () => finish(isConnected));
    onChange();
    return completer.future;
  }

  Future<String?> downloadTransfer(TransferRecord item) async {
    final taskId = 'pc_${item.id}';
    if (_activeDownloadTaskIds.contains(taskId)) {
      onToast?.call('该文件正在下载中');
      return null;
    }
    _canceledTaskIds.remove(taskId);
    _canceledTaskIds.remove(item.id);
    _interruptedDownloads.remove(taskId);
    final existingIdx = _transferTasks.indexWhere((t) => t.id == taskId);
    if (existingIdx >= 0) {
      _transferTasks[existingIdx] = _transferTasks[existingIdx].copyWith(
        status: TransferTaskStatus.queued,
        bytesPerSec: 0,
        clearError: true,
        clearNote: true,
      );
      notifyListeners();
    } else {
      _transferTasks.insert(
        0,
        TransferTask(
          id: taskId,
          name: item.name,
          direction: 'pc_to_phone',
          source: item.source,
          totalBytes: item.size,
          status: TransferTaskStatus.queued,
          remoteId: item.id,
          downloadUrl: item.downloadUrl,
          thumbUrl: item.thumbUrl,
        ),
      );
      _trimTransferTasks();
      notifyListeners();
    }
    final saved = await _downloadSingleTask(item, taskId);
    if (saved != null) {
      final latestIdx = _transfers.indexWhere((t) => t.id == item.id);
      final displayName = latestIdx >= 0 ? _transfers[latestIdx].name : item.name;
      onToast?.call('已保存到手机：$displayName');
      unawaited(NativeBridge.showAlert(
        title: '已收到电脑文件',
        body: '$displayName (${formatBytes(item.size)})',
        vibrate: true,
      ));
    }
    return saved;
  }

  Future<String?> _downloadSingleTask(TransferRecord item, String taskId) async {
    if (item.downloadUrl.isEmpty) return null;
    if (_canceledTaskIds.contains(taskId) || _canceledTaskIds.contains(item.id)) return null;
    if (!_activeDownloadTaskIds.add(taskId)) return null;

    _acquireTransferWakeLock(item.name);
    final stagingDir = await NativeBridge.getStagingDir();
    final safe = item.name.replaceAll(RegExp(r'[\\/:*?"<>|]'), '_');
    final outPath = '$stagingDir${Platform.pathSeparator}${item.id}_$safe';
    final outFile = File(outPath);

    bool isUserCanceled() =>
        _canceledTaskIds.contains(taskId) || _canceledTaskIds.contains(item.id);

    const maxNoProgressFailures = 6;
    const retryDelays = [1200, 2500, 4000, 6000, 8000, 10000];
    int consecutiveNoProgress = 0;
    Object? lastError;

    try {
      while (true) {
        if (isUserCanceled()) {
          try { if (await outFile.exists()) await outFile.delete(); } catch (_) {}
          return null;
        }
        final host = _activeHost;
        if (host == null) {
          lastError = '未连接到电脑';
          break;
        }

        int existingOffset = 0;
        if (await outFile.exists()) {
          final len = await outFile.length();
          if (len > 0 && (item.size <= 0 || len < item.size)) {
            existingOffset = len;
          } else if (item.size > 0 && len == item.size) {
            existingOffset = len;
          } else {
            try { await outFile.delete(); } catch (_) {}
          }
        }

        // Already completely downloaded in staging on prior attempt
        if (item.size > 0 && existingOffset == item.size) {
          lastError = null;
          break;
        }

        if (!isConnected) {
          _updateTransferTask(
            taskId,
            (t) => t.copyWith(
              transferredBytes: existingOffset,
              bytesPerSec: 0,
              status: TransferTaskStatus.transferring,
              clearError: true,
              note: '等待网络重连，恢复后自动断点续传…',
            ),
          );
          final reconnected = await _waitForReconnect(
            const Duration(seconds: 90),
            isUserCanceled,
          );
          if (isUserCanceled()) {
            try { if (await outFile.exists()) await outFile.delete(); } catch (_) {}
            return null;
          }
          if (!reconnected) {
            lastError = '网络连接超时，恢复网络后将自动续传或点击继续下载';
            _interruptedDownloads[taskId] = item;
            break;
          }
        }

        _updateTransferTask(
          taskId,
          (t) => t.copyWith(
            transferredBytes: existingOffset,
            status: TransferTaskStatus.transferring,
            clearError: true,
            clearNote: true,
          ),
        );

        String? attemptErr;
        if (isCloudConnected && _wanControl != null) {
          attemptErr = await _downloadAttemptViaCloud(
            item: item,
            taskId: taskId,
            outFile: outFile,
            existingOffset: existingOffset,
          );
        } else if (_transportMode == HubTransportMode.lan && isConnected) {
          attemptErr = await _downloadAttemptViaLan(
            host: host,
            item: item,
            taskId: taskId,
            outFile: outFile,
            existingOffset: existingOffset,
          );
        } else {
          attemptErr = '连接已断开，等待重连';
        }

        if (attemptErr == null) {
          lastError = null;
          break;
        }
        if (attemptErr == 'canceled' || isUserCanceled()) {
          try { if (await outFile.exists()) await outFile.delete(); } catch (_) {}
          return null;
        }
        if (attemptErr == 'not_found') {
          _updateTransferTask(
            taskId,
            (t) => t.copyWith(
              status: TransferTaskStatus.failed,
              bytesPerSec: 0,
              error: '电脑端文件不可用',
              clearNote: true,
            ),
          );
          return null;
        }

        int afterOffset = existingOffset;
        try {
          if (await outFile.exists()) afterOffset = await outFile.length();
        } catch (_) {}

        if (afterOffset > existingOffset) {
          consecutiveNoProgress = 0;
        } else {
          consecutiveNoProgress++;
        }

        lastError = attemptErr;
        if (consecutiveNoProgress >= maxNoProgressFailures) {
          _interruptedDownloads[taskId] = item;
          break;
        }

        final delayMs = retryDelays[(consecutiveNoProgress > 0 ? consecutiveNoProgress - 1 : 0)
            .clamp(0, retryDelays.length - 1)];
        _updateTransferTask(
          taskId,
          (t) => t.copyWith(
            transferredBytes: afterOffset,
            bytesPerSec: 0,
            status: TransferTaskStatus.transferring,
            note: isConnected
                ? '网络波动，正在断点续传…'
                : '等待网络重连，恢复后自动断点续传…',
          ),
        );

        if (isConnected) {
          await Future.delayed(Duration(milliseconds: delayMs));
        }
      }

      if (lastError != null) {
        _updateTransferTask(
          taskId,
          (t) => t.copyWith(
            status: TransferTaskStatus.failed,
            bytesPerSec: 0,
            error: lastError.toString(),
            clearNote: true,
          ),
        );
        return null;
      }

      // Atomically commit into public root Download/ via MediaStore on Android 10+
      final saved = await NativeBridge.saveToPublicDownloads(
        tempPath: outPath,
        fileName: safe,
        mime: item.mime,
      );
      if (!saved.ok || saved.path == null || saved.path!.isEmpty) {
        try { if (await outFile.exists()) await outFile.delete(); } catch (_) {}
        _updateTransferTask(
          taskId,
          (t) => t.copyWith(
            status: TransferTaskStatus.failed,
            bytesPerSec: 0,
            error: saved.error ?? '保存到 Download 目录失败',
            clearNote: true,
          ),
        );
        return null;
      }
      final finalPath = saved.path!;
      final finalName = (saved.displayName != null && saved.displayName!.isNotEmpty)
          ? saved.displayName!
          : safe;
      _interruptedDownloads.remove(taskId);
      _updateTransferTask(
        taskId,
        (t) => t.copyWith(
          name: finalName,
          transferredBytes: item.size > 0 ? item.size : t.transferredBytes,
          bytesPerSec: 0,
          status: TransferTaskStatus.completed,
          clearError: true,
          clearNote: true,
          localPath: finalPath,
        ),
      );
      final idx = _transfers.indexWhere((t) => t.id == item.id);
      if (idx >= 0) {
        _transfers[idx] = _transfers[idx].copyWith(name: finalName, localPath: finalPath);
        _saveTransferHistory();
      }
      if (finalName != item.name) {
        _sendWs({
          'type': 'transfer_saved',
          'id': item.id,
          'savedName': finalName,
        });
      }
      notifyListeners();
      return finalPath;
    } finally {
      _activeDownloadTaskIds.remove(taskId);
      _releaseTransferWakeLock();
    }
  }

  /// Downloads one attempt over LAN HTTP with Range resume and stall detection.
  Future<String?> _downloadAttemptViaLan({
    required PairedHost host,
    required TransferRecord item,
    required String taskId,
    required File outFile,
    required int existingOffset,
  }) async {
    final uri = Uri.parse('http://${host.ip}:${host.port}${item.downloadUrl}');
    final client = HttpClient()..connectionTimeout = const Duration(seconds: 8);
    _activeHttpClients[taskId] = client;
    IOSink? sink;
    Timer? stallTicker;
    try {
      final req = await client.getUrl(uri);
      req.headers.set('Authorization', 'Bearer ${host.token}');
      if (existingOffset > 0) {
        req.headers.set('Range', 'bytes=$existingOffset-');
      }
      final resp = await req.close().timeout(const Duration(seconds: 15));
      if (resp.statusCode == 410 || resp.statusCode == 404) {
        return 'not_found';
      }
      if (resp.statusCode != 200 && resp.statusCode != 206) {
        return 'HTTP ${resp.statusCode}';
      }
      final resumed = resp.statusCode == 206 && existingOffset > 0;
      int got = resumed ? existingOffset : 0;
      int windowBytes = 0;
      int windowStartMs = 0;
      int lastChunkMs = 0;
      int lastNotifyMs = 0;
      final sw = Stopwatch()..start();
      final fileSink = outFile.openWrite(mode: resumed ? FileMode.append : FileMode.write);
      sink = fileSink;

      stallTicker = Timer.periodic(const Duration(seconds: 2), (_) {
        final silentMs = sw.elapsedMilliseconds - lastChunkMs;
        if (silentMs >= 4000) {
          _updateTransferTask(
            taskId,
            (t) => t.copyWith(
              transferredBytes: got,
              bytesPerSec: 0,
              note: '网络波动，等待数据…',
            ),
          );
        }
      });

      await for (final chunk in resp.timeout(const Duration(seconds: 15))) {
        if (_canceledTaskIds.contains(taskId) || _canceledTaskIds.contains(item.id)) {
          await fileSink.close();
          sink = null;
          return 'canceled';
        }
        fileSink.add(chunk);
        got += chunk.length;
        windowBytes += chunk.length;
        final nowMs = sw.elapsedMilliseconds;
        lastChunkMs = nowMs;
        if (nowMs - lastNotifyMs >= 100 || (item.size > 0 && got >= item.size)) {
          final dtSecs = max(0.1, (nowMs - windowStartMs) / 1000.0);
          final speed = windowBytes / dtSecs;
          if (nowMs - windowStartMs >= 2000) {
            windowBytes = 0;
            windowStartMs = nowMs;
          }
          lastNotifyMs = nowMs;
          _updateTransferTask(
            taskId,
            (t) => t.copyWith(
              transferredBytes: got,
              bytesPerSec: speed,
              status: TransferTaskStatus.transferring,
              clearNote: true,
            ),
          );
        }
      }
      await fileSink.flush();
      await fileSink.close();
      sink = null;

      if (item.size > 0 && got < item.size) {
        return '连接提前断开，准备断点续传';
      }
      return null;
    } catch (e) {
      try { await sink?.flush(); } catch (_) {}
      try { await sink?.close(); } catch (_) {}
      if (_canceledTaskIds.contains(taskId) || _canceledTaskIds.contains(item.id)) {
        return 'canceled';
      }
      return e.toString();
    } finally {
      stallTicker?.cancel();
      _activeHttpClients.remove(taskId);
      client.close(force: true);
    }
  }

  /// Downloads one attempt (with optional resume [existingOffset]) over the E2EE CloudHub control tunnel.
  /// Returns null on success, 'canceled', 'not_found', or a transient error string for retry/resume.
  Future<String?> _downloadAttemptViaCloud({
    required TransferRecord item,
    required String taskId,
    required File outFile,
    required int existingOffset,
  }) async {
    final cloud = _wanControl;
    if (cloud == null || !cloud.isOpen) return '云端连接未就绪';

    final txId = 'cd${++_cloudTxSeq}';
    final tx = _CloudDownloadTx(txId);
    _cloudDownloads[txId] = tx;
    _activeCloudTxByTaskId[taskId] = txId;

    IOSink? sink;
    Timer? stallTicker;
    final sw = Stopwatch()..start();
    int lastChunkMs = 0;

    bool isUserCanceled() =>
        tx.userCanceled || _canceledTaskIds.contains(taskId) || _canceledTaskIds.contains(item.id);

    try {
      cloud.sendJson({
        'type': 'cloud_file_get',
        'txId': txId,
        'fileId': item.id,
        'offset': existingOffset,
        'thumb': false,
      });

      final meta = await tx.metaCompleter.future.timeout(const Duration(seconds: 15));
      if (isUserCanceled()) return 'canceled';
      if (meta['ok'] != true) {
        final status = (meta['status'] as num?)?.toInt() ?? 0;
        if (status == 404 || status == 410) return 'not_found';
        return meta['error']?.toString() ?? '云端文件不可用';
      }

      final totalSize = (meta['size'] as num?)?.toInt() ?? item.size;
      final serverOffset = (meta['offset'] as num?)?.toInt() ?? 0;
      final resumed = serverOffset > 0 && serverOffset == existingOffset;
      int got = resumed ? existingOffset : 0;
      int windowBytes = 0;
      int windowStartMs = sw.elapsedMilliseconds;
      int expectedSeq = 1;
      int chunksSinceAck = 0;
      int lastNotifyMs = 0;
      lastChunkMs = sw.elapsedMilliseconds;

      final fileSink = outFile.openWrite(mode: resumed ? FileMode.append : FileMode.write);
      sink = fileSink;

      stallTicker = Timer.periodic(const Duration(seconds: 2), (_) {
        if (tx.aborted) return;
        final silentMs = sw.elapsedMilliseconds - lastChunkMs;
        if (silentMs >= 15000) {
          tx.abort('连接卡顿，正在断点续传', byUser: false);
          cloud.sendJson({'type': 'cloud_file_cancel', 'txId': txId});
        } else if (silentMs >= 4000) {
          _updateTransferTask(
            taskId,
            (t) => t.copyWith(
              transferredBytes: got,
              bytesPerSec: 0,
              note: '网络波动，等待数据…',
            ),
          );
        }
      });

      tx.onChunk = (seq, data) {
        if (tx.aborted) return;
        final nowMs = sw.elapsedMilliseconds;
        lastChunkMs = nowMs;
        if (_canceledTaskIds.contains(taskId) || _canceledTaskIds.contains(item.id)) {
          tx.abort('canceled', byUser: true);
          cloud.sendJson({'type': 'cloud_file_cancel', 'txId': txId});
          return;
        }
        if (seq != expectedSeq) {
          tx.abort('分片序号异常 ($seq != $expectedSeq)', byUser: false);
          cloud.sendJson({'type': 'cloud_file_cancel', 'txId': txId});
          return;
        }
        expectedSeq++;
        fileSink.add(data);
        got += data.length;
        windowBytes += data.length;
        chunksSinceAck++;
        if (chunksSinceAck >= 4 || (totalSize > 0 && got >= totalSize)) {
          chunksSinceAck = 0;
          cloud.sendJson({'type': 'cloud_file_ack', 'txId': txId, 'ackedSeq': seq});
        }
        if (nowMs - lastNotifyMs >= 100 || (totalSize > 0 && got >= totalSize)) {
          final dtSecs = max(0.1, (nowMs - windowStartMs) / 1000.0);
          final speed = windowBytes / dtSecs;
          if (nowMs - windowStartMs >= 2000) {
            windowBytes = 0;
            windowStartMs = nowMs;
          }
          lastNotifyMs = nowMs;
          _updateTransferTask(
            taskId,
            (t) => t.copyWith(
              transferredBytes: got,
              bytesPerSec: speed,
              status: TransferTaskStatus.transferring,
              clearNote: true,
            ),
          );
        }
      };

      final end = await tx.endCompleter.future;
      await fileSink.flush();
      await fileSink.close();
      sink = null;

      if (isUserCanceled()) return 'canceled';
      if (end['ok'] != true) {
        return end['error']?.toString() ?? tx.abortReason ?? '云端传输中断';
      }
      if (totalSize > 0 && got < totalSize) {
        return '连接提前断开，准备断点续传';
      }
      return null;
    } catch (e) {
      try { await sink?.flush(); } catch (_) {}
      try { await sink?.close(); } catch (_) {}
      if (isUserCanceled()) return 'canceled';
      return e.toString();
    } finally {
      stallTicker?.cancel();
      _cloudDownloads.remove(txId);
      _activeCloudTxByTaskId.remove(taskId);
    }
  }

  String? _resolveExistingLocalPath(TransferRecord item) {
    final p = item.localPath;
    if (p != null && p.isNotEmpty) {
      if (p.startsWith('content://')) return p;
      if (File(p).existsSync()) return p;
    }
    return null;
  }

  Future<void> openTransferFile(TransferRecord item) async {
    String? path = _resolveExistingLocalPath(item);
    if (path != null && path != item.localPath) {
      final idx = _transfers.indexWhere((t) => t.id == item.id);
      if (idx >= 0) {
        _transfers[idx] = _transfers[idx].copyWith(localPath: path);
        _saveTransferHistory();
        notifyListeners();
      }
    }
    if (path == null || path.isEmpty || (!path.startsWith('content://') && !File(path).existsSync())) {
      if (item.downloadUrl.isNotEmpty && isConnected) {
        onToast?.call('正在下载 ${item.name}…');
        path = await downloadTransfer(item);
        if (path == null || path.isEmpty) {
          onToast?.call('下载失败，无法打开文件');
          return;
        }
      } else if (item.downloadUrl.isNotEmpty) {
        onToast?.call('请先连接电脑下载该文件');
        return;
      } else {
        onToast?.call('本地文件不存在或已被移除');
        return;
      }
    }
    final res = await NativeBridge.openFile(path, mime: item.mime);
    if (!res.ok) {
      onToast?.call(res.error ?? '无法打开该文件');
    }
  }

  Future<void> shareTransferFile(TransferRecord item) async {
    String? path = _resolveExistingLocalPath(item);
    if (path == null || path.isEmpty || (!path.startsWith('content://') && !File(path).existsSync())) {
      if (item.downloadUrl.isNotEmpty && isConnected) {
        onToast?.call('正在下载 ${item.name}…');
        path = await downloadTransfer(item);
        if (path == null || path.isEmpty) {
          onToast?.call('下载失败，无法分享文件');
          return;
        }
      } else {
        onToast?.call('本地文件不存在，请先下载');
        return;
      }
    }
    final res = await NativeBridge.shareFile(path, mime: item.mime);
    if (!res.ok) {
      onToast?.call(res.error ?? '无法分享该文件');
    }
  }

  Future<void> openExternalUrl(String url) async {
    final res = await NativeBridge.openUrl(url);
    if (!res.ok) {
      onToast?.call(res.error ?? '无法打开链接');
    }
  }

  Future<bool> deleteDownloadedFile(
    TransferRecord item, {
    bool removeRecord = false,
  }) async {
    final path = _resolveExistingLocalPath(item) ?? item.localPath;
    if (path != null && path.isNotEmpty) {
      final res = await NativeBridge.deleteFile(path);
      if (!res.ok) {
        onToast?.call(res.error ?? '删除文件失败');
        return false;
      }
    }
    if (removeRecord) {
      _transfers.removeWhere((t) => t.id == item.id);
      _deletedTransferIds.add(item.id);
      _saveDeletedTransferIds();
    } else {
      final idx = _transfers.indexWhere((t) => t.id == item.id);
      if (idx >= 0) {
        _transfers[idx] = _transfers[idx].copyWith(clearLocalPath: true);
      }
    }
    _saveTransferHistory();
    notifyListeners();
    onToast?.call(removeRecord ? '已删除本地文件和记录' : '已从手机删除：${item.name}');
    return true;
  }

  Future<int> deleteTransferRecords(
    Iterable<TransferRecord> items, {
    bool deleteLocalFiles = false,
  }) async {
    final uniqueById = <String, TransferRecord>{};
    for (final item in items) {
      if (item.id.isNotEmpty) {
        uniqueById[item.id] = item;
      }
    }
    if (uniqueById.isEmpty) return 0;

    int deletedFiles = 0;
    int failedFiles = 0;
    if (deleteLocalFiles) {
      final deletedPaths = <String>{};
      for (final item in uniqueById.values) {
        if (item.source == 'text') continue;
        final path = _resolveExistingLocalPath(item) ?? item.localPath;
        if (path == null || path.isEmpty || !deletedPaths.add(path)) continue;
        final res = await NativeBridge.deleteFile(path);
        if (res.ok) {
          deletedFiles++;
        } else {
          failedFiles++;
        }
      }
    }

    final ids = uniqueById.keys.toSet();
    final before = _transfers.length;
    _transfers.removeWhere((t) => ids.contains(t.id));
    final removed = before - _transfers.length;
    _deletedTransferIds.addAll(ids);
    _saveDeletedTransferIds();
    _saveTransferHistory();
    notifyListeners();

    if (deleteLocalFiles) {
      if (failedFiles > 0) {
        onToast?.call('已删 $removed 条记录、$deletedFiles 个文件（$failedFiles 个失败）');
      } else if (deletedFiles > 0) {
        onToast?.call('已删除 $removed 条记录和 $deletedFiles 个手机本地文件');
      } else {
        onToast?.call('已删除 $removed 条记录');
      }
    } else {
      onToast?.call(removed == 1 ? '已仅删除记录' : '已删除 $removed 条记录');
    }
    return removed;
  }

  // AI Sessions
  void markAiRead() {
    _aiUnread = 0;
    _sendWs({'type': 'mark_ai_read'});
    notifyListeners();
    onToast?.call('已同步全部已读');
  }

  // Remote PC Controls
  void setPcVolume(int value) {
    _pcVolume = value.clamp(0, 100);
    _sendWs({'type': 'set_volume', 'value': _pcVolume});
    notifyListeners();
  }

  Future<void> runRemote(String action, {String payload = ''}) async {
    final host = _activeHost;
    if (!isConnected || host == null) {
      onToast?.call('请先连接电脑');
      return;
    }
    if (isCloudConnected) {
      if (action == 'screenshot') {
        onToast?.call('云端模式下请直接点击「进入远程桌面」查看画面');
        return;
      }
      final reqId = 'r${++_remoteReqSeq}';
      final completer = Completer<Map<String, dynamic>>();
      _pendingRemoteRpc[reqId] = completer;
      _sendWs({
        'type': 'remote',
        'action': action,
        'payload': payload,
        'reqId': reqId,
      });
      try {
        final res = await completer.future.timeout(const Duration(seconds: 8));
        final dm = res['displayMode']?.toString();
        if (dm != null && dm.isNotEmpty && dm != _pcDisplayMode) {
          _pcDisplayMode = dm;
          notifyListeners();
        }
        onToast?.call(res['message']?.toString() ?? '已执行');
      } catch (_) {
        _pendingRemoteRpc.remove(reqId);
        onToast?.call('云端控制指令响应超时');
      }
      return;
    }
    try {
      final res = await _postJson(
        host.ip,
        host.port,
        '/api/remote',
        {'action': action, 'payload': payload},
        token: host.token,
      );
      final dm = res['displayMode']?.toString();
      if (dm != null && dm.isNotEmpty && dm != _pcDisplayMode) {
        _pcDisplayMode = dm;
        notifyListeners();
      }
      onToast?.call(res['message']?.toString() ?? '已执行');
    } catch (e) {
      onToast?.call('控制指令发送失败：$e');
    }
  }

  Future<AiSessionActivitySnapshot?> fetchAiSessionActivity(
    String sessionKey, {
    int limit = 45,
    String filter = 'all',
  }) async {
    if (!isConnected || sessionKey.isEmpty) return null;
    final reqId = 'sa${++_remoteReqSeq}';
    final completer = Completer<Map<String, dynamic>>();
    _pendingRemoteRpc[reqId] = completer;
    _sendWs({
      'type': 'session_activity',
      'key': sessionKey,
      'limit': limit,
      'filter': filter,
      'reqId': reqId,
    });
    try {
      final res = await completer.future.timeout(const Duration(seconds: 8));
      return AiSessionActivitySnapshot.fromJson(res);
    } catch (_) {
      _pendingRemoteRpc.remove(reqId);
      return null;
    }
  }

  Future<String?> _uploadSessionAttachmentLan(PairedHost host, File file, String name) async {
    final uri = Uri(
      scheme: 'http',
      host: host.ip,
      port: host.port,
      path: '/api/sessions/upload',
      queryParameters: {'name': name},
    );
    final client = HttpClient()..connectionTimeout = const Duration(seconds: 6);
    try {
      final len = await file.length();
      if (len <= 0 || len > 30 * 1024 * 1024) return null;
      final req = await client.postUrl(uri);
      req.headers.set('Authorization', 'Bearer ${host.token}');
      req.contentLength = len;
      await req.addStream(file.openRead());
      final resp = await req.close().timeout(const Duration(seconds: 30));
      final raw = await resp.transform(utf8.decoder).join();
      if (resp.statusCode != 200) return null;
      final decoded = jsonDecode(raw);
      if (decoded is Map && decoded['ok'] == true && decoded['path'] is String) {
        return decoded['path'] as String;
      }
      return null;
    } catch (_) {
      return null;
    } finally {
      client.close(force: true);
    }
  }

  Future<List<String>> fetchAiSessionSuggestions(String sessionKey) async {
    if (!isConnected || sessionKey.isEmpty) return const [];
    final reqId = 'sg${++_remoteReqSeq}';
    final completer = Completer<Map<String, dynamic>>();
    _pendingRemoteRpc[reqId] = completer;
    _sendWs({
      'type': 'session_suggest',
      'key': sessionKey,
      'reqId': reqId,
    });
    try {
      final res = await completer.future.timeout(const Duration(seconds: 22));
      if (res['suggestions'] is List) {
        return (res['suggestions'] as List)
            .map((e) => e.toString().trim())
            .where((e) => e.isNotEmpty)
            .toList();
      }
      return const [];
    } catch (_) {
      _pendingRemoteRpc.remove(reqId);
      return const [];
    }
  }

  final Map<String, AiAttachmentPreview> _attachPreviewCache = {};
  final Map<String, Future<AiAttachmentPreview?>> _attachPreviewInFlight = {};
  final Map<String, AiSessionVisual> _visualCache = {};
  final Map<String, Future<AiSessionVisual?>> _visualInFlight = {};

  AiSessionVisual? getCachedAiSessionVisual(String sessionKey, String fileName) {
    return _visualCache['$sessionKey|$fileName'];
  }

  Future<AiSessionVisual?> fetchAiSessionVisual(String sessionKey, String fileName) {
    final cacheKey = '$sessionKey|$fileName';
    final cached = _visualCache[cacheKey];
    if (cached != null) return Future.value(cached);
    final inflight = _visualInFlight[cacheKey];
    if (inflight != null) return inflight;

    final fut = _fetchAiSessionVisualImpl(sessionKey, fileName, cacheKey: cacheKey);
    _visualInFlight[cacheKey] = fut;
    fut.whenComplete(() => _visualInFlight.remove(cacheKey));
    return fut;
  }

  AiLaunchCatalog? _cachedLaunchCatalog;

  Future<AiLaunchCatalog?> fetchAiLaunchCatalog({bool forceRefresh = false}) async {
    if (!forceRefresh && _cachedLaunchCatalog != null) {
      return _cachedLaunchCatalog;
    }
    if (!isConnected) return _cachedLaunchCatalog;
    final reqId = 'slc${++_remoteReqSeq}';
    final completer = Completer<Map<String, dynamic>>();
    _pendingRemoteRpc[reqId] = completer;
    _sendWs({
      'type': 'session_launch_catalog',
      'forceRefresh': forceRefresh,
      'reqId': reqId,
    });
    try {
      final res = await completer.future.timeout(const Duration(seconds: 15));
      if (res['ok'] == true) {
        final cat = AiLaunchCatalog.fromJson(res);
        _cachedLaunchCatalog = cat;
        return cat;
      }
      return _cachedLaunchCatalog;
    } catch (_) {
      _pendingRemoteRpc.remove(reqId);
      return _cachedLaunchCatalog;
    }
  }

  Future<(bool ok, String message, String sessionKey)> launchAiSession({
    required String mode,
    String agent = '',
    String workspacePath = '',
    String workspaceId = '',
    String model = '',
    String effort = '',
    String prompt = '',
  }) async {
    if (!isConnected) return (false, '请先连接电脑 DeskHub', '');
    final reqId = 'sl${++_remoteReqSeq}';
    final completer = Completer<Map<String, dynamic>>();
    _pendingRemoteRpc[reqId] = completer;
    _sendWs({
      'type': 'session_launch',
      'mode': mode,
      'agent': agent,
      'workspacePath': workspacePath,
      'workspaceId': workspaceId,
      'model': model,
      'effort': effort,
      'prompt': prompt,
      'reqId': reqId,
    });
    try {
      final res = await completer.future.timeout(const Duration(seconds: 30));
      final ok = res['ok'] == true;
      final msg = (res['message'] ?? (ok ? '会话已启动' : '启动失败')).toString();
      final key = (res['sessionKey'] ?? '').toString();
      return (ok, msg, key);
    } on TimeoutException {
      _pendingRemoteRpc.remove(reqId);
      return (false, '启动超时，请确认电脑端 DeskHub 已升级并运行', '');
    } catch (e) {
      _pendingRemoteRpc.remove(reqId);
      return (false, '启动失败：$e', '');
    }
  }

  Future<AiSessionVisual?> _fetchAiSessionVisualImpl(
    String sessionKey,
    String fileName, {
    required String cacheKey,
  }) async {
    if (!isConnected || fileName.isEmpty) return null;
    final reqId = 'sv${++_remoteReqSeq}';
    final completer = Completer<Map<String, dynamic>>();
    _pendingRemoteRpc[reqId] = completer;
    _sendWs({
      'type': 'session_visual',
      'key': sessionKey,
      'file': fileName,
      'reqId': reqId,
    });
    try {
      final res = await completer.future.timeout(const Duration(seconds: 15));
      final visual = AiSessionVisual(
        file: fileName,
        ok: res['ok'] == true,
        html: (res['html'] ?? '').toString(),
        size: (res['size'] as num?)?.toInt() ?? 0,
        error: (res['message'] ?? '').toString(),
      );
      if (visual.ok && visual.html.isNotEmpty) {
        if (_visualCache.length > 24) {
          _visualCache.remove(_visualCache.keys.first);
        }
        _visualCache[cacheKey] = visual;
      }
      return visual;
    } catch (_) {
      _pendingRemoteRpc.remove(reqId);
      return null;
    }
  }

  AiAttachmentPreview? getCachedAiAttachmentPreview(String pcPath, {bool full = false}) {
    final key = '${full ? 'F' : 'T'}|$pcPath';
    return _attachPreviewCache[key];
  }

  Future<AiAttachmentPreview?> fetchAiAttachmentPreview(
    String pcPath, {
    bool full = false,
    String? sessionKey,
  }) {
    final cacheKey = '${full ? 'F' : 'T'}|$pcPath';
    final cached = _attachPreviewCache[cacheKey];
    if (cached != null) return Future.value(cached);
    final inflight = _attachPreviewInFlight[cacheKey];
    if (inflight != null) return inflight;

    final fut = _fetchAiAttachmentPreviewImpl(
      pcPath,
      full: full,
      sessionKey: sessionKey,
      cacheKey: cacheKey,
    );
    _attachPreviewInFlight[cacheKey] = fut;
    fut.whenComplete(() => _attachPreviewInFlight.remove(cacheKey));
    return fut;
  }

  Future<AiAttachmentPreview?> _fetchAiAttachmentPreviewImpl(
    String pcPath, {
    required bool full,
    String? sessionKey,
    required String cacheKey,
  }) async {
    if (!isConnected || pcPath.isEmpty) return null;
    final reqId = 'sp${++_remoteReqSeq}';
    final completer = Completer<Map<String, dynamic>>();
    _pendingRemoteRpc[reqId] = completer;
    final payload = <String, dynamic>{
      'type': 'session_attach_preview',
      'path': pcPath,
      'full': full,
      'reqId': reqId,
    };
    if (sessionKey != null && sessionKey.isNotEmpty) {
      payload['sessionKey'] = sessionKey;
    }
    _sendWs(payload);
    try {
      final res = await completer.future.timeout(Duration(seconds: full ? 20 : 12));
      final b64 = (res['dataBase64'] ?? '').toString();
      Uint8List? bytes;
      if (b64.isNotEmpty) {
        try {
          bytes = base64Decode(b64);
        } catch (_) {}
      }
      final preview = AiAttachmentPreview(
        path: pcPath,
        ok: res['ok'] == true,
        isImage: res['isImage'] == true,
        name: (res['name'] ?? '').toString(),
        size: (res['size'] as num?)?.toInt() ?? 0,
        bytes: bytes,
        textSnippet: (res['textSnippet'] ?? '').toString(),
        error: (res['message'] ?? '').toString(),
        isFull: full,
        missing: res['missing'] == true,
      );
      if (preview.ok || preview.missing) {
        if (_attachPreviewCache.length > 64) {
          _attachPreviewCache.remove(_attachPreviewCache.keys.first);
        }
        _attachPreviewCache[cacheKey] = preview;
      }
      return preview;
    } catch (_) {
      _pendingRemoteRpc.remove(reqId);
      return null;
    }
  }

  Future<(String? path, String? error)> _uploadSessionAttachmentChunkedWs(
    File file,
    String name, {
    void Function(double progress)? onProgress,
  }) async {
    const int chunkSize = 128 * 1024; // 128KB raw -> ~171KB base64, well under CloudHub/E2EE frame caps
    const int maxBytes = 20 * 1024 * 1024;
    final len = await file.length();
    if (len <= 0) return (null, '附件为空：$name');
    if (len > maxBytes) return (null, '云端模式下单个附件请小于 20MB：$name');

    final total = (len + chunkSize - 1) ~/ chunkSize;
    final uploadId = '${DateTime.now().microsecondsSinceEpoch}_${++_remoteReqSeq}';
    final raf = await file.open(mode: FileMode.read);
    try {
      String? savedPath;
      for (int idx = 0; idx < total; idx++) {
        if (!isConnected) return (null, '连接已断开，附件上传中断');
        final bytes = await raf.read(chunkSize);
        if (bytes.isEmpty) break;
        final reqId = 'sc${++_remoteReqSeq}';
        final completer = Completer<Map<String, dynamic>>();
        _pendingRemoteRpc[reqId] = completer;
        _sendWs({
          'type': 'session_attach_chunk',
          'uploadId': uploadId,
          'name': name,
          'index': idx,
          'total': total,
          'dataBase64': base64Encode(bytes),
          'reqId': reqId,
        });
        try {
          final res = await completer.future.timeout(const Duration(seconds: 15));
          if (res['ok'] != true) {
            return (null, res['message']?.toString() ?? '附件上传失败');
          }
          onProgress?.call((idx + 1) / total);
          if (res['done'] == true && res['path'] is String) {
            savedPath = res['path'] as String;
          }
        } catch (_) {
          _pendingRemoteRpc.remove(reqId);
          return (null, '云端附件分片上传超时（${idx + 1}/$total）');
        }
      }
      if (savedPath == null || savedPath.isEmpty) {
        return (null, '电脑端未返回附件路径，请确认电脑端已升级到最新版');
      }
      return (savedPath, null);
    } finally {
      await raf.close();
    }
  }

  /// Pre-uploads a single AI session attachment (LAN HTTP fast path -> E2EE chunked WS fallback)
  /// and primes the local image preview cache so sent images render instantaneously with zero re-download.
  Future<(String? path, String? error)> uploadAiSessionAttachment(
    File file, {
    void Function(double progress)? onProgress,
  }) async {
    if (!isConnected) return (null, '请先连接电脑');
    if (!await file.exists()) return (null, '本地文件不存在');
    final len = await file.length();
    final name = file.uri.pathSegments.isNotEmpty ? file.uri.pathSegments.last : 'attachment.bin';
    if (len <= 0) return (null, '文件为空：$name');

    final host = _activeHost;
    String? pcPath;
    if (_transportMode == HubTransportMode.lan && host != null && host.ip.isNotEmpty) {
      if (len > 30 * 1024 * 1024) {
        return (null, '单个附件不能超过 30MB：$name');
      }
      onProgress?.call(0.25);
      pcPath = await _uploadSessionAttachmentLan(host, file, name);
      if (pcPath != null && pcPath.isNotEmpty) {
        onProgress?.call(1.0);
      }
    }

    if (pcPath == null || pcPath.isEmpty) {
      final (chunkedPath, err) = await _uploadSessionAttachmentChunkedWs(
        file,
        name,
        onProgress: onProgress,
      );
      if (chunkedPath == null || chunkedPath.isEmpty) {
        return (null, err ?? '附件上传失败：$name');
      }
      pcPath = chunkedPath;
    }

    // Prime local preview cache for images <= 3MB so the sent bubble displays immediately without round-trip fetch
    final lower = name.toLowerCase();
    final isImg = lower.endsWith('.png') ||
        lower.endsWith('.jpg') ||
        lower.endsWith('.jpeg') ||
        lower.endsWith('.webp') ||
        lower.endsWith('.gif') ||
        lower.endsWith('.bmp');
    if (isImg && len <= 3 * 1024 * 1024) {
      try {
        final localBytes = await file.readAsBytes();
        final thumb = AiAttachmentPreview(
          path: pcPath,
          ok: true,
          isImage: true,
          name: name,
          size: len,
          bytes: localBytes,
          isFull: false,
        );
        final full = AiAttachmentPreview(
          path: pcPath,
          ok: true,
          isImage: true,
          name: name,
          size: len,
          bytes: localBytes,
          isFull: true,
        );
        if (_attachPreviewCache.length > 48) {
          _attachPreviewCache.remove(_attachPreviewCache.keys.first);
        }
        _attachPreviewCache['T|$pcPath'] = thumb;
        _attachPreviewCache['F|$pcPath'] = full;
      } catch (_) {}
    }

    return (pcPath, null);
  }

  Future<(bool ok, String message, AiQueuedMessage? queuedItem)> replyToAiSession(
    String sessionKey,
    String text, {
    bool steerNow = false,
    bool forceQueue = false,
    List<File> attachments = const [],
    List<String> preUploadedPaths = const [],
  }) async {
    final trimmed = text.trim();
    if (!isConnected || sessionKey.isEmpty) {
      return (false, '请先连接电脑', null);
    }
    if (trimmed.isEmpty && attachments.isEmpty && preUploadedPaths.isEmpty) {
      return (false, '请输入回复内容或选择附件', null);
    }

    final uploadedPaths = <String>[...preUploadedPaths];
    for (final f in attachments) {
      final (pcPath, err) = await uploadAiSessionAttachment(f);
      if (pcPath == null || pcPath.isEmpty) {
        return (false, err ?? '附件上传失败', null);
      }
      uploadedPaths.add(pcPath);
    }

    if (trimmed.isEmpty && uploadedPaths.isEmpty) {
      return (false, '附件读取失败，请重试', null);
    }

    final reqId = 'sr${++_remoteReqSeq}';
    final completer = Completer<Map<String, dynamic>>();
    _pendingRemoteRpc[reqId] = completer;
    final payload = <String, dynamic>{
      'type': 'session_reply',
      'key': sessionKey,
      'text': trimmed,
      'now': steerNow,
      if (forceQueue) 'queue': true,
      'reqId': reqId,
    };
    if (uploadedPaths.isNotEmpty) payload['attachmentPaths'] = uploadedPaths;
    _sendWs(payload);
    try {
      final res = await completer.future.timeout(const Duration(seconds: 25));
      final ok = res['ok'] == true;
      final msg = res['message']?.toString() ?? (ok ? '已发送' : '发送失败');
      AiQueuedMessage? queuedItem;
      final rawQueued = res['queuedItem'];
      if (rawQueued is Map) {
        queuedItem = AiQueuedMessage.fromJson(Map<String, dynamic>.from(rawQueued));
      }
      return (ok, msg, queuedItem);
    } catch (_) {
      _pendingRemoteRpc.remove(reqId);
      return (false, '发送超时，请确认电脑端正在运行', null);
    }
  }

  Future<(bool ok, String message)> runAiQueueAction(
    String sessionKey,
    String action, {
    String id = '',
    String text = '',
    List<String> orderedIds = const [],
  }) async {
    if (!isConnected || sessionKey.isEmpty) {
      return (false, '请先连接电脑');
    }
    final reqId = 'qa_${++_remoteReqSeq}_${DateTime.now().millisecondsSinceEpoch}';
    final completer = Completer<Map<String, dynamic>>();
    _pendingRemoteRpc[reqId] = completer;
    final payload = <String, dynamic>{
      'type': 'session_queue_action',
      'key': sessionKey,
      'action': action,
      'reqId': reqId,
    };
    if (id.isNotEmpty) payload['id'] = id;
    if (text.isNotEmpty) payload['text'] = text;
    if (orderedIds.isNotEmpty) payload['orderedIds'] = orderedIds;
    _sendWs(payload);
    try {
      final res = await completer.future.timeout(const Duration(seconds: 25));
      final ok = res['ok'] == true;
      final msg = res['message']?.toString() ?? (ok ? '操作已完成' : '操作失败');
      return (ok, msg);
    } catch (_) {
      _pendingRemoteRpc.remove(reqId);
      return (false, '请求超时，请确认电脑端正在运行');
    }
  }

  Future<AiCompletionResult?> fetchAiCompletions(
    String sessionKey,
    String mode,
    String query, {
    int limit = 28,
  }) async {
    if (!isConnected || sessionKey.isEmpty) return null;
    final reqId = 'cmp_${++_remoteReqSeq}_${DateTime.now().millisecondsSinceEpoch}';
    final completer = Completer<Map<String, dynamic>>();
    _pendingRemoteRpc[reqId] = completer;
    _sendWs({
      'type': 'session_completions',
      'key': sessionKey,
      'mode': mode,
      'query': query,
      'limit': limit,
      'reqId': reqId,
    });
    try {
      final res = await completer.future.timeout(const Duration(seconds: 6));
      return AiCompletionResult.fromJson(res);
    } catch (_) {
      _pendingRemoteRpc.remove(reqId);
      return null;
    }
  }

  // AI Voice Assistant
  Future<void> fetchAssistantInfo() async {
    final host = _activeHost;
    if (!isConnected || host == null) return;
    final client = HttpClient();
    try {
      final req = await client.getUrl(Uri.parse('http://${host.ip}:${host.port}/api/assistant/info'));
      req.headers.set('Authorization', 'Bearer ${host.token}');
      final resp = await req.close();
      if (resp.statusCode == 200) {
        final map = jsonDecode(await resp.transform(utf8.decoder).join());
        if (map is Map<String, dynamic>) {
          _assistantInfo = AssistantInfoModel.fromJson(map);
          notifyListeners();
        }
      }
    } catch (_) {
    } finally {
      client.close(force: true);
    }
  }

  Future<void> sendAssistantVoiceClip(Uint8List pcm16k, {bool playOnPc = true, bool reset = false}) async {
    final host = _activeHost;
    if (!isConnected || host == null) {
      onToast?.call('请先连接电脑');
      return;
    }
    if (pcm16k.length < 4000) {
      onToast?.call('说话时间太短，请按住重试');
      return;
    }
    _assistantBusy = true;
    notifyListeners();
    final client = HttpClient();
    try {
      final uri = Uri(
        scheme: 'http',
        host: host.ip,
        port: host.port,
        path: '/api/assistant/turn',
        queryParameters: {
          'playOnPc': playOnPc ? '1' : '0',
          'reset': reset ? '1' : '0',
        },
      );
      final req = await client.postUrl(uri);
      req.headers.set('Authorization', 'Bearer ${host.token}');
      req.contentLength = pcm16k.length;
      req.add(pcm16k);
      final resp = await req.close();
      final text = await resp.transform(utf8.decoder).join();
      final map = jsonDecode(text);
      if (resp.statusCode == 200 && map is Map<String, dynamic> && map['ok'] == true) {
        _chatHistory.add(ChatTurn(
          question: map['question']?.toString() ?? '(语音提问)',
          answer: map['answer']?.toString() ?? '',
          elapsedMs: (map['elapsedMs'] as num?)?.toInt() ?? 0,
          warning: map['ttsWarning']?.toString(),
        ));
      } else {
        onToast?.call((map is Map ? map['error'] : null)?.toString() ?? 'AI 对话失败');
      }
    } catch (e) {
      onToast?.call('AI 请求异常：$e');
    } finally {
      _assistantBusy = false;
      notifyListeners();
      client.close(force: true);
    }
  }

  void clearChatHistory() {
    _chatHistory.clear();
    notifyListeners();
  }

  void _handleSharedPayload(SharedPayload payload) {
    onRequestTab?.call(1); // Jump to Transfer tab
    if (!isConnected) {
      _pendingSharedPayload = payload;
      onToast?.call('收到系统分享内容，连接电脑后将自动发送');
      if (_connState == HubConnectionState.disconnected && _pairedHosts.isNotEmpty) {
        unawaited(connectHost(_pairedHosts.first, silent: true));
      }
      return;
    }
    _dispatchSharedPayload(payload);
  }

  void _dispatchSharedPayload(SharedPayload payload) {
    if (payload.kind == 'text' && payload.text != null) {
      final text = payload.text!;
      final isUrl = text.startsWith('http://') || text.startsWith('https://');
      unawaited(pushClipboardToPc(
        overrideText: text,
        openUrl: isUrl,
        recordInChat: true,
      ));
    } else if (payload.kind == 'files') {
      final files = payload.paths
          .map((p) => File(p))
          .where((f) => f.existsSync())
          .toList();
      if (files.isEmpty) return;
      final allImages = files.every((f) {
        final lower = f.path.toLowerCase();
        final dot = lower.lastIndexOf('.');
        final ext = dot >= 0 ? lower.substring(dot + 1) : '';
        return const {'png', 'jpg', 'jpeg', 'webp', 'gif', 'bmp', 'heic', 'heif'}.contains(ext);
      });
      unawaited(uploadFiles(files, source: allImages ? 'photo' : 'file'));
    }
  }

  Future<Map<String, dynamic>> _postJson(
    String host,
    int port,
    String path,
    Map<String, dynamic> body, {
    String? token,
  }) async {
    final client = HttpClient()..connectionTimeout = const Duration(seconds: 5);
    try {
      final req = await client.postUrl(Uri.parse('http://$host:$port$path'));
      req.headers.contentType = ContentType.json;
      if (token != null && token.isNotEmpty) {
        req.headers.set('Authorization', 'Bearer $token');
      }
      final bytes = utf8.encode(jsonEncode(body));
      req.contentLength = bytes.length;
      req.add(bytes);
      final resp = await req.close().timeout(const Duration(seconds: 10));
      final raw = await resp.transform(utf8.decoder).join();
      final decoded = jsonDecode(raw);
      return decoded is Map<String, dynamic> ? decoded : {'ok': false, 'error': raw};
    } finally {
      client.close(force: true);
    }
  }

  @override
  void dispose() {
    _disposed = true;
    _pingTimer?.cancel();
    _reconnectTimer?.cancel();
    _wanProbeTimer?.cancel();
    unawaited(_closeSocketOnly());
    discovery.dispose();
    voice.removeListener(_onVoiceChanged);
    voice.dispose();
    themeModeListenable.dispose();
    telemetryTick.dispose();
    rttListenable.dispose();
    super.dispose();
  }
}
