using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Crystalfly.App.Services;
using Crystalfly.App.ViewModels;
using Crystalfly.App.Views;

namespace Crystalfly.App.Tests.Ui;

public sealed class ButtonEdgeClickTests
{
    [AvaloniaTheory]
    [InlineData("Dark")]
    [InlineData("Light")]
    [InlineData("Silksong")]
    public async Task Button_hover_fades_without_white_flash_and_stays_highlighted(string variantName)
    {
        var previousVariant = Application.Current!.RequestedThemeVariant;
        var previousOverride = MainWindow.ClientAreaAnimationsOverride;
        MainWindow.ClientAreaAnimationsOverride = () => true;
        Application.Current.RequestedThemeVariant = variantName switch
        {
            "Light" => Avalonia.Styling.ThemeVariant.Light,
            "Silksong" => Crystalfly.App.Theming.GameThemeResources.Silksong,
            _ => Avalonia.Styling.ThemeVariant.Dark
        };
        if (variantName == "Silksong")
        {
            Crystalfly.App.Theming.GameThemeResources.Apply(
                Crystalfly.Core.Configuration.UiTheme.Silksong,
                "#DBC9AF");
        }

        using var temp = Crystalfly.App.Tests.ViewModels.TempDirectory.Create();
        await using var viewModel = new MainViewModel(temp.DirectoryPath);
        var window = new MainWindow { Width = 1100, Height = 720 };
        window.Show();
        window.DataContext = viewModel;
        try
        {
            SettleEntranceAnimations(window);
            var buttons = window.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).ToArray();
            var navButton = buttons.First(b => b.Classes.Contains("cfp-nav") && !b.Classes.Contains("active"));
            var closeButton = buttons.First(b => b.Classes.Contains("cfp-window-close"));
            var secondaryButton = buttons.First(b => b.Classes.Contains("cfp-secondary") && b.IsEffectivelyEnabled && b.Bounds.Width >= 80);

            foreach (var button in new[] { navButton, closeButton })
            {
                Assert.True(button.Background is ISolidColorBrush { Color.A: 0 } || button.Background is ISolidColorBrush b && b.Opacity == 0);
                var recordedBrushes = new List<Color>();
                EventHandler<AvaloniaPropertyChangedEventArgs> observer = (_, args) =>
                {
                    if (args.Property == Avalonia.Controls.Primitives.TemplatedControl.BackgroundProperty
                        && args.NewValue is ISolidColorBrush solid)
                    {
                        var effectiveAlpha = (byte)Math.Clamp(Math.Round(solid.Color.A * solid.Opacity), 0, 255);
                        recordedBrushes.Add(Color.FromArgb(effectiveAlpha, solid.Color.R, solid.Color.G, solid.Color.B));
                    }
                };
                button.PropertyChanged += observer;
                try
                {
                    var pos = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
                    window.MouseMove(pos, RawInputModifiers.None);
                    for (var i = 0; i < 12; i++)
                    {
                        await Task.Delay(25);
                        AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);
                        Dispatcher.UIThread.RunJobs();
                    }

                    Assert.True(button.IsPointerOver);
                    var target = Assert.IsAssignableFrom<ISolidColorBrush>(button.Background);
                    Assert.True(target.Color.A > 0 && target.Opacity > 0.9d);

                    // Every translucent transition frame must retain the target hue rather than flashing white (#00FFFFFF).
                    var translucentSteps = recordedBrushes.Where(c => c.A is > 0 and < 255).ToArray();
                    Assert.NotEmpty(translucentSteps);
                    foreach (var stepColor in translucentSteps)
                    {
                        Assert.InRange(Math.Abs(stepColor.R - target.Color.R), 0, 2);
                        Assert.InRange(Math.Abs(stepColor.G - target.Color.G), 0, 2);
                        Assert.InRange(Math.Abs(stepColor.B - target.Color.B), 0, 2);
                    }

                    // Hover exit must also fade out in the same hue without flashing white.
                    recordedBrushes.Clear();
                    window.MouseMove(new Point(1, 1), RawInputModifiers.None);
                    for (var i = 0; i < 12; i++)
                    {
                        await Task.Delay(25);
                        AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);
                        Dispatcher.UIThread.RunJobs();
                    }
                    Assert.False(button.IsPointerOver);
                    foreach (var stepColor in recordedBrushes.Where(c => c.A is > 0 and < 255))
                    {
                        Assert.InRange(Math.Abs(stepColor.R - target.Color.R), 0, 2);
                        Assert.InRange(Math.Abs(stepColor.G - target.Color.G), 0, 2);
                        Assert.InRange(Math.Abs(stepColor.B - target.Color.B), 0, 2);
                    }
                }
                finally
                {
                    button.PropertyChanged -= observer;
                }
            }

            // Verify opaque button also transitions and retains hover highlight after 250ms.
            var secRest = Assert.IsAssignableFrom<ISolidColorBrush>(secondaryButton.Background).Color;
            var secPos = secondaryButton.TranslatePoint(new Point(secondaryButton.Bounds.Width / 2, secondaryButton.Bounds.Height / 2), window)!.Value;
            window.MouseMove(secPos, RawInputModifiers.None);
            await Task.Delay(250);
            for (var i = 0; i < 6; i++)
            {
                AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);
                Dispatcher.UIThread.RunJobs();
            }
            Assert.True(secondaryButton.IsPointerOver);
            var secHover = Assert.IsAssignableFrom<ISolidColorBrush>(secondaryButton.Background).Color;
            Assert.NotEqual(secRest, secHover);
        }
        finally
        {
            Application.Current.RequestedThemeVariant = previousVariant;
            MainWindow.ClientAreaAnimationsOverride = previousOverride;
            CloseImmediately(window);
        }
    }

    private static readonly string[] AuditedButtonClasses =
    [
        "cfp-local-nav",
        "cfp-nav",
        "cfp-primary",
        "cfp-secondary",
        "cfp-accent",
        "cfp-danger",
        "cfp-icon",
        "cfp-filter-chip",
        "cfp-speedrun-tab-segment",
        "cfp-community-link",
        "cfp-market-item",
        "cfp-directory-action",
        "cfp-instance-action",
        "cfp-game-avatar"
    ];

    [AvaloniaFact]
    public void Press_feedback_keeps_all_four_edges_clickable_and_never_shifts_outer_button()
    {
        var failures = new List<string>();
        foreach (var className in AuditedButtonClasses)
        {
            var fixedSize = className is "cfp-icon" or "cfp-directory-action" or "cfp-instance-action" or "cfp-game-avatar";
            var button = new Button
            {
                Classes = { className },
                Width = fixedSize ? double.NaN : 159,
                Height = fixedSize ? double.NaN : 36,
                Content = "按钮"
            };
            var host = new Border { Padding = new Thickness(24), Child = button };
            var window = new Window { Content = host, Width = 320, Height = 200 };
            NameScope.SetNameScope(window, new NameScope());
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var coordinator = new MotionCoordinator(window, () => true, () => false, () => true);
            coordinator.Start();
            try
            {
                UiInteraction.Layout(window);
                var bounds = UiInteraction.Bounds(button, window);
                var clicks = 0;
                button.Click += (_, _) => clicks++;

                var edgeProbes = new (string Edge, Point Point)[]
                {
                    ("top+0", new Point(bounds.Center.X, bounds.Top)),
                    ("top+0.5", new Point(bounds.Center.X, bounds.Top + 0.5)),
                    ("bottom-0", new Point(bounds.Center.X, bounds.Bottom)),
                    ("bottom-0.5", new Point(bounds.Center.X, bounds.Bottom - 0.5)),
                    ("left+0", new Point(bounds.Left, bounds.Center.Y)),
                    ("left+0.5", new Point(bounds.Left + 0.5, bounds.Center.Y)),
                    ("right-0", new Point(bounds.Right, bounds.Center.Y)),
                    ("right-0.5", new Point(bounds.Right - 0.5, bounds.Center.Y))
                };

                foreach (var (edge, point) in edgeProbes)
                {
                    ResetPresenterScale(button, 1d);
                    TickAndLayout(window);

                    var before = clicks;
                    window.MouseMove(point, RawInputModifiers.None);
                    window.MouseDown(point, MouseButton.Left, RawInputModifiers.None);
                    if (!button.IsPressed)
                    {
                        window.MouseUp(point, MouseButton.Left, RawInputModifiers.None);
                        Dispatcher.UIThread.RunJobs();
                        continue;
                    }

                    if (button.RenderTransform is { Value.IsIdentity: false } outerTransform)
                    {
                        failures.Add($"{className} @{edge}: outer Button.RenderTransform shifted to {outerTransform.Value}.");
                    }

                    ResetPresenterScale(button, 0.96d);
                    TickAndLayout(window);

                    var hitDuring = window.InputHitTest(point) as Visual;
                    var hitOnButton = hitDuring is not null && (hitDuring == button || button.IsVisualAncestorOf(hitDuring));
                    if (!hitOnButton)
                    {
                        failures.Add($"{className} @{edge}: lost hit-test during press (hit {hitDuring?.GetType().Name ?? "null"}).");
                    }

                    window.MouseMove(point, RawInputModifiers.LeftMouseButton);
                    window.MouseUp(point, MouseButton.Left, RawInputModifiers.None);
                    Dispatcher.UIThread.RunJobs();

                    if (clicks != before + 1)
                    {
                        failures.Add($"{className} @{edge}: pressed animation played but Click did not fire.");
                    }
                }

                // Release outside all four edges must still cancel the click.
                var outsidePoints = new[]
                {
                    new Point(bounds.Center.X, bounds.Top - 1),
                    new Point(bounds.Center.X, bounds.Bottom + 1),
                    new Point(bounds.Left - 1, bounds.Center.Y),
                    new Point(bounds.Right + 1, bounds.Center.Y)
                };
                foreach (var outside in outsidePoints)
                {
                    var before = clicks;
                    window.MouseMove(bounds.Center, RawInputModifiers.None);
                    window.MouseDown(bounds.Center, MouseButton.Left, RawInputModifiers.None);
                    Assert.True(button.IsPressed);
                    window.MouseMove(outside, RawInputModifiers.LeftMouseButton);
                    window.MouseUp(outside, MouseButton.Left, RawInputModifiers.None);
                    Dispatcher.UIThread.RunJobs();
                    if (clicks != before)
                    {
                        failures.Add($"{className}: releasing outside at {outside} unexpectedly fired Click.");
                    }
                }
            }
            finally
            {
                coordinator.Shutdown();
                window.Close();
            }
        }

        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    [AvaloniaTheory]
    [InlineData(1.0)]
    [InlineData(0.85)]
    [InlineData(0.93)]
    public async Task MainWindow_sidebar_and_top_navigation_buttons_navigate_from_all_edges(double displayScale)
    {
        var previousOverride = MainWindow.ClientAreaAnimationsOverride;
        MainWindow.ClientAreaAnimationsOverride = () => true;
        using var temp = Crystalfly.App.Tests.ViewModels.TempDirectory.Create();
        await using var viewModel = new MainViewModel(temp.DirectoryPath);
        var window = new MainWindow { Width = 1100, Height = 720 };
        window.Show();
        window.DataContext = viewModel;
        try
        {
            var displayFit = window.FindControl<LayoutTransformControl>("DisplayFit")!;
            displayFit.LayoutTransform = displayScale == 1.0 ? null : new ScaleTransform(displayScale, displayScale);
            viewModel.CurrentPage = "Manage";
            viewModel.CurrentManageTab = "Loader";
            SettleEntranceAnimations(window);

            var configButton = window.GetVisualDescendants()
                .OfType<Button>()
                .First(b => b.IsEffectivelyVisible && b.Classes.Contains("cfp-local-nav") && Equals(b.CommandParameter, "Config"));
            var topNavSettings = window.GetVisualDescendants()
                .OfType<Button>()
                .First(b => b.IsEffectivelyVisible && b.Classes.Contains("cfp-nav") && Equals(b.CommandParameter, "Settings"));

            var failures = new List<string>();
            AssertAllEdgesNavigate(
                window,
                configButton,
                $"ManageSidebar:Config (scale={displayScale})",
                () => viewModel.CurrentManageTab = "Loader",
                () => viewModel.CurrentManageTab == "Config",
                failures);
            AssertAllEdgesNavigate(
                window,
                topNavSettings,
                $"TopNav:Settings (scale={displayScale})",
                () => viewModel.CurrentPage = "Manage",
                () => viewModel.CurrentPage == "Settings",
                failures);

            viewModel.CurrentPage = "Speedrun";
            viewModel.SelectSpeedrunTabCommand.Execute("Environment");
            SettleEntranceAnimations(window);
            var speedrunActivityTab = window.GetVisualDescendants()
                .OfType<Button>()
                .First(b => b.IsEffectivelyVisible && b.Classes.Contains("cfp-speedrun-tab-segment") && Equals(b.CommandParameter, "Activity"));
            AssertAllEdgesNavigate(
                window,
                speedrunActivityTab,
                $"SpeedrunTab:Activity (scale={displayScale})",
                () => viewModel.SelectSpeedrunTabCommand.Execute("Environment"),
                () => viewModel.IsSpeedrunActivityTab,
                failures);

            Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
        }
        finally
        {
            MainWindow.ClientAreaAnimationsOverride = previousOverride;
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

    private static void AssertAllEdgesNavigate(
        Window window,
        Button button,
        string label,
        Action reset,
        Func<bool> didNavigate,
        List<string> failures)
    {
        var topLeft = button.TranslatePoint(new Point(0, 0), window)!.Value;
        var bottomRight = button.TranslatePoint(new Point(button.Bounds.Width, button.Bounds.Height), window)!.Value;
        var rect = new Rect(topLeft, bottomRight);
        var edgeInset = Math.Abs(rect.Width - button.Bounds.Width) < 1e-6 ? 0d : 0.01d;
        var probes = new (string Edge, Point Point)[]
        {
            ("top-edge", new Point(rect.Center.X, rect.Top + edgeInset)),
            ("top+0.5", new Point(rect.Center.X, rect.Top + 0.5)),
            ("bottom-edge", new Point(rect.Center.X, rect.Bottom - edgeInset)),
            ("bottom-0.5", new Point(rect.Center.X, rect.Bottom - 0.5)),
            ("left-edge", new Point(rect.Left + edgeInset, rect.Center.Y)),
            ("left+0.5", new Point(rect.Left + 0.5, rect.Center.Y)),
            ("right-edge", new Point(rect.Right - edgeInset, rect.Center.Y)),
            ("right-0.5", new Point(rect.Right - 0.5, rect.Center.Y)),
            ("top-pixel", new Point(Math.Round(rect.Center.X), Math.Ceiling(rect.Top))),
            ("bottom-pixel", new Point(Math.Round(rect.Center.X), Math.Floor(rect.Bottom))),
            ("left-pixel", new Point(Math.Ceiling(rect.Left), Math.Round(rect.Center.Y))),
            ("right-pixel", new Point(Math.Floor(rect.Right), Math.Round(rect.Center.Y)))
        };

        var pressedCount = 0;
        foreach (var (edge, point) in probes)
        {
            reset();
            ResetPresenterScale(button, 1d);
            TickAndLayout(window);

            window.MouseMove(point, RawInputModifiers.None);
            window.MouseDown(point, MouseButton.Left, RawInputModifiers.None);
            if (!button.IsPressed)
            {
                window.MouseUp(point, MouseButton.Left, RawInputModifiers.None);
                Dispatcher.UIThread.RunJobs();
                continue;
            }

            pressedCount++;
            ResetPresenterScale(button, 0.96d);
            TickAndLayout(window);

            var hitDuring = window.InputHitTest(point) as Visual;
            if (hitDuring is null || (hitDuring != button && !button.IsVisualAncestorOf(hitDuring)))
            {
                failures.Add($"{label} @{edge}: lost hit-test during press (hit {hitDuring?.GetType().Name ?? "null"}).");
            }

            window.MouseMove(point, RawInputModifiers.LeftMouseButton);
            window.MouseUp(point, MouseButton.Left, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();

            if (!didNavigate())
            {
                failures.Add($"{label} @{edge}: pressed animation played but did not navigate at {point}.");
            }
        }

        Assert.True(pressedCount >= 4, $"{label}: expected at least 4 edge probes to engage press feedback, got {pressedCount}.");
    }

    private static void ResetPresenterScale(Button button, double scale)
    {
        if (button.Presenter?.RenderTransform is ScaleTransform transform)
        {
            var previousTransitions = transform.Transitions;
            transform.Transitions = null;
            transform.ScaleX = scale;
            transform.ScaleY = scale;
            transform.Transitions = previousTransitions;
        }
    }

    private static void TickAndLayout(Window window)
    {
        AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private static void SettleEntranceAnimations(Window window)
    {
        for (var i = 0; i < 14; i++)
        {
            Thread.Sleep(25);
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(2);
            Dispatcher.UIThread.RunJobs();
        }
        window.UpdateLayout();
    }
}
