using System.ComponentModel;
using Crystalfly.Core.Runtime;

namespace Crystalfly.Core.Tests.Runtime;

public sealed class InstanceSaveMappingTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("Crystalfly-Mapping-").FullName;
    private string Link => Path.Combine(root, "Hollow Knight");
    private string Save => Path.Combine(root, "save");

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

    public void Dispose() => Directory.Delete(root, true);
}
