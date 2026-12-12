using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Crystalfly.Core.Saves;

/// <summary>
/// A single flattened key-value entry from a save game JSON document.
/// </summary>
public sealed record SaveEntry(string Path, string Value, string Kind)
{
    public const string KindString = "string";
    public const string KindNumber = "number";
    public const string KindBoolean = "boolean";
    public const string KindNull = "null";
}

/// <summary>
/// Flattens and rebuilds Hollow Knight save JSON for editing in a tabular UI.
/// </summary>
public static class SaveGameEditor
{
    private static readonly JsonSerializerOptions CompactOptions = new() { WriteIndented = false };
    private static readonly char[] SpecialKeyChars = ['.', '[', ']', '\\', '"'];
    private static readonly char[] PathStopChars = ['.', '['];

    public static IReadOnlyList<SaveEntry> Flatten(string json)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("Save data is not valid JSON.", exception);
        }

        using (document)
        {
            if (document.RootElement.ValueKind == JsonValueKind.Null)
            {
                throw new InvalidDataException("Save data is not valid JSON.");
            }
            var entries = new List<SaveEntry>(256);
            FlattenElement(document.RootElement, string.Empty, entries);
            return entries;
        }
    }

    public static string Rebuild(string originalJson, IReadOnlyList<SaveEntry> entries)
    {
        var node = JsonNode.Parse(originalJson)
            ?? throw new InvalidDataException("Save data is not valid JSON.");
        for (var i = 0; i < entries.Count; i++)
        {
            if (entries[i].Kind == SaveEntry.KindNull && !string.IsNullOrEmpty(entries[i].Value))
                throw new FormatException("A null save field cannot accept text.");
            SetByPath(node, entries[i]);
        }

        return node.ToJsonString(CompactOptions);
    }

    private static void FlattenElement(JsonElement element, string prefix, List<SaveEntry> entries)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    var path = PropertyPath(prefix, property.Name);
                    if (property.Value.ValueKind == JsonValueKind.Null)
                    {
                        entries.Add(new SaveEntry(path, string.Empty, SaveEntry.KindNull));
                    }
                    else
                    {
                        FlattenElement(property.Value, path, entries);
                    }
                }
                break;
            case JsonValueKind.Array:
                var index = 0;
                foreach (var item in element.EnumerateArray())
                {
                    var path = $"{prefix}[{index}]";
                    if (item.ValueKind == JsonValueKind.Null)
                    {
                        entries.Add(new SaveEntry(path, string.Empty, SaveEntry.KindNull));
                    }
                    else
                    {
                        FlattenElement(item, path, entries);
                    }
                    index++;
                }
                break;
            case JsonValueKind.True:
                entries.Add(new SaveEntry(prefix, "true", SaveEntry.KindBoolean));
                break;
            case JsonValueKind.False:
                entries.Add(new SaveEntry(prefix, "false", SaveEntry.KindBoolean));
                break;
            case JsonValueKind.Number:
                entries.Add(new SaveEntry(prefix, element.GetRawText(), SaveEntry.KindNumber));
                break;
            case JsonValueKind.String:
                entries.Add(new SaveEntry(prefix, element.GetString() ?? string.Empty, SaveEntry.KindString));
                break;
            case JsonValueKind.Null:
                entries.Add(new SaveEntry(prefix, string.Empty, SaveEntry.KindNull));
                break;
        }
    }

    private static void SetByPath(JsonNode root, SaveEntry entry)
    {
        var path = entry.Path;
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        JsonNode? current = root;
        var i = 0;
        while (true)
        {
            var segment = ReadNextSegment(path, ref i);
            if (!segment.HasValue)
            {
                return;
            }
            if (i >= path.Length)
            {
                if (segment.IsIndex)
                {
                    if (current is JsonArray arr && (uint)segment.Index < (uint)arr.Count)
                    {
                        var existing = arr[segment.Index];
                        if (!MatchesExisting(existing, entry))
                        {
                            arr[segment.Index] = CreateJsonNode(entry);
                        }
                    }
                }
                else
                {
                    if (current is JsonObject obj && obj.TryGetPropertyValue(segment.Key!, out var existing))
                    {
                        if (!MatchesExisting(existing, entry))
                        {
                            obj[segment.Key!] = CreateJsonNode(entry);
                        }
                    }
                }
                return;
            }

            if (segment.IsIndex)
            {
                current = current is JsonArray arr && (uint)segment.Index < (uint)arr.Count
                    ? arr[segment.Index]
                    : null;
            }
            else
            {
                current = current is JsonObject obj && obj.TryGetPropertyValue(segment.Key!, out var next)
                    ? next
                    : null;
            }
            if (current is null)
            {
                return;
            }
        }
    }

    private static bool MatchesExisting(JsonNode? existing, SaveEntry entry)
    {
        if (entry.Kind == SaveEntry.KindNull)
        {
            return existing is null;
        }
        if (existing is not JsonValue value)
        {
            return false;
        }
        return entry.Kind switch
        {
            SaveEntry.KindBoolean => value.TryGetValue<bool>(out var boolVal)
                && string.Equals(boolVal ? "true" : "false", entry.Value, StringComparison.Ordinal),
            SaveEntry.KindNumber => value.GetValueKind() == JsonValueKind.Number
                && string.Equals(value.ToJsonString(), entry.Value, StringComparison.Ordinal),
            _ => value.GetValueKind() == JsonValueKind.String
                && value.TryGetValue<string>(out var strVal)
                && string.Equals(strVal, entry.Value, StringComparison.Ordinal)
        };
    }

    private static JsonNode? CreateJsonNode(SaveEntry entry) => entry.Kind switch
    {
        SaveEntry.KindNull => null,
        SaveEntry.KindBoolean => JsonValue.Create(bool.Parse(entry.Value)),
        SaveEntry.KindNumber => ParseNumber(entry.Value),
        _ => JsonValue.Create(entry.Value)
    };

    private static JsonNode ParseNumber(string value)
    {
        try
        {
            var node = JsonNode.Parse(value);
            if (node?.GetValueKind() == JsonValueKind.Number)
            {
                return node;
            }
        }
        catch (JsonException exception)
        {
            throw new FormatException("Save number must be a valid JSON number.", exception);
        }

        throw new FormatException("Save number must be a valid JSON number.");
    }

    private static string PropertyPath(string prefix, string key) =>
        key.Length == 0 || key.IndexOfAny(SpecialKeyChars) >= 0
            ? $"{prefix}[{JsonSerializer.Serialize(key)}]"
            : prefix.Length == 0 ? key : $"{prefix}.{key}";

    private static PathSegment ReadNextSegment(string path, ref int i)
    {
        if (i >= path.Length)
        {
            return default;
        }

        if (path[i] == '[')
        {
            if (i + 1 < path.Length && path[i + 1] == '"')
            {
                var endQuote = i + 2;
                while (endQuote < path.Length && path[endQuote] != '"')
                {
                    endQuote += path[endQuote] == '\\' ? 2 : 1;
                }
                if (endQuote + 1 >= path.Length || path[endQuote + 1] != ']')
                {
                    throw new FormatException("Invalid quoted save property path.");
                }
                var key = JsonSerializer.Deserialize<string>(path.AsSpan(i + 1, endQuote - i))!;
                i = endQuote + 2;
                if (i < path.Length && path[i] == '.')
                {
                    i++;
                }
                return new PathSegment(key);
            }

            var end = path.IndexOf(']', i);
            if (end < 0)
            {
                i = path.Length;
                return default;
            }

            var index = int.Parse(path.AsSpan(i + 1, end - i - 1), CultureInfo.InvariantCulture);
            i = end + 1;
            if (i < path.Length && path[i] == '.')
            {
                i++;
            }
            return new PathSegment(index);
        }

        var stop = path.IndexOfAny(PathStopChars, i);
        if (stop < 0)
        {
            var segmentKey = i == 0 ? path : path[i..];
            i = path.Length;
            return new PathSegment(segmentKey);
        }

        var keyPart = path[i..stop];
        i = stop;
        if (path[i] == '.')
        {
            i++;
        }
        return new PathSegment(keyPart);
    }

    private readonly record struct PathSegment
    {
        public bool HasValue { get; }
        public int Index { get; }
        public string? Key { get; }
        public bool IsIndex => Key is null;

        public PathSegment(int index)
        {
            HasValue = true;
            Index = index;
            Key = null;
        }

        public PathSegment(string key)
        {
            HasValue = true;
            Index = 0;
            Key = key;
        }
    }
}
