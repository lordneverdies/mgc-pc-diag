using System.Diagnostics;
using System.Runtime.Versioning;
using Mgc.Diag.Checks;

namespace Mgc.Diag.Hardware;

/// <summary>Runs nvidia-smi, which every NVIDIA driver installs.</summary>
[SupportedOSPlatform("windows")]
public static class NvidiaSmiReader
{
    /// <summary>Readings taken during the last GPU test, for the GPU limits check.</summary>
    public static IReadOnlyList<NvidiaSample> LastUnderLoad { get; set; } = [];

    public static string? Find()
    {
        string[] places =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "nvidia-smi.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NVIDIA Corporation", "NVSMI", "nvidia-smi.exe"),
        ];
        return places.FirstOrDefault(File.Exists);
    }

    public static string? Run(string args, int timeoutMs = 8000)
    {
        var exe = Find();
        if (exe is null)
        {
            return null;
        }
        try
        {
            using var p = Process.Start(new ProcessStartInfo(exe, args)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (p is null)
            {
                return null;
            }
            var output = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(timeoutMs))
            {
                p.Kill();
                return null;
            }
            return p.ExitCode == 0 ? output.Result : null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return null;
        }
    }

    public static IReadOnlyList<NvidiaGpuState> Query() => Run("-q") is { } text ? NvidiaSmi.ParseQuery(text) : [];

    public static NvidiaSample? Sample()
    {
        var text = Run($"--query-gpu={NvidiaSmi.SampleQuery} --format=csv,noheader,nounits", 4000);
        var line = text?.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return line is null ? null : NvidiaSmi.ParseSample(line, DateTimeOffset.Now);
    }

    /// <summary>Takes a reading every <paramref name="every"/> until cancelled.</summary>
    public static async Task<List<NvidiaSample>> SampleUntilAsync(TimeSpan every, CancellationToken stop)
    {
        var list = new List<NvidiaSample>();
        if (Find() is null)
        {
            return list;
        }
        while (!stop.IsCancellationRequested)
        {
            if (await Task.Run(Sample, CancellationToken.None).ConfigureAwait(false) is { } s)
            {
                list.Add(s);
            }
            try
            {
                await Task.Delay(every, stop).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
        return list;
    }

    public static CheckSection? Check()
    {
        if (Find() is null)
        {
            return null; // no NVIDIA card
        }
        var gpus = Query();
        return gpus.Count == 0
            ? CheckSection.Failed("gpu_link", "Graphics card limits and PCIe link (NVIDIA)", "nvidia-smi did not answer.")
            : NvidiaSmi.Evaluate(gpus, LastUnderLoad.Count > 0 ? LastUnderLoad : null);
    }
}
