import 'dart:async';
import 'dart:math' as math;

import 'package:flutter/material.dart';

import '../services/native_bridge.dart';
import '../services/remote_desktop_controller.dart';

/// NetEase UU-style silky 120Hz floating virtual mouse featuring:
/// - **Fixed arrow-to-body offset** (arrow is ALWAYS locked at top-left of mouse body, never flips/drifts).
/// - **Edge overscroll push**: [computeEdgePush] smoothly pushes the desktop canvas up/left near
///   the bottom/right edges so the mouse body sits comfortably in the black margin while the arrow
///   reaches 100% edge pixels (Windows taskbar, top-right close buttons, system tray).
/// - **Click-only PC response**: moving/aiming updates [RemoteDesktopController.virtualCursor]
///   locally at 120Hz without moving the PC cursor or rebuilding the page tree.
/// - **4-Way Analog Scroll Joystick**: pressing & holding the scroll wheel capsule morphs into a
///   translucent `+` cross joystick (`▲ ▼ ◄ ►` + draggable blue orb) for continuous proportional
///   vertical & horizontal scrolling right under the pointer arrow.
class RemoteDesktopVirtualMouse extends StatefulWidget {
  const RemoteDesktopVirtualMouse({
    super.key,
    required this.controller,
    required this.viewportSize,
    required this.videoRect,
    required this.scale,
    required this.effectivePan,
    required this.edgePush,
    required this.onFeedback,
    this.showMouseBody = true,
    this.externalActive = false,
    this.onPointerClaimed,
  });

  static const double mouseW = 100;
  static const double mouseH = 124;
  static const double tipGapX = 9;
  static const double tipGapY = 5;
  static const double edgeMargin = 10;

  static const double joystickSize = 156;
  static const double joystickMaxRadius = 54;
  static const double joystickDeadzone = 8;

  /// Scales down gracefully on short portrait video viewports (< 280dp height)
  /// while keeping full NetEase UU dimensions on landscape viewports.
  static double layoutScaleFor(Size viewportSize) {
    if (viewportSize.height > 0 && viewportSize.height < 280) {
      return (viewportSize.height / 320).clamp(0.62, 0.90);
    }
    return 1.0;
  }

  /// Safe viewport box for the virtual mouse tip so its fixed-offset body stays
  /// completely inside [viewportSize] above [visibleBottom] with zero canvas edge push.
  static Rect safeTipRect(Size viewportSize, {double? visibleBottom}) {
    final s = layoutScaleFor(viewportSize);
    final effectiveBottom = (visibleBottom ?? viewportSize.height).clamp(24.0, viewportSize.height);
    final maxTipX = (viewportSize.width - (tipGapX + mouseW + edgeMargin) * s).clamp(12.0, viewportSize.width);
    final maxTipY = (effectiveBottom - (tipGapY + mouseH + edgeMargin) * s).clamp(12.0, effectiveBottom);
    const minTipX = 6.0;
    const minTipY = 6.0;
    return Rect.fromLTRB(
      math.min(minTipX, maxTipX),
      math.min(minTipY, maxTipY),
      maxTipX,
      maxTipY,
    );
  }

  /// Computes how much the desktop canvas should be pushed (up/left) so the fixed mouse body
  /// stays comfortably inside [viewportSize] even when the pointer aims at the very bottom/right edge.
  static Offset computeEdgePush({
    required double cursorNx,
    required double cursorNy,
    required Size viewportSize,
    required Rect videoRect,
    required double scale,
    required Offset basePan,
    double? visibleBottom,
  }) {
    if (viewportSize.width <= 1 ||
        viewportSize.height <= 1 ||
        videoRect.width <= 1 ||
        videoRect.height <= 1) {
      return Offset.zero;
    }
    final baseTip = Offset(
      videoRect.left + cursorNx * videoRect.width,
      videoRect.top + cursorNy * videoRect.height,
    );
    final center = Offset(viewportSize.width / 2, viewportSize.height / 2);
    final naturalTip = (baseTip - center) * scale + center + basePan;

    final safe = safeTipRect(viewportSize, visibleBottom: visibleBottom);
    double pushX = 0;
    double pushY = 0;
    if (naturalTip.dx > safe.right) {
      pushX = safe.right - naturalTip.dx;
    } else if (naturalTip.dx < safe.left) {
      pushX = safe.left - naturalTip.dx;
    }
    if (naturalTip.dy > safe.bottom) {
      pushY = safe.bottom - naturalTip.dy;
    } else if (naturalTip.dy < safe.top) {
      pushY = safe.top - naturalTip.dy;
    }
    return Offset(pushX, pushY);
  }

  final RemoteDesktopController controller;
  final Size viewportSize;
  final Rect videoRect;
  final double scale;
  final Offset effectivePan;
  final Offset edgePush;
  final ValueChanged<String> onFeedback;
  final bool showMouseBody;
  final bool externalActive;
  final ValueChanged<int>? onPointerClaimed;

  @override
  State<RemoteDesktopVirtualMouse> createState() => RemoteDesktopVirtualMouseState();
}

class RemoteDesktopVirtualMouseState extends State<RemoteDesktopVirtualMouse> {
  bool _leftPressed = false;
  bool _leftDragging = false;
  bool _rightPressed = false;
  bool _rightDragging = false;
  bool _bodyDragging = false;
  bool _midPressed = false;
  bool _midDragging = false;

  int? _leftPointer;
  Offset _leftStartPos = Offset.zero;
  Offset _leftLastPos = Offset.zero;
  double _leftStartNx = 0.5;
  double _leftStartNy = 0.5;
  DateTime? _lastLeftClickAt;
  double _lastLeftClickNx = 0.5;
  double _lastLeftClickNy = 0.5;

  int? _rightPointer;
  Offset _rightStartPos = Offset.zero;
  Offset _rightLastPos = Offset.zero;
  double _rightStartNx = 0.5;
  double _rightStartNy = 0.5;

  int? _bodyPointer;
  Offset _bodyLastPos = Offset.zero;

  // Waist '=' button: quick tap = middle click; press & drag = UU-style 4-way grab scroll (✥)
  int? _midPointer;
  Offset _midStartPos = Offset.zero;
  Offset _midLastPos = Offset.zero;
  DateTime? _midDownAt;
  double _midAnchorNx = 0.5;
  double _midAnchorNy = 0.5;
  bool _midTargetSynced = false;
  double _midWheelAccumY = 0;
  double _midWheelAccumX = 0;

  // 4-Way Analog Scroll Wheel Joystick state (UU-style press-and-push cross pad)
  int? _scrollPointer;
  bool _scrollJoystickActive = false;
  Offset _scrollDownGlobal = Offset.zero;
  double _scrollDownLocalY = 21;
  DateTime? _scrollDownAt;
  bool _scrollMoved = false;
  bool _scrollTargetSynced = false;
  Offset _joystickKnob = Offset.zero;
  double _joyAccumY = 0;
  double _joyAccumX = 0;
  Timer? _scrollTickTimer;

  // Edge auto-pan state when the user pushes/holds the mouse against a screen edge
  Timer? _edgeAutoPanTimer;
  bool _edgeAutoPanSendToPc = false;
  double? _edgeContactX;
  double? _edgeContactY;
  double? _edgePeakX;
  double? _edgePeakY;
  double _edgeOverpushX = 0; // >0 pushing right, <0 pushing left
  double _edgeOverpushY = 0; // >0 pushing down, <0 pushing up
  Offset _activeViewportPos = Offset.zero;

  @override
  void dispose() {
    _scrollTickTimer?.cancel();
    _edgeAutoPanTimer?.cancel();
    super.dispose();
  }

  /// Cancels any active single-finger press/drag/joystick cleanly (without firing clicks)
  /// when a multi-finger viewport gesture (pinch-zoom / two-finger pan) takes over.
  void cancelActiveGestures() {
    final hadVisual = _leftPressed ||
        _leftDragging ||
        _rightPressed ||
        _rightDragging ||
        _bodyDragging ||
        _midPressed ||
        _midDragging ||
        _scrollJoystickActive;
    final hadAny = hadVisual ||
        _leftPointer != null ||
        _rightPointer != null ||
        _bodyPointer != null ||
        _midPointer != null ||
        _scrollPointer != null;
    if (!hadAny) return;

    if (_leftDragging) {
      widget.controller.sendMouseButton('left', 'up');
    }
    if (_rightDragging) {
      widget.controller.sendMouseButton('right', 'up');
    }
    _scrollTickTimer?.cancel();
    _scrollTickTimer = null;
    _stopEdgeAutoPan();

    _leftPointer = null;
    _rightPointer = null;
    _bodyPointer = null;
    _midPointer = null;
    _scrollPointer = null;

    if (hadVisual && mounted) {
      setState(() {
        _leftPressed = false;
        _leftDragging = false;
        _rightPressed = false;
        _rightDragging = false;
        _bodyDragging = false;
        _midPressed = false;
        _midDragging = false;
        _scrollJoystickActive = false;
        _joystickKnob = Offset.zero;
      });
    } else {
      _leftPressed = false;
      _leftDragging = false;
      _rightPressed = false;
      _rightDragging = false;
      _bodyDragging = false;
      _midPressed = false;
      _midDragging = false;
      _scrollJoystickActive = false;
      _joystickKnob = Offset.zero;
    }
  }

  Offset _toViewportLocal(Offset globalPos) {
    final ro = context.findRenderObject();
    if (ro is RenderBox && ro.hasSize) {
      return ro.globalToLocal(globalPos);
    }
    return globalPos;
  }

  void _stopEdgeAutoPan() {
    _edgeAutoPanTimer?.cancel();
    _edgeAutoPanTimer = null;
    _edgeAutoPanSendToPc = false;
    _edgeContactX = null;
    _edgeContactY = null;
    _edgePeakX = null;
    _edgePeakY = null;
    _edgeOverpushX = 0;
    _edgeOverpushY = 0;
  }

  void _updateEdgeAutoPan(Offset globalPos, Offset step, {required bool sendToPc}) {
    if (!widget.showMouseBody) {
      _stopEdgeAutoPan();
      return;
    }
    _edgeAutoPanSendToPc = sendToPc;
    final local = _toViewportLocal(globalPos);
    _activeViewportPos = local;

    final basePan = widget.effectivePan - widget.edgePush;
    final livePush = RemoteDesktopVirtualMouse.computeEdgePush(
      cursorNx: widget.controller.cursorNx,
      cursorNy: widget.controller.cursorNy,
      viewportSize: widget.viewportSize,
      videoRect: widget.videoRect,
      scale: widget.scale,
      basePan: basePan,
    );
    final pushX = widget.edgePush.dx.abs() >= livePush.dx.abs() ? widget.edgePush.dx : livePush.dx;
    final pushY = widget.edgePush.dy.abs() >= livePush.dy.abs() ? widget.edgePush.dy : livePush.dy;
    const bezelZone = 34.0;
    final nearBottomBezel = local.dy >= widget.viewportSize.height - bezelZone;
    final nearRightBezel = local.dx >= widget.viewportSize.width - bezelZone;
    final nearTopBezel = local.dy <= bezelZone;
    final nearLeftBezel = local.dx <= bezelZone;

    // Vertical edge overpush detection.
    // On 120Hz phones, gentle reverse pulls are only ~0.5..1.5dp per event, so ANY clear reverse
    // movement (step < -0.35 or pulling > 1.8dp back from peak) MUST cancel auto-pan immediately
    // so auto-pan never fights the user trying to move back up from the bottom edge!
    if (pushY < -0.5 && widget.controller.cursorNy < 0.999) {
      final reversed = step.dy < -0.35 || (_edgePeakY != null && globalPos.dy < _edgePeakY! - 1.8);
      if (reversed) {
        _edgeContactY = null;
        _edgePeakY = null;
        _edgeOverpushY = 0;
      } else if (step.dy > 0) {
        _edgeContactY ??= globalPos.dy;
        _edgePeakY = _edgePeakY == null ? globalPos.dy : math.max(_edgePeakY!, globalPos.dy);
        _edgeOverpushY = math.max(0.0, globalPos.dy - _edgeContactY!);
        if (nearBottomBezel && step.dy > 0.35) {
          _edgeOverpushY = math.max(_edgeOverpushY, 18.0);
        }
      }
    } else if (pushY > 0.5 && widget.controller.cursorNy > 0.001) {
      final reversed = step.dy > 0.35 || (_edgePeakY != null && globalPos.dy > _edgePeakY! + 1.8);
      if (reversed) {
        _edgeContactY = null;
        _edgePeakY = null;
        _edgeOverpushY = 0;
      } else if (step.dy < 0) {
        _edgeContactY ??= globalPos.dy;
        _edgePeakY = _edgePeakY == null ? globalPos.dy : math.min(_edgePeakY!, globalPos.dy);
        _edgeOverpushY = math.min(0.0, globalPos.dy - _edgeContactY!);
        if (nearTopBezel && step.dy < -0.35) {
          _edgeOverpushY = math.min(_edgeOverpushY, -18.0);
        }
      }
    } else {
      _edgeContactY = null;
      _edgePeakY = null;
      _edgeOverpushY = 0;
    }

    // Horizontal edge overpush detection
    if (pushX < -0.5 && widget.controller.cursorNx < 0.999) {
      final reversed = step.dx < -0.35 || (_edgePeakX != null && globalPos.dx < _edgePeakX! - 1.8);
      if (reversed) {
        _edgeContactX = null;
        _edgePeakX = null;
        _edgeOverpushX = 0;
      } else if (step.dx > 0) {
        _edgeContactX ??= globalPos.dx;
        _edgePeakX = _edgePeakX == null ? globalPos.dx : math.max(_edgePeakX!, globalPos.dx);
        _edgeOverpushX = math.max(0.0, globalPos.dx - _edgeContactX!);
        if (nearRightBezel && step.dx > 0.35) {
          _edgeOverpushX = math.max(_edgeOverpushX, 18.0);
        }
      }
    } else if (pushX > 0.5 && widget.controller.cursorNx > 0.001) {
      final reversed = step.dx > 0.35 || (_edgePeakX != null && globalPos.dx > _edgePeakX! + 1.8);
      if (reversed) {
        _edgeContactX = null;
        _edgePeakX = null;
        _edgeOverpushX = 0;
      } else if (step.dx < 0) {
        _edgeContactX ??= globalPos.dx;
        _edgePeakX = _edgePeakX == null ? globalPos.dx : math.min(_edgePeakX!, globalPos.dx);
        _edgeOverpushX = math.min(0.0, globalPos.dx - _edgeContactX!);
        if (nearLeftBezel && step.dx < -0.35) {
          _edgeOverpushX = math.min(_edgeOverpushX, -18.0);
        }
      }
    } else {
      _edgeContactX = null;
      _edgePeakX = null;
      _edgeOverpushX = 0;
    }

    final wantPan = _edgeOverpushX.abs() >= 3.5 || _edgeOverpushY.abs() >= 3.5;
    if (wantPan) {
      _edgeAutoPanTimer ??= Timer.periodic(
        const Duration(milliseconds: 16),
        (_) => _onEdgeAutoPanTick(),
      );
    } else {
      _edgeAutoPanTimer?.cancel();
      _edgeAutoPanTimer = null;
    }
  }

  void _onEdgeAutoPanTick() {
    if (!mounted || (!_bodyDragging && !_leftDragging && !_rightDragging)) {
      _stopEdgeAutoPan();
      return;
    }
    final effW = widget.videoRect.width * widget.scale;
    final effH = widget.videoRect.height * widget.scale;
    if (effW <= 1 || effH <= 1) return;

    const bezelZone = 34.0;
    double vx = 0;
    double vy = 0;

    if (_edgeOverpushY >= 3.5) {
      if (widget.controller.cursorNy >= 0.999) {
        _edgeContactY = null;
        _edgePeakY = null;
        _edgeOverpushY = 0;
      } else {
        final overFactor = ((_edgeOverpushY - 3.5) / 22.0).clamp(0.0, 1.0);
        final bezelFactor = _activeViewportPos.dy >= widget.viewportSize.height - bezelZone
            ? ((_activeViewportPos.dy - (widget.viewportSize.height - bezelZone)) / bezelZone)
                .clamp(0.0, 1.0)
            : 0.0;
        final t = math.max(overFactor, bezelFactor);
        vy = 240.0 + 400.0 * t; // 240..640 dp/s -> full taskbar push in ~0.25-0.35s
      }
    } else if (_edgeOverpushY <= -3.5) {
      if (widget.controller.cursorNy <= 0.001) {
        _edgeContactY = null;
        _edgePeakY = null;
        _edgeOverpushY = 0;
      } else {
        final overFactor = ((-_edgeOverpushY - 3.5) / 22.0).clamp(0.0, 1.0);
        final bezelFactor = _activeViewportPos.dy <= bezelZone
            ? ((bezelZone - _activeViewportPos.dy) / bezelZone).clamp(0.0, 1.0)
            : 0.0;
        final t = math.max(overFactor, bezelFactor);
        vy = -(240.0 + 400.0 * t);
      }
    }

    if (_edgeOverpushX >= 3.5) {
      if (widget.controller.cursorNx >= 0.999) {
        _edgeContactX = null;
        _edgePeakX = null;
        _edgeOverpushX = 0;
      } else {
        final overFactor = ((_edgeOverpushX - 3.5) / 22.0).clamp(0.0, 1.0);
        final bezelFactor = _activeViewportPos.dx >= widget.viewportSize.width - bezelZone
            ? ((_activeViewportPos.dx - (widget.viewportSize.width - bezelZone)) / bezelZone)
                .clamp(0.0, 1.0)
            : 0.0;
        final t = math.max(overFactor, bezelFactor);
        vx = 240.0 + 400.0 * t;
      }
    } else if (_edgeOverpushX <= -3.5) {
      if (widget.controller.cursorNx <= 0.001) {
        _edgeContactX = null;
        _edgePeakX = null;
        _edgeOverpushX = 0;
      } else {
        final overFactor = ((-_edgeOverpushX - 3.5) / 22.0).clamp(0.0, 1.0);
        final bezelFactor = _activeViewportPos.dx <= bezelZone
            ? ((bezelZone - _activeViewportPos.dx) / bezelZone).clamp(0.0, 1.0)
            : 0.0;
        final t = math.max(overFactor, bezelFactor);
        vx = -(240.0 + 400.0 * t);
      }
    }

    if (vx == 0 && vy == 0) {
      if (_edgeOverpushX.abs() < 3.5 && _edgeOverpushY.abs() < 3.5) {
        _edgeAutoPanTimer?.cancel();
        _edgeAutoPanTimer = null;
      }
      return;
    }

    final dNx = (vx * 0.016) / effW;
    final dNy = (vy * 0.016) / effH;
    if (_edgeAutoPanSendToPc) {
      widget.controller.moveVirtualCursor(
        widget.controller.cursorNx + dNx,
        widget.controller.cursorNy + dNy,
      );
    } else {
      widget.controller.nudgeLocalVirtualCursor(dNx, dNy);
    }
  }

  Offset _cursorToScreen(double nx, double ny) {
    final base = Offset(
      widget.videoRect.left + nx * widget.videoRect.width,
      widget.videoRect.top + ny * widget.videoRect.height,
    );
    final center = Offset(widget.viewportSize.width / 2, widget.viewportSize.height / 2);
    return (base - center) * widget.scale + center + widget.effectivePan;
  }

  void _applyAimDelta(Offset screenDelta, {required bool sendToPc}) {
    final effW = widget.videoRect.width * widget.scale;
    final effH = widget.videoRect.height * widget.scale;
    if (effW <= 1 || effH <= 1) return;

    // 1:1 precision everywhere inside the desktop.
    // Inside an edge-pushed zone:
    // - Pushing further OUTWARD accelerates smoothly (2.4x..3.4x) to reach corners in one short flick.
    // - Pulling INWARD back out of the edge uses velocity-sensitive unwind (1.0x for slow micro-aim
    //   on taskbar icons, ramping up to 2.1x for normal/brisk upward pull) so the mouse detaches
    //   cleanly without feeling glued to the bottom edge for 139dp.
    double boostX = 1.0;
    if ((widget.edgePush.dx < -0.5 && screenDelta.dx > 0) ||
        (widget.edgePush.dx > 0.5 && screenDelta.dx < 0)) {
      final depth = (widget.edgePush.dx.abs() / 120.0).clamp(0.0, 1.0);
      boostX = 2.4 + 1.0 * depth;
    } else if ((widget.edgePush.dx < -0.5 && screenDelta.dx < 0) ||
        (widget.edgePush.dx > 0.5 && screenDelta.dx > 0)) {
      final speed = ((screenDelta.dx.abs() - 1.0) / 4.5).clamp(0.0, 1.0);
      boostX = 1.0 + 1.1 * speed;
    }
    double boostY = 1.0;
    if ((widget.edgePush.dy < -0.5 && screenDelta.dy > 0) ||
        (widget.edgePush.dy > 0.5 && screenDelta.dy < 0)) {
      final depth = (widget.edgePush.dy.abs() / 120.0).clamp(0.0, 1.0);
      boostY = 2.4 + 1.0 * depth;
    } else if ((widget.edgePush.dy < -0.5 && screenDelta.dy < 0) ||
        (widget.edgePush.dy > 0.5 && screenDelta.dy > 0)) {
      final speed = ((screenDelta.dy.abs() - 1.0) / 4.5).clamp(0.0, 1.0);
      boostY = 1.0 + 1.1 * speed;
    }
    final dNx = (screenDelta.dx * boostX) / effW;
    final dNy = (screenDelta.dy * boostY) / effH;

    if (sendToPc) {
      widget.controller.moveVirtualCursor(
        widget.controller.cursorNx + dNx,
        widget.controller.cursorNy + dNy,
      );
    } else {
      widget.controller.nudgeLocalVirtualCursor(dNx, dNy);
    }
  }

  // ===== Left Button: 0ms click OR press-and-drag (select text / drag windows) =====

  void _onLeftDown(PointerDownEvent e) {
    if (_leftPointer != null) return;
    widget.onPointerClaimed?.call(e.pointer);
    _leftPointer = e.pointer;
    _leftStartPos = e.position;
    _leftLastPos = e.position;
    _leftStartNx = widget.controller.cursorNx;
    _leftStartNy = widget.controller.cursorNy;
    setState(() {
      _leftPressed = true;
      _leftDragging = false;
    });
  }

  void _onLeftMove(PointerMoveEvent e) {
    if (_leftPointer != e.pointer) return;
    final totalDelta = e.position - _leftStartPos;
    final step = e.position - _leftLastPos;
    _leftLastPos = e.position;

    if (!_leftDragging && totalDelta.distance > 5.0) {
      setState(() => _leftDragging = true);
      NativeBridge.haptic(MicroHaptic.dragStart);
      widget.controller.sendMouseButton(
        'left',
        'down',
        nx: _leftStartNx,
        ny: _leftStartNy,
      );
      // Apply the full accumulated delta since press so selection starts cleanly with zero initial skip.
      _applyAimDelta(totalDelta, sendToPc: true);
      _updateEdgeAutoPan(e.position, totalDelta, sendToPc: true);
      return;
    }
    if (_leftDragging) {
      _applyAimDelta(step, sendToPc: true);
      _updateEdgeAutoPan(e.position, step, sendToPc: true);
    }
  }

  void _onLeftUp(PointerEvent e) {
    if (_leftPointer != e.pointer) return;
    _leftPointer = null;
    _stopEdgeAutoPan();
    final wasDragging = _leftDragging;
    setState(() {
      _leftPressed = false;
      _leftDragging = false;
    });
    if (wasDragging) {
      NativeBridge.haptic(MicroHaptic.dragEnd);
      widget.controller.sendMouseButton('left', 'up');
      _lastLeftClickAt = null;
    } else {
      final now = DateTime.now();
      final isQuickDouble = _lastLeftClickAt != null &&
          now.difference(_lastLeftClickAt!).inMilliseconds <= 260 &&
          (widget.controller.cursorNx - _lastLeftClickNx).abs() < 0.015 &&
          (widget.controller.cursorNy - _lastLeftClickNy).abs() < 0.02;
      final clickNx = isQuickDouble ? _lastLeftClickNx : widget.controller.cursorNx;
      final clickNy = isQuickDouble ? _lastLeftClickNy : widget.controller.cursorNy;
      _lastLeftClickAt = now;
      _lastLeftClickNx = clickNx;
      _lastLeftClickNy = clickNy;
      NativeBridge.haptic(isQuickDouble ? MicroHaptic.doubleTap : MicroHaptic.tap);
      widget.controller.sendMouseButton(
        'left',
        'click',
        nx: clickNx,
        ny: clickNy,
      );
    }
  }

  // ===== Right Button: 0ms click OR press-and-drag (3D orbit / context drag) =====

  void _onRightDown(PointerDownEvent e) {
    if (_rightPointer != null) return;
    widget.onPointerClaimed?.call(e.pointer);
    _rightPointer = e.pointer;
    _rightStartPos = e.position;
    _rightLastPos = e.position;
    _rightStartNx = widget.controller.cursorNx;
    _rightStartNy = widget.controller.cursorNy;
    setState(() {
      _rightPressed = true;
      _rightDragging = false;
    });
  }

  void _onRightMove(PointerMoveEvent e) {
    if (_rightPointer != e.pointer) return;
    final totalDelta = e.position - _rightStartPos;
    final step = e.position - _rightLastPos;
    _rightLastPos = e.position;

    if (!_rightDragging && totalDelta.distance > 5.0) {
      setState(() => _rightDragging = true);
      NativeBridge.haptic(MicroHaptic.dragStart);
      widget.controller.sendMouseButton(
        'right',
        'down',
        nx: _rightStartNx,
        ny: _rightStartNy,
      );
      _applyAimDelta(totalDelta, sendToPc: true);
      _updateEdgeAutoPan(e.position, totalDelta, sendToPc: true);
      return;
    }
    if (_rightDragging) {
      _applyAimDelta(step, sendToPc: true);
      _updateEdgeAutoPan(e.position, step, sendToPc: true);
    }
  }

  void _onRightUp(PointerEvent e) {
    if (_rightPointer != e.pointer) return;
    _rightPointer = null;
    _stopEdgeAutoPan();
    final wasDragging = _rightDragging;
    setState(() {
      _rightPressed = false;
      _rightDragging = false;
    });
    if (wasDragging) {
      NativeBridge.haptic(MicroHaptic.dragEnd);
      widget.controller.sendMouseButton('right', 'up');
    } else {
      NativeBridge.haptic(MicroHaptic.rightClick);
      widget.controller.sendMouseButton(
        'right',
        'click',
        nx: widget.controller.cursorNx,
        ny: widget.controller.cursorNy,
      );
    }
  }

  // ===== Waist '=' Button: Quick Tap = Middle Click; Press & Drag = UU 4-Way Grab Scroll (✥) =====

  void _onMidDown(PointerDownEvent e) {
    if (_midPointer != null) return;
    widget.onPointerClaimed?.call(e.pointer);
    _midPointer = e.pointer;
    _midStartPos = e.position;
    _midLastPos = e.position;
    _midDownAt = DateTime.now();
    _midAnchorNx = widget.controller.cursorNx;
    _midAnchorNy = widget.controller.cursorNy;
    _midTargetSynced = false;
    _midWheelAccumY = 0;
    _midWheelAccumX = 0;
    setState(() {
      _midPressed = true;
      _midDragging = false;
    });
    NativeBridge.haptic(MicroHaptic.tap);
  }

  void _onMidMove(PointerMoveEvent e) {
    if (_midPointer != e.pointer) return;
    final totalDelta = e.position - _midStartPos;
    final step = e.position - _midLastPos;
    _midLastPos = e.position;

    if (!_midDragging && totalDelta.distance > 5.0) {
      setState(() => _midDragging = true);
    }
    if (!_midDragging) return;

    // Follow finger smoothly locally (just like UU's ✥ waist drag) without drifting PC hover
    _applyAimDelta(step, sendToPc: false);

    // Axis dominance filter keeps vertical document scrolling rock-steady without horizontal wiggle
    if (step.dy.abs() >= step.dx.abs() * 0.65) {
      _midWheelAccumY += step.dy;
    }
    if (step.dx.abs() > step.dy.abs() * 1.45) {
      _midWheelAccumX += step.dx;
    }

    const stepPxY = 7.0;
    int totalWheelY = 0;
    while (_midWheelAccumY.abs() >= stepPxY) {
      // Dragging finger UP (-dy) scrolls content UP (+60), matching UU Remote recording
      totalWheelY += _midWheelAccumY < 0 ? 60 : -60;
      _midWheelAccumY -= _midWheelAccumY > 0 ? stepPxY : -stepPxY;
    }

    const stepPxX = 11.0;
    int totalWheelX = 0;
    while (_midWheelAccumX.abs() >= stepPxX) {
      totalWheelX += _midWheelAccumX > 0 ? 60 : -60;
      _midWheelAccumX -= _midWheelAccumX > 0 ? stepPxX : -stepPxX;
    }

    if (totalWheelX != 0 || totalWheelY != 0) {
      _dispatchMidWheel(dx: totalWheelX, dy: totalWheelY);
    }
  }

  void _dispatchMidWheel({int dx = 0, int dy = 0}) {
    final sendCoords = !_midTargetSynced;
    _midTargetSynced = true;
    widget.controller.sendMouseWheel(
      dx: dx,
      dy: dy,
      nx: sendCoords ? _midAnchorNx : null,
      ny: sendCoords ? _midAnchorNy : null,
    );
    NativeBridge.haptic(MicroHaptic.wheelTick);
  }

  void _onMidUp(PointerEvent e) {
    if (_midPointer != e.pointer) return;
    _midPointer = null;
    final wasDragging = _midDragging;
    final dur = _midDownAt != null
        ? DateTime.now().difference(_midDownAt!).inMilliseconds
        : 999;
    setState(() {
      _midPressed = false;
      _midDragging = false;
    });
    if (!wasDragging && dur < 320) {
      NativeBridge.haptic(MicroHaptic.tap);
      widget.controller.sendMouseButton(
        'middle',
        'click',
        nx: _midAnchorNx,
        ny: _midAnchorNy,
      );
    }
  }

  // ===== Mouse Body / Waist Handle: pure 120Hz local aiming (does NOT move PC cursor) =====

  void _onBodyDown(PointerDownEvent e) {
    if (_bodyPointer != null) return;
    widget.onPointerClaimed?.call(e.pointer);
    _bodyPointer = e.pointer;
    _bodyLastPos = e.position;
    _stopEdgeAutoPan();
    setState(() => _bodyDragging = true);
  }

  void _onBodyMove(PointerMoveEvent e) {
    if (_bodyPointer != e.pointer) return;
    final step = e.position - _bodyLastPos;
    _bodyLastPos = e.position;
    _applyAimDelta(step, sendToPc: false);
    _updateEdgeAutoPan(e.position, step, sendToPc: false);
  }

  void _onBodyUp(PointerEvent e) {
    if (_bodyPointer != e.pointer) return;
    _bodyPointer = null;
    _stopEdgeAutoPan();
    setState(() => _bodyDragging = false);
  }

  // ===== 4-Way Analog Scroll Wheel Joystick (UU-Style Cross Pad) =====

  Offset _clampToCrossRails(Offset raw) {
    const maxR = RemoteDesktopVirtualMouse.joystickMaxRadius;
    final ax = raw.dx.abs();
    final ay = raw.dy.abs();
    if (ax < 3 && ay < 3) return raw;
    // Snap cleanly onto vertical or horizontal cross rail for crisp 1D scrolling
    if (ay >= ax * 0.72) {
      return Offset(0, raw.dy.clamp(-maxR, maxR));
    }
    if (ax > ay * 1.35) {
      return Offset(raw.dx.clamp(-maxR, maxR), 0);
    }
    final dist = raw.distance;
    if (dist > maxR) {
      return raw * (maxR / dist);
    }
    return raw;
  }

  void _onScrollDown(PointerDownEvent e) {
    if (_scrollPointer != null) return;
    widget.onPointerClaimed?.call(e.pointer);
    _scrollPointer = e.pointer;
    _scrollDownGlobal = e.position;
    _scrollDownLocalY = e.localPosition.dy;
    _scrollDownAt = DateTime.now();
    _scrollMoved = false;
    _scrollTargetSynced = false;
    _joyAccumY = 0;
    _joyAccumX = 0;
    setState(() {
      _scrollJoystickActive = true;
      _joystickKnob = Offset.zero;
    });
    _scrollTickTimer?.cancel();
    _scrollTickTimer = Timer.periodic(const Duration(milliseconds: 16), (_) => _onScrollTick());
  }

  void _onScrollMove(PointerMoveEvent e) {
    if (_scrollPointer != e.pointer) return;
    final raw = e.position - _scrollDownGlobal;
    if (raw.distance > 6) {
      _scrollMoved = true;
    }
    final clamped = _clampToCrossRails(raw);
    if (clamped != _joystickKnob) {
      setState(() => _joystickKnob = clamped);
    }
  }

  void _onScrollTick() {
    if (!_scrollJoystickActive || !mounted) return;
    const dead = RemoteDesktopVirtualMouse.joystickDeadzone;
    const span = RemoteDesktopVirtualMouse.joystickMaxRadius - dead;

    // 60Hz high-resolution half-detent (±60) proportional continuous scrolling
    // for silky pixel-smooth scrolling in modern Windows apps.
    int totalWheelY = 0;
    final ay = _joystickKnob.dy.abs();
    if (ay > dead) {
      final norm = ((ay - dead) / span).clamp(0.0, 1.0);
      if (_joyAccumY == 0) {
        _joyAccumY = _joystickKnob.dy > 0 ? 0.92 : -0.92;
      }
      final halfNotchesPerTick = 0.08 + 0.85 * norm * norm;
      _joyAccumY += _joystickKnob.dy > 0 ? halfNotchesPerTick : -halfNotchesPerTick;
      while (_joyAccumY.abs() >= 1.0) {
        totalWheelY += _joyAccumY > 0 ? -60 : 60;
        _joyAccumY -= _joyAccumY > 0 ? 1.0 : -1.0;
      }
    } else {
      _joyAccumY = 0;
    }

    int totalWheelX = 0;
    final ax = _joystickKnob.dx.abs();
    if (ax > dead) {
      final norm = ((ax - dead) / span).clamp(0.0, 1.0);
      if (_joyAccumX == 0) {
        _joyAccumX = _joystickKnob.dx > 0 ? 0.92 : -0.92;
      }
      final halfNotchesPerTick = 0.07 + 0.68 * norm * norm;
      _joyAccumX += _joystickKnob.dx > 0 ? halfNotchesPerTick : -halfNotchesPerTick;
      while (_joyAccumX.abs() >= 1.0) {
        totalWheelX += _joyAccumX > 0 ? 60 : -60;
        _joyAccumX -= _joyAccumX > 0 ? 1.0 : -1.0;
      }
    } else {
      _joyAccumX = 0;
    }

    if (totalWheelX != 0 || totalWheelY != 0) {
      _dispatchJoystickWheel(dx: totalWheelX, dy: totalWheelY);
    }
  }

  void _dispatchJoystickWheel({int dx = 0, int dy = 0}) {
    final sendCoords = !_scrollTargetSynced;
    _scrollTargetSynced = true;
    widget.controller.sendMouseWheel(
      dx: dx,
      dy: dy,
      nx: sendCoords ? widget.controller.cursorNx : null,
      ny: sendCoords ? widget.controller.cursorNy : null,
    );
    NativeBridge.haptic(MicroHaptic.wheelTick);
  }

  void _onScrollUp(PointerEvent e) {
    if (_scrollPointer != e.pointer) return;
    _scrollPointer = null;
    _scrollTickTimer?.cancel();
    _scrollTickTimer = null;

    final dur = _scrollDownAt != null
        ? DateTime.now().difference(_scrollDownAt!).inMilliseconds
        : 999;
    final wasQuickTap = !_scrollMoved && dur < 220;

    setState(() {
      _scrollJoystickActive = false;
      _joystickKnob = Offset.zero;
    });

    if (wasQuickTap) {
      final up = _scrollDownLocalY < 21.0;
      NativeBridge.haptic(MicroHaptic.wheelTick);
      widget.controller.sendMouseWheel(
        dy: up ? 120 : -120,
        nx: widget.controller.cursorNx,
        ny: widget.controller.cursorNy,
      );
    }
  }

  @override
  Widget build(BuildContext context) {
    if (widget.videoRect.width <= 1 || widget.videoRect.height <= 1) {
      return const SizedBox.shrink();
    }

    final s = RemoteDesktopVirtualMouse.layoutScaleFor(widget.viewportSize);
    final tip = _cursorToScreen(widget.controller.cursorNx, widget.controller.cursorNy);
    if (!widget.showMouseBody) {
      const pointerScale = 1.12;
      return Stack(
        clipBehavior: Clip.none,
        children: [
          Positioned(
            left: tip.dx - 0.75 * pointerScale,
            top: tip.dy - 0.75 * pointerScale,
            child: IgnorePointer(
              child: CustomPaint(
                key: const ValueKey('rd_virtual_mouse_pointer'),
                size: const Size(16 * pointerScale, 20 * pointerScale),
                painter: _CursorArrowPainter(
                  active: widget.externalActive,
                  accentColor: const Color(0xFF2563EB),
                  scale: pointerScale,
                  highContrast: true,
                ),
              ),
            ),
          ),
        ],
      );
    }

    // Fixed relationship: mouse body ALWAYS sits at (tip + tipGapX*s, tip + tipGapY*s).
    final bodyLeft = tip.dx + RemoteDesktopVirtualMouse.tipGapX * s;
    final bodyTop = tip.dy + RemoteDesktopVirtualMouse.tipGapY * s;
    final scaledW = RemoteDesktopVirtualMouse.mouseW * s;
    final scaledH = RemoteDesktopVirtualMouse.mouseH * s;

    // Cross joystick centered on the mouse body, clamped cleanly inside viewport bounds
    final joySize = RemoteDesktopVirtualMouse.joystickSize * s;
    final bodyCenterX = bodyLeft + scaledW / 2;
    final bodyCenterY = bodyTop + scaledH / 2;
    final double joyLeft = (bodyCenterX - joySize / 2)
        .clamp(4.0, math.max(4.0, widget.viewportSize.width - joySize - 4.0))
        .toDouble();
    final double joyTop = (bodyCenterY - joySize / 2)
        .clamp(4.0, math.max(4.0, widget.viewportSize.height - joySize - 4.0))
        .toDouble();

    final borderColor = (_leftDragging || _rightDragging || _midPressed)
        ? const Color(0xFF2563EB)
        : _bodyDragging
            ? const Color(0xFF3B82F6)
            : const Color(0xFF64748B);
    final arrowScale = 0.88 + 0.12 * s;

    return Stack(
      clipBehavior: Clip.none,
      children: [
        // Fixed Pointer Arrow at exact (tip.dx, tip.dy) — morphs into UU blue 4-way ✥ while '=' held!
        Positioned(
          left: _midPressed ? tip.dx - 10.0 * arrowScale : tip.dx - 0.75 * arrowScale,
          top: _midPressed ? tip.dy - 10.0 * arrowScale : tip.dy - 0.75 * arrowScale,
          child: IgnorePointer(
            child: _midPressed
                ? CustomPaint(
                    size: Size(20 * arrowScale, 20 * arrowScale),
                    painter: _FourWayCrossPainter(scale: arrowScale),
                  )
                : CustomPaint(
                    size: Size(16 * arrowScale, 20 * arrowScale),
                    painter: _CursorArrowPainter(
                      active: _leftPressed || _leftDragging || _rightPressed || _scrollJoystickActive,
                      accentColor: _rightPressed ? const Color(0xFFF59E0B) : const Color(0xFF2563EB),
                      scale: arrowScale,
                    ),
                  ),
          ),
        ),

        // Tactile Translucent UU Mouse Body (GPU RepaintBoundary prevents 120Hz re-rasterization)
        Positioned(
          left: bodyLeft,
          top: bodyTop,
          width: scaledW,
          height: scaledH,
          child: RepaintBoundary(
            child: AnimatedOpacity(
              duration: const Duration(milliseconds: 90),
              opacity: _scrollJoystickActive ? 0.08 : 1.0,
              child: FittedBox(
              fit: BoxFit.fill,
              child: SizedBox(
                width: RemoteDesktopVirtualMouse.mouseW,
                height: RemoteDesktopVirtualMouse.mouseH,
                child: Container(
                  decoration: BoxDecoration(
                    color: const Color(0xFFDDE8FA).withValues(alpha: _bodyDragging ? 0.90 : 0.82),
                    borderRadius: const BorderRadius.only(
                      topLeft: Radius.circular(38),
                      topRight: Radius.circular(38),
                      bottomLeft: Radius.circular(42),
                      bottomRight: Radius.circular(42),
                    ),
                    border: Border.all(color: borderColor, width: 1.15),
                    boxShadow: [
                      BoxShadow(
                        color: Colors.black.withValues(alpha: 0.20),
                        blurRadius: 10,
                        offset: const Offset(0, 3),
                      ),
                    ],
                  ),
                  child: ClipRRect(
                    borderRadius: const BorderRadius.only(
                      topLeft: Radius.circular(37),
                      topRight: Radius.circular(37),
                      bottomLeft: Radius.circular(41),
                      bottomRight: Radius.circular(41),
                    ),
                    child: Stack(
                      children: [
                        Column(
                          children: [
                            // Upper half: Left & Right Mouse Buttons
                            Expanded(
                              flex: 56,
                              child: Row(
                                children: [
                                  // Left Button (0ms click + double-tap anti-jitter + hold-to-drag)
                                  Expanded(
                                    child: Listener(
                                      key: const ValueKey('rd_virtual_mouse_left'),
                                      behavior: HitTestBehavior.opaque,
                                      onPointerDown: _onLeftDown,
                                      onPointerMove: _onLeftMove,
                                      onPointerUp: _onLeftUp,
                                      onPointerCancel: _onLeftUp,
                                      child: Container(
                                        decoration: BoxDecoration(
                                          color: _leftPressed
                                              ? const Color(0xFF60A5FA).withValues(alpha: 0.62)
                                              : Colors.transparent,
                                          border: Border(
                                            right: BorderSide(
                                              color: const Color(0xFF64748B).withValues(alpha: 0.55),
                                              width: 0.9,
                                            ),
                                            bottom: BorderSide(
                                              color: const Color(0xFF64748B).withValues(alpha: 0.55),
                                              width: 0.9,
                                            ),
                                          ),
                                        ),
                                      ),
                                    ),
                                  ),
                                  // Right Button (0ms click + hold-to-drag)
                                  Expanded(
                                    child: Listener(
                                      key: const ValueKey('rd_virtual_mouse_right'),
                                      behavior: HitTestBehavior.opaque,
                                      onPointerDown: _onRightDown,
                                      onPointerMove: _onRightMove,
                                      onPointerUp: _onRightUp,
                                      onPointerCancel: _onRightUp,
                                      child: Container(
                                        decoration: BoxDecoration(
                                          color: _rightPressed
                                              ? const Color(0xFF60A5FA).withValues(alpha: 0.58)
                                              : Colors.transparent,
                                          border: Border(
                                            bottom: BorderSide(
                                              color: const Color(0xFF64748B).withValues(alpha: 0.55),
                                              width: 0.9,
                                            ),
                                          ),
                                        ),
                                      ),
                                    ),
                                  ),
                                ],
                              ),
                            ),

                            // Lower half: Palm / 120Hz Local Move Area (UU vivid blue highlight on drag)
                            Expanded(
                              flex: 44,
                              child: Listener(
                                key: const ValueKey('rd_virtual_mouse_palm'),
                                behavior: HitTestBehavior.opaque,
                                onPointerDown: _onBodyDown,
                                onPointerMove: _onBodyMove,
                                onPointerUp: _onBodyUp,
                                onPointerCancel: _onBodyUp,
                                child: Container(
                                  color: _bodyDragging
                                      ? const Color(0xFF60A5FA).withValues(alpha: 0.56)
                                      : Colors.transparent,
                                ),
                              ),
                            ),
                          ],
                        ),

                        // Center Top Scroll Wheel Capsule (press & push -> 4-Way Cross Scroll Joystick!)
                        Positioned(
                          top: 8,
                          left: (RemoteDesktopVirtualMouse.mouseW - 26) / 2,
                          width: 26,
                          height: 42,
                          child: Listener(
                            key: const ValueKey('rd_virtual_mouse_scroll'),
                            behavior: HitTestBehavior.opaque,
                            onPointerDown: _onScrollDown,
                            onPointerMove: _onScrollMove,
                            onPointerUp: _onScrollUp,
                            onPointerCancel: _onScrollUp,
                            child: Container(
                              decoration: BoxDecoration(
                                color: const Color(0xFFF3F7FE),
                                borderRadius: BorderRadius.circular(999),
                                border: Border.all(color: const Color(0xFF64748B), width: 1.05),
                              ),
                              child: const Column(
                                mainAxisAlignment: MainAxisAlignment.spaceEvenly,
                                children: [
                                  Icon(Icons.arrow_drop_up_rounded, size: 16, color: Color(0xFF475569)),
                                  Icon(Icons.arrow_drop_down_rounded, size: 16, color: Color(0xFF475569)),
                                ],
                              ),
                            ),
                          ),
                        ),

                        // Center Waist Button (=): Quick tap = Middle Click; Hold & Drag = UU 4-Way Grab Scroll (✥)
                        Positioned(
                          top: 57,
                          left: (RemoteDesktopVirtualMouse.mouseW - 26) / 2,
                          width: 26,
                          height: 25,
                          child: Listener(
                            key: const ValueKey('rd_virtual_mouse_mid'),
                            behavior: HitTestBehavior.opaque,
                            onPointerDown: _onMidDown,
                            onPointerMove: _onMidMove,
                            onPointerUp: _onMidUp,
                            onPointerCancel: _onMidUp,
                            child: Container(
                              decoration: BoxDecoration(
                                color: _midPressed
                                    ? const Color(0xFF60A5FA)
                                    : const Color(0xFFF3F7FE),
                                borderRadius: BorderRadius.circular(7.5),
                                border: Border.all(
                                  color: _midPressed
                                      ? const Color(0xFF1D4ED8)
                                      : const Color(0xFF64748B),
                                  width: 1.05,
                                ),
                              ),
                              child: Icon(
                                Icons.drag_handle_rounded,
                                size: 16,
                                color: _midPressed
                                    ? Colors.white
                                    : const Color(0xFF475569),
                              ),
                            ),
                          ),
                        ),
                      ],
                    ),
                  ),
                ),
              ),
              ),
            ),
          ),
        ),

        // NetEase UU 4-Way Cross Analog Scroll Joystick Overlay (shown while holding scroll wheel!)
        if (_scrollJoystickActive)
          Positioned(
            left: joyLeft,
            top: joyTop,
            width: joySize,
            height: joySize,
            child: IgnorePointer(
              child: CustomPaint(
                size: Size(joySize, joySize),
                painter: _ScrollJoystickPainter(
                  knobOffset: _joystickKnob * s,
                  maxRadius: RemoteDesktopVirtualMouse.joystickMaxRadius * s,
                  deadzone: RemoteDesktopVirtualMouse.joystickDeadzone * s,
                ),
              ),
            ),
          ),
      ],
    );
  }
}

class _ScrollJoystickPainter extends CustomPainter {
  const _ScrollJoystickPainter({
    required this.knobOffset,
    required this.maxRadius,
    required this.deadzone,
  });

  final Offset knobOffset;
  final double maxRadius;
  final double deadzone;

  @override
  void paint(Canvas canvas, Size size) {
    final cx = size.width / 2;
    final cy = size.height / 2;
    final armThickness = size.width * 0.31;
    final armRadius = Radius.circular(armThickness / 2);

    // Unified rounded '+' cross silhouette
    final vBar = RRect.fromRectAndRadius(
      Rect.fromCenter(center: Offset(cx, cy), width: armThickness, height: size.height),
      armRadius,
    );
    final hBar = RRect.fromRectAndRadius(
      Rect.fromCenter(center: Offset(cx, cy), width: size.width, height: armThickness),
      armRadius,
    );
    final crossPath = Path.combine(
      PathOperation.union,
      Path()..addRRect(vBar),
      Path()..addRRect(hBar),
    );

    // Soft drop shadow
    canvas.drawPath(
      crossPath.shift(const Offset(0, 3)),
      Paint()
        ..color = Colors.black.withValues(alpha: 0.34)
        ..maskFilter = const MaskFilter.blur(BlurStyle.normal, 8),
    );

    // Translucent charcoal-slate body matching UU's cross pad
    canvas.drawPath(
      crossPath,
      Paint()..color = const Color(0xFF3E4756).withValues(alpha: 0.78),
    );
    canvas.drawPath(
      crossPath,
      Paint()
        ..color = Colors.white.withValues(alpha: 0.22)
        ..style = PaintingStyle.stroke
        ..strokeWidth = 1.0,
    );

    // Subtle center ring
    canvas.drawCircle(
      Offset(cx, cy),
      armThickness * 0.36,
      Paint()
        ..color = Colors.white.withValues(alpha: 0.14)
        ..style = PaintingStyle.stroke
        ..strokeWidth = 0.9,
    );

    // Four directional arrows (▲ ▼ ◄ ►) — active arm glows sky-blue
    final upActive = knobOffset.dy < -deadzone;
    final downActive = knobOffset.dy > deadzone;
    final leftActive = knobOffset.dx < -deadzone;
    final rightActive = knobOffset.dx > deadzone;
    final arrowDist = size.width * 0.38;
    final arrowR = size.width * 0.048;

    _drawTriangle(canvas, Offset(cx, cy - arrowDist), arrowR, -math.pi / 2, upActive);
    _drawTriangle(canvas, Offset(cx, cy + arrowDist), arrowR, math.pi / 2, downActive);
    _drawTriangle(canvas, Offset(cx - arrowDist, cy), arrowR, math.pi, leftActive);
    _drawTriangle(canvas, Offset(cx + arrowDist, cy), arrowR, 0, rightActive);

    // Glowing draggable blue thumb orb
    final orbCenter = Offset(cx + knobOffset.dx, cy + knobOffset.dy);
    final orbR = size.width * 0.125;
    canvas.drawCircle(
      orbCenter,
      orbR + 4,
      Paint()
        ..color = const Color(0xFF60A5FA).withValues(alpha: 0.32)
        ..maskFilter = const MaskFilter.blur(BlurStyle.normal, 6),
    );
    canvas.drawCircle(
      orbCenter,
      orbR,
      Paint()..color = const Color(0xFF4F9CF9),
    );
    canvas.drawCircle(
      orbCenter,
      orbR,
      Paint()
        ..color = Colors.white.withValues(alpha: 0.78)
        ..style = PaintingStyle.stroke
        ..strokeWidth = 1.2,
    );
  }

  void _drawTriangle(Canvas canvas, Offset center, double r, double angleRad, bool active) {
    canvas.save();
    canvas.translate(center.dx, center.dy);
    canvas.rotate(angleRad);
    final path = Path()
      ..moveTo(r, 0)
      ..lineTo(-r * 0.75, -r * 0.85)
      ..lineTo(-r * 0.75, r * 0.85)
      ..close();
    canvas.drawPath(
      path,
      Paint()
        ..color = active
            ? const Color(0xFF60A5FA)
            : Colors.white.withValues(alpha: 0.76),
    );
    canvas.restore();
  }

  @override
  bool shouldRepaint(covariant _ScrollJoystickPainter oldDelegate) =>
      oldDelegate.knobOffset != knobOffset ||
      oldDelegate.maxRadius != maxRadius ||
      oldDelegate.deadzone != deadzone;
}

class _CursorArrowPainter extends CustomPainter {
  const _CursorArrowPainter({
    required this.active,
    required this.accentColor,
    this.scale = 1.0,
    this.highContrast = false,
  });

  final bool active;
  final Color accentColor;
  final double scale;
  final bool highContrast;

  @override
  void paint(Canvas canvas, Size size) {
    canvas.save();
    canvas.scale(scale, scale);

    if (active) {
      canvas.drawCircle(
        const Offset(1.0, 1.0),
        6.5,
        Paint()..color = accentColor.withValues(alpha: 0.22),
      );
    }

    // Crisp slim Windows/UU-proportioned pointer (~10x15.5dp) with fine hairline stroke
    final path = Path()
      ..moveTo(0.75, 0.75)
      ..lineTo(0.75, 13.8)
      ..lineTo(3.9, 10.9)
      ..lineTo(6.35, 16.0)
      ..lineTo(8.15, 15.1)
      ..lineTo(5.7, 10.0)
      ..lineTo(10.35, 10.0)
      ..close();

    canvas.drawPath(
      path.shift(const Offset(0.5, 0.8)),
      Paint()
        ..color = Colors.black.withValues(alpha: highContrast ? 0.36 : 0.22)
        ..maskFilter = const MaskFilter.blur(BlurStyle.normal, 1.4),
    );
    canvas.drawPath(
      path,
      Paint()
        ..color = Colors.white
        ..style = PaintingStyle.fill,
    );
    canvas.drawPath(
      path,
      Paint()
        ..color = active
            ? accentColor
            : (highContrast ? const Color(0xFF0F172A) : const Color(0xFF334155))
        ..style = PaintingStyle.stroke
        ..strokeWidth = highContrast ? 1.25 : 0.95
        ..strokeJoin = StrokeJoin.round
        ..strokeCap = StrokeCap.round,
    );
    canvas.restore();
  }

  @override
  bool shouldRepaint(covariant _CursorArrowPainter oldDelegate) =>
      oldDelegate.active != active ||
      oldDelegate.accentColor != accentColor ||
      oldDelegate.scale != scale ||
      oldDelegate.highContrast != highContrast;
}

class _FourWayCrossPainter extends CustomPainter {
  const _FourWayCrossPainter({this.scale = 1.0});
  final double scale;

  @override
  void paint(Canvas canvas, Size size) {
    canvas.save();
    canvas.scale(scale, scale);
    // Crisp UU-style blue 4-way directional move/scroll crosshair (✥) centered at (10, 10)
    final path = Path()
      ..moveTo(10, 1)
      ..lineTo(13, 4.8)
      ..lineTo(11.1, 4.8)
      ..lineTo(11.1, 8.9)
      ..lineTo(15.2, 8.9)
      ..lineTo(15.2, 7.0)
      ..lineTo(19, 10)
      ..lineTo(15.2, 13.0)
      ..lineTo(15.2, 11.1)
      ..lineTo(11.1, 11.1)
      ..lineTo(11.1, 15.2)
      ..lineTo(13, 15.2)
      ..lineTo(10, 19)
      ..lineTo(7, 15.2)
      ..lineTo(8.9, 15.2)
      ..lineTo(8.9, 11.1)
      ..lineTo(4.8, 11.1)
      ..lineTo(4.8, 13.0)
      ..lineTo(1, 10)
      ..lineTo(4.8, 7.0)
      ..lineTo(4.8, 8.9)
      ..lineTo(8.9, 8.9)
      ..lineTo(8.9, 4.8)
      ..lineTo(7, 4.8)
      ..close();

    canvas.drawPath(
      path.shift(const Offset(0, 0.8)),
      Paint()
        ..color = Colors.black.withValues(alpha: 0.28)
        ..maskFilter = const MaskFilter.blur(BlurStyle.normal, 1.5),
    );
    canvas.drawPath(
      path,
      Paint()
        ..color = const Color(0xFF3B82F6)
        ..style = PaintingStyle.fill,
    );
    canvas.drawPath(
      path,
      Paint()
        ..color = Colors.white.withValues(alpha: 0.92)
        ..style = PaintingStyle.stroke
        ..strokeWidth = 0.9
        ..strokeJoin = StrokeJoin.round,
    );
    canvas.restore();
  }

  @override
  bool shouldRepaint(covariant _FourWayCrossPainter oldDelegate) =>
      oldDelegate.scale != scale;
}
