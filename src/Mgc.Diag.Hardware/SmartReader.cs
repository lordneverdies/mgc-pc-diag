using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using Mgc.Diag.Checks;

namespace Mgc.Diag.Hardware;

/// <summary>
/// Reads the disks' own health records: SMART attributes of SATA disks (through WMI) and the
/// NVMe health log of NVMe SSDs (asked from the disk directly). Both need administrator rights.
/// </summary>
[SupportedOSPlatform("windows")]
public static class SmartReader
{
    public static bool IsAdmin()
    {
        using var id = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
    }

    public static CheckSection Check()
    {
        if (!IsAdmin())
        {
            return CheckSection.Failed("smart", "Disk health (SMART)", "Reading the full disk health needs administrator rights. Click \"Restart as administrator\" or run the console app as administrator.");
        }
        var disks = new List<DiskSmart>();
        var models = PcInfoReader.All("SELECT Index, Model FROM Win32_DiskDrive")
            .ToDictionary(d => PcInfoReader.Int(d, "Index"), d => PcInfoReader.Str(d, "Model"));

        foreach (var (index, model) in models.OrderBy(kv => kv.Key))
        {
            if (ReadNvme(index) is { } log)
            {
                disks.Add(new DiskSmart(model, null, DiskSmartParser.ParseNvme(log)));
            }
        }

        foreach (var o in PcInfoReader.AllIn(@"root\wmi", "SELECT InstanceName, VendorSpecific FROM MSStorageDriver_ATAPISmartData"))
        {
            if (o["VendorSpecific"] is byte[] data)
            {
                var name = NameFromInstance(PcInfoReader.Str(o, "InstanceName"));
                if (disks.Any(d => d.Disk.Equals(name, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }
                disks.Add(new DiskSmart(name, DiskSmartParser.ParseAta(data), null));
            }
        }
        return DiskSmartParser.Evaluate(disks, null);
    }

    /// <summary>"SCSI\Disk&amp;Ven_&amp;Prod_Samsung_SSD_860\4&amp;..." to "Samsung SSD 860".</summary>
    internal static string NameFromInstance(string instance)
    {
        var at = instance.IndexOf("Prod_", StringComparison.OrdinalIgnoreCase);
        if (at < 0)
        {
            return instance;
        }
        var rest = instance[(at + 5)..];
        var end = rest.IndexOfAny(['\\', '&']);
        return (end >= 0 ? rest[..end] : rest).Replace('_', ' ').Trim();
    }

    // ---- NVMe health log through IOCTL_STORAGE_QUERY_PROPERTY ----

    private const uint IoctlStorageQueryProperty = 0x002D1400;
    private const int StorageDeviceProtocolSpecificProperty = 50;
    private const int ProtocolTypeNvme = 3;
    private const int NvmeDataTypeLogPage = 2;
    private const int NvmeLogPageHealthInfo = 2;
    private const int HeaderSize = 8;           // STORAGE_PROPERTY_QUERY: PropertyId, QueryType
    private const int ProtocolDataSize = 40;    // STORAGE_PROTOCOL_SPECIFIC_DATA
    private const int LogSize = 512;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "CreateFileW")]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[] inBuffer, int inSize, byte[] outBuffer, int outSize, out int returned, IntPtr overlapped);

    internal static byte[]? ReadNvme(int index)
    {
        using var h = CreateFile($@"\\.\PhysicalDrive{index}", 0xC0000000 /* read | write */, 3 /* share read | write */, IntPtr.Zero, 3 /* open existing */, 0, IntPtr.Zero);
        if (h.IsInvalid)
        {
            return null;
        }
        var size = HeaderSize + ProtocolDataSize + LogSize;
        var buf = new byte[size];
        void Put(int offset, int value) => BitConverter.TryWriteBytes(buf.AsSpan(offset), value);
        Put(0, StorageDeviceProtocolSpecificProperty);
        Put(4, 0); // PropertyStandardQuery
        Put(HeaderSize + 0, ProtocolTypeNvme);
        Put(HeaderSize + 4, NvmeDataTypeLogPage);
        Put(HeaderSize + 8, NvmeLogPageHealthInfo);
        Put(HeaderSize + 12, 0);
        Put(HeaderSize + 16, ProtocolDataSize); // data follows the protocol block
        Put(HeaderSize + 20, LogSize);
        var output = new byte[size];
        if (!DeviceIoControl(h, IoctlStorageQueryProperty, buf, size, output, size, out var returned, IntPtr.Zero) || returned < HeaderSize + ProtocolDataSize)
        {
            return null; // not NVMe, or the driver does not pass the request on
        }
        // Answer: STORAGE_PROTOCOL_DATA_DESCRIPTOR = Version, Size, then the protocol block again.
        var dataOffset = BitConverter.ToInt32(output, HeaderSize + 16);
        var dataLength = BitConverter.ToInt32(output, HeaderSize + 20);
        var start = HeaderSize + dataOffset;
        if (dataLength < LogSize || start + LogSize > output.Length)
        {
            return null;
        }
        return output.AsSpan(start, LogSize).ToArray();
    }
}
