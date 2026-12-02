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

    private static readonly IBrush CrystalHalo = new RadialGradientBrush
    {
        GradientStops = [new(Color.Parse("#BCFFF0F8"), 0), new(Color.Parse("#82F5CBEF"), .14),
            new(Color.Parse("#39E9ADEA"), .42), new(Color.Parse("#00CE90DF"), 1)]
    };

    private static readonly IBrush DustLight = new RadialGradientBrush
    {
        GradientStops = [new(Color.Parse("#FFFFF7E9"), 0), new(Color.Parse("#E7FCE8D8"), .24),
            new(Color.Parse("#54F4D6D9"), .49), new(Color.Parse("#00DEC2DE"), 1)]
    };

    private static void DrawAmethyst(DrawingContext context, Bitmap sunlight, Rect frame, double time)
    {
        // The sunlight plate contains parallel shafts and their shadows on the painted rock.
        DrawLight(context, sunlight, frame, .89 + .075 * Math.Cos(time * .43) + .035 * Math.Sin(time * .72));
        using var coordinates = context.PushTransform(new Matrix(
            frame.Width / CavernSize.Width, 0, 0, frame.Height / CavernSize.Height, frame.X, frame.Y));

        foreach (var (tip, radius, phase) in CrystalTips)
        {
            var glow = .5 + .5 * Math.Cos(time * .79 + phase);
            using (context.PushOpacity(.43 + .43 * glow))
                context.DrawEllipse(CrystalHalo, null, tip, radius, radius);

            var glint = glow * glow * glow * glow;
            var length = radius * (.065 + .21 * glint);
            using (context.PushOpacity(.23 + .73 * glint))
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
            using var opacity = context.PushOpacity(edge * shimmer * (.38 + .60 * sunward));
            context.DrawEllipse(DustLight, null, new Point(x * CavernSize.Width, y * CavernSize.Height), radius, radius);
        }
    }
}
