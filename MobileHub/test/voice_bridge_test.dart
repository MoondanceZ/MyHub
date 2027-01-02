import 'dart:typed_data';

import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:mobile_hub/services/voice_bridge_client.dart';

void main() {
  TestWidgetsFlutterBinding.ensureInitialized();

  const recordChannel = MethodChannel('com.llfbandit.record/messages');

  setUpAll(() {
    TestDefaultBinaryMessengerBinding.instance.defaultBinaryMessenger
        .setMockMethodCallHandler(recordChannel, (call) async {
      switch (call.method) {
        case 'isRecording':
          return false;
        case 'hasPermission':
          return true;
        default:
          return null;
      }
    });
  });

  tearDownAll(() async {
    await Future<void>.delayed(const Duration(milliseconds: 50));
    TestDefaultBinaryMessengerBinding.instance.defaultBinaryMessenger
        .setMockMethodCallHandler(recordChannel, null);
  });

  group('VoiceBridgeClient PCM pipeline', () {
    test('updates waveform levels in place without throwing on fixed list', () {
      final client = VoiceBridgeClient();
      addTearDown(client.dispose);

      final pcm = Uint8List(640);
      final bd = ByteData.sublistView(pcm);
      for (int i = 0; i < pcm.length; i += 2) {
        bd.setInt16(i, 8192, Endian.little);
      }

      for (int i = 0; i < 40; i++) {
        final out = client.processPcmForTest(pcm);
        expect(out.length, 640);
      }
      expect(client.levels.length, VoiceBridgeClient.barCount);
      expect(client.levels.last, closeTo(0.5, 0.01));
    });

    test('carries over odd PCM bytes so every emitted chunk has even length', () {
      final client = VoiceBridgeClient();
      addTearDown(client.dispose);

      // 3 bytes: [0x00, 0x10] (= 4096) + trailing [0x00]
      final first = client.processPcmForTest(Uint8List.fromList([0x00, 0x10, 0x00]));
      expect(first.length, 2);
      expect(ByteData.sublistView(first).getInt16(0, Endian.little), 4096);

      // Next 3 bytes: carried [0x00] + [0x20] (= 8192) + [0x00, 0x30] (= 12288)
      final second = client.processPcmForTest(Uint8List.fromList([0x20, 0x00, 0x30]));
      expect(second.length, 4);
      final bd2 = ByteData.sublistView(second);
      expect(bd2.getInt16(0, Endian.little), 8192);
      expect(bd2.getInt16(2, Endian.little), 12288);
    });

    test('applies gain clamping and outputs silent even frames when muted', () {
      final client = VoiceBridgeClient();
      addTearDown(client.dispose);

      final pcm = Uint8List(4);
      ByteData.sublistView(pcm)
        ..setInt16(0, 10000, Endian.little)
        ..setInt16(2, -20000, Endian.little);

      client.setGainDb(6.0);
      final boosted = client.processPcmForTest(pcm);
      final bdBoost = ByteData.sublistView(boosted);
      expect(bdBoost.getInt16(0, Endian.little), greaterThan(19000));
      expect(bdBoost.getInt16(2, Endian.little), -32768);

      client.toggleMute();
      final muted = client.processPcmForTest(pcm);
      expect(muted.length, 4);
      expect(muted.every((b) => b == 0), isTrue);
    });
  });
}
