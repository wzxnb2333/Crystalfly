using Crystalfly.App.Downloads;
using Crystalfly.App.ViewModels;
using Crystalfly.Core.Configuration;
using Crystalfly.Core.Catalog;
using Crystalfly.Core.Instances;
using Crystalfly.Core.Loaders;
using Crystalfly.Core.Models;
using Crystalfly.Core.Mods;
using Crystalfly.Core.Networking;
using Crystalfly.Core.Runtime;
using Crystalfly.Core.Serialization;
using Crystalfly.Core.Speedrun;
using Crystalfly.Steam.Downloads;
using Crystalfly.Steam.Security;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace Crystalfly.App.Tests.ViewModels;

public sealed class MainViewModelStateTests : IDisposable
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Speedrun_verification_keeps_report_path_out_of_global_status(bool expired, bool invalidSettings)
    {
        using var test = new TestDirectory();
        string versionRoot = test.CreateDirectory("versions");
        string instanceRoot = test.CreateDirectory("versions", "speedrun-copy");
        string managedRoot = test.CreateDirectory(
            "versions",
            "speedrun-copy",
            "hollow_knight_Data",
            "Managed");
        string executablePath = Path.Combine(instanceRoot, "hollow_knight.exe");
        string unityPath = Path.Combine(instanceRoot, "UnityPlayer.dll");
        string managersPath = Path.Combine(instanceRoot, "hollow_knight_Data", "globalgamemanagers");
        string runtimePatchesPath = Path.Combine(managedRoot, "Assembly-CSharp.dll");
        await File.WriteAllTextAsync(executablePath, "game");
        await File.WriteAllTextAsync(unityPath, "unity");
        await File.WriteAllTextAsync(managersPath, "managers");
        await File.WriteAllTextAsync(runtimePatchesPath, "runtime-patches");

        const string buildId = "1.5.78.11833";
        string templateId = RuntimePatchesPolicy.GetTemplateId(buildId)!;
        string assetId = RuntimePatchesPolicy.GetAssetId(buildId)!;
        var build = new GameBuild
        {
            Id = buildId,
            DisplayVersion = buildId,
            DepotId = 367521,
            ManifestId = "1",
            ExecutableSha256 = FileSha256(executablePath),
            UnityPlayerSha256 = FileSha256(unityPath),
            GlobalGameManagersSha256 = FileSha256(managersPath)
        };
        var template = new SpeedrunTemplate
        {
            Id = templateId,
            Name = $"RuntimePatches {buildId}",
            BuildId = buildId,
            IsOfficial = true,
            RulesRevision = RuntimePatchesPolicy.RulesRevision,
            FileManifestId = $"files-{templateId}",
            RequiredAssetIds = [assetId]
        };
        var instance = Instance("speedrun-copy", instanceRoot) with
        {
            BuildId = buildId,
            Purpose = InstancePurpose.OfficialSpeedrun,
            ProvisioningMode = InstanceProvisioningMode.FullCopy,
            SpeedrunTemplateId = templateId,
            SpeedrunRulesRevision = template.RulesRevision
        };
        var fileManifest = new SpeedrunFileManifest
        {
            Id = template.FileManifestId,
            BuildId = buildId,
            RulesRevision = template.RulesRevision,
            Files =
            [
                new SpeedrunFileRule
                {
                    RelativePath = "hollow_knight_Data/Managed/Assembly-CSharp.dll",
                    Sha256 = FileSha256(runtimePatchesPath),
                    Kind = SpeedrunFileKind.Tool,
                    AssetId = assetId,
                    AssetVersion = "1.0.2"
                }
            ]
        };
        string configurationPath = Path.Combine(
            versionRoot,
            ".crystalfly",
            "instances",
            instance.Id,
            "local-low",
            RuntimePatchesConfiguration.FileName);
        await RuntimePatchesConfiguration.WriteAsync(
            configurationPath,
            new RuntimePatchesConfiguration { MiniSaveStates = true, ScreenShakeModifier = invalidSettings });
        var attemptedStart = false;
        await using var viewModel = new MainViewModel(test.CreateDirectory("app-data"),
            sharedLocalLowPathOverride: test.CreateDirectory("shared"),
            startGameProcessOverride: _ => { attemptedStart = true; return null; })
        {
            VersionRoot = versionRoot,
            StatusMessage = "ready"
        };
        SetCatalog(viewModel, new GameCatalog
        {
            Builds = [build],
            SpeedrunTemplates = [template],
            SpeedrunFileManifests = [fileManifest]
        });
        var first = new InstanceItemViewModel(instance with
        {
            Id = "other", Name = "Other", RootPath = test.CreateDirectory("versions", "other")
        }, buildId, "Vanilla", 0);
        if (expired) instance = instance with { SpeedrunTemplateId = "race-1578" };
        var target = new InstanceItemViewModel(instance, buildId, "Vanilla", 0);
        foreach (var item in new[] { first, target })
        {
            viewModel.Instances.Instances.Add(item);
            viewModel.Instances.SpeedrunInstances.Add(item);
        }
        viewModel.SelectedSpeedrunInstance = first;
        viewModel.Instances.SelectInstanceForLaunchCommand.Execute(target);
        Assert.Same(first, viewModel.SelectedSpeedrunInstance);

        await viewModel.LaunchGameCommand.ExecuteAsync(null);
        viewModel.SelectPageCommand.Execute("Speedrun");

        var report = await AtomicJsonStore.ReadAsync<SpeedrunVerificationReport>(viewModel.SpeedrunReportPath!);
        Assert.Equal(instance.Id, report.InstanceId);
        Assert.Equal(report.InstanceId, viewModel.SelectedSpeedrunInstance?.Id);
        Assert.Equal(invalidSettings, (await RuntimePatchesConfiguration.ReadCurrentAsync(configurationPath, default)).ScreenShakeModifier);
        Assert.Equal(!expired && !invalidSettings, attemptedStart);
        Assert.Equal(expired || invalidSettings, viewModel.SpeedrunReminderIsError);
        if (expired || invalidSettings)
        {
            var expected = expired ? SpeedrunIssueCode.TemplateMismatch : SpeedrunIssueCode.InvalidRuntimePatchesConfiguration;
            Assert.Contains(report.Issues, issue => issue.Code == expected);
            Assert.False(report.IsOfficiallyVerified);
            Assert.Equal("ready", viewModel.StatusMessage);
            return;
        }
        Assert.Equal(viewModel.Loc["SpeedrunVerifiedWithWarnings"], viewModel.SpeedrunStatus);
        // A passing verification updates the page status but no longer shows a
        // top-level banner, even when the report carries rule warnings.
        Assert.False(viewModel.HasSpeedrunReminder);
        Assert.Equal(string.Empty, viewModel.SpeedrunReminderText);
        Assert.True(viewModel.HasSpeedrunReport);
        Assert.Equal("ready", viewModel.StatusMessage);
    }

    private readonly TestDirectory applicationData = new();

    [Fact]
    public async Task Live_split_favorites_add_remove_and_persist_valid_paths()
    {
        string root = applicationData.CreateDirectory("live-split-favorites");
        string favorite = Path.Combine(root, "any-percent.lss");
        File.WriteAllText(favorite, "<Run />");
        await using var viewModel = new MainViewModel(root);

        Assert.True(viewModel.TryAddLiveSplitFavorite(favorite));
        Assert.True(viewModel.TryAddLiveSplitFavorite(favorite));
        Assert.Single(viewModel.LiveSplitFavorites);
        Assert.Equal("any-percent.lss", viewModel.LiveSplitFavorites[0].DisplayName);
        Assert.True(viewModel.RemoveLiveSplitFavorite(favorite));
        Assert.Empty(viewModel.LiveSplitFavorites);

        await viewModel.DisposeAsync();

        var settings = await CrystalflySettingsStore.LoadAsync(Path.Combine(root, "settings.json"));
        Assert.Empty(settings.LiveSplitFavoritePaths);
    }

    [Fact]
    public async Task Speedrun_activity_tab_establishes_baseline_then_detects_new_record()
    {
        string root = applicationData.CreateDirectory("speedrun-leaderboard");
        using var policy = new NetworkPolicy();
        using var httpClient = new HttpClient(new SpeedrunResponseHandler());
        var speedrunClient = new SpeedrunComClient(
            httpClient,
            Path.Combine(root, "speedrun-cache"),
            policy);
        await using var viewModel = new MainViewModel(
            root,
            speedrunComClientOverride: speedrunClient)
        {
            CurrentPage = "Speedrun",
            CurrentSpeedrunTab = "Activity"
        };

        await viewModel.RefreshSpeedrunActivityCommand.ExecuteAsync(null);

        Assert.True(viewModel.IsSpeedrunActivityTab);
        Assert.Empty(viewModel.SpeedrunActivities);
        Assert.True(File.Exists(Path.Combine(root, "speedrun-activity.json")));
        Assert.False(viewModel.IsSpeedrunActivityLoading);
        Assert.NotEmpty(viewModel.SpeedrunActivityStatus);
        var baseline = await AtomicJsonStore.ReadAsync<SpeedrunActivityDocument>(Path.Combine(root, "speedrun-activity.json"));
        Assert.Equal(Enum.GetValues<SpeedrunGame>().Order(), baseline.Boards.Values.Select(board => board.Board.Game).Order());
    }

    [Fact]
    public async Task Speedrun_activity_filter_keeps_only_selected_board()
    {
        string root = applicationData.CreateDirectory("speedrun-partial-leaderboard");
        await using var viewModel = new MainViewModel(root);
        viewModel.SpeedrunActivities.Add(new(new(
            "hollow", SpeedrunActivityKind.WorldRecord,
            new(SpeedrunGame.HollowKnight, "c", "Any%", null, null, []),
            new("hollow", 1, "Runner", "PT1M", 60, DateTimeOffset.UtcNow, null),
            DateTimeOffset.UtcNow), "世界纪录", "空洞骑士 · Any%"));
        viewModel.SpeedrunActivities.Add(new(new(
            "silk", SpeedrunActivityKind.SecondPlace,
            new(SpeedrunGame.Silksong, "c", "Any%", null, null, []),
            new("silk", 2, "Runner", "PT2M", 120, DateTimeOffset.UtcNow, null),
            DateTimeOffset.UtcNow), "第二名", "空洞骑士：丝之歌 · Any%"));

        foreach (var game in new[] { SpeedrunGame.HollowKnightExtensions, SpeedrunGame.SilksongExtensions })
        {
            var entry = new SpeedrunActivityEntry(game.ToString(), SpeedrunActivityKind.WorldRecord,
                new(game, "c", "Extension", null, null, []),
                new(game.ToString(), 1, "Runner", "PT1M", 60, DateTimeOffset.UtcNow, null), DateTimeOffset.UtcNow);
            var item = (SpeedrunActivityItemViewModel)typeof(MainViewModel)
                .GetMethod("ProjectActivity", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(viewModel, [entry])!;
            Assert.Contains(viewModel.Loc["SpeedrunCategoryExtensions"], item.BoardName);
            viewModel.SpeedrunActivities.Add(item);
        }

        foreach (var (filter, expectedRunId) in new[]
        {
            ("HollowKnightExtensions", nameof(SpeedrunGame.HollowKnightExtensions)), ("HollowKnight", "hollow"),
            ("Silksong", "silk"), ("SilksongExtensions", nameof(SpeedrunGame.SilksongExtensions))
        })
        {
            viewModel.SelectSpeedrunActivityFilterCommand.Execute(filter);
            Assert.Equal(expectedRunId, Assert.Single(viewModel.VisibleSpeedrunActivities).RunId);
        }
        viewModel.SelectSpeedrunActivityFilterCommand.Execute("All");
        Assert.True(viewModel.IsSpeedrunActivityFilterAll);
        Assert.Equal(4, viewModel.VisibleSpeedrunActivities.Count);
        viewModel.SelectSpeedrunActivityFilterCommand.Execute("invalid");
        Assert.True(viewModel.IsSpeedrunActivityFilterAll);
    }

    [Fact]
    public async Task Speedrun_selection_projects_runtime_patches_capabilities_and_legacy_state()
    {
        string root = applicationData.CreateDirectory("speedrun-state");
        await using var viewModel = new MainViewModel(root)
        {
            VersionRoot = root
        };
        var current = new InstanceItemViewModel(
            Instance("runtime", root) with
            {
                Name = "RuntimePatches",
                BuildId = "1.5.78.11833",
                Purpose = InstancePurpose.OfficialSpeedrun,
                SpeedrunTemplateId = "runtime-patches-1578"
            },
            "1.5.78",
            "Vanilla",
            0);

        viewModel.Instances.Instances.Add(current);
        viewModel.SelectedSpeedrunInstance = current;

        Assert.True(viewModel.IsSelectedSpeedrunCurrent);
        Assert.False(viewModel.IsSelectedSpeedrunLegacy);
        Assert.False(viewModel.IsScreenShakeModifierAvailable);
        Assert.True(viewModel.IsMiniSaveStatesAvailable);
        Assert.True(viewModel.IsFasterIntroSkipAvailable);
        Assert.True(viewModel.IsTextMasherAvailable);

        viewModel.SelectedSpeedrunInstance = current with
        {
            Record = current.Record with { SpeedrunSaveStatesMode = SpeedrunSaveStatesMode.None }
        };

        Assert.Equal(SpeedrunSaveStatesMode.None, viewModel.RuntimePatchesSaveStatesMode);
        Assert.True(viewModel.IsNoSaveStatesModeSelected);
        Assert.False(viewModel.IsMiniSaveStatesModeSelected);
        Assert.False(viewModel.IsMultiSaveStatesModeSelected);
        Assert.False(viewModel.RuntimePatchesMiniSaveStates);
        Assert.True(viewModel.IsFasterIntroSkipAvailable);
        Assert.True(viewModel.IsTextMasherAvailable);

        viewModel.SelectedSpeedrunInstance = current with
        {
            Record = current.Record with { SpeedrunTemplateId = "race-1578" }
        };

        Assert.True(viewModel.IsSelectedSpeedrunLegacy);
        Assert.False(viewModel.IsSelectedSpeedrunCurrent);
        Assert.Equal("runtime-patches-1578", viewModel.SelectedSpeedrunTemplate?.Id);
        Assert.Equal(RuntimePatchesFeature.MiniSaveStates
            | RuntimePatchesFeature.FasterIntroSkip
            | RuntimePatchesFeature.TextMasher, viewModel.SelectedSpeedrunSupportedFeatures);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Create_speedrun_environment_contains_network_failures_and_removes_clone(bool canceled)
    {
        using var test = new TestDirectory();
        string applicationDataRoot = test.CreateDirectory("app-data");
        string versionRoot = test.CreateDirectory("versions");
        string sourceRoot = test.CreateDirectory("versions", "source");
        var source = Instance("source", sourceRoot);
        await InstanceSidecar.SaveAsync(source);
        var data = Directory.CreateDirectory(Path.Combine(sourceRoot, "hollow_knight_Data")).FullName;
        var resource = Path.Combine(data, "sharedassets0.assets");
        await File.WriteAllBytesAsync(resource, new byte[1024 * 1024]);

        using var httpClient = new HttpClient(new FailingPackageHandler(canceled));
        await using var viewModel = new MainViewModel(
            applicationDataRoot,
            packageHttpClientOverride: httpClient)
        {
            VersionRoot = versionRoot,
            SpeedrunEnvironmentName = "network-failure"
        };
        var template = new SpeedrunTemplate
        {
            Id = "runtime-patches-test",
            Name = "RuntimePatches",
            BuildId = source.BuildId,
            RulesRevision = "test",
            FileManifestId = "runtime-patches-files",
            RequiredAssetIds = ["runtime-patches-asset"]
        };
        SetCatalog(viewModel, new GameCatalog
        {
            SpeedrunTemplates = [template],
            SpeedrunAssets =
            [
                new SpeedrunAsset
                {
                    Id = "runtime-patches-asset",
                    Name = "RuntimePatches",
                    Version = "1",
                    DownloadUrl = "https://example.invalid/runtime-patches.zip",
                    SizeBytes = 1,
                    Sha256 = new string('0', 64),
                    SupportedBuildIds = [source.BuildId]
                }
            ],
            SpeedrunFileManifests =
            [
                new SpeedrunFileManifest
                {
                    Id = template.FileManifestId,
                    BuildId = source.BuildId,
                    RulesRevision = template.RulesRevision,
                    Files =
                    [
                        new SpeedrunFileRule
                        {
                            RelativePath = "hollow_knight_Data/Managed/Assembly-CSharp.dll",
                            Sha256 = new string('0', 64),
                            AssetId = "runtime-patches-asset",
                            AssetVersion = "1"
                        }
                    ]
                }
            ]
        });
        viewModel.SelectedSpeedrunTemplate = template;
        viewModel.Instances.Instances.Add(new InstanceItemViewModel(
            source,
            source.BuildId,
            "Vanilla",
            0));

        await viewModel.CreateSpeedrunEnvironmentCommand.ExecuteAsync(null);

        Assert.False(viewModel.IsBusy);
        Assert.False(string.IsNullOrWhiteSpace(viewModel.ErrorMessage));
        Assert.False(Directory.Exists(Path.Combine(versionRoot, "network-failure")));
        Assert.Empty(viewModel.Instances.SpeedrunInstances);
        Assert.Equal(1024 * 1024, new FileInfo(resource).Length);
        Assert.Equal(2u, SharedGameContentStore.LinkCount(resource));
    }

    [Fact]
    public async Task Creating_HK_speedrun_environment_shares_resources_and_initializes_independent_saves()
    {
        using var test = new TestDirectory();
        var library = test.CreateDirectory("versions");
        var sourceRoot = test.CreateDirectory("versions", "source");
        var data = test.CreateDirectory("versions", "source", "hollow_knight_Data");
        await File.WriteAllTextAsync(Path.Combine(sourceRoot, "hollow_knight.exe"), "game");
        await File.WriteAllTextAsync(Path.Combine(data, "globalgamemanagers"), "data");
        var resource = Path.Combine(data, "sharedassets0.assets");
        await File.WriteAllBytesAsync(resource, new byte[1024 * 1024]);
        var source = Instance("source", sourceRoot);
        await InstanceSidecar.SaveAsync(source);
        var sharedSaves = test.CreateDirectory("shared-saves");
        await File.WriteAllTextAsync(Path.Combine(sharedSaves, "user1.dat"), "original save");
        await using var vm = new MainViewModel(test.CreateDirectory("app-data"), sharedLocalLowPathOverride: sharedSaves)
        {
            VersionRoot = library, SpeedrunEnvironmentName = "speedrun"
        };
        var template = new SpeedrunTemplate
        {
            Id = RuntimePatchesPolicy.GetTemplateId(source.BuildId)!, Name = "RuntimePatches", BuildId = source.BuildId,
            IsOfficial = true, RulesRevision = RuntimePatchesPolicy.RulesRevision
        };
        SetCatalog(vm, new GameCatalog { SpeedrunTemplates = [template] });
        vm.SelectedSpeedrunTemplate = template;
        vm.Instances.Instances.Add(new InstanceItemViewModel(source, source.BuildId, "Vanilla", 0));
        await vm.CreateSpeedrunEnvironmentCommand.ExecuteAsync(null);
        Assert.Null(vm.ErrorMessage);
        var created = Assert.Single(vm.Instances.SpeedrunInstances).Record;
        Assert.Equal(InstancePurpose.OfficialSpeedrun, created.Purpose);
        Assert.True(created.UsesSharedContent);
        Assert.Equal(source.Id, created.ParentInstanceId);
        Assert.Equal(SharedGameContentStore.Identity(resource), SharedGameContentStore.Identity(
            Path.Combine(created.RootPath, "hollow_knight_Data", "sharedassets0.assets")));
        var save = Path.Combine(library, ".crystalfly", "instances", created.Id, "local-low", "user1.dat");
        Assert.Equal("original save", await File.ReadAllTextAsync(save));
        await File.WriteAllTextAsync(save, "speedrun save");
        Assert.Equal("original save", await File.ReadAllTextAsync(Path.Combine(sharedSaves, "user1.dat")));
    }

    [Fact]
    public async Task Selecting_market_mod_loads_content_without_blocking_and_ignores_stale_result()
    {
        using var test = new TestDirectory();
        var firstCompletion = new TaskCompletionSource<ModContentLoadResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var first = MarketManifest("hkmod:First", "First");
        var second = MarketManifest("hkmod:Second", "Second");
        await using var viewModel = new MainViewModel(
            test.CreateDirectory("app-data"),
            null,
            null,
            null,
            modContentLoadOverride: (manifest, _) =>
                string.Equals(manifest.Id, first.Id, StringComparison.OrdinalIgnoreCase)
                    ? firstCompletion.Task
                    : Task.FromResult(ContentResult(manifest, "# Second README")));

        viewModel.SelectedMarketMod = first;
        Assert.True(viewModel.IsLoadingSelectedModContent);
        viewModel.SelectedMarketMod = second;

        await WaitUntilAsync(() => !viewModel.IsLoadingSelectedModContent);
        Assert.Equal("# Second README", viewModel.SelectedModReadmeMarkdown);
        Assert.Equal(ModContentLoadStatus.Remote, viewModel.SelectedModContentStatus);

        firstCompletion.SetResult(ContentResult(first, "# Stale README"));
        await Task.Yield();

        Assert.Equal("# Second README", viewModel.SelectedModReadmeMarkdown);
        viewModel.SelectedMarketMod = null;
        Assert.Equal(string.Empty, viewModel.SelectedModReadmeMarkdown);
        Assert.False(viewModel.HasSelectedModReadme);
    }

    [Fact]
    public async Task Injected_application_data_root_keeps_real_settings_unchanged()
    {
        using var test = new TestDirectory();
        var applicationDataRoot = test.CreateDirectory("app-data");
        var realSettingsPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Crystalfly",
            "settings.json");
        var before = ReadFileHash(realSettingsPath);
        var viewModel = new MainViewModel(applicationDataRoot);

        viewModel.SelectedLanguage = new(
            Crystalfly.Core.Configuration.UiLanguage.English,
            "English");
        await viewModel.DisposeAsync();

        Assert.Equal(before, ReadFileHash(realSettingsPath));
    }

    [Fact]
    public async Task Dispose_persists_latest_language_theme_and_instance()
    {
        using var test = new TestDirectory();
        var applicationDataRoot = test.CreateDirectory("app-data");
        var versionRoot = test.CreateDirectory("versions");
        var instanceRoot = test.CreateDirectory("versions", "practice");
        var viewModel = new MainViewModel(applicationDataRoot)
        {
            VersionRoot = versionRoot
        };

        viewModel.SelectedLanguage = new(UiLanguage.English, "English");
        viewModel.SelectedTheme = new(UiTheme.Dark, "Dark");
        viewModel.SelectedMotionPreference = new(UiMotionPreference.Off, "Off");
        viewModel.Settings.ShowLaunchCheckCard = false;
        viewModel.Settings.ShowLaunchCommunityCard = false;
        viewModel.Settings.IsLaunchCommunityExpanded = true;
        viewModel.SetAccentColor("#BE185D");
        viewModel.SelectedGitHubRoute = new(GitHubDownloadRoute.Mirror, "gh-proxy.com");
        viewModel.SelectedInstance = new(
            Instance("practice", instanceRoot),
            "1.5.78.11833",
            "Vanilla",
            0);
        await viewModel.DisposeAsync();

        var saved = await CrystalflySettingsStore.LoadAsync(
            Path.Combine(applicationDataRoot, "settings.json"));
        Assert.Equal(UiLanguage.English, saved.Language);
        Assert.Equal(UiTheme.Dark, saved.Theme);
        Assert.Equal(UiMotionPreference.Off, saved.MotionPreference);
        Assert.False(saved.ShowLaunchCheckCard);
        Assert.False(saved.ShowLaunchCommunityCard);
        Assert.True(saved.IsLaunchCommunityExpanded);
        Assert.Equal("#BE185D", saved.AccentColor);
        Assert.Equal(GitHubDownloadRoute.Mirror, saved.GitHubDownloadRoute);
        Assert.Equal("practice", saved.CurrentInstanceId);
    }

    [Fact]
    public async Task Initialize_keeps_missing_registered_directory_visible_and_uses_existing_fallback()
    {
        using var test = new TestDirectory();
        var applicationDataRoot = test.CreateDirectory("app-data");
        var missingRoot = Path.Combine(Path.GetDirectoryName(applicationDataRoot)!, "missing");
        var existingRoot = test.CreateDirectory("existing");
        await CrystalflySettingsStore.SaveAsync(
            Path.Combine(applicationDataRoot, "settings.json"),
            new CrystalflySettings
            {
                VersionRoot = missingRoot,
                GameDirectoryDiscoveryCompleted = true,
                GameDirectories =
                [
                    new GameDirectoryRegistration { Path = missingRoot, DisplayName = "Missing" },
                    new GameDirectoryRegistration { Path = existingRoot, DisplayName = "Existing" }
                ]
            });

        await using var viewModel = new MainViewModel(applicationDataRoot);
        await viewModel.InitializeAsync();

        Assert.Equal(2, viewModel.Instances.GameDirectories.Count);
        Assert.Equal(existingRoot, viewModel.Instances.SelectedGameDirectory?.Path);
        Assert.Equal(viewModel.Loc["ScanFailed"], viewModel.Instances.GameDirectories[0].ScanStatus);
    }

    [Fact]
    public async Task Initialize_applies_persisted_global_offline_mode()
    {
        using var test = new TestDirectory();
        var applicationDataRoot = test.CreateDirectory("app-data");
        await CrystalflySettingsStore.SaveAsync(
            Path.Combine(applicationDataRoot, "settings.json"),
            new CrystalflySettings { OfflineMode = true });

        await using var viewModel = new MainViewModel(applicationDataRoot);
        await viewModel.InitializeAsync();

        Assert.True(viewModel.IsOfflineMode);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 2)]
    public async Task Startup_catalog_refresh_only_rescans_instances_when_content_changes(bool changed, int expectedScans)
    {
        using var test = new TestDirectory();
        var appRoot = test.CreateDirectory("app-data");
        var versionRoot = test.CreateDirectory("versions");
        await CrystalflySettingsStore.SaveAsync(Path.Combine(appRoot, "settings.json"), new CrystalflySettings
        {
            VersionRoot = versionRoot, OfflineMode = true, OnboardingCompleted = true,
            GitHubDownloadRoute = GitHubDownloadRoute.Direct
        });
        await using var viewModel = new MainViewModel(appRoot);
        var catalogReady = new TaskCompletionSource<GameCatalog>(TaskCreationOptions.RunContinuationsAsynchronously);
        SetPrivateField(viewModel, "catalogLoader", new Func<CancellationToken, Task<GameCatalog>>(
            token => catalogReady.Task.WaitAsync(token)));
        var scans = 0;
        SetPrivateField(viewModel, "instanceDiscovery",
            new Func<string, GameCatalog, CancellationToken, Task<IReadOnlyList<InstanceRecord>>>((_, _, _) =>
            {
                Interlocked.Increment(ref scans);
                return Task.FromResult<IReadOnlyList<InstanceRecord>>([]);
            }));
        await viewModel.InitializeAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, scans);
        // A network response is a new object even when its contents match the disk cache.
        var refreshed = CrystalflyJson.Deserialize<GameCatalog>(
            CrystalflyJson.Serialize(GetPrivateField<GameCatalog>(viewModel, "catalog")));
        if (changed)
            refreshed = refreshed with { Builds = refreshed.Builds.Append(new GameBuild
            {
                Id = "new-build", DisplayVersion = "New build", ManifestId = "42",
                ExecutableSha256 = new string('A', 64), GlobalGameManagersSha256 = new string('B', 64)
            }).ToArray() };
        catalogReady.SetResult(refreshed);
        await GetPrivateAssignableField<Task>(viewModel, "catalogRefreshTask").WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(expectedScans, scans);
    }

    [Fact]
    public async Task Initialize_does_not_wait_for_remote_catalog_refresh()
    {
        using var test = new TestDirectory();
        var catalogStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCatalog = new TaskCompletionSource<GameCatalog>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        await using var viewModel = new MainViewModel(test.CreateDirectory("app-data"));
        SetPrivateField(
            viewModel,
            "catalogLoader",
            new Func<CancellationToken, Task<GameCatalog>>(async cancellationToken =>
            {
                catalogStarted.TrySetResult();
                return await releaseCatalog.Task.WaitAsync(cancellationToken);
            }));
        var backgroundBuildAdded = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        viewModel.DownloadBuilds.CollectionChanged += (_, args) =>
        {
            if (args.NewItems?.OfType<DownloadBuildOption>().Any(build =>
                    build.BuildId == "background-build") == true)
            {
                backgroundBuildAdded.TrySetResult();
            }
        };

        try
        {
            var initialization = viewModel.InitializeAsync();
            await catalogStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await initialization.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.False(releaseCatalog.Task.IsCompleted);

            releaseCatalog.TrySetResult(new GameCatalog
            {
                Builds =
                [
                    new GameBuild
                    {
                        Id = "background-build",
                        DisplayVersion = "Background build",
                        ManifestId = "42",
                        ExecutableSha256 = new string('A', 64),
                        GlobalGameManagersSha256 = new string('B', 64)
                    }
                ]
            });
            await backgroundBuildAdded.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            releaseCatalog.TrySetResult(new GameCatalog());
        }
    }

    [Fact]
    public async Task Background_catalog_refresh_does_not_swallow_instance_row_selection()
    {
        using var test = new TestDirectory();
        var applicationDataRoot = test.CreateDirectory("app-data");
        var versionRoot = test.CreateDirectory("versions");
        var firstRecord = Instance("first", test.CreateDirectory("versions", "first"));
        var secondRecord = Instance("second", test.CreateDirectory("versions", "second"));
        await CrystalflySettingsStore.SaveAsync(
            Path.Combine(applicationDataRoot, "settings.json"),
            new CrystalflySettings
            {
                VersionRoot = versionRoot,
                CurrentInstanceId = firstRecord.Id
            });
        var releaseCatalog = new TaskCompletionSource<GameCatalog>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var backgroundDiscoveryStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBackgroundDiscovery = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var discoveryCalls = 0;
        await using var viewModel = new MainViewModel(applicationDataRoot);
        SetPrivateField(
            viewModel,
            "catalogLoader",
            new Func<CancellationToken, Task<GameCatalog>>(cancellationToken =>
                releaseCatalog.Task.WaitAsync(cancellationToken)));
        SetPrivateField(viewModel, "steamReconnect", new Func<Task>(() => Task.CompletedTask));
        SetPrivateField(
            viewModel,
            "instanceDiscovery",
            new Func<string, GameCatalog, CancellationToken, Task<IReadOnlyList<InstanceRecord>>>(
                async (_, _, cancellationToken) =>
                {
                    if (Interlocked.Increment(ref discoveryCalls) > 1)
                    {
                        backgroundDiscoveryStarted.TrySetResult();
                        await releaseBackgroundDiscovery.Task.WaitAsync(cancellationToken);
                    }
                    return [firstRecord, secondRecord];
                }));

        try
        {
            await viewModel.InitializeAsync().WaitAsync(TimeSpan.FromSeconds(5));
            viewModel.CurrentPage = "Versions";
            var second = viewModel.Instances.Instances.Single(instance => instance.Id == secondRecord.Id);

            releaseCatalog.TrySetResult(new GameCatalog());
            await backgroundDiscoveryStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            viewModel.Instances.SelectInstanceForLaunchCommand.Execute(second);

            Assert.Same(second, viewModel.SelectedInstance);
            Assert.Equal("Launch", viewModel.CurrentPage);
        }
        finally
        {
            releaseCatalog.TrySetResult(new GameCatalog());
            releaseBackgroundDiscovery.TrySetResult();
        }
    }

    [Fact]
    public async Task Verified_12459_download_uses_the_catalog_build_instead_of_an_unverified_manifest_entry()
    {
        using var test = new TestDirectory();
        await using var viewModel = new MainViewModel(test.CreateDirectory("app-data"));
        SetCatalog(viewModel, EmbeddedCatalog.Load());
        var populate = typeof(MainViewModel).GetMethod("PopulateDownloadBuilds", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(populate);
        populate.Invoke(viewModel, null);

        var historical = Assert.Single(viewModel.DownloadBuilds, build =>
            build.ManifestId == SteamProduct.HollowKnight12459ManifestId);
        Assert.Equal("1.5.12459", historical.BuildId);
        Assert.Equal("1.5.12459", historical.DisplayName);
        viewModel.DownloadBuildSearchText = SteamProduct.HollowKnight12459ManifestId.ToString(CultureInfo.InvariantCulture);
        Assert.Same(historical, Assert.Single(viewModel.VisibleDownloadBuilds));
    }

    [Fact]
    public async Task Silksong_download_projection_keeps_fixed_builds_and_requires_matching_local_instances()
    {
        using var test = new TestDirectory();
        await using var viewModel = new MainViewModel(test.CreateDirectory("app-data"));
        SetPrivateField(viewModel, "settings", new CrystalflySettings { SelectedGameId = GameId.Silksong });

        var embedded = EmbeddedCatalog.Load();
        var drifted = embedded.Builds
            .Select(build => string.Equals(build.Id, "silksong-1.0.29980", StringComparison.Ordinal)
                ? build with { GlobalGameManagersSha256 = new string('0', 64) }
                : build)
            .ToArray();
        SetCatalog(viewModel, embedded with { Builds = drifted });

        string installedRoot = test.CreateDirectory("versions", "installed");
        viewModel.Instances.Instances.Add(new InstanceItemViewModel(
            Instance("installed", installedRoot) with
            {
                GameId = GameId.Silksong,
                BuildId = "silksong-1.0.30000"
            },
            "1.0.30000",
            "Vanilla",
            0));
        viewModel.Instances.Instances.Add(new InstanceItemViewModel(
            Instance("wrong-game", test.CreateDirectory("versions", "wrong-game")) with
            {
                GameId = GameId.HollowKnight,
                BuildId = "silksong-1.0.30000"
            },
            "1.0.30000",
            "Vanilla",
            0));

        var populate = typeof(MainViewModel).GetMethod("PopulateDownloadBuilds", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(populate);
        populate.Invoke(viewModel, null);

        Assert.Equal(
            ["public", "silksong-1.0.30000", "silksong-1.0.29980",
                "steam-manifest-3703686001292550981", "steam-manifest-3853982342899707391",
                "steam-manifest-3545882420322545098", "steam-manifest-426651197780377263",
                "steam-manifest-3690203822520536668", "steam-manifest-5977483240701257214",
                "steam-manifest-6773297648406051922", "steam-manifest-3900764848237536293",
                "steam-manifest-8642535143474926050", "steam-manifest-539129767115354441",
                "steam-manifest-3229726349000518284"],
            viewModel.DownloadBuilds.Select(build => build.BuildId).ToArray());
        var history = viewModel.DownloadBuilds.Where(build => build.BuildId.StartsWith("steam-manifest-", StringComparison.Ordinal)).ToArray();
        Assert.Equal(
            ["1.0.29926", "1.0.29909", "1.0.29315", "1.0.29242", "1.0.28891",
                $"1.0.28714 ({viewModel.Loc["DownloadBuildNewUnity"]})", $"1.0.28714 ({viewModel.Loc["DownloadBuildOldUnity"]})",
                "1.0.28650", "1.0.28561", "1.0.28497", "1.0.28324"],
            history.Select(build => build.DisplayName).ToArray());
        Assert.All(history, build =>
        {
            Assert.Empty(build.VerificationText);
            Assert.False(BuildIdentity.IsKnown(build.BuildId));
        });
        var latest = Assert.Single(viewModel.DownloadBuilds, build => build.BuildId == "public");
        Assert.Equal(viewModel.Loc["DownloadBuildResolvedOnDownload"], latest.VerificationText);
        Assert.False(latest.IsDownloaded);
        var current = Assert.Single(viewModel.DownloadBuilds, build => build.BuildId == "silksong-1.0.30000");
        Assert.Equal(viewModel.Loc["DownloadBuildFilesVerified"], current.VerificationText);
        Assert.True(current.IsDownloaded);
        var driftedBuild = Assert.Single(viewModel.DownloadBuilds, build => build.BuildId == "silksong-1.0.29980");
        Assert.Empty(driftedBuild.VerificationText);
        Assert.False(driftedBuild.IsDownloaded);

        viewModel.SelectedDownloadBuild = driftedBuild;
        viewModel.DownloadBuildSearchText = "29980";
        InvokeApplyLanguage(viewModel, UiLanguage.English);
        Assert.Equal("silksong-1.0.29980", viewModel.SelectedDownloadBuild?.BuildId);
        Assert.Equal("29980", viewModel.DownloadBuildSearchText);
        Assert.Equal("silksong-1.0.29980", Assert.Single(viewModel.VisibleDownloadBuilds).BuildId);

        viewModel.DownloadBuildSearchText = "28714";
        Assert.Equal(["1.0.28714 (new Unity)", "1.0.28714 (old Unity)"],
            viewModel.VisibleDownloadBuilds.Select(build => build.DisplayName).ToArray());
        Assert.Equal([5977483240701257214UL, 6773297648406051922UL],
            viewModel.VisibleDownloadBuilds.Select(build => build.ManifestId!.Value).ToArray());

        Directory.Delete(installedRoot, recursive: true);
        populate.Invoke(viewModel, null);
        Assert.False(Assert.Single(viewModel.DownloadBuilds, build => build.BuildId == "silksong-1.0.30000").IsDownloaded);
    }

    [Theory]
    [InlineData("3229726349000518284", "1.0.28324", "2025-09-04")]
    [InlineData("5977483240701257214", "1.0.28714 (新 Unity)", "2025-10-03")]
    [InlineData("6773297648406051922", "1.0.28714 (旧 Unity)", "2025-09-24")]
    public async Task Silksong_history_selection_queues_the_manifest_without_claiming_a_verified_build(
        string manifestId, string displayName, string firstSeenDate)
    {
        using var test = new TestDirectory();
        var versions = test.CreateDirectory("versions");
        await using var viewModel = new MainViewModel(test.CreateDirectory("app-data"), steamLoggedOnOverride: () => true)
        {
            VersionRoot = versions
        };
        SetPrivateField(viewModel, "settings", new CrystalflySettings { SelectedGameId = GameId.Silksong });
        viewModel.DownloadCenter.DownloadQueue.IsTargetGameRunning = _ => true;
        typeof(MainViewModel).GetMethod("PopulateDownloadBuilds", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(viewModel, null);
        viewModel.DownloadBuildSearchText = manifestId;
        viewModel.SelectedDownloadBuild = Assert.Single(viewModel.VisibleDownloadBuilds);
        Assert.Equal(displayName, viewModel.SelectedDownloadBuild.DisplayName);
        Assert.Equal(firstSeenDate, viewModel.SelectedDownloadBuild.FirstSeenDateText);
        Assert.Empty(viewModel.SelectedDownloadBuild.VerificationText);

        await viewModel.DownloadBuildCommand.ExecuteAsync(null);

        Assert.Null(viewModel.ErrorMessage);
        var group = Assert.Single(viewModel.DownloadCenter.DownloadQueue.Groups);
        Assert.Equal(GameId.Silksong, group.GameId);
        Assert.Equal(Path.Combine(versions, $"Hollow Knight Silksong {displayName}"), group.TargetInstanceRoot);
        var item = Assert.Single(group.Items);
        Assert.Equal("steam:manifest", item.PackageId);
        Assert.Equal(manifestId, item.PackagePath);
        Assert.False(File.Exists(Path.Combine(group.TargetInstanceRoot, GameDefinition.Silksong.ExecutableName)));
    }

    [Fact]
    public async Task Background_catalog_failure_does_not_escape_disposal()
    {
        using var test = new TestDirectory();
        var refreshStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var viewModel = new MainViewModel(test.CreateDirectory("app-data"));
        SetPrivateField(
            viewModel,
            "catalogLoader",
            new Func<CancellationToken, Task<GameCatalog>>(_ =>
            {
                refreshStarted.TrySetResult();
                return Task.FromException<GameCatalog>(new FormatException("bad catalog"));
            }));

        await viewModel.InitializeAsync();
        await refreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await viewModel.DisposeAsync();
    }

    [Fact]
    public async Task Refresh_returns_while_version_directory_discovery_is_still_running()
    {
        using var test = new TestDirectory();
        var versionRoot = test.CreateDirectory("versions");
        await using var viewModel = new MainViewModel(test.CreateDirectory("app-data"))
        {
            VersionRoot = versionRoot
        };
        var discoveryStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDiscovery = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        SetPrivateField(
            viewModel,
            "instanceDiscovery",
            new Func<string, GameCatalog, CancellationToken, Task<IReadOnlyList<InstanceRecord>>>(
                (_, _, cancellationToken) =>
                {
                    discoveryStarted.TrySetResult();
                    releaseDiscovery.Task.Wait(cancellationToken);
                    return Task.FromResult<IReadOnlyList<InstanceRecord>>([]);
                }));

        Task? refresh = null;
        var refreshReturned = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var invokeThread = new Thread(() =>
        {
            try
            {
                refresh = InvokeRefreshAsync(viewModel);
                refreshReturned.TrySetResult();
            }
            catch (Exception exception)
            {
                refreshReturned.TrySetException(exception);
            }
        })
        {
            IsBackground = true
        };

        try
        {
            invokeThread.Start();
            await discoveryStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await refreshReturned.Task.WaitAsync(TimeSpan.FromSeconds(5));

            releaseDiscovery.TrySetResult();
            Assert.NotNull(refresh);
            await refresh.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(invokeThread.Join(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            releaseDiscovery.TrySetResult();
        }
    }

    [Fact]
    public async Task Initialize_starts_version_scan_without_waiting_for_Steam_reconnect()
    {
        using var test = new TestDirectory();
        var applicationDataRoot = test.CreateDirectory("app-data");
        var versionRoot = test.CreateDirectory("versions");
        await CrystalflySettingsStore.SaveAsync(
            Path.Combine(applicationDataRoot, "settings.json"),
            new CrystalflySettings { VersionRoot = versionRoot });
        await using var viewModel = new MainViewModel(applicationDataRoot);
        var reconnectStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseReconnect = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var discoveryStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        SetPrivateField(
            viewModel,
            "catalogLoader",
            new Func<CancellationToken, Task<GameCatalog>>(_ =>
                Task.FromResult(new GameCatalog())));
        SetPrivateField(
            viewModel,
            "steamReconnect",
            new Func<Task>(async () =>
            {
                reconnectStarted.TrySetResult();
                await releaseReconnect.Task;
            }));
        SetPrivateField(
            viewModel,
            "instanceDiscovery",
            new Func<string, GameCatalog, CancellationToken, Task<IReadOnlyList<InstanceRecord>>>(
                (_, _, _) =>
                {
                    discoveryStarted.TrySetResult();
                    return Task.FromResult<IReadOnlyList<InstanceRecord>>([]);
                }));

        try
        {
            var initialization = viewModel.InitializeAsync();
            await Task.WhenAll(
                reconnectStarted.Task,
                discoveryStarted.Task).WaitAsync(TimeSpan.FromSeconds(5));
            await initialization.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.False(releaseReconnect.Task.IsCompleted);
        }
        finally
        {
            releaseReconnect.TrySetResult();
        }
    }

    [Fact]
    public async Task Initialize_shows_cached_HK_market_while_remote_catalog_is_pending()
    {
        using var test = new TestDirectory();
        var data = test.CreateDirectory("market-cache");
        await CrystalflySettingsStore.SaveAsync(Path.Combine(data, "settings.json"),
            new CrystalflySettings { OfflineMode = true, OnboardingCompleted = true });
        var loader = EmbeddedCatalog.Load().Loaders.Single(item => item.Id == "modding-api-77");
        var mod = new ModManifest { Id = "hkmod:CachedMarket", Name = "Cached Market", Version = "1.0",
            DownloadUrl = "https://example.invalid/mod.zip", Sha256 = new string('A', 64),
            LoaderId = loader.Id, SupportedBuildIds = loader.SupportedBuildIds };
        var cached = new GameCatalog { Loaders = [loader], Mods = [mod] };
        await AtomicJsonStore.WriteAsync(Path.Combine(data, "catalog", "hk-modlinks.v77.json"), cached);
        var release = new TaskCompletionSource<GameCatalog>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var vm = new MainViewModel(data);
        SetPrivateField(vm, "catalogLoader", new Func<CancellationToken, Task<GameCatalog>>(token => release.Task.WaitAsync(token)));
        try
        {
            await vm.InitializeAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(release.Task.IsCompleted);
            Assert.Contains(vm.MarketMods, item => item.Id == mod.Id);
            Assert.True(vm.IsOfflineMode);
        }
        finally { release.TrySetResult(CatalogMerger.Merge(EmbeddedCatalog.Load(), null, null, [cached])); }
    }

    [Fact]
    public async Task Initialize_restores_queue_and_starts_catalog_load_while_version_scan_is_blocked()
    {
        using var test = new TestDirectory();
        var applicationDataRoot = test.CreateDirectory("app-data");
        var versionRoot = test.CreateDirectory("versions");
        await AtomicJsonStore.WriteAsync(
            Path.Combine(applicationDataRoot, "download-queue.json"),
            new[] { QueueGroup("restored", DownloadQueueGroupState.Completed) });
        await CrystalflySettingsStore.SaveAsync(
            Path.Combine(applicationDataRoot, "settings.json"),
            new CrystalflySettings { VersionRoot = versionRoot });
        var catalogStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var discoveryStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDiscovery = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        await using var viewModel = new MainViewModel(applicationDataRoot);
        SetPrivateField(
            viewModel,
            "catalogLoader",
            new Func<CancellationToken, Task<GameCatalog>>(cancellationToken =>
            {
                catalogStarted.TrySetResult();
                return Task.FromResult(new GameCatalog());
            }));
        SetPrivateField(viewModel, "steamReconnect", new Func<Task>(() => Task.CompletedTask));
        SetPrivateField(
            viewModel,
            "instanceDiscovery",
            new Func<string, GameCatalog, CancellationToken, Task<IReadOnlyList<InstanceRecord>>>(
                async (_, _, cancellationToken) =>
                {
                    discoveryStarted.TrySetResult();
                    await releaseDiscovery.Task.WaitAsync(cancellationToken);
                    return [];
                }));

        var initialization = viewModel.InitializeAsync();
        try
        {
            await discoveryStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            // The download queue restore and the catalog load start before the
            // instance scan, so both finish while the scan is still blocked.
            Assert.True(catalogStarted.Task.IsCompleted);
            await WaitUntilAsync(() => viewModel.DownloadCenter.DownloadQueue.Groups.Count == 1);
            Assert.Equal("restored", viewModel.DownloadCenter.DownloadQueue.Groups[0].Id);
            Assert.False(initialization.IsCompleted);
        }
        finally
        {
            releaseDiscovery.TrySetResult();
        }

        await initialization.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("restored", viewModel.DownloadCenter.DownloadQueue.Groups[0].Id);
    }

    [Fact]
    public async Task Offline_mode_change_is_persisted_without_clearing_other_settings()
    {
        using var test = new TestDirectory();
        var applicationDataRoot = test.CreateDirectory("app-data");
        var viewModel = new MainViewModel(applicationDataRoot);
        await viewModel.InitializeAsync();

        viewModel.IsOfflineMode = true;
        await viewModel.DisposeAsync();

        var saved = await CrystalflySettingsStore.LoadAsync(
            Path.Combine(applicationDataRoot, "settings.json"));
        Assert.True(saved.OfflineMode);
        Assert.Equal(GitHubDownloadRoute.Direct, saved.GitHubDownloadRoute);
    }

    [Fact]
    public async Task Offline_mode_prevents_manual_Steam_sign_in()
    {
        var signInCalled = false;
        await using var viewModel = new MainViewModel(
            applicationData.CreateDirectory("offline-sign-in"),
            launchOverride: null,
            downloadOverride: null,
            disposeSteamOverride: null,
            qrSignInOverride: _ =>
            {
                signInCalled = true;
                return Task.FromResult(new RefreshTokenCredential("unused", "unused"));
            })
        {
            IsOfflineMode = true
        };

        await viewModel.SignInWithQrCommand.ExecuteAsync(null);

        Assert.False(signInCalled);
        Assert.False(viewModel.IsSteamLoggedIn);
        Assert.Equal(viewModel.Loc["OfflineMode"], viewModel.SteamStatus);
        Assert.Equal(viewModel.Loc["OfflineModeHint"], viewModel.ErrorMessage);
    }

    [Fact]
    public async Task Enabling_offline_mode_cancels_running_Steam_sign_in()
    {
        var signInStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var signInCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var viewModel = new MainViewModel(
            applicationData.CreateDirectory("offline-cancels-sign-in"),
            launchOverride: null,
            downloadOverride: null,
            disposeSteamOverride: null,
            qrSignInOverride: async cancellationToken =>
            {
                signInStarted.SetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                    return new RefreshTokenCredential("unused", "unused");
                }
                finally
                {
                    signInCancelled.SetResult();
                }
            });

        var signIn = viewModel.SignInWithQrCommand.ExecuteAsync(null);
        await signInStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        viewModel.IsOfflineMode = true;

        await signInCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await signIn.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(viewModel.IsSteamLoggedIn);
        Assert.Equal(viewModel.Loc["OfflineMode"], viewModel.SteamStatus);
    }

    [Fact]
    public async Task GitHub_latency_refresh_repeats_every_fifteen_minutes_only_in_online_auto_mode()
    {
        var probes = 0;
        var ticks = 0;
        var vm = new MainViewModel(applicationData.CreateDirectory("auto-route-refresh"),
            githubLatencyTestOverride: _ =>
            {
                probes++;
                return Task.FromResult(new GitHubRouteLatencyTestResult(
                    new(GitHubDownloadRoute.Direct, GitHubRouteLatencyStatus.Success, TimeSpan.FromMilliseconds(42)),
                    new(GitHubDownloadRoute.Mirror, GitHubRouteLatencyStatus.Timeout, null)));
            });
        SetPrivateField(vm, "settings", new CrystalflySettings { GitHubDownloadRoute = GitHubDownloadRoute.Auto });
        var refresh = vm.Settings.RunGitHubLatencyRefreshAsync((interval, token) =>
        {
            Assert.Equal(TimeSpan.FromMinutes(15), interval);
            switch (++ticks)
            {
                case 1:
                    Assert.Equal(1, probes);
                    break;
                case 2:
                    Assert.Equal(2, probes);
                    vm.IsOfflineMode = true;
                    break;
                case 3:
                    Assert.Equal(2, probes);
                    SetPrivateField(vm, "settings", new CrystalflySettings { GitHubDownloadRoute = GitHubDownloadRoute.Direct });
                    break;
                default:
                    return Task.Delay(Timeout.Infinite, token);
            }
            return Task.CompletedTask;
        });
        await vm.DisposeAsync();
        await refresh.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(4, ticks);
        Assert.Equal(2, probes);
    }

    [Fact]
    public async Task GitHub_latency_test_reports_both_routes_without_switching_selection()
    {
        var tested = false;
        await using var viewModel = new MainViewModel(
            applicationData.CreateDirectory("latency-app-data"),
            githubLatencyTestOverride: _ =>
            {
                tested = true;
                return Task.FromResult(new GitHubRouteLatencyTestResult(
                    new GitHubRouteLatencyResult(
                        GitHubDownloadRoute.Direct,
                        GitHubRouteLatencyStatus.Success,
                        TimeSpan.FromMilliseconds(42)),
                    new GitHubRouteLatencyResult(
                        GitHubDownloadRoute.Mirror,
                        GitHubRouteLatencyStatus.Timeout,
                        null)));
            });
        viewModel.SelectedGitHubRoute = new(GitHubDownloadRoute.Mirror, "gh-proxy.com");

        await viewModel.TestGitHubLatencyCommand.ExecuteAsync(null);

        Assert.True(tested);
        Assert.Equal(GitHubDownloadRoute.Mirror, viewModel.SelectedGitHubRoute.Value);
        Assert.Equal("42 ms", viewModel.GitHubDirectLatency);
        Assert.Equal(viewModel.Loc["LatencyTimeout"], viewModel.GitHubMirrorLatency);
        Assert.False(viewModel.IsTestingGitHubLatency);
    }

    [Fact]
    public async Task Selecting_instance_defaults_to_its_only_compatible_loader()
    {
        var viewModel = CreateViewModel();
        var loader = new LoaderManifest
        {
            Id = "modding-api-77",
            Name = "Modding API",
            Version = "77",
            DownloadUrl = "https://example.invalid/loader.zip",
            Sha256 = new string('A', 64),
            SupportedBuildIds = ["1.5.78.11833"]
        };
        SetCatalog(viewModel, new GameCatalog { Loaders = [loader] });

        viewModel.SelectedInstance = new InstanceItemViewModel(
            Instance("practice", applicationData.CreateDirectory("instance")) with
            {
                BuildId = "1.5.78.11833"
            },
            "1.5.78.11833",
            "Vanilla",
            0);

        Assert.Same(loader, viewModel.SelectedLoader);
        await viewModel.DisposeAsync();
    }

    [Theory]
    [InlineData("1.5.78.11833")]
    [InlineData("steam-public-42")]
    [InlineData("unknown")]
    public async Task Selecting_any_build_offers_BepInEx_even_with_an_older_catalog(string buildId)
    {
        await using var viewModel = CreateViewModel();
        var bepinex = EmbeddedCatalog.Load().Loaders.Single(loader => loader.Id == "bepinex-5.4.23.4") with
        {
            SupportedBuildIds = ["1.5.12620.0"]
        };
        var moddingApi = EmbeddedCatalog.Load().Loaders.Single(loader => loader.Id == "modding-api-77");
        SetCatalog(viewModel, new GameCatalog { Loaders = [bepinex, moddingApi] });
        var record = Instance("practice", applicationData.CreateDirectory("instance")) with { BuildId = buildId };

        viewModel.SelectedInstance = new InstanceItemViewModel(record, buildId, "Vanilla", 0);

        Assert.Contains(bepinex, viewModel.AvailableLoaders);
        Assert.Equal(buildId == "1.5.78.11833", viewModel.AvailableLoaders.Contains(moddingApi));
        if (buildId != "1.5.78.11833")
        {
            Assert.Same(bepinex, viewModel.SelectedLoader);
        }
    }

    [Fact]
    public async Task External_modding_api_install_error_remains_visible_after_failed_refresh()
    {
        using var test = new TestDirectory();
        var applicationDataRoot = test.CreateDirectory("app-data");
        var versionRoot = test.CreateDirectory("versions");
        var instanceRoot = test.CreateDirectory("versions", "1578");
        InstallExternalModdingApi(instanceRoot);
        var loader = new LoaderManifest
        {
            Id = "modding-api-77",
            Name = "Modding API",
            Version = "77",
            DownloadUrl = "https://example.invalid/loader.zip",
            Sha256 = new string('A', 64),
            SupportedBuildIds = ["1.5.78.11833"]
        };
        var record = Instance("1578", instanceRoot) with { BuildId = "1.5.78.11833" };
        await using var viewModel = new MainViewModel(applicationDataRoot) { VersionRoot = versionRoot };
        SetCatalog(viewModel, new GameCatalog { Loaders = [loader] });
        viewModel.SelectedInstance = new InstanceItemViewModel(record, record.BuildId, "Drifted", 0);
        viewModel.SelectedLoader = loader;

        await viewModel.InstallOrSwitchLoaderCommand.ExecuteAsync(null);

        Assert.Contains("未由水晶虫管理", viewModel.ErrorMessage);
    }

    [Fact]
    public async Task External_bepinex_without_receipt_shows_loader_block_reason()
    {
        using var test = new TestDirectory();
        var instanceRoot = test.CreateDirectory("versions", "1578");
        InstallExternalBepInEx(instanceRoot);
        var record = Instance("1578", instanceRoot) with { BuildId = "1.5.78.11833" };
        await using var viewModel = new MainViewModel(test.CreateDirectory("app-data"))
        {
            VersionRoot = test.CreateDirectory("versions"),
            SelectedInstance = new InstanceItemViewModel(record, record.BuildId, "BepInEx", 0)
        };

        await InvokeLoadInstanceDetailsAsync(viewModel, record, 1);

        Assert.Equal(LoaderState.BepInEx, viewModel.CurrentLoaderState);
        Assert.Equal(viewModel.Loc["ExternalLoaderBlocked"], viewModel.LoaderVerificationStatus);
    }

    [Fact]
    public async Task External_bepinex_sets_adopt_availability_and_declined_prompt_does_not_create_receipt()
    {
        using var test = new TestDirectory();
        var instanceRoot = test.CreateDirectory("versions", "1578");
        InstallExternalBepInEx(instanceRoot);
        var record = Instance("1578", instanceRoot) with { BuildId = "1.5.78.11833" };
        var versionRoot = test.CreateDirectory("versions");
        await using var viewModel = new MainViewModel(test.CreateDirectory("app-data"))
        {
            VersionRoot = versionRoot,
            SelectedInstance = new InstanceItemViewModel(record, record.BuildId, "BepInEx", 0)
        };
        var prompted = false;
        viewModel.ExternalContentConfirmPrompt = (_, _, _) =>
        {
            prompted = true;
            return Task.FromResult(false);
        };

        await InvokeLoadInstanceDetailsAsync(viewModel, record, 1);

        Assert.True(viewModel.CanAdoptExternalContent);
        Assert.Equal(0, viewModel.ExternalModAdoptCount);
        Assert.True(prompted);
        Assert.False(File.Exists(Path.Combine(
            versionRoot, ".crystalfly", "instances", record.Id, "loader.json")));
    }

    [Fact]
    public async Task Declined_adoption_prompt_is_shown_again_on_the_next_instance_selection()
    {
        using var test = new TestDirectory();
        var instanceRoot = test.CreateDirectory("versions", "1578");
        InstallExternalBepInEx(instanceRoot);
        var record = Instance("1578", instanceRoot) with { BuildId = "1.5.78.11833" };
        var versionRoot = test.CreateDirectory("versions");
        await using var viewModel = new MainViewModel(test.CreateDirectory("app-data"))
        {
            VersionRoot = versionRoot,
            SelectedInstance = new InstanceItemViewModel(record, record.BuildId, "BepInEx", 0)
        };
        // Finish the automatic initial load before installing the prompt used by manual loads.
        await Assert.IsAssignableFrom<Task>(typeof(MainViewModel)
            .GetField("detailsLoadTask", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(viewModel));
        var promptCount = 0;
        viewModel.ExternalContentConfirmPrompt = (_, _, _) =>
        {
            promptCount++;
            return Task.FromResult(false);
        };

        // First selection: the user declines the adoption prompt.
        await InvokeLoadInstanceDetailsAsync(viewModel, record, 1);
        Assert.Equal(1, promptCount);

        // Selecting the instance again must re-prompt, because a declined prompt
        // should not silently suppress adoption forever. Simulate the real
        // re-selection by advancing the details-load generation.
        SetPrivateField(viewModel, "detailsLoadGeneration", 2L);
        await InvokeLoadInstanceDetailsAsync(viewModel, record, 2);

        Assert.Equal(2, promptCount);
    }

    [Fact]
    public async Task Refresh_does_not_duplicate_a_pending_external_adoption_prompt()
    {
        using var test = new TestDirectory();
        var instanceRoot = test.CreateDirectory("versions", "1578");
        InstallExternalBepInEx(instanceRoot);
        var record = Instance("1578", instanceRoot) with { BuildId = "1.5.78.11833" };
        await using var viewModel = new MainViewModel(test.CreateDirectory("app-data"))
        {
            VersionRoot = test.CreateDirectory("versions"),
            SelectedInstance = new InstanceItemViewModel(record, record.BuildId, "BepInEx", 0)
        };
        await InvokeLoadInstanceDetailsAsync(viewModel, record, 1);
        var confirmation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var prompts = 0;
        viewModel.ExternalContentConfirmPrompt = (_, _, _) =>
        {
            prompts++;
            return confirmation.Task;
        };
        try
        {
            await InvokeLoadInstanceDetailsAsync(viewModel, record, 1);
            SetPrivateField(viewModel, "detailsLoadGeneration", 2L);
            await InvokeLoadInstanceDetailsAsync(viewModel, record, 2);
            Assert.Equal(1, prompts);
        }
        finally
        {
            confirmation.TrySetResult(false);
        }
    }

    [Fact]
    public async Task Late_adoption_confirmation_after_disposal_does_not_touch_instance_or_fault()
    {
        using var test = new TestDirectory();
        var instanceRoot = test.CreateDirectory("versions", "1578");
        InstallExternalBepInEx(instanceRoot);
        var record = Instance("1578", instanceRoot) with { BuildId = "1.5.78.11833" };
        var versionRoot = test.CreateDirectory("versions");
        await using var viewModel = new MainViewModel(test.CreateDirectory("app-data"))
        {
            VersionRoot = versionRoot,
            SelectedInstance = new InstanceItemViewModel(record, record.BuildId, "BepInEx", 0)
        };
        await InvokeLoadInstanceDetailsAsync(viewModel, record, 1);
        var confirmation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        viewModel.ExternalContentConfirmPrompt = (_, _, _) => confirmation.Task;
        var method = typeof(MainViewModel).GetMethod("PromptAdoptExternalContentAsync",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var pendingPrompt = Assert.IsAssignableFrom<Task>(method.Invoke(viewModel, [record]));
        await viewModel.DisposeAsync();
        confirmation.SetResult(true);

        var exception = await Record.ExceptionAsync(() => pendingPrompt);

        Assert.Null(exception);
        Assert.False(File.Exists(Path.Combine(versionRoot, ".crystalfly", "instances", record.Id, "loader.json")));
    }

    [Fact]
    public async Task Disposal_waits_for_the_active_external_adoption_refresh()
    {
        using var test = new TestDirectory();
        var instanceRoot = test.CreateDirectory("versions", "1578");
        InstallExternalBepInEx(instanceRoot);
        var record = Instance("1578", instanceRoot) with { BuildId = "1.5.78.11833" };
        await using var viewModel = new MainViewModel(
            test.CreateDirectory("app-data"),
            sharedLocalLowPathOverride: test.CreateDirectory("shared"))
        {
            VersionRoot = test.CreateDirectory("versions"),
            SelectedInstance = new InstanceItemViewModel(record, record.BuildId, "BepInEx", 0)
        };
        await InvokeLoadInstanceDetailsAsync(viewModel, record, 1);
        var refreshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRefresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SetPrivateField(viewModel, "instanceDiscovery",
            new Func<string, GameCatalog, CancellationToken, Task<IReadOnlyList<InstanceRecord>>>(
                async (_, _, _) =>
                {
                    refreshStarted.TrySetResult();
                    await releaseRefresh.Task;
                    return [record];
                }));
        viewModel.ExternalContentConfirmPrompt = (_, _, _) => Task.FromResult(true);
        Task? disposal = null;
        try
        {
            await InvokeLoadInstanceDetailsAsync(viewModel, record, 1);
            await refreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            disposal = viewModel.DisposeAsync().AsTask();
            Assert.False(disposal.IsCompleted);
        }
        finally
        {
            releaseRefresh.TrySetResult();
            if (disposal is not null)
            {
                await disposal.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
        Assert.True(GetPrivateAssignableField<Task>(viewModel, "externalContentAdoptionTask").IsCompletedSuccessfully);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pending_adoption_confirmation_cancels_on_disposal(bool manual)
    {
        using var test = new TestDirectory();
        var instanceRoot = test.CreateDirectory("versions", "1578");
        InstallExternalBepInEx(instanceRoot);
        var record = Instance("1578", instanceRoot) with { BuildId = "1.5.78.11833" };
        var versionRoot = test.CreateDirectory("versions");
        await using var viewModel = new MainViewModel(test.CreateDirectory("app-data"))
        {
            VersionRoot = versionRoot,
            SelectedInstance = new InstanceItemViewModel(record, record.BuildId, "BepInEx", 0)
        };
        await InvokeLoadInstanceDetailsAsync(viewModel, record, 1);
        var confirmation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        viewModel.ExternalContentConfirmPrompt = (_, _, _) => confirmation.Task;
        if (manual)
        {
            _ = viewModel.AdoptExternalContentCommand.ExecuteAsync(null);
        }
        else
        {
            await InvokeLoadInstanceDetailsAsync(viewModel, record, 1);
        }
        var adoption = manual
            ? viewModel.AdoptExternalContentCommand.ExecutionTask!
            : GetPrivateAssignableField<Task>(viewModel, "externalContentAdoptionTask");

        await viewModel.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        confirmation.SetResult(true);

        Assert.True(adoption.IsCompletedSuccessfully);
        Assert.False(File.Exists(Path.Combine(versionRoot, ".crystalfly", "instances", record.Id, "loader.json")));
    }

    [Fact]
    public async Task Adoption_confirmation_for_a_deselected_instance_does_not_change_files()
    {
        using var test = new TestDirectory();
        var instanceRoot = test.CreateDirectory("versions", "1578");
        InstallExternalBepInEx(instanceRoot);
        var record = Instance("1578", instanceRoot) with { BuildId = "1.5.78.11833" };
        var versionRoot = test.CreateDirectory("versions");
        await using var viewModel = new MainViewModel(test.CreateDirectory("app-data"))
        {
            VersionRoot = versionRoot,
            SelectedInstance = new InstanceItemViewModel(record, record.BuildId, "BepInEx", 0)
        };
        await InvokeLoadInstanceDetailsAsync(viewModel, record, 1);
        var confirmation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        viewModel.ExternalContentConfirmPrompt = (_, _, _) => confirmation.Task;
        await InvokeLoadInstanceDetailsAsync(viewModel, record, 1);
        var adoption = GetPrivateAssignableField<Task>(viewModel, "externalContentAdoptionTask");
        viewModel.SelectedInstance = null;
        confirmation.SetResult(true);

        await adoption.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Null(viewModel.SelectedInstance);
        Assert.False(File.Exists(Path.Combine(versionRoot, ".crystalfly", "instances", record.Id, "loader.json")));
    }

    [Fact]
    public async Task Adopt_external_loader_creates_an_unverified_receipt()
    {
        using var test = new TestDirectory();
        var instanceRoot = test.CreateDirectory("versions", "1578");
        InstallExternalBepInEx(instanceRoot);
        var record = Instance("1578", instanceRoot) with { BuildId = "1.5.78.11833" };
        var versionRoot = test.CreateDirectory("versions");
        await using var viewModel = new MainViewModel(test.CreateDirectory("app-data"))
        {
            VersionRoot = versionRoot,
            SelectedInstance = new InstanceItemViewModel(record, record.BuildId, "BepInEx", 0)
        };
        viewModel.ExternalContentConfirmPrompt = (_, _, _) => Task.FromResult(true);

        await InvokeLoadInstanceDetailsAsync(viewModel, record, 1);
        await WaitUntilAsync(() => viewModel.LoaderVerificationStatus == viewModel.Loc["UnverifiedLocalLoader"]);

        string receiptPath = Path.Combine(
            versionRoot, ".crystalfly", "instances", record.Id, "loader.json");
        Assert.True(File.Exists(receiptPath));
        Assert.Equal(LoaderState.BepInEx, viewModel.CurrentLoaderState);
        Assert.Null(viewModel.ErrorMessage);
        Assert.Equal(viewModel.Loc["UnverifiedLocalLoader"], viewModel.LoaderVerificationStatus);
    }

    [Fact]
    public async Task Vanilla_label_follows_language_without_changing_speedrun_source()
    {
        using var test = new TestDirectory();
        var source = Instance("source", test.CreateDirectory("versions", "source"));
        var modded = Instance("modded", test.CreateDirectory("versions", "modded"));
        await using var model = new MainViewModel(test.CreateDirectory("app-data"));
        SetCatalog(model, new GameCatalog
        {
            SpeedrunTemplates = [new SpeedrunTemplate { Id = "practice", Name = "Practice", BuildId = source.BuildId }]
        });
        SetPrivateField(model, "lastInstanceProjection", new (InstanceRecord, LoaderState, InstalledPackageReceipt?, int)[]
        {
            (source, LoaderState.Vanilla, null, 0),
            (modded, LoaderState.BepInEx, new InstalledPackageReceipt { PackageId = "bepinex" }, 0)
        });

        foreach (var (language, label) in new[] { (UiLanguage.English, "Vanilla"), (UiLanguage.SimplifiedChinese, "原版") })
        {
            InvokeApplyLanguage(model, language);
            var available = Assert.Single(model.SpeedrunSourceInstances);
            Assert.Equal(source.Id, available.Id);
            Assert.Equal(label, available.LoaderDisplay);
            Assert.Equal("bepinex", model.Instances.Instances.Single(item => item.Id == modded.Id).LoaderDisplay);
        }
    }

    [Fact]
    public async Task Vanilla_instance_does_not_offer_external_adoption()
    {
        using var test = new TestDirectory();
        var instanceRoot = test.CreateDirectory("versions", "1578");
        var record = Instance("1578", instanceRoot) with { BuildId = "1.5.78.11833" };
        await using var viewModel = new MainViewModel(test.CreateDirectory("app-data"))
        {
            VersionRoot = test.CreateDirectory("versions"),
            SelectedInstance = new InstanceItemViewModel(record, record.BuildId, "Vanilla", 0)
        };

        await InvokeLoadInstanceDetailsAsync(viewModel, record, 1);

        Assert.False(viewModel.CanAdoptExternalContent);
        Assert.Equal(LoaderState.Vanilla, viewModel.CurrentLoaderState);
    }

    [Fact]
    public async Task Adopted_external_mod_auto_matches_a_single_catalog_candidate()
    {
        using var test = new TestDirectory();
        var instanceRoot = test.CreateDirectory("versions", "1578");
        var modsRoot = Path.Combine(instanceRoot, "hollow_knight_Data", "Managed", "Mods");
        Directory.CreateDirectory(modsRoot);
        await File.WriteAllTextAsync(Path.Combine(modsRoot, "DebugMod.dll"), "debug");
        var record = Instance("1578", instanceRoot) with { BuildId = "1.5.78.11833" };
        var versionRoot = test.CreateDirectory("versions");
        await using var viewModel = new MainViewModel(test.CreateDirectory("app-data"))
        {
            VersionRoot = versionRoot,
            SelectedInstance = new InstanceItemViewModel(record, record.BuildId, "Vanilla", 1)
        };
        SetPrivateField(viewModel, "catalog", CatalogWithDebugMod());
        viewModel.ExternalContentConfirmPrompt = (_, _, _) => Task.FromResult(true);

        await InvokeLoadInstanceDetailsAsync(viewModel, record, 1);
        await GetPrivateAssignableField<Task>(viewModel, "externalContentAdoptionTask").WaitAsync(TimeSpan.FromSeconds(5));

        string id = (await LoadedReceiptIdsAsync(versionRoot, record)).Single();
        Assert.Equal("debugmod-test", id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Adopted_external_mod_prompts_when_multiple_catalog_candidates_match(bool match)
    {
        using var test = new TestDirectory();
        var instanceRoot = test.CreateDirectory("versions", "1578");
        var modsRoot = Path.Combine(instanceRoot, "hollow_knight_Data", "Managed", "Mods");
        Directory.CreateDirectory(modsRoot);
        await File.WriteAllTextAsync(Path.Combine(modsRoot, "DebugMod.dll"), "debug");
        var record = Instance("1578", instanceRoot) with { BuildId = "1.5.78.11833" };
        var versionRoot = test.CreateDirectory("versions");
        await using var viewModel = new MainViewModel(test.CreateDirectory("app-data"))
        {
            VersionRoot = versionRoot,
            SelectedInstance = new InstanceItemViewModel(record, record.BuildId, "Vanilla", 1)
        };
        var catalog = CatalogWithDebugMod();
        catalog = catalog with { Mods = catalog.Mods.Concat(new[] { DebugModManifest("debugmod-alt") }).ToArray() };
        SetPrivateField(viewModel, "catalog", catalog);
        viewModel.ExternalContentConfirmPrompt = (_, _, _) => Task.FromResult(true);
        var prompted = false;
        viewModel.CatalogMatchPrompt = (candidates, _) =>
        {
            prompted = true;
            return Task.FromResult(match ? candidates.First(candidate => candidate.Id == "debugmod-test") : null);
        };

        await InvokeLoadInstanceDetailsAsync(viewModel, record, 1);
        await GetPrivateAssignableField<Task>(viewModel, "externalContentAdoptionTask").WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(prompted);
        string id = Assert.Single(await LoadedReceiptIdsAsync(versionRoot, record));
        if (match) Assert.Equal("debugmod-test", id);
        else Assert.DoesNotContain(id, catalog.Mods.Select(mod => mod.Id));
        Assert.Equal("debug", await File.ReadAllTextAsync(Path.Combine(modsRoot, "DebugMod.dll")));
    }

    [Fact]
    public async Task Pending_adopted_mod_catalog_match_cancels_on_disposal()
    {
        using var test = new TestDirectory();
        var instanceRoot = test.CreateDirectory("versions", "1578");
        var modsRoot = Path.Combine(instanceRoot, "hollow_knight_Data", "Managed", "Mods");
        Directory.CreateDirectory(modsRoot);
        await File.WriteAllTextAsync(Path.Combine(modsRoot, "DebugMod.dll"), "debug");
        var record = Instance("1578", instanceRoot) with { BuildId = "1.5.78.11833" };
        var versionRoot = test.CreateDirectory("versions");
        await using var viewModel = new MainViewModel(
            test.CreateDirectory("app-data"),
            sharedLocalLowPathOverride: test.CreateDirectory("shared"))
        {
            VersionRoot = versionRoot,
            SelectedInstance = new InstanceItemViewModel(record, record.BuildId, "Vanilla", 1)
        };
        await InvokeLoadInstanceDetailsAsync(viewModel, record, 1);
        var catalog = CatalogWithDebugMod();
        SetPrivateField(viewModel, "catalog", catalog with
        {
            Mods = [catalog.Mods[0], DebugModManifest("debugmod-alt")]
        });
        var prompted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var choice = new TaskCompletionSource<ModManifest?>(TaskCreationOptions.RunContinuationsAsynchronously);
        viewModel.ExternalContentConfirmPrompt = (_, _, _) => Task.FromResult(true);
        viewModel.CatalogMatchPrompt = (_, _) =>
        {
            prompted.TrySetResult();
            return choice.Task;
        };
        await InvokeLoadInstanceDetailsAsync(viewModel, record, 1);
        await prompted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var adoptedIds = await LoadedReceiptIdsAsync(versionRoot, record);
        Assert.Single(adoptedIds);

        await viewModel.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        choice.SetResult(catalog.Mods[0]);

        Assert.True(GetPrivateAssignableField<Task>(viewModel, "externalContentAdoptionTask").IsCompletedSuccessfully);
        Assert.Equal(adoptedIds, await LoadedReceiptIdsAsync(versionRoot, record));
        Assert.DoesNotContain("debugmod-test", adoptedIds);
        Assert.Equal("debug", await File.ReadAllTextAsync(Path.Combine(modsRoot, "DebugMod.dll")));
    }

    private static async Task<IReadOnlyList<string>> LoadedReceiptIdsAsync(
        string versionRoot,
        InstanceRecord record)
    {
        var root = Path.Combine(versionRoot, ".crystalfly", "instances", record.Id, "mods");
        if (!Directory.Exists(root))
        {
            return [];
        }
        var ids = new List<string>();
        foreach (var path in Directory.EnumerateFiles(root, "*.json", SearchOption.TopDirectoryOnly))
        {
            var receipt = await AtomicJsonStore.ReadAsync<Crystalfly.Core.Models.InstalledModReceipt>(
                path, CancellationToken.None);
            ids.Add(receipt.Id);
        }
        return ids;
    }

    private static int LoadedReceiptCount(string versionRoot, InstanceRecord record)
    {
        var root = Path.Combine(versionRoot, ".crystalfly", "instances", record.Id, "mods");
        return Directory.Exists(root)
            ? Directory.EnumerateFiles(root, "*.json", SearchOption.TopDirectoryOnly).Count()
            : 0;
    }

    private static GameCatalog CatalogWithDebugMod() => new()
    {
        Mods = [DebugModManifest("debugmod-test")]
    };

    private static ModManifest DebugModManifest(string id) => new()
    {
        Id = id,
        Name = "DebugMod",
        Version = "1.5.78",
        DownloadUrl = "https://example.invalid/mod.zip",
        Sha256 = new string('A', 64),
        LoaderId = "modding-api-77",
        SupportedBuildIds = ["1.5.78.11833"],
        FlatFiles = ["DebugMod.dll"]
    };

    [Fact]
    public async Task External_loader_conflict_without_receipt_shows_conflict_reason()
    {
        using var test = new TestDirectory();
        var instanceRoot = test.CreateDirectory("versions", "1578");
        InstallExternalBepInEx(instanceRoot);
        InstallExternalModdingApi(instanceRoot);
        var record = Instance("1578", instanceRoot) with { BuildId = "1.5.78.11833" };
        await using var viewModel = new MainViewModel(test.CreateDirectory("app-data"))
        {
            VersionRoot = test.CreateDirectory("versions"),
            SelectedInstance = new InstanceItemViewModel(record, record.BuildId, "Conflict", 0)
        };

        await InvokeLoadInstanceDetailsAsync(viewModel, record, 1);

        Assert.Equal(LoaderState.Conflict, viewModel.CurrentLoaderState);
        Assert.Equal(viewModel.Loc["LoaderConflict"], viewModel.LoaderVerificationStatus);
    }

    [Fact]
    public async Task External_bepinex_loader_switch_keeps_loader_block_reason()
    {
        using var test = new TestDirectory();
        var versionRoot = test.CreateDirectory("versions");
        var instanceRoot = test.CreateDirectory("versions", "1578");
        InstallExternalBepInEx(instanceRoot);
        var loader = new LoaderManifest
        {
            Id = "modding-api-77",
            Name = "Modding API",
            Version = "77",
            DownloadUrl = "https://example.invalid/loader.zip",
            Sha256 = new string('A', 64),
            SupportedBuildIds = ["1.5.78.11833"]
        };
        var record = Instance("1578", instanceRoot) with { BuildId = "1.5.78.11833" };
        await using var viewModel = new MainViewModel(test.CreateDirectory("app-data"))
        {
            VersionRoot = versionRoot
        };
        SetCatalog(viewModel, new GameCatalog { Loaders = [loader] });
        viewModel.SelectedInstance = new InstanceItemViewModel(record, record.BuildId, "BepInEx", 0);
        viewModel.SelectedLoader = loader;

        await viewModel.InstallOrSwitchLoaderCommand.ExecuteAsync(null);

        Assert.Contains(viewModel.Loc["ExternalLoaderBlocked"], viewModel.ErrorMessage);
        Assert.DoesNotContain("There is no installed loader receipt", viewModel.ErrorMessage);
    }

    [Theory]
    [InlineData("modding-api-77", "bepinex-5.4.23.4", true, false)]
    [InlineData("bepinex-5.4.23.4", "modding-api-77", true, false)]
    [InlineData("modding-api-77", "bepinex-5.4.23.4", false, false)]
    [InlineData("bepinex-5.4.23.4", "modding-api-77", false, true)]
    public async Task Loader_switch_with_managed_mod_receipt_is_blocked_without_changing_files(
        string currentLoaderId,
        string targetLoaderId,
        bool modEnabled,
        bool isLocal)
    {
        using var test = new TestDirectory();
        var versionRoot = test.CreateDirectory("versions");
        var instanceRoot = test.CreateDirectory("versions", "practice");
        var stateRoot = test.CreateDirectory("versions", ".crystalfly", "instances", "practice");
        var transactionRoot = test.CreateDirectory("versions", ".crystalfly", "transactions");
        var packageCacheRoot = test.CreateDirectory("versions", ".crystalfly", "packages");
        var packageRoot = test.CreateDirectory("packages");
        var currentPackage = Path.Combine(packageRoot, "current.zip");
        var targetPackage = Path.Combine(packageRoot, "target.zip");
        CreateZip(currentPackage, (LoaderPackageEntry(currentLoaderId), "current-loader"));
        CreateZip(targetPackage, (LoaderPackageEntry(targetLoaderId), "target-loader"));
        var currentLoader = LoaderManifestFor(currentLoaderId, currentPackage);
        var targetLoader = LoaderManifestFor(targetLoaderId, targetPackage);
        var loaderReceiptPath = Path.Combine(stateRoot, "loader.json");
        var loaderManager = new LoaderManager(
            instanceRoot,
            transactionRoot,
            loaderReceiptPath,
            packageCacheRoot);
        await loaderManager.InstallFromFileAsync(currentLoader, currentPackage);
        File.Copy(targetPackage, Path.Combine(packageCacheRoot, $"{targetLoader.Sha256}.zip"));

        var modRelativePath = currentLoaderId.StartsWith("bepinex-", StringComparison.OrdinalIgnoreCase)
            ? "BepInEx/plugins/Sample/mod.dll"
            : "hollow_knight_Data/Managed/Mods/Sample/mod.dll";
        var modPath = Path.Combine(instanceRoot, modRelativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(modPath)!);
        await File.WriteAllTextAsync(modPath, "managed-mod");
        var modReceiptPath = Path.Combine(test.CreateDirectory(
            "versions", ".crystalfly", "instances", "practice", "mods"), "sample.json");
        await AtomicJsonStore.WriteAsync(modReceiptPath, Receipt("sample", "1.0.0", modEnabled, isLocal) with
        {
            LoaderId = currentLoaderId,
            InstallRoot = Path.GetDirectoryName(modRelativePath)!.Replace('\\', '/'),
            Files =
            [
                new InstalledFileReceipt
                {
                    RelativePath = modRelativePath,
                    Sha256 = FileSha256(modPath)
                }
            ]
        });
        var originalLoaderReceipt = await File.ReadAllBytesAsync(loaderReceiptPath);
        var originalModReceipt = await File.ReadAllBytesAsync(modReceiptPath);
        var originalLoaderFile = await File.ReadAllBytesAsync(
            Path.Combine(instanceRoot, LoaderInstalledPath(currentLoaderId)));
        var originalModFile = await File.ReadAllBytesAsync(modPath);

        var record = Instance("practice", instanceRoot) with { BuildId = "1.5.78.11833" };
        await using var viewModel = new MainViewModel(test.CreateDirectory("app-data"))
        {
            VersionRoot = versionRoot
        };
        SetCatalog(viewModel, new GameCatalog { Loaders = [currentLoader, targetLoader] });
        viewModel.SelectedInstance = new InstanceItemViewModel(record, record.BuildId, currentLoaderId, 1);
        viewModel.SelectedLoader = targetLoader;

        await viewModel.InstallOrSwitchLoaderCommand.ExecuteAsync(null);

        Assert.Contains(viewModel.Loc["LoaderSwitchBlockedByMods"], viewModel.ErrorMessage);
        Assert.Equal(originalLoaderReceipt, await File.ReadAllBytesAsync(loaderReceiptPath));
        Assert.Equal(originalModReceipt, await File.ReadAllBytesAsync(modReceiptPath));
        Assert.Equal(originalLoaderFile, await File.ReadAllBytesAsync(
            Path.Combine(instanceRoot, LoaderInstalledPath(currentLoaderId))));
        Assert.Equal(originalModFile, await File.ReadAllBytesAsync(modPath));
    }
    [Theory]
    [InlineData("modding-api-77", "1.5.78.11833")]
    [InlineData("bepinex-5.4.23.4", "1.2.2.1")]
    [InlineData("bepinex-5.4.23.4", "steam-manifest-42")]
    [InlineData("bepinex-5.4.23.4", "unknown")]
    public async Task Repair_loader_uses_receipted_manifest_instead_of_selected_target(
        string currentLoaderId, string buildId)
    {
        using var test = new TestDirectory();
        var versionRoot = test.CreateDirectory("versions");
        var instanceRoot = test.CreateDirectory("versions", "practice");
        var stateRoot = test.CreateDirectory("versions", ".crystalfly", "instances", "practice");
        var transactionRoot = test.CreateDirectory("versions", ".crystalfly", "transactions");
        var packageCacheRoot = test.CreateDirectory("versions", ".crystalfly", "packages");
        var packageRoot = test.CreateDirectory("packages");
        var currentPackage = Path.Combine(packageRoot, "current.zip");
        var targetPackage = Path.Combine(packageRoot, "target.zip");
        var currentIsBepInEx = currentLoaderId.StartsWith("bepinex-", StringComparison.OrdinalIgnoreCase);
        CreateZip(currentPackage,
            (currentIsBepInEx ? "BepInEx/core/BepInEx.dll" : "MMHOOK_Assembly-CSharp.dll", "current-loader"));
        CreateZip(targetPackage,
            (currentIsBepInEx ? "MMHOOK_Assembly-CSharp.dll" : "BepInEx/core/BepInEx.dll", "target-loader"));
        var currentLoader = LoaderManifestFor(currentLoaderId, currentPackage);
        if (currentIsBepInEx)
        {
            currentLoader = currentLoader with { SupportedBuildIds = ["1.5.12620.0"] };
        }
        var targetLoader = LoaderManifestFor(currentIsBepInEx ? "modding-api-77" : "bepinex-5.4.23.4", targetPackage);
        var loaderReceiptPath = Path.Combine(stateRoot, "loader.json");
        var manager = new LoaderManager(
            instanceRoot,
            transactionRoot,
            loaderReceiptPath,
            packageCacheRoot);
        await manager.InstallFromFileAsync(currentLoader, currentPackage);
        File.Copy(currentPackage, Path.Combine(packageCacheRoot, $"{currentLoader.Sha256}.zip"));
        var installedPath = Path.Combine(instanceRoot, LoaderInstalledPath(currentLoader.Id));
        await File.WriteAllTextAsync(installedPath, "drifted");

        var record = Instance("practice", instanceRoot) with { BuildId = buildId };
        await using var viewModel = new MainViewModel(test.CreateDirectory("app-data"))
        {
            VersionRoot = versionRoot,
            SelectedInstance = new InstanceItemViewModel(record, record.BuildId, "Drifted", 0),
            SelectedLoader = targetLoader
        };
        SetCatalog(viewModel, new GameCatalog { Loaders = [currentLoader, targetLoader] });

        await viewModel.RepairLoaderCommand.ExecuteAsync(null);

        Assert.Null(viewModel.ErrorMessage);
        Assert.Equal("current-loader", await File.ReadAllTextAsync(installedPath));
        Assert.Equal(currentLoader.Id, (await manager.GetReceiptAsync())?.PackageId);
    }

    [Fact]
    public async Task Repair_orphaned_loader_uses_installed_mod_loader_receipt()
    {
        using var test = new TestDirectory();
        var versionRoot = test.CreateDirectory("versions");
        var instanceRoot = test.CreateDirectory("versions", "practice");
        var stateRoot = test.CreateDirectory("versions", ".crystalfly", "instances", "practice");
        var packageCacheRoot = test.CreateDirectory("versions", ".crystalfly", "packages");
        var packageRoot = test.CreateDirectory("packages");
        var currentPackage = Path.Combine(packageRoot, "current.zip");
        var targetPackage = Path.Combine(packageRoot, "target.zip");
        CreateZip(currentPackage, ("BepInEx/core/BepInEx.dll", "current-loader"));
        CreateZip(targetPackage, ("MMHOOK_Assembly-CSharp.dll", "target-loader"));
        var currentLoader = LoaderManifestFor("bepinex-5.4.23.4", currentPackage);
        var targetLoader = LoaderManifestFor("modding-api-77", targetPackage);
        File.Copy(currentPackage, Path.Combine(packageCacheRoot, $"{currentLoader.Sha256}.zip"));
        var modRelativePath = "BepInEx/plugins/Sample/mod.dll";
        var modPath = Path.Combine(instanceRoot, modRelativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(modPath)!);
        await File.WriteAllTextAsync(modPath, "managed-mod");
        var modReceiptRoot = test.CreateDirectory(
            "versions", ".crystalfly", "instances", "practice", "mods");
        await AtomicJsonStore.WriteAsync(Path.Combine(modReceiptRoot, "sample.json"),
            Receipt("sample", "1.0.0", enabled: true) with
            {
                LoaderId = currentLoader.Id,
                InstallRoot = "BepInEx/plugins/Sample",
                Files =
                [
                    new InstalledFileReceipt
                    {
                        RelativePath = modRelativePath,
                        Sha256 = FileSha256(modPath)
                    }
                ]
            });

        var record = Instance("practice", instanceRoot) with { BuildId = "1.5.78.11833" };
        await using var viewModel = new MainViewModel(test.CreateDirectory("app-data"))
        {
            VersionRoot = versionRoot,
            SelectedInstance = new InstanceItemViewModel(record, record.BuildId, "Drifted", 1),
            SelectedLoader = targetLoader
        };
        SetCatalog(viewModel, new GameCatalog { Loaders = [currentLoader, targetLoader] });

        SetPrivateField(viewModel, "detailsLoadGeneration", 1L);
        await InvokeLoadInstanceDetailsAsync(viewModel, record, 1);
        Assert.Equal(viewModel.Loc["LoaderReceiptRecoveryAvailable"], viewModel.LoaderVerificationStatus);

        await viewModel.RepairLoaderCommand.ExecuteAsync(null);

        Assert.Null(viewModel.ErrorMessage);
        Assert.True(File.Exists(Path.Combine(instanceRoot, LoaderInstalledPath(currentLoader.Id))));
        Assert.True(File.Exists(modPath));
        var recovered = await AtomicJsonStore.ReadAsync<InstalledPackageReceipt>(Path.Combine(stateRoot, "loader.json"));
        Assert.Equal(currentLoader.Id, recovered.PackageId);
    }

    [Fact]
    public async Task Loader_uninstall_with_managed_mod_receipt_is_blocked_before_loader_changes()
    {
        using var test = new TestDirectory();
        var versionRoot = test.CreateDirectory("versions");
        var instanceRoot = test.CreateDirectory("versions", "practice");
        var stateRoot = test.CreateDirectory("versions", ".crystalfly", "instances", "practice");
        var transactionRoot = test.CreateDirectory("versions", ".crystalfly", "transactions");
        var packageRoot = test.CreateDirectory("packages");
        var package = Path.Combine(packageRoot, "loader.zip");
        CreateZip(package, ("BepInEx/core/BepInEx.dll", "loader"));
        var loader = LoaderManifestFor("bepinex-5.4.23.4", package);
        var manager = new LoaderManager(
            instanceRoot,
            transactionRoot,
            Path.Combine(stateRoot, "loader.json"));
        await manager.InstallFromFileAsync(loader, package);
        var modPath = Path.Combine(instanceRoot, "BepInEx", "plugins", "Sample", "mod.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(modPath)!);
        await File.WriteAllTextAsync(modPath, "managed-mod");
        var modReceiptRoot = test.CreateDirectory(
            "versions", ".crystalfly", "instances", "practice", "mods");
        await AtomicJsonStore.WriteAsync(Path.Combine(modReceiptRoot, "sample.json"),
            Receipt("sample", "1.0.0", enabled: true) with
            {
                LoaderId = loader.Id,
                InstallRoot = "BepInEx/plugins/Sample"
            });
        var originalReceipt = await File.ReadAllBytesAsync(Path.Combine(stateRoot, "loader.json"));

        var record = Instance("practice", instanceRoot) with { BuildId = "1.5.78.11833" };
        await using var viewModel = new MainViewModel(test.CreateDirectory("app-data"))
        {
            VersionRoot = versionRoot,
            SelectedInstance = new InstanceItemViewModel(record, record.BuildId, "BepInEx", 1)
        };
        SetCatalog(viewModel, new GameCatalog { Loaders = [loader] });

        await viewModel.UninstallLoaderCommand.ExecuteAsync(null);

        Assert.Contains(viewModel.Loc["LoaderUninstallBlockedByMods"], viewModel.ErrorMessage);
        Assert.Equal(originalReceipt, await File.ReadAllBytesAsync(Path.Combine(stateRoot, "loader.json")));
        Assert.True(File.Exists(Path.Combine(instanceRoot, LoaderInstalledPath(loader.Id))));
        Assert.True(File.Exists(modPath));
    }

    [Fact]
    public async Task Dispose_is_idempotent_and_waits_for_running_commands_before_releasing_steam()
    {
        var launchStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLaunch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var downloadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var downloadCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDownloadCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var events = new ConcurrentQueue<string>();
        var viewModel = new MainViewModel(
            applicationData.CreateDirectory("app-data"),
            async () =>
            {
                launchStarted.SetResult();
                await releaseLaunch.Task;
                events.Enqueue("launch-complete");
            },
            async cancellationToken =>
            {
                downloadStarted.SetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }
                finally
                {
                    downloadCancelled.SetResult();
                    await releaseDownloadCleanup.Task;
                    events.Enqueue("download-complete");
                }
            },
            () =>
            {
                events.Enqueue("steam-disposed");
                return Task.CompletedTask;
            });

        var launch = viewModel.LaunchGameCommand.ExecuteAsync(null);
        var download = viewModel.DownloadBuildCommand.ExecuteAsync(null);
        await Task.WhenAll(launchStarted.Task, downloadStarted.Task);

        var firstDispose = viewModel.DisposeAsync().AsTask();
        var secondDispose = viewModel.DisposeAsync().AsTask();

        Assert.Same(firstDispose, secondDispose);
        await downloadCancelled.Task;
        Assert.False(firstDispose.IsCompleted);

        releaseLaunch.SetResult();
        await launch;
        Assert.False(firstDispose.IsCompleted);

        releaseDownloadCleanup.SetResult();
        await Task.WhenAll(download, firstDispose);

        Assert.Equal(
            ["launch-complete", "download-complete", "steam-disposed"],
            events.ToArray());
    }

    [Fact]
    public async Task Steam_sign_in_failure_is_reported_without_faulting_the_command()
    {
        var viewModel = new MainViewModel(
            applicationData.CreateDirectory("app-data"),
            launchOverride: null,
            downloadOverride: null,
            disposeSteamOverride: null,
            qrSignInOverride: _ => Task.FromException<RefreshTokenCredential>(new Exception("poll failed")));

        await viewModel.SignInWithQrCommand.ExecuteAsync(null);

        Assert.Equal(string.Format(viewModel.Loc.Culture, viewModel.Loc["SteamErrorPrefix"], "登录状态查询失败。"), viewModel.ErrorMessage);
        Assert.Equal(viewModel.Loc["SteamNotSignedIn"], viewModel.SteamStatus);
        Assert.False(viewModel.IsSteamLoggedIn);
    }

    [Fact]
    public async Task Password_sign_in_succeeds_and_remembers_credentials()
    {
        string root = applicationData.CreateDirectory("password-sign-in");
        string? receivedUsername = null;
        string? receivedPassword = null;
        await using var viewModel = new MainViewModel(
            root,
            passwordSignInOverride: (username, password, _) =>
            {
                receivedUsername = username;
                receivedPassword = password;
                return Task.FromResult(new RefreshTokenCredential("runner", "token"));
            })
        {
            SteamUsername = "runner",
            SteamPassword = "hunter2"
        };
        viewModel.IsPasswordLoginVisible = true;

        await viewModel.SignInWithPasswordCommand.ExecuteAsync(null);

        Assert.True(viewModel.IsSteamLoggedIn);
        Assert.Equal("runner", viewModel.SteamStatus);
        Assert.Equal("runner", receivedUsername);
        Assert.Equal("hunter2", receivedPassword);
        Assert.False(viewModel.IsPasswordLoginVisible);
        Assert.True(File.Exists(Path.Combine(root, "steam-credentials.dat")));
    }

    [Fact]
    public async Task Password_sign_in_failure_is_reported_without_faulting_the_command()
    {
        var viewModel = new MainViewModel(
            applicationData.CreateDirectory("password-fail"),
            passwordSignInOverride: (_, _, _) =>
                Task.FromException<RefreshTokenCredential>(new Exception("bad password")));
        viewModel.SteamUsername = "runner";
        viewModel.SteamPassword = "wrong";

        await viewModel.SignInWithPasswordCommand.ExecuteAsync(null);

        Assert.Equal(string.Format(viewModel.Loc.Culture, viewModel.Loc["SteamErrorPrefix"], "密码错误。"), viewModel.ErrorMessage);
        Assert.Equal(viewModel.Loc["SteamNotSignedIn"], viewModel.SteamStatus);
        Assert.False(viewModel.IsSteamLoggedIn);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Password_sign_in_remembers_the_submitted_credentials_when_fields_change(bool hidePanel)
    {
        string root = applicationData.CreateDirectory("password-edited-during-login");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var viewModel = new MainViewModel(root,
            passwordSignInOverride: async (username, password, cancellationToken) =>
            {
                Assert.Equal("runner", username);
                Assert.Equal("submitted-password", password);
                started.TrySetResult();
                await release.Task.WaitAsync(cancellationToken);
                return new RefreshTokenCredential("runner", "token");
            })
        {
            SteamUsername = "runner",
            SteamPassword = "submitted-password",
            IsPasswordLoginVisible = true
        };
        var signIn = viewModel.SignInWithPasswordCommand.ExecuteAsync(null);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (hidePanel)
        {
            viewModel.TogglePasswordLoginCommand.Execute(null);
        }
        else
        {
            viewModel.SteamUsername = "edited-account";
            viewModel.SteamPassword = "edited-password";
        }
        release.SetResult();
        await signIn.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(viewModel.IsSteamLoggedIn);
        Assert.Null(viewModel.ErrorMessage);
        var stored = await new DpapiCredentialStore(Path.Combine(root, "steam-credentials.dat")).LoadAsync();
        Assert.Equal(new SteamUsernameCredential("runner", "submitted-password"), stored);
    }

    [Fact]
    public async Task Disposal_waits_for_password_sign_in_cleanup_before_releasing_dependencies()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var viewModel = new MainViewModel(applicationData.CreateDirectory("password-close"),
            passwordSignInOverride: async (_, _, cancellationToken) =>
            {
                started.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                    return new RefreshTokenCredential("runner", "token");
                }
                finally
                {
                    cancelled.TrySetResult();
                    await releaseCleanup.Task;
                }
            })
        {
            SteamUsername = "runner",
            SteamPassword = "submitted-password"
        };
        var signIn = viewModel.SignInWithPasswordCommand.ExecuteAsync(null);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var disposal = viewModel.DisposeAsync().AsTask();
        bool disposedBeforeCleanup;
        try
        {
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.WhenAny(disposal, Task.Delay(100));
            disposedBeforeCleanup = disposal.IsCompleted;
        }
        finally
        {
            releaseCleanup.TrySetResult();
        }
        var failure = await Record.ExceptionAsync(() =>
            Task.WhenAll(signIn, disposal).WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.Null(failure);
        Assert.False(disposedBeforeCleanup);
        Assert.False(viewModel.IsSteamLoggedIn);
    }

    [Fact]
    public async Task Password_sign_in_requires_username_and_password()
    {
        var signInCalled = false;
        var viewModel = new MainViewModel(
            applicationData.CreateDirectory("password-required"),
            passwordSignInOverride: (_, _, _) =>
            {
                signInCalled = true;
                return Task.FromResult(new RefreshTokenCredential("runner", "token"));
            });

        await viewModel.SignInWithPasswordCommand.ExecuteAsync(null);

        Assert.False(signInCalled);
        Assert.Equal(viewModel.Loc["SteamCredentialsRequired"], viewModel.ErrorMessage);
        Assert.False(viewModel.IsSteamLoggedIn);
    }

    [Fact]
    public async Task Password_sign_in_cancelled_by_user_is_silent()
    {
        var viewModel = new MainViewModel(
            applicationData.CreateDirectory("password-cancel"),
            passwordSignInOverride: (_, _, _) =>
                Task.FromException<RefreshTokenCredential>(new OperationCanceledException()));
        viewModel.SteamUsername = "runner";
        viewModel.SteamPassword = "hunter2";

        await viewModel.SignInWithPasswordCommand.ExecuteAsync(null);

        Assert.Null(viewModel.ErrorMessage);
        Assert.Equal(viewModel.Loc["SteamNotSignedIn"], viewModel.SteamStatus);
        Assert.False(viewModel.IsSteamLoggedIn);
    }

    [Fact]
    public async Task Toggle_password_login_switches_panel_and_clears_password()
    {
        var viewModel = new MainViewModel(applicationData.CreateDirectory("toggle-panel"));
        viewModel.SteamPassword = "hunter2";

        viewModel.TogglePasswordLoginCommand.Execute(null);
        Assert.True(viewModel.IsPasswordLoginVisible);

        viewModel.TogglePasswordLoginCommand.Execute(null);
        Assert.False(viewModel.IsPasswordLoginVisible);
        Assert.Equal(string.Empty, viewModel.SteamPassword);
    }

    [Fact]
    public async Task Sign_out_clears_remembered_password_credentials()
    {
        string root = applicationData.CreateDirectory("sign-out-credentials");
        await using var viewModel = new MainViewModel(
            root,
            passwordSignInOverride: (_, _, _) =>
                Task.FromResult(new RefreshTokenCredential("runner", "token")));
        viewModel.SteamUsername = "runner";
        viewModel.SteamPassword = "hunter2";
        await viewModel.SignInWithPasswordCommand.ExecuteAsync(null);
        Assert.True(File.Exists(Path.Combine(root, "steam-credentials.dat")));

        await viewModel.SignOutSteamCommand.ExecuteAsync(null);

        Assert.False(File.Exists(Path.Combine(root, "steam-credentials.dat")));
        Assert.Equal(string.Empty, viewModel.SteamUsername);
        Assert.Equal(string.Empty, viewModel.SteamPassword);
        Assert.False(viewModel.IsPasswordLoginVisible);
    }

    [Fact]
    public async Task Steam_sign_in_retries_transient_connection_failures_before_showing_the_QR_code()
    {
        var attempts = 0;
        await using var viewModel = new MainViewModel(
            applicationData.CreateDirectory("steam-retry"),
            qrSignInOverride: _ => Interlocked.Increment(ref attempts) < 3
                ? Task.FromException<RefreshTokenCredential>(new HttpRequestException("connection reset"))
                : Task.FromResult(new RefreshTokenCredential("runner", "token")));

        await viewModel.SignInWithQrCommand.ExecuteAsync(null);

        Assert.Equal(3, attempts);
        Assert.True(viewModel.IsSteamLoggedIn);
        Assert.Equal("runner", viewModel.SteamStatus);
    }

    [Fact]
    public async Task Returning_online_reconnects_saved_Steam_session_only_for_unpaused_downloads()
    {
        using var test = new TestDirectory();
        var root = test.CreateDirectory("app-data");
        File.WriteAllText(Path.Combine(root, "steam-token.dat"), "fixture");
        await using var model = new MainViewModel(root);
        var queue = model.DownloadCenter.DownloadQueue;
        var reconnects = 0;
        SetPrivateField(model, "steamReconnect", new Func<Task>(async () =>
        {
            await queue.ResumeSteamDownloadsAsync();
            Interlocked.Increment(ref reconnects);
        }));
        await queue.InitializeAsync();
        model.IsOfflineMode = true;
        var group = SteamDownloadQueueGroupFactory.Create("public", "Fixture", null, test.CreateDirectory("versions"), "offline");
        await queue.EnqueueAsync(group);
        Assert.Equal(DownloadQueueGroupState.WaitingForNetwork, queue.Groups.Single().State);
        model.IsOfflineMode = false;
        await WaitUntilAsync(() => Volatile.Read(ref reconnects) == 1
            && queue.Groups.Single().Stage == "Waiting for Steam login");
        await queue.PauseSteamDownloadsAsync(userInitiated: true);
        model.IsOfflineMode = true;
        model.IsOfflineMode = false;
        await GetPrivateAssignableField<Task>(model, "steamReconnectTask").WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, reconnects);
        Assert.True(queue.Groups.Single().IsUserPaused);
        await queue.CancelAsync(group.Id);
    }

    [Fact]
    public async Task System_proxy_change_pauses_Steam_work_and_reconnects_the_saved_account()
    {
        string root = applicationData.CreateDirectory("proxy-change");
        File.WriteAllText(Path.Combine(root, "steam-token.dat"), "fixture");
        var snapshots = new Queue<SystemProxySnapshot>(
        [
            SystemProxySnapshot.Direct,
            new(true, "HTTP", "127.0.0.1:7890", null)
        ]);
        using var proxy = new SystemProxyService(
            WebRequest.GetSystemWebProxy,
            () => snapshots.Dequeue(),
            startMonitoring: false);
        await using var viewModel = new MainViewModel(root, systemProxyOverride: proxy);
        var reconnects = 0;
        SetPrivateField(
            viewModel,
            "steamReconnect",
            new Func<Task>(() =>
            {
                Interlocked.Increment(ref reconnects);
                return Task.CompletedTask;
            }));

        proxy.Refresh();

        await WaitUntilAsync(() => Volatile.Read(ref reconnects) == 1);
        Assert.Equal(viewModel.Loc["SteamProxyDetected"], viewModel.SteamNetworkStatus);
    }

    [Fact]
    public async Task System_proxy_change_automatically_requests_a_fresh_QR_code()
    {
        string root = applicationData.CreateDirectory("proxy-change-qr");
        var snapshots = new Queue<SystemProxySnapshot>(
        [
            SystemProxySnapshot.Direct,
            new(true, "HTTP", "127.0.0.1:7890", null)
        ]);
        using var proxy = new SystemProxyService(
            WebRequest.GetSystemWebProxy,
            () => snapshots.Dequeue(),
            startMonitoring: false);
        var firstAttemptStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        await using var viewModel = new MainViewModel(
            root,
            qrSignInOverride: async cancellationToken =>
            {
                if (Interlocked.Increment(ref attempts) == 1)
                {
                    firstAttemptStarted.SetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }
                return new RefreshTokenCredential("runner", "token");
            },
            systemProxyOverride: proxy);

        await SignInAndChangeProxyAsync();

        await WaitUntilAsync(() => Volatile.Read(ref attempts) == 2 && viewModel.IsSteamLoggedIn);
        Assert.Equal("runner", viewModel.SteamStatus);

        async Task SignInAndChangeProxyAsync()
        {
            Task signIn = viewModel.SignInWithQrCommand.ExecuteAsync(null);
            await firstAttemptStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            proxy.Refresh();
            await signIn;
        }
    }

    [Fact]
    public async Task Dispose_cancels_and_waits_for_running_Steam_sign_in()
    {
        var signInStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var signInCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSignInCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var viewModel = new MainViewModel(
            applicationData.CreateDirectory("app-data"),
            launchOverride: null,
            downloadOverride: null,
            disposeSteamOverride: null,
            qrSignInOverride: async cancellationToken =>
            {
                signInStarted.SetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                    return new RefreshTokenCredential("unused", "unused");
                }
                finally
                {
                    signInCancelled.SetResult();
                    await releaseSignInCleanup.Task;
                }
            });

        var signIn = viewModel.SignInWithQrCommand.ExecuteAsync(null);
        await signInStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var dispose = viewModel.DisposeAsync().AsTask();

        await signInCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(dispose.IsCompleted);
        releaseSignInCleanup.SetResult();
        await Task.WhenAll(signIn, dispose).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(viewModel.Loc["SteamNotSignedIn"], viewModel.SteamStatus);
    }

    [Fact]
    public async Task Steam_sign_in_does_not_start_after_disposal()
    {
        var signInCalled = false;
        var viewModel = new MainViewModel(
            applicationData.CreateDirectory("app-data"),
            launchOverride: null,
            downloadOverride: null,
            disposeSteamOverride: null,
            qrSignInOverride: _ =>
            {
                signInCalled = true;
                return Task.FromResult(new RefreshTokenCredential("unused", "unused"));
            });

        await viewModel.DisposeAsync();
        await viewModel.SignInWithQrCommand.ExecuteAsync(null);

        Assert.False(signInCalled);
    }

    [Fact]
    public async Task Settings_changes_after_disposal_do_not_start_background_writes()
    {
        var root = applicationData.CreateDirectory("disposed-settings");
        var viewModel = new MainViewModel(root);
        await viewModel.DisposeAsync();

        viewModel.CompleteOnboarding();
        await GetPrivateAssignableField<Task>(viewModel, "settingsSaveQueue");

        Assert.False(File.Exists(Path.Combine(root, "settings.json")));
    }

    [Fact]
    public async Task Steam_download_failure_is_reported_without_faulting_the_command()
    {
        var viewModel = new MainViewModel(
            applicationData.CreateDirectory("app-data"),
            launchOverride: null,
            downloadOverride: _ => Task.FromException(new HttpRequestException("CDN unavailable")),
            disposeSteamOverride: null);

        await viewModel.DownloadBuildCommand.ExecuteAsync(null);

        Assert.Equal(string.Format(viewModel.Loc.Culture, viewModel.Loc["SteamErrorPrefix"], "CDN 暂时不可用。"), viewModel.ErrorMessage);
        Assert.Equal(viewModel.Loc["DownloadFailed"], viewModel.DownloadStatus);
    }

    [Fact]
    public async Task Steam_download_command_enqueues_selected_build_and_deduplicates_target()
    {
        using var test = new TestDirectory();
        var applicationDataRoot = test.CreateDirectory("app-data");
        var versionRoot = test.CreateDirectory("versions");
        var executor = new WaitingQueueExecutor();
        var queue = new DownloadQueueService(
            Path.Combine(applicationDataRoot, "download-queue.json"),
            executor,
            static () => false,
            TimeSpan.FromMilliseconds(10));
        await using var viewModel = new MainViewModel(
            applicationDataRoot,
            launchOverride: null,
            downloadOverride: null,
            disposeSteamOverride: null,
            qrSignInOverride: null,
            downloadQueueOverride: queue,
            steamLoggedOnOverride: static () => true)
        {
            VersionRoot = versionRoot,
            IsSteamLoggedIn = true,
            SelectedDownloadBuild = new DownloadBuildOption(
                "1.5.78.11833",
                "1.5.78",
                123456789UL)
        };

        await viewModel.DownloadBuildCommand.ExecuteAsync(null);
        await executor.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await viewModel.DownloadBuildCommand.ExecuteAsync(null);
        InvokeApplyPendingDownloadQueueProjection(viewModel);

        var group = Assert.Single(queue.Groups);
        Assert.Equal(DownloadQueueGroupKind.AssetInstall, group.Kind);
        Assert.Equal(
            Path.Combine(versionRoot, "Hollow Knight 1.5.78"),
            group.TargetInstanceRoot);
        var item = Assert.Single(group.Items);
        Assert.Equal("steam:1.5.78.11833", item.PackageId);
        Assert.Equal("123456789", item.PackagePath);
        Assert.Equal("steam-depot", item.LoaderId);
        Assert.Single(viewModel.DownloadCenter.DownloadQueueGroups);
        Assert.Equal(viewModel.Loc["QueueTaskAlreadyExists"], viewModel.DownloadStatus);
    }

    [Fact]
    public void Clone_name_rejects_whitespace()
    {
        var viewModel = CreateViewModel();
        viewModel.CloneInstanceName = "   ";

        Assert.False(viewModel.CanCloneInstance);

        viewModel.CloneInstanceName = "Practice";

        Assert.True(viewModel.CanCloneInstance);
    }

    [Theory]
    [InlineData(InstancePurpose.General)]
    [InlineData(InstancePurpose.OfficialSpeedrun)]
    public async Task Instance_storage_commands_round_trip_resources_and_keep_selection(InstancePurpose purpose)
    {
        using var test = new TestDirectory();
        var applicationDataRoot = test.CreateDirectory("app-data");
        var versionRoot = test.CreateDirectory("versions");
        var instanceRoot = test.CreateDirectory("versions", "source");
        var data = test.CreateDirectory("versions", "source", "hollow_knight_Data");
        await File.WriteAllTextAsync(Path.Combine(instanceRoot, "hollow_knight.exe"), "game");
        await File.WriteAllTextAsync(Path.Combine(data, "globalgamemanagers"), "game");
        var resource = Path.Combine(data, "sharedassets0.assets");
        await File.WriteAllBytesAsync(resource, new byte[1024 * 1024]);
        var record = Instance("source", instanceRoot) with { Name = "Source", Purpose = purpose };
        await InstanceSidecar.SaveAsync(record);
        await using var vm = new MainViewModel(applicationDataRoot)
        {
            VersionRoot = versionRoot,
            SelectedInstance = new InstanceItemViewModel(record, record.BuildId, "Vanilla", 0)
        };
        await vm.Instances.OptimizeSelectedStorageCommand.ExecuteAsync(null);
        Assert.Null(vm.ErrorMessage);
        Assert.Equal(record.Id, vm.SelectedInstance?.Id);
        Assert.True(vm.SelectedInstance!.Record.UsesSharedContent);
        Assert.Throws<UnauthorizedAccessException>(() => File.WriteAllText(resource, "edit"));
        await vm.Instances.MaterializeSelectedStorageCommand.ExecuteAsync(null);
        Assert.Null(vm.ErrorMessage);
        Assert.Equal(record.Id, vm.SelectedInstance?.Id);
        Assert.False(vm.SelectedInstance!.Record.UsesSharedContent);
        Assert.Equal(1024 * 1024, new FileInfo(resource).Length);
        await File.WriteAllTextAsync(resource, "independent edit");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Clone_success_requests_one_completion_toast(bool shared)
    {
        using var test = new TestDirectory();
        var applicationDataRoot = test.CreateDirectory("app-data");
        var versionRoot = test.CreateDirectory("versions");
        var instanceRoot = test.CreateDirectory("versions", "source");
        await File.WriteAllTextAsync(Path.Combine(instanceRoot, "hollow_knight.exe"), string.Empty);
        await File.WriteAllTextAsync(
            Path.Combine(test.CreateDirectory("versions", "source", "hollow_knight_Data"), "globalgamemanagers"),
            string.Empty);
        var record = Instance("source", instanceRoot) with { Name = "Source" };
        await InstanceSidecar.SaveAsync(record);
        await using var viewModel = new MainViewModel(applicationDataRoot)
        {
            VersionRoot = versionRoot,
            SelectedInstance = new InstanceItemViewModel(record, record.BuildId, "Vanilla", 0),
            CloneInstanceName = "Clone",
            CurrentPage = "Versions"
        };
        var notifications = new List<string>();
        viewModel.ToastRequested += notifications.Add;

        var titles = new List<string>();
        viewModel.Loading.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(LoadingProgress.Title) && viewModel.Loading.Title.Length > 0)
                titles.Add(viewModel.Loading.Title);
        };
        await (shared ? viewModel.Instances.CloneSelectedInstanceCommand
            : viewModel.Instances.CloneIndependentInstanceCommand).ExecuteAsync(null);

        Assert.Null(viewModel.ErrorMessage);
        Assert.Equal(viewModel.Loc["OperationComplete"], Assert.Single(notifications));
        Assert.Equal("Clone", viewModel.SelectedInstance?.Name);
        Assert.Contains(viewModel.Loc[shared ? "LoadingCloneShared" : "LoadingCloneIndependent"], Assert.Single(titles));
        Assert.False(viewModel.IsBusy);
        Assert.Empty(viewModel.Loading.Message);
        Assert.NotEqual(record.Id, viewModel.SelectedInstance?.Id);
        Assert.Equal(record.Id, viewModel.SelectedInstance?.Record.ParentInstanceId);
        Assert.Equal("Versions", viewModel.CurrentPage);
    }

    [Fact]
    public void Mod_market_jump_uses_exact_current_loader_inspection_and_clears_unknown_loader()
    {
        var viewModel = CreateViewModel();
        var record = Instance("practice", applicationData.CreateDirectory("market-jump", "practice"));
        SetPrivateField(
            viewModel,
            "<SelectedInstance>k__BackingField",
            new InstanceItemViewModel(record, record.BuildId, "BepInEx", 1));
        SetCatalog(viewModel, new GameCatalog
        {
            Mods =
            [
                Manifest("modding", "1.0.0") with
                {
                    LoaderId = "modding-api-77",
                    SupportedBuildIds = [record.BuildId]
                },
                Manifest("plugin", "1.0.0") with
                {
                    LoaderId = "bepinex-5.4.23.4",
                    SupportedBuildIds = [record.BuildId]
                }
            ]
        });
        InvokeRebuildMarketCatalog(viewModel);
        SetCurrentLoaderInspection(viewModel, new LoaderInspection
        {
            State = LoaderState.BepInEx,
            PackageId = "bepinex-5.4.23.4",
            Version = "5.4.23.4",
            Ownership = LoaderOwnership.External
        });

        viewModel.OpenModMarketForSelectedInstanceCommand.Execute(null);

        Assert.Equal("bepinex-5.4.23.4", viewModel.SelectedMarketLoaderOption?.Value);

        SetCurrentLoaderInspection(viewModel, new LoaderInspection
        {
            State = LoaderState.Drifted,
            Ownership = LoaderOwnership.External
        });
        viewModel.OpenModMarketForSelectedInstanceCommand.Execute(null);

        Assert.Null(viewModel.SelectedMarketLoaderOption);
    }

    [Theory]
    [InlineData(@"..\..\outside")]
    [InlineData(@"C:\outside")]
    [InlineData(@"\\server\share\outside")]
    [InlineData("nested/child")]
    [InlineData(@"nested\child")]
    public void Download_instance_name_rejects_invalid_catalog_display_version(string displayVersion)
    {
        using var test = new TestDirectory();
        var viewModel = CreateViewModel();
        viewModel.VersionRoot = test.CreateDirectory("versions");

        var exception = Assert.Throws<TargetInvocationException>(() =>
            InvokeUniqueInstanceName(viewModel, displayVersion));

        Assert.IsType<ArgumentException>(exception.InnerException);
    }

    [Fact]
    public void Download_instance_name_reserves_space_for_conflict_suffix()
    {
        using var test = new TestDirectory();
        var versionRoot = test.CreateDirectory("versions");
        var viewModel = CreateViewModel();
        viewModel.VersionRoot = versionRoot;
        var displayVersion = new string('x', 255 - "Hollow Knight ".Length);
        File.WriteAllText(Path.Combine(versionRoot, $"Hollow Knight {displayVersion}"), "occupied");

        var name = InvokeUniqueInstanceName(viewModel, displayVersion);

        Assert.EndsWith(" (2)", name, StringComparison.Ordinal);
        Assert.True(name.Length <= 255);
    }

    [Theory]
    [InlineData(GameId.HollowKnight, "Hollow Knight")]
    [InlineData(GameId.Silksong, "Hollow Knight Silksong")]
    public void Download_instance_name_skips_an_existing_file(GameId gameId, string directoryName)
    {
        using var test = new TestDirectory();
        var versionRoot = test.CreateDirectory("versions");
        File.WriteAllText(Path.Combine(versionRoot, $"{directoryName} 1.5"), "occupied");
        var viewModel = CreateViewModel();
        SetPrivateField(viewModel, "settings", new CrystalflySettings { SelectedGameId = gameId });
        viewModel.VersionRoot = versionRoot;

        var name = InvokeUniqueInstanceName(viewModel, "1.5");

        Assert.Equal($"{directoryName} 1.5 (2)", name);
    }

    [Fact]
    public void Busy_state_locks_navigation_but_a_running_game_allows_browsing()
    {
        var viewModel = CreateViewModel();
        Assert.True(viewModel.CanNavigate);

        viewModel.IsBusy = true;
        Assert.False(viewModel.CanNavigate);

        viewModel.IsBusy = false;
        viewModel.IsGameRunning = true;
        Assert.True(viewModel.CanNavigate);
    }

    [Fact]
    public async Task Instance_row_selection_returns_to_launch_and_settings_targets_its_row()
    {
        await using var viewModel = CreateViewModel();
        var first = new InstanceItemViewModel(
            Instance("first", applicationData.CreateDirectory("versions", "first")),
            "1.5.78.11833",
            "Vanilla",
            0);
        var second = new InstanceItemViewModel(
            Instance("second", applicationData.CreateDirectory("versions", "second")),
            "1.4.3.2",
            "Vanilla",
            0);
        viewModel.SelectedInstance = first;
        viewModel.CurrentPage = "Versions";

        viewModel.Instances.SelectInstanceForLaunchCommand.Execute(second);

        Assert.Same(second, viewModel.SelectedInstance);
        Assert.Equal("Launch", viewModel.CurrentPage);

        viewModel.OpenInstanceSettingsCommand.Execute(first);

        Assert.Same(first, viewModel.SelectedInstance);
        Assert.Equal("Manage", viewModel.CurrentPage);
        Assert.Equal("Overview", viewModel.CurrentManageTab);
    }

    [Fact]
    public async Task Delete_instance_runs_condition_check_inside_coordinator_and_selects_next()
    {
        InstanceRecord? deleted = null;
        InstanceDeletionConditions? evaluated = null;
        await using var viewModel = new MainViewModel(
            applicationData.CreateDirectory("delete-app-data"),
            instanceDeletionOverride: async (record, conditionEvaluator, cancellationToken) =>
            {
                deleted = record;
                evaluated = await conditionEvaluator(cancellationToken);
                return new InstanceDeletionResult(
                    record.Id,
                    record.RootPath,
                    Path.Combine(record.RootPath, "pending"),
                    CleanupCompleted: true,
                    CleanupError: null);
            });
        viewModel.VersionRoot = applicationData.CreateDirectory("delete-versions");
        var first = new InstanceItemViewModel(
            Instance("first", applicationData.CreateDirectory("delete-versions", "first")),
            "1.5.78.11833",
            "Vanilla",
            0);
        var second = new InstanceItemViewModel(
            Instance("second", applicationData.CreateDirectory("delete-versions", "second")),
            "1.4.3.2",
            "Vanilla",
            0);
        viewModel.Instances.Instances.Add(first);
        viewModel.Instances.Instances.Add(second);
        viewModel.SelectedInstance = first;
        viewModel.CurrentPage = "Versions";

        await viewModel.Instances.DeleteInstanceCommand.ExecuteAsync(first);

        Assert.Same(first.Record, deleted);
        Assert.NotNull(evaluated);
        Assert.False(evaluated.HasBlockingQueueTasks);
        Assert.True(evaluated.TransactionsHealthy);
        Assert.DoesNotContain(first, viewModel.Instances.Instances);
        Assert.Same(second, viewModel.SelectedInstance);
        Assert.Equal("Versions", viewModel.CurrentPage);

        viewModel.CurrentPage = "Manage";
        await viewModel.Instances.DeleteInstanceCommand.ExecuteAsync(second);
        Assert.Empty(viewModel.Instances.Instances);
        Assert.Null(viewModel.SelectedInstance);
        Assert.Equal("Versions", viewModel.CurrentPage);
    }

    [Fact]
    public async Task Deleted_instance_stays_removed_when_cached_rows_are_reprojected()
    {
        var versionRoot = applicationData.CreateDirectory("delete-cache-versions");
        var records = new[] { "delete", "keep" }.Select(id =>
            Instance(id, applicationData.CreateDirectory("delete-cache-versions", id))).ToArray();
        await using var model = new MainViewModel(applicationData.CreateDirectory("delete-cache-app"),
            instanceDeletionOverride: (record, evaluate, token) => Task.FromResult(
                new InstanceDeletionResult(record.Id, record.RootPath, record.RootPath, true, null)));
        model.VersionRoot = versionRoot;
        var projection = records.Select(record => (record, LoaderState.Vanilla,
            (InstalledPackageReceipt?)null, 0)).ToArray();
        typeof(MainViewModel).GetMethod("ApplyInstanceProjection", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(model, [projection, null, true]);
        var item = model.Instances.Instances.Single(instance => instance.Id == "delete");
        await model.Instances.DeleteInstanceCommand.ExecuteAsync(item);
        InvokeApplyLanguage(model, UiLanguage.English);
        Assert.Equal("keep", Assert.Single(model.Instances.Instances).Id);
        Assert.True(Directory.Exists(versionRoot));
    }

    [Fact]
    public void Installed_mod_selection_supports_single_ctrl_shift_and_global_select_all()
    {
        var viewModel = CreateViewModel();
        var first = Installed("first");
        var hidden = Installed("hidden");
        var second = Installed("second");
        var third = Installed("third");
        foreach (var item in new[] { first, hidden, second, third })
        {
            viewModel.ModManagement.InstalledMods.Add(item);
        }
        foreach (var item in new[] { first, second, third })
        {
            viewModel.ModManagement.VisibleInstalledMods.Add(item);
        }

        viewModel.ModManagement.SelectInstalledMod(first, control: false, shift: false);
        viewModel.ModManagement.SelectInstalledMod(third, control: false, shift: true);

        Assert.True(first.IsSelected);
        Assert.True(second.IsSelected);
        Assert.True(third.IsSelected);
        Assert.False(hidden.IsSelected);

        viewModel.ModManagement.SelectInstalledMod(second, control: true, shift: false);
        Assert.False(second.IsSelected);

        viewModel.ModManagement.ClearInstalledModSelectionCommand.Execute(null);
        Assert.DoesNotContain(viewModel.ModManagement.InstalledMods, item => item.IsSelected);

        viewModel.ModManagement.SelectAllInstalledModsCommand.Execute(null);
        Assert.All(viewModel.ModManagement.InstalledMods, item => Assert.True(item.IsSelected));
    }

    [Fact]
    public void Mod_removal_plan_keeps_selected_targets_and_reports_affected_dependents()
    {
        var viewModel = CreateViewModel();
        var library = new InstalledModItemViewModel(
            Receipt("library", "1.0.0", enabled: true),
            null,
            static () => { }) { IsSelected = true };
        var feature = new InstalledModItemViewModel(
            Receipt("feature", "1.0.0", enabled: true) with { Dependencies = ["library"] },
            null,
            static () => { });
        viewModel.ModManagement.InstalledMods.Add(library);
        viewModel.ModManagement.InstalledMods.Add(feature);

        var plan = viewModel.ModManagement.CreateModRemovalPlan(bulk: true);

        Assert.Equal(["library"], plan.TargetModIds);
        Assert.Contains(plan.Nodes, node =>
            node.ModId == "library" && node.Kind == ModRemovalImpactKind.WillRemove);
        Assert.Contains(plan.Nodes, node =>
            node.ModId == "feature" && node.Kind == ModRemovalImpactKind.DependencyWillBeMissing);
    }

    [Fact]
    public void Mod_dependency_repair_plan_uses_selected_instance_build_and_exact_loader()
    {
        var viewModel = CreateViewModel();
        var record = Instance("practice", applicationData.CreateDirectory("repair", "practice"));
        SetPrivateField(
            viewModel,
            "<SelectedInstance>k__BackingField",
            new InstanceItemViewModel(record, record.BuildId, "Modding API", 2));
        var libraryManifest = Manifest("library", "1.0.0") with
        {
            SupportedBuildIds = [record.BuildId]
        };
        SetCatalog(viewModel, new GameCatalog { Mods = [libraryManifest] });
        viewModel.ModManagement.InstalledMods.Add(new InstalledModItemViewModel(
            Receipt("library", "1.0.0", enabled: false),
            libraryManifest,
            static () => { }));
        viewModel.ModManagement.InstalledMods.Add(new InstalledModItemViewModel(
            Receipt("feature", "1.0.0", enabled: true) with { Dependencies = ["library"] },
            null,
            static () => { }));
        viewModel.ModManagement.InstalledMods.Add(new InstalledModItemViewModel(
            Receipt("unrelated", "1.0.0", enabled: false) with { LoaderId = "bepinex-5" },
            null,
            static () => { }));

        var plan = viewModel.ModManagement.CreateModDependencyRepairPlan();

        Assert.Equal(record.BuildId, plan.BuildId);
        Assert.Equal("modding-api", plan.LoaderId);
        var repair = Assert.Single(plan.Items);
        Assert.Equal("library", repair.ModId);
        Assert.Equal(ModDependencyRepairAction.ReEnable, repair.Action);
    }

    [Fact]
    public void Mod_dependency_repair_plan_rejects_mixed_loader_receipts()
    {
        var viewModel = CreateViewModel();
        var record = Instance("practice", applicationData.CreateDirectory("mixed", "practice"));
        SetPrivateField(
            viewModel,
            "<SelectedInstance>k__BackingField",
            new InstanceItemViewModel(record, record.BuildId, "Conflict", 2));
        viewModel.ModManagement.InstalledMods.Add(Installed("first"));
        viewModel.ModManagement.InstalledMods.Add(new InstalledModItemViewModel(
            Receipt("second", "1.0.0", enabled: true) with { LoaderId = "bepinex-5" },
            null,
            static () => { }));

        Assert.Throws<InvalidOperationException>(() => viewModel.ModManagement.CreateModDependencyRepairPlan());
    }
    [Fact]
    public async Task Bulk_mod_update_rechecks_instance_build_before_writing()
    {
        using var test = new TestDirectory();
        var versionRoot = test.CreateDirectory("versions");
        var instanceRoot = test.CreateDirectory("versions", "practice");
        var stateRoot = test.CreateDirectory("versions", ".crystalfly", "instances", "practice");
        var packageCacheRoot = test.CreateDirectory("versions", ".crystalfly", "packages");
        var loaderPath = Path.Combine(
            test.CreateDirectory("versions", "practice", "hollow_knight_Data", "Managed"),
            "MMHOOK_Assembly-CSharp.dll");
        await File.WriteAllTextAsync(loaderPath, "loader");
        await AtomicJsonStore.WriteAsync(Path.Combine(stateRoot, "loader.json"), new InstalledPackageReceipt
        {
            PackageId = "modding-api-77",
            LoaderState = LoaderState.ModdingApi,
            Files =
            [
                new InstalledFileReceipt
                {
                    RelativePath = "hollow_knight_Data/Managed/MMHOOK_Assembly-CSharp.dll",
                    Sha256 = FileSha256(loaderPath)
                }
            ]
        });

        var installedPackage = Path.Combine(test.CreateDirectory("packages"), "installed.zip");
        var updatePackage = Path.Combine(test.CreateDirectory("updates"), "update.zip");
        CreateZip(installedPackage, ("mod.dll", "installed"));
        CreateZip(updatePackage, ("mod.dll", "update"));
        var installedManifest = Manifest("debugmod", "1.0.0") with
        {
            LoaderId = "modding-api-77",
            SizeBytes = new FileInfo(installedPackage).Length,
            Sha256 = FileSha256(installedPackage),
            SupportedBuildIds = ["build-1"]
        };
        var updateManifest = Manifest("debugmod", "2.0.0") with
        {
            LoaderId = "modding-api-77",
            SizeBytes = new FileInfo(updatePackage).Length,
            Sha256 = FileSha256(updatePackage),
            SupportedBuildIds = ["other-build"]
        };
        File.Copy(updatePackage, Path.Combine(packageCacheRoot, $"{updateManifest.Sha256}.zip"));
        var record = Instance("practice", instanceRoot);
        var manager = new ModManager(
            instanceRoot,
            Path.Combine(versionRoot, ".crystalfly", "transactions"),
            Path.Combine(stateRoot, "mods"),
            packageCacheRoot);
        var receipt = await manager.InstallFromFileAsync(installedManifest, installedPackage);
        await using var viewModel = new MainViewModel(test.CreateDirectory("app-data"))
        {
            VersionRoot = versionRoot
        };
        SetCatalog(viewModel, new GameCatalog { Mods = [updateManifest] });
        viewModel.SelectedInstance = new InstanceItemViewModel(record, record.BuildId, "modding-api-77", 1);
        var item = new InstalledModItemViewModel(receipt, updateManifest, static () => { })
        {
            IsSelected = true
        };
        viewModel.ModManagement.InstalledMods.Add(item);

        await viewModel.ModManagement.UpdateSelectedModsCommand.ExecuteAsync(null);

        Assert.Equal("1.0.0", Assert.Single(await manager.GetInstalledAsync()).Version);
    }

    [Fact]
    public async Task Bulk_mod_update_reports_corrupt_loader_receipt_without_changing_mod()
    {
        using var test = new TestDirectory();
        var versionRoot = test.CreateDirectory("versions");
        var instanceRoot = test.CreateDirectory("versions", "practice");
        var dataRoot = test.CreateDirectory("versions", "practice", "hollow_knight_Data");
        var stateRoot = test.CreateDirectory("versions", ".crystalfly", "instances", "practice");
        await File.WriteAllTextAsync(Path.Combine(instanceRoot, "hollow_knight.exe"), string.Empty);
        await File.WriteAllTextAsync(Path.Combine(dataRoot, "globalgamemanagers"), string.Empty);
        var record = Instance("practice", instanceRoot);
        await InstanceSidecar.SaveAsync(record);
        var modRelativePath = "hollow_knight_Data/Managed/Mods/DebugMod/DebugMod.dll";
        var modPath = Path.Combine(instanceRoot, modRelativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(modPath)!);
        await File.WriteAllTextAsync(modPath, "installed");
        var receipt = Receipt("debugmod", "1.0.0", enabled: true) with
        {
            LoaderId = "modding-api-77",
            InstallRoot = "hollow_knight_Data/Managed/Mods/DebugMod",
            Files =
            [
                new InstalledFileReceipt
                {
                    RelativePath = modRelativePath,
                    Sha256 = FileSha256(modPath)
                }
            ],
            EntryFiles = [modRelativePath]
        };
        var receiptPath = Path.Combine(test.CreateDirectory(
            "versions", ".crystalfly", "instances", "practice", "mods"), "debugmod.json");
        await AtomicJsonStore.WriteAsync(receiptPath, receipt);
        var updateManifest = Manifest("debugmod", "2.0.0") with
        {
            LoaderId = "modding-api-77",
            SupportedBuildIds = [record.BuildId]
        };
        await using var viewModel = new MainViewModel(test.CreateDirectory("app-data"))
        {
            VersionRoot = versionRoot
        };
        SetCatalog(viewModel, new GameCatalog { Mods = [updateManifest] });
        viewModel.SelectedInstance = new InstanceItemViewModel(record, record.BuildId, "Vanilla", 1);
        for (var attempt = 0; attempt < 100 && viewModel.ModManagement.InstalledMods.Count == 0; attempt++)
        {
            await Task.Delay(10);
        }
        Assert.Single(viewModel.ModManagement.InstalledMods).IsSelected = true;
        var originalReceipt = await File.ReadAllTextAsync(receiptPath);
        await File.WriteAllTextAsync(Path.Combine(stateRoot, "loader.json"), "not-json");

        await viewModel.ModManagement.UpdateSelectedModsCommand.ExecuteAsync(null);

        Assert.False(string.IsNullOrWhiteSpace(viewModel.ErrorMessage));
        Assert.Equal(originalReceipt, await File.ReadAllTextAsync(receiptPath));
    }

    [Fact]
    public void Mod_market_navigation_and_search_are_independent_from_installed_mods()
    {
        var viewModel = CreateViewModel();
        var debugMod = Manifest("debugmod", "2.0.0");
        var benchwarp = Manifest("benchwarp", "1.0.0");
        SetCatalog(viewModel, new GameCatalog { Mods = [debugMod, benchwarp] });
        InvokeRebuildMarketCatalog(viewModel);
        viewModel.ModManagement.InstalledMods.Add(new InstalledModItemViewModel(
            Receipt("debugmod", "1.0.0", enabled: true),
            debugMod,
            static () => { }));

        viewModel.ModManagement.ModSearchText = "debug";
        viewModel.SelectDownloadSectionCommand.Execute("ModMarket");
        viewModel.MarketSearchText = "bench";

        Assert.True(viewModel.IsModMarketDownloadSection);
        Assert.False(viewModel.IsGameVersionsDownloadSection);
        Assert.Single(viewModel.VisibleMarketMods);
        Assert.Equal("benchwarp", viewModel.VisibleMarketMods[0].Id);
        Assert.Single(viewModel.ModManagement.VisibleInstalledMods);

        viewModel.OpenMarketModCommand.Execute(benchwarp);
        Assert.True(viewModel.IsMarketDetail);
        Assert.Same(benchwarp, viewModel.SelectedMarketMod);

        viewModel.BackToMarketCommand.Execute(null);
        Assert.True(viewModel.IsMarketList);
        Assert.Null(viewModel.SelectedMarketMod);
    }

    [Fact]
    public async Task Market_install_target_preparation_discards_results_when_selection_changes()
    {
        using var test = new TestDirectory();
        var versionRoot = test.CreateDirectory("versions");
        var slowRoot = test.CreateDirectory("versions", "slow");
        var vanillaRoot = test.CreateDirectory("versions", "vanilla");
        var hookPath = Path.Combine(
            test.CreateDirectory("versions", "slow", "hollow_knight_Data", "Managed"),
            "MMHOOK_Assembly-CSharp.dll");
        await using (var hook = new FileStream(hookPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            hook.SetLength(64L * 1024 * 1024);
        }
        await AtomicJsonStore.WriteAsync(
            Path.Combine(test.CreateDirectory(
                "versions", ".crystalfly", "instances", "slow"), "loader.json"),
            new InstalledPackageReceipt
            {
                PackageId = "modding-api-77",
                LoaderState = LoaderState.ModdingApi,
                Files =
                [
                    new InstalledFileReceipt
                    {
                        RelativePath = "hollow_knight_Data/Managed/MMHOOK_Assembly-CSharp.dll",
                        Sha256 = new string('0', 64)
                    }
                ]
            });
        var first = Manifest("first", "1.0.0") with
        {
            LoaderId = "modding-api-77",
            SupportedBuildIds = ["build-1"]
        };
        var second = Manifest("second", "1.0.0") with
        {
            LoaderId = "bepinex-5.4.23.4",
            SupportedBuildIds = ["build-1"]
        };
        await using var viewModel = new MainViewModel(test.CreateDirectory("app-data"))
        {
            VersionRoot = versionRoot,
            SelectedMarketMod = first
        };
        SetCatalog(viewModel, new GameCatalog { Mods = [first, second] });
        viewModel.Instances.Instances.Add(new InstanceItemViewModel(
            Instance("slow", slowRoot), "build-1", "modding-api-77", 0));
        viewModel.Instances.Instances.Add(new InstanceItemViewModel(
            Instance("vanilla", vanillaRoot), "build-1", "Vanilla", 0));

        var preparation = viewModel.PrepareMarketInstallTargetsCommand.ExecuteAsync(null);
        Assert.False(preparation.IsCompleted);
        viewModel.SelectedMarketMod = second;

        await preparation;

        Assert.Empty(viewModel.MarketInstallTargets);
        Assert.Null(viewModel.SelectedMarketInstallTarget);
    }

    [Fact]
    public async Task Market_install_targets_show_loader_bootstrap_and_block_official_speedrun_instances()
    {
        using var test = new TestDirectory();
        var versionRoot = test.CreateDirectory("versions");
        var normalRoot = test.CreateDirectory("versions", "practice");
        var speedrunRoot = test.CreateDirectory("versions", "race");
        var manifest = Manifest("benchwarp", "1.0.0") with
        {
            LoaderId = "modding-api-77",
            SupportedBuildIds = ["1.5.78.11833"]
        };
        var viewModel = CreateViewModel();
        viewModel.VersionRoot = versionRoot;
        SetCatalog(viewModel, new GameCatalog
        {
            Loaders =
            [
                new LoaderManifest
                {
                    Id = "modding-api-77",
                    Name = "Modding API v77",
                    Version = "77",
                    DownloadUrl = "https://example.invalid/loader.zip",
                    Sha256 = new string('B', 64),
                    SupportedBuildIds = ["1.5.78.11833"]
                }
            ],
            Mods = [manifest]
        });
        viewModel.SelectedMarketMod = manifest;
        viewModel.Instances.Instances.Add(new InstanceItemViewModel(
            Instance("practice", normalRoot) with { BuildId = "1.5.78.11833", Name = "Practice" },
            "1.5.78.11833",
            "Vanilla",
            0));
        viewModel.Instances.Instances.Add(new InstanceItemViewModel(
            Instance("race", speedrunRoot) with
            {
                BuildId = "1.5.78.11833",
                Name = "Race",
                Purpose = InstancePurpose.OfficialSpeedrun
            },
            "1.5.78.11833",
            "Vanilla",
            0));

        await viewModel.PrepareMarketInstallTargetsCommand.ExecuteAsync(null);

        Assert.Equal(2, viewModel.MarketInstallTargets.Count);
        var practice = Assert.Single(viewModel.MarketInstallTargets, target => target.Instance.Id == "practice");
        Assert.True(practice.IsAvailable);
        Assert.True(practice.RequiresLoader);
        Assert.Contains("Modding API v77", practice.StatusText, StringComparison.OrdinalIgnoreCase);
        var race = Assert.Single(viewModel.MarketInstallTargets, target => target.Instance.Id == "race");
        Assert.False(race.IsAvailable);
        Assert.Contains(viewModel.Loc["OfficialSpeedrunModBlocked"], race.StatusText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Market_install_bootstraps_required_loader_before_installing_mod()
    {
        using var test = new TestDirectory();
        var applicationDataRoot = test.CreateDirectory("app-data");
        var versionRoot = test.CreateDirectory("versions");
        var instanceRoot = test.CreateDirectory("versions", "practice");
        var managedRoot = test.CreateDirectory("versions", "practice", "hollow_knight_Data", "Managed");
        await File.WriteAllTextAsync(Path.Combine(instanceRoot, "hollow_knight.exe"), string.Empty);
        await File.WriteAllTextAsync(
            Path.Combine(instanceRoot, "hollow_knight_Data", "globalgamemanagers"),
            string.Empty);
        await File.WriteAllTextAsync(Path.Combine(managedRoot, "Assembly-CSharp.dll"), "vanilla");
        var record = Instance("practice", instanceRoot) with
        {
            Name = "Practice",
            BuildId = "1.5.78.11833"
        };
        await InstanceSidecar.SaveAsync(record);

        var packages = test.CreateDirectory("packages");
        var loaderPackage = Path.Combine(packages, "loader.zip");
        var modPackage = Path.Combine(packages, "mod.zip");
        CreateZip(loaderPackage, ("MMHOOK_Assembly-CSharp.dll", "loader"));
        CreateZip(modPackage, ("mod.dll", "mod"));
        var loaderHash = FileSha256(loaderPackage);
        var modHash = FileSha256(modPackage);
        var cacheRoot = test.CreateDirectory("versions", ".crystalfly", "packages");
        File.Copy(loaderPackage, Path.Combine(cacheRoot, $"{loaderHash}.zip"));
        File.Copy(modPackage, Path.Combine(cacheRoot, $"{modHash}.zip"));

        var loader = new LoaderManifest
        {
            Id = "modding-api-77",
            Name = "Modding API v77",
            Version = "77",
            DownloadUrl = "https://example.invalid/loader.zip",
            SizeBytes = new FileInfo(loaderPackage).Length,
            Sha256 = loaderHash,
            SupportedBuildIds = ["1.5.78.11833"]
        };
        var mod = Manifest("sample-mod", "1.0.0") with
        {
            Name = "Sample Mod",
            LoaderId = loader.Id,
            DownloadUrl = "https://example.invalid/mod.zip",
            SizeBytes = new FileInfo(modPackage).Length,
            Sha256 = modHash,
            SupportedBuildIds = ["1.5.78.11833"]
        };
        await using var viewModel = new MainViewModel(applicationDataRoot) { VersionRoot = versionRoot };
        var notifications = new List<string>();
        viewModel.ToastRequested += notifications.Add;
        SetCatalog(viewModel, new GameCatalog { Loaders = [loader], Mods = [mod] });
        viewModel.Instances.Instances.Add(new InstanceItemViewModel(record, "1.5.78.11833", "Vanilla", 0));
        viewModel.SelectedMarketMod = mod;
        await viewModel.PrepareMarketInstallTargetsCommand.ExecuteAsync(null);

        await viewModel.InstallMarketModCommand.ExecuteAsync(null);

        Assert.Null(viewModel.ErrorMessage);
        Assert.Equal(viewModel.Loc["AddedToDownloadQueue"], Assert.Single(notifications));
        await viewModel.DownloadCenter.DownloadQueue.WaitForIdleAsync();
        Assert.True(File.Exists(Path.Combine(managedRoot, "MMHOOK_Assembly-CSharp.dll")));
        Assert.True(File.Exists(Path.Combine(managedRoot, "Mods", "Sample Mod", "mod.dll")));
    }

    [Fact]
    public async Task Market_install_target_inspection_failure_blocks_only_that_instance()
    {
        using var test = new TestDirectory();
        var versionRoot = test.CreateDirectory("versions");
        var instanceRoot = test.CreateDirectory("versions", "broken");
        var stateRoot = test.CreateDirectory(
            "versions",
            ".crystalfly",
            "instances",
            "broken");
        await File.WriteAllTextAsync(Path.Combine(stateRoot, "loader.json"), "not-json");
        var mod = Manifest("sample-mod", "1.0.0") with
        {
            LoaderId = "modding-api-77",
            SupportedBuildIds = ["1.5.78.11833"]
        };
        var viewModel = CreateViewModel();
        viewModel.VersionRoot = versionRoot;
        SetCatalog(viewModel, new GameCatalog { Mods = [mod] });
        viewModel.SelectedMarketMod = mod;
        viewModel.Instances.Instances.Add(new InstanceItemViewModel(
            Instance("broken", instanceRoot) with { BuildId = "1.5.78.11833" },
            "1.5.78.11833",
            "Unknown",
            0));

        await viewModel.PrepareMarketInstallTargetsCommand.ExecuteAsync(null);

        var target = Assert.Single(viewModel.MarketInstallTargets);
        Assert.False(target.IsAvailable);
        Assert.Contains("JSON 数据格式无效", target.StatusText);
    }

    [Theory]
    [InlineData("hkmod:MissingDependency")]
    [InlineData("custom:test:MissingDependency")]
    public async Task Market_install_target_with_missing_dependency_is_unavailable(string missingId)
    {
        using var test = new TestDirectory();
        var versionRoot = test.CreateDirectory("versions");
        var instanceRoot = test.CreateDirectory("versions", "practice");
        var mod = Manifest("hkmod:Root", "1.0.0") with
        {
            LoaderId = "modding-api-77",
            SupportedBuildIds = ["1.5.78.11833"],
            Dependencies = [missingId]
        };
        var viewModel = CreateViewModel();
        viewModel.VersionRoot = versionRoot;
        SetCatalog(viewModel, new GameCatalog { Mods = [mod] });
        viewModel.SelectedMarketMod = mod;
        viewModel.Instances.Instances.Add(new InstanceItemViewModel(
            Instance("practice", instanceRoot) with { BuildId = "1.5.78.11833" },
            "1.5.78.11833",
            "Vanilla",
            0));

        await viewModel.PrepareMarketInstallTargetsCommand.ExecuteAsync(null);

        var target = Assert.Single(viewModel.MarketInstallTargets);
        Assert.False(target.IsAvailable);
        Assert.Null(viewModel.SelectedMarketInstallTarget);
        Assert.Contains(missingId, target.StatusText, StringComparison.Ordinal);
        await viewModel.DisposeAsync();
    }

    [Fact]
    public async Task Language_switch_refreshes_speedrun_activity_texts_and_items()
    {
        string root = applicationData.CreateDirectory("speedrun-l10n");
        // Seed a stale baseline so the refresh detects the returned run as a new world record.
        var baselineAt = DateTimeOffset.Parse("2026-07-31T00:00:00Z");
        var board = new SpeedrunBoardDescriptor(
            SpeedrunGame.HollowKnight,
            "category-any",
            "Any%",
            null,
            null,
            []);
        await AtomicJsonStore.WriteAsync(
            Path.Combine(root, "speedrun-activity.json"),
            new SpeedrunActivityDocument
            {
                Boards = new Dictionary<string, SpeedrunBoardBaseline>(StringComparer.Ordinal)
                {
                    [board.Key] = new(
                        board,
                        baselineAt,
                        [new("old-run", 1, "Old Runner", "PT40M", 2400, baselineAt, null)])
                }
            },
            CancellationToken.None);

        using var policy = new NetworkPolicy();
        using var httpClient = new HttpClient(new NewRecordSpeedrunResponseHandler());
        var speedrunClient = new SpeedrunComClient(
            httpClient,
            Path.Combine(root, "speedrun-cache"),
            policy);
        await using var viewModel = new MainViewModel(
            root,
            speedrunComClientOverride: speedrunClient)
        {
            CurrentPage = "Speedrun"
        };
        await viewModel.RefreshSpeedrunActivityCommand.ExecuteAsync(null);

        Assert.Equal("监控已建立", viewModel.SpeedrunActivityStatus);
        var activity = Assert.Single(viewModel.SpeedrunActivities);
        Assert.Equal("世界纪录", activity.KindText);
        Assert.Equal("空洞骑士 · Any%", activity.BoardName);

        InvokeApplyLanguage(viewModel, UiLanguage.English);

        Assert.Equal("Monitoring active", viewModel.SpeedrunActivityStatus);
        activity = Assert.Single(viewModel.SpeedrunActivities);
        Assert.Equal("World record", activity.KindText);
        Assert.Equal("Hollow Knight · Any%", activity.BoardName);
        await viewModel.DisposeAsync();
    }

    [Fact]
    public async Task Language_switch_refreshes_preset_apply_step_texts()
    {
        var viewModel = CreateViewModel();
        var plan = new PresetApplyPlan
        {
            Preset = new ModPreset
            {
                Id = "preset",
                Name = "Pack",
                GameBuildId = "build-1",
                LoaderId = "modding-api-77"
            },
            Steps =
            [
                new PresetApplyStep
                {
                    Kind = PresetApplyStepKind.Install,
                    State = PresetApplyStepState.Pending,
                    ModId = "mod",
                    Reason = string.Empty
                },
                new PresetApplyStep
                {
                    Kind = PresetApplyStepKind.Enable,
                    State = PresetApplyStepState.Satisfied,
                    ModId = "mod2",
                    Reason = string.Empty
                }
            ],
            PreApplyStates = []
        };
        var projectSteps = typeof(MainViewModel).GetMethod(
            "ProjectPresetApplySteps",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(projectSteps);
        projectSteps.Invoke(viewModel, [plan]);
        Assert.Equal("安装", viewModel.PresetApplySteps[0].Action);
        Assert.Equal("将更改", viewModel.PresetApplySteps[0].State);
        Assert.Equal("启用", viewModel.PresetApplySteps[1].Action);
        Assert.Equal("已就绪", viewModel.PresetApplySteps[1].State);

        InvokeApplyLanguage(viewModel, UiLanguage.English);

        Assert.Equal("Install", viewModel.PresetApplySteps[0].Action);
        Assert.Equal("Will change", viewModel.PresetApplySteps[0].State);
        Assert.Equal("Enable", viewModel.PresetApplySteps[1].Action);
        Assert.Equal("Ready", viewModel.PresetApplySteps[1].State);
        await viewModel.DisposeAsync();
    }

    [Fact]
    public async Task Language_change_rebuilds_installed_mod_projection_and_keeps_selection()
    {
        var viewModel = CreateViewModel();
        InvokeRebuildSettingOptions(viewModel);
        var manifest = Manifest("hkmod:DebugMod", "2.0.0") with
        {
            Name = "DebugMod",
            DisplayName = "DebugMod",
            Description = "Official description",
            Tags = ["Utility"]
        };
        SetCatalog(viewModel, new GameCatalog { Mods = [manifest] });
        viewModel.ModManagement.InstalledMods.Add(new InstalledModItemViewModel(
            Receipt("hkmod:DebugMod", "1.0.0", enabled: true) with { Name = "DebugMod" },
            manifest,
            static () => { },
            viewModel.ProjectMarketMod(manifest, chinese: false))
        {
            IsSelected = true
        });
        viewModel.ModManagement.SelectedInstalledMod = viewModel.ModManagement.InstalledMods[0];
        viewModel.SelectedLanguage = viewModel.LanguageOptions.Single(option =>
            option.Value == UiLanguage.SimplifiedChinese);

        var projected = Assert.Single(viewModel.ModManagement.InstalledMods);
        Assert.Equal("调试模组", projected.PrimaryName);
        Assert.Equal("DebugMod", projected.SecondaryName);
        Assert.True(projected.IsSelected);
        Assert.Same(projected, viewModel.ModManagement.SelectedInstalledMod);
        await viewModel.DisposeAsync();
    }

    [Fact]
    public async Task Instance_details_reports_access_failures_from_background_load()
    {
        using var test = new TestDirectory();
        var instanceRoot = test.CreateDirectory("instance");
        var versionRoot = test.CreateDirectory("versions");
        var record = Instance("practice", instanceRoot);
        // Snapshot browsing tolerates inaccessible metadata. Transaction recovery must still
        // surface access errors when the primary journal is a directory and a backup exists.
        var journal = test.CreateDirectory("versions", ".crystalfly", "transactions", "pending", "journal.json");
        await File.WriteAllTextAsync(journal + ".bak", "{}");
        await using var viewModel = CreateViewModel();
        viewModel.VersionRoot = versionRoot;
        SetPrivateField(viewModel, "detailsLoadGeneration", 1L);
        SetPrivateField(
            viewModel,
            "<SelectedInstance>k__BackingField",
            new InstanceItemViewModel(record, record.BuildId, "Vanilla", 0));

        await InvokeLoadInstanceDetailsAsync(viewModel, record, 1);

        Assert.StartsWith(viewModel.Loc["ErrorAccessDenied"], viewModel.ErrorMessage);
    }

    [Fact]
    public async Task Instance_details_waits_for_active_queue_install_before_reading_state()
    {
        using var test = new TestDirectory();
        var versionRoot = test.CreateDirectory("versions");
        var record = Instance("practice", test.CreateDirectory("versions", "practice"));
        await using var viewModel = CreateViewModel();
        viewModel.VersionRoot = versionRoot;
        SetPrivateField(
            viewModel,
            "<SelectedInstance>k__BackingField",
            new InstanceItemViewModel(record, record.BuildId, "Vanilla", 0));
        var coordinator = GetPrivateField<InstanceOperationCoordinator>(
            viewModel,
            "instanceOperationCoordinator");
        var operationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOperation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var activeOperation = coordinator.RunAsync("other-instance", async _ =>
        {
            operationStarted.TrySetResult();
            await releaseOperation.Task;
        });
        await operationStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var detailsLoad = InvokeLoadInstanceDetailsAsync(viewModel, record);
        try
        {
            await Task.Delay(100);
            Assert.False(detailsLoad.IsCompleted);
        }
        finally
        {
            releaseOperation.TrySetResult();
            await activeOperation;
        }

        await detailsLoad;
    }

    [Fact]
    public async Task Refresh_holds_transaction_gate_through_instance_state_scan()
    {
        using var test = new TestDirectory();
        var versionRoot = test.CreateDirectory("versions");
        var instanceRoot = test.CreateDirectory("versions", "practice");
        _ = test.CreateDirectory("versions", "practice", "hollow_knight_Data");
        await File.WriteAllTextAsync(Path.Combine(instanceRoot, "hollow_knight.exe"), string.Empty);
        await File.WriteAllTextAsync(
            Path.Combine(instanceRoot, "hollow_knight_Data", "globalgamemanagers"),
            string.Empty);
        var record = Instance("practice", instanceRoot);
        await InstanceSidecar.SaveAsync(record);
        await using var viewModel = CreateViewModel();
        viewModel.VersionRoot = versionRoot;
        var coordinator = GetPrivateField<InstanceOperationCoordinator>(
            viewModel,
            "instanceOperationCoordinator");
        var blockerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBlocker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocker = coordinator.RunAsync("blocker", async _ =>
        {
            blockerEntered.SetResult();
            await releaseBlocker.Task;
        });
        await blockerEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var refresh = InvokeRefreshAsync(viewModel);
        await Task.Delay(50);
        var mutation = coordinator.RunAsync("mutation", _ =>
        {
            File.Delete(Path.Combine(instanceRoot, "hollow_knight.exe"));
            return Task.CompletedTask;
        });

        releaseBlocker.SetResult();
        await Task.WhenAll(blocker, refresh, mutation).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Contains(viewModel.Instances.Instances, instance => instance.Id == record.Id);
    }

    [Fact]
    public async Task Selecting_instance_cancels_previous_detail_load_and_dispose_waits_for_current_load()
    {
        using var test = new TestDirectory();
        var versionRoot = test.CreateDirectory("versions");
        var first = Instance("first", test.CreateDirectory("versions", "first"));
        var second = Instance("second", test.CreateDirectory("versions", "second"));
        var viewModel = CreateViewModel();
        viewModel.VersionRoot = versionRoot;
        var coordinator = GetPrivateField<InstanceOperationCoordinator>(
            viewModel,
            "instanceOperationCoordinator");
        var blockerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBlocker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocker = coordinator.RunAsync("blocker", async _ =>
        {
            blockerEntered.SetResult();
            await releaseBlocker.Task;
        });
        await blockerEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            viewModel.SelectedInstance = new InstanceItemViewModel(first, first.BuildId, "Vanilla", 0);
            var firstCancellation = GetPrivateAssignableField<CancellationTokenSource>(
                viewModel,
                "detailsLoadCancellation").Token;

            viewModel.SelectedInstance = new InstanceItemViewModel(second, second.BuildId, "Vanilla", 0);
            var currentLoad = GetPrivateAssignableField<Task>(viewModel, "detailsLoadTask");

            Assert.True(firstCancellation.IsCancellationRequested);
            await viewModel.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(currentLoad.IsCompleted);
        }
        finally
        {
            releaseBlocker.TrySetResult();
            await blocker;
        }
    }

    [Fact]
    public async Task Queue_retry_clears_terminal_refresh_marker_before_ui_projection_runs()
    {
        await using var viewModel = CreateViewModel();
        var refreshed = GetPrivateField<HashSet<string>>(
            viewModel.DownloadCenter,
            "refreshedTerminalQueueGroups");
        refreshed.Add("retry-group");

        InvokeQueueDownloadQueueProjection(
            viewModel,
            QueueGroup("retry-group", DownloadQueueGroupState.Pending));

        Assert.DoesNotContain("retry-group", refreshed);

        InvokeQueueDownloadQueueProjection(
            viewModel,
            QueueGroup("retry-group", DownloadQueueGroupState.Completed));

        Assert.Contains("retry-group", refreshed);
    }

    [Fact]
    public async Task Terminal_snapshot_marks_every_group_for_one_coalesced_refresh()
    {
        await using var viewModel = CreateViewModel();
        var refreshed = GetPrivateField<HashSet<string>>(
            viewModel.DownloadCenter,
            "refreshedTerminalQueueGroups");

        InvokeQueueDownloadQueueProjection(
            viewModel,
            QueueGroup("completed-group", DownloadQueueGroupState.Completed),
            QueueGroup("failed-group", DownloadQueueGroupState.Failed));

        Assert.Contains("completed-group", refreshed);
        Assert.Contains("failed-group", refreshed);
    }

    [Fact]
    public async Task Instance_detail_loading_is_cleared_only_by_current_generation()
    {
        using var test = new TestDirectory();
        var versionRoot = test.CreateDirectory("versions");
        var first = Instance("first", test.CreateDirectory("versions", "first"));
        var second = Instance("second", test.CreateDirectory("versions", "second"));
        var viewModel = CreateViewModel();
        viewModel.VersionRoot = versionRoot;
        SetPrivateField(viewModel, "detailsLoadGeneration", 2L);
        SetPrivateField(
            viewModel,
            "<SelectedInstance>k__BackingField",
            new InstanceItemViewModel(second, second.BuildId, "Vanilla", 0));
        viewModel.IsLoadingInstanceDetails = true;

        await InvokeLoadInstanceDetailsAsync(viewModel, second, 1);

        Assert.True(viewModel.IsLoadingInstanceDetails);

        await InvokeLoadInstanceDetailsAsync(viewModel, first, 2);

        Assert.True(viewModel.IsLoadingInstanceDetails);

        await InvokeLoadInstanceDetailsAsync(viewModel, second, 2);

        Assert.False(viewModel.IsLoadingInstanceDetails);
    }

    [Fact]
    public async Task Instance_details_include_external_mods_and_health_in_launch_preflight()
    {
        using var test = new TestDirectory();
        var versionRoot = test.CreateDirectory("versions");
        var instanceRoot = test.CreateDirectory("versions", "practice");
        var modRoot = Path.Combine(instanceRoot, "hollow_knight_Data", "Managed", "Mods", "ExternalHelper");
        Directory.CreateDirectory(modRoot);
        await File.WriteAllTextAsync(Path.Combine(modRoot, "ExternalHelper.dll"), "external");
        await File.WriteAllTextAsync(Path.Combine(instanceRoot, "hollow_knight.exe"), "game");
        var record = Instance("practice", instanceRoot);
        await using var viewModel = CreateViewModel();
        viewModel.VersionRoot = versionRoot;
        SetPrivateField(viewModel, "detailsLoadGeneration", 1L);
        SetPrivateField(
            viewModel,
            "<SelectedInstance>k__BackingField",
            new InstanceItemViewModel(record, record.BuildId, "Drifted", 0));

        await InvokeLoadInstanceDetailsAsync(viewModel, record, 1);

        var external = Assert.Single(viewModel.ModManagement.InstalledMods);
        Assert.True(external.IsExternal);
        Assert.Null(external.Receipt);
        Assert.Equal(ModHealthStatus.UnmanagedExternal, external.HealthStatus);
        Assert.Contains(viewModel.LaunchPreflight.Issues, issue =>
            issue.Code == LaunchIssueCode.UnmanagedExternalMod
            && issue.SubjectModId == external.Id);
        Assert.True(viewModel.HasLaunchIssues);
        Assert.True(viewModel.LaunchIssueCount > 0);
    }

    [Fact]
    public async Task Acknowledging_unchanged_launch_warnings_keeps_red_state_but_allows_normal_launch()
    {
        using var test = new TestDirectory();
        var applicationDataRoot = test.CreateDirectory("app-data");
        var instanceRoot = test.CreateDirectory("instance");
        var record = Instance("practice", instanceRoot);
        var viewModel = new MainViewModel(applicationDataRoot);
        SetPrivateField(
            viewModel,
            "<SelectedInstance>k__BackingField",
            new InstanceItemViewModel(record, record.BuildId, "Vanilla", 0));
        viewModel.LaunchPreflight = new LaunchPreflightResult(
            true,
            true,
            true,
            true,
            [
                new LaunchPreflightIssue
                {
                    Code = LaunchIssueCode.ModModifiedFile,
                    Severity = LaunchIssueSeverity.Warning,
                    SubjectModId = "debugmod",
                    RelativeFilePath = "Mods/DebugMod.dll",
                    CurrentFileSha256 = new string('A', 64)
                }
            ]);

        Assert.True(viewModel.HasLaunchIssues);
        Assert.True(viewModel.CanAttemptLaunch);
        Assert.False(viewModel.CanLaunch);

        await viewModel.AcknowledgeLaunchWarningsCommand.ExecuteAsync(null);

        Assert.True(viewModel.HasLaunchIssues);
        Assert.True(Assert.Single(viewModel.LaunchPreflight.Issues).IsAcknowledged);
        Assert.True(viewModel.CanLaunch);
        await viewModel.DisposeAsync();
        var saved = await CrystalflySettingsStore.LoadAsync(
            Path.Combine(applicationDataRoot, "settings.json"));
        Assert.Single(saved.ModHealthAcknowledgements);
    }

    [Fact]
    public async Task Loader_conflict_stays_forceable_instead_of_blocking_launch()
    {
        await using var viewModel = CreateViewModel();
        SetPrivateField(
            viewModel,
            "<SelectedInstance>k__BackingField",
            new InstanceItemViewModel(
                Instance("practice", applicationData.CreateDirectory("blocked-instance")),
                "build-1",
                "Conflict",
                0));
        viewModel.LaunchPreflight = new LaunchPreflightResult(
            false,
            false,
            true,
            true,
            [
                new LaunchPreflightIssue
                {
                    Code = LaunchIssueCode.LoaderConflict,
                    Severity = LaunchIssueSeverity.Forceable
                }
            ]);

        // A loader conflict is surfaced for review but never blocks launch.
        Assert.True(viewModel.CanAttemptLaunch);
        Assert.False(viewModel.CanLaunch);
        Assert.True(viewModel.LaunchPreflight.CanForceLaunch);
    }

    [Fact]
    public async Task Force_launch_bypasses_mod_file_issue_but_normal_launch_does_not()
    {
        using var test = new TestDirectory();
        var applicationDataRoot = test.CreateDirectory("app-data");
        var versionRoot = test.CreateDirectory("versions");
        var instanceRoot = test.CreateDirectory("versions", "practice");
        await File.WriteAllTextAsync(Path.Combine(instanceRoot, "hollow_knight.exe"), "game");
        var record = Instance("practice", instanceRoot);
        Directory.CreateDirectory(Path.Combine(
            versionRoot,
            ".crystalfly",
            "instances",
            record.Id,
            "local-low"));
        var receiptsRoot = test.CreateDirectory(
            "versions",
            ".crystalfly",
            "instances",
            record.Id,
            "mods");
        await AtomicJsonStore.WriteAsync(
            Path.Combine(receiptsRoot, "debugmod.json"),
            new InstalledModReceipt
            {
                Id = "debugmod",
                Name = "Debug Mod",
                Version = "1.0.0",
                LoaderId = "modding-api-77",
                InstallRoot = "hollow_knight_Data/Managed/Mods/DebugMod",
                EntryFiles = ["hollow_knight_Data/Managed/Mods/DebugMod/DebugMod.dll"],
                Files =
                [
                    new InstalledFileReceipt
                    {
                        RelativePath = "hollow_knight_Data/Managed/Mods/DebugMod/DebugMod.dll",
                        Sha256 = new string('A', 64)
                    }
                ]
            });
        var launched = 0;
        var viewModel = new MainViewModel(
            applicationDataRoot,
            () =>
            {
                launched++;
                return Task.CompletedTask;
            },
            null,
            null)
        {
            VersionRoot = versionRoot
        };
        SetPrivateField(
            viewModel,
            "<SelectedInstance>k__BackingField",
            new InstanceItemViewModel(record, record.BuildId, "Vanilla", 1));

        await viewModel.LaunchGameCommand.ExecuteAsync(null);
        Assert.Equal(0, launched);

        await viewModel.ForceLaunchGameCommand.ExecuteAsync(null);
        Assert.Equal(1, launched);
        Assert.Contains(viewModel.LaunchPreflight.Issues, issue =>
            issue.Code == LaunchIssueCode.ModCriticalFileMissing
            && issue.Severity == LaunchIssueSeverity.Forceable);
        await viewModel.DisposeAsync();
    }

    [Fact]
    public void Clearing_selected_instance_immediately_clears_detail_loading()
    {
        var record = Instance("practice", applicationData.CreateDirectory("instance"));
        var viewModel = CreateViewModel();
        SetPrivateField(
            viewModel,
            "<SelectedInstance>k__BackingField",
            new InstanceItemViewModel(record, record.BuildId, "Vanilla", 0));
        viewModel.IsLoadingInstanceDetails = true;

        viewModel.SelectedInstance = null;

        Assert.False(viewModel.IsLoadingInstanceDetails);
    }

    [Theory]
    [InlineData(typeof(UnauthorizedAccessException), true)]
    [InlineData(typeof(InvalidOperationException), true)]
    [InlineData(typeof(NullReferenceException), false)]
    public void Instance_details_exception_boundary_handles_only_expected_failures(
        Type exceptionType,
        bool expected)
    {
        var method = typeof(MainViewModel).GetMethod(
            "IsExpectedInstanceDetailsException",
            BindingFlags.NonPublic | BindingFlags.Static);

        Assert.NotNull(method);
        var exception = (Exception)Activator.CreateInstance(exceptionType)!;
        Assert.Equal(expected, method.Invoke(null, [exception]));
    }

    [Theory]
    [InlineData(typeof(IOException), true)]
    [InlineData(typeof(UnauthorizedAccessException), true)]
    [InlineData(typeof(InvalidOperationException), false)]
    public void Settings_exception_boundary_handles_only_file_failures(
        Type exceptionType,
        bool expected)
    {
        var method = typeof(MainViewModel).GetMethod(
            "IsExpectedSettingsException",
            BindingFlags.NonPublic | BindingFlags.Static);

        Assert.NotNull(method);
        var exception = (Exception)Activator.CreateInstance(exceptionType)!;
        Assert.Equal(expected, method.Invoke(null, [exception]));
    }

    [Fact]
    public async Task Instance_details_does_not_mask_programming_errors()
    {
        using var test = new TestDirectory();
        var viewModel = CreateViewModel();
        viewModel.VersionRoot = test.CreateDirectory("versions");
        var record = Instance("..", test.CreateDirectory("instance"));
        SetPrivateField(viewModel, "detailsLoadGeneration", 1L);
        SetPrivateField(
            viewModel,
            "<SelectedInstance>k__BackingField",
            new InstanceItemViewModel(record, record.BuildId, "Vanilla", 0));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            InvokeLoadInstanceDetailsAsync(viewModel, record, 1));
    }

    private static InstalledModReceipt Receipt(
        string id,
        string version,
        bool enabled,
        bool isLocal = false) => new()
    {
        Id = id,
        Name = id,
        Version = version,
        LoaderId = "modding-api",
        InstallRoot = $"Mods/{id}",
        Enabled = enabled,
        IsLocal = isLocal,
        Ownership = isLocal ? ModOwnership.LocalTakenOver : ModOwnership.Managed
    };

    private static InstalledModItemViewModel Installed(string id) => new(
        Receipt(id, "1.0.0", enabled: true) with { Name = id },
        null,
        static () => { });

    private static ModManifest Manifest(string id, string version) => new()
    {
        Id = id,
        Name = id,
        Version = version,
        DownloadUrl = $"https://example.invalid/{id}.zip",
        Sha256 = new string('A', 64),
        LoaderId = "modding-api"
    };

    private static ModManifest MarketManifest(string id, string name) => new()
    {
        Id = id,
        Name = name,
        Version = "1.0.0",
        DownloadUrl = $"https://example.invalid/{name}.zip",
        Sha256 = new string('A', 64),
        LoaderId = "modding-api-77",
        RepositoryUrl = $"https://github.com/example/{name}"
    };

    private static ModContentLoadResult ContentResult(ModManifest manifest, string readme) => new(
        ModContentLoadStatus.Remote,
        new ModContentDocument
        {
            RepositoryUrl = manifest.RepositoryUrl!,
            ReadmeMarkdown = readme,
            ReleaseNotesMarkdown = "## Release",
            UpdatedAt = DateTimeOffset.UtcNow
        },
        null);

    private static async Task WaitUntilAsync(Func<bool> predicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!predicate())
        {
            await Task.Delay(10, timeout.Token);
        }
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> predicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!await predicate())
        {
            await Task.Delay(10, timeout.Token);
        }
    }

    private static LoaderManifest LoaderManifestFor(string id, string packagePath) => new()
    {
        Id = id,
        Name = id,
        Version = id[(id.LastIndexOf('-') + 1)..],
        DownloadUrl = "https://example.invalid/loader.zip",
        SizeBytes = new FileInfo(packagePath).Length,
        Sha256 = FileSha256(packagePath),
        SupportedBuildIds = ["1.5.78.11833"]
    };

    private static string LoaderPackageEntry(string id) =>
        id.StartsWith("bepinex-", StringComparison.OrdinalIgnoreCase)
            ? "BepInEx/core/BepInEx.dll"
            : "MMHOOK_Assembly-CSharp.dll";

    private static string LoaderInstalledPath(string id) =>
        id.StartsWith("bepinex-", StringComparison.OrdinalIgnoreCase)
            ? Path.Combine("BepInEx", "core", "BepInEx.dll")
            : Path.Combine("hollow_knight_Data", "Managed", "MMHOOK_Assembly-CSharp.dll");

    private static InstanceRecord Instance(string id, string rootPath) => new()
    {
        Id = id,
        Name = id,
        RootPath = rootPath,
        BuildId = "build-1",
        CreatedAt = DateTimeOffset.UtcNow
    };

    private static async Task InvokeLoadInstanceDetailsAsync(
        MainViewModel viewModel,
        InstanceRecord record,
        long generation = 0)
    {
        // A SelectedInstance assignment starts its own detail load asynchronously.
        // Await that task first so a manual invocation never races the same
        // non-thread-safe InstalledMods collection with it.
        if (typeof(MainViewModel).GetField(
                "detailsLoadTask",
                BindingFlags.Instance | BindingFlags.NonPublic) is { } taskField
            && taskField.GetValue(viewModel) is Task current
            && !current.IsCompleted)
        {
            await current;
        }

        var method = typeof(MainViewModel).GetMethod(
            "LoadInstanceDetailsAsync",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        await Assert.IsAssignableFrom<Task>(method.Invoke(
            viewModel,
            [record, generation, CancellationToken.None, false, null, null]));
    }

    private static Task InvokeLoadModPresetsAsync(
        MainViewModel viewModel,
        InstanceRecord record)
    {
        var method = typeof(MainViewModel).GetMethod(
            "LoadModPresetsAsync",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        return Assert.IsAssignableFrom<Task>(method.Invoke(
            viewModel,
            [record, CancellationToken.None]));
    }

    private static string PresetFileName(string id) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id))) + ".json";

    private static Task InvokeRefreshAsync(MainViewModel viewModel)
    {
        var method = typeof(MainViewModel).GetMethod(
            "RefreshAsync",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        return Assert.IsAssignableFrom<Task>(method.Invoke(viewModel, null));
    }

    private static void InvokeQueueDownloadQueueProjection(
        MainViewModel viewModel,
        params DownloadQueueGroup[] groups)
    {
        var method = typeof(DownloadCenterViewModel).GetMethod(
            "QueueDownloadQueueProjection",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        method.Invoke(viewModel.DownloadCenter, [groups]);
    }

    private static void InvokeApplyPendingDownloadQueueProjection(MainViewModel viewModel)
    {
        var method = typeof(DownloadCenterViewModel).GetMethod(
            "ApplyPendingDownloadQueueProjection",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        method.Invoke(viewModel.DownloadCenter, null);
    }

    private static DownloadQueueGroup QueueGroup(string id, DownloadQueueGroupState state) => new()
    {
        Id = id,
        DeduplicationKey = $"instance:mod:{id}",
        Name = id,
        TargetInstanceId = "instance",
        TargetInstanceName = "Instance",
        TargetInstanceRoot = "C:\\versions\\instance",
        CreatedAt = DateTimeOffset.UtcNow,
        State = state,
        Items =
        [
            new DownloadQueueItem
            {
                Id = $"{id}:item",
                PackageId = id,
                Name = id,
                State = state switch
                {
                    DownloadQueueGroupState.Completed => DownloadQueueItemState.Completed,
                    DownloadQueueGroupState.Failed => DownloadQueueItemState.Failed,
                    DownloadQueueGroupState.Canceled => DownloadQueueItemState.Canceled,
                    _ => DownloadQueueItemState.Pending
                }
            }
        ]
    };

    private static void InstallExternalBepInEx(string instanceRoot)
    {
        var coreRoot = Path.Combine(instanceRoot, "BepInEx", "core");
        Directory.CreateDirectory(coreRoot);
        File.Copy(typeof(MainViewModel).Assembly.Location, Path.Combine(coreRoot, "BepInEx.dll"));
    }

    private static void InstallExternalModdingApi(string instanceRoot)
    {
        var managedRoot = Path.Combine(instanceRoot, "hollow_knight_Data", "Managed");
        Directory.CreateDirectory(managedRoot);
        File.WriteAllText(Path.Combine(managedRoot, "MMHOOK_Assembly-CSharp.dll"), "hook");
    }

    private static void InvokeRebuildSettingOptions(MainViewModel viewModel)
    {
        var method = typeof(MainViewModel).GetMethod(
            "RebuildSettingOptions",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        method.Invoke(viewModel, null);
    }

    private static void InvokeApplyLanguage(MainViewModel viewModel, UiLanguage language)
    {
        var method = typeof(MainViewModel).GetMethod(
            "ApplyLanguage",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        method.Invoke(viewModel, [language]);
    }

    private static void SetOfficialCatalogResult(
        MainViewModel viewModel,
        Crystalfly.Core.Catalog.OfficialCatalogLoadResult result)
    {
        var field = typeof(MainViewModel).GetField(
            "officialCatalogResult",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        field.SetValue(viewModel, result);
    }

    private static void InvokeRebuildMarketCatalog(MainViewModel viewModel)
    {
        var method = typeof(MainViewModel).GetMethod(
            "RebuildMarketCatalog",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        method.Invoke(viewModel, null);
    }

    private static string[] MarketFilterLabels(MainViewModel viewModel) =>
    [
        viewModel.MarketBuildOptions[0].Name,
        viewModel.MarketLoaderOptions[0].Name,
        viewModel.MarketSourceOptions[0].Name,
        viewModel.MarketTagOptions[0].Name
    ];

    private static void SetCatalog(MainViewModel viewModel, GameCatalog catalog)
    {
        var field = typeof(MainViewModel).GetField(
            "catalog",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        field.SetValue(viewModel, catalog);
    }

    private static void SetPrivateField(MainViewModel viewModel, string name, object value)
    {
        var field = typeof(MainViewModel).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        field.SetValue(viewModel, value);
    }

    private static void SetCurrentLoaderInspection(MainViewModel viewModel, LoaderInspection inspection)
    {
        var field = typeof(MainViewModel).GetField(
            "currentLoaderInspection",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        field.SetValue(viewModel, inspection);
    }

    private static T GetPrivateField<T>(object target, string name)
    {
        var field = target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        return Assert.IsType<T>(field.GetValue(target));
    }

    private static T GetPrivateAssignableField<T>(MainViewModel viewModel, string name)
    {
        var field = typeof(MainViewModel).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        return Assert.IsAssignableFrom<T>(field.GetValue(viewModel));
    }

    private static void CreateZip(string path, params (string Name, string Content)[] entries)
    {
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var item in entries)
        {
            var entry = archive.CreateEntry(item.Name);
            using var writer = new StreamWriter(entry.Open(), Encoding.UTF8, leaveOpen: false);
            writer.Write(item.Content);
        }
    }

    private static string FileSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static string InvokeUniqueInstanceName(MainViewModel viewModel, string version)
    {
        var method = typeof(MainViewModel).GetMethod(
            "UniqueInstanceName",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        return Assert.IsType<string>(method.Invoke(viewModel, [version]));
    }

    [Fact]
    public async Task Mod_pack_workspace_filters_lists_without_losing_the_selected_pack()
    {
        await using var viewModel = CreateViewModel();
        var practice = new ModPreset
        {
            Id = "practice",
            Name = "Practice Pack",
            GameBuildId = "1.5.78.11833",
            LoaderId = "modding-api-77",
            ApplyMode = ModPresetApplyMode.Append,
            Entries =
            [
                new ModPresetEntry { Id = "hkmod:Helper", Name = "Helper", Version = "1.0.0" },
                new ModPresetEntry { Id = "hkmod:Benchwarp", Name = "Benchwarp", Version = "3.2.0" }
            ]
        };
        var speedrun = practice with { Id = "speedrun", Name = "Speedrun Pack", Entries = [] };
        viewModel.ModPresets.Add(practice);
        viewModel.ModPresets.Add(speedrun);
        viewModel.SelectedPreset = practice;

        viewModel.ModPackSearchText = "speedrun";
        viewModel.ModPackEntrySearchText = "helper";
        viewModel.ToggleSelectedPresetEntriesCommand.Execute(null);

        Assert.Equal(speedrun, Assert.Single(viewModel.VisibleModPacks));
        Assert.Equal(practice, viewModel.SelectedPreset);
        Assert.Equal("hkmod:Helper", Assert.Single(viewModel.VisibleSelectedModPackEntries).Id);
        Assert.True(viewModel.IsSelectedPresetEntriesExpanded);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Copy_preset_keeps_submitted_source_and_name_while_waiting_for_instance_operation(bool clearSelection)
    {
        var versionRoot = applicationData.CreateDirectory("preset-copy-versions");
        var record = Instance("practice", applicationData.CreateDirectory("preset-copy-versions", "practice"));
        var presetsRoot = Path.Combine(versionRoot, ".crystalfly", "instances", record.Id, "presets");
        Directory.CreateDirectory(presetsRoot);
        var source = new ModPreset
        {
            Id = "source",
            Name = "Original",
            GameBuildId = record.BuildId,
            LoaderId = "modding-api-77",
            ApplyMode = ModPresetApplyMode.Append,
            Entries = [new ModPresetEntry { Id = "helper", Name = "Helper", Version = "1.0" }]
        };
        var other = source with { Id = "other", Name = "Other", Entries = [] };
        foreach (var preset in new[] { source, other })
        {
            await File.WriteAllTextAsync(
                Path.Combine(presetsRoot, PresetFileName(preset.Id)), CrystalflyJson.Serialize(preset));
        }
        await using var viewModel = CreateViewModel();
        viewModel.VersionRoot = versionRoot;
        viewModel.SelectedInstance = new InstanceItemViewModel(record, record.BuildId, "Vanilla", 0);
        await GetPrivateAssignableField<Task>(viewModel, "detailsLoadTask");
        viewModel.SelectedPreset = viewModel.ModPresets.Single(preset => preset.Id == source.Id);
        viewModel.PresetCopyName = "  Submitted copy  ";
        var coordinator = GetPrivateField<InstanceOperationCoordinator>(viewModel, "instanceOperationCoordinator");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocker = coordinator.RunAsync(record.Id, async _ =>
        {
            entered.SetResult();
            await release.Task;
        });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var copy = viewModel.CopySelectedPresetCommand.ExecuteAsync(null);
        try
        {
            Assert.True(viewModel.IsBusy);
            Assert.False(copy.IsCompleted);
            viewModel.SelectedPreset = clearSelection ? null : other;
            viewModel.PresetCopyName = "Later edit";
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAll(blocker, copy).WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.Null(viewModel.ErrorMessage);
        var copied = Assert.Single(viewModel.ModPresets, preset => preset.Id != source.Id && preset.Id != other.Id);
        Assert.Equal("Submitted copy", copied.Name);
        var copiedEntry = Assert.Single(copied.Entries);
        Assert.Equal("helper", copiedEntry.Id);
        Assert.Equal("Helper", copiedEntry.Name);
        Assert.Equal("1.0", copiedEntry.Version);
        Assert.Empty(copiedEntry.FileHashes);
        Assert.Equal(copied.Id, viewModel.SelectedPreset?.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Capture_preset_keeps_submitted_name_and_mode_while_waiting_for_instance_operation(bool recapture)
    {
        var versionRoot = applicationData.CreateDirectory("preset-capture-versions");
        var record = Instance("practice", applicationData.CreateDirectory("preset-capture-versions", "practice"));
        await WritePresetTestLoaderAsync(record);
        var source = new ModPreset
        {
            Id = "source", Name = "Original", GameBuildId = record.BuildId,
            LoaderId = "modding-api-77", ApplyMode = ModPresetApplyMode.Append, Entries = []
        };
        if (recapture)
        {
            var presetsRoot = Path.Combine(versionRoot, ".crystalfly", "instances", record.Id, "presets");
            Directory.CreateDirectory(presetsRoot);
            await File.WriteAllTextAsync(
                Path.Combine(presetsRoot, PresetFileName(source.Id)), CrystalflyJson.Serialize(source));
        }
        await using var viewModel = CreateViewModel();
        viewModel.VersionRoot = versionRoot;
        viewModel.SelectedInstance = new InstanceItemViewModel(record, record.BuildId, "Modding API", 0);
        await GetPrivateAssignableField<Task>(viewModel, "detailsLoadTask");
        viewModel.PresetName = "  Submitted name  ";
        viewModel.SelectedPresetModeOption = new SettingOption<ModPresetApplyMode>(ModPresetApplyMode.Exact, "Exact");
        var coordinator = GetPrivateField<InstanceOperationCoordinator>(viewModel, "instanceOperationCoordinator");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocker = coordinator.RunAsync(record.Id, async _ =>
        {
            entered.SetResult();
            await release.Task;
        });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var capture = recapture
            ? viewModel.RecaptureSelectedPresetCommand.ExecuteAsync(null)
            : viewModel.CreatePresetCommand.ExecuteAsync(null);
        try
        {
            Assert.True(viewModel.IsBusy);
            Assert.False(capture.IsCompleted);
            Assert.Contains(viewModel.Loc[recapture ? "LoadingPreset" : "LoadingPresetNew"], viewModel.Loading.Title);
            viewModel.PresetName = "Later edit";
            viewModel.SelectedPresetModeOption = new SettingOption<ModPresetApplyMode>(ModPresetApplyMode.Append, "Append");
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAll(blocker, capture).WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.Null(viewModel.ErrorMessage);
        var captured = Assert.Single(viewModel.ModPresets);
        Assert.Equal("Submitted name", captured.Name);
        Assert.Equal(ModPresetApplyMode.Exact, captured.ApplyMode);
        if (recapture)
        {
            Assert.Equal(source.Id, captured.Id);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Enqueue_preset_keeps_original_target_when_selection_changes_during_queue_initialization(bool clearSelection)
    {
        var versionRoot = applicationData.CreateDirectory("preset-queue-versions");
        var original = Instance("original", applicationData.CreateDirectory("preset-queue-versions", "original"));
        var other = Instance("other", applicationData.CreateDirectory("preset-queue-versions", "other"));
        await WritePresetTestLoaderAsync(original);
        await using var viewModel = CreateViewModel();
        viewModel.VersionRoot = versionRoot;
        viewModel.IsOfflineMode = true;
        SetPrivateField(viewModel, "catalog", new GameCatalog
        {
            Mods = [new ModManifest
            {
                Id = "helper", Name = "Helper", Version = "1.0", LoaderId = "modding-api-77",
                DownloadUrl = "https://example.invalid/helper.zip", Sha256 = new string('A', 64),
                SupportedBuildIds = [original.BuildId]
            }]
        });
        viewModel.SelectedInstance = new InstanceItemViewModel(original, original.BuildId, "Modding API", 0);
        await GetPrivateAssignableField<Task>(viewModel, "detailsLoadTask");
        viewModel.SelectedPreset = new ModPreset
        {
            Id = "source", Name = "Original", GameBuildId = original.BuildId,
            LoaderId = "modding-api-77", ApplyMode = ModPresetApplyMode.Append,
            Entries = [new ModPresetEntry { Id = "helper", Name = "Helper", Version = "1.0" }]
        };
        var queue = viewModel.DownloadCenter.DownloadQueue;
        var gate = GetPrivateField<SemaphoreSlim>(queue, "mutationGate");
        await gate.WaitAsync();
        var enqueue = viewModel.EnqueueSelectedPresetAsync();
        try
        {
            await WaitUntilAsync(() => viewModel.PresetApplySteps.Count > 0);
            Assert.False(enqueue.IsCompleted);
            viewModel.SelectedInstance = clearSelection
                ? null
                : new InstanceItemViewModel(other, other.BuildId, "Vanilla", 0);
            await GetPrivateAssignableField<Task>(viewModel, "detailsLoadTask");
        }
        finally
        {
            gate.Release();
            await enqueue.WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.Null(viewModel.ErrorMessage);
        var group = Assert.Single(queue.Groups);
        Assert.Equal(original.Id, group.TargetInstanceId);
        Assert.Equal(original.RootPath, group.TargetInstanceRoot);
        Assert.Equal("source", group.Items[0].PackageId);
        Assert.Equal(clearSelection ? null : other.Id, viewModel.SelectedInstance?.Id);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Shared_preset_import_keeps_original_instance_while_http_is_pending(
        bool clearSelection, bool changeVersionRoot)
    {
        var versionRoot = applicationData.CreateDirectory("shared-preset-versions");
        var original = Instance("original", applicationData.CreateDirectory("shared-preset-versions", "original"));
        var currentVersionRoot = changeVersionRoot
            ? applicationData.CreateDirectory("other-shared-preset-versions") : versionRoot;
        var currentRoot = Path.Combine(currentVersionRoot, "current");
        Directory.CreateDirectory(currentRoot);
        var current = Instance("current", currentRoot);
        var shared = new ModPreset
        {
            Id = "shared", Name = "Shared", GameBuildId = original.BuildId,
            LoaderId = "modding-api-77", ApplyMode = ModPresetApplyMode.Append, Entries = []
        };
        var currentPreset = shared with { Id = "current-preset", Name = "Current preset" };
        var currentPresetsRoot = Path.Combine(currentVersionRoot, ".crystalfly", "instances", current.Id, "presets");
        Directory.CreateDirectory(currentPresetsRoot);
        var currentFile = Path.Combine(currentPresetsRoot, PresetFileName(currentPreset.Id));
        var currentDocument = CrystalflyJson.Serialize(currentPreset);
        await File.WriteAllTextAsync(currentFile, currentDocument);
        using var handler = new DelayedPresetResponseHandler();
        using var client = new HttpClient(handler);
        using var policy = new NetworkPolicy();
        await using var viewModel = CreateViewModel();
        viewModel.VersionRoot = versionRoot;
        viewModel.SelectedInstance = new InstanceItemViewModel(original, original.BuildId, "Vanilla", 0);
        await GetPrivateAssignableField<Task>(viewModel, "detailsLoadTask");
        SetPrivateField(viewModel, "presetShareClient", new PresetShareClient(
            client, policy, new Uri("https://share.example.test/")));
        viewModel.PresetShareCode = "A1B2C3D4E5F6";
        var import = viewModel.ImportSharedPresetCommand.ExecuteAsync(null);
        await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        ModPreset? selectedAfterSwitch = null;
        try
        {
            viewModel.VersionRoot = currentVersionRoot;
            viewModel.SelectedInstance = clearSelection ? null
                : new InstanceItemViewModel(current, current.BuildId, "Vanilla", 0);
            await GetPrivateAssignableField<Task>(viewModel, "detailsLoadTask");
            selectedAfterSwitch = viewModel.SelectedPreset;
            viewModel.PresetShareCode = "Z9Y8X7W6V5U4";
        }
        finally
        {
            handler.Response.SetResult(CrystalflyJson.Serialize(new { Code = "A1B2C3D4E5F6", Preset = shared }));
            await import.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.Null(viewModel.ErrorMessage);
        var originalPresetsRoot = Path.Combine(versionRoot, ".crystalfly", "instances", original.Id, "presets");
        Assert.True(Directory.Exists(originalPresetsRoot), "The submitted instance must receive the shared preset.");
        var importedFile = Assert.Single(Directory.GetFiles(originalPresetsRoot, "*.json"));
        var imported = await AtomicJsonStore.ReadAsync<ModPreset>(importedFile);
        Assert.Equal(shared.Name, imported.Name);
        Assert.Equal(currentDocument, await File.ReadAllTextAsync(currentFile));
        Assert.Single(Directory.GetFiles(currentPresetsRoot, "*.json"));
        Assert.Same(selectedAfterSwitch, viewModel.SelectedPreset);
        Assert.Equal(clearSelection ? null : current.Id, viewModel.SelectedInstance?.Id);
        Assert.Equal("Z9Y8X7W6V5U4", viewModel.PresetShareCode);
        if (changeVersionRoot)
        {
            Assert.False(Directory.Exists(Path.Combine(
                currentVersionRoot, ".crystalfly", "instances", original.Id)));
        }
    }

    [Theory]
    [InlineData(false, "{invalid response")]
    [InlineData(true, "{invalid response")]
    [InlineData(true, "{\"code\":\"A1B2C3D4E5F6\",\"preset\":null}")]
    [InlineData(true, "{\"code\":\"A1B2C3D4E5F6\"}")]
    public async Task Invalid_share_response_reports_error_without_escaping_command(bool import, string response)
    {
        using var handler = new DelayedPresetResponseHandler();
        using var client = new HttpClient(handler);
        using var policy = new NetworkPolicy();
        await using var viewModel = CreateViewModel();
        viewModel.VersionRoot = applicationData.CreateDirectory("invalid-share");
        viewModel.SelectedInstance = new InstanceItemViewModel(
            Instance("original", applicationData.CreateDirectory("invalid-share", "original")), "Build", "Vanilla", 0);
        await GetPrivateAssignableField<Task>(viewModel, "detailsLoadTask");
        viewModel.SelectedPreset = new ModPreset
        {
            Id = "original", Name = "Original", GameBuildId = "build",
            LoaderId = "modding-api-77", ApplyMode = ModPresetApplyMode.Append, Entries = []
        };
        SetPrivateField(viewModel, "presetShareClient", new PresetShareClient(
            client, policy, new Uri("https://share.example.test/")));
        viewModel.PresetShareCode = "A1B2C3D4E5F6";
        handler.Response.SetResult(response);
        await (import ? viewModel.ImportSharedPresetCommand.ExecuteAsync(null)
            : viewModel.ShareSelectedPresetCommand.ExecuteAsync(null));
        Assert.False(string.IsNullOrWhiteSpace(viewModel.ErrorMessage));
        Assert.False(viewModel.HasLastPresetShare);
        Assert.Empty(viewModel.ModPresets);
    }

    [Fact]
    public async Task Shared_preset_import_reports_non_shutdown_cancellation_without_writing()
    {
        using var handler = new DelayedPresetResponseHandler();
        using var client = new HttpClient(handler);
        using var policy = new NetworkPolicy();
        await using var viewModel = CreateViewModel();
        viewModel.VersionRoot = applicationData.CreateDirectory("cancelled-share");
        viewModel.SelectedInstance = new InstanceItemViewModel(
            Instance("original", applicationData.CreateDirectory("cancelled-share", "original")), "Build", "Vanilla", 0);
        await GetPrivateAssignableField<Task>(viewModel, "detailsLoadTask");
        SetPrivateField(viewModel, "presetShareClient", new PresetShareClient(
            client, policy, new Uri("https://share.example.test/")));
        viewModel.PresetShareCode = "A1B2C3D4E5F6";
        var import = viewModel.ImportSharedPresetCommand.ExecuteAsync(null);
        await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        handler.Response.SetCanceled();
        await import.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(string.IsNullOrWhiteSpace(viewModel.ErrorMessage));
        Assert.False(viewModel.IsBusy);
        Assert.Empty(viewModel.ModPresets);
        var presetsRoot = Path.Combine(viewModel.VersionRoot, ".crystalfly", "instances", "original", "presets");
        Assert.False(Directory.Exists(presetsRoot) && Directory.EnumerateFiles(presetsRoot).Any());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Preset_export_reports_write_failure_without_replacing_existing_data(bool targetIsDirectory)
    {
        var versionRoot = applicationData.CreateDirectory("preset-export-versions");
        var record = Instance("original", applicationData.CreateDirectory("preset-export-versions", "original"));
        var source = new ModPreset
        {
            Id = "source", Name = "Original", GameBuildId = record.BuildId,
            LoaderId = "modding-api-77", ApplyMode = ModPresetApplyMode.Append, Entries = []
        };
        var presetsRoot = Path.Combine(versionRoot, ".crystalfly", "instances", record.Id, "presets");
        Directory.CreateDirectory(presetsRoot);
        var sourcePath = Path.Combine(presetsRoot, PresetFileName(source.Id));
        var sourceDocument = CrystalflyJson.Serialize(source);
        await File.WriteAllTextAsync(sourcePath, sourceDocument);
        var exportRoot = applicationData.CreateDirectory("preset-export-target");
        var destination = Path.Combine(exportRoot, "export.json");
        var preservedFile = targetIsDirectory ? Path.Combine(destination, "preserved.txt") : destination;
        if (targetIsDirectory)
        {
            Directory.CreateDirectory(destination);
        }
        await File.WriteAllTextAsync(preservedFile, "existing contents");
        await using var viewModel = CreateViewModel();
        viewModel.VersionRoot = versionRoot;
        viewModel.SelectedInstance = new InstanceItemViewModel(record, record.BuildId, "Vanilla", 0);
        await GetPrivateAssignableField<Task>(viewModel, "detailsLoadTask");
        viewModel.SelectedPreset = Assert.Single(viewModel.ModPresets);
        using (var fileLock = targetIsDirectory ? null
            : new FileStream(destination, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await viewModel.ExportSelectedPresetToFileAsync(destination);
        }
        Assert.False(string.IsNullOrWhiteSpace(viewModel.ErrorMessage));
        Assert.Equal("existing contents", await File.ReadAllTextAsync(preservedFile));
        Assert.Equal(sourceDocument, await File.ReadAllTextAsync(sourcePath));
        Assert.Empty(Directory.GetFiles(exportRoot, "*.tmp", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData("valid", "export")]
    [InlineData("valid", "export.JSON")]
    [InlineData("valid", "existing.json")]
    [InlineData("missing", "existing.json")]
    [InlineData("corrupt", "existing.json")]
    [InlineData("cancelled", "existing.json")]
    public async Task Preset_export_preserves_files_and_reports_source_failure(string sourceState, string fileName)
    {
        var versionRoot = applicationData.CreateDirectory("export-source-versions");
        var record = Instance("original", applicationData.CreateDirectory("export-source-versions", "original"));
        var source = new ModPreset
        {
            Id = "source", Name = "Original", GameBuildId = record.BuildId,
            LoaderId = "modding-api-77", ApplyMode = ModPresetApplyMode.Append, Entries = []
        };
        var presetsRoot = Path.Combine(versionRoot, ".crystalfly", "instances", record.Id, "presets");
        Directory.CreateDirectory(presetsRoot);
        var sourcePath = Path.Combine(presetsRoot, PresetFileName(source.Id));
        var sourceDocument = CrystalflyJson.Serialize(source);
        await File.WriteAllTextAsync(sourcePath, sourceDocument);
        var exportRoot = applicationData.CreateDirectory("export-source-target");
        var destination = Path.Combine(exportRoot, fileName);
        if (fileName == "existing.json")
        {
            await File.WriteAllTextAsync(destination, "existing contents");
        }
        await using var viewModel = CreateViewModel();
        viewModel.VersionRoot = versionRoot;
        viewModel.SelectedInstance = new InstanceItemViewModel(record, record.BuildId, "Vanilla", 0);
        await GetPrivateAssignableField<Task>(viewModel, "detailsLoadTask");
        viewModel.SelectedPreset = Assert.Single(viewModel.ModPresets);
        viewModel.ErrorMessage = "Previous error";
        if (sourceState == "missing")
        {
            File.Delete(sourcePath);
        }
        else if (sourceState == "corrupt")
        {
            await File.WriteAllTextAsync(sourcePath, "{invalid preset");
        }
        else if (sourceState == "cancelled")
        {
            GetPrivateField<CancellationTokenSource>(viewModel, "lifetimeCancellation").Cancel();
        }

        await viewModel.ExportSelectedPresetToFileAsync(destination);

        var resultPath = Path.HasExtension(destination) ? destination : destination + ".json";
        if (sourceState == "valid")
        {
            Assert.Equal(sourceDocument, await File.ReadAllTextAsync(resultPath));
        }
        else
        {
            Assert.Equal("existing contents", await File.ReadAllTextAsync(resultPath));
        }
        if (sourceState is "missing" or "corrupt")
        {
            Assert.False(string.IsNullOrWhiteSpace(viewModel.ErrorMessage));
            Assert.NotEqual("Previous error", viewModel.ErrorMessage);
        }
        else
        {
            Assert.Null(viewModel.ErrorMessage);
            Assert.Equal(sourceDocument, await File.ReadAllTextAsync(sourcePath));
        }
        Assert.Single(Directory.GetFiles(exportRoot));
        Assert.Empty(Directory.GetFiles(exportRoot, "*.tmp"));
    }

    [Fact]
    public async Task Preset_file_import_cancels_on_shutdown_while_waiting_without_writing_or_reporting_error()
    {
        var versionRoot = applicationData.CreateDirectory("import-cancel-versions");
        var record = Instance("original", applicationData.CreateDirectory("import-cancel-versions", "original"));
        var source = new ModPreset
        {
            Id = "source", Name = "Original", GameBuildId = record.BuildId,
            LoaderId = "modding-api-77", ApplyMode = ModPresetApplyMode.Append, Entries = []
        };
        var path = Path.Combine(versionRoot, "import.json");
        var document = CrystalflyJson.Serialize(source);
        await File.WriteAllTextAsync(path, document);
        await using var viewModel = CreateViewModel();
        viewModel.VersionRoot = versionRoot;
        viewModel.SelectedInstance = new InstanceItemViewModel(record, record.BuildId, "Vanilla", 0);
        await GetPrivateAssignableField<Task>(viewModel, "detailsLoadTask");
        var coordinator = GetPrivateField<InstanceOperationCoordinator>(viewModel, "instanceOperationCoordinator");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocker = coordinator.RunAsync(record.Id, async _ =>
        {
            entered.SetResult();
            await release.Task;
        });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            var import = viewModel.ImportPresetFromFileAsync(path);
            Assert.False(import.IsCompleted);
            Assert.True(viewModel.IsBusy);
            var shutdown = viewModel.DisposeAsync().AsTask();
            await Task.WhenAll(import, shutdown).WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            release.TrySetResult();
            await blocker.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.False(viewModel.IsBusy);
        Assert.Null(viewModel.ErrorMessage);
        Assert.Empty(viewModel.ModPresets);
        var presetsRoot = Path.Combine(versionRoot, ".crystalfly", "instances", record.Id, "presets");
        Assert.False(Directory.Exists(presetsRoot) && Directory.EnumerateFiles(presetsRoot).Any());
        Assert.Equal(document, await File.ReadAllTextAsync(path));
    }

    private sealed class DelayedPresetResponseHandler : HttpMessageHandler
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<string> Response { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(await Response.Task.WaitAsync(cancellationToken), Encoding.UTF8, "application/json")
            };
        }
    }

    private static async Task WritePresetTestLoaderAsync(InstanceRecord record)
    {
        const string relative = "hollow_knight_Data/Managed/MMHOOK_Assembly-CSharp.dll";
        var path = Path.Combine(record.RootPath, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "loader");
        var stateRoot = Path.GetDirectoryName(InstanceSidecar.GetMetadataPath(record.RootPath, record.Id))!;
        await AtomicJsonStore.WriteAsync(Path.Combine(stateRoot, "loader.json"), new InstalledPackageReceipt
        {
            PackageId = "modding-api-77", LoaderState = LoaderState.ModdingApi,
            Files = [new InstalledFileReceipt { RelativePath = relative, Sha256 = FileSha256(path) }]
        });
    }

    [Fact]
    public async Task Preset_reload_for_previous_instance_does_not_replace_current_instance_workspace()
    {
        var versionRoot = applicationData.CreateDirectory("preset-reload-versions");
        var previous = Instance("previous", applicationData.CreateDirectory("preset-reload-versions", "previous"));
        var current = Instance("current", applicationData.CreateDirectory("preset-reload-versions", "current"));
        var currentPreset = new ModPreset
        {
            Id = "current-preset",
            Name = "Current preset",
            GameBuildId = current.BuildId,
            LoaderId = "modding-api-77",
            ApplyMode = ModPresetApplyMode.Append,
            Entries = []
        };
        await using var viewModel = CreateViewModel();
        viewModel.VersionRoot = versionRoot;
        viewModel.SelectedInstance = new InstanceItemViewModel(current, current.BuildId, "Vanilla", 0);
        await GetPrivateAssignableField<Task>(viewModel, "detailsLoadTask");
        viewModel.ModPresets.Add(currentPreset);
        viewModel.SelectedPreset = currentPreset;
        viewModel.HasPresetRestorePoint = true;

        await InvokeLoadModPresetsAsync(viewModel, previous);

        Assert.Same(currentPreset, Assert.Single(viewModel.ModPresets));
        Assert.Same(currentPreset, viewModel.SelectedPreset);
        Assert.True(viewModel.HasPresetRestorePoint);
    }

    [Fact]
    public async Task Preset_reload_racing_instance_details_load_never_duplicates_mod_presets()
    {
        using var test = new TestDirectory();
        var applicationDataRoot = test.CreateDirectory("app-data");
        var versionRoot = test.CreateDirectory("versions");
        var instanceRoot = test.CreateDirectory("versions", "practice");
        var record = Instance("practice", instanceRoot);
        var presetsRoot = Path.Combine(versionRoot, ".crystalfly", "instances", record.Id, "presets");
        Directory.CreateDirectory(presetsRoot);
        var presets = Enumerable.Range(0, 200).Select(index => new ModPreset
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = $"Preset {index:0000}",
            GameBuildId = record.BuildId,
            LoaderId = "modding-api-77",
            ApplyMode = ModPresetApplyMode.Append,
            Entries = []
        }).ToArray();
        foreach (var preset in presets)
        {
            await File.WriteAllTextAsync(
                Path.Combine(presetsRoot, PresetFileName(preset.Id)),
                System.Text.Json.JsonSerializer.Serialize(preset, CrystalflyJson.Options));
        }
        await using var viewModel = new MainViewModel(applicationDataRoot)
        {
            VersionRoot = versionRoot
        };
        var delays = new[] { 0, 5, 10, 20, 40 };
        var worstCount = 0;
        for (var round = 0; round < 20; round++)
        {
            viewModel.SelectedInstance = new InstanceItemViewModel(
                record,
                record.BuildId,
                round % 2 == 0 ? "Vanilla" : "BepInEx",
                round);
            await Task.Delay(delays[round % delays.Length]);
            var first = InvokeLoadModPresetsAsync(viewModel, record);
            var second = InvokeLoadModPresetsAsync(viewModel, record);
            await Task.WhenAll(first, second);
            await WaitUntilAsync(() => !viewModel.IsLoadingInstanceDetails);
            worstCount = Math.Max(worstCount, viewModel.ModPresets.Count);
            Assert.True(
                viewModel.ModPresets.Count == presets.Length,
                $"round {round} delay={delays[round % delays.Length]}: "
                + $"ModPresets={viewModel.ModPresets.Count} (worst={worstCount}) "
                + $"Visible={viewModel.VisibleModPacks.Count}");
            Assert.Equal(
                presets.Length,
                viewModel.ModPresets.Select(preset => preset.Id)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Count());
            Assert.Equal(viewModel.ModPresets.Count, viewModel.VisibleModPacks.Count);

            // A later reload must keep the user's selection instead of snapping
            // back to the first entry.
            viewModel.SelectedPreset = viewModel.ModPresets.First(preset => preset.Id == presets[7].Id);
            await InvokeLoadModPresetsAsync(viewModel, record);
            Assert.Equal(presets[7].Id, viewModel.SelectedPreset?.Id);
            Assert.Equal(presets.Length, viewModel.ModPresets.Count);
        }
    }

    [Fact]
    public async Task Opening_activity_after_restart_shows_cached_results_before_network_completes()
    {
        string root = applicationData.CreateDirectory("speedrun-cold-cache");
        var checkedAt = DateTimeOffset.UtcNow.AddHours(-1);
        var activities = Enum.GetValues<SpeedrunGame>().Select(game =>
        {
            var board = new SpeedrunBoardDescriptor(game, "cached", "Any%", null, null, []);
            var run = new SpeedrunPodiumEntry(game.ToString(), 1, "Cached runner", "PT1M", 60, checkedAt, null);
            return new SpeedrunActivityEntry(run.RunId, SpeedrunActivityKind.WorldRecord, board, run, checkedAt);
        }).ToArray();
        var document = new SpeedrunActivityDocument
        {
            Activities = activities,
            Boards = activities.ToDictionary(activity => activity.Board.Key,
                activity => new SpeedrunBoardBaseline(activity.Board, checkedAt, [activity.Run]))
        };
        var cachePath = Path.Combine(root, "speedrun-activity.json");
        await AtomicJsonStore.WriteAsync(cachePath, document);
        using var policy = new NetworkPolicy();
        var handler = new BlockingSpeedrunResponseHandler();
        using var httpClient = new HttpClient(handler);
        var client = new SpeedrunComClient(httpClient, Path.Combine(root, "speedrun-cache"), policy);
        await using var viewModel = new MainViewModel(root, speedrunComClientOverride: client) { CurrentPage = "Speedrun" };
        var toasts = new List<string>();
        viewModel.ToastRequested += toast => toasts.Add(toast);

        viewModel.SelectSpeedrunTabCommand.Execute("Activity");
        await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(viewModel.IsSpeedrunActivityLoading);
        Assert.Equal(4, viewModel.SpeedrunActivities.Count);
        Assert.True(viewModel.IsSpeedrunActivityFilterAll);
        Assert.Equal(4, viewModel.VisibleSpeedrunActivities.Count);
        Assert.Equal(viewModel.Loc["SpeedrunActivityCached"], viewModel.SpeedrunActivityStatus);
        foreach (var game in Enum.GetValues<SpeedrunGame>())
        {
            viewModel.SelectSpeedrunActivityFilterCommand.Execute(game.ToString());
            Assert.Equal(game.ToString(), Assert.Single(viewModel.VisibleSpeedrunActivities).RunId);
        }
        Assert.Empty(toasts);
        typeof(MainViewModel).GetMethod("BeginSpeedrunActivityLoad", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(viewModel, [true, false]);
        Assert.True(viewModel.IsSpeedrunActivityLoading);
        Assert.Equal(4, viewModel.SpeedrunActivities.Count);
        await viewModel.DisposeAsync();
        Assert.True(handler.Canceled.Task.IsCompleted);
        Assert.False(viewModel.IsSpeedrunActivityLoading);
        Assert.Equal(4, (await AtomicJsonStore.ReadAsync<SpeedrunActivityDocument>(cachePath)).Activities.Count);
    }

    [Fact]
    public async Task Switching_to_activity_tab_with_fresh_cache_does_not_reload()
    {
        string root = applicationData.CreateDirectory("speedrun-fresh-cache");
        using var policy = new NetworkPolicy();
        var handler = new CountingSpeedrunResponseHandler();
        using var httpClient = new HttpClient(handler);
        var speedrunClient = new SpeedrunComClient(
            httpClient,
            Path.Combine(root, "speedrun-cache"),
            policy);
        await using var viewModel = new MainViewModel(
            root,
            speedrunComClientOverride: speedrunClient)
        {
            CurrentPage = "Speedrun",
            CurrentSpeedrunTab = "Environment"
        };

        // First load populates the in-memory cache.
        await viewModel.RefreshSpeedrunActivityCommand.ExecuteAsync(null);
        int callsAfterFirstLoad = handler.RequestCount;
        Assert.True(callsAfterFirstLoad > 0);

        // Switching to the Activity tab inside the cache window must not hit the network.
        viewModel.SelectSpeedrunTabCommand.Execute("Activity");

        Assert.Equal(callsAfterFirstLoad, handler.RequestCount);
        Assert.False(viewModel.IsSpeedrunActivityLoading);
    }

    [Fact]
    public async Task Background_refresh_loop_shows_loading_until_refresh_is_cancelled()
    {
        string root = applicationData.CreateDirectory("speedrun-refresh-loop");
        using var policy = new NetworkPolicy();
        var handler = new CountingSpeedrunResponseHandler();
        using var httpClient = new HttpClient(handler);
        var speedrunClient = new SpeedrunComClient(
            httpClient,
            Path.Combine(root, "speedrun-cache"),
            policy);
        await using var viewModel = new MainViewModel(
            root,
            speedrunComClientOverride: speedrunClient)
        {
            CurrentPage = "Speedrun",
            CurrentSpeedrunTab = "Environment"
        };

        await viewModel.RefreshSpeedrunActivityCommand.ExecuteAsync(null);
        int callsAfterFirstLoad = handler.RequestCount;

        handler.BlockRequests = true;
        // Shorten the production 15-minute interval so the test can observe a loop iteration.
        var intervalField = typeof(MainViewModel).GetField(
            "SpeedrunActivityRefreshInterval",
            BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(intervalField);
        intervalField.SetValue(null, TimeSpan.FromMilliseconds(150));
        try
        {
            _ = viewModel.StartSpeedrunActivityRefreshLoop();
            await handler.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(handler.RequestCount > callsAfterFirstLoad);
            Assert.True(viewModel.IsSpeedrunActivityLoading);
            await viewModel.DisposeAsync();
            Assert.False(viewModel.IsSpeedrunActivityLoading);
        }
        finally
        {
            // Restore the production interval so other tests that initialize the
            // view model (and thus start the loop) are not affected by this override.
            intervalField.SetValue(null, TimeSpan.FromMinutes(15));
        }
    }

    [Fact]
    public async Task Background_refresh_loop_survives_unexpected_loading_error()
    {
        string root = applicationData.CreateDirectory("speedrun-refresh-loop-errors");
        using var policy = new NetworkPolicy();
        var handler = new ThrowingSpeedrunResponseHandler();
        using var httpClient = new HttpClient(handler);
        var speedrunClient = new SpeedrunComClient(
            httpClient,
            Path.Combine(root, "speedrun-cache"),
            policy);
        await using var viewModel = new MainViewModel(
            root,
            speedrunComClientOverride: speedrunClient)
        {
            CurrentPage = "Speedrun",
            CurrentSpeedrunTab = "Environment"
        };

        var intervalField = typeof(MainViewModel).GetField(
            "SpeedrunActivityRefreshInterval",
            BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(intervalField);
        intervalField.SetValue(null, TimeSpan.FromMilliseconds(150));
        try
        {
            _ = viewModel.StartSpeedrunActivityRefreshLoop();
            await WaitUntilAsync(() => handler.Attempts >= 2 && viewModel.HasSpeedrunActivityError);

            // Each attempt here is a new refresh, not two parallel requests in one refresh.
            Assert.False(string.IsNullOrWhiteSpace(viewModel.SpeedrunActivityError));
            Assert.True(
                handler.Attempts >= 2,
                $"expected at least 2 refresh attempts, got {handler.Attempts}");
        }
        finally
        {
            intervalField.SetValue(null, TimeSpan.FromMinutes(15));
        }
    }

    [Fact]
    public async Task Dispose_waits_for_background_speedrun_refresh()
    {
        string root = applicationData.CreateDirectory("speedrun-refresh-dispose");
        using var policy = new NetworkPolicy();
        var handler = new BlockingSpeedrunResponseHandler();
        using var httpClient = new HttpClient(handler);
        var speedrunClient = new SpeedrunComClient(
            httpClient,
            Path.Combine(root, "speedrun-cache"),
            policy);
        var viewModel = new MainViewModel(root, speedrunComClientOverride: speedrunClient)
        {
            CurrentPage = "Speedrun",
            CurrentSpeedrunTab = "Environment"
        };
        var intervalField = typeof(MainViewModel).GetField(
            "SpeedrunActivityRefreshInterval",
            BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(intervalField);
        intervalField.SetValue(null, TimeSpan.FromMilliseconds(20));
        try
        {
            Task refreshLoop = viewModel.StartSpeedrunActivityRefreshLoop();
            await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

            await viewModel.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(handler.Canceled.Task.IsCompleted);
            Assert.True(refreshLoop.IsCompleted);
        }
        finally
        {
            intervalField.SetValue(null, TimeSpan.FromMinutes(15));
            await viewModel.DisposeAsync();
        }
    }

    [Fact]
    public async Task Dispose_waits_for_refresh_loop_started_during_initialization()
    {
        string root = applicationData.CreateDirectory("speedrun-refresh-initialize-dispose");
        using var policy = new NetworkPolicy();
        var handler = new BlockingSpeedrunResponseHandler();
        using var httpClient = new HttpClient(handler);
        var speedrunClient = new SpeedrunComClient(
            httpClient,
            Path.Combine(root, "speedrun-cache"),
            policy);
        var viewModel = new MainViewModel(root, speedrunComClientOverride: speedrunClient);
        var intervalField = typeof(MainViewModel).GetField(
            "SpeedrunActivityRefreshInterval",
            BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(intervalField);
        intervalField.SetValue(null, TimeSpan.FromMilliseconds(20));
        try
        {
            await viewModel.InitializeAsync();
            await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

            await viewModel.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(handler.Canceled.Task.IsCompleted);
        }
        finally
        {
            intervalField.SetValue(null, TimeSpan.FromMinutes(15));
            await viewModel.DisposeAsync();
        }
    }

    [Fact]
    public async Task Activity_refresh_outside_the_speedrun_page_suppresses_toast_notifications()
    {
        string root = applicationData.CreateDirectory("speedrun-toast-scope");
        // Seed a stale baseline so the refresh detects the returned run as a new world record.
        var baselineAt = DateTimeOffset.Parse("2026-07-31T00:00:00Z");
        var board = new SpeedrunBoardDescriptor(
            SpeedrunGame.HollowKnight,
            "category-any",
            "Any%",
            null,
            null,
            []);
        await AtomicJsonStore.WriteAsync(
            Path.Combine(root, "speedrun-activity.json"),
            new SpeedrunActivityDocument
            {
                Boards = new Dictionary<string, SpeedrunBoardBaseline>(StringComparer.Ordinal)
                {
                    [board.Key] = new(
                        board,
                        baselineAt,
                        [new("old-run", 1, "Old Runner", "PT40M", 2400, baselineAt, null)])
                }
            },
            CancellationToken.None);

        using var policy = new NetworkPolicy();
        using var httpClient = new HttpClient(new NewRecordSpeedrunResponseHandler());
        var speedrunClient = new SpeedrunComClient(
            httpClient,
            Path.Combine(root, "speedrun-cache"),
            policy);
        await using var viewModel = new MainViewModel(
            root,
            speedrunComClientOverride: speedrunClient)
        {
            CurrentPage = "Launch",
            CurrentSpeedrunTab = "Activity"
        };
        var toasts = new List<string>();
        viewModel.ToastRequested += toast => toasts.Add(toast);

        await viewModel.RefreshSpeedrunActivityCommand.ExecuteAsync(null);

        Assert.Empty(toasts);
    }

    [Fact]
    public async Task Activity_refresh_on_the_speedrun_page_shows_toast_for_new_record()
    {
        string root = applicationData.CreateDirectory("speedrun-toast-on-page");
        // Seed a stale baseline so the refresh detects the returned run as a new world record.
        var baselineAt = DateTimeOffset.Parse("2026-07-31T00:00:00Z");
        var board = new SpeedrunBoardDescriptor(
            SpeedrunGame.HollowKnight,
            "category-any",
            "Any%",
            null,
            null,
            []);
        await AtomicJsonStore.WriteAsync(
            Path.Combine(root, "speedrun-activity.json"),
            new SpeedrunActivityDocument
            {
                Boards = new Dictionary<string, SpeedrunBoardBaseline>(StringComparer.Ordinal)
                {
                    [board.Key] = new(
                        board,
                        baselineAt,
                        [new("old-run", 1, "Old Runner", "PT40M", 2400, baselineAt, null)])
                }
            },
            CancellationToken.None);

        using var policy = new NetworkPolicy();
        using var httpClient = new HttpClient(new NewRecordSpeedrunResponseHandler());
        var speedrunClient = new SpeedrunComClient(
            httpClient,
            Path.Combine(root, "speedrun-cache"),
            policy);
        await using var viewModel = new MainViewModel(
            root,
            speedrunComClientOverride: speedrunClient)
        {
            CurrentPage = "Speedrun"
        };
        var toasts = new List<string>();
        viewModel.ToastRequested += toast => toasts.Add(toast);

        await viewModel.RefreshSpeedrunActivityCommand.ExecuteAsync(null);

        Assert.NotEmpty(toasts);
    }

    private MainViewModel CreateViewModel() => new(applicationData.CreateDirectory("app-data"));

    public void Dispose() => applicationData.Dispose();

    private static string? ReadFileHash(string path) => File.Exists(path)
        ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))
        : null;

    private class SpeedrunResponseHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            string json = request.RequestUri!.AbsolutePath switch
            {
                var path when path.EndsWith("/levels", StringComparison.Ordinal) => """{"data":[]}""",
                var path when path.EndsWith("/categories", StringComparison.Ordinal) => """
                {
                  "data": [
                    { "id": "category-any", "name": "Any%", "type": "per-game", "weblink": "https://www.speedrun.com/hollowknight" }
                  ]
                }
                """,
                var path when path.Contains("/leaderboards/", StringComparison.Ordinal) => """
                {
                  "data": {
                    "runs": [
                      {
                        "place": 1,
                        "run": {
                          "id": "leaderboard-run",
                          "weblink": "https://www.speedrun.com/hollowknight/runs/leaderboard-run",
                          "status": { "status": "verified", "verify-date": "2026-08-01T00:00:00Z" },
                          "times": { "primary": "PT32M", "primary_t": 1920 },
                          "players": [{ "rel": "user", "id": "leaderboard-player" }]
                        }
                      }
                    ],
                    "players": [{ "id": "leaderboard-player", "names": { "international": "Leaderboard Runner" } }]
                  }
                }
                """,
                _ => """
                {
                  "data": [
                    {
                      "id": "recent-run",
                      "weblink": "https://www.speedrun.com/hollowknight/runs/recent-run",
                      "status": { "status": "verified", "verify-date": "2026-08-01T01:00:00Z" },
                      "times": { "primary": "PT34M" },
                      "players": [{ "rel": "guest", "name": "Recent Runner" }]
                    }
                  ]
                }
                """
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class NewRecordSpeedrunResponseHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            string json = request.RequestUri!.AbsolutePath switch
            {
                var path when path.EndsWith("/categories", StringComparison.Ordinal) => """
                {
                  "data": [
                    { "id": "category-any", "name": "Any%", "type": "per-game" }
                  ]
                }
                """,
                var path when path.Contains("/leaderboards/", StringComparison.Ordinal) => """
                {
                  "data": {
                    "runs": [
                      {
                        "place": 1,
                        "run": {
                          "id": "new-record",
                          "weblink": "https://www.speedrun.com/hollowknight/runs/new-record",
                          "status": { "status": "verified", "verify-date": "2026-08-01T01:00:00Z" },
                          "times": { "primary": "PT31M", "primary_t": 1860 },
                          "players": [{ "rel": "user", "id": "p1" }]
                        }
                      }
                    ],
                    "players": [{ "id": "p1", "names": { "international": "Runner" } }]
                  }
                }
                """,
                _ => """
                {
                  "data": [
                    { "id": "level-1", "name": "Level 1" }
                  ]
                }
                """
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class CountingSpeedrunResponseHandler : SpeedrunResponseHandler
    {
        public int RequestCount { get; private set; }
        public bool BlockRequests { get; set; }
        public TaskCompletionSource Blocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestCount++;
            if (BlockRequests)
            {
                Blocked.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            return await base.SendAsync(request, cancellationToken);
        }
    }

    private sealed class ThrowingSpeedrunResponseHandler : HttpMessageHandler
    {
        private int attempts;

        public int Attempts => Volatile.Read(ref attempts);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/76rqmld8/categories", StringComparison.Ordinal))
                Interlocked.Increment(ref attempts);
            // A failure that SpeedrunComClient does not treat as recoverable, so the
            // load task faults and must be contained by the background refresh loop.
            return Task.FromException<HttpResponseMessage>(
                new ObjectDisposedException(nameof(HttpClient)));
        }
    }

    private sealed class FailingPackageHandler(bool canceled) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => Task.FromException<HttpResponseMessage>(
                canceled
                    ? new TaskCanceledException("network timed out")
                    : new HttpRequestException("network unavailable", null, HttpStatusCode.BadGateway));
    }

    private sealed class BlockingSpeedrunResponseHandler : HttpMessageHandler
    {
        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Canceled { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                Canceled.TrySetResult();
                throw;
            }
            throw new InvalidOperationException();
        }
    }

    private sealed class PartialSpeedrunResponseHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/categories", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "{\"data\":[{\"id\":\"category-any\",\"name\":\"Any%\"}]}",
                        Encoding.UTF8,
                        "application/json")
                });
            }

            if (request.RequestUri.AbsolutePath.Contains("/leaderboards/", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"data\":[{\"id\":\"recent-run\",\"status\":{\"status\":\"verified\"},\"times\":{\"primary\":\"PT34M\"},\"players\":[{\"rel\":\"guest\",\"name\":\"Recent Runner\"}]}]}",
                    Encoding.UTF8,
                    "application/json")
            });
        }
    }

    private sealed class WaitingQueueExecutor : IDownloadQueueExecutor
    {
        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool RequiresGameExit(DownloadQueueItem item) => false;

        public bool IsTransient(Exception exception) => false;

        public async Task TransferAsync(
            DownloadQueueGroup group,
            DownloadQueueItem item,
            IProgress<Crystalfly.Core.Packages.PackageTransferProgress> progress,
            SemaphoreSlim networkGate,
            CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }

        public Task InstallAsync(
            DownloadQueueGroup group,
            DownloadQueueItem item,
            CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class TestDirectory : IDisposable
    {
        private readonly string root = Path.Combine(
            Path.GetTempPath(),
            "Crystalfly.Tests",
            Guid.NewGuid().ToString("N"));

        public string CreateDirectory(params string[] parts)
        {
            var path = parts.Aggregate(root, Path.Combine);
            Directory.CreateDirectory(path);
            return path;
        }

        public void Dispose()
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
