using Crystalfly.App.ViewModels;
using Crystalfly.Core.Configuration;
using Crystalfly.Core.Instances;

namespace Crystalfly.App.Tests.ViewModels;

public sealed class InstanceStorageDisplayTests
{
    [Theory]
    [InlineData(UiLanguage.SimplifiedChinese, "共享节省", "无法读取", "重解析点", "未知")]
    [InlineData(UiLanguage.English, "Shared savings", "Unreadable", "Links skipped", "unknown")]
    public void Partial_measurements_keep_known_savings_without_claiming_a_complete_total(
        UiLanguage language, string label, string unreadable, string skipped, string unknown)
    {
        var loc = new LocalizationViewModel();
        loc.Apply(language);
        const long mib = 1024 * 1024;
        var usage = new InstanceStorageUsage(1024 * mib, 2 * mib - 1, 1);
        var partial = InstancesViewModel.FormatStorageUsage(usage, loc);
        Assert.Contains("≥ 1.00 GiB", partial.Usage);
        Assert.Contains($"{label} ≥ 1.99 MiB", partial.Savings);
        Assert.Contains(unreadable, partial.Savings);

        var linkOnly = usage with { UnreadableEntries = 0, SkippedReparsePoints = 1 };
        var links = InstancesViewModel.FormatStorageUsage(linkOnly, loc);
        Assert.Contains(skipped, links.Savings);
        Assert.DoesNotContain(unreadable, links.Savings);
        Assert.Contains("≥ 1.99 MiB", links.Savings);
        Assert.Contains(unknown, InstancesViewModel.FormatStorageUsage(usage with { SharedSavingsBytes = 0 }, loc).Savings);

        var mixed = usage with { SkippedReparsePoints = 1, SharedSavingsBytes = 4096 };
        var small = InstancesViewModel.FormatStorageUsage(mixed, loc);
        Assert.Contains("≥ 4.00 KiB", small.Savings);
        Assert.Contains(loc["StorageMixedSkipped"], small.Savings);

        var complete = InstancesViewModel.FormatStorageUsage(new(1024 * mib, 0, 0), loc);
        Assert.DoesNotContain("≥", complete.Usage);
        Assert.Equal($"{label}  0.00 MiB", complete.Savings);
    }
}
