using System.Text.Json;

namespace Mgc.Diag.Hardware;

/// <summary>The newest published version, from version.json on the downloads branch.</summary>
public sealed record AppRelease(string Version, string Installer, string? Changes);

public static class AppUpdate
{
    public const string VersionUrl = "https://raw.githubusercontent.com/lordneverdies/mgc-pc-diag/downloads/version.json";

    public static string Current => (System.Reflection.Assembly.GetEntryAssembly() ?? typeof(AppUpdate).Assembly).GetName().Version?.ToString(3) ?? "0.0.0";

    /// <summary>The newer version, or null when this one is the newest or the check failed.</summary>
    public static async Task<AppRelease?> NewerAsync(string current, CancellationToken cancel = default)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("mgc-pc-diag/" + current);
            var json = await http.GetStringAsync(VersionUrl, cancel).ConfigureAwait(false);
            var latest = Parse(json);
            return latest is not null && IsNewer(latest.Version, current) ? latest : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null;
        }
    }

    public static AppRelease? Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        return r.TryGetProperty("version", out var v) && v.GetString() is { Length: > 0 } version
            ? new AppRelease(version, r.TryGetProperty("installer", out var i) ? i.GetString() ?? "" : "", r.TryGetProperty("changes", out var c) ? c.GetString() : null)
            : null;
    }

    public static bool IsNewer(string candidate, string current) =>
        Version.TryParse(candidate, out var a) && Version.TryParse(current, out var b) && a > b;
}
