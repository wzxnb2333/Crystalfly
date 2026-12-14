using Crystalfly.Core.Configuration;
using Crystalfly.Core.Runtime;
using Crystalfly.Core.Serialization;

namespace Crystalfly.Core.Tests.Configuration;

public sealed class CrystalflySettingsStoreTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), $"crystalfly-settings-{Guid.NewGuid():N}");

    [Fact]
    public async Task Load_recovers_settings_when_only_backup_remains()
    {
        string path = Path.Combine(root, "settings.json");
        await CrystalflySettingsStore.SaveAsync(path + ".bak", new CrystalflySettings
        {
            Language = UiLanguage.SimplifiedChinese,
            Theme = UiTheme.Dark,
            CurrentInstanceId = "saved-instance"
        });

        var settings = await CrystalflySettingsStore.LoadAsync(path);

        Assert.Equal(UiLanguage.SimplifiedChinese, settings.Language);
        Assert.Equal(UiTheme.Dark, settings.Theme);
        Assert.Equal("saved-instance", settings.CurrentInstanceId);
    }

    [Fact]
    public async Task Load_returns_defaults_then_round_trips_saved_settings()
    {
        var path = Path.Combine(root, "settings.json");
        var defaults = await CrystalflySettingsStore.LoadAsync(path);
        Assert.Equal(UiLanguage.FollowSystem, defaults.Language);
        Assert.Equal(UiTheme.System, defaults.Theme);
        using var defaultsJson = System.Text.Json.JsonDocument.Parse(
            System.Text.Json.JsonSerializer.Serialize(defaults, CrystalflyJson.Options));
        Assert.Equal("followSystem", defaultsJson.RootElement.GetProperty("motionPreference").GetString());
        Assert.Equal(AccentColorPalette.DefaultColor, defaults.AccentColor);
        Assert.Null(defaults.BackgroundImage);
        Assert.Equal(GitHubDownloadRoute.Direct, defaults.GitHubDownloadRoute);
        Assert.False(defaults.OfflineMode);
        Assert.Empty(defaults.GameDirectories);
        Assert.False(defaults.GameDirectoryDiscoveryCompleted);
        Assert.False(defaults.OnboardingCompleted);
        Assert.Empty(defaults.FavoriteInstanceIds);
        Assert.Empty(defaults.LiveSplitFavoritePaths);

        var expected = defaults with
        {
            VersionRoot = @"D:\HK_ver",
            CurrentInstanceId = "practice-1578",
            Language = UiLanguage.SimplifiedChinese,
            Theme = UiTheme.Dark,
            MotionPreference = UiMotionPreference.Off,
            AccentColor = "7e22ce",
            BackgroundImage = new BackgroundImageSettings
            {
                FileName = "ABCDEF.webp",
                OpacityPercent = 41
            },
            GitHubDownloadRoute = GitHubDownloadRoute.Mirror,
            OfflineMode = true,
            GameDirectories =
            [
                new GameDirectoryRegistration
                {
                    Path = @"D:\HK_ver",
                    DisplayName = "HK versions",
                    Source = GameDirectorySourceKind.Managed
                }
            ],
            GameDirectoryDiscoveryCompleted = true,
            OnboardingCompleted = true,
            FavoriteInstanceIds = ["practice-1578", "latest"],
            ModHealthAcknowledgements =
            [
                new ModHealthAcknowledgement { Fingerprint = new string('A', 64) }
            ],
            CustomCatalogs =
            [
                new CustomCatalogDefinition
                {
                    Namespace = "community",
                    Url = "https://example.invalid/catalog.json"
                }
            ],
            CustomModLinks = new CustomModLinksDefinition
            {
                Url = "https://example.invalid/ModLinks.xml",
                BuildId = "1.5.78.11833",
                LoaderId = "modding-api-77"
            }
        };
        await CrystalflySettingsStore.SaveAsync(path, expected);

        var actual = await CrystalflySettingsStore.LoadAsync(path);
        Assert.Equal(
            expected with
            {
                AccentColor = "#7E22CE",
                UseCustomAccent = true,
                GameWorkspaces = [],
                CustomCatalogs = [],
                GameDirectories = [],
                ModHealthAcknowledgements = [],
                FavoriteInstanceIds = [],
                LiveSplitFavoritePaths = []
            },
            actual with
            {
                GameWorkspaces = [],
                CustomCatalogs = [],
                GameDirectories = [],
                ModHealthAcknowledgements = [],
                FavoriteInstanceIds = [],
                LiveSplitFavoritePaths = []
            });
        Assert.Equal(expected.CustomCatalogs, actual.CustomCatalogs);
        var workspace = Assert.Single(actual.GameWorkspaces);
        Assert.Equal(expected.VersionRoot, workspace.VersionRoot);
        Assert.Equal(expected.CurrentInstanceId, workspace.CurrentInstanceId);
        Assert.Equal(expected.CustomModLinks, actual.CustomModLinks);
        Assert.Equal(UiMotionPreference.Off, actual.MotionPreference);
        Assert.Equal(expected.ModHealthAcknowledgements, actual.ModHealthAcknowledgements);
        Assert.Equal(expected.GameDirectories.ToArray(), actual.GameDirectories.ToArray());
        Assert.Equal(expected.FavoriteInstanceIds.ToArray(), actual.FavoriteInstanceIds.ToArray());
        Assert.Equal("#7E22CE", actual.AccentColor);
        Assert.Equal(new BackgroundImageSettings
        {
            FileName = "ABCDEF.webp",
            OpacityPercent = 41
        }, actual.BackgroundImage);
    }

    [Fact]
    public async Task Save_normalizes_live_split_favorite_paths_to_unique_full_paths()
    {
        var path = Path.Combine(root, "favorites.json");
        var first = Path.Combine(root, "timers", "any-percent.lss");
        var second = Path.Combine(root, "timers", "112.lss");
        Directory.CreateDirectory(Path.GetDirectoryName(first)!);

        await CrystalflySettingsStore.SaveAsync(path, new CrystalflySettings
        {
            LiveSplitFavoritePaths = [first, first, second]
        });

        var settings = await CrystalflySettingsStore.LoadAsync(path);

        Assert.Equal([Path.GetFullPath(first), Path.GetFullPath(second)], settings.LiveSplitFavoritePaths);
    }

    [Fact]
    public void Live_split_favorite_path_policy_rejects_non_lss_missing_and_directory_paths()
    {
        var directory = Directory.CreateDirectory(Path.Combine(root, "timers")).FullName;
        var valid = Path.Combine(directory, "any-percent.lss");
        var invalidExtension = Path.Combine(directory, "any-percent.txt");
        File.WriteAllText(valid, "<Run />");
        File.WriteAllText(invalidExtension, "timer");

        Assert.True(LiveSplitFavoritePathPolicy.TryNormalizeExistingFile(valid, out var normalized));
        Assert.Equal(Path.GetFullPath(valid), normalized);
        Assert.False(LiveSplitFavoritePathPolicy.TryNormalizeExistingFile(invalidExtension, out _));
        Assert.False(LiveSplitFavoritePathPolicy.TryNormalizeExistingFile(Path.Combine(directory, "missing.lss"), out _));
        Assert.False(LiveSplitFavoritePathPolicy.TryNormalizeExistingFile(directory, out _));
    }

    [Fact]
    public async Task Load_migrates_existing_version_root_to_managed_game_directory()
    {
        var versionRoot = Directory.CreateDirectory(Path.Combine(root, "HK versions")).FullName;
        var path = Path.Combine(root, "legacy-version-root.json");
        await File.WriteAllTextAsync(
            path,
            $$"""
            {"schemaVersion":1,"versionRoot":{{System.Text.Json.JsonSerializer.Serialize(versionRoot)}},"gameDirectories":[]}
            """);

        var settings = await CrystalflySettingsStore.LoadAsync(path);

        var registration = Assert.Single(settings.GameDirectories);
        Assert.Equal(Path.GetFullPath(versionRoot), registration.Path);
        Assert.Equal("HK versions", registration.DisplayName);
        Assert.Equal(GameDirectorySourceKind.Managed, registration.Source);
        Assert.True(settings.GameDirectoryDiscoveryCompleted);
        Assert.False(settings.OnboardingCompleted);
    }

    [Fact]
    public async Task Load_does_not_migrate_missing_legacy_version_root()
    {
        var versionRoot = Path.Combine(root, "missing");
        var path = Path.Combine(root, "legacy-missing-root.json");
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(
            path,
            $$"""
            {"schemaVersion":1,"versionRoot":{{System.Text.Json.JsonSerializer.Serialize(versionRoot)}},"gameDirectories":[]}
            """);

        var settings = await CrystalflySettingsStore.LoadAsync(path);

        Assert.Empty(settings.GameDirectories);
        Assert.False(settings.GameDirectoryDiscoveryCompleted);
        Assert.Equal(versionRoot, settings.VersionRoot);
    }

    [Fact]
    public async Task Load_legacy_settings_without_route_uses_direct_GitHub()
    {
        var path = Path.Combine(root, "legacy-settings.json");
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(
            path,
            """
            {"schemaVersion":1,"language":"english","theme":"dark","customCatalogs":[]}
            """);

        var settings = await CrystalflySettingsStore.LoadAsync(path);

        Assert.Equal(GitHubDownloadRoute.Direct, settings.GitHubDownloadRoute);
        Assert.Equal(UiMotionPreference.FollowSystem, settings.MotionPreference);
        Assert.True(settings.ShowLaunchCheckCard);
        Assert.True(settings.ShowLaunchCommunityCard);
        Assert.False(settings.IsLaunchCommunityExpanded);
        Assert.False(settings.OfflineMode);
        Assert.Empty(settings.ModHealthAcknowledgements);
        Assert.Equal(AccentColorPalette.DefaultColor, settings.AccentColor);
        Assert.Null(settings.BackgroundImage);
    }

    [Fact]
    public async Task Load_invalid_accent_color_falls_back_to_default()
    {
        var path = Path.Combine(root, "invalid-accent-settings.json");
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(
            path,
            """
            {"schemaVersion":1,"accentColor":"transparent","customCatalogs":[]}
            """);

        var settings = await CrystalflySettingsStore.LoadAsync(path);

        Assert.Equal(AccentColorPalette.DefaultColor, settings.AccentColor);
    }

    [Theory]
    [InlineData("../image.png")]
    [InlineData("folder/image.png")]
    [InlineData("folder\\image.png")]
    [InlineData(".")]
    [InlineData("")]
    public async Task Background_image_rejects_unsafe_file_names(string fileName)
    {
        var path = Path.Combine(root, "unsafe.json");

        await CrystalflySettingsStore.SaveAsync(path, new CrystalflySettings
        {
            BackgroundImage = new BackgroundImageSettings
            {
                FileName = fileName,
                OpacityPercent = 35
            }
        });

        var settings = await CrystalflySettingsStore.LoadAsync(path);

        Assert.Null(settings.BackgroundImage);
    }

    [Theory]
    [InlineData("#0F6CBD", false)]
    [InlineData("be185d", true)]
    [InlineData("invalid", false)]
    public async Task Legacy_accent_choice_is_inferred_before_settings_are_saved_again(string accent, bool expectedCustom)
    {
        var path = Path.Combine(root, "legacy-accent.json");
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(path,
            $$"""{"schemaVersion":1,"accentColor":"{{accent}}","theme":"hollowKnight"}""");

        var settings = await CrystalflySettingsStore.LoadAsync(path);

        Assert.Equal(UiTheme.HollowKnight, settings.Theme);
        Assert.Equal(expectedCustom, settings.UseCustomAccent);
        await CrystalflySettingsStore.SaveAsync(path, settings);
        Assert.Equal(expectedCustom, (await CrystalflySettingsStore.LoadAsync(path)).UseCustomAccent);
    }

    [Theory]
    [InlineData(UiTheme.HollowKnight, true, AccentColorPalette.DefaultColor)]
    [InlineData(UiTheme.Silksong, false, "#BE185D")]
    [InlineData(UiTheme.SeaOfSorrow, false, "#87D6D4")]
    [InlineData(UiTheme.SteelSoul, false, "#E4E6ED")]
    [InlineData(UiTheme.SilksongSteel, true, "#BE185D")]
    [InlineData(UiTheme.Amethyst, false, AccentColorPalette.DefaultColor)]
    public async Task Game_theme_preserves_explicit_accent_preference(UiTheme theme, bool useCustomAccent, string accent)
    {
        var path = Path.Combine(root, "game-theme.json");
        await CrystalflySettingsStore.SaveAsync(path, new CrystalflySettings
        {
            Theme = theme,
            UseCustomAccent = useCustomAccent,
            AccentColor = accent
        });

        var settings = await CrystalflySettingsStore.LoadAsync(path);

        Assert.Equal(theme, settings.Theme);
        Assert.Equal(useCustomAccent, settings.UseCustomAccent);
        Assert.Equal(accent, settings.AccentColor);
    }

    public void Dispose()
    {
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
