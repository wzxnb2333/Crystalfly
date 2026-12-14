using Crystalfly.Core.Configuration;
using Crystalfly.Core.Models;

namespace Crystalfly.App.Appearance;

// The order follows the two title screens. Each local scene has its own window,
// card and highlight colours, independent of the user's accent override.
internal sealed record GameMenuStyle(UiTheme Theme, GameId Game, string Window, string Surface, string Accent)
{
    internal static IReadOnlyList<GameMenuStyle> Additional { get; } =
    [
        new(UiTheme.HollowKnightClassic, GameId.HollowKnight, "#090D1A", "#182337", "#ACD0FF"),
        new(UiTheme.HiddenDreams, GameId.HollowKnight, "#130E20", "#2B203A", "#E7A8EF"),
        new(UiTheme.GrimmTroupe, GameId.HollowKnight, "#15080E", "#31171F", "#FF8585"),
        new(UiTheme.Lifeblood, GameId.HollowKnight, "#040F21", "#102741", "#65C4F9"),
        new(UiTheme.Godmaster, GameId.HollowKnight, "#17110D", "#30251E", "#FFD399"),
        new(UiTheme.Infected, GameId.HollowKnight, "#160D0A", "#321F18", "#FF993D"),
        new(UiTheme.Void, GameId.HollowKnight, "#050509", "#17181F", "#BDBDC5"),
        new(UiTheme.SteelSoul, GameId.HollowKnight, "#101219", "#242933", "#E4E6ED"),
        new(UiTheme.EternalOrdeal, GameId.HollowKnight, "#131108", "#2C271A", "#E2BA68"),
        new(UiTheme.SilksongSong, GameId.Silksong, "#130F0A", "#2A2115", "#EDC780"),
        new(UiTheme.SilksongCradle, GameId.Silksong, "#10131E", "#21263D", "#BBC8EF"),
        new(UiTheme.SilksongAbyss, GameId.Silksong, "#080A10", "#151C2D", "#ABB4C8"),
        new(UiTheme.SilksongCursed, GameId.Silksong, "#080F0F", "#182924", "#B6D6AC"),
        new(UiTheme.SilksongSurface, GameId.Silksong, "#0A1220", "#192B40", "#92C6EC"),
        new(UiTheme.SilksongSteel, GameId.Silksong, "#111114", "#26252B", "#D1CFD3")
    ];

    internal static GameMenuStyle? Find(UiTheme theme) => Additional.FirstOrDefault(style => style.Theme == theme);
}
