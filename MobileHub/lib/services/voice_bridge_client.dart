import 'dart:async';
import 'dart:convert';
import 'dart:io';
import 'dart:math';
import 'dart:typed_data';

import 'package:flutter/foundation.dart';
import 'package:permission_handler/permission_handler.dart';
import 'package:record/record.dart';

class VoiceBridgeClient extends ChangeNotifier {
  static const int sampleRate = 16000;
  static const int barCount = 24;

  static const RecordConfig _streamRecordConfig = RecordConfig(
    encoder: AudioEncoder.pcm16bits,
    sampleRate: sampleRate,
    numChannels: 1,
    echoCancel: false,
    noiseSuppress: false,
    autoGain: false,
    audioInterruption: AudioInterruptionMode.none,
    androidConfig: AndroidRecordConfig(
      audioSource: AndroidAudioSource.voiceRecognition,
      manageBluetooth: false,
    ),
  );

  final AudioRecorder _recorder = AudioRecorder();
  WebSocket? _ws;
  StreamSubscription<Uint8List>? _audioSub;
  StreamSubscription<dynamic>? _wsSub;
  Future<bool>? _connectingFuture;
  Timer? _reconnectTimer;
  Timer? _durationTimer;

  String _host = '';
  int _port = 8765;
  String _token = '';
  bool _socketConnected = false;
  bool _cloudMode = false;
  bool Function(Map<String, dynamic>)? _cloudSendControl;
  bool Function(Uint8List)? _cloudSendPcm;
  bool Function()? _cloudIsOpen;
  bool _starting = false;
  bool _streaming = false;
  bool _handsFreeLocked = false;
  bool _autoCapturing = false;
  bool _muted = false;
  double _gainDb = 0.0; // 0, 3, 6, 9
  String? _error;
  bool _disposed = false;
  bool _controlStartSent = false;
  bool _inBackground = false;
  int _reconnectAttempts = 0;

  int _sessionSeq = 0;
  int? _carryByte;
  int _framesSent = 0;
  int _lastLevelNotifyMs = 0;
  DateTime? _streamingStartedAt;

  final List<double> _levels = List<double>.filled(barCount, 0.08);
  final BytesBuilder _clipBuffer = BytesBuilder(copy: false);
  bool _capturingClip = false;

  bool get socketConnected => _cloudMode ? (_cloudIsOpen?.call() ?? false) : _socketConnected;
  bool get isCloudTransport => _cloudMode;
  bool get starting => _starting;
  bool get streaming => _streaming;
  bool get handsFreeLocked => _handsFreeLocked;
  bool get autoCapturing => _autoCapturing;
  bool get muted => _muted;
  double get gainDb => _gainDb;
  String? get error => _error;
  List<double> get levels => List.unmodifiable(_levels);
  bool get capturingClip => _capturingClip;
  int get framesSent => _framesSent;
  Duration get streamingDuration => _streamingStartedAt == null
      ? Duration.zero
      : DateTime.now().difference(_streamingStartedAt!);

  Future<bool> ensureMicPermission() async {
    final current = await Permission.microphone.status;
    if (current.isGranted) return true;
    final status = await Permission.microphone.request();
    if (!status.isGranted) {
      _error = status.isPermanentlyDenied
          ? '麦克风权限已被拒绝，请在系统设置中开启'
          : '需要麦克风权限才能传输语音';
      _safeNotify();
      return false;
    }
    return true;
  }

  Future<void> attachCloudTransport({
    required bool Function(Map<String, dynamic>) sendControl,
    required bool Function(Uint8List) sendPcm,
    required bool Function() isOpen,
  }) async {
    if (_disposed) return;
    _reconnectTimer?.cancel();
    _reconnectTimer = null;
    _host = '';
    _token = '';
    await _closeSocketOnly();
    _cloudMode = true;
    _cloudSendControl = sendControl;
    _cloudSendPcm = sendPcm;
    _cloudIsOpen = isOpen;
    _error = null;
    _safeNotify();
  }

  void detachCloudTransport() {
    if (!_cloudMode) return;
    _cloudMode = false;
    _cloudSendControl = null;
    _cloudSendPcm = null;
    _cloudIsOpen = null;
    if (_streaming || _starting) {
      unawaited(stopStreaming(sendStopFrame: false));
    }
    _safeNotify();
  }

  void setBackgroundMode(bool bg) {
    if (_inBackground == bg) return;
    _inBackground = bg;
    if (_inBackground) {
      if (!_streaming && !_starting) {
        _reconnectTimer?.cancel();
        _reconnectTimer = null;
      }
    } else {
      _reconnectAttempts = 0;
    }
  }

  void setRemoteError(String message) {
    _error = message;
    _safeNotify();
  }

  Future<bool> connect(String host, int port, {String token = ''}) async {
    if (_disposed) return false;
    if (_cloudMode) {
      _cloudMode = false;
      _cloudSendControl = null;
      _cloudSendPcm = null;
      _cloudIsOpen = null;
    }
    if (_socketConnected && _ws != null && _host == host && _port == port && _token == token) {
      return true;
    }
    if (_connectingFuture != null && _host == host && _port == port && _token == token) {
      return _connectingFuture!;
    }
    _host = host;
    _port = port;
    _token = token;
    _reconnectTimer?.cancel();
    _reconnectTimer = null;
    final future = _connectImpl(host, port, token);
    _connectingFuture = future;
    try {
      return await future;
    } finally {
      if (identical(_connectingFuture, future)) {
        _connectingFuture = null;
      }
    }
  }

  Future<bool> _connectImpl(String host, int port, String token) async {
    await _closeSocketOnly();
    _error = null;
    try {
      final url = 'ws://$host:$port/ws/voice?token=${Uri.encodeQueryComponent(token)}';
      final ws = await WebSocket.connect(
        url,
        headers: token.isNotEmpty ? {'Authorization': 'Bearer $token'} : null,
      ).timeout(const Duration(seconds: 4));
      if (_disposed) {
        try { await ws.close(); } catch (_) {}
        return false;
      }
      ws.pingInterval = const Duration(seconds: 35);
      _ws = ws;
      _socketConnected = true;
      _reconnectAttempts = 0;
      _wsSub = ws.listen(
        (dynamic data) {
          if (data is String && data.contains('"error"')) {
            try {
              final map = jsonDecode(data);
              if (map is Map && map['message'] != null) {
                _error = map['message'].toString();
                _safeNotify();
              }
            } catch (_) {}
          }
        },
        onError: (_) => _handleSocketDrop(ws),
        onDone: () => _handleSocketDrop(ws),
        cancelOnError: true,
      );
      _safeNotify();
      return true;
    } catch (_) {
      _socketConnected = false;
      _error = '语音通道连接失败（$host:$port）';
      _safeNotify();
      return false;
    }
  }

  void _handleSocketDrop(WebSocket dropped) {
    if (!identical(_ws, dropped)) return;
    final wasStreaming = _streaming || _starting;
    _ws = null;
    _socketConnected = false;
    final oldSub = _wsSub;
    _wsSub = null;
    if (oldSub != null) {
      unawaited(oldSub.cancel());
    }
    try {
      unawaited(dropped.close().catchError((_) {}));
    } catch (_) {}
    if (wasStreaming) {
      _error = '语音通道中断，正在自动重连';
      unawaited(stopStreaming(sendStopFrame: false, preserveError: true));
    }
    _safeNotify();
    if (!_disposed && _host.isNotEmpty) {
      if (_inBackground && !wasStreaming) {
        return;
      }
      _reconnectTimer?.cancel();
      const backoffSecs = [1, 2, 5, 10, 20, 30];
      final delay = Duration(
        seconds: backoffSecs[_reconnectAttempts.clamp(0, backoffSecs.length - 1)],
      );
      _reconnectAttempts++;
      _reconnectTimer = Timer(delay, () {
        if (!_disposed && !_socketConnected && _host.isNotEmpty) {
          if (_inBackground && !_streaming && !_starting) return;
          unawaited(connect(_host, _port, token: _token));
        }
      });
    }
  }

  Future<void> _closeSocketOnly() async {
    final sub = _wsSub;
    final ws = _ws;
    _wsSub = null;
    _ws = null;
    _socketConnected = false;
    await sub?.cancel();
    try {
      await ws?.close();
    } catch (_) {}
  }

  Future<void> disconnect() async {
    _reconnectTimer?.cancel();
    _reconnectTimer = null;
    _host = '';
    _token = '';
    _cloudMode = false;
    _cloudSendControl = null;
    _cloudSendPcm = null;
    _cloudIsOpen = null;
    await stopStreaming(sendStopFrame: false);
    await _closeSocketOnly();
    _safeNotify();
  }

  void toggleMute() {
    _muted = !_muted;
    _safeNotify();
  }

  void setGainDb(double db) {
    _gainDb = db.clamp(0.0, 9.0);
    _safeNotify();
  }

  void cycleGain() {
    if (_gainDb < 1) {
      _gainDb = 3.0;
    } else if (_gainDb < 4) {
      _gainDb = 6.0;
    } else {
      _gainDb = 0.0;
    }
    _safeNotify();
  }

  void setHandsFreeLock(bool locked) {
    if (_handsFreeLocked == locked) return;
    _handsFreeLocked = locked;
    _safeNotify();
  }

  Future<bool> startStreaming({
    bool isAutoCapture = false,
    bool handsFree = false,
  }) async {
    if (_disposed) return false;
    if (_streaming) {
      if (handsFree && !_handsFreeLocked) {
        _handsFreeLocked = true;
        _safeNotify();
      }
      return true;
    }
    if (_capturingClip || _starting) return false;

    final seq = ++_sessionSeq;
    _starting = true;
    _error = null;
    _safeNotify();

    Stream<Uint8List>? stream;
    try {
      if (!await ensureMicPermission()) {
        _starting = false;
        _safeNotify();
        return false;
      }
      if (seq != _sessionSeq || _disposed) {
        _starting = false;
        _safeNotify();
        return false;
      }

      if (!_cloudMode && (!_socketConnected || _ws == null) && _host.isNotEmpty) {
        final ok = await connect(_host, _port, token: _token);
        if (!ok) {
          _starting = false;
          _safeNotify();
          return false;
        }
      }
      if (seq != _sessionSeq || _disposed) {
        _starting = false;
        _safeNotify();
        return false;
      }
      final transportReady = _cloudMode ? (_cloudIsOpen?.call() ?? false) : (_ws != null);
      if (!transportReady) {
        _starting = false;
        _error = '请先连接电脑';
        _safeNotify();
        return false;
      }

      // Start microphone capture BEFORE sending `start` so audio streams immediately.
      if (await _recorder.isRecording()) {
        try {
          await _recorder.stop();
        } catch (_) {}
      }
      stream = await _recorder.startStream(_streamRecordConfig);
      final stillReady = _cloudMode ? (_cloudIsOpen?.call() ?? false) : (_ws != null);
      if (seq != _sessionSeq || _disposed || !stillReady) {
        try {
          await _recorder.stop();
        } catch (_) {}
        _starting = false;
        _safeNotify();
        return false;
      }

      _carryByte = null;
      _framesSent = 0;
      _autoCapturing = isAutoCapture;
      _handsFreeLocked = handsFree;
      _streaming = true;
      _starting = false;
      _streamingStartedAt = DateTime.now();
      _controlStartSent = false;

      _durationTimer?.cancel();
      _durationTimer = Timer.periodic(const Duration(seconds: 1), (_) {
        if (_streaming && !_disposed) _safeNotify();
      });

      _audioSub = stream.listen(
        (chunk) {
          final activeReady = _cloudMode ? (_cloudIsOpen?.call() ?? false) : (_ws != null);
          if (!_streaming || !_controlStartSent || !activeReady || seq != _sessionSeq) {
            return;
          }
          try {
            final aligned = _alignEvenPcm(chunk);
            if (aligned.isEmpty) return;
            final processed = _processPcm(aligned);
            _sendAudio(processed);
          } catch (e) {
            debugPrint('VoiceBridgeClient audio chunk error: $e');
          }
        },
        onError: (Object err) {
          if (seq != _sessionSeq) return;
          _error = '录音流异常：$err';
          unawaited(stopStreaming(preserveError: true));
        },
        onDone: () {
          if (seq != _sessionSeq || !_streaming) return;
          unawaited(stopStreaming());
        },
        cancelOnError: false,
      );

      final sent = _sendControl({'type': 'start', 'appCapture': isAutoCapture});
      if (!sent) {
        _error = '语音指令发送失败，请重试';
        await stopStreaming(sendStopFrame: false, preserveError: true);
        return false;
      }
      _controlStartSent = true;
      _safeNotify();
      return true;
    } catch (e) {
      _starting = false;
      _streaming = false;
      _handsFreeLocked = false;
      _autoCapturing = false;
      _streamingStartedAt = null;
      _durationTimer?.cancel();
      _durationTimer = null;
      await _audioSub?.cancel();
      _audioSub = null;
      try {
        if (await _recorder.isRecording()) {
          await _recorder.stop();
        }
      } catch (_) {}
      if (_controlStartSent && (_cloudMode || _ws != null)) {
        _controlStartSent = false;
        _sendControl({'type': 'stop'});
      }
      _error = '无法启动录音：$e';
      _safeNotify();
      return false;
    }
  }

  Future<void> stopStreaming({
    bool sendStopFrame = true,
    bool preserveError = false,
  }) async {
    _sessionSeq++;
    final wasActive = _streaming || _starting;
    final hadSentStart = _controlStartSent;
    _starting = false;
    _streaming = false;
    _handsFreeLocked = false;
    _autoCapturing = false;
    _controlStartSent = false;
    _carryByte = null;
    _streamingStartedAt = null;
    _durationTimer?.cancel();
    _durationTimer = null;
    if (!preserveError) {
      _error = null;
    }

    final sub = _audioSub;
    _audioSub = null;
    await sub?.cancel();
    try {
      if (await _recorder.isRecording()) {
        await _recorder.stop();
      }
    } catch (_) {}

    if ((wasActive || hadSentStart) && sendStopFrame && (_cloudMode || _ws != null)) {
      _sendControl({'type': 'stop'});
    }
    _resetLevels();
    _safeNotify();
  }

  // Dedicated local PCM clip recording for AI Voice Assistant tab
  Future<bool> startClipCapture() async {
    if (_disposed) return false;
    if (_capturingClip) return true;
    if (_streaming || _starting) await stopStreaming();
    if (!await ensureMicPermission()) return false;
    final seq = ++_sessionSeq;
    try {
      _error = null;
      _carryByte = null;
      _clipBuffer.clear();
      if (await _recorder.isRecording()) {
        try {
          await _recorder.stop();
        } catch (_) {}
      }
      final stream = await _recorder.startStream(_streamRecordConfig);
      if (seq != _sessionSeq || _disposed) {
        try {
          await _recorder.stop();
        } catch (_) {}
        return false;
      }
      _capturingClip = true;
      _safeNotify();
      _audioSub = stream.listen(
        (chunk) {
          if (!_capturingClip || seq != _sessionSeq) return;
          try {
            final aligned = _alignEvenPcm(chunk);
            if (aligned.isEmpty) return;
            _updateLevelsFromPcm(aligned);
            if (_clipBuffer.length < sampleRate * 2 * 18) {
              _clipBuffer.add(aligned);
            }
          } catch (e) {
            debugPrint('VoiceBridgeClient clip chunk error: $e');
          }
        },
        onError: (_) => unawaited(stopClipCapture()),
      );
      return true;
    } catch (e) {
      _error = 'AI 语音录音启动失败：$e';
      _safeNotify();
      return false;
    }
  }

  Future<Uint8List> stopClipCapture() async {
    _sessionSeq++;
    _capturingClip = false;
    _carryByte = null;
    final sub = _audioSub;
    _audioSub = null;
    await sub?.cancel();
    try {
      if (await _recorder.isRecording()) {
        await _recorder.stop();
      }
    } catch (_) {}
    _resetLevels();
    _safeNotify();
    return _clipBuffer.takeBytes();
  }

  /// Ensures every PCM16 chunk has an even number of bytes so DeskHub never
  /// rejects a frame with `InvalidDataException`.
  Uint8List _alignEvenPcm(Uint8List chunk) {
    if (chunk.isEmpty) return chunk;
    Uint8List source = chunk;
    if (_carryByte != null) {
      final combined = Uint8List(chunk.length + 1);
      combined[0] = _carryByte!;
      combined.setRange(1, combined.length, chunk);
      _carryByte = null;
      source = combined;
    }
    if (source.length.isOdd) {
      _carryByte = source[source.length - 1];
      return Uint8List.sublistView(source, 0, source.length - 1);
    }
    return source;
  }

  @visibleForTesting
  Uint8List processPcmForTest(Uint8List chunk) {
    final aligned = _alignEvenPcm(chunk);
    if (aligned.isEmpty) return aligned;
    return _processPcm(aligned);
  }

  Uint8List _processPcm(Uint8List chunk) {
    if (_muted) {
      _pushLevel(0.05);
      return Uint8List(chunk.length);
    }
    final gain = _gainDb <= 0 ? 1.0 : pow(10.0, _gainDb / 20.0).toDouble();
    final out = gain == 1.0 ? chunk : Uint8List.fromList(chunk);
    final bd = ByteData.sublistView(out);
    int peak = 0;
    for (int i = 0; i + 1 < out.length; i += 2) {
      int sample = bd.getInt16(i, Endian.little);
      if (gain != 1.0) {
        sample = (sample * gain).round().clamp(-32768, 32767);
        bd.setInt16(i, sample, Endian.little);
      }
      final a = sample.abs();
      if (a > peak) peak = a;
    }
    _pushLevel((sqrt(peak / 32768.0)).clamp(0.06, 1.0));
    return out;
  }

  void _updateLevelsFromPcm(Uint8List chunk) {
    final bd = ByteData.sublistView(chunk);
    int peak = 0;
    for (int i = 0; i + 1 < chunk.length; i += 2) {
      final a = bd.getInt16(i, Endian.little).abs();
      if (a > peak) peak = a;
    }
    _pushLevel((sqrt(peak / 32768.0)).clamp(0.06, 1.0));
  }

  void _pushLevel(double v) {
    for (int i = 0; i < _levels.length - 1; i++) {
      _levels[i] = _levels[i + 1];
    }
    _levels[_levels.length - 1] = v;
    final now = DateTime.now().millisecondsSinceEpoch;
    if (now - _lastLevelNotifyMs >= 40) {
      _lastLevelNotifyMs = now;
      _safeNotify();
    }
  }

  void _resetLevels() {
    for (int i = 0; i < _levels.length; i++) {
      _levels[i] = 0.08;
    }
    _lastLevelNotifyMs = 0;
  }

  bool _sendControl(Map<String, dynamic> body) {
    if (_cloudMode) {
      final send = _cloudSendControl;
      if (send == null || !(_cloudIsOpen?.call() ?? false)) return false;
      final t = body['type']?.toString() ?? '';
      final cloudMsg = <String, dynamic>{
        ...body,
        'type': t == 'start' ? 'voice_start' : (t == 'stop' ? 'voice_stop' : t),
      };
      return send(cloudMsg);
    }
    final ws = _ws;
    if (ws == null || ws.readyState != WebSocket.open) return false;
    try {
      ws.add(jsonEncode(body));
      return true;
    } catch (_) {
      _handleSocketDrop(ws);
      return false;
    }
  }

  void _sendAudio(Uint8List pcm) {
    if (pcm.isEmpty) return;
    if (_cloudMode) {
      final send = _cloudSendPcm;
      if (send == null || !(_cloudIsOpen?.call() ?? false)) return;
      if (send(pcm)) {
        _framesSent++;
      }
      return;
    }
    final ws = _ws;
    if (ws == null || ws.readyState != WebSocket.open) return;
    try {
      ws.add(pcm);
      _framesSent++;
    } catch (_) {
      _handleSocketDrop(ws);
    }
  }

  void _safeNotify() {
    if (!_disposed) {
      notifyListeners();
    }
  }

  @override
  void dispose() {
    _disposed = true;
    _reconnectTimer?.cancel();
    _durationTimer?.cancel();
    unawaited(disconnect());
    _recorder.dispose();
    super.dispose();
  }
}
