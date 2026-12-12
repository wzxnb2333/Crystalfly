using System.Net;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Crystalfly.App.Downloads;
using Crystalfly.App.ViewModels;
using Crystalfly.App.ViewModels.Dialogs;
using Crystalfly.App.Views;
using Crystalfly.App.Views.Dialogs;
using Crystalfly.Core.Configuration;
using Crystalfly.Core.Models;
using Crystalfly.Core.Networking;
using Crystalfly.Core.Packages;
using Crystalfly.Core.Runtime;
using Crystalfly.Core.Serialization;
using Crystalfly.Core.Thunderstore;

namespace Crystalfly.App.Tests.Ui;

public sealed class LaunchDependencyRepairTests
{
    [AvaloniaFact]
    public async Task Launch_warning_cannot_acknowledge_or_force_a_different_instance()
    {
        await using var f = await Fixture.CreateAsync(GameId.HollowKnight);
        f.Model.LaunchPreflight = new(true, true, true, true, [f.Issue with { Severity = LaunchIssueSeverity.Warning }]);
        UiInteraction.Layout(f.Window);
        UiInteraction.Click(f.Window, f.Window.FindControl<Button>("LaunchIssuesButton")!);
        await UiInteraction.UntilAsync(() => f.Find<LaunchIssuesDialogView>() is not null);
        var issues = f.Find<LaunchIssuesDialogView>()!;
        var dialog = Assert.IsType<LaunchIssuesDialogViewModel>(issues.DataContext);
        Assert.True(dialog.ShowDoNotRemind);
        dialog.DoNotRemind = true;
        f.SetTarget(f.Target with { RootPath = Path.Combine(f.Root, "another-library", f.Target.Id) });
        UiInteraction.Click(f.Window, ButtonFor(issues, dialog.ForceLaunchCommand));
        await UiInteraction.UntilAsync(() => !issues.IsAttachedToVisualTree());
        Assert.Null(f.Model.AcknowledgeLaunchWarningsCommand.ExecutionTask);
        Assert.Null(f.Model.ForceLaunchGameCommand.ExecutionTask);
        Assert.Equal(0, f.Launches);
    }

    [AvaloniaTheory]
    [InlineData(GameId.Silksong, false)]
    [InlineData(GameId.Silksong, true)]
    [InlineData(GameId.HollowKnight, false)]
    [InlineData(GameId.HollowKnight, true)]
    public async Task Launch_issue_completes_required_mods_in_one_action_and_never_launches(GameId game, bool keyboard)
    {
        await using var f = await Fixture.CreateAsync(game);
        if (keyboard) f.Model.SelectedLanguage = new(UiLanguage.English, "English");
        var launch = f.Window.FindControl<StackPanel>("LaunchPrimaryActions")!.Children.OfType<Button>().First();
        UiInteraction.Click(f.Window, launch);
        await UiInteraction.UntilAsync(() => f.Find<LaunchIssuesDialogView>() is not null);
        var issues = f.Find<LaunchIssuesDialogView>()!;
        var dialog = Assert.IsType<LaunchIssuesDialogViewModel>(issues.DataContext);
        var cancel = ButtonFor(issues, dialog.CancelCommand);
        await UiInteraction.UntilAsync(() => ReferenceEquals(f.Window.FocusManager!.GetFocusedElement(), cancel));
        var repair = ButtonFor(issues, dialog.RepairDependenciesCommand);
        Assert.Equal(keyboard ? "Install required mods" : "一键补全", repair.Content);
        Assert.True(repair.IsEffectivelyVisible && repair.IsEnabled,
            $"Repair gate failed: pending={f.Model.IsInstanceInspectionPending}, busy={f.Model.IsBusy}, "
            + $"running={f.Model.IsSelectedInstanceRunning}, roots={f.Model.ModManagement.InstalledMods.Count}, "
            + (game == GameId.HollowKnight ? string.Join(" | ", f.Model.ModManagement.CreateModDependencyRepairPlan().Items.Select(item => item.Reason)) : ""));
        Assert.Empty(f.Queue.Groups);
        UiInteraction.Capture(f.Window, $"launch-repair-{game}-issues");
        if (keyboard)
        {
            UiInteraction.Key(f.Window, Key.Tab, PhysicalKey.Tab);
            Assert.Same(repair, f.Window.FocusManager!.GetFocusedElement());
            UiInteraction.Key(f.Window, Key.Space, PhysicalKey.Space);
        }
        else UiInteraction.Click(f.Window, repair);
        await UiInteraction.UntilAsync(() => f.Queue.Groups.Count != 0 || f.Model.Thunderstore.Error is not null);
        Assert.Null(f.Model.Thunderstore.Error);
        var group = Assert.Single(f.Queue.Groups);
        Assert.Equal(f.Target.Id, group.TargetInstanceId);
        Assert.Equal(f.Target.RootPath, group.TargetInstanceRoot);
        Assert.Null(f.Find<ThunderstoreConfirmationDialogView>());
        Assert.Null(f.Find<DependencyPlanDialogView>());
        if (game == GameId.Silksong)
        {
            Assert.False(group.ThunderstoreRepair);
            Assert.True(Assert.Single(group.ThunderstorePlan!.Packages, p => p.Package.FullName == "Author-Main").KeepInstalled);
            Assert.Contains(group.ThunderstorePlan.PackagesToFetch, p => p.Package.FullName == "Author-Library");
        }
        else
        {
            Assert.Equal(DownloadQueueGroupKind.ModDependencyRepair, group.Kind);
            Assert.Equal("Author-Library", Assert.Single(group.Items).PackageId);
        }
        Assert.Null(f.Model.ForceLaunchGameCommand.ExecutionTask);
        Assert.Null(f.Model.LaunchGameCommand.ExecutionTask);
        Assert.Equal(0, f.Launches);
        Assert.Equal(0, f.NetworkCalls);
    }

    [AvaloniaTheory]
    [InlineData(GameId.Silksong, false)]
    [InlineData(GameId.Silksong, true)]
    [InlineData(GameId.HollowKnight, false)]
    [InlineData(GameId.HollowKnight, true)]
    [InlineData(GameId.Silksong, true, true)]
    [InlineData(GameId.Silksong, false, false, true)]
    public async Task Mod_page_previews_only_dependencies_and_never_requests_removal(
        GameId game, bool confirm, bool useWrench = false, bool graph = false)
    {
        await using var f = await Fixture.CreateAsync(game);
        f.Model.CurrentPage = "Manage";
        f.Model.CurrentManageTab = "Mods";
        if (game == GameId.Silksong)
            await UiInteraction.UntilAsync(() => f.Model.Thunderstore.HasRequiredModIssues && !f.Model.Thunderstore.IsLoading);
        var manager = f.Window.FindControl<ThunderstoreView>("ThunderstoreManager")!;
        var repair = game == GameId.Silksong
            ? manager.FindControl<Button>("RepairInstalledDependenciesButton")!
            : f.Window.FindControl<Button>("RepairHkDependenciesButton")!;
        if (graph)
        {
            f.Model.Thunderstore.ShowInstalledGraphCommand.Execute(null);
            UiInteraction.Layout(f.Window);
            Assert.False(repair.IsEffectivelyVisible);
            repair = manager.FindControl<Button>("RepairGraphDependenciesButton")!;
        }
        else if (useWrench)
        {
            f.Model.Thunderstore.SelectedInstalled = f.Model.Thunderstore.Installed.Single(item => item.FullName == "Author-Main");
            UiInteraction.Layout(f.Window);
            repair = ButtonFor(manager.FindControl<Border>("InstalledDetails")!, f.Model.Thunderstore.PreviewRepairCommand);
        }
        UiInteraction.Click(f.Window, repair);
        await UiInteraction.UntilAsync(() => f.Find<ThunderstoreConfirmationDialogView>() is not null
            || f.Find<DependencyPlanDialogView>() is not null || f.Model.Thunderstore.Error is not null);
        Assert.Null(f.Model.Thunderstore.Error);
        Assert.Empty(f.Queue.Groups);
        Assert.Null(f.Model.ForceLaunchGameCommand.ExecutionTask);
        Assert.Null(f.Model.LaunchGameCommand.ExecutionTask);
        Control preview;
        Button action;
        Button dismiss;
        if (game == GameId.Silksong)
        {
            preview = f.Find<ThunderstoreConfirmationDialogView>()!;
            var vm = Assert.IsType<ThunderstoreConfirmationDialogViewModel>(preview.DataContext);
            Assert.False(vm.Model.HasUninstallConfirmation);
            Assert.DoesNotContain(vm.Model.PlanItems, item => item.FullName == "Author-Main");
            Assert.Single(vm.Model.InstallTargets);
            Assert.Equal(f.Model.Loc["TsConfirmInstall"], vm.Model.ConfirmInstallText);
            Assert.Equal(f.Target.Name, vm.Model.InstallTargetName);
            action = ButtonFor(preview, vm.Model.ConfirmInstallCommand);
            dismiss = ButtonFor(preview, vm.CancelCommand);
        }
        else
        {
            preview = f.Find<DependencyPlanDialogView>()!;
            var vm = Assert.IsType<DependencyPlanDialogViewModel>(preview.DataContext);
            Assert.False(vm.IsDangerous);
            Assert.DoesNotContain(vm.Nodes, node => node.Action == f.Model.Loc["WillDelete"]);
            Assert.Contains(vm.Nodes, node => node.ModId == "Author-Main" && node.PrerequisiteIds!.Contains("Author-Library"));
            action = ButtonFor(preview, vm.ConfirmCommand);
            dismiss = ButtonFor(preview, vm.CancelCommand);
        }
        await UiInteraction.UntilAsync(() => ReferenceEquals(f.Window.FocusManager!.GetFocusedElement(), dismiss));
        UiInteraction.Capture(f.Window, $"launch-repair-{game}-preview");
        UiInteraction.Click(f.Window, confirm ? action : dismiss);
        await UiInteraction.UntilAsync(() => !preview.IsAttachedToVisualTree());
        if (confirm)
        {
            await UiInteraction.UntilAsync(() => f.Queue.Groups.Count == 1);
            var group = Assert.Single(f.Queue.Groups);
            Assert.Equal(f.Target.Id, group.TargetInstanceId);
            Assert.Equal(f.Target.RootPath, group.TargetInstanceRoot);
            if (game == GameId.Silksong)
            {
                var root = Assert.Single(group.ThunderstorePlan!.Packages, item => item.Package.FullName == "Author-Main");
                Assert.Equal("1.0.0", root.Version.VersionNumber);
                Assert.Contains(group.ThunderstorePlan.Packages, item => item.Package.FullName == "Author-Library");
                Assert.True(group.ThunderstorePlan.IsDependencyRepair);
                Assert.False(group.ThunderstoreRepair);
            }
        }
        else Assert.Empty(f.Queue.Groups);
        Assert.Equal(0, f.Launches);
        Assert.Equal(0, f.NetworkCalls);
    }

    [AvaloniaTheory]
    [InlineData("missing")]
    [InlineData("pinned")]
    [InlineData("root-version")]
    public async Task Unresolved_and_pinned_conflicts_report_error_without_installing(string failure)
    {
        await using var f = await Fixture.CreateAsync(GameId.Silksong, failure);
        UiInteraction.Click(f.Window, f.Window.FindControl<Button>("LaunchIssuesButton")!);
        await UiInteraction.UntilAsync(() => f.Find<LaunchIssuesDialogView>() is not null);
        var issues = f.Find<LaunchIssuesDialogView>()!;
        var vm = Assert.IsType<LaunchIssuesDialogViewModel>(issues.DataContext);
        UiInteraction.Click(f.Window, ButtonFor(issues, vm.RepairDependenciesCommand));
        await UiInteraction.UntilAsync(() => f.Model.Thunderstore.Error is not null);
        Assert.Contains(failure == "root-version" ? "Author-Main" : "Author-Library", f.Model.Thunderstore.Error);
        Assert.False(f.Model.Thunderstore.HasPlan);
        Assert.Null(f.Find<ThunderstoreConfirmationDialogView>());
        Assert.Empty(f.Queue.Groups);
        Assert.Equal(0, f.Launches);
        Assert.Equal(0, f.NetworkCalls);
    }

    [AvaloniaTheory]
    [InlineData(GameId.Silksong)]
    [InlineData(GameId.HollowKnight)]
    public async Task Stale_instance_cannot_receive_one_click_repair(GameId game)
    {
        await using var f = await Fixture.CreateAsync(game);
        UiInteraction.Click(f.Window, f.Window.FindControl<Button>("LaunchIssuesButton")!);
        await UiInteraction.UntilAsync(() => f.Find<LaunchIssuesDialogView>() is not null);
        var issues = f.Find<LaunchIssuesDialogView>()!;
        f.SetTarget(f.Target with { Id = "other", RootPath = Path.Combine(f.Root, "other") });
        UiInteraction.Click(f.Window, ButtonFor(issues, ((LaunchIssuesDialogViewModel)issues.DataContext!).RepairDependenciesCommand));
        await UiInteraction.UntilAsync(() => !issues.IsAttachedToVisualTree());
        Assert.Empty(f.Queue.Groups);
        Assert.Equal(0, f.Launches);
    }

    [AvaloniaFact]
    public async Task Missing_hk_package_identifies_the_dependency_instead_of_silently_hiding_the_action()
    {
        await using var f = await Fixture.CreateAsync(GameId.HollowKnight, "missing");
        UiInteraction.Click(f.Window, f.Window.FindControl<Button>("LaunchIssuesButton")!);
        await UiInteraction.UntilAsync(() => f.Find<LaunchIssuesDialogView>() is not null);
        var view = f.Find<LaunchIssuesDialogView>()!;
        var vm = Assert.IsType<LaunchIssuesDialogViewModel>(view.DataContext);
        UiInteraction.Click(f.Window, ButtonFor(view, vm.RepairDependenciesCommand));
        await UiInteraction.UntilAsync(() => f.Model.ErrorMessage is not null);
        Assert.Contains("Author-Library", f.Model.ErrorMessage);
        Assert.Empty(f.Queue.Groups);
        Assert.Equal(0, f.Launches);
    }

    [AvaloniaTheory]
    [InlineData("unrelated")]
    [InlineData("resolved")]
    [InlineData("unmanaged")]
    [InlineData("running")]
    public async Task Non_actionable_diagnostics_do_not_offer_repair(string condition)
    {
        await using var f = await Fixture.CreateAsync(GameId.Silksong);
        if (condition == "unrelated") f.Model.LaunchPreflight = new(true, true, false, true,
            [f.Issue with { SubjectModId = "Another-Mod" }]);
        if (condition == "resolved") f.Model.ModManagement.InstalledMods.Add(new(f.DependencyReceipt, null, () => { }));
        if (condition == "unmanaged") f.Model.ModManagement.InstalledMods.Clear();
        if (condition == "running")
            ((HashSet<string>)typeof(MainViewModel).GetField("runningInstancePaths", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(f.Model)!).Add(f.Target.RootPath);
        UiInteraction.Click(f.Window, f.Window.FindControl<Button>("LaunchIssuesButton")!);
        await UiInteraction.UntilAsync(() => f.Find<LaunchIssuesDialogView>() is not null);
        var view = f.Find<LaunchIssuesDialogView>()!;
        var vm = Assert.IsType<LaunchIssuesDialogViewModel>(view.DataContext);
        Assert.False(vm.CanRepairDependencies);
        Assert.False(ButtonFor(view, vm.RepairDependenciesCommand).IsEffectivelyVisible);
        Assert.False(vm.RepairDependenciesCommand.CanExecute(null));
        UiInteraction.Click(f.Window, ButtonFor(view, vm.CancelCommand));
        Assert.Empty(f.Queue.Groups);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Disabled_dependency_repair_locks_target_and_keeps_installed_root_version(bool resolveBeforeClick)
    {
        await using var f = await Fixture.CreateAsync(GameId.Silksong, "disabled");
        var receiptPath = Path.Combine(f.Target.RootPath, ThunderstoreInstallService.MetadataDirectory, "installed.json");
        if (resolveBeforeClick)
        {
            var state = await AtomicJsonStore.ReadAsync<ThunderstoreInstallState>(receiptPath);
            await AtomicJsonStore.WriteAsync(receiptPath, state with { Packages = state.Packages
                .Select(package => package with { Enabled = true }).ToArray() });
        }
        var before = await File.ReadAllBytesAsync(receiptPath);
        await f.Model.Thunderstore.RefreshCommand.ExecuteAsync(null);
        f.Model.Thunderstore.SelectedPackage = f.Model.Thunderstore.Packages.Single(package => package.FullName == "Author-Library");
        await f.Model.Thunderstore.PreviewLaunchDependencyRepairAsync(f.Target, [f.Issue]);
        Assert.Null(f.Model.Thunderstore.Error);
        Assert.Equal(!resolveBeforeClick, f.Model.Thunderstore.HasPlan);
        Assert.Empty(f.Queue.Groups);
        if (!resolveBeforeClick)
        {
            await f.Model.Thunderstore.SelectInstallTargetAsync(f.Target with
                { Id = "other", RootPath = Path.Combine(f.Root, "other") });
            Assert.Equal(f.Model.Loc["TsTargetChanged"], f.Model.Thunderstore.Error);
            Assert.Equal(f.Target.Name, f.Model.Thunderstore.InstallTargetName);
            await f.Model.Thunderstore.ConfirmInstallCommand.ExecuteAsync(null);
            Assert.Null(f.Model.Thunderstore.Error);
            var group = Assert.Single(f.Queue.Groups);
            Assert.Equal(f.Target.Id, group.TargetInstanceId);
            Assert.Contains("Author-Library", group.ThunderstorePlan!.RequiredEnabled);
            Assert.Equal("1.0.0", group.ThunderstorePlan.Packages.Single(item => item.Package.FullName == "Author-Main").Version.VersionNumber);
            Assert.False(group.ThunderstoreRepair);
        }
        Assert.Equal(before, await File.ReadAllBytesAsync(receiptPath));
        Assert.Equal(0, f.NetworkCalls);
    }

    [AvaloniaFact]
    public async Task Silksong_queue_conflict_keeps_the_repair_preview_instead_of_reporting_success()
    {
        using var policy = new NetworkPolicy(isOffline: true);
        await using var f = await Fixture.CreateAsync(GameId.Silksong, "disabled", policy);
        var catalog = await AtomicJsonStore.ReadAsync<ThunderstoreCatalog>(Path.Combine(f.Root, "catalog.json"));
        var installed = await AtomicJsonStore.ReadAsync<ThunderstoreInstallState>(
            Path.Combine(f.Target.RootPath, ThunderstoreInstallService.MetadataDirectory, "installed.json"));
        var loaderOnly = new ThunderstoreDependencyResolver(catalog).Resolve(
            f.Target.GameId, f.Target.BuildId,
            [(SilksongLoaderAdapter.PackageName, SilksongLoaderAdapter.PackageVersion)], installed.Packages);
        Assert.DoesNotContain("Author-Library", loaderOnly.RequiredEnabled);
        var existing = ThunderstoreQueueExecutor.Create(f.Target, loaderOnly, "Loader", repair: false);
        await f.Queue.EnqueueAsync(existing);

        var market = f.Model.Thunderstore;
        await market.PreviewLaunchDependencyRepairAsync(f.Target, [f.Issue]);
        Assert.True(market.HasPlan);
        await market.ConfirmInstallCommand.ExecuteAsync(null);

        Assert.Equal(f.Model.Loc["TsQueueConflict"], market.Error);
        Assert.True(market.HasPlan);
        Assert.Equal(existing.Id, Assert.Single(f.Queue.Groups).Id);
        Assert.Equal(0, f.NetworkCalls);
    }

    private static Button ButtonFor(Control view, object command) => view.GetVisualDescendants().OfType<Button>()
        .Single(button => ReferenceEquals(button.Command, command));

    private sealed class Fixture : IAsyncDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "Crystalfly.LaunchRepair", Guid.NewGuid().ToString("N"));
        public MainViewModel Model { get; private set; } = null!;
        public MainWindow Window { get; private set; } = null!;
        public DownloadQueueService Queue { get; private set; } = null!;
        public InstanceRecord Target { get; private set; } = null!;
        public LaunchPreflightIssue Issue { get; private set; } = null!;
        public InstalledModReceipt DependencyReceipt { get; private set; } = null!;
        private HttpClient client = null!;
        public int Launches { get; private set; }
        public int NetworkCalls { get; private set; }
        public T? Find<T>() where T : Control => Window.GetVisualDescendants().OfType<T>().FirstOrDefault();
        public void SetTarget(InstanceRecord record) => typeof(MainViewModel)
            .GetField("<SelectedInstance>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(Model, new InstanceItemViewModel(record, record.BuildId, "loader", 1));

        public static async Task<Fixture> CreateAsync(GameId game, string? failure = null, INetworkPolicy? queuePolicy = null)
        {
            var f = new Fixture();
            await CrystalflySettingsStore.SaveAsync(Path.Combine(f.Root, "settings.json"), new()
            {
                OfflineMode = true, CheckForUpdates = false, OnboardingCompleted = true,
                ErrorReportingEnabled = false, MotionPreference = UiMotionPreference.Off,
                Language = UiLanguage.SimplifiedChinese
            });
            f.Queue = new(Path.Combine(f.Root, "queue.json"), new NoOpExecutor(), () => false,
                TimeSpan.FromMilliseconds(10), networkPolicy: queuePolicy);
            await f.Queue.InitializeAsync();
            f.Model = new(f.Root, launchOverride: () => { f.Launches++; return Task.CompletedTask; },
                downloadQueueOverride: f.Queue, gameProcessRunningOverride: () => false,
                sharedLocalLowPathOverride: Path.Combine(f.Root, "saves"));
            f.Model.IsOfflineMode = true;
            var settings = typeof(MainViewModel).GetField("settings", BindingFlags.Instance | BindingFlags.NonPublic)!;
            settings.SetValue(f.Model, ((CrystalflySettings)settings.GetValue(f.Model)!) with { SelectedGameId = game });
            f.Model.Settings.SelectedMotionPreference = new(UiMotionPreference.Off, "Off");
            f.Model.VersionRoot = Path.Combine(f.Root, "versions");
            f.Target = new() { Id = "target", Name = "Repair target", GameId = game, BuildId = "test", RootPath = Path.Combine(f.Root, "versions", "target") };
            Directory.CreateDirectory(f.Target.RootPath);
            f.SetTarget(f.Target);
            f.Issue = new() { Code = failure is "pinned" or "disabled" ? LaunchIssueCode.DisabledDependency : LaunchIssueCode.MissingDependency,
                Severity = LaunchIssueSeverity.Forceable, SubjectModId = "Author-Main", Arguments = ["Author-Main", "Author-Library"] };
            f.DependencyReceipt = new() { Id = "Author-Library", Name = "Library", Version = "1.0.0", LoaderId = "modding-api", InstallRoot = "Mods/Library" };
            var rootReceipt = f.DependencyReceipt with { Id = "Author-Main", Name = "Main", Dependencies = ["Author-Library"] };
            f.Model.ModManagement.InstalledMods.Add(new(rootReceipt, null, () => { }));
            f.Model.LaunchPreflight = new(true, true, false, true, [f.Issue]);
            var depManifest = new ModManifest { Id = "Author-Library", Name = "Library", Version = "1.0.0", LoaderId = "modding-api",
                DownloadUrl = "https://example.invalid/library.zip", Sha256 = new string('A', 64), SupportedBuildIds = ["test"] };
            typeof(MainViewModel).GetField("catalog", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(f.Model, new GameCatalog { Mods = failure == "missing" ? [] : [depManifest] });
            f.client = new(new Handler(() => f.NetworkCalls++));
            if (game == GameId.Silksong)
            {
                var rootPackage = Package("Author", "Main", "1.0.0", ["Author-Library-2.0.0"]);
                rootPackage = rootPackage with { Versions = [..Package("Author", "Main", "2.0.0", []).Versions, ..rootPackage.Versions] };
                if (failure == "root-version") rootPackage = rootPackage with
                    { Versions = rootPackage.Versions.Where(version => version.VersionNumber != "1.0.0").ToArray() };
                var library = Package("Author", "Library", "2.0.0", []);
                library = library with { Versions = [..library.Versions, ..Package("Author", "Library", "1.0.0", []).Versions] };
                var loader = Package("silksong_modding", "BepInExPack_Silksong", "1.0.3", []);
                var catalogPath = Path.Combine(f.Root, "catalog.json");
                await AtomicJsonStore.WriteAsync(catalogPath, new ThunderstoreCatalog
                    { Packages = failure == "missing" ? [rootPackage, loader] : [rootPackage, library, loader] });
                var root = new ThunderstoreInstalledPackage { FullName = "Author-Main", Version = "1.0.0", ArchiveSha256 = new string('A', 64), Dependencies = ["Author-Library-2.0.0"] };
                await AtomicJsonStore.WriteAsync(Path.Combine(f.Target.RootPath, ThunderstoreInstallService.MetadataDirectory, "installed.json"),
                    new ThunderstoreInstallState { Packages = failure is "pinned" or "disabled" ? [root, new() { FullName = "Author-Library", Version = failure == "pinned" ? "1.0.0" : "2.0.0", Enabled = false, Pinned = failure == "pinned", ArchiveSha256 = new string('A', 64) }] : [root] });
                var ts = new ThunderstoreViewModel(f.Model.Loc, new(f.client, catalogPath), new(f.client, Path.Combine(f.Root, "cache")),
                    () => f.Model.SelectedInstance?.Record, () => true,
                    f.Model.EnqueueThunderstoreAsync, () => Task.CompletedTask,
                    installOffline: (_, _, _) => throw new InvalidOperationException("Launch repair must be queued after confirmation"),
                    getInstallTargets: () => [f.Target, f.Target with { Id = "other", Name = "Other", RootPath = Path.Combine(f.Root, "other") }]);
                typeof(MainViewModel).GetField("thunderstore", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(f.Model, ts);
            }
            f.Window = new() { Width = 900, Height = 650 };
            f.Window.Show();
            f.Window.DataContext = f.Model;
            f.Model.CurrentPage = "Launch";
            UiInteraction.Layout(f.Window);
            return f;
        }

        private static ThunderstorePackage Package(string owner, string name, string version, string[] dependencies) => new()
        {
            Owner = owner, Name = name, FullName = owner + "-" + name,
            Versions = [new() { Name = name, FullName = owner + "-" + name + "-" + version, VersionNumber = version,
                FileSize = 100, Dependencies = dependencies, DownloadUrl = $"https://thunderstore.io/package/download/{owner}/{name}/{version}/" }]
        };

        public async ValueTask DisposeAsync()
        {
            typeof(MainWindow).GetField("closeAfterDispose", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(Window, true);
            Window.Close();
            await Model.DisposeAsync();
            client.Dispose();
            if (Directory.Exists(Root)) Directory.Delete(Root, true);
        }
    }

    private sealed class Handler(Action called) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        { called(); return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)); }
    }

    private sealed class NoOpExecutor : IDownloadQueueExecutor
    {
        public bool RequiresGameExit(DownloadQueueItem item) => false;
        public bool IsTransient(Exception exception) => false;
        public Task TransferAsync(DownloadQueueGroup group, DownloadQueueItem item, IProgress<PackageTransferProgress> progress,
            SemaphoreSlim networkGate, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task InstallAsync(DownloadQueueGroup group, DownloadQueueItem item, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
