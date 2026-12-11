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
        UiTheme.Silksong => GameId.Silksong,
        _ => null
    };

    internal static string? BundledAssetDirectory(GameId game) => game switch
    {
        GameId.HollowKnight => HollowKnightBundledAssetDirectory,
        GameId.Silksong => SilksongBundledAssetDirectory,
        _ => null
    };

    internal static string[] SearchRoots(CrystalflySettings settings, InstanceRecord? selected, GameId game) => [];

    internal static async Task<GameMenuScene?> LoadAsync(
        GameId game, string[] roots, string cache, GameMenuScene? current, CancellationToken token)
    {
        if (BundledAssetDirectory(game) is not { } bundled) return null;
        token.ThrowIfCancellationRequested();
        if (current?.Game == game && string.Equals(current.CachePath, bundled, StringComparison.Ordinal)) return current;
        return await Task.Run(() => GameMenuScene.LoadBundled(game, bundled, token), token).ConfigureAwait(false);
    }

    // Game versions and mods can use Unity formats that this optional reader cannot decode.
    internal static bool IsArtworkFailure(Exception error) =>
        error is not (OperationCanceledException or OutOfMemoryException or AccessViolationException);
}
