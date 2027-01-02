using Microsoft.Win32;
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace DeskHub.Monitoring;

internal sealed record Reading(
    DateTime Time = default, double? Cpu = null, double? Gpu = null, double? Memory = null,
    double? CpuTemp = null, double? GpuTemp = null, double? Down = null, double? Up = null,
    double? UsedGiB = null, double? TotalGiB = null, string CpuName = "", string GpuName = "", string Nic = "",
    ThermalSource CpuSensor = ThermalSource.None, double? CpuWatts = null)
{
    internal double? Value(int index) => index switch
    {
        0 => Cpu,
        1 => Gpu,
        2 => Memory,
        3 => GpuTemp,
        4 => Down,
        5 => Up,
        6 => CpuTemp,
        7 => CpuWatts,
        _ => null
    };
}

internal sealed class SystemProbe : IDisposable
{
    readonly GraphicsProbe graphics = new();
    readonly Dictionary<string, (long Rx, long Tx)> previous = new(StringComparer.OrdinalIgnoreCase);
    HashSet<string> physical = new(StringComparer.OrdinalIgnoreCase);
    (ulong Luid, string Id, string Alias)[] cachedPhysicalNics = [];
    readonly object nicGate = new();
    bool nicTableDirty = true;
    long nextScan, lastNetwork;
    long nextSensorProbe, nextThermalProbe, nextCoreTempProbe;
    ulong idle, total;
    string? cpuName;
    const double GiB = 1024d * 1024 * 1024;
    const long MissingSensorBackoffMs = 15_000;

    internal SystemProbe()
    {
        NetworkChange.NetworkAddressChanged += OnNetworkTopologyChanged;
        NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
    }

    void OnNetworkTopologyChanged(object? sender, EventArgs e) { lock (nicGate) nicTableDirty = true; }
    void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e) { lock (nicGate) nicTableDirty = true; }

    internal Reading Read()
    {
        double? cpu = null, memory = null, used = null, capacity = null;
        if (GetSystemTimes(out var paused, out var kernel, out var user))
        {
            var ticks = kernel + user;
            if (total > 0 && ticks > total && paused >= idle)
                cpu = Math.Clamp(100 * (1 - (paused - idle) / (double)(ticks - total)), 0, 100);
            idle = paused; total = ticks;
        }
        var mem = new MemoryInfo { Length = 64 };
        if (GlobalMemoryStatusEx(ref mem) && mem.Total > 0)
        {
            used = (mem.Total - mem.Available) / GiB;
            capacity = mem.Total / GiB;
            memory = 100 * used / capacity;
        }
        try
        {
            cpuName ??= (Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString", null) as string)?.Trim() ?? "";
        }
        catch (UnauthorizedAccessException) { cpuName = ""; }
        (double? Load, double? Temperature) gpu = default;
        try { gpu = graphics.Read(); }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or ExternalException) { }
        (double? Down, double? Up, string Nic) net = (null, null, "");
        try { net = Network(); }
        catch (Exception ex) when (ex is NetworkInformationException or IOException or UnauthorizedAccessException) { previous.Clear(); }
        long nowMs = Environment.TickCount64;
        CpuSnapshot snapshot = default;
        if (nowMs >= nextSensorProbe)
        {
            snapshot = CpuSnapshot.Read();
            if (snapshot.Time == 0) nextSensorProbe = nowMs + MissingSensorBackoffMs;
        }
        double? temperature = null;
        ThermalSource source = ThermalSource.None;
        if (snapshot.Celsius is double t)
        {
            (temperature, source) = (t, ThermalSource.TctlTdie);
        }
        else if (nowMs >= nextThermalProbe)
        {
            (temperature, source) = ThermalChannel.Read();
            if (temperature == null) nextThermalProbe = nowMs + MissingSensorBackoffMs;
        }
        if (temperature == null && nowMs >= nextCoreTempProbe)
        {
            if (CoreTempPeak() is double peak)
                (temperature, source) = (peak, ThermalSource.CoreTemp);
            else
                nextCoreTempProbe = nowMs + MissingSensorBackoffMs;
        }
        return new(DateTime.Now, cpu, gpu.Load, memory, temperature, gpu.Temperature, net.Down, net.Up,
            used, capacity, cpuName, graphics.Name, net.Nic, source, snapshot.Watts);
    }

    // NCF_PHYSICAL distinguishes a physical NIC from the VPN tunnel and VM switches.
    void ScanPhysical()
    {
        using var root = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e972-e325-11ce-bfc1-08002be10318}");
        if (root == null) return;
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in root.GetSubKeyNames().Where(key => int.TryParse(key, out _)))
        {
            using var k = root.OpenSubKey(id);
            if (k?.GetValue("Characteristics") is int flags && (flags & 4) != 0 &&
                k.GetValue("NetCfgInstanceId") is string guid) found.Add(guid);
        }
        physical = found;
        RefreshPhysicalNicTable();
    }

    unsafe void RefreshPhysicalNicTable()
    {
        if (!Environment.Is64BitProcess || physical.Count == 0)
        {
            cachedPhysicalNics = [];
            return;
        }
        try
        {
            if (GetIfTable2(out nint table) != 0 || table == 0)
            {
                cachedPhysicalNics = [];
                return;
            }
            try
            {
                uint count = (uint)Marshal.ReadInt32(table);
                nint rows = table + 8; // NumEntries (4) + 4-byte alignment padding before MIB_IF_ROW2 array on x64
                var list = new List<(ulong Luid, string Id, string Alias)>(physical.Count);
                for (uint i = 0; i < count; i++)
                {
                    var row = (MibIfRow2*)(rows + (nint)(i * 1352));
                    if ((row->Flags & 0x02) != 0) continue; // skip NDIS lightweight filter interfaces
                    string guidStr = row->InterfaceGuid.ToString("B").ToUpperInvariant();
                    if (!physical.Contains(guidStr)) continue;
                    string alias = new string(row->Alias);
                    list.Add((row->InterfaceLuid, guidStr, alias));
                }
                cachedPhysicalNics = list.ToArray();
            }
            finally { FreeMibTable(table); }
        }
        catch
        {
            cachedPhysicalNics = [];
        }
    }

    (double?, double?, string) Network()
    {
        bool dirty;
        lock (nicGate)
        {
            dirty = nicTableDirty;
            nicTableDirty = false;
        }
        if (dirty || Environment.TickCount64 >= nextScan)
        {
            nextScan = Environment.TickCount64 + 30000;
            ScanPhysical();
        }
        var now = Stopwatch.GetTimestamp();
        double dt = Stopwatch.GetElapsedTime(lastNetwork, now).TotalSeconds;
        lastNetwork = now;
        var active = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        double down = 0, up = 0;
        bool valid = false;

        if (cachedPhysicalNics.Length > 0)
        {
            foreach (var nic in cachedPhysicalNics)
            {
                var row = new MibIfRow2 { InterfaceLuid = nic.Luid };
                if (GetIfEntry2(ref row) != 0 || row.OperStatus != 1) continue; // 1 = IfOperStatusUp
                long rx = unchecked((long)row.InOctets), tx = unchecked((long)row.OutOctets);
                active.Add(nic.Alias);
                seen.Add(nic.Id);
                if (previous.TryGetValue(nic.Id, out var before) && dt is > 0 and < 10 && rx >= before.Rx && tx >= before.Tx)
                {
                    down += (rx - before.Rx) / dt;
                    up += (tx - before.Tx) / dt;
                    valid = true;
                }
                previous[nic.Id] = (rx, tx);
            }
            foreach (string id in previous.Keys.Where(id => !seen.Contains(id)).ToArray()) previous.Remove(id);
            return (valid ? down : null, valid ? up : null, string.Join(" + ", active));
        }

        foreach (var n in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (n.OperationalStatus != OperationalStatus.Up || !physical.Contains(n.Id)) continue;
            var stats = n.GetIPStatistics();
            long rx = stats.BytesReceived, tx = stats.BytesSent;
            active.Add(n.Name);
            seen.Add(n.Id);
            if (previous.TryGetValue(n.Id, out var before) && dt is > 0 and < 10 && rx >= before.Rx && tx >= before.Tx)
            {
                down += (rx - before.Rx) / dt;
                up += (tx - before.Tx) / dt;
                valid = true;
            }
            previous[n.Id] = (rx, tx);
        }
        foreach (string id in previous.Keys.Where(id => !seen.Contains(id)).ToArray()) previous.Remove(id);
        return (valid ? down : null, valid ? up : null, string.Join(" + ", active));
    }

    // Optional, read-only Core Temp shared memory. Never infer CPU temperature
    // from an ACPI zone or use a GPU value as a CPU reading.
    static double? CoreTempPeak()
    {
        foreach (string name in new[] { "CoreTempMappingObjectEx", "CoreTempMappingObject" })
        {
            try
            {
                using var map = MemoryMappedFile.OpenExisting(name, MemoryMappedFileRights.Read);
                using var view = map.CreateViewAccessor(0, 2686, MemoryMappedFileAccess.Read);
                uint cores = view.ReadUInt32(1536), packages = view.ReadUInt32(1540);
                if (cores is 0 or > 256 || packages is 0 or > 128 || cores * packages > 256) continue;
                bool fahrenheit = view.ReadByte(2684) != 0, delta = view.ReadByte(2685) != 0;
                double? peak = null;
                for (int i = 0; i < cores * packages; i++)
                {
                    double t = view.ReadSingle(1544 + 4 * i);
                    if (fahrenheit) t = (t - (delta ? 0 : 32)) * 5 / 9;
                    if (delta) t = view.ReadUInt32(1024 + 4 * (i / cores)) - t;
                    if (t is > 0 and <= 130) peak = Math.Max(peak ?? 0, t);
                }
                if (peak != null) return peak;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
        }
        return null;
    }

    public void Dispose()
    {
        NetworkChange.NetworkAddressChanged -= OnNetworkTopologyChanged;
        NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
        graphics.Dispose();
    }
    [StructLayout(LayoutKind.Sequential, Size = 64)]
    struct MemoryInfo { public uint Length, Load; public ulong Total, Available; }
    [StructLayout(LayoutKind.Explicit, Size = 1352, CharSet = CharSet.Unicode)]
    struct MibIfRow2
    {
        [FieldOffset(0)] public ulong InterfaceLuid;
        [FieldOffset(12)] public Guid InterfaceGuid;
        [FieldOffset(28)] public unsafe fixed char Alias[257];
        [FieldOffset(1152)] public byte Flags;
        [FieldOffset(1156)] public int OperStatus;
        [FieldOffset(1208)] public ulong InOctets;
        [FieldOffset(1280)] public ulong OutOctets;
    }
    [DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx(ref MemoryInfo memory);
    [DllImport("kernel32.dll")] static extern bool GetSystemTimes(out ulong idle, out ulong kernel, out ulong user);
    [DllImport("iphlpapi.dll")] static extern uint GetIfTable2(out nint table);
    [DllImport("iphlpapi.dll")] static extern uint GetIfEntry2(ref MibIfRow2 row);
    [DllImport("iphlpapi.dll")] static extern void FreeMibTable(nint memory);
}
