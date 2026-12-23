using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BazaarCore.Models;

/// <summary>
/// 卡牌与技能的 18 维流派/构筑倾向位掩码（bits 0..17）。
/// </summary>
[Flags]
public enum ECardArchetype : ulong
{
    None = 0,
    Burn = 1UL << 0,
    Poison = 1UL << 1,
    Shield = 1UL << 2,
    Sustain = 1UL << 3,
    Speed = 1UL << 4,
    Control = 1UL << 5,
    Crit = 1UL << 6,
    Damage = 1UL << 7,
    Ammo = 1UL << 8,
    Flying = 1UL << 9,
    Economy = 1UL << 10,
    Weapon = 1UL << 11,
    Tool = 1UL << 12,
    Tech = 1UL << 13,
    Companion = 1UL << 14,
    AquaticVehicle = 1UL << 15,
    PropertyRelic = 1UL << 16,
    FoodAlchemy = 1UL << 17
}

/// <summary>
/// 单个流派倾向维度的元数据描述。
/// </summary>
public sealed record ArchetypeMetadata(
    int Bit,
    ECardArchetype Flag,
    string Key,
    string NameZh,
    string DescZh);

/// <summary>
/// 18 维流派倾向目录与位掩码辅助工具。
/// </summary>
public static class CardArchetypeCatalog
{
    /// <summary>
    /// 全部有效流派位掩码（bits 0..17）。
    /// </summary>
    public const ulong AllMask = (1UL << 18) - 1UL;

    /// <summary>
    /// 全部 18 个流派倾向定义（按位序 0..17 排列）。
    /// </summary>
    public static IReadOnlyList<ArchetypeMetadata> All { get; } =
    [
        new(0, ECardArchetype.Burn, "burn", "灼烧", "以灼烧叠层与持续燃烧伤害为核心"),
        new(1, ECardArchetype.Poison, "poison", "剧毒", "以剧毒叠层与无视护盾消耗为核心"),
        new(2, ECardArchetype.Shield, "shield", "护盾", "以高额护盾防御与护盾联动输出为核心"),
        new(3, ECardArchetype.Sustain, "sustain", "续航回复", "以生命回复、再生与吸血续航为核心"),
        new(4, ECardArchetype.Speed, "speed", "极速充能", "以急速、冷却缩减与充能循环为核心"),
        new(5, ECardArchetype.Control, "control", "控制干扰", "以减速、冻结与破坏敌方节奏为核心"),
        new(6, ECardArchetype.Crit, "crit", "暴击爆发", "以暴击率叠加与高倍率暴击爆发为核心"),
        new(7, ECardArchetype.Damage, "damage", "直伤压制", "以直接伤害成长与高频输出为核心"),
        new(8, ECardArchetype.Ammo, "ammo", "弹药装填", "以弹药消耗、补充与多连发爆发为核心"),
        new(9, ECardArchetype.Flying, "flying", "空天飞行", "以飞行状态切换与空中协同增益为核心"),
        new(10, ECardArchetype.Economy, "economy", "经济运营", "以金币获取、收益成长与高价值买卖为核心"),
        new(11, ECardArchetype.Weapon, "weapon", "武器体系", "围绕武器牌联动与攻击增益展开构筑"),
        new(12, ECardArchetype.Tool, "tool", "工具工坊", "围绕工具牌触发、改造与辅助协同展开构筑"),
        new(13, ECardArchetype.Tech, "tech", "科技机械", "围绕科技与核心组件高频联动展开构筑"),
        new(14, ECardArchetype.Companion, "companion", "好友伙伴", "围绕好友单位协同与群体触发展开构筑"),
        new(15, ECardArchetype.AquaticVehicle, "aquatic_vehicle", "水生载具", "围绕水生牌与载具跨界协同展开构筑"),
        new(16, ECardArchetype.PropertyRelic, "property_relic", "地产遗物", "围绕大型地产与远古遗物成长体系展开构筑"),
        new(17, ECardArchetype.FoodAlchemy, "food_alchemy", "美食炼金", "围绕料理食材、药水与炼金转化展开构筑")
    ];

    /// <summary>
    /// 统计掩码中已置位的比特数量。
    /// </summary>
    public static int CountBits(ulong mask) => BitOperations.PopCount(mask);

    /// <summary>
    /// 将流派位掩码限制为最多保留最低的 <paramref name="maxBits"/> 个置位比特。
    /// </summary>
    public static ulong ClampMaxBits(ulong mask, int maxBits = 3)
    {
        if (maxBits <= 0 || mask == 0UL)
            return 0UL;

        if (BitOperations.PopCount(mask) <= maxBits)
            return mask;

        ulong clamped = 0UL;
        int kept = 0;
        while (mask != 0UL && kept < maxBits)
        {
            // 提取最低有效置位比特，保留最早/低位倾向
            ulong lowestBit = mask & (~mask + 1UL);
            clamped |= lowestBit;
            mask &= ~lowestBit;
            kept++;
        }

        return clamped;
    }
}

/// <summary>
/// 遭遇权重细粒度分类枚举（共 10 类）。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum EEncounterWeightCategory
{
    PedestalEnchant,
    PedestalEnchantRandom,
    PedestalUpgrade,
    EventCultAndMystery,
    EventExpeditionAgent,
    EventEconomyStats,
    EventFreeDealTransform,
    MerchantItems,
    MerchantSkillsRare,
    Monsters
}

/// <summary>
/// 遭遇权重分类元数据定义。
/// </summary>
public sealed record EncounterWeightCategoryMetadata(
    EEncounterWeightCategory Category,
    string Key,
    string GroupKey,
    string GroupZh,
    string NameZh,
    double DefaultMult = 1.0);

/// <summary>
/// 10 类遭遇权重目录及中文分组信息。
/// </summary>
public static class EncounterWeightCategoryCatalog
{
    /// <summary>
    /// 全部 10 个细粒度遭遇权重分类元数据。
    /// </summary>
    public static IReadOnlyList<EncounterWeightCategoryMetadata> All { get; } =
    [
        new(EEncounterWeightCategory.PedestalEnchant, "PedestalEnchant", "Pedestal", "祭坛强化", "指定附魔祭坛"),
        new(EEncounterWeightCategory.PedestalEnchantRandom, "PedestalEnchantRandom", "Pedestal", "祭坛强化", "随机附魔祭坛"),
        new(EEncounterWeightCategory.PedestalUpgrade, "PedestalUpgrade", "Pedestal", "祭坛强化", "升阶改造祭坛"),
        new(EEncounterWeightCategory.EventCultAndMystery, "EventCultAndMystery", "Event", "奇遇事件", "邪教与神秘事件"),
        new(EEncounterWeightCategory.EventExpeditionAgent, "EventExpeditionAgent", "Event", "奇遇事件", "探险与特工事件"),
        new(EEncounterWeightCategory.EventEconomyStats, "EventEconomyStats", "Event", "奇遇事件", "经济与属性事件"),
        new(EEncounterWeightCategory.EventFreeDealTransform, "EventFreeDealTransform", "Event", "奇遇事件", "免费交易与变形事件"),
        new(EEncounterWeightCategory.MerchantItems, "MerchantItems", "Merchant", "商店商人", "常规物品商人"),
        new(EEncounterWeightCategory.MerchantSkillsRare, "MerchantSkillsRare", "Merchant", "商店商人", "技能与稀有商人"),
        new(EEncounterWeightCategory.Monsters, "Monsters", "Monsters", "野怪战斗", "PvE 野怪遭遇")
    ];

    /// <summary>
    /// 按枚举分类检索元数据（大小写不敏感字符串键亦可通过 <see cref="ByKey"/> 查询）。
    /// </summary>
    public static IReadOnlyDictionary<EEncounterWeightCategory, EncounterWeightCategoryMetadata> ByCategory { get; } =
        All.ToDictionary(x => x.Category);

    /// <summary>
    /// 按分类键检索元数据（忽略大小写）。
    /// </summary>
    public static IReadOnlyDictionary<string, EncounterWeightCategoryMetadata> ByKey { get; } =
        All.ToDictionary(x => x.Key, StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// 三套核心预设档位枚举（含 Custom 自定义档）。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum EGameModePreset
{
    PureOfficial = 0,
    EnhancedFun = 1,
    ExtremeRoguelike = 2,
    Custom = 3
}

/// <summary>
/// 精细玩法模式枚举（标准模式 + 6 大新玩法模式，其中突变词条与每日同种子细分为两个独立模式 ID，另新增海克斯强化模式，支持独立排行榜与持久化）。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ESpecialModeId
{
    Standard = 0,
    EndlessTower = 1,
    CrossHeroMayhem = 2,
    MutatorChallenge = 3,
    DailyChallenge = 4,
    BossRush = 5,
    SandboxLab = 6,
    HextechAugments = 7,
    RandomTags = 8,
    RandomSize = 9,
    AllMini = 10,
    MultiEnchant = 11
}

/// <summary>Phase 1B 全员迷你尺寸口径：默认 StepDown（官方 Tiny 降 1 阶），可选 ForceSmall（全员强制 1 格）。</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum EAllMiniSizePolicy
{
    StepDown = 0,
    ForceSmall = 1
}

/// <summary>Phase 1A 随机物品类型 1/2/3 个标签的相对权重配置（自动归一化，全 0 安全回退默认 34:33:33）。</summary>
public sealed class RandomTagCountWeights
{
    [JsonPropertyName("weight1")]
    public int Weight1 { get; set; } = 34;

    [JsonPropertyName("weight2")]
    public int Weight2 { get; set; } = 33;

    [JsonPropertyName("weight3")]
    public int Weight3 { get; set; } = 33;

    public bool IsDefaultBalanced()
    {
        var n = NormalizedCopy();
        return n.Weight1 == 34 && n.Weight2 == 33 && n.Weight3 == 33;
    }

    public RandomTagCountWeights NormalizedCopy()
    {
        int w1 = Math.Clamp(Weight1, 0, 100);
        int w2 = Math.Clamp(Weight2, 0, 100);
        int w3 = Math.Clamp(Weight3, 0, 100);
        if (w1 + w2 + w3 <= 0)
            return new RandomTagCountWeights { Weight1 = 34, Weight2 = 33, Weight3 = 33 };
        return new RandomTagCountWeights { Weight1 = w1, Weight2 = w2, Weight3 = w3 };
    }

    public (double P1, double P2, double P3) GetNormalizedProbabilities()
    {
        var n = NormalizedCopy();
        double total = n.Weight1 + n.Weight2 + n.Weight3;
        return (n.Weight1 / total, n.Weight2 / total, n.Weight3 / total);
    }

    public static readonly IReadOnlyList<(string Id, string LabelZh, int W1, int W2, int W3)> QuickPresets = new[]
    {
        ("balanced", "均衡随机", 34, 33, 33),
        ("all1", "全 1 类型", 100, 0, 0),
        ("all2", "全 2 类型", 0, 100, 0),
        ("all3", "全 3 类型", 0, 0, 100),
        ("gradient", "经典梯度", 50, 35, 15)
    };
}

/// <summary>
/// 顶层玩法模式分组枚举（对齐客户端大厅 UI 玩法入口卡片）。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum GamePlayMode
{
    Standard = 0,
    EndlessTower = 1,
    CrossHeroMayhem = 2,
    MutatorAndDailyChallenge = 3,
    BossRush = 4,
    SandboxLab = 5,
    HextechAugments = 6
}

/// <summary>
/// Hour 6 PvP 镜像对手模式枚举。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum EGhostOpponentMode
{
    Random = 0,       // 全随机对手
    FixedLineup = 1,  // 按 SelectedGhostLineupId 出战；剧本里没配的天回落随机
}

/// <summary>
/// 预设档位元数据描述。
/// </summary>
public sealed record PresetMetadata(
    EGameModePreset PresetId,
    string Key,
    string NameZh,
    string DescZh,
    double ScoreMultiplier,
    bool AllowsStandardGhostPool);

/// <summary>
/// 三套预设档位目录与一键工厂（经典官方 / 爽玩增强 / 极限肉鸽）。
/// </summary>
public static class PresetCatalog
{
    public static IReadOnlyList<PresetMetadata> All { get; } =
    [
        new(
            EGameModePreset.PureOfficial,
            "PureOfficial",
            "经典官方",
            "1:1 对齐官方正式服数值与节奏，允许计入标准镜像池与常规榜单",
            1.0,
            AllowsStandardGhostPool: true),
        new(
            EGameModePreset.EnhancedFun,
            "EnhancedFun",
            "爽玩增强",
            "初始资源更充裕（25金/7收/6经/25声/350血），祭坛奇遇 1.4x、白银+ 权重 +15%、野怪战利品选项 +1，严格隔离至娱乐镜像池",
            0.8,
            AllowsStandardGhostPool: false),
        new(
            EGameModePreset.ExtremeRoguelike,
            "ExtremeRoguelike",
            "极限肉鸽",
            "高压高回报（12金/4收/2经/12声/220血），奇遇祭坛 1.6x、黄金+ 权重 +20%、物价 +10%、敌方数值 1.25x、掉落品阶 +1，积分倍率 2.0x",
            2.0,
            AllowsStandardGhostPool: false)
    ];

    public static IReadOnlyDictionary<EGameModePreset, PresetMetadata> ById { get; } =
        All.ToDictionary(x => x.PresetId);

    /// <summary>自定义档位元数据描述（不放入 <see cref="All"/> 以保持三套内置预设数量向后兼容）。</summary>
    public static PresetMetadata Custom { get; } = new(
        EGameModePreset.Custom,
        "Custom",
        "自定义",
        "已对基础数值、开局卡牌、遭遇倍率、禁用遭遇或词条进行手动微调，自动归入自定义档位与隔离镜像池",
        1.0,
        AllowsStandardGhostPool: false);

    /// <summary>返回三端统一的预设档位中文名称。</summary>
    public static string GetPresetNameZh(EGameModePreset preset) => preset switch
    {
        EGameModePreset.PureOfficial => "经典官方",
        EGameModePreset.EnhancedFun => "爽玩增强",
        EGameModePreset.ExtremeRoguelike => "极限肉鸽",
        EGameModePreset.Custom => "自定义",
        _ => "自定义"
    };

    /// <summary>返回三端统一的玩法模式中文名称。</summary>
    public static string GetSpecialModeNameZh(ESpecialModeId mode) => mode switch
    {
        ESpecialModeId.Standard => "标准经典",
        ESpecialModeId.EndlessTower => "无尽爬塔",
        ESpecialModeId.CrossHeroMayhem => "跨职业大乱斗",
        ESpecialModeId.MutatorChallenge => "肉鸽词条挑战",
        ESpecialModeId.DailyChallenge => "每日同种子挑战",
        ESpecialModeId.BossRush => "Boss 车轮战",
        ESpecialModeId.SandboxLab => "沙盒构筑实验室",
        ESpecialModeId.HextechAugments => "海克斯强化",
        _ => "标准经典"
    };

    /// <summary>
    /// 按预设档位与可选特殊玩法模式一键生成归一化规则集。
    /// </summary>
    public static CustomRunRuleSet Create(
        EGameModePreset preset,
        ESpecialModeId mode = ESpecialModeId.Standard)
    {
        var rules = new CustomRunRuleSet
        {
            SchemaVersion = CustomRunRuleSet.CurrentSchemaVersion,
            PresetId = preset,
            SpecialModeId = mode
        };

        switch (preset)
        {
            case EGameModePreset.EnhancedFun:
                rules.StartingGold = 25;
                rules.StartingIncome = 7;
                rules.StartingExperience = 6;
                rules.StartingPrestige = 25;
                rules.StartingHealth = 350;
                rules.MonsterLootChooseOne = true;
                rules.MonsterLootBonusChoices = 1;
                rules.ShopHighTierBonusPct = 15.0;
                rules.EncounterCategoryMultipliers["PedestalEnchant"] = 1.4;
                rules.EncounterCategoryMultipliers["PedestalEnchantRandom"] = 1.4;
                rules.EncounterCategoryMultipliers["PedestalUpgrade"] = 1.4;
                rules.EncounterCategoryMultipliers["EventCultAndMystery"] = 1.4;
                rules.EncounterCategoryMultipliers["EventExpeditionAgent"] = 1.4;
                rules.EncounterCategoryMultipliers["EventEconomyStats"] = 1.4;
                rules.EncounterCategoryMultipliers["EventFreeDealTransform"] = 1.4;
                break;

            case EGameModePreset.ExtremeRoguelike:
                rules.StartingGold = 12;
                rules.StartingIncome = 4;
                rules.StartingExperience = 2;
                rules.StartingPrestige = 12;
                rules.StartingHealth = 220;
                rules.MonsterLootChooseOne = true;
                rules.MonsterLootTierBonus = 1;
                rules.ShopHighTierBonusPct = 20.0;
                rules.ShopPriceMultiplier = 1.10;
                rules.EnemyStatMultiplier = 1.25;
                rules.EncounterCategoryMultipliers["PedestalEnchant"] = 1.6;
                rules.EncounterCategoryMultipliers["PedestalEnchantRandom"] = 1.6;
                rules.EncounterCategoryMultipliers["PedestalUpgrade"] = 1.6;
                rules.EncounterCategoryMultipliers["EventCultAndMystery"] = 1.6;
                rules.EncounterCategoryMultipliers["EventExpeditionAgent"] = 1.6;
                rules.EncounterCategoryMultipliers["EventEconomyStats"] = 1.6;
                rules.EncounterCategoryMultipliers["EventFreeDealTransform"] = 1.6;
                rules.EncounterCategoryMultipliers["Monsters"] = 1.25;
                break;

            case EGameModePreset.PureOfficial:
            default:
                break;
        }

        // 针对特定特殊模式套用默认基础资源或参数
        switch (mode)
        {
            case ESpecialModeId.EndlessTower:
                rules.EndlessMaxDay = 99;
                break;
            case ESpecialModeId.CrossHeroMayhem:
                rules.CrossHeroOwnHeroBias = 0.40;
                break;
            case ESpecialModeId.BossRush:
                rules.BossRushTotalWaves = 10;
                rules.BossRushIncludeMilestonePvp = true;
                break;
            case ESpecialModeId.SandboxLab:
                rules.StartingGold = 999;
                rules.StartingIncome = 100;
                rules.StartingHealth = 1000;
                rules.StartingPrestige = 99;
                rules.SandboxFreeInfiniteReroll = true;
                break;
        }

        return rules.CloneNormalized();
    }

    public static GamePlayMode ToGamePlayMode(ESpecialModeId mode) => mode switch
    {
        ESpecialModeId.EndlessTower => GamePlayMode.EndlessTower,
        ESpecialModeId.CrossHeroMayhem => GamePlayMode.CrossHeroMayhem,
        ESpecialModeId.MutatorChallenge or ESpecialModeId.DailyChallenge => GamePlayMode.MutatorAndDailyChallenge,
        ESpecialModeId.BossRush => GamePlayMode.BossRush,
        ESpecialModeId.SandboxLab => GamePlayMode.SandboxLab,
        ESpecialModeId.HextechAugments => GamePlayMode.HextechAugments,
        _ => GamePlayMode.Standard
    };

    public static ESpecialModeId FromGamePlayMode(GamePlayMode mode, bool isDailyChallenge = false) => mode switch
    {
        GamePlayMode.EndlessTower => ESpecialModeId.EndlessTower,
        GamePlayMode.CrossHeroMayhem => ESpecialModeId.CrossHeroMayhem,
        GamePlayMode.MutatorAndDailyChallenge => isDailyChallenge ? ESpecialModeId.DailyChallenge : ESpecialModeId.MutatorChallenge,
        GamePlayMode.BossRush => ESpecialModeId.BossRush,
        GamePlayMode.SandboxLab => ESpecialModeId.SandboxLab,
        GamePlayMode.HextechAugments => ESpecialModeId.HextechAugments,
        _ => ESpecialModeId.Standard
    };
}

/// <summary>
/// 单个肉鸽突变词条元数据定义（含中文名、量化描述、冲突组、积分倍率、生效钩子与数值参数）。
/// </summary>
public sealed record MutatorMetadata(
    string Id,
    string NameZh,
    string DescZh,
    string? ConflictGroup,
    double ScoreMultiplierDelta,
    bool IsPositive,
    string TargetHook = "CombatSimulator",
    IReadOnlyDictionary<string, double>? Parameters = null,
    string? SourceModId = null,
    string? NameEn = null,
    string? Category = null,
    double DifficultyDelta = 0.0,
    bool EnabledByDefault = false,
    IReadOnlyDictionary<string, object?>? Rules = null);

/// <summary>
/// 单个被过滤或清空的肉鸽突变词条原因明细（用于前后端统一提示）。
/// </summary>
public sealed record FilteredMutatorReason(
    string Id,
    string NameZh,
    string ReasonCode,
    string ReasonZh);

/// <summary>
/// 肉鸽突变词条清洗与冲突消解完整报告（包含保留 ID 与每条被过滤词条的明确中文原因）。
/// </summary>
public sealed record MutatorNormalizationResult(
    List<string> KeptIds,
    List<FilteredMutatorReason> Filtered);

/// <summary>
/// P0-22：自定义突变词条的局外与商店规则聚合结果（供 RunEngine / ShopEngine 通用数据驱动消费，零硬编码单词条 ID）。
/// </summary>
public sealed class CustomMutatorRuleSummary
{
    public int StartingGoldDelta { get; init; }
    public int StartingIncomeDelta { get; init; }
    public bool FreeFirstShopReroll { get; init; }
    public double MonsterHealthMultiplier { get; init; } = 1.0;
    public double BoostModCardWeight { get; init; } = 1.0;
    public double ShopPriceMultiplier { get; init; } = 1.0;
    public int ExtraShopSlots { get; init; }
    public IReadOnlyDictionary<string, object?> RawMergedRules { get; init; } = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

    public static CustomMutatorRuleSummary Empty { get; } = new();
}

/// <summary>
/// 全局 15 条肉鸽突变词条权威目录与冲突消解工具。
/// </summary>
public static class MutatorCatalog
{
    /// <summary>单局允许同时勾选的肉鸽突变词条统一上限（解除旧版 4 条硬截断，覆盖全部非互斥内置词条并预留 Mod 词条空间）。</summary>
    public const int MaxSelectedMutators = 16;

    public const string TurboFrenzy = "turbo_frenzy";
    public const string AllEnchanted = "all_enchanted";
    public const string DoubleEconomy = "double_economy";
    public const string GlassCannon = "glass_cannon";
    public const string GoldenStart = "golden_start";
    public const string ShopHalfOff = "shop_half_off";
    public const string DoubleTrigger = "double_trigger";
    public const string BloodMarket = "blood_market";
    public const string TitanVitality = "titan_vitality";
    public const string CritOverload = "crit_overload";
    public const string FrozenWasteland = "frozen_wasteland";
    public const string EventCarnival = "event_carnival";
    public const string IronmanNoFates = "ironman_no_fates";
    public const string CrossHeroChaos = "cross_hero_chaos";
    public const string VersionChaos = "version_chaos";

    /// <summary>全部 15 条肉鸽突变词条定义。</summary>
    public static IReadOnlyList<MutatorMetadata> All { get; } =
    [
        new(TurboFrenzy, "极速狂潮", "全员物品冷却 -35%（下限 500ms），沙暴提前 5 秒启动", "pace", +0.25, IsPositive: false,
            TargetHook: "CombatSimulator",
            Parameters: new Dictionary<string, double> { ["cooldownReductionPct"] = 0.35, ["minCooldownMs"] = 500, ["sandstormOffsetMs"] = -5000 }),
        new(AllEnchanted, "万物附魔", "商店、战利品、奇遇生成的所有物品 100% 附带随机附魔，且单件物品附魔槽上限 +1（迷你不占槽）", null, +0.15, IsPositive: true,
            TargetHook: "ShopEngine/SpawnQuery",
            Parameters: new Dictionary<string, double> { ["enchantChance"] = 1.0 }),
        new(DoubleEconomy, "双倍经济", "初始金币、每日收入、战斗与卖卡金币全部 ×2，物价不变", "econ", -0.10, IsPositive: true,
            TargetHook: "RunEngine/ShopEngine",
            Parameters: new Dictionary<string, double> { ["economyMultiplier"] = 2.0 }),
        new(GlassCannon, "玻璃大炮", "双方生命上限 -40%，所有伤害、灼烧与剧毒施加量 +80%", "vitality", +0.35, IsPositive: false,
            TargetHook: "CombatSimulator",
            Parameters: new Dictionary<string, double> { ["healthMultiplier"] = 0.60, ["damageAndDotMultiplier"] = 1.80 }),
        new(GoldenStart, "全金开局", "Day 1 解锁 8 格手牌，自动发放 2 件随机 Gold 物品与 1 个 Gold 技能", "start", -0.15, IsPositive: true,
            TargetHook: "RunEngine.StartRun",
            Parameters: new Dictionary<string, double> { ["unlockedSlots"] = 8, ["goldItemCount"] = 2, ["goldSkillCount"] = 1 }),
        new(ShopHalfOff, "商店全折", "商人买价统一 5 折（最低 1 金），刷新费用 -50%", "econ", -0.10, IsPositive: true,
            TargetHook: "ShopEngine",
            Parameters: new Dictionary<string, double> { ["buyPriceMultiplier"] = 0.50, ["rerollCostMultiplier"] = 0.50 }),
        new(DoubleTrigger, "双倍触发", "全员所有主动物品默认 Multicast +1（单卡额外加成封顶 +2）", null, +0.30, IsPositive: true,
            TargetHook: "CombatSimulator",
            Parameters: new Dictionary<string, double> { ["bonusMulticast"] = 1, ["maxBonusMulticast"] = 2 }),
        new(BloodMarket, "血色黑市", "商店刷新 0 金币，但每次刷新消耗 5% 当前生命上限（下限 50 HP）", "econ", +0.25, IsPositive: false,
            TargetHook: "RunEngine.OnReroll",
            Parameters: new Dictionary<string, double> { ["rerollGoldCost"] = 0, ["rerollHpCostPct"] = 0.05, ["minHpCost"] = 50 }),
        new(TitanVitality, "泰坦巨躯", "双方生命上限 ×2.5，护盾与再生效能 +50%，沙暴延后 10 秒", "vitality", +0.20, IsPositive: true,
            TargetHook: "CombatSimulator",
            Parameters: new Dictionary<string, double> { ["healthMultiplier"] = 2.50, ["shieldAndRegenMultiplier"] = 1.50, ["sandstormOffsetMs"] = 10000 }),
        new(CritOverload, "暴击过载", "全员基础暴击率 +50%，暴击倍率由 200% 提升至 275%", null, +0.25, IsPositive: true,
            TargetHook: "CombatSimulator",
            Parameters: new Dictionary<string, double> { ["bonusCritChance"] = 50, ["critPercentMultiplier"] = 275 }),
        new(FrozenWasteland, "冰霜荒原", "战斗每 4 秒随机冻结双方各 1 件未冻结物品 1.0 秒", null, +0.30, IsPositive: false,
            TargetHook: "CombatSimulator",
            Parameters: new Dictionary<string, double> { ["freezeIntervalMs"] = 4000, ["freezeDurationMs"] = 1000 }),
        new(EventCarnival, "奇遇狂欢", "白昼奇遇事件与附魔/升阶祭坛出现权重 ×2.5", null, +0.15, IsPositive: true,
            TargetHook: "ShopEngine",
            Parameters: new Dictionary<string, double> { ["eventAndPedestalMultiplier"] = 2.5 }),
        new(IronmanNoFates, "铁人无悔", "禁用 Fates 濒死复活、初始声望降为 10", null, +0.60, IsPositive: false,
            TargetHook: "RunEngine",
            Parameters: new Dictionary<string, double> { ["disableFates"] = 1, ["startingPrestige"] = 10 }),
        new(CrossHeroChaos, "跨界异变", "每家常规商店额外混入 1~2 件跨英雄高阶物品", null, +0.20, IsPositive: true,
            TargetHook: "ShopEngine",
            Parameters: new Dictionary<string, double> { ["minExtraCrossHeroItems"] = 1, ["maxExtraCrossHeroItems"] = 2 }),
        new(VersionChaos, "版本乱战", "每日全盘拥有历史版本的卡牌随机切换历史版本，开局赠送「版本定格锚」保护最右侧物品免疫切换，20%概率触发黄金怀旧日", null, +0.25, IsPositive: true,
            TargetHook: "RunEngine/ShopEngine",
            Parameters: new Dictionary<string, double> { ["goldenNostalgiaChance"] = 0.20, ["grantFreezeAnchor"] = 1 })
    ];

    /// <summary>按词条 ID 索引（大小写不敏感，仅含内置 15 条）。</summary>
    public static IReadOnlyDictionary<string, MutatorMetadata> ById { get; } =
        All.ToDictionary(x => x.Id, StringComparer.OrdinalIgnoreCase);

    /// <summary>P0-22：进程全局运行时扩展 Mod 突变词条注册表（隔离单局请优先通过 extraMutators 传参，避免污染全局）。</summary>
    private static readonly ConcurrentDictionary<string, MutatorMetadata> _runtimeModMutators =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>注册全局运行时 Mod 自定义突变词条（仅允许由全局宿主热重载/初始化调用，跳过与内置 ID 冲突的条目）。</summary>
    public static void RegisterModMutators(IEnumerable<MutatorMetadata>? mutators)
    {
        if (mutators == null) return;
        foreach (var m in mutators)
        {
            if (m == null || string.IsNullOrWhiteSpace(m.Id)) continue;
            string id = m.Id.Trim();
            if (ById.ContainsKey(id)) continue;
            _runtimeModMutators[id] = m;
        }
    }

    /// <summary>清空全局运行时扩展 Mod 突变词条（热重载前调用）。</summary>
    public static void ClearModMutators() => _runtimeModMutators.Clear();

    /// <summary>按 ID 解析词条元数据：优先级 extraMutators（隔离单局）> 内置目录 > 全局运行时扩展表。</summary>
    public static MutatorMetadata? TryGet(string? id, IReadOnlyDictionary<string, MutatorMetadata>? extraMutators = null)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        string trimmed = id.Trim();
        if (extraMutators != null && extraMutators.TryGetValue(trimmed, out var ext))
            return ext;
        if (ById.TryGetValue(trimmed, out var builtIn))
            return builtIn;
        if (extraMutators == null && _runtimeModMutators.TryGetValue(trimmed, out var rt))
            return rt;
        return null;
    }

    /// <summary>返回完整可用突变词条列表（内置 + 单局 extraMutators 或全局扩展表）。</summary>
    public static IReadOnlyList<MutatorMetadata> GetAll(IReadOnlyDictionary<string, MutatorMetadata>? extraMutators = null)
    {
        var list = new List<MutatorMetadata>(All.Count + (extraMutators?.Count ?? _runtimeModMutators.Count));
        list.AddRange(All);
        IEnumerable<MutatorMetadata> extras = extraMutators != null ? extraMutators.Values : _runtimeModMutators.Values;
        var seen = new HashSet<string>(ById.Keys, StringComparer.OrdinalIgnoreCase);
        foreach (var m in extras)
        {
            if (m != null && !string.IsNullOrWhiteSpace(m.Id) && seen.Add(m.Id.Trim()))
                list.Add(m);
        }
        return list;
    }

    /// <summary>
    /// 清洗、去重、过滤非法词条并按互斥组（ConflictGroup）消解冲突，最多保留 <paramref name="maxCount"/> 条（默认 <see cref="MaxSelectedMutators"/>）。
    /// </summary>
    public static List<string> NormalizeAndResolveConflicts(IEnumerable<string>? ids, int maxCount = MaxSelectedMutators)
        => NormalizeAndResolveConflicts(ids, maxCount, extraMutators: null);

    /// <summary>
    /// 支持传入单局隔离 <paramref name="extraMutators"/> 的词条清洗与冲突消解重载。
    /// </summary>
    public static List<string> NormalizeAndResolveConflicts(
        IEnumerable<string>? ids,
        int maxCount,
        IReadOnlyDictionary<string, MutatorMetadata>? extraMutators)
        => NormalizeAndResolveConflicts(ids, maxCount, extraMutators, preserveUnregistered: false);

    /// <summary>
    /// 支持单局隔离 <paramref name="extraMutators"/> 与无上下文保活模式（<paramref name="preserveUnregistered"/>）的词条清洗重载：
    /// 已知词条仍严格按互斥组消解冲突；当 <paramref name="preserveUnregistered"/> 为 true 时，保留当前无上下文暂未注册的隔离 Mod 词条 ID 避免在序列化/分区时静默丢弃。
    /// </summary>
    public static List<string> NormalizeAndResolveConflicts(
        IEnumerable<string>? ids,
        int maxCount,
        IReadOnlyDictionary<string, MutatorMetadata>? extraMutators,
        bool preserveUnregistered)
    {
        return NormalizeAndResolveConflictsWithReport(ids, maxCount, extraMutators, preserveUnregistered).KeptIds;
    }

    /// <summary>
    /// 清洗、去重、过滤非法词条并按互斥组消解冲突，同时返回每条被过滤词条的明确中文原因（不静默丢弃）。
    /// </summary>
    public static MutatorNormalizationResult NormalizeAndResolveConflictsWithReport(
        IEnumerable<string>? ids,
        int maxCount = MaxSelectedMutators,
        IReadOnlyDictionary<string, MutatorMetadata>? extraMutators = null,
        bool preserveUnregistered = false)
    {
        var kept = new List<string>();
        var filtered = new List<FilteredMutatorReason>();
        if (ids == null || maxCount <= 0)
            return new MutatorNormalizationResult(kept, filtered);

        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var usedGroups = new Dictionary<string, MutatorMetadata>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in ids)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            var trimmed = raw.Trim();
            var meta = TryGet(trimmed, extraMutators);
            if (meta == null)
            {
                if (!seenIds.Add(trimmed))
                    continue;
                if (!preserveUnregistered)
                {
                    filtered.Add(new FilteredMutatorReason(
                        trimmed,
                        trimmed,
                        "UNKNOWN_OR_UNAVAILABLE",
                        $"词条「{trimmed}」不存在或所属 Mod 未启用，已自动忽略"));
                    continue;
                }
                if (kept.Count >= maxCount)
                {
                    filtered.Add(new FilteredMutatorReason(
                        trimmed,
                        trimmed,
                        "MAX_LIMIT_EXCEEDED",
                        $"词条「{trimmed}」超出最多 {maxCount} 条上限，已自动忽略"));
                    continue;
                }
                kept.Add(trimmed);
                continue;
            }

            if (!seenIds.Add(meta.Id))
                continue;

            if (!string.IsNullOrEmpty(meta.ConflictGroup) &&
                usedGroups.TryGetValue(meta.ConflictGroup, out var existingMeta))
            {
                filtered.Add(new FilteredMutatorReason(
                    meta.Id,
                    meta.NameZh,
                    "CONFLICT_GROUP",
                    $"词条「{meta.NameZh}」与已选词条「{existingMeta.NameZh}」同属互斥组（{meta.ConflictGroup}），已自动忽略"));
                continue;
            }

            if (kept.Count >= maxCount)
            {
                filtered.Add(new FilteredMutatorReason(
                    meta.Id,
                    meta.NameZh,
                    "MAX_LIMIT_EXCEEDED",
                    $"词条「{meta.NameZh}」超出最多 {maxCount} 条上限，已自动忽略"));
                continue;
            }

            if (!string.IsNullOrEmpty(meta.ConflictGroup))
                usedGroups[meta.ConflictGroup] = meta;
            kept.Add(meta.Id);
        }

        return new MutatorNormalizationResult(kept, filtered);
    }

    /// <summary>
    /// 计算给定预设档位与激活突变词条列表叠加后的最终积分结算倍率（最低钳底 0.25x）。
    /// </summary>
    public static double CalculateTotalScoreMultiplier(EGameModePreset preset, IEnumerable<string>? mutatorIds)
        => CalculateTotalScoreMultiplier(preset, mutatorIds, extraMutators: null);

    /// <summary>
    /// 支持单局隔离 <paramref name="extraMutators"/> 的最终积分倍率计算重载。
    /// </summary>
    public static double CalculateTotalScoreMultiplier(
        EGameModePreset preset,
        IEnumerable<string>? mutatorIds,
        IReadOnlyDictionary<string, MutatorMetadata>? extraMutators)
    {
        double baseMult = PresetCatalog.ById.TryGetValue(preset, out var p) ? p.ScoreMultiplier : 1.0;
        if (mutatorIds != null)
        {
            foreach (var id in NormalizeAndResolveConflicts(mutatorIds, maxCount: MaxSelectedMutators, extraMutators))
            {
                var m = TryGet(id, extraMutators);
                if (m != null)
                    baseMult += m.ScoreMultiplierDelta;
            }
        }
        return Math.Max(0.25, Math.Round(baseMult, 2));
    }

    /// <summary>
    /// P0-22：从激活的自定义突变词条 Rules/Parameters 通用聚合局外开局与商店规则参数。
    /// </summary>
    public static CustomMutatorRuleSummary ResolveRuleSummary(
        IEnumerable<string>? activeMutatorIds,
        IReadOnlyDictionary<string, MutatorMetadata>? extraMutators = null)
    {
        if (activeMutatorIds == null) return CustomMutatorRuleSummary.Empty;

        int goldDelta = 0;
        int incomeDelta = 0;
        bool freeFirstReroll = false;
        double monsterHpMult = 1.0;
        double boostModCardWeight = 1.0;
        double shopPriceMult = 1.0;
        int extraShopSlots = 0;
        var merged = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

        foreach (var id in NormalizeAndResolveConflicts(activeMutatorIds, maxCount: MaxSelectedMutators, extraMutators))
        {
            var m = TryGet(id, extraMutators);
            if (m == null) continue;
            // 仅汇聚自定义/扩展规则词条（内置词条仍由既有开关逻辑处理，避免重复叠加）
            if (m.Rules == null && string.IsNullOrWhiteSpace(m.SourceModId)) continue;

            if (m.Rules != null)
            {
                foreach (var (k, v) in m.Rules)
                    merged[k] = v;
            }
            if (m.Parameters != null)
            {
                foreach (var (k, v) in m.Parameters)
                    merged.TryAdd(k, v);
            }

            if (TryReadRuleDouble(m, "startingGoldDelta", out double gd))
                goldDelta += (int)Math.Round(Math.Clamp(gd, -200, 500));
            if (TryReadRuleDouble(m, "startingIncomeDelta", out double inc))
                incomeDelta += (int)Math.Round(Math.Clamp(inc, -50, 100));
            if (TryReadRuleBool(m, "freeFirstShopReroll", out bool fr) && fr)
                freeFirstReroll = true;
            if (TryReadRuleDouble(m, "monsterHealthMultiplier", out double mhm) && mhm > 0)
                monsterHpMult *= Math.Clamp(mhm, 0.25, 5.0);
            if (TryReadRuleDouble(m, "boostModCardWeight", out double bmw) && bmw > 0)
                boostModCardWeight *= Math.Clamp(bmw, 0.1, 10.0);
            if (TryReadRuleDouble(m, "shopPriceMultiplier", out double spm) && spm > 0)
                shopPriceMult *= Math.Clamp(spm, 0.2, 5.0);
            if (TryReadRuleDouble(m, "extraShopSlots", out double ess))
                extraShopSlots += (int)Math.Round(Math.Clamp(ess, -2, 4));
        }

        return new CustomMutatorRuleSummary
        {
            StartingGoldDelta = Math.Clamp(goldDelta, -200, 500),
            StartingIncomeDelta = Math.Clamp(incomeDelta, -50, 100),
            FreeFirstShopReroll = freeFirstReroll,
            MonsterHealthMultiplier = Math.Clamp(monsterHpMult, 0.25, 5.0),
            BoostModCardWeight = Math.Clamp(boostModCardWeight, 0.1, 10.0),
            ShopPriceMultiplier = Math.Clamp(shopPriceMult, 0.2, 5.0),
            ExtraShopSlots = Math.Clamp(extraShopSlots, -2, 4),
            RawMergedRules = merged
        };
    }

    public static bool TryReadRuleDouble(MutatorMetadata meta, string key, out double value)
    {
        value = 0;
        if (meta.Rules != null && meta.Rules.TryGetValue(key, out var raw) && TryConvertToDouble(raw, out value))
            return true;
        if (meta.Parameters != null && meta.Parameters.TryGetValue(key, out double pVal) && double.IsFinite(pVal))
        {
            value = pVal;
            return true;
        }
        return false;
    }

    public static bool TryReadRuleBool(MutatorMetadata meta, string key, out bool value)
    {
        value = false;
        if (meta.Rules != null && meta.Rules.TryGetValue(key, out var raw))
        {
            switch (raw)
            {
                case bool b:
                    value = b;
                    return true;
                case JsonElement el when el.ValueKind == JsonValueKind.True:
                    value = true;
                    return true;
                case JsonElement el when el.ValueKind == JsonValueKind.False:
                    value = false;
                    return true;
                case JsonElement el when el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out double d):
                    value = Math.Abs(d) > 1e-9;
                    return true;
                case string s when bool.TryParse(s, out bool parsed):
                    value = parsed;
                    return true;
            }
        }
        if (meta.Parameters != null && meta.Parameters.TryGetValue(key, out double pVal) && double.IsFinite(pVal))
        {
            value = Math.Abs(pVal) > 1e-9;
            return true;
        }
        return false;
    }

    private static bool TryConvertToDouble(object? raw, out double result)
    {
        result = 0;
        switch (raw)
        {
            case null:
                return false;
            case double d when double.IsFinite(d):
                result = d;
                return true;
            case float f when float.IsFinite(f):
                result = f;
                return true;
            case int i:
                result = i;
                return true;
            case long l:
                result = l;
                return true;
            case decimal dec:
                result = (double)dec;
                return true;
            case JsonElement el when el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out double jd) && double.IsFinite(jd):
                result = jd;
                return true;
            case string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double sd) && double.IsFinite(sd):
                result = sd;
                return true;
            default:
                return false;
        }
    }
}

/// <summary>
/// 开局预设卡牌（物品或技能）规格。
/// </summary>
public sealed class PresetCardSpec
{
    public PresetCardSpec()
    {
    }

    [JsonPropertyName("templateId")]
    public string TemplateId { get; set; } = string.Empty;

    [JsonPropertyName("tier")]
    public string Tier { get; set; } = "Bronze";

    [JsonPropertyName("enchantment")]
    public string? Enchantment { get; set; }
}

/// <summary>
/// 自定义对局、预设档位、5 大新玩法模式与流派倾向规则配置（100% 向后兼容旧 JSON）。
/// </summary>
public sealed class CustomRunRuleSet
{
    /// <summary>当前规则配置 Schema 版本（v2 起标准/极限预设默认初始经验由 3 调整为 2）。</summary>
    public const int CurrentSchemaVersion = 2;

    /// <summary>规则配置 Schema 版本：未含该字段的历史 JSON 反序列化为 0，便于服务端平滑迁移。</summary>
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; } = 0;

    [JsonPropertyName("selectedArchetypeMask")]
    public ulong SelectedArchetypeMask { get; set; } = 0;

    [JsonPropertyName("archetypeWeightMultiplier")]
    public double ArchetypeWeightMultiplier { get; set; } = 2.0;

    [JsonPropertyName("archetypeMultiMatchCap")]
    public double ArchetypeMultiMatchCap { get; set; } = 3.0;

    [JsonPropertyName("allowTendencySelection")]
    public bool AllowTendencySelection { get; set; } = true;

    [JsonPropertyName("promptTendencyBeforeRun")]
    public bool PromptTendencyBeforeRun { get; set; } = true;

    [JsonPropertyName("startingGold")]
    public int StartingGold { get; set; } = 15;

    [JsonPropertyName("startingIncome")]
    public int StartingIncome { get; set; } = 5;

    [JsonPropertyName("startingExperience")]
    public int StartingExperience { get; set; } = 2;

    [JsonPropertyName("startingPrestige")]
    public int StartingPrestige { get; set; } = 20;

    [JsonPropertyName("startingHealth")]
    public int StartingHealth { get; set; } = 300;

    [JsonPropertyName("startingItems")]
    public List<PresetCardSpec> StartingItems { get; set; } = new();

    [JsonPropertyName("startingSkills")]
    public List<PresetCardSpec> StartingSkills { get; set; } = new();

    /// <summary>万物附魔单件物品基础附魔槽合法区间与默认值（1..5，默认 2 保持向后兼容）。</summary>
    public const int MinAllEnchantedMaxSlots = 1;
    public const int DefaultAllEnchantedMaxSlots = 2;
    public const int MaxAllEnchantedMaxSlots = 5;

    [JsonPropertyName("monsterLootChooseOne")]
    public bool MonsterLootChooseOne { get; set; } = true;

    /// <summary>夺舍镜像开关：开启后击败 PvP 镜像对手可进入战利品货架挑选对方盘面物品或技能（可与野怪战利品全池自选多选叠加）。</summary>
    [JsonPropertyName("mirrorLootEnabled")]
    public bool MirrorLootEnabled { get; set; } = false;

    /// <summary>启用「万物附魔」词条时的单件物品基础附魔槽上限（合法范围 1..5，默认 2 保持完全向后兼容）。</summary>
    [JsonPropertyName("allEnchantedMaxSlots")]
    public int AllEnchantedMaxSlots { get; set; } = DefaultAllEnchantedMaxSlots;

    [JsonPropertyName("encounterCategoryMultipliers")]
    public Dictionary<string, double> EncounterCategoryMultipliers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonPropertyName("bannedEncounterIds")]
    public List<string> BannedEncounterIds { get; set; } = new();

    [JsonPropertyName("playerCap")]
    public int PlayerCap { get; set; } = 8;

    [JsonPropertyName("botNonLethalPrestigeLock")]
    public bool BotNonLethalPrestigeLock { get; set; } = true;

    [JsonPropertyName("humanMatchEvery4Rounds")]
    public bool HumanMatchEvery4Rounds { get; set; } = true;

    [JsonPropertyName("lastHumanStandingMode")]
    public bool LastHumanStandingMode { get; set; } = true;

    // ===== Wave 2 新增：3 套预设档位 + 5 大新玩法模式 + 14 条突变词条扩展字段（全部带默认值，旧 JSON 100% 兼容） =====

    [JsonPropertyName("presetId")]
    public EGameModePreset PresetId { get; set; } = EGameModePreset.PureOfficial;

    [JsonPropertyName("specialModeId")]
    public ESpecialModeId SpecialModeId { get; set; } = ESpecialModeId.Standard;

    /// <summary>P0-22：可选 Mod 自定义游戏模式 ID（命中 ModRuntimeContext.ModeHooks / DeclarativeGameModeHook）。</summary>
    [JsonPropertyName("customModeId")]
    public string? CustomModeId { get; set; }

    [JsonPropertyName("mutatorIds")]
    public List<string> MutatorIds { get; set; } = new();

    [JsonPropertyName("dailyChallengeDate")]
    public string? DailyChallengeDate { get; set; }

    [JsonPropertyName("fixedRunSeed")]
    public int? FixedRunSeed { get; set; }

    [JsonPropertyName("endlessMaxDay")]
    public int EndlessMaxDay { get; set; } = 99;

    [JsonPropertyName("crossHeroOwnHeroBias")]
    public double CrossHeroOwnHeroBias { get; set; } = 0.40;

    [JsonPropertyName("bossRushTotalWaves")]
    public int BossRushTotalWaves { get; set; } = 10;

    [JsonPropertyName("bossRushIncludeMilestonePvp")]
    public bool BossRushIncludeMilestonePvp { get; set; } = true;

    [JsonPropertyName("sandboxFreeInfiniteReroll")]
    public bool SandboxFreeInfiniteReroll { get; set; } = true;

    [JsonPropertyName("sandboxZeroShopPrice")]
    public bool SandboxZeroShopPrice { get; set; } = false;

    [JsonPropertyName("shopHighTierBonusPct")]
    public double ShopHighTierBonusPct { get; set; } = 0.0;

    [JsonPropertyName("shopPriceMultiplier")]
    public double ShopPriceMultiplier { get; set; } = 1.0;

    [JsonPropertyName("monsterLootBonusChoices")]
    public int MonsterLootBonusChoices { get; set; } = 0;

    [JsonPropertyName("monsterLootTierBonus")]
    public int MonsterLootTierBonus { get; set; } = 0;

    [JsonPropertyName("enemyStatMultiplier")]
    public double EnemyStatMultiplier { get; set; } = 1.0;

    [JsonPropertyName("disableFatesRevive")]
    public bool DisableFatesRevive { get; set; } = false;

    /// <summary>本局或锦标赛房间额外选用的服务器/社区 Mod ID 列表（仅在本局/本房生效，不污染他人标准对局与标准幽灵池）。</summary>
    [JsonPropertyName("selectedModIds")]
    public List<string> SelectedModIds { get; set; } = new();

    /// <summary>自定义种子文本（支持 8 位 S 种子码、整数或任意文本；不参与平衡性限制判定）。</summary>
    [JsonPropertyName("customSeedText")]
    public string? CustomSeedText { get; set; }

    /// <summary>PvP 镜像对手模式（全随机或固定剧本；不参与平衡性限制判定）。</summary>
    [JsonPropertyName("ghostOpponentMode")]
    public EGhostOpponentMode GhostOpponentMode { get; set; } = EGhostOpponentMode.Random;

    /// <summary>当前选用的每日对手剧本 ID（不参与平衡性限制判定）。</summary>
    [JsonPropertyName("selectedGhostLineupId")]
    public string? SelectedGhostLineupId { get; set; }

    /// <summary>随机英雄开局时排除的英雄名单（纯大厅偏好，不参与平衡性限制判定，跨 PC/安卓同账号共享）。</summary>
    [JsonPropertyName("excludedRandomHeroes")]
    public List<string> ExcludedRandomHeroes { get; set; } = new();

    /// <summary>开局串联执行的官方活动 ID 列表（支持自由多选与跨模式杂交，Day 1 以 0 小时消耗按序执行，最多 8 项；每日挑战强制忽略）。</summary>
    [JsonPropertyName("startingOfficialEventIds")]
    public List<string> StartingOfficialEventIds { get; set; } = new();

    /// <summary>是否允许同一对局多次进入「搭档传送门」并叠加多名跨英雄搭档（默认 false 沿用原版单搭档自锁）。</summary>
    [JsonPropertyName("allowMultiplePartnerPortals")]
    public bool AllowMultiplePartnerPortals { get; set; } = false;

    /// <summary>
    /// 第 2 层无尽延展独立开关（Phase 0 三层模式架构）：
    /// 开启后在第 10 胜（或 Boss 车轮战第 10 波）不强制终局，无缝切入无尽 99 层爬塔曲线，
    /// 排行榜与镜像池按 (Mode, IsEndless) 严格分区；仅对 <see cref="ModeDescriptor.AllowsEndless"/> 为 true 的主模式生效。
    /// </summary>
    [JsonPropertyName("isEndless")]
    public bool IsEndless { get; set; } = false;

    /// <summary>Phase 1B 全员迷你尺寸口径（默认 StepDown 降 1 阶；可选 ForceSmall 全员 1 格，独立分区 all_mini_1slot）。</summary>
    [JsonPropertyName("allMiniSizePolicy")]
    public EAllMiniSizePolicy AllMiniSizePolicy { get; set; } = EAllMiniSizePolicy.StepDown;

    /// <summary>Phase 1A 随机物品类型 1/2/3 个标签权重（默认 34:33:33 均衡随机；改动后按自定义预设跳过写池与上榜）。</summary>
    [JsonPropertyName("randomTagWeights")]
    public RandomTagCountWeights? RandomTagWeights { get; set; }

    /// <summary>本局启用的历史版本卡牌覆写映射（templateId(GUID) -> stateKey，默认 null，老存档 100% 兼容）。</summary>
    [JsonPropertyName("historicalCardOverrides")]
    public Dictionary<string, string>? HistoricalCardOverrides { get; set; }

    /// <summary>本局一键套用的历史大版本预设标识（如 "v1.0.0"，单卡散选或未启用时为 null）。</summary>
    [JsonPropertyName("historicalPresetId")]
    public string? HistoricalPresetId { get; set; }

    /// <summary>归一化后的第 1 层核心主模式（历史 EndlessTower 别名自动映射为 Standard）。</summary>
    [JsonIgnore]
    public ESpecialModeId CanonicalPrimaryMode => GameModeCatalog.ToCanonicalPrimaryMode(SpecialModeId);

    /// <summary>当前对局是否启用第 2 层无尽延展（兼容历史 SpecialModeId == EndlessTower 与新三层 IsEndless 开关）。</summary>
    [JsonIgnore]
    public bool IsEndlessEnabled =>
        SpecialModeId == ESpecialModeId.EndlessTower
        || (IsEndless && GameModeCatalog.Get(SpecialModeId).AllowsEndless);

    [JsonIgnore]
    public GamePlayMode PlayModeCategory => PresetCatalog.ToGamePlayMode(SpecialModeId);

    [JsonIgnore]
    public bool IsSandboxRun => SpecialModeId == ESpecialModeId.SandboxLab;

    [JsonIgnore]
    public bool IsNonStandardRun =>
        SpecialModeId != ESpecialModeId.Standard
        || IsEndlessEnabled
        || !string.IsNullOrWhiteSpace(CustomModeId)
        || PresetId != EGameModePreset.PureOfficial
        || (MutatorIds != null && MutatorIds.Count > 0)
        || IsCustomPowerModified();

    [JsonIgnore]
    public bool ShouldIsolateFromStandardGhostPool => IsNonStandardRun;

    /// <summary>判断开局数值/商店/野怪/遭遇倍率是否偏离官方默认基线。</summary>
    public bool HasNonDefaultNumericStats()
    {
        bool isStandardStats =
            StartingGold == 15 &&
            StartingIncome == 5 &&
            StartingExperience == 2 &&
            StartingPrestige == 20 &&
            StartingHealth == 300 &&
            Math.Abs(ShopHighTierBonusPct) < 1e-6 &&
            Math.Abs(ShopPriceMultiplier - 1.0) < 1e-6 &&
            MonsterLootBonusChoices == 0 &&
            MonsterLootTierBonus == 0 &&
            Math.Abs(EnemyStatMultiplier - 1.0) < 1e-6 &&
            Math.Abs(ArchetypeWeightMultiplier - 2.0) < 1e-6 &&
            Math.Abs(ArchetypeMultiMatchCap - 3.0) < 1e-6 &&
            !DisableFatesRevive;

        bool multipliersInStandardRange =
            EncounterCategoryMultipliers == null ||
            EncounterCategoryMultipliers.Values.All(v => v >= 0.8 && v <= 1.25);

        return !(isStandardStats && multipliersInStandardRange);
    }

    /// <summary>
    /// Phase 0 三轨隔离核心判定：是否挂载了任意第 3 层非默认自定义预设（不含纯视觉 Mod 旁路）。
    /// 包含：固定对手剧本、手动种子、开局预设物品/技能、开局官方活动、多次搭档传送门、禁用遭遇、
    /// 非官方数值档位（EnhancedFun/ExtremeRoguelike/Custom）、自定义词条、自定义数值微调与 Mod 自定义模式。
    /// </summary>
    [JsonIgnore]
    public bool HasCustomPresetModifiers =>
        GhostOpponentMode == EGhostOpponentMode.FixedLineup
        || !string.IsNullOrWhiteSpace(CustomSeedText)
        || (FixedRunSeed.HasValue && SpecialModeId != ESpecialModeId.DailyChallenge)
        || (StartingItems is { Count: > 0 })
        || (StartingSkills is { Count: > 0 })
        || (StartingOfficialEventIds is { Count: > 0 })
        || AllowMultiplePartnerPortals
        || MirrorLootEnabled
        || (BannedEncounterIds is { Count: > 0 })
        || !string.IsNullOrWhiteSpace(CustomModeId)
        || (SpecialModeId != ESpecialModeId.DailyChallenge && PresetId != EGameModePreset.PureOfficial)
        || (SpecialModeId != ESpecialModeId.DailyChallenge
            && SpecialModeId != ESpecialModeId.MutatorChallenge
            && MutatorIds is { Count: > 0 })
        || (SpecialModeId == ESpecialModeId.RandomTags && RandomTagWeights != null && !RandomTagWeights.IsDefaultBalanced())
        || (HistoricalCardOverrides is { Count: > 0 })
        || (SpecialModeId != ESpecialModeId.DailyChallenge && HasNonDefaultNumericStats());

    /// <summary>
    /// Phase 0 漏洞 #1/#3 根治：沙盒、固定对手剧本、手选种子、开局预设卡/活动/多次传送门/禁用遭遇或 Mod 自定义模式一律跳过写入公共镜像池；
    /// 仅自定义数值档位（如 StartingGold / EnhancedFun / ExtremeRoguelike）写入各自隔离的 custom/enhanced/extreme 幽灵池，严禁污染 standard 池。
    /// 纯视觉 Mod（IsVisualOnly == true）不在此列，照常写池。
    /// </summary>
    [JsonIgnore]
    public bool ShouldSkipGhostPool =>
        IsSandboxRun
        || GhostOpponentMode == EGhostOpponentMode.FixedLineup
        || !string.IsNullOrWhiteSpace(CustomSeedText)
        || (FixedRunSeed.HasValue && SpecialModeId != ESpecialModeId.DailyChallenge)
        || (StartingItems is { Count: > 0 })
        || (StartingSkills is { Count: > 0 })
        || (StartingOfficialEventIds is { Count: > 0 })
        || AllowMultiplePartnerPortals
        || MirrorLootEnabled
        || (BannedEncounterIds is { Count: > 0 })
        || !string.IsNullOrWhiteSpace(CustomModeId)
        || (SpecialModeId == ESpecialModeId.RandomTags && RandomTagWeights != null && !RandomTagWeights.IsDefaultBalanced());

    [JsonIgnore]
    public bool ShouldSkipCareerAndLeaderboard => IsSandboxRun;

    /// <summary>
    /// Phase 0 漏洞 #1/#2/#3 根治：单人局只要为沙盒或挂载任意非默认自定义预设，一律跳过正式公平排行榜写入（保留个人生涯与复盘书）。
    /// 纯视觉 Mod 0 污染，正常入榜。
    /// </summary>
    [JsonIgnore]
    public bool ShouldSkipOfficialLeaderboard => IsSandboxRun || HasCustomPresetModifiers;

    /// <summary>
    /// 序列化暴露的强力自定义判定属性：纯 0~3 个流派倾向微调不会脱离标准镜像池；
    /// 任何非标准模式、非经典官方预设或突变词条均强制为 true。
    /// </summary>
    [JsonPropertyName("isCustomPowerModified")]
    public bool IsCustomPowerModifiedValue => IsCustomPowerModified();

    /// <summary>判断是否激活指定突变词条（大小写不敏感）。</summary>
    public bool HasMutator(string mutatorId)
    {
        if (string.IsNullOrWhiteSpace(mutatorId) || MutatorIds == null || MutatorIds.Count == 0)
            return false;
        for (int i = 0; i < MutatorIds.Count; i++)
        {
            if (string.Equals(MutatorIds[i], mutatorId, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>
    /// 判断规则是否修改了局内数值强度或启用了非标准玩法模式（为 false 时允许保留在标准幽灵/镜像池）。
    /// </summary>
    public bool IsCustomPowerModified()
    {
        bool isStandardMode =
            SpecialModeId == ESpecialModeId.Standard &&
            string.IsNullOrWhiteSpace(CustomModeId) &&
            PresetId == EGameModePreset.PureOfficial &&
            (MutatorIds == null || MutatorIds.Count == 0);

        if (!isStandardMode)
            return true;

        bool isStandardStats =
            StartingGold == 15 &&
            StartingIncome == 5 &&
            StartingExperience == 2 &&
            StartingPrestige == 20 &&
            StartingHealth == 300 &&
            Math.Abs(ShopHighTierBonusPct) < 1e-6 &&
            Math.Abs(ShopPriceMultiplier - 1.0) < 1e-6 &&
            MonsterLootBonusChoices == 0 &&
            MonsterLootTierBonus == 0 &&
            Math.Abs(EnemyStatMultiplier - 1.0) < 1e-6 &&
            Math.Abs(ArchetypeWeightMultiplier - 2.0) < 1e-6 &&
            Math.Abs(ArchetypeMultiMatchCap - 3.0) < 1e-6 &&
            !DisableFatesRevive;

        bool noPresetCards =
            (StartingItems == null || StartingItems.Count == 0) &&
            (StartingSkills == null || StartingSkills.Count == 0) &&
            (StartingOfficialEventIds == null || StartingOfficialEventIds.Count == 0) &&
            !AllowMultiplePartnerPortals;

        bool noLootOrBanMods =
            !MirrorLootEnabled &&
            (BannedEncounterIds == null || BannedEncounterIds.Count == 0) &&
            (SelectedModIds == null || SelectedModIds.Count == 0) &&
            (HistoricalCardOverrides == null || HistoricalCardOverrides.Count == 0);

        bool multipliersInStandardRange =
            EncounterCategoryMultipliers == null ||
            EncounterCategoryMultipliers.Values.All(v => v >= 0.8 && v <= 1.25);

        return !(isStandardStats && noPresetCards && noLootOrBanMods && multipliersInStandardRange);
    }

    /// <summary>
    /// 判断当前规则配置是否已偏离指定内置预设档位（忽略纯个人偏好字段：流派倾向掩码、自定义种子、每日对手剧本、随机英雄排除名单、单局 Mod 列表与锦标赛人数配置）。
    /// </summary>
    public bool DeviatesFromPreset(
        EGameModePreset preset,
        IReadOnlyDictionary<string, MutatorMetadata>? extraMutators = null,
        bool preserveUnregisteredMutators = true)
    {
        if (preset == EGameModePreset.Custom)
            return true;

        var self = CloneNormalized(extraMutators, preserveUnregisteredMutators);
        var baseline = self.SpecialModeId == ESpecialModeId.DailyChallenge && preset == EGameModePreset.PureOfficial
            ? BazaarCore.Engine.DailyChallengeSeedGenerator.GenerateSpec(self.DailyChallengeDate).RuleSet
            : PresetCatalog.Create(preset, self.SpecialModeId);

        if (self.StartingGold != baseline.StartingGold
            || self.StartingIncome != baseline.StartingIncome
            || self.StartingExperience != baseline.StartingExperience
            || self.StartingPrestige != baseline.StartingPrestige
            || self.StartingHealth != baseline.StartingHealth
            || self.MonsterLootChooseOne != baseline.MonsterLootChooseOne
            || self.MirrorLootEnabled != baseline.MirrorLootEnabled
            || (self.HasMutator(MutatorCatalog.AllEnchanted) && self.AllEnchantedMaxSlots != baseline.AllEnchantedMaxSlots)
            || self.MonsterLootBonusChoices != baseline.MonsterLootBonusChoices
            || self.MonsterLootTierBonus != baseline.MonsterLootTierBonus
            || Math.Abs(self.ShopHighTierBonusPct - baseline.ShopHighTierBonusPct) > 1e-6
            || Math.Abs(self.ShopPriceMultiplier - baseline.ShopPriceMultiplier) > 1e-6
            || Math.Abs(self.EnemyStatMultiplier - baseline.EnemyStatMultiplier) > 1e-6
            || self.DisableFatesRevive != baseline.DisableFatesRevive
            || Math.Abs(self.ArchetypeWeightMultiplier - baseline.ArchetypeWeightMultiplier) > 1e-6
            || Math.Abs(self.ArchetypeMultiMatchCap - baseline.ArchetypeMultiMatchCap) > 1e-6)
        {
            return true;
        }

        if (self.StartingItems.Count > 0
            || self.StartingSkills.Count > 0
            || self.StartingOfficialEventIds.Count > 0
            || self.AllowMultiplePartnerPortals
            || self.BannedEncounterIds.Count > 0
            || !string.IsNullOrWhiteSpace(self.CustomModeId))
        {
            return true;
        }

        // 比对遭遇分类倍率（缺省键视为默认 1.0，避免显式写入 1.0 误判偏离）
        var multKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var meta in EncounterWeightCategoryCatalog.All)
            multKeys.Add(meta.Key);
        foreach (var k in self.EncounterCategoryMultipliers.Keys)
            multKeys.Add(k);
        foreach (var k in baseline.EncounterCategoryMultipliers.Keys)
            multKeys.Add(k);

        foreach (var key in multKeys)
        {
            double curVal = self.EncounterCategoryMultipliers.TryGetValue(key, out double cv) ? cv : 1.0;
            double baseVal = baseline.EncounterCategoryMultipliers.TryGetValue(key, out double bv) ? bv : 1.0;
            if (Math.Abs(curVal - baseVal) > 1e-6)
                return true;
        }

        // 仅比对当前所选模式自身的专属参数，避免历史切换残留的无关模式参数误判
        switch (self.SpecialModeId)
        {
            case ESpecialModeId.EndlessTower:
                if (self.EndlessMaxDay != baseline.EndlessMaxDay)
                    return true;
                break;
            case ESpecialModeId.CrossHeroMayhem:
                if (Math.Abs(self.CrossHeroOwnHeroBias - baseline.CrossHeroOwnHeroBias) > 1e-6)
                    return true;
                break;
            case ESpecialModeId.BossRush:
                if (self.BossRushTotalWaves != baseline.BossRushTotalWaves
                    || self.BossRushIncludeMilestonePvp != baseline.BossRushIncludeMilestonePvp)
                    return true;
                break;
            case ESpecialModeId.SandboxLab:
                if (self.SandboxFreeInfiniteReroll != baseline.SandboxFreeInfiniteReroll
                    || self.SandboxZeroShopPrice != baseline.SandboxZeroShopPrice)
                    return true;
                break;
        }

        // 词条偏离判定：标准/沙盒模式附加任意词条即偏离预设；每日挑战篡改当日词条即偏离预设；
        // 五大支持词条叠加模式（肉鸽词条/无尽爬塔/跨职业大乱斗/Boss车轮战/海克斯强化）保留基础难度预设（1.0x/0.8x/2.0x）以与词条倍率正交叠加
        if (self.SpecialModeId is ESpecialModeId.Standard or ESpecialModeId.SandboxLab)
        {
            if (self.MutatorIds.Count > 0)
                return true;
        }
        else if (self.SpecialModeId == ESpecialModeId.DailyChallenge)
        {
            var selfSet = new HashSet<string>(self.MutatorIds, StringComparer.OrdinalIgnoreCase);
            var baseSet = new HashSet<string>(baseline.MutatorIds, StringComparer.OrdinalIgnoreCase);
            if (!selfSet.SetEquals(baseSet))
                return true;
        }

        return false;
    }

    /// <summary>
    /// 在玩家手动保存规则时自动解析生效的预设档位：若规则已偏离原声明预设，自动标记为 <see cref="EGameModePreset.Custom"/>。
    /// </summary>
    public EGameModePreset ResolveEffectivePresetId(
        IReadOnlyDictionary<string, MutatorMetadata>? extraMutators = null,
        bool preserveUnregisteredMutators = true)
    {
        var declared = Enum.IsDefined(PresetId) ? PresetId : EGameModePreset.PureOfficial;
        if (declared == EGameModePreset.Custom)
            return EGameModePreset.Custom;

        return DeviatesFromPreset(declared, extraMutators, preserveUnregisteredMutators)
            ? EGameModePreset.Custom
            : declared;
    }

    /// <summary>
    /// 解析该对局在 pvp_ghosts 表中的分区键，统一委托单一权威 <see cref="GameModeCatalog"/> 按 (Mode, IsEndless) 严格分区。
    /// </summary>
    public string ResolveGhostPoolPartition() => GameModeCatalog.ResolveGhostPoolPartition(this);

    /// <summary>一键创建指定预设档位与玩法模式的归一化规则集。</summary>
    public static CustomRunRuleSet CreatePreset(EGameModePreset preset, ESpecialModeId mode = ESpecialModeId.Standard)
        => PresetCatalog.Create(preset, mode);

    /// <summary>
    /// 返回经边界钳制与深拷贝归一化后的规则副本。
    /// </summary>
    public CustomRunRuleSet CloneNormalized()
        => CloneNormalized(extraMutators: null, preserveUnregisteredMutators: false);

    /// <summary>
    /// 支持单局隔离自定义突变词条字典的归一化克隆重载（P0-22）。
    /// </summary>
    public CustomRunRuleSet CloneNormalized(IReadOnlyDictionary<string, MutatorMetadata>? extraMutators)
        => CloneNormalized(extraMutators, preserveUnregisteredMutators: false);

    /// <summary>
    /// 支持单局隔离自定义突变词条字典与无上下文保活模式（<paramref name="preserveUnregisteredMutators"/>）的归一化克隆重载（P0-22）。
    /// </summary>
    public CustomRunRuleSet CloneNormalized(
        IReadOnlyDictionary<string, MutatorMetadata>? extraMutators,
        bool preserveUnregisteredMutators)
    {
        var specialMode = Enum.IsDefined(SpecialModeId) ? SpecialModeId : ESpecialModeId.Standard;
        string? rawDailyDate = string.IsNullOrWhiteSpace(DailyChallengeDate) ? null : DailyChallengeDate.Trim();
        // D6-P2-06：非每日挑战模式必须清零残留 DailyChallengeDate，并同时清除原由每日挑战带入的残留 FixedRunSeed（沙盒模式亦不保留固定种子）
        string? effectiveDailyDate = specialMode == ESpecialModeId.DailyChallenge ? rawDailyDate : null;
        int? effectiveFixedSeed = specialMode == ESpecialModeId.SandboxLab
            ? null
            : (specialMode != ESpecialModeId.DailyChallenge && !string.IsNullOrEmpty(rawDailyDate)
                ? null
                : FixedRunSeed);

        string? seedText = BazaarCore.Engine.DailyChallengeSeedGenerator.NormalizeSeedText(CustomSeedText);
        // 文本种子取代旧整数种子（仅非每日；每日的 FixedRunSeed 仍由原逻辑接管）
        if (seedText != null && specialMode != ESpecialModeId.DailyChallenge)
            effectiveFixedSeed = null;

        var normalizedHistoricalOverrides = CloneHistoricalCardOverrides(HistoricalCardOverrides);
        string? normalizedHistoricalPresetId = normalizedHistoricalOverrides != null && !string.IsNullOrWhiteSpace(HistoricalPresetId)
            ? HistoricalPresetId.Trim()
            : null;

        var normalized = new CustomRunRuleSet
        {
            SchemaVersion = Math.Clamp(SchemaVersion, 0, CurrentSchemaVersion),
            SelectedArchetypeMask = CardArchetypeCatalog.ClampMaxBits(
                SelectedArchetypeMask & CardArchetypeCatalog.AllMask,
                maxBits: 3),
            ArchetypeWeightMultiplier = ClampFinite(ArchetypeWeightMultiplier, 0.0, 10.0, 2.0),
            ArchetypeMultiMatchCap = ClampFinite(ArchetypeMultiMatchCap, 0.0, 10.0, 3.0),
            AllowTendencySelection = AllowTendencySelection,
            PromptTendencyBeforeRun = PromptTendencyBeforeRun,
            StartingGold = Math.Clamp(StartingGold, 0, 1_000_000),
            StartingIncome = Math.Clamp(StartingIncome, 0, 100_000),
            StartingExperience = Math.Clamp(StartingExperience, 0, 2_000),
            StartingPrestige = Math.Clamp(StartingPrestige, 1, 999),
            StartingHealth = Math.Clamp(StartingHealth, 50, 1_000_000),
            StartingItems = ClonePresetList(StartingItems),
            StartingSkills = ClonePresetList(StartingSkills),
            MonsterLootChooseOne = MonsterLootChooseOne,
            MirrorLootEnabled = MirrorLootEnabled,
            AllEnchantedMaxSlots = Math.Clamp(AllEnchantedMaxSlots, MinAllEnchantedMaxSlots, MaxAllEnchantedMaxSlots),
            EncounterCategoryMultipliers = CloneMultipliers(EncounterCategoryMultipliers),
            BannedEncounterIds = CloneDistinctIds(BannedEncounterIds),
            PlayerCap = Math.Clamp(PlayerCap, 2, 16),
            BotNonLethalPrestigeLock = BotNonLethalPrestigeLock,
            HumanMatchEvery4Rounds = HumanMatchEvery4Rounds,
            LastHumanStandingMode = LastHumanStandingMode,
            PresetId = Enum.IsDefined(PresetId) ? PresetId : EGameModePreset.PureOfficial,
            SpecialModeId = specialMode,
            CustomModeId = string.IsNullOrWhiteSpace(CustomModeId) ? null : CustomModeId.Trim(),
            MutatorIds = MutatorCatalog.NormalizeAndResolveConflicts(MutatorIds, maxCount: MutatorCatalog.MaxSelectedMutators, extraMutators, preserveUnregisteredMutators),
            DailyChallengeDate = effectiveDailyDate,
            FixedRunSeed = effectiveFixedSeed,
            EndlessMaxDay = Math.Clamp(EndlessMaxDay, 11, 99),
            CrossHeroOwnHeroBias = ClampFinite(CrossHeroOwnHeroBias, 0.0, 1.0, 0.40),
            BossRushTotalWaves = Math.Clamp(BossRushTotalWaves, 1, BazaarCore.Engine.BossRushCatalog.MaxTotalWaves),
            BossRushIncludeMilestonePvp = BossRushIncludeMilestonePvp,
            SandboxFreeInfiniteReroll = SandboxFreeInfiniteReroll,
            SandboxZeroShopPrice = SandboxZeroShopPrice,
            ShopHighTierBonusPct = ClampFinite(ShopHighTierBonusPct, 0.0, 100.0, 0.0),
            ShopPriceMultiplier = ClampFinite(ShopPriceMultiplier, 0.1, 5.0, 1.0),
            MonsterLootBonusChoices = Math.Clamp(MonsterLootBonusChoices, 0, 5),
            MonsterLootTierBonus = Math.Clamp(MonsterLootTierBonus, 0, 3),
            EnemyStatMultiplier = ClampFinite(EnemyStatMultiplier, 0.25, 10.0, 1.0),
            DisableFatesRevive = DisableFatesRevive,
            SelectedModIds = CloneDistinctIds(SelectedModIds, maxCount: 16),
            CustomSeedText = seedText,
            GhostOpponentMode = specialMode == ESpecialModeId.DailyChallenge
                ? EGhostOpponentMode.Random
                : (Enum.IsDefined(GhostOpponentMode) ? GhostOpponentMode : EGhostOpponentMode.Random),
            SelectedGhostLineupId = specialMode == ESpecialModeId.DailyChallenge
                || string.IsNullOrWhiteSpace(SelectedGhostLineupId)
                || SelectedGhostLineupId.Trim().Length > 64
                ? null
                : SelectedGhostLineupId.Trim(),
            ExcludedRandomHeroes = NormalizeExcludedRandomHeroes(ExcludedRandomHeroes),
            StartingOfficialEventIds = specialMode == ESpecialModeId.DailyChallenge
                ? new List<string>()
                : OfficialStartingEventCatalog.NormalizeIds(StartingOfficialEventIds),
            AllowMultiplePartnerPortals = specialMode != ESpecialModeId.DailyChallenge && AllowMultiplePartnerPortals,
            IsEndless = specialMode == ESpecialModeId.EndlessTower
                || (IsEndless && GameModeCatalog.Get(specialMode).AllowsEndless),
            AllMiniSizePolicy = Enum.IsDefined(AllMiniSizePolicy) ? AllMiniSizePolicy : EAllMiniSizePolicy.StepDown,
            RandomTagWeights = RandomTagWeights?.NormalizedCopy(),
            HistoricalCardOverrides = normalizedHistoricalOverrides,
            HistoricalPresetId = normalizedHistoricalPresetId
        };

        return normalized;
    }

    /// <summary>
    /// 将常见英雄名称/简称/中英文别名规范化为权威可玩英雄 ID（<see cref="HeroNames.PlayableHeroes"/>）；
    /// 空白、Common 或非法未知名称返回 null。
    /// </summary>
    public static string? NormalizePlayableHeroName(string? rawHero)
    {
        if (string.IsNullOrWhiteSpace(rawHero))
            return null;

        string trimmed = rawHero.Trim();
        for (int i = 0; i < HeroNames.PlayableHeroes.Length; i++)
        {
            if (string.Equals(trimmed, HeroNames.PlayableHeroes[i], StringComparison.OrdinalIgnoreCase))
                return HeroNames.PlayableHeroes[i];
        }

        // 剥离空格、连字符与下划线后进行常见别名映射
        Span<char> compactBuf = trimmed.Length <= 64 ? stackalloc char[trimmed.Length] : new char[trimmed.Length];
        int len = 0;
        for (int i = 0; i < trimmed.Length; i++)
        {
            char ch = trimmed[i];
            if (ch is ' ' or '-' or '_' or '\t')
                continue;
            compactBuf[len++] = char.ToLowerInvariant(ch);
        }

        string compact = new(compactBuf[..len]);
        return compact switch
        {
            "vanessa" or "van" or "瓦内莎" => HeroNames.Vanessa,
            "dooley" or "dool" or "杜利" => HeroNames.Dooley,
            "pygmalien" or "pyg" or "皮格马利翁" or "皮格" => HeroNames.Pygmalien,
            "mak" or "马克" => HeroNames.Mak,
            "karnok" or "kar" or "卡诺克" => HeroNames.Karnok,
            "jules" or "朱尔斯" => HeroNames.Jules,
            "stelle" or "斯黛尔" => HeroNames.Stelle,
            "hero8" or "dragons" or "thedragons" or "dragon" or "双龙" or "双生乐龙" => HeroNames.Hero8,
            _ => null
        };
    }

    /// <summary>
    /// 清洗、规范化并去重随机英雄排除名单（过滤空白、Common 与非法名称，保持输入顺序）。
    /// </summary>
    public static List<string> NormalizeExcludedRandomHeroes(IEnumerable<string>? heroes)
    {
        var result = new List<string>();
        if (heroes == null)
            return result;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in heroes)
        {
            var canonical = NormalizePlayableHeroName(raw);
            if (canonical != null && seen.Add(canonical))
            {
                result.Add(canonical);
                if (result.Count >= HeroNames.PlayableHeroes.Length)
                    break;
            }
        }

        return result;
    }

    /// <summary>
    /// 基于排除名单计算最终允许参与随机抽取的合法英雄集合。
    /// 若排除名单将全部合法候选英雄排除，则自动忽略排除名单并回退返回全部合法候选英雄。
    /// </summary>
    public static IReadOnlyList<string> ResolveEligibleRandomHeroes(
        IEnumerable<string>? excludedHeroes,
        IEnumerable<string>? candidateHeroes = null)
    {
        var validCandidates = new List<string>();
        var seenCandidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (candidateHeroes == null)
        {
            validCandidates.AddRange(HeroNames.PlayableHeroes);
        }
        else
        {
            foreach (var raw in candidateHeroes)
            {
                if (string.IsNullOrWhiteSpace(raw))
                    continue;
                string trimmed = raw.Trim();
                if (string.Equals(trimmed, HeroNames.Common, StringComparison.OrdinalIgnoreCase))
                    continue;
                string effective = NormalizePlayableHeroName(trimmed) ?? trimmed;
                if (seenCandidates.Add(effective))
                    validCandidates.Add(effective);
            }

            if (validCandidates.Count == 0)
                validCandidates.AddRange(HeroNames.PlayableHeroes);
        }

        if (excludedHeroes == null)
            return validCandidates;

        var excludedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in excludedHeroes)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;
            string trimmed = raw.Trim();
            string? canonical = NormalizePlayableHeroName(trimmed);
            if (canonical != null)
                excludedSet.Add(canonical);
            else if (!string.Equals(trimmed, HeroNames.Common, StringComparison.OrdinalIgnoreCase))
                excludedSet.Add(trimmed);
        }

        if (excludedSet.Count == 0)
            return validCandidates;

        var eligible = new List<string>(validCandidates.Count);
        for (int i = 0; i < validCandidates.Count; i++)
        {
            var hero = validCandidates[i];
            if (!excludedSet.Contains(hero))
                eligible.Add(hero);
        }

        // 边界保护：若全部合法英雄均被排除，自动忽略排除名单回退全部合法英雄
        return eligible.Count > 0 ? eligible : validCandidates;
    }

    /// <summary>
    /// 依据当前规则集的 <see cref="ExcludedRandomHeroes"/> 返回最终可随机抽取的合法英雄列表（全排除自动回退）。
    /// </summary>
    public IReadOnlyList<string> GetEligibleRandomHeroes(IEnumerable<string>? candidateHeroes = null)
        => ResolveEligibleRandomHeroes(ExcludedRandomHeroes, candidateHeroes);

    private static double ClampFinite(double value, double min, double max, double fallback)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
            return fallback;
        return Math.Clamp(value, min, max);
    }

    private static List<PresetCardSpec> ClonePresetList(List<PresetCardSpec>? source)
    {
        var result = new List<PresetCardSpec>();
        if (source == null)
            return result;

        foreach (var item in source)
        {
            if (item == null)
                continue;

            result.Add(new PresetCardSpec
            {
                TemplateId = (item.TemplateId ?? string.Empty).Trim(),
                Tier = string.IsNullOrWhiteSpace(item.Tier) ? "Bronze" : item.Tier.Trim(),
                Enchantment = string.IsNullOrWhiteSpace(item.Enchantment) ? null : item.Enchantment.Trim()
            });
        }

        return result;
    }

    private static Dictionary<string, double> CloneMultipliers(Dictionary<string, double>? source)
    {
        var result = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (source == null)
            return result;

        foreach (var kv in source)
        {
            if (string.IsNullOrWhiteSpace(kv.Key))
                continue;

            result[kv.Key.Trim()] = ClampFinite(kv.Value, 0.0, 10.0, 1.0);
        }

        return result;
    }

    private static List<string> CloneDistinctIds(List<string>? source, int maxCount = 64)
    {
        var result = new List<string>();
        if (source == null)
            return result;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in source)
        {
            if (string.IsNullOrWhiteSpace(id))
                continue;

            var trimmed = id.Trim();
            if (seen.Add(trimmed))
            {
                result.Add(trimmed);
                if (result.Count >= maxCount)
                    break;
            }
        }

        return result;
    }

    private static Dictionary<string, string>? CloneHistoricalCardOverrides(Dictionary<string, string>? source)
    {
        if (source == null || source.Count == 0)
            return null;

        Dictionary<string, string>? result = null;
        foreach (var kv in source)
        {
            if (string.IsNullOrWhiteSpace(kv.Key) || string.IsNullOrWhiteSpace(kv.Value))
                continue;

            string tid = kv.Key.Trim();
            string stateKey = kv.Value.Trim();
            if (string.Equals(stateKey, "current", StringComparison.OrdinalIgnoreCase))
                continue;

            result ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            result[tid] = stateKey;
        }

        return result;
    }
}

/// <summary>
/// 官方开局/季节/稀有活动元数据定义（供自定义活动保底与跨模式杂交使用）。
/// <para><paramref name="TriggerDay"/> 默认 1 表示开局 Day 1 Hour 1 前 0 耗时触发；&gt; 1 表示锁定第 N 天开日 Hour 1 前 0 耗时保底必刷。</para>
/// </summary>
public sealed record OfficialStartingEventMetadata(
    string Id,
    string CardId,
    string NameZh,
    string NameEn,
    string DescZh,
    string Category,
    string CategoryZh,
    string IconHint,
    bool SupportsHybrid,
    string GrantType,
    int TriggerDay = 1);

/// <summary>
/// 官方活动开局与搭档传送门跨英雄混池权威目录（严格对齐双端契约）。
/// </summary>
public static class OfficialStartingEventCatalog
{
    public const int MaxStartingEvents = 8;

    public const string PartnerPortalId = "partner_portal";
    public const string PartnerPortalCardId = "d16c204b-33d5-41d8-9621-67b240cd1fd5";
    public const string UndergroundResistanceId = "underground_resistance";
    public const string UndergroundResistanceSkillCardId = "254017cc-e3b9-486e-9276-850867ceba6b";
    public const string AnnexianSabotageId = "annexian_sabotage";
    public const string AnnexianSabotageSkillCardId = "63c3c74e-8a01-44cf-a629-2b12aa842264";
    public const string StarterSkillChoiceId = "starter_skill_choice";
    public const string TravelAgentId = "travel_agent";
    public const string TravelAgentCardId = "002d8f6d-0e36-4921-89ed-3f0f28682d7b";
    public const string TrophyHuntId = "trophy_hunt";
    public const string TrophyHuntCardId = "58e800bd-a2ae-4135-a8c3-2eca839c17d2";
    public const string WishingFountainId = "wishing_fountain";
    public const string WishingFountainCardId = "3212ade4-8e23-49cd-b9b5-f729280ba0b5";
    public const string MysteryBoxId = "mystery_box";
    public const string MysteryBoxCardId = "e78da732-de3f-443f-8e3e-94d0dcfb63dd";
    public const string StreetFestivalId = "street_festival";
    public const string StreetFestivalCardId = "2ee65e2b-c679-41b6-812d-5dd59a5cb27a";
    public const string TheCultId = "the_cult";
    public const string TheCultCardId = "bf1594cc-7f65-4236-b95f-ed2f521739de";
    public const string MysteriousPortalId = "mysterious_portal";
    public const string MysteriousPortalCardId = "b7acf32d-79f8-4040-810f-4fb44e16682b";
    public const string BazaarConId = "bazaarcon";
    public const string BazaarConCardId = "6e840bf1-1cda-4c20-9c6b-44b4523c31a1";

    /// <summary>全部 12 项可自由勾选保底的官方活动与稀有奇遇（中后期奇遇按原版起始天 0 耗时保底必刷；S21 已淘汰 BjornGiftExchange 与 GrandOpening）。</summary>
    public static IReadOnlyList<OfficialStartingEventMetadata> All { get; } =
    [
        new(PartnerPortalId, PartnerPortalCardId, "搭档传送门", "Partner Portal",
            "开局免费选择一位跨英雄搭档技能，常规商店将持续混入该搭档英雄的专属物品，并解锁对应 Forja 跨界祭坛（支持开启多搭档杂交）",
            "seasonal", "官方赛季活动", "portal", true, "encounter", TriggerDay: 1),
        new(UndergroundResistanceId, UndergroundResistanceSkillCardId, "地下反抗军（快递包裹）", "Underground Resistance",
            "官方赛季活动技能：开局直接装备「地下反抗军」，并随机获赠 1 份当前英雄可交付的商人快递包裹",
            "seasonal", "官方赛季活动", "package", true, "skill", TriggerDay: 1),
        new(AnnexianSabotageId, AnnexianSabotageSkillCardId, "安尼克西亚破坏行动", "Annexian Sabotage",
            "官方赛季活动技能：开局直接装备传奇词条技能「安尼克西亚破坏行动」，使双方充能、冰冻、减速与加速持续时间均减半",
            "seasonal", "官方赛季活动", "sabotage", true, "skill", TriggerDay: 1),
        new(StarterSkillChoiceId, string.Empty, "经典开局技能三选一", "Starter Skill Selection",
            "官方经典开局体验：进入第 1 天第 1 小时前额外进行一次免费本职业起始技能三选一（可与其他官方活动自由叠加）",
            "opening", "经典开局事件", "skill", true, "starter_skills", TriggerDay: 1),
        new(TravelAgentId, TravelAgentCardId, "旅行社（远征门票商）", "The Travel Agent",
            "第 2 天开始时 0 耗时保底必刷：直接出售三大远征门票（第 6 / 9 / 10 天启用）",
            "opening", "经典远征事件", "compass", true, "encounter", TriggerDay: 2),
        new(TrophyHuntId, TrophyHuntCardId, "战利品狩猎", "Trophy Hunt",
            "开局直接获赠野怪战利品（直入背包，无额外弹窗）",
            "opening", "经典开局事件", "trophy", true, "encounter", TriggerDay: 1),
        new(WishingFountainId, WishingFountainCardId, "许愿池", "Wishing Fountain",
            "开局 0 耗时保底必刷：按天数定价，首日可免费或花 2 / 4 金许愿抽取装备、技能或属性祝福",
            "rare_event", "稀有奇遇活动", "fountain", true, "encounter", TriggerDay: 1),
        new(MysteryBoxId, MysteryBoxCardId, "神秘盲盒", "Mystery Box",
            "第 8 天开始时 0 耗时保底必刷：免费拆神秘盲盒，获得 1 件跨英雄小型附魔物品",
            "rare_event", "稀有奇遇活动", "box", true, "encounter", TriggerDay: 8),
        new(StreetFestivalId, StreetFestivalCardId, "街头庆典", "Street Festival",
            "第 5 天开始时 0 耗时保底必刷：步入热闹街头集市，挑选多位庆典摊主与额外联动事件",
            "rare_event", "稀有奇遇活动", "festival", true, "encounter", TriggerDay: 5),
        new(TheCultId, TheCultCardId, "神秘教派", "The Cult",
            "第 6 天开始时 0 耗时保底必刷：直面教派试炼与禁忌契约，可选加入教派重塑构筑或转身离开",
            "rare_event", "稀有奇遇活动", "cult", true, "encounter", TriggerDay: 6),
        new(MysteriousPortalId, MysteriousPortalCardId, "神秘传送门", "Mysterious Portal",
            "第 6 天开始时 0 耗时保底必刷：穿越未知位面，从高阶稀有遭遇中挑选跨界机遇",
            "rare_event", "稀有奇遇活动", "vortex", true, "encounter", TriggerDay: 6),
        new(BazaarConId, BazaarConCardId, "巴扎漫展", "BazaarCON",
            "第 6 天开始时 0 耗时保底必刷：步入巴扎年度盛会，挑选限定主题装备、收益或庆典联动",
            "rare_event", "稀有奇遇活动", "convention", true, "encounter", TriggerDay: 6)
    ];

    public static IReadOnlyDictionary<string, OfficialStartingEventMetadata> ById { get; } =
        All.ToDictionary(x => x.Id, StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyDictionary<string, OfficialStartingEventMetadata> ByCardId { get; } =
        All.Where(x => !string.IsNullOrWhiteSpace(x.CardId))
           .ToDictionary(x => x.CardId, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Partner Portal 8 个搭档技能 TemplateId → 对应跨英雄名称（已从 GameData.db 全量精确核验）。
    /// </summary>
    public static IReadOnlyDictionary<string, string> PartnerSkillToHero { get; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["afe451fd-7726-4ed6-9ad9-48d917a12012"] = HeroNames.Vanessa,
            ["645e8d63-24be-4ce8-a633-7df736826d95"] = HeroNames.Pygmalien,
            ["2f43270c-1f5b-456c-aa86-5c186e6d3fea"] = HeroNames.Dooley,
            ["3bc339db-f463-4390-bf2e-31f2a5008b3f"] = HeroNames.Mak,
            ["2e70face-81e0-4d1e-8c03-3bcc3efc2625"] = HeroNames.Jules,
            ["aff2654a-a1d4-4c04-8438-4e3f18e136cd"] = HeroNames.Stelle,
            ["84092bda-9617-431a-a12c-6f93edd024a9"] = HeroNames.Karnok,
            ["c5541759-7bcb-4892-8fa5-b4c865eef40d"] = HeroNames.Hero8
        };

    /// <summary>尝试通过已知活动 ID 或卡片 GUID 解析元数据。</summary>
    public static OfficialStartingEventMetadata? TryResolve(string? rawIdOrCardId)
    {
        if (string.IsNullOrWhiteSpace(rawIdOrCardId))
            return null;
        string trimmed = rawIdOrCardId.Trim();
        if (ById.TryGetValue(trimmed, out var byId))
            return byId;
        if (ByCardId.TryGetValue(trimmed, out var byCard))
            return byCard;
        return null;
    }

    /// <summary>尝试将搭档技能 TemplateId 解析为对应的搭档英雄规范名。</summary>
    public static bool TryGetPartnerHeroFromSkillId(string? skillTemplateId, out string partnerHero)
    {
        if (!string.IsNullOrWhiteSpace(skillTemplateId) &&
            PartnerSkillToHero.TryGetValue(skillTemplateId.Trim(), out var hero))
        {
            partnerHero = hero;
            return true;
        }
        partnerHero = string.Empty;
        return false;
    }

    /// <summary>从玩家技能模板 ID 集合中提取所有已激活的搭档英雄列表（排除玩家自身英雄，保序去重）。</summary>
    public static List<string> CollectPartnerHeroes(IEnumerable<string>? skillTemplateIds, string? selfHero = null)
    {
        var result = new List<string>();
        if (skillTemplateIds == null)
            return result;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var sid in skillTemplateIds)
        {
            if (TryGetPartnerHeroFromSkillId(sid, out var hero)
                && !string.Equals(hero, selfHero, StringComparison.OrdinalIgnoreCase)
                && seen.Add(hero))
            {
                result.Add(hero);
            }
        }
        return result;
    }

    /// <summary>
    /// 清洗、规范化开局官方活动 ID 列表（保序去重、最多 8 项；允许已知活动 ID、对应卡片 GUID 以及其它合法 GUID 遭遇卡）。
    /// </summary>
    public static List<string> NormalizeIds(IEnumerable<string>? ids)
    {
        var result = new List<string>();
        if (ids == null)
            return result;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in ids)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;
            string trimmed = raw.Trim();
            var known = TryResolve(trimmed);
            string canonical = known != null
                ? known.Id
                : (Guid.TryParse(trimmed, out var g) ? g.ToString("D") : string.Empty);
            if (string.IsNullOrEmpty(canonical))
                continue;
            if (seen.Add(canonical))
            {
                result.Add(canonical);
                if (result.Count >= MaxStartingEvents)
                    break;
            }
        }
        return result;
    }

    private static Dictionary<string, string>? CloneHistoricalCardOverrides(Dictionary<string, string>? source)
    {
        if (source == null || source.Count == 0)
            return null;

        Dictionary<string, string>? result = null;
        foreach (var kv in source)
        {
            if (string.IsNullOrWhiteSpace(kv.Key) || string.IsNullOrWhiteSpace(kv.Value))
                continue;

            string tid = kv.Key.Trim();
            string stateKey = kv.Value.Trim();
            if (string.Equals(stateKey, "current", StringComparison.OrdinalIgnoreCase))
                continue;

            result ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            result[tid] = stateKey;
        }

        return result;
    }
}

/// <summary>海克斯强化品阶枚举（白银 / 黄金 / 棱彩）。</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum HextechTier
{
    Silver = 0,
    Gold = 1,
    Prismatic = 2
}

/// <summary>单枚海克斯强化元数据定义（兼顾战斗修正、经济商店修正、即时收益与原生客户端视觉壳）。</summary>
/// <summary>海克斯战斗触发优先级（严格对齐官方 6 档中的 High/Medium/Low 及战前光环 PreCombat，全库禁用 Immediate 杜绝 0 帧递归）。</summary>
public enum HextechTriggerPriority
{
    None = 0,
    PreCombat = 1,
    High = 2,
    Medium = 3,
    Low = 4
}

public sealed record HextechAugmentMetadata(
    string Id,
    HextechTier Tier,
    string TierZh,
    string NameZh,
    string NameEn,
    string DescZh,
    string? ConflictGroup,
    double ScoreMultiplierDelta,
    string BaseVisualTemplateId,
    string AccentColor,
    // 即时收益参数（选中瞬间一次性结算）
    int InstantGold = 0,
    int InstantIncome = 0,
    int InstantMaxHealth = 0,
    int InstantExperience = 0,
    int InstantLevelUp = 0,
    int InstantPrestige = 0,
    int InstantUnlockSlots = 0,
    bool InstantUnlockAllSlots = false,
    bool InstantTriggerPartnerPortal = false,
    int InstantCrossHeroItems = 0,
    int InstantEnchantedGoldItems = 0,
    // 持续商店 / 局外修正参数
    double ShopPriceMultiplier = 1.0,
    int ShopRerollCostDelta = 0,
    bool FreeFirstShopReroll = false,
    double ShopHighTierBonusPct = 0.0,
    int MonsterLootBonusChoices = 0,
    int MonsterLootTierBonus = 0,
    double EventAndPedestalWeightMultiplier = 1.0,
    double ShopEnchantChance = 0.0,
    int ExtraEnchantmentSlots = 0,
    bool OpponentRandomBonusEnchantment = false,
    int ExtraCrossHeroShopItems = 0,
    int CombatWinBonusGold = 0,
    // 持续战斗修正参数（按持有方 P1 / P2 独立生效；仅明确声明双方/全场的环境条款对称生效）
    double CooldownReductionPct = 0.0,
    int MinCooldownFloorMs = 1000,
    double DamageAndDotMultiplier = 1.0,
    double HealthMultiplier = 1.0,
    double ShieldAndRegenMultiplier = 1.0,
    int BonusCritChance = 0,
    int? CritPercentMultiplierOverride = null,
    int BonusMulticast = 0,
    int SandstormOffsetMs = 0,
    int PeriodicFreezeIntervalMs = 0,
    int PeriodicFreezeDurationMs = 0,
    int PeriodicAllItemsChargeMs = 0,
    int PeriodicChargeIntervalMs = 0,
    bool SymmetricHealthMultiplier = false,
    bool SymmetricPeriodicCharge = false,
    bool IsOpponentCombatEligible = false,
    HextechTriggerPriority TriggerPriority = HextechTriggerPriority.None)
{
    public string VisualBindingId => HextechAugmentCatalog.VisualBindingPrefix + Id;
    public string TierKey => Tier.ToString();
    /// <summary>零借壳原生独立模板 UUIDv5（等价于 <see cref="BaseVisualTemplateId"/>）。</summary>
    public string StandaloneTemplateId => BaseVisualTemplateId;
}

/// <summary>当前对局已激活海克斯列表的聚合效果汇总（供 RunEngine / ShopEngine / CombatModifiers 统一消费）。</summary>
public sealed class HextechActiveSummary
{
    public static HextechActiveSummary Empty { get; } = new();

    public double ShopPriceMultiplier { get; init; } = 1.0;
    public int ShopRerollCostDelta { get; init; }
    public bool FreeFirstShopReroll { get; init; }
    public double ShopHighTierBonusPct { get; init; }
    public int MonsterLootBonusChoices { get; init; }
    public int MonsterLootTierBonus { get; init; }
    public double EventAndPedestalWeightMultiplier { get; init; } = 1.0;
    public double ShopEnchantChance { get; init; }
    public int ExtraEnchantmentSlots { get; init; }
    public bool OpponentRandomBonusEnchantment { get; init; }
    public int ExtraCrossHeroShopItems { get; init; }
    public int CombatWinBonusGold { get; init; }

    public double CooldownReductionPct { get; init; }
    public int MinCooldownFloorMs { get; init; } = 1000;
    public double DamageAndDotMultiplier { get; init; } = 1.0;
    /// <summary>仅作用于持有者自身的生命上限倍率。</summary>
    public double SelfHealthMultiplier { get; init; } = 1.0;
    /// <summary>明确声明“战斗中双方生命上限”的对称生命倍率（如泰坦祝福 ×1.5 / 玻璃利刃 ×0.75）。</summary>
    public double SymmetricHealthMultiplier { get; init; } = 1.0;
    /// <summary>持有者综合生命倍率（兼容历史读取）。</summary>
    public double HealthMultiplier { get; init; } = 1.0;
    public double ShieldAndRegenMultiplier { get; init; } = 1.0;
    public int BonusCritChance { get; init; }
    public int? CritPercentMultiplierOverride { get; init; }
    public int BonusMulticast { get; init; }
    public int SandstormOffsetMs { get; init; }
    public int PeriodicFreezeIntervalMs { get; init; }
    public int PeriodicFreezeDurationMs { get; init; }
    /// <summary>仅作用于持有者自身的周期性全物品充能毫秒。</summary>
    public int SelfPeriodicAllItemsChargeMs { get; init; }
    public int SelfPeriodicChargeIntervalMs { get; init; }
    /// <summary>明确声明“双方全物品充能”的对称周期充能毫秒（如时空加速）。</summary>
    public int SymmetricPeriodicAllItemsChargeMs { get; init; }
    public int SymmetricPeriodicChargeIntervalMs { get; init; }
    /// <summary>综合周期充能毫秒（兼容历史读取）。</summary>
    public int PeriodicAllItemsChargeMs { get; init; }
    public int PeriodicChargeIntervalMs { get; init; }
    public double ScoreMultiplierDelta { get; init; }
    public bool HasQuestMaster { get; init; }
    public bool HasBulkWholesale { get; init; }
    public double BulkWholesaleChance { get; init; }
    public int BulkWholesaleDailyLimit { get; init; }
    public IReadOnlySet<string> ActiveIds { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    public bool Has(string augmentId) => !string.IsNullOrWhiteSpace(augmentId) && ActiveIds.Contains(augmentId);
}

/// <summary>
/// 黄金海克斯「速成宗师（hex_g_quest_master）」任务目标计算与持有判定唯一权威入口。
/// </summary>
public static class HextechQuestHelper
{
    public const string QuestMasterId = HextechAugmentCatalog.QuestMasterId;

    /// <summary>
    /// 计算有效任务目标进度：持有「速成宗师」时将原始需求减半（向下取整，最低为 1）；未持有时保持原目标（最低为 1）。
    /// </summary>
    public static int GetEffectiveQuestTarget(int baseTarget, bool hasQuestMaster)
    {
        int normalized = Math.Max(1, baseTarget);
        return hasQuestMaster ? Math.Max(1, normalized / 2) : normalized;
    }

    /// <summary>
    /// 计算有效任务目标进度（double 重载）：持有「速成宗师」时减半向下取整且最低为 1。
    /// </summary>
    public static double GetEffectiveQuestTarget(double baseTarget, bool hasQuestMaster)
    {
        double normalized = (!double.IsFinite(baseTarget) || baseTarget <= 1.0) ? 1.0 : baseTarget;
        return hasQuestMaster ? Math.Max(1.0, Math.Floor(normalized / 2.0)) : normalized;
    }

    /// <summary>判定「速成宗师」是否适用于指定卡牌（己方所有物品任务，兼容未显式填写 Type 的测试模板）。</summary>
    public static bool AppliesToCard(Runtime.CardInstance? card)
        => card?.Template != null
           && (string.IsNullOrEmpty(card.Template.Type)
               || string.Equals(card.Template.Type, "Item", StringComparison.OrdinalIgnoreCase));

    /// <summary>判定给定海克斯 ID 列表中是否包含「速成宗师（hex_g_quest_master）」。</summary>
    public static bool HasQuestMaster(IEnumerable<string>? activeHextechIds)
    {
        if (activeHextechIds == null) return false;
        foreach (string? rawId in activeHextechIds)
        {
            if (string.IsNullOrWhiteSpace(rawId)) continue;
            string trimmed = rawId.Trim();
            if (string.Equals(trimmed, QuestMasterId, StringComparison.OrdinalIgnoreCase))
                return true;
            if (HextechAugmentCatalog.TryParseAugmentIdFromCustomCardId(trimmed, out string parsed)
                && string.Equals(parsed, QuestMasterId, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>判定指定玩家侧是否持有「速成宗师」（仅查该玩家自身 ActiveHextechIds 与虚拟海克斯技能，绝不串扰敌方）。</summary>
    public static bool HasQuestMaster(Runtime.PlayerState? player)
        => player != null && player.HasActiveHextech(QuestMasterId);
}

/// <summary>
/// 海克斯强化权威目录（27 枚：白银 9 / 黄金 10 / 棱彩 8），提供阶梯抽卡、冲突过滤、效果聚合、零副作用虚拟模板与侧信道视觉绑定构造。
/// </summary>
public static class HextechAugmentCatalog
{
    public const string VisualBindingPrefix = "sys_hextech:";
    public const string VisualModId = "sys_hextech";
    public const string QuestMasterId = "hex_g_quest_master";
    public const string BulkWholesaleId = "hex_p_bulk_wholesale";
    /// <summary>棱彩海克斯「大宗批发（hex_p_bulk_wholesale）」单次商店购卡触发概率（35%）。</summary>
    public const double BulkWholesaleChance = 0.35;
    /// <summary>棱彩海克斯「大宗批发（hex_p_bulk_wholesale）」每日触发次数上限（2 次）。</summary>
    public const int BulkWholesaleDailyLimit = 2;

    /// <summary>RFC 4122 UUIDv5 命名空间（专用于大盗扎纯虚拟海克斯模板 GUID，与 GameData.db 零碰撞）。</summary>
    private static readonly Guid VirtualGuidNamespace = new("7c9e6679-7425-40de-944b-e07fc1f90ae7");

    /// <summary>按 RFC 4122 UUIDv5 生成确定性纯虚拟海克斯模板 GUID（"dadaozha:hextech:" + id）。</summary>
    public static Guid ComputeVirtualGuid(string augmentId)
    {
        if (string.IsNullOrWhiteSpace(augmentId))
            throw new ArgumentException("augmentId cannot be empty.", nameof(augmentId));
        string name = "dadaozha:hextech:" + augmentId.Trim().ToLowerInvariant();
        byte[] nsBytes = VirtualGuidNamespace.ToByteArray();
        SwapGuidByteOrder(nsBytes);
        byte[] nameBytes = Encoding.UTF8.GetBytes(name);
        byte[] combined = new byte[nsBytes.Length + nameBytes.Length];
        Buffer.BlockCopy(nsBytes, 0, combined, 0, nsBytes.Length);
        Buffer.BlockCopy(nameBytes, 0, combined, nsBytes.Length, nameBytes.Length);

        byte[] hash = SHA1.HashData(combined);
        byte[] outBytes = new byte[16];
        Array.Copy(hash, 0, outBytes, 0, 16);
        outBytes[6] = (byte)((outBytes[6] & 0x0F) | 0x50); // Version 5
        outBytes[8] = (byte)((outBytes[8] & 0x3F) | 0x80); // Variant RFC 4122
        SwapGuidByteOrder(outBytes);
        return new Guid(outBytes);
    }

    public static string ComputeVirtualGuidString(string augmentId)
        => ComputeVirtualGuid(augmentId).ToString("D");

    private static void SwapGuidByteOrder(byte[] g)
    {
        (g[0], g[3]) = (g[3], g[0]);
        (g[1], g[2]) = (g[2], g[1]);
        (g[4], g[5]) = (g[5], g[4]);
        (g[6], g[7]) = (g[7], g[6]);
    }

    private static volatile IReadOnlyDictionary<string, string> _iconSha256ByAugmentId =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>由 ServerModHost 启动/重载时注册 dist/data/hextech_icons/*.png 的内容寻址 SHA-256 映射。</summary>
    public static void ConfigureIconSha256Map(IReadOnlyDictionary<string, string>? shaByAugmentId)
    {
        if (shaByAugmentId == null || shaByAugmentId.Count == 0)
        {
            _iconSha256ByAugmentId = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            return;
        }
        var copy = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in shaByAugmentId)
        {
            if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                copy[kv.Key.Trim()] = kv.Value.Trim().ToLowerInvariant();
        }
        _iconSha256ByAugmentId = copy;
    }

    public static bool TryGetIconSha256(string? augmentId, out string sha256)
    {
        if (!string.IsNullOrWhiteSpace(augmentId) &&
            _iconSha256ByAugmentId.TryGetValue(augmentId.Trim(), out var found) &&
            !string.IsNullOrWhiteSpace(found))
        {
            sha256 = found;
            return true;
        }
        sha256 = string.Empty;
        return false;
    }

    public const int DefaultRerollsPerStage = 1;

    /// <summary>全部 93 枚分阶海克斯强化定义（白银 32 / 黄金 31 / 棱彩 30；全部采用零借壳 RFC 4122 UUIDv5 原生独立 TCardSkill）。</summary>
    public static IReadOnlyList<HextechAugmentMetadata> All { get; } =
    [
        // ══════════════════════════════════════════════════════════════════════════════
        // 一、白银阶（Silver，共 32 枚：老 27 + 新 5；23 枚对手可用）
        // ══════════════════════════════════════════════════════════════════════════════
        new("hex_s_silver_spoon", HextechTier.Silver, "白银", "银匙启程", "Silver Spoon",
            "立即获得 +12 金币与 +2 每日收入，平稳加速前期节奏。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.05,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_s_silver_spoon"), AccentColor: "#C0C8D4",
            InstantGold: 12, InstantIncome: 2),

        new("hex_s_quick_hands", HextechTier.Silver, "白银", "灵巧之手", "Quick Hands",
            "战斗中己方所有物品冷却时间 -10%（最低冷却下限降至 0.85 秒）。",
            ConflictGroup: "hex_pace", ScoreMultiplierDelta: 0.05,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_s_quick_hands"), AccentColor: "#C0C8D4",
            CooldownReductionPct: 0.10, MinCooldownFloorMs: 850, IsOpponentCombatEligible: true,
            TriggerPriority: HextechTriggerPriority.PreCombat),

        new("hex_s_iron_shell", HextechTier.Silver, "白银", "钢铁护壳", "Iron Shell",
            "立即获得 +120 最大生命值；战斗中护盾与再生效能 +20%。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.05,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_s_iron_shell"), AccentColor: "#C0C8D4",
            InstantMaxHealth: 120, ShieldAndRegenMultiplier: 1.20, IsOpponentCombatEligible: true,
            TriggerPriority: HextechTriggerPriority.PreCombat),

        new("hex_s_bargain_hunter", HextechTier.Silver, "白银", "砍价达人", "Bargain Hunter",
            "常规商店物品售价统一 8.5 折（最低 1 金），刷新费用额外 -1 金。",
            ConflictGroup: "hex_discount", ScoreMultiplierDelta: 0.05,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_s_bargain_hunter"), AccentColor: "#C0C8D4",
            ShopPriceMultiplier: 0.85, ShopRerollCostDelta: -1),

        new("hex_s_lucky_clover", HextechTier.Silver, "白银", "幸运四叶草", "Lucky Clover",
            "商店高阶物品出现概率 +15%，击败野怪后的战利品可选数量 +1。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.05,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_s_lucky_clover"), AccentColor: "#C0C8D4",
            ShopHighTierBonusPct: 15.0, MonsterLootBonusChoices: 1),

        new("hex_s_sharp_edge", HextechTier.Silver, "白银", "锋锐打磨", "Sharp Edge",
            "战斗中己方每件武器伤害 +20%，暴击率 +10%；非武器物品不受影响。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.05,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_s_sharp_edge"), AccentColor: "#C0C8D4",
            IsOpponentCombatEligible: true, TriggerPriority: HextechTriggerPriority.PreCombat),

        new("hex_s_fast_learner", HextechTier.Silver, "白银", "博闻强识", "Fast Learner",
            "立即获得 +6 点经验值与 +4 金币，快速抢占等级与手牌先手。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.05,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_s_fast_learner"), AccentColor: "#C0C8D4",
            InstantGold: 4, InstantExperience: 6),

        new("hex_s_traveling_merch", HextechTier.Silver, "白银", "行商直通", "Traveling Merchant",
            "白昼奇遇事件与祭坛权重 ×1.5，立即获得 +5 金币。",
            ConflictGroup: "hex_event", ScoreMultiplierDelta: 0.05,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_s_traveling_merch"), AccentColor: "#C0C8D4",
            InstantGold: 5, EventAndPedestalWeightMultiplier: 1.5),

        new("hex_s_pocket_expansion", HextechTier.Silver, "白银", "口袋扩容", "Pocket Expansion",
            "立即额外解锁 2 格手牌槽位（最高 10 格），获赠 +6 金币。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.05,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_s_pocket_expansion"), AccentColor: "#C0C8D4",
            InstantGold: 6, InstantUnlockSlots: 2),

        new("hex_s_head_tail_link", HextechTier.Silver, "白银", "首尾呼应", "Head-Tail Link",
            "战前盘面最左侧与最右侧两件物品互相共享彼此全部物品类型标签（如武器/科技/好友等，不含附魔）。",
            ConflictGroup: "hex_tag_share", ScoreMultiplierDelta: 0.05,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_s_head_tail_link"), AccentColor: "#C0C8D4",
            IsOpponentCombatEligible: true, TriggerPriority: HextechTriggerPriority.PreCombat),

        new("hex_s_light_pack", HextechTier.Silver, "白银", "轻装简行", "Light Pack",
            "盘面每留出 1 格空位，己方全部物品冷却 -5%（最多计 3 格，即 -15%）。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.05,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_s_light_pack"), AccentColor: "#C0C8D4",
            IsOpponentCombatEligible: true, TriggerPriority: HextechTriggerPriority.PreCombat),

        new("hex_s_small_swarm", HextechTier.Silver, "白银", "精巧工坊", "Small Swarm",
            "场上每件 1 格小型物品使己方所有小型物品伤害、护盾与回复 +10%（上限 +50%）。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.05,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_s_small_swarm"), AccentColor: "#C0C8D4",
            IsOpponentCombatEligible: true, TriggerPriority: HextechTriggerPriority.PreCombat),

        new("hex_s_sprint_start", HextechTier.Silver, "白银", "抢跑发令", "Sprint Start",
            "开战前 3 秒内，己方所有物品获得「加速（Haste）」，3 秒后恢复正常。",
            ConflictGroup: "hex_opener", ScoreMultiplierDelta: 0.05,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_s_sprint_start"), AccentColor: "#C0C8D4",
            IsOpponentCombatEligible: true, TriggerPriority: HextechTriggerPriority.Medium),

        new("hex_s_antifreeze", HextechTier.Silver, "白银", "防冻涂层", "Antifreeze Coating",
            "开战前 5 秒内，己方全部物品免疫「冰冻（Freeze）」。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.05,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_s_antifreeze"), AccentColor: "#C0C8D4",
            IsOpponentCombatEligible: true, TriggerPriority: HextechTriggerPriority.High),

        new("hex_s_ember_keeper", HextechTier.Silver, "白银", "余烬不熄", "Ember Keeper",
            "敌方身上的灼烧每次衰减量降低 30%（最低仍衰减 1 点），己方灼烧施加 +15%。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.05,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_s_ember_keeper"), AccentColor: "#C0C8D4",
            IsOpponentCombatEligible: true, TriggerPriority: HextechTriggerPriority.Medium),

        new("hex_s_venom_coat", HextechTier.Silver, "白银", "淬毒刃口", "Venom Coat",
            "己方伤害物品暴击时，按其当前面板伤害（不含暴击倍率）的 10% 对敌方施加剧毒（最低 1 点，全局每 0.5 秒最多触发 1 次）。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.05,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_s_venom_coat"), AccentColor: "#C0C8D4",
            IsOpponentCombatEligible: true, TriggerPriority: HextechTriggerPriority.Medium),

        new("hex_s_thorn_plate", HextechTier.Silver, "白银", "荆棘甲胄", "Thorn Plate",
            "己方护盾被击破归零时，按本帧累计护盾吸收量的 25% 反弹伤害（每场最多触发 4 次，每 1 秒最多触发 1 次）。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.05,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_s_thorn_plate"), AccentColor: "#C0C8D4",
            IsOpponentCombatEligible: true, TriggerPriority: HextechTriggerPriority.High),

        new("hex_s_extended_mag", HextechTier.Silver, "白银", "扩容弹匣", "Extended Mag",
            "战斗中己方所有弹药物品最大弹药 +2，装填（Reload）效能 +1。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.05,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_s_extended_mag"), AccentColor: "#C0C8D4",
            IsOpponentCombatEligible: true, TriggerPriority: HextechTriggerPriority.PreCombat),

        new("hex_s_potion_belt", HextechTier.Silver, "白银", "炼金腰带", "Potion Belt",
            "战利品与事件产出的消耗品/药水效果 +35%，并立即获赠 1 瓶随机白银药水。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.05,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_s_potion_belt"), AccentColor: "#C0C8D4",
            TriggerPriority: HextechTriggerPriority.PreCombat),

        new("hex_s_scrap_salvage", HextechTier.Silver, "白银", "残骸回收", "Scrap Salvage",
            "战斗中每当己方物品被摧毁时，立刻获得等同于该物品价值 ×25 的护盾。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.05,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_s_scrap_salvage"), AccentColor: "#C0C8D4",
            IsOpponentCombatEligible: true, TriggerPriority: HextechTriggerPriority.Medium),

        new("hex_s_value_anchor", HextechTier.Silver, "白银", "价值锚定", "Value Anchor",
            "战前盘面物品每累计 10 点总价值，己方全物品伤害、护盾与治疗 +1%（上限 +35%）。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.05,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_s_value_anchor"), AccentColor: "#C0C8D4",
            IsOpponentCombatEligible: true, TriggerPriority: HextechTriggerPriority.PreCombat),

        new("hex_s_full_refund", HextechTier.Silver, "白银", "全额退货", "Full Refund",
            "出售任意物品返还 100% 购买价值，但每日基础收入 -1（最低降至 0）。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.05,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_s_full_refund"), AccentColor: "#C0C8D4"),

        new("hex_s_war_forged", HextechTier.Silver, "白银", "以战养战", "War Forged",
            "击败最高难度野怪（第 3 小时最右高难槽、下山金/钻/传说野怪或神庙 Boss）时额外获得 +8 金币与 +2 经验。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.05,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_s_war_forged"), AccentColor: "#C0C8D4"),

        new("hex_s_slow_burn_shield", HextechTier.Silver, "白银", "缓步蓄势", "Slow Burn Shield",
            "冷却时间 ≥ 6 秒的己方物品，伤害、护盾、灼烧与治疗 +30%。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.05,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_s_slow_burn_shield"), AccentColor: "#C0C8D4",
            IsOpponentCombatEligible: true, TriggerPriority: HextechTriggerPriority.PreCombat),

        new("hex_s_left_vanguard", HextechTier.Silver, "白银", "左侧先锋", "Left Vanguard",
            "盘面最左侧 1 件物品冷却 -20% 且暴击率 +25%。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.05,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_s_left_vanguard"), AccentColor: "#C0C8D4",
            IsOpponentCombatEligible: true, TriggerPriority: HextechTriggerPriority.PreCombat),

        new("hex_s_right_anchor", HextechTier.Silver, "白银", "右侧压阵", "Right Anchor",
            "盘面最右侧 1 件物品护盾、治疗与再生效果 +45%，且开战前 4 秒免疫减速与冰冻。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.05,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_s_right_anchor"), AccentColor: "#C0C8D4",
            IsOpponentCombatEligible: true, TriggerPriority: HextechTriggerPriority.High),

        new("hex_s_cleanse_breath", HextechTier.Silver, "白银", "清心吐纳", "Cleanse Breath",
            "开战第 6 秒自动净化己方一半灼烧与剧毒，并回复 10% 最大生命。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.05,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_s_cleanse_breath"), AccentColor: "#C0C8D4",
            IsOpponentCombatEligible: true, TriggerPriority: HextechTriggerPriority.High),

        // ── 新增白银名卡灵感海克斯（5 枚）──
        new("hex_s_lone_blade", HextechTier.Silver, "白银", "孤刃寂声", "Lone Blade",
            "若己方盘面仅装备 1 件武器，该武器伤害 +40%、冷却时间 -15%。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.05,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_s_lone_blade"), AccentColor: "#C0C8D4",
            IsOpponentCombatEligible: true, TriggerPriority: HextechTriggerPriority.PreCombat),

        new("hex_s_tidal_tempo", HextechTier.Silver, "白银", "潮汐节拍", "Tidal Tempo",
            "己方最左侧物品触发时，为其右侧相邻物品加速 1.5 秒；最右侧物品触发时，为其左侧相邻物品加速 1.5 秒（最左触发与最右触发两项各自每 0.5 秒最多触发 1 次）。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.05,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_s_tidal_tempo"), AccentColor: "#C0C8D4",
            IsOpponentCombatEligible: true, TriggerPriority: HextechTriggerPriority.Medium),

        new("hex_s_horizon_watch", HextechTier.Silver, "白银", "远洋观测", "Horizon Watch",
            "开战时，使敌方当前冷却最短的 1 件物品减速 3 秒；此后敌方每累计触发 4 次物品，随机使敌方 1 件未减速物品减速 1.5 秒（每 0.5 秒最多触发 1 次）。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.05,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_s_horizon_watch"), AccentColor: "#C0C8D4",
            IsOpponentCombatEligible: true, TriggerPriority: HextechTriggerPriority.High),

        new("hex_s_kindling_flint", HextechTier.Silver, "白银", "引火燧石", "Kindling Flint",
            "己方物品暴击时对敌方施加 5 层灼烧（每 0.5 秒最多触发 1 次）；敌方灼烧每结算满 2 次，为己方最左侧物品充能 0.5 秒。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.05,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_s_kindling_flint"), AccentColor: "#C0C8D4",
            IsOpponentCombatEligible: true, TriggerPriority: HextechTriggerPriority.Medium),

        new("hex_s_field_bandage", HextechTier.Silver, "白银", "战地包扎", "Field Bandage",
            "战斗中己方每累计损失等同于最大生命 20% 的生命值触发 1 次，立刻回复 10% 最大生命并净化自身 25% 灼烧与剧毒（每场最多 4 次，每 0.5 秒最多触发 1 次，超出部分保留计入下次累计）。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.05,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_s_field_bandage"), AccentColor: "#C0C8D4",
            IsOpponentCombatEligible: true, TriggerPriority: HextechTriggerPriority.High),

        // ══════════════════════════════════════════════════════════════════════════════
        // 二、黄金阶（Gold，共 31 枚：老 26 + 新 5；已替换 #34 赏金契约与 #55 复利金库；20 枚对手可用）
        // ══════════════════════════════════════════════════════════════════════════════
        new("hex_g_golden_ticket", HextechTier.Gold, "黄金", "黄金门票", "Golden Ticket",
            "每家常规商店首次刷新免费，立即获得 +10 金币与 +3 每日收入。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.10,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_g_golden_ticket"), AccentColor: "#F5C542",
            InstantGold: 10, InstantIncome: 3, FreeFirstShopReroll: true),

        new("hex_g_overclock_core", HextechTier.Gold, "黄金", "超频核心", "Overclock Core",
            "战斗中己方所有物品冷却时间 -20%（最低冷却下限降至 0.65 秒），沙暴提前 4 秒降临。",
            ConflictGroup: "hex_pace", ScoreMultiplierDelta: 0.12,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_g_overclock_core"), AccentColor: "#F5C542",
            CooldownReductionPct: 0.20, MinCooldownFloorMs: 650, SandstormOffsetMs: -4000,
            TriggerPriority: HextechTriggerPriority.PreCombat),

        new("hex_g_precision_strike", HextechTier.Gold, "黄金", "精准打击", "Precision Strike",
            "战斗中暴击率 +30%；己方物品暴击时，优先为右侧相邻物品（无右侧时为左侧）充能 0.5 秒（全局每 0.5 秒最多触发 1 次）。",
            ConflictGroup: "hex_crit", ScoreMultiplierDelta: 0.10,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_g_precision_strike"), AccentColor: "#F5C542",
            BonusCritChance: 30, IsOpponentCombatEligible: true, TriggerPriority: HextechTriggerPriority.Medium),

        new("hex_g_titan_blessing", HextechTier.Gold, "黄金", "泰坦祝福", "Titan's Blessing",
            "立即获得 +250 最大生命值；战斗中双方生命上限 ×1.5，己方护盾与再生效能 +35%。",
            ConflictGroup: "hex_hp_sym", ScoreMultiplierDelta: 0.10,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_g_titan_blessing"), AccentColor: "#F5C542",
            InstantMaxHealth: 250, HealthMultiplier: 1.50, ShieldAndRegenMultiplier: 1.35, SymmetricHealthMultiplier: true,
            TriggerPriority: HextechTriggerPriority.PreCombat),

        new("hex_g_arcane_forging", HextechTier.Gold, "黄金", "秘法锻造", "Arcane Forging",
            "商店与战利品生成的物品 50% 概率自带随机附魔，商店高阶权重 +20%。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.10,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_g_arcane_forging"), AccentColor: "#F5C542",
            ShopHighTierBonusPct: 20.0, ShopEnchantChance: 0.50),

        new("hex_g_guild_broker", HextechTier.Gold, "黄金", "跨界掮客", "Guild Broker",
            "每家常规商店额外混入 1 件跨英雄物品；立即获赠 1 件随机跨英雄白银/黄金装备。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.10,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_g_guild_broker"), AccentColor: "#F5C542",
            InstantCrossHeroItems: 1, ExtraCrossHeroShopItems: 1),

        new("hex_g_festival_pass", HextechTier.Gold, "黄金", "狂欢通行证", "Festival Pass",
            "白昼奇遇事件与祭坛权重 ×2.0，击败野怪掉落战利品品阶 +1。",
            ConflictGroup: "hex_event", ScoreMultiplierDelta: 0.10,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_g_festival_pass"), AccentColor: "#F5C542",
            MonsterLootTierBonus: 1, EventAndPedestalWeightMultiplier: 2.0),

        new("hex_g_glass_blade", HextechTier.Gold, "黄金", "玻璃利刃", "Glass Blade",
            "战斗中双方生命上限 -25%，己方所有伤害、灼烧与剧毒施加量 +50%。",
            ConflictGroup: "hex_hp_sym", ScoreMultiplierDelta: 0.12,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_g_glass_blade"), AccentColor: "#F5C542",
            DamageAndDotMultiplier: 1.50, HealthMultiplier: 0.75, SymmetricHealthMultiplier: true,
            TriggerPriority: HextechTriggerPriority.PreCombat),

        new("hex_g_level_surge", HextechTier.Gold, "黄金", "等级跃迁", "Level Surge",
            "立即直接提升 1 级（触发原生升级奖励与槽位解锁）并获赠 +8 金币。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.10,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_g_level_surge"), AccentColor: "#F5C542",
            InstantGold: 8, InstantLevelUp: 1),

        new("hex_g_center_hub", HextechTier.Gold, "黄金", "中心枢纽", "Center Hub",
            "盘面正中央位置（最靠近第 5 格中心）的物品，战前同时继承左右相邻两件物品的全部物品类型标签（如武器/科技/好友等，不含附魔）。",
            ConflictGroup: "hex_tag_share", ScoreMultiplierDelta: 0.10,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_g_center_hub"), AccentColor: "#F5C542",
            IsOpponentCombatEligible: true, TriggerPriority: HextechTriggerPriority.PreCombat),

        new("hex_g_mirror_symmetry", HextechTier.Gold, "黄金", "镜像对称", "Mirror Symmetry",
            "战前盘面最左与最右两件物品互相取两者中更高的暴击率与更短的冷却时间。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.10,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_g_mirror_symmetry"), AccentColor: "#F5C542",
            IsOpponentCombatEligible: true, TriggerPriority: HextechTriggerPriority.PreCombat),

        new("hex_g_overflow_charge", HextechTier.Gold, "黄金", "余电回收", "Overflow Charge",
            "己方物品充能溢出冷却上限时，每溢出 0.1 秒转化为 15 点护盾（每 0.5 秒最多触发 1 次）。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.10,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_g_overflow_charge"), AccentColor: "#F5C542",
            IsOpponentCombatEligible: true, TriggerPriority: HextechTriggerPriority.Medium),

        new("hex_g_frost_bite", HextechTier.Gold, "黄金", "寒霜反噬", "Frost Bite",
            "敌方物品被施加冰冻时，按冰冻时长等比例对其造成无视护盾伤害（每 1 秒冰冻 = 敌方最大生命 2%，单次上限 5,000，全局每 0.5 秒最多触发 1 次）。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.10,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_g_frost_bite"), AccentColor: "#F5C542",
            IsOpponentCombatEligible: true, TriggerPriority: HextechTriggerPriority.High),

        new("hex_g_slow_drain", HextechTier.Gold, "黄金", "泥沼汲取", "Slow Drain",
            "敌方处于减速状态下触发物品时，为己方随机 1 件未满充能物品充能 0.5 秒（每 0.5 秒最多触发 1 次）。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.10,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_g_slow_drain"), AccentColor: "#F5C542",
            IsOpponentCombatEligible: true, TriggerPriority: HextechTriggerPriority.Medium),

        new("hex_g_toxic_inferno", HextechTier.Gold, "黄金", "毒火攻心", "Toxic Inferno",
            "敌方同时身负灼烧与剧毒时，己方对其施加的灼烧与剧毒效能 +35%。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.10,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_g_toxic_inferno"), AccentColor: "#F5C542",
            IsOpponentCombatEligible: true, TriggerPriority: HextechTriggerPriority.Medium),

        new("hex_g_second_wind", HextechTier.Gold, "黄金", "绝境回春", "Second Wind",
            "己方生命首次跌破 40% 时，净化自身 50% 灼烧/剧毒、全物品立刻充能 1.5 秒并获得 15% 最大生命护盾（每场限 1 次）。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.10,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_g_second_wind"), AccentColor: "#F5C542",
            IsOpponentCombatEligible: true, TriggerPriority: HextechTriggerPriority.High),

        new("hex_g_final_bullet", HextechTier.Gold, "黄金", "末发必暴", "Final Bullet",
            "己方弹药物品消耗最后 1 发弹药时必定暴击，且本次攻击伤害/效果 +50%，并使自身下一次装填量 +1。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.10,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_g_final_bullet"), AccentColor: "#F5C542",
            IsOpponentCombatEligible: true, TriggerPriority: HextechTriggerPriority.High),

        new("hex_g_giant_domain", HextechTier.Gold, "黄金", "巨兽领域", "Giant Domain",
            "若己方盘面不存在小型物品（全为中型/大型），全场物品伤害、护盾与治疗 +35%，冷却 -10%。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.10,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_g_giant_domain"), AccentColor: "#F5C542",
            IsOpponentCombatEligible: true, TriggerPriority: HextechTriggerPriority.PreCombat),

        new("hex_g_phoenix_repair", HextechTier.Gold, "黄金", "涅槃修复", "Phoenix Repair",
            "每场战斗中，己方首个被摧毁的物品将在 2 秒后原地无损修复，并立刻充能 100%（每场限 1 次）。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.10,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_g_phoenix_repair"), AccentColor: "#F5C542",
            IsOpponentCombatEligible: true, TriggerPriority: HextechTriggerPriority.High),

        new("hex_g_quest_master", HextechTier.Gold, "黄金", "速成宗师", "Quest Master",
            "己方所有物品任务（Quest）的完成进度需求减半（向下取整，最低为 1）。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.10,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_g_quest_master"), AccentColor: "#F5C542"),

        new("hex_g_black_market_loan", HextechTier.Gold, "黄金", "黑市借贷", "Black Market Loan",
            "立即借贷 +40 金币；此后连续 3 天每日基础收入降为 0。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.10,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_g_black_market_loan"), AccentColor: "#F5C542",
            InstantGold: 40),

        new("hex_g_vampiric_surge", HextechTier.Gold, "黄金", "嗜血狂潮", "Vampiric Surge",
            "己方全部武器获得「吸血（Lifesteal）」，但己方护盾获取量 -25%。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.10,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_g_vampiric_surge"), AccentColor: "#F5C542",
            ShieldAndRegenMultiplier: 0.75, IsOpponentCombatEligible: true,
            TriggerPriority: HextechTriggerPriority.PreCombat),

        new("hex_g_sky_dominance", HextechTier.Gold, "黄金", "制空权", "Sky Dominance",
            "己方所有处于「飞行（Flying）」状态的物品冷却 -25% 且暴击率 +30%。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.10,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_g_sky_dominance"), AccentColor: "#F5C542",
            IsOpponentCombatEligible: true, TriggerPriority: HextechTriggerPriority.PreCombat),

        new("hex_g_stash_dividend", HextechTier.Gold, "黄金", "仓库红利", "Stash Dividend",
            "战前背包内每存放 1 件黄金及以上品阶（黄金/钻石/传奇）物品，己方开战获得 +5% 最大生命与 +5% 伤害、护盾、灼烧、剧毒与治疗（最多计 5 件，即 +25%）。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.10,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_g_stash_dividend"), AccentColor: "#F5C542",
            TriggerPriority: HextechTriggerPriority.PreCombat),

        new("hex_g_first_strike_echo", HextechTier.Gold, "黄金", "先手回响", "First Strike Echo",
            "每场战斗中，己方第一个触发的主动物品自动获得一次额外触发（Multicast +1，仅首次生效）。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.10,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_g_first_strike_echo"), AccentColor: "#F5C542",
            IsOpponentCombatEligible: true, TriggerPriority: HextechTriggerPriority.High),

        new("hex_g_enchant_catalyst", HextechTier.Gold, "黄金", "附魔催化", "Enchant Catalyst",
            "己方带有附魔的物品冷却额外 -15%，且该物品的伤害、护盾、灼烧与剧毒 +25%。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.10,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_g_enchant_catalyst"), AccentColor: "#F5C542",
            IsOpponentCombatEligible: true, TriggerPriority: HextechTriggerPriority.PreCombat),

        // ── 新增黄金名卡灵感海克斯（5 枚）──
        new("hex_g_crows_watch", HextechTier.Gold, "黄金", "独眼桅杆", "Crow's Watch",
            "若己方盘面仅装备 1 件武器，该武器获得 +40% 暴击率与「吸血（Lifesteal）」。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.10,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_g_crows_watch"), AccentColor: "#F5C542",
            IsOpponentCombatEligible: true, TriggerPriority: HextechTriggerPriority.PreCombat),

        new("hex_g_vinyl_cadence", HextechTier.Gold, "黄金", "黑胶余韵", "Vinyl Cadence",
            "盘面最右侧 1 件物品的冷却时间缩短 25%（可与其他减冷却效果叠加）。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.10,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_g_vinyl_cadence"), AccentColor: "#F5C542",
            IsOpponentCombatEligible: true, TriggerPriority: HextechTriggerPriority.PreCombat),

        new("hex_g_astral_compass", HextechTier.Gold, "黄金", "星轨罗盘", "Astral Compass",
            "每当己方「非武器」物品触发时，为己方随机 1 件有冷却的物品加速 1 秒（每 0.5 秒最多触发 1 次）。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.10,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_g_astral_compass"), AccentColor: "#F5C542",
            IsOpponentCombatEligible: true, TriggerPriority: HextechTriggerPriority.Medium),

        new("hex_g_gilded_terrace", HextechTier.Gold, "黄金", "金顶观台", "Gilded Terrace",
            "盘面最左侧物品的战斗内「价值」翻倍（×2）；每当该最左侧物品触发时，使己方全场物品本场战斗基础伤害、护盾、灼烧与剧毒 +10%（最多叠加 5 次即 +50%，每 0.5 秒最多触发 1 次）。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.10,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_g_gilded_terrace"), AccentColor: "#F5C542",
            IsOpponentCombatEligible: true, TriggerPriority: HextechTriggerPriority.Low),

        new("hex_g_blackpowder_fuse", HextechTier.Gold, "黄金", "黑火药引", "Blackpowder Fuse",
            "战斗中，当敌方灼烧首次达到 40 层，或己方累计触发 10 次物品时（先到者生效，每场限 1 次），立刻引爆对敌方造成等同于敌方最大生命 25% 的伤害（可被护盾抵挡，不暴击）。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.10,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_g_blackpowder_fuse"), AccentColor: "#F5C542",
            IsOpponentCombatEligible: true, TriggerPriority: HextechTriggerPriority.High),

        // ══════════════════════════════════════════════════════════════════════════════
        // 三、棱彩阶（Prismatic，共 30 枚：老 22 + 新 8；18 枚对手可用）
        // ══════════════════════════════════════════════════════════════════════════════
        new("hex_p_double_cast", HextechTier.Prismatic, "棱彩", "双生回响", "Double Cast",
            "战斗中己方所有主动物品默认额外触发 +1 次（Multicast +1，每件物品额外加成封顶 +2）。",
            ConflictGroup: "hex_multicast", ScoreMultiplierDelta: 0.20,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_p_double_cast"), AccentColor: "#C084FC",
            BonusMulticast: 1, IsOpponentCombatEligible: true, TriggerPriority: HextechTriggerPriority.PreCombat),

        new("hex_p_prismatic_armory", HextechTier.Prismatic, "棱彩", "棱彩军械库", "Prismatic Armory",
            "商店/战利品/奇遇 100% 带随机附魔，每件物品附魔槽上限 +1（可与万物附魔叠至 3 层，迷你不占槽），对手盘面随机追加 1 层附魔，并立刻赠 1 件带附魔随机黄金物品。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.18,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_p_prismatic_armory"), AccentColor: "#C084FC",
            InstantEnchantedGoldItems: 1, ShopEnchantChance: 1.0, ExtraEnchantmentSlots: 1, OpponentRandomBonusEnchantment: true),

        new("hex_p_infinite_wealth", HextechTier.Prismatic, "棱彩", "挥金如土", "Lavish Spender",
            "立即获得 +20 金币；在商店每累计花费 10 金币，永久使盘面随机 1 件物品基础伤害、护盾、灼烧或剧毒 +5。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.18,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_p_infinite_wealth"), AccentColor: "#C084FC",
            InstantGold: 20),

        new("hex_p_hyper_accel", HextechTier.Prismatic, "棱彩", "时空加速", "Hyper Acceleration",
            "战斗中己方物品冷却时间 -30%（最低冷却下限降至 0.55 秒），每 2 秒自动为双方全物品充能 0.2 秒。",
            ConflictGroup: "hex_pace", ScoreMultiplierDelta: 0.20,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_p_hyper_accel"), AccentColor: "#C084FC",
            CooldownReductionPct: 0.30, MinCooldownFloorMs: 550, PeriodicAllItemsChargeMs: 200, PeriodicChargeIntervalMs: 2000, SymmetricPeriodicCharge: true,
            TriggerPriority: HextechTriggerPriority.Medium),

        new("hex_p_crit_singularity", HextechTier.Prismatic, "棱彩", "暴击奇点", "Crit Singularity",
            "战斗中基础暴击率 +45%、暴击倍率升至 260%；且己方溢出 100% 的暴击率按 1:1 转化为额外暴击伤害加成。",
            ConflictGroup: "hex_crit", ScoreMultiplierDelta: 0.18,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_p_crit_singularity"), AccentColor: "#C084FC",
            BonusCritChance: 45, CritPercentMultiplierOverride: 260, IsOpponentCombatEligible: true,
            TriggerPriority: HextechTriggerPriority.PreCombat),

        new("hex_p_partner_summon", HextechTier.Prismatic, "棱彩", "时空搭档召集", "Partner Summon",
            "立即解锁全部 10 格手牌，并开启 0 耗时「搭档传送门」选择跨英雄搭档加入常规商店混池。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.18,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_p_partner_summon"), AccentColor: "#C084FC",
            InstantUnlockAllSlots: true, InstantTriggerPartnerPortal: true),

        new("hex_p_frost_cataclysm", HextechTier.Prismatic, "棱彩", "凛冬灾变", "Frost Cataclysm",
            "战斗每 4 秒随机冻结双方各 1 件未冻结物品 1 秒，同时己方所有伤害、灼烧与剧毒 +45%。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.18,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_p_frost_cataclysm"), AccentColor: "#C084FC",
            DamageAndDotMultiplier: 1.45, PeriodicFreezeIntervalMs: 4000, PeriodicFreezeDurationMs: 1000,
            TriggerPriority: HextechTriggerPriority.High),

        new("hex_p_ascendant_crown", HextechTier.Prismatic, "棱彩", "飞升王冠", "Ascendant Crown",
            "立即恢复 +5 声望、+350 最大生命并直接升 1 级，商店高阶权重 +35%、野怪掉落品阶 +1。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.18,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_p_ascendant_crown"), AccentColor: "#C084FC",
            InstantMaxHealth: 350, InstantLevelUp: 1, InstantPrestige: 5, ShopHighTierBonusPct: 35.0, MonsterLootTierBonus: 1),

        new("hex_p_all_tags_unified", HextechTier.Prismatic, "棱彩", "万物同源", "All Tags Unified",
            "战前背包与战场上全部物品共享彼此物品类型标签（如武器/科技/好友等，不含附魔），同时己方盘面每种不同标签提供 +4% 全效能（上限 +40%）。",
            ConflictGroup: "hex_tag_share", ScoreMultiplierDelta: 0.20,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_p_all_tags_unified"), AccentColor: "#C084FC",
            TriggerPriority: HextechTriggerPriority.PreCombat),

        new("hex_p_chain_resonance", HextechTier.Prismatic, "棱彩", "链式共振", "Chain Resonance",
            "战斗中己方物品每累计触发 5 次，立刻为己方当前剩余冷却最长的物品充能 1.5 秒（每 0.5 秒最多触发 1 次）。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.20,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_p_chain_resonance"), AccentColor: "#C084FC",
            IsOpponentCombatEligible: true, TriggerPriority: HextechTriggerPriority.Medium),

        new("hex_p_time_dilation", HextechTier.Prismatic, "棱彩", "时滞力场", "Time Dilation",
            "每场战斗中，敌方每件物品首次获得「加速」时反转成等时长的「减速」；敌方全物品基础冷却 +15%。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.20,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_p_time_dilation"), AccentColor: "#C084FC",
            IsOpponentCombatEligible: true, TriggerPriority: HextechTriggerPriority.High),

        new("hex_p_plague_spread", HextechTier.Prismatic, "棱彩", "瘟疫蔓延", "Plague Spread",
            "战斗每 3 秒复制敌方当前最高层数的灼烧或剧毒的 15% 再次施加（单次新增上限 500 层）。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.20,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_p_plague_spread"), AccentColor: "#C084FC",
            IsOpponentCombatEligible: true, TriggerPriority: HextechTriggerPriority.Medium),

        new("hex_p_blood_to_aegis", HextechTier.Prismatic, "棱彩", "血盾转化", "Blood to Aegis",
            "战斗中己方最大生命 +20%，且所有溢出的治疗与再生回复量 100% 转化为护盾。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.20,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_p_blood_to_aegis"), AccentColor: "#C084FC",
            HealthMultiplier: 1.20, IsOpponentCombatEligible: true, TriggerPriority: HextechTriggerPriority.Medium),

        new("hex_p_eternal_flask", HextechTier.Prismatic, "棱彩", "炼金永续", "Eternal Flask",
            "己方所有弹药物品、药水与消耗品，每次触发使自身本场战斗伤害、灼烧与剧毒 +50%（加算叠加，每件物品单场上限 10 次，全局每 0.5 秒最多触发 1 次）。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.20,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_p_eternal_flask"), AccentColor: "#C084FC",
            IsOpponentCombatEligible: true, TriggerPriority: HextechTriggerPriority.Low),

        new("hex_p_pocket_fold", HextechTier.Prismatic, "棱彩", "折叠空间", "Pocket Fold",
            "盘面最右侧 1 件中型或大型物品自动获得「迷你（Tiny）」压缩 1 格尺寸（不占附魔槽），并使己方全物品冷却 -10%。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.20,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_p_pocket_fold"), AccentColor: "#C084FC",
            CooldownReductionPct: 0.10, IsOpponentCombatEligible: true, TriggerPriority: HextechTriggerPriority.PreCombat),

        new("hex_p_zero_g_squad", HextechTier.Prismatic, "棱彩", "失重编队", "Zero-G Squad",
            "开战 2 秒后，己方最左与最右两件物品进入「飞行（Flying）」状态；飞行期间该物品冷却 -25% 且伤害/护盾 +30%。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.20,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_p_zero_g_squad"), AccentColor: "#C084FC",
            IsOpponentCombatEligible: true, TriggerPriority: HextechTriggerPriority.Medium),

        new("hex_p_enchant_symphony", HextechTier.Prismatic, "棱彩", "附魔交响", "Enchant Symphony",
            "战前盘面每存在 1 种不同的附魔类型，己方全部物品伤害、护盾、灼烧、剧毒与治疗 +15%（上限 +75%）。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.20,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_p_enchant_symphony"), AccentColor: "#C084FC",
            IsOpponentCombatEligible: true, TriggerPriority: HextechTriggerPriority.PreCombat),

        new("hex_p_sandstorm_lord", HextechTier.Prismatic, "棱彩", "沙暴主宰", "Sandstorm Lord",
            "沙暴提前 6 秒降临；己方受到的沙暴伤害减半，且沙暴降临后己方护盾获取与伤害 +40%。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.20,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_p_sandstorm_lord"), AccentColor: "#C084FC",
            SandstormOffsetMs: -6000, TriggerPriority: HextechTriggerPriority.Medium),

        new("hex_p_bulk_wholesale", HextechTier.Prismatic, "棱彩", "大宗批发", "Bulk Wholesale",
            "每次在商店购买物品时，有 35% 概率在背包额外免费复制 1 张同阶无附魔副本（每日上限 2 次）。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.18,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_p_bulk_wholesale"), AccentColor: "#C084FC"),

        new("hex_p_blood_pact", HextechTier.Prismatic, "棱彩", "血契豪赌", "Blood Pact",
            "立即扣除 5 点声望（至少保留 1 点），立刻获赠 2 件当前天数高 1 阶的随机附魔物品与 +15 金币。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.20,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_p_blood_pact"), AccentColor: "#C084FC",
            InstantGold: 15),

        new("hex_p_destiny_wheel", HextechTier.Prismatic, "棱彩", "命运轮盘", "Destiny Wheel",
            "从明天起，每天白昼额外增加 1 次免费奇遇事件选择（不消耗正常小时进度），且奇遇高阶率大幅提升。",
            ConflictGroup: "hex_event", ScoreMultiplierDelta: 0.20,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_p_destiny_wheel"), AccentColor: "#C084FC",
            ShopHighTierBonusPct: 20.0, EventAndPedestalWeightMultiplier: 2.5),

        new("hex_p_mirror_cloner", HextechTier.Prismatic, "棱彩", "幻镜复刻", "Mirror Cloner",
            "开战时从盘面最左侧向右扫描，按附加「迷你（Tiny）」后的尺寸寻找第 1 件空位放得下的物品，完整复制其品阶、永久成长、减冷却与全部附魔并附加迷你参战，战后消失。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.20,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_p_mirror_cloner"), AccentColor: "#C084FC",
            IsOpponentCombatEligible: true, TriggerPriority: HextechTriggerPriority.PreCombat),

        // ── 新增棱彩名卡灵感海克斯（8 枚）──
        new("hex_p_permafrost_echo", HextechTier.Prismatic, "棱彩", "永冻回响", "Permafrost Echo",
            "敌方每累计触发 3 次物品，随机冻结敌方 1 件未冰冻物品 1 秒，并对其造成等同于敌方当前最大生命 5% 的伤害（若敌方所有物品均已冰冻，仍正常造成 5% 最大生命伤害；每 1 秒最多触发 1 次）。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.20,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_p_permafrost_echo"), AccentColor: "#C084FC",
            IsOpponentCombatEligible: true, TriggerPriority: HextechTriggerPriority.High),

        new("hex_p_district_resonance", HextechTier.Prismatic, "棱彩", "城心共鸣", "District Resonance",
            "开战获得等同于自身最大生命 20% 的护盾；此后每通过物品/技能累计新获得等同于自身最大生命 25% 的护盾（不含开战获赠护盾），立刻对敌方造成等同于当前护盾值 20% 的伤害（每 1 秒最多触发 1 次）。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.20,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_p_district_resonance"), AccentColor: "#C084FC",
            IsOpponentCombatEligible: true, TriggerPriority: HextechTriggerPriority.Medium),

        new("hex_p_obsidian_forging", HextechTier.Prismatic, "棱彩", "曜石铸魂", "Obsidian Forging",
            "每 2 天早晨自动为盘面最左侧 1 件未附魔物品打上随机附魔，且出售带附魔物品时额外获得 +10 金币。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.18,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_p_obsidian_forging"), AccentColor: "#C084FC"),

        new("hex_p_phantom_flagship", HextechTier.Prismatic, "棱彩", "幽灵旗舰", "Phantom Flagship",
            "带有「工具」「水生」或「科技」词条的物品冷却时间 -15%（多词条不叠加）；每当其中任意一件触发时，为盘面随机 1 件其他物品充能 0.5 秒（每 0.5 秒最多触发 1 次）。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.20,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_p_phantom_flagship"), AccentColor: "#C084FC",
            IsOpponentCombatEligible: true, TriggerPriority: HextechTriggerPriority.Medium),

        new("hex_p_reapers_edge", HextechTier.Prismatic, "棱彩", "终焉镰影", "Reaper's Edge",
            "己方对生命值低于 50% 的敌方造成的直接伤害 +35%；当敌方护盾为 0 且生命值跌破 20% 时，立刻斩杀敌方（每场限 1 次）。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.20,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_p_reapers_edge"), AccentColor: "#C084FC",
            IsOpponentCombatEligible: true, TriggerPriority: HextechTriggerPriority.High),

        new("hex_p_prism_refraction", HextechTier.Prismatic, "棱彩", "棱镜折射", "Prism Refraction",
            "每当敌方对你施加灼烧或剧毒时，将本次施加层数的 50% 折射回敌方自身（向下取整，最低 1 层）；每当敌方对你施加冰冻或减速时，将等时长的该控制折射给敌方随机 1 件物品（伤害折射与控制折射各自每 1 秒最多触发 1 次；折射效果不会触发二次折射）。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.20,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_p_prism_refraction"), AccentColor: "#C084FC",
            IsOpponentCombatEligible: true, TriggerPriority: HextechTriggerPriority.High),

        new("hex_p_reverse_hourglass", HextechTier.Prismatic, "棱彩", "逆流沙漏", "Reverse Hourglass",
            "开战时，己方全部物品立刻获得 30% 初始冷却进度；每当己方物品暴击时，使敌方当前剩余冷却最短的 1 件物品冷却进度倒退 0.5 秒（每 0.5 秒最多触发 1 次）。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.20,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_p_reverse_hourglass"), AccentColor: "#C084FC",
            IsOpponentCombatEligible: true, TriggerPriority: HextechTriggerPriority.High),

        new("hex_p_sky_forge", HextechTier.Prismatic, "棱彩", "天穹锻炉", "Sky Forge",
            "战前盘面每有 1 件钻石或传奇物品，己方全物品伤害、护盾、灼烧、剧毒与治疗 +10%（上限 +50%）；战斗中己方每累计触发 5 次物品，使盘面随机 1 件未达钻石阶的物品本场战斗临时升 1 阶（最高升至钻石，每场最多 3 次，每 0.5 秒最多触发 1 次）。",
            ConflictGroup: null, ScoreMultiplierDelta: 0.20,
            BaseVisualTemplateId: ComputeVirtualGuidString("hex_p_sky_forge"), AccentColor: "#C084FC",
            IsOpponentCombatEligible: true, TriggerPriority: HextechTriggerPriority.Low),
    ];

    public static IReadOnlyDictionary<string, HextechAugmentMetadata> ById { get; } =
        All.ToDictionary(x => x.Id, StringComparer.OrdinalIgnoreCase);

    private static readonly IReadOnlyDictionary<string, BazaarCore.Mods.CustomCardVisualBinding> _visualBindingsByCustomId =
        All.ToDictionary(x => x.VisualBindingId, BuildVisualBindingCore, StringComparer.OrdinalIgnoreCase);

    private static readonly IReadOnlyDictionary<string, CardTemplate> _virtualTemplatesByCustomId =
        All.ToDictionary(x => x.VisualBindingId, CreateVirtualSkillTemplateCore, StringComparer.OrdinalIgnoreCase);

    /// <summary>返回所有系统海克斯的模板级视觉绑定字典（键为 "sys_hextech:<id>"，自动附带已注册的独立 PNG 图标 SHA-256）。</summary>
    public static IReadOnlyDictionary<string, BazaarCore.Mods.CustomCardVisualBinding> AllVisualBindingsByCustomId
    {
        get
        {
            var shaMap = _iconSha256ByAugmentId;
            if (shaMap.Count == 0)
                return _visualBindingsByCustomId;
            var result = new Dictionary<string, BazaarCore.Mods.CustomCardVisualBinding>(
                _visualBindingsByCustomId.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var kv in _visualBindingsByCustomId)
                result[kv.Key] = AttachIconShaIfPresent(kv.Value, shaMap);
            return result;
        }
    }

    private static BazaarCore.Mods.CustomCardVisualBinding AttachIconShaIfPresent(
        BazaarCore.Mods.CustomCardVisualBinding srcBinding,
        IReadOnlyDictionary<string, string> shaMap)
    {
        if (!TryParseAugmentIdFromCustomCardId(srcBinding.CustomTemplateId, out string augId))
            return srcBinding;
        if (!shaMap.TryGetValue(augId, out string? sha) || string.IsNullOrWhiteSpace(sha))
            return srcBinding;
        if (string.Equals(srcBinding.CustomArtSha256, sha, StringComparison.OrdinalIgnoreCase))
            return srcBinding;
        return new BazaarCore.Mods.CustomCardVisualBinding
        {
            InstanceId = srcBinding.InstanceId,
            CustomTemplateId = srcBinding.CustomTemplateId,
            ModId = srcBinding.ModId,
            StandaloneTemplateId = srcBinding.StandaloneTemplateId,
            BaseVisualTemplateId = srcBinding.BaseVisualTemplateId,
            CardType = srcBinding.CardType,
            Size = srcBinding.Size,
            TitleZh = srcBinding.TitleZh,
            TitleEn = srcBinding.TitleEn,
            DescZh = srcBinding.DescZh,
            DescEn = srcBinding.DescEn,
            ActiveTooltipsZh = srcBinding.ActiveTooltipsZh,
            PassiveTooltipsZh = srcBinding.PassiveTooltipsZh,
            PassiveTooltipsEn = srcBinding.PassiveTooltipsEn,
            EnchantTooltipsZh = srcBinding.EnchantTooltipsZh,
            CustomArtFile = $"hextech_icons/{augId}.png",
            CustomArtSha256 = sha,
            Tags = srcBinding.Tags,
            AccentColor = srcBinding.AccentColor,
            IsCustomBorrowShell = false,
            VisualTarget = srcBinding.VisualTarget
        };
    }

    /// <summary>尝试从 CustomCardId（"sys_hextech:<id>"）解析出海克斯 ID。</summary>
    public static bool TryParseAugmentIdFromCustomCardId(string? customCardId, out string augmentId)
    {
        if (!string.IsNullOrWhiteSpace(customCardId) &&
            customCardId.StartsWith(VisualBindingPrefix, StringComparison.OrdinalIgnoreCase))
        {
            string parsed = customCardId.Substring(VisualBindingPrefix.Length).Trim();
            if (ById.ContainsKey(parsed))
            {
                augmentId = ById[parsed].Id;
                return true;
            }
        }
        augmentId = string.Empty;
        return false;
    }

    /// <summary>按海克斯 ID 或 "sys_hextech:<id>" 检索元数据。</summary>
    public static HextechAugmentMetadata? TryGet(string? idOrCustomId)
    {
        if (string.IsNullOrWhiteSpace(idOrCustomId))
            return null;
        string trimmed = idOrCustomId.Trim();
        if (trimmed.StartsWith(VisualBindingPrefix, StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed.Substring(VisualBindingPrefix.Length).Trim();
        return ById.TryGetValue(trimmed, out var meta) ? meta : null;
    }

    /// <summary>
    /// 根据 CustomCardId（"sys_hextech:&lt;id&gt;"）解析该海克斯的权威唯一白名单 Wire 模板 GUID。
    /// 供 RunSnapshotSerializer（老存档自动迁移自愈）、RunEngine、ShopEngine 统一调用，确保任何新旧存档下每枚海克斯均持有唯一 TemplateId。
    /// </summary>
    public static bool TryResolveCanonicalWireTemplateGuid(string? customCardId, out Guid wireTemplateId)
    {
        if (TryParseAugmentIdFromCustomCardId(customCardId, out string augmentId) &&
            ById.TryGetValue(augmentId, out var meta) &&
            Guid.TryParse(meta.BaseVisualTemplateId, out var parsed) &&
            parsed != Guid.Empty)
        {
            wireTemplateId = parsed;
            return true;
        }
        wireTemplateId = Guid.Empty;
        return false;
    }

    /// <summary>解析指定 "sys_hextech:<id>" 的视觉绑定（可选绑定到特定 InstanceId）。</summary>
    public static bool TryResolveVisualBinding(
        string? customId,
        out BazaarCore.Mods.CustomCardVisualBinding? binding,
        string? instanceId = null)
    {
        binding = null;
        if (string.IsNullOrWhiteSpace(customId))
            return false;
        if (!_visualBindingsByCustomId.TryGetValue(customId.Trim(), out var tplBinding))
            return false;
        var enriched = AttachIconShaIfPresent(tplBinding, _iconSha256ByAugmentId);
        binding = string.IsNullOrWhiteSpace(instanceId)
            ? enriched
            : enriched.BindToInstance(instanceId);
        return true;
    }

    /// <summary>获取零副作用的海克斯虚拟 Skill 模板（空 Abilities/Auras，防止 CombatSimulator/OutOfCombatController 误触发底板原版技能）。</summary>
    public static CardTemplate? TryGetVirtualSkillTemplate(string? idOrCustomId)
    {
        var meta = TryGet(idOrCustomId);
        if (meta == null) return null;
        return _virtualTemplatesByCustomId.TryGetValue(meta.VisualBindingId, out var tpl) ? tpl : null;
    }

    /// <summary>判断指定天数是否到达海克斯强化三选一触发节点（Day 1 / Day 4 / Day 7，及无尽 Day 15/20/25/30... 每 5 天追加）。</summary>
    public static int ResolveStageForDay(int day, bool allowEndlessExtraStages = false)
    {
        if (day == 1) return 1;
        if (day == 4) return 2;
        if (day == 7) return 3;
        if (allowEndlessExtraStages && day >= 15 && day % 5 == 0)
            return 3 + ((day - 10) / 5); // Day 15 -> Stage 4(常规), Day 20 -> Stage 5(大里程碑), Day 25 -> Stage 6(常规)...
        return 0;
    }

    /// <summary>
    /// 按阶段抽定本轮 3 张同品阶海克斯的品阶（白银永不退场、无尽每 10 天大里程碑、不做防脸黑）：
    /// - Stage 1 (Day 1): 65% 白银 / 30% 黄金 / 5% 棱彩
    /// - Stage 2 (Day 4): 40% 白银 / 48% 黄金 / 12% 棱彩
    /// - Stage 3 (Day 7): 25% 白银 / 55% 黄金 / 20% 棱彩
    /// - 无尽常规节点 (Stage 4/6/8... = Day 15/25/35...): 30% 白银 / 52% 黄金 / 18% 棱彩
    /// - 无尽大里程碑 (Stage 5/7/9... = Day 20/30/40...): 15% 白银 / 55% 黄金 / 30% 棱彩
    /// </summary>
    public static HextechTier RollTierForStage(int stage, Random rng)
    {
        double roll = rng.NextDouble();
        if (stage <= 1)
            return roll < 0.65 ? HextechTier.Silver : (roll < 0.95 ? HextechTier.Gold : HextechTier.Prismatic);
        if (stage == 2)
            return roll < 0.40 ? HextechTier.Silver : (roll < 0.88 ? HextechTier.Gold : HextechTier.Prismatic);
        if (stage == 3)
            return roll < 0.25 ? HextechTier.Silver : (roll < 0.80 ? HextechTier.Gold : HextechTier.Prismatic);
        // stage >= 4: 奇数 stage (5, 7, 9...) 对应 Day 20, 30, 40... 每 10 天大里程碑
        bool isMajorMilestone = (stage % 2 == 1);
        if (isMajorMilestone)
            return roll < 0.15 ? HextechTier.Silver : (roll < 0.70 ? HextechTier.Gold : HextechTier.Prismatic);
        return roll < 0.30 ? HextechTier.Silver : (roll < 0.82 ? HextechTier.Gold : HextechTier.Prismatic);
    }

    /// <summary>
    /// 抽取 3 枚海克斯候选：自动排除已持有海克斯及其冲突组，刷新时尽量避开上一轮已展示的 3 张。
    /// 若本品阶剩余不足 3 枚，自动跨相近品阶补足，确保稳定三选一。
    /// </summary>
    public static List<HextechAugmentMetadata> RollOffer(
        int stage,
        IReadOnlyCollection<string>? alreadyChosenIds,
        IReadOnlyCollection<string>? excludeCurrentOfferIds,
        Random rng,
        HextechTier? forcedTier = null,
        int count = 3)
    {
        var chosenSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var usedGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (alreadyChosenIds != null)
        {
            foreach (var cid in alreadyChosenIds)
            {
                var m = TryGet(cid);
                if (m == null) continue;
                chosenSet.Add(m.Id);
                if (!string.IsNullOrWhiteSpace(m.ConflictGroup))
                    usedGroups.Add(m.ConflictGroup!);
            }
        }

        var prevOffer = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (excludeCurrentOfferIds != null)
        {
            foreach (var pid in excludeCurrentOfferIds)
            {
                if (!string.IsNullOrWhiteSpace(pid))
                    prevOffer.Add(pid.Trim());
            }
        }

        var targetTier = forcedTier ?? RollTierForStage(stage, rng);
        bool IsEligible(HextechAugmentMetadata m)
            => !chosenSet.Contains(m.Id)
            && (string.IsNullOrWhiteSpace(m.ConflictGroup) || !usedGroups.Contains(m.ConflictGroup!));

        var picked = new List<HextechAugmentMetadata>(count);
        var pickedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pickedGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void FillFromPool(IEnumerable<HextechAugmentMetadata> pool, bool avoidPrevOffer)
        {
            if (picked.Count >= count) return;
            var candidates = pool
                .Where(m => IsEligible(m)
                    && !pickedIds.Contains(m.Id)
                    && (string.IsNullOrWhiteSpace(m.ConflictGroup) || !pickedGroups.Contains(m.ConflictGroup!))
                    && (!avoidPrevOffer || !prevOffer.Contains(m.Id)))
                .ToList();

            while (candidates.Count > 0 && picked.Count < count)
            {
                int idx = rng.Next(candidates.Count);
                var chosen = candidates[idx];
                candidates.RemoveAt(idx);
                if (!pickedIds.Add(chosen.Id)) continue;
                if (!string.IsNullOrWhiteSpace(chosen.ConflictGroup))
                {
                    pickedGroups.Add(chosen.ConflictGroup!);
                    candidates.RemoveAll(c => string.Equals(c.ConflictGroup, chosen.ConflictGroup, StringComparison.OrdinalIgnoreCase));
                }
                picked.Add(chosen);
            }
        }

        // 1. 优先同阶且不重复上次展示
        FillFromPool(All.Where(m => m.Tier == targetTier), avoidPrevOffer: true);
        // 2. 若刷新后同阶不足，允许回退到同阶上次展示过的（只要未选）
        FillFromPool(All.Where(m => m.Tier == targetTier), avoidPrevOffer: false);
        // 3. 仍不足则按临近品阶补足
        HextechTier[] fallbackOrder = targetTier switch
        {
            HextechTier.Silver => [HextechTier.Gold, HextechTier.Prismatic],
            HextechTier.Gold => [HextechTier.Prismatic, HextechTier.Silver],
            _ => [HextechTier.Gold, HextechTier.Silver]
        };
        foreach (var ft in fallbackOrder)
            FillFromPool(All.Where(m => m.Tier == ft), avoidPrevOffer: true);
        foreach (var ft in fallbackOrder)
            FillFromPool(All.Where(m => m.Tier == ft), avoidPrevOffer: false);

        return picked;
    }

    /// <summary>将玩家已激活的全部海克斯聚合为统一数值摘要。</summary>
    public static HextechActiveSummary ResolveSummary(IEnumerable<string>? activeHextechIds)
    {
        if (activeHextechIds == null)
            return HextechActiveSummary.Empty;

        double shopPriceMult = 1.0;
        int shopRerollDelta = 0;
        bool freeFirstReroll = false;
        double shopHighTierBonus = 0.0;
        int lootBonusChoices = 0;
        int lootTierBonus = 0;
        double eventWeightMult = 1.0;
        double shopEnchantChance = 0.0;
        int extraEnchSlots = 0;
        bool oppBonusEnch = false;
        int extraCrossHeroShop = 0;
        int combatWinGold = 0;

        double cdrPct = 0.0;
        int minCdFloor = 1000;
        double dmgDotMult = 1.0;
        double selfHpMult = 1.0;
        double symHpMult = 1.0;
        double shieldRegenMult = 1.0;
        int bonusCrit = 0;
        int? critOverride = null;
        int bonusMulticast = 0;
        int sandstormOffset = 0;
        int freezeInterval = 0;
        int freezeDuration = 0;
        int selfPeriodicChargeMs = 0;
        int selfPeriodicChargeInterval = 0;
        int symPeriodicChargeMs = 0;
        int symPeriodicChargeInterval = 0;
        double scoreDelta = 0.0;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool any = false;
        foreach (var rawId in activeHextechIds)
        {
            var m = TryGet(rawId);
            if (m == null || !seen.Add(m.Id))
                continue;
            any = true;

            shopPriceMult *= m.ShopPriceMultiplier;
            shopRerollDelta += m.ShopRerollCostDelta;
            if (m.FreeFirstShopReroll) freeFirstReroll = true;
            shopHighTierBonus += m.ShopHighTierBonusPct;
            lootBonusChoices += m.MonsterLootBonusChoices;
            lootTierBonus += m.MonsterLootTierBonus;
            eventWeightMult *= m.EventAndPedestalWeightMultiplier;
            shopEnchantChance = Math.Max(shopEnchantChance, m.ShopEnchantChance);
            extraEnchSlots += m.ExtraEnchantmentSlots;
            if (m.OpponentRandomBonusEnchantment) oppBonusEnch = true;
            extraCrossHeroShop += m.ExtraCrossHeroShopItems;
            combatWinGold += m.CombatWinBonusGold;

            cdrPct += m.CooldownReductionPct;
            minCdFloor = Math.Min(minCdFloor, m.MinCooldownFloorMs);
            dmgDotMult *= m.DamageAndDotMultiplier;
            if (m.SymmetricHealthMultiplier)
                symHpMult *= m.HealthMultiplier;
            else
                selfHpMult *= m.HealthMultiplier;
            shieldRegenMult *= m.ShieldAndRegenMultiplier;
            bonusCrit += m.BonusCritChance;
            if (m.CritPercentMultiplierOverride.HasValue)
                critOverride = critOverride.HasValue ? Math.Max(critOverride.Value, m.CritPercentMultiplierOverride.Value) : m.CritPercentMultiplierOverride.Value;
            bonusMulticast = Math.Min(2, bonusMulticast + m.BonusMulticast);
            sandstormOffset += m.SandstormOffsetMs;
            if (m.PeriodicFreezeIntervalMs > 0 && m.PeriodicFreezeDurationMs > 0)
            {
                freezeInterval = freezeInterval > 0 ? Math.Min(freezeInterval, m.PeriodicFreezeIntervalMs) : m.PeriodicFreezeIntervalMs;
                freezeDuration = Math.Max(freezeDuration, m.PeriodicFreezeDurationMs);
            }
            if (m.PeriodicAllItemsChargeMs > 0 && m.PeriodicChargeIntervalMs > 0)
            {
                if (m.SymmetricPeriodicCharge)
                {
                    symPeriodicChargeMs += m.PeriodicAllItemsChargeMs;
                    symPeriodicChargeInterval = symPeriodicChargeInterval > 0
                        ? Math.Min(symPeriodicChargeInterval, m.PeriodicChargeIntervalMs)
                        : m.PeriodicChargeIntervalMs;
                }
                else
                {
                    selfPeriodicChargeMs += m.PeriodicAllItemsChargeMs;
                    selfPeriodicChargeInterval = selfPeriodicChargeInterval > 0
                        ? Math.Min(selfPeriodicChargeInterval, m.PeriodicChargeIntervalMs)
                        : m.PeriodicChargeIntervalMs;
                }
            }
            scoreDelta += m.ScoreMultiplierDelta;
        }

        if (!any) return HextechActiveSummary.Empty;

        double clampedSelfHp = Math.Clamp(selfHpMult, 0.25, 10.0);
        double clampedSymHp = Math.Clamp(symHpMult, 0.25, 10.0);
        int combinedChargeMs = Math.Clamp(selfPeriodicChargeMs + symPeriodicChargeMs, 0, 2000);
        int combinedChargeInterval = (selfPeriodicChargeInterval > 0 && symPeriodicChargeInterval > 0)
            ? Math.Min(selfPeriodicChargeInterval, symPeriodicChargeInterval)
            : (selfPeriodicChargeInterval > 0 ? selfPeriodicChargeInterval : symPeriodicChargeInterval);

        bool hasQuestMaster = seen.Contains(QuestMasterId);
        bool hasBulkWholesale = seen.Contains(BulkWholesaleId);

        return new HextechActiveSummary
        {
            ShopPriceMultiplier = Math.Clamp(shopPriceMult, 0.25, 2.0),
            ShopRerollCostDelta = Math.Clamp(shopRerollDelta, -5, 5),
            FreeFirstShopReroll = freeFirstReroll,
            ShopHighTierBonusPct = Math.Clamp(shopHighTierBonus, 0.0, 100.0),
            MonsterLootBonusChoices = Math.Clamp(lootBonusChoices, 0, 5),
            MonsterLootTierBonus = Math.Clamp(lootTierBonus, 0, 3),
            EventAndPedestalWeightMultiplier = Math.Clamp(eventWeightMult, 0.25, 10.0),
            ShopEnchantChance = Math.Clamp(shopEnchantChance, 0.0, 1.0),
            ExtraEnchantmentSlots = Math.Clamp(extraEnchSlots, 0, 2),
            OpponentRandomBonusEnchantment = oppBonusEnch,
            ExtraCrossHeroShopItems = Math.Clamp(extraCrossHeroShop, 0, 4),
            CombatWinBonusGold = Math.Clamp(combatWinGold, 0, 100),
            CooldownReductionPct = Math.Clamp(cdrPct, 0.0, 0.70),
            MinCooldownFloorMs = Math.Clamp(minCdFloor, 500, 1000),
            DamageAndDotMultiplier = Math.Clamp(dmgDotMult, 0.25, 10.0),
            SelfHealthMultiplier = clampedSelfHp,
            SymmetricHealthMultiplier = clampedSymHp,
            HealthMultiplier = Math.Clamp(clampedSelfHp * clampedSymHp, 0.25, 10.0),
            ShieldAndRegenMultiplier = Math.Clamp(shieldRegenMult, 0.25, 10.0),
            BonusCritChance = Math.Clamp(bonusCrit, 0, 150),
            CritPercentMultiplierOverride = critOverride,
            BonusMulticast = Math.Clamp(bonusMulticast, 0, 2),
            SandstormOffsetMs = Math.Clamp(sandstormOffset, -20000, 30000),
            PeriodicFreezeIntervalMs = freezeInterval,
            PeriodicFreezeDurationMs = freezeDuration,
            SelfPeriodicAllItemsChargeMs = Math.Clamp(selfPeriodicChargeMs, 0, 2000),
            SelfPeriodicChargeIntervalMs = selfPeriodicChargeInterval,
            SymmetricPeriodicAllItemsChargeMs = Math.Clamp(symPeriodicChargeMs, 0, 2000),
            SymmetricPeriodicChargeIntervalMs = symPeriodicChargeInterval,
            PeriodicAllItemsChargeMs = combinedChargeMs,
            PeriodicChargeIntervalMs = combinedChargeInterval,
            ScoreMultiplierDelta = Math.Round(scoreDelta, 2),
            HasQuestMaster = hasQuestMaster,
            HasBulkWholesale = hasBulkWholesale,
            BulkWholesaleChance = hasBulkWholesale ? BulkWholesaleChance : 0.0,
            BulkWholesaleDailyLimit = hasBulkWholesale ? BulkWholesaleDailyLimit : 0,
            ActiveIds = seen
        };
    }

    /// <summary>
    /// 判定当前商店购卡是否满足「大宗批发（hex_p_bulk_wholesale）」的触发前置条件：
    /// 持有该海克斯、当日已触发次数严格小于 <see cref="BulkWholesaleDailyLimit"/>、且背包存在足够空间（满包不触发且不扣次）。
    /// </summary>
    public static bool CanTriggerBulkWholesale(
        IEnumerable<string>? activeHextechIds,
        int triggeredTodayCount,
        bool hasStashSpace)
    {
        if (!hasStashSpace || triggeredTodayCount >= BulkWholesaleDailyLimit || activeHextechIds == null)
            return false;
        foreach (string? rawId in activeHextechIds)
        {
            if (string.IsNullOrWhiteSpace(rawId)) continue;
            string trimmed = rawId.Trim();
            if (string.Equals(trimmed, BulkWholesaleId, StringComparison.OrdinalIgnoreCase))
                return true;
            if (TryParseAugmentIdFromCustomCardId(trimmed, out string parsed)
                && string.Equals(parsed, BulkWholesaleId, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>
    /// 在满足前置条件时按 <see cref="BulkWholesaleChance"/>（35%）掷骰判定「大宗批发」本次是否触发。
    /// 满包或已达每日上限时直接返回 false 且绝不消费随机数或扣减次数。
    /// </summary>
    public static bool TryRollBulkWholesaleTrigger(
        IEnumerable<string>? activeHextechIds,
        int triggeredTodayCount,
        bool hasStashSpace,
        Random rng)
    {
        ArgumentNullException.ThrowIfNull(rng);
        if (!CanTriggerBulkWholesale(activeHextechIds, triggeredTodayCount, hasStashSpace))
            return false;
        return rng.NextDouble() < BulkWholesaleChance;
    }

    /// <summary>计算当前对局允许的单件物品最大非 Tiny 附魔槽数（基础 1；启用万物附魔时取 AllEnchantedMaxSlots [1..5]（默认 2），再叠加棱彩军械库等海克斯加槽，封顶 HardMaxEnchantmentSlots）。</summary>
    public static int ComputeMaxEnchantmentSlots(CustomRunRuleSet? rules, IReadOnlyCollection<string>? activeHextechIds)
    {
        if (rules?.CanonicalPrimaryMode == ESpecialModeId.MultiEnchant)
            return Runtime.CardInstance.UnlimitedEnchantmentSlots;
        int slots = rules?.HasMutator(MutatorCatalog.AllEnchanted) == true
            ? Math.Clamp(rules.AllEnchantedMaxSlots, CustomRunRuleSet.MinAllEnchantedMaxSlots, CustomRunRuleSet.MaxAllEnchantedMaxSlots)
            : 1;
        if (activeHextechIds is { Count: > 0 })
            slots += ResolveSummary(activeHextechIds).ExtraEnchantmentSlots;
        return Math.Clamp(slots, 1, Runtime.CardInstance.HardMaxEnchantmentSlots);
    }

    /// <summary>从玩家/幽灵技能列表中的虚拟海克斯技能（"sys_hextech:&lt;id&gt;"）提取去重后的激活海克斯 ID 列表。</summary>
    public static List<string> ExtractActiveIdsFromSkills(IEnumerable<BazaarCore.Runtime.CardInstance>? skills)
    {
        var result = new List<string>();
        if (skills == null) return result;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var sk in skills)
        {
            string? tplId = sk?.Template?.Id;
            if (TryParseAugmentIdFromCustomCardId(tplId, out string hexId) && seen.Add(hexId))
                result.Add(hexId);
        }
        return result;
    }

    private static BazaarCore.Mods.CustomCardVisualBinding BuildVisualBindingCore(HextechAugmentMetadata meta) => new()
    {
        CustomTemplateId = meta.VisualBindingId,
        ModId = VisualModId,
        StandaloneTemplateId = meta.StandaloneTemplateId,
        BaseVisualTemplateId = meta.StandaloneTemplateId,
        CardType = "Skill",
        Size = "Small",
        TitleZh = $"【{meta.TierZh}海克斯】{meta.NameZh}",
        TitleEn = $"[{meta.Tier}] {meta.NameEn}",
        DescZh = meta.DescZh,
        DescEn = meta.DescZh,
        PassiveTooltipsZh = new List<string> { meta.DescZh },
        PassiveTooltipsEn = new List<string> { meta.DescZh },
        Tags = new List<string> { "Hextech", meta.Tier.ToString() },
        AccentColor = meta.AccentColor,
        IsCustomBorrowShell = false,
        VisualTarget = "SkillIcon"
    };

    private static CardTemplate CreateVirtualSkillTemplateCore(HextechAugmentMetadata meta)
    {
        string startTier = meta.Tier switch
        {
            HextechTier.Silver => "Silver",
            HextechTier.Gold => "Gold",
            _ => "Diamond"
        };
        var tiers = new Dictionary<string, TierData>(StringComparer.OrdinalIgnoreCase)
        {
            ["Bronze"] = new TierData(),
            ["Silver"] = new TierData(),
            ["Gold"] = new TierData(),
            ["Diamond"] = new TierData(),
            ["Legendary"] = new TierData()
        };
        return new CardTemplate
        {
            TypeDiscriminator = "TCardSkill",
            Id = meta.VisualBindingId,
            Type = "Skill",
            Size = "Small",
            StartingTier = startTier,
            InternalName = $"[Hextech:{meta.Tier}] {meta.NameEn}",
            InternalDescription = meta.DescZh,
            Heroes = new List<string> { HeroNames.Common },
            Tags = new List<string> { "Hextech", meta.Tier.ToString() },
            ArtKey = StandaloneCardIdentity.ResolveNeutralArtKey("Skill", "Small"),
            AudioKey = "Invalid",
            SpawningEligibility = "GuidOnly",
            IsCustomModCard = true,
            CustomModOrigin = VisualModId,
            Tiers = tiers,
            Localization = new LocalizationBlock
            {
                Title = new LocalizedText { Text = $"【{meta.TierZh}海克斯】{meta.NameZh}" },
                Description = new LocalizedText { Text = meta.DescZh },
                Tooltips = new List<TooltipEntry>
                {
                    new() { Content = new LocalizedText { Text = meta.DescZh }, TooltipType = "Passive" }
                }
            }
        };
    }
}
