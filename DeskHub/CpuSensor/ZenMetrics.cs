namespace DeskHub.Sensors;

// Ryzen 5000 desktop (Vermeer), no model-specific Tctl offset.
internal sealed class ZenMetrics
{
    (uint Count, long At, int Exponent)? baseline;
    (double Value, long At)? temperature;

    internal double? Temperature(uint? raw, long now)
    {
        if (raw is uint r && r is not (0 or uint.MaxValue))
        {
            bool shifted = (r & (1u << 19)) != 0 || (r & 0x30000) == 0x30000;
            double t = (r >> 21) / 8d - (shifted ? 49 : 0);
            if (t is > 0 and <= 130) temperature = (t, now);
        }
        return temperature is { } last && now - last.At is >= 0 and < 3000 ? last.Value : null;
    }

    internal double? Power(uint? unit, uint? count, long now)
    {
        var previous = baseline;
        baseline = null;
        if (!unit.HasValue || !count.HasValue) return null;
        int exponent = (int)((unit.Value >> 8) & 31);
        if (exponent is 0 or 31) return null;
        baseline = (count.Value, now, exponent);
        if (previous is not { } p || p.Exponent != exponent) return null;
        long elapsed = now - p.At;
        if (elapsed is < 100 or > 5000) return null;
        // The package energy counter wraps modulo 2^32. Its unit is 2^-ESU joules.
        uint delta = unchecked(count.Value - p.Count);
        double watts = Math.ScaleB(delta * 1000d / elapsed, -exponent);
        return watts is >= 0 and <= 500 ? watts : null;
    }
}
