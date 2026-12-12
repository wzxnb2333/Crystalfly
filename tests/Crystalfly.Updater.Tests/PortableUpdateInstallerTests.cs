using System.IO.Compression;

namespace Crystalfly.Updater.Tests;

public sealed class PortableUpdateInstallerTests : IDisposable
{
    private readonly string testRoot = Path.Combine(
        Path.GetTempPath(),
        "Crystalfly.Updater.Tests",
        Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task ApplyAsync_replaces_program_files_and_preserves_Data()
    {
        string target = CreateTarget();
        // Establish ownership rather than treating any random DLL as a previous release.
        await InstallHealthyAsync(target, ("Crystalfly.App.exe", "old"), ("portable.flag", ""),
            ("obsolete.dll", "obsolete"));
        Directory.CreateDirectory(Path.Combine(target, "Data"));
        File.WriteAllText(Path.Combine(target, "Data", "settings.json"), "user-settings");
        string asset = CreateZip(
            ("Crystalfly.App.exe", "new"),
            ("portable.flag", string.Empty),
            ("lib/runtime.dll", "runtime"),
            ("Data/settings.json", "package-default"));

        PortableUpdateOperation operation = await PortableUpdateInstaller.ApplyAsync(asset, target, CancellationToken.None);

        Assert.Equal("new", File.ReadAllText(Path.Combine(target, "Crystalfly.App.exe")));
        Assert.Equal("runtime", File.ReadAllText(Path.Combine(target, "lib", "runtime.dll")));
        Assert.False(File.Exists(Path.Combine(target, "obsolete.dll")));
        Assert.Equal("user-settings", File.ReadAllText(Path.Combine(target, "Data", "settings.json")));
        File.WriteAllText(operation.HealthFilePath, "healthy");
        await PortableUpdateInstaller.CompleteAsync(operation, CancellationToken.None);
        AssertNoWorkingDirectories();
    }

    [Theory]
    [InlineData("../escaped.txt")]
    [InlineData("folder/../../escaped.txt")]
    [InlineData("C:/escaped.txt")]
    public async Task ApplyAsync_rejects_zip_path_traversal_without_changing_target(string entryName)
    {
        string target = CreateTarget();
        File.WriteAllText(Path.Combine(target, "Crystalfly.App.exe"), "old");
        string asset = CreateZip((entryName, "bad"), ("Crystalfly.App.exe", "new"), ("portable.flag", string.Empty));

        InvalidDataException exception = await Assert.ThrowsAsync<InvalidDataException>(() =>
            PortableUpdateInstaller.ApplyAsync(asset, target, CancellationToken.None));

        Assert.Contains("unsafe", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("old", File.ReadAllText(Path.Combine(target, "Crystalfly.App.exe")));
        Assert.False(File.Exists(Path.Combine(testRoot, "escaped.txt")));
        AssertNoWorkingDirectories();
    }

    [Fact]
    public async Task ApplyAsync_rejects_zip_symbolic_link_entry()
    {
        string target = CreateTarget();
        File.WriteAllText(Path.Combine(target, "Crystalfly.App.exe"), "old");
        string asset = Path.Combine(testRoot, "release.zip");
        using (FileStream stream = File.Create(asset))
        using (ZipArchive archive = new(stream, ZipArchiveMode.Create))
        {
            ZipArchiveEntry entry = archive.CreateEntry("link");
            entry.ExternalAttributes = unchecked((int)0xA1FF0000);
            using StreamWriter writer = new(entry.Open());
            writer.Write("outside");
        }

        InvalidDataException exception = await Assert.ThrowsAsync<InvalidDataException>(() =>
            PortableUpdateInstaller.ApplyAsync(asset, target, CancellationToken.None));

        Assert.Contains("reparse", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("old", File.ReadAllText(Path.Combine(target, "Crystalfly.App.exe")));
        AssertNoWorkingDirectories();
    }

    [Fact]
    public async Task ApplyAsync_rejects_reparse_point_target()
    {
        Directory.CreateDirectory(testRoot);
        string realTarget = Path.Combine(testRoot, "real-target");
        Directory.CreateDirectory(realTarget);
        string targetLink = Path.Combine(testRoot, "target-link");
        Directory.CreateSymbolicLink(targetLink, realTarget);
        string asset = CreateZip(("Crystalfly.App.exe", "new"), ("portable.flag", string.Empty));

        IOException exception = await Assert.ThrowsAsync<IOException>(() =>
            PortableUpdateInstaller.ApplyAsync(asset, targetLink, CancellationToken.None));

        Assert.Contains("reparse", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(Directory.EnumerateFileSystemEntries(realTarget));
        Directory.Delete(targetLink);
    }

    [Fact]
    public async Task ApplyAsync_rolls_back_when_backup_move_fails()
    {
        string target = CreateTarget();
        string movablePath = Path.Combine(target, "a-movable.dll");
        string lockedPath = Path.Combine(target, "z-locked.dll");
        File.WriteAllText(movablePath, "movable-old");
        File.WriteAllText(lockedPath, "locked-old");
        string asset = CreateZip(("Crystalfly.App.exe", "new"), ("portable.flag", string.Empty),
            ("a-movable.dll", "movable-new"), ("z-locked.dll", "locked-new"));
        using FileStream lockStream = new(lockedPath, FileMode.Open, FileAccess.Read, FileShare.Read);

        await Assert.ThrowsAsync<IOException>(() =>
            PortableUpdateInstaller.ApplyAsync(asset, target, CancellationToken.None, (source, destination) =>
            {
                // Linux does not enforce FileShare.Read on rename; simulate the same failure there.
                if (!OperatingSystem.IsWindows() && source == lockedPath)
                    throw new IOException("Simulated sharing violation.");
                File.Move(source, destination);
            }));

        Assert.Equal("movable-old", File.ReadAllText(movablePath));
        Assert.Equal("locked-old", File.ReadAllText(lockedPath));
        Assert.False(File.Exists(Path.Combine(target, "Crystalfly.App.exe")));
        AssertNoWorkingDirectories();
    }

    [Fact]
    public async Task ApplyAsync_rejects_package_without_program_files()
    {
        string target = CreateTarget();
        File.WriteAllText(Path.Combine(target, "Crystalfly.App.exe"), "old");
        string asset = CreateZip(("Data/settings.json", "default"));

        InvalidDataException exception = await Assert.ThrowsAsync<InvalidDataException>(() =>
            PortableUpdateInstaller.ApplyAsync(asset, target, CancellationToken.None));

        Assert.Contains("program file", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("old", File.ReadAllText(Path.Combine(target, "Crystalfly.App.exe")));
        AssertNoWorkingDirectories();
    }

    [Fact]
    public async Task ApplyAsync_rejects_package_without_portable_marker_without_changing_target()
    {
        string target = CreateTarget();
        File.WriteAllText(Path.Combine(target, "Crystalfly.App.exe"), "old");
        string asset = CreateZip(("Crystalfly.App.exe", "new"));

        InvalidDataException exception = await Assert.ThrowsAsync<InvalidDataException>(() =>
            PortableUpdateInstaller.ApplyAsync(asset, target, CancellationToken.None));

        Assert.Contains("portable.flag", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("old", File.ReadAllText(Path.Combine(target, "Crystalfly.App.exe")));
        AssertNoWorkingDirectories();
    }

    [Fact]
    public async Task ApplyAsync_rolls_back_old_program_when_installation_move_fails()
    {
        string target = CreateTarget();
        File.WriteAllText(Path.Combine(target, "Crystalfly.App.exe"), "old");
        File.WriteAllText(Path.Combine(target, "portable.flag"), string.Empty);
        string asset = CreateZip(("Crystalfly.App.exe", "new"), ("portable.flag", string.Empty));
        var moves = 0;

        await Assert.ThrowsAsync<IOException>(() => PortableUpdateInstaller.ApplyAsync(
            asset,
            target,
            CancellationToken.None,
            (source, destination) =>
            {
                moves++;
                if (moves == 3)
                {
                    throw new IOException("simulated install failure");
                }
                File.Move(source, destination);
            }));

        Assert.Equal("old", File.ReadAllText(Path.Combine(target, "Crystalfly.App.exe")));
        Assert.True(File.Exists(Path.Combine(target, "portable.flag")));
        AssertNoRecoveryDirectories();
    }

    [Fact]
    public async Task RecoverAsync_restores_backup_left_by_interrupted_update()
    {
        string target = CreateTarget();
        File.WriteAllText(Path.Combine(target, "Crystalfly.App.exe"), "partial-new");
        File.WriteAllText(Path.Combine(target, "portable.flag"), string.Empty);
        File.WriteAllText(Path.Combine(target, "new-runtime.dll"), "partial-new");
        PortableUpdateOperation operation = CreateInterruptedOperation(target);

        await PortableUpdateInstaller.RecoverAsync(target, CancellationToken.None);

        Assert.Equal("old", File.ReadAllText(Path.Combine(target, "Crystalfly.App.exe")));
        Assert.Equal("old-marker", File.ReadAllText(Path.Combine(target, "portable.flag")));
        Assert.False(File.Exists(Path.Combine(target, "new-runtime.dll")));
        Assert.False(Directory.Exists(operation.RecoveryDirectory));
    }

    [Fact]
    public async Task RecoverAsync_keeps_untouched_originals_when_interrupted_before_first_move()
    {
        string target = CreateTarget();
        File.WriteAllText(Path.Combine(target, "Crystalfly.App.exe"), "old");
        File.WriteAllText(Path.Combine(target, "portable.flag"), "old-marker");
        PortableUpdateOperation operation = CreateOperation(
            target,
            ["Crystalfly.App.exe", "portable.flag"]);

        await PortableUpdateInstaller.RecoverAsync(target, CancellationToken.None);

        Assert.Equal("old", File.ReadAllText(Path.Combine(target, "Crystalfly.App.exe")));
        Assert.Equal("old-marker", File.ReadAllText(Path.Combine(target, "portable.flag")));
        Assert.False(Directory.Exists(operation.RecoveryDirectory));
    }

    [Fact]
    public async Task RecoverAsync_removes_partial_new_files_when_original_inventory_was_empty()
    {
        string target = CreateTarget();
        Directory.CreateDirectory(Path.Combine(target, "Data"));
        PortableUpdateOperation operation = CreateOperation(target, []);
        File.WriteAllText(Path.Combine(target, "Crystalfly.App.exe"), "partial-new");
        File.WriteAllText(Path.Combine(target, "portable.flag"), string.Empty);

        await PortableUpdateInstaller.RecoverAsync(target, CancellationToken.None);

        Assert.False(File.Exists(Path.Combine(target, "Crystalfly.App.exe")));
        Assert.False(File.Exists(Path.Combine(target, "portable.flag")));
        Assert.True(Directory.Exists(Path.Combine(target, "Data")));
        Assert.False(Directory.Exists(operation.RecoveryDirectory));
    }

    [Fact]
    public async Task CompleteAsync_removes_backup_only_after_health_handshake()
    {
        string target = CreateTarget();
        File.WriteAllText(Path.Combine(target, "Crystalfly.App.exe"), "old");
        File.WriteAllText(Path.Combine(target, "portable.flag"), string.Empty);
        string asset = CreateZip(("Crystalfly.App.exe", "new"), ("portable.flag", string.Empty));

        PortableUpdateOperation operation = await PortableUpdateInstaller.ApplyAsync(asset, target, CancellationToken.None);

        Assert.True(Directory.Exists(operation.RecoveryDirectory));
        Assert.True(File.Exists(operation.OperationLogPath));
        File.WriteAllText(operation.HealthFilePath, "healthy");
        await PortableUpdateInstaller.CompleteAsync(operation, CancellationToken.None);

        Assert.False(Directory.Exists(operation.RecoveryDirectory));
    }

    [Fact]
    public async Task RecoverAsync_keeps_healthy_new_version_when_cleanup_was_interrupted()
    {
        string target = CreateTarget();
        File.WriteAllText(Path.Combine(target, "Crystalfly.App.exe"), "healthy-new");
        File.WriteAllText(Path.Combine(target, "portable.flag"), string.Empty);
        PortableUpdateOperation operation = CreateInterruptedOperation(target);
        File.WriteAllText(operation.HealthFilePath, "healthy");

        await PortableUpdateInstaller.RecoverAsync(target, CancellationToken.None);

        Assert.Equal("healthy-new", File.ReadAllText(Path.Combine(target, "Crystalfly.App.exe")));
        Assert.True(File.Exists(Path.Combine(target, "portable.flag")));
        Assert.False(Directory.Exists(operation.RecoveryDirectory));
    }

    [Fact]
    public async Task RecoverAsync_leaves_sibling_installation_recovery_untouched()
    {
        string target = CreateTarget();
        string sibling = Path.Combine(testRoot, "sibling");
        Directory.CreateDirectory(sibling);
        File.WriteAllText(Path.Combine(sibling, "Crystalfly.App.exe"), "sibling-new");
        PortableUpdateOperation siblingOperation = CreateInterruptedOperation(sibling);
        PortableUpdateOperation operation = CreateInterruptedOperation(target);

        await PortableUpdateInstaller.RecoverAsync(target, CancellationToken.None);

        Assert.Equal("old", File.ReadAllText(Path.Combine(target, "Crystalfly.App.exe")));
        Assert.False(Directory.Exists(operation.RecoveryDirectory));
        Assert.Equal("sibling-new", File.ReadAllText(Path.Combine(sibling, "Crystalfly.App.exe")));
        Assert.True(File.Exists(siblingOperation.OperationLogPath));
        Assert.Equal("old", File.ReadAllText(Path.Combine(siblingOperation.BackupDirectory, "Crystalfly.App.exe")));
    }

    [Fact]
    public async Task RecoverAsync_does_not_treat_backed_up_program_files_as_operation_logs()
    {
        string target = CreateTarget();
        PortableUpdateOperation operation = CreateInterruptedOperation(target);
        File.WriteAllText(Path.Combine(operation.BackupDirectory, "operation.json"), "program-data");

        await PortableUpdateInstaller.RecoverAsync(target, CancellationToken.None);

        Assert.Equal("program-data", File.ReadAllText(Path.Combine(target, "operation.json")));
        Assert.Equal("old", File.ReadAllText(Path.Combine(target, "Crystalfly.App.exe")));
        Assert.False(Directory.Exists(operation.RecoveryDirectory));
    }

    [Fact]
    public async Task ApplyAsync_rejects_reparse_point_recovery_root_before_writing()
    {
        string target = CreateTarget();
        File.WriteAllText(Path.Combine(target, "Crystalfly.App.exe"), "old");
        string outside = Path.Combine(testRoot, "outside");
        Directory.CreateDirectory(outside);
        string recoveryRoot = Path.Combine(testRoot, ".crystalfly-update-recovery");
        Directory.CreateSymbolicLink(recoveryRoot, outside);
        string asset = CreateZip(("Crystalfly.App.exe", "new"), ("portable.flag", string.Empty));

        try
        {
            await Assert.ThrowsAsync<IOException>(() =>
                PortableUpdateInstaller.ApplyAsync(asset, target, CancellationToken.None));

            Assert.Equal("old", File.ReadAllText(Path.Combine(target, "Crystalfly.App.exe")));
            Assert.Empty(Directory.EnumerateFileSystemEntries(outside));
        }
        finally
        {
            if (Directory.Exists(recoveryRoot)
                && (File.GetAttributes(recoveryRoot) & FileAttributes.ReparsePoint) != 0)
                Directory.Delete(recoveryRoot);
        }
    }

    [Fact]
    public async Task RecoverAsync_rejects_reparse_point_backup_before_moving_external_files()
    {
        string target = CreateTarget();
        File.WriteAllText(Path.Combine(target, "Crystalfly.App.exe"), "current");
        PortableUpdateOperation operation = CreateOperation(target, ["Crystalfly.App.exe"]);
        Directory.Delete(operation.BackupDirectory);
        string outside = Path.Combine(testRoot, "outside");
        Directory.CreateDirectory(outside);
        string outsideFile = Path.Combine(outside, "Crystalfly.App.exe");
        File.WriteAllText(outsideFile, "external");
        Directory.CreateSymbolicLink(operation.BackupDirectory, outside);

        try
        {
            await Assert.ThrowsAsync<IOException>(() =>
                PortableUpdateInstaller.RecoverAsync(target, CancellationToken.None));

            Assert.Equal("current", File.ReadAllText(Path.Combine(target, "Crystalfly.App.exe")));
            Assert.Equal("external", File.ReadAllText(outsideFile));
            Assert.True(File.Exists(operation.OperationLogPath));
        }
        finally
        {
            if (Directory.Exists(operation.BackupDirectory))
                Directory.Delete(operation.BackupDirectory);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Portable_update_never_takes_ownership_of_personal_files_or_nested_libraries(bool healthy)
    {
        string target = CreateTarget();
        string[] personal =
        [
            "Games/.crystalfly/instances/alpha/local-low/user1.dat",
            "Games/HollowKnight/hollow_knight.exe",
            "splits/practice.lss",
            "my-record.lss",
            "extra.dll",
            "lib/notes.txt",
            "Data/settings.json"
        ];
        foreach (var entry in personal)
        {
            var path = Path.Combine(target, entry);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, entry);
        }
        await InstallHealthyAsync(target, ("Crystalfly.App.exe", "old"), ("portable.flag", ""),
            ("lib/runtime.dll", "old-runtime"));
        var asset = CreateZip(("Crystalfly.App.exe", "new"), ("portable.flag", string.Empty),
            ("lib/runtime.dll", "new-runtime"), ("lib/sub/new.dll", "new"));
        var operation = await PortableUpdateInstaller.ApplyAsync(asset, target, CancellationToken.None);

        Assert.All(personal, name => Assert.Equal(name, File.ReadAllText(Path.Combine(target, name))));
        File.WriteAllText(Path.Combine(target, "lib/sub/later.lss"), "created-after-apply");
        if (healthy)
        {
            File.WriteAllText(operation.HealthFilePath, "healthy");
            await PortableUpdateInstaller.CompleteAsync(operation, CancellationToken.None);
        }
        else
        {
            await PortableUpdateInstaller.RecoverAsync(target, CancellationToken.None);
        }

        Assert.All(personal, name => Assert.Equal(name, File.ReadAllText(Path.Combine(target, name))));
        Assert.Equal("created-after-apply", File.ReadAllText(Path.Combine(target, "lib/sub/later.lss")));
        Assert.Equal(healthy ? "new" : "old", File.ReadAllText(Path.Combine(target, "Crystalfly.App.exe")));
        Assert.Equal(healthy ? "new-runtime" : "old-runtime", File.ReadAllText(Path.Combine(target, "lib/runtime.dll")));
        Assert.Equal(healthy, File.Exists(Path.Combine(target, "lib/sub/new.dll")));
        AssertNoRecoveryDirectories();
    }

    [Fact]
    public async Task Recovery_keeps_changed_replacement_and_original_backup_for_manual_resolution()
    {
        var target = CreateTarget();
        var exe = Path.Combine(target, "Crystalfly.App.exe");
        File.WriteAllText(exe, "old");
        var operation = await PortableUpdateInstaller.ApplyAsync(
            CreateZip(("Crystalfly.App.exe", "new"), ("portable.flag", string.Empty)), target, CancellationToken.None);
        File.WriteAllText(exe, "manual-repair");

        await Assert.ThrowsAnyAsync<IOException>(() => PortableUpdateInstaller.RecoverAsync(target, CancellationToken.None));
        Assert.Equal("manual-repair", File.ReadAllText(exe));
        Assert.Equal("old", File.ReadAllText(Path.Combine(operation.BackupDirectory, "Crystalfly.App.exe")));
        Assert.True(File.Exists(operation.OperationLogPath));
    }

    [Fact]
    public async Task Update_does_not_overwrite_a_modified_or_unowned_file_on_a_later_release()
    {
        var target = CreateTarget();
        await InstallHealthyAsync(target, ("Crystalfly.App.exe", "v1"), ("portable.flag", ""),
            ("unchanged.dll", "managed"), ("retired.dll", "original"));
        File.WriteAllText(Path.Combine(target, "retired.dll"), "personal version");
        File.WriteAllText(Path.Combine(target, "personal.txt"), "personal");
        var newRelease = CreateZip(("Crystalfly.App.exe", "v2"), ("portable.flag", ""),
            ("personal.txt", "release"));

        await Assert.ThrowsAnyAsync<IOException>(() =>
            PortableUpdateInstaller.ApplyAsync(newRelease, target, CancellationToken.None));
        Assert.Equal("v1", File.ReadAllText(Path.Combine(target, "Crystalfly.App.exe")));
        Assert.Equal("personal", File.ReadAllText(Path.Combine(target, "personal.txt")));
        await InstallHealthyAsync(target, ("Crystalfly.App.exe", "v2"), ("portable.flag", ""));
        Assert.Equal("personal version", File.ReadAllText(Path.Combine(target, "retired.dll")));
        Assert.False(File.Exists(Path.Combine(target, "unchanged.dll")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Legacy_recovery_preserves_user_data_already_moved_to_a_backup(bool healthy)
    {
        var target = CreateTarget();
        var operation = CreateInterruptedOperation(target);
        string relative = "Games/.crystalfly/instances/1/local-low/user1.dat";
        var save = Path.Combine(operation.BackupDirectory, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(save)!);
        File.WriteAllText(save, "old-save");
        Directory.CreateDirectory(Path.Combine(target, "Games"));
        File.WriteAllText(Path.Combine(target, "Games/recent.lss"), "recent");
        File.WriteAllText(Path.Combine(target, "after-restart.lss"), "custom");
        if (healthy) File.WriteAllText(operation.HealthFilePath, "healthy");

        await PortableUpdateInstaller.RecoverAsync(target, CancellationToken.None);

        Assert.Equal("old-save", File.ReadAllText(Path.Combine(target, relative)));
        Assert.Equal("recent", File.ReadAllText(Path.Combine(target, "Games/recent.lss")));
        Assert.Equal("custom", File.ReadAllText(Path.Combine(target, "after-restart.lss")));
    }

    [Fact]
    public async Task Recovery_restores_prior_release_inventory_and_retires_only_owned_files()
    {
        var target = CreateTarget();
        await InstallHealthyAsync(target, ("Crystalfly.App.exe", "one"), ("portable.flag", ""),
            ("lib/obsolete.dll", "retired"));
        File.WriteAllText(Path.Combine(target, "lib/extra.dll"), "unowned");
        var pending = CreateZip(("Crystalfly.App.exe", "two"), ("portable.flag", ""),
            ("lib/fresh.dll", "fresh"));
        await PortableUpdateInstaller.ApplyAsync(pending, target, CancellationToken.None);
        await PortableUpdateInstaller.RecoverAsync(target, CancellationToken.None);
        Assert.Equal("one", File.ReadAllText(Path.Combine(target, "Crystalfly.App.exe")));
        Assert.Equal("retired", File.ReadAllText(Path.Combine(target, "lib/obsolete.dll")));
        Assert.False(File.Exists(Path.Combine(target, "lib/fresh.dll")));

        await InstallHealthyAsync(target, ("Crystalfly.App.exe", "three"), ("portable.flag", ""));
        Assert.False(File.Exists(Path.Combine(target, "lib/obsolete.dll")));
        Assert.Equal("unowned", File.ReadAllText(Path.Combine(target, "lib/extra.dll")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task First_update_fails_before_publication_if_archive_overlaps_a_user_directory(bool registered)
    {
        var target = CreateTarget();
        Directory.CreateDirectory(Path.Combine(target, registered ? "Games/.crystalfly" : "Games"));
        File.WriteAllText(Path.Combine(target, "Games/runtime.dll"), "game");
        File.WriteAllText(Path.Combine(target, "Crystalfly.App.exe"), "old");
        var asset = CreateZip(("Crystalfly.App.exe", "new"), ("portable.flag", ""),
            ("Games/runtime.dll", "release"));

        await Assert.ThrowsAnyAsync<IOException>(() =>
            PortableUpdateInstaller.ApplyAsync(asset, target, CancellationToken.None));

        Assert.Equal("game", File.ReadAllText(Path.Combine(target, "Games/runtime.dll")));
        Assert.Equal("old", File.ReadAllText(Path.Combine(target, "Crystalfly.App.exe")));
        AssertNoRecoveryDirectories();
    }

    [Fact]
    public async Task A_concurrent_change_during_backup_keeps_the_actual_original_file()
    {
        var target = CreateTarget();
        string exe = Path.Combine(target, "Crystalfly.App.exe");
        File.WriteAllText(exe, "old");
        var asset = CreateZip(("Crystalfly.App.exe", "new"), ("portable.flag", ""));

        await Assert.ThrowsAnyAsync<IOException>(() => PortableUpdateInstaller.ApplyAsync(
            asset, target, CancellationToken.None, (source, destination) =>
            {
                if (source == exe) File.WriteAllText(source, "concurrent-repair");
                File.Move(source, destination);
            }));

        Assert.Equal("concurrent-repair", File.ReadAllText(exe));
        AssertNoRecoveryDirectories();
    }

    private static Task MarkHealthyAsync(PortableUpdateOperation operation)
    {
        File.WriteAllText(operation.HealthFilePath, "healthy");
        return PortableUpdateInstaller.CompleteAsync(operation, CancellationToken.None);
    }

    private async Task InstallHealthyAsync(string target, params (string Name, string Content)[] entries)
    {
        var operation = await PortableUpdateInstaller.ApplyAsync(CreateZip(entries), target, CancellationToken.None);
        await MarkHealthyAsync(operation);
    }

    public void Dispose()
    {
        if (Directory.Exists(testRoot))
        {
            Directory.Delete(testRoot, recursive: true);
        }
    }

    private string CreateTarget()
    {
        Directory.CreateDirectory(testRoot);
        string target = Path.Combine(testRoot, "target");
        Directory.CreateDirectory(target);
        return target;
    }

    private string CreateZip(params (string Name, string Content)[] entries)
    {
        Directory.CreateDirectory(testRoot);
        string asset = Path.Combine(testRoot, $"{Guid.NewGuid():N}.zip");
        using FileStream stream = File.Create(asset);
        using ZipArchive archive = new(stream, ZipArchiveMode.Create);
        foreach ((string name, string content) in entries)
        {
            ZipArchiveEntry entry = archive.CreateEntry(name);
            using StreamWriter writer = new(entry.Open());
            writer.Write(content);
        }

        return asset;
    }

    private void AssertNoWorkingDirectories()
    {
        Assert.DoesNotContain(
            Directory.EnumerateDirectories(testRoot),
            path => Path.GetFileName(path).StartsWith(".crystalfly-", StringComparison.OrdinalIgnoreCase));
    }

    private void AssertNoRecoveryDirectories()
    {
        Assert.DoesNotContain(
            Directory.EnumerateDirectories(testRoot),
            path => Path.GetFileName(path).Equals(".crystalfly-update-recovery", StringComparison.OrdinalIgnoreCase));
    }

    private void AssertRecoveryDirectoryRetained()
    {
        Assert.Contains(
            Directory.EnumerateDirectories(testRoot),
            path => Path.GetFileName(path).Equals(".crystalfly-update-recovery", StringComparison.OrdinalIgnoreCase));
    }

    private PortableUpdateOperation CreateInterruptedOperation(string target)
    {
        string parent = Directory.GetParent(target)!.FullName;
        string recovery = Path.Combine(parent, ".crystalfly-update-recovery", Guid.NewGuid().ToString("N"));
        string backup = Path.Combine(recovery, "backup");
        Directory.CreateDirectory(backup);
        File.WriteAllText(Path.Combine(backup, "Crystalfly.App.exe"), "old");
        File.WriteAllText(Path.Combine(backup, "portable.flag"), "old-marker");
        var operation = new PortableUpdateOperation(
            target,
            recovery,
            backup,
            Path.Combine(recovery, "operation.json"),
            Path.Combine(recovery, "healthy"),
            ["Crystalfly.App.exe", "portable.flag"]);
        File.WriteAllText(operation.OperationLogPath, operation.Serialize());
        return operation;
    }

    private PortableUpdateOperation CreateOperation(
        string target,
        IReadOnlyList<string> originalEntryNames)
    {
        string parent = Directory.GetParent(target)!.FullName;
        string recovery = Path.Combine(parent, ".crystalfly-update-recovery", Guid.NewGuid().ToString("N"));
        string backup = Path.Combine(recovery, "backup");
        Directory.CreateDirectory(backup);
        var operation = new PortableUpdateOperation(
            target,
            recovery,
            backup,
            Path.Combine(recovery, "operation.json"),
            Path.Combine(recovery, "healthy"),
            originalEntryNames);
        File.WriteAllText(operation.OperationLogPath, operation.Serialize());
        return operation;
    }
}
