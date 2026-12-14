using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.Versioning;
using Mgc.Diag.Checks;

namespace Mgc.Diag.Hardware;

/// <summary>Measures the network: adapters, ping and jitter to the router and the internet, DNS.</summary>
[SupportedOSPlatform("windows")]
public static class NetworkReader
{
    public static async Task<CheckSection> CheckAsync(bool isLaptop, int pings = 20, CancellationToken cancel = default)
    {
        var adapters = new List<AdapterFacts>();
        string? gateway = null;
        foreach (var n in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (n.OperationalStatus != OperationalStatus.Up || n.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
            {
                continue;
            }
            var gw = n.GetIPProperties().GatewayAddresses.Select(g => g.Address).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !a.Equals(IPAddress.Any));
            if (gw is null)
            {
                continue; // virtual adapters (Hyper-V, VPN without route) have no gateway
            }
            gateway ??= gw.ToString();
            var kind = n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ? "Wi-Fi" : n.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet ? "Cable" : n.NetworkInterfaceType.ToString();
            adapters.Add(new AdapterFacts(n.Description, kind, n.Speed, gw.ToString()));
        }

        var targets = new List<(string Host, string Label)>();
        if (gateway is not null)
        {
            targets.Add((gateway, "router"));
        }
        targets.Add(("1.1.1.1", "internet (1.1.1.1)"));
        targets.Add(("8.8.8.8", "internet (8.8.8.8)"));
        var runs = await Task.WhenAll(targets.Select(t => PingAsync(t.Host, t.Label, pings, cancel))).ConfigureAwait(false);

        var dns = new List<(string, double?)>();
        foreach (var host in new[] { "www.google.com", "www.microsoft.com" })
        {
            var sw = Stopwatch.StartNew();
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                timeout.CancelAfter(3000);
                await Dns.GetHostAddressesAsync(host, timeout.Token).ConfigureAwait(false);
                dns.Add((host, sw.Elapsed.TotalMilliseconds));
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException)
            {
                dns.Add((host, null));
            }
        }
        return NetworkCheck.Evaluate(new NetworkFacts(isLaptop, adapters, runs, dns));
    }

    private static async Task<PingRun> PingAsync(string host, string label, int count, CancellationToken cancel)
    {
        var list = new List<double?>();
        using var ping = new Ping();
        for (var i = 0; i < count && !cancel.IsCancellationRequested; i++)
        {
            try
            {
                var reply = await ping.SendPingAsync(host, 1000).ConfigureAwait(false);
                list.Add(reply.Status == IPStatus.Success ? reply.RoundtripTime : null);
            }
            catch (PingException)
            {
                list.Add(null);
            }
            await Task.Delay(200, CancellationToken.None).ConfigureAwait(false);
        }
        return new PingRun(host, label, list);
    }
}
