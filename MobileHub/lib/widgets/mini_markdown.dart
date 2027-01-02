import 'package:flutter/gestures.dart';
import 'package:flutter/material.dart';
import 'package:flutter/services.dart';

import '../services/native_bridge.dart';
import '../theme/app_theme.dart';
import 'app_toast.dart';
import 'orca_visual_card.dart';

/// Checks whether a host-local path points to a supported image format.
bool isLocalImagePath(String pcPath) {
  final lower = pcPath.trim().toLowerCase();
  return lower.endsWith('.png') ||
      lower.endsWith('.jpg') ||
      lower.endsWith('.jpeg') ||
      lower.endsWith('.webp') ||
      lower.endsWith('.gif') ||
      lower.endsWith('.bmp') ||
      lower.endsWith('.heic');
}

/// Parses a standalone `@<local-path>` or Markdown `![alt](file:///... | <local-path>)`
/// line that refers to a host-local image file.
({String path, String? alt})? tryParseLocalImageLine(String line) {
  final trimmed = line.trim();
  if (trimmed.isEmpty) return null;

  if (trimmed.startsWith('@') && trimmed.length > 3) {
    final candidate = trimmed.substring(1).trim().replaceAll('"', '');
    final isWinPath = candidate.length >= 3 && RegExp(r'^[A-Za-z]:[\\/]').hasMatch(candidate);
    if ((isWinPath || candidate.startsWith('/')) && isLocalImagePath(candidate)) {
      return (path: candidate, alt: null);
    }
  }

  if (trimmed.startsWith('![') && trimmed.endsWith(')')) {
    final m = RegExp(r'^!\[([^\]]*)\]\((.+)\)$').firstMatch(trimmed);
    if (m != null) {
      final rawAlt = m.group(1)!.trim();
      var target = m.group(2)!.trim();
      if (target.startsWith('<') && target.endsWith('>') && target.length > 2) {
        target = target.substring(1, target.length - 1).trim();
      }
      String resolved = '';
      if (target.toLowerCase().startsWith('file://')) {
        try {
          final uri = Uri.parse(target);
          resolved = uri.toFilePath(
            windows: target.toLowerCase().contains(':///') &&
                RegExp(r'^file:///[A-Za-z]:', caseSensitive: false).hasMatch(target),
          );
        } catch (_) {}
      } else {
        final isWinPath = target.length >= 3 && RegExp(r'^[A-Za-z]:[\\/]').hasMatch(target);
        if (isWinPath || target.startsWith('/')) {
          resolved = target;
        }
      }
      if (resolved.isNotEmpty && isLocalImagePath(resolved)) {
        return (path: resolved, alt: rawAlt.isEmpty ? null : rawAlt);
      }
    }
  }
  return null;
}

/// Checks whether a host-local path points to an HTML document.
bool isLocalHtmlPath(String pcPath) {
  final clean = pcPath.trim().split(RegExp(r'[?#]')).first.toLowerCase();
  return clean.endsWith('.html') || clean.endsWith('.htm');
}

/// Resolves a `file://` URI or local Windows/POSIX path into a clean host-local file path.
/// Returns null for remote URLs (`http://`, `https://`, etc.) or relative anchors.
String? resolveLocalFileUrlOrPath(String rawTarget) {
  var target = rawTarget.trim();
  if (target.isEmpty) return null;
  if (target.startsWith('<') && target.endsWith('>') && target.length > 2) {
    target = target.substring(1, target.length - 1).trim();
  }
  if (target.startsWith('"') && target.endsWith('"') && target.length > 2) {
    target = target.substring(1, target.length - 1).trim();
  }
  final qIdx = target.indexOf(RegExp(r'[?#]'));
  if (qIdx >= 0) target = target.substring(0, qIdx);
  if (target.isEmpty) return null;

  if (target.toLowerCase().startsWith('file://')) {
    try {
      final uri = Uri.parse(target);
      final decoded = uri.toFilePath(
        windows: target.toLowerCase().contains(':///') &&
            RegExp(r'^file:///[A-Za-z]:', caseSensitive: false).hasMatch(target),
      );
      return decoded.isNotEmpty ? decoded : null;
    } catch (_) {
      return null;
    }
  }
  final isWinPath = target.length >= 3 && RegExp(r'^[A-Za-z]:[\\/]').hasMatch(target);
  if (isWinPath || target.startsWith('/')) {
    return target;
  }
  return null;
}

/// Parses a standalone link line pointing to a host-local `.html`/`.htm` file,
/// including bold/italic wrapped links like `**[打开预览](file:///C:/.../demo.html)**`
/// or `@C:\...\demo.html`.
({String file, String? title})? tryParseStandaloneHtmlLinkLine(String rawLine) {
  var trimmed = rawLine.trim();
  if (trimmed.isEmpty || trimmed.length > 1024) return null;

  while (trimmed.length > 4) {
    if ((trimmed.startsWith('**') && trimmed.endsWith('**')) ||
        (trimmed.startsWith('__') && trimmed.endsWith('__'))) {
      trimmed = trimmed.substring(2, trimmed.length - 2).trim();
      continue;
    }
    if ((trimmed.startsWith('*') && trimmed.endsWith('*') && !trimmed.startsWith('**')) ||
        (trimmed.startsWith('_') && trimmed.endsWith('_') && !trimmed.startsWith('__'))) {
      trimmed = trimmed.substring(1, trimmed.length - 1).trim();
      continue;
    }
    break;
  }

  String? rawTarget;
  String? rawTitle;
  if (trimmed.startsWith('@') && trimmed.length > 4) {
    rawTarget = trimmed.substring(1).trim();
  } else if (trimmed.startsWith('[') && trimmed.endsWith(')')) {
    final m = RegExp(r'^\[([^\]]+)\]\((.+)\)$').firstMatch(trimmed);
    if (m == null) return null;
    rawTitle = m.group(1)!.trim();
    rawTarget = m.group(2)!.trim();
  } else {
    return null;
  }

  final resolved = resolveLocalFileUrlOrPath(rawTarget);
  if (resolved == null || !isLocalHtmlPath(resolved)) return null;
  return (file: resolved, title: (rawTitle != null && rawTitle.isNotEmpty) ? rawTitle : null);
}

/// Extracts all host-local image paths referenced in a Markdown message.
List<String> extractLocalImagePaths(String markdown) {
  final paths = <String>[];
  final seen = <String>{};
  for (final line in markdown.replaceAll('\r\n', '\n').replaceAll('\r', '\n').split('\n')) {
    final parsed = tryParseLocalImageLine(line);
    if (parsed != null && seen.add(parsed.path.toLowerCase())) {
      paths.add(parsed.path);
    }
  }
  return paths;
}

/// Lightweight, theme-aware Markdown renderer tailored for AI replies and plans.
/// Supports headings, fenced code blocks (with copy button), GFM tables,
/// blockquotes, ordered/unordered/task lists, horizontal rules, inline images,
/// Orca interactive HTML visuals, standalone local HTML links, and clickable inline links.
class MiniMarkdown extends StatefulWidget {
  const MiniMarkdown({
    super.key,
    required this.data,
    this.fontSize = 13,
    this.lineHeight = 1.52,
    this.visualBuilder,
    this.imageBuilder,
    this.onTapLink,
  });

  final String data;
  final double fontSize;
  final double lineHeight;
  final Widget Function(String file, String? title)? visualBuilder;
  final Widget Function(String path, String? alt)? imageBuilder;
  final void Function(String label, String url)? onTapLink;

  /// Debug-only counters exposed for widget tests to verify parse and tree caching.
  @visibleForTesting
  static int debugParseCount = 0;

  @visibleForTesting
  static int debugTreeBuildCount = 0;

  @override
  State<MiniMarkdown> createState() => _MiniMarkdownState();
}

class _MiniMarkdownState extends State<MiniMarkdown> {
  final List<TapGestureRecognizer> _recognizers = [];
  late List<_MdBlock> _blocks;
  Widget? _cachedTree;
  MobileHubColors? _cachedColors;

  void _clearRecognizers() {
    for (final r in _recognizers) {
      r.dispose();
    }
    _recognizers.clear();
  }

  void _invalidateTreeCache() {
    _cachedTree = null;
    _cachedColors = null;
  }

  @override
  void initState() {
    super.initState();
    _blocks = _parseBlocksTracked(widget.data);
  }

  @override
  void didUpdateWidget(covariant MiniMarkdown oldWidget) {
    super.didUpdateWidget(oldWidget);
    final dataChanged = oldWidget.data != widget.data;
    if (dataChanged) {
      _blocks = _parseBlocksTracked(widget.data);
    }
    if (dataChanged ||
        oldWidget.fontSize != widget.fontSize ||
        oldWidget.lineHeight != widget.lineHeight ||
        (oldWidget.onTapLink == null) != (widget.onTapLink == null) ||
        (oldWidget.imageBuilder == null) != (widget.imageBuilder == null) ||
        (oldWidget.visualBuilder == null) != (widget.visualBuilder == null)) {
      _invalidateTreeCache();
    }
  }

  static List<_MdBlock> _parseBlocksTracked(String data) {
    assert(() {
      MiniMarkdown.debugParseCount++;
      return true;
    }());
    return _parseBlocks(data);
  }

  @override
  void dispose() {
    _clearRecognizers();
    super.dispose();
  }

  @override
  Widget build(BuildContext context) {
    final c = context.hubColors;
    final cached = _cachedTree;
    if (cached != null && _cachedColors == c) {
      return cached;
    }
    _clearRecognizers();
    assert(() {
      MiniMarkdown.debugTreeBuildCount++;
      return true;
    }());
    final Widget tree;
    if (_blocks.isEmpty) {
      tree = SelectableText(
        widget.data,
        style: TextStyle(fontSize: widget.fontSize, height: widget.lineHeight, color: c.text),
      );
    } else {
      tree = Column(
        crossAxisAlignment: CrossAxisAlignment.stretch,
        children: [
          for (int i = 0; i < _blocks.length; i++) ...[
            if (i > 0) SizedBox(height: _gapBefore(_blocks[i])),
            _buildBlock(c, _blocks[i]),
          ],
        ],
      );
    }
    _cachedColors = c;
    _cachedTree = tree;
    return tree;
  }

  double _gapBefore(_MdBlock block) {
    if (block is _MdHeading) return 10;
    if (block is _MdCodeBlock || block is _MdTable || block is _MdRule || block is _MdVisual || block is _MdImage) return 8;
    if (block is _MdQuote) return 7;
    if (block is _MdListItem) return 4;
    return 7;
  }

  Widget _buildBlock(MobileHubColors c, _MdBlock block) {
    final fontSize = widget.fontSize;
    final lineHeight = widget.lineHeight;
    final baseStyle = TextStyle(fontSize: fontSize, height: lineHeight, color: c.text);

    if (block is _MdImage) {
      if (widget.imageBuilder != null) {
        return widget.imageBuilder!(block.path, block.alt);
      }
      final normalized = block.path.replaceAll('\\', '/');
      final idx = normalized.lastIndexOf('/');
      final name = idx >= 0 && idx + 1 < normalized.length ? normalized.substring(idx + 1) : block.path;
      return Container(
        padding: const EdgeInsets.symmetric(horizontal: 10, vertical: 8),
        decoration: BoxDecoration(
          color: c.surfaceSoft,
          borderRadius: BorderRadius.circular(10),
          border: Border.all(color: c.border),
        ),
        child: Row(
          children: [
            Icon(Icons.image_outlined, size: 15, color: c.blue),
            const SizedBox(width: 7),
            Expanded(
              child: Text(
                block.alt ?? name,
                maxLines: 1,
                overflow: TextOverflow.ellipsis,
                style: TextStyle(fontSize: 12.5, fontWeight: FontWeight.w600, color: c.text),
              ),
            ),
          ],
        ),
      );
    }

    if (block is _MdVisual) {
      if (widget.visualBuilder != null) {
        return widget.visualBuilder!(block.file, block.title);
      }
      return Container(
        padding: const EdgeInsets.symmetric(horizontal: 10, vertical: 8),
        decoration: BoxDecoration(
          color: c.surfaceSoft,
          borderRadius: BorderRadius.circular(10),
          border: Border.all(color: c.border),
        ),
        child: Row(
          children: [
            Icon(Icons.auto_awesome_rounded, size: 15, color: c.blue),
            const SizedBox(width: 7),
            Expanded(
              child: Text(
                block.title ?? block.file,
                maxLines: 1,
                overflow: TextOverflow.ellipsis,
                style: TextStyle(fontSize: 12.5, fontWeight: FontWeight.w700, color: c.text),
              ),
            ),
          ],
        ),
      );
    }

    if (block is _MdHeading) {
      final double hSize = switch (block.level) {
        1 => fontSize + 4,
        2 => fontSize + 2.5,
        3 => fontSize + 1.2,
        _ => fontSize + 0.5,
      };
      return Padding(
        padding: const EdgeInsets.only(top: 1),
        child: SelectableText.rich(
          TextSpan(
            style: TextStyle(
              fontSize: hSize,
              height: 1.35,
              fontWeight: FontWeight.w800,
              color: c.text,
            ),
            children: _parseInline(block.text, c, fontSize: hSize, baseWeight: FontWeight.w800),
          ),
        ),
      );
    }

    if (block is _MdRule) {
      return Divider(height: 8, thickness: 1, color: c.borderSoft);
    }

    if (block is _MdQuote) {
      return Container(
        padding: const EdgeInsets.fromLTRB(10, 6, 10, 6),
        decoration: BoxDecoration(
          color: c.surfaceSoft,
          borderRadius: const BorderRadius.only(
            topRight: Radius.circular(8),
            bottomRight: Radius.circular(8),
          ),
          border: Border(
            left: BorderSide(color: c.blue.withValues(alpha: 0.7), width: 3),
          ),
        ),
        child: SelectableText.rich(
          TextSpan(
            style: baseStyle.copyWith(fontSize: fontSize - 0.5, color: c.dim),
            children: _parseInline(block.text, c, fontSize: fontSize - 0.5, baseColor: c.dim),
          ),
        ),
      );
    }

    if (block is _MdCodeBlock) {
      return Container(
        decoration: BoxDecoration(
          color: const Color(0xFF0E0E11),
          borderRadius: BorderRadius.circular(10),
          border: Border.all(color: const Color(0xFF27272D)),
        ),
        clipBehavior: Clip.antiAlias,
        child: Column(
          crossAxisAlignment: CrossAxisAlignment.stretch,
          children: [
            Container(
              padding: const EdgeInsets.symmetric(horizontal: 10, vertical: 5),
              color: const Color(0xFF18181C),
              child: Row(
                children: [
                  Text(
                    block.language.isEmpty ? 'code' : block.language,
                    style: const TextStyle(
                      fontFamily: 'monospace',
                      fontSize: 10.5,
                      fontWeight: FontWeight.w700,
                      color: Color(0xFF909098),
                    ),
                  ),
                  const Spacer(),
                  InkWell(
                    borderRadius: BorderRadius.circular(5),
                    onTap: () {
                      Clipboard.setData(ClipboardData(text: block.code));
                      NativeBridge.haptic(MicroHaptic.tap);
                      AppToast.show('已复制代码');
                    },
                    child: const Padding(
                      padding: EdgeInsets.symmetric(horizontal: 4, vertical: 1),
                      child: Row(
                        mainAxisSize: MainAxisSize.min,
                        children: [
                          Icon(Icons.copy_rounded, size: 12.5, color: Color(0xFFD4D4DC)),
                          SizedBox(width: 4),
                          Text(
                            '复制',
                            style: TextStyle(fontSize: 10.5, fontWeight: FontWeight.w600, color: Color(0xFFD4D4DC)),
                          ),
                        ],
                      ),
                    ),
                  ),
                ],
              ),
            ),
            SingleChildScrollView(
              scrollDirection: Axis.horizontal,
              padding: const EdgeInsets.fromLTRB(10, 8, 10, 9),
              child: SelectableText(
                block.code,
                style: const TextStyle(
                  fontFamily: 'monospace',
                  fontSize: 11.5,
                  height: 1.48,
                  color: Color(0xFFEAEAEF),
                ),
              ),
            ),
          ],
        ),
      );
    }

    if (block is _MdTable) {
      return Container(
        decoration: BoxDecoration(
          color: c.surface,
          borderRadius: BorderRadius.circular(10),
          border: Border.all(color: c.border),
        ),
        clipBehavior: Clip.antiAlias,
        child: SingleChildScrollView(
          scrollDirection: Axis.horizontal,
          child: DataTable(
            headingRowHeight: 34,
            dataRowMinHeight: 32,
            dataRowMaxHeight: 68,
            horizontalMargin: 10,
            columnSpacing: 14,
            headingRowColor: WidgetStatePropertyAll(c.surfaceSoft),
            dividerThickness: 0.7,
            columns: [
              for (int col = 0; col < block.headers.length; col++)
                DataColumn(
                  label: Text.rich(
                    TextSpan(
                      style: TextStyle(
                        fontSize: fontSize - 1,
                        fontWeight: FontWeight.w800,
                        color: c.text,
                      ),
                      children: _parseInline(
                        block.headers[col],
                        c,
                        fontSize: fontSize - 1,
                        baseWeight: FontWeight.w800,
                      ),
                    ),
                  ),
                ),
            ],
            rows: [
              for (final row in block.rows)
                DataRow(
                  cells: [
                    for (int col = 0; col < block.headers.length; col++)
                      DataCell(
                        ConstrainedBox(
                          constraints: const BoxConstraints(maxWidth: 210),
                          child: Padding(
                            padding: const EdgeInsets.symmetric(vertical: 5),
                            child: Text.rich(
                              TextSpan(
                                style: TextStyle(
                                  fontSize: fontSize - 1,
                                  height: 1.38,
                                  color: c.text,
                                ),
                                children: _parseInline(
                                  col < row.length ? row[col] : '',
                                  c,
                                  fontSize: fontSize - 1,
                                ),
                              ),
                              textAlign: col < block.alignments.length
                                  ? block.alignments[col]
                                  : TextAlign.left,
                            ),
                          ),
                        ),
                      ),
                  ],
                ),
            ],
          ),
        ),
      );
    }

    if (block is _MdListItem) {
      final double leftPad = (block.indent.clamp(0, 3)) * 12.0;
      Widget marker;
      if (block.checked != null) {
        marker = Padding(
          padding: const EdgeInsets.only(top: 2.5, right: 6),
          child: Icon(
            block.checked! ? Icons.check_box_rounded : Icons.check_box_outline_blank_rounded,
            size: 15,
            color: block.checked! ? c.mint : c.dim,
          ),
        );
      } else if (block.marker != null) {
        marker = Padding(
          padding: const EdgeInsets.only(right: 6),
          child: Text(
            block.marker!,
            style: TextStyle(
              fontSize: fontSize,
              height: lineHeight,
              fontWeight: FontWeight.w700,
              color: c.blue,
            ),
          ),
        );
      } else {
        marker = Padding(
          padding: const EdgeInsets.only(top: 7.5, right: 8),
          child: Container(
            width: 5,
            height: 5,
            decoration: BoxDecoration(
              color: c.blue.withValues(alpha: 0.8),
              shape: BoxShape.circle,
            ),
          ),
        );
      }

      return Padding(
        padding: EdgeInsets.only(left: leftPad),
        child: Row(
          crossAxisAlignment: CrossAxisAlignment.start,
          children: [
            marker,
            Expanded(
              child: SelectableText.rich(
                TextSpan(
                  style: baseStyle,
                  children: _parseInline(block.text, c, fontSize: fontSize),
                ),
              ),
            ),
          ],
        ),
      );
    }

    final para = block as _MdParagraph;
    return SelectableText.rich(
      TextSpan(
        style: baseStyle,
        children: _parseInline(para.text, c, fontSize: fontSize),
      ),
    );
  }

  List<InlineSpan> _parseInline(
    String text,
    MobileHubColors c, {
    required double fontSize,
    FontWeight? baseWeight,
    Color? baseColor,
  }) {
    final List<InlineSpan> spans = [];
    final RegExp tokenRe = RegExp(
      r'`([^`\n]+)`'
      r'|\[([^\]]+)\]\(((?:[^()\n]|\([^()\n]*\))+)\)'
      r'|\*\*([^*\n]+(?:\*(?!\*)[^*\n]*)*)\*\*'
      r'|__([^_\n]+(?:_(?!_)[^_\n]*)*)__'
      r'|~~([^~\n]+)~~'
      r'|(?<!\*)\*([^*\n]+)\*(?!\*)',
    );

    int cursor = 0;
    for (final m in tokenRe.allMatches(text)) {
      if (m.start > cursor) {
        spans.add(TextSpan(text: text.substring(cursor, m.start)));
      }
      if (m.group(1) != null) {
        // Inline code
        spans.add(
          TextSpan(
            text: ' ${m.group(1)!} ',
            style: TextStyle(
              fontFamily: 'monospace',
              fontSize: fontSize - 1,
              fontWeight: FontWeight.w600,
              color: c.blueStrong,
              backgroundColor: c.surfacePill,
            ),
          ),
        );
      } else if (m.group(2) != null) {
        // Markdown link [label](url) -> clickable when onTapLink is supplied
        final label = m.group(2)!;
        final url = m.group(3)!.trim();
        TapGestureRecognizer? recognizer;
        if (widget.onTapLink != null && url.isNotEmpty) {
          recognizer = TapGestureRecognizer()..onTap = () => widget.onTapLink?.call(label, url);
          _recognizers.add(recognizer);
        }
        spans.add(
          TextSpan(
            text: label,
            recognizer: recognizer,
            style: TextStyle(
              color: c.blue,
              fontWeight: baseWeight ?? FontWeight.w600,
              decoration: TextDecoration.underline,
              decorationColor: c.blue.withValues(alpha: 0.45),
            ),
          ),
        );
      } else if (m.group(4) != null || m.group(5) != null) {
        // Bold (may contain inline code/links inside)
        final inner = m.group(4) ?? m.group(5)!;
        spans.add(
          TextSpan(
            style: const TextStyle(fontWeight: FontWeight.w800),
            children: _parseInline(inner, c, fontSize: fontSize, baseWeight: FontWeight.w800, baseColor: baseColor),
          ),
        );
      } else if (m.group(6) != null) {
        spans.add(
          TextSpan(
            text: m.group(6)!,
            style: TextStyle(
              decoration: TextDecoration.lineThrough,
              color: c.dim,
            ),
          ),
        );
      } else if (m.group(7) != null) {
        spans.add(
          TextSpan(
            text: m.group(7)!,
            style: TextStyle(
              fontStyle: FontStyle.italic,
              fontWeight: baseWeight,
              color: baseColor,
            ),
          ),
        );
      }
      cursor = m.end;
    }

    if (cursor < text.length) {
      spans.add(TextSpan(text: text.substring(cursor)));
    }
    return spans;
  }

  static List<_MdBlock> _parseBlocks(String raw) {
    final normalized = raw.replaceAll('\r\n', '\n').replaceAll('\r', '\n');
    final lines = normalized.split('\n');
    final List<_MdBlock> blocks = [];
    final List<String> paraBuf = [];

    void flushPara() {
      if (paraBuf.isEmpty) return;
      final joined = paraBuf.join('\n').trim();
      paraBuf.clear();
      if (joined.isNotEmpty) {
        blocks.add(_MdParagraph(joined));
      }
    }

    final headingRe = RegExp(r'^(#{1,6})\s+(.*)$');
    final ruleRe = RegExp(r'^\s*(?:[-*_]\s*){3,}$');
    final fenceRe = RegExp(r'^\s*(`{3,}|~{3,})\s*([A-Za-z0-9_+#.-]*)');
    final taskRe = RegExp(r'^(\s*)[-*+]\s+\[([ xX])\]\s+(.*)$');
    final bulletRe = RegExp(r'^(\s*)[-*+•]\s+(.*)$');
    final orderedRe = RegExp(r'^(\s*)(\d+[.)])\s+(.*)$');

    int i = 0;
    bool hadImage = false;
    while (i < lines.length) {
      final line = lines[i];
      final trimmed = line.trim();

      if (trimmed.isEmpty) {
        flushPara();
        i++;
        continue;
      }

      // Inline host-local image (@C:\...\img.png or ![alt](file:///...))
      final img = tryParseLocalImageLine(trimmed);
      if (img != null) {
        flushPara();
        hadImage = true;
        blocks.add(_MdImage(img.path, img.alt));
        i++;
        continue;
      }

      // Skip Orca's generic fallback text right after an inline generated image
      if (hadImage && trimmed.toLowerCase() == 'generated image') {
        i++;
        continue;
      }

      // Inline Orca visual directive OR standalone local HTML file link
      final vd = tryParseOrcaVisualLine(line);
      if (vd != null) {
        flushPara();
        blocks.add(_MdVisual(vd.file, vd.title));
        i++;
        continue;
      }
      final htmlLink = tryParseStandaloneHtmlLinkLine(line);
      if (htmlLink != null) {
        flushPara();
        blocks.add(_MdVisual(htmlLink.file, htmlLink.title));
        i++;
        continue;
      }

      // Fenced code block
      final fm = fenceRe.firstMatch(line);
      if (fm != null) {
        flushPara();
        final fenceChar = fm.group(1)![0];
        final fenceLen = fm.group(1)!.length;
        final lang = fm.group(2) ?? '';
        final codeLines = <String>[];
        i++;
        while (i < lines.length) {
          final closeTrim = lines[i].trim();
          if (closeTrim.length >= fenceLen &&
              closeTrim.split('').every((ch) => ch == fenceChar)) {
            i++;
            break;
          }
          codeLines.add(lines[i]);
          i++;
        }
        blocks.add(_MdCodeBlock(lang, codeLines.join('\n')));
        continue;
      }

      // GFM Table: header row + separator row
      if (trimmed.contains('|') && i + 1 < lines.length && _isTableSeparator(lines[i + 1])) {
        flushPara();
        final headers = _splitTableRow(line);
        final alignments = _parseTableAlignments(lines[i + 1], headers.length);
        final rows = <List<String>>[];
        i += 2;
        while (i < lines.length) {
          final rTrim = lines[i].trim();
          if (rTrim.isEmpty || !rTrim.contains('|')) break;
          rows.add(_splitTableRow(lines[i]));
          i++;
        }
        if (headers.isNotEmpty) {
          blocks.add(_MdTable(headers, alignments, rows));
          continue;
        }
      }

      // Heading
      final hm = headingRe.firstMatch(trimmed);
      if (hm != null) {
        flushPara();
        blocks.add(_MdHeading(hm.group(1)!.length, hm.group(2)!.trim()));
        i++;
        continue;
      }

      // Horizontal rule
      if (ruleRe.hasMatch(trimmed)) {
        flushPara();
        blocks.add(const _MdRule());
        i++;
        continue;
      }

      // Blockquote (merge consecutive > lines)
      if (trimmed.startsWith('>')) {
        flushPara();
        final qLines = <String>[];
        while (i < lines.length && lines[i].trim().startsWith('>')) {
          final content = lines[i].trim().substring(1).trimLeft();
          qLines.add(content);
          i++;
        }
        blocks.add(_MdQuote(qLines.join('\n').trim()));
        continue;
      }

      // Task list item
      final tm = taskRe.firstMatch(line);
      if (tm != null) {
        flushPara();
        final indent = tm.group(1)!.length ~/ 2;
        final checked = tm.group(2)!.toLowerCase() == 'x';
        blocks.add(_MdListItem(tm.group(3)!.trim(), indent: indent, checked: checked));
        i++;
        continue;
      }

      // Bullet list item
      final bm = bulletRe.firstMatch(line);
      if (bm != null) {
        flushPara();
        final indent = bm.group(1)!.length ~/ 2;
        blocks.add(_MdListItem(bm.group(2)!.trim(), indent: indent));
        i++;
        continue;
      }

      // Ordered list item
      final om = orderedRe.firstMatch(line);
      if (om != null) {
        flushPara();
        final indent = om.group(1)!.length ~/ 2;
        blocks.add(_MdListItem(om.group(3)!.trim(), indent: indent, marker: om.group(2)!));
        i++;
        continue;
      }

      paraBuf.add(line);
      i++;
    }

    flushPara();
    return blocks;
  }

  static bool _isTableSeparator(String line) {
    final trimmed = line.trim();
    if (!trimmed.contains('|') || !trimmed.contains('-')) return false;
    final cells = _splitTableRow(trimmed);
    if (cells.isEmpty) return false;
    final cellRe = RegExp(r'^:?-{2,}:?$');
    return cells.every((c) => cellRe.hasMatch(c.replaceAll(' ', '')));
  }

  static List<String> _splitTableRow(String line) {
    String s = line.trim();
    if (s.startsWith('|')) s = s.substring(1);
    if (s.endsWith('|')) s = s.substring(0, s.length - 1);
    return s.split('|').map((e) => e.trim()).toList();
  }

  static List<TextAlign> _parseTableAlignments(String line, int count) {
    final cells = _splitTableRow(line);
    return List<TextAlign>.generate(count, (idx) {
      if (idx >= cells.length) return TextAlign.left;
      final c = cells[idx].replaceAll(' ', '');
      final left = c.startsWith(':');
      final right = c.endsWith(':');
      if (left && right) return TextAlign.center;
      if (right) return TextAlign.right;
      return TextAlign.left;
    });
  }
}

sealed class _MdBlock {
  const _MdBlock();
}

class _MdVisual extends _MdBlock {
  const _MdVisual(this.file, this.title);
  final String file;
  final String? title;
}

class _MdImage extends _MdBlock {
  const _MdImage(this.path, this.alt);
  final String path;
  final String? alt;
}

class _MdHeading extends _MdBlock {
  const _MdHeading(this.level, this.text);
  final int level;
  final String text;
}

class _MdParagraph extends _MdBlock {
  const _MdParagraph(this.text);
  final String text;
}

class _MdQuote extends _MdBlock {
  const _MdQuote(this.text);
  final String text;
}

class _MdRule extends _MdBlock {
  const _MdRule();
}

class _MdCodeBlock extends _MdBlock {
  const _MdCodeBlock(this.language, this.code);
  final String language;
  final String code;
}

class _MdListItem extends _MdBlock {
  const _MdListItem(this.text, {this.indent = 0, this.marker, this.checked});
  final String text;
  final int indent;
  final String? marker;
  final bool? checked;
}

class _MdTable extends _MdBlock {
  const _MdTable(this.headers, this.alignments, this.rows);
  final List<String> headers;
  final List<TextAlign> alignments;
  final List<List<String>> rows;
}
