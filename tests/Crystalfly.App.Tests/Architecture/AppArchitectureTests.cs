using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Crystalfly.App.ViewModels;
using Crystalfly.Core.Models;
using Crystalfly.Steam.Downloads;

namespace Crystalfly.App.Tests.Architecture;

public sealed partial class AppArchitectureTests
{
    private static readonly HashSet<string> BuiltInSaveValueTypes =
    [
        "field",
        "charm",
        "MapZone",
        "ExtraRestZones"
    ];

    [Fact]
    public void Domain_viewmodel_dependencies_are_sealed_records_in_viewmodels_namespace()
    {
        var assembly = typeof(MainViewModel).Assembly;
        var dependencyTypes = assembly.GetTypes()
            .Where(type => type.Namespace == typeof(MainViewModel).Namespace
                && type.Name.EndsWith("Dependencies", StringComparison.Ordinal))
            .ToArray();

        Assert.NotEmpty(dependencyTypes);
        foreach (var type in dependencyTypes)
        {
            Assert.True(type.IsSealed, $"{type.FullName} must be sealed.");
            Assert.NotNull(type.GetMethod("<Clone>$", BindingFlags.Public | BindingFlags.Instance));
        }
    }

    [Fact]
    public void Domain_viewmodels_do_not_hold_back_references_to_MainViewModel()
    {
        var assembly = typeof(MainViewModel).Assembly;
        var viewModelTypes = assembly.GetTypes()
            .Where(type => type.Namespace == typeof(MainViewModel).Namespace
                && type != typeof(MainViewModel)
                && !type.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false)
                && (type.Name.EndsWith("ViewModel", StringComparison.Ordinal)
                    || type.Name.EndsWith("Dependencies", StringComparison.Ordinal)))
            .ToArray();

        Assert.NotEmpty(viewModelTypes);
        const BindingFlags memberFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        var violations = new List<string>();
        foreach (var type in viewModelTypes)
        {
            foreach (var field in type.GetFields(memberFlags))
            {
                if (field.FieldType == typeof(MainViewModel))
                {
                    violations.Add($"{type.Name}.{field.Name} (field)");
                }
            }

            foreach (var property in type.GetProperties(memberFlags))
            {
                if (property.PropertyType == typeof(MainViewModel))
                {
                    violations.Add($"{type.Name}.{property.Name} (property)");
                }
            }

            foreach (var ctor in type.GetConstructors(memberFlags))
            {
                foreach (var parameter in ctor.GetParameters())
                {
                    if (parameter.ParameterType == typeof(MainViewModel))
                    {
                        violations.Add($"{type.Name}..ctor({parameter.Name})");
                    }
                }
            }
        }

        Assert.Empty(violations);
    }

    [Fact]
    public void App_and_steam_async_methods_use_Async_suffix()
    {
        var violations = new List<string>();
        foreach (var assembly in new[] { typeof(MainViewModel).Assembly, typeof(DownloadPath).Assembly })
        {
            foreach (var type in assembly.GetTypes())
            {
                if (type.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false))
                {
                    continue;
                }

                var interfaceMethods = new HashSet<MethodInfo>();
                if (!type.IsInterface)
                {
                    foreach (var iface in type.GetInterfaces())
                    {
                        foreach (var target in type.GetInterfaceMap(iface).TargetMethods)
                        {
                            interfaceMethods.Add(target);
                        }
                    }
                }

                const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
                foreach (var method in type.GetMethods(flags))
                {
                    if (method.IsSpecialName
                        || method.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false)
                        || !method.IsDefined(typeof(AsyncStateMachineAttribute), inherit: false))
                    {
                        continue;
                    }

                    if (string.Equals(method.Name, "Main", StringComparison.Ordinal)
                        || method.Name.StartsWith("<", StringComparison.Ordinal)
                        || interfaceMethods.Contains(method)
                        || !Equals(method.GetBaseDefinition(), method))
                    {
                        continue;
                    }

                    var returnType = method.ReturnType;
                    var returnsAwaitable = returnType == typeof(Task)
                        || returnType == typeof(ValueTask)
                        || (returnType.IsGenericType && (returnType.GetGenericTypeDefinition() == typeof(Task<>)
                            || returnType.GetGenericTypeDefinition() == typeof(ValueTask<>)));

                    if (returnsAwaitable && !method.Name.EndsWith("Async", StringComparison.Ordinal))
                    {
                        violations.Add($"{type.FullName}.{method.Name}");
                    }
                }
            }
        }

        Assert.Empty(violations);
    }

    [Theory]
    [InlineData("HollowKnight")]
    [InlineData("Silksong")]
    public void Save_field_zh_CN_catalog_has_valid_schema_placeholders_and_value_types(string resourceName)
    {
        var assembly = typeof(SaveFieldCatalog).Assembly;
        using var stream = assembly.GetManifestResourceStream($"Crystalfly.SaveFields.{resourceName}.json");
        Assert.NotNull(stream);

        var catalog = JsonSerializer.Deserialize<SaveFieldCatalogSchema>(stream, JsonSerializerOptions.Web);
        Assert.NotNull(catalog);
        Assert.NotEmpty(catalog.Fields);
        Assert.NotEmpty(catalog.ValueTypes);
        Assert.NotEmpty(catalog.Values);

        foreach (var (fieldPath, displayName) in catalog.Fields)
        {
            Assert.False(string.IsNullOrWhiteSpace(fieldPath), $"{resourceName}: empty field path.");
            Assert.False(string.IsNullOrWhiteSpace(displayName), $"{resourceName}: empty label for '{fieldPath}'.");

            var arrayWildcards = ArrayWildcardRegex().Matches(fieldPath).Count;
            var placeholderMatches = FormatPlaceholderRegex().Matches(displayName);
            if (arrayWildcards == 0)
            {
                Assert.Empty(placeholderMatches);
            }
            else
            {
                foreach (Match placeholder in placeholderMatches)
                {
                    var index = int.Parse(placeholder.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
                    Assert.InRange(index, 0, arrayWildcards - 1);
                }
            }
        }

        foreach (var (fieldPath, valueType) in catalog.ValueTypes)
        {
            Assert.False(string.IsNullOrWhiteSpace(fieldPath));
            Assert.True(
                BuiltInSaveValueTypes.Contains(valueType) || catalog.Values.ContainsKey(valueType),
                $"{resourceName}: valueTypes['{fieldPath}'] references unknown value group '{valueType}'.");
        }

        foreach (var (groupName, entries) in catalog.Values)
        {
            Assert.False(string.IsNullOrWhiteSpace(groupName));
            Assert.NotEmpty(entries);
            foreach (var (rawValue, localizedValue) in entries)
            {
                Assert.False(string.IsNullOrWhiteSpace(rawValue), $"{resourceName}: empty raw value in '{groupName}'.");
                Assert.False(string.IsNullOrWhiteSpace(localizedValue), $"{resourceName}: empty localized value for '{groupName}.{rawValue}'.");
            }
        }
    }

    [Fact]
    public void Save_field_localization_uses_game_specific_terminology_for_shared_paths()
    {
        var hkGeo = SaveFieldCatalog.Find(GameId.HollowKnight, "playerData.geo");
        var silksongGeo = SaveFieldCatalog.Find(GameId.Silksong, "playerData.geo");

        Assert.NotNull(hkGeo);
        Assert.NotNull(silksongGeo);
        Assert.Equal("吉欧", hkGeo.Name);
        Assert.Equal("念珠", silksongGeo.Name);
    }

    private sealed record SaveFieldCatalogSchema(
        Dictionary<string, string> Fields,
        Dictionary<string, string> ValueTypes,
        Dictionary<string, Dictionary<string, string>> Values);

    [GeneratedRegex(@"\[\]", RegexOptions.CultureInvariant)]
    private static partial Regex ArrayWildcardRegex();

    [GeneratedRegex(@"\{(\d+)\}", RegexOptions.CultureInvariant)]
    private static partial Regex FormatPlaceholderRegex();
}
