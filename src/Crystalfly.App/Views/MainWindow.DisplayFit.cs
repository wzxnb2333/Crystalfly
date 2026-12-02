using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace Crystalfly.App.Views;

public partial class MainWindow
{
    private readonly Size minimumWorkspaceSize;
    private Screens? observedScreens;
    private bool displayFitQueued;
    private (PixelRect WorkArea, double Scaling, Size FrameInsets, WindowState State)? lastDisplayFit;

    private void StartDisplayFit()
    {
        if (TryGetPlatformHandle()?.HandleDescriptor != "HWND") return;

        observedScreens = Screens;
        observedScreens.Changed += QueueDisplayFit;
        PositionChanged += QueueDisplayFit;
        ScalingChanged += QueueDisplayFit;
        PropertyChanged += OnDisplayWindowStateChanged;
        UpdateDisplayFit();
    }

    private void StopDisplayFit()
    {
        if (observedScreens is null) return;

        observedScreens.Changed -= QueueDisplayFit;
        observedScreens = null;
        PositionChanged -= QueueDisplayFit;
        ScalingChanged -= QueueDisplayFit;
        PropertyChanged -= OnDisplayWindowStateChanged;
    }

    private void OnDisplayWindowStateChanged(object? sender, AvaloniaPropertyChangedEventArgs args)
    {
        if (args.Property != WindowStateProperty) return;

        lastDisplayFit = null;
        QueueDisplayFit(sender, EventArgs.Empty);
    }

    private void QueueDisplayFit(object? sender, EventArgs args)
    {
        if (displayFitQueued) return;

        displayFitQueued = true;
        // Let Win32 apply the DPI change and its suggested bounds first.
        Dispatcher.UIThread.Post(UpdateDisplayFit, DispatcherPriority.Loaded);
    }

    private void UpdateDisplayFit()
    {
        displayFitQueued = false;
        if (observedScreens is not { } screens || !IsVisible || WindowState == WindowState.Minimized) return;

        var screen = screens.ScreenFromWindow(this) ?? screens.Primary;
        if (screen is null) return;

        var frame = FrameSize ?? ClientSize;
        var frameInsets = new Size(Math.Max(0, frame.Width - ClientSize.Width), Math.Max(0, frame.Height - ClientSize.Height));
        var state = (WorkArea: screen.WorkingArea, Scaling: DesktopScaling, FrameInsets: frameInsets, State: WindowState);
        if (lastDisplayFit == state) return;

        lastDisplayFit = state;
        FitToDisplay(state.WorkArea, state.Scaling, state.FrameInsets);
    }

    internal void FitToDisplay(PixelRect workArea, double desktopScaling, Size frameInsets)
    {
        var availableWidth = Math.Floor(workArea.Width / desktopScaling - frameInsets.Width);
        var availableHeight = Math.Floor(workArea.Height / desktopScaling - frameInsets.Height);
        if (availableWidth <= 0 || availableHeight <= 0) return;

        var scale = Math.Min(1, Math.Min(availableWidth / minimumWorkspaceSize.Width, availableHeight / minimumWorkspaceSize.Height));
        DisplayFit.LayoutTransform = scale == 1 ? null : new ScaleTransform(scale, scale);
        var minimumWidth = Math.Min(availableWidth, Math.Ceiling(minimumWorkspaceSize.Width * scale));
        var minimumHeight = Math.Min(availableHeight, Math.Ceiling(minimumWorkspaceSize.Height * scale));
        SetCurrentValue(MinWidthProperty, minimumWidth);
        SetCurrentValue(MinHeightProperty, minimumHeight);

        if (WindowState != WindowState.Normal) return;

        var targetWidth = Math.Clamp(ClientSize.Width, minimumWidth, availableWidth);
        var targetHeight = Math.Clamp(ClientSize.Height, minimumHeight, availableHeight);
        var needsRoom = targetWidth < ClientSize.Width || targetHeight < ClientSize.Height;
        if (targetWidth != ClientSize.Width) SetCurrentValue(WidthProperty, targetWidth);
        if (targetHeight != ClientSize.Height) SetCurrentValue(HeightProperty, targetHeight);
        if (!needsRoom) return;

        var frameWidth = (int)Math.Ceiling((targetWidth + frameInsets.Width) * desktopScaling);
        var frameHeight = (int)Math.Ceiling((targetHeight + frameInsets.Height) * desktopScaling);
        Position = new PixelPoint(
            Math.Clamp(Position.X, workArea.X, Math.Max(workArea.X, workArea.Right - frameWidth)),
            Math.Clamp(Position.Y, workArea.Y, Math.Max(workArea.Y, workArea.Bottom - frameHeight)));
    }
}
