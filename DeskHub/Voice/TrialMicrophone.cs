using System.Runtime.InteropServices;

namespace DeskHub;

// One WinMM capture per turn. Close input before sending audio or playing the reply.
internal static class TrialMicrophone
{
    const int Rate = 24000;
    internal const int Seconds = 15;
    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    struct Format { public ushort Tag, Channels; public uint SampleRate, BytesPerSecond; public ushort Align, Bits, Extra; }
    [StructLayout(LayoutKind.Sequential)]
    struct Header { public nint Data; public uint Length, Recorded; public nuint User; public uint Flags, Loops; public nint Next, Reserved; }

    static void Check(uint result)
    {
        if (result != 0) throw new IOException("无法使用默认麦克风");
    }

    internal static async Task<byte[]?> Capture(TrialInput input, Task? send, Action ready, Action speaking, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var fmt = new Format { Tag = 1, Channels = 1, SampleRate = Rate, BytesPerSecond = Rate * 2, Align = 2, Bits = 16 };
        const int count = 12;
        const int done = 1; // WHDR_DONE
        int size = Marshal.SizeOf<Header>(), stride = size + TrialInput.FrameBytes;
        int flags = Marshal.OffsetOf<Header>(nameof(Header.Flags)).ToInt32();
        var packet = new byte[TrialInput.FrameBytes];
        var blocks = Marshal.AllocHGlobal(stride * count);
        int prepared = 0;
        nint handle = 0;
        try
        {
            Check(waveInOpen(out handle, uint.MaxValue, ref fmt, 0, 0, 0));
            for (int i = 0; i < count; i++)
            {
                var block = blocks + stride * i;
                Marshal.StructureToPtr(new Header { Data = block + size, Length = TrialInput.FrameBytes }, block, false);
                Check(waveInPrepareHeader(handle, block, (uint)size));
                prepared++;
                Check(waveInAddBuffer(handle, block, (uint)size));
            }
            ct.ThrowIfCancellationRequested();
            Check(waveInStart(handle));
            ready();
            long lastPacket = Environment.TickCount64;
            for (int index = 0; ; index = (index + 1) % count)
            {
                var block = blocks + stride * index;
                while ((Marshal.ReadInt32(block, flags) & done) == 0)
                {
                    if (Environment.TickCount64 - lastPacket > 2000) throw new IOException("麦克风没有返回音频");
                    await Task.Delay(6, ct).ConfigureAwait(false);
                }
                ct.ThrowIfCancellationRequested();
                lastPacket = Environment.TickCount64;
                if (Marshal.PtrToStructure<Header>(block).Recorded != packet.Length) throw new IOException("麦克风数据不完整");
                Marshal.Copy(block + size, packet, 0, packet.Length);
                var wasSpeaking = input.Speaking;
                if (input.Push(packet) || send?.IsCompleted == true) return input.Finish();
                if (!wasSpeaking && input.Speaking) speaking();
                Check(waveInAddBuffer(handle, block, (uint)size));
            }
        }
        finally
        {
            if (handle != 0)
            {
                waveInReset(handle);
                for (int i = 0; i < prepared; i++) waveInUnprepareHeader(handle, blocks + stride * i, (uint)size);
                waveInClose(handle);
            }
            Marshal.FreeHGlobal(blocks);
        }
    }

    internal static async Task RunTurns(bool continuous, Func<Task<byte[]?>> listen, Func<byte[], Task> answer, CancellationToken ct)
    {
        do
        {
            ct.ThrowIfCancellationRequested();
            var clip = await listen();
            ct.ThrowIfCancellationRequested();
            if (clip == null) return;
            await answer(clip);
            if (continuous) await Task.Delay(250, ct); // Let speaker echo subside before reopening the mic.
        } while (continuous);
    }

    [DllImport("winmm.dll")] static extern uint waveInOpen(out nint h, uint device, ref Format f, nint callback, nint instance, uint flags);
    [DllImport("winmm.dll")] static extern uint waveInStart(nint h);
    [DllImport("winmm.dll")] static extern uint waveInReset(nint h);
    [DllImport("winmm.dll")] static extern uint waveInClose(nint h);
    [DllImport("winmm.dll")] static extern uint waveInPrepareHeader(nint h, nint header, uint size);
    [DllImport("winmm.dll")] static extern uint waveInAddBuffer(nint h, nint header, uint size);
    [DllImport("winmm.dll")] static extern uint waveInUnprepareHeader(nint h, nint header, uint size);
}
