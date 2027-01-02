import 'dart:async';
import 'dart:io';
import 'package:flutter/foundation.dart';
import 'package:flutter/services.dart';
import 'package:path_provider/path_provider.dart';

enum MicroHaptic {
  wheelTick('wheel_tick'),
  tap('tap'),
  doubleTap('double_tap'),
  rightClick('right_click'),
  dragStart('drag_start'),
  dragEnd('drag_end');

  const MicroHaptic(this.wireName);
  final String wireName;
}

class SharedPayload {
  const SharedPayload({required this.kind, this.text, this.paths = const []});
  final String kind; // text | files
  final String? text;
  final List<String> paths;
}

class RemoteImeNativeEvent {
  const RemoteImeNativeEvent({
    required this.kind,
    this.text = '',
    this.count = 0,
  });

  final String kind; // composing | commit | finishComposing | backspace | enter
  final String text;
  final int count;
}

class NativeBridge {
  static const _channel = MethodChannel('com.deskhub.mobile_hub/native');
  static void Function(SharedPayload payload)? _shareHandler;
  static void Function(RemoteImeNativeEvent event)? _remoteImeHandler;

  /// Live Android system IME visibility (true for both docked and floating keyboards
  /// such as WeType in landscape, false immediately when the user collapses the keyboard).
  static final ValueNotifier<bool> imeVisible = ValueNotifier<bool>(false);

  /// Live Android system IME bottom inset in physical pixels (0 when hidden or floating).
  static final ValueNotifier<int> imeBottomPx = ValueNotifier<int>(0);

  /// True while Android's WindowInsetsAnimationCompat is streaming per-frame IME heights.
  static final ValueNotifier<bool> imeAnimating = ValueNotifier<bool>(false);

  /// Reference count of full-screen/heavy modal bottom sheets covering the main shell.
  /// When > 0, the root Scaffold disables resizeToAvoidBottomInset and pauses background
  /// tab tickers so IME animations never relayout or repaint hidden tabs underneath.
  static final ValueNotifier<int> modalOverlayCount = ValueNotifier<int>(0);

  static void beginModalOverlay() {
    modalOverlayCount.value = modalOverlayCount.value + 1;
  }

  static void endModalOverlay() {
    final next = modalOverlayCount.value - 1;
    modalOverlayCount.value = next < 0 ? 0 : next;
  }

  static Future<void> init(void Function(SharedPayload payload) onShared) async {
    _shareHandler = onShared;
    if (!Platform.isAndroid) return;
    _channel.setMethodCallHandler((call) async {
      if (call.method == 'onShared' && call.arguments is Map) {
        final payload = _parseShare(Map<Object?, Object?>.from(call.arguments as Map));
        if (payload != null) _shareHandler?.call(payload);
      } else if (call.method == 'onImeVisibilityChanged' && call.arguments is Map) {
        final args = call.arguments as Map;
        final visible = args['visible'] == true;
        final animating = args['animating'] == true;
        final bottomRaw = args['bottomPx'];
        final bottomPx = bottomRaw is int ? bottomRaw : (bottomRaw is num ? bottomRaw.toInt() : 0);
        imeAnimating.value = animating;
        imeBottomPx.value = (visible || animating) ? bottomPx : 0;
        imeVisible.value = visible;
      } else if (call.method == 'onRemoteImeEvent' && call.arguments is Map) {
        final args = call.arguments as Map;
        final kind = args['kind']?.toString() ?? '';
        final text = args['text']?.toString() ?? '';
        final countRaw = args['count'];
        final count = countRaw is int ? countRaw : (countRaw is num ? countRaw.toInt() : 0);
        if (kind.isNotEmpty) {
          _remoteImeHandler?.call(RemoteImeNativeEvent(kind: kind, text: text, count: count));
        }
      }
    });
    try {
      final initial = await _channel.invokeMethod<Object?>('getInitialShared');
      if (initial is Map) {
        final payload = _parseShare(Map<Object?, Object?>.from(initial));
        if (payload != null) _shareHandler?.call(payload);
      }
    } catch (_) {}
  }

  static SharedPayload? _parseShare(Map<Object?, Object?> map) {
    final kind = map['kind']?.toString() ?? '';
    if (kind == 'text') {
      final text = map['text']?.toString();
      if (text != null && text.isNotEmpty) {
        return SharedPayload(kind: 'text', text: text);
      }
    } else if (kind == 'files') {
      final raw = map['paths'];
      if (raw is List) {
        final paths = raw.map((e) => e.toString()).where((e) => e.isNotEmpty).toList();
        if (paths.isNotEmpty) {
          return SharedPayload(kind: 'files', paths: paths);
        }
      }
    }
    return null;
  }

  static Future<void> startKeepAlive(
    String title,
    String body, {
    bool? transferLock,
  }) async {
    if (!Platform.isAndroid) return;
    try {
      await _channel.invokeMethod('startKeepAlive', {
        'title': title,
        'body': body,
        if (transferLock != null) 'transferLock': transferLock,
      });
    } catch (_) {}
  }

  static Future<void> stopKeepAlive() async {
    if (!Platform.isAndroid) return;
    try {
      await _channel.invokeMethod('stopKeepAlive');
    } catch (_) {}
  }

  static Future<void> setRemoteDesktopLocks(bool active) async {
    if (!Platform.isAndroid) return;
    try {
      await _channel.invokeMethod('setRemoteDesktopLocks', {'active': active});
    } catch (_) {}
  }

  static Future<bool> isIgnoringBatteryOptimizations() async {
    if (!Platform.isAndroid) return true;
    try {
      final ok = await _channel.invokeMethod<bool>('isIgnoringBatteryOptimizations');
      return ok == true;
    } catch (_) {
      return false;
    }
  }

  static Future<void> requestIgnoreBatteryOptimizations() async {
    if (!Platform.isAndroid) return;
    try {
      await _channel.invokeMethod('requestIgnoreBatteryOptimizations');
    } catch (_) {}
  }

  static Future<void> showAlert({
    required String title,
    required String body,
    bool vibrate = true,
  }) async {
    if (!Platform.isAndroid) return;
    try {
      await _channel.invokeMethod('showAlert', {
        'title': title,
        'body': body,
        'vibrate': vibrate,
      });
    } catch (_) {}
  }

  static int _lastWheelHapticMs = 0;

  static Future<void> vibrateLight() async {
    if (Platform.isAndroid) {
      try {
        await _channel.invokeMethod('vibrateLight');
        return;
      } catch (_) {}
    }
    await HapticFeedback.lightImpact();
  }

  /// Whisper-light amplitude/primitive-controlled micro haptic for trackpad & scroll wheel.
  static void haptic(MicroHaptic kind) {
    if (kind == MicroHaptic.wheelTick) {
      final now = DateTime.now().millisecondsSinceEpoch;
      if (now - _lastWheelHapticMs < 42) return;
      _lastWheelHapticMs = now;
    }
    if (Platform.isAndroid) {
      unawaited(_channel.invokeMethod<void>('vibrateHaptic', {'kind': kind.wireName}).catchError((_) {}));
      return;
    }
    if (Platform.isIOS) {
      unawaited(HapticFeedback.selectionClick());
    }
  }

  static Future<String> getDownloadsDir() async {
    if (Platform.isAndroid) {
      try {
        final path = await _channel.invokeMethod<String>('getDownloadsDir');
        if (path != null && path.isNotEmpty) return path;
      } catch (_) {}
    }
    final dir = await getApplicationDocumentsDirectory();
    final target = Directory('${dir.path}${Platform.pathSeparator}MobileHub');
    if (!await target.exists()) await target.create(recursive: true);
    return target.path;
  }

  static Future<String> getStagingDir() async {
    final tmp = await getTemporaryDirectory();
    final target = Directory('${tmp.path}${Platform.pathSeparator}mobilehub_dl');
    if (!await target.exists()) await target.create(recursive: true);
    return target.path;
  }

  static Future<({bool ok, String? path, String? displayName, String? error})> saveToPublicDownloads({
    required String tempPath,
    required String fileName,
    String mime = '',
  }) async {
    if (!Platform.isAndroid) {
      final dir = await getDownloadsDir();
      final dot = fileName.lastIndexOf('.');
      final stem = dot > 0 ? fileName.substring(0, dot) : fileName;
      final ext = dot > 0 ? fileName.substring(dot) : '';
      var actualName = fileName;
      var dst = '$dir${Platform.pathSeparator}$actualName';
      int idx = 1;
      while (await File(dst).exists() && idx < 10000) {
        actualName = '$stem($idx)$ext';
        dst = '$dir${Platform.pathSeparator}$actualName';
        idx++;
      }
      await File(tempPath).copy(dst);
      try {
        await File(tempPath).delete();
      } catch (_) {}
      return (ok: true, path: dst, displayName: actualName, error: null);
    }
    try {
      final res = await _channel.invokeMethod<Object?>('saveToPublicDownloads', {
        'tempPath': tempPath,
        'fileName': fileName,
        'mime': mime,
      });
      if (res is Map) {
        final ok = res['ok'] == true;
        final path = res['path']?.toString();
        final displayName = res['displayName']?.toString();
        final err = res['error']?.toString();
        return (ok: ok, path: path, displayName: displayName, error: err);
      }
      return (ok: false, path: null, displayName: null, error: '写入 Download 目录失败');
    } catch (e) {
      return (ok: false, path: null, displayName: null, error: '写入 Download 目录失败：$e');
    }
  }

  static Future<({bool ok, String? error})> openFile(
    String path, {
    String mime = '',
  }) async {
    if (path.isEmpty) return (ok: false, error: '文件路径为空');
    if (!Platform.isAndroid) {
      return (ok: false, error: '当前平台暂不支持直接打开');
    }
    try {
      final res = await _channel.invokeMethod<Object?>('openFile', {
        'path': path,
        'mime': mime,
      });
      if (res is Map) {
        final ok = res['ok'] == true;
        final err = res['error']?.toString();
        return (ok: ok, error: err);
      }
      return (ok: false, error: '打开文件失败');
    } catch (e) {
      return (ok: false, error: '打开文件失败：$e');
    }
  }

  static Future<({bool ok, String? error})> shareFile(
    String path, {
    String mime = '',
  }) async {
    if (path.isEmpty) return (ok: false, error: '文件路径为空');
    if (!Platform.isAndroid) {
      return (ok: false, error: '当前平台暂不支持分享文件');
    }
    try {
      final res = await _channel.invokeMethod<Object?>('shareFile', {
        'path': path,
        'mime': mime,
      });
      if (res is Map) {
        final ok = res['ok'] == true;
        final err = res['error']?.toString();
        return (ok: ok, error: err);
      }
      return (ok: false, error: '分享文件失败');
    } catch (e) {
      return (ok: false, error: '分享文件失败：$e');
    }
  }

  static Future<({bool ok, String? error})> openUrl(String url) async {
    if (url.isEmpty) return (ok: false, error: '链接为空');
    if (!Platform.isAndroid) {
      return (ok: false, error: '当前平台暂不支持打开链接');
    }
    try {
      final res = await _channel.invokeMethod<Object?>('openUrl', {
        'url': url,
      });
      if (res is Map) {
        final ok = res['ok'] == true;
        final err = res['error']?.toString();
        return (ok: ok, error: err);
      }
      return (ok: false, error: '打开链接失败');
    } catch (e) {
      return (ok: false, error: '打开链接失败：$e');
    }
  }

  static Future<({bool ok, String? error})> deleteFile(String path) async {
    if (path.isEmpty) return (ok: false, error: '文件路径为空');
    if (!Platform.isAndroid) {
      try {
        final f = File(path);
        if (await f.exists()) await f.delete();
        return (ok: true, error: null);
      } catch (e) {
        return (ok: false, error: '删除文件失败：$e');
      }
    }
    try {
      final res = await _channel.invokeMethod<Object?>('deleteFile', {
        'path': path,
      });
      if (res is Map) {
        final ok = res['ok'] == true;
        final err = res['error']?.toString();
        return (ok: ok, error: err);
      }
      return (ok: false, error: '删除文件失败');
    } catch (e) {
      return (ok: false, error: '删除文件失败：$e');
    }
  }

  static Future<bool> showInputMethodPicker() async {
    if (!Platform.isAndroid) return false;
    try {
      final ok = await _channel.invokeMethod<bool>('showInputMethodPicker');
      return ok == true;
    } catch (_) {
      return false;
    }
  }

  static Future<bool> showSoftKeyboard() async {
    if (!Platform.isAndroid) return false;
    try {
      final ok = await _channel.invokeMethod<bool>('showSoftKeyboard');
      return ok == true;
    } catch (_) {
      return false;
    }
  }

  static void setRemoteImeHandler(void Function(RemoteImeNativeEvent event)? handler) {
    _remoteImeHandler = handler;
  }

  static Future<bool> openRemoteIme() async {
    if (!Platform.isAndroid) return false;
    try {
      final ok = await _channel.invokeMethod<bool>('openRemoteIme');
      return ok == true;
    } catch (_) {
      return false;
    }
  }

  static String? _cachedAppVersion;
  static const String _fallbackAppVersion = String.fromEnvironment(
    'APP_VERSION',
    defaultValue: 'v2.0.0 (20000)',
  );

  static Future<String> getAppVersion() async {
    if (_cachedAppVersion != null) return _cachedAppVersion!;
    if (!Platform.isAndroid) {
      return _cachedAppVersion = _fallbackAppVersion;
    }
    try {
      final res = await _channel.invokeMethod<Object?>('getAppVersion');
      if (res is Map) {
        final name = (res['versionName'] ?? '').toString().trim();
        final codeRaw = res['versionCode'];
        final code = codeRaw is int ? codeRaw : (codeRaw is num ? codeRaw.toInt() : 0);
        if (name.isNotEmpty) {
          return _cachedAppVersion = code > 0 ? 'v$name ($code)' : 'v$name';
        }
      }
    } catch (_) {}
    return _cachedAppVersion = _fallbackAppVersion;
  }

  static Future<void> closeRemoteIme() async {
    if (!Platform.isAndroid) return;
    try {
      await _channel.invokeMethod<void>('closeRemoteIme');
    } catch (_) {}
  }

  static Future<({bool ok, String? text, bool canceled, String? error})> launchVoiceRecognition({
    String prompt = '请说话，识别结果将自动输入到电脑',
  }) async {
    if (!Platform.isAndroid) {
      return (ok: false, text: null, canceled: false, error: '当前平台不支持系统语音输入');
    }
    try {
      final res = await _channel.invokeMethod<Object?>('launchVoiceRecognition', {
        'prompt': prompt,
      });
      if (res is Map) {
        return (
          ok: res['ok'] == true,
          text: res['text']?.toString(),
          canceled: res['canceled'] == true,
          error: res['error']?.toString(),
        );
      }
      return (ok: false, text: null, canceled: false, error: '语音识别未返回结果');
    } catch (e) {
      return (ok: false, text: null, canceled: false, error: '无法启动系统语音识别：$e');
    }
  }
}
