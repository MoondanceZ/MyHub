import 'package:flutter/material.dart';
import 'package:flutter/services.dart';

import '../services/hub_controller.dart';
import '../services/native_bridge.dart';
import '../theme/app_theme.dart';
import 'app_toast.dart';

Future<void> showSettingsSheet(BuildContext context, HubController controller) {
  return showModalBottomSheet<void>(
    context: context,
    isScrollControlled: true,
    backgroundColor: Colors.transparent,
    builder: (ctx) => _SettingsSheet(controller: controller),
  );
}

class _SettingsSheet extends StatelessWidget {
  const _SettingsSheet({required this.controller});
  final HubController controller;

  @override
  Widget build(BuildContext context) {
    final c = context.hubColors;
    return AnimatedBuilder(
      animation: controller,
      builder: (context, _) {
        return Container(
          decoration: BoxDecoration(
            color: c.surface,
            borderRadius: const BorderRadius.vertical(top: Radius.circular(22)),
            border: Border(top: BorderSide(color: c.border)),
          ),
          padding: const EdgeInsets.fromLTRB(16, 10, 16, 20),
          child: SafeArea(
            top: false,
            child: Column(
              mainAxisSize: MainAxisSize.min,
              crossAxisAlignment: CrossAxisAlignment.stretch,
              children: [
                Center(
                  child: Container(
                    width: 40,
                    height: 4,
                    decoration: BoxDecoration(
                      color: c.border,
                      borderRadius: BorderRadius.circular(999),
                    ),
                  ),
                ),
                const SizedBox(height: 12),
                Row(
                  children: [
                    Text(
                      '应用设置与外观主题',
                      style: TextStyle(fontSize: 16, fontWeight: FontWeight.w700, color: c.text),
                    ),
                    const Spacer(),
                    TextButton(
                      onPressed: () => Navigator.of(context).pop(),
                      child: const Text('完成'),
                    ),
                  ],
                ),
                const SizedBox(height: 4),
                Text(
                  '界面主题（对齐 DeskHub 风格）',
                  style: TextStyle(fontSize: 12, fontWeight: FontWeight.w600, color: c.dim),
                ),
                const SizedBox(height: 8),
                Container(
                  padding: const EdgeInsets.all(3),
                  decoration: BoxDecoration(
                    color: c.surfaceSoft,
                    borderRadius: BorderRadius.circular(12),
                  ),
                  child: Row(
                    children: [
                      _ThemeOption(
                        label: '跟随系统',
                        selected: controller.themeMode == ThemeMode.system,
                        onTap: () => controller.setThemeMode(ThemeMode.system),
                      ),
                      _ThemeOption(
                        label: '云蓝浅色',
                        selected: controller.themeMode == ThemeMode.light,
                        onTap: () => controller.setThemeMode(ThemeMode.light),
                      ),
                      _ThemeOption(
                        label: '夜间深色',
                        selected: controller.themeMode == ThemeMode.dark,
                        onTap: () => controller.setThemeMode(ThemeMode.dark),
                      ),
                    ],
                  ),
                ),
                const SizedBox(height: 14),
                Container(
                  padding: const EdgeInsets.fromLTRB(12, 10, 12, 10),
                  decoration: BoxDecoration(
                    color: c.surfaceSoft,
                    borderRadius: BorderRadius.circular(12),
                  ),
                  child: Column(
                    crossAxisAlignment: CrossAxisAlignment.start,
                    children: [
                      Text('互传文件接收方式', style: TextStyle(fontSize: 13, fontWeight: FontWeight.w700, color: c.text)),
                      const SizedBox(height: 2),
                      Text(
                        controller.autoAcceptFiles
                            ? '自动接收：电脑发来文件后立即下载并保存到手机'
                            : '手动接收：先在互传列表中展示，点击「下载」后再接收',
                        style: TextStyle(fontSize: 11, color: c.dim),
                      ),
                      const SizedBox(height: 8),
                      Container(
                        padding: const EdgeInsets.all(3),
                        decoration: BoxDecoration(
                          color: c.surface,
                          borderRadius: BorderRadius.circular(10),
                          border: Border.all(color: c.borderSoft),
                        ),
                        child: Row(
                          children: [
                            _ThemeOption(
                              label: '自动接收',
                              selected: controller.autoAcceptFiles,
                              onTap: () => controller.setAutoAcceptFiles(true),
                            ),
                            _ThemeOption(
                              label: '手动接收',
                              selected: !controller.autoAcceptFiles,
                              onTap: () => controller.setAutoAcceptFiles(false),
                            ),
                          ],
                        ),
                      ),
                    ],
                  ),
                ),
                const SizedBox(height: 8),
                _SettingTile(
                  title: '按住说话震动反馈',
                  subtitle: '按下、松开及锁定免提时轻震提示',
                  value: controller.vibrateOnTalk,
                  onChanged: controller.setVibrateOnTalk,
                ),
                const SizedBox(height: 8),
                _SettingTile(
                  title: 'AI 会话通知提醒',
                  subtitle: '电脑端 AI 任务完成或待确认时推送通知并震动',
                  value: controller.aiNotify,
                  onChanged: controller.setAiNotify,
                ),
                const SizedBox(height: 12),
                Container(
                  padding: const EdgeInsets.symmetric(horizontal: 12, vertical: 10),
                  decoration: BoxDecoration(
                    color: c.surfaceSoft,
                    borderRadius: BorderRadius.circular(11),
                  ),
                  child: Column(
                    crossAxisAlignment: CrossAxisAlignment.start,
                    children: [
                      Text('接收文件保存目录', style: TextStyle(fontSize: 11.5, fontWeight: FontWeight.w600, color: c.dim)),
                      const SizedBox(height: 2),
                      Text(
                        controller.downloadsDir.isEmpty ? 'MobileHub/Downloads' : controller.downloadsDir,
                        style: TextStyle(fontSize: 11.5, color: c.text),
                      ),
                    ],
                  ),
                ),
                const SizedBox(height: 8),
                const _AppVersionRow(),
              ],
            ),
          ),
        );
      },
    );
  }
}

class _AppVersionRow extends StatefulWidget {
  const _AppVersionRow();

  @override
  State<_AppVersionRow> createState() => _AppVersionRowState();
}

class _AppVersionRowState extends State<_AppVersionRow> {
  String _version = '';

  @override
  void initState() {
    super.initState();
    NativeBridge.getAppVersion().then((v) {
      if (mounted) setState(() => _version = v);
    });
  }

  @override
  Widget build(BuildContext context) {
    final c = context.hubColors;
    final label = _version.isEmpty ? '读取中…' : 'MobileHub $_version';
    return InkWell(
      borderRadius: BorderRadius.circular(11),
      onTap: _version.isEmpty
          ? null
          : () {
              Clipboard.setData(ClipboardData(text: label));
              NativeBridge.haptic(MicroHaptic.tap);
              AppToast.show('已复制版本号：$label');
            },
      child: Container(
        padding: const EdgeInsets.symmetric(horizontal: 12, vertical: 10),
        decoration: BoxDecoration(
          color: c.surfaceSoft,
          borderRadius: BorderRadius.circular(11),
        ),
        child: Row(
          children: [
            Text('当前版本', style: TextStyle(fontSize: 12, fontWeight: FontWeight.w600, color: c.dim)),
            const Spacer(),
            Text(
              label,
              style: TextStyle(
                fontSize: 12,
                fontWeight: FontWeight.w700,
                color: c.text,
                fontFeatures: const [FontFeature.tabularFigures()],
              ),
            ),
          ],
        ),
      ),
    );
  }
}

class _ThemeOption extends StatelessWidget {
  const _ThemeOption({
    required this.label,
    required this.selected,
    required this.onTap,
  });

  final String label;
  final bool selected;
  final VoidCallback onTap;

  @override
  Widget build(BuildContext context) {
    final c = context.hubColors;
    return Expanded(
      child: GestureDetector(
        onTap: onTap,
        child: AnimatedContainer(
          duration: const Duration(milliseconds: 160),
          padding: const EdgeInsets.symmetric(vertical: 9),
          decoration: BoxDecoration(
            color: selected ? c.surface : Colors.transparent,
            borderRadius: BorderRadius.circular(9),
            boxShadow: selected
                ? [BoxShadow(color: Colors.black.withValues(alpha: 0.08), blurRadius: 4, offset: const Offset(0, 1))]
                : null,
          ),
          alignment: Alignment.center,
          child: Text(
            label,
            style: TextStyle(
              fontSize: 13,
              fontWeight: FontWeight.w700,
              color: selected ? c.blue : c.dim,
            ),
          ),
        ),
      ),
    );
  }
}

class _SettingTile extends StatelessWidget {
  const _SettingTile({
    required this.title,
    required this.subtitle,
    required this.value,
    required this.onChanged,
  });

  final String title;
  final String subtitle;
  final bool value;
  final ValueChanged<bool> onChanged;

  @override
  Widget build(BuildContext context) {
    final c = context.hubColors;
    return Container(
      padding: const EdgeInsets.symmetric(horizontal: 12, vertical: 8),
      decoration: BoxDecoration(
        color: c.surfaceSoft,
        borderRadius: BorderRadius.circular(12),
      ),
      child: Row(
        children: [
          Expanded(
            child: Column(
              crossAxisAlignment: CrossAxisAlignment.start,
              children: [
                Text(title, style: TextStyle(fontSize: 13, fontWeight: FontWeight.w700, color: c.text)),
                Text(subtitle, style: TextStyle(fontSize: 11, color: c.dim)),
              ],
            ),
          ),
          Switch.adaptive(
            value: value,
            activeTrackColor: c.blue,
            onChanged: onChanged,
          ),
        ],
      ),
    );
  }
}
