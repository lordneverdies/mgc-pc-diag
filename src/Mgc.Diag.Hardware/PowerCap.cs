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

    /// <summary>When the cap was saved (shown in the window, and proof in a support file).</summary>
    public DateTimeOffset? PowerCapSavedAt { get; init; }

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

    public bool Save()
    {
        try
        {
            Directory.CreateDirectory(CrashLog.Folder);
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, FilePath, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            CrashLog.Write("save settings.json", ex);
            return false;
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
    /// What the Apply button and "mgc-diag powercap --watts" do: set the cap now AND save it, so it is set
    /// again every 15 seconds and after restarts and driver resets. (Before 0.6.1 it was only saved with
    /// "Keep after restart" ticked, so a cap could silently disappear.) A cap at the default clears it.
    /// </summary>
    public static (bool Ok, string Message) Apply(float watts)
    {
        var (ok, message) = Set(watts);
        if (!ok)
        {
            return (false, message);
        }
        var now = Read();
        if (now is not null && Math.Abs(now.Current - now.Default) < 1)
        {
            RemoveStartup();
            return (true, message + " That is the default, so no cap is saved.");
        }
        var w = (int)Math.Round(now?.Current ?? watts);
        var (saved, savedMessage) = InstallStartup(w);
        return (saved, message + " " + savedMessage);
    }

    /// <summary>
    /// Keeps the cap after a restart: it is saved, and set again whenever the program starts with
    /// administrator rights (the window app, or the black box when it starts with Windows). No extra
    /// start-up task of its own.
    /// </summary>
    public static (bool Ok, string Message) InstallStartup(int watts)
    {
        var ok = (UserSettings.Load() with { PowerCapWatts = watts, PowerCapSavedAt = DateTimeOffset.Now }).Save()
            && UserSettings.Load().PowerCapWatts == watts;
        CrashLog.Step(ok ? $"power cap: saved {watts} W" : $"power cap: saving {watts} W FAILED");
        return ok
            ? (true, $"Saved: the {watts} W cap is set again every 15 seconds while this program or the black box runs, and after restarts and driver resets.")
            : (false, "The cap is on now, but it could not be saved to settings.json, so it will be lost after a restart or driver reset.");
    }

    public static (bool Ok, string Message) RemoveStartup()
    {
        var ok = (UserSettings.Load() with { PowerCapWatts = null, PowerCapSavedAt = DateTimeOffset.Now }).Save();
        CrashLog.Step("power cap: saved cap removed");
        return (ok, "No cap is saved any more.");
    }

    public static bool StartupInstalled() => UserSettings.Load().PowerCapWatts is not null;

    private static string HoldFile => Path.Combine(CrashLog.Folder, "power-test-running");

    /// <summary>While the A/B test changes the limit on purpose, nobody sets the saved cap again (also not the black box).</summary>
    public static void Suspend(bool on)
    {
        try
        {
            if (on)
            {
                Directory.CreateDirectory(CrashLog.Folder);
                File.WriteAllText(HoldFile, DateTimeOffset.Now.ToString("O", CultureInfo.InvariantCulture));
            }
            else
            {
                File.Delete(HoldFile);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static bool Suspended()
    {
        try
        {
            return File.Exists(HoldFile) && DateTime.Now - File.GetLastWriteTime(HoldFile) < TimeSpan.FromHours(2);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>One line on whether the cap is on now, and what keeps it on.</summary>
    public static string Status(PowerLimitState? now)
    {
        var saved = UserSettings.Load().PowerCapWatts;
        if (now is null)
        {
            return "";
        }
        var on = now.Current < now.Default - 1;
        var text = on
            ? $"Cap ACTIVE now: {now.Current:0} W ({now.Current / now.Default * 100:0} % of {now.Default:0} W)."
            : $"No cap now: the card may use its full {now.Default:0} W.";
        if (saved is { } w)
        {
            if (on && Math.Abs(now.Current - w) > 1)
            {
                text += $" (Saved cap is {w} W.)";
            }
            else if (!on)
            {
                text += $" A {w} W cap is saved but not set";
                text += SmartReader.IsAdmin() ? "; it will be set in a moment." : ": run as administrator.";
            }
            text += BlackBox.AutostartElevated()
                ? " The black box (starts with Windows, as administrator) keeps it on after restarts and driver resets, even with this window closed."
                : " To keep it on after restarts and driver resets without this window open: run as administrator, then More checks > Black box > tick \"Start with Windows\".";
        }
        return text;
    }

    /// <summary>Sets the saved cap again, when there is one and the program has administrator rights.</summary>
    public static string? ApplySaved()
    {
        if (Suspended() || UserSettings.Load().PowerCapWatts is not { } w || !SmartReader.IsAdmin())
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
