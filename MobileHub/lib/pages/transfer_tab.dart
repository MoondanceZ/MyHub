import 'dart:io';
import 'dart:typed_data';

import 'package:file_picker/file_picker.dart';
import 'package:flutter/material.dart';
import 'package:image_picker/image_picker.dart';

import '../models/hub_models.dart';
import '../services/hub_controller.dart';
import '../theme/app_theme.dart';
import '../widgets/app_toast.dart';
import '../widgets/file_type_icon.dart';
import '../widgets/hub_image_gallery.dart';
import '../widgets/qr_scanner_page.dart';
import '../widgets/transfer_beam_icon.dart';

class TransferTab extends StatefulWidget {
  const TransferTab({
    super.key,
    required this.controller,
    required this.onRequireConnect,
  });

  final HubController controller;
  final VoidCallback onRequireConnect;

  @override
  State<TransferTab> createState() => _TransferTabState();
}

class _TransferTabState extends State<TransferTab> {
  static const int _initialLoaded = 15;
  static const int _loadStep = 15;

  final TextEditingController _quickTextCtrl = TextEditingController();
  final FocusNode _quickTextFocus = FocusNode();
  final ScrollController _streamCtrl = ScrollController();
  final ImagePicker _imagePicker = ImagePicker();
  int _keyboardLockDepth = 0;
  bool _showClipDrawer = false;
  int _filter = 0; // 0=全部, 1=图片, 2=文件, 3=文字
  int _loadedCount = _initialLoaded;
  bool _selectMode = false;
  final Set<String> _selectedIds = {};

  void _dismissKeyboard() {
    _quickTextFocus.unfocus();
    FocusManager.instance.primaryFocus?.unfocus();
  }

  void _lockKeyboardFocus() {
    _keyboardLockDepth++;
    _dismissKeyboard();
    _quickTextFocus.canRequestFocus = false;
  }

  void _unlockKeyboardFocus() {
    _dismissKeyboard();
    WidgetsBinding.instance.addPostFrameCallback((_) {
      if (!mounted) return;
      _keyboardLockDepth = (_keyboardLockDepth - 1).clamp(0, 999);
      if (_keyboardLockDepth == 0) {
        _dismissKeyboard();
        _quickTextFocus.canRequestFocus = true;
      }
    });
  }

  void _enterSelectMode([String? initialId]) {
    setState(() {
      _selectMode = true;
      _selectedIds.clear();
      if (initialId != null && initialId.isNotEmpty) {
        _selectedIds.add(initialId);
      }
    });
  }

  void _exitSelectMode() {
    setState(() {
      _selectMode = false;
      _selectedIds.clear();
    });
  }

  void _toggleSelected(String id) {
    setState(() {
      if (!_selectedIds.add(id)) {
        _selectedIds.remove(id);
      }
    });
  }

  @override
  void initState() {
    super.initState();
    _streamCtrl.addListener(_onStreamScroll);
  }

  void _onStreamScroll() {
    if (!_streamCtrl.hasClients) return;
    final pos = _streamCtrl.position;
    // In reverse:true ListView, scrolling UP approaches maxScrollExtent
    if (pos.pixels >= pos.maxScrollExtent - 120) {
      final total = widget.controller.transfers.length;
      if (_loadedCount < total) {
        setState(() {
          _loadedCount = (_loadedCount + _loadStep).clamp(0, total);
        });
      }
    }
  }

  @override
  void dispose() {
    _streamCtrl.removeListener(_onStreamScroll);
    _streamCtrl.dispose();
    _quickTextCtrl.dispose();
    _quickTextFocus.dispose();
    super.dispose();
  }

  bool _ensureConnected() {
    if (widget.controller.isConnected) return true;
    widget.onRequireConnect();
    return false;
  }

  void _showNotice(String msg) {
    if (!mounted) return;
    AppToast.show(msg, fallbackContext: context);
  }

  Future<void> _pickFiles() async {
    if (!_ensureConnected()) return;
    try {
      final res = await FilePicker.platform.pickFiles(allowMultiple: true);
      if (res == null) return;
      final files = res.files
          .where((f) => f.path != null && File(f.path!).existsSync())
          .map((f) => File(f.path!))
          .toList();
      if (files.isEmpty) {
        _showNotice('所选文件无法读取或已被删除，请重新选择');
        return;
      }
      if (files.length < res.files.length) {
        _showNotice('有 ${res.files.length - files.length} 个文件已失效，已跳过');
      }
      await widget.controller.uploadFiles(files, source: 'file');
    } catch (e) {
      _showNotice('读取文件失败：$e');
    }
  }

  Future<void> _pickPhotos() async {
    if (!_ensureConnected()) return;
    try {
      final imgs = await _imagePicker.pickMultiImage();
      if (imgs.isEmpty) return;
      final files = imgs
          .map((x) => File(x.path))
          .where((f) => f.existsSync())
          .toList();
      if (files.isEmpty) {
        _showNotice('所选照片已失效或无法读取，请重新选择');
        return;
      }
      await widget.controller.uploadFiles(files, source: 'photo');
    } catch (_) {
      _showNotice('无法读取所选照片（可能已被清理），请重新选择');
    }
  }

  Future<void> _snapDocument() async {
    if (!_ensureConnected()) return;
    try {
      final photo = await _imagePicker.pickImage(
        source: ImageSource.camera,
        imageQuality: 92,
      );
      if (photo == null) return;
      await widget.controller.uploadFile(File(photo.path), source: 'scan');
    } catch (e) {
      _showNotice('拍照失败：$e');
    }
  }

  Future<void> _scanToPc() async {
    if (!_ensureConnected()) return;
    final raw = await Navigator.of(context).push<String>(
      MaterialPageRoute(
        builder: (_) => const QrScannerPage(
          title: '扫一扫直传电脑',
          hint: '扫描二维码或条形码，结果将直接推到电脑并记录在消息流中',
        ),
      ),
    );
    if (raw == null || raw.isEmpty || !mounted) return;
    final isUrl = raw.startsWith('http://') || raw.startsWith('https://');
    if (isUrl) {
      final open = await showDialog<bool>(
        context: context,
        builder: (dCtx) => AlertDialog(
          title: const Text('识别到网页链接'),
          content: Text(raw, style: const TextStyle(fontSize: 13)),
          actions: [
            TextButton(
              onPressed: () => Navigator.pop(dCtx, false),
              child: const Text('仅发到电脑'),
            ),
            FilledButton(
              onPressed: () => Navigator.pop(dCtx, true),
              child: const Text('在电脑浏览器打开'),
            ),
          ],
        ),
      );
      if (open == null) return;
      await widget.controller.pushClipboardToPc(
        overrideText: raw,
        openUrl: open,
        recordInChat: true,
      );
    } else {
      await widget.controller.pushClipboardToPc(
        overrideText: raw,
        recordInChat: true,
      );
    }
  }

  Future<void> _sendQuickText() async {
    if (!_ensureConnected()) return;
    final text = _quickTextCtrl.text.trim();
    if (text.isEmpty) return;
    _quickTextCtrl.clear();
    await widget.controller.pushClipboardToPc(
      overrideText: text,
      recordInChat: true,
    );
  }

  bool _hasLocalFile(String? path) =>
      path != null &&
      path.isNotEmpty &&
      (path.startsWith('content://') || File(path).existsSync());

  bool _hasReadableDiskFile(String? path) =>
      path != null &&
      path.isNotEmpty &&
      !path.startsWith('content://') &&
      File(path).existsSync();

  void _previewPhoto(TransferRecord tapped) {
    final allImages = widget.controller.transfers
        .where((x) =>
            x.source != 'text' &&
            FileTypeIcon.isImageType(x.name, x.mime, x.source) &&
            (_hasReadableDiskFile(x.localPath) ||
                widget.controller.resolveRemoteThumbUrl(x.downloadUrl) != null ||
                (widget.controller.isCloudConnected && x.downloadUrl.isNotEmpty)))
        .toList()
        .reversed
        .toList();
    if (allImages.isEmpty) return;
    final initialIdx = allImages.indexWhere((x) => x.id == tapped.id);
    showHubImageGallery(
      context: context,
      itemCount: allImages.length,
      initialIndex: initialIdx >= 0 ? initialIdx : allImages.length - 1,
      imageBuilder: (_, i) {
        final item = allImages[i];
        final hasDisk = _hasReadableDiskFile(item.localPath);
        final remoteUrl = widget.controller.resolveRemoteThumbUrl(item.downloadUrl);
        if (hasDisk) {
          return Image.file(
            File(item.localPath!),
            fit: BoxFit.contain,
            cacheWidth: 1440,
          );
        }
        if (remoteUrl != null) {
          return Image.network(
            remoteUrl,
            headers: widget.controller.authHeaders,
            fit: BoxFit.contain,
            loadingBuilder: (_, child, progress) {
              if (progress == null) return child;
              return SizedBox(
                width: 34,
                height: 34,
                child: CircularProgressIndicator(
                  value: progress.expectedTotalBytes != null
                      ? progress.cumulativeBytesLoaded / progress.expectedTotalBytes!
                      : null,
                  color: Colors.white70,
                  strokeWidth: 2.4,
                ),
              );
            },
          );
        }
        if (widget.controller.isCloudConnected && item.downloadUrl.isNotEmpty) {
          final thumbBytes = widget.controller.getCloudThumbBytes(item.id);
          return FutureBuilder<Uint8List?>(
            future: widget.controller.fetchCloudBytes(item.id, thumb: false),
            builder: (_, snap) {
              final bytes = snap.data ?? thumbBytes;
              if (bytes != null && bytes.isNotEmpty) {
                return Image.memory(bytes, fit: BoxFit.contain);
              }
              if (snap.connectionState == ConnectionState.waiting) {
                return const SizedBox(
                  width: 34,
                  height: 34,
                  child: CircularProgressIndicator(color: Colors.white70, strokeWidth: 2.4),
                );
              }
              return const Icon(Icons.broken_image_outlined, color: Colors.white54, size: 48);
            },
          );
        }
        return const Icon(
          Icons.broken_image_outlined,
          color: Colors.white54,
          size: 48,
        );
      },
      titleBuilder: (i) => allImages[i].name,
      subtitleBuilder: (i) {
        final item = allImages[i];
        final hasLocal = _hasLocalFile(item.localPath);
        return '${formatBytes(item.size)} · ${hasLocal ? "已保存至手机" : "点击下方保存或系统打开"}';
      },
      badgeTextBuilder: (i) {
        final item = allImages[i];
        final isMe = item.direction == 'phone_to_pc';
        return '${isMe ? "手机发出" : "电脑发来"} · ${_formatClock(item.timestamp)}';
      },
      badgeBgBuilder: (i) {
        final isMe = allImages[i].direction == 'phone_to_pc';
        return (isMe ? const Color(0xFF10B981) : const Color(0xFF38BDF8))
            .withValues(alpha: 0.22);
      },
      badgeFgBuilder: (i) {
        final isMe = allImages[i].direction == 'phone_to_pc';
        return isMe ? const Color(0xFF6EE7B7) : const Color(0xFF93C5FD);
      },
      actionsBuilder: (ctx, i) {
        final current = allImages[i];
        final hasLocal = _hasLocalFile(current.localPath);
        return [
          HubGalleryAction(
            icon: Icons.open_in_new_rounded,
            label: '打开',
            onTap: () {
              Navigator.of(ctx).pop();
              widget.controller.openTransferFile(current);
            },
          ),
          HubGalleryAction(
            icon: Icons.ios_share_rounded,
            label: '分享',
            onTap: () {
              Navigator.of(ctx).pop();
              widget.controller.shareTransferFile(current);
            },
          ),
          if (!hasLocal && current.downloadUrl.isNotEmpty)
            HubGalleryAction(
              icon: Icons.download_rounded,
              label: '保存',
              onTap: () => widget.controller.downloadTransfer(current),
            ),
          HubGalleryAction(
            icon: Icons.delete_outline_rounded,
            label: '删除',
            color: const Color(0xFFFF7B7B),
            onTap: () {
              Navigator.of(ctx).pop();
              _confirmDeleteRecord(current);
            },
          ),
        ];
      },
    );
  }

  Future<void> _confirmDeleteRecord(TransferRecord item) async {
    _lockKeyboardFocus();
    try {
      final c = context.hubColors;
      final hasLocal = item.source != 'text' && _hasLocalFile(item.localPath);
      if (!hasLocal) {
        final ok = await showDialog<bool>(
          context: context,
          builder: (dCtx) => AlertDialog(
            title: const Text('删除这条传输记录？'),
            content: Text(
              '将仅从手机端传输记录中移除「${item.name}」，不会影响电脑上的记录或文件。',
              style: const TextStyle(fontSize: 13.5, height: 1.45),
            ),
            actions: [
              TextButton(
                onPressed: () => Navigator.pop(dCtx, false),
                child: const Text('取消'),
              ),
              FilledButton(
                style: FilledButton.styleFrom(
                  backgroundColor: c.danger,
                  foregroundColor: Colors.white,
                ),
                onPressed: () => Navigator.pop(dCtx, true),
                child: const Text('仅删除记录'),
              ),
            ],
          ),
        );
        if (ok == true) {
          await widget.controller.deleteTransferRecords(
            [item],
            deleteLocalFiles: false,
          );
        }
        return;
      }

      final action = await showDialog<String>(
        context: context,
        builder: (dCtx) => AlertDialog(
          title: const Text('删除传输记录或本地文件'),
          content: Column(
            mainAxisSize: MainAxisSize.min,
            crossAxisAlignment: CrossAxisAlignment.stretch,
            children: [
              Text(
                '请选择对「${item.name}」（${formatBytes(item.size)}）的处理方式，不会影响电脑上的原文件：',
                style: const TextStyle(fontSize: 13.5, height: 1.45),
              ),
              const SizedBox(height: 14),
              OutlinedButton(
                onPressed: () => Navigator.pop(dCtx, 'record_only'),
                child: const Text('仅删除记录（保留手机文件）'),
              ),
              const SizedBox(height: 8),
              OutlinedButton(
                onPressed: () => Navigator.pop(dCtx, 'file_only'),
                child: const Text('仅删除手机本地文件（保留记录）'),
              ),
              const SizedBox(height: 8),
              FilledButton(
                style: FilledButton.styleFrom(
                  backgroundColor: c.danger,
                  foregroundColor: Colors.white,
                ),
                onPressed: () => Navigator.pop(dCtx, 'file_and_record'),
                child: const Text('删除记录和手机本地文件'),
              ),
            ],
          ),
          actions: [
            TextButton(
              onPressed: () => Navigator.pop(dCtx),
              child: const Text('取消'),
            ),
          ],
        ),
      );
      if (action == null) return;
      if (action == 'record_only') {
        await widget.controller.deleteTransferRecords(
          [item],
          deleteLocalFiles: false,
        );
      } else if (action == 'file_only') {
        await widget.controller.deleteDownloadedFile(
          item,
          removeRecord: false,
        );
      } else if (action == 'file_and_record') {
        await widget.controller.deleteTransferRecords(
          [item],
          deleteLocalFiles: true,
        );
      }
    } finally {
      _unlockKeyboardFocus();
    }
  }

  Future<void> _confirmBatchDelete(
    List<TransferRecord> items, {
    required bool deleteLocalFiles,
  }) async {
    if (items.isEmpty) return;
    _lockKeyboardFocus();
    try {
      if (!deleteLocalFiles) {
        await widget.controller.deleteTransferRecords(
          items,
          deleteLocalFiles: false,
        );
        if (mounted) _exitSelectMode();
        return;
      }

      final c = context.hubColors;
      final uniquePaths = <String>{};
      var totalBytes = 0;
      for (final it in items) {
        if (it.source != 'text' &&
            _hasLocalFile(it.localPath) &&
            uniquePaths.add(it.localPath!)) {
          totalBytes += it.size;
        }
      }
      final ok = await showDialog<bool>(
        context: context,
        builder: (dCtx) => AlertDialog(
          title: const Text('删除记录和手机本地文件？'),
          content: Text(
            '将从手机删除 ${uniquePaths.length} 个本地文件（共 ${formatBytes(totalBytes)}），同时移除所选 ${items.length} 条传输记录。不会影响电脑上的原文件。',
            style: const TextStyle(fontSize: 13.5, height: 1.45),
          ),
          actions: [
            TextButton(
              onPressed: () => Navigator.pop(dCtx, false),
              child: const Text('取消'),
            ),
            FilledButton(
              style: FilledButton.styleFrom(
                backgroundColor: c.danger,
                foregroundColor: Colors.white,
              ),
              onPressed: () => Navigator.pop(dCtx, true),
              child: Text('删除 (${items.length})'),
            ),
          ],
        ),
      );
      if (ok != true) return;
      await widget.controller.deleteTransferRecords(
        items,
        deleteLocalFiles: true,
      );
      if (mounted) _exitSelectMode();
    } finally {
      _unlockKeyboardFocus();
    }
  }

  void _showTextActions(TransferRecord item) {
    final c = context.hubColors;
    final isUrl =
        item.name.startsWith('http://') || item.name.startsWith('https://');
    _lockKeyboardFocus();
    showModalBottomSheet<void>(
      context: context,
      isScrollControlled: true,
      showDragHandle: true,
      builder: (ctx) => SafeArea(
        child: SingleChildScrollView(
          padding: const EdgeInsets.fromLTRB(16, 4, 16, 16),
          child: Column(
            mainAxisSize: MainAxisSize.min,
            crossAxisAlignment: CrossAxisAlignment.stretch,
            children: [
              Container(
                padding: const EdgeInsets.all(11),
                decoration: BoxDecoration(
                  color: c.surfaceSoft,
                  borderRadius: BorderRadius.circular(10),
                ),
                child: Text(
                  item.name,
                  maxLines: 3,
                  overflow: TextOverflow.ellipsis,
                  style: TextStyle(fontSize: 13, height: 1.4, color: c.text),
                ),
              ),
              const SizedBox(height: 10),
              Divider(height: 1, color: c.border),
              ListTile(
                leading: Icon(Icons.copy_rounded, color: c.blue),
                title: const Text('复制文字'),
                onTap: () {
                  Navigator.pop(ctx);
                  widget.controller.copyTextToPhone(item.name);
                },
              ),
              if (isUrl) ...[
                ListTile(
                  leading: Icon(Icons.open_in_browser_rounded, color: c.mint),
                  title: const Text('在手机打开链接'),
                  onTap: () {
                    Navigator.pop(ctx);
                    widget.controller.openExternalUrl(item.name);
                  },
                ),
                ListTile(
                  leading: Icon(Icons.computer_rounded, color: c.blue),
                  title: const Text('在电脑浏览器打开'),
                  onTap: () {
                    Navigator.pop(ctx);
                    widget.controller.pushClipboardToPc(
                      overrideText: item.name,
                      openUrl: true,
                    );
                  },
                ),
              ],
              ListTile(
                leading: Icon(Icons.checklist_rounded, color: c.blue),
                title: const Text('多选'),
                onTap: () {
                  Navigator.pop(ctx);
                  _enterSelectMode(item.id);
                },
              ),
              ListTile(
                leading: Icon(Icons.delete_outline_rounded, color: c.danger),
                title: Text(
                  '仅删除记录',
                  style: TextStyle(color: c.danger, fontWeight: FontWeight.w600),
                ),
                onTap: () {
                  Navigator.pop(ctx);
                  _confirmDeleteRecord(item);
                },
              ),
            ],
          ),
        ),
      ),
    ).whenComplete(_unlockKeyboardFocus);
  }

  void _showFileActions(TransferRecord item) {
    final c = context.hubColors;
    final hasLocal = _hasLocalFile(item.localPath);
    final isMe = item.direction == 'phone_to_pc';
    _lockKeyboardFocus();
    showModalBottomSheet<void>(
      context: context,
      isScrollControlled: true,
      showDragHandle: true,
      builder: (ctx) => SafeArea(
        child: SingleChildScrollView(
          padding: const EdgeInsets.fromLTRB(16, 4, 16, 16),
          child: Column(
            mainAxisSize: MainAxisSize.min,
            children: [
              Row(
                children: [
                  FileTypeIcon(
                    fileName: item.name,
                    source: item.source,
                    size: 40,
                    localPath: item.localPath,
                  ),
                  const SizedBox(width: 12),
                  Expanded(
                    child: Column(
                      crossAxisAlignment: CrossAxisAlignment.start,
                      children: [
                        Text(
                          item.name,
                          maxLines: 2,
                          overflow: TextOverflow.ellipsis,
                          style: TextStyle(
                            fontSize: 14,
                            fontWeight: FontWeight.w700,
                            color: c.text,
                          ),
                        ),
                        const SizedBox(height: 2),
                        Text(
                          '${formatBytes(item.size)} · ${hasLocal ? "已保存到本机" : "尚未下载到本机"}',
                          style: TextStyle(fontSize: 12, color: c.dim),
                        ),
                      ],
                    ),
                  ),
                ],
              ),
              const SizedBox(height: 10),
              Container(
                width: double.infinity,
                padding: const EdgeInsets.symmetric(horizontal: 11, vertical: 9),
                decoration: BoxDecoration(
                  color: c.surfaceSoft,
                  borderRadius: BorderRadius.circular(10),
                ),
                child: Row(
                  crossAxisAlignment: CrossAxisAlignment.start,
                  children: [
                    Padding(
                      padding: const EdgeInsets.only(top: 1),
                      child: Icon(Icons.folder_outlined, size: 16, color: c.dim),
                    ),
                    const SizedBox(width: 8),
                    Expanded(
                      child: Column(
                        crossAxisAlignment: CrossAxisAlignment.start,
                        children: [
                          Text(
                            hasLocal ? '文件所在路径' : '默认保存目录',
                            style: TextStyle(
                              fontSize: 11,
                              fontWeight: FontWeight.w600,
                              color: c.dim,
                            ),
                          ),
                          const SizedBox(height: 2),
                          SelectableText(
                            hasLocal
                                ? item.localPath!
                                : (widget.controller.downloadsDir.isNotEmpty
                                    ? widget.controller.downloadsDir
                                    : '/storage/emulated/0/Download/MobileHub'),
                            style: TextStyle(
                              fontSize: 11.5,
                              height: 1.35,
                              color: c.text,
                            ),
                          ),
                        ],
                      ),
                    ),
                    if (hasLocal) ...[
                      const SizedBox(width: 6),
                      InkWell(
                        borderRadius: BorderRadius.circular(6),
                        onTap: () {
                          Navigator.pop(ctx);
                          widget.controller.copyTextToPhone(item.localPath!);
                        },
                        child: Container(
                          padding: const EdgeInsets.symmetric(horizontal: 8, vertical: 4),
                          decoration: BoxDecoration(
                            color: c.surfacePill,
                            borderRadius: BorderRadius.circular(6),
                          ),
                          child: Text(
                            '复制',
                            style: TextStyle(
                              fontSize: 11,
                              fontWeight: FontWeight.w700,
                              color: c.blue,
                            ),
                          ),
                        ),
                      ),
                    ],
                  ],
                ),
              ),
              const SizedBox(height: 10),
              Divider(height: 1, color: c.border),
              ListTile(
                leading: Icon(Icons.open_in_new_rounded, color: c.blue),
                title: Text(hasLocal ? '直接打开' : '下载并打开'),
                onTap: () {
                  Navigator.pop(ctx);
                  widget.controller.openTransferFile(item);
                },
              ),
              ListTile(
                leading: Icon(Icons.share_rounded, color: c.mint),
                title: const Text('用其他应用打开 / 分享'),
                onTap: () {
                  Navigator.pop(ctx);
                  widget.controller.shareTransferFile(item);
                },
              ),
              if (!isMe && item.downloadUrl.isNotEmpty)
                ListTile(
                  leading: Icon(Icons.download_rounded, color: c.dim),
                  title: Text(hasLocal ? '重新从电脑下载' : '仅下载到手机'),
                  onTap: () {
                    Navigator.pop(ctx);
                    widget.controller.downloadTransfer(item);
                  },
                ),
              ListTile(
                leading: Icon(Icons.checklist_rounded, color: c.blue),
                title: const Text('多选'),
                onTap: () {
                  Navigator.pop(ctx);
                  _enterSelectMode(item.id);
                },
              ),
              ListTile(
                leading: Icon(Icons.delete_outline_rounded, color: c.danger),
                title: Text(
                  hasLocal ? '删除记录 / 手机本地文件' : '仅删除记录',
                  style: TextStyle(color: c.danger, fontWeight: FontWeight.w600),
                ),
                onTap: () {
                  Navigator.pop(ctx);
                  _confirmDeleteRecord(item);
                },
              ),
            ],
          ),
        ),
      ),
    ).whenComplete(_unlockKeyboardFocus);
  }

  void _showReceiveModeSheet() {
    _lockKeyboardFocus();
    showModalBottomSheet<void>(
      context: context,
      isScrollControlled: true,
      backgroundColor: Colors.transparent,
      builder: (ctx) => AnimatedBuilder(
        animation: widget.controller,
        builder: (ctx, _) {
          final c = ctx.hubColors;
          final auto = widget.controller.autoAcceptFiles;
          return Container(
            decoration: BoxDecoration(
              color: c.surface,
              borderRadius: const BorderRadius.vertical(top: Radius.circular(20)),
              border: Border(top: BorderSide(color: c.border)),
            ),
            padding: const EdgeInsets.fromLTRB(16, 10, 16, 18),
            child: SafeArea(
              top: false,
              child: Column(
                mainAxisSize: MainAxisSize.min,
                crossAxisAlignment: CrossAxisAlignment.stretch,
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
                        '互传接收设置',
                        style: TextStyle(fontSize: 15.5, fontWeight: FontWeight.w800, color: c.text),
                      ),
                      const Spacer(),
                      TextButton(
                        onPressed: () => Navigator.of(ctx).pop(),
                        child: const Text('完成'),
                      ),
                    ],
                  ),
                  const SizedBox(height: 6),
                  _ReceiveModeOptionCard(
                    title: '自动接收',
                    subtitle: '电脑发来文件后立即开始下载并保存到手机，断网会自动断点续传',
                    icon: Icons.bolt_rounded,
                    selected: auto,
                    onTap: () => widget.controller.setAutoAcceptFiles(true),
                  ),
                  const SizedBox(height: 8),
                  _ReceiveModeOptionCard(
                    title: '手动接收',
                    subtitle: '先在互传列表显示文件名与大小，按需点击「下载」后再接收（省流量）',
                    icon: Icons.touch_app_rounded,
                    selected: !auto,
                    onTap: () => widget.controller.setAutoAcceptFiles(false),
                  ),
                  const SizedBox(height: 12),
                  Container(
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
                              Text('推送剪贴板后自动粘贴', style: TextStyle(fontSize: 13, fontWeight: FontWeight.w700, color: c.text)),
                              Text('手机发文字到电脑后自动触发粘贴', style: TextStyle(fontSize: 11, color: c.dim)),
                            ],
                          ),
                        ),
                        Switch.adaptive(
                          value: widget.controller.autoPasteClipboard,
                          activeTrackColor: c.blue,
                          onChanged: widget.controller.setAutoPasteClipboard,
                        ),
                      ],
                    ),
                  ),
                ],
              ),
            ),
          );
        },
      ),
    ).whenComplete(_unlockKeyboardFocus);
  }

  String _formatClock(int ms) {
    if (ms <= 0) return '刚刚';
    final dt = DateTime.fromMillisecondsSinceEpoch(ms);
    final now = DateTime.now();
    final hh = dt.hour.toString().padLeft(2, '0');
    final mm = dt.minute.toString().padLeft(2, '0');
    if (dt.year == now.year && dt.month == now.month && dt.day == now.day) {
      return '$hh:$mm';
    }
    return '${dt.month.toString().padLeft(2, '0')}/${dt.day.toString().padLeft(2, '0')} $hh:$mm';
  }

  @override
  Widget build(BuildContext context) {
    final c = context.hubColors;
    return AnimatedBuilder(
      animation: widget.controller,
      builder: (context, _) {
        final clipHistory = widget.controller.clipboardHistory;
        final latestClip = clipHistory.isNotEmpty ? clipHistory.first : null;
        final liveTasks = widget.controller.liveTransferTasks;
        final history = widget.controller.transfers;
        final validHistoryIds = {for (final h in history) h.id};
        _selectedIds.removeWhere((id) => !validHistoryIds.contains(id));

        final imgCount = history
            .where((x) => x.source != 'text' && FileTypeIcon.isImageType(x.name, x.mime, x.source))
            .length;
        final textCount = history.where((x) => x.source == 'text').length;
        final fileCount = history.length - imgCount - textCount;

        final filteredHistory = history.where((x) {
          if (_filter == 1) return x.source != 'text' && FileTypeIcon.isImageType(x.name, x.mime, x.source);
          if (_filter == 2) return x.source != 'text' && !FileTypeIcon.isImageType(x.name, x.mime, x.source);
          if (_filter == 3) return x.source == 'text';
          return true;
        }).toList();

        final loadedHistoryCount =
            filteredHistory.length < _loadedCount ? filteredHistory.length : _loadedCount;
        final hasMoreEarlier = loadedHistoryCount < filteredHistory.length;

        // Merge live tasks onto their matching TransferRecord so progress renders IN-PLACE
        // instead of creating a duplicate card below the pending record.
        final liveByRemoteId = <String, TransferTask>{};
        for (final t in liveTasks) {
          if (t.remoteId.isNotEmpty) {
            liveByRemoteId[t.remoteId] = t;
          }
        }
        final loadedHistoryIds = {
          for (int i = 0; i < loadedHistoryCount; i++) filteredHistory[i].id,
        };
        final standaloneLiveTasks = liveTasks
            .where((t) => t.remoteId.isEmpty || !loadedHistoryIds.contains(t.remoteId))
            .toList();
        final totalStreamCount = standaloneLiveTasks.length + loadedHistoryCount;
        final selectedItems =
            history.where((x) => _selectedIds.contains(x.id)).toList();
        final selectedLocalPaths = <String>{};
        for (final it in selectedItems) {
          if (it.source != 'text' && _hasLocalFile(it.localPath)) {
            selectedLocalPaths.add(it.localPath!);
          }
        }
        final allFilteredSelected = filteredHistory.isNotEmpty &&
            filteredHistory.every((x) => _selectedIds.contains(x.id));

        return Column(
          children: [
            // 1. Top Stream Header & Filter Bar (or Multi-Select Control Bar)
            Padding(
              padding: const EdgeInsets.fromLTRB(16, 8, 16, 6),
              child: _selectMode
                  ? Row(
                      children: [
                        Text(
                          '已选 ${selectedItems.length} 条',
                          style: TextStyle(
                            fontSize: 13.5,
                            fontWeight: FontWeight.w700,
                            color: c.text,
                          ),
                        ),
                        const SizedBox(width: 10),
                        InkWell(
                          borderRadius: BorderRadius.circular(7),
                          onTap: () {
                            setState(() {
                              if (allFilteredSelected) {
                                for (final x in filteredHistory) {
                                  _selectedIds.remove(x.id);
                                }
                              } else {
                                for (final x in filteredHistory) {
                                  _selectedIds.add(x.id);
                                }
                              }
                            });
                          },
                          child: Padding(
                            padding: const EdgeInsets.symmetric(
                              horizontal: 6,
                              vertical: 4,
                            ),
                            child: Text(
                              allFilteredSelected
                                  ? '取消全选'
                                  : '全选 (${filteredHistory.length})',
                              style: TextStyle(
                                fontSize: 12.5,
                                fontWeight: FontWeight.w600,
                                color: c.blue,
                              ),
                            ),
                          ),
                        ),
                        const Spacer(),
                        TextButton(
                          style: TextButton.styleFrom(
                            visualDensity: VisualDensity.compact,
                            padding: const EdgeInsets.symmetric(horizontal: 10),
                          ),
                          onPressed: _exitSelectMode,
                          child: const Text('完成'),
                        ),
                      ],
                    )
                  : Column(
                      crossAxisAlignment: CrossAxisAlignment.stretch,
                      children: [
                        Row(
                          children: [
                            Text(
                              '跨端传输助手',
                              style: TextStyle(
                                fontSize: 13.5,
                                fontWeight: FontWeight.w700,
                                color: c.text,
                              ),
                            ),
                            const SizedBox(width: 6),
                            Text(
                              '${history.length}/100',
                              style: TextStyle(fontSize: 11.5, color: c.dim),
                            ),
                            if (history.isNotEmpty) ...[
                              const SizedBox(width: 4),
                              InkWell(
                                borderRadius: BorderRadius.circular(6),
                                onTap: _enterSelectMode,
                                child: Padding(
                                  padding: const EdgeInsets.all(3),
                                  child: Icon(
                                    Icons.checklist_rounded,
                                    size: 17,
                                    color: c.blue,
                                  ),
                                ),
                              ),
                            ],
                            const Spacer(),
                            InkWell(
                              borderRadius: BorderRadius.circular(999),
                              onTap: _showReceiveModeSheet,
                              child: Container(
                                padding: const EdgeInsets.symmetric(horizontal: 9, vertical: 4),
                                decoration: BoxDecoration(
                                  color: widget.controller.autoAcceptFiles
                                      ? c.mintSoft
                                      : c.surfaceSoft,
                                  borderRadius: BorderRadius.circular(999),
                                  border: Border.all(
                                    color: widget.controller.autoAcceptFiles
                                        ? c.mint.withValues(alpha: 0.45)
                                        : c.border,
                                  ),
                                ),
                                child: Row(
                                  mainAxisSize: MainAxisSize.min,
                                  children: [
                                    Icon(
                                      widget.controller.autoAcceptFiles
                                          ? Icons.bolt_rounded
                                          : Icons.touch_app_rounded,
                                      size: 12.5,
                                      color: widget.controller.autoAcceptFiles
                                          ? c.mint
                                          : c.blue,
                                    ),
                                    const SizedBox(width: 3),
                                    Text(
                                      widget.controller.autoAcceptFiles
                                          ? '自动接收'
                                          : '手动接收',
                                      style: TextStyle(
                                        fontSize: 11,
                                        fontWeight: FontWeight.w700,
                                        color: widget.controller.autoAcceptFiles
                                            ? c.mint
                                            : c.blue,
                                      ),
                                    ),
                                    const SizedBox(width: 2),
                                    Icon(
                                      Icons.keyboard_arrow_down_rounded,
                                      size: 14,
                                      color: widget.controller.autoAcceptFiles
                                          ? c.mint
                                          : c.dim,
                                    ),
                                  ],
                                ),
                              ),
                            ),
                          ],
                        ),
                        const SizedBox(height: 6),
                        Row(
                          children: [
                            _FilterChip(
                              label: '全部',
                              selected: _filter == 0,
                              onTap: () => setState(() {
                                _filter = 0;
                                _loadedCount = _initialLoaded;
                              }),
                            ),
                            const SizedBox(width: 6),
                            _FilterChip(
                              label: '图 $imgCount',
                              selected: _filter == 1,
                              onTap: () => setState(() {
                                _filter = 1;
                                _loadedCount = _initialLoaded;
                              }),
                            ),
                            const SizedBox(width: 6),
                            _FilterChip(
                              label: '文 $fileCount',
                              selected: _filter == 2,
                              onTap: () => setState(() {
                                _filter = 2;
                                _loadedCount = _initialLoaded;
                              }),
                            ),
                            const SizedBox(width: 6),
                            _FilterChip(
                              label: '字 $textCount',
                              selected: _filter == 3,
                              onTap: () => setState(() {
                                _filter = 3;
                                _loadedCount = _initialLoaded;
                              }),
                            ),
                          ],
                        ),
                      ],
                    ),
            ),

            // 2. Middle Virtualized Reverse Chat Stream (scroll up to load earlier messages)
            Expanded(
              child: totalStreamCount == 0
                  ? Center(
                      child: Padding(
                        padding: const EdgeInsets.symmetric(horizontal: 24),
                        child: Column(
                          mainAxisSize: MainAxisSize.min,
                          children: [
                            TransferBeamIcon(size: 36, color: c.dim),
                            const SizedBox(height: 8),
                            Text(
                              history.isEmpty ? '暂无跨端传输记录' : '当前分类暂无消息',
                              style: TextStyle(
                                fontSize: 13.5,
                                fontWeight: FontWeight.w600,
                                color: c.text,
                              ),
                            ),
                            const SizedBox(height: 4),
                            Text(
                              '在下方推送剪贴板、发照片、选文件，或输入文字直接对话互传',
                              textAlign: TextAlign.center,
                              style: TextStyle(fontSize: 12, color: c.dim),
                            ),
                          ],
                        ),
                      ),
                    )
                  : ListView.builder(
                      controller: _streamCtrl,
                      reverse: true,
                      padding: const EdgeInsets.fromLTRB(14, 6, 14, 8),
                      itemCount: totalStreamCount + 1,
                      itemBuilder: (context, index) {
                        if (index == totalStreamCount) {
                          final more = filteredHistory.length - loadedHistoryCount;
                          return Padding(
                            padding: const EdgeInsets.symmetric(vertical: 10),
                            child: Center(
                              child: GestureDetector(
                                onTap: hasMoreEarlier
                                    ? () => setState(() {
                                          _loadedCount = (_loadedCount + _loadStep)
                                              .clamp(0, filteredHistory.length);
                                        })
                                    : null,
                                child: Text(
                                  hasMoreEarlier
                                      ? '↑ 向上滚动加载更早记录（还有 $more 条）'
                                      : '已加载全部 ${filteredHistory.length} 条记录',
                                  style: TextStyle(
                                    fontSize: 11.5,
                                    color: hasMoreEarlier ? c.blue : c.dim,
                                  ),
                                ),
                              ),
                            ),
                          );
                        }
                        if (index < standaloneLiveTasks.length) {
                          return _buildLiveTaskBubble(c, standaloneLiveTasks[index]);
                        }
                        final rec = filteredHistory[index - standaloneLiveTasks.length];
                        return _buildRecordBubble(
                          c,
                          rec,
                          liveTask: liveByRemoteId[rec.id],
                        );
                      },
                    ),
            ),

            // 3. Bottom Dock Zone (or Multi-Select Batch Delete Bar)
            if (_selectMode)
              Padding(
                padding: const EdgeInsets.fromLTRB(14, 6, 14, 12),
                child: Card(
                  margin: EdgeInsets.zero,
                  child: Padding(
                    padding: const EdgeInsets.all(10),
                    child: Row(
                      children: [
                        Expanded(
                          child: OutlinedButton(
                            style: OutlinedButton.styleFrom(
                              minimumSize: const Size(0, 42),
                              shape: RoundedRectangleBorder(
                                borderRadius: BorderRadius.circular(10),
                              ),
                            ),
                            onPressed: selectedItems.isEmpty
                                ? null
                                : () => _confirmBatchDelete(
                                      selectedItems,
                                      deleteLocalFiles: false,
                                    ),
                            child: Text(
                              selectedItems.isEmpty
                                  ? '仅删除记录'
                                  : '仅删记录 (${selectedItems.length})',
                              style: const TextStyle(
                                fontSize: 12.5,
                                fontWeight: FontWeight.w700,
                              ),
                            ),
                          ),
                        ),
                        const SizedBox(width: 8),
                        Expanded(
                          child: FilledButton(
                            style: FilledButton.styleFrom(
                              backgroundColor: c.danger,
                              foregroundColor: Colors.white,
                              minimumSize: const Size(0, 42),
                              shape: RoundedRectangleBorder(
                                borderRadius: BorderRadius.circular(10),
                              ),
                            ),
                            onPressed: selectedLocalPaths.isEmpty
                                ? null
                                : () => _confirmBatchDelete(
                                      selectedItems,
                                      deleteLocalFiles: true,
                                    ),
                            child: Text(
                              selectedLocalPaths.isEmpty
                                  ? '删记录和文件'
                                  : '删记录和文件 (${selectedLocalPaths.length})',
                              style: const TextStyle(
                                fontSize: 12.5,
                                fontWeight: FontWeight.w700,
                              ),
                            ),
                          ),
                        ),
                      ],
                    ),
                  ),
                ),
              )
            else
              Padding(
                padding: const EdgeInsets.fromLTRB(14, 4, 14, 10),
                child: Column(
                mainAxisSize: MainAxisSize.min,
                children: [
                  _buildClipboardCapsule(c, latestClip, clipHistory),
                  const SizedBox(height: 8),
                  Card(
                    margin: EdgeInsets.zero,
                    child: Padding(
                      padding: const EdgeInsets.all(10),
                      child: Column(
                        mainAxisSize: MainAxisSize.min,
                        children: [
                          Row(
                            children: [
                              _DockTile(
                                icon: Icons.photo_library_outlined,
                                label: '发照片',
                                bg: c.surfaceSoft,
                                fg: c.purple,
                                onTap: _pickPhotos,
                              ),
                              const SizedBox(width: 8),
                              _DockTile(
                                icon: Icons.folder_open_rounded,
                                label: '选文件',
                                bg: c.surfaceSoft,
                                fg: c.blue,
                                onTap: _pickFiles,
                              ),
                              const SizedBox(width: 8),
                              _DockTile(
                                icon: Icons.document_scanner_outlined,
                                label: '拍文档',
                                bg: c.surfaceSoft,
                                fg: c.mint,
                                onTap: _snapDocument,
                              ),
                              const SizedBox(width: 8),
                              _DockTile(
                                icon: Icons.qr_code_scanner_rounded,
                                label: '扫一扫',
                                bg: c.surfaceSoft,
                                fg: c.amber,
                                onTap: _scanToPc,
                              ),
                            ],
                          ),
                          const SizedBox(height: 8),
                          Container(
                            padding: const EdgeInsets.fromLTRB(12, 3, 5, 3),
                            decoration: BoxDecoration(
                              color: c.surfaceSoft,
                              borderRadius: BorderRadius.circular(11),
                            ),
                            child: Row(
                              children: [
                                Expanded(
                                  child: TextField(
                                    controller: _quickTextCtrl,
                                    focusNode: _quickTextFocus,
                                    onTapOutside: (_) => _quickTextFocus.unfocus(),
                                    style: TextStyle(fontSize: 13.5, color: c.text),
                                    textInputAction: TextInputAction.send,
                                    onSubmitted: (_) => _sendQuickText(),
                                    decoration: InputDecoration(
                                      hintText: '快捷发文本 / 链接到电脑...',
                                      hintStyle: TextStyle(fontSize: 13, color: c.dim),
                                      isDense: true,
                                      border: InputBorder.none,
                                      contentPadding: const EdgeInsets.symmetric(vertical: 8),
                                    ),
                                  ),
                                ),
                                const SizedBox(width: 6),
                                FilledButton(
                                  style: FilledButton.styleFrom(
                                    backgroundColor: c.blue,
                                    foregroundColor: Colors.white,
                                    minimumSize: const Size(56, 32),
                                    padding: const EdgeInsets.symmetric(horizontal: 14),
                                    shape: RoundedRectangleBorder(
                                      borderRadius: BorderRadius.circular(8),
                                    ),
                                    textStyle: const TextStyle(
                                      fontSize: 12.5,
                                      fontWeight: FontWeight.w700,
                                    ),
                                  ),
                                  onPressed: _sendQuickText,
                                  child: const Text('发送'),
                                ),
                              ],
                            ),
                          ),
                        ],
                      ),
                    ),
                  ),
                ],
              ),
            ),
          ],
        );
      },
    );
  }

  void _previewMemoryImage(Uint8List bytes) {
    showHubImageGallery(
      context: context,
      itemCount: 1,
      initialIndex: 0,
      imageBuilder: (_, _) => Image.memory(bytes, fit: BoxFit.contain),
      titleBuilder: (_) => '剪贴板图片',
      subtitleBuilder: (_) => '${formatBytes(bytes.length)} · 双击放大或下滑关闭',
      badgeTextBuilder: (_) => '电脑剪贴板',
      actionsBuilder: (ctx, _) => [
        HubGalleryAction(
          icon: Icons.download_rounded,
          label: '保存到相册',
          onTap: () {
            Navigator.of(ctx).pop();
            widget.controller.saveClipboardImage(bytes);
          },
        ),
      ],
    );
  }

  Widget _buildClipboardCapsule(
    MobileHubColors c,
    ClipboardEntry? latest,
    List<ClipboardEntry> history,
  ) {
    final latestPhone = history.where((e) => !e.isImage && e.source == 'phone').firstOrNull;
    final phoneText = widget.controller.phoneClipboardText.isNotEmpty
        ? widget.controller.phoneClipboardText
        : (latestPhone?.text ?? '');
    return Card(
      margin: EdgeInsets.zero,
      child: Padding(
        padding: const EdgeInsets.symmetric(horizontal: 10, vertical: 8),
        child: Column(
          children: [
            Row(
              children: [
                GestureDetector(
                  onTap: () {
                    widget.controller.refreshPhoneClipboard();
                    setState(() => _showClipDrawer = !_showClipDrawer);
                  },
                  child: Container(
                    padding: const EdgeInsets.symmetric(horizontal: 8, vertical: 4),
                    decoration: BoxDecoration(
                      color: c.mintSoft,
                      borderRadius: BorderRadius.circular(7),
                    ),
                    child: Text(
                      '手机剪贴板',
                      style: TextStyle(
                        fontSize: 11,
                        fontWeight: FontWeight.w700,
                        color: c.mint,
                      ),
                    ),
                  ),
                ),
                const SizedBox(width: 8),
                Expanded(
                  child: GestureDetector(
                    behavior: HitTestBehavior.opaque,
                    onTap: () {
                      widget.controller.refreshPhoneClipboard();
                      setState(() => _showClipDrawer = !_showClipDrawer);
                    },
                    child: phoneText.isEmpty
                        ? Text(
                            '复制文字后点击推送到电脑',
                            maxLines: 1,
                            overflow: TextOverflow.ellipsis,
                            style: TextStyle(fontSize: 12.5, color: c.dim),
                          )
                        : Text(
                            phoneText.replaceAll('\n', ' '),
                            maxLines: 1,
                            overflow: TextOverflow.ellipsis,
                            style: TextStyle(fontSize: 12.5, color: c.text),
                          ),
                  ),
                ),
                if (history.isNotEmpty) ...[
                  const SizedBox(width: 6),
                  InkWell(
                    borderRadius: BorderRadius.circular(7),
                    onTap: () => setState(() => _showClipDrawer = !_showClipDrawer),
                    child: Container(
                      height: 28,
                      padding: const EdgeInsets.symmetric(horizontal: 8),
                      alignment: Alignment.center,
                      decoration: BoxDecoration(
                        color: c.surfaceSoft,
                        borderRadius: BorderRadius.circular(7),
                        border: Border.all(color: c.border),
                      ),
                      child: Text(
                        _showClipDrawer ? '收起' : '历史 ${history.length}',
                        style: TextStyle(
                          fontSize: 11,
                          fontWeight: FontWeight.w700,
                          color: c.text,
                        ),
                      ),
                    ),
                  ),
                ],
                const SizedBox(width: 6),
                InkWell(
                  borderRadius: BorderRadius.circular(7),
                  onTap: () {
                    if (phoneText.isNotEmpty) {
                      widget.controller.copyTextToPhone(phoneText);
                    } else {
                      widget.controller.copyPcClipboardToPhone();
                    }
                  },
                  child: Container(
                    width: 48,
                    height: 28,
                    alignment: Alignment.center,
                    decoration: BoxDecoration(
                      color: c.surfacePill,
                      borderRadius: BorderRadius.circular(7),
                    ),
                    child: Text(
                      '复制',
                      style: TextStyle(
                        fontSize: 11.5,
                        fontWeight: FontWeight.w700,
                        color: c.blue,
                      ),
                    ),
                  ),
                ),
                const SizedBox(width: 6),
                InkWell(
                  borderRadius: BorderRadius.circular(7),
                  onTap: () {
                    if (!_ensureConnected()) return;
                    widget.controller.pushClipboardToPc();
                  },
                  child: Container(
                    width: 48,
                    height: 28,
                    alignment: Alignment.center,
                    decoration: BoxDecoration(
                      color: c.blue,
                      borderRadius: BorderRadius.circular(7),
                    ),
                    child: const Text(
                      '推送',
                      style: TextStyle(
                        fontSize: 11.5,
                        fontWeight: FontWeight.w700,
                        color: Colors.white,
                      ),
                    ),
                  ),
                ),
              ],
            ),
            if (_showClipDrawer) ...[
              const SizedBox(height: 8),
              Divider(height: 1, color: c.border),
              const SizedBox(height: 8),
              if (history.isEmpty)
                Padding(
                  padding: const EdgeInsets.symmetric(vertical: 6),
                  child: Text(
                    '暂无剪贴板历史，手机推送或电脑复制后保留最近 5 条',
                    style: TextStyle(fontSize: 12, color: c.dim),
                  ),
                )
              else
                for (final entry in history)
                  Container(
                    margin: const EdgeInsets.only(bottom: 6),
                    padding: const EdgeInsets.symmetric(horizontal: 8, vertical: 6),
                    decoration: BoxDecoration(
                      color: c.surfaceSoft,
                      borderRadius: BorderRadius.circular(8),
                    ),
                    child: Row(
                      children: [
                        Container(
                          padding: const EdgeInsets.symmetric(horizontal: 5, vertical: 2),
                          decoration: BoxDecoration(
                            color: entry.source == 'pc' ? c.surfacePill : c.mintSoft,
                            borderRadius: BorderRadius.circular(5),
                          ),
                          child: Text(
                            entry.source == 'pc' ? '电脑' : '手机',
                            style: TextStyle(
                              fontSize: 10,
                              fontWeight: FontWeight.w700,
                              color: entry.source == 'pc' ? c.blue : c.mint,
                            ),
                          ),
                        ),
                        const SizedBox(width: 7),
                        Expanded(
                          child: entry.isImage
                              ? GestureDetector(
                                  onTap: () => _previewMemoryImage(entry.imageBytes!),
                                  child: Row(
                                    children: [
                                      ClipRRect(
                                        borderRadius: BorderRadius.circular(5),
                                        child: Image.memory(
                                          entry.imageBytes!,
                                          width: 42,
                                          height: 28,
                                          fit: BoxFit.cover,
                                        ),
                                      ),
                                      const SizedBox(width: 7),
                                      Expanded(
                                        child: Text(
                                          '电脑截图 · ${formatBytes(entry.imageBytes!.length)}',
                                          maxLines: 1,
                                          overflow: TextOverflow.ellipsis,
                                          style: TextStyle(fontSize: 12, color: c.text),
                                        ),
                                      ),
                                    ],
                                  ),
                                )
                              : Text(
                                  entry.text.replaceAll('\n', ' '),
                                  maxLines: 1,
                                  overflow: TextOverflow.ellipsis,
                                  style: TextStyle(fontSize: 12, color: c.text),
                                ),
                        ),
                        if (entry.isImage) ...[
                          const SizedBox(width: 6),
                          InkWell(
                            borderRadius: BorderRadius.circular(6),
                            onTap: () => widget.controller.saveClipboardImage(entry.imageBytes!),
                            child: Container(
                              padding: const EdgeInsets.symmetric(horizontal: 8, vertical: 4),
                              decoration: BoxDecoration(
                                color: c.surfacePill,
                                borderRadius: BorderRadius.circular(6),
                              ),
                              child: Text(
                                '保存',
                                style: TextStyle(
                                  fontSize: 10.5,
                                  fontWeight: FontWeight.w700,
                                  color: c.blue,
                                ),
                              ),
                            ),
                          ),
                        ] else ...[
                          const SizedBox(width: 6),
                          InkWell(
                            borderRadius: BorderRadius.circular(6),
                            onTap: () => widget.controller.copyTextToPhone(entry.text),
                            child: Container(
                              padding: const EdgeInsets.symmetric(horizontal: 7, vertical: 4),
                              decoration: BoxDecoration(
                                color: c.surfacePill,
                                borderRadius: BorderRadius.circular(6),
                              ),
                              child: Text(
                                '复制',
                                style: TextStyle(
                                  fontSize: 10.5,
                                  fontWeight: FontWeight.w700,
                                  color: c.blue,
                                ),
                              ),
                            ),
                          ),
                          const SizedBox(width: 5),
                          InkWell(
                            borderRadius: BorderRadius.circular(6),
                            onTap: () {
                              if (!_ensureConnected()) return;
                              widget.controller.pushClipboardToPc(
                                overrideText: entry.text,
                              );
                            },
                            child: Container(
                              padding: const EdgeInsets.symmetric(horizontal: 7, vertical: 4),
                              decoration: BoxDecoration(
                                color: c.blue,
                                borderRadius: BorderRadius.circular(6),
                              ),
                              child: const Text(
                                '推送',
                                style: TextStyle(
                                  fontSize: 10.5,
                                  fontWeight: FontWeight.w700,
                                  color: Colors.white,
                                ),
                              ),
                            ),
                          ),
                        ],
                      ],
                    ),
                  ),
              Row(
                children: [
                  Expanded(
                    child: Text(
                      '手机推送后自动粘贴到电脑光标处',
                      style: TextStyle(fontSize: 12, color: c.dim),
                    ),
                  ),
                  Switch.adaptive(
                    value: widget.controller.autoPasteClipboard,
                    activeTrackColor: c.blue,
                    onChanged: widget.controller.setAutoPasteClipboard,
                  ),
                ],
              ),
            ],
          ],
        ),
      ),
    );
  }

  Widget _buildLiveTaskBubble(MobileHubColors c, TransferTask task) {
    final isMe = task.direction == 'phone_to_pc';
    final failed = task.status == TransferTaskStatus.failed;
    final pct = (task.fraction * 100).round();
    final note = (task.note ?? '').trim();
    final speed = task.bytesPerSec > 0 ? '${formatBytes(task.bytesPerSec.round())}/s' : '';
    final statusLabel = switch (task.status) {
      TransferTaskStatus.queued => isMe ? '等待发送…' : '等待接收…',
      TransferTaskStatus.transferring => note.isNotEmpty
          ? '${isMe ? "正在发送" : "正在接收"} $pct% · $note'
          : '${isMe ? "正在发送" : "正在接收"} $pct%${speed.isNotEmpty ? " · $speed" : ""}',
      TransferTaskStatus.failed => isMe ? '发送失败' : '接收中断',
      TransferTaskStatus.completed => '已完成',
    };

    return Padding(
      padding: const EdgeInsets.only(bottom: 10),
      child: Column(
        crossAxisAlignment: isMe ? CrossAxisAlignment.end : CrossAxisAlignment.start,
        children: [
          Padding(
            padding: const EdgeInsets.symmetric(horizontal: 4, vertical: 2),
            child: Text(
              '${isMe ? "手机发出" : "电脑发来"} · $statusLabel',
              style: TextStyle(
                fontSize: 11,
                fontWeight: FontWeight.w600,
                color: failed ? c.danger : c.blue,
              ),
            ),
          ),
          ConstrainedBox(
            constraints: BoxConstraints(
              maxWidth: MediaQuery.of(context).size.width * 0.84,
            ),
            child: Container(
              padding: const EdgeInsets.all(10),
              decoration: BoxDecoration(
                color: c.surface,
                borderRadius: BorderRadius.only(
                  topLeft: const Radius.circular(14),
                  topRight: const Radius.circular(14),
                  bottomLeft: Radius.circular(isMe ? 14 : 4),
                  bottomRight: Radius.circular(isMe ? 4 : 14),
                ),
                border: Border.all(color: failed ? c.danger : c.blue.withValues(alpha: 0.45)),
              ),
              child: Stack(
                children: [
                  Padding(
                    padding: const EdgeInsets.only(bottom: 13),
                    child: Row(
                      mainAxisSize: MainAxisSize.min,
                      children: [
                        FileTypeIcon(
                          fileName: task.name,
                          source: task.source,
                          size: 40,
                          localPath: task.localPath,
                          remoteThumbUrl:
                              widget.controller.resolveRemoteThumbUrl(task.thumbUrl),
                          memoryThumbBytes: task.remoteId.isNotEmpty
                              ? widget.controller.getCloudThumbBytes(task.remoteId)
                              : null,
                          authHeaders: widget.controller.authHeaders,
                        ),
                        const SizedBox(width: 10),
                        Flexible(
                          child: Column(
                            crossAxisAlignment: CrossAxisAlignment.start,
                            children: [
                              Text(
                                task.name,
                                maxLines: 1,
                                overflow: TextOverflow.ellipsis,
                                style: TextStyle(
                                  fontSize: 13,
                                  fontWeight: FontWeight.w700,
                                  color: c.text,
                                ),
                              ),
                              const SizedBox(height: 2),
                              Text(
                                '${formatBytes(task.transferredBytes)} / ${formatBytes(task.totalBytes)}',
                                style: TextStyle(fontSize: 11, color: c.dim),
                              ),
                            ],
                          ),
                        ),
                        if (failed)
                          IconButton(
                            visualDensity: VisualDensity.compact,
                            onPressed: () =>
                                widget.controller.dismissTransferTask(task.id),
                            icon: Icon(Icons.close_rounded, size: 17, color: c.dim),
                          )
                        else if (task.status == TransferTaskStatus.queued ||
                            task.status == TransferTaskStatus.transferring) ...[
                          const SizedBox(width: 8),
                          InkWell(
                            borderRadius: BorderRadius.circular(7),
                            onTap: () => widget.controller.cancelTransferTask(task.id),
                            child: Container(
                              padding: const EdgeInsets.symmetric(horizontal: 9, vertical: 5),
                              decoration: BoxDecoration(
                                color: c.dangerSoft,
                                borderRadius: BorderRadius.circular(7),
                              ),
                              child: Text(
                                '取消',
                                style: TextStyle(
                                  fontSize: 11.5,
                                  fontWeight: FontWeight.w700,
                                  color: c.danger,
                                ),
                              ),
                            ),
                          ),
                        ],
                      ],
                    ),
                  ),
                  Positioned(
                    left: 0,
                    right: 0,
                    bottom: 0,
                    child: ClipRRect(
                      borderRadius: BorderRadius.circular(99),
                      child: LinearProgressIndicator(
                        value: task.status == TransferTaskStatus.queued
                            ? null
                            : task.fraction,
                        minHeight: 5,
                        backgroundColor: c.border,
                        valueColor: AlwaysStoppedAnimation<Color>(
                          failed ? c.danger : c.blue,
                        ),
                      ),
                    ),
                  ),
                ],
              ),
            ),
          ),
        ],
      ),
    );
  }

  Widget _buildRecordBubble(
    MobileHubColors c,
    TransferRecord item, {
    TransferTask? liveTask,
  }) {
    final isMe = item.direction == 'phone_to_pc';
    final clock = _formatClock(item.timestamp);
    final maxBubbleWidth = MediaQuery.of(context).size.width * 0.84;

    // When this record currently has an active or failed transfer task, render progress IN-PLACE
    if (liveTask != null) {
      final failed = liveTask.status == TransferTaskStatus.failed;
      final pct = (liveTask.fraction * 100).round();
      final note = (liveTask.note ?? '').trim();
      final speed = liveTask.bytesPerSec > 0
          ? '${formatBytes(liveTask.bytesPerSec.round())}/s'
          : '';
      final statusLabel = switch (liveTask.status) {
        TransferTaskStatus.queued => isMe ? '等待发送…' : '等待接收…',
        TransferTaskStatus.transferring => note.isNotEmpty
            ? '${isMe ? "正在发送" : "正在接收"} $pct% · $note'
            : '${isMe ? "正在发送" : "正在接收"} $pct%${speed.isNotEmpty ? " · $speed" : ""}',
        TransferTaskStatus.failed => isMe ? '发送失败' : '接收中断',
        TransferTaskStatus.completed => '已完成',
      };
      final isRetrying = !failed && note.isNotEmpty;
      return Padding(
        padding: const EdgeInsets.only(bottom: 10),
        child: Column(
          crossAxisAlignment: isMe ? CrossAxisAlignment.end : CrossAxisAlignment.start,
          children: [
            Padding(
              padding: const EdgeInsets.symmetric(horizontal: 4, vertical: 2),
              child: Text(
                '${isMe ? "发给电脑" : "电脑发来"} · $statusLabel',
                style: TextStyle(
                  fontSize: 11,
                  fontWeight: FontWeight.w600,
                  color: failed ? c.danger : (isRetrying ? c.amber : c.blue),
                ),
              ),
            ),
            ConstrainedBox(
              constraints: BoxConstraints(maxWidth: maxBubbleWidth),
              child: Container(
                padding: const EdgeInsets.all(10),
                decoration: BoxDecoration(
                  color: c.surface,
                  borderRadius: BorderRadius.only(
                    topLeft: const Radius.circular(14),
                    topRight: const Radius.circular(14),
                    bottomLeft: Radius.circular(isMe ? 14 : 4),
                    bottomRight: Radius.circular(isMe ? 4 : 14),
                  ),
                  border: Border.all(
                    color: failed
                        ? c.danger
                        : (isRetrying ? c.amber.withValues(alpha: 0.65) : c.blue.withValues(alpha: 0.45)),
                  ),
                ),
                child: Stack(
                  children: [
                    Padding(
                      padding: const EdgeInsets.only(bottom: 13),
                      child: Row(
                        mainAxisSize: MainAxisSize.min,
                        children: [
                          FileTypeIcon(
                            fileName: item.name,
                            source: item.source,
                            size: 40,
                            localPath: item.localPath,
                            remoteThumbUrl:
                                widget.controller.resolveRemoteThumbUrl(item.thumbUrl),
                            memoryThumbBytes:
                                widget.controller.getCloudThumbBytes(item.id),
                            authHeaders: widget.controller.authHeaders,
                          ),
                          const SizedBox(width: 10),
                          Flexible(
                            child: Column(
                              crossAxisAlignment: CrossAxisAlignment.start,
                              children: [
                                Text(
                                  item.name,
                                  maxLines: 1,
                                  overflow: TextOverflow.ellipsis,
                                  style: TextStyle(
                                    fontSize: 13,
                                    fontWeight: FontWeight.w700,
                                    color: c.text,
                                  ),
                                ),
                                const SizedBox(height: 2),
                                Text(
                                  '${formatBytes(liveTask.transferredBytes)} / ${formatBytes(liveTask.totalBytes)}',
                                  style: TextStyle(fontSize: 11, color: c.dim),
                                ),
                              ],
                            ),
                          ),
                          if (failed) ...[
                            if (!isMe && item.downloadUrl.isNotEmpty) ...[
                              const SizedBox(width: 8),
                              InkWell(
                                borderRadius: BorderRadius.circular(7),
                                onTap: () => widget.controller.downloadTransfer(item),
                                child: Container(
                                  padding: const EdgeInsets.symmetric(
                                    horizontal: 9,
                                    vertical: 5,
                                  ),
                                  decoration: BoxDecoration(
                                    color: c.surfacePill,
                                    borderRadius: BorderRadius.circular(7),
                                  ),
                                  child: Text(
                                    liveTask.transferredBytes > 0 ? '继续下载' : '重试',
                                    style: TextStyle(
                                      fontSize: 11.5,
                                      fontWeight: FontWeight.w700,
                                      color: c.blue,
                                    ),
                                  ),
                                ),
                              ),
                            ],
                            IconButton(
                              visualDensity: VisualDensity.compact,
                              onPressed: () =>
                                  widget.controller.dismissTransferTask(liveTask.id),
                              icon: Icon(Icons.close_rounded, size: 17, color: c.dim),
                            ),
                          ] else ...[
                            const SizedBox(width: 8),
                            InkWell(
                              borderRadius: BorderRadius.circular(7),
                              onTap: () =>
                                  widget.controller.cancelTransferTask(liveTask.id),
                              child: Container(
                                padding: const EdgeInsets.symmetric(
                                  horizontal: 9,
                                  vertical: 5,
                                ),
                                decoration: BoxDecoration(
                                  color: c.dangerSoft,
                                  borderRadius: BorderRadius.circular(7),
                                ),
                                child: Text(
                                  '取消',
                                  style: TextStyle(
                                    fontSize: 11.5,
                                    fontWeight: FontWeight.w700,
                                    color: c.danger,
                                  ),
                                ),
                              ),
                            ),
                          ],
                        ],
                      ),
                    ),
                    Positioned(
                      left: 0,
                      right: 0,
                      bottom: 0,
                      child: ClipRRect(
                        borderRadius: BorderRadius.circular(99),
                        child: LinearProgressIndicator(
                          value: liveTask.status == TransferTaskStatus.queued
                              ? null
                              : liveTask.fraction,
                          minHeight: 5,
                          backgroundColor: c.border,
                          valueColor: AlwaysStoppedAnimation<Color>(
                            failed ? c.danger : (isRetrying ? c.amber : c.blue),
                          ),
                        ),
                      ),
                    ),
                  ],
                ),
              ),
            ),
          ],
        ),
      );
    }

    // Text / Link Chat Bubble
    Widget wrapSelectable(Widget bubbleCol) {
      if (!_selectMode) return bubbleCol;
      final selected = _selectedIds.contains(item.id);
      return InkWell(
        borderRadius: BorderRadius.circular(12),
        onTap: () => _toggleSelected(item.id),
        child: Container(
          margin: const EdgeInsets.only(bottom: 6),
          padding: const EdgeInsets.symmetric(horizontal: 6, vertical: 4),
          decoration: BoxDecoration(
            color: selected ? c.surfacePill.withValues(alpha: 0.45) : Colors.transparent,
            borderRadius: BorderRadius.circular(12),
          ),
          child: Row(
            crossAxisAlignment: CrossAxisAlignment.center,
            children: [
              Padding(
                padding: const EdgeInsets.only(right: 8),
                child: Icon(
                  selected
                      ? Icons.check_circle_rounded
                      : Icons.radio_button_unchecked_rounded,
                  size: 22,
                  color: selected ? c.blue : c.dim,
                ),
              ),
              Expanded(child: bubbleCol),
            ],
          ),
        ),
      );
    }

    final effectiveMaxWidth = _selectMode ? maxBubbleWidth - 36 : maxBubbleWidth;

    if (item.source == 'text') {
      final isUrl = item.name.startsWith('http://') || item.name.startsWith('https://');
      return wrapSelectable(Padding(
        padding: EdgeInsets.only(bottom: _selectMode ? 0 : 10),
        child: Column(
          crossAxisAlignment: isMe ? CrossAxisAlignment.end : CrossAxisAlignment.start,
          children: [
            Padding(
              padding: const EdgeInsets.symmetric(horizontal: 4, vertical: 2),
              child: Text(
                '${isMe ? "发给电脑" : "电脑发来"} · $clock',
                style: TextStyle(fontSize: 10.5, color: c.dim),
              ),
            ),
            ConstrainedBox(
              constraints: BoxConstraints(maxWidth: effectiveMaxWidth),
              child: InkWell(
                borderRadius: BorderRadius.circular(14),
                onTap: _selectMode
                    ? () => _toggleSelected(item.id)
                    : () => widget.controller.copyTextToPhone(item.name),
                onLongPress: _selectMode ? null : () => _showTextActions(item),
                child: Container(
                  padding: const EdgeInsets.symmetric(horizontal: 12, vertical: 9),
                  decoration: BoxDecoration(
                    color: isMe ? c.blue : c.surface,
                    borderRadius: BorderRadius.only(
                      topLeft: const Radius.circular(14),
                      topRight: const Radius.circular(14),
                      bottomLeft: Radius.circular(isMe ? 14 : 4),
                      bottomRight: Radius.circular(isMe ? 4 : 14),
                    ),
                    border: isMe ? null : Border.all(color: c.border),
                  ),
                  child: Column(
                    crossAxisAlignment: CrossAxisAlignment.start,
                    children: [
                      Text(
                        item.name,
                        style: TextStyle(
                          fontSize: 13.5,
                          height: 1.4,
                          color: isMe ? Colors.white : c.text,
                        ),
                      ),
                      if (!_selectMode) ...[
                        const SizedBox(height: 5),
                        Row(
                          mainAxisSize: MainAxisSize.min,
                          children: [
                            Icon(
                              Icons.copy_rounded,
                              size: 12,
                              color: isMe ? Colors.white70 : c.dim,
                            ),
                            const SizedBox(width: 4),
                            Text(
                              '点按复制 · 长按更多',
                              style: TextStyle(
                                fontSize: 10.5,
                                color: isMe ? Colors.white70 : c.dim,
                              ),
                            ),
                            if (isUrl) ...[
                              const SizedBox(width: 10),
                              GestureDetector(
                                onTap: () => widget.controller.openExternalUrl(item.name),
                                child: Text(
                                  '手机打开',
                                  style: TextStyle(
                                    fontSize: 10.5,
                                    fontWeight: FontWeight.w700,
                                    color: isMe ? Colors.white : c.mint,
                                    decoration: TextDecoration.underline,
                                  ),
                                ),
                              ),
                              const SizedBox(width: 10),
                              GestureDetector(
                                onTap: () => widget.controller.pushClipboardToPc(
                                  overrideText: item.name,
                                  openUrl: true,
                                ),
                                child: Text(
                                  '电脑打开',
                                  style: TextStyle(
                                    fontSize: 10.5,
                                    fontWeight: FontWeight.w700,
                                    color: isMe ? Colors.white : c.blue,
                                    decoration: TextDecoration.underline,
                                  ),
                                ),
                              ),
                            ],
                          ],
                        ),
                      ],
                    ],
                  ),
                ),
              ),
            ),
          ],
        ),
      ));
    }

    // Image Preview Bubble (low-memory thumbnail / downsampled preview)
    final isImage = FileTypeIcon.isImageType(item.name, item.mime, item.source);
    final hasLocal = _hasLocalFile(item.localPath);
    final hasDiskImg = _hasReadableDiskFile(item.localPath);
    final remoteThumb = widget.controller.resolveRemoteThumbUrl(item.thumbUrl);
    final cloudThumb = widget.controller.getCloudThumbBytes(item.id);
    if (isImage && !hasDiskImg && widget.controller.isCloudConnected && cloudThumb == null) {
      widget.controller.ensureCloudThumb(item);
    }
    if (isImage && (hasDiskImg || remoteThumb != null || cloudThumb != null || (widget.controller.isCloudConnected && item.thumbUrl.isNotEmpty))) {
      final decodeW = (216 * MediaQuery.devicePixelRatioOf(context)).round().clamp(480, 760);
      return wrapSelectable(Padding(
        padding: EdgeInsets.only(bottom: _selectMode ? 0 : 10),
        child: Column(
          crossAxisAlignment: isMe ? CrossAxisAlignment.end : CrossAxisAlignment.start,
          children: [
            Padding(
              padding: const EdgeInsets.symmetric(horizontal: 4, vertical: 2),
              child: Text(
                '${isMe ? "发给电脑" : "电脑发来"} · $clock · ${formatBytes(item.size)}',
                style: TextStyle(fontSize: 10.5, color: c.dim),
              ),
            ),
            GestureDetector(
              onTap: _selectMode
                  ? () => _toggleSelected(item.id)
                  : () => _previewPhoto(item),
              onLongPress: _selectMode ? null : () => _showFileActions(item),
              child: Container(
                width: 216,
                height: 144,
                decoration: BoxDecoration(
                  color: c.surfaceSoft,
                  borderRadius: BorderRadius.only(
                    topLeft: const Radius.circular(14),
                    topRight: const Radius.circular(14),
                    bottomLeft: Radius.circular(isMe ? 14 : 4),
                    bottomRight: Radius.circular(isMe ? 4 : 14),
                  ),
                ),
                foregroundDecoration: BoxDecoration(
                  borderRadius: BorderRadius.only(
                    topLeft: const Radius.circular(14),
                    topRight: const Radius.circular(14),
                    bottomLeft: Radius.circular(isMe ? 14 : 4),
                    bottomRight: Radius.circular(isMe ? 4 : 14),
                  ),
                  border: Border.all(color: c.border, width: 1),
                ),
                child: ClipRRect(
                  borderRadius: BorderRadius.only(
                    topLeft: const Radius.circular(13.5),
                    topRight: const Radius.circular(13.5),
                    bottomLeft: Radius.circular(isMe ? 13.5 : 3.5),
                    bottomRight: Radius.circular(isMe ? 3.5 : 13.5),
                  ),
                  child: Stack(
                  fit: StackFit.expand,
                  children: [
                    if (hasDiskImg)
                      Image.file(
                        File(item.localPath!),
                        fit: BoxFit.cover,
                        cacheWidth: decodeW,
                        filterQuality: FilterQuality.medium,
                        errorBuilder: (_, __, ___) => Center(
                          child: FileTypeIcon(
                            fileName: item.name,
                            source: item.source,
                            size: 44,
                          ),
                        ),
                      )
                    else if (cloudThumb != null)
                      Image.memory(
                        cloudThumb,
                        fit: BoxFit.cover,
                        cacheWidth: decodeW,
                        filterQuality: FilterQuality.medium,
                        errorBuilder: (_, __, ___) => Center(
                          child: FileTypeIcon(
                            fileName: item.name,
                            source: item.source,
                            size: 44,
                          ),
                        ),
                      )
                    else if (remoteThumb != null)
                      Image.network(
                        remoteThumb,
                        headers: widget.controller.authHeaders,
                        fit: BoxFit.cover,
                        cacheWidth: decodeW,
                        filterQuality: FilterQuality.medium,
                        errorBuilder: (_, __, ___) => Center(
                          child: FileTypeIcon(
                            fileName: item.name,
                            source: item.source,
                            size: 44,
                          ),
                        ),
                      )
                    else
                      Center(
                        child: FileTypeIcon(
                          fileName: item.name,
                          source: item.source,
                          size: 44,
                        ),
                      ),
                    Positioned(
                      left: 0,
                      right: 0,
                      bottom: 0,
                      child: Container(
                        padding: const EdgeInsets.symmetric(horizontal: 8, vertical: 5),
                        decoration: const BoxDecoration(
                          gradient: LinearGradient(
                            begin: Alignment.topCenter,
                            end: Alignment.bottomCenter,
                            colors: [Colors.transparent, Colors.black54],
                          ),
                        ),
                        child: Row(
                          children: [
                            Expanded(
                              child: Text(
                                item.name,
                                maxLines: 1,
                                overflow: TextOverflow.ellipsis,
                                style: const TextStyle(
                                  fontSize: 11,
                                  fontWeight: FontWeight.w600,
                                  color: Colors.white,
                                ),
                              ),
                            ),
                            const SizedBox(width: 6),
                            Text(
                              isMe ? '已达电脑' : (hasLocal ? '已保存' : '点击看图'),
                              style: const TextStyle(
                                fontSize: 10,
                                color: Colors.white70,
                              ),
                            ),
                          ],
                        ),
                      ),
                    ),
                  ],
                ),
                ),
              ),
            ),
          ],
        ),
      ));
    }

    // General File Card Bubble
    final isDark = Theme.of(context).brightness == Brightness.dark;
    final spec = FileTypeIcon.resolve(item.name, item.mime, item.source, c, isDark);
    return wrapSelectable(Padding(
      padding: EdgeInsets.only(bottom: _selectMode ? 0 : 10),
      child: Column(
        crossAxisAlignment: isMe ? CrossAxisAlignment.end : CrossAxisAlignment.start,
        children: [
          Padding(
            padding: const EdgeInsets.symmetric(horizontal: 4, vertical: 2),
            child: Text(
              '${isMe ? "发给电脑" : "电脑发来"} · $clock',
              style: TextStyle(fontSize: 10.5, color: c.dim),
            ),
          ),
          ConstrainedBox(
            constraints: BoxConstraints(maxWidth: effectiveMaxWidth),
            child: InkWell(
              borderRadius: BorderRadius.only(
                topLeft: const Radius.circular(14),
                topRight: const Radius.circular(14),
                bottomLeft: Radius.circular(isMe ? 14 : 4),
                bottomRight: Radius.circular(isMe ? 4 : 14),
              ),
              onTap: _selectMode
                  ? () => _toggleSelected(item.id)
                  : () => widget.controller.openTransferFile(item),
              onLongPress: _selectMode ? null : () => _showFileActions(item),
              child: Container(
                padding: const EdgeInsets.all(10),
                decoration: BoxDecoration(
                  color: isMe ? c.surfacePill.withValues(alpha: 0.55) : c.surface,
                  borderRadius: BorderRadius.only(
                    topLeft: const Radius.circular(14),
                    topRight: const Radius.circular(14),
                    bottomLeft: Radius.circular(isMe ? 14 : 4),
                    bottomRight: Radius.circular(isMe ? 4 : 14),
                  ),
                  border: Border.all(
                    color: isMe ? c.blue.withValues(alpha: 0.25) : c.border,
                  ),
                ),
                child: Row(
                  mainAxisSize: MainAxisSize.min,
                  children: [
                    FileTypeIcon(
                      fileName: item.name,
                      source: item.source,
                      size: 40,
                      localPath: item.localPath,
                      remoteThumbUrl: remoteThumb,
                      memoryThumbBytes: cloudThumb,
                      authHeaders: widget.controller.authHeaders,
                    ),
                    const SizedBox(width: 10),
                    Flexible(
                      child: Column(
                        crossAxisAlignment: CrossAxisAlignment.start,
                        children: [
                          Text(
                            item.name,
                            maxLines: 1,
                            overflow: TextOverflow.ellipsis,
                            style: TextStyle(
                              fontSize: 13,
                              fontWeight: FontWeight.w700,
                              color: c.text,
                            ),
                          ),
                          const SizedBox(height: 2),
                          Text(
                            '${spec.tag} · ${formatBytes(item.size)} · ${isMe ? "已达电脑" : (hasLocal ? "已保存" : "待下载")}',
                            style: TextStyle(fontSize: 11, color: c.dim),
                          ),
                        ],
                      ),
                    ),
                    if (!_selectMode && hasLocal) ...[
                      const SizedBox(width: 8),
                      InkWell(
                        borderRadius: BorderRadius.circular(7),
                        onTap: () => widget.controller.openTransferFile(item),
                        child: Container(
                          padding: const EdgeInsets.symmetric(horizontal: 9, vertical: 5),
                          decoration: BoxDecoration(
                            color: c.surfacePill,
                            borderRadius: BorderRadius.circular(7),
                          ),
                          child: Text(
                            '打开',
                            style: TextStyle(
                              fontSize: 11.5,
                              fontWeight: FontWeight.w700,
                              color: c.blue,
                            ),
                          ),
                        ),
                      ),
                      const SizedBox(width: 5),
                      InkWell(
                        borderRadius: BorderRadius.circular(7),
                        onTap: () => _confirmDeleteRecord(item),
                        child: Container(
                          width: 28,
                          height: 28,
                          alignment: Alignment.center,
                          decoration: BoxDecoration(
                            color: c.dangerSoft,
                            borderRadius: BorderRadius.circular(7),
                          ),
                          child: Icon(
                            Icons.delete_outline_rounded,
                            size: 16,
                            color: c.danger,
                          ),
                        ),
                      ),
                    ] else if (!_selectMode && !isMe && item.downloadUrl.isNotEmpty) ...[
                      const SizedBox(width: 8),
                      InkWell(
                        borderRadius: BorderRadius.circular(7),
                        onTap: () => widget.controller.downloadTransfer(item),
                        child: Container(
                          padding: const EdgeInsets.symmetric(horizontal: 9, vertical: 5),
                          decoration: BoxDecoration(
                            color: c.surfacePill,
                            borderRadius: BorderRadius.circular(7),
                          ),
                          child: Text(
                            '下载',
                            style: TextStyle(
                              fontSize: 11.5,
                              fontWeight: FontWeight.w700,
                              color: c.blue,
                            ),
                          ),
                        ),
                      ),
                    ],
                  ],
                ),
              ),
            ),
          ),
        ],
      ),
    ));
  }
}

class _DockTile extends StatelessWidget {
  const _DockTile({
    required this.icon,
    required this.label,
    required this.bg,
    required this.fg,
    required this.onTap,
  });

  final IconData icon;
  final String label;
  final Color bg;
  final Color fg;
  final VoidCallback onTap;

  @override
  Widget build(BuildContext context) {
    final c = context.hubColors;
    return Expanded(
      child: InkWell(
        borderRadius: BorderRadius.circular(11),
        onTap: onTap,
        child: Container(
          padding: const EdgeInsets.symmetric(vertical: 11, horizontal: 4),
          decoration: BoxDecoration(
            color: bg,
            borderRadius: BorderRadius.circular(11),
          ),
          child: Column(
            children: [
              Icon(icon, color: fg, size: 22),
              const SizedBox(height: 5),
              Text(
                label,
                style: TextStyle(
                  fontSize: 11.5,
                  fontWeight: FontWeight.w600,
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

class _ReceiveModeOptionCard extends StatelessWidget {
  const _ReceiveModeOptionCard({
    required this.title,
    required this.subtitle,
    required this.icon,
    required this.selected,
    required this.onTap,
  });

  final String title;
  final String subtitle;
  final IconData icon;
  final bool selected;
  final VoidCallback onTap;

  @override
  Widget build(BuildContext context) {
    final c = context.hubColors;
    return Material(
      color: selected ? c.surfacePill.withValues(alpha: 0.65) : c.surfaceSoft,
      borderRadius: BorderRadius.circular(12),
      child: InkWell(
        borderRadius: BorderRadius.circular(12),
        onTap: onTap,
        child: Container(
          padding: const EdgeInsets.symmetric(horizontal: 12, vertical: 11),
          decoration: BoxDecoration(
            borderRadius: BorderRadius.circular(12),
            border: Border.all(
              color: selected ? c.blue : c.borderSoft,
              width: selected ? 1.4 : 1,
            ),
          ),
          child: Row(
            children: [
              Container(
                width: 34,
                height: 34,
                decoration: BoxDecoration(
                  color: selected ? c.blue.withValues(alpha: 0.14) : c.surface,
                  borderRadius: BorderRadius.circular(9),
                ),
                child: Icon(icon, size: 18, color: selected ? c.blue : c.dim),
              ),
              const SizedBox(width: 10),
              Expanded(
                child: Column(
                  crossAxisAlignment: CrossAxisAlignment.start,
                  children: [
                    Text(
                      title,
                      style: TextStyle(
                        fontSize: 13.5,
                        fontWeight: FontWeight.w800,
                        color: selected ? c.blue : c.text,
                      ),
                    ),
                    const SizedBox(height: 2),
                    Text(
                      subtitle,
                      style: TextStyle(fontSize: 11.5, height: 1.35, color: c.dim),
                    ),
                  ],
                ),
              ),
              const SizedBox(width: 8),
              Icon(
                selected ? Icons.check_circle_rounded : Icons.radio_button_unchecked_rounded,
                size: 20,
                color: selected ? c.blue : c.dim.withValues(alpha: 0.55),
              ),
            ],
          ),
        ),
      ),
    );
  }
}

class _FilterChip extends StatelessWidget {
  const _FilterChip({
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
    return GestureDetector(
      onTap: onTap,
      child: Container(
        padding: const EdgeInsets.symmetric(horizontal: 8, vertical: 4),
        decoration: BoxDecoration(
          color: selected ? c.surfacePill : c.surfaceSoft,
          borderRadius: BorderRadius.circular(999),
        ),
        child: Text(
          label,
          style: TextStyle(
            fontSize: 11,
            fontWeight: selected ? FontWeight.w700 : FontWeight.w500,
            color: selected ? c.blue : c.dim,
          ),
        ),
      ),
    );
  }
}
