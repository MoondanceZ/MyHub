using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Security.Cryptography;
using System.Text;

namespace DeskHub.Mobile;

/// <summary>
/// Cross-platform pure managed cryptography shared bit-for-bit with MobileHub (Dart):
/// - RFC 7748 X25519 ephemeral ECDH key exchange (forward secrecy)
/// - RFC 8439 ChaCha20-Poly1305 AEAD (zero OS CNG dependency, fast on Windows & Android)
/// - HKDF-SHA256 & HMAC-SHA256 mutual authentication bound to LAN-issued pairToken
/// </summary>
internal static class WanCrypto
{
    public const int KeySize = 32;
    public const int NonceSize = 12;
    public const int TagSize = 16;

    // 2^255 - 19
    static readonly BigInteger P = (BigInteger.One << 255) - 19;
    static readonly BigInteger A24 = 121665;
    static readonly byte[] BasePoint = CreateBasePoint();

    static byte[] CreateBasePoint()
    {
        var b = new byte[32];
        b[0] = 9;
        return b;
    }

    public static (byte[] PrivateKey, byte[] PublicKey) GenerateX25519KeyPair()
    {
        var priv = RandomNumberGenerator.GetBytes(32);
        ClampScalar(priv);
        var pub = X25519(priv, BasePoint);
        return (priv, pub);
    }

    public static byte[] X25519PublicFromPrivate(ReadOnlySpan<byte> privateKey) => X25519(privateKey, BasePoint);

    public static byte[] X25519(ReadOnlySpan<byte> scalarBytes, ReadOnlySpan<byte> uBytes)
    {
        if (scalarBytes.Length != 32 || uBytes.Length != 32)
            throw new ArgumentException("X25519 inputs must be 32 bytes");

        byte[] k = scalarBytes.ToArray();
        ClampScalar(k);

        byte[] uCopy = uBytes.ToArray();
        uCopy[31] &= 0x7F; // RFC 7748 Section 5: clear MSB of u-coordinate
        BigInteger u = DecodeLittleEndian(uCopy) % P;
        BigInteger scalar = DecodeLittleEndian(k);

        BigInteger x1 = u;
        BigInteger x2 = BigInteger.One;
        BigInteger z2 = BigInteger.Zero;
        BigInteger x3 = u;
        BigInteger z3 = BigInteger.One;
        int swap = 0;

        for (int t = 254; t >= 0; t--)
        {
            int kt = (int)((scalar >> t) & BigInteger.One);
            swap ^= kt;
            if (swap != 0)
            {
                (x2, x3) = (x3, x2);
                (z2, z3) = (z3, z2);
            }
            swap = kt;

            BigInteger a = Mod(x2 + z2);
            BigInteger aa = Mod(a * a);
            BigInteger b = Mod(x2 - z2);
            BigInteger bb = Mod(b * b);
            BigInteger e = Mod(aa - bb);
            BigInteger c = Mod(x3 + z3);
            BigInteger d = Mod(x3 - z3);
            BigInteger da = Mod(d * a);
            BigInteger cb = Mod(c * b);
            BigInteger daPlusCb = Mod(da + cb);
            BigInteger daMinusCb = Mod(da - cb);

            x3 = Mod(daPlusCb * daPlusCb);
            z3 = Mod(x1 * Mod(daMinusCb * daMinusCb));
            x2 = Mod(aa * bb);
            z2 = Mod(e * Mod(aa + Mod(A24 * e)));
        }

        if (swap != 0)
        {
            (x2, x3) = (x3, x2);
            (z2, z3) = (z3, z2);
        }

        BigInteger zInv = BigInteger.ModPow(z2, P - 2, P);
        BigInteger res = Mod(x2 * zInv);
        return EncodeLittleEndian(res);
    }

    static void ClampScalar(byte[] k)
    {
        k[0] &= 248;
        k[31] &= 127;
        k[31] |= 64;
    }

    static BigInteger Mod(BigInteger v)
    {
        BigInteger r = v % P;
        return r.Sign < 0 ? r + P : r;
    }

    static BigInteger DecodeLittleEndian(byte[] bytes) => new(bytes, isUnsigned: true, isBigEndian: false);

    static byte[] EncodeLittleEndian(BigInteger value)
    {
        var raw = value.ToByteArray(isUnsigned: true, isBigEndian: false);
        var outBytes = new byte[32];
        int copyLen = Math.Min(32, raw.Length);
        Buffer.BlockCopy(raw, 0, outBytes, 0, copyLen);
        return outBytes;
    }

    public static bool IsAllZero(ReadOnlySpan<byte> data)
    {
        byte acc = 0;
        for (int i = 0; i < data.Length; i++) acc |= data[i];
        return acc == 0;
    }

    // --- RFC 8439 ChaCha20 (register-only rounds + Vector128/ulong XOR) ---

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static void QuarterRound(ref uint a, ref uint b, ref uint c, ref uint d)
    {
        a += b; d ^= a; d = BitOperations.RotateLeft(d, 16);
        c += d; b ^= c; b = BitOperations.RotateLeft(b, 12);
        a += b; d ^= a; d = BitOperations.RotateLeft(d, 8);
        c += d; b ^= c; b = BitOperations.RotateLeft(b, 7);
    }

    static void ChaCha20Block(
        uint k0, uint k1, uint k2, uint k3, uint k4, uint k5, uint k6, uint k7,
        uint counter, uint n0, uint n1, uint n2,
        Span<byte> output)
    {
        const uint c0 = 0x61707865u, c1 = 0x3320646eu, c2 = 0x79622d32u, c3 = 0x6b206574u;
        uint x0 = c0, x1 = c1, x2 = c2, x3 = c3;
        uint x4 = k0, x5 = k1, x6 = k2, x7 = k3;
        uint x8 = k4, x9 = k5, x10 = k6, x11 = k7;
        uint x12 = counter, x13 = n0, x14 = n1, x15 = n2;

        for (int i = 0; i < 10; i++)
        {
            QuarterRound(ref x0, ref x4, ref x8, ref x12);
            QuarterRound(ref x1, ref x5, ref x9, ref x13);
            QuarterRound(ref x2, ref x6, ref x10, ref x14);
            QuarterRound(ref x3, ref x7, ref x11, ref x15);
            QuarterRound(ref x0, ref x5, ref x10, ref x15);
            QuarterRound(ref x1, ref x6, ref x11, ref x12);
            QuarterRound(ref x2, ref x7, ref x8, ref x13);
            QuarterRound(ref x3, ref x4, ref x9, ref x14);
        }

        BinaryPrimitives.WriteUInt32LittleEndian(output.Slice(0, 4), x0 + c0);
        BinaryPrimitives.WriteUInt32LittleEndian(output.Slice(4, 4), x1 + c1);
        BinaryPrimitives.WriteUInt32LittleEndian(output.Slice(8, 4), x2 + c2);
        BinaryPrimitives.WriteUInt32LittleEndian(output.Slice(12, 4), x3 + c3);
        BinaryPrimitives.WriteUInt32LittleEndian(output.Slice(16, 4), x4 + k0);
        BinaryPrimitives.WriteUInt32LittleEndian(output.Slice(20, 4), x5 + k1);
        BinaryPrimitives.WriteUInt32LittleEndian(output.Slice(24, 4), x6 + k2);
        BinaryPrimitives.WriteUInt32LittleEndian(output.Slice(28, 4), x7 + k3);
        BinaryPrimitives.WriteUInt32LittleEndian(output.Slice(32, 4), x8 + k4);
        BinaryPrimitives.WriteUInt32LittleEndian(output.Slice(36, 4), x9 + k5);
        BinaryPrimitives.WriteUInt32LittleEndian(output.Slice(40, 4), x10 + k6);
        BinaryPrimitives.WriteUInt32LittleEndian(output.Slice(44, 4), x11 + k7);
        BinaryPrimitives.WriteUInt32LittleEndian(output.Slice(48, 4), x12 + counter);
        BinaryPrimitives.WriteUInt32LittleEndian(output.Slice(52, 4), x13 + n0);
        BinaryPrimitives.WriteUInt32LittleEndian(output.Slice(56, 4), x14 + n1);
        BinaryPrimitives.WriteUInt32LittleEndian(output.Slice(60, 4), x15 + n2);
    }

    static void ChaCha20Block(ReadOnlySpan<byte> key, uint counter, ReadOnlySpan<byte> nonce, Span<byte> output)
    {
        ChaCha20Block(
            BinaryPrimitives.ReadUInt32LittleEndian(key.Slice(0, 4)),
            BinaryPrimitives.ReadUInt32LittleEndian(key.Slice(4, 4)),
            BinaryPrimitives.ReadUInt32LittleEndian(key.Slice(8, 4)),
            BinaryPrimitives.ReadUInt32LittleEndian(key.Slice(12, 4)),
            BinaryPrimitives.ReadUInt32LittleEndian(key.Slice(16, 4)),
            BinaryPrimitives.ReadUInt32LittleEndian(key.Slice(20, 4)),
            BinaryPrimitives.ReadUInt32LittleEndian(key.Slice(24, 4)),
            BinaryPrimitives.ReadUInt32LittleEndian(key.Slice(28, 4)),
            counter,
            BinaryPrimitives.ReadUInt32LittleEndian(nonce.Slice(0, 4)),
            BinaryPrimitives.ReadUInt32LittleEndian(nonce.Slice(4, 4)),
            BinaryPrimitives.ReadUInt32LittleEndian(nonce.Slice(8, 4)),
            output);
    }

    static void ChaCha20Xor(ReadOnlySpan<byte> key, uint initialCounter, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> input, Span<byte> output)
    {
        if (input.IsEmpty) return;
        uint k0 = BinaryPrimitives.ReadUInt32LittleEndian(key.Slice(0, 4));
        uint k1 = BinaryPrimitives.ReadUInt32LittleEndian(key.Slice(4, 4));
        uint k2 = BinaryPrimitives.ReadUInt32LittleEndian(key.Slice(8, 4));
        uint k3 = BinaryPrimitives.ReadUInt32LittleEndian(key.Slice(12, 4));
        uint k4 = BinaryPrimitives.ReadUInt32LittleEndian(key.Slice(16, 4));
        uint k5 = BinaryPrimitives.ReadUInt32LittleEndian(key.Slice(20, 4));
        uint k6 = BinaryPrimitives.ReadUInt32LittleEndian(key.Slice(24, 4));
        uint k7 = BinaryPrimitives.ReadUInt32LittleEndian(key.Slice(28, 4));
        uint n0 = BinaryPrimitives.ReadUInt32LittleEndian(nonce.Slice(0, 4));
        uint n1 = BinaryPrimitives.ReadUInt32LittleEndian(nonce.Slice(4, 4));
        uint n2 = BinaryPrimitives.ReadUInt32LittleEndian(nonce.Slice(8, 4));

        Span<byte> block = stackalloc byte[64];
        uint counter = initialCounter;
        int offset = 0;
        int len = input.Length;
        ref byte inRef = ref MemoryMarshal.GetReference(input);
        ref byte outRef = ref MemoryMarshal.GetReference(output);
        ref byte blkRef = ref MemoryMarshal.GetReference(block);

        while (offset + 64 <= len)
        {
            ChaCha20Block(k0, k1, k2, k3, k4, k5, k6, k7, counter++, n0, n1, n2, block);
            if (Vector128.IsHardwareAccelerated)
            {
                for (int i = 0; i < 64; i += 16)
                {
                    var vIn = Vector128.LoadUnsafe(ref inRef, (nuint)(offset + i));
                    var vBlk = Vector128.LoadUnsafe(ref blkRef, (nuint)i);
                    Vector128.StoreUnsafe(vIn ^ vBlk, ref outRef, (nuint)(offset + i));
                }
            }
            else
            {
                for (int i = 0; i < 64; i += 8)
                {
                    ulong a = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref inRef, offset + i));
                    ulong b = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref blkRef, i));
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref outRef, offset + i), a ^ b);
                }
            }
            offset += 64;
        }

        if (offset < len)
        {
            ChaCha20Block(k0, k1, k2, k3, k4, k5, k6, k7, counter, n0, n1, n2, block);
            int rem = len - offset;
            int i = 0;
            while (i + 8 <= rem)
            {
                ulong a = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref inRef, offset + i));
                ulong b = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref blkRef, i));
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref outRef, offset + i), a ^ b);
                i += 8;
            }
            for (; i < rem; i++)
                Unsafe.Add(ref outRef, offset + i) = (byte)(Unsafe.Add(ref inRef, offset + i) ^ Unsafe.Add(ref blkRef, i));
        }
    }

    // --- RFC 8439 Poly1305 (5x26-bit limb constant-time implementation) ---

    static void Poly1305AeadTag(
        ReadOnlySpan<byte> oneTimeKey32,
        ReadOnlySpan<byte> aad,
        ReadOnlySpan<byte> ciphertext,
        Span<byte> tagOut16)
    {
        // Load r (clamped) in 5x26-bit limbs
        uint t0 = BinaryPrimitives.ReadUInt32LittleEndian(oneTimeKey32.Slice(0, 4));
        uint t1 = BinaryPrimitives.ReadUInt32LittleEndian(oneTimeKey32.Slice(4, 4));
        uint t2 = BinaryPrimitives.ReadUInt32LittleEndian(oneTimeKey32.Slice(8, 4));
        uint t3 = BinaryPrimitives.ReadUInt32LittleEndian(oneTimeKey32.Slice(12, 4));

        ulong r0 = t0 & 0x03ffffffu;
        ulong r1 = ((t0 >> 26) | (t1 << 6)) & 0x03ffff03u;
        ulong r2 = ((t1 >> 20) | (t2 << 12)) & 0x03ffc0ffu;
        ulong r3 = ((t2 >> 14) | (t3 << 18)) & 0x03f03fffu;
        ulong r4 = (t3 >> 8) & 0x000fffffu;

        ulong s1 = r1 * 5;
        ulong s2 = r2 * 5;
        ulong s3 = r3 * 5;
        ulong s4 = r4 * 5;

        ulong h0 = 0, h1 = 0, h2 = 0, h3 = 0, h4 = 0;

        void ProcessBlock(ReadOnlySpan<byte> blk)
        {
            uint b0 = BinaryPrimitives.ReadUInt32LittleEndian(blk.Slice(0, 4));
            uint b1 = BinaryPrimitives.ReadUInt32LittleEndian(blk.Slice(4, 4));
            uint b2 = BinaryPrimitives.ReadUInt32LittleEndian(blk.Slice(8, 4));
            uint b3 = BinaryPrimitives.ReadUInt32LittleEndian(blk.Slice(12, 4));

            h0 += b0 & 0x03ffffffu;
            h1 += ((b0 >> 26) | (b1 << 6)) & 0x03ffffffu;
            h2 += ((b1 >> 20) | (b2 << 12)) & 0x03ffffffu;
            h3 += ((b2 >> 14) | (b3 << 18)) & 0x03ffffffu;
            h4 += (b3 >> 8) | (1UL << 24);

            ulong d0 = h0 * r0 + h1 * s4 + h2 * s3 + h3 * s2 + h4 * s1;
            ulong d1 = h0 * r1 + h1 * r0 + h2 * s4 + h3 * s3 + h4 * s2;
            ulong d2 = h0 * r2 + h1 * r1 + h2 * r0 + h3 * s4 + h4 * s3;
            ulong d3 = h0 * r3 + h1 * r2 + h2 * r1 + h3 * r0 + h4 * s4;
            ulong d4 = h0 * r4 + h1 * r3 + h2 * r2 + h3 * r1 + h4 * r0;

            ulong c = d0 >> 26; h0 = d0 & 0x03ffffffu;
            d1 += c; c = d1 >> 26; h1 = d1 & 0x03ffffffu;
            d2 += c; c = d2 >> 26; h2 = d2 & 0x03ffffffu;
            d3 += c; c = d3 >> 26; h3 = d3 & 0x03ffffffu;
            d4 += c; c = d4 >> 26; h4 = d4 & 0x03ffffffu;
            h0 += c * 5; c = h0 >> 26; h0 &= 0x03ffffffu;
            h1 += c;
        }

        void ProcessPadded(ReadOnlySpan<byte> data)
        {
            int pos = 0;
            while (pos + 16 <= data.Length)
            {
                ProcessBlock(data.Slice(pos, 16));
                pos += 16;
            }
            int rem = data.Length - pos;
            if (rem > 0)
            {
                Span<byte> pad = stackalloc byte[16];
                data.Slice(pos, rem).CopyTo(pad);
                ProcessBlock(pad);
            }
        }

        ProcessPadded(aad);
        ProcessPadded(ciphertext);

        Span<byte> lenBlock = stackalloc byte[16];
        BinaryPrimitives.WriteUInt64LittleEndian(lenBlock.Slice(0, 8), (ulong)aad.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(lenBlock.Slice(8, 8), (ulong)ciphertext.Length);
        ProcessBlock(lenBlock);

        // Final carry propagation
        ulong carry = h1 >> 26; h1 &= 0x03ffffffu;
        h2 += carry; carry = h2 >> 26; h2 &= 0x03ffffffu;
        h3 += carry; carry = h3 >> 26; h3 &= 0x03ffffffu;
        h4 += carry; carry = h4 >> 26; h4 &= 0x03ffffffu;
        h0 += carry * 5; carry = h0 >> 26; h0 &= 0x03ffffffu;
        h1 += carry;

        // Compute h + (-p) = h + 5 - 2^130
        ulong g0 = h0 + 5; carry = g0 >> 26; g0 &= 0x03ffffffu;
        ulong g1 = h1 + carry; carry = g1 >> 26; g1 &= 0x03ffffffu;
        ulong g2 = h2 + carry; carry = g2 >> 26; g2 &= 0x03ffffffu;
        ulong g3 = h3 + carry; carry = g3 >> 26; g3 &= 0x03ffffffu;
        ulong g4 = h4 + carry - (1UL << 26);

        ulong mask = (g4 >> 63) - 1UL; // 0xFFFF... if h >= p else 0
        g0 &= mask; g1 &= mask; g2 &= mask; g3 &= mask; g4 &= mask;
        mask = ~mask;
        h0 = (h0 & mask) | g0;
        h1 = (h1 & mask) | g1;
        h2 = (h2 & mask) | g2;
        h3 = (h3 & mask) | g3;
        h4 = (h4 & mask) | g4;

        // Reassemble 128-bit result and add s (bytes 16..31)
        ulong f0 = (h0 | (h1 << 26)) & 0xffffffffu;
        ulong f1 = ((h1 >> 6) | (h2 << 20)) & 0xffffffffu;
        ulong f2 = ((h2 >> 12) | (h3 << 14)) & 0xffffffffu;
        ulong f3 = ((h3 >> 18) | (h4 << 8)) & 0xffffffffu;

        f0 += BinaryPrimitives.ReadUInt32LittleEndian(oneTimeKey32.Slice(16, 4));
        f1 += BinaryPrimitives.ReadUInt32LittleEndian(oneTimeKey32.Slice(20, 4)) + (f0 >> 32);
        f2 += BinaryPrimitives.ReadUInt32LittleEndian(oneTimeKey32.Slice(24, 4)) + (f1 >> 32);
        f3 += BinaryPrimitives.ReadUInt32LittleEndian(oneTimeKey32.Slice(28, 4)) + (f2 >> 32);

        BinaryPrimitives.WriteUInt32LittleEndian(tagOut16.Slice(0, 4), (uint)f0);
        BinaryPrimitives.WriteUInt32LittleEndian(tagOut16.Slice(4, 4), (uint)f1);
        BinaryPrimitives.WriteUInt32LittleEndian(tagOut16.Slice(8, 4), (uint)f2);
        BinaryPrimitives.WriteUInt32LittleEndian(tagOut16.Slice(12, 4), (uint)f3);
    }

    public static void EncryptInto(
        ReadOnlySpan<byte> key32,
        ReadOnlySpan<byte> nonce12,
        ReadOnlySpan<byte> plaintext,
        ReadOnlySpan<byte> aad,
        Span<byte> destWithTag)
    {
        if (key32.Length != KeySize || nonce12.Length != NonceSize || destWithTag.Length < plaintext.Length + TagSize)
            throw new ArgumentException("Invalid ChaCha20-Poly1305 buffer or parameter size");

        Span<byte> polyBlock = stackalloc byte[64];
        ChaCha20Block(key32, 0, nonce12, polyBlock);

        var ctOut = destWithTag[..plaintext.Length];
        ChaCha20Xor(key32, 1, nonce12, plaintext, ctOut);
        Poly1305AeadTag(polyBlock[..32], aad, ctOut, destWithTag.Slice(plaintext.Length, TagSize));
    }

    public static byte[] Encrypt(
        ReadOnlySpan<byte> key32,
        ReadOnlySpan<byte> nonce12,
        ReadOnlySpan<byte> plaintext,
        ReadOnlySpan<byte> aad = default)
    {
        var output = new byte[plaintext.Length + TagSize];
        EncryptInto(key32, nonce12, plaintext, aad, output);
        return output;
    }

    public static bool TryDecryptInto(
        ReadOnlySpan<byte> key32,
        ReadOnlySpan<byte> nonce12,
        ReadOnlySpan<byte> ciphertextWithTag,
        ReadOnlySpan<byte> aad,
        Span<byte> plaintextDest,
        out int plaintextLength)
    {
        plaintextLength = 0;
        if (key32.Length != KeySize || nonce12.Length != NonceSize || ciphertextWithTag.Length < TagSize)
            return false;

        int ctLen = ciphertextWithTag.Length - TagSize;
        if (plaintextDest.Length < ctLen) return false;
        var ct = ciphertextWithTag[..ctLen];
        var providedTag = ciphertextWithTag.Slice(ctLen, TagSize);

        Span<byte> polyBlock = stackalloc byte[64];
        ChaCha20Block(key32, 0, nonce12, polyBlock);

        Span<byte> expectedTag = stackalloc byte[TagSize];
        Poly1305AeadTag(polyBlock[..32], aad, ct, expectedTag);

        if (!CryptographicOperations.FixedTimeEquals(expectedTag, providedTag))
            return false;

        ChaCha20Xor(key32, 1, nonce12, ct, plaintextDest[..ctLen]);
        plaintextLength = ctLen;
        return true;
    }

    public static bool TryDecrypt(
        ReadOnlySpan<byte> key32,
        ReadOnlySpan<byte> nonce12,
        ReadOnlySpan<byte> ciphertextWithTag,
        ReadOnlySpan<byte> aad,
        out byte[] plaintext)
    {
        plaintext = [];
        if (key32.Length != KeySize || nonce12.Length != NonceSize || ciphertextWithTag.Length < TagSize)
            return false;

        int ctLen = ciphertextWithTag.Length - TagSize;
        var buf = new byte[ctLen];
        if (!TryDecryptInto(key32, nonce12, ciphertextWithTag, aad, buf, out _))
            return false;
        plaintext = buf;
        return true;
    }

    // --- Mutual Auth & HKDF-SHA256 Session Key Derivation ---

    public static string ComputeClientProof(
        string pairToken,
        string sessionId,
        string deviceId,
        string clientPubBase64,
        string clientNonceBase64)
    {
        string transcript = $"client|{sessionId}|{deviceId}|{clientPubBase64}|{clientNonceBase64}";
        return Convert.ToBase64String(HMACSHA256.HashData(Encoding.UTF8.GetBytes(pairToken), Encoding.UTF8.GetBytes(transcript)));
    }

    public static string ComputeHostProof(
        string pairToken,
        string sessionId,
        string hostId,
        string hostPubBase64,
        string hostNonceBase64,
        string clientNonceBase64)
    {
        string transcript = $"host|{sessionId}|{hostId}|{hostPubBase64}|{hostNonceBase64}|{clientNonceBase64}";
        return Convert.ToBase64String(HMACSHA256.HashData(Encoding.UTF8.GetBytes(pairToken), Encoding.UTF8.GetBytes(transcript)));
    }

    public static bool VerifyProof(string expectedBase64, string providedBase64)
    {
        if (string.IsNullOrWhiteSpace(expectedBase64) || string.IsNullOrWhiteSpace(providedBase64))
            return false;
        var a = Encoding.UTF8.GetBytes(expectedBase64);
        var b = Encoding.UTF8.GetBytes(providedBase64);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    public static WanSessionKeys DeriveSessionKeys(
        ReadOnlySpan<byte> myPrivateKey,
        ReadOnlySpan<byte> peerPublicKey,
        string pairToken,
        ReadOnlySpan<byte> hostNonce16,
        ReadOnlySpan<byte> clientNonce16,
        string sessionId)
    {
        var shared = X25519(myPrivateKey, peerPublicKey);
        if (IsAllZero(shared))
            throw new CryptographicException("Invalid X25519 peer public key");

        var tokenHash = SHA256.HashData(Encoding.UTF8.GetBytes(pairToken));
        var ikm = new byte[64];
        Buffer.BlockCopy(shared, 0, ikm, 0, 32);
        Buffer.BlockCopy(tokenHash, 0, ikm, 32, 32);

        var salt = new byte[hostNonce16.Length + clientNonce16.Length];
        hostNonce16.CopyTo(salt);
        clientNonce16.CopyTo(salt.AsSpan(hostNonce16.Length));

        var info = Encoding.UTF8.GetBytes($"DeskHub-WAN-v1|{sessionId}");
        var okm = HkdfSha256(ikm, salt, info, 100);

        return new WanSessionKeys(
            HostToClientKey: okm[0..32],
            ClientToHostKey: okm[32..64],
            PunchKey: okm[64..96],
            SessionTag: BinaryPrimitives.ReadUInt32BigEndian(okm.AsSpan(96, 4)));
    }

    public static byte[] HkdfSha256(ReadOnlySpan<byte> ikm, ReadOnlySpan<byte> salt, ReadOnlySpan<byte> info, int length)
    {
        var prk = HMACSHA256.HashData(salt.Length == 0 ? new byte[32] : salt, ikm);
        var okm = new byte[length];
        byte[] t = [];
        int offset = 0;
        byte counter = 1;
        while (offset < length)
        {
            var input = new byte[t.Length + info.Length + 1];
            Buffer.BlockCopy(t, 0, input, 0, t.Length);
            info.CopyTo(input.AsSpan(t.Length));
            input[^1] = counter++;
            t = HMACSHA256.HashData(prk, input);
            int take = Math.Min(t.Length, length - offset);
            Buffer.BlockCopy(t, 0, okm, offset, take);
            offset += take;
        }
        return okm;
    }

    public static void BuildNonce12(byte direction, ulong counter, Span<byte> nonce12)
    {
        nonce12[0] = direction;
        nonce12[1] = 0;
        nonce12[2] = 0;
        nonce12[3] = 0;
        BinaryPrimitives.WriteUInt64BigEndian(nonce12.Slice(4, 8), counter);
    }
}

internal sealed record WanSessionKeys(
    byte[] HostToClientKey,
    byte[] ClientToHostKey,
    byte[] PunchKey,
    uint SessionTag);
