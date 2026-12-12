using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Crystalfly.Core.Models;
using Crystalfly.Core.Instances;
using Crystalfly.Core.Speedrun;

namespace Crystalfly.Core.Tests.Speedrun;

public sealed class SpeedrunEnvironmentProvisionerTests : IDisposable
{
    private readonly string root = Path.Combine(
        Path.GetTempPath(),
        "Crystalfly.Tests",
        Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Provision_verifies_the_zip_and_inner_dll_before_replacing_the_game_assembly()
    {
        string target = CreateInstanceFile("vanilla");
        string package = CreateZip(("Assembly-CSharp.dll", "patched"));
        SpeedrunProvisioningRequest request = Request(package, ContentSha256("patched"));

        TransactionJournal journal = await new SpeedrunEnvironmentProvisioner().ProvisionAsync(request);

        Assert.Equal(TransactionState.Committed, journal.State);
        Assert.Equal("patched", await File.ReadAllTextAsync(target));
    }

    [Fact]
    public async Task Reinstall_commits_the_assembly_profile_and_switches_in_one_journal()
    {
        string target = CreateInstanceFile("original");
        var (request, profile, configurationPath) = await CreateReinstallAsync();

        var result = await new SpeedrunEnvironmentProvisioner().ProvisionAsync(request);

        Assert.Equal(TransactionState.Committed, result.State);
        Assert.Contains(result.Changes, change => change.RelativePath.EndsWith("/Assembly-CSharp.dll", StringComparison.Ordinal));
        Assert.Contains(result.Changes, change => change.RelativePath.EndsWith("/instance.json", StringComparison.Ordinal));
        Assert.Contains(result.Changes, change => change.RelativePath.EndsWith("/" + RuntimePatchesConfiguration.FileName, StringComparison.Ordinal));
        Assert.Equal("replacement", await File.ReadAllTextAsync(target));
        Assert.Equal(profile with { SpeedrunSaveStatesMode = SpeedrunSaveStatesMode.Mini },
            await InstanceSidecar.LoadAsync(request.InstanceRoot));
        Assert.True((await RuntimePatchesConfiguration.ReadAsync(configurationPath)).TextMasher);
        Assert.False((await RuntimePatchesConfiguration.ReadAsync(configurationPath + ".bak")).TextMasher);
    }

    [Fact]
    public async Task Locked_assembly_rolls_back_the_already_staged_profile_and_configuration()
    {
        string target = CreateInstanceFile("original");
        var (request, profile, configurationPath) = await CreateReinstallAsync();

        using (File.Open(target, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            await Assert.ThrowsAnyAsync<IOException>(() => new SpeedrunEnvironmentProvisioner().ProvisionAsync(request));

        Assert.Equal("original", await File.ReadAllTextAsync(target));
        Assert.Equal(profile, await InstanceSidecar.LoadAsync(request.InstanceRoot));
        Assert.False((await RuntimePatchesConfiguration.ReadAsync(configurationPath)).TextMasher);
        Assert.False(File.Exists(configurationPath + ".bak"));
        Assert.Empty(Directory.EnumerateDirectories(request.TransactionRoot));
    }

    [Fact]
    public async Task Reinstall_rechecks_the_instance_identity_before_writing()
    {
        string target = CreateInstanceFile("original");
        var (request, profile, configurationPath) = await CreateReinstallAsync();
        var stale = request with { Reinstall = request.Reinstall! with { InstanceId = "replaced" } };

        await Assert.ThrowsAsync<InvalidDataException>(() => new SpeedrunEnvironmentProvisioner().ProvisionAsync(stale));

        Assert.Equal("original", await File.ReadAllTextAsync(target));
        Assert.Equal(profile, await InstanceSidecar.LoadAsync(request.InstanceRoot));
        Assert.False((await RuntimePatchesConfiguration.ReadAsync(configurationPath)).TextMasher);
    }

    private async Task<(SpeedrunProvisioningRequest, InstanceRecord, string)> CreateReinstallAsync()
    {
        var request = Request(CreateZip(("Assembly-CSharp.dll", "replacement")), ContentSha256("replacement"));
        var profile = new InstanceRecord
        {
            Id = "speedrun", Name = "Test", RootPath = request.InstanceRoot, BuildId = "1.4.3.2",
            Purpose = InstancePurpose.OfficialSpeedrun, ProvisioningMode = InstanceProvisioningMode.FullCopy,
            SpeedrunTemplateId = request.TemplateId, SpeedrunRulesRevision = RuntimePatchesPolicy.RulesRevision,
            SpeedrunSaveStatesMode = SpeedrunSaveStatesMode.None, SpeedrunLiveSplitPath = "keep.lss"
        };
        await InstanceSidecar.SaveAsync(profile);
        var config = Path.Combine(root, ".crystalfly", "instances", profile.Id, "local-low", RuntimePatchesConfiguration.FileName);
        await RuntimePatchesConfiguration.WriteAsync(config, new RuntimePatchesConfiguration());
        return (request with
        {
            TransactionRoot = Path.Combine(root, ".crystalfly", "transactions"),
            Reinstall = new SpeedrunReinstall(profile.Id, new RuntimePatchesConfiguration { TextMasher = true })
        }, profile, config);
    }

    [Fact]
    public async Task Provision_verifies_and_installs_a_direct_dll_asset()
    {
        string target = CreateInstanceFile("vanilla");
        string package = CreateDll("patched-direct");
        SpeedrunProvisioningRequest request = Request(
            package,
            ContentSha256("patched-direct"),
            "https://github.com/Shichien/MiniSavestates/releases/download/1.5.12459/Assembly-CSharp.dll");

        TransactionJournal journal = await new SpeedrunEnvironmentProvisioner().ProvisionAsync(request);

        Assert.Equal(TransactionState.Committed, journal.State);
        Assert.Equal("patched-direct", await File.ReadAllTextAsync(target));
    }

    [Fact]
    public async Task Shared_environment_patch_install_and_reinstall_preserve_source_and_resource_links()
    {
        if (!OperatingSystem.IsWindows()) return;
        string original = CreateInstanceFile("vanilla");
        var request = Request(CreateZip(("Assembly-CSharp.dll", "patched")), ContentSha256("patched"));
        var source = new InstanceRecord
        {
            Id = "source", Name = "Source", RootPath = request.InstanceRoot, BuildId = "1.4.3.2"
        };
        await InstanceSidecar.SaveAsync(source);
        var resource = Path.Combine(source.RootPath, "hollow_knight_Data", "sharedassets0.assets");
        await File.WriteAllBytesAsync(resource, new byte[1024 * 1024]);
        var clone = await InstanceCloneService.CloneAsync(source.RootPath, "speedrun", "speedrun");
        clone = clone with { Purpose = InstancePurpose.OfficialSpeedrun, ProvisioningMode = InstanceProvisioningMode.FullCopy };
        await InstanceSidecar.SaveAsync(clone);
        request = request with { InstanceRoot = clone.RootPath };
        var target = Path.Combine(clone.RootPath, "hollow_knight_Data", "Managed", "Assembly-CSharp.dll");
        var provisioner = new SpeedrunEnvironmentProvisioner();
        await provisioner.ProvisionAsync(request);
        Assert.Equal("patched", await File.ReadAllTextAsync(target));
        await File.WriteAllTextAsync(target, "broken patch");
        await provisioner.ProvisionAsync(request);
        Assert.Equal("patched", await File.ReadAllTextAsync(target));
        Assert.Equal("vanilla", await File.ReadAllTextAsync(original));
        Assert.True((await InstanceSidecar.LoadAsync(clone.RootPath))!.UsesSharedContent);
        Assert.Equal(SharedGameContentStore.Identity(resource), SharedGameContentStore.Identity(
            Path.Combine(clone.RootPath, "hollow_knight_Data", "sharedassets0.assets")));
        Assert.NotEqual(SharedGameContentStore.Identity(original), SharedGameContentStore.Identity(target));
    }

    [Fact]
    public async Task Provision_rejects_an_inner_dll_hash_mismatch_without_changing_the_instance()
    {
        string target = CreateInstanceFile("vanilla");
        string package = CreateZip(("Assembly-CSharp.dll", "tampered"));
        SpeedrunProvisioningRequest request = Request(package, ContentSha256("expected"));

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            new SpeedrunEnvironmentProvisioner().ProvisionAsync(request));

        Assert.Equal("vanilla", await File.ReadAllTextAsync(target));
    }

    [Fact]
    public async Task Provision_rejects_a_package_without_exactly_one_root_assembly()
    {
        string target = CreateInstanceFile("vanilla");
        string package = CreateZip(
            ("Assembly-CSharp.dll", "patched"),
            ("nested/Assembly-CSharp.dll", "patched"));
        SpeedrunProvisioningRequest request = Request(package, ContentSha256("patched"));

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            new SpeedrunEnvironmentProvisioner().ProvisionAsync(request));

        Assert.Equal("vanilla", await File.ReadAllTextAsync(target));
    }

    [Fact]
    public async Task Provision_rejects_a_zip_hash_mismatch_without_opening_the_package()
    {
        string target = CreateInstanceFile("vanilla");
        string package = CreateZip(("Assembly-CSharp.dll", "patched"));
        SpeedrunProvisioningRequest request = Request(package, ContentSha256("patched"));
        SpeedrunAsset asset = Assert.Single(request.Catalog.SpeedrunAssets);
        request = request with
        {
            Catalog = request.Catalog with
            {
                SpeedrunAssets = [asset with { Sha256 = new string('A', 64) }]
            }
        };

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            new SpeedrunEnvironmentProvisioner().ProvisionAsync(request));

        Assert.Equal("vanilla", await File.ReadAllTextAsync(target));
    }

    [Fact]
    public async Task Multi_save_states_switch_uses_the_shared_1578_template_and_variant_manifest()
    {
        string target = CreateInstanceFile("vanilla");
        string package = CreateZip(("Multisavestates/Assembly-CSharp.dll", "multi"));
        const string templateId = "runtime-patches-1578";
        const string buildId = "1.5.78.11833";
        const string assetId = "multisavestates-1578";
        var asset = new SpeedrunAsset
        {
            Id = assetId,
            Name = "MultiSaveStates",
            Version = "1.0.0",
            DownloadUrl = "https://example.invalid/MultiSaveStates.zip",
            SizeBytes = new FileInfo(package).Length,
            Sha256 = FileSha256(package),
            ArchiveEntryPath = "Multisavestates/Assembly-CSharp.dll",
            SupportedBuildIds = [buildId]
        };
        var template = new SpeedrunTemplate
        {
            Id = templateId,
            Name = "RuntimePatches 1.5.78",
            BuildId = buildId,
            IsOfficial = true,
            RulesRevision = RuntimePatchesPolicy.RulesRevision,
            FileManifestId = "files-runtime-patches-1578",
            RequiredAssetIds = ["runtime-patches-1578-v1.0.2", assetId]
        };
        SpeedrunFileManifest manifest = new()
        {
            Id = "files-runtime-patches-1578-multi",
            BuildId = buildId,
            RulesRevision = template.RulesRevision,
            Files =
            [
                new SpeedrunFileRule
                {
                    RelativePath = "hollow_knight_Data/Managed/Assembly-CSharp.dll",
                    Sha256 = ContentSha256("multi"),
                    Kind = SpeedrunFileKind.Tool,
                    AssetId = assetId,
                    AssetVersion = asset.Version
                }
            ]
        };
        var request = new SpeedrunProvisioningRequest
        {
            Catalog = new GameCatalog
            {
                SpeedrunTemplates = [template],
                SpeedrunAssets = [asset],
                SpeedrunFileManifests = [manifest]
            },
            TemplateId = templateId,
            SaveStatesMode = SpeedrunSaveStatesMode.Multi,
            InstanceRoot = Path.Combine(root, "instance"),
            TransactionRoot = Path.Combine(root, "transactions"),
            PackageCacheRoot = Path.Combine(root, "cache"),
            LocalPackagePaths = new Dictionary<string, string> { [assetId] = package }
        };

        await new SpeedrunEnvironmentProvisioner().ProvisionAsync(request);

        Assert.Equal("multi", await File.ReadAllTextAsync(target));
    }

    private SpeedrunProvisioningRequest Request(
        string package,
        string dllSha256,
        string downloadUrl = "https://example.invalid/Assembly-CSharp-1432-windows.zip")
    {
        const string buildId = "1.4.3.2";
        const string templateId = "runtime-patches-1432";
        const string assetId = "runtime-patches-1432-v1.0.2";
        var asset = new SpeedrunAsset
        {
            Id = assetId,
            Name = "AssemblyPatches",
            Version = "1.0.2",
            DownloadUrl = downloadUrl,
            SizeBytes = new FileInfo(package).Length,
            Sha256 = FileSha256(package),
            SupportedBuildIds = [buildId]
        };
        var template = new SpeedrunTemplate
        {
            Id = templateId,
            Name = "RuntimePatches 1.4.3.2",
            BuildId = buildId,
            IsOfficial = true,
            RulesRevision = RuntimePatchesPolicy.RulesRevision,
            FileManifestId = $"files-{templateId}",
            RequiredAssetIds = [assetId]
        };
        return new SpeedrunProvisioningRequest
        {
            Catalog = new GameCatalog
            {
                SpeedrunTemplates = [template],
                SpeedrunAssets = [asset],
                SpeedrunFileManifests =
                [
                    new SpeedrunFileManifest
                    {
                        Id = template.FileManifestId,
                        BuildId = buildId,
                        RulesRevision = template.RulesRevision,
                        Files =
                        [
                            new SpeedrunFileRule
                            {
                                RelativePath = "hollow_knight_Data/Managed/Assembly-CSharp.dll",
                                Sha256 = dllSha256,
                                Kind = SpeedrunFileKind.Tool,
                                AssetId = assetId,
                                AssetVersion = asset.Version
                            }
                        ]
                    }
                ]
            },
            TemplateId = templateId,
            InstanceRoot = Path.Combine(root, "instance"),
            TransactionRoot = Path.Combine(root, "transactions"),
            PackageCacheRoot = Path.Combine(root, "cache"),
            LocalPackagePaths = new Dictionary<string, string> { [assetId] = package }
        };
    }

    private string CreateInstanceFile(string content)
    {
        string path = Path.Combine(root, "instance", "hollow_knight_Data", "Managed", "Assembly-CSharp.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private string CreateZip(params (string Name, string Content)[] entries)
    {
        Directory.CreateDirectory(root);
        string path = Path.Combine(root, $"{Guid.NewGuid():N}.zip");
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach ((string name, string content) in entries)
        {
            ZipArchiveEntry entry = archive.CreateEntry(name);
            using Stream stream = entry.Open();
            byte[] bytes = Encoding.UTF8.GetBytes(content);
            stream.Write(bytes);
        }
        return path;
    }

    private string CreateDll(string content)
    {
        Directory.CreateDirectory(root);
        string path = Path.Combine(root, $"{Guid.NewGuid():N}.dll");
        File.WriteAllText(path, content);
        return path;
    }

    private static string ContentSha256(string content) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

    private static string FileSha256(string path)
    {
        using FileStream stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    public void Dispose()
    {
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
