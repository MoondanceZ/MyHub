import 'dart:async';
import 'dart:io';

import 'package:flutter/foundation.dart';
import 'package:flutter/material.dart';
import 'package:flutter/services.dart';

import '../services/native_bridge.dart';
import '../services/remote_desktop_controller.dart';
import '../theme/app_theme.dart';

/// Unified, zero-input-box ultra-slim (~44dp) phone IME bridge.
///
/// - **Direct phone IME input (no extra TextField)**: connects Android's system keyboard
///   directly to the PC cursor via [DeltaTextInputClient] — typing, Pinyin, handwriting,
///   and the keyboard's built-in voice input all stream straight to Windows.
/// - **Bulletproof Backspace**: uses a 16-space ASCII anchor buffer plus a raw
///   [LogicalKeyboardKey.backspace] fallback so single-tap and press-and-hold Backspace
///   work reliably across Xiaomi / Sogou / WeType / Baidu / iFlytek / Gboard without
///   interfering with unfinished Pinyin composing.
class RemoteDesktopImeBar extends StatefulWidget {
  const RemoteDesktopImeBar({
    super.key,
    required this.controller,
    required this.onClose,
    required this.onSwitchToPcKeyboard,
    required this.onFeedback,
    this.bottomInset = 0.0,
    this.horizontalSafePadding = EdgeInsets.zero,
    this.onOcclusionHeightChanged,
  });

  final RemoteDesktopController controller;
  final VoidCallback onClose;
  final VoidCallback onSwitchToPcKeyboard;
  final ValueChanged<String> onFeedback;
  final double bottomInset;
  final EdgeInsets horizontalSafePadding;
  final ValueChanged<double>? onOcclusionHeightChanged;

  @override
  State<RemoteDesktopImeBar> createState() => _RemoteDesktopImeBarState();
}

class _RemoteDesktopImeBarState extends State<RemoteDesktopImeBar>
    with TextInputClient, DeltaTextInputClient {
  static const int _anchorSpaces = 16;
  static const int _anchorLowWatermark = 6;
  static const String _fullAnchor = '                '; // 16 ASCII spaces

  TextInputConnection? _liveConnection;
  bool _usingNativeAndroidIme = false;
  TextEditingValue _liveValue = const TextEditingValue(
    text: _fullAnchor,
    selection: TextSelection.collapsed(offset: _anchorSpaces),
  );
  int _anchorLen = _anchorSpaces;
  bool _wasComposing = false;
  String _composingPreview = '';
  String _streamedComposing = '';
  Timer? _anchorReplenishTimer;
  Timer? _hwBackspaceFallbackTimer;
  DateTime? _lastDeltaBackspaceAt;
  DateTime? _lastBackspaceHapticAt;

  final GlobalKey _barKey = GlobalKey();
  double _lastReportedHeight = -1;
  bool _sawImeOpen = false;
  bool _closed = false;
  bool _suppressAutoClose = false;
  bool _pickingIme = false;
  bool _sawHiddenWhilePicking = false;
  Timer? _suppressTimer;
  Timer? _autoCloseTimer;

  bool get _isSystemImeShowing =>
      NativeBridge.imeVisible.value ||
      (mounted && MediaQuery.viewInsetsOf(context).bottom > 0);

  @override
  void initState() {
    super.initState();
    NativeBridge.imeVisible.addListener(_handleImeVisibilitySignal);
    NativeBridge.setRemoteImeHandler(handleNativeImeEvent);
    HardwareKeyboard.instance.addHandler(_handleHardwareKeyEvent);
    WidgetsBinding.instance.addPostFrameCallback((_) {
      if (!mounted) return;
      _openLiveKeyboard();
      _handleImeVisibilitySignal();
      _reportHeight();
    });
  }

  @override
  void didChangeDependencies() {
    super.didChangeDependencies();
    _handleImeVisibilitySignal();
  }

  @override
  void didUpdateWidget(covariant RemoteDesktopImeBar oldWidget) {
    super.didUpdateWidget(oldWidget);
    if (oldWidget.bottomInset != widget.bottomInset) {
      WidgetsBinding.instance.addPostFrameCallback((_) => _reportHeight());
    }
  }

  @override
  void dispose() {
    _suppressTimer?.cancel();
    _autoCloseTimer?.cancel();
    _anchorReplenishTimer?.cancel();
    _hwBackspaceFallbackTimer?.cancel();
    HardwareKeyboard.instance.removeHandler(_handleHardwareKeyEvent);
    NativeBridge.setRemoteImeHandler(null);
    NativeBridge.imeVisible.removeListener(_handleImeVisibilitySignal);
    if (_usingNativeAndroidIme) {
      unawaited(NativeBridge.closeRemoteIme());
    }
    _closeLiveConnection();
    super.dispose();
  }

  void _reportHeight() {
    if (!mounted) return;
    final render = _barKey.currentContext?.findRenderObject();
    if (render is RenderBox && render.hasSize) {
      final h = render.size.height;
      if ((h - _lastReportedHeight).abs() > 0.5) {
        _lastReportedHeight = h;
        widget.onOcclusionHeightChanged?.call(h);
      }
    }
  }

  void _setAutoCloseSuppression(Duration duration, {bool picking = false}) {
    _suppressTimer?.cancel();
    _autoCloseTimer?.cancel();
    _autoCloseTimer = null;
    _suppressAutoClose = true;
    _pickingIme = picking;
    _sawHiddenWhilePicking = false;
    _suppressTimer = Timer(duration, () {
      _suppressAutoClose = false;
      _pickingIme = false;
      _sawHiddenWhilePicking = false;
    });
  }

  void _clearAutoCloseSuppression() {
    _suppressTimer?.cancel();
    _suppressTimer = null;
    _suppressAutoClose = false;
    _pickingIme = false;
    _sawHiddenWhilePicking = false;
  }

  void _handleImeVisibilitySignal() {
    if (!mounted || _closed) return;
    if (_isSystemImeShowing) {
      _sawImeOpen = true;
      _autoCloseTimer?.cancel();
      _autoCloseTimer = null;
      if (_pickingIme && _sawHiddenWhilePicking) {
        _clearAutoCloseSuppression();
      }
      return;
    }
    if (!_sawImeOpen) return;
    if (_pickingIme) {
      _sawHiddenWhilePicking = true;
      return;
    }
    if (_suppressAutoClose) return;

    _autoCloseTimer?.cancel();
    _autoCloseTimer = Timer(const Duration(milliseconds: 140), () {
      if (!mounted || _closed) return;
      if (_isSystemImeShowing || _suppressAutoClose || _pickingIme) return;
      _closed = true;
      widget.onClose();
    });
  }

  // ===== Direct Native Android InputConnection (with DeltaTextInputClient fallback) =====

  void _openLiveKeyboard() {
    _setAutoCloseSuppression(const Duration(milliseconds: 550));
    if (!kIsWeb && Platform.isAndroid) {
      unawaited(_openNativeOrFallback());
      return;
    }
    _attachDeltaFallback();
  }

  Future<void> _openNativeOrFallback() async {
    final ok = await NativeBridge.openRemoteIme();
    if (!mounted || _closed) return;
    if (ok) {
      _usingNativeAndroidIme = true;
      _closeLiveConnection();
      return;
    }
    _usingNativeAndroidIme = false;
    _attachDeltaFallback();
  }

  void _attachDeltaFallback() {
    if (_liveConnection == null || !_liveConnection!.attached) {
      _liveConnection = TextInput.attach(
        this,
        const TextInputConfiguration(
          inputType: TextInputType.text,
          inputAction: TextInputAction.send,
          enableDeltaModel: true,
          autocorrect: false,
          enableSuggestions: true,
          enableIMEPersonalizedLearning: true,
        ),
      );
      _liveConnection!.setEditableSizeAndTransform(
        const Size(1, 1),
        Matrix4.identity(),
      );
    }
    _resetLiveAnchor(sendToPlatform: true);
    _liveConnection!.show();
    unawaited(NativeBridge.showSoftKeyboard());
  }

  @visibleForTesting
  void handleNativeImeEvent(RemoteImeNativeEvent ev) {
    if (_closed) return;
    switch (ev.kind) {
      case 'composing':
        final s = ev.text;
        if (s.isEmpty) {
          if (_streamedComposing.isNotEmpty) {
            _syncStreamedText('');
          }
          if (_composingPreview.isNotEmpty && mounted) {
            setState(() => _composingPreview = '');
          } else {
            _composingPreview = '';
          }
          return;
        }
        if (_shouldStreamComposing(s)) {
          _syncStreamedText(s);
        }
        if (s != _composingPreview && mounted) {
          setState(() => _composingPreview = s);
        } else {
          _composingPreview = s;
        }
        return;

      case 'commit':
      case 'finishComposing':
        final s = ev.text;
        if (_streamedComposing.isNotEmpty) {
          _syncStreamedText(s);
          _streamedComposing = '';
        } else if (s.isNotEmpty) {
          if (s == '\n' || s == '\r\n') {
            widget.controller.sendKeyEvent('Enter', action: 'tap');
          } else {
            widget.controller.sendUnicodeText(s);
          }
        }
        if (_composingPreview.isNotEmpty && mounted) {
          setState(() => _composingPreview = '');
        } else {
          _composingPreview = '';
        }
        return;

      case 'backspace':
        _streamedComposing = '';
        if (_composingPreview.isNotEmpty && mounted) {
          setState(() => _composingPreview = '');
        } else {
          _composingPreview = '';
        }
        _emitPcBackspace(count: ev.count > 0 ? ev.count : 1);
        return;

      case 'enter':
        final s = ev.text;
        if (_streamedComposing.isNotEmpty) {
          _syncStreamedText(s);
          _streamedComposing = '';
        } else if (s.isNotEmpty) {
          widget.controller.sendUnicodeText(s);
        }
        if (_composingPreview.isNotEmpty && mounted) {
          setState(() => _composingPreview = '');
        } else {
          _composingPreview = '';
        }
        widget.controller.sendKeyEvent('Enter', action: 'tap');
        NativeBridge.haptic(MicroHaptic.tap);
        return;
    }
  }

  void _closeLiveConnection() {
    _anchorReplenishTimer?.cancel();
    _anchorReplenishTimer = null;
    _hwBackspaceFallbackTimer?.cancel();
    _hwBackspaceFallbackTimer = null;
    if (_liveConnection != null && _liveConnection!.attached) {
      _liveConnection!.close();
    }
    _liveConnection = null;
    _wasComposing = false;
    _composingPreview = '';
    _streamedComposing = '';
  }

  void _resetLiveAnchor({bool sendToPlatform = true}) {
    _anchorReplenishTimer?.cancel();
    _anchorReplenishTimer = null;
    _anchorLen = _anchorSpaces;
    _wasComposing = false;
    _streamedComposing = '';
    _liveValue = const TextEditingValue(
      text: _fullAnchor,
      selection: TextSelection.collapsed(offset: _anchorSpaces),
    );
    if (_composingPreview.isNotEmpty && mounted) {
      setState(() => _composingPreview = '');
    } else {
      _composingPreview = '';
    }
    if (sendToPlatform && _liveConnection != null && _liveConnection!.attached) {
      _liveConnection!.setEditingState(_liveValue);
    }
  }

  void _scheduleAnchorReplenish() {
    _anchorReplenishTimer?.cancel();
    _anchorReplenishTimer = Timer(const Duration(milliseconds: 140), () {
      if (!mounted || _closed) return;
      final composing = _liveValue.composing.isValid && !_liveValue.composing.isCollapsed;
      if (composing) return;
      if (_anchorLen < _anchorSpaces && _liveValue.text == ' ' * _anchorLen) {
        _resetLiveAnchor(sendToPlatform: true);
      }
    });
  }

  void _emitPcBackspace({int count = 1}) {
    final n = count.clamp(1, 24);
    for (int i = 0; i < n; i++) {
      widget.controller.sendKeyEvent('Backspace', action: 'tap');
    }
    final now = DateTime.now();
    if (_lastBackspaceHapticAt == null ||
        now.difference(_lastBackspaceHapticAt!).inMilliseconds >= 75) {
      _lastBackspaceHapticAt = now;
      NativeBridge.haptic(MicroHaptic.tap);
    }
  }

  /// Returns true when composing text is already recognized CJK / voice-IME text
  /// (e.g., WeType / Sogou / iFlytek voice keeps recognized Chinese inside `composing`),
  /// as opposed to raw unfinished ASCII Pinyin like `nihao` or `ni'hao`.
  static bool _shouldStreamComposing(String s) {
    if (s.isEmpty) return false;
    for (final rune in s.runes) {
      // CJK / full-width punctuation / non-ASCII scripts -> stream live!
      if (rune > 0x7F) return true;
      // Whitespace or sentence punctuation (not raw Pinyin apostrophe/letters) -> stream live!
      if (rune == 0x20 ||
          rune == 0x0A ||
          rune == 0x2C || // ,
          rune == 0x2E || // .
          rune == 0x21 || // !
          rune == 0x3F || // ?
          rune == 0x3B || // ;
          rune == 0x3A) { // :
        return true;
      }
    }
    return false;
  }

  /// Diffs [_streamedComposing] against [target] at Unicode rune granularity,
  /// sending only minimal Backspaces + newly added characters so voice-IME streaming,
  /// mid-sentence ASR revisions, and voice Backspace stay 100% synced with the PC!
  void _syncStreamedText(String target) {
    if (target == _streamedComposing) return;
    final oldRunes = _streamedComposing.runes.toList();
    final newRunes = target.runes.toList();
    int common = 0;
    final minLen = oldRunes.length < newRunes.length ? oldRunes.length : newRunes.length;
    while (common < minLen && oldRunes[common] == newRunes[common]) {
      common++;
    }
    final deleteCount = oldRunes.length - common;
    if (deleteCount > 0) {
      _emitPcBackspace(count: deleteCount);
    }
    if (common < newRunes.length) {
      final added = String.fromCharCodes(newRunes.sublist(common));
      if (added == '\n' || added == '\r\n') {
        widget.controller.sendKeyEvent('Enter', action: 'tap');
      } else {
        widget.controller.sendUnicodeText(added);
      }
    }
    _streamedComposing = target;
  }

  String _extractAfterAnchor(String text) {
    if (text.length > _anchorLen && _hasLeadingSpaces(text, _anchorLen)) {
      return text.substring(_anchorLen);
    }
    final leading = _countLeadingSpaces(text, _anchorLen);
    return text.substring(leading);
  }

  // ===== Raw KEYCODE_DEL Safety Net =====

  bool _handleHardwareKeyEvent(KeyEvent event) {
    if (!mounted || _closed) return false;
    if (event is! KeyDownEvent && event is! KeyRepeatEvent) return false;
    if (event.logicalKey != LogicalKeyboardKey.backspace) return false;

    final isComposing =
        _wasComposing || (_liveValue.composing.isValid && !_liveValue.composing.isCollapsed);
    if (isComposing) return false;

    final now = DateTime.now();
    if (_lastDeltaBackspaceAt != null &&
        now.difference(_lastDeltaBackspaceAt!).inMilliseconds < 24) {
      return false;
    }

    _hwBackspaceFallbackTimer?.cancel();
    _hwBackspaceFallbackTimer = Timer(const Duration(milliseconds: 20), () {
      if (!mounted || _closed) return;
      final recentDelta = _lastDeltaBackspaceAt != null &&
          DateTime.now().difference(_lastDeltaBackspaceAt!).inMilliseconds < 32;
      if (!recentDelta && !_wasComposing) {
        _emitPcBackspace();
      }
    });
    return false;
  }

  // ===== DeltaTextInputClient Callbacks =====

  @override
  TextEditingValue? get currentTextEditingValue => _liveValue;

  @override
  AutofillScope? get currentAutofillScope => null;

  @override
  void updateEditingValueWithDeltas(List<TextEditingDelta> textEditingDeltas) {
    if (_closed) return;

    final prevComposing = _wasComposing;
    int anchorDeletions = 0;

    for (final delta in textEditingDeltas) {
      final beforeComposing =
          _liveValue.composing.isValid && !_liveValue.composing.isCollapsed;
      _liveValue = delta.apply(_liveValue);
      final afterComposing =
          _liveValue.composing.isValid && !_liveValue.composing.isCollapsed;

      if (delta is TextEditingDeltaDeletion && !beforeComposing && !afterComposing) {
        final delLen = delta.textDeleted.length;
        if (delLen > 0) {
          anchorDeletions += delLen;
        }
      }
    }

    _processLiveValue(
      prevComposing: prevComposing,
      explicitAnchorDeletions: anchorDeletions,
    );
  }

  @override
  void updateEditingValue(TextEditingValue value) {
    if (_closed) return;
    final prevComposing = _wasComposing;
    _liveValue = value;
    _processLiveValue(prevComposing: prevComposing, explicitAnchorDeletions: 0);
  }

  void _processLiveValue({
    required bool prevComposing,
    required int explicitAnchorDeletions,
  }) {
    final val = _liveValue;
    final text = val.text;
    final isComposing = val.composing.isValid && !val.composing.isCollapsed;

    if (isComposing) {
      _wasComposing = true;
      _hwBackspaceFallbackTimer?.cancel();
      final preview = val.composing.textInside(text);
      final leading = _countLeadingSpaces(text, _anchorLen);
      final prefixEnd = val.composing.start.clamp(leading, text.length);
      final committedPrefix = text.substring(leading, prefixEnd);

      // Voice IMEs (e.g. WeType / Sogou / iFlytek) keep recognized Chinese inside `composing`.
      // Stream CJK/voice composing live via rune diff so text appears on PC immediately!
      if (_shouldStreamComposing(preview)) {
        _syncStreamedText(committedPrefix + preview);
      } else if (committedPrefix.isNotEmpty || _streamedComposing.isNotEmpty) {
        _syncStreamedText(committedPrefix);
      }

      if (preview != _composingPreview && mounted) {
        setState(() => _composingPreview = preview);
      }
      return;
    }

    _wasComposing = false;
    if (_composingPreview.isNotEmpty && mounted) {
      setState(() => _composingPreview = '');
    }

    final allSpaces = _isAllAsciiSpaces(text);

    // If we were live-streaming voice/CJK composing, finalize the exact diff with ZERO duplicates!
    if (_streamedComposing.isNotEmpty) {
      _hwBackspaceFallbackTimer?.cancel();
      final afterAnchor = allSpaces ? '' : _extractAfterAnchor(text);
      _syncStreamedText(afterAnchor);
      if (allSpaces && text.length < _anchorLen) {
        final extraDeletes = _anchorLen - text.length;
        if (extraDeletes > 0) {
          _lastDeltaBackspaceAt = DateTime.now();
          _emitPcBackspace(count: extraDeletes);
        }
      }
      _resetLiveAnchor(sendToPlatform: true);
      return;
    }

    // Case 1: Pure deletion inside the space anchor buffer (Backspace tap / hold)
    if (allSpaces && text.length < _anchorLen) {
      final diff = _anchorLen - text.length;
      final count = explicitAnchorDeletions > 0 ? explicitAnchorDeletions : diff;
      _anchorLen = text.length;
      if (!prevComposing && count > 0) {
        _hwBackspaceFallbackTimer?.cancel();
        _lastDeltaBackspaceAt = DateTime.now();
        _emitPcBackspace(count: count);
      }
      if (_anchorLen <= _anchorLowWatermark) {
        _resetLiveAnchor(sendToPlatform: true);
      } else {
        _scheduleAnchorReplenish();
      }
      return;
    }

    // Case 2: Unchanged anchor (e.g., deleted the last Pinyin composing letter)
    if (allSpaces && text.length == _anchorLen) {
      if (explicitAnchorDeletions > 0 && !prevComposing) {
        _hwBackspaceFallbackTimer?.cancel();
        _lastDeltaBackspaceAt = DateTime.now();
        _emitPcBackspace(count: explicitAnchorDeletions);
      }
      return;
    }

    // Case 3: Committed text (Chinese, English, symbols, voice-IME, or intentional space)
    final committed = _extractAfterAnchor(text);
    if (committed.isNotEmpty) {
      _hwBackspaceFallbackTimer?.cancel();
      if (committed == '\n' || committed == '\r\n') {
        widget.controller.sendKeyEvent('Enter', action: 'tap');
      } else {
        widget.controller.sendUnicodeText(committed);
      }
      _resetLiveAnchor(sendToPlatform: true);
      return;
    }

    if (val.selection.baseOffset == 0 || text.length <= _anchorLowWatermark) {
      _resetLiveAnchor(sendToPlatform: true);
    }
  }

  static bool _isAllAsciiSpaces(String s) {
    for (int i = 0; i < s.length; i++) {
      if (s.codeUnitAt(i) != 0x20) return false;
    }
    return true;
  }

  static bool _hasLeadingSpaces(String s, int n) {
    if (s.length < n) return false;
    for (int i = 0; i < n; i++) {
      if (s.codeUnitAt(i) != 0x20) return false;
    }
    return true;
  }

  static int _countLeadingSpaces(String s, int maxCount) {
    final limit = s.length < maxCount ? s.length : maxCount;
    int i = 0;
    while (i < limit && s.codeUnitAt(i) == 0x20) {
      i++;
    }
    return i;
  }

  @override
  void performAction(TextInputAction action) {
    if (_closed) return;
    // Flush any pending composing/uncommitted text before sending Enter (with zero duplication!)
    final text = _liveValue.text;
    if (!_isAllAsciiSpaces(text)) {
      final afterAnchor = _extractAfterAnchor(text);
      if (_streamedComposing.isNotEmpty) {
        _syncStreamedText(afterAnchor);
      } else if (afterAnchor.isNotEmpty) {
        widget.controller.sendUnicodeText(afterAnchor);
      }
    }
    widget.controller.sendKeyEvent('Enter', action: 'tap');
    NativeBridge.haptic(MicroHaptic.tap);
    _resetLiveAnchor(sendToPlatform: true);
  }

  @override
  void updateFloatingCursor(RawFloatingCursorPoint point) {}

  @override
  void showAutocorrectionPromptRect(int start, int end) {}

  @override
  void connectionClosed() {
    _liveConnection = null;
  }

  @override
  void performPrivateCommand(String action, Map<String, dynamic> data) {}

  @override
  void insertTextPlaceholder(Size size) {}

  @override
  void removeTextPlaceholder() {}

  @override
  void showToolbar() {}

  @override
  void insertContent(KeyboardInsertedContent content) {}

  @override
  void didChangeInputControl(TextInputControl? oldControl, TextInputControl? newControl) {}

  @override
  void performSelector(String selectorName) {}

  void _sendShortcut(String label, String code) {
    NativeBridge.haptic(MicroHaptic.tap);
    if (code.contains('+')) {
      widget.controller.sendHotkey(code);
    } else {
      widget.controller.sendKeyEvent(code, action: 'tap');
    }
    widget.onFeedback('已发送：$label');
  }

  @override
  Widget build(BuildContext context) {
    WidgetsBinding.instance.addPostFrameCallback((_) => _reportHeight());
    final c = context.hubColors;
    final statusLabel = _composingPreview.isNotEmpty ? _composingPreview : '直投中';

    return Material(
      key: _barKey,
      color: c.surface,
      elevation: 10,
      child: Container(
        decoration: BoxDecoration(
          border: Border(
            top: BorderSide(color: c.blue, width: 1.4),
          ),
        ),
        padding: EdgeInsets.fromLTRB(
          8 + widget.horizontalSafePadding.left,
          5,
          8 + widget.horizontalSafePadding.right,
          5 + widget.bottomInset,
        ),
        child: SizedBox(
          height: 32,
          child: Row(
            children: [
              // Live direct-typing indicator / Pinyin preview pill (tap to recall keyboard)
              InkWell(
                key: const ValueKey('rd_ime_status_pill'),
                borderRadius: BorderRadius.circular(999),
                onTap: _openLiveKeyboard,
                child: Container(
                  constraints: const BoxConstraints(maxWidth: 112),
                  padding: const EdgeInsets.symmetric(horizontal: 9, vertical: 5),
                  decoration: BoxDecoration(
                    color: c.blue.withValues(alpha: 0.14),
                    borderRadius: BorderRadius.circular(999),
                    border: Border.all(color: c.blue.withValues(alpha: 0.45)),
                  ),
                  child: Row(
                    mainAxisSize: MainAxisSize.min,
                    children: [
                      Container(
                        width: 6,
                        height: 6,
                        decoration: BoxDecoration(
                          color: c.mint,
                          shape: BoxShape.circle,
                        ),
                      ),
                      const SizedBox(width: 5),
                      Flexible(
                        child: Text(
                          statusLabel,
                          maxLines: 1,
                          overflow: TextOverflow.ellipsis,
                          style: TextStyle(
                            fontSize: 11,
                            fontWeight: FontWeight.w700,
                            color: c.blueStrong,
                          ),
                        ),
                      ),
                    ],
                  ),
                ),
              ),
              const SizedBox(width: 6),

              // Scrollable high-frequency PC shortcut keys
              Expanded(
                child: ListView(
                  scrollDirection: Axis.horizontal,
                  children: [
                    _MiniActionPill(label: 'Esc', onTap: () => _sendShortcut('Esc', 'Esc')),
                    _MiniActionPill(label: 'Tab', onTap: () => _sendShortcut('Tab', 'Tab')),
                    _MiniActionPill(label: '全选', onTap: () => _sendShortcut('Ctrl+A', 'Ctrl+A')),
                    _MiniActionPill(label: '复制', onTap: () => _sendShortcut('Ctrl+C', 'Ctrl+C')),
                    _MiniActionPill(label: '粘贴', onTap: () => _sendShortcut('Ctrl+V', 'Ctrl+V')),
                    _MiniActionPill(label: '撤回', onTap: () => _sendShortcut('Ctrl+Z', 'Ctrl+Z')),
                    _MiniActionPill(label: '←', onTap: () => _sendShortcut('←', 'Left')),
                    _MiniActionPill(label: '→', onTap: () => _sendShortcut('→', 'Right')),
                    _MiniActionPill(
                      icon: Icons.language_rounded,
                      label: '切输入法',
                      onTap: () {
                        NativeBridge.haptic(MicroHaptic.tap);
                        _setAutoCloseSuppression(const Duration(seconds: 5), picking: true);
                        unawaited(NativeBridge.showInputMethodPicker());
                      },
                    ),
                  ],
                ),
              ),
              const SizedBox(width: 4),

              // Fixed right controls: PC / 收起
              _SlimIconBtn(
                key: const ValueKey('rd_ime_switch_pc'),
                label: 'PC',
                onTap: () {
                  NativeBridge.haptic(MicroHaptic.tap);
                  widget.onSwitchToPcKeyboard();
                },
              ),
              const SizedBox(width: 4),
              _SlimIconBtn(
                key: const ValueKey('rd_ime_close'),
                icon: Icons.keyboard_hide_rounded,
                onTap: () {
                  NativeBridge.haptic(MicroHaptic.tap);
                  widget.onClose();
                },
              ),
            ],
          ),
        ),
      ),
    );
  }
}

class _SlimIconBtn extends StatelessWidget {
  const _SlimIconBtn({
    super.key,
    this.icon,
    this.label,
    required this.onTap,
  });

  final IconData? icon;
  final String? label;
  final VoidCallback onTap;

  @override
  Widget build(BuildContext context) {
    final c = context.hubColors;
    return InkWell(
      borderRadius: BorderRadius.circular(7),
      onTap: onTap,
      child: Container(
        height: 30,
        padding: EdgeInsets.symmetric(horizontal: label != null ? 8 : 6),
        decoration: BoxDecoration(
          color: c.surfaceSoft,
          borderRadius: BorderRadius.circular(7),
          border: Border.all(color: c.border),
        ),
        alignment: Alignment.center,
        child: label != null
            ? Text(
                label!,
                style: TextStyle(
                  fontSize: 11,
                  fontWeight: FontWeight.w700,
                  color: c.text,
                ),
              )
            : Icon(icon, size: 16, color: c.text),
      ),
    );
  }
}

class _MiniActionPill extends StatelessWidget {
  const _MiniActionPill({
    this.icon,
    required this.label,
    required this.onTap,
  });

  final IconData? icon;
  final String label;
  final VoidCallback onTap;

  @override
  Widget build(BuildContext context) {
    final c = context.hubColors;
    return Padding(
      padding: const EdgeInsets.only(right: 5),
      child: InkWell(
        borderRadius: BorderRadius.circular(7),
        onTap: onTap,
        child: Container(
          padding: const EdgeInsets.symmetric(horizontal: 8),
          decoration: BoxDecoration(
            color: c.surfaceSoft,
            borderRadius: BorderRadius.circular(7),
            border: Border.all(color: c.border),
          ),
          alignment: Alignment.center,
          child: Row(
            mainAxisSize: MainAxisSize.min,
            children: [
              if (icon != null) ...[
                Icon(icon, size: 12.5, color: c.blue),
                const SizedBox(width: 3),
              ],
              Text(
                label,
                style: TextStyle(
                  fontSize: 11,
                  fontWeight: FontWeight.w700,
                  color: c.text,
                ),
              ),
            ],
          ),
        ),
      ),
    );
  }
}
