using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json;

namespace Mgc.Diag.Hardware;

/// <summary>Things the user tells the program that it cannot read itself, kept between runs.</summary>
public sealed record UserSettings
{
    /// <summary>The power supply's rated watts (Windows cannot read it).</summary>
    public int? PsuWatts { get; init; }

    public string? PsuName { get; init; }

    /// <summary>The graphics card power cap to apply when Windows starts, in watts.</summary>
    public int? PowerCapWatts { get; init; }

    private static string FilePath => Path.Combine(CrashLog.Folder, "settings.json");

    public static UserSettings Load()
    {
        try
        {
            return File.Exists(FilePath) ? JsonSerializer.Deserialize<UserSettings>(File.ReadAllText(FilePath)) ?? new() : new();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new();
        }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(CrashLog.Folder);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>The NVIDIA power limit: read it, cap it, put it back, and optionally re-apply it at every Windows start.</summary>
public sealed record PowerLimitState(string Card, float Current, float Default, float Min, float Max);

[SupportedOSPlatform("windows")]
public static class PowerCap
{
    /// <summary>The card's power limits, or null without an NVIDIA card.</summary>
    public static PowerLimitState? Read()
    {
        using var nvml = Nvml.Open();
        return nvml?.PowerLimits() is { } l ? new PowerLimitState(nvml.Name, l.Current, l.Default, l.Min, l.Max) : null;
    }

    /// <summary>Sets the power limit in watts (clamped to what the card allows). Needs administrator rights.</summary>
    public static (bool Ok, string Message) Set(float watts)
    {
        if (!SmartReader.IsAdmin())
        {
            return (false, "Changing the power limit needs administrator rights: click \"Restart as administrator\".");
        }
        using var nvml = Nvml.Open();
        if (nvml?.PowerLimits() is not { } l)
        {
            return (false, "No NVIDIA graphics card with an adjustable power limit was found.");
        }
        var target = Math.Clamp(watts, l.Min, l.Max);
        CrashLog.Step($"power cap: {l.Current:0} W -> {target:0} W");
        var r = nvml.SetPowerLimit(target);
        return r == 0
            ? (true, string.Create(CultureInfo.InvariantCulture, $"Power limit set to {target:0} W ({target / l.Default * 100:0} % of the default {l.Default:0} W)."))
            : (false, $"The NVIDIA driver refused the new limit (error {r}).");
    }

    /// <summary>Back to the card's default limit.</summary>
    public static (bool Ok, string Message) Restore()
    {
        var state = Read();
        return state is null ? (false, "No NVIDIA graphics card found.") : Set(state.Default);
    }

    /// <summary>
    /// Keeps the cap after a restart: it is saved, and set again whenever the program starts with
    /// administrator rights (the window app, or the black box when it starts with Windows). No extra
    /// start-up task of its own.
    /// </summary>
    public static (bool Ok, string Message) InstallStartup(int watts)
    {
        (UserSettings.Load() with { PowerCapWatts = watts }).Save();
        return (true, $"The {watts} W cap is saved. After a restart it is set again when this program starts as administrator, or when the black box starts with Windows.");
    }

    public static (bool Ok, string Message) RemoveStartup()
    {
        (UserSettings.Load() with { PowerCapWatts = null }).Save();
        return (true, "The cap is no longer kept after a restart.");
    }

    public static bool StartupInstalled() => UserSettings.Load().PowerCapWatts is not null;

    /// <summary>Sets the saved cap again, when there is one and the program has administrator rights.</summary>
    public static string? ApplySaved()
    {
        if (UserSettings.Load().PowerCapWatts is not { } w || !SmartReader.IsAdmin())
        {
            return null;
        }
        var state = Read();
        if (state is null || Math.Abs(state.Current - w) < 1)
        {
            return null;
        }
        var (_, message) = Set(w);
        CrashLog.Step("saved power cap: " + message);
        return message;
    }
}
