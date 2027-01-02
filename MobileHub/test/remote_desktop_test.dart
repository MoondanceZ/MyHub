import 'dart:async';
import 'dart:typed_data';

import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:mobile_hub/models/remote_desktop_models.dart';
import 'package:mobile_hub/pages/remote_desktop_page.dart';
import 'package:mobile_hub/services/native_bridge.dart';
import 'package:mobile_hub/services/remote_desktop_controller.dart';
import 'package:mobile_hub/services/remote_desktop_transport.dart';
import 'package:mobile_hub/theme/app_theme.dart';
import 'package:mobile_hub/widgets/remote_desktop_ime_bar.dart';
import 'package:mobile_hub/widgets/remote_desktop_keyboard.dart';
import 'package:mobile_hub/widgets/remote_desktop_virtual_mouse.dart';
import 'package:shared_preferences/shared_preferences.dart';

class _FakeDesktopTransport implements RemoteDesktopTransport {
  _FakeDesktopTransport(this.endpoint);

  @override
  final DesktopEndpoint endpoint;

  final _video = StreamController<DesktopFramePacket>.broadcast();
  final _control = StreamController<Map<String, dynamic>>.broadcast();
  final _closed = StreamController<String?>.broadcast();
  final List<Map<String, dynamic>> sent = [];
  bool _connected = false;

  @override
  bool get isConnected => _connected;

  @override
  String get activeTransportKind => 'lan_ws';

  @override
  int? get maxBitrateKbps => null;

  @override
  Stream<String> get stageChanges => const Stream.empty();

  @override
  Stream<DesktopFramePacket> get videoFrames => _video.stream;

  @override
  Stream<Map<String, dynamic>> get controlMessages => _control.stream;

  @override
  Stream<String?> get closed => _closed.stream;

  @override
  Future<void> connect() async {
    _connected = true;
  }

  @override
  void sendControl(Map<String, dynamic> message) {
    sent.add(Map<String, dynamic>.from(message));
  }

  void emitControl(Map<String, dynamic> msg) => _control.add(msg);
  void emitFrame(DesktopFramePacket pkt) => _video.add(pkt);

  @override
  Future<void> disconnect() async {
    _connected = false;
    await _video.close();
    await _control.close();
    await _closed.close();
  }
}

Uint8List _buildPacket({
  int version = 1,
  int codec = DesktopFramePacket.codecH264,
  int flags = DesktopFramePacket.flagKeyFrame | DesktopFramePacket.flagConfig,
  int monitorIndex = 0,
  int seq = 7,
  int tsMs = 1234,
  int width = 1920,
  int height = 1080,
  required List<int> payload,
}) {
  final out = Uint8List(DesktopFramePacket.headerSize + payload.length);
  out[0] = version;
  out[1] = codec;
  out[2] = flags;
  out[3] = monitorIndex;
  final bd = ByteData.sublistView(out, 0, DesktopFramePacket.headerSize);
  bd.setUint32(4, seq, Endian.big);
  bd.setUint32(8, tsMs, Endian.big);
  bd.setUint16(12, width, Endian.big);
  bd.setUint16(14, height, Endian.big);
  bd.setUint32(16, payload.length, Endian.big);
  out.setRange(DesktopFramePacket.headerSize, out.length, payload);
  return out;
}

void main() {
  setUp(() {
    SharedPreferences.setMockInitialValues({});
  });

  test('DesktopFramePacket decodes valid 20-byte BE header and rejects malformed packets', () {
    final raw = _buildPacket(payload: [0, 0, 0, 1, 0x67, 0x42, 0x00, 0x1F]);
    final pkt = DesktopFramePacket.tryDecode(raw);
    expect(pkt, isNotNull);
    expect(pkt!.isH264, isTrue);
    expect(pkt.isKeyFrame, isTrue);
    expect(pkt.isConfig, isTrue);
    expect(pkt.sequence, 7);
    expect(pkt.timestampMs, 1234);
    expect(pkt.width, 1920);
    expect(pkt.height, 1080);
    expect(pkt.payload, equals(Uint8List.fromList([0, 0, 0, 1, 0x67, 0x42, 0x00, 0x1F])));

    // Reject wrong version
    final badVer = Uint8List.fromList(raw)..[0] = 2;
    expect(DesktopFramePacket.tryDecode(badVer), isNull);

    // Reject truncated payload
    expect(DesktopFramePacket.tryDecode(raw.sublist(0, raw.length - 1)), isNull);

    // Decode HEVC (H.265) codec id 5
    final hevcRaw = _buildPacket(codec: DesktopFramePacket.codecHevc, width: 2560, height: 1440, payload: [0, 0, 0, 1, 0x40, 0x01]);
    final hevcPkt = DesktopFramePacket.tryDecode(hevcRaw);
    expect(hevcPkt, isNotNull);
    expect(hevcPkt!.isHevc, isTrue);
    expect(hevcPkt.isHardwareVideo, isTrue);

    // Decode IMA-ADPCM audio codec id 6 (48kHz stereo, 967-byte block)
    final audioRaw = _buildPacket(
      codec: DesktopFramePacket.codecAudioAdpcm,
      flags: 0,
      width: 48000,
      height: 2,
      payload: List<int>.filled(967, 0),
    );
    final audioPkt = DesktopFramePacket.tryDecode(audioRaw);
    expect(audioPkt, isNotNull);
    expect(audioPkt!.isAudio, isTrue);
    expect(audioPkt.isHardwareVideo, isFalse);
    expect(audioPkt.width, 48000);
    expect(audioPkt.height, 2);
    expect(audioPkt.payload.length, 967);
  });

  test('RemoteDesktopController handles monitor/quality/fps, unicode input, and sticky modifiers', () async {
    late _FakeDesktopTransport fake;
    final endpoint = DesktopEndpoint(
      mode: DesktopTransportMode.lanWs,
      uri: Uri.parse('ws://127.0.0.1:8766/ws/desktop?token=abc'),
      token: 'abc',
      hostId: 'host1',
      hostName: 'PC-TEST',
    );
    final ctrl = RemoteDesktopController(
      endpoint: endpoint,
      enableNativeDecoder: false,
      transportFactory: (ep) => fake = _FakeDesktopTransport(ep),
    );

    await ctrl.start();
    expect(ctrl.state, RemoteDesktopState.connected);
    expect(fake.sent.any((m) => m['type'] == 'configure'), isTrue);

    fake.emitControl({
      'type': 'hello',
      'capabilities': {
        'codecs': ['hevc', 'h264', 'jpeg'],
        'supportsAudio': true,
      },
      'monitors': [
        {'index': 0, 'name': '显示器 1 (主屏)', 'width': 2560, 'height': 1440, 'refreshHz': 144, 'isPrimary': true},
        {'index': 1, 'name': '显示器 2', 'width': 1920, 'height': 1080, 'refreshHz': 60, 'isPrimary': false},
      ],
    });
    await Future<void>.delayed(Duration.zero);
    expect(ctrl.monitors.length, 2);
    expect(ctrl.monitors[0].shortTag, '屏 1 · 2K');
    expect(ctrl.hostSupportsHevc, isTrue);
    expect(ctrl.hostSupportsAudio, isTrue);
    expect(ctrl.audioEnabled, isTrue);
    expect(fake.sent.lastWhere((m) => m['type'] == 'configure')['audio'], isTrue);

    // Toggling audio sends configure with updated audio flag without resetting video state
    ctrl.toggleAudio();
    expect(ctrl.audioEnabled, isFalse);
    expect(fake.sent.lastWhere((m) => m['type'] == 'configure')['audio'], isFalse);
    ctrl.setAudioEnabled(true);
    expect(ctrl.audioEnabled, isTrue);
    expect(fake.sent.lastWhere((m) => m['type'] == 'configure')['audio'], isTrue);

    // Audio frame packets do not mark hasVideoFrame or hijack video stats
    final audioPkt = DesktopFramePacket.tryDecode(
      _buildPacket(codec: DesktopFramePacket.codecAudioAdpcm, flags: 0, width: 48000, height: 2, payload: List<int>.filled(967, 0)),
    )!;
    fake.emitFrame(audioPkt);
    await Future<void>.delayed(Duration.zero);
    expect(ctrl.hasVideoFrame, isFalse);

    // Built-in macros include Alt+C (剪切板) and Ctrl+Shift+A (飞书截图)
    expect(ctrl.allMacros.any((m) => m.combo == 'Alt+C' && m.label == '剪切板'), isTrue);
    expect(ctrl.allMacros.any((m) => m.combo == 'Ctrl+Shift+A' && m.label == '飞书截图'), isTrue);

    // Switch monitor & 2K eco preset & HEVC toggle & FPS
    ctrl.selectMonitor(1);
    ctrl.setQuality(DesktopQualityPreset.ultraEco);
    ctrl.setPreferHevc(true);
    ctrl.setTargetFps(30);
    final ecoCfg = fake.sent.lastWhere((m) => m['type'] == 'configure');
    expect(ecoCfg['monitorIndex'], 1);
    expect(ecoCfg['quality'], 'ultra_eco');
    expect(ecoCfg['maxWidth'], 2560);
    expect(ecoCfg['maxHeight'], 1440);
    expect(ecoCfg['bitrateKbps'], 10000);
    expect(ecoCfg['fps'], 30);
    // Virtual mouse mode automatically hides PC cursor in stream to avoid double-cursor lag/drift
    expect(ctrl.virtualMouseActive, isTrue);
    expect(ctrl.effectiveShowCursor, isFalse);
    expect(ecoCfg['showCursor'], isFalse);

    // Switching to direct touch restores PC cursor, and switching back hides it again
    ctrl.setTouchMode(DesktopTouchMode.direct);
    expect(ctrl.effectiveShowCursor, isTrue);
    expect(fake.sent.lastWhere((m) => m['type'] == 'configure')['showCursor'], isTrue);
    ctrl.setTouchMode(DesktopTouchMode.virtualMouse);
    expect(ctrl.effectiveShowCursor, isFalse);
    expect(fake.sent.lastWhere((m) => m['type'] == 'configure')['showCursor'], isFalse);

    // Subsequent stream_state cursor updates must not teleport local virtual cursor after initial seed
    fake.emitControl({'type': 'stream_state', 'cursorX': 0.2, 'cursorY': 0.3});
    await Future<void>.delayed(const Duration(milliseconds: 10));
    expect(ctrl.cursorNx, closeTo(0.2, 0.001));
    ctrl.setLocalVirtualCursor(0.75, 0.65);
    fake.emitControl({'type': 'stream_state', 'cursorX': 0.1, 'cursorY': 0.1});
    await Future<void>.delayed(const Duration(milliseconds: 10));
    expect(ctrl.cursorNx, closeTo(0.75, 0.001));
    expect(ctrl.cursorNy, closeTo(0.65, 0.001));

    // Decoder error on HEVC automatically falls back to H.264 and reconfigures instead of black screen
    ctrl.handleDecoderError('hevc', 'codec_init_failed');
    expect(ctrl.preferHevc, isFalse);
    final fallbackCfg = fake.sent.lastWhere((m) => m['type'] == 'configure');
    expect(fallbackCfg['codec'], isNot('hevc'));

    ctrl.setQuality(DesktopQualityPreset.original);
    final lastCfg = fake.sent.lastWhere((m) => m['type'] == 'configure');
    expect(lastCfg['quality'], 'original');

    // Sticky once modifier auto-releases after key press
    ctrl.toggleStickyMod('Ctrl');
    ctrl.lockStickyMod('Shift');
    final combo1 = ctrl.pressVirtualKey('S');
    expect(combo1, 'Ctrl + Shift + S');
    expect(ctrl.stickyMods['Ctrl'], StickyModState.off);
    expect(ctrl.stickyMods['Shift'], StickyModState.locked);
    final keyMsg = fake.sent.lastWhere((m) => m['type'] == 'key_event');
    expect(keyMsg['key'], 'S');
    expect(keyMsg['mods'], equals(['Ctrl', 'Shift']));

    // Unicode text input from phone IME / voice IME
    ctrl.sendUnicodeText('你好，世界', enter: true);
    final txtMsg = fake.sent.lastWhere((m) => m['type'] == 'text_input');
    expect(txtMsg['text'], '你好，世界');
    expect(txtMsg['enter'], isTrue);

    // JPEG frame decode updates state
    final jpegPkt = DesktopFramePacket.tryDecode(
      _buildPacket(codec: DesktopFramePacket.codecJpeg, width: 1280, height: 720, payload: [0xFF, 0xD8, 0xFF, 0xD9]),
    )!;
    fake.emitFrame(jpegPkt);
    await Future<void>.delayed(Duration.zero);
    expect(ctrl.hasVideoFrame, isTrue);
    expect(ctrl.usingJpeg, isTrue);

    ctrl.dispose();
  });

  testWidgets('RemoteDesktopKeyboard sticky combo sends expected combination', (tester) async {
    late _FakeDesktopTransport fake;
    final ctrl = RemoteDesktopController(
      endpoint: DesktopEndpoint(
        mode: DesktopTransportMode.lanWs,
        uri: Uri.parse('ws://127.0.0.1:8766/ws/desktop?token=abc'),
        token: 'abc',
        hostId: 'h',
        hostName: 'PC',
      ),
      enableNativeDecoder: false,
      transportFactory: (ep) => fake = _FakeDesktopTransport(ep),
    );
    await ctrl.start();

    String? lastFeedback;
    await tester.pumpWidget(
      MaterialApp(
        home: Scaffold(
          body: Align(
            alignment: Alignment.bottomCenter,
            child: SizedBox(
              width: 780,
              child: RemoteDesktopKeyboard(
                controller: ctrl,
                isLandscape: true,
                onClose: () {},
                onSwitchToIme: () {},
                onKeySent: (s) => lastFeedback = s,
              ),
            ),
          ),
        ),
      ),
    );

    await tester.tap(find.text('Ctrl').first);
    await tester.pump();
    expect(ctrl.stickyMods['Ctrl'], StickyModState.once);

    await tester.tap(find.text('C'));
    await tester.pump();
    expect(lastFeedback, '已发送：Ctrl + C');
    expect(ctrl.stickyMods['Ctrl'], StickyModState.off);
    expect(fake.sent.last['type'], 'key_event');
    expect(fake.sent.last['mods'], equals(['Ctrl']));
    expect(fake.sent.last['key'], 'C');

    ctrl.dispose();
  });

  testWidgets('RemoteDesktopVirtualMouse aims locally, pushes canvas at edges, and clicks with exact coords', (tester) async {
    late _FakeDesktopTransport fake;
    final ctrl = RemoteDesktopController(
      endpoint: DesktopEndpoint(
        mode: DesktopTransportMode.lanWs,
        uri: Uri.parse('ws://127.0.0.1:8766/ws/desktop?token=abc'),
        token: 'abc',
        hostId: 'h',
        hostName: 'PC',
      ),
      enableNativeDecoder: false,
      transportFactory: (ep) => fake = _FakeDesktopTransport(ep),
    );
    await ctrl.start();

    const viewport = Size(800, 450);
    const videoRect = Rect.fromLTWH(0, 0, 800, 450);

    await tester.pumpWidget(
      MaterialApp(
        home: Scaffold(
          body: SizedBox(
            width: viewport.width,
            height: viewport.height,
            child: ValueListenableBuilder<Offset>(
              valueListenable: ctrl.virtualCursor,
              builder: (_, cursor, __) {
                final push = RemoteDesktopVirtualMouse.computeEdgePush(
                  cursorNx: cursor.dx,
                  cursorNy: cursor.dy,
                  viewportSize: viewport,
                  videoRect: videoRect,
                  scale: 1.0,
                  basePan: Offset.zero,
                );
                return RemoteDesktopVirtualMouse(
                  controller: ctrl,
                  viewportSize: viewport,
                  videoRect: videoRect,
                  scale: 1.0,
                  effectivePan: push,
                  edgePush: push,
                  onFeedback: (_) {},
                );
              },
            ),
          ),
        ),
      ),
    );

    // Virtual mouse has no close (×) icon on top-right
    expect(find.byIcon(Icons.close_rounded), findsNothing);

    // Dragging mouse palm aims locally at 120Hz WITHOUT sending mouse_move OR triggering full controller notifyListeners!
    int controllerNotifies = 0;
    ctrl.addListener(() => controllerNotifies++);
    final beforeX = ctrl.cursorNx;
    await tester.drag(find.byKey(const ValueKey('rd_virtual_mouse_palm')), const Offset(80, 45));
    await tester.pump(const Duration(milliseconds: 20));
    expect(ctrl.cursorNx, greaterThan(beforeX + 0.05));
    expect(controllerNotifies, 0);
    expect(fake.sent.any((m) => m['type'] == 'mouse_move'), isFalse);

    // Waist '=' button: quick tap sends Middle Mouse Click; press & drag emits UU-style smooth 4-way grab scroll!
    final midFinder = find.byKey(const ValueKey('rd_virtual_mouse_mid'));
    await tester.tap(midFinder);
    await tester.pump();
    expect(fake.sent.last['type'], 'mouse_button');
    expect(fake.sent.last['button'], 'middle');
    expect(fake.sent.last['action'], 'click');

    fake.sent.clear();
    final midStart = tester.getCenter(midFinder);
    final midGesture = await tester.startGesture(midStart);
    await tester.pump(const Duration(milliseconds: 16));
    await midGesture.moveBy(const Offset(0, -32));
    await tester.pump(const Duration(milliseconds: 16));
    expect(fake.sent.any((m) => m['type'] == 'mouse_wheel' && (m['dy'] as int) > 0), isTrue);
    await midGesture.moveBy(const Offset(0, 64));
    await tester.pump(const Duration(milliseconds: 16));
    expect(fake.sent.any((m) => m['type'] == 'mouse_wheel' && (m['dy'] as int) < 0), isTrue);
    await midGesture.up();
    await tester.pump();
    fake.sent.clear();

    // Holding and pushing the scroll wheel capsule downward activates the 4-way analog joystick
    // and emits continuous downward mouse_wheel (-120) targeted at the pointer arrow!
    final scrollFinder = find.byKey(const ValueKey('rd_virtual_mouse_scroll'));
    final scrollCenter = tester.getCenter(scrollFinder);
    final gesture = await tester.startGesture(scrollCenter);
    await tester.pump(const Duration(milliseconds: 20));
    await gesture.moveBy(const Offset(0, 46));
    await tester.pump(const Duration(milliseconds: 120));
    final downWheels = fake.sent.where((m) => m['type'] == 'mouse_wheel' && (m['dy'] as int) < 0).toList();
    expect(downWheels, isNotEmpty);
    expect(downWheels.first['nx'], closeTo(ctrl.cursorNx, 0.001));
    // Push upward -> continuous upward scroll (+120)
    await gesture.moveBy(const Offset(0, -92));
    await tester.pump(const Duration(milliseconds: 120));
    expect(fake.sent.any((m) => m['type'] == 'mouse_wheel' && (m['dy'] as int) > 0), isTrue);
    await gesture.up();
    await tester.pump();

    // Direct touch move sends PC coordinates WITHOUT teleporting the virtual mouse body!
    final parkedX = ctrl.cursorNx;
    final parkedY = ctrl.cursorNy;
    ctrl.sendTouchMoveNormalized(0.15, 0.25, immediate: true);
    expect(ctrl.cursorNx, closeTo(parkedX, 0.0001));
    expect(ctrl.cursorNy, closeTo(parkedY, 0.0001));
    expect(fake.sent.last['type'], 'mouse_move');
    expect(fake.sent.last['nx'], closeTo(0.15, 0.001));
    expect(fake.sent.last['ny'], closeTo(0.25, 0.001));

    // Tap left button -> sends left click at updated virtual cursor coordinates
    await tester.tap(find.byKey(const ValueKey('rd_virtual_mouse_left')));
    await tester.pump();
    expect(fake.sent.last['type'], 'mouse_button');
    expect(fake.sent.last['button'], 'left');
    expect(fake.sent.last['action'], 'click');
    expect(fake.sent.last['nx'], closeTo(ctrl.cursorNx, 0.001));

    // Tap right button -> sends right click at exact coordinates
    await tester.tap(find.byKey(const ValueKey('rd_virtual_mouse_right')));
    await tester.pump();
    expect(fake.sent.last['type'], 'mouse_button');
    expect(fake.sent.last['button'], 'right');
    expect(fake.sent.last['action'], 'click');

    // Press & drag right button -> sends right down + mouse_move + right up
    fake.sent.clear();
    final rightCenter = tester.getCenter(find.byKey(const ValueKey('rd_virtual_mouse_right')));
    final rightDrag = await tester.startGesture(rightCenter);
    await tester.pump(const Duration(milliseconds: 16));
    await rightDrag.moveBy(const Offset(24, 12));
    await tester.pump(const Duration(milliseconds: 16));
    await rightDrag.up();
    await tester.pump();
    expect(fake.sent.any((m) => m['type'] == 'mouse_button' && m['button'] == 'right' && m['action'] == 'down'), isTrue);
    expect(fake.sent.any((m) => m['type'] == 'mouse_button' && m['button'] == 'right' && m['action'] == 'up'), isTrue);

    // Bottom-right corner triggers upward & leftward edge push so fixed mouse never flips or clips
    final cornerPush = RemoteDesktopVirtualMouse.computeEdgePush(
      cursorNx: 1.0,
      cursorNy: 1.0,
      viewportSize: viewport,
      videoRect: videoRect,
      scale: 1.0,
      basePan: Offset.zero,
    );
    expect(cornerPush.dx, lessThan(-100));
    expect(cornerPush.dy, lessThan(-100));

    // Holding pushed against the bottom edge swiftly auto-pans cursor all the way to ny == 1.0
    // within ~320ms, while sliding horizontally near the bottom causes zero downward drift.
    ctrl.setLocalVirtualCursor(0.5, 0.72);
    await tester.pump();
    final palmStart = tester.getCenter(find.byKey(const ValueKey('rd_virtual_mouse_palm')));
    final edgeDrag = await tester.startGesture(palmStart);
    await tester.pump(const Duration(milliseconds: 16));
    // Slide horizontally first -> must not auto-pan downward
    final yBeforeHoriz = ctrl.cursorNy;
    await edgeDrag.moveBy(const Offset(24, 0));
    await tester.pump(const Duration(milliseconds: 120));
    expect(ctrl.cursorNy, closeTo(yBeforeHoriz, 0.005));
    // Now push downward into the bottom edge and hold -> quickly reaches bottom (ny == 1.0)
    await edgeDrag.moveBy(const Offset(0, 20));
    await tester.pump(const Duration(milliseconds: 16));
    await edgeDrag.moveBy(const Offset(0, 12));
    await tester.pump(const Duration(milliseconds: 360));
    expect(ctrl.cursorNy, closeTo(1.0, 0.01));

    // Reversing upward with gentle 120Hz-sized (-1.0dp) steps WITHOUT lifting finger must
    // immediately cancel downward auto-pan and move upward with zero tug-of-war!
    for (int i = 0; i < 12; i++) {
      await edgeDrag.moveBy(const Offset(0, -1.0));
      await tester.pump(const Duration(milliseconds: 8));
    }
    final yAfterReverse = ctrl.cursorNy;
    expect(yAfterReverse, lessThan(0.985));
    await tester.pump(const Duration(milliseconds: 120));
    // Must stay put (never pulled back down by stale auto-pan!)
    expect(ctrl.cursorNy, closeTo(yAfterReverse, 0.002));
    await edgeDrag.up();
    await tester.pump();

    ctrl.dispose();
  });

  testWidgets('Custom multi-key combo builder selects multiple keys, saves macro, and sends hotkey', (tester) async {
    late _FakeDesktopTransport fake;
    final ctrl = RemoteDesktopController(
      endpoint: DesktopEndpoint(
        mode: DesktopTransportMode.lanWs,
        uri: Uri.parse('ws://127.0.0.1:8766/ws/desktop?token=abc'),
        token: 'abc',
        hostId: 'h',
        hostName: 'PC',
      ),
      enableNativeDecoder: false,
      transportFactory: (ep) => fake = _FakeDesktopTransport(ep),
    );
    await ctrl.start();

    String? feedback;
    await tester.pumpWidget(
      MaterialApp(
        home: Scaffold(
          body: Builder(
            builder: (ctx) => Center(
              child: FilledButton(
                onPressed: () => showRemoteDesktopComboBuilderSheet(
                  ctx,
                  controller: ctrl,
                  onFeedback: (s) => feedback = s,
                ),
                child: const Text('打开组合键'),
              ),
            ),
          ),
        ),
      ),
    );

    await tester.tap(find.text('打开组合键'));
    await tester.pumpAndSettle();

    // Pick Ctrl + Shift + Alt + K (4 keys!)
    await tester.tap(find.text('Ctrl'));
    await tester.tap(find.text('Shift'));
    await tester.tap(find.text('Alt'));
    await tester.tap(find.text('K'));
    await tester.pump();

    // Save as custom macro first
    await tester.tap(find.text('存为常用宏'));
    await tester.pump();
    expect(ctrl.allMacros.any((m) => m.combo == 'Ctrl+Shift+Alt+K' && m.custom), isTrue);

    // Send immediately
    await tester.tap(find.text('立即组合发送'));
    await tester.pumpAndSettle();
    expect(fake.sent.last['type'], 'hotkey');
    expect(fake.sent.last['combo'], 'Ctrl+Shift+Alt+K');
    expect(feedback, '已发送组合键：Ctrl+Shift+Alt+K');

    ctrl.dispose();
  });

  testWidgets('Landscape IME bar and PC keyboard push full-size remote desktop straight upward without shrinking', (tester) async {
    tester.view.physicalSize = const Size(900, 420);
    tester.view.devicePixelRatio = 1.0;
    addTearDown(() {
      tester.view.resetPhysicalSize();
      tester.view.resetDevicePixelRatio();
    });

    final endpoint = DesktopEndpoint(
      mode: DesktopTransportMode.lanWs,
      uri: Uri.parse('ws://127.0.0.1:1/ws/desktop?token=abc'),
      token: 'abc',
      hostId: 'h',
      hostName: 'PC',
    );

    await tester.pumpWidget(
      MaterialApp(
        home: RemoteDesktopPage(
          endpoint: endpoint,
          initialLandscape: true,
          transportFactory: _FakeDesktopTransport.new,
        ),
      ),
    );
    await tester.pump(const Duration(milliseconds: 50));

    double videoTranslateY() {
      final t = tester.widget<Transform>(find.byKey(const ValueKey('rd_video_transform')));
      return t.transform.getTranslation().y;
    }

    final viewportFinder = find.byKey(const ValueKey('rd_video_viewport'));
    final fullViewport = tester.getRect(viewportFinder);
    expect(fullViewport.height, closeTo(420, 1.0));
    expect(videoTranslateY(), closeTo(0, 0.5));

    // Open Phone IME bar (zero-input-box slim bar) -> viewport keeps FULL 420dp height (NO shrinking!) and shifts straight up by -imeHeight!
    await tester.tap(find.text('键盘'));
    await tester.pump();
    await tester.pump();
    await tester.pump(const Duration(milliseconds: 220));
    final imeRect = tester.getRect(find.byType(RemoteDesktopImeBar));
    expect(imeRect.height, lessThan(52));
    expect(find.byType(TextField), findsNothing);
    expect(tester.getRect(viewportFinder).height, closeTo(420, 1.0));
    expect(videoTranslateY(), closeTo(-imeRect.height, 1.0));

    // Switch to PC keyboard -> viewport STILL keeps full 420dp height and shifts straight up by -pcKeyboardHeight!
    await tester.tap(find.byKey(const ValueKey('rd_ime_switch_pc')));
    await tester.pump();
    await tester.pump();
    await tester.pump(const Duration(milliseconds: 220));
    final pcKbRect = tester.getRect(find.byType(RemoteDesktopKeyboard));
    expect(tester.getRect(viewportFinder).height, closeTo(420, 1.0));
    expect(videoTranslateY(), closeTo(-pcKbRect.height, 1.0));

    // Cleanly unmount so timers/connections dispose immediately
    await tester.pumpWidget(const SizedBox.shrink());
    await tester.pump(const Duration(milliseconds: 50));
  });

  testWidgets('Portrait remote desktop renders pointer-only cursor without giant mouse body or bottom black-bar push', (tester) async {
    tester.view.physicalSize = const Size(412, 915);
    tester.view.devicePixelRatio = 1.0;
    addTearDown(() {
      tester.view.resetPhysicalSize();
      tester.view.resetDevicePixelRatio();
    });

    late _FakeDesktopTransport fake;
    await tester.pumpWidget(
      MaterialApp(
        theme: buildMobileHubTheme(Brightness.light),
        home: RemoteDesktopPage(
          endpoint: DesktopEndpoint(
            mode: DesktopTransportMode.lanWs,
            uri: Uri.parse('ws://127.0.0.1:8766/ws/desktop?token=abc'),
            token: 'abc',
            hostId: 'h',
            hostName: 'PC',
          ),
          initialLandscape: false,
          transportFactory: (ep) => fake = _FakeDesktopTransport(ep),
        ),
      ),
    );
    await tester.pump(const Duration(milliseconds: 50));

    // Seed stream_state with cursor near bottom edge (typical taskbar / chat input position)
    fake.emitControl({
      'type': 'stream_state',
      'monitorIndex': 0,
      'codec': 'jpeg',
      'width': 1920,
      'height': 1080,
      'fps': 60,
      'cursorX': 0.72,
      'cursorY': 0.92,
    });
    final jpegPkt = DesktopFramePacket.tryDecode(
      _buildPacket(
        codec: DesktopFramePacket.codecJpeg,
        width: 1920,
        height: 1080,
        payload: [
          0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01, 0x01, 0x00, 0x00, 0x01,
          0x00, 0x01, 0x00, 0x00, 0xFF, 0xDB, 0x00, 0x43, 0x00, 0x08, 0x06, 0x06, 0x07, 0x06, 0x05, 0x08,
          0x07, 0x07, 0x07, 0x09, 0x09, 0x08, 0x0A, 0x0C, 0x14, 0x0D, 0x0C, 0x0B, 0x0B, 0x0C, 0x19, 0x12,
          0x13, 0x0F, 0x14, 0x1D, 0x1A, 0x1F, 0x1E, 0x1D, 0x1A, 0x1C, 0x1C, 0x20, 0x24, 0x2E, 0x27, 0x20,
          0x22, 0x2C, 0x23, 0x1C, 0x1C, 0x28, 0x37, 0x29, 0x2C, 0x30, 0x31, 0x34, 0x34, 0x34, 0x1F, 0x27,
          0x39, 0x3D, 0x38, 0x32, 0x3C, 0x2E, 0x33, 0x34, 0x32, 0xFF, 0xC0, 0x00, 0x0B, 0x08, 0x00, 0x01,
          0x00, 0x01, 0x01, 0x01, 0x11, 0x00, 0xFF, 0xC4, 0x00, 0x14, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00,
          0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x09, 0xFF, 0xC4, 0x00, 0x14,
          0x10, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
          0x00, 0x00, 0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x00, 0x3F, 0x00, 0xD2, 0xCF, 0x20, 0xFF,
          0xD9,
        ],
      ),
    )!;
    fake.emitFrame(jpegPkt);
    await tester.pump(const Duration(milliseconds: 50));

    // Portrait trackpad layout shows ONLY the precision cursor arrow, NOT the giant mouse body!
    expect(find.byKey(const ValueKey('rd_virtual_mouse_pointer')), findsOneWidget);
    expect(find.byKey(const ValueKey('rd_virtual_mouse_palm')), findsNothing);
    expect(find.byKey(const ValueKey('rd_portrait_trackpad')), findsOneWidget);

    // Desktop video canvas stays completely unpushed (translateY == 0.0, zero black void at bottom!)
    final tx = tester.widget<Transform>(find.byKey(const ValueKey('rd_video_transform')));
    expect(tx.transform.getTranslation().y, closeTo(0.0, 0.01));
    expect(tx.transform.getTranslation().x, closeTo(0.0, 0.01));

    // Dragging on portrait trackpad smoothly moves the cursor up into the upper half without pushing canvas
    final pointerBefore = tester.getTopLeft(find.byKey(const ValueKey('rd_virtual_mouse_pointer')));
    await tester.drag(find.byKey(const ValueKey('rd_portrait_trackpad')), const Offset(-80, -120));
    await tester.pump(const Duration(milliseconds: 30));
    final pointerAfter = tester.getTopLeft(find.byKey(const ValueKey('rd_virtual_mouse_pointer')));
    expect(pointerAfter.dy, lessThan(pointerBefore.dy - 40));
    expect(pointerAfter.dx, lessThan(pointerBefore.dx - 20));
    final txAfter = tester.widget<Transform>(find.byKey(const ValueKey('rd_video_transform')));
    expect(txAfter.transform.getTranslation().y, closeTo(0.0, 0.01));

    await tester.pumpWidget(const SizedBox.shrink());
    await tester.pump(const Duration(milliseconds: 50));
  });

  testWidgets('RemoteDesktopImeBar streams live delta typing, continuous Backspace, composing-safe delete, and Enter with zero TextField', (tester) async {
    late _FakeDesktopTransport fake;
    final ctrl = RemoteDesktopController(
      endpoint: DesktopEndpoint(
        mode: DesktopTransportMode.lanWs,
        uri: Uri.parse('ws://127.0.0.1:8766/ws/desktop?token=abc'),
        token: 'abc',
        hostId: 'h',
        hostName: 'PC',
      ),
      enableNativeDecoder: false,
      transportFactory: (ep) => fake = _FakeDesktopTransport(ep),
    );
    await ctrl.start();

    double reportedHeight = 0;
    await tester.pumpWidget(
      MaterialApp(
        home: Scaffold(
          body: Align(
            alignment: Alignment.bottomCenter,
            child: RemoteDesktopImeBar(
              controller: ctrl,
              onOcclusionHeightChanged: (h) => reportedHeight = h,
              onClose: () {},
              onSwitchToPcKeyboard: () {},
              onFeedback: (_) {},
            ),
          ),
        ),
      ),
    );
    await tester.pump();

    // Slim single-row Live bar (< 60dp) with unified status & no manual/voice split
    expect(find.text('直投中'), findsOneWidget);
    expect(find.text('语音转文字'), findsNothing);
    expect(reportedHeight, greaterThan(30));
    expect(reportedHeight, lessThan(60));

    // Simulate DeltaTextInputClient typing commit (Chinese / voice IME sentence)
    final client = tester.state(find.byType(RemoteDesktopImeBar)) as DeltaTextInputClient;
    final anchor = client.currentTextEditingValue!.text;
    expect(anchor.length, 16);

    client.updateEditingValueWithDeltas([
      TextEditingDeltaInsertion(
        oldText: anchor,
        textInserted: '你好世界',
        insertionOffset: anchor.length,
        selection: TextSelection.collapsed(offset: anchor.length + 4),
        composing: TextRange.empty,
      ),
    ]);
    await tester.pump();
    expect(fake.sent.last['type'], 'text_input');
    expect(fake.sent.last['text'], '你好世界');

    // Simulate Pinyin composing + backspace inside composing -> must NOT delete PC text!
    fake.sent.clear();
    final a2 = client.currentTextEditingValue!.text;
    client.updateEditingValueWithDeltas([
      TextEditingDeltaInsertion(
        oldText: a2,
        textInserted: 'ni',
        insertionOffset: a2.length,
        selection: TextSelection.collapsed(offset: a2.length + 2),
        composing: TextRange(start: a2.length, end: a2.length + 2),
      ),
    ]);
    await tester.pump();
    expect(find.text('ni'), findsOneWidget);
    expect(fake.sent, isEmpty);

    client.updateEditingValueWithDeltas([
      TextEditingDeltaDeletion(
        oldText: '${a2}ni',
        deletedRange: TextRange(start: a2.length + 1, end: a2.length + 2),
        selection: TextSelection.collapsed(offset: a2.length + 1),
        composing: TextRange(start: a2.length, end: a2.length + 1),
      ),
    ]);
    client.updateEditingValueWithDeltas([
      TextEditingDeltaDeletion(
        oldText: '${a2}n',
        deletedRange: TextRange(start: a2.length, end: a2.length + 1),
        selection: TextSelection.collapsed(offset: a2.length),
        composing: TextRange.empty,
      ),
    ]);
    await tester.pump();
    expect(fake.sent.where((m) => m['type'] == 'key_event' && m['key'] == 'Backspace'), isEmpty);

    // Now pressing Backspace on phone keyboard deletes from space anchor -> sends PC Backspace immediately!
    for (int i = 0; i < 3; i++) {
      final cur = client.currentTextEditingValue!.text;
      client.updateEditingValueWithDeltas([
        TextEditingDeltaDeletion(
          oldText: cur,
          deletedRange: TextRange(start: cur.length - 1, end: cur.length),
          selection: TextSelection.collapsed(offset: cur.length - 1),
          composing: TextRange.empty,
        ),
      ]);
    }
    await tester.pump();
    final bsEvents = fake.sent.where((m) => m['type'] == 'key_event' && m['key'] == 'Backspace').toList();
    expect(bsEvents.length, 3);

    // Keyboard action (Send/Enter) -> sends Enter to PC
    client.performAction(TextInputAction.send);
    await tester.pump();
    expect(fake.sent.last['type'], 'key_event');
    expect(fake.sent.last['key'], 'Enter');
    expect(find.byType(TextField), findsNothing);

    // WeType / Sogou voice IME keeps recognized Chinese inside `composing`:
    // must stream LIVE to PC immediately, support ASR self-correction & Backspace, and NOT duplicate on Send!
    fake.sent.clear();
    final av = client.currentTextEditingValue!.text;
    client.updateEditingValueWithDeltas([
      TextEditingDeltaInsertion(
        oldText: av,
        textInserted: '这是我的语因',
        insertionOffset: av.length,
        selection: TextSelection.collapsed(offset: av.length + 6),
        composing: TextRange(start: av.length, end: av.length + 6),
      ),
    ]);
    await tester.pump();
    expect(fake.sent.last['type'], 'text_input');
    expect(fake.sent.last['text'], '这是我的语因');

    // Voice ASR refines last character ('语因' -> '语音') -> sends 1 Backspace + '音'
    fake.sent.clear();
    client.updateEditingValueWithDeltas([
      TextEditingDeltaReplacement(
        oldText: '${av}这是我的语因',
        replacementText: '这是我的语音',
        replacedRange: TextRange(start: av.length, end: av.length + 6),
        selection: TextSelection.collapsed(offset: av.length + 6),
        composing: TextRange(start: av.length, end: av.length + 6),
      ),
    ]);
    await tester.pump();
    expect(fake.sent.where((m) => m['type'] == 'key_event' && m['key'] == 'Backspace').length, 1);
    expect(fake.sent.last['type'], 'text_input');
    expect(fake.sent.last['text'], '音');

    // User taps Backspace while voice text is still in composing -> immediately deletes 1 char on PC!
    fake.sent.clear();
    client.updateEditingValueWithDeltas([
      TextEditingDeltaDeletion(
        oldText: '${av}这是我的语音',
        deletedRange: TextRange(start: av.length + 5, end: av.length + 6),
        selection: TextSelection.collapsed(offset: av.length + 5),
        composing: TextRange(start: av.length, end: av.length + 5),
      ),
    ]);
    await tester.pump();
    expect(fake.sent.where((m) => m['type'] == 'key_event' && m['key'] == 'Backspace').length, 1);

    // User taps green '发送' -> sends ONLY Enter (zero duplicate text!)
    fake.sent.clear();
    client.performAction(TextInputAction.send);
    await tester.pump();
    expect(fake.sent.where((m) => m['type'] == 'text_input'), isEmpty);
    expect(fake.sent.last['type'], 'key_event');
    expect(fake.sent.last['key'], 'Enter');

    // Direct native Android InputConnection event path: WeType voice + backspace + Pinyin + Enter!
    final dynamic barState = tester.state(find.byType(RemoteDesktopImeBar));
    fake.sent.clear();
    barState.handleNativeImeEvent(const RemoteImeNativeEvent(kind: 'composing', text: '你想说什么'));
    await tester.pump();
    expect(fake.sent.last['type'], 'text_input');
    expect(fake.sent.last['text'], '你想说什么');

    // Backspace after voice finishComposing -> sends PC Backspace immediately even when buffer is empty!
    fake.sent.clear();
    barState.handleNativeImeEvent(const RemoteImeNativeEvent(kind: 'finishComposing', text: '你想说什么'));
    barState.handleNativeImeEvent(const RemoteImeNativeEvent(kind: 'backspace', count: 1));
    barState.handleNativeImeEvent(const RemoteImeNativeEvent(kind: 'backspace', count: 1));
    await tester.pump();
    expect(fake.sent.where((m) => m['type'] == 'text_input'), isEmpty);
    expect(fake.sent.where((m) => m['type'] == 'key_event' && m['key'] == 'Backspace').length, 2);

    // Pinyin composing does NOT leak raw ASCII, commit sends Chinese
    fake.sent.clear();
    barState.handleNativeImeEvent(const RemoteImeNativeEvent(kind: 'composing', text: 'nihao'));
    await tester.pump();
    expect(fake.sent, isEmpty);
    barState.handleNativeImeEvent(const RemoteImeNativeEvent(kind: 'commit', text: '你好'));
    await tester.pump();
    expect(fake.sent.last['type'], 'text_input');
    expect(fake.sent.last['text'], '你好');

    ctrl.dispose();
  });

  testWidgets('RemoteDesktopImeBar auto-closes when system keyboard collapses, unless picking IME', (tester) async {
    NativeBridge.imeVisible.value = false;
    late _FakeDesktopTransport fake;
    final ctrl = RemoteDesktopController(
      endpoint: DesktopEndpoint(
        mode: DesktopTransportMode.lanWs,
        uri: Uri.parse('ws://127.0.0.1:8766/ws/desktop?token=abc'),
        token: 'abc',
        hostId: 'h',
        hostName: 'PC',
      ),
      enableNativeDecoder: false,
      transportFactory: (ep) => fake = _FakeDesktopTransport(ep),
    );
    await ctrl.start();

    int closeCount = 0;
    await tester.pumpWidget(
      MaterialApp(
        home: Scaffold(
          body: Align(
            alignment: Alignment.bottomCenter,
            child: RemoteDesktopImeBar(
              controller: ctrl,
              onClose: () => closeCount++,
              onSwitchToPcKeyboard: () {},
              onFeedback: (_) {},
            ),
          ),
        ),
      ),
    );
    await tester.pump();

    // System IME opens (floating or docked) -> bar stays open
    NativeBridge.imeVisible.value = true;
    await tester.pump(const Duration(milliseconds: 700));
    expect(closeCount, 0);

    // Scroll to and tap '切输入法' -> temporarily suppresses auto-close while picker hides keyboard
    await tester.drag(find.byType(ListView), const Offset(-300, 0));
    await tester.pump();
    await tester.tap(find.text('切输入法'));
    await tester.pump();
    NativeBridge.imeVisible.value = false;
    await tester.pump(const Duration(milliseconds: 300));
    expect(closeCount, 0);

    // After picker closes and keyboard reopens, collapsing keyboard immediately triggers auto-close!
    NativeBridge.imeVisible.value = true;
    await tester.pump(const Duration(milliseconds: 100));
    NativeBridge.imeVisible.value = false;
    await tester.pump(const Duration(milliseconds: 200));
    expect(closeCount, 1);
    expect(fake.sent.any((m) => m['type'] == 'configure'), isTrue);

    NativeBridge.imeVisible.value = false;
    ctrl.dispose();
  });

  test('RemoteDesktopController gates out-of-sequence H.264/HEVC P-frames and recovers cleanly on IDR', () async {
    late _FakeDesktopTransport fake;
    final decodedSeqs = <int>[];
    final ctrl = RemoteDesktopController(
      endpoint: DesktopEndpoint(
        mode: DesktopTransportMode.lanWs,
        uri: Uri.parse('ws://127.0.0.1:8766/ws/desktop?token=abc'),
        token: 'abc',
        hostId: 'h',
        hostName: 'PC',
      ),
      enableNativeDecoder: false,
      hardwareVideoSink: (pkt) => decodedSeqs.add(pkt.sequence),
      transportFactory: (ep) => fake = _FakeDesktopTransport(ep),
    );
    await ctrl.start();
    fake.sent.clear();

    DesktopFramePacket makeH264(int seq, {bool key = false}) => DesktopFramePacket.tryDecode(
          _buildPacket(
            codec: DesktopFramePacket.codecH264,
            flags: key ? (DesktopFramePacket.flagKeyFrame | DesktopFramePacket.flagConfig) : 0,
            seq: seq,
            payload: const [0, 0, 0, 1, 0x65, 0x88],
          ),
        )!;

    // Leading P-frame before first IDR must be dropped and request a keyframe
    fake.emitFrame(makeH264(1, key: false));
    await Future<void>.delayed(Duration.zero);
    expect(decodedSeqs, isEmpty);
    expect(ctrl.droppedCorruptFrames, 1);
    expect(fake.sent.where((m) => m['type'] == 'request_keyframe').length, 1);

    // IDR (seq=2) unlocks decoder; contiguous P-frames (3, 4) decode cleanly
    fake.emitFrame(makeH264(2, key: true));
    fake.emitFrame(makeH264(3, key: false));
    fake.emitFrame(makeH264(4, key: false));
    await Future<void>.delayed(Duration.zero);
    expect(decodedSeqs, equals([2, 3, 4]));
    expect(ctrl.awaitingKeyFrame, isFalse);

    // Sequence gap (5 dropped -> 6 arrives, then 7 arrives): BOTH 6 and 7 MUST be dropped (zero smear!)
    fake.emitFrame(makeH264(6, key: false));
    fake.emitFrame(makeH264(7, key: false));
    await Future<void>.delayed(Duration.zero);
    expect(decodedSeqs, equals([2, 3, 4]));
    expect(ctrl.awaitingKeyFrame, isTrue);
    expect(ctrl.droppedCorruptFrames, 3);

    // Next IDR (seq=8) + contiguous delta (seq=9) immediately resume clean decoding
    fake.emitFrame(makeH264(8, key: true));
    fake.emitFrame(makeH264(9, key: false));
    await Future<void>.delayed(Duration.zero);
    expect(decodedSeqs, equals([2, 3, 4, 8, 9]));
    expect(ctrl.awaitingKeyFrame, isFalse);

    ctrl.dispose();
  });

  test('RemoteDesktopController handles uipi_blocked warnings, privileged service state, and sendCtrlAltDel', () async {
    late _FakeDesktopTransport fake;
    final ctrl = RemoteDesktopController(
      endpoint: DesktopEndpoint(
        mode: DesktopTransportMode.lanWs,
        uri: Uri.parse('ws://127.0.0.1:8766/ws/desktop?token=abc'),
        token: 'abc',
        hostId: 'h',
        hostName: 'PC',
      ),
      enableNativeDecoder: false,
      transportFactory: (ep) => fake = _FakeDesktopTransport(ep),
    );
    await ctrl.start();
    fake.sent.clear();

    expect(ctrl.privilegedServiceActive, isFalse);
    expect(ctrl.uipiWarning.value, isNull);

    // Elevated window UIPI warning displays process name
    fake.emitControl({
      'type': 'uipi_blocked',
      'reason': 'elevated_window',
      'processName': 'argus-admin',
    });
    await Future<void>.delayed(Duration.zero);
    expect(ctrl.uipiWarning.value, contains('argus-admin'));

    // Ctrl+Alt+Del emits send_sas command
    ctrl.sendCtrlAltDel();
    expect(fake.sent.last['type'], 'send_sas');

    // Secure desktop warning
    fake.emitControl({
      'type': 'uipi_blocked',
      'reason': 'secure_desktop',
      'processName': 'Winlogon',
    });
    await Future<void>.delayed(Duration.zero);
    expect(ctrl.uipiWarning.value, contains('安全桌面'));

    // Enabling privileged service on host clears warning and updates status
    fake.emitControl({
      'type': 'stream_state',
      'monitorIndex': 0,
      'codec': 'h264',
      'width': 1920,
      'height': 1080,
      'fps': 60,
      'privilegedServiceActive': true,
    });
    await Future<void>.delayed(Duration.zero);
    expect(ctrl.privilegedServiceActive, isTrue);
    expect(ctrl.uipiWarning.value, isNull);

    ctrl.dispose();
  });

  testWidgets('Fullscreen zoomed remote desktop allows silky 4-way two-finger pan even with virtual mouse active or touched', (tester) async {
    tester.view.physicalSize = const Size(900, 420);
    tester.view.devicePixelRatio = 1.0;
    addTearDown(() {
      tester.view.resetPhysicalSize();
      tester.view.resetDevicePixelRatio();
    });

    late _FakeDesktopTransport fake;
    await tester.pumpWidget(
      MaterialApp(
        theme: buildMobileHubTheme(Brightness.dark),
        home: RemoteDesktopPage(
          endpoint: DesktopEndpoint(
            mode: DesktopTransportMode.lanWs,
            uri: Uri.parse('ws://127.0.0.1:8766/ws/desktop?token=abc'),
            token: 'abc',
            hostId: 'h',
            hostName: 'PC',
          ),
          initialLandscape: true,
          transportFactory: (ep) => fake = _FakeDesktopTransport(ep),
        ),
      ),
    );
    await tester.pump(const Duration(milliseconds: 50));

    // Emit real JPEG frame + cursor positioned near bottom-right (worst-case edgePush scenario!)
    fake.emitControl({
      'type': 'stream_state',
      'monitorIndex': 0,
      'codec': 'jpeg',
      'width': 1920,
      'height': 1080,
      'fps': 60,
      'cursorX': 0.80,
      'cursorY': 0.88,
    });
    final jpegPkt = DesktopFramePacket.tryDecode(
      _buildPacket(
        codec: DesktopFramePacket.codecJpeg,
        width: 1920,
        height: 1080,
        payload: [
          0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01, 0x01, 0x00, 0x00, 0x01,
          0x00, 0x01, 0x00, 0x00, 0xFF, 0xDB, 0x00, 0x43, 0x00, 0x08, 0x06, 0x06, 0x07, 0x06, 0x05, 0x08,
          0x07, 0x07, 0x07, 0x09, 0x09, 0x08, 0x0A, 0x0C, 0x14, 0x0D, 0x0C, 0x0B, 0x0B, 0x0C, 0x19, 0x12,
          0x13, 0x0F, 0x14, 0x1D, 0x1A, 0x1F, 0x1E, 0x1D, 0x1A, 0x1C, 0x1C, 0x20, 0x24, 0x2E, 0x27, 0x20,
          0x22, 0x2C, 0x23, 0x1C, 0x1C, 0x28, 0x37, 0x29, 0x2C, 0x30, 0x31, 0x34, 0x34, 0x34, 0x1F, 0x27,
          0x39, 0x3D, 0x38, 0x32, 0x3C, 0x2E, 0x33, 0x34, 0x32, 0xFF, 0xC0, 0x00, 0x0B, 0x08, 0x00, 0x01,
          0x00, 0x01, 0x01, 0x01, 0x11, 0x00, 0xFF, 0xC4, 0x00, 0x14, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00,
          0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x09, 0xFF, 0xC4, 0x00, 0x14,
          0x10, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
          0x00, 0x00, 0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x00, 0x3F, 0x00, 0xD2, 0xCF, 0x20, 0xFF,
          0xD9,
        ],
      ),
    )!;
    fake.emitFrame(jpegPkt);
    await tester.pump(const Duration(milliseconds: 50));

    expect(find.byKey(const ValueKey('rd_virtual_mouse_palm')), findsOneWidget);

    Matrix4 videoMatrix() =>
        tester.widget<Transform>(find.byKey(const ValueKey('rd_video_transform'))).transform;

    // 1. Pinch-zoom in to ~2.2x
    final vp = tester.getRect(find.byKey(const ValueKey('rd_video_viewport')));
    final g1 = await tester.startGesture(Offset(vp.center.dx - 45, vp.center.dy));
    final g2 = await tester.startGesture(Offset(vp.center.dx + 45, vp.center.dy));
    await tester.pump();
    await g1.moveBy(const Offset(-55, 0));
    await g2.moveBy(const Offset(55, 0));
    await tester.pump();
    await g1.up();
    await g2.up();
    await tester.pump();

    final zoomedScale = videoMatrix().getMaxScaleOnAxis();
    expect(zoomedScale, greaterThan(1.8));

    // 2. Two-finger pan DOWN & RIGHT (must move canvas smoothly toward top-left, NOT locked by edgePush!)
    final beforePan = videoMatrix().getTranslation();
    final p1 = await tester.startGesture(Offset(vp.left + 120, vp.top + 80));
    final p2 = await tester.startGesture(Offset(vp.left + 200, vp.top + 80));
    await tester.pump();
    await p1.moveBy(const Offset(180, 160));
    await p2.moveBy(const Offset(180, 160));
    await tester.pump();
    final afterDownRight = videoMatrix().getTranslation();
    expect(afterDownRight.x, greaterThan(beforePan.x + 80));
    expect(afterDownRight.y, greaterThan(beforePan.y + 80));

    // Continue dragging UP & LEFT in the opposite direction -> moves freely across zoomed desktop!
    await p1.moveBy(const Offset(-280, -240));
    await p2.moveBy(const Offset(-280, -240));
    await tester.pump();
    final afterUpLeft = videoMatrix().getTranslation();
    expect(afterUpLeft.x, lessThan(afterDownRight.x - 120));
    expect(afterUpLeft.y, lessThan(afterDownRight.y - 120));
    await p1.up();
    await p2.up();
    await tester.pump();

    // 3. Two-finger pan where Finger 1 lands directly on the virtual mouse left button!
    // Must cancel virtual mouse click cleanly (zero stray mouse_button sent) AND pan the canvas!
    fake.sent.clear();
    final mouseLeftCenter = tester.getCenter(find.byKey(const ValueKey('rd_virtual_mouse_left')));
    final panBeforeMouseTouch = videoMatrix().getTranslation();
    final m1 = await tester.startGesture(mouseLeftCenter);
    await tester.pump(const Duration(milliseconds: 10));
    final m2 = await tester.startGesture(Offset(vp.left + 80, vp.top + 80));
    await tester.pump();
    await m1.moveBy(const Offset(140, 110));
    await m2.moveBy(const Offset(140, 110));
    await tester.pump();
    await m1.up();
    await m2.up();
    await tester.pump();

    final panAfterMouseTouch = videoMatrix().getTranslation();
    expect(panAfterMouseTouch.x, greaterThan(panBeforeMouseTouch.x + 60));
    expect(panAfterMouseTouch.y, greaterThan(panBeforeMouseTouch.y + 60));
    expect(fake.sent.where((m) => m['type'] == 'mouse_button'), isEmpty);

    // 4. Single-finger tap on virtual mouse left button afterward sends EXACTLY ONE left click
    fake.sent.clear();
    await tester.tap(find.byKey(const ValueKey('rd_virtual_mouse_left')));
    await tester.pump();
    final clicks = fake.sent.where((m) => m['type'] == 'mouse_button' && m['button'] == 'left').toList();
    expect(clicks.length, 1);

    await tester.pumpWidget(const SizedBox.shrink());
    await tester.pump(const Duration(milliseconds: 50));
  });
}
