using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Crystalfly.Core.Catalog;
using Crystalfly.Core.Models;
using Crystalfly.Core.Mods;

namespace Crystalfly.App.ViewModels;

public partial class ModManagementViewModel : ViewModelBase
{
    private readonly ModManagementDependencies dependencies;
    private string? installedModSelectionAnchorId;
    private string? currentInstanceRoot;

    public ModManagementViewModel(ModManagementDependencies dependencies)
    {
        ArgumentNullException.ThrowIfNull(dependencies);
        this.dependencies = dependencies;
        RebuildStatusOptions();
    }

    private GameCatalog Catalog => dependencies.GetCatalog();

    private LocalizationViewModel Loc => dependencies.GetLoc();

    public event Action? InstalledModsRefreshed;

    public event Action? GraphVisibilityChanged;

    public ObservableCollection<ModManifest> AvailableMods { get; } = new BatchObservableCollection<ModManifest>();

    public ObservableCollection<ModManifest> VisibleAvailableMods { get; } = new BatchObservableCollection<ModManifest>();

    public ObservableCollection<InstalledModItemViewModel> InstalledMods { get; } = new BatchObservableCollection<InstalledModItemViewModel>();

    public ObservableCollection<InstalledModItemViewModel> VisibleInstalledMods { get; } = new BatchObservableCollection<InstalledModItemViewModel>();

    public ObservableCollection<SettingOption<ModStatusFilter>> ModStatusOptions { get; } = [];

    public bool HasSelectedMods => InstalledMods.Any(mod => mod.IsSelected);

    public int SelectedModCount => InstalledMods.Count(mod => mod.IsSelected);

    public bool HasUpdatesAvailable => InstalledMods.Any(mod => mod.HasUpdate);

    public IReadOnlyList<ModConflictPair> Conflicts { get; private set; } = [];

    public bool IsInstalledModListVisible => !IsInstalledModGraphVisible;

    public bool IsInstalledModBulkBarVisible => HasSelectedMods;

    [ObservableProperty]
    public partial string ModSearchText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string LocalModPath { get; set; } = string.Empty;

    [ObservableProperty]
    public partial ModStatusFilter SelectedModStatus { get; set; } = ModStatusFilter.All;

    [ObservableProperty]
    public partial SettingOption<ModStatusFilter>? SelectedModStatusOption { get; set; }

    [ObservableProperty]
    public partial ModManifest? SelectedAvailableMod { get; set; }

    [ObservableProperty]
    public partial InstalledModItemViewModel? SelectedInstalledMod { get; set; }

    [ObservableProperty]
    public partial bool IsInstalledModGraphVisible { get; set; }

    partial void OnModSearchTextChanged(string value) => ApplyModFilters();

    partial void OnSelectedModStatusChanged(ModStatusFilter value) => ApplyModFilters();

    partial void OnSelectedModStatusOptionChanged(SettingOption<ModStatusFilter>? value)
    {
        if (value is not null)
        {
            SelectedModStatus = value.Value;
        }
    }

    partial void OnIsInstalledModGraphVisibleChanged(bool value)
    {
        OnPropertyChanged(nameof(IsInstalledModListVisible));
        OnPropertyChanged(nameof(IsInstalledModBulkBarVisible));
        if (value)
        {
            GraphVisibilityChanged?.Invoke();
        }
    }

    public void RebuildStatusOptions()
    {
        ModStatusOptions.Clear();
        ModStatusOptions.Add(new(ModStatusFilter.All, Loc["FilterAll"]));
        ModStatusOptions.Add(new(ModStatusFilter.Enabled, Loc["Enabled"]));
        ModStatusOptions.Add(new(ModStatusFilter.Disabled, Loc["Disabled"]));
        ModStatusOptions.Add(new(ModStatusFilter.Local, Loc["Local"]));
        ModStatusOptions.Add(new(ModStatusFilter.Updates, Loc["Updates"]));
        ModStatusOptions.Add(new(ModStatusFilter.External, Loc["External"]));
        ModStatusOptions.Add(new(ModStatusFilter.Pinned, Loc["Pinned"]));
        ModStatusOptions.Add(new(ModStatusFilter.NeedsAttention, Loc["NeedsAttentionFilter"]));
        SelectedModStatusOption = ModStatusOptions.First(option => option.Value == SelectedModStatus);
    }

    // Rebuilds every Loc-derived value of this view model after the application
    // language switches: filter option labels, installed Mod items (ownership and
    // health display names).
    internal void RefreshLocalization()
    {
        RebuildStatusOptions();
        RebuildCatalogProjection();
    }

    public void ReplaceAvailableMods(InstanceRecord record)
    {
        AvailableMods.ReplaceAll(ModCatalogCompatibility.ProjectForBuild(Catalog.Mods, record.BuildId)
            .Where(mod => mod.SupportedBuildIds.Contains(record.BuildId, StringComparer.OrdinalIgnoreCase)));
        ApplyModFilters();
    }

    public void ClearAvailableMods() => AvailableMods.Clear();

    public void ClearInstalledMods()
    {
        InstalledMods.Clear();
        VisibleInstalledMods.Clear();
        currentInstanceRoot = null;
        NotifySelectionChanged();
    }

    public void LoadInstalledMods(
        IReadOnlyList<ModDiscoveryEntry> mods,
        IReadOnlyList<InstalledModReceipt> installed,
        IReadOnlyList<ModHealthReport> healthReports,
        InstanceRecord record,
        IReadOnlyDictionary<string, string>? precomputedInstallDates = null)
    {
        currentInstanceRoot = record.RootPath;
        var receiptsById = new Dictionary<string, InstalledModReceipt>(installed.Count, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < installed.Count; i++)
        {
            receiptsById.TryAdd(installed[i].Id, installed[i]);
        }
        var reportsById = new Dictionary<string, ModHealthReport>(healthReports.Count, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < healthReports.Count; i++)
        {
            reportsById.TryAdd(healthReports[i].ModId, healthReports[i]);
        }
        var projectedCatalog = ModCatalogCompatibility.ProjectForBuild(Catalog.Mods, record.BuildId);
        var catalogById = new Dictionary<string, ModManifest>(projectedCatalog.Count, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < projectedCatalog.Count; i++)
        {
            catalogById.TryAdd(projectedCatalog[i].Id, projectedCatalog[i]);
        }

        var nextInstalled = new List<InstalledModItemViewModel>(mods.Count);
        foreach (var mod in mods)
        {
            receiptsById.TryGetValue(mod.Id, out var receipt);
            var healthReport = reportsById[mod.Id];
            catalogById.TryGetValue(mod.Id, out var catalogManifest);
            string? installDate = null;
            precomputedInstallDates?.TryGetValue(mod.Id, out installDate);
            nextInstalled.Add(new InstalledModItemViewModel(
                mod,
                receipt,
                healthReport,
                catalogManifest,
                NotifySelectionChanged,
                catalogManifest is null ? null : dependencies.ProjectMarketMod(catalogManifest, null),
                dependencies.OwnershipDisplay(mod.Ownership),
                dependencies.HealthDisplay(healthReport.Status),
                currentInstanceRoot,
                installDate));
        }
        InstalledMods.ReplaceAll(nextInstalled);
        NotifySelectionChanged();
        ApplyModFilters();
        RefreshConflicts();
        InstalledModsRefreshed?.Invoke();
    }

    public void RebuildCatalogProjection()
    {
        if (InstalledMods.Count == 0)
        {
            return;
        }

        var selectedIds = InstalledMods
            .Where(mod => mod.IsSelected)
            .Select(mod => mod.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var focusedId = SelectedInstalledMod?.Id;
        var items = InstalledMods.ToArray();
        var selectedInstance = dependencies.GetSelectedInstance();
        var compatibleMods = selectedInstance is null
            ? Catalog.Mods
            : ModCatalogCompatibility.ProjectForBuild(Catalog.Mods, selectedInstance.BuildId);
        var catalogById = new Dictionary<string, ModManifest>(compatibleMods.Count, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < compatibleMods.Count; i++)
        {
            catalogById.TryAdd(compatibleMods[i].Id, compatibleMods[i]);
        }
        var rebuilt = new List<InstalledModItemViewModel>(items.Length);
        foreach (var item in items)
        {
            var receipt = item.Receipt;
            catalogById.TryGetValue(item.Id, out var manifest);
            rebuilt.Add(new InstalledModItemViewModel(
                item.Discovery,
                receipt,
                item.HealthReport,
                manifest,
                NotifySelectionChanged,
                manifest is null ? null : dependencies.ProjectMarketMod(manifest, null),
                dependencies.OwnershipDisplay(item.Ownership),
                dependencies.HealthDisplay(item.HealthStatus),
                currentInstanceRoot,
                item.InstallDateText)
            {
                IsSelected = selectedIds.Contains(item.Id)
            });
        }
        InstalledMods.ReplaceAll(rebuilt);
        SelectedInstalledMod = focusedId is null
            ? null
            : InstalledMods.FirstOrDefault(mod =>
                string.Equals(mod.Id, focusedId, StringComparison.OrdinalIgnoreCase));
        ApplyModFilters();
        NotifySelectionChanged();
        RefreshConflicts();
        InstalledModsRefreshed?.Invoke();
    }

    [RelayCommand]
    private void CheckForUpdates() => OnPropertyChanged(nameof(HasUpdatesAvailable));

    internal void RefreshConflicts()
    {
        Conflicts = ModConflictDetector.Detect(InstalledMods
            .Select(mod => new ModConflictInput(mod.Id, mod.Name, mod.HealthReport.ModifiedFiles))
            .ToArray());
        OnPropertyChanged(nameof(Conflicts));
        var conflictsByMod = Conflicts
            .SelectMany(pair => new[]
            {
                (ModId: pair.ModA, Other: pair.ModB),
                (ModId: pair.ModB, Other: pair.ModA)
            })
            .GroupBy(entry => entry.ModId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                group => group.Key,
                group => string.Join(", ", group
                    .Select(entry => InstalledMods.FirstOrDefault(mod =>
                        string.Equals(mod.Id, entry.Other, StringComparison.OrdinalIgnoreCase))?.Name ?? entry.Other)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)),
                StringComparer.OrdinalIgnoreCase);
        foreach (var mod in InstalledMods)
        {
            mod.SetConflict(conflictsByMod.TryGetValue(mod.Id, out var text) ? text : null);
        }
    }

    [RelayCommand]
    private void ShowInstalledModList() => IsInstalledModGraphVisible = false;

    [RelayCommand]
    private void ShowInstalledModGraph()
    {
        IsInstalledModGraphVisible = true;
    }

    [RelayCommand]
    private async Task InstallSelectedModAsync()
    {
        if (dependencies.GetSelectedInstance() is null || SelectedAvailableMod is null)
        {
            dependencies.SetErrorMessage(Loc["SelectMod"]);
            return;
        }

        await dependencies.RunInstanceMutation("LoadingModInstall", SelectedAvailableMod.Name, async record =>
        {
            var loader = await dependencies.CreateLoaderManager(record).GetReceiptAsync()
                ?? throw new InvalidOperationException(Loc["LoaderRequired"]);
            var compatibleMods = ModCatalogCompatibility.ProjectForBuild(Catalog.Mods, record.BuildId);
            var order = ModDependencyResolver.ResolveInstallOrder(compatibleMods, [SelectedAvailableMod.Id]);
            foreach (var mod in order)
            {
                if (!string.Equals(mod.LoaderId, loader.PackageId, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"{Loc["WrongLoader"]}: {mod.Name}");
                }
            }
            await dependencies.CreateModManager(record).InstallWithDependenciesFromUrisAsync(
                compatibleMods,
                [SelectedAvailableMod.Id]);
        });
    }

    [RelayCommand]
    private async Task ToggleSelectedModAsync()
    {
        if (dependencies.GetSelectedInstance() is null || SelectedInstalledMod is null)
        {
            dependencies.SetErrorMessage(Loc["SelectMod"]);
            return;
        }
        var modId = SelectedInstalledMod.Id;
        var enabled = !SelectedInstalledMod.Enabled;
        await SetInstalledModsEnabledAsync([modId], enabled);
    }

    [RelayCommand]
    private async Task UpdateSelectedModAsync()
    {
        if (SelectedInstalledMod?.CatalogManifest is not ModManifest manifest
            || !SelectedInstalledMod.HasUpdate)
        {
            dependencies.SetErrorMessage(Loc["NoUpdateAvailable"]);
            return;
        }
        await dependencies.RunInstanceMutation("LoadingModChanges", manifest.Name, record =>
            dependencies.CreateModInstallService(record).UpdateAsync(manifest.Id));
    }

    [RelayCommand]
    private async Task UninstallSelectedModAsync()
    {
        if (dependencies.GetSelectedInstance() is null || SelectedInstalledMod is null)
        {
            dependencies.SetErrorMessage(Loc["SelectMod"]);
            return;
        }
        if (!SelectedInstalledMod.CanUninstall)
        {
            dependencies.SetErrorMessage(SelectedInstalledMod.IsPinned
                ? Loc["UnpinBeforeUninstall"]
                : Loc["ExternalModReadOnly"]);
            return;
        }
        await UninstallModAsync(null, SelectedInstalledMod.Id);
    }

    internal Task UninstallModAsync(InstanceRecord? target, string modId) =>
        dependencies.RunInstanceMutation("LoadingModRemove", modId, record =>
            dependencies.CreateModManager(record).UninstallIgnoringDependentsAsync(modId, dependencies.LifetimeCancellation), target);

    [RelayCommand]
    private async Task TakeOverSelectedModAsync()
    {
        if (SelectedInstalledMod is not { CanTakeOver: true } selected)
        {
            return;
        }
        await TakeOverModAsync(null, selected.Id, selected.Discovery);
    }

    internal Task TakeOverModAsync(InstanceRecord? target, string modId, ModDiscoveryEntry discovery) =>
        dependencies.RunInstanceMutation("LoadingModTakeover", discovery.Name, record =>
            dependencies.CreateModManager(record).TakeOverAsync(modId, discovery, dependencies.LifetimeCancellation), target);

    [RelayCommand]
    private async Task ToggleSelectedModPinnedAsync()
    {
        if (SelectedInstalledMod is not { CanPin: true, Receipt: { } receipt })
        {
            return;
        }
        await dependencies.RunInstanceMutation(receipt.Pinned ? "LoadingModUnpin" : "LoadingModPin", receipt.Name, record =>
            dependencies.CreateModManager(record).SetPinnedAsync(receipt.Id, !receipt.Pinned));
    }

    [RelayCommand]
    private async Task RepairSelectedModAsync()
    {
        if (SelectedInstalledMod is not { CanRepair: true, CatalogManifest: { } manifest } selected)
        {
            return;
        }
        await dependencies.RunInstanceMutation("LoadingModRepair", manifest.Name, async record =>
        {
            var manager = dependencies.CreateModManager(record);
            var plan = await manager.GetRepairPlanAsync(
                selected.Id,
                ModCatalogCompatibility.ProjectForBuild(Catalog.Mods, record.BuildId));
            switch (plan.Action)
            {
                case ModRepairAction.Repair when plan.Manifest is not null:
                    await manager.RepairFromUriAsync(plan.Manifest);
                    break;
                case ModRepairAction.Update when plan.Manifest is not null:
                    await dependencies.CreateModInstallService(record).UpdateAsync(plan.Manifest.Id);
                    break;
                default:
                    throw new InvalidOperationException(plan.Reason);
            }
        });
    }

    [RelayCommand]
    private async Task AcceptSelectedLocalModFilesAsync()
    {
        if (SelectedInstalledMod is not { CanAcceptCurrent: true } selected)
        {
            return;
        }
        await AcceptLocalModFilesAsync(null, selected.Id);
    }

    internal Task AcceptLocalModFilesAsync(InstanceRecord? target, string modId) =>
        dependencies.RunInstanceMutation("LoadingModAccept", modId, record =>
            dependencies.CreateModManager(record).AcceptCurrentLocalFilesAsync(modId, cancellationToken: dependencies.LifetimeCancellation), target);

    [RelayCommand]
    private Task ReimportSelectedLocalModAsync()
    {
        var submittedPath = LocalModPath;
        if (SelectedInstalledMod is not { CanReimport: true } selected || !File.Exists(submittedPath))
        {
            dependencies.SetErrorMessage(Loc["LocalModPathRequired"]);
            return Task.CompletedTask;
        }
        return ReimportLocalModAsync(null, selected.Id, submittedPath);
    }

    internal Task ReimportLocalModAsync(InstanceRecord? target, string modId, string submittedPath)
    {
        if (!File.Exists(submittedPath))
        {
            dependencies.SetErrorMessage(Loc["LocalModPathRequired"]);
            return Task.CompletedTask;
        }
        return dependencies.RunInstanceMutation("LoadingModImport", Path.GetFileName(submittedPath), record =>
        {
            var manager = dependencies.CreateModManager(record);
            return string.Equals(Path.GetExtension(submittedPath), ".dll", StringComparison.OrdinalIgnoreCase)
                ? manager.ReimportLocalDllAsync(modId, submittedPath, dependencies.LifetimeCancellation)
                : manager.ReimportLocalZipAsync(modId, submittedPath, dependencies.LifetimeCancellation);
        }, target);
    }

    [RelayCommand]
    private async Task EnableSelectedModsAsync()
    {
        var selected = GetSelectedModReceipts();
        if (selected.Count == 0)
        {
            return;
        }
        await SetInstalledModsEnabledAsync(selected.Select(mod => mod.Id), enabled: true);
    }

    [RelayCommand]
    private async Task DisableSelectedModsAsync()
    {
        var selected = GetSelectedModReceipts();
        if (selected.Count == 0)
        {
            return;
        }
        await SetInstalledModsEnabledAsync(selected.Select(mod => mod.Id), enabled: false);
    }

    private Task SetInstalledModsEnabledAsync(IEnumerable<string> requestedIds, bool enabled)
    {
        var selectedIds = requestedIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var installed = GetManagedModReceipts();
        var selected = installed
            .Where(mod => selectedIds.Contains(mod.Id))
            .ToArray();
        if (selected.Length == 0)
        {
            return Task.CompletedTask;
        }

        if (enabled)
        {
            var disabledDependencies = selected
                .SelectMany(mod => mod.Dependencies)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(id => installed.FirstOrDefault(mod => string.Equals(mod.Id, id, StringComparison.OrdinalIgnoreCase)))
                .Where(mod => mod is not null && !mod.Enabled && !selectedIds.Contains(mod.Id))
                .Select(mod => mod!.Name)
                .ToArray();
            if (disabledDependencies.Length > 0)
            {
                dependencies.SetErrorMessage(
                    $"{Loc["DependencyProblem"]}: {string.Join(", ", disabledDependencies)}");
                return Task.CompletedTask;
            }
        }

        var order = InstalledModDependencyGraph.OrderDependentsFirst(installed, selectedIds);
        if (enabled)
        {
            order = order.Reverse().ToArray();
        }
        var changes = order.Where(mod => mod.Enabled != enabled).ToArray();
        return dependencies.RunInstanceMutation(enabled ? "LoadingModEnable" : "LoadingModDisable", ModCount(changes.Length), async record =>
        {
            var manager = dependencies.CreateModManager(record);
            for (var i = 0; i < changes.Length; i++)
            {
                var mod = changes[i];
                dependencies.ReportStep($"{i + 1} / {changes.Length} · {mod.Name}");
                if (enabled)
                {
                    await manager.SetEnabledAsync(mod.Id, enabled: true);
                }
                else
                {
                    await manager.DisableIgnoringDependentsAsync(mod.Id);
                }
            }
        });
    }

    [RelayCommand]
    private async Task UpdateSelectedModsAsync()
    {
        var updates = InstalledMods.Where(mod => mod.IsSelected && mod.HasUpdate).ToArray();
        if (updates.Length == 0)
        {
            dependencies.SetErrorMessage(Loc["NoUpdateAvailable"]);
            return;
        }
        await dependencies.RunInstanceMutation("LoadingModChanges", ModCount(updates.Length), async record =>
        {
            for (var i = 0; i < updates.Length; i++)
            {
                var mod = updates[i];
                dependencies.ReportStep($"{i + 1} / {updates.Length} · {mod.Name}");
                await dependencies.CreateModInstallService(record).UpdateAsync(mod.CatalogManifest!.Id);
            }
        });
    }

    [RelayCommand]
    private async Task UninstallSelectedModsAsync()
    {
        var selected = GetSelectedModReceipts();
        if (selected.Count == 0)
        {
            return;
        }
        var selectedIds = selected.Select(mod => mod.Id).ToArray();
        await UninstallModsAsync(null, selectedIds);
    }

    internal Task UninstallModsAsync(InstanceRecord? target, IReadOnlyList<string> selectedIds) =>
        dependencies.RunInstanceMutation("LoadingModRemove", ModCount(selectedIds.Count), record =>
            dependencies.CreateModManager(record).UninstallBatchAsync(selectedIds, dependencies.LifetimeCancellation), target);

    public ModRemovalImpactPlan CreateModRemovalPlan(bool bulk)
    {
        var selectedIds = bulk
            ? InstalledMods.Where(mod => mod.IsSelected).Select(mod => mod.Id).ToArray()
            : SelectedInstalledMod is null ? [] : [SelectedInstalledMod.Id];
        if (selectedIds.Length == 0)
        {
            throw new InvalidOperationException(Loc["SelectMod"]);
        }
        return InstalledModDependencyGraph.CreateRemovalPlan(
            GetManagedModReceipts(),
            selectedIds);
    }

    public ModDependencyRepairPlan CreateModDependencyRepairPlan()
    {
        var selectedInstance = dependencies.GetSelectedInstance()
            ?? throw new InvalidOperationException(Loc["NoInstance"]);
        var installed = GetManagedModReceipts();
        var loaderIds = installed
            .Where(mod => mod.Enabled)
            .Select(mod => mod.LoaderId)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (loaderIds.Length != 1)
        {
            throw new InvalidOperationException(Loc["WrongLoader"]);
        }
        return ModDependencyRepairPlanner.CreatePlan(
            installed,
            ModCatalogCompatibility.ProjectForBuild(Catalog.Mods, selectedInstance.BuildId),
            selectedInstance.BuildId,
            loaderIds[0]);
    }

    [RelayCommand]
    private async Task RepairModDependenciesAsync()
    {
        var plan = CreateModDependencyRepairPlan();
        if (plan.Items.All(item => item.Action == ModDependencyRepairAction.Unresolved))
        {
            dependencies.SetErrorMessage(Loc["CannotRepair"]);
            return;
        }
        await dependencies.EnqueueModDependencyRepair(plan);
    }

    public IReadOnlyList<string> GetSelectedModExternalDependentNames(bool bulk)
    {
        var selectedIds = bulk
            ? InstalledMods.Where(mod => mod.IsSelected).Select(mod => mod.Id).ToArray()
            : SelectedInstalledMod is null ? [] : [SelectedInstalledMod.Id];
        return InstalledModDependencyGraph.FindExternalDependents(
                GetManagedModReceipts(),
                selectedIds)
            .Select(mod => mod.Name)
            .ToArray();
    }

    public string GetSelectedModNames(bool bulk) => string.Join(
        Environment.NewLine,
        bulk
            ? InstalledMods.Where(mod => mod.IsSelected).Select(mod => mod.Name)
            : SelectedInstalledMod is null ? [] : [SelectedInstalledMod.Name]);

    private IReadOnlyList<InstalledModReceipt> GetSelectedModReceipts() => InstalledMods
        .Where(mod => mod.IsSelected && mod.Receipt is not null)
        .Select(mod => mod.Receipt)
        .OfType<InstalledModReceipt>()
        .ToArray();

    private IReadOnlyList<InstalledModReceipt> GetManagedModReceipts() => InstalledMods
        .Select(mod => mod.Receipt)
        .OfType<InstalledModReceipt>()
        .ToArray();

    [RelayCommand]
    private Task ImportLocalModAsync() => ImportLocalModAsync(null, LocalModPath);

    internal async Task ImportLocalModAsync(InstanceRecord? target, string submittedPath)
    {
        if ((target ?? dependencies.GetSelectedInstance()) is null || !File.Exists(submittedPath))
        {
            dependencies.SetErrorMessage(Loc["LocalModPathRequired"]);
            return;
        }
        await dependencies.RunInstanceMutation("LoadingModImport", Path.GetFileName(submittedPath), async record =>
        {
            var loader = await dependencies.CreateLoaderManager(record).GetReceiptAsync(dependencies.LifetimeCancellation)
                ?? throw new InvalidOperationException(Loc["LoaderRequired"]);
            var fileName = Path.GetFileNameWithoutExtension(submittedPath);
            var id = $"local-{fileName}";
            var manager = dependencies.CreateModManager(record);
            if (string.Equals(Path.GetExtension(submittedPath), ".dll", StringComparison.OrdinalIgnoreCase))
            {
                await manager.ImportLocalDllAsync(id, fileName, loader.PackageId, submittedPath, dependencies.LifetimeCancellation);
            }
            else if (string.Equals(Path.GetExtension(submittedPath), ".zip", StringComparison.OrdinalIgnoreCase))
            {
                await manager.ImportLocalZipAsync(id, fileName, loader.PackageId, submittedPath, dependencies.LifetimeCancellation);
            }
            else
            {
                throw new InvalidDataException(Loc["LocalModType"]);
            }
            if (target is null && string.Equals(LocalModPath, submittedPath, StringComparison.Ordinal))
            {
                LocalModPath = string.Empty;
            }
        }, target);
    }

    private string ModCount(int count) => string.Format(Loc.Culture, Loc["SelectedModCount"], count);

    private void ApplyModFilters()
    {
        VisibleAvailableMods.ReplaceAll(AvailableMods.Where(mod =>
            string.IsNullOrWhiteSpace(ModSearchText)
            || mod.Name.Contains(ModSearchText, StringComparison.OrdinalIgnoreCase)
            || mod.Id.Contains(ModSearchText, StringComparison.OrdinalIgnoreCase)
            || mod.Version.Contains(ModSearchText, StringComparison.OrdinalIgnoreCase)));

        VisibleInstalledMods.ReplaceAll(InstalledMods.Where(mod => mod.Matches(ModSearchText, SelectedModStatus)));
    }

    internal void SetGraphSelection(IReadOnlyList<string> ids)
    {
        var selected = ids.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var mod in InstalledMods) mod.IsSelected = selected.Contains(mod.Id);
        if (ids.Count == 0) SelectedInstalledMod = null;
    }

    internal void SelectModFromGraph(string id) => SelectedInstalledMod = InstalledMods.FirstOrDefault(mod =>
        string.Equals(mod.Id, id, StringComparison.OrdinalIgnoreCase));

    internal async Task ToggleInstalledModFromGraphAsync(string modId)
    {
        var mod = InstalledMods.FirstOrDefault(candidate =>
            string.Equals(candidate.Id, modId, StringComparison.OrdinalIgnoreCase));
        if (mod is null || !mod.CanToggle)
        {
            return;
        }

        SelectedInstalledMod = mod;
        await SetInstalledModsEnabledAsync([mod.Id], enabled: !mod.IsEnabled);
    }

    public void SelectInstalledMod(
        InstalledModItemViewModel item,
        bool control,
        bool shift)
    {
        ArgumentNullException.ThrowIfNull(item);
        SelectedInstalledMod = item;

        if (shift && installedModSelectionAnchorId is not null)
        {
            var anchorIndex = VisibleInstalledMods
                .Select((candidate, index) => (candidate, index))
                .FirstOrDefault(pair => string.Equals(
                    pair.candidate.Id,
                    installedModSelectionAnchorId,
                    StringComparison.OrdinalIgnoreCase)).index;
            var itemIndex = VisibleInstalledMods.IndexOf(item);
            var hasVisibleAnchor = anchorIndex >= 0
                && anchorIndex < VisibleInstalledMods.Count
                && string.Equals(
                    VisibleInstalledMods[anchorIndex].Id,
                    installedModSelectionAnchorId,
                    StringComparison.OrdinalIgnoreCase);
            if (hasVisibleAnchor && itemIndex >= 0)
            {
                var first = Math.Min(anchorIndex, itemIndex);
                var last = Math.Max(anchorIndex, itemIndex);
                var range = VisibleInstalledMods.Skip(first).Take(last - first + 1).ToHashSet();
                foreach (var mod in InstalledMods)
                {
                    var shouldSelect = range.Contains(mod);
                    if (control)
                    {
                        if (shouldSelect && !mod.IsSelected)
                        {
                            mod.IsSelected = true;
                        }
                    }
                    else if (mod.IsSelected != shouldSelect)
                    {
                        mod.IsSelected = shouldSelect;
                    }
                }
                return;
            }
        }

        if (control)
        {
            item.IsSelected = !item.IsSelected;
        }
        else
        {
            foreach (var mod in InstalledMods)
            {
                if (!ReferenceEquals(mod, item) && mod.IsSelected)
                {
                    mod.IsSelected = false;
                }
            }
            if (!item.IsSelected)
            {
                item.IsSelected = true;
            }
        }
        installedModSelectionAnchorId = item.Id;
    }

    [RelayCommand]
    private void SelectAllInstalledMods()
    {
        SetInstalledModSelection(InstalledMods, selected: true);
        installedModSelectionAnchorId = InstalledMods.FirstOrDefault()?.Id;
    }

    [RelayCommand]
    private void ClearInstalledModSelection()
    {
        SetInstalledModSelection(InstalledMods, selected: false);
        SelectedInstalledMod = null;
        installedModSelectionAnchorId = null;
    }

    private static void SetInstalledModSelection(
        IEnumerable<InstalledModItemViewModel> mods,
        bool selected)
    {
        foreach (var mod in mods)
        {
            mod.IsSelected = selected;
        }
    }

    private void NotifySelectionChanged()
    {
        OnPropertyChanged(nameof(HasSelectedMods));
        OnPropertyChanged(nameof(SelectedModCount));
        OnPropertyChanged(nameof(IsInstalledModBulkBarVisible));
    }
}
