import 'package:flutter/material.dart';

import '../services/hub_controller.dart';
import '../theme/app_theme.dart';

class TopConnectionBar extends StatelessWidget {
  const TopConnectionBar({
    super.key,
    required this.controller,
    required this.onTapConnection,
    required this.onTapSettings,
  });

  final HubController controller;
  final VoidCallback onTapConnection;
  final VoidCallback onTapSettings;

  @override
  Widget build(BuildContext context) {
    final c = context.hubColors;
    final connected = controller.isConnected;
    final connecting = controller.isConnecting;
    final reconnecting = controller.isAutoReconnecting;
    final host = controller.activeHost;

    final Color dotColor = connected
        ? c.mint
        : (connecting || reconnecting)
            ? c.blue
            : c.amber;
    final Color dotHalo = connected
        ? c.mintSoft
        : (connecting || reconnecting)
            ? c.surfacePill
            : c.amberSoft;

    final String titleText = connected && host != null
        ? (controller.isCloudConnected ? '${host.name} · 云端' : host.name)
        : connecting
            ? (reconnecting && host != null ? '正在重连 ${host.name}...' : '正在连接电脑...')
            : reconnecting && host != null
                ? '正在自动重连 ${host.name}'
                : '未连接电脑 · 点击连接';
    final String subText = connected && host != null
        ? (controller.isCloudConnected
            ? 'CloudHub 云端在线${controller.rttMs > 0 ? ' · ${controller.rttMs}ms' : ''} · 端到端加密'
            : '${host.ip}${controller.rttMs > 0 ? ' · ${controller.rttMs}ms' : ''} · 局域网已加密')
        : (connecting || reconnecting)
            ? (controller.statusMessage ?? '正在持续尝试重连...')
            : '点击扫码或选择 DeskHub';

    return Container(
      padding: const EdgeInsets.fromLTRB(14, 8, 14, 10),
      decoration: BoxDecoration(
        color: c.bg,
        border: Border(bottom: BorderSide(color: c.borderSoft)),
      ),
      child: IntrinsicHeight(
        child: Row(
          crossAxisAlignment: CrossAxisAlignment.stretch,
          children: [
            Expanded(
              child: InkWell(
                borderRadius: BorderRadius.circular(999),
                onTap: onTapConnection,
                child: Container(
                  constraints: const BoxConstraints(minHeight: 44),
                  padding: const EdgeInsets.symmetric(horizontal: 12, vertical: 7),
                  decoration: BoxDecoration(
                    color: c.surface,
                    borderRadius: BorderRadius.circular(999),
                    border: Border.all(
                      color: connected ? c.border : c.amber.withValues(alpha: 0.65),
                    ),
                  ),
                  child: Row(
                    mainAxisSize: MainAxisSize.min,
                    children: [
                      Container(
                        width: 10,
                        height: 10,
                        decoration: BoxDecoration(
                          color: dotColor,
                          shape: BoxShape.circle,
                          boxShadow: [BoxShadow(color: dotHalo, spreadRadius: 3)],
                        ),
                      ),
                      const SizedBox(width: 9),
                      Expanded(
                        child: Column(
                          crossAxisAlignment: CrossAxisAlignment.start,
                          mainAxisSize: MainAxisSize.min,
                          mainAxisAlignment: MainAxisAlignment.center,
                          children: [
                            Text(
                              titleText,
                              maxLines: 1,
                              overflow: TextOverflow.ellipsis,
                              style: TextStyle(
                                fontSize: 13,
                                fontWeight: FontWeight.w700,
                                color: c.text,
                                height: 1.15,
                              ),
                            ),
                            const SizedBox(height: 1),
                            Text(
                              subText,
                              maxLines: 1,
                              overflow: TextOverflow.ellipsis,
                              style: TextStyle(
                                fontSize: 10.5,
                                color: c.dim,
                                height: 1.15,
                              ),
                            ),
                          ],
                        ),
                      ),
                      const SizedBox(width: 4),
                      Icon(Icons.keyboard_arrow_down_rounded, size: 18, color: c.dim),
                    ],
                  ),
                ),
              ),
            ),
            const SizedBox(width: 8),
            _TopIconButton(
              icon: Icons.settings_outlined,
              tooltip: '应用设置与主题',
              onTap: onTapSettings,
            ),
          ],
        ),
      ),
    );
  }
}

class _TopIconButton extends StatelessWidget {
  const _TopIconButton({
    required this.icon,
    required this.tooltip,
    required this.onTap,
  });

  final IconData icon;
  final String tooltip;
  final VoidCallback onTap;

  @override
  Widget build(BuildContext context) {
    final c = context.hubColors;
    return Tooltip(
      message: tooltip,
      child: InkWell(
        borderRadius: BorderRadius.circular(13),
        onTap: onTap,
        child: Container(
          width: 44,
          constraints: const BoxConstraints(minHeight: 44),
          decoration: BoxDecoration(
            color: c.surface,
            borderRadius: BorderRadius.circular(13),
            border: Border.all(color: c.border),
          ),
          alignment: Alignment.center,
          child: Icon(icon, size: 20, color: c.text),
        ),
      ),
    );
  }
}
