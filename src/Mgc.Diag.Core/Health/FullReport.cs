using Mgc.Diag.Analysis;
using Mgc.Diag.Checks;
using Mgc.Diag.Online;
using Mgc.Diag.Pc;
using Mgc.Diag.Testing;

namespace Mgc.Diag.Health;

/// <summary>Everything one check found. Any part can be missing when it was not run.</summary>
public sealed record FullReport(
    DateTimeOffset Created,
    PcInfo? Pc,
    ScanReport? Events,
    UpdateReport? Updates,
    IReadOnlyList<SensorReading> Sensors,
    IReadOnlyList<TestResult> Tests,
    IReadOnlyList<CheckSection>? Checks = null)
{
    /// <summary>The extra checks (gaming setup, network, disk health, crash dumps...), never null.</summary>
    public IReadOnlyList<CheckSection> Extra => Checks ?? [];
}
