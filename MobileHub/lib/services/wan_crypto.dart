import 'dart:convert';
import 'dart:math';
import 'dart:typed_data';

/// Pure-Dart, zero-dependency cryptography bit-for-bit compatible with DeskHub's WanCrypto.cs:
/// - SHA-256 / HMAC-SHA256 / HKDF-SHA256
/// - RFC 7748 X25519 ephemeral ECDH
/// - RFC 8439 ChaCha20-Poly1305 AEAD
class WanSessionKeys {
  const WanSessionKeys({
    required this.hostToClientKey,
    required this.clientToHostKey,
    required this.punchKey,
    required this.sessionTag,
  });

  final Uint8List hostToClientKey;
  final Uint8List clientToHostKey;
  final Uint8List punchKey;
  final int sessionTag;
}

class WanCrypto {
  static const int keySize = 32;
  static const int nonceSize = 12;
  static const int tagSize = 16;

  static final Random _secureRandom = Random.secure();
  static final BigInt _p = (BigInt.one << 255) - BigInt.from(19);
  static final BigInt _a24 = BigInt.from(121665);
  static final Uint8List _basePoint = Uint8List(32)..[0] = 9;
  static final Uint8List _emptyBytes = Uint8List(0);

  static Uint8List randomBytes(int length) {
    final out = Uint8List(length);
    for (int i = 0; i < length; i++) {
      out[i] = _secureRandom.nextInt(256);
    }
    return out;
  }

  // --- SHA-256 (FIPS 180-4) ---

  static const List<int> _sha256K = [
    0x428a2f98, 0x71374491, 0xb5c0fbcf, 0xe9b5dba5, 0x3956c25b, 0x59f111f1, 0x923f82a4, 0xab1c5ed5,
    0xd807aa98, 0x12835b01, 0x243185be, 0x550c7dc3, 0x72be5d74, 0x80deb1fe, 0x9bdc06a7, 0xc19bf174,
    0xe49b69c1, 0xefbe4786, 0x0fc19dc6, 0x240ca1cc, 0x2de92c6f, 0x4a7484aa, 0x5cb0a9dc, 0x76f988da,
    0x983e5152, 0xa831c66d, 0xb00327c8, 0xbf597fc7, 0xc6e00bf3, 0xd5a79147, 0x06ca6351, 0x14292967,
    0x27b70a85, 0x2e1b2138, 0x4d2c6dfc, 0x53380d13, 0x650a7354, 0x766a0abb, 0x81c2c92e, 0x92722c85,
    0xa2bfe8a1, 0xa81a664b, 0xc24b8b70, 0xc76c51a3, 0xd192e819, 0xd6990624, 0xf40e3585, 0x106aa070,
    0x19a4c116, 0x1e376c08, 0x2748774c, 0x34b0bcb5, 0x391c0cb3, 0x4ed8aa4a, 0x5b9cca4f, 0x682e6ff3,
    0x748f82ee, 0x78a5636f, 0x84c87814, 0x8cc70208, 0x90befffa, 0xa4506ceb, 0xbef9a3f7, 0xc67178f2,
  ];

  static int _rotr32(int x, int n) => ((x >>> n) | (x << (32 - n))) & 0xFFFFFFFF;
  static int _rotl32(int x, int n) => ((x << n) | (x >>> (32 - n))) & 0xFFFFFFFF;

  static Uint8List sha256(Uint8List data) {
    final len = data.length;
    final bitLen = len * 8;
    final padLen = ((len + 9 + 63) ~/ 64) * 64;
    final buf = Uint8List(padLen);
    buf.setRange(0, len, data);
    buf[len] = 0x80;
    final bd = ByteData.sublistView(buf);
    bd.setUint32(padLen - 8, (bitLen ~/ 0x100000000) & 0xFFFFFFFF, Endian.big);
    bd.setUint32(padLen - 4, bitLen & 0xFFFFFFFF, Endian.big);

    int h0 = 0x6a09e667, h1 = 0xbb67ae85, h2 = 0x3c6ef372, h3 = 0xa54ff53a;
    int h4 = 0x510e527f, h5 = 0x9b05688c, h6 = 0x1f83d9ab, h7 = 0x5be0cd19;
    final w = Uint32List(64);

    for (int off = 0; off < padLen; off += 64) {
      for (int i = 0; i < 16; i++) {
        w[i] = bd.getUint32(off + i * 4, Endian.big);
      }
      for (int i = 16; i < 64; i++) {
        final s0 = _rotr32(w[i - 15], 7) ^ _rotr32(w[i - 15], 18) ^ (w[i - 15] >>> 3);
        final s1 = _rotr32(w[i - 2], 17) ^ _rotr32(w[i - 2], 19) ^ (w[i - 2] >>> 10);
        w[i] = (w[i - 16] + s0 + w[i - 7] + s1) & 0xFFFFFFFF;
      }

      int a = h0, b = h1, c = h2, d = h3, e = h4, f = h5, g = h6, h = h7;
      for (int i = 0; i < 64; i++) {
        final s1 = _rotr32(e, 6) ^ _rotr32(e, 11) ^ _rotr32(e, 25);
        final ch = (e & f) ^ ((~e & 0xFFFFFFFF) & g);
        final temp1 = (h + s1 + ch + _sha256K[i] + w[i]) & 0xFFFFFFFF;
        final s0 = _rotr32(a, 2) ^ _rotr32(a, 13) ^ _rotr32(a, 22);
        final maj = (a & b) ^ (a & c) ^ (b & c);
        final temp2 = (s0 + maj) & 0xFFFFFFFF;

        h = g;
        g = f;
        f = e;
        e = (d + temp1) & 0xFFFFFFFF;
        d = c;
        c = b;
        b = a;
        a = (temp1 + temp2) & 0xFFFFFFFF;
      }
      h0 = (h0 + a) & 0xFFFFFFFF;
      h1 = (h1 + b) & 0xFFFFFFFF;
      h2 = (h2 + c) & 0xFFFFFFFF;
      h3 = (h3 + d) & 0xFFFFFFFF;
      h4 = (h4 + e) & 0xFFFFFFFF;
      h5 = (h5 + f) & 0xFFFFFFFF;
      h6 = (h6 + g) & 0xFFFFFFFF;
      h7 = (h7 + h) & 0xFFFFFFFF;
    }

    final out = Uint8List(32);
    final obd = ByteData.sublistView(out);
    obd.setUint32(0, h0, Endian.big);
    obd.setUint32(4, h1, Endian.big);
    obd.setUint32(8, h2, Endian.big);
    obd.setUint32(12, h3, Endian.big);
    obd.setUint32(16, h4, Endian.big);
    obd.setUint32(20, h5, Endian.big);
    obd.setUint32(24, h6, Endian.big);
    obd.setUint32(28, h7, Endian.big);
    return out;
  }

  static Uint8List hmacSha256(Uint8List key, Uint8List data) {
    var k = key.length > 64 ? sha256(key) : key;
    final keyBlock = Uint8List(64);
    keyBlock.setRange(0, k.length, k);

    final inner = Uint8List(64 + data.length);
    final outer = Uint8List(64 + 32);
    for (int i = 0; i < 64; i++) {
      inner[i] = keyBlock[i] ^ 0x36;
      outer[i] = keyBlock[i] ^ 0x5c;
    }
    inner.setRange(64, inner.length, data);
    final innerHash = sha256(inner);
    outer.setRange(64, outer.length, innerHash);
    return sha256(outer);
  }

  static Uint8List hkdfSha256(Uint8List ikm, Uint8List salt, Uint8List info, int length) {
    final prk = hmacSha256(salt.isEmpty ? Uint8List(32) : salt, ikm);
    final okm = Uint8List(length);
    var t = Uint8List(0);
    int offset = 0;
    int counter = 1;
    while (offset < length) {
      final input = Uint8List(t.length + info.length + 1);
      input.setRange(0, t.length, t);
      input.setRange(t.length, t.length + info.length, info);
      input[input.length - 1] = counter++;
      t = hmacSha256(prk, input);
      final take = min(t.length, length - offset);
      okm.setRange(offset, offset + take, t);
      offset += take;
    }
    return okm;
  }

  // --- RFC 7748 X25519 ---

  static ({Uint8List privateKey, Uint8List publicKey}) generateX25519KeyPair() {
    final priv = randomBytes(32);
    _clampScalar(priv);
    final pub = x25519(priv, _basePoint);
    return (privateKey: priv, publicKey: pub);
  }

  static Uint8List x25519PublicFromPrivate(Uint8List privateKey) => x25519(privateKey, _basePoint);

  static Uint8List x25519(Uint8List scalarBytes, Uint8List uBytes) {
    if (scalarBytes.length != 32 || uBytes.length != 32) {
      throw ArgumentError('X25519 inputs must be 32 bytes');
    }
    final k = Uint8List.fromList(scalarBytes);
    _clampScalar(k);
    final uCopy = Uint8List.fromList(uBytes);
    uCopy[31] &= 0x7F;

    final u = _decodeLE(uCopy) % _p;
    final scalar = _decodeLE(k);

    BigInt x1 = u;
    BigInt x2 = BigInt.one;
    BigInt z2 = BigInt.zero;
    BigInt x3 = u;
    BigInt z3 = BigInt.one;
    int swap = 0;

    for (int t = 254; t >= 0; t--) {
      final kt = ((scalar >> t) & BigInt.one).toInt();
      swap ^= kt;
      if (swap != 0) {
        final tx = x2; x2 = x3; x3 = tx;
        final tz = z2; z2 = z3; z3 = tz;
      }
      swap = kt;

      final a = _mod(x2 + z2);
      final aa = _mod(a * a);
      final b = _mod(x2 - z2);
      final bb = _mod(b * b);
      final e = _mod(aa - bb);
      final c = _mod(x3 + z3);
      final d = _mod(x3 - z3);
      final da = _mod(d * a);
      final cb = _mod(c * b);
      final daPlusCb = _mod(da + cb);
      final daMinusCb = _mod(da - cb);

      x3 = _mod(daPlusCb * daPlusCb);
      z3 = _mod(x1 * _mod(daMinusCb * daMinusCb));
      x2 = _mod(aa * bb);
      z2 = _mod(e * _mod(aa + _mod(_a24 * e)));
    }

    if (swap != 0) {
      final tx = x2; x2 = x3; x3 = tx;
      final tz = z2; z2 = z3; z3 = tz;
    }

    final zInv = z2.modPow(_p - BigInt.two, _p);
    return _encodeLE(_mod(x2 * zInv));
  }

  static void _clampScalar(Uint8List k) {
    k[0] &= 248;
    k[31] &= 127;
    k[31] |= 64;
  }

  static BigInt _mod(BigInt v) {
    final r = v % _p;
    return r.isNegative ? r + _p : r;
  }

  static BigInt _decodeLE(Uint8List bytes) {
    BigInt res = BigInt.zero;
    for (int i = bytes.length - 1; i >= 0; i--) {
      res = (res << 8) | BigInt.from(bytes[i]);
    }
    return res;
  }

  static Uint8List _encodeLE(BigInt value) {
    final out = Uint8List(32);
    BigInt v = value;
    for (int i = 0; i < 32; i++) {
      out[i] = (v & BigInt.from(0xFF)).toInt();
      v >>= 8;
    }
    return out;
  }

  static bool isAllZero(Uint8List data) {
    int acc = 0;
    for (final b in data) {
      acc |= b;
    }
    return acc == 0;
  }

  static bool constantTimeEquals(Uint8List a, Uint8List b) {
    if (a.length != b.length) return false;
    int diff = 0;
    for (int i = 0; i < a.length; i++) {
      diff |= a[i] ^ b[i];
    }
    return diff == 0;
  }

  // --- RFC 8439 ChaCha20-Poly1305 (zero-allocation hot path) ---

  @pragma('vm:prefer-inline')
  static int _readLe32(Uint8List b, int o) =>
      b[o] | (b[o + 1] << 8) | (b[o + 2] << 16) | (b[o + 3] << 24);

  @pragma('vm:prefer-inline')
  static void _writeLe32(Uint8List b, int o, int v) {
    b[o] = v & 0xFF;
    b[o + 1] = (v >>> 8) & 0xFF;
    b[o + 2] = (v >>> 16) & 0xFF;
    b[o + 3] = (v >>> 24) & 0xFF;
  }

  static void _chacha20BlockWords(
    int k0,
    int k1,
    int k2,
    int k3,
    int k4,
    int k5,
    int k6,
    int k7,
    int counter,
    int n0,
    int n1,
    int n2,
    Uint8List out64,
  ) {
    const s0 = 0x61707865;
    const s1 = 0x3320646e;
    const s2 = 0x79622d32;
    const s3 = 0x6b206574;
    final s12 = counter & 0xFFFFFFFF;

    int x0 = s0, x1 = s1, x2 = s2, x3 = s3;
    int x4 = k0, x5 = k1, x6 = k2, x7 = k3;
    int x8 = k4, x9 = k5, x10 = k6, x11 = k7;
    int x12 = s12, x13 = n0, x14 = n1, x15 = n2;

    for (int i = 0; i < 10; i++) {
      // Column rounds
      x0 = (x0 + x4) & 0xFFFFFFFF; x12 ^= x0; x12 = ((x12 << 16) | (x12 >>> 16)) & 0xFFFFFFFF;
      x8 = (x8 + x12) & 0xFFFFFFFF; x4 ^= x8; x4 = ((x4 << 12) | (x4 >>> 20)) & 0xFFFFFFFF;
      x0 = (x0 + x4) & 0xFFFFFFFF; x12 ^= x0; x12 = ((x12 << 8) | (x12 >>> 24)) & 0xFFFFFFFF;
      x8 = (x8 + x12) & 0xFFFFFFFF; x4 ^= x8; x4 = ((x4 << 7) | (x4 >>> 25)) & 0xFFFFFFFF;

      x1 = (x1 + x5) & 0xFFFFFFFF; x13 ^= x1; x13 = ((x13 << 16) | (x13 >>> 16)) & 0xFFFFFFFF;
      x9 = (x9 + x13) & 0xFFFFFFFF; x5 ^= x9; x5 = ((x5 << 12) | (x5 >>> 20)) & 0xFFFFFFFF;
      x1 = (x1 + x5) & 0xFFFFFFFF; x13 ^= x1; x13 = ((x13 << 8) | (x13 >>> 24)) & 0xFFFFFFFF;
      x9 = (x9 + x13) & 0xFFFFFFFF; x5 ^= x9; x5 = ((x5 << 7) | (x5 >>> 25)) & 0xFFFFFFFF;

      x2 = (x2 + x6) & 0xFFFFFFFF; x14 ^= x2; x14 = ((x14 << 16) | (x14 >>> 16)) & 0xFFFFFFFF;
      x10 = (x10 + x14) & 0xFFFFFFFF; x6 ^= x10; x6 = ((x6 << 12) | (x6 >>> 20)) & 0xFFFFFFFF;
      x2 = (x2 + x6) & 0xFFFFFFFF; x14 ^= x2; x14 = ((x14 << 8) | (x14 >>> 24)) & 0xFFFFFFFF;
      x10 = (x10 + x14) & 0xFFFFFFFF; x6 ^= x10; x6 = ((x6 << 7) | (x6 >>> 25)) & 0xFFFFFFFF;

      x3 = (x3 + x7) & 0xFFFFFFFF; x15 ^= x3; x15 = ((x15 << 16) | (x15 >>> 16)) & 0xFFFFFFFF;
      x11 = (x11 + x15) & 0xFFFFFFFF; x7 ^= x11; x7 = ((x7 << 12) | (x7 >>> 20)) & 0xFFFFFFFF;
      x3 = (x3 + x7) & 0xFFFFFFFF; x15 ^= x3; x15 = ((x15 << 8) | (x15 >>> 24)) & 0xFFFFFFFF;
      x11 = (x11 + x15) & 0xFFFFFFFF; x7 ^= x11; x7 = ((x7 << 7) | (x7 >>> 25)) & 0xFFFFFFFF;

      // Diagonal rounds
      x0 = (x0 + x5) & 0xFFFFFFFF; x15 ^= x0; x15 = ((x15 << 16) | (x15 >>> 16)) & 0xFFFFFFFF;
      x10 = (x10 + x15) & 0xFFFFFFFF; x5 ^= x10; x5 = ((x5 << 12) | (x5 >>> 20)) & 0xFFFFFFFF;
      x0 = (x0 + x5) & 0xFFFFFFFF; x15 ^= x0; x15 = ((x15 << 8) | (x15 >>> 24)) & 0xFFFFFFFF;
      x10 = (x10 + x15) & 0xFFFFFFFF; x5 ^= x10; x5 = ((x5 << 7) | (x5 >>> 25)) & 0xFFFFFFFF;

      x1 = (x1 + x6) & 0xFFFFFFFF; x12 ^= x1; x12 = ((x12 << 16) | (x12 >>> 16)) & 0xFFFFFFFF;
      x11 = (x11 + x12) & 0xFFFFFFFF; x6 ^= x11; x6 = ((x6 << 12) | (x6 >>> 20)) & 0xFFFFFFFF;
      x1 = (x1 + x6) & 0xFFFFFFFF; x12 ^= x1; x12 = ((x12 << 8) | (x12 >>> 24)) & 0xFFFFFFFF;
      x11 = (x11 + x12) & 0xFFFFFFFF; x6 ^= x11; x6 = ((x6 << 7) | (x6 >>> 25)) & 0xFFFFFFFF;

      x2 = (x2 + x7) & 0xFFFFFFFF; x13 ^= x2; x13 = ((x13 << 16) | (x13 >>> 16)) & 0xFFFFFFFF;
      x8 = (x8 + x13) & 0xFFFFFFFF; x7 ^= x8; x7 = ((x7 << 12) | (x7 >>> 20)) & 0xFFFFFFFF;
      x2 = (x2 + x7) & 0xFFFFFFFF; x13 ^= x2; x13 = ((x13 << 8) | (x13 >>> 24)) & 0xFFFFFFFF;
      x8 = (x8 + x13) & 0xFFFFFFFF; x7 ^= x8; x7 = ((x7 << 7) | (x7 >>> 25)) & 0xFFFFFFFF;

      x3 = (x3 + x4) & 0xFFFFFFFF; x14 ^= x3; x14 = ((x14 << 16) | (x14 >>> 16)) & 0xFFFFFFFF;
      x9 = (x9 + x14) & 0xFFFFFFFF; x4 ^= x9; x4 = ((x4 << 12) | (x4 >>> 20)) & 0xFFFFFFFF;
      x3 = (x3 + x4) & 0xFFFFFFFF; x14 ^= x3; x14 = ((x14 << 8) | (x14 >>> 24)) & 0xFFFFFFFF;
      x9 = (x9 + x14) & 0xFFFFFFFF; x4 ^= x9; x4 = ((x4 << 7) | (x4 >>> 25)) & 0xFFFFFFFF;
    }

    _writeLe32(out64, 0, (x0 + s0) & 0xFFFFFFFF);
    _writeLe32(out64, 4, (x1 + s1) & 0xFFFFFFFF);
    _writeLe32(out64, 8, (x2 + s2) & 0xFFFFFFFF);
    _writeLe32(out64, 12, (x3 + s3) & 0xFFFFFFFF);
    _writeLe32(out64, 16, (x4 + k0) & 0xFFFFFFFF);
    _writeLe32(out64, 20, (x5 + k1) & 0xFFFFFFFF);
    _writeLe32(out64, 24, (x6 + k2) & 0xFFFFFFFF);
    _writeLe32(out64, 28, (x7 + k3) & 0xFFFFFFFF);
    _writeLe32(out64, 32, (x8 + k4) & 0xFFFFFFFF);
    _writeLe32(out64, 36, (x9 + k5) & 0xFFFFFFFF);
    _writeLe32(out64, 40, (x10 + k6) & 0xFFFFFFFF);
    _writeLe32(out64, 44, (x11 + k7) & 0xFFFFFFFF);
    _writeLe32(out64, 48, (x12 + s12) & 0xFFFFFFFF);
    _writeLe32(out64, 52, (x13 + n0) & 0xFFFFFFFF);
    _writeLe32(out64, 56, (x14 + n1) & 0xFFFFFFFF);
    _writeLe32(out64, 60, (x15 + n2) & 0xFFFFFFFF);
  }

  static void _chacha20XorWords(
    int k0,
    int k1,
    int k2,
    int k3,
    int k4,
    int k5,
    int k6,
    int k7,
    int initialCounter,
    int n0,
    int n1,
    int n2,
    Uint8List input,
    Uint8List output,
    int outOffset,
    Uint8List scratch64,
  ) {
    int counter = initialCounter;
    int offset = 0;
    final len = input.length;
    while (offset < len) {
      _chacha20BlockWords(k0, k1, k2, k3, k4, k5, k6, k7, counter++, n0, n1, n2, scratch64);
      final take = min(64, len - offset);
      final dstBase = outOffset + offset;
      for (int i = 0; i < take; i++) {
        output[dstBase + i] = input[offset + i] ^ scratch64[i];
      }
      offset += take;
    }
  }

  static void _poly1305AeadTagInto(
    Uint8List otk64,
    Uint8List aad,
    Uint8List ct,
    Uint8List outTag,
    int outOffset,
  ) {
    final t0 = _readLe32(otk64, 0);
    final t1 = _readLe32(otk64, 4);
    final t2 = _readLe32(otk64, 8);
    final t3 = _readLe32(otk64, 12);

    final r0 = t0 & 0x03ffffff;
    final r1 = ((t0 >>> 26) | ((t1 << 6) & 0xFFFFFFFF)) & 0x03ffff03;
    final r2 = ((t1 >>> 20) | ((t2 << 12) & 0xFFFFFFFF)) & 0x03ffc0ff;
    final r3 = ((t2 >>> 14) | ((t3 << 18) & 0xFFFFFFFF)) & 0x03f03fff;
    final r4 = (t3 >>> 8) & 0x000fffff;

    final s1 = r1 * 5;
    final s2 = r2 * 5;
    final s3 = r3 * 5;
    final s4 = r4 * 5;

    int h0 = 0, h1 = 0, h2 = 0, h3 = 0, h4 = 0;
    final pad = Uint8List(16);

    void processBlock(Uint8List blk, int off) {
      final b0 = blk[off] | (blk[off + 1] << 8) | (blk[off + 2] << 16) | (blk[off + 3] << 24);
      final b1 = blk[off + 4] | (blk[off + 5] << 8) | (blk[off + 6] << 16) | (blk[off + 7] << 24);
      final b2 = blk[off + 8] | (blk[off + 9] << 8) | (blk[off + 10] << 16) | (blk[off + 11] << 24);
      final b3 = blk[off + 12] | (blk[off + 13] << 8) | (blk[off + 14] << 16) | (blk[off + 15] << 24);

      h0 += b0 & 0x03ffffff;
      h1 += ((b0 >>> 26) | ((b1 << 6) & 0xFFFFFFFF)) & 0x03ffffff;
      h2 += ((b1 >>> 20) | ((b2 << 12) & 0xFFFFFFFF)) & 0x03ffffff;
      h3 += ((b2 >>> 14) | ((b3 << 18) & 0xFFFFFFFF)) & 0x03ffffff;
      h4 += (b3 >>> 8) | (1 << 24);

      final d0 = h0 * r0 + h1 * s4 + h2 * s3 + h3 * s2 + h4 * s1;
      int d1 = h0 * r1 + h1 * r0 + h2 * s4 + h3 * s3 + h4 * s2;
      int d2 = h0 * r2 + h1 * r1 + h2 * r0 + h3 * s4 + h4 * s3;
      int d3 = h0 * r3 + h1 * r2 + h2 * r1 + h3 * r0 + h4 * s4;
      int d4 = h0 * r4 + h1 * r3 + h2 * r2 + h3 * r1 + h4 * r0;

      int c = d0 >>> 26; h0 = d0 & 0x03ffffff;
      d1 += c; c = d1 >>> 26; h1 = d1 & 0x03ffffff;
      d2 += c; c = d2 >>> 26; h2 = d2 & 0x03ffffff;
      d3 += c; c = d3 >>> 26; h3 = d3 & 0x03ffffff;
      d4 += c; c = d4 >>> 26; h4 = d4 & 0x03ffffff;
      h0 += c * 5; c = h0 >>> 26; h0 &= 0x03ffffff;
      h1 += c;
    }

    void processPadded(Uint8List data) {
      final len = data.length;
      int pos = 0;
      while (pos + 16 <= len) {
        processBlock(data, pos);
        pos += 16;
      }
      final rem = len - pos;
      if (rem > 0) {
        pad.fillRange(0, 16, 0);
        pad.setRange(0, rem, data, pos);
        processBlock(pad, 0);
      }
    }

    if (aad.isNotEmpty) processPadded(aad);
    if (ct.isNotEmpty) processPadded(ct);

    _writeLe32(pad, 0, aad.length & 0xFFFFFFFF);
    _writeLe32(pad, 4, (aad.length ~/ 0x100000000) & 0xFFFFFFFF);
    _writeLe32(pad, 8, ct.length & 0xFFFFFFFF);
    _writeLe32(pad, 12, (ct.length ~/ 0x100000000) & 0xFFFFFFFF);
    processBlock(pad, 0);

    int c = h1 >>> 26; h1 &= 0x03ffffff;
    h2 += c; c = h2 >>> 26; h2 &= 0x03ffffff;
    h3 += c; c = h3 >>> 26; h3 &= 0x03ffffff;
    h4 += c; c = h4 >>> 26; h4 &= 0x03ffffff;
    h0 += c * 5; c = h0 >>> 26; h0 &= 0x03ffffff;
    h1 += c;

    int g0 = h0 + 5; c = g0 >>> 26; g0 &= 0x03ffffff;
    int g1 = h1 + c; c = g1 >>> 26; g1 &= 0x03ffffff;
    int g2 = h2 + c; c = g2 >>> 26; g2 &= 0x03ffffff;
    int g3 = h3 + c; c = g3 >>> 26; g3 &= 0x03ffffff;
    int g4 = h4 + c - (1 << 26);

    if (g4 >= 0) {
      h0 = g0; h1 = g1; h2 = g2; h3 = g3; h4 = g4;
    }

    int f0 = (h0 | (h1 << 26)) & 0xFFFFFFFF;
    int f1 = ((h1 >>> 6) | (h2 << 20)) & 0xFFFFFFFF;
    int f2 = ((h2 >>> 12) | (h3 << 14)) & 0xFFFFFFFF;
    int f3 = ((h3 >>> 18) | (h4 << 8)) & 0xFFFFFFFF;

    f0 += _readLe32(otk64, 16);
    f1 += _readLe32(otk64, 20) + (f0 >>> 32);
    f2 += _readLe32(otk64, 24) + (f1 >>> 32);
    f3 += _readLe32(otk64, 28) + (f2 >>> 32);

    _writeLe32(outTag, outOffset, f0 & 0xFFFFFFFF);
    _writeLe32(outTag, outOffset + 4, f1 & 0xFFFFFFFF);
    _writeLe32(outTag, outOffset + 8, f2 & 0xFFFFFFFF);
    _writeLe32(outTag, outOffset + 12, f3 & 0xFFFFFFFF);
  }

  static Uint8List encrypt(
    Uint8List key32,
    Uint8List nonce12,
    Uint8List plaintext, {
    Uint8List? aad,
  }) {
    if (key32.length != keySize || nonce12.length != nonceSize) {
      throw ArgumentError('Invalid ChaCha20-Poly1305 key or nonce size');
    }
    final k0 = _readLe32(key32, 0);
    final k1 = _readLe32(key32, 4);
    final k2 = _readLe32(key32, 8);
    final k3 = _readLe32(key32, 12);
    final k4 = _readLe32(key32, 16);
    final k5 = _readLe32(key32, 20);
    final k6 = _readLe32(key32, 24);
    final k7 = _readLe32(key32, 28);
    final n0 = _readLe32(nonce12, 0);
    final n1 = _readLe32(nonce12, 4);
    final n2 = _readLe32(nonce12, 8);

    final polyBlock = Uint8List(64);
    _chacha20BlockWords(k0, k1, k2, k3, k4, k5, k6, k7, 0, n0, n1, n2, polyBlock);

    final output = Uint8List(plaintext.length + tagSize);
    final scratch = Uint8List(64);
    _chacha20XorWords(k0, k1, k2, k3, k4, k5, k6, k7, 1, n0, n1, n2, plaintext, output, 0, scratch);
    final ctView = Uint8List.sublistView(output, 0, plaintext.length);
    _poly1305AeadTagInto(polyBlock, aad ?? _emptyBytes, ctView, output, plaintext.length);
    return output;
  }

  static Uint8List? tryDecrypt(
    Uint8List key32,
    Uint8List nonce12,
    Uint8List ciphertextWithTag, {
    Uint8List? aad,
  }) {
    if (key32.length != keySize || nonce12.length != nonceSize || ciphertextWithTag.length < tagSize) {
      return null;
    }
    final ctLen = ciphertextWithTag.length - tagSize;
    final ct = Uint8List.sublistView(ciphertextWithTag, 0, ctLen);

    final k0 = _readLe32(key32, 0);
    final k1 = _readLe32(key32, 4);
    final k2 = _readLe32(key32, 8);
    final k3 = _readLe32(key32, 12);
    final k4 = _readLe32(key32, 16);
    final k5 = _readLe32(key32, 20);
    final k6 = _readLe32(key32, 24);
    final k7 = _readLe32(key32, 28);
    final n0 = _readLe32(nonce12, 0);
    final n1 = _readLe32(nonce12, 4);
    final n2 = _readLe32(nonce12, 8);

    final scratch64 = Uint8List(64);
    _chacha20BlockWords(k0, k1, k2, k3, k4, k5, k6, k7, 0, n0, n1, n2, scratch64);
    final expectedTag = Uint8List(16);
    _poly1305AeadTagInto(scratch64, aad ?? _emptyBytes, ct, expectedTag, 0);

    int diff = 0;
    for (int i = 0; i < 16; i++) {
      diff |= expectedTag[i] ^ ciphertextWithTag[ctLen + i];
    }
    if (diff != 0) {
      return null;
    }

    final plain = Uint8List(ctLen);
    _chacha20XorWords(k0, k1, k2, k3, k4, k5, k6, k7, 1, n0, n1, n2, ct, plain, 0, scratch64);
    return plain;
  }

  // --- Mutual Auth & HKDF Session Key Derivation ---

  static String computeClientProof({
    required String pairToken,
    required String sessionId,
    required String deviceId,
    required String clientPubBase64,
    required String clientNonceBase64,
  }) {
    final transcript = 'client|$sessionId|$deviceId|$clientPubBase64|$clientNonceBase64';
    return base64Encode(hmacSha256(Uint8List.fromList(utf8.encode(pairToken)), Uint8List.fromList(utf8.encode(transcript))));
  }

  static String computeHostProof({
    required String pairToken,
    required String sessionId,
    required String hostId,
    required String hostPubBase64,
    required String hostNonceBase64,
    required String clientNonceBase64,
  }) {
    final transcript = 'host|$sessionId|$hostId|$hostPubBase64|$hostNonceBase64|$clientNonceBase64';
    return base64Encode(hmacSha256(Uint8List.fromList(utf8.encode(pairToken)), Uint8List.fromList(utf8.encode(transcript))));
  }

  static bool verifyProof(String expectedBase64, String providedBase64) {
    if (expectedBase64.isEmpty || providedBase64.isEmpty) return false;
    return constantTimeEquals(
      Uint8List.fromList(utf8.encode(expectedBase64)),
      Uint8List.fromList(utf8.encode(providedBase64)),
    );
  }

  static WanSessionKeys deriveSessionKeys({
    required Uint8List myPrivateKey,
    required Uint8List peerPublicKey,
    required String pairToken,
    required Uint8List hostNonce16,
    required Uint8List clientNonce16,
    required String sessionId,
  }) {
    final shared = x25519(myPrivateKey, peerPublicKey);
    if (isAllZero(shared)) {
      throw StateError('Invalid X25519 peer public key');
    }
    final tokenHash = sha256(Uint8List.fromList(utf8.encode(pairToken)));
    final ikm = Uint8List(64);
    ikm.setRange(0, 32, shared);
    ikm.setRange(32, 64, tokenHash);

    final salt = Uint8List(hostNonce16.length + clientNonce16.length);
    salt.setRange(0, hostNonce16.length, hostNonce16);
    salt.setRange(hostNonce16.length, salt.length, clientNonce16);

    final info = Uint8List.fromList(utf8.encode('DeskHub-WAN-v1|$sessionId'));
    final okm = hkdfSha256(ikm, salt, info, 100);
    final tag = ByteData.sublistView(okm, 96, 100).getUint32(0, Endian.big);

    return WanSessionKeys(
      hostToClientKey: Uint8List.fromList(okm.sublist(0, 32)),
      clientToHostKey: Uint8List.fromList(okm.sublist(32, 64)),
      punchKey: Uint8List.fromList(okm.sublist(64, 96)),
      sessionTag: tag,
    );
  }

  static Uint8List buildNonce12(int direction, int counter) {
    final nonce = Uint8List(12);
    nonce[0] = direction & 0xFF;
    final bd = ByteData.sublistView(nonce);
    bd.setUint32(4, (counter ~/ 0x100000000) & 0xFFFFFFFF, Endian.big);
    bd.setUint32(8, counter & 0xFFFFFFFF, Endian.big);
    return nonce;
  }
}
