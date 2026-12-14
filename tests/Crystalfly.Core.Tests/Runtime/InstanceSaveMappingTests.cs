using System.ComponentModel;
using Crystalfly.Core.Models;
using Crystalfly.Core.Runtime;

namespace Crystalfly.Core.Tests.Runtime;

public sealed class InstanceSaveMappingTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("Crystalfly-Mapping-").FullName;
    private string Link => Path.Combine(root, "Hollow Knight");
    private string Save => Path.Combine(root, "save");

    [Theory]
    [InlineData(GameId.HollowKnight)]
    [InlineData(GameId.Silksong)]
    public void Blocked_existing_junction_retries_in_a_verified_profile_with_the_same_live_saves(GameId game)
    {
        if (!OperatingSystem.IsWindows()) return;
        var profile = Path.Combine(root, "profile");
        var folder = GameDefinition.Get(game).LocalLowDirectoryName;
        string Mapping(string path) => Path.Combine(path, "AppData", "LocalLow", "Team Cherry", folder);
        Directory.CreateDirectory(Save);
        var slot = Path.Combine(Save, "user1.dat");
        File.WriteAllText(slot, "previous");
        InstanceSaveProfile.Prepare(profile, Save, game);
        var old = Mapping(profile);
        string? SimulateBlockedOldMapping(DirectoryInfo link) => link.FullName == old
            ? throw new IOException("448", unchecked((int)0x800701C0)) : link.ResolveLinkTarget(true)?.FullName;

        var verified = InstanceSaveProfile.Prepare(profile, Save, game, SimulateBlockedOldMapping);
        Assert.NotEqual(profile, verified);
        Assert.Equal(Save, new DirectoryInfo(old).LinkTarget);
        Assert.Equal("previous", File.ReadAllText(Path.Combine(Mapping(verified), "user1.dat")));
        File.WriteAllText(Path.Combine(Mapping(verified), "user1.dat"), "next");
        Assert.Equal("next", File.ReadAllText(slot));
        Assert.Equal(verified, InstanceSaveProfile.Prepare(profile, Save, game, SimulateBlockedOldMapping));
        Assert.Equal(profile, InstanceSaveProfile.Prepare(profile, Save, game));
    }

    [Fact]
    public void Persistent_trust_failure_or_a_different_mapping_never_falls_back_to_unisolated_saves()
    {
        if (!OperatingSystem.IsWindows()) return;
        var profile = Path.Combine(root, "profile");
        Directory.CreateDirectory(Save);
        File.WriteAllText(Path.Combine(Save, "user1.dat"), "untouched");
        var other = Directory.CreateDirectory(Path.Combine(root, "other")).FullName;
        InstanceSaveProfile.Prepare(profile, Save, GameId.HollowKnight);
        static string? Block(DirectoryInfo _) => throw new Win32Exception(448);
        Assert.Throws<IOException>(() => InstanceSaveProfile.Prepare(profile, other, GameId.HollowKnight, Block));
        Assert.False(Directory.Exists(profile + ".remap"));
        var blocked = Assert.Throws<SaveMappingBlockedException>(() =>
            InstanceSaveProfile.Prepare(profile, Save, GameId.HollowKnight, Block));
        Assert.Equal(SaveMappingStage.VerifyNew, blocked.Stage);
        Assert.Empty(Directory.EnumerateFileSystemEntries(other));
        Assert.Equal("untouched", File.ReadAllText(Path.Combine(Save, "user1.dat")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Trust_failure_preserves_the_native_error_and_stage(bool native)
    {
        Exception original = native
            ? new Win32Exception(448)
            : new IOException("localized OS error", unchecked((int)0x800701C0));
        var error = Assert.Throws<SaveMappingBlockedException>(() =>
            InstanceSaveProfile.EnsureMapping(Link, Save, (_, _) => throw original));

        Assert.Equal(SaveMappingStage.Create, error.Stage);
        Assert.Same(original, error.InnerException);
        Assert.Equal(original.HResult, error.HResult);
        Assert.Empty(Directory.EnumerateFileSystemEntries(root));
    }

    [Fact]
    public void Unrelated_errors_are_not_relabelled_as_trust_failures()
    {
        var original = new IOException("448", unchecked((int)0x80070005));
        Assert.Same(original, Assert.Throws<IOException>(() =>
            InstanceSaveProfile.EnsureMapping(Link, Save, (_, _) => throw original)));
    }

    [Fact]
    public void A_creator_returning_a_plain_directory_is_rejected_even_on_first_launch()
    {
        Assert.Throws<IOException>(() =>
            InstanceSaveProfile.EnsureMapping(Link, Save, (link, _) => Directory.CreateDirectory(link)));
        Assert.True(Directory.Exists(Link));
    }

    [Fact]
    public void Existing_directory_is_not_replaced_or_cleaned_up()
    {
        Directory.CreateDirectory(Link);
        var marker = Path.Combine(Link, "user1.dat");
        File.WriteAllText(marker, "existing save");
        Assert.Throws<IOException>(() =>
            InstanceSaveProfile.EnsureMapping(Link, Save, (_, _) => Assert.Fail("Unexpected creation")));
        Assert.Equal("existing save", File.ReadAllText(marker));
    }

    public void Dispose()
    {
        foreach (var profile in new[] { "profile", "profile.remap" })
        foreach (var game in GameDefinition.All)
        {
            var mapping = Path.Combine(root, profile, "AppData", "LocalLow", "Team Cherry", game.LocalLowDirectoryName);
            if (new DirectoryInfo(mapping).LinkTarget is not null) Directory.Delete(mapping);
        }
        Directory.Delete(root, true);
    }
}
