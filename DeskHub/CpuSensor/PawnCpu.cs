using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using DeskHub.Monitoring;

namespace DeskHub.Sensors;

internal sealed class PawnCpu : IDisposable
{
    const string Library = "PawnIOLib.dll";
    readonly ZenMetrics metrics = new();
    IntPtr handle;
    Mutex? pci;
    int failures;
    internal bool Failed => failures >= 5;

    static PawnCpu()
    {
        NativeLibrary.SetDllImportResolver(typeof(PawnCpu).Assembly, (name, _, _) =>
            name == Library ? NativeLibrary.Load(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PawnIO", Library)) : IntPtr.Zero);
    }

    internal static bool Supported()
    {
        if (!X86Base.IsSupported) return false;
        var vendor = X86Base.CpuId(0, 0);
        if (vendor.Ebx != 0x68747541 || vendor.Edx != 0x69746e65 || vendor.Ecx != 0x444d4163) return false;
        int signature = X86Base.CpuId(1, 0).Eax;
        int family = ((signature >> 8) & 15) + ((signature >> 20) & 255);
        int model = ((signature >> 12) & 240) | ((signature >> 4) & 15);
        return family == 0x19 && model == 0x21;
    }

    internal PawnCpu()
    {
        if (!Supported()) throw new PlatformNotSupportedException();
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("AMDFamily17.bin")!;
        var module = new byte[stream.Length];
        stream.ReadExactly(module);
        Marshal.ThrowExceptionForHR(pawnio_open(out handle));
        try
        {
            Marshal.ThrowExceptionForHR(pawnio_load(handle, module, (nuint)module.Length));
            pci = new Mutex(false, @"Global\Access_PCI");
        }
        catch { Dispose(); throw; }
    }

    internal CpuSnapshot Sample()
    {
        uint? temperature = null;
        bool taken = false;
        try
        {
            try { taken = pci!.WaitOne(20); }
            catch (AbandonedMutexException) { taken = true; }
            if (taken && pawnio_execute(handle, "ioctl_read_smn", in Tctl, 1, out var t, 1, out var n) >= 0 && n == 1)
                temperature = (uint)t;
        }
        finally { if (taken) pci!.ReleaseMutex(); }

        uint? unit = ReadEnergyUnit(), count = ReadPackageEnergy();
        long now = Environment.TickCount64;
        failures = !temperature.HasValue && !count.HasValue ? failures + 1 : 0;
        return new(now, metrics.Temperature(temperature, now), metrics.Power(unit, count, now));
    }

    static readonly ulong Tctl = 0x59800, EnergyUnit = 0xC0010299, PackageEnergy = 0xC001029B;
    uint? ReadEnergyUnit() => pawnio_execute(handle, "ioctl_read_msr", in EnergyUnit, 1, out var r, 1, out var n) >= 0
        && n == 1 ? (uint)r : null;
    uint? ReadPackageEnergy() => pawnio_execute(handle, "ioctl_read_msr", in PackageEnergy, 1, out var r, 1, out var n) >= 0
        && n == 1 ? (uint)r : null;

    public void Dispose()
    {
        pci?.Dispose();
        pci = null;
        if (handle != IntPtr.Zero) pawnio_close(handle);
        handle = IntPtr.Zero;
    }

    [DllImport(Library)] static extern int pawnio_open(out IntPtr handle);
    [DllImport(Library)] static extern int pawnio_load(IntPtr handle, byte[] blob, nuint size);
    [DllImport(Library)] static extern int pawnio_close(IntPtr handle);
    [DllImport(Library, ExactSpelling = true)]
    static extern int pawnio_execute(IntPtr handle, string name, in ulong input, nuint inputs,
        out ulong output, nuint outputs, out nuint written);
}
