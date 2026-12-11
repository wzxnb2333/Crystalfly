namespace Crystalfly.App.ViewModels;

/// <summary>Keys checked against PlayerData metadata in Steam Silksong 1.0.30000.</summary>
internal static class SilksongSaveFieldLocalization
{
    private static readonly IReadOnlyDictionary<string, SaveFieldLocalization.Field> Fields =
        new Dictionary<string, SaveFieldLocalization.Field>(StringComparer.Ordinal)
        {
            ["LastSetFieldName"] = new("最近设置的字段名", "游戏记录的上一次字段修改。输入框保留该字段的原始名称。"),
            ["RevisionBreak"] = new("存档修订分界编号", "游戏保存的内部修订编号，与存档游戏版本分开记录。"),
            ["health"] = new("当前生命", "当前剩余的普通生命值。"),
            ["maxHealth"] = new("最大生命", "当前普通生命上限。"),
            ["maxHealthBase"] = new("基础生命上限", "基础生命值，不等同于临时加成。"),
            ["healthBlue"] = new("生质液生命", "额外的蓝色生质液生命值。"),
            ["heartPieces"] = new("面具碎片进度", "已收集的面具碎片计数。"),
            ["geo"] = new("念珠", "当前持有的念珠数量；丝之歌中的 geo 不表示本体的吉欧。"),
            ["ShellShards"] = new("甲壳碎片", "当前工具制作材料数量。"),
            ["silk"] = new("当前灵丝", "当前可用灵丝量。"),
            ["silkMax"] = new("灵丝上限", "灵丝总容量。"),
            ["silkRegenMax"] = new("灵丝再生上限", "丝之心可自动再生的灵丝上限。"),
            ["silkParts"] = new("灵丝分段记录", "灵丝容量升级的内部计数。"),
            ["silkSpoolParts"] = new("灵丝轴碎片进度", "已收集的灵丝轴碎片计数。"),
            ["IsSilkSpoolBroken"] = new("灵丝轴损坏状态", "灵丝轴当前是否处于损坏状态。"),
            ["hasDash"] = new("疾风步（冲刺）", "是否已学习疾风步（冲刺与疾跑）。"),
            ["hasWalljump"] = new("蛛攀术（蹬墙跳）", "是否已学习蛛攀术（蹬墙跳）。"),
            ["hasDoubleJump"] = new("雪灵披风（二段跳）", "是否已获得雪灵披风（二段跳）。"),
            ["hasNeedolin"] = new("织忆弦针", "是否已学习织忆弦针。"),
            ["hasBrolly"] = new("飘泊者披风（滑翔）", "是否已获得飘泊者披风（滑翔）。"),
            ["hasHarpoonDash"] = new("飞针冲刺（飞针索）", "是否已学习飞针冲刺。"),
            ["hasNeedleThrow"] = new("丝之矛", "是否已学习灵丝技能“丝之矛”。"),
            ["hasThreadSphere"] = new("灵丝风暴", "是否已学习灵丝技能“灵丝风暴”。"),
            ["hasSilkSpecial"] = new("灵丝技能解锁", "是否已解锁灵丝技能。"),
            ["silkSpecialLevel"] = new("灵丝技能等级", "灵丝技能的内部等级记录。"),
            ["hasParry"] = new("十字绣（弹反）", "是否已学习灵丝技能“十字绣”。"),
            ["hasChargeSlash"] = new("蓄力斩", "是否已学习蓄力斩。"),
            ["CurrentCrestID"] = new("当前纹章", "当前装备纹章的原始 ID；保留内部字符串。"),
            ["PreviousCrestID"] = new("上次纹章", "上次装备纹章的原始 ID。"),
            ["IsCurrentCrestTemp"] = new("临时纹章状态", "当前纹章是否由临时状态指定。"),
            ["ToolPouchUpgrades"] = new("工具袋升级", "工具袋容量的升级计数。"),
            ["ToolKitUpgrades"] = new("制作匣升级", "制作匣（工具伤害）的升级计数。"),
            ["respawnScene"] = new("重生场景", "死亡或读档后使用的内部场景名称。"),
            ["respawnMarkerName"] = new("重生位置标记", "场景内部的位置标记，需与重生场景匹配。"),
            ["mapZone"] = new("所在地图区域", "游戏内部地图区域标识。"),
            ["atBench"] = new("长椅休息状态", "是否处于长椅休息状态。"),
            ["version"] = new("存档游戏版本", "生成存档的游戏版本；修改此字段不会转换存档格式。"),
            ["profileID"] = new("存档槽位", "游戏记录的槽位编号。"),
            ["playTime"] = new("游玩时间", "游戏保存的累计游玩时间。"),
            ["permadeathMode"] = new("钢铁之魂模式状态", "钢铁之魂（永久死亡）模式的内部状态。")
        };
    public static SaveFieldLocalization.Field? Find(string path)
    {
        if (path == "sceneName") return new("当前场景", "当前保存位置的内部场景名称。");
        var key = path.StartsWith("playerData.", StringComparison.Ordinal) ? path[11..] : path;
        return Fields.GetValueOrDefault(key);
    }
}
