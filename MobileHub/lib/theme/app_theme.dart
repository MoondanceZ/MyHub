import 'package:flutter/material.dart';

class MobileHubColors extends ThemeExtension<MobileHubColors> {
  const MobileHubColors({
    required this.bg,
    required this.surface,
    required this.surfaceSoft,
    required this.surfacePill,
    required this.border,
    required this.borderSoft,
    required this.text,
    required this.dim,
    required this.blue,
    required this.blueStrong,
    required this.mint,
    required this.mintSoft,
    required this.amber,
    required this.amberSoft,
    required this.purple,
    required this.purpleSoft,
    required this.danger,
    required this.dangerSoft,
  });

  final Color bg;
  final Color surface;
  final Color surfaceSoft;
  final Color surfacePill;
  final Color border;
  final Color borderSoft;
  final Color text;
  final Color dim;
  final Color blue;
  final Color blueStrong;
  final Color mint;
  final Color mintSoft;
  final Color amber;
  final Color amberSoft;
  final Color purple;
  final Color purpleSoft;
  final Color danger;
  final Color dangerSoft;

  static const cloud = MobileHubColors(
    bg: Color(0xFFF6FAFF),
    surface: Color(0xFFFFFFFF),
    surfaceSoft: Color(0xFFEEF4FF),
    surfacePill: Color(0xFFE4EFFF),
    border: Color(0xFFCBDCF7),
    borderSoft: Color(0xFFDEE7F5),
    text: Color(0xFF102543),
    dim: Color(0xFF5F7391),
    blue: Color(0xFF1A60FA),
    blueStrong: Color(0xFF0056D9),
    mint: Color(0xFF009E81),
    mintSoft: Color(0xFFE1F8F6),
    amber: Color(0xFFD97706),
    amberSoft: Color(0xFFFEF3C7),
    purple: Color(0xFF6D28D9),
    purpleSoft: Color(0xFFF1EAFF),
    danger: Color(0xFFC44320),
    dangerSoft: Color(0xFFFEE2E2),
  );

  static const night = MobileHubColors(
    bg: Color(0xFF0B0B0D),
    surface: Color(0xFF151518),
    surfaceSoft: Color(0xFF1E1E22),
    surfacePill: Color(0xFF27272C),
    border: Color(0xFF2C2C32),
    borderSoft: Color(0xFF222227),
    text: Color(0xFFF3F3F5),
    dim: Color(0xFF909098),
    blue: Color(0xFF3B82F6),
    blueStrong: Color(0xFF60A5FA),
    mint: Color(0xFF10B981),
    mintSoft: Color(0xFF0E2920),
    amber: Color(0xFFFBBF24),
    amberSoft: Color(0xFF2B220E),
    purple: Color(0xFFC4B5FD),
    purpleSoft: Color(0xFF241D38),
    danger: Color(0xFFF87171),
    dangerSoft: Color(0xFF301616),
  );

  @override
  MobileHubColors copyWith({
    Color? bg,
    Color? surface,
    Color? surfaceSoft,
    Color? surfacePill,
    Color? border,
    Color? borderSoft,
    Color? text,
    Color? dim,
    Color? blue,
    Color? blueStrong,
    Color? mint,
    Color? mintSoft,
    Color? amber,
    Color? amberSoft,
    Color? purple,
    Color? purpleSoft,
    Color? danger,
    Color? dangerSoft,
  }) {
    return MobileHubColors(
      bg: bg ?? this.bg,
      surface: surface ?? this.surface,
      surfaceSoft: surfaceSoft ?? this.surfaceSoft,
      surfacePill: surfacePill ?? this.surfacePill,
      border: border ?? this.border,
      borderSoft: borderSoft ?? this.borderSoft,
      text: text ?? this.text,
      dim: dim ?? this.dim,
      blue: blue ?? this.blue,
      blueStrong: blueStrong ?? this.blueStrong,
      mint: mint ?? this.mint,
      mintSoft: mintSoft ?? this.mintSoft,
      amber: amber ?? this.amber,
      amberSoft: amberSoft ?? this.amberSoft,
      purple: purple ?? this.purple,
      purpleSoft: purpleSoft ?? this.purpleSoft,
      danger: danger ?? this.danger,
      dangerSoft: dangerSoft ?? this.dangerSoft,
    );
  }

  @override
  MobileHubColors lerp(ThemeExtension<MobileHubColors>? other, double t) {
    if (other is! MobileHubColors) return this;
    return MobileHubColors(
      bg: Color.lerp(bg, other.bg, t)!,
      surface: Color.lerp(surface, other.surface, t)!,
      surfaceSoft: Color.lerp(surfaceSoft, other.surfaceSoft, t)!,
      surfacePill: Color.lerp(surfacePill, other.surfacePill, t)!,
      border: Color.lerp(border, other.border, t)!,
      borderSoft: Color.lerp(borderSoft, other.borderSoft, t)!,
      text: Color.lerp(text, other.text, t)!,
      dim: Color.lerp(dim, other.dim, t)!,
      blue: Color.lerp(blue, other.blue, t)!,
      blueStrong: Color.lerp(blueStrong, other.blueStrong, t)!,
      mint: Color.lerp(mint, other.mint, t)!,
      mintSoft: Color.lerp(mintSoft, other.mintSoft, t)!,
      amber: Color.lerp(amber, other.amber, t)!,
      amberSoft: Color.lerp(amberSoft, other.amberSoft, t)!,
      purple: Color.lerp(purple, other.purple, t)!,
      purpleSoft: Color.lerp(purpleSoft, other.purpleSoft, t)!,
      danger: Color.lerp(danger, other.danger, t)!,
      dangerSoft: Color.lerp(dangerSoft, other.dangerSoft, t)!,
    );
  }
}

extension MobileHubThemeExt on BuildContext {
  MobileHubColors get hubColors =>
      Theme.of(this).extension<MobileHubColors>() ?? MobileHubColors.cloud;
}

ThemeData buildMobileHubTheme(Brightness brightness) {
  final isDark = brightness == Brightness.dark;
  final c = isDark ? MobileHubColors.night : MobileHubColors.cloud;
  final seededScheme = ColorScheme.fromSeed(
    seedColor: c.blue,
    brightness: brightness,
    primary: c.blue,
    surface: c.surface,
    onSurface: c.text,
    secondary: c.mint,
  );
  final colorScheme = isDark
      ? seededScheme.copyWith(
          surface: c.surface,
          surfaceDim: c.bg,
          surfaceBright: const Color(0xFF2C2C32),
          surfaceContainerLowest: c.bg,
          surfaceContainerLow: const Color(0xFF101013),
          surfaceContainer: c.surface,
          surfaceContainerHigh: c.surfaceSoft,
          surfaceContainerHighest: c.surfacePill,
          onSurface: c.text,
          onSurfaceVariant: c.dim,
          outline: c.border,
          outlineVariant: c.borderSoft,
          secondaryContainer: c.surfacePill,
          onSecondaryContainer: c.text,
        )
      : seededScheme;
  final base = ThemeData(
    useMaterial3: true,
    brightness: brightness,
    scaffoldBackgroundColor: c.bg,
    colorScheme: colorScheme,
    extensions: [c],
  );
  return base.copyWith(
    appBarTheme: AppBarTheme(
      backgroundColor: c.bg,
      foregroundColor: c.text,
      elevation: 0,
      surfaceTintColor: Colors.transparent,
    ),
    cardTheme: CardThemeData(
      color: c.surface,
      elevation: 0,
      surfaceTintColor: Colors.transparent,
      shape: RoundedRectangleBorder(
        borderRadius: BorderRadius.circular(14),
        side: BorderSide(color: c.border),
      ),
      margin: EdgeInsets.zero,
    ),
    dialogTheme: DialogThemeData(
      backgroundColor: c.surface,
      surfaceTintColor: Colors.transparent,
      shape: RoundedRectangleBorder(
        borderRadius: BorderRadius.circular(18),
        side: BorderSide(color: c.border),
      ),
    ),
    bottomSheetTheme: BottomSheetThemeData(
      backgroundColor: c.surface,
      surfaceTintColor: Colors.transparent,
    ),
    popupMenuTheme: PopupMenuThemeData(
      color: c.surface,
      surfaceTintColor: Colors.transparent,
      shape: RoundedRectangleBorder(
        borderRadius: BorderRadius.circular(12),
        side: BorderSide(color: c.border),
      ),
    ),
    navigationBarTheme: NavigationBarThemeData(
      backgroundColor: c.surface,
      surfaceTintColor: Colors.transparent,
      indicatorColor: c.surfaceSoft,
    ),
    dividerColor: c.borderSoft,
    snackBarTheme: SnackBarThemeData(
      backgroundColor: c.surface,
      contentTextStyle: TextStyle(color: c.text, fontSize: 13, fontWeight: FontWeight.w600),
      behavior: SnackBarBehavior.floating,
      elevation: 4,
      shape: RoundedRectangleBorder(
        borderRadius: BorderRadius.circular(999),
        side: BorderSide(color: c.border),
      ),
    ),
  );
}
