using System.IO.Compression;
using System.Security.Cryptography;
using Crystalfly.Core.Configuration;
using Crystalfly.Core.Instances;
using Crystalfly.Core.Loaders;
using Crystalfly.Core.Models;
using Crystalfly.Core.Runtime;
using Crystalfly.Core.Serialization;
using Crystalfly.Core.Snapshots;

namespace Crystalfly.Core.Tests.Instances;

public sealed class GameDirectoryMigrationServiceTests : IDisposable
{
    private sealed class MigrationProgress : List<GameDirectoryMigrationStage>, IProgress<GameDirectoryMigrationStage>
    {
        public void Report(GameDirectoryMigrationStage stage) => Add(stage);
    }

    private readonly string root = Path.Combine(Path.GetTempPath(), $"crystalfly-game-migrate-{Guid.NewGuid():N}");

    [Fact]
    public async Task Migrate_same_volume_uses_atomic_directory_move()
    {
        var source = CreateGame(Path.Combine(root, "source"));
        var destination = Path.Combine(root, "target", "source");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var moves = new List<(string Source, string Destination)>();
        var service = CreateService(
            sameVolume: true,
            move: (from, to) =>
            {
                moves.Add((from, to));
                Directory.Move(from, to);
            });

        var stages = new MigrationProgress();
        var result = await service.MigrateAsync(source, destination, progress: stages);

        Assert.Equal([
            GameDirectoryMigrationStage.CheckingSource,
            GameDirectoryMigrationStage.Publishing,
            GameDirectoryMigrationStage.CleaningUp
        ], stages);

        Assert.True(result.SourceCleanupCompleted);
        Assert.Equal((source, destination), Assert.Single(moves));
        Assert.False(Directory.Exists(source));
        Assert.True(File.Exists(Path.Combine(destination, "hollow_knight.exe")));
    }

    [Fact]
    public async Task Migrate_cross_volume_copies_verifies_publishes_and_deletes_source()
    {
        var source = CreateGame(Path.Combine(root, "source"));
        File.WriteAllText(Path.Combine(source, "custom.png"), "texture");
        var destination = Path.Combine(root, "target", "source");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var service = CreateService(sameVolume: false);

        var stages = new MigrationProgress();
        var result = await service.MigrateAsync(source, destination, progress: stages);

        Assert.Equal([
            GameDirectoryMigrationStage.CheckingSource,
            GameDirectoryMigrationStage.CopyingGame,
            GameDirectoryMigrationStage.VerifyingGame,
            GameDirectoryMigrationStage.Publishing,
            GameDirectoryMigrationStage.CleaningUp
        ], stages);

        Assert.True(result.SourceCleanupCompleted);
        Assert.False(Directory.Exists(source));
        Assert.Equal("texture", File.ReadAllText(Path.Combine(destination, "custom.png")));
        Assert.False(Directory.Exists(Path.Combine(root, "target", ".crystalfly", "staging", "migration-fixed")));
    }

    [Fact]
    public async Task Migrate_cross_volume_preserves_both_directories_when_source_cleanup_fails()
    {
        var source = CreateGame(Path.Combine(root, "source"));
        var destination = Path.Combine(root, "target", "source");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var service = CreateService(
            sameVolume: false,
            delete: _ => throw new IOException("locked"));

        var result = await service.MigrateAsync(source, destination);

        Assert.False(result.SourceCleanupCompleted);
        Assert.Contains("locked", result.SourceCleanupError, StringComparison.Ordinal);
        Assert.True(Directory.Exists(source));
        Assert.True(Directory.Exists(destination));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Migrate_preserves_originals_when_either_side_changes_during_cross_volume_publication(bool changeSource)
    {
        var source = CreateGame(Path.Combine(root, "steamapps", "common", "game"));
        var library = Directory.CreateDirectory(Path.Combine(root, "library")).FullName;
        var destination = Path.Combine(library, "game");
        var service = CreateService(false, move: (from, to) =>
        {
            Directory.Move(from, to);
            if (to == destination) File.WriteAllText(Path.Combine(changeSource ? source : destination, "new-mod.cfg"), "latest");
        });
        var result = await service.MigrateAsync(source, destination);
        Assert.False(result.SourceCleanupCompleted);
        Assert.Equal("latest", File.ReadAllText(Path.Combine(changeSource ? source : destination, "new-mod.cfg")));
        Assert.True(Directory.Exists(source));
        Assert.True(File.Exists(Path.Combine(destination, "hollow_knight.exe")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_shared_instance_moved_to_another_library_can_be_modified_independently(bool staleFlag)
    {
        if (!OperatingSystem.IsWindows()) return;
        var library = Path.Combine(root, "source-library");
        var source = CreateGame(Path.Combine(library, "base"));
        await CreateManagedRecordAsync(source);
        var relative = Path.Combine(GameDefinition.HollowKnight.DataDirectoryName, "sharedassets0.assets");
        await File.WriteAllBytesAsync(Path.Combine(source, relative), new byte[2 * 1024 * 1024]);
        var clone = await InstanceCloneService.CloneAsync(source, "practice", "practice");
        Assert.True(clone.UsesSharedContent);
        if (staleFlag) await InstanceSidecar.SaveAsync(clone with { UsesSharedContent = false });
        var destination = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "new-library")).FullName, "practice");
        var result = await CreateService(true).MigrateAsync(clone.RootPath, destination);
        Assert.True(result.SourceCleanupCompleted, result.SourceCleanupError);
        Assert.False((await InstanceSidecar.LoadAsync(destination))!.UsesSharedContent);
        await File.WriteAllTextAsync(Path.Combine(destination, relative), "new resource");
        Assert.Equal(2 * 1024 * 1024, new FileInfo(Path.Combine(source, relative)).Length);
        var pool = Path.Combine(library, ".crystalfly", "shared-content-v1");
        Assert.Single(Directory.EnumerateFiles(pool, "*.bin", SearchOption.AllDirectories));
        var last = await CreateService(true).MigrateAsync(source, Path.Combine(root, "new-library", "base"));
        Assert.True(last.SourceCleanupCompleted, last.SourceCleanupError);
        Assert.Empty(Directory.EnumerateFiles(pool, "*.bin", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Interrupted_same_library_rename_only_repairs_unchanged_metadata(bool changed)
    {
        var source = CreateGame(Path.Combine(root, "before"));
        var destination = Path.Combine(root, "after");
        var record = (await CreateManagedRecordAsync(source)) with { SpeedrunLiveSplitPath = Path.Combine(source, "splits", "run.lss") };
        await InstanceSidecar.SaveAsync(record);
        var operation = Path.Combine(root, ".crystalfly", "staging", "migration-fixed");
        var checkpoint = Path.Combine(operation, "migration.json");
        string? saved = null;
        var interrupted = CreateService(true, move: (from, to) =>
        {
            saved = File.ReadAllText(checkpoint);
            Directory.Move(from, to);
            throw new IOException("process stopped after rename");
        });
        await Assert.ThrowsAsync<IOException>(() => interrupted.MigrateAsync(source, destination));
        // Recreate the on-disk checkpoint that an abrupt exit would leave behind.
        Directory.CreateDirectory(operation);
        await File.WriteAllTextAsync(checkpoint, saved!);
        if (changed)
        {
            var edited = record with { Name = "manual edit", RootPath = destination };
            await InstanceSidecar.SaveAsync(edited);
            await Assert.ThrowsAsync<IOException>(() => CreateService(true).MigrateAsync(source, destination));
            Assert.Equal(edited, await InstanceSidecar.LoadStoredAsync(destination));
        }
        else
        {
            var result = await CreateService(true).MigrateAsync(source, destination);
            Assert.True(result.SourceCleanupCompleted);
            Assert.Equal(record with { RootPath = destination, SpeedrunLiveSplitPath = Path.Combine(destination, "splits", "run.lss") },
                await InstanceSidecar.LoadStoredAsync(destination));
            Assert.False(File.Exists(checkpoint));
        }
        Assert.False(Directory.Exists(source));
        Assert.True(Directory.Exists(destination));
    }

    [Fact]
    public async Task Migrate_rejects_conflicting_nested_and_reparse_paths()
    {
        var source = CreateGame(Path.Combine(root, "source"));
        await Assert.ThrowsAsync<ArgumentException>(
            () => CreateService(true).MigrateAsync(source, Path.Combine(source, "nested")));

        var conflict = Directory.CreateDirectory(Path.Combine(root, "conflict")).FullName;
        await Assert.ThrowsAsync<IOException>(
            () => CreateService(true).MigrateAsync(source, conflict));

        var linkTarget = Directory.CreateDirectory(Path.Combine(root, "link-target")).FullName;
        var link = Path.Combine(root, "link");
        Directory.CreateSymbolicLink(link, linkTarget);
        await Assert.ThrowsAsync<IOException>(
            () => CreateService(true).MigrateAsync(source, Path.Combine(link, "source")));
        var otherGame = CreateGame(Path.Combine(root, "another"));
        await Assert.ThrowsAsync<ArgumentException>(() => CreateService(true).MigrateAsync(source, Path.Combine(otherGame, "game")));
        var steam = Directory.CreateDirectory(Path.Combine(root, "another-library", "steamapps", "common")).FullName;
        await Assert.ThrowsAsync<InvalidOperationException>(() => CreateService(true).MigrateAsync(source, Path.Combine(steam, "game")));
        Directory.CreateSymbolicLink(Path.Combine(source, "linked-mods"), linkTarget);
        foreach (var sameVolume in new[] { true, false })
            await Assert.ThrowsAsync<IOException>(() => CreateService(sameVolume).MigrateAsync(source, Path.Combine(root, "destination")));
        Assert.True(Directory.Exists(source));
        Assert.False(Directory.Exists(Path.Combine(root, "destination")));
    }

    [Fact]
    public async Task Migrate_cross_volume_cancellation_cleans_staging_and_keeps_source()
    {
        var source = CreateGame(Path.Combine(root, "source"));
        var destination = Path.Combine(root, "target", "source");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => CreateService(false).MigrateAsync(source, destination, cancellation.Token));

        Assert.True(Directory.Exists(source));
        Assert.False(Directory.Exists(destination));
        Assert.False(Directory.Exists(Path.Combine(root, "target", ".crystalfly", "staging", "migration-fixed")));
    }

    [Theory]
    [InlineData(true, GameId.HollowKnight)]
    [InlineData(false, GameId.HollowKnight)]
    [InlineData(true, GameId.Silksong)]
    [InlineData(false, GameId.Silksong)]
    public async Task Migrate_preserves_managed_metadata_saves_and_snapshots(bool sameVolume, GameId game)
    {
        var source = CreateGame(Path.Combine(root, "源 游戏库", "game"), game);
        var destination = Path.Combine(root, "目标 游戏库", "game");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var record = new InstanceRecord
        {
            Id = "managed-id", Name = "Practice", GameId = game, RootPath = source, BuildId = "verified-build",
            LoaderId = "ModdingApi", CreatedAt = DateTimeOffset.UtcNow
        };
        await InstanceSidecar.SaveAsync(record);
        var paths = new CrystalflyPaths(root, false);
        var sourceState = Path.Combine(paths.GetVersionDataRoot(Path.GetDirectoryName(source)!, game), "instances", record.Id);
        var slot = game == GameId.Silksong ? "76561190000000001/user1.dat" : "user1.dat";
        var current = Path.Combine(sourceState, "local-low", slot);
        Directory.CreateDirectory(Path.GetDirectoryName(current)!);
        await File.WriteAllTextAsync(current, "private save");
        var snapshot = await CreateSnapshotService(Path.GetDirectoryName(source)!, game).CreateAsync(record.Id, "Before migration");
        var snapshotMetadata = Path.Combine(sourceState, "snapshots", snapshot.Id, "snapshot.json");
        File.Copy(snapshotMetadata, snapshotMetadata + ".bak");

        var result = await CreateService(sameVolume).MigrateAsync(source, destination);

        Assert.True(result.SourceCleanupCompleted);
        Assert.Equal(record with { RootPath = destination }, await InstanceSidecar.LoadAsync(destination));
        var targetState = Path.Combine(paths.GetVersionDataRoot(Path.GetDirectoryName(destination)!, game), "instances", record.Id);
        var migratedSlot = Path.Combine(targetState, "local-low", slot);
        Assert.Equal("private save", await File.ReadAllTextAsync(migratedSlot));
        var snapshots = CreateSnapshotService(Path.GetDirectoryName(destination)!, game);
        Assert.Equal(snapshot.Id, Assert.Single(await snapshots.ListAsync(record.Id)).Id);
        await File.WriteAllTextAsync(Path.Combine(targetState, "snapshots", snapshot.Id, "snapshot.json"), "broken");
        await File.WriteAllTextAsync(migratedSlot, "changed");
        await snapshots.RestoreAsync(record.Id, snapshot.Id);
        Assert.Equal("private save", await File.ReadAllTextAsync(migratedSlot));
        Assert.False(Directory.Exists(source));
        Assert.False(Directory.Exists(sourceState));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Migrate_preserves_loader_uninstall_and_backup_receipt_recovery(bool sameVolume)
    {
        var source = CreateGame(Path.Combine(root, "source-versions", "game"));
        var destination = Path.Combine(root, "target-versions", "game");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var record = new InstanceRecord
        {
            Id = "managed-id", Name = "Practice", RootPath = source, BuildId = "verified-build",
            CreatedAt = DateTimeOffset.UtcNow
        };
        await InstanceSidecar.SaveAsync(record);
        var assembly = Path.Combine("hollow_knight_Data", "Managed", "Assembly-CSharp.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(source, assembly))!);
        await File.WriteAllTextAsync(Path.Combine(source, assembly), "vanilla");
        var package = Path.Combine(root, "loader.zip");
        using (var zip = ZipFile.Open(package, ZipArchiveMode.Create))
        {
            foreach (var (name, contents) in new[] { ("Assembly-CSharp.dll", "patched"), ("MMHOOK_Assembly-CSharp.dll", "api") })
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write(contents);
            }
        }
        var manifest = new LoaderManifest
        {
            Id = "modding-api-77", Name = "Modding API", Version = "1.0",
            DownloadUrl = "https://example.invalid/loader.zip", SizeBytes = new FileInfo(package).Length,
            Sha256 = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(package)))
        };
        await CreateLoaderManager(source, record.Id).InstallFromFileAsync(manifest, package);
        var receipt = Path.Combine(Path.GetDirectoryName(InstanceSidecar.GetMetadataPath(source, record.Id))!, "loader.json");
        File.Copy(receipt, receipt + ".bak", overwrite: true);

        await CreateService(sameVolume).MigrateAsync(source, destination);

        var manager = CreateLoaderManager(destination, record.Id);
        var migratedReceipt = (await manager.GetReceiptAsync())!;
        Assert.True(Directory.Exists(migratedReceipt.BackupRoot));
        var destinationReceipt = Path.Combine(Path.GetDirectoryName(InstanceSidecar.GetMetadataPath(destination, record.Id))!, "loader.json");
        File.Delete(destinationReceipt);
        Assert.NotNull(await manager.GetReceiptAsync());
        await File.WriteAllTextAsync(destinationReceipt, "broken");
        await manager.UninstallAsync();
        Assert.Equal(LoaderState.Vanilla, await manager.GetStateAsync());
        Assert.Equal("vanilla", await File.ReadAllTextAsync(Path.Combine(destination, assembly)));
        Assert.False(File.Exists(Path.Combine(destination, "hollow_knight_Data", "Managed", "MMHOOK_Assembly-CSharp.dll")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Migrate_rejects_existing_destination_state_without_moving_the_game(bool sameVolume)
    {
        var source = CreateGame(Path.Combine(root, "source-versions", "game"));
        var destination = Path.Combine(root, "target-versions", "game");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var record = new InstanceRecord
        {
            Id = "managed-id", Name = "Practice", RootPath = source, BuildId = "unknown",
            CreatedAt = DateTimeOffset.UtcNow
        };
        await InstanceSidecar.SaveAsync(record);
        var targetState = Path.GetDirectoryName(InstanceSidecar.GetMetadataPath(destination, record.Id))!;
        Directory.CreateDirectory(targetState);
        await File.WriteAllTextAsync(Path.Combine(targetState, "keep.txt"), "existing state");

        await Assert.ThrowsAsync<IOException>(() => CreateService(sameVolume).MigrateAsync(source, destination));

        Assert.True(Directory.Exists(source));
        Assert.False(Directory.Exists(destination));
        Assert.Equal(record, await InstanceSidecar.LoadAsync(source));
        Assert.Equal("existing state", await File.ReadAllTextAsync(Path.Combine(targetState, "keep.txt")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Migrate_keeps_source_state_when_game_publication_fails(bool sameVolume)
    {
        var source = CreateGame(Path.Combine(root, "source-versions", "game"));
        var destination = Path.Combine(root, "target-versions", "game");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var record = new InstanceRecord
        {
            Id = "managed-id", Name = "Practice", RootPath = source, BuildId = "unknown",
            CreatedAt = DateTimeOffset.UtcNow
        };
        await InstanceSidecar.SaveAsync(record);
        var service = CreateService(sameVolume, move: (from, to) =>
        {
            if (to == destination)
            {
                throw new IOException("publication failed");
            }
            Directory.Move(from, to);
        });

        await Assert.ThrowsAsync<IOException>(() => service.MigrateAsync(source, destination));

        Assert.Equal(record, await InstanceSidecar.LoadAsync(source));
        Assert.True(Directory.Exists(source));
        Assert.False(Directory.Exists(destination));
        Assert.False(Directory.Exists(Path.GetDirectoryName(InstanceSidecar.GetMetadataPath(destination, record.Id))));
    }

    [Fact]
    public async Task Migrate_cleanup_failure_preserves_state_at_both_locations()
    {
        var source = CreateGame(Path.Combine(root, "source-versions", "game"));
        var destination = Path.Combine(root, "target-versions", "game");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var record = new InstanceRecord
        {
            Id = "managed-id", Name = "Practice", RootPath = source, BuildId = "unknown",
            CreatedAt = DateTimeOffset.UtcNow
        };
        await InstanceSidecar.SaveAsync(record);
        var service = CreateService(false, delete: _ => throw new IOException("source is locked"));

        var result = await service.MigrateAsync(source, destination);

        Assert.False(result.SourceCleanupCompleted);
        Assert.Equal(record, await InstanceSidecar.LoadAsync(source));
        Assert.Equal(record with { RootPath = destination }, await InstanceSidecar.LoadAsync(destination));
        Assert.True(Directory.Exists(source));
        Assert.True(Directory.Exists(destination));
    }

    [Fact]
    public async Task Migrate_rejects_snapshot_paths_outside_the_instance_without_moving_source()
    {
        var source = CreateGame(Path.Combine(root, "source-versions", "game"));
        var destination = Path.Combine(root, "target-versions", "game");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var record = new InstanceRecord
        {
            Id = "managed-id", Name = "Practice", RootPath = source, BuildId = "unknown",
            CreatedAt = DateTimeOffset.UtcNow
        };
        await InstanceSidecar.SaveAsync(record);
        var sourceState = Path.GetDirectoryName(InstanceSidecar.GetMetadataPath(source, record.Id))!;
        Directory.CreateDirectory(Path.Combine(sourceState, "local-low"));
        await File.WriteAllTextAsync(Path.Combine(sourceState, "local-low", "user1.dat"), "save");
        var snapshot = await CreateSnapshotService(Path.GetDirectoryName(source)!).CreateAsync(record.Id, "Snapshot");
        await AtomicJsonStore.WriteAsync(Path.Combine(sourceState, "snapshots", snapshot.Id, "snapshot.json"),
            snapshot with { SourcePath = Path.Combine(root, "external") });

        await Assert.ThrowsAsync<InvalidDataException>(() => CreateService(true).MigrateAsync(source, destination));

        Assert.True(Directory.Exists(source));
        Assert.True(Directory.Exists(sourceState));
        Assert.False(Directory.Exists(destination));
        Assert.Equal(record, await InstanceSidecar.LoadAsync(source));
    }

    [Fact]
    public async Task Migrate_preserves_external_loader_receipts_without_managed_backups()
    {
        var source = CreateGame(Path.Combine(root, "source-versions", "game"));
        var destination = Path.Combine(root, "target-versions", "game");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var record = new InstanceRecord
        {
            Id = "managed-id", Name = "Practice", RootPath = source, BuildId = "unknown",
            CreatedAt = DateTimeOffset.UtcNow
        };
        await InstanceSidecar.SaveAsync(record);
        var sourceState = Path.GetDirectoryName(InstanceSidecar.GetMetadataPath(source, record.Id))!;
        var receipt = new InstalledPackageReceipt
        {
            PackageId = "external-api", LoaderState = LoaderState.ModdingApi, IsVerified = false
        };
        await AtomicJsonStore.WriteAsync(Path.Combine(sourceState, "loader.json"), receipt);

        await CreateService(true).MigrateAsync(source, destination);

        var migrated = (await CreateLoaderManager(destination, record.Id).GetReceiptAsync())!;
        Assert.Equal(receipt.PackageId, migrated.PackageId);
        Assert.False(migrated.IsVerified);
        Assert.Empty(migrated.BackupRoot);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Retry_after_interrupted_state_publication_only_reuses_unchanged_state(bool editPublishedState)
    {
        var source = CreateGame(Path.Combine(root, "old", "game"));
        var library = Directory.CreateDirectory(Path.Combine(root, "new")).FullName;
        var destination = Path.Combine(library, "game");
        var record = await CreateManagedRecordAsync(source);
        var targetState = Path.GetDirectoryName(InstanceSidecar.GetMetadataPath(destination, record.Id))!;
        var interrupted = CreateService(true, move: (from, to) =>
        {
            if (to == destination || from == targetState) throw new IOException("interrupted before the game move and rollback");
            Directory.Move(from, to);
        });
        await Assert.ThrowsAsync<IOException>(() => interrupted.MigrateAsync(source, destination));
        Assert.True(Directory.Exists(targetState));
        Assert.False(Directory.Exists(destination));
        Assert.Equal(record, await InstanceSidecar.LoadAsync(source));
        if (editPublishedState)
        {
            var added = Path.Combine(targetState, "manual-backup.dat");
            await File.WriteAllTextAsync(added, "keep");
            await Assert.ThrowsAsync<IOException>(() => CreateService(true).MigrateAsync(source, destination));
            Assert.Equal("keep", await File.ReadAllTextAsync(added));
            Assert.True(Directory.Exists(source));
        }
        else
        {
            var result = await CreateService(true).MigrateAsync(source, destination);
            Assert.True(result.SourceCleanupCompleted);
            Assert.Equal(record with { RootPath = destination }, await InstanceSidecar.LoadAsync(destination));
        }
    }

    [Fact]
    public async Task Locked_mod_and_cancellation_after_state_publication_are_retryable()
    {
        var source = CreateGame(Path.Combine(root, "old", "game"));
        var destination = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "new")).FullName, "game");
        var record = await CreateManagedRecordAsync(source);
        var mod = Path.Combine(source, "mod.cfg");
        await File.WriteAllTextAsync(mod, "settings");
        using (var locked = new FileStream(mod, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            await Assert.ThrowsAnyAsync<IOException>(() => CreateService(false).MigrateAsync(source, destination));
        Assert.False(Directory.Exists(destination));
        var targetState = Path.GetDirectoryName(InstanceSidecar.GetMetadataPath(destination, record.Id))!;
        using var cancellation = new CancellationTokenSource();
        var service = CreateService(false, move: (from, to) =>
        {
            Directory.Move(from, to);
            if (to == targetState) cancellation.Cancel();
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.MigrateAsync(source, destination, cancellation.Token));
        Assert.False(Directory.Exists(targetState));
        Assert.False(Directory.Exists(destination));
        Assert.Equal("settings", await File.ReadAllTextAsync(mod));
        Assert.True((await CreateService(false).MigrateAsync(source, destination)).SourceCleanupCompleted);
        Assert.Equal("settings", await File.ReadAllTextAsync(Path.Combine(destination, "mod.cfg")));
    }

    [Fact]
    public async Task Copied_marker_and_preexisting_Silksong_save_directory_cannot_take_over_another_instances_data()
    {
        var source = CreateGame(Path.Combine(root, "old", "game"), GameId.Silksong);
        var destination = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "new")).FullName, "game");
        var record = await CreateManagedRecordAsync(source, GameId.Silksong);
        var copied = CreateGame(Path.Combine(root, "old", "copy"), GameId.Silksong);
        File.Copy(InstanceSidecar.GetMarkerPath(source), InstanceSidecar.GetMarkerPath(copied));
        await Assert.ThrowsAsync<InvalidDataException>(() => CreateService(true).MigrateAsync(copied, destination));
        var targetState = Path.Combine(new CrystalflyPaths(root, false).GetVersionDataRoot(Path.GetDirectoryName(destination)!, GameId.Silksong),
            "instances", record.Id, "local-low");
        Directory.CreateDirectory(targetState);
        var slot = Path.Combine(targetState, "user1.dat");
        await File.WriteAllTextAsync(slot, "different playthrough");
        await Assert.ThrowsAsync<IOException>(() => CreateService(false).MigrateAsync(source, destination));
        Assert.Equal("different playthrough", await File.ReadAllTextAsync(slot));
        Assert.Equal(record, await InstanceSidecar.LoadAsync(source));
        Assert.False(Directory.Exists(destination));
    }

    [Fact]
    public async Task Migrate_waits_for_an_existing_save_takeover_to_finish()
    {
        var source = CreateGame(Path.Combine(root, "old", "game"));
        var destination = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "new")).FullName, "game");
        await CreateManagedRecordAsync(source);
        var takeoverFile = Path.Combine(root, "old", ".crystalfly", "local-low", "takeover.json");
        var takeover = new LocalLowTakeoverRecord
        {
            State = TransactionState.Applying, SharedPath = Path.Combine(root, "shared"), BackupPath = Path.Combine(root, "backup"),
            StagingPath = Path.Combine(root, "staging"), SharedSha256 = new string('0', 64)
        };
        await AtomicJsonStore.WriteAsync(takeoverFile, takeover);
        await Assert.ThrowsAsync<InvalidOperationException>(() => CreateService(true).MigrateAsync(source, destination));
        Assert.True(Directory.Exists(source));
        Assert.False(Directory.Exists(destination));
        await AtomicJsonStore.WriteAsync(takeoverFile, takeover with { State = TransactionState.Committed });
        Assert.True((await CreateService(true).MigrateAsync(source, destination)).SourceCleanupCompleted);
    }

    private static async Task<InstanceRecord> CreateManagedRecordAsync(string path, GameId gameId = GameId.HollowKnight)
    {
        var record = new InstanceRecord
        {
            Id = "managed-id", Name = "Practice", RootPath = path, GameId = gameId, BuildId = "unknown", CreatedAt = DateTimeOffset.UtcNow
        };
        await InstanceSidecar.SaveAsync(record);
        return record;
    }

    private static NamedSnapshotService CreateSnapshotService(string versionRoot, GameId game = GameId.HollowKnight) => new(
        new CrystalflyPaths(versionRoot, false).GetVersionDataRoot(versionRoot, game),
        $"Crystalfly.Tests.{Guid.NewGuid():N}", new IdleProcessProbe(), game);

    private static LoaderManager CreateLoaderManager(string gameRoot, string id) => new(
        gameRoot, Path.Combine(Path.GetDirectoryName(gameRoot)!, ".crystalfly", "transactions"),
        Path.Combine(Path.GetDirectoryName(InstanceSidecar.GetMetadataPath(gameRoot, id))!, "loader.json"));

    private sealed class IdleProcessProbe : IHollowKnightProcessProbe
    {
        public bool IsRunning() => false;
    }

    private GameDirectoryMigrationService CreateService(
        bool sameVolume,
        Action<string, string>? move = null,
        Action<string>? delete = null) =>
        new(
            (_, _) => sameVolume,
            () => "fixed",
            move ?? Directory.Move,
            delete ?? (path => Directory.Delete(path, recursive: true)));

    private static string CreateGame(string path, GameId gameId = GameId.HollowKnight)
    {
        var game = GameDefinition.Get(gameId);
        Directory.CreateDirectory(Path.Combine(path, game.DataDirectoryName));
        File.WriteAllText(Path.Combine(path, game.ExecutableName), "exe");
        File.WriteAllText(Path.Combine(path, game.GlobalGameManagersPath), "data");
        return Path.GetFullPath(path);
    }

    public void Dispose()
    {
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
