import 'dart:convert';
import 'dart:math' as math;

import 'package:flutter/material.dart';
import 'package:flutter/services.dart';

import '../models/hub_models.dart';
import '../services/native_bridge.dart';
import '../theme/app_theme.dart';
import 'app_toast.dart';

/// Formats a user's selections from an [AiInteractivePrompt] into a clear reply
/// string suitable for official CLI submission (e.g. `orca agent send`).
String formatInteractivePromptReply(
  AiInteractivePrompt prompt,
  Map<String, Set<String>> selectedIdsByQid,
  Map<String, String> otherTextByQid,
) {
  final questions = prompt.questions;
  if (questions.isEmpty) return '';

  String answerFor(AiPromptQuestion q) {
    final ids = selectedIdsByQid[q.id] ?? const <String>{};
    final byId = {for (final o in q.options) o.id: o.label};
    final parts = <String>[];
    for (final o in q.options) {
      if (ids.contains(o.id)) {
        final lbl = byId[o.id] ?? o.label;
        if (lbl.isNotEmpty) parts.add(lbl);
      }
    }
    final other = (otherTextByQid[q.id] ?? '').trim();
    if (other.isNotEmpty) parts.add(other);
    return parts.join('、');
  }

  if (questions.length == 1) {
    final q = questions.first;
    final ids = selectedIdsByQid[q.id] ?? const <String>{};
    final other = (otherTextByQid[q.id] ?? '').trim();
    if (prompt.isApproval) {
      final presetLabels = <String>[
        for (final o in q.options)
          if (ids.contains(o.id) && o.label.isNotEmpty) o.label,
      ];
      final chosen = presetLabels.join('、');
      if (chosen.isNotEmpty && other.isNotEmpty) return '$chosen：$other';
      if (chosen.isNotEmpty) return chosen;
      return other;
    }
    final ans = answerFor(q);
    if (ans.isEmpty) return '';
    final hasPreset = ids.isNotEmpty;
    return hasPreset ? '选择：$ans' : ans;
  }

  final lines = <String>[];
  for (var i = 0; i < questions.length; i++) {
    final q = questions[i];
    final ans = answerFor(q);
    if (ans.isEmpty) continue;
    final heading = q.header.trim().isNotEmpty ? q.header.trim() : q.question.trim();
    final shortHead = heading.length > 28 ? '${heading.substring(0, 28)}…' : heading;
    lines.add('${i + 1}. $shortHead：$ans');
  }
  return lines.join('\n');
}

/// Formats answers for Codex's native `request_user_input_async` tool using the
/// exact `<send_user_message_question_reply>` JSON payload Codex Desktop emits.
String formatCodexAsyncQuestionReply(
  AiInteractivePrompt prompt,
  Map<String, Set<String>> selectedIdsByQid,
  Map<String, String> otherTextByQid,
) {
  const prefix = 'codex-asyncq-';
  if (!prompt.itemId.startsWith(prefix)) return '';
  final callId = prompt.itemId.substring(prefix.length).trim();
  if (callId.isEmpty) return '';

  final entries = <Map<String, String>>[];
  for (var i = 0; i < prompt.questions.length; i++) {
    final q = prompt.questions[i];
    final ids = selectedIdsByQid[q.id] ?? const <String>{};
    final parts = <String>[
      for (final o in q.options)
        if (ids.contains(o.id) && o.label.isNotEmpty) o.label,
    ];
    final other = (otherTextByQid[q.id] ?? '').trim();
    if (other.isNotEmpty) parts.add(other);
    final answer = parts.join('、');
    if (answer.isEmpty) continue;
    entries.add({
      'questionItemId': jsonEncode(['request_user_input_async', callId, i]),
      'question': q.question,
      'answer': answer,
    });
  }
  if (entries.isEmpty) return '';
  return '<send_user_message_question_reply>\n${jsonEncode(entries)}\n</send_user_message_question_reply>';
}

/// Orca-style docked interactive confirmation card pinned above the composer
/// when a session has an active pending `question` or `approval`.
class OrcaInteractivePromptDock extends StatefulWidget {
  const OrcaInteractivePromptDock({
    super.key,
    required this.prompt,
    required this.canReply,
    required this.sending,
    required this.onSendSelection,
    required this.onOpenRemoteDesktop,
    this.source = 'Orca',
    this.maxHeight,
    this.forceCollapsed = false,
    this.compactChrome = false,
    this.onInputFocusChanged,
    this.onRequestExpand,
    this.onSendStructuredSelection,
  });

  final AiInteractivePrompt prompt;
  final bool canReply;
  final bool sending;
  final ValueChanged<String> onSendSelection;
  final VoidCallback onOpenRemoteDesktop;
  final String source;
  final double? maxHeight;
  final bool forceCollapsed;
  final bool compactChrome;
  final ValueChanged<bool>? onInputFocusChanged;
  final VoidCallback? onRequestExpand;
  final void Function(String wirePayload, String displaySummary)? onSendStructuredSelection;

  @override
  State<OrcaInteractivePromptDock> createState() => _OrcaInteractivePromptDockState();
}

class _OrcaInteractivePromptDockState extends State<OrcaInteractivePromptDock> {
  bool _collapsed = false;
  int _currentIdx = 0;
  bool _anyInputFocused = false;
  final ScrollController _bodyScrollCtrl = ScrollController();
  final Map<String, Set<String>> _selectedByQid = {};
  final Map<String, bool> _otherActiveByQid = {};
  final Map<String, TextEditingController> _otherCtrls = {};
  final Map<String, FocusNode> _otherFocusNodes = {};
  final Map<String, GlobalKey> _otherFieldKeys = {};

  bool get _isCodexAsync =>
      widget.source == 'Codex' && widget.prompt.itemId.startsWith('codex-asyncq-');

  @override
  void initState() {
    super.initState();
    _syncControllers();
    NativeBridge.imeAnimating.addListener(_onImeMetricsChanged);
    NativeBridge.imeBottomPx.addListener(_onImeMetricsChanged);
  }

  @override
  void didUpdateWidget(covariant OrcaInteractivePromptDock oldWidget) {
    super.didUpdateWidget(oldWidget);
    if (oldWidget.prompt.itemId != widget.prompt.itemId ||
        oldWidget.prompt.revision != widget.prompt.revision ||
        oldWidget.prompt.questions.length != widget.prompt.questions.length) {
      _selectedByQid.clear();
      _otherActiveByQid.clear();
      _disposeControllers();
      _currentIdx = 0;
      _collapsed = false;
      _setAnyInputFocused(false);
      _syncControllers();
    } else if (oldWidget.maxHeight != widget.maxHeight && _anyInputFocused) {
      _scheduleEnsureFocusedVisible();
    }
  }

  void _disposeControllers() {
    for (final ctrl in _otherCtrls.values) {
      ctrl.dispose();
    }
    _otherCtrls.clear();
    for (final node in _otherFocusNodes.values) {
      node.dispose();
    }
    _otherFocusNodes.clear();
    _otherFieldKeys.clear();
  }

  @override
  void dispose() {
    NativeBridge.imeAnimating.removeListener(_onImeMetricsChanged);
    NativeBridge.imeBottomPx.removeListener(_onImeMetricsChanged);
    final notifyBlur = _anyInputFocused ? widget.onInputFocusChanged : null;
    _anyInputFocused = false;
    if (notifyBlur != null) {
      WidgetsBinding.instance.addPostFrameCallback((_) => notifyBlur(false));
    }
    _disposeControllers();
    _bodyScrollCtrl.dispose();
    super.dispose();
  }

  void _setAnyInputFocused(bool focused, {bool notifyOnly = false}) {
    if (_anyInputFocused == focused) return;
    _anyInputFocused = focused;
    widget.onInputFocusChanged?.call(focused);
    if (!notifyOnly && mounted) {
      setState(() {});
    }
  }

  void _onAnyFieldFocusChanged() {
    final focused = _otherFocusNodes.values.any((n) => n.hasFocus);
    _setAnyInputFocused(focused);
    if (focused) {
      _scheduleEnsureFocusedVisible();
    }
  }

  void _onImeMetricsChanged() {
    if (!mounted || !_anyInputFocused) return;
    if (!NativeBridge.imeAnimating.value) {
      _scheduleEnsureFocusedVisible();
    }
  }

  void _scheduleEnsureFieldVisible(String qid) {
    WidgetsBinding.instance.addPostFrameCallback((_) {
      if (!mounted) return;
      final ctx = _otherFieldKeys[qid]?.currentContext;
      if (ctx != null) {
        Scrollable.ensureVisible(
          ctx,
          alignment: 0.9,
          duration: const Duration(milliseconds: 160),
          curve: Curves.easeOutCubic,
        );
      }
    });
  }

  void _scheduleEnsureFocusedVisible() {
    WidgetsBinding.instance.addPostFrameCallback((_) {
      if (!mounted || !_anyInputFocused) return;
      for (final entry in _otherFocusNodes.entries) {
        if (!entry.value.hasFocus) continue;
        final ctx = _otherFieldKeys[entry.key]?.currentContext;
        if (ctx != null) {
          Scrollable.ensureVisible(
            ctx,
            alignment: 0.9,
            duration: const Duration(milliseconds: 160),
            curve: Curves.easeOutCubic,
          );
        }
        break;
      }
    });
  }

  void _syncControllers() {
    for (final q in widget.prompt.questions) {
      _otherCtrls.putIfAbsent(q.id, () => TextEditingController());
      _otherFocusNodes.putIfAbsent(q.id, () {
        final node = FocusNode();
        node.addListener(_onAnyFieldFocusChanged);
        return node;
      });
      _otherFieldKeys.putIfAbsent(q.id, () => GlobalKey());
      if (!widget.prompt.isApproval && q.options.isEmpty && q.allowOther) {
        _otherActiveByQid[q.id] = true;
      }
    }
    if (_currentIdx >= widget.prompt.questions.length) {
      _currentIdx = 0;
    }
  }

  bool _isQuestionAnswered(AiPromptQuestion q) {
    final ids = _selectedByQid[q.id];
    if (ids != null && ids.isNotEmpty) return true;
    final other = _otherCtrls[q.id]?.text.trim() ?? '';
    return other.isNotEmpty;
  }

  bool get _hasAnyAnswer {
    for (final q in widget.prompt.questions) {
      if (_isQuestionAnswered(q)) return true;
    }
    return false;
  }

  int get _answeredCount {
    var count = 0;
    for (final q in widget.prompt.questions) {
      if (_isQuestionAnswered(q)) count++;
    }
    return count;
  }

  void _toggleOption(AiPromptQuestion q, AiPromptOption opt) {
    NativeBridge.haptic(MicroHaptic.tap);
    bool shouldRevealReason = false;
    setState(() {
      final set = _selectedByQid.putIfAbsent(q.id, () => <String>{});
      if (q.multiSelect) {
        if (!set.remove(opt.id)) set.add(opt.id);
      } else {
        if (set.length == 1 && set.contains(opt.id)) {
          set.clear();
        } else {
          set
            ..clear()
            ..add(opt.id);
          if (widget.prompt.isApproval) {
            if (opt.intent == 'reject_once') {
              _otherActiveByQid[q.id] = true;
              shouldRevealReason = true;
            }
          } else {
            _otherActiveByQid[q.id] = false;
            _otherCtrls[q.id]?.clear();
          }
        }
      }
    });
    if (shouldRevealReason) {
      _scheduleEnsureFieldVisible(q.id);
    }
  }

  void _toggleOther(AiPromptQuestion q) {
    NativeBridge.haptic(MicroHaptic.tap);
    final next = !(_otherActiveByQid[q.id] == true);
    setState(() {
      _otherActiveByQid[q.id] = next;
      if (next && !q.multiSelect && !widget.prompt.isApproval) {
        _selectedByQid[q.id]?.clear();
      }
      if (!next) {
        _otherCtrls[q.id]?.clear();
        _otherFocusNodes[q.id]?.unfocus();
      }
    });
    if (next) {
      WidgetsBinding.instance.addPostFrameCallback((_) {
        if (!mounted) return;
        _otherFocusNodes[q.id]?.requestFocus();
        _scheduleEnsureFocusedVisible();
      });
    }
  }

  void _submitSelection() {
    final otherMap = <String, String>{
      for (final entry in _otherCtrls.entries)
        if (_otherActiveByQid[entry.key] == true || entry.value.text.trim().isNotEmpty)
          entry.key: entry.value.text.trim(),
    };
    final displaySummary = formatInteractivePromptReply(widget.prompt, _selectedByQid, otherMap);
    final wirePayload = _isCodexAsync
        ? formatCodexAsyncQuestionReply(widget.prompt, _selectedByQid, otherMap)
        : displaySummary;
    if (wirePayload.isEmpty) return;
    FocusManager.instance.primaryFocus?.unfocus();
    if (widget.onSendStructuredSelection != null) {
      widget.onSendStructuredSelection!(wirePayload, displaySummary);
    } else {
      widget.onSendSelection(wirePayload);
    }
  }

  String _footerHelperText() {
    if (!widget.canReply) {
      return '当前来源暂无外部提交接口，请点「远程桌面点选」完成确认。';
    }
    if (_isCodexAsync) {
      return '支持单选、自由填写或跳过不确定项；提交后将立即发送给运行中的 Codex。';
    }
    switch (widget.source) {
      case 'Codex':
        return '文本选择将通过官方 Codex CLI 排队发送；终端阻塞审批请点「远程桌面点选」。';
      case 'Antigravity':
        return '文本选择将通过官方 agy CLI 发送；IDE 阻塞弹窗请点「远程桌面点选」。';
      default:
        return '文本选择将通过官方 Orca CLI 发送；若为阻塞式原生弹窗请点「远程桌面点选」。';
    }
  }

  @override
  Widget build(BuildContext context) {
    final c = context.hubColors;
    final prompt = widget.prompt;
    final questions = prompt.questions;
    if (questions.isEmpty) return const SizedBox.shrink();

    final safeIdx = _currentIdx.clamp(0, questions.length - 1);
    final currentQ = questions[safeIdx];
    final isMultiQ = questions.length > 1;
    final fallbackMaxH = (MediaQuery.sizeOf(context).height * 0.48).clamp(200.0, 420.0);
    final resolvedMaxH = widget.maxHeight != null
        ? math.max(42.0, widget.maxHeight!)
        : fallbackMaxH;
    final effectiveCollapsed = widget.forceCollapsed || _collapsed || resolvedMaxH < 126.0;
    final compact = widget.compactChrome || _anyInputFocused || resolvedMaxH < 250.0;
    final selectedIds = _selectedByQid[currentQ.id] ?? const <String>{};
    final otherActive = _otherActiveByQid[currentQ.id] == true ||
        (!prompt.isApproval && currentQ.options.isEmpty);
    final showOtherRow = prompt.isApproval || currentQ.allowOther || currentQ.options.isEmpty;

    return Container(
      constraints: BoxConstraints(maxHeight: resolvedMaxH),
      margin: EdgeInsets.fromLTRB(12, compact ? 4 : 8, 12, 2),
      decoration: BoxDecoration(
        color: c.surface,
        borderRadius: BorderRadius.circular(14),
        border: Border.all(color: c.amber.withValues(alpha: 0.50), width: 1.15),
        boxShadow: [
          BoxShadow(
            color: Colors.black.withValues(alpha: 0.06),
            blurRadius: 10,
            offset: const Offset(0, -2),
          ),
        ],
      ),
      clipBehavior: Clip.antiAlias,
      child: Column(
        mainAxisSize: MainAxisSize.min,
        crossAxisAlignment: CrossAxisAlignment.stretch,
        children: [
          // Collapsible Orca-style prompt header
          InkWell(
            onTap: () {
              NativeBridge.haptic(MicroHaptic.tap);
              if (widget.forceCollapsed) {
                widget.onRequestExpand?.call();
                setState(() => _collapsed = false);
              } else {
                setState(() => _collapsed = !_collapsed);
              }
            },
            child: Container(
              padding: EdgeInsets.fromLTRB(12, compact ? 6 : 9, 10, compact ? 6 : 9),
              color: c.amberSoft.withValues(alpha: 0.55),
              child: Row(
                children: [
                  Container(
                    padding: const EdgeInsets.symmetric(horizontal: 7, vertical: 2.5),
                    decoration: BoxDecoration(
                      color: c.amber.withValues(alpha: 0.16),
                      borderRadius: BorderRadius.circular(6),
                      border: Border.all(color: c.amber.withValues(alpha: 0.35)),
                    ),
                    child: Row(
                      mainAxisSize: MainAxisSize.min,
                      children: [
                        Icon(
                          prompt.isApproval
                              ? Icons.verified_user_outlined
                              : Icons.help_outline_rounded,
                          size: 13,
                          color: c.amber,
                        ),
                        const SizedBox(width: 4),
                        Text(
                          prompt.isApproval ? '需要审批' : '待确认',
                          style: TextStyle(
                            fontSize: 11,
                            fontWeight: FontWeight.w800,
                            color: c.amber,
                          ),
                        ),
                      ],
                    ),
                  ),
                  const SizedBox(width: 8),
                  Expanded(
                    child: Text(
                      effectiveCollapsed
                          ? (prompt.title.isNotEmpty ? prompt.title : currentQ.question)
                          : isMultiQ
                              ? '共 ${questions.length} 题 · 已选 $_answeredCount/${questions.length}'
                              : (prompt.isApproval ? '等待操作权限确认' : '请选择处理方案'),
                      maxLines: 1,
                      overflow: TextOverflow.ellipsis,
                      style: TextStyle(
                        fontSize: 12,
                        fontWeight: FontWeight.w700,
                        color: c.text,
                      ),
                    ),
                  ),
                  if (isMultiQ && !effectiveCollapsed)
                    Container(
                      margin: const EdgeInsets.only(right: 4),
                      padding: const EdgeInsets.symmetric(horizontal: 6, vertical: 1.5),
                      decoration: BoxDecoration(
                        color: c.surface,
                        borderRadius: BorderRadius.circular(999),
                        border: Border.all(color: c.borderSoft),
                      ),
                      child: Text(
                        '${safeIdx + 1} / ${questions.length}',
                        style: TextStyle(fontSize: 10.5, fontWeight: FontWeight.w800, color: c.blue),
                      ),
                    ),
                  Icon(
                    effectiveCollapsed ? Icons.keyboard_arrow_up_rounded : Icons.keyboard_arrow_down_rounded,
                    size: 20,
                    color: c.dim,
                  ),
                ],
              ),
            ),
          ),

          if (!effectiveCollapsed) ...[
            if (isMultiQ)
              Padding(
                padding: EdgeInsets.fromLTRB(12, compact ? 5 : 8, 12, 2),
                child: SingleChildScrollView(
                  scrollDirection: Axis.horizontal,
                  child: Row(
                    children: [
                      for (var i = 0; i < questions.length; i++) ...[
                        if (i > 0) const SizedBox(width: 6),
                        _buildQuestionTab(c, i, questions[i], i == safeIdx),
                      ],
                    ],
                  ),
                ),
              ),

            Flexible(
              fit: FlexFit.loose,
              child: SingleChildScrollView(
                controller: _bodyScrollCtrl,
                padding: EdgeInsets.fromLTRB(12, compact ? 6 : 9, 12, compact ? 6 : 8),
                child: Column(
                  crossAxisAlignment: CrossAxisAlignment.stretch,
                  children: [
                    Row(
                      crossAxisAlignment: CrossAxisAlignment.start,
                      children: [
                        Expanded(
                          child: Text(
                            prompt.isApproval
                                ? (prompt.title.isNotEmpty ? prompt.title : currentQ.question)
                                : currentQ.question,
                            style: TextStyle(
                              fontSize: 13.5,
                              height: 1.4,
                              fontWeight: FontWeight.w700,
                              color: c.text,
                            ),
                          ),
                        ),
                        if (currentQ.multiSelect) ...[
                          const SizedBox(width: 6),
                          Container(
                            padding: const EdgeInsets.symmetric(horizontal: 6, vertical: 2),
                            decoration: BoxDecoration(
                              color: c.surfacePill,
                              borderRadius: BorderRadius.circular(6),
                            ),
                            child: Text(
                              '可多选',
                              style: TextStyle(fontSize: 10, fontWeight: FontWeight.w700, color: c.blue),
                            ),
                          ),
                        ],
                      ],
                    ),
                    if (prompt.isApproval && prompt.description.isNotEmpty) ...[
                      const SizedBox(height: 6),
                      Container(
                        padding: const EdgeInsets.symmetric(horizontal: 10, vertical: 7),
                        decoration: BoxDecoration(
                          color: c.surfaceSoft,
                          borderRadius: BorderRadius.circular(9),
                          border: Border.all(color: c.borderSoft),
                        ),
                        child: SelectableText(
                          prompt.description,
                          style: TextStyle(fontSize: 12, height: 1.4, color: c.dim),
                        ),
                      ),
                    ],
                    if (currentQ.options.isNotEmpty) ...[
                      const SizedBox(height: 8),
                      for (var i = 0; i < currentQ.options.length; i++) ...[
                        if (i > 0) const SizedBox(height: 6),
                        _buildOptionRow(
                          c: c,
                          question: currentQ,
                          option: currentQ.options[i],
                          index: i,
                          selected: selectedIds.contains(currentQ.options[i].id),
                          isApproval: prompt.isApproval,
                        ),
                      ],
                    ],
                    if (showOtherRow) ...[
                      const SizedBox(height: 6),
                      _buildOtherRow(c, currentQ, otherActive, isApproval: prompt.isApproval),
                    ],
                  ],
                ),
              ),
            ),

            Divider(height: 1, color: c.borderSoft),
            Padding(
              padding: EdgeInsets.fromLTRB(12, compact ? 6 : 8, 12, compact ? 6 : 9),
              child: Column(
                crossAxisAlignment: CrossAxisAlignment.stretch,
                children: [
                  Row(
                    children: [
                      if (isMultiQ && safeIdx > 0) ...[
                        SizedBox(
                          height: 34,
                          child: OutlinedButton(
                            style: OutlinedButton.styleFrom(
                              padding: const EdgeInsets.symmetric(horizontal: 10),
                              side: BorderSide(color: c.border),
                              shape: RoundedRectangleBorder(borderRadius: BorderRadius.circular(9)),
                            ),
                            onPressed: () {
                              NativeBridge.haptic(MicroHaptic.tap);
                              setState(() => _currentIdx = safeIdx - 1);
                            },
                            child: Text('上一题', style: TextStyle(fontSize: 12, fontWeight: FontWeight.w700, color: c.text)),
                          ),
                        ),
                        const SizedBox(width: 6),
                      ],
                      SizedBox(
                        height: 34,
                        child: OutlinedButton.icon(
                          style: OutlinedButton.styleFrom(
                            padding: const EdgeInsets.symmetric(horizontal: 10),
                            foregroundColor: c.amber,
                            backgroundColor: c.amberSoft.withValues(alpha: 0.45),
                            side: BorderSide(color: c.amber.withValues(alpha: 0.45)),
                            shape: RoundedRectangleBorder(borderRadius: BorderRadius.circular(9)),
                          ),
                          onPressed: widget.onOpenRemoteDesktop,
                          icon: const Icon(Icons.desktop_windows_rounded, size: 15),
                          label: const Text(
                            '远程桌面点选',
                            style: TextStyle(fontSize: 12, fontWeight: FontWeight.w700),
                          ),
                        ),
                      ),
                      const Spacer(),
                      if (isMultiQ && safeIdx < questions.length - 1)
                        SizedBox(
                          height: 34,
                          child: FilledButton(
                            style: FilledButton.styleFrom(
                              backgroundColor: c.blue,
                              padding: const EdgeInsets.symmetric(horizontal: 14),
                              shape: RoundedRectangleBorder(borderRadius: BorderRadius.circular(9)),
                            ),
                            onPressed: () {
                              NativeBridge.haptic(MicroHaptic.tap);
                              setState(() => _currentIdx = safeIdx + 1);
                            },
                            child: const Text('下一题', style: TextStyle(fontSize: 12, fontWeight: FontWeight.w700)),
                          ),
                        )
                      else if (widget.canReply)
                        SizedBox(
                          height: 34,
                          child: FilledButton(
                            style: FilledButton.styleFrom(
                              backgroundColor: c.blue,
                              padding: const EdgeInsets.symmetric(horizontal: 14),
                              shape: RoundedRectangleBorder(borderRadius: BorderRadius.circular(9)),
                            ),
                            onPressed: (widget.sending || !_hasAnyAnswer) ? null : _submitSelection,
                            child: Text(
                              widget.sending ? '发送中…' : '发送选择',
                              style: const TextStyle(fontSize: 12, fontWeight: FontWeight.w700),
                            ),
                          ),
                        ),
                    ],
                  ),
                  if (!compact) ...[
                    const SizedBox(height: 5),
                    Text(
                      _footerHelperText(),
                      style: TextStyle(fontSize: 10.5, height: 1.3, color: c.dim),
                    ),
                  ],
                ],
              ),
            ),
          ],
        ],
      ),
    );
  }

  Widget _buildQuestionTab(MobileHubColors c, int index, AiPromptQuestion q, bool active) {
    final answered = _isQuestionAnswered(q);
    final label = q.header.trim().isNotEmpty ? q.header.trim() : '问题 ${index + 1}';
    final shortLabel = label.length > 10 ? '${label.substring(0, 10)}…' : label;
    return InkWell(
      borderRadius: BorderRadius.circular(999),
      onTap: () {
        NativeBridge.haptic(MicroHaptic.tap);
        setState(() => _currentIdx = index);
      },
      child: Container(
        padding: const EdgeInsets.symmetric(horizontal: 9, vertical: 4),
        decoration: BoxDecoration(
          color: active ? c.surfacePill : c.surfaceSoft,
          borderRadius: BorderRadius.circular(999),
          border: Border.all(
            color: active
                ? c.blue
                : answered
                    ? c.mint.withValues(alpha: 0.5)
                    : c.borderSoft,
          ),
        ),
        child: Row(
          mainAxisSize: MainAxisSize.min,
          children: [
            if (answered)
              Icon(Icons.check_circle_rounded, size: 13, color: c.mint)
            else
              Text(
                '${index + 1}.',
                style: TextStyle(
                  fontSize: 11,
                  fontWeight: FontWeight.w800,
                  color: active ? c.blue : c.dim,
                ),
              ),
            const SizedBox(width: 4),
            Text(
              shortLabel,
              style: TextStyle(
                fontSize: 11.5,
                fontWeight: active ? FontWeight.w800 : FontWeight.w600,
                color: active ? c.blue : c.text,
              ),
            ),
          ],
        ),
      ),
    );
  }

  Widget _buildOptionRow({
    required MobileHubColors c,
    required AiPromptQuestion question,
    required AiPromptOption option,
    required int index,
    required bool selected,
    required bool isApproval,
  }) {
    final bool isReject = isApproval && option.intent == 'reject_once';
    final Color accent = isReject ? c.danger : c.blue;
    final Color selectedBg = isReject ? c.dangerSoft : c.surfacePill;

    return Material(
      color: selected ? selectedBg : c.surfaceSoft,
      borderRadius: BorderRadius.circular(10),
      child: InkWell(
        borderRadius: BorderRadius.circular(10),
        onTap: widget.sending ? null : () => _toggleOption(question, option),
        child: Container(
          padding: const EdgeInsets.symmetric(horizontal: 11, vertical: 9),
          decoration: BoxDecoration(
            borderRadius: BorderRadius.circular(10),
            border: Border.all(
              color: selected ? accent : c.borderSoft,
              width: selected ? 1.3 : 1.0,
            ),
          ),
          child: Row(
            crossAxisAlignment: CrossAxisAlignment.start,
            children: [
              Padding(
                padding: const EdgeInsets.only(top: 1.5),
                child: Container(
                  width: 17,
                  height: 17,
                  decoration: BoxDecoration(
                    color: selected ? accent : Colors.transparent,
                    borderRadius: BorderRadius.circular(question.multiSelect ? 4.5 : 999),
                    border: Border.all(
                      color: selected ? accent : c.dim.withValues(alpha: 0.55),
                      width: 1.5,
                    ),
                  ),
                  alignment: Alignment.center,
                  child: selected
                      ? Icon(
                          question.multiSelect ? Icons.check_rounded : Icons.circle,
                          size: question.multiSelect ? 12 : 7,
                          color: Colors.white,
                        )
                      : null,
                ),
              ),
              const SizedBox(width: 9),
              Expanded(
                child: Column(
                  crossAxisAlignment: CrossAxisAlignment.start,
                  children: [
                    Row(
                      crossAxisAlignment: CrossAxisAlignment.center,
                      children: [
                        Flexible(
                          child: Text(
                            option.label,
                            style: TextStyle(
                              fontSize: 13,
                              height: 1.35,
                              fontWeight: selected ? FontWeight.w700 : FontWeight.w600,
                              color: selected && isReject ? c.danger : c.text,
                            ),
                          ),
                        ),
                        if (option.recommended) ...[
                          const SizedBox(width: 6),
                          Container(
                            padding: const EdgeInsets.symmetric(horizontal: 5.5, vertical: 1.5),
                            decoration: BoxDecoration(
                              color: c.mintSoft,
                              borderRadius: BorderRadius.circular(5),
                            ),
                            child: Text(
                              '推荐',
                              style: TextStyle(
                                fontSize: 10,
                                fontWeight: FontWeight.w800,
                                color: c.mint,
                              ),
                            ),
                          ),
                        ],
                      ],
                    ),
                    if (option.description.isNotEmpty) ...[
                      const SizedBox(height: 2.5),
                      Text(
                        option.description,
                        style: TextStyle(fontSize: 11.5, height: 1.35, color: c.dim),
                      ),
                    ],
                  ],
                ),
              ),
            ],
          ),
        ),
      ),
    );
  }

  Widget _buildOtherRow(
    MobileHubColors c,
    AiPromptQuestion q,
    bool active, {
    required bool isApproval,
  }) {
    final ctrl = _otherCtrls.putIfAbsent(q.id, () => TextEditingController());
    final focusNode = _otherFocusNodes.putIfAbsent(q.id, () {
      final node = FocusNode();
      node.addListener(_onAnyFieldFocusChanged);
      return node;
    });
    final fieldKey = _otherFieldKeys.putIfAbsent(q.id, () => GlobalKey());
    final titleText = isApproval ? '补充原因 / 修改意见（选填）' : '其他（自定义回答）';
    final hintText = isApproval ? '输入修改意见、补充原因或直接回复…' : '输入自定义回答或补充要求…';
    return Container(
      key: fieldKey,
      decoration: BoxDecoration(
        color: active ? c.surfacePill.withValues(alpha: 0.55) : c.surfaceSoft,
        borderRadius: BorderRadius.circular(10),
        border: Border.all(
          color: active ? c.blue : c.borderSoft,
          width: active ? 1.3 : 1.0,
        ),
      ),
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.stretch,
        children: [
          InkWell(
            borderRadius: BorderRadius.circular(10),
            onTap: widget.sending || (!isApproval && q.options.isEmpty) ? null : () => _toggleOther(q),
            child: Padding(
              padding: const EdgeInsets.symmetric(horizontal: 11, vertical: 9),
              child: Row(
                children: [
                  if (isApproval)
                    Icon(
                      Icons.edit_note_rounded,
                      size: 18,
                      color: active ? c.blue : c.dim,
                    )
                  else
                    Container(
                      width: 17,
                      height: 17,
                      decoration: BoxDecoration(
                        color: active ? c.blue : Colors.transparent,
                        borderRadius: BorderRadius.circular(q.multiSelect ? 4.5 : 999),
                        border: Border.all(
                          color: active ? c.blue : c.dim.withValues(alpha: 0.55),
                          width: 1.5,
                        ),
                      ),
                      alignment: Alignment.center,
                      child: active
                          ? Icon(
                              q.multiSelect ? Icons.check_rounded : Icons.circle,
                              size: q.multiSelect ? 12 : 7,
                              color: Colors.white,
                            )
                          : null,
                    ),
                  const SizedBox(width: 9),
                  Expanded(
                    child: Text(
                      titleText,
                      style: TextStyle(
                        fontSize: 12.5,
                        fontWeight: active ? FontWeight.w700 : FontWeight.w600,
                        color: c.text,
                      ),
                    ),
                  ),
                ],
              ),
            ),
          ),
          if (active)
            Padding(
              padding: const EdgeInsets.fromLTRB(11, 0, 11, 9),
              child: TextField(
                controller: ctrl,
                focusNode: focusNode,
                enabled: !widget.sending,
                minLines: 1,
                maxLines: 3,
                onTap: _scheduleEnsureFocusedVisible,
                onChanged: (_) => setState(() {}),
                style: TextStyle(fontSize: 12.5, height: 1.4, color: c.text),
                decoration: InputDecoration(
                  hintText: hintText,
                  hintStyle: TextStyle(fontSize: 12, color: c.dim.withValues(alpha: 0.72)),
                  isDense: true,
                  filled: true,
                  fillColor: c.surface,
                  contentPadding: const EdgeInsets.symmetric(horizontal: 10, vertical: 8),
                  border: OutlineInputBorder(
                    borderRadius: BorderRadius.circular(8),
                    borderSide: BorderSide(color: c.borderSoft),
                  ),
                  enabledBorder: OutlineInputBorder(
                    borderRadius: BorderRadius.circular(8),
                    borderSide: BorderSide(color: c.borderSoft),
                  ),
                  focusedBorder: OutlineInputBorder(
                    borderRadius: BorderRadius.circular(8),
                    borderSide: BorderSide(color: c.blue, width: 1.2),
                  ),
                ),
              ),
            ),
        ],
      ),
    );
  }
}

/// Orca-style compact resolved confirmation card rendered in the conversation
/// timeline, highlighting the selected answer(s) with an optional toggle to view
/// all options.
class OrcaResolvedPromptCard extends StatefulWidget {
  const OrcaResolvedPromptCard({
    super.key,
    required this.prompt,
    this.timestampText = '',
    this.fallbackDetail = '',
    this.fallbackOutput = '',
  });

  final AiInteractivePrompt prompt;
  final String timestampText;
  final String fallbackDetail;
  final String fallbackOutput;

  @override
  State<OrcaResolvedPromptCard> createState() => _OrcaResolvedPromptCardState();
}

class _OrcaResolvedPromptCardState extends State<OrcaResolvedPromptCard> {
  bool _showAllOptions = false;

  String _copySummary() {
    final buf = StringBuffer();
    for (var i = 0; i < widget.prompt.questions.length; i++) {
      final q = widget.prompt.questions[i];
      if (i > 0) buf.writeln();
      buf.writeln(q.question.isNotEmpty ? q.question : widget.prompt.title);
      final labels = q.selectedLabels;
      if (labels.isNotEmpty) {
        buf.writeln('已选：${labels.join('、')}');
      }
    }
    final text = buf.toString().trim();
    return text.isNotEmpty ? text : widget.fallbackDetail;
  }

  @override
  Widget build(BuildContext context) {
    final c = context.hubColors;
    final p = widget.prompt;
    final questions = p.questions;
    final totalOptions = questions.fold<int>(0, (sum, q) => sum + q.options.length);

    final tagLabel = p.resolved
        ? (p.isApproval ? '已审批' : '已确认')
        : (p.isApproval ? '待审批' : '待确认');
    final tagBg = p.resolved ? c.mintSoft : c.amberSoft;
    final tagFg = p.resolved ? c.mint : c.amber;

    return Container(
      padding: const EdgeInsets.fromLTRB(12, 10, 12, 10),
      decoration: BoxDecoration(
        color: c.surface,
        borderRadius: BorderRadius.circular(13),
        border: Border.all(
          color: p.resolved ? c.border : c.amber.withValues(alpha: 0.45),
        ),
      ),
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.stretch,
        children: [
          Row(
            children: [
              Container(
                padding: const EdgeInsets.symmetric(horizontal: 6.5, vertical: 2),
                decoration: BoxDecoration(
                  color: tagBg,
                  borderRadius: BorderRadius.circular(5),
                ),
                child: Row(
                  mainAxisSize: MainAxisSize.min,
                  children: [
                    Icon(
                      p.resolved ? Icons.check_circle_outline_rounded : Icons.help_outline_rounded,
                      size: 12,
                      color: tagFg,
                    ),
                    const SizedBox(width: 4),
                    Text(
                      tagLabel,
                      style: TextStyle(fontSize: 10.5, fontWeight: FontWeight.w800, color: tagFg),
                    ),
                  ],
                ),
              ),
              if (questions.length > 1) ...[
                const SizedBox(width: 7),
                Text(
                  '共 ${questions.length} 题',
                  style: TextStyle(fontSize: 11, fontWeight: FontWeight.w600, color: c.dim),
                ),
              ],
              const Spacer(),
              if (widget.timestampText.isNotEmpty)
                Text(widget.timestampText, style: TextStyle(fontSize: 10.5, color: c.dim)),
              InkWell(
                borderRadius: BorderRadius.circular(6),
                onTap: () {
                  final txt = _copySummary();
                  if (txt.isEmpty) return;
                  Clipboard.setData(ClipboardData(text: txt));
                  NativeBridge.haptic(MicroHaptic.tap);
                  AppToast.show('已复制');
                },
                child: Padding(
                  padding: const EdgeInsets.only(left: 6),
                  child: Icon(Icons.copy_rounded, size: 14.5, color: c.dim),
                ),
              ),
            ],
          ),
          const SizedBox(height: 7),
          if (questions.isEmpty) ...[
            if (widget.fallbackDetail.isNotEmpty)
              Text(
                widget.fallbackDetail,
                style: TextStyle(fontSize: 12.5, height: 1.45, fontWeight: FontWeight.w700, color: c.text),
              ),
            if (widget.fallbackOutput.isNotEmpty) ...[
              const SizedBox(height: 5),
              Text(
                widget.fallbackOutput,
                style: TextStyle(fontSize: 12, height: 1.4, color: c.dim),
              ),
            ],
          ] else
            for (var i = 0; i < questions.length; i++) ...[
              if (i > 0) ...[
                const SizedBox(height: 8),
                Divider(height: 1, color: c.borderSoft),
                const SizedBox(height: 8),
              ],
              _buildResolvedQuestionBlock(c, questions[i], i, questions.length > 1, p),
            ],
          if (totalOptions > 0) ...[
            const SizedBox(height: 6),
            Align(
              alignment: Alignment.centerLeft,
              child: InkWell(
                borderRadius: BorderRadius.circular(6),
                onTap: () {
                  NativeBridge.haptic(MicroHaptic.tap);
                  setState(() => _showAllOptions = !_showAllOptions);
                },
                child: Padding(
                  padding: const EdgeInsets.symmetric(vertical: 2, horizontal: 2),
                  child: Row(
                    mainAxisSize: MainAxisSize.min,
                    children: [
                      Text(
                        _showAllOptions ? '收起选项' : '全部选项 ($totalOptions)',
                        style: TextStyle(fontSize: 11.5, fontWeight: FontWeight.w700, color: c.blue),
                      ),
                      Icon(
                        _showAllOptions
                            ? Icons.keyboard_arrow_up_rounded
                            : Icons.keyboard_arrow_down_rounded,
                        size: 16,
                        color: c.blue,
                      ),
                    ],
                  ),
                ),
              ),
            ),
          ],
        ],
      ),
    );
  }

  Widget _buildResolvedQuestionBlock(
    MobileHubColors c,
    AiPromptQuestion q,
    int index,
    bool numbered,
    AiInteractivePrompt p,
  ) {
    final labels = q.selectedLabels;
    final selectedSet = q.selectedOptionIds.toSet();
    final questionText = q.question.isNotEmpty ? q.question : p.title;

    return Column(
      crossAxisAlignment: CrossAxisAlignment.start,
      children: [
        Text(
          numbered ? '${index + 1}. $questionText' : questionText,
          style: TextStyle(fontSize: 12.5, height: 1.4, fontWeight: FontWeight.w700, color: c.text),
        ),
        if (labels.isNotEmpty) ...[
          const SizedBox(height: 6),
          Wrap(
            spacing: 6,
            runSpacing: 5,
            children: labels
                .map(
                  (lbl) => Container(
                    padding: const EdgeInsets.symmetric(horizontal: 8, vertical: 3.5),
                    decoration: BoxDecoration(
                      color: c.mintSoft,
                      borderRadius: BorderRadius.circular(7),
                      border: Border.all(color: c.mint.withValues(alpha: 0.35)),
                    ),
                    child: Row(
                      mainAxisSize: MainAxisSize.min,
                      children: [
                        Icon(Icons.check_rounded, size: 13, color: c.mint),
                        const SizedBox(width: 4),
                        Flexible(
                          child: Text(
                            lbl,
                            style: TextStyle(
                              fontSize: 12,
                              fontWeight: FontWeight.w700,
                              color: c.text,
                            ),
                          ),
                        ),
                      ],
                    ),
                  ),
                )
                .toList(),
          ),
        ] else if (p.isApproval && p.description.isNotEmpty) ...[
          const SizedBox(height: 4),
          Text(
            p.description,
            maxLines: 3,
            overflow: TextOverflow.ellipsis,
            style: TextStyle(fontSize: 11.5, height: 1.38, color: c.dim),
          ),
        ],
        if (_showAllOptions && q.options.isNotEmpty) ...[
          const SizedBox(height: 7),
          Container(
            padding: const EdgeInsets.symmetric(horizontal: 9, vertical: 7),
            decoration: BoxDecoration(
              color: c.surfaceSoft,
              borderRadius: BorderRadius.circular(9),
              border: Border.all(color: c.borderSoft),
            ),
            child: Column(
              crossAxisAlignment: CrossAxisAlignment.start,
              children: [
                for (var oi = 0; oi < q.options.length; oi++) ...[
                  if (oi > 0) const SizedBox(height: 5),
                  Builder(
                    builder: (_) {
                      final opt = q.options[oi];
                      final isSel = selectedSet.contains(opt.id);
                      return Row(
                        crossAxisAlignment: CrossAxisAlignment.start,
                        children: [
                          Padding(
                            padding: const EdgeInsets.only(top: 1.5),
                            child: Icon(
                              isSel ? Icons.check_circle_rounded : Icons.radio_button_unchecked_rounded,
                              size: 13,
                              color: isSel ? c.mint : c.dim.withValues(alpha: 0.6),
                            ),
                          ),
                          const SizedBox(width: 6),
                          Expanded(
                            child: Column(
                              crossAxisAlignment: CrossAxisAlignment.start,
                              children: [
                                Wrap(
                                  crossAxisAlignment: WrapCrossAlignment.center,
                                  spacing: 5,
                                  children: [
                                    Text(
                                      opt.label,
                                      style: TextStyle(
                                        fontSize: 12,
                                        fontWeight: isSel ? FontWeight.w700 : FontWeight.w500,
                                        color: isSel ? c.text : c.dim,
                                      ),
                                    ),
                                    if (opt.recommended)
                                      Container(
                                        padding: const EdgeInsets.symmetric(horizontal: 4.5, vertical: 1),
                                        decoration: BoxDecoration(
                                          color: c.mintSoft,
                                          borderRadius: BorderRadius.circular(4),
                                        ),
                                        child: Text(
                                          '推荐',
                                          style: TextStyle(
                                            fontSize: 9.5,
                                            fontWeight: FontWeight.w800,
                                            color: c.mint,
                                          ),
                                        ),
                                      ),
                                  ],
                                ),
                                if (opt.description.isNotEmpty)
                                  Text(
                                    opt.description,
                                    style: TextStyle(fontSize: 11, height: 1.32, color: c.dim),
                                  ),
                              ],
                            ),
                          ),
                        ],
                      );
                    },
                  ),
                ],
              ],
            ),
          ),
        ],
      ],
    );
  }
}
