import 'dart:math' as math;

import 'package:flutter/material.dart';
import 'package:flutter/services.dart';

import '../models/hub_models.dart';
import '../services/native_bridge.dart';
import '../theme/app_theme.dart';
import 'app_toast.dart';

/// Orca-style collapsible queued follow-up messages tray docked directly above the composer.
/// Matches Orca's mobile queued card UI (`已排队 · N`, `全部发送`, `∨`, compact `你` + 1-line preview,
/// outline paper-plane send-now/steer, and `···` action menu).
/// Supports full interactive management (drag reorder, edit, cancel/delete, send-now/steer,
/// send-all, pause/resume/clear-all) for DeskHub-managed items while seamlessly rendering
/// native external queue items from Orca / Codex / DeepSeek Harness / Antigravity / WorkBuddy.
class OrcaQueuedMessagesTray extends StatefulWidget {
  const OrcaQueuedMessagesTray({
    super.key,
    required this.messages,
    this.canReply = false,
    this.sending = false,
    this.sessionIsRunning = false,
    this.isOrca = false,
    this.currentProvider = '',
    this.compact = false,
    this.onSendNow,
    this.onSteerNative,
    this.onSendAll,
    this.onEditMessage,
    this.onDeleteMessage,
    this.onReorderManaged,
    this.onResumeQueue,
    this.onClearAll,
    this.onFillComposer,
  });

  final List<AiQueuedMessage> messages;
  final bool canReply;
  final bool sending;
  final bool sessionIsRunning;
  final bool isOrca;
  final String currentProvider;
  final bool compact;
  final ValueChanged<AiQueuedMessage>? onSendNow;
  final ValueChanged<AiQueuedMessage>? onSteerNative;
  final VoidCallback? onSendAll;
  final Future<void> Function(AiQueuedMessage message, String newText)? onEditMessage;
  final ValueChanged<AiQueuedMessage>? onDeleteMessage;
  final ValueChanged<List<String>>? onReorderManaged;
  final VoidCallback? onResumeQueue;
  final VoidCallback? onClearAll;
  final ValueChanged<String>? onFillComposer;

  @override
  State<OrcaQueuedMessagesTray> createState() => _OrcaQueuedMessagesTrayState();
}

class _OrcaQueuedMessagesTrayState extends State<OrcaQueuedMessagesTray> {
  static const int _defaultVisibleCap = 3;

  bool _expanded = true;
  bool _showAll = false;
  final Set<String> _expandedRowIds = {};

  @override
  void didUpdateWidget(covariant OrcaQueuedMessagesTray oldWidget) {
    super.didUpdateWidget(oldWidget);
    if (widget.messages.isEmpty && (!_expanded || _showAll)) {
      _expanded = true;
      _showAll = false;
      _expandedRowIds.clear();
    } else if (widget.messages.length <= _defaultVisibleCap && _showAll) {
      _showAll = false;
    }
  }

  String _rowKey(AiQueuedMessage msg, int idx) =>
      msg.id.isNotEmpty ? msg.id : '${msg.timestamp}-$idx-${msg.text.hashCode}';

  Future<void> _confirmSteerNative(AiQueuedMessage msg) async {
    if (widget.onSteerNative == null || msg.text.trim().isEmpty) return;
    final c = context.hubColors;
    final confirmed = await showModalBottomSheet<bool>(
      context: context,
      backgroundColor: Colors.transparent,
      builder: (ctx) => SafeArea(
        child: Padding(
          padding: const EdgeInsets.fromLTRB(14, 0, 14, 14),
          child: Material(
            color: c.surface,
            shape: RoundedRectangleBorder(
              borderRadius: BorderRadius.circular(18),
              side: BorderSide(color: c.border),
            ),
            clipBehavior: Clip.antiAlias,
            child: Padding(
              padding: const EdgeInsets.fromLTRB(16, 16, 16, 14),
              child: Column(
                mainAxisSize: MainAxisSize.min,
                crossAxisAlignment: CrossAxisAlignment.stretch,
                children: [
                  Text(
                    '立即发送这条内容？',
                    style: TextStyle(fontSize: 15, fontWeight: FontWeight.w700, color: c.text),
                  ),
                  const SizedBox(height: 8),
                  Container(
                    padding: const EdgeInsets.symmetric(horizontal: 11, vertical: 8),
                    decoration: BoxDecoration(
                      color: c.surfaceSoft,
                      borderRadius: BorderRadius.circular(10),
                      border: Border.all(color: c.border),
                    ),
                    child: Text(
                      msg.text.trim(),
                      maxLines: 3,
                      overflow: TextOverflow.ellipsis,
                      style: TextStyle(fontSize: 13, height: 1.38, color: c.text),
                    ),
                  ),
                  const SizedBox(height: 8),
                  Text(
                    '此消息原在电脑端 Orca 排队，官方 CLI 不支持移除原生队列条目。立即发送会立刻进入当前回合，原条目可能需在 Orca 端取消以避免重复。',
                    style: TextStyle(fontSize: 11.5, height: 1.4, color: c.dim),
                  ),
                  const SizedBox(height: 14),
                  Row(
                    children: [
                      Expanded(
                        child: OutlinedButton(
                          style: OutlinedButton.styleFrom(
                            foregroundColor: c.dim,
                            side: BorderSide(color: c.border),
                            shape: RoundedRectangleBorder(borderRadius: BorderRadius.circular(10)),
                          ),
                          onPressed: () => Navigator.of(ctx).pop(false),
                          child: const Text('取消'),
                        ),
                      ),
                      const SizedBox(width: 10),
                      Expanded(
                        child: FilledButton(
                          style: FilledButton.styleFrom(
                            backgroundColor: c.blue,
                            shape: RoundedRectangleBorder(borderRadius: BorderRadius.circular(10)),
                          ),
                          onPressed: () => Navigator.of(ctx).pop(true),
                          child: const Text('立即发送'),
                        ),
                      ),
                    ],
                  ),
                ],
              ),
            ),
          ),
        ),
      ),
    );
    if (confirmed == true && mounted) {
      widget.onSteerNative!(msg);
    }
  }

  Future<void> _openEditDialog(AiQueuedMessage msg) async {
    if (widget.onEditMessage == null || !msg.managed || msg.isSending) return;
    final saved = await showModalBottomSheet<String>(
      context: context,
      isScrollControlled: true,
      backgroundColor: Colors.transparent,
      builder: (_) => _EditQueuedMessageSheet(initialText: msg.text),
    );
    if (saved != null && saved.trim().isNotEmpty && saved.trim() != msg.text.trim() && mounted) {
      await widget.onEditMessage!(msg, saved.trim());
    }
  }

  Future<void> _openRowMenu(AiQueuedMessage msg, List<AiQueuedMessage> managedList) async {
    NativeBridge.haptic(MicroHaptic.tap);
    final c = context.hubColors;
    final managedIdx = managedList.indexWhere((m) => m.id == msg.id);
    final canMoveTop = msg.managed && managedIdx > 0 && widget.onReorderManaged != null;
    const sendLabel = '立即发送';
    final canSteerNative = !msg.managed &&
        widget.canReply &&
        widget.isOrca &&
        widget.onSteerNative != null &&
        msg.text.trim().isNotEmpty;

    final action = await showModalBottomSheet<String>(
      context: context,
      backgroundColor: Colors.transparent,
      builder: (ctx) => SafeArea(
        child: Padding(
          padding: const EdgeInsets.fromLTRB(14, 0, 14, 14),
          child: Material(
            color: c.surface,
            shape: RoundedRectangleBorder(
              borderRadius: BorderRadius.circular(18),
              side: BorderSide(color: c.border),
            ),
            clipBehavior: Clip.antiAlias,
            child: Column(
              mainAxisSize: MainAxisSize.min,
              crossAxisAlignment: CrossAxisAlignment.stretch,
              children: [
                Padding(
                  padding: const EdgeInsets.fromLTRB(16, 14, 16, 10),
                  child: Column(
                    crossAxisAlignment: CrossAxisAlignment.start,
                    children: [
                      Text(
                        msg.managed ? '排队消息操作' : '电脑端原生排队消息',
                        style: TextStyle(fontSize: 12, fontWeight: FontWeight.w700, color: c.dim),
                      ),
                      const SizedBox(height: 4),
                      Text(
                        msg.text.trim().isNotEmpty ? msg.text.trim() : '${msg.imageCount} 张图片附件',
                        maxLines: 2,
                        overflow: TextOverflow.ellipsis,
                        style: TextStyle(fontSize: 13.5, fontWeight: FontWeight.w600, color: c.text),
                      ),
                    ],
                  ),
                ),
                Divider(height: 1, color: c.borderSoft),
                if ((msg.managed || msg.isReturned) && widget.canReply && widget.onSendNow != null && !msg.isSending) ...[
                  ListTile(
                    dense: true,
                    leading: Transform.rotate(
                      angle: -math.pi / 6,
                      child: Icon(Icons.send_outlined, size: 19, color: c.blue),
                    ),
                    title: Text(sendLabel, style: TextStyle(fontSize: 14, fontWeight: FontWeight.w600, color: c.text)),
                    onTap: () => Navigator.of(ctx).pop('send_now'),
                  ),
                  Divider(height: 1, color: c.borderSoft),
                ] else if (canSteerNative) ...[
                  ListTile(
                    dense: true,
                    leading: Transform.rotate(
                      angle: -math.pi / 6,
                      child: Icon(Icons.send_outlined, size: 19, color: c.blue),
                    ),
                    title: Text(sendLabel, style: TextStyle(fontSize: 14, fontWeight: FontWeight.w600, color: c.text)),
                    onTap: () => Navigator.of(ctx).pop('steer_native'),
                  ),
                  Divider(height: 1, color: c.borderSoft),
                ],
                if (msg.managed && widget.onEditMessage != null && !msg.isSending) ...[
                  ListTile(
                    dense: true,
                    leading: Icon(Icons.edit_outlined, size: 19, color: c.text),
                    title: Text('编辑消息', style: TextStyle(fontSize: 14, fontWeight: FontWeight.w600, color: c.text)),
                    onTap: () => Navigator.of(ctx).pop('edit'),
                  ),
                  Divider(height: 1, color: c.borderSoft),
                ],
                if (canMoveTop) ...[
                  ListTile(
                    dense: true,
                    leading: Icon(Icons.vertical_align_top_rounded, size: 19, color: c.text),
                    title: Text('置顶优先发送', style: TextStyle(fontSize: 14, fontWeight: FontWeight.w600, color: c.text)),
                    onTap: () => Navigator.of(ctx).pop('move_top'),
                  ),
                  Divider(height: 1, color: c.borderSoft),
                ],
                if (msg.text.trim().isNotEmpty) ...[
                  ListTile(
                    dense: true,
                    leading: Icon(Icons.copy_rounded, size: 18, color: c.text),
                    title: Text('复制内容', style: TextStyle(fontSize: 14, fontWeight: FontWeight.w600, color: c.text)),
                    onTap: () => Navigator.of(ctx).pop('copy'),
                  ),
                ],
                if (!msg.managed && msg.text.trim().isNotEmpty && widget.onFillComposer != null) ...[
                  Divider(height: 1, color: c.borderSoft),
                  ListTile(
                    dense: true,
                    leading: Icon(Icons.edit_note_rounded, size: 20, color: c.text),
                    title: Text('填入输入框重新编辑', style: TextStyle(fontSize: 14, fontWeight: FontWeight.w600, color: c.text)),
                    onTap: () => Navigator.of(ctx).pop('fill'),
                  ),
                ],
                if (msg.managed && widget.onDeleteMessage != null && !msg.isSending) ...[
                  Divider(height: 1, color: c.borderSoft),
                  ListTile(
                    dense: true,
                    leading: Icon(Icons.delete_outline_rounded, size: 19, color: c.danger),
                    title: Text('取消排队', style: TextStyle(fontSize: 14, fontWeight: FontWeight.w600, color: c.danger)),
                    onTap: () => Navigator.of(ctx).pop('delete'),
                  ),
                ],
                if (!msg.managed)
                  Padding(
                    padding: const EdgeInsets.fromLTRB(16, 4, 16, 12),
                    child: Text(
                      '此消息由电脑端原生队列管理，直接编辑或撤回请在电脑端操作；从手机端发出的排队支持完整编辑、取消与排序。',
                      style: TextStyle(fontSize: 11.5, color: c.dim),
                    ),
                  ),
              ],
            ),
          ),
        ),
      ),
    );
    if (!mounted || action == null) return;
    switch (action) {
      case 'send_now':
        widget.onSendNow?.call(msg);
        break;
      case 'steer_native':
        await _confirmSteerNative(msg);
        break;
      case 'edit':
        await _openEditDialog(msg);
        break;
      case 'move_top':
        if (managedIdx > 0 && widget.onReorderManaged != null) {
          final next = managedList.map((m) => m.id).toList();
          final moved = next.removeAt(managedIdx);
          next.insert(0, moved);
          widget.onReorderManaged!(next);
        }
        break;
      case 'copy':
        Clipboard.setData(ClipboardData(text: msg.text.trim()));
        NativeBridge.haptic(MicroHaptic.tap);
        AppToast.show('已复制排队消息');
        break;
      case 'fill':
        widget.onFillComposer?.call(msg.text.trim());
        break;
      case 'delete':
        widget.onDeleteMessage?.call(msg);
        break;
    }
  }

  @override
  Widget build(BuildContext context) {
    final msgs = widget.messages;
    if (msgs.isEmpty) return const SizedBox.shrink();

    final c = context.hubColors;
    final isDark = Theme.of(context).brightness == Brightness.dark;
    final managedMsgs = msgs.where((m) => m.managed).toList();
    final hasManaged = managedMsgs.isNotEmpty;
    final hasReturned = msgs.any((m) => m.isReturned);
    final allPaused = msgs.every((m) => m.isPaused);
    final hasHidden = !_showAll && msgs.length > _defaultVisibleCap;
    final visibleMsgs = hasHidden ? msgs.take(_defaultVisibleCap).toList() : msgs;
    final canDragReorder =
        widget.onReorderManaged != null &&
        managedMsgs.length >= 2 &&
        visibleMsgs.every((m) => m.managed);

    final borderColor = hasReturned
        ? c.danger.withValues(alpha: isDark ? 0.55 : 0.45)
        : allPaused
            ? c.amber.withValues(alpha: isDark ? 0.50 : 0.45)
            : c.border;

    final headerLabel = allPaused ? '已暂停 · ${msgs.length}' : '已排队 · ${msgs.length}';

    return Container(
      margin: const EdgeInsets.fromLTRB(14, 2, 14, 10),
      decoration: BoxDecoration(
        color: c.surfaceSoft,
        borderRadius: BorderRadius.circular(14),
        border: Border.all(color: borderColor),
      ),
      clipBehavior: Clip.antiAlias,
      child: Column(
        mainAxisSize: MainAxisSize.min,
        crossAxisAlignment: CrossAxisAlignment.stretch,
        children: [
          Padding(
            padding: const EdgeInsets.fromLTRB(13, 8, 8, 8),
            child: Row(
              children: [
                Expanded(
                  child: GestureDetector(
                    behavior: HitTestBehavior.opaque,
                    onTap: () {
                      NativeBridge.haptic(MicroHaptic.tap);
                      setState(() => _expanded = !_expanded);
                    },
                    child: Row(
                      children: [
                        if (hasReturned) ...[
                          Icon(Icons.error_outline_rounded, size: 14, color: c.danger),
                          const SizedBox(width: 5),
                        ] else if (allPaused) ...[
                          Icon(Icons.pause_circle_outline_rounded, size: 14, color: c.amber),
                          const SizedBox(width: 5),
                        ],
                        Text(
                          headerLabel,
                          style: TextStyle(
                            fontSize: 13,
                            fontWeight: FontWeight.w700,
                            color: hasReturned ? c.danger : (allPaused ? c.amber : c.dim),
                          ),
                        ),
                        if (hasReturned && !_expanded) ...[
                          const SizedBox(width: 8),
                          Flexible(
                            child: Text(
                              '发送异常',
                              maxLines: 1,
                              overflow: TextOverflow.ellipsis,
                              style: TextStyle(fontSize: 11.5, fontWeight: FontWeight.w700, color: c.danger),
                            ),
                          ),
                        ],
                      ],
                    ),
                  ),
                ),
                if (allPaused && hasManaged && widget.onClearAll != null) ...[
                  InkWell(
                    borderRadius: BorderRadius.circular(8),
                    onTap: widget.sending ? null : widget.onClearAll,
                    child: Padding(
                      padding: const EdgeInsets.symmetric(horizontal: 8, vertical: 4),
                      child: Text(
                        '清空',
                        style: TextStyle(fontSize: 12, fontWeight: FontWeight.w700, color: c.dim),
                      ),
                    ),
                  ),
                ],
                if (allPaused && hasManaged && widget.onResumeQueue != null) ...[
                  const SizedBox(width: 2),
                  InkWell(
                    borderRadius: BorderRadius.circular(8),
                    onTap: widget.sending ? null : widget.onResumeQueue,
                    child: Container(
                      padding: const EdgeInsets.symmetric(horizontal: 9, vertical: 4),
                      decoration: BoxDecoration(
                        color: c.surfacePill,
                        borderRadius: BorderRadius.circular(8),
                        border: Border.all(color: c.blue.withValues(alpha: 0.35)),
                      ),
                      child: Text(
                        '恢复',
                        style: TextStyle(fontSize: 12, fontWeight: FontWeight.w700, color: c.blue),
                      ),
                    ),
                  ),
                ] else if (managedMsgs.length >= 2 && widget.canReply && widget.onSendAll != null) ...[
                  InkWell(
                    borderRadius: BorderRadius.circular(8),
                    onTap: widget.sending
                        ? null
                        : () {
                            NativeBridge.haptic(MicroHaptic.tap);
                            widget.onSendAll!();
                          },
                    child: Container(
                      padding: const EdgeInsets.symmetric(horizontal: 9, vertical: 4),
                      decoration: BoxDecoration(
                        color: c.surfacePill,
                        borderRadius: BorderRadius.circular(8),
                        border: Border.all(color: c.blue.withValues(alpha: 0.28)),
                      ),
                      child: Text(
                        '全部发送',
                        style: TextStyle(
                          fontSize: 12,
                          fontWeight: FontWeight.w700,
                          color: widget.sending ? c.dim : c.blue,
                        ),
                      ),
                    ),
                  ),
                ],
                const SizedBox(width: 2),
                InkWell(
                  borderRadius: BorderRadius.circular(8),
                  onTap: () {
                    NativeBridge.haptic(MicroHaptic.tap);
                    setState(() => _expanded = !_expanded);
                  },
                  child: Padding(
                    padding: const EdgeInsets.all(4),
                    child: Icon(
                      _expanded
                          ? Icons.keyboard_arrow_down_rounded
                          : Icons.keyboard_arrow_up_rounded,
                      size: 19,
                      color: c.dim,
                    ),
                  ),
                ),
              ],
            ),
          ),

          if (_expanded) ...[
            Divider(height: 1, color: c.borderSoft),
            ConstrainedBox(
              constraints: BoxConstraints(maxHeight: widget.compact ? 112 : 224),
              child: canDragReorder
                  ? ReorderableListView.builder(
                      primary: false,
                      shrinkWrap: true,
                      buildDefaultDragHandles: false,
                      padding: const EdgeInsets.symmetric(vertical: 2),
                      itemCount: visibleMsgs.length,
                      proxyDecorator: (child, index, animation) => Material(
                        color: c.surfacePill,
                        elevation: 4,
                        borderRadius: BorderRadius.circular(10),
                        child: child,
                      ),
                      onReorder: (oldIndex, newIndex) {
                        if (newIndex > oldIndex) newIndex--;
                        if (oldIndex == newIndex) return;
                        NativeBridge.haptic(MicroHaptic.tap);
                        final ids = managedMsgs.map((m) => m.id).toList();
                        final moved = ids.removeAt(oldIndex);
                        ids.insert(newIndex.clamp(0, ids.length), moved);
                        widget.onReorderManaged!(ids);
                      },
                      itemBuilder: (ctx, i) {
                        final msg = visibleMsgs[i];
                        final key = _rowKey(msg, i);
                        return KeyedSubtree(
                          key: ValueKey('q-$key'),
                          child: _OrcaQueuedRow(
                            message: msg,
                            currentProvider: widget.currentProvider,
                            dragIndex: i,
                            draggable: true,
                            expanded: _expandedRowIds.contains(key),
                            canSendNow: widget.canReply && !widget.sending && !msg.isSending && widget.onSendNow != null,
                            sendTooltip: '立即发送',
                            onToggleExpand: () {
                              NativeBridge.haptic(MicroHaptic.tap);
                              setState(() {
                                if (!_expandedRowIds.remove(key)) _expandedRowIds.add(key);
                              });
                            },
                            onLongPress: msg.managed && !msg.isSending ? () => _openEditDialog(msg) : null,
                            onSendNow: () => widget.onSendNow?.call(msg),
                            onMore: () => _openRowMenu(msg, managedMsgs),
                          ),
                        );
                      },
                    )
                  : ListView.builder(
                      primary: false,
                      shrinkWrap: true,
                      padding: const EdgeInsets.only(bottom: 4),
                      itemCount: visibleMsgs.length,
                      itemBuilder: (ctx, i) {
                        final msg = visibleMsgs[i];
                        final key = _rowKey(msg, i);
                        final canManagedSend = (msg.managed || msg.isReturned) &&
                            widget.canReply &&
                            !widget.sending &&
                            !msg.isSending &&
                            widget.onSendNow != null;
                        final canNativeSteer = !msg.managed &&
                            !msg.isReturned &&
                            widget.isOrca &&
                            widget.canReply &&
                            !widget.sending &&
                            msg.text.trim().isNotEmpty &&
                            widget.onSteerNative != null;
                        return _OrcaQueuedRow(
                          message: msg,
                          currentProvider: widget.currentProvider,
                          dragIndex: i,
                          draggable: false,
                          expanded: _expandedRowIds.contains(key),
                          canSendNow: canManagedSend || canNativeSteer,
                          sendIsNativeSteer: !canManagedSend && canNativeSteer,
                          sendTooltip: '立即发送',
                          onToggleExpand: () {
                            NativeBridge.haptic(MicroHaptic.tap);
                            setState(() {
                              if (!_expandedRowIds.remove(key)) _expandedRowIds.add(key);
                            });
                          },
                          onLongPress: msg.managed && !msg.isSending ? () => _openEditDialog(msg) : null,
                          onSendNow: canManagedSend
                              ? () => widget.onSendNow?.call(msg)
                              : () => _confirmSteerNative(msg),
                          onMore: () => _openRowMenu(msg, managedMsgs),
                        );
                      },
                    ),
            ),
            if (msgs.length > _defaultVisibleCap) ...[
              Divider(height: 1, color: c.borderSoft),
              InkWell(
                onTap: () {
                  NativeBridge.haptic(MicroHaptic.tap);
                  setState(() => _showAll = !_showAll);
                },
                child: Padding(
                  padding: const EdgeInsets.symmetric(horizontal: 12, vertical: 7),
                  child: Row(
                    mainAxisAlignment: MainAxisAlignment.center,
                    children: [
                      Text(
                        _showAll
                            ? '收起至前 $_defaultVisibleCap 条'
                            : '展开其余 ${msgs.length - _defaultVisibleCap} 条排队消息',
                        style: TextStyle(
                          fontSize: 11.5,
                          fontWeight: FontWeight.w600,
                          color: c.blue,
                        ),
                      ),
                    ],
                  ),
                ),
              ),
            ],
          ],
        ],
      ),
    );
  }
}

class _OrcaQueuedRow extends StatelessWidget {
  const _OrcaQueuedRow({
    required this.message,
    required this.currentProvider,
    required this.dragIndex,
    required this.draggable,
    required this.expanded,
    required this.canSendNow,
    this.sendIsNativeSteer = false,
    this.sendTooltip = '立即发送',
    required this.onToggleExpand,
    this.onLongPress,
    required this.onSendNow,
    required this.onMore,
  });

  final AiQueuedMessage message;
  final String currentProvider;
  final int dragIndex;
  final bool draggable;
  final bool expanded;
  final bool canSendNow;
  final bool sendIsNativeSteer;
  final String sendTooltip;
  final VoidCallback onToggleExpand;
  final VoidCallback? onLongPress;
  final VoidCallback onSendNow;
  final VoidCallback onMore;

  static String _normalizeAgent(String raw) {
    final s = raw.trim().toLowerCase();
    if (s.startsWith('codex')) return 'codex';
    if (s.startsWith('antigravity') || s == 'agy') return 'antigravity';
    if (s.startsWith('claude')) return 'claude';
    if (s.startsWith('deepseek')) return 'deepseek';
    if (s.startsWith('workbuddy')) return 'workbuddy';
    return s;
  }

  String _formatTargetAgent(String raw) => switch (_normalizeAgent(raw)) {
        'codex' => 'Codex',
        'antigravity' => 'Antigravity',
        'claude' => 'Claude',
        'workbuddy' => 'WorkBuddy',
        'deepseek' => 'DeepSeek',
        _ => raw.trim(),
      };

  @override
  Widget build(BuildContext context) {
    final c = context.hubColors;
    final cleanText = message.text.trim();
    final displayText = cleanText.isNotEmpty
        ? cleanText
        : (message.imageCount == 1 ? '图片附件' : '${message.imageCount} 张图片附件');

    Widget? leading;
    if (message.isSending) {
      leading = SizedBox(
        width: 22,
        height: 22,
        child: Center(
          child: SizedBox(
            width: 13,
            height: 13,
            child: CircularProgressIndicator(strokeWidth: 1.8, color: c.blue),
          ),
        ),
      );
    } else if (draggable && message.managed) {
      leading = ReorderableDragStartListener(
        index: dragIndex,
        child: SizedBox(
          width: 22,
          height: 32,
          child: Center(
            child: Icon(
              Icons.drag_indicator_rounded,
              size: 16,
              color: c.dim.withValues(alpha: 0.72),
            ),
          ),
        ),
      );
    } else if (message.isReturned) {
      leading = SizedBox(
        width: 22,
        height: 22,
        child: Center(child: Icon(Icons.error_outline_rounded, size: 15, color: c.danger)),
      );
    } else if (message.isPaused) {
      leading = SizedBox(
        width: 22,
        height: 22,
        child: Center(child: Icon(Icons.pause_circle_outline_rounded, size: 15, color: c.amber)),
      );
    } else if (message.isSteer) {
      leading = SizedBox(
        width: 22,
        height: 22,
        child: Center(child: Icon(Icons.bolt_rounded, size: 15, color: c.amber)),
      );
    }

    final normTarget = _normalizeAgent(message.targetAgent);
    final normCurrent = _normalizeAgent(currentProvider);
    final isRealSwitch = normTarget.isNotEmpty && (normCurrent.isEmpty || normTarget != normCurrent);

    String? tagText;
    Color tagColor = c.dim;
    if (message.isSending) {
      tagText = '发送中';
      tagColor = c.blue;
    } else if (message.isReturned) {
      tagText = '发送异常';
      tagColor = c.danger;
    } else if (message.isPaused) {
      tagText = '已暂停';
      tagColor = c.amber;
    } else if (message.isSteer) {
      tagText = '插队';
      tagColor = c.amber;
    } else if (isRealSwitch) {
      tagText = '切换至 ${_formatTargetAgent(message.targetAgent)}';
      tagColor = c.blue;
    }

    return Padding(
      padding: EdgeInsets.fromLTRB(leading != null ? 8 : 13, 8, 6, 8),
      child: Row(
        crossAxisAlignment: CrossAxisAlignment.center,
        children: [
          if (leading != null) ...[
            leading,
            const SizedBox(width: 4),
          ],
          Expanded(
            child: GestureDetector(
              behavior: HitTestBehavior.opaque,
              onTap: onToggleExpand,
              onLongPress: onLongPress,
              child: Column(
                crossAxisAlignment: CrossAxisAlignment.start,
                mainAxisSize: MainAxisSize.min,
                children: [
                  Row(
                    children: [
                      Text(
                        '你',
                        style: TextStyle(
                          fontSize: 11.5,
                          fontWeight: FontWeight.w600,
                          color: c.dim,
                        ),
                      ),
                      if (tagText != null) ...[
                        Text(' · ', style: TextStyle(fontSize: 11.5, color: c.dim)),
                        Flexible(
                          child: Text(
                            tagText,
                            maxLines: 1,
                            overflow: TextOverflow.ellipsis,
                            style: TextStyle(
                              fontSize: 11,
                              fontWeight: FontWeight.w700,
                              color: tagColor,
                            ),
                          ),
                        ),
                      ],
                      if (message.imageCount > 0) ...[
                        const SizedBox(width: 6),
                        Icon(Icons.image_outlined, size: 12, color: c.dim),
                        const SizedBox(width: 2),
                        Text(
                          '${message.imageCount}',
                          style: TextStyle(fontSize: 11, fontWeight: FontWeight.w600, color: c.dim),
                        ),
                      ],
                    ],
                  ),
                  const SizedBox(height: 2),
                  Text(
                    displayText,
                    maxLines: expanded ? 10 : 1,
                    overflow: TextOverflow.ellipsis,
                    style: TextStyle(
                      fontSize: 13.5,
                      height: 1.38,
                      fontWeight: FontWeight.w500,
                      color: c.text,
                    ),
                  ),
                  if (message.isReturned && message.reason.trim().isNotEmpty) ...[
                    const SizedBox(height: 2),
                    Text(
                      message.reason.trim(),
                      maxLines: expanded ? 3 : 1,
                      overflow: TextOverflow.ellipsis,
                      style: TextStyle(fontSize: 11, color: c.danger),
                    ),
                  ],
                ],
              ),
            ),
          ),
          if (canSendNow) ...[
            const SizedBox(width: 4),
            Tooltip(
              message: message.isReturned ? '重新发送' : sendTooltip,
              child: InkWell(
                borderRadius: BorderRadius.circular(18),
                onTap: () {
                  NativeBridge.haptic(MicroHaptic.tap);
                  onSendNow();
                },
                child: Padding(
                  padding: const EdgeInsets.all(7),
                  child: Transform.rotate(
                    angle: -math.pi / 6,
                    child: Icon(
                      Icons.send_outlined,
                      size: 17,
                      color: message.isReturned
                          ? c.danger
                          : (sendIsNativeSteer ? c.dim : c.text.withValues(alpha: 0.85)),
                    ),
                  ),
                ),
              ),
            ),
          ],
          Tooltip(
            message: '更多操作',
            child: InkWell(
              borderRadius: BorderRadius.circular(18),
              onTap: onMore,
              child: Padding(
                padding: const EdgeInsets.all(7),
                child: Icon(Icons.more_horiz_rounded, size: 19, color: c.dim),
              ),
            ),
          ),
        ],
      ),
    );
  }
}

class _EditQueuedMessageSheet extends StatefulWidget {
  const _EditQueuedMessageSheet({required this.initialText});

  final String initialText;

  @override
  State<_EditQueuedMessageSheet> createState() => _EditQueuedMessageSheetState();
}

class _EditQueuedMessageSheetState extends State<_EditQueuedMessageSheet> {
  late final TextEditingController _ctrl;

  @override
  void initState() {
    super.initState();
    _ctrl = TextEditingController(text: widget.initialText);
  }

  @override
  void dispose() {
    _ctrl.dispose();
    super.dispose();
  }

  @override
  Widget build(BuildContext context) {
    final c = context.hubColors;
    final bottomInset = MediaQuery.viewInsetsOf(context).bottom;
    return Padding(
      padding: EdgeInsets.only(bottom: bottomInset),
      child: Container(
        margin: const EdgeInsets.fromLTRB(12, 0, 12, 12),
        padding: const EdgeInsets.fromLTRB(16, 14, 16, 14),
        decoration: BoxDecoration(
          color: c.surface,
          borderRadius: BorderRadius.circular(18),
          border: Border.all(color: c.border),
        ),
        child: SafeArea(
          top: false,
          child: Column(
            mainAxisSize: MainAxisSize.min,
            crossAxisAlignment: CrossAxisAlignment.stretch,
            children: [
              Row(
                children: [
                  Text(
                    '编辑排队消息',
                    style: TextStyle(fontSize: 15, fontWeight: FontWeight.w700, color: c.text),
                  ),
                  const Spacer(),
                  TextButton(
                    onPressed: () => Navigator.of(context).pop(),
                    child: Text('取消', style: TextStyle(color: c.dim)),
                  ),
                  FilledButton(
                    style: FilledButton.styleFrom(
                      backgroundColor: c.blue,
                      padding: const EdgeInsets.symmetric(horizontal: 14, vertical: 6),
                      minimumSize: const Size(0, 34),
                      shape: RoundedRectangleBorder(borderRadius: BorderRadius.circular(9)),
                    ),
                    onPressed: () {
                      final v = _ctrl.text.trim();
                      if (v.isNotEmpty) Navigator.of(context).pop(v);
                    },
                    child: const Text('保存', style: TextStyle(fontSize: 13, fontWeight: FontWeight.w700)),
                  ),
                ],
              ),
              const SizedBox(height: 8),
              Container(
                padding: const EdgeInsets.symmetric(horizontal: 12, vertical: 6),
                decoration: BoxDecoration(
                  color: c.surfaceSoft,
                  borderRadius: BorderRadius.circular(12),
                  border: Border.all(color: c.border),
                ),
                child: TextField(
                  controller: _ctrl,
                  autofocus: true,
                  minLines: 2,
                  maxLines: 6,
                  style: TextStyle(fontSize: 13.5, height: 1.4, color: c.text),
                  decoration: const InputDecoration(
                    border: InputBorder.none,
                    isDense: true,
                    hintText: '输入修改后的内容…',
                  ),
                ),
              ),
            ],
          ),
        ),
      ),
    );
  }
}
