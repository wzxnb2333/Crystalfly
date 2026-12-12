using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Crystalfly.App.Downloads;
using Crystalfly.App.Services;
using Crystalfly.Core.Models;
using Crystalfly.Core.Runtime;
using Crystalfly.Core.Serialization;
using Crystalfly.Core.Thunderstore;

namespace Crystalfly.App.ViewModels;

public sealed partial class ThunderstoreViewModel(
    LocalizationViewModel loc, ThunderstoreCatalogSource source, ThunderstorePackageStore store,
    Func<InstanceRecord?> getTarget, Func<bool> isOffline,
    Func<DownloadQueueGroup, Task> enqueue, Func<Task> refreshInstance,
    Func<InstanceRecord, ThunderstoreInstallPlan, bool, Task>? installOffline = null,
    Action? chooseInstance = null, Action? browseMarket = null,
    SilksongModTranslationSource? translationSource = null,
    ThunderstorePackageIconLoader? packageIconLoader = null,
    Action<string>? reportError = null,
    Func<IReadOnlyList<InstanceRecord>>? getInstallTargets = null,
    Func<string, string>? getInstalledGraphLayoutPath = null) : ViewModelBase
{
    private ThunderstoreCatalog? catalog;
    private Dictionary<string, ThunderstorePackage> packagesByName = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, long> packageDownloadsByName = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, string> packageSearchCache = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, string> descriptionHashCache = new(StringComparer.Ordinal);
    private readonly BatchObservableCollection<ThunderstorePackage> packages = [];
    private readonly BatchObservableCollection<ThunderstoreInstalledPackage> installed = [];
    private readonly BatchObservableCollection<SettingOption<string>> categories = [new("", loc["TsAllCategories"])];
    private SilksongModTranslationCatalog? searchCacheTranslationCatalog;
    private ThunderstoreInstallPlan? pendingPlan;
    private string? pendingTarget;
    private bool repairPlan;
    private Task operationTask = Task.CompletedTask;
    private int generation;
    private int installedRefreshGeneration;
    private string? requestedCategory;
    private string? contextTargetKey;
    private bool suppressFilters;
    private bool suppressSelectionNotify;
    public int SortIndex => Math.Max(0, SortOptions.ToList().IndexOf(Sort));
    public void RestoreFilters(string? category, int sort, bool showDeprecated, string? searchText = null)
    {
        suppressFilters = true;
        try
        {
            if (searchText is not null) SearchText = searchText;
            requestedCategory = category;
            Sort = SortOptions[Math.Clamp(sort, 0, SortOptions.Count - 1)];
            ShowDeprecated = showDeprecated;
            RebuildCategories();
        }
        finally { suppressFilters = false; }
        ApplyPackageLocatorSearch(SearchText);
    }
    private Func<InstanceRecord, ThunderstoreInstallPlan, bool, Task>? OfflineInstaller => isOffline() ? installOffline : null;
    public string ConfirmInstallText => loc[launchRepairTarget is null && OfflineInstaller is not null ? "TsInstallFromCache" : "TsConfirmInstall"];
    internal void RefreshInstallAction() => OnPropertyChanged(nameof(ConfirmInstallText));
    public LocalizationViewModel Loc => loc;
    public ThunderstorePackageIconLoader? PackageIconLoader => packageIconLoader;
    public ObservableCollection<ThunderstorePackage> Packages => packages;
    public ObservableCollection<ThunderstoreInstalledPackage> Installed => installed;
    public ObservableCollection<SettingOption<string>> Categories => categories;
    public IReadOnlyList<string> SortOptions { get; private set; } = [loc["TsSortUpdated"], loc["TsSortDownloads"], loc["TsSortName"]];
    [ObservableProperty] public partial string SearchText { get; set; } = "";
    [ObservableProperty] public partial SettingOption<string>? Category { get; set; } = new("", loc["TsAllCategories"]);
    [ObservableProperty] public partial string Sort { get; set; } = loc["TsSortUpdated"];
    [ObservableProperty] public partial bool ShowDeprecated { get; set; }
    public LoadingProgress Loading { get; } = new();
    [ObservableProperty] public partial bool IsLoading { get; set; }
    [ObservableProperty] public partial string Status { get; set; } = "";
    [ObservableProperty] public partial string? Error { get; set; }
    partial void OnErrorChanged(string? value)
    {
        if (!string.IsNullOrWhiteSpace(value)) reportError?.Invoke(value);
    }
    [ObservableProperty] public partial ThunderstorePackage? SelectedPackage { get; set; }
    [ObservableProperty] public partial ThunderstoreVersion? SelectedVersion { get; set; }
    [ObservableProperty] public partial ThunderstoreInstalledPackage? SelectedInstalled { get; set; }
    [ObservableProperty] public partial IReadOnlyList<ThunderstoreVersion> Versions { get; set; } = [];
    [ObservableProperty] public partial string PreviewText { get; set; } = "";
    [ObservableProperty] public partial bool HasPlan { get; set; }
    [ObservableProperty] public partial string Document { get; set; } = "";
    [ObservableProperty] public partial string? PendingUninstall { get; set; }
    public void RefreshLocalization()
    {
        RefreshInstallAction();
        var index = SortOptions.ToList().IndexOf(Sort);
        SortOptions = [loc["TsSortUpdated"], loc["TsSortDownloads"], loc["TsSortName"]];
        OnPropertyChanged(nameof(SortOptions));
        Sort = SortOptions[Math.Max(0, index)];
        OnPropertyChanged(nameof(TargetName));
        OnPropertyChanged(nameof(SelectedPackagesText));
        OnPropertyChanged(nameof(InstalledSelectionText));
        RebuildCategories();
        NotifyTranslationProjection();
        ShowOriginalDocument = !Chinese;
        PresentDocument();
        var installedStatus = InstalledStatus?.Value ?? "all";
        OnPropertyChanged(nameof(InstalledStatusOptions));
        InstalledStatus = InstalledStatusOptions.First(item => item.Value == installedStatus);
        FilterInstalled();
        RebuildInstalledGraph();
        NotifyInstalledDetails();
        NotifyActions();
    }
    private void RebuildCategories()
    {
        var selected = requestedCategory ?? Category?.Value ?? "";
        var next = new List<SettingOption<string>> { new("", loc["TsAllCategories"]) };
        foreach (var category in (catalog?.Packages.SelectMany(item => item.Categories) ?? []).Distinct().Order())
        {
            var key = "TsCategory" + category.Replace(" ", "", StringComparison.Ordinal);
            var label = loc[key];
            next.Add(new(category, Chinese && translations.Catalog.CategoryNames.TryGetValue(category, out var translated)
                ? translated : label == key ? category : label));
        }
        categories.ReplaceAll(next);
        Category = Categories.FirstOrDefault(item => item.Value == selected) ?? Categories[0];
        if (catalog is not null) requestedCategory = null;
    }
    public string TargetName => getTarget()?.Name ?? loc["NoInstance"];
    public string TargetBuild => getTarget()?.BuildId ?? "—";

    partial void OnSearchTextChanged(string value)
    {
        if (suppressFilters) return;
        if (Error == loc["TsVersionMissing"]) Error = null;
        ApplyPackageLocatorSearch(value);
    }
    partial void OnCategoryChanged(SettingOption<string>? value) => Filter();
    partial void OnSortChanged(string value) => Filter();
    partial void OnShowDeprecatedChanged(bool value) => Filter();
    partial void OnSelectedPackageChanged(ThunderstorePackage? value)
    {
        var previousSuppress = suppressSelectionNotify;
        suppressSelectionNotify = true;
        try
        {
            Versions = value?.Versions.Where(item => item.IsActive).OrderByDescending(item => ThunderstoreIdentity.Version(item.VersionNumber)).ToArray() ?? [];
            SelectedVersion = Versions.FirstOrDefault();
            ResetDocument();
            ResetPlan();
        }
        finally
        {
            suppressSelectionNotify = previousSuppress;
        }
        if (!suppressSelectionNotify)
        {
            NotifySelectionDetails();
        }
    }
    partial void OnSelectedVersionChanged(ThunderstoreVersion? value)
    {
        ResetDocument();
        ResetPlan();
        if (!suppressSelectionNotify)
        {
            NotifySelectionDetails();
        }
        NotifyActions();
    }
    partial void OnSelectedInstalledChanged(ThunderstoreInstalledPackage? value)
    {
        PendingUninstall = null;
        if (value is not null) InstalledGraph.FocusNode(value.FullName);
        NotifyInstalledDetails();
        NotifyActions();
        if (value is null)
        {
            NotifySelectionDetails();
            return;
        }
        var previousSuppress = suppressSelectionNotify;
        suppressSelectionNotify = true;
        try
        {
            SelectedPackage = FindCatalogPackage(value.FullName);
            SelectedVersion = Versions.FirstOrDefault(item => item.VersionNumber == value.Version) ?? SelectedVersion;
        }
        finally
        {
            suppressSelectionNotify = previousSuppress;
        }
        NotifySelectionDetails();
    }
    public async Task SetContextAsync(bool refreshInstalled = true)
    {
        var target = getTarget();
        var key = target is null ? "" : $"{target.GameId}:{target.Id}:{target.RootPath}";
        if (contextTargetKey == key)
        {
            if (refreshInstalled) await RefreshInstalledAsync();
            return;
        }
        contextTargetKey = key;
        generation++;
        RequiredModIssues = [];
        selectedInstalled.Clear();
        installedSelectionAnchor = null;
        installedHealth = new Dictionary<string, ModHealthReport>();
        InstalledGraph = Crystalfly.App.ViewModels.DependencyGraph.DependencyGraphModel.Create([], []);
        NotifyInstalledSelection();
        ResetPlan();
        PendingUninstall = null;
        SelectedInstalled = null;
        ResetDocument();
        Error = null;
        Status = "";
        NotifyActions();
        OnPropertyChanged(nameof(TargetName));
        OnPropertyChanged(nameof(TargetBuild));
        if (refreshInstalled) await RefreshInstalledAsync();
        else
        {
            installedRefreshGeneration++;
            installed.ReplaceAll([]);
            installedMods.ReplaceAll([]);
            NotifyInstalledProjection();
            OnPropertyChanged(nameof(InstalledCount));
        }
    }
    private void ResetPlan() { launchRepairTarget = null; HasPlan = false; pendingPlan = null; pendingTarget = null; installTarget = null; installRequests = []; installPreset = null; PreviewText = ""; NotifyActions(); }
    private void Filter(string? locatedPackage = null)
    {
        if (catalog is null || suppressFilters) return;
        locatedPackage ??= ResolvePackageLocator(SearchText)?.Package.FullName;
        var query = catalog.Packages.Where(item => (ShowDeprecated || !item.IsDeprecated)
            && (locatedPackage is not null ? item.FullName.Equals(locatedPackage, StringComparison.OrdinalIgnoreCase)
                : (string.IsNullOrEmpty(Category?.Value) || item.Categories.Contains(Category.Value, StringComparer.OrdinalIgnoreCase))
                    && (string.IsNullOrWhiteSpace(SearchText) || MatchesSearch(item, SearchText.Trim()))));
        query = Sort == loc["TsSortName"] ? query.OrderBy(item => item.FullName, StringComparer.OrdinalIgnoreCase)
            : Sort == loc["TsSortDownloads"] ? query.OrderByDescending(item => packageDownloadsByName.GetValueOrDefault(item.FullName))
            : query.OrderByDescending(item => item.UpdatedAt);
        var previous = SelectedPackage?.FullName;
        var version = SelectedVersion?.VersionNumber;
        var filtered = query.ToArray();
        suppressPackageDisplaySync = true;
        try { packages.ReplaceAll(filtered); }
        finally { suppressPackageDisplaySync = false; }
        if (previous is not null)
        {
            var selected = Packages.FirstOrDefault(item => item.FullName == previous);
            SelectedPackage = selected;
            if (version is not null && selected is not null)
                SelectedVersion = Versions.FirstOrDefault(item => item.VersionNumber == version) ?? SelectedVersion;
        }
        NotifyActions();
        NotifyPackageProjection();
    }
    [RelayCommand(CanExecute = nameof(CanRefresh))]
    private Task RefreshAsync() => RunAsync("LoadingCatalog", "Thunderstore", RefreshCatalogAsync);
    private async Task RefreshCatalogAsync()
    {
        Loading.Step(loc["LoadingCatalogCache"]);
        try { await ReadCatalogAsync(); }
        finally { Loading.Step(string.Empty); }
    }

    private async Task ReadCatalogAsync()
    {
        var offline = isOffline();
        if (catalog is null && await source.TryReadCacheAsync() is { } cached)
        {
            Loading.Step(string.Format(loc.Culture, loc["LoadingCatalogIndex"], cached.Packages.Count));
            var translationsTask0 = translations.RefreshAsync(offline: true);
            var indexTask0 = Task.Run(() => PrepareCatalogIndexes(cached));
            await Task.WhenAll(translationsTask0, indexTask0);
            ApplyCatalog(cached, await indexTask0);
            Loading.Step(loc["LoadingCheckMods"]);
            await RefreshInstalledAsync();
            if (offline)
            {
                NotifyActions();
                return;
            }
        }
        Loading.Step(loc[offline ? "LoadingCatalogCache" : "LoadingCatalogOnline"]);
        var catalogTask = source.LoadAsync(offline);
        var translationsTask = translations.RefreshAsync(offline);
        await Task.WhenAll(catalogTask, translationsTask);
        var loaded = await catalogTask;
        Loading.Step(string.Format(loc.Culture, loc["LoadingCatalogIndex"], loaded.Packages.Count));
        var prepared = await Task.Run(() => PrepareCatalogIndexes(loaded));
        var version = generation;
        ApplyCatalog(loaded, prepared);
        if (version == generation)
        {
            Loading.Step(loc["LoadingCheckMods"]);
            await RefreshInstalledAsync();
            NotifyActions();
        }
    }

    private sealed record PreparedCatalogIndexes(
        Dictionary<string, ThunderstorePackage> PackagesByName,
        Dictionary<string, long> PackageDownloadsByName,
        Dictionary<string, string> DescriptionHashes);

    private static PreparedCatalogIndexes PrepareCatalogIndexes(ThunderstoreCatalog value)
    {
        var byName = BuildPackageIndex(value.Packages);
        var downloads = BuildPackageDownloadsIndex(value.Packages);
        var hashes = new Dictionary<string, string>(value.Packages.Count, StringComparer.Ordinal);
        for (var i = 0; i < value.Packages.Count; i++)
        {
            if (value.Packages[i].Latest?.Description is { } description && !hashes.ContainsKey(description))
            {
                hashes[description] = SilksongModTranslationSource.Hash(description);
            }
        }
        return new(byName, downloads, hashes);
    }

    private void SetCatalog(ThunderstoreCatalog? value, PreparedCatalogIndexes? prepared = null)
    {
        catalog = value;
        packagesByName = value is null
            ? new Dictionary<string, ThunderstorePackage>(StringComparer.OrdinalIgnoreCase)
            : prepared?.PackagesByName ?? BuildPackageIndex(value.Packages);
        packageDownloadsByName = value is null
            ? new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase)
            : prepared?.PackageDownloadsByName ?? BuildPackageDownloadsIndex(value.Packages);
        packageSearchCache.Clear();
        descriptionHashCache = prepared?.DescriptionHashes ?? new Dictionary<string, string>(StringComparer.Ordinal);
    }

    private ThunderstorePackage? FindCatalogPackage(string fullName) =>
        packagesByName.TryGetValue(fullName, out var package) ? package : null;

    private static Dictionary<string, ThunderstorePackage> BuildPackageIndex(IReadOnlyList<ThunderstorePackage> packages)
    {
        var index = new Dictionary<string, ThunderstorePackage>(packages.Count, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < packages.Count; i++)
        {
            index[packages[i].FullName] = packages[i];
        }
        return index;
    }

    private static Dictionary<string, long> BuildPackageDownloadsIndex(IReadOnlyList<ThunderstorePackage> packages)
    {
        var index = new Dictionary<string, long>(packages.Count, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < packages.Count; i++)
        {
            var pkg = packages[i];
            long total = 0;
            for (var j = 0; j < pkg.Versions.Count; j++)
            {
                total += pkg.Versions[j].Downloads;
            }
            index[pkg.FullName] = total;
        }
        return index;
    }

    private void ApplyCatalog(ThunderstoreCatalog result, PreparedCatalogIndexes? prepared = null)
    {
        SetCatalog(result, prepared);
        RebuildCategories();
        ApplyPackageLocatorSearch(SearchText);
        if (Installed.Count > 0) NotifyInstalledProjection();
        Status = $"Thunderstore · {result.Packages.Count} · {loc[source.UsingCache ? "TsCached" : "TsOnline"]}";
        if (source.RefreshError is not null) Status += " · " + loc["TsRefreshFailedCache"];
    }
    internal Task SetInstalledStateAsync(InstanceRecord target, ThunderstoreInstallState state,
        IReadOnlyList<ModHealthReport> reports, IReadOnlyList<LaunchPreflightIssue>? issues = null) =>
        getTarget() == target ? RefreshInstalledAsync(state, reports, issues) : Task.CompletedTask;

    private async Task RefreshInstalledAsync(ThunderstoreInstallState? inspectedState = null,
        IReadOnlyList<ModHealthReport>? inspectedHealth = null, IReadOnlyList<LaunchPreflightIssue>? issues = null)
    {
        var refresh = ++installedRefreshGeneration;
        var target = getTarget();
        var targetKey = target is null ? "" : $"{target.GameId}:{target.Id}:{target.RootPath}";
        var sameTarget = contextTargetKey == targetKey;
        contextTargetKey ??= targetKey;
        var version = generation;
        var selectedName = SelectedInstalled?.FullName;
        var recheckHealth = installedHealth.Count > 0;
        if (target?.GameId != GameId.Silksong)
        {
            RequiredModIssues = [];
            installed.ReplaceAll([]);
            installedMods.ReplaceAll([]);
            installedHealth = new Dictionary<string, ModHealthReport>();
            SelectedInstalled = null;
            NotifyInstalledProjection();
            OnPropertyChanged(nameof(InstalledCount));
            RebuildInstalledGraph();
            NotifyActions();
            return;
        }
        if (!sameTarget && Installed.Count > 0)
        {
            RequiredModIssues = [];
            installed.ReplaceAll([]);
            installedMods.ReplaceAll([]);
            NotifyInstalledProjection();
            OnPropertyChanged(nameof(InstalledCount));
        }
        try
        {
            var service = new ThunderstoreInstallService(target, store);
            var (state, reports) = await Task.Run(async () =>
            {
                var state = inspectedState ?? await service.ReadStateAsync().ConfigureAwait(false);
                IReadOnlyList<ModHealthReport> reports = inspectedHealth
                    ?? (recheckHealth ? await service.AssessHealthAsync(state).ConfigureAwait(false) : []);
                return (state, reports);
            });
            if (refresh != installedRefreshGeneration || version != generation || getTarget() != target) return;
            var nextHealth = reports.ToDictionary(item => item.ModId, StringComparer.OrdinalIgnoreCase);
            var hasLocalChanges = catalog is not null && (state.Packages.Any(item => item.IsLocal && item.LocalPackage is not null)
                || catalog.Packages.Any(item => item.Owner == "Local"));
            if (sameTarget && !hasLocalChanges && InstalledStateEquals(state.Packages, nextHealth))
            {
                return;
            }
            installedHealth = nextHealth;
            installed.ReplaceAll(state.Packages);
            RequiredModIssues = issues?.Where(LaunchDependencyRepair.IsRequiredModIssue).ToArray()
                ?? LaunchPreflightEvaluator.GetDependencyIssues(ThunderstoreReceiptProjection.Mods(state, target.RootPath).InstalledReceipts);
            if (hasLocalChanges)
            {
                var local = state.Packages.Where(item => item.IsLocal && item.LocalPackage is not null).Select(item => item.LocalPackage!).ToArray();
                var names = local.Select(item => item.FullName).ToHashSet(StringComparer.OrdinalIgnoreCase);
                SetCatalog(catalog! with { Packages = catalog.Packages.Where(item => item.Owner != "Local" && !names.Contains(item.FullName)).Concat(local).ToArray() });
                Filter();
            }
            selectedInstalled.RemoveWhere(name => !Installed.Any(item => !item.IsLoader && item.FullName == name));
            FilterInstalled();
            SelectedInstalled = Installed.FirstOrDefault(item => item.FullName == selectedName);
            RebuildInstalledGraph();
            NotifyInstalledSelection();
            NotifyInstalledDetails();
            NotifyActions();
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
        { if (refresh == installedRefreshGeneration && version == generation && getTarget() == target) Error = loc.ErrorMessageFor(exception); }
    }

    private bool InstalledStateEquals(
        IReadOnlyList<ThunderstoreInstalledPackage> nextPackages,
        IReadOnlyDictionary<string, ModHealthReport> nextHealth)
    {
        if (Installed.Count != nextPackages.Count || installedHealth.Count != nextHealth.Count)
        {
            return false;
        }
        for (var i = 0; i < nextPackages.Count; i++)
        {
            var current = Installed[i];
            var candidate = nextPackages[i];
            if (!string.Equals(current.FullName, candidate.FullName, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(current.Version, candidate.Version, StringComparison.Ordinal)
                || !current.Dependencies.SequenceEqual(candidate.Dependencies)
                || current.Enabled != candidate.Enabled
                || current.Pinned != candidate.Pinned
                || current.IsLoader != candidate.IsLoader
                || current.IsLocal != candidate.IsLocal)
            {
                return false;
            }
        }
        foreach (var (id, report) in nextHealth)
        {
            if (!installedHealth.TryGetValue(id, out var existing)
                || existing.Status != report.Status
                || !existing.MissingFiles.SequenceEqual(report.MissingFiles)
                || !existing.ModifiedFiles.SequenceEqual(report.ModifiedFiles))
            {
                return false;
            }
        }
        return true;
    }
    [RelayCommand(CanExecute = nameof(CanPreview))] private Task PreviewInstallAsync() => PreviewAsync(false, false);
    [RelayCommand(CanExecute = nameof(CanPreview))] private Task PreviewUpdateAsync() => PreviewAsync(true, false);
    [RelayCommand(CanExecute = nameof(CanChangeInstalled))]
    private Task PreviewRepairAsync() =>
        SelectedInstalled is { } selected && RequiredModIssues.Any(issue =>
            string.Equals(issue.SubjectModId, selected.FullName, StringComparison.OrdinalIgnoreCase))
            ? PreviewRequiredModsAsync()
            : PreviewInstalledAsync(false, true);
    private Task PreviewAsync(bool latest, bool repair) => RunAsync("LoadingInstallPlan", SelectedPackage?.Name, async () =>
    {
        var target = GetAvailableInstallTargets().FirstOrDefault(item => item.Id == getTarget()?.Id)
            ?? GetAvailableInstallTargets().FirstOrDefault() ?? throw new InvalidOperationException(loc["NoInstance"]);
        if (catalog is null || SelectedPackage is null) throw new InvalidOperationException(loc["SelectMod"]);
        var selected = SelectedPackage;
        if (latest) SelectedVersion = selected.Latest;
        var version = SelectedVersion ?? throw new InvalidOperationException(loc["SelectMod"]);
        await CreatePlanAsync(target, selected, version, repair);
    });
    private void PresentPlan(InstanceRecord target, ThunderstoreInstallPlan plan,
        IReadOnlyList<(string Name, string? Version)> requests, bool repair, bool launchDependencyRepair = false,
        IReadOnlyDictionary<string, ThunderstorePresetEntry>? preset = null)
    {
        if (!GetAvailableInstallTargets().Contains(target)) return;
        PendingUninstall = null;
        // A resolved plan includes packages already installed on this instance.
        // Retargeting must start from the user's requests, never from that closure.
        installRequests = requests;
        installPreset = preset;
        pendingPlan = WithPresetState(plan, preset);
        launchRepairTarget = launchDependencyRepair ? target : null;
        RefreshInstallAction();
        pendingTarget = target.Id;
        installTarget = target;
        installContext = ContextKey();
        InstallTargets.Clear();
        foreach (var candidate in repair || launchDependencyRepair ? [target] : GetAvailableInstallTargets())
            InstallTargets.Add(new(this, candidate));
        NotifyInstallTarget();
        repairPlan = repair;
        PreviewText = PlanText(pendingPlan);
        OnPropertyChanged(nameof(PlanItems));
        HasPlan = true;
    }
    [RelayCommand(CanExecute = nameof(CanConfirm))]
    private Task ConfirmInstallAsync() => RunAsync(launchRepairTarget is null && OfflineInstaller is not null ? "LoadingModInstall" : "LoadingEnqueue", installTarget?.Name, async () =>
    {
        var target = installTarget ?? throw new InvalidOperationException(loc["TsTargetChanged"]);
        var plan = pendingPlan ?? throw new InvalidOperationException(loc["TsPreviewFirst"]);
        if (ContextKey() != installContext || target.Id != pendingTarget || !GetAvailableInstallTargets().Any(item =>
            item.Id == target.Id && item.RootPath == target.RootPath && item.BuildId == target.BuildId))
            throw new InvalidOperationException(loc["TsTargetChanged"]);
        if (launchRepairTarget is null && OfflineInstaller is { } installFromCache)
        {
            await installFromCache(target, plan, repairPlan);
            ResetPlan();
            Loading.Step(loc["LoadingCheckMods"]);
            await RefreshInstalledAsync();
            await refreshInstance();
            Status = loc["Complete"];
        }
        else
        {
            await enqueue(ThunderstoreQueueExecutor.Create(target, plan, string.Join(" + ", installRequests.Select(item => DisplayName(item.Name))), repairPlan));
            ResetPlan();
            Status = loc["AddedToDownloadQueue"];
        }
    });
    [RelayCommand] private void CancelPreview() => ResetPlan();
    [RelayCommand(CanExecute = nameof(CanChangeInstalled))]
    private Task ToggleEnabledAsync() => ChangeInstalledAsync(SelectedInstalled?.Enabled == true ? "LoadingModDisable" : "LoadingModEnable", async (service, package) =>
        await service.SetEnabledAsync(package.FullName, !package.Enabled));
    [RelayCommand(CanExecute = nameof(CanChangeInstalled))]
    private Task TogglePinnedAsync() => ChangeInstalledAsync(SelectedInstalled?.Pinned == true ? "LoadingModUnpin" : "LoadingModPin", async (service, package) =>
        await service.SetPinnedAsync(package.FullName, !package.Pinned));
    [RelayCommand(CanExecute = nameof(CanChangeInstalled))] private void RequestUninstall() { if (SelectedInstalled is { } item) PrepareUninstall([item.FullName]); }
    [RelayCommand] private void CancelUninstall() => PendingUninstall = null;
    [RelayCommand(CanExecute = nameof(CanUninstall))]
    private Task ConfirmUninstallAsync() => RunAsync("LoadingModRemove", ModCount(uninstallNames.Count), async () =>
    {
        if (PendingUninstall is null) return;
        if (uninstallContext != ContextKey()) throw new InvalidOperationException(loc["TsTargetChanged"]);
        await new ThunderstoreInstallService(RequireTarget(), store).UninstallAsync(uninstallNames);
        PendingUninstall = null;
        Loading.Step(loc["LoadingCheckMods"]);
        await RefreshInstalledAsync();
        await refreshInstance();
    });
    private Task ChangeInstalledAsync(string loadingKey, Func<ThunderstoreInstallService, ThunderstoreInstalledPackage, Task> action) => RunAsync(loadingKey, SelectedInstalled?.FullName, async () =>
    {
        var selected = SelectedInstalled ?? throw new InvalidOperationException(loc["SelectMod"]);
        await action(new ThunderstoreInstallService(RequireTarget(), store), selected);
        Loading.Step(loc["LoadingCheckMods"]);
        await RefreshInstalledAsync();
        await refreshInstance();
    });
    private (ThunderstorePackage Package, string? Version)? ResolvePackageLocator(string value)
    {
        value = value.Trim();
        if (catalog is null || value.Length == 0) return null;
        if (FindCatalogPackage(value) is { } exact) return (exact, null);
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Host != "thunderstore.io") return null;
        try
        {
            var (name, version) = ThunderstoreIdentity.ParseLink(value);
            return FindCatalogPackage(name) is { } package ? (package, version) : null;
        }
        catch (InvalidDataException) { return null; }
    }
    private void ApplyPackageLocatorSearch(string value)
    {
        var located = ResolvePackageLocator(value);
        if (located?.Package.IsDeprecated == true && !ShowDeprecated) ShowDeprecated = true;
        Filter(located?.Package.FullName);
        if (located is not { } target) return;
        Error = null;
        SelectedPackage = target.Package;
        SelectedVersion = target.Version is null ? Versions.FirstOrDefault()
            : Versions.FirstOrDefault(item => item.VersionNumber == target.Version);
        if (target.Version is not null && SelectedVersion is null) Error = loc["TsVersionMissing"];
    }
    [RelayCommand(CanExecute = nameof(CanReadDocument))]
    private Task ReadDocumentAsync(string name) => RunAsync("LoadingModDocument", SelectedPackage?.Name, () => LoadTranslatedDocumentAsync(name));
    public Task ImportZipAsync(string path) => RunAsync("LoadingModImport", Path.GetFileName(path), async () =>
    {
        var target = RequireTarget();
        await RequireCatalogAsync();
        var manifest = await ThunderstorePackageStore.ValidateAsync(path, null);
        var package = new ThunderstorePackage
        {
            Name = manifest.Name, Owner = "Local", FullName = "Local-" + manifest.Name,
            Versions = [new ThunderstoreVersion { Name = manifest.Name, FullName = "Local-" + manifest.Name + "-" + manifest.Version,
                VersionNumber = manifest.Version, FileSize = new FileInfo(path).Length, Dependencies = manifest.Dependencies }]
        };
        var cached = await store.ImportLocalAsync(path, new(package, package.Versions[0]));
        _ = cached;
        var augmented = catalog! with { Packages = catalog.Packages.Where(item => item.FullName != package.FullName).Append(package).ToArray() };
        SetCatalog(augmented);
        Filter();
        SelectedPackage = package;
        Loading.Step(loc["LoadingInstallPlan"]);
        var state = await new ThunderstoreInstallService(target, store).ReadStateAsync();
        (string Name, string? Version)[] requests = [(package.FullName, manifest.Version)];
        var plan = new ThunderstoreDependencyResolver(augmented).Resolve(target.GameId, target.BuildId,
            requests, state.Packages);
        plan = plan with { Packages = plan.Packages.Select(item => item.Package.FullName == package.FullName ? item with { IsLocal = true } : item).ToArray() };
        PresentPlan(target, plan, requests, false);
    });
    public Task ExportPresetAsync(string path) => RunAsync("LoadingPresetExport", Path.GetFileName(path), async () =>
    {
        var preset = await new ThunderstoreInstallService(RequireTarget(), store).CreatePresetAsync(Path.GetFileNameWithoutExtension(path));
        await AtomicJsonStore.WriteAsync(path, preset);
        Status = loc["Complete"];
    });
    public Task ImportPresetAsync(string path) => RunAsync("LoadingPresetImport", Path.GetFileName(path), async () =>
    {
        var target = RequireTarget();
        if (new FileInfo(path).Length > 1024 * 1024) throw new InvalidDataException(loc["TsInvalidPreset"]);
        var preset = await AtomicJsonStore.ReadAsync<ThunderstorePreset>(path);
        await PreviewPresetAsync(target, preset);
    });

    public async Task ImportSharedPresetAsync(InstanceRecord target, ThunderstorePreset preset)
    {
        var context = generation;
        await operationTask;
        await RunAsync("LoadingPresetImport", preset.Name, () =>
        {
            if (context != generation || getTarget() != target) throw new InvalidOperationException(loc["TsTargetChanged"]);
            return PreviewPresetAsync(target, preset);
        });
    }

    private async Task PreviewPresetAsync(InstanceRecord target, ThunderstorePreset preset)
    {
        var context = generation;
        if (preset.GameId != target.GameId || preset.Packages is null || preset.Packages.Count > 1000
            || preset.Packages.Any(item => item is null)
            || preset.Packages.Select(item => item.FullName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != preset.Packages.Count)
            throw new InvalidDataException(loc["TsInvalidPreset"]);
        await RequireCatalogAsync();
        if (context != generation || getTarget() != target) throw new InvalidOperationException(loc["TsTargetChanged"]);
        var state = await new ThunderstoreInstallService(target, store).ReadStateAsync();
        if (context != generation || getTarget() != target) throw new InvalidOperationException(loc["TsTargetChanged"]);
        var requests = preset.Packages.Select(item => (item.FullName, (string?)item.Version)).ToArray();
        var plan = new ThunderstoreDependencyResolver(catalog!).Resolve(target.GameId, target.BuildId, requests, state.Packages);
        PresentPlan(target, plan, requests, false,
            preset: preset.Packages.ToDictionary(item => item.FullName, StringComparer.OrdinalIgnoreCase));
    }

    private static ThunderstoreInstallPlan WithPresetState(ThunderstoreInstallPlan plan,
        IReadOnlyDictionary<string, ThunderstorePresetEntry>? preset) =>
        preset is null ? plan : plan with
        {
            Packages = plan.Packages.Select(item => preset.TryGetValue(item.Package.FullName, out var saved)
                ? item with { DesiredEnabled = saved.Enabled, DesiredPinned = saved.Pinned } : item).ToArray()
        };

    [ObservableProperty]
    public partial string LastSharedPresetUrl { get; set; } = string.Empty;
    private InstanceRecord RequireTarget() => getTarget() is { GameId: GameId.Silksong } target
        ? target : throw new InvalidOperationException(loc["NoInstance"]);
    private string ModCount(int count) => string.Format(loc.Culture, loc["SelectedModCount"], count);

    private Task RunAsync(string loadingKey, string? target, Func<Task> action)
    {
        if (IsLoading) return Task.CompletedTask;
        return operationTask = RunOperationAsync(loadingKey, target, action);
    }
    private async Task RunOperationAsync(string loadingKey, string? target, Func<Task> action)
    {
        var generationAtStart = generation;
        Error = null;
        Loading.Start(loc[loadingKey], target);
        IsLoading = true;
        try { await action(); }
        catch (OperationCanceledException) { if (generationAtStart == generation) Status = loc["Canceled"]; }
        catch (Exception exception) when (exception is IOException or InvalidDataException or InvalidOperationException
            or UnauthorizedAccessException or HttpRequestException or JsonException or ArgumentException or BadImageFormatException)
        { if (generationAtStart == generation) Error = loc.ErrorMessageFor(exception); }
        finally
        {
            Loading.Start(string.Empty);
            IsLoading = false;
        }
    }
}
