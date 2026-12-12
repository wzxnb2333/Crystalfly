using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Crystalfly.App.Services;
using Crystalfly.App.ViewModels;
using Crystalfly.App.Views;
using Crystalfly.App.Views.Controls;
using Crystalfly.Core.Configuration;
using Crystalfly.Core.Models;
using Crystalfly.Core.Serialization;
using Crystalfly.Core.Thunderstore;
using SkiaSharp;

namespace Crystalfly.App.Tests.Ui;

public sealed partial class ThunderstoreUiTests
{
    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Installed_row_action_and_preset_total_follow_their_own_scope(bool checkPin)
    {
        using var directory = Crystalfly.App.Tests.ViewModels.TempDirectory.Create();
        var root = directory.DirectoryPath;
        var target = new InstanceRecord { Id = "silk", Name = "Library", GameId = GameId.Silksong, RootPath = Path.Combine(root, "game"), BuildId = "test" };
        await using var owner = new MainViewModel(root, sharedLocalLowPathOverride: Path.Combine(root, "saves"));
        owner.SelectedLanguage = new(UiLanguage.English, "English");
        using var client = new HttpClient(new InstalledIconHandler());
        var statePath = Path.Combine(target.RootPath, ThunderstoreInstallService.MetadataDirectory, "installed.json");
        await AtomicJsonStore.WriteAsync(statePath, new ThunderstoreInstallState
        {
            Packages = new[] { "Loader", "Alpha", "Beta" }.Select(name => new ThunderstoreInstalledPackage
            {
                FullName = name == "Loader" ? SilksongLoaderAdapter.PackageName : "Author-" + name, Version = "1.0.0", ArchiveSha256 = new string('A', 64), IsLoader = name == "Loader", Pinned = name == "Beta"
            }).ToArray()
        });
        var model = new ThunderstoreViewModel(owner.Loc, new(client, Path.Combine(root, "catalog.json")), new(client, Path.Combine(root, "cache")),
            () => target, () => true, _ => Task.CompletedTask, () => Task.CompletedTask);
        typeof(MainViewModel).GetField("thunderstore", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(owner, model);
        await model.SetContextAsync();
        Assert.Null(model.Error);
        model.SelectedInstalled = model.Installed.Single(p => p.FullName == "Author-Alpha");
        var view = new ThunderstoreView { DataContext = model, Workspace = "Mods" };
        var window = new Window { Width = 1000, Height = 720, Content = view };
        window.Show();
        try
        {
            UiInteraction.Layout(window);
            if (checkPin)
            {
                Button BetaPin() => view.FindControl<ListBox>("InstalledList")!.GetVisualDescendants().OfType<Button>().Single(b =>
                    b.DataContext is ThunderstoreInstalledDisplayItem { FullName: "Author-Beta" } &&
                    (Equals(ToolTip.GetTip(b), owner.Loc["TsPin"]) || Equals(ToolTip.GetTip(b), owner.Loc["TsUnpin"])));
                void AssertAction(string key)
                {
                    Assert.Equal(owner.Loc[key], ToolTip.GetTip(BetaPin()));
                    Assert.Equal(owner.Loc[key], AutomationProperties.GetName(BetaPin()));
                }
                Assert.Equal("Author-Alpha", model.SelectedInstalled?.FullName);
                AssertAction("TsUnpin");
                UiInteraction.Click(window, BetaPin());
                await Assert.IsAssignableFrom<Task>(model.TogglePinnedCommand.ExecutionTask).WaitAsync(TimeSpan.FromSeconds(5));
                UiInteraction.Layout(window);
                Assert.False(Assert.Single(model.Installed, p => p.FullName == "Author-Beta").Pinned);
                AssertAction("TsPin");
                owner.SelectedLanguage = new(UiLanguage.SimplifiedChinese, "简体中文");
                UiInteraction.Layout(window);
                AssertAction("TsPin");
                Assert.False((await new ThunderstoreInstallService(target, new(client, Path.Combine(root, "cache"))).ReadStateAsync()).Packages.Single(p => p.FullName == "Author-Beta").Pinned);
            }
            else
            {
                foreach (var (query, matches) in new[] { ("Alpha", 1), ("absent", 0), ("", 2) })
                {
                    view.Workspace = "Mods";
                    model.InstalledSearchText = query;
                    if (query.Length == 0) await model.SetContextAsync();
                    Assert.Equal(matches, model.InstalledMods.Count);
                    view.Workspace = "Presets";
                    UiInteraction.Layout(window);
                    var label = view.FindControl<ScrollViewer>("PresetsWorkspace")!.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == owner.Loc["ModCount"]);
                    var value = ((Grid)label.Parent!).Children.OfType<TextBlock>().Single(t => Grid.GetRow(t) == Grid.GetRow(label) && Grid.GetColumn(t) == 1);
                    Assert.True(value.IsEffectivelyVisible);
                    Assert.Equal("2", value.Text);
                }
            }
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(700, 600, UiLanguage.SimplifiedChinese, false)]
    [InlineData(1000, 720, UiLanguage.SimplifiedChinese, true)]
    [InlineData(700, 600, UiLanguage.English, true)]
    [InlineData(1000, 720, UiLanguage.English, false)]
    public async Task Silksong_installed_tools_graph_and_batch_fit_the_workspace(int width, int height, UiLanguage language, bool dark)
    {
        var root = Path.Combine(Path.GetTempPath(), "Crystalfly.Silksong.Management", Guid.NewGuid().ToString("N"));
        using var client = new HttpClient(new InstalledIconHandler());
        var iconLoader = new ThunderstorePackageIconLoader(client, Path.Combine(root, "icons"), () => false);
        var loc = new LocalizationViewModel();
        loc.Apply(language);
        var target = new InstanceRecord { Id = "silk", Name = "Silksong", GameId = GameId.Silksong, BuildId = "test", RootPath = Path.Combine(root, "game") };
        var names = new[] { "Silksong_Mod_Menu", "Flea_Counter", "Benchwarp", "Shared_Library", "Map_Enhancements", "Quick_Cast" };
        var packages = names.Select(name => new ThunderstorePackage { FullName = "Author-" + name, Name = name, Owner = "Author",
            Versions = [new() { FullName = "Author-" + name + "-1.1.0", Name = name, VersionNumber = "1.1.0", Description = "A short mod description.",
                DownloadUrl = "https://thunderstore.io/package/download/Author/" + name + "/1.1.0/", FileSize = 100,
                IconUrl = name == "Quick_Cast" ? "" : "https://ccdn.thunderstore.io/" + name + ".png" }] }).ToArray();
        foreach (var package in packages.Where(package => package.Latest!.IconUrl.Length > 0))
        {
            using var icon = await iconLoader.LoadAsync(package.Latest!.IconUrl);
            Assert.NotNull(icon);
        }
        await AtomicJsonStore.WriteAsync(Path.Combine(root, "catalog.json"), new ThunderstoreCatalog { Packages = packages });
        await AtomicJsonStore.WriteAsync(Path.Combine(target.RootPath, ThunderstoreInstallService.MetadataDirectory, "installed.json"),
            new ThunderstoreInstallState { Packages = packages.Select((item, index) => new ThunderstoreInstalledPackage {
                FullName = item.FullName, Version = "1.0.0", ArchiveSha256 = new string('A', 64), Enabled = index != 4, Pinned = index == 2,
                Dependencies = index == 3 ? ["Author-Missing_API-1.0.0"] : ["Author-Shared_Library-1.0.0"] }).ToArray() });
        var model = new ThunderstoreViewModel(loc, new(client, Path.Combine(root, "catalog.json")), new(client, Path.Combine(root, "cache")),
            () => target, () => true, _ => Task.CompletedTask, () => Task.CompletedTask, packageIconLoader: iconLoader);
        await model.RefreshCommand.ExecuteAsync(null);
        Assert.Null(model.Error);
        model.SelectedInstalled = model.Installed[0];
        var previous = Application.Current!.RequestedThemeVariant;
        Application.Current.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
        var view = new ThunderstoreView { DataContext = model, Workspace = "Mods" };
        var window = new Window { Width = width, Height = height, Content = view };
        window.Show();
        try
        {
            Layout(window);
            Assert.True(view.FindControl<Border>("InstalledDetails")!.IsEffectivelyVisible);
            var list = view.FindControl<ListBox>("InstalledList")!;
            Assert.Empty(list.GetVisualDescendants().OfType<CheckBox>());
            var icons = list.GetVisualDescendants().OfType<ThunderstorePackageIconImage>().ToArray();
            Assert.Equal(names.Length, icons.Length);
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
                while (icons.Any(icon => !string.IsNullOrEmpty(icon.IconUrl) && icon.Source is null))
                {
                    await Task.Delay(10, timeout.Token);
                    Dispatcher.UIThread.RunJobs();
                }
            Assert.Equal(names.Length - 1, icons.Count(icon => icon.Source is not null));
            Assert.All(icons, icon => Assert.Equal(new Size(40, 40),
                icon.GetVisualAncestors().OfType<Border>().First(border => border.Width == 40 && border.Height == 40).Bounds.Size));
            var firstRow = list.GetVisualDescendants().OfType<ListBoxItem>().First();
            var label = firstRow.GetVisualDescendants().OfType<TextBlock>().First(item => item.Text == packages[0].Name);
            var point = label.TranslatePoint(new Point(6, 6), window)!.Value;
            window.MouseDown(point, MouseButton.Left, RawInputModifiers.Shift);
            window.MouseUp(point, MouseButton.Left, RawInputModifiers.Shift);
            Layout(window);
            Assert.Equal(1, model.SelectedInstalledCount);
            Assert.True(model.InstalledDisplayItems[0].IsSelected);
            Assert.Same(model.Installed[0], model.SelectedInstalled);
            AssertToolsFit();
            Capture("list");
            model.Loc.Apply(language == UiLanguage.English ? UiLanguage.SimplifiedChinese : UiLanguage.English);
            model.RefreshLocalization();
            Layout(window);
            Assert.Contains(view.GetVisualDescendants().OfType<TextBlock>().Where(Visible), text => text.Text == model.InstalledSelectionText);
            Assert.Equal(model.Loc["FilterAll"], model.InstalledStatus?.Name);
            model.Loc.Apply(language);
            model.RefreshLocalization();
            model.SelectAllInstalledCommand.Execute(null);
            Assert.Equal(names.Length, model.SelectedInstalledCount);
            model.ShowInstalledGraphCommand.Execute(null);
            UiInteraction.Layout(window);
            var graph = view.FindControl<DependencyGraphView>("InstalledDependencyGraph")!;
            Assert.True(graph.IsEffectivelyVisible);
            Assert.False(view.FindControl<Border>("InstalledDetails")!.IsEffectivelyVisible);
            Assert.True(graph.Bounds.Width > width - 60);
            Assert.True(graph.Bounds.Height >= view.FindControl<Grid>("InstalledWorkspace")!.Bounds.Height - 124, $"Graph: {graph.Bounds}; workspace: {view.FindControl<Grid>("InstalledWorkspace")!.Bounds}");
            Assert.Equal(6, model.InstalledGraph.Edges.Count);
            Assert.Single(model.InstalledGraph.Nodes, item => item.IsMissing);
            AssertToolsFit();
            Capture("graph");
            var inspector = view.FindControl<Expander>("SilksongGraphDetails")!;
            var inspectorBounds = UiInteraction.Bounds(view.FindControl<Border>("SilksongGraphInspector")!, window);
            var toolbar = graph.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("cfp-dependency-toolbar"));
            var toolbarBounds = UiInteraction.Bounds(toolbar, window);
            foreach (var card in graph.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("cfp-dependency-node")))
            {
                var bounds = new Rect(card.TranslatePoint(default, window)!.Value, card.TranslatePoint(new Point(card.Bounds.Width, card.Bounds.Height), window)!.Value);
                Assert.True(UiInteraction.Bounds(graph, window).Contains(bounds), $"Node {bounds} outside graph {graph.Bounds}.");
                Assert.False(bounds.Intersects(toolbarBounds), $"Node {bounds} behind toolbar {toolbarBounds}.");
                Assert.False(bounds.Intersects(inspectorBounds), $"Node {bounds} behind inspector {inspectorBounds}.");
            }
            inspector.IsExpanded = true;
            // Commit the expanded panel's hit-test geometry even when screenshots are disabled.
            UiInteraction.Layout(window);
            Assert.InRange(inspector.Bounds.Height, 36, 300);
            var details = view.FindControl<ScrollViewer>("SilksongGraphInspectorScroll")!;
            var tools = details.GetVisualDescendants().OfType<Button>()
                .Where(button => Visible(button) && button.Classes.Contains("cfp-icon")).ToArray();
            Assert.Equal(6, tools.Length);
            var enabledTools = tools.Where(tool => tool.IsEffectivelyEnabled).ToArray();
            Assert.NotEmpty(enabledTools);
            await UiInteraction.WaitForHitTargetsAsync(window, enabledTools);
            var viewport = UiInteraction.Bounds(details, window);
            var top = UiInteraction.Bounds(tools[0], window).Top;
            foreach (var tool in tools)
            {
                var bounds = UiInteraction.Bounds(tool, window);
                Assert.InRange(Math.Abs(bounds.Top - top), 0, 1);
                Assert.True(bounds.Right <= viewport.Right - 10 && bounds.Bottom <= viewport.Bottom);
                if (tool.IsEffectivelyEnabled)
                    UiInteraction.Hit(window, tool, bounds.Center);
            }
            AssertToolsFit();
            Capture("details");
            var scaleBeforeSelection = graph.Scale;
            var translationBeforeSelection = graph.Translation;
            var graphOrigin = graph.TranslatePoint(default, window);
            var missing = model.InstalledGraph.Nodes.Single(item => item.IsMissing);
            model.InstalledGraph.SetSelection([packages[0].FullName, packages[1].FullName, missing.Id], packages[0].FullName, notify: true);
            Layout(window);
            Assert.Equal(3, model.InstalledGraph.SelectedNodes.Count);
            Assert.Equal(2, model.SelectedInstalledCount);
            Assert.True(model.HasInstalledBatchSelection);
            var frame = graph.FindAncestorOfType<Border>()!;
            var bar = view.FindControl<Grid>("InstalledWorkspace")!.Children.OfType<Border>()
                .Single(border => border.Classes.Contains("graph-overlay"));
            Assert.Equal(Grid.GetRow(frame), Grid.GetRow(bar));
            var frameBottom = frame.TranslatePoint(new Point(0, frame.Bounds.Height), window)!.Value.Y;
            var barTop = bar.TranslatePoint(default, window)!.Value.Y;
            Assert.InRange(barTop - frameBottom, 8, 16);
            Assert.Equal(scaleBeforeSelection, graph.Scale);
            Assert.Equal(translationBeforeSelection, graph.Translation);
            Assert.Equal(graphOrigin, graph.TranslatePoint(default, window));
            Capture("multiple");
            model.InstalledGraph.SetSelection([], notify: true);
            Layout(window);
            Assert.Equal(0, model.SelectedInstalledCount);
            Assert.Equal(scaleBeforeSelection, graph.Scale);
            Assert.Equal(translationBeforeSelection, graph.Translation);
            Assert.False(inspector.IsEffectivelyVisible);
            model.InstalledGraph.SelectNodeCommand.Execute(model.InstalledGraph.Nodes.Single(item => item.IsMissing));
            Layout(window);
            Assert.Null(model.SelectedInstalled);
            AssertToolsFit();
            Capture("missing");
            model.ShowInstalledListCommand.Execute(null);
            Layout(window);
            Assert.True(list.IsEffectivelyVisible);
            Assert.False(graph.IsEffectivelyVisible);
        }
        finally { window.Close(); Application.Current.RequestedThemeVariant = previous; Directory.Delete(root, true); }

        void AssertToolsFit()
        {
            Assert.DoesNotContain(view.GetVisualDescendants().OfType<TextBlock>().Where(Visible), item => item.Text?.StartsWith("Ts", StringComparison.Ordinal) == true);
            foreach (var button in view.GetVisualDescendants().OfType<Button>().Where(button => Visible(button) && !button.Classes.Contains("cfp-dependency-node")))
            {
                var position = button.TranslatePoint(default, view)!.Value;
                Assert.True(position.X >= -1 && position.X + button.Bounds.Width <= width + 1,
                    $"{AutomationProperties.GetName(button)} extends past {width}: {position}, {button.Bounds}");
            }
        }
        void Capture(string state)
        {
            if (Environment.GetEnvironmentVariable("CRYSTALFLY_SILKSONG_SCREENSHOTS") is not { Length: > 0 } output) return;
            Directory.CreateDirectory(output);
            using var stream = File.Create(Path.Combine(output, $"silksong-{width}-{language}-{(dark ? "dark" : "light")}-{state}.png"));
            using var bitmap = window.CaptureRenderedFrame()!;
            bitmap.Save(stream, new PngBitmapEncoderOptions());
        }
    }

    private sealed class InstalledIconHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var bitmap = new SKBitmap(256, 256);
            using var canvas = new SKCanvas(bitmap);
            canvas.Clear(SKColor.Parse("#286F93"));
            using var paint = new SKPaint { Color = SKColors.White, IsAntialias = true };
            canvas.DrawCircle(128, 128, 70, paint);
            paint.Color = SKColor.Parse("#286F93");
            canvas.DrawCircle(128, 128, 44, paint);
            using var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(encoded.ToArray()) });
        }
    }
}
