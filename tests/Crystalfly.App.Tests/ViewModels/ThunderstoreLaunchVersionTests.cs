using Crystalfly.App.Downloads;
using Crystalfly.App.ViewModels;
using Crystalfly.Core.Models;
using Crystalfly.Core.Runtime;
using Crystalfly.Core.Serialization;
using Crystalfly.Core.Thunderstore;

namespace Crystalfly.App.Tests.ViewModels;

public sealed partial class ThunderstoreViewModelTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Outdated_dependency_repair_rechecks_receipts_and_only_queues_after_confirmation(bool pinned, bool resolved)
    {
        var main = Package("Author", "Main", "1.0.0");
        var library = Package("Author", "Library", "1.0.0");
        string[] requirements = ["Author-Library-2.0.0"];
        main = main with { Versions = [main.Latest! with { Dependencies = requirements }, Version("Author", "Main", "2.0.0")] };
        library = library with { Versions = [library.Latest!, Version("Author", "Library", "2.0.0")] };
        var catalogPath = Path.Combine(root, "catalog.json");
        await AtomicJsonStore.WriteAsync(catalogPath, new ThunderstoreCatalog { Packages =
            [main, library, Package("silksong_modding", "BepInExPack_Silksong", "1.0.3")] });
        var target = new InstanceRecord { Id = "silk", GameId = GameId.Silksong, Name = "Silk", BuildId = "test", RootPath = Path.Combine(root, "game") };
        var rootMod = new ThunderstoreInstalledPackage { FullName = main.FullName, Version = "1.0.0",
            ArchiveSha256 = new string('A', 64), Dependencies = requirements };
        var dependency = new ThunderstoreInstalledPackage { FullName = library.FullName, Version = "1.0.0",
            ArchiveSha256 = new string('B', 64), Pinned = pinned };
        var state = new ThunderstoreInstallState { Packages = [rootMod, dependency] };
        var receipt = Path.Combine(target.RootPath, ThunderstoreInstallService.MetadataDirectory, "installed.json");
        await AtomicJsonStore.WriteAsync(receipt, state);
        var installed = ThunderstoreReceiptProjection.Mods(state, target.RootPath).InstalledReceipts;
        var issues = LaunchPreflightEvaluator.Evaluate(true, true, LoaderState.BepInEx, installed, true, true).Issues;
        Assert.Equal(main.FullName, Assert.Single(LaunchDependencyRepair.AffectedRoots(installed, issues)).Id);
        using var client = new HttpClient(new Handler(() => throw new InvalidOperationException("No network")));
        DownloadQueueGroup? queued = null;
        var vm = new ThunderstoreViewModel(new(), new(client, catalogPath), new(client, Path.Combine(root, "cache")),
            () => target, () => true, group => { queued = group; return Task.CompletedTask; }, () => Task.CompletedTask);
        await vm.RefreshCommand.ExecuteAsync(null);
        if (resolved)
        {
            var corrected = rootMod with { Dependencies = ["Author-Library-1.0.0"] };
            state = state with { Packages = [corrected, dependency] };
            await AtomicJsonStore.WriteAsync(receipt, state);
            await vm.SetInstalledStateAsync(target, state, []);
            Assert.Equal(corrected.Dependencies, vm.Installed.Single(item => item.FullName == main.FullName).Dependencies);
        }
        var before = await File.ReadAllBytesAsync(receipt);
        await vm.PreviewLaunchDependencyRepairAsync(target, issues);
        Assert.Null(queued);
        Assert.Equal(!pinned && !resolved, vm.HasPlan);
        if (pinned) Assert.Contains(library.FullName, vm.Error);
        else Assert.Null(vm.Error);
        if (vm.HasPlan)
        {
            await vm.ConfirmInstallCommand.ExecuteAsync(null);
            Assert.NotNull(queued);
            Assert.Equal(target.Id, queued.TargetInstanceId);
            Assert.Equal("1.0.0", queued.ThunderstorePlan!.Packages.Single(item => item.Package.FullName == main.FullName).Version.VersionNumber);
            Assert.Equal("2.0.0", queued.ThunderstorePlan.Packages.Single(item => item.Package.FullName == library.FullName).Version.VersionNumber);
        }
        Assert.Equal(before, await File.ReadAllBytesAsync(receipt));
    }
}
