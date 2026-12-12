using System.Buffers.Binary;
using System.Reflection;
using Avalonia;
using Avalonia.Headless.XUnit;
using Crystalfly.App.ViewModels;
using Crystalfly.Core.Catalog;
using Crystalfly.Core.Configuration;
using Crystalfly.Core.Models;

namespace Crystalfly.App.Tests.ViewModels;

public sealed class BackgroundAppearanceViewModelTests : IDisposable
{
    private readonly string root = Path.Combine(
        Path.GetTempPath(),
        $"crystalfly-background-vm-{Guid.NewGuid():N}");

    [AvaloniaTheory]
    [InlineData(UiTheme.HollowKnight, GameId.HollowKnight, true)]
    [InlineData(UiTheme.Silksong, GameId.Silksong, false)]
    public async Task Bundled_game_theme_survives_restart_and_yields_to_custom_background(
        UiTheme theme, GameId expectedGame, bool expectsMist)
    {
        var previous = Application.Current!.RequestedThemeVariant;
        var appData = Directory.CreateDirectory(Path.Combine(root, $"game-theme-{theme}")).FullName;
        await CrystalflySettingsStore.SaveAsync(Path.Combine(appData, "settings.json"),
            new CrystalflySettings { OfflineMode = true, GameDirectoryDiscoveryCompleted = true });
        try
        {
            await using (var model = CreateViewModel(appData))
            {
                await InitializeAsync(model);
                model.Settings.SelectedTheme = model.Settings.ThemeOptions.Single(option => option.Value == theme);
                await model.WaitForBackgroundAppearanceRefreshAsync();
                Assert.Equal(GameId.HollowKnight, model.SelectedGameId);
                var scene = model.Settings.ActiveGameMenu;
                Assert.NotNull(scene);
                Assert.Equal(expectedGame, scene.Game);
                Assert.NotNull(scene.Background);
                Assert.NotNull(scene.Foreground);
                Assert.NotNull(scene.Light);
                Assert.NotNull(scene.Particle);
                Assert.Equal(expectsMist, scene.Mist is not null);
                Assert.False(model.Settings.IsGameMenuUnavailable);
                Assert.True(model.Settings.HasWindowBackground);

                await model.SelectGameCommand.ExecuteAsync("Silksong");
                await model.SelectGameCommand.ExecuteAsync("HollowKnight");
                Assert.Equal(GameId.HollowKnight, model.SelectedGameId);
                Assert.Equal(theme, model.Settings.SelectedTheme?.Value);
                var recommended = model.Settings.AccentColor;
                model.SetAccentColor(AccentColorPalette.DefaultColor);
                Assert.True(model.Settings.HasCustomAccent);
                Assert.NotEqual(recommended, model.Settings.AccentColor);
                model.Settings.UseThemeAccentCommand.Execute(null);
                Assert.Equal(recommended, model.Settings.AccentColor);

                await model.SetBackgroundImageAsync(CreateBmp(Path.Combine(root, $"override-{theme}.bmp"), 3, 2));
                Assert.True(model.Settings.HasWindowBackground);
                Assert.False(model.Settings.IsGameMenuUnavailable);
                Assert.Null(model.Settings.ActiveGameMenu);
            }
            await using var restored = CreateViewModel(appData);
            await InitializeAsync(restored);
            Assert.Equal(theme, restored.Settings.SelectedTheme?.Value);
            Assert.NotNull(restored.Settings.ActiveBackgroundImage);
            await restored.RemoveBackgroundImageAsync();
            await restored.WaitForBackgroundAppearanceRefreshAsync();
            Assert.Equal(expectedGame, restored.Settings.ActiveGameMenu?.Game);
            Assert.False(restored.Settings.IsGameMenuUnavailable);
            Assert.True(restored.Settings.HasWindowBackground);

            restored.Settings.SelectedTheme = restored.Settings.ThemeOptions.Single(option => option.Value == UiTheme.Dark);
            Assert.Null(restored.Settings.ActiveGameMenu);
            Assert.False(restored.Settings.IsGameMenuUnavailable);
            Assert.False(restored.Settings.HasWindowBackground);
        }
        finally { Application.Current.RequestedThemeVariant = previous; }
    }

    [AvaloniaFact]
    public async Task Instance_override_wins_and_missing_override_falls_back_to_global()
    {
        var appData = Directory.CreateDirectory(Path.Combine(root, "app-data")).FullName;
        var versionRoot = Directory.CreateDirectory(Path.Combine(root, "versions")).FullName;
        var record = Instance("practice", versionRoot);
        var globalDirectory = Directory.CreateDirectory(Path.Combine(appData, "appearance")).FullName;
        CreateBmp(Path.Combine(globalDirectory, "global.bmp"), 2, 2);
        var instanceAppearance = Directory.CreateDirectory(Path.Combine(
            versionRoot,
            ".crystalfly",
            "instances",
            record.Id,
            "appearance")).FullName;
        CreateBmp(Path.Combine(instanceAppearance, "instance.bmp"), 3, 2);
        await InstanceAppearanceSettingsStore.SaveAsync(
            Path.Combine(instanceAppearance, "appearance.json"),
            new InstanceAppearanceSettings
            {
                BackgroundImage = new BackgroundImageSettings { FileName = "instance.bmp", OpacityPercent = 70 }
            });
        await CrystalflySettingsStore.SaveAsync(
            Path.Combine(appData, "settings.json"),
            new CrystalflySettings
            {
                OfflineMode = true,
                VersionRoot = versionRoot,
                CurrentInstanceId = record.Id,
                BackgroundImage = new BackgroundImageSettings { FileName = "global.bmp", OpacityPercent = 25 }
            });
        await using var viewModel = CreateViewModel(appData);
        SetInstanceDiscovery(viewModel, record);
        await InitializeAsync(viewModel);

        await viewModel.RefreshBackgroundAppearanceAsync();

        Assert.True(viewModel.HasInstanceBackgroundOverride);
        Assert.Equal(0.70, viewModel.ActiveBackgroundOpacity, 3);

        File.Delete(Path.Combine(instanceAppearance, "instance.bmp"));
        await viewModel.RefreshBackgroundAppearanceAsync();
        await viewModel.WaitForBackgroundAppearanceRefreshAsync();
        await viewModel.RefreshBackgroundAppearanceAsync();

        Assert.False(viewModel.HasInstanceBackgroundOverride);
        Assert.Equal(0.25, viewModel.ActiveBackgroundOpacity, 3);
    }

    [AvaloniaFact]
    public async Task Removing_instance_override_restores_global_background()
    {
        var appData = Directory.CreateDirectory(Path.Combine(root, "app-data")).FullName;
        var versionRoot = Directory.CreateDirectory(Path.Combine(root, "versions")).FullName;
        var record = Instance("practice", versionRoot);
        var globalDirectory = Directory.CreateDirectory(Path.Combine(appData, "appearance")).FullName;
        CreateBmp(Path.Combine(globalDirectory, "global.bmp"), 2, 2);
        await CrystalflySettingsStore.SaveAsync(
            Path.Combine(appData, "settings.json"),
            new CrystalflySettings
            {
                OfflineMode = true,
                VersionRoot = versionRoot,
                CurrentInstanceId = record.Id,
                BackgroundImage = new BackgroundImageSettings { FileName = "global.bmp", OpacityPercent = 20 }
            });
        await using var viewModel = CreateViewModel(appData);
        SetInstanceDiscovery(viewModel, record);
        await InitializeAsync(viewModel);
        viewModel.SelectedBackgroundScope = viewModel.BackgroundScopeOptions.Single(option =>
            option.Value == BackgroundEditScope.CurrentInstance);
        var source = CreateBmp(Path.Combine(root, "instance.bmp"), 3, 2);
        await viewModel.SetBackgroundImageAsync(source);
        Assert.Equal(0.35, viewModel.ActiveBackgroundOpacity, 3);

        await viewModel.RemoveBackgroundImageAsync();

        Assert.False(viewModel.HasInstanceBackgroundOverride);
        Assert.Equal(0.20, viewModel.ActiveBackgroundOpacity, 3);
    }

    [AvaloniaFact]
    public async Task Debounced_instance_opacity_save_stays_with_the_instance_that_was_edited()
    {
        var appData = Directory.CreateDirectory(Path.Combine(root, "app-data")).FullName;
        var versionRoot = Directory.CreateDirectory(Path.Combine(root, "versions")).FullName;
        var first = Instance("first", versionRoot);
        var second = Instance("second", versionRoot);
        await CreateInstanceBackgroundAsync(versionRoot, first.Id, "first.bmp", 30);
        await CreateInstanceBackgroundAsync(versionRoot, second.Id, "second.bmp", 80);
        await CrystalflySettingsStore.SaveAsync(
            Path.Combine(appData, "settings.json"),
            new CrystalflySettings
            {
                OfflineMode = true,
                VersionRoot = versionRoot,
                CurrentInstanceId = first.Id
            });
        await using var viewModel = CreateViewModel(appData);
        SetInstanceDiscovery(viewModel, first, second);
        await InitializeAsync(viewModel);
        viewModel.SelectedBackgroundScope = viewModel.BackgroundScopeOptions.Single(option =>
            option.Value == BackgroundEditScope.CurrentInstance);
        await viewModel.RefreshBackgroundAppearanceAsync();

        Assert.Equal(first.Id, viewModel.SelectedInstance?.Id);
        Assert.True(viewModel.CanChangeBackgroundOpacity);
        Assert.Equal(30, viewModel.BackgroundOpacityPercent);
        viewModel.BackgroundOpacityPercent = 55;
        viewModel.SelectedInstance = viewModel.Instances.Instances.Single(instance => instance.Id == second.Id);

        // The opacity save is debounced; poll instead of assuming the runner
        // finishes the 300 ms debounce within a fixed delay.
        InstanceAppearanceSettings firstSettings = new();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            firstSettings = await InstanceAppearanceSettingsStore.LoadAsync(
                InstanceAppearancePath(versionRoot, first.Id));
            if (firstSettings.BackgroundImage?.OpacityPercent == 55)
            {
                break;
            }
            await Task.Delay(50);
        }
        var secondSettings = await InstanceAppearanceSettingsStore.LoadAsync(InstanceAppearancePath(versionRoot, second.Id));
        Assert.Equal(55, firstSettings.BackgroundImage?.OpacityPercent);
        Assert.Equal(80, secondSettings.BackgroundImage?.OpacityPercent);
    }

    [AvaloniaFact]
    public async Task Debounced_opacity_survives_switch_to_a_game_without_a_library_and_shutdown()
    {
        var appData = Directory.CreateDirectory(Path.Combine(root, "app-data")).FullName;
        var versionRoot = Directory.CreateDirectory(Path.Combine(root, "versions")).FullName;
        var first = Instance("first", versionRoot);
        await CreateInstanceBackgroundAsync(versionRoot, first.Id, "first.bmp", 30);
        await CrystalflySettingsStore.SaveAsync(Path.Combine(appData, "settings.json"), new CrystalflySettings
        {
            OfflineMode = true, GameDirectoryDiscoveryCompleted = true,
            VersionRoot = versionRoot, CurrentInstanceId = first.Id
        });
        await using var model = CreateViewModel(appData);
        SetInstanceDiscovery(model, first);
        await InitializeAsync(model);
        model.SelectedBackgroundScope = model.BackgroundScopeOptions.Single(option =>
            option.Value == BackgroundEditScope.CurrentInstance);
        await model.RefreshBackgroundAppearanceAsync();
        Assert.Equal(30, model.BackgroundOpacityPercent);
        model.BackgroundOpacityPercent = 55;
        await model.SelectGameCommand.ExecuteAsync("Silksong");
        Assert.Equal(GameId.Silksong, model.SelectedGameId);
        Assert.True(string.IsNullOrEmpty(model.VersionRoot));
        await model.DisposeAsync();
        var saved = await InstanceAppearanceSettingsStore.LoadAsync(InstanceAppearancePath(versionRoot, first.Id));
        Assert.Equal(55, saved.BackgroundImage?.OpacityPercent);
    }

    [AvaloniaFact]
    public async Task Instance_and_global_sliders_do_not_cancel_each_other_or_restore_deleted_images()
    {
        var appData = Directory.CreateDirectory(Path.Combine(root, "app-data")).FullName;
        var versionRoot = Directory.CreateDirectory(Path.Combine(root, "versions")).FullName;
        var first = Instance("first", versionRoot);
        await CreateInstanceBackgroundAsync(versionRoot, first.Id, "first.bmp", 30);
        CreateBmp(Path.Combine(appData, "appearance", "global.bmp"), 2, 2);
        var settingsPath = Path.Combine(appData, "settings.json");
        await CrystalflySettingsStore.SaveAsync(settingsPath, new CrystalflySettings
        {
            OfflineMode = true, VersionRoot = versionRoot, CurrentInstanceId = first.Id,
            BackgroundImage = new BackgroundImageSettings { FileName = "global.bmp", OpacityPercent = 20 }
        });
        await using var model = CreateViewModel(appData);
        SetInstanceDiscovery(model, first);
        await InitializeAsync(model);
        model.SelectedBackgroundScope = model.BackgroundScopeOptions.Single(option =>
            option.Value == BackgroundEditScope.CurrentInstance);
        await model.RefreshBackgroundAppearanceAsync();
        model.BackgroundOpacityPercent = 65;
        model.SelectedBackgroundScope = model.BackgroundScopeOptions.Single(option =>
            option.Value == BackgroundEditScope.Global);
        await model.RefreshBackgroundAppearanceAsync();
        model.BackgroundOpacityPercent = 47;
        await model.SetBackgroundImageAsync(Path.Combine(root, "unsupported.txt"));
        Assert.Equal(47, (await CrystalflySettingsStore.LoadAsync(settingsPath)).BackgroundImage?.OpacityPercent);
        model.BackgroundOpacityPercent = 51;
        await model.RemoveBackgroundImageAsync();
        await model.DisposeAsync();
        var saved = await InstanceAppearanceSettingsStore.LoadAsync(InstanceAppearancePath(versionRoot, first.Id));
        Assert.Equal(65, saved.BackgroundImage?.OpacityPercent);
        Assert.Null((await CrystalflySettingsStore.LoadAsync(settingsPath)).BackgroundImage);
    }

    [AvaloniaFact]
    public async Task Global_opacity_save_failure_restores_last_persisted_value()
    {
        var appData = Directory.CreateDirectory(Path.Combine(root, "app-data-failure")).FullName;
        var appearance = Directory.CreateDirectory(Path.Combine(appData, "appearance")).FullName;
        CreateBmp(Path.Combine(appearance, "global.bmp"), 2, 2);
        var settingsPath = Path.Combine(appData, "settings.json");
        await CrystalflySettingsStore.SaveAsync(
            settingsPath,
            new CrystalflySettings
            {
                OfflineMode = true,
                BackgroundImage = new BackgroundImageSettings { FileName = "global.bmp", OpacityPercent = 30 }
            });
        await using var viewModel = CreateViewModel(appData);
        await InitializeAsync(viewModel);
        await using var locked = new FileStream(settingsPath, FileMode.Open, FileAccess.Read, FileShare.None);

        viewModel.BackgroundOpacityPercent = 61;
        await viewModel.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(30, viewModel.BackgroundOpacityPercent);
        Assert.Equal(0.30, viewModel.ActiveBackgroundOpacity, 3);
        Assert.False(string.IsNullOrWhiteSpace(viewModel.ErrorMessage));
    }

    [AvaloniaFact]
    public async Task Global_opacity_survives_restart()
    {
        var appData = Directory.CreateDirectory(Path.Combine(root, "app-data-restart")).FullName;
        var appearance = Directory.CreateDirectory(Path.Combine(appData, "appearance")).FullName;
        CreateBmp(Path.Combine(appearance, "global.bmp"), 2, 2);
        await CrystalflySettingsStore.SaveAsync(
            Path.Combine(appData, "settings.json"),
            new CrystalflySettings
            {
                OfflineMode = true,
                BackgroundImage = new BackgroundImageSettings { FileName = "global.bmp", OpacityPercent = 30 }
            });
        await using (var first = CreateViewModel(appData))
        {
            await InitializeAsync(first);
            first.BackgroundOpacityPercent = 63;
            await Task.Delay(700);
        }

        await using var second = CreateViewModel(appData);
        await InitializeAsync(second);

        Assert.Equal(63, second.BackgroundOpacityPercent);
        Assert.Equal(0.63, second.ActiveBackgroundOpacity, 3);
    }

    [AvaloniaFact]
    public async Task Dispose_releases_loaded_background_file()
    {
        var appData = Directory.CreateDirectory(Path.Combine(root, "app-data-dispose")).FullName;
        var appearance = Directory.CreateDirectory(Path.Combine(appData, "appearance")).FullName;
        var imagePath = CreateBmp(Path.Combine(appearance, "global.bmp"), 2, 2);
        await CrystalflySettingsStore.SaveAsync(
            Path.Combine(appData, "settings.json"),
            new CrystalflySettings
            {
                OfflineMode = true,
                BackgroundImage = new BackgroundImageSettings { FileName = "global.bmp", OpacityPercent = 35 }
            });
        var viewModel = CreateViewModel(appData);
        await InitializeAsync(viewModel);

        await viewModel.DisposeAsync();
        File.Delete(imagePath);

        Assert.False(File.Exists(imagePath));
    }

    private static async Task InitializeAsync(MainViewModel viewModel)
    {
        await viewModel.InitializeAsync();
        // Complete startup refreshes before editing a specific instance's appearance.
        var field = typeof(MainViewModel).GetField("catalogRefreshTask", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await ((Task)field.GetValue(viewModel)!).WaitAsync(TimeSpan.FromSeconds(10));
        await viewModel.WaitForBackgroundAppearanceRefreshAsync();
    }

    private static MainViewModel CreateViewModel(string appData)
    {
        var viewModel = new MainViewModel(appData);
        SetPrivateField(
            viewModel,
            "catalogLoader",
            new Func<CancellationToken, Task<GameCatalog>>(_ => Task.FromResult(new GameCatalog())));
        SetPrivateField(viewModel, "steamReconnect", new Func<Task>(() => Task.CompletedTask));
        return viewModel;
    }

    private static void SetInstanceDiscovery(MainViewModel viewModel, params InstanceRecord[] records) => SetPrivateField(
        viewModel,
        "instanceDiscovery",
        new Func<string, GameCatalog, CancellationToken, Task<IReadOnlyList<InstanceRecord>>>(
            (_, _, _) => Task.FromResult<IReadOnlyList<InstanceRecord>>(records)));

    private async Task CreateInstanceBackgroundAsync(
        string versionRoot,
        string instanceId,
        string fileName,
        int opacity)
    {
        var directory = Directory.CreateDirectory(Path.Combine(
            versionRoot,
            ".crystalfly",
            "instances",
            instanceId,
            "appearance")).FullName;
        CreateBmp(Path.Combine(directory, fileName), 2, 2);
        await InstanceAppearanceSettingsStore.SaveAsync(
            Path.Combine(directory, "appearance.json"),
            new InstanceAppearanceSettings
            {
                BackgroundImage = new BackgroundImageSettings
                {
                    FileName = fileName,
                    OpacityPercent = opacity
                }
            });
    }

    private static string InstanceAppearancePath(string versionRoot, string instanceId) => Path.Combine(
        versionRoot,
        ".crystalfly",
        "instances",
        instanceId,
        "appearance",
        "appearance.json");

    private static InstanceRecord Instance(string id, string versionRoot) => new()
    {
        Id = id,
        Name = "Practice",
        RootPath = Directory.CreateDirectory(Path.Combine(versionRoot, id)).FullName,
        BuildId = "1.5.78.11833",
        CreatedAt = DateTimeOffset.UtcNow
    };

    private static void SetPrivateField<T>(MainViewModel viewModel, string name, T value)
    {
        var field = typeof(MainViewModel).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        field.SetValue(viewModel, value);
    }

    private static string CreateBmp(string path, int width, int height)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var rowSize = (width * 3 + 3) & ~3;
        var bytes = new byte[54 + rowSize * height];
        bytes[0] = (byte)'B';
        bytes[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(2), bytes.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(10), 54);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(14), 40);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(18), width);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(22), height);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(26), 1);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(28), 24);
        File.WriteAllBytes(path, bytes);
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
