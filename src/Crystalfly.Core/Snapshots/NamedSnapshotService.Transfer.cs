using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Crystalfly.Core.Models;
using Crystalfly.Core.Runtime;
using Crystalfly.Core.Saves;
using Crystalfly.Core.LocalLow;
using Crystalfly.Core.Transactions;

namespace Crystalfly.Core.Snapshots;

public sealed record SaveImportPreview(string InstanceId, string Slot, string SourceSha256, string? TargetSha256,
    bool NeedsVersionWarning);

public sealed partial class NamedSnapshotService
{
    public async Task<SaveImportPreview> PreviewImportAsync(string instanceId, string slot, string source,
        string? targetVersion, CancellationToken token = default)
    {
        ValidateSegment(instanceId, nameof(instanceId));
        ValidateEditableSaveSlot(slot);
        var target = ResolveUnderBase(GetInstanceLocalLowPath(instanceId), slot);
        var (bytes, json) = await ReadImportAsync(source, token);
        return new(instanceId, slot, Convert.ToHexString(SHA256.HashData(bytes)),
            await ExistingSaveHashAsync(target, token), NeedsVersionWarning(json, targetVersion));
    }

    private static async Task<string?> ExistingSaveHashAsync(string path, CancellationToken token)
    {
        try
        {
            await using var stream = File.OpenRead(path);
            return Convert.ToHexString(await SHA256.HashDataAsync(stream, token));
        }
        catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    public async Task<bool> ImportNeedsVersionWarningAsync(string source, string? targetVersion, CancellationToken token = default)
    {
        var (_, json) = await ReadImportAsync(source, token);
        return NeedsVersionWarning(json, targetVersion);
    }

    private static bool NeedsVersionWarning(string json, string? targetVersion)
    {
        var player = JsonNode.Parse(json)?["playerData"];
        var sourceVersion = player?["version"] is JsonValue value && value.TryGetValue<string>(out var version) ? version : null;
        var target = targetVersion?.Replace("silksong-", "", StringComparison.Ordinal);
        return !Version.TryParse(sourceVersion, out var from) || !Version.TryParse(target, out var to) || from > to;
    }

    private async Task<(byte[] Bytes, string Json)> ReadImportAsync(string source, CancellationToken token)
    {
        if (new FileInfo(source).Length > 64 * 1024 * 1024) throw new InvalidDataException("Save exceeds size limit.");
        var bytes = await File.ReadAllBytesAsync(source, token);
        var json = SaveFileCodec.Decrypt(bytes);
        var root = JsonNode.Parse(json) ?? throw new InvalidDataException("Empty save.");
        var player = root["playerData"] as JsonObject ?? throw new InvalidDataException("Missing playerData.");
        var detected = player.ContainsKey("silk") || player.ContainsKey("CurrentCrestID") ? GameId.Silksong
            : player.ContainsKey("MPCharge") || player.ContainsKey("nailDamage") ? GameId.HollowKnight : (GameId?)null;
        if (detected != gameId) throw new InvalidDataException("Save game identity is unknown or differs from the target.");
        if (!bytes.AsSpan().SequenceEqual(SaveFileCodec.Encrypt(json))
            || !JsonNode.DeepEquals(root, JsonNode.Parse(SaveGameEditor.Rebuild(json, SaveGameEditor.Flatten(json)))))
            throw new InvalidDataException("Save cannot round-trip safely.");
        return (bytes, json);
    }

    public async Task ImportSaveAsync(string instanceId, string slot, string source, string? targetVersion,
        bool acceptVersionRisk = false, CancellationToken token = default, SaveImportPreview? preview = null)
    {
        ValidateSegment(instanceId, nameof(instanceId));
        ValidateEditableSaveSlot(slot);
        using var guard = HollowKnightProcessGuard.Acquire(mutexName, processProbe);
        var transactions = await RecoverTransactionsAsync(token);
        var (bytes, json) = await ReadImportAsync(source, token);
        var destination = GetInstanceLocalLowPath(instanceId);
        var target = ResolveUnderBase(destination, slot);
        var sourceHash = Convert.ToHexString(SHA256.HashData(bytes));
        var targetHash = await ExistingSaveHashAsync(target, token);
        var warning = NeedsVersionWarning(json, targetVersion);
        if (preview is not null && preview != new SaveImportPreview(instanceId, slot, sourceHash, targetHash, warning))
            throw new SaveChangedException();
        if (!acceptVersionRisk && warning)
            throw new InvalidOperationException("Acknowledge importing a newer or unknown save version first.");
        if (targetHash is not null)
        {
            var backupRoot = ResolveUnderBase(storagePath, $"instances/{instanceId}/save-edit-backups");
            Directory.CreateDirectory(backupRoot);
            var backup = Path.Combine(backupRoot, $"{DateTime.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid():N}-{Path.GetFileName(target)}");
            File.Copy(target, backup);
            if (await ExistingSaveHashAsync(backup, token) != targetHash) throw new SaveChangedException();
        }
        var staging = ResolveUnderBase(transactions, $".save-import-{Guid.NewGuid():N}");
        try
        {
            var stagedSave = ResolveUnderBase(staging, slot);
            Directory.CreateDirectory(Path.GetDirectoryName(stagedSave)!);
            await File.WriteAllBytesAsync(stagedSave, bytes, token);
            if (await SaveFileCodec.DecryptAsync(stagedSave, token) != json)
                throw new InvalidDataException("Save verification failed.");
            // Verify the approved bytes inside the transaction, before its rollback journal is retired.
            await FileTransaction.ApplySaveImportAsync(staging, destination, transactions, slot, targetHash, sourceHash, token);
        }
        finally { LocalLowDirectory.DeleteIfExists(staging); }
    }

    public async Task ExportSaveAsync(string instanceId, string? snapshotId, string slot, string destination, CancellationToken token = default,
        string? editedJson = null)
    {
        ValidateSegment(instanceId, nameof(instanceId));
        if (snapshotId is not null) ValidateSegment(snapshotId, nameof(snapshotId));
        ValidateEditableSaveSlot(slot);
        using var guard = HollowKnightProcessGuard.Acquire(mutexName, processProbe);
        var source = ResolveUnderBase(snapshotId is null ? GetInstanceLocalLowPath(instanceId) : Path.Combine(GetSnapshotsRoot(instanceId), snapshotId, "data"), slot);
        var target = Path.GetFullPath(destination);
        Crystalfly.Core.Instances.InstanceDirectory.RejectReparseAncestors(target);
        var managedInstances = Path.Combine(storagePath, "instances") + Path.DirectorySeparatorChar;
        if (target.StartsWith(managedInstances, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Choose an export file outside managed instances and snapshots.");
        var temporary = target + $".{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
            {
                if (editedJson is null)
                {
                    await using var input = File.OpenRead(source);
                    await input.CopyToAsync(output, token);
                }
                else
                {
                    _ = SaveGameEditor.Flatten(editedJson);
                    await output.WriteAsync(SaveFileCodec.Encrypt(editedJson), token);
                }
            }
            File.Move(temporary, target, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }
}
