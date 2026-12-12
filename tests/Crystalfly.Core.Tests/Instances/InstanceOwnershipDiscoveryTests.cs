using Crystalfly.Core.Configuration;
using Crystalfly.Core.Instances;
using Crystalfly.Core.LocalLow;
using Crystalfly.Core.Models;
using Crystalfly.Core.Serialization;

namespace Crystalfly.Core.Tests.Instances;

public sealed class InstanceOwnershipDiscoveryTests : IDisposable
{
    private readonly DirectoryInfo temporary = Directory.CreateTempSubdirectory("crystalfly-ownership-");
    private string Library => Path.Combine(temporary.FullName, "Library");

    [Theory]
    [InlineData(GameId.HollowKnight)]
    [InlineData(GameId.Silksong)]
    public async Task A_unique_external_rename_persists_before_a_later_copy_can_claim_the_identity(GameId game)
    {
        var source = CreateGame("Original", game);
        var record = new InstanceRecord
        {
            Id = "practice", Name = "Practice", RootPath = source, GameId = game, BuildId = "unknown",
            SpeedrunLiveSplitPath = Path.Combine(source, "splits", "race.lss")
        };
        await InstanceSidecar.SaveAsync(record);
        var isolation = NewIsolation(game);
        var save = WriteTestProgress(isolation, record.Id);
        var renamed = Path.Combine(Library, "Z-renamed");
        Directory.Move(source, renamed);

        var first = Assert.Single(await InstanceImportService.DiscoverAsync(Library, new GameCatalog(), game));
        Assert.Equal(record with
        {
            RootPath = renamed, SpeedrunLiveSplitPath = Path.Combine(renamed, "splits", "race.lss")
        }, first);
        Assert.Equal(first, await InstanceSidecar.LoadStoredAsync(renamed));

        var copy = CreateGame("A-copy", game);
        File.Copy(InstanceSidecar.GetMarkerPath(renamed), InstanceSidecar.GetMarkerPath(copy));
        var next = await InstanceImportService.DiscoverAsync(Library, new GameCatalog(), game);
        Assert.Equal(2, next.Count);
        Assert.Empty(Assert.IsType<InstanceDiscoveryResult>(next).Issues);
        Assert.Equal(first, next.Single(item => item.RootPath == renamed));
        var copyId = next.Single(item => item.RootPath == copy).Id;
        Assert.NotEqual(isolation.GetInstanceLocalLowPath(first.Id), isolation.GetInstanceLocalLowPath(copyId));
        Assert.Equal("progress", await File.ReadAllTextAsync(save));
    }

    [Theory]
    [InlineData(GameId.HollowKnight, false)]
    [InlineData(GameId.HollowKnight, true)]
    [InlineData(GameId.Silksong, false)]
    [InlineData(GameId.Silksong, true)]
    public async Task Ambiguous_markers_preserve_progress_and_do_not_hide_other_instances(GameId game, bool staleMetadata)
    {
        var copyA = CreateGame("A", game);
        var copyB = CreateGame("B", game);
        var healthy = CreateGame("Healthy", game);
        const string id = "original";
        await WriteMarkerAsync(copyA, id);
        await WriteMarkerAsync(copyB, id, backupOnly: true);
        var metadata = InstanceSidecar.GetMetadataPath(copyA, id);
        if (staleMetadata)
            await AtomicJsonStore.WriteAsync(metadata, new InstanceRecord
            {
                Id = id, Name = "Before move", RootPath = Path.Combine(Library, "Before"), GameId = game,
                BuildId = "unknown"
            });
        var save = WriteTestProgress(NewIsolation(game), id);
        var before = staleMetadata ? await File.ReadAllTextAsync(metadata) : null;

        for (var pass = 0; pass < 2; pass++)
        {
            var result = Assert.IsType<InstanceDiscoveryResult>(
                await InstanceImportService.DiscoverAsync(Library, new GameCatalog(), game));
            Assert.Equal(healthy, Assert.Single(result).RootPath);
            Assert.Equal([copyA, copyB], result.Issues.Select(issue => issue.Path));
            Assert.All(result.Issues, issue => Assert.IsType<InstanceOwnershipConflictException>(issue.Error));
            Assert.Equal(id, await InstanceSidecar.ReadMarkerInstanceIdAsync(copyA));
            Assert.Equal(id, await InstanceSidecar.ReadMarkerInstanceIdAsync(copyB));
            Assert.False(File.Exists(InstanceSidecar.GetMarkerPath(copyB)));
            Assert.False(File.Exists(metadata + ".bak"));
            if (staleMetadata) Assert.Equal(before, await File.ReadAllTextAsync(metadata));
            else Assert.False(File.Exists(metadata));
            Assert.Equal("progress", await File.ReadAllTextAsync(save));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_filtered_or_incomplete_sibling_still_counts_as_a_claim(bool otherGame)
    {
        var active = CreateGame("Selected", GameId.HollowKnight);
        var sibling = otherGame ? CreateGame("Silksong", GameId.Silksong)
            : Directory.CreateDirectory(Path.Combine(Library, "Incomplete")).FullName;
        await WriteMarkerAsync(active, "shared-id");
        await WriteMarkerAsync(sibling, "shared-id");
        var scan = Assert.IsType<InstanceDiscoveryResult>(
            await InstanceImportService.DiscoverAsync(Library, new GameCatalog(), GameId.HollowKnight));
        Assert.Empty(scan);
        Assert.IsType<InstanceOwnershipConflictException>(Assert.Single(scan.Issues).Error);
        Assert.False(File.Exists(InstanceSidecar.GetMetadataPath(active, "shared-id")));
    }

    private string CreateGame(string name, GameId id)
    {
        var game = GameDefinition.Get(id);
        var root = Path.Combine(Library, name);
        Directory.CreateDirectory(Path.Combine(root, game.DataDirectoryName));
        File.WriteAllText(Path.Combine(root, game.ExecutableName), "exe");
        File.WriteAllText(Path.Combine(root, game.GlobalGameManagersPath), "data");
        File.WriteAllText(Path.Combine(root, "UnityPlayer.dll"), "unity");
        return root;
    }

    private static Task WriteMarkerAsync(string path, string id, bool backupOnly = false) =>
        AtomicJsonStore.WriteAsync(InstanceSidecar.GetMarkerPath(path) + (backupOnly ? ".bak" : ""),
            new { SchemaVersion = 1, InstanceId = id });

    private LocalLowIsolationService NewIsolation(GameId game) => new(
        Path.Combine(temporary.FullName, "Shared"), new CrystalflyPaths(Library, false).GetVersionDataRoot(Library, game));

    private static string WriteTestProgress(LocalLowIsolationService isolation, string id)
    {
        var path = Directory.CreateDirectory(isolation.GetInstanceLocalLowPath(id)).FullName;
        var save = Path.Combine(path, "user1.dat");
        File.WriteAllText(save, "progress");
        return save;
    }

    public void Dispose() => temporary.Delete(recursive: true);
}
