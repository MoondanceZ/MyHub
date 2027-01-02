import 'dart:async';

import 'package:flutter/services.dart';
import 'package:flutter/widgets.dart';

/// Locks orientation to portrait on phones while allowing full auto-rotation
/// on tablets / unfolded foldables (shortest logical side >= 600dp).
class AppOrientation {
  AppOrientation._();

  static const double tabletShortestSideDp = 600.0;
  static bool _overrideActive = false;

  static Size? _currentLogicalSize() {
    final views = WidgetsBinding.instance.platformDispatcher.views;
    if (views.isEmpty) return null;
    final view = views.first;
    final displayDpr = view.display.devicePixelRatio;
    if (displayDpr > 0 && !view.display.size.isEmpty) {
      return view.display.size / displayDpr;
    }
    if (view.devicePixelRatio <= 0) return null;
    return view.physicalSize / view.devicePixelRatio;
  }

  static bool isTablet({Size? logicalSize}) {
    final size = logicalSize ?? _currentLogicalSize();
    if (size == null || size.isEmpty) return false;
    return size.shortestSide >= tabletShortestSideDp;
  }

  static List<DeviceOrientation> defaultOrientations({Size? logicalSize}) {
    if (isTablet(logicalSize: logicalSize)) {
      return const [
        DeviceOrientation.portraitUp,
        DeviceOrientation.portraitDown,
        DeviceOrientation.landscapeLeft,
        DeviceOrientation.landscapeRight,
      ];
    }
    return const [DeviceOrientation.portraitUp];
  }

  static Future<void> applyDefault({Size? logicalSize}) {
    return SystemChrome.setPreferredOrientations(
      defaultOrientations(logicalSize: logicalSize),
    );
  }

  static void beginPageOverride() {
    _overrideActive = true;
  }

  static Future<void> endPageOverride({Size? logicalSize}) {
    _overrideActive = false;
    return applyDefault(logicalSize: logicalSize);
  }

  static void syncIfNoOverride({Size? logicalSize}) {
    if (_overrideActive) return;
    unawaited(applyDefault(logicalSize: logicalSize));
  }
}
