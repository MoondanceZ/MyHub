using System.Buffers.Binary;

namespace CloudHub.Audio;

public static class PcmAudio
{
    public static byte[] BuildWav16Mono(ReadOnlySpan<byte> pcm, int sampleRate)
    {
        var wav = new byte[44 + pcm.Length];
        "RIFF"u8.CopyTo(wav);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(4), 36 + pcm.Length);
        "WAVEfmt "u8.CopyTo(wav.AsSpan(8));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(16), 16);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(20), 1);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(22), 1);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(24), sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(28), sampleRate * 2);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(32), 2);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(34), 16);
        "data"u8.CopyTo(wav.AsSpan(36));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(40), pcm.Length);
        pcm.CopyTo(wav.AsSpan(44));
        return wav;
    }

    public static double ComputeRms(ReadOnlySpan<byte> pcm16)
    {
        int samples = pcm16.Length / 2;
        if (samples == 0) return 0;
        double sum = 0;
        for (int i = 0; i < samples; i++)
        {
            short s = BinaryPrimitives.ReadInt16LittleEndian(pcm16.Slice(i * 2, 2));
            sum += (double)s * s;
        }
        return Math.Sqrt(sum / samples);
    }

    /// <summary>
    /// Stateful 24 kHz -> 16 kHz (3:2) linear resampler for streaming mono PCM16 without chunk-edge clicks.
    /// </summary>
    public sealed class Resampler24kTo16k
    {
        private short _prev;
        private bool _hasPrev;
        private int _phase; // 0, 1, 2 repeating every 3 input samples -> emits 2 output samples

        public byte[] Process(ReadOnlySpan<byte> pcm24k)
        {
            int inSamples = pcm24k.Length / 2;
            if (inSamples == 0) return [];
            var output = new List<short>((inSamples * 2) / 3 + 2);
            for (int i = 0; i < inSamples; i++)
            {
                short cur = BinaryPrimitives.ReadInt16LittleEndian(pcm24k.Slice(i * 2, 2));
                if (_phase == 0)
                {
                    output.Add(cur);
                }
                else if (_phase == 2)
                {
                    // Sample at t = 1.5 between previous (t=1) and current (t=2)
                    int avg = (_hasPrev ? _prev : cur) + cur;
                    output.Add((short)(avg >> 1));
                }
                _prev = cur;
                _hasPrev = true;
                _phase = (_phase + 1) % 3;
            }
            var bytes = new byte[output.Count * 2];
            for (int i = 0; i < output.Count; i++)
                BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i * 2, 2), output[i]);
            return bytes;
        }
    }
}

/// <summary>
/// Compact 4:1 IMA-ADPCM codec (4-byte block header: int16 predictor + byte index + byte reserved).
/// 16 kHz mono PCM16 (32 KB/s) compresses to ~8 KB/s with negligible CPU and ~30 lines on ESP32.
/// </summary>
public static class ImaAdpcm
{
    private static readonly int[] IndexTable = [-1, -1, -1, -1, 2, 4, 6, 8, -1, -1, -1, -1, 2, 4, 6, 8];
    private static readonly int[] StepTable =
    [
        7, 8, 9, 10, 11, 12, 13, 14, 16, 17, 19, 21, 23, 25, 28, 31,
        34, 37, 41, 45, 50, 55, 60, 66, 73, 80, 88, 97, 107, 118, 130, 143,
        157, 173, 190, 209, 230, 253, 279, 307, 337, 371, 408, 449, 494, 544, 598, 658,
        724, 796, 876, 963, 1060, 1166, 1282, 1411, 1552, 1707, 1878, 2066, 2272, 2499, 2749, 3024,
        3327, 3660, 4026, 4428, 4871, 5358, 5894, 6484, 7132, 7845, 8630, 9493, 10442, 11487, 12635, 13899,
        15289, 16818, 18500, 20350, 22385, 24623, 27086, 29794, 32767
    ];

    public static byte[] EncodeBlock(ReadOnlySpan<byte> pcm16)
    {
        int samples = pcm16.Length / 2;
        if (samples == 0) return [];
        int predictor = BinaryPrimitives.ReadInt16LittleEndian(pcm16[..2]);
        int index = 0;
        if (samples >= 2)
        {
            int initDiff = Math.Abs(BinaryPrimitives.ReadInt16LittleEndian(pcm16.Slice(2, 2)) - predictor);
            while (index < 88 && StepTable[index] < initDiff / 2) index++;
        }
        int nibbleCount = samples - 1;
        var outBuf = new byte[4 + (nibbleCount + 1) / 2];
        BinaryPrimitives.WriteInt16LittleEndian(outBuf.AsSpan(0, 2), (short)predictor);
        outBuf[2] = (byte)index;
        outBuf[3] = (byte)(nibbleCount % 2); // 1 if last byte has only low nibble

        for (int i = 1; i < samples; i++)
        {
            int sample = BinaryPrimitives.ReadInt16LittleEndian(pcm16.Slice(i * 2, 2));
            int step = StepTable[index];
            int diff = sample - predictor;
            int code = 0;
            if (diff < 0) { code = 8; diff = -diff; }
            int vpdiff = step >> 3;
            if (diff >= step) { code |= 4; diff -= step; vpdiff += step; }
            step >>= 1;
            if (diff >= step) { code |= 2; diff -= step; vpdiff += step; }
            step >>= 1;
            if (diff >= step) { code |= 1; vpdiff += step; }
            predictor += (code & 8) != 0 ? -vpdiff : vpdiff;
            predictor = Math.Clamp(predictor, short.MinValue, short.MaxValue);
            index = Math.Clamp(index + IndexTable[code], 0, 88);

            int pos = i - 1;
            if ((pos & 1) == 0) outBuf[4 + (pos >> 1)] = (byte)(code & 0x0F);
            else outBuf[4 + (pos >> 1)] |= (byte)((code & 0x0F) << 4);
        }
        return outBuf;
    }

    public static byte[] DecodeBlock(ReadOnlySpan<byte> adpcm)
    {
        if (adpcm.Length < 4) return [];
        int predictor = BinaryPrimitives.ReadInt16LittleEndian(adpcm[..2]);
        int index = Math.Clamp((int)adpcm[2], 0, 88);
        bool oddTrailing = adpcm[3] == 1;
        int payloadBytes = adpcm.Length - 4;
        int nibbles = payloadBytes * 2 - (oddTrailing && payloadBytes > 0 ? 1 : 0);
        var pcm = new byte[(1 + nibbles) * 2];
        BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(0, 2), (short)predictor);

        for (int n = 0; n < nibbles; n++)
        {
            byte b = adpcm[4 + (n >> 1)];
            int code = (n & 1) == 0 ? (b & 0x0F) : ((b >> 4) & 0x0F);
            int step = StepTable[index];
            int vpdiff = step >> 3;
            if ((code & 4) != 0) vpdiff += step;
            if ((code & 2) != 0) vpdiff += step >> 1;
            if ((code & 1) != 0) vpdiff += step >> 2;
            predictor += (code & 8) != 0 ? -vpdiff : vpdiff;
            predictor = Math.Clamp(predictor, short.MinValue, short.MaxValue);
            index = Math.Clamp(index + IndexTable[code], 0, 88);
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan((1 + n) * 2, 2), (short)predictor);
        }
        return pcm;
    }
}
