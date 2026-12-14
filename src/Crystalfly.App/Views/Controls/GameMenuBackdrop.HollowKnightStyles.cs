using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Crystalfly.App.Appearance;
using Crystalfly.Core.Configuration;

namespace Crystalfly.App.Views.Controls;

public sealed partial class GameMenuBackdrop
{
    // Godmaster's brightest beams cross the page title, which has no card behind it.
    private static readonly IImmutableBrush HkGodmasterHeader = new LinearGradientBrush
    {
        StartPoint = RelativePoint.TopLeft,
        EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
        GradientStops = [new(Color.Parse("#AB130D08"), 0), new(Color.Parse("#AD130D08"), .43),
            new(Color.Parse("#00130D08"), 1)]
    }.ToImmutable();

    private static void RenderHollowKnightStyle(DrawingContext context, GameMenuScene scene, Rect frame,
        Rect bounds, PlaybackTime time)
    {
        if (scene.Style == UiTheme.Infected && scene.HasArtwork)
        {
            // The colony swells on a three-second cycle. Keep a single cached plate.
            context.Custom(new Layer(bounds, frame, time, scene, scene.Background, (ctx, plate, area, _, seconds) =>
            {
                var pulse = .5 - .5 * Math.Cos(seconds * Math.Tau / 3);
                ctx.DrawBitmap(plate, area.Inflate(new Thickness(area.Width * .016 * pulse, area.Height * .016 * pulse)));
            }));
        }
        else context.DrawImage(scene.Background, frame);

        if (scene.Particle is not { } mote) return;
        // The Void's black droplets and smoke occlude the light instead of emitting it.
        using (context.PushRenderOptions(scene.Style == UiTheme.Void ? default : Additive))
            context.Custom(new Layer(bounds, frame, time, scene, mote,
                (ctx, particle, area, viewport, seconds) => HkDrawEffects(ctx, scene, particle, area, viewport, seconds)));
        if (scene.Style == UiTheme.Godmaster)
            context.FillRectangle(HkGodmasterHeader, new Rect(0, 0, bounds.Width, Math.Min(bounds.Height, 280)));
    }

    private static void HkDrawEffects(ImmediateDrawingContext context, GameMenuScene scene, Bitmap particle,
        Rect frame, Rect viewport, double seconds)
    {
        var details = scene.HkDetails;
        if (details.Count > 0)
        {
            switch (scene.Style)
            {
                case UiTheme.HiddenDreams:
                    for (var i = 0; i < 13; i++)
                    {
                        var p = Particles[i];
                        var x = frame.X + frame.Width * (p.X + .03 * Math.Sin(p.Phase + seconds * .12));
                        var y = frame.Y + frame.Height * (1.4 * Wrap(p.Y - seconds * .015) - .2);
                        var size = frame.Height * (.12 + p.Depth * .38);
                        var tile = new Rect(-size / 2, -size / 2, size, size);
                        var rotation = Matrix.CreateRotation(p.Phase + seconds * p.Drift * .17);
                        using var transform = context.PushPreTransform(rotation * Matrix.CreateTranslation(x, y));
                        using var opacity = context.PushOpacity(.112 + .086 * Math.Sin(p.Phase + seconds * .7), tile);
                        context.DrawBitmap(details[i % details.Count], tile);
                    }
                    break;
                case UiTheme.Godmaster:
                    DrawAt(context, details[0], 2417d / 2340, frame, viewport, .504, .438,
                        frame.Height * 2.167, .22 - .09 * Math.Cos(seconds * Math.Tau / 5.5));
                    break;
                case UiTheme.Infected or UiTheme.Void:
                    for (var i = 0; i < 7; i++)
                    {
                        var p = Particles[i];
                        var x = 1.6 * Wrap(p.X + seconds * .012) - .3;
                        var y = p.Y + .15 * Math.Sin(p.Phase + seconds * .14);
                        DrawAt(context, details[i % details.Count], 1, frame, viewport,
                            x, y, frame.Height * (.5 + .4 * p.Depth), .46);
                    }
                    break;
                case UiTheme.EternalOrdeal:
                    var water = details[(int)(seconds * 15 % details.Count)];
                    DrawAt(context, water, water.Size.AspectRatio, frame, viewport, .527, 1.105,
                        frame.Height * .398, .9);
                    break;
            }
        }

        var (count, sizePx, rise, drift, opacityScale) = scene.Style switch
        {
            UiTheme.HiddenDreams => (24, 10, .006, .002, .28),
            UiTheme.GrimmTroupe => (96, 46, .12, .039, .87),
            UiTheme.Lifeblood => (85, 32, .016, .004, .78),
            UiTheme.Godmaster => (70, 51, .029, .003, .48),
            UiTheme.Infected => (64, 29, .072, .012, .64),
            UiTheme.Void => (96, 35, .012, .005, .83),
            UiTheme.SteelSoul => (70, 21, .012, -.008, .49),
            UiTheme.EternalOrdeal => (72, 24, -.008, .003, .57),
            _ => (66, 18, -.007, -.005, .52)
        };
        var aspect = particle.Size.AspectRatio;
        for (var i = 0; i < count; i++)
        {
            var p = Particles[i];
            var x = Wrap(p.X + seconds * (drift + p.Drift * .006) + .007 * Math.Sin(p.Phase + seconds * .46));
            var y = Wrap(p.Y - seconds * rise * (.38 + p.Depth));
            var fade = Math.Min(1, Math.Min(y, 1 - y) * 12) * (.66 + .34 * Math.Sin(p.Phase + seconds * .91));
            var diameter = 5 + sizePx * p.Depth * p.Depth;
            DrawAt(context, particle, aspect, frame, viewport, x, y, frame.Height * diameter / 1080, opacityScale * fade);
        }
    }
}
