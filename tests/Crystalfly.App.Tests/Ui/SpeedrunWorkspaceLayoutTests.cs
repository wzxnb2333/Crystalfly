using System.Reflection;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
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
    [InlineData(900, 24, UiLanguage.English)]
    [InlineData(1400, 8, UiLanguage.SimplifiedChinese)]
    public async Task Favorites_use_an_aligned_right_sidebar_and_scroll_independently(
        double width, int count, UiLanguage language)
    {
        await using var viewModel = new MainViewModel(Path.Combine(Path.GetTempPath(), "crystalfly-ui", Guid.NewGuid().ToString("N")))
        {
            CurrentPage = "Speedrun"
        };
        viewModel.Loc.Apply(language);
        for (int index = 0; index < count; index++)
        {
            viewModel.LiveSplitFavorites.Add(new(Path.Combine(Path.GetTempPath(), $"very-long-splits-file-name-{index}.lss")));
        }
        var window = new MainWindow { Width = width, Height = 720 };
        window.Show();
        window.DataContext = viewModel;
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick(2);

        try
        {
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
            Assert.Equal(16, favoritesOrigin.X - workspaceOrigin.X - workspace.Bounds.Width, 1);
            Assert.Equal(16, window.ClientSize.Width - favoritesOrigin.X - favorites.Bounds.Width, 1);
            Assert.Equal(workspaceOrigin.Y, favoritesOrigin.Y);
            Assert.Equal(environment.Bounds.Height, favorites.Bounds.Height);
            Assert.Equal(0, workspace.Extent.Height - workspace.Viewport.Height, 1);
            Assert.Equal(count > 0, items.IsEffectivelyVisible);
            var buttons = items.GetVisualDescendants().OfType<Button>()
                .Where(button => button.Tag is string && !button.Classes.Contains("cfp-icon"))
                .ToArray();
            Assert.Equal(count, buttons.Length);
            foreach (var button in buttons)
            {
                var origin = Assert.IsType<Point>(button.TranslatePoint(default, favorites));
                Assert.True(origin.X >= 0 && origin.X + button.Bounds.Width <= favorites.Bounds.Width);
                Assert.False(string.IsNullOrWhiteSpace(AutomationProperties.GetName(button)));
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
