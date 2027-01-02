import 'package:flutter/material.dart';

import '../models/hub_models.dart';
import '../services/native_bridge.dart';
import '../theme/app_theme.dart';

/// Represents an active `/`, `@`, or `$` completion token right before the cursor.
class ActiveCompletionTrigger {
  const ActiveCompletionTrigger({
    required this.mode,
    required this.triggerChar,
    required this.query,
    required this.startOffset,
    required this.endOffset,
  });

  final String mode; // slash | mention | skill
  final String triggerChar; // / | @ | $
  final String query;
  final int startOffset;
  final int endOffset;

  @override
  bool operator ==(Object other) =>
      other is ActiveCompletionTrigger &&
      other.mode == mode &&
      other.triggerChar == triggerChar &&
      other.query == query &&
      other.startOffset == startOffset &&
      other.endOffset == endOffset;

  @override
  int get hashCode => Object.hash(mode, triggerChar, query, startOffset, endOffset);
}

bool _isWhitespaceChar(int codeUnit) =>
    codeUnit == 0x20 || codeUnit == 0x09 || codeUnit == 0x0A || codeUnit == 0x0D;

/// Detects an active `/command`, `@file/bot`, or `$skill` token at the current caret.
/// Rejects mid-word triggers such as `foo@bar.com` or `https://example.com/a`.
ActiveCompletionTrigger? detectActiveCompletionTrigger(
  TextEditingValue value, {
  bool allowDollarSkill = true,
}) {
  final text = value.text;
  if (text.isEmpty) return null;
  final sel = value.selection;
  final caret = sel.isValid && sel.isCollapsed
      ? sel.baseOffset.clamp(0, text.length)
      : text.length;
  if (caret <= 0) return null;

  // Walk backward to the nearest whitespace or newline.
  int start = caret;
  while (start > 0 && !_isWhitespaceChar(text.codeUnitAt(start - 1))) {
    start--;
  }
  if (start >= caret) return null;

  final token = text.substring(start, caret);
  final first = token[0];
  if (first == '/') {
    // Reject paths like `/a/b` or double slashes `//comment`
    final q = token.substring(1);
    if (q.contains('/')) return null;
    return ActiveCompletionTrigger(
      mode: 'slash',
      triggerChar: '/',
      query: q,
      startOffset: start,
      endOffset: caret,
    );
  }
  if (first == '@') {
    return ActiveCompletionTrigger(
      mode: 'mention',
      triggerChar: '@',
      query: token.substring(1),
      startOffset: start,
      endOffset: caret,
    );
  }
  if (first == r'$' && allowDollarSkill) {
    final q = token.substring(1);
    if (q.contains(r'$')) return null;
    return ActiveCompletionTrigger(
      mode: 'skill',
      triggerChar: r'$',
      query: q,
      startOffset: start,
      endOffset: caret,
    );
  }
  return null;
}

/// Replaces the active trigger token with [insertText] and places the caret right after it.
TextEditingValue applyCompletionToValue(
  TextEditingValue current,
  ActiveCompletionTrigger trigger,
  String insertText,
) {
  final text = current.text;
  final safeStart = trigger.startOffset.clamp(0, text.length);
  final safeEnd = trigger.endOffset.clamp(safeStart, text.length);
  final nextText = text.replaceRange(safeStart, safeEnd, insertText);
  final nextCaret = (safeStart + insertText.length).clamp(0, nextText.length);
  return TextEditingValue(
    text: nextText,
    selection: TextSelection.collapsed(offset: nextCaret),
  );
}

/// Orca-style grouped `/` command & skill and `@` bot & workspace file picker docked
/// directly above the AI composer, unified with MobileHub's Cloud Blue / Midnight Navy theme.
class OrcaCompletionPanel extends StatefulWidget {
  const OrcaCompletionPanel({
    super.key,
    required this.mode,
    required this.query,
    required this.items,
    required this.loading,
    required this.onSelect,
    required this.onDismiss,
    this.maxHeight = 280,
  });

  final String mode; // slash | mention | skill
  final String query;
  final List<AiCompletionItem> items;
  final bool loading;
  final ValueChanged<AiCompletionItem> onSelect;
  final VoidCallback onDismiss;
  final double maxHeight;

  @override
  State<OrcaCompletionPanel> createState() => _OrcaCompletionPanelState();
}

class _OrcaCompletionPanelState extends State<OrcaCompletionPanel> {
  final ScrollController _scrollCtrl = ScrollController();

  @override
  void didUpdateWidget(covariant OrcaCompletionPanel oldWidget) {
    super.didUpdateWidget(oldWidget);
    if (oldWidget.mode != widget.mode || oldWidget.query != widget.query) {
      if (_scrollCtrl.hasClients && _scrollCtrl.offset > 0) {
        _scrollCtrl.jumpTo(0);
      }
    }
  }

  @override
  void dispose() {
    _scrollCtrl.dispose();
    super.dispose();
  }

  String get _headerTitle => switch (widget.mode) {
        'mention' => '引用 Bot 与项目文件',
        'skill' => '调用本地技能',
        _ => '快捷命令与技能',
      };

  String get _emptyHint => switch (widget.mode) {
        'mention' => widget.query.isEmpty ? '当前会话未识别到工作区文件或 Bot' : '未匹配到「@${widget.query}」相关的文件或 Bot',
        'skill' => widget.query.isEmpty ? '暂未发现已安装的本地技能' : '未匹配到「\$${widget.query}」相关技能',
        _ => widget.query.isEmpty ? '暂无可用命令' : '未匹配到「/${widget.query}」相关命令或技能',
      };

  @override
  Widget build(BuildContext context) {
    final c = context.hubColors;

    // Group items preserving section order (e.g., 命令 -> 技能, or Bots -> 文件)
    final sections = <String, List<AiCompletionItem>>{};
    for (final it in widget.items) {
      final sec = it.section.isNotEmpty ? it.section : '推荐';
      sections.putIfAbsent(sec, () => []).add(it);
    }

    final rows = <_CompletionDisplayRow>[];
    for (final entry in sections.entries) {
      rows.add(_CompletionDisplayRow.header(entry.key));
      for (final item in entry.value) {
        rows.add(_CompletionDisplayRow.item(item));
      }
    }

    final safeMaxH = widget.maxHeight.clamp(56.0, 340.0);

    return ConstrainedBox(
      constraints: BoxConstraints(maxHeight: safeMaxH),
      child: Container(
        margin: const EdgeInsets.fromLTRB(14, 4, 14, 8),
        decoration: BoxDecoration(
          color: c.surfaceSoft,
          borderRadius: BorderRadius.circular(14),
          border: Border.all(color: c.border),
          boxShadow: [
            BoxShadow(
              color: Colors.black.withValues(alpha: 0.16),
              blurRadius: 12,
              offset: const Offset(0, -2),
            ),
          ],
        ),
        clipBehavior: Clip.antiAlias,
        child: Column(
          mainAxisSize: MainAxisSize.min,
          crossAxisAlignment: CrossAxisAlignment.stretch,
          children: [
            Padding(
              padding: const EdgeInsets.fromLTRB(13, 7, 8, 7),
              child: Row(
                children: [
                  Icon(
                    widget.mode == 'mention'
                        ? Icons.alternate_email_rounded
                        : widget.mode == 'skill'
                            ? Icons.auto_awesome_rounded
                            : Icons.terminal_rounded,
                    size: 14,
                    color: widget.mode == 'skill' ? c.purple : c.blue,
                  ),
                  const SizedBox(width: 6),
                  Text(
                    _headerTitle,
                    style: TextStyle(fontSize: 12.5, fontWeight: FontWeight.w800, color: c.text),
                  ),
                  if (widget.query.isNotEmpty) ...[
                    const SizedBox(width: 6),
                    Flexible(
                      child: Container(
                        padding: const EdgeInsets.symmetric(horizontal: 6, vertical: 1),
                        decoration: BoxDecoration(
                          color: c.surfacePill,
                          borderRadius: BorderRadius.circular(6),
                        ),
                        child: Text(
                          widget.query,
                          maxLines: 1,
                          overflow: TextOverflow.ellipsis,
                          style: TextStyle(
                            fontSize: 11,
                            fontWeight: FontWeight.w700,
                            color: c.blue,
                          ),
                        ),
                      ),
                    ),
                  ],
                  const Spacer(),
                  if (widget.loading) ...[
                    SizedBox(
                      width: 13,
                      height: 13,
                      child: CircularProgressIndicator(strokeWidth: 1.8, color: c.blue),
                    ),
                    const SizedBox(width: 6),
                  ],
                  InkWell(
                    borderRadius: BorderRadius.circular(8),
                    onTap: widget.onDismiss,
                    child: Padding(
                      padding: const EdgeInsets.all(4),
                      child: Icon(Icons.close_rounded, size: 17, color: c.dim),
                    ),
                  ),
                ],
              ),
            ),
            Divider(height: 1, color: c.borderSoft),
            if (rows.isEmpty)
              Padding(
                padding: const EdgeInsets.symmetric(horizontal: 14, vertical: 14),
                child: Row(
                  mainAxisAlignment: MainAxisAlignment.center,
                  children: [
                    if (widget.loading) ...[
                      SizedBox(
                        width: 14,
                        height: 14,
                        child: CircularProgressIndicator(strokeWidth: 2, color: c.blue),
                      ),
                      const SizedBox(width: 8),
                      Text('正在检索…', style: TextStyle(fontSize: 12, color: c.dim)),
                    ] else
                      Text(_emptyHint, style: TextStyle(fontSize: 12, color: c.dim)),
                  ],
                ),
              )
            else
              Flexible(
                child: ListView.builder(
                  controller: _scrollCtrl,
                  primary: false,
                  shrinkWrap: true,
                  padding: const EdgeInsets.only(bottom: 6),
                  itemCount: rows.length,
                  itemBuilder: (ctx, idx) {
                    final row = rows[idx];
                    if (row.sectionTitle != null) {
                      return Padding(
                        padding: EdgeInsets.fromLTRB(13, idx == 0 ? 8 : 10, 13, 4),
                        child: Text(
                          row.sectionTitle!,
                          style: TextStyle(
                            fontSize: 11.5,
                            fontWeight: FontWeight.w700,
                            color: c.dim,
                          ),
                        ),
                      );
                    }
                    final item = row.item!;
                    return _CompletionItemTile(
                      item: item,
                      onTap: () {
                        NativeBridge.haptic(MicroHaptic.tap);
                        widget.onSelect(item);
                      },
                    );
                  },
                ),
              ),
          ],
        ),
      ),
    );
  }
}

class _CompletionDisplayRow {
  const _CompletionDisplayRow.header(this.sectionTitle) : item = null;
  const _CompletionDisplayRow.item(this.item) : sectionTitle = null;

  final String? sectionTitle;
  final AiCompletionItem? item;
}

class _CompletionItemTile extends StatelessWidget {
  const _CompletionItemTile({
    required this.item,
    required this.onTap,
  });

  final AiCompletionItem item;
  final VoidCallback onTap;

  @override
  Widget build(BuildContext context) {
    final c = context.hubColors;

    Widget leading;
    switch (item.kind) {
      case 'bot':
        leading = Container(
          width: 26,
          height: 26,
          decoration: BoxDecoration(
            color: c.mintSoft,
            borderRadius: BorderRadius.circular(8),
            border: Border.all(color: c.mint.withValues(alpha: 0.35)),
          ),
          alignment: Alignment.center,
          child: Icon(Icons.smart_toy_rounded, size: 15, color: c.mint),
        );
        break;
      case 'file':
        leading = SizedBox(
          width: 24,
          height: 24,
          child: Center(
            child: Icon(Icons.description_outlined, size: 16, color: c.blue),
          ),
        );
        break;
      case 'skill':
        leading = SizedBox(
          width: 24,
          height: 24,
          child: Center(
            child: Icon(Icons.auto_awesome_rounded, size: 15.5, color: c.purple),
          ),
        );
        break;
      default:
        leading = SizedBox(
          width: 24,
          height: 24,
          child: Center(
            child: Icon(Icons.terminal_rounded, size: 15.5, color: c.blue),
          ),
        );
        break;
    }

    final isMonoLabel = item.kind == 'command' || item.kind == 'skill';

    return InkWell(
      onTap: onTap,
      child: Padding(
        padding: const EdgeInsets.symmetric(horizontal: 12, vertical: 7),
        child: Row(
          crossAxisAlignment: CrossAxisAlignment.center,
          children: [
            leading,
            const SizedBox(width: 9),
            Expanded(
              child: Column(
                crossAxisAlignment: CrossAxisAlignment.start,
                mainAxisSize: MainAxisSize.min,
                children: [
                  Text(
                    item.label,
                    maxLines: 1,
                    overflow: TextOverflow.ellipsis,
                    style: TextStyle(
                      fontSize: 13,
                      fontWeight: FontWeight.w700,
                      fontFamily: isMonoLabel ? 'monospace' : null,
                      color: c.text,
                    ),
                  ),
                  if (item.description.trim().isNotEmpty) ...[
                    const SizedBox(height: 1.5),
                    Text(
                      item.description.trim(),
                      maxLines: 1,
                      overflow: TextOverflow.ellipsis,
                      style: TextStyle(fontSize: 11.5, color: c.dim),
                    ),
                  ],
                ],
              ),
            ),
            if (item.kind == 'bot') ...[
              const SizedBox(width: 8),
              Row(
                mainAxisSize: MainAxisSize.min,
                children: [
                  Text(
                    item.badge.isNotEmpty ? item.badge : '聊天',
                    style: TextStyle(fontSize: 11.5, fontWeight: FontWeight.w600, color: c.dim),
                  ),
                  Icon(Icons.chevron_right_rounded, size: 15, color: c.dim),
                ],
              ),
            ] else if (item.badge.isNotEmpty) ...[
              const SizedBox(width: 8),
              Container(
                padding: const EdgeInsets.symmetric(horizontal: 6, vertical: 2),
                decoration: BoxDecoration(
                  color: item.kind == 'skill' ? c.purpleSoft : c.surfacePill,
                  borderRadius: BorderRadius.circular(6),
                ),
                child: Text(
                  item.badge,
                  style: TextStyle(
                    fontSize: 10,
                    fontWeight: FontWeight.w700,
                    color: item.kind == 'skill' ? c.purple : c.blue,
                  ),
                ),
              ),
            ],
          ],
        ),
      ),
    );
  }
}
