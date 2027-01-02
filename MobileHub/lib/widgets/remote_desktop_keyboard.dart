import 'package:flutter/material.dart';

import '../models/remote_desktop_models.dart';
import '../services/remote_desktop_controller.dart';
import '../theme/app_theme.dart';
import 'app_toast.dart';
import 'keyboard_inset_spacer.dart';

/// PC-like virtual keyboard with sticky modifiers (Ctrl/Shift/Alt/Win), F1-F12/Nav page,
/// and preset/custom combo macros. Adapts to both landscape overlay and portrait layouts.
class RemoteDesktopKeyboard extends StatefulWidget {
  const RemoteDesktopKeyboard({
    super.key,
    required this.controller,
    required this.onClose,
    required this.onSwitchToIme,
    required this.onKeySent,
    this.initialTab = 0,
    this.isLandscape = false,
  });

  final RemoteDesktopController controller;
  final VoidCallback onClose;
  final VoidCallback onSwitchToIme;
  final ValueChanged<String> onKeySent;
  final int initialTab; // 0 = Main, 1 = F1-F12/Nav, 2 = Macros
  final bool isLandscape;

  @override
  State<RemoteDesktopKeyboard> createState() => _RemoteDesktopKeyboardState();
}

class _RemoteDesktopKeyboardState extends State<RemoteDesktopKeyboard> {
  late int _tab = widget.initialTab;
  final Map<String, DateTime> _lastModTapAt = {};

  void _handleModTap(String modName) {
    final now = DateTime.now();
    final prev = _lastModTapAt[modName];
    final current = widget.controller.stickyMods[modName] ?? StickyModState.off;
    final isQuickSecondTap = prev != null && now.difference(prev).inMilliseconds <= 350;

    if (current == StickyModState.once && isQuickSecondTap) {
      _lastModTapAt.remove(modName);
      widget.controller.lockStickyMod(modName);
      widget.onKeySent('$modName 已常驻锁定（再点取消）');
    } else if (current == StickyModState.locked) {
      _lastModTapAt.remove(modName);
      widget.controller.lockStickyMod(modName);
      widget.onKeySent('$modName 已解锁');
    } else {
      _lastModTapAt[modName] = now;
      widget.controller.toggleStickyMod(modName);
    }
  }

  void _tapKey(String key) {
    final sent = widget.controller.pressVirtualKey(key);
    widget.onKeySent('已发送：$sent');
  }

  void _tapMacro(DesktopMacroEntry macro) {
    widget.controller.sendHotkey(macro.combo);
    widget.onKeySent('已发送：${macro.combo}');
  }

  Future<void> _showComboBuilder() async {
    await showRemoteDesktopComboBuilderSheet(
      context,
      controller: widget.controller,
      onFeedback: widget.onKeySent,
    );
  }

  @override
  Widget build(BuildContext context) {
    return AnimatedBuilder(
      animation: widget.controller,
      builder: (context, _) {
        final c = context.hubColors;
        final glass = widget.controller.keyboardGlass;
        final activeMods = widget.controller.activeModLabels;
        final pad = MediaQuery.paddingOf(context);
        final keyHeight = widget.isLandscape ? 29.0 : 38.0;
        final bgColor = glass && widget.isLandscape
            ? c.bg.withValues(alpha: 0.94)
            : c.bg;

        return Material(
          color: bgColor,
          child: Container(
            decoration: BoxDecoration(
              border: Border(
                top: BorderSide(color: c.blue.withValues(alpha: 0.65), width: 1.2),
              ),
            ),
            padding: EdgeInsets.fromLTRB(
              widget.isLandscape ? 10 + pad.left * 0.45 : 6,
              5,
              widget.isLandscape ? 10 + pad.right * 0.45 : 6,
              pad.bottom + 5,
            ),
            child: Column(
              mainAxisSize: MainAxisSize.min,
              children: [
                // Top keyboard command bar
                SizedBox(
                  height: 30,
                  child: Row(
                    children: [
                      // Sticky status pill
                      Flexible(
                        flex: widget.isLandscape ? 3 : 2,
                        child: Container(
                          height: 28,
                          padding: const EdgeInsets.symmetric(horizontal: 8),
                          decoration: BoxDecoration(
                            color: activeMods.isNotEmpty ? c.surfacePill : c.surface,
                            borderRadius: BorderRadius.circular(7),
                            border: Border.all(
                              color: activeMods.isNotEmpty ? c.blue : c.border,
                            ),
                          ),
                          alignment: Alignment.centerLeft,
                          child: Text(
                            activeMods.isEmpty
                                ? (widget.isLandscape ? '就绪：单击粘滞 · 双击锁死' : '点修饰键组合')
                                : '待组合：${activeMods.join(' + ')} + …',
                            maxLines: 1,
                            overflow: TextOverflow.ellipsis,
                            style: TextStyle(
                              fontSize: 10.5,
                              fontWeight: FontWeight.w700,
                              color: activeMods.isNotEmpty ? c.blueStrong : c.dim,
                            ),
                          ),
                        ),
                      ),
                      const SizedBox(width: 6),
                      // Mode tabs
                      Container(
                        padding: const EdgeInsets.all(2),
                        decoration: BoxDecoration(
                          color: c.surfaceSoft,
                          borderRadius: BorderRadius.circular(7),
                          border: Border.all(color: c.border),
                        ),
                        child: Row(
                          mainAxisSize: MainAxisSize.min,
                          children: [
                            _KbTabBtn('主键盘', _tab == 0, () => setState(() => _tab = 0)),
                            _KbTabBtn('F1-12', _tab == 1, () => setState(() => _tab = 1)),
                            _KbTabBtn('宏', _tab == 2, () => setState(() => _tab = 2)),
                          ],
                        ),
                      ),
                      const SizedBox(width: 6),
                      _KbToolBtn(
                        label: '组合键',
                        onTap: _showComboBuilder,
                      ),
                      const SizedBox(width: 4),
                      _KbToolBtn(
                        label: '输入法',
                        highlight: true,
                        onTap: widget.onSwitchToIme,
                      ),
                      if (widget.isLandscape) ...[
                        const SizedBox(width: 4),
                        _KbToolBtn(
                          label: glass ? '透明' : '实心',
                          onTap: () => widget.controller.setKeyboardGlass(!glass),
                        ),
                      ],
                      if (activeMods.isNotEmpty) ...[
                        const SizedBox(width: 4),
                        _KbToolBtn(
                          label: '清修饰',
                          onTap: widget.controller.clearStickyMods,
                        ),
                      ],
                      const SizedBox(width: 4),
                      _KbToolBtn(
                        label: '▾',
                        onTap: widget.onClose,
                      ),
                    ],
                  ),
                ),
                const SizedBox(height: 6),

                if (_tab == 0)
                  _buildMainPane(keyHeight)
                else if (_tab == 1)
                  _buildFnPane(keyHeight)
                else
                  _buildMacroPane(),
              ],
            ),
          ),
        );
      },
    );
  }

  Widget _buildMainPane(double h) {
    return Column(
      mainAxisSize: MainAxisSize.min,
      children: [
        _keyRow(h, [
          _k('Esc', 'Esc', fn: true),
          _k('`', '`'),
          _k('1', '1'),
          _k('2', '2'),
          _k('3', '3'),
          _k('4', '4'),
          _k('5', '5'),
          _k('6', '6'),
          _k('7', '7'),
          _k('8', '8'),
          _k('9', '9'),
          _k('0', '0'),
          _k('-', '-'),
          _k('=', '='),
          _k('⌫', 'Backspace', flex: 15, fn: true),
        ]),
        const SizedBox(height: 4),
        _keyRow(h, [
          _k('Tab', 'Tab', flex: 13, fn: true),
          _k('Q', 'Q'),
          _k('W', 'W'),
          _k('E', 'E'),
          _k('R', 'R'),
          _k('T', 'T'),
          _k('Y', 'Y'),
          _k('U', 'U'),
          _k('I', 'I'),
          _k('O', 'O'),
          _k('P', 'P'),
          _k('[', '['),
          _k(']', ']'),
          _k('\\', '\\'),
          _k('Del', 'Delete', fn: true),
        ]),
        const SizedBox(height: 4),
        _keyRow(h, [
          _k('Caps', 'CapsLock', flex: 15, fn: true),
          _k('A', 'A'),
          _k('S', 'S'),
          _k('D', 'D'),
          _k('F', 'F'),
          _k('G', 'G'),
          _k('H', 'H'),
          _k('J', 'J'),
          _k('K', 'K'),
          _k('L', 'L'),
          _k(';', ';'),
          _k("'", "'"),
          _k('↵ Enter', 'Enter', flex: 20, primary: true),
        ]),
        const SizedBox(height: 4),
        _keyRow(h, [
          _modKey('⇧ Shift', 'Shift', flex: 16),
          _k('Z', 'Z'),
          _k('X', 'X'),
          _k('C', 'C'),
          _k('V', 'V'),
          _k('B', 'B'),
          _k('N', 'N'),
          _k('M', 'M'),
          _k(',', ','),
          _k('.', '.'),
          _k('/', '/'),
          _k('↑', 'Up', fn: true),
          _modKey('Shift', 'Shift', flex: 14),
        ]),
        const SizedBox(height: 4),
        _keyRow(h, [
          _modKey('Ctrl', 'Ctrl', flex: 14),
          _modKey('Win', 'Win', flex: 12),
          _modKey('Alt', 'Alt', flex: 12),
          _k('Space', 'Space', flex: 44),
          _modKey('Alt', 'Alt', flex: 12),
          _k('←', 'Left', fn: true),
          _k('↓', 'Down', fn: true),
          _k('→', 'Right', fn: true),
        ]),
      ],
    );
  }

  Widget _buildFnPane(double h) {
    return Column(
      mainAxisSize: MainAxisSize.min,
      children: [
        _keyRow(h, [
          _k('Esc', 'Esc', fn: true),
          for (int i = 1; i <= 12; i++) _k('F$i', 'F$i'),
        ]),
        const SizedBox(height: 5),
        _keyRow(h, [
          _k('PrtSc', 'PrtSc', fn: true),
          _k('Ins', 'Insert', fn: true),
          _k('Del', 'Delete', fn: true),
          _k('Home', 'Home', fn: true),
          _k('End', 'End', fn: true),
          _k('PgUp', 'PgUp', fn: true),
          _k('PgDn', 'PgDn', fn: true),
          _k('Menu', 'Menu', fn: true),
        ]),
        const SizedBox(height: 5),
        _keyRow(h, [
          _modKey('Ctrl (粘滞)', 'Ctrl'),
          _modKey('Shift (粘滞)', 'Shift'),
          _modKey('Alt (粘滞)', 'Alt'),
          _modKey('Win (粘滞)', 'Win'),
        ]),
        const SizedBox(height: 5),
        _keyRow(h, [
          _k('任务管理器', 'Ctrl+Shift+Esc', fn: true),
          _k('关闭窗口 (Alt+F4)', 'Alt+F4', fn: true),
          _k('切换窗口 (Alt+Tab)', 'Alt+Tab', fn: true),
          _k('显示桌面 (Win+D)', 'Win+D', fn: true),
        ]),
      ],
    );
  }

  Widget _buildMacroPane() {
    final macros = widget.controller.allMacros;
    final cols = widget.isLandscape ? 4 : 3;
    return ConstrainedBox(
      constraints: BoxConstraints(maxHeight: widget.isLandscape ? 145 : 196),
      child: GridView.builder(
        shrinkWrap: true,
        gridDelegate: SliverGridDelegateWithFixedCrossAxisCount(
          crossAxisCount: cols,
          crossAxisSpacing: 6,
          mainAxisSpacing: 6,
          childAspectRatio: widget.isLandscape ? 3.2 : 2.35,
        ),
        itemCount: macros.length + 1,
        itemBuilder: (context, idx) {
          final c = context.hubColors;
          if (idx == macros.length) {
            return InkWell(
              borderRadius: BorderRadius.circular(8),
              onTap: _showComboBuilder,
              child: Container(
                decoration: BoxDecoration(
                  color: c.surfacePill,
                  borderRadius: BorderRadius.circular(8),
                  border: Border.all(color: c.blue),
                ),
                alignment: Alignment.center,
                child: Text(
                  '+ 自定义组合键',
                  style: TextStyle(
                    fontSize: 11,
                    fontWeight: FontWeight.w700,
                    color: c.blueStrong,
                  ),
                ),
              ),
            );
          }
          final m = macros[idx];
          return InkWell(
            borderRadius: BorderRadius.circular(8),
            onTap: () => _tapMacro(m),
            onLongPress: m.custom
                ? () async {
                    await widget.controller.removeCustomMacro(m.combo);
                    widget.onKeySent('已删除自定义宏：${m.combo}');
                  }
                : null,
            child: Container(
              padding: const EdgeInsets.symmetric(horizontal: 6),
              decoration: BoxDecoration(
                color: c.surface,
                borderRadius: BorderRadius.circular(8),
                border: Border.all(color: c.border),
              ),
              child: Column(
                mainAxisAlignment: MainAxisAlignment.center,
                children: [
                  Text(
                    m.combo,
                    maxLines: 1,
                    overflow: TextOverflow.ellipsis,
                    style: TextStyle(
                      fontSize: 11,
                      fontWeight: FontWeight.w800,
                      color: c.blueStrong,
                    ),
                  ),
                  Text(
                    m.custom ? '${m.label} (长按删)' : m.label,
                    maxLines: 1,
                    overflow: TextOverflow.ellipsis,
                    style: TextStyle(fontSize: 9.5, color: c.dim),
                  ),
                ],
              ),
            ),
          );
        },
      ),
    );
  }

  Widget _keyRow(double height, List<Widget> children) {
    return SizedBox(
      height: height,
      child: Row(
        crossAxisAlignment: CrossAxisAlignment.stretch,
        children: children,
      ),
    );
  }

  Widget _k(
    String label,
    String keyCode, {
    int flex = 10,
    bool fn = false,
    bool primary = false,
  }) {
    final c = context.hubColors;
    return Expanded(
      flex: flex,
      child: Padding(
        padding: const EdgeInsets.symmetric(horizontal: 1.8),
        child: Material(
          color: primary
              ? c.blue
              : fn
                  ? c.surfaceSoft
                  : c.surface,
          borderRadius: BorderRadius.circular(6),
          child: InkWell(
            borderRadius: BorderRadius.circular(6),
            onTap: () => _tapKey(keyCode),
            child: Container(
              decoration: BoxDecoration(
                borderRadius: BorderRadius.circular(6),
                border: Border.all(
                  color: primary ? c.blue : c.border,
                  width: 0.9,
                ),
              ),
              alignment: Alignment.center,
              padding: const EdgeInsets.symmetric(horizontal: 1),
              child: FittedBox(
                fit: BoxFit.scaleDown,
                child: Text(
                  label,
                  style: TextStyle(
                    fontSize: fn ? 10 : 11.5,
                    fontWeight: FontWeight.w700,
                    color: primary
                        ? Colors.white
                        : fn
                            ? c.dim
                            : c.text,
                  ),
                ),
              ),
            ),
          ),
        ),
      ),
    );
  }

  Widget _modKey(String label, String modName, {int flex = 10}) {
    final c = context.hubColors;
    final st = widget.controller.stickyMods[modName] ?? StickyModState.off;
    final bg = switch (st) {
      StickyModState.once => c.blue,
      StickyModState.locked => c.amber,
      StickyModState.off => c.surfacePill,
    };
    final border = switch (st) {
      StickyModState.once => c.blue,
      StickyModState.locked => c.amber,
      StickyModState.off => c.border,
    };
    final dotColor = switch (st) {
      StickyModState.once => c.mint,
      StickyModState.locked => Colors.white,
      StickyModState.off => c.dim.withValues(alpha: 0.45),
    };

    return Expanded(
      flex: flex,
      child: Padding(
        padding: const EdgeInsets.symmetric(horizontal: 1.8),
        child: GestureDetector(
          onTap: () => _handleModTap(modName),
          child: Container(
            decoration: BoxDecoration(
              color: bg,
              borderRadius: BorderRadius.circular(6),
              border: Border.all(color: border, width: st == StickyModState.off ? 0.9 : 1.3),
            ),
            child: Stack(
              alignment: Alignment.center,
              children: [
                Padding(
                  padding: const EdgeInsets.symmetric(horizontal: 2),
                  child: FittedBox(
                    fit: BoxFit.scaleDown,
                    child: Text(
                      label,
                      style: TextStyle(
                        fontSize: 10.5,
                        fontWeight: FontWeight.w800,
                        color: st == StickyModState.off
                            ? c.blueStrong
                            : Colors.white,
                      ),
                    ),
                  ),
                ),
                Positioned(
                  top: 3,
                  right: 3,
                  child: Container(
                    width: 4.5,
                    height: 4.5,
                    decoration: BoxDecoration(color: dotColor, shape: BoxShape.circle),
                  ),
                ),
              ],
            ),
          ),
        ),
      ),
    );
  }
}

class _KbTabBtn extends StatelessWidget {
  const _KbTabBtn(this.label, this.active, this.onTap);
  final String label;
  final bool active;
  final VoidCallback onTap;

  @override
  Widget build(BuildContext context) {
    final c = context.hubColors;
    return GestureDetector(
      onTap: onTap,
      child: Container(
        padding: const EdgeInsets.symmetric(horizontal: 8, vertical: 3),
        decoration: BoxDecoration(
          color: active ? c.blue : Colors.transparent,
          borderRadius: BorderRadius.circular(5),
        ),
        child: Text(
          label,
          style: TextStyle(
            fontSize: 10.5,
            fontWeight: FontWeight.w700,
            color: active ? Colors.white : c.dim,
          ),
        ),
      ),
    );
  }
}

class _KbToolBtn extends StatelessWidget {
  const _KbToolBtn({
    required this.label,
    required this.onTap,
    this.highlight = false,
  });

  final String label;
  final VoidCallback onTap;
  final bool highlight;

  @override
  Widget build(BuildContext context) {
    final c = context.hubColors;
    return InkWell(
      borderRadius: BorderRadius.circular(6),
      onTap: onTap,
      child: Container(
        height: 28,
        padding: const EdgeInsets.symmetric(horizontal: 8),
        decoration: BoxDecoration(
          color: highlight ? c.blue : c.surface,
          borderRadius: BorderRadius.circular(6),
          border: Border.all(
            color: highlight ? c.blue : c.border,
          ),
        ),
        alignment: Alignment.center,
        child: Text(
          label,
          style: TextStyle(
            fontSize: 10.5,
            fontWeight: FontWeight.w700,
            color: highlight ? Colors.white : c.text,
          ),
        ),
      ),
    );
  }
}

/// Interactive multi-key combo builder modal: tap any combination of modifiers + keys,
/// send immediately as a combined hotkey, or save persistently as a reusable macro.
Future<void> showRemoteDesktopComboBuilderSheet(
  BuildContext context, {
  required RemoteDesktopController controller,
  required ValueChanged<String> onFeedback,
}) {
  return showModalBottomSheet<void>(
    context: context,
    isScrollControlled: true,
    useSafeArea: true,
    backgroundColor: Colors.transparent,
    builder: (ctx) => _ComboBuilderSheet(
      controller: controller,
      onFeedback: onFeedback,
    ),
  );
}

class _ComboKeyOption {
  const _ComboKeyOption(this.label, this.code);
  final String label;
  final String code;
}

class _ComboBuilderSheet extends StatefulWidget {
  const _ComboBuilderSheet({
    required this.controller,
    required this.onFeedback,
  });

  final RemoteDesktopController controller;
  final ValueChanged<String> onFeedback;

  @override
  State<_ComboBuilderSheet> createState() => _ComboBuilderSheetState();
}

class _ComboBuilderSheetState extends State<_ComboBuilderSheet> {
  static const List<String> _modOrder = ['Ctrl', 'Shift', 'Alt', 'Win'];
  static const List<_ComboKeyOption> _controlKeys = [
    _ComboKeyOption('Esc', 'Esc'),
    _ComboKeyOption('Tab', 'Tab'),
    _ComboKeyOption('Enter', 'Enter'),
    _ComboKeyOption('Space', 'Space'),
    _ComboKeyOption('⌫ Back', 'Backspace'),
    _ComboKeyOption('Del', 'Delete'),
    _ComboKeyOption('PrtSc', 'PrtSc'),
    _ComboKeyOption('Ins', 'Insert'),
    _ComboKeyOption('Home', 'Home'),
    _ComboKeyOption('End', 'End'),
    _ComboKeyOption('PgUp', 'PgUp'),
    _ComboKeyOption('PgDn', 'PgDn'),
    _ComboKeyOption('↑', 'Up'),
    _ComboKeyOption('↓', 'Down'),
    _ComboKeyOption('←', 'Left'),
    _ComboKeyOption('→', 'Right'),
  ];
  static const List<String> _letters = [
    'A', 'B', 'C', 'D', 'E', 'F', 'G', 'H', 'I', 'J', 'K', 'L', 'M',
    'N', 'O', 'P', 'Q', 'R', 'S', 'T', 'U', 'V', 'W', 'X', 'Y', 'Z',
  ];
  static const List<String> _digits = ['0', '1', '2', '3', '4', '5', '6', '7', '8', '9'];
  static const List<String> _fnKeys = [
    'F1', 'F2', 'F3', 'F4', 'F5', 'F6', 'F7', 'F8', 'F9', 'F10', 'F11', 'F12',
  ];
  static const List<String> _symbols = ['`', '-', '=', '[', ']', '\\', ';', "'", ',', '.', '/'];

  final Set<String> _selectedMods = {};
  final List<String> _selectedKeys = [];
  final TextEditingController _labelCtrl = TextEditingController();

  @override
  void dispose() {
    _labelCtrl.dispose();
    super.dispose();
  }

  List<String> get _orderedCombo => [
        for (final m in _modOrder)
          if (_selectedMods.contains(m)) m,
        ..._selectedKeys,
      ];

  String get _comboString => _orderedCombo.join('+');

  void _toggleMod(String mod) {
    setState(() {
      if (_selectedMods.contains(mod)) {
        _selectedMods.remove(mod);
      } else {
        _selectedMods.add(mod);
      }
    });
  }

  void _toggleKey(String code) {
    setState(() {
      if (_selectedKeys.contains(code)) {
        _selectedKeys.remove(code);
      } else {
        _selectedKeys.add(code);
      }
    });
  }

  void _removeItem(String code) {
    setState(() {
      _selectedMods.remove(code);
      _selectedKeys.remove(code);
    });
  }

  void _backspace() {
    setState(() {
      if (_selectedKeys.isNotEmpty) {
        _selectedKeys.removeLast();
      } else {
        for (final m in _modOrder.reversed) {
          if (_selectedMods.remove(m)) break;
        }
      }
    });
  }

  void _clear() {
    setState(() {
      _selectedMods.clear();
      _selectedKeys.clear();
    });
  }

  void _sendNow() {
    final combo = _comboString;
    if (combo.isEmpty) return;
    widget.controller.sendHotkey(combo);
    widget.onFeedback('已发送组合键：$combo');
    Navigator.of(context).pop();
  }

  Future<void> _saveMacro() async {
    final combo = _comboString;
    if (combo.isEmpty) return;
    await widget.controller.addCustomMacro(combo, _labelCtrl.text);
    widget.onFeedback('已保存宏：$combo');
    if (mounted) {
      AppToast.show(
        '已保存到常用组合宏：$combo',
        kind: AppToastKind.success,
        duration: const Duration(milliseconds: 1600),
        fallbackContext: context,
      );
    }
  }

  @override
  Widget build(BuildContext context) {
    final c = context.hubColors;
    final comboItems = _orderedCombo;
    final hasSelection = comboItems.isNotEmpty;

    return Container(
      decoration: BoxDecoration(
        color: c.surface,
        borderRadius: const BorderRadius.vertical(top: Radius.circular(20)),
        border: Border(
          top: BorderSide(color: c.border),
        ),
      ),
      constraints: BoxConstraints(
        maxHeight: MediaQuery.sizeOf(context).height * 0.86,
      ),
      child: Column(
          mainAxisSize: MainAxisSize.min,
          children: [
            // Header
            Padding(
              padding: const EdgeInsets.fromLTRB(16, 10, 10, 6),
              child: Row(
                children: [
                  Icon(Icons.keyboard_command_key_rounded, size: 18, color: c.blue),
                  const SizedBox(width: 8),
                  Text(
                    '自定义组合按键（多选组合发送）',
                    style: TextStyle(
                      color: c.text,
                      fontSize: 14,
                      fontWeight: FontWeight.w800,
                    ),
                  ),
                  const Spacer(),
                  IconButton(
                    visualDensity: VisualDensity.compact,
                    icon: Icon(Icons.close_rounded, color: c.dim, size: 20),
                    onPressed: () => Navigator.of(context).pop(),
                  ),
                ],
              ),
            ),

            // Selected Combo Preview Bar
            Container(
              margin: const EdgeInsets.symmetric(horizontal: 14),
              padding: const EdgeInsets.symmetric(horizontal: 10, vertical: 8),
              decoration: BoxDecoration(
                color: c.surfaceSoft,
                borderRadius: BorderRadius.circular(12),
                border: Border.all(
                  color: hasSelection ? c.blue : c.border,
                ),
              ),
              child: Row(
                children: [
                  Expanded(
                    child: hasSelection
                        ? Wrap(
                            spacing: 5,
                            runSpacing: 5,
                            crossAxisAlignment: WrapCrossAlignment.center,
                            children: [
                              for (int i = 0; i < comboItems.length; i++) ...[
                                if (i > 0)
                                  Text(
                                    '+',
                                    style: TextStyle(
                                      color: c.blue,
                                      fontSize: 12,
                                      fontWeight: FontWeight.w900,
                                    ),
                                  ),
                                GestureDetector(
                                  onTap: () => _removeItem(comboItems[i]),
                                  child: Container(
                                    padding: const EdgeInsets.symmetric(horizontal: 8, vertical: 4),
                                    decoration: BoxDecoration(
                                      color: _selectedMods.contains(comboItems[i])
                                          ? c.blue
                                          : c.surfacePill,
                                      borderRadius: BorderRadius.circular(7),
                                      border: Border.all(color: c.blue),
                                    ),
                                    child: Row(
                                      mainAxisSize: MainAxisSize.min,
                                      children: [
                                        Text(
                                          comboItems[i],
                                          style: TextStyle(
                                            color: _selectedMods.contains(comboItems[i])
                                                ? Colors.white
                                                : c.blueStrong,
                                            fontSize: 11.5,
                                            fontWeight: FontWeight.w800,
                                          ),
                                        ),
                                        const SizedBox(width: 4),
                                        Icon(
                                          Icons.close_rounded,
                                          size: 12,
                                          color: _selectedMods.contains(comboItems[i])
                                              ? Colors.white70
                                              : c.blueStrong,
                                        ),
                                      ],
                                    ),
                                  ),
                                ),
                              ],
                            ],
                          )
                        : Text(
                            '点选下方多个按键组合（如 Ctrl + Shift + A），可立即发送或存为常用宏',
                            style: TextStyle(color: c.dim, fontSize: 11.5),
                          ),
                  ),
                  if (hasSelection) ...[
                    const SizedBox(width: 6),
                    _KbToolBtn(label: '退格', onTap: _backspace),
                    const SizedBox(width: 4),
                    _KbToolBtn(label: '清空', onTap: _clear),
                  ],
                ],
              ),
            ),
            const SizedBox(height: 8),

            // Scrollable Visual Key Picker
            Flexible(
              child: SingleChildScrollView(
                padding: const EdgeInsets.fromLTRB(14, 2, 14, 10),
                child: Column(
                  crossAxisAlignment: CrossAxisAlignment.start,
                  children: [
                    _sectionLabel('修饰键（可多选）'),
                    const SizedBox(height: 6),
                    Row(
                      children: [
                        for (final m in _modOrder) ...[
                          Expanded(
                            child: _PickerKeyChip(
                              label: m,
                              selected: _selectedMods.contains(m),
                              accentMod: true,
                              onTap: () => _toggleMod(m),
                            ),
                          ),
                          if (m != _modOrder.last) const SizedBox(width: 6),
                        ],
                      ],
                    ),
                    const SizedBox(height: 10),

                    _sectionLabel('常用功能 / 方向键'),
                    const SizedBox(height: 6),
                    Wrap(
                      spacing: 5,
                      runSpacing: 5,
                      children: [
                        for (final opt in _controlKeys)
                          _PickerKeyChip(
                            label: opt.label,
                            selected: _selectedKeys.contains(opt.code),
                            onTap: () => _toggleKey(opt.code),
                          ),
                      ],
                    ),
                    const SizedBox(height: 10),

                    _sectionLabel('字母键 A - Z'),
                    const SizedBox(height: 6),
                    Wrap(
                      spacing: 5,
                      runSpacing: 5,
                      children: [
                        for (final k in _letters)
                          _PickerKeyChip(
                            label: k,
                            minWidth: 34,
                            selected: _selectedKeys.contains(k),
                            onTap: () => _toggleKey(k),
                          ),
                      ],
                    ),
                    const SizedBox(height: 10),

                    _sectionLabel('数字 0 - 9 & F1 - F12 & 符号'),
                    const SizedBox(height: 6),
                    Wrap(
                      spacing: 5,
                      runSpacing: 5,
                      children: [
                        for (final k in _digits)
                          _PickerKeyChip(
                            label: k,
                            minWidth: 32,
                            selected: _selectedKeys.contains(k),
                            onTap: () => _toggleKey(k),
                          ),
                        for (final k in _fnKeys)
                          _PickerKeyChip(
                            label: k,
                            minWidth: 38,
                            selected: _selectedKeys.contains(k),
                            onTap: () => _toggleKey(k),
                          ),
                        for (final k in _symbols)
                          _PickerKeyChip(
                            label: k,
                            minWidth: 32,
                            selected: _selectedKeys.contains(k),
                            onTap: () => _toggleKey(k),
                          ),
                      ],
                    ),
                  ],
                ),
              ),
            ),

            // Pinned Bottom Bar: optional macro label + Save / Send Now buttons
            Container(
              padding: EdgeInsets.fromLTRB(14, 8, 14, MediaQuery.paddingOf(context).bottom + 10),
              decoration: BoxDecoration(
                color: c.bg,
                border: Border(
                  top: BorderSide(color: c.borderSoft),
                ),
              ),
              child: Column(
                mainAxisSize: MainAxisSize.min,
                children: [
                  SizedBox(
                    height: 36,
                    child: TextField(
                      controller: _labelCtrl,
                      style: TextStyle(color: c.text, fontSize: 12),
                      decoration: InputDecoration(
                        hintText: '宏名称（保存时可选，如：飞书截图、终端分屏）',
                        hintStyle: TextStyle(color: c.dim, fontSize: 11.5),
                        isDense: true,
                        filled: true,
                        fillColor: c.surface,
                        contentPadding: const EdgeInsets.symmetric(horizontal: 10, vertical: 8),
                        border: OutlineInputBorder(
                          borderRadius: BorderRadius.circular(9),
                          borderSide: BorderSide(color: c.border),
                        ),
                        enabledBorder: OutlineInputBorder(
                          borderRadius: BorderRadius.circular(9),
                          borderSide: BorderSide(color: c.border),
                        ),
                      ),
                    ),
                  ),
                  const SizedBox(height: 8),
                  Row(
                    children: [
                      Expanded(
                        flex: 4,
                        child: OutlinedButton.icon(
                          style: OutlinedButton.styleFrom(
                            foregroundColor: c.blueStrong,
                            side: BorderSide(
                              color: hasSelection ? c.blue : c.border,
                            ),
                            padding: const EdgeInsets.symmetric(vertical: 11),
                            shape: RoundedRectangleBorder(borderRadius: BorderRadius.circular(11)),
                          ),
                          onPressed: hasSelection ? _saveMacro : null,
                          icon: const Icon(Icons.bookmark_add_outlined, size: 17),
                          label: const Text('存为常用宏', style: TextStyle(fontSize: 12.5, fontWeight: FontWeight.w700)),
                        ),
                      ),
                      const SizedBox(width: 8),
                      Expanded(
                        flex: 5,
                        child: FilledButton.icon(
                          style: FilledButton.styleFrom(
                            backgroundColor: c.blue,
                            foregroundColor: Colors.white,
                            disabledBackgroundColor: c.surfaceSoft,
                            disabledForegroundColor: c.dim,
                            padding: const EdgeInsets.symmetric(vertical: 11),
                            shape: RoundedRectangleBorder(borderRadius: BorderRadius.circular(11)),
                          ),
                          onPressed: hasSelection ? _sendNow : null,
                          icon: const Icon(Icons.send_rounded, size: 16),
                          label: Text(
                            hasSelection ? '立即组合发送' : '请先选按键',
                            style: const TextStyle(fontSize: 12.5, fontWeight: FontWeight.w800),
                          ),
                        ),
                      ),
                    ],
                  ),
                ],
              ),
            ),
            const KeyboardInsetSpacer(),
          ],
        ),
      );
  }

  Widget _sectionLabel(String text) => Text(
        text,
        style: TextStyle(
          color: context.hubColors.dim,
          fontSize: 11,
          fontWeight: FontWeight.w700,
        ),
      );
}

class _PickerKeyChip extends StatelessWidget {
  const _PickerKeyChip({
    required this.label,
    required this.selected,
    required this.onTap,
    this.accentMod = false,
    this.minWidth = 42,
  });

  final String label;
  final bool selected;
  final VoidCallback onTap;
  final bool accentMod;
  final double minWidth;

  @override
  Widget build(BuildContext context) {
    final c = context.hubColors;
    final bg = selected
        ? c.blue
        : (accentMod ? c.surfacePill : c.surfaceSoft);
    final border = selected
        ? c.blue
        : c.border;
    return InkWell(
      borderRadius: BorderRadius.circular(8),
      onTap: onTap,
      child: ConstrainedBox(
        constraints: BoxConstraints(minWidth: minWidth, minHeight: 32),
        child: DecoratedBox(
          decoration: BoxDecoration(
            color: bg,
            borderRadius: BorderRadius.circular(8),
            border: Border.all(color: border, width: selected ? 1.4 : 1.0),
          ),
          child: Padding(
            padding: const EdgeInsets.symmetric(horizontal: 9, vertical: 6),
            child: Center(
              widthFactor: 1.0,
              heightFactor: 1.0,
              child: Text(
                label,
                textAlign: TextAlign.center,
                style: TextStyle(
                  fontSize: 11.5,
                  fontWeight: FontWeight.w700,
                  color: selected
                      ? Colors.white
                      : (accentMod ? c.blueStrong : c.text),
                ),
              ),
            ),
          ),
        ),
      ),
    );
  }
}
