using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Mgc.Diag.Hardware;

/// <summary>
/// NVIDIA Management Library (nvml.dll, installed with every NVIDIA driver). Fast enough to read
/// ten times a second, unlike starting nvidia-smi. All calls return null when NVML is missing.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class Nvml : IDisposable
{
    private const string Dll = "nvml.dll";
    private static readonly Lock InitLock = new();
    private static int _users;

    public IntPtr Device { get; }
    public string Name { get; }
    public string BusId { get; }
    public uint PciSubsystemId { get; }

    private Nvml(IntPtr device, string name, string busId, uint subsystem)
    {
        Device = device;
        Name = name;
        BusId = busId;
        PciSubsystemId = subsystem;
    }

    /// <summary>The first (or only) NVIDIA card, or null when there is none or NVML is not available.</summary>
    public static Nvml? Open(int index = 0)
    {
        try
        {
            NativeLibrary.SetDllImportResolver(typeof(Nvml).Assembly, Resolve);
        }
        catch (InvalidOperationException)
        {
            // resolver already set
        }
        lock (InitLock)
        {
            try
            {
                CrashLog.Step("NVML: start");
                if (nvmlInit_v2() != 0)
                {
                    return null;
                }
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            {
                return null;
            }
            _users++;
        }
        if (nvmlDeviceGetHandleByIndex_v2((uint)index, out var dev) != 0)
        {
            Release();
            return null;
        }
        var name = new StringBuilder(96);
        nvmlDeviceGetName(dev, name, (uint)name.Capacity);
        var pci = new PciInfo();
        var bus = nvmlDeviceGetPciInfo_v3(dev, ref pci) == 0 ? pci.BusId : "";
        return new Nvml(dev, name.ToString(), bus, pci.PciSubSystemId);
    }

    private static IntPtr Resolve(string library, System.Reflection.Assembly assembly, DllImportSearchPath? path)
    {
        if (library != Dll)
        {
            return IntPtr.Zero;
        }
        string[] places =
        [
            Path.Combine(Environment.SystemDirectory, Dll),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NVIDIA Corporation", "NVSMI", Dll),
        ];
        foreach (var p in places)
        {
            if (File.Exists(p) && NativeLibrary.TryLoad(p, out var h))
            {
                return h;
            }
        }
        return IntPtr.Zero;
    }

    private static void Release()
    {
        lock (InitLock)
        {
            if (--_users == 0)
            {
                nvmlShutdown();
            }
        }
    }

    public void Dispose() => Release();

    // ---- Readings ----

    public float? PowerW => nvmlDeviceGetPowerUsage(Device, out var mw) == 0 ? mw / 1000f : null;
    public float? PowerLimitW => nvmlDeviceGetEnforcedPowerLimit(Device, out var mw) == 0 ? mw / 1000f : null;
    public float? TempC => nvmlDeviceGetTemperature(Device, 0, out var t) == 0 ? t : null;
    public float? ClockMhz => nvmlDeviceGetClockInfo(Device, 0, out var c) == 0 ? c : null;
    public float? MemClockMhz => nvmlDeviceGetClockInfo(Device, 2, out var c) == 0 ? c : null;
    public float? Load => nvmlDeviceGetUtilizationRates(Device, out var u) == 0 ? u.Gpu : null;
    public float? MemUsedMb => nvmlDeviceGetMemoryInfo(Device, out var m) == 0 ? m.Used / 1048576f : null;
    public ulong? MemTotalBytes => nvmlDeviceGetMemoryInfo(Device, out var m) == 0 ? m.Total : null;
    public int? PcieGen => nvmlDeviceGetCurrPcieLinkGeneration(Device, out var g) == 0 ? (int)g : null;
    public int? PcieWidth => nvmlDeviceGetCurrPcieLinkWidth(Device, out var w) == 0 ? (int)w : null;

    public ulong Reasons
    {
        get
        {
            try
            {
                return nvmlDeviceGetCurrentClocksEventReasons(Device, out var r) == 0 ? r : 0;
            }
            catch (EntryPointNotFoundException)
            {
                return nvmlDeviceGetCurrentClocksThrottleReasons(Device, out var r) == 0 ? r : 0;
            }
        }
    }

    /// <summary>Current, default, min and max power limit in watts.</summary>
    public (float Current, float Default, float Min, float Max)? PowerLimits()
    {
        if (nvmlDeviceGetPowerManagementLimit(Device, out var cur) != 0)
        {
            return null;
        }
        nvmlDeviceGetPowerManagementDefaultLimit(Device, out var def);
        nvmlDeviceGetPowerManagementLimitConstraints(Device, out var min, out var max);
        return (cur / 1000f, def / 1000f, min / 1000f, max / 1000f);
    }

    /// <summary>Sets the power limit (needs administrator). It goes back to normal at the next restart anyway.</summary>
    public int SetPowerLimit(float watts) => nvmlDeviceSetPowerManagementLimit(Device, (uint)Math.Round(watts * 1000));

    // ---- Interop ----

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
    private struct PciInfo
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 16)] public string BusIdLegacy;
        public uint Domain, Bus, DeviceNum, PciDeviceId, PciSubSystemId;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string BusId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Utilization
    {
        public uint Gpu, Memory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Memory
    {
        public ulong Total, Free, Used;
    }

    [DllImport(Dll)] private static extern int nvmlInit_v2();
    [DllImport(Dll)] private static extern int nvmlShutdown();
    [DllImport(Dll)] private static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);
    [DllImport(Dll, CharSet = CharSet.Ansi)] private static extern int nvmlDeviceGetName(IntPtr device, StringBuilder name, uint length);
    [DllImport(Dll)] private static extern int nvmlDeviceGetPciInfo_v3(IntPtr device, ref PciInfo pci);
    [DllImport(Dll)] private static extern int nvmlDeviceGetPowerUsage(IntPtr device, out uint milliwatts);
    [DllImport(Dll)] private static extern int nvmlDeviceGetEnforcedPowerLimit(IntPtr device, out uint milliwatts);
    [DllImport(Dll)] private static extern int nvmlDeviceGetPowerManagementLimit(IntPtr device, out uint milliwatts);
    [DllImport(Dll)] private static extern int nvmlDeviceGetPowerManagementDefaultLimit(IntPtr device, out uint milliwatts);
    [DllImport(Dll)] private static extern int nvmlDeviceGetPowerManagementLimitConstraints(IntPtr device, out uint min, out uint max);
    [DllImport(Dll)] private static extern int nvmlDeviceSetPowerManagementLimit(IntPtr device, uint milliwatts);
    [DllImport(Dll)] private static extern int nvmlDeviceGetTemperature(IntPtr device, int sensor, out uint celsius);
    [DllImport(Dll)] private static extern int nvmlDeviceGetClockInfo(IntPtr device, int type, out uint mhz);
    [DllImport(Dll)] private static extern int nvmlDeviceGetUtilizationRates(IntPtr device, out Utilization u);
    [DllImport(Dll)] private static extern int nvmlDeviceGetMemoryInfo(IntPtr device, out Memory m);
    [DllImport(Dll)] private static extern int nvmlDeviceGetCurrPcieLinkGeneration(IntPtr device, out uint gen);
    [DllImport(Dll)] private static extern int nvmlDeviceGetCurrPcieLinkWidth(IntPtr device, out uint width);
    [DllImport(Dll)] private static extern int nvmlDeviceGetCurrentClocksEventReasons(IntPtr device, out ulong reasons);
    [DllImport(Dll)] private static extern int nvmlDeviceGetCurrentClocksThrottleReasons(IntPtr device, out ulong reasons);
}
