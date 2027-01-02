import 'package:flutter/material.dart';

import '../models/remote_desktop_models.dart';
import '../services/remote_desktop_controller.dart';
import '../theme/app_theme.dart';

Future<void> showRemoteDesktopSettingsSheet(
  BuildContext context,
  RemoteDesktopController controller, {
  required VoidCallback onDisconnect,
}) {
  return showModalBottomSheet<void>(
    context: context,
    isScrollControlled: true,
    useSafeArea: true,
    backgroundColor: Colors.transparent,
    builder: (ctx) => _RemoteDesktopSettingsSheet(
      controller: controller,
      onDisconnect: () {
        Navigator.pop(ctx);
        onDisconnect();
      },
    ),
  );
}

class _RemoteDesktopSettingsSheet extends StatelessWidget {
  const _RemoteDesktopSettingsSheet({
    required this.controller,
    required this.onDisconnect,
  });

  final RemoteDesktopController controller;
  final VoidCallback onDisconnect;

  @override
  Widget build(BuildContext context) {
    final c = context.hubColors;
    return AnimatedBuilder(
      animation: Listenable.merge([controller, controller.statsListenable]),
      builder: (context, _) {
        final s = controller.stats;
        final codecBadge = [
          s.encoderName.isNotEmpty
              ? s.encoderName
              : (s.codec == 'hevc' ? 'H.265' : s.codec == 'h264' ? 'H.264' : 'JPEG'),
          if (s.measuredKbps > 0) '${(s.measuredKbps / 1000).toStringAsFixed(1)} Mbps',
          if (s.rttMs > 0) '${s.rttMs}ms',
        ].join(' · ');

        return Container(
          decoration: BoxDecoration(
            color: c.surface,
            borderRadius: const BorderRadius.vertical(top: Radius.circular(22)),
            border: Border(top: BorderSide(color: c.border)),
          ),
          child: ConstrainedBox(
            constraints: BoxConstraints(
              maxHeight: MediaQuery.sizeOf(context).height * 0.86,
            ),
            child: ListView(
              shrinkWrap: true,
              padding: const EdgeInsets.fromLTRB(16, 10, 16, 20),
              children: [
                Center(
                  child: Container(
                    width: 38,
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
                      '远程画面与操控设置',
                      style: TextStyle(fontSize: 16, fontWeight: FontWeight.w800, color: c.text),
                    ),
                    const Spacer(),
                    Container(
                      padding: const EdgeInsets.symmetric(horizontal: 9, vertical: 3),
                      decoration: BoxDecoration(
                        color: c.mintSoft,
                        borderRadius: BorderRadius.circular(999),
                      ),
                      child: Text(
                        codecBadge,
                        style: TextStyle(fontSize: 10.5, fontWeight: FontWeight.w700, color: c.mint),
                      ),
                    ),
                  ],
                ),
                const SizedBox(height: 14),

                // Monitors
                if (controller.monitors.isNotEmpty) ...[
                  Row(
                    children: [
                      Text(
                        '选择显示器（已发现 ${controller.monitors.length} 块）',
                        style: TextStyle(fontSize: 12, fontWeight: FontWeight.w700, color: c.dim),
                      ),
                      const Spacer(),
                      Text(
                        '实时无缝切换',
                        style: TextStyle(fontSize: 11, fontWeight: FontWeight.w700, color: c.blue),
                      ),
                    ],
                  ),
                  const SizedBox(height: 8),
                  GridView.builder(
                    shrinkWrap: true,
                    physics: const NeverScrollableScrollPhysics(),
                    gridDelegate: const SliverGridDelegateWithFixedCrossAxisCount(
                      crossAxisCount: 2,
                      crossAxisSpacing: 8,
                      mainAxisSpacing: 8,
                      childAspectRatio: 1.85,
                    ),
                    itemCount: controller.monitors.length,
                    itemBuilder: (_, idx) {
                      final m = controller.monitors[idx];
                      final selected = m.index == controller.activeMonitorIndex;
                      return InkWell(
                        borderRadius: BorderRadius.circular(12),
                        onTap: () => controller.selectMonitor(m.index),
                        child: Container(
                          padding: const EdgeInsets.all(9),
                          decoration: BoxDecoration(
                            color: selected ? c.surfacePill : c.surfaceSoft,
                            borderRadius: BorderRadius.circular(12),
                            border: Border.all(
                              color: selected ? c.blue : c.border,
                              width: selected ? 1.5 : 1,
                            ),
                          ),
                          child: Column(
                            crossAxisAlignment: CrossAxisAlignment.start,
                            mainAxisAlignment: MainAxisAlignment.center,
                            children: [
                              Row(
                                children: [
                                  Icon(
                                    Icons.desktop_windows_rounded,
                                    size: 16,
                                    color: selected ? c.blue : c.dim,
                                  ),
                                  const SizedBox(width: 5),
                                  Expanded(
                                    child: Text(
                                      m.name,
                                      maxLines: 1,
                                      overflow: TextOverflow.ellipsis,
                                      style: TextStyle(
                                        fontSize: 12.5,
                                        fontWeight: FontWeight.w800,
                                        color: c.text,
                                      ),
                                    ),
                                  ),
                                  if (selected)
                                    Icon(Icons.check_circle_rounded, size: 16, color: c.blue),
                                ],
                              ),
                              const SizedBox(height: 4),
                              Text(
                                m.resolutionLabel,
                                style: TextStyle(fontSize: 11, color: c.dim),
                              ),
                            ],
                          ),
                        ),
                      );
                    },
                  ),
                  const SizedBox(height: 14),
                ],

                // Quality
                Row(
                  children: [
                    Text(
                      '画面清晰度 / 码率上限',
                      style: TextStyle(fontSize: 12, fontWeight: FontWeight.w700, color: c.dim),
                    ),
                    const Spacer(),
                    Text(
                      '目标带宽 ${controller.quality.bandwidthLabel}',
                      style: TextStyle(fontSize: 11, color: c.dim),
                    ),
                  ],
                ),
                const SizedBox(height: 8),
                Row(
                  children: [
                    for (final p in DesktopQualityPreset.values) ...[
                      Expanded(
                        child: _OptionPill(
                          title: p.label,
                          subtitle: p.subLabel,
                          selected: controller.quality == p,
                          onTap: () => controller.setQuality(p),
                        ),
                      ),
                      if (p != DesktopQualityPreset.values.last) const SizedBox(width: 6),
                    ],
                  ],
                ),
                const SizedBox(height: 14),

                // FPS
                Row(
                  children: [
                    Text('目标帧率', style: TextStyle(fontSize: 12, fontWeight: FontWeight.w700, color: c.dim)),
                    const Spacer(),
                    Text(
                      s.measuredFps > 0 ? '当前 ${s.measuredFps} fps' : '静止画面自动省流',
                      style: TextStyle(fontSize: 11, color: c.dim),
                    ),
                  ],
                ),
                const SizedBox(height: 8),
                Row(
                  children: [
                    Expanded(
                      child: _OptionPill(
                        title: '15 fps',
                        subtitle: '办公省电',
                        selected: controller.targetFps <= 15,
                        onTap: () => controller.setTargetFps(15),
                      ),
                    ),
                    const SizedBox(width: 6),
                    Expanded(
                      child: _OptionPill(
                        title: '30 fps',
                        subtitle: '日常均衡',
                        selected: controller.targetFps > 15 && controller.targetFps <= 30,
                        onTap: () => controller.setTargetFps(30),
                      ),
                    ),
                    const SizedBox(width: 6),
                    Expanded(
                      child: _OptionPill(
                        title: '60 fps',
                        subtitle: '丝滑高刷',
                        selected: controller.targetFps > 30,
                        onTap: () => controller.setTargetFps(60),
                      ),
                    ),
                  ],
                ),
                const SizedBox(height: 14),

                // Touch Mode
                Text('操控模式', style: TextStyle(fontSize: 12, fontWeight: FontWeight.w700, color: c.dim)),
                const SizedBox(height: 8),
                Row(
                  children: [
                    Expanded(
                      child: _OptionPill(
                        title: '虚拟鼠标',
                        subtitle: 'UU 同款 · 精准不挡字',
                        selected: controller.touchMode == DesktopTouchMode.virtualMouse,
                        onTap: () => controller.setTouchMode(DesktopTouchMode.virtualMouse),
                      ),
                    ),
                    const SizedBox(width: 6),
                    Expanded(
                      child: _OptionPill(
                        title: '触屏直点',
                        subtitle: '指哪点哪 · 长按右键',
                        selected: controller.touchMode == DesktopTouchMode.direct,
                        onTap: () => controller.setTouchMode(DesktopTouchMode.direct),
                      ),
                    ),
                    const SizedBox(width: 6),
                    Expanded(
                      child: _OptionPill(
                        title: '触控板',
                        subtitle: '相对滑动 · 双指滚轮',
                        selected: controller.touchMode == DesktopTouchMode.trackpad,
                        onTap: () => controller.setTouchMode(DesktopTouchMode.trackpad),
                      ),
                    ),
                  ],
                ),
                const SizedBox(height: 12),

                // Toggles
                _ToggleRow(
                  title: '播放远端电脑声音',
                  subtitle: '低延迟同步传输电脑系统声音，静音时零音频带宽占用',
                  value: controller.audioEnabled,
                  onChanged: controller.setAudioEnabled,
                ),
                const SizedBox(height: 6),
                _ToggleRow(
                  title: '优先 H.265 (HEVC) 编码省流',
                  subtitle: !controller.clientSupportsHevc
                      ? '当前手机未检测到 H.265 硬解，将自动使用 H.264'
                      : controller.hostSupportsHevc
                          ? '电脑支持 H.265 硬编 · 同画质省约 30% 带宽'
                          : '当前电脑未检测到 H.265 硬编，开启后将自动回落 H.264',
                  value: controller.preferHevc,
                  onChanged: controller.setPreferHevc,
                ),
                const SizedBox(height: 6),
                _ToggleRow(
                  title: '手机输入法实时同步上屏',
                  subtitle: '拼音选词或语音说完立刻输入电脑，关闭则编辑后点发送',
                  value: controller.imeLiveMode,
                  onChanged: controller.setImeLiveMode,
                ),
                const SizedBox(height: 6),
                _ToggleRow(
                  title: '显示远端鼠标光标',
                  subtitle: '虚拟鼠标模式下自动隐藏电脑光标（避免双指针飘移），仅在触屏 / 触控板模式生效',
                  value: controller.showCursor,
                  onChanged: controller.setShowCursor,
                ),
                const SizedBox(height: 6),
                _ToggleRow(
                  title: '显示左上角状态信息',
                  subtitle: '横屏时在左上角浮层显示帧率、画质与网络延迟',
                  value: controller.showStatusHud,
                  onChanged: controller.setShowStatusHud,
                ),
                const SizedBox(height: 6),
                _ToggleRow(
                  title: '息屏 / 切后台自动暂停串流',
                  value: controller.pauseOnBackground,
                  onChanged: controller.setPauseOnBackground,
                ),
                const SizedBox(height: 10),

                // Privileged SYSTEM service status + Ctrl+Alt+Del (SAS)
                Container(
                  padding: const EdgeInsets.symmetric(horizontal: 12, vertical: 10),
                  decoration: BoxDecoration(
                    color: c.surfaceSoft,
                    borderRadius: BorderRadius.circular(12),
                    border: Border.all(
                      color: controller.privilegedServiceActive
                          ? c.mint.withValues(alpha: 0.45)
                          : c.border,
                    ),
                  ),
                  child: Row(
                    children: [
                      Icon(
                        Icons.admin_panel_settings_rounded,
                        size: 18,
                        color: controller.privilegedServiceActive ? c.mint : c.dim,
                      ),
                      const SizedBox(width: 9),
                      Expanded(
                        child: Column(
                          crossAxisAlignment: CrossAxisAlignment.start,
                          children: [
                            Text(
                              controller.privilegedServiceActive
                                  ? '系统级远程操控服务 · 已就绪'
                                  : '当前为普通用户权限',
                              style: TextStyle(
                                fontSize: 12.5,
                                fontWeight: FontWeight.w800,
                                color: c.text,
                              ),
                            ),
                            const SizedBox(height: 2),
                            Text(
                              controller.privilegedServiceActive
                                  ? '已支持操控管理员窗口、UAC 弹窗与锁屏界面'
                                  : '可在电脑端 DeskHub 开启系统级服务以支持管理员窗口与锁屏',
                              style: TextStyle(fontSize: 11, color: c.dim),
                            ),
                          ],
                        ),
                      ),
                      const SizedBox(width: 8),
                      OutlinedButton(
                        style: OutlinedButton.styleFrom(
                          padding: const EdgeInsets.symmetric(horizontal: 10, vertical: 6),
                          minimumSize: const Size(0, 32),
                          side: BorderSide(color: c.border),
                          shape: RoundedRectangleBorder(borderRadius: BorderRadius.circular(9)),
                        ),
                        onPressed: () {
                          controller.sendCtrlAltDel();
                          Navigator.pop(context);
                        },
                        child: Text(
                          'Ctrl+Alt+Del',
                          style: TextStyle(
                            fontSize: 11,
                            fontWeight: FontWeight.w700,
                            color: c.text,
                          ),
                        ),
                      ),
                    ],
                  ),
                ),
                const SizedBox(height: 14),

                // Disconnect button
                SizedBox(
                  height: 44,
                  child: FilledButton(
                    style: FilledButton.styleFrom(
                      backgroundColor: c.dangerSoft,
                      foregroundColor: c.danger,
                      shape: RoundedRectangleBorder(
                        borderRadius: BorderRadius.circular(12),
                        side: BorderSide(color: c.danger.withValues(alpha: 0.35)),
                      ),
                    ),
                    onPressed: onDisconnect,
                    child: const Text('结束本次远程桌面', style: TextStyle(fontWeight: FontWeight.w800)),
                  ),
                ),
              ],
            ),
          ),
        );
      },
    );
  }
}

class _OptionPill extends StatelessWidget {
  const _OptionPill({
    required this.title,
    required this.subtitle,
    required this.selected,
    required this.onTap,
  });

  final String title;
  final String subtitle;
  final bool selected;
  final VoidCallback onTap;

  @override
  Widget build(BuildContext context) {
    final c = context.hubColors;
    return InkWell(
      borderRadius: BorderRadius.circular(11),
      onTap: onTap,
      child: Container(
        padding: const EdgeInsets.symmetric(horizontal: 4, vertical: 9),
        decoration: BoxDecoration(
          color: selected ? c.blue : c.surfaceSoft,
          borderRadius: BorderRadius.circular(11),
          border: Border.all(color: selected ? c.blue : c.border),
        ),
        child: Column(
          children: [
            FittedBox(
              fit: BoxFit.scaleDown,
              child: Text(
                title,
                maxLines: 1,
                style: TextStyle(
                  fontSize: 12,
                  fontWeight: FontWeight.w800,
                  color: selected ? Colors.white : c.text,
                ),
              ),
            ),
            const SizedBox(height: 2),
            FittedBox(
              fit: BoxFit.scaleDown,
              child: Text(
                subtitle,
                maxLines: 1,
                style: TextStyle(
                  fontSize: 9.5,
                  color: selected ? Colors.white.withValues(alpha: 0.88) : c.dim,
                ),
              ),
            ),
          ],
        ),
      ),
    );
  }
}

class _ToggleRow extends StatelessWidget {
  const _ToggleRow({
    required this.title,
    this.subtitle,
    required this.value,
    required this.onChanged,
  });

  final String title;
  final String? subtitle;
  final bool value;
  final ValueChanged<bool> onChanged;

  @override
  Widget build(BuildContext context) {
    final c = context.hubColors;
    return Container(
      padding: const EdgeInsets.symmetric(horizontal: 12, vertical: 6),
      decoration: BoxDecoration(
        color: c.surfaceSoft,
        borderRadius: BorderRadius.circular(11),
      ),
      child: Row(
        children: [
          Expanded(
            child: Column(
              crossAxisAlignment: CrossAxisAlignment.start,
              children: [
                Text(title, style: TextStyle(fontSize: 12.5, fontWeight: FontWeight.w700, color: c.text)),
                if (subtitle != null)
                  Text(subtitle!, style: TextStyle(fontSize: 10.5, color: c.dim)),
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
