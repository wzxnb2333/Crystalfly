using Avalonia.Animation.Easings;

namespace Crystalfly.App.Services;

/// <summary>
/// CSS-style <c>cubic-bezier(0.22, 1, 0.36, 1)</c>: a quick but soft start that keeps
/// decelerating all the way to rest, so sliders and scroll glides never stop abruptly.
/// </summary>
internal sealed class SmoothDecelerateEasing : Easing
{
    private const double X1 = 0.22;
    private const double Y1 = 1.0;
    private const double X2 = 0.36;
    private const double Y2 = 1.0;

    public static SmoothDecelerateEasing Instance { get; } = new();

    public override double Ease(double progress)
    {
        var x = Math.Clamp(progress, 0d, 1d);
        if (x is 0d or 1d)
        {
            return x;
        }

        return Bezier(SolveCurveX(x), Y1, Y2);
    }

    private static double Bezier(double t, double p1, double p2)
    {
        var inverse = 1 - t;
        return (3 * inverse * inverse * t * p1) + (3 * inverse * t * t * p2) + (t * t * t);
    }

    private static double BezierSlope(double t, double p1, double p2)
    {
        var inverse = 1 - t;
        return (3 * inverse * inverse * p1) + (6 * inverse * t * (p2 - p1)) + (3 * t * t * (1 - p2));
    }

    private static double SolveCurveX(double x)
    {
        // Newton-Raphson converges in a few steps for this monotonic curve; fall back to
        // bisection when the slope flattens.
        var t = x;
        for (var i = 0; i < 8; i++)
        {
            var error = Bezier(t, X1, X2) - x;
            if (Math.Abs(error) < 1e-6)
            {
                return t;
            }

            var slope = BezierSlope(t, X1, X2);
            if (Math.Abs(slope) < 1e-6)
            {
                break;
            }

            t -= error / slope;
        }

        double low = 0, high = 1;
        t = x;
        for (var i = 0; i < 32; i++)
        {
            var value = Bezier(t, X1, X2);
            if (Math.Abs(value - x) < 1e-6)
            {
                break;
            }

            if (value < x)
            {
                low = t;
            }
            else
            {
                high = t;
            }

            t = (low + high) / 2;
        }

        return t;
    }
}
