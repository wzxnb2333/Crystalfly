using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace Crystalfly.App.Services;

/// <summary>
/// Slides the shared highlight of a vertical side navigation (<c>Border.cfp-local-nav-indicator</c>)
/// to whichever sibling <c>Button.cfp-local-nav</c> carries the <c>active</c> class.
/// </summary>
/// <remarks>
/// The indicator lives in the same <see cref="Panel"/> as the <c>StackPanel.cfp-manage-nav</c>
/// that holds the buttons, so it never takes part in layout. It follows class changes
/// itself; callers only need to register it once.
/// </remarks>
internal sealed class LocalNavigationIndicators
{
    internal static readonly TimeSpan SlideDuration = TimeSpan.FromMilliseconds(340);

    private readonly Func<bool> isFullMotionEnabled;
    private readonly Dictionary<Border, Registration> registrations = [];

    internal LocalNavigationIndicators(Func<bool> isFullMotionEnabled)
    {
        this.isFullMotionEnabled = isFullMotionEnabled;
    }

    internal static bool IsIndicator(Control control) =>
        control is Border border && border.Classes.Contains("cfp-local-nav-indicator");

    internal void Register(Border indicator)
    {
        if (registrations.ContainsKey(indicator)
            || indicator.Parent is not Panel host
            || host.Children.OfType<StackPanel>().FirstOrDefault(panel => panel.Classes.Contains("cfp-manage-nav")) is not { } navigation)
        {
            return;
        }

        if (indicator.RenderTransform is not TranslateTransform)
        {
            indicator.RenderTransform = new TranslateTransform();
        }

        var buttons = navigation.Children.OfType<Button>().Where(button => button.Classes.Contains("cfp-local-nav")).ToArray();
        var registration = new Registration(host, navigation, buttons);
        registration.ClassesChanged = (_, _) => Schedule(indicator, animate: true);
        registration.SizeChanged = (_, _) => Schedule(indicator, animate: false);
        foreach (var button in buttons)
        {
            button.Classes.CollectionChanged += registration.ClassesChanged;
        }

        navigation.SizeChanged += registration.SizeChanged;
        registrations.Add(indicator, registration);
        Update(indicator, animate: false);
    }

    internal void UpdateAll(bool animate)
    {
        foreach (var indicator in registrations.Keys)
        {
            Update(indicator, animate);
        }
    }

    internal void Shutdown()
    {
        foreach (var (indicator, registration) in registrations)
        {
            foreach (var button in registration.Buttons)
            {
                button.Classes.CollectionChanged -= registration.ClassesChanged;
            }

            registration.Navigation.SizeChanged -= registration.SizeChanged;
            indicator.Transitions = null;
            if (indicator.RenderTransform is TranslateTransform transform)
            {
                transform.Transitions = null;
            }
        }

        registrations.Clear();
    }

    private void Schedule(Border indicator, bool animate) =>
        Dispatcher.UIThread.Post(() => Update(indicator, animate), DispatcherPriority.Render);

    internal void Update(Border indicator, bool animate)
    {
        if (!registrations.TryGetValue(indicator, out var registration)
            || indicator.RenderTransform is not TranslateTransform transform)
        {
            return;
        }

        var selected = registration.Buttons.FirstOrDefault(button => button.IsVisible && button.Classes.Contains("active"));
        if (selected is null || selected.Bounds.Height <= 0
            || selected.TranslatePoint(default, registration.Host) is not { } origin)
        {
            indicator.IsVisible = false;
            return;
        }

        // Only glide between two visible positions; first placement and page re-entry snap.
        var glide = animate && indicator.IsVisible && registration.Host.IsEffectivelyVisible && isFullMotionEnabled();
        transform.Transitions = glide
            ? [new DoubleTransition { Property = TranslateTransform.YProperty, Duration = SlideDuration, Easing = SmoothDecelerateEasing.Instance }]
            : null;
        indicator.Transitions = glide
            ? [new DoubleTransition { Property = Avalonia.Layout.Layoutable.HeightProperty, Duration = SlideDuration, Easing = SmoothDecelerateEasing.Instance }]
            : null;
        indicator.Height = selected.Bounds.Height;
        transform.Y = origin.Y;
        indicator.IsVisible = true;
    }

    private sealed class Registration(Panel host, StackPanel navigation, Button[] buttons)
    {
        public Panel Host { get; } = host;
        public StackPanel Navigation { get; } = navigation;
        public Button[] Buttons { get; } = buttons;
        public System.Collections.Specialized.NotifyCollectionChangedEventHandler ClassesChanged { get; set; } = null!;
        public EventHandler<SizeChangedEventArgs> SizeChanged { get; set; } = null!;
    }
}
