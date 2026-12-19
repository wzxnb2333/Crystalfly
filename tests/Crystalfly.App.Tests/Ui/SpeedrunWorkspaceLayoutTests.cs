using System.Reflection;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Crystalfly.App.ViewModels;
using Crystalfly.App.Views;
using Crystalfly.Core.Configuration;
using Crystalfly.Core.Instances;
using Crystalfly.Core.Models;
using Crystalfly.Core.Networking;
using Crystalfly.Core.Serialization;
using Crystalfly.Core.Speedrun;

namespace Crystalfly.App.Tests.Ui;

public sealed class SpeedrunWorkspaceLayoutTests
{
    [AvaloniaTheory]
    [InlineData("language")]
    [InlineData("unbind")]
    [InlineData("rebind")]
    public async Task Speedrun_card_refresh_preserves_the_launcher_and_uses_the_saved_splits(string change)
    {
        using var directory = ViewModels.TempDirectory.Create();
        var library = Path.Combine(directory.DirectoryPath, "versions");
        var oldPath = Path.Combine(directory.DirectoryPath, "before.lss");
        var newPath = Path.Combine(directory.DirectoryPath, "after.lss");
        await File.WriteAllTextAsync(oldPath, "<Run/>");
        await File.WriteAllTextAsync(newPath, "<Run/>");
        foreach (var id in new[] { "A", "B" })
        {
            var path = Directory.CreateDirectory(Path.Combine(library, id)).FullName;
            var data = Directory.CreateDirectory(Path.Combine(path, "hollow_knight_Data")).FullName;
            await File.WriteAllTextAsync(Path.Combine(path, "hollow_knight.exe"), "game");
            await File.WriteAllTextAsync(Path.Combine(data, "globalgamemanagers"), "data");
            await InstanceSidecar.SaveAsync(new InstanceRecord
            {
                Id = id, Name = id, RootPath = path, BuildId = "unknown",
                SpeedrunLiveSplitPath = id == "A" ? oldPath : null,
                Purpose = id == "A" ? InstancePurpose.OfficialSpeedrun : InstancePurpose.General
            });
        }
        var opened = new List<string>();
        var launched = false;
        await using var model = new MainViewModel(Path.Combine(directory.DirectoryPath, "app"),
            launchOverride: () => { launched = true; return Task.CompletedTask; },
            sharedLocalLowPathOverride: Path.Combine(directory.DirectoryPath, "shared"),
            openLiveSplitOverride: opened.Add) { VersionRoot = library };
        await model.RefreshCommand.ExecuteAsync(null);
        var card = model.Instances.Instances.Single(item => item.Id == "A");
        var other = model.Instances.Instances.Single(item => item.Id == "B");
        var window = new MainWindow { Width = 1100, Height = 720 };
        window.Show();
        window.DataContext = model;
        try
        {
            model.SelectPageCommand.Execute("Speedrun");
            model.SelectedSpeedrunInstance = card;
            await UiInteraction.UntilAsync(() => !model.IsLoadingInstanceDetails);
            model.Instances.SelectInstanceForLaunchCommand.Execute(other);
            await UiInteraction.UntilAsync(() => !model.IsLoadingInstanceDetails);
            model.SelectPageCommand.Execute("Speedrun");
            UiInteraction.Layout(window);
            Assert.Equal("A", model.SelectedSpeedrunInstance?.Id);
            Assert.Equal("B", model.SelectedInstance?.Id);
            if (change == "language")
            {
                model.SelectPageCommand.Execute("Settings");
                model.SelectedLanguage = new(UiLanguage.English, "English");
                model.SelectPageCommand.Execute("Speedrun");
            }
            else if (change == "unbind") await model.UnbindSpeedrunLiveSplitCommand.ExecuteAsync(null);
            else await model.BindSpeedrunLiveSplitAsync(card.Record, newPath);

            UiInteraction.Layout(window);
            var expected = change switch { "unbind" => null, "rebind" => newPath, _ => oldPath };
            Assert.Null(model.ErrorMessage);
            Assert.Equal("A", model.SelectedSpeedrunInstance?.Id);
            Assert.Equal("B", model.SelectedInstance?.Id);
            Assert.Equal(expected, (await InstanceSidecar.LoadAsync(card.RootPath))?.SpeedrunLiveSplitPath);
            Assert.Equal(expected, model.SpeedrunLiveSplitPath);
            await model.LaunchSpeedrunGameCommand.ExecuteAsync(model.SelectedSpeedrunInstance);
            Assert.True(launched, model.ErrorMessage);
            if (expected is null) Assert.Empty(opened);
            else Assert.Equal(expected, Assert.Single(opened));
        }
        finally { CloseImmediately(window); }
    }

    [AvaloniaFact]
    public async Task Speedrun_card_actions_bind_the_displayed_environment_not_the_global_launcher_selection()
    {
        using var directory = ViewModels.TempDirectory.Create();
        await using var model = new MainViewModel(directory.DirectoryPath)
        {
            VersionRoot = Path.Combine(directory.DirectoryPath, "versions"),
            CurrentPage = "Speedrun"
        };
        var card = new InstanceItemViewModel(new InstanceRecord
        {
            Id = "a", Name = "Speedrun A", RootPath = Path.Combine(model.VersionRoot, "A"),
            BuildId = "1.5.78.11833", Purpose = InstancePurpose.OfficialSpeedrun,
            SpeedrunTemplateId = "runtime-patches-1578"
        }, "A", "Vanilla", 0);
        var other = new InstanceItemViewModel(new InstanceRecord
        {
            Id = "b", Name = "General B", RootPath = Path.Combine(model.VersionRoot, "B"), BuildId = "unknown"
        }, "B", "Vanilla", 0);
        model.Instances.Instances.Add(card);
        model.Instances.Instances.Add(other);
        model.Instances.SpeedrunInstances.Add(card);
        model.SelectedSpeedrunInstance = card;
        var window = new MainWindow { Width = 1100, Height = 720 };
        window.Show();
        window.DataContext = model;
        try
        {
            UiInteraction.Layout(window);
            model.SelectPageCommand.Execute("Versions");
            model.Instances.SelectInstanceForLaunchCommand.Execute(other);
            model.SelectPageCommand.Execute("Speedrun");
            UiInteraction.Layout(window);
            Assert.Equal(other.Record, model.SelectedInstance?.Record);
            var launch = window.FindControl<Button>("SpeedrunLaunchButton")!;
            var open = window.FindControl<Button>("SpeedrunOpenFolderButton")!;
            var remove = window.FindControl<Button>("SpeedrunDeleteButton")!;
            Assert.Same(model.LaunchSpeedrunGameCommand, launch.Command);
            foreach (var action in new[] { launch, open, remove })
            {
                Assert.True(action.IsEffectivelyVisible);
                var target = Assert.IsType<InstanceItemViewModel>(action.CommandParameter);
                Assert.Same(card, target);
                Assert.Same(card, model.ResolveSpeedrunActionTarget(target));
            }
            model.IsGameRunning = true;
            UiInteraction.Layout(window);
            Assert.False(remove.IsEnabled);
            Assert.True(launch.IsEnabled); // A different game does not disable this card.
            model.IsGameRunning = false;
            model.SelectedSpeedrunInstance = null;
            UiInteraction.Layout(window);
            Assert.Null(model.ResolveSpeedrunActionTarget(card));
            Assert.Null(launch.CommandParameter);
            Assert.Null(open.CommandParameter);
            Assert.Null(remove.CommandParameter);
        }
        finally
        {
            CloseImmediately(window);
        }
    }

    [AvaloniaTheory]
    [InlineData(GameId.HollowKnight)]
    [InlineData(GameId.Silksong)]
    public async Task Speedrun_launch_targets_its_selection_after_home_selection_changes(GameId game)
    {
        using var directory = ViewModels.TempDirectory.Create();
        var root = directory.DirectoryPath;
        var launchedPaths = new List<string>();
        await using var model = new MainViewModel(Path.Combine(root, "app"),
            sharedLocalLowPathOverride: Path.Combine(root, "shared-saves"),
            startGameProcessOverride: info =>
            {
                launchedPaths.Add(info.FileName);
                throw new InvalidOperationException("Fixture launch intercepted");
            });
        if (game == GameId.Silksong)
        {
            await model.SelectGameCommand.ExecuteAsync(game.ToString());
            await model.WaitForGameInstanceRefreshAsync();
        }
        model.VersionRoot = Path.Combine(root, "versions");
        model.Settings.SelectedMotionPreference = new(UiMotionPreference.Off, "");
        var definition = GameDefinition.Get(game);
        var items = new List<InstanceItemViewModel>();
        foreach (var name in new[] { "home", "speedrun" })
        {
            var gameRoot = Path.Combine(model.VersionRoot, name);
            var managed = Path.Combine(gameRoot, definition.DataDirectoryName, "Managed");
            Directory.CreateDirectory(managed);
            File.Copy(typeof(SpeedrunWorkspaceLayoutTests).Assembly.Location, Path.Combine(managed, "Assembly-CSharp.dll"));
            await File.WriteAllTextAsync(Path.Combine(gameRoot, definition.ExecutableName), "fixture");
            await File.WriteAllTextAsync(Path.Combine(gameRoot, definition.GlobalGameManagersPath), "fixture");
            var record = new InstanceRecord
            {
                Id = name, Name = name, RootPath = gameRoot, GameId = game, BuildId = "unknown",
                Purpose = name == "home" ? InstancePurpose.General : InstancePurpose.CustomSpeedrun,
                CreatedAt = DateTimeOffset.UtcNow
            };
            await InstanceSidecar.SaveAsync(record);
            var stateRoot = new CrystalflyPaths(Path.Combine(root, "app"), false)
                .GetVersionDataRoot(model.VersionRoot, game);
            Directory.CreateDirectory(Path.Combine(stateRoot, "instances", record.Id, "local-low"));
            var item = new InstanceItemViewModel(record, record.BuildId, "Vanilla", 0);
            model.Instances.Instances.Add(item);
            items.Add(item);
        }
        model.Instances.SpeedrunInstances.Add(items[1]);
        model.SelectedSpeedrunInstance = items[1];
        model.SelectedInstance = items[0];
        model.CurrentPage = "Launch";
        var window = new MainWindow { Width = 1100, Height = 720 };
        window.Show();
        window.DataContext = model;
        try
        {
            model.CurrentPage = "Speedrun";
            var launch = window.GetVisualDescendants().OfType<Button>().Single(button =>
                Equals(button.Content, model.SpeedrunLaunchLabel) && button.Classes.Contains("cfp-primary"));
            launch.BringIntoView();
            UiInteraction.Click(window, launch);
            await UiInteraction.UntilAsync(() => !model.IsBusy && (launchedPaths.Count == 1 || model.ErrorMessage is not null));
            Assert.True(launchedPaths.Count == 1, model.ErrorMessage);
            Assert.Equal(Path.Combine(items[1].RootPath, definition.ExecutableName), launchedPaths[0]);
            Assert.Equal(model.Loc.ErrorMessageFor(new InvalidOperationException("Fixture launch intercepted")), model.ErrorMessage);

            model.CurrentPage = "Launch";
            model.SelectedInstance = items[0];
            await model.LaunchGameCommand.ExecuteAsync(null);
            Assert.Equal(Path.Combine(items[0].RootPath, definition.ExecutableName), launchedPaths[1]);

            model.SelectedSpeedrunInstance = null;
            await model.LaunchSpeedrunGameCommand.ExecuteAsync(null);
            Assert.Equal(2, launchedPaths.Count);
            Assert.Equal(model.Loc["SpeedrunNoInstance"], model.ErrorMessage);
        }
        finally
        {
            CloseImmediately(window);
        }
    }

    [AvaloniaTheory]
    [InlineData(GameId.HollowKnight)]
    [InlineData(GameId.Silksong)]
    public async Task LiveSplit_favorites_picker_adds_multiple_files_and_handles_duplicates_and_cancel(GameId game)
    {
        using var directory = ViewModels.TempDirectory.Create();
        var root = directory.DirectoryPath;
        await using var model = new MainViewModel(root) { CurrentPage = "Speedrun" };
        if (game == GameId.Silksong)
        {
            await model.SelectGameCommand.ExecuteAsync(game.ToString());
            await model.WaitForGameInstanceRefreshAsync();
        }
        model.Settings.SelectedMotionPreference = new(UiMotionPreference.Off, "");
        var paths = new[] { Path.Combine(root, "任意百分比.lss"), Path.Combine(root, "全首领.LSS") };
        var files = new List<IStorageFile>();
        foreach (var path in paths)
        {
            await File.WriteAllTextAsync(path, "<Run />");
            var file = DispatchProxy.Create<IStorageFile, DocumentationScreenshotTests.PresetPickerFile>();
            ((DocumentationScreenshotTests.PresetPickerFile)file).LocalPath = path;
            files.Add(file);
        }
        var storage = DispatchProxy.Create<IStorageProvider, LiveSplitPicker>();
        var picker = (LiveSplitPicker)storage;
        picker.Selection = [files[0], files[1], files[0]];
        var window = new MainWindow { Width = 1100, Height = 720 };
        Assert.Single(typeof(TopLevel).GetFields(BindingFlags.Instance | BindingFlags.NonPublic),
            field => field.FieldType == typeof(IStorageProvider)).SetValue(window, storage);
        window.Show();
        window.DataContext = model;
        try
        {
            UiInteraction.Layout(window);
            var add = window.FindControl<Border>("LiveSplitFavoritesPanel")!
                .GetVisualDescendants().OfType<Button>().Single();
            UiInteraction.Click(window, add);
            Assert.True(picker.Options!.AllowMultiple);
            Assert.Equal(["*.lss"], picker.Options.FileTypeFilter!.Single().Patterns);
            Assert.Equal(paths, model.LiveSplitFavorites.Select(item => item.Path));
            Assert.Null(model.ErrorMessage);

            UiInteraction.Click(window, add);
            Assert.Equal(paths, model.LiveSplitFavorites.Select(item => item.Path));
            picker.Selection = [];
            UiInteraction.Click(window, add);
            Assert.Equal(paths, model.LiveSplitFavorites.Select(item => item.Path));
            Assert.Null(model.ErrorMessage);
        }
        finally
        {
            CloseImmediately(window);
        }
        await model.DisposeAsync();
        var settings = await CrystalflySettingsStore.LoadAsync(Path.Combine(root, "settings.json"));
        Assert.Equal(paths, settings.LiveSplitFavoritePaths);
    }

    public class LiveSplitPicker : DispatchProxy
    {
        public IReadOnlyList<IStorageFile> Selection { get; set; } = [];
        public FilePickerOpenOptions? Options { get; private set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            switch (targetMethod?.Name)
            {
                case "get_CanOpen":
                    return true;
                case nameof(IStorageProvider.OpenFilePickerAsync):
                    Options = (FilePickerOpenOptions)args![0]!;
                    return Task.FromResult(Selection);
                case nameof(IDisposable.Dispose):
                    return null;
                default:
                    throw new NotSupportedException(targetMethod?.Name);
            }
        }
    }

    [AvaloniaFact]
    public async Task Activity_tab_renders_the_cached_viewport_and_keeps_its_refresh_when_reopened()
    {
        using var directory = ViewModels.TempDirectory.Create();
        var checkedAt = DateTimeOffset.UtcNow.AddDays(-1);
        var games = Enum.GetValues<SpeedrunGame>();
        var ranks = new[] { (SpeedrunActivityKind.WorldRecord, 1), (SpeedrunActivityKind.TiedWorldRecord, 1),
            (SpeedrunActivityKind.SecondPlace, 2), (SpeedrunActivityKind.ThirdPlace, 3) };
        var entries = Enumerable.Range(0, 100).Select(index =>
        {
            var (kind, place) = ranks[index / 2 % ranks.Length];
            var board = new SpeedrunBoardDescriptor(games[index % games.Length], "any", "Any%", null, null, []);
            var run = new SpeedrunPodiumEntry($"run-{index}", place, $"Runner {index}", "PT32M16S", 1936, checkedAt, null);
            return new SpeedrunActivityEntry(run.RunId, kind, board, run, checkedAt);
        }).ToArray();
        await AtomicJsonStore.WriteAsync(Path.Combine(directory.DirectoryPath, "speedrun-activity.json"),
            new SpeedrunActivityDocument { Activities = entries });
        using var policy = new NetworkPolicy();
        using var handler = new PausedBoardHandler();
        using var http = new HttpClient(handler);
        var client = new SpeedrunComClient(http, Path.Combine(directory.DirectoryPath, "boards"), policy);
        await using var model = new MainViewModel(directory.DirectoryPath, speedrunComClientOverride: client) { CurrentPage = "Speedrun" };
        var window = new MainWindow { Width = 1100, Height = 720 };
        window.Show();
        window.DataContext = model;
        try
        {
            var tabs = window.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("cfp-speedrun-tab-segment")).ToArray();
            var activity = tabs.Single(b => Equals(b.CommandParameter, "Activity"));
            var environment = tabs.Single(b => Equals(b.CommandParameter, "Environment"));
            var list = window.FindControl<ScrollViewer>("SpeedrunActivityList")!;
            var progress = window.FindControl<Grid>("SpeedrunActivityFooter")!.GetVisualDescendants().OfType<ProgressBar>().Single();
            UiInteraction.Click(window, activity);
            var first = await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            UiInteraction.Layout(window);
            Assert.True(list.IsEffectivelyVisible && progress.IsEffectivelyVisible);
            Assert.Equal(entries.Length, model.VisibleSpeedrunActivities.Count);
            Border[] Rows() => list.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("cfp-speedrun-activity-row")).ToArray();
            var rows = Rows();
            Assert.Contains(rows, row => row.DataContext is SpeedrunActivityItemViewModel { RunId: "run-0" });
            int viewportRows = (int)Math.Ceiling(list.Bounds.Height / rows[0].Bounds.Height);
            UiInteraction.Click(window, environment);
            Assert.False(list.IsEffectivelyVisible);
            UiInteraction.Click(window, activity);
            Assert.True(progress.IsEffectivelyVisible);
            TestContext.Current.TestOutputHelper?.WriteLine(
                $"Cached {entries.Length}, realized {rows.Length}, viewport fits {viewportRows}, refresh on UI {first.OnUi}, original request cancelled {first.Token.IsCancellationRequested}.");
            Assert.InRange(rows.Length, 1, viewportRows * 2);
            Assert.False(first.OnUi);
            Assert.False(first.Token.IsCancellationRequested);

            list.ScrollToEnd();
            UiInteraction.Layout(window);
            Assert.True(list.Offset.Y > 0);
            var last = Assert.Single(Rows(), row => row.DataContext is SpeedrunActivityItemViewModel { RunId: "run-99" });
            Assert.True(UiInteraction.Bounds(last, window).Intersects(UiInteraction.Bounds(list, window)));
            var offsetAtEnd = list.Offset;
            handler.Release.TrySetResult();
            await UiInteraction.UntilAsync(() => !model.IsSpeedrunActivityLoading);
            UiInteraction.Layout(window);
            Assert.False(progress.IsEffectivelyVisible);
            Assert.Equal(offsetAtEnd, list.Offset);
            if (Environment.GetEnvironmentVariable("CRYSTALFLY_UI_SCAN_DIR") is { Length: > 0 } output)
            {
                Directory.CreateDirectory(output);
                list.Offset = default;
                foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
                {
                    window.RequestedThemeVariant = theme;
                    UiInteraction.Capture(window, $"SpeedrunActivity-{theme.Key}");
                }
            }
        }
        finally
        {
            handler.Release.TrySetResult();
            CloseImmediately(window);
        }
    }

    [AvaloniaFact]
    public async Task Leaderboard_entry_can_switch_sources_and_find_original_rank_while_activity_is_still_loading()
    {
        using var directory = ViewModels.TempDirectory.Create();
        using var policy = new NetworkPolicy();
        using var handler = new StandingsHandler();
        using var http = new HttpClient(handler);
        var client = new SpeedrunComClient(http, Path.Combine(directory.DirectoryPath, "boards"), policy);
        var board = new SpeedrunBoardDescriptor(SpeedrunGame.Silksong, "any", "Any%", null, null, []);
        var run = new SpeedrunPodiumEntry("run", 2, "Alice", "PT30S", 30, null, null);
        var hk = board with { Game = SpeedrunGame.HollowKnight };
        var cached = run with { RunId = "cached", PlayerName = "Cached" };
        await AtomicJsonStore.WriteAsync(Path.Combine(directory.DirectoryPath, "speedrun-activity.json"),
            new SpeedrunActivityDocument
            {
                Boards = new Dictionary<string, SpeedrunBoardBaseline> { [hk.Key] = new(hk, DateTimeOffset.UtcNow, [cached]) },
                Activities = [new("run", SpeedrunActivityKind.SecondPlace, board, run, DateTimeOffset.UtcNow)]
            });
        await using var model = new MainViewModel(directory.DirectoryPath, speedrunComClientOverride: client);
        model.Settings.SelectedMotionPreference = new(UiMotionPreference.Off, "");
        var window = new MainWindow { Width = 900, Height = 640 };
        window.Show();
        window.DataContext = model;
        try
        {
            var query = model.Leaderboard;
            await OpenStandingsAsync(window);
            await UiInteraction.UntilAsync(() => handler.FirstRequest.IsCompleted && query.Boards.Count == 8);
            Assert.True(model.IsSpeedrunActivityLoading);
            var filters = window.FindControl<Grid>("SpeedrunBoardFilters")!;
            var extension = filters.GetVisualDescendants().OfType<Button>()
                .Single(b => Equals(b.CommandParameter, "SilksongExtensions"));
            UiInteraction.Click(window, extension);
            await UiInteraction.UntilAsync(() => !query.IsLoading && query.Standings.Count == 4);
            Assert.True((await handler.FirstRequest).IsCancellationRequested);
            Assert.True(query.Standings.All(x => x.IsSilksongGame));
            Assert.Equal("WR", query.Standings[0].RankBadge);
            Assert.Equal(2, query.Boards.Count);
            var list = window.FindControl<ListBox>("SpeedrunBoardList")!;
            UiInteraction.Layout(window);
            var level = list.GetVisualDescendants().OfType<ListBoxItem>()
                .Single(item => item.DataContext is SpeedrunBoardOption { Board.LevelId: "city" });
            UiInteraction.Click(window, level);
            await UiInteraction.UntilAsync(() => !query.IsLoading && query.Standings.LastOrDefault()?.Run.PlayerName == "Blue");
            TypeSearch(window, "SpeedrunBoardSearchBox", "city NMG");
            Assert.Equal("city", Assert.Single(query.Boards).Board.LevelId);
            Assert.Equal(query.SelectedBoard, list.SelectedItem);
            TypeSearch(window, "SpeedrunRunnerSearchBox", "blu");
            Assert.Equal("#4", Assert.Single(query.Standings).RankBadge);
            Assert.Equal("1 / 4", query.ResultCount);
            var results = window.FindControl<ScrollViewer>("SpeedrunStandingsList")!;
            var external = results.GetVisualDescendants().OfType<Button>()
                .Single(b => Equals(b.Tag, "https://www.speedrun.com/runs/4"));
            UiInteraction.Hit(window, external, UiInteraction.Bounds(external, window).Center);
            UiInteraction.Capture(window, "Leaderboard-filtered");
            window.KeyTextInput("zz");
            UiInteraction.Layout(window);
            Assert.Empty(query.Standings);
            Assert.Equal(model.Loc["SpeedrunRunnerNoMatch"], query.EmptyText);
            UiInteraction.Click(window, (Button)window.FindControl<TextBox>("SpeedrunRunnerSearchBox")!.InnerRightContent!);
            Assert.Equal(4, query.Standings.Count);
            UiInteraction.Click(window, window.FindControl<Button>("CloseSpeedrunLeaderboard")!);
            Assert.False(results.IsEffectivelyVisible);
            UiInteraction.Click(window, filters.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.CommandParameter, "All")));
            TypeSearch(window, "SpeedrunActivitySearchBox", "ali");
            Assert.Equal("Alice", Assert.Single(model.VisibleSpeedrunActivities).Run.PlayerName);
            var jump = window.FindControl<ScrollViewer>("SpeedrunActivityList")!.GetVisualDescendants().OfType<Button>()
                .Single(b => b.CommandParameter is SpeedrunBoardDescriptor);
            UiInteraction.Click(window, jump);
            await UiInteraction.UntilAsync(() => !query.IsLoading && query.Standings.Count == 4);
            Assert.True(results.IsEffectivelyVisible);
            Assert.Equal(board.Key, query.SelectedBoard!.Board.Key);
            Assert.Empty(query.RunnerSearch);
            Assert.Empty(query.BoardSearch);
            Assert.Equal("ali", model.SpeedrunActivitySearch);

            policy.SetOffline(true);
            UiInteraction.Click(window, filters.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.CommandParameter, "HollowKnight")));
            await UiInteraction.UntilAsync(() => !query.IsLoading);
            Assert.Equal("Cached", Assert.Single(query.Standings).Run.PlayerName);
            Assert.Equal(model.Loc["SpeedrunPodiumOnly"], query.Status);
            UiInteraction.Click(window, extension);
            await UiInteraction.UntilAsync(() => !query.IsLoading);
            Assert.Equal(4, query.Standings.Count);
            Assert.Equal(model.Loc["SpeedrunActivityCached"], query.Status);
        }
        finally { CloseImmediately(window); }
    }

    private static async Task OpenStandingsAsync(MainWindow window)
    {
        foreach (var (style, parameter) in new[] { ("cfp-nav", "Speedrun"), ("cfp-speedrun-tab-segment", "Activity") })
        {
            var tab = window.GetVisualDescendants().OfType<Button>()
                .Single(b => b.Classes.Contains(style) && Equals(b.CommandParameter, parameter));
            await UiInteraction.WaitForHitTargetsAsync(window, tab);
            UiInteraction.Click(window, tab);
        }
        var open = window.FindControl<Button>("OpenSpeedrunLeaderboard")!;
        await UiInteraction.WaitForHitTargetsAsync(window, open);
        UiInteraction.Click(window, open);
        Assert.True(window.FindControl<Grid>("SpeedrunLeaderboardPanel")!.IsEffectivelyVisible);
    }

    private static void TypeSearch(MainWindow window, string name, string text)
    {
        var input = window.FindControl<TextBox>(name)!;
        UiInteraction.Click(window, input);
        Assert.True(input.IsFocused);
        window.KeyTextInput(text);
        UiInteraction.Layout(window);
        Assert.Equal(text, input.Text);
    }

    private sealed class StandingsHandler : HttpMessageHandler
    {
        private readonly TaskCompletionSource<CancellationToken> first = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<CancellationToken> FirstRequest => first.Task;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath.EndsWith("/categories", StringComparison.Ordinal))
                return Json("""
                    {"data":[{"id":"any","name":"Any%","type":"per-game"},
                    {"id":"stage","name":"Stage","type":"per-level","variables":{"data":[
                      {"id":"rules","name":"Rules","is-subcategory":true,"values":{"values":{"nmg":{"label":"NMG"}}}}
                    ]}}]}
                    """);
            if (uri.AbsolutePath.EndsWith("/levels", StringComparison.Ordinal))
                return Json("""{"data":[{"id":"city","name":"City"}]}""");
            if (uri.Query.Contains("top=3", StringComparison.Ordinal) || first.TrySetResult(cancellationToken))
                await Task.Delay(Timeout.Infinite, cancellationToken);
            var player = uri.AbsolutePath.Contains("/level/city/stage", StringComparison.Ordinal) ? "Blue" : "Green";
            var runs = Enumerable.Range(1, 4).Select(i => new
            {
                place = i, run = new {
                    id = i.ToString(), status = new { }, times = new { primary = $"PT{i}S", primary_t = i },
                    players = new[] { new { name = i == 4 ? player : $"Runner {i}" } },
                    weblink = $"https://www.speedrun.com/runs/{i}"
                }
            });
            return Json(System.Text.Json.JsonSerializer.Serialize(new { data = new { runs } }));
        }

        private static HttpResponseMessage Json(string text) => new(System.Net.HttpStatusCode.OK) { Content = new StringContent(text) };
    }

    private sealed class PausedBoardHandler : HttpMessageHandler
    {
        public TaskCompletionSource<(bool OnUi, CancellationToken Token)> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Started.TrySetResult((Dispatcher.UIThread.CheckAccess(), cancellationToken));
            await Release.Task.WaitAsync(cancellationToken);
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("""{"data":[]}""") };
        }
    }

    [AvaloniaTheory]
    [InlineData(900, 0, UiLanguage.SimplifiedChinese)]
    [InlineData(900, 6, UiLanguage.SimplifiedChinese)]
    [InlineData(900, 24, UiLanguage.English)]
    [InlineData(1400, 8, UiLanguage.SimplifiedChinese)]
    public async Task Favorites_use_an_aligned_right_sidebar_and_scroll_independently(
        double width, int count, UiLanguage language)
    {
        using var directory = ViewModels.TempDirectory.Create();
        await using var viewModel = new MainViewModel(directory.DirectoryPath)
        {
            CurrentPage = "Speedrun"
        };
        viewModel.Loc.Apply(language);
        viewModel.Settings.SelectedMotionPreference = new(UiMotionPreference.Off, "");
        string[] names = ["更细的any", "苦痛之路", "2房+3房+4房与更多的长文件名", "3房+4房", "4房", "4房后半"];
        for (int index = 0; index < count; index++)
        {
            var name = language == UiLanguage.SimplifiedChinese
                ? names[index % names.Length] : "very-long-splits-file-name";
            var path = Path.Combine(directory.DirectoryPath, $"{name}-{index}.lss");
            await File.WriteAllTextAsync(path, "<Run />");
            Assert.True(viewModel.TryAddLiveSplitFavorite(path));
        }
        var window = new MainWindow { Width = width, Height = 720 };
        window.Show();
        window.DataContext = viewModel;
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick(2);

        try
        {
            foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
            {
                window.RequestedThemeVariant = theme;
                UiInteraction.Capture(window, $"LiveSplitFavorites-{width}-{count}-{theme.Key}");
            }
            var favorites = window.FindControl<Border>("LiveSplitFavoritesPanel")!;
            var items = window.FindControl<ItemsControl>("LiveSplitFavoritesItems")!;
            var workspace = window.FindControl<ScrollViewer>("SpeedrunWorkspace")!;
            var environment = window.FindControl<Grid>("SpeedrunEnvironmentWorkspace")!;
            var favoritesScroll = window.FindControl<ScrollViewer>("LiveSplitFavoritesScroll")!;
            var rail = window.FindControl<Border>("SpeedrunEnvironmentRail")!;
            Assert.True(favorites.IsEffectivelyVisible);
            Assert.Equal(240, favorites.Bounds.Width);
            Assert.Equal(workspace.Bounds.Height, favorites.Bounds.Height);
            var workspaceOrigin = workspace.TranslatePoint(default, window)!.Value;
            var favoritesOrigin = favorites.TranslatePoint(default, window)!.Value;
            var railOrigin = rail.TranslatePoint(default, window)!.Value;
            Assert.Equal(16, workspaceOrigin.X - railOrigin.X - rail.Bounds.Width, 1);
            var emptyCard = window.FindControl<Border>("SpeedrunEnvironmentEmptyState")!;
            Assert.True(emptyCard.IsEffectivelyVisible);
            Assert.Equal(16, favoritesOrigin.X - UiInteraction.Bounds(emptyCard, window).Right, 1);
            Assert.Equal(16, window.ClientSize.Width - favoritesOrigin.X - favorites.Bounds.Width, 1);
            Assert.Equal(workspaceOrigin.Y, favoritesOrigin.Y);
            Assert.Equal(environment.Bounds.Height, favorites.Bounds.Height);
            Assert.Equal(0, workspace.Extent.Height - workspace.Viewport.Height, 1);
            Assert.Equal(count > 0, items.IsEffectivelyVisible);
            var buttons = items.GetVisualDescendants().OfType<Button>()
                .Where(button => button.Tag is string && !button.Classes.Contains("cfp-icon"))
                .ToArray();
            Assert.Equal(count, buttons.Length);
            var add = favorites.GetVisualDescendants().OfType<Button>().Single(button =>
                AutomationProperties.GetName(button) == viewModel.Loc["LiveSplitFavoriteAdd"]);
            var addBounds = UiInteraction.Bounds(add, window);
            var viewport = UiInteraction.Bounds(favoritesScroll, window);
            foreach (var button in buttons)
            {
                var origin = Assert.IsType<Point>(button.TranslatePoint(default, favorites));
                Assert.True(origin.X >= 0 && origin.X + button.Bounds.Width <= favorites.Bounds.Width);
                Assert.False(string.IsNullOrWhiteSpace(AutomationProperties.GetName(button)));
                var remove = ((Grid)button.Parent!).Children.OfType<Button>().Single(item => item != button);
                var openBounds = UiInteraction.Bounds(button, window);
                var removeBounds = UiInteraction.Bounds(remove, window);
                TestContext.Current.TestOutputHelper?.WriteLine($"Open {openBounds}, remove {removeBounds}, add {addBounds}.");
                Assert.Equal(addBounds.Right, removeBounds.Right, 1);
                Assert.Equal(36, openBounds.Height);
                Assert.Equal(openBounds.Top, removeBounds.Top, 1);
                Assert.Equal(openBounds.Bottom, removeBounds.Bottom, 1);
                Assert.Equal(8, removeBounds.Left - openBounds.Right, 1);
                Assert.Equal(button.CornerRadius, remove.CornerRadius);
                if (viewport.Contains(openBounds) && viewport.Contains(removeBounds))
                {
                    UiInteraction.Hit(window, button, openBounds.Center);
                    UiInteraction.Hit(window, remove, removeBounds.Center);
                }
            }
            if (count > 1)
            {
                Assert.Equal(buttons[0].TranslatePoint(default, favorites)!.Value.X,
                    buttons[1].TranslatePoint(default, favorites)!.Value.X);
                Assert.True(buttons[1].TranslatePoint(default, favorites)!.Value.Y >=
                    buttons[0].TranslatePoint(default, favorites)!.Value.Y + buttons[0].Bounds.Height + 8);
            }
            if (count == 24)
            {
                Assert.True(favoritesScroll.Extent.Height > favoritesScroll.Viewport.Height);
                favoritesScroll.Offset = new Vector(0, 150);
                Dispatcher.UIThread.RunJobs();
                Assert.True(favoritesScroll.Offset.Y > 0);
                Assert.Equal(0, workspace.Offset.Y);
                Assert.Equal(favoritesOrigin, favorites.TranslatePoint(default, window)!.Value);
            }
            var output = Environment.GetEnvironmentVariable("CRYSTALFLY_UI_SCAN_DIR");
            if (!string.IsNullOrWhiteSpace(output))
            {
                Directory.CreateDirectory(output);
                AvaloniaHeadlessPlatform.ForceRenderTimerTick(2);
                using var frame = window.CaptureRenderedFrame();
                Assert.NotNull(frame);
                frame.Save(Path.Combine(output, $"SpeedrunEnvironment-{width}-{count}.png"), new PngBitmapEncoderOptions());
            }
            if (count > 0)
            {
                favoritesScroll.Offset = default;
                UiInteraction.Layout(window);
                var first = buttons[0];
                var remove = ((Grid)first.Parent!).Children.OfType<Button>().Single(item => item != first);
                UiInteraction.Click(window, remove);
                Assert.Equal(count - 1, viewModel.LiveSplitFavorites.Count);
                Assert.DoesNotContain(viewModel.LiveSplitFavorites, item => item.Path == (string)first.Tag!);
                Assert.Null(viewModel.ErrorMessage);
            }
        }
        finally
        {
            CloseImmediately(window);
        }
    }

    [AvaloniaFact]
    public async Task Official_environment_rename_action_is_visible_and_disabled_during_mutations()
    {
        string root = Path.Combine(Path.GetTempPath(), "crystalfly-ui", Guid.NewGuid().ToString("N"));
        await using var viewModel = new MainViewModel(root) { CurrentPage = "Speedrun" };
        var record = new InstanceRecord
        {
            Id = "layout-speedrun", Name = "正式速通环境", RootPath = Path.Combine(root, "instance"),
            BuildId = "1.5.78.11833", Purpose = InstancePurpose.OfficialSpeedrun,
            SpeedrunTemplateId = "runtime-patches-1578"
        };
        viewModel.SelectedSpeedrunInstance = new(record, record.BuildId, "Vanilla", 0);
        var window = new MainWindow { Width = 900, Height = 600 };
        window.Show();
        window.DataContext = viewModel;
        Dispatcher.UIThread.RunJobs();
        try
        {
            var button = Assert.Single(window.GetVisualDescendants().OfType<Button>(), candidate =>
                AutomationProperties.GetName(candidate) == viewModel.Loc["SpeedrunRename"]);
            Assert.True(button.IsEffectivelyVisible);
            Assert.True(button.IsEnabled);
            var origin = Assert.IsType<Point>(button.TranslatePoint(default, window));
            Assert.True(origin.X >= 0 && origin.X + button.Bounds.Width <= window.ClientSize.Width);
            Assert.True(origin.Y >= 0 && origin.Y + button.Bounds.Height <= window.ClientSize.Height);
            var summary = window.FindControl<Border>("SpeedrunEnvironmentSummary")!;
            var favorites = window.FindControl<Border>("LiveSplitFavoritesPanel")!;
            Assert.Equal(summary.TranslatePoint(default, window)!.Value.Y,
                favorites.TranslatePoint(default, window)!.Value.Y);
            Assert.Equal(16, UiInteraction.Bounds(favorites, window).Left - UiInteraction.Bounds(summary, window).Right, 1);
            foreach (var action in summary.GetVisualDescendants().OfType<Button>().Where(action => action.IsEffectivelyVisible))
            {
                var actionOrigin = action.TranslatePoint(default, summary)!.Value;
                Assert.InRange(actionOrigin.X, 0, summary.Bounds.Width - action.Bounds.Width);
            }
            if (Environment.GetEnvironmentVariable("CRYSTALFLY_UI_SCAN_DIR") is { Length: > 0 } output)
            {
                Directory.CreateDirectory(output);
                AvaloniaHeadlessPlatform.ForceRenderTimerTick(2);
                using var frame = window.CaptureRenderedFrame();
                Assert.NotNull(frame);
                frame.Save(Path.Combine(output, "SpeedrunEnvironment-selected.png"), new PngBitmapEncoderOptions());
            }
            viewModel.IsBusy = true;
            Dispatcher.UIThread.RunJobs();
            Assert.False(button.IsEnabled);
            viewModel.IsBusy = false;
            viewModel.IsGameRunning = true;
            Dispatcher.UIThread.RunJobs();
            Assert.False(button.IsEnabled);
        }
        finally
        {
            CloseImmediately(window);
        }
    }

    private static void CloseImmediately(MainWindow window)
    {
        typeof(MainWindow).GetField("closeAfterDispose", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, true);
        window.Close();
    }
}
