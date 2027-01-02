import 'dart:math' as math;

import 'package:flutter/material.dart';

import '../services/native_bridge.dart';

/// Frame-locked bottom spacer that sits *inside* an opaque bottom sheet container
/// so Android IME open/close animations never expose a dark transparent gap
/// beneath the sheet and never force the parent sheet to rebuild on every frame.
class KeyboardInsetSpacer extends StatelessWidget {
  const KeyboardInsetSpacer({
    super.key,
    this.includeSafeBottom = true,
  });

  final bool includeSafeBottom;

  @override
  Widget build(BuildContext context) {
    final flutterBottom = MediaQuery.viewInsetsOf(context).bottom;
    final safeBottom = includeSafeBottom ? MediaQuery.viewPaddingOf(context).bottom : 0.0;
    final dpr = MediaQuery.devicePixelRatioOf(context);
    return AnimatedBuilder(
      animation: Listenable.merge([
        NativeBridge.imeBottomPx,
        NativeBridge.imeAnimating,
      ]),
      builder: (context, _) {
        final nativeDp = dpr > 0 ? NativeBridge.imeBottomPx.value / dpr : 0.0;
        final imeDp = NativeBridge.imeAnimating.value
            ? nativeDp
            : math.max(nativeDp, flutterBottom);
        final height = math.max(imeDp, safeBottom);
        return SizedBox(height: height);
      },
    );
  }
}
