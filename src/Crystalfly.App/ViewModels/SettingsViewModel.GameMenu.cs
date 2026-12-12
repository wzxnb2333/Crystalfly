using CommunityToolkit.Mvvm.ComponentModel;
using Crystalfly.App.Appearance;
using Crystalfly.Core.Configuration;

namespace Crystalfly.App.ViewModels;

public sealed partial class SettingsViewModel
{
    private Task gameMenuLoad = Task.CompletedTask;
    private CancellationTokenSource? gameMenuCancellation;
    private UiTheme? requestedGameMenu;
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
        var theme = settings.Theme;
        if (GameMenuArtwork.GameFor(theme) is null || HasActiveBackgroundImage || dependencies.LifetimeCancellation.IsCancellationRequested)
        {
            gameMenuCancellation?.Cancel();
            requestedGameMenu = null;
            ReplaceGameMenu(null);
            IsGameMenuUnavailable = false;
            return;
        }

        // Hornet and Sea of Sorrow share a game ID, but have different art and animation.
        var roots = GameMenuArtwork.SearchRoots(settings, dependencies.GetSelectedInstance()?.Record);
        if (requestedGameMenu == theme && gameMenuRoots.SequenceEqual(roots, StringComparer.OrdinalIgnoreCase)
            && (!gameMenuLoad.IsCompleted || ActiveGameMenu is { Foreground: not null })) return;

        gameMenuCancellation?.Cancel();
        if (requestedGameMenu != theme)
        {
            ReplaceGameMenu(null);
            IsGameMenuUnavailable = false;
        }
        gameMenuRoots = roots;
        requestedGameMenu = theme;
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(dependencies.LifetimeCancellation);
        gameMenuCancellation = cancellation;
        gameMenuLoad = LoadGameMenuAsync(gameMenuLoad, theme, roots, cancellation);
    }

    private async Task LoadGameMenuAsync(Task previous, UiTheme theme, string[] roots, CancellationTokenSource cancellation)
    {
        GameMenuScene? loaded = null;
        try
        {
            await previous;
            cancellation.Token.ThrowIfCancellationRequested();
            loaded = await GameMenuArtwork.LoadAsync(theme, roots, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            ReplaceGameMenu(loaded);
            IsGameMenuUnavailable = loaded.IsSeaOfSorrow && loaded.Foreground is null;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            loaded?.Dispose();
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
