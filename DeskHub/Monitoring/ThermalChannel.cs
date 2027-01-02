using System.IO.MemoryMappedFiles;

namespace DeskHub.Monitoring;

internal enum ThermalSource { None, TctlTdie, Tdie, Package, Core, CoreTemp }

internal static class ThermalChannel
{
    internal const string Name = @"Local\DeskHub.CpuTemperature.v1";
    // One aligned 64-bit slot on x64: uptime in ms, source, tenths of a degree.
    internal static long Pack(long now, ThermalSource source, double temperature) =>
        source is >= ThermalSource.TctlTdie and <= ThermalSource.Core && temperature is > 0 and <= 130
            ? (now << 16) | ((long)source << 12) | (long)Math.Round(temperature * 10)
            : 0;

    internal static (double? Value, ThermalSource Source) Decode(long sample, long now)
    {
        long age = now - (sample >> 16);
        var source = (ThermalSource)((sample >> 12) & 15);
        double value = (sample & 4095) / 10d;
        return age is >= 0 and <= 5000 && source is >= ThermalSource.TctlTdie and <= ThermalSource.Core
            && value is > 0 and <= 130 ? (value, source) : (null, ThermalSource.None);
    }

    internal static (double? Value, ThermalSource Source) Read()
    {
        try
        {
            using var map = MemoryMappedFile.OpenExisting(Name, MemoryMappedFileRights.Read);
            using var view = map.CreateViewAccessor(0, 8, MemoryMappedFileAccess.Read);
            return Decode(view.ReadInt64(0), Environment.TickCount64);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return default;
        }
    }
}
