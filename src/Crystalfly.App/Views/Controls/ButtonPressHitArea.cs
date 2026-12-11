using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Rendering;

namespace Crystalfly.App.Views.Controls;

/// <summary>
/// Stationary hit-test backdrop inside <c>CfButtonTheme</c> so press animations that shrink
/// <c>PART_ContentPresenter</c> never drop clicks on inclusive right and bottom edges.
/// </summary>
public sealed class ButtonPressHitArea : Control, ICustomHitTest
{
    public override void Render(DrawingContext context)
    {
        if (Bounds.Width > 0 && Bounds.Height > 0)
        {
            context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
        }
    }

    public bool HitTest(Point point) =>
        Bounds.Width > 0
        && Bounds.Height > 0
        && point.X >= 0
        && point.X <= Bounds.Width
        && point.Y >= 0
        && point.Y <= Bounds.Height;
}
