using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Mgc.Diag.Checks;

namespace Mgc.Diag.Hardware;

/// <summary>
/// The stutter check: records every DPC and interrupt (ISR) for a while with a Windows kernel trace
/// (ETW), measures how long each one ran, and adds them up per driver. A driver that runs for a
/// long time blocks its CPU core, which shows as stutters, crackling sound and input lag.
/// Needs administrator rights.
/// </summary>
[SupportedOSPlatform("windows")]
public static class LatencyMonitor
{
    private const string SessionName = "MGC PC Diagnostics Latency";
    private static readonly Guid PerfInfo = new("ce1dbfb4-137e-4da6-87b0-3f59aa102cbc");
    private static readonly Guid ImageLoad = new("2cb15d1d-5fc1-11d2-abe1-00a0c911f518");
    private static readonly Guid SessionGuid = new("5b1c9c55-8f5e-4a4e-9a3e-6d4b2a7c3e11");

    private const uint FlagDpc = 0x20, FlagInterrupt = 0x40, FlagImageLoad = 0x4;
    private const uint RealTimeMode = 0x100, SystemLoggerMode = 0x2000000;
    private const uint TracedGuid = 0x20000;
    private const uint ProcessModeRealTime = 0x100, ProcessModeEventRecord = 0x10000000, ProcessModeRawTimestamp = 0x1000;
    private const int PropertiesSize = 120;

    // Shared with the callback (one check at a time).
    private static LatencyStats? _stats;
    private static List<(ulong Base, ulong Size, string Name)> _images = [];
    private static readonly Dictionary<ulong, string> RoutineCache = [];
    private static double _ticksPerMicro;
    private static long _events;
    private static readonly Lock Gate = new();

    public static async Task<CheckSection> RunAsync(TimeSpan duration, IProgress<string>? progress = null, CancellationToken cancel = default)
    {
        if (!SmartReader.IsAdmin())
        {
            return CheckSection.Failed("stutter", "Stutter check (driver latency)", "The stutter check needs administrator rights. Click \"Restart as administrator\" or run the console app as administrator.");
        }
        return await Task.Run(() => Run(duration, progress, cancel), CancellationToken.None).ConfigureAwait(false);
    }

    private static unsafe CheckSection Run(TimeSpan duration, IProgress<string>? progress, CancellationToken cancel)
    {
        lock (Gate)
        {
            _stats = new LatencyStats();
            _images = DriverList();
            RoutineCache.Clear();
            _ticksPerMicro = Stopwatch.Frequency / 1_000_000.0;
            _events = 0;

            var props = NewProperties();
            try
            {
                StopSession(props);
                var err = StartTraceW(out var session, SessionName, props);
                if (err != 0)
                {
                    return CheckSection.Failed("stutter", "Stutter check (driver latency)", $"Windows did not start the kernel trace (error {err}).");
                }
                var logfile = Marshal.AllocHGlobal(448);
                var name = Marshal.StringToHGlobalUni(SessionName);
                try
                {
                    new Span<byte>((void*)logfile, 448).Clear();
                    *(IntPtr*)((byte*)logfile + 8) = name;
                    *(uint*)((byte*)logfile + 28) = ProcessModeRealTime | ProcessModeEventRecord | ProcessModeRawTimestamp;
                    *(IntPtr*)((byte*)logfile + 424) = (IntPtr)(delegate* unmanaged<EventRecord*, void>)&OnEvent;
                    var trace = OpenTraceW(logfile);
                    if (trace == ulong.MaxValue)
                    {
                        return CheckSection.Failed("stutter", "Stutter check (driver latency)", $"Windows did not open the kernel trace (error {Marshal.GetLastPInvokeError()}).");
                    }
                    var worker = new Thread(() => Pump(trace)) { IsBackground = true, Name = "latency trace" };
                    worker.Start();
                    var clock = Stopwatch.StartNew();
                    while (clock.Elapsed < duration && !cancel.IsCancellationRequested)
                    {
                        Thread.Sleep(500);
                        progress?.Report($"Measuring driver latency: {clock.Elapsed.TotalSeconds:0} of {duration.TotalSeconds:0} s, {Interlocked.Read(ref _events):N0} driver calls");
                    }
                    StopSession(props);
                    CloseTrace(trace);
                    worker.Join(5000);
                    var measured = clock.Elapsed;
                    return _stats.Evaluate(measured);
                }
                finally
                {
                    Marshal.FreeHGlobal(name);
                    Marshal.FreeHGlobal(logfile);
                }
            }
            finally
            {
                StopSession(props);
                Marshal.FreeHGlobal(props);
            }
        }
    }

    private static unsafe void Pump(ulong trace) => ProcessTrace(&trace, 1, IntPtr.Zero, IntPtr.Zero);

    private static unsafe IntPtr NewProperties()
    {
        var total = PropertiesSize + (SessionName.Length + 1) * 2 + 1024;
        var p = Marshal.AllocHGlobal(total);
        var s = new Span<byte>((void*)p, total);
        s.Clear();
        var b = (byte*)p;
        *(uint*)(b + 0) = (uint)total;            // Wnode.BufferSize
        *(Guid*)(b + 24) = SessionGuid;            // Wnode.Guid
        *(uint*)(b + 40) = 1;                      // Wnode.ClientContext: QueryPerformanceCounter time
        *(uint*)(b + 44) = TracedGuid;             // Wnode.Flags
        *(uint*)(b + 48) = 256;                    // BufferSize (KB)
        *(uint*)(b + 52) = 16;                     // MinimumBuffers
        *(uint*)(b + 56) = 64;                     // MaximumBuffers
        *(uint*)(b + 64) = RealTimeMode | SystemLoggerMode;
        *(uint*)(b + 68) = 1;                      // FlushTimer (s)
        *(uint*)(b + 72) = FlagDpc | FlagInterrupt | FlagImageLoad;
        *(uint*)(b + 116) = PropertiesSize;        // LoggerNameOffset
        return p;
    }

    private static unsafe void StopSession(IntPtr props)
    {
        // ControlTrace overwrites the properties; reset the size fields it needs and keep the rest.
        var b = (byte*)props;
        var total = *(uint*)b;
        *(uint*)(b + 116) = PropertiesSize;
        ControlTraceW(0, SessionName, props, 1 /* stop */);
        *(uint*)b = total;
    }

    [UnmanagedCallersOnly]
    private static unsafe void OnEvent(EventRecord* e)
    {
        try
        {
            var provider = e->ProviderId;
            var opcode = e->Opcode;
            if (provider == PerfInfo)
            {
                // 66 threaded DPC, 68 DPC, 69 timer DPC; 67 ISR, 50 MSI ISR. Data: InitialTime, Routine.
                var isr = opcode is 67 or 50;
                if (!isr && opcode is not (66 or 68 or 69) || e->UserDataLength < 16)
                {
                    return;
                }
                var initial = *(long*)e->UserData;
                var routine = *(ulong*)((byte*)e->UserData + 8);
                var micro = (e->TimeStamp - initial) / _ticksPerMicro;
                Interlocked.Increment(ref _events);
                _stats!.Add(DriverOf(routine), isr, micro);
            }
            else if (provider == ImageLoad && opcode is 3 or 10 && e->UserDataLength > 56)
            {
                // ImageBase, ImageSize, ProcessId, CheckSum, TimeDateStamp, (signature info), DefaultBase, 4 reserved, FileName.
                var data = (byte*)e->UserData;
                var pid = *(uint*)(data + 16);
                if (pid != 0 && pid != 4)
                {
                    return;
                }
                var name = new string((char*)(data + 56));
                var file = Path.GetFileName(name);
                if (file.Length > 0)
                {
                    _images.Add((*(ulong*)data, *(ulong*)(data + 8), file.ToLowerInvariant()));
                    RoutineCache.Clear();
                }
            }
        }
        catch
        {
            // never let an exception cross into Windows
        }
    }

    private static string DriverOf(ulong address)
    {
        if (RoutineCache.TryGetValue(address, out var known))
        {
            return known;
        }
        string best = "unknown driver";
        ulong bestBase = 0;
        foreach (var (b, size, name) in _images)
        {
            if (address >= b && b >= bestBase && (size == 0 || address < b + size))
            {
                best = name;
                bestBase = b;
            }
        }
        if (RoutineCache.Count < 100_000)
        {
            RoutineCache[address] = best;
        }
        return best;
    }

    /// <summary>Loaded drivers and where they sit in memory. Windows 11 24H2 shows addresses only with the debug privilege.</summary>
    private static List<(ulong, ulong, string)> DriverList()
    {
        EnableDebugPrivilege();
        var list = new List<(ulong, ulong, string)>();
        var bases = new IntPtr[2048];
        if (!EnumDeviceDrivers(bases, bases.Length * IntPtr.Size, out var needed))
        {
            return list;
        }
        var count = Math.Min(bases.Length, needed / IntPtr.Size);
        var sb = new StringBuilder(260);
        for (var i = 0; i < count; i++)
        {
            if (bases[i] == IntPtr.Zero)
            {
                continue;
            }
            sb.Clear();
            if (GetDeviceDriverBaseNameW(bases[i], sb, sb.Capacity) > 0)
            {
                list.Add(((ulong)bases[i], 0, sb.ToString().ToLowerInvariant()));
            }
        }
        return list;
    }

    private static void EnableDebugPrivilege()
    {
        if (!OpenProcessToken(Process.GetCurrentProcess().Handle, 0x20 | 0x8, out var token))
        {
            return;
        }
        try
        {
            if (LookupPrivilegeValueW(null, "SeDebugPrivilege", out var luid))
            {
                var tp = new TokenPrivileges { Count = 1, Luid = luid, Attributes = 2 };
                AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
            }
        }
        finally
        {
            CloseHandle(token);
        }
    }

    // EVENT_RECORD (x64) up to the fields used here.
    [StructLayout(LayoutKind.Explicit)]
    private struct EventRecord
    {
        [FieldOffset(16)] public long TimeStamp;
        [FieldOffset(24)] public Guid ProviderId;
        [FieldOffset(45)] public byte Opcode;
        [FieldOffset(86)] public ushort UserDataLength;
        [FieldOffset(96)] public IntPtr UserData;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct TokenPrivileges
    {
        public uint Count;
        public long Luid;
        public uint Attributes;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int StartTraceW(out ulong handle, string name, IntPtr properties);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int ControlTraceW(ulong handle, string name, IntPtr properties, uint control);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern ulong OpenTraceW(IntPtr logfile);

    [DllImport("advapi32.dll")]
    private static extern unsafe int ProcessTrace(ulong* handles, uint count, IntPtr start, IntPtr end);

    [DllImport("advapi32.dll")]
    private static extern int CloseTrace(ulong handle);

    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool EnumDeviceDrivers([Out] IntPtr[] bases, int size, out int needed);

    [DllImport("psapi.dll", CharSet = CharSet.Unicode)]
    private static extern int GetDeviceDriverBaseNameW(IntPtr imageBase, StringBuilder name, int size);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool LookupPrivilegeValueW(string? system, string name, out long luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TokenPrivileges state, int length, IntPtr previous, IntPtr returned);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
}
