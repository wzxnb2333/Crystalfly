using Crystalfly.App.ViewModels;
using Crystalfly.Core.Configuration;
using Crystalfly.Core.Models;

namespace Crystalfly.App.Tests.ViewModels;

public sealed class GameConfigViewModelTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), $"crystalfly-tests-{Guid.NewGuid():N}");

    private string ConfigPath => Path.Combine(directory, "AppConfig.ini");

    [Theory]
    [InlineData(GameId.HollowKnight, 144)]
    [InlineData(GameId.Silksong, 120)]
    public async Task Display_settings_save_reload_reset_and_remain_per_instance(GameId game, int rate)
    {
        var path = Path.Combine(directory, "first", "local-low", "AppConfig.ini");
        var model = new GameConfigViewModel(path, game);
        await model.LoadAsync();
        Assert.False(model.UseDisplaySettings);
        Assert.False(model.IsDirty);
        model.UseDisplaySettings = true;
        model.DisplayWidth = 2560;
        model.DisplayHeight = 1440;
        model.WindowModeIndex = (int)GameWindowMode.Windowed;
        model.FrameRateModeIndex = (int)GameFrameRateMode.Limited;
        model.FrameRateLimit = rate;
        Assert.True(model.IsDirty);
        await model.SaveCommand.ExecuteAsync(null);
        Assert.False(model.IsDirty);
        var saved = await GameDisplaySettingsStore.LoadAsync(model.DisplaySettingsPath, game);
        Assert.True(saved.Enabled);
        Assert.Equal(2560, saved.Width);
        Assert.Equal(rate, saved.FrameRateLimit);
        var reload = new GameConfigViewModel(path, game);
        await reload.LoadAsync();
        Assert.Equal(1440, reload.DisplayHeight);
        Assert.Equal((int)GameWindowMode.Windowed, reload.WindowModeIndex);
        reload.DisplayWidth = 1280;
        await reload.ResetCommand.ExecuteAsync(null);
        Assert.Equal(2560, reload.DisplayWidth);
        var other = new GameConfigViewModel(Path.Combine(directory, "second", "local-low", "AppConfig.ini"), game);
        await other.LoadAsync();
        Assert.False(other.UseDisplaySettings);
    }

    [Fact]
    public async Task Load_missing_file_defaults_to_zero_sliders()
    {
        var viewModel = new GameConfigViewModel(ConfigPath);

        await viewModel.LoadAsync();

        Assert.Equal(0, viewModel.ReducedCameraShake);
        Assert.Equal(0, viewModel.ReducedControllerRumble);
        Assert.Empty(viewModel.Entries);
    }

    [Fact]
    public async Task Save_persists_changes_and_clears_dirty()
    {
        await WriteConfigAsync("""
            [Accessibility]
            ReducedCameraShake=0.2
            [Custom]
            Tweak=42
            """);
        var viewModel = new GameConfigViewModel(ConfigPath);
        await viewModel.LoadAsync();
        viewModel.ReducedCameraShake = 0.9;

        await viewModel.SaveCommand.ExecuteAsync(null);

        Assert.False(viewModel.IsDirty);
        var reloaded = await AppConfigService.LoadAsync(ConfigPath);
        Assert.Equal("0.9", reloaded.GetValue(AppConfigService.AccessibilitySection, AppConfigService.ReducedCameraShakeKey));
        Assert.Equal("42", reloaded.GetValue("Custom", "Tweak"));
    }

    [Fact]
    public async Task Add_and_remove_entry_round_trip_through_save()
    {
        await WriteConfigAsync("[Accessibility]\nReducedCameraShake=0.2");
        var viewModel = new GameConfigViewModel(ConfigPath);
        await viewModel.LoadAsync();

        viewModel.AddEntryCommand.Execute(null);
        var added = viewModel.Entries[^1];
        added.Section = "Video";
        added.Key = "Width";
        added.Value = "1920";
        await viewModel.SaveCommand.ExecuteAsync(null);

        var reloaded = await AppConfigService.LoadAsync(ConfigPath);
        Assert.Equal("1920", reloaded.GetValue("Video", "Width"));

        viewModel.RemoveEntryCommand.Execute(viewModel.Entries.Single(item => item.Key == "Width"));
        await viewModel.SaveCommand.ExecuteAsync(null);

        var afterRemove = await AppConfigService.LoadAsync(ConfigPath);
        Assert.Null(afterRemove.GetValue("Video", "Width"));
    }

    [Fact]
    public async Task Reset_discards_pending_changes()
    {
        await WriteConfigAsync("[Accessibility]\nReducedCameraShake=0.2");
        var viewModel = new GameConfigViewModel(ConfigPath);
        await viewModel.LoadAsync();
        viewModel.ReducedCameraShake = 0.9;
        Assert.True(viewModel.IsDirty);

        await viewModel.ResetCommand.ExecuteAsync(null);

        Assert.False(viewModel.IsDirty);
        Assert.Equal(0.2, viewModel.ReducedCameraShake);
    }

    [Fact]
    public async Task Display_only_edit_leaves_external_ini_and_history_byte_for_byte_untouched()
    {
        await WriteConfigAsync("; header\r\n[Custom]\r\nFog=0\r\nFog=1\r\n[Empty]\r\n");
        var model = new GameConfigViewModel(ConfigPath);
        await model.LoadAsync();
        await File.AppendAllTextAsync(ConfigPath, "\n[External]\nNewSetting=yes\n");
        var before = await File.ReadAllBytesAsync(ConfigPath);
        model.UseDisplaySettings = true;
        model.DisplayWidth = 2560;
        await model.SaveCommand.ExecuteAsync(null);
        Assert.False(model.IsDirty);
        Assert.Equal(before, await File.ReadAllBytesAsync(ConfigPath));
        Assert.False(File.Exists(ConfigPath + ".bak"));
        Assert.Equal(2560, (await GameDisplaySettingsStore.LoadAsync(model.DisplaySettingsPath, GameId.HollowKnight)).Width);
    }

    [Fact]
    public async Task Ini_only_edit_preserves_comments_duplicate_rows_and_empty_sections()
    {
        const string original = "; header\n[Custom]\nFog=0\n# second\nFog=1\n[Empty]\n";
        await WriteConfigAsync(original);
        var model = new GameConfigViewModel(ConfigPath);
        await model.LoadAsync();
        model.ReducedCameraShake = 0.75;
        await model.SaveCommand.ExecuteAsync(null);
        var ini = await AppConfigService.LoadAsync(ConfigPath);
        Assert.Equal("0", ini.GetValue("Custom", "Fog"));
        Assert.Equal(["0", "1"], ini.GetSection("Custom")!.KeyValues.Select(item => item.Value));
        Assert.NotNull(ini.GetSection("Empty"));
        Assert.Contains("; header", ini.ToString());
        Assert.Contains("# second", ini.ToString());
        Assert.Equal(original, await File.ReadAllTextAsync(ConfigPath + ".bak"));
        Assert.False(File.Exists(model.DisplaySettingsPath));

        model.Entries.Last(entry => entry.Key == "Fog").Value = "2";
        await model.SaveCommand.ExecuteAsync(null);
        Assert.False(model.IsDirty);
        ini = await AppConfigService.LoadAsync(ConfigPath);
        Assert.Equal(["0", "2"], ini.GetSection("Custom")!.KeyValues.Select(item => item.Value));
        Assert.Equal("0.75", ini.GetValue("Accessibility", "ReducedCameraShake"));
    }

    [Theory]
    [InlineData("ini")]
    [InlineData("display")]
    [InlineData("backup")]
    public async Task Changed_configuration_or_history_rejects_both_writes_and_preserves_edits(string changed)
    {
        await WriteConfigAsync("[Custom]\nFog=0\n");
        var model = new GameConfigViewModel(ConfigPath);
        var display = new GameDisplaySettings { Enabled = true };
        await GameDisplaySettingsStore.SaveAsync(model.DisplaySettingsPath, display, GameId.HollowKnight);
        await model.LoadAsync();
        model.ReducedCameraShake = 0.75;
        model.DisplayWidth = 2560;
        var location = changed switch
        {
            "ini" => ConfigPath,
            "display" => model.DisplaySettingsPath,
            _ => ConfigPath + ".bak"
        };
        await File.AppendAllTextAsync(location, " ");
        var before = await File.ReadAllBytesAsync(ConfigPath);
        var displayBefore = await File.ReadAllBytesAsync(model.DisplaySettingsPath);
        Exception? error = null;
        model.OperationErrorChanged += ex => error = ex;
        await model.SaveCommand.ExecuteAsync(null);
        Assert.IsType<GameConfigurationChangedException>(error);
        Assert.True(model.IsDirty);
        Assert.Equal(0.75, model.ReducedCameraShake);
        Assert.Equal(2560, model.DisplayWidth);
        Assert.Equal(before, await File.ReadAllBytesAsync(ConfigPath));
        Assert.Equal(displayBefore, await File.ReadAllBytesAsync(model.DisplaySettingsPath));
        Assert.False(File.Exists(model.DisplaySettingsPath + ".bak"));
    }

    [Fact]
    public async Task Blocked_second_domain_does_not_leave_partial_ini_and_can_retry()
    {
        const string original = "[Accessibility]\nReducedCameraShake=0.2";
        await WriteConfigAsync(original);
        var model = new GameConfigViewModel(ConfigPath);
        await model.LoadAsync();
        model.ReducedCameraShake = 0.75;
        model.UseDisplaySettings = true;
        Directory.CreateDirectory(model.DisplaySettingsPath);
        await model.SaveCommand.ExecuteAsync(null);
        Assert.True(model.IsDirty);
        Assert.Equal(original, await File.ReadAllTextAsync(ConfigPath));
        Assert.False(File.Exists(ConfigPath + ".bak"));
        Directory.Delete(model.DisplaySettingsPath);
        await model.SaveCommand.ExecuteAsync(null);
        Assert.False(model.IsDirty);
        Assert.Equal(original, await File.ReadAllTextAsync(ConfigPath + ".bak"));
        Assert.True(File.Exists(model.DisplaySettingsPath));
    }

    [Theory]
    [InlineData("{")]
    [InlineData("{\"enabled\":true,\"width\":0}")]
    public async Task Replacing_a_broken_display_primary_keeps_the_last_readable_backup(string broken)
    {
        var model = new GameConfigViewModel(ConfigPath);
        await GameDisplaySettingsStore.SaveAsync(model.DisplaySettingsPath + ".bak",
            new GameDisplaySettings { Enabled = true, Width = 1600 }, GameId.HollowKnight);
        var backup = await File.ReadAllBytesAsync(model.DisplaySettingsPath + ".bak");
        await File.WriteAllTextAsync(model.DisplaySettingsPath, broken);
        await model.LoadAsync();
        Assert.Equal(1600, model.DisplayWidth);
        model.DisplayWidth = 2560;
        await model.SaveCommand.ExecuteAsync(null);
        Assert.False(model.IsDirty);
        Assert.Equal(backup, await File.ReadAllBytesAsync(model.DisplaySettingsPath + ".bak"));
        Assert.Equal(1600, (await GameDisplaySettingsStore.LoadAsync(model.DisplaySettingsPath + ".bak", GameId.HollowKnight)).Width);
        Assert.Equal(2560, (await GameDisplaySettingsStore.LoadAsync(model.DisplaySettingsPath, GameId.HollowKnight)).Width);
        Assert.False(File.Exists(ConfigPath));
    }

    private async Task WriteConfigAsync(string content)
    {
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(ConfigPath, content);
    }

    public void Dispose()
    {
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
