using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using Crystalfly.App.Appearance;
using Crystalfly.Core.Configuration;

namespace Crystalfly.App.Theming;

internal static class GameThemeResources
{
    public static ThemeVariant HollowKnight { get; } = new(nameof(UiTheme.HollowKnight), ThemeVariant.Dark);

    public static ThemeVariant Silksong { get; } = new(nameof(UiTheme.Silksong), ThemeVariant.Dark);

    public static ThemeVariant SeaOfSorrow { get; } = new(nameof(UiTheme.SeaOfSorrow), ThemeVariant.Dark);

    public static ThemeVariant Amethyst { get; } = new(nameof(UiTheme.Amethyst), ThemeVariant.Dark);

    private static readonly Dictionary<UiTheme, ThemeVariant> MenuVariants = GameMenuStyle.Additional
        .ToDictionary(style => style.Theme, style => new ThemeVariant(style.Theme.ToString(), ThemeVariant.Dark));

    public static ThemeVariant ResolveVariant(UiTheme theme) => theme switch
    {
        UiTheme.Light => ThemeVariant.Light,
        UiTheme.Dark => ThemeVariant.Dark,
        UiTheme.HollowKnight => HollowKnight,
        UiTheme.Silksong => Silksong,
        UiTheme.SeaOfSorrow => SeaOfSorrow,
        UiTheme.Amethyst => Amethyst,
        _ => MenuVariants.GetValueOrDefault(theme, ThemeVariant.Default)
    };

    public static bool UsesCustomAccent(CrystalflySettings settings) =>
        settings.UseCustomAccent
        ?? AccentColorPalette.Normalize(settings.AccentColor) != AccentColorPalette.DefaultColor;

    public static string ResolveAccent(CrystalflySettings settings) => UsesCustomAccent(settings)
        ? AccentColorPalette.Normalize(settings.AccentColor)
        : settings.Theme switch
        {
            UiTheme.HollowKnight => "#9CBAD6",
            UiTheme.Silksong => "#DBC9AF",
            UiTheme.SeaOfSorrow => "#87D6D4",
            UiTheme.Amethyst => "#CC90D0",
            _ => GameMenuStyle.Find(settings.Theme)?.Accent ?? AccentColorPalette.DefaultColor
        };

    public static void Apply(UiTheme theme, string effectiveAccent)
    {
        var menu = GameMenuStyle.Find(theme);
        if (menu is null && theme is not (UiTheme.HollowKnight or UiTheme.Silksong or UiTheme.SeaOfSorrow or UiTheme.Amethyst))
        {
            AccentThemeResources.Apply(effectiveAccent);
            return;
        }

        if (Application.Current is not { } application)
        {
            return;
        }

        var resources = new ResourceDictionary();
        if (menu is not null)
        {
            AddMenuBrushes(resources, menu);
        }
        else if (theme == UiTheme.HollowKnight)
        {
            AddBrushes(resources,
                ("CfWindowBrush", "#080E18"),
                ("CfChromeBrush", "#0D1622"),
                ("CfChromeTranslucentBrush", "#B30D1622"),
                ("CfRailBrush", "#0B1420"),
                ("CfRailTranslucentBrush", "#BD0B1420"),
                ("CfSurfaceBrush", "#142232"),
                ("CfSurfaceTranslucentBrush", "#D6142232"),
                ("CfSurfaceHoverBrush", "#203347"),
                ("CfSurfaceRaisedBrush", "#1A2A3D"),
                ("CfSurfaceRaisedHoverBrush", "#273D53"),
                ("CfInputBrush", "#0C1725"),
                ("CfBorderBrush", "#60788F"),
                ("CfCardBorderBrush", "#3C526A"),
                ("CfDividerBrush", "#31445A"),
                ("CfEdgeBrush", "#9AB4CB"),
                ("CfGraphCanvasBrush", "#0C1725"),
                ("CfGraphNodeBorderBrush", "#728EA8"),
                ("CfTextBrush", "#EBF2F8"),
                ("CfMutedTextBrush", "#B2C3D3"),
                ("CfPrimaryActionBrush", "#DCE8F1"),
                ("CfPrimaryActionHoverBrush", "#F0F6FA"),
                ("CfOnPrimaryActionBrush", "#101A26"));
        }
        else if (theme == UiTheme.SeaOfSorrow)
        {
            AddBrushes(resources,
                ("CfWindowBrush", "#040B13"),
                ("CfChromeBrush", "#0A1821"),
                ("CfChromeTranslucentBrush", "#AE09161F"),
                ("CfRailBrush", "#091720"),
                ("CfRailTranslucentBrush", "#B4091720"),
                ("CfSurfaceBrush", "#112633"),
                ("CfSurfaceTranslucentBrush", "#B4102430"),
                ("CfSurfaceHoverBrush", "#1B3945"),
                ("CfSurfaceRaisedBrush", "#193440"),
                ("CfSurfaceRaisedHoverBrush", "#234956"),
                ("CfInputBrush", "#091822"),
                ("CfBorderBrush", "#60848A"),
                ("CfCardBorderBrush", "#45656D"),
                ("CfDividerBrush", "#2C4955"),
                ("CfEdgeBrush", "#C2AC97"),
                ("CfGraphCanvasBrush", "#081723"),
                ("CfGraphNodeBorderBrush", "#71989B"),
                ("CfTextBrush", "#F4F2ED"),
                ("CfMutedTextBrush", "#B4CDD0"),
                ("CfPrimaryActionBrush", "#B3E2DD"),
                ("CfPrimaryActionHoverBrush", "#D1F5EF"),
                ("CfOnPrimaryActionBrush", "#09232A"));
        }
        else if (theme == UiTheme.Silksong)
        {
            AddBrushes(resources,
                ("CfWindowBrush", "#160A10"),
                ("CfChromeBrush", "#211016"),
                ("CfChromeTranslucentBrush", "#B3211016"),
                ("CfRailBrush", "#1C0D14"),
                ("CfRailTranslucentBrush", "#BD1C0D14"),
                ("CfSurfaceBrush", "#2C1820"),
                ("CfSurfaceTranslucentBrush", "#D62C1820"),
                ("CfSurfaceHoverBrush", "#432530"),
                ("CfSurfaceRaisedBrush", "#38202A"),
                ("CfSurfaceRaisedHoverBrush", "#4D2B36"),
                ("CfInputBrush", "#1F0F17"),
                ("CfBorderBrush", "#987772"),
                ("CfCardBorderBrush", "#704C50"),
                ("CfDividerBrush", "#583940"),
                ("CfEdgeBrush", "#CFB7A5"),
                ("CfGraphCanvasBrush", "#1F0F17"),
                ("CfGraphNodeBorderBrush", "#AF8A7D"),
                ("CfTextBrush", "#F4EADC"),
                ("CfMutedTextBrush", "#CFBAAD"),
                ("CfPrimaryActionBrush", "#E8D8C0"),
                ("CfPrimaryActionHoverBrush", "#F8EEDC"),
                ("CfOnPrimaryActionBrush", "#29131A"));
        }
        else
        {
            AddBrushes(resources,
                ("CfWindowBrush", "#0C0C1A"),
                ("CfChromeBrush", "#171426"),
                ("CfChromeTranslucentBrush", "#D9171426"),
                ("CfRailBrush", "#141222"),
                ("CfRailTranslucentBrush", "#BD141222"),
                ("CfSurfaceBrush", "#211D35"),
                ("CfSurfaceTranslucentBrush", "#D0211D35"),
                ("CfSurfaceHoverBrush", "#322B4B"),
                ("CfSurfaceRaisedBrush", "#29243D"),
                ("CfSurfaceRaisedHoverBrush", "#423557"),
                ("CfInputBrush", "#181528"),
                ("CfBorderBrush", "#807098"),
                ("CfCardBorderBrush", "#564767"),
                ("CfDividerBrush", "#3E3550"),
                ("CfEdgeBrush", "#B6A4C6"),
                ("CfGraphCanvasBrush", "#181528"),
                ("CfGraphNodeBorderBrush", "#9D89B2"),
                ("CfTextBrush", "#F2EDF2"),
                ("CfMutedTextBrush", "#C6BED3"),
                ("CfPrimaryActionBrush", "#E1D0E1"),
                ("CfPrimaryActionHoverBrush", "#F1E6EE"),
                ("CfOnPrimaryActionBrush", "#201B2C"));
        }

        var palette = AccentThemeResources.Build(effectiveAccent, dark: true,
            Brush(resources, "CfSurfaceBrush").Color, Brush(resources, "CfWindowBrush").Color);
        resources["CfAccentBrush"] = new SolidColorBrush(palette.Accent);
        resources["CfAccentHoverBrush"] = new SolidColorBrush(palette.Hover);
        resources["CfAccentSoftBrush"] = new SolidColorBrush(palette.Soft);
        resources["CfAccentTextBrush"] = new SolidColorBrush(palette.AccentText);
        resources["CfOnAccentBrush"] = new SolidColorBrush(palette.OnAccent);
        resources["CfSurfaceSelectedBrush"] = new SolidColorBrush(palette.SurfaceSelected);
        resources["CfSurfaceSelectedHoverBrush"] = new SolidColorBrush(palette.SurfaceSelectedHover);

        // Semi and Ursa popups resolve their own keys instead of the window's styles.
        Alias(resources, "CfSurfaceRaisedBrush", "ComboBoxPopupBackground", "FlyoutBackground",
            "MenuFlyoutBackground", "ToolTipBackground", "DialogBackground", "MessageBoxBackground");
        Alias(resources, "CfBorderBrush", "ComboBoxPopupBorderBrush", "FlyoutBorderBrush",
            "MenuFlyoutBorderBrush", "ToolTipBorderBrush", "TextBoxDefaultBorderBrush",
            "TextBoxBorderedDefaultBorderBrush", "ComboBoxSelectorBorderBrush");
        Alias(resources, "CfTextBrush", "TextBoxForeground", "TextBoxInnerForeground", "TextBoxTextCaretBrush",
            "ComboBoxItemForeground", "ListBoxItemPointeroverForeground", "ListBoxItemPressedForeground",
            "ListBoxItemSelectedForeground", "ComboBoxItemSelectedForeground", "ComboBoxItemPointeroverForeground",
            "ComboBoxItemPressedForeground", "FlyoutForeground", "ToolTipForeground", "MenuItemForeground",
            "MenuItemPointeroverForeground", "CheckBoxForeground");
        Alias(resources, "CfMutedTextBrush", "TextBoxPlaceholderForeground", "ComboBoxSelectorPlaceHolderForeground");
        Alias(resources, "CfInputBrush", "TextBoxDefaultBackground", "TextBoxPressedBackground",
            "TextBoxBorderedDefaultBackground", "ComboBoxSelectorBackground", "ComboBoxSelectorFocusBackground");
        Alias(resources, "CfSurfaceHoverBrush", "TextBoxPointeroverBackground", "TextBoxBorderedPointeroverBackground",
            "ComboBoxSelectorPointeroverBackground", "ComboBoxSelectorPressedBackground",
            "ListBoxItemPointeroverBackground", "ListBoxItemPressedBackground", "ComboBoxItemPointeroverBackground",
            "ComboBoxItemPressedBackground", "MenuItemPointeroverBackground", "MenuItemPressedBackground");
        Alias(resources, "CfSurfaceSelectedBrush", "ListBoxItemSelectedBackground", "ComboBoxItemSelectedBackground",
            "ToggleSwitchContainerCheckedDisabledBackground");
        Alias(resources, "CfSurfaceSelectedHoverBrush", "ListBoxItemSelectedPointeroverBackground",
            "ComboBoxItemSelectedPointeroverBackground");
        Alias(resources, "CfAccentBrush", "SliderTrackForeground", "SliderThumbBorderBrush",
            "ToggleSwitchContainerCheckedDefaultBackground", "TextBoxSelectionBackground",
            "CheckBoxCheckedDefaultBackground", "CheckBoxCheckedDefaultBorderBrush", "ButtonSolidPrimaryBackground");
        Alias(resources, "CfAccentHoverBrush", "SliderThumbPointeroverBorderBrush", "SliderThumbPressedBorderBrush",
            "ToggleSwitchContainerCheckedPointeroverBackground", "ToggleSwitchContainerCheckedPressedBackground",
            "CheckBoxCheckedPointeroverBackground", "CheckBoxCheckedPressedBackground",
            "ButtonSolidPrimaryPointeroverBackground", "ButtonSolidPrimaryPressedBackground");
        Alias(resources, "CfAccentTextBrush", "TextBoxFocusBorderBrush", "ComboBoxSelectorFocusBorderBrush",
            "ButtonDefaultPrimaryForeground");
        Alias(resources, "CfOnAccentBrush", "TextBoxSelectionForeground", "CheckBoxGlyphFill",
            "ButtonSolidForeground", "ButtonSolidPrimaryPressedForeground");
        application.Resources.ThemeDictionaries[ResolveVariant(theme)] = resources;
    }

    private static void AddMenuBrushes(ResourceDictionary resources, GameMenuStyle menu)
    {
        var window = Color.Parse(menu.Window);
        var surface = Color.Parse(menu.Surface);
        var hue = Color.Parse(menu.Accent);
        Color Shade(double amount) => AccentThemeResources.Blend(window, surface, amount);
        Color Tint(double amount) => AccentThemeResources.Blend(surface, hue, amount);
        Color Pearl(double amount) => AccentThemeResources.Blend(hue, Colors.White, amount);
        void Set(string key, Color color, byte alpha = 255) =>
            resources[key] = new SolidColorBrush(Color.FromArgb(alpha, color.R, color.G, color.B));

        Set("CfWindowBrush", window);
        Set("CfChromeBrush", Shade(.45));
        Set("CfChromeTranslucentBrush", Shade(.45), 179);
        Set("CfRailBrush", Shade(.36));
        Set("CfRailTranslucentBrush", Shade(.36), 189);
        Set("CfSurfaceBrush", surface);
        Set("CfSurfaceTranslucentBrush", surface, 194);
        Set("CfSurfaceHoverBrush", Tint(.10));
        Set("CfSurfaceRaisedBrush", Tint(.055));
        Set("CfSurfaceRaisedHoverBrush", Tint(.16));
        Set("CfInputBrush", Shade(.48));
        Set("CfBorderBrush", Tint(.46));
        Set("CfCardBorderBrush", Tint(.31));
        Set("CfDividerBrush", Tint(.20));
        Set("CfEdgeBrush", Tint(.78));
        Set("CfGraphCanvasBrush", Shade(.38));
        Set("CfGraphNodeBorderBrush", Tint(.58));
        Set("CfTextBrush", Pearl(.88));
        Set("CfMutedTextBrush", AccentThemeResources.Blend(surface, Pearl(.65), .78));
        Set("CfPrimaryActionBrush", Pearl(.46));
        Set("CfPrimaryActionHoverBrush", Pearl(.75));
        Set("CfOnPrimaryActionBrush", Shade(.55));
    }

    private static void AddBrushes(ResourceDictionary resources, params (string Key, string Color)[] brushes)
    {
        foreach (var (key, color) in brushes)
        {
            resources[key] = new SolidColorBrush(Color.Parse(color));
        }
    }

    private static SolidColorBrush Brush(ResourceDictionary resources, string key) =>
        (SolidColorBrush)resources[key]!;

    private static void Alias(ResourceDictionary resources, string sourceKey, params string[] keys)
    {
        foreach (var key in keys)
        {
            resources[key] = resources[sourceKey];
        }
    }
}
