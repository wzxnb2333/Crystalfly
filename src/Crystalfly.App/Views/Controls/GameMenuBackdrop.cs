using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Rendering.Composition;
using Avalonia.Rendering.SceneGraph;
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
    private CompositionCustomVisual? frameClock;
    private Window? window;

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

    internal bool IsPlaybackRunning => elapsed.IsRunning;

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
        if (frameClock is not null)
        {
            ElementComposition.SetElementChildVisual(this, null);
            frameClock = null;
        }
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
        if (change.Property == BoundsProperty && frameClock is not null)
            frameClock.Size = new Vector(Bounds.Width, Bounds.Height);
        if (artworkChanged)
        {
            if (elapsed.IsRunning) elapsed.Restart();
            else elapsed.Reset();
        }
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
        var play = (AmethystSunlight is not null || Scene is not null) && MotionEnabled
            && IsEffectivelyVisible && activeForPlayback;
        if (play && frameClock is null && ElementComposition.GetElementVisual(this) is { } visual)
        {
            frameClock = visual.Compositor.CreateCustomVisual(new FrameClock());
            frameClock.Size = new Vector(Bounds.Width, Bounds.Height);
            ElementComposition.SetElementChildVisual(this, frameClock);
        }
        if (play == elapsed.IsRunning) return;
        if (play) elapsed.Start();
        else elapsed.Stop();
        frameClock?.SendHandlerMessage(play);
        InvalidateVisual();
    }

    // The clock only requests a repaint. Retained layers draw in the original blend order
    // on the render thread, including when the UI thread is busy switching pages.
    private sealed class FrameClock : CompositionCustomVisualHandler
    {
        private bool playing;
        private bool scheduled;

        public override void OnMessage(object message)
        {
            playing = (bool)message;
            if (playing && !scheduled)
            {
                scheduled = true;
                RegisterForNextAnimationFrameUpdate();
            }
        }

        public override void OnAnimationFrameUpdate()
        {
            scheduled = playing;
            if (!playing) return;
            Invalidate();
            RegisterForNextAnimationFrameUpdate();
        }

        public override void OnRender(ImmediateDrawingContext context) { }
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
        var bounds = new Rect(Bounds.Size);
        var time = new PlaybackTime(elapsed.Elapsed.TotalSeconds, elapsed.IsRunning ? Stopwatch.GetTimestamp() : null);
        using var clip = context.PushClip(bounds);
        if (sunlight is not null)
        {
            context.Custom(new Layer(bounds, frame, time, null, sunlight, DrawAmethyst));
            return;
        }
        if (scene is null) return;
        if (scene.Style is not null)
        {
            if (scene.Game == GameId.Silksong) RenderSilksongStyle(context, scene, frame, bounds, time);
            else RenderHollowKnightStyle(context, scene, frame, bounds, time);
            return;
        }
        if (scene.IsSeaOfSorrow)
        {
            context.DrawImage(scene.Background, bounds);
            context.Custom(new Layer(bounds, frame, time, scene, scene.Particle!,
                (ctx, mote, _, viewport, seconds) => DrawSeaOfSorrow(ctx, scene, mote, viewport, seconds)));
            return;
        }
        var silk = scene.Game == GameId.Silksong;
        context.DrawImage(scene.Background, frame);
        if (!silk && scene.Light is { } moon) DrawLighting(moon);
        if (scene.Mist is { } mist)
        {
            using var multiply = context.PushRenderOptions(Multiply);
            context.Custom(new Layer(bounds, frame, time, scene, mist, DrawMist));
        }
        if (scene.Particle is { } sprite)
        {
            using var additive = context.PushRenderOptions(Additive);
            context.Custom(new Layer(bounds, frame, time, scene, sprite,
                silk ? DrawEmbers : DrawMotes));
        }
        if (scene.Foreground is { } foreground) context.DrawImage(foreground, frame);
        if (silk && scene.Light is { } sun) DrawLighting(sun);

        void DrawLighting(Bitmap light)
        {
            if (MotionEnabled) context.Custom(new Layer(bounds, frame, time, scene, light, DrawGameLight));
            else context.DrawImage(light, frame);
        }
    }

    private readonly record struct PlaybackTime(double Offset, long? Started)
    {
        public double Seconds => Started is { } stamp ? Offset + Stopwatch.GetElapsedTime(stamp).TotalSeconds : Offset;
    }

    private delegate void DrawLayer(ImmediateDrawingContext context, Bitmap bitmap, Rect frame, Rect viewport, double seconds);

    private sealed class Layer(Rect bounds, Rect frame, PlaybackTime time, GameMenuScene? scene, Bitmap bitmap,
        DrawLayer draw) : ICustomDrawOperation
    {
        public Rect Bounds => bounds;
        public bool HitTest(Point point) => false;
        public bool Equals(ICustomDrawOperation? other) => ReferenceEquals(this, other);
        public void Dispose() { }

        public void Render(ImmediateDrawingContext context)
        {
            if (scene is null)
            {
                draw(context, bitmap, frame, bounds, time.Seconds);
                return;
            }
            // A theme switch can retire artwork before the compositor drops its last frame.
            lock (scene.RenderLock)
            {
                if (!scene.IsDisposed) draw(context, bitmap, frame, bounds, time.Seconds);
            }
        }
    }

    private static void DrawGameLight(ImmediateDrawingContext context, Bitmap light, Rect frame, Rect viewport, double time) =>
        DrawLight(context, light, frame, .975 + .025 * Math.Cos(time * .42));

    private static void DrawMist(ImmediateDrawingContext context, Bitmap mist, Rect frame, Rect viewport, double time)
    {
        var aspect = mist.Size.AspectRatio;
        for (var i = 0; i < 5; i++)
        {
            var mote = Particles[i];
            var x = Wrap(mote.X - time * .006) * 1.4 - .2;
            var y = mote.Y + .035 * Math.Sin(mote.Phase + time * .1);
            DrawAt(context, mist, aspect, frame, viewport, x, y, frame.Height * (.22 + .22 * mote.Depth), .22);
        }
    }

    private static void DrawEmbers(ImmediateDrawingContext context, Bitmap sprite, Rect frame, Rect viewport, double time) =>
        DrawParticles(context, sprite, frame, viewport, time, silk: true);

    private static void DrawMotes(ImmediateDrawingContext context, Bitmap sprite, Rect frame, Rect viewport, double time) =>
        DrawParticles(context, sprite, frame, viewport, time, silk: false);

    private static void DrawParticles(ImmediateDrawingContext context, Bitmap sprite, Rect frame, Rect viewport, double time, bool silk)
    {
        var aspect = sprite.Size.AspectRatio;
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
            DrawAt(context, sprite, aspect, frame, viewport, x, y, frame.Height * diameter / 1080, fade * (silk ? .63 : .34));
        }
    }

    private static void DrawLight(ImmediateDrawingContext context, Bitmap light, Rect frame, double strength)
    {
        using var opacity = context.PushOpacity(strength, frame);
        context.DrawBitmap(light, frame);
    }

    private static void DrawAt(ImmediateDrawingContext context, Bitmap sprite, double aspect, Rect frame,
        Rect viewport, double x, double y, double height, double strength)
    {
        var width = height * aspect;
        var rect = new Rect(frame.X + x * frame.Width - width / 2, frame.Y + y * frame.Height - height / 2, width, height);
        if (!viewport.Intersects(rect)) return;
        using var opacity = context.PushOpacity(strength, rect);
        context.DrawBitmap(sprite, rect);
    }

    private static double Wrap(double value) => value - Math.Floor(value);

    private static Particle[] MakeParticles()
    {
        var random = new Random(367520);
        return Enumerable.Range(0, 96).Select(_ => new Particle(random.NextDouble(), random.NextDouble(),
            random.NextDouble(), random.NextDouble() * 2 - 1, random.NextDouble() * Math.Tau)).ToArray();
    }
}
