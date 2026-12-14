using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Mgc.Diag.Testing;
using SharpGen.Runtime;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using static Vortice.Direct3D11.D3D11;
using static Vortice.DXGI.DXGI;

namespace Mgc.Diag.Hardware;

/// <summary>
/// Puts the graphics card under heavy compute load (Direct3D 11) and checks that it gives the same
/// answer every time. Wrong answers mean the GPU is unstable (overclock, heat, power, faulty
/// memory); a driver reset during the test is the same fault as the black screens Windows logs.
/// Each piece of work is kept far below Windows' 2-second timeout, so a reset is a real fault.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class GpuTest
{
    private const int Elements = 1 << 20; // 4 MB of results
    private const int Group = 256;
    private static readonly TimeSpan Target = TimeSpan.FromMilliseconds(120);

    private const string Shader = """
        cbuffer P : register(b0) { uint seed; uint iters; uint2 pad; };
        RWStructuredBuffer<uint> o : register(u0);
        [numthreads(256, 1, 1)]
        void main(uint3 id : SV_DispatchThreadID)
        {
            float4 a = float4(id.x * 0.0001f + seed, 1.1f, 2.2f, 3.3f);
            const float4 b = float4(0.9999f, 1.0001f, 0.99995f, 1.00005f);
            const float4 c = float4(0.0001f, -0.0001f, 0.00005f, -0.00005f);
            uint h = id.x ^ seed;
            [loop] for (uint i = 0; i < iters; i++)
            {
                a = mad(a, b, c);
                a = frac(a) * 4.0f + sin(a) * 0.01f;
                h = h * 1664525u + 1013904223u + asuint(a.x);
            }
            o[id.x] = h ^ asuint(a.y) ^ asuint(a.z) ^ asuint(a.w);
        }
        """;

    [StructLayout(LayoutKind.Sequential)]
    private struct Params
    {
        public uint Seed;
        public uint Iters;
        public uint Pad0;
        public uint Pad1;
    }

    /// <summary>Speed measured during the last run, for the benchmark: billions of shader loop steps per second, times 10.</summary>
    public double Score { get; private set; }

    public async Task<TestResult> RunAsync(TimeSpan duration, ISensorFeed sensors, SafetyLimits limits,
        IProgress<TestProgress>? progress = null, CancellationToken cancel = default)
    {
        using var watch = new SensorWatch(sensors, limits, "Gpu", cancel);
        var result = await Task.Run(() => Run(duration, watch, progress), CancellationToken.None).ConfigureAwait(false);
        return result with { Peaks = watch.Peaks() };
    }

    private TestResult Run(TimeSpan duration, SensorWatch watch, IProgress<TestProgress>? progress)
    {
        var clock = Stopwatch.StartNew();
        var details = new List<string>();
        var stop = watch.TooHot.Token;

        var (adapter, name, software) = PickAdapter();
        details.Add(software ? "No graphics card found; used Windows' software renderer, so this only checks the test itself." : $"Graphics card: {name}");

        ID3D11Device? device = null;
        ID3D11DeviceContext? context = null;
        try
        {
            var levels = new[] { FeatureLevel.Level_11_0 };
            var hr = adapter is null
                ? D3D11CreateDevice(null, DriverType.Warp, DeviceCreationFlags.None, levels, out device, out context)
                : D3D11CreateDevice(adapter, DriverType.Unknown, DeviceCreationFlags.None, levels, out device, out context);
            if (hr.Failure || device is null || context is null)
            {
                return Done(TestStatus.Skipped, $"Could not start Direct3D 11 on the graphics card ({hr}).", details, clock);
            }

            var code = Compiler.Compile(Shader, "main", "gpu-test.hlsl", "cs_5_0", ShaderFlags.OptimizationLevel3, EffectFlags.None);
            using var shader = device.CreateComputeShader(code.Span);
            using var output = device.CreateBuffer(new BufferDescription(Elements * 4, BindFlags.UnorderedAccess, ResourceUsage.Default,
                CpuAccessFlags.None, ResourceOptionFlags.BufferStructured, 4));
            using var staging = device.CreateBuffer(new BufferDescription(Elements * 4, BindFlags.None, ResourceUsage.Staging,
                CpuAccessFlags.Read, ResourceOptionFlags.None, 0));
            using var uav = device.CreateUnorderedAccessView(output, new UnorderedAccessViewDescription(output, Format.Unknown, 0, Elements, BufferUnorderedAccessViewFlags.None));
            var p = new Params { Seed = 7, Iters = 64 };
            using var cb = device.CreateBuffer(in p, new BufferDescription(16, BindFlags.ConstantBuffer, ResourceUsage.Default));

            context.CSSetShader(shader);
            context.CSSetUnorderedAccessView(0, uav, 0);
            context.CSSetConstantBuffer(0, cb);

            uint[] RunOnce(uint iters, int times)
            {
                p.Iters = iters;
                context.UpdateSubresource(in p, cb);
                for (var i = 0; i < times; i++)
                {
                    context.Dispatch(Elements / Group, 1, 1);
                }
                context.CopyResource(staging, output);
                var mapped = context.Map(staging, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
                try
                {
                    var data = new uint[Elements];
                    unsafe
                    {
                        new ReadOnlySpan<uint>((void*)mapped.DataPointer, Elements).CopyTo(data);
                    }
                    return data;
                }
                finally
                {
                    context.Unmap(staging, 0);
                }
            }

            // Calibrate: grow the work until one dispatch takes about 120 ms.
            uint iters = 64;
            for (var i = 0; i < 12; i++)
            {
                var t = Stopwatch.StartNew();
                RunOnce(iters, 1);
                var ms = t.Elapsed.TotalMilliseconds;
                if (ms >= Target.TotalMilliseconds * 0.6 || iters >= 1 << 22)
                {
                    break;
                }
                iters = (uint)Math.Min(1 << 22, iters * Math.Clamp(Target.TotalMilliseconds / Math.Max(ms, 1), 2, 8));
            }

            var reference = RunOnce(iters, 1);
            long rounds = 0, badRounds = 0, badValues = 0;
            var loop = Stopwatch.StartNew();
            while (clock.Elapsed < duration && !stop.IsCancellationRequested)
            {
                var got = RunOnce(iters, 6); // about 0.7 s of full load per check
                var diff = 0;
                for (var i = 0; i < got.Length; i++)
                {
                    if (got[i] != reference[i])
                    {
                        diff++;
                    }
                }
                rounds++;
                if (diff > 0)
                {
                    badRounds++;
                    badValues += diff;
                }
                progress?.Report(new TestProgress("GPU", Math.Min(1, clock.Elapsed / duration), $"Full load, {rounds} checks, {badRounds} with errors"));
            }

            Score = rounds == 0 ? 0 : rounds * 6.0 * Elements * iters / loop.Elapsed.TotalSeconds / 1e9 * 10;
            details.Add($"{rounds} checks of {Elements:N0} results each in {clock.Elapsed.TotalSeconds:0} s.");
            if (badRounds > 0)
            {
                return Done(TestStatus.Fail,
                    $"The graphics card gave wrong results in {badRounds} of {rounds} checks ({badValues:N0} wrong values). It is unstable: remove any GPU overclock or undervolt, check temperatures and power, then test with an older driver.",
                    details, clock);
            }
            if (watch.StopReason is { } hot)
            {
                return Done(TestStatus.Fail, $"Stopped early because the graphics card got too hot ({hot}). Check fans, dust and, on a laptop, that the vents are free.", details, clock);
            }
            if (rounds == 0)
            {
                return Done(TestStatus.Skipped, "Stopped before the first check.", details, clock);
            }
            return Done(TestStatus.Pass, software ? "The test works (software renderer)." : "No errors and no driver reset at full load.", details, clock);
        }
        catch (SharpGenException ex) when (IsDeviceLost(ex.ResultCode.Code) || device is not null && device.DeviceRemovedReason.Failure)
        {
            var reason = device?.DeviceRemovedReason.ToString() ?? ex.ResultCode.ToString();
            details.Add($"Windows reported: {reason}");
            return Done(TestStatus.Fail,
                "The graphics driver stopped responding and was reset during the test. This is the same fault as the black screens in Event Viewer, and now it can be made to happen on demand. Try: clean driver reinstall (DDU), another driver version, no overclock, check power and temperatures.",
                details, clock);
        }
        catch (SharpGenException ex)
        {
            return Done(TestStatus.Skipped, $"The GPU test could not run: {ex.Message}", details, clock);
        }
        finally
        {
            context?.ClearState();
            context?.Dispose();
            device?.Dispose();
            adapter?.Dispose();
        }
    }

    private static bool IsDeviceLost(int hr) => hr is unchecked((int)0x887A0005) or unchecked((int)0x887A0006) or unchecked((int)0x887A0007) or unchecked((int)0x887A0020);

    /// <summary>The real graphics card: NVIDIA or AMD first, then the one with the most video memory.</summary>
    private static (IDXGIAdapter1? Adapter, string Name, bool Software) PickAdapter()
    {
        using var factory = CreateDXGIFactory1<IDXGIFactory1>();
        var found = new List<(IDXGIAdapter1 A, AdapterDescription1 D)>();
        for (uint i = 0; factory.EnumAdapters1(i, out var a).Success; i++)
        {
            var d = a.Description1;
            if ((d.Flags & AdapterFlags.Software) != 0)
            {
                a.Dispose();
                continue;
            }
            found.Add((a, d));
        }
        var best = found
            .OrderByDescending(f => f.D.VendorId is 0x10DE or 0x1002)
            .ThenByDescending(f => (long)f.D.DedicatedVideoMemory)
            .FirstOrDefault();
        foreach (var f in found.Where(f => f.A != best.A))
        {
            f.A.Dispose();
        }
        // "Microsoft Basic Render Driver" is a hardware-flagged software adapter on some VMs.
        if (best.A is null || best.D.VendorId == 0x1414)
        {
            best.A?.Dispose();
            return (null, "software", true);
        }
        return (best.A, best.D.Description, false);
    }

    private static TestResult Done(TestStatus status, string summary, List<string> details, Stopwatch clock) =>
        new("GPU", status, summary, details, clock.Elapsed, []);
}
