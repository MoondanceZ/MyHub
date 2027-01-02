import 'dart:convert';
import 'dart:io';

import 'package:flutter/gestures.dart';
import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:shared_preferences/shared_preferences.dart';

import 'package:mobile_hub/main.dart';
import 'package:mobile_hub/models/hub_models.dart';
import 'package:mobile_hub/pages/ai_tab.dart';
import 'package:mobile_hub/pages/pc_tab.dart';
import 'package:mobile_hub/pages/transfer_tab.dart';
import 'package:mobile_hub/pages/voice_tab.dart';
import 'package:mobile_hub/services/app_orientation.dart';
import 'package:mobile_hub/services/discovery_service.dart';
import 'package:mobile_hub/services/hub_controller.dart';
import 'package:mobile_hub/services/native_bridge.dart';
import 'package:mobile_hub/theme/app_theme.dart';
import 'package:mobile_hub/widgets/app_toast.dart';
import 'package:mobile_hub/widgets/keyboard_inset_spacer.dart';
import 'package:mobile_hub/widgets/mini_markdown.dart';
import 'package:mobile_hub/widgets/orca_completion_panel.dart';
import 'package:mobile_hub/widgets/orca_prompt_card.dart';
import 'package:mobile_hub/widgets/orca_queued_tray.dart';
import 'package:mobile_hub/widgets/orca_visual_card.dart';
import 'package:mobile_hub/widgets/settings_sheet.dart';
import 'package:mobile_hub/widgets/top_connection_bar.dart';

void main() {
  test('TransferTask computes per-file progress fraction cleanly', () {
    const queued = TransferTask(
      id: 't1',
      name: 'photo_1.jpg',
      direction: 'phone_to_pc',
      source: 'photo',
      totalBytes: 1000,
    );
    expect(queued.fraction, 0.0);
    final mid = queued.copyWith(
      status: TransferTaskStatus.transferring,
      transferredBytes: 450,
    );
    expect(mid.fraction, 0.45);
    final done = mid.copyWith(status: TransferTaskStatus.completed);
    expect(done.fraction, 1.0);
  });

  test('parses unified single-port mobilehub pairing QR URI', () {
    final parsed = DiscoveryService.parsePairingQr(
      'mobilehub://connect?host=192.168.0.105&port=8765&hostId=abc&name=MyPC&pairToken=tok123',
    );
    expect(parsed, isNotNull);
    expect(parsed!.host, '192.168.0.105');
    expect(parsed.port, 8765);
    expect(parsed.name, 'MyPC');
    expect(parsed.pairToken, 'tok123');
  });

  testWidgets('MobileHub renders 4 tabs, disconnected connect pill, and theme settings', (tester) async {
    await tester.pumpWidget(const MobileHubApp(autoInit: false));

    // Disconnected top pill is clickable
    expect(find.text('未连接电脑 · 点击连接'), findsOneWidget);
    expect(find.text('语音'), findsOneWidget);
    expect(find.text('互传'), findsOneWidget);
    expect(find.text('AI 看板'), findsOneWidget);
    expect(find.text('电脑'), findsOneWidget);

    // Tapping disconnected pill opens Connection Sheet with Scan button
    await tester.tap(find.text('未连接电脑 · 点击连接'));
    await tester.pumpAndSettle();
    expect(find.text('扫一扫连接电脑'), findsOneWidget);
    Navigator.of(tester.element(find.text('扫一扫连接电脑'))).pop();
    await tester.pumpAndSettle();

    // Tapping settings icon opens Theme & Settings sheet
    await tester.tap(find.byIcon(Icons.settings_outlined));
    await tester.pumpAndSettle();
    expect(find.text('应用设置与外观主题'), findsOneWidget);
    expect(find.text('云蓝浅色'), findsOneWidget);
    expect(find.text('夜间深色'), findsOneWidget);
    expect(find.text('跟随系统'), findsOneWidget);

    // Switch to Night theme live
    await tester.tap(find.text('夜间深色'));
    await tester.pumpAndSettle();
    final app = tester.widget<MaterialApp>(find.byType(MaterialApp));
    expect(app.themeMode, ThemeMode.dark);
    Navigator.of(tester.element(find.text('夜间深色'))).pop();
    await tester.pumpAndSettle();

    // Transfer tab shows clipboard capsule, 4 quick tiles, and unified chat stream
    await tester.tap(find.text('互传'));
    await tester.pumpAndSettle();
    expect(find.text('手机剪贴板'), findsOneWidget);
    expect(find.text('发照片'), findsOneWidget);
    expect(find.text('选文件'), findsOneWidget);
    expect(find.text('跨端传输助手'), findsOneWidget);
    // Tapping clipboard capsule expands 5-item history & auto-paste switch
    await tester.tap(find.text('手机剪贴板'));
    await tester.pumpAndSettle();
    expect(find.text('手机推送后自动粘贴到电脑光标处'), findsOneWidget);

    // PC tab does not duplicate the theme/settings card at the bottom
    await tester.tap(find.text('电脑'));
    await tester.pumpAndSettle();
    expect(find.text('外观主题与 App 设置'), findsNothing);
  });

  testWidgets('TransferTab supports record-only delete and multi-select batch delete', (tester) async {
    final tmpDir = Directory.systemTemp.createTempSync('mobilehub_xfer_test_');
    final tmpFile = File('${tmpDir.path}${Platform.pathSeparator}report.txt')
      ..writeAsStringSync('keep-local-file-content');

    addTearDown(() {
      if (tmpDir.existsSync()) {
        tmpDir.deleteSync(recursive: true);
      }
    });

    final seedRecords = [
      TransferRecord(
        id: 'rec_file_1',
        name: 'report.txt',
        mime: 'text/plain',
        size: 24,
        direction: 'pc_to_phone',
        source: 'file',
        timestamp: 2000,
        localPath: tmpFile.path,
      ).toJson(),
      const TransferRecord(
        id: 'rec_text_1',
        name: 'hello from pc',
        mime: 'text/plain',
        size: 13,
        direction: 'pc_to_phone',
        source: 'text',
        timestamp: 1500,
      ).toJson(),
      const TransferRecord(
        id: 'rec_remote_only',
        name: 'remote_only.pdf',
        mime: 'application/pdf',
        size: 2048,
        direction: 'pc_to_phone',
        source: 'file',
        timestamp: 1000,
      ).toJson(),
    ];

    SharedPreferences.setMockInitialValues({
      'transfer_history': jsonEncode(seedRecords),
    });

    final ctrl = HubController();
    await ctrl.initStorageForTest();
    addTearDown(ctrl.dispose);

    expect(ctrl.transfers.length, 3);

    await tester.pumpWidget(
      MaterialApp(
        theme: buildMobileHubTheme(Brightness.light),
        home: Scaffold(
          body: TransferTab(
            controller: ctrl,
            onRequireConnect: () {},
          ),
        ),
      ),
    );
    await tester.pumpAndSettle();

    // Long-press file bubble -> delete dialog offers record-only option
    await tester.longPress(find.text('report.txt'));
    await tester.pumpAndSettle();
    expect(find.text('删除记录 / 手机本地文件'), findsOneWidget);
    await tester.tap(find.text('删除记录 / 手机本地文件'));
    await tester.pumpAndSettle();
    expect(find.text('仅删除记录（保留手机文件）'), findsOneWidget);
    await tester.tap(find.text('仅删除记录（保留手机文件）'));
    await tester.pumpAndSettle();

    // Record removed, local file preserved on disk
    expect(ctrl.transfers.any((t) => t.id == 'rec_file_1'), isFalse);
    expect(tmpFile.existsSync(), isTrue);

    // Re-syncing remote history from PC does not resurrect deleted record
    ctrl.mergeRemoteTransfersForTest([
      TransferRecord(
        id: 'rec_file_1',
        name: 'report.txt',
        mime: 'text/plain',
        size: 24,
        direction: 'pc_to_phone',
        source: 'file',
        timestamp: 2000,
      ),
    ]);
    expect(ctrl.transfers.any((t) => t.id == 'rec_file_1'), isFalse);

    // Enter multi-select via header checklist button, select all, and batch delete records
    await tester.tap(find.byIcon(Icons.checklist_rounded));
    await tester.pumpAndSettle();
    expect(find.text('已选 0 条'), findsOneWidget);
    await tester.tap(find.text('全选 (2)'));
    await tester.pumpAndSettle();
    expect(find.text('已选 2 条'), findsOneWidget);
    await tester.tap(find.text('仅删记录 (2)'));
    await tester.pumpAndSettle();

    expect(ctrl.transfers, isEmpty);
    final prefs = await SharedPreferences.getInstance();
    expect(
      prefs.getStringList('deleted_transfer_ids'),
      containsAll(['rec_file_1', 'rec_text_1', 'rec_remote_only']),
    );
  });

  testWidgets('AppToast shows themed top floating pill and dismisses cleanly', (tester) async {
    await tester.pumpWidget(const MobileHubApp(autoInit: false));
    await tester.pumpAndSettle();

    AppToast.show('已仅删除记录');
    await tester.pump(const Duration(milliseconds: 250));
    expect(find.text('已仅删除记录'), findsOneWidget);
    expect(find.byIcon(Icons.check_rounded), findsOneWidget);

    AppToast.show('连接电脑失败', kind: AppToastKind.error);
    await tester.pump(const Duration(milliseconds: 250));
    expect(find.text('连接电脑失败'), findsOneWidget);
    expect(find.byIcon(Icons.priority_high_rounded), findsOneWidget);

    // Wait for auto-dismiss timer + reverse animation
    await tester.pump(const Duration(milliseconds: 3000));
    await tester.pumpAndSettle();
    expect(find.text('连接电脑失败'), findsNothing);
  });

  test('AppOrientation locks portrait on phones and allows rotation on tablets', () {
    // Phone (portrait or landscape logical size, shortestSide < 600dp)
    expect(AppOrientation.isTablet(logicalSize: const Size(411, 914)), isFalse);
    expect(AppOrientation.isTablet(logicalSize: const Size(914, 411)), isFalse);
    expect(
      AppOrientation.defaultOrientations(logicalSize: const Size(411, 914)),
      equals(const [DeviceOrientation.portraitUp]),
    );

    // Tablet / unfolded foldable (shortestSide >= 600dp)
    expect(AppOrientation.isTablet(logicalSize: const Size(768, 1024)), isTrue);
    expect(AppOrientation.isTablet(logicalSize: const Size(1024, 768)), isTrue);
    expect(
      AppOrientation.defaultOrientations(logicalSize: const Size(768, 1024)),
      equals(const [
        DeviceOrientation.portraitUp,
        DeviceOrientation.portraitDown,
        DeviceOrientation.landscapeLeft,
        DeviceOrientation.landscapeRight,
      ]),
    );
  });

  testWidgets('MiniMarkdown renders headings, lists, code fences, links, and GFM tables', (tester) async {
    const sample = '''
### 更新概览

**已完成** [SessionPage.cs](file:///D:/Workspace/MyHub/DeskHub/SessionPage.cs) 与 `MiniMarkdown`。

- [x] 支持表格渲染
- 清理原始 Markdown 符号

| 工具 | 状态 |
| :--- | :---: |
| Orca | **支持** |
| Codex | `queue` |

```dart
final x = 42;
```
''';

    await tester.pumpWidget(
      MaterialApp(
        theme: buildMobileHubTheme(Brightness.light),
        home: const Scaffold(
          body: SingleChildScrollView(
            child: MiniMarkdown(data: sample),
          ),
        ),
      ),
    );
    await tester.pumpAndSettle();

    expect(find.textContaining('更新概览'), findsOneWidget);
    expect(find.textContaining('SessionPage.cs'), findsOneWidget);
    expect(find.textContaining('file:///'), findsNothing);
    expect(find.textContaining('支持表格渲染'), findsOneWidget);
    expect(find.text('Orca'), findsOneWidget);
    expect(find.text('dart'), findsOneWidget);
    expect(find.textContaining('final x = 42;'), findsOneWidget);
  });

  testWidgets('MiniMarkdown parses ::orca-visual directives safely and invokes visualBuilder', (tester) async {
    expect(
      tryParseOrcaVisualLine('::orca-visual{file="composer-ghost-options-01.html" title="方案对比"}')?.file,
      'composer-ghost-options-01.html',
    );
    expect(tryParseOrcaVisualLine('::orca-visual{file="../secret.html"}'), isNull);
    expect(tryParseOrcaVisualLine('::orca-visual{file="con.html"}'), isNull);
    expect(tryParseOrcaVisualLine('::orca-visual{file="plain.txt"}'), isNull);

    String? builtFile;
    String? builtTitle;
    await tester.pumpWidget(
      MaterialApp(
        theme: buildMobileHubTheme(Brightness.light),
        home: Scaffold(
          body: MiniMarkdown(
            data: '请挑一个：\n\n::orca-visual{file="demo-1.html" title="按钮方案"}',
            visualBuilder: (file, title) {
              builtFile = file;
              builtTitle = title;
              return Text('VISUAL:$file:$title');
            },
          ),
        ),
      ),
    );
    await tester.pumpAndSettle();

    expect(builtFile, 'demo-1.html');
    expect(builtTitle, '按钮方案');
    expect(find.text('VISUAL:demo-1.html:按钮方案'), findsOneWidget);
    expect(find.textContaining('::orca-visual'), findsNothing);
  });

  test('OrcaVisualLayoutState computes overflow fractions cleanly', () {
    const initial = OrcaVisualLayoutState();
    expect(initial.hasHorizontalOverflow, isFalse);

    final wide = OrcaVisualLayoutState.fromMap(
      {
        'autoNeeded': true,
        'isWide': true,
        'contentWidth': 760,
        'viewportWidth': 340,
        'mode': 'auto',
      },
      initial,
    );
    expect(wide.hasHorizontalOverflow, isTrue);
    expect(wide.maxScrollLeft, 420);
    expect(wide.thumbFraction, closeTo(340 / 760, 0.001));
    expect(wide.scrollFraction, 0.0);

    final scrolled = wide.copyWith(scrollLeft: 210);
    expect(scrolled.scrollFraction, closeTo(0.5, 0.001));
  });

  testWidgets('TopConnectionBar matches settings button height to connection pill', (tester) async {
    final ctrl = HubController();
    addTearDown(ctrl.dispose);

    await tester.pumpWidget(
      MaterialApp(
        theme: buildMobileHubTheme(Brightness.light),
        home: Scaffold(
          body: TopConnectionBar(
            controller: ctrl,
            onTapConnection: () {},
            onTapSettings: () {},
          ),
        ),
      ),
    );
    await tester.pumpAndSettle();

    final pillFinder = find.ancestor(
      of: find.textContaining('点击连接'),
      matching: find.byType(InkWell),
    ).first;
    final settingsFinder = find.ancestor(
      of: find.byIcon(Icons.settings_outlined),
      matching: find.byType(InkWell),
    ).first;
    final pillH = tester.getSize(pillFinder).height;
    final settingsH = tester.getSize(settingsFinder).height;
    expect(settingsH, closeTo(pillH, 0.5));
  });

  test('HubController.parseRemoteMatchCode parses hostId and 6-digit PIN formats cleanly', () {
    expect(HubController.parseRemoteMatchCode('a3f91c2b8e047d51-839201'), ('a3f91c2b8e047d51', '839201'));
    expect(HubController.parseRemoteMatchCode('MYHUB:a3f91c2b8e047d51#123456'), ('a3f91c2b8e047d51', '123456'));
    expect(HubController.parseRemoteMatchCode('a3f91c2b8e047d51 004219'), ('a3f91c2b8e047d51', '004219'));
    expect(HubController.parseRemoteMatchCode('bad-12345'), isNull);
    expect(HubController.parseRemoteMatchCode('a3f91c2b8e047d51'), isNull);
  });

  testWidgets('MiniMarkdown renders Orca generated image-ref and Markdown local images inline', (tester) async {
    final built = <String>[];
    const sample =
        '@C:\\Users\\DemoUser\\.codex\\generated_images\\01a2a37d\\exec-demo.png\n'
        'Generated image\n\n'
        '![CertManager 效果图](file:///C:/Users/DemoUser/Pictures/mockup.webp)\n'
        '说明文字保留。';

    expect(extractLocalImagePaths(sample), [
      r'C:\Users\DemoUser\.codex\generated_images\01a2a37d\exec-demo.png',
      r'C:\Users\DemoUser\Pictures\mockup.webp',
    ]);

    await tester.pumpWidget(
      MaterialApp(
        theme: buildMobileHubTheme(Brightness.light),
        home: Scaffold(
          body: MiniMarkdown(
            data: sample,
            imageBuilder: (path, alt) {
              built.add('$path|${alt ?? ''}');
              return Text('IMG:$path:${alt ?? ''}');
            },
          ),
        ),
      ),
    );
    await tester.pumpAndSettle();

    expect(built, [
      r'C:\Users\DemoUser\.codex\generated_images\01a2a37d\exec-demo.png|',
      r'C:\Users\DemoUser\Pictures\mockup.webp|CertManager 效果图',
    ]);
    expect(find.textContaining('Generated image'), findsNothing);
    expect(find.textContaining('说明文字保留。'), findsOneWidget);
  });

  testWidgets('MiniMarkdown turns standalone local HTML link into visual preview and fires onTapLink', (tester) async {
    String? visualFile;
    String? visualTitle;
    String? tappedLabel;
    String? tappedUrl;

    const sample =
        '已做成可操作的网页，并在 Edge 中打开。\n\n'
        '**[打开 CertManager 2.0 交互预览](file:///C:/Users/DemoUser/Downloads/CertManager-Preview.html)**\n\n'
        '也可以点开 [说明文档](file:///C:/Users/DemoUser/Downloads/guide.html) 查看。';

    await tester.pumpWidget(
      MaterialApp(
        theme: buildMobileHubTheme(Brightness.light),
        home: Scaffold(
          body: MiniMarkdown(
            data: sample,
            visualBuilder: (file, title) {
              visualFile = file;
              visualTitle = title;
              return Text('HTML_CARD:$file:${title ?? ''}');
            },
            onTapLink: (label, url) {
              tappedLabel = label;
              tappedUrl = url;
            },
          ),
        ),
      ),
    );
    await tester.pumpAndSettle();

    expect(visualFile, r'C:\Users\DemoUser\Downloads\CertManager-Preview.html');
    expect(visualTitle, '打开 CertManager 2.0 交互预览');
    expect(find.text('HTML_CARD:C:\\Users\\DemoUser\\Downloads\\CertManager-Preview.html:打开 CertManager 2.0 交互预览'), findsOneWidget);

    expect(
      resolveLocalFileUrlOrPath('file:///C:/Users/DemoUser/Downloads/guide.html'),
      r'C:\Users\DemoUser\Downloads\guide.html',
    );
    expect(isLocalHtmlPath(r'C:\Users\DemoUser\Downloads\guide.html'), isTrue);
    expect(tappedLabel, isNull);
    expect(tappedUrl, isNull);
  });

  test('HubController persists AI context filter preference across restarts', () async {
    SharedPreferences.setMockInitialValues({});
    final ctrl1 = HubController();
    addTearDown(ctrl1.dispose);
    await ctrl1.initStorageForTest();
    expect(ctrl1.aiContextFilter, 0);

    await ctrl1.setAiContextFilter(1);
    expect(ctrl1.aiContextFilter, 1);

    final ctrl2 = HubController();
    addTearDown(ctrl2.dispose);
    await ctrl2.initStorageForTest();
    expect(ctrl2.aiContextFilter, 1);

    await ctrl2.setAiContextFilter(99);
    expect(ctrl2.aiContextFilter, 2);
  });

  testWidgets('PcTab replaces screenshot tile with dynamic 屏幕复制 / 屏幕扩展 toggle', (tester) async {
    SharedPreferences.setMockInitialValues({});
    final ctrl = HubController();
    addTearDown(ctrl.dispose);
    await ctrl.initStorageForTest();

    await tester.pumpWidget(
      MaterialApp(
        theme: buildMobileHubTheme(Brightness.dark),
        home: Scaffold(
          body: PcTab(controller: ctrl),
        ),
      ),
    );
    await tester.pumpAndSettle();

    expect(find.text('截屏取图'), findsNothing);
    expect(find.text('屏幕复制'), findsOneWidget);

    ctrl.applyDisplayModeForTest('extend');
    await tester.pumpAndSettle();
    expect(find.text('屏幕复制'), findsOneWidget);
    expect(ctrl.nextDisplayModeTarget, 'clone');

    ctrl.applyDisplayModeForTest('clone');
    await tester.pumpAndSettle();
    expect(find.text('屏幕扩展'), findsOneWidget);
    expect(ctrl.nextDisplayModeTarget, 'extend');

    ctrl.applyDisplayModeForTest('internal');
    await tester.pumpAndSettle();
    expect(find.text('屏幕扩展'), findsOneWidget);
    expect(ctrl.nextDisplayModeTarget, 'extend');

    ctrl.applyDisplayModeForTest('external');
    await tester.pumpAndSettle();
    expect(find.text('屏幕扩展'), findsOneWidget);
    expect(ctrl.nextDisplayModeTarget, 'extend');
  });

  testWidgets('AiTab pins quota, search bar, and filter chips while session list scrolls', (tester) async {
    SharedPreferences.setMockInitialValues({});
    final ctrl = HubController();
    addTearDown(ctrl.dispose);
    await ctrl.initStorageForTest();
    ctrl.applyAiRowsForTest(
      List.generate(
        20,
        (i) => AiSessionRow(
          key: 'sess_$i',
          source: 'Orca',
          label: 'Orca · Antigravity',
          title: 'Session Item #$i',
          state: i == 0 ? '运行中' : '已完成',
          clock: '21:20',
          time: 1000 - i,
          project: 'MyHub',
          model: 'Gemini Neon',
        ),
      ),
    );

    await tester.pumpWidget(
      MaterialApp(
        theme: buildMobileHubTheme(Brightness.dark),
        home: Scaffold(
          body: AiTab(controller: ctrl),
        ),
      ),
    );
    await tester.pumpAndSettle();

    final quotaTopBefore = tester.getTopLeft(find.text('Codex 剩余额度')).dy;
    final chipTopBefore = tester.getTopLeft(find.text('全部 (20)')).dy;
    final firstRowTopBefore = tester.getTopLeft(find.text('Session Item #0')).dy;

    await tester.drag(find.byType(ListView), const Offset(0, -320));
    await tester.pumpAndSettle();

    expect(tester.getTopLeft(find.text('Codex 剩余额度')).dy, quotaTopBefore);
    expect(tester.getTopLeft(find.text('全部 (20)')).dy, chipTopBefore);
    expect(
      find.text('Session Item #0').evaluate().isEmpty ||
          tester.getTopLeft(find.text('Session Item #0')).dy < firstRowTopBefore,
      isTrue,
    );
  });

  testWidgets('AiTab matches DeskHub status colors: running mint, completed blue, waiting amber, failed danger',
      (tester) async {
    SharedPreferences.setMockInitialValues({});
    final ctrl = HubController();
    addTearDown(ctrl.dispose);
    await ctrl.initStorageForTest();
    ctrl.applyAiRowsForTest(const [
      AiSessionRow(
        key: 's_run',
        source: 'Orca',
        label: 'Orca · Antigravity',
        title: 'Run Task',
        state: '运行中',
        clock: '11:03',
        time: 4000,
      ),
      AiSessionRow(
        key: 's_done',
        source: 'Orca',
        label: 'Orca · Codex',
        title: 'Done Task',
        state: '已完成',
        clock: '10:41',
        time: 3000,
      ),
      AiSessionRow(
        key: 's_wait',
        source: 'Codex',
        label: 'Codex',
        title: 'Wait Task',
        state: '待确认',
        clock: '10:30',
        time: 2000,
      ),
      AiSessionRow(
        key: 's_fail',
        source: 'Codex',
        label: 'Codex',
        title: 'Fail Task',
        state: '失败',
        clock: '10:20',
        time: 1000,
      ),
    ]);

    await tester.pumpWidget(
      MaterialApp(
        theme: buildMobileHubTheme(Brightness.light),
        home: Scaffold(body: AiTab(controller: ctrl)),
      ),
    );
    await tester.pumpAndSettle();

    final c = MobileHubColors.cloud;
    expect(tester.widget<Text>(find.text('运行中')).style?.color, c.mint);
    expect(tester.widget<Text>(find.text('已完成')).style?.color, c.blue);
    expect(tester.widget<Text>(find.text('待确认')).style?.color, c.amber);
    expect(tester.widget<Text>(find.text('失败')).style?.color, c.danger);
  });

  test('HubController gates telemetry to foreground PC tab and pauses discovery in background', () async {
    SharedPreferences.setMockInitialValues({});
    final ctrl = HubController();
    addTearDown(ctrl.dispose);
    await ctrl.initStorageForTest();

    expect(ctrl.isInBackground, isFalse);
    expect(ctrl.wantTelemetry, isFalse);

    // Switching to PC tab (index 3) in foreground enables telemetry
    ctrl.setActiveTab(3);
    expect(ctrl.wantTelemetry, isTrue);

    // Going to background immediately disables telemetry and stops UDP discovery
    ctrl.setAppForeground(false);
    expect(ctrl.isInBackground, isTrue);
    expect(ctrl.wantTelemetry, isFalse);
    expect(ctrl.discovery.isRunning, isFalse);

    // Returning to foreground on PC tab re-enables telemetry; switching to AI tab disables it
    ctrl.setAppForeground(true);
    expect(ctrl.isInBackground, isFalse);
    expect(ctrl.wantTelemetry, isTrue);

    ctrl.setActiveTab(2);
    expect(ctrl.wantTelemetry, isFalse);

    // Theme changes update scoped themeModeListenable
    await ctrl.setThemeMode(ThemeMode.dark);
    expect(ctrl.themeModeListenable.value, ThemeMode.dark);
  });

  testWidgets('MobileHub supports horizontal swipe between tabs and syncs bottom bar', (tester) async {
    await tester.pumpWidget(const MobileHubApp(autoInit: false));
    await tester.pumpAndSettle();

    // Initially on 语音 tab (index 0)
    expect(tester.widget<NavigationBar>(find.byType(NavigationBar)).selectedIndex, 0);
    expect(find.text('按住说话'), findsOneWidget);

    // Swipe left -> 互传 (index 1)
    await tester.fling(find.byType(PageView), const Offset(-400, 0), 1000);
    await tester.pumpAndSettle();
    expect(tester.widget<NavigationBar>(find.byType(NavigationBar)).selectedIndex, 1);
    expect(find.text('跨端传输助手'), findsOneWidget);

    // Swipe left -> AI 看板 (index 2)
    await tester.fling(find.byType(PageView), const Offset(-400, 0), 1000);
    await tester.pumpAndSettle();
    expect(tester.widget<NavigationBar>(find.byType(NavigationBar)).selectedIndex, 2);
    expect(find.text('Codex 剩余额度'), findsOneWidget);

    // Swipe left -> 电脑 (index 3)
    await tester.fling(find.byType(PageView), const Offset(-400, 0), 1000);
    await tester.pumpAndSettle();
    expect(tester.widget<NavigationBar>(find.byType(NavigationBar)).selectedIndex, 3);
    expect(find.text('CPU'), findsOneWidget);

    // Swipe right -> AI 看板 (index 2)
    await tester.fling(find.byType(PageView), const Offset(400, 0), 1000);
    await tester.pumpAndSettle();
    expect(tester.widget<NavigationBar>(find.byType(NavigationBar)).selectedIndex, 2);

    // Tapping an adjacent bottom tab jumps immediately without slide animation
    await tester.tap(find.text('互传'));
    await tester.pump();
    final pv = tester.widget<PageView>(find.byType(PageView));
    expect(pv.controller?.page, 1.0);
    expect(tester.widget<NavigationBar>(find.byType(NavigationBar)).selectedIndex, 1);
  });

  testWidgets('VoiceTab talk button only responds inside its circular boundary', (tester) async {
    SharedPreferences.setMockInitialValues({});
    final ctrl = HubController();
    addTearDown(ctrl.dispose);
    await ctrl.initStorageForTest();
    var requireConnectCalls = 0;

    await tester.pumpWidget(
      MaterialApp(
        theme: buildMobileHubTheme(Brightness.dark),
        home: Scaffold(
          body: VoiceTab(
            controller: ctrl,
            onRequireConnect: () => requireConnectCalls++,
          ),
        ),
      ),
    );
    await tester.pumpAndSettle();

    final clipRect = tester.getRect(find.byType(ClipOval).first);
    // Tap outside the circle in the bounding box top-left corner -> must NOT trigger
    await tester.tapAt(clipRect.topLeft + const Offset(4, 4));
    await tester.pumpAndSettle();
    expect(requireConnectCalls, 0);

    // Tap inside the circle center -> triggers cleanly
    await tester.tapAt(clipRect.center);
    await tester.pumpAndSettle();
    expect(requireConnectCalls, 1);
  });

  testWidgets('AiTab chat-only filter empty state exposes quick switch to full context and retry', (tester) async {
    SharedPreferences.setMockInitialValues({'ai_context_filter': 1});
    final ctrl = HubController();
    addTearDown(ctrl.dispose);
    await ctrl.initStorageForTest();
    expect(ctrl.aiContextFilter, 1);

    ctrl.applyAiRowsForTest(const [
      AiSessionRow(
        key: 'orca/s-filter',
        source: 'Orca',
        label: 'Orca · Antigravity',
        title: 'Tool Heavy Session',
        state: '运行中',
        clock: '15:40',
        time: 5000,
        canReply: true,
        activity: '执行命令 · dotnet test',
      ),
    ]);

    await tester.pumpWidget(
      MaterialApp(
        theme: buildMobileHubTheme(Brightness.light),
        home: Scaffold(
          body: AiTab(controller: ctrl),
        ),
      ),
    );
    await tester.pumpAndSettle();

    await tester.tap(find.text('Tool Heavy Session'));
    await tester.pump();
    await tester.pump(const Duration(milliseconds: 400));

    // Opens with memorized 仅对话 filter and shows actionable recovery buttons instead of dead blank screen
    expect(find.text('仅对话'), findsOneWidget);
    expect(find.text('查看全部上下文'), findsOneWidget);
    expect(find.text('重新加载'), findsOneWidget);

    // Tapping 查看全部上下文 switches persisted filter to 0 (全部上下文)
    await tester.tap(find.text('查看全部上下文'));
    await tester.pump();
    await tester.pump(const Duration(milliseconds: 100));
    expect(ctrl.aiContextFilter, 0);
  });

  test('AiInteractivePrompt parses structured multi-question payload and selected answers', () {
    final prompt = AiInteractivePrompt.fromJson({
      'promptKind': 'question',
      'itemId': 'q-42',
      'revision': 2,
      'resolved': true,
      'title': '选择迁移方案',
      'questions': [
        {
          'id': 'q1',
          'header': '迁移方式',
          'question': '希望怎么执行迁移？',
          'multiSelect': false,
          'allowOther': true,
          'options': [
            {
              'id': 'o1',
              'label': '方案一',
              'description': '一步到位替换',
              'recommended': true,
            },
            {
              'id': 'o2',
              'label': '方案二',
              'description': '分阶段灰度',
              'recommended': false,
            },
          ],
          'selectedOptionIds': ['o1'],
        },
        {
          'id': 'q2',
          'header': '补充说明',
          'question': '是否自动推送？',
          'multiSelect': false,
          'allowOther': true,
          'options': [
            {'id': 'o1', 'label': '立即推送'},
          ],
          'selectedOptionIds': <String>[],
          'selectedOther': '稍后手动推送',
        },
      ],
    });

    expect(prompt.isApproval, isFalse);
    expect(prompt.resolved, isTrue);
    expect(prompt.questions.length, 2);
    expect(prompt.questions[0].options[0].recommended, isTrue);
    expect(prompt.questions[0].selectedLabels, ['方案一']);
    expect(prompt.questions[1].selectedLabels, ['稍后手动推送']);
  });

  testWidgets('OrcaInteractivePromptDock handles multi-question selection, custom other input, and submission', (tester) async {
    String? sentPayload;
    var remoteCalls = 0;

    final prompt = AiInteractivePrompt(
      promptKind: 'question',
      itemId: 'q-live-1',
      revision: 1,
      resolved: false,
      title: '请选择处理方案',
      questions: const [
        AiPromptQuestion(
          id: 'q1',
          header: '架构方案',
          question: '优先采用哪种实现？',
          multiSelect: false,
          allowOther: true,
          options: [
            AiPromptOption(id: 'o1', label: '方案一', description: '一步到位', recommended: true),
            AiPromptOption(id: 'o2', label: '方案二', description: '最小改动'),
          ],
        ),
        AiPromptQuestion(
          id: 'q2',
          header: '发布方式',
          question: '完成后如何发布？',
          multiSelect: false,
          allowOther: true,
          options: [
            AiPromptOption(id: 'o1', label: '打包并互传'),
          ],
        ),
      ],
    );

    await tester.pumpWidget(
      MaterialApp(
        theme: buildMobileHubTheme(Brightness.light),
        home: Scaffold(
          body: Align(
            alignment: Alignment.bottomCenter,
            child: OrcaInteractivePromptDock(
              prompt: prompt,
              canReply: true,
              sending: false,
              onSendSelection: (v) => sentPayload = v,
              onOpenRemoteDesktop: () => remoteCalls++,
            ),
          ),
        ),
      ),
    );
    await tester.pumpAndSettle();

    expect(find.text('待确认'), findsOneWidget);
    expect(find.text('1 / 2'), findsOneWidget);
    expect(find.text('推荐'), findsOneWidget);

    // Select option 1 on Q1 and move to Q2
    await tester.tap(find.text('方案一'));
    await tester.pumpAndSettle();
    await tester.tap(find.text('下一题'));
    await tester.pumpAndSettle();

    expect(find.text('2 / 2'), findsOneWidget);
    // Choose custom other answer on Q2
    await tester.tap(find.text('其他（自定义回答）'));
    await tester.pumpAndSettle();
    await tester.enterText(find.byType(TextField), '仅本地构建');
    await tester.pumpAndSettle();

    // Submit combined formatted selection
    await tester.tap(find.text('发送选择'));
    await tester.pumpAndSettle();
    expect(sentPayload, '1. 架构方案：方案一\n2. 发布方式：仅本地构建');

    // Verify remote desktop fallback button
    await tester.tap(find.text('远程桌面点选'));
    await tester.pumpAndSettle();
    expect(remoteCalls, 1);
  });

  testWidgets('OrcaResolvedPromptCard highlights selected answer and toggles full option list', (tester) async {
    const prompt = AiInteractivePrompt(
      promptKind: 'question',
      itemId: 'q-done-1',
      revision: 3,
      resolved: true,
      title: '是否合并提交？',
      questions: [
        AiPromptQuestion(
          id: 'q1',
          header: '合并策略',
          question: '是否使用 Rebase 合并？',
          options: [
            AiPromptOption(id: 'o1', label: '使用 Rebase', recommended: true),
            AiPromptOption(id: 'o2', label: '暂不合并'),
          ],
          selectedOptionIds: ['o1'],
        ),
      ],
    );

    await tester.pumpWidget(
      MaterialApp(
        theme: buildMobileHubTheme(Brightness.dark),
        home: const Scaffold(
          body: Padding(
            padding: EdgeInsets.all(12),
            child: OrcaResolvedPromptCard(
              prompt: prompt,
              timestampText: '16:12:00',
            ),
          ),
        ),
      ),
    );
    await tester.pumpAndSettle();

    expect(find.text('已确认'), findsOneWidget);
    expect(find.text('使用 Rebase'), findsOneWidget);
    // Unselected option is collapsed by default
    expect(find.text('暂不合并'), findsNothing);
    expect(find.text('全部选项 (2)'), findsOneWidget);

    await tester.tap(find.text('全部选项 (2)'));
    await tester.pumpAndSettle();
    expect(find.text('暂不合并'), findsOneWidget);
    expect(find.text('收起选项'), findsOneWidget);
    expect(find.text('推荐'), findsOneWidget);
  });

  testWidgets('OrcaInteractivePromptDock adapts footer hint across standalone Codex, Antigravity, and read-only sources', (tester) async {
    const approvalPrompt = AiInteractivePrompt(
      promptKind: 'approval',
      itemId: 'codex-ap-1',
      revision: 1,
      resolved: false,
      title: '执行终端命令？',
      description: 'dotnet build -c Release',
      questions: [
        AiPromptQuestion(
          id: 'a1',
          header: '执行终端命令？',
          question: 'dotnet build -c Release',
          options: [
            AiPromptOption(id: 'allow', label: '允许', recommended: true, intent: 'allow_once'),
            AiPromptOption(id: 'deny', label: '拒绝', intent: 'reject_once'),
          ],
        ),
      ],
    );

    await tester.pumpWidget(
      MaterialApp(
        theme: buildMobileHubTheme(Brightness.light),
        home: Scaffold(
          body: OrcaInteractivePromptDock(
            prompt: approvalPrompt,
            source: 'Codex',
            canReply: true,
            sending: false,
            onSendSelection: (_) {},
            onOpenRemoteDesktop: () {},
          ),
        ),
      ),
    );
    await tester.pumpAndSettle();
    expect(find.text('需要审批'), findsOneWidget);
    expect(find.textContaining('官方 Codex CLI'), findsOneWidget);

    await tester.pumpWidget(
      MaterialApp(
        theme: buildMobileHubTheme(Brightness.light),
        home: Scaffold(
          body: OrcaInteractivePromptDock(
            prompt: approvalPrompt,
            source: 'Antigravity',
            canReply: true,
            sending: false,
            onSendSelection: (_) {},
            onOpenRemoteDesktop: () {},
          ),
        ),
      ),
    );
    await tester.pumpAndSettle();
    expect(find.textContaining('官方 agy CLI'), findsOneWidget);

    await tester.pumpWidget(
      MaterialApp(
        theme: buildMobileHubTheme(Brightness.light),
        home: Scaffold(
          body: OrcaInteractivePromptDock(
            prompt: approvalPrompt,
            source: 'DeepSeek Harness',
            canReply: false,
            sending: false,
            onSendSelection: (_) {},
            onOpenRemoteDesktop: () {},
          ),
        ),
      ),
    );
    await tester.pumpAndSettle();
    expect(find.text('发送选择'), findsNothing);
    expect(find.text('远程桌面点选'), findsOneWidget);
    expect(find.textContaining('当前来源暂无外部提交接口'), findsOneWidget);
  });

  testWidgets('TransferTab exposes auto/manual receive mode setting and manual offers stay clean pending records', (tester) async {
    SharedPreferences.setMockInitialValues({});
    final ctrl = HubController();
    addTearDown(ctrl.dispose);
    await ctrl.initStorageForTest();
    expect(ctrl.autoAcceptFiles, isTrue);

    await tester.pumpWidget(
      MaterialApp(
        theme: buildMobileHubTheme(Brightness.light),
        home: Scaffold(
          body: TransferTab(
            controller: ctrl,
            onRequireConnect: () {},
          ),
        ),
      ),
    );
    await tester.pumpAndSettle();

    // Header shows 自动接收 pill by default; tap to open 互传接收设置 sheet and switch to 手动接收
    expect(find.text('自动接收'), findsOneWidget);
    await tester.tap(find.text('自动接收'));
    await tester.pumpAndSettle();

    expect(find.text('互传接收设置'), findsOneWidget);
    await tester.tap(find.text('手动接收'));
    await tester.pumpAndSettle();
    expect(ctrl.autoAcceptFiles, isFalse);

    await tester.tap(find.text('完成'));
    await tester.pumpAndSettle();
    expect(find.text('手动接收'), findsOneWidget);

    // Incoming file offer in manual mode must NOT create a stuck queued TransferTask
    ctrl.handleIncomingOffersForTest(const [
      TransferRecord(
        id: 'offer-manual-1',
        direction: 'pc_to_phone',
        name: 'MobileHub-1.5.67.apk',
        size: 75000000,
        mime: 'application/vnd.android.package-archive',
        timestamp: 1767225600000,
        source: 'file',
        downloadUrl: '/api/files/offer-manual-1',
      ),
    ]);
    await tester.pumpAndSettle();

    expect(ctrl.liveTransferTasks, isEmpty);
    expect(find.text('MobileHub-1.5.67.apk'), findsOneWidget);
    expect(find.text('下载'), findsOneWidget);
    expect(find.text('取消'), findsNothing);
  });

  test('TransferTask copyWith supports clearing status note and error cleanly', () {
    const t = TransferTask(
      id: 'pc_1',
      name: 'demo.apk',
      direction: 'pc_to_phone',
      source: 'file',
      totalBytes: 1000,
      transferredBytes: 770,
      status: TransferTaskStatus.transferring,
      note: '等待网络重连，恢复后自动断点续传…',
      error: '旧错误',
    );
    final resumed = t.copyWith(bytesPerSec: 512000, clearNote: true, clearError: true);
    expect(resumed.note, isNull);
    expect(resumed.error, isNull);
    expect(resumed.transferredBytes, 770);
    expect(resumed.fraction, closeTo(0.77, 0.001));
  });

  testWidgets('TransferTab downloading card stays shrink-wrapped instead of stretching to maxBubbleWidth', (tester) async {
    SharedPreferences.setMockInitialValues({'auto_accept_files': false});
    final ctrl = HubController();
    addTearDown(ctrl.dispose);
    await ctrl.initStorageForTest();
    await ctrl.setAutoAcceptFiles(false);

    ctrl.handleIncomingOffersForTest(const [
      TransferRecord(
        id: 'idle-apk',
        direction: 'pc_to_phone',
        name: 'MobileHub-1.5.68.apk',
        size: 75432444,
        mime: 'application/vnd.android.package-archive',
        timestamp: 1767225600000,
        source: 'file',
        downloadUrl: '/api/files/idle-apk',
      ),
    ]);

    await tester.pumpWidget(
      MaterialApp(
        theme: buildMobileHubTheme(Brightness.light),
        home: Scaffold(
          body: SizedBox(
            width: 420,
            child: TransferTab(
              controller: ctrl,
              onRequireConnect: () {},
            ),
          ),
        ),
      ),
    );
    await tester.pumpAndSettle();

    final idleCardFinder = find.ancestor(
      of: find.text('MobileHub-1.5.68.apk'),
      matching: find.byType(Container),
    );
    final idleWidth = tester.getSize(idleCardFinder.first).width;

    // Start download on a second identical record (in auto mode -> enters queued/live state)
    await ctrl.setAutoAcceptFiles(true);
    ctrl.handleIncomingOffersForTest(const [
      TransferRecord(
        id: 'dl-apk',
        direction: 'pc_to_phone',
        name: 'MobileHub-1.5.69.apk',
        size: 75432444,
        mime: 'application/vnd.android.package-archive',
        timestamp: 1767225601000,
        source: 'file',
        downloadUrl: '/api/files/dl-apk',
      ),
    ]);
    await tester.pump();
    await tester.pump(const Duration(milliseconds: 50));

    final dlBarWidth = tester.getSize(find.byType(LinearProgressIndicator).first).width;
    // Progress bar + card padding (20) must stay tightly aligned to the idle card width (not stretched to 84% of 420 = 352.8)
    expect(dlBarWidth + 20, lessThanOrEqualTo(idleWidth + 8));
  });

  testWidgets('KeyboardInsetSpacer tracks per-frame native IME animation height smoothly without snapping', (tester) async {
    addTearDown(() {
      NativeBridge.imeAnimating.value = false;
      NativeBridge.imeBottomPx.value = 0;
    });

    await tester.pumpWidget(
      const MediaQuery(
        data: MediaQueryData(
          devicePixelRatio: 3.0,
          viewInsets: EdgeInsets.only(bottom: 0),
          viewPadding: EdgeInsets.only(bottom: 24),
        ),
        child: Directionality(
          textDirection: TextDirection.ltr,
          child: Align(
            alignment: Alignment.bottomCenter,
            child: KeyboardInsetSpacer(),
          ),
        ),
      ),
    );

    // Settled with IME hidden -> rests cleanly on safe bottom gesture bar (24dp)
    expect(tester.getSize(find.byType(KeyboardInsetSpacer)).height, 24.0);

    // Android IME starts animating down (450px / 3.0 dpr = 150dp) while Flutter viewInsets already snapped to 0
    NativeBridge.imeAnimating.value = true;
    NativeBridge.imeBottomPx.value = 450;
    await tester.pump();
    expect(tester.getSize(find.byType(KeyboardInsetSpacer)).height, 150.0);

    // Mid-dismissal frame (120px / 3.0 dpr = 40dp)
    NativeBridge.imeBottomPx.value = 120;
    await tester.pump();
    expect(tester.getSize(find.byType(KeyboardInsetSpacer)).height, 40.0);

    // Dismissal finishes -> smoothly settles on safeBottom (24dp) with zero jump
    NativeBridge.imeBottomPx.value = 0;
    NativeBridge.imeAnimating.value = false;
    await tester.pump();
    expect(tester.getSize(find.byType(KeyboardInsetSpacer)).height, 24.0);
  });

  testWidgets('AiTab and session detail show loading spinner while connecting/reconnecting instead of empty or offline error', (tester) async {
    SharedPreferences.setMockInitialValues({'ai_context_filter': 1});
    final ctrl = HubController();
    addTearDown(ctrl.dispose);
    await ctrl.initStorageForTest();
    ctrl.setConnStateForTest(HubConnectionState.connecting, autoReconnecting: true);

    await tester.pumpWidget(
      MaterialApp(
        theme: buildMobileHubTheme(Brightness.dark),
        home: Scaffold(
          body: AiTab(controller: ctrl),
        ),
      ),
    );
    await tester.pump();
    expect(find.byType(CircularProgressIndicator), findsOneWidget);
    expect(find.text('正在连接电脑并同步 AI 会话…'), findsOneWidget);

    // Populate a row while still reconnecting, tap it, and verify the detail sheet shows loading instead of offline error
    ctrl.applyAiRowsForTest(const [
      AiSessionRow(
        key: 'codex/reconnect-test',
        source: 'Codex',
        label: 'Codex',
        title: 'Reconnecting Session',
        state: '已完成',
        clock: '19:10',
        time: 9000,
        canReply: true,
      ),
    ]);
    await tester.pump();
    await tester.tap(find.text('Reconnecting Session'));
    await tester.pump();
    await tester.pump(const Duration(milliseconds: 350));

    expect(find.text('正在连接电脑，恢复后自动加载…'), findsOneWidget);
    expect(find.text('读取会话上下文失败'), findsNothing);
  });

  testWidgets('OrcaQueuedMessagesTray matches Orca card: send-all, send-now, edit, delete, reorder, cap at 3, collapse', (tester) async {
    final snap = AiSessionActivitySnapshot.fromJson({
      'key': 'orca/s1',
      'source': 'Orca',
      'canReply': true,
      'replyHint': '',
      'items': const [],
      'queued': [
        {'id': 'q1', 'text': '你看看', 'state': 'waiting', 'mode': 'queue', 'timestamp': 1001, 'imageCount': 2, 'managed': true},
        {'id': 'q2', 'text': '你重新通过互传发送给我', 'state': 'waiting', 'mode': 'queue', 'timestamp': 1002, 'managed': true},
        {'id': 'q3', 'text': '第三条失败消息', 'state': 'returned', 'mode': 'queue', 'timestamp': 1003, 'reason': '连接超时', 'managed': true},
        {'id': 'q4', 'text': '第四条折叠消息', 'state': 'waiting', 'mode': 'queue', 'timestamp': 1004, 'targetAgent': 'codex', 'managed': true},
      ],
    });
    expect(snap.queued.length, 4);
    expect(snap.queued[0].managed, isTrue);
    expect(snap.queued[2].isReturned, isTrue);

    AiQueuedMessage? sentNow;
    int sendAllCalls = 0;
    AiQueuedMessage? deleted;
    String? editedText;
    List<String>? reordered;
    await tester.pumpWidget(
      MaterialApp(
        theme: buildMobileHubTheme(Brightness.dark),
        home: Scaffold(
          body: Align(
            alignment: Alignment.bottomCenter,
            child: OrcaQueuedMessagesTray(
              messages: snap.queued,
              canReply: true,
              sessionIsRunning: true,
              isOrca: true,
              currentProvider: 'Codex',
              onSendNow: (m) => sentNow = m,
              onSendAll: () => sendAllCalls++,
              onEditMessage: (_, text) async => editedText = text,
              onDeleteMessage: (m) => deleted = m,
              onReorderManaged: (ids) => reordered = ids,
            ),
          ),
        ),
      ),
    );
    await tester.pumpAndSettle();

    expect(find.text('已排队 · 4'), findsOneWidget);
    expect(find.text('全部发送'), findsOneWidget);
    expect(find.text('你看看'), findsOneWidget);
    expect(find.text('你重新通过互传发送给我'), findsOneWidget);
    expect(find.text('连接超时'), findsOneWidget);
    // 4th item is capped by default
    expect(find.text('第四条折叠消息'), findsNothing);
    expect(find.text('展开其余 1 条排队消息'), findsOneWidget);

    // Header 全部发送
    await tester.tap(find.text('全部发送'));
    await tester.pump();
    expect(sendAllCalls, 1);

    // Row 1 paper-plane send now
    await tester.tap(find.byIcon(Icons.send_outlined).first);
    await tester.pump();
    expect(sentNow?.id, 'q1');

    // Row 2 more menu -> 置顶优先发送
    await tester.tap(find.byIcon(Icons.more_horiz_rounded).at(1));
    await tester.pumpAndSettle();
    expect(find.text('置顶优先发送'), findsOneWidget);
    await tester.tap(find.text('置顶优先发送'));
    await tester.pumpAndSettle();
    expect(reordered, ['q2', 'q1', 'q3', 'q4']);

    // Row 1 more menu -> 编辑消息
    await tester.tap(find.byIcon(Icons.more_horiz_rounded).first);
    await tester.pumpAndSettle();
    await tester.tap(find.text('编辑消息'));
    await tester.pumpAndSettle();
    await tester.enterText(find.byType(TextField), '修改后的排队内容');
    await tester.tap(find.text('保存'));
    await tester.pumpAndSettle();
    expect(editedText, '修改后的排队内容');

    // Row 1 more menu -> 取消排队
    await tester.tap(find.byIcon(Icons.more_horiz_rounded).first);
    await tester.pumpAndSettle();
    await tester.tap(find.text('取消排队'));
    await tester.pumpAndSettle();
    expect(deleted?.id, 'q1');

    // Expand all 4
    await tester.tap(find.text('展开其余 1 条排队消息'));
    await tester.pumpAndSettle();
    expect(find.text('第四条折叠消息'), findsOneWidget);
    // Same-provider targetAgent='codex' is suppressed when currentProvider='Codex'
    expect(find.textContaining('切换至'), findsNothing);

    // Collapse header
    await tester.tap(find.text('已排队 · 4'));
    await tester.pumpAndSettle();
    expect(find.text('发送异常'), findsOneWidget);
    expect(find.text('你看看'), findsNothing);
  });

  testWidgets('OrcaQueuedMessagesTray suppresses same-provider tag and exposes steer button on native Orca items', (tester) async {
    const orcaCodex = AiSessionRow(
      key: 'codex/t1',
      source: 'Orca',
      label: 'Orca · Codex',
      title: 'Test',
      state: '运行中',
      clock: '23:30',
      time: 1000,
      canReply: true,
    );
    expect(orcaCodex.provider, 'Codex');

    final nativeMsgs = [
      const AiQueuedMessage(
        id: 'n1',
        text: '测试原生排队插队',
        state: 'waiting',
        mode: 'queue',
        timestamp: 2001,
        targetAgent: 'codex',
        managed: false,
      ),
      const AiQueuedMessage(
        id: 'n2',
        text: '切到 Claude 处理',
        state: 'waiting',
        mode: 'queue',
        timestamp: 2002,
        targetAgent: 'claude',
        managed: false,
      ),
    ];

    AiQueuedMessage? steered;
    await tester.pumpWidget(
      MaterialApp(
        theme: buildMobileHubTheme(Brightness.dark),
        home: Scaffold(
          body: Align(
            alignment: Alignment.bottomCenter,
            child: OrcaQueuedMessagesTray(
              messages: nativeMsgs,
              canReply: true,
              sessionIsRunning: true,
              isOrca: true,
              currentProvider: orcaCodex.provider,
              onSteerNative: (m) => steered = m,
            ),
          ),
        ),
      ),
    );
    await tester.pumpAndSettle();

    // No 全部发送 when no >=2 managed items
    expect(find.text('全部发送'), findsNothing);
    // Same-provider 'codex' hidden, genuine switch 'Claude' preserved
    expect(find.text('切换至 Codex'), findsNothing);
    expect(find.text('切换至 Claude'), findsOneWidget);
    // Paper-plane steer button present on native Orca items and triggers confirmation sheet
    expect(find.byIcon(Icons.send_outlined), findsNWidgets(2));
    await tester.tap(find.byIcon(Icons.send_outlined).first);
    await tester.pumpAndSettle();
    expect(find.text('立即发送'), findsOneWidget);
    await tester.tap(find.text('立即发送'));
    await tester.pumpAndSettle();
    expect(steered?.id, 'n1');
  });

  testWidgets('Settings sheet displays current MobileHub app version', (tester) async {
    SharedPreferences.setMockInitialValues({});
    final ctrl = HubController();
    addTearDown(ctrl.dispose);
    await ctrl.initStorageForTest();

    await tester.pumpWidget(
      MaterialApp(
        theme: buildMobileHubTheme(Brightness.light),
        home: Scaffold(
          body: Builder(
            builder: (ctx) => Center(
              child: FilledButton(
                onPressed: () => showSettingsSheet(ctx, ctrl),
                child: const Text('Open Settings'),
              ),
            ),
          ),
        ),
      ),
    );
    await tester.tap(find.text('Open Settings'));
    await tester.pumpAndSettle();

    expect(find.text('当前版本'), findsOneWidget);
    expect(find.textContaining('MobileHub v2.0.0'), findsOneWidget);
  });

  test('Local image and HTML link parsers handle filenames containing parentheses like (1)', () {
    final unencoded = tryParseLocalImageLine(
      '![scaled_1000019886(1).jpg](file:///C:/Users/DemoUser/Downloads/DeskHub/ai-attachments/scaled_1000019886(1).jpg)',
    );
    expect(unencoded, isNotNull);
    expect(unencoded!.path, r'C:\Users\DemoUser\Downloads\DeskHub\ai-attachments\scaled_1000019886(1).jpg');

    final encoded = tryParseLocalImageLine(
      '![scaled_1000019886(1).jpg](file:///C:/Users/DemoUser/Downloads/DeskHub/ai-attachments/scaled_1000019886%281%29.jpg)',
    );
    expect(encoded, isNotNull);
    expect(encoded!.path, r'C:\Users\DemoUser\Downloads\DeskHub\ai-attachments\scaled_1000019886(1).jpg');

    final htmlLink = tryParseStandaloneHtmlLinkLine(
      '[report(1).html](file:///C:/Users/DemoUser/Downloads/report(1).html)',
    );
    expect(htmlLink, isNotNull);
    expect(htmlLink!.file, r'C:\Users\DemoUser\Downloads\report(1).html');
  });

  testWidgets('OrcaCompletionPanel triggers, groups / commands & @ bots/files, and inserts tokens cleanly', (tester) async {
    final slashTrig = detectActiveCompletionTrigger(
      const TextEditingValue(text: '/comp', selection: TextSelection.collapsed(offset: 5)),
    );
    expect(slashTrig?.mode, 'slash');
    expect(slashTrig?.query, 'comp');

    final mentionTrig = detectActiveCompletionTrigger(
      const TextEditingValue(text: '帮我看 @ai_tab', selection: TextSelection.collapsed(offset: 11)),
    );
    expect(mentionTrig?.mode, 'mention');
    expect(mentionTrig?.query, 'ai_tab');

    // Emails and URLs must NOT trigger completions
    expect(
      detectActiveCompletionTrigger(
        const TextEditingValue(text: 'test@example.com', selection: TextSelection.collapsed(offset: 16)),
      ),
      isNull,
    );
    expect(
      detectActiveCompletionTrigger(
        const TextEditingValue(text: 'https://a.com/foo', selection: TextSelection.collapsed(offset: 17)),
      ),
      isNull,
    );

    final applied = applyCompletionToValue(
      const TextEditingValue(text: '帮我看 @ai_tab', selection: TextSelection.collapsed(offset: 11)),
      mentionTrig!,
      '@MobileHub/lib/pages/ai_tab.dart ',
    );
    expect(applied.text, '帮我看 @MobileHub/lib/pages/ai_tab.dart ');

    final res = AiCompletionResult.fromJson({
      'key': 'orca/s1',
      'mode': 'mention',
      'query': '',
      'workspace': r'D:\Workspace\MyHub',
      'items': [
        {'kind': 'bot', 'section': 'Bots', 'label': 'Git 管家', 'description': '处理 Git 操作', 'insertText': '@Git 管家 ', 'badge': '聊天'},
        {'kind': 'file', 'section': '文件', 'label': 'AGENTS.md', 'description': '', 'insertText': '@AGENTS.md ', 'badge': 'MD'},
      ],
    });
    expect(res.items.length, 2);

    AiCompletionItem? chosen;
    await tester.pumpWidget(
      MaterialApp(
        theme: buildMobileHubTheme(Brightness.dark),
        home: Scaffold(
          body: Align(
            alignment: Alignment.bottomCenter,
            child: OrcaCompletionPanel(
              mode: res.mode,
              query: res.query,
              items: res.items,
              loading: false,
              onSelect: (it) => chosen = it,
              onDismiss: () {},
            ),
          ),
        ),
      ),
    );
    await tester.pumpAndSettle();

    expect(find.text('Bots'), findsOneWidget);
    expect(find.text('Git 管家'), findsOneWidget);
    expect(find.text('聊天'), findsOneWidget);
    expect(find.text('文件'), findsOneWidget);
    expect(find.text('AGENTS.md'), findsOneWidget);

    await tester.tap(find.text('AGENTS.md'));
    await tester.pump();
    expect(chosen?.insertText, '@AGENTS.md ');

    // Tight IME viewport: panel shrinks to fit maxHeight without overflowing composer below it
    final manyItems = List.generate(
      12,
      (i) => AiCompletionItem(
        kind: 'file',
        section: '文件',
        label: 'file_$i.dart',
        description: 'lib/pages',
        insertText: '@lib/pages/file_$i.dart ',
        badge: 'DART',
      ),
    );
    await tester.pumpWidget(
      MaterialApp(
        theme: buildMobileHubTheme(Brightness.dark),
        home: Scaffold(
          body: SizedBox(
            height: 220,
            child: Column(
              children: [
                Expanded(
                  child: LayoutBuilder(
                    builder: (_, box) => Stack(
                      children: [
                        Positioned(
                          left: 0,
                          right: 0,
                          bottom: 0,
                          child: OrcaCompletionPanel(
                            mode: 'mention',
                            query: '',
                            items: manyItems,
                            loading: false,
                            maxHeight: (box.maxHeight - 4).clamp(60.0, 290.0),
                            onSelect: (_) {},
                            onDismiss: () {},
                          ),
                        ),
                      ],
                    ),
                  ),
                ),
                const SizedBox(height: 56, child: Center(child: Text('COMPOSER_VISIBLE'))),
              ],
            ),
          ),
        ),
      ),
    );
    await tester.pumpAndSettle();
    expect(find.text('COMPOSER_VISIBLE'), findsOneWidget);
    expect(find.text('file_0.dart'), findsOneWidget);
    expect(tester.takeException(), isNull);
  });

  testWidgets('Night theme uses pure obsidian charcoal and TransferTab delete never wakes keyboard', (tester) async {
    final darkTheme = buildMobileHubTheme(Brightness.dark);
    final colors = darkTheme.extension<MobileHubColors>()!;
    expect(colors.bg, const Color(0xFF0B0B0D));
    expect(colors.surface, const Color(0xFF151518));
    expect(darkTheme.colorScheme.surfaceContainer, const Color(0xFF151518));
    expect(darkTheme.colorScheme.surfaceContainerHigh, const Color(0xFF1E1E22));

    SharedPreferences.setMockInitialValues({
      'transfer_history': jsonEncode([
        TransferRecord(
          id: 'tx-focus-1',
          name: '测试删除不唤起输入法',
          direction: 'pc_to_phone',
          size: 18,
          mime: 'text/plain',
          source: 'text',
          timestamp: DateTime.now().millisecondsSinceEpoch,
        ).toJson(),
      ]),
    });
    final controller = HubController();
    await controller.initStorageForTest();
    addTearDown(controller.dispose);

    await tester.pumpWidget(
      MaterialApp(
        theme: darkTheme,
        home: Scaffold(
          body: TransferTab(
            controller: controller,
            onRequireConnect: () {},
          ),
        ),
      ),
    );
    await tester.pumpAndSettle();

    // Simulate user previously focusing the quick text input
    final inputFinder = find.byType(TextField);
    await tester.tap(inputFinder);
    await tester.pump();
    final inputWidget = tester.widget<TextField>(inputFinder);
    expect(inputWidget.focusNode?.hasFocus, isTrue);

    // Long-press the transfer item, tap delete, and confirm deletion
    await tester.longPress(find.text('测试删除不唤起输入法'));
    await tester.pumpAndSettle();
    expect(inputWidget.focusNode?.hasFocus, isFalse);

    await tester.tap(find.text('仅删除记录'));
    await tester.pumpAndSettle();
    expect(find.text('删除这条传输记录？'), findsOneWidget);

    await tester.tap(find.widgetWithText(FilledButton, '仅删除记录'));
    await tester.pumpAndSettle();

    // Record is deleted, TextField MUST NOT regain focus, and tapping it later still works
    expect(controller.transfers, isEmpty);
    expect(inputWidget.focusNode?.hasFocus, isFalse);
    expect(inputWidget.focusNode?.canRequestFocus, isTrue);

    await tester.tap(inputFinder);
    await tester.pump();
    expect(inputWidget.focusNode?.hasFocus, isTrue);
  });

  test('formatCodexHeartbeatDisplay parses raw Codex heartbeat XML and normalized titles cleanly', () {
    final notify = formatCodexHeartbeatDisplay(
      'AI 回复',
      '<heartbeat>\n  <automation_id>079e1a83-80df-4a40-a416-55e0b809715e</automation_id>\n  <decision>NOTIFY</decision>\n  <message>21:17 巡检正常 &amp; 可用内存 11.64 GB。</message>\n</heartbeat>',
    );
    expect(notify.badge, '定时巡检');
    expect(notify.silentHeartbeat, isFalse);
    expect(notify.body, '21:17 巡检正常 & 可用内存 11.64 GB。');
    expect(notify.body.contains('<heartbeat>'), isFalse);

    final quiet = formatCodexHeartbeatDisplay(
      'AI 回复',
      '<heartbeat>\n<automation_id>a2</automation_id>\n<decision>DONT_NOTIFY</decision>\n<message>暂无异常。</message>\n</heartbeat>',
    );
    expect(quiet.badge, '静默巡检');
    expect(quiet.silentHeartbeat, isTrue);
    expect(quiet.body, '暂无异常。');

    final normalized = formatCodexHeartbeatDisplay('AI 回复 · 定时巡检', '21:32 内存使用率接近 98%。');
    expect(normalized.badge, '定时巡检');
    expect(normalized.silentHeartbeat, isFalse);
    expect(normalized.body, '21:32 内存使用率接近 98%。');
  });

  test('AiAttachmentPreview carries permanent missing flag cleanly', () {
    const missingImg = AiAttachmentPreview(
      path: r'D:\tmp\1080-tag.png',
      ok: false,
      isImage: true,
      name: '1080-tag.png',
      size: 0,
      error: '临时图片已清理',
      missing: true,
    );
    expect(missingImg.missing, isTrue);
    expect(missingImg.ok, isFalse);
    expect(missingImg.error, '临时图片已清理');

    const transientErr = AiAttachmentPreview(
      path: r'D:\tmp\1080-tag.png',
      ok: false,
      isImage: true,
      name: '1080-tag.png',
      size: 0,
      error: '读取失败',
    );
    expect(transientErr.missing, isFalse);
  });

  testWidgets('MiniMarkdown caches parsed blocks and built tree across unchanged rebuilds while keeping latest onTapLink', (tester) async {
    MiniMarkdown.debugParseCount = 0;
    MiniMarkdown.debugTreeBuildCount = 0;

    final tapped = <String>[];
    String mdText = '# 标题\n\n请查看 [详情链接](https://example.com/a)\n\n```dart\nprint(1);\n```';
    int handlerVersion = 1;
    Brightness brightness = Brightness.light;
    late StateSetter setHostState;

    await tester.pumpWidget(
      StatefulBuilder(
        builder: (context, setState) {
          setHostState = setState;
          final ver = handlerVersion;
          return MaterialApp(
            theme: buildMobileHubTheme(brightness),
            home: Scaffold(
              body: MiniMarkdown(
                data: mdText,
                onTapLink: (label, url) => tapped.add('v$ver:$label=>$url'),
              ),
            ),
          );
        },
      ),
    );
    await tester.pump();

    expect(MiniMarkdown.debugParseCount, 1);
    expect(MiniMarkdown.debugTreeBuildCount, 1);

    TapGestureRecognizer? findLinkRecognizer() {
      for (final st in tester.widgetList<SelectableText>(find.byType(SelectableText))) {
        TapGestureRecognizer? found;
        st.textSpan?.visitChildren((span) {
          if (span is TextSpan && span.text == '详情链接' && span.recognizer is TapGestureRecognizer) {
            found = span.recognizer as TapGestureRecognizer;
            return false;
          }
          return true;
        });
        if (found != null) return found;
      }
      return null;
    }

    final recBefore = findLinkRecognizer();
    expect(recBefore, isNotNull);

    // Parent rebuild with identical data & theme (only fresh onTapLink closure):
    // must NOT re-parse Markdown, rebuild the widget tree, or recreate TapGestureRecognizer,
    // yet firing the link recognizer must invoke the latest v2 callback.
    setHostState(() => handlerVersion = 2);
    await tester.pump();
    expect(MiniMarkdown.debugParseCount, 1);
    expect(MiniMarkdown.debugTreeBuildCount, 1);

    final recAfter = findLinkRecognizer();
    expect(identical(recBefore, recAfter), isTrue);
    recAfter!.onTap!();
    expect(tapped, ['v2:详情链接=>https://example.com/a']);

    // Theme switch animates & rebuilds tree for new colors WITHOUT re-parsing blocks
    setHostState(() => brightness = Brightness.dark);
    await tester.pumpAndSettle();
    expect(MiniMarkdown.debugParseCount, 1);
    final treesAfterTheme = MiniMarkdown.debugTreeBuildCount;
    expect(treesAfterTheme, greaterThan(1));

    // Once theme settles, another unchanged parent rebuild hits cache again
    setHostState(() => handlerVersion = 3);
    await tester.pump();
    expect(MiniMarkdown.debugParseCount, 1);
    expect(MiniMarkdown.debugTreeBuildCount, treesAfterTheme);

    // Content change re-parses and rebuilds once
    setHostState(() => mdText = '## 新内容\n\n第二段');
    await tester.pump();
    expect(MiniMarkdown.debugParseCount, 2);
    expect(MiniMarkdown.debugTreeBuildCount, treesAfterTheme + 1);
  });

  testWidgets('AiSessionActivitySheet avoids rebuilds on IME animation frames and updates streaming activity locally', (tester) async {
    tester.view.physicalSize = const Size(1080, 2400);
    tester.view.devicePixelRatio = 3.0;
    addTearDown(() {
      tester.view.resetPhysicalSize();
      tester.view.resetDevicePixelRatio();
    });

    MiniMarkdown.debugParseCount = 0;
    MiniMarkdown.debugTreeBuildCount = 0;
    NativeBridge.imeVisible.value = false;
    NativeBridge.imeBottomPx.value = 0;
    NativeBridge.imeAnimating.value = false;
    NativeBridge.modalOverlayCount.value = 0;

    addTearDown(() {
      NativeBridge.imeVisible.value = false;
      NativeBridge.imeBottomPx.value = 0;
      NativeBridge.imeAnimating.value = false;
      NativeBridge.modalOverlayCount.value = 0;
    });

    final controller = HubController();
    addTearDown(controller.dispose);

    const runningRow = AiSessionRow(
      key: 'codex/perf-1',
      source: 'Orca',
      label: 'Orca · Codex',
      title: '键盘流式性能验证',
      state: '运行中',
      clock: '16:31',
      time: 1000,
      activity: '正在分析 ai_tab.dart',
      canReply: true,
    );
    controller.applyAiRowsForTest(const [runningRow]);

    const snapshot = AiSessionActivitySnapshot(
      key: 'codex/perf-1',
      source: 'Orca',
      canReply: true,
      replyHint: '',
      items: [
        AiSessionActivityEntry(
          kind: 'user',
          title: '我',
          detail: '优化键盘展开卡顿',
          output: '',
          status: 'done',
          timestamp: 1001,
        ),
        AiSessionActivityEntry(
          kind: 'message',
          title: 'AI 回复',
          detail: '### 排查结论\n\n- 移除外层 `LayoutBuilder`\n- 缓存 **MiniMarkdown** 渲染树',
          output: '',
          status: 'done',
          timestamp: 1002,
        ),
      ],
      queued: [
        AiQueuedMessage(
          id: 'q1',
          text: '改完打包发我',
          state: 'waiting',
          mode: 'queue',
          timestamp: 1003,
          managed: true,
        ),
      ],
    );

    int sheetBuilds = 0;
    await tester.pumpWidget(
      MaterialApp(
        theme: buildMobileHubTheme(Brightness.dark),
        home: Scaffold(
          resizeToAvoidBottomInset: false,
          body: Align(
            alignment: Alignment.bottomCenter,
            child: buildAiSessionActivitySheetForTest(
              controller: controller,
              initialSession: runningRow,
              initialSnapshot: snapshot,
              onSheetBuild: () => sheetBuilds++,
            ),
          ),
        ),
      ),
    );
    await tester.pump();

    final buildsAfterMount = sheetBuilds;
    final parsesAfterMount = MiniMarkdown.debugParseCount;
    final treesAfterMount = MiniMarkdown.debugTreeBuildCount;

    expect(find.text('正在输出'), findsOneWidget);
    expect(find.text('正在分析 ai_tab.dart'), findsOneWidget);
    expect(find.text('改完打包发我'), findsOneWidget);
    expect(parsesAfterMount, 1);
    expect(treesAfterMount, 1);

    // 1. Simulate per-frame Android IME expand animation ticks via NativeBridge
    NativeBridge.imeAnimating.value = true;
    NativeBridge.imeVisible.value = true;
    for (final px in const [80, 180, 320, 480, 660, 840]) {
      NativeBridge.imeBottomPx.value = px;
      await tester.pump(const Duration(milliseconds: 16));
    }
    expect(sheetBuilds, buildsAfterMount);
    expect(MiniMarkdown.debugParseCount, parsesAfterMount);
    expect(MiniMarkdown.debugTreeBuildCount, treesAfterMount);

    // 2. Streaming activity changes during IME animation are deferred until animation finishes
    controller.applyAiRowsForTest(const [
      AiSessionRow(
        key: 'codex/perf-1',
        source: 'Orca',
        label: 'Orca · Codex',
        title: '键盘流式性能验证',
        state: '运行中',
        clock: '16:31',
        time: 1005,
        activity: '正在运行 flutter test',
        canReply: true,
      ),
    ]);
    await tester.pump();
    expect(sheetBuilds, buildsAfterMount);
    expect(find.text('正在分析 ai_tab.dart'), findsOneWidget);

    // Ending IME animation flushes _LiveOutputIndicator locally with ZERO full-sheet rebuilds
    NativeBridge.imeAnimating.value = false;
    await tester.pump();
    expect(find.text('正在运行 flutter test'), findsOneWidget);
    expect(sheetBuilds, buildsAfterMount);
    expect(MiniMarkdown.debugParseCount, parsesAfterMount);
    expect(MiniMarkdown.debugTreeBuildCount, treesAfterMount);

    // 3. Subsequent activity update while idle also stays localized inside _LiveOutputIndicator
    controller.applyAiRowsForTest(const [
      AiSessionRow(
        key: 'codex/perf-1',
        source: 'Orca',
        label: 'Orca · Codex',
        title: '键盘流式性能验证',
        state: '运行中',
        clock: '16:31',
        time: 1010,
        activity: '正在编译 Release APK',
        canReply: true,
      ),
    ]);
    await tester.pump();
    expect(find.text('正在编译 Release APK'), findsOneWidget);
    expect(sheetBuilds, buildsAfterMount);

    // 4. State transition while IME is animating is deferred, then applied once animation completes
    NativeBridge.imeAnimating.value = true;
    controller.applyAiRowsForTest(const [
      AiSessionRow(
        key: 'codex/perf-1',
        source: 'Orca',
        label: 'Orca · Codex',
        title: '键盘流式性能验证',
        state: '已完成',
        clock: '16:32',
        time: 1020,
        activity: '',
        canReply: true,
      ),
    ]);
    await tester.pump();
    expect(sheetBuilds, buildsAfterMount);
    expect(find.text('正在输出'), findsOneWidget);

    NativeBridge.imeAnimating.value = false;
    await tester.pump();
    expect(sheetBuilds, greaterThan(buildsAfterMount));
    expect(find.text('已完成'), findsOneWidget);
    expect(find.text('正在输出'), findsNothing);

    // 5. NativeBridge modal overlay ref-count clamps safely at 0
    NativeBridge.beginModalOverlay();
    NativeBridge.beginModalOverlay();
    expect(NativeBridge.modalOverlayCount.value, 2);
    NativeBridge.endModalOverlay();
    NativeBridge.endModalOverlay();
    NativeBridge.endModalOverlay();
    expect(NativeBridge.modalOverlayCount.value, 0);
  });

  testWidgets('Codex request_user_input_async docks while running and submits structured XML reply', (tester) async {
    SharedPreferences.setMockInitialValues({});
    NativeBridge.imeVisible.value = false;
    NativeBridge.imeAnimating.value = false;
    NativeBridge.imeBottomPx.value = 0;

    final controller = HubController();
    addTearDown(() {
      NativeBridge.imeVisible.value = false;
      NativeBridge.imeAnimating.value = false;
      NativeBridge.imeBottomPx.value = 0;
      controller.dispose();
    });

    const codexRow = AiSessionRow(
      key: 'codex/async-1',
      source: 'Codex',
      label: 'Codex',
      title: '车载无线互联',
      state: '运行中',
      clock: '11:03',
      time: 2000,
      activity: '执行命令 · web search',
      canReply: true,
    );
    controller.applyAiRowsForTest(const [codexRow]);

    const asyncPrompt = AiInteractivePrompt(
      promptKind: 'question',
      itemId: 'codex-asyncq-call_abc123',
      revision: 1,
      resolved: false,
      title: '方便的话，告诉我小米手机型号。',
      questions: [
        AiPromptQuestion(
          id: 'q1',
          header: '手机与车机',
          question: '方便的话，告诉我小米手机型号。',
          allowOther: true,
          skippable: true,
          options: [],
        ),
        AiPromptQuestion(
          id: 'q2',
          header: '可用设备',
          question: '手头有没有可用于做盒子的设备？',
          allowOther: true,
          skippable: true,
          options: [
            AiPromptOption(id: 'o1', label: '先用 Windows 电脑和小米手机验证'),
            AiPromptOption(id: 'o2', label: '有树莓派开发板'),
          ],
        ),
      ],
    );

    const snap = AiSessionActivitySnapshot(
      key: 'codex/async-1',
      source: 'Codex',
      canReply: true,
      replyHint: '',
      items: [
        AiSessionActivityEntry(
          kind: 'question',
          title: '待确认',
          detail: '方便的话，告诉我小米手机型号。',
          output: '',
          status: 'waiting',
          timestamp: 2001,
          prompt: asyncPrompt,
        ),
        // Newer assistant message AFTER request_user_input_async while Codex is still running!
        AiSessionActivityEntry(
          kind: 'message',
          title: 'AI 回复',
          detail: '我先检索一下开源协议，你随时补充回答。',
          output: '',
          status: 'done',
          timestamp: 2002,
        ),
      ],
      files: [],
    );

    await tester.pumpWidget(
      MaterialApp(
        theme: buildMobileHubTheme(Brightness.light),
        home: Scaffold(
          resizeToAvoidBottomInset: false,
          body: Align(
            alignment: Alignment.bottomCenter,
            child: buildAiSessionActivitySheetForTest(
              controller: controller,
              initialSession: codexRow,
              initialSnapshot: snap,
            ),
          ),
        ),
      ),
    );
    await tester.pump();

    // Unresolved Codex async question MUST dock even though session is running & newer messages exist
    expect(find.byType(OrcaInteractivePromptDock), findsOneWidget);
    expect(find.text('方便的话，告诉我小米手机型号。'), findsOneWidget);

    // Format helper emits exact Codex <send_user_message_question_reply> payload
    final wire = formatCodexAsyncQuestionReply(
      asyncPrompt,
      {'q2': {'o1'}},
      {'q1': 'carlife'},
    );
    expect(wire, contains('<send_user_message_question_reply>'));
    expect(wire, contains(r'[\"request_user_input_async\",\"call_abc123\",0]'));
    expect(wire, contains(r'[\"request_user_input_async\",\"call_abc123\",1]'));
    expect(wire, contains('"answer":"carlife"'));
    expect(wire, contains('"answer":"先用 Windows 电脑和小米手机验证"'));
    expect(wire, contains('</send_user_message_question_reply>'));
  });

  testWidgets('Plan Mode prompt and composer stay completely above keyboard with zero overflow', (tester) async {
    SharedPreferences.setMockInitialValues({});
    tester.view.physicalSize = const Size(1080, 2400);
    tester.view.devicePixelRatio = 3.0; // 360 x 800 dp phone
    NativeBridge.imeVisible.value = false;
    NativeBridge.imeAnimating.value = false;
    NativeBridge.imeBottomPx.value = 0;

    final controller = HubController();
    addTearDown(() {
      tester.view.resetPhysicalSize();
      tester.view.resetDevicePixelRatio();
      NativeBridge.imeVisible.value = false;
      NativeBridge.imeAnimating.value = false;
      NativeBridge.imeBottomPx.value = 0;
      controller.dispose();
    });

    const planRow = AiSessionRow(
      key: 'orca/plan-1',
      source: 'Orca',
      label: 'Orca · Codex',
      title: '计划模式键盘防遮挡测试',
      state: '待确认',
      clock: '11:05',
      time: 3000,
      activity: '等待审阅执行计划',
      canReply: true,
    );
    controller.applyAiRowsForTest(const [planRow]);

    const planPrompt = AiInteractivePrompt(
      promptKind: 'approval',
      itemId: 'plan-item-1',
      revision: 1,
      resolved: false,
      title: '审阅执行计划',
      description: '1. 先验证局域网连接\n2. 实现无线协议桥接\n3. 补充自动化回归测试',
      questions: [
        AiPromptQuestion(
          id: 'a1',
          header: '审阅执行计划',
          question: '请确认是否按此计划执行',
          options: [
            AiPromptOption(id: 'allow', label: '批准计划', recommended: true, intent: 'allow_once'),
            AiPromptOption(id: 'deny', label: '继续规划', intent: 'reject_once'),
          ],
        ),
      ],
    );

    const snap = AiSessionActivitySnapshot(
      key: 'orca/plan-1',
      source: 'Orca',
      canReply: true,
      replyHint: '',
      items: [
        AiSessionActivityEntry(
          kind: 'message',
          title: 'AI 回复',
          detail: '已生成详细实施计划，请审阅。',
          output: '',
          status: 'done',
          timestamp: 3001,
        ),
        AiSessionActivityEntry(
          kind: 'question',
          title: '需要审批',
          detail: '审阅执行计划',
          output: '1. 批准计划\n2. 继续规划',
          status: 'waiting',
          timestamp: 3002,
          prompt: planPrompt,
        ),
      ],
      files: [],
    );

    await tester.pumpWidget(
      MaterialApp(
        theme: buildMobileHubTheme(Brightness.light),
        home: Scaffold(
          resizeToAvoidBottomInset: false,
          body: Align(
            alignment: Alignment.bottomCenter,
            child: buildAiSessionActivitySheetForTest(
              controller: controller,
              initialSession: planRow,
              initialSnapshot: snap,
            ),
          ),
        ),
      ),
    );
    await tester.pumpAndSettle();

    // Verify Plan Mode approval formatting with reason
    expect(
      formatInteractivePromptReply(planPrompt, {'a1': {'deny'}}, {'a1': '先把第一步改成局域网测试'}),
      '继续规划：先把第一步改成局域网测试',
    );

    // 1. Tap "继续规划" -> reason input opens -> focus reason TextField + open 320dp keyboard (960px @ 3x)
    await tester.tap(find.text('继续规划'));
    await tester.pumpAndSettle();

    final dockTextField = find.descendant(
      of: find.byType(OrcaInteractivePromptDock),
      matching: find.byType(TextField),
    );
    expect(dockTextField, findsOneWidget);
    await tester.tap(dockTextField);
    NativeBridge.imeVisible.value = true;
    NativeBridge.imeBottomPx.value = 960; // 320dp keyboard
    await tester.pumpAndSettle();

    expect(tester.takeException(), isNull);
    final dockFieldRect = tester.getRect(dockTextField);
    final sendBtnRect = tester.getRect(find.text('发送选择'));
    const imeTopY = 800.0 - 320.0; // 480dp
    expect(dockFieldRect.bottom, lessThanOrEqualTo(imeTopY + 0.5));
    expect(sendBtnRect.bottom, lessThanOrEqualTo(imeTopY + 0.5));

    // 2. Blur dock and focus bottom Composer TextField while keyboard is 320dp -> dock auto-collapses & composer stays strictly above keyboard
    FocusManager.instance.primaryFocus?.unfocus();
    await tester.pumpAndSettle();
    final allTextFields = find.byType(TextField);
    final composerField = allTextFields.last;
    await tester.tap(composerField);
    await tester.pumpAndSettle();

    expect(tester.takeException(), isNull);
    final composerRect = tester.getRect(composerField);
    expect(composerRect.bottom, lessThanOrEqualTo(imeTopY + 0.5));
  });
}
