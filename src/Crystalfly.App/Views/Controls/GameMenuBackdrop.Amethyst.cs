using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace Crystalfly.App.Views.Controls;

public sealed partial class GameMenuBackdrop
{
    public static readonly StyledProperty<Bitmap?> AmethystSunlightProperty =
        AvaloniaProperty.Register<GameMenuBackdrop, Bitmap?>(nameof(AmethystSunlight));

    public Bitmap? AmethystSunlight
    {
        get => GetValue(AmethystSunlightProperty);
        set => SetValue(AmethystSunlightProperty, value);
    }

    // Coordinates in the illustrated cave. The same cover transform keeps the light
    // and each glint on its crystal when the window crops the sides or the ceiling.
    private static readonly Size CavernSize = new(1672, 941);
    private static readonly (Point Tip, double Radius, double Phase)[] CrystalTips =
    [
        (new(1614, 279), 74, .35),
        (new(1384, 438), 46, 3.12),
        (new(1284, 500), 55, 1.85),
        (new(1172, 626), 34, 4.74),
        (new(206, 221), 32, 2.52)
    ];

    private static readonly IImmutableBrush CrystalHalo = new RadialGradientBrush
    {
        GradientStops = [new(Color.Parse("#BCFFF0F8"), 0), new(Color.Parse("#82F5CBEF"), .14),
            new(Color.Parse("#39E9ADEA"), .42), new(Color.Parse("#00CE90DF"), 1)]
    }.ToImmutable();

    private static readonly IImmutableBrush DustLight = new RadialGradientBrush
    {
        GradientStops = [new(Color.Parse("#FFFFF7E9"), 0), new(Color.Parse("#E7FCE8D8"), .24),
            new(Color.Parse("#54F4D6D9"), .49), new(Color.Parse("#00DEC2DE"), 1)]
    }.ToImmutable();

    private static void DrawAmethyst(ImmediateDrawingContext context, Bitmap sunlight, Rect frame, Rect viewport, double time)
    {
        // The sunlight plate contains parallel shafts and their shadows on the painted rock.
        DrawLight(context, sunlight, frame, .89 + .075 * Math.Cos(time * .43) + .035 * Math.Sin(time * .72));
        var scaleX = frame.Width / CavernSize.Width;
        var scaleY = frame.Height / CavernSize.Height;
        var visible = new Rect(-frame.X / scaleX, -frame.Y / scaleY, viewport.Width / scaleX, viewport.Height / scaleY);
        using var coordinates = context.PushPreTransform(new Matrix(scaleX, 0, 0, scaleY, frame.X, frame.Y));

        foreach (var (tip, radius, phase) in CrystalTips)
        {
            var glow = .5 + .5 * Math.Cos(time * .79 + phase);
            var bounds = new Rect(tip.X - radius, tip.Y - radius, 2 * radius, 2 * radius);
            if (!visible.Intersects(bounds)) continue;
            using (context.PushOpacity(.43 + .43 * glow, bounds))
                context.DrawEllipse(CrystalHalo, null, tip, radius, radius);

            var glint = glow * glow * glow * glow;
            var length = radius * (.065 + .21 * glint);
            using (context.PushOpacity(.23 + .73 * glint, bounds))
            {
                context.DrawEllipse(DustLight, null, tip, length, length * .12);
                context.DrawEllipse(DustLight, null, tip, length * .12, length * .77);
            }
        }

        for (var i = 0; i < 68; i++)
        {
            var p = Particles[i];
            var x = Wrap(p.X + time * (.0009 + .0033 * p.Depth) * p.Drift + .008 * Math.Sin(p.Phase + time * .24));
            var y = Wrap(p.Y - time * (.0024 + .0046 * p.Depth) + .002 * Math.Sin(p.Phase + time * .31));
            var edge = Math.Clamp(24 * Math.Min(Math.Min(x, 1 - x), Math.Min(y, 1 - y)), 0, 1);
            var sunward = Math.Clamp((x + .32 * y - .23) * 1.5, 0, 1);
            var shimmer = .74 + .26 * Math.Sin(p.Phase + time * (.55 + .36 * p.Depth));
            var radius = 1.9 + 4.4 * p.Depth * p.Depth;
            var center = new Point(x * CavernSize.Width, y * CavernSize.Height);
            var bounds = new Rect(center.X - radius, center.Y - radius, 2 * radius, 2 * radius);
            if (edge == 0 || !visible.Intersects(bounds)) continue;
            using var opacity = context.PushOpacity(edge * shimmer * (.38 + .60 * sunward), bounds);
            context.DrawEllipse(DustLight, null, center, radius, radius);
        }
    }
}
