using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Mgc.Diag.Hardware;

/// <summary>
/// A tiny wrapper of the CUDA driver API (nvcuda.dll, installed with every NVIDIA driver). The GPU
/// programs are PTX text, which the driver compiles for the card, so no CUDA toolkit is needed.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class Cuda : IDisposable
{
    private const string Dll = "nvcuda.dll";

    /// <summary>The kernels: mma_stress (tensor cores), vram_fill and vram_check. Checked with ptxas for sm_80, sm_89 and sm_120.</summary>
    internal const string Ptx = """
        .version 7.0
        .target sm_80
        .address_size 64

        // Tensor-core load like AI work: each warp runs chains of half-precision matrix
        // multiply-adds (mma.sync m16n8k16) and writes one checksum per thread.
        .visible .entry mma_stress(
            .param .u64 out,
            .param .u32 iters,
            .param .u32 seed)
        {
            .reg .b32 a<8>;
            .reg .b32 b<4>;
            .reg .f32 c<16>;
            .reg .b32 t, gid, n, s, i, x;
            .reg .u64 p, off;
            .reg .pred more;

            mov.u32 t, %tid.x;
            mov.u32 x, %ntid.x;
            mov.u32 gid, %ctaid.x;
            mad.lo.u32 gid, gid, x, t;
            ld.param.u32 n, [iters];
            ld.param.u32 s, [seed];

            // Small half-precision values near 0.0625 that differ per thread (0x2C00 = 0.0625).
            xor.b32 x, gid, s;
            and.b32 x, x, 63;
            or.b32 a0, x, 0x2C002C00;
            add.u32 a1, a0, 0x00010001;
            add.u32 a2, a0, 0x00020002;
            add.u32 a3, a0, 0x00030003;
            add.u32 a4, a0, 0x00040004;
            add.u32 a5, a0, 0x00050005;
            add.u32 a6, a0, 0x00060006;
            add.u32 a7, a0, 0x00070007;
            xor.b32 b0, a0, 0x00080008;
            xor.b32 b1, a1, 0x00080008;
            xor.b32 b2, a2, 0x00080008;
            xor.b32 b3, a3, 0x00080008;
            mov.f32 c0, 0f00000000;  mov.f32 c1, 0f00000000;  mov.f32 c2, 0f00000000;  mov.f32 c3, 0f00000000;
            mov.f32 c4, 0f00000000;  mov.f32 c5, 0f00000000;  mov.f32 c6, 0f00000000;  mov.f32 c7, 0f00000000;
            mov.f32 c8, 0f00000000;  mov.f32 c9, 0f00000000;  mov.f32 c10, 0f00000000; mov.f32 c11, 0f00000000;
            mov.f32 c12, 0f00000000; mov.f32 c13, 0f00000000; mov.f32 c14, 0f00000000; mov.f32 c15, 0f00000000;
            mov.u32 i, 0;

        LOOP:
            mma.sync.aligned.m16n8k16.row.col.f32.f16.f16.f32 {c0, c1, c2, c3}, {a0, a1, a2, a3}, {b0, b1}, {c0, c1, c2, c3};
            mma.sync.aligned.m16n8k16.row.col.f32.f16.f16.f32 {c4, c5, c6, c7}, {a4, a5, a6, a7}, {b2, b3}, {c4, c5, c6, c7};
            mma.sync.aligned.m16n8k16.row.col.f32.f16.f16.f32 {c8, c9, c10, c11}, {a0, a2, a4, a6}, {b1, b2}, {c8, c9, c10, c11};
            mma.sync.aligned.m16n8k16.row.col.f32.f16.f16.f32 {c12, c13, c14, c15}, {a1, a3, a5, a7}, {b0, b3}, {c12, c13, c14, c15};
            mma.sync.aligned.m16n8k16.row.col.f32.f16.f16.f32 {c0, c1, c2, c3}, {a4, a5, a6, a7}, {b3, b2}, {c0, c1, c2, c3};
            mma.sync.aligned.m16n8k16.row.col.f32.f16.f16.f32 {c4, c5, c6, c7}, {a0, a1, a2, a3}, {b1, b0}, {c4, c5, c6, c7};
            mma.sync.aligned.m16n8k16.row.col.f32.f16.f16.f32 {c8, c9, c10, c11}, {a1, a3, a5, a7}, {b2, b1}, {c8, c9, c10, c11};
            mma.sync.aligned.m16n8k16.row.col.f32.f16.f16.f32 {c12, c13, c14, c15}, {a0, a2, a4, a6}, {b3, b0}, {c12, c13, c14, c15};
            add.u32 i, i, 1;
            setp.lt.u32 more, i, n;
            @more bra LOOP;

            add.f32 c0, c0, c1;   add.f32 c2, c2, c3;   add.f32 c4, c4, c5;   add.f32 c6, c6, c7;
            add.f32 c8, c8, c9;   add.f32 c10, c10, c11; add.f32 c12, c12, c13; add.f32 c14, c14, c15;
            add.f32 c0, c0, c2;   add.f32 c4, c4, c6;   add.f32 c8, c8, c10;  add.f32 c12, c12, c14;
            add.f32 c0, c0, c4;   add.f32 c8, c8, c12;  add.f32 c0, c0, c8;

            ld.param.u64 p, [out];
            cvta.to.global.u64 p, p;
            mul.wide.u32 off, gid, 4;
            add.u64 p, p, off;
            st.global.f32 [p], c0;
            ret;
        }

        // Video memory test: fill every 32-bit word with a pattern from its index and a seed.
        .visible .entry vram_fill(.param .u64 buf, .param .u64 words, .param .u32 seed)
        {
            .reg .u64 p, base, idx, nw, stride, off;
            .reg .b32 v, lo, s;
            .reg .pred more;
            .reg .b32 t, b, d, g;
            ld.param.u64 base, [buf];
            cvta.to.global.u64 base, base;
            ld.param.u64 nw, [words];
            ld.param.u32 s, [seed];
            mov.u32 t, %tid.x;  mov.u32 b, %ctaid.x;  mov.u32 d, %ntid.x;  mov.u32 g, %nctaid.x;
            mad.lo.u32 t, b, d, t;
            cvt.u64.u32 idx, t;
            mul.wide.u32 stride, d, g;
            setp.lt.u64 more, idx, nw;
            @!more bra DONE;
        FILL:
            cvt.u32.u64 lo, idx;
            mul.lo.u32 v, lo, 0x9E3779B1;
            xor.b32 v, v, s;
            shf.l.wrap.b32 v, v, v, 13;
            mul.wide.u32 off, lo, 4;
            shr.u64 p, idx, 32;
            shl.b64 p, p, 34;
            add.u64 off, off, p;
            add.u64 p, base, off;
            st.global.u32 [p], v;
            add.u64 idx, idx, stride;
            setp.lt.u64 more, idx, nw;
            @more bra FILL;
        DONE:
            ret;
        }

        // Reads every word back and counts the ones that changed; keeps the first bad index.
        .visible .entry vram_check(.param .u64 buf, .param .u64 words, .param .u32 seed, .param .u64 result)
        {
            .reg .u64 p, base, idx, nw, stride, off, res, res2;
            .reg .b32 v, got, lo, s, old;
            .reg .pred more, bad;
            .reg .b32 t, b, d, g;
            ld.param.u64 base, [buf];
            cvta.to.global.u64 base, base;
            ld.param.u64 nw, [words];
            ld.param.u32 s, [seed];
            ld.param.u64 res, [result];
            cvta.to.global.u64 res, res;
            add.u64 res2, res, 8;
            mov.u32 t, %tid.x;  mov.u32 b, %ctaid.x;  mov.u32 d, %ntid.x;  mov.u32 g, %nctaid.x;
            mad.lo.u32 t, b, d, t;
            cvt.u64.u32 idx, t;
            mul.wide.u32 stride, d, g;
            setp.lt.u64 more, idx, nw;
            @!more bra DONE;
        CHECK:
            cvt.u32.u64 lo, idx;
            mul.lo.u32 v, lo, 0x9E3779B1;
            xor.b32 v, v, s;
            shf.l.wrap.b32 v, v, v, 13;
            mul.wide.u32 off, lo, 4;
            shr.u64 p, idx, 32;
            shl.b64 p, p, 34;
            add.u64 off, off, p;
            add.u64 p, base, off;
            ld.global.cg.u32 got, [p];
            setp.ne.u32 bad, got, v;
            @bad atom.global.add.u32 old, [res], 1;
            @bad atom.global.min.u64 off, [res2], idx;
            add.u64 idx, idx, stride;
            setp.lt.u64 more, idx, nw;
            @more bra CHECK;
        DONE:
            ret;
        }
        """;

    private IntPtr _ctx;
    private IntPtr _module;

    public string Name { get; }
    public int Multiprocessors { get; }
    public int Major { get; }

    private Cuda(IntPtr ctx, IntPtr module, string name, int sms, int major)
    {
        _ctx = ctx;
        _module = module;
        Name = name;
        Multiprocessors = sms;
        Major = major;
    }

    /// <summary>Opens the NVIDIA card (the one whose name contains <paramref name="preferName"/>, else the first). Null when CUDA is not available.</summary>
    public static Cuda? Open(string? preferName, out string problem)
    {
        problem = "";
        try
        {
            CrashLog.Step("CUDA: start");
            var r = cuInit(0);
            if (r != 0)
            {
                problem = $"CUDA did not start (error {r}).";
                return null;
            }
            cuDeviceGetCount(out var count);
            int chosen = -1;
            string chosenName = "";
            for (var i = 0; i < count; i++)
            {
                cuDeviceGet(out var dev, i);
                var buf = new byte[128];
                cuDeviceGetName(buf, buf.Length, dev);
                var name = Encoding.ASCII.GetString(buf).TrimEnd('\0');
                if (chosen < 0 || preferName is not null && name.Contains(preferName.Replace("NVIDIA ", "", StringComparison.Ordinal), StringComparison.OrdinalIgnoreCase))
                {
                    chosen = dev;
                    chosenName = name;
                }
            }
            if (chosen < 0)
            {
                problem = "No CUDA graphics card found.";
                return null;
            }
            cuDeviceGetAttribute(out var sms, 16, chosen);   // multiprocessor count
            cuDeviceGetAttribute(out var major, 75, chosen); // compute capability
            if (major < 8)
            {
                problem = "The card is too old for this test (needs RTX 30 or newer).";
                return null;
            }
            CrashLog.Step($"CUDA: card {chosenName}, compute {major}.x, {sms} multiprocessors; creating context");
            Check(cuCtxCreate_v2(out var ctx, 0, chosen), "create context");
            var image = Encoding.ASCII.GetBytes(Ptx + "\0");
            var lr = cuModuleLoadData(out var module, image);
            CrashLog.Step($"CUDA: test program loaded, result {lr}");
            if (lr != 0)
            {
                cuCtxDestroy_v2(ctx);
                problem = $"The driver could not load the test program (CUDA error {lr}).";
                return null;
            }
            return new Cuda(ctx, module, chosenName, sms, major);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or CudaException)
        {
            problem = ex is CudaException ? ex.Message : "No NVIDIA driver with CUDA on this PC.";
            return null;
        }
    }

    public IntPtr Function(string name)
    {
        Check(cuModuleGetFunction(out var f, _module, name), "find " + name);
        return f;
    }

    public ulong Alloc(long bytes)
    {
        var r = cuMemAlloc_v2(out var p, (nuint)bytes);
        return r == 0 ? p : 0;
    }

    public void Free(ulong p)
    {
        if (p != 0)
        {
            cuMemFree_v2(p);
        }
    }

    public (long Free, long Total) MemInfo()
    {
        cuMemGetInfo_v2(out var free, out var total);
        return ((long)free, (long)total);
    }

    /// <summary>Starts a kernel; parameters are 64-bit or 32-bit values passed as boxed ulong/uint.</summary>
    public unsafe int Launch(IntPtr function, int blocks, int threads, params object[] args)
    {
        var values = stackalloc ulong[args.Length];
        var pointers = stackalloc IntPtr[args.Length];
        for (var i = 0; i < args.Length; i++)
        {
            values[i] = args[i] switch
            {
                ulong u => u,
                uint u => u,
                long l => (ulong)l,
                int n => (uint)n,
                _ => throw new ArgumentException("bad kernel argument"),
            };
            pointers[i] = (IntPtr)(&values[i]);
        }
        return cuLaunchKernel(function, (uint)blocks, 1, 1, (uint)threads, 1, 1, 0, IntPtr.Zero, (IntPtr)pointers, IntPtr.Zero);
    }

    public int Synchronize() => cuCtxSynchronize();

    public unsafe int CopyToHost<T>(T[] target, ulong source) where T : unmanaged
    {
        fixed (T* p = target)
        {
            return cuMemcpyDtoH_v2((IntPtr)p, source, (nuint)(target.Length * sizeof(T)));
        }
    }

    public unsafe int CopyToDevice<T>(ulong target, T[] source) where T : unmanaged
    {
        fixed (T* p = source)
        {
            return cuMemcpyHtoD_v2(target, (IntPtr)p, (nuint)(source.Length * sizeof(T)));
        }
    }

    /// <summary>Errors that mean the card itself failed or was reset, not a mistake in the test.</summary>
    public static bool IsDeviceFailure(int code) => code is 700 or 702 or 714 or 715 or 719 or 999 or 2 or 46;

    public static string Describe(int code) => code switch
    {
        700 => "illegal memory access (the card returned garbage)",
        702 => "the job timed out (Windows reset the card)",
        714 or 715 => "hardware stack or instruction error on the card",
        719 => "the job failed on the card (usually a driver reset)",
        999 => "unknown error (the driver was reset)",
        2 => "out of memory",
        46 => "the card is busy or unavailable",
        _ => $"CUDA error {code}",
    };

    private static void Check(int r, string what)
    {
        if (r != 0)
        {
            throw new CudaException($"CUDA could not {what} (error {r}).");
        }
    }

    public void Dispose()
    {
        if (_ctx != IntPtr.Zero)
        {
            cuCtxDestroy_v2(_ctx);
            _ctx = IntPtr.Zero;
        }
    }

    public sealed class CudaException(string message) : Exception(message);

    [DllImport(Dll)] private static extern int cuInit(uint flags);
    [DllImport(Dll)] private static extern int cuDeviceGetCount(out int count);
    [DllImport(Dll)] private static extern int cuDeviceGet(out int device, int ordinal);
    [DllImport(Dll)] private static extern int cuDeviceGetName(byte[] name, int length, int device);
    [DllImport(Dll)] private static extern int cuDeviceGetAttribute(out int value, int attribute, int device);
    [DllImport(Dll)] private static extern int cuCtxCreate_v2(out IntPtr ctx, uint flags, int device);
    [DllImport(Dll)] private static extern int cuCtxDestroy_v2(IntPtr ctx);
    [DllImport(Dll)] private static extern int cuCtxSynchronize();
    [DllImport(Dll)] private static extern int cuModuleLoadData(out IntPtr module, byte[] image);
    [DllImport(Dll, CharSet = CharSet.Ansi)] private static extern int cuModuleGetFunction(out IntPtr function, IntPtr module, string name);
    [DllImport(Dll)] private static extern int cuMemAlloc_v2(out ulong pointer, nuint bytes);
    [DllImport(Dll)] private static extern int cuMemFree_v2(ulong pointer);
    [DllImport(Dll)] private static extern int cuMemGetInfo_v2(out nuint free, out nuint total);
    [DllImport(Dll)] private static extern int cuMemcpyDtoH_v2(IntPtr target, ulong source, nuint bytes);
    [DllImport(Dll)] private static extern int cuMemcpyHtoD_v2(ulong target, IntPtr source, nuint bytes);
    [DllImport(Dll)] private static extern int cuLaunchKernel(IntPtr f, uint gx, uint gy, uint gz, uint bx, uint by, uint bz, uint shared, IntPtr stream, IntPtr parameters, IntPtr extra);
}
