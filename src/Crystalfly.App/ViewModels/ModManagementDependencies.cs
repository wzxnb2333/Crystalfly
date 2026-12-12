using Crystalfly.Core.Catalog;
using Crystalfly.Core.Instances;
using Crystalfly.Core.Loaders;
using Crystalfly.Core.Models;
using Crystalfly.Core.Mods;

namespace Crystalfly.App.ViewModels;

public delegate Task RunModMutation(
    string loadingKey, string loadingDetail, Func<InstanceRecord, Task> operation, InstanceRecord? target = null);

public sealed record ModManagementDependencies(
    Func<GameCatalog> GetCatalog,
    Func<LocalizationViewModel> GetLoc,
    Action<string> ToastRequested,
    CancellationToken LifetimeCancellation,
    RunModMutation RunInstanceMutation,
    Func<InstanceRecord, ModManager> CreateModManager,
    Func<InstanceRecord, LoaderManager> CreateLoaderManager,
    Func<InstanceRecord, ModInstallService> CreateModInstallService,
    Func<ModManifest, bool?, MarketModItemViewModel> ProjectMarketMod,
    Func<string, MarketModItemViewModel?> FindMarketMod,
    Func<ModOwnership, string> OwnershipDisplay,
    Func<ModHealthStatus, string> HealthDisplay,
    Action<string?> SetErrorMessage,
    Func<InstanceRecord?> GetSelectedInstance,
    Func<ModDependencyRepairPlan, Task> EnqueueModDependencyRepair,
    Action<string> ReportStep);
