using System.ComponentModel;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Notifications;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Crystalfly.App.Services;
using Crystalfly.App.ViewModels.DependencyGraph;
using Crystalfly.App.ViewModels;
using Crystalfly.App.ViewModels.Dialogs;
using Crystalfly.App.Views.Dialogs;
using Crystalfly.App.Runtime;
using Crystalfly.Core.Configuration;
using Crystalfly.Core.Models;
using Crystalfly.Core.Mods;
using Crystalfly.Core.Runtime;
using Irihi.Avalonia.Shared.Contracts;
using Ursa.Controls;

namespace Crystalfly.App.Views;

public partial class MainWindow : Window
{
    internal const string OverlayHostId = "Crystalfly.Main";

    private bool closeAfterDispose;
    private bool closeForApplicationUpdate;
    private bool closeRequested;
    private bool toastManagerClosing;
    private bool toastManagerUninstalled;
    private readonly MotionCoordinator motionCoordinator;
    internal TimeSpan SaveMenuTransition => motionCoordinator.SaveMenuTransition;
    private Task? disposeBeforeCloseTask;
    private Task<bool>? marketInstallDialogTask;
    private Task<LaunchIssuesDialogResult?>? launchIssuesDialogTask;
    private int marketInstallDialogOpening;
    private readonly WindowToastManager toastManager;
    private readonly SemaphoreSlim externalCommandGate = new(1, 1);
    private Action<string>? toastRequestedHandler;
    private Action? graphModRemovalRequestedHandler;
    private Action? gameDirectoryDiscoveryRequestedHandler;
    private Action? onboardingRequestedHandler;
    private Func<GameDirectoryCandidateItemViewModel, Task>? steamDirectoryRiskRequestedHandler;
    private Task discoveryFlow = Task.CompletedTask;
    private Task onboardingFlow = Task.CompletedTask;
    private int directoryDialogGeneration;
    private MainViewModel? toastViewModel;
    private bool externalCommandReady;
    private Point? speedrunSwipeStart;

    internal bool IsExternalCommandReady => externalCommandReady;

    // Test hook: headless runners report client-area animations as disabled.
    internal static Func<bool>? ClientAreaAnimationsOverride { get; set; }

    private readonly Func<string, Task<string?>> pickGameDirectory;

    public MainWindow() : this(null) { }

    internal MainWindow(Func<string, Task<string?>>? directoryPicker)
    {
        pickGameDirectory = directoryPicker ?? PickGameDirectoryAsync;
        InitializeComponent();
        minimumWorkspaceSize = new Size(MinWidth, MinHeight);
        WorkspaceLayout.SizeChanged += (_, args) =>
        {
            UpdateLaunchLayout(args.NewSize.Width);
            SpeedrunWorkspace.Margin = args.NewSize.Height < 700 ? new Thickness(0, 0, 0, 64) : default;
        };
        InstalledModGraphView.FloatingInspector = InstalledModGraphInspector;
        InstalledModGraphHost.SizeChanged += (_, args) =>
            UpdateGraphInspectorBounds(InstalledModGraphInspector, InstalledModGraphInspectorScroll, args.NewSize.Height);
        foreach (var card in new[] { LaunchOnboardingCard, LaunchInstanceCard, CommunityRail })
        {
            card.PropertyChanged += (_, args) =>
            {
                if (args.Property == IsVisibleProperty) UpdateLaunchLayout(WorkspaceLayout.Bounds.Width);
            };
        }
        UpdateLaunchLayout(WorkspaceLayout.Bounds.Width);
        AddHandler(KeyDownEvent, OnGameSwitchKeyDown, RoutingStrategies.Tunnel);
        AddHandler(TextInputEvent, (_, e) =>
        {
            if (DataContext is MainViewModel { IsSwitchingGame: true }) e.Handled = true;
        }, RoutingStrategies.Tunnel);
        // 行的内容容器(ContentPresenter)会在行悬停/选中时拦截空白区域的指针按下,
        // 且 ListBoxItem 会在冒泡阶段标记事件已处理;因此选择逻辑必须在隧道阶段、
        // 以 ListBox 为根注册,才能覆盖行内任意非交互区域。
        InstalledModsList.AddHandler(
            InputElement.PointerPressedEvent,
            OnInstalledModPointerPressed,
            RoutingStrategies.Tunnel,
            handledEventsToo: true);
        HollowKnightCatalogList.AddHandler(InputElement.PointerPressedEvent,
            OnMarketModPointerPressed, RoutingStrategies.Tunnel);
        MainOverlayDialogHost.Children.CollectionChanged += OnOverlayHostChildrenChanged;
        toastManager = new WindowToastManager(this) { MaxItems = 3, Margin = new Thickness(0, 64, 0, 0) };
        motionCoordinator = new MotionCoordinator(
            this,
            () => DataContext is MainViewModel { EffectiveMotionPreference: UiMotionPreference.FollowSystem },
            () => DataContext is MainViewModel { EffectiveMotionPreference: UiMotionPreference.Reduced },
            ClientAreaAnimationsOverride);
        motionCoordinator.ObserveSpeedrunTabIndicator(SpeedrunTabIndicator);
        TopNavigationButtons.SizeChanged += (_, _) => Dispatcher.UIThread.Post(
            () => motionCoordinator.UpdateTopNavigationIndicator(animate: false), DispatcherPriority.Render);
        DataContextChanged += OnDataContextChanged;
        OnDataContextChanged(this, EventArgs.Empty);
        Opened += OnOpened;
        Closed += OnClosed;
    }

    private void OnWindowMinimizeClick(object? sender, RoutedEventArgs e) =>
        WindowState = WindowState.Minimized;

    private void UpdateLaunchLayout(double workspaceWidth)
    {
        var hasLaunchCards = LaunchOnboardingCard.IsVisible || LaunchInstanceCard.IsVisible;
        var showSideRail = workspaceWidth >= 1180 && hasLaunchCards && CommunityRail.IsVisible;
        LaunchWorkspaceGrid.ColumnDefinitions[1].Width = new GridLength(showSideRail ? 272 : 0);
        LaunchWorkspaceGrid.ColumnSpacing = showSideRail ? 12 : 0;
        Grid.SetColumn(CommunityRail, showSideRail ? 1 : 0);
        Grid.SetRow(CommunityRail, hasLaunchCards && !showSideRail ? 2 : 1);

        KnownCommunityGroups.ColumnDefinitions[1].Width = showSideRail ? new GridLength(0) : GridLength.Star;
        KnownCommunityGroups.ColumnSpacing = showSideRail ? 0 : 12;
        KnownCommunityGroups.RowSpacing = showSideRail ? 12 : 0;
        Grid.SetColumn(SilksongCommunityGroup, showSideRail ? 0 : 1);
        Grid.SetRow(SilksongCommunityGroup, showSideRail ? 1 : 0);
    }

    private void OnWindowMaximizeClick(object? sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;

    private void OnWindowCloseClick(object? sender, RoutedEventArgs e) => Close();


    private async void OnOpened(object? sender, EventArgs eventArgs)
    {
        Opened -= OnOpened;
        StartDisplayFit();
        motionCoordinator.Start();
        ApplyWin11RoundedCorners();
        if (DataContext is MainViewModel viewModel)
        {
            viewModel.GuardCodePrompt = PromptForSteamGuardCodeAsync;
            viewModel.DeviceConfirmationPrompt = PromptForSteamDeviceConfirmationAsync;
            viewModel.ExternalContentConfirmPrompt = (title, message, confirmText) =>
                ShowConfirmationAsync(title, message, string.Empty, viewModel, confirmText: confirmText);
            viewModel.CatalogMatchPrompt = ShowModCatalogMatchDialogAsync;
            var initialized = false;
            try
            {
                await viewModel.InitializeAsync();
                initialized = true;
                Dispatcher.UIThread.Post(
                    () => motionCoordinator.AnimateSpeedrunTabIndicator(SpeedrunTabIndicator, animate: false),
                    DispatcherPriority.Render);
            }
            catch (Exception exception)
            {
                viewModel.ReportError(exception, Crystalfly.Core.Diagnostics.ErrorOperation.Startup);
                viewModel.ErrorMessage = viewModel.Loc.ErrorMessageFor(exception);
            }
            finally
            {
                ResumeExternalCommands();
            }
            if (initialized)
            {
                ApplicationUpdateHealthHandshake.SignalFromEnvironment();
                await CheckForApplicationUpdateAsync(viewModel, force: false);
            }
        }
    }

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(
        IntPtr hwnd,
        uint dwAttribute,
        ref int pvAttribute,
        uint cbAttribute);

    private const uint DwmwaWindowCornerPreference = 33;
    private const int DwmwcpRound = 2;

    private void ApplyWin11RoundedCorners()
    {
        var platformHandle = TryGetPlatformHandle();
        var handle = platformHandle?.Handle ?? IntPtr.Zero;
        if (handle == IntPtr.Zero
            || !string.Equals(
                platformHandle?.HandleDescriptor,
                "HWND",
                StringComparison.Ordinal))
        {
            return;
        }

        var preference = DwmwcpRound;
        _ = DwmSetWindowAttribute(
            handle,
            DwmwaWindowCornerPreference,
            ref preference,
            sizeof(int));
    }

    private void OnClosed(object? sender, EventArgs eventArgs)
    {
        directoryDialogGeneration++;
        Closed -= OnClosed;
        StopDisplayFit();
        MainOverlayDialogHost.Children.CollectionChanged -= OnOverlayHostChildrenChanged;
        motionCoordinator.Shutdown();
    }
    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (closeForApplicationUpdate)
        {
            closeForApplicationUpdate = false;
            closeRequested = true;
            SuspendExternalCommands();
            e.Cancel = true;
            base.OnClosing(e);
            CloseOpenDialogs();
            disposeBeforeCloseTask ??= DisposeBeforeCloseAsync();
            return;
        }

        if (!closeAfterDispose && DataContext is MainViewModel { IsBusy: true })
        {
            e.Cancel = true;
            base.OnClosing(e);
            return;
        }

        if (closeAfterDispose)
        {
            closeRequested = true;
            SuspendExternalCommands();
            UninstallToastManagerSynchronously();
            base.OnClosing(e);
            return;
        }

        e.Cancel = true;
        base.OnClosing(e);
        if (closeRequested) return;
        closeRequested = true;
        SuspendExternalCommands();
        if (DataContext is MainViewModel viewModel
            && (viewModel.DownloadCenter.HasUnfinishedDownloads || viewModel.SaveEditor?.IsDirty == true))
        {
            _ = ConfirmCloseAsync(viewModel);
            return;
        }
        CloseOpenDialogs();
        disposeBeforeCloseTask ??= DisposeBeforeCloseAsync();
    }

    internal async Task<bool> StartApplicationUpdateAsync(
        MainViewModel viewModel,
        Func<CancellationToken, Task<bool>> startUpdate,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        ArgumentNullException.ThrowIfNull(startUpdate);

        if (closeRequested) return false;
        closeRequested = true;
        SuspendExternalCommands();
        var started = false;
        try
        {
            if (!await ConfirmPendingWorkAsync(viewModel)) return false;
            started = await startUpdate(cancellationToken);
            if (!started) return false;
            closeForApplicationUpdate = true;
            Close();
            return true;
        }
        finally
        {
            if (!started) ResumeAfterCanceledClose();
        }
    }

    private async Task<bool> ConfirmPendingWorkAsync(MainViewModel viewModel)
    {
        if (viewModel.DownloadCenter.HasUnfinishedDownloads
            && !await ShowConfirmationAsync(
                viewModel.Loc["ConfirmCloseDownloadsTitle"],
                viewModel.Loc["ConfirmCloseDownloadsMessage"],
                string.IsNullOrWhiteSpace(viewModel.DownloadCenter.ActiveDownloadSummary)
                    ? viewModel.Loc["DownloadQueue"]
                    : viewModel.DownloadCenter.ActiveDownloadSummary,
                viewModel,
                isDangerous: true)) return false;
        if (viewModel.SaveEditor is not { IsDirty: true } editor) return true;
        if (editor.SaveCommand.ExecutionTask is { IsCompleted: false } pendingSave) await pendingSave;
        if (!editor.IsDirty) return true;
        var loc = viewModel.Loc;
        var dialog = new ConfirmationDialogViewModel(loc["SaveCloseTitle"], loc["SaveCloseMessage"],
            $"{editor.SourceLabel} · {editor.SelectedSlot}", loc["Save"], loc["Cancel"], editor.CanSave,
            isDangerous: false, alternateText: loc["SaveDiscard"]);
        if (!await OverlayDialog.ShowCustomAsync<ConfirmationDialogView, ConfirmationDialogViewModel, bool>(
            dialog, OverlayHostId, CreateOverlayOptions())) return false;
        if (!ReferenceEquals(viewModel.SaveEditor, editor)) return false;
        if (dialog.ChoseAlternate) return true;
        await editor.SaveCommand.ExecuteAsync(null);
        return !editor.IsDirty;
    }

    private async Task ConfirmCloseAsync(MainViewModel viewModel)
    {
        var confirmed = false;
        try
        {
            confirmed = await ConfirmPendingWorkAsync(viewModel);
            if (!confirmed) return;
            CloseOpenDialogs();
            disposeBeforeCloseTask ??= DisposeBeforeCloseAsync();
        }
        finally
        {
            if (!confirmed) ResumeAfterCanceledClose();
        }
    }

    private void ResumeAfterCanceledClose()
    {
        closeRequested = false;
        ResumeExternalCommands();
    }

    private void CloseOpenDialogs()
    {
        foreach (var dialog in MainOverlayDialogHost.Children.OfType<CustomDialogControl>().ToArray())
        {
            dialog.Close();
        }
    }

    private async void OnGameSwitchKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is MainViewModel { IsSwitchingGame: true })
        {
            e.Handled = true;
            return;
        }
        if (e.Key != Key.Tab || e.KeyModifiers != KeyModifiers.Shift
            || MainOverlayDialogHost.Children.OfType<CustomDialogControl>().Any()
            || DataContext is not MainViewModel { IsManagePage: false } viewModel)
        {
            return;
        }
        e.Handled = true;
        if (viewModel.ToggleGameCommand.CanExecute(null))
        {
            await viewModel.ToggleGameCommand.ExecuteAsync(null);
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape
            && MainOverlayDialogHost.Children.OfType<CustomDialogControl>().LastOrDefault()?.DataContext
                is IDialogContext context)
        {
            e.Handled = true;
            context.Close();
            return;
        }

        base.OnKeyDown(e);
    }

    private async Task DisposeBeforeCloseAsync()
    {
        try
        {
            if (DataContext is MainViewModel viewModel)
            {
                await viewModel.DisposeAsync();
            }
        }
        finally
        {
            try
            {
                await UninstallToastManagerAsync();
            }
            finally
            {
                closeAfterDispose = true;
                Close();
            }
        }
    }

    private void OnDataContextChanged(object? sender, EventArgs eventArgs)
    {
        directoryDialogGeneration++;
        discoveryFlow = onboardingFlow = Task.CompletedTask;
        if (toastViewModel is not null)
        {
            foreach (var overlay in this.GetVisualDescendants().OfType<CustomDialogControl>().Where(control =>
                control.GetVisualDescendants().Any(view => view is GameDirectoryDiscoveryDialogView or SteamDirectoryRiskDialogView or OnboardingDialogView)).ToArray())
                overlay.Close();
            if (toastRequestedHandler is not null)
            {
                toastViewModel.ToastRequested -= toastRequestedHandler;
            }
            toastViewModel.PropertyChanged -= OnToastViewModelPropertyChanged;
            if (graphModRemovalRequestedHandler is not null)
            {
                toastViewModel.GraphModRemovalRequested -= graphModRemovalRequestedHandler;
            }
            if (gameDirectoryDiscoveryRequestedHandler is not null)
            {
                toastViewModel.Instances.GameDirectoryDiscoveryRequested -= gameDirectoryDiscoveryRequestedHandler;
            }
            if (onboardingRequestedHandler is not null)
            {
                toastViewModel.OnboardingRequested -= onboardingRequestedHandler;
            }
            if (steamDirectoryRiskRequestedHandler is not null)
            {
                toastViewModel.Instances.SteamDirectoryRiskRequested -= steamDirectoryRiskRequestedHandler;
            }
        }

        toastRequestedHandler = null;
        gameDirectoryDiscoveryRequestedHandler = null;
        onboardingRequestedHandler = null;
        steamDirectoryRiskRequestedHandler = null;
        graphModRemovalRequestedHandler = null;
        toastViewModel = DataContext as MainViewModel;
        if (toastViewModel is not null)
        {
            var owner = toastViewModel;
            toastRequestedHandler = message => ShowToast(owner, message, NotificationType.Success);
            graphModRemovalRequestedHandler = () => _ = ConfirmGraphModRemovalAsync(owner);
            gameDirectoryDiscoveryRequestedHandler = () =>
            {
                if (discoveryFlow.IsCompleted) discoveryFlow = ShowGameDirectoryDiscoveryAsync(owner);
            };
            onboardingRequestedHandler = () =>
            {
                if (onboardingFlow.IsCompleted) onboardingFlow = ShowOnboardingAsync(owner, directoryDialogGeneration);
            };
            steamDirectoryRiskRequestedHandler = candidate => ShowSteamDirectoryRiskAsync(owner, candidate);
            toastViewModel.ToastRequested += toastRequestedHandler;
            toastViewModel.PropertyChanged += OnToastViewModelPropertyChanged;
            toastViewModel.GraphModRemovalRequested += graphModRemovalRequestedHandler;
            toastViewModel.Instances.GameDirectoryDiscoveryRequested += gameDirectoryDiscoveryRequestedHandler;
            toastViewModel.OnboardingRequested += onboardingRequestedHandler;
            toastViewModel.Instances.SteamDirectoryRiskRequested += steamDirectoryRiskRequestedHandler;
        }
        motionCoordinator.UpdateMotionPreference();
        Dispatcher.UIThread.Post(() => motionCoordinator.UpdateTopNavigationIndicator(animate: false), DispatcherPriority.Render);
    }

    private async Task ConfirmGraphModRemovalAsync(MainViewModel viewModel)
    {
        try
        {
            await ConfirmModRemovalAsync(viewModel, bulk: false);
        }
        catch (InvalidOperationException exception)
        {
            viewModel.ErrorMessage = viewModel.Loc.ErrorMessageFor(exception);
        }
    }

    private void OnToastViewModelPropertyChanged(object? sender, PropertyChangedEventArgs eventArgs)
    {
        if (eventArgs.PropertyName == nameof(MainViewModel.SelectedGameId))
            motionCoordinator.UpdateGameAvatar(animate: true);
        else if (eventArgs.PropertyName == nameof(MainViewModel.CurrentPage))
        {
            motionCoordinator.UpdateGameAvatar(animate: false);
            Dispatcher.UIThread.Post(() =>
            {
                motionCoordinator.UpdateTopNavigationIndicator(animate: true);
                motionCoordinator.AnimateSpeedrunTabIndicator(SpeedrunTabIndicator, animate: false);
            }, DispatcherPriority.Render);
        }
        if (eventArgs.PropertyName == nameof(MainViewModel.EffectiveMotionPreference))
        {
            motionCoordinator.UpdateMotionPreference(replayVisiblePages: true);
        }
        else if (eventArgs.PropertyName == nameof(MainViewModel.CurrentSpeedrunTab))
        {
            Dispatcher.UIThread.Post(
                () => motionCoordinator.AnimateSpeedrunTabIndicator(SpeedrunTabIndicator, animate: true),
                DispatcherPriority.Render);
        }
        if (eventArgs.PropertyName == nameof(MainViewModel.ErrorMessage)
            && sender is MainViewModel viewModel
            && !string.IsNullOrWhiteSpace(viewModel.ErrorMessage))
        {
            ShowToast(viewModel, viewModel.ErrorMessage, NotificationType.Error);
        }
    }

    private void ShowToast(MainViewModel owner, string message, NotificationType type) =>
        Dispatcher.UIThread.Post(() =>
        {
            if (!toastManagerClosing && ReferenceEquals(owner, toastViewModel))
            {
                toastManager.Show(message, type);
            }
        });

    private void OnOverlayHostChildrenChanged(object? sender, NotifyCollectionChangedEventArgs eventArgs)
    {
        if (eventArgs.OldItems is not null)
        {
            foreach (var dialog in eventArgs.OldItems.OfType<CustomDialogControl>())
            {
                motionCoordinator.AnimateDialogExit(dialog);
            }
        }
        if (eventArgs.NewItems is null)
        {
            return;
        }
        foreach (var dialog in eventArgs.NewItems.OfType<CustomDialogControl>())
        {
            motionCoordinator.TrackDialog(dialog);
            dialog.Classes.Set("cfp-dialog-motion", true);
            motionCoordinator.RegisterMotionTarget(dialog, animate: true);
        }
    }

    internal static void UpdateGraphInspectorBounds(Border inspector, ScrollViewer scrollViewer, double hostHeight)
    {
        if (hostHeight <= 0 || double.IsNaN(hostHeight))
        {
            return;
        }
        var maxHeight = Math.Clamp(Math.Floor(hostHeight - 84), 120, 280);
        inspector.MaxHeight = maxHeight;
        scrollViewer.MaxHeight = Math.Max(60, maxHeight - 92);
    }

    private Task UninstallToastManagerAsync()
    {
        UninstallToastManagerSynchronously();
        return Task.CompletedTask;
    }

    // closeAfterDispose 直连的 Close 会跳过 DisposeBeforeCloseAsync，ToastCard 仍挂在
    // AdornerLayer 中。Ursa 会在视觉树分离期间把已关闭的卡片从宿主面板移除，破坏
    // Avalonia 的分离迭代并抛出越界异常；而关闭动画未结束的卡片上直接赋 IsClosed
    // 会被动画值覆盖、无法立即移出。因此在分离前把卡片逐个从宿主面板移除（每次
    // 移除时没有正在进行的子项遍历），再卸载管理器，保证树分离时面板为空。
    private void UninstallToastManagerSynchronously()
    {
        if (toastManagerUninstalled)
        {
            return;
        }

        DetachToastSubscriptions();
        toastManagerClosing = true;
        foreach (var card in toastManager.GetVisualDescendants().OfType<ToastCard>().ToArray())
        {
            if (card.GetVisualParent() is Panel host)
            {
                host.Children.Remove(card);
            }
        }
        toastManager.Uninstall();
        toastManagerUninstalled = true;
    }

    private void DetachToastSubscriptions()
    {
        DataContextChanged -= OnDataContextChanged;
        if (toastViewModel is not null)
        {
            if (toastRequestedHandler is not null)
            {
                toastViewModel.ToastRequested -= toastRequestedHandler;
            }
            toastViewModel.PropertyChanged -= OnToastViewModelPropertyChanged;
            if (graphModRemovalRequestedHandler is not null)
            {
                toastViewModel.GraphModRemovalRequested -= graphModRemovalRequestedHandler;
            }
            if (gameDirectoryDiscoveryRequestedHandler is not null)
            {
                toastViewModel.Instances.GameDirectoryDiscoveryRequested -= gameDirectoryDiscoveryRequestedHandler;
            }
            if (steamDirectoryRiskRequestedHandler is not null)
            {
                toastViewModel.Instances.SteamDirectoryRiskRequested -= steamDirectoryRiskRequestedHandler;
            }
            toastRequestedHandler = null;
            graphModRemovalRequestedHandler = null;
            gameDirectoryDiscoveryRequestedHandler = null;
            steamDirectoryRiskRequestedHandler = null;
            toastViewModel = null;
        }
    }
    private void OpenSelectedModFolder(object? sender, RoutedEventArgs eventArgs)
    {
        if (DataContext is not MainViewModel { SelectedInstance: { } instance } viewModel
            || viewModel.GetSelectedInstanceModDirectory() is not { } modDirectory)
        {
            return;
        }
        OpenSafeAbsoluteFolder(instance.RootPath, modDirectory, create: false, viewModel);
    }

    internal async Task<bool> ShowConfirmationAsync(
        string title,
        string message,
        string target,
        MainViewModel viewModel,
        bool canConfirm = true,
        bool isDangerous = false,
        string? confirmText = null,
        string? cancelText = null,
        bool dismissOnContextChange = false)
    {
        var dialogViewModel = new ConfirmationDialogViewModel(
            title,
            message,
            target,
            confirmText ?? viewModel.Loc["Confirm"],
            cancelText ?? viewModel.Loc["Cancel"],
            canConfirm,
            isDangerous);
        void CancelOldPrompt(object? sender, EventArgs args) => dialogViewModel.Close();
        if (dismissOnContextChange) DataContextChanged += CancelOldPrompt;
        try
        {
            return await OverlayDialog.ShowCustomAsync<ConfirmationDialogView, ConfirmationDialogViewModel, bool>(
                dialogViewModel, OverlayHostId, CreateOverlayOptions());
        }
        finally
        {
            if (dismissOnContextChange) DataContextChanged -= CancelOldPrompt;
        }
    }

    internal async Task<string?> PromptForSteamGuardCodeAsync(
        string title,
        string message,
        bool previousCodeWasIncorrect)
    {
        if (DataContext is not MainViewModel viewModel)
        {
            return null;
        }
        var dialogViewModel = new SteamGuardDialogViewModel(
            title,
            message,
            viewModel.Loc["SteamGuardCodePlaceholder"],
            viewModel.Loc["SteamLogin"],
            viewModel.Loc["Cancel"],
            viewModel.Loc["SteamGuardIncorrect"],
            previousCodeWasIncorrect);
        return await OverlayDialog.ShowCustomAsync<
            SteamGuardDialogView,
            SteamGuardDialogViewModel,
            string?>(
            dialogViewModel,
            OverlayHostId,
            CreateOverlayOptions());
    }

    internal async Task<bool?> PromptForSteamDeviceConfirmationAsync()
    {
        if (DataContext is not MainViewModel viewModel)
        {
            return null;
        }
        var dialogViewModel = new SteamDeviceConfirmationDialogViewModel(
            viewModel.Loc["SteamDeviceConfirmationTitle"],
            viewModel.Loc["SteamDeviceConfirmationMessage"],
            viewModel.Loc["SteamDeviceConfirmationAccept"],
            viewModel.Loc["SteamDeviceConfirmationSwitchToCode"],
            viewModel.Loc["Cancel"]);
        return await OverlayDialog.ShowCustomAsync<
            SteamDeviceConfirmationDialogView,
            SteamDeviceConfirmationDialogViewModel,
            bool?>(
            dialogViewModel,
            OverlayHostId,
            CreateOverlayOptions());
    }

    internal async Task<ModManifest?> ShowModCatalogMatchDialogAsync(
        IReadOnlyList<ModManifest> candidates,
        string modName)
    {
        if (DataContext is not MainViewModel viewModel)
        {
            return null;
        }
        var dialogViewModel = new ModCatalogMatchDialogViewModel(
            viewModel.Loc["MatchToCatalogTitle"],
            string.Format(viewModel.Loc["MatchToCatalogMessage"], modName),
            candidates,
            viewModel.Loc["MatchToCatalog"],
            viewModel.Loc["Cancel"]);
        return await OverlayDialog.ShowCustomAsync<
            ModCatalogMatchDialogView,
            ModCatalogMatchDialogViewModel,
            ModManifest?>(
            dialogViewModel,
            OverlayHostId,
            CreateOverlayOptions());
    }

    internal void EnqueueExternalMessage(string message) =>
        _ = HandleExternalMessageAsync(message);

    internal void ActivateForExternalCommand()
    {
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }
        Show();
        Activate();
    }

    internal void SuspendExternalCommands() => externalCommandReady = false;

    internal void ResumeExternalCommands()
    {
        if (closeAfterDispose || closeRequested)
        {
            return;
        }

        externalCommandReady = true;
        App.DrainExternalMessages();
    }

    private async Task HandleExternalMessageAsync(string message)
    {
        await externalCommandGate.WaitAsync();
        try
        {
            if (!externalCommandReady)
            {
                return;
            }

            ActivateForExternalCommand();
            if (string.Equals(message, Program.ActivateMessage, StringComparison.Ordinal))
            {
                return;
            }
            if (DataContext is not MainViewModel viewModel)
            {
                return;
            }

            ProtocolCommand command;
            try
            {
                command = viewModel.PrepareProtocolCommand(ProtocolCommandParser.Parse(message));
            }
            catch (Exception exception) when (exception is ProtocolCommandException
                or InvalidOperationException)
            {
                viewModel.ErrorMessage = $"{viewModel.Loc["InvalidExternalCommand"]}: {viewModel.Loc.ErrorMessageFor(exception)}";
                return;
            }

            if (!viewModel.CanExecuteProtocolCommand(command, out string rejectionReason))
            {
                viewModel.ErrorMessage = $"{viewModel.Loc["InvalidExternalCommand"]}: {viewModel.Loc.ErrorTextFor(rejectionReason)}";
                return;
            }

            if (command.RequiresConfirmation)
            {
                var confirmed = await ShowConfirmationAsync(
                    viewModel.Loc["ExternalCommandTitle"],
                    viewModel.Loc["ExternalCommandMessage"],
                    viewModel.DescribeProtocolCommand(command),
                    viewModel,
                    isDangerous: command.Kind is ProtocolCommandKind.ResetApplicationSettings
                        or ProtocolCommandKind.DeleteModSettings
                        or ProtocolCommandKind.DeleteAllModSettings,
                    confirmText: viewModel.Loc["RunCommand"]);
                if (!confirmed)
                {
                    return;
                }
            }

            if (!externalCommandReady)
            {
                return;
            }
            if (!viewModel.CanExecuteProtocolCommand(command, out rejectionReason))
            {
                viewModel.ErrorMessage = $"{viewModel.Loc["InvalidExternalCommand"]}: {viewModel.Loc.ErrorTextFor(rejectionReason)}";
                return;
            }

            try
            {
                await viewModel.ExecuteProtocolCommandAsync(command);
            }
            catch (OperationCanceledException) when (!externalCommandReady)
            {
            }
            catch (Exception exception) when (exception is IOException
                or InvalidDataException
                or InvalidOperationException
                or UnauthorizedAccessException
                or HttpRequestException
                or KeyNotFoundException
                or ArgumentException
                or System.Text.Json.JsonException
                or Win32Exception)
            {
                viewModel.ErrorMessage = viewModel.Loc.ErrorMessageFor(exception);
            }
        }
        finally
        {
            externalCommandGate.Release();
        }
    }

    internal Action<Uri> LaunchExternalUri { get; init; } = static uri =>
        Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true })?.Dispose();

    private void OpenExternalUrl(object? sender, RoutedEventArgs eventArgs)
    {
        if (sender is not Button { Tag: string value }
            || !Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps)
        {
            return;
        }

        try
        {
            LaunchExternalUri(uri);
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception)
        {
            if (DataContext is MainViewModel viewModel)
            {
                viewModel.ErrorMessage = viewModel.Loc.ErrorMessageFor(exception);
            }
        }
    }

    private async void ConfirmLaunch(object? sender, RoutedEventArgs eventArgs)
    {
        if (DataContext is not MainViewModel viewModel || !viewModel.CanAttemptLaunch)
        {
            return;
        }
        if (viewModel.LaunchPreflight.CanLaunchNormally)
        {
            await viewModel.LaunchGameCommand.ExecuteAsync(null);
            return;
        }
        await ShowLaunchIssuesAsync(viewModel);
    }

    private async void ShowLaunchIssues(object? sender, RoutedEventArgs eventArgs)
    {
        if (DataContext is MainViewModel viewModel && viewModel.HasLaunchIssues)
        {
            await ShowLaunchIssuesAsync(viewModel);
        }
    }

    private async Task ShowLaunchIssuesAsync(MainViewModel viewModel)
    {
        if (launchIssuesDialogTask is not null)
        {
            await launchIssuesDialogTask;
            return;
        }
        var repairTarget = viewModel.SelectedInstance?.Record;
        var repairIssues = viewModel.LaunchPreflight.Issues.ToArray();
        var launchRoot = viewModel.VersionRoot;
        bool LaunchTargetStillCurrent() => DataContext == viewModel && !closeRequested && viewModel.CanNavigate
            && repairTarget is not null && viewModel.SelectedInstance?.Record == repairTarget
            && viewModel.SelectedGameId == repairTarget.GameId
            && string.Equals(launchRoot, viewModel.VersionRoot, StringComparison.OrdinalIgnoreCase)
            && !viewModel.IsSelectedInstanceRunning && viewModel.LaunchPreflight.CanForceLaunch;
        var running = viewModel.IsSelectedInstanceRunning;
        var canForce = !running && viewModel.LaunchPreflight.CanForceLaunch;
        var dialogViewModel = new LaunchIssuesDialogViewModel(
            viewModel.Loc[running ? "LaunchIssueGameAlreadyRunning" : canForce ? "LaunchWarningTitle" : "LaunchBlockedTitle"],
            viewModel.Loc[running ? "InstanceAlreadyRunning" : canForce ? "LaunchWarningMessage" : "LaunchBlocked"],
            viewModel.CreateLaunchIssueItems(),
            viewModel.Loc["ForceLaunch"],
            viewModel.Loc[running ? "WindowClose" : "Cancel"],
            viewModel.Loc["DoNotRemindLaunchWarnings"],
            canForce,
            viewModel.Loc["CompleteDependencies"],
            viewModel.CanRepairLaunchDependencies(repairTarget, repairIssues));
        try
        {
            launchIssuesDialogTask = OverlayDialog.ShowCustomAsync<
                LaunchIssuesDialogView,
                LaunchIssuesDialogViewModel,
                LaunchIssuesDialogResult>(
                dialogViewModel,
                OverlayHostId,
                CreateOverlayOptions());
            var result = await launchIssuesDialogTask;
            if (result?.RepairDependencies == true)
            {
                if (DataContext == viewModel && !closeRequested && viewModel.CanNavigate
                    && string.Equals(launchRoot, viewModel.VersionRoot, StringComparison.OrdinalIgnoreCase)
                    && repairIssues.SequenceEqual(viewModel.LaunchPreflight.Issues)
                    && viewModel.CanRepairLaunchDependencies(repairTarget, repairIssues))
                    await viewModel.CompleteLaunchDependenciesAsync(repairTarget!, repairIssues);
                return;
            }
            if (result is null || !result.ForceLaunch || !canForce || !LaunchTargetStillCurrent()
                || !repairIssues.SequenceEqual(viewModel.LaunchPreflight.Issues))
            {
                return;
            }
            if (result.DoNotRemind)
            {
                await viewModel.AcknowledgeLaunchWarningsCommand.ExecuteAsync(null);
                if (!LaunchTargetStillCurrent()) return;
            }
            await viewModel.ForceLaunchGameCommand.ExecuteAsync(null);
        }
        finally
        {
            launchIssuesDialogTask = null;
        }
    }

    private OverlayDialogOptions CreateOverlayOptions() => new()
    {
        TopLevelHashCode = GetHashCode(),
        CanLightDismiss = false,
        CanDragMove = false,
        IsCloseButtonVisible = true,
        CanResize = false
    };
}
