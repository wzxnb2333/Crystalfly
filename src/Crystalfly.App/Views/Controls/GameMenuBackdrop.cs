using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Crystalfly.App.Appearance;
using Crystalfly.Core.Models;

namespace Crystalfly.App.Views.Controls;

public sealed partial class GameMenuBackdrop : Control
{
    public static readonly StyledProperty<GameMenuScene?> SceneProperty =
        AvaloniaProperty.Register<GameMenuBackdrop, GameMenuScene?>(nameof(Scene));
    public static readonly StyledProperty<bool> MotionEnabledProperty =
        AvaloniaProperty.Register<GameMenuBackdrop, bool>(nameof(MotionEnabled));

    private readonly record struct Particle(double X, double Y, double Depth, double Drift, double Phase);

    private static readonly Particle[] Particles = MakeParticles();
    private static readonly RenderOptions Additive = new() { BitmapBlendingMode = BitmapBlendingMode.Plus };
    private static readonly RenderOptions Multiply = new() { BitmapBlendingMode = BitmapBlendingMode.Multiply };
    private readonly Stopwatch elapsed = new();
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(1000d / 24) };
    private Window? window;

    public GameMenuBackdrop() => timer.Tick += (_, _) => InvalidateVisual();

    public GameMenuScene? Scene
    {
        get => GetValue(SceneProperty);
        set => SetValue(SceneProperty, value);
    }

    public bool MotionEnabled
    {
        get => GetValue(MotionEnabledProperty);
        set => SetValue(MotionEnabledProperty, value);
    }

    internal bool IsPlaybackRunning => timer.IsEnabled;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        window = TopLevel.GetTopLevel(this) as Window;
        if (window is not null) window.PropertyChanged += WindowPropertyChanged;
        UpdatePlayback();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (window is not null) window.PropertyChanged -= WindowPropertyChanged;
        window = null;
        UpdatePlayback();
        base.OnDetachedFromVisualTree(e);
    }

    private void WindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Window.WindowStateProperty
            || e.Property == IsVisibleProperty
            || e.Property == WindowBase.IsActiveProperty)
        {
            UpdatePlayback();
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        var artworkChanged = change.Property == SceneProperty || change.Property == AmethystSunlightProperty;
        if (artworkChanged) elapsed.Reset();
        if (artworkChanged || change.Property == MotionEnabledProperty || change.Property == IsVisibleProperty)
        {
            UpdatePlayback();
            InvalidateVisual();
        }
    }

    private void UpdatePlayback()
    {
        var activeForPlayback = window is { IsVisible: true, WindowState: not WindowState.Minimized }
            && (window.IsActive || window.TryGetPlatformHandle()?.HandleDescriptor != "HWND");
        if ((AmethystSunlight is not null || Scene is not null) && MotionEnabled && IsEffectivelyVisible && activeForPlayback)
        {
            elapsed.Start();
            timer.Start();
        }
        else
        {
            timer.Stop();
            elapsed.Stop();
        }
    }

    public override void Render(DrawingContext context)
    {
        var sunlight = AmethystSunlight;
        var scene = Scene;
        if ((sunlight ?? scene?.Background) is not { } artwork || Bounds.Width <= 0 || Bounds.Height <= 0) return;
        var size = artwork.Size;
        var scale = Math.Max(Bounds.Width / size.Width, Bounds.Height / size.Height);
        var frame = new Rect((Bounds.Width - size.Width * scale) / 2, (Bounds.Height - size.Height * scale) / 2,
            size.Width * scale, size.Height * scale);
        var time = elapsed.Elapsed.TotalSeconds;
        using var clip = context.PushClip(new Rect(Bounds.Size));
        if (sunlight is not null)
        {
            DrawAmethyst(context, sunlight, frame, time);
        }
        else if (scene is not null)
        {
            DrawGameScene(context, scene, frame, time, MotionEnabled);
        }
    }

    private static void DrawGameScene(DrawingContext context, GameMenuScene scene, Rect frame, double time, bool motionEnabled)
    {
        var silk = scene.Game == GameId.Silksong;
        var lightOpacity = motionEnabled ? .975 + .025 * Math.Cos(time * .42) : 1;
        context.DrawImage(scene.Background, frame);
        if (!silk) DrawLight(context, scene.Light, frame, lightOpacity);
        if (scene.Mist is { } mist)
        {
            using var multiply = context.PushRenderOptions(Multiply);
            for (var i = 0; i < 5; i++)
            {
                var mote = Particles[i];
                var x = Wrap(mote.X - time * .006) * 1.4 - .2;
                var y = mote.Y + .035 * Math.Sin(mote.Phase + time * .1);
                using var opacity = context.PushOpacity(.22);
                DrawAt(context, mist, frame, x, y, frame.Height * (.22 + .22 * mote.Depth));
            }
        }
        if (scene.Particle is { } sprite)
        {
            using var additive = context.PushRenderOptions(Additive);
            var count = silk ? Particles.Length : 55;
            for (var i = 0; i < count; i++)
            {
                var p = Particles[i];
                // The Voidheart motes drift down and sideways. Hornet's three ember
                // emitters rise towards the right, with larger embers moving faster.
                var xSpeed = silk ? .012 + p.Depth * .065 : p.Drift * .004;
                var ySpeed = silk ? -(.075 + p.Depth * p.Depth * .24) : .0004 + p.Depth * .0015;
                var x = Wrap(p.X + time * xSpeed);
                var y = Wrap(p.Y + time * ySpeed);
                var diameter = silk ? 13 + p.Depth * p.Depth * 38 : 8 + p.Depth * 12;
                var fade = .65 + .35 * Math.Sin(p.Phase + time * (silk ? 1.1 : .85));
                using var opacity = context.PushOpacity(fade * (silk ? .63 : .34));
                DrawAt(context, sprite, frame, x, y, frame.Height * diameter / 1080);
            }
        }
        if (scene.Foreground is { } foreground) context.DrawImage(foreground, frame);
        if (silk) DrawLight(context, scene.Light, frame, lightOpacity);
    }

    private static void DrawLight(DrawingContext context, Bitmap? light, Rect frame, double strength)
    {
        if (light is null) return;
        using var opacity = context.PushOpacity(strength);
        context.DrawImage(light, frame);
    }

    private static void DrawAt(DrawingContext context, Bitmap sprite, Rect frame, double x, double y, double height)
    {
        var width = height * sprite.Size.Width / sprite.Size.Height;
        context.DrawImage(sprite, new Rect(frame.X + x * frame.Width - width / 2,
            frame.Y + y * frame.Height - height / 2, width, height));
    }

    private static double Wrap(double value) => value - Math.Floor(value);

    private static Particle[] MakeParticles()
    {
        var random = new Random(367520);
        return Enumerable.Range(0, 96).Select(_ => new Particle(random.NextDouble(), random.NextDouble(),
            random.NextDouble(), random.NextDouble() * 2 - 1, random.NextDouble() * Math.Tau)).ToArray();
    }
}
