using System.Reflection;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Crystalfly.App.ViewModels;
using Crystalfly.App.Views;
using Crystalfly.Core.Configuration;
using Crystalfly.Core.Models;
using Crystalfly.Core.Runtime;

namespace Crystalfly.App.Tests.Ui;

public sealed class GameDisplaySettingsUiTests
{
    [AvaloniaTheory]
    [InlineData(GameId.HollowKnight, UiLanguage.SimplifiedChinese)]
    [InlineData(GameId.Silksong, UiLanguage.English)]
    public async Task Display_controls_receive_input_and_save_per_instance(GameId game, UiLanguage language)
    {
        var root = Path.Combine(Path.GetTempPath(), "Crystalfly.DisplayUi", Guid.NewGuid().ToString("N"));
        MainWindow? window = null;
        MainViewModel? model = null;
        try
        {
            await CrystalflySettingsStore.SaveAsync(Path.Combine(root, "settings.json"), new()
            {
                OfflineMode = true, CheckForUpdates = false, ErrorReportingEnabled = false,
                OnboardingCompleted = true, MotionPreference = UiMotionPreference.Off, Language = language
            });
            model = new MainViewModel(root, sharedLocalLowPathOverride: Path.Combine(root, "saves"));
            await model.InitializeAsync();
            if (game == GameId.Silksong)
            {
                await model.SelectGameCommand.ExecuteAsync(game.ToString());
                await model.WaitForGameInstanceRefreshAsync();
            }
            var versionRoot = Path.Combine(root, "versions");
            var instanceRoot = Path.Combine(versionRoot, "fixture");
            Directory.CreateDirectory(instanceRoot);
            model.VersionRoot = versionRoot;
            model.SelectedInstance = new InstanceItemViewModel(new()
            {
                Id = "display-fixture", GameId = game, Name = "Display fixture", RootPath = instanceRoot,
                BuildId = "unknown", CreatedAt = DateTimeOffset.UtcNow
            }, "test", "Vanilla", 0);
            model.CurrentPage = "Manage";
            model.CurrentManageTab = "Config";
            window = new MainWindow { Width = 1100, Height = 900 };
            window.Show();
            window.DataContext = model;
            await UiInteraction.UntilAsync(() => model.GameConfig?.IsLoaded == true);
            var editor = model.GameConfig!;
            UiInteraction.Layout(window);

            var toggle = window.FindControl<CheckBox>("UseDisplaySettingsToggle")!;
            UiInteraction.Capture(window, $"display-before-{game}");
            Assert.True(toggle.IsEffectivelyVisible);
            Assert.False(editor.UseDisplaySettings);
            UiInteraction.Click(window, toggle);
            Assert.True(editor.UseDisplaySettings);

            var mode = window.FindControl<ComboBox>("WindowModeSelector")!;
            UiInteraction.Click(window, mode);
            UiInteraction.Key(window, Key.Down, PhysicalKey.ArrowDown);
            UiInteraction.Key(window, Key.Enter, PhysicalKey.Enter);
            Assert.Equal(1, editor.WindowModeIndex);
            Assert.True(mode.IsFocused || mode.IsKeyboardFocusWithin);

            var frameMode = window.FindControl<ComboBox>("FrameRateModeSelector")!;
            UiInteraction.Click(window, frameMode);
            UiInteraction.Key(window, Key.Up, PhysicalKey.ArrowUp);
            UiInteraction.Key(window, Key.Up, PhysicalKey.ArrowUp);
            UiInteraction.Key(window, Key.Enter, PhysicalKey.Enter);
            Assert.Equal(0, editor.FrameRateModeIndex);
            Assert.True(window.FindControl<NumericUpDown>("FrameRateLimitInput")!.IsEffectivelyVisible == (game == GameId.HollowKnight));
            Assert.True(window.FindControl<ComboBox>("SilksongFrameRateSelector")!.IsEffectivelyVisible == (game == GameId.Silksong));

            var width = window.FindControl<NumericUpDown>("DisplayWidthInput")!;
            UiInteraction.Click(window, width);
            UiInteraction.Key(window, Key.Up, PhysicalKey.ArrowUp);
            Assert.Equal(1921, editor.DisplayWidth);
            var shake = window.FindControl<Slider>("CameraShakeSlider")!;
            shake.BringIntoView();
            UiInteraction.Layout(window);
            UiInteraction.Click(window, shake);
            UiInteraction.Key(window, Key.End, PhysicalKey.End);
            Assert.Equal(1, editor.ReducedCameraShake);
            UiInteraction.Key(window, Key.Home, PhysicalKey.Home);
            Assert.Equal(0, editor.ReducedCameraShake);
            UiInteraction.Key(window, Key.Right, PhysicalKey.ArrowRight);
            Assert.True(shake.IsFocused || shake.IsKeyboardFocusWithin);
            var shakeValue = editor.ReducedCameraShake;
            Assert.InRange(shakeValue, 0.001, 0.99);
            var rumble = window.FindControl<Slider>("ControllerRumbleSlider")!;
            rumble.BringIntoView();
            UiInteraction.Layout(window);
            UiInteraction.Click(window, rumble);
            Assert.True(rumble.IsFocused || rumble.IsKeyboardFocusWithin);
            UiInteraction.Key(window, Key.Home, PhysicalKey.Home);
            Assert.Equal(0, editor.ReducedControllerRumble);
            UiInteraction.Key(window, Key.End, PhysicalKey.End);
            Assert.Equal(1, editor.ReducedControllerRumble);
            UiInteraction.Capture(window, $"display-{game}-{language}");

            // A new instance may have no advanced entries, so give the editor a real scroll range.
            for (var i = 0; i < 4; i++)
            {
                editor.AddEntryCommand.Execute(null);
                editor.Entries[^1].Key = $"DisplayTest{i}";
            }
            window.Width = window.MinWidth;
            window.Height = window.MinHeight;
            UiInteraction.Layout(window);
            var save = window.FindControl<Button>("ConfigSaveButton")!;
            var reset = window.FindControl<Button>("ConfigResetButton")!;
            var header = UiInteraction.Bounds(save, window);
            Assert.Equal(header.Center.Y, UiInteraction.Bounds(reset, window).Center.Y);
            Assert.True(header.Bottom < UiInteraction.Bounds(toggle, window).Top);
            var editorScroll = window.FindControl<ScrollViewer>("ConfigEditorScroll")!;
            editorScroll.ScrollToEnd();
            UiInteraction.Layout(window);
            Assert.True(editorScroll.Offset.Y > 0);
            Assert.Equal(header, UiInteraction.Bounds(save, window));
            UiInteraction.Click(window, save);
            await UiInteraction.UntilAsync(() => !editor.IsDirty);
            var persisted = await GameDisplaySettingsStore.LoadAsync(editor.DisplaySettingsPath, game);
            Assert.True(persisted.Enabled);
            Assert.Equal(1921, persisted.Width);
            Assert.Equal(GameWindowMode.Fullscreen, persisted.WindowMode);
            Assert.Equal(GameFrameRateMode.Limited, persisted.FrameRateMode);
            var ini = await AppConfigService.LoadAsync(editor.ConfigPath);
            Assert.Equal(shakeValue, AppConfigService.GetDouble(ini, "Accessibility",
                game == GameId.HollowKnight ? "CameraShakeMultiplier" : "ReducedCameraShake", -1), 3);
            Assert.Equal(1, AppConfigService.GetDouble(ini, "Accessibility",
                game == GameId.HollowKnight ? "ControllerRumbleMultiplier" : "ReducedControllerRumble", -1));
            Assert.Equal(game == GameId.HollowKnight
                ? Path.Combine(instanceRoot, "hollow_knight_Data", "Config.ini")
                : Path.Combine(versionRoot, ".crystalfly", "games", "silksong", "instances", "display-fixture", "local-low", "AppConfig.ini"),
                editor.ConfigPath);
        }
        finally
        {
            if (window is not null)
            {
                typeof(MainWindow).GetField("closeAfterDispose", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, true);
                window.Close();
            }
            if (model is not null) await model.DisposeAsync();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
}
