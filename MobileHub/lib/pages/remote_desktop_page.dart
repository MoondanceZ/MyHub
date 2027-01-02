import 'dart:async';
import 'dart:math' as math;

import 'package:flutter/material.dart';
import 'package:flutter/services.dart';

import '../models/remote_desktop_models.dart';
import '../services/app_orientation.dart';
import '../services/native_bridge.dart';
import '../services/remote_desktop_controller.dart';
import '../theme/app_theme.dart';
import '../widgets/remote_desktop_ime_bar.dart';
import '../widgets/remote_desktop_keyboard.dart';
import '../widgets/remote_desktop_settings_sheet.dart';
import '../widgets/remote_desktop_virtual_mouse.dart';

enum _ActiveOverlay { none, ime, pcKeyboard }

enum _TwoFingerIntent { undecided, scroll, pinchZoom }

class _ClickRipple {
  _ClickRipple({required this.id, required this.pos, required this.color});
  final int id;
  final Offset pos;
  final Color color;
}

class RemoteDesktopPage extends StatefulWidget {
  const RemoteDesktopPage({
    super.key,
    required this.endpoint,
    this.initialMonitorIndex = 0,
    this.initialMonitors = const [],
    this.initialLandscape = false,
    this.transportFactory,
  });

  final DesktopEndpoint endpoint;
  final int initialMonitorIndex;
  final List<RemoteMonitorInfo> initialMonitors;
  final bool initialLandscape;
  final DesktopTransportFactory? transportFactory;

  @override
  State<RemoteDesktopPage> createState() => _RemoteDesktopPageState();
}

class _RemoteDesktopPageState extends State<RemoteDesktopPage>
    with WidgetsBindingObserver {
  late final RemoteDesktopController _ctrl;

  bool _landscape = false;
  _ActiveOverlay _overlay = _ActiveOverlay.none;
  int _kbInitialTab = 0;

  // Landscape sidebar / quick menu state (inspired by NetEase UU right edge bar)
  bool _sidebarExpanded = true;
  bool _quickActionsOpen = false;

  // Exact rendered height of bottom IME bar / PC keyboard in landscape.
  // Used to push the full-size (unshrunk) desktop canvas straight upward by -height.
  double _overlayHeight = 0.0;

  // Viewport zoom & pan
  double _scale = 1.0;
  Offset _pan = Offset.zero;

  // Raw Listener zero-latency touch state machine (no 300ms GestureDetector arena delay!)
  final GlobalKey<RemoteDesktopVirtualMouseState> _virtualMouseKey = GlobalKey();
  final Set<int> _virtualMousePointers = {};
  final Map<int, Offset> _pointers = {};
  int? _primaryPointer;
  Offset _primaryDownPos = Offset.zero;
  Offset _primaryLastPos = Offset.zero;
  DateTime? _gestureStartAt;
  DateTime? _lastTapUpAt;
  Offset _lastTapUpPos = Offset.zero;
  int _maxPointersInGesture = 0;
  double _gestureTotalMove = 0;
  double _pinchStartDist = 0;
  double _pinchStartScale = 1.0;
  Offset _pinchStartFocal = Offset.zero;
  Offset _pinchLastFocal = Offset.zero;
  bool _pinchEdgeAbsorbed = false;
  _TwoFingerIntent _twoFingerIntent = _TwoFingerIntent.undecided;
  Offset? _scrollTargetNorm;
  bool _scrollTargetSynced = false;
  double _wheelAccumY = 0;
  double _wheelAccumX = 0;
  double _scrollVelY = 0;
  DateTime? _lastTwoFingerMoveAt;
  Timer? _scrollMomentumTimer;
  Timer? _longPressTimer;
  bool _longPressFired = false;
  bool _draggingLeft = false;
  bool _dragLockActive = false;

  // Visual click feedback ripples (isolated ValueNotifier so taps never rebuild video/UI tree)
  final ValueNotifier<List<_ClickRipple>> _ripplesNotifier =
      ValueNotifier<List<_ClickRipple>>(const []);
  int _rippleSeq = 0;

  // Feedback toast pill
  String? _toastText;
  Timer? _toastTimer;

  // Smooth exit rotation guard (prevents PcTab from flashing in landscape on phones)
  bool _exiting = false;
  bool _allowPop = false;
  bool _systemUiRestored = false;
  Completer<void>? _portraitReadyCompleter;

  @override
  void initState() {
    super.initState();
    WidgetsBinding.instance.addObserver(this);
    _landscape = widget.initialLandscape;
    _ctrl = RemoteDesktopController(
      endpoint: widget.endpoint,
      initialMonitorIndex: widget.initialMonitorIndex,
      initialMonitors: widget.initialMonitors,
      transportFactory: widget.transportFactory,
      enableNativeDecoder: widget.transportFactory == null,
    );
    unawaited(_ctrl.start());
    AppOrientation.beginPageOverride();
    _applyOrientation(_landscape);
  }

  @override
  void didChangeAppLifecycleState(AppLifecycleState state) {
    if (!_ctrl.pauseOnBackground) return;
    if (state == AppLifecycleState.paused || state == AppLifecycleState.hidden) {
      _ctrl.setPaused(true);
    } else if (state == AppLifecycleState.resumed) {
      _ctrl.setPaused(false);
    }
  }

  @override
  void didChangeMetrics() {
    final completer = _portraitReadyCompleter;
    if (completer == null || completer.isCompleted) return;
    if (_isViewportPortrait()) {
      completer.complete();
    }
  }

  bool _isViewportPortrait() {
    final views = WidgetsBinding.instance.platformDispatcher.views;
    if (views.isEmpty) return true;
    final size = views.first.physicalSize;
    return size.height >= size.width;
  }

  @override
  void dispose() {
    WidgetsBinding.instance.removeObserver(this);
    _longPressTimer?.cancel();
    _scrollMomentumTimer?.cancel();
    _toastTimer?.cancel();
    if (_portraitReadyCompleter != null && !_portraitReadyCompleter!.isCompleted) {
      _portraitReadyCompleter!.complete();
    }
    if (_dragLockActive || _draggingLeft) {
      _ctrl.sendMouseButton('left', 'up');
    }
    _ripplesNotifier.dispose();
    _ctrl.dispose();
    _restoreSystemUi();
    super.dispose();
  }

  void _applyOrientation(bool landscape) {
    if (landscape) {
      unawaited(SystemChrome.setPreferredOrientations([
        DeviceOrientation.landscapeLeft,
        DeviceOrientation.landscapeRight,
      ]));
      unawaited(SystemChrome.setEnabledSystemUIMode(SystemUiMode.immersiveSticky));
    } else {
      unawaited(SystemChrome.setPreferredOrientations([
        DeviceOrientation.portraitUp,
      ]));
      unawaited(SystemChrome.setEnabledSystemUIMode(SystemUiMode.edgeToEdge));
    }
  }

  void _restoreSystemUi() {
    if (_systemUiRestored) return;
    _systemUiRestored = true;
    unawaited(AppOrientation.endPageOverride());
    unawaited(SystemChrome.setEnabledSystemUIMode(SystemUiMode.edgeToEdge));
  }

  Future<void> _exitRemoteDesktop() async {
    if (_exiting || !mounted) return;
    final needsPortraitBeforePop =
        !AppOrientation.isTablet() && (_landscape || !_isViewportPortrait());
    if (!needsPortraitBeforePop) {
      _restoreSystemUi();
      _allowPop = true;
      Navigator.of(context).pop();
      return;
    }

    final completer = Completer<void>();
    _portraitReadyCompleter = completer;
    setState(() {
      _exiting = true;
      _overlay = _ActiveOverlay.none;
      _quickActionsOpen = false;
      _overlayHeight = 0.0;
    });

    _systemUiRestored = true;
    await Future.wait([
      AppOrientation.endPageOverride(),
      SystemChrome.setEnabledSystemUIMode(SystemUiMode.edgeToEdge),
    ]);

    if (!_isViewportPortrait() && !completer.isCompleted) {
      try {
        await completer.future.timeout(const Duration(milliseconds: 450));
      } catch (_) {}
    }

    if (!mounted) return;
    await WidgetsBinding.instance.endOfFrame;
    if (!mounted) return;
    _allowPop = true;
    Navigator.of(context).pop();
  }

  void _toggleOrientation() {
    setState(() {
      _landscape = !_landscape;
      _scale = 1.0;
      _pan = Offset.zero;
      _quickActionsOpen = false;
      _overlayHeight = 0.0;
    });
    _applyOrientation(_landscape);
    _ctrl.requestKeyFrame();
  }

  void _showToast(String msg) {
    _toastTimer?.cancel();
    if (!mounted) return;
    setState(() => _toastText = msg);
    _toastTimer = Timer(const Duration(milliseconds: 1600), () {
      if (mounted) setState(() => _toastText = null);
    });
  }

  void _spawnRipple(Offset pos, Color color) {
    final id = ++_rippleSeq;
    _ripplesNotifier.value = [
      ..._ripplesNotifier.value,
      _ClickRipple(id: id, pos: pos, color: color),
    ];
    Timer(const Duration(milliseconds: 360), () {
      if (mounted) {
        _ripplesNotifier.value =
            _ripplesNotifier.value.where((r) => r.id != id).toList(growable: false);
      }
    });
  }

  void _openIme() {
    setState(() {
      _overlay = _ActiveOverlay.ime;
      if (_overlayHeight < 1) _overlayHeight = 44.0;
      _quickActionsOpen = false;
    });
  }

  void _openPcKeyboard({int tab = 0}) {
    FocusScope.of(context).unfocus();
    setState(() {
      _overlay = _ActiveOverlay.pcKeyboard;
      _kbInitialTab = tab;
      if (_overlayHeight < 120) _overlayHeight = 196.0;
      _quickActionsOpen = false;
    });
  }

  void _closeOverlay() {
    FocusScope.of(context).unfocus();
    setState(() {
      _overlay = _ActiveOverlay.none;
      _quickActionsOpen = false;
      _overlayHeight = 0.0;
    });
  }

  void _updateOverlayHeight(double height) {
    final next = _overlay == _ActiveOverlay.none ? 0.0 : height;
    if ((next - _overlayHeight).abs() > 0.5 && mounted) {
      setState(() => _overlayHeight = next);
    }
  }

  void _openSettings() {
    _closeOverlay();
    unawaited(showRemoteDesktopSettingsSheet(
      context,
      _ctrl,
      onDisconnect: () => unawaited(_exitRemoteDesktop()),
    ));
  }

  void _toggleDragLock() {
    setState(() => _dragLockActive = !_dragLockActive);
    _ctrl.sendMouseButton('left', _dragLockActive ? 'down' : 'up');
    _showToast(_dragLockActive ? '已按住左键拖拽（再点松开）' : '已松开左键拖拽');
  }

  void _resetZoom() {
    if (_scale == 1.0 && _pan == Offset.zero) return;
    setState(() {
      _scale = 1.0;
      _pan = Offset.zero;
    });
    _showToast('画面已复原 100%');
  }

  String _modeShortLabel(DesktopTouchMode mode) => switch (mode) {
        DesktopTouchMode.virtualMouse => '虚拟鼠标',
        DesktopTouchMode.direct => '直点',
        DesktopTouchMode.trackpad => '触控板',
      };

  // ===== Viewport Coordinate Mapping =====

  Rect _fittedVideoRect(Size boxSize, double aspect) {
    if (boxSize.width <= 0 || boxSize.height <= 0) return Rect.zero;
    final boxAspect = boxSize.width / boxSize.height;
    if (boxAspect > aspect) {
      final h = boxSize.height;
      final w = h * aspect;
      return Rect.fromLTWH((boxSize.width - w) / 2, 0, w, h);
    } else {
      final w = boxSize.width;
      final h = w / aspect;
      return Rect.fromLTWH(0, (boxSize.height - h) / 2, w, h);
    }
  }

  Offset _clampPan(Offset pan, Size boxSize, Rect videoRect, double scale) {
    if (scale <= 1.0) return Offset.zero;
    final contentW = videoRect.width > 1 ? videoRect.width : boxSize.width;
    final contentH = videoRect.height > 1 ? videoRect.height : boxSize.height;
    final maxX = math.max(0.0, (contentW * scale - boxSize.width) / 2);
    final maxY = math.max(0.0, (contentH * scale - boxSize.height) / 2);
    return Offset(pan.dx.clamp(-maxX, maxX), pan.dy.clamp(-maxY, maxY));
  }

  /// Keeps the local virtual cursor inside [RemoteDesktopVirtualMouse.safeTipRect] while
  /// two-finger zooming/panning in fullscreen, so [RemoteDesktopVirtualMouse.computeEdgePush]
  /// returns Offset.zero and NEVER fights or locks viewport panning, while the virtual mouse
  /// stays visible and ready to aim wherever the user panned.
  void _keepVirtualCursorInSafeZone(
    Size boxSize,
    Rect videoRect,
    double scale,
    Offset pan,
  ) {
    if (!_showVirtualMouseBody || videoRect.width <= 1 || videoRect.height <= 1) return;
    final overlayPush = _currentOverlayPush(boxSize);
    final basePan = pan + overlayPush;
    final visibleBottom = boxSize.height + overlayPush.dy;
    final safe = RemoteDesktopVirtualMouse.safeTipRect(boxSize, visibleBottom: visibleBottom);
    final center = Offset(boxSize.width / 2, boxSize.height / 2);
    final cursor = _ctrl.virtualCursor.value;
    final baseTip = Offset(
      videoRect.left + cursor.dx * videoRect.width,
      videoRect.top + cursor.dy * videoRect.height,
    );
    final naturalTip = (baseTip - center) * scale + center + basePan;
    if (safe.contains(naturalTip)) return;

    final clampedTip = Offset(
      naturalTip.dx.clamp(safe.left, safe.right),
      naturalTip.dy.clamp(safe.top, safe.bottom),
    );
    final unscaled = (clampedTip - center - basePan) / scale + center;
    final nx = ((unscaled.dx - videoRect.left) / videoRect.width).clamp(0.0, 1.0);
    final ny = ((unscaled.dy - videoRect.top) / videoRect.height).clamp(0.0, 1.0);
    _ctrl.setLocalVirtualCursor(nx, ny);
  }

  Offset? _mapPointToNormalized(
    Offset localPos,
    Size boxSize,
    Rect videoRect,
    Offset effectivePan, {
    bool requireInside = false,
  }) {
    if (videoRect.width <= 0 || videoRect.height <= 0) return null;
    final center = Offset(boxSize.width / 2, boxSize.height / 2);
    final unscaled = (localPos - center - effectivePan) / _scale + center;
    if (requireInside && !videoRect.inflate(14).contains(unscaled)) {
      return null;
    }
    final nx = ((unscaled.dx - videoRect.left) / videoRect.width).clamp(0.0, 1.0);
    final ny = ((unscaled.dy - videoRect.top) / videoRect.height).clamp(0.0, 1.0);
    return Offset(nx, ny);
  }

  // ===== Zero-Latency Raw Pointer Engine =====

  void _cancelScrollMomentum() {
    _scrollMomentumTimer?.cancel();
    _scrollMomentumTimer = null;
  }

  void _startScrollMomentum(double initialVelY) {
    _cancelScrollMomentum();
    final speed = initialVelY.abs();
    if (speed < 550) return;
    final dir = initialVelY > 0 ? 120 : -120;
    var remainingTicks = ((speed - 450) / 380).round().clamp(1, 5);
    _scrollMomentumTimer = Timer.periodic(const Duration(milliseconds: 28), (t) {
      if (!mounted || remainingTicks <= 0) {
        t.cancel();
        _scrollMomentumTimer = null;
        return;
      }
      remainingTicks--;
      _ctrl.sendMouseWheel(dy: dir);
    });
  }

  void _onPointerDown(PointerDownEvent e, Size boxSize, Rect videoRect, Offset effectivePan) {
    _cancelScrollMomentum();
    if (_quickActionsOpen) {
      setState(() {
        _quickActionsOpen = false;
      });
    }

    _pointers[e.pointer] = e.localPosition;
    if (_pointers.length > _maxPointersInGesture) {
      _maxPointersInGesture = _pointers.length;
    }

    if (_pointers.length == 1) {
      _primaryPointer = e.pointer;
      _primaryDownPos = e.localPosition;
      _primaryLastPos = e.localPosition;
      _gestureStartAt = DateTime.now();
      _gestureTotalMove = 0;
      _longPressFired = false;
      _draggingLeft = false;
      _twoFingerIntent = _TwoFingerIntent.undecided;
      _pinchEdgeAbsorbed = false;
      _scrollTargetNorm = null;
      _scrollTargetSynced = false;
      _wheelAccumY = 0;
      _wheelAccumX = 0;
      _scrollVelY = 0;

      // Single-finger touch on the floating virtual mouse body belongs exclusively to it.
      if (_virtualMousePointers.contains(e.pointer)) {
        return;
      }

      // Double-tap-and-hold in trackpad mode starts immediate left-drag!
      final quickDouble = _lastTapUpAt != null &&
          DateTime.now().difference(_lastTapUpAt!).inMilliseconds < 280 &&
          (e.localPosition - _lastTapUpPos).distance < 28;
      if (_ctrl.touchMode == DesktopTouchMode.trackpad && quickDouble) {
        _draggingLeft = true;
        _ctrl.sendMouseButton('left', 'down');
        return;
      }

      // Long-press right-click works in BOTH Direct Touch and Virtual Mouse modes
      // (cancels as soon as finger moves > 8px; does not relocate virtual mouse body).
      _longPressTimer?.cancel();
      if (_ctrl.touchMode != DesktopTouchMode.trackpad) {
        final downPos = e.localPosition;
        _longPressTimer = Timer(const Duration(milliseconds: 330), () {
          if (!mounted || _pointers.length != 1 || _gestureTotalMove > 8) return;
          final norm = _mapPointToNormalized(
            downPos,
            boxSize,
            videoRect,
            effectivePan,
            requireInside: _ctrl.virtualMouseActive,
          );
          if (norm == null) return;
          _longPressFired = true;
          if (_ctrl.virtualMouseActive && !_showVirtualMouseBody) {
            _ctrl.setLocalVirtualCursor(norm.dx, norm.dy);
          }
          _ctrl.sendMouseButton('right', 'click', nx: norm.dx, ny: norm.dy);
          _spawnRipple(downPos, const Color(0xFFF59E0B));
        });
      }
    } else if (_pointers.length >= 2) {
      // Multi-finger gesture anywhere on viewport (even if one finger landed on the virtual
      // mouse body) immediately cancels virtual mouse single-finger state and takes over.
      _virtualMouseKey.currentState?.cancelActiveGestures();
      _longPressTimer?.cancel();
      if (_draggingLeft) {
        _ctrl.sendMouseButton('left', 'up');
        _draggingLeft = false;
      }
      if (_pointers.length == 2) {
        final pts = _pointers.values.toList();
        _pinchStartDist = math.max(10.0, (pts[0] - pts[1]).distance);
        _pinchStartScale = _scale;
        _pinchStartFocal = (pts[0] + pts[1]) / 2;
        _pinchLastFocal = _pinchStartFocal;
        _pinchEdgeAbsorbed = false;
        _twoFingerIntent = _scale > 1.01 ? _TwoFingerIntent.pinchZoom : _TwoFingerIntent.undecided;
        _scrollTargetNorm = _ctrl.touchMode == DesktopTouchMode.trackpad
            ? null
            : _mapPointToNormalized(_pinchStartFocal, boxSize, videoRect, effectivePan);
        _scrollTargetSynced = false;
        _wheelAccumY = 0;
        _wheelAccumX = 0;
        _scrollVelY = 0;
        _lastTwoFingerMoveAt = DateTime.now();
      }
    }
  }

  void _onPointerMove(PointerMoveEvent e, Size boxSize, Rect videoRect, Offset effectivePan) {
    if (!_pointers.containsKey(e.pointer)) return;
    _pointers[e.pointer] = e.localPosition;

    if (_pointers.length >= 2) {
      final pts = _pointers.values.toList();
      final dist = math.max(10.0, (pts[0] - pts[1]).distance);
      final focal = (pts[0] + pts[1]) / 2;
      final focalDelta = focal - _pinchLastFocal;
      _pinchLastFocal = focal;
      _gestureTotalMove += focalDelta.distance;

      // Lock 2-finger gesture intent once fingers move decisively so slight finger-spacing
      // jitter during scrolling NEVER hijacks into pinch-zoom!
      if (_twoFingerIntent == _TwoFingerIntent.undecided) {
        final parallelDist = (focal - _pinchStartFocal).distance;
        final pinchDelta = (dist - _pinchStartDist).abs();
        if (pinchDelta >= 18 && pinchDelta >= parallelDist * 0.72) {
          _twoFingerIntent = _TwoFingerIntent.pinchZoom;
        } else if (parallelDist >= 10 && pinchDelta < parallelDist * 0.65) {
          _twoFingerIntent = _TwoFingerIntent.scroll;
        }
      }

      if (_twoFingerIntent == _TwoFingerIntent.pinchZoom) {
        final prevScale = _scale;
        final ratio = dist / _pinchStartDist;
        final rawScale = _pinchStartScale * ratio;
        final nextScale = rawScale < 1.02 ? 1.0 : rawScale.clamp(1.0, 4.0);
        final scaleFactor = prevScale > 0 ? (nextScale / prevScale) : 1.0;

        // Absorb any active virtual-mouse edgePush into the starting pan once when
        // pinch/pan begins so the canvas never jumps and computeEdgePush never fights _pan.
        var startPan = _pan;
        if (!_pinchEdgeAbsorbed) {
          _pinchEdgeAbsorbed = true;
          startPan = _pan + _currentEdgePush(boxSize, videoRect);
        }

        final focalFromCenter = focal - Offset(boxSize.width / 2, boxSize.height / 2);
        final nextPanRaw = (startPan - focalFromCenter) * scaleFactor + focalFromCenter + focalDelta;
        final nextPan = _clampPan(nextPanRaw, boxSize, videoRect, nextScale);

        _keepVirtualCursorInSafeZone(boxSize, videoRect, nextScale, nextPan);
        setState(() {
          _scale = nextScale;
          _pan = nextPan;
        });
      } else if (_twoFingerIntent == _TwoFingerIntent.scroll) {
        final now = DateTime.now();
        final dtMs = _lastTwoFingerMoveAt != null
            ? math.max(4, now.difference(_lastTwoFingerMoveAt!).inMilliseconds)
            : 16;
        _lastTwoFingerMoveAt = now;
        final instVelY = (focalDelta.dy / dtMs) * 1000.0;
        _scrollVelY = _scrollVelY * 0.45 + instVelY * 0.55;

        // Axis dominance filter prevents horizontal scrollbar wiggle while scrolling vertically
        if (focalDelta.dy.abs() >= focalDelta.dx.abs() * 0.7) {
          _wheelAccumY += focalDelta.dy;
        }
        if (focalDelta.dx.abs() > focalDelta.dy.abs() * 1.6) {
          _wheelAccumX += focalDelta.dx;
        }

        final stepPx = _scrollVelY.abs() > 900 ? 9.0 : 12.0;
        int totalWheelY = 0;
        while (_wheelAccumY.abs() >= stepPx) {
          totalWheelY += _wheelAccumY > 0 ? 120 : -120;
          _wheelAccumY -= _wheelAccumY > 0 ? stepPx : -stepPx;
        }
        int totalWheelX = 0;
        while (_wheelAccumX.abs() >= 16.0) {
          // Natural horizontal scroll: drag fingers left (dx < 0) -> scroll content right (+120)
          totalWheelX += _wheelAccumX > 0 ? -120 : 120;
          _wheelAccumX -= _wheelAccumX > 0 ? 16.0 : -16.0;
        }
        if (totalWheelY != 0 || totalWheelX != 0) {
          final target = !_scrollTargetSynced ? _scrollTargetNorm : null;
          _scrollTargetSynced = true;
          _ctrl.sendMouseWheel(
            dx: totalWheelX,
            dy: totalWheelY,
            nx: target?.dx,
            ny: target?.dy,
          );
          NativeBridge.haptic(MicroHaptic.wheelTick);
        }
      }
      return;
    }

    if (e.pointer != _primaryPointer ||
        _longPressFired ||
        _maxPointersInGesture > 1 ||
        _virtualMousePointers.contains(e.pointer)) {
      return;
    }
    final step = e.localPosition - _primaryLastPos;
    _primaryLastPos = e.localPosition;
    _gestureTotalMove += step.distance;

    if (_gestureTotalMove > 8) {
      _longPressTimer?.cancel();
    }

    if (_ctrl.touchMode == DesktopTouchMode.trackpad) {
      if (_gestureTotalMove > 3) {
        final gain = 1.35 + math.min(step.distance * 0.05, 1.6);
        _ctrl.sendMouseMoveRelative(step.dx * gain, step.dy * gain);
      }
    } else {
      // Both Direct Touch and Virtual Mouse modes allow full direct screen touch-dragging
      // (selecting text, dragging scrollbars/windows) without moving the virtual mouse body!
      if (_gestureTotalMove > 7) {
        final norm = _mapPointToNormalized(
          e.localPosition,
          boxSize,
          videoRect,
          effectivePan,
          requireInside: _ctrl.virtualMouseActive && !_draggingLeft,
        );
        if (norm != null) {
          if (!_draggingLeft) {
            final startNorm = _mapPointToNormalized(
              _primaryDownPos,
              boxSize,
              videoRect,
              effectivePan,
              requireInside: _ctrl.virtualMouseActive,
            );
            if (startNorm == null) return;
            _draggingLeft = true;
            if (_ctrl.virtualMouseActive && !_showVirtualMouseBody) {
              _ctrl.setLocalVirtualCursor(startNorm.dx, startNorm.dy);
            }
            _ctrl.sendTouchMoveNormalized(startNorm.dx, startNorm.dy, immediate: true);
            _ctrl.sendMouseButton('left', 'down', nx: startNorm.dx, ny: startNorm.dy);
          }
          if (_ctrl.virtualMouseActive && !_showVirtualMouseBody) {
            _ctrl.setLocalVirtualCursor(norm.dx, norm.dy);
          }
          _ctrl.sendTouchMoveNormalized(norm.dx, norm.dy);
        }
      }
    }
  }

  void _onPointerUpOrCancel(PointerEvent e, Size boxSize, Rect videoRect, Offset effectivePan) {
    final wasVirtualMouse = _virtualMousePointers.remove(e.pointer);
    _pointers.remove(e.pointer);
    _longPressTimer?.cancel();

    if (_pointers.isNotEmpty) {
      if (_pointers.length == 2) {
        // Re-anchor 2-finger pinch/pan smoothly when lifting a 3rd finger.
        final pts = _pointers.values.toList();
        _pinchStartDist = math.max(10.0, (pts[0] - pts[1]).distance);
        _pinchStartScale = _scale;
        _pinchLastFocal = (pts[0] + pts[1]) / 2;
      } else if (_pointers.length == 1) {
        // Trigger smooth inertia once when releasing from a locked 2-finger vertical flick
        if (_twoFingerIntent == _TwoFingerIntent.scroll && _scrollVelY != 0) {
          _startScrollMomentum(_scrollVelY);
          _scrollVelY = 0;
        }
        _primaryPointer = _pointers.keys.first;
        _primaryLastPos = _pointers.values.first;
      }
      return;
    }

    final dur = _gestureStartAt != null
        ? DateTime.now().difference(_gestureStartAt!).inMilliseconds
        : 999;

    if (wasVirtualMouse && _maxPointersInGesture == 1) {
      // Single-finger gesture was handled completely by RemoteDesktopVirtualMouse.
    } else if (_draggingLeft) {
      _ctrl.sendMouseButton('left', 'up');
      _draggingLeft = false;
    } else if (_twoFingerIntent == _TwoFingerIntent.scroll) {
      _startScrollMomentum(_scrollVelY);
    } else if (!_longPressFired && _twoFingerIntent == _TwoFingerIntent.undecided) {
      if (_maxPointersInGesture == 2 && _gestureTotalMove < 22 && dur < 320) {
        // Two-finger quick tap -> instant right-click right at the 2 fingers' midpoint!
        final target = _scrollTargetNorm;
        _ctrl.sendMouseButton('right', 'click', nx: target?.dx, ny: target?.dy);
        _spawnRipple(_pinchStartFocal, const Color(0xFFF59E0B));
      } else if (_maxPointersInGesture == 1 && _gestureTotalMove < 10 && dur < 300) {
        // 0ms instant left-click directly where touched (without relocating virtual mouse body)
        _lastTapUpAt = DateTime.now();
        _lastTapUpPos = e.localPosition;
        if (_ctrl.touchMode == DesktopTouchMode.trackpad) {
          _ctrl.sendMouseButton('left', 'click');
          _spawnRipple(e.localPosition, const Color(0xFF3B82F6));
        } else {
          final norm = _mapPointToNormalized(
            e.localPosition,
            boxSize,
            videoRect,
            effectivePan,
            requireInside: _ctrl.virtualMouseActive,
          );
          if (norm != null) {
            if (_ctrl.virtualMouseActive && !_showVirtualMouseBody) {
              _ctrl.setLocalVirtualCursor(norm.dx, norm.dy);
            }
            _ctrl.sendMouseButton('left', 'click', nx: norm.dx, ny: norm.dy);
            _spawnRipple(e.localPosition, const Color(0xFF3B82F6));
          }
        }
      }
    }

    _virtualMousePointers.clear();
    _primaryPointer = null;
    _maxPointersInGesture = 0;
    _longPressFired = false;
    _twoFingerIntent = _TwoFingerIntent.undecided;
    _pinchEdgeAbsorbed = false;
    _scrollTargetNorm = null;
    _scrollTargetSynced = false;
    _scrollVelY = 0;
  }

  /// In portrait mode with the bottom single-hand trackpad visible, render ONLY the
  /// crisp precision pointer arrow (no giant floating mouse body and no upward edge-push
  /// black bar) so the entire PC desktop stays unclipped and the cursor never jams at the bottom.
  bool get _showVirtualMouseBody =>
      _ctrl.virtualMouseActive && _ctrl.hasVideoFrame && (_landscape || _overlay != _ActiveOverlay.none);

  Offset _currentOverlayPush(Size boxSize) {
    if (!_landscape || _overlay == _ActiveOverlay.none || _overlayHeight <= 0.5) {
      return Offset.zero;
    }
    final maxPush = math.max(0.0, boxSize.height - 64.0);
    return Offset(0, -math.min(_overlayHeight, maxPush));
  }

  Offset _currentEdgePush(Size boxSize, Rect videoRect) {
    if (!_showVirtualMouseBody) return Offset.zero;
    final overlayPush = _currentOverlayPush(boxSize);
    final basePan = _pan + overlayPush;
    final cursor = _ctrl.virtualCursor.value;
    final visibleBottom = boxSize.height + overlayPush.dy;
    return RemoteDesktopVirtualMouse.computeEdgePush(
      cursorNx: cursor.dx,
      cursorNy: cursor.dy,
      viewportSize: boxSize,
      videoRect: videoRect,
      scale: _scale,
      basePan: basePan,
      visibleBottom: visibleBottom,
    );
  }

  Offset _currentEffectivePan(Size boxSize, Rect videoRect) {
    final overlayPush = _currentOverlayPush(boxSize);
    final basePan = _pan + overlayPush;
    if (!_showVirtualMouseBody) return basePan;
    return basePan + _currentEdgePush(boxSize, videoRect);
  }

  // ===== Build Sharp Full-Size Video Surface + 120Hz Edge-Pushed Virtual Mouse + Upward IME Push =====

  Widget _buildVideoViewport() {
    return LayoutBuilder(
      key: const ValueKey('rd_video_viewport'),
      builder: (context, constraints) {
        final boxSize = Size(constraints.maxWidth, constraints.maxHeight);
        final videoRect = _fittedVideoRect(boxSize, _ctrl.aspectRatio);
        final showVirtualMouse = _ctrl.virtualMouseActive && _ctrl.hasVideoFrame;
        final showVirtualMouseBody = _showVirtualMouseBody;
        final targetOverlayPush = _currentOverlayPush(boxSize);

        Widget videoChild;
        if (!_ctrl.hasVideoFrame) {
          videoChild = _buildStatusPlaceholder();
        } else if (!_ctrl.usingJpeg && _ctrl.textureId != null) {
          videoChild = AspectRatio(
            aspectRatio: _ctrl.aspectRatio,
            child: Texture(
              textureId: _ctrl.textureId!,
              filterQuality: FilterQuality.low,
            ),
          );
        } else if (_ctrl.jpegFrame != null) {
          videoChild = AspectRatio(
            aspectRatio: _ctrl.aspectRatio,
            child: Image.memory(
              _ctrl.jpegFrame!,
              gaplessPlayback: true,
              fit: BoxFit.contain,
              filterQuality: FilterQuality.low,
            ),
          );
        } else {
          videoChild = _buildStatusPlaceholder();
        }

        // Isolate decoded video texture in its own GPU layer so 120Hz virtual mouse motion
        // only updates a lightweight Transform matrix + mouse overlay with zero full-tree rebuilds!
        final isolatedVideo = RepaintBoundary(child: videoChild);

        return Listener(
          behavior: HitTestBehavior.opaque,
          onPointerDown: (e) => _onPointerDown(e, boxSize, videoRect, _currentEffectivePan(boxSize, videoRect)),
          onPointerMove: (e) => _onPointerMove(e, boxSize, videoRect, _currentEffectivePan(boxSize, videoRect)),
          onPointerUp: (e) => _onPointerUpOrCancel(e, boxSize, videoRect, _currentEffectivePan(boxSize, videoRect)),
          onPointerCancel: (e) => _onPointerUpOrCancel(e, boxSize, videoRect, _currentEffectivePan(boxSize, videoRect)),
          child: Stack(
            clipBehavior: Clip.hardEdge,
            children: [
              Positioned.fill(
                child: ClipRect(
                  child: Container(
                    color: (!_landscape && !_ctrl.hasVideoFrame)
                        ? context.hubColors.surfaceSoft
                        : const Color(0xFF050507),
                    alignment: Alignment.center,
                    child: TweenAnimationBuilder<Offset>(
                      tween: Tween<Offset>(begin: Offset.zero, end: targetOverlayPush),
                      duration: const Duration(milliseconds: 160),
                      curve: Curves.easeOutCubic,
                      child: isolatedVideo,
                      builder: (_, animatedOverlayPush, video) {
                        return ValueListenableBuilder<Offset>(
                          valueListenable: _ctrl.virtualCursor,
                          child: video,
                          builder: (_, cursor, child) {
                            final basePan = _pan + animatedOverlayPush;
                            final visibleBottom = boxSize.height + animatedOverlayPush.dy;
                            final edgePush = showVirtualMouseBody
                                ? RemoteDesktopVirtualMouse.computeEdgePush(
                                    cursorNx: cursor.dx,
                                    cursorNy: cursor.dy,
                                    viewportSize: boxSize,
                                    videoRect: videoRect,
                                    scale: _scale,
                                    basePan: basePan,
                                    visibleBottom: visibleBottom,
                                  )
                                : Offset.zero;
                            final effectivePan = basePan + edgePush;
                            return Transform(
                              key: const ValueKey('rd_video_transform'),
                              alignment: Alignment.center,
                              transform: Matrix4.translationValues(
                                  effectivePan.dx, effectivePan.dy, 0.0)
                                ..multiply(Matrix4.diagonal3Values(_scale, _scale, 1.0)),
                              child: child,
                            );
                          },
                        );
                      },
                    ),
                  ),
                ),
              ),

              // Click feedback ripples (scoped to ValueListenableBuilder so taps never rebuild video)
              Positioned.fill(
                child: IgnorePointer(
                  child: ValueListenableBuilder<List<_ClickRipple>>(
                    valueListenable: _ripplesNotifier,
                    builder: (_, ripples, __) {
                      if (ripples.isEmpty) return const SizedBox.shrink();
                      return Stack(
                        clipBehavior: Clip.none,
                        children: [
                          for (final r in ripples)
                            Positioned(
                              left: r.pos.dx - 16,
                              top: r.pos.dy - 16,
                              child: TweenAnimationBuilder<double>(
                                key: ValueKey(r.id),
                                tween: Tween(begin: 0.35, end: 1.0),
                                duration: const Duration(milliseconds: 300),
                                builder: (_, t, __) => Opacity(
                                  opacity: (1.0 - t).clamp(0.0, 1.0),
                                  child: Transform.scale(
                                    scale: 0.5 + t * 0.9,
                                    child: Container(
                                      width: 32,
                                      height: 32,
                                      decoration: BoxDecoration(
                                        shape: BoxShape.circle,
                                        color: r.color.withValues(alpha: 0.22),
                                        border: Border.all(color: r.color, width: 2.0),
                                      ),
                                    ),
                                  ),
                                ),
                              ),
                            ),
                        ],
                      );
                    },
                  ),
                ),
              ),

              // NetEase UU-Style 120Hz Floating Virtual Mouse (pointer-only in portrait trackpad mode!)
              if (showVirtualMouse)
                Positioned.fill(
                  child: ValueListenableBuilder<Offset>(
                    valueListenable: _ctrl.virtualCursor,
                    builder: (_, cursor, __) {
                      final basePan = _pan + targetOverlayPush;
                      final visibleBottom = boxSize.height + targetOverlayPush.dy;
                      final edgePush = showVirtualMouseBody
                          ? RemoteDesktopVirtualMouse.computeEdgePush(
                              cursorNx: cursor.dx,
                              cursorNy: cursor.dy,
                              viewportSize: boxSize,
                              videoRect: videoRect,
                              scale: _scale,
                              basePan: basePan,
                              visibleBottom: visibleBottom,
                            )
                          : Offset.zero;
                      return RemoteDesktopVirtualMouse(
                        key: _virtualMouseKey,
                        controller: _ctrl,
                        viewportSize: boxSize,
                        videoRect: videoRect,
                        scale: _scale,
                        effectivePan: basePan + edgePush,
                        edgePush: edgePush,
                        showMouseBody: showVirtualMouseBody,
                        externalActive: _dragLockActive,
                        onPointerClaimed: (pointer) => _virtualMousePointers.add(pointer),
                        onFeedback: _showToast,
                      );
                    },
                  ),
                ),
            ],
          ),
        );
      },
    );
  }

  Widget _buildStatusPlaceholder() {
    final c = context.hubColors;
    final st = _ctrl.state;
    final stage = _ctrl.connectionStage;
    final msg = switch (st) {
      RemoteDesktopState.connecting =>
        stage.isNotEmpty ? stage : '正在连接 ${widget.endpoint.hostName} 远程桌面…',
      RemoteDesktopState.reconnecting =>
        stage.isNotEmpty ? '自动重连 · $stage' : '连接波动，正在自动重连…',
      RemoteDesktopState.error => _ctrl.errorMessage ?? '无法连接远程桌面',
      RemoteDesktopState.disconnected => '远程桌面已断开',
      RemoteDesktopState.connected => '正在等待电脑首帧画面…',
    };
    return Column(
      mainAxisSize: MainAxisSize.min,
      children: [
        if (st == RemoteDesktopState.error)
          Icon(Icons.error_outline_rounded, size: 36, color: c.danger)
        else
          SizedBox(
            width: 28,
            height: 28,
            child: CircularProgressIndicator(strokeWidth: 2.5, color: c.blue),
          ),
        const SizedBox(height: 12),
        Text(
          msg,
          textAlign: TextAlign.center,
          style: TextStyle(
            color: _landscape ? const Color(0xFFD4D4DC) : c.text,
            fontSize: 13,
            fontWeight: FontWeight.w600,
          ),
        ),
        if (st == RemoteDesktopState.error) ...[
          const SizedBox(height: 12),
          FilledButton(
            style: FilledButton.styleFrom(backgroundColor: c.blue),
            onPressed: _ctrl.reconnectNow,
            child: const Text('重试连接'),
          ),
        ],
      ],
    );
  }

  @override
  Widget build(BuildContext context) {
    final c = context.hubColors;
    final isDark = Theme.of(context).brightness == Brightness.dark;
    final lightIcons = (!_exiting && (_landscape || isDark)) || (_exiting && isDark);
    final overlayStyle = SystemUiOverlayStyle(
      statusBarColor: Colors.transparent,
      statusBarIconBrightness: lightIcons ? Brightness.light : Brightness.dark,
      statusBarBrightness: lightIcons ? Brightness.dark : Brightness.light,
      systemNavigationBarColor: Colors.transparent,
      systemNavigationBarDividerColor: Colors.transparent,
      systemNavigationBarIconBrightness: lightIcons ? Brightness.light : Brightness.dark,
      systemStatusBarContrastEnforced: false,
      systemNavigationBarContrastEnforced: false,
    );

    if (_exiting) {
      return AnnotatedRegion<SystemUiOverlayStyle>(
        value: overlayStyle,
        child: PopScope(
          canPop: _allowPop,
          child: Scaffold(
            backgroundColor: c.bg,
            body: const SizedBox.expand(),
          ),
        ),
      );
    }

    return AnnotatedRegion<SystemUiOverlayStyle>(
      value: overlayStyle,
      child: AnimatedBuilder(
        animation: Listenable.merge([_ctrl, NativeBridge.imeBottomPx]),
        builder: (context, _) {
          final dpr = MediaQuery.devicePixelRatioOf(context);
          final nativeImeDp = dpr > 0 ? NativeBridge.imeBottomPx.value / dpr : 0.0;
          final viewInsetsBottom = math.max(MediaQuery.viewInsetsOf(context).bottom, nativeImeDp);
          return PopScope(
            canPop: _allowPop,
            onPopInvokedWithResult: (didPop, _) {
              if (didPop) return;
              if (_overlay != _ActiveOverlay.none || _quickActionsOpen) {
                _closeOverlay();
                return;
              }
              unawaited(_exitRemoteDesktop());
            },
            child: Scaffold(
              backgroundColor: _landscape ? const Color(0xFF050507) : c.bg,
              resizeToAvoidBottomInset: false,
              body: Stack(
                children: [
                  if (_landscape)
                    _buildLandscapeLayout(viewInsetsBottom)
                  else
                    _buildPortraitLayout(viewInsetsBottom),

                  // UIPI / Secure Desktop privilege warning banner
                  ValueListenableBuilder<String?>(
                    valueListenable: _ctrl.uipiWarning,
                    builder: (context, warning, _) {
                      if (warning == null || warning.isEmpty) {
                        return const SizedBox.shrink();
                      }
                      return Positioned(
                        top: MediaQuery.paddingOf(context).top + (_landscape ? 36 : 52),
                        left: 16,
                        right: 16,
                        child: Center(
                          child: ConstrainedBox(
                            constraints: const BoxConstraints(maxWidth: 460),
                            child: GestureDetector(
                              key: const ValueKey('rd_uipi_warning_banner'),
                              onTap: _ctrl.dismissUipiWarning,
                              child: Container(
                                padding: const EdgeInsets.symmetric(horizontal: 12, vertical: 8),
                                decoration: BoxDecoration(
                                  color: const Color(0xFF2B1F09).withValues(alpha: 0.94),
                                  borderRadius: BorderRadius.circular(14),
                                  border: Border.all(
                                    color: const Color(0xFFF59E0B).withValues(alpha: 0.78),
                                  ),
                                  boxShadow: [
                                    BoxShadow(
                                      color: Colors.black.withValues(alpha: 0.36),
                                      blurRadius: 14,
                                    ),
                                  ],
                                ),
                                child: Row(
                                  mainAxisSize: MainAxisSize.min,
                                  children: [
                                    const Icon(
                                      Icons.admin_panel_settings_rounded,
                                      size: 16,
                                      color: Color(0xFFFBBF24),
                                    ),
                                    const SizedBox(width: 8),
                                    Flexible(
                                      child: Text(
                                        warning,
                                        style: const TextStyle(
                                          color: Color(0xFFFEF3C7),
                                          fontSize: 11.5,
                                          fontWeight: FontWeight.w700,
                                          height: 1.3,
                                        ),
                                      ),
                                    ),
                                    const SizedBox(width: 6),
                                    const Icon(
                                      Icons.close_rounded,
                                      size: 15,
                                      color: Color(0xFFFCD34D),
                                    ),
                                  ],
                                ),
                              ),
                            ),
                          ),
                        ),
                      );
                    },
                  ),

                  // Feedback toast pill
                  if (_toastText != null)
                    Positioned(
                      top: MediaQuery.paddingOf(context).top + (_landscape ? 34 : 52),
                      left: 24,
                      right: 24,
                      child: IgnorePointer(
                        child: Center(
                          child: Container(
                            padding: const EdgeInsets.symmetric(horizontal: 14, vertical: 6),
                            decoration: BoxDecoration(
                              color: isDark
                                  ? const Color(0xFF1A1A1F).withValues(alpha: 0.95)
                                  : c.surface.withValues(alpha: 0.96),
                              borderRadius: BorderRadius.circular(999),
                              border: Border.all(color: c.mint),
                              boxShadow: [
                                BoxShadow(
                                  color: Colors.black.withValues(alpha: isDark ? 0.4 : 0.14),
                                  blurRadius: 12,
                                ),
                              ],
                            ),
                            child: Text(
                              _toastText!,
                              style: TextStyle(
                                color: isDark ? Colors.white : c.text,
                                fontSize: 11.5,
                                fontWeight: FontWeight.w700,
                              ),
                            ),
                          ),
                        ),
                      ),
                    ),
                ],
              ),
            ),
          );
        },
      ),
    );
  }

  // ===== PORTRAIT LAYOUT =====

  Widget _buildPortraitLayout(double imeInset) {
    final c = context.hubColors;
    final monIdx = _ctrl.activeMonitorIndex + 1;
    final modeTag = _ctrl.transportBadgeLabel;
    final keyboardVisible = _overlay != _ActiveOverlay.none;

    final topInset = MediaQuery.paddingOf(context).top;
    final bottomInset = MediaQuery.paddingOf(context).bottom;

    return SafeArea(
      top: false,
      bottom: false,
      child: Column(
        children: [
          // Compact Top Bar (extends seamlessly behind the transparent status bar)
          Container(
            height: topInset + 44,
            padding: EdgeInsets.only(top: topInset, left: 8, right: 8),
            decoration: BoxDecoration(
              color: c.surface,
              border: Border(
                bottom: BorderSide(color: c.border),
              ),
            ),
            child: Row(
              children: [
                _TopMiniBtn(
                  icon: Icons.arrow_back_rounded,
                  tooltip: '退出远程桌面',
                  onTap: () => unawaited(_exitRemoteDesktop()),
                ),
                const SizedBox(width: 6),
                Expanded(
                  child: GestureDetector(
                    onTap: _scale > 1.02 ? _resetZoom : _openSettings,
                    child: Container(
                      height: 30,
                      padding: const EdgeInsets.symmetric(horizontal: 10),
                      decoration: BoxDecoration(
                        color: c.surfaceSoft,
                        borderRadius: BorderRadius.circular(999),
                        border: Border.all(color: c.border),
                      ),
                      child: ValueListenableBuilder<DesktopStreamStats>(
                        valueListenable: _ctrl.statsListenable,
                        builder: (_, s, __) {
                          final fpsDisplay = s.measuredFps > 0 ? s.measuredFps : _ctrl.targetFps;
                          final statLabel = '$modeTag · 屏$monIdx · ${s.shortResLabel} · ${fpsDisplay}fps';
                          return Row(
                            children: [
                              Container(
                                width: 7,
                                height: 7,
                                decoration: BoxDecoration(
                                  color: _ctrl.state == RemoteDesktopState.connected
                                      ? c.mint
                                      : c.amber,
                                  shape: BoxShape.circle,
                                ),
                              ),
                              const SizedBox(width: 6),
                              Expanded(
                                child: Text(
                                  _scale > 1.02 ? '$statLabel · ${(_scale * 100).round()}% (点复原)' : statLabel,
                                  maxLines: 1,
                                  overflow: TextOverflow.ellipsis,
                                  style: TextStyle(
                                    color: c.text,
                                    fontSize: 11,
                                    fontWeight: FontWeight.w700,
                                  ),
                                ),
                              ),
                              if (s.rttMs > 0) ...[
                                const SizedBox(width: 4),
                                Text(
                                  '${s.rttMs}ms',
                                  style: TextStyle(
                                    color: c.mint,
                                    fontSize: 10.5,
                                    fontWeight: FontWeight.w800,
                                  ),
                                ),
                              ],
                            ],
                          );
                        },
                      ),
                    ),
                  ),
                ),
                const SizedBox(width: 6),
                _TopMiniBtn(
                  label: _modeShortLabel(_ctrl.touchMode),
                  active: true,
                  onTap: () {
                    _ctrl.toggleTouchMode();
                    _showToast('操控模式：${_modeShortLabel(_ctrl.touchMode)}');
                  },
                ),
                const SizedBox(width: 5),
                _TopMiniBtn(
                  icon: _ctrl.audioEnabled
                      ? Icons.volume_up_rounded
                      : Icons.volume_off_rounded,
                  tooltip: _ctrl.audioEnabled ? '关闭远端声音' : '开启远端声音',
                  active: _ctrl.audioEnabled,
                  onTap: () {
                    _ctrl.toggleAudio();
                    _showToast(_ctrl.audioEnabled ? '已开启远端声音' : '已静音远端声音');
                  },
                ),
                const SizedBox(width: 5),
                _TopMiniBtn(
                  icon: Icons.screen_rotation_rounded,
                  tooltip: '切换横屏',
                  onTap: _toggleOrientation,
                ),
                const SizedBox(width: 5),
                _TopMiniBtn(
                  icon: Icons.tune_rounded,
                  tooltip: '多屏与画质设置',
                  onTap: _openSettings,
                ),
              ],
            ),
          ),

          // Upper Video Viewport
          if (keyboardVisible)
            Expanded(child: _buildVideoViewport())
          else
            AspectRatio(
              aspectRatio: math.max(1.3, math.min(2.05, _ctrl.aspectRatio)),
              child: _buildVideoViewport(),
            ),

          // Lower Control Area or Active Keyboard/IME Overlay
          if (_overlay == _ActiveOverlay.ime)
            RemoteDesktopImeBar(
              controller: _ctrl,
              bottomInset: imeInset >= 80 ? imeInset : MediaQuery.paddingOf(context).bottom,
              onClose: _closeOverlay,
              onSwitchToPcKeyboard: () => _openPcKeyboard(tab: 0),
              onFeedback: _showToast,
            )
          else if (_overlay == _ActiveOverlay.pcKeyboard)
            Container(
              color: c.surface,
              padding: EdgeInsets.only(bottom: bottomInset),
              child: RemoteDesktopKeyboard(
                controller: _ctrl,
                initialTab: _kbInitialTab,
                isLandscape: false,
                onClose: _closeOverlay,
                onSwitchToIme: _openIme,
                onKeySent: _showToast,
              ),
            )
          else ...[
            _buildShortcutStrip(),
            Expanded(
              child: _PortraitTrackpadPanel(
                controller: _ctrl,
                dragLockActive: _dragLockActive,
                onToggleDragLock: _toggleDragLock,
                onFeedback: _showToast,
              ),
            ),
            Container(
              padding: EdgeInsets.fromLTRB(8, 7, 8, 8 + bottomInset),
              decoration: BoxDecoration(
                color: c.surface,
                border: Border(
                  top: BorderSide(color: c.border),
                ),
              ),
              child: Row(
                children: [
                  Expanded(
                    flex: 5,
                    child: _DockActionBtn(
                      icon: Icons.keyboard_alt_outlined,
                      label: '手机输入法',
                      primary: true,
                      onTap: _openIme,
                    ),
                  ),
                  const SizedBox(width: 8),
                  Expanded(
                    flex: 4,
                    child: _DockActionBtn(
                      icon: Icons.keyboard_rounded,
                      label: 'PC 键盘',
                      onTap: () => _openPcKeyboard(tab: 0),
                    ),
                  ),
                  const SizedBox(width: 8),
                  Expanded(
                    flex: 4,
                    child: _DockActionBtn(
                      icon: Icons.display_settings_rounded,
                      label: '屏 / 画质',
                      onTap: _openSettings,
                    ),
                  ),
                ],
              ),
            ),
          ],
        ],
      ),
    );
  }

  Widget _buildShortcutStrip() {
    final c = context.hubColors;
    const quickKeys = [
      ('Alt+C', 'Alt+C', false),
      ('Ctrl+Shift+A', 'Ctrl+Shift+A', false),
      ('Esc', 'Esc', false),
      ('Tab', 'Tab', false),
      ('Win', 'Win', false),
      ('Ctrl+C', 'Ctrl+C', false),
      ('Ctrl+V', 'Ctrl+V', false),
      ('Ctrl+Z', 'Ctrl+Z', false),
      ('Alt+Tab', 'Alt+Tab', false),
      ('Win+D', 'Win+D', false),
      ('Del', 'Delete', false),
    ];
    return Container(
      height: 40,
      decoration: BoxDecoration(
        color: c.surface,
        border: Border.symmetric(
          horizontal: BorderSide(color: c.borderSoft),
        ),
      ),
      child: ListView.separated(
        scrollDirection: Axis.horizontal,
        padding: const EdgeInsets.symmetric(horizontal: 8, vertical: 6),
        itemCount: quickKeys.length,
        separatorBuilder: (_, __) => const SizedBox(width: 6),
        itemBuilder: (_, idx) {
          final (label, code, accent) = quickKeys[idx];
          return InkWell(
            borderRadius: BorderRadius.circular(7),
            onTap: () {
              if (code.contains('+')) {
                _ctrl.sendHotkey(code);
              } else {
                _ctrl.sendKeyEvent(code, action: 'tap');
              }
              _showToast('已发送：$label');
            },
            child: Container(
              padding: const EdgeInsets.symmetric(horizontal: 10),
              decoration: BoxDecoration(
                color: accent ? c.surfacePill : c.surfaceSoft,
                borderRadius: BorderRadius.circular(7),
                border: Border.all(
                  color: accent ? c.blue : c.border,
                ),
              ),
              alignment: Alignment.center,
              child: Text(
                label,
                style: TextStyle(
                  fontSize: 11,
                  fontWeight: FontWeight.w700,
                  color: accent ? c.blueStrong : c.text,
                ),
              ),
            ),
          );
        },
      ),
    );
  }

  // ===== LANDSCAPE LAYOUT (UU-Style Right Black-Bar Sidebar + Virtual Mouse) =====

  Widget _buildLandscapeLayout(double imeInset) {
    final pad = MediaQuery.paddingOf(context);
    final monIdx = _ctrl.activeMonitorIndex + 1;

    final screenH = MediaQuery.sizeOf(context).height;
    final rawImeBottom = imeInset >= 80 ? imeInset : 0.0;
    final maxSafeImeBottom = math.max(0.0, screenH - 120.0);
    final dockedImeBottom = math.min(rawImeBottom, maxSafeImeBottom);

    return Stack(
      children: [
        // Full-size desktop canvas (NEVER shrinks!). When IME bar or PC keyboard opens below,
        // _buildVideoViewport smoothly translates the entire full-size screen straight upward
        // by -_overlayHeight so the bottom of the PC window sits flush above the bar.
        Positioned.fill(
          child: Row(
            children: [
              Expanded(child: _buildVideoViewport()),
              if (_sidebarExpanded && _overlay == _ActiveOverlay.none)
                Container(
                  width: 66 + pad.right * 0.5,
                  padding: EdgeInsets.fromLTRB(
                      4, pad.top + 8, pad.right * 0.5 + 4, pad.bottom + 8),
                  decoration: BoxDecoration(
                    color: const Color(0xFF0B0B0D),
                    border: Border(
                      left: BorderSide(color: Colors.white.withValues(alpha: 0.08)),
                    ),
                  ),
                  child: Column(
                    mainAxisAlignment: MainAxisAlignment.spaceEvenly,
                    children: [
                      _SidebarBtn(
                        icon: Icons.tune_rounded,
                        label: '操作',
                        onTap: _openSettings,
                      ),
                      _SidebarBtn(
                        icon: Icons.keyboard_outlined,
                        label: '键盘',
                        active: _overlay != _ActiveOverlay.none,
                        onTap: () {
                          NativeBridge.haptic(MicroHaptic.tap);
                          _openIme();
                        },
                      ),
                      _SidebarBtn(
                        icon: Icons.mouse_outlined,
                        label: '虚拟鼠标',
                        active: _ctrl.virtualMouseActive,
                        onTap: () {
                          _ctrl.toggleVirtualMouse();
                          _showToast(_ctrl.virtualMouseActive
                              ? '虚拟鼠标已开启（画面仍支持触屏直点与双指滚动）'
                              : '已切换：纯触屏直点模式');
                        },
                      ),
                      _SidebarBtn(
                        icon: Icons.desktop_windows_outlined,
                        label: '显示桌面',
                        onTap: () {
                          _ctrl.sendHotkey('Win+D');
                          _showToast('已发送：Win + D');
                        },
                      ),
                      _SidebarBtn(
                        icon: Icons.grid_view_rounded,
                        label: '更多',
                        active: _quickActionsOpen,
                        onTap: () {
                          setState(() {
                            _quickActionsOpen = !_quickActionsOpen;
                          });
                        },
                      ),
                    ],
                  ),
                ),
            ],
          ),
        ),

        // Minimal Top Status HUD (can be hidden via Quick Actions menu or Settings)
        if (_ctrl.showStatusHud)
          Positioned(
            top: pad.top + 5,
            left: pad.left + 12,
            child: GestureDetector(
              onTap: _scale > 1.02 ? _resetZoom : _openSettings,
              child: Container(
                padding: const EdgeInsets.symmetric(horizontal: 10, vertical: 3.5),
                decoration: BoxDecoration(
                  color: const Color(0xFF121216).withValues(alpha: 0.80),
                  borderRadius: BorderRadius.circular(999),
                  border: Border.all(color: Colors.white.withValues(alpha: 0.14)),
                ),
                child: ValueListenableBuilder<DesktopStreamStats>(
                  valueListenable: _ctrl.statsListenable,
                  builder: (_, s, __) {
                    final fpsDisplay = s.measuredFps > 0 ? s.measuredFps : _ctrl.targetFps;
                    final codecTag = s.codec == 'hevc'
                        ? 'H.265'
                        : s.codec == 'h264'
                            ? 'H.264'
                            : 'JPEG';
                    return Row(
                      mainAxisSize: MainAxisSize.min,
                      children: [
                        Container(
                          width: 6,
                          height: 6,
                          decoration: BoxDecoration(
                            color: _ctrl.state == RemoteDesktopState.connected
                                ? const Color(0xFF10B981)
                                : const Color(0xFFFBBF24),
                            shape: BoxShape.circle,
                          ),
                        ),
                        const SizedBox(width: 6),
                        Text(
                          '${_ctrl.transportBadgeLabel} · 屏$monIdx · ${s.shortResLabel} · ${fpsDisplay}fps · $codecTag'
                          '${_scale > 1.02 ? ' · ${(_scale * 100).round()}% (点复原)' : ''}',
                          style: const TextStyle(
                            color: Color(0xFFF3F3F5),
                            fontSize: 10,
                            fontWeight: FontWeight.w700,
                          ),
                        ),
                        if (s.rttMs > 0) ...[
                          const SizedBox(width: 6),
                          Text(
                            '${s.rttMs}ms',
                            style: const TextStyle(
                              color: Color(0xFF34D399),
                              fontSize: 10,
                              fontWeight: FontWeight.w800,
                            ),
                          ),
                        ],
                      ],
                    );
                  },
                ),
              ),
            ),
          )
        else if (_scale > 1.02)
          Positioned(
            top: pad.top + 5,
            left: pad.left + 12,
            child: GestureDetector(
              onTap: _resetZoom,
              child: Container(
                padding: const EdgeInsets.symmetric(horizontal: 10, vertical: 3.5),
                decoration: BoxDecoration(
                  color: const Color(0xFF121216).withValues(alpha: 0.80),
                  borderRadius: BorderRadius.circular(999),
                  border: Border.all(color: Colors.white.withValues(alpha: 0.14)),
                ),
                child: Text(
                  '${(_scale * 100).round()}% · 点复原',
                  style: const TextStyle(
                    color: Color(0xFFF3F3F5),
                    fontSize: 10,
                    fontWeight: FontWeight.w700,
                  ),
                ),
              ),
            ),
          ),

        // Collapsed sidebar reopen handle (when user hides the right sidebar)
        if (!_sidebarExpanded && _overlay == _ActiveOverlay.none)
          Positioned(
            right: pad.right + 8,
            top: pad.top + 14,
            child: GestureDetector(
              onTap: () => setState(() => _sidebarExpanded = true),
              child: Container(
                width: 38,
                height: 38,
                decoration: BoxDecoration(
                  shape: BoxShape.circle,
                  color: const Color(0xFF1A60FA).withValues(alpha: 0.78),
                  border: Border.all(color: Colors.white.withValues(alpha: 0.7), width: 1.5),
                ),
                child: const Icon(Icons.apps_rounded, color: Colors.white, size: 19),
              ),
            ),
          ),

        // More / Quick Actions popover beside right sidebar
        if (_quickActionsOpen && _overlay == _ActiveOverlay.none)
          Positioned(
            right: 76 + pad.right * 0.5,
            bottom: pad.bottom + 14,
            child: _SidePopoverCard(
              children: [
                _PopoverItem(
                  icon: Icons.keyboard_rounded,
                  label: '类电脑 PC 键盘',
                  onTap: () => _openPcKeyboard(tab: 0),
                ),
                _PopoverItem(
                  icon: Icons.keyboard_command_key_rounded,
                  label: '自定义组合按键',
                  onTap: () {
                    setState(() => _quickActionsOpen = false);
                    unawaited(showRemoteDesktopComboBuilderSheet(
                      context,
                      controller: _ctrl,
                      onFeedback: _showToast,
                    ));
                  },
                ),
                _PopoverItem(
                  icon: Icons.view_carousel_outlined,
                  label: '展示所有窗口 (Win+Tab)',
                  onTap: () {
                    setState(() => _quickActionsOpen = false);
                    _ctrl.sendHotkey('Win+Tab');
                  },
                ),
                _PopoverItem(
                  icon: Icons.security_rounded,
                  label: '发送 Ctrl+Alt+Del',
                  onTap: () {
                    setState(() => _quickActionsOpen = false);
                    _ctrl.sendCtrlAltDel();
                    _showToast('已发送 Ctrl+Alt+Del');
                  },
                ),
                if (_ctrl.monitors.length > 1)
                  _PopoverItem(
                    icon: Icons.monitor_rounded,
                    label: '切换显示器 (${_ctrl.activeMonitorIndex + 1}/${_ctrl.monitors.length})',
                    onTap: () {
                      setState(() => _quickActionsOpen = false);
                      _ctrl.cycleMonitor();
                      _showToast('已切换显示器 ${_ctrl.activeMonitorIndex + 1}');
                    },
                  ),
                _PopoverItem(
                  icon: Icons.touch_app_outlined,
                  label: '切触控模式 (${_modeShortLabel(_ctrl.touchMode)})',
                  onTap: () {
                    setState(() => _quickActionsOpen = false);
                    _ctrl.toggleTouchMode();
                    _showToast('操控模式：${_modeShortLabel(_ctrl.touchMode)}');
                  },
                ),
                _PopoverItem(
                  icon: _ctrl.audioEnabled
                      ? Icons.volume_up_rounded
                      : Icons.volume_off_rounded,
                  label: _ctrl.audioEnabled ? '静音远端声音' : '开启远端声音',
                  onTap: () {
                    setState(() => _quickActionsOpen = false);
                    _ctrl.toggleAudio();
                    _showToast(_ctrl.audioEnabled ? '已开启远端声音' : '已静音远端声音');
                  },
                ),
                _PopoverItem(
                  icon: _ctrl.showStatusHud
                      ? Icons.visibility_off_outlined
                      : Icons.visibility_outlined,
                  label: _ctrl.showStatusHud ? '隐藏左上角状态信息' : '显示左上角状态信息',
                  onTap: () {
                    setState(() => _quickActionsOpen = false);
                    _ctrl.toggleStatusHud();
                    _showToast(_ctrl.showStatusHud ? '已显示左上角状态信息' : '已隐藏左上角状态信息');
                  },
                ),
                _PopoverItem(
                  icon: Icons.chevron_right_rounded,
                  label: '隐藏右侧工具栏',
                  onTap: () => setState(() {
                    _quickActionsOpen = false;
                    _sidebarExpanded = false;
                  }),
                ),
                _PopoverItem(
                  icon: Icons.screen_rotation_rounded,
                  label: '切换竖屏模式',
                  onTap: _toggleOrientation,
                ),
                _PopoverItem(
                  icon: Icons.logout_rounded,
                  label: '退出远程桌面',
                  danger: true,
                  onTap: () => unawaited(_exitRemoteDesktop()),
                ),
              ],
            ),
          ),

        // Bottom-anchored Phone IME bar or PC Keyboard; measures exact height to push
        // the full-size remote desktop straight upward by -_overlayHeight with zero shrinking!
        if (_overlay == _ActiveOverlay.ime)
          Positioned(
            left: 0,
            right: 0,
            bottom: 0,
            child: RemoteDesktopImeBar(
              controller: _ctrl,
              bottomInset: dockedImeBottom,
              horizontalSafePadding: EdgeInsets.only(
                left: pad.left * 0.5,
                right: pad.right * 0.5,
              ),
              onOcclusionHeightChanged: _updateOverlayHeight,
              onClose: _closeOverlay,
              onSwitchToPcKeyboard: () => _openPcKeyboard(tab: 0),
              onFeedback: _showToast,
            ),
          )
        else if (_overlay == _ActiveOverlay.pcKeyboard)
          Positioned(
            left: 0,
            right: 0,
            bottom: 0,
            child: _MeasureOverlayHeight(
              onHeightChanged: _updateOverlayHeight,
              child: RemoteDesktopKeyboard(
                controller: _ctrl,
                initialTab: _kbInitialTab,
                isLandscape: true,
                onClose: _closeOverlay,
                onSwitchToIme: _openIme,
                onKeySent: _showToast,
              ),
            ),
          ),
      ],
    );
  }
}

class _PortraitTrackpadPanel extends StatefulWidget {
  const _PortraitTrackpadPanel({
    required this.controller,
    required this.dragLockActive,
    required this.onToggleDragLock,
    required this.onFeedback,
  });

  final RemoteDesktopController controller;
  final bool dragLockActive;
  final VoidCallback onToggleDragLock;
  final ValueChanged<String> onFeedback;

  @override
  State<_PortraitTrackpadPanel> createState() => _PortraitTrackpadPanelState();
}

class _PortraitTrackpadPanelState extends State<_PortraitTrackpadPanel> {
  final Map<int, Offset> _pts = {};
  Offset _lastPos = Offset.zero;
  Offset _downPos = Offset.zero;
  Offset _lastFocal = Offset.zero;
  int _maxPts = 0;
  DateTime? _startAt;
  double _moved = 0;
  double _wheelAccum = 0;

  // Laptop precision trackpad double-tap anti-jitter, tap-and-drag & long-press hold state
  DateTime? _lastTapUpAt;
  Offset _lastTapUpPos = Offset.zero;
  bool _pendingSecondTap = false;
  bool _tapDragging = false;
  Timer? _longPressTimer;
  bool _longPressHolding = false;
  bool _leftBtnHeld = false;
  bool _rightBtnHeld = false;
  DateTime? _leftBtnDownAt;

  bool get _isHoldingLeft => _tapDragging || _longPressHolding || _leftBtnHeld || widget.dragLockActive;

  void _applyPointerDelta(Offset delta, {required bool dragging}) {
    if (widget.controller.virtualMouseActive) {
      if (dragging) {
        widget.controller.nudgeVirtualCursor(delta.dx / 420.0, delta.dy / 260.0);
      } else {
        widget.controller.nudgeLocalVirtualCursor(delta.dx / 420.0, delta.dy / 260.0);
      }
    } else {
      final gain = 1.4 + math.min(delta.distance * 0.05, 1.6);
      widget.controller.sendMouseMoveRelative(delta.dx * gain, delta.dy * gain);
    }
  }

  void _cancelLongPressTimer() {
    _longPressTimer?.cancel();
    _longPressTimer = null;
  }

  void _endHoldIfActive() {
    _cancelLongPressTimer();
    if (!_tapDragging && !_longPressHolding) return;
    setState(() {
      _tapDragging = false;
      _longPressHolding = false;
    });
    widget.controller.sendMouseButton('left', 'up');
    NativeBridge.haptic(MicroHaptic.dragEnd);
    _lastTapUpAt = null;
  }

  @override
  void dispose() {
    _cancelLongPressTimer();
    if (_tapDragging || _longPressHolding || _leftBtnHeld) {
      widget.controller.sendMouseButton('left', 'up');
    }
    super.dispose();
  }

  @override
  Widget build(BuildContext context) {
    final c = context.hubColors;
    final isDark = Theme.of(context).brightness == Brightness.dark;
    final mode = widget.controller.touchMode;
    final activeHold = _tapDragging || _longPressHolding;
    final title = _longPressHolding
        ? '左键长按中（滑动可拖拽 · 松手释放）'
        : _tapDragging
            ? '单手拖拽中（松开手指结束拖拽）'
            : switch (mode) {
                DesktopTouchMode.virtualMouse => '单手触控区（控制上方光标，不挡桌面画面）',
                DesktopTouchMode.trackpad => '单手触控板区域（不挡桌面画面）',
                DesktopTouchMode.direct => '直点模式已开启（也可在此单手微调鼠标）',
              };

    return Container(
      margin: const EdgeInsets.all(8),
      decoration: BoxDecoration(
        gradient: LinearGradient(
          begin: Alignment.topCenter,
          end: Alignment.bottomCenter,
          colors: isDark
              ? const [Color(0xFF17171B), Color(0xFF111114)]
              : [c.surface, c.surfaceSoft],
        ),
        borderRadius: BorderRadius.circular(15),
        border: Border.all(
          color: activeHold ? c.blue : c.border,
          width: activeHold ? 1.5 : 1.0,
        ),
      ),
      child: Column(
        children: [
          Expanded(
            child: Row(
              children: [
                Expanded(
                  child: Listener(
                    key: const ValueKey('rd_portrait_trackpad'),
                    behavior: HitTestBehavior.opaque,
                    onPointerDown: (e) {
                      _pts[e.pointer] = e.localPosition;
                      if (_pts.length > _maxPts) _maxPts = _pts.length;
                      if (_pts.length == 1) {
                        final now = DateTime.now();
                        _downPos = e.localPosition;
                        _lastPos = e.localPosition;
                        _startAt = now;
                        _moved = 0;
                        _wheelAccum = 0;
                        final sinceLastTap = _lastTapUpAt != null
                            ? now.difference(_lastTapUpAt!).inMilliseconds
                            : 9999;
                        _pendingSecondTap = !widget.dragLockActive &&
                            !_leftBtnHeld &&
                            sinceLastTap <= 280 &&
                            (e.localPosition - _lastTapUpPos).distance <= 48.0;

                        _cancelLongPressTimer();
                        if (!widget.dragLockActive && !_leftBtnHeld) {
                          _longPressTimer = Timer(const Duration(milliseconds: 320), () {
                            if (!mounted ||
                                _pts.length != 1 ||
                                _maxPts != 1 ||
                                _moved >= 8 ||
                                _tapDragging ||
                                _longPressHolding) {
                              return;
                            }
                            _pendingSecondTap = false;
                            setState(() => _longPressHolding = true);
                            widget.controller.sendMouseButton(
                              'left',
                              'down',
                              nx: widget.controller.virtualMouseActive ? widget.controller.cursorNx : null,
                              ny: widget.controller.virtualMouseActive ? widget.controller.cursorNy : null,
                            );
                            NativeBridge.haptic(MicroHaptic.dragStart);
                          });
                        }
                      } else if (_pts.length == 2) {
                        _pendingSecondTap = false;
                        _endHoldIfActive();
                        final list = _pts.values.toList();
                        _lastFocal = (list[0] + list[1]) / 2;
                        _wheelAccum = 0;
                      }
                    },
                    onPointerMove: (e) {
                      if (!_pts.containsKey(e.pointer)) return;
                      _pts[e.pointer] = e.localPosition;
                      if (_pts.length >= 2) {
                        _cancelLongPressTimer();
                        final list = _pts.values.toList();
                        final focal = (list[0] + list[1]) / 2;
                        final d = focal - _lastFocal;
                        _lastFocal = focal;
                        _moved += d.distance;
                        _wheelAccum += d.dy;
                        int totalWheel = 0;
                        while (_wheelAccum.abs() >= 8) {
                          totalWheel += _wheelAccum > 0 ? 60 : -60;
                          _wheelAccum -= _wheelAccum > 0 ? 8 : -8;
                        }
                        if (totalWheel != 0) {
                          widget.controller.sendMouseWheel(
                            dy: totalWheel,
                            nx: widget.controller.virtualMouseActive ? widget.controller.cursorNx : null,
                            ny: widget.controller.virtualMouseActive ? widget.controller.cursorNy : null,
                          );
                          NativeBridge.haptic(MicroHaptic.wheelTick);
                        }
                      } else {
                        final delta = e.localPosition - _lastPos;
                        _lastPos = e.localPosition;
                        _moved += delta.distance;

                        if (_moved >= 8) {
                          _cancelLongPressTimer();
                        }

                        // Second tap landed within double-tap window:
                        // - Keep cursor rock-steady under 6dp wobble so double-tap lands on exact same pixel.
                        // - Moving past 6dp engages laptop-style Tap-and-Drag (left down + drag).
                        if (_pendingSecondTap) {
                          final totalDelta = e.localPosition - _downPos;
                          if (totalDelta.distance < 6.0) {
                            return;
                          }
                          _cancelLongPressTimer();
                          _pendingSecondTap = false;
                          setState(() => _tapDragging = true);
                          widget.controller.sendMouseButton(
                            'left',
                            'down',
                            nx: widget.controller.virtualMouseActive ? widget.controller.cursorNx : null,
                            ny: widget.controller.virtualMouseActive ? widget.controller.cursorNy : null,
                          );
                          NativeBridge.haptic(MicroHaptic.dragStart);
                          _applyPointerDelta(totalDelta, dragging: true);
                          return;
                        }

                        if (_tapDragging || _longPressHolding) {
                          _applyPointerDelta(delta, dragging: true);
                          return;
                        }

                        if (_moved > 2) {
                          _applyPointerDelta(delta, dragging: _isHoldingLeft);
                        }
                      }
                    },
                    onPointerUp: (e) {
                      _pts.remove(e.pointer);
                      if (_pts.isNotEmpty) return;

                      _cancelLongPressTimer();
                      if (_tapDragging || _longPressHolding) {
                        _endHoldIfActive();
                        _maxPts = 0;
                        return;
                      }

                      final wasSecondTap = _pendingSecondTap;
                      _pendingSecondTap = false;
                      final now = DateTime.now();
                      final dur = _startAt != null
                          ? now.difference(_startAt!).inMilliseconds
                          : 999;

                      if (_maxPts == 2 && _moved < 22 && dur < 320) {
                        _lastTapUpAt = null;
                        widget.controller.sendMouseButton(
                          'right',
                          'click',
                          nx: widget.controller.virtualMouseActive ? widget.controller.cursorNx : null,
                          ny: widget.controller.virtualMouseActive ? widget.controller.cursorNy : null,
                        );
                        NativeBridge.haptic(MicroHaptic.rightClick);
                        widget.onFeedback('鼠标右键');
                      } else if (_maxPts == 1 && _moved < 10 && dur < 300) {
                        widget.controller.sendMouseButton(
                          'left',
                          'click',
                          nx: widget.controller.virtualMouseActive ? widget.controller.cursorNx : null,
                          ny: widget.controller.virtualMouseActive ? widget.controller.cursorNy : null,
                        );
                        NativeBridge.haptic(
                          wasSecondTap ? MicroHaptic.doubleTap : MicroHaptic.tap,
                        );
                        _lastTapUpAt = now;
                        _lastTapUpPos = e.localPosition;
                      } else if (_moved >= 10) {
                        _lastTapUpAt = null;
                      }
                      _maxPts = 0;
                    },
                    onPointerCancel: (e) {
                      _pts.remove(e.pointer);
                      if (_pts.isEmpty) {
                        _pendingSecondTap = false;
                        _endHoldIfActive();
                        _maxPts = 0;
                      }
                    },
                    child: Center(
                      child: Padding(
                        padding: const EdgeInsets.symmetric(horizontal: 14),
                        child: Column(
                          mainAxisSize: MainAxisSize.min,
                          children: [
                            Text(
                              title,
                              textAlign: TextAlign.center,
                              style: TextStyle(
                                color: activeHold ? c.blue : c.text,
                                fontSize: 12.5,
                                fontWeight: FontWeight.w700,
                              ),
                            ),
                            const SizedBox(height: 5),
                            Text(
                              '轻点左键 · 连点双击 · 长按或点一下再滑拖拽\n双指轻点右键 · 右侧滚轮或双指滑动滚屏',
                              textAlign: TextAlign.center,
                              style: TextStyle(
                                color: c.dim,
                                fontSize: 10.5,
                                height: 1.45,
                              ),
                            ),
                          ],
                        ),
                      ),
                    ),
                  ),
                ),
                _PortraitScrollWheelRail(controller: widget.controller),
              ],
            ),
          ),

          Padding(
            padding: const EdgeInsets.fromLTRB(8, 0, 8, 8),
            child: Row(
              children: [
                Expanded(
                  flex: 4,
                  child: Listener(
                    behavior: HitTestBehavior.opaque,
                    onPointerDown: (_) {
                      if (_leftBtnHeld) return;
                      _leftBtnDownAt = DateTime.now();
                      setState(() => _leftBtnHeld = true);
                      NativeBridge.haptic(MicroHaptic.tap);
                      widget.controller.sendMouseButton(
                        'left',
                        'down',
                        nx: widget.controller.virtualMouseActive ? widget.controller.cursorNx : null,
                        ny: widget.controller.virtualMouseActive ? widget.controller.cursorNy : null,
                      );
                    },
                    onPointerUp: (_) {
                      if (!_leftBtnHeld) return;
                      final heldMs = _leftBtnDownAt != null
                          ? DateTime.now().difference(_leftBtnDownAt!).inMilliseconds
                          : 0;
                      setState(() => _leftBtnHeld = false);
                      widget.controller.sendMouseButton('left', 'up');
                      if (heldMs >= 220) {
                        NativeBridge.haptic(MicroHaptic.dragEnd);
                      }
                    },
                    onPointerCancel: (_) {
                      if (!_leftBtnHeld) return;
                      setState(() => _leftBtnHeld = false);
                      widget.controller.sendMouseButton('left', 'up');
                    },
                    child: Container(
                      height: 36,
                      decoration: BoxDecoration(
                        color: _leftBtnHeld ? c.blue : c.surfaceSoft,
                        borderRadius: BorderRadius.circular(9),
                        border: Border.all(
                          color: _leftBtnHeld ? c.blue : c.border,
                        ),
                      ),
                      alignment: Alignment.center,
                      child: Text(
                        _leftBtnHeld ? '左键按住' : '鼠标左键',
                        style: TextStyle(
                          fontSize: 11.5,
                          fontWeight: FontWeight.w700,
                          color: _leftBtnHeld ? Colors.white : c.text,
                        ),
                      ),
                    ),
                  ),
                ),
                const SizedBox(width: 6),
                Expanded(
                  flex: 3,
                  child: Listener(
                    behavior: HitTestBehavior.opaque,
                    onPointerDown: (_) {
                      NativeBridge.haptic(
                        widget.dragLockActive ? MicroHaptic.dragEnd : MicroHaptic.dragStart,
                      );
                      widget.onToggleDragLock();
                    },
                    child: Container(
                      height: 36,
                      decoration: BoxDecoration(
                        color: widget.dragLockActive ? c.blue : c.surfaceSoft,
                        borderRadius: BorderRadius.circular(9),
                        border: Border.all(
                          color: widget.dragLockActive ? c.blue : c.border,
                        ),
                      ),
                      alignment: Alignment.center,
                      child: Text(
                        widget.dragLockActive ? '拖拽中' : '拖拽锁',
                        style: TextStyle(
                          fontSize: 11.5,
                          fontWeight: FontWeight.w700,
                          color: widget.dragLockActive ? Colors.white : c.text,
                        ),
                      ),
                    ),
                  ),
                ),
                const SizedBox(width: 6),
                Expanded(
                  flex: 4,
                  child: Listener(
                    behavior: HitTestBehavior.opaque,
                    onPointerDown: (_) {
                      if (_rightBtnHeld) return;
                      setState(() => _rightBtnHeld = true);
                      NativeBridge.haptic(MicroHaptic.rightClick);
                    },
                    onPointerUp: (_) {
                      if (!_rightBtnHeld) return;
                      setState(() => _rightBtnHeld = false);
                      widget.controller.sendMouseButton(
                        'right',
                        'click',
                        nx: widget.controller.virtualMouseActive ? widget.controller.cursorNx : null,
                        ny: widget.controller.virtualMouseActive ? widget.controller.cursorNy : null,
                      );
                    },
                    onPointerCancel: (_) {
                      if (!_rightBtnHeld) return;
                      setState(() => _rightBtnHeld = false);
                    },
                    child: Container(
                      height: 36,
                      decoration: BoxDecoration(
                        color: _rightBtnHeld ? c.blue : c.surfaceSoft,
                        borderRadius: BorderRadius.circular(9),
                        border: Border.all(
                          color: _rightBtnHeld ? c.blue : c.border,
                        ),
                      ),
                      alignment: Alignment.center,
                      child: Text(
                        '鼠标右键',
                        style: TextStyle(
                          fontSize: 11.5,
                          fontWeight: FontWeight.w700,
                          color: _rightBtnHeld ? Colors.white : c.text,
                        ),
                      ),
                    ),
                  ),
                ),
              ],
            ),
          ),
        ],
      ),
    );
  }
}

class _SidebarBtn extends StatelessWidget {
  const _SidebarBtn({
    required this.icon,
    required this.label,
    required this.onTap,
    this.active = false,
  });

  final IconData icon;
  final String label;
  final VoidCallback onTap;
  final bool active;

  @override
  Widget build(BuildContext context) {
    return InkWell(
      borderRadius: BorderRadius.circular(11),
      onTap: onTap,
      child: Container(
        width: 56,
        padding: const EdgeInsets.symmetric(vertical: 8),
        decoration: BoxDecoration(
          color: active ? const Color(0xFF1A60FA).withValues(alpha: 0.28) : Colors.transparent,
          borderRadius: BorderRadius.circular(11),
          border: active ? Border.all(color: const Color(0xFF60A5FA)) : null,
        ),
        child: Column(
          mainAxisSize: MainAxisSize.min,
          children: [
            Icon(
              icon,
              size: 22,
              color: active ? const Color(0xFF93C5FD) : Colors.white.withValues(alpha: 0.9),
            ),
            const SizedBox(height: 3),
            Text(
              label,
              textAlign: TextAlign.center,
              maxLines: 1,
              overflow: TextOverflow.ellipsis,
              style: TextStyle(
                fontSize: 10,
                fontWeight: FontWeight.w600,
                color: active ? const Color(0xFFBFDBFE) : Colors.white.withValues(alpha: 0.8),
              ),
            ),
          ],
        ),
      ),
    );
  }
}

class _SidePopoverCard extends StatelessWidget {
  const _SidePopoverCard({required this.children});
  final List<Widget> children;

  @override
  Widget build(BuildContext context) {
    return Material(
      color: const Color(0xFF16161A).withValues(alpha: 0.96),
      borderRadius: BorderRadius.circular(14),
      elevation: 14,
      child: Container(
        width: 186,
        padding: const EdgeInsets.all(6),
        decoration: BoxDecoration(
          borderRadius: BorderRadius.circular(14),
          border: Border.all(color: const Color(0xFF32323A)),
        ),
        child: Column(
          mainAxisSize: MainAxisSize.min,
          crossAxisAlignment: CrossAxisAlignment.stretch,
          children: children,
        ),
      ),
    );
  }
}

class _PopoverItem extends StatelessWidget {
  const _PopoverItem({
    required this.icon,
    required this.label,
    required this.onTap,
    this.highlight = false,
    this.danger = false,
  });

  final IconData icon;
  final String label;
  final VoidCallback onTap;
  final bool highlight;
  final bool danger;

  @override
  Widget build(BuildContext context) {
    final fg = danger
        ? const Color(0xFFFCA5A5)
        : highlight
            ? Colors.white
            : const Color(0xFFF3F3F5);
    return InkWell(
      borderRadius: BorderRadius.circular(9),
      onTap: onTap,
      child: Container(
        padding: const EdgeInsets.symmetric(horizontal: 10, vertical: 9),
        decoration: BoxDecoration(
          color: highlight ? const Color(0xFF1A60FA) : Colors.transparent,
          borderRadius: BorderRadius.circular(9),
        ),
        child: Row(
          children: [
            Icon(icon, size: 16, color: fg),
            const SizedBox(width: 8),
            Expanded(
              child: Text(
                label,
                maxLines: 1,
                overflow: TextOverflow.ellipsis,
                style: TextStyle(fontSize: 11.5, fontWeight: FontWeight.w700, color: fg),
              ),
            ),
          ],
        ),
      ),
    );
  }
}

class _TopMiniBtn extends StatelessWidget {
  const _TopMiniBtn({
    this.icon,
    this.label,
    this.tooltip,
    this.active = false,
    required this.onTap,
  });

  final IconData? icon;
  final String? label;
  final String? tooltip;
  final bool active;
  final VoidCallback onTap;

  @override
  Widget build(BuildContext context) {
    final c = context.hubColors;
    final child = InkWell(
      borderRadius: BorderRadius.circular(8),
      onTap: onTap,
      child: Container(
        height: 30,
        constraints: const BoxConstraints(minWidth: 30),
        padding: EdgeInsets.symmetric(horizontal: label != null ? 9 : 6),
        decoration: BoxDecoration(
          color: active ? c.surfacePill : c.surfaceSoft,
          borderRadius: BorderRadius.circular(8),
          border: Border.all(
            color: active ? c.blue : c.border,
          ),
        ),
        alignment: Alignment.center,
        child: label != null
            ? Text(
                label!,
                style: TextStyle(
                  fontSize: 11,
                  fontWeight: FontWeight.w700,
                  color: active ? c.blueStrong : c.text,
                ),
              )
            : Icon(icon, size: 17, color: c.text),
      ),
    );
    return tooltip != null ? Tooltip(message: tooltip!, child: child) : child;
  }
}

class _DockActionBtn extends StatelessWidget {
  const _DockActionBtn({
    required this.icon,
    required this.label,
    required this.onTap,
    this.primary = false,
  });

  final IconData icon;
  final String label;
  final VoidCallback onTap;
  final bool primary;

  @override
  Widget build(BuildContext context) {
    final c = context.hubColors;
    return Material(
      color: primary ? c.blue : c.surfaceSoft,
      borderRadius: BorderRadius.circular(11),
      child: InkWell(
        borderRadius: BorderRadius.circular(11),
        onTap: () {
          NativeBridge.haptic(MicroHaptic.tap);
          onTap();
        },
        child: Container(
          height: 48,
          decoration: BoxDecoration(
            borderRadius: BorderRadius.circular(11),
            border: Border.all(
              color: primary ? c.blue : c.border,
            ),
          ),
          child: Column(
            mainAxisAlignment: MainAxisAlignment.center,
            children: [
              Icon(icon, size: 18, color: primary ? Colors.white : c.blue),
              const SizedBox(height: 2),
              Text(
                label,
                maxLines: 1,
                overflow: TextOverflow.ellipsis,
                style: TextStyle(
                  fontSize: 10.5,
                  fontWeight: FontWeight.w700,
                  color: primary ? Colors.white : c.text,
                ),
              ),
            ],
          ),
        ),
      ),
    );
  }
}

/// Tactile 0ms physical-style Mouse Scroll Wheel Roller for portrait mode:
/// - Zero touch slop via raw [Listener] (tracks the very first pixel of thumb movement).
/// - Renders realistic 3D cylindrical mouse-wheel ribs that visibly roll 1:1 with your finger,
///   plus a glowing touch indicator band and active ▲/▼ direction indicators.
/// - Supports smooth flick inertia (free-spinning wheel decay, instant stop on touch) and
///   quick tap on top/bottom halves for single-notch stepping.
class _PortraitScrollWheelRail extends StatefulWidget {
  const _PortraitScrollWheelRail({required this.controller});
  final RemoteDesktopController controller;

  @override
  State<_PortraitScrollWheelRail> createState() => _PortraitScrollWheelRailState();
}

class _PortraitScrollWheelRailState extends State<_PortraitScrollWheelRail> {
  final ValueNotifier<double> _phase = ValueNotifier<double>(0.0);
  int? _activePointer;
  double _lastY = 0;
  double _downY = 0;
  double _touchY = -1;
  double _totalMove = 0;
  DateTime? _downAt;
  DateTime? _lastMoveAt;
  double _velY = 0; // dp/s
  double _wheelAccum = 0;
  int _activeDir = 0; // -1 up, +1 down, 0 idle
  bool _targetSynced = false;
  Timer? _spinTimer;

  @override
  void dispose() {
    _spinTimer?.cancel();
    _phase.dispose();
    super.dispose();
  }

  void _stopSpin() {
    _spinTimer?.cancel();
    _spinTimer = null;
  }

  void _emitWheel(int dy) {
    final syncCoords = !_targetSynced && widget.controller.virtualMouseActive;
    _targetSynced = true;
    widget.controller.sendMouseWheel(
      dy: dy,
      nx: syncCoords ? widget.controller.cursorNx : null,
      ny: syncCoords ? widget.controller.cursorNy : null,
    );
    NativeBridge.haptic(MicroHaptic.wheelTick);
  }

  void _advanceRoller(double dy, {required double stepPx}) {
    _phase.value += dy;
    _wheelAccum += dy;
    int totalWheel = 0;
    while (_wheelAccum.abs() >= stepPx) {
      // Rolling physical mouse wheel DOWN (+dy, thumb pulls down) scrolls content DOWN (-120)
      totalWheel += _wheelAccum > 0 ? -120 : 120;
      _wheelAccum -= _wheelAccum > 0 ? stepPx : -stepPx;
    }
    if (totalWheel != 0) {
      _emitWheel(totalWheel);
    }
  }

  void _startInertiaSpin() {
    _stopSpin();
    if (_velY.abs() < 320) {
      setState(() => _activeDir = 0);
      return;
    }
    var spinVel = _velY.clamp(-2400.0, 2400.0);
    _spinTimer = Timer.periodic(const Duration(milliseconds: 16), (t) {
      if (!mounted || spinVel.abs() < 45) {
        t.cancel();
        _spinTimer = null;
        if (mounted) setState(() => _activeDir = 0);
        return;
      }
      final stepDy = spinVel * 0.016;
      _advanceRoller(stepDy, stepPx: 9.0);
      spinVel *= 0.87;
    });
  }

  @override
  Widget build(BuildContext context) {
    final active = _activePointer != null || _spinTimer != null;
    return LayoutBuilder(
      builder: (context, constraints) {
        final railH = constraints.maxHeight;
        return Listener(
          key: const ValueKey('rd_portrait_scroll_wheel'),
          behavior: HitTestBehavior.opaque,
          onPointerDown: (e) {
            if (_activePointer != null) return;
            _stopSpin();
            _activePointer = e.pointer;
            _downY = e.localPosition.dy;
            _lastY = e.localPosition.dy;
            _totalMove = 0;
            _downAt = DateTime.now();
            _lastMoveAt = _downAt;
            _velY = 0;
            _wheelAccum = 0;
            _targetSynced = false;
            setState(() {
              _touchY = e.localPosition.dy - 10.0;
              _activeDir = 0;
            });
          },
          onPointerMove: (e) {
            if (_activePointer != e.pointer) return;
            final now = DateTime.now();
            final dtMs = _lastMoveAt != null
                ? math.max(4, now.difference(_lastMoveAt!).inMilliseconds)
                : 16;
            _lastMoveAt = now;
            final dy = e.localPosition.dy - _lastY;
            _lastY = e.localPosition.dy;
            _totalMove += dy.abs();

            final instVel = (dy / dtMs) * 1000.0;
            _velY = _velY * 0.4 + instVel * 0.6;

            final dir = dy > 0.3 ? 1 : (dy < -0.3 ? -1 : _activeDir);
            final stepPx = _velY.abs() > 750 ? 6.5 : 9.0;
            _advanceRoller(dy, stepPx: stepPx);

            setState(() {
              _touchY = e.localPosition.dy - 10.0;
              _activeDir = dir;
            });
          },
          onPointerUp: (e) {
            if (_activePointer != e.pointer) return;
            _activePointer = null;
            final dur = _downAt != null
                ? DateTime.now().difference(_downAt!).inMilliseconds
                : 999;
            setState(() => _touchY = -1);

            if (_totalMove < 6 && dur < 220 && railH > 1) {
              final tapUp = _downY < railH / 2;
              _phase.value += tapUp ? -14.0 : 14.0;
              _emitWheel(tapUp ? 120 : -120);
              setState(() => _activeDir = 0);
            } else {
              _startInertiaSpin();
            }
          },
          onPointerCancel: (e) {
            if (_activePointer != e.pointer) return;
            _activePointer = null;
            _stopSpin();
            setState(() {
              _touchY = -1;
              _activeDir = 0;
            });
          },
          child: Builder(
            builder: (context) {
              final c = context.hubColors;
              final isDark = Theme.of(context).brightness == Brightness.dark;
              return Container(
                width: 46,
                margin: const EdgeInsets.fromLTRB(2, 10, 8, 10),
                decoration: BoxDecoration(
                  gradient: LinearGradient(
                    begin: Alignment.centerLeft,
                    end: Alignment.centerRight,
                    colors: isDark
                        ? const [Color(0xFF0E0E11), Color(0xFF1B1B20), Color(0xFF0E0E11)]
                        : const [Color(0xFFE1ECFC), Color(0xFFF3F8FF), Color(0xFFE1ECFC)],
                  ),
                  borderRadius: BorderRadius.circular(16),
                  border: Border.all(
                    color: active ? c.blue : c.border,
                    width: active ? 1.5 : 1.1,
                  ),
                  boxShadow: active
                      ? [
                          BoxShadow(
                            color: c.blue.withValues(alpha: 0.22),
                            blurRadius: 10,
                          ),
                        ]
                      : const [],
                ),
                child: ClipRRect(
                  borderRadius: BorderRadius.circular(15),
                  child: Stack(
                    fit: StackFit.expand,
                    children: [
                      ValueListenableBuilder<double>(
                        valueListenable: _phase,
                        builder: (_, phase, __) => CustomPaint(
                          painter: _ScrollWheelRollerPainter(
                            phasePx: phase,
                            touchY: _touchY,
                            active: active,
                            isDark: isDark,
                          ),
                        ),
                      ),
                      Column(
                        mainAxisAlignment: MainAxisAlignment.spaceBetween,
                        children: [
                          Padding(
                            padding: const EdgeInsets.only(top: 5),
                            child: Icon(
                              Icons.keyboard_arrow_up_rounded,
                              size: 18,
                              color: _activeDir < 0
                                  ? c.blue
                                  : c.blue.withValues(alpha: 0.65),
                            ),
                          ),
                          Padding(
                            padding: const EdgeInsets.only(bottom: 5),
                            child: Icon(
                              Icons.keyboard_arrow_down_rounded,
                              size: 18,
                              color: _activeDir > 0
                                  ? c.blue
                                  : c.blue.withValues(alpha: 0.65),
                            ),
                          ),
                        ],
                      ),
                    ],
                  ),
                ),
              );
            },
          ),
        );
      },
    );
  }
}

class _ScrollWheelRollerPainter extends CustomPainter {
  const _ScrollWheelRollerPainter({
    required this.phasePx,
    required this.touchY,
    required this.active,
    this.isDark = true,
  });

  final double phasePx;
  final double touchY;
  final bool active;
  final bool isDark;

  @override
  void paint(Canvas canvas, Size size) {
    const topPad = 26.0;
    const bottomPad = 26.0;
    final trackH = size.height - topPad - bottomPad;
    if (trackH <= 16) return;

    final wheelRect = Rect.fromLTWH(6, topPad, size.width - 12, trackH);
    canvas.drawRRect(
      RRect.fromRectAndRadius(wheelRect, const Radius.circular(10)),
      Paint()
        ..shader = LinearGradient(
          begin: Alignment.topCenter,
          end: Alignment.bottomCenter,
          colors: isDark
              ? const [
                  Color(0xFF0E0E11),
                  Color(0xFF222228),
                  Color(0xFF2C2C34),
                  Color(0xFF222228),
                  Color(0xFF0E0E11),
                ]
              : const [
                  Color(0xFFD5E4FA),
                  Color(0xFFEAF3FF),
                  Color(0xFFFFFFFF),
                  Color(0xFFEAF3FF),
                  Color(0xFFD5E4FA),
                ],
          stops: const [0.0, 0.25, 0.5, 0.75, 1.0],
        ).createShader(wheelRect),
    );

    if (touchY >= 0) {
      final glowY = touchY.clamp(topPad + 12, size.height - bottomPad - 12);
      final glowRect = Rect.fromCenter(
        center: Offset(size.width / 2, glowY),
        width: size.width - 8,
        height: 44,
      );
      canvas.drawRRect(
        RRect.fromRectAndRadius(glowRect, const Radius.circular(10)),
        Paint()
          ..color = (isDark ? const Color(0xFF60A5FA) : const Color(0xFF1A60FA))
              .withValues(alpha: isDark ? 0.26 : 0.18)
          ..maskFilter = const MaskFilter.blur(BlurStyle.normal, 8),
      );
    }

    const ribSpacing = 12.0;
    final offset = phasePx % ribSpacing;
    final centerY = topPad + trackH / 2;
    final halfH = trackH / 2;

    for (double y = topPad + offset; y <= size.height - bottomPad; y += ribSpacing) {
      if (y < topPad + 2 || y > size.height - bottomPad - 2) continue;
      final normFromCenter = ((y - centerY) / halfH).abs().clamp(0.0, 1.0);
      final cylFactor = math.cos(normFromCenter * (math.pi / 2)).clamp(0.15, 1.0);

      final ribW = (size.width - 16) * (0.76 + 0.24 * cylFactor);
      final ribH = 2.1 + 1.1 * cylFactor;
      final ribRect = Rect.fromCenter(center: Offset(size.width / 2, y), width: ribW, height: ribH);

      final baseColor = isDark
          ? (active ? const Color(0xFF93C5FD) : const Color(0xFF60A5FA))
          : (active ? const Color(0xFF1A60FA) : const Color(0xFF6B8FC7));
      final shadowColor = isDark
          ? const Color(0xFF050507).withValues(alpha: 0.65 * cylFactor)
          : const Color(0xFFFFFFFF).withValues(alpha: 0.85 * cylFactor);
      canvas.drawRRect(
        RRect.fromRectAndRadius(ribRect.shift(const Offset(0, 1.4)), const Radius.circular(2)),
        Paint()..color = shadowColor,
      );
      canvas.drawRRect(
        RRect.fromRectAndRadius(ribRect, const Radius.circular(2)),
        Paint()..color = baseColor.withValues(alpha: (active ? 0.82 : 0.52) * cylFactor),
      );
    }
  }

  @override
  bool shouldRepaint(covariant _ScrollWheelRollerPainter oldDelegate) =>
      oldDelegate.phasePx != phasePx ||
      oldDelegate.touchY != touchY ||
      oldDelegate.active != active ||
      oldDelegate.isDark != isDark;
}

class _MeasureOverlayHeight extends StatefulWidget {
  const _MeasureOverlayHeight({
    required this.onHeightChanged,
    required this.child,
  });

  final ValueChanged<double> onHeightChanged;
  final Widget child;

  @override
  State<_MeasureOverlayHeight> createState() => _MeasureOverlayHeightState();
}

class _MeasureOverlayHeightState extends State<_MeasureOverlayHeight> {
  final GlobalKey _key = GlobalKey();
  double _lastHeight = -1;

  void _report() {
    if (!mounted) return;
    final box = _key.currentContext?.findRenderObject();
    if (box is RenderBox && box.hasSize) {
      final h = box.size.height;
      if ((h - _lastHeight).abs() > 0.5) {
        _lastHeight = h;
        widget.onHeightChanged(h);
      }
    }
  }

  @override
  Widget build(BuildContext context) {
    WidgetsBinding.instance.addPostFrameCallback((_) => _report());
    return KeyedSubtree(
      key: _key,
      child: widget.child,
    );
  }
}
