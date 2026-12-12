using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Crystalfly.App.Appearance;

namespace Crystalfly.App.Views.Controls;

public sealed partial class GameMenuBackdrop
{
    private static readonly IImmutableBrush SeaGlow = new RadialGradientBrush
    {
        GradientStops = [new(Color.Parse("#9C599587"), 0), new(Color.Parse("#65377373"), .42),
            new(Color.Parse("#00133345"), 1)]
    }.ToImmutable();

    private static void DrawSeaOfSorrow(ImmediateDrawingContext context, GameMenuScene scene, Bitmap mote,
        Rect viewport, double time)
    {
        // Keep the eye of the needle at 79% of the visible width. The seabed stays at
        // the bottom even when a wide or narrow window changes the camera's aspect ratio.
        var scale = Math.Min(viewport.Height / 1080, viewport.Width / 1420);
        var originX = viewport.Width * .79 - 1516 * scale;
        var originY = viewport.Height - 1080 * scale;
        var current = Math.Sin(time * .54);
        var aspect = mote.Size.AspectRatio;
        foreach (var p in Particles)
        {
            var x = Wrap(p.X + time * (.004 + p.Depth * .013) + .008 * Math.Sin(p.Phase + time * .31));
            var y = Wrap(p.Y - time * (.002 + p.Depth * .006) + .005 * Math.Sin(p.Phase + time * .66));
            var shimmer = .72 + .28 * Math.Sin(p.Phase + time * .68);
            var edge = Math.Clamp(Math.Min(Math.Min(x, 1 - x), Math.Min(y, 1 - y)) * 24, 0, 1);
            DrawAt(context, mote, aspect, viewport, viewport, x, y, scale * (6 + 18 * p.Depth * p.Depth),
                edge * shimmer * (.15 + .35 * p.Depth));
        }

        using var camera = context.PushPreTransform(new Matrix(scale, 0, 0, scale, originX, originY));
        if (scene.Foreground is { } reef)
        {
            // The base of each frond stays fixed. Different heights respond to the current at different rates.
            Frond(3, 1755, 1140, -94, 482, -.19, .7, .86);
            Frond(1, 1190, 1118, 65, 481, -.314, 1.2, 1);
            Frond(0, 1250, 1110, 66, 415, -.31, 1.6, .95);
            Frond(3, 1546, 1103, -98, 385, .207, 2.1, 1);
            Frond(3, 1088, 1114, -77, 263, -.35, 1.7, .9);
            context.DrawBitmap(reef, new Rect(920, 160, 1000, 920));
            Frond(2, 1452, 1110, 57, 302, .08, 2.7, 1);
            Frond(2, 1884, 1150, -112, 430, -.22, 3, .96);
        }
        var glow = new Rect(790 + 26 * current, 746, 1020, 565);
        using (context.PushOpacity(.73 + .17 * Math.Sin(time * .49), glow))
            context.DrawEllipse(SeaGlow, null, glow.Center, glow.Width / 2, glow.Height / 2);

        void Frond(int index, double x, double y, double width, double height, double lean, double phase, double opacity)
        {
            var offset = lean + .025 * current + .014 * Math.Sin(time * .94 + phase);
            var bounds = new Rect(-.5, -1, 1, 1);
            using var transform = context.PushPreTransform(new Matrix(width, 0, -height * offset, height, x, y));
            using var alpha = context.PushOpacity(opacity, bounds);
            context.DrawBitmap(scene.Kelp[index], bounds);
        }
    }
}
