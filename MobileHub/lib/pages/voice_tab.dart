import 'dart:async';

import 'package:flutter/material.dart';

import '../services/hub_controller.dart';
import '../services/native_bridge.dart';
import '../theme/app_theme.dart';

class VoiceTab extends StatefulWidget {
  const VoiceTab({
    super.key,
    required this.controller,
    required this.onRequireConnect,
    this.onSwipeLockChanged,
  });

  final HubController controller;
  final VoidCallback onRequireConnect;
  final ValueChanged<bool>? onSwipeLockChanged;

  @override
  State<VoiceTab> createState() => _VoiceTabState();
}

class _VoiceTabState extends State<VoiceTab> {
  int _subMode = 0; // 0 = 语音输入, 1 = AI 语音对话
  bool _playOnPc = true;
  double _dragDy = 0;
  int? _activePointer;
  double _pressOriginX = 0;
  double _pressOriginY = 0;
  bool _holdStarted = false;
  bool _pendingHandsFreeLock = false;
  bool _pendingConnectOnTap = false;
  Timer? _holdTimer;
  Timer? _hintTimer;
  String? _tapHint;

  @override
  void dispose() {
    if (_activePointer != null) {
      widget.onSwipeLockChanged?.call(false);
    }
    _holdTimer?.cancel();
    _hintTimer?.cancel();
    super.dispose();
  }

  void _showTapHint(String msg) {
    _hintTimer?.cancel();
    if (!mounted) return;
    setState(() => _tapHint = msg);
    _hintTimer = Timer(const Duration(milliseconds: 2400), () {
      if (mounted) setState(() => _tapHint = null);
    });
  }

  String _formatDuration(Duration d) {
    final secs = d.inSeconds.clamp(0, 35999);
    final m = (secs ~/ 60).toString().padLeft(2, '0');
    final s = (secs % 60).toString().padLeft(2, '0');
    return '$m:$s';
  }

  Future<void> _startHoldTalk() async {
    if (!widget.controller.isConnected) {
      widget.onRequireConnect();
      return;
    }
    if (widget.controller.vibrateOnTalk) {
      NativeBridge.vibrateLight();
    }
    final ok = await widget.controller.voice.startStreaming(
      handsFree: _pendingHandsFreeLock,
    );
    if (ok && _pendingHandsFreeLock && !widget.controller.voice.handsFreeLocked) {
      widget.controller.voice.setHandsFreeLock(true);
    }
  }

  Future<void> _endHoldTalk() async {
    if (widget.controller.voice.handsFreeLocked) return;
    if (widget.controller.vibrateOnTalk) {
      NativeBridge.vibrateLight();
    }
    await widget.controller.voice.stopStreaming();
  }

  void _onTalkPointerDown(PointerDownEvent e) {
    if (_activePointer != null) return;
    final vc = widget.controller.voice;
    if (!widget.controller.isConnected) {
      _activePointer = e.pointer;
      _pressOriginX = e.position.dx;
      _pressOriginY = e.position.dy;
      _pendingConnectOnTap = true;
      return;
    }
    if (vc.handsFreeLocked) {
      if (widget.controller.vibrateOnTalk) NativeBridge.vibrateLight();
      unawaited(vc.stopStreaming());
      return;
    }
    setState(() {
      _activePointer = e.pointer;
      _pressOriginX = e.position.dx;
      _pressOriginY = e.position.dy;
      _dragDy = 0;
      _holdStarted = false;
      _pendingHandsFreeLock = false;
      _pendingConnectOnTap = false;
      _tapHint = null;
    });
    _holdTimer?.cancel();
    _holdTimer = Timer(const Duration(milliseconds: 90), () {
      if (!mounted || _activePointer != e.pointer) return;
      _holdStarted = true;
      widget.onSwipeLockChanged?.call(true);
      unawaited(_startHoldTalk());
    });
  }

  void _onTalkPointerMove(PointerMoveEvent e) {
    if (_activePointer != e.pointer) return;
    final dx = e.position.dx - _pressOriginX;
    final dy = e.position.dy - _pressOriginY;
    if (_pendingConnectOnTap) {
      if (dx.abs() > 12 || dy.abs() > 12) {
        _activePointer = null;
        _pendingConnectOnTap = false;
      }
      return;
    }
    if (!_holdStarted && dx.abs() > 14 && dx.abs() > dy.abs()) {
      // User is swiping horizontally across tabs; yield cleanly to PageView.
      _holdTimer?.cancel();
      _holdTimer = null;
      setState(() {
        _activePointer = null;
        _dragDy = 0;
        _holdStarted = false;
        _pendingHandsFreeLock = false;
      });
      widget.onSwipeLockChanged?.call(false);
      return;
    }
    final vc = widget.controller.voice;
    if ((dy - _dragDy).abs() >= 2) {
      setState(() => _dragDy = dy);
    }
    if (dy < -56 && !_pendingHandsFreeLock && !vc.handsFreeLocked) {
      _pendingHandsFreeLock = true;
      if (vc.streaming) {
        vc.setHandsFreeLock(true);
      }
      if (widget.controller.vibrateOnTalk) NativeBridge.vibrateLight();
      setState(() {});
    }
  }

  void _onTalkPointerUpOrCancel(PointerEvent e, {bool cancelled = false}) {
    if (_activePointer != e.pointer) return;
    if (_pendingConnectOnTap) {
      _activePointer = null;
      _pendingConnectOnTap = false;
      if (!cancelled) {
        widget.onRequireConnect();
      }
      return;
    }
    _holdTimer?.cancel();
    _holdTimer = null;
    final started = _holdStarted;
    final locked = _pendingHandsFreeLock || widget.controller.voice.handsFreeLocked;
    setState(() {
      _activePointer = null;
      _dragDy = 0;
      _holdStarted = false;
      _pendingHandsFreeLock = false;
    });
    widget.onSwipeLockChanged?.call(false);
    if (!started) {
      if (!cancelled) {
        _showTapHint('请按住不放说话，上滑或点右上角可开启免提');
      }
      return;
    }
    if (!locked) {
      unawaited(_endHoldTalk());
    }
  }

  void _showVoiceBridgeSettings(BuildContext context) {
    showModalBottomSheet<void>(
      context: context,
      isScrollControlled: true,
      backgroundColor: Colors.transparent,
      builder: (ctx) => AnimatedBuilder(
        animation: widget.controller,
        builder: (sheetCtx, _) {
          final c = sheetCtx.hubColors;
          final vc = widget.controller.voice;
          const gains = [0.0, 3.0, 6.0, 9.0];
          return Container(
            decoration: BoxDecoration(
              color: c.surface,
              borderRadius: const BorderRadius.vertical(top: Radius.circular(22)),
              border: Border(top: BorderSide(color: c.border)),
            ),
            padding: const EdgeInsets.fromLTRB(16, 10, 16, 20),
            child: SafeArea(
              top: false,
              child: Column(
                mainAxisSize: MainAxisSize.min,
                crossAxisAlignment: CrossAxisAlignment.stretch,
                children: [
                  Center(
                    child: Container(
                      width: 40,
                      height: 4,
                      decoration: BoxDecoration(
                        color: c.border,
                        borderRadius: BorderRadius.circular(999),
                      ),
                    ),
                  ),
                  const SizedBox(height: 12),
                  Row(
                    children: [
                      Text(
                        '声音桥接设置',
                        style: TextStyle(
                          fontSize: 16,
                          fontWeight: FontWeight.w700,
                          color: c.text,
                        ),
                      ),
                      const Spacer(),
                      TextButton(
                        onPressed: () => Navigator.of(sheetCtx).pop(),
                        child: const Text('完成'),
                      ),
                    ],
                  ),
                  const SizedBox(height: 8),
                  // 1. 静音切换
                  Container(
                    padding: const EdgeInsets.symmetric(horizontal: 12, vertical: 8),
                    decoration: BoxDecoration(
                      color: c.surfaceSoft,
                      borderRadius: BorderRadius.circular(12),
                    ),
                    child: Row(
                      children: [
                        Icon(
                          vc.muted ? Icons.mic_off_rounded : Icons.mic_none_rounded,
                          size: 20,
                          color: vc.muted ? c.danger : c.blue,
                        ),
                        const SizedBox(width: 10),
                        Expanded(
                          child: Column(
                            crossAxisAlignment: CrossAxisAlignment.start,
                            children: [
                              Text(
                                '静音切换',
                                style: TextStyle(
                                  fontSize: 13.5,
                                  fontWeight: FontWeight.w700,
                                  color: c.text,
                                ),
                              ),
                              Text(
                                vc.muted ? '当前已静音，不向电脑传输声音' : '正常采集手机麦克风声音',
                                style: TextStyle(fontSize: 11, color: c.dim),
                              ),
                            ],
                          ),
                        ),
                        Switch.adaptive(
                          value: vc.muted,
                          activeTrackColor: c.danger,
                          onChanged: (_) => vc.toggleMute(),
                        ),
                      ],
                    ),
                  ),
                  const SizedBox(height: 10),
                  // 2. 麦克风增益
                  Container(
                    padding: const EdgeInsets.all(12),
                    decoration: BoxDecoration(
                      color: c.surfaceSoft,
                      borderRadius: BorderRadius.circular(12),
                    ),
                    child: Column(
                      crossAxisAlignment: CrossAxisAlignment.start,
                      children: [
                        Row(
                          children: [
                            Icon(Icons.tune_rounded, size: 19, color: c.blue),
                            const SizedBox(width: 8),
                            Text(
                              '麦克风增益',
                              style: TextStyle(
                                fontSize: 13.5,
                                fontWeight: FontWeight.w700,
                                color: c.text,
                              ),
                            ),
                            const Spacer(),
                            Text(
                              '+${vc.gainDb.toInt()}dB',
                              style: TextStyle(
                                fontSize: 12.5,
                                fontWeight: FontWeight.w700,
                                color: c.blue,
                              ),
                            ),
                          ],
                        ),
                        const SizedBox(height: 10),
                        Row(
                          children: gains.map((db) {
                            final selected = (vc.gainDb - db).abs() < 0.5;
                            return Expanded(
                              child: Padding(
                                padding: EdgeInsets.only(right: db == gains.last ? 0 : 8),
                                child: InkWell(
                                  borderRadius: BorderRadius.circular(9),
                                  onTap: () => vc.setGainDb(db),
                                  child: Container(
                                    padding: const EdgeInsets.symmetric(vertical: 8),
                                    alignment: Alignment.center,
                                    decoration: BoxDecoration(
                                      color: selected ? c.blue : c.surface,
                                      borderRadius: BorderRadius.circular(9),
                                      border: Border.all(
                                        color: selected ? c.blue : c.border,
                                      ),
                                    ),
                                    child: Text(
                                      '+${db.toInt()}dB',
                                      style: TextStyle(
                                        fontSize: 12.5,
                                        fontWeight: FontWeight.w700,
                                        color: selected ? Colors.white : c.text,
                                      ),
                                    ),
                                  ),
                                ),
                              ),
                            );
                          }).toList(),
                        ),
                      ],
                    ),
                  ),
                  const SizedBox(height: 10),
                  // 3. 免提开关
                  Container(
                    padding: const EdgeInsets.symmetric(horizontal: 12, vertical: 8),
                    decoration: BoxDecoration(
                      color: c.surfaceSoft,
                      borderRadius: BorderRadius.circular(12),
                    ),
                    child: Row(
                      children: [
                        Icon(
                          vc.handsFreeLocked ? Icons.lock_rounded : Icons.lock_open_rounded,
                          size: 20,
                          color: vc.handsFreeLocked ? c.mint : c.blue,
                        ),
                        const SizedBox(width: 10),
                        Expanded(
                          child: Column(
                            crossAxisAlignment: CrossAxisAlignment.start,
                            children: [
                              Text(
                                '免提开关',
                                style: TextStyle(
                                  fontSize: 13.5,
                                  fontWeight: FontWeight.w700,
                                  color: c.text,
                                ),
                              ),
                              Text(
                                vc.handsFreeLocked ? '已锁定免提持续收音' : '开启后无需长按即可持续收音',
                                style: TextStyle(fontSize: 11, color: c.dim),
                              ),
                            ],
                          ),
                        ),
                        Switch.adaptive(
                          value: vc.handsFreeLocked,
                          activeTrackColor: c.mint,
                          onChanged: (enable) async {
                            if (!widget.controller.isConnected) {
                              Navigator.of(sheetCtx).pop();
                              widget.onRequireConnect();
                              return;
                            }
                            if (!enable) {
                              await vc.stopStreaming();
                            } else {
                              if (widget.controller.vibrateOnTalk) {
                                NativeBridge.vibrateLight();
                              }
                              await vc.startStreaming(handsFree: true);
                            }
                          },
                        ),
                      ],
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

  @override
  Widget build(BuildContext context) {
    final c = context.hubColors;
    return AnimatedBuilder(
      animation: widget.controller,
      builder: (context, _) {
        return Column(
          children: [
            // Sub-mode segmented switch
            Padding(
              padding: const EdgeInsets.fromLTRB(14, 12, 14, 12),
              child: Container(
                padding: const EdgeInsets.all(3),
                decoration: BoxDecoration(
                  color: c.surfaceSoft,
                  borderRadius: BorderRadius.circular(12),
                ),
                child: Row(
                  children: [
                    _SubTabButton(
                      label: '语音输入',
                      selected: _subMode == 0,
                      onTap: () => setState(() => _subMode = 0),
                    ),
                    _SubTabButton(
                      label: 'AI 语音对话',
                      selected: _subMode == 1,
                      onTap: () {
                        setState(() => _subMode = 1);
                        widget.controller.fetchAssistantInfo();
                      },
                    ),
                  ],
                ),
              ),
            ),
            Expanded(
              child: _subMode == 0
                  ? _buildVoiceInput(context)
                  : SingleChildScrollView(
                      padding: const EdgeInsets.fromLTRB(14, 0, 14, 20),
                      child: _buildAiVoiceChat(context),
                    ),
            ),
          ],
        );
      },
    );
  }

  Widget _buildVoiceInput(BuildContext context) {
    final c = context.hubColors;
    final vc = widget.controller.voice;
    final vs = widget.controller.voiceState;
    final live = vc.streaming;
    final hasCustomConfig = vc.muted || vc.gainDb > 0 || vc.handsFreeLocked;

    return Padding(
      padding: const EdgeInsets.fromLTRB(14, 0, 14, 12),
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.stretch,
        children: [
          Card(
            margin: EdgeInsets.zero,
            child: Padding(
              padding: const EdgeInsets.all(14),
              child: Column(
                crossAxisAlignment: CrossAxisAlignment.start,
                children: [
                  Row(
                    children: [
                      Expanded(
                        child: Column(
                          crossAxisAlignment: CrossAxisAlignment.start,
                          children: [
                            Text(
                              vs.useKeys ? '声音桥接 · ${vs.shortcut}' : '声音桥接 · 纯音频模式',
                              style: TextStyle(fontSize: 14, fontWeight: FontWeight.w700, color: c.text),
                            ),
                            const SizedBox(height: 2),
                            Text(
                              widget.controller.isCloudConnected
                                  ? '16kHz PCM · CloudHub 加密路由至 ${vs.output}'
                                  : '16kHz PCM · 路由至 ${vs.output}',
                              style: TextStyle(fontSize: 11.5, color: c.dim),
                            ),
                          ],
                        ),
                      ),
                      Container(
                        padding: const EdgeInsets.symmetric(horizontal: 9, vertical: 4),
                        decoration: BoxDecoration(
                          color: live
                              ? c.mintSoft
                              : widget.controller.isConnected
                                  ? c.surfacePill
                                  : c.amberSoft,
                          borderRadius: BorderRadius.circular(999),
                        ),
                        child: Text(
                          live
                              ? (vc.autoCapturing
                                  ? '自动收音中'
                                  : vc.handsFreeLocked
                                      ? '免提 ${_formatDuration(vc.streamingDuration)}'
                                      : '传输中 ${_formatDuration(vc.streamingDuration)}')
                              : vc.starting
                                  ? '启动麦克风...'
                                  : widget.controller.isCloudConnected
                                      ? '云端就绪'
                                      : widget.controller.isConnected
                                          ? '待命就绪'
                                          : '未连接',
                          style: TextStyle(
                            fontSize: 11,
                            fontWeight: FontWeight.w700,
                            color: live
                                ? c.mint
                                : widget.controller.isConnected
                                    ? c.blue
                                    : c.amber,
                          ),
                        ),
                      ),
                      const SizedBox(width: 6),
                      InkWell(
                        borderRadius: BorderRadius.circular(9),
                        onTap: () => _showVoiceBridgeSettings(context),
                        child: Stack(
                          clipBehavior: Clip.none,
                          children: [
                            Container(
                              width: 30,
                              height: 30,
                              alignment: Alignment.center,
                              decoration: BoxDecoration(
                                color: hasCustomConfig ? c.surfacePill : c.surfaceSoft,
                                borderRadius: BorderRadius.circular(9),
                                border: Border.all(
                                  color: hasCustomConfig
                                      ? c.blue.withValues(alpha: 0.45)
                                      : c.border,
                                ),
                              ),
                              child: Icon(
                                Icons.tune_rounded,
                                size: 17,
                                color: hasCustomConfig ? c.blue : c.text,
                              ),
                            ),
                            if (hasCustomConfig)
                              Positioned(
                                right: -2,
                                top: -2,
                                child: Container(
                                  width: 8,
                                  height: 8,
                                  decoration: BoxDecoration(
                                    color: vc.muted ? c.danger : c.mint,
                                    shape: BoxShape.circle,
                                    border: Border.all(color: c.surface, width: 1.5),
                                  ),
                                ),
                              ),
                          ],
                        ),
                      ),
                    ],
                  ),
                  const SizedBox(height: 10),
                  Container(
                    padding: const EdgeInsets.symmetric(horizontal: 11, vertical: 8),
                    decoration: BoxDecoration(
                      color: c.surfaceSoft,
                      borderRadius: BorderRadius.circular(11),
                    ),
                    child: Row(
                      children: [
                        Expanded(
                          child: Column(
                            crossAxisAlignment: CrossAxisAlignment.start,
                            children: [
                              Text('电脑开麦自动收音', style: TextStyle(fontSize: 13, fontWeight: FontWeight.w700, color: c.text)),
                              Text('电脑应用调用 CABLE Output 时自动唤醒采集', style: TextStyle(fontSize: 11, color: c.dim)),
                            ],
                          ),
                        ),
                        Switch.adaptive(
                          value: vs.autoMic,
                          activeTrackColor: c.blue,
                          onChanged: widget.controller.isConnected
                              ? (v) => widget.controller.setPcAutoMic(v)
                              : null,
                        ),
                      ],
                    ),
                  ),
                  const SizedBox(height: 12),
                  // 24-bar real-time waveform
                  Container(
                    height: 64,
                    padding: const EdgeInsets.symmetric(horizontal: 10, vertical: 8),
                    decoration: BoxDecoration(
                      color: c.surfaceSoft,
                      borderRadius: BorderRadius.circular(12),
                    ),
                    child: Row(
                      mainAxisAlignment: MainAxisAlignment.spaceBetween,
                      crossAxisAlignment: CrossAxisAlignment.center,
                      children: vc.levels.map((lv) {
                        final h = (8 + lv * 40).clamp(8.0, 48.0);
                        return AnimatedContainer(
                          duration: const Duration(milliseconds: 70),
                          width: 5.5,
                          height: h,
                          decoration: BoxDecoration(
                            color: live ? c.mint : c.blue.withValues(alpha: 0.65),
                            borderRadius: BorderRadius.circular(999),
                          ),
                        );
                      }).toList(),
                    ),
                  ),
                  if (vc.error != null) ...[
                    const SizedBox(height: 8),
                    Text(vc.error!, style: TextStyle(fontSize: 12, color: c.danger)),
                  ],
                ],
              ),
            ),
          ),

          // Enlarged Hero Talk Button vertically & horizontally centered in remaining space
          Expanded(
            child: LayoutBuilder(
              builder: (context, constraints) => SingleChildScrollView(
                physics: _activePointer != null
                    ? const NeverScrollableScrollPhysics()
                    : const ClampingScrollPhysics(),
                child: ConstrainedBox(
                  constraints: BoxConstraints(minHeight: constraints.maxHeight),
                  child: Center(
                    child: Padding(
                      padding: const EdgeInsets.symmetric(vertical: 16),
                      child: Column(
                        mainAxisSize: MainAxisSize.min,
                        children: [
                          RepaintBoundary(
                            child: SizedBox(
                              width: 190,
                              height: 190,
                              child: Center(
                                child: AnimatedContainer(
                                  duration: const Duration(milliseconds: 140),
                                  width: (live || _activePointer != null) ? 186 : 176,
                                  height: (live || _activePointer != null) ? 186 : 176,
                                  decoration: BoxDecoration(
                                    shape: BoxShape.circle,
                                    gradient: LinearGradient(
                                      begin: Alignment.topLeft,
                                      end: Alignment.bottomRight,
                                      colors: live
                                          ? [const Color(0xFF00B894), const Color(0xFF008F73)]
                                          : [const Color(0xFF256BFF), const Color(0xFF1152DF)],
                                    ),
                                    boxShadow: [
                                      BoxShadow(
                                        color: (live ? c.mint : c.blue).withValues(
                                          alpha: live ? 0.36 : 0.24,
                                        ),
                                        blurRadius: live ? 24 : 18,
                                        spreadRadius: live ? 2 : 0,
                                        offset: const Offset(0, 8),
                                      ),
                                    ],
                                  ),
                                  child: ClipOval(
                                    child: Listener(
                                      behavior: HitTestBehavior.opaque,
                                      onPointerDown: _onTalkPointerDown,
                                      onPointerMove: _onTalkPointerMove,
                                      onPointerUp: (e) => _onTalkPointerUpOrCancel(e),
                                      onPointerCancel: (e) =>
                                          _onTalkPointerUpOrCancel(e, cancelled: true),
                                      child: Column(
                                        mainAxisAlignment: MainAxisAlignment.center,
                                        children: [
                                          Icon(
                                            (vc.handsFreeLocked || _pendingHandsFreeLock)
                                                ? Icons.lock_rounded
                                                : live
                                                    ? Icons.graphic_eq_rounded
                                                    : Icons.mic_rounded,
                                            color: Colors.white,
                                            size: 52,
                                          ),
                                          const SizedBox(height: 8),
                                          Text(
                                            vc.handsFreeLocked
                                                ? '点击停止'
                                                : _pendingHandsFreeLock
                                                    ? '已锁定免提'
                                                    : live
                                                        ? '正在收音...'
                                                        : vc.starting
                                                            ? '启动中...'
                                                            : '按住说话',
                                            style: const TextStyle(
                                              color: Colors.white,
                                              fontSize: 18,
                                              fontWeight: FontWeight.w700,
                                            ),
                                          ),
                                          if (live) ...[
                                            const SizedBox(height: 3),
                                            Text(
                                              _formatDuration(vc.streamingDuration),
                                              style: TextStyle(
                                                color: Colors.white.withValues(alpha: 0.88),
                                                fontSize: 12,
                                                fontWeight: FontWeight.w600,
                                              ),
                                            ),
                                          ],
                                        ],
                                      ),
                                    ),
                                  ),
                                ),
                              ),
                            ),
                          ),
                          const SizedBox(height: 12),
                          Text(
                            _tapHint ??
                                (vc.handsFreeLocked
                                    ? '已锁定免提持续收音，轻点按钮结束'
                                    : _pendingHandsFreeLock
                                        ? '松手后保持免提持续收音'
                                        : (_activePointer != null && _dragDy < -18)
                                            ? '继续上滑锁定免提 ↑'
                                            : live
                                                ? '向上滑动可锁定免提收音，松开发送'
                                                : widget.controller.isCloudConnected
                                                    ? '已通过 CloudHub 加密通道就绪 · 按住说话'
                                                    : '按住说话 · 上滑锁定免提模式'),
                            textAlign: TextAlign.center,
                            style: TextStyle(
                              fontSize: 12.5,
                              color: (_pendingHandsFreeLock ||
                                      (_activePointer != null && _dragDy < -18))
                                  ? c.mint
                                  : c.dim,
                              fontWeight: (_pendingHandsFreeLock ||
                                      (_activePointer != null && _dragDy < -18))
                                  ? FontWeight.w600
                                  : FontWeight.w400,
                            ),
                          ),
                          if (hasCustomConfig) ...[
                            const SizedBox(height: 10),
                            GestureDetector(
                              onTap: () => _showVoiceBridgeSettings(context),
                              child: Wrap(
                                spacing: 6,
                                runSpacing: 6,
                                alignment: WrapAlignment.center,
                                children: [
                                  if (vc.muted)
                                    _StatusTag(label: '已静音', bg: c.dangerSoft, fg: c.danger),
                                  if (vc.gainDb > 0)
                                    _StatusTag(label: '增益 +${vc.gainDb.toInt()}dB', bg: c.surfacePill, fg: c.blue),
                                  if (vc.handsFreeLocked)
                                    _StatusTag(label: '免提已锁定', bg: c.mintSoft, fg: c.mint),
                                ],
                              ),
                            ),
                          ],
                        ],
                      ),
                    ),
                  ),
                ),
              ),
            ),
          ),
        ],
      ),
    );
  }

  Widget _buildAiVoiceChat(BuildContext context) {
    final c = context.hubColors;
    final info = widget.controller.assistantInfo;
    final vc = widget.controller.voice;
    final busy = widget.controller.assistantBusy;
    final turns = widget.controller.chatHistory;

    return Column(
      crossAxisAlignment: CrossAxisAlignment.stretch,
      children: [
        Card(
          child: Padding(
            padding: const EdgeInsets.all(12),
            child: Row(
              children: [
                Expanded(
                  child: Column(
                    crossAxisAlignment: CrossAxisAlignment.start,
                    children: [
                      Text(
                        '${info.role} · ${info.voice}音色',
                        style: TextStyle(fontSize: 14, fontWeight: FontWeight.w700, color: c.text),
                      ),
                      const SizedBox(height: 2),
                      Text(
                        info.configured
                            ? '复用 DeskHub ${info.mode} (${info.model})'
                            : '请先在电脑 DeskHub「AI 助手」完成配置',
                        style: TextStyle(fontSize: 11.5, color: c.dim),
                      ),
                    ],
                  ),
                ),
                FilterChip(
                  label: Text(_playOnPc ? '电脑播报' : '仅文字', style: const TextStyle(fontSize: 11.5)),
                  selected: _playOnPc,
                  onSelected: (v) => setState(() => _playOnPc = v),
                ),
              ],
            ),
          ),
        ),
        const SizedBox(height: 12),
        if (turns.isEmpty)
          Card(
            child: Padding(
              padding: const EdgeInsets.symmetric(vertical: 34, horizontal: 18),
              child: Column(
                children: [
                  Icon(Icons.auto_awesome_rounded, size: 34, color: c.blue),
                  const SizedBox(height: 10),
                  Text('按住下方按钮，直接和 DeskHub AI 助手对话',
                      textAlign: TextAlign.center,
                      style: TextStyle(fontSize: 13.5, fontWeight: FontWeight.w600, color: c.text)),
                  const SizedBox(height: 4),
                  Text('自动复用电脑端角色人设、CloudHub / 自定义模型与语音合成。',
                      textAlign: TextAlign.center,
                      style: TextStyle(fontSize: 12, color: c.dim)),
                ],
              ),
            ),
          )
        else
          ...turns.map((t) => Padding(
                padding: const EdgeInsets.only(bottom: 10),
                child: Column(
                  crossAxisAlignment: CrossAxisAlignment.stretch,
                  children: [
                    Align(
                      alignment: Alignment.centerRight,
                      child: Container(
                        constraints: const BoxConstraints(maxWidth: 280),
                        padding: const EdgeInsets.symmetric(horizontal: 13, vertical: 9),
                        decoration: BoxDecoration(
                          color: c.blue,
                          borderRadius: const BorderRadius.only(
                            topLeft: Radius.circular(14),
                            topRight: Radius.circular(14),
                            bottomLeft: Radius.circular(14),
                            bottomRight: Radius.circular(4),
                          ),
                        ),
                        child: Text(t.question, style: const TextStyle(color: Colors.white, fontSize: 13)),
                      ),
                    ),
                    const SizedBox(height: 6),
                    Align(
                      alignment: Alignment.centerLeft,
                      child: Container(
                        constraints: const BoxConstraints(maxWidth: 300),
                        padding: const EdgeInsets.symmetric(horizontal: 13, vertical: 10),
                        decoration: BoxDecoration(
                          color: c.surface,
                          border: Border.all(color: c.border),
                          borderRadius: const BorderRadius.only(
                            topLeft: Radius.circular(14),
                            topRight: Radius.circular(14),
                            bottomRight: Radius.circular(14),
                            bottomLeft: Radius.circular(4),
                          ),
                        ),
                        child: Column(
                          crossAxisAlignment: CrossAxisAlignment.start,
                          children: [
                            Text(t.answer, style: TextStyle(color: c.text, fontSize: 13, height: 1.45)),
                            const SizedBox(height: 4),
                            Text(
                              '耗时 ${(t.elapsedMs / 1000).toStringAsFixed(2)}s${t.warning != null ? ' · ${t.warning}' : ''}',
                              style: TextStyle(fontSize: 10.5, color: c.dim),
                            ),
                          ],
                        ),
                      ),
                    ),
                  ],
                ),
              )),
        const SizedBox(height: 16),
        Row(
          children: [
            OutlinedButton(
              onPressed: turns.isEmpty ? null : widget.controller.clearChatHistory,
              style: OutlinedButton.styleFrom(
                side: BorderSide(color: c.border),
                padding: const EdgeInsets.symmetric(horizontal: 14, vertical: 14),
                shape: RoundedRectangleBorder(borderRadius: BorderRadius.circular(12)),
              ),
              child: const Text('新对话'),
            ),
            const SizedBox(width: 10),
            Expanded(
              child: GestureDetector(
                onLongPressStart: busy
                    ? null
                    : (_) async {
                        if (!widget.controller.isConnected) {
                          widget.onRequireConnect();
                          return;
                        }
                        if (widget.controller.vibrateOnTalk) NativeBridge.vibrateLight();
                        await vc.startClipCapture();
                      },
                onLongPressEnd: busy
                    ? null
                    : (_) async {
                        final pcm = await vc.stopClipCapture();
                        if (pcm.isNotEmpty) {
                          await widget.controller.sendAssistantVoiceClip(
                            pcm,
                            playOnPc: _playOnPc,
                            reset: turns.isEmpty,
                          );
                        }
                      },
                onLongPressCancel: busy
                    ? null
                    : () {
                        unawaited(vc.stopClipCapture());
                      },
                child: Container(
                  padding: const EdgeInsets.symmetric(vertical: 14),
                  decoration: BoxDecoration(
                    color: vc.capturingClip
                        ? c.mint
                        : busy
                            ? c.dim
                            : c.blue,
                    borderRadius: BorderRadius.circular(12),
                  ),
                  alignment: Alignment.center,
                  child: Row(
                    mainAxisAlignment: MainAxisAlignment.center,
                    children: [
                      if (busy)
                        const SizedBox(
                          width: 16,
                          height: 16,
                          child: CircularProgressIndicator(strokeWidth: 2, color: Colors.white),
                        )
                      else
                        const Icon(Icons.mic_rounded, color: Colors.white, size: 20),
                      const SizedBox(width: 8),
                      Text(
                        busy
                            ? '正在识别与思考...'
                            : vc.capturingClip
                                ? '正在听，松开发送'
                                : '按住向 AI 提问',
                        style: const TextStyle(
                          color: Colors.white,
                          fontSize: 14,
                          fontWeight: FontWeight.w700,
                        ),
                      ),
                    ],
                  ),
                ),
              ),
            ),
          ],
        ),
      ],
    );
  }
}

class _SubTabButton extends StatelessWidget {
  const _SubTabButton({
    required this.label,
    required this.selected,
    required this.onTap,
  });

  final String label;
  final bool selected;
  final VoidCallback onTap;

  @override
  Widget build(BuildContext context) {
    final c = context.hubColors;
    return Expanded(
      child: GestureDetector(
        onTap: onTap,
        child: AnimatedContainer(
          duration: const Duration(milliseconds: 160),
          padding: const EdgeInsets.symmetric(vertical: 8),
          decoration: BoxDecoration(
            color: selected ? c.surface : Colors.transparent,
            borderRadius: BorderRadius.circular(9),
            boxShadow: selected
                ? [BoxShadow(color: Colors.black.withValues(alpha: 0.06), blurRadius: 4, offset: const Offset(0, 1))]
                : null,
          ),
          alignment: Alignment.center,
          child: Text(
            label,
            style: TextStyle(
              fontSize: 13,
              fontWeight: FontWeight.w700,
              color: selected ? c.blue : c.dim,
            ),
          ),
        ),
      ),
    );
  }
}

class _StatusTag extends StatelessWidget {
  const _StatusTag({
    required this.label,
    required this.bg,
    required this.fg,
  });

  final String label;
  final Color bg;
  final Color fg;

  @override
  Widget build(BuildContext context) {
    return Container(
      padding: const EdgeInsets.symmetric(horizontal: 9, vertical: 4),
      decoration: BoxDecoration(
        color: bg,
        borderRadius: BorderRadius.circular(999),
      ),
      child: Text(
        label,
        style: TextStyle(
          fontSize: 11,
          fontWeight: FontWeight.w700,
          color: fg,
        ),
      ),
    );
  }
}
