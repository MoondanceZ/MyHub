using System.Buffers.Binary;
using CloudHub.Audio;
using Xunit;

namespace CloudHub.Tests;

public sealed class AudioTests
{
    [Fact]
    public void BuildWav16Mono_WritesValidRiffHeader()
    {
        var pcm = new byte[320];
        var wav = PcmAudio.BuildWav16Mono(pcm, 16000);
        Assert.Equal(364, wav.Length);
        Assert.Equal("RIFF", System.Text.Encoding.ASCII.GetString(wav, 0, 4));
        Assert.Equal("WAVE", System.Text.Encoding.ASCII.GetString(wav, 8, 4));
        Assert.Equal(16000, BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(24)));
        Assert.Equal(320, BinaryPrimitives.ReadInt32LittleEndian(wav.AsSpan(40)));
    }

    [Fact]
    public void Resampler24kTo16k_ProducesExactTwoThirdsSamplesAcrossChunks()
    {
        var resampler = new PcmAudio.Resampler24kTo16k();
        var chunk1 = new byte[300 * 2]; // 300 samples -> 200 samples
        var chunk2 = new byte[150 * 2]; // 150 samples -> 100 samples
        for (int i = 0; i < 300; i++)
            BinaryPrimitives.WriteInt16LittleEndian(chunk1.AsSpan(i * 2), (short)(Math.Sin(i * 0.1) * 12000));
        for (int i = 0; i < 150; i++)
            BinaryPrimitives.WriteInt16LittleEndian(chunk2.AsSpan(i * 2), (short)(Math.Sin((300 + i) * 0.1) * 12000));

        var out1 = resampler.Process(chunk1);
        var out2 = resampler.Process(chunk2);
        Assert.Equal(200 * 2, out1.Length);
        Assert.Equal(100 * 2, out2.Length);
    }

    [Fact]
    public void ImaAdpcm_RoundTripsSineWaveAtFourToOneRatio()
    {
        const int samples = 320; // 20 ms at 16 kHz
        var pcm = new byte[samples * 2];
        for (int i = 0; i < samples; i++)
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2), (short)(Math.Sin(i * 2 * Math.PI * 440 / 16000) * 16000));

        var encoded = ImaAdpcm.EncodeBlock(pcm);
        Assert.True(encoded.Length < pcm.Length / 3); // ~164 bytes vs 640 bytes

        var decoded = ImaAdpcm.DecodeBlock(encoded);
        Assert.Equal(pcm.Length, decoded.Length);

        double errSq = 0, sigSq = 0;
        for (int i = 0; i < samples; i++)
        {
            short orig = BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(i * 2));
            short rec = BinaryPrimitives.ReadInt16LittleEndian(decoded.AsSpan(i * 2));
            errSq += (orig - rec) * (double)(orig - rec);
            sigSq += orig * (double)orig;
        }
        double snrDb = 10 * Math.Log10(sigSq / Math.Max(1, errSq));
        Assert.True(snrDb > 25, $"Expected ADPCM SNR > 25 dB, got {snrDb:F1} dB");
    }
}
