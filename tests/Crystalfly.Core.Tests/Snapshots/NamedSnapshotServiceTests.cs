using Crystalfly.Core.LocalLow;
using Crystalfly.Core.Saves;
using Crystalfly.Core.Runtime;
using Crystalfly.Core.Serialization;
using Crystalfly.Core.Snapshots;

namespace Crystalfly.Core.Tests.Snapshots;

public sealed class NamedSnapshotServiceTests
{
    [Fact]
    public async Task Listing_keeps_readable_snapshots_and_reports_bad_entries_without_modifying_them()
    {
        using var test = new TestDirectory();
        var service = CreateService(test.CreateDirectory("storage"));
        var instance = test.CreateDirectory("storage", "instances", "practice", "local-low");
        var live = Path.Combine(instance, "user1.dat");
        await SaveFileCodec.EncryptAsync(live, """{"geo":10}""");
        var valid = await service.CreateAsync("practice", "Good");
        var damaged = await service.CreateAsync("practice", "Invalid hash");
        var directory = Path.GetDirectoryName(damaged.SnapshotPath)!;
        var root = Path.GetDirectoryName(directory)!;
        Directory.CreateDirectory(Path.Combine(root, ".in-progress.staging"));
        var missing = Directory.CreateDirectory(Path.Combine(root, "missing")).FullName;
        var truncated = Directory.CreateDirectory(Path.Combine(root, "truncated")).FullName;
        await test.WriteAsync(truncated, "snapshot.json", "{");
        var metadata = Path.Combine(directory, "snapshot.json");
        var incomplete = CrystalflyJson.Serialize(damaged with { Sha256 = null! });
        await File.WriteAllTextAsync(metadata, incomplete);
        await SaveFileCodec.EncryptAsync(live, """{"geo":20}""");

        var listing = await service.ListWithIssuesAsync("practice");
        Assert.Equal(valid, Assert.Single(listing.Snapshots));
        Assert.Equal(valid, Assert.Single(await service.ListAsync("practice")));
        Assert.Equal(new[] { missing, truncated, directory }.Order(StringComparer.OrdinalIgnoreCase), listing.UnavailablePaths);
        await Assert.ThrowsAsync<InvalidDataException>(() => service.RestoreAsync("practice", damaged.Id));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            service.UpdateSaveAsync("practice", damaged.Id, "user1.dat", """{"geo":30}"""));
        Assert.Equal("""{"geo":20}""", await SaveFileCodec.DecryptAsync(live));
        Assert.Equal("""{"geo":10}""", await service.DecryptSaveAsync("practice", damaged.Id, "user1.dat"));
        Assert.Equal(incomplete, await File.ReadAllTextAsync(metadata));

        await service.RestoreAsync("practice", valid.Id);
        Assert.Equal("""{"geo":10}""", await SaveFileCodec.DecryptAsync(live));
    }

    [Fact]
    public async Task Listing_supports_metadata_backup_and_reports_missing_data_without_swallowing_cancellation()
    {
        using var test = new TestDirectory();
        var service = CreateService(test.CreateDirectory("storage"));
        test.CreateDirectory("storage", "instances", "practice", "local-low");
        var snapshot = await service.CreateAsync("practice", "Backed up");
        var directory = Path.GetDirectoryName(snapshot.SnapshotPath)!;
        var metadata = Path.Combine(directory, "snapshot.json");
        File.Copy(metadata, metadata + ".bak");
        await File.WriteAllTextAsync(metadata, "{");
        var listing = await service.ListWithIssuesAsync("practice");
        Assert.Equal(snapshot, Assert.Single(listing.Snapshots));
        Assert.Empty(listing.UnavailablePaths);
        Directory.Move(snapshot.SnapshotPath, snapshot.SnapshotPath + ".offline");
        listing = await service.ListWithIssuesAsync("practice");
        Assert.Empty(listing.Snapshots);
        Assert.Equal(directory, Assert.Single(listing.UnavailablePaths));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.ListWithIssuesAsync("practice", new CancellationToken(canceled: true)));
    }

    [Fact]
    public async Task Create_and_restore_only_save_files_without_changing_other_instance_data()
    {
        using var test = new TestDirectory();
        var storage = test.CreateDirectory("version", ".crystalfly");
        var instance = test.CreateDirectory(
            "version", ".crystalfly", "instances", "practice", "local-low");
        await test.WriteAsync(instance, "user1.dat", "before-boss");
        await test.WriteAsync(instance, "user1.dat.bak1", "before-boss-backup");
        await test.WriteAsync(instance, "settings.json", "settings-before");
        var service = CreateService(storage);

        var snapshot = await service.CreateAsync("practice", "Before Watcher Knights");
        Assert.True(File.Exists(Path.Combine(snapshot.SnapshotPath, "user1.dat")));
        Assert.True(File.Exists(Path.Combine(snapshot.SnapshotPath, "user1.dat.bak1")));
        Assert.False(File.Exists(Path.Combine(snapshot.SnapshotPath, "settings.json")));

        await File.WriteAllTextAsync(Path.Combine(instance, "user1.dat"), "after-boss");
        await File.WriteAllTextAsync(Path.Combine(instance, "user1.dat.bak1"), "after-boss-backup");
        await File.WriteAllTextAsync(Path.Combine(instance, "settings.json"), "settings-after");
        await test.WriteAsync(instance, "user2.dat", "new-slot");
        await test.WriteAsync(instance, "later-file.json", "remove-on-restore");

        await service.RestoreAsync("practice", snapshot.Id);

        Assert.Equal("before-boss", await File.ReadAllTextAsync(Path.Combine(instance, "user1.dat")));
        Assert.Equal(
            "before-boss-backup",
            await File.ReadAllTextAsync(Path.Combine(instance, "user1.dat.bak1")));
        Assert.False(File.Exists(Path.Combine(instance, "user2.dat")));
        Assert.Equal("settings-after", await File.ReadAllTextAsync(Path.Combine(instance, "settings.json")));
        Assert.True(File.Exists(Path.Combine(instance, "later-file.json")));
        Assert.True(Directory.Exists(snapshot.SnapshotPath));
        Assert.Equal(snapshot, Assert.Single(await service.ListAsync("practice")));
    }

    [Fact]
    public async Task Restore_rejects_tampered_snapshot_and_keeps_instance_unchanged()
    {
        using var test = new TestDirectory();
        var storage = test.CreateDirectory("version", ".crystalfly");
        var instance = test.CreateDirectory(
            "version", ".crystalfly", "instances", "practice", "local-low");
        await test.WriteAsync(instance, "user1.dat", "snapshot-content");
        var service = CreateService(storage);
        var snapshot = await service.CreateAsync("practice", "Clean save");
        await File.WriteAllTextAsync(Path.Combine(snapshot.SnapshotPath, "user1.dat"), "tampered");
        await File.WriteAllTextAsync(Path.Combine(instance, "user1.dat"), "current-instance");

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            service.RestoreAsync("practice", snapshot.Id));

        Assert.Equal("current-instance", await File.ReadAllTextAsync(Path.Combine(instance, "user1.dat")));
        Assert.True(Directory.Exists(snapshot.SnapshotPath));
    }

    [Fact]
    public async Task Restore_legacy_snapshot_ignores_non_save_files()
    {
        using var test = new TestDirectory();
        var storage = test.CreateDirectory("version", ".crystalfly");
        var instance = test.CreateDirectory(
            "version", ".crystalfly", "instances", "practice", "local-low");
        await test.WriteAsync(instance, "user1.dat", "snapshot-save");
        var service = CreateService(storage);
        var snapshot = await service.CreateAsync("practice", "Legacy snapshot");
        await test.WriteAsync(snapshot.SnapshotPath, "settings.json", "legacy-settings");
        var legacySnapshot = snapshot with
        {
            Sha256 = await LocalLowDirectory.HashFilesAsync(
                snapshot.SnapshotPath,
                includeLogs: false,
                CancellationToken.None)
        };
        await AtomicJsonStore.WriteAsync(
            Path.Combine(Path.GetDirectoryName(snapshot.SnapshotPath)!, "snapshot.json"),
            legacySnapshot);
        await File.WriteAllTextAsync(Path.Combine(instance, "user1.dat"), "current-save");
        await File.WriteAllTextAsync(Path.Combine(instance, "settings.json"), "current-settings");

        await service.RestoreAsync("practice", snapshot.Id);

        Assert.Equal("snapshot-save", await File.ReadAllTextAsync(Path.Combine(instance, "user1.dat")));
        Assert.Equal("current-settings", await File.ReadAllTextAsync(Path.Combine(instance, "settings.json")));
    }

    [Fact]
    public async Task Restore_removes_current_save_when_snapshot_slot_is_empty()
    {
        using var test = new TestDirectory();
        var storage = test.CreateDirectory("version", ".crystalfly");
        var instance = test.CreateDirectory(
            "version", ".crystalfly", "instances", "practice", "local-low");
        await test.WriteAsync(instance, "settings.json", "keep-settings");
        var service = CreateService(storage);
        var snapshot = await service.CreateAsync("practice", "Directory save");
        await File.WriteAllTextAsync(Path.Combine(instance, "user1.dat"), "current-save");

        await service.RestoreAsync("practice", snapshot.Id);

        Assert.False(File.Exists(Path.Combine(instance, "user1.dat")));
        Assert.Equal("keep-settings", await File.ReadAllTextAsync(Path.Combine(instance, "settings.json")));
    }

    [Fact]
    public async Task Restore_replaces_current_save_directory_with_snapshot_file()
    {
        using var test = new TestDirectory();
        var storage = test.CreateDirectory("version", ".crystalfly");
        var instance = test.CreateDirectory(
            "version", ".crystalfly", "instances", "practice", "local-low");
        await File.WriteAllTextAsync(Path.Combine(instance, "user1.dat"), "snapshot-save");
        var service = CreateService(storage);
        var snapshot = await service.CreateAsync("practice", "File save");
        File.Delete(Path.Combine(instance, "user1.dat"));
        await test.WriteAsync(instance, "user1.dat", "nested", "current-save");

        await service.RestoreAsync("practice", snapshot.Id);

        Assert.True(File.Exists(Path.Combine(instance, "user1.dat")));
        Assert.Equal("snapshot-save", await File.ReadAllTextAsync(Path.Combine(instance, "user1.dat")));
    }

    [Fact]
    public async Task Create_is_blocked_when_hollow_knight_process_is_running()
    {
        using var test = new TestDirectory();
        var storage = test.CreateDirectory("version", ".crystalfly");
        var instance = test.CreateDirectory(
            "version", ".crystalfly", "instances", "practice", "local-low");
        await test.WriteAsync(instance, "user1.dat", "save");
        var service = new NamedSnapshotService(
            storage,
            UniqueMutexName(),
            new StubProcessProbe(isRunning: true));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CreateAsync("practice", "Blocked"));
    }

    [Fact]
    public async Task Delete_removes_only_the_selected_instance_snapshot()
    {
        using var test = new TestDirectory();
        var storage = test.CreateDirectory("version", ".crystalfly");
        var practice = test.CreateDirectory(
            "version", ".crystalfly", "instances", "practice", "local-low");
        var race = test.CreateDirectory(
            "version", ".crystalfly", "instances", "race", "local-low");
        await test.WriteAsync(practice, "user1.dat", "practice-save");
        await test.WriteAsync(race, "user1.dat", "race-save");
        var service = CreateService(storage);
        var practiceSnapshot = await service.CreateAsync("practice", "Practice");
        var raceSnapshot = await service.CreateAsync("race", "Race");

        await service.DeleteAsync("practice", practiceSnapshot.Id);

        Assert.Empty(await service.ListAsync("practice"));
        Assert.Equal(raceSnapshot, Assert.Single(await service.ListAsync("race")));
        Assert.False(Directory.Exists(Path.GetDirectoryName(practiceSnapshot.SnapshotPath)));
    }

    [Fact]
    public async Task Delete_is_blocked_when_hollow_knight_process_is_running()
    {
        using var test = new TestDirectory();
        var storage = test.CreateDirectory("version", ".crystalfly");
        var instance = test.CreateDirectory(
            "version", ".crystalfly", "instances", "practice", "local-low");
        await test.WriteAsync(instance, "user1.dat", "save");
        var service = CreateService(storage);
        var snapshot = await service.CreateAsync("practice", "Blocked");
        service = new NamedSnapshotService(
            storage,
            UniqueMutexName(),
            new StubProcessProbe(isRunning: true));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.DeleteAsync("practice", snapshot.Id));

        Assert.True(Directory.Exists(Path.GetDirectoryName(snapshot.SnapshotPath)));
    }

    [Fact]
    public async Task List_save_slots_returns_only_root_user1_through_user4_for_selected_instance()
    {
        using var test = new TestDirectory();
        var storage = test.CreateDirectory("version", ".crystalfly");
        var selected = test.CreateDirectory(
            "version", ".crystalfly", "instances", "practice", "local-low");
        var other = test.CreateDirectory(
            "version", ".crystalfly", "instances", "race", "local-low");
        await test.WriteAsync(selected, "user1.dat", "slot-1");
        await test.WriteAsync(selected, "user3.dat", "slot-3");
        await test.WriteAsync(selected, "user1_1.4.3.2.dat", "version-backup");
        await test.WriteAsync(selected, "archive", "user2.dat", "nested-backup");
        await test.WriteAsync(selected, "user5.dat", "unsupported-slot");
        await test.WriteAsync(other, "user2.dat", "other-instance");
        var service = CreateService(storage);

        var slots = await service.ListSaveSlotsAsync("practice", snapshotId: null);

        Assert.Equal(["user1.dat", "user3.dat"], slots);
    }

    [Theory]
    [InlineData("user1_1.4.3.2.dat")]
    [InlineData("archive/user2.dat")]
    [InlineData("user5.dat")]
    public async Task Save_editor_operations_reject_non_slot_paths(string relativePath)
    {
        using var test = new TestDirectory();
        var storage = test.CreateDirectory("version", ".crystalfly");
        test.CreateDirectory("version", ".crystalfly", "instances", "practice", "local-low");
        var service = CreateService(storage);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.DecryptSaveAsync("practice", snapshotId: null, relativePath));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.UpdateSaveAsync("practice", snapshotId: null, relativePath, "{}"));
    }

    [Fact]
    public async Task UpdateSave_rolls_back_snapshot_data_when_metadata_write_fails()
    {
        using var test = new TestDirectory();
        var storage = test.CreateDirectory("storage");
        var instance = test.CreateDirectory("storage", "instances", "practice", "local-low");
        await Crystalfly.Core.Saves.SaveFileCodec.EncryptAsync(Path.Combine(instance, "user1.dat"), "{\"health\":5}");
        var service = CreateService(storage);
        var snapshot = await service.CreateAsync("practice", "Before edit");
        var metadataPath = Path.Combine(Path.GetDirectoryName(snapshot.SnapshotPath)!, "snapshot.json");
        using (var lockedMetadata = new FileStream(metadataPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await Assert.ThrowsAnyAsync<IOException>(() =>
                service.UpdateSaveAsync("practice", snapshot.Id, "user1.dat", "{\"health\":9}"));
        }

        Assert.Equal("{\"health\":5}", await service.DecryptSaveAsync("practice", snapshot.Id, "user1.dat"));
        Assert.Equal(snapshot, Assert.Single(await service.ListAsync("practice")));
        await service.RestoreAsync("practice", snapshot.Id);
    }

    [Fact]
    public async Task UpdateSave_rejects_linked_slot_without_overwriting_external_file()
    {
        using var test = new TestDirectory();
        var storage = test.CreateDirectory("storage");
        var instance = test.CreateDirectory("storage", "instances", "practice", "local-low");
        var outside = test.CreateDirectory("outside");
        var externalFile = Path.Combine(outside, "user1.dat");
        await File.WriteAllTextAsync(externalFile, "external-save");
        File.CreateSymbolicLink(Path.Combine(instance, "user1.dat"), externalFile);

        await Assert.ThrowsAsync<IOException>(() =>
            CreateService(storage).UpdateSaveAsync("practice", null, "user1.dat", "{}"));

        Assert.Equal("external-save", await File.ReadAllTextAsync(externalFile));
    }

    [Fact]
    public async Task UpdateSave_commits_snapshot_data_and_matching_hash_together()
    {
        using var test = new TestDirectory();
        var storage = test.CreateDirectory("storage");
        var instance = test.CreateDirectory("storage", "instances", "practice", "local-low");
        await Crystalfly.Core.Saves.SaveFileCodec.EncryptAsync(Path.Combine(instance, "user1.dat"), "{\"health\":5}");
        await test.WriteAsync(instance, "user2.dat", "untouched");
        var service = CreateService(storage);
        var snapshot = await service.CreateAsync("practice", "Editable");

        await service.UpdateSaveAsync("practice", snapshot.Id, "user1.dat", "{\"health\":9}");
        await service.RestoreAsync("practice", snapshot.Id);

        Assert.Equal("{\"health\":9}", await service.DecryptSaveAsync("practice", null, "user1.dat"));
        Assert.Equal("untouched", await File.ReadAllTextAsync(Path.Combine(instance, "user2.dat")));
        Assert.NotEqual(snapshot.Sha256, Assert.Single(await service.ListAsync("practice")).Sha256);
    }

    private static NamedSnapshotService CreateService(string storage) => new(
        storage,
        UniqueMutexName(),
        new StubProcessProbe(isRunning: false));

    private static string UniqueMutexName() => $"Crystalfly.Tests.{Guid.NewGuid():N}";

    private sealed class StubProcessProbe(bool isRunning) : IHollowKnightProcessProbe
    {
        public bool IsRunning() => isRunning;
    }

    private sealed class TestDirectory : IDisposable
    {
        private readonly string root = Path.Combine(
            Path.GetTempPath(), "Crystalfly.Tests", Guid.NewGuid().ToString("N"));

        public string CreateDirectory(params string[] parts)
        {
            var path = parts.Aggregate(root, Path.Combine);
            Directory.CreateDirectory(path);
            return path;
        }

        public async Task WriteAsync(string directory, params string[] pathAndContent)
        {
            var content = pathAndContent[^1];
            var path = pathAndContent[..^1].Aggregate(directory, Path.Combine);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, content);
        }

        public void Dispose()
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
