using System.Runtime.Versioning;
using Crystalfly.Core.Configuration;
using Crystalfly.Core.Models;
using Microsoft.Win32;

namespace Crystalfly.Core.Runtime;

[SupportedOSPlatform("windows")]
internal static class WindowsGameDisplayPreferences
{
    // Unity's standalone Windows PlayerPrefs names use an unsigned djb2-xor suffix.
    internal static string GetValueName(string name)
    {
        uint hash = 5381;
        foreach (var character in name) hash = unchecked(hash * 33 ^ character);
        return $"{name}_h{hash}";
    }

    internal static IReadOnlyDictionary<string, int> GetValues(GameDisplaySettings settings, GameId gameId)
    {
        settings.Validate(gameId);
        if (!settings.Enabled) return new Dictionary<string, int>();
        var values = new Dictionary<string, int>
        {
            ["VidFullscreen"] = settings.WindowMode switch
            {
                GameWindowMode.Windowed => 0,
                GameWindowMode.Fullscreen => 1,
                _ => 2
            },
            ["VidVSync"] = settings.FrameRateMode == GameFrameRateMode.VSync ? 1 : 0,
            ["VidTFR"] = settings.FrameRateMode == GameFrameRateMode.Limited ? settings.FrameRateLimit : -1,
            ["Screenmanager Resolution Width"] = settings.Width,
            ["Screenmanager Resolution Height"] = settings.Height,
            ["Screenmanager Resolution Use Native"] = 0,
            ["Screenmanager Fullscreen mode"] = settings.WindowMode switch
            {
                GameWindowMode.Windowed => 3,
                GameWindowMode.Fullscreen => 0,
                _ => 1
            }
        };
        if (gameId == GameId.HollowKnight)
            values["VidFC"] = settings.FrameRateMode == GameFrameRateMode.Limited ? 1 : 0;
        return values;
    }

    internal static void ApplyToKey(RegistryKey key, GameDisplaySettings settings, GameId gameId)
    {
        var values = GetValues(settings, gameId);
        var previous = values.Keys.Select(GetValueName).ToDictionary(name => name,
            name => (Value: key.GetValue(name), Kind: key.GetValue(name) is null ? RegistryValueKind.Unknown : key.GetValueKind(name)));
        try
        {
            foreach (var (name, value) in values)
                key.SetValue(GetValueName(name), value, RegistryValueKind.DWord);
            key.Flush();
        }
        catch
        {
            foreach (var (name, old) in previous)
            {
                if (old.Value is null) key.DeleteValue(name, throwOnMissingValue: false);
                else key.SetValue(name, old.Value, old.Kind);
            }
            throw;
        }
    }

    internal static void Apply(GameDisplaySettings settings, GameId gameId)
    {
        settings.Validate(gameId);
        if (!settings.Enabled) return;
        using var key = Registry.CurrentUser.CreateSubKey(@"Software\Team Cherry\" + GameDefinition.Get(gameId).LocalLowDirectoryName);
        ApplyToKey(key, settings, gameId);
    }
}
