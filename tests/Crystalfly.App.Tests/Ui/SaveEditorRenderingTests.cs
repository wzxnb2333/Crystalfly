using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Crystalfly.App.ViewModels;
using Crystalfly.App.ViewModels.Dialogs;
using Crystalfly.App.Views;
using Crystalfly.Core.Configuration;
using Crystalfly.Core.Saves;
using Crystalfly.Core.Snapshots;
using Ursa.Controls;

namespace Crystalfly.App.Tests.Ui;

public sealed class SaveEditorRenderingTests
{
    [AvaloniaTheory]
    [InlineData(false, "Save")]
    [InlineData(false, "SaveDiscard")]
    [InlineData(false, "Conflict")]
    [InlineData(true, "Conflict")]
    [InlineData(true, "SaveDiscard")]
    public async Task Closing_dirty_save_waits_for_choice_and_stays_open_on_conflict(bool update, string choice)
    {
        var root = Path.Combine(Path.GetTempPath(), "crystalfly-close-save", Guid.NewGuid().ToString("N"));
        var live = Directory.CreateDirectory(Path.Combine(root, "instances/instance/local-low")).FullName;
        var file = Path.Combine(live, "user1.dat");
        await SaveFileCodec.EncryptAsync(file, """{"geo":10}""");
        var model = new MainViewModel(root);
        var editor = new SaveEditorViewModel(new NamedSnapshotService(root, $"Crystalfly.Close.{Guid.NewGuid():N}"), "instance", null, "Practice");
        var window = new MainWindow();
        window.Show();
        window.DataContext = model;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        try
        {
            await editor.InitializeAsync();
            model.SaveEditor = editor;
            Assert.Single(editor.Entries).Value = "20";
            window.Close();
            window.Close();
            await WaitForAsync(() => Dialogs().Length > 0);
            Assert.Single(Dialogs());
            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            window.KeyRelease(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            await WaitForAsync(() => Dialogs().Length == 0 && window.IsExternalCommandReady);
            Assert.True(window.IsVisible && editor.IsDirty);
            if (choice == "Conflict") await SaveFileCodec.EncryptAsync(file, """{"geo":99}""");
            var updaterStarted = false;
            var updateTask = update ? window.StartApplicationUpdateAsync(model, _ =>
            {
                updaterStarted = true;
                return Task.FromResult(true);
            }) : null;
            if (!update) window.Close();
            await WaitForAsync(() => Dialogs().Length > 0);
            var prompt = Assert.Single(Dialogs());
            var button = prompt.GetVisualDescendants().OfType<Button>().Single(b =>
                AutomationProperties.GetName(b) == model.Loc[choice == "Conflict" ? "Save" : choice]);
            button.Command!.Execute(button.CommandParameter);
            if (updateTask is not null) Assert.Equal(choice != "Conflict", await updateTask.WaitAsync(timeout.Token));
            if (choice == "Conflict")
            {
                await WaitForAsync(() => window.IsExternalCommandReady);
                Assert.True(window.IsVisible && editor.IsDirty);
                Assert.Equal("""{"geo":99}""", await SaveFileCodec.DecryptAsync(file));
            }
            else
            {
                await WaitForAsync(() => !window.IsVisible);
                Assert.Equal(choice == "Save" ? """{"geo":20}""" : """{"geo":10}""", await SaveFileCodec.DecryptAsync(file));
            }
            Assert.Equal(update && choice != "Conflict", updaterStarted);
        }
        finally
        {
            model.SaveEditor = null;
            if (window.IsVisible) window.Close();
            await model.DisposeAsync();
            Directory.Delete(root, true);
        }

        CustomDialogControl[] Dialogs() => window.GetVisualDescendants().OfType<CustomDialogControl>()
            .Where(d => d.DataContext is ConfirmationDialogViewModel { HasAlternate: true }).ToArray();
        async Task WaitForAsync(Func<bool> condition)
        {
            while (!condition())
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10, timeout.Token);
            }
        }
    }

    [AvaloniaFact]
    public async Task Save_fields_show_chinese_labels_and_switch_language_without_reloading_values()
    {
        var root = Path.Combine(Path.GetTempPath(), "crystalfly-save-localization-ui", Guid.NewGuid().ToString("N"));
        var viewModel = new MainViewModel(root)
        {
            CurrentPage = "Manage",
            CurrentManageTab = "Snapshots"
        };
        viewModel.Settings.SelectedLanguage = new(UiLanguage.SimplifiedChinese, "简体中文");
        viewModel.Loc.Apply(UiLanguage.SimplifiedChinese);
        var geo = new SaveEntryViewModel(new SaveEntry("playerData.geo", "1250", SaveEntry.KindNumber));
        var dash = new SaveEntryViewModel(new SaveEntry("playerData.hasDash", "true", SaveEntry.KindBoolean));
        var scene = new SaveEntryViewModel(new SaveEntry("playerData.respawnScene", "Town", SaveEntry.KindString));
        var editor = new SaveEditorViewModel(
            new NamedSnapshotService(root, $"Crystalfly.SaveLocalizationUi.{Guid.NewGuid():N}"),
            "instance", null, "存档", viewModel.Loc)
        {
            Entries = [geo, dash, scene],
            ShowAllFields = true,
            IsLoaded = true
        };
        editor.Slots.Add("user1.dat");
        viewModel.SaveEditor = editor;
        var window = new MainWindow { Width = 900, Height = 600, DataContext = viewModel };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            var list = window.GetVisualDescendants().OfType<ListBox>()
                .Single(control => control.Classes.Contains("cfp-save-entry-list"));
            Assert.Contains(list.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "吉欧");
            Assert.Contains(list.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "playerData.geo");
            var sceneCaption = Assert.Single(list.GetVisualDescendants().OfType<TextBlock>(),
                text => text.Text == "德特茅斯" && text.IsEffectivelyVisible);
            var sceneInput = list.GetVisualDescendants().OfType<TextBox>().Single(box => box.Text == "Town");
            Assert.True(sceneInput.Focus());
            Assert.Equal("Town", sceneInput.Text);
            var boolean = Assert.Single(list.GetVisualDescendants().OfType<CheckBox>(), control => control.IsVisible);
            Assert.Equal("蛾翼披风（冲刺）", AutomationProperties.GetName(boolean));
            Assert.Equal("是", boolean.Content);
            boolean.IsChecked = false;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("false", dash.Value);
            Assert.Equal("否", boolean.Content);

            viewModel.Settings.SelectedLanguage = new(UiLanguage.English, "English");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("playerData.hasDash", AutomationProperties.GetName(boolean));
            Assert.Equal("No", boolean.Content);
            Assert.False(sceneCaption.IsEffectivelyVisible);
            Assert.Equal("Town", sceneInput.Text);
            Assert.Equal("playerData.geo", geo.DisplayName);
            Assert.Equal("1250", geo.Value);

            viewModel.Settings.SelectedLanguage = new(UiLanguage.SimplifiedChinese, "简体中文");
            Dispatcher.UIThread.RunJobs();
            var search = window.GetVisualDescendants().OfType<TextBox>().Single(t => t.Name == "SaveFieldSearchBox");
            search.Text = "德特茅斯";
            Dispatcher.UIThread.RunJobs();
            Assert.Same(scene, Assert.Single(editor.VisibleEntries));
            Assert.Contains(list.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "德特茅斯" && t.IsEffectivelyVisible);
            Assert.Equal(3, editor.Entries.Count);
            Assert.Equal("false", dash.ToEntry().Value);

            editor.SearchText = "";
            var unset = new SaveEntryViewModel(new SaveEntry("modData.unset", "", SaveEntry.KindNull));
            var empty = new SaveEntryViewModel(new SaveEntry("modData.empty", "", SaveEntry.KindString));
            editor.Entries = [unset, empty];
            Dispatcher.UIThread.RunJobs();
            var inputs = list.GetVisualDescendants().OfType<TextBox>().ToArray();
            var nullInput = Assert.Single(inputs, box => box.DataContext == unset);
            Assert.True(nullInput.IsReadOnly);
            Assert.False(nullInput.IsEnabled);
            var emptyInput = Assert.Single(inputs, box => box.DataContext == empty);
            Assert.False(emptyInput.IsReadOnly);
            Assert.True(emptyInput.IsEnabled);
        }
        finally
        {
            window.Close();
            await viewModel.DisposeAsync();
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [AvaloniaFact]
    public async Task Large_save_realizes_only_visible_editor_rows()
    {
        var root = Path.Combine(Path.GetTempPath(), "crystalfly-save-editor", Guid.NewGuid().ToString("N"));
        var viewModel = new MainViewModel(root)
        {
            CurrentPage = "Manage",
            CurrentManageTab = "Snapshots",
            SaveEditor = new SaveEditorViewModel(
                new NamedSnapshotService(root, $"Crystalfly.SaveEditorTests.{Guid.NewGuid():N}"),
                "instance",
                null,
                "Large save")
            {
                Entries = Enumerable.Range(0, 12_360)
                    .Select(index => new SaveEntryViewModel(new SaveEntry(
                        $"playerData.entry{index}",
                        index.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        SaveEntry.KindNumber)))
                    .ToArray(),
                IsLoaded = true
            }
        };
        var window = new MainWindow
        {
            Width = 1280,
            Height = 720,
            DataContext = viewModel
        };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        try
        {
            var list = window.GetVisualDescendants().OfType<ListBox>()
                .Single(control => control.Classes.Contains("cfp-save-entry-list"));
            var realizedEditors = list.GetVisualDescendants().OfType<TextBox>().Count();

            Assert.InRange(realizedEditors, 1, 100);
        }
        finally
        {
            window.Close();
            await viewModel.DisposeAsync();
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private static void AssertCentered(Control indicator, Control host)
    {
        var center = indicator.TranslatePoint(
            new Point(indicator.Bounds.Width / 2, indicator.Bounds.Height / 2),
            host);

        Assert.NotNull(center);
        Assert.InRange(Math.Abs(center.Value.X - host.Bounds.Width / 2), 0, 0.5);
        Assert.InRange(Math.Abs(center.Value.Y - host.Bounds.Height / 2), 0, 0.5);
    }
}
