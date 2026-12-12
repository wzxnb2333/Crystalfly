using System.Diagnostics;
using System.Reflection;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Crystalfly.App.Downloads;
using Crystalfly.App.ViewModels;
using Crystalfly.App.ViewModels.Dialogs;
using Crystalfly.App.Views;
using Crystalfly.Core.Configuration;
using Crystalfly.Core.Instances;
using Crystalfly.Core.Models;
using Crystalfly.Core.Mods;
using Crystalfly.App.Views.Dialogs;
using Crystalfly.Core.Serialization;
using Ursa.Controls;

namespace Crystalfly.App.Tests.Ui;

public sealed class ModMarketRenderingTests
{
    [AvaloniaTheory]
    [InlineData(1)]
    [InlineData(200)]
    public async Task Market_plan_keeps_targets_footer_and_english_badges_readable(int count)
    {
        using var directory = Crystalfly.App.Tests.ViewModels.TempDirectory.Create();
        var root = directory.DirectoryPath;
        await using var model = new MainViewModel(root, sharedLocalLowPathOverride: Path.Combine(root, "saves"));
        model.SelectedLanguage = new(UiLanguage.English, "English");
        model.IsOfflineMode = true;
        model.CurrentPage = "Downloads";
        model.CurrentDownloadSection = "ModMarket";
        var names = Enumerable.Range(1, count).Select(i => $"练习扩展 {i} + Advanced movement tools {i:000}").ToArray();
        foreach (var id in new[] { "first", "second" })
            model.MarketInstallTargets.Add(new(new(Instance(id, id, Path.Combine(root, id)), "1.5.78", "API", 0),
                "1.5.78", "API", "Ready", true, false));
        model.SelectedMarketInstallTarget = model.MarketInstallTargets[0];
        var items = new[] { "Loader package", "Dependency package" }.Concat(names).Select((name, i) => new ModInstallPlanItem
        {
            Name = name, Id = $"item-{i}", Kind = i switch { 0 => ModInstallPlanItemKind.Loader, 1 => ModInstallPlanItemKind.Dependency, _ => ModInstallPlanItemKind.Mod },
            Version = "1.2.3", State = ModInstallPlanItemState.NeedsInstall, LoaderId = "api", Reason = ""
        }).ToArray();
        using var dialog = new MarketInstallDialogViewModel(model, names,
            (target, _) => Task.FromResult(new ModInstallPlan { ModId = "test", InstanceId = target.Instance.Record.Id,
                InstanceName = target.DisplayName, Items = items }));
        await dialog.LoadPlanAsync();
        var window = new MainWindow { Width = 900, Height = 600 };
        window.Show();
        window.DataContext = model;
        try
        {
            var result = OverlayDialog.ShowCustomAsync<MarketInstallDialogView, MarketInstallDialogViewModel, bool>(
                dialog, MainWindow.OverlayHostId, new OverlayDialogOptions { TopLevelHashCode = window.GetHashCode() });
            UiInteraction.Layout(window);
            var view = Assert.Single(window.GetVisualDescendants().OfType<MarketInstallDialogView>());
            var scroll = view.GetVisualDescendants().OfType<ScrollViewer>().First();
            Assert.True(scroll.Viewport.Height >= 140, $"Scrollable height: {scroll.Viewport.Height} DIP");
            var header = view.GetVisualDescendants().OfType<TextBlock>().Single(c => c.Parent is Grid && Grid.GetRow(c) == 1);
            Assert.Equal(count == 1 ? names[0] : string.Format(model.Loc.Culture, model.Loc["SelectedModCount"], count), header.Text);
            if (count > 1) Assert.Contains(scroll.GetVisualDescendants().OfType<TextBlock>(), c => c.Text == string.Join(" + ", names));
            var targets = view.GetVisualDescendants().OfType<RadioButton>().ToArray();
            UiInteraction.Click(window, targets[1]);
            Assert.Same(model.MarketInstallTargets[1], model.SelectedMarketInstallTarget);
            var actions = view.GetVisualDescendants().OfType<Button>().Where(b => b.Command == dialog.CancelCommand || b.Command == dialog.InstallCommand).ToArray();
            Assert.Equal(2, actions.Length);
            foreach (var button in actions)
                UiInteraction.Hit(window, button, UiInteraction.Bounds(button, window).Center);
            var rows = view.GetVisualDescendants().OfType<Grid>().Where(g => g.DataContext is MarketInstallPlanItemViewModel && g.ColumnDefinitions.Count == 3).ToArray();
            Assert.Equal(count + 2, rows.Length);
            var nameX = UiInteraction.Bounds(rows[0].Children[1], window).X;
            foreach (var row in rows)
            {
                var badge = row.Children[0].GetVisualDescendants().OfType<TextBlock>().Single();
                var measured = new TextBlock { Text = badge.Text, FontFamily = badge.FontFamily, FontWeight = badge.FontWeight, FontSize = badge.FontSize };
                measured.Measure(Size.Infinity);
                Assert.True(measured.DesiredSize.Width <= badge.Bounds.Width + 1,
                    $"{badge.Text}: needs {measured.DesiredSize.Width}, arranged {badge.Bounds.Width} DIP");
                Assert.Equal(nameX, UiInteraction.Bounds(row.Children[1], window).X);
                Assert.True(row.Children[2].Bounds.Right <= row.Bounds.Width + 1);
            }
            scroll.ScrollToEnd();
            UiInteraction.Layout(window);
            var last = rows[^1].GetVisualDescendants().OfType<TextBlock>().Single(c => c.Text == names[^1]);
            Assert.True(UiInteraction.Bounds(scroll, window).Contains(UiInteraction.Bounds(last, window).Center));
            UiInteraction.Hit(window, last, UiInteraction.Bounds(last, window).Center);
            var state = rows[^1].Children[2].GetVisualDescendants().OfType<TextBlock>().First();
            var stateBounds = UiInteraction.Bounds(state, window);
            UiInteraction.Hit(window, state, new Point(stateBounds.Right - 1, stateBounds.Center.Y));
            UiInteraction.Capture(window, $"16-18-install-plan-{count}");
            UiInteraction.Click(window, actions.Single(b => b.Command == dialog.CancelCommand));
            Assert.False(await result);
        }
        finally { CloseImmediately(window); }
    }

    [AvaloniaFact]
    public async Task Market_shift_click_highlights_multiple_mods_and_opens_one_combined_plan()
    {
        var context = await ShowReadyMarketInstallAsync();
        var model = context.ViewModel;
        try
        {
            context.Dialog.Close();
            model.BackToMarketCommand.Execute(null);
            var catalogField = typeof(MainViewModel).GetField("catalog", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var original = Assert.Single(((GameCatalog)catalogField.GetValue(model)!).Mods);
            var dependency = original with { Id = "library", Name = "Shared library", Dependencies = [] };
            catalogField.SetValue(model, new GameCatalog { Mods = [dependency,
                original with { Dependencies = ["library"] },
                original with { Id = "second", Name = "Second Mod", Dependencies = ["library"] }] });
            typeof(MainViewModel).GetMethod("RebuildMarketCatalog", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(model, null);
            Dispatcher.UIThread.RunJobs();
            var list = context.Window.GetVisualDescendants().OfType<ListBox>()
                .Single(item => item.Classes.Contains("cfp-market-list") && item.IsEffectivelyVisible);
            Assert.Empty(list.GetVisualDescendants().OfType<CheckBox>());
            foreach (var id in new[] { original.Id, "second", original.Id, original.Id })
            {
                var row = list.GetVisualDescendants().OfType<Button>()
                    .Single(item => item.DataContext is MarketModItemViewModel mod && mod.Id == id);
                var point = row.TranslatePoint(new Point(row.Bounds.Width / 2, row.Bounds.Height / 2), context.Window)!.Value;
                context.Window.MouseDown(point, MouseButton.Left, RawInputModifiers.Shift);
                context.Window.MouseUp(point, MouseButton.Left, RawInputModifiers.Shift);
                context.Window.MouseMove(new Point(1, 1), RawInputModifiers.None);
                Dispatcher.UIThread.RunJobs();
                Assert.False(model.IsMarketDetail);
                var selected = ((MarketModItemViewModel)row.DataContext!).IsSelected;
                Assert.Equal(selected, row.Classes.Contains("cfp-batch-selected"));
                if (selected) Assert.True(Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(row.Background).Color.A > 0);
            }
            Assert.Equal(2, model.SelectedMarketModCount);
            var screenshotRoot = Environment.GetEnvironmentVariable("CRYSTALFLY_BATCH_MOD_PREVIEW_DIR");
            if (!string.IsNullOrWhiteSpace(screenshotRoot))
            {
                Directory.CreateDirectory(screenshotRoot);
                context.Window.CaptureRenderedFrame()!.Save(Path.Combine(screenshotRoot, "hk-market-selection.png"), new PngBitmapEncoderOptions());
            }
            model.MarketSearchText = "Second";
            Assert.True(Assert.Single(model.VisibleMarketDisplayMods).IsSelected);
            model.MarketSearchText = "";
            Dispatcher.UIThread.RunJobs();
            var open = context.Window.GetVisualDescendants().OfType<Button>()
                .Single(item => item.IsEffectivelyVisible && Equals(item.Content, model.Loc["InstallSelectedMods"]));
            open.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForConditionAsync(() => GetDialogs(context.Window).Length == 1, TimeSpan.FromSeconds(5));
            var dialog = Assert.Single(GetDialogs(context.Window));
            var install = dialog.GetVisualDescendants().OfType<Button>()
                .Single(item => AutomationProperties.GetName(item) == model.Loc["AddToDownloadQueue"]);
            var dialogModel = Assert.IsType<MarketInstallDialogViewModel>(install.DataContext);
            await WaitForConditionAsync(() => !dialogModel.IsPlanLoading, TimeSpan.FromSeconds(5));
            Assert.Null(dialogModel.DialogError);
            Assert.Equal(4, dialogModel.PlanItems.Count);
            Assert.True(dialogModel.CanInstall);
            Assert.Single(dialogModel.Targets);
            Assert.Contains("Sample Mod", dialogModel.ModName);
            Assert.Contains("Second Mod", dialogModel.ModName);
            if (!string.IsNullOrWhiteSpace(screenshotRoot))
                context.Window.CaptureRenderedFrame()!.Save(Path.Combine(screenshotRoot, "hk-batch-install-plan.png"), new PngBitmapEncoderOptions());
            dialogModel.CancelCommand.Execute(null);
        }
        finally { await CloseReadyMarketInstallAsync(context); }
    }

    [AvaloniaFact]
    public void Market_list_items_receive_pointer_clicks()
    {
        var (window, viewModel) = Show(page: "Downloads", downloadSection: "ModMarket");
        var mods = Enumerable.Range(0, 20)
            .Select(i => new ModManifest
            {
                Id = "mod-" + i,
                Name = "Mod Number " + i,
                Version = "1.0.0",
                DownloadUrl = "https://example.invalid/mod-" + i + ".zip",
                Sha256 = new string('0', 64),
                LoaderId = "sample-loader"
            })
            .ToArray();
        foreach (var mod in mods)
        {
            viewModel.VisibleMarketDisplayMods.Add(new MarketModItemViewModel(
                mod, null, new Dictionary<string, string>(), chinese: false));
        }
        Dispatcher.UIThread.RunJobs();

        try
        {
            var list = window.GetVisualDescendants()
                .OfType<ListBox>()
                .Single(control => control.Classes.Contains("cfp-market-list") && control.IsEffectivelyVisible);
            var button = list.GetVisualDescendants().OfType<Button>()
                .First(item => item.IsEffectivelyVisible && item is not CheckBox);
            var center = button.TranslatePoint(
                new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window) ?? default;
            Assert.NotEqual(default, center);

            // The pointer event must reach the item instead of being swallowed
            // by an overlapping sibling surface (regression: always-visible
            // section scroll viewers sat above the market and captured hits).
            window.MouseDown(center, MouseButton.Left, RawInputModifiers.None);
            window.MouseUp(center, MouseButton.Left, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal("Mod Number 0", viewModel.SelectedMarketMod?.Name);
            Assert.True(viewModel.IsMarketDetail);
        }
        finally
        {
            CloseImmediately(window);
        }
    }

    [AvaloniaFact]
    public void Market_list_scrolls_with_the_mouse_wheel()
    {
        var (window, viewModel) = Show(page: "Downloads", downloadSection: "ModMarket");
        for (var i = 0; i < 40; i++)
        {
            viewModel.VisibleMarketDisplayMods.Add(new MarketModItemViewModel(
                new ModManifest
                {
                    Id = "mod-" + i,
                    Name = "Mod Number " + i,
                    Version = "1.0.0",
                    DownloadUrl = "https://example.invalid/mod-" + i + ".zip",
                    Sha256 = new string('0', 64),
                    LoaderId = "sample-loader"
                },
                null,
                new Dictionary<string, string>(),
                chinese: false));
        }
        Dispatcher.UIThread.RunJobs();

        try
        {
            var list = window.GetVisualDescendants()
                .OfType<ListBox>()
                .Single(control => control.Classes.Contains("cfp-market-list") && control.IsEffectivelyVisible);
            var scroll = list.Scroll!;
            Assert.True(scroll.Extent.Height > scroll.Viewport.Height,
                "List content must overflow its viewport for the wheel test to be meaningful.");
            var center = list.TranslatePoint(
                new Point(list.Bounds.Width / 2, list.Bounds.Height / 2), window) ?? default;
            Assert.NotEqual(default, center);

            window.MouseWheel(center, new Vector(0, -120), RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();

            Assert.True(scroll.Offset.Y > 0,
                $"Wheel event did not scroll the market list (offset stayed {scroll.Offset.Y}).");
        }
        finally
        {
            CloseImmediately(window);
        }
    }

    [AvaloniaFact]
    public void Game_versions_section_receives_pointer_hits_when_selected()
    {
        var (window, viewModel) = Show(page: "Downloads", downloadSection: "GameVersions");
        try
        {
            var viewer = window.GetVisualDescendants().OfType<ScrollViewer>()
                .Single(scroll => scroll.Classes.Contains("cfp-subpage")
                    && scroll.IsEffectivelyVisible);
            var downloadButton = viewer.GetVisualDescendants().OfType<Button>()
                .Single(button => button.IsEffectivelyVisible
                    && button.Classes.Contains("cfp-primary")
                    && button.Command == viewModel.DownloadBuildCommand);
            var center = downloadButton.TranslatePoint(
                new Point(downloadButton.Bounds.Width / 2, downloadButton.Bounds.Height / 2), window) ?? default;
            Assert.NotEqual(default, center);

            // The game versions surface must not be shadowed by the other
            // (hidden) download sections.
            var hit = window.InputHitTest(center) as Control;
            Assert.NotNull(hit);
            Assert.True(downloadButton.IsVisualAncestorOf(hit) || hit.IsVisualAncestorOf(downloadButton),
                $"Hit at the download button landed on {hit.GetType().Name} instead.");
        }
        finally
        {
            CloseImmediately(window);
        }
    }

    [AvaloniaFact]
    public void Market_is_a_single_virtualized_list_with_focusable_item_buttons()
    {
        var (window, viewModel) = Show(page: "Downloads", downloadSection: "ModMarket");
        var manifest = new ModManifest
        {
            Id = "sample-mod",
            Name = "Sample Mod",
            Description = "A useful practice tool.",
            Version = "1.0.0",
            DownloadUrl = "https://example.invalid/sample.zip",
            Sha256 = new string('0', 64),
            LoaderId = "sample-loader"
        };
        viewModel.VisibleMarketDisplayMods.Add(new MarketModItemViewModel(
            manifest,
            null,
            new Dictionary<string, string>(),
            chinese: false));
        Dispatcher.UIThread.RunJobs();

        try
        {
            var list = window.GetVisualDescendants()
                .OfType<ListBox>()
                .Single(control => control.IsEffectivelyVisible && control.Classes.Contains("cfp-market-list"));
            Assert.NotNull(list.ItemsPanel);

            var itemButton = list.GetVisualDescendants()
                .OfType<Button>()
                .Single(button => button.IsEffectivelyVisible && button is not CheckBox);
            Assert.True(itemButton.Focusable);
            Assert.Equal("Sample Mod", AutomationProperties.GetName(itemButton));
            Assert.Contains(itemButton.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "A useful practice tool.");
            var title = itemButton.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Text == "Sample Mod");
            var version = itemButton.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Text == "1.0.0");
            Assert.InRange(Math.Abs(title.TranslatePoint(default, itemButton)!.Value.Y - version.TranslatePoint(default, itemButton)!.Value.Y), 0, 1);
            Assert.True(version.TranslatePoint(default, itemButton)!.Value.X > title.TranslatePoint(default, itemButton)!.Value.X);
        }
        finally
        {
            CloseImmediately(window);
        }
    }
    [AvaloniaFact]
    public async Task Market_install_dialog_lists_targets_and_disables_blocked_instances()
    {
        var root = Path.Combine(Path.GetTempPath(), "crystalfly-ui", Guid.NewGuid().ToString("N"));
        var normalRoot = Path.Combine(root, "versions", "practice");
        var speedrunRoot = Path.Combine(root, "versions", "race");
        Directory.CreateDirectory(normalRoot);
        Directory.CreateDirectory(speedrunRoot);
        var mod = new ModManifest
        {
            Id = "sample-mod",
            Name = "Sample Mod",
            Version = "1.0.0",
            DownloadUrl = "https://example.invalid/sample.zip",
            Sha256 = new string('0', 64),
            LoaderId = "modding-api-77",
            SupportedBuildIds = ["1.5.78.11833"]
        };
        var viewModel = new MainViewModel(Path.Combine(root, "app-data"))
        {
            CurrentPage = "Downloads",
            CurrentDownloadSection = "ModMarket",
            VersionRoot = Path.Combine(root, "versions"),
            SelectedMarketMod = mod
        };
        typeof(MainViewModel).GetField("catalog", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(viewModel, new GameCatalog
            {
                Loaders =
                [
                    new LoaderManifest
                    {
                        Id = "modding-api-77",
                        Name = "Modding API v77",
                        Version = "77",
                        DownloadUrl = "https://example.invalid/loader.zip",
                        Sha256 = new string('1', 64),
                        SupportedBuildIds = ["1.5.78.11833"]
                    }
                ],
                Mods = [mod]
            });
        viewModel.Instances.Instances.Add(new InstanceItemViewModel(
            Instance("practice", "Practice", normalRoot),
            "1.5.78.11833",
            "Vanilla",
            0));
        viewModel.Instances.Instances.Add(new InstanceItemViewModel(
            Instance("race", "Race", speedrunRoot) with { Purpose = InstancePurpose.OfficialSpeedrun },
            "1.5.78.11833",
            "Vanilla",
            0));
        var window = new MainWindow { Width = 900, Height = 600 };
        window.Show();
        window.DataContext = viewModel;
        Dispatcher.UIThread.RunJobs();

        try
        {
            var install = window.GetVisualDescendants()
                .OfType<Button>()
                .Single(button => button.IsEffectivelyVisible
                    && AutomationProperties.GetName(button) == viewModel.Loc["InstallModTitle"]);
            install.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            CustomDialogControl[] dialogs = [];
            for (var attempt = 0; attempt < 50 && dialogs.Length == 0; attempt++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10);
                dialogs = window.GetVisualDescendants().OfType<CustomDialogControl>().ToArray();
            }

            var dialog = Assert.Single(dialogs);
            var dialogView = Assert.Single(dialog.GetVisualDescendants()
                .OfType<Crystalfly.App.Views.Dialogs.MarketInstallDialogView>());
            Assert.InRange(dialogView.Bounds.Height, 420, 520);
            var targetButtons = dialog.GetVisualDescendants().OfType<RadioButton>().ToArray();
            Assert.Equal(2, targetButtons.Length);
            var availableTarget = Assert.Single(targetButtons, target => target.IsEnabled);
            Assert.Single(targetButtons, target => !target.IsEnabled);
            Assert.Equal("Practice", AutomationProperties.GetName(availableTarget));
            Assert.Contains(targetButtons, target => AutomationProperties.GetName(target) == "Race");
            Assert.True(availableTarget.IsChecked);
            Assert.True(availableTarget.IsFocused);
            Assert.Contains(dialog.GetVisualDescendants().OfType<Button>(), button =>
                AutomationProperties.GetName(button) == viewModel.Loc["AddToDownloadQueue"]);
            Assert.Contains(dialog.GetVisualDescendants().OfType<TextBlock>(), text =>
                text.Text?.Contains("Modding API v77", StringComparison.OrdinalIgnoreCase) == true);
            dialog.Close();
        }
        finally
        {
            CloseImmediately(window);
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Market_install_dialog_does_not_open_after_market_selection_changes(bool selectAnotherMod)
    {
        var root = Path.Combine(Path.GetTempPath(), "crystalfly-ui", Guid.NewGuid().ToString("N"));
        var instanceRoot = Path.Combine(root, "versions", "slow");
        var managedRoot = Path.Combine(instanceRoot, "hollow_knight_Data", "Managed");
        var stateRoot = Path.Combine(root, "versions", ".crystalfly", "instances", "slow");
        Directory.CreateDirectory(managedRoot);
        Directory.CreateDirectory(stateRoot);
        var hookPath = Path.Combine(managedRoot, "MMHOOK_Assembly-CSharp.dll");
        await using (var hook = new FileStream(hookPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            hook.SetLength(64L * 1024 * 1024);
        }
        await Crystalfly.Core.Serialization.AtomicJsonStore.WriteAsync(
            Path.Combine(stateRoot, "loader.json"),
            new InstalledPackageReceipt
            {
                PackageId = "modding-api-77",
                LoaderState = LoaderState.ModdingApi,
                Files =
                [
                    new InstalledFileReceipt
                    {
                        RelativePath = "hollow_knight_Data/Managed/MMHOOK_Assembly-CSharp.dll",
                        Sha256 = new string('0', 64)
                    }
                ]
            });
        var first = new ModManifest
        {
            Id = "first-mod",
            Name = "First Mod",
            Version = "1.0.0",
            DownloadUrl = "https://example.invalid/first.zip",
            Sha256 = new string('1', 64),
            LoaderId = "modding-api-77",
            SupportedBuildIds = ["1.5.78.11833"]
        };
        var second = first with { Id = "second-mod", Name = "Second Mod" };
        var viewModel = new MainViewModel(Path.Combine(root, "app-data"))
        {
            CurrentPage = "Downloads",
            CurrentDownloadSection = "ModMarket",
            VersionRoot = Path.Combine(root, "versions"),
            SelectedMarketMod = first
        };
        typeof(MainViewModel).GetField("catalog", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(viewModel, new GameCatalog { Mods = [first, second] });
        viewModel.Instances.Instances.Add(new InstanceItemViewModel(
            Instance("slow", "Slow", instanceRoot),
            "1.5.78.11833",
            "Modding API v77",
            0));
        var window = new MainWindow { Width = 900, Height = 600 };
        window.Show();
        window.DataContext = viewModel;
        Dispatcher.UIThread.RunJobs();

        try
        {
            var install = window.GetVisualDescendants()
                .OfType<Button>()
                .Single(button => button.IsEffectivelyVisible
                    && AutomationProperties.GetName(button) == viewModel.Loc["InstallModTitle"]);
            install.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(viewModel.PrepareMarketInstallTargetsCommand.IsRunning);

            viewModel.SelectedMarketMod = selectAnotherMod ? second : null;
            await WaitForConditionAsync(
                () => !viewModel.PrepareMarketInstallTargetsCommand.IsRunning,
                TimeSpan.FromSeconds(10));
            Dispatcher.UIThread.RunJobs();

            Assert.False(viewModel.PrepareMarketInstallTargetsCommand.IsRunning);
            Assert.Empty(GetDialogs(window));
        }
        finally
        {
            foreach (var dialog in GetDialogs(window))
            {
                dialog.Close();
            }
            CloseImmediately(window);
            await viewModel.DisposeAsync();
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [AvaloniaFact]
    public async Task Market_install_dialog_allows_only_one_preparation_and_one_dialog()
    {
        var context = await ShowSlowMarketInstallAsync();
        try
        {
            context.InstallButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(context.ViewModel.PrepareMarketInstallTargetsCommand.IsRunning);

            context.InstallButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            for (var attempt = 0;
                 attempt < 100 && context.ViewModel.PrepareMarketInstallTargetsCommand.IsRunning;
                 attempt++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10);
            }
            Dispatcher.UIThread.RunJobs();

            Assert.False(context.ViewModel.PrepareMarketInstallTargetsCommand.IsRunning);
            var dialog = Assert.Single(GetDialogs(context.Window));
            var preparationCommand = context.ViewModel.PrepareMarketInstallTargetsCommand;
            var completedPreparation = preparationCommand.ExecutionTask;
            Assert.NotNull(completedPreparation);
            var preparationRestartCount = 0;
            preparationCommand.PropertyChanged += (_, eventArgs) =>
            {
                if (eventArgs.PropertyName == nameof(preparationCommand.IsRunning)
                    && preparationCommand.IsRunning)
                {
                    preparationRestartCount++;
                }
            };

            context.InstallButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            for (var attempt = 0; attempt < 10; attempt++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10);
            }

            Assert.Equal(0, preparationRestartCount);
            Assert.False(preparationCommand.IsRunning);
            Assert.Same(completedPreparation, preparationCommand.ExecutionTask);
            Assert.Same(dialog, Assert.Single(GetDialogs(context.Window)));
            dialog.Close();
        }
        finally
        {
            await CloseSlowMarketInstallAsync(context);
        }
    }

    private static async Task WaitForConditionAsync(Func<bool> condition, TimeSpan timeout)
    {
        var started = Stopwatch.StartNew();
        while (!condition())
        {
            if (started.Elapsed >= timeout)
            {
                throw new TimeoutException($"Condition was not satisfied within {timeout}.");
            }
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }
    }

    [AvaloniaFact]
    public async Task Market_install_success_closes_overlay()
    {
        var context = await ShowReadyMarketInstallAsync();
        try
        {
            var install = context.Dialog.GetVisualDescendants().OfType<Button>()
                .Single(button => AutomationProperties.GetName(button)
                    == context.ViewModel.Loc["AddToDownloadQueue"]);

            install.Command!.Execute(install.CommandParameter);
            for (var attempt = 0; attempt < 100 && GetDialogs(context.Window).Length > 0; attempt++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10);
            }

            Assert.Empty(GetDialogs(context.Window));
            Assert.Null(context.ViewModel.ErrorMessage);
            await context.ViewModel.DownloadCenter.DownloadQueue.WaitForIdleAsync();
            Assert.True(File.Exists(context.InstalledModPath));
        }
        finally
        {
            await CloseReadyMarketInstallAsync(context);
        }
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Market_install_missing_sidecar_uses_backup_or_fails_safely(bool keepBackup)
    {
        var context = await ShowReadyMarketInstallAsync();
        var releaseInstall = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? heldOperation = null;
        try
        {
            var dialogViewModel = Assert.IsType<MarketInstallDialogViewModel>(context.Dialog.DataContext);
            var coordinator = Assert.IsType<InstanceOperationCoordinator>(typeof(MainViewModel)
                .GetField("instanceOperationCoordinator", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(context.ViewModel));
            var coordinatorEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            heldOperation = coordinator.RunAsync("practice", async cancellationToken =>
            {
                coordinatorEntered.SetResult();
                await releaseInstall.Task.WaitAsync(cancellationToken);
            });
            await coordinatorEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var install = context.Dialog.GetVisualDescendants().OfType<Button>()
                .Single(button => AutomationProperties.GetName(button)
                    == context.ViewModel.Loc["AddToDownloadQueue"]);

            install.Command!.Execute(install.CommandParameter);
            for (var attempt = 0; attempt < 100 && GetDialogs(context.Window).Length > 0; attempt++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10);
            }
            Dispatcher.UIThread.RunJobs();

            Assert.Empty(GetDialogs(context.Window));
            Assert.Null(context.ViewModel.ErrorMessage);
            Assert.Null(dialogViewModel.DialogError);

            File.Delete(InstanceSidecar.GetMarkerPath(context.InstanceRoot));
            if (!keepBackup)
            {
                File.Delete(InstanceSidecar.GetMarkerPath(context.InstanceRoot) + ".bak");
            }
            releaseInstall.SetResult();
            await heldOperation;
            await context.ViewModel.DownloadCenter.DownloadQueue.WaitForIdleAsync();

            var group = Assert.Single(context.ViewModel.DownloadCenter.DownloadQueue.Groups);
            if (keepBackup)
            {
                Assert.Equal(DownloadQueueGroupState.Completed, group.State);
                Assert.True(File.Exists(context.InstalledModPath));
                return;
            }
            Assert.Equal(DownloadQueueGroupState.Failed, group.State);
            Assert.Equal(DownloadQueueItemState.Failed,
                Assert.Single(group.Items, item => item.Kind == DownloadQueueItemKind.Loader).State);
            Assert.Equal(DownloadQueueItemState.Blocked,
                Assert.Single(group.Items, item => item.Kind == DownloadQueueItemKind.Mod).State);
            Assert.Contains(".crystalfly-instance.json", group.Error, StringComparison.Ordinal);
            Assert.False(File.Exists(context.InstalledModPath));
        }
        finally
        {
            releaseInstall.TrySetResult();
            if (heldOperation is not null)
            {
                await heldOperation;
            }
            await CloseReadyMarketInstallAsync(context);
        }
    }

    [AvaloniaFact]
    public async Task Closing_main_window_during_market_target_preparation_is_handled()
    {
        var context = await ShowSlowMarketInstallAsync();
        try
        {
            context.InstallButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(context.ViewModel.PrepareMarketInstallTargetsCommand.IsRunning);

            context.Window.Close();
            for (var attempt = 0;
                 attempt < 100 && context.ViewModel.PrepareMarketInstallTargetsCommand.IsRunning;
                 attempt++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10);
            }
            Dispatcher.UIThread.RunJobs();

            Assert.False(context.ViewModel.PrepareMarketInstallTargetsCommand.IsRunning);
            Assert.False(context.Window.IsVisible);
            Assert.Empty(GetDialogs(context.Window));
        }
        finally
        {
            await CloseSlowMarketInstallAsync(context);
        }
    }

    [AvaloniaFact]
    public async Task Market_install_dialog_cannot_close_while_an_install_is_busy()
    {
        var root = Path.Combine(Path.GetTempPath(), "crystalfly-ui", Guid.NewGuid().ToString("N"));
        var mod = new ModManifest
        {
            Id = "sample-mod",
            Name = "Sample Mod",
            Version = "1.0.0",
            DownloadUrl = "https://example.invalid/sample.zip",
            Sha256 = new string('0', 64),
            LoaderId = "modding-api-77",
            SupportedBuildIds = ["1.5.78.11833"]
        };
        var viewModel = new MainViewModel(Path.Combine(root, "app-data"))
        {
            CurrentPage = "Downloads",
            CurrentDownloadSection = "ModMarket",
            VersionRoot = Path.Combine(root, "versions"),
            SelectedMarketMod = mod
        };
        var window = new MainWindow { Width = 900, Height = 600 };
        window.Show();
        window.DataContext = viewModel;
        Dispatcher.UIThread.RunJobs();

        try
        {
            var install = window.GetVisualDescendants()
                .OfType<Button>()
                .Single(button => button.IsEffectivelyVisible
                    && AutomationProperties.GetName(button) == viewModel.Loc["InstallModTitle"]);
            install.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            CustomDialogControl[] dialogs = [];
            for (var attempt = 0; attempt < 50 && dialogs.Length == 0; attempt++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10);
                dialogs = GetDialogs(window);
            }

            var dialog = Assert.Single(dialogs);
            var cancel = dialog.GetVisualDescendants()
                .OfType<Button>()
                .Single(button => AutomationProperties.GetName(button) == viewModel.Loc["Cancel"]);
            viewModel.Loading.Start(viewModel.Loc["LoadingModInstall"], "Practice", "Example Mod");
            viewModel.IsBusy = true;
            UiInteraction.Layout(window);
            var progress = dialog.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Name == "MarketSelectionStatus");
            Assert.True(progress.IsEffectivelyVisible);
            Assert.Equal(viewModel.Loading.Message, progress.Text);
            viewModel.Loading.Step("2 / 3 · Another Mod");
            UiInteraction.Layout(window);
            Assert.Contains("2 / 3 · Another Mod", progress.Text);
            Assert.True(UiInteraction.Bounds(dialog, window).Contains(UiInteraction.Bounds(progress, window).Center));

            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            Dispatcher.UIThread.RunJobs();
            Assert.Contains(dialog, GetDialogs(window));

            Assert.NotNull(cancel.Command);
            cancel.Command.Execute(cancel.CommandParameter);
            Dispatcher.UIThread.RunJobs();
            Assert.Contains(dialog, GetDialogs(window));

            dialog.Close();
            Dispatcher.UIThread.RunJobs();
            Assert.Contains(dialog, GetDialogs(window));

            viewModel.IsBusy = false;
            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            Dispatcher.UIThread.RunJobs();
            Assert.DoesNotContain(dialog, GetDialogs(window));
        }
        finally
        {
            viewModel.IsBusy = false;
            foreach (var dialog in GetDialogs(window))
            {
                dialog.Close();
            }
            CloseImmediately(window);
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [AvaloniaFact]
    public async Task Main_window_cannot_close_while_an_install_is_busy()
    {
        var (window, viewModel) = Show(page: "Downloads", downloadSection: "ModMarket");
        try
        {
            viewModel.IsBusy = true;
            window.Close();
            Dispatcher.UIThread.RunJobs();
            Assert.True(window.IsVisible);

            viewModel.IsBusy = false;
            window.Close();
            for (var attempt = 0; attempt < 50 && window.IsVisible; attempt++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10);
            }

            Assert.False(window.IsVisible);
        }
        finally
        {
            viewModel.IsBusy = false;
            if (window.IsVisible)
            {
                CloseImmediately(window);
            }
        }
    }

    private static InstanceRecord Instance(string id, string name, string rootPath) => new()
    {
        Id = id,
        Name = name,
        RootPath = rootPath,
        BuildId = "1.5.78.11833",
        CreatedAt = DateTimeOffset.UtcNow
    };

    private static async Task<ReadyMarketInstallContext> ShowReadyMarketInstallAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "crystalfly-ui", Guid.NewGuid().ToString("N"));
        var versionRoot = Path.Combine(root, "versions");
        var instanceRoot = Path.Combine(versionRoot, "practice");
        var managedRoot = Path.Combine(instanceRoot, "hollow_knight_Data", "Managed");
        var stateRoot = Path.Combine(versionRoot, ".crystalfly", "instances", "practice");
        var cacheRoot = Path.Combine(versionRoot, ".crystalfly", "packages");
        Directory.CreateDirectory(managedRoot);
        Directory.CreateDirectory(stateRoot);
        Directory.CreateDirectory(cacheRoot);

        var loaderPath = Path.Combine(managedRoot, "MMHOOK_Assembly-CSharp.dll");
        await File.WriteAllTextAsync(loaderPath, "loader");
        await AtomicJsonStore.WriteAsync(
            Path.Combine(stateRoot, "loader.json"),
            new InstalledPackageReceipt
            {
                PackageId = "modding-api-77",
                LoaderState = LoaderState.ModdingApi,
                IsVerified = true,
                Files =
                [
                    new InstalledFileReceipt
                    {
                        RelativePath = "hollow_knight_Data/Managed/MMHOOK_Assembly-CSharp.dll",
                        Sha256 = FileSha256(loaderPath)
                    }
                ]
            });

        var packagePath = Path.Combine(root, "mod.zip");
        CreateZip(packagePath, "mod.dll", "mod");
        var packageHash = FileSha256(packagePath);
        File.Copy(packagePath, Path.Combine(cacheRoot, $"{packageHash}.zip"));
        var mod = new ModManifest
        {
            Id = "sample-mod",
            Name = "Sample Mod",
            Version = "1.0.0",
            DownloadUrl = "https://example.invalid/sample.zip",
            SizeBytes = new FileInfo(packagePath).Length,
            Sha256 = packageHash,
            LoaderId = "modding-api-77",
            SupportedBuildIds = ["1.5.78.11833"]
        };
        var instance = Instance("practice", "Practice", instanceRoot);
        await InstanceSidecar.SaveAsync(instance);
        var viewModel = new MainViewModel(
            Path.Combine(root, "app-data"),
            launchOverride: null,
            downloadOverride: null,
            disposeSteamOverride: null,
            gameProcessRunningOverride: static () => false)
        {
            CurrentPage = "Downloads",
            CurrentDownloadSection = "ModMarket",
            VersionRoot = versionRoot,
            SelectedMarketMod = mod
        };
        typeof(MainViewModel).GetField("catalog", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(viewModel, new GameCatalog { Mods = [mod] });
        viewModel.Instances.Instances.Add(new InstanceItemViewModel(
            instance,
            "1.5.78.11833",
            "Modding API v77",
            0));
        var window = new MainWindow { Width = 900, Height = 600 };
        window.Show();
        window.DataContext = viewModel;
        Dispatcher.UIThread.RunJobs();
        var openDialog = window.GetVisualDescendants().OfType<Button>()
            .Single(button => button.IsEffectivelyVisible
                && AutomationProperties.GetName(button) == viewModel.Loc["InstallModTitle"]);
        openDialog.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        CustomDialogControl[] dialogs = [];
        for (var attempt = 0; attempt < 100 && dialogs.Length == 0; attempt++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
            dialogs = GetDialogs(window);
        }

        return new ReadyMarketInstallContext(
            root,
            window,
            viewModel,
            Assert.Single(dialogs),
            instanceRoot,
            Path.Combine(managedRoot, "Mods", "Sample Mod", "mod.dll"));
    }

    private static async Task CloseReadyMarketInstallAsync(ReadyMarketInstallContext context)
    {
        context.ViewModel.IsBusy = false;
        foreach (var dialog in GetDialogs(context.Window))
        {
            dialog.Close();
        }
        CloseImmediately(context.Window);
        await context.ViewModel.DisposeAsync();
        if (Directory.Exists(context.Root))
        {
            Directory.Delete(context.Root, recursive: true);
        }
    }

    private static void CreateZip(string path, string entryName, string contents)
    {
        using var archive = System.IO.Compression.ZipFile.Open(path, System.IO.Compression.ZipArchiveMode.Create);
        using var writer = new StreamWriter(archive.CreateEntry(entryName).Open());
        writer.Write(contents);
    }

    private static string FileSha256(string path) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));

    private sealed record ReadyMarketInstallContext(
        string Root,
        MainWindow Window,
        MainViewModel ViewModel,
        CustomDialogControl Dialog,
        string InstanceRoot,
        string InstalledModPath);

    private static async Task<SlowMarketInstallContext> ShowSlowMarketInstallAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "crystalfly-ui", Guid.NewGuid().ToString("N"));
        var instanceRoot = Path.Combine(root, "versions", "slow");
        var managedRoot = Path.Combine(instanceRoot, "hollow_knight_Data", "Managed");
        var stateRoot = Path.Combine(root, "versions", ".crystalfly", "instances", "slow");
        Directory.CreateDirectory(managedRoot);
        Directory.CreateDirectory(stateRoot);
        var hookPath = Path.Combine(managedRoot, "MMHOOK_Assembly-CSharp.dll");
        await using (var hook = new FileStream(hookPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            hook.SetLength(64L * 1024 * 1024);
        }
        await Crystalfly.Core.Serialization.AtomicJsonStore.WriteAsync(
            Path.Combine(stateRoot, "loader.json"),
            new InstalledPackageReceipt
            {
                PackageId = "modding-api-77",
                LoaderState = LoaderState.ModdingApi,
                Files =
                [
                    new InstalledFileReceipt
                    {
                        RelativePath = "hollow_knight_Data/Managed/MMHOOK_Assembly-CSharp.dll",
                        Sha256 = new string('0', 64)
                    }
                ]
            });
        var mod = new ModManifest
        {
            Id = "first-mod",
            Name = "First Mod",
            Version = "1.0.0",
            DownloadUrl = "https://example.invalid/first.zip",
            Sha256 = new string('1', 64),
            LoaderId = "modding-api-77",
            SupportedBuildIds = ["1.5.78.11833"]
        };
        var viewModel = new MainViewModel(Path.Combine(root, "app-data"))
        {
            CurrentPage = "Downloads",
            CurrentDownloadSection = "ModMarket",
            VersionRoot = Path.Combine(root, "versions"),
            SelectedMarketMod = mod
        };
        typeof(MainViewModel).GetField("catalog", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(viewModel, new GameCatalog { Mods = [mod] });
        viewModel.Instances.Instances.Add(new InstanceItemViewModel(
            Instance("slow", "Slow", instanceRoot),
            "1.5.78.11833",
            "Modding API v77",
            0));
        var window = new MainWindow { Width = 900, Height = 600 };
        window.Show();
        window.DataContext = viewModel;
        Dispatcher.UIThread.RunJobs();
        var installButton = window.GetVisualDescendants()
            .OfType<Button>()
            .Single(button => button.IsEffectivelyVisible
                && AutomationProperties.GetName(button) == viewModel.Loc["InstallModTitle"]);
        return new(root, window, viewModel, installButton);
    }

    private static async Task CloseSlowMarketInstallAsync(SlowMarketInstallContext context)
    {
        context.ViewModel.IsBusy = false;
        foreach (var dialog in GetDialogs(context.Window))
        {
            dialog.Close();
        }
        if (context.Window.IsVisible)
        {
            CloseImmediately(context.Window);
        }
        await context.ViewModel.DisposeAsync();
        for (var attempt = 0;
             attempt < 100 && context.ViewModel.PrepareMarketInstallTargetsCommand.IsRunning;
             attempt++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }
        Dispatcher.UIThread.RunJobs();
        if (Directory.Exists(context.Root))
        {
            Directory.Delete(context.Root, recursive: true);
        }
    }

    private sealed record SlowMarketInstallContext(
        string Root,
        MainWindow Window,
        MainViewModel ViewModel,
        Button InstallButton);

    private static CustomDialogControl[] GetDialogs(MainWindow window) =>
        window.GetVisualDescendants().OfType<CustomDialogControl>().ToArray();

    private static (MainWindow Window, MainViewModel ViewModel) Show(
        string page,
        string? manageTab = null,
        string? downloadSection = null,
        int width = 900,
        int height = 600,
        UiLanguage language = UiLanguage.SimplifiedChinese)
    {
        var viewModel = new MainViewModel(Path.Combine(Path.GetTempPath(), "crystalfly-ui", Guid.NewGuid().ToString("N")))
        {
            CurrentPage = page,
            CurrentManageTab = manageTab ?? "Overview",
            CurrentDownloadSection = downloadSection ?? "GameVersions"
        };
        viewModel.Loc.Apply(language);

        var window = new MainWindow { Width = width, Height = height };
        window.Show();
        window.DataContext = viewModel;
        Dispatcher.UIThread.RunJobs();
        return (window, viewModel);
    }

    private static void CloseImmediately(MainWindow window)
    {
        typeof(MainWindow)
            .GetField("closeAfterDispose", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(window, true);
        window.Close();
    }
}
