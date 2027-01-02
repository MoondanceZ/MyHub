import 'package:flutter/material.dart';
import 'package:flutter/services.dart';

import '../models/hub_models.dart';
import '../services/hub_controller.dart';
import '../theme/app_theme.dart';
import 'app_toast.dart';
import 'qr_scanner_page.dart';

const String _kDefaultCloudHubUrl = String.fromEnvironment(
  'DEFAULT_CLOUDHUB_URL',
  defaultValue: '',
);

Future<void> showConnectionSheet(BuildContext context, HubController controller) {
  final knownIps = controller.pairedHosts.map((h) => h.ip).where((ip) => ip.isNotEmpty);
  controller.discovery.setKnownHostIps(knownIps);
  controller.setDiscoveryBoost(true);
  controller.discovery.sendProbe(extraIps: knownIps);
  controller.refreshCloudOnlineHosts();
  return showModalBottomSheet<void>(
    context: context,
    isScrollControlled: true,
    backgroundColor: Colors.transparent,
    builder: (ctx) => _ConnectionSheet(controller: controller),
  ).whenComplete(() => controller.setDiscoveryBoost(false));
}

class _ConnectionSheet extends StatelessWidget {
  const _ConnectionSheet({required this.controller});
  final HubController controller;

  Future<void> _scanAndConnect(BuildContext context) async {
    final raw = await Navigator.of(context).push<String>(
      MaterialPageRoute(
        builder: (_) => const QrScannerPage(
          title: '扫一扫连接电脑',
          hint: '对准 DeskHub「设备管理 → 手机设备」中的二维码',
        ),
      ),
    );
    if (raw == null || !context.mounted) return;
    final err = await controller.pairWithQr(raw);
    if (!context.mounted) return;
    if (err != null) {
      AppToast.show(err, kind: AppToastKind.error, fallbackContext: context);
    } else {
      Navigator.of(context).pop();
    }
  }

  Future<void> _promptPinAndPair(
    BuildContext context, {
    required String name,
    required String ip,
    int port = 8765,
  }) async {
    final pinCtrl = TextEditingController();
    final pin = await showDialog<String>(
      context: context,
      builder: (dCtx) => AlertDialog(
        insetPadding: const EdgeInsets.symmetric(horizontal: 18, vertical: 24),
        title: Text('配对 $name'),
        content: SizedBox(
          width: double.maxFinite,
          child: Column(
            mainAxisSize: MainAxisSize.min,
            crossAxisAlignment: CrossAxisAlignment.start,
            children: [
              Text('请输入电脑 DeskHub「设备管理 → 手机设备」中显示的 6 位 PIN 码（$ip）：', style: const TextStyle(fontSize: 13)),
              const SizedBox(height: 12),
              TextField(
                controller: pinCtrl,
                keyboardType: TextInputType.number,
                maxLength: 6,
                autofocus: true,
                decoration: const InputDecoration(
                  hintText: '6 位数字 PIN',
                  border: OutlineInputBorder(),
                ),
              ),
            ],
          ),
        ),
        actions: [
          TextButton(onPressed: () => Navigator.pop(dCtx), child: const Text('取消')),
          FilledButton(
            onPressed: () => Navigator.pop(dCtx, pinCtrl.text.trim()),
            child: const Text('确认配对'),
          ),
        ],
      ),
    );
    if (pin == null || pin.isEmpty || !context.mounted) return;
    final err = await controller.pairWithPin(
      ip: ip,
      port: port,
      pin: pin,
    );
    if (!context.mounted) return;
    if (err != null) {
      AppToast.show(err, kind: AppToastKind.error, fallbackContext: context);
    } else {
      Navigator.of(context).pop();
    }
  }

  Future<void> _showRelayConfigDialog(BuildContext context, PairedHost host) async {
    bool enabled = host.relayEnabled;
    final urlCtrl = TextEditingController(
      text: host.relayUrl.isNotEmpty ? host.relayUrl : _kDefaultCloudHubUrl,
    );
    final tokCtrl = TextEditingController(text: host.relayToken);
    final udpCtrl = TextEditingController(text: '${host.relayUdpPort > 0 ? host.relayUdpPort : 8096}');
    final saved = await showDialog<bool>(
      context: context,
      builder: (dCtx) => StatefulBuilder(
        builder: (dCtx, setLocal) => AlertDialog(
          insetPadding: const EdgeInsets.symmetric(horizontal: 18, vertical: 24),
          title: Text('CloudHub 云端互联 · ${host.name}'),
          content: SizedBox(
            width: double.maxFinite,
            child: SingleChildScrollView(
              child: Column(
                mainAxisSize: MainAxisSize.min,
                children: [
                  SwitchListTile(
                    contentPadding: EdgeInsets.zero,
                    title: const Text('启用 CloudHub 云端互联', style: TextStyle(fontSize: 14)),
                    subtitle: const Text('离开局域网自动切换云端观察与远控，桌面优先 P2P 打洞', style: TextStyle(fontSize: 11.5)),
                    value: enabled,
                    onChanged: (v) => setLocal(() => enabled = v),
                  ),
                  const SizedBox(height: 6),
                  TextField(
                    controller: urlCtrl,
                    decoration: const InputDecoration(
                      labelText: 'CloudHub 地址',
                      hintText: 'https://cloudhub.example.com:8095',
                      border: OutlineInputBorder(),
                    ),
                  ),
                  const SizedBox(height: 12),
                  TextField(
                    controller: tokCtrl,
                    decoration: const InputDecoration(
                      labelText: 'CloudHub 设备 Token',
                      hintText: 'ch_... 或 vh_...',
                      border: OutlineInputBorder(),
                    ),
                  ),
                  const SizedBox(height: 12),
                  TextField(
                    controller: udpCtrl,
                    keyboardType: TextInputType.number,
                    decoration: const InputDecoration(
                      labelText: '内置 STUN UDP 端口',
                      hintText: '8096',
                      border: OutlineInputBorder(),
                    ),
                  ),
                ],
              ),
            ),
          ),
          actions: [
            TextButton(onPressed: () => Navigator.pop(dCtx, false), child: const Text('取消')),
            FilledButton(
              onPressed: () => Navigator.pop(dCtx, true),
              child: const Text('保存并检测'),
            ),
          ],
        ),
      ),
    );
    if (saved != true || !context.mounted) return;
    await controller.updateHostRelayConfig(
      host.hostId,
      enabled: enabled,
      url: urlCtrl.text.trim(),
      token: tokCtrl.text.trim(),
      udpPort: int.tryParse(udpCtrl.text.trim()) ?? 8096,
    );
  }

  Future<void> _showCloudPairDialog(BuildContext context, {String? preselectHostId}) async {
    final existingWithRelay = controller.pairedHosts.where((h) => h.hasWanRelay).firstOrNull;
    final initUrl = controller.savedCloudUrl.isNotEmpty
        ? controller.savedCloudUrl
        : (existingWithRelay?.relayUrl.isNotEmpty == true
            ? existingWithRelay!.relayUrl
            : _kDefaultCloudHubUrl);
    final initTok = controller.savedCloudToken.isNotEmpty
        ? controller.savedCloudToken
        : (existingWithRelay?.relayToken ?? '');
    final urlCtrl = TextEditingController(text: initUrl);
    final tokCtrl = TextEditingController(text: initTok);
    final matchCtrl = TextEditingController();
    final hostIdCtrl = TextEditingController(text: preselectHostId ?? '');
    final pinCtrl = TextEditingController();

    bool pairing = false;
    String? statusMsg;
    bool statusIsOk = false;

    await showDialog<void>(
      context: context,
      builder: (dCtx) => StatefulBuilder(
        builder: (dCtx, setLocal) {
          final c = dCtx.hubColors;

          bool applyMatchCode(String raw, {bool showHint = false}) {
            final parsed = HubController.parseRemoteMatchCode(raw);
            if (parsed == null) return false;
            hostIdCtrl.text = parsed.$1;
            pinCtrl.text = parsed.$2;
            matchCtrl.text = '${parsed.$1}-${parsed.$2}';
            if (showHint) {
              statusIsOk = true;
              statusMsg = '已识别设备代码与 6 位 PIN，点击下方按钮即可配对';
            }
            return true;
          }

          Future<void> pasteMatchCode() async {
            final data = await Clipboard.getData(Clipboard.kTextPlain);
            final text = data?.text?.trim() ?? '';
            if (!dCtx.mounted) return;
            if (text.isEmpty) {
              setLocal(() {
                statusIsOk = false;
                statusMsg = '剪贴板暂无文本内容';
              });
              return;
            }
            setLocal(() {
              if (!applyMatchCode(text, showHint: true)) {
                matchCtrl.text = text;
                statusIsOk = false;
                statusMsg = '未识别为「设备代码-6位PIN」格式，请核对后手动输入';
              }
            });
          }

          Future<void> submitPair() async {
            if (hostIdCtrl.text.trim().isEmpty && matchCtrl.text.trim().isNotEmpty) {
              applyMatchCode(matchCtrl.text);
            } else {
              final inlineParsed = HubController.parseRemoteMatchCode(hostIdCtrl.text);
              if (inlineParsed != null) {
                hostIdCtrl.text = inlineParsed.$1;
                if (pinCtrl.text.trim().isEmpty) pinCtrl.text = inlineParsed.$2;
              }
            }
            setLocal(() {
              pairing = true;
              statusMsg = null;
            });
            final err = await controller.pairViaCloud(
              relayUrl: urlCtrl.text.trim(),
              relayToken: tokCtrl.text.trim(),
              hostId: hostIdCtrl.text.trim(),
              pin: pinCtrl.text.trim(),
            );
            if (!dCtx.mounted) return;
            if (err != null) {
              setLocal(() {
                pairing = false;
                statusIsOk = false;
                statusMsg = err;
              });
            } else {
              Navigator.of(dCtx).pop();
              if (context.mounted) Navigator.of(context).pop();
            }
          }

          return AlertDialog(
            insetPadding: const EdgeInsets.symmetric(horizontal: 18, vertical: 24),
            title: const Text('远程匹配码配对'),
            content: SizedBox(
              width: double.maxFinite,
              child: SingleChildScrollView(
                child: Column(
                  mainAxisSize: MainAxisSize.min,
                  crossAxisAlignment: CrossAxisAlignment.stretch,
                  children: [
                    Text(
                      '远程电脑不自动枚举暴露。请在目标电脑 DeskHub「远程电脑」顶部或「设备管理」复制远程匹配码后粘贴配对。',
                      style: TextStyle(fontSize: 12, color: c.dim),
                    ),
                    const SizedBox(height: 12),
                    TextField(
                      controller: urlCtrl,
                      decoration: const InputDecoration(
                        labelText: 'CloudHub 地址',
                        hintText: 'https://cloudhub.example.com:8095',
                        border: OutlineInputBorder(),
                      ),
                    ),
                    const SizedBox(height: 10),
                    TextField(
                      controller: tokCtrl,
                      decoration: const InputDecoration(
                        labelText: 'CloudHub 设备 Token',
                        hintText: 'ch_... 或 vh_...',
                        border: OutlineInputBorder(),
                      ),
                    ),
                    const SizedBox(height: 10),
                    Row(
                      crossAxisAlignment: CrossAxisAlignment.center,
                      children: [
                        Expanded(
                          child: TextField(
                            controller: matchCtrl,
                            onChanged: (v) => setLocal(() {
                              applyMatchCode(v, showHint: true);
                            }),
                            decoration: const InputDecoration(
                              labelText: '快捷粘贴远程匹配码',
                              hintText: '设备代码-6位PIN',
                              border: OutlineInputBorder(),
                            ),
                          ),
                        ),
                        const SizedBox(width: 8),
                        FilledButton.tonal(
                          onPressed: pairing ? null : pasteMatchCode,
                          child: const Text('粘贴'),
                        ),
                      ],
                    ),
                    const SizedBox(height: 10),
                    TextField(
                      controller: hostIdCtrl,
                      onChanged: (v) {
                        if (HubController.parseRemoteMatchCode(v) != null) {
                          setLocal(() => applyMatchCode(v, showHint: true));
                        }
                      },
                      decoration: const InputDecoration(
                        labelText: '目标设备代码（Host ID）',
                        hintText: '例如 a3f91c2b8e047d51',
                        border: OutlineInputBorder(),
                      ),
                    ),
                    const SizedBox(height: 10),
                    TextField(
                      controller: pinCtrl,
                      keyboardType: TextInputType.number,
                      maxLength: 6,
                      decoration: const InputDecoration(
                        labelText: 'DeskHub 6 位 PIN 码',
                        hintText: '输入目标电脑显示的 6 位配对码',
                        border: OutlineInputBorder(),
                      ),
                    ),
                    if (statusMsg != null) ...[
                      const SizedBox(height: 4),
                      Text(
                        statusMsg!,
                        style: TextStyle(
                          fontSize: 12,
                          color: statusIsOk ? c.mint : c.amber,
                        ),
                      ),
                    ],
                  ],
                ),
              ),
            ),
            actions: [
              TextButton(
                onPressed: pairing ? null : () => Navigator.pop(dCtx),
                child: const Text('取消'),
              ),
              FilledButton(
                onPressed: pairing ? null : submitPair,
                child: Text(pairing ? '配对中…' : '配对并连接'),
              ),
            ],
          );
        },
      ),
    );
  }

  Future<void> _showManualConnectDialog(BuildContext context) async {
    final ipCtrl = TextEditingController(text: controller.activeHost?.ip ?? '');
    final portCtrl = TextEditingController(text: '${controller.activeHost?.port ?? 8765}');
    final pinCtrl = TextEditingController();
    final ok = await showDialog<bool>(
      context: context,
      builder: (dCtx) => AlertDialog(
        insetPadding: const EdgeInsets.symmetric(horizontal: 18, vertical: 24),
        title: const Text('手动连接 DeskHub'),
        content: SizedBox(
          width: double.maxFinite,
          child: SingleChildScrollView(
            child: Column(
              mainAxisSize: MainAxisSize.min,
              children: [
                Row(
                  crossAxisAlignment: CrossAxisAlignment.start,
                  children: [
                    Expanded(
                      flex: 3,
                      child: TextField(
                        controller: ipCtrl,
                        decoration: const InputDecoration(
                          labelText: '电脑局域网 IP',
                          hintText: '192.168.1.100',
                          border: OutlineInputBorder(),
                        ),
                      ),
                    ),
                    const SizedBox(width: 10),
                    Expanded(
                      flex: 2,
                      child: TextField(
                        controller: portCtrl,
                        keyboardType: TextInputType.number,
                        decoration: const InputDecoration(
                          labelText: '端口',
                          hintText: '8765',
                          border: OutlineInputBorder(),
                        ),
                      ),
                    ),
                  ],
                ),
                const SizedBox(height: 12),
                TextField(
                  controller: pinCtrl,
                  keyboardType: TextInputType.number,
                  maxLength: 6,
                  decoration: const InputDecoration(
                    labelText: 'DeskHub 6 位 PIN 码',
                    hintText: '在电脑端「声音桥接」中查看',
                    border: OutlineInputBorder(),
                  ),
                ),
              ],
            ),
          ),
        ),
        actions: [
          TextButton(onPressed: () => Navigator.pop(dCtx, false), child: const Text('取消')),
          FilledButton(onPressed: () => Navigator.pop(dCtx, true), child: const Text('连接')),
        ],
      ),
    );
    if (ok != true || !context.mounted) return;
    final err = await controller.pairWithPin(
      ip: ipCtrl.text.trim(),
      port: int.tryParse(portCtrl.text.trim()) ?? 8765,
      pin: pinCtrl.text.trim(),
    );
    if (!context.mounted) return;
    if (err != null) {
      AppToast.show(err, kind: AppToastKind.error, fallbackContext: context);
    } else {
      Navigator.of(context).pop();
    }
  }

  @override
  Widget build(BuildContext context) {
    final c = context.hubColors;
    return AnimatedBuilder(
      animation: controller,
      builder: (context, _) {
        final discovered = controller.discovered;
        final paired = controller.pairedHosts;
        final active = controller.activeHost;
        final cloudHosts = controller.cloudOnlineHosts;
        final discoveredByHostId = {
          for (final d in discovered) d.hostId: d,
        };
        final cloudByHostId = {
          for (final ch in cloudHosts)
            if ((ch['hostId']?.toString() ?? '').isNotEmpty) ch['hostId'].toString(): ch,
        };
        final unpairedDiscovered = discovered
            .where((d) => controller.findPairedByHostId(d.hostId) == null)
            .toList();
        return Container(
          constraints: BoxConstraints(
            maxHeight: MediaQuery.of(context).size.height * 0.86,
          ),
          decoration: BoxDecoration(
            color: c.surface,
            borderRadius: const BorderRadius.vertical(top: Radius.circular(22)),
            border: Border(top: BorderSide(color: c.border)),
          ),
          padding: EdgeInsets.fromLTRB(
            16,
            10,
            16,
            16 + MediaQuery.of(context).viewInsets.bottom,
          ),
          child: SafeArea(
            top: false,
            child: SingleChildScrollView(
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
                        '连接电脑 · 局域网与云端',
                        style: TextStyle(fontSize: 16, fontWeight: FontWeight.w700, color: c.text),
                      ),
                      const Spacer(),
                      TextButton.icon(
                        onPressed: () {
                          final knownIps = controller.pairedHosts.map((h) => h.ip).where((ip) => ip.isNotEmpty);
                          controller.discovery.setKnownHostIps(knownIps);
                          controller.discovery.sendProbe(extraIps: knownIps);
                          controller.refreshCloudOnlineHosts();
                        },
                        icon: const Icon(Icons.refresh_rounded, size: 17),
                        label: const Text('刷新'),
                      ),
                    ],
                  ),
                  Text(
                    '支持局域网直连或随时通过 CloudHub 云端连接（在 Wi-Fi 下也可手动切云端）。',
                    style: TextStyle(fontSize: 12, color: c.dim),
                  ),
                  const SizedBox(height: 12),

                  // Primary Scan + Cloud Pair + Manual IP Actions
                  FilledButton.icon(
                    style: FilledButton.styleFrom(
                      backgroundColor: c.blue,
                      foregroundColor: Colors.white,
                      padding: const EdgeInsets.symmetric(vertical: 12),
                      shape: RoundedRectangleBorder(borderRadius: BorderRadius.circular(12)),
                    ),
                    onPressed: () => _scanAndConnect(context),
                    icon: const Icon(Icons.qr_code_scanner_rounded, size: 20),
                    label: const Text('扫一扫连接电脑', style: TextStyle(fontWeight: FontWeight.w700)),
                  ),
                  const SizedBox(height: 8),
                  Row(
                    children: [
                      Expanded(
                        child: OutlinedButton.icon(
                          style: OutlinedButton.styleFrom(
                            foregroundColor: c.blue,
                            side: BorderSide(color: c.blue.withValues(alpha: 0.45)),
                            padding: const EdgeInsets.symmetric(vertical: 11),
                            shape: RoundedRectangleBorder(borderRadius: BorderRadius.circular(12)),
                          ),
                          onPressed: () => _showCloudPairDialog(context),
                          icon: const Icon(Icons.cloud_outlined, size: 18),
                          label: const Text('远程匹配码', style: TextStyle(fontWeight: FontWeight.w700)),
                        ),
                      ),
                      const SizedBox(width: 10),
                      Expanded(
                        child: OutlinedButton.icon(
                          style: OutlinedButton.styleFrom(
                            foregroundColor: c.text,
                            side: BorderSide(color: c.border),
                            padding: const EdgeInsets.symmetric(vertical: 11),
                            shape: RoundedRectangleBorder(borderRadius: BorderRadius.circular(12)),
                          ),
                          onPressed: () => _showManualConnectDialog(context),
                          icon: const Icon(Icons.lan_outlined, size: 18),
                          label: const Text('手动 IP'),
                        ),
                      ),
                    ],
                  ),
                  const SizedBox(height: 14),

                  // 1. Trusted Paired Hosts (single unified card per PC with both LAN & CloudHub paths — zero duplicates!)
                  if (paired.isNotEmpty) ...[
                    Row(
                      children: [
                        Text('已配对电脑 (${paired.length})',
                            style: TextStyle(fontSize: 12, fontWeight: FontWeight.w700, color: c.dim)),
                        if (controller.cloudHostsLoading) ...[
                          const SizedBox(width: 8),
                          const SizedBox(
                            width: 12,
                            height: 12,
                            child: CircularProgressIndicator(strokeWidth: 1.8),
                          ),
                        ],
                      ],
                    ),
                    const SizedBox(height: 6),
                    ...paired.map((h) {
                      final isCurrent = controller.isConnected && active?.hostId == h.hostId;
                      final isCurrentCloud = isCurrent && controller.isCloudConnected;
                      final isCurrentLan = isCurrent && controller.isLanConnected;
                      final lanHit = discoveredByHostId[h.hostId];
                      final cloudHit = cloudByHostId[h.hostId];
                      final canLan = lanHit != null || h.ip.isNotEmpty;
                      final canCloud = cloudHit != null || h.hasWanRelay;
                      final lanIpLabel = lanHit != null ? '${lanHit.ip}:${lanHit.port}' : '${h.ip}:${h.port}';
                      final verTag = (lanHit != null && lanHit.version.isNotEmpty)
                          ? ' · v${lanHit.version}'
                          : '';
                      final cloudMons = (cloudHit?['monitors'] is List) ? (cloudHit!['monitors'] as List).length : 0;

                      Widget statusChip(IconData icon, String label, {required bool activeChip, required bool online}) {
                        final fg = activeChip ? c.mint : (online ? c.blue : c.dim);
                        final bg = activeChip
                            ? c.mintSoft
                            : (online ? c.blue.withValues(alpha: 0.1) : c.surface);
                        return Container(
                          padding: const EdgeInsets.symmetric(horizontal: 8, vertical: 3),
                          decoration: BoxDecoration(
                            color: bg,
                            borderRadius: BorderRadius.circular(999),
                            border: Border.all(
                              color: activeChip
                                  ? c.mint.withValues(alpha: 0.35)
                                  : (online ? c.blue.withValues(alpha: 0.25) : c.border),
                            ),
                          ),
                          child: Row(
                            mainAxisSize: MainAxisSize.min,
                            children: [
                              Icon(icon, size: 13, color: fg),
                              const SizedBox(width: 4),
                              Text(
                                label,
                                style: TextStyle(fontSize: 11, fontWeight: FontWeight.w600, color: fg),
                              ),
                            ],
                          ),
                        );
                      }

                      return Container(
                        margin: const EdgeInsets.only(bottom: 10),
                        padding: const EdgeInsets.fromLTRB(12, 10, 8, 10),
                        decoration: BoxDecoration(
                          color: isCurrent ? c.surfacePill : c.surfaceSoft,
                          borderRadius: BorderRadius.circular(14),
                          border: Border.all(color: isCurrent ? c.blue : c.border),
                        ),
                        child: Column(
                          crossAxisAlignment: CrossAxisAlignment.stretch,
                          children: [
                            Row(
                              children: [
                                Icon(
                                  isCurrentCloud
                                      ? Icons.cloud_done_rounded
                                      : isCurrentLan
                                          ? Icons.lan_rounded
                                          : Icons.computer_rounded,
                                  size: 21,
                                  color: isCurrent ? c.mint : ((lanHit != null || cloudHit != null) ? c.blue : c.dim),
                                ),
                                const SizedBox(width: 8),
                                Expanded(
                                  child: Text(
                                    h.name,
                                    style: TextStyle(fontSize: 14, fontWeight: FontWeight.w700, color: c.text),
                                    overflow: TextOverflow.ellipsis,
                                  ),
                                ),
                                IconButton(
                                  tooltip: '配置 CloudHub 参数',
                                  visualDensity: VisualDensity.compact,
                                  icon: Icon(
                                    h.hasWanRelay ? Icons.cloud_done_rounded : Icons.cloud_outlined,
                                    size: 18,
                                    color: h.hasWanRelay ? c.mint : c.dim,
                                  ),
                                  onPressed: () => _showRelayConfigDialog(context, h),
                                ),
                                IconButton(
                                  tooltip: '移除设备',
                                  visualDensity: VisualDensity.compact,
                                  icon: Icon(Icons.delete_outline_rounded, size: 18, color: c.dim),
                                  onPressed: () => controller.removePairedHost(h.hostId),
                                ),
                              ],
                            ),
                            const SizedBox(height: 4),
                            Wrap(
                              spacing: 6,
                              runSpacing: 6,
                              children: [
                                if (canLan)
                                  statusChip(
                                    Icons.wifi_rounded,
                                    isCurrentLan
                                        ? '局域网已连 · $lanIpLabel$verTag'
                                        : lanHit != null
                                            ? '局域网在线 · $lanIpLabel$verTag'
                                            : '局域网 · $lanIpLabel',
                                    activeChip: isCurrentLan,
                                    online: lanHit != null,
                                  ),
                                if (canCloud)
                                  statusChip(
                                    Icons.cloud_outlined,
                                    isCurrentCloud
                                        ? 'CloudHub 已连 · E2EE'
                                        : cloudHit != null
                                            ? 'CloudHub 在线${cloudMons > 0 ? ' · $cloudMons屏' : ''}'
                                            : 'CloudHub 已配置',
                                    activeChip: isCurrentCloud,
                                    online: cloudHit != null,
                                  ),
                              ],
                            ),
                            const SizedBox(height: 10),
                            Row(
                              children: [
                                if (canLan)
                                  Expanded(
                                    child: isCurrentLan
                                        ? OutlinedButton.icon(
                                            style: OutlinedButton.styleFrom(
                                              foregroundColor: c.mint,
                                              side: BorderSide(color: c.mint.withValues(alpha: 0.45)),
                                              padding: const EdgeInsets.symmetric(vertical: 8),
                                              shape: RoundedRectangleBorder(borderRadius: BorderRadius.circular(10)),
                                            ),
                                            onPressed: null,
                                            icon: Icon(Icons.check_circle_rounded, size: 16, color: c.mint),
                                            label: Text('局域网已连', style: TextStyle(fontSize: 12.5, fontWeight: FontWeight.w700, color: c.mint)),
                                          )
                                        : FilledButton.tonalIcon(
                                            style: FilledButton.styleFrom(
                                              padding: const EdgeInsets.symmetric(vertical: 8),
                                              shape: RoundedRectangleBorder(borderRadius: BorderRadius.circular(10)),
                                            ),
                                            onPressed: () async {
                                              final target = lanHit != null
                                                  ? h.copyWith(ip: lanHit.ip, port: lanHit.port, name: lanHit.name)
                                                  : h;
                                              final ok = await controller.connectHost(target, forceCloud: false);
                                              if (ok && context.mounted) Navigator.of(context).pop();
                                            },
                                            icon: const Icon(Icons.wifi_rounded, size: 16),
                                            label: Text(
                                              isCurrentCloud ? '切局域网' : '局域网直连',
                                              style: const TextStyle(fontSize: 12.5, fontWeight: FontWeight.w700),
                                            ),
                                          ),
                                  ),
                                if (canLan && canCloud) const SizedBox(width: 8),
                                if (canCloud)
                                  Expanded(
                                    child: isCurrentCloud
                                        ? OutlinedButton.icon(
                                            style: OutlinedButton.styleFrom(
                                              foregroundColor: c.mint,
                                              side: BorderSide(color: c.mint.withValues(alpha: 0.45)),
                                              padding: const EdgeInsets.symmetric(vertical: 8),
                                              shape: RoundedRectangleBorder(borderRadius: BorderRadius.circular(10)),
                                            ),
                                            onPressed: null,
                                            icon: Icon(Icons.cloud_done_rounded, size: 16, color: c.mint),
                                            label: Text('云端已连', style: TextStyle(fontSize: 12.5, fontWeight: FontWeight.w700, color: c.mint)),
                                          )
                                        : FilledButton.tonalIcon(
                                            style: FilledButton.styleFrom(
                                              padding: const EdgeInsets.symmetric(vertical: 8),
                                              shape: RoundedRectangleBorder(borderRadius: BorderRadius.circular(10)),
                                            ),
                                            onPressed: () async {
                                              final target = h.hasWanRelay
                                                  ? h
                                                  : h.copyWith(
                                                      relayEnabled: true,
                                                      relayUrl: controller.savedCloudUrl,
                                                      relayToken: controller.savedCloudToken,
                                                    );
                                              final ok = await controller.connectHost(target, forceCloud: true);
                                              if (ok && context.mounted) Navigator.of(context).pop();
                                            },
                                            icon: const Icon(Icons.cloud_outlined, size: 16),
                                            label: Text(
                                              isCurrentLan ? '切云端' : '云端直连',
                                              style: const TextStyle(fontSize: 12.5, fontWeight: FontWeight.w700),
                                            ),
                                          ),
                                  ),
                                if (isCurrent) ...[
                                  const SizedBox(width: 6),
                                  TextButton(
                                    style: TextButton.styleFrom(
                                      padding: const EdgeInsets.symmetric(horizontal: 10, vertical: 8),
                                      minimumSize: Size.zero,
                                    ),
                                    onPressed: () => controller.disconnect(),
                                    child: Text('断开', style: TextStyle(color: c.danger, fontWeight: FontWeight.w700)),
                                  ),
                                ],
                              ],
                            ),
                          ],
                        ),
                      );
                    }),
                  ],

                  // 2. Unpaired LAN Hosts (LAN auto-discovery stays enabled; remote hosts require explicit match code)
                  if (unpairedDiscovered.isNotEmpty) ...[
                    const SizedBox(height: 8),
                    Text(
                      '局域网发现的新电脑 (${unpairedDiscovered.length})',
                      style: TextStyle(fontSize: 12, fontWeight: FontWeight.w700, color: c.dim),
                    ),
                    const SizedBox(height: 6),
                    ...unpairedDiscovered.map((d) => Container(
                          margin: const EdgeInsets.only(bottom: 8),
                          padding: const EdgeInsets.symmetric(horizontal: 12, vertical: 10),
                          decoration: BoxDecoration(
                            color: c.surfaceSoft,
                            borderRadius: BorderRadius.circular(12),
                            border: Border.all(color: c.border),
                          ),
                          child: Row(
                            children: [
                              Icon(Icons.wifi_tethering_rounded, size: 20, color: c.blue),
                              const SizedBox(width: 10),
                              Expanded(
                                child: Column(
                                  crossAxisAlignment: CrossAxisAlignment.start,
                                  children: [
                                    Text(d.name, style: TextStyle(fontSize: 13.5, fontWeight: FontWeight.w700, color: c.text)),
                                    Text('${d.ip}:${d.port} · DeskHub ${d.version}', style: TextStyle(fontSize: 11.5, color: c.dim)),
                                  ],
                                ),
                              ),
                              FilledButton(
                                style: FilledButton.styleFrom(backgroundColor: c.blue, foregroundColor: Colors.white),
                                onPressed: () => _promptPinAndPair(
                                  context,
                                  name: d.name,
                                  ip: d.ip,
                                  port: d.port,
                                ),
                                child: const Text('配对'),
                              ),
                            ],
                          ),
                        )),
                  ] else if (paired.isEmpty && cloudHosts.isEmpty) ...[
                    const SizedBox(height: 8),
                    Text(
                      '局域网发现的电脑 (0)',
                      style: TextStyle(fontSize: 12, fontWeight: FontWeight.w700, color: c.dim),
                    ),
                    const SizedBox(height: 6),
                    Container(
                      padding: const EdgeInsets.all(14),
                      decoration: BoxDecoration(
                        color: c.surfaceSoft,
                        borderRadius: BorderRadius.circular(12),
                      ),
                      child: Text(
                        '局域网发现需先在电脑端 DeskHub 开启「局域网发现」开关；\n平时可直接点击上方「扫一扫」「远程匹配码」或「手动 IP」连接电脑。',
                        style: TextStyle(fontSize: 12, color: c.dim),
                      ),
                    ),
                  ],
                ],
              ),
            ),
          ),
        );
      },
    );
  }
}
