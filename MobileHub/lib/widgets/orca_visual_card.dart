import 'dart:collection';

import 'package:flutter/foundation.dart';
import 'package:flutter/gestures.dart';
import 'package:flutter/material.dart';
import 'package:flutter/rendering.dart';
import 'package:flutter/services.dart';

import '../models/hub_models.dart';
import '../services/hub_controller.dart';
import '../services/native_bridge.dart';
import '../theme/app_theme.dart';

class OrcaVisualDirective {
  const OrcaVisualDirective({required this.file, this.title});
  final String file;
  final String? title;
}

class OrcaVisualLayoutState {
  const OrcaVisualLayoutState({
    this.autoNeeded = false,
    this.isWide = false,
    this.contentWidth = 0,
    this.viewportWidth = 0,
    this.mode = 'auto',
    this.scrollLeft = 0,
    this.maxScrollLeft = 0,
  });

  final bool autoNeeded;
  final bool isWide;
  final int contentWidth;
  final int viewportWidth;
  final String mode;
  final int scrollLeft;
  final int maxScrollLeft;

  bool get hasHorizontalOverflow =>
      (isWide && contentWidth > viewportWidth + 6 && viewportWidth > 0) || maxScrollLeft > 6;

  double get thumbFraction {
    if (contentWidth <= 0 || viewportWidth <= 0) return 0.4;
    return (viewportWidth / contentWidth).clamp(0.16, 0.92);
  }

  double get scrollFraction {
    final maxX = maxScrollLeft > 0 ? maxScrollLeft : (contentWidth - viewportWidth);
    if (maxX <= 0) return 0.0;
    return (scrollLeft / maxX).clamp(0.0, 1.0);
  }

  OrcaVisualLayoutState copyWith({
    bool? autoNeeded,
    bool? isWide,
    int? contentWidth,
    int? viewportWidth,
    String? mode,
    int? scrollLeft,
    int? maxScrollLeft,
  }) {
    return OrcaVisualLayoutState(
      autoNeeded: autoNeeded ?? this.autoNeeded,
      isWide: isWide ?? this.isWide,
      contentWidth: contentWidth ?? this.contentWidth,
      viewportWidth: viewportWidth ?? this.viewportWidth,
      mode: mode ?? this.mode,
      scrollLeft: scrollLeft ?? this.scrollLeft,
      maxScrollLeft: maxScrollLeft ?? this.maxScrollLeft,
    );
  }

  static OrcaVisualLayoutState fromMap(Map<Object?, Object?> raw, OrcaVisualLayoutState prev) {
    final cw = (raw['contentWidth'] as num?)?.round() ?? prev.contentWidth;
    final vw = (raw['viewportWidth'] as num?)?.round() ?? prev.viewportWidth;
    final maxX = (cw - vw) > 0 ? (cw - vw) : 0;
    return prev.copyWith(
      autoNeeded: raw['autoNeeded'] == true,
      isWide: raw['isWide'] == true,
      contentWidth: cw,
      viewportWidth: vw,
      mode: (raw['mode'] as String?) ?? prev.mode,
      maxScrollLeft: maxX,
      scrollLeft: prev.scrollLeft.clamp(0, maxX),
    );
  }
}

class _VisualSnapshot {
  const _VisualSnapshot({
    required this.pngBytes,
    required this.autoNeeded,
    required this.isWide,
    required this.contentWidth,
    required this.contentHeight,
    required this.fullHeight,
    required this.viewportWidth,
    required this.mode,
  });

  final Uint8List pngBytes;
  final bool autoNeeded;
  final bool isWide;
  final int contentWidth;
  final int contentHeight;
  final int fullHeight;
  final int viewportWidth;
  final String mode;
}

class _VisualSnapshotCache {
  static const int _maxEntries = 24;
  static final LinkedHashMap<String, _VisualSnapshot> _entries = LinkedHashMap<String, _VisualSnapshot>();

  static _VisualSnapshot? get(String key) {
    final hit = _entries.remove(key);
    if (hit != null) {
      _entries[key] = hit;
    }
    return hit;
  }

  static void put(String key, _VisualSnapshot value) {
    _entries.remove(key);
    _entries[key] = value;
    while (_entries.length > _maxEntries) {
      _entries.remove(_entries.keys.first);
    }
  }
}

const MethodChannel _snapshotChannel = MethodChannel('com.deskhub.mobile_hub/visual_snapshot');

final RegExp _orcaVisualAttrRe = RegExp(r'^([a-z]+)="([^"]*)"');
final RegExp _orcaVisualFileRe = RegExp(r'^[\p{L}\p{N}][\p{L}\p{M}\p{N}._-]{0,127}\.html$', unicode: true);
final RegExp _orcaWinDeviceRe = RegExp(r'^(?:con|prn|aux|nul|com[0-9]|lpt[0-9])$', caseSensitive: false);

OrcaVisualDirective? tryParseOrcaVisualLine(String rawLine) {
  if (rawLine.isEmpty || rawLine.length > 512) return null;
  var line = rawLine;
  if (line.endsWith('\r')) line = line.substring(0, line.length - 1);
  int indent = 0;
  while (indent < line.length && line.codeUnitAt(indent) == 0x20) {
    indent++;
  }
  if (indent > 3) return null;
  const prefix = '::orca-visual{';
  if (!line.startsWith(prefix, indent)) return null;
  final trimmedEnd = line.replaceFirst(RegExp(r'[ \t]+$'), '');
  if (!trimmedEnd.endsWith('}')) return null;

  var body = trimmedEnd.substring(indent + prefix.length, trimmedEnd.length - 1).trim();
  final attrs = <String, String>{};
  while (body.isNotEmpty) {
    final m = _orcaVisualAttrRe.firstMatch(body);
    if (m == null) return null;
    final k = m.group(1)!;
    final v = m.group(2)!;
    if (attrs.containsKey(k) || v.contains('\\')) return null;
    attrs[k] = v;
    body = body.substring(m.end);
    if (body.isNotEmpty) {
      if (body[0] != ' ' && body[0] != '\t') return null;
      body = body.trimLeft();
    }
  }

  final file = attrs['file'] ?? '';
  if (file.isEmpty || file.length > 128 || file.contains('..') || !_orcaVisualFileRe.hasMatch(file)) {
    return null;
  }
  final dot = file.indexOf('.');
  if (dot <= 0 || _orcaWinDeviceRe.hasMatch(file.substring(0, dot))) return null;

  final rawTitle = attrs['title']?.trim();
  final title = (rawTitle != null && rawTitle.isNotEmpty)
      ? (rawTitle.length > 120 ? rawTitle.substring(0, 120) : rawTitle)
      : null;
  return OrcaVisualDirective(file: file, title: title);
}

String _hexColor(Color color) {
  final r = (color.r * 255).round().clamp(0, 255).toRadixString(16).padLeft(2, '0');
  final g = (color.g * 255).round().clamp(0, 255).toRadixString(16).padLeft(2, '0');
  final b = (color.b * 255).round().clamp(0, 255).toRadixString(16).padLeft(2, '0');
  return '#$r$g$b';
}

String _buildOrcaThemeCss(BuildContext context, MobileHubColors c) {
  final isDark = Theme.of(context).brightness == Brightness.dark;
  final bg = _hexColor(isDark ? c.bg : c.surfaceSoft);
  final card = _hexColor(c.surface);
  final fg = _hexColor(c.text);
  final muted = _hexColor(c.surfaceSoft);
  final mutedFg = _hexColor(c.dim);
  final border = _hexColor(c.border);
  final primary = _hexColor(c.blue);
  final secondary = _hexColor(c.surfacePill);
  final secondaryFg = _hexColor(c.blue);
  final accent = _hexColor(c.surfacePill);
  final destructive = _hexColor(c.danger);
  final scheme = isDark ? 'dark' : 'light';
  return ':root{'
      'color-scheme:$scheme;'
      '--background:$bg;'
      '--foreground:$fg;'
      '--card:$card;'
      '--card-foreground:$fg;'
      '--popover:$card;'
      '--popover-foreground:$fg;'
      '--primary:$primary;'
      '--primary-foreground:#ffffff;'
      '--secondary:$secondary;'
      '--secondary-foreground:$secondaryFg;'
      '--muted:$muted;'
      '--muted-foreground:$mutedFg;'
      '--accent:$accent;'
      '--accent-foreground:$fg;'
      '--destructive:$destructive;'
      '--border:$border;'
      '--input:$border;'
      '--ring:$primary;'
      '--radius:12px;'
      '--chart-1:$primary;'
      '--chart-2:${_hexColor(c.mint)};'
      '--chart-3:${_hexColor(c.amber)};'
      '--chart-4:${_hexColor(c.purple)};'
      '--chart-5:$destructive;'
      '}';
}

class _LayoutToggleButton extends StatelessWidget {
  const _LayoutToggleButton({
    required this.isWide,
    required this.onTap,
  });

  final bool isWide;
  final VoidCallback onTap;

  @override
  Widget build(BuildContext context) {
    final c = context.hubColors;
    return Tooltip(
      message: isWide ? '当前为宽屏横滑，点击切回适应手机' : '切换宽屏横滑查看',
      child: InkWell(
        borderRadius: BorderRadius.circular(8),
        onTap: onTap,
        child: Container(
          height: 28,
          padding: EdgeInsets.symmetric(horizontal: isWide ? 8 : 0),
          constraints: const BoxConstraints(minWidth: 28),
          decoration: BoxDecoration(
            color: isWide ? c.surfacePill : c.surfaceSoft,
            borderRadius: BorderRadius.circular(8),
            border: Border.all(
              color: isWide ? c.blue.withValues(alpha: 0.35) : c.border,
            ),
          ),
          alignment: Alignment.center,
          child: Row(
            mainAxisSize: MainAxisSize.min,
            children: [
              Icon(
                Icons.swap_horiz_rounded,
                size: 14,
                color: isWide ? c.blue : c.dim,
              ),
              if (isWide) ...[
                const SizedBox(width: 3),
                Text(
                  '宽屏',
                  style: TextStyle(
                    fontSize: 11,
                    fontWeight: FontWeight.w700,
                    color: c.blue,
                    height: 1.1,
                  ),
                ),
              ],
            ],
          ),
        ),
      ),
    );
  }
}

/// Sandboxed fullscreen Android WebView wrapper (live interactive mode).
class _FullscreenVisualWebView extends StatelessWidget {
  const _FullscreenVisualWebView({
    required this.html,
    required this.themeCss,
    required this.bgHex,
    required this.initialLayoutMode,
    required this.onPlatformViewCreated,
  });

  final String html;
  final String themeCss;
  final String bgHex;
  final String initialLayoutMode;
  final ValueChanged<int> onPlatformViewCreated;

  static const String _viewType = 'com.deskhub.mobile_hub/visual_webview';

  static final Set<Factory<OneSequenceGestureRecognizer>> _fullscreenGestures =
      <Factory<OneSequenceGestureRecognizer>>{
        Factory<EagerGestureRecognizer>(() => EagerGestureRecognizer()),
      };

  @override
  Widget build(BuildContext context) {
    return PlatformViewLink(
      viewType: _viewType,
      surfaceFactory: (context, controller) {
        return AndroidViewSurface(
          controller: controller as AndroidViewController,
          gestureRecognizers: _fullscreenGestures,
          hitTestBehavior: PlatformViewHitTestBehavior.opaque,
        );
      },
      onCreatePlatformView: (params) {
        final ctrl = PlatformViewsService.initSurfaceAndroidView(
          id: params.id,
          viewType: _viewType,
          layoutDirection: TextDirection.ltr,
          creationParams: <String, dynamic>{
            'html': html,
            'themeCss': themeCss,
            'bgHex': bgHex,
            'fullscreen': true,
            'layoutMode': initialLayoutMode,
          },
          creationParamsCodec: const StandardMessageCodec(),
          onFocus: () => params.onFocusChanged(true),
        );
        ctrl.addOnPlatformViewCreatedListener((id) {
          params.onPlatformViewCreated(id);
          onPlatformViewCreated(id);
        });
        ctrl.create();
        return ctrl;
      },
    );
  }
}

/// Pure-Flutter inline preview card rendered via offscreen WebView snapshots.
/// Eliminates Android PlatformView jitter and touch-stealing inside chat ListView,
/// supports silky 120fps horizontal scrolling for wide desktop pages, and opens
/// the full interactive WebView on tap.
class OrcaVisualCard extends StatefulWidget {
  const OrcaVisualCard({
    super.key,
    required this.controller,
    required this.sessionKey,
    required this.fileName,
    this.title,
  });

  final HubController controller;
  final String sessionKey;
  final String fileName;
  final String? title;

  @override
  State<OrcaVisualCard> createState() => _OrcaVisualCardState();
}

class _OrcaVisualCardState extends State<OrcaVisualCard> with AutomaticKeepAliveClientMixin {
  static const int _maxInlineSnapshotHeight = 360;

  AiSessionVisual? _visual;
  bool _loading = false;
  bool _failed = false;

  _VisualSnapshot? _snapshot;
  bool _snapLoading = false;
  bool _snapFailed = false;
  String? _requestedSnapKey;
  String _layoutMode = 'auto';

  final ScrollController _hScrollCtrl = ScrollController();
  final ValueNotifier<OrcaVisualLayoutState> _layoutNotifier =
      ValueNotifier<OrcaVisualLayoutState>(const OrcaVisualLayoutState());

  @override
  bool get wantKeepAlive => true;

  @override
  void initState() {
    super.initState();
    widget.controller.addListener(_onControllerChanged);
    _visual = widget.controller.getCachedAiSessionVisual(widget.sessionKey, widget.fileName);
    if (_visual == null) {
      _load();
    }
  }

  @override
  void dispose() {
    widget.controller.removeListener(_onControllerChanged);
    _hScrollCtrl.dispose();
    _layoutNotifier.dispose();
    super.dispose();
  }

  void _onControllerChanged() {
    if (_failed && !_loading && widget.controller.isConnected) {
      _load();
    }
  }

  Future<void> _load() async {
    setState(() {
      _loading = true;
      _failed = false;
    });
    final res = await widget.controller.fetchAiSessionVisual(widget.sessionKey, widget.fileName);
    if (!mounted) return;
    final ok = res != null && res.ok && res.html.isNotEmpty;
    setState(() {
      _visual = res;
      _loading = false;
      _failed = !ok;
    });
  }

  void _syncLayoutFromSnapshot(_VisualSnapshot snap) {
    final maxX = (snap.contentWidth - snap.viewportWidth).clamp(0, 4096);
    _layoutNotifier.value = OrcaVisualLayoutState(
      autoNeeded: snap.autoNeeded,
      isWide: snap.isWide,
      contentWidth: snap.contentWidth,
      viewportWidth: snap.viewportWidth,
      mode: snap.mode,
      scrollLeft: 0,
      maxScrollLeft: maxX,
    );
    if (_hScrollCtrl.hasClients && _hScrollCtrl.offset != 0) {
      _hScrollCtrl.jumpTo(0);
    }
  }

  void _ensureSnapshot({
    required String html,
    required String themeCss,
    required String bgHex,
    required int viewportWidth,
  }) {
    final snapKey =
        '${widget.sessionKey}|${widget.fileName}|${html.hashCode}|${themeCss.hashCode}|$viewportWidth|$_layoutMode';
    if (_requestedSnapKey == snapKey && (_snapLoading || _snapshot != null)) {
      return;
    }

    final cached = _VisualSnapshotCache.get(snapKey);
    if (cached != null) {
      _requestedSnapKey = snapKey;
      _snapshot = cached;
      _snapLoading = false;
      _snapFailed = false;
      WidgetsBinding.instance.addPostFrameCallback((_) {
        if (mounted) _syncLayoutFromSnapshot(cached);
      });
      return;
    }

    _requestedSnapKey = snapKey;
    WidgetsBinding.instance.addPostFrameCallback((_) {
      if (!mounted || _requestedSnapKey != snapKey) return;
      _requestSnapshot(
        snapKey: snapKey,
        html: html,
        themeCss: themeCss,
        bgHex: bgHex,
        viewportWidth: viewportWidth,
      );
    });
  }

  Future<void> _requestSnapshot({
    required String snapKey,
    required String html,
    required String themeCss,
    required String bgHex,
    required int viewportWidth,
  }) async {
    setState(() {
      _snapLoading = true;
      _snapFailed = false;
    });
    try {
      final raw = await _snapshotChannel.invokeMethod<dynamic>('renderSnapshot', <String, dynamic>{
        'html': html,
        'themeCss': themeCss,
        'bgHex': bgHex,
        'viewportWidth': viewportWidth,
        'maxHeight': _maxInlineSnapshotHeight,
        'layoutMode': _layoutMode,
      });
      if (!mounted || _requestedSnapKey != snapKey) return;
      if (raw is Map && raw['ok'] == true && raw['png'] is Uint8List) {
        final png = raw['png'] as Uint8List;
        final cw = (raw['contentWidth'] as num?)?.round() ?? viewportWidth;
        final ch = (raw['contentHeight'] as num?)?.round() ?? 260;
        final fh = (raw['fullHeight'] as num?)?.round() ?? ch;
        final vw = (raw['viewportWidth'] as num?)?.round() ?? viewportWidth;
        final snap = _VisualSnapshot(
          pngBytes: png,
          autoNeeded: raw['autoNeeded'] == true,
          isWide: raw['isWide'] == true && cw > vw + 6,
          contentWidth: cw,
          contentHeight: ch,
          fullHeight: fh,
          viewportWidth: vw,
          mode: (raw['mode'] as String?) ?? _layoutMode,
        );
        _VisualSnapshotCache.put(snapKey, snap);
        _syncLayoutFromSnapshot(snap);
        setState(() {
          _snapshot = snap;
          _snapLoading = false;
          _snapFailed = false;
        });
      } else {
        setState(() {
          _snapLoading = false;
          _snapFailed = true;
        });
      }
    } catch (_) {
      if (!mounted || _requestedSnapKey != snapKey) return;
      setState(() {
        _snapLoading = false;
        _snapFailed = true;
      });
    }
  }

  void _toggleLayoutMode() {
    NativeBridge.haptic(MicroHaptic.tap);
    final cur = _layoutNotifier.value;
    final nextMode = cur.isWide ? 'fit' : 'wide';
    setState(() {
      _layoutMode = nextMode;
      _requestedSnapKey = null;
    });
  }

  String get _displayTitle {
    final t = widget.title?.trim();
    if (t != null && t.isNotEmpty) return t;
    final normalized = widget.fileName.replaceAll('\\', '/');
    final idx = normalized.lastIndexOf('/');
    return idx >= 0 && idx + 1 < normalized.length ? normalized.substring(idx + 1) : widget.fileName;
  }

  void _openFullscreen(String html) {
    openOrcaVisualFullscreen(
      context,
      title: _displayTitle,
      html: html,
      initialLayoutMode: _layoutMode,
    );
  }

  @override
  Widget build(BuildContext context) {
    super.build(context);
    final c = context.hubColors;
    final title = _displayTitle;
    final html = _visual?.html ?? '';
    final themeCss = _buildOrcaThemeCss(context, c);
    final bgHex = _hexColor(c.surfaceSoft);
    final isAndroidRuntime = !kIsWeb && defaultTargetPlatform == TargetPlatform.android;

    return Container(
      decoration: BoxDecoration(
        color: c.surfaceSoft,
        borderRadius: BorderRadius.circular(12),
        border: Border.all(color: c.border),
      ),
      clipBehavior: Clip.antiAlias,
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.stretch,
        children: [
          Container(
            padding: const EdgeInsets.fromLTRB(11, 7, 6, 7),
            decoration: BoxDecoration(
              color: c.surface,
              border: Border(bottom: BorderSide(color: c.borderSoft)),
            ),
            child: Row(
              children: [
                Icon(Icons.auto_awesome_rounded, size: 14, color: c.blue),
                const SizedBox(width: 6),
                Expanded(
                  child: Text(
                    title,
                    maxLines: 1,
                    overflow: TextOverflow.ellipsis,
                    style: TextStyle(fontSize: 12, fontWeight: FontWeight.w700, color: c.text),
                  ),
                ),
                if (html.isNotEmpty && isAndroidRuntime) ...[
                  ValueListenableBuilder<OrcaVisualLayoutState>(
                    valueListenable: _layoutNotifier,
                    builder: (_, layout, _) => _LayoutToggleButton(
                      isWide: layout.isWide,
                      onTap: _toggleLayoutMode,
                    ),
                  ),
                  const SizedBox(width: 6),
                ],
                if (html.isNotEmpty)
                  InkWell(
                    borderRadius: BorderRadius.circular(8),
                    onTap: () => _openFullscreen(html),
                    child: Container(
                      width: 28,
                      height: 28,
                      decoration: BoxDecoration(
                        color: c.surfaceSoft,
                        borderRadius: BorderRadius.circular(8),
                        border: Border.all(color: c.border),
                      ),
                      alignment: Alignment.center,
                      child: Icon(Icons.open_in_full_rounded, size: 14, color: c.dim),
                    ),
                  ),
              ],
            ),
          ),
          if (_loading && html.isEmpty)
            SizedBox(
              height: 110,
              child: Center(
                child: Row(
                  mainAxisSize: MainAxisSize.min,
                  children: [
                    SizedBox(
                      width: 15,
                      height: 15,
                      child: CircularProgressIndicator(strokeWidth: 2, color: c.blue),
                    ),
                    const SizedBox(width: 8),
                    Text('正在加载交互预览…', style: TextStyle(fontSize: 12, color: c.dim)),
                  ],
                ),
              ),
            )
          else if (html.isEmpty)
            InkWell(
              onTap: _load,
              child: Padding(
                padding: const EdgeInsets.symmetric(horizontal: 14, vertical: 20),
                child: Row(
                  mainAxisAlignment: MainAxisAlignment.center,
                  children: [
                    Icon(Icons.refresh_rounded, size: 16, color: c.dim),
                    const SizedBox(width: 6),
                    Flexible(
                      child: Text(
                        _visual?.error.isNotEmpty == true ? _visual!.error : '交互预览暂不可用，点击重试',
                        maxLines: 2,
                        overflow: TextOverflow.ellipsis,
                        style: TextStyle(fontSize: 12, color: c.dim),
                      ),
                    ),
                  ],
                ),
              ),
            )
          else if (!isAndroidRuntime)
            Padding(
              padding: const EdgeInsets.all(14),
              child: Text(
                'HTML 交互预览（${widget.fileName}）',
                style: TextStyle(fontSize: 12, color: c.dim),
              ),
            )
          else
            LayoutBuilder(
              builder: (context, constraints) {
                final cardW = constraints.maxWidth.isFinite && constraints.maxWidth > 0
                    ? constraints.maxWidth.round().clamp(220, 1080)
                    : 340;
                _ensureSnapshot(
                  html: html,
                  themeCss: themeCss,
                  bgHex: bgHex,
                  viewportWidth: cardW,
                );

                final snap = _snapshot;
                if (snap == null && _snapFailed) {
                  return InkWell(
                    onTap: () => _openFullscreen(html),
                    child: Padding(
                      padding: const EdgeInsets.symmetric(horizontal: 14, vertical: 22),
                      child: Row(
                        mainAxisAlignment: MainAxisAlignment.center,
                        children: [
                          Icon(Icons.open_in_full_rounded, size: 15, color: c.blue),
                          const SizedBox(width: 6),
                          Text(
                            '点击全屏交互预览',
                            style: TextStyle(fontSize: 12, fontWeight: FontWeight.w600, color: c.blue),
                          ),
                        ],
                      ),
                    ),
                  );
                }
                if (snap == null) {
                  return SizedBox(
                    height: 160,
                    child: Center(
                      child: Row(
                        mainAxisSize: MainAxisSize.min,
                        children: [
                          SizedBox(
                            width: 15,
                            height: 15,
                            child: CircularProgressIndicator(strokeWidth: 2, color: c.blue),
                          ),
                          const SizedBox(width: 8),
                          Text('正在渲染预览图…', style: TextStyle(fontSize: 12, color: c.dim)),
                        ],
                      ),
                    ),
                  );
                }

                final displayH = snap.contentHeight.toDouble().clamp(140.0, _maxInlineSnapshotHeight.toDouble());
                final canScrollX = snap.isWide && snap.contentWidth > cardW + 6;
                final hasMoreBelow = snap.fullHeight > snap.contentHeight + 16;

                final imageWidget = Image.memory(
                  snap.pngBytes,
                  width: canScrollX ? snap.contentWidth.toDouble() : cardW.toDouble(),
                  height: displayH,
                  fit: BoxFit.fill,
                  gaplessPlayback: true,
                  filterQuality: FilterQuality.medium,
                );

                final previewBody = canScrollX
                    ? Scrollbar(
                        controller: _hScrollCtrl,
                        thumbVisibility: false,
                        thickness: 3,
                        radius: const Radius.circular(999),
                        child: SingleChildScrollView(
                          controller: _hScrollCtrl,
                          scrollDirection: Axis.horizontal,
                          physics: const ClampingScrollPhysics(),
                          child: GestureDetector(
                            behavior: HitTestBehavior.opaque,
                            onTap: () => _openFullscreen(html),
                            child: imageWidget,
                          ),
                        ),
                      )
                    : GestureDetector(
                        behavior: HitTestBehavior.opaque,
                        onTap: () => _openFullscreen(html),
                        child: imageWidget,
                      );

                return SizedBox(
                  height: displayH,
                  child: Stack(
                    children: [
                      Positioned.fill(child: previewBody),
                      if (hasMoreBelow)
                        Positioned(
                          left: 0,
                          right: 0,
                          bottom: 0,
                          height: 38,
                          child: IgnorePointer(
                            child: DecoratedBox(
                              decoration: BoxDecoration(
                                gradient: LinearGradient(
                                  begin: Alignment.topCenter,
                                  end: Alignment.bottomCenter,
                                  colors: [
                                    c.surfaceSoft.withValues(alpha: 0.0),
                                    c.surfaceSoft.withValues(alpha: 0.88),
                                  ],
                                ),
                              ),
                            ),
                          ),
                        ),
                      Positioned(
                        right: 8,
                        bottom: 8,
                        child: IgnorePointer(
                          child: Container(
                            padding: const EdgeInsets.symmetric(horizontal: 8, vertical: 3.5),
                            decoration: BoxDecoration(
                              color: c.surface.withValues(alpha: 0.92),
                              borderRadius: BorderRadius.circular(999),
                              border: Border.all(color: c.border),
                              boxShadow: [
                                BoxShadow(
                                  color: Colors.black.withValues(alpha: 0.06),
                                  blurRadius: 6,
                                  offset: const Offset(0, 2),
                                ),
                              ],
                            ),
                            child: Row(
                              mainAxisSize: MainAxisSize.min,
                              children: [
                                Icon(Icons.touch_app_rounded, size: 11.5, color: c.blue),
                                const SizedBox(width: 4),
                                Text(
                                  hasMoreBelow ? '点击全屏交互 · 完整内容' : '点击全屏交互',
                                  style: TextStyle(
                                    fontSize: 10.5,
                                    fontWeight: FontWeight.w700,
                                    color: c.blue,
                                  ),
                                ),
                              ],
                            ),
                          ),
                        ),
                      ),
                      if (_snapLoading)
                        Positioned(
                          left: 8,
                          top: 8,
                          child: Container(
                            padding: const EdgeInsets.symmetric(horizontal: 7, vertical: 4),
                            decoration: BoxDecoration(
                              color: c.surface.withValues(alpha: 0.9),
                              borderRadius: BorderRadius.circular(999),
                              border: Border.all(color: c.border),
                            ),
                            child: Row(
                              mainAxisSize: MainAxisSize.min,
                              children: [
                                SizedBox(
                                  width: 10,
                                  height: 10,
                                  child: CircularProgressIndicator(strokeWidth: 1.8, color: c.blue),
                                ),
                                const SizedBox(width: 5),
                                Text('切换中…', style: TextStyle(fontSize: 10, color: c.dim)),
                              ],
                            ),
                          ),
                        ),
                    ],
                  ),
                );
              },
            ),
        ],
      ),
    );
  }
}

/// Opens an interactive fullscreen sandboxed HTML preview page inside MobileHub.
void openOrcaVisualFullscreen(
  BuildContext context, {
  required String title,
  required String html,
  String initialLayoutMode = 'auto',
}) {
  NativeBridge.haptic(MicroHaptic.tap);
  Navigator.of(context).push(
    MaterialPageRoute<void>(
      fullscreenDialog: true,
      builder: (_) => _OrcaVisualFullscreenPage(
        title: title,
        html: html,
        initialLayoutMode: initialLayoutMode,
      ),
    ),
  );
}

class _OrcaVisualFullscreenPage extends StatefulWidget {
  const _OrcaVisualFullscreenPage({
    required this.title,
    required this.html,
    this.initialLayoutMode = 'auto',
  });

  final String title;
  final String html;
  final String initialLayoutMode;

  @override
  State<_OrcaVisualFullscreenPage> createState() => _OrcaVisualFullscreenPageState();
}

class _OrcaVisualFullscreenPageState extends State<_OrcaVisualFullscreenPage> {
  MethodChannel? _viewChannel;
  String? _lastThemeCss;
  late String _layoutMode = widget.initialLayoutMode;
  final ValueNotifier<OrcaVisualLayoutState> _layoutNotifier =
      ValueNotifier<OrcaVisualLayoutState>(const OrcaVisualLayoutState());

  @override
  void dispose() {
    _viewChannel?.setMethodCallHandler(null);
    _layoutNotifier.dispose();
    super.dispose();
  }

  void _toggleLayoutMode() {
    NativeBridge.haptic(MicroHaptic.tap);
    final cur = _layoutNotifier.value;
    final nextMode = cur.isWide ? 'fit' : 'wide';
    _layoutMode = nextMode;
    _layoutNotifier.value = cur.copyWith(mode: nextMode, isWide: nextMode == 'wide');
    _viewChannel?.invokeMethod<void>('setLayoutMode', {'mode': nextMode});
  }

  @override
  Widget build(BuildContext context) {
    final c = context.hubColors;
    final themeCss = _buildOrcaThemeCss(context, c);
    final bgHex = _hexColor(c.surface);
    if (_viewChannel != null && _lastThemeCss != null && _lastThemeCss != themeCss) {
      _lastThemeCss = themeCss;
      _viewChannel!.invokeMethod<void>('updateTheme', {'themeCss': themeCss, 'bgHex': bgHex});
    } else {
      _lastThemeCss = themeCss;
    }

    return Scaffold(
      backgroundColor: c.surface,
      appBar: AppBar(
        backgroundColor: c.surface,
        surfaceTintColor: Colors.transparent,
        elevation: 0,
        leading: IconButton(
          icon: Icon(Icons.close_rounded, color: c.text),
          onPressed: () => Navigator.of(context).pop(),
        ),
        title: Text(
          widget.title,
          maxLines: 1,
          overflow: TextOverflow.ellipsis,
          style: TextStyle(fontSize: 15, fontWeight: FontWeight.w700, color: c.text),
        ),
        actions: [
          Padding(
            padding: const EdgeInsets.only(right: 12),
            child: Center(
              child: ValueListenableBuilder<OrcaVisualLayoutState>(
                valueListenable: _layoutNotifier,
                builder: (_, layout, _) => _LayoutToggleButton(
                  isWide: layout.isWide,
                  onTap: _toggleLayoutMode,
                ),
              ),
            ),
          ),
        ],
        bottom: PreferredSize(
          preferredSize: const Size.fromHeight(1),
          child: Divider(height: 1, color: c.borderSoft),
        ),
      ),
      body: SafeArea(
        top: false,
        child: _FullscreenVisualWebView(
          html: widget.html,
          themeCss: themeCss,
          bgHex: bgHex,
          initialLayoutMode: _layoutMode,
          onPlatformViewCreated: (id) {
            final ch = MethodChannel('com.deskhub.mobile_hub/visual_webview_$id');
            _viewChannel = ch;
            ch.setMethodCallHandler((call) async {
              if (!mounted) return;
              if (call.method == 'onLayoutChanged') {
                final raw = call.arguments;
                if (raw is Map) {
                  _layoutNotifier.value = OrcaVisualLayoutState.fromMap(raw, _layoutNotifier.value);
                }
              }
            });
          },
        ),
      ),
    );
  }
}
