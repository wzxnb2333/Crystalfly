using Avalonia;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Styling;
using Crystalfly.App.Appearance;
using Crystalfly.App.Theming;
using Crystalfly.Core.Configuration;

namespace Crystalfly.App.Tests.Ui;

public sealed class GameThemeResourcesTests
{
    [Theory]
    [InlineData(UiTheme.HollowKnight, null, AccentColorPalette.DefaultColor, "#9CBAD6", false)]
    [InlineData(UiTheme.Silksong, null, AccentColorPalette.DefaultColor, "#DBC9AF", false)]
    [InlineData(UiTheme.SeaOfSorrow, null, AccentColorPalette.DefaultColor, "#87D6D4", false)]
    [InlineData(UiTheme.Amethyst, false, AccentColorPalette.DefaultColor, "#CC90D0", false)]
    [InlineData(UiTheme.HollowKnight, null, "be185d", "#BE185D", true)]
    [InlineData(UiTheme.Silksong, false, "#BE185D", "#DBC9AF", false)]
    [InlineData(UiTheme.HollowKnight, true, AccentColorPalette.DefaultColor, AccentColorPalette.DefaultColor, true)]
    [InlineData(UiTheme.Light, false, "#BE185D", AccentColorPalette.DefaultColor, false)]
    [InlineData(UiTheme.Dark, null, "#BE185D", "#BE185D", true)]
    [InlineData(UiTheme.System, null, "invalid", AccentColorPalette.DefaultColor, false)]
    public void Accent_selection_preserves_explicit_choices_and_migrates_legacy_colors(
        UiTheme theme, bool? useCustomAccent, string storedAccent, string expectedAccent, bool expectedCustom)
    {
        var settings = new CrystalflySettings
        {
            Theme = theme,
            AccentColor = storedAccent,
            UseCustomAccent = useCustomAccent
        };

        Assert.Equal(expectedAccent, GameThemeResources.ResolveAccent(settings));
        Assert.Equal(expectedCustom, GameThemeResources.UsesCustomAccent(settings));
    }

    [AvaloniaFact]
    public void Local_menu_palettes_support_both_the_scene_colours_and_a_custom_accent()
    {
        foreach (var style in GameMenuStyle.Additional)
        {
            Assert.Equal(style.Accent, GameThemeResources.ResolveAccent(new CrystalflySettings { Theme = style.Theme }));
            CheckPalette(style.Theme, style.Surface, null);
        }
    }

    [AvaloniaTheory]
    [InlineData(UiTheme.HollowKnight, "#142232", "#EBF2F8")]
    [InlineData(UiTheme.Silksong, "#2C1820", "#F4EADC")]
    [InlineData(UiTheme.SeaOfSorrow, "#112633", "#F4F2ED")]
    [InlineData(UiTheme.Amethyst, "#211D35", "#F2EDF2")]
    public void Game_palette_has_readable_controls_and_popups_without_changing_standard_themes(
        UiTheme theme, string surfaceHex, string textHex) => CheckPalette(theme, surfaceHex, textHex);

    private static void CheckPalette(UiTheme theme, string surfaceHex, string? textHex)
    {
        var traditionalKeys = new[] { "CfSurfaceBrush", "CfTextBrush", "CfAccentBrush", "DialogBackground" };
        var originals = new[] { ThemeVariant.Light, ThemeVariant.Dark }
            .SelectMany(variant => traditionalKeys.Select(key => (variant, key, Color: ResourceColor(key, variant))))
            .ToArray();
        var resources = Application.Current!.Resources.ThemeDictionaries;
        var variant = GameThemeResources.ResolveVariant(theme);
        resources.TryGetValue(variant, out var previous);
        try
        {
            GameThemeResources.Apply(theme, GameThemeResources.ResolveAccent(new CrystalflySettings { Theme = theme }));

            Assert.Same(ThemeVariant.Dark, variant.InheritVariant);
            var surface = ResourceColor("CfSurfaceBrush", variant);
            Assert.Equal(Color.Parse(surfaceHex), surface);
            if (textHex is not null) Assert.Equal(Color.Parse(textHex), ResourceColor("CfTextBrush", variant));
            Assert.True(ContrastRatio(ResourceColor("CfTextBrush", variant), surface) >= 7);
            Assert.True(ContrastRatio(ResourceColor("CfMutedTextBrush", variant), surface) >= 4.5);
            Assert.True(ContrastRatio(ResourceColor("CfAccentTextBrush", variant), surface) >= 4.5);
            Assert.True(ContrastRatio(ResourceColor("CfOnAccentBrush", variant),
                ResourceColor("CfAccentBrush", variant)) >= 4.5);
            Assert.True(ContrastRatio(ResourceColor("TextBoxFocusBorderBrush", variant),
                ResourceColor("TextBoxDefaultBackground", variant)) >= 3);
            Assert.Equal(ResourceColor("CfSurfaceRaisedBrush", variant), ResourceColor("DialogBackground", variant));
            Assert.Equal(ResourceColor("CfSurfaceRaisedBrush", variant), ResourceColor("ComboBoxPopupBackground", variant));
            Assert.Equal(ResourceColor("CfSurfaceSelectedBrush", variant), ResourceColor("ListBoxItemSelectedBackground", variant));
            Assert.Equal(byte.MaxValue, ResourceColor("DialogBackground", variant).A);
            Assert.Equal(byte.MaxValue, surface.A);
            Assert.InRange(ResourceColor("CfSurfaceTranslucentBrush", variant).A, (byte)180, (byte)224);
            Assert.InRange(ResourceColor("CfChromeTranslucentBrush", variant).A, (byte)150, (byte)224);
            Assert.Equal(ResourceColor("CfDangerBrush", ThemeVariant.Dark), ResourceColor("CfDangerBrush", variant));
            Assert.Equal(ResourceColor("CfWarningBrush", ThemeVariant.Dark), ResourceColor("CfWarningBrush", variant));

            GameThemeResources.Apply(theme, "#BE185D");
            Assert.Equal(Color.Parse("#BE185D"), ResourceColor("CfAccentBrush", variant));
            foreach (var original in originals)
            {
                Assert.Equal(original.Color, ResourceColor(original.key, original.variant));
            }
        }
        finally
        {
            if (previous is null)
            {
                resources.Remove(variant);
            }
            else
            {
                resources[variant] = previous;
            }
        }
    }

    private static Color ResourceColor(string key, ThemeVariant variant)
    {
        Assert.True(Application.Current!.TryGetResource(key, variant, out var value), $"Missing resource {key}.");
        return Assert.IsType<SolidColorBrush>(value).Color;
    }

    private static double ContrastRatio(Color first, Color second)
    {
        static double Luminance(Color color)
        {
            static double Linear(byte channel)
            {
                var value = channel / 255d;
                return value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
            }

            return (0.2126 * Linear(color.R)) + (0.7152 * Linear(color.G)) + (0.0722 * Linear(color.B));
        }

        var firstLuminance = Luminance(first);
        var secondLuminance = Luminance(second);
        return (Math.Max(firstLuminance, secondLuminance) + 0.05)
            / (Math.Min(firstLuminance, secondLuminance) + 0.05);
    }
}
