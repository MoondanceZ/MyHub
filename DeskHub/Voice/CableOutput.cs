using System.Runtime.InteropServices;
using System.Text;

namespace DeskHub;

// WinMM accepts the wire format directly and remains usable with Native AOT.
// Only enumerate VB-CABLE playback endpoints. Do not fall back to speakers.
internal sealed class CableFault(string message) : IOException(message);

internal sealed class CableOutput : IWeTypeAudioOutput, IDisposable
{
    readonly int Rate = 32000;
    static readonly uint HeaderSize = (uint)Marshal.SizeOf<Header>();
    readonly object sync = new();
    readonly Queue<(nint Data, int Length)> queue = new();
    nint handle;
    int queued;

    static string? Name(uint id)
    {
        var caps = new byte[84];
        if (waveOutGetDevCapsW(id, caps, (uint)caps.Length) != 0) return null;
        string name = Encoding.Unicode.GetString(caps, 8, 64).TrimEnd('\0');
        return name.Contains("(VB-Audio", StringComparison.OrdinalIgnoreCase) && name.StartsWith("CABLE", StringComparison.OrdinalIgnoreCase)
            ? name.Split(" (")[0] : null;
    }
    internal static string[] List() => Enumerable.Range(0, (int)waveOutGetNumDevs())
        .Select(id => Name((uint)id)).OfType<string>().Distinct().ToArray();

    internal CableOutput(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new IOException("请先安装 VB-CABLE");
        uint count = waveOutGetNumDevs();
        for (uint i = 0; i < count; i++)
        {
            if (Name(i) != name) continue;
            var fmt = new Format { Tag = 1, Channels = 1, SampleRate = 16000, BytesPerSecond = (uint)Rate, Align = 2, Bits = 16 };
            Check(waveOutOpen(out handle, i, ref fmt, 0, 0, 0));
            if (waveOutGetID(handle, out uint opened) != 0 || Name(opened) != name)
            {
                Dispose();
                throw new IOException("输出设备已变化，请重试");
            }
            return;
        }
        throw new IOException($"找不到 {name}，请检查 VB-CABLE");
    }

    // Explicit opt-in for the assistant only. The bridge constructor still requires VB-CABLE.
    internal static CableOutput VoiceSpeaker() => new();
    private CableOutput()
    {
        Rate = 48000;
        var fmt = new Format { Tag = 1, Channels = 1, SampleRate = 24000, BytesPerSecond = 48000, Align = 2, Bits = 16 };
        Check(waveOutOpen(out handle, uint.MaxValue, ref fmt, 0, 0, 0));
        if (waveOutGetID(handle, out uint id) != 0 || Name(id) != null)
        {
            Dispose();
            throw new CableFault("请将默认输出切换到耳机或扬声器");
        }
    }

    static void Check(uint code)
    {
        if (code != 0) throw new CableFault($"VB-CABLE 输出错误 (WinMM {code})");
    }

    void Reap()
    {
        while (queue.TryPeek(out var block))
        {
            // WAVERR_STILLPLAYING means the driver still owns this block.
            var result = waveOutUnprepareHeader(handle, block.Data, HeaderSize);
            if (result == 33) break;
            Check(result);
            queue.Dequeue();
            queued -= block.Length;
            Marshal.FreeHGlobal(block.Data);
        }
    }

    public TimeSpan BufferedDuration
    {
        get { lock (sync) { Reap(); return TimeSpan.FromSeconds(queued / (double)Rate); } }
    }

    public void AddSamples(byte[] bytes)
    {
        if (bytes.Length == 0) return;
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(handle == 0, this);
            Reap();
            int seconds = Rate == 48000 ? Assistant.AssistantProbe.MaxReplySeconds : 30;
            if (queued + bytes.Length > Rate * seconds || queue.Count >= seconds * 50) throw new IOException("语音缓冲已满");
            var ptr = Marshal.AllocHGlobal((int)HeaderSize + bytes.Length);
            try
            {
                var samples = ptr + (int)HeaderSize;
                Marshal.Copy(bytes, 0, samples, bytes.Length);
                Marshal.StructureToPtr(new Header { Data = samples, Length = (uint)bytes.Length }, ptr, false);
                Check(waveOutPrepareHeader(handle, ptr, HeaderSize));
                uint result = waveOutWrite(handle, ptr, HeaderSize);
                if (result != 0)
                {
                    waveOutUnprepareHeader(handle, ptr, HeaderSize);
                    Check(result);
                }
                queue.Enqueue((ptr, bytes.Length));
                queued += bytes.Length;
            }
            catch { Marshal.FreeHGlobal(ptr); throw; }
        }
    }

    public void AddSilence(TimeSpan duration) => AddSamples(new byte[(int)(duration.TotalSeconds * Rate) & ~1]);
    public void ClearBuffer()
    {
        lock (sync)
        {
            if (handle == 0 || queue.Count == 0) return;
            Check(waveOutReset(handle));
            Reap();
        }
    }
    public async Task DrainAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        long deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (BufferedDuration > TimeSpan.Zero)
        {
            if (Environment.TickCount64 > deadline) throw new CableFault("音频播放超时");
            await Task.Delay(10, cancellationToken).ConfigureAwait(false);
        }
    }
    public void Dispose()
    {
        lock (sync)
        {
            if (handle == 0) return;
            try { ClearBuffer(); }
            finally { waveOutClose(handle); handle = 0; }
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    struct Format { public ushort Tag, Channels; public uint SampleRate, BytesPerSecond; public ushort Align, Bits, Extra; }
    [StructLayout(LayoutKind.Sequential)]
    struct Header { public nint Data; public uint Length, Recorded; public nuint User; public uint Flags, Loops; public nint Next, Reserved; }
    [DllImport("winmm.dll")] static extern uint waveOutGetNumDevs();
    [DllImport("winmm.dll")] static extern uint waveOutGetDevCapsW(nuint id, [Out] byte[] data, uint size);
    [DllImport("winmm.dll")] static extern uint waveOutOpen(out nint h, uint id, ref Format f, nint callback, nint instance, uint flags);
    [DllImport("winmm.dll")] static extern uint waveOutGetID(nint h, out uint id);
    [DllImport("winmm.dll")] static extern uint waveOutReset(nint h);
    [DllImport("winmm.dll")] static extern uint waveOutClose(nint h);
    [DllImport("winmm.dll")] static extern uint waveOutPrepareHeader(nint h, nint ptr, uint size);
    [DllImport("winmm.dll")] static extern uint waveOutWrite(nint h, nint ptr, uint size);
    [DllImport("winmm.dll")] static extern uint waveOutUnprepareHeader(nint h, nint ptr, uint size);
}
