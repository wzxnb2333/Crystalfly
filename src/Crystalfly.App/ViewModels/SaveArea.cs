using System.Globalization;
using System.Text.Json;
using Crystalfly.Core.Models;

namespace Crystalfly.App.ViewModels;

internal sealed record SaveArea(string Key, string English, string Chinese, string? Sprite, string? ActThreeSprite = null)
{
    // Numeric positions are the MapZone / ExtraRestZones values serialized by the games.
    private static readonly SaveArea[] Hallownest =
    [
        new("NONE", "", "", null),
        new("TEST_AREA", "", "", null),
        new("KINGS_PASS", "King's Pass", "国王山道", "Area_Kings_Pass"),
        new("CLIFFS", "Howling Cliffs", "呼啸悬崖", "Area_Cliffs"),
        new("TOWN", "Dirtmouth", "德特茅斯", "Area_Dirtmouth"),
        new("CROSSROADS", "Forgotten Crossroads", "遗忘十字路", "Area_Forgotten Crossroads"),
        new("GREEN_PATH", "Greenpath", "苍绿之径", "Area_Green_Path"),
        new("ROYAL_GARDENS", "Queen's Gardens", "王后花园", "Area_Royal_Gardens"),
        new("FOG_CANYON", "Fog Canyon", "雾之峡谷", null),
        new("WASTES", "Fungal Wastes", "真菌荒地", "Area_Fungal_Wastes"),
        new("DEEPNEST", "Deepnest", "深邃巢穴", "Area_Deepnest"),
        new("HIVE", "The Hive", "蜂巢", "Area_Hive"),
        new("BONE_FOREST", "Holy Land", "圣地", null),
        new("PALACE_GROUNDS", "Palace Grounds", "宫殿广场", "Area_Palace_Grounds"),
        new("MINES", "Crystal Peak", "水晶山峰", "Area_Crystal_Mines"),
        new("RESTING_GROUNDS", "Resting Grounds", "安息之地", "Area_Resting_Grounds"),
        new("CITY", "City of Tears", "泪水之城", "Area_Art_City_of_Tears"),
        new("DREAM_WORLD", "Dream", "梦境", "Area_Dream_Well"),
        new("COLOSSEUM", "Colosseum of Fools", "愚人斗兽场", "Area_Colosseum"),
        new("ABYSS", "Ancient Basin", "古老盆地", "Area_Abyss"),
        new("ROYAL_QUARTER", "The Royal Quarter", "皇家街区", "Area_Royal_Quarter"),
        new("WHITE_PALACE", "White Palace", "白色宫殿", "Area_White_Palace"),
        new("SHAMAN_TEMPLE", "Ancestral Mound", "祖先山丘", "Area_Shaman_Temple"),
        new("WATERWAYS", "Royal Waterways", "皇家水道", "Area_Waterways"),
        new("QUEENS_STATION", "Queen's Station", "王后驿站", "Area_Queen_Station"),
        new("OUTSKIRTS", "Kingdom's Edge", "王国边缘", "Area_Kingdoms_Edge"),
        new("KINGS_STATION", "King's Station", "国王驿站", "Area_Kings_Station"),
        new("MAGE_TOWER", "Soul Sanctum", "灵魂圣所", null),
        new("TRAM_UPPER", "Upper Tram", "上层电车", "Area_Tram"),
        new("TRAM_LOWER", "Lower Tram", "下层电车", "Area_Tram_Lower"),
        new("FINAL_BOSS", "Black Egg", "黑卵", "Area_Black_Egg"),
        new("SOUL_SOCIETY", "Soul Sanctum", "灵魂圣所", "Area_Mage_Tower"),
        new("ACID_LAKE", "Lake of Unn", "乌恩之湖", null),
        new("NOEYES_TEMPLE", "Stone Sanctuary", "石之庇护所", null),
        new("MONOMON_ARCHIVE", "Teacher's Archives", "教师档案馆", "Area_Teacher_archive"),
        new("MANTIS_VILLAGE", "Mantis Village", "螳螂村", "Area_Art_Mantis_Village"),
        new("RUINED_TRAMWAY", "Failed Tramway", "废弃电车轨道", null),
        new("DISTANT_VILLAGE", "Distant Village", "野兽巢穴", null),
        new("ABYSS_DEEP", "The Abyss", "深渊", null),
        new("ISMAS_GROVE", "Isma's Grove", "伊思玛的树林", null),
        new("WYRMSKIN", "Cast-Off Shell", "遗弃外壳", null),
        new("LURIENS_TOWER", "Watcher's Spire", "守望者的尖塔", "Area_Lurian_Tower"),
        new("LOVE_TOWER", "Tower of Love", "爱之塔", null),
        new("GLADE", "Spirits' Glade", "灵魂沼地", null),
        new("BLUE_LAKE", "Blue Lake", "蓝湖", null),
        new("PEAK", "Hallownest's Crown", "圣巢之冠", null),
        new("JONI_GRAVE", "Joni's Repose", "乔尼的长眠处", null),
        new("OVERGROWN_MOUND", "Overgrown Mound", "长满植物的山丘", null),
        new("CRYSTAL_MOUND", "Crystallised Mound", "结晶山丘", null),
        new("BEASTS_DEN", "Beast's Den", "野兽巢穴", "Area_Garz_Den"),
        new("GODS_GLORY", "Godhome", "神居", "Area_Art_Godshome"),
        new("GODSEEKER_WASTE", "Junk Pit", "垃圾坑", "Area_Art_Junk_Pit"),
    ];

    private static readonly SaveArea[] Pharloom =
    [
        new("NONE", "", "", null),
        new("TEST_AREA", "", "", null),
        new("PATH_OF_BONE", "The Marrow", "髓骨洞窟", "Area_Art__0009_Boneforest"),
        new("GREYMOOR", "Greymoor", "灰沼", "Area_Art__0007_Greymoor"),
        new("SHELLWOOD_THICKET", "Shellwood", "壳木林", "Area_Art__0006_Shellwood"),
        new("RED_CORAL_GORGE", "Sands of Karak", "卡拉卡沙川", "Area_Art__0005_Coral-Gorge_old"),
        new("CITY_OF_SONG", "The Citadel", "圣堡", "Area_Art__0004_City-of-Song", "Area_Art__0004_City-of-Song_act_3"),
        new("THE_SLAB", "The Slab", "罪石牢狱", "Area_Art__0003_The-Slab"),
        new("GLOOM", "", "幽暗区", null),
        new("DUSTPENS", "Sinner’s Road", "罪途", "Area_Art_Dustpens"),
        new("BELLTOWN", "Bellhart", "钟心镇", "Area_Art__0014_Bellhart", "Area_Art__0014_Bellhart_broken"),
        new("HUNTERS_NEST", "Hunter’s March", "猎者小径", "Area_Art__0002_Hunters_Nest"),
        new("BONETOWN", "Bone Bottom", "骸底镇", "Area_Art__0013_Bonebottom"),
        new("MOSS_CAVE", "Moss Grotto", "苔藓洞穴", "Area_Art__0011_Mosscave"),
        new("PHARLOOM_BAY", "Pharloom Bay", "纺络湾", "Area_Art__0002_Pharloom-Bay"),
        new("DOCKS", "Deep Docks", "深坞", "Area_Art__0008_Docks"),
        new("WILDS", "Far Fields", "远野", "Area_Art__0001_Scorchlands_option_02"),
        new("WEAVER_SHRINE", "Weavenest Atla", "阿特拉织巢", "Area_Art__0005_Weaver_Shrine"),
        new("BONECHURCH", "Ruined Chapel", "颓败教堂", "Area_Art__0012_Bonechurch"),
        new("MOSSTOWN", "Mosshome", "苔栖乡", "Area_Art__0010_Mosstown"),
        new("LIBRARY", "Whispering Vaults", "低语书库", "Area_Art__0002_Library"),
        new("CLOVER", "Verdania", "翠庭", "Area_Art__0001_Clover"),
        new("UNDERSTORE", "Underworks", "圣堡工厂", "Area_Art_Understore"),
        new("COG_CORE", "Cogwork Core", "机枢核心", "Area_Art_Cog_Core", "Area_Art_Cog_Core_Act3"),
        new("PEAK", "Mount Fay", "雪灵山", "Area_Art_Peak"),
        new("DUST_MAZE", "The Mist", "迷瘴", "Area_Art_Dust_Maze"),
        new("WARD", "Whiteward", "白愈厅", "Area_Art__Ward"),
        new("HANG", "High Halls", "高庭", "Area_Art_Hang"),
        new("ARBORIUM", "Memorium", "忆廊", "Area_Art_Arborium"),
        new("CRADLE", "The Cradle", "摇篮圣所", null, "Area_Art__0001_Cradle_Destroyed"),
        new("PILGRIMS_REST", "Pilgrim’s Rest", "朝圣者憩所", "Area_Art_Pilgrims_Rest", "Area_Art_Pilgrims_Rest_act3"),
        new("HALFWAY_HOUSE", "Halfway Home", "中途酒馆", "Area_Art_Halfway"),
        new("JUDGE_STEPS", "Blasted Steps", "风蚀长阶", "Area_Art__0005_Coral-Gorge"),
        new("MEMORY", "Memory", "忆境", "Area_Art__0001_Memory"),
        new("CRAWLSPACE", "Wormways", "沙噬虫道", "Area_Art__0001_Crawl", "Area Art_Crawl_Act3"),
        new("WISP", "Wisp Thicket", "火灵竹丛", "Area_Art__0001_Wisp"),
        new("SWAMP", "Bilewater", "腐汁泽", "Area_Art__0001_Swamp"),
        new("ABYSS", "The Abyss", "深渊", "Area_Art__0001_Abyss"),
        new("AQUEDUCT", "Putrified Ducts", "腐殖渠", "Area_Art__0001_Aqueduct"),
        new("SURFACE", "", "地表", null),
        new("FRONT_GATE", "Grand Gate", "巨扉圣门", null),
        new("CORAL_CAVERNS", "", "珊瑚洞窟", null),
    ];

    private static readonly SaveArea[] ExtraRestZones =
    [
        new("None", "", "", null),
        new("PinstressHut", "", "针姬的小屋", "Area_Art__0003_Pinstress"),
        new("SeamstressHut", "", "织姬的小屋", "Area_Art__0003_Seamstress"),
        new("Bonegrave", "Bonegrave", "骸冢", "Area_Art__0003__Bonegrave"),
        new("GrandGate", "Grand Gate", "巨扉圣门", "Area_Art__GrandGate"),
        new("TubeHub", "Terminus", "终界站", "Area_Art_Tube_Hub", "Area_Art_Tube_Hub_act3"),
        new("Organ", "Exhaust Organ", "废鸣管风琴", "Area_Art__0001_Organ"),
        new("Fleatopia", "Fleatopia", "蚤托邦", "Area_Art__0001_Fleatopia"),
        new("FleaFestival", "Festival of the Flea", "跳蚤节", "Area_Art__0001_Flea_Festival"),
        new("Bellvein", "Bellvein", "钟脉", "Area_Art_Bellvein"),
        new("SlabCell", "", "罪石牢狱牢房", "Area_Art_Slab_Cell"),
        new("Enclave", "Songclave", "圣歌盟地", "Area_Art__0001_Enclave", "Area_Art__0001_Enclave_Act_3"),
        new("CitadelShrine", "First Shrine", "始源钟殿", "Area_Art__0008_Enclave_Bellshrine"),
        new("CoralTower", "Coral Tower", "珊瑚尖塔", "Area_Art__0001_Coral_Tower"),
        new("BonetownBroken", "", "被毁的骸底镇", "Area_Art__0013_Bonebottom_Broken"),
        new("CoralBellshrine", "Sands of Karak", "卡拉卡沙川", "Area_Art__0001_Coral_Caverns"),
        new("Bellhome", "Bellhome", "钟居", "Area_Art__0014_Bellhome"),
        new("Citadelstation", "Grand Bellway", "圣堡钟道", "Area_Art__0001_Citadel_station", "Area_Art__0001_Citadel_station_act_3"),
        new("MemoryRed", "Red Memory", "赤红忆境", "Area_Art__0001_RedMemory"),
        new("AboveCradle", "Border Caves", "边陲岩洞", "Area_Art__0001_Border_Caves"),
        new("SprintmasterCave", "Frontier", "远野边际", "Area_Art__0001_Sprintmaster_Cave"),
        new("BelltownHaunted", "Haunted Bellhart", "丝咒侵蚀的钟心镇", "Area_Art__0014_Bellhart_Haunted"),
        new("WhiteLake", "Pale Lake", "苍湖", null),
    ];

    public static SaveArea Resolve(GameId game, JsonElement player)
    {
        var zone = Text(player, "mapZone");
        var scene = Text(player, "respawnScene");
        var areas = game == GameId.HollowKnight ? Hallownest : Pharloom;
        var area = Find(areas, zone);
        if (game == GameId.HollowKnight && scene == "Town" && string.IsNullOrEmpty(area?.English))
            area = Hallownest[4];
        var fallback = scene.Length > 0 ? scene : area?.Key ?? zone;
        area ??= new(zone, "", "", null);
        if (area.English.Length == 0)
        {
            var chineseFallback = scene.Length > 0 ? SaveFieldCatalog.ValueName(game, "scene", scene) : ZoneName(game, zone, false);
            area = area with { English = fallback, Chinese = area.Chinese.Length > 0 ? area.Chinese : chineseFallback ?? fallback };
        }
        if (game != GameId.Silksong) return area;
        var extra = Find(ExtraRestZones, Text(player, "extraRestZone"));
        if (extra is { Key: not "None" })
            area = new(extra.Key, extra.English.Length > 0 ? extra.English : area.English,
                extra.Chinese.Length > 0 ? extra.Chinese : area.Chinese, extra.Sprite ?? area.Sprite, extra.ActThreeSprite);
        var actThree = player.TryGetProperty("blackThreadWorld", out var flag) && flag.ValueKind == JsonValueKind.True;
        return actThree && area.ActThreeSprite is not null ? area with { Sprite = area.ActThreeSprite } : area;
    }

    internal static string? ZoneName(GameId game, string value, bool extra)
    {
        var area = Find(extra ? ExtraRestZones : game == GameId.HollowKnight ? Hallownest : Pharloom, value);
        return area?.Key switch
        {
            "None" or "NONE" => "未指定区域",
            "TEST_AREA" => "测试区域",
            _ => area?.Chinese
        };
    }

    private static SaveArea? Find(SaveArea[] areas, string zone) =>
        int.TryParse(zone, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) && (uint)i < areas.Length
            ? areas[i] : Array.Find(areas, a => a.Key.Equals(zone, StringComparison.OrdinalIgnoreCase));

    internal static string Text(JsonElement data, string key) => data.TryGetProperty(key, out var v) &&
        v.ValueKind is JsonValueKind.String or JsonValueKind.Number ? v.ToString() : string.Empty;
}
