using Avalonia.Media;
using Crystalfly.App.Appearance;
using Crystalfly.Core.Configuration;
using Crystalfly.Core.Models;

namespace Crystalfly.App.ViewModels;

public sealed record ThemeOption(UiTheme Value, string Name, string? GameName = null)
{
    public bool IsHollowKnight => GameMenuArtwork.GameFor(Value) == GameId.HollowKnight;
    public bool IsSilksong => GameMenuArtwork.GameFor(Value) == GameId.Silksong;
    public string Description => GameName is null || Name == GameName ? Name : $"{GameName} · {Name}";
    public IBrush Swatch { get; } = CreateSwatch(Value);

    // Swatches never load the underlying game artwork when the selector opens.
    private static IBrush CreateSwatch(UiTheme theme)
    {
        var (surface, highlight) = theme switch
        {
            UiTheme.System => ("#192234", "#F3F5F9"),
            UiTheme.Light => ("#C3CFDE", "#FFFFFF"),
            UiTheme.Dark => ("#0A0C11", "#4C5563"),
            UiTheme.Amethyst => ("#211D35", "#CC90D0"),
            UiTheme.HollowKnight => ("#142232", "#9CBAD6"),
            UiTheme.Silksong => ("#2C1820", "#DBC9AF"),
            UiTheme.SeaOfSorrow => ("#112633", "#87D6D4"),
            _ when GameMenuStyle.Find(theme) is { } style => (style.Surface, style.Accent),
            _ => throw new ArgumentOutOfRangeException(nameof(theme))
        };
        return new LinearGradientBrush
        {
            StartPoint = Avalonia.RelativePoint.TopLeft,
            EndPoint = Avalonia.RelativePoint.BottomRight,
            GradientStops = [new(Color.Parse(surface), .35), new(Color.Parse(highlight), 1)]
        };
    }
}
