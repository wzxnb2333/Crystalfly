using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Headless.XUnit;
using Crystalfly.Core.Configuration;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Crystalfly.App.ViewModels;
using Crystalfly.App.Views.Controls;
using Crystalfly.Core.Models;

namespace Crystalfly.App.Tests.Ui;

public sealed partial class DocumentationScreenshotTests
{
    [AvaloniaTheory]
    [InlineData(GameId.HollowKnight)]
    [InlineData(GameId.Silksong)]
    public async Task Instance_tree_shows_ancestry_and_shares_search_selection_and_actions(GameId game)
    {
        await using var fixture = CreateFixture();
        await fixture.PrepareAsync(ScreenshotState.InstanceSelection);
        var model = fixture.ViewModel;
        var instances = model.Instances;
        var window = fixture.Window;
        var version = game == GameId.HollowKnight ? "1.5.78.11833" : "1.0.30000";
        InstanceItemViewModel Item(string name, string? source = null, InstancePurpose purpose = InstancePurpose.General) => fixture.Instance with
        {
            Record = fixture.Instance.Record with
            {
                GameId = game, Id = name, Name = name, ParentInstanceId = source,
                ParentInstanceName = source, UsesSharedContent = source is not null, Purpose = purpose
            },
            DisplayVersion = version
        };
        var root = Item("日常游玩");
        var branch = Item("计时练习", root.Id, game == GameId.HollowKnight
            ? InstancePurpose.OfficialSpeedrun : InstancePurpose.CustomSpeedrun);
        var sibling = Item("速通练习", root.Id);
        var leaf = Item("挑战整合包", branch.Id);
        var solo = Item("原版存档");
        instances.Instances.Clear();
        foreach (var item in new[] { root, branch, sibling, leaf, solo }) instances.Instances.Add(item);
        instances.SelectedGameDirectory!.InstanceCount = instances.Instances.Count;
        instances.ApplyInstanceFilter();
        model.SelectedInstance = root;
        Application.Current!.RequestedThemeVariant = game == GameId.HollowKnight ? ThemeVariant.Dark : ThemeVariant.Light;
        window.Width = 1100;
        window.Height = 720;
        window.Show();
        window.DataContext = model;
        UiInteraction.Layout(window);
        var list = window.GetVisualDescendants().OfType<ListBox>().Single(box => box.Classes.Contains("cfp-instance-list"));
        Button Main(InstanceItemViewModel item) => list.GetVisualDescendants().OfType<Button>().Single(button =>
            ReferenceEquals(button.DataContext, item) && button.Classes.Contains("cfp-instance-main"));
        Border Badge(InstanceItemViewModel item) => list.GetVisualDescendants().OfType<Border>().Single(border =>
            ReferenceEquals(border.DataContext, item) && border.Name == "InstanceSpeedrunBadge");
        void CheckSpeedrunBadge()
        {
            var badge = Badge(branch);
            Assert.True(badge.IsEffectivelyVisible);
            Assert.Equal(model.Loc["SpeedrunNameSuffix"], badge.GetVisualDescendants().OfType<TextBlock>().Single().Text);
            Assert.False(Badge(sibling).IsEffectivelyVisible);
            Assert.False(Badge(leaf).IsEffectivelyVisible);
            Assert.Contains(model.Loc["SpeedrunNameSuffix"], AutomationProperties.GetHelpText(Main(branch)));
            UiInteraction.Hit(window, Main(branch), UiInteraction.Bounds(badge, window).Center);
        }
        Rect Bounds(InstanceItemViewModel item) => list.ContainerFromItem(item)!.Bounds;
        void Switch(string mode) => UiInteraction.Click(window, window.FindControl<Button>($"Instance{mode}ViewButton")!);
        Assert.False(instances.IsTreeView);
        CheckSpeedrunBadge();
        UiInteraction.Capture(window, $"list-{game}");
        Switch("Tree");
        Assert.True(instances.IsTreeView);
        CheckSpeedrunBadge();
        UiInteraction.Capture(window, $"tree-{game}");
        Assert.IsType<InstanceTreePanel>(list.ItemsPanelRoot);
        Assert.Equal(Bounds(root).Left, Bounds(solo).Left);
        Assert.Equal(Bounds(branch).Left, Bounds(sibling).Left);
        Assert.True(Bounds(root).Right < Bounds(branch).Left && Bounds(branch).Right < Bounds(leaf).Left);
        Assert.Equal(Bounds(branch).Center.Y, Bounds(leaf).Center.Y);
        Assert.Equal((Bounds(branch).Center.Y + Bounds(sibling).Center.Y) / 2, Bounds(root).Center.Y, 1);
        var more = list.GetVisualDescendants().OfType<Button>().Single(button =>
            ReferenceEquals(button.DataContext, leaf) && button.Flyout is not null);
        UiInteraction.Click(window, more);
        Assert.True(more.Flyout!.IsOpen);
        more.Flyout.Hide();
        await model.FlushSettingsAsync();
        var settings = Path.Combine(Path.GetDirectoryName(model.VersionRoot)!, "app-data", "settings.json");
        Assert.True((await CrystalflySettingsStore.LoadAsync(settings)).UseInstanceTreeView);

        model.SearchText = leaf.Name;
        UiInteraction.Layout(window);
        Assert.Equal([root, branch, leaf], instances.VisibleInstances);
        Assert.Equal(Bounds(root).Center.Y, Bounds(leaf).Center.Y);
        model.SearchText = "";
        var select = window.GetVisualDescendants().OfType<Button>().Single(button =>
            button.IsEffectivelyVisible && AutomationProperties.GetName(button) == model.Loc["SelectMultiple"]
            && button.Command == instances.ToggleInstanceSelectionModeCommand);
        UiInteraction.Click(window, select);
        UiInteraction.Click(window, Main(branch), UiInteraction.Bounds(Badge(branch), window).Center);
        UiInteraction.Click(window, Main(leaf));
        Assert.Equal([branch, leaf], instances.SelectedInstances);
        Switch("List");
        Assert.IsNotType<InstanceTreePanel>(list.ItemsPanelRoot);
        Assert.Equal([branch, leaf], instances.SelectedInstances);
        Assert.Equal(Bounds(root).Left, Bounds(leaf).Left);
        Switch("Tree");
        Assert.Equal([branch, leaf], instances.SelectedInstances);
        UiInteraction.Click(window, select);
        UiInteraction.Click(window, Main(sibling));
        Assert.Same(sibling, model.SelectedInstance);
        Assert.Equal("Launch", model.CurrentPage);
    }

    [AvaloniaFact]
    public async Task Instance_tree_can_pan_to_a_deep_clone_and_switch_back_to_a_narrow_list()
    {
        await using var fixture = CreateFixture();
        await fixture.PrepareAsync(ScreenshotState.InstanceSelection);
        var model = fixture.ViewModel;
        var window = fixture.Window;
        model.Instances.Instances.Clear();
        for (var i = 0; i < 12; i++)
            model.Instances.Instances.Add(fixture.Instance with { Record = fixture.Instance.Record with
            {
                Id = $"node-{i}", Name = $"实例 {i}", ParentInstanceId = i == 0 ? null : $"node-{i - 1}"
            } });
        model.Instances.ApplyInstanceFilter();
        model.Instances.SetInstanceViewCommand.Execute("Tree");
        window.Width = window.MinWidth;
        window.Height = window.MinHeight;
        window.Show();
        window.DataContext = model;
        UiInteraction.Layout(window);
        var panel = window.GetVisualDescendants().OfType<InstanceTreePanel>().Single();
        var scroll = panel.FindAncestorOfType<ScrollViewer>()!;
        var start = UiInteraction.Bounds(scroll, window).Center;
        Assert.True(scroll.ScrollBarMaximum.X > 2000);
        UiInteraction.Hit(window, panel, start);
        window.MouseDown(start, MouseButton.Left);
        window.MouseMove(start - new Vector(140, 0), RawInputModifiers.LeftMouseButton);
        window.MouseUp(start - new Vector(140, 0), MouseButton.Left);
        UiInteraction.Layout(window);
        Assert.InRange(scroll.Offset.X, 139, 141);
        window.MouseWheel(start, new Vector(0, -1));
        UiInteraction.Layout(window);
        Assert.True(scroll.Offset.X > 141);
        var last = panel.Children.Last();
        last.BringIntoView();
        UiInteraction.Layout(window);
        Assert.True(UiInteraction.Bounds(scroll, window).Contains(UiInteraction.Bounds(last, window).Center));
        UiInteraction.Click(window, window.FindControl<Button>("InstanceListViewButton")!);
        Assert.Equal(0, scroll.Offset.X);
        Assert.False(model.Instances.IsTreeView);
    }
}
