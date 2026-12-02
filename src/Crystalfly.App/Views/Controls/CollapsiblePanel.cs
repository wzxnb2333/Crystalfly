using Avalonia;
using Avalonia.Controls;

namespace Crystalfly.App.Views.Controls;

public sealed class CollapsiblePanel : Decorator
{
    public static readonly StyledProperty<double> ExpansionProgressProperty =
        AvaloniaProperty.Register<CollapsiblePanel, double>(nameof(ExpansionProgress));

    static CollapsiblePanel()
    {
        ClipToBoundsProperty.OverrideDefaultValue<CollapsiblePanel>(true);
        AffectsMeasure<CollapsiblePanel>(ExpansionProgressProperty);
    }

    public double ExpansionProgress
    {
        get => GetValue(ExpansionProgressProperty);
        set => SetValue(ExpansionProgressProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if ((change.Property == ExpansionProgressProperty || change.Property == ChildProperty) && Child is { } child)
            child.IsVisible = ExpansionProgress > 0;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Child is not { IsVisible: true } child) return default;

        // Measure and arrange the content at full height. Only the viewport animates.
        child.Measure(availableSize.WithHeight(double.PositiveInfinity));
        return child.DesiredSize.WithHeight(child.DesiredSize.Height * ExpansionProgress);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Child is { IsVisible: true } child)
            child.Arrange(new Rect(finalSize.WithHeight(child.DesiredSize.Height)));

        return finalSize;
    }
}
