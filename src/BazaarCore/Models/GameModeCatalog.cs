using System;
using System.Collections.Generic;
using System.Linq;

namespace BazaarCore.Models;

/// <summary>
/// 第 1 层核心主模式元数据描述（Phase 0 三层模式架构单一权威注册表）。
/// 统一收口分区键、排行榜键、无尽延展开关白名单、预设白名单、锦标赛兼容与中文展示名，
/// 彻底消除 CustomRuleModels / PvpGhostPool / Persistence / GameServerEndpoints / LeaderboardEndpoints / SocialEndpoints 六处散装 switch。
/// </summary>
public sealed record ModeDescriptor(
    ESpecialModeId ModeId,
    string PartitionKey,
    string LeaderboardKey,
    string NameZh,
    string DescZh,
    bool AllowsEndless,
    bool AllowsPresets,
    bool SupportsTournament,
    bool IsImplementedInGameplay = true,
    bool IsLegacyAlias = false);

/// <summary>
/// 三层模式架构（第 1 层核心主模式 × 第 2 层无尽独立开关 × 第 3 层开局预设/词条 + 旁路纯视觉 Mod）单一权威目录。
/// </summary>
public static class GameModeCatalog
{
    public static readonly IReadOnlyList<ModeDescriptor> All = new[]
    {
        new ModeDescriptor(
            ESpecialModeId.Standard,
            PartitionKey: "standard",
            LeaderboardKey: "standard",
            NameZh: "标准经典",
            DescZh: "1:1 原版核心平衡规则",
            AllowsEndless: true,
            AllowsPresets: true,
            SupportsTournament: true,
            IsImplementedInGameplay: true),
        new ModeDescriptor(
            ESpecialModeId.EndlessTower,
            PartitionKey: "endless_tower",
            LeaderboardKey: "endless_tower",
            NameZh: "无尽爬塔（兼容别名）",
            DescZh: "已升格为第 2 层无尽独立开关（等价于标准经典 + 无尽）",
            AllowsEndless: true,
            AllowsPresets: true,
            SupportsTournament: true,
            IsImplementedInGameplay: true,
            IsLegacyAlias: true),
        new ModeDescriptor(
            ESpecialModeId.HextechAugments,
            PartitionKey: "hextech",
            LeaderboardKey: "hextech",
            NameZh: "海克斯强化",
            DescZh: "固定节点三选一银/金/棱彩海克斯强化",
            AllowsEndless: true,
            AllowsPresets: true,
            SupportsTournament: true,
            IsImplementedInGameplay: true),
        new ModeDescriptor(
            ESpecialModeId.CrossHeroMayhem,
            PartitionKey: "cross_hero",
            LeaderboardKey: "cross_hero",
            NameZh: "跨职业大乱斗",
            DescZh: "全英雄跨界混池构筑",
            AllowsEndless: true,
            AllowsPresets: true,
            SupportsTournament: true,
            IsImplementedInGameplay: true),
        new ModeDescriptor(
            ESpecialModeId.BossRush,
            PartitionKey: "boss_rush",
            LeaderboardKey: "boss_rush",
            NameZh: "Boss 车轮战",
            DescZh: "10 波传奇首领连战（可勾选无尽延展）",
            AllowsEndless: true,
            AllowsPresets: true,
            SupportsTournament: false,
            IsImplementedInGameplay: true),
        new ModeDescriptor(
            ESpecialModeId.DailyChallenge,
            PartitionKey: "daily",
            LeaderboardKey: "daily",
            NameZh: "每日同种子",
            DescZh: "全服每日固定种子与配方冲榜",
            AllowsEndless: false,
            AllowsPresets: false,
            SupportsTournament: false,
            IsImplementedInGameplay: true),
        new ModeDescriptor(
            ESpecialModeId.SandboxLab,
            PartitionKey: "none",
            LeaderboardKey: "none",
            NameZh: "沙盒实验室",
            DescZh: "无限刷新与自由测试环境（不入池不上榜）",
            AllowsEndless: false,
            AllowsPresets: true,
            SupportsTournament: false,
            IsImplementedInGameplay: true),
        new ModeDescriptor(
            ESpecialModeId.MutatorChallenge,
            PartitionKey: "mutator",
            LeaderboardKey: "mutator",
            NameZh: "肉鸽词条挑战（兼容别名）",
            DescZh: "已并入第 3 层词条预设，保留历史榜单与存档兼容",
            AllowsEndless: true,
            AllowsPresets: true,
            SupportsTournament: true,
            IsImplementedInGameplay: true,
            IsLegacyAlias: true),
        // Phase 1A / 1B / 2 四大新模式注册表预留（Phase 0 建立目录与分区契约）
        new ModeDescriptor(
            ESpecialModeId.RandomTags,
            PartitionKey: "random_tags",
            LeaderboardKey: "random_tags",
            NameZh: "随机物品类型",
            DescZh: "保留物品原版标签，每局额外随机追加 1–3 个玩法类型标签（19 种等权）",
            AllowsEndless: true,
            AllowsPresets: true,
            SupportsTournament: true,
            IsImplementedInGameplay: true),
        new ModeDescriptor(
            ESpecialModeId.RandomSize,
            PartitionKey: "random_size",
            LeaderboardKey: "random_size",
            NameZh: "物品大小随机",
            DescZh: "每局按确定性种子重随所有物品尺寸（保留原价）",
            AllowsEndless: true,
            AllowsPresets: true,
            SupportsTournament: true,
            IsImplementedInGameplay: true),
        new ModeDescriptor(
            ESpecialModeId.AllMini,
            PartitionKey: "all_mini",
            LeaderboardKey: "all_mini",
            NameZh: "全员迷你",
            DescZh: "全物品迷你缩格 + 对手同步强化（支持降 1 阶 / 全 1 格）",
            AllowsEndless: true,
            AllowsPresets: true,
            SupportsTournament: true,
            IsImplementedInGameplay: true),
        new ModeDescriptor(
            ESpecialModeId.MultiEnchant,
            PartitionKey: "multi_enchant",
            LeaderboardKey: "multi_enchant",
            NameZh: "完全体多重附魔",
            DescZh: "每件物品可无限叠加不同附魔（同种不重复），局外与战中附魔互不顶掉",
            AllowsEndless: true,
            AllowsPresets: true,
            SupportsTournament: true,
            IsImplementedInGameplay: true),
    };

    private static readonly Dictionary<ESpecialModeId, ModeDescriptor> ById =
        All.ToDictionary(d => d.ModeId);

    /// <summary>第 1 层单选互斥主模式列表（不含已升格/合并的历史兼容别名）。</summary>
    public static readonly IReadOnlyList<ModeDescriptor> Layer1PrimaryModes =
        All.Where(d => !d.IsLegacyAlias).ToArray();

    /// <summary>已实装且展示在第 1 层单选栏的全部 10 个核心主模式。</summary>
    public static readonly IReadOnlyList<ModeDescriptor> ImplementedLayer1Modes =
        All.Where(d => !d.IsLegacyAlias && d.IsImplementedInGameplay).ToArray();

    /// <summary>
    /// 面向玩家界面（PC F8 / 安卓控制台）区块 1「核心玩法（单选）」的权威 10 选 1 展示顺序（2 行 × 5 列平铺，绝不折叠隐藏，不含历史别名，不含镜像开关）。
    /// </summary>
    private static readonly ESpecialModeId[] SelectablePrimaryModeOrder =
    {
        // 第一行：高频核心玩法
        ESpecialModeId.Standard,
        ESpecialModeId.HextechAugments,
        ESpecialModeId.CrossHeroMayhem,
        ESpecialModeId.BossRush,
        ESpecialModeId.SandboxLab,
        // 第二行：特色娱乐与挑战玩法
        ESpecialModeId.AllMini,
        ESpecialModeId.MultiEnchant,
        ESpecialModeId.RandomTags,
        ESpecialModeId.RandomSize,
        ESpecialModeId.DailyChallenge,
    };

    /// <summary>双端 UI 区块 1「核心玩法（单选）」10 个可选项权威列表（按 2×5 平铺顺序排列）。</summary>
    public static readonly IReadOnlyList<ModeDescriptor> SelectablePrimaryModes =
        SelectablePrimaryModeOrder.Select(id => ById[id]).ToArray();

    /// <summary>主大厅快捷直达栏精选 5 个高频核心玩法。</summary>
    public static readonly IReadOnlyList<ModeDescriptor> FeaturedLobbyModes =
        SelectablePrimaryModeOrder.Take(5).Select(id => ById[id]).ToArray();

    /// <summary>3D 技能盘舒适清晰可视上限（保持原版 4×5 原寸清晰，不压缩成蚂蚁点；超出部分由 +N 总览面板查看）。</summary>
    public const int SkillBoardVisibleCap = 40;

    /// <summary>局内显示「全部技能」快捷入口按钮的技能数阈值（>= 12 显示紧凑入口，> 40 升级为醒目 +N 徽章）。</summary>
    public const int SkillOverviewQuickEntryThreshold = 12;

    public static ModeDescriptor Get(ESpecialModeId modeId)
        => ById.TryGetValue(modeId, out var d) ? d : ById[ESpecialModeId.Standard];

    public static ESpecialModeId ToCanonicalPrimaryMode(ESpecialModeId modeId)
        => modeId == ESpecialModeId.EndlessTower ? ESpecialModeId.Standard : modeId;

    /// <summary>
    /// 映射到 UI 区块 1「核心玩法（10 选 1）」对应的主模式 ID（将历史别名 EndlessTower 与 MutatorChallenge 统一归位至 Standard）。
    /// </summary>
    public static ESpecialModeId ToUiPrimaryMode(ESpecialModeId modeId)
        => modeId is ESpecialModeId.EndlessTower or ESpecialModeId.MutatorChallenge
            ? ESpecialModeId.Standard
            : modeId;

    /// <summary>指定核心玩法是否支持叠加第 2 层「无尽模式」。</summary>
    public static bool ModeAllowsEndless(ESpecialModeId modeId)
        => Get(ToCanonicalPrimaryMode(modeId)).AllowsEndless;

    /// <summary>按字符串 ID 查询核心玩法是否支持叠加第 2 层「无尽模式」。</summary>
    public static bool ModeAllowsEndless(string? rawModeId)
        => TryParseModeId(rawModeId, out var parsed) ? ModeAllowsEndless(parsed) : true;

    /// <summary>指定核心玩法是否支持叠加第 3 层「自由爽玩调节」（玩法词条与自由微调；每日同种子锁死官方配方不支持）。</summary>
    public static bool ModeAllowsFlavorAdjustments(ESpecialModeId modeId)
        => ToCanonicalPrimaryMode(modeId) != ESpecialModeId.DailyChallenge;

    /// <summary>按字符串 ID 查询核心玩法是否支持叠加第 3 层「自由爽玩调节」。</summary>
    public static bool ModeAllowsFlavorAdjustments(string? rawModeId)
        => TryParseModeId(rawModeId, out var parsed) ? ModeAllowsFlavorAdjustments(parsed) : true;

    /// <summary>
    /// 指定核心玩法是否适用「原版平衡 / 爽玩增强 / 极限肉鸽」三档开局资源节奏预设。
    /// 每日同种子使用固定官方配方，沙盒实验室自带 999 金/无限刷新基础，两者均不套用普通资源节奏预设。
    /// </summary>
    public static bool ModeAllowsResourcePresets(ESpecialModeId modeId)
    {
        var canonical = ToCanonicalPrimaryMode(modeId);
        return canonical != ESpecialModeId.DailyChallenge && canonical != ESpecialModeId.SandboxLab;
    }

    /// <summary>按字符串 ID 查询核心玩法是否适用快捷资源节奏预设。</summary>
    public static bool ModeAllowsResourcePresets(string? rawModeId)
        => TryParseModeId(rawModeId, out var parsed) ? ModeAllowsResourcePresets(parsed) : true;

    /// <summary>返回预设档位的玩家直白中文名。</summary>
    public static string GetPresetNameZh(EGameModePreset preset)
        => preset switch
        {
            EGameModePreset.EnhancedFun => "爽玩增强",
            EGameModePreset.ExtremeRoguelike => "极限肉鸽",
            EGameModePreset.Custom => "自定义调节",
            _ => "原版平衡"
        };

    public static bool TryParseModeId(string? raw, out ESpecialModeId modeId)
    {
        modeId = ESpecialModeId.Standard;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string clean = raw.Trim();
        if (Enum.TryParse<ESpecialModeId>(clean, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed))
        {
            modeId = parsed;
            return true;
        }
        string norm = clean.ToLowerInvariant().Replace("-", "_");
        switch (norm)
        {
            case "standard":
            case "classic":
            case "normal":
            case "ranked":
                modeId = ESpecialModeId.Standard;
                return true;
            case "endless":
            case "endless_tower":
            case "endlesstower":
                modeId = ESpecialModeId.EndlessTower;
                return true;
            case "cross_hero":
            case "cross_hero_mayhem":
            case "crossheromayhem":
            case "crosshero":
                modeId = ESpecialModeId.CrossHeroMayhem;
                return true;
            case "mutator":
            case "mutator_challenge":
            case "mutatorchallenge":
                modeId = ESpecialModeId.MutatorChallenge;
                return true;
            case "daily":
            case "daily_challenge":
            case "dailychallenge":
                modeId = ESpecialModeId.DailyChallenge;
                return true;
            case "boss":
            case "boss_rush":
            case "bossrush":
                modeId = ESpecialModeId.BossRush;
                return true;
            case "sandbox":
            case "sandbox_lab":
            case "sandboxlab":
                modeId = ESpecialModeId.SandboxLab;
                return true;
            case "hextech":
            case "hextech_augments":
            case "hextechaugments":
                modeId = ESpecialModeId.HextechAugments;
                return true;
            case "random_tags":
            case "randomtags":
                modeId = ESpecialModeId.RandomTags;
                return true;
            case "random_size":
            case "randomsize":
                modeId = ESpecialModeId.RandomSize;
                return true;
            case "all_mini":
            case "allmini":
            case "all_mini_1slot":
                modeId = ESpecialModeId.AllMini;
                return true;
            case "multi_enchant":
            case "multienchant":
                modeId = ESpecialModeId.MultiEnchant;
                return true;
            default:
                return false;
        }
    }

    /// <summary>将模式 ID 归一化为权威名称字符串（替代 GameServerEndpoints 散装 switch）。</summary>
    public static string NormalizeModeName(string? raw)
        => TryParseModeId(raw, out var id) ? id.ToString() : nameof(ESpecialModeId.Standard);

    /// <summary>
    /// 按 (Mode, IsEndless) 计算幽灵池基础分区键（不含 Mod 哈希前缀）。
    /// Standard + IsEndless 保持返回 "endless_tower" 以 100% 向后兼容既有无尽镜像池与单测；
    /// 其余主模式开启无尽返回 "{partition}+endless"（如 "hextech+endless" / "boss_rush+endless"）。
    /// </summary>
    public static string ResolveGhostPoolPartition(CustomRunRuleSet? rules)
    {
        if (rules == null)
            return "standard";
        if (rules.IsSandboxRun)
            return "none";

        var primary = rules.CanonicalPrimaryMode;
        bool endless = rules.IsEndlessEnabled;

        if (primary == ESpecialModeId.Standard)
        {
            if (endless)
                return "endless_tower";
            if (!rules.IsCustomPowerModified())
                return "standard";
            return rules.PresetId switch
            {
                EGameModePreset.EnhancedFun => "enhanced",
                EGameModePreset.ExtremeRoguelike => "extreme",
                _ => "custom"
            };
        }

        string basePart = primary == ESpecialModeId.AllMini && rules.AllMiniSizePolicy == EAllMiniSizePolicy.ForceSmall
            ? "all_mini_1slot"
            : Get(primary).PartitionKey;
        if (string.Equals(basePart, "none", StringComparison.OrdinalIgnoreCase))
            return "none";
        return endless ? $"{basePart}+endless" : basePart;
    }

    /// <summary>
    /// 解析幽灵记录的 ModeId 字段（修复 PvpGhostPool 原先漏掉 HextechAugments 的漏洞）。
    /// </summary>
    public static string ResolveGhostRowModeId(CustomRunRuleSet? rules, bool effectiveCustom, string resolvedPartition)
    {
        if (rules == null)
            return effectiveCustom ? resolvedPartition : "standard";
        if (rules.IsEndlessEnabled && rules.CanonicalPrimaryMode == ESpecialModeId.Standard)
            return "endless_tower";
        var primary = rules.CanonicalPrimaryMode;
        if (primary != ESpecialModeId.Standard)
        {
            string baseKey = primary == ESpecialModeId.AllMini && rules.AllMiniSizePolicy == EAllMiniSizePolicy.ForceSmall
                ? "all_mini_1slot"
                : Get(primary).PartitionKey;
            return rules.IsEndlessEnabled ? $"{baseKey}+endless" : baseKey;
        }
        return effectiveCustom ? resolvedPartition : "standard";
    }

    /// <summary>
    /// 解析对局结算的排行榜 modeKey（按 (Mode, IsEndless) 严格分区；非官方预设不落入 standard/ranked）。
    /// </summary>
    public static string ResolveLeaderboardModeKey(CustomRunRuleSet rules, bool isTournament)
    {
        if (isTournament)
            return "tournament";
        if (rules.IsSandboxRun)
            return "none";

        var primary = rules.CanonicalPrimaryMode;
        bool endless = rules.IsEndlessEnabled;

        if (primary == ESpecialModeId.Standard)
        {
            if (endless)
                return "endless_tower";
            return rules.PresetId == EGameModePreset.PureOfficial
                ? "standard"
                : rules.PresetId.ToString().ToLowerInvariant();
        }

        string baseKey = primary == ESpecialModeId.AllMini && rules.AllMiniSizePolicy == EAllMiniSizePolicy.ForceSmall
            ? "all_mini_1slot"
            : Get(primary).LeaderboardKey;
        return endless ? $"{baseKey}+endless" : baseKey;
    }

    /// <summary>
    /// 将排行榜 modeKey 解析为写入键列表（根治 EnhancedFun/ExtremeRoguelike/Custom 落入 default 写进 season:2:ranked 的隔离漏洞）。
    /// 返回空列表表示禁止写入任何正式排行榜。
    /// </summary>
    public static List<string> ResolveLeaderboardWriteBoardKeys(
        string? rawModeKey,
        string hero,
        string rawSeasonOrDate,
        Func<string> getTodayDateKey)
    {
        var keys = new List<string>();
        string modeKey = (rawModeKey ?? string.Empty).Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(modeKey) || modeKey == "none" || modeKey == "sandbox" || modeKey == "sandbox_lab")
            return keys;

        // 显式拒绝非纯净数值档位落入排位榜（漏洞 #2 根治）
        if (modeKey is "enhancedfun" or "enhanced" or "extremeroguelike" or "extreme" or "custom")
            return keys;

        bool isEndlessVariant = false;
        string baseMode = modeKey;
        if (modeKey.EndsWith("+endless", StringComparison.Ordinal))
        {
            isEndlessVariant = true;
            baseMode = modeKey[..^"+endless".Length];
        }
        else if (modeKey.EndsWith(":endless", StringComparison.Ordinal))
        {
            isEndlessVariant = true;
            baseMode = modeKey[..^":endless".Length];
        }

        if (isEndlessVariant)
        {
            if (TryParseModeId(baseMode, out var parsed) && Get(parsed).AllowsEndless && parsed != ESpecialModeId.Standard && parsed != ESpecialModeId.EndlessTower)
            {
                string key = Get(parsed).LeaderboardKey;
                keys.Add($"{key}:endless:all");
                if (!string.IsNullOrWhiteSpace(hero))
                    keys.Add($"{key}:endless:hero:{hero}");
                return keys;
            }
            // standard+endless 等价于 endless:all
            keys.Add("endless:all");
            if (!string.IsNullOrWhiteSpace(hero))
                keys.Add($"endless:hero:{hero}");
            return keys;
        }

        switch (modeKey)
        {
            case "endless":
            case "endless_tower":
                keys.Add("endless:all");
                if (!string.IsNullOrWhiteSpace(hero))
                    keys.Add($"endless:hero:{hero}");
                break;
            case "daily":
            case "daily_challenge":
                string dKey = (string.IsNullOrWhiteSpace(rawSeasonOrDate) || rawSeasonOrDate.Equals("all", StringComparison.OrdinalIgnoreCase))
                    ? getTodayDateKey()
                    : rawSeasonOrDate;
                keys.Add($"daily:{dKey}");
                break;
            case "boss_rush":
                keys.Add("boss_rush:all");
                break;
            case "mutator":
            case "mutator_challenge":
                keys.Add("mutator:all");
                break;
            case "hextech":
            case "hextech_augments":
            case "hextechaugments":
                keys.Add("hextech:all");
                break;
            case "cross_hero":
                keys.Add("cross_hero:all");
                break;
            case "random_tags":
            case "random_size":
            case "all_mini":
            case "all_mini_1slot":
            case "multi_enchant":
                keys.Add($"{modeKey}:all");
                break;
            case "tournament":
                string tSeason = (string.IsNullOrWhiteSpace(rawSeasonOrDate) ||
                                  rawSeasonOrDate.Equals("all", StringComparison.OrdinalIgnoreCase) ||
                                  rawSeasonOrDate.Equals("S1", StringComparison.OrdinalIgnoreCase))
                    ? "s2"
                    : rawSeasonOrDate.ToLowerInvariant();
                keys.Add($"tournament:{tSeason}");
                break;
            case "standard":
            case "ranked":
                string rSeason = (string.IsNullOrWhiteSpace(rawSeasonOrDate) ||
                                  rawSeasonOrDate.Equals("all", StringComparison.OrdinalIgnoreCase) ||
                                  rawSeasonOrDate.Equals("S1", StringComparison.OrdinalIgnoreCase))
                    ? "2"
                    : rawSeasonOrDate.ToLowerInvariant();
                keys.Add($"season:{rSeason}:ranked");
                break;
            default:
                // 未知模式键严禁静默落入排位榜！
                break;
        }

        return keys;
    }

    /// <summary>
    /// 排行榜查询键单一解析入口（替代 LeaderboardEndpoints 散装 switch，并支持 (Mode, IsEndless) 组合榜查询）。
    /// </summary>
    public static string? ResolveLeaderboardQueryBoardKey(
        string normMode,
        string normalizedHero,
        string date,
        string season,
        Func<string> getTodayDateKey,
        out string? queryHeroFilter,
        out string displayNameZh)
    {
        queryHeroFilter = string.IsNullOrWhiteSpace(normalizedHero) ? null : normalizedHero;
        string mode = (normMode ?? string.Empty).Trim().ToLowerInvariant();

        // 支持 "<mode>+endless" / "<mode>:endless" / "<mode>:endless:all" 组合无尽榜
        if (mode.EndsWith("+endless", StringComparison.Ordinal)
            || mode.EndsWith(":endless", StringComparison.Ordinal)
            || mode.EndsWith(":endless:all", StringComparison.Ordinal))
        {
            string baseToken = mode
                .Replace(":endless:all", "", StringComparison.Ordinal)
                .Replace(":endless", "", StringComparison.Ordinal)
                .Replace("+endless", "", StringComparison.Ordinal);
            if (TryParseModeId(baseToken, out var parsed) && Get(parsed).AllowsEndless)
            {
                var desc = Get(parsed);
                if (parsed is ESpecialModeId.Standard or ESpecialModeId.EndlessTower)
                {
                    displayNameZh = string.IsNullOrWhiteSpace(normalizedHero) ? "无尽爬塔总榜" : $"无尽爬塔榜（{normalizedHero}）";
                    if (!string.IsNullOrWhiteSpace(normalizedHero))
                    {
                        queryHeroFilter = null;
                        return $"endless:hero:{normalizedHero}";
                    }
                    return "endless:all";
                }
                displayNameZh = string.IsNullOrWhiteSpace(normalizedHero)
                    ? $"{desc.NameZh} · 无尽总榜"
                    : $"{desc.NameZh} · 无尽榜（{normalizedHero}）";
                if (!string.IsNullOrWhiteSpace(normalizedHero))
                {
                    queryHeroFilter = null;
                    return $"{desc.LeaderboardKey}:endless:hero:{normalizedHero}";
                }
                return $"{desc.LeaderboardKey}:endless:all";
            }
        }

        switch (mode)
        {
            case "endless":
            case "endless_tower":
            case "endless:all":
                displayNameZh = string.IsNullOrWhiteSpace(normalizedHero) ? "无尽爬塔总榜" : $"无尽爬塔榜（{normalizedHero}）";
                if (!string.IsNullOrWhiteSpace(normalizedHero))
                {
                    queryHeroFilter = null;
                    return $"endless:hero:{normalizedHero}";
                }
                return "endless:all";

            case "daily":
            case "daily_challenge":
            case "daily:today":
                string dKey = string.IsNullOrWhiteSpace(date) ? getTodayDateKey() : date;
                displayNameZh = $"每日同种子挑战榜（{dKey}）";
                return $"daily:{dKey}";

            case "boss_rush":
            case "boss_rush:all":
                displayNameZh = "Boss 车轮战排行榜";
                return "boss_rush:all";

            case "mutator":
            case "mutator_challenge":
            case "mutator:all":
                displayNameZh = "肉鸽突变词条挑战榜";
                return "mutator:all";

            case "hextech":
            case "hextech_augments":
            case "hextechaugments":
            case "hextech:all":
                displayNameZh = "海克斯强化排行榜";
                return "hextech:all";

            case "cross_hero":
            case "cross_hero:all":
                displayNameZh = "全英雄跨职业混池榜";
                return "cross_hero:all";

            case "random_tags":
            case "random_tags:all":
                displayNameZh = "随机物品类型排行榜";
                return "random_tags:all";

            case "random_size":
            case "random_size:all":
                displayNameZh = "物品大小随机排行榜";
                return "random_size:all";

            case "all_mini":
            case "all_mini:all":
                displayNameZh = "全员迷你排行榜";
                return "all_mini:all";

            case "all_mini_1slot":
            case "all_mini_1slot:all":
                displayNameZh = "全员迷你（1 格极端档）排行榜";
                return "all_mini_1slot:all";

            case "multi_enchant":
            case "multi_enchant:all":
                displayNameZh = "多重附魔排行榜";
                return "multi_enchant:all";

            case "tournament":
            case "tournament:s2":
                string tSeason = string.IsNullOrWhiteSpace(season) ? "s2" : season.Trim().ToLowerInvariant();
                displayNameZh = "锦标赛积分排行榜";
                return $"tournament:{tSeason}";

            case "ranked":
            case "standard":
            case "season:2:ranked":
                string sId = string.IsNullOrWhiteSpace(season) ? "2" : season.Trim().ToLowerInvariant();
                displayNameZh = $"赛季 {sId} 排位排行榜";
                return $"season:{sId}:ranked";

            default:
                displayNameZh = "";
                return null;
        }
    }

    /// <summary>中文展示名称（含第 2 层无尽后缀，供复盘书/排行榜/诊断使用）。</summary>
    public static string GetDisplayNameZh(CustomRunRuleSet? rules)
    {
        if (rules == null) return "标准经典";
        var primary = rules.CanonicalPrimaryMode;
        bool endless = rules.IsEndlessEnabled;
        if (primary == ESpecialModeId.Standard && endless)
            return "标准经典 · 无尽";
        var desc = Get(primary);
        string name = primary == ESpecialModeId.AllMini && rules.AllMiniSizePolicy == EAllMiniSizePolicy.ForceSmall
            ? "全员迷你（1 格）"
            : desc.NameZh;
        return endless ? $"{name} · 无尽" : name;
    }

    /// <summary>
    /// 返回三区块完整组合中文摘要（如「海克斯强化 · 无尽 · 爽玩增强 · 2 词条」），供 PC 与安卓顶部摘要栏统一显示。
    /// </summary>
    public static string ResolveModeFlavorDisplaySummaryZh(CustomRunRuleSet? rules)
    {
        if (rules == null) return "标准经典 · 原版平衡";
        string baseName = GetDisplayNameZh(rules);
        var parts = new List<string>(4) { baseName };
        var primary = ToCanonicalPrimaryMode(rules.SpecialModeId);

        if (ModeAllowsResourcePresets(primary))
        {
            if (rules.PresetId != EGameModePreset.PureOfficial)
            {
                parts.Add(GetPresetNameZh(rules.PresetId));
            }
            else if (primary == ESpecialModeId.Standard && !rules.IsEndlessEnabled && (rules.MutatorIds == null || rules.MutatorIds.Count == 0))
            {
                parts.Add("原版平衡");
            }
        }

        int mutCount = rules.MutatorIds?.Count ?? 0;
        if (mutCount > 0 && primary != ESpecialModeId.DailyChallenge)
        {
            parts.Add($"{mutCount} 条词条");
        }

        return string.Join(" · ", parts);
    }

    /// <summary>解析自定义预设/隔离跳过原因（用于黑匣子 LEADERBOARD_SKIPPED_REASON 审计）。</summary>
    public static string? ResolveIsolationSkipReason(CustomRunRuleSet? rules, bool hasGameplayMod = false)
    {
        if (rules == null) return null;
        if (rules.IsSandboxRun) return "sandbox_lab";
        if (hasGameplayMod) return "gameplay_mod";
        if (rules.GhostOpponentMode == EGhostOpponentMode.FixedLineup) return "fixed_ghost_lineup";
        if (!string.IsNullOrWhiteSpace(rules.CustomSeedText) || (rules.FixedRunSeed.HasValue && rules.SpecialModeId != ESpecialModeId.DailyChallenge))
            return "custom_seed";
        if ((rules.StartingItems is { Count: > 0 }) || (rules.StartingSkills is { Count: > 0 }))
            return "starter_cards";
        if ((rules.StartingOfficialEventIds is { Count: > 0 }) || rules.AllowMultiplePartnerPortals)
            return "starting_official_events";
        if (rules.BannedEncounterIds is { Count: > 0 })
            return "banned_encounters";
        if (!string.IsNullOrWhiteSpace(rules.CustomModeId))
            return "custom_mod_mode";
        if (rules.SpecialModeId != ESpecialModeId.DailyChallenge && rules.PresetId != EGameModePreset.PureOfficial)
            return $"numeric_preset:{rules.PresetId.ToString().ToLowerInvariant()}";
        if (rules.SpecialModeId != ESpecialModeId.DailyChallenge
            && rules.SpecialModeId != ESpecialModeId.MutatorChallenge
            && rules.MutatorIds is { Count: > 0 })
            return "custom_mutators";
        if (rules.SpecialModeId == ESpecialModeId.RandomTags && rules.RandomTagWeights != null && !rules.RandomTagWeights.IsDefaultBalanced())
            return "custom_random_tag_weights";
        if (rules.MirrorLootEnabled)
            return "mirror_loot";
        if (rules.HasNonDefaultNumericStats())
            return "custom_numeric_stats";
        return null;
    }
}
