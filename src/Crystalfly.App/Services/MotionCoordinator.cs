using System.Diagnostics;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Crystalfly.App.ViewModels;
using Crystalfly.App.Views.Controls;
using Crystalfly.Core.Configuration;
using Ursa.Controls;

namespace Crystalfly.App.Services;

public sealed class MotionCoordinator
{
    private sealed record LoadingWalkStrip(
        TranslateTransform KnightTransform,
        TranslateTransform? HornetTransform,
        LoadingContainer Host);

    private static readonly TimeSpan KnightWalkFrameInterval = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan HornetWalkFrameInterval = TimeSpan.FromMilliseconds(1000d / 15);
    private const int KnightWalkFrameCount = 4;
    private const double KnightWalkFrameWidth = 45;
    private const int HornetWalkFrameCount = 10;
    private const double HornetWalkFrameWidth = 60;

    private readonly Window owner;
    private readonly Func<bool> isFollowSystemMotion;
    private readonly Func<bool> isReducedMotion;
    private readonly Func<bool>? clientAreaAnimationsEnabled;
    private bool? cachedClientAreaAnimationsEnabled;
    private bool watchingSystemMotion;
    private readonly List<LoadingWalkStrip> loadingWalkStrips = [];
    private readonly HashSet<Control> entranceAnimationTargets = [];
    private readonly Dictionary<Control, long> entranceAnimationGenerations = [];
    private readonly Dictionary<Control, EntranceMotion> entranceAnimationTransforms = [];
    private readonly Dictionary<Control, CancellationTokenSource> entranceAnimationCancellations = [];
    private readonly Dictionary<Control, EntranceFrameState> activeEntranceAnimations = [];
    private readonly List<EntranceFrameState> completedEntranceAnimations = [];
    private readonly Dictionary<Control, (INotifyPropertyChanged Source, PropertyChangedEventHandler Handler)> downloadMotionSources = [];
    private readonly Dictionary<Control, string?> downloadMotionStageTexts = [];
    private sealed class DialogExitState
    {
        public required Image Ghost { get; init; }
        public required RenderTargetBitmap Bitmap { get; init; }
        public required TranslateTransform? Translate { get; init; }
        public required ScaleTransform? Scale { get; init; }
        public long StartedTimestamp { get; set; }
        public bool HasStarted { get; set; }
    }

    private readonly Dictionary<Control, Transitions?> motionBaseTransitions = [];
    private readonly Dictionary<TextBox, (Border Border, Transitions? BaseTransitions)> textBoxBorderTransitions = [];
    private readonly Dictionary<Button, MicroMotion> microInteractionTransforms = [];
    private readonly Dictionary<CustomDialogControl, (Rect Bounds, EventHandler LayoutHandler)> trackedDialogs = [];
    private readonly List<DialogExitState> activeDialogExits = [];
    private readonly Dictionary<DependencyGraphEdges, (Visual[] Ancestors, EventHandler<AvaloniaPropertyChangedEventArgs> Handler)> graphVisibilityObservers = [];
    private readonly SmoothWheelScroller smoothWheelScroller;
    private readonly LocalNavigationIndicators localNavigationIndicators;
    private long entranceAnimationGeneration;
    private DispatcherTimer? knightWalkTimer;
    private bool entranceAnimationFrameScheduled;
    private bool dialogExitFrameScheduled;
    private bool isShutdown;
    private int knightWalkFrame;
    private bool knightWalkUsesHornet;
    private IDisposable? loadedSubscription;
    private Border? speedrunTabIndicator;
    private EventHandler<SizeChangedEventArgs>? speedrunTabIndicatorSizeChanged;
    private long rowBatchTimestamp;
    private int rowBatchCount;

    internal MotionCoordinator(
        Window owner,
        Func<bool> isFollowSystemMotion,
        Func<bool> isReducedMotion,
        Func<bool>? clientAreaAnimationsEnabled = null)
    {
        this.owner = owner;
        this.isFollowSystemMotion = isFollowSystemMotion;
        this.isReducedMotion = isReducedMotion;
        this.clientAreaAnimationsEnabled = clientAreaAnimationsEnabled;
        smoothWheelScroller = new SmoothWheelScroller(owner, IsFullMotionEnabled);
        localNavigationIndicators = new LocalNavigationIndicators(IsFullMotionEnabled);
    }

    /// <summary>Window class that lets XAML styles opt into motion only under full motion.</summary>
    internal const string FullMotionWindowClass = "cfp-motion-full";
    internal const string ReducedMotionWindowClass = "cfp-motion-reduced";
    internal const string OffMotionWindowClass = "cfp-motion-off";

    internal SmoothWheelScroller WheelScroller => smoothWheelScroller;

    internal void Start()
    {
        if (isShutdown) return;
        if (!watchingSystemMotion && owner.TryGetPlatformHandle()?.HandleDescriptor == "HWND")
        {
            Win32Properties.AddWndProcHookCallback(owner, OnSystemSettingsMessage);
            watchingSystemMotion = true;
        }
        loadedSubscription ??= Control.LoadedEvent.AddClassHandler<Control>((control, _) =>
        {
            var isEntrance = IsEntranceAnimationTarget(control);
            var isIndicator = LocalNavigationIndicators.IsIndicator(control);
            var isTransition = IsTransitionTarget(control);
            if (!isEntrance && !isIndicator && !isTransition) return;
            if (!BelongsToOwner(control)) return;
            if (isEntrance) RegisterMotionTarget(control, animate: true);
            if (isIndicator) localNavigationIndicators.Register((Border)control);
            if (isTransition) ConfigureControlTransitions(control);
        });
        smoothWheelScroller.Attach();
        SubscribeEntranceAnimations();
        StartKnightWalkAnimation();
    }

    internal void RegisterMotionTargets(bool animateNewTargets)
    {
        foreach (var control in owner.GetVisualDescendants().OfType<Control>().Where(IsEntranceAnimationTarget))
        {
            RegisterMotionTarget(control, animateNewTargets);
        }
        // Static XAML surfaces only attach to the visual tree once their page
        // is shown (ScrollViewer templates apply lazily), so visual-descendant
        // scans miss subpages on pages that were never opened. Walk the logical
        // tree once to register both static motion targets and navigation indicators.
        foreach (var control in EnumerateLogicalControls(owner))
        {
            if (IsEntranceAnimationTarget(control))
            {
                RegisterMotionTarget(control, animateNewTargets);
            }
            if (LocalNavigationIndicators.IsIndicator(control))
            {
                localNavigationIndicators.Register((Border)control);
            }
        }
        ConfigureMicroInteractionTransitions();
    }

    private static IEnumerable<Control> EnumerateLogicalControls(StyledElement root)
    {
        if (root is not ILogical logical)
        {
            yield break;
        }

        foreach (var child in logical.LogicalChildren)
        {
            if (child is StyledElement styledChild)
            {
                if (styledChild is Control control)
                {
                    yield return control;
                }

                foreach (var descendant in EnumerateLogicalControls(styledChild))
                {
                    yield return descendant;
                }
            }
        }
    }

    internal void RegisterMotionTarget(Control control, bool animate)
    {
        if (isShutdown || !entranceAnimationTargets.Add(control))
        {
            return;
        }
        control.PropertyChanged += OnEntranceTargetPropertyChanged;
        if (control is DependencyGraphEdges edges)
        {
            edges.AttachedToVisualTree += OnGraphEdgesAttached;
            ObserveGraphVisibility(edges);
        }
        if (control.Classes.Contains("cfp-download-motion"))
        {
            AttachDownloadMotionSource(control);
        }
        if (IsDynamicMotionTarget(control))
        {
            control.DetachedFromVisualTree += OnDynamicMotionTargetDetached;
        }
        if (animate && control.IsEffectivelyVisible
            && (IsOpacityEntranceTarget(control) || IsRowEntranceTarget(control)))
        {
            QueueEntranceAnimation(control);
        }
    }

    internal void UpdateMotionPreference(bool replayVisiblePages = false)
    {
        // A preference change must stop an already-running spatial animation too.
        CancelEntranceAnimations();
        owner.Classes.Set(FullMotionWindowClass, IsFullMotionEnabled());
        owner.Classes.Set(ReducedMotionWindowClass, IsReducedMotionEnabled());
        owner.Classes.Set(OffMotionWindowClass, !IsMotionEnabled());
        if (owner.FindControl<OverlayDialogHost>("MainOverlayDialogHost") is { } overlayHost)
        {
            overlayHost.IsAnimationDisabled = !IsMotionEnabled();
        }
        if (!IsFullMotionEnabled()) smoothWheelScroller.FinishAll();
        UpdateGameAvatar(animate: false);
        UpdateTopNavigationIndicator(animate: false);
        if (speedrunTabIndicator is not null)
        {
            AnimateSpeedrunTabIndicator(speedrunTabIndicator, animate: false);
        }
        localNavigationIndicators.UpdateAll(animate: false);
        ConfigureMicroInteractionTransitions();
        if (IsMotionEnabled() && replayVisiblePages)
        {
            foreach (var control in entranceAnimationTargets.Where(control =>
                         control.IsVisible && control.Classes.Contains("cfp-page")))
            {
                QueueEntranceAnimation(control);
            }
        }
        UpdateKnightWalkAnimationState();
    }

    internal void UpdateGameAvatar(bool animate)
    {
        var silksong = IsSilksongSelected();
        UpdateKnightWalkAnimationState();
        if (owner.FindControl<Image>("KnightGameAvatar") is not { } knight
            || owner.FindControl<Image>("HornetGameAvatar") is not { } hornet)
            return;
        var motionEnabled = animate && owner.IsVisible
            && owner.DataContext is MainViewModel { IsLaunchPage: true } && IsMotionEnabled();
        var fullMotion = motionEnabled && IsFullMotionEnabled();
        var opacityDuration = IsFullMotionEnabled() ? TimeSpan.FromMilliseconds(180) : ReducedEntranceDuration;
        foreach (var (image, active) in new[] { (knight, !silksong), (hornet, silksong) })
        {
            image.Transitions = motionEnabled
                ? new Transitions { new DoubleTransition { Property = Visual.OpacityProperty,
                    Duration = opacityDuration, Easing = SharedCubicEaseOut } }
                : null;
            if (image.RenderTransform is ScaleTransform scale)
            {
                scale.Transitions = fullMotion ? CreateScaleTransitions(TimeSpan.FromMilliseconds(180)) : null;
                scale.ScaleX = scale.ScaleY = active || !fullMotion ? 1 : 0.94;
            }
            image.Opacity = active ? 1 : 0;
        }
    }

    internal void ObserveSpeedrunTabIndicator(Border indicator)
    {
        if (speedrunTabIndicator is not null && speedrunTabIndicatorSizeChanged is not null)
        {
            speedrunTabIndicator.SizeChanged -= speedrunTabIndicatorSizeChanged;
        }

        speedrunTabIndicator = indicator;
        speedrunTabIndicatorSizeChanged = (_, _) => AnimateSpeedrunTabIndicator(indicator, animate: false);
        indicator.SizeChanged += speedrunTabIndicatorSizeChanged;
        AnimateSpeedrunTabIndicator(indicator, animate: false);
    }

    internal void AnimateSpeedrunTabIndicator(Control indicator, bool animate = true)
    {
        if (indicator.RenderTransform is not TranslateTransform transform)
        {
            return;
        }

        double target = owner.DataContext is MainViewModel { IsSpeedrunActivityTab: true }
            ? indicator.Bounds.Width
            : 0d;
        var glide = animate && indicator.IsEffectivelyVisible && owner.IsVisible && IsFullMotionEnabled();
        transform.Transitions = glide
            ? new Transitions
            {
                new DoubleTransition
                {
                    Property = TranslateTransform.XProperty,
                    Duration = IndicatorSlideDuration,
                    Easing = SmoothDecelerateEasing.Instance
                }
            }
            : null;
        transform.X = target;
    }

    internal void UpdateTopNavigationIndicator(bool animate)
    {
        if (owner.FindControl<Border>("TopNavigationIndicator") is not { RenderTransform: TranslateTransform transform } indicator
            || owner.FindControl<StackPanel>("TopNavigationButtons") is not { } buttons) return;
        var selected = buttons.Children.OfType<Button>().FirstOrDefault(button => button.Classes.Contains("active"));
        var enabled = animate && indicator.IsVisible && owner.IsVisible && IsFullMotionEnabled();
        transform.Transitions = enabled ? new Transitions { new DoubleTransition
        {
            Property = TranslateTransform.XProperty, Duration = IndicatorSlideDuration, Easing = SmoothDecelerateEasing.Instance
        } } : null;
        indicator.Transitions = enabled ? new Transitions { new DoubleTransition
        {
            Property = Control.WidthProperty, Duration = IndicatorSlideDuration, Easing = SmoothDecelerateEasing.Instance
        } } : null;
        if (selected is null || selected.Bounds.Width <= 0)
        {
            indicator.IsVisible = false;
            return;
        }
        indicator.Width = selected.Bounds.Width;
        transform.X = selected.TranslatePoint(default, buttons)?.X ?? 0;
        indicator.IsVisible = true;
    }

    internal void Shutdown()
    {
        isShutdown = true;
        if (watchingSystemMotion)
        {
            Win32Properties.RemoveWndProcHookCallback(owner, OnSystemSettingsMessage);
            watchingSystemMotion = false;
        }
        loadedSubscription?.Dispose();
        loadedSubscription = null;
        if (speedrunTabIndicator is not null && speedrunTabIndicatorSizeChanged is not null)
        {
            speedrunTabIndicator.SizeChanged -= speedrunTabIndicatorSizeChanged;
        }
        speedrunTabIndicator = null;
        speedrunTabIndicatorSizeChanged = null;
        smoothWheelScroller.Detach();
        localNavigationIndicators.Shutdown();
        owner.Classes.Set(FullMotionWindowClass, false);
        owner.Classes.Set(ReducedMotionWindowClass, false);
        owner.Classes.Set(OffMotionWindowClass, false);
        UpdateTopNavigationIndicator(animate: false);
        owner.PropertyChanged -= OnWindowPropertyChanged;
        foreach (var (dialog, entry) in trackedDialogs.ToArray())
        {
            dialog.LayoutUpdated -= entry.LayoutHandler;
        }
        trackedDialogs.Clear();
        ClearDialogExitAnimations();
        foreach (var target in entranceAnimationTargets.ToArray())
        {
            UnregisterMotionTarget(target);
        }
        RestoreMicroInteractionTransforms();
        foreach (var control in motionBaseTransitions.Keys.ToArray()) RestoreControlTransitions(control);
        foreach (var textBox in textBoxBorderTransitions.Keys.ToArray()) RestoreTextBoxBorderTransitions(textBox);
        entranceAnimationTargets.Clear();
        entranceAnimationGenerations.Clear();
        entranceAnimationFrameScheduled = false;
        activeEntranceAnimations.Clear();
        completedEntranceAnimations.Clear();
        entranceAnimationTransforms.Clear();
        foreach (var cancellation in entranceAnimationCancellations.Values)
        {
            cancellation.Cancel();
            cancellation.Dispose();
        }
        entranceAnimationCancellations.Clear();
        if (knightWalkTimer is not null)
        {
            knightWalkTimer.Stop();
            knightWalkTimer.Tick -= OnKnightWalkTick;
            knightWalkTimer = null;
        }

        foreach (var strip in loadingWalkStrips)
        {
            strip.Host.PropertyChanged -= OnKnightLoadingHostPropertyChanged;
        }

        loadingWalkStrips.Clear();
    }

    private void StartKnightWalkAnimation()
    {
        if (knightWalkTimer is not null) return;
        foreach (var (knightImageName, hornetImageName, hostName) in new[]
        {
            ("GlobalKnightWalkImage", "GlobalHornetWalkImage", "GlobalLoadingHost")
        })
        {
            var knightImage = owner.FindControl<Image>(knightImageName);
            var host = owner.FindControl<LoadingContainer>(hostName);
            if (knightImage is null || host is null)
            {
                continue;
            }

            var knightTransform = new TranslateTransform();
            knightImage.RenderTransform = knightTransform;
            TranslateTransform? hornetTransform = null;
            if (owner.FindControl<Image>(hornetImageName) is { } hornetImage)
            {
                hornetTransform = new TranslateTransform();
                hornetImage.RenderTransform = hornetTransform;
            }

            loadingWalkStrips.Add(new(knightTransform, hornetTransform, host));
            host.PropertyChanged += OnKnightLoadingHostPropertyChanged;
        }

        if (loadingWalkStrips.Count == 0)
        {
            return;
        }

        knightWalkUsesHornet = IsSilksongSelected();
        knightWalkTimer = new DispatcherTimer
        {
            Interval = knightWalkUsesHornet ? HornetWalkFrameInterval : KnightWalkFrameInterval
        };
        knightWalkTimer.Tick += OnKnightWalkTick;
        owner.PropertyChanged += OnWindowPropertyChanged;
        UpdateKnightWalkAnimationState();
    }

    private bool IsSilksongSelected() => owner.DataContext is MainViewModel { IsSilksong: true };

    private void OnKnightLoadingHostPropertyChanged(
        object? sender,
        AvaloniaPropertyChangedEventArgs eventArgs)
    {
        if (eventArgs.Property == LoadingContainer.IsLoadingProperty
            || eventArgs.Property == Visual.IsVisibleProperty)
        {
            UpdateKnightWalkAnimationState();
        }
    }

    private void OnWindowPropertyChanged(
        object? sender,
        AvaloniaPropertyChangedEventArgs eventArgs)
    {
        if (eventArgs.Property == Visual.IsVisibleProperty
            || eventArgs.Property == Window.WindowStateProperty)
        {
            UpdateKnightWalkAnimationState();
        }
    }

    private void OnKnightWalkTick(object? sender, EventArgs eventArgs)
    {
        if (!ShouldAnimateKnight())
        {
            UpdateKnightWalkAnimationState();
            return;
        }

        if (IsSilksongSelected() != knightWalkUsesHornet)
        {
            UpdateKnightWalkAnimationState();
            return;
        }

        if (knightWalkUsesHornet)
        {
            knightWalkFrame = (knightWalkFrame + 1) % HornetWalkFrameCount;
            var offset = -knightWalkFrame * HornetWalkFrameWidth;
            foreach (var strip in loadingWalkStrips)
            {
                strip.KnightTransform.X = 0;
                if (strip.HornetTransform is not null) strip.HornetTransform.X = offset;
            }
            return;
        }

        knightWalkFrame = (knightWalkFrame + 1) % KnightWalkFrameCount;
        var knightOffset = -knightWalkFrame * KnightWalkFrameWidth;
        foreach (var strip in loadingWalkStrips)
        {
            strip.KnightTransform.X = knightOffset;
            if (strip.HornetTransform is not null) strip.HornetTransform.X = 0;
        }
    }

    private bool ShouldAnimateKnight() =>
        IsFullMotionEnabled()
        && owner.IsVisible
        && owner.WindowState != WindowState.Minimized
        && loadingWalkStrips.Any(strip => strip.Host.IsLoading && strip.Host.IsEffectivelyVisible);

    private void UpdateKnightWalkAnimationState()
    {
        if (knightWalkTimer is null)
        {
            return;
        }

        var useHornet = IsSilksongSelected();
        var expectedInterval = useHornet ? HornetWalkFrameInterval : KnightWalkFrameInterval;
        if (knightWalkTimer.Interval != expectedInterval)
        {
            knightWalkTimer.Interval = expectedInterval;
        }

        if (useHornet != knightWalkUsesHornet)
        {
            knightWalkUsesHornet = useHornet;
            ResetLoadingWalkFrames();
        }

        if (ShouldAnimateKnight())
        {
            if (!knightWalkTimer.IsEnabled)
            {
                knightWalkTimer.Start();
            }
            return;
        }

        if (knightWalkTimer.IsEnabled)
        {
            knightWalkTimer.Stop();
        }
        ResetLoadingWalkFrames();
    }

    private void ResetLoadingWalkFrames()
    {
        knightWalkFrame = 0;
        foreach (var strip in loadingWalkStrips)
        {
            strip.KnightTransform.X = 0;
            if (strip.HornetTransform is not null) strip.HornetTransform.X = 0;
        }
    }

    private IntPtr OnSystemSettingsMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const uint wmSettingChange = 0x001A;
        if (message == wmSettingChange)
        {
            cachedClientAreaAnimationsEnabled = null;
            if (owner.Classes.Contains(FullMotionWindowClass) != IsFullMotionEnabled()
                || owner.Classes.Contains(ReducedMotionWindowClass) != IsReducedMotionEnabled()
                || owner.Classes.Contains(OffMotionWindowClass) != !IsMotionEnabled())
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (!isShutdown) UpdateMotionPreference();
                });
            }
        }
        return IntPtr.Zero;
    }

    private bool AreClientAreaAnimationsEnabled()
    {
        if (clientAreaAnimationsEnabled is not null)
        {
            return clientAreaAnimationsEnabled();
        }

        if (cachedClientAreaAnimationsEnabled is { } cached)
        {
            return cached;
        }

        var enabledValue = !OperatingSystem.IsWindows()
            || !SystemParametersInfo(
                SpiGetClientAreaAnimation,
                0,
                out var enabled,
                0)
            || enabled != 0;
        cachedClientAreaAnimationsEnabled = enabledValue;
        return enabledValue;
    }

    private static readonly TimeSpan PageEntranceDuration = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan DialogEntranceDuration = TimeSpan.FromMilliseconds(440);
    private static readonly TimeSpan DialogExitDuration = TimeSpan.FromMilliseconds(140);
    private static readonly TimeSpan GraphEntranceDuration = TimeSpan.FromMilliseconds(650);
    private static readonly TimeSpan PageOpacityDuration = TimeSpan.FromMilliseconds(220);
    private static readonly TimeSpan PageFadeDuration = TimeSpan.FromMilliseconds(220);
    private static readonly TimeSpan IndicatorSlideDuration = TimeSpan.FromMilliseconds(340);
    private static readonly TimeSpan TransientEntranceDuration = TimeSpan.FromMilliseconds(280);
    private static readonly TimeSpan ReducedEntranceDuration = TimeSpan.FromMilliseconds(120);
    private static readonly TimeSpan MicroOpacityDuration = TimeSpan.FromMilliseconds(120);
    private static readonly TimeSpan MicroPressDuration = TimeSpan.FromMilliseconds(80);
    private static readonly TimeSpan MicroReleaseDuration = TimeSpan.FromMilliseconds(320);
    private const double PageEntranceOffset = 12d;
    private const double TransientEntranceOffset = 8d;
    private const double TransientEntranceStartOpacity = 0.82d;
    // Pages also fade in under full motion so a switch reads as one continuous change
    // instead of new content snapping in under a sliding transform.
    private const double PageEntranceStartOpacity = 0.35d;
    private const double ReducedEntranceStartOpacity = 0.9d;
    private const double MicroPressedScale = 0.96d;

    private sealed record EntranceMotion(
        ITransform? BaseTransform,
        RelativePoint BaseOrigin,
        TranslateTransform Translate,
        ScaleTransform? Scale);

    private sealed class SoftReturnEasing : Easing
    {
        public override double Ease(double progress) => 1 - SoftEntranceOffset(progress) / PageEntranceOffset;
    }

    private sealed record MicroMotion(
        ContentPresenter Presenter,
        ITransform? BaseTransform,
        RelativePoint BaseOrigin,
        ScaleTransform Scale,
        Transitions PressTransitions,
        Transitions ReleaseTransitions);

    private sealed class EntranceFrameState
    {
        public required Control Control { get; init; }
        public required long Generation { get; init; }
        public EntranceMotion? Motion { get; init; }
        public required CancellationTokenSource Cancellation { get; init; }
        public required bool OpacityOnly { get; init; }
        public long StartedTimestamp { get; set; }
        public bool HasStarted { get; set; }
        public required TimeSpan Delay { get; init; }
        public required TimeSpan Duration { get; init; }
    }

    private void SubscribeEntranceAnimations()
    {
        RegisterMotionTargets(animateNewTargets: false);
        UpdateMotionPreference(replayVisiblePages: true);
    }

    private static bool IsOpacityEntranceTarget(Control control) =>
        control is DependencyGraphEdges
        || control.Classes.Contains("cfp-state-motion")
        || control.Classes.Contains("cfp-dialog-motion")
        || control.Classes.Contains("cfp-market-subpage")
        || control.Classes.Contains("cfp-market-cover")
        || control.Classes.Contains("cfp-download-motion");

    private static bool IsPageFadeTarget(Control control) =>
        control.Classes.Contains("cfp-page") || control.Classes.Contains("cfp-subpage");

    private static bool IsReducedOpacityEntranceTarget(Control control) =>
        IsOpacityEntranceTarget(control) || IsPageFadeTarget(control);

    private static double EntranceStartOpacity(Control control) =>
        IsOpacityEntranceTarget(control) ? TransientEntranceStartOpacity
            : IsPageFadeTarget(control) ? PageEntranceStartOpacity
            : 1d;

    private static bool IsProductMotionOpacityTarget(Control control) =>
        control.Classes.Contains("cfp-market-subpage")
        || control.Classes.Contains("cfp-market-cover")
        || control.Classes.Contains("cfp-download-motion");

    private static bool IsEntranceAnimationTarget(Control control) =>
        control is DependencyGraphEdges
        || IsRowEntranceTarget(control)
        || control.Classes.Contains("cfp-state-motion")
        || control.Classes.Contains("cfp-subpage")
        || control.Classes.Contains("cfp-mod-bulk-bar")
        || control.Classes.Contains("cfp-page")
        || control.Classes.Contains("cfp-dialog-motion")
        || control.Classes.Contains("cfp-market-subpage")
        || control.Classes.Contains("cfp-market-cover")
        || control.Classes.Contains("cfp-download-motion");

    private static bool IsDynamicMotionTarget(Control control) =>
        control is DependencyGraphEdges
        || IsRowEntranceTarget(control)
        || control.Classes.Contains("cfp-dialog-motion")
        || control.Classes.Contains("cfp-market-cover")
        || control.Classes.Contains("cfp-download-motion");

    private static bool IsRowEntranceTarget(Control control) =>
        control is ListBoxItem
        || control.Classes.Contains("cfp-motion-item")
        || control.Classes.Contains("cfp-speedrun-activity-row");

    private static bool IsTransformEntranceTarget(Control control) =>
        control is not DependencyGraphEdges
        && !control.Classes.Contains("cfp-dependency-node")
        && !control.Classes.Contains("cfp-market-cover")
        && !control.Classes.Contains("cfp-download-motion");

    private void ConfigureMicroInteractionTransitions()
    {
        foreach (var control in owner.GetVisualDescendants().OfType<Control>())
        {
            ConfigureControlTransitions(control);
        }
        if (!IsFullMotionEnabled())
        {
            RestoreMicroInteractionTransforms();
        }
    }

    private static readonly CubicEaseOut SharedCubicEaseOut = new();
    private static readonly SoftReturnEasing SharedSoftReturnEasing = new();
    private static readonly DoubleTransition SharedOpacityTransition = new()
    {
        Property = Visual.OpacityProperty, Duration = MicroOpacityDuration, Easing = SharedCubicEaseOut
    };
    private static readonly PremultipliedBrushTransition SharedTemplatedBackgroundTransition = CreateBrushTransition(TemplatedControl.BackgroundProperty);
    private static readonly PremultipliedBrushTransition SharedTemplatedBorderTransition = CreateBrushTransition(TemplatedControl.BorderBrushProperty);
    private static readonly PremultipliedBrushTransition SharedBorderBackgroundTransition = CreateBrushTransition(Border.BackgroundProperty);
    private static readonly PremultipliedBrushTransition SharedBorderBrushTransition = CreateBrushTransition(Border.BorderBrushProperty);
    private static readonly PremultipliedBrushTransition SharedPanelBackgroundTransition = CreateBrushTransition(Panel.BackgroundProperty);

    private static PremultipliedBrushTransition CreateBrushTransition(AvaloniaProperty<IBrush?> property) => new()
    {
        Property = property,
        Duration = TimeSpan.FromMilliseconds(160),
        Easing = SharedCubicEaseOut
    };

    /// <summary>
    /// Interpolates solid brushes in premultiplied alpha so transitions to or from
    /// <see cref="Brushes.Transparent"/> (#00FFFFFF) never flash white or grey.
    /// </summary>
    internal sealed class PremultipliedBrushTransition : InterpolatingTransitionBase<IBrush?>
    {
        protected override IBrush? Interpolate(double progress, IBrush? from, IBrush? to)
        {
            if (!TryExtractPremultiplied(from, out var a0, out var pr0, out var pg0, out var pb0)
                || !TryExtractPremultiplied(to, out var a1, out var pr1, out var pg1, out var pb1))
            {
                return progress >= 0.5d ? to : from;
            }

            var a = Math.Clamp(a0 + ((a1 - a0) * progress), 0d, 1d);
            if (a <= 1e-4d)
            {
                return Brushes.Transparent;
            }

            var invA = 1d / a;
            var r = (byte)Math.Clamp(Math.Round((pr0 + ((pr1 - pr0) * progress)) * invA), 0, 255);
            var g = (byte)Math.Clamp(Math.Round((pg0 + ((pg1 - pg0) * progress)) * invA), 0, 255);
            var b = (byte)Math.Clamp(Math.Round((pb0 + ((pb1 - pb0) * progress)) * invA), 0, 255);
            return new Avalonia.Media.Immutable.ImmutableSolidColorBrush(Color.FromRgb(r, g, b), a, null);
        }

        private static bool TryExtractPremultiplied(
            IBrush? brush,
            out double a,
            out double pr,
            out double pg,
            out double pb)
        {
            if (brush is null)
            {
                a = pr = pg = pb = 0d;
                return true;
            }

            if (brush is ISolidColorBrush solid && solid.Transform is null)
            {
                a = (solid.Color.A / 255d) * Math.Clamp(solid.Opacity, 0d, 1d);
                pr = solid.Color.R * a;
                pg = solid.Color.G * a;
                pb = solid.Color.B * a;
                return true;
            }

            a = pr = pg = pb = 0d;
            return false;
        }
    }
    private static readonly ThicknessTransition SharedGraphMarginTransition = new()
    {
        Property = Control.MarginProperty, Duration = TimeSpan.FromMilliseconds(280), Easing = SharedCubicEaseOut
    };
    private static readonly DoubleTransition SharedPressScaleXTransition = new()
    {
        Property = ScaleTransform.ScaleXProperty, Duration = MicroPressDuration, Easing = SharedCubicEaseOut
    };
    private static readonly DoubleTransition SharedPressScaleYTransition = new()
    {
        Property = ScaleTransform.ScaleYProperty, Duration = MicroPressDuration, Easing = SharedCubicEaseOut
    };
    private static readonly DoubleTransition SharedReleaseScaleXTransition = new()
    {
        Property = ScaleTransform.ScaleXProperty, Duration = MicroReleaseDuration, Easing = SharedSoftReturnEasing
    };
    private static readonly DoubleTransition SharedReleaseScaleYTransition = new()
    {
        Property = ScaleTransform.ScaleYProperty, Duration = MicroReleaseDuration, Easing = SharedSoftReturnEasing
    };

    private static bool IsTransitionTarget(Control control) =>
        control is Button or ListBoxItem or TextBox or ComboBox
        || control.Classes.Contains("cfp-instance-action-frame")
        || control.Classes.Contains("cfp-installed-mod-actions")
        || control.Classes.Contains("cfp-installed-mod-accent")
        || control.Classes.Contains("cfp-graph-selection-viewport")
        || control.Classes.Contains("cfp-instance-surface")
        || control.Classes.Contains("cfp-directory-surface")
        || control.Classes.Contains("cfp-installed-mod-row")
        || IsRowEntranceTarget(control);

    private bool BelongsToOwner(Control control)
    {
        var topLevel = TopLevel.GetTopLevel(control);
        if (topLevel == owner)
        {
            return true;
        }

        return topLevel is PopupRoot popupRoot
            && popupRoot.Parent is Popup { PlacementTarget: Visual target }
            && TopLevel.GetTopLevel(target) == owner;
    }

    private void ConfigureControlTransitions(Control control)
    {
        if (isShutdown || !IsTransitionTarget(control)) return;

        if (!IsMotionEnabled() || control.Classes.Contains("cfp-graph-selection-viewport") && !IsFullMotionEnabled())
        {
            RestoreControlTransitions(control);
            return;
        }
        if (!motionBaseTransitions.ContainsKey(control))
        {
            motionBaseTransitions.Add(control, control.Transitions);
            control.DetachedFromVisualTree += OnFeedbackTargetDetached;
            if (control is Button button) button.TemplateApplied += OnButtonTemplateApplied;
            if (control is TextBox textBox) textBox.TemplateApplied += OnTextBoxTemplateApplied;
            var transitions = new Transitions();
            if (control.Transitions is { } existing)
                foreach (var transition in existing) transitions.Add(transition);
            transitions.Add(SharedOpacityTransition);
            switch (control)
            {
                case TemplatedControl:
                    transitions.Add(SharedTemplatedBackgroundTransition);
                    transitions.Add(SharedTemplatedBorderTransition);
                    break;
                case Border:
                    transitions.Add(SharedBorderBackgroundTransition);
                    transitions.Add(SharedBorderBrushTransition);
                    break;
                case Panel:
                    transitions.Add(SharedPanelBackgroundTransition);
                    break;
            }
            if (control.Classes.Contains("cfp-graph-selection-viewport"))
                transitions.Add(SharedGraphMarginTransition);
            control.Transitions = transitions;
        }
        if (control is TextBox targetTextBox) AttachTextBoxBorderTransitions(targetTextBox);
        if (control is Button target) ConfigureMicroInteractionTransform(target);
    }

    private void RestoreControlTransitions(Control control)
    {
        if (motionBaseTransitions.Remove(control, out var original)) control.Transitions = original;
        control.DetachedFromVisualTree -= OnFeedbackTargetDetached;
        if (control is Button button)
        {
            button.TemplateApplied -= OnButtonTemplateApplied;
            RestoreMicroInteractionTransform(button);
        }
        if (control is TextBox textBox)
        {
            textBox.TemplateApplied -= OnTextBoxTemplateApplied;
            RestoreTextBoxBorderTransitions(textBox);
        }
    }

    private void OnTextBoxTemplateApplied(object? sender, TemplateAppliedEventArgs args)
    {
        if (sender is TextBox textBox) AttachTextBoxBorderTransitions(textBox);
    }

    private void AttachTextBoxBorderTransitions(TextBox textBox)
    {
        var border = textBox.GetVisualDescendants().OfType<Border>()
            .FirstOrDefault(candidate => candidate.Name == "PART_ContentPresenterBorder");
        if (border is null)
        {
            return;
        }
        if (textBoxBorderTransitions.TryGetValue(textBox, out var existing))
        {
            if (ReferenceEquals(existing.Border, border))
            {
                return;
            }
            RestoreTextBoxBorderTransitions(textBox);
        }

        textBoxBorderTransitions.Add(textBox, (border, border.Transitions));
        var transitions = new Transitions();
        if (border.Transitions is { } current)
        {
            foreach (var transition in current) transitions.Add(transition);
        }
        transitions.Add(SharedBorderBackgroundTransition);
        transitions.Add(SharedBorderBrushTransition);
        border.Transitions = transitions;
    }

    private void RestoreTextBoxBorderTransitions(TextBox textBox)
    {
        if (textBoxBorderTransitions.Remove(textBox, out var existing))
        {
            existing.Border.Transitions = existing.BaseTransitions;
        }
    }

    private void OnFeedbackTargetDetached(object? sender, VisualTreeAttachmentEventArgs args)
    {
        if (sender is Control control) RestoreControlTransitions(control);
    }

    private void OnButtonTemplateApplied(object? sender, TemplateAppliedEventArgs args)
    {
        if (sender is not Button button) return;
        RestoreMicroInteractionTransform(button);
        ConfigureMicroInteractionTransform(button);
    }

    private void ConfigureMicroInteractionTransform(Button button)
    {
        if (!IsFullMotionEnabled()
            || microInteractionTransforms.ContainsKey(button)
            || button is ToggleButton
            || button.Classes.Contains("cfp-dependency-node")
            || button.Classes.Contains("cfp-window-button")
            || button.RenderTransform is { Value.IsIdentity: false }
            || button.Presenter is not { } presenter
            || presenter.GetVisualParent() is not Panel { Name: "PressFeedbackHitArea" }
            || presenter.RenderTransform is { Value.IsIdentity: false })
        {
            return;
        }
        var scale = new ScaleTransform { ScaleX = 1, ScaleY = 1 };
        var pressTransitions = new Transitions { SharedPressScaleXTransition, SharedPressScaleYTransition };
        var releaseTransitions = new Transitions { SharedReleaseScaleXTransition, SharedReleaseScaleYTransition };
        scale.Transitions = releaseTransitions;
        var motion = new MicroMotion(
            presenter,
            presenter.RenderTransform,
            presenter.RenderTransformOrigin,
            scale,
            pressTransitions,
            releaseTransitions);
        microInteractionTransforms.Add(button, motion);
        // Keep the template's transparent hit area stationary throughout the press.
        presenter.RenderTransform = scale;
        presenter.RenderTransformOrigin = RelativePoint.Center;
        button.PropertyChanged += OnMicroInteractionPropertyChanged;
    }

    private static Transitions CreateScaleTransitions(TimeSpan duration, Easing? easing = null) =>
    [
        new DoubleTransition
        {
            Property = ScaleTransform.ScaleXProperty,
            Duration = duration,
            Easing = easing ?? SharedCubicEaseOut
        },
        new DoubleTransition
        {
            Property = ScaleTransform.ScaleYProperty,
            Duration = duration,
            Easing = easing ?? SharedCubicEaseOut
        }
    ];

    private void OnMicroInteractionPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs args)
    {
        if (sender is Button button && args.Property == Button.IsPressedProperty)
        {
            var pressed = button.IsPressed && button.IsEffectivelyEnabled;
            // Large row buttons should not shrink their text like small icon buttons.
            var scale = button.Bounds.Width > 160 ? 0.99d : MicroPressedScale;
            SetMicroInteractionScale(button, pressed ? scale : 1d, pressed);
        }
    }

    private void SetMicroInteractionScale(Button button, double scale, bool pressed)
    {
        if (IsFullMotionEnabled()
            && microInteractionTransforms.TryGetValue(button, out var motion))
        {
            motion.Scale.Transitions = pressed ? motion.PressTransitions : motion.ReleaseTransitions;
            motion.Scale.ScaleX = scale;
            motion.Scale.ScaleY = scale;
        }
    }

    private void RestoreMicroInteractionTransforms()
    {
        foreach (var button in microInteractionTransforms.Keys.ToArray()) RestoreMicroInteractionTransform(button);
    }

    private void RestoreMicroInteractionTransform(Button button)
    {
        if (microInteractionTransforms.Remove(button, out var motion))
        {
            button.PropertyChanged -= OnMicroInteractionPropertyChanged;
            motion.Presenter.RenderTransform = motion.BaseTransform;
            motion.Presenter.RenderTransformOrigin = motion.BaseOrigin;
        }
    }

    private bool IsFullMotionEnabled() =>
        isFollowSystemMotion() && AreClientAreaAnimationsEnabled();

    private bool IsReducedMotionEnabled() =>
        isReducedMotion() && AreClientAreaAnimationsEnabled();

    private bool IsMotionEnabled() => IsFullMotionEnabled() || IsReducedMotionEnabled();
    internal TimeSpan SaveMenuTransition => IsFullMotionEnabled() ? TimeSpan.FromMilliseconds(150)
        : IsReducedMotionEnabled() ? TimeSpan.FromMilliseconds(70) : TimeSpan.Zero;

    private void CancelEntranceAnimations()
    {
        activeEntranceAnimations.Clear();
        completedEntranceAnimations.Clear();
        // RequestAnimationFrame cannot be withdrawn; keep its slot until that callback runs.
        foreach (var cancellation in entranceAnimationCancellations.Values)
        {
            cancellation.Cancel();
            cancellation.Dispose();
        }
        entranceAnimationCancellations.Clear();
        foreach (var control in entranceAnimationTargets)
        {
            entranceAnimationGenerations[control] = Interlocked.Increment(ref entranceAnimationGeneration);
            RestoreEntranceOpacity(control);
            ResetEntranceVisual(control);
        }
        entranceAnimationTransforms.Clear();
        ClearDialogExitAnimations();
        RestoreMicroInteractionTransforms();
    }

    internal void TrackDialog(CustomDialogControl dialog)
    {
        if (isShutdown || trackedDialogs.ContainsKey(dialog))
        {
            return;
        }

        EventHandler handler = (_, _) => UpdateTrackedDialogBounds(dialog);
        trackedDialogs.Add(dialog, (default, handler));
        dialog.LayoutUpdated += handler;
        UpdateTrackedDialogBounds(dialog);
    }

    private void UpdateTrackedDialogBounds(CustomDialogControl dialog)
    {
        if (!trackedDialogs.TryGetValue(dialog, out var entry)
            || owner.FindControl<OverlayDialogHost>("MainOverlayDialogHost") is not { } host
            || dialog.Bounds.Width <= 0
            || dialog.Bounds.Height <= 0
            || dialog.TranslatePoint(default, host) is not { } origin)
        {
            return;
        }

        // Capture untransformed card bounds relative to the host so exit ghosts align smoothly.
        var size = dialog.Bounds.Size;
        var centered = new Rect((host.Bounds.Width - size.Width) / 2, (host.Bounds.Height - size.Height) / 2, size.Width, size.Height);
        var bounds = entranceAnimationTransforms.ContainsKey(dialog) ? centered : new Rect(origin, size);
        trackedDialogs[dialog] = (bounds, entry.LayoutHandler);
    }

    internal void AnimateDialogExit(CustomDialogControl dialog)
    {
        Rect bounds = default;
        if (trackedDialogs.Remove(dialog, out var entry))
        {
            dialog.LayoutUpdated -= entry.LayoutHandler;
            bounds = entry.Bounds;
        }

        if (isShutdown
            || !IsMotionEnabled()
            || !owner.IsVisible
            || owner.FindControl<Canvas>("DialogExitLayer") is not { } exitLayer
            || owner.FindControl<OverlayDialogHost>("MainOverlayDialogHost") is not { } host)
        {
            return;
        }

        if ((bounds.Width < 1 || bounds.Height < 1) && dialog.Bounds.Width >= 1 && dialog.Bounds.Height >= 1)
        {
            bounds = new Rect(
                Math.Max(0, (host.Bounds.Width - dialog.Bounds.Width) / 2),
                Math.Max(0, (host.Bounds.Height - dialog.Bounds.Height) / 2),
                dialog.Bounds.Width,
                dialog.Bounds.Height);
        }
        if (bounds.Width < 1 || bounds.Height < 1)
        {
            return;
        }

        var scaling = Math.Clamp(TopLevel.GetTopLevel(owner)?.RenderScaling ?? 1d, 1d, 3d);
        var pixelSize = new PixelSize(
            Math.Clamp((int)Math.Ceiling(bounds.Width * scaling), 1, 4096),
            Math.Clamp((int)Math.Ceiling(bounds.Height * scaling), 1, 4096));
        RenderTargetBitmap? bitmap = null;
        try
        {
            bitmap = new RenderTargetBitmap(pixelSize, new Vector(96 * scaling, 96 * scaling));
            bitmap.Render(dialog);
        }
        catch
        {
            bitmap?.Dispose();
            return;
        }

        TranslateTransform? translate = null;
        ScaleTransform? scale = null;
        var ghost = new Image
        {
            Source = bitmap,
            Width = bounds.Width,
            Height = bounds.Height,
            IsHitTestVisible = false,
            Opacity = 1
        };
        if (IsFullMotionEnabled())
        {
            translate = new TranslateTransform();
            scale = new ScaleTransform(1, 1);
            ghost.RenderTransformOrigin = RelativePoint.Center;
            ghost.RenderTransform = new TransformGroup { Children = { translate, scale } };
        }
        Canvas.SetLeft(ghost, bounds.X);
        Canvas.SetTop(ghost, bounds.Y);
        exitLayer.Children.Add(ghost);
        activeDialogExits.Add(new DialogExitState
        {
            Ghost = ghost,
            Bitmap = bitmap,
            Translate = translate,
            Scale = scale
        });
        EnsureDialogExitTimer();
    }

    private void EnsureDialogExitTimer()
    {
        if (dialogExitFrameScheduled || activeDialogExits.Count == 0)
        {
            return;
        }

        dialogExitFrameScheduled = true;
        owner.RequestAnimationFrame(OnDialogExitFrame);
    }

    private void OnDialogExitFrame(TimeSpan _)
    {
        dialogExitFrameScheduled = false;
        if (isShutdown || !IsMotionEnabled() || owner.FindControl<Canvas>("DialogExitLayer") is not { } exitLayer)
        {
            ClearDialogExitAnimations();
            return;
        }

        var timestamp = Stopwatch.GetTimestamp();
        for (var i = activeDialogExits.Count - 1; i >= 0; i--)
        {
            var exit = activeDialogExits[i];
            if (!exit.HasStarted)
            {
                exit.StartedTimestamp = timestamp;
                exit.HasStarted = true;
            }

            var elapsed = Stopwatch.GetElapsedTime(exit.StartedTimestamp, timestamp);
            var progress = Math.Clamp(elapsed.TotalMilliseconds / DialogExitDuration.TotalMilliseconds, 0d, 1d);
            var eased = SharedCubicEaseOut.Ease(progress);
            exit.Ghost.Opacity = 1d - eased;
            if (exit.Translate is not null) exit.Translate.Y = 6d * eased;
            if (exit.Scale is not null) exit.Scale.ScaleX = exit.Scale.ScaleY = 1d - 0.015d * eased;

            if (progress >= 1d)
            {
                exitLayer.Children.Remove(exit.Ghost);
                exit.Bitmap.Dispose();
                activeDialogExits.RemoveAt(i);
            }
        }

        if (activeDialogExits.Count > 0)
        {
            EnsureDialogExitTimer();
        }
    }

    private void ClearDialogExitAnimations()
    {
        var exitLayer = owner.FindControl<Canvas>("DialogExitLayer");
        foreach (var exit in activeDialogExits)
        {
            exitLayer?.Children.Remove(exit.Ghost);
            exit.Bitmap.Dispose();
        }
        activeDialogExits.Clear();
    }

    private void AttachDownloadMotionSource(Control control)
    {
        if (downloadMotionSources.Remove(control, out var previous))
        {
            previous.Source.PropertyChanged -= previous.Handler;
        }

        var stage = DownloadStageText(control);
        if (control.DataContext is not INotifyPropertyChanged source)
        {
            downloadMotionStageTexts.Remove(control);
            return;
        }

        downloadMotionStageTexts[control] = stage;
        PropertyChangedEventHandler handler = (_, args) =>
        {
            if (args.PropertyName != nameof(DownloadQueueGroupItemViewModel.StageText))
            {
                return;
            }

            if (Dispatcher.UIThread.CheckAccess())
            {
                UpdateDownloadMotionStage(control, source);
            }
            else
            {
                Dispatcher.UIThread.Post(
                    () => UpdateDownloadMotionStage(control, source),
                    DispatcherPriority.Render);
            }
        };
        source.PropertyChanged += handler;
        downloadMotionSources[control] = (source, handler);
    }

    private void UpdateDownloadMotionStage(Control control, INotifyPropertyChanged source)
    {
        if (!entranceAnimationTargets.Contains(control)
            || !downloadMotionSources.TryGetValue(control, out var current)
            || !ReferenceEquals(current.Source, source))
        {
            return;
        }

        var next = DownloadStageText(control);
        if (string.Equals(downloadMotionStageTexts.GetValueOrDefault(control), next, StringComparison.Ordinal))
        {
            return;
        }

        downloadMotionStageTexts[control] = next;
        if (control.IsEffectivelyVisible)
        {
            QueueEntranceAnimation(control);
        }
    }

    private static string? DownloadStageText(Control control) => control.DataContext switch
    {
        DownloadQueueGroupItemViewModel group => group.StageText,
        DownloadQueueItemViewModel item => item.StageText,
        _ => null
    };

    private void UnregisterMotionTarget(Control control)
    {
        if (!entranceAnimationTargets.Remove(control))
        {
            return;
        }

        control.PropertyChanged -= OnEntranceTargetPropertyChanged;
        control.DetachedFromVisualTree -= OnDynamicMotionTargetDetached;
        if (control is DependencyGraphEdges edges)
        {
            edges.AttachedToVisualTree -= OnGraphEdgesAttached;
            if (graphVisibilityObservers.Remove(edges, out var observer))
                foreach (var ancestor in observer.Ancestors) ancestor.PropertyChanged -= observer.Handler;
        }
        StopEntranceAnimation(control);
        ResetEntranceVisual(control);
        RestoreEntranceOpacity(control);
        entranceAnimationGenerations.Remove(control);
        completedEntranceAnimations.RemoveAll(animation => ReferenceEquals(animation.Control, control));
        if (downloadMotionSources.Remove(control, out var source))
        {
            source.Source.PropertyChanged -= source.Handler;
        }
        downloadMotionStageTexts.Remove(control);
    }

    private void OnDynamicMotionTargetDetached(object? sender, VisualTreeAttachmentEventArgs eventArgs)
    {
        if (sender is not Control control)
        {
            return;
        }

        UnregisterMotionTarget(control);
        var coordinator = new WeakReference<MotionCoordinator>(this);
        EventHandler<VisualTreeAttachmentEventArgs> reattachHandler = null!;
        reattachHandler = (attachedSender, _) =>
        {
            if (attachedSender is Control attached)
            {
                attached.AttachedToVisualTree -= reattachHandler;
                if (coordinator.TryGetTarget(out var activeCoordinator) && !activeCoordinator.isShutdown)
                {
                    activeCoordinator.RegisterMotionTarget(attached, animate: !IsRowEntranceTarget(attached));
                }
            }
        };
        control.AttachedToVisualTree += reattachHandler;
    }

    private void OnGraphEdgesAttached(object? sender, VisualTreeAttachmentEventArgs args)
    {
        if (sender is DependencyGraphEdges edges) ObserveGraphVisibility(edges);
    }

    private void ObserveGraphVisibility(DependencyGraphEdges edges)
    {
        if (graphVisibilityObservers.ContainsKey(edges) || TopLevel.GetTopLevel(edges) is null) return;
        var ancestors = edges.GetVisualAncestors().ToArray();
        EventHandler<AvaloniaPropertyChangedEventArgs> handler = (_, args) =>
        {
            if (args.Property != Visual.IsVisibleProperty) return;
            if (edges.IsEffectivelyVisible) QueueEntranceAnimation(edges);
            else
            {
                StopEntranceAnimation(edges);
                ResetEntranceVisual(edges);
                RestoreEntranceOpacity(edges);
            }
        };
        graphVisibilityObservers.Add(edges, (ancestors, handler));
        foreach (var ancestor in ancestors) ancestor.PropertyChanged += handler;
        if (edges.IsEffectivelyVisible) QueueEntranceAnimation(edges);
    }

    private void OnEntranceTargetPropertyChanged(
        object? sender,
        AvaloniaPropertyChangedEventArgs eventArgs)
    {
        if (sender is not Control control)
        {
            return;
        }

        if ((eventArgs.Property == TextBlock.TextProperty && control.Classes.Contains("cfp-state-motion")
             || eventArgs.Property == DependencyGraphEdges.EdgesProperty)
            && control.IsEffectivelyVisible)
        {
            QueueEntranceAnimation(control);
        }
        else if (eventArgs.Property == StyledElement.DataContextProperty && IsRowEntranceTarget(control))
        {
            // A virtualized row may now represent another item; never carry its old motion over.
            StopEntranceAnimation(control);
            ResetEntranceVisual(control);
        }
        else if (eventArgs.Property == StyledElement.DataContextProperty
            && control.Classes.Contains("cfp-download-motion"))
        {
            AttachDownloadMotionSource(control);
        }
        else if (eventArgs.Property == Image.SourceProperty
            && control.Classes.Contains("cfp-market-cover"))
        {
            if (control is Image { Source: not null } && control.IsEffectivelyVisible)
            {
                QueueEntranceAnimation(control);
            }
            else
            {
                StopEntranceAnimation(control);
                ResetEntranceVisual(control);
                RestoreEntranceOpacity(control);
            }
        }
        else if (eventArgs.Property == Visual.IsVisibleProperty)
        {
            if (control.IsVisible && IsEntranceAnimationTarget(control))
            {
                QueueEntranceAnimation(control);
                // Static targets are registered at startup; Loaded handles newly materialized controls.
            }
            else if (!control.IsVisible)
            {
                StopEntranceAnimation(control);
                ResetEntranceVisual(control);
                RestoreEntranceOpacity(control);
                if (entranceAnimationCancellations.Count > 0)
                {
                    foreach (var hidden in entranceAnimationCancellations.Keys.Where(target => !target.IsEffectivelyVisible).ToArray())
                    {
                        StopEntranceAnimation(hidden);
                        ResetEntranceVisual(hidden);
                        RestoreEntranceOpacity(hidden);
                    }
                }
            }
        }
    }

    private void QueueEntranceAnimation(Control control)
    {
        StopEntranceAnimation(control);
        ResetEntranceVisual(control);
        if (isShutdown
            || !IsMotionEnabled()
            || control is not DependencyGraphEdges
                && HasActiveOrPendingEntranceAncestor(control)
            || control is DependencyGraphEdges { Edges: null or { Count: 0 } }
            || control.Classes.Contains("cfp-market-cover") && control is not Image { Source: not null })
        {
            ResetEntranceVisual(control);
            RestoreEntranceOpacity(control);
            return;
        }
        var delay = TimeSpan.Zero;
        if (IsRowEntranceTarget(control))
        {
            if (Stopwatch.GetElapsedTime(rowBatchTimestamp).TotalMilliseconds > 100)
            {
                rowBatchTimestamp = Stopwatch.GetTimestamp();
                rowBatchCount = 0;
            }
            // Keep cached rows visible and cap work for large lists at six entrances per burst.
            if (rowBatchCount >= 6) return;
            delay = TimeSpan.FromMilliseconds(rowBatchCount++ * 24);
        }
        if (entranceAnimationCancellations.Count > 0)
        {
            foreach (var child in entranceAnimationCancellations.Keys
                         .Where(target => target is not DependencyGraphEdges && IsEntranceDescendant(target, control))
                         .ToArray())
            {
                StopEntranceAnimation(child);
                ResetEntranceVisual(child);
                RestoreEntranceOpacity(child);
            }
        }
        var generation = Interlocked.Increment(ref entranceAnimationGeneration);
        entranceAnimationGenerations[control] = generation;
        ResetEntranceVisual(control);
        if (IsReducedMotionEnabled())
        {
            // Prime the visual before the next render; under reduced motion, pages
            // and transient surfaces fade gently without spatial displacement.
            if (!IsRowEntranceTarget(control))
                control.Opacity = IsReducedOpacityEntranceTarget(control) ? ReducedEntranceStartOpacity : 1;
        }
        else
        {
            PrepareEntranceVisual(control);
        }
        var cancellation = new CancellationTokenSource();
        entranceAnimationCancellations[control] = cancellation;
        if (control.IsEffectivelyVisible)
        {
            RegisterEntranceAnimation(control, generation, cancellation, delay);
        }
        else
        {
            _ = RunEntranceAnimationAfterLayoutAsync(control, generation, cancellation);
        }
    }

    private void StopEntranceAnimation(Control control)
    {
        activeEntranceAnimations.Remove(control, out var active);
        active?.Cancellation.Cancel();
        if (entranceAnimationCancellations.Remove(control, out var cancellation))
        {
            cancellation.Cancel();
            cancellation.Dispose();
        }
    }

    private void PrepareEntranceVisual(Control control)
    {
        if (control is DependencyGraphEdges edges) edges.RevealProgress = 0;
        if (!IsTransformEntranceTarget(control))
        {
            if (!IsRowEntranceTarget(control))
                control.Opacity = EntranceStartOpacity(control);
            return;
        }

        var baseTransform = control.RenderTransform;
        var baseOrigin = control.RenderTransformOrigin;
        var motion = new EntranceMotion(
            baseTransform,
            baseOrigin,
            new TranslateTransform { Y = EntranceOffsetFor(control) },
            control.Classes.Contains("cfp-dialog-motion") ? new ScaleTransform(0.975, 0.975) : null);
        entranceAnimationTransforms[control] = motion;
        ApplyEntranceTransform(control, motion);
        if (!IsRowEntranceTarget(control))
            control.Opacity = EntranceStartOpacity(control);
    }

    private static void RestoreEntranceOpacity(Control control)
    {
        // Disabled/dimmed rows own their opacity through styles, not entrance animation.
        if (!IsRowEntranceTarget(control)) control.Opacity = 1;
    }

    private void ResetEntranceVisual(Control control)
    {
        if (control is DependencyGraphEdges edges) edges.RevealProgress = 1;
        if (entranceAnimationTransforms.Remove(control, out var motion))
        {
            control.RenderTransform = motion.BaseTransform;
            control.RenderTransformOrigin = motion.BaseOrigin;
        }
    }

    private static void ApplyEntranceTransform(Control control, EntranceMotion motion)
    {
        var transforms = new TransformGroup();
        if (motion.BaseTransform is Transform transform)
        {
            transforms.Children.Add(transform);
        }
        transforms.Children.Add(motion.Translate);
        if (motion.Scale is not null) transforms.Children.Add(motion.Scale);
        control.RenderTransform = transforms;
        control.RenderTransformOrigin = motion.Scale is null ? motion.BaseOrigin : RelativePoint.Center;
    }

    private async Task RunEntranceAnimationAfterLayoutAsync(
        Control control,
        long generation,
        CancellationTokenSource cancellation)
    {
        var token = cancellation.Token;
        try
        {
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Render);
            token.ThrowIfCancellationRequested();
            if (!control.IsEffectivelyVisible
                || !entranceAnimationGenerations.TryGetValue(control, out var latestGeneration)
                || latestGeneration != generation)
            {
                return;
            }

            RegisterEntranceAnimation(control, generation, cancellation);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (!activeEntranceAnimations.TryGetValue(control, out var active)
                || !ReferenceEquals(active.Cancellation, cancellation))
            {
                if (entranceAnimationCancellations.TryGetValue(control, out var current)
                    && ReferenceEquals(current, cancellation))
                {
                    entranceAnimationCancellations.Remove(control);
                    ResetEntranceVisual(control);
                    RestoreEntranceOpacity(control);
                }
                cancellation.Dispose();
            }
        }
    }

    private bool HasActiveOrPendingEntranceAncestor(Control control)
    {
        if (activeEntranceAnimations.Count == 0 && entranceAnimationCancellations.Count == 0)
        {
            return false;
        }

        foreach (var ancestor in control.GetVisualAncestors().OfType<Control>())
        {
            if (activeEntranceAnimations.ContainsKey(ancestor)
                || entranceAnimationCancellations.ContainsKey(ancestor))
            {
                return true;
            }
        }

        foreach (var ancestor in control.GetLogicalAncestors().OfType<Control>())
        {
            if (activeEntranceAnimations.ContainsKey(ancestor)
                || entranceAnimationCancellations.ContainsKey(ancestor))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsEntranceDescendant(Control target, Control ancestor) =>
        target.GetVisualAncestors().Contains(ancestor)
        || target.GetLogicalAncestors().Contains(ancestor);

    private void RegisterEntranceAnimation(
        Control control,
        long generation,
        CancellationTokenSource cancellation,
        TimeSpan delay = default)
    {
        if (cancellation.IsCancellationRequested
            || !entranceAnimationGenerations.TryGetValue(control, out var latestGeneration)
            || latestGeneration != generation)
        {
            DisposeEntranceCancellation(control, cancellation);
            return;
        }

        if (!IsMotionEnabled()
            || !control.IsEffectivelyVisible
            || control is not DependencyGraphEdges && HasActiveOrPendingEntranceAncestor(control))
        {
            ResetEntranceVisual(control);
            RestoreEntranceOpacity(control);
            DisposeEntranceCancellation(control, cancellation);
            return;
        }

        var opacityOnly = IsReducedMotionEnabled();
        if (opacityOnly && !IsReducedOpacityEntranceTarget(control))
        {
            RestoreEntranceOpacity(control);
            DisposeEntranceCancellation(control, cancellation);
            return;
        }

        EntranceMotion? motion = null;
        if (!opacityOnly
            && IsTransformEntranceTarget(control)
            && !entranceAnimationTransforms.TryGetValue(control, out motion))
        {
            DisposeEntranceCancellation(control, cancellation);
            return;
        }

        activeEntranceAnimations[control] = new EntranceFrameState
        {
            Control = control,
            Generation = generation,
            Motion = motion,
            Cancellation = cancellation,
            OpacityOnly = opacityOnly,
            Delay = delay,
            Duration = opacityOnly ? ReducedEntranceDuration : EntranceDurationFor(control)
        };
        EnsureEntranceAnimationTimer();
    }

    private void DisposeEntranceCancellation(Control control, CancellationTokenSource cancellation)
    {
        if (entranceAnimationCancellations.TryGetValue(control, out var current)
            && ReferenceEquals(current, cancellation))
        {
            entranceAnimationCancellations.Remove(control);
            cancellation.Dispose();
        }
    }

    private void EnsureEntranceAnimationTimer()
    {
        if (entranceAnimationFrameScheduled)
        {
            return;
        }

        entranceAnimationFrameScheduled = true;
        owner.RequestAnimationFrame(OnEntranceAnimationFrame);
    }

    private void OnEntranceAnimationFrame(TimeSpan _)
    {
        entranceAnimationFrameScheduled = false;
        if (isShutdown || !IsMotionEnabled())
        {
            CancelEntranceAnimations();
            return;
        }

        var fluentEasing = SharedCubicEaseOut;
        var timestamp = Stopwatch.GetTimestamp();
        completedEntranceAnimations.Clear();
        foreach (var animation in activeEntranceAnimations.Values)
        {
            if (animation.Cancellation.IsCancellationRequested
                || !animation.Control.IsEffectivelyVisible
                || !entranceAnimationGenerations.TryGetValue(animation.Control, out var latestGeneration)
                || latestGeneration != animation.Generation)
            {
                completedEntranceAnimations.Add(animation);
                continue;
            }

            // Anchor the animation timeline to the first rendered frame instead
            // of the registration instant. When a page switch triggers a slow
            // first layout, the frame callback can arrive hundreds of
            // milliseconds after the page became visible; measuring from the
            // registration would mark the whole entrance as already complete
            // and the page would appear to jump instead of animating.
            if (!animation.HasStarted)
            {
                animation.StartedTimestamp = timestamp;
                animation.HasStarted = true;
            }

            var elapsed = Stopwatch.GetElapsedTime(animation.StartedTimestamp, timestamp) - animation.Delay;
            if (elapsed < TimeSpan.Zero)
            {
                continue;
            }

            var progress = Math.Clamp(
                elapsed.TotalMilliseconds / animation.Duration.TotalMilliseconds,
                0d,
                1d);
            if (!animation.OpacityOnly && animation.Motion is not null)
            {
                animation.Motion.Translate.Y = EntranceOffsetFor(animation.Control)
                    * SoftEntranceOffset(progress) / PageEntranceOffset;
                if (animation.Motion.Scale is { } scale)
                    scale.ScaleX = scale.ScaleY = 1 - 0.025 * SoftEntranceOffset(progress) / PageEntranceOffset;
            }
            if (!animation.OpacityOnly && animation.Control is DependencyGraphEdges edges)
                edges.RevealProgress = progress * progress * (3 - 2 * progress);
            var pageFade = !animation.OpacityOnly
                && !IsOpacityEntranceTarget(animation.Control)
                && IsPageFadeTarget(animation.Control);
            if (animation.OpacityOnly || IsOpacityEntranceTarget(animation.Control) || pageFade)
            {
                var opacityDuration = animation.OpacityOnly
                    ? ReducedEntranceDuration
                    : pageFade
                        ? PageFadeDuration
                        : IsProductMotionOpacityTarget(animation.Control)
                            ? animation.Duration
                            : PageOpacityDuration;
                var opacityProgress = Math.Clamp(
                    elapsed.TotalMilliseconds / opacityDuration.TotalMilliseconds,
                    0d,
                    1d);
                var opacityStart = animation.OpacityOnly
                    ? ReducedEntranceStartOpacity
                    : pageFade
                        ? PageEntranceStartOpacity
                        : TransientEntranceStartOpacity;
                animation.Control.Opacity = opacityStart
                    + ((1d - opacityStart) * fluentEasing.Ease(opacityProgress));
            }

            if (progress >= 1d)
            {
                completedEntranceAnimations.Add(animation);
            }
        }

        foreach (var animation in completedEntranceAnimations)
        {
            CompleteEntranceAnimation(animation);
        }
        completedEntranceAnimations.Clear();

        if (activeEntranceAnimations.Count == 0)
        {
            return;
        }

        EnsureEntranceAnimationTimer();
    }

    internal static double SoftEntranceOffset(double progress)
    {
        var value = Math.Clamp(progress, 0d, 1d);
        // 12 -> -1 -> 0, with a stationary join and exact final layout position.
        if (value <= 0.76)
        {
            var travel = value / 0.76;
            return 12 - 13 * (travel + travel * travel - travel * travel * travel);
        }
        var settle = (value - 0.76) / 0.24;
        return -1 + settle * settle * (3 - 2 * settle);
    }

    private static bool IsPageEntranceTarget(Control control) =>
        control.Classes.Contains("cfp-page") || control.Classes.Contains("cfp-subpage")
        || control.Classes.Contains("cfp-market-subpage");

    private static TimeSpan EntranceDurationFor(Control control) =>
        control is DependencyGraphEdges ? GraphEntranceDuration
            : IsPageEntranceTarget(control) ? PageEntranceDuration
            : control.Classes.Contains("cfp-dialog-motion") ? DialogEntranceDuration : TransientEntranceDuration;

    private static double EntranceOffsetFor(Control control) =>
        IsRowEntranceTarget(control) ? 4d : IsPageEntranceTarget(control) ? PageEntranceOffset : TransientEntranceOffset;

    private void CompleteEntranceAnimation(EntranceFrameState animation)
    {
        if (!activeEntranceAnimations.Remove(animation.Control, out var current)
            || !ReferenceEquals(current, animation))
        {
            return;
        }

        ResetEntranceVisual(animation.Control);
        if (animation.Control.IsEffectivelyVisible
            && entranceAnimationGenerations.TryGetValue(animation.Control, out var latestGeneration)
            && latestGeneration == animation.Generation)
        {
            RestoreEntranceOpacity(animation.Control);
        }
        DisposeEntranceCancellation(animation.Control, animation.Cancellation);
    }

    private const uint SpiGetClientAreaAnimation = 0x1042;

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfo(
        uint uiAction,
        uint uiParam,
        out int pvParam,
        uint fWinIni);
}
