using Crystalfly.Core.Configuration;
using Crystalfly.Core.Models;

namespace Crystalfly.App.Appearance;

internal static class GameMenuArtwork
{
    internal const string HollowKnightBundledAssetDirectory = "avares://Crystalfly.App/Assets/hollowknight-menu/";
    internal const string SilksongBundledAssetDirectory = "avares://Crystalfly.App/Assets/silksong-menu/";

    internal static GameId? GameFor(UiTheme theme) => theme switch
    {
        UiTheme.HollowKnight => GameId.HollowKnight,
        UiTheme.Silksong or UiTheme.SeaOfSorrow => GameId.Silksong,
        _ => GameMenuStyle.Find(theme)?.Game
    };

    internal static string[] SearchRoots(CrystalflySettings settings, InstanceRecord? selected)
    {
        if (settings.Theme is UiTheme.HollowKnight or UiTheme.Silksong || GameFor(settings.Theme) is not { } game)
            return [];
        // A global theme need not change when switching instances within a registered library.
        var roots = new[]
        {
            settings.SelectedGameId == game ? settings.VersionRoot : null,
            settings.GameWorkspaces.FirstOrDefault(w => w.GameId == game)?.VersionRoot
        }.Concat(settings.GameDirectories.Where(d => d.GameId == game).Select(d => d.Path))
            .OfType<string>().Where(Path.IsPathFullyQualified).Select(Path.TrimEndingDirectorySeparator)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (selected?.GameId == game && Path.IsPathFullyQualified(selected.RootPath))
        {
            var path = Path.TrimEndingDirectorySeparator(selected.RootPath);
            if (!roots.Contains(path, StringComparer.OrdinalIgnoreCase)
                && !roots.Contains(Path.GetDirectoryName(path), StringComparer.OrdinalIgnoreCase))
                roots.Insert(0, path);
        }
        return roots.ToArray();
    }

    internal static Task<GameMenuScene> LoadAsync(UiTheme theme, string[] roots, CancellationToken token) =>
        Task.Run(() => theme switch
        {
            UiTheme.HollowKnight => GameMenuScene.LoadBundled(GameId.HollowKnight, HollowKnightBundledAssetDirectory, token),
            UiTheme.Silksong => GameMenuScene.LoadBundled(GameId.Silksong, SilksongBundledAssetDirectory, token),
            UiTheme.SeaOfSorrow => GameMenuScene.LoadSeaOfSorrow(roots, token),
            _ when GameFor(theme) == GameId.HollowKnight => GameMenuScene.LoadHollowKnightStyle(theme, roots, token),
            _ when GameFor(theme) == GameId.Silksong => GameMenuScene.LoadSilksongStyle(theme, roots, token),
            _ => throw new ArgumentOutOfRangeException(nameof(theme))
        }, token);

    // Game versions and mods can use Unity formats that this optional reader cannot decode.
    internal static bool IsArtworkFailure(Exception error) =>
        error is not (OperationCanceledException or OutOfMemoryException or AccessViolationException);
}
