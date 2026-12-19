using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Crystalfly.Core.Speedrun;

namespace Crystalfly.App.ViewModels;

public sealed record SpeedrunBoardOption(SpeedrunBoardDescriptor Board, string Source)
{
    public string Title => $"{Source} · {Board.CategoryName}";
    public string Variant => string.Join(" / ", Board.Subcategories.Select(x => x.ValueName)
        .Prepend(Board.LevelName).Where(value => !string.IsNullOrWhiteSpace(value)));
    public string FullName => $"{Source} · {Board.DisplayName}";
}

public sealed record SpeedrunStanding(SpeedrunPodiumEntry Run, bool IsSilksongGame, bool IsTiedFirst)
{
    public string RankBadge => Run.Place switch
    {
        1 => IsTiedFirst ? "1st" : "WR",
        2 => "2nd",
        3 => "3rd",
        _ => $"#{Run.Place}"
    };
    public bool IsWorldRecord => Run.Place == 1 && !IsTiedFirst;
    public string DisplayVerifiedAt => Run.VerifiedAt?.ToLocalTime().ToString("g", CultureInfo.CurrentCulture) ?? "—";
}

public sealed partial class SpeedrunLeaderboardViewModel(
    SpeedrunComClient client, LocalizationViewModel loc, CancellationToken lifetime) : ViewModelBase
{
    // Keep the same order as the five filters in the activity workspace.
    internal static readonly SpeedrunGame[] Games = [
        SpeedrunGame.HollowKnight, SpeedrunGame.HollowKnightExtensions,
        SpeedrunGame.Silksong, SpeedrunGame.SilksongExtensions];

    private readonly Dictionary<SpeedrunGame, IReadOnlyList<SpeedrunBoardDescriptor>> catalog = [];
    private IReadOnlyDictionary<string, SpeedrunBoardBaseline> baselines = new Dictionary<string, SpeedrunBoardBaseline>();
    private SpeedrunGame? filter;
    private bool updatingSelection;
    private CancellationTokenSource? request;
    private SpeedrunDataResult<SpeedrunBoardSnapshot>? response;
    private IReadOnlyList<SpeedrunPodiumEntry> runs = [];
    private bool podiumOnly;
    internal Task PendingLoad { get; private set; } = Task.CompletedTask;

    public BatchObservableCollection<SpeedrunBoardOption> Boards { get; } = [];
    public BatchObservableCollection<SpeedrunStanding> Standings { get; } = [];

    [ObservableProperty] public partial bool IsOpen { get; private set; }
    public bool ShowProgress => IsLoading || (IsCatalogLoading && SelectedBoard is null);
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowProgress))]
    public partial bool IsLoading { get; private set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowProgress))]
    public partial bool IsCatalogLoading { get; internal set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowProgress))]
    public partial SpeedrunBoardOption? SelectedBoard { get; set; }
    [ObservableProperty] public partial string BoardSearch { get; set; } = string.Empty;
    [ObservableProperty] public partial string RunnerSearch { get; set; } = string.Empty;
    [ObservableProperty] public partial string EmptyText { get; private set; } = string.Empty;
    [ObservableProperty] public partial string ResultCount { get; private set; } = string.Empty;
    [ObservableProperty] public partial string Status { get; private set; } = string.Empty;
    [ObservableProperty] public partial string UpdatedAt { get; private set; } = string.Empty;

    internal void SetBaselines(IReadOnlyDictionary<string, SpeedrunBoardBaseline> boards)
    {
        baselines = boards;
        if (catalog.Count != 0 || boards.Count == 0) return;
        foreach (var group in boards.Values.GroupBy(x => x.Board.Game))
            catalog[group.Key] = group.Select(x => x.Board).OrderBy(x => x.DisplayName).ToArray();
        FilterBoards();
    }

    internal void SetCatalogs(IReadOnlyList<SpeedrunDataResult<IReadOnlyList<SpeedrunBoardDescriptor>>> results)
    {
        // An unavailable source must not erase its cached categories.
        for (int i = 0; i < Games.Length; i++)
            if (results[i].Data is { } boards) catalog[Games[i]] = boards;
        FilterBoards();
    }

    internal void SetFilter(SpeedrunGame? game)
    {
        filter = game;
        FilterBoards();
    }

    [RelayCommand]
    private void Open(SpeedrunBoardDescriptor? board)
    {
        if (board is not null)
        {
            BoardSearch = RunnerSearch = string.Empty;
            var current = catalog.GetValueOrDefault(board.Game) ?? [];
            if (!current.Any(item => item.Key == board.Key)) catalog[board.Game] = [board, .. current];
        }
        IsOpen = true;
        FilterBoards(board?.Key);
        if (!IsLoading && response is { } previous && (previous.Data is null || previous.IsStale
            || client.UtcNow - previous.FetchedAt >= TimeSpan.FromMinutes(15)))
            Refresh();
    }

    [RelayCommand]
    private void Close()
    {
        IsOpen = false;
        CancelRequest();
    }

    partial void OnBoardSearchChanged(string value) => FilterBoards(debounce: true);
    partial void OnRunnerSearchChanged(string value) => FilterStandings();
    partial void OnIsCatalogLoadingChanged(bool value) => UpdateTexts();
    partial void OnSelectedBoardChanged(SpeedrunBoardOption? value)
    {
        if (!updatingSelection) StartQuery();
    }

    internal void RefreshLanguage()
    {
        FilterBoards();
        UpdateTexts();
    }

    private void FilterBoards(string? preferredKey = null, bool debounce = false)
    {
        if (!IsOpen) return;
        var oldKey = SelectedBoard?.Board.Key;
        preferredKey ??= oldKey;
        var terms = (BoardSearch ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var options = Games.Where(game => filter is null || filter == game)
            .SelectMany(game => catalog.GetValueOrDefault(game) ?? [])
            .Select(board => new SpeedrunBoardOption(board, loc["SpeedrunBoard" + board.Game]))
            .Where(item => terms.All(term => item.FullName.Contains(term, StringComparison.OrdinalIgnoreCase)))
            .ToArray();
        // A ListBox reset briefly clears SelectedItem. Do not start a request for that transient selection.
        updatingSelection = true;
        try
        {
            Boards.ReplaceAll(options);
            SelectedBoard = options.FirstOrDefault(item => item.Board.Key == preferredKey) ?? options.FirstOrDefault();
        }
        finally { updatingSelection = false; }
        if (oldKey != SelectedBoard?.Board.Key || (response is null && !IsLoading)) StartQuery(debounce: debounce);
        else UpdateTexts();
    }

    private void CancelRequest()
    {
        request?.Cancel();
        request = null;
        IsLoading = false;
    }

    internal void Refresh() => StartQuery(forceRefresh: true);

    private void StartQuery(bool forceRefresh = false, bool debounce = false)
    {
        CancelRequest();
        if (!forceRefresh)
        {
            response = null;
            runs = [];
            podiumOnly = false;
            Standings.Clear();
        }
        if (!IsOpen || SelectedBoard is not { Board: var board } || lifetime.IsCancellationRequested)
        {
            UpdateTexts();
            return;
        }
        IsLoading = true;
        UpdateTexts();
        request = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        var next = QueryAsync(board, forceRefresh, debounce, request);
        PendingLoad = PendingLoad.IsCompleted ? next : Task.WhenAll(PendingLoad, next);
    }

    private async Task QueryAsync(SpeedrunBoardDescriptor board, bool forceRefresh, bool debounce, CancellationTokenSource source)
    {
        var token = source.Token;
        try
        {
            if (debounce) await Task.Delay(200, token);
            var preview = new Progress<SpeedrunDataResult<SpeedrunBoardSnapshot>>(cached =>
            {
                if (request == source && !token.IsCancellationRequested && response is null) Show(cached);
            });
            var result = await Task.Run(() => client.GetLeaderboardAsync(board, forceRefresh, token, preview), token);
            if (request != source || token.IsCancellationRequested) return;
            Show(result);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or System.Text.Json.JsonException)
        {
            if (request == source && !token.IsCancellationRequested)
                Show(new(SpeedrunDataStatus.Unavailable, null, false, null, exception.Message));
        }
        finally
        {
            if (request == source)
            {
                request = null;
                IsLoading = false;
                UpdateTexts();
            }
            source.Dispose();
        }

        void Show(SpeedrunDataResult<SpeedrunBoardSnapshot> result)
        {
            response = result;
            podiumOnly = false;
            runs = result.Data?.Entries ?? [];
            if (result.Data is null && baselines.TryGetValue(board.Key, out var baseline) && baseline.Entries.Count > 0)
            {
                runs = baseline.Entries;
                podiumOnly = true;
                response = result with { FetchedAt = baseline.LastSuccessfulCheck };
            }
            FilterStandings();
        }
    }

    private void FilterStandings()
    {
        var search = RunnerSearch?.Trim() ?? string.Empty;
        var silk = SelectedBoard?.Board.Game is SpeedrunGame.Silksong or SpeedrunGame.SilksongExtensions;
        var tied = runs.Count(x => x.Place == 1) > 1;
        Standings.ReplaceAll(runs.Where(run => run.PlayerName.Contains(search, StringComparison.OrdinalIgnoreCase))
            .Select(run => new SpeedrunStanding(run, silk, run.Place == 1 && tied)));
        UpdateTexts();
    }

    private void UpdateTexts()
    {
        if (!IsOpen) return;
        ResultCount = runs.Count == 0 ? string.Empty : string.IsNullOrWhiteSpace(RunnerSearch)
            ? string.Format(loc["SpeedrunRunCount"], runs.Count)
            : $"{Standings.Count} / {runs.Count}";
        UpdatedAt = response?.FetchedAt is { } time
            ? string.Format(loc["SpeedrunActivityUpdatedAt"], time.ToLocalTime().ToString("g", CultureInfo.CurrentCulture))
            : string.Empty;
        Status = podiumOnly ? loc["SpeedrunPodiumOnly"]
            : response is { Status: SpeedrunDataStatus.Cached } ? loc[response.IsStale ? "SpeedrunStaleBoard" : "SpeedrunActivityCached"]
            : IsLoading ? loc["SpeedrunBoardLoading"] : string.Empty;
        EmptyText = Standings.Count > 0 || IsLoading ? string.Empty : EmptyMessage();
    }

    private string EmptyMessage()
    {
        if (SelectedBoard is null)
        {
            if (IsCatalogLoading) return loc["SpeedrunActivityLoading"];
            return loc[string.IsNullOrWhiteSpace(BoardSearch) ? "SpeedrunBoardUnavailable" : "SpeedrunBoardNoMatch"];
        }
        if (runs.Count > 0) return loc["SpeedrunRunnerNoMatch"];
        if (response?.Status == SpeedrunDataStatus.Offline) return loc["SpeedrunOfflineBoard"];
        return loc[response?.Data is null ? "SpeedrunBoardUnavailable" : "SpeedrunBoardEmpty"];
    }
}
