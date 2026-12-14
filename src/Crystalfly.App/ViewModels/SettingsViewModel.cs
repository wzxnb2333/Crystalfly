using System.Collections.ObjectModel;
using System.Text.Json;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Crystalfly.App.Appearance;
using Crystalfly.App.Services;
using Crystalfly.App.Theming;
using Crystalfly.Core.Catalog;
using Crystalfly.Core.Configuration;
using Crystalfly.Core.Models;
using Crystalfly.Core.Networking;

namespace Crystalfly.App.ViewModels;

public enum BackgroundEditScope
{
    Global,
    CurrentInstance
}

public sealed partial class SettingsViewModel : ViewModelBase
{
    private readonly SettingsDependencies dependencies;
    private readonly BackgroundImageService backgroundImageService = new();
    private readonly object backgroundOpacitySaveLock = new();
    private readonly object backgroundRefreshLock = new();
    private InstanceAppearanceSettings selectedInstanceAppearance = new();
    private InstanceAppearanceSettings persistedSelectedInstanceAppearance = new();
    private string? persistedSelectedInstanceAppearancePath;
    private BackgroundImageSettings? persistedGlobalBackground;
    private Task backgroundOpacitySaveQueue = Task.CompletedTask;
    private Task backgroundRefreshTask = Task.CompletedTask;
    private readonly Dictionary<string, CancellationTokenSource> backgroundOpacityDelays = new(StringComparer.OrdinalIgnoreCase);
    private readonly AsyncWakeSignal backgroundOpacityFlushSignal = new();
    private bool backgroundOpacityFlushing;
    private CancellationTokenSource? backgroundRefreshCancellation;
    private long backgroundLoadGeneration;
    private bool suppressBackgroundOpacityChange;

    internal SettingsViewModel(SettingsDependencies dependencies)
    {
        this.dependencies = dependencies;
    }

    public ObservableCollection<SettingOption<BackgroundEditScope>> BackgroundScopeOptions { get; } = [];

    [ObservableProperty]
    public partial SettingOption<BackgroundEditScope>? SelectedBackgroundScope { get; set; }

    [ObservableProperty]
    public partial Bitmap? ActiveBackgroundImage { get; set; }

    [ObservableProperty]
    public partial Bitmap? BackgroundPreviewImage { get; set; }

    [ObservableProperty]
    public partial double ActiveBackgroundOpacity { get; set; }

    [ObservableProperty]
    public partial double BackgroundOpacityPercent { get; set; }

    [ObservableProperty]
    public partial bool HasInstanceBackgroundOverride { get; set; }

    public bool HasActiveBackgroundImage => ActiveBackgroundImage is not null;

    public bool ShowAmethystBackground => SelectedTheme?.Value == UiTheme.Amethyst && !HasActiveBackgroundImage;

    public bool HasBackgroundPreviewImage => BackgroundPreviewImage is not null;

    public bool CanEditInstanceBackground => dependencies.GetSelectedInstance() is not null;

    public bool IsEditingInstanceBackground =>
        SelectedBackgroundScope?.Value == BackgroundEditScope.CurrentInstance;

    public bool CanChangeBackgroundOpacity => GetEditableBackgroundSettings() is not null;

    public bool CanRemoveBackgroundImage => CanChangeBackgroundOpacity;

    public double BackgroundPreviewOpacity => BackgroundOpacityPercent / 100d;

    public string BackgroundInstanceName =>
        dependencies.GetSelectedInstance()?.Name ?? dependencies.Loc()["BackgroundNoInstance"];

    public string BackgroundScopeStatus => IsEditingInstanceBackground
        ? !CanEditInstanceBackground
            ? dependencies.Loc()["BackgroundNoInstance"]
            : HasInstanceBackgroundOverride
                ? dependencies.Loc()["BackgroundInstanceIndependent"]
                : dependencies.Loc()["BackgroundInstanceInherited"]
        : dependencies.GetSettings().BackgroundImage is null
            ? dependencies.Loc()["BackgroundNotConfigured"]
            : TryGetExistingBackgroundSettings(GlobalAppearanceDirectory, dependencies.GetSettings().BackgroundImage) is null
                ? dependencies.Loc()["BackgroundNotConfigured"]
                : dependencies.Loc()["BackgroundGlobalConfigured"];

    public string BackgroundRemoveLabel => IsEditingInstanceBackground
        ? dependencies.Loc()["BackgroundRestoreGlobal"]
        : dependencies.Loc()["BackgroundDelete"];

    private string GlobalAppearanceDirectory => Path.Combine(dependencies.ApplicationDataRoot, "appearance");

    // Rebuilds every Loc-derived option label and computed text of this view model
    // after the application language switches.
    internal void RefreshLocalization()
    {
        RebuildSettingOptions();
        RebuildCustomModLinksOptions();
        RebuildBackgroundScopeOptions();
        OnPropertyChanged(nameof(BackgroundScopeStatus));
        OnPropertyChanged(nameof(BackgroundRemoveLabel));
        OnPropertyChanged(nameof(BackgroundInstanceName));
    }

    internal void InitializeBackgroundState(BackgroundImageSettings? backgroundImage)
    {
        persistedGlobalBackground = backgroundImage;
    }

    internal void RebuildBackgroundScopeOptions()
    {
        var selected = SelectedBackgroundScope?.Value ?? BackgroundEditScope.Global;
        if (selected == BackgroundEditScope.CurrentInstance && dependencies.GetSelectedInstance() is null)
        {
            selected = BackgroundEditScope.Global;
        }
        SelectedBackgroundScope = null;
        BackgroundScopeOptions.Clear();
        BackgroundScopeOptions.Add(new(BackgroundEditScope.Global, dependencies.Loc()["BackgroundScopeGlobal"]));
        BackgroundScopeOptions.Add(new(BackgroundEditScope.CurrentInstance, dependencies.Loc()["BackgroundScopeInstance"]));
        SelectedBackgroundScope = BackgroundScopeOptions.First(option => option.Value == selected);
    }

    partial void OnSelectedBackgroundScopeChanged(SettingOption<BackgroundEditScope>? value)
    {
        if (value?.Value == BackgroundEditScope.CurrentInstance && dependencies.GetSelectedInstance() is null)
        {
            SelectedBackgroundScope = BackgroundScopeOptions.FirstOrDefault(option =>
                option.Value == BackgroundEditScope.Global);
            return;
        }
        QueueBackgroundAppearanceRefresh();
        NotifyBackgroundState();
    }

    partial void OnActiveBackgroundImageChanged(Bitmap? value)
    {
        OnPropertyChanged(nameof(HasActiveBackgroundImage));
        OnPropertyChanged(nameof(ShowAmethystBackground));
        OnPropertyChanged(nameof(HasWindowBackground));
    }

    partial void OnBackgroundPreviewImageChanged(Bitmap? value)
    {
        OnPropertyChanged(nameof(HasBackgroundPreviewImage));
    }

    partial void OnBackgroundOpacityPercentChanged(double value)
    {
        if (suppressBackgroundOpacityChange)
        {
            return;
        }

        var normalized = Math.Clamp((int)Math.Round(value), 0, 100);
        if (Math.Abs(value - normalized) > double.Epsilon)
        {
            SetBackgroundOpacityWithoutSaving(normalized);
        }
        var editable = GetEditableBackgroundSettings();
        if (editable is null)
        {
            return;
        }

        var next = editable with { OpacityPercent = normalized };
        if (IsEditingInstanceBackground)
        {
            var path = CurrentInstanceAppearancePath();
            if (path is null || !string.Equals(path, persistedSelectedInstanceAppearancePath, StringComparison.OrdinalIgnoreCase))
                return; // No appearance has been loaded for this selection yet.
            selectedInstanceAppearance = selectedInstanceAppearance with { BackgroundImage = next };
            ActiveBackgroundOpacity = normalized / 100d;
            var snapshot = selectedInstanceAppearance;
            QueueBackgroundOpacitySave(path, () => SaveInstanceBackgroundOpacityAsync(path, snapshot));
        }
        else
        {
            dependencies.SetSettings(dependencies.GetSettings() with { BackgroundImage = next });
            if (!HasInstanceBackgroundOverride)
            {
                ActiveBackgroundOpacity = normalized / 100d;
            }
            QueueBackgroundOpacitySave(GlobalAppearanceDirectory, () => SaveGlobalBackgroundOpacityAsync(next));
        }
        OnPropertyChanged(nameof(BackgroundPreviewOpacity));
    }

    internal async Task SetBackgroundImageAsync(
        string sourcePath,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (IsEditingInstanceBackground)
            {
                var path = CurrentInstanceAppearancePath()
                    ?? throw new InvalidOperationException(dependencies.Loc()["BackgroundNoInstance"]);
                var directory = Path.GetDirectoryName(path)!;
                var current = selectedInstanceAppearance.BackgroundImage;
                await FlushPendingOpacityAsync(path);
                await backgroundImageService.ReplaceAsync(
                    sourcePath,
                    directory,
                    current,
                    async (next, token) =>
                    {
                        var updated = new InstanceAppearanceSettings { BackgroundImage = next };
                        await InstanceAppearanceSettingsStore.SaveAsync(path, updated, token);
                        if (IsCurrentAppearance(path))
                        {
                            selectedInstanceAppearance = persistedSelectedInstanceAppearance = updated;
                            persistedSelectedInstanceAppearancePath = path;
                        }
                    },
                    cancellationToken);
            }
            else
            {
                await FlushPendingOpacityAsync(GlobalAppearanceDirectory);
                await dependencies.FlushSettingsSavesAsync();
                var current = dependencies.GetSettings().BackgroundImage;
                await backgroundImageService.ReplaceAsync(
                    sourcePath,
                    GlobalAppearanceDirectory,
                    current,
                    SaveGlobalBackgroundSettingsAsync,
                    cancellationToken);
            }
            await RefreshBackgroundAppearanceAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is IOException
                                          or UnauthorizedAccessException
                                          or InvalidDataException
                                          or InvalidOperationException)
        {
            dependencies.SetErrorMessage(dependencies.Loc().ErrorMessageFor(exception));
        }
    }

    internal async Task RemoveBackgroundImageAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            if (IsEditingInstanceBackground)
            {
                var path = CurrentInstanceAppearancePath()
                    ?? throw new InvalidOperationException(dependencies.Loc()["BackgroundNoInstance"]);
                var current = selectedInstanceAppearance.BackgroundImage;
                await FlushPendingOpacityAsync(path);
                await backgroundImageService.RemoveAsync(
                    Path.GetDirectoryName(path)!,
                    current,
                    async (_, token) =>
                    {
                        var updated = new InstanceAppearanceSettings { BackgroundImage = null };
                        await InstanceAppearanceSettingsStore.SaveAsync(path, updated, token);
                        if (IsCurrentAppearance(path))
                        {
                            selectedInstanceAppearance = persistedSelectedInstanceAppearance = updated;
                            persistedSelectedInstanceAppearancePath = path;
                        }
                    },
                    cancellationToken);
            }
            else
            {
                await FlushPendingOpacityAsync(GlobalAppearanceDirectory);
                await dependencies.FlushSettingsSavesAsync();
                await backgroundImageService.RemoveAsync(
                    GlobalAppearanceDirectory,
                    dependencies.GetSettings().BackgroundImage,
                    SaveGlobalBackgroundSettingsAsync,
                    cancellationToken);
            }
            await RefreshBackgroundAppearanceAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is IOException
                                          or UnauthorizedAccessException
                                          or InvalidOperationException)
        {
            dependencies.SetErrorMessage(dependencies.Loc().ErrorMessageFor(exception));
        }
    }

    internal async Task WaitForBackgroundAppearanceRefreshAsync()
    {
        Task pending;
        lock (backgroundRefreshLock)
        {
            pending = backgroundRefreshTask;
        }
        await pending;
        await gameMenuLoad;
    }

    internal async Task RefreshBackgroundAppearanceAsync(CancellationToken cancellationToken = default)
    {
        // A queued automatic refresh may still be reading the previous state. Let it
        // finish (and cancel it if it is still waiting) before loading the explicit
        // refresh, otherwise the two refreshes race and the older state can win.
        Task pending;
        lock (backgroundRefreshLock)
        {
            backgroundRefreshCancellation?.Cancel();
            backgroundRefreshCancellation?.Dispose();
            backgroundRefreshCancellation = null;
            pending = backgroundRefreshTask;
        }
        try
        {
            await pending;
        }
        catch (Exception)
        {
        }
        await LoadBackgroundAppearanceCoreAsync(cancellationToken);
    }

    private BitmapFileKey? activeBackgroundKey;
    private BitmapFileKey? previewBackgroundKey;

    private readonly record struct BitmapFileKey(string FullPath, long Length, DateTime LastWriteTimeUtc);

    private static BitmapFileKey? TryGetBackgroundFileKey(string? directory, BackgroundImageSettings? value)
    {
        if (directory is null || value is null || !BackgroundImageSettings.IsSafeFileName(value.FileName))
        {
            return null;
        }
        try
        {
            var path = Path.GetFullPath(Path.Combine(directory, value.FileName));
            var info = new FileInfo(path);
            return info.Exists ? new BitmapFileKey(path, info.Length, info.LastWriteTimeUtc) : null;
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    private async Task LoadBackgroundAppearanceCoreAsync(CancellationToken cancellationToken = default)
    {
        var generation = Interlocked.Increment(ref backgroundLoadGeneration);
        var path = CurrentInstanceAppearancePath();
        var instanceAppearance = new InstanceAppearanceSettings();
        if (path is not null)
        {
            try
            {
                instanceAppearance = await InstanceAppearanceSettingsStore.LoadAsync(
                    path,
                    cancellationToken);
            }
            catch (Exception exception) when (exception is IOException
                                              or UnauthorizedAccessException
                                              or JsonException)
            {
                instanceAppearance = new InstanceAppearanceSettings();
            }
        }

        var instanceDirectory = Path.GetDirectoryName(path);
        var globalSettings = dependencies.GetSettings().BackgroundImage;
        var currentActiveKey = activeBackgroundKey;
        var currentActiveBitmap = ActiveBackgroundImage;

        var (validInstance, resolvedKey, loadedBitmap, reusedActive) = await Task.Run(() =>
        {
            var instanceKey = TryGetBackgroundFileKey(instanceDirectory, instanceAppearance.BackgroundImage);
            if (instanceKey is { } instKey)
            {
                if (currentActiveBitmap is not null && currentActiveKey == instKey)
                {
                    return (true, (BitmapFileKey?)instKey, (Bitmap?)null, true);
                }
                var bmp = TryLoadBitmapFromPath(instKey.FullPath);
                if (bmp is not null)
                {
                    return (true, (BitmapFileKey?)instKey, bmp, false);
                }
            }

            var globalKey = TryGetBackgroundFileKey(GlobalAppearanceDirectory, globalSettings);
            if (globalKey is { } globKey)
            {
                if (currentActiveBitmap is not null && currentActiveKey == globKey)
                {
                    return (false, (BitmapFileKey?)globKey, (Bitmap?)null, true);
                }
                var bmp = TryLoadBitmapFromPath(globKey.FullPath);
                if (bmp is not null)
                {
                    return (false, (BitmapFileKey?)globKey, bmp, false);
                }
            }
            return (false, (BitmapFileKey?)null, (Bitmap?)null, false);
        }, cancellationToken);

        if (generation != Interlocked.Read(ref backgroundLoadGeneration))
        {
            loadedBitmap?.Dispose();
            return;
        }

        var activeSettings = validInstance ? instanceAppearance.BackgroundImage : globalSettings;
        selectedInstanceAppearance = instanceAppearance;
        persistedSelectedInstanceAppearance = instanceAppearance;
        persistedSelectedInstanceAppearancePath = path;
        HasInstanceBackgroundOverride = validInstance;
        if (!reusedActive)
        {
            activeBackgroundKey = resolvedKey;
            ReplaceActiveBackgroundBitmap(loadedBitmap);
        }
        ActiveBackgroundOpacity = ActiveBackgroundImage is null
            ? 0
            : (activeSettings?.OpacityPercent ?? BackgroundImageSettings.DefaultOpacityPercent) / 100d;
        RefreshBackgroundPreview();
        RefreshGameMenu();
    }

    private void RefreshBackgroundPreview()
    {
        var settingsForScope = GetEditableBackgroundSettings();
        var directory = IsEditingInstanceBackground
            ? Path.GetDirectoryName(CurrentInstanceAppearancePath())
            : GlobalAppearanceDirectory;
        var key = TryGetBackgroundFileKey(directory, settingsForScope);
        if (key is null && IsEditingInstanceBackground)
        {
            settingsForScope = dependencies.GetSettings().BackgroundImage;
            key = TryGetBackgroundFileKey(GlobalAppearanceDirectory, settingsForScope);
        }

        if (key is null)
        {
            previewBackgroundKey = null;
            ReplaceBackgroundPreviewBitmap(null);
        }
        else if (ActiveBackgroundImage is not null && activeBackgroundKey == key)
        {
            previewBackgroundKey = key;
            ReplaceBackgroundPreviewBitmap(ActiveBackgroundImage);
        }
        else if (BackgroundPreviewImage is null || previewBackgroundKey != key)
        {
            var preview = TryLoadBitmapFromPath(key.Value.FullPath);
            previewBackgroundKey = preview is not null ? key : null;
            ReplaceBackgroundPreviewBitmap(preview);
        }

        SetBackgroundOpacityWithoutSaving(settingsForScope?.OpacityPercent ?? 0);
        NotifyBackgroundState();
    }

    private BackgroundImageSettings? GetEditableBackgroundSettings() => IsEditingInstanceBackground
        ? HasInstanceBackgroundOverride ? selectedInstanceAppearance.BackgroundImage : null
        : TryGetExistingBackgroundSettings(GlobalAppearanceDirectory, dependencies.GetSettings().BackgroundImage);

    private static BackgroundImageSettings? TryGetExistingBackgroundSettings(
        string directory,
        BackgroundImageSettings? value) =>
        value is not null && File.Exists(Path.Combine(directory, value.FileName)) ? value : null;

    private static Bitmap? TryLoadBitmapFromPath(string path)
    {
        try
        {
            return File.Exists(path) ? new Bitmap(path) : null;
        }
        catch (Exception exception) when (exception is ArgumentException
                                          or IOException
                                          or InvalidOperationException
                                          or NotSupportedException)
        {
            return null;
        }
    }

    private async Task SaveGlobalBackgroundSettingsAsync(
        BackgroundImageSettings? value,
        CancellationToken cancellationToken)
    {
        var previous = dependencies.GetSettings();
        var next = previous with { BackgroundImage = value };
        dependencies.SetSettings(next);
        try
        {
            await dependencies.SaveSettingsImmediately(next, cancellationToken);
            persistedGlobalBackground = value;
        }
        catch
        {
            dependencies.SetSettings(previous);
            throw;
        }
    }

    private async Task SaveGlobalBackgroundOpacityAsync(BackgroundImageSettings next)
    {
        if (!Equals(dependencies.GetSettings().BackgroundImage, next)) return;
        try
        {
            var snapshot = dependencies.GetSettings();
            await dependencies.SaveSettingsImmediately(snapshot, CancellationToken.None);
            persistedGlobalBackground = next;
        }
        catch (Exception exception) when (IsExpectedSettingsException(exception))
        {
            if (Equals(dependencies.GetSettings().BackgroundImage, next))
            {
                dependencies.SetSettings(
                    dependencies.GetSettings() with { BackgroundImage = persistedGlobalBackground });
                if (!HasInstanceBackgroundOverride)
                {
                    ActiveBackgroundOpacity = persistedGlobalBackground?.OpacityPercent / 100d ?? 0;
                }
                RefreshBackgroundPreview();
            }
            throw;
        }
    }

    private async Task SaveInstanceBackgroundOpacityAsync(
        string path,
        InstanceAppearanceSettings snapshot)
    {
        try
        {
            // A removed or migrated instance must not be recreated by an old slider event.
            if (snapshot.BackgroundImage is not { } image ||
                !File.Exists(Path.Combine(Path.GetDirectoryName(path)!, image.FileName))) return;
            await InstanceAppearanceSettingsStore.SaveAsync(path, snapshot);
            if (IsCurrentAppearance(path))
            {
                persistedSelectedInstanceAppearance = snapshot;
                persistedSelectedInstanceAppearancePath = path;
            }
        }
        catch (Exception exception) when (IsExpectedSettingsException(exception))
        {
            if (IsCurrentAppearance(path)
                && Equals(selectedInstanceAppearance.BackgroundImage, snapshot.BackgroundImage))
            {
                selectedInstanceAppearance = string.Equals(
                    persistedSelectedInstanceAppearancePath,
                    path,
                    StringComparison.OrdinalIgnoreCase)
                    ? persistedSelectedInstanceAppearance
                    : new InstanceAppearanceSettings();
                HasInstanceBackgroundOverride = TryGetExistingBackgroundSettings(
                    Path.GetDirectoryName(path)!,
                    selectedInstanceAppearance.BackgroundImage) is not null;
                ActiveBackgroundOpacity = HasInstanceBackgroundOverride
                    ? selectedInstanceAppearance.BackgroundImage!.OpacityPercent / 100d
                    : persistedGlobalBackground?.OpacityPercent / 100d ?? 0;
                RefreshBackgroundPreview();
            }
            throw;
        }
    }

    private string GetInstanceAppearanceDirectory(string instanceId) =>
        Path.Combine(dependencies.GetInstanceStateRoot(instanceId), "appearance");

    private string? CurrentInstanceAppearancePath() =>
        dependencies.GetSelectedInstance() is { } instance && !string.IsNullOrWhiteSpace(dependencies.GetVersionRoot())
            ? Path.Combine(GetInstanceAppearanceDirectory(instance.Id), "appearance.json") : null;

    private bool IsCurrentAppearance(string path) =>
        string.Equals(path, CurrentInstanceAppearancePath(), StringComparison.OrdinalIgnoreCase);

    private void SetBackgroundOpacityWithoutSaving(double value)
    {
        suppressBackgroundOpacityChange = true;
        try
        {
            BackgroundOpacityPercent = value;
        }
        finally
        {
            suppressBackgroundOpacityChange = false;
        }
        OnPropertyChanged(nameof(BackgroundPreviewOpacity));
    }

    private Task FlushPendingOpacityAsync(string path)
    {
        lock (backgroundOpacitySaveLock)
        {
            // Finish the valid slider edit even if validating a replacement image fails.
            if (!backgroundOpacityDelays.ContainsKey(path)) return Task.CompletedTask;
            backgroundOpacityFlushSignal.Signal();
            return backgroundOpacitySaveQueue;
        }
    }

    private void QueueBackgroundOpacitySave(string path, Func<Task> save)
    {
        lock (backgroundOpacitySaveLock)
        {
            // Switching games, libraries or scopes must not cancel another target's write.
            if (backgroundOpacityDelays.Remove(path, out var previous)) previous.Cancel();
            var delay = new CancellationTokenSource();
            backgroundOpacityDelays[path] = delay;
            backgroundOpacitySaveQueue = SaveBackgroundOpacityAfterAsync(backgroundOpacitySaveQueue, path, save, delay);
        }
    }

    private async Task SaveBackgroundOpacityAfterAsync(
        Task previous, string path, Func<Task> save, CancellationTokenSource delay)
    {
        var cancellationToken = delay.Token;
        try
        {
            await previous;
            var flush = backgroundOpacityFlushSignal.CaptureWaitTask();
            if (!Volatile.Read(ref backgroundOpacityFlushing))
            {
                await backgroundOpacityFlushSignal.WaitOrDelayAsync(flush, TimeSpan.FromMilliseconds(300), cancellationToken);
            }
            cancellationToken.ThrowIfCancellationRequested();
            await save();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            dependencies.SetErrorMessage(dependencies.Loc().ErrorMessageFor(exception));
        }
        finally
        {
            lock (backgroundOpacitySaveLock)
            {
                if (ReferenceEquals(backgroundOpacityDelays.GetValueOrDefault(path), delay))
                    backgroundOpacityDelays.Remove(path);
                delay.Dispose();
            }
        }
    }

    internal void QueueBackgroundAppearanceRefresh()
    {
        lock (backgroundRefreshLock)
        {
            backgroundRefreshCancellation?.Cancel();
            backgroundRefreshCancellation?.Dispose();
            backgroundRefreshCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                dependencies.LifetimeCancellation);
            backgroundRefreshTask = RefreshBackgroundAppearanceSafelyAsync(
                backgroundRefreshCancellation.Token);
        }
    }

    private async Task RefreshBackgroundAppearanceSafelyAsync(CancellationToken cancellationToken)
    {
        try
        {
            await LoadBackgroundAppearanceCoreAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is IOException
                                          or UnauthorizedAccessException
                                          or InvalidOperationException)
        {
            dependencies.SetErrorMessage(dependencies.Loc().ErrorMessageFor(exception));
        }
    }

    internal async Task DisposeBackgroundAppearanceAsync()
    {
        Task pendingRefresh;
        CancellationTokenSource? refreshCancellation;
        lock (backgroundRefreshLock)
        {
            Interlocked.Increment(ref backgroundLoadGeneration);
            refreshCancellation = backgroundRefreshCancellation;
            backgroundRefreshCancellation = null;
            refreshCancellation?.Cancel();
            pendingRefresh = backgroundRefreshTask;
        }

        Task pending;
        lock (backgroundOpacitySaveLock)
        {
            Volatile.Write(ref backgroundOpacityFlushing, true);
            backgroundOpacityFlushSignal.Signal();
            pending = backgroundOpacitySaveQueue;
        }
        await pendingRefresh;
        gameMenuCancellation?.Cancel();
        await gameMenuLoad;
        ReplaceGameMenu(null);
        await pending;
        refreshCancellation?.Dispose();
        activeBackgroundKey = null;
        previewBackgroundKey = null;
        ReplaceActiveBackgroundBitmap(null);
        ReplaceBackgroundPreviewBitmap(null);
    }

    private void ReplaceActiveBackgroundBitmap(Bitmap? next)
    {
        var previous = ActiveBackgroundImage;
        ActiveBackgroundImage = next;
        if (!ReferenceEquals(previous, next) && !ReferenceEquals(previous, BackgroundPreviewImage))
        {
            previous?.Dispose();
        }
    }

    private void ReplaceBackgroundPreviewBitmap(Bitmap? next)
    {
        var previous = BackgroundPreviewImage;
        BackgroundPreviewImage = next;
        if (!ReferenceEquals(previous, next) && !ReferenceEquals(previous, ActiveBackgroundImage))
        {
            previous?.Dispose();
        }
    }

    private void NotifyBackgroundState()
    {
        OnPropertyChanged(nameof(CanEditInstanceBackground));
        OnPropertyChanged(nameof(IsEditingInstanceBackground));
        OnPropertyChanged(nameof(CanChangeBackgroundOpacity));
        OnPropertyChanged(nameof(CanRemoveBackgroundImage));
        OnPropertyChanged(nameof(BackgroundInstanceName));
        OnPropertyChanged(nameof(BackgroundScopeStatus));
        OnPropertyChanged(nameof(BackgroundRemoveLabel));
    }

    public ObservableCollection<SettingOption<UiLanguage>> LanguageOptions { get; } = [];

    public ObservableCollection<ThemeOption> ThemeOptions { get; } = [];

    public ObservableCollection<SettingOption<UiMotionPreference>> MotionOptions { get; } = [];

    public ObservableCollection<AccentColorOptionViewModel> AccentColorOptions { get; } = [];

    public ObservableCollection<SettingOption<GitHubDownloadRoute>> GitHubRouteOptions { get; } = [];

    public ObservableCollection<SettingOption<string>> CustomModLinksBuildOptions { get; } = [];

    public ObservableCollection<SettingOption<string>> CustomModLinksLoaderOptions { get; } = [];

    public bool IsGeneralSettingsSection => CurrentSettingsSection == "General";

    public bool IsNetworkSettingsSection => CurrentSettingsSection == "Network";

    public bool IsCatalogSettingsSection => CurrentSettingsSection == "Catalog";

    public bool IsUpdatesSettingsSection => CurrentSettingsSection == "Updates";

    public bool IsAboutSettingsSection => CurrentSettingsSection == "About";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsGeneralSettingsSection))]
    [NotifyPropertyChangedFor(nameof(IsNetworkSettingsSection))]
    [NotifyPropertyChangedFor(nameof(IsCatalogSettingsSection))]
    [NotifyPropertyChangedFor(nameof(IsUpdatesSettingsSection))]
    [NotifyPropertyChangedFor(nameof(IsAboutSettingsSection))]
    public partial string CurrentSettingsSection { get; set; } = "General";

    [ObservableProperty]
    public partial SettingOption<UiLanguage>? SelectedLanguage { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowAmethystBackground))]
    [NotifyPropertyChangedFor(nameof(HasWindowBackground))]
    public partial ThemeOption? SelectedTheme { get; set; }

    [ObservableProperty]
    public partial SettingOption<UiMotionPreference>? SelectedMotionPreference { get; set; }

    [ObservableProperty]
    public partial bool ShowLaunchCheckCard { get; set; } = true;

    [ObservableProperty]
    public partial bool ShowLaunchCommunityCard { get; set; } = true;

    [ObservableProperty]
    public partial bool IsLaunchCommunityExpanded { get; set; }

    partial void OnShowLaunchCheckCardChanged(bool value)
    {
        var settings = dependencies.GetSettings();
        if (settings.ShowLaunchCheckCard == value) return;
        dependencies.SetSettings(settings with { ShowLaunchCheckCard = value });
        dependencies.QueueSettingsSave();
    }

    partial void OnShowLaunchCommunityCardChanged(bool value)
    {
        var settings = dependencies.GetSettings();
        if (settings.ShowLaunchCommunityCard == value) return;
        dependencies.SetSettings(settings with { ShowLaunchCommunityCard = value });
        dependencies.QueueSettingsSave();
    }

    partial void OnIsLaunchCommunityExpandedChanged(bool value)
    {
        var settings = dependencies.GetSettings();
        if (settings.IsLaunchCommunityExpanded == value) return;
        dependencies.SetSettings(settings with { IsLaunchCommunityExpanded = value });
        dependencies.QueueSettingsSave();
    }

    [ObservableProperty]
    public partial SettingOption<GitHubDownloadRoute>? SelectedGitHubRoute { get; set; }

    [ObservableProperty]
    public partial bool IsTestingGitHubLatency { get; set; }

    [ObservableProperty]
    public partial string GitHubDirectLatency { get; set; } = "-";

    [ObservableProperty]
    public partial string GitHubMirrorLatency { get; set; } = "-";

    [ObservableProperty]
    public partial string GitHubGhProxyOrgLatency { get; set; } = "-";

    [ObservableProperty]
    public partial string GitHubGhProxyNetLatency { get; set; } = "-";

    [ObservableProperty]
    public partial string GitHubGhFastTopLatency { get; set; } = "-";

    [ObservableProperty]
    public partial string CustomModLinksUrl { get; set; } = string.Empty;

    [ObservableProperty]
    public partial SettingOption<string>? SelectedCustomModLinksBuild { get; set; }

    [ObservableProperty]
    public partial SettingOption<string>? SelectedCustomModLinksLoader { get; set; }

    [ObservableProperty]
    public partial string CustomSourcesText { get; set; } = string.Empty;

    public UiMotionPreference EffectiveMotionPreference => dependencies.GetSettings().MotionPreference;

    public string AccentColor => GameThemeResources.ResolveAccent(dependencies.GetSettings());

    public bool HasCustomAccent => GameThemeResources.UsesCustomAccent(dependencies.GetSettings());

    [RelayCommand]
    private void SelectSettingsSection(string? section)
    {
        if (!dependencies.GetCanNavigate() || section is not ("General" or "Network" or "Catalog" or "Updates" or "About"))
        {
            return;
        }

        CurrentSettingsSection = section;
    }

    internal async Task RunGitHubLatencyRefreshAsync(Func<TimeSpan, CancellationToken, Task> delay)
    {
        var token = dependencies.LifetimeCancellation;
        try
        {
            while (!token.IsCancellationRequested)
            {
                if (dependencies.GetSettings() is { GitHubDownloadRoute: GitHubDownloadRoute.Auto, OfflineMode: false }
                    && !IsTestingGitHubLatency)
                    await TestGitHubLatencyCommand.ExecuteAsync(null);

                await delay(TimeSpan.FromMinutes(15), token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    [RelayCommand(IncludeCancelCommand = true)]
    private async Task TestGitHubLatencyAsync(CancellationToken cancellationToken)
    {
        IsTestingGitHubLatency = true;
        GitHubDirectLatency = dependencies.Loc()["LatencyTesting"];
        GitHubMirrorLatency = dependencies.Loc()["LatencyTesting"];
        GitHubGhProxyOrgLatency = dependencies.Loc()["LatencyTesting"];
        GitHubGhProxyNetLatency = dependencies.Loc()["LatencyTesting"];
        GitHubGhFastTopLatency = dependencies.Loc()["LatencyTesting"];
        using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            dependencies.LifetimeCancellation);
        try
        {
            var result = await dependencies.TestGitHubLatency(linkedCancellation.Token);
            IReadOnlyDictionary<GitHubDownloadRoute, GitHubRouteLatencyResult> results =
                result.Routes.ToDictionary(item => item.Route);
            GitHubDirectLatency = FormatGitHubLatency(results, GitHubDownloadRoute.Direct);
            GitHubMirrorLatency = FormatGitHubLatency(results, GitHubDownloadRoute.Mirror);
            GitHubGhProxyOrgLatency = FormatGitHubLatency(results, GitHubDownloadRoute.GhProxyOrg);
            GitHubGhProxyNetLatency = FormatGitHubLatency(results, GitHubDownloadRoute.GhProxyNet);
            GitHubGhFastTopLatency = FormatGitHubLatency(results, GitHubDownloadRoute.GhFastTop);
        }
        catch (OperationCanceledException) when (linkedCancellation.IsCancellationRequested)
        {
            GitHubDirectLatency = dependencies.Loc()["LatencyCanceled"];
            GitHubMirrorLatency = dependencies.Loc()["LatencyCanceled"];
            GitHubGhProxyOrgLatency = dependencies.Loc()["LatencyCanceled"];
            GitHubGhProxyNetLatency = dependencies.Loc()["LatencyCanceled"];
            GitHubGhFastTopLatency = dependencies.Loc()["LatencyCanceled"];
        }
        finally
        {
            IsTestingGitHubLatency = false;
        }
    }

    private string FormatGitHubLatency(
        IReadOnlyDictionary<GitHubDownloadRoute, GitHubRouteLatencyResult> results,
        GitHubDownloadRoute route) => results.TryGetValue(route, out GitHubRouteLatencyResult? result)
            ? FormatGitHubLatency(result)
            : dependencies.Loc()["LatencyUnavailable"];

    private string FormatGitHubLatency(GitHubRouteLatencyResult result) => result.Status switch
    {
        GitHubRouteLatencyStatus.Success when result.Latency is { } latency =>
            $"{Math.Max(0, Math.Round(latency.TotalMilliseconds))} ms",
        GitHubRouteLatencyStatus.Timeout => dependencies.Loc()["LatencyTimeout"],
        _ => dependencies.Loc()["LatencyUnavailable"]
    };

    [RelayCommand]
    private async Task SaveCustomSourcesAsync()
    {
        var definitions = new List<CustomCatalogDefinition>();
        try
        {
            foreach (var line in CustomSourcesText.Split(
                ['\r', '\n'],
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var separator = line.IndexOf('=');
                if (separator <= 0
                    || !Uri.TryCreate(line[(separator + 1)..], UriKind.Absolute, out var uri)
                    || uri.Scheme != Uri.UriSchemeHttps)
                {
                    throw new FormatException($"Invalid custom catalog entry: {line}");
                }
                var sourceNamespace = line[..separator].Trim();
                _ = CustomCatalogSource.Namespace(sourceNamespace, new GameCatalog());
                definitions.Add(new CustomCatalogDefinition
                {
                    Namespace = sourceNamespace,
                    Url = uri.AbsoluteUri
                });
            }

            dependencies.SetSettings(dependencies.GetSettings() with { CustomCatalogs = definitions });
            dependencies.QueueSettingsSave();
            await dependencies.LoadCatalog(CancellationToken.None);
            await dependencies.RefreshAfterCatalogChange();
        }
        catch (Exception exception) when (exception is FormatException or ArgumentException)
        {
            dependencies.SetErrorMessage(dependencies.Loc().ErrorMessageFor(exception));
        }
    }

    [RelayCommand]
    private async Task SaveCustomModLinksAsync()
    {
        try
        {
            CustomModLinksDefinition? definition = null;
            if (!string.IsNullOrWhiteSpace(CustomModLinksUrl))
            {
                if (!Uri.TryCreate(CustomModLinksUrl.Trim(), UriKind.Absolute, out var uri)
                    || uri.Scheme != Uri.UriSchemeHttps
                    || SelectedCustomModLinksBuild is null
                    || SelectedCustomModLinksLoader is null)
                {
                    throw new FormatException(dependencies.Loc()["CustomModLinksInvalid"]);
                }
                definition = new CustomModLinksDefinition
                {
                    Url = uri.AbsoluteUri,
                    BuildId = SelectedCustomModLinksBuild.Value,
                    LoaderId = SelectedCustomModLinksLoader.Value
                };
            }

            dependencies.SetSettings(dependencies.GetSettings() with { CustomModLinks = definition });
            CustomModLinksUrl = definition?.Url ?? string.Empty;
            dependencies.QueueSettingsSave();
            await dependencies.LoadCatalog(dependencies.LifetimeCancellation);
            RebuildCustomModLinksOptions();
            await dependencies.RefreshAfterCatalogChange();
            dependencies.NotifyOperationCompleted();
        }
        catch (Exception exception) when (exception is FormatException
            or ArgumentException
            or IOException
            or InvalidDataException)
        {
            dependencies.SetErrorMessage(dependencies.Loc().ErrorMessageFor(exception));
        }
    }

    internal void RebuildSettingOptions()
    {
        var settings = dependencies.GetSettings();
        ShowLaunchCheckCard = settings.ShowLaunchCheckCard;
        ShowLaunchCommunityCard = settings.ShowLaunchCommunityCard;
        IsLaunchCommunityExpanded = settings.IsLaunchCommunityExpanded;
        SelectedLanguage = null;
        LanguageOptions.Clear();
        LanguageOptions.Add(new(UiLanguage.FollowSystem, dependencies.Loc()["FollowSystem"]));
        LanguageOptions.Add(new(UiLanguage.SimplifiedChinese, dependencies.Loc()["SimplifiedChinese"]));
        LanguageOptions.Add(new(UiLanguage.English, dependencies.Loc()["English"]));
        ThemeOptions.Clear();
        ThemeOptions.Add(new(UiTheme.System, dependencies.Loc()["System"]));
        ThemeOptions.Add(new(UiTheme.Light, dependencies.Loc()["Light"]));
        ThemeOptions.Add(new(UiTheme.Dark, dependencies.Loc()["Dark"]));
        ThemeOptions.Add(new(UiTheme.Amethyst, dependencies.Loc()["ThemeAmethyst"]));
        foreach (var game in GameDefinition.All)
        {
            var name = dependencies.Loc()[$"Theme{game.Id}"];
            ThemeOptions.Add(new(game.Id == GameId.HollowKnight ? UiTheme.HollowKnight : UiTheme.Silksong, name));
            foreach (var style in GameMenuStyle.Additional.Where(style => style.Game == game.Id))
                ThemeOptions.Add(new(style.Theme, dependencies.Loc()[$"Theme{style.Theme}"], name));
        }
        ThemeOptions.Add(new(UiTheme.SeaOfSorrow, dependencies.Loc()["ThemeSeaOfSorrow"], dependencies.Loc()["ThemeSilksong"]));
        MotionOptions.Clear();
        MotionOptions.Add(new(UiMotionPreference.FollowSystem, dependencies.Loc()["MotionFollowSystem"]));
        MotionOptions.Add(new(UiMotionPreference.Reduced, dependencies.Loc()["MotionReduced"]));
        MotionOptions.Add(new(UiMotionPreference.Off, dependencies.Loc()["MotionOff"]));
        SelectedLanguage = LanguageOptions.First(option => option.Value == settings.Language);
        SelectedTheme = ThemeOptions.First(option => option.Value == settings.Theme);
        SelectedMotionPreference = MotionOptions.First(option => option.Value == settings.MotionPreference);
        RebuildAccentColorOptions();
        OnPropertyChanged(nameof(AccentColor));
        OnPropertyChanged(nameof(HasCustomAccent));
        RebuildBackgroundScopeOptions();
        GitHubRouteOptions.Clear();
        GitHubRouteOptions.Add(new(GitHubDownloadRoute.Auto, dependencies.Loc()["GitHubAuto"]));
        GitHubRouteOptions.Add(new(GitHubDownloadRoute.Direct, dependencies.Loc()["GitHubDirect"]));
        GitHubRouteOptions.Add(new(GitHubDownloadRoute.GhProxyOrg, dependencies.Loc()["GitHubGhProxyOrg"]));
        GitHubRouteOptions.Add(new(GitHubDownloadRoute.Mirror, dependencies.Loc()["GitHubMirror"]));
        GitHubRouteOptions.Add(new(GitHubDownloadRoute.GhProxyNet, dependencies.Loc()["GitHubGhProxyNet"]));
        GitHubRouteOptions.Add(new(GitHubDownloadRoute.GhFastTop, dependencies.Loc()["GitHubGhFastTop"]));
        SelectedGitHubRoute = GitHubRouteOptions.First(option => option.Value == settings.GitHubDownloadRoute);
        dependencies.RebuildPresetModeOptions();
    }

    internal void RebuildCustomModLinksOptions()
    {
        var settings = dependencies.GetSettings();
        var selectedBuild = settings.CustomModLinks?.BuildId;
        var selectedLoader = settings.CustomModLinks?.LoaderId;
        CustomModLinksBuildOptions.Clear();
        foreach (var build in dependencies.GetCatalog().Builds
                     .OrderBy(build => build.DisplayVersion, StringComparer.OrdinalIgnoreCase))
        {
            CustomModLinksBuildOptions.Add(new(build.Id, build.DisplayVersion));
        }
        CustomModLinksLoaderOptions.Clear();
        foreach (var loader in dependencies.GetCatalog().Loaders
                     .Where(loader => loader.Id.StartsWith("modding-api-", StringComparison.OrdinalIgnoreCase))
                     .OrderBy(loader => loader.Name, StringComparer.OrdinalIgnoreCase))
        {
            CustomModLinksLoaderOptions.Add(new(loader.Id, $"{loader.Name} {loader.Version}"));
        }
        SelectedCustomModLinksBuild = CustomModLinksBuildOptions.FirstOrDefault(option =>
            string.Equals(option.Value, selectedBuild, StringComparison.OrdinalIgnoreCase));
        SelectedCustomModLinksLoader = CustomModLinksLoaderOptions.FirstOrDefault(option =>
            string.Equals(option.Value, selectedLoader, StringComparison.OrdinalIgnoreCase));
    }

    private void RebuildAccentColorOptions()
    {
        var names = new[]
        {
            dependencies.Loc()["AccentBlue"],
            dependencies.Loc()["AccentIndigo"],
            dependencies.Loc()["AccentCrystalPurple"],
            dependencies.Loc()["AccentRose"],
            dependencies.Loc()["AccentOrange"],
            dependencies.Loc()["AccentGreen"],
            dependencies.Loc()["AccentCyan"]
        };
        var selected = AccentColor;
        AccentColorOptions.Clear();
        for (var index = 0; index < AccentColorPalette.Presets.Count; index++)
        {
            var hex = AccentColorPalette.Presets[index];
            AccentColorOptions.Add(new(
                names[index],
                hex,
                isCustom: false,
                string.Equals(hex, selected, StringComparison.Ordinal)));
        }

        AccentColorOptions.Add(new(
            dependencies.Loc()["AccentCustom"],
            selected,
            isCustom: true,
            HasCustomAccent && !AccentColorPalette.Presets.Contains(selected, StringComparer.Ordinal)));
    }

    private void UpdateAccentColorSelection(string accentColor, bool selectCustom = true)
    {
        var isPreset = AccentColorPalette.Presets.Contains(accentColor, StringComparer.Ordinal);
        foreach (var option in AccentColorOptions)
        {
            option.UpdateCustomColor(accentColor);
            option.IsSelected = option.IsCustom
                ? selectCustom && !isPreset
                : string.Equals(option.Hex, accentColor, StringComparison.Ordinal);
        }
    }

    internal void PreviewAccentColor(string accentColor)
    {
        var normalized = AccentColorPalette.Normalize(accentColor);
        GameThemeResources.Apply(dependencies.GetSettings().Theme, normalized);
        UpdateAccentColorSelection(normalized);
    }

    internal void SetAccentColor(string accentColor)
    {
        var normalized = AccentColorPalette.Normalize(accentColor);
        PreviewAccentColor(normalized);
        if (HasCustomAccent && string.Equals(dependencies.GetSettings().AccentColor, normalized, StringComparison.Ordinal))
        {
            return;
        }

        dependencies.SetSettings(dependencies.GetSettings() with { AccentColor = normalized, UseCustomAccent = true });
        OnPropertyChanged(nameof(AccentColor));
        OnPropertyChanged(nameof(HasCustomAccent));
        dependencies.QueueSettingsSave();
    }

    internal void RestoreAccentColor()
    {
        GameThemeResources.Apply(dependencies.GetSettings().Theme, AccentColor);
        UpdateAccentColorSelection(AccentColor, HasCustomAccent);
    }

    [RelayCommand]
    private void UseThemeAccent()
    {
        dependencies.SetSettings(dependencies.GetSettings() with { UseCustomAccent = false });
        RestoreAccentColor();
        OnPropertyChanged(nameof(AccentColor));
        OnPropertyChanged(nameof(HasCustomAccent));
        dependencies.QueueSettingsSave();
    }

    partial void OnSelectedLanguageChanged(SettingOption<UiLanguage>? value)
    {
        if (value is null || value.Value == dependencies.GetSettings().Language)
        {
            return;
        }
        dependencies.SetSettings(dependencies.GetSettings() with { Language = value.Value });
        dependencies.ApplyLanguage(value.Value);
        dependencies.QueueSettingsSave();
    }

    partial void OnSelectedThemeChanged(ThemeOption? value)
    {
        if (value is null || value.Value == dependencies.GetSettings().Theme)
        {
            return;
        }
        dependencies.SetSettings(dependencies.GetSettings() with { Theme = value.Value });
        dependencies.ApplyTheme(value.Value, AccentColor);
        UpdateAccentColorSelection(AccentColor, HasCustomAccent);
        OnPropertyChanged(nameof(AccentColor));
        RefreshGameMenu();
        dependencies.QueueSettingsSave();
    }

    partial void OnSelectedMotionPreferenceChanged(SettingOption<UiMotionPreference>? value)
    {
        if (value is null || value.Value == dependencies.GetSettings().MotionPreference)
        {
            return;
        }
        dependencies.SetSettings(dependencies.GetSettings() with { MotionPreference = value.Value });
        OnPropertyChanged(nameof(EffectiveMotionPreference));
        dependencies.QueueSettingsSave();
    }

    partial void OnSelectedGitHubRouteChanged(SettingOption<GitHubDownloadRoute>? value)
    {
        if (value is null || value.Value == dependencies.GetSettings().GitHubDownloadRoute)
        {
            return;
        }
        dependencies.SetSettings(dependencies.GetSettings() with { GitHubDownloadRoute = value.Value });
        dependencies.QueueSettingsSave();
        if (value.Value == GitHubDownloadRoute.Auto && !dependencies.GetSettings().OfflineMode && !IsTestingGitHubLatency)
        {
            _ = TestGitHubLatencyCommand.ExecuteAsync(null);
        }
    }

    private static bool IsExpectedSettingsException(Exception exception) =>
        exception is IOException or UnauthorizedAccessException;
}
