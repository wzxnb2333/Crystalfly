using System.Reflection;
using System.Security.Cryptography;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Crystalfly.App.ViewModels;
using Crystalfly.App.Views;
using Crystalfly.App.Views.Controls;
using Crystalfly.Core.Configuration;
using Crystalfly.Core.Models;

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
    [InlineData(UiTheme.HollowKnight, GameId.HollowKnight, 29, 39, true)]
    [InlineData(UiTheme.Silksong, GameId.Silksong, 33, 49, false)]
    public async Task Bundled_game_menu_displays_its_scene_until_a_custom_background_is_selected(
        UiTheme theme, GameId game, int particleWidth, int particleHeight, bool expectsMist)
    {
        await using var fixture = CreateFixtureWithSystemAnimations();
        await fixture.PrepareAsync(ScreenshotState.Launch);
        var window = fixture.Window;
        var model = fixture.ViewModel;
        window.Width = 1280;
        window.Height = 720;
        window.Show();
        var settingsField = typeof(MainViewModel).GetField("settings", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var settings = (CrystalflySettings)settingsField.GetValue(model)!;
        settingsField.SetValue(model, settings with { GameDirectoryDiscoveryCompleted = true, OfflineMode = true, GameDirectories = [] });
        window.DataContext = model;
        model.Settings.SelectedTheme = model.Settings.ThemeOptions.Single(option => option.Value == theme);
        await model.WaitForBackgroundAppearanceRefreshAsync();
        UiInteraction.Layout(window);

        var scene = model.Settings.ActiveGameMenu;
        Assert.NotNull(scene);
        Assert.Equal(game, scene.Game);
        Assert.Equal(new PixelSize(1920, 1080), scene.Background.PixelSize);
        Assert.Equal(new PixelSize(1920, 1080), Assert.IsType<Bitmap>(scene.Foreground).PixelSize);
        Assert.Equal(new PixelSize(1920, 1080), Assert.IsType<Bitmap>(scene.Light).PixelSize);
        Assert.Equal(new PixelSize(particleWidth, particleHeight), Assert.IsType<Bitmap>(scene.Particle).PixelSize);
        if (expectsMist)
        {
            Assert.Equal(new PixelSize(102, 102), Assert.IsType<Bitmap>(scene.Mist).PixelSize);
        }
        else
        {
            Assert.Null(scene.Mist);
        }
        Assert.False(model.Settings.IsGameMenuUnavailable);
        Assert.Contains("background-active", window.Classes);

        var backdrop = window.FindControl<GameMenuBackdrop>("MenuBackdrop")!;
        Assert.Same(scene, backdrop.Scene);
        Assert.True(backdrop.IsPlaybackRunning);
        var moving = BackdropDigest(backdrop);
        await Task.Delay(160);
        Assert.NotEqual(moving, BackdropDigest(backdrop));

        model.CurrentPage = "Downloads";
        window.UpdateLayout();
        Assert.Same(scene, backdrop.Scene);
        Assert.True(backdrop.IsPlaybackRunning);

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
        Assert.Null(backdrop.Scene);
        Assert.False(backdrop.IsPlaybackRunning);
        await model.RemoveBackgroundImageAsync();
        await model.WaitForBackgroundAppearanceRefreshAsync();
        Assert.Equal(game, backdrop.Scene?.Game);
        Assert.True(backdrop.IsPlaybackRunning);

        model.Settings.SelectedTheme = model.Settings.ThemeOptions.Single(option => option.Value == UiTheme.Dark);
        Assert.Null(backdrop.Scene);
        Assert.False(backdrop.IsPlaybackRunning);
        Assert.DoesNotContain("background-active", window.Classes);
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
