using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Crystalfly.Core.Catalog;
using Crystalfly.Core.Instances;
using Crystalfly.Core.Models;

namespace Crystalfly.Core.Tests.Instances;

public sealed class BuildFingerprintServiceTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), $"crystalfly-fingerprint-{Guid.NewGuid():N}");

    [Fact]
    public Task Silksong_declared_version_is_read_without_marking_the_build_verified() =>
        CheckDeclaredVersionAsync("1.0.28324",
            path => File.Copy(typeof(BuildFingerprintServiceTests).Assembly.Location, path));

    [Theory]
    [InlineData("1.0.30000")]
    [InlineData("1.1.33339")]
    public Task Silksong_current_and_legacy_patches_have_an_unverified_declared_version(string version) =>
        CheckDeclaredVersionAsync(version, path => WriteVersionAssembly(path, version));

    private async Task CheckDeclaredVersionAsync(string version, Action<string> writeAssembly)
    {
        var game = Path.Combine(root, "silksong");
        var managed = Path.Combine(game, GameDefinition.Silksong.DataDirectoryName, "Managed");
        Directory.CreateDirectory(managed);
        writeAssembly(Path.Combine(managed, "Assembly-CSharp.dll"));
        await File.WriteAllTextAsync(Path.Combine(game, GameDefinition.Silksong.ExecutableName), "game");
        await File.WriteAllTextAsync(Path.Combine(game, GameDefinition.Silksong.GlobalGameManagersPath), "data");

        var instance = Assert.Single(await InstanceImportService.DiscoverAsync(root, new GameCatalog()));
        Assert.Equal(version, instance.DeclaredVersion);
        Assert.Equal("unknown", instance.BuildId);
        Assert.Equal(instance, await InstanceSidecar.LoadAsync(game));

        await File.WriteAllTextAsync(Path.Combine(managed, "Assembly-CSharp.dll"), "broken assembly");
        var refreshed = Assert.Single(await InstanceImportService.DiscoverAsync(root, new GameCatalog()));
        Assert.Null(refreshed.DeclaredVersion);
        Assert.Equal(instance.Id, refreshed.Id);
        Assert.Equal("unknown", refreshed.BuildId);
    }

    [Theory]
    [InlineData("1.1.33339.0")]
    [InlineData("1.1.bad")]
    [InlineData("1.1")]
    [InlineData("2.0.33339")]
    [InlineData("1.1.３３３３９")]
    public void Silksong_declared_version_rejects_other_shapes_and_major_versions(string version)
    {
        var managed = Path.Combine(root, GameDefinition.Silksong.DataDirectoryName, "Managed");
        Directory.CreateDirectory(managed);
        WriteVersionAssembly(Path.Combine(managed, "Assembly-CSharp.dll"), version);

        Assert.Null(BuildFingerprintService.ReadDeclaredVersion(root, GameId.Silksong));
    }

    private static void WriteVersionAssembly(string path, string version)
    {
        var metadata = new MetadataBuilder();
        metadata.AddModule(0, metadata.GetOrAddString("Assembly-CSharp.dll"), metadata.GetOrAddGuid(Guid.NewGuid()), default, default);
        metadata.AddAssembly(metadata.GetOrAddString("Assembly-CSharp"), new Version(1, 0), default, default, 0, AssemblyHashAlgorithm.None);
        var fields = MetadataTokens.FieldDefinitionHandle(1);
        var methods = MetadataTokens.MethodDefinitionHandle(1);
        metadata.AddTypeDefinition(TypeAttributes.NotPublic, default, metadata.GetOrAddString("<Module>"), default, fields, methods);
        metadata.AddTypeDefinition(TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed,
            default, metadata.GetOrAddString("Constants"), default, fields, methods);
        var signature = new BlobBuilder();
        new BlobEncoder(signature).FieldSignature().String();
        var field = metadata.AddFieldDefinition(FieldAttributes.Public | FieldAttributes.Static | FieldAttributes.Literal | FieldAttributes.HasDefault,
            metadata.GetOrAddString("GAME_VERSION"), metadata.GetOrAddBlob(signature));
        metadata.AddConstant(field, version);

        var image = new BlobBuilder();
        new ManagedPEBuilder(PEHeaderBuilder.CreateLibraryHeader(), new MetadataRootBuilder(metadata), new BlobBuilder())
            .Serialize(image);
        using var stream = File.Create(path);
        image.WriteContentTo(stream);
    }

    [Fact]
    public async Task Launch_fingerprint_changes_for_game_code_loader_files_and_doorstop_configuration()
    {
        Directory.CreateDirectory(Path.Combine(root, GameDefinition.Silksong.DataDirectoryName, "Managed"));
        Directory.CreateDirectory(Path.Combine(root, "BepInEx", "core"));
        await File.WriteAllTextAsync(Path.Combine(root, GameDefinition.Silksong.ExecutableName), "game");
        await File.WriteAllTextAsync(Path.Combine(root, GameDefinition.Silksong.GlobalGameManagersPath), "data");
        var fingerprint = await BuildFingerprintService.CalculateAsync(root, GameId.Silksong);
        var previous = await BuildFingerprintService.CalculateLaunchFingerprintAsync(root, fingerprint);
        foreach (var relative in new[] { "Hollow Knight Silksong_Data/Managed/Assembly-CSharp.dll", "BepInEx/core/BepInEx.dll", "doorstop_config.ini" })
        {
            await File.WriteAllTextAsync(Path.Combine(root, relative), "changed");
            var changed = await BuildFingerprintService.CalculateLaunchFingerprintAsync(root, fingerprint);
            Assert.NotEqual(previous, changed);
            previous = changed;
        }
    }

    [Fact]
    public void FindBuild_distinguishes_verified_12459_from_12620_despite_shared_player_binaries()
    {
        var catalog = EmbeddedCatalog.Load();
        var fingerprint = new BuildFingerprint
        {
            ExecutableSha256 = "7961BBA7243CE322163AD6B0DDFD6EF701413020B92AD0D98502526A396171B0",
            UnityPlayerSha256 = "8F2D601F8D3C7F4D29D80BA786C0BE873102BB7E6041EB03964A90B99724D90B",
            GlobalGameManagersSha256 = "C9720F4B34131058C97766A9A92A1C4FFCE3B407647DE192C6D4DF46253EAFA9"
        };

        Assert.Equal("1.5.12459", BuildFingerprintService.FindBuild(catalog.Builds, fingerprint)?.Id);
        var laterBuild = catalog.Builds.Single(build => build.Id == "1.5.12620.0");
        Assert.Equal(fingerprint.ExecutableSha256, laterBuild.ExecutableSha256);
        Assert.Equal(fingerprint.UnityPlayerSha256, laterBuild.UnityPlayerSha256);
        Assert.Equal("1.5.12620.0", BuildFingerprintService.FindBuild(catalog.Builds,
            fingerprint with { GlobalGameManagersSha256 = laterBuild.GlobalGameManagersSha256 })?.Id);
        Assert.Null(BuildFingerprintService.FindBuild(catalog.Builds,
            fingerprint with { GlobalGameManagersSha256 = new string('0', 64) }));
    }

    public void Dispose()
    {
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
