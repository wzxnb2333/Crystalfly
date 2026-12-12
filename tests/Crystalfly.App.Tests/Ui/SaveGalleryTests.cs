using Avalonia;
using Avalonia.Controls;
using Avalonia.Automation;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Crystalfly.App.ViewModels;
using Crystalfly.App.Views;
using Crystalfly.App.Views.Controls;
using Crystalfly.Core.Configuration;
using Crystalfly.Core.Models;
using Crystalfly.Core.Saves;
using Crystalfly.Core.Snapshots;
using SkiaSharp;

namespace Crystalfly.App.Tests.Ui;

public sealed class SaveGalleryTests
{
    [AvaloniaTheory]
    [InlineData(GameId.HollowKnight)]
    [InlineData(GameId.Silksong)]
    public async Task Game_layout_opens_the_exact_slot_and_preserves_its_source(GameId game)
    {
        var root = Path.Combine(Path.GetTempPath(), "Crystalfly.SaveMenu", Guid.NewGuid().ToString("N"));
        var library = Directory.CreateDirectory(Path.Combine(root, "versions")).FullName;
        var installation = Directory.CreateDirectory(Path.Combine(library, "practice")).FullName;
        var data = new CrystalflyPaths(root, false).GetVersionDataRoot(library, game);
        var live = Path.Combine(data, "instances", "practice", "local-low");
        var prefix = game == GameId.Silksong ? "76561190000000000/" : "";
        var output = Environment.GetEnvironmentVariable("CRYSTALFLY_SAVE_UI_CAPTURE");
        var realGame = Environment.GetEnvironmentVariable(game == GameId.Silksong ? "CRYSTALFLY_SAVE_ART_SS" : "CRYSTALFLY_SAVE_ART_HK");
        var def = GameDefinition.Get(game);
        Directory.CreateDirectory(Path.Combine(live, prefix));
        if (output is not null && realGame is not null) CopyMenuResources(def, realGame, installation);
        var vm = new MainViewModel(Path.Combine(root, "app"));
        var window = new MainWindow { RequestedThemeVariant = ThemeVariant.Light };
        try
        {
            if (game == GameId.Silksong)
            {
                await vm.SelectGameCommand.ExecuteAsync("Silksong");
                await vm.WaitForGameInstanceRefreshAsync();
                Directory.CreateDirectory(Path.Combine(live, "default"));
                Directory.CreateDirectory(Path.Combine(live, "76561190000000001"));
                await WriteSlot("default/user1.dat", 23, 45);
            }
            await WriteSlot(prefix + "user1.dat", game == GameId.Silksong ? 13 : 4, 1250, 84);
            await WriteSlot(prefix + "user2.dat", game == GameId.Silksong ? 12 : 16, 680, 0);
            var service = new NamedSnapshotService(data, "Crystalfly.SaveGallery." + Guid.NewGuid().ToString("N"), gameId: game);
            var snapshot = await service.CreateAsync("practice", "练习前");
            vm.VersionRoot = library;
            vm.SelectedInstance = new(new InstanceRecord { GameId = game, Id = "practice", RootPath = installation,
                Name = game == GameId.Silksong ? "纺络 · 探索" : "圣巢 · 日常", BuildId = game == GameId.Silksong ? "silksong-1.0.30000" : "1.5.78.11833" }, "", "", 0);
            vm.CurrentPage = "Manage";
            vm.CurrentManageTab = "Snapshots";
            vm.Settings.SelectedMotionPreference = new(UiMotionPreference.Off, "");
            window.Show();
            window.DataContext = vm;
            var gallery = Assert.IsType<SaveGalleryViewModel>(vm.SaveGallery);
            await gallery.Loading;
            Layout();
            var workspace = window.GetVisualDescendants().OfType<SaveWorkspaceView>().Single();
            var profilePicker = workspace.GetVisualDescendants().OfType<ComboBox>().Single();
            Assert.Equal(game == GameId.Silksong, profilePicker.IsEffectivelyVisible);
            if (game == GameId.Silksong) profilePicker.SelectedItem = gallery.Profiles.Single(p => p.Prefix == prefix);
            Assert.Equal(4, gallery.Cards.Count);
            Assert.True(gallery.Cards[0].CanOpen);
            Assert.False(gallery.Cards[2].Exists);
            Assert.Equal("1250", gallery.Cards[0].Money);
            Assert.Equal(game == GameId.Silksong ? "84" : "", gallery.Cards[0].ShellShards);
            Assert.Equal(game == GameId.Silksong ? "0" : "", gallery.Cards[1].ShellShards);
            Assert.NotNull(game == GameId.Silksong ? gallery.Icons.ShellShards : gallery.Icons.Soul);
            foreach (var language in new[] { UiLanguage.English, UiLanguage.SimplifiedChinese })
            {
                vm.SelectedLanguage = new(language, language.ToString());
                Layout();
                var zh = language == UiLanguage.SimplifiedChinese;
                var named = AutomationProperties.GetName(Buttons()[0])!;
                Assert.Contains(gallery.Cards[0].Title, named);
                Assert.Contains(gallery.Cards[0].Time, named);
                Assert.Contains(zh ? "生命上限 6" : "Max health 6", named);
                Assert.Contains(game == GameId.Silksong ? (zh ? "1250 念珠" : "Rosaries 1250") : (zh ? "1250 吉欧" : "1250 Geo"), named);
                if (game == GameId.Silksong)
                {
                    Assert.Contains(zh ? "84 甲壳碎片" : "Shell shards 84", named);
                    Assert.Contains(zh ? "0 甲壳碎片" : "Shell shards 0", AutomationProperties.GetName(Buttons()[1])!);
                }
                Assert.DoesNotContain(zh ? "生命上限" : "Max health", AutomationProperties.GetName(Buttons()[2])!);
                Assert.Equal(gallery.Cards[0].ActionHint, AutomationProperties.GetHelpText(Buttons()[0]));
            }
            if (output is not null && realGame is not null)
            {
                Assert.NotNull(gallery.Icons.Mask);
                Assert.IsType<Bitmap>(gallery.Icons.Currency);
                Assert.NotNull(gallery.Cards[0].Artwork);
                Assert.NotNull(gallery.Cards[1].Artwork);
                if (game == GameId.Silksong)
                {
                    Assert.NotNull(gallery.Cards[0].Crest);
                    Assert.IsType<Bitmap>(gallery.Icons.ShellShards);
                }
                else Assert.IsType<Bitmap>(gallery.Icons.Soul);
            }
            foreach (var (w,h) in new[] { (1100,720), (900,600) })
            {
                window.Width = w; window.Height = h;
                Layout();
                var buttons = Buttons();
                Assert.Equal(4, buttons.Length);
                var first = buttons[0].TranslatePoint(default, window)!.Value;
                var last = buttons[^1].TranslatePoint(default, window)!.Value;
                if (game == GameId.Silksong) { Assert.Equal(first.Y, last.Y, 1); Assert.True(last.X > first.X); }
                else { Assert.Equal(first.X, last.X, 1); Assert.True(last.Y > first.Y); }
                Assert.True(last.X + buttons[^1].Bounds.Width <= w && last.Y + buttons[^1].Bounds.Height <= h);
                await CaptureAsync($"{game}-slots-{w}");
            }
            Assert.Equal(ThemeVariant.Light, Buttons()[2].ActualThemeVariant);
            if (output is not null)
            {
                window.RequestedThemeVariant = ThemeVariant.Dark;
                Layout();
                Assert.Equal(ThemeVariant.Dark, Buttons()[2].ActualThemeVariant);
                await CaptureAsync($"{game}-slots-dark");
                window.RequestedThemeVariant = ThemeVariant.Light;
                Layout();
            }
            if (!vm.Snapshots.Any(s => s.Id == snapshot.Id)) vm.Snapshots.Add(snapshot);
            Assert.True(vm.ChooseSaveSource(snapshot));
            await vm.SaveGallery!.Loading;
            await CaptureAsync($"{game}-snapshot");
            Assert.True(vm.ChooseSaveSource(null));
            gallery = Assert.IsType<SaveGalleryViewModel>(vm.SaveGallery);
            await gallery.Loading;
            Layout();
            Assert.True(Buttons()[0].Focus(NavigationMethod.Tab));
            Assert.Same(Buttons()[0], window.FocusManager!.GetFocusedElement());
            if (game == GameId.Silksong) UiInteraction.Key(window, Key.Right, PhysicalKey.ArrowRight);
            else UiInteraction.Key(window, Key.Down, PhysicalKey.ArrowDown);
            Assert.True(Buttons()[1].IsFocused);
            var card = gallery.Cards[1];
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            using (var wait = new CancellationTokenSource(TimeSpan.FromSeconds(6)))
                while (vm.SaveEditor?.IsLoaded != true) await Task.Delay(10, wait.Token);
            var editor = Assert.IsType<SaveEditorViewModel>(vm.SaveEditor);
            Assert.False(profilePicker.IsEffectivelyVisible);
            Assert.Equal(card.Path, editor.SelectedSlot);
            Assert.Contains(editor.DisplayedEntries, e => e.Path == "playerData.geo");
            Layout();
            var fieldPath = game == GameId.Silksong ? "playerData.ShellShards" : "playerData.MPCharge";
            var emblem = workspace.GetVisualDescendants().OfType<Image>().Single(image => image.Name == "FieldArtwork" &&
                image.DataContext is SaveEntryViewModel entry && entry.Path == fieldPath);
            Assert.True(emblem.IsEffectivelyVisible);
            Assert.Same(game == GameId.Silksong ? gallery.Icons.ShellShards : gallery.Icons.Soul, emblem.Source);
            foreach (var (w,h) in new[] { (900,600), (1100,720) })
            {
                window.Width = w; window.Height = h;
                Layout();
                await CaptureAsync($"{game}-editor-{w}");
            }
            editor.SearchText = "modData.unmapped";
            var mod = Assert.Single(editor.DisplayedEntries);
            mod.Value = "changed";
            foreach (var (language, expected) in new[]
            {
                (UiLanguage.English, "Discard edits and reload save"),
                (UiLanguage.SimplifiedChinese, "放弃编辑并重新读取存档")
            })
            {
                vm.SelectedLanguage = new(language, language.ToString());
                Layout();
                var reset = workspace.GetVisualDescendants().OfType<Button>()
                    .Single(button => ReferenceEquals(button.Command, editor.ResetCommand));
                Assert.True(reset.IsEffectivelyVisible && reset.IsEffectivelyEnabled);
                Assert.Equal(expected, ToolTip.GetTip(reset));
                Assert.Equal(expected, AutomationProperties.GetName(reset));
            }
            Assert.False(vm.ChooseSaveSource(snapshot));
            vm.SelectPageCommand.Execute("Launch");
            vm.SelectManageTabCommand.Execute("Config");
            Assert.Equal("Manage", vm.CurrentPage);
            Assert.Equal("Snapshots", vm.CurrentManageTab);
            vm.ExitSaveEditorCommand.Execute(null);
            Assert.Same(editor, vm.SaveEditor);
            await editor.SaveCommand.ExecuteAsync(null);
            Assert.NotNull(editor.SelectedSlot);
            Assert.Contains("changed", await service.DecryptSaveAsync("practice", null, card.Path));
            Assert.DoesNotContain("changed", await service.DecryptSaveAsync("practice", snapshot.Id, card.Path));
            editor.SearchText = "";
            vm.ExitSaveEditorCommand.Execute(null);
            await vm.SaveGallery!.Loading;
            Layout();
            Assert.True(Buttons()[1].IsFocused);
            Assert.True(vm.ChooseSaveSource(snapshot));
            await vm.SaveGallery!.Loading;
            Assert.Equal(snapshot.Id, vm.SaveGallery.SnapshotId);
            Assert.Equal(snapshot.Name, vm.SaveSourceName);
            Assert.Null(await vm.OpenGallerySlotAsync(vm.SaveGallery.Cards[3]));
            if (game == GameId.Silksong)
            {
                profilePicker.SelectedItem = vm.SaveGallery.Profiles.Single(p => p.Prefix == "default/");
                Assert.Equal("45", vm.SaveGallery.Cards[0].Money);
                Assert.Empty(vm.SaveGallery.Cards[0].ShellShards);
                Layout();
                Assert.DoesNotContain("甲壳碎片", AutomationProperties.GetName(Buttons()[0])!);
                Assert.DoesNotContain("生命上限", AutomationProperties.GetName(Buttons()[3])!);
            }
            Assert.True(vm.ChooseSaveSource(null));
            var firstLoad = vm.SaveGallery!.Loading;
            Assert.True(vm.ChooseSaveSource(snapshot));
            var supersededLoad = vm.SaveGallery!.Loading;
            Assert.True(vm.ChooseSaveSource(null));
            await Task.WhenAll(firstLoad, supersededLoad, vm.SaveGallery!.Loading);
            Assert.Null(vm.SaveGallery.SnapshotId);
            if (game == GameId.Silksong)
            {
                vm.SaveGallery.SelectedProfile = vm.SaveGallery.Profiles.Single(p => p.Prefix == "76561190000000001/");
                var empty = vm.SaveGallery.Cards[3];
                Assert.False(empty.Exists);
                var importer = Assert.IsType<SaveEditorViewModel>(await vm.OpenGallerySlotAsync(empty));
                Assert.Equal(empty.Path, importer.ImportSlot);
                var input = Path.Combine(live, prefix, "user1.dat");
                var preview = await importer.PreviewImportAsync(input, importer.ImportSlot);
                await importer.ImportFileAsync(input, importer.ImportSlot, preview);
                Assert.Equal(empty.Path, importer.SelectedSlot);
                Assert.Contains("1250", await service.DecryptSaveAsync("practice", null, empty.Path));
                vm.ExitSaveEditorCommand.Execute(null);
                await vm.SaveGallery!.Loading;
            }
            await File.WriteAllBytesAsync(Path.Combine(live, prefix + "user3.dat"), [1, 2, 3]);
            vm.RefreshSaveGallery(force: true);
            await vm.SaveGallery!.Loading;
            vm.SaveGallery.SelectedProfile = vm.SaveGallery.Profiles.Single(p => p.Prefix == prefix);
            Assert.True(vm.SaveGallery.Cards[2].Unreadable);
            Assert.False(vm.SaveGallery.Cards[3].Exists);
            Layout();
            var damaged = vm.SaveGallery.Cards[2];
            Assert.True(Buttons().Single(b => b.Tag == damaged).IsEffectivelyEnabled);
            Assert.DoesNotContain("生命上限", AutomationProperties.GetName(Buttons().Single(b => b.Tag == damaged))!);
            var recovery = Assert.IsType<SaveEditorViewModel>(await vm.OpenGallerySlotAsync(damaged));
            Assert.True(recovery.IsUnreadable && recovery.CanImport);
            Assert.Equal(prefix + "user3.dat", recovery.ImportSlot);
            var raw = Path.Combine(root, "damaged.dat");
            await recovery.ExportFileAsync(raw);
            Assert.Equal(new byte[] { 1, 2, 3 }, await File.ReadAllBytesAsync(raw));
            var damagedSnapshot = await service.CreateAsync("practice", "Damaged slot");
            var replacement = Path.Combine(live, prefix, "user2.dat");
            var replacementBytes = await File.ReadAllBytesAsync(replacement);
            var corruptBytes = await File.ReadAllBytesAsync(Path.Combine(live, damaged.Path));
            var picker = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var staleImport = window.ImportSaveFileAsync(() => picker.Task);
            vm.ExitSaveEditorCommand.Execute(null);
            await vm.SaveGallery!.Loading;
            var other = Assert.IsType<SaveEditorViewModel>(await vm.OpenGallerySlotAsync(vm.SaveGallery.Cards[1]));
            Assert.NotEqual(damaged.Path, other.ImportSlot);
            picker.SetResult(replacement);
            await staleImport.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Empty(window.GetVisualDescendants().OfType<Crystalfly.App.Views.Dialogs.ConfirmationDialogView>());
            Assert.Equal(corruptBytes, await File.ReadAllBytesAsync(Path.Combine(live, damaged.Path)));
            vm.ExitSaveEditorCommand.Execute(null);
            await vm.SaveGallery!.Loading;
            recovery = Assert.IsType<SaveEditorViewModel>(await vm.OpenGallerySlotAsync(vm.SaveGallery.Cards[2]));
            foreach (var operation in new[] { "cancel", "changed", "running", "confirm" })
            {
                var import = window.ImportSaveFileAsync(() => Task.FromResult<string?>(replacement));
                await UiInteraction.UntilAsync(() => window.GetVisualDescendants().OfType<Crystalfly.App.Views.Dialogs.ConfirmationDialogView>().Any());
                var dialog = window.GetVisualDescendants().OfType<Crystalfly.App.Views.Dialogs.ConfirmationDialogView>().Single();
                var details = Assert.IsType<Crystalfly.App.ViewModels.Dialogs.ConfirmationDialogViewModel>(dialog.DataContext);
                Assert.Equal(replacement, details.Target);
                Assert.Contains(damaged.Path, details.Message, StringComparison.Ordinal);
                Assert.Equal(vm.Loc["SaveImport"], details.ConfirmText);
                await UiInteraction.UntilAsync(() =>
                {
                    UiInteraction.Layout(window);
                    return dialog.IsKeyboardFocusWithin;
                });
                vm.IsGameRunning = operation == "running";
                if (operation == "changed") await WriteSlot(prefix + "user2.dat", 4, 999);
                UiInteraction.Layout(window);
                Assert.True(dialog.IsKeyboardFocusWithin);
                var cmd = operation == "cancel" ? details.CancelCommand : details.ConfirmCommand;
                UiInteraction.Click(window, dialog.GetVisualDescendants().OfType<Button>().Single(b => b.Command == cmd));
                await import;
                await UiInteraction.UntilAsync(() => !window.GetVisualDescendants().Contains(dialog));
                vm.IsGameRunning = false;
                if (operation == "running")
                    recovery = Assert.IsType<SaveEditorViewModel>(await vm.OpenGallerySlotAsync(vm.SaveGallery!.Cards[2]));
                if (operation == "changed")
                {
                    Assert.Contains(vm.Loc["SaveImportChanged"], vm.ErrorMessage);
                    await File.WriteAllBytesAsync(replacement, replacementBytes);
                }
                if (operation != "confirm") Assert.Equal(corruptBytes, await File.ReadAllBytesAsync(Path.Combine(live, damaged.Path)));
                Assert.Equal(replacementBytes, await File.ReadAllBytesAsync(replacement));
            }
            Assert.False(recovery.IsUnreadable);
            Assert.Equal(replacementBytes, await File.ReadAllBytesAsync(Path.Combine(live, damaged.Path)));
            Assert.Equal(replacementBytes, await File.ReadAllBytesAsync(replacement));
            var backup = Assert.Single(Directory.GetFiles(Path.Combine(data, "instances/practice/save-edit-backups"), "*-user3.dat"));
            Assert.Equal(new byte[] { 1, 2, 3 }, await File.ReadAllBytesAsync(backup));
            vm.ExitSaveEditorCommand.Execute(null);
            vm.Snapshots.Add(damagedSnapshot);
            Assert.True(vm.ChooseSaveSource(damagedSnapshot));
            await vm.SaveGallery!.Loading;
            vm.SaveGallery.SelectedProfile = vm.SaveGallery.Profiles.Single(p => p.Prefix == prefix);
            var snapshotRecovery = Assert.IsType<SaveEditorViewModel>(await vm.OpenGallerySlotAsync(vm.SaveGallery.Cards[2]));
            Assert.True(snapshotRecovery.IsUnreadable);
            Assert.False(snapshotRecovery.CanImport);
            await snapshotRecovery.ExportFileAsync(raw);
            Assert.Equal(new byte[] { 1, 2, 3 }, await File.ReadAllBytesAsync(raw));
        }
        finally
        {
            window.Close();
            await vm.DisposeAsync();
            Directory.Delete(root, true);
        }

        async Task WriteSlot(string path, int zone, int money, int? shards = null)
        {
            var player = new Dictionary<string, object> { ["mapZone"] = zone, ["geo"] = money, ["playTime"] = money * 40,
                ["health"] = 5, ["maxHealth"] = 6 };
            if (game == GameId.Silksong)
            {
                player["silk"] = 3;
                if (shards.HasValue) player["ShellShards"] = shards.Value;
                player["CurrentCrestID"] = money == 1250 ? "Hunter" : "Reaper";
            }
            else { player["MPCharge"] = 44; player["hasDash"] = true; }
            var stats = new { playerData = player, modData = new { unmapped = "original" } };
            await SaveFileCodec.EncryptAsync(Path.Combine(live, path), System.Text.Json.JsonSerializer.Serialize(stats));
        }
        void Layout() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(2); }
        Button[] Buttons() => window.GetVisualDescendants().OfType<Button>().Where(b => b.Tag is SaveSlotCard && b.IsEffectivelyVisible).ToArray();
        async Task CaptureAsync(string name)
        {
            if (output is null) return;
            Directory.CreateDirectory(output);
            await Task.Delay(80);
            Layout();
            using var frame = window.CaptureRenderedFrame();
            Assert.NotNull(frame);
            frame.Save(Path.Combine(output, name + ".png"), new PngBitmapEncoderOptions());
        }
    }

    [Fact]
    public void Area_preview_follows_the_saved_chapter_and_rest_point_and_handles_modded_scenes()
    {
        static SaveArea Read(string json)
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            return SaveArea.Resolve(GameId.Silksong, doc.RootElement);
        }
        var baseZone = Read("""{"mapZone":6}""");
        Assert.Equal("圣堡", baseZone.Chinese);
        var actThree = Read("""{"mapZone":"CITY_OF_SONG","blackThreadWorld":true}""");
        Assert.NotEqual(baseZone.Sprite, actThree.Sprite);
        Assert.Equal("废鸣管风琴", Read("""{"mapZone":6,"extraRestZone":"Organ"}""").Chinese);
        Assert.Equal("钟心镇 · 04", Read("""{"mapZone":0,"respawnScene":"Belltown_04"}""").Chinese);
        Assert.Equal("Mod_Shelter", Read("""{"mapZone":9001,"respawnScene":"Mod_Shelter"}""").Chinese);
        Assert.Equal("Mod_Shelter", Read("""{"mapZone":0,"respawnScene":"Mod_Shelter"}""").Chinese);
    }

    [AvaloniaFact]
    public void Silksong_slot_renders_counter_icons_and_falls_back_to_text_when_icons_are_missing()
    {
        var loc = new LocalizationViewModel();
        loc.Apply(UiLanguage.SimplifiedChinese);
        var instance = new InstanceRecord
        {
            GameId = GameId.Silksong,
            Id = "silksong-test",
            Name = "Silksong",
            BuildId = "1.0.30000",
            RootPath = Path.Combine(Path.GetTempPath(), "Crystalfly.SaveSlotFace", Guid.NewGuid().ToString("N"))
        };
        using var gallery = new SaveGalleryViewModel(instance, instance.RootPath, null, loc, instance.RootPath, CancellationToken.None);
        var card = new SaveSlotCard(1, "user1.dat", true, GameId.Silksong, loc, snapshot: false);
        card.Read("""{"playerData":{"mapZone":13,"geo":1250,"ShellShards":84,"maxHealth":6,"playTime":3600}}""", GameId.Silksong);

        using var withIcons = RenderFace(card, gallery);
        Assert.True(CountMatchingPixels(withIcons, 18, 43, 40, 52, p => p.Red - p.Blue > 25) > 10,
            "Upper half of Silksong rosary icon should render visibly.");
        Assert.True(CountMatchingPixels(withIcons, 18, 53, 40, 63, p => p.Red - p.Blue > 25) > 10,
            "Lower half of Silksong rosary icon should render visibly.");
        Assert.True(CountMatchingPixels(withIcons, 75, 43, 98, 63, p => p.Red < 235 && p.Green < 235 && p.Blue < 235) > 15,
            "Silksong shell shards DrawingImage icon should render visibly at non-zero offset.");

        var noCounterCard = new SaveSlotCard(2, "user2.dat", true, GameId.Silksong, loc, snapshot: false);
        noCounterCard.Read("""{"playerData":{"mapZone":13,"maxHealth":6,"playTime":3600}}""", GameId.Silksong);
        using var baseline = RenderFace(noCounterCard, gallery: null);
        using var fallback = RenderFace(card, gallery: null);
        var baselineInk = CountMatchingPixels(baseline, 18, 43, 180, 65, p => p.Red < 180 && p.Green < 180 && p.Blue < 180);
        var fallbackInk = CountMatchingPixels(fallback, 18, 43, 180, 65, p => p.Red < 180 && p.Green < 180 && p.Blue < 180);
        Assert.True(fallbackInk > baselineInk + 20,
            $"Expected fallback counter text when icons are null (baseline={baselineInk}, fallback={fallbackInk}).");

        var emptyCard = new SaveSlotCard(3, "user3.dat", false, GameId.Silksong, loc, snapshot: false);
        using var empty = RenderFace(emptyCard, gallery);
        var sharpCorner = empty.GetPixel(4, 4);
        var topEdgeBorder = empty.GetPixel(100, 4);
        Assert.Equal(255, sharpCorner.Red);
        Assert.Equal(255, sharpCorner.Green);
        Assert.Equal(255, sharpCorner.Blue);
        Assert.True(topEdgeBorder.Red < 245 || topEdgeBorder.Green < 245 || topEdgeBorder.Blue < 245,
            $"Empty slot should draw a soft card border along its top edge, got RGB({topEdgeBorder.Red},{topEdgeBorder.Green},{topEdgeBorder.Blue}).");
    }

    private static SKBitmap RenderFace(SaveSlotCard card, SaveGalleryViewModel? gallery)
    {
        var face = new SaveSlotFace
        {
            Width = 200,
            Height = 350,
            Card = card,
            Gallery = gallery,
            Background = Brushes.White,
            Foreground = Brushes.Black,
            BorderBrush = Brushes.Blue
        };
        var window = new Window
        {
            Width = 200,
            Height = 350,
            Background = Brushes.White,
            RequestedThemeVariant = ThemeVariant.Light,
            Content = face
        };
        window.Show();
        try
        {
            UiInteraction.Layout(window);
            using var frame = window.CaptureRenderedFrame();
            Assert.NotNull(frame);
            using var stream = new MemoryStream();
            frame.Save(stream, new PngBitmapEncoderOptions());
            stream.Position = 0;
            return SKBitmap.Decode(stream);
        }
        finally
        {
            window.Close();
        }
    }

    private static int CountMatchingPixels(SKBitmap bitmap, int left, int top, int right, int bottom, Func<SKColor, bool> predicate)
    {
        var count = 0;
        for (var y = Math.Max(0, top); y <= Math.Min(bitmap.Height - 1, bottom); y++)
        {
            for (var x = Math.Max(0, left); x <= Math.Min(bitmap.Width - 1, right); x++)
            {
                if (predicate(bitmap.GetPixel(x, y))) count++;
            }
        }
        return count;
    }

    private static void CopyMenuResources(GameDefinition def, string from, string fixture)
    {
        var source = Path.Combine(from, def.DataDirectoryName);
        var target = Path.Combine(fixture, def.DataDirectoryName);
        IEnumerable<string> files = def.Id == GameId.HollowKnight
            ? [Path.Combine(source, "resources.assets"), Path.Combine(source, "resources.assets.resS")]
            : Directory.EnumerateFiles(Path.Combine(source, "StreamingAssets", "aa"), "area*art*.spriteatlas.bundle", SearchOption.AllDirectories);
        foreach (var file in files)
        {
            var path = Path.Combine(target, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.Copy(file, path);
        }
    }
}
