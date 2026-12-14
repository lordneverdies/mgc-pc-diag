namespace Mgc.Diag.Events;

/// <summary>Windows event levels, as Event Viewer numbers them.</summary>
public enum EventLevel
{
    Information = 4,
    Warning = 3,
    Error = 2,
    Critical = 1,
}

/// <summary>
/// One Windows event, reduced to what the checks read. Named event data (Data Name="...") is in
/// <see cref="Data"/>; every data value, named or not, is also in <see cref="Values"/> in order,
/// because some providers (Windows Error Reporting, Application Error) send them unnamed.
/// </summary>
public sealed record DiagEvent(
    string Log,
    string Provider,
    int EventId,
    EventLevel Level,
    DateTimeOffset Time,
    string Computer,
    string Message,
    IReadOnlyDictionary<string, string> Data,
    IReadOnlyList<string> Values)
{
    /// <summary>The value at <paramref name="index"/>, or an empty string.</summary>
    public string Value(int index) => index >= 0 && index < Values.Count ? Values[index] : "";

    /// <summary>The named value, or an empty string.</summary>
    public string Named(string name) => Data.TryGetValue(name, out var v) ? v : "";

    public string ShortSource => $"{ShortProvider(Provider)} {EventId}";

    internal static string ShortProvider(string provider) =>
        provider.StartsWith("Microsoft-Windows-", StringComparison.OrdinalIgnoreCase)
            ? provider["Microsoft-Windows-".Length..]
            : provider;
}
