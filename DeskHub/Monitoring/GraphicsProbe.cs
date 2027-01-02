using System.Runtime.InteropServices;

namespace DeskHub.Monitoring;

// The engine counter has one instance per process and GPU engine. Aggregate by
// engine within the same adapter before choosing the busiest engine.
internal sealed class GraphicsProbe : IDisposable
{
    nint query, counter;
    nint pdhBuffer;
    int pdhBufferCap;
    readonly Dictionary<string, double> engines = new(StringComparer.OrdinalIgnoreCase);
    uint handle;
    string luid = "";
    internal string Name { get; private set; } = "";
    long renew;
    int failures;

    internal (double? Load, double? Temperature) Read()
    {
        if (Environment.TickCount64 >= renew)
        {
            ReleaseAdapter();
            try { FindAdapter(); } catch (EntryPointNotFoundException) { }
            renew = Environment.TickCount64 + (handle == 0 ? 30000 : 300000);
        }
        double? temperature = null;
        if (handle != 0)
        {
            // D3DKMT_ADAPTER_PERFDATA.Temperature is in deci-degrees Celsius.
            var info = Query(handle, 62, 64);
            if (info != null)
            {
                var raw = BitConverter.ToUInt32(info, 56);
                if (raw is > 0 and < 1500) temperature = raw / 10d;
            }
        }
        var load = Utilization();
        failures = load.HasValue ? 0 : failures + 1;
        if (failures >= 10) { CloseCounters(); failures = 0; }
        return (load, temperature);
    }

    void FindAdapter()
    {
        var adapters = new Enumeration { Count = 32, Items = Marshal.AllocHGlobal(32 * 20) };
        try
        {
            if (D3DKMTEnumAdapters2(ref adapters) != 0) return;
            int best = -1;
            for (int i = 0; i < adapters.Count; i++)
            {
                var a = Marshal.PtrToStructure<Adapter>(adapters.Items + i * 20);
                try
                {
                    var desc = Query(a.Handle, 8, 4 * 260 * 2);
                    string name = desc == null ? "" : System.Text.Encoding.Unicode.GetString(desc, 0, 520).Split('\0')[0].Trim();
                    var kind = Query(a.Handle, 15, 4);
                    uint flags = kind == null ? 0 : BitConverter.ToUInt32(kind);
                    if ((flags & 4) != 0 || (kind != null && (flags & 1) == 0) ||
                        name.Contains("Virtual", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("Basic Render", StringComparison.OrdinalIgnoreCase)) continue;
                    int score = (!string.IsNullOrEmpty(name) ? 1 : 0) + (Query(a.Handle, 62, 64) != null ? 4 : 0)
                              + (a.Sources > 0 ? 2 : 0);
                    if (score <= best) continue;
                    if (handle != 0) D3DKMTCloseAdapter(ref handle);
                    handle = a.Handle;
                    best = score;
                    luid = $"luid_0x{a.High:x8}_0x{a.Low:x8}_";
                    Name = name;
                }
                finally { if (a.Handle != handle) D3DKMTCloseAdapter(ref a.Handle); }
            }
        }
        finally { Marshal.FreeHGlobal(adapters.Items); }
    }

    static byte[]? Query(uint adapter, uint kind, int size)
    {
        var data = new byte[size];
        nint ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.Copy(data, 0, ptr, size);
            var q = new AdapterQuery { Handle = adapter, Kind = kind, Data = ptr, Size = (uint)size };
            if (D3DKMTQueryAdapterInfo(ref q) != 0) return null;
            Marshal.Copy(ptr, data, 0, size);
            return data;
        }
        finally { Marshal.FreeHGlobal(ptr); }
    }

    unsafe double? Utilization()
    {
        if (query == 0)
        {
            if (PdhOpenQueryW(0, 0, out query) != 0) return null;
            if (PdhAddEnglishCounterW(query, @"\GPU Engine(*)\Utilization Percentage", 0, out counter) != 0)
            { CloseCounters(); return null; }
        }
        if (PdhCollectQueryData(query) != 0) return null;
        const uint Format = 0x200 | 0x8000; // double, no clamping until engine totals are calculated
        uint size = 0, count = 0;
        if (PdhGetFormattedCounterArrayW(counter, Format, ref size, ref count, 0) != 0x800007D2 ||
           size is 0 or > 16777216) return null;
        if ((int)size > pdhBufferCap)
        {
            int nextCap = Math.Min(16777216, Math.Max((int)size, pdhBufferCap == 0 ? 163840 : pdhBufferCap * 2));
            nint nextBuf = Marshal.AllocHGlobal(nextCap);
            if (pdhBuffer != 0) Marshal.FreeHGlobal(pdhBuffer);
            pdhBuffer = nextBuf;
            pdhBufferCap = nextCap;
        }
        if (PdhGetFormattedCounterArrayW(counter, Format, ref size, ref count, pdhBuffer) != 0) return null;
        engines.Clear();
        var lookup = engines.GetAlternateLookup<ReadOnlySpan<char>>();
        ReadOnlySpan<char> needle = luid.Length > 0 ? luid.AsSpan() : "luid_".AsSpan();
        var items = (CounterItem*)pdhBuffer;
        for (int i = 0; i < count; i++)
        {
            ref readonly var item = ref items[i];
            if (item.Status > 1 || !double.IsFinite(item.Value) || item.Name == 0) continue;
            var name = MemoryMarshal.CreateReadOnlySpanFromNullTerminated((char*)item.Name);
            int start = name.IndexOf(needle, StringComparison.OrdinalIgnoreCase);
            if (start < 0) continue;
            int end = name.IndexOf("_engtype_".AsSpan(), StringComparison.OrdinalIgnoreCase);
            if (end <= start) continue;
            var key = name[start..end];
            lookup[key] = lookup.TryGetValue(key, out double cur) ? cur + item.Value : item.Value;
        }
        if (engines.Count == 0) return null;
        double max = 0;
        foreach (var v in engines.Values) if (v > max) max = v;
        return Math.Clamp(max, 0, 100);
    }
    void CloseCounters()
    {
        if (query != 0) PdhCloseQuery(query);
        query = counter = 0;
        if (pdhBuffer != 0)
        {
            Marshal.FreeHGlobal(pdhBuffer);
            pdhBuffer = 0;
            pdhBufferCap = 0;
        }
    }
    void ReleaseAdapter()
    {
        if (handle != 0) D3DKMTCloseAdapter(ref handle);
        handle = 0; luid = Name = "";
    }
    public void Dispose()
    {
        ReleaseAdapter();
        CloseCounters();
    }

    [StructLayout(LayoutKind.Sequential)] struct Enumeration { public uint Count; public nint Items; }
    [StructLayout(LayoutKind.Sequential)] struct Adapter { public uint Handle, Low, High, Sources, Regions; }
    [StructLayout(LayoutKind.Sequential)] struct AdapterQuery { public uint Handle, Kind; public nint Data; public uint Size; }
    [StructLayout(LayoutKind.Sequential)] struct CounterItem { public nint Name; public uint Status; public double Value; }
    [DllImport("gdi32.dll")] static extern int D3DKMTEnumAdapters2(ref Enumeration adapters);
    [DllImport("gdi32.dll")] static extern int D3DKMTQueryAdapterInfo(ref AdapterQuery info);
    [DllImport("gdi32.dll")] static extern int D3DKMTCloseAdapter(ref uint handle);
    [DllImport("pdh.dll")] static extern uint PdhOpenQueryW(nint source, nuint user, out nint query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] static extern uint PdhAddEnglishCounterW(nint query, string path, nuint user, out nint counter);
    [DllImport("pdh.dll")] static extern uint PdhCollectQueryData(nint query);
    [DllImport("pdh.dll")] static extern uint PdhGetFormattedCounterArrayW(nint counter, uint format, ref uint size, ref uint count, nint items);
    [DllImport("pdh.dll")] static extern uint PdhCloseQuery(nint query);
}
