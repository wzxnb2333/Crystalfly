using Crystalfly.App.ViewModels;
using Crystalfly.Core.Configuration;
using Crystalfly.Core.Models;
using Crystalfly.Core.Runtime;
using Crystalfly.Core.Saves;
using Crystalfly.Core.Snapshots;
using System.Text.Json.Nodes;

namespace Crystalfly.App.Tests.ViewModels;

public sealed class SaveEditorViewModelTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "Crystalfly.SaveEditor.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Null_field_text_cannot_be_reported_as_saved_or_exported()
    {
        var live = Directory.CreateDirectory(Path.Combine(root, "instances", "instance", "local-low")).FullName;
        var file = Path.Combine(live, "user1.dat");
        const string original = """{"playerData":{"area":null,"label":""}}""";
        await SaveFileCodec.EncryptAsync(file, original);
        var service = new NamedSnapshotService(root, $"Crystalfly.NullEntry.{Guid.NewGuid():N}", new IdleProcessProbe());
        var editor = new SaveEditorViewModel(service, "instance", null, "Practice");
        Exception? failure = null;
        editor.OperationErrorChanged += error => failure = error;
        await editor.InitializeAsync();
        var unset = Assert.Single(editor.Entries, entry => entry.IsNull);
        unset.Value = "Dirtmouth";
        await editor.SaveCommand.ExecuteAsync(null);
        Assert.IsType<FormatException>(failure);
        Assert.True(editor.IsDirty);
        Assert.Equal(original, await SaveFileCodec.DecryptAsync(file));
        var draft = Path.Combine(root, "draft.dat");
        await editor.ExportFileAsync(draft);
        Assert.IsType<FormatException>(failure);
        Assert.False(File.Exists(draft));
        Assert.True(editor.IsDirty);

        unset.Value = "";
        editor.Entries.Single(entry => entry.Kind == SaveEntry.KindString).Value = "Dirtmouth";
        await editor.SaveCommand.ExecuteAsync(null);
        Assert.Null(failure);
        Assert.False(editor.IsDirty);
        Assert.Equal("""{"playerData":{"area":null,"label":"Dirtmouth"}}""", await SaveFileCodec.DecryptAsync(file));
    }

    [Theory]
    [InlineData("modData.health")]
    [InlineData("playerData.gotCharm_41")]
    [InlineData("[\"playerData.geo\"]")]
    public void Unknown_or_mod_owned_fields_keep_the_original_name(string path)
    {
        var entry = new SaveEntryViewModel(new SaveEntry(path, "true", SaveEntry.KindString));
        Assert.Equal(path, entry.DisplayName);
        Assert.False(entry.HasLocalizedName);
        Assert.Contains("尚无已核实", entry.Description);
        Assert.False(entry.IsBoolean);
        Assert.Equal("true", entry.Value);
    }

    [Theory]
    [InlineData(GameId.Silksong, "playerData.PreMemoryState.ShellShards", "进入记忆前的状态 · 甲壳碎片")]
    [InlineData(GameId.Silksong, "QuestCompletionData.savedData[7].Data.IsAccepted", "祈愿完成记录 · 第 8 项 · 已接受")]
    [InlineData(GameId.Silksong, "playerData.ToolEquips.savedData[2].Data.Slots[10].EquippedTool", "纹章工具配置 · 第 3 项 · 槽位 11 · 已装备工具")]
    [InlineData(GameId.HollowKnight, "playerData.killedBlowFly", "肥波 · 击败记录")]
    [InlineData(GameId.HollowKnight, "sceneData.geoRocks[3].hitsLeft", "场景数据 · 吉欧矿石 · 第 4 项 · 剩余敲击次数")]
    public void Native_fields_keep_game_and_array_context(GameId game, string path, string name)
    {
        var entry = new SaveEntryViewModel(new(path, "0", SaveEntry.KindNumber), game);
        Assert.Equal(name, entry.DisplayName);
        Assert.Contains(path, entry.FieldToolTip);
    }

    [Theory]
    [InlineData("playerData.Tools.savedData[1].Data.ModSetting")]
    [InlineData("modData.PreMemoryState.Health")]
    [InlineData("playerData.PreMemoryState[\"Health.with.dot\"]")]
    [InlineData("playerData.Tools.savedData[\"0\"].Name")]
    public void Unrecognized_keys_inside_known_collections_keep_their_identity(string path)
    {
        var entry = new SaveEntryViewModel(new(path, "Hunter", SaveEntry.KindString), GameId.Silksong);
        Assert.Equal(path, entry.DisplayName);
        Assert.Null(entry.LocalizedValue);
    }

    [Fact]
    public void Silksong_catalog_matches_official_terminology_for_abilities_stations_items_and_areas()
    {
        Assert.Equal("织忆弦针", SaveFieldCatalog.Find(GameId.Silksong, "playerData.hasNeedolin")?.Name);
        Assert.Equal("疾风步（冲刺）", SaveFieldCatalog.Find(GameId.Silksong, "playerData.hasDash")?.Name);
        Assert.Equal("蛛攀术（蹬墙跳）", SaveFieldCatalog.Find(GameId.Silksong, "playerData.hasWalljump")?.Name);
        Assert.Equal("雪灵披风（二段跳）", SaveFieldCatalog.Find(GameId.Silksong, "playerData.hasDoubleJump")?.Name);
        Assert.Equal("飘泊者披风（滑翔）", SaveFieldCatalog.Find(GameId.Silksong, "playerData.hasBrolly")?.Name);
        Assert.Equal("飞针冲刺（飞针索）", SaveFieldCatalog.Find(GameId.Silksong, "playerData.hasHarpoonDash")?.Name);
        Assert.Equal("丝之矛", SaveFieldCatalog.Find(GameId.Silksong, "playerData.hasNeedleThrow")?.Name);
        Assert.Equal("灵丝风暴", SaveFieldCatalog.Find(GameId.Silksong, "playerData.hasThreadSphere")?.Name);
        Assert.Equal("十字绣（弹反）", SaveFieldCatalog.Find(GameId.Silksong, "playerData.hasParry")?.Name);
        Assert.Equal("制作匣升级", SaveFieldCatalog.Find(GameId.Silksong, "playerData.ToolKitUpgrades")?.Name);
        Assert.Equal("盟地商人的面具碎片", SaveFieldCatalog.Find(GameId.Silksong, "playerData.MerchantEnclaveShellFragment")?.Name);
        Assert.Equal("已开通罪石牢狱钟道站", SaveFieldCatalog.Find(GameId.Silksong, "playerData.UnlockedPeakStation")?.Name);
        Assert.Equal("已开通始源钟殿圣脉枢管", SaveFieldCatalog.Find(GameId.Silksong, "playerData.UnlockedEnclaveTube")?.Name);
        Assert.Equal("持有怠惰之钥", SaveFieldCatalog.Find(GameId.Silksong, "playerData.HasSlabKeyA")?.Name);
        Assert.Equal("已取得甲壳标记", SaveFieldCatalog.Find(GameId.Silksong, "playerData.hasMarker_a")?.Name);
        Assert.Equal("已遭遇崇高圣母 灵丝", SaveFieldCatalog.Find(GameId.Silksong, "playerData.encounteredSilk")?.Name);
        Assert.Equal("已击败痛苦的特罗比奥", SaveFieldCatalog.Find(GameId.Silksong, "playerData.defeatedTormentedTrobbio")?.Name);
        Assert.Equal("已遇见织姬", SaveFieldCatalog.Find(GameId.Silksong, "playerData.MetSeamstress")?.Name);

        Assert.Equal("远野", SaveFieldCatalog.ValueName(GameId.Silksong, "FastTravelLocations", "BoneforestEast"));
        Assert.Equal("风蚀长阶", SaveFieldCatalog.ValueName(GameId.Silksong, "FastTravelLocations", "CoralTower"));
        Assert.Equal("罪石牢狱", SaveFieldCatalog.ValueName(GameId.Silksong, "FastTravelLocations", "Peak"));
        Assert.Equal("忆境纪念盒", SaveFieldCatalog.ValueName(GameId.Silksong, "EventTypes", "MemoryLocket"));
        Assert.Equal("简易钥匙", SaveFieldCatalog.ValueName(GameId.Silksong, "EventTypes", "SimpleKey"));
        Assert.Equal("灵丝轴碎片", SaveFieldCatalog.ValueName(GameId.Silksong, "EventTypes", "SpoolPiece"));
        Assert.Equal("第二幕魂丝陷阱结局", SaveFieldCatalog.ValueName(GameId.Silksong, "CompletionState", "Act2SoulSnare"));
        Assert.Equal("无名镇", SaveFieldCatalog.ValueName(GameId.Silksong, "scene", "abandoned_town"));
        Assert.Equal("终界站", SaveFieldCatalog.ValueName(GameId.Silksong, "scene", "tube_hub"));
        Assert.Equal("忆境 · 原初罪者", SaveFieldCatalog.ValueName(GameId.Silksong, "scene", "memory_first_sinner"));
        Assert.Equal("过场 · 钟道兽 · 旅行", SaveFieldCatalog.ValueName(GameId.Silksong, "scene", "cinematic_stag_travel"));
        Assert.Equal("织姬的小屋", SaveFieldCatalog.ValueName(GameId.Silksong, "ExtraRestZones", "SeamstressHut"));
    }

    [Fact]
    public async Task Silksong_field_references_and_inventory_values_are_searchable_without_translating_saved_data()
    {
        const string json = """
            {"playerData":{"LastSetFieldName":"EnclaveState_songKnightFan","PreMemoryState":{"Health":2},"CurrentCrestID":"Hunter","EnclaveState_songKnightFan":4,"Tools":{"savedData":[{"Name":"Lava Charm"},{"Name":"CustomMod.Tool"}]}}}
            """;
        var directory = Directory.CreateDirectory(Path.Combine(root, "instances/instance/local-low/default"));
        var file = Path.Combine(directory.FullName, "user1.dat");
        await SaveFileCodec.EncryptAsync(file, json);
        var loc = new LocalizationViewModel();
        var service = new NamedSnapshotService(root, $"Crystalfly.SilkFieldNames.{Guid.NewGuid():N}", new IdleProcessProbe(), GameId.Silksong);
        var editor = new SaveEditorViewModel(service, "instance", null, "存档", loc, GameId.Silksong);
        await editor.InitializeAsync();
        editor.SearchText = "次席戍卫崇拜者";
        Assert.Equal(2, editor.VisibleEntries.Count);
        var reference = editor.VisibleEntries.Single(e => e.Path.EndsWith("LastSetFieldName", StringComparison.Ordinal));
        Assert.Equal("圣歌盟地次席戍卫崇拜者的状态", reference.LocalizedValue);
        Assert.Contains(editor.VisibleEntries, e => e.LocalizedValue == "已离开");
        editor.SearchText = "熔岩钟";
        Assert.Equal("Lava Charm", Assert.Single(editor.VisibleEntries).Value);
        Assert.Null(editor.Entries.Single(e => e.Value == "CustomMod.Tool").LocalizedValue);
        Assert.False(editor.IsDirty);
        loc.Apply(UiLanguage.English);
        editor.RefreshLocalization(loc);
        Assert.Empty(editor.VisibleEntries);
        Assert.Null(reference.LocalizedValue);
        Assert.Equal("EnclaveState_songKnightFan", reference.Value);
        loc.Apply(UiLanguage.SimplifiedChinese);
        editor.RefreshLocalization(loc);
        editor.SearchText = "猎手纹章";
        var crest = Assert.Single(editor.VisibleEntries);
        crest.Value = "Wanderer";
        Assert.Equal("漫游者纹章", crest.LocalizedValue);
        await editor.SaveCommand.ExecuteAsync(null);
        var expected = JsonNode.Parse(json)!;
        expected["playerData"]!["CurrentCrestID"] = "Wanderer";
        Assert.True(JsonNode.DeepEquals(expected, JsonNode.Parse(await SaveFileCodec.DecryptAsync(file))));
    }

    [Fact]
    public async Task Silksong_editor_lists_account_slots_and_imports_into_selected_profile()
    {
        const string json = """{"playerData":{"version":"1.0.28324","silk":3,"geo":50}}""";
        var directory = Path.Combine(root, "instances/instance/local-low/123456789");
        Directory.CreateDirectory(directory);
        await SaveFileCodec.EncryptAsync(Path.Combine(directory, "user2.dat"), json);
        var service = new NamedSnapshotService(root, "Crystalfly.ProfileEditor." + Guid.NewGuid().ToString("N"),
            new IdleProcessProbe(), Crystalfly.Core.Models.GameId.Silksong);
        var editor = new SaveEditorViewModel(service, "instance", null, "Profiles",
            gameId: Crystalfly.Core.Models.GameId.Silksong, targetVersion: "silksong-1.0.30000");
        await editor.InitializeAsync();
        Assert.Equal("123456789/user2.dat", editor.SelectedSlot);
        Assert.Equal(editor.SelectedSlot, editor.ImportSlot);
        Assert.Contains("123456789/user4.dat", editor.ImportSlots);
        Assert.Contains("default/user1.dat", editor.ImportSlots);
        Assert.DoesNotContain("user1.dat", editor.ImportSlots);
        var source = Path.Combine(root, "input.dat");
        await SaveFileCodec.EncryptAsync(source, json.Replace("50", "70", StringComparison.Ordinal));
        var preview = await editor.PreviewImportAsync(source, "default/user1.dat");
        await editor.ImportFileAsync(source, "default/user1.dat", preview);
        Assert.Equal("default/user1.dat", editor.SelectedSlot);
        Assert.Equal("70", editor.Entries.Single(item => item.Path == "playerData.geo").Value);
        Assert.Equal(json, await service.DecryptSaveAsync("instance", null, "123456789/user2.dat"));
    }

    [Fact]
    public async Task Language_search_and_boolean_controls_preserve_save_data_and_hidden_edits()
    {
        var saves = Path.Combine(root, "instances", "instance", "local-low");
        Directory.CreateDirectory(saves);
        const string original = """
            {"playerData":{"geo":1250,"hasDash":true,"health":5,"respawnScene":"Town","equippedCharms":[1,2]},"modData":{"health":15,"raw":"true","unknown":null,"custom.key":"保留"}}
            """;
        var savePath = Path.Combine(saves, "user1.dat");
        await SaveFileCodec.EncryptAsync(savePath, original);
        var loc = new LocalizationViewModel();
        var service = new NamedSnapshotService(root, $"Crystalfly.SaveLocalization.{Guid.NewGuid():N}", new IdleProcessProbe());
        var editor = new SaveEditorViewModel(service, "instance", null, "Test saves", loc);
        await editor.InitializeAsync();
        var originalEntries = editor.Entries.Select(entry => entry.ToEntry()).ToArray();
        Assert.False(editor.IsDirty);

        loc.Apply(UiLanguage.English);
        editor.RefreshLocalization(loc);
        Assert.False(editor.IsDirty);
        Assert.All(editor.Entries, entry => Assert.Equal(entry.Path, entry.DisplayName));
        Assert.Equal(originalEntries, editor.Entries.Select(entry => entry.ToEntry()).ToArray());
        loc.Apply(UiLanguage.SimplifiedChinese);
        editor.RefreshLocalization(loc);
        Assert.False(editor.IsDirty);

        editor.SearchText = " 游戏货币 ";
        var geo = Assert.Single(editor.VisibleEntries);
        Assert.Equal("playerData.geo", geo.Path);
        geo.Value = "777";
        editor.SearchText = "hasDash";
        var dash = Assert.Single(editor.VisibleEntries);
        Assert.Equal("是", dash.BooleanDisplayValue);
        dash.BooleanValue = false;
        Assert.Equal("否", dash.BooleanDisplayValue);
        Assert.Equal("false", dash.Value);
        Assert.True(editor.IsDirty);
        editor.SearchText = "does-not-exist";
        Assert.True(editor.HasNoSearchResults);
        await editor.SaveCommand.ExecuteAsync(null);

        var saved = JsonNode.Parse(await SaveFileCodec.DecryptAsync(savePath))!;
        var expected = JsonNode.Parse(original)!;
        expected["playerData"]!["geo"] = 777;
        expected["playerData"]!["hasDash"] = false;
        Assert.True(JsonNode.DeepEquals(expected, saved));
        Assert.False(editor.IsDirty);
        editor.SearchText = string.Empty;
        Assert.Equal(editor.Entries.Count, editor.VisibleEntries.Count);
        Assert.False(editor.HasNoSearchResults);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failed_slot_switch_preserves_loaded_slot_and_does_not_overwrite_other_save(bool canceled)
    {
        string saves = Path.Combine(root, "instances", "instance", "local-low");
        Directory.CreateDirectory(saves);
        await SaveFileCodec.EncryptAsync(Path.Combine(saves, "user1.dat"), "{\"health\":5}");
        byte[] secondSave = canceled ? SaveFileCodec.Encrypt("{\"health\":3}") : [1, 2, 3];
        await File.WriteAllBytesAsync(Path.Combine(saves, "user2.dat"), secondSave);
        var service = new NamedSnapshotService(root, $"Crystalfly.SaveEditor.{Guid.NewGuid():N}", new IdleProcessProbe());
        var editor = new SaveEditorViewModel(service, "instance", null, "Test saves");
        await editor.InitializeAsync();
        Assert.Single(editor.Entries).Value = "9";
        editor.SelectedSlot = "user2.dat";

        if (canceled)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                editor.SelectSlotAsync("user2.dat", new CancellationToken(canceled: true)));
        }
        else
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => editor.SelectSlotAsync("user2.dat"));
        }

        await editor.SaveCommand.ExecuteAsync(null);

        Assert.Equal(secondSave, await File.ReadAllBytesAsync(Path.Combine(saves, "user2.dat")));
        Assert.Equal("{\"health\":9}", await SaveFileCodec.DecryptAsync(Path.Combine(saves, "user1.dat")));
        Assert.Equal("user1.dat", editor.SelectedSlot);
        Assert.True(editor.IsLoaded);
        Assert.False(editor.IsDirty);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stale_edit_preserves_external_progress_and_can_export_draft_or_reload(bool snapshot)
    {
        var live = Directory.CreateDirectory(Path.Combine(root, "instances/instance/local-low")).FullName;
        var file = Path.Combine(live, "user1.dat");
        await SaveFileCodec.EncryptAsync(file, """{"playerData":{"geo":10,"progress":1}}""");
        var service = new NamedSnapshotService(root, $"Crystalfly.Conflict.{Guid.NewGuid():N}", new IdleProcessProbe());
        var copy = snapshot ? await service.CreateAsync("instance", "Before") : null;
        var target = copy is null ? file : Path.Combine(copy.SnapshotPath, "user1.dat");
        var editor = new SaveEditorViewModel(service, "instance", copy?.Id, "Slot");
        var other = new SaveEditorViewModel(service, "instance", copy?.Id, "Slot");
        await editor.InitializeAsync();
        await other.InitializeAsync();
        Exception? error = null;
        editor.OperationErrorChanged += value => error = value;
        editor.Entries.Single(e => e.Path == "playerData.geo").Value = "20";
        other.Entries.Single(e => e.Path == "playerData.progress").Value = "99";
        await other.SaveCommand.ExecuteAsync(null);
        Assert.False(other.IsDirty);
        var external = await File.ReadAllBytesAsync(target);

        await editor.SaveCommand.ExecuteAsync(null);
        Assert.IsType<SaveChangedException>(error);
        Assert.True(editor.IsDirty);
        Assert.Equal(external, await File.ReadAllBytesAsync(target));
        await editor.ExportFileAsync(target);
        Assert.IsType<InvalidOperationException>(error);
        Assert.Equal(external, await File.ReadAllBytesAsync(target));
        var draft = Path.Combine(root, "draft.dat");
        await editor.ExportFileAsync(draft);
        Assert.Null(error);
        Assert.Equal("""{"playerData":{"geo":20,"progress":1}}""", await SaveFileCodec.DecryptAsync(draft));
        Assert.True(editor.IsDirty);

        await editor.ResetCommand.ExecuteAsync(null);
        Assert.False(editor.IsDirty);
        Assert.Equal("99", editor.Entries.Single(e => e.Path == "playerData.progress").Value);
        foreach (var geo in new[] { "21", "22" })
        {
            editor.Entries.Single(e => e.Path == "playerData.geo").Value = geo;
            await editor.SaveCommand.ExecuteAsync(null);
            Assert.Null(error);
            Assert.False(editor.IsDirty);
        }
        Assert.Equal("""{"playerData":{"geo":22,"progress":99}}""", await SaveFileCodec.DecryptAsync(target));
        if (copy is not null) Assert.Equal("""{"playerData":{"geo":10,"progress":1}}""", await SaveFileCodec.DecryptAsync(file));
        File.Delete(target);
        editor.Entries.Single(e => e.Path == "playerData.geo").Value = "23";
        await editor.SaveCommand.ExecuteAsync(null);
        Assert.IsType<SaveChangedException>(error);
        Assert.True(editor.IsDirty);
        Assert.False(File.Exists(target));
    }

    [Fact]
    public async Task Replacing_entries_under_active_search_never_notifies_stale_displayed_entries()
    {
        var directory = Directory.CreateDirectory(Path.Combine(root, "instances/instance/local-low"));
        await SaveFileCodec.EncryptAsync(Path.Combine(directory.FullName, "user1.dat"), """{"playerData":{"geo":10,"health":5}}""");
        await SaveFileCodec.EncryptAsync(Path.Combine(directory.FullName, "user2.dat"), """{"playerData":{"geo":99,"health":8}}""");

        var service = new NamedSnapshotService(root, $"Crystalfly.StaleDisplayed.{Guid.NewGuid():N}", new IdleProcessProbe());
        var editor = new SaveEditorViewModel(service, "instance", null, "存档");
        await editor.InitializeAsync();

        editor.SearchText = "geo";
        Assert.Equal("10", Assert.Single(editor.DisplayedEntries).Value);

        var observedDisplayed = new List<IReadOnlyList<SaveEntryViewModel>>();
        var staleObserved = false;
        editor.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(SaveEditorViewModel.DisplayedEntries))
            {
                var currentSet = new HashSet<SaveEntryViewModel>(editor.Entries);
                if (editor.DisplayedEntries.Any(entry => !currentSet.Contains(entry)))
                {
                    staleObserved = true;
                }
                observedDisplayed.Add(editor.DisplayedEntries);
            }
        };

        await editor.SelectSlotAsync("user2.dat");

        Assert.False(staleObserved);
        Assert.NotEmpty(observedDisplayed);
        Assert.Equal("99", Assert.Single(editor.DisplayedEntries).Value);
    }

    public void Dispose()
    {
        if (Directory.Exists(root))
            Directory.Delete(root, recursive: true);
    }

    private sealed class IdleProcessProbe : IHollowKnightProcessProbe
    {
        public bool IsRunning() => false;
    }
}
