using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Crystalfly.Core.Configuration;
using Crystalfly.Core.Serialization;
using Crystalfly.Core.Speedrun;

namespace Crystalfly.App.ViewModels;

public partial class MainViewModel
{
    private readonly SpeedrunComClient speedrunComClient;
    private CancellationTokenSource? speedrunLeaderboardLoadCancellation;
    private Task speedrunLeaderboardLoadTask = Task.CompletedTask;
    private Task speedrunActivityRefreshLoopTask = Task.CompletedTask;
    private long speedrunLeaderboardLoadGeneration;
    private DateTimeOffset? speedrunActivityLastLoadedAt;
    private DateTimeOffset? speedrunActivityFetchedAt;
    private int speedrunActivityFailureCount;
    private IReadOnlyList<SpeedrunDataStatus> speedrunActivityStatuses = [];
    private bool speedrunActivityShowLoading;
    private bool speedrunActivityStatusCleared;
    private bool speedrunActivityUnavailable;
    private string? speedrunActivityErrorOverride;
    private bool speedrunActivityLoadStarted;
    private static readonly TimeSpan SpeedrunActivityCacheLifetime = TimeSpan.FromMinutes(15);
    private static TimeSpan SpeedrunActivityRefreshInterval = TimeSpan.FromMinutes(15);

    public SpeedrunLeaderboardViewModel Leaderboard { get; }
    public ObservableCollection<SpeedrunActivityItemViewModel> SpeedrunActivities { get; } = new BatchObservableCollection<SpeedrunActivityItemViewModel>();
    public ObservableCollection<SpeedrunActivityItemViewModel> VisibleSpeedrunActivities { get; } = new BatchObservableCollection<SpeedrunActivityItemViewModel>();
    public ObservableCollection<LiveSplitFavoriteItemViewModel> LiveSplitFavorites { get; } = [];
    public bool HasLiveSplitFavorites => LiveSplitFavorites.Count > 0;

    public bool TryAddLiveSplitFavorite(string path)
    {
        if (!LiveSplitFavoritePathPolicy.TryNormalizeExistingFile(path, out var normalized))
        {
            return false;
        }

        if (settings.LiveSplitFavoritePaths.Contains(normalized, StringComparer.OrdinalIgnoreCase))
        {
            return true;
        }

        settings = settings with
        {
            LiveSplitFavoritePaths = settings.LiveSplitFavoritePaths.Append(normalized).ToArray()
        };
        LiveSplitFavorites.Add(new(normalized));
        OnPropertyChanged(nameof(HasLiveSplitFavorites));
        _ = QueueSettingsSave();
        return true;
    }

    public bool RemoveLiveSplitFavorite(string path)
    {
        string normalized;
        try
        {
            normalized = Path.GetFullPath(path.Trim());
        }
        catch (Exception exception) when (exception is ArgumentException
            or IOException
            or NotSupportedException)
        {
            return false;
        }

        var existing = settings.LiveSplitFavoritePaths.FirstOrDefault(
            favorite => string.Equals(favorite, normalized, StringComparison.OrdinalIgnoreCase));
        if (existing is null)
        {
            return false;
        }

        settings = settings with
        {
            LiveSplitFavoritePaths = settings.LiveSplitFavoritePaths
                .Where(favorite => !string.Equals(favorite, existing, StringComparison.OrdinalIgnoreCase))
                .ToArray()
        };
        var item = LiveSplitFavorites.FirstOrDefault(
            favorite => string.Equals(favorite.Path, existing, StringComparison.OrdinalIgnoreCase));
        if (item is not null)
        {
            LiveSplitFavorites.Remove(item);
        }
        OnPropertyChanged(nameof(HasLiveSplitFavorites));
        _ = QueueSettingsSave();
        return true;
    }

    private void LoadLiveSplitFavorites()
    {
        LiveSplitFavorites.Clear();
        foreach (var path in settings.LiveSplitFavoritePaths)
        {
            LiveSplitFavorites.Add(new(path));
        }
        OnPropertyChanged(nameof(HasLiveSplitFavorites));
    }

    public bool IsSpeedrunEnvironmentTab => CurrentSpeedrunTab == "Environment";
    public bool IsSpeedrunActivityTab => CurrentSpeedrunTab == "Activity";
    public bool IsSpeedrunActivityFilterAll => SpeedrunActivityFilter == "All";
    public bool IsSpeedrunActivityFilterHollowKnight => SpeedrunActivityFilter == "HollowKnight";
    public bool IsSpeedrunActivityFilterHollowKnightExtensions => SpeedrunActivityFilter == "HollowKnightExtensions";
    public bool IsSpeedrunActivityFilterSilksong => SpeedrunActivityFilter == "Silksong";
    public bool IsSpeedrunActivityFilterSilksongExtensions => SpeedrunActivityFilter == "SilksongExtensions";
    public bool HasSpeedrunActivities => VisibleSpeedrunActivities.Count > 0;
    public bool ShowSpeedrunActivityEmptyState => !HasSpeedrunActivities;
    public bool HasSpeedrunActivityError => !string.IsNullOrWhiteSpace(SpeedrunActivityError);
    public string SpeedrunActivityEmptyText => Loc[!string.IsNullOrWhiteSpace(SpeedrunActivitySearch)
        ? "SpeedrunActivityNoMatch" : IsSpeedrunActivityLoading ? "SpeedrunActivityFirstCheck" : "SpeedrunActivityEmpty"];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SpeedrunActivityEmptyText))]
    public partial string SpeedrunActivitySearch { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSpeedrunEnvironmentTab))]
    [NotifyPropertyChangedFor(nameof(IsSpeedrunActivityTab))]
    public partial string CurrentSpeedrunTab { get; set; } = "Environment";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSpeedrunActivityFilterAll))]
    [NotifyPropertyChangedFor(nameof(IsSpeedrunActivityFilterHollowKnight))]
    [NotifyPropertyChangedFor(nameof(IsSpeedrunActivityFilterHollowKnightExtensions))]
    [NotifyPropertyChangedFor(nameof(IsSpeedrunActivityFilterSilksong))]
    [NotifyPropertyChangedFor(nameof(IsSpeedrunActivityFilterSilksongExtensions))]
    public partial string SpeedrunActivityFilter { get; set; } = "All";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SpeedrunActivityEmptyText))]
    public partial bool IsSpeedrunActivityLoading { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSpeedrunActivityError))]
    public partial string? SpeedrunActivityError { get; set; }

    [ObservableProperty]
    public partial string SpeedrunActivityStatus { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SpeedrunActivityUpdatedAt { get; set; } = string.Empty;

    partial void OnCurrentPageChanged(string value)
    {
        RefreshSaveGallery();
        if (value == "Versions") _ = Instances.RefreshStorageUsageAsync();
        if (value == "Settings") EnsureUpdatesReleaseNotesVisible();
        if (value == "Speedrun" && IsSpeedrunActivityTab)
        {
            EnsureSpeedrunActivityLoaded();
        }
    }

    partial void OnCurrentSpeedrunTabChanged(string value)
    {
        if (value == "Activity")
        {
            EnsureSpeedrunActivityLoaded();
        }
    }

    partial void OnSpeedrunActivityFilterChanged(string value)
    {
        ApplySpeedrunActivityFilter();
        Leaderboard.SetFilter(ActivityGame);
    }

    partial void OnSpeedrunActivitySearchChanged(string value) => ApplySpeedrunActivityFilter();

    [RelayCommand]
    private void RefreshSpeedrunBoard()
    {
        if (Leaderboard.SelectedBoard is not null) Leaderboard.Refresh();
        else if (!Leaderboard.IsCatalogLoading) _ = BeginSpeedrunActivityLoad(forceRefresh: true);
    }

    [RelayCommand]
    private Task RefreshSpeedrunActivityAsync() => BeginSpeedrunActivityLoad(forceRefresh: true);

    [RelayCommand]
    private void SelectSpeedrunActivityFilter(string? filter)
    {
        if (filter is "All" or "HollowKnight" or "HollowKnightExtensions" or "Silksong" or "SilksongExtensions")
        {
            SpeedrunActivityFilter = filter;
        }
    }

    [RelayCommand]
    private void SelectSpeedrunTab(string? tab)
    {
        if (tab is "Environment" or "Activity")
        {
            CurrentSpeedrunTab = tab;
        }
    }

    [RelayCommand]
    private void DismissSpeedrunReminder() => SpeedrunReminderText = string.Empty;

    private Task BeginSpeedrunActivityLoad(bool forceRefresh, bool showLoading = true) =>
        speedrunLeaderboardLoadTask = LoadSpeedrunActivityAsync(forceRefresh, showLoading);

    private void EnsureSpeedrunActivityLoaded()
    {
        if (IsSpeedrunActivityLoading || (speedrunActivityLastLoadedAt is { } lastLoaded
            && speedrunComClient.UtcNow - lastLoaded < SpeedrunActivityCacheLifetime))
        {
            return;
        }

        bool firstLoad = speedrunActivityLastLoadedAt is null;
        _ = BeginSpeedrunActivityLoad(forceRefresh: !firstLoad, showLoading: firstLoad);
    }

    internal Task StartSpeedrunActivityRefreshLoop() =>
        speedrunActivityRefreshLoopTask = SpeedrunActivityRefreshLoopAsync();

    private async Task SpeedrunActivityRefreshLoopAsync()
    {
        try
        {
            while (!lifetimeCancellation.IsCancellationRequested)
            {
                await Task.Delay(SpeedrunActivityRefreshInterval, lifetimeCancellation.Token);
                if (lifetimeCancellation.IsCancellationRequested)
                {
                    break;
                }

                try
                {
                    if (!IsSpeedrunActivityLoading)
                    {
                        await BeginSpeedrunActivityLoad(forceRefresh: true, showLoading: false);
                    }
                }
                catch (OperationCanceledException) when (!lifetimeCancellation.IsCancellationRequested)
                {
                    SpeedrunActivityError = Loc["SpeedrunActivityUnavailable"];
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    SpeedrunActivityError = speedrunActivityErrorOverride = Loc.ErrorMessageFor(exception);
                }
            }
        }
        catch (OperationCanceledException) when (lifetimeCancellation.IsCancellationRequested)
        {
        }
    }

    private async Task LoadSpeedrunActivityAsync(bool forceRefresh, bool showLoading)
    {
        Task previousLoad = speedrunLeaderboardLoadTask;
        long generation = Interlocked.Increment(ref speedrunLeaderboardLoadGeneration);
        var replacement = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref speedrunLeaderboardLoadCancellation, replacement);
        previous?.Cancel();
        previous?.Dispose();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            lifetimeCancellation.Token,
            replacement.Token);
        CancellationToken cancellationToken = linked.Token;
        IsSpeedrunActivityLoading = true;
        Leaderboard.IsCatalogLoading = true;
        speedrunActivityLoadStarted = true;
        speedrunActivityShowLoading = showLoading;
        speedrunActivityStatusCleared = !showLoading;
        speedrunActivityUnavailable = false;
        // A background retry shouldn't clear a failure until new results have arrived.
        if (showLoading)
        {
            speedrunActivityErrorOverride = null;
            speedrunActivityFailureCount = 0;
        }
        UpdateSpeedrunActivityTexts();

        try
        {
            if (!previousLoad.IsCompleted)
            {
                // A manual refresh may replace a writer already committing the previous baseline.
                await previousLoad.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
            }
            SpeedrunActivityDocument document = await Task.Run(
                () => ReadSpeedrunActivityDocumentAsync(cancellationToken), cancellationToken);
            if (!IsCurrentSpeedrunActivityLoad(generation))
            {
                return;
            }
            Leaderboard.SetBaselines(document.Boards);
            if (SpeedrunActivities.Count == 0 && document.Activities.Count > 0)
            {
                ShowSpeedrunActivityEntries(document.Activities);
                speedrunActivityStatuses = [SpeedrunDataStatus.Cached];
                speedrunActivityFetchedAt = document.Boards.Values.MaxBy(board => board.LastSuccessfulCheck)?.LastSuccessfulCheck;
                speedrunActivityShowLoading = false;
                speedrunActivityStatusCleared = false;
                UpdateSpeedrunActivityTexts();
            }
            // Publish the catalog in filter order before the much longer podium scan.
            var catalogs = await Task.Run(() => Task.WhenAll(SpeedrunLeaderboardViewModel.Games.Select(
                game => speedrunComClient.GetBoardsAsync(game, forceRefresh, cancellationToken))), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsCurrentSpeedrunActivityLoad(generation)) return;
            Leaderboard.SetCatalogs(catalogs);
            Leaderboard.IsCatalogLoading = false;
            var refresh = await Task.Run(
                () => RefreshSpeedrunBoardsAsync(document, catalogs, forceRefresh, cancellationToken), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsCurrentSpeedrunActivityLoad(generation))
            {
                return;
            }
            speedrunActivityStatuses = refresh.Statuses;
            speedrunActivityFailureCount = refresh.FailureCount;
            speedrunActivityFetchedAt = refresh.FetchedAt;
            speedrunActivityShowLoading = false;
            speedrunActivityStatusCleared = false;
            speedrunActivityUnavailable = false;
            speedrunActivityErrorOverride = null;
            UpdateSpeedrunActivityTexts();
            Leaderboard.SetBaselines(refresh.Detection.Document.Boards);
            ShowSpeedrunActivityEntries(refresh.Detection.Document.Activities);
            speedrunActivityLastLoadedAt = speedrunComClient.UtcNow;

            if (CurrentPage == "Speedrun")
            {
                foreach (SpeedrunActivityEntry activity in refresh.Detection.NewActivities)
                {
                    NotifyToast(ActivityToastText(activity));
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            if (!IsCurrentSpeedrunActivityLoad(generation)) return;
            speedrunActivityUnavailable = true;
            speedrunActivityErrorOverride = Loc.ErrorMessageFor(exception);
            speedrunActivityShowLoading = false;
            speedrunActivityStatusCleared = false;
            UpdateSpeedrunActivityTexts();
        }
        finally
        {
            if (IsCurrentSpeedrunActivityLoad(generation))
            {
                Leaderboard.IsCatalogLoading = false;
                IsSpeedrunActivityLoading = false;
                OnPropertyChanged(nameof(ShowSpeedrunActivityEmptyState));
            }
        }
    }

    private sealed record SpeedrunBoardRefresh(
        SpeedrunActivityDetectionResult Detection, IReadOnlyList<SpeedrunDataStatus> Statuses,
        int FailureCount, DateTimeOffset? FetchedAt);

    private async Task<SpeedrunBoardRefresh> RefreshSpeedrunBoardsAsync(
        SpeedrunActivityDocument document,
        IReadOnlyList<SpeedrunDataResult<IReadOnlyList<SpeedrunBoardDescriptor>>> catalogs,
        bool forceRefresh, CancellationToken cancellationToken)
    {
        var successful = new List<SpeedrunBoardSnapshot>();
        var statuses = new List<SpeedrunDataStatus>();
        int failureCount = 0;
        DateTimeOffset? fetchedAt = null;
        var options = new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = cancellationToken };
        foreach (var boards in catalogs)
        {
            statuses.Add(boards.Status);
            fetchedAt = Latest(fetchedAt, boards.FetchedAt);
            if (boards.Data is null)
            {
                failureCount++;
                continue;
            }
            await Parallel.ForEachAsync(boards.Data, options, async (board, token) =>
            {
                var podium = await speedrunComClient.GetPodiumAsync(board, forceRefresh, token);
                lock (successful)
                {
                    statuses.Add(podium.Status);
                    fetchedAt = Latest(fetchedAt, podium.FetchedAt);
                    if (podium.Data is null || podium.IsStale) failureCount++;
                    else if (podium.Status == SpeedrunDataStatus.Remote || !document.Boards.ContainsKey(board.Key))
                        successful.Add(podium.Data);
                }
            });
        }
        cancellationToken.ThrowIfCancellationRequested();
        var detection = SpeedrunActivityDetector.Apply(document, successful, speedrunComClient.UtcNow);
        await AtomicJsonStore.WriteAsync(SpeedrunActivityPath, detection.Document, cancellationToken);
        return new(detection, statuses, failureCount, fetchedAt);
    }

    private void ShowSpeedrunActivityEntries(IReadOnlyList<SpeedrunActivityEntry> entries)
    {
        if (SpeedrunActivities.Select(item => item.Entry).SequenceEqual(entries)) return;
        Replace(SpeedrunActivities, entries.Select(ProjectActivity));
        ApplySpeedrunActivityFilter();
    }

    // Re-renders the activity status line, error, checked-at text and the activity
    // items after the application language switches, using the state captured by the
    // last board load.
    internal void RefreshSpeedrunActivityLocalization()
    {
        Leaderboard.RefreshLanguage();
        OnPropertyChanged(nameof(SpeedrunActivityEmptyText));
        if (!speedrunActivityLoadStarted)
        {
            return;
        }
        UpdateSpeedrunActivityTexts();
        // Materialize before Replace: Replace clears the target collection first, so a
        // lazy enumeration over it would observe the already-cleared collection.
        var items = SpeedrunActivities.Select(item => ProjectActivity(item.Entry)).ToArray();
        Replace(SpeedrunActivities, items);
        ApplySpeedrunActivityFilter();
    }

    private void UpdateSpeedrunActivityTexts()
    {
        if (speedrunActivityShowLoading)
        {
            SpeedrunActivityStatus = Loc["SpeedrunActivityLoading"];
        }
        else if (speedrunActivityStatusCleared)
        {
            SpeedrunActivityStatus = string.Empty;
        }
        else if (speedrunActivityUnavailable)
        {
            SpeedrunActivityStatus = Loc["SpeedrunActivityUnavailable"];
        }
        else if (speedrunActivityStatuses.Count > 0
            && speedrunActivityStatuses.All(status => status == SpeedrunDataStatus.Offline))
        {
            SpeedrunActivityStatus = Loc["OfflineMode"];
        }
        else if (speedrunActivityStatuses.Any(status => status == SpeedrunDataStatus.Cached))
        {
            SpeedrunActivityStatus = Loc["SpeedrunActivityCached"];
        }
        else
        {
            SpeedrunActivityStatus = Loc["SpeedrunActivityReady"];
        }
        SpeedrunActivityError = speedrunActivityErrorOverride
            ?? (speedrunActivityFailureCount > 0
                ? string.Format(
                    CultureInfo.CurrentCulture,
                    Loc["SpeedrunActivityPartialFailure"],
                    speedrunActivityFailureCount)
                : null);
        SpeedrunActivityUpdatedAt = speedrunActivityFetchedAt is { } fetchedAt
            ? string.Format(
                CultureInfo.CurrentCulture,
                Loc["SpeedrunActivityUpdatedAt"],
                fetchedAt.ToLocalTime().ToString("g", CultureInfo.CurrentCulture))
            : string.Empty;
    }

    private string ActivityToastText(SpeedrunActivityEntry activity) => string.Format(
        CultureInfo.CurrentCulture,
        Loc[activity.Kind switch
        {
            SpeedrunActivityKind.WorldRecord => "SpeedrunActivityToastWorldRecord",
            SpeedrunActivityKind.TiedWorldRecord => "SpeedrunActivityToastTiedWorldRecord",
            SpeedrunActivityKind.SecondPlace => "SpeedrunActivityToastSecond",
            _ => "SpeedrunActivityToastThird"
        }],
        activity.Run.PlayerName,
        ActivityBoardName(activity),
        activity.Run.DisplayTime);

    private SpeedrunActivityItemViewModel ProjectActivity(SpeedrunActivityEntry activity) => new(
        activity,
        Loc[activity.Kind switch
        {
            SpeedrunActivityKind.WorldRecord => "SpeedrunActivityWorldRecord",
            SpeedrunActivityKind.TiedWorldRecord => "SpeedrunActivityTiedWorldRecord",
            SpeedrunActivityKind.SecondPlace => "SpeedrunActivitySecond",
            _ => "SpeedrunActivityThird"
        }],
        ActivityBoardName(activity));

    private string ActivityBoardName(SpeedrunActivityEntry activity)
    {
        var game = SpeedrunGameCatalog.GetBaseGame(activity.Board.Game);
        var extension = game == activity.Board.Game ? string.Empty : $" · {Loc["SpeedrunCategoryExtensions"]}";
        return $"{Loc[game == SpeedrunGame.HollowKnight ? "SpeedrunGameHollowKnight" : "SpeedrunGameSilksong"]}{extension} · {activity.Board.DisplayName}";
    }

    private SpeedrunGame? ActivityGame => SpeedrunActivityFilter switch
    {
        "All" => null,
        "HollowKnightExtensions" => SpeedrunGame.HollowKnightExtensions,
        "Silksong" => SpeedrunGame.Silksong,
        "SilksongExtensions" => SpeedrunGame.SilksongExtensions,
        _ => SpeedrunGame.HollowKnight
    };

    private void ApplySpeedrunActivityFilter()
    {
        var game = ActivityGame;
        var search = SpeedrunActivitySearch?.Trim() ?? string.Empty;
        Replace(VisibleSpeedrunActivities, SpeedrunActivities.Where(item =>
            (game is null || item.Entry.Board.Game == game) &&
            (item.Run.PlayerName.Contains(search, StringComparison.OrdinalIgnoreCase)
                || item.BoardName.Contains(search, StringComparison.OrdinalIgnoreCase))));
        OnPropertyChanged(nameof(HasSpeedrunActivities));
        OnPropertyChanged(nameof(ShowSpeedrunActivityEmptyState));
    }

    private async Task<SpeedrunActivityDocument> ReadSpeedrunActivityDocumentAsync(CancellationToken cancellationToken)
    {
        try
        {
            SpeedrunActivityDocument document = await AtomicJsonStore.ReadAsync<SpeedrunActivityDocument>(
                SpeedrunActivityPath,
                cancellationToken);
            return document.SchemaVersion == 1 ? document : new();
        }
        catch (Exception exception) when (exception is FileNotFoundException
            or DirectoryNotFoundException
            or IOException
            or UnauthorizedAccessException
            or System.Text.Json.JsonException)
        {
            return new();
        }
    }

    private string SpeedrunActivityPath => Path.Combine(paths.ApplicationDataRoot, "speedrun-activity.json");

    private bool IsCurrentSpeedrunActivityLoad(long generation) =>
        generation == Volatile.Read(ref speedrunLeaderboardLoadGeneration);

    private static DateTimeOffset? Latest(DateTimeOffset? left, DateTimeOffset? right) =>
        left is null ? right : right is null || left >= right ? left : right;

    private static void Replace<T>(ObservableCollection<T> target, IEnumerable<T> values) =>
        target.ReplaceAll(values);
}

public sealed record SpeedrunActivityItemViewModel(
    SpeedrunActivityEntry Entry,
    string KindText,
    string BoardName)
{
    public string RunId => Entry.RunId;
    public SpeedrunPodiumEntry Run => Entry.Run;
    public bool IsWorldRecord => Entry.IsWorldRecord;
    public bool IsNewWorldRecord => Entry.Kind == SpeedrunActivityKind.WorldRecord;
    public bool IsSilksongGame => Entry.Board.Game is SpeedrunGame.Silksong or SpeedrunGame.SilksongExtensions;
    public string RankBadge => Entry.Kind switch
    {
        SpeedrunActivityKind.WorldRecord => "WR",
        SpeedrunActivityKind.TiedWorldRecord => "1st",
        SpeedrunActivityKind.SecondPlace => "2nd",
        _ => "3rd"
    };
    public string DisplayVerifiedAt => Entry.DisplayVerifiedAt;
}

public sealed record LiveSplitFavoriteItemViewModel(string Path)
{
    public string DisplayName => System.IO.Path.GetFileName(Path);
}
