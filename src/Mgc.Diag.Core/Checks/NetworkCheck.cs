using System.Globalization;

namespace Mgc.Diag.Checks;

/// <summary>Ping results to one host. Null round-trip = no answer.</summary>
public sealed record PingRun(string Target, string Label, IReadOnlyList<double?> RoundTripsMs)
{
    public int Sent => RoundTripsMs.Count;
    public int Lost => RoundTripsMs.Count(r => r is null);
    public double LossPercent => Sent == 0 ? 0 : 100.0 * Lost / Sent;
    public double? Average => RoundTripsMs.Where(r => r is not null).Select(r => r!.Value).DefaultIfEmpty().Average() is var a && Lost < Sent ? a : null;
    public double? Max => Lost < Sent ? RoundTripsMs.Where(r => r is not null).Max() : null;

    /// <summary>Jitter: the average change between one answer and the next.</summary>
    public double? Jitter
    {
        get
        {
            var ok = RoundTripsMs.Where(r => r is not null).Select(r => r!.Value).ToList();
            return ok.Count < 2 ? null : ok.Zip(ok.Skip(1), (a, b) => Math.Abs(b - a)).Average();
        }
    }
}

public sealed record AdapterFacts(string Name, string Kind, long SpeedBitsPerSecond, string? Gateway);

public sealed record NetworkFacts(bool IsLaptop, IReadOnlyList<AdapterFacts> Adapters, IReadOnlyList<PingRun> Pings, IReadOnlyList<(string Host, double? Ms)> Dns);

public static class NetworkCheck
{
    public static CheckSection Evaluate(NetworkFacts f)
    {
        var items = new List<CheckItem>();
        var notes = new List<string>();
        if (f.Adapters.Count == 0)
        {
            items.Add(new CheckItem("Connection", "no network connection", CheckState.Problem, "Connect a network cable or Wi-Fi."));
        }
        foreach (var a in f.Adapters)
        {
            var mbps = a.SpeedBitsPerSecond / 1_000_000;
            var wifi = a.Kind == "Wi-Fi";
            var state = CheckState.Ok;
            string? advice = null;
            if (!wifi && mbps is > 0 and < 1000)
            {
                state = CheckState.Warning;
                advice = $"The cable link runs at {mbps} Mbps instead of 1 Gbps. Usually a damaged cable or a cable with only 4 wires: replace the cable, try another switch port.";
            }
            else if (wifi && !f.IsLaptop)
            {
                state = CheckState.Warning;
                advice = "This desktop is on Wi-Fi. A network cable gives lower and steadier ping for online games.";
            }
            items.Add(new CheckItem($"Adapter {a.Name}", $"{a.Kind}, {(mbps >= 1000 ? $"{mbps / 1000.0:0.#} Gbps" : $"{mbps} Mbps")}", state, advice));
        }
        // When nothing answers ping but name lookups work, the network blocks ping; that is not a fault.
        var pingBlocked = f.Pings.Count > 0 && f.Pings.All(p => p.Lost == p.Sent) && f.Dns.Any(d => d.Ms is not null);
        if (pingBlocked)
        {
            notes.Add("Nothing answered ping, but the internet works (name lookups succeed), so this network blocks ping. Ping, jitter and loss could not be measured here.");
        }
        foreach (var p in f.Pings)
        {
            if (p.Lost == p.Sent)
            {
                var quiet = pingBlocked || p.Label == "router";
                items.Add(new CheckItem($"Ping {p.Label}", "no answer", quiet ? CheckState.Info : CheckState.Warning,
                    quiet ? null : "No answer. Either the internet is down or ping is blocked on this network."));
                continue;
            }
            var bad = p.LossPercent >= 5 || (p.Jitter ?? 0) >= 15 || (p.Label == "router" && (p.Average ?? 0) >= 10);
            var meh = p.LossPercent > 0 || (p.Jitter ?? 0) >= 5 || (p.Label != "router" && (p.Average ?? 0) >= 60);
            items.Add(new CheckItem($"Ping {p.Label}",
                string.Create(CultureInfo.InvariantCulture, $"{p.Average:0} ms average, {p.Max:0} ms worst, jitter {p.Jitter ?? 0:0.0} ms, {p.LossPercent:0}% lost"),
                bad ? CheckState.Problem : meh ? CheckState.Warning : CheckState.Ok,
                bad || meh ? (p.Label == "router"
                    ? "Slow or unsteady connection to your own router: Wi-Fi interference, a bad cable, or the router itself. Try a cable and restart the router."
                    : "Unsteady connection to the internet. If the router ping is fine, the problem is with the internet provider or the line.") : null));
        }
        foreach (var (host, ms) in f.Dns)
        {
            items.Add(new CheckItem($"Name lookup {host}", ms is { } m ? $"{m:0} ms" : "failed", ms is null ? CheckState.Warning : ms > 150 ? CheckState.Warning : CheckState.Ok,
                ms is null || ms > 150 ? "Slow or failing DNS. Try setting DNS to 1.1.1.1 and 8.8.8.8 in the adapter settings." : null));
        }
        notes.Add("Jitter is how much the ping jumps around. Under 5 ms is good for online games.");
        return new CheckSection("network", "Network", items, notes);
    }
}
