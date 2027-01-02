using System.Runtime.InteropServices;

namespace DeskHub;

// Local endpoint detection for one 24 kHz PCM16 turn. Only the mic worker writes audio.
// The UI only reads recent amplitude levels.
internal sealed class TrialInput(bool automatic)
{
    internal const int FrameBytes = 960; // 20 ms
    internal const int IdleSeconds = 90;
    const int LeadFrames = 16;
    const int MaxFrames = TrialMicrophone.Seconds * 50;
    readonly byte[] lead = new byte[LeadFrames * FrameBytes];
    readonly MemoryStream audio = new();
    readonly float[] levels = new float[64];
    int frame, activity, quiet;
    double noise = 65, initialMin = double.MaxValue, initialMax;
    internal bool Speaking { get; private set; }
    internal bool Idle => automatic && !Speaking && frame >= IdleSeconds * 50;

    internal void CopyLevels(Span<float> target)
    {
        lock (levels) levels.CopyTo(target);
    }

    internal bool Push(ReadOnlySpan<byte> packet)
    {
        if (packet.Length != FrameBytes) throw new InvalidDataException();
        var samples = MemoryMarshal.Cast<byte, short>(packet);
        double sum = 0, power = 0;
        foreach (int value in samples) { sum += value; power += value * value; }
        var mean = sum / samples.Length;
        var rms = Math.Sqrt(Math.Max(0, power / samples.Length - mean * mean));
        lock (levels)
        {
            Array.Copy(levels, 1, levels, 0, levels.Length - 1);
            levels[^1] = (float)Math.Clamp(Math.Log10(1 + rms / 80) / 2, 0, 1);
        }
        frame++;
        if (automatic && !Speaking)
        {
            var offset = ((frame - 1) % LeadFrames) * FrameBytes;
            packet.CopyTo(lead.AsSpan(offset));
            // Require sustained activity. Track quiet-room changes without learning the speaker as noise.
            if (frame <= 6)
            {
                initialMin = Math.Min(initialMin, rms);
                initialMax = Math.Max(initialMax, rms);
                // A fan or steady hum may already be present when the device opens.
                if (frame == 6 && initialMax <= initialMin * 1.4) noise = initialMax;
            }
            if (rms >= Math.Max(180, noise * 2.8)) activity++;
            else
            {
                activity = Math.Max(0, activity - 2);
                noise += (rms - noise) * .06;
            }
            if (activity < 6) return Idle;
            Speaking = true;
            int end = offset + FrameBytes;
            if (frame > LeadFrames) audio.Write(lead.AsSpan(end));
            audio.Write(lead.AsSpan(0, end));
        }
        else audio.Write(packet);

        if (automatic)
        {
            quiet = rms < Math.Max(120, noise * 1.7) ? quiet + 1 : 0;
            int quietFrames = noise < 120 ? 23 : 32;
            if (quiet >= quietFrames)
            {
                // Leave 160 ms at the end, without sending the entire pause.
                audio.SetLength(audio.Length - (quietFrames - 8) * FrameBytes);
                return true;
            }
        }
        if (audio.Length >= MaxFrames * FrameBytes) throw new TimeoutException();
        return false;
    }

    internal byte[]? Finish()
    {
        if (Idle) return null;
        if ((automatic && !Speaking) || audio.Length < 12000) throw new InvalidDataException("录音太短");
        return audio.ToArray();
    }
}
