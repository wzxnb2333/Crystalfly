using System.Reflection;
using System.Security.Cryptography;
using Crystalfly.App.ViewModels;
using Crystalfly.Core.Catalog;
using Crystalfly.Core.Instances;
using Crystalfly.Core.Models;
using Crystalfly.Core.Speedrun;

namespace Crystalfly.App.Tests.ViewModels;

public sealed class SpeedrunPatchWorkflowTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("Crystalfly-speedrun-ui-").FullName;

    [Fact]
    public async Task Reinstall_uses_the_selected_instances_build_not_the_create_picker()
    {
        var handler = new UnavailablePackage();
        await using var vm = CreateViewModel(handler);
        var item = await CreateEnvironmentAsync("active", "1.5.78.11833");
        vm.SelectedSpeedrunInstance = item;
        await WaitForAsync(() => vm.IsRuntimePatchesConfigurationEditable && vm.RuntimePatchesTextMasher);
        vm.SelectedSpeedrunTemplate = EmbeddedCatalog.Load().SpeedrunTemplates.Single(t => t.BuildId == "1.2.2.1");

        await vm.ReinstallSpeedrunEnvironmentCommand.ExecuteAsync(null);

        var expectedAsset = RuntimePatchesPolicy.GetAssetId(item.Record.BuildId);
        Assert.Equal(EmbeddedCatalog.Load().SpeedrunAssets.Single(a => a.Id == expectedAsset).DownloadUrl,
            handler.RequestUri?.AbsoluteUri);
        Assert.NotNull(vm.ErrorMessage);
    }

    [Fact]
    public async Task Failed_multi_download_restores_the_installed_mode_and_its_switches()
    {
        var handler = new UnavailablePackage();
        await using var vm = CreateViewModel(handler);
        var item = await CreateEnvironmentAsync("active", "1.5.78.11833");
        vm.SelectedSpeedrunInstance = item;
        await WaitForAsync(() => vm.IsRuntimePatchesConfigurationEditable && vm.RuntimePatchesTextMasher);

        vm.IsMultiSaveStatesModeSelected = true;
        await WaitForAsync(() => handler.RequestUri is not null && !vm.IsBusy);

        Assert.NotNull(vm.ErrorMessage);
        Assert.True(vm.IsMiniSaveStatesModeSelected);
        Assert.True(vm.IsTextMasherAvailable);
        Assert.True(vm.RuntimePatchesTextMasher);
        Assert.Equal(SpeedrunSaveStatesMode.Mini, (await InstanceSidecar.LoadAsync(item.RootPath))!.SpeedrunSaveStatesMode);
        Assert.True((await RuntimePatchesConfiguration.ReadAsync(ConfigurationPath(item.Id))).MiniSaveStates);
    }

    [Fact]
    public async Task Switching_selection_during_a_download_keeps_the_original_target_and_mode()
    {
        var handler = new DelayedPackage();
        await using var vm = CreateViewModel(handler);
        var first = await CreateEnvironmentAsync("first", "1.5.78.11833");
        var second = await CreateEnvironmentAsync("second", "1.4.3.2");
        var catalog = EmbeddedCatalog.Load();
        var multi = catalog.SpeedrunAssets.Single(a => a.Id == "multisavestates-1578");
        var hash = Convert.ToHexString(SHA256.HashData(handler.Content));
        var manifest = catalog.SpeedrunFileManifests.Single(f => f.Id == "files-runtime-patches-1578-multi");
        typeof(MainViewModel).GetField("catalog", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(vm, catalog with
        {
            Builds = [],
            SpeedrunAssets = [multi with { DownloadUrl = "https://example.invalid/patch.dll", SizeBytes = handler.Content.Length, Sha256 = hash }],
            SpeedrunFileManifests = [manifest with { Files = [manifest.Files.Single() with { Sha256 = hash }] }]
        });
        vm.SelectedSpeedrunInstance = first;
        await WaitForAsync(() => vm.IsRuntimePatchesConfigurationEditable && vm.RuntimePatchesTextMasher);

        vm.IsMultiSaveStatesModeSelected = true;
        await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            await WaitForAsync(() => vm.Loading.Detail.Contains(multi.Name, StringComparison.Ordinal));
            Assert.Contains("1 / 1", vm.Loading.Detail);
            Assert.Contains(first.Name, vm.Loading.Title);
            vm.SelectedSpeedrunInstance = second;
        }
        finally { handler.Resume.TrySetResult(); }
        await WaitForAsync(() => !vm.IsBusy && vm.IsRuntimePatchesConfigurationEditable);

        Assert.Null(vm.ErrorMessage);
        Assert.Equal(second.Id, vm.SelectedSpeedrunInstance?.Id);
        var installed = await InstanceSidecar.LoadAsync(first.RootPath);
        Assert.Equal(first.Record.SpeedrunTemplateId, installed!.SpeedrunTemplateId);
        Assert.Equal(SpeedrunSaveStatesMode.Multi, installed.SpeedrunSaveStatesMode);
        Assert.Equal(new RuntimePatchesConfiguration(), await RuntimePatchesConfiguration.ReadAsync(ConfigurationPath(first.Id)));
        Assert.True((await RuntimePatchesConfiguration.ReadAsync(ConfigurationPath(second.Id))).TextMasher);
        Assert.Equal(handler.Content, await File.ReadAllBytesAsync(Path.Combine(first.RootPath, manifest.Files.Single().RelativePath)));
        Assert.False(File.Exists(Path.Combine(second.RootPath, manifest.Files.Single().RelativePath)));
    }

    [Theory]
    [InlineData("1.2.2.1", SpeedrunSaveStatesMode.Multi)]
    [InlineData("1.4.3.2", SpeedrunSaveStatesMode.None)]
    public async Task Older_builds_do_not_lose_switches_to_an_inherited_1578_mode(string build, SpeedrunSaveStatesMode mode)
    {
        await using var vm = CreateViewModel(new UnavailablePackage());
        var item = await CreateEnvironmentAsync("older", build, mode);
        vm.SelectedSpeedrunInstance = item;

        Assert.Equal(SpeedrunSaveStatesMode.Mini, vm.RuntimePatchesSaveStatesMode);
        await WaitForAsync(() => vm.IsRuntimePatchesConfigurationEditable);
        Assert.True(vm.IsMiniSaveStatesToggleEnabled);
        Assert.True(vm.RuntimePatchesMiniSaveStates);
        Assert.True(vm.RuntimePatchesTextMasher);
    }

    [Fact]
    public async Task Changing_selection_while_configuration_IO_is_pending_discards_the_old_result()
    {
        await using var vm = CreateViewModel(new UnavailablePackage());
        var first = await CreateEnvironmentAsync("first", "1.5.78.11833", SpeedrunSaveStatesMode.Multi);
        var second = await CreateEnvironmentAsync("second", "1.4.3.2");
        var gate = (SemaphoreSlim)typeof(MainViewModel)
            .GetField("runtimePatchesConfigurationSaveLock", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(vm)!;
        await gate.WaitAsync();
        try
        {
            vm.SelectedSpeedrunInstance = first;
            vm.SelectedSpeedrunInstance = second;
            Assert.False(vm.IsRuntimePatchesConfigurationEditable);
        }
        finally
        {
            gate.Release();
        }

        await WaitForAsync(() => vm.IsRuntimePatchesConfigurationEditable);
        Assert.True(vm.RuntimePatchesTextMasher);
        Assert.True(vm.RuntimePatchesMiniSaveStates);
        Assert.True((await RuntimePatchesConfiguration.ReadAsync(ConfigurationPath(second.Id))).TextMasher);
    }

    private MainViewModel CreateViewModel(HttpMessageHandler handler) =>
        new(Path.Combine(root, "app"), packageHttpClientOverride: new HttpClient(handler),
            sharedLocalLowPathOverride: Path.Combine(root, "shared")) { VersionRoot = root };

    private async Task<InstanceItemViewModel> CreateEnvironmentAsync(
        string id, string build, SpeedrunSaveStatesMode mode = SpeedrunSaveStatesMode.Mini)
    {
        var instance = new InstanceRecord
        {
            Id = id, Name = id, RootPath = Directory.CreateDirectory(Path.Combine(root, id)).FullName,
            BuildId = build, Purpose = InstancePurpose.OfficialSpeedrun, ProvisioningMode = InstanceProvisioningMode.FullCopy,
            SpeedrunTemplateId = RuntimePatchesPolicy.GetTemplateId(build),
            SpeedrunRulesRevision = RuntimePatchesPolicy.RulesRevision, SpeedrunSaveStatesMode = mode
        };
        await File.WriteAllTextAsync(Path.Combine(instance.RootPath, "hollow_knight.exe"), "game");
        var data = Directory.CreateDirectory(Path.Combine(instance.RootPath, "hollow_knight_Data"));
        await File.WriteAllTextAsync(Path.Combine(data.FullName, "globalgamemanagers"), "data");
        await InstanceSidecar.SaveAsync(instance);
        await RuntimePatchesConfiguration.WriteAsync(ConfigurationPath(id),
            new RuntimePatchesConfiguration { MiniSaveStates = true, TextMasher = true });
        return new InstanceItemViewModel(instance, build, "Vanilla", 0);
    }

    private string ConfigurationPath(string id) =>
        Path.Combine(root, ".crystalfly", "instances", id, "local-low", RuntimePatchesConfiguration.FileName);

    private static async Task WaitForAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition()) await Task.Delay(10, timeout.Token);
    }

    private sealed class UnavailablePackage : HttpMessageHandler
    {
        public Uri? RequestUri { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestUri = request.RequestUri;
            throw new HttpRequestException("Test package unavailable");
        }
    }

    private sealed class DelayedPackage : HttpMessageHandler
    {
        public byte[] Content { get; } = "test patch"u8.ToArray();
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            await Resume.Task.WaitAsync(cancellationToken);
            return new HttpResponseMessage { Content = new ByteArrayContent(Content) };
        }
    }

    public void Dispose() => Directory.Delete(root, recursive: true);
}
