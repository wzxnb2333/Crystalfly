using System.IO.Compression;
using System.Text.Json;
using Crystalfly.Core.Models;
using Crystalfly.Core.Runtime;
using Crystalfly.Core.Serialization;
using Crystalfly.Core.Thunderstore;

namespace Crystalfly.Core.Tests.Thunderstore;

public sealed partial class ThunderstoreTests
{
    [Theory]
    [InlineData("1.9.0", true, true, LaunchIssueCode.OutdatedDependency)]
    [InlineData("1.10.0", true, true, null)]
    [InlineData("1.11.0", true, true, null)]
    [InlineData("1.9.0", false, true, null)]
    [InlineData("1.9.0", true, false, LaunchIssueCode.DisabledDependency)]
    [InlineData(null, true, true, LaunchIssueCode.MissingDependency)]
    public void Launch_checks_the_strongest_requirement_per_enabled_mod(
        string? version, bool enabled, bool dependencyEnabled, LaunchIssueCode? expected)
    {
        var main = new ThunderstoreInstalledPackage
        {
            FullName = "Author-Main", Version = "1.0.0", Enabled = enabled,
            Dependencies = ["Author-Lib-1.10.0", "author-Lib-1.0.0", "BepInEx-BepInExPack_Silksong-5.4.2304"]
        };
        var state = new ThunderstoreInstallState
        {
            Packages = version is null ? [main] : [main, new() { FullName = "Author-Lib", Version = version, Enabled = dependencyEnabled }]
        };
        var installed = ThunderstoreReceiptProjection.Mods(state, root).InstalledReceipts;
        var result = LaunchPreflightEvaluator.Evaluate(true, true, LoaderState.BepInEx, installed, true, true);

        Assert.Equal(expected is null, result.DependenciesReady);
        Assert.Equal(expected is null, result.CanLaunchNormally);
        if (expected is null) Assert.Empty(result.Issues);
        else
        {
            var issue = Assert.Single(result.Issues);
            Assert.Equal(expected, issue.Code);
            Assert.Equal(LaunchIssueSeverity.Forceable, issue.Severity);
            Assert.Equal(main.FullName, issue.SubjectModId);
            Assert.Equal("Author-Lib", issue.Arguments[1]);
            if (expected == LaunchIssueCode.OutdatedDependency) Assert.Equal("1.9.0 < 1.10.0", issue.Arguments[2]);
        }
    }

    private async Task<ThunderstoreResolvedPackage> ImportMainAsync(ThunderstorePackageStore store)
    {
        var (mainPath, main) = await ArchiveAsync("Main", ("main.txt", "original"));
        string[] dependencies = ["Author-Shared-1.0.0"];
        using (var zip = ZipFile.Open(mainPath, ZipArchiveMode.Update))
        {
            zip.GetEntry("manifest.json")!.Delete();
            await using var stream = zip.CreateEntry("manifest.json").Open();
            await JsonSerializer.SerializeAsync(stream, new ThunderstoreArchiveManifest
                { Name = "Main", Version = "1.0.0", Dependencies = dependencies });
        }
        var package = Package("Main", "1.0.0", dependencies);
        main = main with { Package = package, Version = package.Versions[0] with { FileSize = new FileInfo(mainPath).Length } };
        await store.ImportLocalAsync(mainPath, main);
        return main;
    }

    [Fact]
    public async Task Dependency_repair_uses_only_missing_archives_and_preserves_unlisted_and_edited_mods()
    {
        var store = Store;
        var (path, library) = await ArchiveAsync("Shared", ("shared.txt", "library"));
        await store.ImportLocalAsync(path, library);
        var main = Package("Main", "1.0.0", "Author-Shared-1.0.0");
        var file = "BepInEx/plugins/Author-Main/main.txt";
        var original = new ThunderstoreInstalledPackage
        {
            FullName = main.FullName, Version = "1.0.0", Dependencies = main.Latest!.Dependencies,
            ArchiveSha256 = new string('A', 64), Files = [new(file, new string('B', 64))]
        };
        var unlisted = new ThunderstoreInstalledPackage
            { FullName = "Author-Delisted", Version = "1.0.0", ArchiveSha256 = new string('C', 64), Pinned = true };
        var loader = new ThunderstoreInstalledPackage
        {
            FullName = SilksongLoaderAdapter.PackageName, Version = SilksongLoaderAdapter.PackageVersion,
            ArchiveSha256 = SilksongLoaderAdapter.Sha256, IsLoader = true, RuntimeVersion = SilksongLoaderAdapter.RuntimeVersion
        };
        var state = new ThunderstoreInstallState { Packages = [original, unlisted, loader] };
        var receipt = Path.Combine(Instance.RootPath, ThunderstoreInstallService.MetadataDirectory, "installed.json");
        await AtomicJsonStore.WriteAsync(receipt, state);
        var userFile = Path.Combine(Instance.RootPath, file);
        Directory.CreateDirectory(Path.GetDirectoryName(userFile)!);
        await File.WriteAllTextAsync(userFile, "my changes");
        var resolver = new ThunderstoreDependencyResolver(Catalog(main, library.Package with { Versions = [library.Version] }));
        var plan = resolver.Resolve(GameId.Silksong, Instance.BuildId, [(original.FullName, original.Version)],
            state.Packages, dependencyRepair: true);
        Assert.Equal(library.Package.FullName, Assert.Single(plan.PackagesToFetch).Package.FullName);
        Assert.DoesNotContain(plan.Packages, p => p.Package.FullName == unlisted.FullName);
        var service = new ThunderstoreInstallService(Instance, store, () => false);
        await service.InstallAsync(plan, offline: true, confirmUnverified: true);
        var updated = await service.ReadStateAsync();
        Assert.True(updated.Packages.Single(item => item.FullName == unlisted.FullName).Pinned);
        Assert.True(updated.Packages.Single(item => item.FullName == library.Package.FullName).Enabled);
        Assert.Equal("my changes", await File.ReadAllTextAsync(userFile));
        Assert.Empty(LaunchPreflightEvaluator.GetDependencyIssues(
            ThunderstoreReceiptProjection.Mods(updated, Instance.RootPath).InstalledReceipts));
    }

    [Fact]
    public async Task Enabling_an_edited_mod_reports_a_state_change_conflict_without_recommending_removal()
    {
        var (path, item) = await ArchiveAsync("Disabled", ("asset.txt", "original"));
        var store = Store;
        await store.ImportLocalAsync(path, item);
        var service = new ThunderstoreInstallService(Instance, store, () => false);
        await service.InstallAsync(new(GameId.Silksong, Instance.BuildId, [item], []), offline: true);
        await service.SetEnabledAsync(item.Package.FullName, false);
        var file = Directory.GetFiles(Instance.RootPath, "asset.txt", SearchOption.AllDirectories).Single();
        await File.WriteAllTextAsync(file, "my changes");
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => service.SetEnabledAsync(item.Package.FullName, true));
        Assert.Contains("mod state", error.Message);
        Assert.DoesNotContain("remov", error.Message);
        var repair = new ThunderstoreInstallPlan(GameId.Silksong, Instance.BuildId,
            [item with { PreviousVersion = item.Version.VersionNumber }], [])
            { RequiredEnabled = [item.Package.FullName], IsDependencyRepair = true };
        var blocked = await Assert.ThrowsAsync<InvalidDataException>(() => service.InstallAsync(repair, offline: true));
        Assert.Contains("Dependency file was modified", blocked.Message);
        Assert.False(Assert.Single((await service.ReadStateAsync()).Packages).Enabled);
        Assert.Equal("my changes", await File.ReadAllTextAsync(file));
    }

    [Fact]
    public async Task Install_preserves_declared_minimum_but_modpacks_require_the_exact_version()
    {
        var store = Store;
        var main = await ImportMainAsync(store);
        var (highPath, high) = await ArchiveVersionAsync("Shared", "2.0.0", ("shared.txt", "high"));
        var (lowPath, low) = await ArchiveAsync("Shared", ("shared.txt", "low"));
        var (oldPath, old) = await ArchiveVersionAsync("Shared", "0.9.0", ("shared.txt", "old"));
        await store.ImportLocalAsync(highPath, high);
        await store.ImportLocalAsync(lowPath, low);
        await store.ImportLocalAsync(oldPath, old);
        var service = new ThunderstoreInstallService(Instance, store, () => false);
        var pack = main with { Package = main.Package with { Categories = ["Modpacks"] } };
        await Assert.ThrowsAsync<InvalidDataException>(() => service.InstallAsync(new(GameId.Silksong,
            Instance.BuildId, [pack, high], []), offline: true));
        Assert.Empty((await service.ReadStateAsync()).Packages);
        await service.InstallAsync(new(GameId.Silksong, Instance.BuildId, [main, high], []), offline: true);
        var state = await service.ReadStateAsync();
        var installed = state.Packages.Single(item => item.FullName == main.Package.FullName);
        Assert.Equal(main.Version.Dependencies, installed.Dependencies);
        await service.InstallAsync(new(GameId.Silksong, Instance.BuildId, [main, low with { PreviousVersion = "2.0.0" }], []), offline: true);
        var corrected = await service.ReadStateAsync();
        Assert.Equal(main.Version.Dependencies, corrected.Packages.Single(item => item.FullName == installed.FullName).Dependencies);
        var receiptPath = Path.Combine(Instance.RootPath, ThunderstoreInstallService.MetadataDirectory, "installed.json");
        var before = await File.ReadAllBytesAsync(receiptPath);
        await Assert.ThrowsAsync<InvalidDataException>(() => service.InstallAsync(new(GameId.Silksong,
            Instance.BuildId, [old with { PreviousVersion = "1.0.0" }], []), offline: true));
        Assert.Equal(before, await File.ReadAllBytesAsync(receiptPath));
        Assert.Equal("low", await File.ReadAllTextAsync(Path.Combine(Instance.RootPath,
            Assert.Single(corrected.Packages.Single(item => item.FullName == low.Package.FullName).Files).Path)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Legacy_selected_version_refresh_requires_the_original_archive_and_preserves_mod_edits(bool differentArchive)
    {
        var store = Store;
        var main = await ImportMainAsync(store);
        var (libraryPath, library) = await ArchiveAsync("Shared", ("shared.txt", "library"));
        await store.ImportLocalAsync(libraryPath, library);
        var service = new ThunderstoreInstallService(Instance, store, () => false);
        var plan = new ThunderstoreInstallPlan(GameId.Silksong, Instance.BuildId, [main, library], []);
        await service.InstallAsync(plan, offline: true);
        var state = await service.ReadStateAsync();
        var installed = state.Packages.Single(item => item.FullName == main.Package.FullName);
        var userFile = Path.Combine(Instance.RootPath, Assert.Single(installed.Files).Path);
        await File.WriteAllTextAsync(userFile, "user edit");
        var receiptPath = Path.Combine(Instance.RootPath, ThunderstoreInstallService.MetadataDirectory, "installed.json");
        await AtomicJsonStore.WriteAsync(receiptPath, state with { Packages = state.Packages.Select(item =>
            item == installed ? item with { Dependencies = ["Author-Shared-2.0.0"],
                ArchiveSha256 = differentArchive ? new string('A', 64) : installed.ArchiveSha256 } : item).ToArray() });
        async Task<bool> DependenciesReadyAsync() => LaunchPreflightEvaluator.Evaluate(true, true, LoaderState.BepInEx,
            ThunderstoreReceiptProjection.Mods(await service.ReadStateAsync(), Instance.RootPath).InstalledReceipts, true, true).DependenciesReady;
        Assert.False(await DependenciesReadyAsync());
        if (differentArchive)
            await Assert.ThrowsAsync<InvalidDataException>(() => service.InstallAsync(plan, offline: true));
        else
            await service.InstallAsync(plan, offline: true);
        Assert.Equal(!differentArchive, await DependenciesReadyAsync());
        Assert.Equal("user edit", await File.ReadAllTextAsync(userFile));
    }
}
