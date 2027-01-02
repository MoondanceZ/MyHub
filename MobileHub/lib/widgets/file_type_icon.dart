import 'dart:io';
import 'dart:typed_data';

import 'package:flutter/material.dart';

import '../theme/app_theme.dart';

class FileTypeIcon extends StatelessWidget {
  const FileTypeIcon({
    super.key,
    required this.fileName,
    this.mime = '',
    this.source = 'file',
    this.size = 34,
    this.localPath,
    this.remoteThumbUrl,
    this.memoryThumbBytes,
    this.authHeaders = const {},
  });

  final String fileName;
  final String mime;
  final String source;
  final double size;
  final String? localPath;
  final String? remoteThumbUrl;
  final Uint8List? memoryThumbBytes;
  final Map<String, String> authHeaders;

  static const int _thumbDecodePx = 160;

  static bool isImageType(String fileName, String mime, String source) {
    final lower = fileName.toLowerCase();
    final dot = lower.lastIndexOf('.');
    final ext = dot >= 0 ? lower.substring(dot + 1) : '';
    final m = mime.toLowerCase();
    return source == 'screenshot' ||
        source == 'photo' ||
        m.startsWith('image/') ||
        const {'png', 'jpg', 'jpeg', 'webp', 'gif', 'bmp', 'heic', 'heif'}.contains(ext);
  }

  static ({IconData icon, Color bg, Color fg, String tag}) resolve(
    String fileName,
    String mime,
    String source,
    MobileHubColors c,
    bool isDark,
  ) {
    final lower = fileName.toLowerCase();
    final dot = lower.lastIndexOf('.');
    final ext = dot >= 0 ? lower.substring(dot + 1) : '';
    final m = mime.toLowerCase();

    if (isImageType(fileName, mime, source) || ext == 'svg') {
      return (
        icon: Icons.image_rounded,
        bg: c.purpleSoft,
        fg: c.purple,
        tag: '图片',
      );
    }
    if (m.startsWith('video/') ||
        const {'mp4', 'mov', 'mkv', 'avi', 'webm', 'flv', 'm4v'}.contains(ext)) {
      return (
        icon: Icons.videocam_rounded,
        bg: isDark ? const Color(0xFF321923) : const Color(0xFFFFE4EC),
        fg: isDark ? const Color(0xFFFB7185) : const Color(0xFFE11D48),
        tag: '视频',
      );
    }
    if (m.startsWith('audio/') ||
        const {'mp3', 'wav', 'flac', 'aac', 'm4a', 'ogg', 'opus'}.contains(ext)) {
      return (
        icon: Icons.audiotrack_rounded,
        bg: isDark ? const Color(0xFF221F36) : const Color(0xFFE0E7FF),
        fg: isDark ? const Color(0xFF818CF8) : const Color(0xFF4F46E5),
        tag: '音频',
      );
    }
    if (ext == 'pdf' || m == 'application/pdf') {
      return (
        icon: Icons.picture_as_pdf_rounded,
        bg: c.dangerSoft,
        fg: c.danger,
        tag: 'PDF',
      );
    }
    if (const {'doc', 'docx', 'rtf', 'wps'}.contains(ext)) {
      return (
        icon: Icons.description_rounded,
        bg: c.surfacePill,
        fg: c.blue,
        tag: '文档',
      );
    }
    if (const {'xls', 'xlsx', 'csv', 'et'}.contains(ext)) {
      return (
        icon: Icons.table_chart_rounded,
        bg: c.mintSoft,
        fg: c.mint,
        tag: '表格',
      );
    }
    if (const {'ppt', 'pptx', 'dps'}.contains(ext)) {
      return (
        icon: Icons.slideshow_rounded,
        bg: isDark ? const Color(0xFF332112) : const Color(0xFFFFEDD5),
        fg: isDark ? const Color(0xFFFB923C) : const Color(0xFFEA580C),
        tag: '演示',
      );
    }
    if (const {'zip', 'rar', '7z', 'tar', 'gz', 'bz2', 'xz'}.contains(ext)) {
      return (
        icon: Icons.folder_zip_rounded,
        bg: c.amberSoft,
        fg: c.amber,
        tag: '压缩包',
      );
    }
    if (const {'apk', 'exe', 'msi', 'dmg', 'deb', 'ipa'}.contains(ext)) {
      return (
        icon: Icons.install_mobile_rounded,
        bg: isDark ? const Color(0xFF112C2E) : const Color(0xFFCCFBF1),
        fg: isDark ? const Color(0xFF2DD4BF) : const Color(0xFF0D9488),
        tag: '安装包',
      );
    }
    if (const {'txt', 'md', 'json', 'yaml', 'yml', 'xml', 'log', 'dart', 'cs', 'py', 'js', 'ts', 'html', 'css', 'kt', 'java', 'c', 'cpp', 'h', 'sh', 'ps1'}.contains(ext)) {
      return (
        icon: Icons.code_rounded,
        bg: isDark ? const Color(0xFF232329) : const Color(0xFFE2E8F0),
        fg: isDark ? const Color(0xFFA1A1AA) : const Color(0xFF334155),
        tag: '文本',
      );
    }
    if (source == 'scan') {
      return (
        icon: Icons.document_scanner_rounded,
        bg: c.mintSoft,
        fg: c.mint,
        tag: '扫描件',
      );
    }
    return (
      icon: Icons.insert_drive_file_rounded,
      bg: c.surfacePill,
      fg: c.blue,
      tag: '文件',
    );
  }

  Widget _buildFallback(MobileHubColors c, bool isDark) {
    final spec = resolve(fileName, mime, source, c, isDark);
    return Container(
      width: size,
      height: size,
      decoration: BoxDecoration(
        color: spec.bg,
        borderRadius: BorderRadius.circular(size * 0.29),
      ),
      alignment: Alignment.center,
      child: Icon(spec.icon, size: size * 0.56, color: spec.fg),
    );
  }

  @override
  Widget build(BuildContext context) {
    final c = context.hubColors;
    final isDark = Theme.of(context).brightness == Brightness.dark;
    final radius = BorderRadius.circular(size * 0.26);

    if (isImageType(fileName, mime, source)) {
      final path = localPath;
      if (path != null && path.isNotEmpty && !path.startsWith('content://')) {
        final file = File(path);
        if (file.existsSync()) {
          return ClipRRect(
            borderRadius: radius,
            child: Image.file(
              file,
              width: size,
              height: size,
              fit: BoxFit.cover,
              cacheWidth: _thumbDecodePx,
              filterQuality: FilterQuality.medium,
              errorBuilder: (_, __, ___) => _buildFallback(c, isDark),
            ),
          );
        }
      }
      final mem = memoryThumbBytes;
      if (mem != null && mem.isNotEmpty) {
        return ClipRRect(
          borderRadius: radius,
          child: Image.memory(
            mem,
            width: size,
            height: size,
            fit: BoxFit.cover,
            cacheWidth: _thumbDecodePx,
            filterQuality: FilterQuality.medium,
            errorBuilder: (_, __, ___) => _buildFallback(c, isDark),
          ),
        );
      }
      final url = remoteThumbUrl;
      if (url != null && url.isNotEmpty) {
        return ClipRRect(
          borderRadius: radius,
          child: Image.network(
            url,
            headers: authHeaders,
            width: size,
            height: size,
            fit: BoxFit.cover,
            cacheWidth: _thumbDecodePx,
            filterQuality: FilterQuality.medium,
            errorBuilder: (_, __, ___) => _buildFallback(c, isDark),
          ),
        );
      }
    }

    return _buildFallback(c, isDark);
  }
}
