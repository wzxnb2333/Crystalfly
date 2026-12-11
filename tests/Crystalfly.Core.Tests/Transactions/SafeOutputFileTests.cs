using System.Diagnostics;
using Crystalfly.Core.Transactions;

namespace Crystalfly.Core.Tests.Transactions;

public sealed class SafeOutputFileTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "Crystalfly.SafeOutputFile.Tests", Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("relative.zip")]
    [InlineData(@"\root-relative.zip")]
    [InlineData("C:drive-relative.zip")]
    [InlineData(@"\\?\C:\temp\out.zip")]
    [InlineData(@"\\.\C:\temp\out.zip")]
    [InlineData(@"\\server\share")]
    public void PrepareDestination_rejects_unqualified_device_and_bare_unc_paths(string badPath)
    {
        Assert.ThrowsAny<ArgumentException>(() => SafeOutputFile.PrepareDestination(badPath));
    }

    [Fact]
    public void PrepareDestination_rejects_directory_targets_reserved_names_ads_and_missing_parent()
    {
        var dir = Directory.CreateDirectory(Path.Combine(root, "out")).FullName;
        Assert.Throws<IOException>(() => SafeOutputFile.PrepareDestination(dir));
        Assert.Throws<ArgumentException>(() => SafeOutputFile.PrepareDestination(dir + Path.DirectorySeparatorChar));
        Assert.Throws<ArgumentException>(() => SafeOutputFile.PrepareDestination(Path.Combine(dir, "CON")));
        Assert.Throws<ArgumentException>(() => SafeOutputFile.PrepareDestination(Path.Combine(dir, "export.zip:stream")));
        Assert.Throws<DirectoryNotFoundException>(() =>
            SafeOutputFile.PrepareDestination(Path.Combine(dir, "missing", "export.zip"), createParentDirectory: false));

        var created = SafeOutputFile.PrepareDestination(Path.Combine(dir, "nested", "export.zip"), createParentDirectory: true);
        Assert.True(Directory.Exists(Path.GetDirectoryName(created)!));
    }

    [Fact]
    public void PrepareDestination_normalizes_forbidden_root_and_rejects_containment()
    {
        var managed = Directory.CreateDirectory(Path.Combine(root, "storage", "instances")).FullName;
        var unnormalizedForbidden = Path.Combine(root, "storage", ".", "other", "..", "instances").Replace('\\', '/');
        var inside = Path.Combine(managed, "inst-1", "export.zip");
        Directory.CreateDirectory(Path.GetDirectoryName(inside)!);

        Assert.Throws<InvalidOperationException>(() =>
            SafeOutputFile.PrepareDestination(inside, forbiddenRoot: unnormalizedForbidden));
    }

    [Fact]
    public void PrepareDestination_rejects_reparse_point_parent_directory()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var external = Directory.CreateDirectory(Path.Combine(root, "external")).FullName;
        var links = Directory.CreateDirectory(Path.Combine(root, "links")).FullName;
        var junction = Path.Combine(links, "escape-dir");
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c mklink /J \"{junction}\" \"{external}\"",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        })!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);

        Assert.Throws<IOException>(() =>
            SafeOutputFile.PrepareDestination(Path.Combine(junction, "out.zip")));
    }

    [Fact]
    public void TryDeleteFile_removes_temp_file_and_does_not_throw_when_locked_or_missing()
    {
        var dir = Directory.CreateDirectory(Path.Combine(root, "cleanup")).FullName;
        var temp = Path.Combine(dir, "staged.tmp");
        File.WriteAllText(temp, "data");
        SafeOutputFile.TryDeleteFile(temp);
        Assert.False(File.Exists(temp));

        SafeOutputFile.TryDeleteFile(temp);

        var locked = Path.Combine(dir, "locked.tmp");
        using (var stream = new FileStream(locked, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
        {
            SafeOutputFile.TryDeleteFile(locked);
        }
        SafeOutputFile.TryDeleteFile(locked);
        Assert.False(File.Exists(locked));
    }

    public void Dispose()
    {
        if (!Directory.Exists(root))
        {
            return;
        }

        foreach (var dir in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories))
        {
            if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0)
            {
                Directory.Delete(dir, recursive: false);
            }
        }
        Directory.Delete(root, recursive: true);
    }
}
