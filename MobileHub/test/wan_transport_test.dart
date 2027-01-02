import 'dart:convert';
import 'dart:io';
import 'dart:typed_data';

import 'package:flutter_test/flutter_test.dart';
import 'package:mobile_hub/services/wan_crypto.dart';
import 'package:mobile_hub/services/wan_protocol.dart';

Uint8List _hex(String s) {
  final clean = s.replaceAll(RegExp(r'\s+'), '');
  final out = Uint8List(clean.length ~/ 2);
  for (int i = 0; i < out.length; i++) {
    out[i] = int.parse(clean.substring(i * 2, i * 2 + 2), radix: 16);
  }
  return out;
}

String _toHex(Uint8List b) => b.map((x) => x.toRadixString(16).padLeft(2, '0')).join();

void main() {
  test('RFC 7748 X25519 official test vectors match bit-for-bit', () {
    // RFC 7748 Section 6.1 Diffie-Hellman test vector
    final alicePriv = _hex('77076d0a7318a57d3c16c17251b26645df4c2f87ebc0992ab177fba51db92c2a');
    final alicePubExpected = '8520f0098930a754748b7ddcb43ef75a0dbf3a0d26381af4eba4a98eaa9b4e6a';
    final bobPriv = _hex('5dab087e624a8a4b79e17f8b83800ee66f3bb1292618b6fd1c2f8b27ff88e0eb');
    final bobPubExpected = 'de9edb7d7b7dc1b4d35b61c2ece435373f8343c85b78674dadfc7e146f882b4f';
    final sharedExpected = '4a5d9d5ba4ce2de1728e3bf480350f25e07e21c947d19e3376f09b3c1e161742';

    final alicePub = WanCrypto.x25519PublicFromPrivate(alicePriv);
    final bobPub = WanCrypto.x25519PublicFromPrivate(bobPriv);
    expect(_toHex(alicePub), equals(alicePubExpected));
    expect(_toHex(bobPub), equals(bobPubExpected));

    final s1 = WanCrypto.x25519(alicePriv, bobPub);
    final s2 = WanCrypto.x25519(bobPriv, alicePub);
    expect(_toHex(s1), equals(sharedExpected));
    expect(_toHex(s2), equals(sharedExpected));
  });

  test('RFC 8439 Section 2.8.2 ChaCha20-Poly1305 AEAD official test vector matches bit-for-bit', () {
    final key = _hex('808182838485868788898a8b8c8d8e8f909192939495969798999a9b9c9d9e9f');
    final nonce = _hex('070000004041424344454647');
    final aad = _hex('50515253c0c1c2c3c4c5c6c7');
    final plaintext = Uint8List.fromList(utf8.encode(
      "Ladies and Gentlemen of the class of '99: If I could offer you only one tip for the future, sunscreen would be it.",
    ));
    const expectedCipherHex =
        'd31a8d34648e60db7b86afbc53ef7ec2a4aded51296e08fea9e2b5a736ee62d6'
        '3dbea45e8ca9671282fafb69da92728b1a71de0a9e060b2905d6a5b67ecd3b36'
        '92ddbd7f2d778b8c9803aee328091b58fab324e4fad675945585808b4831d7bc'
        '3ff4def08e4b7a9de576d26586cec64b6116';
    const expectedTagHex = '1ae10b594f09e26a7e902ecbd0600691';

    final sealed = WanCrypto.encrypt(key, nonce, plaintext, aad: aad);
    expect(_toHex(sealed), equals(expectedCipherHex + expectedTagHex));

    final decrypted = WanCrypto.tryDecrypt(key, nonce, sealed, aad: aad);
    expect(decrypted, isNotNull);
    expect(utf8.decode(decrypted!), equals(utf8.decode(plaintext)));

    // Tampered tag or AAD must fail
    final tampered = Uint8List.fromList(sealed)..[sealed.length - 1] ^= 0x01;
    expect(WanCrypto.tryDecrypt(key, nonce, tampered, aad: aad), isNull);
    final badAad = Uint8List.fromList(aad)..[0] ^= 0xFF;
    expect(WanCrypto.tryDecrypt(key, nonce, sealed, aad: badAad), isNull);
  });

  test('Cross-platform session key derivation and mutual auth proofs are deterministic', () {
    final hostPriv = _hex('77076d0a7318a57d3c16c17251b26645df4c2f87ebc0992ab177fba51db92c2a');
    final clientPriv = _hex('5dab087e624a8a4b79e17f8b83800ee66f3bb1292618b6fd1c2f8b27ff88e0eb');
    final hostPub = WanCrypto.x25519PublicFromPrivate(hostPriv);
    final clientPub = WanCrypto.x25519PublicFromPrivate(clientPriv);
    final hostNonce = _hex('0102030405060708090a0b0c0d0e0f10');
    final clientNonce = _hex('1112131415161718191a1b1c1d1e1f20');
    const pairToken = 'pair_token_secret_123456';
    const sessionId = 'sess_deadbeef00112233';

    final hostKeys = WanCrypto.deriveSessionKeys(
      myPrivateKey: hostPriv,
      peerPublicKey: clientPub,
      pairToken: pairToken,
      hostNonce16: hostNonce,
      clientNonce16: clientNonce,
      sessionId: sessionId,
    );
    final clientKeys = WanCrypto.deriveSessionKeys(
      myPrivateKey: clientPriv,
      peerPublicKey: hostPub,
      pairToken: pairToken,
      hostNonce16: hostNonce,
      clientNonce16: clientNonce,
      sessionId: sessionId,
    );

    expect(hostKeys.hostToClientKey, equals(clientKeys.hostToClientKey));
    expect(hostKeys.clientToHostKey, equals(clientKeys.clientToHostKey));
    expect(hostKeys.punchKey, equals(clientKeys.punchKey));
    expect(hostKeys.sessionTag, equals(clientKeys.sessionTag));
    // Bit-for-bit match against C# DeskHub WanCrypto.DeriveSessionKeys output!
    expect(hostKeys.sessionTag, equals(0x9D6072BB));
    expect(_toHex(Uint8List.sublistView(hostKeys.hostToClientKey, 0, 4)), equals('f4177306'));

    // Verify UDP & Relay E2EE round-trip using derived keys
    final msg = Uint8List.fromList(utf8.encode('{"type":"ping","ts":42}'));
    final udp = WanProtocol.encodeUdpPacket(
      sessionTag: hostKeys.sessionTag,
      type: WanUdpPacketType.ctrlData,
      pktNonce: 7,
      direction: WanProtocol.dirHostToClient,
      key32: hostKeys.hostToClientKey,
      plaintext: msg,
    );
    final decoded = WanProtocol.tryDecodeUdpPacket(
      datagram: udp,
      expectedSessionTag: clientKeys.sessionTag,
      expectedDirection: WanProtocol.dirHostToClient,
      key32: clientKeys.hostToClientKey,
    );
    expect(decoded, isNotNull);
    expect(decoded!.type, WanUdpPacketType.ctrlData);
    expect(decoded.pktNonce, 7);
    expect(utf8.decode(decoded.plaintext), '{"type":"ping","ts":42}');

    // Verify UDP AudioData & Relay RelayChannelAudio round-trip
    final audioSample = Uint8List.fromList(List<int>.generate(987, (i) => i & 0xFF));
    final audioUdp = WanProtocol.encodeUdpPacket(
      sessionTag: hostKeys.sessionTag,
      type: WanUdpPacketType.audioData,
      pktNonce: 8,
      direction: WanProtocol.dirHostToClient,
      key32: hostKeys.hostToClientKey,
      plaintext: audioSample,
    );
    final decodedAudioUdp = WanProtocol.tryDecodeUdpPacket(
      datagram: audioUdp,
      expectedSessionTag: clientKeys.sessionTag,
      expectedDirection: WanProtocol.dirHostToClient,
      key32: clientKeys.hostToClientKey,
    );
    expect(decodedAudioUdp, isNotNull);
    expect(decodedAudioUdp!.type, WanUdpPacketType.audioData);
    expect(decodedAudioUdp.plaintext, equals(audioSample));

    final audioRelay = WanProtocol.encodeRelayEnvelope(
      sessionTag: hostKeys.sessionTag,
      channel: WanProtocol.relayChannelAudio,
      seqNonce: 9,
      direction: WanProtocol.dirHostToClient,
      key32: hostKeys.hostToClientKey,
      plaintext: audioSample,
    );
    final decodedAudioRelay = WanProtocol.tryDecodeRelayEnvelope(
      envelope: audioRelay,
      expectedSessionTag: clientKeys.sessionTag,
      expectedDirection: WanProtocol.dirHostToClient,
      key32: clientKeys.hostToClientKey,
    );
    expect(decodedAudioRelay, isNotNull);
    expect(decodedAudioRelay!.channel, WanProtocol.relayChannelAudio);
    expect(decodedAudioRelay.plaintext, equals(audioSample));

    // Proof verification
    final cProof = WanCrypto.computeClientProof(
      pairToken: pairToken,
      sessionId: sessionId,
      deviceId: 'phone-1',
      clientPubBase64: base64Encode(clientPub),
      clientNonceBase64: base64Encode(clientNonce),
    );
    expect(WanCrypto.verifyProof(cProof, cProof), isTrue);
    expect(WanCrypto.verifyProof(cProof, '${cProof}x'), isFalse);
  });

  test('UDP video sharding + XOR FEC recovers single lost shard per stripe with 0 retransmissions', () {
    // Build a 10KB synthetic video frame packet (~9 data shards = 2 FEC stripes: 6 + 3)
    final frame = Uint8List(10240);
    for (int i = 0; i < frame.length; i++) {
      frame[i] = (i * 31 + 17) & 0xFF;
    }

    final shards = WanProtocol.splitVideoFrameWithFec(
      frameId: 100,
      isKeyFrame: true,
      framePacket: frame,
    );
    final dataShards = shards.where((s) => s.type == WanUdpPacketType.videoShard).toList();
    final fecShards = shards.where((s) => s.type == WanUdpPacketType.videoFec).toList();
    expect(dataShards.length, 9);
    expect(fecShards.length, 2);

    // Drop shard #2 from stripe 0 and shard #8 (last short shard!) from stripe 1
    final assembler = WanVideoFrameAssembler();
    Uint8List? recovered;
    for (int i = 0; i < dataShards.length; i++) {
      if (i == 2 || i == 8) continue;
      final res = assembler.addPacket(dataShards[i].type, dataShards[i].payload);
      expect(res.frame, isNull);
    }
    for (final fec in fecShards) {
      final res = assembler.addPacket(fec.type, fec.payload);
      if (res.frame != null) recovered = res.frame;
    }

    expect(recovered, isNotNull);
    expect(recovered, equals(frame));
  });

  test('STUN binding response parser extracts XOR-MAPPED-ADDRESS IPv4 accurately', () {
    final req = WanProtocol.buildStunBindingRequest();
    final resp = Uint8List(32);
    final bd = ByteData.sublistView(resp);
    bd.setUint16(0, 0x0101, Endian.big);
    bd.setUint16(2, 12, Endian.big);
    bd.setUint32(4, 0x2112A442, Endian.big);
    resp.setRange(8, 20, req.txId);
    bd.setUint16(20, 0x0020, Endian.big);
    bd.setUint16(22, 8, Endian.big);
    resp[25] = 0x01;
    bd.setUint16(26, 45678 ^ 0x2112, Endian.big);
    // 203.0.113.18 = 0xCB007112 (RFC 5737 TEST-NET-3)
    bd.setUint32(28, 0xCB007112 ^ 0x2112A442, Endian.big);

    final parsed = WanProtocol.tryParseStunBindingResponse(resp, req.txId);
    expect(parsed, isNotNull);
    expect(parsed!.address, equals(InternetAddress('203.0.113.18')));
    expect(parsed.port, equals(45678));
  });

  test('E2EE cloud file chunk framing round-trips identically to C# WanProtocol', () {
    final chunk = Uint8List.fromList([0x10, 0x20, 0x30, 0x40, 0x55]);
    final encoded = WanProtocol.encodeFileChunk(txId: 'cd42', chunkSeq: 7, data: chunk);
    expect(encoded.length, 1 + 4 + 4 + 5);
    final decoded = WanProtocol.tryDecodeFileChunk(encoded);
    expect(decoded, isNotNull);
    expect(decoded!.txId, 'cd42');
    expect(decoded.chunkSeq, 7);
    expect(decoded.data, equals(chunk));

    // Reject truncated or invalid frames
    expect(WanProtocol.tryDecodeFileChunk(Uint8List.fromList([5, 0x61])), isNull);
    expect(WanProtocol.tryDecodeFileChunk(Uint8List.fromList([0, 0, 0, 0, 1, 0])), isNull);
  });
}
