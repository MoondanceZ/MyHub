using System.IO.Pipes;
using System.Security.Principal;

namespace DeskHub.Monitoring;

// A local connection requests one fixed-size, read-only snapshot. No command payload.
internal readonly record struct CpuSnapshot(long Time, double? Celsius, double? Watts)
{
    internal const string PipeName = "DeskHub.Sensors.v1";
    internal const int Size = 32;
    const long Header = 0x014255484B534544; // DESKHUB + version 1 (little-endian)

    internal byte[] Encode()
    {
        var bytes = new byte[Size];
        BitConverter.TryWriteBytes(bytes.AsSpan(), Header);
        BitConverter.TryWriteBytes(bytes.AsSpan(8), Time);
        BitConverter.TryWriteBytes(bytes.AsSpan(16), Celsius ?? double.NaN);
        BitConverter.TryWriteBytes(bytes.AsSpan(24), Watts ?? double.NaN);
        return bytes;
    }

    internal static CpuSnapshot Decode(ReadOnlySpan<byte> bytes, long now)
    {
        if (bytes.Length != Size || BitConverter.ToInt64(bytes) != Header) return default;
        long at = BitConverter.ToInt64(bytes[8..]);
        if (at < 0 || at > now || now - at > 3000) return default;
        double t = BitConverter.ToDouble(bytes[16..]), w = BitConverter.ToDouble(bytes[24..]);
        return new(at, t is > 0 and <= 130 ? t : null, w is >= 0 and <= 500 ? w : null);
    }

    internal static CpuSnapshot Read()
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.In,
                PipeOptions.Asynchronous, TokenImpersonationLevel.Anonymous);
            pipe.Connect(60);
            using var timeout = new CancellationTokenSource(350);
            var buffer = new byte[Size];
            pipe.ReadExactlyAsync(buffer.AsMemory(), timeout.Token).AsTask().GetAwaiter().GetResult();
            return Decode(buffer, Environment.TickCount64);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or TimeoutException
            or OperationCanceledException) { return default; }
    }
}
