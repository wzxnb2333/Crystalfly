using System.Reflection;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Crystalfly.App.ViewModels;
using Crystalfly.App.ViewModels.Dialogs;
using Crystalfly.App.Views;
using Crystalfly.App.Views.Dialogs;
using Crystalfly.Core.Configuration;
using Crystalfly.Core.Instances;
using Crystalfly.Core.Models;

namespace Crystalfly.App.Tests.Ui;

public sealed class InstanceDeletionConfirmationTests
{
    [AvaloniaTheory]
    [InlineData(GameId.HollowKnight, "bulk", "click")]
    [InlineData(GameId.Silksong, "bulk", "enter")]
    [InlineData(GameId.HollowKnight, "overview", "enter")]
    [InlineData(GameId.HollowKnight, "menu", "click")]
    [InlineData(GameId.Silksong, "speedrun", "click")]
    [InlineData(GameId.HollowKnight, "speedrun", "enter")]
    [InlineData(GameId.HollowKnight, "speedrun", "switch")]
    [InlineData(GameId.HollowKnight, "steam", "click")]
    [InlineData(GameId.HollowKnight, "unregister", "click")]
    [InlineData(GameId.HollowKnight, "bulk", "escape")]
    [InlineData(GameId.Silksong, "bulk", "cancel")]
    [InlineData(GameId.HollowKnight, "overview", "switch")]
    [InlineData(GameId.HollowKnight, "steam", "escape")]
    public async Task Instance_removal_requires_ok_and_only_acts_on_current_confirmed_targets(
        GameId game, string entry, string ending)
    {
        using var directory = ViewModels.TempDirectory.Create();
        var versionRoot = Directory.CreateDirectory(Path.Combine(directory.DirectoryPath, "versions")).FullName;
        var deleted = new List<string>();
        await using var model = new MainViewModel(Path.Combine(directory.DirectoryPath, "app"),
            sharedLocalLowPathOverride: Path.Combine(directory.DirectoryPath, "shared-saves"),
            instanceDeletionOverride: async (record, evaluate, token) =>
            {
                deleted.Add(record.Id);
                return await new InstanceDeletionService(versionRoot).DeleteAsync(record, evaluate, token);
            });
        typeof(MainViewModel).GetField("settings", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(model, new CrystalflySettings { SelectedGameId = game, OfflineMode = true });
        model.VersionRoot = versionRoot;
        model.Settings.SelectedMotionPreference = new(UiMotionPreference.Off, "");
        var steam = entry is "steam" or "unregister";
        var speedrun = entry == "speedrun";
        var registration = new GameDirectoryItemViewModel(new GameDirectoryRegistration
        {
            Path = versionRoot, DisplayName = "Fixture", GameId = game,
            Source = steam ? GameDirectorySourceKind.Steam : GameDirectorySourceKind.Managed
        });
        model.Instances.GameDirectories.Add(registration);
        model.Instances.SelectedGameDirectory = registration;
        var items = new List<InstanceItemViewModel>();
        foreach (var id in new[] { "first", "second", "keep" })
        {
            var root = Directory.CreateDirectory(Path.Combine(versionRoot, id)).FullName;
            var definition = GameDefinition.Get(game);
            Directory.CreateDirectory(Path.Combine(root, definition.DataDirectoryName));
            await File.WriteAllTextAsync(Path.Combine(root, definition.ExecutableName), "fixture");
            await File.WriteAllTextAsync(Path.Combine(root, definition.GlobalGameManagersPath), "fixture");
            var record = new InstanceRecord
            {
                Id = id, Name = id, GameId = game, RootPath = root, BuildId = "1.0",
                Purpose = speedrun ? InstancePurpose.CustomSpeedrun : InstancePurpose.General
            };
            await InstanceSidecar.SaveAsync(record);
            var item = new InstanceItemViewModel(record, record.BuildId, "Vanilla", 0);
            model.Instances.Instances.Add(item);
            items.Add(item);
        }
        model.Instances.ApplyInstanceFilter();
        model.SelectedInstance = items[0];
        var originalPage = entry == "overview" || steam ? "Manage" : speedrun ? "Speedrun" : "Versions";
        model.CurrentPage = originalPage;
        if (speedrun)
        {
            model.Instances.SpeedrunInstances.Add(items[0]);
            model.SelectedSpeedrunInstance = items[0];
        }
        var targets = entry == "bulk" ? items.Take(2).ToArray() : [items[0]];
        var window = new MainWindow { Width = 1100, Height = 720 };
        window.Show();
        window.DataContext = model;
        try
        {
            UiInteraction.Layout(window);
            if (entry == "bulk")
            {
                UiInteraction.Click(window, Find(model.Loc["SelectMultiple"]));
                foreach (var target in targets)
                {
                    var button = window.GetVisualDescendants().OfType<Button>().Single(button =>
                        button.Classes.Contains("cfp-instance-main") && ReferenceEquals(button.DataContext, target));
                    UiInteraction.Click(window, button);
                }
                UiInteraction.Click(window, Find(model.Loc["DeleteSelectedInstances"]));
            }
            else if (entry == "menu")
            {
                var more = window.GetVisualDescendants().OfType<Button>().Single(button =>
                    ReferenceEquals(button.DataContext, items[0]) && button.Flyout is not null);
                window.MouseMove(UiInteraction.Bounds(more, window).Center);
                UiInteraction.Layout(window);
                UiInteraction.Click(window, more);
                var flyout = Assert.IsType<Flyout>(more.Flyout);
                var menu = Assert.IsType<StackPanel>(flyout.Content);
                var delete = menu.Children.OfType<Button>().Single(button => Equals(button.Content, model.Loc["DeleteInstance"]));
                var popup = Assert.IsAssignableFrom<TopLevel>(TopLevel.GetTopLevel(delete));
                var point = delete.TranslatePoint(new Point(delete.Bounds.Width / 2, delete.Bounds.Height / 2), popup)!.Value;
                var hit = Assert.IsAssignableFrom<Visual>(popup.InputHitTest(point));
                Assert.True(hit == delete || delete.IsVisualAncestorOf(hit));
                popup.MouseDown(point, MouseButton.Left);
                popup.MouseUp(point, MouseButton.Left);
            }
            else
            {
                var delete = Find(model.Loc["DeleteInstance"]);
                delete.BringIntoView();
                UiInteraction.Click(window, delete);
            }

            await UiInteraction.UntilAsync(() => window.GetVisualDescendants().OfType<InstanceDeletionDialogView>().Any());
            var dialog = Assert.Single(window.GetVisualDescendants().OfType<InstanceDeletionDialogView>());
            var prompt = Assert.IsType<InstanceDeletionDialogViewModel>(dialog.DataContext);
            Assert.Contains("ok", prompt.Prompt);
            foreach (var target in targets)
            {
                Assert.Contains(target.Name, prompt.Target);
                Assert.Contains(target.RootPath, prompt.Target);
            }
            Assert.DoesNotContain(items[2].RootPath, prompt.Target);
            var input = Assert.Single(dialog.GetVisualDescendants().OfType<TextBox>());
            var actions = dialog.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).ToArray();
            var confirm = Assert.Single(actions, button => button.Command == prompt.DeleteCommand);
            var unregister = actions.SingleOrDefault(button => button.Command == prompt.UnregisterCommand);
            Assert.Equal(steam, unregister is not null);
            await UiInteraction.UntilAsync(() => input.IsFocused);
            Assert.False(confirm.IsEffectivelyEnabled);
            if (steam) Assert.False(unregister!.IsEffectivelyEnabled);
            UiInteraction.Key(window, Key.Enter, PhysicalKey.Enter);
            Assert.True(input.IsFocused);
            window.KeyTextInput("o");
            UiInteraction.Key(window, Key.Enter, PhysicalKey.Enter);
            Assert.True(dialog.IsAttachedToVisualTree());
            Assert.False(confirm.IsEffectivelyEnabled);
            Assert.False(prompt.DeleteCommand.CanExecute(null));
            Assert.Empty(deleted);

            window.KeyTextInput("k");
            UiInteraction.Layout(window);
            Assert.True(confirm.IsEffectivelyEnabled);
            Assert.Empty(deleted);
            Assert.All(items, item => Assert.True(Directory.Exists(item.RootPath)));
            if (entry == "bulk" && ending == "click")
            {
                window.KeyTextInput("!");
                UiInteraction.Key(window, Key.Enter, PhysicalKey.Enter);
                Assert.False(confirm.IsEffectivelyEnabled);
                Assert.Empty(deleted);
                input.SelectAll();
                window.KeyTextInput(" OK ");
                UiInteraction.Layout(window);
                Assert.True(confirm.IsEffectivelyEnabled);
            }
            if (steam)
            {
                Assert.True(unregister!.IsEffectivelyEnabled);
                UiInteraction.Key(window, Key.Enter, PhysicalKey.Enter);
                Assert.True(input.IsFocused);
                Assert.True(dialog.IsAttachedToVisualTree());
                Assert.Contains(registration, model.Instances.GameDirectories);
                Assert.Empty(deleted);
            }
            if (ending == "switch")
            {
                if (speedrun)
                {
                    model.Instances.SpeedrunInstances.Add(items[1]);
                    model.SelectedSpeedrunInstance = items[1];
                }
                else model.SelectedInstance = items[1];
            }

            if (ending == "escape") UiInteraction.Key(window, Key.Escape, PhysicalKey.Escape);
            else if (ending == "cancel") UiInteraction.Click(window, actions.Single(button => button.Command == prompt.CancelCommand));
            else if (ending == "enter") UiInteraction.Key(window, Key.Enter, PhysicalKey.Enter);
            else UiInteraction.Click(window, entry == "unregister" ? unregister! : confirm);

            await UiInteraction.UntilAsync(() => !dialog.IsAttachedToVisualTree() && !model.IsBusy);
            if (ending is "switch" or "escape" or "cancel")
            {
                Assert.Equal(originalPage, model.CurrentPage);
                Assert.Empty(deleted);
                Assert.Equal(3, model.Instances.Instances.Count);
                Assert.All(items, item => Assert.True(Directory.Exists(item.RootPath)));
                Assert.Contains(registration, model.Instances.GameDirectories);
                if (ending == "switch") Assert.Same(items[1], speedrun ? model.SelectedSpeedrunInstance : model.SelectedInstance);
                return;
            }

            await UiInteraction.UntilAsync(() => !model.IsBusy && (entry == "unregister"
                ? !model.Instances.GameDirectories.Contains(registration)
                : model.Instances.Instances.Count == 3 - targets.Length));
            Assert.Equal("Versions", model.CurrentPage);
            UiInteraction.Layout(window);
            var addDirectory = Find(model.Loc["AddGameDirectory"]);
            UiInteraction.Hit(window, addDirectory, UiInteraction.Bounds(addDirectory, window).Center);
            if (entry == "unregister")
            {
                Assert.Empty(deleted);
                Assert.All(items, item => Assert.True(Directory.Exists(item.RootPath)));
            }
            else
            {
                Assert.Equal(targets.Select(item => item.Id), deleted);
                Assert.All(targets, item => Assert.False(Directory.Exists(item.RootPath)));
                Assert.True(Directory.Exists(items[2].RootPath));
                Assert.Contains(registration, model.Instances.GameDirectories);
                Assert.Same(registration, model.Instances.SelectedGameDirectory);
                Assert.Equal(versionRoot, model.VersionRoot);
                Assert.True(Directory.Exists(versionRoot));
                Assert.Equal(3 - targets.Length, registration.InstanceCount);
            }
            Assert.Null(model.ErrorMessage);
        }
        finally
        {
            typeof(MainWindow).GetField("closeAfterDispose", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, true);
            window.Close();
        }

        Button Find(string name) => window.GetVisualDescendants().OfType<Button>().Single(button =>
            button.IsEffectivelyVisible && AutomationProperties.GetName(button) == name);
    }
}
