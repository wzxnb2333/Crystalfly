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
            UiInteraction.Capture(window, $"display-{game}-{language}");

            var save = window.FindControl<Button>("ConfigSaveButton")!;
            save.BringIntoView();
            UiInteraction.Layout(window);
            UiInteraction.Click(window, save);
            await UiInteraction.UntilAsync(() => !editor.IsDirty);
            var persisted = await GameDisplaySettingsStore.LoadAsync(editor.DisplaySettingsPath, game);
            Assert.True(persisted.Enabled);
            Assert.Equal(1921, persisted.Width);
            Assert.Equal(GameWindowMode.Fullscreen, persisted.WindowMode);
            Assert.Equal(GameFrameRateMode.Limited, persisted.FrameRateMode);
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
