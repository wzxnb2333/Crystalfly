using System.IO.Compression;
using Crystalfly.App.Downloads;
using Crystalfly.App.ViewModels;
using Crystalfly.Core.Models;
using Crystalfly.Core.Serialization;
using Crystalfly.Core.Thunderstore;

namespace Crystalfly.App.Tests.ViewModels;

public sealed partial class ThunderstoreViewModelTests
{
    [Theory]
    [InlineData("shared")]
    [InlineData("json")]
    [InlineData("zip")]
    public async Task Retargeting_an_import_uses_only_original_requests_and_the_new_instances_state(string route)
    {
        var wanted = Package("Author", "Wanted", "1.0.0");
        var unrelated = Package("Author", "Unrelated", "1.0.0");
        var existing = Package("Author", "Existing", "1.0.0");
        var loader = Package("silksong_modding", "BepInExPack_Silksong", "1.0.3");
        var catalogPath = Path.Combine(root, "retarget.json");
        await AtomicJsonStore.WriteAsync(catalogPath, new ThunderstoreCatalog { Packages = [wanted, unrelated, existing, loader] });
        var first = new InstanceRecord { Id = "first", GameId = GameId.Silksong, Name = "First", BuildId = "build", RootPath = Path.Combine(root, "first") };
        var second = first with { Id = "second", Name = "Second", RootPath = Path.Combine(root, "second") };
        foreach (var target in new[] { first, second })
        {
            var extra = target == first ? unrelated : existing;
            await AtomicJsonStore.WriteAsync(Path.Combine(target.RootPath, ThunderstoreInstallService.MetadataDirectory, "installed.json"),
                new ThunderstoreInstallState { Packages = [
                    new() { FullName = extra.FullName, Version = "1.0.0", Enabled = false, ArchiveSha256 = new string('A', 64) },
                    new() { FullName = loader.FullName, Version = SilksongLoaderAdapter.PackageVersion, IsLoader = true,
                        RuntimeVersion = SilksongLoaderAdapter.RuntimeVersion, ArchiveSha256 = SilksongLoaderAdapter.Sha256 }
                ] });
        }
        using var client = new HttpClient(new Handler(() => throw new InvalidOperationException("No network")));
        DownloadQueueGroup? queued = null;
        var vm = new ThunderstoreViewModel(new(), new(client, catalogPath), new(client, Path.Combine(root, "cache")),
            () => first, () => true, group => { queued = group; return Task.CompletedTask; }, () => Task.CompletedTask,
            getInstallTargets: () => [first, second]);
        await vm.RefreshCommand.ExecuteAsync(null);
        var preset = new ThunderstorePreset("Practice", first.GameId, first.BuildId, [new(wanted.FullName, "1.0.0", false, true)]);
        if (route == "shared") await vm.ImportSharedPresetAsync(first, preset);
        else if (route == "json")
        {
            var path = Path.Combine(root, "preset.json");
            await AtomicJsonStore.WriteAsync(path, preset);
            await vm.ImportPresetAsync(path);
        }
        else
        {
            var path = Path.Combine(root, "wanted.zip");
            using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
            {
                using var writer = new StreamWriter(archive.CreateEntry("manifest.json").Open());
                writer.Write("""{"name":"Wanted","version_number":"1.0.0","dependencies":[]}""");
            }
            await vm.ImportZipAsync(path);
        }

        Assert.True(vm.HasPlan, vm.Error);
        await vm.SelectInstallTargetAsync(second);
        await vm.SelectInstallTargetAsync(first);
        await vm.SelectInstallTargetAsync(second);
        Assert.Null(vm.Error);
        Assert.Null(queued);
        await vm.ConfirmInstallCommand.ExecuteAsync(null);

        Assert.NotNull(queued);
        Assert.Equal(second.Id, queued.TargetInstanceId);
        var plan = Assert.IsType<ThunderstoreInstallPlan>(queued.ThunderstorePlan);
        Assert.DoesNotContain(plan.Packages, item => item.Package.FullName == unrelated.FullName);
        Assert.DoesNotContain(unrelated.FullName, plan.RequiredEnabled);
        Assert.DoesNotContain(existing.FullName, plan.RequiredEnabled);
        var kept = Assert.Single(plan.Packages, item => item.Package.FullName == existing.FullName);
        Assert.Null(kept.DesiredEnabled);
        Assert.Null(kept.DesiredPinned);
        var requested = Assert.Single(plan.Packages, item => item.Package.Name == wanted.Name);
        if (route == "zip") Assert.True(requested.IsLocal);
        else
        {
            Assert.False(requested.DesiredEnabled);
            Assert.True(requested.DesiredPinned);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Shared_preset_waits_for_initial_catalog_load_and_rechecks_target(bool switchTarget)
    {
        var catalogPath = Path.Combine(root, "loading-catalog.json");
        await AtomicJsonStore.WriteAsync(catalogPath, new ThunderstoreCatalog
        {
            Packages = [Package("Author", "Main", "1.0.0"), Package("silksong_modding", "BepInExPack_Silksong", "1.0.3")]
        });
        var handler = new SharedPresetLoadingHandler();
        using var http = new HttpClient(handler);
        var original = new InstanceRecord { Id = "first", GameId = GameId.Silksong, Name = "First", BuildId = "build", RootPath = Path.Combine(root, "first") };
        var selected = original;
        var vm = new ThunderstoreViewModel(new(), new(http, catalogPath), new(http, Path.Combine(root, "cache")),
            () => selected, () => false, _ => throw new InvalidOperationException("Preview must not install"), () => Task.CompletedTask);
        var loading = vm.EnsureLoadedAsync();
        await handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(vm.IsLoading);
        Assert.Contains(vm.Loc["LoadingCatalogOnline"], vm.Loading.Message);
        var import = vm.ImportSharedPresetAsync(original, new("Practice", GameId.Silksong, "build", [new("Author-Main", "1.0.0", false, true)]));
        Assert.False(import.IsCompleted);
        if (switchTarget)
        {
            selected = original with { Id = "second", RootPath = Path.Combine(root, "second") };
            await vm.SetContextAsync();
        }
        handler.Release.SetResult();
        await Task.WhenAll(loading, import);
        Assert.False(vm.IsLoading);
        Assert.Empty(vm.Loading.Message);
        Assert.Equal(!switchTarget, vm.HasPlan);
        Assert.Equal(switchTarget ? vm.Loc["TsTargetChanged"] : null, vm.Error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Shared_preset_previews_saved_version_and_state_before_confirmation(bool previouslyPinned)
    {
        var package = Package("Author", "Main", "2.0.0") with
        {
            Versions = [Version("Author", "Main", "2.0.0"), Version("Author", "Main", "1.0.0")]
        };
        var loader = Package("silksong_modding", "BepInExPack_Silksong", "1.0.3");
        var catalogPath = Path.Combine(root, "shared-catalog.json");
        await AtomicJsonStore.WriteAsync(catalogPath, new ThunderstoreCatalog { Packages = [package, loader] });
        using var http = new HttpClient(new Handler(() => throw new InvalidOperationException("No network")));
        var target = new InstanceRecord { Id = "silk", GameId = GameId.Silksong, Name = "Silk", BuildId = "target-build", RootPath = Path.Combine(root, "game") };
        var statePath = Path.Combine(target.RootPath, ThunderstoreInstallService.MetadataDirectory, "installed.json");
        if (previouslyPinned)
            await AtomicJsonStore.WriteAsync(statePath, new ThunderstoreInstallState { Packages = [
                new() { FullName = package.FullName, Version = "1.0.0", Enabled = true, Pinned = true, ArchiveSha256 = new string('A', 64) }
            ] });
        DownloadQueueGroup? queued = null;
        var vm = new ThunderstoreViewModel(new(), new(http, catalogPath), new(http, Path.Combine(root, "cache")),
            () => target, () => true, group => { queued = group; return Task.CompletedTask; }, () => Task.CompletedTask);
        await vm.RefreshCommand.ExecuteAsync(null);

        await vm.ImportSharedPresetAsync(target, new("Practice", GameId.Silksong, "source-build",
            [new(package.FullName, "1.0.0", false, !previouslyPinned)]));

        Assert.Null(vm.Error);
        Assert.True(vm.HasPlan);
        Assert.Null(queued);
        Assert.Equal(previouslyPinned, File.Exists(statePath));
        var row = Assert.Single(vm.PlanItems, item => item.FullName == package.FullName);
        Assert.Contains(vm.Loc["TsDisabled"], row.VersionChange);
        Assert.Contains(vm.Loc[previouslyPinned ? "TsUnpin" : "TsPinned"], row.VersionChange);
        if (previouslyPinned) Assert.DoesNotContain(vm.Loc["TsPinned"], row.VersionChange);
        Assert.Contains(row.VersionChange, vm.PreviewText);
        await vm.ConfirmInstallCommand.ExecuteAsync(null);
        Assert.NotNull(queued);
        Assert.Equal(target.Id, queued.TargetInstanceId);
        Assert.Equal(target.BuildId, queued.ThunderstorePlan!.BuildId);
        var planned = Assert.Single(queued.ThunderstorePlan.Packages, item => item.Package.FullName == package.FullName);
        Assert.Equal("1.0.0", planned.Version.VersionNumber);
        Assert.False(planned.DesiredEnabled);
        Assert.Equal(!previouslyPinned, planned.DesiredPinned);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Shared_preset_rejects_wrong_game_or_stale_target(bool wrongGame)
    {
        var catalogPath = Path.Combine(root, "shared-catalog.json");
        await AtomicJsonStore.WriteAsync(catalogPath, new ThunderstoreCatalog { Packages = [Package("Author", "Main", "1.0.0")] });
        using var http = new HttpClient(new Handler(() => throw new InvalidOperationException("No network")));
        var original = new InstanceRecord { Id = "first", GameId = GameId.Silksong, Name = "First", BuildId = "build", RootPath = Path.Combine(root, "first") };
        var selected = original with { Id = "second", RootPath = Path.Combine(root, "second") };
        var vm = new ThunderstoreViewModel(new(), new(http, catalogPath), new(http, Path.Combine(root, "cache")),
            () => selected, () => true, _ => throw new InvalidOperationException("Must not install"), () => Task.CompletedTask);
        await vm.RefreshCommand.ExecuteAsync(null);

        await vm.ImportSharedPresetAsync(wrongGame ? selected : original,
            new("Practice", wrongGame ? GameId.HollowKnight : GameId.Silksong, "build", [new("Author-Main", "1.0.0", true, false)]));

        Assert.False(vm.HasPlan);
        Assert.Equal(vm.Loc[wrongGame ? "TsInvalidPreset" : "TsTargetChanged"], vm.Error);
    }

    private sealed class SharedPresetLoadingHandler : HttpMessageHandler
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            return new(System.Net.HttpStatusCode.NotFound);
        }
    }
}
