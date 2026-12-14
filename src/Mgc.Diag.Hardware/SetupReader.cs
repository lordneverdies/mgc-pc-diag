using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;
using Mgc.Diag.Checks;
using Mgc.Diag.Pc;

namespace Mgc.Diag.Hardware;

/// <summary>Reads the Windows settings that matter for gaming.</summary>
[SupportedOSPlatform("windows")]
public static class SetupReader
{
    public static CheckSection Check(PcInfo? pc = null)
    {
        pc ??= PcInfoReader.Read();
        var mem = PcInfoReader.All("SELECT ConfiguredClockSpeed, Speed, SMBIOSMemoryType FROM Win32_PhysicalMemory");
        var gen = mem.Select(m => PcInfoReader.Int(m, "SMBIOSMemoryType")).FirstOrDefault() switch
        {
            24 or 29 => 3,
            26 or 30 => 4,
            34 or 35 => 5,
            _ => 0,
        };
        var mts = mem.Select(m => PcInfoReader.Int(m, "ConfiguredClockSpeed") is > 0 and var c ? c : PcInfoReader.Int(m, "Speed")).DefaultIfEmpty(0).Min();

        var sys = new DriveInfo(Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\");
        var facts = new SetupFacts(
            pc.IsLaptop,
            Displays(),
            gen,
            mts,
            mem.Count,
            PowerPlan(),
            GameMode(),
            Hags(),
            PendingReboot(),
            sys.IsReady ? sys.AvailableFreeSpace : null,
            sys.IsReady ? sys.TotalSize : null,
            TimeSpan.FromMilliseconds(Environment.TickCount64),
            pc.IsLaptop && pc.OnCharger is { } ac ? !ac : null);
        return SetupCheck.Evaluate(facts);
    }

    private static string? PowerPlan()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("powercfg", "/getactivescheme")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (p is null)
            {
                return null;
            }
            var text = p.StandardOutput.ReadToEnd();
            p.WaitForExit(5000);
            return SetupCheck.ParsePowerPlan(text);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return null;
        }
    }

    private static bool? GameMode()
    {
        var v = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\GameBar", "AutoGameModeEnabled", null);
        return v is int i ? i != 0 : true; // not set means on (the Windows default)
    }

    private static bool? Hags() =>
        Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\GraphicsDrivers", "HwSchMode", null) is int i ? i == 2 : null;

    private static List<string> PendingReboot()
    {
        var list = new List<string>();
        bool KeyExists(string path)
        {
            try
            {
                using var k = Registry.LocalMachine.OpenSubKey(path);
                return k is not null;
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException)
            {
                return false;
            }
        }
        if (KeyExists(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending"))
        {
            list.Add("Windows component update");
        }
        if (KeyExists(@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired"))
        {
            list.Add("Windows Update");
        }
        if (Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\Session Manager", "PendingFileRenameOperations", null) is string[] { Length: > 0 })
        {
            list.Add("files to replace at restart");
        }
        return list;
    }

    // ---- Screens ----

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayDevice
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public int StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DevMode
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public short dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
        public int dmFields, dmPositionX, dmPositionY, dmDisplayOrientation, dmDisplayFixedOutput;
        public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public short dmLogPixels;
        public int dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
        public int dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "EnumDisplayDevicesW")]
    private static extern bool EnumDisplayDevices(string? device, int index, ref DisplayDevice dd, int flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "EnumDisplaySettingsW")]
    private static extern bool EnumDisplaySettings(string device, int mode, ref DevMode dm);

    private const int CurrentSettings = -1;

    internal static List<DisplayFacts> Displays()
    {
        var list = new List<DisplayFacts>();
        try
        {
            for (var i = 0; i < 16; i++)
            {
                var dd = new DisplayDevice { cb = Marshal.SizeOf<DisplayDevice>() };
                if (!EnumDisplayDevices(null, i, ref dd, 0))
                {
                    break;
                }
                if ((dd.StateFlags & 1) == 0)
                {
                    continue; // not part of the desktop
                }
                var cur = new DevMode { dmSize = (short)Marshal.SizeOf<DevMode>() };
                if (!EnumDisplaySettings(dd.DeviceName, CurrentSettings, ref cur))
                {
                    continue;
                }
                var max = cur.dmDisplayFrequency;
                for (var m = 0; m < 2000; m++)
                {
                    var dm = new DevMode { dmSize = (short)Marshal.SizeOf<DevMode>() };
                    if (!EnumDisplaySettings(dd.DeviceName, m, ref dm))
                    {
                        break;
                    }
                    if (dm.dmPelsWidth == cur.dmPelsWidth && dm.dmPelsHeight == cur.dmPelsHeight)
                    {
                        max = Math.Max(max, dm.dmDisplayFrequency);
                    }
                }
                var monitor = new DisplayDevice { cb = Marshal.SizeOf<DisplayDevice>() };
                var name = dd.DeviceName.Replace(@"\\.\", "", StringComparison.Ordinal);
                if (EnumDisplayDevices(dd.DeviceName, 0, ref monitor, 0) && monitor.DeviceString.Length > 0)
                {
                    name += $" ({monitor.DeviceString})";
                }
                list.Add(new DisplayFacts(name, cur.dmPelsWidth, cur.dmPelsHeight, cur.dmDisplayFrequency, max));
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
        }
        return list;
    }
}
