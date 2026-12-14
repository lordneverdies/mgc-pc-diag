using Mgc.Diag.Events;

namespace Mgc.Diag.Sources;

/// <summary>Where events come from: the PC's own Event Viewer, or an exported file.</summary>
public interface IEventSource
{
    /// <summary>Events at or after <paramref name="since"/>, in any order.</summary>
    IEnumerable<DiagEvent> Read(DateTimeOffset since, CancellationToken cancel = default);
}

/// <summary>Events from a wevtutil XML export, so a PC's logs can be checked on another machine.</summary>
public sealed class XmlFileEventSource(string path) : IEventSource
{
    public IEnumerable<DiagEvent> Read(DateTimeOffset since, CancellationToken cancel = default)
    {
        using var reader = new StreamReader(path);
        foreach (var e in EventXml.ParseMany(reader))
        {
            cancel.ThrowIfCancellationRequested();
            if (e.Time >= since)
            {
                yield return e;
            }
        }
    }
}
