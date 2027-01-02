import 'package:flutter/foundation.dart';
import 'package:flutter/material.dart';
import 'package:flutter/services.dart';

import 'pages/ai_tab.dart';
import 'pages/pc_tab.dart';
import 'pages/transfer_tab.dart';
import 'pages/voice_tab.dart';
import 'services/app_orientation.dart';
import 'services/hub_controller.dart';
import 'services/native_bridge.dart';
import 'theme/app_theme.dart';
import 'widgets/app_toast.dart';
import 'widgets/connection_sheet.dart';
import 'widgets/settings_sheet.dart';
import 'widgets/top_connection_bar.dart';
import 'widgets/transfer_beam_icon.dart';

Future<void> main() async {
  WidgetsFlutterBinding.ensureInitialized();
  await AppOrientation.applyDefault();
  SystemChrome.setEnabledSystemUIMode(SystemUiMode.edgeToEdge);
  SystemChrome.setSystemUIOverlayStyle(const SystemUiOverlayStyle(
    statusBarColor: Colors.transparent,
    systemNavigationBarColor: Colors.transparent,
    systemNavigationBarDividerColor: Colors.transparent,
    systemStatusBarContrastEnforced: false,
    systemNavigationBarContrastEnforced: false,
  ));
  runApp(const MobileHubApp());
}

class MobileHubApp extends StatefulWidget {
  const MobileHubApp({super.key, this.autoInit = true});
  final bool autoInit;

  @override
  State<MobileHubApp> createState() => _MobileHubAppState();
}

class _MobileHubAppState extends State<MobileHubApp> with WidgetsBindingObserver {
  final HubController _controller = HubController();
  final GlobalKey<ScaffoldMessengerState> _messengerKey =
      GlobalKey<ScaffoldMessengerState>();
  final PageController _pageController = PageController(initialPage: 0);
  final ValueNotifier<bool> _swipeLocked = ValueNotifier<bool>(false);
  final ValueNotifier<int> _tabIndex = ValueNotifier<int>(0);
  final ValueNotifier<int> _settledTab = ValueNotifier<int>(0);

  void _selectTabFromBar(int index) {
    if (index == _tabIndex.value) return;
    _tabIndex.value = index;
    if (_pageController.hasClients) {
      _pageController.jumpToPage(index);
    }
    _commitSettledTab(index);
  }

  void _handlePageChanged(int index) {
    if (_tabIndex.value != index) {
      _tabIndex.value = index;
    }
  }

  void _handlePageScrollEnd() {
    if (!_pageController.hasClients) return;
    final page = (_pageController.page ?? _tabIndex.value.toDouble()).round().clamp(0, 3);
    if (_tabIndex.value != page) {
      _tabIndex.value = page;
    }
    _commitSettledTab(page);
  }

  void _commitSettledTab(int index) {
    if (_settledTab.value != index) {
      _settledTab.value = index;
    }
    _controller.setActiveTab(index);
  }

  @override
  void initState() {
    super.initState();
    WidgetsBinding.instance.addObserver(this);
    _controller.onToast = (msg) {
      AppToast.show(msg);
    };
    _controller.onRequestTab = (idx) {
      if (mounted) {
        _selectTabFromBar(idx);
      }
    };
    _controller.setActiveTab(_tabIndex.value);
    if (widget.autoInit) {
      _controller.init();
    }
  }

  @override
  void didChangeAppLifecycleState(AppLifecycleState state) {
    if (state == AppLifecycleState.resumed) {
      _controller.setAppForeground(true);
    } else if (state == AppLifecycleState.paused ||
        state == AppLifecycleState.hidden ||
        state == AppLifecycleState.detached) {
      _controller.setAppForeground(false);
    }
  }

  @override
  void didChangeMetrics() {
    AppOrientation.syncIfNoOverride();
  }

  @override
  void dispose() {
    WidgetsBinding.instance.removeObserver(this);
    _pageController.dispose();
    _swipeLocked.dispose();
    _tabIndex.dispose();
    _settledTab.dispose();
    _controller.dispose();
    super.dispose();
  }

  @override
  Widget build(BuildContext context) {
    return ValueListenableBuilder<ThemeMode>(
      valueListenable: _controller.themeModeListenable,
      builder: (context, themeMode, _) {
        return MaterialApp(
          title: 'MobileHub',
          debugShowCheckedModeBanner: false,
          scaffoldMessengerKey: _messengerKey,
          theme: buildMobileHubTheme(Brightness.light),
          darkTheme: buildMobileHubTheme(Brightness.dark),
          themeMode: themeMode,
          builder: (context, child) => AppToastHost(
            child: child ?? const SizedBox.shrink(),
          ),
          home: _MobileHubShell(
            controller: _controller,
            pageController: _pageController,
            swipeLocked: _swipeLocked,
            tabIndex: _tabIndex,
            settledTab: _settledTab,
            onTabSelected: _selectTabFromBar,
            onPageChanged: _handlePageChanged,
            onPageScrollEnd: _handlePageScrollEnd,
          ),
        );
      },
    );
  }
}

class _MobileHubShell extends StatefulWidget {
  const _MobileHubShell({
    required this.controller,
    required this.pageController,
    required this.swipeLocked,
    required this.tabIndex,
    required this.settledTab,
    required this.onTabSelected,
    required this.onPageChanged,
    required this.onPageScrollEnd,
  });

  final HubController controller;
  final PageController pageController;
  final ValueNotifier<bool> swipeLocked;
  final ValueListenable<int> tabIndex;
  final ValueListenable<int> settledTab;
  final ValueChanged<int> onTabSelected;
  final ValueChanged<int> onPageChanged;
  final VoidCallback onPageScrollEnd;

  @override
  State<_MobileHubShell> createState() => _MobileHubShellState();
}

class _MobileHubShellState extends State<_MobileHubShell> {
  late final List<Widget> _pages;

  void _openConnect() => showConnectionSheet(context, widget.controller);

  @override
  void initState() {
    super.initState();
    _pages = [
      _KeepAliveTabPage(
        pageIndex: 0,
        settledTab: widget.settledTab,
        child: VoiceTab(
          controller: widget.controller,
          onRequireConnect: _openConnect,
          onSwipeLockChanged: (v) {
            if (widget.swipeLocked.value != v) widget.swipeLocked.value = v;
          },
        ),
      ),
      _KeepAliveTabPage(
        pageIndex: 1,
        settledTab: widget.settledTab,
        child: TransferTab(
          controller: widget.controller,
          onRequireConnect: _openConnect,
        ),
      ),
      _KeepAliveTabPage(
        pageIndex: 2,
        settledTab: widget.settledTab,
        child: AiTab(controller: widget.controller),
      ),
      _KeepAliveTabPage(
        pageIndex: 3,
        settledTab: widget.settledTab,
        child: PcTab(
          controller: widget.controller,
          onRequireConnect: _openConnect,
        ),
      ),
    ];
  }

  @override
  Widget build(BuildContext context) {
    final c = context.hubColors;
    final isDark = Theme.of(context).brightness == Brightness.dark;
    final overlayStyle = SystemUiOverlayStyle(
      statusBarColor: Colors.transparent,
      statusBarIconBrightness: isDark ? Brightness.light : Brightness.dark,
      statusBarBrightness: isDark ? Brightness.dark : Brightness.light,
      systemNavigationBarColor: Colors.transparent,
      systemNavigationBarDividerColor: Colors.transparent,
      systemNavigationBarIconBrightness: isDark ? Brightness.light : Brightness.dark,
      systemStatusBarContrastEnforced: false,
      systemNavigationBarContrastEnforced: false,
    );

    final bodyChild = SafeArea(
      bottom: false,
      child: Column(
        children: [
          AnimatedBuilder(
            animation: Listenable.merge([widget.controller, widget.controller.rttListenable]),
            builder: (context, _) => TopConnectionBar(
              controller: widget.controller,
              onTapConnection: _openConnect,
              onTapSettings: () => showSettingsSheet(context, widget.controller),
            ),
          ),
          Expanded(
            child: NotificationListener<ScrollEndNotification>(
              onNotification: (notification) {
                if (notification.depth == 0) {
                  widget.onPageScrollEnd();
                }
                return false;
              },
              child: ValueListenableBuilder<bool>(
                valueListenable: widget.swipeLocked,
                builder: (context, locked, _) => PageView(
                  controller: widget.pageController,
                  allowImplicitScrolling: true,
                  physics: locked
                      ? const NeverScrollableScrollPhysics()
                      : const PageScrollPhysics(parent: ClampingScrollPhysics()),
                  onPageChanged: widget.onPageChanged,
                  children: _pages,
                ),
              ),
            ),
          ),
        ],
      ),
    );

    final bottomNav = AnimatedBuilder(
      animation: Listenable.merge([widget.controller, widget.tabIndex]),
      builder: (context, _) {
        final selectedIdx = widget.tabIndex.value;
        final hasWaiting = widget.controller.aiWaitingCount > 0;
        final hasRunning = widget.controller.aiRunningCount > 0;
        return Container(
          decoration: BoxDecoration(
            color: c.surface,
            border: Border(top: BorderSide(color: c.borderSoft)),
          ),
          child: NavigationBar(
            selectedIndex: selectedIdx,
            backgroundColor: c.surface,
            indicatorColor: c.surfaceSoft,
            height: 64,
            onDestinationSelected: widget.onTabSelected,
            destinations: [
              const NavigationDestination(
                icon: Icon(Icons.mic_none_rounded),
                selectedIcon: Icon(Icons.mic_rounded),
                label: '语音',
              ),
              const NavigationDestination(
                icon: TransferBeamIcon(filled: false),
                selectedIcon: TransferBeamIcon(filled: true),
                label: '互传',
              ),
              NavigationDestination(
                icon: _AiNavIcon(
                  selected: false,
                  hasRunning: hasRunning,
                  hasWaiting: hasWaiting,
                ),
                selectedIcon: _AiNavIcon(
                  selected: true,
                  hasRunning: hasRunning,
                  hasWaiting: hasWaiting,
                ),
                label: 'AI 看板',
              ),
              const NavigationDestination(
                icon: Icon(Icons.computer_outlined),
                selectedIcon: Icon(Icons.computer_rounded),
                label: '电脑',
              ),
            ],
          ),
        );
      },
    );

    return AnnotatedRegion<SystemUiOverlayStyle>(
      value: overlayStyle,
      child: ValueListenableBuilder<int>(
        valueListenable: NativeBridge.modalOverlayCount,
        child: bodyChild,
        builder: (context, modalCount, child) => Scaffold(
          resizeToAvoidBottomInset: modalCount == 0,
          body: child,
          bottomNavigationBar: bottomNav,
        ),
      ),
    );
  }
}

class _KeepAliveTabPage extends StatefulWidget {
  const _KeepAliveTabPage({
    required this.pageIndex,
    required this.settledTab,
    required this.child,
  });

  final int pageIndex;
  final ValueListenable<int> settledTab;
  final Widget child;

  @override
  State<_KeepAliveTabPage> createState() => _KeepAliveTabPageState();
}

class _KeepAliveTabPageState extends State<_KeepAliveTabPage>
    with AutomaticKeepAliveClientMixin {
  @override
  bool get wantKeepAlive => true;

  @override
  Widget build(BuildContext context) {
    super.build(context);
    return RepaintBoundary(
      child: AnimatedBuilder(
        animation: Listenable.merge([widget.settledTab, NativeBridge.modalOverlayCount]),
        child: widget.child,
        builder: (context, child) => TickerMode(
          enabled: widget.settledTab.value == widget.pageIndex &&
              NativeBridge.modalOverlayCount.value == 0,
          child: child!,
        ),
      ),
    );
  }
}

class _AiNavIcon extends StatelessWidget {
  const _AiNavIcon({
    required this.selected,
    required this.hasRunning,
    required this.hasWaiting,
  });

  final bool selected;
  final bool hasRunning;
  final bool hasWaiting;

  @override
  Widget build(BuildContext context) {
    final c = context.hubColors;
    final icon = Icon(selected ? Icons.auto_awesome_rounded : Icons.auto_awesome_outlined);
    if (!hasRunning && !hasWaiting) return icon;

    Widget dot(Color color) => Container(
          width: 8,
          height: 8,
          decoration: BoxDecoration(
            color: color,
            shape: BoxShape.circle,
            border: Border.all(color: c.surface, width: 1.4),
          ),
        );

    return Stack(
      clipBehavior: Clip.none,
      children: [
        icon,
        Positioned(
          top: -3,
          right: hasRunning && hasWaiting ? -10 : -5,
          child: Row(
            mainAxisSize: MainAxisSize.min,
            children: [
              if (hasRunning) dot(c.mint),
              if (hasRunning && hasWaiting) const SizedBox(width: 1.5),
              if (hasWaiting) dot(c.amber),
            ],
          ),
        ),
      ],
    );
  }
}
