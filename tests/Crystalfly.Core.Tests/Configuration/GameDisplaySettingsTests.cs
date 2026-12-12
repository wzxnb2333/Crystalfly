using System.Diagnostics;
using Crystalfly.Core.Configuration;
using Crystalfly.Core.Instances;
using Crystalfly.Core.Models;
using Crystalfly.Core.Runtime;
using Microsoft.Win32;

namespace Crystalfly.Core.Tests.Configuration;

public sealed class GameDisplaySettingsTests
{
    [Theory]
    [InlineData(GameWindowMode.Borderless, "1", "borderless", 2, 1)]
    [InlineData(GameWindowMode.Fullscreen, "1", "exclusive", 1, 0)]
    [InlineData(GameWindowMode.Windowed, "0", null, 0, 3)]
    public void Window_modes_map_to_matching_Unity_arguments_and_preferences(
        GameWindowMode mode, string fullscreen, string? windowMode, int gameMode, int unityMode)
    {
        var settings = new GameDisplaySettings { Enabled = true, Width = 2560, Height = 1440, WindowMode = mode };
        var start = new ProcessStartInfo("fixture.exe");
        settings.AddLaunchArguments(start, GameId.Silksong);
        var expected = new List<string> { "-screen-width", "2560", "-screen-height", "1440", "-screen-fullscreen", fullscreen };
        if (windowMode is not null) expected.AddRange(["-window-mode", windowMode]);
        Assert.Equal(expected, start.ArgumentList);
        if (!OperatingSystem.IsWindows()) return;
        var values = WindowsGameDisplayPreferences.GetValues(settings, GameId.Silksong);
        Assert.Equal(gameMode, values["VidFullscreen"]);
        Assert.Equal(unityMode, values["Screenmanager Fullscreen mode"]);
        Assert.Equal(2560, values["Screenmanager Resolution Width"]);
    }

    [Theory]
    [InlineData(GameFrameRateMode.Limited, 0, 144, 1)]
    [InlineData(GameFrameRateMode.Unlimited, 0, -1, 0)]
    [InlineData(GameFrameRateMode.VSync, 1, -1, 0)]
    public void Frame_rate_modes_set_both_sync_and_cap(GameFrameRateMode mode, int sync, int target, int cap)
    {
        if (!OperatingSystem.IsWindows()) return;
        var values = WindowsGameDisplayPreferences.GetValues(new()
        {
            Enabled = true, FrameRateMode = mode, FrameRateLimit = 144
        }, GameId.HollowKnight);
        Assert.Equal(sync, values["VidVSync"]);
        Assert.Equal(target, values["VidTFR"]);
        Assert.Equal(cap, values["VidFC"]);
    }

    [Fact]
    public void Unsupported_limits_are_rejected_before_writes()
    {
        var settings = new GameDisplaySettings { Enabled = true, FrameRateMode = GameFrameRateMode.Limited, FrameRateLimit = 144 };
        settings.Validate(GameId.HollowKnight);
        Assert.Throws<InvalidDataException>(() => settings.Validate(GameId.Silksong));
        foreach (var rate in new[] { 30, 60, 120 }) (settings with { FrameRateLimit = rate }).Validate(GameId.Silksong);
        Assert.Throws<InvalidDataException>(() => (settings with { Width = 0 }).Validate(GameId.HollowKnight));
    }

    [Theory]
    [InlineData(GameId.HollowKnight, 144)]
    [InlineData(GameId.Silksong, 120)]
    public async Task Choose_the_first_profile_valid_for_the_selected_game_without_rewriting_it(GameId game, int expectedRate)
    {
        var root = Directory.CreateTempSubdirectory("Crystalfly-display-").FullName;
        try
        {
            var path = GameDisplaySettingsStore.GetPath(root);
            var primary = new GameDisplaySettings { Enabled = true, FrameRateMode = GameFrameRateMode.Limited, FrameRateLimit = 144 };
            await GameDisplaySettingsStore.SaveAsync(path, primary with { FrameRateLimit = 120 }, game);
            await GameDisplaySettingsStore.SaveAsync(path, primary, GameId.HollowKnight);
            var before = await File.ReadAllBytesAsync(path);
            var backup = await File.ReadAllBytesAsync(path + ".bak");
            var launch = await GameDisplaySettingsStore.LoadAsync(path, game);
            var editor = await GameConfigurationEdit.LoadAsync(Path.Combine(root, "local-low", AppConfigService.FileName), path, game);
            Assert.Equal(expectedRate, launch.FrameRateLimit);
            Assert.Equal(launch, editor.Display);
            Assert.Equal(before, await File.ReadAllBytesAsync(path));
            Assert.Equal(backup, await File.ReadAllBytesAsync(path + ".bak"));
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Invalid_display_without_a_usable_backup_still_fails_in_both_paths(bool hasInvalidBackup)
    {
        var root = Directory.CreateTempSubdirectory("Crystalfly-display-").FullName;
        try
        {
            var path = GameDisplaySettingsStore.GetPath(root);
            const string invalid = "{\"enabled\":true,\"width\":0}";
            await File.WriteAllTextAsync(path, invalid);
            if (hasInvalidBackup) await File.WriteAllTextAsync(path + ".bak", invalid);
            await File.WriteAllTextAsync(path + ".bak.bak", "{}");
            await Assert.ThrowsAsync<InvalidDataException>(() => GameDisplaySettingsStore.LoadAsync(path, GameId.HollowKnight));
            await Assert.ThrowsAsync<InvalidDataException>(() => GameConfigurationEdit.LoadAsync(
                Path.Combine(root, "local-low", AppConfigService.FileName), path, GameId.HollowKnight));
            Assert.Equal(invalid, await File.ReadAllTextAsync(path));
            Assert.Equal(hasInvalidBackup, File.Exists(path + ".bak"));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Hollow_knight_config_and_display_commit_together_only_for_their_own_instance()
    {
        var root = Directory.CreateTempSubdirectory("Crystalfly-HK-config-").FullName;
        try
        {
            var gameRoot = Path.Combine(root, "Game");
            var data = Directory.CreateDirectory(Path.Combine(gameRoot, GameDefinition.HollowKnight.DataDirectoryName));
            var ini = Path.Combine(data.FullName, "Config.ini");
            var record = new InstanceRecord { Id = "test", Name = "Game", RootPath = gameRoot, BuildId = "unknown" };
            await InstanceSidecar.SaveAsync(record);
            var state = Path.GetDirectoryName(InstanceSidecar.GetMetadataPath(gameRoot, record.Id))!;
            var display = GameDisplaySettingsStore.GetPath(state);
            await File.WriteAllTextAsync(ini, "[Custom]\nSource=old");
            var edit = await GameConfigurationEdit.LoadAsync(ini, display, record.GameId);
            edit.Document.SetValue("Custom", "Source", "editor");
            await edit.SaveAsync(edit.Document, new GameDisplaySettings { Enabled = true, Width = 2560 });
            Assert.Equal("editor", (await AppConfigService.LoadAsync(ini)).GetValue("Custom", "Source"));
            Assert.Equal("[Custom]\nSource=old", await File.ReadAllTextAsync(ini + ".bak"));
            Assert.Equal(2560, (await GameConfigurationEdit.LoadDisplayForLaunchAsync(state, record.GameId)).Width);
            Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(state, ".configuration-transactions")));

            var other = GameDisplaySettingsStore.GetPath(Path.Combine(root, ".crystalfly", "instances", "another"));
            await Assert.ThrowsAsync<InvalidDataException>(() => GameConfigurationEdit.LoadAsync(ini, other, record.GameId));
            await Assert.ThrowsAsync<InvalidDataException>(() => GameConfigurationEdit.LoadAsync(ini, display, GameId.Silksong));
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                GameConfigurationEdit.LoadAsync(Path.Combine(gameRoot, "other.ini"), display, record.GameId));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void Disabled_settings_preserve_existing_launch_arguments()
    {
        var start = new ProcessStartInfo("fixture.exe");
        start.ArgumentList.Add("-existing");
        new GameDisplaySettings().AddLaunchArguments(start, GameId.HollowKnight);
        Assert.Equal(["-existing"], start.ArgumentList);
    }

    [Fact]
    public async Task Hollow_Knight_frame_cap_updates_the_game_config_and_preserves_other_fields()
    {
        var root = Path.Combine(Path.GetTempPath(), "Crystalfly.DisplayConfig", Guid.NewGuid().ToString("N"));
        try
        {
            var game = Path.Combine(root, "hollow_knight_Data");
            Directory.CreateDirectory(game);
            var path = Path.Combine(game, "Config.ini");
            await File.WriteAllTextAsync(path, "; keep comment\n[VideoSettings]\nFrameRateCap=400\n[Custom]\nValue=keep\n");
            var settings = new GameDisplaySettings
            {
                Enabled = true, FrameRateMode = GameFrameRateMode.Limited, FrameRateLimit = 144
            };
            await GameDisplaySettingsStore.PrepareGameConfigAsync(settings, root, Path.Combine(root, "saves"), GameId.HollowKnight);
            var ini = await AppConfigService.LoadAsync(path);
            Assert.Equal("144", ini.GetValue("VideoSettings", "FrameRateCap"));
            Assert.Equal("keep", ini.GetValue("Custom", "Value"));
            Assert.Contains("keep comment", await File.ReadAllTextAsync(path));
            var previous = await File.ReadAllTextAsync(path);
            await GameDisplaySettingsStore.PrepareGameConfigAsync(settings with { Enabled = false }, root, root, GameId.HollowKnight);
            await GameDisplaySettingsStore.PrepareGameConfigAsync(settings with { FrameRateMode = GameFrameRateMode.Unlimited }, root, root, GameId.HollowKnight);
            Assert.Equal(previous, await File.ReadAllTextAsync(path));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public void Writes_use_verified_PlayerPrefs_hashes_and_preserve_unrelated_preferences()
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.Equal("VidTFR_h3151569246", WindowsGameDisplayPreferences.GetValueName("VidTFR"));
        Assert.Equal("VidVSync_h382800143", WindowsGameDisplayPreferences.GetValueName("VidVSync"));
        Assert.Equal("VidFullscreen_h2180918881", WindowsGameDisplayPreferences.GetValueName("VidFullscreen"));
        Assert.Equal("Screenmanager Resolution Width_h182942802", WindowsGameDisplayPreferences.GetValueName("Screenmanager Resolution Width"));
        var path = @"Software\Crystalfly.Tests\Display-" + Guid.NewGuid().ToString("N");
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(path);
            key.SetValue("Unrelated", "keep");
            WindowsGameDisplayPreferences.ApplyToKey(key, new() { Enabled = true }, GameId.HollowKnight);
            Assert.Equal(1, key.GetValue("VidVSync_h382800143"));
            Assert.Equal("keep", key.GetValue("Unrelated"));
            WindowsGameDisplayPreferences.ApplyToKey(key, new()
            {
                Enabled = true, FrameRateMode = GameFrameRateMode.Limited, FrameRateLimit = 120
            }, GameId.Silksong);
            Assert.Equal(0, key.GetValue("VidVSync_h382800143"));
            Assert.Equal(120, key.GetValue("VidTFR_h3151569246"));
            WindowsGameDisplayPreferences.ApplyToKey(key, new(), GameId.Silksong);
            Assert.Equal(120, key.GetValue("VidTFR_h3151569246"));
            Assert.Equal("keep", key.GetValue("Unrelated"));
        }
        finally { Registry.CurrentUser.DeleteSubKeyTree(path, throwOnMissingSubKey: false); }
    }
}
