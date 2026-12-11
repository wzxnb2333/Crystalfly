using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Crystalfly.Core.Models;

namespace Crystalfly.App.ViewModels;

internal static partial class SaveFieldCatalog
{
    private sealed record Catalog(
        Dictionary<string, string> Fields,
        Dictionary<string, string> ValueTypes,
        Dictionary<string, Dictionary<string, string>> Values);

    private static readonly Lazy<Catalog> HollowKnight = new(() => Read("HollowKnight"));
    private static readonly Lazy<Catalog> Silksong = new(() => Read("Silksong"));

    internal static void Prewarm(GameId game)
    {
        var lazy = game == GameId.Silksong ? Silksong : HollowKnight;
        if (!lazy.IsValueCreated)
        {
            _ = Task.Run(() => _ = lazy.Value);
        }
    }

    private static Catalog Read(string resource)
    {
        using var stream = typeof(SaveFieldCatalog).Assembly.GetManifestResourceStream($"Crystalfly.SaveFields.{resource}.json")
            ?? throw new InvalidDataException($"Missing save field catalog: {resource}");
        return JsonSerializer.Deserialize<Catalog>(stream, JsonSerializerOptions.Web)
            ?? throw new InvalidDataException($"Empty save field catalog: {resource}");
    }

    private static Catalog For(GameId game) => game == GameId.Silksong ? Silksong.Value : HollowKnight.Value;

    [GeneratedRegex(@"\[([0-9]+)\]", RegexOptions.CultureInvariant)]
    private static partial Regex ArrayIndex();

    public static SaveFieldLocalization.Field? Find(GameId game, string path)
    {
        var field = game == GameId.Silksong ? SilksongSaveFieldLocalization.Find(path) : SaveFieldLocalization.Find(path);
        // Flat player-data exports use the same members as the playerData object.
        var key = path == "sceneName" || path.StartsWith("playerData.", StringComparison.Ordinal)
            || path.StartsWith("sceneData.", StringComparison.Ordinal) ? path : "playerData." + path;
        var catalog = For(game);
        List<object>? positions = null;
        if (key.Contains('['))
        {
            // Quoted JSON property names are literal keys, even if they resemble array indexes.
            if (key.Contains('"') || key.Contains("[]", StringComparison.Ordinal)) return null;
            positions = [];
            key = ArrayIndex().Replace(key, m =>
            {
                if (!int.TryParse(m.Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var i))
                    return m.Value;
                positions.Add((long)i + 1);
                return "[]";
            });
        }
        var valueType = catalog.ValueTypes.GetValueOrDefault(key);
        if (field is not null) return valueType is null ? field : field with { ValueType = valueType };
        if (!catalog.Fields.TryGetValue(key, out var name)) return null;
        if (positions is { Count: > 0 }) name = string.Format(CultureInfo.InvariantCulture, name, positions.ToArray());
        return new(name, ValueType: valueType);
    }

    public static string? ValueName(GameId game, string? valueType, string? value)
    {
        if (valueType is null || string.IsNullOrEmpty(value)) return null;
        return valueType switch
        {
            "field" => Find(game, value)?.Name,
            "charm" => SaveFieldLocalization.CharmName(value),
            "MapZone" or "ExtraRestZones" => SaveArea.ZoneName(game, value, valueType == "ExtraRestZones"),
            _ => For(game).Values.GetValueOrDefault(valueType)?.GetValueOrDefault(
                valueType == "scene" ? value.ToLowerInvariant() : value)
        };
    }
}
