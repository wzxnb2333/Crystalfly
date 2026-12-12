using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Crystalfly.App.Tests.Ui;

internal static class UiInteraction
{
    public static void Layout(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick(2);
    }

    public static Rect Bounds(Control control, Window window) =>
        new(control.TranslatePoint(default, window)!.Value, control.Bounds.Size);

    private static bool Hits(Control control, Visual? hit) =>
        hit == control || hit is not null && control.IsVisualAncestorOf(hit);

    // Layout can already reflect a new selection while the renderer still hit-tests the previous frame.
    public static Task WaitForHitTargetsAsync(Window window, params Control[] targets) =>
        UntilAsync(() =>
        {
            Layout(window);
            return targets.All(target => target.IsEffectivelyVisible && target.IsEffectivelyEnabled
                && Hits(target, window.InputHitTest(Bounds(target, window).Center) as Visual));
        });

    public static void Hit(Window window, Control control, Point point)
    {
        var hit = window.InputHitTest(point) as Visual;
        Assert.True(Hits(control, hit),
            $"At {point}, expected {control.GetType().Name} ({control.Name}), hit {hit}.");
    }

    public static void Click(Window window, Control control, Point? point = null)
    {
        Layout(window);
        var at = point ?? Bounds(control, window).Center;
        Hit(window, control, at);
        window.MouseMove(at, RawInputModifiers.None);
        window.MouseDown(at, MouseButton.Left, RawInputModifiers.None);
        window.MouseUp(at, MouseButton.Left, RawInputModifiers.None);
        Layout(window);
    }

    public static void Key(Window window, Key key, PhysicalKey physical)
    {
        window.KeyPress(key, RawInputModifiers.None, physical, null);
        window.KeyRelease(key, RawInputModifiers.None, physical, null);
        Layout(window);
    }

    public static async Task UntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition())
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10, timeout.Token);
        }
    }

    public static void Capture(Window window, string name)
    {
        if (Environment.GetEnvironmentVariable("CRYSTALFLY_UI_SCAN_DIR") is not { Length: > 0 } dir) return;
        Layout(window);
        using var image = window.CaptureRenderedFrame();
        Assert.NotNull(image);
        image.Save(Path.Combine(dir, name + ".png"), new PngBitmapEncoderOptions());
    }
}
