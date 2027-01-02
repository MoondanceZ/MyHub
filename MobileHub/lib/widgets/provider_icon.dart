import 'package:flutter/material.dart';
import 'package:flutter_svg/flutter_svg.dart';

import '../theme/app_theme.dart';

class ProviderIcon extends StatelessWidget {
  const ProviderIcon({
    super.key,
    required this.source,
    this.label = '',
    this.size = 36,
    this.framed = true,
  });

  final String source;
  final String label;
  final double size;
  final bool framed;

  String? _subProvider() {
    if (label.contains('·')) {
      final parts = label.split('·');
      if (parts.length >= 2) {
        final sub = parts.last.trim();
        if (sub.isNotEmpty && sub != source) return sub;
      }
    }
    return null;
  }

  Widget _rawGraphic(String name, double iconSize, MobileHubColors c) {
    final key = name.toLowerCase();
    if (key.contains('codex') || key.contains('openai')) {
      return ClipRRect(
        borderRadius: BorderRadius.circular(iconSize * 0.22),
        child: SvgPicture.asset(
          'assets/providers/codex.svg',
          width: iconSize,
          height: iconSize,
          fit: BoxFit.contain,
        ),
      );
    }
    if (key.contains('antigravity') || key.contains('gemini')) {
      return SvgPicture.asset(
        'assets/providers/antigravity.svg',
        width: iconSize,
        height: iconSize,
        fit: BoxFit.contain,
      );
    }
    if (key.contains('orca')) {
      return ClipRRect(
        borderRadius: BorderRadius.circular(iconSize * 0.22),
        child: Image.asset(
          'assets/providers/orca.png',
          width: iconSize,
          height: iconSize,
          fit: BoxFit.cover,
        ),
      );
    }
    if (key.contains('workbuddy')) {
      return ClipRRect(
        borderRadius: BorderRadius.circular(iconSize * 0.22),
        child: Image.asset(
          'assets/providers/workbuddy.png',
          width: iconSize,
          height: iconSize,
          fit: BoxFit.cover,
        ),
      );
    }
    if (key.contains('deepseek')) {
      return ClipRRect(
        borderRadius: BorderRadius.circular(iconSize * 0.22),
        child: Image.asset(
          'assets/providers/deepseek.png',
          width: iconSize,
          height: iconSize,
          fit: BoxFit.cover,
        ),
      );
    }
    return Icon(Icons.auto_awesome_rounded, size: iconSize * 0.72, color: c.blue);
  }

  Color _frameBg(String name, MobileHubColors c) {
    final key = name.toLowerCase();
    if (key.contains('codex')) return c.surfacePill;
    if (key.contains('antigravity')) return c.purpleSoft;
    if (key.contains('deepseek')) return c.mintSoft;
    return c.surfaceSoft;
  }

  @override
  Widget build(BuildContext context) {
    final c = context.hubColors;
    if (!framed) {
      return _rawGraphic(source, size, c);
    }
    final sub = _subProvider();
    final innerSize = size * 0.74;
    final box = Container(
      width: size,
      height: size,
      decoration: BoxDecoration(
        color: _frameBg(source, c),
        borderRadius: BorderRadius.circular(size * 0.28),
        border: Border.all(color: c.borderSoft),
      ),
      alignment: Alignment.center,
      child: _rawGraphic(source, innerSize, c),
    );
    if (sub == null) return box;

    final badgeSize = (size * 0.44).clamp(14.0, 18.0);
    return SizedBox(
      width: size,
      height: size,
      child: Stack(
        clipBehavior: Clip.none,
        children: [
          box,
          Positioned(
            right: -3,
            bottom: -3,
            child: Container(
              width: badgeSize + 3,
              height: badgeSize + 3,
              padding: const EdgeInsets.all(1.5),
              decoration: BoxDecoration(
                color: c.surface,
                borderRadius: BorderRadius.circular(6),
                border: Border.all(color: c.border, width: 0.8),
                boxShadow: [
                  BoxShadow(
                    color: Colors.black.withValues(alpha: 0.12),
                    blurRadius: 3,
                  ),
                ],
              ),
              child: _rawGraphic(sub, badgeSize, c),
            ),
          ),
        ],
      ),
    );
  }
}
