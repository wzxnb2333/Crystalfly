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
        _ => null
    };

    internal static string[] SearchRoots(CrystalflySettings settings, InstanceRecord? selected)
    {
        if (settings.Theme != UiTheme.SeaOfSorrow) return [];
        // Capture only registered locations on the UI thread. Resolve the atlas on the worker.
        return new[]
        {
            selected?.GameId == GameId.Silksong ? selected.RootPath : null,
            settings.SelectedGameId == GameId.Silksong ? settings.VersionRoot : null,
            settings.GameWorkspaces.FirstOrDefault(w => w.GameId == GameId.Silksong)?.VersionRoot
        }.Concat(settings.GameDirectories.Where(d => d.GameId == GameId.Silksong).Select(d => d.Path))
            .OfType<string>().Where(Path.IsPathFullyQualified).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static Task<GameMenuScene> LoadAsync(UiTheme theme, string[] roots, CancellationToken token) =>
        Task.Run(() => theme switch
        {
            UiTheme.HollowKnight => GameMenuScene.LoadBundled(GameId.HollowKnight, HollowKnightBundledAssetDirectory, token),
            UiTheme.Silksong => GameMenuScene.LoadBundled(GameId.Silksong, SilksongBundledAssetDirectory, token),
            UiTheme.SeaOfSorrow => GameMenuScene.LoadSeaOfSorrow(roots, token),
            _ => throw new ArgumentOutOfRangeException(nameof(theme))
        }, token);

    // Game versions and mods can use Unity formats that this optional reader cannot decode.
    internal static bool IsArtworkFailure(Exception error) =>
        error is not (OperationCanceledException or OutOfMemoryException or AccessViolationException);
}
