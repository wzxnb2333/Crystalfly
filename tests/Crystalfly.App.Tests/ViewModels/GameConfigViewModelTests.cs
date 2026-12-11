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
