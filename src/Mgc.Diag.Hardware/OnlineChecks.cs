using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Mgc.Diag.Online;
using Mgc.Diag.Pc;

namespace Mgc.Diag.Hardware;

/// <summary>Checks online for newer drivers and firmware. Reports only; installs nothing.</summary>
[SupportedOSPlatform("windows")]
public static class OnlineChecks
{
    public static async Task<UpdateReport> RunAsync(PcInfo pc, CancellationToken cancel = default)
    {
        var nvidiaTask = pc.Gpus.Any(g => g.IsNvidia) ? NvidiaAsync(cancel) : Task.FromResult<(LatestDriver?, string?)>((null, null));
        var wuTask = Task.Run(WindowsUpdate, cancel).WaitAsync(TimeSpan.FromMinutes(3), cancel);

        var (nvidia, nvidiaProblem) = await nvidiaTask.ConfigureAwait(false);
        IReadOnlyList<PendingUpdate> wu = [];
        string? wuProblem = null;
        try
        {
            (wu, wuProblem) = await wuTask.ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            wuProblem = "Windows Update did not answer within 3 minutes.";
        }
        return new UpdateReport(nvidia, nvidiaProblem, wu, wuProblem, SupportLinks.For(pc));
    }

    public static async Task<(LatestDriver?, string?)> NvidiaAsync(CancellationToken cancel = default)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("mgc-pc-diag/0.2");
            var body = await http.GetStringAsync(NvidiaFeed.LatestUrl, cancel).ConfigureAwait(false);
            return NvidiaFeed.Parse(body) is { } latest ? (latest, null) : (null, "NVIDIA's answer could not be read (their site may have changed).");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return (null, "Could not reach NVIDIA: " + ex.Message);
        }
    }

    /// <summary>
    /// Asks Windows Update (the Windows Update Agent, as Settings does) for driver and firmware updates
    /// that are offered but not installed. Firmware updates include BIOS updates on many laptops.
    /// </summary>
    public static (IReadOnlyList<PendingUpdate>, string?) WindowsUpdate()
    {
        try
        {
            var type = Type.GetTypeFromProgID("Microsoft.Update.Session");
            if (type is null)
            {
                return ([], "Windows Update is not available on this PC.");
            }
            dynamic session = Activator.CreateInstance(type)!;
            session.ClientApplicationID = "MGC PC Diagnostics";
            dynamic searcher = session.CreateUpdateSearcher();
            searcher.Online = true;
            dynamic result = searcher.Search("IsInstalled=0 and Type='Driver' and IsHidden=0");
            var list = new List<PendingUpdate>();
            int count = result.Updates.Count;
            for (var i = 0; i < count; i++)
            {
                dynamic u = result.Updates.Item(i);
                string title = u.Title ?? "";
                string kind = SafeString(() => u.DriverClass);
                string provider = SafeString(() => u.DriverProvider);
                DateTimeOffset? date = null;
                try
                {
                    date = new DateTimeOffset((DateTime)u.DriverVerDate);
                }
                catch (Exception ex) when (ex is COMException or InvalidCastException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException or ArgumentOutOfRangeException)
                {
                    // no date
                }
                list.Add(new PendingUpdate(title, kind.Length > 0 ? kind : "Driver", provider, date));
            }
            return (list, null);
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException or InvalidCastException)
        {
            return ([], "Windows Update could not be checked: " + ex.Message);
        }
    }

    private static string SafeString(Func<object?> get)
    {
        try
        {
            return get()?.ToString() ?? "";
        }
        catch (Exception ex) when (ex is COMException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        {
            return "";
        }
    }
}
