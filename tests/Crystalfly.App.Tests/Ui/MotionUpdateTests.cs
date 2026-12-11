using System.Reflection;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Crystalfly.App.Services;
using Ursa.Controls;

namespace Crystalfly.App.Tests.Ui;

public sealed class MotionUpdateTests
{
    [Fact]
    public void Smooth_decelerate_easing_starts_and_lands_exactly_and_never_reverses()
    {
        var easing = SmoothDecelerateEasing.Instance;
        Assert.Equal(0, easing.Ease(0));
        Assert.Equal(1, easing.Ease(1));
        // Most of the travel happens early, then it keeps settling instead of stopping hard.
        Assert.InRange(easing.Ease(0.3), 0.7, 0.9);
        var previous = 0d;
        foreach (var step in Enumerable.Range(1, 100))
        {
            var value = easing.Ease(step / 100d);
            Assert.True(value >= previous - 1e-9, $"Easing reversed at {step}%.");
            Assert.InRange(value, 0, 1);
            previous = value;
        }
    }

    [AvaloniaFact]
    public void Wheel_glides_to_the_native_destination_and_quick_ticks_accumulate()
    {
        var native = WheelDestination(fullMotion: false, ticks: 1);
        Assert.True(native.Y > SmoothWheelScroller.MinimumGlideDistance, "Fixture must scroll a full notch.");

        var (window, viewer, coordinator) = CreateScrollWindow(fullMotion: true);
        try
        {
            window.MouseWheel(new Point(100, 100), new Vector(0, -1));
            Assert.True(coordinator.WheelScroller.IsGliding(viewer));
            Assert.InRange(viewer.Offset.Y, 0, native.Y - 1);

            window.MouseWheel(new Point(100, 100), new Vector(0, -1));
            coordinator.WheelScroller.FinishAll();
            Assert.Equal(WheelDestination(fullMotion: false, ticks: 2), viewer.Offset);
        }
        finally { coordinator.Shutdown(); window.Close(); }
    }

    [AvaloniaFact]
    public void Wheel_glide_advances_on_frames_and_yields_to_external_scrolling()
    {
        var (window, viewer, coordinator) = CreateScrollWindow(fullMotion: true);
        try
        {
            window.MouseWheel(new Point(100, 100), new Vector(0, -1));
            var start = viewer.Offset.Y;
            NextFrame();
            Assert.True(viewer.Offset.Y > start, "The glide should move on the next frame.");

            viewer.Offset = new Vector(0, 7);
            NextFrame();
            Assert.False(coordinator.WheelScroller.IsGliding(viewer));
            Assert.Equal(7, viewer.Offset.Y);
        }
        finally { coordinator.Shutdown(); window.Close(); }
    }

    [AvaloniaFact]
    public void Wheel_stays_native_when_full_motion_is_off()
    {
        var (window, viewer, coordinator) = CreateScrollWindow(fullMotion: false);
        try
        {
            window.MouseWheel(new Point(100, 100), new Vector(0, -1));
            Assert.False(coordinator.WheelScroller.IsGliding(viewer));
            Assert.True(viewer.Offset.Y > 0);
            Assert.DoesNotContain(MotionCoordinator.FullMotionWindowClass, window.Classes);
        }
        finally { coordinator.Shutdown(); window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void Side_navigation_indicator_follows_the_active_item_and_obeys_motion(bool fullMotion)
    {
        var buttons = Enumerable.Range(0, 3)
            .Select(_ => new Button { Classes = { "cfp-local-nav" }, Height = 36, Content = "Item" })
            .ToArray();
        buttons[0].Classes.Add("active");
        var navigation = new StackPanel { Classes = { "cfp-manage-nav" }, Spacing = 4 };
        navigation.Children.AddRange(buttons);
        var indicator = new Border { Classes = { "cfp-local-nav-indicator" }, VerticalAlignment = VerticalAlignment.Top, IsVisible = false };
        var host = new Panel { Children = { indicator, navigation } };
        var window = new Window { Content = host, Width = 240, Height = 200 };
        NameScope.SetNameScope(window, new NameScope());
        window.Show();
        Dispatcher.UIThread.RunJobs();
        var coordinator = new MotionCoordinator(window, () => fullMotion, () => false, () => true);
        coordinator.Start();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var transform = Assert.IsType<TranslateTransform>(indicator.RenderTransform);
            Assert.True(indicator.IsVisible);
            Assert.Equal(0, transform.Y);
            Assert.Null(transform.Transitions);

            buttons[0].Classes.Remove("active");
            buttons[2].Classes.Add("active");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(buttons[2].Bounds.Y, transform.GetBaseValue(TranslateTransform.YProperty).Value, 2);
            Assert.Equal(36, indicator.GetBaseValue(Layoutable.HeightProperty).Value, 2);
            if (fullMotion)
            {
                var transition = Assert.IsType<DoubleTransition>(Assert.Single(transform.Transitions!));
                Assert.Equal(LocalNavigationIndicators.SlideDuration, transition.Duration);
            }
            else
            {
                Assert.Null(transform.Transitions);
                Assert.Equal(buttons[2].Bounds.Y, transform.Y, 2);
            }

            buttons[2].Classes.Remove("active");
            Dispatcher.UIThread.RunJobs();
            Assert.False(indicator.IsVisible);
        }
        finally { coordinator.Shutdown(); window.Close(); }
    }

    [AvaloniaFact]
    public async Task Loading_walk_animation_ignores_unrelated_host_updates_and_never_resets_running_timer()
    {
        var (window, host, knightImage, coordinator) = CreateLoadingWalkWindow();
        try
        {
            var knightTransform = Assert.IsType<TranslateTransform>(knightImage.RenderTransform);
            var timer = GetKnightWalkTimer(coordinator);

            host.IsLoading = true;
            Assert.True(timer.IsEnabled);

            for (var step = 0; step < 20 && knightTransform.X == 0; step++)
            {
                host.Tag = step;
                host.Margin = new Thickness(step % 2);
                await Task.Delay(35);
                Dispatcher.UIThread.RunJobs();
            }

            var afterHostUpdates = knightTransform.X;
            Assert.NotEqual(0, afterHostUpdates);

            // Repeated window state notifications while still visible must also keep the running timer ticking.
            for (var step = 0; step < 20 && knightTransform.X == afterHostUpdates; step++)
            {
                window.WindowState = step % 2 == 0 ? WindowState.Maximized : WindowState.Normal;
                await Task.Delay(35);
                Dispatcher.UIThread.RunJobs();
            }

            Assert.NotEqual(afterHostUpdates, knightTransform.X);
        }
        finally
        {
            coordinator.Shutdown();
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Loading_walk_animation_pauses_when_window_is_minimized_and_resumes_on_restore()
    {
        var (window, host, knightImage, coordinator) = CreateLoadingWalkWindow();
        try
        {
            var knightTransform = Assert.IsType<TranslateTransform>(knightImage.RenderTransform);
            var timer = GetKnightWalkTimer(coordinator);
            var tick = typeof(MotionCoordinator).GetMethod("OnKnightWalkTick", BindingFlags.Instance | BindingFlags.NonPublic)!;

            host.IsLoading = true;
            Assert.True(timer.IsEnabled);
            tick.Invoke(coordinator, [timer, EventArgs.Empty]);
            Assert.Equal(-45, knightTransform.X);

            window.WindowState = WindowState.Minimized;
            Assert.False(timer.IsEnabled);
            Assert.Equal(0, knightTransform.X);

            tick.Invoke(coordinator, [timer, EventArgs.Empty]);
            Assert.False(timer.IsEnabled);
            Assert.Equal(0, knightTransform.X);

            window.WindowState = WindowState.Normal;
            Assert.True(timer.IsEnabled);

            host.IsLoading = false;
            Assert.False(timer.IsEnabled);
            Assert.Equal(0, knightTransform.X);
        }
        finally
        {
            coordinator.Shutdown();
            window.Close();
        }
    }

    private static (Window Window, LoadingContainer Host, Image KnightImage, MotionCoordinator Coordinator) CreateLoadingWalkWindow()
    {
        var scope = new NameScope();
        var knightImage = new Image { Name = "GlobalKnightWalkImage" };
        var hornetImage = new Image { Name = "GlobalHornetWalkImage" };
        var host = new LoadingContainer
        {
            Name = "GlobalLoadingHost",
            Indicator = new StackPanel { Children = { knightImage, hornetImage } },
            Content = new Border()
        };
        scope.Register(knightImage.Name, knightImage);
        scope.Register(hornetImage.Name, hornetImage);
        scope.Register(host.Name, host);
        var window = new Window { Content = host, Width = 300, Height = 240 };
        NameScope.SetNameScope(window, scope);
        window.Show();
        Dispatcher.UIThread.RunJobs();
        var coordinator = new MotionCoordinator(window, () => true, () => false, () => true);
        coordinator.Start();
        return (window, host, knightImage, coordinator);
    }

    private static DispatcherTimer GetKnightWalkTimer(MotionCoordinator coordinator)
    {
        var field = typeof(MotionCoordinator).GetField("knightWalkTimer", BindingFlags.Instance | BindingFlags.NonPublic)!;
        return Assert.IsType<DispatcherTimer>(field.GetValue(coordinator));
    }

    private static void NextFrame()
    {
        Thread.Sleep(16);
        AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);
        Dispatcher.UIThread.RunJobs();
    }

    private static Vector WheelDestination(bool fullMotion, int ticks)
    {
        var (window, viewer, coordinator) = CreateScrollWindow(fullMotion);
        try
        {
            for (var i = 0; i < ticks; i++) window.MouseWheel(new Point(100, 100), new Vector(0, -1));
            coordinator.WheelScroller.FinishAll();
            return viewer.Offset;
        }
        finally { coordinator.Shutdown(); window.Close(); }
    }

    private static (Window Window, ScrollViewer Viewer, MotionCoordinator Coordinator) CreateScrollWindow(bool fullMotion)
    {
        var viewer = new ScrollViewer { Content = new Border { Height = 4000, Background = Brushes.Transparent } };
        var window = new Window { Content = viewer, Width = 300, Height = 240 };
        NameScope.SetNameScope(window, new NameScope());
        window.Show();
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        var coordinator = new MotionCoordinator(window, () => fullMotion, () => false, () => true);
        coordinator.Start();
        return (window, viewer, coordinator);
    }
}
