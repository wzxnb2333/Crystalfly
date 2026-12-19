using Crystalfly.Core.Thunderstore;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Crystalfly.App.Downloads;
using Crystalfly.App.Services;
using Crystalfly.App.Theming;
using Crystalfly.App.Updates;
using Crystalfly.App.Runtime;
using Crystalfly.App.ViewModels.DependencyGraph;
using Crystalfly.App.ViewModels.Dialogs;
using Crystalfly.Core.Catalog;
using Crystalfly.Core.Configuration;
using Crystalfly.Core.Instances;
using Crystalfly.Core.Loaders;
using Crystalfly.Core.LocalLow;
using Crystalfly.Core.Networking;
using Crystalfly.Core.Logs;
using Crystalfly.Core.Models;
using Crystalfly.Core.Mods;
using Crystalfly.Core.Runtime;
using Crystalfly.Core.Serialization;
using Crystalfly.Core.Snapshots;
using Crystalfly.Core.Speedrun;
using Crystalfly.Core.Transactions;
using Crystalfly.Steam.Authentication;
using Crystalfly.Steam.Downloads;
using Crystalfly.Steam.Security;
using QRCoder;
using Semi.Avalonia;
using Ursa.Themes.Semi;

namespace Crystalfly.App.ViewModels;

public partial class MainViewModel : ViewModelBase, IAsyncDisposable
{
    private static readonly TimeSpan SpeedrunProvisioningTimeout = TimeSpan.FromSeconds(90);
    private readonly HttpClient metadataHttpClient;
    private readonly HttpClient directMetadataHttpClient;
    private readonly HttpClient packageHttpClient;
    private readonly NetworkPolicy networkPolicy;
    private readonly SystemProxyService systemProxy;
    private readonly CrystalflyPaths paths;
    private readonly string settingsPath;
    private readonly IReadOnlyList<GameBuild> embeddedBuilds;
    private GameCatalog catalog;
    private ModTranslationCatalog modTranslations;
    private ModActivityCatalog modActivityCatalog;
    private readonly DpapiRefreshTokenStore tokenStore;
    private readonly DpapiCredentialStore credentialStore;
    private Func<string, string, bool, Task<string?>>? guardCodePrompt;
    private Func<Task<bool?>>? deviceConfirmationPrompt;
    private Func<string, string, string, Task<bool>>? externalContentConfirmPrompt;
    private Func<IReadOnlyList<ModManifest>, string, Task<ModManifest?>>? catalogMatchPrompt;
    private string? adoptPromptedForInstance;
    private readonly SemaphoreSlim settingsSaveLock = new(1, 1);
    private readonly SemaphoreSlim steamConnectionGate = new(1, 1);
    private readonly SemaphoreSlim runtimePatchesConfigurationSaveLock = new(1, 1);
    private readonly CancellationTokenSource lifetimeCancellation = new();
    private readonly object settingsSaveQueueLock = new();
    private readonly object steamReconnectQueueLock = new();
    private readonly object disposeLock = new();
    private readonly Func<Task>? launchOverride;
    private readonly Func<ProcessStartInfo, Process?>? startGameProcess;
    private readonly SteamDesktopClient steamDesktop;
    private bool requiresSteamDesktop;
    private readonly Func<CancellationToken, Task>? downloadOverride;
    private readonly Func<Task>? disposeSteamOverride;
    private readonly Func<CancellationToken, Task<RefreshTokenCredential>>? qrSignInOverride;
    private readonly Func<string, string, CancellationToken, Task<RefreshTokenCredential>>? passwordSignInOverride;
    private readonly Func<bool>? steamLoggedOnOverride;
    private readonly Func<bool> isGameProcessRunning;
    private readonly Func<CancellationToken, Task<GitHubRouteLatencyTestResult>>? githubLatencyTestOverride;
    private readonly Func<ModManifest, CancellationToken, Task<ModContentLoadResult>>? modContentLoadOverride;
    private readonly Func<
        CrystalflySettings,
        bool,
        CancellationToken,
        Task<ApplicationUpdateCheckResult>>? applicationUpdateCheckOverride;
    private readonly Func<
        InstanceRecord,
        Func<CancellationToken, ValueTask<InstanceDeletionConditions>>,
        CancellationToken,
        Task<InstanceDeletionResult>>? instanceDeletionOverride;
    private readonly GitHubRouteLatencyService githubLatencyService;
    private Task githubLatencyRefreshTask = Task.CompletedTask;
    private readonly GitHubRoutePreference githubRoutePreference;
    private readonly IProtocolRegistrationService protocolRegistrationService;
    private readonly bool autoRequestGameDirectoryDiscovery;
    private IReadOnlyList<(InstanceRecord Record, LoaderState LoaderState, InstalledPackageReceipt? LoaderReceipt, int ModCount)>? lastInstanceProjection;
    private string? speedrunReminderLocalizationKey;
    private string? speedrunReminderSuffix;
    private bool speedrunReminderVisible = true;
    private string? speedrunReminderTrackedStatus;
    private string? loaderVerificationLocalizationKey;
    private string? loaderVerificationTrackedStatus;
    private bool suppressInstanceDetailsReload;
    private PresetApplyPlan? lastPresetApplyPlan;
    private CrystalflySettings settings = new();
    private Task settingsSaveQueue = Task.CompletedTask;
    private bool settingsSavesClosed;
    private Task steamOfflineTransitionTask = Task.CompletedTask;
    private Task updateCleanupTask = Task.CompletedTask;
    private CatalogPackageQueueExecutor? catalogPackageQueueExecutor;
    private SteamDownloadQueueExecutor? steamDownloadQueueExecutor;
    private Task? initializationTask;
    private Task? disposeTask;
    private readonly ProtocolService protocolService;
    private SteamAuthenticationSession? steamSession;
    private CancellationTokenSource? steamSignInCancellation;
    private int steamQrChallengeReceived;
    private int steamQrRestartPending;
    private CancellationTokenSource? downloadCancellation;
    private readonly HashSet<string> runningInstancePaths = new(StringComparer.OrdinalIgnoreCase);
    private Bitmap? qrCodeImage;
    private long detailsLoadGeneration;
    private CancellationTokenSource? detailsLoadCancellation;
    private Task detailsLoadTask = Task.CompletedTask;
    private Task externalContentAdoptionTask = Task.CompletedTask;
    private Task catalogRefreshTask = Task.CompletedTask;
    private Task steamReconnectTask = Task.CompletedTask;
    private long selectedModContentLoadGeneration;
    private bool loadingRuntimePatchesConfiguration;
    private bool selectingVerificationCard;
    private long runtimePatchesConfigurationGeneration;
    private CancellationTokenSource? selectedModContentLoadCancellation;
    private Task selectedModContentLoadTask = Task.CompletedTask;
    private OfficialCatalogLoadResult? officialCatalogResult;
    private CustomModLinksLoadResult? customModLinksResult;
    private string? customModLinksError;
    private ModTranslationLoadResult? modTranslationResult;
    private ModActivityLoadResult? modActivityResult;
    private MarketModItemViewModel? selectedMarketModDisplay;
    private Func<CancellationToken, Task<GameCatalog>> catalogLoader;
    private Func<Task> steamReconnect;
    private readonly string? sharedLocalLowPathOverride;
    private int instanceRefreshVersion;
    private Func<
        string,
        GameCatalog,
        CancellationToken,
        Task<IReadOnlyList<InstanceRecord>>>? instanceDiscovery = null;
    private LoaderInspection currentLoaderInspection = new()
    {
        State = LoaderState.Vanilla,
        Ownership = LoaderOwnership.None
    };

    public MainViewModel(string? applicationDataRoot = null)
        : this(applicationDataRoot, null, null, null)
    {
    }

    internal MainViewModel(
        string? applicationDataRoot,
        Func<Task>? launchOverride = null,
        Func<CancellationToken, Task>? downloadOverride = null,
        Func<Task>? disposeSteamOverride = null,
        Func<CancellationToken, Task<RefreshTokenCredential>>? qrSignInOverride = null,
        Func<string, string, CancellationToken, Task<RefreshTokenCredential>>? passwordSignInOverride = null,
        DownloadQueueService? downloadQueueOverride = null,
        Func<bool>? steamLoggedOnOverride = null,
        Func<CancellationToken, Task<GitHubRouteLatencyTestResult>>? githubLatencyTestOverride = null,
        Func<
            InstanceRecord,
            Func<CancellationToken, ValueTask<InstanceDeletionConditions>>,
            CancellationToken,
            Task<InstanceDeletionResult>>? instanceDeletionOverride = null,
        Func<ModManifest, CancellationToken, Task<ModContentLoadResult>>? modContentLoadOverride = null,
        Func<
            CrystalflySettings,
            bool,
            CancellationToken,
            Task<ApplicationUpdateCheckResult>>? applicationUpdateCheckOverride = null,
        IProtocolRegistrationService? protocolRegistrationService = null,
        Func<bool>? gameProcessRunningOverride = null,
        SpeedrunComClient? speedrunComClientOverride = null,
        SystemProxyService? systemProxyOverride = null,
        HttpClient? packageHttpClientOverride = null,
        string? sharedLocalLowPathOverride = null,
        Func<ProcessStartInfo, Process?>? startGameProcessOverride = null,
        Crystalfly.Core.Diagnostics.IErrorReporter? errorReporterOverride = null,
        Action<string>? openLiveSplitOverride = null,
        bool? discoverDirectoriesOnStartup = null,
        SteamDesktopClient? steamDesktopOverride = null)
    {
        openLiveSplitFile = openLiveSplitOverride ?? (path =>
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose());
        errorReporter = errorReporterOverride ?? Crystalfly.App.Diagnostics.ErrorReportingRuntime.Reporter;
        diagnostics = errorReporter as Crystalfly.App.Diagnostics.ErrorReportingService;
        startGameProcess = startGameProcessOverride;
        this.sharedLocalLowPathOverride = sharedLocalLowPathOverride;
        this.launchOverride = launchOverride;
        this.downloadOverride = downloadOverride;
        this.disposeSteamOverride = disposeSteamOverride;
        this.qrSignInOverride = qrSignInOverride;
        this.passwordSignInOverride = passwordSignInOverride;
        this.steamLoggedOnOverride = steamLoggedOnOverride;
        isGameProcessRunning = gameProcessRunningOverride
            ?? (() => new SystemHollowKnightProcessProbe(SelectedGame.ProcessName).IsRunning());
        this.githubLatencyTestOverride = githubLatencyTestOverride;
        this.modContentLoadOverride = modContentLoadOverride;
        this.instanceDeletionOverride = instanceDeletionOverride;
        this.applicationUpdateCheckOverride = applicationUpdateCheckOverride;
        this.protocolRegistrationService = protocolRegistrationService
            ?? new WindowsProtocolRegistrationService();
        autoRequestGameDirectoryDiscovery = discoverDirectoriesOnStartup ?? (applicationDataRoot is null);
        paths = applicationDataRoot is null
            ? CrystalflyPaths.Resolve(
                AppContext.BaseDirectory,
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData))
            : new CrystalflyPaths(Path.GetFullPath(applicationDataRoot), IsPortable: false);
        settingsPath = Path.Combine(paths.ApplicationDataRoot, "settings.json");
        tokenStore = new DpapiRefreshTokenStore(Path.Combine(paths.ApplicationDataRoot, "steam-token.dat"));
        credentialStore = new DpapiCredentialStore(Path.Combine(paths.ApplicationDataRoot, "steam-credentials.dat"));
        catalog = EmbeddedCatalog.Load();
        embeddedBuilds = catalog.Builds.ToArray();
        steamDesktop = steamDesktopOverride ?? SteamDesktopClient.ForHollowKnight(embeddedBuilds);
        catalogLoader = LoadCatalogAsync;
        steamReconnect = TryReconnectSteamAsync;
        modTranslations = EmbeddedModTranslationCatalog.Load();
        modActivityCatalog = EmbeddedModActivityCatalog.Load();
        networkPolicy = new NetworkPolicy();
        systemProxy = systemProxyOverride ?? new SystemProxyService();
        githubRoutePreference = new GitHubRoutePreference();
        metadataHttpClient = new HttpClient(new GitHubDownloadRouteHandler(
            () => settings.GitHubDownloadRoute,
            networkPolicy,
            CreateSystemProxyHandler(),
            githubRoutePreference)
        {
            // Four attempts can use at most 10 s of the 15 s metadata budget before the last route.
            AttemptTimeout = TimeSpan.FromSeconds(2.5)
        }) { Timeout = TimeSpan.FromSeconds(15) };
        directMetadataHttpClient = new HttpClient(new NetworkPolicyHandler(
            networkPolicy,
            CreateSystemProxyHandler())) { Timeout = TimeSpan.FromSeconds(15) };
        speedrunComClient = speedrunComClientOverride ?? new SpeedrunComClient(
            directMetadataHttpClient,
            Path.Combine(paths.ApplicationDataRoot, "speedrun-cache"),
            networkPolicy);
        packageHttpClient = packageHttpClientOverride ?? new HttpClient(new GitHubDownloadRouteHandler(
            () => settings.GitHubDownloadRoute,
            networkPolicy,
            CreateSystemProxyHandler(),
            githubRoutePreference)) { Timeout = TimeSpan.FromMinutes(30) };
        githubLatencyService = new GitHubRouteLatencyService(
            networkPolicy,
            CreateSystemProxyHandler(),
            null,
            null,
            githubRoutePreference);
        Loc = new LocalizationViewModel();
        Leaderboard = new SpeedrunLeaderboardViewModel(speedrunComClient, Loc, lifetimeCancellation.Token);
        inspectionProgress.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(LoadingProgress.Detail) && IsInstanceInspectionPending)
                OnPropertyChanged(nameof(LaunchReadinessHint));
        };
        SpeedrunCommunityLinks = new SpeedrunCommunityLinksViewModel(SaveSpeedrunCommunityLinksAsync);
        SteamNetworkStatus = FormatSteamNetworkStatus(systemProxy.Current);
        systemProxy.Changed += OnSystemProxyChanged;
        var downloadQueue = downloadQueueOverride ?? CreateDownloadQueue();
        Instances = new InstancesViewModel(new InstancesDependencies(
            Loc: () => Loc,
            GetSettings: () => settings,
            SetSettings: SetInstanceSettings,
            QueueSettingsSave: () => _ = QueueSettingsSave(),
            RefreshInstances: () => RefreshAsync(),
            RefreshInstancesQuietly: () => RefreshInstancesAsync(showBusy: false),
            GetCanNavigate: () => CanNavigate,
            GetIsBusy: () => IsBusy,
            SetIsBusy: value => IsBusy = value,
            Loading: Loading,
            IsMutationBlocked: IsMutationBlocked,
            RunCoordinated: (id, operation, token) => instanceOperationCoordinator.RunAsync(id, operation, token),
            EvaluateDeletionConditions: EvaluateInstanceDeletionConditionsAsync,
            InstanceDeletionOverride: instanceDeletionOverride,
            IsVanillaInstanceAsync: async record =>
                await CreateLoaderManager(record).GetStateAsync() == LoaderState.Vanilla
                && (await CreateModManager(record).GetInstalledAsync()).Count == 0,
            GetVersionDataRoot: root => paths.GetVersionDataRoot(root, SelectedGameId),
            GetVersionRoot: () => VersionRoot,
            SetVersionRoot: value => VersionRoot = value,
            GetCatalog: () => catalog,
            GetSelectedInstance: () => SelectedInstance,
            SetSelectedInstance: value => SelectedInstance = value,
            GetSelectedSpeedrunInstance: () => SelectedSpeedrunInstance,
            SetSelectedSpeedrunInstance: value => SelectedSpeedrunInstance = value,
            SetErrorMessage: message => ErrorMessage = message,
            GetErrorMessage: () => ErrorMessage,
            SetStatusMessage: message => StatusMessage = message,
            SetCurrentPage: value => CurrentPage = value,
            SetCurrentManageTab: value => CurrentManageTab = value,
            GetCloneInstanceName: () => CloneInstanceName,
            SetCloneInstanceName: value => CloneInstanceName = value,
            DiscoverInstances: (root, catalog, token) => instanceDiscovery?.Invoke(root, catalog, token)
                ?? InstanceImportService.DiscoverAsync(root, catalog, SelectedGameId, token),
            GetSearchText: () => SearchText,
            HasBlockingDownloadForPath: path => downloadQueue.Groups.Any(group =>
                string.Equals(
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(group.TargetInstanceRoot)),
                    path,
                    StringComparison.OrdinalIgnoreCase)
                && group.State is DownloadQueueGroupState.Pending
                    or DownloadQueueGroupState.Running
                    or DownloadQueueGroupState.Failed
                    or DownloadQueueGroupState.WaitingForNetwork),
            NotifyOperationCompleted: NotifyOperationCompleted,
            AutoRequestGameDirectoryDiscovery: autoRequestGameDirectoryDiscovery,
            LifetimeCancellation: lifetimeCancellation.Token,
            IsStoragePageVisible: () => CurrentPage == "Versions",
            InstanceDeleted: ForgetDeletedInstance));
        Instances.PropertyChanged += (_, eventArgs) =>
        {
            OnPropertyChanged(eventArgs.PropertyName);
            NotifyOnboardingStateChanged();
        };
        Instances.ToastRequested += message => NotifyToast(message);
        Settings = new SettingsViewModel(new SettingsDependencies(
            Loc: () => Loc,
            GetSettings: () => settings,
            SetSettings: value => settings = value,
            QueueSettingsSave: () => _ = QueueSettingsSave(),
            SaveSettingsImmediately: SaveSettingsWithLockAsync,
            FlushSettingsSavesAsync: FlushSettingsSavesAsync,
            ApplyLanguage: ApplyLanguage,
            ApplyTheme: ApplyTheme,
            GetCatalog: () => catalog,
            LoadCatalog: async cancellationToken =>
            {
                catalog = await LoadCatalogAsync(cancellationToken);
                return catalog;
            },
            RefreshAfterCatalogChange: async () =>
            {
                RebuildMarketCatalog();
                if (Directory.Exists(VersionRoot))
                {
                    await RefreshAsync();
                }
            },
            RebuildModStatusOptions: () => ModManagement!.RebuildStatusOptions(),
            RebuildMarketCatalog: RebuildMarketCatalog,
            RebuildInstalledModCatalogProjection: () => ModManagement!.RebuildCatalogProjection(),
            RefreshGameDirectoryLabels: () => Instances.RefreshGameDirectoryLabels(),
            NotifyPreflightLabels: NotifyPreflightLabels,
            RebuildPresetModeOptions: RebuildPresetModeOptions,
            NotifyOperationCompleted: NotifyOperationCompleted,
            TestGitHubLatency: githubLatencyTestOverride is null
                ? cancellationToken => githubLatencyService.TestAsync(
                    [
                        GitHubDownloadRoute.Direct,
                        GitHubDownloadRoute.GhProxyOrg,
                        GitHubDownloadRoute.Mirror,
                        GitHubDownloadRoute.GhProxyNet,
                        GitHubDownloadRoute.GhFastTop
                    ],
                    cancellationToken)
                : githubLatencyTestOverride,
            GetCanNavigate: () => CanNavigate,
            GetSelectedInstance: () => SelectedInstance,
            GetInstanceStateRoot: GetInstanceStateRoot,
            GetVersionRoot: () => VersionRoot,
            ApplicationDataRoot: paths.ApplicationDataRoot,
            SetErrorMessage: message => ErrorMessage = message,
            LifetimeCancellation: lifetimeCancellation.Token));
        Settings.PropertyChanged += (_, eventArgs) =>
        {
            OnPropertyChanged(eventArgs.PropertyName);
            if (eventArgs.PropertyName is nameof(SettingsViewModel.CurrentSettingsSection)
                or nameof(SettingsViewModel.IsUpdatesSettingsSection))
            {
                EnsureUpdatesReleaseNotesVisible();
            }
        };
        Settings.ToastRequested += message => NotifyToast(message);
        protocolService = new ProtocolService(
            () => Loc,
            () => SelectedInstance,
            () => Instances.Instances,
            () => catalog,
            () => IsBusy,
            () => IsGameRunning,
            () => DownloadCenter!.HasUnfinishedDownloads,
            lifetimeCancellation.Token);
        ModManagement = new ModManagementViewModel(new ModManagementDependencies(
            () => catalog,
            () => Loc,
            message => NotifyToast(message),
            lifetimeCancellation.Token,
            RunInstanceMutationAsync,
            CreateModManager,
            CreateLoaderManager,
            CreateModInstallService,
            ProjectMarketMod,
            ProjectMarketMod,
            ModOwnershipDisplay,
            ModHealthDisplay,
            message => ErrorMessage = message,
            () => SelectedInstance?.Record,
            EnqueueModDependencyRepairAsync,
            Loading.Step));
        DependencyGraph = new DependencyGraphViewModel(new DependencyGraphDependencies(
            () => Loc,
            ProjectMarketMod,
            GetInstalledModGraphLayoutPath,
            () => SelectedInstance?.Id,
            message => ErrorMessage = message));
        ModManagement.PropertyChanged += OnModManagementPropertyChanged;
        ModManagement.InstalledModsRefreshed += OnInstalledModsRefreshed;
        ModManagement.GraphVisibilityChanged += OnInstalledModGraphVisibilityChanged;
        DependencyGraph.NodeSelectedRequested += ModManagement.SelectModFromGraph;
        DependencyGraph.SelectionChangedRequested += ModManagement.SetGraphSelection;
        DependencyGraph.NodeToggleRequested += id => _ = ModManagement.ToggleInstalledModFromGraphAsync(id);
        DependencyGraph.NodeDeleteRequested += RequestInstalledModRemovalFromGraph;
        DownloadCenter = new DownloadCenterViewModel(new DownloadCenterDependencies(
            downloadQueue,
            Loc,
            message => NotifyToast(message),
            message => ErrorMessage = message,
            () => IsBusy,
            () => VersionRoot,
            () => SelectedInstance?.Id,
            id => SelectedInstance = Instances.Instances.FirstOrDefault(instance => instance.Id == id)
                ?? SelectedInstance,
            RefreshAsync,
            lifetimeCancellation.Token));
        DownloadCenter.PropertyChanged += OnDownloadCenterPropertyChanged;
        NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
    }

    private void OnDownloadCenterPropertyChanged(object? sender, PropertyChangedEventArgs eventArgs)
    {
        if (eventArgs.PropertyName == nameof(DownloadCenterViewModel.HasActiveDownloads))
        {
            OnPropertyChanged(nameof(ShowTitleBarDownloads));
        }
    }

    private bool IsSteamSessionLoggedOn() =>
        steamLoggedOnOverride?.Invoke() ?? steamSession?.IsLoggedOn == true;

    private void OnModManagementPropertyChanged(object? sender, PropertyChangedEventArgs eventArgs)
    {
        NotifyOnboardingStateChanged();
        if (eventArgs.PropertyName == nameof(ModManagementViewModel.SelectedModCount) && ModManagement.IsInstalledModGraphVisible)
            DependencyGraph.SetSelectedNodes(ModManagement.InstalledMods.Where(mod => mod.IsSelected).Select(mod => mod.Id));
        if (eventArgs.PropertyName == nameof(ModManagementViewModel.SelectedInstalledMod)
            && ModManagement.IsInstalledModGraphVisible)
        {
            DependencyGraph.SelectNode(ModManagement.SelectedInstalledMod?.Id);
        }
    }

    private void OnInstalledModsRefreshed()
    {
        if (ModManagement.IsInstalledModGraphVisible)
        {
            DependencyGraph.Rebuild(
                ModManagement.InstalledMods,
                ModManagement.SelectedInstalledMod?.Id,
                SelectedInstance?.Id);
        }
    }

    private void OnInstalledModGraphVisibilityChanged()
    {
        if (ModManagement.IsInstalledModGraphVisible)
        {
            OnInstalledModsRefreshed();
        }
    }

    public LocalizationViewModel Loc { get; private set; }

    public SpeedrunCommunityLinksViewModel SpeedrunCommunityLinks { get; }

    public SettingsViewModel Settings { get; }

    public ModManagementViewModel ModManagement { get; }

    public DependencyGraphViewModel DependencyGraph { get; }

    public DownloadCenterViewModel DownloadCenter { get; }

    public event Action? GraphModRemovalRequested;

    public InstancesViewModel Instances { get; }

    public ObservableCollection<SpeedrunTemplate> SpeedrunTemplates { get; } = [];

    public ObservableCollection<InstanceItemViewModel> SpeedrunSourceInstances { get; } = [];

    public ObservableCollection<LoaderManifest> AvailableLoaders { get; } = [];

    public ObservableCollection<ModManifest> MarketMods { get; } = new BatchObservableCollection<ModManifest>();

    public ObservableCollection<ModManifest> VisibleMarketMods { get; } = new BatchObservableCollection<ModManifest>();

    public ObservableCollection<MarketModItemViewModel> MarketDisplayMods { get; } = new BatchObservableCollection<MarketModItemViewModel>();

    public ObservableCollection<MarketModItemViewModel> VisibleMarketDisplayMods { get; } = new BatchObservableCollection<MarketModItemViewModel>();

    public ObservableCollection<SettingOption<string>> MarketBuildOptions { get; } = new BatchObservableCollection<SettingOption<string>>();

    public ObservableCollection<SettingOption<string>> MarketLoaderOptions { get; } = new BatchObservableCollection<SettingOption<string>>();

    public ObservableCollection<SettingOption<string>> MarketSourceOptions { get; } = new BatchObservableCollection<SettingOption<string>>();

    public ObservableCollection<SettingOption<string>> MarketTagOptions { get; } = new BatchObservableCollection<SettingOption<string>>();

    public ObservableCollection<SettingOption<MarketActivityFilter>> MarketActivityOptions { get; } = new BatchObservableCollection<SettingOption<MarketActivityFilter>>();

    public ObservableCollection<MarketInstallTargetViewModel> MarketInstallTargets { get; } = new BatchObservableCollection<MarketInstallTargetViewModel>();

    public ObservableCollection<InstanceLogFile> InstanceLogs { get; } = new BatchObservableCollection<InstanceLogFile>();

    public ObservableCollection<NamedSnapshot> Snapshots { get; } = new BatchObservableCollection<NamedSnapshot>();

    public ObservableCollection<DownloadBuildOption> DownloadBuilds { get; } = [];

    public ObservableCollection<DownloadBuildOption> VisibleDownloadBuilds { get; } = new BatchObservableCollection<DownloadBuildOption>();

    public bool HasInstance => SelectedInstance is not null;

    public bool IsOnboardingCompleted => settings.OnboardingCompleted;

    public bool ShouldShowLaunchOnboarding => !IsOnboardingCompleted;

    private IReadOnlyList<OnboardingTaskItemViewModel>? cachedOnboardingTasks;

    public IReadOnlyList<OnboardingTaskItemViewModel> OnboardingTasks =>
        cachedOnboardingTasks ??= BuildOnboardingTasks();

    public OnboardingTaskItemViewModel? OnboardingNextTask =>
        OnboardingTasks.FirstOrDefault(task => !task.IsDone) ?? OnboardingTasks.LastOrDefault();

    public string OnboardingNextTaskTitle => OnboardingNextTask?.Title ?? Loc["OnboardingSection"];

    public string OnboardingNextTaskDescription =>
        OnboardingNextTask?.Description ?? Loc["OnboardingSectionHint"];

    public string OnboardingProgressText
    {
        get
        {
            var tasks = OnboardingTasks;
            return string.Format(
                CultureInfo.CurrentUICulture,
                Loc["OnboardingProgressFormat"],
                tasks.Count(task => task.IsDone),
                tasks.Count);
        }
    }

    public bool HasOnboardingAction => OnboardingNextTask?.HasAction == true;

    public string OnboardingNextActionText =>
        OnboardingNextTask?.ActionText ?? Loc["OnboardingReopen"];

    public bool IsWorkspaceEnabled => !IsBusy && !IsExternalCommandRunning;

    public bool CanNavigate => IsWorkspaceEnabled && !IsSwitchingGame;

    public bool CanCloneInstance => CanNavigate && !string.IsNullOrWhiteSpace(CloneInstanceName);

    public bool HasModDependencyProblems => ModManagement.InstalledMods.Count > 0
        && LaunchPreflight.Issues.Any(LaunchDependencyRepair.IsRequiredModIssue);
    public bool HasModLoaderMismatch => LaunchPreflight.Issues.Any(issue => issue.Code == LaunchIssueCode.ModLoaderMismatch);

    public bool HasLaunchIssues => LaunchIssueCount > 0;

    public int LaunchIssueCount => LaunchPreflight.Issues.Count(issue =>
        issue.Code != LaunchIssueCode.LoaderCompatibilityUnverified || !issue.IsAcknowledged);

    public string LaunchIssueCountText => string.Format(
        CultureInfo.CurrentUICulture,
        Loc["LaunchIssueCountFormat"],
        LaunchIssueCount);

    public bool IsSelectedInstanceRunning => SelectedInstance is { } selected
        && (runningInstancePaths.Contains(selected.RootPath)
            || LaunchPreflight.Issues.Any(issue => issue.Code == LaunchIssueCode.GameAlreadyRunning));

    public bool CanLaunch => HasInstance && CanNavigate && !IsSelectedInstanceRunning && LaunchPreflight.IsReady;

    public bool CanAttemptLaunch => HasInstance
        && !IsSelectedInstanceRunning
        && CanNavigate
        && !IsLoadingInstanceDetails
        && LaunchPreflight.CanAttemptLaunch;

    public string GameFilesStatus => LaunchPreflight.GameFilesReady ? Loc["Complete"] : Loc["Missing"];

    public string LoaderPreflightStatus => LaunchPreflight.LoaderReady ? Loc["NoConflicts"] : Loc["NeedsRepair"];

    public string ModDependencyStatus => LaunchPreflight.DependenciesReady ? Loc["NoConflicts"] : Loc["DependencyProblem"];

    public string SaveIsolationStatus => LaunchPreflight.SaveIsolationReady ? Loc["Mounted"] : Loc["NeedsAttention"];

    public string LaunchReadinessTitle => IsInstanceInspectionPending ? Loc["StatusChecking"] : !HasInstance
        ? Loc["NoInstance"]
        : IsSelectedInstanceRunning ? Loc["QueueStateRunning"]
        : LaunchPreflight.IsReady ? Loc["Ready"] : Loc["NeedsAttention"];

    public string LaunchReadinessHint => IsInstanceInspectionPending ? inspectionProgress.Detail : !HasInstance
        ? Loc["ChooseRoot"]
        : IsSelectedInstanceRunning ? Loc["InstanceAlreadyRunning"]
        : LaunchPreflight.IsReady ? Loc["ReadyHint"] : Loc["LaunchForceable"];

    public string OfficialModCatalogStatus => settings.CustomModLinks is not null
        ? customModLinksResult?.Status switch
        {
            CustomModLinksLoadStatus.Remote => Loc["CustomModLinksRemote"],
            CustomModLinksLoadStatus.Cached => Loc["CustomModLinksCached"],
            _ => Loc["CustomModLinksFailed"]
        }
        : officialCatalogResult?.Status switch
    {
        OfficialCatalogLoadStatus.Remote => Loc["CatalogRemote"],
        OfficialCatalogLoadStatus.Cached => Loc["CatalogCached"],
        _ => Loc["CatalogFailed"]
    };

    public string OfficialModCatalogSummary => settings.CustomModLinks is not null
        ? customModLinksResult is null
            ? Loc["UnverifiedSource"]
            : string.Format(
                Loc["CustomCatalogSummaryFormat"],
                settings.CustomModLinks.LoaderId,
                customModLinksResult.Catalog.Mods.Count,
                Loc["UnverifiedSource"])
        : officialCatalogResult is null
            ? string.Empty
            : string.Format(
                Loc["OfficialCatalogSummaryFormat"],
                officialCatalogResult.ApiVersion ?? "?",
                officialCatalogResult.ModCount);

    public string OfficialModCatalogError => settings.CustomModLinks is not null
        ? Loc.ErrorTextFor(customModLinksError ?? customModLinksResult?.Reason ?? string.Empty)
        : Loc.ErrorTextFor(officialCatalogResult?.Reason ?? string.Empty);

    public bool IsProtocolRegistered => protocolRegistrationService.IsRegistered(
        Path.Combine(AppContext.BaseDirectory, "Crystalfly.App.exe"));

    public string ProtocolRegistrationStatus => IsProtocolRegistered
        ? Loc["ProtocolRegistered"]
        : Loc["ProtocolNotRegistered"];

    public bool IsLaunchPage => CurrentPage == "Launch";

    public bool IsVersionsPage => CurrentPage == "Versions";

    public bool IsManagePage => CurrentPage == "Manage";

    public bool IsSpeedrunPage => CurrentPage == "Speedrun";

    public bool HasSelectedSpeedrunInstance => SelectedSpeedrunInstance is not null;

    public bool IsSelectedSpeedrunInstanceRunning => SelectedSpeedrunInstance is { } item
        && runningInstancePaths.Contains(item.RootPath);

    public bool IsSelectedSpeedrunLegacy => SelectedSpeedrunInstance?.Record.SpeedrunTemplateId is { } templateId
        && RuntimePatchesPolicy.IsLegacyTemplate(templateId);

    public bool IsSelectedSpeedrunCurrent => SelectedSpeedrunInstance?.Record.SpeedrunTemplateId is { } templateId
        && RuntimePatchesPolicy.IsCurrentTemplate(templateId);

    public string SelectedSpeedrunTechnicalStatus => SelectedSpeedrunInstance is null
        ? Loc["SpeedrunNoInstance"]
        : SelectedSpeedrunInstance.Record.GameId == GameId.Silksong
            ? Loc["SpeedrunCustomReady"]
            : IsSelectedSpeedrunLegacy
            ? Loc["SpeedrunTemplateExpired"]
            : IsSelectedSpeedrunCurrent
                ? Loc["SpeedrunTechnicalReady"]
                : Loc["SpeedrunNeedsRebuild"];

    public RuntimePatchesFeature SelectedSpeedrunSupportedFeatures =>
        SelectedSpeedrunInstance is null
            ? RuntimePatchesFeature.None
            : RuntimePatchesPolicy.GetSupportedFeatures(
                SelectedSpeedrunInstance.Record.BuildId,
                RuntimePatchesSaveStatesMode);

    public bool IsScreenShakeModifierAvailable =>
        SelectedSpeedrunSupportedFeatures.HasFlag(RuntimePatchesFeature.ScreenShakeModifier);

    public bool IsMiniSaveStatesAvailable =>
        !IsSelectedSpeedrunMultiSaveStates
        && SelectedSpeedrunSupportedFeatures.HasFlag(RuntimePatchesFeature.MiniSaveStates);

    public bool IsMiniSaveStatesToggleEnabled =>
        IsMiniSaveStatesAvailable
        && !string.Equals(
            SelectedSpeedrunInstance?.Record.BuildId,
            "1.5.78.11833",
            StringComparison.Ordinal);

    public bool IsSelectedSpeedrunMultiSaveStates =>
        RuntimePatchesSaveStatesMode == SpeedrunSaveStatesMode.Multi;

    public bool IsNoSaveStatesModeSelected
    {
        get => RuntimePatchesSaveStatesMode == SpeedrunSaveStatesMode.None;
        set
        {
            if (value)
            {
                RuntimePatchesSaveStatesMode = SpeedrunSaveStatesMode.None;
            }
        }
    }

    public bool IsMiniSaveStatesModeSelected
    {
        get => RuntimePatchesSaveStatesMode == SpeedrunSaveStatesMode.Mini;
        set
        {
            if (value)
            {
                RuntimePatchesSaveStatesMode = SpeedrunSaveStatesMode.Mini;
            }
        }
    }

    public bool IsMultiSaveStatesModeSelected
    {
        get => RuntimePatchesSaveStatesMode == SpeedrunSaveStatesMode.Multi;
        set
        {
            if (value)
            {
                RuntimePatchesSaveStatesMode = SpeedrunSaveStatesMode.Multi;
            }
        }
    }

    public bool IsMultiSaveStatesAvailable =>
        IsSelectedSpeedrunCurrent
        && string.Equals(SelectedSpeedrunInstance?.Record.BuildId, "1.5.78.11833", StringComparison.Ordinal);

    public bool IsFasterIntroSkipAvailable =>
        SelectedSpeedrunSupportedFeatures.HasFlag(RuntimePatchesFeature.FasterIntroSkip);

    public bool IsTextMasherAvailable =>
        SelectedSpeedrunSupportedFeatures.HasFlag(RuntimePatchesFeature.TextMasher);

    public bool IsRuntimePatchesConfigurationEditable =>
        IsSelectedSpeedrunCurrent && !IsGameRunning && !IsBusy && !loadingRuntimePatchesConfiguration;

    public bool IsDownloadsPage => CurrentPage == "Downloads";

    public bool IsSettingsPage => CurrentPage == "Settings";

    public bool IsGameVersionsDownloadSection => CurrentDownloadSection == "GameVersions";

    public bool IsModMarketDownloadSection => CurrentDownloadSection == "ModMarket";

    public bool IsDownloadQueueSection => CurrentDownloadSection == "DownloadQueue";

    public bool ShowTitleBarDownloads => DownloadCenter.HasActiveDownloads && !(IsDownloadsPage && IsDownloadQueueSection);

    public bool IsMarketList => SelectedMarketMod is null;

    public bool IsMarketDetail => SelectedMarketMod is not null;

    public MarketModItemViewModel? SelectedMarketModDisplay => selectedMarketModDisplay;

    public bool HasSelectedModReadme => !string.IsNullOrWhiteSpace(SelectedModReadmeMarkdown);

    public bool HasSelectedModReleaseNotes => !string.IsNullOrWhiteSpace(SelectedModReleaseNotesMarkdown);

    public bool HasSelectedModContentError => !string.IsNullOrWhiteSpace(SelectedModContentError);

    public bool HasSelectedMarketModInstallation => SelectedMarketInstalledMod is not null;

    public bool CanReinstallSelectedMarketMod => SelectedMarketInstalledMod?.CanReinstall == true;

    public bool CanAccessSelectedModGlobalSettings => SelectedMarketInstalledMod is not null
        && SelectedMarketMod is { SourceName: "HK ModLinks" } manifest
        && manifest.Id.StartsWith("hkmod:", StringComparison.OrdinalIgnoreCase);

    public bool HasSelectedModGlobalSettings => SelectedModGlobalSettingsFile is not null;

    public string SelectedModContentStatusText => IsLoadingSelectedModContent ? Loc["LoadingModDocument"] : SelectedModContentStatus switch
    {
        ModContentLoadStatus.Remote => Loc["ContentRemote"],
        ModContentLoadStatus.Cached => Loc["ContentCached"],
        _ => Loc["ContentUnavailable"]
    };

    public Bitmap? QrCodeImage
    {
        get => qrCodeImage;
        private set
        {
            var previous = qrCodeImage;
            if (SetProperty(ref qrCodeImage, value))
            {
                previous?.Dispose();
            }
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLaunchPage))]
    [NotifyPropertyChangedFor(nameof(IsVersionsPage))]
    [NotifyPropertyChangedFor(nameof(IsManagePage))]
    [NotifyPropertyChangedFor(nameof(IsSpeedrunPage))]
    [NotifyPropertyChangedFor(nameof(IsDownloadsPage))]
    [NotifyPropertyChangedFor(nameof(IsSettingsPage))]
    [NotifyPropertyChangedFor(nameof(ShowTitleBarDownloads))]
    public partial string CurrentPage { get; set; } = "Launch";

    [ObservableProperty]
    public partial string CurrentManageTab { get; set; } = "Overview";

    [ObservableProperty]
    public partial GameConfigViewModel? GameConfig { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsGameVersionsDownloadSection))]
    [NotifyPropertyChangedFor(nameof(IsModMarketDownloadSection))]
    [NotifyPropertyChangedFor(nameof(IsDownloadQueueSection))]
    [NotifyPropertyChangedFor(nameof(ShowTitleBarDownloads))]
    public partial string CurrentDownloadSection { get; set; } = "GameVersions";

    [ObservableProperty]
    public partial string VersionRoot { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SearchText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string MarketSearchText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial SettingOption<string>? SelectedMarketBuildOption { get; set; }

    [ObservableProperty]
    public partial SettingOption<string>? SelectedMarketLoaderOption { get; set; }

    [ObservableProperty]
    public partial SettingOption<string>? SelectedMarketSourceOption { get; set; }

    [ObservableProperty]
    public partial SettingOption<string>? SelectedMarketTagOption { get; set; }

    [ObservableProperty]
    public partial SettingOption<MarketActivityFilter>? SelectedMarketActivityOption { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCloneInstance))]
    public partial string CloneInstanceName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string StatusMessage { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string? ErrorMessage { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSwitchGame))]
    [NotifyCanExecuteChangedFor(nameof(ToggleGameCommand))]
    [NotifyPropertyChangedFor(nameof(CanNavigate))]
    [NotifyPropertyChangedFor(nameof(IsWorkspaceEnabled))]
    [NotifyPropertyChangedFor(nameof(CanCloneInstance))]
    [NotifyPropertyChangedFor(nameof(CanLaunch))]
    [NotifyPropertyChangedFor(nameof(CanAttemptLaunch))]
    [NotifyPropertyChangedFor(nameof(IsRuntimePatchesConfigurationEditable))]
    [NotifyPropertyChangedFor(nameof(CanCreateMenuSnapshot))]
    public partial bool IsBusy { get; set; }

    public LoadingProgress Loading { get; } = new();
    private readonly LoadingProgress inspectionProgress = new();

    partial void OnIsBusyChanged(bool value)
    {
        if (value && Loading.Title.Length == 0)
            Loading.Start(string.IsNullOrWhiteSpace(StatusMessage) || StatusMessage == Loc["StatusReady"]
                ? Loc["LoadingWait"] : StatusMessage, detail: SelectedGameName);
        if (!value)
        {
            Loading.Start(string.Empty);
            DownloadCenter?.NotifyBusyChanged();
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSwitchGame))]
    [NotifyCanExecuteChangedFor(nameof(ToggleGameCommand))]
    [NotifyPropertyChangedFor(nameof(CanNavigate))]
    [NotifyPropertyChangedFor(nameof(IsWorkspaceEnabled))]
    [NotifyPropertyChangedFor(nameof(CanCloneInstance))]
    [NotifyPropertyChangedFor(nameof(CanLaunch))]
    [NotifyPropertyChangedFor(nameof(CanAttemptLaunch))]
    public partial bool IsExternalCommandRunning { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanAttemptLaunch))]
    [NotifyPropertyChangedFor(nameof(IsInstanceInspectionPending))]
    [NotifyPropertyChangedFor(nameof(LaunchReadinessTitle))]
    [NotifyPropertyChangedFor(nameof(LaunchReadinessHint))]
    public partial bool IsLoadingInstanceDetails { get; set; }

    [ObservableProperty]
    public partial bool IsSteamLoggedIn { get; set; }

    partial void OnIsSteamLoggedInChanged(bool value)
    {
        if (value)
        {
            steamDownloadQueueExecutor?.NotifyLoginStateChanged();
        }
    }

    [ObservableProperty]
    public partial string SteamStatus { get; set; } = "";

    [ObservableProperty]
    public partial string SteamNetworkStatus { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SteamUsername { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SteamPassword { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsPasswordLoginVisible { get; set; }

    public Func<string, string, bool, Task<string?>>? GuardCodePrompt
    {
        get => guardCodePrompt;
        set => guardCodePrompt = value;
    }

    public Func<Task<bool?>>? DeviceConfirmationPrompt
    {
        get => deviceConfirmationPrompt;
        set => deviceConfirmationPrompt = value;
    }

    public Func<string, string, string, Task<bool>>? ExternalContentConfirmPrompt
    {
        get => externalContentConfirmPrompt;
        set => externalContentConfirmPrompt = value;
    }

    public Func<IReadOnlyList<ModManifest>, string, Task<ModManifest?>>? CatalogMatchPrompt
    {
        get => catalogMatchPrompt;
        set => catalogMatchPrompt = value;
    }

    public event Action? OnboardingRequested;

    [ObservableProperty]
    public partial DownloadBuildOption? SelectedDownloadBuild { get; set; }

    [ObservableProperty]
    public partial bool IsDownloading { get; set; }

    [ObservableProperty]
    public partial double DownloadProgress { get; set; }

    [ObservableProperty]
    public partial string DownloadStatus { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSwitchGame))]
    [NotifyCanExecuteChangedFor(nameof(ToggleGameCommand))]
    [NotifyPropertyChangedFor(nameof(CanNavigate))]
    [NotifyPropertyChangedFor(nameof(IsWorkspaceEnabled))]
    [NotifyPropertyChangedFor(nameof(CanCloneInstance))]
    [NotifyPropertyChangedFor(nameof(CanLaunch))]
    [NotifyPropertyChangedFor(nameof(CanAttemptLaunch))]
    [NotifyPropertyChangedFor(nameof(IsRuntimePatchesConfigurationEditable))]
    [NotifyPropertyChangedFor(nameof(CanCreateMenuSnapshot))]
    public partial bool IsGameRunning { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanOpenModFolder))]
    [NotifyPropertyChangedFor(nameof(OnboardingTasks))]
    [NotifyPropertyChangedFor(nameof(OnboardingNextTask))]
    [NotifyPropertyChangedFor(nameof(OnboardingNextTaskTitle))]
    [NotifyPropertyChangedFor(nameof(OnboardingNextTaskDescription))]
    [NotifyPropertyChangedFor(nameof(OnboardingProgressText))]
    [NotifyPropertyChangedFor(nameof(HasOnboardingAction))]
    [NotifyPropertyChangedFor(nameof(OnboardingNextActionText))]
    public partial LoaderState CurrentLoaderState { get; set; }

    public bool CanOpenModFolder => CurrentLoaderState is LoaderState.ModdingApi or LoaderState.BepInEx;

    [ObservableProperty]
    public partial LoaderManifest? SelectedLoader { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMarketList))]
    [NotifyPropertyChangedFor(nameof(IsMarketDetail))]
    public partial ModManifest? SelectedMarketMod { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedModReadme))]
    public partial string SelectedModReadmeMarkdown { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedModReleaseNotes))]
    public partial string SelectedModReleaseNotesMarkdown { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedModContentError))]
    public partial string SelectedModContentError { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedModContentStatusText))]
    public partial ModContentLoadStatus SelectedModContentStatus { get; set; } = ModContentLoadStatus.Unavailable;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedModContentStatusText))]
    public partial bool IsLoadingSelectedModContent { get; set; }

    [ObservableProperty]
    public partial MarketInstallTargetViewModel? SelectedMarketInstallTarget { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedMarketModInstallation))]
    [NotifyPropertyChangedFor(nameof(CanReinstallSelectedMarketMod))]
    [NotifyPropertyChangedFor(nameof(CanAccessSelectedModGlobalSettings))]
    public partial InstalledModItemViewModel? SelectedMarketInstalledMod { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedModGlobalSettings))]
    public partial GlobalModSettingsFile? SelectedModGlobalSettingsFile { get; set; }

    [ObservableProperty]
    public partial InstanceLogFile? SelectedLogFile { get; set; }

    [ObservableProperty]
    public partial string LogContent { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanLaunch))]
    [NotifyPropertyChangedFor(nameof(CanAttemptLaunch))]
    [NotifyPropertyChangedFor(nameof(GameFilesStatus))]
    [NotifyPropertyChangedFor(nameof(IsSelectedInstanceRunning))]
    [NotifyPropertyChangedFor(nameof(LoaderPreflightStatus))]
    [NotifyPropertyChangedFor(nameof(ModDependencyStatus))]
    [NotifyPropertyChangedFor(nameof(HasModDependencyProblems))]
    [NotifyPropertyChangedFor(nameof(HasModLoaderMismatch))]
    [NotifyPropertyChangedFor(nameof(HasLaunchIssues))]
    [NotifyPropertyChangedFor(nameof(LaunchIssueCount))]
    [NotifyPropertyChangedFor(nameof(LaunchIssueCountText))]
    [NotifyPropertyChangedFor(nameof(SaveIsolationStatus))]
    [NotifyPropertyChangedFor(nameof(LaunchReadinessTitle))]
    [NotifyPropertyChangedFor(nameof(LaunchReadinessHint))]
    [NotifyPropertyChangedFor(nameof(OnboardingTasks))]
    [NotifyPropertyChangedFor(nameof(OnboardingNextTask))]
    [NotifyPropertyChangedFor(nameof(OnboardingNextTaskTitle))]
    [NotifyPropertyChangedFor(nameof(OnboardingNextTaskDescription))]
    [NotifyPropertyChangedFor(nameof(OnboardingProgressText))]
    [NotifyPropertyChangedFor(nameof(HasOnboardingAction))]
    [NotifyPropertyChangedFor(nameof(OnboardingNextActionText))]
    public partial LaunchPreflightResult LaunchPreflight { get; set; } = new(false, false, false, false);

    [ObservableProperty]
    public partial NamedSnapshot? SelectedSnapshot { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEditingSave))]
    public partial SaveEditorViewModel? SaveEditor { get; set; }

    public bool IsEditingSave => SaveEditor is not null;

    [ObservableProperty]
    public partial SpeedrunTemplate? SelectedSpeedrunTemplate { get; set; }

    [ObservableProperty]
    public partial InstanceItemViewModel? SelectedSpeedrunSourceInstance { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedSpeedrunInstance))]
    [NotifyPropertyChangedFor(nameof(IsSelectedSpeedrunInstanceRunning))]
    [NotifyPropertyChangedFor(nameof(HasRuntimePatchesEnvironment))]
    [NotifyPropertyChangedFor(nameof(IsSelectedSpeedrunLegacy))]
    [NotifyPropertyChangedFor(nameof(IsSelectedSpeedrunCurrent))]
    [NotifyPropertyChangedFor(nameof(SelectedSpeedrunTechnicalStatus))]
    [NotifyPropertyChangedFor(nameof(SelectedSpeedrunSupportedFeatures))]
    [NotifyPropertyChangedFor(nameof(IsScreenShakeModifierAvailable))]
    [NotifyPropertyChangedFor(nameof(IsMiniSaveStatesAvailable))]
    [NotifyPropertyChangedFor(nameof(IsMiniSaveStatesToggleEnabled))]
    [NotifyPropertyChangedFor(nameof(IsSelectedSpeedrunMultiSaveStates))]
    [NotifyPropertyChangedFor(nameof(IsMultiSaveStatesAvailable))]
    [NotifyPropertyChangedFor(nameof(IsFasterIntroSkipAvailable))]
    [NotifyPropertyChangedFor(nameof(IsTextMasherAvailable))]
    [NotifyPropertyChangedFor(nameof(IsRuntimePatchesConfigurationEditable))]
    public partial InstanceItemViewModel? SelectedSpeedrunInstance { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMiniSaveStatesAvailable))]
    [NotifyPropertyChangedFor(nameof(IsMiniSaveStatesToggleEnabled))]
    [NotifyPropertyChangedFor(nameof(IsSelectedSpeedrunMultiSaveStates))]
    [NotifyPropertyChangedFor(nameof(IsNoSaveStatesModeSelected))]
    [NotifyPropertyChangedFor(nameof(IsMiniSaveStatesModeSelected))]
    [NotifyPropertyChangedFor(nameof(IsMultiSaveStatesModeSelected))]
    [NotifyPropertyChangedFor(nameof(SelectedSpeedrunSupportedFeatures))]
    [NotifyPropertyChangedFor(nameof(IsScreenShakeModifierAvailable))]
    [NotifyPropertyChangedFor(nameof(IsFasterIntroSkipAvailable))]
    [NotifyPropertyChangedFor(nameof(IsTextMasherAvailable))]
    public partial SpeedrunSaveStatesMode RuntimePatchesSaveStatesMode { get; set; }

    [ObservableProperty]
    public partial bool RuntimePatchesScreenShakeModifier { get; set; }

    [ObservableProperty]
    public partial bool RuntimePatchesMiniSaveStates { get; set; }

    [ObservableProperty]
    public partial bool RuntimePatchesFasterIntroSkip { get; set; }

    [ObservableProperty]
    public partial bool RuntimePatchesTextMasher { get; set; }

    [ObservableProperty]
    public partial int? SelectedLoadNormaliserSeconds { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCreateMenuSnapshot))]
    public partial string SnapshotName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SpeedrunEnvironmentName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SpeedrunStatus { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSpeedrunReminder))]
    public partial string SpeedrunReminderText { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSpeedrunReport))]
    public partial string? SpeedrunReportPath { get; set; }

    [ObservableProperty]
    public partial bool SpeedrunReminderIsError { get; set; }

    public bool HasSpeedrunReminder => !string.IsNullOrWhiteSpace(SpeedrunReminderText);

    public bool HasSpeedrunReport => !string.IsNullOrWhiteSpace(SpeedrunReportPath);

    [ObservableProperty]
    public partial string LocalLoaderManifestPath { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string LoaderVerificationStatus { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool CanAdoptExternalContent { get; set; }

    [ObservableProperty]
    public partial int ExternalModAdoptCount { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasInstance))]
    [NotifyPropertyChangedFor(nameof(CanLaunch))]
    [NotifyPropertyChangedFor(nameof(CanAttemptLaunch))]
    [NotifyPropertyChangedFor(nameof(LaunchReadinessTitle))]
    [NotifyPropertyChangedFor(nameof(LaunchReadinessHint))]
    [NotifyPropertyChangedFor(nameof(SupportsAccessibility))]
    [NotifyPropertyChangedFor(nameof(OnboardingTasks))]
    [NotifyPropertyChangedFor(nameof(OnboardingNextTask))]
    [NotifyPropertyChangedFor(nameof(OnboardingNextTaskTitle))]
    [NotifyPropertyChangedFor(nameof(OnboardingNextTaskDescription))]
    [NotifyPropertyChangedFor(nameof(OnboardingProgressText))]
    [NotifyPropertyChangedFor(nameof(HasOnboardingAction))]
    [NotifyPropertyChangedFor(nameof(OnboardingNextActionText))]
    [NotifyPropertyChangedFor(nameof(CanCreateMenuSnapshot))]
    public partial InstanceItemViewModel? SelectedInstance { get; set; }

    public bool SupportsAccessibility =>
        SelectedInstance is not null
        && !SelectedInstance.Record.BuildId.StartsWith("1.2.", StringComparison.OrdinalIgnoreCase)
        && !SelectedInstance.Record.BuildId.StartsWith("1.4.", StringComparison.OrdinalIgnoreCase);

    [ObservableProperty]
    public partial bool IsOfflineMode { get; set; }

    public ObservableCollection<SettingOption<UiLanguage>> LanguageOptions => Settings.LanguageOptions;

    public ObservableCollection<AccentColorOptionViewModel> AccentColorOptions => Settings.AccentColorOptions;

    public SettingOption<UiLanguage>? SelectedLanguage
    {
        get => Settings.SelectedLanguage;
        set => Settings.SelectedLanguage = value;
    }

    public ThemeOption? SelectedTheme
    {
        get => Settings.SelectedTheme;
        set => Settings.SelectedTheme = value;
    }

    public SettingOption<UiMotionPreference>? SelectedMotionPreference
    {
        get => Settings.SelectedMotionPreference;
        set => Settings.SelectedMotionPreference = value;
    }

    public SettingOption<GitHubDownloadRoute>? SelectedGitHubRoute
    {
        get => Settings.SelectedGitHubRoute;
        set => Settings.SelectedGitHubRoute = value;
    }

    public bool IsTestingGitHubLatency => Settings.IsTestingGitHubLatency;

    public string GitHubDirectLatency => Settings.GitHubDirectLatency;

    public string GitHubMirrorLatency => Settings.GitHubMirrorLatency;

    public string CustomSourcesText
    {
        get => Settings.CustomSourcesText;
        set => Settings.CustomSourcesText = value;
    }

    public string CustomModLinksUrl
    {
        get => Settings.CustomModLinksUrl;
        set => Settings.CustomModLinksUrl = value;
    }

    public UiMotionPreference EffectiveMotionPreference => Settings.EffectiveMotionPreference;

    public IAsyncRelayCommand TestGitHubLatencyCommand => Settings.TestGitHubLatencyCommand;

    public ObservableCollection<SettingOption<BackgroundEditScope>> BackgroundScopeOptions => Settings.BackgroundScopeOptions;

    public SettingOption<BackgroundEditScope>? SelectedBackgroundScope
    {
        get => Settings.SelectedBackgroundScope;
        set => Settings.SelectedBackgroundScope = value;
    }

    public bool HasActiveBackgroundImage => Settings.HasActiveBackgroundImage;

    public double ActiveBackgroundOpacity => Settings.ActiveBackgroundOpacity;

    public double BackgroundOpacityPercent
    {
        get => Settings.BackgroundOpacityPercent;
        set => Settings.BackgroundOpacityPercent = value;
    }

    public bool HasInstanceBackgroundOverride => Settings.HasInstanceBackgroundOverride;

    public bool CanEditInstanceBackground => Settings.CanEditInstanceBackground;

    public bool CanChangeBackgroundOpacity => Settings.CanChangeBackgroundOpacity;

    public string BackgroundScopeStatus => Settings.BackgroundScopeStatus;

    public string AccentColor => Settings.AccentColor;

    public string CurrentSettingsSection
    {
        get => Settings.CurrentSettingsSection;
        set => Settings.CurrentSettingsSection = value;
    }

    internal void PreviewAccentColor(string accentColor) => Settings.PreviewAccentColor(accentColor);

    internal void SetAccentColor(string accentColor) => Settings.SetAccentColor(accentColor);

    internal void RestoreAccentColor() => Settings.RestoreAccentColor();

    internal Task SetBackgroundImageAsync(
        string sourcePath,
        CancellationToken cancellationToken = default) =>
        Settings.SetBackgroundImageAsync(sourcePath, cancellationToken);

    internal Task RemoveBackgroundImageAsync(CancellationToken cancellationToken = default) =>
        Settings.RemoveBackgroundImageAsync(cancellationToken);

    internal Task RefreshBackgroundAppearanceAsync(CancellationToken cancellationToken = default) =>
        Settings.RefreshBackgroundAppearanceAsync(cancellationToken);

    internal Task WaitForBackgroundAppearanceRefreshAsync() =>
        Settings.WaitForBackgroundAppearanceRefreshAsync();


    public Task InitializeAsync()
    {
        lock (disposeLock)
        {
            return disposeTask is not null
                ? Task.CompletedTask
                : initializationTask ??= InitializeCoreAsync();
        }
    }

    private async Task InitializeCoreAsync()
    {
        var updatesPath = Path.Combine(paths.ApplicationDataRoot, "updates");
        updateCleanupTask = Task.Run(() =>
        {
            try
            {
                ApplicationUpdateLauncher.CleanupExpiredAssets(
                    updatesPath,
                    DateTimeOffset.UtcNow,
                    TimeSpan.FromDays(7));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or OperationCanceledException)
            {
            }
        }, lifetimeCancellation.Token);

        var settingsTask = Task.Run(
            () => CrystalflySettingsStore.LoadAsync(settingsPath, lifetimeCancellation.Token),
            lifetimeCancellation.Token);
        var credentialTask = credentialStore.LoadAsync(lifetimeCancellation.Token);
        try
        {
            settings = await settingsTask;
        }
        catch
        {
            diagnostics?.Configure(false, true, settingsReady: false);
            throw;
        }
        NotifyGameContextChanged();
        InitializeDiagnostics();
        SpeedrunCommunityLinks.Load(settings.SpeedrunCommunityLinks);
        LoadLiveSplitFavorites();
        OnPropertyChanged(nameof(EffectiveMotionPreference));
        SteamUsernameCredential? storedCredential = await credentialTask;
        if (storedCredential is not null)
        {
            SteamUsername = storedCredential.Username;
            SteamPassword = storedCredential.Password;
        }
        Settings.InitializeBackgroundState(settings.BackgroundImage);
        IsOfflineMode = settings.OfflineMode;
        ApplyLanguage(settings.Language);
        ApplyTheme(settings.Theme, Settings.AccentColor);
        Settings.RebuildBackgroundScopeOptions();
        // Overlap wallpaper/menu bitmap loading, download-queue restore, and
        // remote catalog refresh with game-directory setup and the first
        // instance scan so startup never serializes independent I/O.
        var backgroundAppearanceTask = Settings.RefreshBackgroundAppearanceAsync(lifetimeCancellation.Token);
        var downloadQueueTask = InitializeDownloadQueueAsync();
        try { catalog = await LoadCatalogAsync(lifetimeCancellation.Token, cacheOnly: true); }
        catch (Exception exception) when (exception is IOException or System.Text.Json.JsonException
            or InvalidDataException or UnauthorizedAccessException)
        {
            ApplicationLog.Write(Path.Combine(paths.ApplicationDataRoot, "logs", "crystalfly.log"),
                "catalog-cache", exception.Message);
        }
        var catalogLoadTask = catalogLoader(lifetimeCancellation.Token);
        InitializeApplicationUpdateSettings();
        VersionRoot = settings.VersionRoot ?? string.Empty;
        await Instances.InitializeGameDirectoriesAsync();
        Settings.CustomSourcesText = string.Join(
            Environment.NewLine,
            settings.CustomCatalogs.Select(source => $"{source.Namespace}={source.Url}"));
        Settings.CustomModLinksUrl = settings.CustomModLinks?.Url ?? string.Empty;
        RebuildSettingOptions();
        githubLatencyRefreshTask = Settings.RunGitHubLatencyRefreshAsync(Task.Delay);
        RebuildCustomModLinksOptions();
        ModManagement.RebuildStatusOptions();
        RebuildMarketCatalog();
        PopulateSpeedrunTemplates();
        PopulateDownloadBuilds();
        RestoreGameFilters();

        steamReconnectTask = IsOfflineMode
            ? Task.CompletedTask
            : steamReconnect();

        var refreshTask = Directory.Exists(VersionRoot)
            ? RefreshAsync()
            : Task.CompletedTask;
        catalogRefreshTask = RefreshCatalogInBackgroundAsync(refreshTask, catalogLoadTask);
        if (!Directory.Exists(VersionRoot))
        {
            StatusMessage = Loc["ChooseRoot"];
        }
        await Task.WhenAll(refreshTask, downloadQueueTask, backgroundAppearanceTask);
        _ = StartSpeedrunActivityRefreshLoop();
        await Instances.CompleteGameDirectoryInitializationAsync();
        if (!settings.OnboardingCompleted)
        {
            OnboardingRequested?.Invoke();
        }
    }

    public void CompleteOnboarding()
    {
        if (settings.OnboardingCompleted)
        {
            return;
        }
        settings = settings with { OnboardingCompleted = true };
        _ = QueueSettingsSave();
        NotifyOnboardingStateChanged();
    }

    [RelayCommand]
    private void CompleteOnboardingFromUi() => CompleteOnboarding();

    [RelayCommand]
    private void RunOnboardingNextAction()
    {
        if (OnboardingNextTask is { ActionKey: { Length: > 0 } actionKey })
        {
            RunOnboardingAction(actionKey);
        }
    }

    public void RunOnboardingAction(string action)
    {
        switch (action)
        {
            case "Versions":
                CurrentPage = "Versions";
                break;
            case "ManageOverview":
                CurrentManageTab = "Overview";
                CurrentPage = "Manage";
                break;
            case "ManageLoader":
                CurrentManageTab = "Loader";
                CurrentPage = "Manage";
                break;
            case "ModMarket":
                OpenModMarketForSelectedInstance();
                break;
            case "ManageMods":
                CurrentManageTab = "Mods";
                CurrentPage = "Manage";
                break;
            case "SettingsNetwork":
                CurrentSettingsSection = "Network";
                CurrentPage = "Settings";
                break;
            case "Speedrun":
                CurrentPage = "Speedrun";
                break;
            case "Launch":
                CurrentPage = "Launch";
                break;
        }
    }

    private IReadOnlyList<OnboardingTaskItemViewModel> BuildOnboardingTasks()
    {
        var hasDirectory = Instances.GameDirectories.Count > 0 || Directory.Exists(VersionRoot);
        var hasInstance = SelectedInstance is not null;
        var hasLoader = hasInstance && CurrentLoaderState is not LoaderState.Vanilla;
        var hasMods = ModManagement.InstalledMods.Count > 0;
        var hasModIssue = CanAdoptExternalContent || HasModDependencyProblems;
        var launchCheckComplete = hasInstance && LaunchPreflight.IsReady;
        var canLaunch = hasInstance && LaunchPreflight.CanLaunchNormally;

        return
        [
            CreateOnboardingTask("GameDirectory", "Versions", hasDirectory, false),
            CreateOnboardingTask("SelectInstance", "Versions", hasInstance, hasDirectory),
            CreateOnboardingTask("InstanceIsolation", "ManageOverview", hasInstance, hasInstance),
            CreateOnboardingTask("Loader", "ManageLoader", hasLoader, hasInstance),
            CreateOnboardingTask("LaunchIssues", "Launch", launchCheckComplete, hasInstance, HasLaunchIssues),
            CreateOnboardingTask("ModMarket", "ModMarket", hasMods, hasLoader),
            CreateOnboardingTask("InstalledMods", "ManageMods", hasMods && !hasModIssue, hasMods, hasModIssue),
            CreateOnboardingTask("LaunchGame", "Launch", canLaunch, hasMods || hasLoader),
            CreateOnboardingTask("Explore", "Speedrun", IsSpeedrunPage, canLaunch)
        ];
    }

    private OnboardingTaskItemViewModel CreateOnboardingTask(
        string id,
        string action,
        bool isDone,
        bool isUnlocked,
        bool attention = false)
    {
        var state = isDone
            ? OnboardingTaskState.Done
            : attention
                ? OnboardingTaskState.Attention
                : isUnlocked
                    ? OnboardingTaskState.Current
                    : OnboardingTaskState.Locked;
        return new OnboardingTaskItemViewModel(
            id,
            Loc[$"OnboardingTask{id}Title"],
            Loc[$"OnboardingTask{id}Description"],
            Loc[$"OnboardingTaskState{state}"],
            Loc[$"OnboardingTask{id}Action"],
            action,
            state);
    }

    private void NotifyOnboardingStateChanged()
    {
        cachedOnboardingTasks = null;
        OnPropertyChanged(nameof(IsOnboardingCompleted));
        OnPropertyChanged(nameof(ShouldShowLaunchOnboarding));
        OnPropertyChanged(nameof(OnboardingTasks));
        OnPropertyChanged(nameof(OnboardingNextTask));
        OnPropertyChanged(nameof(OnboardingNextTaskTitle));
        OnPropertyChanged(nameof(OnboardingNextTaskDescription));
        OnPropertyChanged(nameof(OnboardingProgressText));
        OnPropertyChanged(nameof(HasOnboardingAction));
        OnPropertyChanged(nameof(OnboardingNextActionText));
    }

    [RelayCommand]
    private void ShowOnboarding()
    {
        OnboardingRequested?.Invoke();
    }

    [ObservableProperty]
    private string downloadBuildSearchText = string.Empty;

    private void PopulateDownloadBuilds()
    {
        var previousBuildId = SelectedDownloadBuild?.BuildId;
        var nextBuilds = new List<DownloadBuildOption>
        {
            new DownloadBuildOption("public", Loc["LatestBuild"], null)
            {
                VerificationText = IsSilksong ? Loc["DownloadBuildResolvedOnDownload"] : string.Empty
            }
        };

        HashSet<string>? existingSilksongBuildIds = null;
        HashSet<ulong>? existingSilksongManifestIds = null;
        if (IsSilksong)
        {
            existingSilksongBuildIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            existingSilksongManifestIds = [];
            for (var i = 0; i < Instances.Instances.Count; i++)
            {
                var instance = Instances.Instances[i];
                if (instance.Record.GameId != GameId.Silksong || !Directory.Exists(instance.RootPath))
                {
                    continue;
                }
                existingSilksongBuildIds.Add(instance.Record.BuildId);
                if (BuildIdentity.TryGetSteamManifestId(instance.Record.BuildId, out var manifestId))
                {
                    existingSilksongManifestIds.Add(manifestId);
                }
            }
        }

        var publicBuildId = catalog.Channels
            .FirstOrDefault(channel => channel.GameId == SelectedGameId && channel.Name == "public")?.BuildId;
        foreach (var build in catalog.Builds.Where(build => build.GameId == SelectedGameId)
                     .Where(build => IsSilksong || !string.Equals(
                         build.Id, publicBuildId, StringComparison.OrdinalIgnoreCase))
                     .OrderByDescending(
                         build => build.DisplayVersion,
                         StringComparer.OrdinalIgnoreCase))
        {
            var parsedManifestId = ulong.Parse(build.ManifestId, CultureInfo.InvariantCulture);
            nextBuilds.Add(new DownloadBuildOption(
                build.Id,
                build.DisplayVersion,
                parsedManifestId)
            {
                ReleaseDateText = string.Empty,
                FirstSeenDateText = IsSilksong ? SilksongManifestHistory.Entries
                    .FirstOrDefault(entry => entry.ManifestId == parsedManifestId).FirstSeenDate ?? "" : "",
                VerificationText = IsSilksong ? GetBuildVerificationText(build) : string.Empty,
                IsDownloaded = IsSilksong && (existingSilksongBuildIds!.Contains(build.Id)
                    || existingSilksongManifestIds!.Contains(parsedManifestId))
            });
        }
        if (IsSilksong)
        {
            var listed = nextBuilds.Where(build => build.ManifestId is not null)
                .Select(build => build.ManifestId!.Value).ToHashSet();
            foreach (var entry in SilksongManifestHistory.Entries.Where(entry => !listed.Contains(entry.ManifestId)))
                nextBuilds.Add(new DownloadBuildOption(
                    $"steam-manifest-{entry.ManifestId}",
                    entry.UnityVariantKey is null ? entry.DisplayVersion : $"{entry.DisplayVersion} ({Loc[entry.UnityVariantKey]})",
                    entry.ManifestId)
                {
                    FirstSeenDateText = entry.FirstSeenDate,
                    IsDownloaded = existingSilksongManifestIds!.Contains(entry.ManifestId)
                });
        }
        DownloadBuilds.ReplaceAll(nextBuilds);
        SelectedDownloadBuild = DownloadBuilds.FirstOrDefault(build => string.Equals(
                                    build.BuildId,
                                    previousBuildId,
                                    StringComparison.OrdinalIgnoreCase))
                                ?? DownloadBuilds[0];
        ApplyDownloadBuildFilter();
    }

    private string GetBuildVerificationText(GameBuild build)
    {
        GameBuild? embedded = embeddedBuilds.FirstOrDefault(candidate =>
            candidate.GameId == build.GameId
            && string.Equals(candidate.Id, build.Id, StringComparison.OrdinalIgnoreCase));
        if (embedded is null)
        {
            return string.Empty;
        }

        bool filesMatch = embedded.DepotId == build.DepotId
            && string.Equals(embedded.ManifestId, build.ManifestId, StringComparison.Ordinal)
            && HashMatches(embedded.ExecutableSha256, build.ExecutableSha256)
            && HashMatches(embedded.UnityPlayerSha256, build.UnityPlayerSha256)
            && HashMatches(embedded.GlobalGameManagersSha256, build.GlobalGameManagersSha256);
        return filesMatch ? Loc["DownloadBuildFilesVerified"] : string.Empty;
    }

    private bool IsBuildDownloaded(GameBuild build) => Instances.Instances.Any(instance =>
        instance.Record.GameId == build.GameId
        && IsBuildIdentityMatch(instance.Record.BuildId, build)
        && Directory.Exists(instance.RootPath));

    private static bool IsBuildIdentityMatch(string instanceBuildId, GameBuild build)
    {
        if (string.Equals(instanceBuildId, build.Id, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return BuildIdentity.TryGetSteamManifestId(instanceBuildId, out ulong manifestId)
            && ulong.TryParse(build.ManifestId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong buildManifestId)
            && manifestId == buildManifestId;
    }

    private static bool HashMatches(string? expected, string? actual) =>
        expected is null
            ? actual is null
            : string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase);

    partial void OnDownloadBuildSearchTextChanged(string value) => ApplyDownloadBuildFilter();

    private void ApplyDownloadBuildFilter()
    {
        var search = DownloadBuildSearchText.Trim();
        var filtered = string.IsNullOrEmpty(search)
            ? (IEnumerable<DownloadBuildOption>)DownloadBuilds
            : DownloadBuilds.Where(build =>
                build.DisplayName.Contains(search, StringComparison.CurrentCultureIgnoreCase)
                || build.BuildId.Contains(search, StringComparison.OrdinalIgnoreCase)
                || build.FirstSeenDateText.Contains(search, StringComparison.OrdinalIgnoreCase)
                || build.ManifestId?.ToString(CultureInfo.InvariantCulture).Contains(search, StringComparison.Ordinal) == true);
        VisibleDownloadBuilds.ReplaceAll(filtered);
    }

    private void PopulateSpeedrunTemplates()
    {
        var previousTemplateId = SelectedSpeedrunTemplate?.Id;
        SpeedrunTemplates.Clear();
        if (IsSilksong) { SelectedSpeedrunTemplate = null; return; }
        // The catalog stores official template names verbatim (for example
        // "RuntimePatches 1.5.78"); localize the product prefix so the picker
        // reads naturally in the active language instead of showing a long
        // English token.
        var templatePrefix = Loc["SpeedrunTemplatePrefix"];
        foreach (var template in catalog.SpeedrunTemplates.Where(template =>
                     !RuntimePatchesPolicy.IsMultiSaveStatesTemplate(template.Id)))
        {
            SpeedrunTemplates.Add(template with
            {
                Name = template.Name.Replace("RuntimePatches", templatePrefix, StringComparison.Ordinal)
            });
        }
        SelectedSpeedrunTemplate = SpeedrunTemplates.FirstOrDefault(template => string.Equals(
                                       template.Id,
                                       previousTemplateId,
                                       StringComparison.OrdinalIgnoreCase))
                                   ?? SpeedrunTemplates.FirstOrDefault();
    }

    private async Task RefreshCatalogInBackgroundAsync(
        Task initialInstanceRefresh,
        Task<GameCatalog> catalogLoad)
    {
        try
        {
            var previousCatalog = catalog;
            var previousTranslations = modTranslations;
            var previousActivity = modActivityCatalog;
            var refreshedCatalog = await catalogLoad;
            var catalogChanged = await Task.Run(() =>
                !string.Equals(CrystalflyJson.Serialize(previousCatalog), CrystalflyJson.Serialize(refreshedCatalog),
                    StringComparison.Ordinal), lifetimeCancellation.Token);
            var metadataChanged = !ReferenceEquals(previousTranslations, modTranslations)
                || !ReferenceEquals(previousActivity, modActivityCatalog);
            await initialInstanceRefresh;
            catalog = refreshedCatalog;
            if (catalogChanged || metadataChanged)
            {
                RebuildCustomModLinksOptions();
                ModManagement.RebuildStatusOptions();
                RebuildMarketCatalog();
                PopulateSpeedrunTemplates();
                PopulateDownloadBuilds();
            }
            if (catalogChanged && Directory.Exists(VersionRoot))
            {
                await RefreshInstancesAsync(showBusy: false);
            }
        }
        catch (OperationCanceledException) when (lifetimeCancellation.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            errorReporter.Capture(exception, Crystalfly.Core.Diagnostics.ErrorOperation.CatalogRefresh);
            ApplicationLog.Write(
                Path.Combine(paths.ApplicationDataRoot, "logs", "crystalfly.log"),
                "catalog-background-refresh",
                $"failed: {exception.Message}");
        }
    }

    [RelayCommand]
    private void SelectPage(string? page)
    {
        if (page != CurrentPage && BlockLeavingDirtySaveMenu()) return;
        if (CanNavigate && !string.IsNullOrWhiteSpace(page))
        {
            CurrentPage = page;
        }
    }

    [RelayCommand]
    private void SelectManageTab(string? tab)
    {
        if (tab != CurrentManageTab && BlockLeavingDirtySaveMenu()) return;
        if (CanNavigate && !string.IsNullOrWhiteSpace(tab))
        {
            CurrentManageTab = tab;
        }
    }

    private async Task LoadGameConfigAsync()
    {
        var selected = SelectedInstance;
        if (selected is null || IsSelectedInstanceRunning)
        {
            GameConfig = null;
            return;
        }

        try
        {
            var legacyConfigPath = Path.Combine(
                GetInstanceStateRoot(selected.Id),
                "local-low",
                AppConfigService.FileName);
            var configPath = await AppConfigService.ResolvePathAsync(selected.RootPath,
                Path.GetDirectoryName(legacyConfigPath)!, selected.Record.GameId, lifetimeCancellation.Token);
            if (!ReferenceEquals(selected, SelectedInstance) || IsSelectedInstanceRunning || CurrentManageTab != "Config") return;
            if (GameConfig is not null
                && string.Equals(GameConfig.ConfigPath, configPath, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var viewModel = new GameConfigViewModel(configPath, selected.Record.GameId,
                GameDisplaySettingsStore.GetPath(GetInstanceStateRoot(selected.Id)), legacyConfigPath);
            viewModel.Saved += OnGameConfigSaved;
            viewModel.OperationErrorChanged += exception =>
            {
                if (ReferenceEquals(GameConfig, viewModel))
                {
                    ErrorMessage = exception is null ? null : Loc.ErrorMessageFor(exception);
                }
            };
            GameConfig = viewModel;
            await viewModel.LoadAsync(lifetimeCancellation.Token);
            if (SelectedInstance?.Id != selected.Id
                || CurrentManageTab != "Config"
                || IsSelectedInstanceRunning)
            {
                if (ReferenceEquals(GameConfig, viewModel))
                {
                    GameConfig = null;
                }
            }
        }
        catch (OperationCanceledException) when (lifetimeCancellation.IsCancellationRequested)
        {
            if (ReferenceEquals(SelectedInstance, selected))
            {
                GameConfig = null;
            }
        }
        catch (Exception exception) when (
            exception is IOException
                or InvalidDataException
                or UnauthorizedAccessException)
        {
            if (ReferenceEquals(SelectedInstance, selected))
            {
                GameConfig = null;
                ErrorMessage = Loc.ErrorMessageFor(exception);
            }
        }
    }

    private void OnGameConfigSaved() =>
        NotifyToast(Loc["ConfigSaved"]);

    [RelayCommand]
    private void SelectDownloadSection(string? section)
    {
        if (IsBusy || section is not ("GameVersions" or "ModMarket" or "DownloadQueue"))
        {
            return;
        }
        CurrentDownloadSection = section;
        if (section == "GameVersions")
        {
            SelectedMarketMod = null;
        }
    }

    [RelayCommand]
    private void OpenMarketMod(ModManifest? mod)
    {
        if (CanNavigate && mod is not null)
        {
            SelectedMarketMod = mod;
        }
    }

    [RelayCommand]
    private void OpenModMarketForSelectedInstance()
    {
        CurrentPage = "Downloads";
        CurrentDownloadSection = "ModMarket";
        SelectedMarketMod = null;
        if (SelectedInstance is null)
        {
            return;
        }
        var wasSuppressed = suppressMarketFilters;
        suppressMarketFilters = true;
        try
        {
            SelectedMarketBuildOption = MarketBuildOptions.FirstOrDefault(option =>
                string.Equals(option.Value, SelectedInstance.Record.BuildId, StringComparison.OrdinalIgnoreCase));
            var loaderId = currentLoaderInspection.State is LoaderState.ModdingApi or LoaderState.BepInEx
                ? currentLoaderInspection.PackageId
                : null;
            SelectedMarketLoaderOption = string.IsNullOrWhiteSpace(loaderId)
                ? null
                : MarketLoaderOptions.FirstOrDefault(option =>
                    string.Equals(option.Value, loaderId, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            suppressMarketFilters = wasSuppressed;
        }
        ApplyMarketFilters();
    }

    [RelayCommand]
    private void OpenInstalledModInfo(InstalledModItemViewModel? item)
    {
        if (item?.CatalogManifest is not ModManifest manifest)
        {
            return;
        }
        ModManagement.SelectedInstalledMod = item;
        OpenModMarketForSelectedInstance();
        SelectedMarketMod = manifest;
    }

    [RelayCommand]
    private void BackToMarket() => SelectedMarketMod = null;

    [RelayCommand]
    private async Task PrepareMarketInstallTargetsAsync()
    {
        var mods = GetMarketInstallModIds();
        marketInstallModIds = mods;
        MarketInstallTargets.Clear();
        SelectedMarketInstallTarget = null;
        if (mods.Count == 0)
        {
            return;
        }

        var targets = new List<MarketInstallTargetViewModel>();
        foreach (var instance in Instances.Instances)
        {
            MarketInstallTargetViewModel target;
            try
            {
                var service = CreateModInstallService(instance.Record);
                var evaluation = await service.EvaluateAsync(
                    mods,
                    lifetimeCancellation.Token);
                var requiredLoader = catalog.Loaders.FirstOrDefault(loader =>
                    string.Equals(loader.Id, evaluation.RequiredLoaderId, StringComparison.OrdinalIgnoreCase)
                    && LoaderBuildCompatibility.CanInstall(loader, instance.Record.BuildId));
                target = new MarketInstallTargetViewModel(
                    instance,
                    instance.DisplayVersion,
                    FormatLoaderDisplay(evaluation.Loader),
                    FormatMarketInstallStatus(instance.Record, evaluation, requiredLoader),
                    evaluation.Status != ModInstallReadiness.Blocked,
                    evaluation.Status == ModInstallReadiness.RequiresLoader);
            }
            catch (Exception exception) when (exception is IOException
                or InvalidDataException
                or KeyNotFoundException
                or UnauthorizedAccessException
                or System.Text.Json.JsonException)
            {
                target = new MarketInstallTargetViewModel(
                    instance,
                    instance.DisplayVersion,
                    instance.LoaderDisplay,
                    Loc.ErrorMessageFor(exception),
                    IsAvailable: false,
                    RequiresLoader: false);
            }
            targets.Add(target);
        }

        if (!GetMarketInstallModIds().SequenceEqual(mods, StringComparer.OrdinalIgnoreCase))
        {
            return;
        }
        foreach (var target in targets)
        {
            MarketInstallTargets.Add(target);
            SelectedMarketInstallTarget ??= target.IsAvailable ? target : null;
        }
    }

    [RelayCommand]
    private async Task InstallMarketModAsync()
    {
        await EnqueueSelectedMarketModAsync();
    }

    private string FormatLoaderDisplay(LoaderInspection loader)
    {
        if (loader.State == LoaderState.Vanilla)
        {
            return Loc["Vanilla"];
        }

        var display = loader.PackageId ?? loader.State.ToString();
        return loader.Ownership == LoaderOwnership.External
            ? $"{display} · {Loc["ExternalLoader"]}"
            : display;
    }

    private string FormatMarketInstallStatus(
        InstanceRecord instance,
        ModInstallEvaluation evaluation,
        LoaderManifest? requiredLoader)
    {
        if (evaluation.Status == ModInstallReadiness.Ready)
        {
            return Loc["Ready"];
        }
        if (evaluation.Status == ModInstallReadiness.RequiresLoader)
        {
            return string.Format(
                CultureInfo.CurrentCulture,
                Loc["MarketWillInstallLoader"],
                requiredLoader?.Name ?? evaluation.RequiredLoaderId);
        }
        if (instance.Purpose == InstancePurpose.OfficialSpeedrun)
        {
            return Loc["OfficialSpeedrunModBlocked"];
        }
        if (!BuildIdentity.IsKnown(instance.BuildId))
        {
            return Loc["UnknownBuild"];
        }
        return evaluation.Loader.State switch
        {
            LoaderState.Conflict => Loc["LoaderConflict"],
            LoaderState.Drifted => Loc["MarketDriftedBlocked"],
            LoaderState.ModdingApi or LoaderState.BepInEx => Loc["MarketWrongLoaderBlocked"],
            _ => Loc["MarketIncompatibleBlocked"]
        };
    }

    [RelayCommand]
    private void ManageSelectedInstance()
    {
        if (!CanNavigate)
        {
            return;
        }
        if (SelectedInstance is null)
        {
            ErrorMessage = Loc["NoInstance"];
            return;
        }
        CurrentManageTab = "Overview";
        CurrentPage = "Manage";
    }

    [RelayCommand]
    private void OpenInstanceSettings(InstanceItemViewModel? instance)
    {
        if (!CanNavigate || instance is null)
        {
            return;
        }
        SelectedInstance = instance;
        CurrentManageTab = "Overview";
        CurrentPage = "Manage";
    }

    [RelayCommand]
    private async Task ApplyVersionRootAsync()
    {
        if (!Directory.Exists(VersionRoot))
        {
            ErrorMessage = $"{Loc["OperationFailed"]}: {VersionRoot}";
            return;
        }

        settings = settings with { VersionRoot = Path.GetFullPath(VersionRoot) };
        VersionRoot = settings.VersionRoot;
        await QueueSettingsSave();
        await RefreshAsync();
    }

    [RelayCommand]
    private Task RefreshAsync() => RefreshInstancesAsync(showBusy: true);

    private async Task RefreshInstancesAsync(bool showBusy, CancellationToken refreshCancellation = default)
    {
        if (!refreshCancellation.CanBeCanceled) gameSwitchRefreshCancellation?.Cancel();
        var scanToken = refreshCancellation.CanBeCanceled ? refreshCancellation : lifetimeCancellation.Token;
        var refreshVersion = Interlocked.Increment(ref instanceRefreshVersion);
        var scanRoot = VersionRoot;
        var scanGame = SelectedGameId;
        if (!Directory.Exists(scanRoot))
        {
            ClearInstanceProjection();
            Settings.RefreshGameMenu();
            if (!string.IsNullOrWhiteSpace(VersionRoot))
            {
                ErrorMessage = $"{Loc["ScanFailed"]}: {VersionRoot}";
                StatusMessage = Loc["ScanFailed"];
            }
            Instances.UpdateActiveDirectoryScanStatus();
            return;
        }

        var scan = showBusy || (IsBusy && !refreshCancellation.CanBeCanceled) ? Loading : inspectionProgress;
        var ownsOverlay = showBusy && !IsBusy;
        if (IsBusy && scan == Loading)
            scan.Step(Loc["LoadingRefreshInstances"]);
        else
            scan.Start(Loc["LoadingScan"], SelectedGameName, Loc["LoadingRecovery"]);
        var progress = scan.TrackChecks(Loc);
        if (ownsOverlay) IsBusy = true;
        ErrorMessage = null;
        StatusMessage = Loc["StatusChecking"];
        try
        {
            var discoveryIssues = new System.Collections.Concurrent.ConcurrentBag<InstanceDiscoveryIssue>();
            var scanInspections = new System.Collections.Concurrent.ConcurrentDictionary<string, InstanceScanInspection>(StringComparer.OrdinalIgnoreCase);
            var saveStorage = paths.GetVersionDataRoot(scanRoot, scanGame);
            var sharedSavePath = sharedLocalLowPathOverride ?? GameDefinition.Get(scanGame).GetLocalLowPath();
            var scanCatalog = catalog;
            var deletionRecoveryError = Loc["DeleteRecoveryNeedsAttention"];
            var transactionRecoveryError = Loc["RecoveryNeedsAttention"];
            var discovered = new List<(
                InstanceRecord Record,
                LoaderState LoaderState,
                InstalledPackageReceipt? LoaderReceipt,
                int ModCount)>();
            await instanceOperationCoordinator.RunAsync(
                "transactions",
                async cancellationToken =>
                {
                    var inspections = await Task.Run(async () =>
                    {
                        InstanceDirectory.RejectReparseAncestors(saveStorage);
                        var deletionRecoveries = await new InstanceDeletionService(scanRoot)
                            .RecoverPendingAsync(cancellationToken);
                        if (deletionRecoveries.Any(recovery => !recovery.Completed))
                            throw new InvalidOperationException(deletionRecoveryError);
                        var recoveries = await FileTransaction.RecoverPendingAsync(
                            Path.Combine(saveStorage, "transactions"), cancellationToken);
                        if (recoveries.Any(recovery => recovery.State == TransactionState.NeedsAttention))
                            throw new InvalidOperationException(transactionRecoveryError);
                        bool canCompleteActiveSession = !new SystemHollowKnightProcessProbe(GameDefinition.Get(scanGame).ProcessName).IsRunning();
                        progress.Report(("LoadingDiscovery", 0, 0));
                        var records = await (instanceDiscovery?.Invoke(scanRoot, scanCatalog, cancellationToken)
                            ?? InstanceImportService.DiscoverAsync(scanRoot, scanCatalog, scanGame, cancellationToken,
                                (done, total) => progress.Report(("LoadingDirectories", done, total))))
                            .ConfigureAwait(false);
                        if (records is InstanceDiscoveryResult result)
                        {
                            foreach (var issue in result.Issues)
                            {
                                discoveryIssues.Add(issue);
                            }
                        }
                        progress.Report(("LoadingSaves", 0, 0));
                        if (scanGame == GameId.Silksong)
                            await SilksongSavePathMigration.MigrateAsync(sharedSavePath, saveStorage,
                                records.Where(record => record.GameId == scanGame).Select(record => record.Id),
                                canCompleteActiveSession, cancellationToken).ConfigureAwait(false);
                        var isolation = new LocalLowIsolationService(sharedSavePath, saveStorage);
                        await isolation.InitializeBaselinesAsync(
                            records.Where(record => record.GameId == scanGame).Select(static record => record.Id),
                            allowActiveSessionCompletion: canCompleteActiveSession,
                            cancellationToken).ConfigureAwait(false);
                        var sortedRecords = records.Where(record => record.GameId == scanGame)
                            .OrderBy(instance => instance.Name, StringComparer.OrdinalIgnoreCase)
                            .ToArray();
                        var completed = 0;
                        if (sortedRecords.Length > 0) progress.Report(("LoadingInspections", 0, sortedRecords.Length));
                        var inspected = await Task.WhenAll(sortedRecords.Select(async record =>
                        {
                            try
                            {
                                var state = record.GameId == GameId.Silksong
                                    ? await new ThunderstoreInstallService(record, GetThunderstorePackageStore()).ReadStateAsync(cancellationToken)
                                    : null;
                                var loaderManager = CreateLoaderManager(record);
                                var loaderReceipt = await loaderManager.GetReceiptAsync(cancellationToken, state).ConfigureAwait(false);
                                var loaderInspection = await LoaderStateDetector.InspectAsync(record.RootPath, loaderReceipt, cancellationToken).ConfigureAwait(false);
                                var loaderState = loaderInspection.State;
                                ModDiscoveryResult? modDiscovery = record.GameId == GameId.Silksong
                                    ? null
                                    : await CreateModManager(record).DiscoverAsync(loaderInspection.PackageId ?? loaderState.ToString(), cancellationToken).ConfigureAwait(false);
                                var modCount = record.GameId == GameId.Silksong
                                    ? state!.Packages.Count(item => !item.IsLoader)
                                    : modDiscovery!.Mods.Count;
                                scanInspections[record.RootPath] = new(loaderInspection, loaderReceipt, state, modDiscovery);
                                return ((InstanceRecord Record, LoaderState LoaderState,
                                    InstalledPackageReceipt? LoaderReceipt, int ModCount)?)
                                    (record, loaderState, loaderReceipt, modCount);
                            }
                            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                or InvalidDataException or ArgumentException or System.Text.Json.JsonException)
                            {
                                discoveryIssues.Add(new InstanceDiscoveryIssue(record.RootPath, exception));
                                return null;
                            }
                            finally
                            {
                                lock (sortedRecords)
                                    progress.Report(("LoadingInspections", ++completed, sortedRecords.Length));
                            }
                        })).ConfigureAwait(false);
                        return inspected.Where(item => item.HasValue).Select(item => item!.Value).ToArray();
                    }, cancellationToken);
                    discovered.AddRange(inspections);
                },
                scanToken);
            if (scanToken.IsCancellationRequested || (refreshCancellation.CanBeCanceled
                && (IsBusy || SaveEditor?.IsDirty == true || GameConfig?.IsDirty == true))
                || scanGame != SelectedGameId || refreshVersion != Volatile.Read(ref instanceRefreshVersion))
            {
                return;
            }
            if (!string.Equals(scanRoot, VersionRoot, StringComparison.OrdinalIgnoreCase))
            {
                ClearInstanceProjection();
                return;
            }
            if (lastInstanceProjection is { } previousProjection)
            {
                var unreadablePaths = discoveryIssues.Where(issue => IsTemporaryInstanceReadFailure(issue.Error))
                    .Select(issue => issue.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
                discovered.AddRange(previousProjection.Where(item =>
                    unreadablePaths.Contains(item.Record.RootPath)
                    && !discovered.Any(current => current.Record.Id == item.Record.Id)
                    && CanRetainInstanceAfterScanFailure(item.Record, scanRoot, scanGame)));
                discovered.Sort((left, right) => StringComparer.OrdinalIgnoreCase.Compare(left.Record.Name, right.Record.Name));
            }
            ApplyInstanceProjection(discovered, scanInspections);
            Settings.RefreshGameMenu(retryMissingArtwork: true);
            StatusMessage = Loc["StatusReady"];
            if (discoveryIssues.Count > 0)
            {
                ErrorMessage = Loc["ScanPartial"] + Environment.NewLine + string.Join(
                    Environment.NewLine,
                    discoveryIssues.OrderBy(issue => issue.Path, StringComparer.OrdinalIgnoreCase)
                        .Select(issue => $"{issue.Path}: {Loc.ErrorMessageFor(issue.Error)}"));
            }
        }
        catch (OperationCanceledException) when (scanToken.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException
            or InvalidDataException
            or InvalidOperationException
            or System.Text.Json.JsonException)
        {
            if (refreshVersion == Volatile.Read(ref instanceRefreshVersion))
            {
                IsLoadingInstanceDetails = false;
                if (!IsTemporaryInstanceReadFailure(exception)
                    || lastInstanceProjection is not { Count: > 0 } previousProjection
                    || previousProjection.Any(item => !CanRetainInstanceAfterScanFailure(item.Record, scanRoot, scanGame)))
                {
                    ClearInstanceProjection();
                }
                else
                {
                    LaunchPreflight = new(false, false, false, false);
                }
                if (string.Equals(scanRoot, VersionRoot, StringComparison.OrdinalIgnoreCase))
                {
                    ErrorMessage = Loc.ErrorMessageFor(exception);
                }
            }
        }
        finally
        {
            if (refreshVersion == Volatile.Read(ref instanceRefreshVersion)
                && string.Equals(scanRoot, VersionRoot, StringComparison.OrdinalIgnoreCase))
            {
                Instances.UpdateActiveDirectoryScanStatus();
                if (refreshCancellation.CanBeCanceled && detailsLoadTask.IsCompleted)
                    IsLoadingInstanceDetails = false;
            }
            if (ownsOverlay)
            {
                IsBusy = false;
            }
        }
    }

    private void ApplyInstanceProjection(
        IReadOnlyList<(InstanceRecord Record, LoaderState LoaderState, InstalledPackageReceipt? LoaderReceipt, int ModCount)> discovered,
        IReadOnlyDictionary<string, InstanceScanInspection>? inspections = null, bool deferLoading = false)
    {
        lastInstanceProjection = discovered;
        var previousSelection = SelectedInstance;
        suppressInstanceDetailsReload = true;
        try
        {
            Instances.Instances.Clear();
            foreach (var item in discovered)
            {
                Instances.Instances.Add(ProjectInstanceItem(item, settings));
            }

            Instances.ApplyInstanceFilter();
            SelectedInstance = Instances.Instances.FirstOrDefault(instance => instance.Id == settings.CurrentInstanceId)
                ?? Instances.Instances.FirstOrDefault();
        }
        finally
        {
            suppressInstanceDetailsReload = false;
        }
        var inspection = SelectedInstance is { } selected ? inspections?.GetValueOrDefault(selected.RootPath) : null;
        // A row retained after an I/O failure has no fresh inspection to authorize its details.
        bool retainedAfterReadFailure = SelectedInstance is not null && inspections is not null && inspection is null;
        UpdateSelectedInstanceDetails(previousSelection, SelectedInstance, inspection,
            deferLoading: deferLoading || retainedAfterReadFailure);
        if (retainedAfterReadFailure) IsLoadingInstanceDetails = false;
        PopulateSpeedrunInstances();
        PopulateDownloadBuilds();
        // Restore the speedrun selection only when the remembered instance actually is one.
        // Falling back to the first speedrun instance would otherwise overwrite the remembered
        // regular-instance selection and make "remember last instance" appear broken.
        SelectedSpeedrunInstance = Instances.SpeedrunInstances.FirstOrDefault(instance =>
            instance.Id == settings.CurrentInstanceId)
            ?? (settings.CurrentInstanceId is null ? Instances.SpeedrunInstances.FirstOrDefault() : null);
    }

    private static bool IsTemporaryInstanceReadFailure(Exception exception) =>
        exception is IOException or UnauthorizedAccessException;

    private bool CanRetainInstanceAfterScanFailure(InstanceRecord record, string scanRoot, GameId scanGame)
    {
        if (record.GameId != scanGame
            || !string.Equals(Path.GetDirectoryName(record.RootPath), Path.TrimEndingDirectorySeparator(Path.GetFullPath(scanRoot)), StringComparison.OrdinalIgnoreCase)
            || !GameDirectoryIntegrityChecker.Inspect(record.RootPath, gameId: scanGame).IsValid)
        {
            return false;
        }
        try
        {
            InstanceDirectory.RejectReparseAncestors(record.RootPath);
            InstanceDirectory.RejectReparseAncestors(InstanceSidecar.GetMetadataPath(record.RootPath, record.Id));
            InstanceDirectory.RejectReparseAncestors(paths.GetVersionDataRoot(scanRoot, scanGame));
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private void ClearInstanceProjection()
    {
        lastInstanceProjection = null;
        Instances.Instances.Clear();
        Instances.ApplyInstanceFilter();
        SelectedInstance = null;
        SelectedSpeedrunInstance = null;
        PopulateSpeedrunInstances();
        PopulateDownloadBuilds();
    }

    private (string Display, bool IsVanilla) ProjectInstanceLoader(LoaderState state, InstalledPackageReceipt? receipt) =>
        state == LoaderState.Vanilla && receipt is null
            ? (Loc["Vanilla"], true)
            : (receipt?.PackageId ?? state.ToString(), false);

    private InstanceItemViewModel ProjectInstanceItem(
        (InstanceRecord Record, LoaderState LoaderState, InstalledPackageReceipt? LoaderReceipt, int ModCount) item,
        CrystalflySettings settings)
    {
        var build = catalog.Builds.FirstOrDefault(candidate => candidate.GameId == item.Record.GameId && candidate.Id == item.Record.BuildId);
        var loader = ProjectInstanceLoader(item.LoaderState, item.LoaderReceipt);
        return new InstanceItemViewModel(
            item.Record,
            build?.DisplayVersion ?? (item.Record.DeclaredVersion is { } version
                ? string.Format(CultureInfo.CurrentCulture, Loc["DeclaredVersionFormat"], version)
                : Loc["UnknownBuild"]),
            loader.Display,
            item.ModCount,
            settings.FavoriteInstanceIds.Contains(item.Record.Id, StringComparer.Ordinal))
        {
            IsVanilla = loader.IsVanilla
        };
    }

    // Re-projects the instance list when the language or a LiveSplit binding changes
    // without re-scanning the game directory. The selected
    // instances are re-resolved to their new items but the details reload is suppressed:
    // re-selecting the same instance must not clear and reload the Mod list or presets
    // that were just refreshed against the new language.
    private void ReprojectInstances()
    {
        if (lastInstanceProjection is not { } discovered || discovered.Count == 0)
        {
            return;
        }
        var selectedId = SelectedInstance?.Id;
        var speedrunId = SelectedSpeedrunInstance?.Id;
        suppressInstanceDetailsReload = true;
        try
        {
            Instances.Instances.Clear();
            foreach (var item in discovered)
            {
                Instances.Instances.Add(ProjectInstanceItem(item, settings));
            }
            Instances.ApplyInstanceFilter();
            SelectedInstance = selectedId is null
                ? Instances.Instances.FirstOrDefault()
                : Instances.Instances.FirstOrDefault(instance => instance.Id == selectedId)
                    ?? Instances.Instances.FirstOrDefault();
            PopulateSpeedrunInstances();
            SelectedSpeedrunInstance = speedrunId is null
                ? (selectedId is null ? Instances.SpeedrunInstances.FirstOrDefault() : null)
                : Instances.SpeedrunInstances.FirstOrDefault(instance => instance.Id == speedrunId)
                    ?? (selectedId is null ? Instances.SpeedrunInstances.FirstOrDefault() : null);
        }
        finally
        {
            suppressInstanceDetailsReload = false;
        }
    }

    private void PopulateSpeedrunInstances()
    {
        Instances.SpeedrunInstances.Clear();
        foreach (InstanceItemViewModel instance in Instances.Instances.Where(instance => instance.IsSpeedrun))
        {
            Instances.SpeedrunInstances.Add(instance);
        }
        PopulateSpeedrunSourceInstances();
    }

    private void PopulateSpeedrunSourceInstances()
    {
        string? selectedId = SelectedSpeedrunSourceInstance?.Id;
        SpeedrunSourceInstances.Clear();
        if (IsHollowKnight && SelectedSpeedrunTemplate is null)
        {
            SelectedSpeedrunSourceInstance = null;
            return;
        }
        foreach (InstanceItemViewModel instance in Instances.Instances.Where(instance =>
                     instance.Record.Purpose == InstancePurpose.General
                     && instance.Record.GameId == SelectedGameId
                     && (IsSilksong || (string.Equals(instance.Record.BuildId, SelectedSpeedrunTemplate!.BuildId, StringComparison.Ordinal)
                         && instance.ModCount == 0
                         && instance.IsVanilla))))
        {
            SpeedrunSourceInstances.Add(instance);
        }
        SelectedSpeedrunSourceInstance = SpeedrunSourceInstances.FirstOrDefault(instance => instance.Id == selectedId)
            ?? SpeedrunSourceInstances.FirstOrDefault();
    }

    private async ValueTask<InstanceDeletionConditions> EvaluateInstanceDeletionConditionsAsync(
        string instanceId,
        CancellationToken cancellationToken)
    {
        var transactionsHealthy = true;
        try
        {
            await EnsureTransactionsHealthyAsync(cancellationToken);
        }
        catch (InvalidOperationException)
        {
            transactionsHealthy = false;
        }
        return new InstanceDeletionConditions
        {
            HasBlockingQueueTasks = DownloadCenter.DownloadQueue.Groups.Any(group =>
                string.Equals(
                    group.TargetInstanceId,
                    instanceId,
                    StringComparison.OrdinalIgnoreCase)
                && group.State is DownloadQueueGroupState.Pending
                    or DownloadQueueGroupState.Running
                    or DownloadQueueGroupState.WaitingForNetwork
                    or DownloadQueueGroupState.Failed),
            TransactionsHealthy = transactionsHealthy
        };
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task LaunchGameAsync() => LaunchGameCoreAsync(force: false);

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task ForceLaunchGameAsync() => LaunchGameCoreAsync(force: true);

    // The speedrun card can remain on A while the main launcher selects B. Resolve
    // the captured record against the active library, never against the launcher's selection.
    internal InstanceItemViewModel? ResolveSpeedrunActionTarget(InstanceItemViewModel? target)
    {
        if (lifetimeCancellation.IsCancellationRequested || !IsSpeedrunPage || !IsSpeedrunEnvironmentTab
            || target is null || target.Record != SelectedSpeedrunInstance?.Record
            || target.Record.GameId != SelectedGameId
            || target.Record.Purpose is not (InstancePurpose.OfficialSpeedrun or InstancePurpose.CustomSpeedrun)
            || !string.Equals(Path.GetDirectoryName(target.RootPath), Path.TrimEndingDirectorySeparator(VersionRoot),
                StringComparison.OrdinalIgnoreCase)
            || !Instances.SpeedrunInstances.Any(item => item.Record == target.Record)) return null;
        return Instances.Instances.FirstOrDefault(item => item.Record == target.Record);
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task LaunchSpeedrunGameAsync(InstanceItemViewModel? target)
    {
        if (!CanNavigate) return Task.CompletedTask;
        if (ResolveSpeedrunActionTarget(target) is not { } instance)
        {
            ErrorMessage = Loc["SpeedrunNoInstance"];
            return Task.CompletedTask;
        }
        return LaunchGameCoreAsync(force: false, speedrunTarget: instance);
    }

    private async Task LaunchGameCoreAsync(bool force, InstanceItemViewModel? speedrunTarget = null,
        Action? onProcessRegistered = null, string? protocolInstanceId = null)
    {
        if (launchOverride is not null && SelectedInstance is null && speedrunTarget is null && protocolInstanceId is null)
        {
            await launchOverride();
            return;
        }
        if (IsBusy || IsSwitchingGame) return;
        if (SaveEditor?.IsDirty == true)
        {
            ErrorMessage = Loc["SaveBeforeGameSwitch"];
            return;
        }
        if (GameConfig?.IsDirty == true)
        {
            // Re-enter the existing editor without resetting its tab or changing instances.
            CurrentPage = "Manage";
            ErrorMessage = Loc["ConfigSaveBeforeLaunch"];
            return;
        }
        ErrorMessage = null;
        if (protocolInstanceId is not null)
        {
            var target = SelectProtocolInstance(protocolInstanceId);
            if (!ReferenceEquals(SelectedInstance, target)) return;
        }
        if (speedrunTarget is not null)
        {
            SelectedInstance = speedrunTarget;
            if (SelectedInstance?.Record != speedrunTarget.Record) return;
        }
        if (SelectedInstance is not { } selected)
        {
            ErrorMessage = Loc["NoInstance"];
            return;
        }
        var record = selected.Record;
        var game = GameDefinition.Get(record.GameId);
        var executable = Path.Combine(record.RootPath, game.ExecutableName);
        if (runningInstancePaths.Contains(record.RootPath) || new InstanceProcessProbe(executable).IsRunning())
        {
            ErrorMessage = Loc["InstanceAlreadyRunning"];
            return;
        }
        var storageRoot = paths.GetVersionDataRoot(VersionRoot, record.GameId);
        var isolation = new LocalLowIsolationService(GetSharedLocalLowPath(), storageRoot);
        Process? process = null;
        var registered = false;
        var checkStartup = false;
        Loading.Start(Loc["LoadingLaunch"], record.Name, Loc["LoadingGameFiles"]);
        IsBusy = true;
        try
        {
            if (!await ReloadSelectedInstanceDetailsAsync() || !ReferenceEquals(selected, SelectedInstance)) return;
            if (speedrunTarget is not null && ResolveSpeedrunActionTarget(speedrunTarget) is null) return;
            if (force ? !LaunchPreflight.CanForceLaunch : !LaunchPreflight.CanLaunchNormally)
            {
                ErrorMessage ??= Loc["LaunchBlocked"];
                return;
            }
            if (launchOverride is not null)
            {
                await launchOverride();
                OpenBoundLiveSplit(record);
                return;
            }
            checkStartup = requiresSteamDesktop;
            if (checkStartup && steamDesktop.Inspect() is SteamDesktopState.Stopped or SteamDesktopState.Starting)
            {
                if (!await WaitForSteamDesktopAsync()) return;
                // A login or client update can take a while. Recheck the original target,
                // including its files and running processes, before touching its saves.
                if (!ReferenceEquals(selected, SelectedInstance) || !await ReloadSelectedInstanceDetailsAsync()
                    || !ReferenceEquals(selected, SelectedInstance) || !requiresSteamDesktop
                    || (speedrunTarget is not null && ResolveSpeedrunActionTarget(speedrunTarget) is null)
                    || (force ? !LaunchPreflight.CanForceLaunch : !LaunchPreflight.CanLaunchNormally))
                {
                    ErrorMessage ??= Loc["LaunchBlocked"];
                    return;
                }
            }
            await instanceOperationCoordinator.RunAsync(record.Id, async token =>
            {
                if (record.SpeedrunTemplateId is not null)
                {
                    Loading.Step(Loc["LoadingSpeedrunCheck"]);
                    await VerifySpeedrunLaunchAsync(record);
                }
                else await EnsureTransactionsHealthyAsync(token);
                Loading.Step(Loc["LoadingSaves"]);
                // Recover legacy switch-in journals before using the canonical saves directly.
                await isolation.InitializeBaselinesAsync([record.Id],
                    allowActiveSessionCompletion: !new SystemHollowKnightProcessProbe(game.ProcessName).IsRunning(), token);
                var launchInfo = new ProcessStartInfo(executable) { WorkingDirectory = record.RootPath, UseShellExecute = false };
                Loading.Step(Loc["LoadingDisplay"]);
                var displaySettings = await GameConfigurationEdit.LoadDisplayForLaunchAsync(
                    Path.Combine(storageRoot, "instances", record.Id), record.GameId, token);
                displaySettings.AddLaunchArguments(launchInfo, record.GameId);
                launchInfo.Environment["SteamAppId"] = game.SteamAppId.ToString(System.Globalization.CultureInfo.InvariantCulture);
                launchInfo.Environment["SteamGameId"] = game.SteamAppId.ToString(System.Globalization.CultureInfo.InvariantCulture);
                var savePath = isolation.GetInstanceLocalLowPath(record.Id);
                await GameDisplaySettingsStore.PrepareGameConfigAsync(displaySettings, record.RootPath, savePath, record.GameId, token);
                var profileId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(savePath.ToUpperInvariant())));
                Loading.Step(Loc["LoadingProcess"]);
                process = startGameProcess is not null
                    ? startGameProcess(launchInfo) ?? throw new InvalidOperationException("The game process did not start.")
                    : await WindowsIsolatedGameLauncher.StartAsync(launchInfo, savePath,
                        Path.Combine(paths.ApplicationDataRoot, "runtime-profiles", profileId), record.GameId, token, displaySettings);
            }, lifetimeCancellation.Token);
            registered = runningInstancePaths.Add(record.RootPath);
            NotifyRunningInstancesChanged();
            if (registered && process is not null) onProcessRegistered?.Invoke();
            if (!checkStartup) OpenBoundLiveSplit(record);
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException
            or UnauthorizedAccessException or Win32Exception or InvalidDataException or JsonException
            or NotSupportedException or TimeoutException)
        {
            ErrorMessage = Loc.ErrorMessageFor(exception);
        }
        finally { IsBusy = false; }
        if (process is null) return;
        try
        {
            using (process)
            {
                if (checkStartup)
                    await ObserveSteamGameStartupAsync(process, record, lifetimeCancellation.Token);
                await process.WaitForExitAsync(lifetimeCancellation.Token);
            }
        }
        catch (OperationCanceledException) when (lifetimeCancellation.IsCancellationRequested) { }
        finally
        {
            if (registered) runningInstancePaths.Remove(record.RootPath);
            if (!lifetimeCancellation.IsCancellationRequested)
            {
                NotifyRunningInstancesChanged();
                DownloadCenter.DownloadQueue.NotifyGameExited();
                catalogPackageQueueExecutor?.NotifyGameExited();
                // A refresh during play can leave GameAlreadyRunning in the old preflight.
                // Reopen Config only after the new inspection has cleared that stale lock.
                if (SelectedInstance?.Record == record && await ReloadSelectedInstanceDetailsAsync()
                    && CurrentManageTab == "Config" && GameConfig is null && !IsSelectedInstanceRunning)
                    await LoadGameConfigAsync();
            }
        }
    }

    private void NotifyRunningInstancesChanged()
    {
        IsGameRunning = runningInstancePaths.Count > 0;
        if (CurrentManageTab == "Config")
        {
            if (IsSelectedInstanceRunning) GameConfig = null;
            else _ = LoadGameConfigAsync();
        }
        OnPropertyChanged(nameof(IsSelectedInstanceRunning));
        OnPropertyChanged(nameof(IsSelectedSpeedrunInstanceRunning));
        OnPropertyChanged(nameof(LaunchReadinessTitle));
        OnPropertyChanged(nameof(LaunchReadinessHint));
        OnPropertyChanged(nameof(CanLaunch));
        OnPropertyChanged(nameof(CanAttemptLaunch));
    }

    private async Task<bool> ReloadSelectedInstanceDetailsAsync()
    {
        var selected = SelectedInstance;
        LaunchPreflight = new(false, false, false, false);
        if (selected is null || !Directory.Exists(VersionRoot))
        {
            ErrorMessage = selected is null
                ? Loc["NoInstance"]
                : Loc.ErrorMessageFor(new DirectoryNotFoundException(VersionRoot));
            return false;
        }
        long generation = Interlocked.Increment(ref detailsLoadGeneration);
        var previousCancellation = Interlocked.Exchange(ref detailsLoadCancellation, null);
        previousCancellation?.Cancel();
        previousCancellation?.Dispose();
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetimeCancellation.Token);
        detailsLoadCancellation = cancellation;
        IsLoadingInstanceDetails = true;
        detailsLoadTask = LoadInstanceDetailsAsync(selected.Record, generation, cancellation.Token, verifyGameFiles: true);
        await detailsLoadTask;
        return generation == Volatile.Read(ref detailsLoadGeneration)
            && ReferenceEquals(selected, SelectedInstance)
            && !cancellation.IsCancellationRequested;
    }

    [RelayCommand]
    private async Task SignInWithQrAsync()
    {
        if (lifetimeCancellation.IsCancellationRequested)
        {
            return;
        }
        if (IsOfflineMode)
        {
            IsSteamLoggedIn = false;
            SteamStatus = Loc["OfflineMode"];
            ErrorMessage = Loc["OfflineModeHint"];
            return;
        }

        var signInCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            lifetimeCancellation.Token);
        if (Interlocked.CompareExchange(ref steamSignInCancellation, signInCancellation, null) is not null)
        {
            signInCancellation.Dispose();
            return;
        }

        ErrorMessage = null;
        SteamStatus = Loc["SteamConnecting"];
        IsSteamLoggedIn = false;
        Interlocked.Exchange(ref steamQrChallengeReceived, 0);
        var gateTaken = false;
        try
        {
            await steamConnectionGate.WaitAsync(signInCancellation.Token);
            gateTaken = true;
            await DisposeCurrentSteamSessionAsync();
            RefreshTokenCredential credential = await ConnectWithQrRetryAsync(signInCancellation.Token);
            IsSteamLoggedIn = true;
            SteamStatus = credential.AccountName;
            QrCodeImage = null;
            await DownloadCenter.DownloadQueue.InitializeAsync(lifetimeCancellation.Token);
            await DownloadCenter.DownloadQueue.ResumeSteamDownloadsAsync(lifetimeCancellation.Token);
        }
        catch (Exception exception)
        {
            ErrorMessage = IsOfflineMode
                ? null
                : string.Format(CultureInfo.CurrentUICulture, Loc["SteamErrorPrefix"], Loc.ErrorMessageFor(exception));
            IsSteamLoggedIn = false;
            SteamStatus = IsOfflineMode ? Loc["OfflineMode"] : Loc["SteamNotSignedIn"];
            QrCodeImage = null;
            if (gateTaken)
            {
                try
                {
                    await DisposeCurrentSteamSessionAsync();
                }
                catch (Exception cleanupException)
                {
                    ErrorMessage += $" {Loc["CleanupFailed"]} {Loc.ErrorMessageFor(cleanupException)}";
                }
            }
        }
        finally
        {
            if (gateTaken)
            {
                steamConnectionGate.Release();
            }
            if (ReferenceEquals(
                Interlocked.CompareExchange(ref steamSignInCancellation, null, signInCancellation),
                signInCancellation))
            {
                signInCancellation.Dispose();
            }
        }
    }

    [RelayCommand]
    private void TogglePasswordLogin()
    {
        IsPasswordLoginVisible = !IsPasswordLoginVisible;
        if (!IsPasswordLoginVisible)
        {
            SteamPassword = string.Empty;
        }
    }

    [RelayCommand]
    private async Task SignInWithPasswordAsync()
    {
        if (lifetimeCancellation.IsCancellationRequested)
        {
            return;
        }
        if (IsOfflineMode)
        {
            IsSteamLoggedIn = false;
            SteamStatus = Loc["OfflineMode"];
            ErrorMessage = Loc["OfflineModeHint"];
            return;
        }
        if (string.IsNullOrWhiteSpace(SteamUsername) || string.IsNullOrEmpty(SteamPassword))
        {
            ErrorMessage = Loc["SteamCredentialsRequired"];
            return;
        }
        var submittedCredential = new SteamUsernameCredential(SteamUsername, SteamPassword);

        var signInCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            lifetimeCancellation.Token);
        if (Interlocked.CompareExchange(ref steamSignInCancellation, signInCancellation, null) is not null)
        {
            signInCancellation.Dispose();
            return;
        }

        ErrorMessage = null;
        SteamStatus = Loc["SteamConnecting"];
        IsSteamLoggedIn = false;
        var gateTaken = false;
        try
        {
            await steamConnectionGate.WaitAsync(signInCancellation.Token);
            gateTaken = true;
            await DisposeCurrentSteamSessionAsync();
            RefreshTokenCredential credential = await ConnectWithCredentialsCoreAsync(
                submittedCredential, signInCancellation.Token);
            await credentialStore.SaveAsync(
                submittedCredential,
                signInCancellation.Token);
            IsSteamLoggedIn = true;
            SteamStatus = credential.AccountName;
            QrCodeImage = null;
            IsPasswordLoginVisible = false;
            await DownloadCenter.DownloadQueue.InitializeAsync(lifetimeCancellation.Token);
            await DownloadCenter.DownloadQueue.ResumeSteamDownloadsAsync(lifetimeCancellation.Token);
        }
        catch (OperationCanceledException)
        {
            SteamStatus = Loc["SteamNotSignedIn"];
        }
        catch (Exception exception)
        {
            ErrorMessage = IsOfflineMode
                ? null
                : string.Format(CultureInfo.CurrentUICulture, Loc["SteamErrorPrefix"], Loc.ErrorMessageFor(exception));
            IsSteamLoggedIn = false;
            SteamStatus = IsOfflineMode ? Loc["OfflineMode"] : Loc["SteamNotSignedIn"];
            QrCodeImage = null;
            if (gateTaken)
            {
                try
                {
                    await DisposeCurrentSteamSessionAsync();
                }
                catch (Exception cleanupException)
                {
                    ErrorMessage += $" {Loc["CleanupFailed"]} {Loc.ErrorMessageFor(cleanupException)}";
                }
            }
        }
        finally
        {
            if (gateTaken)
            {
                steamConnectionGate.Release();
            }
            if (ReferenceEquals(
                Interlocked.CompareExchange(ref steamSignInCancellation, null, signInCancellation),
                signInCancellation))
            {
                signInCancellation.Dispose();
            }
        }
    }

    private async Task<RefreshTokenCredential> ConnectWithCredentialsCoreAsync(
        SteamUsernameCredential credential,
        CancellationToken cancellationToken)
    {
        if (passwordSignInOverride is not null)
        {
            return await passwordSignInOverride(credential.Username, credential.Password, cancellationToken);
        }
        steamSession = CreateSteamSession(includeQrEvents: false);
        return await steamSession.ConnectWithCredentialsAsync(
            credential.Username,
            credential.Password,
            cancellationToken);
    }

    private async Task TryReconnectSteamAsync()
    {
        if (IsOfflineMode
            || !File.Exists(Path.Combine(paths.ApplicationDataRoot, "steam-token.dat")))
        {
            return;
        }
        var gateTaken = false;
        try
        {
            await steamConnectionGate.WaitAsync(lifetimeCancellation.Token);
            gateTaken = true;
            for (var attempt = 1; attempt <= 3; attempt++)
            {
                try
                {
                    await DisposeCurrentSteamSessionAsync();
                    steamSession = CreateSteamSession(includeQrEvents: false);
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetimeCancellation.Token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(20));
                    var credential = await steamSession.ConnectWithStoredTokenAsync(timeout.Token);
                    IsSteamLoggedIn = true;
                    SteamStatus = credential.AccountName;
                    SteamNetworkStatus = FormatSteamNetworkStatus(systemProxy.Current);
                    await DownloadCenter.DownloadQueue.InitializeAsync(lifetimeCancellation.Token);
                    await DownloadCenter.DownloadQueue.ResumeSteamDownloadsAsync(lifetimeCancellation.Token);
                    return;
                }
                catch (Exception exception) when (
                    attempt < 3
                    && IsTransientSteamNetworkFailure(exception)
                    && !lifetimeCancellation.IsCancellationRequested)
                {
                    await DisposeCurrentSteamSessionAsync();
                    SteamStatus = Loc["SteamNetworkReconnecting"];
                    await Task.Delay(TimeSpan.FromSeconds(attempt), lifetimeCancellation.Token);
                }
            }
        }
        catch (Exception exception) when (!lifetimeCancellation.IsCancellationRequested)
        {
            if (gateTaken)
            {
                try
                {
                    await DisposeCurrentSteamSessionAsync();
                }
                catch (Exception)
                {
                }
            }
            SteamStatus = Loc["SteamNotSignedIn"];
            SteamNetworkStatus = FormatSteamNetworkFailure(exception);
        }
        finally
        {
            if (gateTaken)
            {
                steamConnectionGate.Release();
            }
        }
    }

    private async Task<RefreshTokenCredential> ConnectWithQrRetryAsync(CancellationToken cancellationToken)
    {
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                if (qrSignInOverride is not null)
                {
                    return await qrSignInOverride(cancellationToken);
                }
                steamSession = CreateSteamSession(includeQrEvents: true);
                return await steamSession.ConnectWithQrAsync(cancellationToken);
            }
            catch (Exception exception) when (
                attempt < 3
                && !cancellationToken.IsCancellationRequested
                && Volatile.Read(ref steamQrChallengeReceived) == 0
                && IsTransientSteamNetworkFailure(exception))
            {
                await DisposeCurrentSteamSessionAsync();
                SteamStatus = Loc["SteamNetworkReconnecting"];
                await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt), cancellationToken);
            }
        }

        throw new InvalidOperationException("Steam QR sign-in retry loop ended without a result.");
    }

    [RelayCommand]
    private async Task RefreshSteamNetworkAsync()
    {
        if (IsOfflineMode || lifetimeCancellation.IsCancellationRequested)
        {
            SteamNetworkStatus = Loc["OfflineMode"];
            return;
        }

        SystemProxySnapshot previous = systemProxy.Current;
        systemProxy.Refresh();
        SteamNetworkStatus = FormatSteamNetworkStatus(systemProxy.Current);
        if (File.Exists(Path.Combine(paths.ApplicationDataRoot, "steam-token.dat")))
        {
            if (previous == systemProxy.Current)
            {
                QueueSteamReconnect();
            }
            Task reconnect;
            lock (steamReconnectQueueLock)
            {
                reconnect = steamReconnectTask;
            }
            await reconnect;
            return;
        }

        Volatile.Read(ref steamSignInCancellation)?.Cancel();
        Task? signIn = SignInWithQrCommand.ExecutionTask;
        if (signIn is not null)
        {
            await signIn;
        }
        await SignInWithQrCommand.ExecuteAsync(null);
    }

    [RelayCommand]
    private async Task SignOutSteamAsync()
    {
        try
        {
            await DownloadCenter.DownloadQueue.InitializeAsync(lifetimeCancellation.Token);
            await DownloadCenter.DownloadQueue.PauseSteamDownloadsAsync(lifetimeCancellation.Token);
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException)
        {
            ErrorMessage = string.Format(CultureInfo.CurrentUICulture, Loc["SteamErrorPrefix"], Loc.ErrorMessageFor(exception));
        }
        finally
        {
            try
            {
                steamSession?.SignOut();
            }
            catch (Exception exception)
            {
                ErrorMessage = string.Format(CultureInfo.CurrentUICulture, Loc["SteamErrorPrefix"], Loc.ErrorMessageFor(exception));
            }
            IsSteamLoggedIn = false;
            SteamStatus = Loc["SteamNotSignedIn"];
            QrCodeImage = null;
            SteamUsername = string.Empty;
            SteamPassword = string.Empty;
            IsPasswordLoginVisible = false;
            try
            {
                credentialStore.Delete();
            }
            catch (Exception exception)
            {
                ErrorMessage = string.Format(CultureInfo.CurrentUICulture, Loc["SteamErrorPrefix"], Loc.ErrorMessageFor(exception));
            }
        }
    }

    [RelayCommand]
    private async Task DownloadBuildAsync()
    {
        if (downloadOverride is not null)
        {
            downloadCancellation = new CancellationTokenSource();
            try
            {
                await downloadOverride(downloadCancellation.Token);
            }
            catch (OperationCanceledException)
            {
                DownloadStatus = Loc["DownloadCancelled"];
            }
            catch (Exception exception)
            {
                ErrorMessage = string.Format(CultureInfo.CurrentUICulture, Loc["SteamErrorPrefix"], Loc.ErrorMessageFor(exception));
                DownloadStatus = Loc["DownloadFailed"];
            }
            finally
            {
                downloadCancellation.Dispose();
                downloadCancellation = null;
            }
            return;
        }

        try
        {
            ErrorMessage = null;
            await EnqueueSteamBuildAsync();
        }
        catch (Exception exception)
        {
            ErrorMessage = string.Format(CultureInfo.CurrentUICulture, Loc["SteamErrorPrefix"], Loc.ErrorMessageFor(exception));
            DownloadStatus = Loc["QueueStateFailed"];
        }
    }

    internal static string FormatDownloadStatus(SteamDownloadProgress progress)
    {
        ArgumentNullException.ThrowIfNull(progress);
        return string.Format(
            CultureInfo.InvariantCulture,
            "{0} · {1} / {2} · {3:0}%\n{4}",
            FormatByteAmount(progress.BytesPerSecond, perSecond: true),
            FormatByteAmount(progress.CompletedBytes, perSecond: false),
            FormatByteAmount(progress.TotalBytes, perSecond: false),
            progress.Fraction * 100,
            progress.CurrentFile);
    }

    private static string FormatByteAmount(double bytes, bool perSecond)
    {
        const double Kilobyte = 1024;
        const double Megabyte = Kilobyte * 1024;
        const double Gigabyte = Megabyte * 1024;
        double value;
        string unit;
        if (bytes >= Gigabyte)
        {
            value = bytes / Gigabyte;
            unit = "GB";
        }
        else if (bytes >= Megabyte)
        {
            value = bytes / Megabyte;
            unit = "MB";
        }
        else if (bytes >= Kilobyte)
        {
            value = bytes / Kilobyte;
            unit = "KB";
        }
        else
        {
            value = bytes;
            unit = "B";
        }

        return string.Format(
            CultureInfo.InvariantCulture,
            "{0:0.#} {1}{2}",
            value,
            unit,
            perSecond ? "/s" : string.Empty);
    }

    [RelayCommand]
    private void CancelDownload() => downloadCancellation?.Cancel();

    [RelayCommand]
    private async Task InstallOrSwitchLoaderAsync()
    {
        if (SelectedInstance is null || SelectedLoader is null)
        {
            ErrorMessage = Loc["SelectLoader"];
            return;
        }

        await RunInstanceMutationAsync("LoadingLoaderChanges", Loc["LoadingLoader"], async record =>
        {
            var manager = CreateLoaderManager(record);
            var state = await manager.GetStateAsync();
            var receipt = await manager.GetReceiptAsync();
            if (state == LoaderState.Conflict)
            {
                throw new InvalidOperationException(Loc["LoaderConflict"]);
            }
            if (state == LoaderState.BepInEx && receipt is null)
            {
                throw new InvalidOperationException(Loc["ExternalLoaderBlocked"]);
            }
            if (state == LoaderState.Drifted)
            {
                if (receipt is null)
                {
                    throw new InvalidOperationException(Loc["ExternalLoaderBlocked"]);
                }
                if (!string.Equals(receipt?.PackageId, SelectedLoader.Id, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(Loc["RepairBeforeSwitch"]);
                }
                Loading.Step($"{Loc["LoadingLoaderRepair"]} · {SelectedLoader.Name} {SelectedLoader.Version}");
                await manager.RepairFromUriAsync(SelectedLoader);
            }
            else if (state == LoaderState.Vanilla)
            {
                Loading.Step($"{Loc["LoadingLoaderInstall"]} · {SelectedLoader.Name} {SelectedLoader.Version}");
                await manager.InstallFromUriAsync(SelectedLoader);
            }
            else if (!string.Equals(receipt?.PackageId, SelectedLoader.Id, StringComparison.OrdinalIgnoreCase))
            {
                if ((await CreateModManager(record).GetInstalledAsync()).Count != 0)
                {
                    throw new InvalidOperationException(Loc["LoaderSwitchBlockedByMods"]);
                }
                Loading.Step($"{Loc["LoadingLoaderSwitch"]} · {SelectedLoader.Name} {SelectedLoader.Version}");
                await manager.SwitchFromUriAsync(SelectedLoader);
            }
        });
    }

    [RelayCommand]
    private async Task RepairLoaderAsync()
    {
        if (SelectedInstance is null)
        {
            ErrorMessage = Loc["NoInstance"];
            return;
        }

        await RunInstanceMutationAsync("LoadingLoaderRepair", Loc["LoadingLoader"], async record =>
        {
            var manager = CreateLoaderManager(record);
            var receipt = await manager.GetReceiptAsync();
            if (receipt is not null)
            {
                var receiptedLoader = FindCatalogLoader(receipt.PackageId, record.BuildId)
                    ?? throw new InvalidOperationException(Loc["LoaderRepairPackageUnavailable"]);
                Loading.Step($"{receiptedLoader.Name} {receiptedLoader.Version}");
                await manager.RepairFromUriAsync(receiptedLoader);
                return;
            }

            var loaderIds = (await CreateModManager(record).GetInstalledAsync())
                .Select(mod => mod.LoaderId)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (loaderIds.Length != 1
                || FindCatalogLoader(loaderIds[0], record.BuildId) is not { } orphanedLoader)
            {
                throw new InvalidOperationException(Loc["LoaderRepairIdentityUnknown"]);
            }

            Loading.Step($"{orphanedLoader.Name} {orphanedLoader.Version}");
            if (await manager.GetStateAsync() == LoaderState.Vanilla)
            {
                await manager.InstallFromUriAsync(orphanedLoader);
            }
            else
            {
                await manager.RecoverFromUriAsync(orphanedLoader);
            }
        });
    }

    [RelayCommand]
    private async Task UninstallLoaderAsync()
    {
        if (SelectedInstance is null)
        {
            ErrorMessage = Loc["NoInstance"];
            return;
        }
        await UninstallInstanceLoaderAsync(SelectedInstance.Record);
    }

    internal Task UninstallInstanceLoaderAsync(InstanceRecord instance) =>
        RunInstanceMutationAsync("LoadingLoaderRemove", Loc["LoadingCheckMods"], async record =>
        {
            if ((await CreateModManager(record).GetInstalledAsync(lifetimeCancellation.Token)).Count != 0)
            {
                throw new InvalidOperationException(Loc["LoaderUninstallBlockedByMods"]);
            }
            Loading.Step(Loc["LoadingRemoveLoaderFiles"]);
            await CreateLoaderManager(record).UninstallAsync(lifetimeCancellation.Token);
        }, instance);

    [RelayCommand]
    private async Task ImportLocalLoaderAsync()
    {
        if (SelectedInstance is null || !File.Exists(LocalLoaderManifestPath))
        {
            ErrorMessage = Loc["LocalLoaderManifestRequired"];
            return;
        }
        await RunInstanceMutationAsync("LoadingLoaderImport", Path.GetFileName(LocalLoaderManifestPath), async record =>
        {
            var package = await LocalLoaderPackageManifest.LoadAsync(
                LocalLoaderManifestPath,
                record.BuildId);
            await CreateLoaderManager(record).InstallLocalFromFileAsync(package);
            LocalLoaderManifestPath = string.Empty;
            SetLoaderVerificationStatus("UnverifiedLocalLoader");
        });
    }

    [RelayCommand]
    private async Task RepairSelectedMarketModAsync()
    {
        if (SelectedMarketInstalledMod is not { CanReinstall: true, CatalogManifest: { } manifest })
        {
            return;
        }

        await RunInstanceMutationAsync("LoadingModRepair", manifest.Name, record =>
            CreateModManager(record).RepairFromUriAsync(manifest));
    }

    [RelayCommand]
    private void OpenSelectedModLogs()
    {
        if (SelectedInstance is null || SelectedMarketInstalledMod is null)
        {
            return;
        }
        CurrentPage = "Manage";
        CurrentManageTab = "Logs";
    }

    [RelayCommand]
    private async Task DeleteSelectedModGlobalSettingsAsync()
    {
        if (SelectedInstance is null
            || SelectedMarketMod is not { } manifest
            || !CanAccessSelectedModGlobalSettings)
        {
            return;
        }

        await DeleteModGlobalSettingsAsync(SelectedInstance.Record, manifest, VersionRoot);
    }

    internal async Task DeleteModGlobalSettingsAsync(
        InstanceRecord instance,
        ModManifest manifest,
        string versionRoot)
    {
        try
        {
            await instanceOperationCoordinator.RunAsync(instance.Id, async cancellationToken =>
            {
                var deleted = await CreateGlobalModSettingsService(versionRoot).DeleteAsync(
                    instance.Id,
                    [manifest],
                    cancellationToken);
                if (deleted == 0)
                {
                    throw new FileNotFoundException("The selected Mod does not have global settings.");
                }
            }, lifetimeCancellation.Token);
            lifetimeCancellation.Token.ThrowIfCancellationRequested();
            UpdateSelectedMarketInstallationState();
            NotifyOperationCompleted();
        }
        catch (OperationCanceledException) when (lifetimeCancellation.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is IOException
            or InvalidDataException
            or UnauthorizedAccessException
            or InvalidOperationException)
        {
            ErrorMessage = Loc.ErrorMessageFor(exception);
        }
    }

    internal string? ResolveSelectedModGlobalSettingsPath()
    {
        if (SelectedInstance is null
            || SelectedMarketMod is not { } manifest
            || !CanAccessSelectedModGlobalSettings)
        {
            return null;
        }
        return CreateGlobalModSettingsService().ResolveFile(SelectedInstance.Id, manifest).FilePath;
    }

    [RelayCommand]
    private async Task AcknowledgeLaunchWarningsAsync()
    {
        if (SelectedInstance is null)
        {
            return;
        }
        var instanceId = SelectedInstance.Id;
        var issues = LaunchPreflight.Issues;
        await FlushSettingsSavesAsync();
        var acknowledgements = settings.ModHealthAcknowledgements.ToList();
        var knownFingerprints = acknowledgements
            .Select(item => item.Fingerprint)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var issue in issues.Where(issue =>
                     issue.Severity == LaunchIssueSeverity.Warning
                     && !issue.IsAcknowledged
                     && (issue.Code != LaunchIssueCode.LoaderCompatibilityUnverified || issue.CurrentFileSha256 is not null)
                     && (!string.IsNullOrWhiteSpace(issue.SubjectModId)
                         || !string.IsNullOrWhiteSpace(issue.SubjectLoaderId))))
        {
            var acknowledgement = ModHealthAcknowledgement.Create(instanceId, issue);
            if (knownFingerprints.Add(acknowledgement.Fingerprint))
            {
                acknowledgements.Add(acknowledgement);
            }
        }
        CaptureGameWorkspace();
        try
        {
            await SaveSettingsWithLockAsync(settings with { ModHealthAcknowledgements = acknowledgements }, lifetimeCancellation.Token);
        }
        catch (Exception exception) when (IsExpectedSettingsException(exception))
        {
            ErrorMessage = Loc.ErrorMessageFor(exception);
            return;
        }
        settings = settings with { ModHealthAcknowledgements = acknowledgements };
        await QueueSettingsSave();
        if (SelectedInstance?.Id != instanceId) return;
        LaunchPreflight = LaunchPreflight with
        {
            Issues = LaunchPreflight.Issues.Select(issue =>
                issue.Severity == LaunchIssueSeverity.Warning
                    && (issue.SubjectModId is not null || issue.SubjectLoaderId is not null)
                    && acknowledgements.Any(acknowledgement => acknowledgement.Matches(instanceId, issue))
                    ? issue with { IsAcknowledged = true }
                    : issue).ToArray()
        };
    }

    [RelayCommand]
    private async Task CreateSnapshotAsync()
    {
        if (SelectedInstance is null || string.IsNullOrWhiteSpace(SnapshotName))
        {
            ErrorMessage = Loc["SnapshotNameRequired"];
            return;
        }
        await RunInstanceMutationAsync("LoadingSnapshotNew", SnapshotName, async record =>
        {
            await CreateSnapshotService().CreateAsync(record.Id, SnapshotName);
            SnapshotName = string.Empty;
        });
    }

    [RelayCommand]
    private async Task RestoreSnapshotAsync()
    {
        if (SelectedInstance is null || SelectedSnapshot is null)
        {
            ErrorMessage = Loc["SelectSnapshot"];
            return;
        }
        await RestoreNamedSnapshotAsync(SelectedInstance.Record, SelectedSnapshot.Id, VersionRoot);
    }

    private string SnapshotLabel(string id) => Snapshots.FirstOrDefault(snapshot => snapshot.Id == id)?.Name ?? id;

    internal Task RestoreNamedSnapshotAsync(InstanceRecord instance, string snapshotId, string versionRoot) =>
        RunInstanceMutationAsync("LoadingSnapshotRestore", SnapshotLabel(snapshotId), record => CreateSnapshotService(versionRoot)
            .RestoreAsync(record.Id, snapshotId, lifetimeCancellation.Token), instance);

    [RelayCommand]
    private async Task DeleteSnapshotAsync()
    {
        if (SelectedInstance is null || SelectedSnapshot is null)
        {
            ErrorMessage = Loc["SelectSnapshot"];
            return;
        }
        await DeleteNamedSnapshotAsync(SelectedInstance.Record, SelectedSnapshot.Id, VersionRoot);
    }

    internal async Task DeleteNamedSnapshotAsync(InstanceRecord instance, string snapshotId, string versionRoot)
    {
        var deleted = false;
        await RunInstanceMutationAsync("LoadingSnapshotDelete", SnapshotLabel(snapshotId), async record =>
        {
            await CreateSnapshotService(versionRoot).DeleteAsync(record.Id, snapshotId, lifetimeCancellation.Token);
            deleted = true;
        }, instance);
        if (deleted && SelectedInstance?.Record == instance
            && string.Equals(VersionRoot, versionRoot, StringComparison.OrdinalIgnoreCase)
            && SelectedSnapshot?.Id == snapshotId)
        {
            SelectedSnapshot = null;
        }
    }

    [RelayCommand]
    private Task EditSaveAsync(string? snapshotId) => OpenSaveEditorAsync(snapshotId, null);

    private async Task<SaveEditorViewModel?> OpenSaveEditorAsync(string? snapshotId, string? slot)
    {
        var selected = SelectedInstance;
        if (SaveEditor?.IsDirty == true) { ErrorMessage = Loc["SaveBeforeGameSwitch"]; return null; }
        var root = VersionRoot;
        if (selected is null || IsGameRunning || string.IsNullOrWhiteSpace(root))
        {
            return null;
        }

        string? targetSnapshotId;
        string sourceLabel;
        if (string.IsNullOrWhiteSpace(snapshotId)
            || string.Equals(snapshotId, "current", StringComparison.OrdinalIgnoreCase))
        {
            targetSnapshotId = null;
            sourceLabel = selected.Name;
        }
        else
        {
            targetSnapshotId = snapshotId;
            sourceLabel = Snapshots.FirstOrDefault(snapshot => snapshot.Id == snapshotId)?.Name
                ?? snapshotId;
        }

        var editor = new SaveEditorViewModel(
            CreateSnapshotService(root),
            selected.Id,
            targetSnapshotId,
            sourceLabel,
            Loc, selected.Record.GameId, selected.Record.BuildId);
        editor.OperationErrorChanged += exception =>
        {
            if (exception is not null) errorReporter.Capture(exception, Crystalfly.Core.Diagnostics.ErrorOperation.SaveWrite);
            if (ReferenceEquals(SaveEditor, editor))
            {
                ErrorMessage = exception is null ? null : Loc.ErrorMessageFor(exception);
            }
        };
        SaveEditor = editor;
        try
        {
            await editor.InitializeAsync(lifetimeCancellation.Token, slot);
            if (SelectedInstance?.Record != selected.Record || VersionRoot != root || IsGameRunning)
            {
                if (ReferenceEquals(SaveEditor, editor))
                {
                    SaveEditor = null;
                }
            }
        }
        catch (OperationCanceledException) when (lifetimeCancellation.IsCancellationRequested)
        {
            if (ReferenceEquals(SaveEditor, editor))
            {
                SaveEditor = null;
            }
        }
        catch (Exception exception) when (
            exception is IOException
                or InvalidDataException
                or UnauthorizedAccessException
                or CryptographicException or JsonException or FormatException)
        {
            errorReporter.Capture(exception, Crystalfly.Core.Diagnostics.ErrorOperation.SaveRead);
            if (ReferenceEquals(SaveEditor, editor))
            {
                SaveEditor = null;
                ErrorMessage = Loc.ErrorMessageFor(exception);
            }
        }
        return ReferenceEquals(SaveEditor, editor) ? editor : null;
    }

    [RelayCommand]
    private void ExitSaveEditor()
    {
        if (SaveEditor?.IsDirty == true) { ErrorMessage = Loc["SaveBeforeGameSwitch"]; return; }
        SaveEditor = null;
        RefreshSaveGallery(force: true);
    }

    [RelayCommand]
    private async Task CreateSpeedrunEnvironmentAsync()
    {
        if (IsSilksong)
        {
            await CreateSilksongSpeedrunInstanceAsync();
            return;
        }
        if (SelectedSpeedrunTemplate is not { } template || !Directory.Exists(VersionRoot))
        {
            ErrorMessage = Loc["SelectSpeedrunTemplate"];
            return;
        }
        if (IsMutationBlocked())
        {
            return;
        }

        // The create picker and the active environment are independent and can change during I/O.
        var mode = EffectiveSaveStatesMode(template.BuildId, RuntimePatchesSaveStatesMode);
        var sourceId = SelectedSpeedrunSourceInstance?.Id;
        var requestCatalog = catalog;
        Loading.Start(Loc["LoadingSpeedrun"], template.Name, Loc["LoadingSource"]);
        var cloneProgress = Loading.TrackClone(Loc);
        IsBusy = true;
        ErrorMessage = null;
        string? createdRoot = null;
        string? createdRuntimePatchesConfigurationPath = null;
        InstanceRecord? createdInstance = null;
        try
        {
            await instanceOperationCoordinator.RunAsync(
                "transactions",
                async cancellationToken =>
                {
                    if (new SystemHollowKnightProcessProbe(SelectedGame.ProcessName).IsRunning())
                    {
                        throw new InvalidOperationException(Loc["CloseGameFirst"]);
                    }
                    await EnsureTransactionsHealthyAsync();
                    var source = await FindVanillaSourceAsync(template.BuildId, sourceId)
                        ?? throw new InvalidOperationException(Loc["NoVanillaSource"]);
                    var name = string.IsNullOrWhiteSpace(SpeedrunEnvironmentName)
                        ? UniqueInstanceName(string.Format(Loc["SpeedrunDefaultNameFormat"], template.Name))
                        : SpeedrunEnvironmentName.Trim();
                    var clone = await Task.Run(() => InstanceCloneService.CloneAsync(
                        source.RootPath, name, Guid.NewGuid().ToString("N"), cancellationToken,
                        shareContent: true, progress: cloneProgress), cancellationToken);
                    createdRoot = clone.RootPath;
                    if (template.RequiredAssetIds.Count > 0)
                    {
                        Loading.Step(Loc["LoadingSpeedrunAssets"]);
                        await ProvisionSpeedrunEnvironmentAsync(new SpeedrunProvisioningRequest
                        {
                            Catalog = requestCatalog,
                            TemplateId = template.Id,
                            SaveStatesMode = mode,
                            InstanceRoot = clone.RootPath,
                            TransactionRoot = Path.Combine(paths.GetVersionDataRoot(VersionRoot, SelectedGameId), "transactions"),
                            PackageCacheRoot = Path.Combine(paths.GetVersionDataRoot(VersionRoot, SelectedGameId), "packages"),
                            HttpClient = packageHttpClient
                        });
                    }
                    clone = clone with
                    {
                        Purpose = template.IsOfficial
                            ? InstancePurpose.OfficialSpeedrun
                            : InstancePurpose.CustomSpeedrun,
                        ProvisioningMode = InstanceProvisioningMode.FullCopy,
                        LoaderId = null,
                        SpeedrunTemplateId = template.Id,
                        SpeedrunRulesRevision = template.RulesRevision,
                        SpeedrunSaveStatesMode = mode,
                        LoadNormaliserSeconds = null
                    };
                    var isolation = new LocalLowIsolationService(
                        GetSharedLocalLowPath(),
                        paths.GetVersionDataRoot(VersionRoot, SelectedGameId));
                    createdRuntimePatchesConfigurationPath = GetRuntimePatchesConfigurationPath(clone);
                    Loading.Step(Loc["LoadingSaves"]);
                    await isolation.InitializeBaselinesAsync([clone.Id], cancellationToken: cancellationToken);
                    await RuntimePatchesConfiguration.WriteAsync(
                        createdRuntimePatchesConfigurationPath,
                        RuntimePatchesPolicy.Normalize(
                            template.BuildId,
                            mode,
                            new RuntimePatchesConfiguration()),
                        cancellationToken);
                    await InstanceSidecar.SaveAsync(clone, cancellationToken);
                    createdInstance = clone;
                    createdRoot = null;
                },
                lifetimeCancellation.Token);
            var clone = createdInstance
                ?? throw new InvalidOperationException(Loc["ErrorSpeedrunNotCreated"]);
            SetSpeedrunReminder(
                template.IsOfficial
                    && requestCatalog.SpeedrunFileManifests.Any(manifest => manifest.Id == template.FileManifestId)
                        ? "SpeedrunNeedsVerification"
                        : "SpeedrunUnverified",
                visible: false);
            SpeedrunReportPath = null;
            SpeedrunReminderIsError = false;
            SpeedrunEnvironmentName = string.Empty;
            await RefreshAsync();
            SelectedInstance = Instances.Instances.FirstOrDefault(instance => instance.Id == clone.Id);
            SelectedSpeedrunInstance = Instances.SpeedrunInstances.FirstOrDefault(instance => instance.Id == clone.Id);
        }
        catch (Exception exception) when (exception is IOException
            or InvalidDataException
            or InvalidOperationException
            or UnauthorizedAccessException
            or ArgumentException
            or HttpRequestException
            or TimeoutException
            or OperationCanceledException)
        {
            bool preserveForRecovery = exception is SpeedrunRecoveryRequiredException;
            if (!preserveForRecovery && createdRoot is not null)
            {
                preserveForRecovery = await SpeedrunEnvironmentProvisioner.RequiresManualRecoveryAsync(
                    Path.Combine(paths.GetVersionDataRoot(VersionRoot, SelectedGameId), "transactions"),
                    createdRoot);
            }
            if (!preserveForRecovery && createdRuntimePatchesConfigurationPath is not null)
            {
                try
                {
                    string? configurationDirectory = Path.GetDirectoryName(createdRuntimePatchesConfigurationPath);
                    if (configurationDirectory is not null && Directory.Exists(configurationDirectory))
                    {
                        Directory.Delete(configurationDirectory, recursive: true);
                    }
                }
                catch (Exception cleanupException) when (cleanupException is IOException or UnauthorizedAccessException)
                {
                    ErrorMessage = Loc.ErrorMessageFor(cleanupException);
                }
            }
            if (!preserveForRecovery && createdRoot is not null && Directory.Exists(createdRoot))
            {
                try
                {
                    Directory.Delete(createdRoot, recursive: true);
                    await new SharedGameContentStore(VersionRoot).CollectUnusedAsync();
                }
                catch (Exception cleanupException) when (cleanupException is IOException or UnauthorizedAccessException)
                {
                    ErrorMessage = Loc.ErrorMessageFor(cleanupException);
                }
            }
            if (!lifetimeCancellation.IsCancellationRequested)
            {
                ErrorMessage = string.IsNullOrWhiteSpace(ErrorMessage)
                    ? Loc.ErrorMessageFor(exception)
                    : $"{Loc.ErrorMessageFor(exception)} {ErrorMessage}";
                if (preserveForRecovery)
                {
                    ErrorMessage += $" {Loc["RecoveryNeedsAttention"]}";
                }
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand] private void ClearInstanceSearch() => SearchText = string.Empty;

    partial void OnSearchTextChanged(string value) => Instances.ApplyInstanceFilter();

    partial void OnMarketSearchTextChanged(string value) => ApplyMarketFilters();

    partial void OnSelectedMarketBuildOptionChanged(SettingOption<string>? value) => ApplyMarketFilters();

    partial void OnSelectedMarketLoaderOptionChanged(SettingOption<string>? value) => ApplyMarketFilters();

    partial void OnSelectedMarketSourceOptionChanged(SettingOption<string>? value) => ApplyMarketFilters();

    partial void OnSelectedMarketTagOptionChanged(SettingOption<string>? value) => ApplyMarketFilters();

    partial void OnSelectedMarketActivityOptionChanged(SettingOption<MarketActivityFilter>? value) =>
        ApplyMarketFilters();

    partial void OnIsOfflineModeChanged(bool value)
    {
        diagnostics?.Configure(settings.ErrorReportingEnabled, value, diagnosticSettingsLoaded);
        networkPolicy.SetOffline(value);
        thunderstore?.RefreshInstallAction();
        if (value)
        {
            Volatile.Read(ref steamSignInCancellation)?.Cancel();
            steamOfflineTransitionTask = DisconnectSteamForOfflineAsync();
        }
        else
        {
            QueueSteamReconnect(downloadsOnly: true);
        }
        if (value == settings.OfflineMode)
        {
            return;
        }
        settings = settings with { OfflineMode = value };
        _ = QueueSettingsSave();
    }

    private async Task DisconnectSteamForOfflineAsync()
    {
        var gateTaken = false;
        try
        {
            await steamConnectionGate.WaitAsync(lifetimeCancellation.Token);
            gateTaken = true;
            await DisposeCurrentSteamSessionAsync();
            IsSteamLoggedIn = false;
            SteamStatus = Loc["OfflineMode"];
            QrCodeImage = null;
        }
        catch (OperationCanceledException) when (lifetimeCancellation.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            ErrorMessage = string.Format(CultureInfo.CurrentUICulture, Loc["SteamErrorPrefix"], Loc.ErrorMessageFor(exception));
        }
        finally
        {
            if (gateTaken)
            {
                steamConnectionGate.Release();
            }
        }
    }

    partial void OnSelectedLogFileChanged(InstanceLogFile? value)
    {
        LogContent = string.Empty;
        if (value is not null)
        {
            _ = LoadLogAsync(value);
        }
    }

    partial void OnSelectedInstanceChanged(InstanceItemViewModel? oldValue, InstanceItemViewModel? newValue) =>
        UpdateSelectedInstanceDetails(oldValue, newValue);

    private void UpdateSelectedInstanceDetails(InstanceItemViewModel? oldValue, InstanceItemViewModel? newValue,
        InstanceScanInspection? inspection = null, bool deferLoading = false)
    {
        var value = newValue;
        OnPropertyChanged(nameof(IsSelectedInstanceRunning));
        if (!suppressInstanceDetailsReload && SaveEditor?.IsDirty == true
            && (!SameSaveInstance(oldValue?.Record, value?.Record)
                || SaveGallery is { } opened && opened.VersionRoot != VersionRoot))
        {
            suppressInstanceDetailsReload = true;
            SelectedInstance = oldValue;
            suppressInstanceDetailsReload = false;
            ErrorMessage = Loc["SaveBeforeGameSwitch"];
            return;
        }
        Instances.RefreshListSelectedInstance();
        // A language-switch re-projection re-resolves the selection to a new item
        // instance without clearing and reloading the already-localized details.
        if (suppressInstanceDetailsReload)
        {
            return;
        }
        if (thunderstore is not null) _ = thunderstore.SetContextAsync(refreshInstalled: false);
        var snapshotToRestore = SameSaveInstance(oldValue?.Record, value?.Record) ? SelectedSnapshot : null;
        long generation = Interlocked.Increment(ref detailsLoadGeneration);
        var previousLoadCancellation = Interlocked.Exchange(ref detailsLoadCancellation, null);
        previousLoadCancellation?.Cancel();
        previousLoadCancellation?.Dispose();
        GameConfig = null;
        if (SaveEditor is { IsDirty: true } draft)
            draft.UpdateTargetVersion(value?.Record.BuildId);
        else
            SaveEditor = null;
        IsLoadingInstanceDetails = value is not null;
        AvailableLoaders.Clear();
        SelectedLoader = null;
        ModManagement.ClearAvailableMods();
        ModManagement.ClearInstalledMods();
        Snapshots.Clear();
        UnavailableSnapshotPaths = null;
        if (SaveEditor?.IsDirty != true)
        {
            SelectedSnapshot = null;
            RefreshSaveGallery(force: true);
        }
        lock (presetCollectionGate)
        {
            ModPresets.Clear();
            SelectedPreset = null;
            VisibleModPacks.Clear();
            VisibleSelectedModPackEntries.Clear();
        }
        HasPresetRestorePoint = false;
        UpdateSelectedMarketInstallationState();
        currentLoaderInspection = new LoaderInspection
        {
            State = LoaderState.Vanilla,
            Ownership = LoaderOwnership.None
        };
        InstanceLogs.Clear();
        SelectedLogFile = null;
        LaunchPreflight = new(false, false, false, false);
        Settings.QueueBackgroundAppearanceRefresh();
        if (value is not null)
        {
            foreach (var loader in catalog.Loaders.Where(loader => loader.GameId == value.Record.GameId && LoaderBuildCompatibility.CanInstall(loader, value.Record.BuildId)))
            {
                AvailableLoaders.Add(loader);
            }
            if (AvailableLoaders.Count == 1)
            {
                SelectedLoader = AvailableLoaders[0];
            }
            ModManagement.ReplaceAvailableMods(value.Record);
            settings = settings with { CurrentInstanceId = value.Id };
            _ = QueueSettingsSave();
            if (!Directory.Exists(VersionRoot))
            {
                IsLoadingInstanceDetails = false;
                return;
            }
            if (deferLoading) return;
            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetimeCancellation.Token);
            detailsLoadCancellation = cancellation;
            detailsLoadTask = LoadInstanceDetailsAsync(value.Record, generation, cancellation.Token,
                snapshotToRestore: snapshotToRestore, scanInspection: inspection);
            if (CurrentManageTab == "Config")
            {
                _ = LoadGameConfigAsync();
            }
        }
    }

    [RelayCommand]
    private async Task ReinstallSpeedrunEnvironmentAsync()
    {
        if (SelectedSpeedrunInstance is not { } selected
            || !IsRuntimePatchesConfigurationEditable)
            return;

        // Never install the template currently chosen for creating a different environment.
        var template = ResolveSpeedrunTemplate(selected.Record);
        if (template is null || IsMutationBlocked())
        {
            if (template is null) ErrorMessage = Loc["SpeedrunTemplateMissing"];
            RestoreInstalledMode(selected);
            return;
        }

        var storage = paths.GetVersionDataRoot(VersionRoot, selected.Record.GameId);
        var request = new SpeedrunProvisioningRequest
        {
            Catalog = catalog,
            TemplateId = template.Id,
            SaveStatesMode = RuntimePatchesSaveStatesMode,
            InstanceRoot = selected.RootPath,
            TransactionRoot = Path.Combine(storage, "transactions"),
            PackageCacheRoot = Path.Combine(storage, "packages"),
            HttpClient = packageHttpClient,
            Reinstall = new SpeedrunReinstall(selected.Id, CurrentRuntimePatchesConfiguration())
        };
        Loading.Start(Loc["LoadingSpeedrunReinstall"], selected.Name, Loc["LoadingRecovery"]);
        IsBusy = true;
        ErrorMessage = null;
        try
        {
            await instanceOperationCoordinator.RunAsync(
                selected.Id,
                async cancellationToken =>
                {
                    await EnsureTransactionsHealthyAsync();
                    if (new SystemHollowKnightProcessProbe(SelectedGame.ProcessName).IsRunning())
                    {
                        throw new InvalidOperationException(Loc["CloseGameFirst"]);
                    }
                    await runtimePatchesConfigurationSaveLock.WaitAsync(cancellationToken);
                    try
                    {
                        Loading.Step(Loc["LoadingSpeedrunAssets"]);
                        await ProvisionSpeedrunEnvironmentAsync(request);
                    }
                    finally { runtimePatchesConfigurationSaveLock.Release(); }
                },
                lifetimeCancellation.Token);
            var selectionToRestore = SelectedSpeedrunInstance?.Id;
            SetSpeedrunReminder("SpeedrunNeedsVerification", visible: false);
            SpeedrunReportPath = null;
            SpeedrunReminderIsError = false;
            await RefreshAsync();
            SelectedSpeedrunInstance = Instances.SpeedrunInstances.FirstOrDefault(instance => instance.Id == selectionToRestore);
        }
        catch (Exception exception) when (exception is IOException
            or InvalidDataException
            or InvalidOperationException
            or UnauthorizedAccessException
            or ArgumentException
            or JsonException
            or HttpRequestException
            or TimeoutException
            or OperationCanceledException)
        {
            RestoreInstalledMode(selected);
            if (!lifetimeCancellation.IsCancellationRequested)
            {
                ErrorMessage = Loc.ErrorMessageFor(exception);
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void RestoreInstalledMode(InstanceItemViewModel selected)
    {
        if (!ReferenceEquals(SelectedSpeedrunInstance, selected)) return;
        var loading = loadingRuntimePatchesConfiguration;
        loadingRuntimePatchesConfiguration = true;
        try { RuntimePatchesSaveStatesMode = GetSpeedrunSaveStatesMode(selected.Record); }
        finally { loadingRuntimePatchesConfiguration = loading; }
    }

    private SpeedrunTemplate? ResolveSpeedrunTemplate(InstanceRecord instance)
    {
        var id = RuntimePatchesPolicy.GetTemplateId(instance.BuildId) ?? instance.SpeedrunTemplateId;
        return catalog.SpeedrunTemplates.SingleOrDefault(template => template.Id == id && template.BuildId == instance.BuildId);
    }

    private async Task ProvisionSpeedrunEnvironmentAsync(SpeedrunProvisioningRequest request)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetimeCancellation.Token);
        cancellation.CancelAfter(SpeedrunProvisioningTimeout);
        try
        {
            var progress = Loading.Track<SpeedrunAssetProgress>(asset =>
                $"{Loc["LoadingSpeedrunAssets"]} · {asset.Index} / {asset.Total} · {asset.Name}");
            await new SpeedrunEnvironmentProvisioner().ProvisionAsync(request, cancellation.Token, progress);
        }
        catch (OperationCanceledException exception) when (!lifetimeCancellation.IsCancellationRequested)
        {
            throw new TimeoutException(Loc["ErrorNetworkTimeout"], exception);
        }
    }

    partial void OnSelectedSpeedrunInstanceChanged(InstanceItemViewModel? value)
    {
        OnPropertyChanged(nameof(SpeedrunLiveSplitPath));
        OnPropertyChanged(nameof(SpeedrunLiveSplitName));
        OnPropertyChanged(nameof(HasSpeedrunLiveSplitBinding));
        // A list re-projection isn't a user selection. Preserve the independently selected
        // launcher instance, its loaded details and the speedrun card's verification result.
        if (suppressInstanceDetailsReload) return;
        ++runtimePatchesConfigurationGeneration;
        loadingRuntimePatchesConfiguration = value?.Record.GameId == GameId.HollowKnight;
        SpeedrunReportPath = null;
        SpeedrunReminderIsError = false;
        if (value?.Record.GameId == GameId.Silksong)
        {
            SetSpeedrunReminder(null, visible: false);
            SelectedInstance = Instances.Instances.FirstOrDefault(instance => instance.Id == value.Id) ?? value;
            return;
        }
        var isLegacyTemplate = value is not null
            && RuntimePatchesPolicy.IsLegacyTemplate(value.Record.SpeedrunTemplateId);
        // Only the expired-template warning deserves the banner; a freshly created
        // or unverified environment keeps its status on the speedrun page instead
        // of showing a top-level reminder on every launch.
        SetSpeedrunReminder(
            value is null
                ? null
                : isLegacyTemplate ? "SpeedrunTemplateExpired" : "SpeedrunNeedsVerification",
            visible: isLegacyTemplate);
        if (value is null)
        {
            RuntimePatchesScreenShakeModifier = false;
            RuntimePatchesMiniSaveStates = false;
            RuntimePatchesSaveStatesMode = SpeedrunSaveStatesMode.Mini;
            RuntimePatchesFasterIntroSkip = false;
            RuntimePatchesTextMasher = false;
            return;
        }

        SelectedInstance = Instances.Instances.FirstOrDefault(instance => instance.Id == value.Id) ?? value;
        var template = ResolveSpeedrunTemplate(value.Record);
        SelectedSpeedrunTemplate = SpeedrunTemplates.FirstOrDefault(item => item.Id == template?.Id) ?? template;
        RuntimePatchesSaveStatesMode = GetSpeedrunSaveStatesMode(value.Record);
        RuntimePatchesScreenShakeModifier = RuntimePatchesFasterIntroSkip = RuntimePatchesTextMasher = false;
        RuntimePatchesMiniSaveStates = RuntimePatchesSaveStatesMode == SpeedrunSaveStatesMode.Mini
            && string.Equals(value.Record.BuildId, "1.5.78.11833", StringComparison.Ordinal);
        _ = LoadRuntimePatchesConfigurationAsync(value.Record, normalizeOnDisk: !selectingVerificationCard);
    }

    private async Task LoadRuntimePatchesConfigurationAsync(InstanceRecord instance, bool normalizeOnDisk = true)
    {
        var generation = ++runtimePatchesConfigurationGeneration;
        var path = GetRuntimePatchesConfigurationPath(instance);
        loadingRuntimePatchesConfiguration = true;
        OnPropertyChanged(nameof(IsRuntimePatchesConfigurationEditable));
        await runtimePatchesConfigurationSaveLock.WaitAsync();
        try
        {
            if (generation != runtimePatchesConfigurationGeneration) return;
            RuntimePatchesConfiguration configuration = await RuntimePatchesConfiguration.ReadAsync(path);
            if (generation != runtimePatchesConfigurationGeneration) return;
            RuntimePatchesConfiguration normalized = RuntimePatchesPolicy.Normalize(
                instance.BuildId,
                GetSpeedrunSaveStatesMode(instance),
                configuration);
            if (normalizeOnDisk && normalized != configuration)
            {
                await RuntimePatchesConfiguration.WriteAsync(path, normalized);
                if (generation != runtimePatchesConfigurationGeneration) return;
            }
            configuration = normalized;
            RuntimePatchesScreenShakeModifier = configuration.ScreenShakeModifier;
            RuntimePatchesMiniSaveStates = configuration.MiniSaveStates;
            RuntimePatchesFasterIntroSkip = configuration.FasterIntroSkip;
            RuntimePatchesTextMasher = configuration.TextMasher;
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            if (generation != runtimePatchesConfigurationGeneration) return;
            RuntimePatchesScreenShakeModifier = false;
            RuntimePatchesMiniSaveStates = false;
            RuntimePatchesFasterIntroSkip = false;
            RuntimePatchesTextMasher = false;
            if (!IsSelectedSpeedrunLegacy)
            {
                SetSpeedrunReminder("SpeedrunConfigurationInvalid", suffix: $": {Loc.ErrorMessageFor(exception)}");
                SpeedrunReminderIsError = true;
            }
        }
        finally
        {
            runtimePatchesConfigurationSaveLock.Release();
            if (generation == runtimePatchesConfigurationGeneration)
            {
                loadingRuntimePatchesConfiguration = false;
                OnPropertyChanged(nameof(IsRuntimePatchesConfigurationEditable));
            }
        }
    }

    private RuntimePatchesConfiguration CurrentRuntimePatchesConfiguration() => new()
    {
        ScreenShakeModifier = RuntimePatchesScreenShakeModifier,
        MiniSaveStates = RuntimePatchesMiniSaveStates,
        FasterIntroSkip = RuntimePatchesFasterIntroSkip,
        TextMasher = RuntimePatchesTextMasher
    };

    private async Task FlushRuntimePatchesConfigurationAsync()
    {
        // The controls autosave. Drain earlier writes before verifying the file or exiting.
        await runtimePatchesConfigurationSaveLock.WaitAsync();
        runtimePatchesConfigurationSaveLock.Release();
    }

    private async Task SaveRuntimePatchesConfigurationAsync()
    {
        if (!IsRuntimePatchesConfigurationEditable || SelectedSpeedrunInstance is not { } selected)
        {
            return;
        }
        if (isGameProcessRunning())
        {
            ErrorMessage = Loc["CloseGameFirst"];
            await LoadRuntimePatchesConfigurationAsync(selected.Record);
            return;
        }
        RuntimePatchesConfiguration configuration = RuntimePatchesPolicy.Normalize(
            selected.Record.BuildId, RuntimePatchesSaveStatesMode, CurrentRuntimePatchesConfiguration());
        string path = GetRuntimePatchesConfigurationPath(selected.Record);
        await runtimePatchesConfigurationSaveLock.WaitAsync();
        try
        {
            await RuntimePatchesConfiguration.WriteAsync(path, configuration);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            ErrorMessage = Loc.ErrorMessageFor(exception);
        }
        finally
        {
            runtimePatchesConfigurationSaveLock.Release();
        }
    }

    private string GetRuntimePatchesConfigurationPath(InstanceRecord instance) =>
        Path.Combine(
            new LocalLowIsolationService(
                GetSharedLocalLowPath(),
                paths.GetVersionDataRoot(VersionRoot, instance.GameId))
                .GetInstanceLocalLowPath(instance.Id),
            RuntimePatchesConfiguration.FileName);

    // Earlier builds have only the JSON toggle. A 1.5.78 mode inherited from a
    // different instance would otherwise silently disable that toggle or every switch.
    private static SpeedrunSaveStatesMode EffectiveSaveStatesMode(string buildId, SpeedrunSaveStatesMode mode) =>
        buildId is "1.2.2.1" or "1.4.3.2" ? SpeedrunSaveStatesMode.Mini : mode;

    private static SpeedrunSaveStatesMode GetSpeedrunSaveStatesMode(InstanceRecord instance) =>
        RuntimePatchesPolicy.IsMultiSaveStatesTemplate(instance.SpeedrunTemplateId)
            ? SpeedrunSaveStatesMode.Multi
            : EffectiveSaveStatesMode(instance.BuildId, instance.SpeedrunSaveStatesMode);

    partial void OnRuntimePatchesScreenShakeModifierChanged(bool value) => _ = SaveRuntimePatchesConfigurationAsync();

    partial void OnRuntimePatchesMiniSaveStatesChanged(bool value) => _ = SaveRuntimePatchesConfigurationAsync();

    partial void OnRuntimePatchesFasterIntroSkipChanged(bool value) => _ = SaveRuntimePatchesConfigurationAsync();

    partial void OnRuntimePatchesTextMasherChanged(bool value) => _ = SaveRuntimePatchesConfigurationAsync();

    partial void OnRuntimePatchesSaveStatesModeChanged(SpeedrunSaveStatesMode value)
    {
        if (loadingRuntimePatchesConfiguration || SelectedSpeedrunInstance is not { } selected
            || !IsMultiSaveStatesAvailable || IsGameRunning || IsBusy)
        {
            return;
        }

        _ = ReinstallSpeedrunEnvironmentCommand.ExecuteAsync(null);
    }

    partial void OnCurrentManageTabChanged(string value)
    {
        NotifyGameSurfacesChanged();
        RefreshSaveGallery();
        if (IsSilksong && value is "Mods" or "Loader" or "Presets") _ = Thunderstore.EnsureLoadedAsync();
        if (value == "Config")
        {
            _ = LoadGameConfigAsync();
        }
        else
        {
            GameConfig = null;
        }
    }

    partial void OnIsGameRunningChanged(bool value)
    {
        if (value)
        {
            if (IsSelectedInstanceRunning) GameConfig = null;
            SaveEditor = null;
        }
        else if (CurrentManageTab == "Config")
        {
            _ = LoadGameConfigAsync();
        }
    }

    partial void OnSelectedSpeedrunTemplateChanged(SpeedrunTemplate? value)
    {
        SelectedLoadNormaliserSeconds = value?.RequiresLoadNormaliserSelection == true
            ? value.AllowedLoadNormaliserSeconds.FirstOrDefault()
            : null;
        PopulateSpeedrunSourceInstances();
    }


    private void RequestInstalledModRemovalFromGraph(string modId)
    {
        var mod = ModManagement.InstalledMods.FirstOrDefault(candidate =>
            string.Equals(candidate.Id, modId, StringComparison.OrdinalIgnoreCase));
        if (mod is null || !mod.CanUninstall)
        {
            return;
        }

        ModManagement.SelectedInstalledMod = mod;
        GraphModRemovalRequested?.Invoke();
    }

    private bool suppressMarketFilters;

    private void ApplyMarketFilters()
    {
        if (suppressMarketFilters) return;
        var nextDisplay = new List<MarketModItemViewModel>(MarketDisplayMods.Count);
        var nextMods = new List<ModManifest>(MarketDisplayMods.Count);
        for (var i = 0; i < MarketDisplayMods.Count; i++)
        {
            var item = MarketDisplayMods[i];
            if (!item.MatchesSearch(MarketSearchText)
                || !MatchesMarketCompatibility(item)
                || (!string.IsNullOrEmpty(SelectedMarketSourceOption?.Value)
                    && !string.Equals(item.SourceName, SelectedMarketSourceOption.Value, StringComparison.OrdinalIgnoreCase))
                || (!string.IsNullOrEmpty(SelectedMarketTagOption?.Value)
                    && !item.CanonicalTags.Contains(SelectedMarketTagOption.Value, StringComparer.OrdinalIgnoreCase))
                || !(SelectedMarketActivityOption?.Value switch
                {
                    MarketActivityFilter.RecentlyAdded => item.IsRecentlyAdded,
                    MarketActivityFilter.RecentlyUpdated => item.IsRecentlyUpdated,
                    _ => true
                }))
            {
                continue;
            }
            nextDisplay.Add(item);
            nextMods.Add(item.Manifest);
        }
        VisibleMarketDisplayMods.ReplaceAll(nextDisplay);
        VisibleMarketMods.ReplaceAll(nextMods);
    }

    private bool MatchesMarketCompatibility(MarketModItemViewModel item)
    {
        var buildId = SelectedMarketBuildOption?.Value;
        var loaderId = SelectedMarketLoaderOption?.Value;
        if (!string.IsNullOrEmpty(buildId) && !string.IsNullOrEmpty(loaderId))
        {
            return ModCatalogCompatibility.Supports(item.Manifest, buildId, loaderId);
        }
        return (string.IsNullOrEmpty(buildId)
                || item.SupportedBuildIds.Contains(buildId, StringComparer.OrdinalIgnoreCase))
            && (string.IsNullOrEmpty(loaderId)
                || item.CompatibleLoaderIds.Contains(loaderId, StringComparer.OrdinalIgnoreCase));
    }
    private void RebuildMarketCatalog() => RebuildMarketCatalogCore(applyFilters: true);

    private void RebuildMarketCatalogCore(bool applyFilters)
    {
        var wasSuppressed = suppressMarketFilters;
        suppressMarketFilters = true;
        try
        {
            selectedMarketMods.IntersectWith(catalog.Mods.Where(item => item.GameId == SelectedGameId).Select(item => item.Id));
            OnPropertyChanged(nameof(SelectedMarketModCount));
            OnPropertyChanged(nameof(HasSelectedMarketMods));
            OnPropertyChanged(nameof(SelectedMarketModsText));
            var selectedModId = SelectedMarketMod?.Id;
            var selectedBuild = SelectedMarketBuildOption?.Value;
            var selectedLoader = SelectedMarketLoaderOption?.Value;
            var selectedSource = SelectedMarketSourceOption?.Value;
            var selectedTag = SelectedMarketTagOption?.Value;
            var selectedActivity = SelectedMarketActivityOption?.Value ?? MarketActivityFilter.All;
            var chinese = Loc.Culture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
            EnsureModMetadataIndexes();
            var nextMods = new List<ModManifest>();
            var projected = new List<MarketModItemViewModel>();
            foreach (var mod in catalog.Mods)
            {
                if (mod.GameId != SelectedGameId)
                {
                    continue;
                }
                nextMods.Add(mod);
                projected.Add(ProjectMarketMod(mod, chinese));
            }
            projected.Sort((left, right) =>
                StringComparer.Create(Loc.Culture, ignoreCase: true).Compare(left.PrimaryName, right.PrimaryName));
            MarketMods.ReplaceAll(nextMods);
            MarketDisplayMods.ReplaceAll(projected);
            var buildsById = new Dictionary<string, GameBuild>(catalog.Builds.Count, StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < catalog.Builds.Count; i++)
            {
                buildsById.TryAdd(catalog.Builds[i].Id, catalog.Builds[i]);
            }
            var loadersById = new Dictionary<string, LoaderManifest>(catalog.Loaders.Count, StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < catalog.Loaders.Count; i++)
            {
                loadersById.TryAdd(catalog.Loaders[i].Id, catalog.Loaders[i]);
            }
            RebuildMarketOptions(
                MarketBuildOptions,
                MarketDisplayMods.SelectMany(mod => mod.SupportedBuildIds),
                value => buildsById.TryGetValue(value, out var build) ? build.DisplayVersion : value,
                selectedBuild);
            RebuildMarketOptions(
                MarketLoaderOptions,
                MarketDisplayMods.SelectMany(mod => mod.CompatibleLoaderIds),
                value => loadersById.TryGetValue(value, out var loader)
                    ? $"{loader.Name} {loader.Version}"
                    : value,
                selectedLoader);
            RebuildMarketOptions(
                MarketSourceOptions,
                MarketDisplayMods.Select(mod => mod.SourceName).OfType<string>(),
                selectedValue: selectedSource);
            RebuildMarketOptions(
                MarketTagOptions,
                MarketDisplayMods.SelectMany(mod => mod.CanonicalTags),
                DisplayMarketTag,
                selectedTag);
            RebuildMarketActivityOptions(selectedActivity);
            selectedMarketModDisplay = selectedModId is null
                ? null
                : MarketDisplayMods.FirstOrDefault(item =>
                    string.Equals(item.Id, selectedModId, StringComparison.OrdinalIgnoreCase));
            if (selectedModId is not null)
            {
                SelectedMarketMod = MarketMods.FirstOrDefault(mod =>
                    string.Equals(mod.Id, selectedModId, StringComparison.OrdinalIgnoreCase));
            }
            OnPropertyChanged(nameof(SelectedMarketModDisplay));
        }
        finally { suppressMarketFilters = wasSuppressed; }
        if (applyFilters)
        {
            ApplyMarketFilters();
        }
    }

    private void RebuildMarketOptions(
        ObservableCollection<SettingOption<string>> options,
        IEnumerable<string> values,
        Func<string, string>? displayName = null,
        string? selectedValue = null)
    {
        var next = new List<SettingOption<string>> { new(string.Empty, Loc["FilterAll"]) };
        foreach (var value in values
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(value => value, StringComparer.OrdinalIgnoreCase))
        {
            next.Add(new(value, displayName?.Invoke(value) ?? value));
        }
        options.ReplaceAll(next);
        var selected = options.FirstOrDefault(option =>
            string.Equals(option.Value, selectedValue, StringComparison.OrdinalIgnoreCase)) ?? options[0];
        if (ReferenceEquals(options, MarketBuildOptions)) SelectedMarketBuildOption = selected;
        else if (ReferenceEquals(options, MarketLoaderOptions)) SelectedMarketLoaderOption = selected;
        else if (ReferenceEquals(options, MarketSourceOptions)) SelectedMarketSourceOption = selected;
        else SelectedMarketTagOption = selected;
    }

    private void RebuildMarketActivityOptions(MarketActivityFilter selected)
    {
        MarketActivityOptions.ReplaceAll(
        [
            new(MarketActivityFilter.All, Loc["ActivityAll"]),
            new(MarketActivityFilter.RecentlyAdded, Loc["RecentlyAdded"]),
            new(MarketActivityFilter.RecentlyUpdated, Loc["RecentlyUpdated"])
        ]);
        SelectedMarketActivityOption = MarketActivityOptions.First(option => option.Value == selected);
    }

    private ModTranslationCatalog? indexedModTranslations;
    private Dictionary<string, ModTranslationEntry> modTranslationsById = new(StringComparer.OrdinalIgnoreCase);
    private ModActivityCatalog? indexedModActivity;
    private Dictionary<string, ModActivityEntry> modActivityById = new(StringComparer.OrdinalIgnoreCase);

    private void EnsureModMetadataIndexes()
    {
        if (!ReferenceEquals(indexedModTranslations, modTranslations))
        {
            var map = new Dictionary<string, ModTranslationEntry>(modTranslations.Mods.Count, StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < modTranslations.Mods.Count; i++)
            {
                map.TryAdd(modTranslations.Mods[i].Id, modTranslations.Mods[i]);
            }
            modTranslationsById = map;
            indexedModTranslations = modTranslations;
        }
        if (!ReferenceEquals(indexedModActivity, modActivityCatalog))
        {
            var map = new Dictionary<string, ModActivityEntry>(modActivityCatalog.Entries.Count, StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < modActivityCatalog.Entries.Count; i++)
            {
                map.TryAdd(modActivityCatalog.Entries[i].Id, modActivityCatalog.Entries[i]);
            }
            modActivityById = map;
            indexedModActivity = modActivityCatalog;
        }
    }

    internal MarketModItemViewModel ProjectMarketMod(ModManifest manifest, bool? chinese = null)
    {
        EnsureModMetadataIndexes();
        modTranslationsById.TryGetValue(manifest.Id, out var translation);
        modActivityById.TryGetValue(manifest.Id, out var activity);
        return new(
            manifest,
            translation,
            modTranslations.TagNames,
            chinese ?? Loc.Culture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase),
            activity,
            modActivityCatalog.GeneratedAt.AddDays(-30))
        {
            IsSelected = selectedMarketMods.Contains(manifest.Id),
            SelectionChanged = selected => SetMarketModSelected(manifest.Id, selected)
        };
    }

    internal MarketModItemViewModel? ProjectMarketMod(string id) =>
        catalog.Mods.FirstOrDefault(manifest =>
            string.Equals(manifest.Id, id, StringComparison.OrdinalIgnoreCase)) is { } manifest
            ? ProjectMarketMod(manifest)
            : null;

    private string DisplayMarketTag(string value) =>
        Loc.Culture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase)
            && modTranslations.TagNames.TryGetValue(value, out var translated)
                ? translated
                : value;

    private void RebuildSettingOptions() => Settings.RebuildSettingOptions();

    private void RebuildCustomModLinksOptions() => Settings.RebuildCustomModLinksOptions();

    private void ApplyLanguage(UiLanguage language)
    {
        // Reuse the existing instance instead of swapping in a new one: bindings that read
        // Loc[key] and view models that captured the instance keep working, and every
        // computed string property can be refreshed against the new language.
        var previousReadyText = Loc["StatusReady"];
        Loc.Apply(language);
        cachedOnboardingTasks = null;
        OnPropertyChanged(nameof(SpeedrunLiveSplitName));
        NotifySpeedrunLabels();
        OnPropertyChanged(nameof(SelectedGameName));
        OnPropertyChanged(nameof(GameAvatarHint));
        // Computed properties capture Loc[key] values at evaluation time; notify them all
        // so they re-evaluate against the new language, and re-project every item list
        // whose view models snapshot localized display names.
        NotifyPreflightLabels();
        OnPropertyChanged(nameof(SelectedModContentStatusText));
        OnPropertyChanged(nameof(IsProtocolRegistered));
        OnPropertyChanged(nameof(ProtocolRegistrationStatus));
        OnPropertyChanged(nameof(SelectedSpeedrunTechnicalStatus));
        RefreshApplicationUpdateText();
        NotifyOfficialCatalogLabels();
        RefreshSpeedrunActivityLocalization();
        RefreshSpeedrunReminder();
        RefreshLoaderVerificationStatus();
        SteamNetworkStatus = FormatSteamNetworkStatus(systemProxy.Current);
        RebuildPresetModeOptions();
        RefreshPresetCopyName();
        RefreshPresetApplySteps();
        RebuildMarketCatalog();
        PopulateDownloadBuilds();
        PopulateSpeedrunTemplates();
        ReprojectInstances();
        Settings.RefreshLocalization();
        OnPropertyChanged(nameof(ErrorReportingDestination));
        ModManagement.RefreshLocalization();
        UpdateSelectedMarketInstallationState();
        Instances.RefreshGameDirectoryLabels();
        DownloadCenter.ApplyLanguage(Loc);
        SaveEditor?.RefreshLocalization(Loc);
        SaveGallery?.RefreshLanguage();
        OnPropertyChanged(nameof(SaveSourceName));
        OnPropertyChanged(nameof(SaveSourceTime));
        OnPropertyChanged(nameof(SaveEditorTitle));
        OnPropertyChanged(nameof(SaveEditorSlotLabel));
        thunderstore?.RefreshLocalization();
        if (DownloadCenter.DownloadQueueGroups.Count > 0)
        {
            DownloadCenter.QueueDownloadQueueProjection(DownloadCenter.DownloadQueue.Groups);
        }

        // StatusMessage is a computed snapshot; refresh it when it shows the ready text so a
        // language switch does not leave the old language on the status bar.
        if (string.Equals(StatusMessage, previousReadyText, StringComparison.Ordinal))
        {
            StatusMessage = Loc["StatusReady"];
        }

        if (Application.Current is { } application)
        {
            SemiTheme.OverrideLocaleResources(application, Loc.Culture);
            UrsaSemiTheme.OverrideLocaleResources(application, Loc.Culture);
        }
    }

    // Speedrun reminder/status lines snapshot Loc[key] at set time; remember the key and
    // the exact text that was set so a language switch can re-render the current line
    // without resurrecting a stale one that a later operation already replaced.
    private void SetSpeedrunReminder(string? localizationKey, bool visible = true, string? suffix = null)
    {
        speedrunReminderLocalizationKey = localizationKey;
        speedrunReminderSuffix = suffix;
        speedrunReminderVisible = visible;
        var status = localizationKey is null ? string.Empty : Loc[localizationKey] + (suffix ?? string.Empty);
        SpeedrunStatus = status;
        speedrunReminderTrackedStatus = status;
        SpeedrunReminderText = visible ? status : string.Empty;
    }

    private void RefreshSpeedrunReminder()
    {
        if (speedrunReminderLocalizationKey is not { } key
            || speedrunReminderTrackedStatus is null
            || !string.Equals(SpeedrunStatus, speedrunReminderTrackedStatus, StringComparison.Ordinal))
        {
            return;
        }
        var status = Loc[key] + (speedrunReminderSuffix ?? string.Empty);
        SpeedrunStatus = status;
        speedrunReminderTrackedStatus = status;
        SpeedrunReminderText = speedrunReminderVisible ? status : string.Empty;
    }

    private void SetLoaderVerificationStatus(string? localizationKey)
    {
        loaderVerificationLocalizationKey = localizationKey;
        loaderVerificationTrackedStatus = LoaderVerificationStatus;
        LoaderVerificationStatus = localizationKey is null ? string.Empty : Loc[localizationKey];
    }

    private void RefreshLoaderVerificationStatus()
    {
        if (loaderVerificationLocalizationKey is not { } key
            || loaderVerificationTrackedStatus is null
            || !string.Equals(LoaderVerificationStatus, loaderVerificationTrackedStatus, StringComparison.Ordinal))
        {
            return;
        }
        LoaderVerificationStatus = Loc[key];
        loaderVerificationTrackedStatus = LoaderVerificationStatus;
    }

    partial void OnSelectedMarketModChanged(ModManifest? value)
    {
        selectedMarketModDisplay = value is null
            ? null
            : ProjectMarketMod(value);
        OnPropertyChanged(nameof(SelectedMarketModDisplay));
        UpdateSelectedMarketInstallationState();
        BeginSelectedModContentLoad(value);
    }

    private void UpdateSelectedMarketInstallationState()
    {
        SelectedMarketInstalledMod = SelectedMarketMod is null
            ? null
            : ModManagement.InstalledMods.FirstOrDefault(item =>
                string.Equals(item.Id, SelectedMarketMod.Id, StringComparison.OrdinalIgnoreCase));
        SelectedModGlobalSettingsFile = null;
        if (SelectedInstance is null
            || SelectedMarketMod is not { } manifest
            || SelectedMarketInstalledMod is null
            || !CanAccessSelectedModGlobalSettings)
        {
            return;
        }

        try
        {
            SelectedModGlobalSettingsFile = CreateGlobalModSettingsService()
                .ListFiles(SelectedInstance.Id, [manifest])
                .FirstOrDefault();
        }
        catch (Exception exception) when (exception is IOException
            or InvalidDataException
            or UnauthorizedAccessException
            or ArgumentException)
        {
            SelectedModContentError = Loc.ErrorMessageFor(exception);
        }
    }

    private void BeginSelectedModContentLoad(ModManifest? manifest)
    {
        var generation = Interlocked.Increment(ref selectedModContentLoadGeneration);
        var previous = Interlocked.Exchange(ref selectedModContentLoadCancellation, null);
        previous?.Cancel();
        previous?.Dispose();

        SelectedModReadmeMarkdown = string.Empty;
        SelectedModReleaseNotesMarkdown = string.Empty;
        SelectedModContentError = string.Empty;
        SelectedModContentStatus = ModContentLoadStatus.Unavailable;
        IsLoadingSelectedModContent = manifest is not null;
        if (manifest is null)
        {
            selectedModContentLoadTask = Task.CompletedTask;
            return;
        }

        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetimeCancellation.Token);
        selectedModContentLoadCancellation = cancellation;
        selectedModContentLoadTask = LoadSelectedModContentAsync(
            manifest,
            generation,
            cancellation.Token);
    }

    private async Task LoadSelectedModContentAsync(
        ModManifest manifest,
        long generation,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = modContentLoadOverride is null
                ? await new ModContentSource(
                    metadataHttpClient,
                    Path.Combine(paths.ApplicationDataRoot, "content", "mods"))
                    .LoadAsync(manifest, cancellationToken)
                : await modContentLoadOverride(manifest, cancellationToken);
            if (generation != Volatile.Read(ref selectedModContentLoadGeneration)
                || !ReferenceEquals(SelectedMarketMod, manifest))
            {
                return;
            }

            SelectedModContentStatus = result.Status;
            SelectedModReadmeMarkdown = result.Document?.ReadmeMarkdown ?? string.Empty;
            SelectedModReleaseNotesMarkdown = result.Document?.ReleaseNotesMarkdown ?? string.Empty;
            SelectedModContentError = Loc.ErrorTextFor(result.Reason ?? string.Empty);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is HttpRequestException
            or IOException
            or InvalidDataException
            or UnauthorizedAccessException
            or System.Text.Json.JsonException)
        {
            if (generation == Volatile.Read(ref selectedModContentLoadGeneration))
            {
                SelectedModContentStatus = ModContentLoadStatus.Unavailable;
                SelectedModContentError = Loc.ErrorMessageFor(exception);
            }
        }
        finally
        {
            if (generation == Volatile.Read(ref selectedModContentLoadGeneration))
            {
                IsLoadingSelectedModContent = false;
            }
        }
    }

    private void NotifyOperationCompleted()
    {
        StatusMessage = Loc["OperationComplete"];
        NotifyToast(StatusMessage);
    }

    private void NotifyOfficialCatalogLabels()
    {
        OnPropertyChanged(nameof(OfficialModCatalogStatus));
        OnPropertyChanged(nameof(OfficialModCatalogSummary));
        OnPropertyChanged(nameof(OfficialModCatalogError));
    }

    private string ModOwnershipDisplay(ModOwnership ownership) => ownership switch
    {
        ModOwnership.Managed => Loc["Installed"],
        ModOwnership.External => Loc["External"],
        ModOwnership.LocalTakenOver => Loc["Local"],
        _ => ownership.ToString()
    };

    private string ModHealthDisplay(ModHealthStatus status) => Loc[status switch
    {
        ModHealthStatus.Healthy => "ModHealthHealthy",
        ModHealthStatus.CriticalFileMissing => "ModHealthCriticalFileMissing",
        ModHealthStatus.ModifiedFile => "ModHealthModifiedFile",
        ModHealthStatus.ExtraFile => "ModHealthExtraFile",
        ModHealthStatus.UnmanagedExternal => "ModHealthUnmanagedExternal",
        ModHealthStatus.Indeterminate => "ModHealthIndeterminate",
        _ => "ModHealthIndeterminate"
    }];

    private void NotifyPreflightLabels()
    {
        OnPropertyChanged(nameof(GameFilesStatus));
        OnPropertyChanged(nameof(LoaderPreflightStatus));
        OnPropertyChanged(nameof(ModDependencyStatus));
        OnPropertyChanged(nameof(SaveIsolationStatus));
        OnPropertyChanged(nameof(LaunchReadinessTitle));
        OnPropertyChanged(nameof(LaunchReadinessHint));
        OnPropertyChanged(nameof(LaunchIssueCountText));
    }

    public IReadOnlyList<LaunchIssueItemViewModel> CreateLaunchIssueItems() =>
        LaunchPreflight.Issues.Where(issue => issue.Code != LaunchIssueCode.LoaderCompatibilityUnverified || !issue.IsAcknowledged)
            .Select(issue => new LaunchIssueItemViewModel(
            Loc[LaunchIssueLocalizationKey(issue.Code)],
            FormatLaunchIssueDetail(issue),
            issue.Severity)).ToArray();

    private string FormatLaunchIssueDetail(LaunchPreflightIssue issue)
    {
        if (issue.Code != LaunchIssueCode.LoaderCompatibilityUnverified || issue.Arguments.Count < 2)
            return string.Join(" · ", issue.Arguments.Select(Loc.ErrorDetailFor));
        var build = catalog.Builds.FirstOrDefault(candidate => candidate.GameId == SelectedInstance?.Record.GameId
            && candidate.Id == issue.Arguments[0]);
        var declaredVersion = issue.Arguments.ElementAtOrDefault(2);
        var version = build?.DisplayVersion ?? (!string.IsNullOrEmpty(declaredVersion)
            ? declaredVersion : Loc["UnknownBuild"]);
        var loader = issue.Arguments[1];
        const string silksongPrefix = "bepinex-silksong-";
        const string bepInExPrefix = "bepinex-";
        if (loader.StartsWith(silksongPrefix, StringComparison.OrdinalIgnoreCase))
            loader = "BepInEx " + loader[silksongPrefix.Length..];
        else if (loader.StartsWith(bepInExPrefix, StringComparison.OrdinalIgnoreCase))
            loader = "BepInEx " + loader[bepInExPrefix.Length..];
        return version + " · " + loader;
    }

    private static string LaunchIssueLocalizationKey(LaunchIssueCode code) => code switch
    {
        LaunchIssueCode.ExecutableMissing => "LaunchIssueExecutableMissing",
        LaunchIssueCode.GameAlreadyRunning => "LaunchIssueGameAlreadyRunning",
        LaunchIssueCode.LoaderConflict => "LaunchIssueLoaderConflict",
        LaunchIssueCode.LoaderDrifted => "LaunchIssueLoaderDrifted",
        LaunchIssueCode.UnsupportedBuildLoaderCombination => "LaunchIssueUnknownBuild",
        LaunchIssueCode.TransactionUnhealthy => "LaunchIssueTransactionNeedsAttention",
        LaunchIssueCode.LocalLowNotReady => "LaunchIssueLocalLowNotReady",
        LaunchIssueCode.SteamSaveProfileUnavailable => "LaunchIssueSteamSaveProfileUnavailable",
        LaunchIssueCode.MissingDependency => "LaunchIssueMissingDependency",
        LaunchIssueCode.DisabledDependency => "LaunchIssueDisabledDependency",
        LaunchIssueCode.OutdatedDependency => "LaunchIssueOutdatedDependency",
        LaunchIssueCode.ModCriticalFileMissing => "LaunchIssueModCriticalFileMissing",
        LaunchIssueCode.ModModifiedFile => "LaunchIssueModModifiedFile",
        LaunchIssueCode.ModExtraFile => "LaunchIssueModExtraFile",
        LaunchIssueCode.UnmanagedExternalMod => "LaunchIssueExternalMod",
        LaunchIssueCode.ModHealthIndeterminate => "LaunchIssueModIndeterminate",
        LaunchIssueCode.ModLoaderMismatch => "LaunchIssueModLoaderMismatch",
        LaunchIssueCode.LoaderCompatibilityUnverified => "LaunchIssueLoaderUnverified",
        LaunchIssueCode.GameDataMissing => "LaunchIssueGameDataMissing",
        _ => "LaunchIssues"
    };

    private async Task LoadLogAsync(InstanceLogFile logFile)
    {
        try
        {
            string content = await InstanceLogService.ReadTailAsync(logFile.Path);
            if (SelectedLogFile?.Path == logFile.Path)
            {
                LogContent = content;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            ErrorMessage = Loc.ErrorMessageFor(exception);
        }
    }

    [RelayCommand]
    private async Task RefreshLogsAsync()
    {
        if (SelectedInstance is not { } selected)
        {
            return;
        }
        try
        {
            var previousPath = SelectedLogFile?.Path;
            var rootPath = selected.RootPath;
            var localLowPath = GetSharedLocalLowPath();
            var discovered = await Task.Run(() => InstanceLogService.Discover(rootPath, localLowPath));
            if (SelectedInstance?.Id != selected.Id)
            {
                return;
            }
            InstanceLogs.ReplaceAll(discovered);
            SelectedLogFile = InstanceLogs.FirstOrDefault(log =>
                    string.Equals(log.Path, previousPath, StringComparison.OrdinalIgnoreCase))
                ?? InstanceLogs.FirstOrDefault();
            if (SelectedLogFile is not null)
            {
                LogContent = await InstanceLogService.ReadTailAsync(SelectedLogFile.Path);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            ErrorMessage = Loc.ErrorMessageFor(exception);
        }
    }

    private static void ApplyTheme(UiTheme theme, string accentColor)
    {
        if (Application.Current is null)
        {
            return;
        }
        GameThemeResources.Apply(theme, accentColor);
        Application.Current.RequestedThemeVariant = GameThemeResources.ResolveVariant(theme);
    }

    private void SetInstanceSettings(CrystalflySettings value)
    {
        var rootsChanged = !ReferenceEquals(settings.GameDirectories, value.GameDirectories)
            || settings.VersionRoot != value.VersionRoot;
        settings = value;
        if (rootsChanged) Settings.RefreshGameMenu();
    }

    private async Task SaveSettingsWithLockAsync(
        CrystalflySettings value,
        CancellationToken cancellationToken)
    {
        await settingsSaveLock.WaitAsync(cancellationToken);
        try
        {
            await CrystalflySettingsStore.SaveAsync(settingsPath, value, cancellationToken);
        }
        finally
        {
            settingsSaveLock.Release();
        }
    }

    private async Task SaveSettingsAsync()
    {
        CaptureGameWorkspace();
        try
        {
            await SaveSettingsWithLockAsync(settings, CancellationToken.None);
        }
        catch (Exception exception) when (IsExpectedSettingsException(exception))
        {
            ErrorMessage = Loc.ErrorMessageFor(exception);
        }
    }

    private Task QueueSettingsSave()
    {
        lock (settingsSaveQueueLock)
        {
            if (settingsSavesClosed)
            {
                return settingsSaveQueue;
            }
            return settingsSaveQueue = SaveSettingsAfterAsync(settingsSaveQueue);
        }
    }

    private Task SaveSpeedrunCommunityLinksAsync(IReadOnlyList<SpeedrunCommunityLinkDefinition> links)
    {
        lock (settingsSaveQueueLock)
        {
            if (settingsSavesClosed)
            {
                return Task.FromException(new InvalidOperationException(Loc["ShuttingDown"]));
            }
            var save = SaveCommunityLinksAfterAsync(settingsSaveQueue, links);
            // The dialog observes failure; subsequent settings writes must still run.
            settingsSaveQueue = ObserveCommunityLinkSaveAsync(save);
            return save;
        }
    }

    private async Task SaveCommunityLinksAfterAsync(Task previousSave, IReadOnlyList<SpeedrunCommunityLinkDefinition> links)
    {
        await previousSave;
        var previousLinks = settings.SpeedrunCommunityLinks;
        settings = settings with { SpeedrunCommunityLinks = links };
        try
        {
            await SaveSettingsWithLockAsync(settings, CancellationToken.None);
        }
        catch
        {
            settings = settings with { SpeedrunCommunityLinks = previousLinks };
            throw;
        }
    }

    private static async Task ObserveCommunityLinkSaveAsync(Task save)
    {
        try { await save; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException) { }
    }

    private async Task SaveSettingsAfterAsync(Task previousSave)
    {
        await previousSave;
        await SaveSettingsAsync();
    }

    private async Task FlushSettingsSavesAsync()
    {
        while (true)
        {
            Task pendingSave;
            lock (settingsSaveQueueLock)
            {
                pendingSave = settingsSaveQueue;
            }
            await pendingSave;
            lock (settingsSaveQueueLock)
            {
                if (ReferenceEquals(pendingSave, settingsSaveQueue))
                {
                    return;
                }
            }
        }
    }

    private static bool IsExpectedSettingsException(Exception exception) =>
        exception is IOException or UnauthorizedAccessException;

    private async Task LoadInstanceDetailsAsync(
        InstanceRecord record,
        long generation,
        CancellationToken cancellationToken,
        bool verifyGameFiles = false,
        NamedSnapshot? snapshotToRestore = null,
        InstanceScanInspection? scanInspection = null)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (generation != Volatile.Read(ref detailsLoadGeneration)
                || SelectedInstance?.Id != record.Id)
            {
                return;
            }
            LaunchPreflight = new(false, false, false, false);
            var inspection = verifyGameFiles && IsBusy ? Loading : inspectionProgress;
            inspection.Step(Loc[verifyGameFiles ? "LoadingGameFiles" : "LoadingLoader"]);
            var progress = inspection.TrackChecks(Loc);
            var detailCatalog = catalog;
            var versionDataRoot = paths.GetVersionDataRoot(VersionRoot, record.GameId);
            var sharedLocalLowPath = GetSharedLocalLowPath();
            var acknowledgements = settings.ModHealthAcknowledgements;
            var snapshotService = CreateSnapshotService();
            var presetService = CreateModPresetService(record);
            var thunderstoreStore = record.GameId == GameId.Silksong ? GetThunderstorePackageStore() : null;
            // Async file APIs can complete synchronously on cached files; keep the entire inspection off the UI thread.
            var (loaderState, loaderInspection, loaderReceipt, installed, discovery, modHealthReports, installDates,
                snapshots, presets, hasPresetRestorePoint, logs, preflight, stateLoaded, thunderstoreState, needsSteam) = await Task.Run(async () =>
            {
                var loaderManager = CreateLoaderManager(record);
                var loaderState = LoaderState.Vanilla;
                var loaderInspection = new LoaderInspection
                {
                    State = LoaderState.Vanilla,
                    Ownership = LoaderOwnership.None
                };
                InstalledPackageReceipt? loaderReceipt = null;
                IReadOnlyList<InstalledModReceipt> installed = [];
                ModDiscoveryResult discovery = new();
                IReadOnlyList<ModHealthReport> modHealthReports = [];
                Dictionary<string, string> installDates = new(StringComparer.OrdinalIgnoreCase);
                IReadOnlyList<TransactionJournal> recoveries = [];
                var effectiveBuildId = record.BuildId;
                BuildFingerprint? gameFingerprint = null;
                string? launchFileFingerprint = null;
                string? declaredVersion = null;
                IReadOnlyList<string> missingGameFiles = [];
                var stateLoaded = false;
                ThunderstoreInstallState? thunderstoreState = null;
                await instanceOperationCoordinator.RunAsync(record.Id, async cancellationToken =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (generation != Volatile.Read(ref detailsLoadGeneration))
                    {
                        return;
                    }
                    recoveries = await FileTransaction.RecoverPendingAsync(
                        Path.Combine(versionDataRoot, "transactions"),
                        cancellationToken);
                    if (verifyGameFiles)
                    {
                        var requiredDataFiles = new List<string> { GameDefinition.Get(record.GameId).GlobalGameManagersPath };
                        var recordedBuild = detailCatalog.Builds.FirstOrDefault(build =>
                            build.GameId == record.GameId && string.Equals(build.Id, record.BuildId, StringComparison.OrdinalIgnoreCase));
                        if (recordedBuild?.UnityPlayerSha256 is not null)
                        {
                            requiredDataFiles.Add("UnityPlayer.dll");
                        }
                        missingGameFiles = requiredDataFiles
                            .Where(path => !File.Exists(Path.Combine(record.RootPath, path)))
                            .ToArray();
                        if (missingGameFiles.Count == 0
                            && File.Exists(Path.Combine(record.RootPath, GameDefinition.Get(record.GameId).ExecutableName))
                            && detailCatalog.Builds.Count > 0)
                        {
                            gameFingerprint = await BuildFingerprintService.CalculateAsync(record.RootPath, record.GameId, cancellationToken);
                            effectiveBuildId = BuildFingerprintService.FindBuild(detailCatalog.Builds, gameFingerprint)?.Id
                                ?? (BuildIdentity.TryGetSteamManifestId(record.BuildId, out _) ? record.BuildId : "unknown");
                        }
                    }
                    progress.Report(("LoadingLoader", 0, 0));
                    thunderstoreState = record.GameId == GameId.Silksong
                        ? scanInspection?.ThunderstoreState ?? await new ThunderstoreInstallService(record, thunderstoreStore!).ReadStateAsync(cancellationToken)
                        : null;
                    loaderReceipt = scanInspection is not null ? scanInspection.LoaderReceipt
                        : await loaderManager.GetReceiptAsync(cancellationToken, thunderstoreState);
                    loaderInspection = scanInspection?.LoaderInspection
                        ?? await LoaderStateDetector.InspectAsync(record.RootPath, loaderReceipt, cancellationToken);
                    loaderState = loaderInspection.State;
                    declaredVersion = BuildFingerprintService.ReadDeclaredVersion(record.RootPath, record.GameId);
                    if (loaderState is LoaderState.BepInEx or LoaderState.ModdingApi
                        && File.Exists(Path.Combine(record.RootPath, GameDefinition.Get(record.GameId).ExecutableName))
                        && File.Exists(Path.Combine(record.RootPath, GameDefinition.Get(record.GameId).GlobalGameManagersPath)))
                    {
                        gameFingerprint ??= await BuildFingerprintService.CalculateAsync(record.RootPath, record.GameId, cancellationToken);
                        launchFileFingerprint = await BuildFingerprintService.CalculateLaunchFingerprintAsync(
                            record.RootPath, gameFingerprint, cancellationToken, loaderReceipt?.Files);
                    }
                    var modManager = CreateModManager(record);
                    discovery = record.GameId == GameId.Silksong
                        ? ThunderstoreReceiptProjection.Mods(thunderstoreState!, record.RootPath)
                        : scanInspection?.ModDiscovery
                            ?? await modManager.DiscoverAsync(loaderInspection.PackageId ?? loaderState.ToString(), cancellationToken);
                    installed = discovery.InstalledReceipts;
                    var healthService = new ModHealthService(record.RootPath);
                    var installedById = new Dictionary<string, InstalledModReceipt>(installed.Count, StringComparer.OrdinalIgnoreCase);
                    for (var i = 0; i < installed.Count; i++)
                    {
                        installedById.TryAdd(installed[i].Id, installed[i]);
                    }
                    foreach (var mod in discovery.Mods)
                    {
                        if (installedById.TryGetValue(mod.Id, out var receipt))
                        {
                            installDates[mod.Id] = InstalledModItemViewModel.FormatInstallDate(record.RootPath, receipt);
                        }
                    }
                    var reports = new List<ModHealthReport>(discovery.Mods.Count);
                    var total = discovery.Mods.Count;
                    var completed = 0;
                    if (total > 0) progress.Report(("LoadingMods", 0, total));
                    void ModChecked()
                    {
                        lock (reports) progress.Report(("LoadingMods", ++completed, total));
                    }
                    if (record.GameId == GameId.HollowKnight && discovery.Mods.Count > 0)
                    {
                        var hkReports = new ModHealthReport[discovery.Mods.Count];
                        var parallelism = Math.Clamp(Environment.ProcessorCount, 2, 8);
                        await Parallel.ForEachAsync(
                            Enumerable.Range(0, discovery.Mods.Count),
                            new ParallelOptions
                            {
                                MaxDegreeOfParallelism = parallelism,
                                CancellationToken = cancellationToken
                            },
                            async (index, token) =>
                            {
                                var mod = discovery.Mods[index];
                                hkReports[index] = installedById.TryGetValue(mod.Id, out var receipt)
                                    ? await healthService.AssessAsync(receipt, installed, token)
                                    : await healthService.AssessExternalAsync(mod, token);
                                ModChecked();
                            });
                        reports.AddRange(hkReports);
                    }
                    if (record.GameId == GameId.Silksong)
                        reports.AddRange(await new ThunderstoreInstallService(record, thunderstoreStore!).AssessHealthAsync(thunderstoreState!, cancellationToken, ModChecked));
                    modHealthReports = reports;
                    stateLoaded = true;
                }, cancellationToken);
                progress.Report(("LoadingDetails", 0, 0));
                var snapshotsTask = snapshotService.ListWithIssuesAsync(record.Id, cancellationToken);
                var presetsTask = presetService.GetAllAsync(cancellationToken);
                var hasPresetRestorePointTask = presetService.HasRestorePointAsync(cancellationToken);
                var logsTask = Task.Run(() => InstanceLogService.Discover(record.RootPath,
                    Path.Combine(versionDataRoot, "instances", record.Id, "local-low")), cancellationToken);
                await Task.WhenAll(snapshotsTask, presetsTask, hasPresetRestorePointTask, logsTask);
                var snapshots = await snapshotsTask;
                var presets = await presetsTask;
                var hasPresetRestorePoint = await hasPresetRestorePointTask;
                var logs = await logsTask;
                cancellationToken.ThrowIfCancellationRequested();
                var isolation = new LocalLowIsolationService(
                    sharedLocalLowPath,
                    versionDataRoot);
                var preflight = LaunchPreflightEvaluator.Evaluate(
                    BuildIdentity.IsKnown(effectiveBuildId),
                    File.Exists(Path.Combine(record.RootPath, GameDefinition.Get(record.GameId).ExecutableName)),
                    loaderState,
                    installed,
                    recoveries.All(recovery => recovery.State != TransactionState.NeedsAttention),
                    Directory.Exists(isolation.GetInstanceLocalLowPath(record.Id)),
                    record.Id,
                    modHealthReports,
                    acknowledgements,
                    new InstanceProcessProbe(Path.Combine(record.RootPath, GameDefinition.Get(record.GameId).ExecutableName)).IsRunning(),
                    new LaunchCompatibilityContext(effectiveBuildId, loaderInspection with
                    {
                        SupportedBuildIds = detailCatalog.Loaders.FirstOrDefault(loader =>
                            string.Equals(loader.Id, loaderInspection.PackageId, StringComparison.OrdinalIgnoreCase))
                            ?.SupportedBuildIds ?? loaderInspection.SupportedBuildIds
                    }, launchFileFingerprint, declaredVersion),
                    steamSaveProfileUnavailable: record.GameId == GameId.Silksong
                        && !new SystemHollowKnightProcessProbe("steam").IsRunning()
                        && Crystalfly.Core.Saves.SaveSlotPath.HasSteamProfileSaves(isolation.GetInstanceLocalLowPath(record.Id)));
                if (missingGameFiles.Count > 0)
                {
                    preflight = preflight with
                    {
                        GameFilesReady = false,
                        Issues = preflight.Issues.Concat(missingGameFiles.Select(path => new LaunchPreflightIssue
                        {
                            Code = LaunchIssueCode.GameDataMissing,
                            Severity = LaunchIssueSeverity.Forceable,
                            RelativeFilePath = path,
                            Arguments = [path]
                        })).ToArray()
                    };
                }

                return (loaderState, loaderInspection, loaderReceipt, installed, discovery, modHealthReports, installDates,
                    snapshots, presets, hasPresetRestorePoint, logs, preflight, stateLoaded, thunderstoreState,
                    steamDesktop.Matches(gameFingerprint));
            }, cancellationToken);

            if (!stateLoaded || generation != Volatile.Read(ref detailsLoadGeneration)
                || SelectedInstance?.Id != record.Id)
            {
                return;
            }

            cancellationToken.ThrowIfCancellationRequested();
            CurrentLoaderState = loaderState;
            currentLoaderInspection = loaderInspection;
            var orphanedLoaderIds = loaderReceipt is null && loaderState == LoaderState.Drifted
                ? installed
                    .Select(mod => mod.LoaderId)
                    .Where(id => !string.IsNullOrWhiteSpace(id))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray()
                : [];
            var canRecoverLoaderReceipt = orphanedLoaderIds.Length == 1
                && FindCatalogLoader(orphanedLoaderIds[0], record.BuildId) is not null;
            SetLoaderVerificationStatus(canRecoverLoaderReceipt
                ? "LoaderReceiptRecoveryAvailable"
                : loaderReceipt is null
                ? loaderState switch
                {
                    LoaderState.BepInEx or LoaderState.Drifted => "ExternalLoaderBlocked",
                    LoaderState.Conflict => "LoaderConflict",
                    _ => null
                }
                : loaderReceipt.IsVerified
                    ? "VerifiedCatalogLoader"
                    : "UnverifiedLocalLoader");
            CanAdoptExternalContent = loaderReceipt is null
                && loaderInspection.Ownership == LoaderOwnership.External
                || discovery.Mods.Any(mod => mod.Ownership == ModOwnership.External);
            ExternalModAdoptCount = discovery.Mods.Count(mod => mod.Ownership == ModOwnership.External);
            ModManagement.LoadInstalledMods(discovery.Mods, installed, modHealthReports, record, installDates);
            UpdateSelectedMarketInstallationState();
            var selectedSnapshotId = SelectedSnapshot?.Id ?? snapshotToRestore?.Id;
            Snapshots.ReplaceAll(snapshots.Snapshots);
            UnavailableSnapshotPaths = snapshots.UnavailablePaths.Count == 0
                ? null : string.Join(Environment.NewLine, snapshots.UnavailablePaths);
            SelectedSnapshot = Snapshots.FirstOrDefault(snapshot => snapshot.Id == selectedSnapshotId);
            lock (presetCollectionGate)
            {
                var selectedPresetId = SelectedPreset?.Id;
                ModPresets.ReplaceAll(presets);
                SelectedPreset = selectedPresetId is null
                    ? ModPresets.FirstOrDefault()
                    : ModPresets.FirstOrDefault(preset => preset.Id == selectedPresetId)
                        ?? ModPresets.FirstOrDefault();
                RefreshModPackWorkspace();
            }
            HasPresetRestorePoint = hasPresetRestorePoint;
            InstanceLogs.ReplaceAll(logs);
            SelectedLogFile = InstanceLogs.FirstOrDefault();
            requiresSteamDesktop = needsSteam;
            LaunchPreflight = preflight;
            if (thunderstore is not null && thunderstoreState is not null)
                await thunderstore.SetInstalledStateAsync(record, thunderstoreState, modHealthReports, preflight.Issues);
            lock (disposeLock)
            {
                if (generation == Volatile.Read(ref detailsLoadGeneration)
                    && !lifetimeCancellation.IsCancellationRequested
                    && externalContentAdoptionTask.IsCompleted
                    && AdoptExternalContentCommand.ExecutionTask?.IsCompleted != false)
                {
                    externalContentAdoptionTask = PromptAdoptExternalContentAsync(record);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (IsExpectedInstanceDetailsException(exception))
        {
            if (generation == Volatile.Read(ref detailsLoadGeneration)
                && SelectedInstance?.Id == record.Id)
            {
                LaunchPreflight = new(false, false, false, false);
                ErrorMessage = Loc.ErrorMessageFor(exception);
            }
        }
        finally
        {
            if (generation == Volatile.Read(ref detailsLoadGeneration)
                && SelectedInstance?.Id == record.Id)
            {
                IsLoadingInstanceDetails = false;
            }
        }
    }

    private static bool IsExpectedInstanceDetailsException(Exception exception) =>
        exception is IOException
            or InvalidDataException
            or JsonException
            or UnauthorizedAccessException
            or InvalidOperationException;

    private async Task PromptAdoptExternalContentAsync(InstanceRecord record)
    {
        if (!CanAdoptExternalContent
            || string.Equals(adoptPromptedForInstance, record.Id, StringComparison.Ordinal)
            || externalContentConfirmPrompt is null
            || lifetimeCancellation.IsCancellationRequested)
        {
            return;
        }
        await ConfirmAndAdoptExternalContentAsync(record);
    }

    [RelayCommand]
    private async Task AdoptExternalContentAsync()
    {
        if (SelectedInstance?.Record is not { } record || !CanAdoptExternalContent
            || !externalContentAdoptionTask.IsCompleted
            || lifetimeCancellation.IsCancellationRequested)
        {
            return;
        }
        await ConfirmAndAdoptExternalContentAsync(record);
    }

    private async Task ConfirmAndAdoptExternalContentAsync(InstanceRecord record)
    {
        var cancellationToken = lifetimeCancellation.Token;
        try
        {
            if (externalContentConfirmPrompt is not null)
            {
                string message = ExternalModAdoptCount == 0
                    ? Loc["AdoptExternalContentMessageNoMods"]
                    : string.Format(
                        Loc["AdoptExternalContentMessage"],
                        ExternalModAdoptCount);
                bool confirmed = await externalContentConfirmPrompt(
                    Loc["AdoptExternalContentTitle"],
                    message,
                    Loc["AdoptExternalContent"]).WaitAsync(cancellationToken);
                if (!confirmed)
                {
                    return;
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (SelectedInstance?.Id != record.Id)
            {
                return;
            }
            // A declined prompt remains available on the next selection. Once
            // confirmed, refreshes must not offer adoption while it is running.
            adoptPromptedForInstance = record.Id;
            await AdoptExternalContentCoreAsync(record, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (IsExpectedInstanceDetailsException(exception))
        {
            if (!cancellationToken.IsCancellationRequested && SelectedInstance?.Id == record.Id)
            {
                ErrorMessage = Loc.ErrorMessageFor(exception);
            }
        }
    }

    private async Task AdoptExternalContentCoreAsync(
        InstanceRecord record,
        CancellationToken cancellationToken)
    {
        var loaderManager = CreateLoaderManager(record);
        var modManager = CreateModManager(record);
        var failures = new List<string>();
        try
        {
            if (await loaderManager.GetReceiptAsync(cancellationToken) is null)
            {
                var inspection = await loaderManager.InspectAsync(cancellationToken);
                if (inspection.Ownership == LoaderOwnership.External
                    && (inspection.State is LoaderState.BepInEx or LoaderState.Drifted))
                {
                    try
                    {
                        await loaderManager.AdoptExternalAsync(cancellationToken);
                    }
                    catch (Exception exception) when (exception is IOException
                        or InvalidDataException
                        or InvalidOperationException
                        or UnauthorizedAccessException)
                    {
                        failures.Add(string.Format(Loc["LoaderErrorPrefix"], Loc.ErrorMessageFor(exception)));
                    }
                }
            }

            var discovery = await modManager.DiscoverAsync(
                await GetLoaderIdForDiscoveryAsync(loaderManager, cancellationToken),
                cancellationToken);
            if (discovery.ExternalMods.Count != 0)
            {
                failures.AddRange(await modManager.TakeOverAllExternalAsync(
                    discovery, cancellationToken));
                failures.AddRange(await MatchTakenOverModsToCatalogAsync(
                    record, modManager, cancellationToken));
            }
        }
        catch (Exception exception) when (exception is IOException
            or InvalidDataException
            or InvalidOperationException
            or UnauthorizedAccessException)
        {
            failures.Add(Loc.ErrorMessageFor(exception));
        }

        cancellationToken.ThrowIfCancellationRequested();
        bool wasSelected = SelectedInstance?.Id == record.Id;
        await RefreshAsync();
        cancellationToken.ThrowIfCancellationRequested();
        if (!wasSelected || SelectedInstance is { } selected && selected.Id != record.Id)
        {
            return;
        }
        if (SelectedInstance is null)
        {
            SelectedInstance = Instances.Instances.FirstOrDefault(instance => instance.Id == record.Id)
                ?? new InstanceItemViewModel(record, record.BuildId, record.BuildId, 0);
        }
        await LoadInstanceDetailsAsync(
            record,
            Interlocked.Increment(ref detailsLoadGeneration),
            cancellationToken);
        if (failures.Count == 0)
        {
            StatusMessage = Loc["AdoptExternalContentDone"];
        }
        else
        {
            ErrorMessage = Loc["AdoptExternalContentFailed"] + " " + string.Join("; ", failures);
        }
    }

    private async Task<string> GetLoaderIdForDiscoveryAsync(
        LoaderManager loaderManager,
        CancellationToken cancellationToken)
    {
        var inspection = await loaderManager.InspectAsync(cancellationToken);
        return inspection.PackageId ?? inspection.State switch
            {
                LoaderState.BepInEx => "bepinex-external",
                LoaderState.ModdingApi => "modding-api-external",
                _ => inspection.State.ToString()
            };
    }

    private async Task<IReadOnlyList<string>> MatchTakenOverModsToCatalogAsync(
        InstanceRecord record,
        ModManager modManager,
        CancellationToken cancellationToken)
    {
        var failures = new List<string>();
        var installed = await modManager.GetInstalledAsync(cancellationToken);
        var projectedCatalog = ModCatalogCompatibility.ProjectForBuild(catalog, record.BuildId);
        foreach (var receipt in installed.Where(receipt =>
                     receipt.Ownership == ModOwnership.LocalTakenOver
                     && receipt.Dependencies.Count == 0))
        {
            cancellationToken.ThrowIfCancellationRequested();
            ModDiscoveryEntry external = new()
            {
                Id = receipt.Id,
                Name = receipt.Name,
                LoaderId = receipt.LoaderId,
                InstallRoot = receipt.InstallRoot,
                Enabled = receipt.Enabled,
                Ownership = ModOwnership.LocalTakenOver,
                Files = receipt.Files.Select(file => file.RelativePath).ToArray(),
                EntryFiles = receipt.EntryFiles
            };
            var candidates = ModCatalogMatcher.Match(external, record.BuildId, projectedCatalog.Mods);
            ModManifest? selected = candidates.Count == 1
                ? candidates[0]
                : candidates.Count > 1 && catalogMatchPrompt is not null
                    ? await catalogMatchPrompt(candidates, receipt.Name).WaitAsync(cancellationToken)
                    : null;
            if (selected is null)
            {
                continue;
            }
            try
            {
                await modManager.RelinkReceiptToCatalogAsync(receipt.Id, selected, cancellationToken);
            }
            catch (Exception exception) when (exception is IOException
                or InvalidDataException
                or InvalidOperationException
                or UnauthorizedAccessException)
            {
                failures.Add($"{receipt.Name}: {Loc.ErrorMessageFor(exception)}");
            }
        }
        return failures;
    }

    [RelayCommand]
    private async Task MatchSelectedModToCatalogAsync()
    {
        if (SelectedInstance?.Record is not { } record
            || ModManagement.SelectedInstalledMod is not { } selected)
        {
            return;
        }
        var modManager = CreateModManager(record);
        var installed = await modManager.GetInstalledAsync(lifetimeCancellation.Token);
        var receipt = installed.FirstOrDefault(candidate =>
            string.Equals(candidate.Id, selected.Receipt?.Id, StringComparison.OrdinalIgnoreCase));
        if (receipt is null || receipt.Ownership != ModOwnership.LocalTakenOver)
        {
            return;
        }
        var projectedCatalog = ModCatalogCompatibility.ProjectForBuild(catalog, record.BuildId);
        ModDiscoveryEntry external = new()
        {
            Id = receipt.Id,
            Name = receipt.Name,
            LoaderId = receipt.LoaderId,
            InstallRoot = receipt.InstallRoot,
            Enabled = receipt.Enabled,
            Ownership = ModOwnership.LocalTakenOver,
            Files = receipt.Files.Select(file => file.RelativePath).ToArray(),
            EntryFiles = receipt.EntryFiles
        };
        var candidates = ModCatalogMatcher.Match(external, record.BuildId, projectedCatalog.Mods);
        if (candidates.Count == 0)
        {
            ErrorMessage = Loc["MatchToCatalogNoMatch"];
            return;
        }
        ModManifest? selectedManifest = candidates.Count == 1
            ? candidates[0]
            : catalogMatchPrompt is not null
                ? await catalogMatchPrompt(candidates, receipt.Name)
                : null;
        if (selectedManifest is null)
        {
            return;
        }
        try
        {
            await modManager.RelinkReceiptToCatalogAsync(receipt.Id, selectedManifest, lifetimeCancellation.Token);
            await RefreshAsync();
            if (SelectedInstance?.Id != record.Id)
            {
                SelectedInstance = Instances.Instances.FirstOrDefault(instance => instance.Id == record.Id)
                    ?? new InstanceItemViewModel(record, record.BuildId, record.BuildId, 0);
            }
            await LoadInstanceDetailsAsync(
                record,
                Interlocked.Increment(ref detailsLoadGeneration),
                lifetimeCancellation.Token);
            StatusMessage = Loc["MatchToCatalogDone"];
        }
        catch (Exception exception) when (exception is IOException
            or InvalidDataException
            or InvalidOperationException
            or UnauthorizedAccessException)
        {
            ErrorMessage = Loc["MatchToCatalogFailed"] + " " + Loc.ErrorMessageFor(exception);
        }
    }

    private async Task RefreshAfterFailedMutationAsync(string instanceId, string operationError)
    {
        try
        {
            await RefreshAsync();
            SelectedInstance = Instances.Instances.FirstOrDefault(instance => instance.Id == instanceId);
            ErrorMessage = operationError;
        }
        catch (Exception exception) when (exception is IOException
            or InvalidDataException
            or InvalidOperationException
            or System.Text.Json.JsonException)
        {
            ErrorMessage = $"{operationError} {Loc["RefreshFailed"]}: {Loc.ErrorMessageFor(exception)}";
        }
    }

    private async Task RunInstanceMutationAsync(
        string loadingKey, string loadingDetail, Func<InstanceRecord, Task> operation, InstanceRecord? target = null)
    {
        if ((target ?? SelectedInstance?.Record) is not { } record || IsMutationBlocked())
        {
            return;
        }

        var instanceId = record.Id;
        var operationCancellation = lifetimeCancellation.Token;
        Loading.Start(Loc[loadingKey], record.Name, Loc["LoadingRecovery"]);
        IsBusy = true;
        ErrorMessage = null;
        try
        {
            await instanceOperationCoordinator.RunAsync(
                record.Id,
                async cancellationToken =>
                {
                    if (new SystemHollowKnightProcessProbe(SelectedGame.ProcessName).IsRunning())
                    {
                        throw new InvalidOperationException(Loc["CloseGameFirst"]);
                    }
                    await EnsureTransactionsHealthyAsync(cancellationToken, Directory.GetParent(record.RootPath)!.FullName);
                    Loading.Step(loadingDetail);
                    await operation(record);
                },
                operationCancellation);
            operationCancellation.ThrowIfCancellationRequested();
            if (target is null || SelectedInstance?.Record == record)
            {
                await RefreshAsync();
                if (target is null)
                {
                    SelectedInstance = Instances.Instances.FirstOrDefault(instance => instance.Id == instanceId);
                }
            }
            else
            {
                Loading.Step(Loc["LoadingRefreshInstances"]);
                await RefreshUnselectedInstanceAsync(record, operationCancellation);
            }
            NotifyOperationCompleted();
        }
        catch (OperationCanceledException) when (operationCancellation.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is IOException
            or InvalidDataException
            or InvalidOperationException
            or UnauthorizedAccessException
            or HttpRequestException
            or KeyNotFoundException
            or ArgumentException
            or System.Text.Json.JsonException)
        {
            var operationError = Loc.ErrorMessageFor(exception);
            errorReporter.Capture(exception, Crystalfly.Core.Diagnostics.ErrorOperation.InstanceOperation);
            if (target is not null && SelectedInstance?.Record != record)
            {
                ErrorMessage = operationError;
            }
            else
            {
                await RefreshAfterFailedMutationAsync(instanceId, operationError);
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RefreshUnselectedInstanceAsync(InstanceRecord record, CancellationToken cancellationToken)
    {
        var manager = CreateLoaderManager(record);
        var inspection = await manager.InspectAsync(cancellationToken);
        var receipt = await manager.GetReceiptAsync(cancellationToken);
        var loaderId = inspection.PackageId ?? inspection.State switch
        {
            LoaderState.BepInEx => "bepinex-external",
            LoaderState.ModdingApi => "modding-api-external",
            _ => inspection.State.ToString()
        };
        var modCount = (await CreateModManager(record).DiscoverAsync(loaderId, cancellationToken)).Mods.Count;
        cancellationToken.ThrowIfCancellationRequested();
        if (SelectedInstance?.Record == record)
        {
            await RefreshAsync();
            return;
        }
        var loader = ProjectInstanceLoader(inspection.State, receipt);
        var existing = Instances.Instances.FirstOrDefault(item => item.Record == record);
        if (existing is null || (existing.ModCount == modCount && existing.LoaderDisplay == loader.Display
            && existing.IsVanilla == loader.IsVanilla))
        {
            return;
        }
        var updated = existing with { ModCount = modCount, LoaderDisplay = loader.Display, IsVanilla = loader.IsVanilla };
        foreach (var collection in new[] { Instances.Instances, Instances.VisibleInstances, Instances.SpeedrunInstances })
        {
            var index = collection.IndexOf(existing);
            if (index >= 0)
            {
                collection[index] = updated;
            }
        }
        lastInstanceProjection = lastInstanceProjection?.Select(item => item.Record == record
            ? (item.Record, inspection.State, receipt, modCount) : item).ToArray();
        PopulateSpeedrunSourceInstances();
    }

    private bool IsMutationBlocked()
    {
        if (IsBusy || IsSwitchingGame)
        {
            return true;
        }
        if (new SystemHollowKnightProcessProbe(SelectedGame.ProcessName).IsRunning())
        {
            ErrorMessage = Loc["CloseGameFirst"];
            return true;
        }
        return false;
    }

    private async Task EnsureTransactionsHealthyAsync(
        CancellationToken cancellationToken = default, string? versionRoot = null)
    {
        var recoveries = await FileTransaction.RecoverPendingAsync(
            Path.Combine(paths.GetVersionDataRoot(versionRoot ?? VersionRoot, SelectedGameId), "transactions"),
            cancellationToken);
        if (recoveries.Any(recovery => recovery.State == TransactionState.NeedsAttention))
        {
            throw new InvalidOperationException(Loc["RecoveryNeedsAttention"]);
        }
    }

    private async Task<InstanceRecord?> FindVanillaSourceAsync(string buildId, string? selectedInstanceId = null)
    {
        foreach (var candidate in Instances.Instances.Where(instance =>
                     instance.Record.BuildId == buildId
                     && (selectedInstanceId is null || instance.Id == selectedInstanceId)))
        {
            if (candidate.Record.Purpose == InstancePurpose.General
                && await CreateLoaderManager(candidate.Record).GetStateAsync() == LoaderState.Vanilla
                && (await CreateModManager(candidate.Record).GetInstalledAsync()).Count == 0)
            {
                return candidate.Record;
            }
        }
        return null;
    }

    private async Task VerifySpeedrunLaunchAsync(InstanceRecord instance)
    {
        // The main launcher can point at B while the speedrun page still displays A.
        // Select only an exact matching card, without rewriting the file about to be verified.
        if (SelectedInstance?.Record == instance && SelectedSpeedrunInstance?.Record != instance
            && Instances.SpeedrunInstances.FirstOrDefault(item => item.Record == instance) is { } card)
        {
            selectingVerificationCard = true;
            try { SelectedSpeedrunInstance = card; }
            finally { selectingVerificationCard = false; }
        }
        if (SelectedSpeedrunInstance?.Record == instance) SpeedrunReportPath = null;
        await FlushRuntimePatchesConfigurationAsync();
        var template = ResolveSpeedrunTemplate(instance)
            ?? throw new InvalidOperationException(Loc["SpeedrunTemplateMissing"]);
        var build = catalog.Builds.SingleOrDefault(candidate =>
            string.Equals(candidate.Id, instance.BuildId, StringComparison.Ordinal))
            ?? throw new InvalidOperationException(Loc["SpeedrunBuildMissing"]);
        SpeedrunSaveStatesMode saveStatesMode = GetSpeedrunSaveStatesMode(instance);
        var fileManifest = catalog.SpeedrunFileManifests.SingleOrDefault(candidate =>
            string.Equals(
                candidate.Id,
                RuntimePatchesPolicy.GetFileManifestId(
                    template.BuildId,
                    saveStatesMode,
                    template.FileManifestId),
                StringComparison.Ordinal))
            ?? throw new InvalidOperationException(Loc["SpeedrunManifestMissing"]);
        bool hasTransactionIssue;
        try
        {
            var recoveries = await FileTransaction.RecoverPendingAsync(
                Path.Combine(paths.GetVersionDataRoot(VersionRoot, SelectedGameId), "transactions"),
                lifetimeCancellation.Token);
            hasTransactionIssue = recoveries.Any(recovery => recovery.State == TransactionState.NeedsAttention);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            hasTransactionIssue = true;
        }
        bool hasLocalLowIssue;
        try
        {
            var isolation = new LocalLowIsolationService(
                GetSharedLocalLowPath(),
                paths.GetVersionDataRoot(VersionRoot, SelectedGameId));
            var recoveries = await isolation.RecoverPendingAsync(lifetimeCancellation.Token);
            hasLocalLowIssue = recoveries.Any(recovery => recovery.State is
                TransactionState.Prepared or TransactionState.Applying or TransactionState.NeedsAttention);
        }
        catch (Exception exception) when (exception is IOException
            or InvalidDataException
            or InvalidOperationException
            or UnauthorizedAccessException)
        {
            hasLocalLowIssue = true;
        }
        var result = await new SpeedrunEnvironmentVerifier().VerifyAndWriteReportAsync(
            new SpeedrunVerificationRequest
            {
                // Only the old 1.5.78 MultiSaveStates alias denotes the same current template.
                // Keep other stored IDs so the verifier can detect expired or mismatched profiles.
                Instance = instance is { BuildId: "1.5.78.11833", SpeedrunTemplateId: "runtime-patches-1578-multi" }
                    ? instance with { SpeedrunTemplateId = template.Id, SpeedrunSaveStatesMode = saveStatesMode }
                    : instance,
                Template = template,
                TemplateSource = SpeedrunTemplateSource.OfficialCatalog,
                SaveStatesMode = saveStatesMode,
                ExpectedBuild = build,
                CurrentRulesRevision = template.RulesRevision,
                FileManifest = fileManifest,
                RuntimePatchesConfigurationPath = GetRuntimePatchesConfigurationPath(instance),
                HasTransactionIssue = hasTransactionIssue,
                HasLocalLowIssue = hasLocalLowIssue,
                ReportsDirectory = Path.Combine(GetInstanceStateRoot(instance.Id), "speedrun-reports")
            });
        var verificationStatusKey = template.IsOfficial
            ? result.Report.IsOfficiallyVerified
                ? result.Report.Issues.Any(issue => issue.Severity == SpeedrunIssueSeverity.RuleWarning)
                    ? "SpeedrunVerifiedWithWarnings"
                    : "SpeedrunVerified"
                : "SpeedrunVerificationFailed"
            : "SpeedrunUnverifiedReport";
        // A passing verification (with or without rule warnings) only updates the
        // speedrun-page status; the banner is reserved for failures and the
        // unverified report so a successful check does not nag on every launch.
        var reminderVisible = verificationStatusKey is not ("SpeedrunVerified" or "SpeedrunVerifiedWithWarnings");
        if (SelectedSpeedrunInstance?.Record == instance)
        {
            SetSpeedrunReminder(verificationStatusKey, visible: reminderVisible);
            SpeedrunReportPath = result.ReportPath;
            SpeedrunReminderIsError = !result.Report.IsOfficiallyVerified;
        }
        if (template.IsOfficial && !result.Report.IsOfficiallyVerified)
        {
            throw new InvalidOperationException(Loc["SpeedrunVerificationFailed"]);
        }
    }

    private void OnQrChallengeChanged(object? sender, QrChallengeEventArgs eventArgs)
    {
        if (!ReferenceEquals(sender, steamSession)
            || Volatile.Read(ref steamSignInCancellation) is null
            || IsSteamLoggedIn)
        {
            return;
        }

        Interlocked.Exchange(ref steamQrChallengeReceived, 1);

        byte[] bytes;
        try
        {
            bytes = PngByteQRCodeHelper.GetQRCode(
                eventArgs.ChallengeUrl,
                QRCodeGenerator.ECCLevel.Q,
                6);
        }
        catch (Exception exception)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (ReferenceEquals(sender, steamSession)
                    && Volatile.Read(ref steamSignInCancellation) is not null
                    && !IsSteamLoggedIn)
                {
                    ErrorMessage = string.Format(CultureInfo.CurrentUICulture, Loc["SteamQrErrorPrefix"], Loc.ErrorMessageFor(exception));
                }
            });
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(sender, steamSession)
                || Volatile.Read(ref steamSignInCancellation) is null
                || IsSteamLoggedIn)
            {
                return;
            }

            Bitmap? image = null;
            try
            {
                using var stream = new MemoryStream(bytes, writable: false);
                image = new Bitmap(stream);
                QrCodeImage = image;
                image = null;
                SteamStatus = Loc["SteamScanQr"];
            }
            catch (Exception exception)
            {
                image?.Dispose();
                ErrorMessage = string.Format(CultureInfo.CurrentUICulture, Loc["SteamQrErrorPrefix"], Loc.ErrorMessageFor(exception));
            }
        });
    }

    private void OnSystemProxyChanged(object? sender, SystemProxyChangedEventArgs eventArgs)
    {
        void ApplyChange()
        {
            SteamNetworkStatus = FormatSteamNetworkStatus(eventArgs.Current);
            if (Volatile.Read(ref steamSignInCancellation) is { } signIn && !IsSteamLoggedIn)
            {
                if (Interlocked.Exchange(ref steamQrRestartPending, 1) == 0)
                {
                    _ = RestartSteamQrAfterCurrentAttemptAsync(SignInWithQrCommand.ExecutionTask);
                }
                signIn.Cancel();
                SteamStatus = Loc["SteamNetworkReconnecting"];
                return;
            }
            QueueSteamReconnect();
        }

        if (Application.Current is not null && !Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(ApplyChange);
        }
        else
        {
            ApplyChange();
        }
    }

    private async Task RestartSteamQrAfterCurrentAttemptAsync(Task? currentAttempt)
    {
        try
        {
            if (currentAttempt is not null)
            {
                await currentAttempt;
            }
            if (!IsOfflineMode && !lifetimeCancellation.IsCancellationRequested && !IsSteamLoggedIn)
            {
                await SignInWithQrCommand.ExecuteAsync(null);
            }
        }
        catch (OperationCanceledException) when (lifetimeCancellation.IsCancellationRequested)
        {
        }
        finally
        {
            Interlocked.Exchange(ref steamQrRestartPending, 0);
        }
    }

    private void OnSteamConnectionLost(object? sender, SteamConnectionLostEventArgs eventArgs)
    {
        void ApplyDisconnect()
        {
            if (!ReferenceEquals(sender, steamSession) || lifetimeCancellation.IsCancellationRequested)
            {
                return;
            }
            IsSteamLoggedIn = false;
            SteamStatus = Loc["SteamNetworkReconnecting"];
            SteamNetworkStatus = FormatSteamNetworkFailure(eventArgs.Exception);
            QueueSteamReconnect();
        }

        if (Application.Current is not null && !Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(ApplyDisconnect);
        }
        else
        {
            ApplyDisconnect();
        }
    }

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs args)
    {
        if (!args.IsAvailable || lifetimeCancellation.IsCancellationRequested)
        {
            return;
        }
        if (Application.Current is not null && !Dispatcher.UIThread.CheckAccess())
            Dispatcher.UIThread.Post(() => QueueSteamReconnect(downloadsOnly: true));
        else
            QueueSteamReconnect(downloadsOnly: true);
    }

    private void QueueSteamReconnect(bool downloadsOnly = false)
    {
        if (IsOfflineMode
            || lifetimeCancellation.IsCancellationRequested
            || !File.Exists(Path.Combine(paths.ApplicationDataRoot, "steam-token.dat")))
        {
            return;
        }

        lock (steamReconnectQueueLock)
        {
            steamReconnectTask = ReconnectSteamAfterAsync(steamReconnectTask, downloadsOnly);
        }
    }

    private async Task ReconnectSteamAfterAsync(Task previous, bool downloadsOnly)
    {
        try
        {
            await previous;
            if (downloadsOnly)
                await steamOfflineTransitionTask;
        }
        catch (OperationCanceledException) when (lifetimeCancellation.IsCancellationRequested)
        {
            return;
        }

        if (IsOfflineMode || lifetimeCancellation.IsCancellationRequested)
        {
            return;
        }

        if (downloadsOnly && (IsSteamSessionLoggedOn()
            || Volatile.Read(ref steamSignInCancellation) is not null
            || !DownloadCenter.DownloadQueue.Groups.Any(group =>
                !group.IsUserPaused
                && group.State is DownloadQueueGroupState.Pending or DownloadQueueGroupState.Running
                    or DownloadQueueGroupState.WaitingForNetwork
                && group.Items.Any(SteamDownloadQueueGroupFactory.IsSteamItem))))
        {
            return;
        }

        await DownloadCenter.DownloadQueue.InitializeAsync(lifetimeCancellation.Token);
        await DownloadCenter.DownloadQueue.PauseSteamDownloadsAsync(lifetimeCancellation.Token);
        IsSteamLoggedIn = false;
        SteamStatus = Loc["SteamNetworkReconnecting"];
        await steamReconnect();
    }

    private SteamAuthenticationSession CreateSteamSession(bool includeQrEvents)
    {
        var session = new SteamAuthenticationSession(
            tokenStore,
            guardCallback: CreateGuardCallback(),
            systemProxy: systemProxy);
        session.ConnectionLost += OnSteamConnectionLost;
        if (includeQrEvents)
        {
            session.QrChallengeChanged += OnQrChallengeChanged;
        }
        return session;
    }

    private ISteamGuardCallback? CreateGuardCallback()
    {
        if (guardCodePrompt is null && deviceConfirmationPrompt is null)
        {
            return null;
        }
        return new SteamGuardPromptCallback(
            getDeviceCode: previousIncorrect => guardCodePrompt is null
                ? Task.FromResult<string?>(null)
                : guardCodePrompt(
                    Loc["SteamGuardDeviceTitle"],
                    Loc["SteamGuardDeviceMessage"],
                    previousIncorrect),
            getEmailCode: (email, previousIncorrect) => guardCodePrompt is null
                ? Task.FromResult<string?>(null)
                : guardCodePrompt(
                    Loc["SteamGuardEmailTitle"],
                    Loc["SteamGuardEmailMessage"] + " " + email,
                    previousIncorrect),
            acceptDeviceConfirmation: () => deviceConfirmationPrompt is null
                ? Task.FromResult<bool?>(false)
                : deviceConfirmationPrompt());
    }

    private HttpClientHandler CreateSystemProxyHandler() => new()
    {
        Proxy = systemProxy,
        UseProxy = true
    };

    private string FormatSteamNetworkStatus(SystemProxySnapshot snapshot) =>
        Loc[snapshot.Enabled ? "SteamProxyDetected" : "SteamProxyDirect"];

    private string FormatSteamNetworkFailure(Exception exception)
    {
        if (exception is OperationCanceledException or TimeoutException)
        {
            return Loc["SteamNetworkTimeout"];
        }
        if (exception is HttpRequestException { StatusCode: { } statusCode })
        {
            return $"{Loc["SteamNetworkHttpError"]} · {(int)statusCode}";
        }
        if (exception is HttpRequestException or IOException)
        {
            return Loc["SteamNetworkDisconnected"];
        }
        return Loc["SteamNetworkUnavailable"];
    }

    private static bool IsTransientSteamNetworkFailure(Exception exception) =>
        exception is IOException or HttpRequestException or TimeoutException or OperationCanceledException
        || (exception.InnerException is not null && IsTransientSteamNetworkFailure(exception.InnerException));

    private Task<GameCatalog> LoadCatalogAsync(CancellationToken cancellationToken = default) =>
        LoadCatalogAsync(cancellationToken, cacheOnly: false);

    private async Task<GameCatalog> LoadCatalogAsync(CancellationToken cancellationToken, bool cacheOnly)
    {
        // Reuse each source's validated cache fallback without changing the user's network mode.
        using var cachePolicy = cacheOnly ? new NetworkPolicy(isOffline: true) : null;
        using var cacheClient = cachePolicy is null ? null
            : new HttpClient(new NetworkPolicyHandler(cachePolicy, new HttpClientHandler()));
        var metadataClient = cacheClient ?? metadataHttpClient;
        var baseCatalogTask = Task.Run(() => CatalogProvider.LoadAsync(
            new Uri("https://raw.githubusercontent.com/wzxnb2333/Crystalfly/main/catalog/catalog.v1.json"),
            Path.Combine(paths.ApplicationDataRoot, "catalog", "catalog.v1.json"),
            metadataClient,
            cancellationToken: cancellationToken), cancellationToken);
        officialCatalogResult = null;
        customModLinksResult = null;
        customModLinksError = null;
        Task<(CustomModLinksLoadResult? Result, string? Error)>? customModLinksTask = null;
        Task<OfficialCatalogLoadResult>? officialCatalogTask = null;
        if (settings.CustomModLinks is { } customModLinks)
        {
            customModLinksTask = Task.Run(async () =>
            {
                try
                {
                    var loaded = await CustomModLinksSource.LoadAsync(
                        customModLinks,
                        metadataClient,
                        Path.Combine(paths.ApplicationDataRoot, "catalog", "custom-modlinks.json"),
                        cancellationToken);
                    return ((CustomModLinksLoadResult?)loaded, (string?)null);
                }
                catch (Exception exception) when (exception is HttpRequestException
                    or IOException
                    or InvalidDataException
                    or UnauthorizedAccessException
                    or ArgumentException)
                {
                    return ((CustomModLinksLoadResult?)null, (string?)Loc.ErrorMessageFor(exception));
                }
            }, cancellationToken);
        }
        else
        {
            officialCatalogTask = Task.Run(() => OfficialCatalogSource.LoadAsync(
                metadataClient,
                Path.Combine(paths.ApplicationDataRoot, "catalog", "hk-modlinks.v77.json"),
                cancellationToken), cancellationToken);
        }
        var translationTask = Task.Run(() => ModTranslationSource.LoadAsync(
            metadataClient,
            Path.Combine(paths.ApplicationDataRoot, "catalog", "mod-translations.zh-CN.v1.json"),
            cancellationToken), cancellationToken);
        var activityTask = Task.Run(() => ModActivitySource.LoadAsync(
            metadataClient,
            Path.Combine(paths.ApplicationDataRoot, "catalog", "mod-activity.v1.json"),
            cancellationToken), cancellationToken);

        await Task.WhenAll(
            baseCatalogTask,
            (Task?)customModLinksTask ?? officialCatalogTask!,
            translationTask,
            activityTask);

        var result = await baseCatalogTask;
        if (customModLinksTask is not null)
        {
            (customModLinksResult, customModLinksError) = await customModLinksTask;
            if (customModLinksResult is not null)
            {
                result = CatalogMerger.Merge(result, null, null, [customModLinksResult.Catalog]);
            }
        }
        else
        {
            officialCatalogResult = await officialCatalogTask!;
            if (officialCatalogResult.Status != OfficialCatalogLoadStatus.Failed)
            {
                result = CatalogMerger.Merge(result, null, null, [officialCatalogResult.Catalog]);
            }
        }
        modTranslationResult = await translationTask;
        modTranslations = modTranslationResult.Catalog;
        modActivityResult = await activityTask;
        modActivityCatalog = modActivityResult.Catalog;
        ApplicationLog.Write(
            Path.Combine(paths.ApplicationDataRoot, "logs", "crystalfly.log"),
            "mod-translation-catalog",
            $"source={modTranslationResult.Status} count={modTranslationResult.ModCount}"
                + (string.IsNullOrWhiteSpace(modTranslationResult.Reason)
                    ? string.Empty
                    : $" reason={modTranslationResult.Reason}"));
        ApplicationLog.Write(
            Path.Combine(paths.ApplicationDataRoot, "logs", "crystalfly.log"),
            "mod-activity-catalog",
            $"source={modActivityResult.Status} count={modActivityResult.Catalog.Entries.Count}"
                + (string.IsNullOrWhiteSpace(modActivityResult.Reason)
                    ? string.Empty
                    : $" reason={modActivityResult.Reason}"));
        OnPropertyChanged(nameof(OfficialModCatalogStatus));
        OnPropertyChanged(nameof(OfficialModCatalogSummary));
        OnPropertyChanged(nameof(OfficialModCatalogError));

        var customCatalogs = new List<GameCatalog>(settings.CustomCatalogs.Count);
        var customCatalogErrors = new List<string>();
        var customCatalogTasks = settings.CustomCatalogs.Select(definition => Task.Run(async () =>
        {
            try
            {
                var customResult = await CustomCatalogSource.LoadWithCacheAsync(
                    definition.Namespace,
                    new Uri(definition.Url),
                    GetCustomCatalogCachePath(definition),
                    metadataClient,
                    cancellationToken);
                var warning = customResult.Status == CustomCatalogLoadStatus.Cached
                    ? $"{definition.Namespace}: {Loc["TsCached"]}（{Loc.ErrorTextFor(customResult.Reason ?? string.Empty)}）"
                    : null;
                return ((GameCatalog?)customResult.Catalog, warning);
            }
            catch (Exception exception) when (exception is HttpRequestException
                or InvalidDataException
                or System.Text.Json.JsonException
                or UriFormatException
                or ArgumentException
                || exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                return ((GameCatalog?)null, (string?)$"{definition.Namespace}: {Loc.ErrorMessageFor(exception)}");
            }
        }, cancellationToken)).ToArray();
        var customCatalogResults = await Task.WhenAll(customCatalogTasks);
        foreach (var (loadedCatalog, error) in customCatalogResults)
        {
            if (loadedCatalog is not null)
            {
                customCatalogs.Add(loadedCatalog);
            }
            if (error is not null)
            {
                customCatalogErrors.Add(error);
            }
        }
        var customMerge = CatalogProvider.MergeCustomCatalogs(result, customCatalogs);
        customCatalogErrors.AddRange(customMerge.RejectedReasons.Select(Loc.ErrorTextFor));
        if (customCatalogErrors.Count > 0 && !cacheOnly)
        {
            ErrorMessage = string.Join(Environment.NewLine, customCatalogErrors);
        }
        return customMerge.Catalog;
    }

    private string GetCustomCatalogCachePath(CustomCatalogDefinition definition)
    {
        var identity = $"{definition.Namespace}\n{definition.Url}";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))
            .ToLowerInvariant();
        return Path.Combine(
            paths.ApplicationDataRoot,
            "catalog",
            "custom",
            $"{hash}.json");
    }

    private string UniqueInstanceName(string version)
    {
        var baseName = $"{SelectedGame.LocalLowDirectoryName} {version}";
        var name = baseName;
        for (var suffix = 2; ; suffix++)
        {
            var destination = InstanceDirectory.ResolveUnderRoot(VersionRoot, name);
            if (!Directory.Exists(destination) && !File.Exists(destination))
            {
                return name;
            }

            var suffixText = $" ({suffix})";
            name = $"{baseName[..Math.Min(baseName.Length, 255 - suffixText.Length)]}{suffixText}";
        }
    }

    private async Task DisposeCurrentSteamSessionAsync()
    {
        var session = Interlocked.Exchange(ref steamSession, null);
        if (session is null)
        {
            return;
        }

        session.QrChallengeChanged -= OnQrChallengeChanged;
        session.ConnectionLost -= OnSteamConnectionLost;
        await session.DisposeAsync();
    }

    private LoaderManifest? FindCatalogLoader(string id, string buildId) =>
        catalog.Loaders.FirstOrDefault(loader =>
            string.Equals(loader.Id, id, StringComparison.OrdinalIgnoreCase)
            && LoaderBuildCompatibility.CanInstall(loader, buildId));

    private LoaderManager CreateLoaderManager(InstanceRecord record)
    {
        var stateRoot = Path.GetDirectoryName(InstanceSidecar.GetMetadataPath(record.RootPath, record.Id))!;
        var dataRoot = Path.GetDirectoryName(Path.GetDirectoryName(stateRoot)!)!;
        return new LoaderManager(
            record.RootPath,
            Path.Combine(dataRoot, "transactions"),
            Path.Combine(stateRoot, "loader.json"),
            Path.Combine(dataRoot, "packages"),
            packageHttpClient);
    }

    private ModManager CreateModManager(InstanceRecord record)
    {
        var stateRoot = Path.GetDirectoryName(InstanceSidecar.GetMetadataPath(record.RootPath, record.Id))!;
        var dataRoot = Path.GetDirectoryName(Path.GetDirectoryName(stateRoot)!)!;
        return new ModManager(
            record.RootPath,
            Path.Combine(dataRoot, "transactions"),
            Path.Combine(stateRoot, "mods"),
            Path.Combine(dataRoot, "packages"),
            packageHttpClient);
    }

    public string? GetSelectedInstanceSaveDirectory() => SelectedInstance is null
        ? null
        : new LocalLowIsolationService(GetSharedLocalLowPath(), paths.GetVersionDataRoot(VersionRoot, SelectedGameId))
            .GetInstanceLocalLowPath(SelectedInstance.Id);

    public string? GetSelectedInstanceModDirectory() => SelectedInstance is null
        ? null
        : CurrentLoaderState switch
        {
            LoaderState.ModdingApi => Path.Combine(
                SelectedInstance.RootPath,
                "hollow_knight_Data",
                "Managed",
                "Mods"),
            LoaderState.BepInEx => Path.Combine(SelectedInstance.RootPath, "BepInEx", "plugins"),
            _ => null
        };

    private ModInstallService CreateModInstallService(InstanceRecord record) => new(
        record,
        catalog.Mods,
        catalog.Loaders,
        CreateLoaderManager(record),
        CreateModManager(record));

    private NamedSnapshotService CreateSnapshotService(string? versionRoot = null) => new(
        paths.GetVersionDataRoot(versionRoot ?? VersionRoot, SelectedGameId),
        IsHollowKnight ? HollowKnightProcessGuard.DefaultMutexName : SelectedGame.MutexName,
        new SystemHollowKnightProcessProbe(SelectedGame.ProcessName), SelectedGameId);

    private GlobalModSettingsService CreateGlobalModSettingsService(string? versionRoot = null) => new(
        new LocalLowIsolationService(
            GetSharedLocalLowPath(),
            paths.GetVersionDataRoot(versionRoot ?? VersionRoot, SelectedGameId)));

    private string GetInstanceStateRoot(string instanceId) =>
        Path.Combine(paths.GetVersionDataRoot(VersionRoot, SelectedGameId), "instances", instanceId);

    private string GetInstalledModGraphLayoutPath(string instanceId) =>
        Path.Combine(GetInstanceStateRoot(instanceId), "dependency-graph.layout.json");

    private string GetSharedLocalLowPath() => sharedLocalLowPathOverride ?? SelectedGame.GetLocalLowPath();

    public ValueTask DisposeAsync()
    {
        lock (disposeLock)
        {
            return new ValueTask(disposeTask ??= DisposeCoreAsync());
        }
    }

    private async Task DisposeCoreAsync()
    {
        if (gameUiStateReady) await SaveSettingsAsync();
        lock (settingsSaveQueueLock)
        {
            settingsSavesClosed = true;
        }
        lifetimeCancellation.Cancel();
        var pendingSavePreview = SaveGallery?.Loading;
        SaveGallery?.Dispose();
        if (pendingSavePreview is not null) await pendingSavePreview;
        var pendingExternalProtocolCommand = protocolService.PendingExecution;
        var detailsCancellation = Interlocked.Exchange(ref detailsLoadCancellation, null);
        detailsCancellation?.Cancel();
        var pendingDetailsLoad = detailsLoadTask;
        var contentCancellation = Interlocked.Exchange(ref selectedModContentLoadCancellation, null);
        contentCancellation?.Cancel();
        var pendingContentLoad = selectedModContentLoadTask;
        var speedrunLeaderboardCancellation = Interlocked.Exchange(ref speedrunLeaderboardLoadCancellation, null);
        speedrunLeaderboardCancellation?.Cancel();
        var pendingSpeedrunLeaderboardLoad = speedrunLeaderboardLoadTask;
        var pendingSpeedrunActivityRefreshLoop = speedrunActivityRefreshLoopTask;
        var signInCancellation = Interlocked.Exchange(ref steamSignInCancellation, null);
        signInCancellation?.Cancel();
        downloadCancellation?.Cancel();
        try
        {
            try
            {
                static async Task AwaitBestEffortShutdownTaskAsync(Task task, CancellationToken shutdownToken)
                {
                    try
                    {
                        await task;
                    }
                    catch (Exception) when (shutdownToken.IsCancellationRequested)
                    {
                        // Shutdown has begun; a background refresh that faulted
                        // or was cancelled must not abort disposal.
                    }
                }

                await Task.WhenAll(
                    initializationTask ?? Task.CompletedTask,
                    LaunchGameCommand.ExecutionTask ?? Task.CompletedTask,
                    LaunchSpeedrunGameCommand.ExecutionTask ?? Task.CompletedTask,
                    ForceLaunchGameCommand.ExecutionTask ?? Task.CompletedTask,
                    CreateSpeedrunEnvironmentCommand.ExecutionTask ?? Task.CompletedTask,
                    ReinstallSpeedrunEnvironmentCommand.ExecutionTask ?? Task.CompletedTask,
                    FlushRuntimePatchesConfigurationAsync(),
                    SignInWithQrCommand.ExecutionTask ?? Task.CompletedTask,
                    SignInWithPasswordCommand.ExecutionTask ?? Task.CompletedTask,
                    DownloadBuildCommand.ExecutionTask ?? Task.CompletedTask,
                    PrepareMarketInstallTargetsCommand.ExecutionTask ?? Task.CompletedTask,
                    InstallMarketModCommand.ExecutionTask ?? Task.CompletedTask,
                    AdoptExternalContentCommand.ExecutionTask ?? Task.CompletedTask,
                    TestGitHubLatencyCommand.ExecutionTask ?? Task.CompletedTask,
                    githubLatencyRefreshTask,
                    pendingExternalProtocolCommand,
                    steamOfflineTransitionTask,
                    pendingDetailsLoad,
                    gameSwitchRefreshTask,
                    externalContentAdoptionTask,
                    pendingContentLoad,
                    AwaitBestEffortShutdownTaskAsync(pendingSpeedrunLeaderboardLoad, lifetimeCancellation.Token),
                    AwaitBestEffortShutdownTaskAsync(Leaderboard.PendingLoad, lifetimeCancellation.Token),
                    AwaitBestEffortShutdownTaskAsync(pendingSpeedrunActivityRefreshLoop, lifetimeCancellation.Token),
                    AwaitBestEffortShutdownTaskAsync(updateCleanupTask, lifetimeCancellation.Token),
                    catalogRefreshTask,
                    steamReconnectTask);
            }
            catch (OperationCanceledException) when (lifetimeCancellation.IsCancellationRequested)
            {
            }
            finally
            {
                try
                {
                    await FlushSettingsSavesAsync();
                    await Settings.DisposeBackgroundAppearanceAsync();
                }
                finally
                {
                    try
                    {
                        await DownloadCenter.DownloadQueue.DisposeAsync();
                    }
                    finally
                    {
                        DownloadCenter.Dispose();
                    }
                }
            }
        }
        finally
        {
            detailsCancellation?.Dispose();
            contentCancellation?.Dispose();
            speedrunLeaderboardCancellation?.Dispose();
            signInCancellation?.Dispose();
            try
            {
                if (disposeSteamOverride is not null)
                {
                    await disposeSteamOverride();
                }
                else if (steamSession is not null)
                {
                    await DisposeCurrentSteamSessionAsync();
                }
            }
            finally
            {
                QrCodeImage = null;
                systemProxy.Changed -= OnSystemProxyChanged;
                NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
                steamConnectionGate.Dispose();
                metadataHttpClient.Dispose();
                directMetadataHttpClient.Dispose();
                packageHttpClient.Dispose();
                thunderstoreHttpClient?.Dispose();
                githubLatencyService.Dispose();
                networkPolicy.Dispose();
                systemProxy.Dispose();
                lifetimeCancellation.Dispose();
            }
        }
    }
}
