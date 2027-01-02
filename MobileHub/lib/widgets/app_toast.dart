import 'dart:async';
import 'dart:ui';

import 'package:flutter/material.dart';

import '../theme/app_theme.dart';

enum AppToastKind { success, info, error }

/// Unified top floating pill toast that follows MobileHub's light/dark theme
/// without ever obscuring the bottom input bar or navigation dock (Plan A).
class AppToast {
  AppToast._();

  static _AppToastHostState? _host;

  static void show(
    String message, {
    AppToastKind? kind,
    Duration? duration,
    BuildContext? fallbackContext,
  }) {
    final trimmed = message.trim();
    if (trimmed.isEmpty) return;
    final resolvedKind = kind ?? inferKind(trimmed);
    final resolvedDuration = duration ??
        (resolvedKind == AppToastKind.error || trimmed.length > 22
            ? const Duration(milliseconds: 2800)
            : const Duration(milliseconds: 2100));

    final host = _host;
    if (host != null && host.mounted) {
      host.showToast(
        message: trimmed,
        kind: resolvedKind,
        duration: resolvedDuration,
      );
      return;
    }

    if (fallbackContext != null && fallbackContext.mounted) {
      ScaffoldMessenger.maybeOf(fallbackContext)
        ?..hideCurrentSnackBar()
        ..showSnackBar(
          SnackBar(content: Text(trimmed), duration: resolvedDuration),
        );
    }
  }

  static void dismiss() {
    final host = _host;
    if (host != null && host.mounted) {
      host.dismiss();
    }
  }

  static AppToastKind inferKind(String msg) {
    const errorHints = [
      '失败',
      '异常',
      '错误',
      '无法',
      '无效',
      '太短',
      '为空',
      '请先连接',
      '不存在',
      '未检测',
      '未识别',
      '暂无可',
      '失效',
      '过期',
    ];
    for (final hint in errorHints) {
      if (msg.contains(hint)) return AppToastKind.error;
    }
    if (msg.startsWith('已') ||
        msg.contains('成功') ||
        msg.contains('完成') ||
        msg.contains('已保存') ||
        msg.contains('已同步')) {
      return AppToastKind.success;
    }
    return AppToastKind.info;
  }
}

class AppToastHost extends StatefulWidget {
  const AppToastHost({super.key, required this.child});

  final Widget child;

  @override
  State<AppToastHost> createState() => _AppToastHostState();
}

class _AppToastHostState extends State<AppToastHost>
    with SingleTickerProviderStateMixin {
  late final AnimationController _animCtrl;
  late final Animation<double> _opacity;
  late final Animation<Offset> _slide;
  late final Animation<double> _scale;

  Timer? _hideTimer;
  String? _message;
  AppToastKind _kind = AppToastKind.info;
  bool _dismissing = false;

  @override
  void initState() {
    super.initState();
    AppToast._host = this;
    _animCtrl = AnimationController(
      vsync: this,
      duration: const Duration(milliseconds: 220),
      reverseDuration: const Duration(milliseconds: 170),
    );
    final curved = CurvedAnimation(
      parent: _animCtrl,
      curve: Curves.easeOutCubic,
      reverseCurve: Curves.easeInCubic,
    );
    _opacity = curved;
    _slide = Tween<Offset>(
      begin: const Offset(0, -0.35),
      end: Offset.zero,
    ).animate(curved);
    _scale = Tween<double>(begin: 0.96, end: 1.0).animate(curved);
    _animCtrl.addStatusListener((status) {
      if (_dismissing &&
          status == AnimationStatus.dismissed &&
          mounted &&
          _message != null) {
        _dismissing = false;
        setState(() => _message = null);
      }
    });
  }

  @override
  void dispose() {
    if (identical(AppToast._host, this)) {
      AppToast._host = null;
    }
    _hideTimer?.cancel();
    _animCtrl.dispose();
    super.dispose();
  }

  void showToast({
    required String message,
    required AppToastKind kind,
    required Duration duration,
  }) {
    _hideTimer?.cancel();
    _dismissing = false;
    setState(() {
      _message = message;
      _kind = kind;
    });
    _animCtrl.forward(from: _animCtrl.value > 0.2 ? 0.35 : 0.0);
    _hideTimer = Timer(duration, dismiss);
  }

  void dismiss() {
    _hideTimer?.cancel();
    if (_message == null) return;
    _dismissing = true;
    if (_animCtrl.status == AnimationStatus.dismissed) {
      _dismissing = false;
      if (mounted) setState(() => _message = null);
      return;
    }
    if (_animCtrl.status != AnimationStatus.reverse) {
      _animCtrl.reverse();
    }
  }

  @override
  Widget build(BuildContext context) {
    final msg = _message;
    return Stack(
      children: [
        widget.child,
        if (msg != null) _buildToastOverlay(context, msg),
      ],
    );
  }

  Widget _buildToastOverlay(BuildContext context, String msg) {
    final c = context.hubColors;
    final isDark = Theme.of(context).brightness == Brightness.dark;
    final topPad = MediaQuery.paddingOf(context).top;

    final (IconData icon, Color accent, Color badgeBg) = switch (_kind) {
      AppToastKind.success => (Icons.check_rounded, c.mint, c.mintSoft),
      AppToastKind.error => (Icons.priority_high_rounded, c.danger, c.dangerSoft),
      AppToastKind.info => (Icons.info_outline_rounded, c.blue, c.surfacePill),
    };

    final bgColor = isDark
        ? c.surface.withValues(alpha: 0.94)
        : Colors.white.withValues(alpha: 0.95);
    final borderColor = _kind == AppToastKind.error
        ? c.danger.withValues(alpha: isDark ? 0.45 : 0.32)
        : c.border;

    return Positioned(
      top: topPad + 56,
      left: 18,
      right: 18,
      child: IgnorePointer(
        ignoring: false,
        child: Align(
          alignment: Alignment.topCenter,
          child: FadeTransition(
            opacity: _opacity,
            child: SlideTransition(
              position: _slide,
              child: ScaleTransition(
                scale: _scale,
                child: GestureDetector(
                  onTap: dismiss,
                  onVerticalDragEnd: (details) {
                    if ((details.primaryVelocity ?? 0) < -120) {
                      dismiss();
                    }
                  },
                  child: Material(
                    type: MaterialType.transparency,
                    child: ConstrainedBox(
                      constraints: const BoxConstraints(maxWidth: 360),
                      child: DecoratedBox(
                        decoration: BoxDecoration(
                          borderRadius: BorderRadius.circular(999),
                          boxShadow: [
                            BoxShadow(
                              color: isDark
                                  ? Colors.black.withValues(alpha: 0.45)
                                  : c.blue.withValues(alpha: 0.14),
                              blurRadius: isDark ? 24 : 20,
                              offset: const Offset(0, 6),
                            ),
                            if (!isDark)
                              BoxShadow(
                                color: const Color(0xFF102543)
                                    .withValues(alpha: 0.06),
                                blurRadius: 4,
                                offset: const Offset(0, 1),
                              ),
                          ],
                        ),
                        child: ClipRRect(
                          borderRadius: BorderRadius.circular(999),
                          child: BackdropFilter(
                            filter: ImageFilter.blur(sigmaX: 16, sigmaY: 16),
                            child: Container(
                              padding: const EdgeInsets.fromLTRB(11, 8, 15, 8),
                              decoration: BoxDecoration(
                                color: bgColor,
                                borderRadius: BorderRadius.circular(999),
                                border: Border.all(color: borderColor),
                              ),
                              child: Row(
                                mainAxisSize: MainAxisSize.min,
                                children: [
                                  Container(
                                    width: 20,
                                    height: 20,
                                    decoration: BoxDecoration(
                                      color: badgeBg,
                                      shape: BoxShape.circle,
                                    ),
                                    alignment: Alignment.center,
                                    child: Icon(icon, size: 13, color: accent),
                                  ),
                                  const SizedBox(width: 8),
                                  Flexible(
                                    child: Text(
                                      msg,
                                      maxLines: 2,
                                      overflow: TextOverflow.ellipsis,
                                      style: TextStyle(
                                        fontSize: 13,
                                        fontWeight: FontWeight.w600,
                                        color: c.text,
                                        height: 1.35,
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
              ),
            ),
          ),
        ),
      ),
    );
  }
}
