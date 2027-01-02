import 'package:flutter/material.dart';

import '../models/hub_models.dart';
import '../models/remote_desktop_models.dart';
import '../services/hub_controller.dart';
import '../services/native_bridge.dart';
import '../theme/app_theme.dart';
import 'remote_desktop_page.dart';

class PcTab extends StatefulWidget {
  const PcTab({
    super.key,
    required this.controller,
    this.onRequireConnect,
  });

  final HubController controller;
  final VoidCallback? onRequireConnect;

  @override
  State<PcTab> createState() => _PcTabState();
}

class _PcTabState extends State<PcTab> {
  int _selectedMonitorIndex = 0;
  bool _switchingDisplayMode = false;

  HubController get controller => widget.controller;

  void _openRemoteDesktop(BuildContext context, {required bool landscape}) {
    final canConnect = controller.isConnected || controller.hasWanRelayConfigured;
    if (!canConnect) {
      widget.onRequireConnect?.call();
      return;
    }
    final endpoint = controller.buildDesktopEndpoint();
    if (endpoint == null) {
      widget.onRequireConnect?.call();
      return;
    }
    final monitors = controller.effectiveMonitors;
    final monIdx = monitors.any((m) => m.index == _selectedMonitorIndex)
        ? _selectedMonitorIndex
        : (monitors.isNotEmpty ? monitors.first.index : 0);
    controller.setRemoteDesktopActive(true);
    Navigator.of(context)
        .push(
          MaterialPageRoute<void>(
            builder: (_) => RemoteDesktopPage(
              endpoint: endpoint,
              initialMonitorIndex: monIdx,
              initialMonitors: monitors,
              initialLandscape: landscape,
            ),
          ),
        )
        .whenComplete(() => controller.setRemoteDesktopActive(false));
  }

  Future<void> _handleMacroTap(BuildContext context, MacroItem m) async {
    NativeBridge.haptic(MicroHaptic.tap);
    if (m.action == 'display_mode') {
      if (_switchingDisplayMode) return;
      setState(() => _switchingDisplayMode = true);
      try {
        await controller.runRemote('display_mode', payload: controller.nextDisplayModeTarget);
      } finally {
        if (mounted) setState(() => _switchingDisplayMode = false);
      }
      return;
    }
    if (m.action == 'sleep' || m.action == 'restart' || m.action == 'shutdown') {
      final c = context.hubColors;
      final isShutdown = m.action == 'shutdown';
      final isRestart = m.action == 'restart';
      final title = isShutdown
          ? '确认关闭电脑？'
          : isRestart
              ? '确认重启电脑？'
              : '确认让电脑进入睡眠？';
      final content = isShutdown
          ? '电脑将立即关机，请确保未保存的文件与工作已保存。'
          : isRestart
              ? '电脑将立即重启，请确保未保存的文件与工作已保存。'
              : '电脑将立即进入低功耗睡眠模式，远控连接会暂时断开。';
      final confirmText = isShutdown
          ? '立即关机'
          : isRestart
              ? '立即重启'
              : '进入睡眠';
      final confirmColor = isShutdown
          ? c.danger
          : isRestart
              ? c.amber
              : c.blue;

      final ok = await showDialog<bool>(
        context: context,
        builder: (ctx) => AlertDialog(
          title: Text(title),
          content: Text(content),
          actions: [
            TextButton(
              onPressed: () => Navigator.of(ctx).pop(false),
              child: const Text('取消'),
            ),
            FilledButton(
              style: FilledButton.styleFrom(backgroundColor: confirmColor),
              onPressed: () => Navigator.of(ctx).pop(true),
              child: Text(confirmText),
            ),
          ],
        ),
      );
      if (ok != true) return;
      NativeBridge.haptic(MicroHaptic.rightClick);
    }
    await controller.runRemote(m.action, payload: m.payload);
  }

  Widget _buildMacroTile(BuildContext context, MacroItem m) {
    final c = context.hubColors;
    final isShutdown = m.action == 'shutdown';
    final isRestart = m.action == 'restart';
    final isSleep = m.action == 'sleep';
    final isDisplayMode = m.action == 'display_mode';
    final isBusy = isDisplayMode && _switchingDisplayMode;
    final label = isDisplayMode ? controller.displayModeActionLabel : m.label;

    final Color bg = isShutdown
        ? c.dangerSoft
        : isRestart
            ? c.amberSoft
            : c.surfaceSoft;
    final Color border = isShutdown
        ? c.danger.withValues(alpha: 0.34)
        : isRestart
            ? c.amber.withValues(alpha: 0.38)
            : c.border;
    final Color fg = isShutdown
        ? c.danger
        : isRestart
            ? c.amber
            : isBusy
                ? c.dim
                : c.text;
    final IconData? icon = isShutdown
        ? Icons.power_settings_new_rounded
        : isRestart
            ? Icons.restart_alt_rounded
            : isSleep
                ? Icons.bedtime_rounded
                : null;

    return InkWell(
      borderRadius: BorderRadius.circular(11),
      onTap: isBusy ? null : () => _handleMacroTap(context, m),
      child: Container(
        decoration: BoxDecoration(
          color: bg,
          borderRadius: BorderRadius.circular(11),
          border: Border.all(color: border),
        ),
        alignment: Alignment.center,
        padding: const EdgeInsets.symmetric(horizontal: 6),
        child: isBusy
            ? Row(
                mainAxisAlignment: MainAxisAlignment.center,
                mainAxisSize: MainAxisSize.min,
                children: [
                  SizedBox(
                    width: 12,
                    height: 12,
                    child: CircularProgressIndicator(strokeWidth: 1.8, color: c.blue),
                  ),
                  const SizedBox(width: 6),
                  Text(
                    '切换中',
                    style: TextStyle(fontSize: 12, fontWeight: FontWeight.w600, color: fg),
                  ),
                ],
              )
            : icon != null
                ? Row(
                    mainAxisAlignment: MainAxisAlignment.center,
                    mainAxisSize: MainAxisSize.min,
                    children: [
                      Icon(icon, size: 15, color: fg),
                      const SizedBox(width: 4),
                      Flexible(
                        child: Text(
                          label,
                          maxLines: 1,
                          overflow: TextOverflow.ellipsis,
                          style: TextStyle(fontSize: 12.5, fontWeight: FontWeight.w700, color: fg),
                        ),
                      ),
                    ],
                  )
                : Text(
                    label,
                    textAlign: TextAlign.center,
                    style: TextStyle(fontSize: 12.5, fontWeight: FontWeight.w700, color: fg),
                  ),
      ),
    );
  }

  Future<void> _showCustomHotkeyDialog(BuildContext context) async {
    final comboCtrl = TextEditingController(text: 'Ctrl+Shift+S');
    final combo = await showDialog<String>(
      context: context,
      builder: (dCtx) => AlertDialog(
        title: const Text('发送自定义快捷键'),
        content: TextField(
          controller: comboCtrl,
          autofocus: true,
          decoration: const InputDecoration(
            labelText: '组合键',
            hintText: '例如 Ctrl+Shift+S、Win+D、Alt+F4',
            border: OutlineInputBorder(),
          ),
        ),
        actions: [
          TextButton(onPressed: () => Navigator.pop(dCtx), child: const Text('取消')),
          FilledButton(
            onPressed: () => Navigator.pop(dCtx, comboCtrl.text.trim()),
            child: const Text('立即触发'),
          ),
        ],
      ),
    );
    if (combo != null && combo.isNotEmpty) {
      await controller.runRemote('hotkey', payload: combo);
    }
  }

  @override
  Widget build(BuildContext context) {
    final c = context.hubColors;
    return AnimatedBuilder(
      animation: Listenable.merge([controller, controller.telemetryTick]),
      builder: (context, _) {
        final t = controller.telemetry;
        final memPct = (t.memory ?? 0).clamp(0.0, 100.0) / 100.0;

        return ListView(
          padding: const EdgeInsets.fromLTRB(14, 12, 14, 24),
          children: [
            // Remote Desktop Hero Entry Card (supports LAN & CloudHub WAN)
            _RemoteDesktopEntryCard(
              connected: controller.isConnected,
              isCloudConnected: controller.isCloudConnected,
              wanConfigured: controller.hasWanRelayConfigured,
              wanOnline: controller.wanHostOnline,
              wanChecking: controller.wanChecking,
              onRefreshWan: () => controller.checkWanHostOnline(),
              allowRemoteControl: controller.allowRemoteControl,
              monitors: controller.effectiveMonitors,
              selectedMonitorIndex: _selectedMonitorIndex,
              onSelectMonitor: (idx) => setState(() => _selectedMonitorIndex = idx),
              onEnterPortrait: () => _openRemoteDesktop(context, landscape: false),
              onEnterLandscape: () => _openRemoteDesktop(context, landscape: true),
            ),
            const SizedBox(height: 12),

            // 2x2 Hardware Telemetry Grid
            Row(
              children: [
                Expanded(
                  child: _TelemetryCard(
                    label: 'CPU',
                    badge: t.cpuTemp != null ? '${t.cpuTemp!.round()}°C' : '—',
                    value: t.cpu != null ? '${t.cpu!.round()}%' : '—',
                    color: c.blue,
                    badgeBg: c.surfacePill,
                    history: controller.cpuHistory,
                  ),
                ),
                const SizedBox(width: 10),
                Expanded(
                  child: _TelemetryCard(
                    label: 'GPU',
                    badge: t.gpuTemp != null ? '${t.gpuTemp!.round()}°C' : '—',
                    value: t.gpu != null ? '${t.gpu!.round()}%' : '—',
                    color: c.mint,
                    badgeBg: c.mintSoft,
                    history: controller.gpuHistory,
                  ),
                ),
              ],
            ),
            const SizedBox(height: 10),
            Row(
              children: [
                Expanded(
                  child: Card(
                    child: Padding(
                      padding: const EdgeInsets.all(12),
                      child: Column(
                        crossAxisAlignment: CrossAxisAlignment.start,
                        children: [
                          Row(
                            children: [
                              Text('内存', style: TextStyle(fontSize: 12, color: c.dim)),
                              const Spacer(),
                              Text(
                                t.totalGiB != null ? '${t.totalGiB!.round()} GB' : '—',
                                style: TextStyle(fontSize: 11, color: c.dim),
                              ),
                            ],
                          ),
                          const SizedBox(height: 4),
                          Text(
                            t.usedGiB != null ? '${t.usedGiB!.toStringAsFixed(1)} GB' : '—',
                            style: TextStyle(fontSize: 20, fontWeight: FontWeight.w800, color: c.text),
                          ),
                          const SizedBox(height: 8),
                          ClipRRect(
                            borderRadius: BorderRadius.circular(999),
                            child: LinearProgressIndicator(
                              value: memPct,
                              minHeight: 6,
                              backgroundColor: c.surfaceSoft,
                              valueColor: AlwaysStoppedAnimation<Color>(c.blue),
                            ),
                          ),
                        ],
                      ),
                    ),
                  ),
                ),
                const SizedBox(width: 10),
                Expanded(
                  child: Card(
                    child: Padding(
                      padding: const EdgeInsets.all(12),
                      child: Column(
                        crossAxisAlignment: CrossAxisAlignment.start,
                        children: [
                          Row(
                            children: [
                              Text(controller.isCloudConnected ? '云端互联' : '局域网',
                                  style: TextStyle(fontSize: 12, color: c.dim)),
                              const Spacer(),
                              Text(
                                controller.isCloudConnected
                                    ? '云在线'
                                    : (controller.isConnected ? '在线' : '离线'),
                                style: TextStyle(
                                  fontSize: 11,
                                  fontWeight: FontWeight.w700,
                                  color: controller.isConnected ? c.mint : c.dim,
                                ),
                              ),
                            ],
                          ),
                          const SizedBox(height: 6),
                          Text(
                            '↓ ${formatBytes((t.down ?? 0).round())}/s',
                            style: TextStyle(fontSize: 15, fontWeight: FontWeight.w800, color: c.text),
                          ),
                          const SizedBox(height: 3),
                          Text(
                            '↑ ${formatBytes((t.up ?? 0).round())}/s',
                            style: TextStyle(fontSize: 12, color: c.dim),
                          ),
                        ],
                      ),
                    ),
                  ),
                ),
              ],
            ),
            const SizedBox(height: 12),

            // Master Volume & Media Control
            Card(
              child: Padding(
                padding: const EdgeInsets.all(14),
                child: Column(
                  crossAxisAlignment: CrossAxisAlignment.start,
                  children: [
                    Row(
                      children: [
                        Text('音量与媒体控制', style: TextStyle(fontSize: 14, fontWeight: FontWeight.w700, color: c.text)),
                        const Spacer(),
                        Text(
                          controller.pcMuted ? '已静音' : '${controller.pcVolume}%',
                          style: TextStyle(
                            fontSize: 13,
                            fontWeight: FontWeight.w800,
                            color: controller.pcMuted ? c.amber : c.blue,
                          ),
                        ),
                      ],
                    ),
                    Slider(
                      value: controller.pcVolume.toDouble(),
                      min: 0,
                      max: 100,
                      activeColor: c.blue,
                      onChanged: controller.isConnected
                          ? (v) => controller.setPcVolume(v.round())
                          : null,
                    ),
                    Row(
                      children: [
                        Expanded(
                          child: Tooltip(
                            message: '上一曲',
                            child: OutlinedButton(
                              style: OutlinedButton.styleFrom(
                                minimumSize: const Size(0, 44),
                                padding: EdgeInsets.zero,
                                side: BorderSide(color: c.border),
                                foregroundColor: c.text,
                                shape: RoundedRectangleBorder(
                                  borderRadius: BorderRadius.circular(11),
                                ),
                              ),
                              onPressed: () => controller.runRemote('media', payload: 'prev'),
                              child: const Icon(Icons.skip_previous_rounded, size: 25),
                            ),
                          ),
                        ),
                        const SizedBox(width: 10),
                        Expanded(
                          flex: 2,
                          child: Tooltip(
                            message: controller.pcMediaPlaying ? '暂停' : '播放',
                            child: FilledButton(
                              style: FilledButton.styleFrom(
                                minimumSize: const Size(0, 44),
                                padding: EdgeInsets.zero,
                                backgroundColor: c.blue,
                                foregroundColor: Colors.white,
                                shape: RoundedRectangleBorder(
                                  borderRadius: BorderRadius.circular(11),
                                ),
                              ),
                              onPressed: () => controller.runRemote('media', payload: 'play_pause'),
                              child: AnimatedSwitcher(
                                duration: const Duration(milliseconds: 160),
                                transitionBuilder: (child, anim) => ScaleTransition(
                                  scale: Tween<double>(begin: 0.82, end: 1.0).animate(anim),
                                  child: FadeTransition(opacity: anim, child: child),
                                ),
                                child: Icon(
                                  controller.pcMediaPlaying
                                      ? Icons.pause_rounded
                                      : Icons.play_arrow_rounded,
                                  key: ValueKey<bool>(controller.pcMediaPlaying),
                                  size: controller.pcMediaPlaying ? 26 : 30,
                                ),
                              ),
                            ),
                          ),
                        ),
                        const SizedBox(width: 10),
                        Expanded(
                          child: Tooltip(
                            message: '下一曲',
                            child: OutlinedButton(
                              style: OutlinedButton.styleFrom(
                                minimumSize: const Size(0, 44),
                                padding: EdgeInsets.zero,
                                side: BorderSide(color: c.border),
                                foregroundColor: c.text,
                                shape: RoundedRectangleBorder(
                                  borderRadius: BorderRadius.circular(11),
                                ),
                              ),
                              onPressed: () => controller.runRemote('media', payload: 'next'),
                              child: const Icon(Icons.skip_next_rounded, size: 25),
                            ),
                          ),
                        ),
                      ],
                    ),
                  ],
                ),
              ),
            ),
            const SizedBox(height: 12),

            // Quick Remote Macro Panel
            Card(
              child: Padding(
                padding: const EdgeInsets.all(14),
                child: Column(
                  crossAxisAlignment: CrossAxisAlignment.start,
                  children: [
                    Row(
                      children: [
                        Text('快捷遥控面板', style: TextStyle(fontSize: 14, fontWeight: FontWeight.w700, color: c.text)),
                        const Spacer(),
                        Text(
                          controller.allowRemoteControl ? '已授权' : '电脑端已禁用',
                          style: TextStyle(fontSize: 11.5, color: controller.allowRemoteControl ? c.dim : c.amber),
                        ),
                      ],
                    ),
                    const SizedBox(height: 10),
                    GridView.count(
                      crossAxisCount: 3,
                      shrinkWrap: true,
                      physics: const NeverScrollableScrollPhysics(),
                      crossAxisSpacing: 8,
                      mainAxisSpacing: 8,
                      childAspectRatio: 1.65,
                      children: [
                        ...controller.macros.take(8).map((m) => _buildMacroTile(context, m)),
                        InkWell(
                          borderRadius: BorderRadius.circular(11),
                          onTap: () {
                            NativeBridge.haptic(MicroHaptic.tap);
                            _showCustomHotkeyDialog(context);
                          },
                          child: Container(
                            decoration: BoxDecoration(
                              color: c.surfacePill,
                              borderRadius: BorderRadius.circular(11),
                              border: Border.all(color: c.blue.withValues(alpha: 0.4)),
                            ),
                            alignment: Alignment.center,
                            child: Text(
                              '+ 自定义键',
                              style: TextStyle(fontSize: 12.5, fontWeight: FontWeight.w700, color: c.blue),
                            ),
                          ),
                        ),
                      ],
                    ),
                  ],
                ),
              ),
            ),
          ],
        );
      },
    );
  }
}

class _RemoteDesktopEntryCard extends StatelessWidget {
  const _RemoteDesktopEntryCard({
    required this.connected,
    required this.isCloudConnected,
    required this.wanConfigured,
    required this.wanOnline,
    required this.wanChecking,
    required this.onRefreshWan,
    required this.allowRemoteControl,
    required this.monitors,
    required this.selectedMonitorIndex,
    required this.onSelectMonitor,
    required this.onEnterPortrait,
    required this.onEnterLandscape,
  });

  final bool connected;
  final bool isCloudConnected;
  final bool wanConfigured;
  final bool wanOnline;
  final bool wanChecking;
  final VoidCallback onRefreshWan;
  final bool allowRemoteControl;
  final List<RemoteMonitorInfo> monitors;
  final int selectedMonitorIndex;
  final ValueChanged<int> onSelectMonitor;
  final VoidCallback onEnterPortrait;
  final VoidCallback onEnterLandscape;

  @override
  Widget build(BuildContext context) {
    final c = context.hubColors;
    final ready = connected || wanOnline;
    final activeIdx = monitors.any((m) => m.index == selectedMonitorIndex)
        ? selectedMonitorIndex
        : (monitors.isNotEmpty ? monitors.first.index : 0);

    return Container(
      decoration: BoxDecoration(
        gradient: LinearGradient(
          begin: Alignment.topLeft,
          end: Alignment.bottomRight,
          colors: [c.surface, c.surfaceSoft],
        ),
        borderRadius: BorderRadius.circular(15),
        border: Border.all(
          color: ready ? c.blue : c.border,
          width: ready ? 1.4 : 1.0,
        ),
      ),
      padding: const EdgeInsets.all(13),
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          Row(
            children: [
              // Mini desktop preview visual
              Container(
                width: 82,
                height: 54,
                decoration: BoxDecoration(
                  gradient: const LinearGradient(
                    begin: Alignment.topLeft,
                    end: Alignment.bottomRight,
                    colors: [Color(0xFF1C1C22), Color(0xFF101014)],
                  ),
                  borderRadius: BorderRadius.circular(9),
                  border: Border.all(color: c.border),
                ),
                child: Stack(
                  children: [
                    Positioned(
                      top: 6,
                      left: 6,
                      child: Container(
                        width: 42,
                        height: 26,
                        decoration: BoxDecoration(
                          color: const Color(0xFF0E0E11).withValues(alpha: 0.92),
                          borderRadius: BorderRadius.circular(3),
                          border: Border.all(color: const Color(0xFF60A5FA).withValues(alpha: 0.42)),
                        ),
                      ),
                    ),
                    Positioned(
                      top: 12,
                      right: 6,
                      child: Container(
                        width: 26,
                        height: 22,
                        decoration: BoxDecoration(
                          color: const Color(0xFFF3F3F5).withValues(alpha: 0.88),
                          borderRadius: BorderRadius.circular(3),
                        ),
                      ),
                    ),
                    Positioned(
                      top: 3,
                      left: 4,
                      child: Container(
                        padding: const EdgeInsets.symmetric(horizontal: 4, vertical: 1),
                        decoration: BoxDecoration(
                          color: Colors.black.withValues(alpha: 0.65),
                          borderRadius: BorderRadius.circular(4),
                        ),
                        child: Text(
                          connected && !isCloudConnected
                              ? '● 局域网'
                              : (isCloudConnected || wanOnline)
                                  ? '● 云在线'
                                  : '离线',
                          style: TextStyle(
                            fontSize: 8,
                            fontWeight: FontWeight.w800,
                            color: ready ? const Color(0xFF34D399) : const Color(0xFF909098),
                          ),
                        ),
                      ),
                    ),
                  ],
                ),
              ),
              const SizedBox(width: 11),
              Expanded(
                child: Column(
                  crossAxisAlignment: CrossAxisAlignment.start,
                  children: [
                    Row(
                      children: [
                        Text(
                          '远程桌面',
                          style: TextStyle(fontSize: 15, fontWeight: FontWeight.w800, color: c.text),
                        ),
                        const Spacer(),
                        if (!connected && wanConfigured)
                          GestureDetector(
                            onTap: wanChecking ? null : onRefreshWan,
                            child: Padding(
                              padding: const EdgeInsets.only(right: 6),
                              child: Icon(
                                Icons.refresh_rounded,
                                size: 15,
                                color: wanChecking ? c.blue : c.dim,
                              ),
                            ),
                          ),
                        Container(
                          padding: const EdgeInsets.symmetric(horizontal: 7, vertical: 2),
                          decoration: BoxDecoration(
                            color: ready ? c.mintSoft : c.surfacePill,
                            borderRadius: BorderRadius.circular(999),
                          ),
                          child: Text(
                            connected && !isCloudConnected
                                ? (allowRemoteControl ? 'LAN 硬编' : '仅观看')
                                : (isCloudConnected || wanOnline)
                                    ? '公网 P2P/中继'
                                    : wanConfigured
                                        ? (wanChecking ? '检测云端…' : '云端离线')
                                        : '未连接',
                            style: TextStyle(
                              fontSize: 10,
                              fontWeight: FontWeight.w700,
                              color: ready ? c.mint : c.dim,
                            ),
                          ),
                        ),
                      ],
                    ),
                    const SizedBox(height: 2),
                    Text(
                      connected && !isCloudConnected
                          ? (monitors.isNotEmpty
                              ? '发现 ${monitors.length} 块显示器 · 支持手机输入法与 PC 键盘'
                              : '局域网低延迟画面串流与键鼠遥控')
                          : (isCloudConnected || wanOnline)
                              ? '已通过 CloudHub 在线连接 · 优先 UDP P2P 打洞直连'
                              : wanConfigured
                                  ? '已配置 CloudHub 云端中继 · 点击可直接尝试跨网远程连接'
                                  : '连接 DeskHub 后即可在手机上远程查看和控制电脑',
                      maxLines: 1,
                      overflow: TextOverflow.ellipsis,
                      style: TextStyle(fontSize: 11, color: c.dim),
                    ),
                    if (monitors.isNotEmpty) ...[
                      const SizedBox(height: 6),
                      SingleChildScrollView(
                        scrollDirection: Axis.horizontal,
                        child: Row(
                          children: [
                            for (final m in monitors)
                              Padding(
                                padding: const EdgeInsets.only(right: 6),
                                child: GestureDetector(
                                  onTap: () => onSelectMonitor(m.index),
                                  child: Container(
                                    padding: const EdgeInsets.symmetric(horizontal: 8, vertical: 2.5),
                                    decoration: BoxDecoration(
                                      color: m.index == activeIdx ? c.surfacePill : c.surface,
                                      borderRadius: BorderRadius.circular(999),
                                      border: Border.all(
                                        color: m.index == activeIdx ? c.blue : c.border,
                                      ),
                                    ),
                                    child: Text(
                                      m.shortTag,
                                      style: TextStyle(
                                        fontSize: 10.5,
                                        fontWeight: FontWeight.w700,
                                        color: m.index == activeIdx ? c.blue : c.dim,
                                      ),
                                    ),
                                  ),
                                ),
                              ),
                          ],
                        ),
                      ),
                    ],
                  ],
                ),
              ),
            ],
          ),
          const SizedBox(height: 11),
          Row(
            children: [
              Expanded(
                child: FilledButton.icon(
                  style: FilledButton.styleFrom(
                    minimumSize: const Size(0, 40),
                    backgroundColor: c.blue,
                    foregroundColor: Colors.white,
                    shape: RoundedRectangleBorder(borderRadius: BorderRadius.circular(11)),
                  ),
                  onPressed: onEnterPortrait,
                  icon: const Icon(Icons.desktop_windows_rounded, size: 18),
                  label: Text(
                    ready ? '进入远程桌面' : '连接电脑并进入',
                    style: const TextStyle(fontSize: 13, fontWeight: FontWeight.w700),
                  ),
                ),
              ),
              const SizedBox(width: 8),
              OutlinedButton.icon(
                style: OutlinedButton.styleFrom(
                  minimumSize: const Size(0, 40),
                  padding: const EdgeInsets.symmetric(horizontal: 12),
                  side: BorderSide(color: c.border),
                  foregroundColor: c.text,
                  shape: RoundedRectangleBorder(borderRadius: BorderRadius.circular(11)),
                ),
                onPressed: onEnterLandscape,
                icon: const Icon(Icons.screen_rotation_rounded, size: 16),
                label: const Text('横屏直进', style: TextStyle(fontSize: 12, fontWeight: FontWeight.w700)),
              ),
            ],
          ),
        ],
      ),
    );
  }
}

class _TelemetryCard extends StatelessWidget {
  const _TelemetryCard({
    required this.label,
    required this.badge,
    required this.value,
    required this.color,
    required this.badgeBg,
    required this.history,
  });

  final String label;
  final String badge;
  final String value;
  final Color color;
  final Color badgeBg;
  final List<double> history;

  @override
  Widget build(BuildContext context) {
    final c = context.hubColors;
    return Card(
      child: Padding(
        padding: const EdgeInsets.all(12),
        child: Column(
          crossAxisAlignment: CrossAxisAlignment.start,
          children: [
            Row(
              children: [
                Text(label, style: TextStyle(fontSize: 12, color: c.dim)),
                const Spacer(),
                Container(
                  padding: const EdgeInsets.symmetric(horizontal: 7, vertical: 2),
                  decoration: BoxDecoration(color: badgeBg, borderRadius: BorderRadius.circular(999)),
                  child: Text(badge, style: TextStyle(fontSize: 10.5, fontWeight: FontWeight.w700, color: color)),
                ),
              ],
            ),
            const SizedBox(height: 4),
            Text(value, style: TextStyle(fontSize: 22, fontWeight: FontWeight.w800, color: c.text, height: 1.1)),
            const SizedBox(height: 8),
            SizedBox(
              height: 24,
              width: double.infinity,
              child: CustomPaint(
                painter: _SparklinePainter(points: history, color: color),
              ),
            ),
          ],
        ),
      ),
    );
  }
}

class _SparklinePainter extends CustomPainter {
  _SparklinePainter({required this.points, required this.color});
  final List<double> points;
  final Color color;

  @override
  void paint(Canvas canvas, Size size) {
    final paint = Paint()
      ..color = color
      ..strokeWidth = 2.0
      ..style = PaintingStyle.stroke
      ..strokeCap = StrokeCap.round;

    if (points.length < 2) {
      final y = size.height * 0.7;
      canvas.drawLine(Offset(0, y), Offset(size.width, y), paint..color = color.withValues(alpha: 0.35));
      return;
    }

    final path = Path();
    for (int i = 0; i < points.length; i++) {
      final x = size.width * (i / (points.length - 1));
      final norm = (points[i].clamp(0.0, 100.0)) / 100.0;
      final y = size.height - norm * (size.height - 4) - 2;
      if (i == 0) {
        path.moveTo(x, y);
      } else {
        path.lineTo(x, y);
      }
    }
    canvas.drawPath(path, paint);
  }

  @override
  bool shouldRepaint(covariant _SparklinePainter oldDelegate) => true;
}
