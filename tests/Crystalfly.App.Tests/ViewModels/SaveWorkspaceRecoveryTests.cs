using System.Reflection;
using Crystalfly.App.ViewModels;
using Crystalfly.Core.Instances;
using Crystalfly.Core.Models;
using Crystalfly.Core.Saves;
using Crystalfly.Core.Snapshots;

namespace Crystalfly.App.Tests.ViewModels;

public sealed class SaveWorkspaceRecoveryTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("Crystalfly.SaveWorkspace.").FullName;
    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;
    private const string Original = """{"playerData":{"geo":100,"nailDamage":5,"version":"1.5.78.11833"}}""";
    private const string Version = "1.5.78.11833";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Launch_commands_do_not_discard_a_dirty_save_editor(bool force)
    {
        var (library, record, _) = await CreateLibraryAsync();
        var launched = false;
        await using var model = new MainViewModel(Path.Combine(root, "app"),
            launchOverride: () => { launched = true; return Task.CompletedTask; },
            sharedLocalLowPathOverride: Path.Combine(root, "shared")) { VersionRoot = library };
        model.SelectedInstance = new(record, Version, "Vanilla", 0);
        await DetailsAsync(model);
        await model.EditSaveCommand.ExecuteAsync(null);
        var editor = Assert.IsType<SaveEditorViewModel>(model.SaveEditor);
        editor.Entries.Single(e => e.Path == "playerData.geo").Value = "110";

        await (force ? model.ForceLaunchGameCommand : model.LaunchGameCommand).ExecuteAsync(null);

        Assert.False(launched);
        Assert.Equal(model.Loc["SaveBeforeGameSwitch"], model.ErrorMessage);
        Assert.Same(editor, model.SaveEditor);
        Assert.True(editor.IsDirty);
    }

    [Fact]
    public async Task Unreadable_snapshot_metadata_never_hides_other_snapshots_or_blocks_launch()
    {
        var (library, record, service) = await CreateLibraryAsync();
        var good = await service.CreateAsync(record.Id, "Good");
        var other = await service.CreateAsync(record.Id, "Other");
        var directory = Path.GetDirectoryName(other.SnapshotPath)!;
        var metadata = Path.Combine(directory, "snapshot.json");
        File.Move(metadata, metadata + ".offline");
        await using var model = CreateModel(library);
        model.SelectedInstance = new(record, Version, "Vanilla", 0);
        await DetailsAsync(model);

        Assert.True(model.CanAttemptLaunch, model.ErrorMessage);
        Assert.True(model.LaunchPreflight.SaveIsolationReady);
        Assert.Equal(good, Assert.Single(model.Snapshots));
        Assert.Equal(directory, model.UnavailableSnapshotPaths);
        Assert.Null(model.ErrorMessage);

        File.Move(metadata + ".offline", metadata);
        model.SelectedInstance = null;
        model.SelectedInstance = new(record, Version, "Vanilla", 0);
        await DetailsAsync(model);
        Assert.Null(model.UnavailableSnapshotPaths);
        Assert.Equal(2, model.Snapshots.Count);
        Assert.True(model.CanAttemptLaunch);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Catalog_recognition_preserves_the_dirty_slot_and_snapshot_source(bool useSnapshot)
    {
        var (library, record, service) = await CreateLibraryAsync();
        await InstanceSidecar.SaveAsync(record with { BuildId = "unknown" });
        var snapshot = await service.CreateAsync(record.Id, "Before boss");
        var fingerprint = await BuildFingerprintService.CalculateAsync(record.RootPath);
        var catalog = new GameCatalog
        {
            Builds = [new GameBuild
            {
                Id = Version, DisplayVersion = Version, ManifestId = "123",
                ExecutableSha256 = fingerprint.ExecutableSha256,
                GlobalGameManagersSha256 = fingerprint.GlobalGameManagersSha256
            }]
        };
        await using var model = CreateModel(library);
        await model.RefreshCommand.ExecuteAsync(null);
        await DetailsAsync(model);
        Assert.Equal("unknown", model.SelectedInstance?.Record.BuildId);
        model.SelectPageCommand.Execute("Manage");
        model.SelectManageTabCommand.Execute("Snapshots");
        Assert.True(model.ChooseSaveSource(useSnapshot ? snapshot : null));
        var gallery = Assert.IsType<SaveGalleryViewModel>(model.SaveGallery);
        await gallery.Loading;
        var editor = Assert.IsType<SaveEditorViewModel>(await model.OpenGallerySlotAsync(gallery.Cards[0]));
        editor.Entries.Single(e => e.Path == "playerData.geo").Value = "110";

        var refresh = typeof(MainViewModel).GetMethod("RefreshCatalogInBackgroundAsync", Private)!;
        await ((Task)refresh.Invoke(model, [Task.CompletedTask, Task.FromResult(catalog)])!).WaitAsync(TimeSpan.FromSeconds(10));
        await DetailsAsync(model);
        Assert.Equal(record.Id, model.SelectedInstance?.Id);
        Assert.Equal(Version, model.SelectedInstance?.Record.BuildId);
        Assert.Same(editor, model.SaveEditor);
        Assert.Same(gallery, model.SaveGallery);
        Assert.Equal(useSnapshot ? snapshot.Id : null, model.SelectedSnapshot?.Id);
        Assert.Equal("user1.dat", editor.SelectedSlot);
        Assert.Equal("110", editor.Entries.Single(e => e.Path == "playerData.geo").Value);
        Assert.True(editor.IsDirty);
        Assert.Null(model.ErrorMessage);
        Assert.Equal(Original, await service.DecryptSaveAsync(record.Id, null, "user1.dat"));
        Assert.Equal(Original, await service.DecryptSaveAsync(record.Id, snapshot.Id, "user1.dat"));
        if (!useSnapshot)
        {
            var input = Path.Combine(root, "incoming.dat");
            await SaveFileCodec.EncryptAsync(input, Original);
            Assert.False((await editor.PreviewImportAsync(input, "user1.dat")).NeedsVersionWarning);
        }
    }

    private MainViewModel CreateModel(string library) => new(Path.Combine(root, "app"),
        sharedLocalLowPathOverride: Path.Combine(root, "shared")) { VersionRoot = library };

    private static Task DetailsAsync(MainViewModel model) =>
        ((Task)typeof(MainViewModel).GetField("detailsLoadTask", Private)!.GetValue(model)!).WaitAsync(TimeSpan.FromSeconds(10));

    private async Task<(string Library, InstanceRecord Record, NamedSnapshotService Service)> CreateLibraryAsync()
    {
        var library = Path.Combine(root, "versions");
        var game = Directory.CreateDirectory(Path.Combine(library, "game")).FullName;
        var data = Path.Combine(library, ".crystalfly");
        var local = Directory.CreateDirectory(Path.Combine(data, "instances", "practice", "local-low")).FullName;
        await SaveFileCodec.EncryptAsync(Path.Combine(local, "user1.dat"), Original);
        await File.WriteAllTextAsync(Path.Combine(game, "hollow_knight.exe"), "fixture");
        var resources = Directory.CreateDirectory(Path.Combine(game, "hollow_knight_Data")).FullName;
        await File.WriteAllTextAsync(Path.Combine(resources, "globalgamemanagers"), "fixture");
        var record = new InstanceRecord { Id = "practice", Name = "Practice", RootPath = game, BuildId = Version };
        return (library, record, new NamedSnapshotService(data, $"Crystalfly.Workspace.{Guid.NewGuid():N}"));
    }

    public void Dispose() => Directory.Delete(root, recursive: true);
}
