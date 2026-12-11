using System.Collections.Specialized;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Crystalfly.App.ViewModels;
using Crystalfly.App.Views;
using Crystalfly.Core.Configuration;
using Crystalfly.Core.Logs;
using Crystalfly.Core.Models;
using Crystalfly.Core.Saves;
using Crystalfly.Core.Serialization;
using Crystalfly.Core.Snapshots;
using Crystalfly.Core.Thunderstore;

namespace Crystalfly.App.Tests.Ui;

public sealed class PageSwitchOptimizationTests
{
    [Fact]
    public void BatchObservableCollection_ReplaceAll_emits_single_reset_and_preserves_items()
    {
        var collection = new BatchObservableCollection<int>();
        var events = new List<NotifyCollectionChangedAction>();
        collection.CollectionChanged += (_, args) => events.Add(args.Action);

        collection.ReplaceAll([]);
        Assert.Empty(events);

        collection.ReplaceAll(Enumerable.Range(0, 500));
        Assert.Equal([NotifyCollectionChangedAction.Reset], events);
        Assert.Equal(500, collection.Count);
        Assert.Equal(0, collection[0]);
        Assert.Equal(499, collection[^1]);

        collection.ReplaceAll(collection);
        Assert.Equal(2, events.Count);
        Assert.Equal(500, collection.Count);
    }

    [AvaloniaFact]
    public async Task SaveEditor_view_mode_switches_order_panel_changes_and_virtualize_all_fields()
    {
        var root = Path.Combine(Path.GetTempPath(), $"crystalfly-save-opt-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var vm = new MainViewModel(root);
            vm.Loc.Apply(UiLanguage.SimplifiedChinese);
            var entries = Enumerable.Range(0, 1600).Select(i =>
                new SaveEntryViewModel(
                    new SaveEntry(
                        i switch
                        {
                            0 => "playerData.health",
                            1 => "playerData.maxHealth",
                            2 => "playerData.geo",
                            3 => "playerData.MPCharge",
                            4 => "playerData.hasDash",
                            _ => $"playerData.field_{i:D4}"
                        },
                        i % 3 == 0 ? "true" : $"{i}",
                        i % 3 == 0 ? SaveEntry.KindBoolean : SaveEntry.KindNumber),
                    GameId.HollowKnight,
                    vm.Loc)).ToArray();
            var editor = new SaveEditorViewModel(
                new NamedSnapshotService(root, "opt"),
                "inst-0",
                null,
                "Instance 0",
                vm.Loc,
                GameId.HollowKnight,
                "1.5.78.11833")
            {
                Entries = entries,
                IsLoaded = true
            };
            vm.SaveEditor = editor;
            var view = new SaveWorkspaceView { DataContext = vm };
            var window = new Window { Content = view, Width = 1000, Height = 700 };
            window.Show();
            try
            {
                UiInteraction.Layout(window);
                Assert.True(editor.IsCommonView);
                var listBox = view.GetVisualDescendants().OfType<ListBox>()
                    .Single(candidate => candidate.Classes.Contains("cfp-save-entry-list"));

                var order = new List<string>();
                editor.PropertyChanged += (_, args) =>
                {
                    if (args.PropertyName is nameof(SaveEditorViewModel.IsCommonView)
                        or nameof(SaveEditorViewModel.DisplayedEntries))
                    {
                        order.Add(args.PropertyName);
                    }
                };

                // Common -> AllFields must detach UniformGrid (IsCommonView) BEFORE binding all 1,600 entries.
                editor.ShowAllFields = true;
                Assert.Equal(
                    [nameof(SaveEditorViewModel.IsCommonView), nameof(SaveEditorViewModel.DisplayedEntries)],
                    order);
                UiInteraction.Layout(window);
                var realizedAllFields = listBox.GetVisualDescendants().OfType<ListBoxItem>().Count();
                Assert.InRange(realizedAllFields, 1, 45);

                // AllFields -> Common must shrink DisplayedEntries BEFORE reattaching UniformGrid.
                order.Clear();
                editor.ShowAllFields = false;
                Assert.Equal(
                    [nameof(SaveEditorViewModel.DisplayedEntries), nameof(SaveEditorViewModel.IsCommonView)],
                    order);
                UiInteraction.Layout(window);
                Assert.Equal(5, listBox.GetVisualDescendants().OfType<ListBoxItem>().Count());

                // Search -> clear search back to Common must also shrink DisplayedEntries BEFORE IsCommonView.
                editor.SearchText = "field_";
                UiInteraction.Layout(window);
                Assert.False(editor.IsCommonView);
                order.Clear();
                editor.SearchText = string.Empty;
                Assert.Equal(
                    [nameof(SaveEditorViewModel.DisplayedEntries), nameof(SaveEditorViewModel.IsCommonView)],
                    order);
                Assert.True(editor.IsCommonView);
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Thunderstore_installed_refresh_does_not_churn_market_display_items()
    {
        var root = Path.Combine(Path.GetTempPath(), $"crystalfly-ts-opt-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var catalogPath = Path.Combine(root, "catalog.json");
            var packages = Enumerable.Range(0, 40).Select(i => new ThunderstorePackage
            {
                Name = $"Mod{i:D2}",
                Owner = "Author",
                FullName = $"Author-Mod{i:D2}",
                Categories = ["Gameplay"],
                UpdatedAt = DateTimeOffset.UtcNow.AddDays(-i),
                Versions =
                [
                    new ThunderstoreVersion
                    {
                        Name = $"Mod{i:D2}",
                        FullName = $"Author-Mod{i:D2}-1.0.0",
                        VersionNumber = "1.0.0",
                        Description = $"Description {i}",
                        DownloadUrl = $"https://thunderstore.io/package/download/Author/Mod{i:D2}/1.0.0/",
                        FileSize = 1024
                    }
                ]
            }).ToArray();
            await AtomicJsonStore.WriteAsync(catalogPath, new ThunderstoreCatalog { Packages = packages });
            var target = new InstanceRecord
            {
                Id = "silk",
                GameId = GameId.Silksong,
                Name = "Silksong",
                RootPath = Path.Combine(root, "game"),
                BuildId = "silksong-1.0.30000"
            };
            Directory.CreateDirectory(target.RootPath);

            using var client = new HttpClient();
            var vm = new ThunderstoreViewModel(
                new(),
                new(client, catalogPath),
                new(client, Path.Combine(root, "packages")),
                () => target,
                () => true,
                _ => Task.CompletedTask,
                () => Task.CompletedTask,
                translationSource: new SilksongModTranslationSource(baseline: new SilksongModTranslationCatalog()));

            await vm.EnsureLoadedAsync();
            var initialDisplay = vm.PackageDisplayItems;
            Assert.Equal(40, initialDisplay.Count);
            var observableDisplay = Assert.IsAssignableFrom<INotifyCollectionChanged>(initialDisplay);

            var marketResets = 0;
            observableDisplay.CollectionChanged += (_, _) => marketResets++;

            // Repeated EnsureLoadedAsync (warm revisit to Market/Mods) must not churn PackageDisplayItems.
            await vm.EnsureLoadedAsync();
            await vm.SetContextAsync(refreshInstalled: true);
            Assert.Equal(0, marketResets);
            Assert.Same(initialDisplay, vm.PackageDisplayItems);

            // Filtering updates the SAME PackageDisplayItems collection in place with a single Reset.
            vm.SearchText = "Mod05";
            Assert.Same(initialDisplay, vm.PackageDisplayItems);
            Assert.Equal(1, marketResets);
            Assert.Single(vm.PackageDisplayItems);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task DownloadBuildList_virtualizes_large_build_lists()
    {
        var root = Path.Combine(Path.GetTempPath(), $"crystalfly-dl-opt-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var vm = new MainViewModel(root)
            {
                CurrentPage = "Downloads",
                CurrentDownloadSection = "GameVersions"
            };
            var builds = Enumerable.Range(0, 60)
                .Select(i => new DownloadBuildOption($"1.5.{i}", $"1.5.{i}.11833", (ulong)(1000 + i)))
                .ToArray();
            vm.DownloadBuilds.ReplaceAll(builds);
            vm.VisibleDownloadBuilds.ReplaceAll(builds);

            var window = new MainWindow { Width = 1100, Height = 720 };
            window.Show();
            window.DataContext = vm;
            try
            {
                UiInteraction.Layout(window);
                var list = window.FindControl<ListBox>("DownloadBuildList")!;
                var realized = list.GetVisualDescendants().OfType<ListBoxItem>().Count();
                Assert.Equal(60, list.ItemCount);
                Assert.InRange(realized, 1, 25);
            }
            finally
            {
                typeof(MainWindow).GetField("closeAfterDispose", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, true);
                window.Close();
            }
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task Updates_release_notes_load_lazily_when_Updates_section_opens()
    {
        var root = Path.Combine(Path.GetTempPath(), $"crystalfly-upd-opt-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await using var vm = new MainViewModel(root);
            Assert.Equal(string.Empty, vm.VisibleCurrentApplicationReleaseNotesMarkdown);
            Assert.NotEmpty(vm.CurrentApplicationReleaseNotesMarkdown);

            vm.CurrentPage = "Settings";
            Assert.Equal(string.Empty, vm.VisibleCurrentApplicationReleaseNotesMarkdown);

            vm.Settings.SelectSettingsSectionCommand.Execute("Updates");
            await UiInteraction.UntilAsync(() => !string.IsNullOrEmpty(vm.VisibleCurrentApplicationReleaseNotesMarkdown));
            Assert.Equal(vm.CurrentApplicationReleaseNotesMarkdown, vm.VisibleCurrentApplicationReleaseNotesMarkdown);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Core_async_file_helpers_do_not_post_internal_continuations_to_calling_synchronization_context()
    {
        var root = Path.Combine(Path.GetTempPath(), $"crystalfly-syncctx-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var jsonPath = Path.Combine(root, "sample.json");
            var iniPath = Path.Combine(root, "AppConfig.ini");
            var logPath = Path.Combine(root, "Player.log");
            await File.WriteAllTextAsync(iniPath, "[Accessibility]\nReducedCameraShake=0.5\n");
            await File.WriteAllTextAsync(logPath, "line1\nline2\n");

            var postCount = await Task.Run(() =>
            {
                var counting = new CountingSynchronizationContext();
                var previous = SynchronizationContext.Current;
                SynchronizationContext.SetSynchronizationContext(counting);
                try
                {
                    AtomicJsonStore.WriteAsync(jsonPath, new ThunderstoreCatalog { Packages = [] }).GetAwaiter().GetResult();
                    var read = AtomicJsonStore.ReadAsync<ThunderstoreCatalog>(jsonPath).GetAwaiter().GetResult();
                    Assert.NotNull(read);
                    var ini = AppConfigService.LoadAsync(iniPath).GetAwaiter().GetResult();
                    Assert.Equal(0.5, AppConfigService.GetDouble(ini, AppConfigService.AccessibilitySection, AppConfigService.ReducedCameraShakeKey, 0));
                    var tail = InstanceLogService.ReadTailAsync(logPath).GetAwaiter().GetResult();
                    Assert.Contains("line2", tail);
                    return counting.PostCount;
                }
                finally
                {
                    SynchronizationContext.SetSynchronizationContext(previous);
                }
            });
            Assert.Equal(0, postCount);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private sealed class CountingSynchronizationContext : SynchronizationContext
    {
        private int postCount;
        public int PostCount => Volatile.Read(ref postCount);
        public override void Post(SendOrPostCallback d, object? state)
        {
            Interlocked.Increment(ref postCount);
            ThreadPool.QueueUserWorkItem(static s =>
            {
                var (callback, arg) = ((SendOrPostCallback, object?))s!;
                callback(arg);
            }, (d, state));
        }
    }
}
