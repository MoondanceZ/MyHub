import 'dart:ui';

import 'package:flutter/material.dart';

class HubGalleryAction {
  const HubGalleryAction({
    required this.icon,
    required this.label,
    required this.onTap,
    this.color = Colors.white,
  });

  final IconData icon;
  final String label;
  final VoidCallback onTap;
  final Color color;
}

Future<void> showHubImageGallery({
  required BuildContext context,
  required int itemCount,
  required int initialIndex,
  required Widget Function(BuildContext context, int index) imageBuilder,
  required String Function(int index) titleBuilder,
  String? Function(int index)? subtitleBuilder,
  String? Function(int index)? badgeTextBuilder,
  Color Function(int index)? badgeBgBuilder,
  Color Function(int index)? badgeFgBuilder,
  List<HubGalleryAction> Function(BuildContext dialogContext, int index)? actionsBuilder,
  ValueChanged<int>? onPageChanged,
  bool Function(int index)? isLoadingBuilder,
  Listenable? repaintListenable,
}) {
  if (itemCount <= 0) return Future<void>.value();
  return showGeneralDialog<void>(
    context: context,
    barrierDismissible: true,
    barrierLabel: '关闭图片预览',
    barrierColor: Colors.black,
    transitionDuration: const Duration(milliseconds: 220),
    pageBuilder: (ctx, _, _) => _HubImageGalleryDialog(
      itemCount: itemCount,
      initialIndex: initialIndex,
      imageBuilder: imageBuilder,
      titleBuilder: titleBuilder,
      subtitleBuilder: subtitleBuilder,
      badgeTextBuilder: badgeTextBuilder,
      badgeBgBuilder: badgeBgBuilder,
      badgeFgBuilder: badgeFgBuilder,
      actionsBuilder: actionsBuilder,
      onPageChanged: onPageChanged,
      isLoadingBuilder: isLoadingBuilder,
      repaintListenable: repaintListenable,
    ),
    transitionBuilder: (_, anim, _, child) => FadeTransition(
      opacity: CurvedAnimation(parent: anim, curve: Curves.easeOutCubic),
      child: child,
    ),
  );
}

class _HubImageGalleryDialog extends StatefulWidget {
  const _HubImageGalleryDialog({
    required this.itemCount,
    required this.initialIndex,
    required this.imageBuilder,
    required this.titleBuilder,
    this.subtitleBuilder,
    this.badgeTextBuilder,
    this.badgeBgBuilder,
    this.badgeFgBuilder,
    this.actionsBuilder,
    this.onPageChanged,
    this.isLoadingBuilder,
    this.repaintListenable,
  });

  final int itemCount;
  final int initialIndex;
  final Widget Function(BuildContext context, int index) imageBuilder;
  final String Function(int index) titleBuilder;
  final String? Function(int index)? subtitleBuilder;
  final String? Function(int index)? badgeTextBuilder;
  final Color Function(int index)? badgeBgBuilder;
  final Color Function(int index)? badgeFgBuilder;
  final List<HubGalleryAction> Function(BuildContext dialogContext, int index)? actionsBuilder;
  final ValueChanged<int>? onPageChanged;
  final bool Function(int index)? isLoadingBuilder;
  final Listenable? repaintListenable;

  @override
  State<_HubImageGalleryDialog> createState() => _HubImageGalleryDialogState();
}

class _HubImageGalleryDialogState extends State<_HubImageGalleryDialog>
    with SingleTickerProviderStateMixin {
  late final PageController _pageCtrl;
  late final TransformationController _transformCtrl;
  late final AnimationController _zoomAnimCtrl;
  Animation<Matrix4>? _zoomAnim;
  TapDownDetails? _doubleTapDetails;

  late int _index;
  bool _chromeVisible = true;
  bool _isZoomed = false;
  double _dragOffsetY = 0;

  @override
  void initState() {
    super.initState();
    _index = widget.initialIndex.clamp(0, widget.itemCount - 1);
    _pageCtrl = PageController(initialPage: _index);
    _transformCtrl = TransformationController()..addListener(_onTransformChanged);
    _zoomAnimCtrl = AnimationController(
      vsync: this,
      duration: const Duration(milliseconds: 220),
    )..addListener(() {
        if (_zoomAnim != null) {
          _transformCtrl.value = _zoomAnim!.value;
        }
      });
    widget.onPageChanged?.call(_index);
  }

  void _onTransformChanged() {
    final scale = _transformCtrl.value.getMaxScaleOnAxis();
    final zoomed = scale > 1.06;
    if (zoomed != _isZoomed && mounted) {
      setState(() => _isZoomed = zoomed);
    }
  }

  void _resetZoom() {
    _zoomAnimCtrl.stop();
    _transformCtrl.value = Matrix4.identity();
    if (_isZoomed) setState(() => _isZoomed = false);
  }

  void _handleDoubleTap() {
    final scale = _transformCtrl.value.getMaxScaleOnAxis();
    final Matrix4 target;
    if (scale > 1.15) {
      target = Matrix4.identity();
    } else {
      const zoom = 2.6;
      final pos = _doubleTapDetails?.localPosition ??
          Offset(
            MediaQuery.of(context).size.width / 2,
            MediaQuery.of(context).size.height / 2,
          );
      target = Matrix4.diagonal3Values(zoom, zoom, 1.0)
        ..setTranslationRaw(-pos.dx * (zoom - 1), -pos.dy * (zoom - 1), 0);
    }
    _zoomAnim = Matrix4Tween(begin: _transformCtrl.value, end: target).animate(
      CurvedAnimation(parent: _zoomAnimCtrl, curve: Curves.easeOutCubic),
    );
    _zoomAnimCtrl.forward(from: 0);
  }

  @override
  void dispose() {
    _zoomAnimCtrl.dispose();
    _transformCtrl.removeListener(_onTransformChanged);
    _transformCtrl.dispose();
    _pageCtrl.dispose();
    super.dispose();
  }

  Widget _buildBody(BuildContext context) {
    final dragProgress = (_dragOffsetY.abs() / 260).clamp(0.0, 1.0);
    final bgOpacity = (1.0 - dragProgress * 0.65).clamp(0.25, 1.0);
    final dragScale = (1.0 - dragProgress * 0.16).clamp(0.84, 1.0);
    final topPad = MediaQuery.of(context).padding.top;
    final bottomPad = MediaQuery.of(context).padding.bottom;

    final title = widget.titleBuilder(_index);
    final subtitle = widget.subtitleBuilder?.call(_index);
    final badgeText = widget.badgeTextBuilder?.call(_index);
    final badgeBg = widget.badgeBgBuilder?.call(_index) ??
        const Color(0xFF38BDF8).withValues(alpha: 0.22);
    final badgeFg = widget.badgeFgBuilder?.call(_index) ?? const Color(0xFF93C5FD);
    final isLoading = widget.isLoadingBuilder?.call(_index) ?? false;
    final actions = widget.actionsBuilder?.call(context, _index) ?? const <HubGalleryAction>[];

    return Material(
      type: MaterialType.transparency,
      child: AnimatedContainer(
        duration: _dragOffsetY == 0
            ? const Duration(milliseconds: 180)
            : Duration.zero,
        color: Colors.black.withValues(alpha: bgOpacity),
        child: Stack(
          fit: StackFit.expand,
          children: [
            // Interactive Swipeable Gallery
            GestureDetector(
              onTap: () => setState(() => _chromeVisible = !_chromeVisible),
              onDoubleTapDown: (d) => _doubleTapDetails = d,
              onDoubleTap: _handleDoubleTap,
              onVerticalDragUpdate: _isZoomed
                  ? null
                  : (d) {
                      setState(() {
                        _dragOffsetY = (_dragOffsetY + d.delta.dy).clamp(-220.0, 320.0);
                      });
                    },
              onVerticalDragEnd: _isZoomed
                  ? null
                  : (d) {
                      final velocity = d.primaryVelocity ?? 0;
                      if (_dragOffsetY > 95 || velocity > 700) {
                        Navigator.of(context).pop();
                      } else {
                        setState(() => _dragOffsetY = 0);
                      }
                    },
              child: Transform.translate(
                offset: Offset(0, _dragOffsetY),
                child: Transform.scale(
                  scale: dragScale,
                  child: PageView.builder(
                    controller: _pageCtrl,
                    physics: _isZoomed
                        ? const NeverScrollableScrollPhysics()
                        : const BouncingScrollPhysics(),
                    itemCount: widget.itemCount,
                    onPageChanged: (i) {
                      _resetZoom();
                      setState(() => _index = i);
                      widget.onPageChanged?.call(i);
                    },
                    itemBuilder: (context, i) {
                      final isCurrentPage = i == _index;
                      return InteractiveViewer(
                        transformationController: isCurrentPage ? _transformCtrl : null,
                        minScale: 1.0,
                        maxScale: 4.5,
                        panEnabled: _isZoomed,
                        child: Center(
                          child: widget.imageBuilder(context, i),
                        ),
                      );
                    },
                  ),
                ),
              ),
            ),

            // Top Gradient Scrim + Frosted Header
            Positioned(
              top: 0,
              left: 0,
              right: 0,
              child: IgnorePointer(
                ignoring: !_chromeVisible || _dragOffsetY != 0,
                child: AnimatedOpacity(
                  duration: const Duration(milliseconds: 180),
                  opacity: (_chromeVisible && _dragOffsetY == 0) ? 1.0 : 0.0,
                  child: Container(
                    padding: EdgeInsets.fromLTRB(16, topPad + 10, 16, 22),
                    decoration: const BoxDecoration(
                      gradient: LinearGradient(
                        begin: Alignment.topCenter,
                        end: Alignment.bottomCenter,
                        colors: [Color(0xB8000000), Colors.transparent],
                      ),
                    ),
                    child: Row(
                      children: [
                        HubGlassCircleBtn(
                          icon: Icons.close_rounded,
                          tooltip: '关闭',
                          onTap: () => Navigator.of(context).pop(),
                        ),
                        Expanded(
                          child: Column(
                            mainAxisSize: MainAxisSize.min,
                            children: [
                              Text(
                                '${_index + 1} / ${widget.itemCount}',
                                style: const TextStyle(
                                  color: Colors.white,
                                  fontSize: 15,
                                  fontWeight: FontWeight.w700,
                                  letterSpacing: 0.4,
                                ),
                              ),
                              if ((badgeText != null && badgeText.isNotEmpty) || isLoading) ...[
                                const SizedBox(height: 3),
                                Container(
                                  padding: const EdgeInsets.symmetric(
                                    horizontal: 8,
                                    vertical: 2,
                                  ),
                                  decoration: BoxDecoration(
                                    color: badgeBg,
                                    borderRadius: BorderRadius.circular(999),
                                  ),
                                  child: Row(
                                    mainAxisSize: MainAxisSize.min,
                                    children: [
                                      if (isLoading) ...[
                                        SizedBox(
                                          width: 10,
                                          height: 10,
                                          child: CircularProgressIndicator(
                                            strokeWidth: 1.6,
                                            color: badgeFg,
                                          ),
                                        ),
                                        const SizedBox(width: 5),
                                      ],
                                      if (badgeText != null && badgeText.isNotEmpty)
                                        Text(
                                          badgeText,
                                          style: TextStyle(
                                            color: badgeFg,
                                            fontSize: 10.5,
                                            fontWeight: FontWeight.w600,
                                          ),
                                        ),
                                    ],
                                  ),
                                ),
                              ],
                            ],
                          ),
                        ),
                        const SizedBox(width: 38),
                      ],
                    ),
                  ),
                ),
              ),
            ),

            // Bottom Gradient Scrim + Caption + Frosted-Glass Floating Action Dock
            Positioned(
              left: 0,
              right: 0,
              bottom: 0,
              child: IgnorePointer(
                ignoring: !_chromeVisible || _dragOffsetY != 0,
                child: AnimatedOpacity(
                  duration: const Duration(milliseconds: 180),
                  opacity: (_chromeVisible && _dragOffsetY == 0) ? 1.0 : 0.0,
                  child: Container(
                    padding: EdgeInsets.fromLTRB(20, 28, 20, bottomPad + 16),
                    decoration: const BoxDecoration(
                      gradient: LinearGradient(
                        begin: Alignment.bottomCenter,
                        end: Alignment.topCenter,
                        colors: [Color(0xD0000000), Colors.transparent],
                      ),
                    ),
                    child: Column(
                      mainAxisSize: MainAxisSize.min,
                      children: [
                        if (title.isNotEmpty)
                          Text(
                            title,
                            maxLines: 1,
                            overflow: TextOverflow.ellipsis,
                            textAlign: TextAlign.center,
                            style: const TextStyle(
                              color: Colors.white,
                              fontSize: 13,
                              fontWeight: FontWeight.w600,
                            ),
                          ),
                        if (subtitle != null && subtitle.isNotEmpty) ...[
                          const SizedBox(height: 2),
                          Text(
                            subtitle,
                            maxLines: 1,
                            overflow: TextOverflow.ellipsis,
                            textAlign: TextAlign.center,
                            style: const TextStyle(
                              color: Colors.white60,
                              fontSize: 11,
                            ),
                          ),
                        ],
                        if (actions.isNotEmpty) ...[
                          const SizedBox(height: 14),
                          ClipRRect(
                            borderRadius: BorderRadius.circular(22),
                            child: BackdropFilter(
                              filter: ImageFilter.blur(sigmaX: 18, sigmaY: 18),
                              child: Container(
                                padding: const EdgeInsets.symmetric(
                                  horizontal: 10,
                                  vertical: 8,
                                ),
                                decoration: BoxDecoration(
                                  color: Colors.white.withValues(alpha: 0.12),
                                  borderRadius: BorderRadius.circular(22),
                                  border: Border.all(
                                    color: Colors.white.withValues(alpha: 0.16),
                                  ),
                                ),
                                child: Row(
                                  mainAxisSize: MainAxisSize.min,
                                  children: actions
                                      .map(
                                        (a) => HubGalleryDockBtn(
                                          icon: a.icon,
                                          label: a.label,
                                          color: a.color,
                                          onTap: a.onTap,
                                        ),
                                      )
                                      .toList(),
                                ),
                              ),
                            ),
                          ),
                        ],
                      ],
                    ),
                  ),
                ),
              ),
            ),
          ],
        ),
      ),
    );
  }

  @override
  Widget build(BuildContext context) {
    final listenable = widget.repaintListenable;
    if (listenable == null) return _buildBody(context);
    return AnimatedBuilder(
      animation: listenable,
      builder: (context, _) => _buildBody(context),
    );
  }
}

class HubGlassCircleBtn extends StatelessWidget {
  const HubGlassCircleBtn({
    super.key,
    required this.icon,
    required this.tooltip,
    required this.onTap,
  });

  final IconData icon;
  final String tooltip;
  final VoidCallback onTap;

  @override
  Widget build(BuildContext context) {
    return Tooltip(
      message: tooltip,
      child: ClipOval(
        child: BackdropFilter(
          filter: ImageFilter.blur(sigmaX: 14, sigmaY: 14),
          child: Material(
            color: Colors.white.withValues(alpha: 0.14),
            child: InkWell(
              onTap: onTap,
              child: Container(
                width: 38,
                height: 38,
                decoration: BoxDecoration(
                  shape: BoxShape.circle,
                  border: Border.all(
                    color: Colors.white.withValues(alpha: 0.18),
                  ),
                ),
                alignment: Alignment.center,
                child: Icon(icon, color: Colors.white, size: 20),
              ),
            ),
          ),
        ),
      ),
    );
  }
}

class HubGalleryDockBtn extends StatelessWidget {
  const HubGalleryDockBtn({
    super.key,
    required this.icon,
    required this.label,
    required this.onTap,
    this.color = Colors.white,
  });

  final IconData icon;
  final String label;
  final VoidCallback onTap;
  final Color color;

  @override
  Widget build(BuildContext context) {
    return Material(
      color: Colors.transparent,
      child: InkWell(
        borderRadius: BorderRadius.circular(14),
        onTap: onTap,
        child: Padding(
          padding: const EdgeInsets.symmetric(horizontal: 18, vertical: 6),
          child: Column(
            mainAxisSize: MainAxisSize.min,
            children: [
              Icon(icon, color: color, size: 21),
              const SizedBox(height: 3),
              Text(
                label,
                style: TextStyle(
                  color: color.withValues(alpha: 0.92),
                  fontSize: 11,
                  fontWeight: FontWeight.w600,
                ),
              ),
            ],
          ),
        ),
      ),
    );
  }
}
