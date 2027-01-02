using System.Buffers.Binary;

namespace DeskHub.Monitoring;

// Mirrors S3Voice/MonitorSync.h. No device names, addresses or session data.
internal static class MonitorFrame
{
    internal const string Subscription = "deskhub-monitor-v1";
    internal const int Size = 34;
    internal static byte[] Encode(Reading reading)
    {
        var frame = new byte[Size];
        frame[0] = 4;
        frame[4] = Size - 5;
        frame[5] = 1;
        void Tenths(int offset, double? value, double max)
        {
            ushort encoded = value is >= 0 && value <= max
                ? (ushort)Math.Round(value.Value * 10, MidpointRounding.AwayFromZero) : ushort.MaxValue;
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(offset), encoded);
        }
        void Count(int offset, double? value)
        {
            uint encoded = value is >= 0 and < double.PositiveInfinity
                ? (uint)Math.Min(uint.MaxValue - 1, Math.Round(value.Value)) : uint.MaxValue;
            BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(offset), encoded);
        }
        Tenths(6, reading.Cpu, 100);
        Tenths(8, reading.Gpu, 100);
        Tenths(10, reading.Memory, 100);
        Tenths(12, reading.CpuTemp, 200);
        Tenths(14, reading.GpuTemp, 200);
        Tenths(16, reading.CpuWatts, 6553.4);
        Count(18, reading.UsedGiB * 1024);
        Count(22, reading.TotalGiB * 1024);
        Count(26, reading.Down);
        Count(30, reading.Up);
        return frame;
    }
}
