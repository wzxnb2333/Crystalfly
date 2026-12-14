using System.Reflection;
using System.Security.Cryptography;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Crystalfly.App.Appearance;
using Crystalfly.App.ViewModels;
using Crystalfly.App.Views;
using Crystalfly.App.Views.Controls;
using Crystalfly.Core.Configuration;
using Crystalfly.Core.Models;

namespace Crystalfly.App.Tests.Ui;

public sealed partial class DocumentationScreenshotTests
{
    [AvaloniaFact]
    public async Task Theme_picker_distinguishes_the_two_steel_soul_entries_and_reaches_the_last_group()
    {
        await using var fixture = CreateFixtureWithSystemAnimations();
        await fixture.PrepareAsync(ScreenshotState.Settings);
        var model = fixture.ViewModel;
        var window = fixture.Window;
        SetPrivateField(model, "settings", new CrystalflySettings
        {
            OnboardingCompleted = true, GameDirectoryDiscoveryCompleted = true, OfflineMode = true
        });
        window.Width = 1100;
        window.Height = 720;
        window.Show();
        window.DataContext = model;
        var options = model.Settings.ThemeOptions;
        Assert.Equal(Enum.GetValues<UiTheme>().Order(), options.Select(o => o.Value).Order());
        Assert.Equal(options.Count, options.Select(o => o.Description).Distinct().Count());
        var knight = options.Single(o => o.Value == UiTheme.SteelSoul);
        var hornet = options.Single(o => o.Value == UiTheme.SilksongSteel);
        Assert.Equal(knight.Name, hornet.Name);
        Assert.True(knight.IsHollowKnight && hornet.IsSilksong);
        model.Settings.SelectedTheme = knight;
        await model.WaitForBackgroundAppearanceRefreshAsync();
        var picker = window.FindControl<ComboBox>("ThemeSelector")!;
        await UiInteraction.WaitForHitTargetsAsync(window, picker);
        picker.Focus(NavigationMethod.Tab);
        Assert.Same(picker, window.FocusManager!.GetFocusedElement());
        UiInteraction.Click(window, picker);
        Assert.True(picker.IsDropDownOpen, "A click should open the theme list.");
        UiInteraction.Capture(window, "ThemeSelector-Open");
        var focus = window.FocusManager.GetFocusedElement();
        Assert.True(focus == picker || focus is ComboBoxItem { DataContext: ThemeOption }, $"Unexpected focus: {focus}");
        UiInteraction.Key(window, Key.End, PhysicalKey.End);
        UiInteraction.Key(window, Key.Up, PhysicalKey.ArrowUp);
        UiInteraction.Key(window, Key.Enter, PhysicalKey.Enter);
        await model.WaitForBackgroundAppearanceRefreshAsync();
        Assert.False(picker.IsDropDownOpen);
        Assert.Same(hornet, picker.SelectedItem);
        Assert.Equal(UiTheme.SilksongSteel, model.Settings.ActiveGameMenu?.Style);
        Assert.True(model.Settings.IsGameMenuUnavailable, "The isolated picker fixture has no Silksong artwork.");
        var fallback = model.Settings.ActiveGameMenu;
        model.Settings.RefreshGameMenu();
        await model.WaitForBackgroundAppearanceRefreshAsync();
        Assert.Same(fallback, model.Settings.ActiveGameMenu);
        UiInteraction.Capture(window, "ThemeSelector");
    }

    [AvaloniaTheory]
    [InlineData(GameId.HollowKnight, "CRYSTALFLY_HK_MENU_ROOT")]
    [InlineData(GameId.Silksong, "CRYSTALFLY_SS_MENU_ROOT")]
    public async Task Local_menu_styles_switch_independently_of_the_selected_game(GameId game, string variable)
    {
        await using var fixture = CreateFixtureWithSystemAnimations();
        await fixture.PrepareAsync(ScreenshotState.Launch);
        var model = fixture.ViewModel;
        var window = fixture.Window;
        var folder = Environment.GetEnvironmentVariable(variable);
        var hasArt = !string.IsNullOrEmpty(folder);
        SetPrivateField(model, "settings", new CrystalflySettings
        {
            SelectedGameId = GameId.HollowKnight, OnboardingCompleted = true,
            OfflineMode = true, GameDirectoryDiscoveryCompleted = true,
            GameDirectories = hasArt ? [new() { Path = folder!, GameId = game, DisplayName = game.ToString() }] : []
        });
        window.Width = 1100;
        window.Height = 720;
        window.Show();
        window.DataContext = model;
        var backdrop = window.FindControl<GameMenuBackdrop>("MenuBackdrop")!;
        var output = Environment.GetEnvironmentVariable("CRYSTALFLY_UI_SCAN_DIR");
        var digests = new HashSet<string>();
        foreach (var style in GameMenuStyle.Additional.Where(s => s.Game == game))
        {
            var previous = backdrop.Scene;
            model.Settings.SelectedTheme = model.Settings.ThemeOptions.Single(o => o.Value == style.Theme);
            await model.WaitForBackgroundAppearanceRefreshAsync();
            UiInteraction.Layout(window);
            var scene = Assert.IsType<GameMenuScene>(backdrop.Scene);
            Assert.True(previous is null || previous.IsDisposed);
            Assert.Equal(style.Theme, scene.Style);
            Assert.Equal(game, scene.Game);
            Assert.True(hasArt == scene.HasArtwork, $"Unexpected artwork state for {style.Theme}");
            Assert.Equal(!hasArt, model.Settings.IsGameMenuUnavailable);
            Assert.True(backdrop.IsPlaybackRunning);
            if (hasArt)
            {
                Assert.StartsWith(folder!, scene.CachePath, StringComparison.OrdinalIgnoreCase);
                var first = BackdropDigest(backdrop);
                await Task.Delay(100);
                Assert.NotEqual(first, BackdropDigest(backdrop));
            }
            if (string.IsNullOrEmpty(output)) continue;
            Directory.CreateDirectory(output);
            UiInteraction.Capture(window, style.Theme.ToString());
            var digest = SaveMenuPreview(scene, output, style.Theme);
            Assert.True(digests.Add(digest), $"Duplicate scene for {style.Theme}");
        }
        model.Settings.SelectedMotionPreference = model.Settings.MotionOptions.Single(o => o.Value == UiMotionPreference.Reduced);
        Assert.False(backdrop.IsPlaybackRunning);
        var still = BackdropDigest(backdrop);
        await Task.Delay(100);
        Assert.Equal(still, BackdropDigest(backdrop));
    }

    [AvaloniaFact]
    public async Task Sea_of_sorrow_uses_its_own_scene_and_switches_back_to_Hornet()
    {
        await using var fixture = CreateFixtureWithSystemAnimations();
        await fixture.PrepareAsync(ScreenshotState.Launch);
        var model = fixture.ViewModel;
        var window = fixture.Window;
        var folder = Environment.GetEnvironmentVariable("CRYSTALFLY_BAY_MENU_ROOT");
        var hasAtlas = !string.IsNullOrEmpty(folder);
        SetPrivateField(model, "settings", new CrystalflySettings
        {
            SelectedGameId = GameId.Silksong, OnboardingCompleted = true,
            GameDirectoryDiscoveryCompleted = true, OfflineMode = true,
            GameDirectories = hasAtlas ? [new() { Path = folder!, GameId = GameId.Silksong, DisplayName = "Silksong" }] : []
        });
        var silksong = fixture.Instance.Record with
        {
            GameId = GameId.Silksong, Name = "Hollow Knight Silksong", BuildId = "1.1.33339",
            RootPath = Path.Combine("steamapps", "common", "Hollow Knight Silksong")
        };
        SetPrivateField(model, "<SelectedInstance>k__BackingField",
            new InstanceItemViewModel(silksong, silksong.BuildId, model.Loc["Vanilla"], 0));
        model.CurrentLoaderState = LoaderState.Vanilla;
        window.Width = 1100;
        window.Height = 720;
        window.Show();
        window.DataContext = model;
        var backdrop = window.FindControl<GameMenuBackdrop>("MenuBackdrop")!;
        var silk = model.Settings.ThemeOptions.Single(o => o.Value == UiTheme.Silksong);
        var sea = model.Settings.ThemeOptions.Single(o => o.Value == UiTheme.SeaOfSorrow);
        model.Settings.SelectedTheme = silk;
        await model.WaitForBackgroundAppearanceRefreshAsync();
        Assert.False(backdrop.Scene!.IsSeaOfSorrow);
        model.Settings.SelectedTheme = sea;
        await model.WaitForBackgroundAppearanceRefreshAsync();
        UiInteraction.Layout(window);
        var scene = backdrop.Scene!;
        Assert.True(scene.IsSeaOfSorrow);
        Assert.Equal(GameId.Silksong, scene.Game);
        Assert.Equal(hasAtlas, scene.Foreground is not null);
        Assert.Equal(hasAtlas ? 4 : 0, scene.Kelp.Count);
        Assert.Equal(!hasAtlas, model.Settings.IsGameMenuUnavailable);
        Assert.True(backdrop.IsPlaybackRunning);
        var first = BackdropDigest(backdrop);
        await Task.Delay(160);
        Assert.NotEqual(first, BackdropDigest(backdrop));
        if (Environment.GetEnvironmentVariable("CRYSTALFLY_UI_SCAN_DIR") is { Length: > 0 } output)
        {
            Directory.CreateDirectory(output);
            UiInteraction.Capture(window, "SeaOfSorrow");
            SaveMenuPreview(scene, output, UiTheme.SeaOfSorrow);
        }
        model.Settings.SelectedMotionPreference = model.Settings.MotionOptions.Single(o => o.Value == UiMotionPreference.Off);
        Assert.False(backdrop.IsPlaybackRunning);
        var still = BackdropDigest(backdrop);
        await Task.Delay(100);
        Assert.Equal(still, BackdropDigest(backdrop));
        await fixture.PrepareAsync(ScreenshotState.SettingsBackground);
        Assert.Null(backdrop.Scene);
        await model.RemoveBackgroundImageAsync();
        await model.WaitForBackgroundAppearanceRefreshAsync();
        Assert.True(backdrop.Scene!.IsSeaOfSorrow);
        model.Settings.SelectedTheme = silk;
        await model.WaitForBackgroundAppearanceRefreshAsync();
        Assert.False(backdrop.Scene!.IsSeaOfSorrow);
        Assert.False(model.Settings.IsGameMenuUnavailable);
    }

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

    private static string SaveMenuPreview(GameMenuScene scene, string output, UiTheme theme)
    {
        var preview = new GameMenuBackdrop { Scene = scene };
        preview.Measure(new Size(1920, 1080));
        preview.Arrange(new Rect(0, 0, 1920, 1080));
        return BackdropDigest(preview, Path.Combine(output, $"{theme}-Backdrop.png"));
    }

    private static string BackdropDigest(GameMenuBackdrop backdrop, string? outputFile = null)
    {
        using var frame = new RenderTargetBitmap(PixelSize.FromSize(backdrop.Bounds.Size, 1));
        using (var context = frame.CreateDrawingContext()) backdrop.Render(context);
        using var stream = new MemoryStream();
        frame.Save(stream, new PngBitmapEncoderOptions());
        var bytes = stream.GetBuffer().AsSpan(0, checked((int)stream.Length));
        if (outputFile is not null) File.WriteAllBytes(outputFile, bytes);
        return Convert.ToHexString(SHA256.HashData(bytes));
    }
}
