using Avalonia.Input;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Crystalfly.App.ViewModels;
using Crystalfly.App.ViewModels.Dialogs;
using Crystalfly.App.Views;
using Crystalfly.App.Views.Dialogs;
using Crystalfly.Core.Configuration;
using Crystalfly.Core.Instances;
using Crystalfly.Core.Models;
using Ursa.Controls;

namespace Crystalfly.App.Tests.Ui;

public sealed class DialogLayoutRegressionTests
{
    [AvaloniaTheory]
    [InlineData(GameId.HollowKnight, "skip")]
    [InlineData(GameId.Silksong, "steam")]
    [InlineData(GameId.HollowKnight, "close")]
    [InlineData(GameId.Silksong, "replace")]
    [InlineData(GameId.HollowKnight, "empty-folder")]
    [InlineData(GameId.Silksong, "replace-at-folder-confirmation")]
    public async Task First_run_waits_for_directory_flow_in_its_own_window(GameId game, string ending)
    {
        var root = Path.Combine(Path.GetTempPath(), "Crystalfly.Discovery", Guid.NewGuid().ToString("N"));
        var language = game == GameId.Silksong ? UiLanguage.English : UiLanguage.SimplifiedChinese;
        await CrystalflySettingsStore.SaveAsync(Path.Combine(root, "settings.json"),
            new() { OfflineMode = true, CheckForUpdates = false, SelectedGameId = game, Language = language });
        await using var model = new MainViewModel(root, sharedLocalLowPathOverride: Path.Combine(root, "saves"), discoverDirectoriesOnStartup: true);
        var picking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var folder = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var window = new MainWindow(_ => { picking.SetResult(); return folder.Task; }) { Width = 900, Height = 600 };
        var b = new GameDirectoryCandidateItemViewModel(new()
        { Path = Path.Combine(root, "steamapps", "common", "B"), DisplayName = "B", Source = GameDirectorySourceKind.Steam });
        model.Instances.GameDirectoryDiscoveryRequested += () =>
        {
            model.Instances.GameDirectoryCandidates.Add(new(new() { Path = Path.Combine(root, "A"), DisplayName = "A" }));
            model.Instances.GameDirectoryCandidates.Add(b);
        };
        window.Show();
        window.DataContext = model;
        try
        {
            await model.InitializeAsync();
            UiInteraction.Layout(window);
            var discovery = Assert.Single(window.GetVisualDescendants().OfType<GameDirectoryDiscoveryDialogView>());
            var vm = Assert.IsType<GameDirectoryDiscoveryDialogViewModel>(discovery.DataContext);
            Assert.Empty(window.GetVisualDescendants().OfType<OnboardingDialogView>());
            Assert.Contains(model.SelectedGameName, vm.Title, StringComparison.Ordinal);
            Assert.DoesNotContain("{0}", vm.Title);
            if (ending == "close" || ending == "replace")
            {
                if (ending == "close") window.Close();
                else window.DataContext = null;
                vm.SkipCommand.Execute(null);
                UiInteraction.Layout(window);
                Assert.Empty(window.GetVisualDescendants().OfType<OnboardingDialogView>());
                return;
            }
            if (ending is "empty-folder" or "replace-at-folder-confirmation")
            {
                var add = discovery.GetVisualDescendants().OfType<Button>().Single(c => c.Command == vm.AddCustomCommand);
                UiInteraction.Click(window, add);
                await picking.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Empty(window.GetVisualDescendants().OfType<OnboardingDialogView>());
                var empty = Directory.CreateDirectory(Path.Combine(root, "empty")).FullName;
                folder.SetResult(empty);
                await UiInteraction.UntilAsync(() => window.GetVisualDescendants().OfType<ConfirmationDialogView>().Any());
                var confirmation = window.GetVisualDescendants().OfType<ConfirmationDialogView>().Single();
                var prompt = Assert.IsType<ConfirmationDialogViewModel>(confirmation.DataContext);
                Assert.Equal(empty, prompt.Target);
                Assert.Empty(window.GetVisualDescendants().OfType<OnboardingDialogView>());
                if (ending == "replace-at-folder-confirmation")
                {
                    window.DataContext = null;
                    UiInteraction.Layout(window);
                    Assert.Empty(window.GetVisualDescendants().OfType<ConfirmationDialogView>());
                    Assert.Empty(window.GetVisualDescendants().OfType<OnboardingDialogView>());
                    return;
                }
                UiInteraction.Click(window, confirmation.GetVisualDescendants().OfType<Button>().Single(c => c.Command == prompt.CancelCommand));
                Assert.Empty(model.Instances.GameDirectories);
            }
            else if (ending == "steam")
            {
                var confirm = discovery.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, vm.ConfirmText));
                Assert.False(confirm.IsEffectivelyEnabled);
                vm.ConfirmCommand.Execute(null);
                Assert.True(discovery.IsEffectivelyVisible);
                var box = discovery.GetVisualDescendants().OfType<CheckBox>().Single(c => c.DataContext == b);
                Assert.True(box.Focus());
                UiInteraction.Key(window, Key.Space, PhysicalKey.Space);
                Assert.True(b.IsConfirmed);
                Assert.False(vm.Candidates[0].IsConfirmed);
                Assert.True(confirm.IsEffectivelyEnabled);
                UiInteraction.Key(window, Key.Space, PhysicalKey.Space);
                Assert.False(b.IsConfirmed);
                Assert.False(confirm.IsEffectivelyEnabled);
                UiInteraction.Key(window, Key.Space, PhysicalKey.Space);
                var controls = discovery.GetVisualDescendants().OfType<Button>().ToArray();
                var scan = controls.Single(c => c.Command == vm.ScanCommand);
                var add = controls.Single(c => c.Command == vm.AddCustomCommand);
                var skip = controls.Single(c => c.Command == vm.SkipCommand);
                Assert.True(UiInteraction.Bounds(scan, window).Y < UiInteraction.Bounds(skip, window).Y);
                Assert.True(UiInteraction.Bounds(skip, window).X < UiInteraction.Bounds(confirm, window).X);
                Assert.True(scan.Focus(NavigationMethod.Tab));
                var expected = new Button[] { scan, add, controls.OfType<CheckBox>().First(), box, skip, confirm };
                var reached = new List<Button> { scan };
                for (var i = 0; i < 12 && reached[^1] != confirm; i++)
                {
                    UiInteraction.Key(window, Key.Tab, PhysicalKey.Tab);
                    if (window.FocusManager!.GetFocusedElement() is Button focused && expected.Contains(focused))
                        reached.Add(focused);
                }
                Assert.Equal(expected, reached);
                UiInteraction.Click(window, confirm);
                await UiInteraction.UntilAsync(() => window.GetVisualDescendants().OfType<SteamDirectoryRiskDialogView>().Any());
                Assert.Empty(window.GetVisualDescendants().OfType<OnboardingDialogView>());
                var risk = Assert.Single(window.GetVisualDescendants().OfType<SteamDirectoryRiskDialogView>());
                Assert.Contains(risk.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == b.Path);
                UiInteraction.Click(window, risk.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, model.Loc["Cancel"])));
                Assert.Empty(model.Instances.GameDirectories);
            }
            else UiInteraction.Click(window, discovery.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, vm.SkipText)));
            await UiInteraction.UntilAsync(() => window.GetVisualDescendants().OfType<OnboardingDialogView>().Any());
            Assert.Single(window.GetVisualDescendants().OfType<OnboardingDialogView>());
            Assert.Empty(window.GetVisualDescendants().OfType<GameDirectoryDiscoveryDialogView>());
        }
        finally
        {
            foreach (var dialog in window.GetVisualDescendants().OfType<CustomDialogControl>().ToArray()) dialog.Close();
            typeof(MainWindow).GetField("closeAfterDispose", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, true);
            window.Close();
            await model.DisposeAsync();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [AvaloniaTheory]
    [InlineData("discovery", UiLanguage.SimplifiedChinese)]
    [InlineData("discovery", UiLanguage.English)]
    [InlineData("mod-pack", UiLanguage.SimplifiedChinese)]
    [InlineData("mod-pack", UiLanguage.English)]
    [InlineData("update-available", UiLanguage.English)]
    [InlineData("update-error", UiLanguage.SimplifiedChinese)]
    [InlineData("update-error", UiLanguage.English)]
    [InlineData("update-notes-error", UiLanguage.SimplifiedChinese)]
    [InlineData("update-notes-error", UiLanguage.English)]
    public async Task Dialog_content_and_actions_fit_the_minimum_window(string kind, UiLanguage language)
    {
        using var temp = Crystalfly.App.Tests.ViewModels.TempDirectory.Create();
        await using var owner = new MainViewModel(temp.DirectoryPath);
        owner.SelectedLanguage = new(language, language.ToString());
        var loc = owner.Loc;
        Task<ApplicationUpdateDialogResult>? updateResult = null;
        var window = new MainWindow
        {
            RequestedThemeVariant = language == UiLanguage.English ? ThemeVariant.Light : ThemeVariant.Dark
        };
        window.Width = window.MinWidth;
        window.Height = window.MinHeight;
        window.Show();
        try
        {
            var options = new OverlayDialogOptions
            {
                TopLevelHashCode = window.GetHashCode(), CanLightDismiss = false,
                CanDragMove = false, IsCloseButtonVisible = true, CanResize = false
            };
            switch (kind)
            {
                case "discovery":
                    var candidates = new[]
                    {
                        new GameDirectoryCandidateItemViewModel(new GameDirectoryCandidate
                        {
                            Path = @"D:\Games\Hollow Knight\" + new string('x', 160),
                            DisplayName = "Hollow Knight custom installation with separate practice saves and community speedrunning tools",
                            Source = GameDirectorySourceKind.Custom
                        })
                    };
                    _ = OverlayDialog.ShowCustomAsync<GameDirectoryDiscoveryDialogView,
                        GameDirectoryDiscoveryDialogViewModel, GameDirectoryDiscoveryDialogResult>(
                        new(string.Format(loc.Culture, loc["GameDirectoryDiscoveryTitle"], loc["GameHollowKnight"]), loc["GameDirectoryDiscoveryHint"], candidates,
                            loc["ScanGameDirectories"], loc["AddGameDirectory"], loc["ConfirmAddDirectories"], loc["SkipForNow"]),
                        MainWindow.OverlayHostId, options);
                    break;
                case "mod-pack":
                    _ = OverlayDialog.ShowCustomAsync<ModPackEditorDialogView, ModPackEditorDialogViewModel, ModPackEditorDialogResult?>(
                        new(loc["CreateModPack"], loc["CreateModPackHint"], "Practice", ModPresetApplyMode.Append,
                            loc["PresetName"], loc["PresetMode"], loc["PresetModeAppend"], loc["PresetModeExact"],
                            loc["Confirm"], loc["Cancel"]), MainWindow.OverlayHostId, options);
                    break;
                case "update-available":
                case "update-error":
                case "update-notes-error":
                    var notes = kind == "update-notes-error"
                        ? string.Join("\n\n", Enumerable.Repeat("## Release notes\nImproves application reliability and compatibility.", 30))
                        : "Release notes";
                    // Use localized text so exception translation cannot condense the scrolling fixture to one line.
                    var detail = language == UiLanguage.SimplifiedChinese
                        ? "更新下载失败。请检查网络连接后重试。"
                        : "The update download failed. Retry after checking the network connection.";
                    var update = new ApplicationUpdateDialogViewModel(loc, "1.1.6", notes,
                        (_, _) => throw new IOException(string.Join(Environment.NewLine, Enumerable.Repeat(detail, 24))));
                    if (kind != "update-available") await update.UpdateCommand.ExecuteAsync(null);
                    updateResult = OverlayDialog.ShowCustomAsync<ApplicationUpdateDialogView, ApplicationUpdateDialogViewModel, ApplicationUpdateDialogResult>(
                        update, MainWindow.OverlayHostId, options);
                    break;
            }

            CustomDialogControl? dialog = null;
            for (var i = 0; i < 50 && dialog is null; i++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10);
                dialog = window.GetVisualDescendants().OfType<CustomDialogControl>().SingleOrDefault();
            }
            Assert.NotNull(dialog);
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(2);
            if (kind == "discovery")
            {
                var candidate = Assert.Single(dialog.GetVisualDescendants().OfType<CheckBox>());
                var item = Assert.IsType<GameDirectoryCandidateItemViewModel>(candidate.DataContext);
                foreach (var value in new[] { item.DisplayName, item.Path })
                {
                    var label = Assert.Single(dialog.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == value);
                    Assert.Equal(TextTrimming.CharacterEllipsis, label.TextTrimming);
                    Assert.Equal(value, ToolTip.GetTip(label));
                    Assert.True(label.Bounds.Width > 0);
                    bool previous = item.IsConfirmed;
                    UiInteraction.Click(window, candidate, UiInteraction.Bounds(label, window).Center);
                    Assert.Equal(!previous, item.IsConfirmed);
                }
            }
            if (Environment.GetEnvironmentVariable("CRYSTALFLY_CAPTURE_DIALOG_AUDIT") == "1")
            {
                var directory = new DirectoryInfo(AppContext.BaseDirectory);
                while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Crystalfly.slnx")))
                    directory = directory.Parent;
                Assert.NotNull(directory);
                var output = Path.Combine(directory.FullName, "artifacts", "goal-review", "round-01");
                Directory.CreateDirectory(output);
                using var frame = Assert.IsType<WriteableBitmap>(window.GetLastRenderedFrame());
                frame.Save(Path.Combine(output, $"{kind}-{language}.jpg"), new JpegBitmapEncoderOptions { Quality = 95 });
            }

            var heading = Assert.Single(dialog.GetVisualDescendants().OfType<TextBlock>(),
                text => text.Classes.Contains("cfp-section-title"));
            Assert.True(heading.Margin.Right >= 32,
                $"{kind}: dialog heading lacks right clearance for close button ({heading.Margin}).");
            Assert.Equal(TextWrapping.Wrap, heading.TextWrapping);
            var headingOrigin = Assert.IsType<Point>(heading.TranslatePoint(default, window));
            Assert.True(headingOrigin.Y >= 0 && headingOrigin.Y + heading.Bounds.Height <= window.ClientSize.Height + 1,
                $"{kind}: the dialog title is clipped vertically at {headingOrigin} ({heading.Bounds}).");
            var closeButton = dialog.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(button => button.Name == "PART_CloseButton" && button.IsEffectivelyVisible);
            if (closeButton is not null)
            {
                var closeOrigin = Assert.IsType<Point>(closeButton.TranslatePoint(default, window));
                Assert.True(headingOrigin.X + heading.Bounds.Width <= closeOrigin.X + 0.5,
                    $"{kind}: dialog heading overlaps close button ({headingOrigin.X + heading.Bounds.Width:F1} > {closeOrigin.X:F1}).");
            }
            if (kind.EndsWith("-error", StringComparison.Ordinal))
            {
                var error = Assert.Single(dialog.GetVisualDescendants().OfType<Border>(),
                    border => border.Name == "UpdateErrorBorder");
                Assert.DoesNotContain("cfp-error", error.Classes);
                Assert.Equal(new CornerRadius(8), error.CornerRadius);
                Assert.Equal(new Thickness(1), error.BorderThickness);
                Assert.Equal(new Thickness(12, 10), error.Padding);

                var scroll = Assert.Single(error.GetVisualDescendants().OfType<ScrollViewer>());
                var errorText = Assert.Single(scroll.GetVisualDescendants().OfType<TextBlock>(),
                    text => text.Name == "UpdateErrorText");
                Assert.True(scroll.Extent.Height > scroll.Viewport.Height);
                Assert.True(scroll.Bounds.Height <= 120);
                Assert.True(errorText.Margin.Right >= 12,
                    $"{kind}: error text lacks right scrollbar clearance ({errorText.Margin}).");

                var textRight = Assert.IsType<Point>(errorText.TranslatePoint(new Point(errorText.Bounds.Width, 0), scroll)).X;
                Assert.True(scroll.Bounds.Width - textRight >= 12,
                    $"{kind}: error text sits too close to the scrollbar ({scroll.Bounds.Width - textRight:F1}px).");

                var lineTop = 0.0;
                foreach (var line in errorText.TextLayout.TextLines)
                {
                    if (lineTop < scroll.Viewport.Height - 0.5)
                    {
                        Assert.True(lineTop + line.Height <= scroll.Viewport.Height + 0.5,
                            $"{kind}: visible error line is clipped at {lineTop + line.Height:F1}px > {scroll.Viewport.Height:F1}px.");
                    }
                    lineTop += line.Height;
                }
            }

            if (kind.StartsWith("update-", StringComparison.Ordinal))
            {
                var buttons = dialog.GetVisualDescendants().OfType<Button>()
                    .Where(b => b.IsEffectivelyVisible && b.Command is not null).OrderBy(b => UiInteraction.Bounds(b, window).X).ToArray();
                Assert.Equal(new[] { loc["Later"], loc["SkipThisVersion"], loc[kind == "update-available" ? "UpdateNow" : "Retry"] }, buttons.Select(b => b.Content));
                Assert.Same(buttons[0], window.FocusManager!.GetFocusedElement());
                foreach (var next in buttons.Skip(1))
                {
                    UiInteraction.Key(window, Key.Tab, PhysicalKey.Tab);
                    Assert.Same(next, window.FocusManager.GetFocusedElement());
                }
            }
            var actions = dialog.GetVisualDescendants().OfType<Button>()
                .Where(button => button.IsEffectivelyVisible && button.Command is not null).ToArray();
            Assert.NotEmpty(actions);
            foreach (var button in actions)
            {
                var origin = Assert.IsType<Point>(button.TranslatePoint(default, window));
                Assert.True(origin.Y >= 0 && origin.Y + button.Bounds.Height <= window.ClientSize.Height + 1,
                    $"{kind}: action '{button.Content}' is outside the window at {origin} ({button.Bounds}).");
                Assert.True(origin.X >= 0 && origin.X + button.Bounds.Width <= window.ClientSize.Width + 1,
                    $"{kind}: action '{button.Content}' is clipped horizontally at {origin} ({button.Bounds}).");
            }
            foreach (var text in dialog.GetVisualDescendants().OfType<TextBlock>().Where(text =>
                         text.IsEffectivelyVisible && !string.IsNullOrWhiteSpace(text.Text) &&
                         text.FindAncestorOfType<TextBox>() is null && text.TextTrimming == TextTrimming.None))
            {
                Assert.True(text.TextLayout.WidthIncludingTrailingWhitespace <= text.Bounds.Width + 1,
                    $"{kind}: '{text.Text}' needs {text.TextLayout.WidthIncludingTrailingWhitespace:F1}px, has {text.Bounds.Width:F1}px.");
                var origin = Assert.IsType<Point>(text.TranslatePoint(default, window));
                Assert.True(origin.X >= -1 && origin.X + text.Bounds.Width <= window.ClientSize.Width + 1,
                    $"{kind}: '{text.Text}' extends past the window horizontally.");
            }
            if (updateResult is not null)
            {
                bool skip = kind == "update-available";
                var exit = actions.Single(b => Equals(b.Content, loc[skip ? "SkipThisVersion" : "Later"]));
                Assert.True(exit.Focus(NavigationMethod.Tab));
                Assert.Same(exit, window.FocusManager!.GetFocusedElement());
                UiInteraction.Key(window, Key.Enter, PhysicalKey.Enter);
                Assert.Equal(skip ? ApplicationUpdateDialogResult.SkipVersion : ApplicationUpdateDialogResult.Later, await updateResult);
            }
        }
        finally
        {
            foreach (var dialog in window.GetVisualDescendants().OfType<CustomDialogControl>().ToArray())
                dialog.Close();
            typeof(MainWindow).GetField("closeAfterDispose", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, true);
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Close_button_dialogs_reserve_right_title_clearance_and_wrap()
    {
        UserControl[] dialogs =
        [
            new AccentColorDialogView(),
            new ApplicationUpdateDialogView(),
            new CommunityLinkDialogView(),
            new ConfirmationDialogView(),
            new DependencyPlanDialogView(),
            new GameDirectoryDiscoveryDialogView(),
            new HistoricalManifestDialogView(),
            new LaunchIssuesDialogView(),
            new MarketInstallDialogView(),
            new ModCatalogMatchDialogView(),
            new ModPackEditorDialogView(),
            new OnboardingDialogView(),
            new SteamDeviceConfirmationDialogView(),
            new SteamDirectoryRiskDialogView(),
            new SteamGuardDialogView(),
            new InstanceDeletionDialogView(),
            new TextInputDialogView(),
            new ThunderstoreConfirmationDialogView()
        ];

        foreach (var dialog in dialogs)
        {
            var heading = dialog.GetLogicalDescendants()
                .OfType<TextBlock>()
                .First(text => text.Classes.Contains("cfp-section-title"));
            Assert.True(heading.Margin.Right >= 32,
                $"{dialog.GetType().Name}: dialog heading lacks right clearance for close button ({heading.Margin}).");
            Assert.Equal(TextWrapping.Wrap, heading.TextWrapping);

            foreach (var box in dialog.GetLogicalDescendants().OfType<TextBox>())
            {
                Assert.True(box.Classes.Contains("cfp-input"),
                    $"{dialog.GetType().Name}: TextBox is missing cfp-input class.");
            }
        }
    }

    [AvaloniaFact]
    public async Task Filter_dropdowns_have_initial_defaults_before_catalog_load()
    {
        using var temp = Crystalfly.App.Tests.ViewModels.TempDirectory.Create();
        await using var model = new MainViewModel(temp.DirectoryPath);

        Assert.NotEmpty(model.ModManagement.ModStatusOptions);
        Assert.NotNull(model.ModManagement.SelectedModStatusOption);
        Assert.NotEmpty(model.Thunderstore.Categories);
        Assert.NotNull(model.Thunderstore.Category);
        Assert.NotNull(model.Thunderstore.InstalledStatus);
    }
}
