using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Crystalfly.App.ViewModels;
using Crystalfly.App.Views;
using Crystalfly.App.Views.Controls;
using Crystalfly.Core.Configuration;
using Crystalfly.Core.Models;
using Ursa.Controls;

namespace Crystalfly.App.Tests.Ui;

public sealed partial class DocumentationScreenshotTests
{
    [AvaloniaFact]
    public async Task Amethyst_displays_its_bundled_artwork_until_a_custom_background_is_selected()
    {
        await using var fixture = CreateFixtureWithSystemAnimations();
        await fixture.PrepareAsync(ScreenshotState.Launch);
        var window = fixture.Window;
        var model = fixture.ViewModel;
        window.Width = 1280;
        window.Height = 720;
        window.Show();
        window.DataContext = model;
        model.Settings.SelectedTheme = model.Settings.ThemeOptions.Single(option => option.Value == UiTheme.Amethyst);
        await model.WaitForBackgroundAppearanceRefreshAsync();
        UiInteraction.Layout(window);

        var workspace = window.FindControl<Grid>("WorkspaceLayout")!;
        var artwork = Assert.IsType<ImageBrush>(workspace.Background);
        var cave = Assert.IsType<Bitmap>(artwork.Source);
        var backdrop = window.FindControl<GameMenuBackdrop>("MenuBackdrop")!;
        var sunlight = Assert.IsType<Bitmap>(backdrop.AmethystSunlight);
        Assert.Equal(cave.PixelSize, sunlight.PixelSize);
        Assert.True(backdrop.IsPlaybackRunning);
        var moving = BackdropDigest(backdrop);
        await Task.Delay(160);
        Assert.NotEqual(moving, BackdropDigest(backdrop));
        Assert.False(model.Settings.IsGameMenuUnavailable);
        Assert.Contains("background-active", window.Classes);
        if (Environment.GetEnvironmentVariable("CRYSTALFLY_UI_SCAN_DIR") is { Length: > 0 } output)
        {
            Directory.CreateDirectory(output);
            UiInteraction.Capture(window, "Amethyst");
        }

        var toggle = window.FindControl<ToggleButton>("LaunchCommunityToggle")!;
        UiInteraction.Click(window, toggle);
        window.MouseMove(new Point(1, 1));
        UiInteraction.Layout(window);
        Assert.True(toggle.IsChecked);
        var link = window.GetVisualDescendants().OfType<Button>().First(item => item.Classes.Contains("cfp-community-link"));
        var accent = Color.Parse(model.Settings.AccentColor);
        Assert.Equal(accent, Assert.IsAssignableFrom<ISolidColorBrush>(link.Foreground).Color);
        Assert.Equal(accent, Assert.IsAssignableFrom<ISolidColorBrush>(toggle.Presenter!.Background).Color);
        Assert.True(Application.Current!.TryGetResource("CfOnAccentBrush", window.ActualThemeVariant, out var onAccent));
        Assert.Equal(Assert.IsAssignableFrom<ISolidColorBrush>(onAccent).Color,
            Assert.IsAssignableFrom<ISolidColorBrush>(toggle.Presenter.Foreground).Color);

        model.CurrentPage = "Settings";
        model.Settings.SelectedMotionPreference = model.Settings.MotionOptions.Single(option => option.Value == UiMotionPreference.Reduced);
        Assert.False(backdrop.IsPlaybackRunning);
        var still = BackdropDigest(backdrop);
        await Task.Delay(120);
        Assert.Equal(still, BackdropDigest(backdrop));
        model.Settings.SelectedMotionPreference = model.Settings.MotionOptions.Single(option => option.Value == UiMotionPreference.Off);
        Assert.Equal(still, BackdropDigest(backdrop));
        model.Settings.SelectedMotionPreference = model.Settings.MotionOptions.Single(option => option.Value == UiMotionPreference.FollowSystem);
        Assert.True(backdrop.IsPlaybackRunning);
        window.WindowState = WindowState.Minimized;
        Assert.False(backdrop.IsPlaybackRunning);
        window.WindowState = WindowState.Normal;
        Assert.True(backdrop.IsPlaybackRunning);

        await fixture.PrepareAsync(ScreenshotState.SettingsBackground);
        Assert.NotNull(window.FindControl<Image>("ClientBackgroundImage")!.Source);
        Assert.Null(workspace.Background);
        Assert.Null(backdrop.AmethystSunlight);
        Assert.False(backdrop.IsPlaybackRunning);
        Assert.NotEqual(still, BackdropDigest(backdrop));
        await model.RemoveBackgroundImageAsync();
        Assert.Same(artwork, workspace.Background);
        Assert.Same(sunlight, backdrop.AmethystSunlight);
        Assert.True(backdrop.IsPlaybackRunning);
        model.Settings.SelectedTheme = model.Settings.ThemeOptions.Single(option => option.Value == UiTheme.Dark);
        Assert.Null(workspace.Background);
        Assert.False(backdrop.IsPlaybackRunning);
        Assert.DoesNotContain("background-active", window.Classes);
    }

    [AvaloniaTheory]
    [Trait("Category", "VisualScan")]
    [InlineData(UiTheme.HollowKnight, GameId.HollowKnight, "CRYSTALFLY_HK_GAME")]
    [InlineData(UiTheme.Silksong, GameId.Silksong, "CRYSTALFLY_SILKSONG_GAME")]
    public async Task Local_game_menu_uses_the_installed_scene_across_pages_and_honors_motion(
        UiTheme theme, GameId game, string sourceVariable)
    {
        if (Environment.GetEnvironmentVariable(sourceVariable) is not { Length: > 0 } installation) return;
        using var messages = new StringWriter();
        using var trace = new TextWriterTraceListener(messages);
        Trace.Listeners.Add(trace);
        try
        {
            await using var fixture = CreateFixtureWithSystemAnimations();
            await fixture.PrepareAsync(ScreenshotState.Launch);
            var model = fixture.ViewModel;
            fixture.Window.Width = 1280;
            fixture.Window.Height = 720;
            fixture.Window.Show();
            var settingsField = typeof(MainViewModel).GetField("settings", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var settings = (CrystalflySettings)settingsField.GetValue(model)!;
            settingsField.SetValue(model, settings with { GameDirectoryDiscoveryCompleted = true, OfflineMode = true });
            fixture.Window.DataContext = model;
            model.Settings.SelectedTheme = model.Settings.ThemeOptions.Single(option => option.Value == theme);
            await model.WaitForBackgroundAppearanceRefreshAsync();
            Assert.True(model.Settings.IsGameMenuUnavailable);

            // Register the read-only source after selection. The sample workspace used for
            // launching, editing instances and saving preferences stays inside the fixture.
            var selected = (CrystalflySettings)settingsField.GetValue(model)!;
            typeof(MainViewModel).GetMethod("SetInstanceSettings", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(model, [selected with { GameDirectories = [new() { GameId = game, Path = installation, DisplayName = game.ToString() }] }]);
            await model.WaitForBackgroundAppearanceRefreshAsync();
            var scene = model.Settings.ActiveGameMenu;
            Assert.True(scene is not null, string.Join(Environment.NewLine,
                messages.ToString().Split('\n').Where(line => line.Contains("Menu artwork:", StringComparison.Ordinal))));
            Assert.Equal(game, scene.Game);
            Assert.False(model.Settings.IsGameMenuUnavailable);
            Assert.True(File.Exists(scene.CachePath));

            Dispatcher.UIThread.RunJobs();
            fixture.Window.UpdateLayout();
            var backdrop = fixture.Window.FindControl<GameMenuBackdrop>("MenuBackdrop")!;
            Assert.True(backdrop.IsPlaybackRunning);
            var first = BackdropDigest(backdrop);
            await Task.Delay(210);
            Assert.NotEqual(first, BackdropDigest(backdrop));
            if (Environment.GetEnvironmentVariable("CRYSTALFLY_UI_SCAN_DIR") is { Length: > 0 } output)
            {
                Directory.CreateDirectory(output);
                AvaloniaHeadlessPlatform.ForceRenderTimerTick(2);
                using var frame = fixture.Window.GetLastRenderedFrame();
                Assert.NotNull(frame);
                frame.Save(Path.Combine(output, $"{game}.png"), new PngBitmapEncoderOptions());
            }

            fixture.Window.Width = 880;
            fixture.Window.Height = 580;
            model.CurrentPage = "Downloads";
            fixture.Window.UpdateLayout();
            Assert.Same(scene, backdrop.Scene);
            Assert.True(backdrop.IsPlaybackRunning);
            model.CurrentPage = "Settings";
            model.Settings.SelectedMotionPreference = model.Settings.MotionOptions.Single(item => item.Value == UiMotionPreference.Reduced);
            Assert.False(backdrop.IsPlaybackRunning);
            Dispatcher.UIThread.RunJobs();
            fixture.Window.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(2);
            first = BackdropDigest(backdrop);
            await Task.Delay(120);
            Assert.Equal(first, BackdropDigest(backdrop));
            await fixture.OpenAccentColorDialogAsync();
            fixture.Window.UpdateLayout();
            var dialog = Assert.Single(fixture.Window.GetVisualDescendants().OfType<CustomDialogControl>());
            Assert.InRange(dialog.Bounds.Width, 1, fixture.Window.Bounds.Width);
            Assert.InRange(dialog.Bounds.Height, 1, fixture.Window.Bounds.Height);
            dialog.Close();
            model.Settings.SelectedMotionPreference = model.Settings.MotionOptions.Single(item => item.Value == UiMotionPreference.FollowSystem);
            fixture.Window.WindowState = WindowState.Minimized;
            Assert.False(backdrop.IsPlaybackRunning);
            fixture.Window.WindowState = WindowState.Normal;
            Assert.True(backdrop.IsPlaybackRunning);

            var custom = Path.Combine(Path.GetDirectoryName(scene.CachePath)!, "override.png");
            scene.Background.Save(custom, new PngBitmapEncoderOptions());
            await model.SetBackgroundImageAsync(custom);
            Assert.NotNull(model.Settings.ActiveBackgroundImage);
            Assert.False(backdrop.IsPlaybackRunning);
            Assert.Null(backdrop.Scene);
            await model.RemoveBackgroundImageAsync();
            await model.WaitForBackgroundAppearanceRefreshAsync();
            Assert.Equal(game, backdrop.Scene?.Game);
            Assert.True(backdrop.IsPlaybackRunning);
        }
        finally
        {
            Trace.Listeners.Remove(trace);
        }
    }

    private static ScreenshotFixture CreateFixtureWithSystemAnimations()
    {
        var previous = MainWindow.ClientAreaAnimationsOverride;
        try
        {
            MainWindow.ClientAreaAnimationsOverride = () => true;
            return CreateFixture();
        }
        finally { MainWindow.ClientAreaAnimationsOverride = previous; }
    }

    private static string BackdropDigest(GameMenuBackdrop backdrop)
    {
        using var frame = new RenderTargetBitmap(PixelSize.FromSize(backdrop.Bounds.Size, 1));
        using (var context = frame.CreateDrawingContext()) backdrop.Render(context);
        using var stream = new MemoryStream();
        frame.Save(stream, new PngBitmapEncoderOptions());
        return Convert.ToHexString(SHA256.HashData(stream.GetBuffer().AsSpan(0, checked((int)stream.Length))));
    }
}
