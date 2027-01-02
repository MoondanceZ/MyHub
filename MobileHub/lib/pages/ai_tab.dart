import 'dart:async';
import 'dart:io';

import 'package:file_picker/file_picker.dart';
import 'package:flutter/foundation.dart';
import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import 'package:image_picker/image_picker.dart';

import '../models/hub_models.dart';
import '../services/hub_controller.dart';
import '../services/native_bridge.dart';
import '../theme/app_theme.dart';
import '../widgets/app_toast.dart';
import '../widgets/hub_image_gallery.dart';
import '../widgets/keyboard_inset_spacer.dart';
import '../widgets/mini_markdown.dart';
import '../widgets/orca_completion_panel.dart';
import '../widgets/orca_prompt_card.dart';
import '../widgets/orca_queued_tray.dart';
import '../widgets/orca_visual_card.dart';
import '../widgets/provider_icon.dart';
import 'remote_desktop_page.dart';

final RegExp _codexHeartbeatBlockRe = RegExp(
  r'<heartbeat\b[^>]*>([\s\S]*?)</heartbeat>',
  caseSensitive: false,
);
final RegExp _codexHeartbeatDecisionRe = RegExp(
  r'<decision\b[^>]*>([\s\S]*?)</decision>',
  caseSensitive: false,
);
final RegExp _codexHeartbeatMessageRe = RegExp(
  r'<message\b[^>]*>([\s\S]*?)</message>',
  caseSensitive: false,
);

String _unescapeXmlEntities(String raw) {
  if (!raw.contains('&')) return raw;
  return raw
      .replaceAll('&lt;', '<')
      .replaceAll('&gt;', '>')
      .replaceAll('&quot;', '"')
      .replaceAll('&apos;', "'")
      .replaceAll('&amp;', '&');
}

/// Parses Codex `<heartbeat>` automation XML replies (and DeskHub's normalized
/// `AI 回复 · 定时巡检` / `AI 回复 · 静默巡检` titles) into a clean display body and badge.
@visibleForTesting
({String badge, bool silentHeartbeat, String body}) formatCodexHeartbeatDisplay(
  String title,
  String detail,
) {
  var badge = title.replaceAll('AI 回复', '').replaceAll('·', '').trim();
  var silent = badge == '静默巡检' || badge == '定时静默巡检';
  if (badge == '定时静默巡检') badge = '静默巡检';
  var body = detail;

  if (detail.toLowerCase().contains('<heartbeat')) {
    final m = _codexHeartbeatBlockRe.firstMatch(detail);
    if (m != null) {
      final inner = m.group(1) ?? '';
      final decM = _codexHeartbeatDecisionRe.firstMatch(inner);
      final msgM = _codexHeartbeatMessageRe.firstMatch(inner);
      if (decM != null || msgM != null) {
        final decision = (decM?.group(1) ?? 'NOTIFY').trim().toUpperCase();
        final hbMsg = _unescapeXmlEntities(msgM?.group(1) ?? '').trim();
        final outer = detail.replaceAll(_codexHeartbeatBlockRe, '').trim();
        if (outer.isNotEmpty && hbMsg.isNotEmpty) {
          if (outer.contains(hbMsg)) {
            body = outer;
          } else if (hbMsg.contains(outer)) {
            body = hbMsg;
          } else {
            body = '$outer\n\n$hbMsg';
          }
        } else {
          body = hbMsg.isNotEmpty ? hbMsg : outer;
        }
        silent = decision == 'DONT_NOTIFY';
        badge = silent ? '静默巡检' : '定时巡检';
      }
    }
  }

  return (badge: badge, silentHeartbeat: silent, body: body);
}

(Color, Color) _sessionStateColors(MobileHubColors c, AiSessionRow s) {
  if (s.isWaiting) return (c.amberSoft, c.amber);
  if (s.isRunning) return (c.mintSoft, c.mint);
  if (s.state == '已完成' || s.state == '本轮结束') return (c.surfacePill, c.blue);
  if (s.state == '失败') return (c.dangerSoft, c.danger);
  return (c.surfaceSoft, c.dim);
}

class AiTab extends StatefulWidget {
  const AiTab({super.key, required this.controller});
  final HubController controller;

  @override
  State<AiTab> createState() => _AiTabState();
}

class _AiTabState extends State<AiTab> {
  String _selectedSource = '全部';
  final TextEditingController _searchCtrl = TextEditingController();
  String _searchQuery = '';
  bool _onlyActive = false;

  static const _sources = ['全部', 'Orca', 'Codex', 'Antigravity', 'WorkBuddy', 'DeepSeek Harness'];

  @override
  void dispose() {
    _searchCtrl.dispose();
    super.dispose();
  }

  void _openNewSessionSheet() {
    if (!widget.controller.isConnected) {
      AppToast.show('请先连接电脑 DeskHub', kind: AppToastKind.error);
      return;
    }
    NativeBridge.haptic(MicroHaptic.tap);
    NativeBridge.beginModalOverlay();
    showModalBottomSheet<void>(
      context: context,
      isScrollControlled: true,
      useSafeArea: false,
      backgroundColor: Colors.transparent,
      builder: (_) => _NewAiSessionSheet(
        controller: widget.controller,
        onLaunched: (sessionKey) {
          if (sessionKey.isEmpty || !mounted) return;
          Future<void>.delayed(const Duration(milliseconds: 900), () {
            if (!mounted) return;
            for (final r in widget.controller.aiRows) {
              if (r.key == sessionKey) {
                _openSessionActivity(r);
                return;
              }
            }
          });
        },
      ),
    ).whenComplete(NativeBridge.endModalOverlay);
  }

  void _openSessionActivity(AiSessionRow session) {
    if (session.key.isEmpty) {
      AppToast.show('请先升级电脑端 DeskHub 以查看实时命令流');
      return;
    }
    NativeBridge.haptic(MicroHaptic.tap);
    NativeBridge.beginModalOverlay();
    showModalBottomSheet<void>(
      context: context,
      isScrollControlled: true,
      useSafeArea: false,
      backgroundColor: Colors.transparent,
      builder: (_) => _AiSessionActivitySheet(
        controller: widget.controller,
        initialSession: session,
      ),
    ).whenComplete(NativeBridge.endModalOverlay);
  }

  @override
  Widget build(BuildContext context) {
    final c = context.hubColors;
    return AnimatedBuilder(
      animation: widget.controller,
      builder: (context, _) {
        final quota = widget.controller.aiQuota;
        final allRows = widget.controller.aiRows;
        final waiting = allRows.where((r) => r.isWaiting).toList();
        final q = _searchQuery.trim().toLowerCase();
        final filtered = allRows.where((r) {
          if (_selectedSource != '全部' && r.source != _selectedSource) return false;
          if (_onlyActive && !r.isRunning && !r.isWaiting) return false;
          if (q.isNotEmpty) {
            final match = r.title.toLowerCase().contains(q) ||
                r.label.toLowerCase().contains(q) ||
                r.project.toLowerCase().contains(q) ||
                r.model.toLowerCase().contains(q) ||
                r.activity.toLowerCase().contains(q);
            if (!match) return false;
          }
          return true;
        }).toList();

        return Column(
          children: [
            // Fixed Top Header: Quota Cards + Search/Actions + Source Filter Chips
            Padding(
              padding: const EdgeInsets.fromLTRB(14, 12, 14, 8),
              child: Column(
                crossAxisAlignment: CrossAxisAlignment.stretch,
                children: [
                  // Quota Cards
                  Row(
                    children: [
                      Expanded(
                        child: _QuotaCard(
                          source: 'Codex',
                          title: 'Codex 剩余额度',
                          primary: quota.codex5h,
                          secondary: quota.codexWeek,
                          accent: c.blue,
                        ),
                      ),
                      const SizedBox(width: 10),
                      Expanded(
                        child: _QuotaCard(
                          source: 'Antigravity',
                          title: 'Antigravity Gemini',
                          primary: quota.gemini5h,
                          secondary: quota.geminiWeek,
                          accent: c.mint,
                        ),
                      ),
                    ],
                  ),
                  const SizedBox(height: 10),

                  // Search + Active Filter + New Session Action Bar
                  Row(
                    crossAxisAlignment: CrossAxisAlignment.center,
                    children: [
                      Expanded(
                        child: Container(
                          height: 36,
                          decoration: BoxDecoration(
                            color: c.surface,
                            borderRadius: BorderRadius.circular(10),
                            border: Border.all(color: c.border),
                          ),
                          padding: const EdgeInsets.symmetric(horizontal: 9),
                          child: Row(
                            children: [
                              Icon(Icons.search_rounded, size: 17, color: c.dim),
                              const SizedBox(width: 6),
                              Expanded(
                                child: TextField(
                                  controller: _searchCtrl,
                                  style: TextStyle(fontSize: 12.5, color: c.text),
                                  decoration: InputDecoration(
                                    isDense: true,
                                    border: InputBorder.none,
                                    hintText: '搜索会话、项目或模型…',
                                    hintStyle: TextStyle(fontSize: 12, color: c.dim.withValues(alpha: 0.72)),
                                    contentPadding: EdgeInsets.zero,
                                  ),
                                  onChanged: (v) => setState(() => _searchQuery = v),
                                ),
                              ),
                              if (_searchQuery.isNotEmpty)
                                GestureDetector(
                                  onTap: () {
                                    _searchCtrl.clear();
                                    setState(() => _searchQuery = '');
                                  },
                                  child: Padding(
                                    padding: const EdgeInsets.only(left: 4),
                                    child: Icon(Icons.close_rounded, size: 16, color: c.dim),
                                  ),
                                ),
                            ],
                          ),
                        ),
                      ),
                      const SizedBox(width: 7),
                      InkWell(
                        borderRadius: BorderRadius.circular(10),
                        onTap: () {
                          NativeBridge.haptic(MicroHaptic.tap);
                          setState(() => _onlyActive = !_onlyActive);
                        },
                        child: AnimatedContainer(
                          duration: const Duration(milliseconds: 140),
                          height: 36,
                          padding: const EdgeInsets.symmetric(horizontal: 10),
                          decoration: BoxDecoration(
                            color: _onlyActive ? c.mintSoft : c.surface,
                            borderRadius: BorderRadius.circular(10),
                            border: Border.all(color: _onlyActive ? c.mint : c.border),
                          ),
                          child: Row(
                            mainAxisSize: MainAxisSize.min,
                            children: [
                              Container(
                                width: 6,
                                height: 6,
                                decoration: BoxDecoration(
                                  shape: BoxShape.circle,
                                  color: _onlyActive ? c.mint : c.dim.withValues(alpha: 0.65),
                                ),
                              ),
                              const SizedBox(width: 5),
                              Text(
                                '活跃',
                                style: TextStyle(
                                  fontSize: 12,
                                  fontWeight: FontWeight.w700,
                                  color: _onlyActive ? c.mint : c.dim,
                                ),
                              ),
                            ],
                          ),
                        ),
                      ),
                      const SizedBox(width: 7),
                      SizedBox(
                        height: 36,
                        child: Center(
                          child: InkWell(
                            borderRadius: BorderRadius.circular(9.5),
                            onTap: _openNewSessionSheet,
                            child: Container(
                              height: 34,
                              padding: const EdgeInsets.symmetric(horizontal: 11),
                              decoration: BoxDecoration(
                                color: c.blue,
                                borderRadius: BorderRadius.circular(9.5),
                              ),
                              child: const Row(
                                mainAxisSize: MainAxisSize.min,
                                children: [
                                  Icon(Icons.add_rounded, size: 15, color: Colors.white),
                                  SizedBox(width: 2),
                                  Text(
                                    '新建',
                                    style: TextStyle(
                                      fontSize: 12,
                                      fontWeight: FontWeight.w800,
                                      color: Colors.white,
                                    ),
                                  ),
                                ],
                              ),
                            ),
                          ),
                        ),
                      ),
                    ],
                  ),
                  const SizedBox(height: 10),

                  // Source Filter Chips
                  SingleChildScrollView(
                    scrollDirection: Axis.horizontal,
                    child: Row(
                      children: _sources.map((src) {
                        final count = src == '全部'
                            ? allRows.length
                            : allRows.where((r) => r.source == src).length;
                        final display = src == 'DeepSeek Harness' ? 'DeepSeek' : src;
                        final active = _selectedSource == src;
                        return Padding(
                          padding: const EdgeInsets.only(right: 7),
                          child: ChoiceChip(
                            avatar: src == '全部'
                                ? null
                                : ProviderIcon(source: src, size: 18, framed: false),
                            label: Text('$display ($count)', style: const TextStyle(fontSize: 12)),
                            selected: active,
                            showCheckmark: false,
                            selectedColor: c.blue,
                            labelStyle: TextStyle(
                              color: active ? Colors.white : c.text,
                              fontWeight: FontWeight.w600,
                            ),
                            backgroundColor: c.surface,
                            side: BorderSide(color: active ? c.blue : c.border),
                            onSelected: (_) => setState(() => _selectedSource = src),
                          ),
                        );
                      }).toList(),
                    ),
                  ),
                ],
              ),
            ),

            // Independently Scrollable Session Area
            Expanded(
              child: ListView(
                keyboardDismissBehavior: ScrollViewKeyboardDismissBehavior.onDrag,
                padding: const EdgeInsets.fromLTRB(14, 2, 14, 24),
                children: [
                  // Waiting attention banner
                  if (waiting.isNotEmpty) ...[
                    Container(
                      padding: const EdgeInsets.all(13),
                      decoration: BoxDecoration(
                        color: c.amberSoft,
                        borderRadius: BorderRadius.circular(14),
                        border: Border.all(color: c.amber),
                      ),
                      child: Column(
                        crossAxisAlignment: CrossAxisAlignment.start,
                        children: [
                          Row(
                            children: [
                              Icon(Icons.priority_high_rounded, size: 17, color: c.amber),
                              const SizedBox(width: 4),
                              Text(
                                '等待你确认 (${waiting.length})',
                                style: TextStyle(fontSize: 13, fontWeight: FontWeight.w800, color: c.amber),
                              ),
                              const Spacer(),
                              Text(waiting.first.label, style: TextStyle(fontSize: 11.5, color: c.dim)),
                            ],
                          ),
                          const SizedBox(height: 5),
                          ...waiting.take(3).map((w) => InkWell(
                                borderRadius: BorderRadius.circular(8),
                                onTap: () => _openSessionActivity(w),
                                child: Padding(
                                  padding: const EdgeInsets.symmetric(vertical: 3),
                                  child: Row(
                                    children: [
                                      Expanded(
                                        child: Text(
                                          '• ${w.title}${w.questions > 0 ? '（${w.questions} 个问题）' : ''}',
                                          maxLines: 1,
                                          overflow: TextOverflow.ellipsis,
                                          style: TextStyle(fontSize: 12.5, fontWeight: FontWeight.w700, color: c.text),
                                        ),
                                      ),
                                      Icon(Icons.chevron_right_rounded, size: 16, color: c.amber),
                                    ],
                                  ),
                                ),
                              )),
                        ],
                      ),
                    ),
                    const SizedBox(height: 12),
                  ],

                  // Session List
            Card(
              child: Padding(
                padding: const EdgeInsets.all(14),
                child: filtered.isEmpty
                    ? Padding(
                        padding: const EdgeInsets.symmetric(vertical: 28),
                        child: Center(
                          child: (allRows.isEmpty &&
                                  (widget.controller.connState == HubConnectionState.connecting ||
                                      widget.controller.isAutoReconnecting ||
                                      (widget.controller.isConnected && !widget.controller.aiSessionsSynced)))
                              ? Column(
                                  mainAxisSize: MainAxisSize.min,
                                  children: [
                                    SizedBox(
                                      width: 22,
                                      height: 22,
                                      child: CircularProgressIndicator(strokeWidth: 2.2, color: c.blue),
                                    ),
                                    const SizedBox(height: 10),
                                    Text(
                                      widget.controller.isConnected
                                          ? '正在加载 AI 会话列表…'
                                          : '正在连接电脑并同步 AI 会话…',
                                      style: TextStyle(fontSize: 12.5, color: c.dim),
                                    ),
                                  ],
                                )
                              : Text(
                                  widget.controller.isConnected
                                      ? '当前筛选下暂无 AI 会话记录'
                                      : '连接电脑 DeskHub 后将自动同步 AI 会话与额度',
                                  style: TextStyle(fontSize: 12.5, color: c.dim),
                                ),
                        ),
                      )
                    : Column(
                        children: filtered.asMap().entries.map((entry) {
                          final idx = entry.key;
                          final s = entry.value;
                          final (badgeBg, badgeFg) = _sessionStateColors(c, s);
                          return InkWell(
                            borderRadius: BorderRadius.circular(10),
                            onTap: () => _openSessionActivity(s),
                            child: Container(
                              padding: const EdgeInsets.symmetric(vertical: 10),
                              decoration: idx == 0
                                  ? null
                                  : BoxDecoration(border: Border(top: BorderSide(color: c.borderSoft))),
                              child: Row(
                                children: [
                                  ProviderIcon(
                                    source: s.source,
                                    label: s.label,
                                    size: 38,
                                  ),
                                  const SizedBox(width: 11),
                                  Expanded(
                                    child: Column(
                                      crossAxisAlignment: CrossAxisAlignment.start,
                                      children: [
                                        Text(
                                          s.title,
                                          maxLines: 1,
                                          overflow: TextOverflow.ellipsis,
                                          style: TextStyle(fontSize: 13, fontWeight: FontWeight.w700, color: c.text),
                                        ),
                                        if (s.activity.isNotEmpty) ...[
                                          const SizedBox(height: 2),
                                          Text(
                                            s.activity,
                                            maxLines: 1,
                                            overflow: TextOverflow.ellipsis,
                                            style: TextStyle(
                                              fontSize: 11.5,
                                              fontWeight: FontWeight.w600,
                                              color: s.isWaiting ? c.amber : c.blue,
                                            ),
                                          ),
                                        ],
                                        Text(
                                          '${s.label} · ${s.clock}',
                                          style: TextStyle(fontSize: 11, color: c.dim),
                                        ),
                                        if (s.project.isNotEmpty || s.model.isNotEmpty) ...[
                                          const SizedBox(height: 4),
                                          Wrap(
                                            spacing: 5,
                                            runSpacing: 4,
                                            children: [
                                              if (s.project.isNotEmpty)
                                                _SessionMetaBadge(
                                                  icon: Icons.folder_outlined,
                                                  text: s.project,
                                                  bg: c.surfaceSoft,
                                                  border: c.borderSoft,
                                                  fg: c.dim,
                                                ),
                                              if (s.model.isNotEmpty)
                                                _SessionMetaBadge(
                                                  icon: Icons.auto_awesome_rounded,
                                                  text: s.model,
                                                  bg: c.purpleSoft,
                                                  border: c.purple.withValues(alpha: 0.28),
                                                  fg: c.purple,
                                                ),
                                            ],
                                          ),
                                        ],
                                      ],
                                    ),
                                  ),
                                  const SizedBox(width: 8),
                                  Container(
                                    padding: const EdgeInsets.symmetric(horizontal: 8, vertical: 3),
                                    decoration: BoxDecoration(
                                      color: badgeBg,
                                      borderRadius: BorderRadius.circular(999),
                                    ),
                                    child: Text(
                                      s.state,
                                      style: TextStyle(fontSize: 11, fontWeight: FontWeight.w700, color: badgeFg),
                                    ),
                                  ),
                                ],
                              ),
                            ),
                          );
                        }).toList(),
                      ),
              ),
            ),
            const SizedBox(height: 12),

            // Bottom Notification Preference Card
            Card(
              child: Padding(
                padding: const EdgeInsets.symmetric(horizontal: 14, vertical: 10),
                child: Row(
                  children: [
                    Expanded(
                      child: Column(
                        crossAxisAlignment: CrossAxisAlignment.start,
                        children: [
                          Text('AI 会话通知提醒', style: TextStyle(fontSize: 13, fontWeight: FontWeight.w700, color: c.text)),
                          Text('电脑端 AI 任务完成或待确认时推送通知并震动', style: TextStyle(fontSize: 11, color: c.dim)),
                        ],
                      ),
                    ),
                    Switch.adaptive(
                      value: widget.controller.aiNotify,
                      activeTrackColor: c.blue,
                      onChanged: widget.controller.setAiNotify,
                    ),
                  ],
                ),
              ),
            ),
                ],
              ),
            ),
          ],
        );
      },
    );
  }
}

class _QuotaCard extends StatelessWidget {
  const _QuotaCard({
    required this.source,
    required this.title,
    required this.primary,
    required this.secondary,
    required this.accent,
  });

  final String source;
  final String title;
  final int? primary;
  final int? secondary;
  final Color accent;

  @override
  Widget build(BuildContext context) {
    final c = context.hubColors;
    final val = primary ?? secondary;
    final low = val != null && val <= 10;
    final color = low ? c.amber : accent;

    return Card(
      child: Padding(
        padding: const EdgeInsets.all(12),
        child: Column(
          crossAxisAlignment: CrossAxisAlignment.start,
          children: [
            Row(
              children: [
                ProviderIcon(source: source, size: 18, framed: false),
                const SizedBox(width: 6),
                Expanded(
                  child: Text(
                    title,
                    maxLines: 1,
                    overflow: TextOverflow.ellipsis,
                    style: TextStyle(fontSize: 11.5, color: c.dim, fontWeight: FontWeight.w600),
                  ),
                ),
              ],
            ),
            const SizedBox(height: 4),
            Text(
              val == null ? '—' : '$val%',
              style: TextStyle(fontSize: 22, fontWeight: FontWeight.w800, color: color, height: 1.1),
            ),
            const SizedBox(height: 3),
            Text(
              primary != null && secondary != null
                  ? '5h $primary% · 周余 $secondary%'
                  : low
                      ? '低额度预警'
                      : '实时同步自 DeskHub',
              style: TextStyle(fontSize: 11, color: low ? c.amber : c.dim),
            ),
          ],
        ),
      ),
    );
  }
}

@visibleForTesting
Widget buildAiSessionActivitySheetForTest({
  required HubController controller,
  required AiSessionRow initialSession,
  AiSessionActivitySnapshot? initialSnapshot,
  VoidCallback? onSheetBuild,
}) =>
    _AiSessionActivitySheet(
      controller: controller,
      initialSession: initialSession,
      initialSnapshot: initialSnapshot,
      onSheetBuild: onSheetBuild,
    );

class _AiSessionActivitySheet extends StatefulWidget {
  const _AiSessionActivitySheet({
    required this.controller,
    required this.initialSession,
    this.initialSnapshot,
    this.onSheetBuild,
  });

  final HubController controller;
  final AiSessionRow initialSession;
  final AiSessionActivitySnapshot? initialSnapshot;
  final VoidCallback? onSheetBuild;

  @override
  State<_AiSessionActivitySheet> createState() => _AiSessionActivitySheetState();
}

class _AiSessionActivitySheetState extends State<_AiSessionActivitySheet> {
  AiSessionActivitySnapshot? _snapshot;
  AiSessionActivitySnapshot? _deferredSnapshot;
  bool _deferredScrollBottom = false;
  bool _pendingPollAfterIme = false;
  bool _pendingSessionSyncAfterIme = false;
  bool _loading = true;
  bool _loadInFlight = false;
  bool _loadingMore = false;
  bool _waitingForConnection = false;
  bool _wasConnected = false;
  Timer? _connectWaitTimer;
  Timer? _postSendRefreshTimer;
  int _currentLimit = 45;
  int _loadSeq = 0;
  int _autoExpandAttempts = 0;
  bool _hasDraftText = false;
  List<String> _aiSuggestions = const [];
  bool _suggestLoading = false;
  String _lastSuggestTrigger = '';
  bool _awaitingTurnAfterSend = false;
  bool _wasRunning = false;
  bool _wasInBackground = false;
  String _preSendAssistantSig = '';
  bool _sending = false;
  bool _filesCollapsed = true;
  int _filterMode = 0; // 0 = 全部上下文, 1 = 仅对话, 2 = 仅命令工具
  final Set<String> _expandedFiles = {};
  final List<_DraftAttachment> _pendingAttachments = [];
  final List<AiSessionActivityEntry> _optimisticEntries = [];
  final List<AiQueuedMessage> _optimisticQueued = [];
  ActiveCompletionTrigger? _completionTrigger;
  ActiveCompletionTrigger? _dismissedCompletion;
  List<AiCompletionItem> _completionItems = const [];
  bool _completionLoading = false;
  Timer? _completionDebounce;
  int _completionSeq = 0;
  final Map<String, List<AiCompletionItem>> _completionModeCache = {};
  final ScrollController _scrollCtrl = ScrollController();
  Timer? _pollTimer;
  final TextEditingController _replyCtrl = TextEditingController();
  final FocusNode _replyFocus = FocusNode();
  final ValueNotifier<bool> _composerFocused = ValueNotifier<bool>(false);
  final ValueNotifier<bool> _promptInputFocused = ValueNotifier<bool>(false);
  final Set<String> _submittedPromptKeys = <String>{};
  final ValueNotifier<int> _draftGalleryTick = ValueNotifier<int>(0);
  String _liveSessionSig = '';

  AiSessionRow get _liveSession {
    for (final r in widget.controller.aiRows) {
      if (r.key == widget.initialSession.key) return r;
    }
    return widget.initialSession;
  }

  List<AiSessionActivityEntry> _currentAllItems() {
    final serverItems = _snapshot?.items ?? const <AiSessionActivityEntry>[];
    if (_optimisticEntries.isEmpty) return serverItems;
    return <AiSessionActivityEntry>[...serverItems, ..._optimisticEntries];
  }

  // Intentionally excludes `s.activity` (which streams rapidly while running) — that text
  // is rendered locally inside `_LiveOutputIndicator` without rebuilding the full sheet.
  String _computeLiveSessionSig(AiSessionRow s) =>
      '${s.state}|${s.clock}|${s.isRunning}|${s.isWaiting}|${s.title}|${s.canReply}|${widget.controller.isConnected}|${widget.controller.connState.index}|${widget.controller.isAutoReconnecting}';

  @override
  void initState() {
    super.initState();
    _filterMode = widget.controller.aiContextFilter;
    final initial = _liveSession;
    _wasRunning = initial.isRunning;
    _wasInBackground = widget.controller.isInBackground;
    _wasConnected = widget.controller.isConnected;
    _liveSessionSig = _computeLiveSessionSig(initial);
    if (widget.initialSnapshot != null) {
      _snapshot = widget.initialSnapshot;
      _loading = false;
    }
    widget.controller.addListener(_onLiveSessionChanged);
    NativeBridge.imeAnimating.addListener(_onImeAnimatingChanged);
    _scrollCtrl.addListener(_onScroll);
    _replyCtrl.addListener(_onDraftChanged);
    _replyFocus.addListener(_onReplyFocusChanged);
    if (widget.initialSnapshot == null) {
      _load(silent: false);
    }
    _pollTimer = Timer.periodic(const Duration(milliseconds: 2500), (_) {
      if (!mounted || widget.controller.isInBackground) return;
      final s = _liveSession;
      final hasQueued = _optimisticQueued.isNotEmpty || (_snapshot?.queued.isNotEmpty == true);
      if (s.isRunning || s.isWaiting || _awaitingTurnAfterSend || hasQueued) {
        if (NativeBridge.imeAnimating.value) {
          _pendingPollAfterIme = true;
          return;
        }
        _load(silent: true);
      }
    });
  }

  @override
  void dispose() {
    _pollTimer?.cancel();
    _connectWaitTimer?.cancel();
    _postSendRefreshTimer?.cancel();
    _completionDebounce?.cancel();
    widget.controller.removeListener(_onLiveSessionChanged);
    NativeBridge.imeAnimating.removeListener(_onImeAnimatingChanged);
    _scrollCtrl.removeListener(_onScroll);
    _replyCtrl.removeListener(_onDraftChanged);
    _replyFocus.removeListener(_onReplyFocusChanged);
    _scrollCtrl.dispose();
    _replyCtrl.dispose();
    _replyFocus.dispose();
    _composerFocused.dispose();
    _promptInputFocused.dispose();
    _draftGalleryTick.dispose();
    super.dispose();
  }

  void _onReplyFocusChanged() {
    if (!mounted) return;
    final focused = _replyFocus.hasFocus;
    if (_composerFocused.value != focused) {
      _composerFocused.value = focused;
    }
  }

  void _onImeAnimatingChanged() {
    if (!mounted || NativeBridge.imeAnimating.value) return;
    final deferred = _deferredSnapshot;
    final deferredScroll = _deferredScrollBottom;
    _deferredSnapshot = null;
    _deferredScrollBottom = false;
    if (deferred != null) {
      _applyLoadedSnapshot(
        deferred,
        silent: true,
        scrollBottom: deferredScroll,
        force: false,
        shouldApplySnap: true,
      );
    }
    if (_pendingSessionSyncAfterIme) {
      _pendingSessionSyncAfterIme = false;
      _onLiveSessionChanged();
    }
    if (_pendingPollAfterIme) {
      _pendingPollAfterIme = false;
      if (!widget.controller.isInBackground) {
        final s = _liveSession;
        final hasQueued = _optimisticQueued.isNotEmpty || (_snapshot?.queued.isNotEmpty == true);
        if (s.isRunning || s.isWaiting || _awaitingTurnAfterSend || hasQueued) {
          unawaited(_load(silent: true));
        }
      }
    }
  }

  static String _lastAssistantSig(List<AiSessionActivityEntry> items) {
    for (int i = items.length - 1; i >= 0; i--) {
      final e = items[i];
      if (e.kind == 'message' || e.kind == 'question') {
        return '${e.timestamp}|${e.detail.length}|${e.detail.hashCode}';
      }
    }
    return '';
  }

  void _onLiveSessionChanged() {
    if (!mounted) return;
    if (NativeBridge.imeAnimating.value) {
      _pendingSessionSyncAfterIme = true;
      return;
    }
    final inBg = widget.controller.isInBackground;
    final justResumed = _wasInBackground && !inBg;
    _wasInBackground = inBg;
    final nowConnected = widget.controller.isConnected;
    final justConnected = !_wasConnected && nowConnected;
    _wasConnected = nowConnected;
    if (inBg) return;
    if (justConnected) {
      _connectWaitTimer?.cancel();
      _connectWaitTimer = null;
      if (_waitingForConnection || _snapshot == null || _applyFilter(_snapshot!.items).isEmpty) {
        _waitingForConnection = false;
        unawaited(_load(silent: _snapshot != null, force: true));
      }
    } else if (justResumed) {
      unawaited(_load(silent: true));
    }
    final s = _liveSession;
    final running = s.isRunning;
    final sig = _computeLiveSessionSig(s);
    final sigChanged = sig != _liveSessionSig;
    if (sigChanged) {
      _liveSessionSig = sig;
    }
    if (running) {
      if (!_wasRunning || _aiSuggestions.isNotEmpty || sigChanged) {
        setState(() {
          _wasRunning = true;
          _aiSuggestions = const [];
          _suggestLoading = false;
        });
      }
    } else if (_wasRunning) {
      // Session just finished running: immediately reload final reply and regenerate ghost suggestion.
      _wasRunning = false;
      _awaitingTurnAfterSend = false;
      if (sigChanged) setState(() {});
      unawaited(_load(silent: true));
    } else if (sigChanged) {
      setState(() {});
    }
  }

  void _onDraftChanged() {
    if (!mounted) return;
    final has = _replyCtrl.text.trim().isNotEmpty;
    final allowDollar = _liveSession.source == 'Codex' || _liveSession.source == 'Orca';
    final nextTrigger = detectActiveCompletionTrigger(_replyCtrl.value, allowDollarSkill: allowDollar);

    if (nextTrigger == null) {
      _completionDebounce?.cancel();
      if (has != _hasDraftText || _completionTrigger != null || _completionLoading || _dismissedCompletion != null) {
        setState(() {
          _hasDraftText = has;
          _completionTrigger = null;
          _dismissedCompletion = null;
          _completionLoading = false;
        });
      }
      return;
    }

    if (nextTrigger == _dismissedCompletion) {
      if (has != _hasDraftText) setState(() => _hasDraftText = has);
      return;
    }

    final triggerChanged = nextTrigger != _completionTrigger;
    if (!triggerChanged) {
      if (has != _hasDraftText) setState(() => _hasDraftText = has);
      return;
    }

    final cached = _completionModeCache[nextTrigger.mode];
    final localFiltered = cached != null ? _filterCachedCompletions(cached, nextTrigger.query) : null;
    setState(() {
      _hasDraftText = has;
      _completionTrigger = nextTrigger;
      _dismissedCompletion = null;
      if (localFiltered != null) {
        _completionItems = localFiltered;
      } else if (_completionTrigger?.mode != nextTrigger.mode) {
        _completionItems = const [];
      }
      _completionLoading = true;
    });

    _completionDebounce?.cancel();
    final delayMs = nextTrigger.query.isEmpty ? 0 : 90;
    _completionDebounce = Timer(Duration(milliseconds: delayMs), () {
      unawaited(_fetchCompletionsFor(nextTrigger));
    });
  }

  static List<AiCompletionItem> _filterCachedCompletions(List<AiCompletionItem> source, String query) {
    final q = query.trim().toLowerCase();
    if (q.isEmpty) return source;
    return source.where((it) {
      return it.label.toLowerCase().contains(q) ||
          it.description.toLowerCase().contains(q) ||
          it.insertText.toLowerCase().contains(q);
    }).toList();
  }

  Future<void> _fetchCompletionsFor(ActiveCompletionTrigger trigger) async {
    final seq = ++_completionSeq;
    final res = await widget.controller.fetchAiCompletions(
      widget.initialSession.key,
      trigger.mode,
      trigger.query,
    );
    if (!mounted || seq != _completionSeq || _completionTrigger != trigger) return;
    setState(() {
      _completionLoading = false;
      if (res != null) {
        _completionItems = res.items;
        if (trigger.query.isEmpty) {
          _completionModeCache[trigger.mode] = res.items;
        }
      }
    });
  }

  void _applyCompletion(AiCompletionItem item) {
    final trigger = _completionTrigger;
    if (trigger == null) return;
    _completionDebounce?.cancel();
    final nextVal = applyCompletionToValue(_replyCtrl.value, trigger, item.insertText);
    setState(() {
      _completionTrigger = null;
      _dismissedCompletion = null;
      _completionLoading = false;
    });
    _replyCtrl.value = nextVal;
    _replyFocus.requestFocus();
  }

  void _insertTriggerToken(String triggerChar) {
    final val = _replyCtrl.value;
    final text = val.text;
    final caret = val.selection.isValid ? val.selection.baseOffset.clamp(0, text.length) : text.length;
    final needsSpace = caret > 0 && text[caret - 1] != ' ' && text[caret - 1] != '\n';
    final insertion = needsSpace ? ' $triggerChar' : triggerChar;
    final nextText = text.replaceRange(caret, caret, insertion);
    final nextCaret = caret + insertion.length;
    _replyCtrl.value = TextEditingValue(
      text: nextText,
      selection: TextSelection.collapsed(offset: nextCaret),
    );
    _replyFocus.requestFocus();
  }

  void _onScroll() {
    if (!_scrollCtrl.hasClients) return;
    final pos = _scrollCtrl.position;
    if (pos.maxScrollExtent <= 0) return;
    // In a reverse: true ListView, scrolling down toward earlier history approaches maxScrollExtent.
    if (pos.pixels >= pos.maxScrollExtent - 180) {
      _loadEarlier();
    }
  }

  String get _filterParam => switch (_filterMode) {
        1 => 'chat',
        2 => 'tools',
        _ => 'all',
      };

  List<AiSessionActivityEntry> _applyFilter(List<AiSessionActivityEntry> source) {
    if (_filterMode == 0) return source;
    if (_filterMode == 1) {
      return source.where((e) => e.kind == 'user' || e.kind == 'message' || e.kind == 'question').toList();
    }
    return source.where((e) => e.kind == 'command' || e.kind == 'tool' || e.kind == 'edit').toList();
  }

  Future<void> _loadEarlier() async {
    if (_loadingMore || _loadInFlight || _currentLimit >= 500) return;
    if (_snapshot?.hasMore != true) return;
    setState(() {
      _loadingMore = true;
      _currentLimit = (_currentLimit + 80).clamp(45, 500);
    });
    await _load(silent: true, force: true);
    if (mounted) setState(() => _loadingMore = false);
  }

  void _scheduleAutoFillIfNeeded() {
    WidgetsBinding.instance.addPostFrameCallback((_) {
      if (!mounted || _loading || _loadingMore || _loadInFlight || _waitingForConnection) return;
      final snap = _snapshot;
      if (snap == null || !snap.hasMore || _currentLimit >= 500 || _autoExpandAttempts >= 6) return;
      final merged = _optimisticEntries.isEmpty
          ? snap.items
          : <AiSessionActivityEntry>[...snap.items, ..._optimisticEntries];
      final filtered = _applyFilter(merged);
      final viewportUnderfilled = filtered.isEmpty ||
          (filtered.length < 10 &&
              (!_scrollCtrl.hasClients || _scrollCtrl.position.maxScrollExtent < 140));
      if (viewportUnderfilled) {
        _autoExpandAttempts++;
        unawaited(_loadEarlier());
      }
    });
  }

  void _scrollToBottom({bool animated = false}) {
    WidgetsBinding.instance.addPostFrameCallback((_) {
      if (!mounted || !_scrollCtrl.hasClients) return;
      if (animated) {
        _scrollCtrl.animateTo(
          0,
          duration: const Duration(milliseconds: 220),
          curve: Curves.easeOutCubic,
        );
      } else {
        _scrollCtrl.jumpTo(0);
      }
    });
  }

  Future<void> _load({required bool silent, bool scrollBottom = false, bool force = false}) async {
    if (_loadInFlight && silent && !scrollBottom && !force) return;
    final reqSeq = ++_loadSeq;
    final reqFilter = _filterParam;

    if (!widget.controller.isConnected) {
      final connecting = widget.controller.connState == HubConnectionState.connecting ||
          widget.controller.isAutoReconnecting;
      if (connecting) {
        if (mounted) {
          setState(() {
            _waitingForConnection = true;
            if (!silent && _snapshot == null) _loading = true;
          });
        }
        _connectWaitTimer?.cancel();
        _connectWaitTimer = Timer(const Duration(seconds: 12), () {
          if (!mounted || widget.controller.isConnected) return;
          setState(() {
            _waitingForConnection = false;
            _loading = false;
          });
        });
        return;
      }
      if (mounted) {
        setState(() {
          _waitingForConnection = false;
          _loading = false;
        });
      }
      return;
    }

    _connectWaitTimer?.cancel();
    _connectWaitTimer = null;
    _loadInFlight = true;
    if (!silent && mounted) {
      setState(() {
        _waitingForConnection = false;
        _loading = true;
      });
    }
    try {
      var snap = await widget.controller.fetchAiSessionActivity(
        widget.initialSession.key,
        limit: _currentLimit,
        filter: reqFilter,
      );
      if (!mounted || reqSeq != _loadSeq) return;
      // Single quick retry on transient RPC timeout/null while still connected so flaky mobile
      // networks don't flash a false offline/error screen.
      if (snap == null && !silent && widget.controller.isConnected) {
        await Future<void>.delayed(const Duration(milliseconds: 650));
        if (!mounted || reqSeq != _loadSeq) return;
        if (widget.controller.isConnected) {
          snap = await widget.controller.fetchAiSessionActivity(
            widget.initialSession.key,
            limit: _currentLimit,
            filter: reqFilter,
          );
          if (!mounted || reqSeq != _loadSeq) return;
        }
      }
      final incomingHasData = snap != null && (snap.items.isNotEmpty || snap.files.isNotEmpty || snap.queued.isNotEmpty);
      final existingHasData = _snapshot != null && (_snapshot!.items.isNotEmpty || _snapshot!.files.isNotEmpty || _snapshot!.queued.isNotEmpty);
      final shouldApplySnap = snap != null && (!silent || incomingHasData || !existingHasData || force);

      // Skip no-op rebuilds when a background poll returns an identical snapshot.
      if (silent &&
          !force &&
          !scrollBottom &&
          shouldApplySnap &&
          _snapshot != null &&
          _snapshotContentEquals(_snapshot!, snap) &&
          _optimisticEntries.isEmpty &&
          _optimisticQueued.isEmpty &&
          !_waitingForConnection &&
          !_loading) {
        return;
      }

      // Defer background poll commits while the IME is animating so frames never drop.
      if (silent && !force && NativeBridge.imeAnimating.value) {
        if (shouldApplySnap) {
          _deferredSnapshot = snap;
          _deferredScrollBottom = _deferredScrollBottom || scrollBottom;
        }
        return;
      }

      _applyLoadedSnapshot(
        snap,
        silent: silent,
        scrollBottom: scrollBottom,
        force: force,
        shouldApplySnap: shouldApplySnap,
      );
      if (snap != null && snap.hasMore && _currentLimit < 500) {
        _loadInFlight = false;
        _scheduleAutoFillIfNeeded();
      }
    } finally {
      if (reqSeq == _loadSeq) _loadInFlight = false;
    }
  }

  void _applyLoadedSnapshot(
    AiSessionActivitySnapshot? snap, {
    required bool silent,
    required bool scrollBottom,
    required bool force,
    required bool shouldApplySnap,
  }) {
    final isRunning = _liveSession.isRunning;
    setState(() {
      _waitingForConnection = false;
      if (snap != null && shouldApplySnap) {
        _snapshot = snap;
        if (isRunning) {
          _wasRunning = true;
          _aiSuggestions = const [];
          _suggestLoading = false;
        } else {
          if (_awaitingTurnAfterSend) {
            final curSig = _lastAssistantSig(snap.items);
            if (_wasRunning || (curSig.isNotEmpty && curSig != _preSendAssistantSig)) {
              _awaitingTurnAfterSend = false;
              _wasRunning = false;
            }
          }
          if (!_awaitingTurnAfterSend && snap.suggestions.isNotEmpty) {
            _aiSuggestions = snap.suggestions;
            _suggestLoading = false;
          }
        }
        final nowMs = DateTime.now().millisecondsSinceEpoch;
        final serverUserKeys = snap.items
            .where((e) => e.kind == 'user')
            .map((e) => _normalizeQueueText(e.detail))
            .where((k) => k.isNotEmpty)
            .toSet();
        final serverQueuedKeys = snap.queued
            .map((q) => _normalizeQueueText(q.text))
            .where((k) => k.isNotEmpty)
            .toSet();
        if (_optimisticEntries.isNotEmpty) {
          _optimisticEntries.removeWhere((opt) {
            final k = _normalizeQueueText(opt.detail);
            return serverUserKeys.contains(k) ||
                serverQueuedKeys.contains(k) ||
                (nowMs - opt.timestamp > 30000);
          });
        }
        if (_optimisticQueued.isNotEmpty) {
          _optimisticQueued.removeWhere((opt) {
            final k = _normalizeQueueText(opt.text);
            return serverQueuedKeys.contains(k) ||
                serverUserKeys.contains(k) ||
                (nowMs - opt.timestamp > 30000);
          });
        }
      }
      _loading = false;
    });
    if (snap != null && snap.canReply && !isRunning && !_awaitingTurnAfterSend && snap.items.isNotEmpty) {
      final trigger = '${snap.items.length}|${snap.items.last.detail.hashCode}|${_liveSession.state}';
      if (snap.suggestions.isEmpty && trigger != _lastSuggestTrigger && !_suggestLoading) {
        _lastSuggestTrigger = trigger;
        unawaited(_fetchAiSuggestions(trigger));
      }
    }
    if (scrollBottom) {
      _scrollToBottom(animated: true);
    }
  }

  static bool _snapshotContentEquals(AiSessionActivitySnapshot a, AiSessionActivitySnapshot b) {
    if (identical(a, b)) return true;
    if (a.key != b.key ||
        a.source != b.source ||
        a.canReply != b.canReply ||
        a.replyHint != b.replyHint ||
        a.hasMore != b.hasMore ||
        a.items.length != b.items.length ||
        a.files.length != b.files.length ||
        a.queued.length != b.queued.length ||
        a.suggestions.length != b.suggestions.length) {
      return false;
    }
    for (int i = 0; i < a.items.length; i++) {
      final x = a.items[i];
      final y = b.items[i];
      if (x.kind != y.kind ||
          x.title != y.title ||
          x.detail != y.detail ||
          x.output != y.output ||
          x.status != y.status ||
          x.timestamp != y.timestamp ||
          !_promptEquals(x.prompt, y.prompt)) {
        return false;
      }
    }
    for (int i = 0; i < a.files.length; i++) {
      final x = a.files[i];
      final y = b.files[i];
      if (x.fileName != y.fileName ||
          x.path != y.path ||
          x.added != y.added ||
          x.removed != y.removed ||
          x.diffText != y.diffText) {
        return false;
      }
    }
    for (int i = 0; i < a.queued.length; i++) {
      final x = a.queued[i];
      final y = b.queued[i];
      if (x.id != y.id ||
          x.text != y.text ||
          x.state != y.state ||
          x.mode != y.mode ||
          x.timestamp != y.timestamp ||
          x.imageCount != y.imageCount ||
          x.reason != y.reason ||
          x.targetAgent != y.targetAgent ||
          x.managed != y.managed ||
          x.optimistic != y.optimistic) {
        return false;
      }
    }
    for (int i = 0; i < a.suggestions.length; i++) {
      if (a.suggestions[i] != b.suggestions[i]) return false;
    }
    return true;
  }

  static bool _promptEquals(AiInteractivePrompt? a, AiInteractivePrompt? b) {
    if (identical(a, b)) return true;
    if (a == null || b == null) return false;
    if (a.promptKind != b.promptKind ||
        a.itemId != b.itemId ||
        a.revision != b.revision ||
        a.resolved != b.resolved ||
        a.title != b.title ||
        a.description != b.description ||
        a.questions.length != b.questions.length) {
      return false;
    }
    for (int i = 0; i < a.questions.length; i++) {
      final qa = a.questions[i];
      final qb = b.questions[i];
      if (qa.id != qb.id ||
          qa.header != qb.header ||
          qa.question != qb.question ||
          qa.selectedOther != qb.selectedOther ||
          qa.selectedOptionIds.length != qb.selectedOptionIds.length ||
          qa.options.length != qb.options.length) {
        return false;
      }
      for (int j = 0; j < qa.selectedOptionIds.length; j++) {
        if (qa.selectedOptionIds[j] != qb.selectedOptionIds[j]) return false;
      }
    }
    return true;
  }

  Future<void> _fetchAiSuggestions(String trigger) async {
    if (mounted) setState(() => _suggestLoading = true);
    final list = await widget.controller.fetchAiSessionSuggestions(widget.initialSession.key);
    if (!mounted || trigger != _lastSuggestTrigger) return;
    if (_liveSession.isRunning || _awaitingTurnAfterSend) {
      setState(() => _suggestLoading = false);
      return;
    }
    setState(() {
      _suggestLoading = false;
      if (list.isNotEmpty) _aiSuggestions = list;
    });
  }

  static bool _isImageFile(File file) {
    final lower = file.path.toLowerCase();
    return lower.endsWith('.png') ||
        lower.endsWith('.jpg') ||
        lower.endsWith('.jpeg') ||
        lower.endsWith('.webp') ||
        lower.endsWith('.gif') ||
        lower.endsWith('.bmp') ||
        lower.endsWith('.heic');
  }

  Future<void> _startPreUpload(_DraftAttachment draft) async {
    if (draft.uploading) return;
    setState(() {
      draft.uploading = true;
      draft.error = null;
      draft.progress = 0.05;
    });
    _draftGalleryTick.value++;
    final fut = widget.controller.uploadAiSessionAttachment(
      draft.file,
      onProgress: (p) {
        if (!mounted || !_pendingAttachments.contains(draft)) return;
        setState(() => draft.progress = p.clamp(0.05, 1.0));
        _draftGalleryTick.value++;
      },
    );
    draft.inFlight = fut;
    final (pcPath, err) = await fut;
    if (!mounted || !_pendingAttachments.contains(draft)) return;
    setState(() {
      draft.uploading = false;
      draft.inFlight = null;
      if (pcPath != null && pcPath.isNotEmpty) {
        draft.pcPath = pcPath;
        draft.progress = 1.0;
        draft.error = null;
      } else {
        draft.error = err ?? '上传失败';
      }
    });
    _draftGalleryTick.value++;
  }

  void _openDraftImagePreview(_DraftAttachment draft) {
    NativeBridge.haptic(MicroHaptic.tap);
    final imageDrafts = _pendingAttachments.where((x) => x.isImage).toList();
    if (imageDrafts.isEmpty) return;
    final initialIdx = imageDrafts.indexOf(draft);
    showHubImageGallery(
      context: context,
      itemCount: imageDrafts.length,
      initialIndex: initialIdx >= 0 ? initialIdx : 0,
      repaintListenable: _draftGalleryTick,
      imageBuilder: (_, i) => Image.file(
        imageDrafts[i].file,
        fit: BoxFit.contain,
        cacheWidth: 1440,
      ),
      titleBuilder: (i) {
        final segs = imageDrafts[i].file.uri.pathSegments;
        return segs.isNotEmpty ? segs.last : '待发送图片';
      },
      subtitleBuilder: (i) {
        final d = imageDrafts[i];
        int size = 0;
        try {
          if (d.file.existsSync()) size = d.file.lengthSync();
        } catch (_) {}
        final status = d.uploading
            ? '正在后台预上传 (${(d.progress * 100).round()}%)'
            : d.error != null
                ? '预上传失败：${d.error}'
                : d.pcPath != null
                    ? '已预上传至电脑 · 双击放大或下滑关闭'
                    : '准备发送 · 双击放大或下滑关闭';
        return size > 0 ? '${formatBytes(size)} · $status' : status;
      },
      isLoadingBuilder: (i) => imageDrafts[i].uploading,
      badgeTextBuilder: (i) {
        final d = imageDrafts[i];
        if (d.uploading) return '预上传中';
        if (d.error != null) return '上传失败';
        if (d.pcPath != null) return '已就绪 · 待发送';
        return '待发送图片';
      },
      badgeBgBuilder: (i) {
        final d = imageDrafts[i];
        if (d.error != null) return const Color(0xFFEF4444).withValues(alpha: 0.24);
        if (d.pcPath != null) return const Color(0xFF10B981).withValues(alpha: 0.22);
        return const Color(0xFF38BDF8).withValues(alpha: 0.22);
      },
      badgeFgBuilder: (i) {
        final d = imageDrafts[i];
        if (d.error != null) return const Color(0xFFFCA5A5);
        if (d.pcPath != null) return const Color(0xFF6EE7B7);
        return const Color(0xFF93C5FD);
      },
      actionsBuilder: (ctx, i) {
        final d = imageDrafts[i];
        return [
          if (d.error != null)
            HubGalleryAction(
              icon: Icons.refresh_rounded,
              label: '重传',
              onTap: () => _startPreUpload(d),
            ),
          if (!_sending)
            HubGalleryAction(
              icon: Icons.delete_outline_rounded,
              label: '移除',
              color: const Color(0xFFFF7B7B),
              onTap: () {
                Navigator.of(ctx).pop();
                if (!mounted) return;
                setState(() => _pendingAttachments.remove(d));
              },
            ),
        ];
      },
    );
  }

  static bool _looksLikeImagePath(String pcPath) {
    final lower = pcPath.toLowerCase();
    return lower.endsWith('.png') ||
        lower.endsWith('.jpg') ||
        lower.endsWith('.jpeg') ||
        lower.endsWith('.webp') ||
        lower.endsWith('.gif') ||
        lower.endsWith('.bmp') ||
        lower.endsWith('.heic');
  }

  static String _fileNameOfPath(String pcPath) {
    final normalized = pcPath.replaceAll('\\', '/');
    final idx = normalized.lastIndexOf('/');
    return idx >= 0 && idx + 1 < normalized.length ? normalized.substring(idx + 1) : pcPath;
  }

  void _openContextImageGallery(String tappedPcPath) {
    final allItems = _currentAllItems();
    final refs = <({String pcPath, String fileName, String clock, bool isAi})>[];
    final seen = <String>{};
    for (final entry in allItems) {
      if (entry.kind != 'user' && entry.kind != 'message' && entry.kind != 'question') continue;
      final clock = _formatTime(entry.timestamp);
      final isAi = entry.kind != 'user';
      final paths = entry.kind == 'user'
          ? _splitUserAttachments(entry.detail).$1
          : extractLocalImagePaths(entry.detail);
      for (final p in paths) {
        if (_looksLikeImagePath(p) && seen.add(p.toLowerCase())) {
          refs.add((pcPath: p, fileName: _fileNameOfPath(p), clock: clock, isAi: isAi));
        }
      }
    }
    var initialIdx = refs.indexWhere((r) => r.pcPath.toLowerCase() == tappedPcPath.toLowerCase());
    if (initialIdx < 0) {
      refs.add((pcPath: tappedPcPath, fileName: _fileNameOfPath(tappedPcPath), clock: '', isAi: true));
      initialIdx = refs.length - 1;
    }

    final tick = ValueNotifier<int>(0);
    final loadingPaths = <String>{};
    final fullBytes = <String, Uint8List>{};
    final sizes = <String, int>{};
    var disposed = false;

    for (final r in refs) {
      final cachedFull = widget.controller.getCachedAiAttachmentPreview(r.pcPath, full: true);
      if (cachedFull?.bytes != null && cachedFull!.bytes!.isNotEmpty) {
        fullBytes[r.pcPath] = cachedFull.bytes!;
        if (cachedFull.size > 0) sizes[r.pcPath] = cachedFull.size;
      } else {
        final cachedThumb = widget.controller.getCachedAiAttachmentPreview(r.pcPath, full: false);
        if (cachedThumb != null && cachedThumb.size > 0) {
          sizes[r.pcPath] = cachedThumb.size;
        }
      }
    }

    Future<void> ensureFull(int index) async {
      if (index < 0 || index >= refs.length) return;
      final pcPath = refs[index].pcPath;
      if (fullBytes.containsKey(pcPath) || loadingPaths.contains(pcPath)) return;
      loadingPaths.add(pcPath);
      if (!disposed) tick.value++;
      final res = await widget.controller.fetchAiAttachmentPreview(
        pcPath,
        full: true,
        sessionKey: widget.initialSession.key,
      );
      loadingPaths.remove(pcPath);
      if (res?.bytes != null && res!.bytes!.isNotEmpty) {
        fullBytes[pcPath] = res.bytes!;
        if (res.size > 0) sizes[pcPath] = res.size;
      }
      if (!disposed) tick.value++;
    }

    showHubImageGallery(
      context: context,
      itemCount: refs.length,
      initialIndex: initialIdx,
      repaintListenable: tick,
      onPageChanged: (i) {
        unawaited(ensureFull(i));
        if (i + 1 < refs.length) unawaited(ensureFull(i + 1));
      },
      imageBuilder: (_, i) {
        final pcPath = refs[i].pcPath;
        final bytes = fullBytes[pcPath] ??
            widget.controller.getCachedAiAttachmentPreview(pcPath, full: false)?.bytes;
        if (bytes != null && bytes.isNotEmpty) {
          return Image.memory(
            bytes,
            fit: BoxFit.contain,
            gaplessPlayback: true,
          );
        }
        return const SizedBox(
          width: 34,
          height: 34,
          child: CircularProgressIndicator(color: Colors.white70, strokeWidth: 2.4),
        );
      },
      titleBuilder: (i) => refs[i].fileName,
      subtitleBuilder: (i) {
        final pcPath = refs[i].pcPath;
        final sz = sizes[pcPath] ?? 0;
        final isHd = fullBytes.containsKey(pcPath);
        final status = loadingPaths.contains(pcPath)
            ? '正在加载高清图…'
            : isHd
                ? '高清原图 · 双击放大或下滑关闭'
                : '双击放大或下滑关闭';
        return sz > 0 ? '${formatBytes(sz)} · $status' : status;
      },
      isLoadingBuilder: (i) => loadingPaths.contains(refs[i].pcPath),
      badgeTextBuilder: (i) {
        final r = refs[i];
        if (loadingPaths.contains(r.pcPath)) return '加载高清图中';
        final label = r.isAi ? 'AI 生成图片' : '会话图片';
        return r.clock.isNotEmpty ? '$label · ${r.clock}' : label;
      },
      badgeBgBuilder: (_) => const Color(0xFF10B981).withValues(alpha: 0.22),
      badgeFgBuilder: (_) => const Color(0xFF6EE7B7),
      actionsBuilder: (ctx, i) {
        final r = refs[i];
        final bytes = fullBytes[r.pcPath] ??
            widget.controller.getCachedAiAttachmentPreview(r.pcPath, full: false)?.bytes;
        return [
          if (bytes != null && bytes.isNotEmpty)
            HubGalleryAction(
              icon: Icons.download_rounded,
              label: '保存',
              onTap: () {
                NativeBridge.haptic(MicroHaptic.tap);
                widget.controller.saveClipboardImage(bytes);
              },
            ),
          HubGalleryAction(
            icon: Icons.copy_rounded,
            label: '复制路径',
            onTap: () {
              Clipboard.setData(ClipboardData(text: r.pcPath));
              NativeBridge.haptic(MicroHaptic.tap);
              AppToast.show('已复制文件路径');
            },
          ),
        ];
      },
    ).whenComplete(() {
      disposed = true;
      tick.dispose();
    });
  }

  Future<void> _showAttachPicker() async {
    if (_sending) return;
    if (_pendingAttachments.length >= 5) {
      AppToast.show('单条消息最多附加 5 个文件', kind: AppToastKind.info);
      return;
    }
    NativeBridge.haptic(MicroHaptic.tap);
    final c = context.hubColors;
    final choice = await showModalBottomSheet<String>(
      context: context,
      backgroundColor: Colors.transparent,
      builder: (ctx) => SafeArea(
        child: Padding(
          padding: const EdgeInsets.fromLTRB(14, 0, 14, 14),
          child: Material(
            color: c.surface,
            shape: RoundedRectangleBorder(
              borderRadius: BorderRadius.circular(16),
              side: BorderSide(color: c.border),
            ),
            clipBehavior: Clip.antiAlias,
            child: Column(
              mainAxisSize: MainAxisSize.min,
              children: [
                ListTile(
                  leading: Icon(Icons.alternate_email_rounded, color: c.blue),
                  title: Text('引用项目文件 / Bot (@)', style: TextStyle(fontSize: 14, fontWeight: FontWeight.w700, color: c.text)),
                  subtitle: Text('检索工作区文件或 Orca Bot，也可直接输入 @', style: TextStyle(fontSize: 11.5, color: c.dim)),
                  onTap: () => Navigator.of(ctx).pop('mention'),
                ),
                Divider(height: 1, color: c.borderSoft),
                ListTile(
                  leading: Icon(Icons.terminal_rounded, color: c.purple),
                  title: Text('快捷命令 / 技能 (/)', style: TextStyle(fontSize: 14, fontWeight: FontWeight.w700, color: c.text)),
                  subtitle: Text('插入 /compact、/plan 或已安装技能，也可直接输入 /', style: TextStyle(fontSize: 11.5, color: c.dim)),
                  onTap: () => Navigator.of(ctx).pop('slash'),
                ),
                Divider(height: 1, color: c.borderSoft),
                ListTile(
                  leading: Icon(Icons.photo_library_rounded, color: c.blue),
                  title: Text('从相册选择图片', style: TextStyle(fontSize: 14, fontWeight: FontWeight.w700, color: c.text)),
                  subtitle: Text('自动 1920px 智能压缩，选完即后台预上传', style: TextStyle(fontSize: 11.5, color: c.dim)),
                  onTap: () => Navigator.of(ctx).pop('image'),
                ),
                Divider(height: 1, color: c.borderSoft),
                ListTile(
                  leading: Icon(Icons.photo_camera_rounded, color: c.purple),
                  title: Text('拍摄照片', style: TextStyle(fontSize: 14, fontWeight: FontWeight.w700, color: c.text)),
                  subtitle: Text('直接拍屏幕 / 硬件板子发给 AI 分析', style: TextStyle(fontSize: 11.5, color: c.dim)),
                  onTap: () => Navigator.of(ctx).pop('camera'),
                ),
                Divider(height: 1, color: c.borderSoft),
                ListTile(
                  leading: Icon(Icons.attach_file_rounded, color: c.mint),
                  title: Text('选择任意文件', style: TextStyle(fontSize: 14, fontWeight: FontWeight.w700, color: c.text)),
                  subtitle: Text('代码、日志、PDF、文档等', style: TextStyle(fontSize: 11.5, color: c.dim)),
                  onTap: () => Navigator.of(ctx).pop('file'),
                ),
              ],
            ),
          ),
        ),
      ),
    );
    if (!mounted || choice == null) return;
    if (choice == 'mention') {
      _insertTriggerToken('@');
      return;
    }
    if (choice == 'slash') {
      _insertTriggerToken('/');
      return;
    }

    final picked = <File>[];
    if (choice == 'image') {
      final imgs = await ImagePicker().pickMultiImage(
        maxWidth: 1920,
        maxHeight: 1920,
        imageQuality: 85,
      );
      for (final x in imgs) {
        if (x.path.isNotEmpty) picked.add(File(x.path));
      }
    } else if (choice == 'camera') {
      final shot = await ImagePicker().pickImage(
        source: ImageSource.camera,
        maxWidth: 1920,
        maxHeight: 1920,
        imageQuality: 85,
      );
      if (shot != null && shot.path.isNotEmpty) picked.add(File(shot.path));
    } else if (choice == 'file') {
      final res = await FilePicker.platform.pickFiles(allowMultiple: true);
      if (res != null) {
        for (final pf in res.files) {
          if (pf.path != null && pf.path!.isNotEmpty) picked.add(File(pf.path!));
        }
      }
    }
    if (!mounted || picked.isEmpty) return;
    final added = <_DraftAttachment>[];
    setState(() {
      for (final f in picked) {
        if (_pendingAttachments.length >= 5) break;
        if (!_pendingAttachments.any((e) => e.file.path == f.path)) {
          final draft = _DraftAttachment(file: f, isImage: _isImageFile(f));
          _pendingAttachments.add(draft);
          added.add(draft);
        }
      }
    });
    // Start background pre-upload immediately (inspired by Orca mobile composer)
    for (final d in added) {
      unawaited(_startPreUpload(d));
    }
  }

  Future<void> _sendReply(
    String text, {
    bool steerNow = false,
    bool forceQueue = false,
    String? echoTextOverride,
    String? submittedPromptKey,
  }) async {
    final trimmed = text.trim();
    final drafts = List<_DraftAttachment>.from(_pendingAttachments);
    if (_sending || (trimmed.isEmpty && drafts.isEmpty)) return;
    NativeBridge.haptic(MicroHaptic.tap);
    setState(() => _sending = true);

    final readyPaths = <String>[];
    for (final d in drafts) {
      if (d.pcPath != null && d.pcPath!.isNotEmpty) {
        readyPaths.add(d.pcPath!);
        continue;
      }
      if (d.inFlight != null) {
        final (pcPath, err) = await d.inFlight!;
        if (pcPath != null && pcPath.isNotEmpty) {
          readyPaths.add(pcPath);
          continue;
        }
        if (!mounted) return;
        setState(() => _sending = false);
        AppToast.show(err ?? '附件上传失败，请点击缩略图重试', kind: AppToastKind.error);
        return;
      }
      final (pcPath, err) = await widget.controller.uploadAiSessionAttachment(
        d.file,
        onProgress: (p) {
          if (mounted) setState(() => d.progress = p.clamp(0.05, 1.0));
        },
      );
      if (pcPath == null || pcPath.isEmpty) {
        if (!mounted) return;
        setState(() {
          d.error = err ?? '上传失败';
          _sending = false;
        });
        AppToast.show(err ?? '附件上传失败', kind: AppToastKind.error);
        return;
      }
      d.pcPath = pcPath;
      readyPaths.add(pcPath);
    }

    final (ok, msg, queuedItem) = await widget.controller.replyToAiSession(
      widget.initialSession.key,
      trimmed,
      steerNow: steerNow,
      forceQueue: forceQueue,
      preUploadedPaths: readyPaths,
    );
    if (!mounted) return;
    setState(() => _sending = false);
    if (ok) {
      final isOrca = _liveSession.source == 'Orca' ||
          _snapshot?.source == 'Orca' ||
          widget.initialSession.key.startsWith('orca/') ||
          widget.initialSession.key.startsWith('orca:');
      final echoText = (echoTextOverride ?? trimmed).trim();
      final echoParts = <String>[
        for (final p in readyPaths)
          if (isOrca && _looksLikeImagePath(p))
            '![${_fileNameOfPath(p).replaceAll('[', '').replaceAll(']', '')}](${Uri.file(p, windows: true).toString().replaceAll('(', '%28').replaceAll(')', '%29')})'
          else
            '@$p',
        if (echoText.isNotEmpty) echoText else if (readyPaths.isNotEmpty) '请查看以上附件',
      ];
      _replyCtrl.clear();
      final sentNowMs = DateTime.now().millisecondsSinceEpoch;
      final shouldQueueVisually = !steerNow &&
          (queuedItem != null || forceQueue || _liveSession.isRunning);
      final imageAttachCount = readyPaths.where(_looksLikeImagePath).length;
      setState(() {
        if (submittedPromptKey != null && submittedPromptKey.isNotEmpty) {
          _submittedPromptKeys.add(submittedPromptKey);
          _promptInputFocused.value = false;
        }
        _pendingAttachments.clear();
        _aiSuggestions = const [];
        _suggestLoading = false;
        _lastSuggestTrigger = '';
        _awaitingTurnAfterSend = true;
        _wasRunning = _liveSession.isRunning;
        _preSendAssistantSig = _lastAssistantSig(_snapshot?.items ?? const []);
        if (shouldQueueVisually) {
          if (queuedItem != null) {
            if (_snapshot != null) {
              final nextQ = <AiQueuedMessage>[
                ..._snapshot!.queued.where((x) => x.id != queuedItem.id),
                queuedItem,
              ];
              _snapshot = AiSessionActivitySnapshot(
                key: _snapshot!.key,
                source: _snapshot!.source,
                canReply: _snapshot!.canReply,
                replyHint: _snapshot!.replyHint,
                items: _snapshot!.items,
                files: _snapshot!.files,
                hasMore: _snapshot!.hasMore,
                suggestions: _snapshot!.suggestions,
                queued: nextQ,
              );
            } else {
              _optimisticQueued.add(queuedItem);
            }
          } else {
            _optimisticQueued.add(
              AiQueuedMessage(
                id: 'opt-q-$sentNowMs',
                text: trimmed.isNotEmpty ? trimmed : (readyPaths.isNotEmpty ? '请查看以上附件' : ''),
                state: 'waiting',
                mode: 'queue',
                timestamp: sentNowMs,
                imageCount: imageAttachCount,
                managed: true,
                optimistic: true,
              ),
            );
          }
        } else {
          _optimisticEntries.add(
            AiSessionActivityEntry(
              kind: 'user',
              title: '我',
              detail: echoParts.join('\n'),
              output: '',
              status: 'done',
              timestamp: sentNowMs,
            ),
          );
        }
      });
      if (!shouldQueueVisually) {
        _scrollToBottom(animated: true);
        _postSendRefreshTimer?.cancel();
        _postSendRefreshTimer = Timer(const Duration(milliseconds: 950), () {
          if (!mounted) return;
          unawaited(_load(silent: true, force: true));
        });
      }
      NativeBridge.haptic(MicroHaptic.rightClick);
      AppToast.show(msg, kind: AppToastKind.success);
      unawaited(_load(silent: true, scrollBottom: !shouldQueueVisually, force: true));
    } else {
      AppToast.show(msg, kind: AppToastKind.error);
    }
  }

  Future<void> _runQueueAction(
    String action, {
    String id = '',
    String text = '',
    List<String> orderedIds = const [],
    bool showSuccessToast = true,
  }) async {
    final (ok, msg) = await widget.controller.runAiQueueAction(
      widget.initialSession.key,
      action,
      id: id,
      text: text,
      orderedIds: orderedIds,
    );
    if (!mounted) return;
    if (ok) {
      if (showSuccessToast && msg.isNotEmpty) {
        AppToast.show(msg, kind: AppToastKind.success);
      }
      if (action == 'send_now' || action == 'send_all') {
        setState(() {
          _awaitingTurnAfterSend = true;
          _preSendAssistantSig = _lastAssistantSig(_snapshot?.items ?? const []);
        });
      }
      unawaited(_load(silent: true, force: true));
    } else {
      AppToast.show(msg, kind: AppToastKind.error);
      unawaited(_load(silent: true, force: true));
    }
  }

  void _openRemoteDesktop() {
    final endpoint = widget.controller.buildDesktopEndpoint();
    if (endpoint == null) {
      AppToast.show('请先连接电脑', kind: AppToastKind.error);
      return;
    }
    FocusScope.of(context).unfocus();
    final monitors = widget.controller.effectiveMonitors;
    final monIdx = monitors.isNotEmpty ? monitors.first.index : 0;
    final hubCtrl = widget.controller;
    hubCtrl.setRemoteDesktopActive(true);
    Navigator.of(context, rootNavigator: true)
        .push(
          MaterialPageRoute<void>(
            builder: (_) => RemoteDesktopPage(
              endpoint: endpoint,
              initialMonitorIndex: monIdx,
              initialMonitors: monitors,
              initialLandscape: false,
            ),
          ),
        )
        .whenComplete(() => hubCtrl.setRemoteDesktopActive(false));
  }

  static String _normalizeQueueText(String raw) {
    final stripped = raw
        .replaceAll(RegExp(r'!\[[^\]]*\]\((?:file://|/)(?:[^()\r\n]|\([^()\r\n]*\))+\)', caseSensitive: false), '')
        .replaceAll(RegExp(r'^@(?:[A-Za-z]:[\\/]|/)[^\r\n]*$', multiLine: true), '')
        .replaceAll(RegExp(r'\s+'), ' ')
        .trim()
        .toLowerCase();
    return stripped.length > 200 ? stripped.substring(0, 200) : stripped;
  }

  String _formatTime(int ts) {
    if (ts <= 0) return '';
    final dt = DateTime.fromMillisecondsSinceEpoch(ts);
    String two(int n) => n < 10 ? '0$n' : '$n';
    return '${two(dt.hour)}:${two(dt.minute)}:${two(dt.second)}';
  }

  @override
  Widget build(BuildContext context) {
    widget.onSheetBuild?.call();
    final c = context.hubColors;
    final session = _liveSession;
    final snap = _snapshot;
    final canReply = snap?.canReply ?? session.canReply;
    final serverItems = snap?.items ?? const <AiSessionActivityEntry>[];
    final allItems = _currentAllItems();
    final items = _applyFilter(allItems);
    AiSessionActivityEntry? dockedPromptEntry;
    for (int i = serverItems.length - 1; i >= 0; i--) {
      final candidate = serverItems[i];
      final pr = candidate.prompt;
      if (pr != null &&
          !pr.resolved &&
          candidate.status == 'waiting' &&
          !_submittedPromptKeys.contains('${pr.itemId}#${pr.revision}') &&
          (session.isWaiting || session.isRunning)) {
        dockedPromptEntry = candidate;
        break;
      }
    }
    final displayItems = dockedPromptEntry == null
        ? items
        : items.where((e) => !identical(e, dockedPromptEntry)).toList();
    final serverQueued = snap?.queued ?? const <AiQueuedMessage>[];
    final serverQueuedKeys = serverQueued
        .map((q) => _normalizeQueueText(q.text))
        .where((k) => k.isNotEmpty)
        .toSet();
    final mergedQueued = _optimisticQueued.isEmpty
        ? serverQueued
        : <AiQueuedMessage>[
            ...serverQueued,
            ..._optimisticQueued.where((opt) {
              final k = _normalizeQueueText(opt.text);
              return k.isEmpty || !serverQueuedKeys.contains(k);
            }),
          ];
    final files = snap?.files ?? const <AiSessionFileDiff>[];
    final hasMore = snap?.hasMore == true;
    final hideGhost = session.isRunning || _awaitingTurnAfterSend;
    final suggestions = hideGhost
        ? const <String>[]
        : (_aiSuggestions.isNotEmpty
            ? _aiSuggestions
            : (snap?.suggestions ?? const <String>[]));

    final (pillBg, pillFg) = _sessionStateColors(c, session);

    final screenSize = MediaQuery.sizeOf(context);
    final topSafe = MediaQuery.viewPaddingOf(context).top;
    final maxAvailable = (screenSize.height - topSafe - 12).clamp(320.0, screenSize.height);
    final sheetHeight = (screenSize.height * 0.94).clamp(320.0, maxAvailable);

    final activityBody = (_loading || _loadingMore || _waitingForConnection) && displayItems.isEmpty && dockedPromptEntry == null
        ? Center(
            child: Column(
              mainAxisSize: MainAxisSize.min,
              children: [
                const CircularProgressIndicator(strokeWidth: 2.2),
                const SizedBox(height: 10),
                Text(
                  _waitingForConnection
                      ? '正在连接电脑，恢复后自动加载…'
                      : _loadingMore
                          ? '正在加载更早记录…'
                          : '正在加载会话上下文…',
                  style: TextStyle(fontSize: 12, color: c.dim),
                ),
              ],
            ),
          )
        : displayItems.isEmpty
            ? Column(
                children: [
                  Expanded(
                    child: Center(
                      child: Padding(
                        padding: const EdgeInsets.symmetric(horizontal: 20, vertical: 20),
                        child: Column(
                          mainAxisSize: MainAxisSize.min,
                          children: [
                            Icon(
                              dockedPromptEntry != null
                                  ? Icons.mark_chat_unread_outlined
                                  : snap == null
                                      ? Icons.cloud_off_rounded
                                      : Icons.forum_outlined,
                              size: 32,
                              color: dockedPromptEntry != null ? c.amber : c.dim,
                            ),
                            const SizedBox(height: 8),
                            Text(
                              dockedPromptEntry != null
                                  ? '当前有一项待确认内容'
                                  : snap == null
                                      ? '读取会话上下文失败'
                                      : _filterMode == 0
                                          ? '暂未读取到会话上下文'
                                          : _filterMode == 1
                                              ? (hasMore ? '最近记录多为工具调用，暂未命中对话' : '当前筛选下暂无对话记录')
                                              : '当前筛选下暂无命令或工具记录',
                              style: TextStyle(fontSize: 13.5, fontWeight: FontWeight.w700, color: c.text),
                            ),
                            const SizedBox(height: 4),
                            Text(
                              dockedPromptEntry != null
                                  ? '请直接在下方确认卡片中选择处理方案。'
                                  : snap == null
                                      ? '请确认电脑在线后重试。'
                                      : hasMore
                                          ? '可继续加载更早历史，或切换到全部上下文查看实时工具输出。'
                                          : '部分工具仅在对话落盘或执行命令后产生记录。',
                              textAlign: TextAlign.center,
                              style: TextStyle(fontSize: 12, color: c.dim),
                            ),
                            const SizedBox(height: 12),
                            Wrap(
                              spacing: 8,
                              runSpacing: 8,
                              alignment: WrapAlignment.center,
                              children: [
                                if (snap == null)
                                  FilledButton.tonalIcon(
                                    onPressed: () {
                                      _autoExpandAttempts = 0;
                                      unawaited(_load(silent: false, force: true));
                                    },
                                    icon: const Icon(Icons.refresh_rounded, size: 15),
                                    label: const Text('重新加载', style: TextStyle(fontSize: 12, fontWeight: FontWeight.w700)),
                                  ),
                                if (hasMore)
                                  FilledButton.tonalIcon(
                                    onPressed: _loadEarlier,
                                    icon: const Icon(Icons.history_rounded, size: 15),
                                    label: const Text('加载更早上下文', style: TextStyle(fontSize: 12, fontWeight: FontWeight.w700)),
                                  ),
                                if (_filterMode != 0)
                                  OutlinedButton(
                                    onPressed: () => _switchFilterMode(0),
                                    child: const Text('查看全部上下文', style: TextStyle(fontSize: 12, fontWeight: FontWeight.w700)),
                                  ),
                              ],
                            ),
                          ],
                        ),
                      ),
                    ),
                  ),
                  if (session.isRunning)
                    Padding(
                      padding: const EdgeInsets.fromLTRB(14, 0, 14, 8),
                      child: _LiveOutputIndicator(
                        controller: widget.controller,
                        sessionKey: widget.initialSession.key,
                        fallbackActivity: session.activity,
                      ),
                    ),
                  if (files.isNotEmpty)
                    Padding(
                      padding: const EdgeInsets.fromLTRB(14, 0, 14, 10),
                      child: _buildFilesDiffCard(c, files),
                    ),
                ],
              )
            : _buildActivityList(
                c: c,
                session: session,
                items: displayItems,
                files: files,
                hasMore: hasMore,
              );

    return Container(
      height: sheetHeight,
      decoration: BoxDecoration(
        color: c.surface,
        borderRadius: const BorderRadius.vertical(top: Radius.circular(20)),
        border: Border(
          top: BorderSide(color: c.border),
          left: BorderSide(color: c.border),
          right: BorderSide(color: c.border),
        ),
      ),
      child: Column(
              children: [
                const SizedBox(height: 8),
                Container(
                  width: 36,
                  height: 4,
                  decoration: BoxDecoration(
                    color: c.border,
                    borderRadius: BorderRadius.circular(2),
                  ),
                ),
                Padding(
                  padding: const EdgeInsets.fromLTRB(16, 12, 12, 10),
                  child: Row(
                    children: [
                      ProviderIcon(source: session.source, label: session.label, size: 34),
                      const SizedBox(width: 10),
                      Expanded(
                        child: Column(
                          crossAxisAlignment: CrossAxisAlignment.start,
                          children: [
                            Text(
                              session.title,
                              maxLines: 1,
                              overflow: TextOverflow.ellipsis,
                              style: TextStyle(fontSize: 14.5, fontWeight: FontWeight.w800, color: c.text),
                            ),
                            const SizedBox(height: 3),
                            Row(
                              children: [
                                Flexible(
                                  child: Text(
                                    '${session.label} · ${session.clock}',
                                    maxLines: 1,
                                    overflow: TextOverflow.ellipsis,
                                    style: TextStyle(fontSize: 11.5, color: c.dim),
                                  ),
                                ),
                                const SizedBox(width: 6),
                                Container(
                                  padding: const EdgeInsets.symmetric(horizontal: 7, vertical: 2),
                                  decoration: BoxDecoration(
                                    color: pillBg,
                                    borderRadius: BorderRadius.circular(999),
                                  ),
                                  child: Text(
                                    session.state,
                                    style: TextStyle(fontSize: 10.5, fontWeight: FontWeight.w700, color: pillFg),
                                  ),
                                ),
                              ],
                            ),
                            if (session.project.isNotEmpty || session.model.isNotEmpty) ...[
                              const SizedBox(height: 5),
                              Wrap(
                                spacing: 5,
                                runSpacing: 4,
                                children: [
                                  if (session.project.isNotEmpty)
                                    _SessionMetaBadge(
                                      icon: Icons.folder_outlined,
                                      text: session.project,
                                      bg: c.surfaceSoft,
                                      border: c.borderSoft,
                                      fg: c.dim,
                                    ),
                                  if (session.model.isNotEmpty)
                                    _SessionMetaBadge(
                                      icon: Icons.auto_awesome_rounded,
                                      text: session.model,
                                      bg: c.purpleSoft,
                                      border: c.purple.withValues(alpha: 0.28),
                                      fg: c.purple,
                                    ),
                                ],
                              ),
                            ],
                          ],
                        ),
                      ),
                      IconButton(
                        tooltip: '刷新活动流',
                        onPressed: () => _load(silent: false),
                        icon: Icon(Icons.refresh_rounded, size: 20, color: c.blue),
                      ),
                    ],
                  ),
                ),
                Divider(height: 1, color: c.borderSoft),
                Padding(
                  padding: const EdgeInsets.fromLTRB(14, 8, 14, 8),
                  child: Row(
                    children: [
                      Expanded(
                        child: SingleChildScrollView(
                          scrollDirection: Axis.horizontal,
                          physics: const BouncingScrollPhysics(),
                          child: Row(
                            children: [
                              _buildFilterChip(c, 0, '全部上下文'),
                              const SizedBox(width: 6),
                              _buildFilterChip(c, 1, '仅对话'),
                              const SizedBox(width: 6),
                              _buildFilterChip(c, 2, '仅命令/工具'),
                            ],
                          ),
                        ),
                      ),
                      const SizedBox(width: 8),
                      _buildRemoteDesktopPill(c),
                    ],
                  ),
                ),
                Divider(height: 1, color: c.borderSoft),
                Expanded(
                  child: LayoutBuilder(
                    builder: (ctx, middleBox) {
                      final availH = middleBox.maxHeight;
                      return Column(
                        children: [
                          Expanded(
                            child: Stack(
                              children: [
                                Positioned.fill(
                                  child: RepaintBoundary(child: activityBody),
                                ),
                                if (_completionTrigger != null && canReply)
                                  Positioned.fill(
                                    child: LayoutBuilder(
                                      builder: (ctx, box) {
                                        if (box.maxHeight < 64) return const SizedBox.shrink();
                                        final panelMaxH = (box.maxHeight - 4).clamp(60.0, 290.0);
                                        return Stack(
                                          children: [
                                            Positioned.fill(
                                              child: GestureDetector(
                                                behavior: HitTestBehavior.translucent,
                                                onTap: () {
                                                  _completionDebounce?.cancel();
                                                  setState(() {
                                                    _dismissedCompletion = _completionTrigger;
                                                    _completionTrigger = null;
                                                    _completionLoading = false;
                                                  });
                                                },
                                              ),
                                            ),
                                            Positioned(
                                              left: 0,
                                              right: 0,
                                              bottom: 0,
                                              child: OrcaCompletionPanel(
                                                mode: _completionTrigger!.mode,
                                                query: _completionTrigger!.query,
                                                items: _completionItems,
                                                loading: _completionLoading,
                                                maxHeight: panelMaxH,
                                                onSelect: _applyCompletion,
                                                onDismiss: () {
                                                  _completionDebounce?.cancel();
                                                  setState(() {
                                                    _dismissedCompletion = _completionTrigger;
                                                    _completionTrigger = null;
                                                    _completionLoading = false;
                                                  });
                                                },
                                              ),
                                            ),
                                          ],
                                        );
                                      },
                                    ),
                                  ),
                              ],
                            ),
                          ),
                          if (_completionTrigger == null || !canReply) ...[
                            if (dockedPromptEntry != null && dockedPromptEntry.prompt != null)
                              AnimatedBuilder(
                                animation: Listenable.merge([
                                  _composerFocused,
                                  _promptInputFocused,
                                  NativeBridge.imeVisible,
                                ]),
                                builder: (_, _) {
                                  final imeOpen = NativeBridge.imeVisible.value;
                                  final composerEditing = _composerFocused.value;
                                  final promptEditing = _promptInputFocused.value;
                                  final trayReserve =
                                      mergedQueued.isNotEmpty && !promptEditing ? 46.0 : 0.0;
                                  final usableH =
                                      (availH - trayReserve).clamp(44.0, availH);
                                  final double dockMaxH;
                                  if (promptEditing) {
                                    dockMaxH = (usableH - 6).clamp(44.0, usableH);
                                  } else if (imeOpen) {
                                    dockMaxH = (usableH * 0.68).clamp(44.0, usableH);
                                  } else {
                                    dockMaxH = (usableH * 0.64)
                                        .clamp(160.0, 410.0)
                                        .clamp(44.0, usableH);
                                  }
                                  final activePrompt = dockedPromptEntry!.prompt!;
                                  final promptKey = '${activePrompt.itemId}#${activePrompt.revision}';
                                  return OrcaInteractivePromptDock(
                                    prompt: activePrompt,
                                    source: session.source,
                                    canReply: canReply,
                                    sending: _sending,
                                    maxHeight: dockMaxH,
                                    forceCollapsed: composerEditing || dockMaxH < 126.0,
                                    compactChrome: imeOpen || promptEditing || dockMaxH < 250.0,
                                    onInputFocusChanged: (focused) {
                                      if (mounted && _promptInputFocused.value != focused) {
                                        _promptInputFocused.value = focused;
                                      }
                                    },
                                    onRequestExpand: () {
                                      if (_replyFocus.hasFocus) _replyFocus.unfocus();
                                    },
                                    onSendSelection: (payload) => _sendReply(
                                      payload,
                                      steerNow: true,
                                      submittedPromptKey: promptKey,
                                    ),
                                    onSendStructuredSelection: (wire, display) => _sendReply(
                                      wire,
                                      steerNow: true,
                                      echoTextOverride: display,
                                      submittedPromptKey: promptKey,
                                    ),
                                    onOpenRemoteDesktop: _openRemoteDesktop,
                                  );
                                },
                              ),
                            if (mergedQueued.isNotEmpty)
                              AnimatedBuilder(
                                animation: Listenable.merge([
                                  NativeBridge.imeVisible,
                                  _promptInputFocused,
                                ]),
                                builder: (_, _) {
                                  if (_promptInputFocused.value || availH < 96) {
                                    return const SizedBox.shrink();
                                  }
                                  return OrcaQueuedMessagesTray(
                                    messages: mergedQueued,
                                    canReply: canReply,
                                    sending: _sending,
                                    sessionIsRunning: session.isRunning,
                                    isOrca: session.source == 'Orca',
                                    currentProvider: session.provider,
                                    compact: NativeBridge.imeVisible.value || availH < 240,
                                    onSendNow: (q) {
                                      if (q.managed && !q.optimistic) {
                                        unawaited(_runQueueAction('send_now', id: q.id));
                                      } else if (q.text.trim().isNotEmpty) {
                                        unawaited(_sendReply(q.text, steerNow: session.isRunning && session.source == 'Orca'));
                                      }
                                    },
                                    onSteerNative: (q) {
                                      if (q.text.trim().isNotEmpty) {
                                        unawaited(_runQueueAction('steer_text', text: q.text));
                                      }
                                    },
                                    onSendAll: () => unawaited(_runQueueAction('send_all')),
                                    onEditMessage: (q, newText) async {
                                      if (q.optimistic) {
                                        setState(() {
                                          final idx = _optimisticQueued.indexWhere((x) => x.id == q.id);
                                          if (idx >= 0) _optimisticQueued[idx] = _optimisticQueued[idx].copyWith(text: newText);
                                        });
                                      } else if (q.managed) {
                                        if (_snapshot != null) {
                                          setState(() {
                                            _snapshot = AiSessionActivitySnapshot(
                                              key: _snapshot!.key,
                                              source: _snapshot!.source,
                                              canReply: _snapshot!.canReply,
                                              replyHint: _snapshot!.replyHint,
                                              items: _snapshot!.items,
                                              files: _snapshot!.files,
                                              hasMore: _snapshot!.hasMore,
                                              suggestions: _snapshot!.suggestions,
                                              queued: _snapshot!.queued
                                                  .map((x) => x.id == q.id ? x.copyWith(text: newText) : x)
                                                  .toList(),
                                            );
                                          });
                                        }
                                        await _runQueueAction('edit', id: q.id, text: newText);
                                      }
                                    },
                                    onDeleteMessage: (q) {
                                      if (q.optimistic) {
                                        setState(() => _optimisticQueued.removeWhere((x) => x.id == q.id));
                                      } else if (q.managed) {
                                        if (_snapshot != null) {
                                          setState(() {
                                            _snapshot = AiSessionActivitySnapshot(
                                              key: _snapshot!.key,
                                              source: _snapshot!.source,
                                              canReply: _snapshot!.canReply,
                                              replyHint: _snapshot!.replyHint,
                                              items: _snapshot!.items,
                                              files: _snapshot!.files,
                                              hasMore: _snapshot!.hasMore,
                                              suggestions: _snapshot!.suggestions,
                                              queued: _snapshot!.queued.where((x) => x.id != q.id).toList(),
                                            );
                                          });
                                        }
                                        unawaited(_runQueueAction('delete', id: q.id));
                                      }
                                    },
                                    onReorderManaged: (orderedIds) => unawaited(
                                      _runQueueAction('reorder', orderedIds: orderedIds, showSuccessToast: false),
                                    ),
                                    onResumeQueue: () => unawaited(_runQueueAction('resume')),
                                    onClearAll: () => unawaited(_runQueueAction('clear_all')),
                                    onFillComposer: (txt) {
                                      _replyCtrl.value = TextEditingValue(
                                        text: txt,
                                        selection: TextSelection.collapsed(offset: txt.length),
                                      );
                                      _replyFocus.requestFocus();
                                    },
                                  );
                                },
                              ),
                          ],
                        ],
                      );
                    },
                  ),
                ),
                ValueListenableBuilder<bool>(
                  valueListenable: _promptInputFocused,
                  builder: (_, promptEditing, composerSection) {
                    if (promptEditing && dockedPromptEntry != null) {
                      return const SizedBox.shrink();
                    }
                    return composerSection!;
                  },
                  child: Column(
                    mainAxisSize: MainAxisSize.min,
                    crossAxisAlignment: CrossAxisAlignment.stretch,
                    children: [
                      Divider(height: 1, color: c.borderSoft),
                      Padding(
                        padding: const EdgeInsets.fromLTRB(14, 10, 14, 12),
                        child: Column(
                    crossAxisAlignment: CrossAxisAlignment.stretch,
                    children: [
                      if (canReply) ...[
                        if (_pendingAttachments.isNotEmpty) ...[
                          SizedBox(
                            height: 68,
                            child: ListView.separated(
                              scrollDirection: Axis.horizontal,
                              itemCount: _pendingAttachments.length,
                              separatorBuilder: (_, _) => const SizedBox(width: 8),
                              itemBuilder: (_, idx) {
                                final d = _pendingAttachments[idx];
                                final name = d.file.uri.pathSegments.isNotEmpty ? d.file.uri.pathSegments.last : '文件';
                                if (d.isImage) {
                                  final borderColor = d.error != null
                                      ? c.danger
                                      : d.pcPath != null
                                          ? c.mint.withValues(alpha: 0.85)
                                          : c.border;
                                  return GestureDetector(
                                    onTap: d.error != null
                                        ? () => _startPreUpload(d)
                                        : () => _openDraftImagePreview(d),
                                    child: SizedBox(
                                      width: 68,
                                      height: 68,
                                      child: Stack(
                                        clipBehavior: Clip.none,
                                        children: [
                                          Positioned.fill(
                                            child: Container(
                                              decoration: BoxDecoration(
                                                color: c.surfaceSoft,
                                                borderRadius: BorderRadius.circular(12),
                                                boxShadow: [
                                                  BoxShadow(
                                                    color: Colors.black.withValues(alpha: 0.06),
                                                    blurRadius: 4,
                                                    offset: const Offset(0, 1),
                                                  ),
                                                ],
                                              ),
                                              foregroundDecoration: BoxDecoration(
                                                borderRadius: BorderRadius.circular(12),
                                                border: Border.all(
                                                  color: borderColor,
                                                  width: 1.5,
                                                ),
                                              ),
                                              child: ClipRRect(
                                                borderRadius: BorderRadius.circular(11.5),
                                                child: Image.file(
                                                  d.file,
                                                  fit: BoxFit.cover,
                                                  errorBuilder: (_, _, _) => Container(
                                                    color: c.surfaceSoft,
                                                    child: Icon(Icons.image_outlined, size: 22, color: c.blue),
                                                  ),
                                                ),
                                              ),
                                            ),
                                          ),
                                          if (d.uploading)
                                            Positioned.fill(
                                              child: Container(
                                                decoration: BoxDecoration(
                                                  color: Colors.black.withValues(alpha: 0.45),
                                                  borderRadius: BorderRadius.circular(12),
                                                ),
                                                alignment: Alignment.center,
                                                child: SizedBox(
                                                  width: 22,
                                                  height: 22,
                                                  child: CircularProgressIndicator(
                                                    value: d.progress > 0.05 ? d.progress : null,
                                                    strokeWidth: 2.3,
                                                    color: Colors.white,
                                                  ),
                                                ),
                                              ),
                                            )
                                          else if (d.error != null)
                                            Positioned.fill(
                                              child: Container(
                                                decoration: BoxDecoration(
                                                  color: Colors.black.withValues(alpha: 0.58),
                                                  borderRadius: BorderRadius.circular(12),
                                                ),
                                                alignment: Alignment.center,
                                                child: const Column(
                                                  mainAxisSize: MainAxisSize.min,
                                                  children: [
                                                    Icon(Icons.refresh_rounded, size: 18, color: Colors.white),
                                                    Text('重试', style: TextStyle(fontSize: 10, color: Colors.white, fontWeight: FontWeight.w700)),
                                                  ],
                                                ),
                                              ),
                                            )
                                          else if (d.pcPath != null)
                                            Positioned(
                                              left: 5,
                                              bottom: 5,
                                              child: Container(
                                                width: 18,
                                                height: 18,
                                                decoration: BoxDecoration(
                                                  color: c.mint,
                                                  shape: BoxShape.circle,
                                                  border: Border.all(color: c.surface, width: 1.5),
                                                ),
                                                child: const Icon(Icons.check_rounded, size: 11, color: Colors.white),
                                              ),
                                            ),
                                          Positioned(
                                            top: 4,
                                            right: 4,
                                            child: GestureDetector(
                                              onTap: _sending
                                                  ? null
                                                  : () => setState(() => _pendingAttachments.removeAt(idx)),
                                              child: Container(
                                                width: 20,
                                                height: 20,
                                                decoration: BoxDecoration(
                                                  color: const Color(0xD90F172A),
                                                  shape: BoxShape.circle,
                                                  border: Border.all(color: Colors.white.withValues(alpha: 0.35), width: 1),
                                                ),
                                                child: const Icon(Icons.close_rounded, size: 13, color: Colors.white),
                                              ),
                                            ),
                                          ),
                                        ],
                                      ),
                                    ),
                                  );
                                }

                                return GestureDetector(
                                  onTap: d.error != null ? () => _startPreUpload(d) : null,
                                  child: Container(
                                    height: 64,
                                    padding: const EdgeInsets.fromLTRB(10, 6, 6, 6),
                                    decoration: BoxDecoration(
                                      color: c.surfaceSoft,
                                      borderRadius: BorderRadius.circular(11),
                                      border: Border.all(
                                        color: d.error != null
                                            ? c.danger
                                            : d.pcPath != null
                                                ? c.mint.withValues(alpha: 0.65)
                                                : c.border,
                                      ),
                                    ),
                                    child: Row(
                                      mainAxisSize: MainAxisSize.min,
                                      children: [
                                        if (d.uploading)
                                          SizedBox(
                                            width: 18,
                                            height: 18,
                                            child: CircularProgressIndicator(
                                              value: d.progress > 0.05 ? d.progress : null,
                                              strokeWidth: 2,
                                              color: c.blue,
                                            ),
                                          )
                                        else if (d.error != null)
                                          Icon(Icons.refresh_rounded, size: 18, color: c.danger)
                                        else if (d.pcPath != null)
                                          Icon(Icons.check_circle_rounded, size: 18, color: c.mint)
                                        else
                                          Icon(Icons.insert_drive_file_outlined, size: 18, color: c.blue),
                                        const SizedBox(width: 7),
                                        ConstrainedBox(
                                          constraints: const BoxConstraints(maxWidth: 120),
                                          child: Column(
                                            mainAxisAlignment: MainAxisAlignment.center,
                                            crossAxisAlignment: CrossAxisAlignment.start,
                                            children: [
                                              Text(
                                                name,
                                                maxLines: 1,
                                                overflow: TextOverflow.ellipsis,
                                                style: TextStyle(fontSize: 11.5, fontWeight: FontWeight.w700, color: c.text),
                                              ),
                                              const SizedBox(height: 2),
                                              Text(
                                                d.uploading
                                                    ? '预上传 ${(d.progress * 100).round()}%'
                                                    : d.error != null
                                                        ? '点击重试'
                                                        : '已就绪',
                                                style: TextStyle(
                                                  fontSize: 10,
                                                  color: d.error != null ? c.danger : c.dim,
                                                ),
                                              ),
                                            ],
                                          ),
                                        ),
                                        InkWell(
                                          borderRadius: BorderRadius.circular(999),
                                          onTap: _sending
                                              ? null
                                              : () => setState(() => _pendingAttachments.removeAt(idx)),
                                          child: Padding(
                                            padding: const EdgeInsets.all(4),
                                            child: Icon(Icons.close_rounded, size: 15, color: c.dim),
                                          ),
                                        ),
                                      ],
                                    ),
                                  ),
                                );
                              },
                            ),
                          ),
                          const SizedBox(height: 8),
                        ],
                        Row(
                          crossAxisAlignment: CrossAxisAlignment.end,
                          children: [
                            SizedBox(
                              width: 40,
                              height: 40,
                              child: IconButton(
                                tooltip: '添加图片或文件',
                                onPressed: _sending ? null : _showAttachPicker,
                                padding: EdgeInsets.zero,
                                style: IconButton.styleFrom(
                                  tapTargetSize: MaterialTapTargetSize.shrinkWrap,
                                  minimumSize: const Size(40, 40),
                                  backgroundColor: _pendingAttachments.isNotEmpty ? c.surfacePill : c.surfaceSoft,
                                  foregroundColor: _pendingAttachments.isNotEmpty ? c.blue : c.dim,
                                  shape: RoundedRectangleBorder(
                                    borderRadius: BorderRadius.circular(10),
                                    side: BorderSide(color: _pendingAttachments.isNotEmpty ? c.blue.withValues(alpha: 0.4) : c.border),
                                  ),
                                ),
                                icon: const Icon(Icons.add_rounded, size: 20),
                              ),
                            ),
                            const SizedBox(width: 8),
                            Expanded(
                              child: Builder(
                                builder: (_) {
                                  final ghostText = (!_hasDraftText &&
                                          _pendingAttachments.isEmpty &&
                                          suggestions.isNotEmpty)
                                      ? suggestions.first
                                      : null;
                                  final isDark = Theme.of(context).brightness == Brightness.dark;
                                  return Container(
                                    constraints: const BoxConstraints(minHeight: 40),
                                    alignment: Alignment.center,
                                    padding: EdgeInsets.fromLTRB(12, 0, ghostText != null ? 6 : 12, 0),
                                    decoration: BoxDecoration(
                                      color: c.surfaceSoft,
                                      borderRadius: BorderRadius.circular(10),
                                      border: Border.all(color: c.border),
                                    ),
                                    child: Row(
                                      crossAxisAlignment: CrossAxisAlignment.center,
                                      children: [
                                        Expanded(
                                          child: TextField(
                                            controller: _replyCtrl,
                                            focusNode: _replyFocus,
                                            enabled: !_sending,
                                            keyboardType: TextInputType.multiline,
                                            textInputAction: TextInputAction.newline,
                                            minLines: 1,
                                            maxLines: 5,
                                            style: TextStyle(fontSize: 13, height: 1.4, color: c.text),
                                            decoration: InputDecoration(
                                              hintText: ghostText,
                                              hintMaxLines: 1,
                                              hintStyle: TextStyle(
                                                fontSize: 13,
                                                height: 1.4,
                                                color: c.dim.withValues(alpha: 0.68),
                                              ),
                                              isDense: true,
                                              border: InputBorder.none,
                                              contentPadding: const EdgeInsets.symmetric(vertical: 8),
                                            ),
                                          ),
                                        ),
                                        if (ghostText != null) ...[
                                          const SizedBox(width: 4),
                                          Tooltip(
                                            message: '填入联想内容',
                                            child: Material(
                                              color: c.blue.withValues(alpha: isDark ? 0.20 : 0.12),
                                              borderRadius: BorderRadius.circular(8),
                                              child: InkWell(
                                                borderRadius: BorderRadius.circular(8),
                                                onTap: _sending
                                                    ? null
                                                    : () {
                                                        NativeBridge.haptic(MicroHaptic.tap);
                                                        _replyCtrl.value = TextEditingValue(
                                                          text: ghostText,
                                                          selection: TextSelection.collapsed(
                                                            offset: ghostText.length,
                                                          ),
                                                        );
                                                        _replyFocus.requestFocus();
                                                      },
                                                child: SizedBox(
                                                  width: 26,
                                                  height: 26,
                                                  child: Center(
                                                    child: CustomPaint(
                                                      size: const Size(14, 14),
                                                      painter: _SparkleStarPainter(c.blue),
                                                    ),
                                                  ),
                                                ),
                                              ),
                                            ),
                                          ),
                                        ],
                                      ],
                                    ),
                                  );
                                },
                              ),
                            ),
                            if (session.isWaiting && dockedPromptEntry == null) ...[
                              const SizedBox(width: 6),
                              SizedBox(
                                width: 40,
                                height: 40,
                                child: IconButton(
                                  tooltip: '去远程桌面点选',
                                  onPressed: _openRemoteDesktop,
                                  padding: EdgeInsets.zero,
                                  style: IconButton.styleFrom(
                                    tapTargetSize: MaterialTapTargetSize.shrinkWrap,
                                    minimumSize: const Size(40, 40),
                                    backgroundColor: c.amberSoft,
                                    foregroundColor: c.amber,
                                    shape: RoundedRectangleBorder(
                                      borderRadius: BorderRadius.circular(10),
                                      side: BorderSide(color: c.amber.withValues(alpha: 0.4)),
                                    ),
                                  ),
                                  icon: const Icon(Icons.desktop_windows_rounded, size: 18),
                                ),
                              ),
                            ],
                            const SizedBox(width: 8),
                            SizedBox(
                              height: 40,
                              child: FilledButton(
                                style: FilledButton.styleFrom(
                                  tapTargetSize: MaterialTapTargetSize.shrinkWrap,
                                  minimumSize: const Size(62, 40),
                                  backgroundColor: c.blue,
                                  padding: const EdgeInsets.symmetric(horizontal: 15),
                                  shape: RoundedRectangleBorder(borderRadius: BorderRadius.circular(10)),
                                ),
                                onPressed: _sending
                                    ? null
                                    : () => _sendReply(_replyCtrl.text, forceQueue: session.isRunning),
                                onLongPress: _sending || !session.isRunning || session.source != 'Orca'
                                    ? null
                                    : () => _sendReply(_replyCtrl.text, steerNow: true),
                                child: Text(
                                  _sending
                                      ? (_pendingAttachments.isNotEmpty ? '上传中' : '发送中')
                                      : (session.isRunning ? '排队' : '发送'),
                                  style: const TextStyle(fontSize: 13, fontWeight: FontWeight.w700),
                                ),
                              ),
                            ),
                          ],
                        ),
                      ] else ...[
                        Row(
                          children: [
                            Expanded(
                              child: Text(
                                snap?.replyHint ?? '当前来源仅支持只读查看实时命令流；如需确认操作请切远程桌面。',
                                style: TextStyle(fontSize: 11.5, color: c.dim),
                              ),
                            ),
                            if (session.isWaiting || session.isRunning) ...[
                              const SizedBox(width: 8),
                              FilledButton.tonalIcon(
                                style: FilledButton.styleFrom(
                                  visualDensity: VisualDensity.compact,
                                  padding: const EdgeInsets.symmetric(horizontal: 10, vertical: 6),
                                ),
                                onPressed: _openRemoteDesktop,
                                icon: const Icon(Icons.desktop_windows_rounded, size: 15),
                                label: const Text('远程桌面', style: TextStyle(fontSize: 12, fontWeight: FontWeight.w700)),
                              ),
                            ],
                          ],
                        ),
                      ],
                    ],
                  ),
                ),
                    ],
                  ),
                ),
                const KeyboardInsetSpacer(),
              ],
            ),
          );
  }

  Widget _buildActivityList({
    required MobileHubColors c,
    required AiSessionRow session,
    required List<AiSessionActivityEntry> items,
    required List<AiSessionFileDiff> files,
    required bool hasMore,
  }) {
    final bool hasFiles = files.isNotEmpty;
    final bool hasLive = session.isRunning;
    final bool hasHistoryFooter = hasMore || items.length >= 40;
    final int totalCount = (hasFiles ? 1 : 0) + (hasLive ? 1 : 0) + items.length + (hasHistoryFooter ? 1 : 0);

    final itemKeys = <ValueKey<String>>[];
    final seenCounts = <String, int>{};
    for (final e in items) {
      final base = '${e.kind}|${e.timestamp}|${e.title}|${e.prompt?.itemId ?? ''}';
      final n = seenCounts[base] ?? 0;
      seenCounts[base] = n + 1;
      itemKeys.add(ValueKey<String>('entry:$base#$n'));
    }
    final keyToRevIdx = <Key, int>{};
    int nextRev = 0;
    if (hasFiles) keyToRevIdx[const ValueKey<String>('activity_files')] = nextRev++;
    if (hasLive) keyToRevIdx[const ValueKey<String>('activity_live')] = nextRev++;
    for (int i = items.length - 1; i >= 0; i--) {
      keyToRevIdx[itemKeys[i]] = nextRev++;
    }
    if (hasHistoryFooter) keyToRevIdx[const ValueKey<String>('activity_footer')] = nextRev++;

    return ListView.builder(
      controller: _scrollCtrl,
      reverse: true,
      cacheExtent: 640,
      padding: const EdgeInsets.fromLTRB(14, 12, 14, 12),
      itemCount: totalCount,
      findChildIndexCallback: (key) => keyToRevIdx[key],
      itemBuilder: (context, revIdx) {
        int cursor = revIdx;
        if (hasFiles) {
          if (cursor == 0) {
            return RepaintBoundary(
              key: const ValueKey<String>('activity_files'),
              child: Padding(
                padding: EdgeInsets.only(top: (items.isNotEmpty || hasLive) ? 10 : 0),
                child: _buildFilesDiffCard(c, files),
              ),
            );
          }
          cursor--;
        }
        if (hasLive) {
          if (cursor == 0) {
            return RepaintBoundary(
              key: const ValueKey<String>('activity_live'),
              child: Padding(
                padding: EdgeInsets.only(top: items.isNotEmpty ? 8 : 0),
                child: _LiveOutputIndicator(
                  controller: widget.controller,
                  sessionKey: widget.initialSession.key,
                  fallbackActivity: session.activity,
                ),
              ),
            );
          }
          cursor--;
        }
        if (cursor < items.length) {
          final itemIdx = items.length - 1 - cursor;
          final entry = items[itemIdx];
          return RepaintBoundary(
            key: itemKeys[itemIdx],
            child: Padding(
              padding: EdgeInsets.only(top: itemIdx > 0 ? 9 : 0),
              child: _buildEntryCard(c, entry),
            ),
          );
        }
        return Padding(
          key: const ValueKey<String>('activity_footer'),
          padding: const EdgeInsets.only(bottom: 10),
          child: Center(
            child: hasMore
                ? InkWell(
                    borderRadius: BorderRadius.circular(999),
                    onTap: _loadingMore ? null : _loadEarlier,
                    child: Container(
                      padding: const EdgeInsets.symmetric(horizontal: 12, vertical: 6),
                      decoration: BoxDecoration(
                        color: c.surfaceSoft,
                        borderRadius: BorderRadius.circular(999),
                        border: Border.all(color: c.border),
                      ),
                      child: Row(
                        mainAxisSize: MainAxisSize.min,
                        children: [
                          if (_loadingMore) ...[
                            SizedBox(
                              width: 12,
                              height: 12,
                              child: CircularProgressIndicator(strokeWidth: 1.8, color: c.blue),
                            ),
                            const SizedBox(width: 6),
                          ] else ...[
                            Icon(Icons.history_rounded, size: 14, color: c.blue),
                            const SizedBox(width: 5),
                          ],
                          Text(
                            _loadingMore ? '正在加载更早上下文…' : '加载更早上下文',
                            style: TextStyle(fontSize: 11.5, fontWeight: FontWeight.w700, color: c.blue),
                          ),
                        ],
                      ),
                    ),
                  )
                : Text(
                    '已显示全部历史上下文',
                    style: TextStyle(fontSize: 11, color: c.dim),
                  ),
          ),
        );
      },
    );
  }

  Widget _buildFilesDiffCard(MobileHubColors c, List<AiSessionFileDiff> files) {
    final totalAdded = files.fold<int>(0, (sum, f) => sum + f.added);
    final totalRemoved = files.fold<int>(0, (sum, f) => sum + f.removed);

    return Container(
      decoration: BoxDecoration(
        color: c.surfaceSoft,
        borderRadius: BorderRadius.circular(14),
        border: Border.all(color: c.border),
      ),
      clipBehavior: Clip.antiAlias,
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.stretch,
        children: [
          InkWell(
            onTap: () {
              NativeBridge.haptic(MicroHaptic.tap);
              setState(() => _filesCollapsed = !_filesCollapsed);
            },
            child: Padding(
              padding: const EdgeInsets.symmetric(horizontal: 13, vertical: 11),
              child: Row(
                children: [
                  Text(
                    '${files.length} 个已更改的文件',
                    style: TextStyle(fontSize: 13, fontWeight: FontWeight.w800, color: c.text),
                  ),
                  if (totalAdded > 0) ...[
                    const SizedBox(width: 8),
                    Text(
                      '+$totalAdded',
                      style: TextStyle(fontSize: 12.5, fontWeight: FontWeight.w800, color: c.mint),
                    ),
                  ],
                  if (totalRemoved > 0) ...[
                    const SizedBox(width: 6),
                    Text(
                      '-$totalRemoved',
                      style: TextStyle(fontSize: 12.5, fontWeight: FontWeight.w800, color: c.danger),
                    ),
                  ],
                  const Spacer(),
                  Icon(
                    _filesCollapsed ? Icons.keyboard_arrow_down_rounded : Icons.keyboard_arrow_up_rounded,
                    size: 19,
                    color: c.dim,
                  ),
                ],
              ),
            ),
          ),
          if (!_filesCollapsed)
            ...files.map((f) {
              final expanded = _expandedFiles.contains(f.path);
              return Column(
                crossAxisAlignment: CrossAxisAlignment.stretch,
                children: [
                  Divider(height: 1, color: c.borderSoft),
                  InkWell(
                    onTap: () {
                      NativeBridge.haptic(MicroHaptic.tap);
                      setState(() {
                        if (!_expandedFiles.add(f.path)) {
                          _expandedFiles.remove(f.path);
                        }
                      });
                    },
                    child: Padding(
                      padding: const EdgeInsets.symmetric(horizontal: 13, vertical: 10),
                      child: Row(
                        children: [
                          Text(
                            f.fileName,
                            style: TextStyle(fontSize: 12.5, fontWeight: FontWeight.w700, color: c.text),
                          ),
                          const SizedBox(width: 7),
                          Expanded(
                            child: Text(
                              f.path,
                              maxLines: 1,
                              overflow: TextOverflow.ellipsis,
                              style: TextStyle(fontSize: 11.5, color: c.dim),
                            ),
                          ),
                          if (f.added > 0) ...[
                            const SizedBox(width: 6),
                            Text(
                              '+${f.added}',
                              style: TextStyle(fontSize: 12, fontWeight: FontWeight.w700, color: c.mint),
                            ),
                          ],
                          if (f.removed > 0) ...[
                            const SizedBox(width: 5),
                            Text(
                              '-${f.removed}',
                              style: TextStyle(fontSize: 12, fontWeight: FontWeight.w700, color: c.danger),
                            ),
                          ],
                          const SizedBox(width: 4),
                          Icon(
                            expanded ? Icons.keyboard_arrow_down_rounded : Icons.chevron_right_rounded,
                            size: 17,
                            color: c.dim,
                          ),
                        ],
                      ),
                    ),
                  ),
                  if (expanded) _buildInlineDiffViewer(c, f),
                ],
              );
            }),
        ],
      ),
    );
  }

  Widget _buildInlineDiffViewer(MobileHubColors c, AiSessionFileDiff file) {
    if (file.diffText.isEmpty) {
      return Container(
        color: const Color(0xFF0E0E11),
        padding: const EdgeInsets.symmetric(horizontal: 12, vertical: 10),
        child: const Text(
          '该来源仅记录了变更路径，未包含行级差异。',
          style: TextStyle(fontSize: 11.5, color: Color(0xFF909098)),
        ),
      );
    }
    final lines = file.diffText.split('\n');
    return Container(
      color: const Color(0xFF0E0E11),
      padding: const EdgeInsets.only(top: 6, bottom: 8),
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.stretch,
        children: [
          Stack(
            children: [
              Column(
                crossAxisAlignment: CrossAxisAlignment.stretch,
                children: lines.map((line) {
                  if (line == '...') {
                    return const Padding(
                      padding: EdgeInsets.symmetric(vertical: 3),
                      child: Center(
                        child: Text(
                          '···',
                          style: TextStyle(fontFamily: 'monospace', fontSize: 11, color: Color(0xFF6C6C75)),
                        ),
                      ),
                    );
                  }
                  final isAdd = line.startsWith('+ ');
                  final isDel = line.startsWith('- ');
                  final bg = isAdd
                      ? const Color(0xFF11291E)
                      : isDel
                          ? const Color(0xFF32171D)
                          : Colors.transparent;
                  final gutter = isAdd ? '+' : isDel ? '-' : ' ';
                  final gutterColor = isAdd
                      ? const Color(0xFF4ADE80)
                      : isDel
                          ? const Color(0xFFF87171)
                          : const Color(0xFF6C6C75);
                  final codeColor = isAdd
                      ? const Color(0xFFDCFCE7)
                      : isDel
                          ? const Color(0xFFFEE2E2)
                          : const Color(0xFFD4D4DC);
                  final body = line.length >= 2 ? line.substring(2) : line;

                  return Container(
                    color: bg,
                    padding: const EdgeInsets.symmetric(horizontal: 10, vertical: 1.5),
                    child: Row(
                      crossAxisAlignment: CrossAxisAlignment.start,
                      children: [
                        SizedBox(
                          width: 14,
                          child: Text(
                            gutter,
                            style: TextStyle(
                              fontFamily: 'monospace',
                              fontSize: 11.5,
                              height: 1.45,
                              fontWeight: FontWeight.w700,
                              color: gutterColor,
                            ),
                          ),
                        ),
                        Expanded(
                          child: SelectableText(
                            body,
                            style: TextStyle(
                              fontFamily: 'monospace',
                              fontSize: 11.5,
                              height: 1.45,
                              color: codeColor,
                            ),
                          ),
                        ),
                      ],
                    ),
                  );
                }).toList(),
              ),
              Positioned(
                top: 2,
                right: 8,
                child: InkWell(
                  borderRadius: BorderRadius.circular(6),
                  onTap: () {
                    Clipboard.setData(ClipboardData(text: file.diffText));
                    NativeBridge.haptic(MicroHaptic.tap);
                    AppToast.show('已复制差异代码');
                  },
                  child: Container(
                    padding: const EdgeInsets.all(5),
                    decoration: BoxDecoration(
                      color: const Color(0xCC222228),
                      borderRadius: BorderRadius.circular(6),
                      border: Border.all(color: const Color(0xFF34343C)),
                    ),
                    child: const Icon(Icons.copy_rounded, size: 14, color: Color(0xFFD4D4DC)),
                  ),
                ),
              ),
            ],
          ),
        ],
      ),
    );
  }

  void _switchFilterMode(int mode) {
    if (_filterMode == mode) return;
    NativeBridge.haptic(MicroHaptic.tap);
    setState(() {
      _filterMode = mode;
      _currentLimit = 45;
      _autoExpandAttempts = 0;
      _loading = true;
      _snapshot = null;
    });
    unawaited(widget.controller.setAiContextFilter(mode));
    unawaited(_load(silent: false, scrollBottom: true, force: true));
  }

  Widget _buildFilterChip(MobileHubColors c, int mode, String label) {
    final active = _filterMode == mode;
    return InkWell(
      borderRadius: BorderRadius.circular(999),
      onTap: () => _switchFilterMode(mode),
      child: Container(
        padding: const EdgeInsets.symmetric(horizontal: 10, vertical: 5),
        decoration: BoxDecoration(
          color: active ? c.blue : c.surfaceSoft,
          borderRadius: BorderRadius.circular(999),
          border: Border.all(color: active ? c.blue : c.border),
        ),
        child: Text(
          label,
          style: TextStyle(
            fontSize: 11.5,
            fontWeight: FontWeight.w700,
            color: active ? Colors.white : c.dim,
          ),
        ),
      ),
    );
  }

  Widget _buildRemoteDesktopPill(MobileHubColors c) {
    final isDark = Theme.of(context).brightness == Brightness.dark;
    return InkWell(
      borderRadius: BorderRadius.circular(999),
      onTap: () {
        NativeBridge.haptic(MicroHaptic.tap);
        _openRemoteDesktop();
      },
      child: Container(
        padding: const EdgeInsets.symmetric(horizontal: 10, vertical: 5),
        decoration: BoxDecoration(
          color: c.blue.withValues(alpha: isDark ? 0.18 : 0.10),
          borderRadius: BorderRadius.circular(999),
          border: Border.all(
            color: c.blue.withValues(alpha: isDark ? 0.36 : 0.28),
          ),
        ),
        child: Row(
          mainAxisSize: MainAxisSize.min,
          children: [
            Icon(Icons.desktop_windows_rounded, size: 13.5, color: c.blue),
            const SizedBox(width: 4),
            Text(
              '远控',
              style: TextStyle(
                fontSize: 11.5,
                fontWeight: FontWeight.w700,
                color: c.blue,
              ),
            ),
          ],
        ),
      ),
    );
  }

  Future<void> _handleMarkdownLinkTap(
    String label,
    String rawUrl,
  ) async {
    NativeBridge.haptic(MicroHaptic.tap);
    final localPath = resolveLocalFileUrlOrPath(rawUrl);
    if (localPath != null && localPath.isNotEmpty) {
      if (isLocalHtmlPath(localPath)) {
        final cached = widget.controller.getCachedAiSessionVisual(widget.initialSession.key, localPath);
        final visual = cached ??
            await widget.controller.fetchAiSessionVisual(widget.initialSession.key, localPath);
        if (!mounted) return;
        if (visual != null && visual.ok && visual.html.isNotEmpty) {
          openOrcaVisualFullscreen(
            context,
            title: label.isNotEmpty ? label : _fileNameOfPath(localPath),
            html: visual.html,
          );
        } else {
          AppToast.show(
            visual?.error.isNotEmpty == true ? visual!.error : '无法读取该网页预览',
            kind: AppToastKind.error,
          );
        }
        return;
      }
      if (_looksLikeImagePath(localPath)) {
        _openContextImageGallery(localPath);
        return;
      }
      if (!mounted) return;
      showModalBottomSheet<void>(
        context: context,
        isScrollControlled: true,
        backgroundColor: Colors.transparent,
        builder: (ctx) => _AttachmentFilePreviewSheet(
          controller: widget.controller,
          pcPath: localPath,
          fileName: _fileNameOfPath(localPath),
          knownSize: 0,
        ),
      );
      return;
    }

    await Clipboard.setData(ClipboardData(text: rawUrl));
    AppToast.show('已复制链接');
  }

  Widget _buildEntryCard(
    MobileHubColors c,
    AiSessionActivityEntry e,
  ) {
    final bool isUser = e.kind == 'user';
    final bool isCmd = e.kind == 'command';
    final bool isEdit = e.kind == 'edit';
    final bool isQ = e.kind == 'question';
    final bool isMsg = e.kind == 'message';
    final ts = _formatTime(e.timestamp);
    final copyPayload = e.output.isEmpty ? e.detail : '${e.detail}\n${e.output}';

    if (isUser) {
      final (attachPaths, cleanBody) = _splitUserAttachments(e.detail);
      return Align(
        alignment: Alignment.centerRight,
        child: ConstrainedBox(
          constraints: BoxConstraints(maxWidth: MediaQuery.sizeOf(context).width * 0.82),
          child: Container(
            padding: const EdgeInsets.fromLTRB(12, 9, 12, 9),
            decoration: BoxDecoration(
              color: c.surfacePill,
              borderRadius: const BorderRadius.only(
                topLeft: Radius.circular(14),
                topRight: Radius.circular(14),
                bottomLeft: Radius.circular(14),
                bottomRight: Radius.circular(4),
              ),
              border: Border.all(color: c.blue.withValues(alpha: 0.35)),
            ),
            child: Column(
              crossAxisAlignment: CrossAxisAlignment.start,
              children: [
                Row(
                  mainAxisSize: MainAxisSize.min,
                  children: [
                    Container(
                      padding: const EdgeInsets.symmetric(horizontal: 6, vertical: 1.5),
                      decoration: BoxDecoration(
                        color: c.blue,
                        borderRadius: BorderRadius.circular(5),
                      ),
                      child: const Text('我', style: TextStyle(fontSize: 10, fontWeight: FontWeight.w700, color: Colors.white)),
                    ),
                    if (ts.isNotEmpty) ...[
                      const SizedBox(width: 6),
                      Text(ts, style: TextStyle(fontSize: 10, color: c.dim)),
                    ],
                    if (copyPayload.isNotEmpty)
                      InkWell(
                        borderRadius: BorderRadius.circular(6),
                        onTap: () {
                          Clipboard.setData(ClipboardData(text: cleanBody.isNotEmpty ? cleanBody : copyPayload));
                          NativeBridge.haptic(MicroHaptic.tap);
                          AppToast.show('已复制');
                        },
                        child: Padding(
                          padding: const EdgeInsets.only(left: 8),
                          child: Icon(Icons.copy_rounded, size: 14.5, color: c.dim),
                        ),
                      ),
                  ],
                ),
                if (attachPaths.isNotEmpty) ...[
                  const SizedBox(height: 7),
                  Wrap(
                    spacing: 6,
                    runSpacing: 6,
                    children: attachPaths
                        .map((p) => _SessionAttachmentPreviewTile(
                              controller: widget.controller,
                              pcPath: p,
                              sessionKey: widget.initialSession.key,
                              onOpenImage: () => _openContextImageGallery(p),
                            ))
                        .toList(),
                  ),
                ],
                if (cleanBody.isNotEmpty) ...[
                  const SizedBox(height: 6),
                  SelectableText(
                    cleanBody,
                    style: TextStyle(fontSize: 13, height: 1.48, color: c.text),
                  ),
                ],
              ],
            ),
          ),
        ),
      );
    }

    if (isMsg) {
      final hb = formatCodexHeartbeatDisplay(e.title, e.detail);
      final extraTitle = hb.badge;
      final isHeartbeat = extraTitle == '定时巡检' || extraTitle == '静默巡检';
      final displayDetail = hb.body;
      final msgCopyText = displayDetail.isNotEmpty ? displayDetail : copyPayload;
      return Container(
        padding: const EdgeInsets.fromLTRB(12, 10, 12, 11),
        decoration: BoxDecoration(
          color: hb.silentHeartbeat ? c.surfaceSoft : c.surface,
          borderRadius: BorderRadius.circular(13),
          border: Border.all(
            color: hb.silentHeartbeat
                ? c.borderSoft
                : isHeartbeat
                    ? c.mint.withValues(alpha: 0.35)
                    : c.border,
          ),
        ),
        child: Column(
          crossAxisAlignment: CrossAxisAlignment.start,
          children: [
            Row(
              children: [
                Container(
                  padding: const EdgeInsets.symmetric(horizontal: 6, vertical: 2),
                  decoration: BoxDecoration(color: c.surfacePill, borderRadius: BorderRadius.circular(5)),
                  child: Text('AI', style: TextStyle(fontSize: 10.5, fontWeight: FontWeight.w800, color: c.blue)),
                ),
                if (isHeartbeat) ...[
                  const SizedBox(width: 6),
                  Container(
                    padding: const EdgeInsets.symmetric(horizontal: 6.5, vertical: 2),
                    decoration: BoxDecoration(
                      color: hb.silentHeartbeat ? c.surface : c.mintSoft,
                      borderRadius: BorderRadius.circular(5),
                      border: hb.silentHeartbeat ? Border.all(color: c.borderSoft) : null,
                    ),
                    child: Row(
                      mainAxisSize: MainAxisSize.min,
                      children: [
                        Icon(
                          hb.silentHeartbeat ? Icons.notifications_off_outlined : Icons.schedule_rounded,
                          size: 11,
                          color: hb.silentHeartbeat ? c.dim : c.mint,
                        ),
                        const SizedBox(width: 3.5),
                        Text(
                          extraTitle,
                          style: TextStyle(
                            fontSize: 10.5,
                            fontWeight: FontWeight.w700,
                            color: hb.silentHeartbeat ? c.dim : c.mint,
                          ),
                        ),
                      ],
                    ),
                  ),
                  const Spacer(),
                ] else if (extraTitle.isNotEmpty) ...[
                  const SizedBox(width: 7),
                  Expanded(
                    child: Text(
                      extraTitle,
                      maxLines: 1,
                      overflow: TextOverflow.ellipsis,
                      style: TextStyle(fontSize: 12, fontWeight: FontWeight.w700, color: c.dim),
                    ),
                  ),
                ] else
                  const Spacer(),
                if (ts.isNotEmpty)
                  Text(ts, style: TextStyle(fontSize: 10.5, color: c.dim)),
                if (msgCopyText.isNotEmpty)
                  InkWell(
                    borderRadius: BorderRadius.circular(6),
                    onTap: () {
                      Clipboard.setData(ClipboardData(text: msgCopyText));
                      NativeBridge.haptic(MicroHaptic.tap);
                      AppToast.show('已复制');
                    },
                    child: Padding(
                      padding: const EdgeInsets.only(left: 6),
                      child: Icon(Icons.copy_rounded, size: 15, color: c.dim),
                    ),
                  ),
              ],
            ),
            if (displayDetail.isNotEmpty) ...[
              const SizedBox(height: 7),
              MiniMarkdown(
                data: displayDetail,
                fontSize: 13,
                lineHeight: 1.52,
                onTapLink: (label, url) => _handleMarkdownLinkTap(label, url),
                imageBuilder: (pcPath, alt) => _SessionAttachmentPreviewTile(
                  key: ValueKey('ai_img_$pcPath'),
                  controller: widget.controller,
                  pcPath: pcPath,
                  sessionKey: widget.initialSession.key,
                  wide: true,
                  caption: alt,
                  onOpenImage: () => _openContextImageGallery(pcPath),
                ),
                visualBuilder: (file, title) => OrcaVisualCard(
                  key: ValueKey('orca_visual_${widget.initialSession.key}_$file'),
                  controller: widget.controller,
                  sessionKey: widget.initialSession.key,
                  fileName: file,
                  title: title,
                ),
              ),
            ],
          ],
        ),
      );
    }

    if (e.prompt != null) {
      return OrcaResolvedPromptCard(
        prompt: e.prompt!,
        timestampText: ts,
        fallbackDetail: e.detail,
        fallbackOutput: e.output,
      );
    }

    final String tag = isCmd
        ? '命令'
        : isEdit
            ? '文件'
            : isQ
                ? '待确认'
                : '工具';
    final Color tagBg = isCmd
        ? const Color(0xFF0E0E11)
        : isEdit
            ? c.mintSoft
            : isQ
                ? c.amberSoft
                : c.surfacePill;
    final Color tagFg = isCmd
        ? const Color(0xFF7DD3FC)
        : isEdit
            ? c.mint
            : isQ
                ? c.amber
                : c.blue;

    return Container(
      padding: const EdgeInsets.all(11),
      decoration: BoxDecoration(
        color: c.surfaceSoft,
        borderRadius: BorderRadius.circular(12),
        border: Border.all(color: e.status == 'waiting' ? c.amber : c.borderSoft),
      ),
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          Row(
            children: [
              Container(
                padding: const EdgeInsets.symmetric(horizontal: 6, vertical: 2),
                decoration: BoxDecoration(color: tagBg, borderRadius: BorderRadius.circular(5)),
                child: Text(tag, style: TextStyle(fontSize: 10.5, fontWeight: FontWeight.w700, color: tagFg)),
              ),
              const SizedBox(width: 7),
              Expanded(
                child: Text(
                  e.title,
                  maxLines: 1,
                  overflow: TextOverflow.ellipsis,
                  style: TextStyle(fontSize: 12.5, fontWeight: FontWeight.w700, color: c.text),
                ),
              ),
              if (e.status == 'running')
                Padding(
                  padding: const EdgeInsets.only(right: 6),
                  child: Text('执行中', style: TextStyle(fontSize: 10.5, fontWeight: FontWeight.w700, color: c.blue)),
                ),
              if (ts.isNotEmpty)
                Text(ts, style: TextStyle(fontSize: 10.5, color: c.dim)),
              if (copyPayload.isNotEmpty)
                InkWell(
                  borderRadius: BorderRadius.circular(6),
                  onTap: () {
                    Clipboard.setData(ClipboardData(text: copyPayload));
                    NativeBridge.haptic(MicroHaptic.tap);
                    AppToast.show('已复制');
                  },
                  child: Padding(
                    padding: const EdgeInsets.only(left: 6),
                    child: Icon(Icons.copy_rounded, size: 15, color: c.dim),
                  ),
                ),
            ],
          ),
          if (e.detail.isNotEmpty) ...[
            const SizedBox(height: 6),
            if (isCmd)
              Container(
                width: double.infinity,
                padding: const EdgeInsets.symmetric(horizontal: 10, vertical: 8),
                decoration: BoxDecoration(
                  color: const Color(0xFF0E0E11),
                  borderRadius: BorderRadius.circular(8),
                ),
                child: SelectableText(
                  '\$ ${e.detail}',
                  style: const TextStyle(
                    fontFamily: 'monospace',
                    fontSize: 11.5,
                    height: 1.45,
                    color: Color(0xFFEAEAEF),
                  ),
                ),
              )
            else if (isQ)
              MiniMarkdown(
                data: e.detail,
                fontSize: 12.5,
                lineHeight: 1.48,
                onTapLink: (label, url) => _handleMarkdownLinkTap(label, url),
                visualBuilder: (file, title) => OrcaVisualCard(
                  key: ValueKey('orca_visual_${widget.initialSession.key}_$file'),
                  controller: widget.controller,
                  sessionKey: widget.initialSession.key,
                  fileName: file,
                  title: title,
                ),
              )
            else
              SelectableText(
                e.detail,
                style: TextStyle(fontSize: 12, height: 1.45, color: c.text),
              ),
          ],
          if (e.output.isNotEmpty) ...[
            const SizedBox(height: 6),
            Container(
              width: double.infinity,
              padding: const EdgeInsets.symmetric(horizontal: 9, vertical: 7),
              decoration: BoxDecoration(
                color: c.surface,
                borderRadius: BorderRadius.circular(8),
                border: Border.all(color: c.borderSoft),
              ),
              child: SelectableText(
                e.output,
                style: TextStyle(
                  fontFamily: isCmd ? 'monospace' : null,
                  fontSize: 11,
                  height: 1.4,
                  color: c.dim,
                ),
              ),
            ),
          ],
        ],
      ),
    );
  }

  static (List<String>, String) _splitUserAttachments(String text) {
    final attachments = <String>[];
    final bodyLines = <String>[];
    final mdImgRe = RegExp(r'^!\[[^\]]*\]\((.+)\)$');
    bool readingHeader = true;
    for (final raw in text.replaceAll('\r\n', '\n').replaceAll('\r', '\n').split('\n')) {
      final trimmed = raw.trim();
      if (readingHeader && trimmed.startsWith('@') && trimmed.length > 3) {
        final candidate = trimmed.substring(1).trim().replaceAll('"', '');
        final isWinPath = candidate.length >= 3 &&
            RegExp(r'^[A-Za-z]:[\\/]').hasMatch(candidate);
        if (isWinPath || candidate.startsWith('/')) {
          attachments.add(candidate);
          continue;
        }
      }
      if (readingHeader && trimmed.startsWith('![') && trimmed.endsWith(')')) {
        final m = mdImgRe.firstMatch(trimmed);
        if (m != null) {
          var target = m.group(1)!.trim();
          if (target.startsWith('<') && target.endsWith('>') && target.length > 2) {
            target = target.substring(1, target.length - 1);
          }
          if (target.toLowerCase().startsWith('file://')) {
            try {
              final uri = Uri.parse(target);
              final decoded = uri.toFilePath(windows: target.toLowerCase().contains(':///') &&
                  RegExp(r'^file:///[A-Za-z]:', caseSensitive: false).hasMatch(target));
              if (decoded.isNotEmpty) {
                attachments.add(decoded);
                continue;
              }
            } catch (_) {}
          } else {
            final isWinPath = target.length >= 3 &&
                RegExp(r'^[A-Za-z]:[\\/]').hasMatch(target);
            if (isWinPath || target.startsWith('/')) {
              attachments.add(target);
              continue;
            }
          }
        }
      }
      if (readingHeader && trimmed.isEmpty && attachments.isNotEmpty) continue;
      readingHeader = false;
      bodyLines.add(raw);
    }
    return (attachments, bodyLines.join('\n').trim());
  }
}

class _LiveOutputIndicator extends StatefulWidget {
  const _LiveOutputIndicator({
    required this.controller,
    required this.sessionKey,
    required this.fallbackActivity,
  });

  final HubController controller;
  final String sessionKey;
  final String fallbackActivity;

  @override
  State<_LiveOutputIndicator> createState() => _LiveOutputIndicatorState();
}

class _LiveOutputIndicatorState extends State<_LiveOutputIndicator> {
  late String _activity;
  bool _pendingSync = false;

  String _resolveActivity() {
    for (final r in widget.controller.aiRows) {
      if (r.key == widget.sessionKey) return r.activity;
    }
    return widget.fallbackActivity;
  }

  @override
  void initState() {
    super.initState();
    _activity = _resolveActivity();
    widget.controller.addListener(_onControllerChanged);
    NativeBridge.imeAnimating.addListener(_onImeAnimatingChanged);
  }

  @override
  void didUpdateWidget(covariant _LiveOutputIndicator oldWidget) {
    super.didUpdateWidget(oldWidget);
    if (oldWidget.controller != widget.controller) {
      oldWidget.controller.removeListener(_onControllerChanged);
      widget.controller.addListener(_onControllerChanged);
    }
    if (oldWidget.sessionKey != widget.sessionKey ||
        oldWidget.fallbackActivity != widget.fallbackActivity) {
      _activity = _resolveActivity();
    }
  }

  @override
  void dispose() {
    widget.controller.removeListener(_onControllerChanged);
    NativeBridge.imeAnimating.removeListener(_onImeAnimatingChanged);
    super.dispose();
  }

  void _onControllerChanged() {
    if (!mounted) return;
    if (NativeBridge.imeAnimating.value) {
      _pendingSync = true;
      return;
    }
    final next = _resolveActivity();
    if (next != _activity) {
      setState(() => _activity = next);
    }
  }

  void _onImeAnimatingChanged() {
    if (!mounted || NativeBridge.imeAnimating.value || !_pendingSync) return;
    _pendingSync = false;
    final next = _resolveActivity();
    if (next != _activity) {
      setState(() => _activity = next);
    }
  }

  @override
  Widget build(BuildContext context) {
    final c = context.hubColors;
    final text = _activity.isNotEmpty ? _activity : 'AI 正在思考或执行命令…';
    return Container(
      padding: const EdgeInsets.symmetric(horizontal: 11, vertical: 8),
      decoration: BoxDecoration(
        color: c.surfacePill,
        borderRadius: BorderRadius.circular(11),
        border: Border.all(color: c.blue.withValues(alpha: 0.35)),
      ),
      child: Row(
        children: [
          RepaintBoundary(
            child: SizedBox(
              width: 12,
              height: 12,
              child: CircularProgressIndicator(strokeWidth: 2, color: c.blue),
            ),
          ),
          const SizedBox(width: 8),
          Text(
            '正在输出',
            style: TextStyle(fontSize: 11.5, fontWeight: FontWeight.w800, color: c.blue),
          ),
          const SizedBox(width: 7),
          Expanded(
            child: Text(
              text,
              maxLines: 1,
              overflow: TextOverflow.ellipsis,
              style: TextStyle(fontSize: 11.5, color: c.text),
            ),
          ),
        ],
      ),
    );
  }
}

class _DraftAttachment {
  _DraftAttachment({required this.file, required this.isImage});
  final File file;
  final bool isImage;
  String? pcPath;
  bool uploading = false;
  double progress = 0;
  String? error;
  Future<(String?, String?)>? inFlight;
}

class _SparkleStarPainter extends CustomPainter {
  const _SparkleStarPainter(this.color);
  final Color color;

  @override
  void paint(Canvas canvas, Size size) {
    final w = size.width;
    final h = size.height;
    final cx = w / 2;
    final cy = h / 2;
    final inner = w * 0.145;
    final path = Path()
      ..moveTo(cx, h * 0.06)
      ..lineTo(cx + inner, cy - inner)
      ..lineTo(w * 0.94, cy)
      ..lineTo(cx + inner, cy + inner)
      ..lineTo(cx, h * 0.94)
      ..lineTo(cx - inner, cy + inner)
      ..lineTo(w * 0.06, cy)
      ..lineTo(cx - inner, cy - inner)
      ..close();
    canvas.drawPath(
      path,
      Paint()
        ..color = color
        ..style = PaintingStyle.fill
        ..isAntiAlias = true,
    );
  }

  @override
  bool shouldRepaint(_SparkleStarPainter oldDelegate) => oldDelegate.color != color;
}

class _SessionAttachmentPreviewTile extends StatefulWidget {
  const _SessionAttachmentPreviewTile({
    super.key,
    required this.controller,
    required this.pcPath,
    this.sessionKey,
    this.onOpenImage,
    this.wide = false,
    this.caption,
  });

  final HubController controller;
  final String pcPath;
  final String? sessionKey;
  final VoidCallback? onOpenImage;
  final bool wide;
  final String? caption;

  @override
  State<_SessionAttachmentPreviewTile> createState() => _SessionAttachmentPreviewTileState();
}

class _SessionAttachmentPreviewTileState extends State<_SessionAttachmentPreviewTile> {
  AiAttachmentPreview? _preview;
  bool _loading = false;
  bool _failed = false;

  String get _fileName {
    final normalized = widget.pcPath.replaceAll('\\', '/');
    final idx = normalized.lastIndexOf('/');
    return idx >= 0 && idx + 1 < normalized.length ? normalized.substring(idx + 1) : widget.pcPath;
  }

  bool get _looksLikeImage {
    final lower = _fileName.toLowerCase();
    return lower.endsWith('.png') ||
        lower.endsWith('.jpg') ||
        lower.endsWith('.jpeg') ||
        lower.endsWith('.webp') ||
        lower.endsWith('.gif') ||
        lower.endsWith('.bmp') ||
        lower.endsWith('.heic');
  }

  @override
  void initState() {
    super.initState();
    widget.controller.addListener(_onControllerChanged);
    _preview = widget.controller.getCachedAiAttachmentPreview(widget.pcPath, full: false);
    if (_preview == null) {
      _loadThumb();
    }
  }

  @override
  void didUpdateWidget(covariant _SessionAttachmentPreviewTile oldWidget) {
    super.didUpdateWidget(oldWidget);
    if (oldWidget.controller != widget.controller) {
      oldWidget.controller.removeListener(_onControllerChanged);
      widget.controller.addListener(_onControllerChanged);
    }
    if (oldWidget.pcPath != widget.pcPath) {
      _preview = widget.controller.getCachedAiAttachmentPreview(widget.pcPath, full: false);
      _failed = false;
      _loading = false;
      if (_preview == null) {
        _loadThumb();
      }
    }
  }

  @override
  void dispose() {
    widget.controller.removeListener(_onControllerChanged);
    super.dispose();
  }

  void _onControllerChanged() {
    // Inspired by Orca's MobileNativeChatImageAttachment: retry transient host reads when reconnected,
    // but do NOT spam retries for permanently removed temp files.
    if (_failed && !(_preview?.missing ?? false) && !_loading && widget.controller.isConnected) {
      _loadThumb();
    }
  }

  Future<void> _loadThumb() async {
    final requestedPath = widget.pcPath;
    setState(() {
      _loading = true;
      _failed = false;
    });
    final res = await widget.controller.fetchAiAttachmentPreview(
      requestedPath,
      full: false,
      sessionKey: widget.sessionKey,
    );
    if (!mounted || widget.pcPath != requestedPath) return;
    final ok = res != null && res.ok && (!_looksLikeImage || (res.bytes != null && res.bytes!.isNotEmpty));
    setState(() {
      if (res != null) _preview = res;
      _loading = false;
      _failed = !ok;
    });
  }

  void _openLightbox() {
    NativeBridge.haptic(MicroHaptic.tap);
    if (_looksLikeImage) {
      if (_failed && (_preview?.bytes == null || _preview!.bytes!.isEmpty)) {
        _loadThumb();
        return;
      }
      widget.onOpenImage?.call();
      return;
    }

    showModalBottomSheet<void>(
      context: context,
      isScrollControlled: true,
      backgroundColor: Colors.transparent,
      builder: (ctx) => _AttachmentFilePreviewSheet(
        controller: widget.controller,
        pcPath: widget.pcPath,
        sessionKey: widget.sessionKey,
        fileName: _fileName,
        knownSize: _preview?.size ?? 0,
      ),
    );
  }

  @override
  Widget build(BuildContext context) {
    final c = context.hubColors;
    final bytes = _preview?.bytes;

    if (_looksLikeImage) {
      final isPermanentlyMissing =
          !_loading && (_preview?.missing ?? false) && (bytes == null || bytes.isEmpty);
      if (isPermanentlyMissing) {
        final note = (_preview?.error.trim().isNotEmpty ?? false) ? _preview!.error.trim() : '临时图片已清理';
        return Container(
          padding: const EdgeInsets.symmetric(horizontal: 10, vertical: 7),
          decoration: BoxDecoration(
            color: c.surfaceSoft,
            borderRadius: BorderRadius.circular(10),
            border: Border.all(color: c.borderSoft),
          ),
          child: Row(
            mainAxisSize: widget.wide ? MainAxisSize.max : MainAxisSize.min,
            children: [
              Icon(Icons.image_not_supported_outlined, size: 15, color: c.dim),
              const SizedBox(width: 6),
              Flexible(
                child: Text(
                  '$_fileName · $note',
                  maxLines: 1,
                  overflow: TextOverflow.ellipsis,
                  style: TextStyle(fontSize: 11.5, color: c.dim),
                ),
              ),
            ],
          ),
        );
      }

      if (widget.wide) {
        final rawCaption = (widget.caption ?? '').trim();
        final showCaption = rawCaption.isNotEmpty && rawCaption.toLowerCase() != 'generated image';
        return Column(
          crossAxisAlignment: CrossAxisAlignment.stretch,
          children: [
            InkWell(
              borderRadius: BorderRadius.circular(11),
              onTap: _openLightbox,
              child: Container(
                width: double.infinity,
                constraints: const BoxConstraints(maxHeight: 340),
                decoration: BoxDecoration(
                  color: c.surfaceSoft,
                  borderRadius: BorderRadius.circular(11),
                ),
                foregroundDecoration: BoxDecoration(
                  borderRadius: BorderRadius.circular(11),
                  border: Border.all(color: c.border, width: 1),
                ),
                child: ClipRRect(
                  borderRadius: BorderRadius.circular(10.5),
                  child: bytes != null && bytes.isNotEmpty
                    ? Stack(
                        alignment: Alignment.center,
                        children: [
                          Image.memory(
                            bytes,
                            width: double.infinity,
                            fit: BoxFit.contain,
                            gaplessPlayback: true,
                          ),
                          Positioned(
                            right: 8,
                            bottom: 8,
                            child: Container(
                              padding: const EdgeInsets.symmetric(horizontal: 8, vertical: 4),
                              decoration: BoxDecoration(
                                color: Colors.black.withValues(alpha: 0.56),
                                borderRadius: BorderRadius.circular(999),
                              ),
                              child: const Row(
                                mainAxisSize: MainAxisSize.min,
                                children: [
                                  Icon(Icons.zoom_in_rounded, size: 13, color: Colors.white),
                                  SizedBox(width: 3),
                                  Text(
                                    '查看大图',
                                    style: TextStyle(fontSize: 10.5, fontWeight: FontWeight.w600, color: Colors.white),
                                  ),
                                ],
                              ),
                            ),
                          ),
                        ],
                      )
                    : AspectRatio(
                        aspectRatio: 16 / 10,
                        child: Center(
                          child: _loading
                              ? Column(
                                  mainAxisSize: MainAxisSize.min,
                                  children: [
                                    SizedBox(
                                      width: 22,
                                      height: 22,
                                      child: CircularProgressIndicator(strokeWidth: 2.2, color: c.blue),
                                    ),
                                    const SizedBox(height: 8),
                                    Text('正在加载生成图片…', style: TextStyle(fontSize: 11.5, color: c.dim)),
                                  ],
                                )
                              : Column(
                                  mainAxisSize: MainAxisSize.min,
                                  children: [
                                    Icon(Icons.refresh_rounded, size: 22, color: c.dim),
                                    const SizedBox(height: 5),
                                    Text(
                                      _preview?.error.isNotEmpty == true ? '${_preview!.error} · 点击重试' : '图片加载失败 · 点击重试',
                                      style: TextStyle(fontSize: 11.5, color: c.dim),
                                    ),
                                  ],
                                ),
                        ),
                      ),
                ),
              ),
            ),
            if (showCaption)
              Padding(
                padding: const EdgeInsets.only(top: 5, left: 2),
                child: Text(
                  rawCaption,
                  style: TextStyle(fontSize: 11.5, color: c.dim),
                ),
              ),
          ],
        );
      }

      return InkWell(
        borderRadius: BorderRadius.circular(11),
        onTap: _openLightbox,
        child: Container(
          constraints: const BoxConstraints(maxWidth: 215, maxHeight: 190),
          decoration: BoxDecoration(
            color: c.surface,
            borderRadius: BorderRadius.circular(11),
          ),
          foregroundDecoration: BoxDecoration(
            borderRadius: BorderRadius.circular(11),
            border: Border.all(color: c.border, width: 1),
          ),
          child: ClipRRect(
            borderRadius: BorderRadius.circular(10.5),
            child: bytes != null && bytes.isNotEmpty
                ? Image.memory(
                    bytes,
                    fit: BoxFit.cover,
                    gaplessPlayback: true,
                  )
                : Container(
                    width: 132,
                    height: 92,
                    color: c.surfaceSoft,
                    alignment: Alignment.center,
                    child: _loading
                        ? SizedBox(
                            width: 18,
                            height: 18,
                            child: CircularProgressIndicator(strokeWidth: 2, color: c.blue),
                          )
                        : Column(
                            mainAxisSize: MainAxisSize.min,
                            children: [
                              Icon(Icons.refresh_rounded, size: 20, color: c.dim),
                              const SizedBox(height: 3),
                              Text('点击重试', style: TextStyle(fontSize: 10.5, color: c.dim)),
                            ],
                          ),
                  ),
          ),
        ),
      );
    }

    final sizeLabel = (_preview?.size ?? 0) > 0 ? ' · ${formatBytes(_preview!.size)}' : '';
    return InkWell(
      borderRadius: BorderRadius.circular(10),
      onTap: _openLightbox,
      child: Container(
        constraints: const BoxConstraints(maxWidth: 230),
        padding: const EdgeInsets.symmetric(horizontal: 9, vertical: 7),
        decoration: BoxDecoration(
          color: c.surface,
          borderRadius: BorderRadius.circular(10),
          border: Border.all(color: c.border),
        ),
        child: Row(
          mainAxisSize: MainAxisSize.min,
          children: [
            Icon(Icons.insert_drive_file_outlined, size: 16, color: c.blue),
            const SizedBox(width: 6),
            Flexible(
              child: Text(
                '$_fileName$sizeLabel',
                maxLines: 1,
                overflow: TextOverflow.ellipsis,
                style: TextStyle(fontSize: 11.5, fontWeight: FontWeight.w600, color: c.text),
              ),
            ),
          ],
        ),
      ),
    );
  }
}

class _AttachmentFilePreviewSheet extends StatefulWidget {
  const _AttachmentFilePreviewSheet({
    required this.controller,
    required this.pcPath,
    this.sessionKey,
    required this.fileName,
    required this.knownSize,
  });

  final HubController controller;
  final String pcPath;
  final String? sessionKey;
  final String fileName;
  final int knownSize;

  @override
  State<_AttachmentFilePreviewSheet> createState() => _AttachmentFilePreviewSheetState();
}

class _AttachmentFilePreviewSheetState extends State<_AttachmentFilePreviewSheet> {
  AiAttachmentPreview? _preview;
  bool _loading = true;

  @override
  void initState() {
    super.initState();
    _load();
  }

  Future<void> _load() async {
    final res = await widget.controller.fetchAiAttachmentPreview(
      widget.pcPath,
      full: true,
      sessionKey: widget.sessionKey,
    );
    if (!mounted) return;
    setState(() {
      _preview = res;
      _loading = false;
    });
  }

  @override
  Widget build(BuildContext context) {
    final c = context.hubColors;
    final size = (_preview?.size ?? 0) > 0 ? _preview!.size : widget.knownSize;
    final snippet = _preview?.textSnippet ?? '';

    return SafeArea(
      child: Container(
        constraints: BoxConstraints(maxHeight: MediaQuery.sizeOf(context).height * 0.72),
        decoration: BoxDecoration(
          color: c.surface,
          borderRadius: const BorderRadius.vertical(top: Radius.circular(18)),
          border: Border.all(color: c.border),
        ),
        child: Column(
          mainAxisSize: MainAxisSize.min,
          crossAxisAlignment: CrossAxisAlignment.stretch,
          children: [
            Padding(
              padding: const EdgeInsets.fromLTRB(16, 14, 10, 10),
              child: Row(
                children: [
                  Icon(Icons.insert_drive_file_outlined, size: 20, color: c.blue),
                  const SizedBox(width: 8),
                  Expanded(
                    child: Column(
                      crossAxisAlignment: CrossAxisAlignment.start,
                      children: [
                        Text(
                          widget.fileName,
                          maxLines: 1,
                          overflow: TextOverflow.ellipsis,
                          style: TextStyle(fontSize: 14, fontWeight: FontWeight.w800, color: c.text),
                        ),
                        Text(
                          size > 0 ? '${formatBytes(size)} · ${widget.pcPath}' : widget.pcPath,
                          maxLines: 1,
                          overflow: TextOverflow.ellipsis,
                          style: TextStyle(fontSize: 11, color: c.dim),
                        ),
                      ],
                    ),
                  ),
                  IconButton(
                    tooltip: '复制路径',
                    onPressed: () {
                      Clipboard.setData(ClipboardData(text: widget.pcPath));
                      NativeBridge.haptic(MicroHaptic.tap);
                      AppToast.show('已复制文件路径');
                    },
                    icon: Icon(Icons.copy_rounded, size: 18, color: c.dim),
                  ),
                ],
              ),
            ),
            Divider(height: 1, color: c.borderSoft),
            Flexible(
              child: _loading
                  ? const Padding(
                      padding: EdgeInsets.symmetric(vertical: 34),
                      child: Center(child: CircularProgressIndicator(strokeWidth: 2)),
                    )
                  : snippet.isNotEmpty
                      ? SingleChildScrollView(
                          padding: const EdgeInsets.all(14),
                          child: Container(
                            width: double.infinity,
                            padding: const EdgeInsets.all(11),
                            decoration: BoxDecoration(
                              color: const Color(0xFF0E0E11),
                              borderRadius: BorderRadius.circular(10),
                            ),
                            child: SelectableText(
                              snippet,
                              style: const TextStyle(
                                fontFamily: 'monospace',
                                fontSize: 11.5,
                                height: 1.48,
                                color: Color(0xFFEAEAEF),
                              ),
                            ),
                          ),
                        )
                      : Padding(
                          padding: const EdgeInsets.symmetric(horizontal: 20, vertical: 28),
                          child: Text(
                            _preview?.ok == true
                                ? '该文件类型暂不支持在线文本预览，已保存在电脑端上述路径。'
                                : (_preview?.error.isNotEmpty == true ? _preview!.error : '无法读取文件预览。'),
                            textAlign: TextAlign.center,
                            style: TextStyle(fontSize: 12.5, color: c.dim),
                          ),
                        ),
            ),
          ],
        ),
      ),
    );
  }
}

class _SessionMetaBadge extends StatelessWidget {
  const _SessionMetaBadge({
    required this.icon,
    required this.text,
    required this.bg,
    required this.border,
    required this.fg,
  });

  final IconData icon;
  final String text;
  final Color bg;
  final Color border;
  final Color fg;

  @override
  Widget build(BuildContext context) {
    return Container(
      padding: const EdgeInsets.symmetric(horizontal: 6, vertical: 2),
      decoration: BoxDecoration(
        color: bg,
        borderRadius: BorderRadius.circular(6),
        border: Border.all(color: border),
      ),
      child: Row(
        mainAxisSize: MainAxisSize.min,
        children: [
          Icon(icon, size: 11, color: fg),
          const SizedBox(width: 3),
          ConstrainedBox(
            constraints: const BoxConstraints(maxWidth: 150),
            child: Text(
              text,
              maxLines: 1,
              overflow: TextOverflow.ellipsis,
              style: TextStyle(fontSize: 10, fontWeight: FontWeight.w600, color: fg),
            ),
          ),
        ],
      ),
    );
  }
}

class _NewAiSessionSheet extends StatefulWidget {
  const _NewAiSessionSheet({
    required this.controller,
    this.onLaunched,
  });

  final HubController controller;
  final void Function(String sessionKey)? onLaunched;

  @override
  State<_NewAiSessionSheet> createState() => _NewAiSessionSheetState();
}

class _NewAiSessionSheetState extends State<_NewAiSessionSheet> {
  final TextEditingController _promptCtrl = TextEditingController();
  AiLaunchCatalog? _catalog;
  bool _loading = true;
  bool _submitting = false;
  String _mode = 'orca';
  String _agent = '';
  String _workspaceId = '';
  String _workspacePath = '';
  String _model = '';
  String _effort = '';

  @override
  void initState() {
    super.initState();
    _loadCatalog(forceRefresh: false);
  }

  @override
  void dispose() {
    _promptCtrl.dispose();
    super.dispose();
  }

  Future<void> _loadCatalog({required bool forceRefresh}) async {
    setState(() => _loading = true);
    final cat = await widget.controller.fetchAiLaunchCatalog(forceRefresh: forceRefresh);
    if (!mounted) return;
    setState(() {
      _catalog = cat;
      _loading = false;
      _ensureValidSelection();
    });
  }

  List<AiLaunchModel> _currentModels() {
    final cat = _catalog;
    if (cat == null) return const [];
    if (_mode == 'codex') return cat.codexModels;
    if (_mode == 'antigravity') return cat.antigravityModels;
    AiLaunchAgent? ag;
    for (final a in cat.orcaAgents) {
      if (a.id.toLowerCase() == _agent.toLowerCase()) {
        ag = a;
        break;
      }
    }
    ag ??= cat.orcaAgents.isNotEmpty ? cat.orcaAgents.first : null;
    return ag?.models ?? const [];
  }

  void _ensureValidSelection() {
    final cat = _catalog;
    if (cat == null) return;
    if (_mode == 'orca' && !cat.orcaAvailable) {
      _mode = cat.codexAvailable ? 'codex' : (cat.antigravityAvailable ? 'antigravity' : 'orca');
    } else if (_mode == 'codex' && !cat.codexAvailable) {
      _mode = cat.orcaAvailable ? 'orca' : (cat.antigravityAvailable ? 'antigravity' : 'codex');
    } else if (_mode == 'antigravity' && !cat.antigravityAvailable) {
      _mode = cat.orcaAvailable ? 'orca' : (cat.codexAvailable ? 'codex' : 'antigravity');
    }

    if (cat.workspaces.isNotEmpty &&
        !cat.workspaces.any((w) => w.path.toLowerCase() == _workspacePath.toLowerCase())) {
      _workspaceId = cat.workspaces.first.id;
      _workspacePath = cat.workspaces.first.path;
    }

    if (_mode == 'orca' &&
        cat.orcaAgents.isNotEmpty &&
        !cat.orcaAgents.any((a) => a.id.toLowerCase() == _agent.toLowerCase())) {
      final defAg = cat.orcaAgents.where((a) => a.isDefault).firstOrNull ?? cat.orcaAgents.first;
      _agent = defAg.id;
    }

    final models = _currentModels();
    AiLaunchModel? curModel;
    for (final m in models) {
      if (m.id.toLowerCase() == _model.toLowerCase()) {
        curModel = m;
        break;
      }
    }
    if (curModel == null && models.isNotEmpty) {
      curModel = models.where((m) => m.isDefault).firstOrNull ?? models.first;
      _model = curModel.id;
    }
    if (curModel != null) {
      if (curModel.efforts.isEmpty) {
        _effort = '';
      } else if (!curModel.efforts.any((e) => e.toLowerCase() == _effort.toLowerCase())) {
        _effort = curModel.defaultEffort.isNotEmpty ? curModel.defaultEffort : curModel.efforts.first;
      }
    }
  }

  String _effortLabel(String ef) {
    final lower = ef.trim().toLowerCase();
    return switch (lower) {
      'low' => 'Low',
      'medium' => 'Medium',
      'high' => 'High',
      'xhigh' => 'Extra',
      'max' => 'Max',
      'ultra' => 'Ultra',
      'persistent' => 'Persistent',
      _ => ef.isEmpty ? ef : '${ef[0].toUpperCase()}${ef.substring(1)}',
    };
  }

  Future<void> _submit() async {
    if (_submitting) return;
    NativeBridge.haptic(MicroHaptic.tap);
    setState(() => _submitting = true);
    final (ok, msg, sessionKey) = await widget.controller.launchAiSession(
      mode: _mode,
      agent: _agent,
      workspacePath: _workspacePath,
      workspaceId: _workspaceId,
      model: _model,
      effort: _effort,
      prompt: _promptCtrl.text.trim(),
    );
    if (!mounted) return;
    setState(() => _submitting = false);
    if (ok) {
      NativeBridge.haptic(MicroHaptic.rightClick);
      AppToast.show(msg, kind: AppToastKind.success);
      Navigator.of(context).pop();
      widget.onLaunched?.call(sessionKey);
    } else {
      AppToast.show(msg, kind: AppToastKind.error);
    }
  }

  @override
  Widget build(BuildContext context) {
    final c = context.hubColors;
    final screenSize = MediaQuery.sizeOf(context);
    final topSafe = MediaQuery.viewPaddingOf(context).top;
    final maxH = (screenSize.height - topSafe - 16).clamp(340.0, screenSize.height * 0.90);
    final cat = _catalog;
    final models = _currentModels();
    AiLaunchModel? selectedModel;
    for (final m in models) {
      if (m.id.toLowerCase() == _model.toLowerCase()) {
        selectedModel = m;
        break;
      }
    }

    return Container(
      constraints: BoxConstraints(maxHeight: maxH),
      decoration: BoxDecoration(
        color: c.surface,
        borderRadius: const BorderRadius.vertical(top: Radius.circular(22)),
        border: Border(
          top: BorderSide(color: c.border),
          left: BorderSide(color: c.border),
          right: BorderSide(color: c.border),
        ),
      ),
      child: Column(
          mainAxisSize: MainAxisSize.min,
          children: [
            const SizedBox(height: 8),
            Container(
              width: 36,
              height: 4,
              decoration: BoxDecoration(color: c.border, borderRadius: BorderRadius.circular(2)),
            ),
            Padding(
              padding: const EdgeInsets.fromLTRB(16, 10, 10, 8),
              child: Row(
                children: [
                  Expanded(
                    child: Column(
                      crossAxisAlignment: CrossAxisAlignment.start,
                      children: [
                        Text('新建 AI 会话', style: TextStyle(fontSize: 15.5, fontWeight: FontWeight.w800, color: c.text)),
                        const SizedBox(height: 2),
                        Text('远程拉起本机 Orca / Codex / Antigravity 会话', style: TextStyle(fontSize: 11, color: c.dim)),
                      ],
                    ),
                  ),
                  IconButton(
                    tooltip: '刷新模型与工作区',
                    onPressed: _loading ? null : () => _loadCatalog(forceRefresh: true),
                    icon: _loading
                        ? SizedBox(
                            width: 16,
                            height: 16,
                            child: CircularProgressIndicator(strokeWidth: 2, color: c.blue),
                          )
                        : Icon(Icons.refresh_rounded, size: 20, color: c.dim),
                  ),
                  IconButton(
                    onPressed: () => Navigator.of(context).pop(),
                    icon: Icon(Icons.close_rounded, size: 20, color: c.dim),
                  ),
                ],
              ),
            ),
            Divider(height: 1, color: c.borderSoft),
            Flexible(
              child: SingleChildScrollView(
                padding: const EdgeInsets.fromLTRB(16, 12, 16, 16),
                child: Column(
                  crossAxisAlignment: CrossAxisAlignment.start,
                  children: [
                    // 1. 3-way Engine Switcher
                    Text('启动方式', style: TextStyle(fontSize: 11.5, fontWeight: FontWeight.w700, color: c.dim)),
                    const SizedBox(height: 6),
                    Container(
                      padding: const EdgeInsets.all(3),
                      decoration: BoxDecoration(
                        color: c.surfaceSoft,
                        borderRadius: BorderRadius.circular(11),
                        border: Border.all(color: c.borderSoft),
                      ),
                      child: Row(
                        children: [
                          _modeSeg(c, 'orca', 'Orca 托管', enabled: cat == null || cat.orcaAvailable),
                          _modeSeg(c, 'codex', '独立 Codex', enabled: cat == null || cat.codexAvailable),
                          _modeSeg(c, 'antigravity', '独立 Antigravity', enabled: cat == null || cat.antigravityAvailable),
                        ],
                      ),
                    ),
                    const SizedBox(height: 14),

                    if (_loading && cat == null)
                      Padding(
                        padding: const EdgeInsets.symmetric(vertical: 28),
                        child: Center(
                          child: Column(
                            children: [
                              CircularProgressIndicator(strokeWidth: 2.2, color: c.blue),
                              const SizedBox(height: 10),
                              Text('正在读取电脑端工作区与可用模型…', style: TextStyle(fontSize: 12, color: c.dim)),
                            ],
                          ),
                        ),
                      )
                    else if (cat == null)
                      Padding(
                        padding: const EdgeInsets.symmetric(vertical: 20),
                        child: Center(
                          child: Text('未获取到电脑端模型列表，请确认 DeskHub 已升级到最新版本', style: TextStyle(fontSize: 12, color: c.dim)),
                        ),
                      )
                    else ...[
                      // 2. Workspaces
                      Row(
                        children: [
                          Text('工作区 / 目录', style: TextStyle(fontSize: 11.5, fontWeight: FontWeight.w700, color: c.dim)),
                          const SizedBox(width: 8),
                          Expanded(
                            child: Text(
                              _workspacePath,
                              textAlign: TextAlign.right,
                              maxLines: 1,
                              overflow: TextOverflow.ellipsis,
                              style: TextStyle(fontSize: 10.5, fontFamily: 'monospace', color: c.dim.withValues(alpha: 0.78)),
                            ),
                          ),
                        ],
                      ),
                      const SizedBox(height: 7),
                      if (cat.workspaces.isEmpty)
                        Text('将使用电脑端默认目录启动', style: TextStyle(fontSize: 12, color: c.dim))
                      else
                        SizedBox(
                          height: 54,
                          child: ListView.separated(
                            scrollDirection: Axis.horizontal,
                            itemCount: cat.workspaces.length,
                            separatorBuilder: (_, __) => const SizedBox(width: 8),
                            itemBuilder: (_, i) {
                              final ws = cat.workspaces[i];
                              final sel = ws.path.toLowerCase() == _workspacePath.toLowerCase();
                              return InkWell(
                                borderRadius: BorderRadius.circular(11),
                                onTap: () {
                                  NativeBridge.haptic(MicroHaptic.tap);
                                  setState(() {
                                    _workspaceId = ws.id;
                                    _workspacePath = ws.path;
                                  });
                                },
                                child: Container(
                                  constraints: const BoxConstraints(minWidth: 110, maxWidth: 170),
                                  padding: const EdgeInsets.symmetric(horizontal: 11, vertical: 7),
                                  decoration: BoxDecoration(
                                    color: sel ? c.surfacePill : c.surfaceSoft,
                                    borderRadius: BorderRadius.circular(11),
                                    border: Border.all(color: sel ? c.blue : c.borderSoft, width: sel ? 1.4 : 1),
                                  ),
                                  child: Column(
                                    crossAxisAlignment: CrossAxisAlignment.start,
                                    mainAxisAlignment: MainAxisAlignment.center,
                                    children: [
                                      Text(
                                        ws.name,
                                        maxLines: 1,
                                        overflow: TextOverflow.ellipsis,
                                        style: TextStyle(
                                          fontSize: 12.5,
                                          fontWeight: FontWeight.w700,
                                          color: sel ? c.blue : c.text,
                                        ),
                                      ),
                                      const SizedBox(height: 2),
                                      Text(
                                        ws.branch,
                                        maxLines: 1,
                                        overflow: TextOverflow.ellipsis,
                                        style: TextStyle(fontSize: 10.5, color: c.dim),
                                      ),
                                    ],
                                  ),
                                ),
                              );
                            },
                          ),
                        ),
                      const SizedBox(height: 14),

                      // 3. Agent selector (Orca mode)
                      if (_mode == 'orca' && cat.orcaAgents.isNotEmpty) ...[
                        Text('Agent 引擎', style: TextStyle(fontSize: 11.5, fontWeight: FontWeight.w700, color: c.dim)),
                        const SizedBox(height: 7),
                        Wrap(
                          spacing: 7,
                          runSpacing: 7,
                          children: cat.orcaAgents.map((ag) {
                            final sel = ag.id.toLowerCase() == _agent.toLowerCase();
                            return InkWell(
                              borderRadius: BorderRadius.circular(10),
                              onTap: () {
                                NativeBridge.haptic(MicroHaptic.tap);
                                setState(() {
                                  _agent = ag.id;
                                  _model = '';
                                  _effort = '';
                                  _ensureValidSelection();
                                });
                              },
                              child: Container(
                                padding: const EdgeInsets.symmetric(horizontal: 11, vertical: 7),
                                decoration: BoxDecoration(
                                  color: sel ? c.surfacePill : c.surfaceSoft,
                                  borderRadius: BorderRadius.circular(10),
                                  border: Border.all(color: sel ? c.blue : c.borderSoft, width: sel ? 1.4 : 1),
                                ),
                                child: Text(
                                  ag.name,
                                  style: TextStyle(
                                    fontSize: 12,
                                    fontWeight: FontWeight.w700,
                                    color: sel ? c.blue : c.text,
                                  ),
                                ),
                              ),
                            );
                          }).toList(),
                        ),
                        const SizedBox(height: 14),
                      ],

                      // 4. Models 2-column grid
                      if (models.isNotEmpty) ...[
                        Text('选择模型', style: TextStyle(fontSize: 11.5, fontWeight: FontWeight.w700, color: c.dim)),
                        const SizedBox(height: 7),
                        LayoutBuilder(
                          builder: (_, constraints) {
                            final itemW = (constraints.maxWidth - 8) / 2;
                            return Wrap(
                              spacing: 8,
                              runSpacing: 8,
                              children: models.take(8).map((m) {
                                final sel = m.id.toLowerCase() == _model.toLowerCase();
                                return SizedBox(
                                  width: itemW,
                                  child: InkWell(
                                    borderRadius: BorderRadius.circular(11),
                                    onTap: () {
                                      NativeBridge.haptic(MicroHaptic.tap);
                                      setState(() {
                                        _model = m.id;
                                        _effort = m.efforts.isEmpty
                                            ? ''
                                            : (m.defaultEffort.isNotEmpty ? m.defaultEffort : m.efforts.first);
                                      });
                                    },
                                    child: Container(
                                      padding: const EdgeInsets.symmetric(horizontal: 10, vertical: 9),
                                      decoration: BoxDecoration(
                                        color: sel ? c.purpleSoft : c.surfaceSoft,
                                        borderRadius: BorderRadius.circular(11),
                                        border: Border.all(
                                          color: sel ? c.purple : c.borderSoft,
                                          width: sel ? 1.4 : 1,
                                        ),
                                      ),
                                      child: Row(
                                        children: [
                                          Expanded(
                                            child: Text(
                                              m.label,
                                              maxLines: 1,
                                              overflow: TextOverflow.ellipsis,
                                              style: TextStyle(
                                                fontSize: 12,
                                                fontWeight: FontWeight.w700,
                                                color: sel ? c.purple : c.text,
                                              ),
                                            ),
                                          ),
                                          if (m.isDefault) ...[
                                            const SizedBox(width: 4),
                                            Container(
                                              padding: const EdgeInsets.symmetric(horizontal: 5, vertical: 1),
                                              decoration: BoxDecoration(
                                                color: (sel ? c.purple : c.dim).withValues(alpha: 0.16),
                                                borderRadius: BorderRadius.circular(4),
                                              ),
                                              child: Text(
                                                '默认',
                                                style: TextStyle(
                                                  fontSize: 9.5,
                                                  fontWeight: FontWeight.w700,
                                                  color: sel ? c.purple : c.dim,
                                                ),
                                              ),
                                            ),
                                          ],
                                        ],
                                      ),
                                    ),
                                  ),
                                );
                              }).toList(),
                            );
                          },
                        ),
                        const SizedBox(height: 14),
                      ],

                      // 5. Reasoning Effort
                      if (selectedModel != null && selectedModel.efforts.isNotEmpty) ...[
                        Text('思考强度', style: TextStyle(fontSize: 11.5, fontWeight: FontWeight.w700, color: c.dim)),
                        const SizedBox(height: 7),
                        if (selectedModel.efforts.length <= 4)
                          Row(
                            children: selectedModel.efforts.asMap().entries.map((entry) {
                              final idx = entry.key;
                              final ef = entry.value;
                              final sel = ef.toLowerCase() == _effort.toLowerCase();
                              return Expanded(
                                child: Padding(
                                  padding: EdgeInsets.only(
                                    left: idx == 0 ? 0 : 3,
                                    right: idx == selectedModel!.efforts.length - 1 ? 0 : 3,
                                  ),
                                  child: InkWell(
                                    borderRadius: BorderRadius.circular(9),
                                    onTap: () {
                                      NativeBridge.haptic(MicroHaptic.tap);
                                      setState(() => _effort = ef);
                                    },
                                    child: Container(
                                      height: 32,
                                      alignment: Alignment.center,
                                      padding: const EdgeInsets.symmetric(horizontal: 6),
                                      decoration: BoxDecoration(
                                        color: sel ? c.blue : c.surfaceSoft,
                                        borderRadius: BorderRadius.circular(9),
                                        border: Border.all(color: sel ? c.blue : c.borderSoft),
                                      ),
                                      child: Text(
                                        _effortLabel(ef),
                                        maxLines: 1,
                                        softWrap: false,
                                        overflow: TextOverflow.fade,
                                        style: TextStyle(
                                          fontSize: 11.5,
                                          fontWeight: FontWeight.w700,
                                          color: sel ? Colors.white : c.text,
                                        ),
                                      ),
                                    ),
                                  ),
                                ),
                              );
                            }).toList(),
                          )
                        else
                          SingleChildScrollView(
                            scrollDirection: Axis.horizontal,
                            child: Row(
                              children: selectedModel.efforts.asMap().entries.map((entry) {
                                final idx = entry.key;
                                final ef = entry.value;
                                final sel = ef.toLowerCase() == _effort.toLowerCase();
                                return Padding(
                                  padding: EdgeInsets.only(right: idx == selectedModel!.efforts.length - 1 ? 0 : 6),
                                  child: InkWell(
                                    borderRadius: BorderRadius.circular(9),
                                    onTap: () {
                                      NativeBridge.haptic(MicroHaptic.tap);
                                      setState(() => _effort = ef);
                                    },
                                    child: Container(
                                      height: 32,
                                      alignment: Alignment.center,
                                      padding: const EdgeInsets.symmetric(horizontal: 13),
                                      decoration: BoxDecoration(
                                        color: sel ? c.blue : c.surfaceSoft,
                                        borderRadius: BorderRadius.circular(9),
                                        border: Border.all(color: sel ? c.blue : c.borderSoft),
                                      ),
                                      child: Text(
                                        _effortLabel(ef),
                                        maxLines: 1,
                                        softWrap: false,
                                        style: TextStyle(
                                          fontSize: 11.5,
                                          fontWeight: FontWeight.w700,
                                          color: sel ? Colors.white : c.text,
                                        ),
                                      ),
                                    ),
                                  ),
                                );
                              }).toList(),
                            ),
                          ),
                        const SizedBox(height: 14),
                      ],

                      // 6. Initial Prompt
                      Text('初始任务指令', style: TextStyle(fontSize: 11.5, fontWeight: FontWeight.w700, color: c.dim)),
                      const SizedBox(height: 7),
                      TextField(
                        controller: _promptCtrl,
                        minLines: 2,
                        maxLines: 4,
                        style: TextStyle(fontSize: 13, color: c.text),
                        decoration: InputDecoration(
                          hintText: _mode == 'orca'
                              ? '输入首条指令（Orca 模式可留空仅打开会话）…'
                              : '输入首条任务指令（独立模式将直接开始执行）…',
                          hintStyle: TextStyle(fontSize: 12, color: c.dim.withValues(alpha: 0.72)),
                          filled: true,
                          fillColor: c.surfaceSoft,
                          contentPadding: const EdgeInsets.symmetric(horizontal: 12, vertical: 10),
                          border: OutlineInputBorder(
                            borderRadius: BorderRadius.circular(12),
                            borderSide: BorderSide(color: c.borderSoft),
                          ),
                          enabledBorder: OutlineInputBorder(
                            borderRadius: BorderRadius.circular(12),
                            borderSide: BorderSide(color: c.borderSoft),
                          ),
                          focusedBorder: OutlineInputBorder(
                            borderRadius: BorderRadius.circular(12),
                            borderSide: BorderSide(color: c.blue, width: 1.4),
                          ),
                        ),
                      ),
                      const SizedBox(height: 16),

                      // 7. Submit Button
                      SizedBox(
                        width: double.infinity,
                        height: 44,
                        child: FilledButton.icon(
                          onPressed: _submitting ? null : _submit,
                          style: FilledButton.styleFrom(
                            backgroundColor: c.blue,
                            foregroundColor: Colors.white,
                            shape: RoundedRectangleBorder(borderRadius: BorderRadius.circular(12)),
                          ),
                          icon: _submitting
                              ? const SizedBox(
                                  width: 16,
                                  height: 16,
                                  child: CircularProgressIndicator(strokeWidth: 2, color: Colors.white),
                                )
                              : const Icon(Icons.rocket_launch_rounded, size: 18),
                          label: Text(
                            _submitting ? '正在启动会话…' : '启动会话',
                            style: const TextStyle(fontSize: 14, fontWeight: FontWeight.w800),
                          ),
                        ),
                      ),
                    ],
                  ],
                ),
              ),
            ),
            const KeyboardInsetSpacer(),
          ],
        ),
      );
  }

  Widget _modeSeg(MobileHubColors c, String mode, String label, {required bool enabled}) {
    final sel = _mode == mode;
    return Expanded(
      child: Opacity(
        opacity: enabled ? 1.0 : 0.4,
        child: InkWell(
          borderRadius: BorderRadius.circular(8),
          onTap: enabled
              ? () {
                  NativeBridge.haptic(MicroHaptic.tap);
                  setState(() {
                    _mode = mode;
                    _model = '';
                    _effort = '';
                    _ensureValidSelection();
                  });
                }
              : null,
          child: AnimatedContainer(
            duration: const Duration(milliseconds: 140),
            height: 32,
            alignment: Alignment.center,
            decoration: BoxDecoration(
              color: sel ? c.surface : Colors.transparent,
              borderRadius: BorderRadius.circular(8),
              boxShadow: sel
                  ? [BoxShadow(color: Colors.black.withValues(alpha: 0.08), blurRadius: 4, offset: const Offset(0, 1))]
                  : null,
            ),
            child: Text(
              label,
              maxLines: 1,
              overflow: TextOverflow.ellipsis,
              style: TextStyle(
                fontSize: 11.5,
                fontWeight: sel ? FontWeight.w800 : FontWeight.w600,
                color: sel ? c.blue : c.dim,
              ),
            ),
          ),
        ),
      ),
    );
  }
}
