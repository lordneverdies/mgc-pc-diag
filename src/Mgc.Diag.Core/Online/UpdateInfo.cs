using System.Globalization;
using System.Text.Json;
using Mgc.Diag.Pc;

namespace Mgc.Diag.Online;

public sealed record LatestDriver(string Version, DateOnly? Released, string Url);

/// <summary>A driver or firmware update Windows Update offers for this PC but has not installed.</summary>
public sealed record PendingUpdate(string Title, string Kind, string Provider, DateTimeOffset? Date);

/// <summary>Result of the online checks. A check that could not run has a Problem and no data.</summary>
public sealed record UpdateReport(
    LatestDriver? Nvidia,
    string? NvidiaProblem,
    IReadOnlyList<PendingUpdate> WindowsUpdate,
    string? WindowsUpdateProblem,
    SupportLink Support);

public sealed record SupportLink(string Url, string Label, bool IsDirect);

/// <summary>Reads NVIDIA's driver lookup answer (the service behind nvidia.com/drivers). Not an official API.</summary>
public static class NvidiaFeed
{
    /// <summary>
    /// GeForce RTX 50 series, Windows 10/11 64-bit, DCH, WHQL. One Game Ready driver covers every
    /// GeForce from the GTX 16 series to the RTX 50 series, desktop and laptop, so this gives the
    /// newest version for all of them.
    /// </summary>
    public const string LatestUrl =
        "https://gfwsl.geforce.com/services_toolkit/services/com/nvidia/services/AjaxDriverService.php" +
        "?func=DriverManualLookup&psid=131&osID=57&languageCode=1033&beta=0&isWHQL=1&dltype=-1&dch=1&upCRD=0&sort1=0&numberOfResults=1";

    public static LatestDriver? Parse(string body)
    {
        var start = body.IndexOf('{');
        var end = body.LastIndexOf('}');
        if (start < 0 || end <= start)
        {
            return null;
        }
        try
        {
            using var doc = JsonDocument.Parse(body[start..(end + 1)]);
            if (!doc.RootElement.TryGetProperty("IDS", out var ids) || ids.ValueKind != JsonValueKind.Array || ids.GetArrayLength() == 0)
            {
                return null;
            }
            var info = ids[0].GetProperty("downloadInfo");
            if (Get(info, "Success") != "1" || Get(info, "Version") is not { Length: > 0 } version)
            {
                return null;
            }
            DateOnly? released = DateOnly.TryParseExact(Get(info, "ReleaseDateTime"), "ddd MMM dd, yyyy",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
            return new LatestDriver(version, released, Get(info, "DetailsURL") ?? "https://www.nvidia.com/en-us/drivers/");
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return null;
        }
    }

    private static string? Get(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? Uri.UnescapeDataString(v.GetString()!) : null;

    /// <summary>Negative when <paramref name="a"/> is older than <paramref name="b"/>; dotted numbers, missing parts are 0.</summary>
    public static int CompareVersions(string a, string b)
    {
        static int[] Parts(string v) => v.Split('.').Select(p => int.TryParse(p, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0).ToArray();
        var x = Parts(a);
        var y = Parts(b);
        for (var i = 0; i < Math.Max(x.Length, y.Length); i++)
        {
            var c = (i < x.Length ? x[i] : 0).CompareTo(i < y.Length ? y[i] : 0);
            if (c != 0)
            {
                return c;
            }
        }
        return 0;
    }
}

/// <summary>Where to get BIOS and drivers for this PC. Direct for makers that link by serial number, a search otherwise.</summary>
public static class SupportLinks
{
    private static readonly (string Key, string Domain)[] Makers =
    [
        ("ASUS", "asus.com"), ("Lenovo", "lenovo.com"), ("MSI", "msi.com"), ("Micro-Star", "msi.com"),
        ("HP", "hp.com"), ("Hewlett", "hp.com"), ("Dell", "dell.com"), ("Acer", "acer.com"),
        ("Gigabyte", "gigabyte.com"), ("ASRock", "asrock.com"), ("Razer", "razer.com"), ("Samsung", "samsung.com"),
        ("Medion", "medion.com"), ("Alienware", "dell.com"), ("Microsoft", "microsoft.com"),
    ];

    public static SupportLink For(PcInfo pc)
    {
        var maker = pc.IsLaptop || pc.Board.Length == 0 ? pc.Manufacturer : pc.Board;
        var product = pc.IsLaptop || pc.Board.Length == 0 ? pc.Model : pc.Board;
        var serial = pc.Serial.Trim();
        var validSerial = serial.Length >= 5 && !serial.Contains("O.E.M", StringComparison.OrdinalIgnoreCase)
            && !serial.Contains("Default", StringComparison.OrdinalIgnoreCase) && serial.All(char.IsAsciiLetterOrDigit);

        if (validSerial && maker.Contains("Dell", StringComparison.OrdinalIgnoreCase))
        {
            return new($"https://www.dell.com/support/home/product-support/servicetag/{serial}/drivers", "Dell support page for this PC (by service tag)", true);
        }
        if (validSerial && maker.Contains("Lenovo", StringComparison.OrdinalIgnoreCase))
        {
            return new($"https://pcsupport.lenovo.com/products/{serial}/downloads", "Lenovo support page for this PC (by serial number)", true);
        }

        var domain = Makers.FirstOrDefault(m => maker.Contains(m.Key, StringComparison.OrdinalIgnoreCase)).Domain;
        var query = $"{product} BIOS driver download" + (string.IsNullOrEmpty(domain) ? "" : $" site:{domain}");
        return new("https://www.google.com/search?q=" + Uri.EscapeDataString(query.Trim()),
            $"Search for the {product.Trim()} support page" + (string.IsNullOrEmpty(domain) ? "" : $" on {domain}"), false);
    }
}
