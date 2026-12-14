using Mgc.Diag.Analysis;
using Mgc.Diag.Events;
using Mgc.Diag.Sources;

namespace Mgc.Diag.Tests;

internal static class Fixture
{
    public static List<DiagEvent> Events(string name) =>
        new XmlFileEventSource(Path.Combine(AppContext.BaseDirectory, "Fixtures", name)).Read(DateTimeOffset.MinValue).ToList();

    public static ScanReport Scan(string name) =>
        new Analyzer().Analyze(Events(name), DateTimeOffset.MinValue, DateTimeOffset.MaxValue);
}
