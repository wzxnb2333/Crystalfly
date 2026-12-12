using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Crystalfly.App.Downloads;
using Crystalfly.App.ViewModels;
using Crystalfly.Core.Configuration;
using Crystalfly.Core.Speedrun;

namespace Crystalfly.App.Tests.Ui;

public sealed partial class DocumentationScreenshotTests
{
    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Overview_and_background_scopes_render_the_selected_context(bool overview)
    {
        await using var fixture = CreateFixture();
        await fixture.PrepareAsync(overview ? ScreenshotState.InstanceDetail : ScreenshotState.SettingsBackground);
        var model = fixture.ViewModel;
        var window = fixture.Window;
        window.Show();
        window.DataContext = model;
        UiInteraction.Layout(window);
        if (overview)
        {
            var value = window.GetVisualDescendants().OfType<TextBlock>().Single(t =>
                t.IsEffectivelyVisible && t.Text == model.SelectedInstance!.DisplayVersion && Grid.GetColumn(t) == 1
                && t.Parent is Grid { Children.Count: 2 });
            var label = ((Grid)value.Parent!).Children.OfType<TextBlock>().Single(t => t != value);
            Assert.Equal(model.Loc["MarketBuild"], label.Text);
            UiInteraction.Capture(window, "08-instance-overview");
            model.CurrentPage = "Launch";
            UiInteraction.Layout(window);
            var select = window.GetVisualDescendants().OfType<Button>().Single(b => b.IsEffectivelyVisible
                && Equals(b.CommandParameter, "Versions") && Equals(b.Content, model.Loc["SelectInstance"]));
            UiInteraction.Click(window, select);
            Assert.True(model.IsVersionsPage);
            return;
        }

        var scope = window.GetVisualDescendants().OfType<Button>().Single(b =>
            AutomationProperties.GetName(b) == model.Loc["BackgroundScopeInstance"]);
        var global = window.GetVisualDescendants().OfType<Button>().Single(b =>
            AutomationProperties.GetName(b) == model.Loc["BackgroundScopeGlobal"]);
        var status = window.GetVisualDescendants().OfType<TextBlock>().Single(t =>
            t.IsEffectivelyVisible && t.Text == model.Settings.BackgroundScopeStatus && t.Classes.Contains("cfp-caption"));
        var title = ((StackPanel)status.Parent!).Children.OfType<TextBlock>().Single(t => t != status);
        scope.BringIntoView();
        UiInteraction.Layout(window);
        Assert.False(title.IsEffectivelyVisible);
        Assert.True(scope.IsEffectivelyEnabled);
        status.BringIntoView();
        UiInteraction.Capture(window, "09-background-global");
        scope.BringIntoView();
        UiInteraction.Click(window, scope);
        Assert.True(title.IsEffectivelyVisible);
        Assert.Equal(model.SelectedInstance!.Name, title.Text);
        Assert.Equal(model.Settings.BackgroundScopeStatus, status.Text);
        status.BringIntoView();
        UiInteraction.Capture(window, "09-background-instance");
        global.BringIntoView();
        UiInteraction.Click(window, global);
        model.SelectedInstance = null;
        UiInteraction.Layout(window);
        Assert.False(title.IsEffectivelyVisible);
        Assert.True(status.IsEffectivelyVisible);
        Assert.False(scope.IsEffectivelyEnabled);
    }

    [AvaloniaFact]
    public async Task Logs_show_only_the_empty_message_until_a_file_is_available()
    {
        await using var fixture = CreateFixture();
        await fixture.PrepareAsync(ScreenshotState.InstanceDetail);
        var model = fixture.ViewModel;
        model.CurrentManageTab = "Logs";
        var window = fixture.Window;
        window.Width = window.MinWidth;
        window.Height = window.MinHeight;
        window.Show();
        window.DataContext = model;
        UiInteraction.Layout(window);

        var empty = Assert.Single(window.GetVisualDescendants().OfType<TextBlock>(),
            text => text.IsEffectivelyVisible && text.Text == model.Loc["NoLogs"]);
        var reader = Assert.Single(window.GetVisualDescendants().OfType<TextBox>(),
            box => box.IsReadOnly && AutomationProperties.GetName(box) == model.Loc["Logs"]);
        Assert.False(reader.IsEffectivelyVisible);

        model.InstanceLogs.Add(new("Player.log", Path.Combine(fixture.Instance.RootPath, "Player.log"), 32, DateTimeOffset.UtcNow));
        UiInteraction.Layout(window);
        Assert.False(empty.IsEffectivelyVisible);
        Assert.True(reader.IsEffectivelyVisible);
        var list = Assert.Single(window.GetVisualDescendants().OfType<ListBox>(),
            box => box.IsEffectivelyVisible && box.ItemsSource == model.InstanceLogs);
        Assert.InRange(Math.Abs(UiInteraction.Bounds(list, window).Bottom - UiInteraction.Bounds(reader, window).Bottom), 0, 8);
        Assert.True(reader.Bounds.Height > list.Bounds.Height * 0.8);
    }

    [AvaloniaFact]
    public async Task Instance_search_empty_actions_match_the_current_directory()
    {
        await using var fixture = CreateFixture();
        await fixture.PrepareAsync(ScreenshotState.InstanceSelection);
        var vm = fixture.ViewModel;
        var w = fixture.Window;
        w.Show();
        w.DataContext = vm;
        var directory = vm.Instances.SelectedGameDirectory;
        vm.SearchText = "no-match-281744";
        UiInteraction.Layout(w);
        Assert.Empty(vm.Instances.VisibleInstances);
        Button? Clear() => w.GetVisualDescendants().OfType<Button>().SingleOrDefault(b => b.IsEffectivelyVisible && Equals(b.Content, "清除搜索"));
        var clear = Clear();
        Assert.NotNull(clear);
        Assert.Contains(w.GetVisualDescendants().OfType<TextBlock>(), t => t.IsEffectivelyVisible && t.Text == "没有匹配的实例");
        UiInteraction.Click(w, clear);
        Assert.Equal(2, vm.Instances.VisibleInstances.Count);
        Assert.Same(directory, vm.Instances.SelectedGameDirectory);
        vm.Instances.Instances.Clear();
        vm.SearchText = " ";
        UiInteraction.Layout(w);
        Assert.Null(Clear());
        Assert.Contains(w.GetVisualDescendants().OfType<TextBlock>(), t => t.IsEffectivelyVisible && t.Text == vm.Loc["NoInstancesAction"]);
        vm.Instances.GameDirectories.Clear();
        UiInteraction.Layout(w);
        Assert.Null(Clear());
        Assert.Contains(w.GetVisualDescendants().OfType<TextBlock>(), t => t.IsEffectivelyVisible && t.Text == vm.Loc["NoGameDirectories"]);
    }

    [AvaloniaFact]
    public async Task Compact_speedrun_viewport_keeps_visible_switch_track_above_tabs()
    {
        await using var fixture = CreateFixture();
        await fixture.PrepareAsync(ScreenshotState.Speedrun);
        var model = fixture.ViewModel;
        model.SelectedLanguage = new(UiLanguage.English, "English");
        model.SelectedMotionPreference = new(UiMotionPreference.Off, model.Loc["MotionOff"]);
        var window = fixture.Window;
        window.Width = window.MinWidth;
        window.Height = window.MinHeight;
        window.Show();
        window.DataContext = model;
        UiInteraction.Layout(window);
        var viewport = window.FindControl<ScrollViewer>("SpeedrunWorkspace")!;
        var shakeLabel = Assert.Single(viewport.GetVisualDescendants().OfType<TextBlock>(), text =>
            text.IsEffectivelyVisible && text.Text == model.Loc["SpeedrunScreenShakeModifier"]);
        Assert.True(shakeLabel.TextLayout.WidthIncludingTrailingWhitespace <= shakeLabel.Bounds.Width + 1);
        var toggle = window.GetVisualDescendants().OfType<ToggleSwitch>().Single(t =>
            t.IsEffectivelyVisible && AutomationProperties.GetName(t) == model.Loc["SpeedrunTextMasher"]);
        var tabs = window.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("cfp-speedrun-tab-switch"));
        var tabBounds = UiInteraction.Bounds(tabs, window);
        void CheckVisibleTrack()
        {
            var bounds = UiInteraction.Bounds(toggle, window);
            foreach (double x in new[] { 5d, 12d, 22d })
            {
                var point = new Point(bounds.X + x, bounds.Center.Y);
                if (UiInteraction.Bounds(viewport, window).Contains(point)) UiInteraction.Hit(window, toggle, point);
            }
        }
        CheckVisibleTrack();
        viewport.ScrollToEnd();
        UiInteraction.Layout(window);
        CheckVisibleTrack();
        var toggleBounds = UiInteraction.Bounds(toggle, window);
        Assert.True(toggleBounds.Bottom <= tabBounds.Y);
        var last = viewport.GetVisualDescendants().OfType<TextBlock>().Single(t => t.IsEffectivelyVisible && t.Text == model.Loc["SpeedrunFeatureWarnings"]);
        Assert.True(UiInteraction.Bounds(last, window).Bottom <= tabBounds.Y + 1);
        var previous = model.RuntimePatchesTextMasher;
        UiInteraction.Click(window, toggle, new Point(toggleBounds.X + 12, toggleBounds.Center.Y));
        Assert.Equal(!previous, model.RuntimePatchesTextMasher);
        Assert.True(model.IsSpeedrunEnvironmentTab);
        UiInteraction.Capture(window, "03-speedrun-track");
        UiInteraction.Click(window, tabs.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.CommandParameter, "Activity")));
        Assert.True(model.IsSpeedrunActivityTab);
    }

    [AvaloniaFact]
    public async Task Speedrun_lss_binding_tracks_the_selected_instance_and_fits_its_card()
    {
        await using var fixture = CreateFixture();
        await fixture.PrepareAsync(ScreenshotState.Speedrun);
        var model = fixture.ViewModel;
        var original = model.SelectedSpeedrunInstance!;
        var bound = original with { Record = original.Record with { SpeedrunLiveSplitPath = @"D:\LiveSplit\练习分段 Any Percent.lss" } };
        model.SelectedSpeedrunInstance = bound;
        model.SpeedrunReportPath = Path.Combine(bound.RootPath, "verification.json");
        fixture.Window.Width = 1100;
        fixture.Window.Height = 720;
        fixture.Window.Show();
        fixture.Window.DataContext = model;
        model.Settings.SelectedMotionPreference = new(UiMotionPreference.Off, model.Loc["MotionOff"]);
        Dispatcher.UIThread.RunJobs();
        fixture.Window.UpdateLayout();
        var binding = fixture.Window.FindControl<Grid>("SpeedrunLiveSplitBinding")!;
        Assert.True(binding.IsEffectivelyVisible);
        Assert.Equal("练习分段 Any Percent.lss", model.SpeedrunLiveSplitName);
        Assert.True(model.HasSpeedrunLiveSplitBinding);
        var window = fixture.Window;
        var summary = window.FindControl<Border>("SpeedrunEnvironmentSummary")!;
        Rect ActionBounds(Button button)
        {
            Assert.True(button.IsEffectivelyVisible);
            var bounds = UiInteraction.Bounds(button, window);
            UiInteraction.Hit(window, button, bounds.Center);
            return bounds;
        }
        var folder = window.FindControl<Button>("SpeedrunOpenFolderButton")!;
        var delete = window.FindControl<Button>("SpeedrunDeleteButton")!;
        var actions = binding.Children.OfType<Button>().ToArray();
        Assert.Equal(2, actions.Length);
        var reportButtons = summary.GetVisualDescendants().OfType<Button>().Where(button =>
            AutomationProperties.GetName(button) == model.Loc["SpeedrunOpenReport"]
            || AutomationProperties.GetName(button) == model.Loc["SpeedrunCopyReportPath"]).ToArray();
        Assert.Equal(2, reportButtons.Length);
        Assert.Equal(ActionBounds(folder).Right, ActionBounds(actions[0]).Right);
        Assert.Equal(ActionBounds(delete).Right, ActionBounds(actions[1]).Right);
        Assert.Equal(ActionBounds(folder).Right, ActionBounds(reportButtons[0]).Right);
        Assert.Equal(ActionBounds(delete).Right, ActionBounds(reportButtons[1]).Right);
        if (Environment.GetEnvironmentVariable("CRYSTALFLY_UI_SCAN_DIR") is { Length: > 0 } output)
        {
            Directory.CreateDirectory(output);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(2);
            using var frame = fixture.Window.GetLastRenderedFrame();
            Assert.NotNull(frame);
            frame.Save(Path.Combine(output, "speedrun-livesplit.png"), new PngBitmapEncoderOptions());
        }
        model.SelectedSpeedrunInstance = original;
        Dispatcher.UIThread.RunJobs();
        Assert.False(model.HasSpeedrunLiveSplitBinding);
        Assert.Equal(model.Loc["SpeedrunLiveSplitChoose"], model.SpeedrunLiveSplitName);
        Assert.False(actions[1].IsVisible);
        model.SpeedrunReportPath = Path.Combine(original.RootPath, "verification.json");
        UiInteraction.Layout(window);
        Assert.Equal(ActionBounds(delete).Right, ActionBounds(actions[0]).Right);
        Assert.Equal(ActionBounds(reportButtons[1]).Right, ActionBounds(actions[0]).Right);
        UiInteraction.Capture(window, "speedrun-livesplit-unbound");
    }

    [AvaloniaFact]
    public async Task Speedrun_board_entries_select_all_and_individual_boards_at_minimum_width()
    {
        await using var fixture = CreateFixture();
        await fixture.PrepareAsync(ScreenshotState.SpeedrunActivity);
        fixture.ViewModel.SelectedLanguage = new(UiLanguage.English, "English");
        fixture.Window.Width = 900;
        fixture.Window.Height = 600;
        fixture.Window.Show();
        fixture.Window.DataContext = fixture.ViewModel;
        fixture.ViewModel.Settings.SelectedMotionPreference = new(UiMotionPreference.Off, fixture.ViewModel.Loc["MotionOff"]);
        Dispatcher.UIThread.RunJobs();
        fixture.Window.UpdateLayout();

        var filters = fixture.Window.FindControl<Grid>("SpeedrunBoardFilters")!;
        var buttons = filters.Children.OfType<Button>().ToArray();
        Assert.Equal(new[] { "All", "HollowKnight", "HollowKnightExtensions", "Silksong", "SilksongExtensions" },
            buttons.Select(button => Assert.IsType<string>(button.CommandParameter)));
        Assert.Same(buttons[0], Assert.Single(buttons, candidate => candidate.Classes.Contains("active")));
        foreach (var button in buttons)
        {
            Assert.True(button.IsEffectivelyVisible);
            var origin = Assert.IsType<Point>(button.TranslatePoint(default, fixture.Window));
            Assert.InRange(origin.X, 0, fixture.Window.ClientSize.Width - button.Bounds.Width);
            Assert.Equal(buttons[0].Bounds.Width, button.Bounds.Width, 1);
            var center = origin + new Point(button.Bounds.Width / 2, button.Bounds.Height / 2);
            fixture.Window.MouseDown(center, MouseButton.Left, RawInputModifiers.None);
            fixture.Window.MouseUp(center, MouseButton.Left, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(button.CommandParameter, fixture.ViewModel.SpeedrunActivityFilter);
            Assert.Same(button, Assert.Single(buttons, candidate => candidate.Classes.Contains("active")));
            foreach (var text in button.GetVisualDescendants().OfType<TextBlock>())
                Assert.True(text.TextLayout.WidthIncludingTrailingWhitespace <= text.Bounds.Width + 0.5, text.Text);
        }

        fixture.ViewModel.IsSpeedrunActivityLoading = true;
        fixture.ViewModel.SpeedrunActivityStatus = fixture.ViewModel.Loc["SpeedrunActivityLoading"];
        Dispatcher.UIThread.RunJobs();
        fixture.Window.UpdateLayout();
        var workspace = fixture.Window.FindControl<Grid>("SpeedrunActivityWorkspace")!;
        var list = fixture.Window.FindControl<ScrollViewer>("SpeedrunActivityList")!;
        var footer = fixture.Window.FindControl<Grid>("SpeedrunActivityFooter")!;
        var footerBottom = footer.TranslatePoint(new Point(0, footer.Bounds.Height), workspace)!.Value.Y;
        Assert.InRange(workspace.Bounds.Height - footerBottom, 0, 16);
        Assert.True(footer.TranslatePoint(default, fixture.Window)!.Value.Y > fixture.Window.ClientSize.Height - 150);
        var originalListHeight = list.Bounds.Height;
        fixture.Window.Width = 1100;
        fixture.Window.Height = 720;
        Dispatcher.UIThread.RunJobs();
        fixture.Window.UpdateLayout();
        Assert.Equal(120, list.Bounds.Height - originalListHeight, 1);
        var footerOrigin = footer.TranslatePoint(default, fixture.Window)!.Value;
        var tabSwitch = Assert.Single(fixture.Window.GetVisualDescendants().OfType<Border>(),
            border => border.Classes.Contains("cfp-speedrun-tab-switch"));
        Assert.True(footerOrigin.Y >= tabSwitch.TranslatePoint(default, fixture.Window)!.Value.Y);
        var board = new SpeedrunBoardDescriptor(SpeedrunGame.SilksongExtensions, "layout", "Layout", null, null, []);
        for (var index = 0; index < 40; index++)
        {
            var run = new SpeedrunPodiumEntry($"layout-{index}", 1, "Layout test runner", "PT1M", 60, null, null);
            fixture.ViewModel.VisibleSpeedrunActivities.Add(new(new(run.RunId, SpeedrunActivityKind.WorldRecord,
                board, run, DateTimeOffset.UtcNow), "World record", board.DisplayName));
        }
        Dispatcher.UIThread.RunJobs();
        fixture.Window.UpdateLayout();
        Assert.True(list.Extent.Height > list.Viewport.Height);
        list.Offset = new Vector(0, list.Extent.Height);
        fixture.Window.UpdateLayout();
        Assert.True(list.Offset.Y > 0);
        Assert.Equal(footerOrigin, footer.TranslatePoint(default, fixture.Window)!.Value);
        fixture.ViewModel.VisibleSpeedrunActivities.Clear();
        fixture.ViewModel.SelectSpeedrunActivityFilterCommand.Execute("All");
        fixture.Window.UpdateLayout();
        fixture.Window.MouseMove(new Point(1, 1), RawInputModifiers.None);
        AvaloniaHeadlessPlatform.ForceRenderTimerTick(2);
        if (Environment.GetEnvironmentVariable("CRYSTALFLY_UI_SCAN_DIR") is { Length: > 0 } output)
        {
            fixture.ViewModel.SpeedrunActivities.Clear();
            foreach (var (game, kind, place, label) in new[] {
                (SpeedrunGame.HollowKnight, SpeedrunActivityKind.WorldRecord, 1, "HK · Any%"),
                (SpeedrunGame.Silksong, SpeedrunActivityKind.TiedWorldRecord, 1, "Silksong · Any%"),
                (SpeedrunGame.HollowKnightExtensions, SpeedrunActivityKind.SecondPlace, 2, "HK Extensions · All Bosses"),
                (SpeedrunGame.SilksongExtensions, SpeedrunActivityKind.ThirdPlace, 3, "Silksong Extensions · All Bosses") })
            {
                var entry = new SpeedrunPodiumEntry("badge-" + game, place, "Runner " + (place + 1), "PT32M16S", 1936,
                    DateTimeOffset.Parse("2026-10-31T12:00:00Z"), "https://www.speedrun.com/");
                var descriptor = new SpeedrunBoardDescriptor(game, "badge", "Any%", null, null, []);
                var item = new SpeedrunActivityItemViewModel(new(entry.RunId, kind, descriptor, entry, DateTimeOffset.UtcNow), kind.ToString(), label);
                fixture.ViewModel.SpeedrunActivities.Add(item);
                fixture.ViewModel.VisibleSpeedrunActivities.Add(item);
            }
            list.Offset = default;
            Dispatcher.UIThread.RunJobs();
            fixture.Window.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(2);
            Directory.CreateDirectory(output);
            using var frame = fixture.Window.GetLastRenderedFrame();
            Assert.NotNull(frame);
            frame.Save(Path.Combine(output, "SpeedrunFourBoards.png"), new PngBitmapEncoderOptions());
            fixture.ViewModel.Loc.Apply(UiLanguage.SimplifiedChinese);
            fixture.ViewModel.SpeedrunActivityStatus = fixture.ViewModel.Loc["SpeedrunActivityLoading"];
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(2);
            using var chineseFrame = fixture.Window.GetLastRenderedFrame();
            Assert.NotNull(chineseFrame);
            chineseFrame.Save(Path.Combine(output, "SpeedrunFourBoards.zh-CN.png"), new PngBitmapEncoderOptions());
        }
    }

    [AvaloniaTheory]
    [InlineData(UiLanguage.SimplifiedChinese)]
    [InlineData(UiLanguage.English)]
    public async Task Save_actions_are_visible_without_scrolling_at_minimum_size(UiLanguage language)
    {
        await using var fixture = CreateFixture();
        await fixture.PrepareAsync(ScreenshotState.SaveEditor);
        fixture.ViewModel.Loc.Apply(language);
        fixture.Window.Width = fixture.Window.MinWidth;
        fixture.Window.Height = fixture.Window.MinHeight;
        fixture.Window.Show();
        fixture.Window.DataContext = fixture.ViewModel;
        Dispatcher.UIThread.RunJobs();
        fixture.Window.UpdateLayout();
        foreach (var command in new[] { fixture.ViewModel.SaveEditor!.SaveCommand, fixture.ViewModel.SaveEditor.ResetCommand })
        {
            var button = Assert.Single(fixture.Window.GetVisualDescendants().OfType<Button>(),
                button => ReferenceEquals(button.Command, command));
            var origin = Assert.IsType<Point>(button.TranslatePoint(default, fixture.Window));
            Assert.InRange(origin.X, 0, fixture.Window.ClientSize.Width - button.Bounds.Width);
            Assert.InRange(origin.Y, 0, fixture.Window.ClientSize.Height - button.Bounds.Height);
        }
    }

    [AvaloniaTheory]
    [Trait("Category", "VisualScan")]
    [InlineData(1100, 720, UiLanguage.SimplifiedChinese)]
    [InlineData(900, 600, UiLanguage.English)]
    [InlineData(880, 580, UiLanguage.SimplifiedChinese)]
    [InlineData(880, 580, UiLanguage.English)]
    public async Task Workspace_pages_render_for_ui_scan(int width, int height, UiLanguage language)
    {
        foreach (var state in new[]
        {
            ScreenshotState.Launch, ScreenshotState.InstanceSelection, ScreenshotState.InstanceDetail,
            ScreenshotState.InstalledModHealth, ScreenshotState.ModPresets, ScreenshotState.SaveEditor,
            ScreenshotState.MarketList, ScreenshotState.MarketDetail, ScreenshotState.Speedrun,
            ScreenshotState.SpeedrunActivity, ScreenshotState.GameVersions, ScreenshotState.Settings
        })
        {
            await using var fixture = CreateFixture();
            await fixture.PrepareAsync(state);
            fixture.ViewModel.Loc.Apply(language);
            InvokeRebuildSettingOptions(fixture.ViewModel);
            fixture.Window.Width = width;
            fixture.Window.Height = height;
            fixture.Window.Show();
            fixture.Window.DataContext = fixture.ViewModel;
            Capture(state.ToString());
            if (state == ScreenshotState.Settings)
            {
                fixture.ViewModel.CurrentSettingsSection = "Network";
                Capture("SettingsNetwork");
            }
            if (state == ScreenshotState.GameVersions)
            {
                fixture.ViewModel.CurrentDownloadSection = "DownloadQueue";
                Capture("DownloadQueueEmpty");
                var commands = new[] { fixture.ViewModel.DownloadCenter.RetryAllCommand,
                    fixture.ViewModel.DownloadCenter.PauseAllCommand, fixture.ViewModel.DownloadCenter.ResumeAllCommand,
                    fixture.ViewModel.DownloadCenter.ClearCompletedCommand };
                var actions = fixture.Window.GetVisualDescendants().OfType<Button>()
                    .Where(button => commands.Contains(button.Command)).ToArray();
                Assert.Equal(4, actions.Length);
                Assert.All(actions, button => Assert.False(button.IsEffectivelyVisible));
                fixture.ViewModel.DownloadCenter.DownloadQueueGroups.Add(new(new DownloadQueueGroup
                {
                    Id = "ui-scan", Name = "DebugMod", TargetInstanceName = fixture.Instance.Name,
                    State = DownloadQueueGroupState.Completed
                }, fixture.ViewModel.Loc));
                Capture("DownloadQueue");
                Assert.All(actions, button =>
                {
                    Assert.True(button.IsEffectivelyVisible);
                    Assert.Equal(AutomationProperties.GetName(button), ToolTip.GetTip(button));
                });
            }

            void Capture(string name)
            {
                Dispatcher.UIThread.RunJobs();
                fixture.Window.UpdateLayout();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick(2);
                using var frame = fixture.Window.GetLastRenderedFrame();
                Assert.NotNull(frame);
                if (Environment.GetEnvironmentVariable("CRYSTALFLY_UI_SCAN_DIR") is { Length: > 0 } output)
                {
                    if (width == 900) output = Path.Combine(output, "900x600-English");
                    if (width == 880) output = Path.Combine(output, $"880x580-{language}");
                    Directory.CreateDirectory(output);
                    frame.Save(Path.Combine(output, name + ".png"), new PngBitmapEncoderOptions());
                }
            }
        }
    }
}
