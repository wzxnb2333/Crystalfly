using System.Reflection;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Crystalfly.App.ViewModels;
using Crystalfly.App.ViewModels.Dialogs;
using Crystalfly.App.Views;
using Crystalfly.App.Views.Dialogs;
using Crystalfly.Core.Configuration;
using Crystalfly.Core.Models;
using Ursa.Controls;

namespace Crystalfly.App.Tests.Ui;

public sealed class LayoutRenderingTests
{
    [AvaloniaTheory]
    [InlineData(UiLanguage.SimplifiedChinese, 1100)]
    [InlineData(UiLanguage.English, 880)]
    public async Task About_contributor_cards_align_and_open_the_matching_profiles(UiLanguage language, int width)
    {
        using var temp = Crystalfly.App.Tests.ViewModels.TempDirectory.Create();
        await using var model = new MainViewModel(temp.DirectoryPath) { CurrentPage = "Settings" };
        model.Loc.Apply(language);
        model.Settings.CurrentSettingsSection = "About";
        var opened = new List<Uri>();
        var window = new MainWindow
        {
            Width = width, Height = 580, LaunchExternalUri = opened.Add,
            RequestedThemeVariant = language == UiLanguage.English ? ThemeVariant.Light : ThemeVariant.Dark
        };
        window.Show();
        window.DataContext = model;
        try
        {
            UiInteraction.Layout(window);
            Button Card(string name) => window.GetVisualDescendants().OfType<Button>().Single(button =>
                button.IsEffectivelyVisible && button.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == name));

            var author = Card("叫我撒汤");
            var tester = Card("千幽信岚");
            await UiInteraction.WaitForHitTargetsAsync(window, author, tester);
            var left = UiInteraction.Bounds(author, window);
            var right = UiInteraction.Bounds(tester, window);
            Assert.Equal(left.Y, right.Y);
            Assert.Equal(left.Height, right.Height);
            Assert.InRange(Math.Abs(left.Width - right.Width), 0, 1);
            Assert.True(left.Right < right.Left && right.Right <= window.ClientSize.Width);
            Assert.Equal(model.Loc["AboutProjectAuthor"], AutomationProperties.GetHelpText(author));
            Assert.Equal(model.Loc["AboutCoreTester"], AutomationProperties.GetHelpText(tester));
            UiInteraction.Capture(window, $"about-contributors-{language}");

            UiInteraction.Click(window, author, new Point(left.Left + 30, left.Center.Y));
            Assert.Same(author, window.FocusManager!.GetFocusedElement());
            UiInteraction.Key(window, Key.Tab, PhysicalKey.Tab);
            Assert.Same(tester, window.FocusManager.GetFocusedElement());
            UiInteraction.Key(window, Key.Enter, PhysicalKey.Enter);
            Assert.Equal(["https://space.bilibili.com/661642714", "https://space.bilibili.com/23560880"],
                opened.Select(uri => uri.AbsoluteUri));
        }
        finally
        {
            CloseImmediately(window);
        }
    }

    [AvaloniaFact]
    public async Task Application_update_dialog_fits_the_minimum_window()
    {
        var localization = new LocalizationViewModel();
        var dialogViewModel = new ApplicationUpdateDialogViewModel(
            localization,
            "1.1.4",
            "# Release notes\n\nA concise summary of the available update.",
            (_, _) => Task.FromResult(false));
        var window = new MainWindow { Width = 900, Height = 600 };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        try
        {
            _ = OverlayDialog.ShowCustomAsync<
                ApplicationUpdateDialogView,
                ApplicationUpdateDialogViewModel,
                ApplicationUpdateDialogResult>(
                dialogViewModel,
                MainWindow.OverlayHostId,
                new OverlayDialogOptions
                {
                    TopLevelHashCode = window.GetHashCode(),
                    CanLightDismiss = false,
                    CanDragMove = false,
                    IsCloseButtonVisible = true,
                    CanResize = false
                });

            CustomDialogControl[] dialogs = [];
            for (var attempt = 0; attempt < 50 && dialogs.Length == 0; attempt++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10);
                dialogs = window.GetVisualDescendants().OfType<CustomDialogControl>().ToArray();
            }

            var dialog = Assert.Single(dialogs);
            var view = Assert.Single(dialog.GetVisualDescendants().OfType<ApplicationUpdateDialogView>());
            Assert.True(view.Bounds.Height <= 520.5, $"Dialog content was {view.Bounds.Height:F1}px tall.");
            Assert.Contains(dialog.GetVisualDescendants().OfType<Button>(), button =>
                Equals(button.Content, localization["UpdateNow"]));
            dialog.Close();
        }
        finally
        {
            CloseImmediately(window);
        }
    }

    [AvaloniaFact]
    public async Task Onboarding_dialog_keeps_actions_visible_at_minimum_window_size()
    {
        var tasks = Enumerable.Range(1, 9)
            .Select(index => new OnboardingTaskItemViewModel(
                index.ToString(),
                $"Task {index}",
                "A long localized description that must wrap without pushing the dialog actions outside the window.",
                index < 4 ? "Done" : "Next",
                "Open",
                "Open",
                index < 4 ? OnboardingTaskState.Done : OnboardingTaskState.Current))
            .ToArray();
        var dialogViewModel = new OnboardingDialogViewModel(key => key, tasks);
        var window = new MainWindow();
        window.Width = window.MinWidth;
        window.Height = window.MinHeight;
        window.Show();
        Dispatcher.UIThread.RunJobs();

        try
        {
            _ = OverlayDialog.ShowCustomAsync<OnboardingDialogView, OnboardingDialogViewModel, bool>(
                dialogViewModel,
                MainWindow.OverlayHostId,
                new OverlayDialogOptions
                {
                    TopLevelHashCode = window.GetHashCode(),
                    CanLightDismiss = false,
                    CanDragMove = false,
                    IsCloseButtonVisible = true,
                    CanResize = false
                });

            CustomDialogControl[] dialogs = [];
            for (var attempt = 0; attempt < 50 && dialogs.Length == 0; attempt++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10);
                dialogs = window.GetVisualDescendants().OfType<CustomDialogControl>().ToArray();
            }

            var dialog = Assert.Single(dialogs);
            var view = Assert.Single(dialog.GetVisualDescendants().OfType<OnboardingDialogView>());
            var complete = dialog.GetVisualDescendants()
                .OfType<Button>()
                .Single(button => Equals(button.Content, "OnboardingFinish"));
            var completeOrigin = Assert.IsType<Point>(complete.TranslatePoint(default, window));

            Assert.True(view.Bounds.Height <= 520.5, $"Dialog content was {view.Bounds.Height:F1}px tall.");
            Assert.True(completeOrigin.Y + complete.Bounds.Height <= window.ClientSize.Height,
                $"Complete action ended at {completeOrigin.Y + complete.Bounds.Height:F1}px in a {window.ClientSize.Height:F1}px window.");
            dialog.Close();
        }
        finally
        {
            CloseImmediately(window);
        }
    }

    [AvaloniaFact]
    public async Task Installed_mod_list_uses_remaining_height_and_keeps_bulk_actions_visible_at_900x600()
    {
        var applicationData = Path.Combine(Path.GetTempPath(), "crystalfly-ui", Guid.NewGuid().ToString("N"));
        var viewModel = new MainViewModel(applicationData)
        {
            CurrentPage = "Manage",
            CurrentManageTab = "Mods"
        };
        var item = new InstalledModItemViewModel(
            new InstalledModReceipt
            {
                Id = "debugmod",
                Name = "Debug Mod",
                Version = "1.0.0",
                LoaderId = "modding-api",
                InstallRoot = "Mods/DebugMod",
                Enabled = true,
                IsLocal = true
            },
            null,
            static () => { })
        {
            IsSelected = true
        };
        viewModel.ModManagement.InstalledMods.Add(item);
        viewModel.ModManagement.VisibleInstalledMods.Add(item);

        var window = new MainWindow { Width = 900, Height = 600, DataContext = viewModel };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        try
        {
            var list = window.GetVisualDescendants().OfType<ListBox>()
                .Single(control => control.Classes.Contains("cfp-installed-mod-list") && control.IsEffectivelyVisible);
            var bulkBar = window.GetVisualDescendants().OfType<Border>()
                .Single(control => control.Classes.Contains("cfp-mod-bulk-bar") && control.IsEffectivelyVisible);
            var listOrigin = Assert.IsType<Point>(list.TranslatePoint(default, window));
            var bulkOrigin = Assert.IsType<Point>(bulkBar.TranslatePoint(default, window));

            Assert.True(list.Bounds.Height >= 200, $"Installed Mod list height was only {list.Bounds.Height:F1}px.");
            Assert.True(listOrigin.Y + list.Bounds.Height <= bulkOrigin.Y + 1,
                "The fixed bulk action bar must follow the bounded Mod list.");
            Assert.True(bulkOrigin.Y + bulkBar.Bounds.Height <= window.ClientSize.Height + 1,
                "The bulk action bar must remain inside the 900x600 viewport.");
        }
        finally
        {
            CloseImmediately(window);
            await viewModel.DisposeAsync();
            if (Directory.Exists(applicationData))
            {
                Directory.Delete(applicationData, recursive: true);
            }
        }
    }

    [AvaloniaTheory]
    [InlineData("Settings")]
    [InlineData("Downloads")]
    public void Visible_inputs_and_selectors_have_accessible_names(string page)
    {
        var viewModel = new MainViewModel(Path.Combine(Path.GetTempPath(), "crystalfly-ui", Guid.NewGuid().ToString("N")))
        {
            CurrentPage = page
        };
        var window = new MainWindow { Width = 900, Height = 600 };
        window.Show();
        window.DataContext = viewModel;
        Dispatcher.UIThread.RunJobs();

        try
        {
            var controls = window.GetVisualDescendants()
                .OfType<Control>()
                .Where(control => control.IsEffectivelyVisible && control is TextBox or ComboBox)
                .ToArray();
            Assert.NotEmpty(controls);
            Assert.All(controls, control =>
                Assert.False(string.IsNullOrWhiteSpace(AutomationProperties.GetName(control)),
                    $"{page}: {control.GetType().Name} has no accessible name."));
        }
        finally
        {
            CloseImmediately(window);
        }
    }

    [AvaloniaFact]
    public void Top_navigation_follows_visual_keyboard_order()
    {
        var viewModel = new MainViewModel(Path.Combine(Path.GetTempPath(), "crystalfly-ui", Guid.NewGuid().ToString("N")));
        var window = new MainWindow { Width = 1280, Height = 720 };
        window.Show();
        window.DataContext = viewModel;
        Dispatcher.UIThread.RunJobs();

        try
        {
            var buttons = window.GetVisualDescendants()
                .OfType<Button>()
                .Where(button => button.IsEffectivelyVisible
                    && button.Classes.Contains("cfp-nav")
                    && button.GetVisualAncestors().OfType<Border>().Any(border => border.Classes.Contains("cfp-topbar")))
                .ToArray();
            Assert.Equal(4, buttons.Length);
            Assert.True(buttons[0].Focus(NavigationMethod.Tab, KeyModifiers.None));

            foreach (var expected in buttons.Skip(1))
            {
                window.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, null);
                Dispatcher.UIThread.RunJobs();
                Assert.Same(expected, window.FocusManager?.GetFocusedElement());
            }
        }
        finally
        {
            CloseImmediately(window);
        }
    }

    [AvaloniaFact]
    public void Button_labels_and_icons_are_optically_centered_together()
    {
        var viewModel = new MainViewModel(Path.Combine(Path.GetTempPath(), "crystalfly-ui", Guid.NewGuid().ToString("N")))
        {
            CurrentPage = "Downloads"
        };
        var window = new MainWindow { Width = 1280, Height = 720 };
        window.Show();
        window.DataContext = viewModel;
        Dispatcher.UIThread.RunJobs();

        try
        {
            var iconAndTextButtons = window.GetVisualDescendants()
                .OfType<Button>()
                .Where(button => button.IsEffectivelyVisible)
                .Where(button => !button.Classes.Contains("cfp-local-nav"))
                .Select(button => new
                {
                    Button = button,
                    Icon = button.GetVisualDescendants()
                        .OfType<Control>()
                        .FirstOrDefault(control => control.IsEffectivelyVisible && control.GetType().Name == "LucideIcon"),
                    Text = button.GetVisualDescendants()
                        .OfType<TextBlock>()
                        .FirstOrDefault(text => text.IsEffectivelyVisible)
                })
                .Where(item => item.Icon is not null && item.Text is not null)
                .ToArray();
            Assert.NotEmpty(iconAndTextButtons);

            foreach (var item in iconAndTextButtons)
            {
                var icon = Assert.IsAssignableFrom<Control>(item.Icon);
                var text = Assert.IsAssignableFrom<TextBlock>(item.Text);
                var iconOrigin = Assert.IsType<Point>(icon.TranslatePoint(default, item.Button));
                var textOrigin = Assert.IsType<Point>(text.TranslatePoint(default, item.Button));
                var iconCenter = iconOrigin.Y + icon.Bounds.Height / 2;
                var textCenter = textOrigin.Y + text.Bounds.Height / 2;
                Assert.InRange(Math.Abs(iconCenter - textCenter), 0, 0.5);
                Assert.InRange(Math.Abs(textCenter - (item.Button.Bounds.Height / 2 + 1)), 0, 0.5);

                var contentLeft = Math.Min(iconOrigin.X, textOrigin.X);
                var contentRight = Math.Max(iconOrigin.X + icon.Bounds.Width, textOrigin.X + text.Bounds.Width);
                Assert.InRange(Math.Abs((contentLeft + contentRight) / 2 - item.Button.Bounds.Width / 2), 0, 0.5);
            }
        }
        finally
        {
            CloseImmediately(window);
        }
    }

    [AvaloniaFact]
    public void Instance_rows_keep_text_stable_and_only_hovered_actions_visible()
    {
        var viewModel = new MainViewModel(Path.Combine(Path.GetTempPath(), "crystalfly-ui", Guid.NewGuid().ToString("N")))
        {
            CurrentPage = "Versions"
        };
        var instances = Enumerable.Range(1, 3)
            .Select(index => new InstanceItemViewModel(
                new InstanceRecord
                {
                    Id = $"instance-{index}",
                    Name = $"Hollow Knight {index}",
                    RootPath = Path.Combine(Path.GetTempPath(), $"hollow-knight-{index}"),
                    BuildId = "1.5.78.11833",
                    CreatedAt = DateTimeOffset.UtcNow
                },
                "1.5.78.11833",
                "modding-api-77",
                index))
            .ToArray();
        var gameDirectory = new GameDirectoryItemViewModel(new GameDirectoryRegistration
        {
            Path = Path.GetTempPath(),
            DisplayName = "Test versions",
            Source = GameDirectorySourceKind.Managed
        })
        {
            InstanceCount = instances.Length,
            ScanStatus = viewModel.Loc["ScanReady"]
        };
        viewModel.Instances.GameDirectories.Add(gameDirectory);
        viewModel.Instances.SelectedGameDirectory = gameDirectory;
        foreach (var instance in instances)
        {
            viewModel.Instances.Instances.Add(instance);
            viewModel.Instances.VisibleInstances.Add(instance);
        }
        viewModel.SelectedInstance = instances[1];

        var window = new MainWindow { Width = 1100, Height = 720 };
        window.Show();
        window.DataContext = viewModel;
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick(2);

        try
        {
            var rows = window.GetVisualDescendants()
                .OfType<Grid>()
                .Where(grid => grid.Classes.Contains("cfp-instance-row"))
                .ToArray();
            Assert.Equal(3, rows.Length);

            foreach (var row in rows)
            {
                var summary = row.Children.OfType<Grid>().Single(grid => grid.Classes.Contains("cfp-instance-summary"));
                var actions = row.GetVisualDescendants().OfType<StackPanel>().Single(panel => panel.Classes.Contains("cfp-instance-actions"));
                // Layout assertions inspect the settled hover state, independent of transition timing.
                row.Children.OfType<Border>().Single(border => border.Classes.Contains("cfp-instance-action-frame")).Transitions = null;
                var main = row.Children.OfType<Button>().Single(button => button.Classes.Contains("cfp-instance-main"));
                var summaryOrigin = Assert.IsType<Point>(summary.TranslatePoint(default, row));
                var actionsOrigin = Assert.IsType<Point>(actions.TranslatePoint(default, row));

                var metadata = summary.GetVisualDescendants().OfType<Grid>().Single(grid => grid.Classes.Contains("cfp-instance-metadata"));
                var name = summary.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Text == ((InstanceItemViewModel)row.DataContext!).Name);
                Assert.Equal(name.TranslatePoint(default, row)!.Value.X, metadata.TranslatePoint(default, row)!.Value.X);
                Assert.InRange(summaryOrigin.X, 39.5, 40.5);
                Assert.InRange(actionsOrigin.X + actions.Bounds.Width, row.Bounds.Width - 12.5, row.Bounds.Width - 11.5);
                Assert.InRange(Math.Abs(main.Bounds.Width - row.Bounds.Width), 0, 0.5);
            }

            var target = rows[2];
            var summaryGrid = target.Children.OfType<Grid>().Single(grid => grid.Classes.Contains("cfp-instance-summary"));
            var before = summaryGrid.Bounds;
            var hoverPoint = target.TranslatePoint(new Point(100, 32), window)!.Value;
            window.MouseMove(hoverPoint);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.Equal(before, summaryGrid.Bounds);
            foreach (var row in rows)
            {
                Assert.Null(ToolTip.GetTip(row));
                Assert.Equal(64, row.Bounds.Height);
                var frame = row.Children.OfType<Border>().Single(border => border.Classes.Contains("cfp-instance-action-frame"));
                Assert.Equal(ReferenceEquals(row, target) ? 1d : 0d, frame.Opacity);
                Assert.Equal(ReferenceEquals(row, target), frame.IsHitTestVisible);
                var summary = row.Children.OfType<Grid>().Single(grid => grid.Classes.Contains("cfp-instance-summary"));
                Assert.True(summary.Bounds.Right < frame.Bounds.Left);
            }
            window.MouseMove(new Point(5, 5));
            var mainButton = rows[0].Children.OfType<Button>().Single(button => button.Classes.Contains("cfp-instance-main"));
            mainButton.Focus(Avalonia.Input.NavigationMethod.Tab);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(1d, rows[0].Children.OfType<Border>().Single(border => border.Classes.Contains("cfp-instance-action-frame")).Opacity);
        }
        finally
        {
            CloseImmediately(window);
        }
    }

    public static TheoryData<double, string, string?> DpiCases
    {
        get
        {
            var data = new TheoryData<double, string, string?>();
            foreach (var scaling in new[] { 1d, 2d })
            {
                data.Add(scaling, "Settings", null);
                data.Add(scaling, "Downloads", null);
                data.Add(scaling, "Manage", "Mods");
                data.Add(scaling, "Manage", "Presets");
            }
            data.Add(1.25, "Settings", null);
            data.Add(1.5, "Downloads", null);
            data.Add(1.75, "Manage", "Mods");

            return data;
        }
    }

    [AvaloniaTheory]
    [MemberData(nameof(DpiCases))]
    public void Button_labels_and_icons_are_not_clipped_at_common_dpi_scaling(
        double renderScaling,
        string page,
        string? manageTab)
    {
        Application.Current!.RequestedThemeVariant = ThemeVariant.Dark;
        var viewModel = new MainViewModel(Path.Combine(Path.GetTempPath(), "crystalfly-ui", Guid.NewGuid().ToString("N")))
        {
            CurrentPage = page,
            CurrentManageTab = manageTab ?? "Overview"
        };
        viewModel.Loc.Apply(UiLanguage.English);

        var window = new MainWindow { Width = 900, Height = 600 };
        window.Show();
        window.DataContext = viewModel;
        window.SetRenderScaling(renderScaling);
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick(2);

        try
        {
            using var frame = Assert.IsType<Avalonia.Media.Imaging.WriteableBitmap>(window.GetLastRenderedFrame());
            Assert.Equal((int)Math.Round(window.Width * renderScaling), frame.PixelSize.Width);
            Assert.Equal((int)Math.Round(window.Height * renderScaling), frame.PixelSize.Height);

            var buttons = window.GetVisualDescendants()
                .OfType<Button>()
                .Where(button => button.IsEffectivelyVisible
                    && button.Bounds.Width > 0
                    && button.Classes.Any(buttonClass => buttonClass.StartsWith("cfp-", StringComparison.Ordinal)))
                .ToArray();
            Assert.NotEmpty(buttons);

            foreach (var button in buttons)
            {
                if (!button.Classes.Any(buttonClass => buttonClass is
                    "cfp-icon" or
                    "cfp-mod-action" or
                    "cfp-quick-action" or
                    "cfp-instance-action" or
                    "cfp-download-fab"))
                {
                    // Link actions use the compact 32-DIP button template; full actions remain 36 DIP.
                    var minimumHeight = button.Classes.Contains("cfp-link") ? 31.5 : 35.5;
                    Assert.True(button.Bounds.Height >= minimumHeight,
                        $"{page}/{manageTab}: button [{string.Join(' ', button.Classes)}] '{button.Content}' height {button.Bounds.Height:F1} at {renderScaling:P0} scaling.");
                }
                var contentControls = button.GetVisualDescendants()
                    .OfType<Control>()
                    .Where(control => control.IsEffectivelyVisible
                        && (control is TextBlock || control.GetType().Name == "LucideIcon"));
                foreach (var content in contentControls)
                {
                    var origin = content.TranslatePoint(default, button);
                    Assert.NotNull(origin);
                    Assert.True(origin.Value.X >= -0.5 && origin.Value.Y >= -0.5,
                        $"{page}/{manageTab}: {content.GetType().Name} starts outside its button at {renderScaling:P0} scaling.");
                    Assert.True(origin.Value.X + content.Bounds.Width <= button.Bounds.Width + 0.5,
                        $"{page}/{manageTab}: {content.GetType().Name} '{(content as TextBlock)?.Text}' in button '{button.Content}' is clipped horizontally at {renderScaling:P0} scaling. "
                        + $"Origin={origin.Value.X:F1}, content={content.Bounds.Width:F1}, button={button.Bounds.Width:F1}.");
                    Assert.True(origin.Value.Y + content.Bounds.Height <= button.Bounds.Height + 0.5,
                        $"{page}/{manageTab}: {content.GetType().Name} is clipped vertically at {renderScaling:P0} scaling.");
                }
            }
        }
        finally
        {
            CloseImmediately(window);
        }
    }

    [AvaloniaFact]
    public async Task Moving_between_dpi_scales_fits_small_work_areas_and_keeps_buttons_clickable()
    {
        using var temp = Crystalfly.App.Tests.ViewModels.TempDirectory.Create();
        await using var model = new MainViewModel(temp.DirectoryPath);
        var window = new MainWindow();
        var normalMinimum = new Size(window.MinWidth, window.MinHeight);
        window.Show();
        window.DataContext = model;
        try
        {
            var fullHdWorkArea = new PixelRect(-1920, 0, 1920, 1040);
            var frameInsets = new Size(8, 4);
            window.SetRenderScaling(2);
            window.FitToDisplay(fullHdWorkArea, 2, frameInsets);
            UiInteraction.Layout(window);

            Assert.True(window.MinHeight < normalMinimum.Height);
            Assert.True(window.MinWidth < normalMinimum.Width);
            var frameWidth = (int)Math.Ceiling((window.ClientSize.Width + frameInsets.Width) * 2);
            var frameHeight = (int)Math.Ceiling((window.ClientSize.Height + frameInsets.Height) * 2);
            Assert.InRange(window.Position.X, fullHdWorkArea.X, fullHdWorkArea.Right - frameWidth);
            Assert.InRange(window.Position.Y, fullHdWorkArea.Y, fullHdWorkArea.Bottom - frameHeight);
            var workspace = window.FindControl<Grid>("WorkspaceLayout")!;
            Assert.True(workspace.Bounds.Height >= normalMinimum.Height - 1);
            ClickNavigation("Settings");
            Assert.True(model.IsSettingsPage);

            var dialog = OverlayDialog.ShowCustomAsync<TextInputDialogView, TextInputDialogViewModel, string?>(
                new("Rename", "", "Practice A", "Name", "OK", "Cancel"), MainWindow.OverlayHostId,
                new OverlayDialogOptions { TopLevelHashCode = window.GetHashCode() });
            UiInteraction.Layout(window);
            var cancel = Assert.Single(window.GetVisualDescendants().OfType<Button>(),
                button => button.IsEffectivelyVisible && Equals(button.Content, "Cancel"));
            ClickCenter(cancel);
            Assert.Null(await dialog.WaitAsync(TimeSpan.FromSeconds(3)));

            var largeWorkArea = new PixelRect(0, 0, 3840, 2080);
            window.SetRenderScaling(1.25);
            window.FitToDisplay(largeWorkArea, 1.25, frameInsets);
            UiInteraction.Layout(window);
            Assert.Equal(normalMinimum, new Size(window.MinWidth, window.MinHeight));
            Assert.InRange(Math.Abs(window.ClientSize.Height - workspace.Bounds.Height), 0, 1);
            ClickNavigation("Downloads");
            Assert.True(model.IsDownloadsPage);
        }
        finally
        {
            foreach (var dialog in window.GetVisualDescendants().OfType<CustomDialogControl>().ToArray())
                dialog.Close();
            CloseImmediately(window);
        }

        void ClickNavigation(string page) => ClickCenter(Assert.Single(window.GetVisualDescendants().OfType<Button>(),
            button => button.Classes.Contains("cfp-nav") && Equals(button.CommandParameter, page)));

        void ClickCenter(Button button)
        {
            var point = Assert.IsType<Point>(button.TranslatePoint(new Rect(button.Bounds.Size).Center, window));
            Assert.True(new Rect(window.ClientSize).Contains(point));
            UiInteraction.Click(window, button, point);
        }
    }

    [AvaloniaFact]
    public async Task Dialog_close_button_aligns_with_16px_header_margin()
    {
        var localization = new LocalizationViewModel();
        var dialogViewModel = new ApplicationUpdateDialogViewModel(
            localization,
            "1.1.4",
            "Release notes",
            (_, _) => Task.FromResult(false));
        var window = new MainWindow { Width = 900, Height = 600 };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        try
        {
            _ = OverlayDialog.ShowCustomAsync<
                ApplicationUpdateDialogView,
                ApplicationUpdateDialogViewModel,
                ApplicationUpdateDialogResult>(
                dialogViewModel,
                MainWindow.OverlayHostId,
                new OverlayDialogOptions
                {
                    TopLevelHashCode = window.GetHashCode(),
                    CanLightDismiss = false,
                    CanDragMove = false,
                    IsCloseButtonVisible = true,
                    CanResize = false
                });

            CustomDialogControl[] dialogs = [];
            for (var attempt = 0; attempt < 50 && dialogs.Length == 0; attempt++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10);
                dialogs = window.GetVisualDescendants().OfType<CustomDialogControl>().ToArray();
            }

            var dialog = Assert.Single(dialogs);
            window.UpdateLayout();
            var close = Assert.Single(dialog.GetVisualDescendants().OfType<Button>(),
                button => button.Name == "PART_CloseButton" && button.IsEffectivelyVisible);
            var view = Assert.Single(dialog.GetVisualDescendants().OfType<ApplicationUpdateDialogView>());
            var header = Assert.Single(view.GetVisualDescendants().OfType<TextBlock>(),
                text => text.Classes.Contains("cfp-section-title"));

            Assert.Equal(new Thickness(0, 15, 16, 0), close.Margin);
            var closeOrigin = Assert.IsType<Point>(close.TranslatePoint(default, dialog));
            var viewOrigin = Assert.IsType<Point>(view.TranslatePoint(default, dialog));
            var headerOrigin = Assert.IsType<Point>(header.TranslatePoint(default, dialog));
            var rightGap = (viewOrigin.X + view.Bounds.Width) - (closeOrigin.X + close.Bounds.Width);
            Assert.True(Math.Abs(rightGap - 16) <= 1.5,
                $"rightGap={rightGap:F1}, dialog={dialog.Bounds}, viewOrigin={viewOrigin}, view={view.Bounds}, closeOrigin={closeOrigin}, close={close.Bounds}, closeMargin={close.Margin}, headerOrigin={headerOrigin}, header={header.Bounds}");
            Assert.InRange(Math.Abs((closeOrigin.Y + close.Bounds.Height / 2) - (headerOrigin.Y + 11)), 0, 1.5);
            dialog.Close();
        }
        finally
        {
            CloseImmediately(window);
        }
    }

    [AvaloniaFact]
    public async Task Download_build_rows_without_metadata_center_title_with_icon()
    {
        using var temp = Crystalfly.App.Tests.ViewModels.TempDirectory.Create();
        await using var viewModel = new MainViewModel(temp.DirectoryPath)
        {
            CurrentPage = "Downloads",
            CurrentDownloadSection = "GameVersions"
        };
        var plainBuild = new DownloadBuildOption("1.4.3.2", "1.4.3.2", 103UL);
        var metaBuild = new DownloadBuildOption("1.5.12459", "1.5.12459", 101UL)
        {
            ReleaseDateText = "2025-09-11"
        };
        viewModel.DownloadBuilds.Add(plainBuild);
        viewModel.DownloadBuilds.Add(metaBuild);
        viewModel.VisibleDownloadBuilds.Add(plainBuild);
        viewModel.VisibleDownloadBuilds.Add(metaBuild);

        var window = new MainWindow { Width = 1100, Height = 720 };
        window.Show();
        window.DataContext = viewModel;
        UiInteraction.Layout(window);

        try
        {
            var list = window.FindControl<ListBox>("DownloadBuildList")!;
            var rows = list.GetVisualDescendants().OfType<Grid>()
                .Where(grid => grid.Classes.Contains("cfp-download-build-row"))
                .ToArray();
            Assert.Equal(2, rows.Length);

            var plainRow = rows.Single(row => ReferenceEquals(row.DataContext, plainBuild));
            var plainWrap = Assert.Single(plainRow.GetVisualDescendants().OfType<WrapPanel>());
            Assert.False(plainWrap.IsVisible);

            var icon = Assert.Single(plainRow.GetVisualDescendants().OfType<Border>(),
                border => border.Classes.Contains("cfp-download-build-icon"));
            var title = Assert.Single(plainRow.GetVisualDescendants().OfType<TextBlock>(),
                text => text.Classes.Contains("cfp-row-title"));
            var iconOrigin = Assert.IsType<Point>(icon.TranslatePoint(default, plainRow));
            var titleOrigin = Assert.IsType<Point>(title.TranslatePoint(default, plainRow));
            Assert.InRange(Math.Abs((iconOrigin.Y + icon.Bounds.Height / 2) - (titleOrigin.Y + title.Bounds.Height / 2)), 0, 1.0);

            var metaRow = rows.Single(row => ReferenceEquals(row.DataContext, metaBuild));
            var metaWrap = Assert.Single(metaRow.GetVisualDescendants().OfType<WrapPanel>());
            Assert.True(metaWrap.IsVisible);
        }
        finally
        {
            CloseImmediately(window);
        }
    }

    [AvaloniaFact]
    public async Task Hk_market_rows_without_description_center_title_with_icon()
    {
        using var temp = Crystalfly.App.Tests.ViewModels.TempDirectory.Create();
        await using var viewModel = new MainViewModel(temp.DirectoryPath)
        {
            CurrentPage = "Downloads",
            CurrentDownloadSection = "ModMarket"
        };
        var plainMod = new MarketModItemViewModel(
            new ModManifest
            {
                Id = "plain-mod",
                Name = "Plain Mod",
                Version = "1.0.0",
                DownloadUrl = "https://example.invalid/plain.zip",
                Sha256 = new string('0', 64),
                LoaderId = "modding-api"
            },
            null,
            new Dictionary<string, string>(),
            chinese: false);
        var describedMod = new MarketModItemViewModel(
            new ModManifest
            {
                Id = "desc-mod",
                Name = "Described Mod",
                Description = "Has details",
                Version = "1.0.0",
                DownloadUrl = "https://example.invalid/desc.zip",
                Sha256 = new string('0', 64),
                LoaderId = "modding-api"
            },
            null,
            new Dictionary<string, string>(),
            chinese: false);
        viewModel.VisibleMarketDisplayMods.Add(plainMod);
        viewModel.VisibleMarketDisplayMods.Add(describedMod);

        var window = new MainWindow { Width = 1100, Height = 720 };
        window.Show();
        window.DataContext = viewModel;
        UiInteraction.Layout(window);

        try
        {
            var list = window.GetVisualDescendants().OfType<ListBox>()
                .Single(control => control.Classes.Contains("cfp-market-list") && control.IsEffectivelyVisible);
            var buttons = list.GetVisualDescendants().OfType<Button>()
                .Where(button => button.Classes.Contains("cfp-market-item"))
                .ToArray();
            Assert.Equal(2, buttons.Length);

            var plainButton = buttons.Single(button => ReferenceEquals(button.DataContext, plainMod));
            var iconTile = Assert.Single(plainButton.GetVisualDescendants().OfType<Border>(),
                border => border.Classes.Contains("cfp-icon-tile"));
            var title = Assert.Single(plainButton.GetVisualDescendants().OfType<TextBlock>(),
                text => text.Text == "Plain Mod");
            var description = Assert.Single(plainButton.GetVisualDescendants().OfType<TextBlock>(),
                text => text.Classes.Contains("cfp-meta") && text.Text != "1.0.0");
            Assert.False(description.IsVisible);

            var iconOrigin = Assert.IsType<Point>(iconTile.TranslatePoint(default, plainButton));
            var titleOrigin = Assert.IsType<Point>(title.TranslatePoint(default, plainButton));
            Assert.InRange(Math.Abs((iconOrigin.Y + iconTile.Bounds.Height / 2) - (titleOrigin.Y + title.Bounds.Height / 2)), 0, 1.0);

            var describedButton = buttons.Single(button => ReferenceEquals(button.DataContext, describedMod));
            var describedText = Assert.Single(describedButton.GetVisualDescendants().OfType<TextBlock>(),
                text => text.Text == "Has details");
            Assert.True(describedText.IsVisible);
        }
        finally
        {
            CloseImmediately(window);
        }
    }

    [AvaloniaFact]
    public async Task Launch_card_long_instance_name_trims_with_ellipsis_and_exposes_tooltip()
    {
        using var temp = Crystalfly.App.Tests.ViewModels.TempDirectory.Create();
        await using var model = new MainViewModel(
            temp.DirectoryPath,
            sharedLocalLowPathOverride: Path.Combine(temp.DirectoryPath, "saves"))
        {
            CurrentPage = "Launch"
        };
        var longName = string.Concat(Enumerable.Repeat("练习实例", 48));
        model.SelectedInstance = new InstanceItemViewModel(
            new InstanceRecord
            {
                Id = "long-name",
                GameId = GameId.HollowKnight,
                Name = longName,
                RootPath = Path.Combine(temp.DirectoryPath, "game"),
                BuildId = "1.5.78.11833",
                CreatedAt = DateTimeOffset.UtcNow
            },
            "1.5.78.11833",
            "modding-api",
            0);

        var window = new MainWindow { Width = 880, Height = 580 };
        window.Show();
        window.DataContext = model;
        UiInteraction.Layout(window);

        try
        {
            var card = window.FindControl<Border>("LaunchInstanceCard")!;
            var title = Assert.Single(card.GetVisualDescendants().OfType<TextBlock>(),
                text => text.Classes.Contains("cfp-section-title"));
            Assert.Equal(TextTrimming.CharacterEllipsis, title.TextTrimming);
            Assert.Equal(longName, ToolTip.GetTip(title));

            var titleOrigin = Assert.IsType<Point>(title.TranslatePoint(default, card));
            Assert.True(title.Bounds.Width > 0);
            Assert.True(titleOrigin.X + title.Bounds.Width <= card.Bounds.Width - 183.5,
                $"Instance title overflowed Column 0: right={titleOrigin.X + title.Bounds.Width:F1}, cardWidth={card.Bounds.Width:F1}.");
        }
        finally
        {
            CloseImmediately(window);
        }
    }

    [AvaloniaFact]
    public async Task Compact_installed_mods_row_gives_title_full_width_and_overlays_opaque_actions()
    {
        using var temp = Crystalfly.App.Tests.ViewModels.TempDirectory.Create();
        await using var model = new MainViewModel(temp.DirectoryPath)
        {
            CurrentPage = "Manage",
            CurrentManageTab = "Mods"
        };
        var item = new InstalledModItemViewModel(
            new InstalledModReceipt
            {
                Id = "long-installed-mod",
                Name = "Very Long Hollow Knight Installed Mod Name With Details",
                Version = "1.2.3.4",
                LoaderId = "modding-api",
                InstallRoot = "Mods/Long",
                Enabled = true
            },
            new ModManifest
            {
                Id = "long-installed-mod",
                Name = "Very Long Hollow Knight Installed Mod Name With Details",
                Version = "1.2.3.4",
                DownloadUrl = "https://example.invalid/long.zip",
                Sha256 = new string('0', 64),
                LoaderId = "modding-api",
                RepositoryUrl = "https://github.com/example/very-long-repository-url-for-trimming-test"
            },
            static () => { });
        model.ModManagement.InstalledMods.Add(item);
        model.ModManagement.VisibleInstalledMods.Add(item);
        model.ModManagement.SelectedInstalledMod = item;

        var window = new MainWindow { Width = 880, Height = 580 };
        window.Show();
        window.DataContext = model;
        UiInteraction.Layout(window);

        try
        {
            var row = Assert.Single(window.GetVisualDescendants().OfType<Grid>(),
                grid => grid.Classes.Contains("cfp-installed-mod-row") && grid.IsEffectivelyVisible);
            var title = Assert.Single(row.GetVisualDescendants().OfType<TextBlock>(),
                text => text.Classes.Contains("cfp-installed-mod-name"));
            var actions = Assert.Single(row.GetVisualDescendants().OfType<Border>(),
                border => border.Classes.Contains("cfp-installed-mod-actions"));
            Assert.Equal("Very Long Hollow Knight Installed Mod Name With Details", ToolTip.GetTip(title));
            Assert.False(actions.IsHitTestVisible);
            // Title must stretch across the full content column rather than being squeezed by hidden action buttons.
            Assert.True(title.Bounds.Width >= row.Bounds.Width - 40,
                $"Expected full-width title >= {row.Bounds.Width - 40:F1}, got {title.Bounds.Width:F1}.");
            Assert.NotNull(actions.Background);
        }
        finally
        {
            CloseImmediately(window);
        }
    }

    private static void CloseImmediately(MainWindow window)
    {
        typeof(MainWindow)
            .GetField("closeAfterDispose", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(window, true);
        window.Close();
    }
}
