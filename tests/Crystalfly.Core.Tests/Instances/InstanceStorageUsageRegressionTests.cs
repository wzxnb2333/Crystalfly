using System.Diagnostics;
using Crystalfly.Core.Instances;

namespace Crystalfly.Core.Tests.Instances;

public sealed class InstanceStorageUsageRegressionTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "crystalfly-usage-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Overlapping_roots_and_auxiliary_links_do_not_inflate_partial_savings()
    {
        if (!OperatingSystem.IsWindows()) return;
        var first = Directory.CreateDirectory(Path.Combine(root, "first")).FullName;
        var other = Directory.CreateDirectory(Path.Combine(root, "other")).FullName;
        var pool = Directory.CreateDirectory(Path.Combine(root, "pool")).FullName;
        var file = Path.Combine(first, "data.assets");
        File.WriteAllBytes(file, new byte[2 * 1024 * 1024]);
        Link("/H", Path.Combine(other, "data.assets"), file);
        Link("/H", Path.Combine(pool, "data.assets"), file);
        var single = InstanceStorageUsage.Measure([first, first + Path.DirectorySeparatorChar], [pool, Path.Combine(root, "optional")]);
        Assert.False(single.IsPartial);
        Assert.True(single.AllocatedBytes > 0);
        Assert.Equal(0, single.SharedSavingsBytes);

        var partial = InstanceStorageUsage.Measure([first, other, other, Path.Combine(root, "missing")], [pool, root]);
        Assert.True(partial.IsPartial);
        Assert.Equal(1, partial.UnreadableEntries);
        Assert.Equal(single.AllocatedBytes, partial.AllocatedBytes);
        Assert.Equal(single.AllocatedBytes, partial.SharedSavingsBytes);
    }

    [Fact]
    public void Skips_junctions_without_counting_their_target_or_reporting_an_access_error()
    {
        if (!OperatingSystem.IsWindows()) return;
        var game = Directory.CreateDirectory(Path.Combine(root, "game")).FullName;
        var external = Directory.CreateDirectory(Path.Combine(root, "external")).FullName;
        File.WriteAllBytes(Path.Combine(external, "save.dat"), new byte[1024 * 1024]);
        var junction = Path.Combine(game, "saves");
        Link("/J", junction, external);
        try
        {
            foreach (var path in new[] { game, junction })
            {
                var usage = InstanceStorageUsage.Measure([path], []);
                Assert.True(usage.IsPartial);
                Assert.Equal(0, usage.UnreadableEntries);
                Assert.Equal(1, usage.SkippedReparsePoints);
                Assert.Equal(0, usage.AllocatedBytes);
            }
        }
        finally
        {
            Directory.Delete(junction, recursive: false);
        }
        Assert.True(File.Exists(Path.Combine(external, "save.dat")));
    }

    [Fact]
    public void Case_distinct_entries_count_separately_but_directory_aliases_do_not()
    {
        if (!OperatingSystem.IsWindows()) return;
        var game = Directory.CreateDirectory(Path.Combine(root, "game")).FullName;
        var data = new byte[1024 * 1024];
        File.WriteAllBytes(Path.Combine(game, "A.assets"), data);
        var lower = Path.Combine(game, "a.assets");
        var single = InstanceStorageUsage.Measure([game], []);
        Assert.True(single.AllocatedBytes > 0);
        if (File.Exists(lower))
        {
            // A normal case-insensitive volume resolves both spellings to the same directory.
            var alias = Path.Combine(root, "GAME");
            if (Directory.Exists(alias)) Assert.Equal(single, InstanceStorageUsage.Measure([game, alias], []));
            return;
        }

        File.WriteAllBytes(lower, data);
        var both = InstanceStorageUsage.Measure([game, root], []);
        Assert.False(both.IsPartial);
        Assert.Equal(2 * single.AllocatedBytes, both.AllocatedBytes);
        Assert.Equal(0, both.SharedSavingsBytes);
    }

    private static void Link(string kind, string link, string target)
    {
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c mklink {kind} \"{link}\" \"{target}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true
        })!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }
}
