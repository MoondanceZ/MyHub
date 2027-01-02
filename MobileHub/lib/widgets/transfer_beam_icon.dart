import 'package:flutter/material.dart';
import 'package:flutter_svg/flutter_svg.dart';

/// Custom vector icon for MobileHub's cross-device Transfer tab (Plan A: Light-Beam Paper Plane).
class TransferBeamIcon extends StatelessWidget {
  const TransferBeamIcon({
    super.key,
    this.filled = false,
    this.size = 24,
    this.color,
  });

  final bool filled;
  final double size;
  final Color? color;

  static const String _outlineSvg = '''
<svg width="24" height="24" viewBox="0 0 24 24" fill="none" xmlns="http://www.w3.org/2000/svg">
  <path d="M20.6 3.7L10.3 14" stroke="#000000" stroke-width="1.9" stroke-linecap="round"/>
  <path d="M20.6 3.7L14.1 20.3C13.9 20.8 13.1 20.8 12.9 20.3L10.1 14.2L4 11.4C3.5 11.2 3.5 10.4 4 10.2L20.6 3.7Z" stroke="#000000" stroke-width="1.9" stroke-linejoin="round"/>
  <path d="M3.8 16.8H7.2M3.8 19.8H5.8" stroke="#000000" stroke-width="1.9" stroke-linecap="round"/>
</svg>
''';

  static const String _filledSvg = '''
<svg width="24" height="24" viewBox="0 0 24 24" fill="none" xmlns="http://www.w3.org/2000/svg">
  <path d="M21.1 3.3C20.7 2.9 20.1 2.8 19.5 3L3.7 9.3C2.8 9.7 2.8 11 3.7 11.4L9.7 14.1L15.8 8C16.2 7.6 16.8 7.6 17.2 8C17.6 8.4 17.6 9 17.2 9.4L11.1 15.5L13.8 21.5C14.2 22.4 15.5 22.4 15.9 21.5L22.2 5.7C22.4 5.1 22.3 4.5 21.9 4.1L21.1 3.3Z" fill="#000000"/>
  <path d="M3.5 16.8H7.2M3.5 19.8H5.8" stroke="#000000" stroke-width="2" stroke-linecap="round"/>
</svg>
''';

  @override
  Widget build(BuildContext context) {
    final resolvedColor =
        color ?? IconTheme.of(context).color ?? Theme.of(context).colorScheme.onSurface;
    return SvgPicture.string(
      filled ? _filledSvg : _outlineSvg,
      width: size,
      height: size,
      colorFilter: ColorFilter.mode(resolvedColor, BlendMode.srcIn),
    );
  }
}
