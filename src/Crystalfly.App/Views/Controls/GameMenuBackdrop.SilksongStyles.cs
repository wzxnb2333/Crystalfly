using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Crystalfly.App.Appearance;
using Crystalfly.Core.Configuration;

namespace Crystalfly.App.Views.Controls;

public sealed partial class GameMenuBackdrop
{
    private static void RenderSilksongStyle(DrawingContext context, GameMenuScene scene, Rect frame, Rect bounds,
        PlaybackTime time)
    {
        var scale = bounds.Height / 1080;
        var width = 1920 * scale;
        if (bounds.Width > width)
        {
            // Extend only the dark left margin. The lit scenery, eye of the needle and
            // ground keep their proportions and stay together on ultra-wide displays.
            frame = new Rect(bounds.Right - width, 0, width, bounds.Height);
            var split = Math.Round(frame.X + width * .25);
            var size = scene.Background.Size;
            var cut = (split - frame.X) / width * size.Width;
            context.DrawImage(scene.Background, new Rect(0, 0, cut, size.Height), new Rect(0, 0, split, bounds.Height));
            context.DrawImage(scene.Background, new Rect(cut, 0, size.Width - cut, size.Height),
                new Rect(split, 0, bounds.Width - split, bounds.Height));
        }
        else
        {
            // Keep the normal centre crop until the needle would run into the right edge.
            var x = Math.Min(frame.X, bounds.Width * .88 - 1560 * scale);
            frame = new Rect(x, 0, width, bounds.Height);
            context.DrawImage(scene.Background, frame);
        }
        context.Custom(new Layer(bounds, frame, time, scene, scene.Particle!,
            (ctx, mote, image, viewport, seconds) => SsDrawScene(ctx, scene, mote, image, viewport, seconds)));
    }

    private static void SsDrawScene(ImmediateDrawingContext context, GameMenuScene scene, Bitmap mote,
        Rect frame, Rect viewport, double time)
    {
        var theme = scene.Style;
        var (wind, fall, stretch) = theme switch
        {
            UiTheme.SilksongSong => (-.007, .021, 1.0),
            UiTheme.SilksongCradle => (.003, .037, .6),
            UiTheme.SilksongAbyss => (.001, -.046, .84),
            UiTheme.SilksongCursed => (-.004, .003, 1.4),
            UiTheme.SilksongSurface => (-.138, -.012, 4.6),
            UiTheme.SilksongSteel => (.009, -.029, .75),
            _ => (0.0, 0.0, 1.0)
        };
        var scale = frame.Height / 1080;
        var area = frame.Width < viewport.Width ? viewport : frame;
        foreach (var p in Particles)
        {
            var speed = .28 + p.Depth;
            var phase = p.Phase + time * .72;
            var x = Wrap(p.X + (wind * speed + p.Drift * .006) * time + .005 * Math.Sin(phase));
            var y = Wrap(p.Y + fall * speed * time + .01 * Math.Cos(phase));
            var fade = Math.Clamp(Math.Min(Math.Min(x, 1 - x), Math.Min(y, 1 - y)) * 26, 0, 1);
            var size = (6 + p.Depth * p.Depth * 16) * scale;
            if (theme == UiTheme.SilksongSurface) size *= .46;
            var alpha = theme == UiTheme.SilksongAbyss ? .85 : .38 + .17 * Math.Sin(phase);
            DrawAt(context, mote, stretch, area, viewport, x, y, size, alpha * fade);
        }

        if (scene.Foreground is not { } foreground) return;
        using var camera = context.PushPreTransform(new Matrix(scale, 0, 0, scale, frame.X, frame.Y));
        if (scene.SsGrass.Count != 0) SsDrawGrass(context, scene.SsGrass, time, front: false);
        context.DrawBitmap(foreground, new Rect(720, 0, 1200, 1080));
        if (scene.SsGrass.Count != 0) SsDrawGrass(context, scene.SsGrass, time, front: true);
    }

    // Bottom-left offsets within the original 361 x 423 frames. The atlas trims each
    // frame separately, so centring its cropped pixels would move the roots in the wind.
    private static readonly (int X, int Y)[] SsGrassOffsets =
    [
        (88, 0), (83, 0), (77, 0), (87, 0), (129, 0), (127, 0), (121, 2),
        (23, 0), (22, 0), (10, 0), (89, 0), (105, 4), (89, 0), (57, 7),
        (202, 0), (207, 0), (212, 4), (220, 0), (207, 0), (195, 0), (185, 8),
        (144, 0), (151, 0), (155, 0), (200, 1), (222, 1), (204, 0), (170, 5),
        (233, 0), (234, 0), (241, 1), (241, 0), (242, 2), (237, 0), (239, 4)
    ];

    // Menu_Surface_Theme_Grass1 skips two frames. The other four clips use all seven.
    private static readonly int[] SsGrassFirstClip = [0, 2, 3, 4, 6];
    private static readonly int[] SsGrassFrameRates = [11, 12, 13, 12, 14];

    private static void SsDrawGrass(ImmediateDrawingContext context, IReadOnlyList<Bitmap> frames, double time, bool front)
    {
        if (front)
        {
            Draw(1, 1657, 1109, 1.25, 1.44, 60);
            Draw(0, 1552, 1167, -1.2, 1.14, -18);
            Draw(0, 1516, 1249, -1.08, 1.12, 2);
        }
        else
        {
            Draw(0, 1306, 1092, -.76, .79, -17.4);
            Draw(2, 1205, 1118, -.76, .79, -17.4);
            Draw(1, 1243, 1102, -.76, .79, -17.4);
            Draw(0, 1947, 1188, -1.01, .93, 3.4);
            Draw(2, 1810, 1174, -1.01, .93, 3.4);
            Draw(3, 1615, 1151, -1.01, .93, 3.4);
            Draw(4, 1598, 1153, -1.01, .93, 3.4);
        }

        void Draw(int clip, double x, double y, double sx, double sy, double angle)
        {
            var frame = (int)(time * SsGrassFrameRates[clip]);
            var index = clip == 0 ? SsGrassFirstClip[frame % SsGrassFirstClip.Length] : 7 * clip + frame % 7;
            var image = frames[index];
            var offset = SsGrassOffsets[index];
            var rect = new Rect(offset.X - 180.5, -offset.Y - image.Size.Height, image.Size.Width, image.Size.Height);
            var (sine, cosine) = Math.SinCos(angle * Math.PI / 180);
            using var transform = context.PushPreTransform(new Matrix(sx * cosine, sx * sine, -sy * sine, sy * cosine, x, y));
            context.DrawBitmap(image, rect);
        }
    }
}
