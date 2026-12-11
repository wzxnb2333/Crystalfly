using CommunityToolkit.Mvvm.ComponentModel;
using Crystalfly.App.Appearance;
using Crystalfly.Core.Models;

namespace Crystalfly.App.ViewModels;

public sealed partial class SettingsViewModel
{
    private Task gameMenuLoad = Task.CompletedTask;
    private CancellationTokenSource? gameMenuCancellation;
    private GameId? requestedGameMenu;
    private string[] gameMenuRoots = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasWindowBackground))]
    public partial GameMenuScene? ActiveGameMenu { get; private set; }

    [ObservableProperty]
    public partial bool IsGameMenuUnavailable { get; private set; }

    public bool HasWindowBackground => HasActiveBackgroundImage || ActiveGameMenu is not null || ShowAmethystBackground;

    internal void RefreshGameMenu()
    {
        var settings = dependencies.GetSettings();
        var game = GameMenuArtwork.GameFor(settings.Theme);
        if (game is null || HasActiveBackgroundImage || dependencies.LifetimeCancellation.IsCancellationRequested)
        {
            gameMenuCancellation?.Cancel();
            requestedGameMenu = null;
            ReplaceGameMenu(null);
            IsGameMenuUnavailable = false;
            return;
        }

        if (GameMenuArtwork.BundledAssetDirectory(game.Value) is { } bundled
            && ActiveGameMenu?.Game == game
            && string.Equals(ActiveGameMenu.CachePath, bundled, StringComparison.Ordinal)
            && gameMenuLoad.IsCompleted)
        {
            IsGameMenuUnavailable = false;
            return;
        }

        var roots = GameMenuArtwork.SearchRoots(settings, dependencies.GetSelectedInstance()?.Record, game.Value);
        if (!gameMenuLoad.IsCompleted && requestedGameMenu == game
            && gameMenuRoots.SequenceEqual(roots, StringComparer.OrdinalIgnoreCase)) return;

        gameMenuCancellation?.Cancel();
        if (requestedGameMenu != game)
        {
            ReplaceGameMenu(null);
            IsGameMenuUnavailable = false;
        }
        gameMenuRoots = roots;
        requestedGameMenu = game;
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(dependencies.LifetimeCancellation);
        gameMenuCancellation = cancellation;
        gameMenuLoad = LoadGameMenuAsync(gameMenuLoad, game.Value, roots, cancellation);
    }

    private async Task LoadGameMenuAsync(Task previous, GameId game, string[] roots, CancellationTokenSource cancellation)
    {
        var current = ActiveGameMenu;
        GameMenuScene? loaded = null;
        try
        {
            await previous;
            cancellation.Token.ThrowIfCancellationRequested();
            loaded = await GameMenuArtwork.LoadAsync(game, roots, Path.Combine(GlobalAppearanceDirectory, "menu-scenes"),
                current, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            ReplaceGameMenu(loaded);
            IsGameMenuUnavailable = loaded is null;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            if (!ReferenceEquals(loaded, current)) loaded?.Dispose();
        }
        finally
        {
            if (ReferenceEquals(gameMenuCancellation, cancellation)) gameMenuCancellation = null;
            cancellation.Dispose();
        }
    }

    private void ReplaceGameMenu(GameMenuScene? next)
    {
        var previous = ActiveGameMenu;
        if (ReferenceEquals(previous, next)) return;
        ActiveGameMenu = next;
        previous?.Dispose();
    }
}
