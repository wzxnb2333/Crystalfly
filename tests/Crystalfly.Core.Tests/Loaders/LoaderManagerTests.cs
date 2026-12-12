using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Crystalfly.Core.Loaders;
using Crystalfly.Core.Models;
using Crystalfly.Core.Serialization;
using Crystalfly.Core.Thunderstore;

namespace Crystalfly.Core.Tests.Loaders;

public sealed class LoaderManagerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "Crystalfly.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Install_and_uninstall_persist_receipt_and_restore_vanilla_state()
    {
        var manager = CreateManager();
        var assemblyPath = Path.Combine(InstanceRoot, "hollow_knight_Data", "Managed", "Assembly-CSharp.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(assemblyPath)!);
        await File.WriteAllTextAsync(assemblyPath, "vanilla");
        var package = CreateZip(
            ("Assembly-CSharp.dll", "patched"),
            ("MMHOOK_Assembly-CSharp.dll", "api"));
        var manifest = Manifest("modding-api-77", package);

        var receipt = await manager.InstallFromFileAsync(manifest, package);

        Assert.Equal(LoaderState.ModdingApi, receipt.LoaderState);
        Assert.True(File.Exists(Path.Combine(
            InstanceRoot, "hollow_knight_Data", "Managed", "MMHOOK_Assembly-CSharp.dll")));
        Assert.True(File.Exists(ReceiptPath));
        Assert.Equal(LoaderState.ModdingApi, await manager.GetStateAsync());

        await manager.UninstallAsync();

        Assert.Equal(LoaderState.Vanilla, await manager.GetStateAsync());
        Assert.False(File.Exists(ReceiptPath));
        Assert.Equal("vanilla", await File.ReadAllTextAsync(assemblyPath));
    }

    [Fact]
    public async Task Uninstall_uses_the_backup_receipt_when_the_primary_is_missing()
    {
        var manager = CreateManager();
        var assembly = Path.Combine(InstanceRoot, "hollow_knight_Data", "Managed", "Assembly-CSharp.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(assembly)!);
        await File.WriteAllTextAsync(assembly, "vanilla");
        var package = CreateZip(("Assembly-CSharp.dll", "patched"), ("MMHOOK_Assembly-CSharp.dll", "api"));
        var receipt = await manager.InstallFromFileAsync(Manifest("modding-api-77", package), package);
        File.Delete(ReceiptPath);
        Assert.Equal(LoaderState.ModdingApi, await manager.GetStateAsync());

        await manager.UninstallAsync();

        Assert.Equal("vanilla", await File.ReadAllTextAsync(assembly));
        Assert.Equal(LoaderState.Vanilla, await manager.GetStateAsync());
        Assert.False(File.Exists(ReceiptPath + ".bak"));
        Assert.False(Directory.Exists(receipt.BackupRoot));
    }

    [Theory]
    [InlineData("uninstall")]
    [InlineData("repair")]
    [InlineData("switch")]
    public async Task Corrupt_rollback_copy_never_replaces_the_game_or_supersedes_the_receipt(string action)
    {
        var manager = CreateManager();
        const string relative = "hollow_knight_Data/Managed/Assembly-CSharp.dll";
        var assembly = Path.Combine(InstanceRoot, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(assembly)!);
        await File.WriteAllTextAsync(assembly, "vanilla");
        var package = CreateZip(("Assembly-CSharp.dll", "patched"), ("MMHOOK_Assembly-CSharp.dll", "api"));
        var manifest = Manifest("modding-api-77", package);
        var receipt = await manager.InstallFromFileAsync(manifest, package);
        var originalReceipt = await File.ReadAllBytesAsync(ReceiptPath);
        var backup = Path.Combine(receipt.BackupRoot, relative);
        await File.WriteAllTextAsync(backup, "damaged");
        var replacement = CreateZip(("BepInEx/core/BepInEx.dll", "new"));

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => action switch
        {
            "repair" => manager.RepairFromFileAsync(manifest, package),
            "switch" => manager.SwitchFromFileAsync(Manifest("bepinex-5", replacement), replacement),
            _ => manager.UninstallAsync()
        });

        Assert.Contains("Assembly-CSharp.dll", error.Message);
        Assert.Equal(originalReceipt, await File.ReadAllBytesAsync(ReceiptPath));
        Assert.Equal(originalReceipt, await File.ReadAllBytesAsync(ReceiptPath + ".bak"));
        Assert.Equal("patched", await File.ReadAllTextAsync(assembly));
        Assert.Equal("damaged", await File.ReadAllTextAsync(backup));
        Assert.Equal(LoaderState.ModdingApi, await manager.GetStateAsync());
        await File.WriteAllTextAsync(backup, "vanilla");
        await manager.UninstallAsync();
        Assert.Equal("vanilla", await File.ReadAllTextAsync(assembly));
    }

    [Fact]
    public async Task Missing_backup_path_in_receipt_must_not_turn_a_restore_into_a_deletion()
    {
        var manager = CreateManager();
        const string relative = "hollow_knight_Data/Managed/Assembly-CSharp.dll";
        var assembly = Path.Combine(InstanceRoot, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(assembly)!);
        await File.WriteAllTextAsync(assembly, "vanilla");
        var package = CreateZip(("Assembly-CSharp.dll", "patched"));
        var receipt = await manager.InstallFromFileAsync(Manifest("modding-api-77", package), package);
        await AtomicJsonStore.WriteAsync(ReceiptPath, receipt with
        {
            Files = [Assert.Single(receipt.Files) with { BackupRelativePath = null }]
        });

        await Assert.ThrowsAsync<InvalidDataException>(() => manager.UninstallAsync());

        Assert.Equal("patched", await File.ReadAllTextAsync(assembly));
        Assert.Equal("vanilla", await File.ReadAllTextAsync(Path.Combine(receipt.BackupRoot, relative)));
        Assert.True(File.Exists(ReceiptPath));
    }

    [Theory]
    [InlineData("modding-api-77", "MMHOOK_Assembly-CSharp.dll", "hollow_knight_Data/Managed/MMHOOK_TeamCherry.Extra.dll")]
    [InlineData("bepinex-5", "BepInEx/core/BepInEx.dll", "BepInEx/core/extra.dll")]
    [InlineData("bepinex-5", "BepInEx/core/BepInEx.dll", "winhttp.dll")]
    public async Task Unmanaged_loader_markers_stop_uninstall_before_any_change(
        string id, string packagedFile, string unmanagedFile)
    {
        var manager = CreateManager();
        var package = CreateZip((packagedFile, "loader"));
        var receipt = await manager.InstallFromFileAsync(Manifest(id, package), package);
        var extra = Path.Combine(InstanceRoot, unmanagedFile);
        await File.WriteAllTextAsync(extra, "manual");
        var originalReceipt = await File.ReadAllBytesAsync(ReceiptPath);

        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.UninstallAsync());

        Assert.True(File.Exists(ReceiptPath));
        Assert.Equal(originalReceipt, await File.ReadAllBytesAsync(ReceiptPath));
        Assert.Equal("manual", await File.ReadAllTextAsync(extra));
        Assert.Equal(receipt.LoaderState, await manager.GetStateAsync());
        File.Delete(extra);
        await manager.UninstallAsync();
        Assert.Equal(LoaderState.Vanilla, await manager.GetStateAsync());
    }

    [Fact]
    public async Task Uninstall_allows_bundled_loader_files_but_keeps_unmanaged_files()
    {
        var manager = CreateManager();
        var package = CreateZip(("BepInEx/core/BepInEx.dll", "bep"), ("BepInEx/patchers/helper.dll", "helper"));
        await manager.InstallFromFileAsync(Manifest("bepinex-5", package), package);
        var helper = Path.Combine(InstanceRoot, "BepInEx", "patchers", "helper.dll");
        var extra = Path.Combine(InstanceRoot, "BepInEx", "patchers", "manual.dll");
        await File.WriteAllTextAsync(extra, "manual");

        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.UninstallAsync());
        Assert.Equal("helper", await File.ReadAllTextAsync(helper));
        Assert.Equal("manual", await File.ReadAllTextAsync(extra));
        File.Delete(extra);
        await manager.UninstallAsync();

        Assert.False(File.Exists(helper));
        Assert.Equal(LoaderState.Vanilla, await manager.GetStateAsync());
    }

    [Fact]
    public async Task Install_prefixed_modding_api_package_uses_game_layout_and_preserves_empty_mods_directory()
    {
        var manager = CreateManager();
        var package = CreateZip(
            ("hollow_knight_Data/Managed/Assembly-CSharp.dll", "patched"),
            ("hollow_knight_Data/Managed/Mods/", string.Empty));
        var manifest = Manifest("modding-api-60", package);

        await manager.InstallFromFileAsync(manifest, package);

        Assert.Equal(LoaderState.ModdingApi, await manager.GetStateAsync());
        Assert.Equal("patched", await File.ReadAllTextAsync(Path.Combine(
            InstanceRoot, "hollow_knight_Data", "Managed", "Assembly-CSharp.dll")));
        Assert.True(Directory.Exists(Path.Combine(
            InstanceRoot, "hollow_knight_Data", "Managed", "Mods")));
        Assert.False(Directory.Exists(Path.Combine(
            InstanceRoot, "hollow_knight_Data", "Managed", "hollow_knight_Data")));
    }

    [Fact]
    public async Task Local_loader_install_persists_unverified_status_and_declared_loader_state()
    {
        var manager = CreateManager();
        var packagePath = CreateZip(("BepInEx/core/BepInEx.dll", "local"));
        var package = new LocalLoaderPackage(
            Manifest("community-loader", packagePath),
            packagePath,
            LoaderState.BepInEx);

        var receipt = await manager.InstallLocalFromFileAsync(package);

        Assert.False(receipt.IsVerified);
        Assert.Equal(LoaderState.BepInEx, receipt.LoaderState);
        Assert.False((await manager.GetReceiptAsync())!.IsVerified);
        Assert.Equal(LoaderState.BepInEx, await manager.GetStateAsync());
    }

    [Fact]
    public async Task Switch_replaces_verified_loader_in_one_operation()
    {
        var manager = CreateManager();
        var apiPackage = CreateZip(("MMHOOK_Assembly-CSharp.dll", "api"));
        await manager.InstallFromFileAsync(Manifest("modding-api-77", apiPackage), apiPackage);
        var bepinexPackage = CreateZip(("BepInEx/core/BepInEx.dll", "bep"));

        var receipt = await manager.SwitchFromFileAsync(Manifest("bepinex-5.4.23.4", bepinexPackage), bepinexPackage);

        Assert.Equal(LoaderState.BepInEx, receipt.LoaderState);
        Assert.False(File.Exists(Path.Combine(
            InstanceRoot, "hollow_knight_Data", "Managed", "MMHOOK_Assembly-CSharp.dll")));
        Assert.True(File.Exists(Path.Combine(InstanceRoot, "BepInEx", "core", "BepInEx.dll")));
        Assert.Equal(LoaderState.BepInEx, await manager.GetStateAsync());
    }

    [Fact]
    public async Task Switch_from_bepinex_removes_obsolete_directory_tree()
    {
        var manager = CreateManager();
        var bepinexPackage = CreateZip(("BepInEx/core/BepInEx.dll", "bep"));
        await manager.InstallFromFileAsync(
            Manifest("bepinex-5.4.23.4", bepinexPackage), bepinexPackage);
        var apiPackage = CreateZip(("MMHOOK_Assembly-CSharp.dll", "api"));

        await manager.SwitchFromFileAsync(Manifest("modding-api-77", apiPackage), apiPackage);

        Assert.False(Directory.Exists(Path.Combine(InstanceRoot, "BepInEx")));
        Assert.Equal(LoaderState.ModdingApi, await manager.GetStateAsync());
    }

    [Fact]
    public async Task Switch_from_bepinex_preserves_unmanaged_plugin()
    {
        var manager = CreateManager();
        var bepinexPackage = CreateZip(("BepInEx/core/BepInEx.dll", "bep"));
        await manager.InstallFromFileAsync(
            Manifest("bepinex-5.4.23.4", bepinexPackage), bepinexPackage);
        var plugin = Path.Combine(InstanceRoot, "BepInEx", "plugins", "manual.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(plugin)!);
        await File.WriteAllTextAsync(plugin, "manual");
        var apiPackage = CreateZip(("MMHOOK_Assembly-CSharp.dll", "api"));

        await manager.SwitchFromFileAsync(Manifest("modding-api-77", apiPackage), apiPackage);

        Assert.Equal("manual", await File.ReadAllTextAsync(plugin));
        Assert.True(Directory.Exists(Path.Combine(InstanceRoot, "BepInEx")));
    }

    [Theory]
    [InlineData("modding-api-37")]
    [InlineData("modding-api-60")]
    public async Task Switch_from_prefixed_modding_api_removes_obsolete_empty_mods_directory(
        string packageId)
    {
        var manager = CreateManager();
        var apiPackage = CreateZip(
            ("hollow_knight_Data/Managed/Assembly-CSharp.dll", "patched"),
            ("hollow_knight_Data/Managed/Mods/", string.Empty));
        await manager.InstallFromFileAsync(Manifest(packageId, apiPackage), apiPackage);
        var bepinexPackage = CreateZip(("BepInEx/core/BepInEx.dll", "bep"));

        await manager.SwitchFromFileAsync(
            Manifest("bepinex-5.4.23.4", bepinexPackage), bepinexPackage);

        Assert.Equal(LoaderState.BepInEx, await manager.GetStateAsync());
        Assert.False(Directory.Exists(Path.Combine(
            InstanceRoot, "hollow_knight_Data", "Managed", "Mods")));
    }

    [Fact]
    public async Task Switch_from_modding_api_preserves_mods_directory_containing_mod_file()
    {
        var manager = CreateManager();
        var apiPackage = CreateZip(
            ("hollow_knight_Data/Managed/Assembly-CSharp.dll", "patched"),
            ("hollow_knight_Data/Managed/Mods/", string.Empty));
        await manager.InstallFromFileAsync(Manifest("modding-api-60", apiPackage), apiPackage);
        var mod = Path.Combine(
            InstanceRoot, "hollow_knight_Data", "Managed", "Mods", "InstalledMod.dll");
        await File.WriteAllTextAsync(mod, "mod");
        var bepinexPackage = CreateZip(("BepInEx/core/BepInEx.dll", "bep"));

        await manager.SwitchFromFileAsync(
            Manifest("bepinex-5.4.23.4", bepinexPackage), bepinexPackage);

        Assert.Equal("mod", await File.ReadAllTextAsync(mod));
    }

    [Fact]
    public async Task Drift_blocks_switch_and_uninstall_but_explicit_repair_restores_receipt_hashes()
    {
        var manager = CreateManager();
        var package = CreateZip(("MMHOOK_Assembly-CSharp.dll", "api"));
        var manifest = Manifest("modding-api-77", package);
        await manager.InstallFromFileAsync(manifest, package);
        var installedPath = Path.Combine(
            InstanceRoot, "hollow_knight_Data", "Managed", "MMHOOK_Assembly-CSharp.dll");
        await File.WriteAllTextAsync(installedPath, "changed");

        Assert.Equal(LoaderState.Drifted, await manager.GetStateAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.UninstallAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            manager.SwitchFromFileAsync(Manifest("bepinex-5.4.23.4", package), package));

        await manager.RepairFromFileAsync(manifest, package);

        Assert.Equal("api", await File.ReadAllTextAsync(installedPath));
        Assert.Equal(LoaderState.ModdingApi, await manager.GetStateAsync());
    }

    [Fact]
    public async Task Conflict_stops_loader_install_before_files_are_overwritten()
    {
        var manager = CreateManager();
        await File.WriteAllTextAsync(Path.Combine(InstanceRoot, "winhttp.dll"), "doorstop");
        var managed = Path.Combine(InstanceRoot, "hollow_knight_Data", "Managed");
        Directory.CreateDirectory(managed);
        await File.WriteAllTextAsync(Path.Combine(managed, "MMHOOK_TeamCherry.Test.dll"), "hook");
        var package = CreateZip(("MMHOOK_Assembly-CSharp.dll", "api"));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            manager.InstallFromFileAsync(Manifest("modding-api-77", package), package));

        Assert.False(File.Exists(Path.Combine(
            InstanceRoot, "hollow_knight_Data", "Managed", "MMHOOK_Assembly-CSharp.dll")));
    }

    [Fact]
    public async Task Uninstall_rejects_receipt_backup_root_outside_state_directory()
    {
        var manager = CreateManager();
        var installed = Path.Combine(
            InstanceRoot, "hollow_knight_Data", "Managed", "MMHOOK_Assembly-CSharp.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(installed)!);
        await File.WriteAllTextAsync(installed, "api");
        var outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(outside);
        await AtomicJsonStore.WriteAsync(ReceiptPath, new InstalledPackageReceipt
        {
            PackageId = "modding-api-77",
            LoaderState = LoaderState.ModdingApi,
            BackupRoot = outside,
            Files =
            [
                new InstalledFileReceipt
                {
                    RelativePath = "hollow_knight_Data/Managed/MMHOOK_Assembly-CSharp.dll",
                    Sha256 = FileSha256(installed)
                }
            ]
        });

        await Assert.ThrowsAsync<InvalidDataException>(() => manager.UninstallAsync());

        Assert.True(Directory.Exists(outside));
        Assert.True(File.Exists(installed));
    }

    [Fact]
    public async Task Receipt_write_failure_rolls_back_files_and_backup_metadata()
    {
        var manager = CreateManager();
        var assemblyPath = Path.Combine(InstanceRoot, "hollow_knight_Data", "Managed", "Assembly-CSharp.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(assemblyPath)!);
        await File.WriteAllTextAsync(assemblyPath, "vanilla");
        Directory.CreateDirectory(ReceiptPath);
        await File.WriteAllTextAsync(Path.Combine(ReceiptPath, "blocker.txt"), "block");
        var package = CreateZip(
            ("Assembly-CSharp.dll", "patched"),
            ("MMHOOK_Assembly-CSharp.dll", "api"));

        await Assert.ThrowsAnyAsync<IOException>(() =>
            manager.InstallFromFileAsync(Manifest("modding-api-77", package), package));

        Assert.Equal("vanilla", await File.ReadAllTextAsync(assemblyPath));
        Assert.False(File.Exists(Path.Combine(
            InstanceRoot, "hollow_knight_Data", "Managed", "MMHOOK_Assembly-CSharp.dll")));
        Assert.Empty(Directory.Exists(Path.Combine(_root, "state", "loader-backups"))
            ? Directory.EnumerateFiles(Path.Combine(_root, "state", "loader-backups"), "*", SearchOption.AllDirectories)
            : []);
    }

    [Fact]
    public async Task Install_from_file_accepts_manifest_without_declared_size()
    {
        var manager = CreateManager();
        var package = CreateZip(("MMHOOK_Assembly-CSharp.dll", "api"));
        var manifest = Manifest("modding-api-77", package) with { SizeBytes = null };

        await manager.InstallFromFileAsync(manifest, package);

        Assert.Equal(LoaderState.ModdingApi, await manager.GetStateAsync());
    }

    [Fact]
    public async Task Remote_install_uses_content_length_and_reuses_package_cache()
    {
        var package = CreateZip(("MMHOOK_Assembly-CSharp.dll", "api"));
        var handler = new CountingHandler(await File.ReadAllBytesAsync(package));
        using var client = new HttpClient(handler);
        var manager = CreateManager(Path.Combine(_root, "packages"), client);
        var manifest = Manifest("modding-api-77", package) with { SizeBytes = null };

        await manager.InstallFromUriAsync(manifest);
        await manager.UninstallAsync();
        await manager.InstallFromUriAsync(manifest);

        Assert.Equal(1, handler.RequestCount);
        Assert.Single(Directory.EnumerateFiles(Path.Combine(_root, "packages"), "*.zip"));
        Assert.Equal(LoaderState.ModdingApi, await manager.GetStateAsync());
    }

    [Fact]
    public async Task Remote_install_forwards_package_transfer_progress()
    {
        var package = CreateZip(("MMHOOK_Assembly-CSharp.dll", new string('x', 32_000)));
        using var client = new HttpClient(new CountingHandler(await File.ReadAllBytesAsync(package)));
        var manager = CreateManager(Path.Combine(_root, "progress-packages"), client);
        var reports = new List<Crystalfly.Core.Packages.PackageTransferProgress>();

        await manager.InstallFromUriAsync(
            Manifest("modding-api-77", package),
            new Progress<Crystalfly.Core.Packages.PackageTransferProgress>(reports.Add));

        Assert.NotEmpty(reports);
        Assert.Equal(new FileInfo(package).Length, reports[^1].CompletedBytes);
    }

    [Theory]
    [InlineData("modding-api-37")]
    [InlineData("modding-api-60")]
    public async Task Switch_receipt_failure_restores_previous_verified_loader(string packageId)
    {
        var manager = CreateManager();
        var assemblyPath = Path.Combine(InstanceRoot, "hollow_knight_Data", "Managed", "Assembly-CSharp.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(assemblyPath)!);
        await File.WriteAllTextAsync(assemblyPath, "vanilla");
        var apiPackage = CreateZip(
            ("Assembly-CSharp.dll", "patched"),
            ("MMHOOK_Assembly-CSharp.dll", "api"),
            ("Mods/", string.Empty));
        await manager.InstallFromFileAsync(Manifest(packageId, apiPackage), apiPackage);
        var originalReceipt = await manager.GetReceiptAsync();
        var bepinexPackage = CreateZip(("BepInEx/core/BepInEx.dll", "bep"));

        File.SetAttributes(ReceiptPath, FileAttributes.ReadOnly);
        try
        {
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => manager.SwitchFromFileAsync(
                Manifest("bepinex-5.4.23.4", bepinexPackage), bepinexPackage));
        }
        finally
        {
            ClearReadOnlyAttributes();
        }

        Assert.Equal(LoaderState.ModdingApi, await manager.GetStateAsync());
        Assert.True(File.Exists(Path.Combine(
            InstanceRoot, "hollow_knight_Data", "Managed", "MMHOOK_Assembly-CSharp.dll")));
        Assert.False(File.Exists(Path.Combine(InstanceRoot, "BepInEx", "core", "BepInEx.dll")));
        Assert.True(Directory.Exists(Path.Combine(
            InstanceRoot, "hollow_knight_Data", "Managed", "Mods")));
        Assert.Equal("vanilla", await File.ReadAllTextAsync(Path.Combine(
            originalReceipt!.BackupRoot, "hollow_knight_Data", "Managed", "Assembly-CSharp.dll")));
    }

    [Fact]
    public async Task Switch_from_bepinex_receipt_failure_restores_obsolete_directory_tree()
    {
        var manager = CreateManager();
        var bepinexPackage = CreateZip(("BepInEx/core/BepInEx.dll", "bep"));
        await manager.InstallFromFileAsync(
            Manifest("bepinex-5.4.23.4", bepinexPackage), bepinexPackage);
        var apiPackage = CreateZip(("MMHOOK_Assembly-CSharp.dll", "api"));

        File.SetAttributes(ReceiptPath, FileAttributes.ReadOnly);
        try
        {
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => manager.SwitchFromFileAsync(
                Manifest("modding-api-77", apiPackage), apiPackage));
        }
        finally
        {
            ClearReadOnlyAttributes();
        }

        var core = Path.Combine(InstanceRoot, "BepInEx", "core");
        Assert.True(Directory.Exists(core));
        Assert.Equal("bep", await File.ReadAllTextAsync(Path.Combine(core, "BepInEx.dll")));
        Assert.Equal(LoaderState.BepInEx, await manager.GetStateAsync());
    }

    [Fact]
    public async Task Uninstall_receipt_failure_restores_installed_loader()
    {
        var manager = CreateManager();
        var package = CreateZip(("MMHOOK_Assembly-CSharp.dll", "api"));
        await manager.InstallFromFileAsync(Manifest("modding-api-77", package), package);

        File.SetAttributes(ReceiptPath, FileAttributes.ReadOnly);
        try
        {
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => manager.UninstallAsync());
        }
        finally
        {
            ClearReadOnlyAttributes();
        }

        Assert.Equal(LoaderState.ModdingApi, await manager.GetStateAsync());
        Assert.True(File.Exists(Path.Combine(
            InstanceRoot, "hollow_knight_Data", "Managed", "MMHOOK_Assembly-CSharp.dll")));
    }

    [Fact]
    public async Task Uninstall_with_unmanaged_mod_files_preserves_loader_and_receipt()
    {
        var manager = CreateManager();
        var package = CreateZip(("BepInEx/core/BepInEx.dll", "loader"));
        await manager.InstallFromFileAsync(Manifest("bepinex-5.4.23.4", package), package);
        var unmanaged = Path.Combine(InstanceRoot, "BepInEx", "plugins", "manual.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(unmanaged)!);
        await File.WriteAllTextAsync(unmanaged, "manual");
        var originalReceipt = await File.ReadAllBytesAsync(ReceiptPath);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => manager.UninstallAsync());

        Assert.Contains("manual", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(LoaderState.BepInEx, await manager.GetStateAsync());
        Assert.Equal(originalReceipt, await File.ReadAllBytesAsync(ReceiptPath));
        Assert.True(File.Exists(Path.Combine(InstanceRoot, "BepInEx", "core", "BepInEx.dll")));
        Assert.True(File.Exists(unmanaged));
    }

    [Fact]
    public async Task Uninstall_ignores_bepinex_runtime_residue_after_loader_files_are_removed()
    {
        var manager = CreateManager();
        var package = CreateZip(("BepInEx/core/BepInEx.dll", "loader"));
        await manager.InstallFromFileAsync(Manifest("bepinex-5.4.23.4", package), package);
        var config = Path.Combine(InstanceRoot, "BepInEx", "config", "BepInEx.cfg");
        var cache = Path.Combine(InstanceRoot, "BepInEx", "cache", "chainloader.dat");
        var log = Path.Combine(InstanceRoot, "BepInEx", "LogOutput.log");
        Directory.CreateDirectory(Path.GetDirectoryName(config)!);
        Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
        await File.WriteAllTextAsync(config, "config");
        await File.WriteAllTextAsync(cache, "cache");
        await File.WriteAllTextAsync(log, "log");

        await manager.UninstallAsync();

        Assert.Equal(LoaderState.Vanilla, await manager.GetStateAsync());
        Assert.False(File.Exists(ReceiptPath));
        Assert.True(File.Exists(config));
    }

    [Fact]
    public async Task External_BepInEx_cannot_be_repaired_uninstalled_or_overwritten()
    {
        var core = Path.Combine(InstanceRoot, "BepInEx", "core", "BepInEx.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(core)!);
        File.Copy(typeof(LoaderManager).Assembly.Location, core);
        var manager = CreateManager();
        var package = CreateZip(("BepInEx/core/BepInEx.dll", "replacement"));
        var manifest = Manifest("bepinex-1.0.0.0", package);

        Assert.Equal(LoaderState.BepInEx, await manager.GetStateAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.UninstallAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.RepairFromFileAsync(manifest, package));
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.InstallFromFileAsync(manifest, package));

        Assert.Equal(File.ReadAllBytes(typeof(LoaderManager).Assembly.Location), File.ReadAllBytes(core));
    }

    [Fact]
    public async Task Repair_receipt_failure_restores_pre_repair_drift()
    {
        var manager = CreateManager();
        var package = CreateZip(("MMHOOK_Assembly-CSharp.dll", "api"));
        var manifest = Manifest("modding-api-77", package);
        await manager.InstallFromFileAsync(manifest, package);
        var installed = Path.Combine(
            InstanceRoot, "hollow_knight_Data", "Managed", "MMHOOK_Assembly-CSharp.dll");
        await File.WriteAllTextAsync(installed, "changed");

        File.SetAttributes(ReceiptPath, FileAttributes.ReadOnly);
        try
        {
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => manager.RepairFromFileAsync(manifest, package));
        }
        finally
        {
            ClearReadOnlyAttributes();
        }

        Assert.Equal("changed", await File.ReadAllTextAsync(installed));
        Assert.Equal(LoaderState.Drifted, await manager.GetStateAsync());
    }

    private string InstanceRoot => Path.Combine(_root, "instance");

    private string ReceiptPath => Path.Combine(_root, "state", "loader.json");

    private LoaderManager CreateManager(string? packageCacheRoot = null, HttpClient? httpClient = null)
    {
        Directory.CreateDirectory(InstanceRoot);
        return new LoaderManager(
            InstanceRoot,
            Path.Combine(_root, "transactions"),
            ReceiptPath,
            packageCacheRoot,
            httpClient);
    }

    private string CreateZip(params (string Name, string Content)[] entries)
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, $"{Guid.NewGuid():N}.zip");
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var item in entries)
        {
            var entry = archive.CreateEntry(item.Name);
            using var writer = new StreamWriter(entry.Open(), Encoding.UTF8, leaveOpen: false);
            writer.Write(item.Content);
        }
        return path;
    }

    private static LoaderManifest Manifest(string id, string package) => new()
    {
        Id = id,
        Name = id.StartsWith("bepinex", StringComparison.OrdinalIgnoreCase) ? "BepInEx" : "Modding API",
        Version = "1.0",
        DownloadUrl = "https://example.invalid/loader.zip",
        SizeBytes = new FileInfo(package).Length,
        Sha256 = FileSha256(package),
        SupportedBuildIds = ["test"]
    };

    private static string FileSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private void ClearReadOnlyAttributes()
    {
        foreach (var path in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly);
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private sealed class CountingHandler(byte[] content) : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestCount++;
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(content)
            });
        }
    }

    [Fact]
    public async Task AdoptExternal_adopts_an_external_bepinex_loader_without_modifying_files()
    {
        var manager = CreateManager();
        var coreDir = Path.Combine(InstanceRoot, "BepInEx", "core");
        Directory.CreateDirectory(coreDir);
        File.Copy(typeof(LoaderManager).Assembly.Location, Path.Combine(coreDir, "BepInEx.dll"));
        await File.WriteAllTextAsync(Path.Combine(InstanceRoot, "doorstop_config.ini"), "config");
        var plugins = Path.Combine(InstanceRoot, "BepInEx", "plugins");
        Directory.CreateDirectory(plugins);
        await File.WriteAllTextAsync(Path.Combine(plugins, "Example.dll"), "mod");

        var receipt = await manager.AdoptExternalAsync();

        Assert.Equal(LoaderState.BepInEx, receipt.LoaderState);
        Assert.False(receipt.IsVerified);
        Assert.Contains(receipt.Files, file => file.RelativePath == "BepInEx/core/BepInEx.dll");
        Assert.Contains(receipt.Files, file => file.RelativePath == "doorstop_config.ini");
        Assert.Equal(LoaderState.BepInEx, await manager.GetStateAsync());
        Assert.True(File.Exists(Path.Combine(coreDir, "BepInEx.dll")));
    }

    [Fact]
    public async Task Thunderstore_loader_receipt_takes_precedence_over_stale_legacy_receipt()
    {
        var manager = CreateManager();
        var loaderPath = Path.Combine(InstanceRoot, "BepInEx", "core", "BepInEx.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(loaderPath)!);
        await File.WriteAllTextAsync(loaderPath, "official loader bytes");
        var configPath = Path.Combine(InstanceRoot, "doorstop_config.ini");
        await File.WriteAllTextAsync(configPath, "user-owned config");
        await AtomicJsonStore.WriteAsync(ReceiptPath, new InstalledPackageReceipt
        {
            GameId = GameId.HollowKnight,
            PackageId = "bepinex-5.4.23.2",
            LoaderState = LoaderState.BepInEx,
            IsVerified = false,
            BackupRoot = string.Empty,
            Files = [new InstalledFileReceipt
            {
                RelativePath = "BepInEx/core/BepInEx.dll",
                Sha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("legacy loader bytes")))
            }]
        });
        await AtomicJsonStore.WriteAsync(Path.Combine(InstanceRoot, ThunderstoreInstallService.MetadataDirectory, "installed.json"),
            new ThunderstoreInstallState
            {
                GameId = GameId.Silksong,
                Packages = [new ThunderstoreInstalledPackage
                {
                    FullName = SilksongLoaderAdapter.PackageName,
                    Version = SilksongLoaderAdapter.PackageVersion,
                    ArchiveSha256 = SilksongLoaderAdapter.Sha256,
                    IsLoader = true,
                    RuntimeVersion = SilksongLoaderAdapter.RuntimeVersion,
                    Files =
                    [
                        new("BepInEx/core/BepInEx.dll", FileSha256(loaderPath)),
                        new("doorstop_config.ini", FileSha256(configPath), IsConfiguration: false)
                    ]
                }]
            });

        var receipt = await manager.GetReceiptAsync();

        Assert.Equal("bepinex-silksong-" + SilksongLoaderAdapter.RuntimeVersion, receipt!.PackageId);
        Assert.Equal(FileSha256(loaderPath), receipt.Files.Single().Sha256);
        Assert.DoesNotContain(receipt.Files, file => file.RelativePath == "doorstop_config.ini");
        Assert.Equal(LoaderState.BepInEx, await manager.GetStateAsync());
    }

    [Fact]
    public async Task AdoptExternal_creates_a_modding_api_receipt_when_drifted_files_are_detected()
    {
        var manager = CreateManager();
        var managed = Path.Combine(InstanceRoot, "hollow_knight_Data", "Managed");
        Directory.CreateDirectory(managed);
        await File.WriteAllTextAsync(
            Path.Combine(managed, "MMHOOK_Assembly-CSharp.dll"),
            "api");

        var receipt = await manager.AdoptExternalAsync();

        Assert.Equal(LoaderState.ModdingApi, receipt.LoaderState);
        Assert.False(receipt.IsVerified);
        Assert.Contains(receipt.Files, file =>
            file.RelativePath == "hollow_knight_Data/Managed/MMHOOK_Assembly-CSharp.dll");
        Assert.Equal(LoaderState.ModdingApi, await manager.GetStateAsync());
    }

    [Fact]
    public async Task AdoptExternal_throws_when_a_receipt_already_exists()
    {
        var manager = CreateManager();
        var coreDir = Path.Combine(InstanceRoot, "BepInEx", "core");
        Directory.CreateDirectory(coreDir);
        File.Copy(typeof(LoaderManager).Assembly.Location, Path.Combine(coreDir, "BepInEx.dll"));
        await manager.AdoptExternalAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.AdoptExternalAsync());
    }

    [Fact]
    public async Task Adopted_modding_api_detects_changes_to_the_patched_game_assembly()
    {
        var manager = CreateManager();
        var managed = Path.Combine(InstanceRoot, "hollow_knight_Data", "Managed");
        Directory.CreateDirectory(managed);
        await File.WriteAllTextAsync(Path.Combine(managed, "MMHOOK_Assembly-CSharp.dll"), "hook");
        var assembly = Path.Combine(managed, "Assembly-CSharp.dll");
        await File.WriteAllTextAsync(assembly, "patched");
        await manager.AdoptExternalAsync();
        await File.WriteAllTextAsync(assembly, "vanilla-after-game-update");

        Assert.Equal(LoaderState.Drifted, await manager.GetStateAsync());
    }

    [Fact]
    public async Task AdoptExternal_throws_when_the_loader_cannot_be_identified()
    {
        var manager = CreateManager();
        var coreDir = Path.Combine(InstanceRoot, "BepInEx", "core");
        Directory.CreateDirectory(coreDir);
        // Non-assembly content means no version can be read, so the loader cannot be identified.
        await File.WriteAllTextAsync(Path.Combine(coreDir, "BepInEx.dll"), "not-an-assembly");

        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.AdoptExternalAsync());
    }
}
