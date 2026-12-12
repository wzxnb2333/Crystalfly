using System.Reflection;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Crystalfly.App.Tests.Ui;
using Crystalfly.App.ViewModels;
using Crystalfly.App.ViewModels.Dialogs;
using Crystalfly.App.Views;
using Crystalfly.App.Views.Dialogs;
using Crystalfly.Core.Configuration;
using Crystalfly.Core.Instances;
using Crystalfly.Core.Models;
using Crystalfly.Core.Snapshots;

namespace Crystalfly.App.Tests.ViewModels;

public sealed class InstanceRenameWorkflowTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "Crystalfly.Tests", Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData(InstancePurpose.General, "Manage")]
    [InlineData(InstancePurpose.OfficialSpeedrun, "Speedrun")]
    [InlineData(InstancePurpose.CustomSpeedrun, "Speedrun")]
    public async Task Rename_refreshes_selection_and_keeps_the_matching_workspace(InstancePurpose purpose, string expectedPage)
    {
        var original = await CreateInstanceAsync(purpose);
        await using var viewModel = CreateViewModel(original);

        await viewModel.Instances.RenameInstanceCommand.ExecuteAsync("新环境名称");

        Assert.Null(viewModel.ErrorMessage);
        Assert.False(viewModel.IsBusy);
        Assert.Equal(expectedPage, viewModel.CurrentPage);
        var selected = Assert.IsType<InstanceItemViewModel>(viewModel.SelectedInstance);
        Assert.Equal(original.Id, selected.Id);
        Assert.Equal("新环境名称", selected.Name);
        Assert.Equal(Path.Combine(root, "versions", "新环境名称"), selected.RootPath);
        Assert.Equal(original with { Name = selected.Name, RootPath = selected.RootPath }, selected.Record);
        Assert.False(Directory.Exists(original.RootPath));
        if (purpose is InstancePurpose.OfficialSpeedrun or InstancePurpose.CustomSpeedrun)
        {
            Assert.Equal(selected, viewModel.SelectedSpeedrunInstance);
            Assert.Equal(selected, Assert.Single(viewModel.Instances.SpeedrunInstances));
            Assert.Null(viewModel.SpeedrunReportPath);
        }
    }

    [AvaloniaTheory]
    [InlineData("rename")]
    [InlineData("selection-change")]
    [InlineData("save-draft")]
    [InlineData("config-draft")]
    public async Task Speedrun_rename_confirms_only_the_displayed_card_and_keeps_its_workspace(string scenario)
    {
        var target = await CreateInstanceAsync(InstancePurpose.CustomSpeedrun);
        var other = target with
        {
            Id = "other", Name = "Other",
            RootPath = Directory.CreateDirectory(Path.Combine(root, "versions", "Other")).FullName
        };
        await InstanceSidecar.SaveAsync(other);
        await using var vm = CreateViewModel(target);
        var otherItem = new InstanceItemViewModel(other, other.BuildId, "Vanilla", 0);
        vm.Instances.Instances.Add(otherItem);
        vm.Instances.SpeedrunInstances.Add(otherItem);
        vm.SelectedInstance = otherItem;
        var window = new MainWindow { Width = 1100, Height = 720 };
        window.Show();
        window.DataContext = vm;
        try
        {
            UiInteraction.Layout(window);
            var rename = Assert.Single(window.GetVisualDescendants().OfType<Button>(), button =>
                button.IsEffectivelyVisible && AutomationProperties.GetName(button) == vm.Loc["SpeedrunRename"]);
            UiInteraction.Click(window, rename);
            var dialog = Assert.Single(window.GetVisualDescendants().OfType<TextInputDialogView>());
            var prompt = Assert.IsType<TextInputDialogViewModel>(dialog.DataContext);
            Assert.Equal(target.Name, prompt.Text);
            if (scenario == "selection-change") vm.SelectedSpeedrunInstance = otherItem;
            if (scenario == "save-draft")
                vm.SaveEditor = new SaveEditorViewModel(new NamedSnapshotService(Path.Combine(root, "state")),
                    other.Id, null, "draft") { IsDirty = true };
            if (scenario == "config-draft")
                vm.GameConfig = new GameConfigViewModel(Path.Combine(root, "config")) { IsDirty = true };
            var input = Assert.Single(dialog.GetVisualDescendants().OfType<TextBox>());
            Assert.True(input.Focus());
            input.Text = "Renamed";
            UiInteraction.Key(window, Key.Enter, PhysicalKey.Enter);
            await UiInteraction.UntilAsync(() => !window.GetVisualDescendants().OfType<TextInputDialogView>().Any() && !vm.IsBusy);
            Assert.Equal(other, await InstanceSidecar.LoadAsync(other.RootPath));
            if (scenario == "rename")
            {
                Assert.Equal("Speedrun", vm.CurrentPage);
                Assert.Equal(vm.Loc["SpeedrunRename"], prompt.Title);
                Assert.Equal(target.Id, vm.SelectedSpeedrunInstance?.Id);
                Assert.Equal("Renamed", vm.SelectedSpeedrunInstance?.Name);
            }
            else
            {
                Assert.Equal(target, await InstanceSidecar.LoadAsync(target.RootPath));
                Assert.Equal(other.Id, vm.SelectedInstance?.Id);
                if (scenario == "save-draft") Assert.True(vm.SaveEditor?.IsDirty);
                if (scenario == "config-draft") Assert.True(vm.GameConfig?.IsDirty);
            }
        }
        finally
        {
            typeof(MainWindow).GetField("closeAfterDispose", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, true);
            window.Close();
        }
    }

    [Fact]
    public async Task Rejected_speedrun_rename_preserves_selection_and_shows_the_error()
    {
        var original = await CreateInstanceAsync(InstancePurpose.OfficialSpeedrun);
        Directory.CreateDirectory(Path.Combine(root, "versions", "Existing"));
        await using var viewModel = CreateViewModel(original);

        await viewModel.Instances.RenameInstanceCommand.ExecuteAsync("Existing");

        Assert.False(string.IsNullOrWhiteSpace(viewModel.ErrorMessage));
        Assert.False(viewModel.IsBusy);
        Assert.Equal("Speedrun", viewModel.CurrentPage);
        Assert.Equal(original, viewModel.SelectedSpeedrunInstance?.Record);
        Assert.Equal(original, await InstanceSidecar.LoadAsync(original.RootPath));
    }

    private async Task<InstanceRecord> CreateInstanceAsync(InstancePurpose purpose)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "versions", "Original")).FullName;
        var record = new InstanceRecord
        {
            Id = "rename-workflow",
            Name = "Original",
            RootPath = source,
            BuildId = purpose == InstancePurpose.CustomSpeedrun ? "1.0.30000" : "1.5.78.11833",
            GameId = purpose == InstancePurpose.CustomSpeedrun ? GameId.Silksong : GameId.HollowKnight,
            Purpose = purpose,
            SpeedrunTemplateId = purpose == InstancePurpose.OfficialSpeedrun ? "runtime-patches-1578" : null,
            SpeedrunRulesRevision = "test-rules",
            CreatedAt = DateTimeOffset.UtcNow
        };
        await InstanceSidecar.SaveAsync(record);
        return record;
    }

    private MainViewModel CreateViewModel(InstanceRecord record)
    {
        var viewModel = new MainViewModel(Path.Combine(root, "app-data"));
        SetPrivateField(viewModel, "settings", new CrystalflySettings { SelectedGameId = record.GameId, OfflineMode = true });
        SetPrivateField(viewModel, "sharedLocalLowPathOverride", Path.Combine(root, "local-low"));
        SetPrivateField(viewModel, "instanceDiscovery",
            new Func<string, GameCatalog, CancellationToken, Task<IReadOnlyList<InstanceRecord>>>(
                async (versionRoot, _, cancellationToken) =>
                {
                    var records = new List<InstanceRecord>();
                    foreach (string directory in Directory.EnumerateDirectories(versionRoot))
                    {
                        if (await InstanceSidecar.LoadAsync(directory, cancellationToken) is { } discovered)
                        {
                            records.Add(discovered);
                        }
                    }
                    return records;
                }));
        viewModel.VersionRoot = Path.Combine(root, "versions");
        var item = new InstanceItemViewModel(record, record.BuildId, "Vanilla", 0);
        viewModel.Instances.Instances.Add(item);
        viewModel.SelectedInstance = item;
        if (record.Purpose is InstancePurpose.OfficialSpeedrun or InstancePurpose.CustomSpeedrun)
        {
            viewModel.Instances.SpeedrunInstances.Add(item);
            viewModel.SelectedSpeedrunInstance = item;
            viewModel.CurrentPage = "Speedrun";
            viewModel.SpeedrunReportPath = Path.Combine(record.RootPath, "old-report.json");
        }
        return viewModel;
    }

    private static void SetPrivateField(MainViewModel viewModel, string name, object value)
    {
        var field = typeof(MainViewModel).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        field.SetValue(viewModel, value);
    }

    public void Dispose()
    {
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
