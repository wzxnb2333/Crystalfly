using System.Security.Cryptography;
using Crystalfly.Core.Models;
using Crystalfly.Core.Runtime;
using Crystalfly.Core.Saves;
using Crystalfly.Core.Serialization;
using Crystalfly.Core.Snapshots;
using Crystalfly.Core.Transactions;

namespace Crystalfly.Core.Tests.Snapshots;

public sealed class SaveRecoveryOrderingTests : IDisposable
{
    private const string Original = """{"playerData":{"version":"1.5.78","MPCharge":5}}""";
    private const string Imported = """{"playerData":{"version":"1.5.78","MPCharge":8}}""";
    private readonly string root = Directory.CreateTempSubdirectory("Crystalfly.SaveRecovery.").FullName;
    private string Live => Path.Combine(root, "instances/practice/local-low");
    private NamedSnapshotService Service => new(root, $"Crystalfly.SaveRecovery.{Guid.NewGuid():N}", new Idle());

    [Fact]
    public async Task Create_recovers_missing_slot_before_capturing_snapshot()
    {
        await InterruptDeletionAsync(Live);

        var snapshot = await Service.CreateAsync("practice", "After interruption");

        Assert.Equal(Original, await Service.DecryptSaveAsync("practice", snapshot.Id, "user2.dat"));
    }

    [Fact]
    public async Task Restore_plans_removals_after_recovery_recreates_a_later_slot()
    {
        Directory.CreateDirectory(Live);
        await SaveFileCodec.EncryptAsync(Path.Combine(Live, "user1.dat"), Original);
        var snapshot = await Service.CreateAsync("practice", "Only slot one");
        await InterruptDeletionAsync(Live);

        await Service.RestoreAsync("practice", snapshot.Id);

        Assert.Equal(["user1.dat"], await Service.ListSaveSlotsAsync("practice", null));
    }

    [Fact]
    public async Task Import_backs_up_recovered_bytes_instead_of_the_interrupted_state()
    {
        await InterruptDeletionAsync(Live);
        var input = Path.Combine(root, "input.dat");
        await SaveFileCodec.EncryptAsync(input, Imported);

        await Service.ImportSaveAsync("practice", "user2.dat", input, "1.5.78");

        Assert.Equal(Imported, await Service.DecryptSaveAsync("practice", null, "user2.dat"));
        var backup = Assert.Single(Directory.GetFiles(Path.Combine(root, "instances/practice/save-edit-backups")));
        Assert.Equal(Original, await SaveFileCodec.DecryptAsync(backup));
    }

    [Fact]
    public async Task Delete_recovers_a_pending_snapshot_edit_before_removing_its_target()
    {
        Directory.CreateDirectory(Live);
        await SaveFileCodec.EncryptAsync(Path.Combine(Live, "user2.dat"), Original);
        var snapshot = await Service.CreateAsync("practice", "Delete me");
        await InterruptDeletionAsync(Path.GetDirectoryName(snapshot.SnapshotPath)!, snapshotEdit: true);

        await Service.DeleteAsync("practice", snapshot.Id);

        Assert.Empty(await FileTransaction.RecoverPendingAsync(Path.Combine(root, "transactions")));
        Assert.False(Directory.Exists(snapshot.SnapshotPath));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Import_cannot_displace_new_progress_after_staging(bool wasEmpty)
    {
        var staging = Directory.CreateDirectory(Path.Combine(root, "staging")).FullName;
        var journals = Path.Combine(root, "transactions");
        Directory.CreateDirectory(Live);
        await SaveFileCodec.EncryptAsync(Path.Combine(staging, "user1.dat"), Imported);
        const string synced = """{"playerData":{"version":"1.5.78","MPCharge":20}}""";
        await SaveFileCodec.EncryptAsync(Path.Combine(Live, "user1.dat"), synced);

        await Assert.ThrowsAsync<SaveChangedException>(() => FileTransaction.ApplySaveImportAsync(
            staging, Live, journals, "user1.dat", wasEmpty ? null : Hash(Original), Hash(Imported), default));

        Assert.Equal(synced, await Service.DecryptSaveAsync("practice", null, "user1.dat"));
        Assert.Empty(Directory.EnumerateFileSystemEntries(journals));
    }

    [Fact]
    public async Task Import_rejects_mismatched_staging_before_discarding_restore_point()
    {
        var staging = Directory.CreateDirectory(Path.Combine(root, "staging")).FullName;
        var journals = Path.Combine(root, "transactions");
        Directory.CreateDirectory(Live);
        await File.WriteAllTextAsync(Path.Combine(staging, "user1.dat"), "incomplete");
        await SaveFileCodec.EncryptAsync(Path.Combine(Live, "user1.dat"), Original);

        await Assert.ThrowsAsync<InvalidDataException>(() => FileTransaction.ApplySaveImportAsync(
            staging, Live, journals, "user1.dat", Hash(Original), Hash(Imported), default));

        Assert.Equal(Original, await Service.DecryptSaveAsync("practice", null, "user1.dat"));
        Assert.Empty(Directory.EnumerateFileSystemEntries(journals));
    }

    private static string Hash(string json) => Convert.ToHexString(SHA256.HashData(SaveFileCodec.Encrypt(json)));

    private async Task InterruptDeletionAsync(string target, bool snapshotEdit = false)
    {
        Directory.CreateDirectory(target);
        var slot = snapshotEdit ? "data/user2.dat" : "user2.dat";
        var original = Path.Combine(target, slot);
        await SaveFileCodec.EncryptAsync(original, Original);
        var journal = Path.Combine(root, "transactions/interrupted");
        var backup = Path.Combine(journal, "backup", slot);
        Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
        File.Move(original, backup);
        var hash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(backup)));
        await AtomicJsonStore.WriteAsync(Path.Combine(journal, "journal.json"), new TransactionJournal
        {
            Id = "interrupted", Operation = snapshotEdit ? "edit-save" : "restore-named-snapshot", State = TransactionState.Applying,
            RootPath = target, RestorePointPath = journal,
            Changes = [new TransactionFileChange
            {
                RelativePath = slot, BackupRelativePath = "backup/" + slot, IsDeletion = !snapshotEdit, MovedOriginal = snapshotEdit,
                OriginalSha256 = hash, AppliedSha256 = hash
            }]
        });
    }

    public void Dispose() => Directory.Delete(root, recursive: true);
    private sealed class Idle : IHollowKnightProcessProbe { public bool IsRunning() => false; }
}
