using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarGameShared.Domain.Core.Types;

namespace BazaarServer.Game;

/// <summary>
/// Layer 1 唯一 <see cref="PlayerState"/> 构造工厂（五层统一收敛体系 v17）：
/// 收口全 <c>BazaarServer</c> 生产代码中的所有 <see cref="PlayerState"/> 实例化入口，
/// 统一计算并兜底灌注 <see cref="PlayerState.MaxEnchantmentSlots"/>（综合对局规则、海克斯、多附魔分区与盘面实卡附魔层数），
/// 杜绝未来新增局级规则时全仓漏传“打地鼠”。
/// </summary>
public static class PlayerStateFactory
{
    /// <summary>
    /// 统一计算某玩家状态所需的有效附魔槽位上限（钳制至 <c>[1, CardInstance.UnlimitedEnchantmentSlots]</c>）。
    /// </summary>
    public static int ComputeEffectiveMaxEnchantmentSlots(
        RunState? run = null,
        CustomRunRuleSet? customRules = null,
        IReadOnlyCollection<string>? activeHextechIds = null,
        IEnumerable<CardInstance?>? cards = null,
        IEnumerable<CardInstance?>? skills = null,
        IEnumerable<string?>? extraSkillTemplateIds = null,
        int explicitSlotFloor = 1,
        bool isMultiEnchantPartition = false,
        bool includeRunCardsFloor = true)
    {
        if (isMultiEnchantPartition)
            return CardInstance.UnlimitedEnchantmentSlots;

        int slots = Math.Max(1, explicitSlotFloor);
        if (run != null)
            slots = Math.Max(slots, run.GetMaxEnchantmentSlots());

        HashSet<string>? hexIds = null;
        void AddHexId(string? rawId)
        {
            if (string.IsNullOrWhiteSpace(rawId)) return;
            hexIds ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            hexIds.Add(rawId.Trim());
        }

        if (run?.ActiveHextechIds is { Count: > 0 })
        {
            foreach (string hid in run.ActiveHextechIds)
                AddHexId(hid);
        }
        if (activeHextechIds is { Count: > 0 })
        {
            foreach (string hid in activeHextechIds)
                AddHexId(hid);
        }
        if (skills != null)
        {
            foreach (string hid in HextechAugmentCatalog.ExtractActiveIdsFromSkills(skills.Where(s => s != null)!))
                AddHexId(hid);
        }
        if (extraSkillTemplateIds != null)
        {
            foreach (string? rawTplId in extraSkillTemplateIds)
            {
                if (string.IsNullOrWhiteSpace(rawTplId)) continue;
                var hexMeta = HextechAugmentCatalog.TryGet(rawTplId);
                if (hexMeta != null)
                    AddHexId(hexMeta.Id);
            }
        }

        if (customRules != null || hexIds is { Count: > 0 })
            slots = Math.Max(slots, HextechAugmentCatalog.ComputeMaxEnchantmentSlots(customRules, hexIds));
        if (run?.CustomRules != null && hexIds is { Count: > 0 })
            slots = Math.Max(slots, HextechAugmentCatalog.ComputeMaxEnchantmentSlots(run.CustomRules, hexIds));

        if (cards != null)
        {
            foreach (var card in cards)
            {
                if (card == null) continue;
                int count = card.NonTinyEnchantmentCount;
                if (count > slots) slots = count;
            }
        }
        if (skills != null)
        {
            foreach (var sk in skills)
            {
                if (sk == null) continue;
                int count = sk.NonTinyEnchantmentCount;
                if (count > slots) slots = count;
            }
        }
        if (includeRunCardsFloor && run != null)
        {
            foreach (var entry in run.Cards.Values)
            {
                if (entry.Owner != ECombatantId.Player || entry.CoreCard == null) continue;
                int count = entry.CoreCard.NonTinyEnchantmentCount;
                if (count > slots) slots = count;
            }
        }

        return Math.Clamp(slots, 1, CardInstance.UnlimitedEnchantmentSlots);
    }

    /// <summary>
    /// 在盘面卡牌/技能装载完成后，结合实卡非 Tiny 附魔数、虚拟海克斯与规则只升不降地同步保底槽位上限。
    /// </summary>
    public static int SyncMaxEnchantmentSlotsFloor(
        PlayerState ps,
        RunState? run = null,
        CustomRunRuleSet? customRules = null,
        IReadOnlyCollection<string>? activeHextechIds = null,
        IEnumerable<string?>? extraSkillTemplateIds = null,
        int explicitSlotFloor = 1,
        bool isMultiEnchantPartition = false,
        bool includeRunCardsFloor = false)
    {
        ArgumentNullException.ThrowIfNull(ps);

        int floor = Math.Max(Math.Max(1, ps.MaxEnchantmentSlots), Math.Max(1, explicitSlotFloor));
        int effective = ComputeEffectiveMaxEnchantmentSlots(
            run: run,
            customRules: customRules,
            activeHextechIds: activeHextechIds,
            cards: ps.Hand.Cards.Concat(ps.Stash.Cards).Concat(ps.SocketEffects),
            skills: ps.Skills,
            extraSkillTemplateIds: extraSkillTemplateIds,
            explicitSlotFloor: floor,
            isMultiEnchantPartition: isMultiEnchantPartition,
            includeRunCardsFloor: includeRunCardsFloor);

        ps.MaxEnchantmentSlots = effective;
        return effective;
    }

    /// <summary>
    /// 全 <c>BazaarServer</c> 生产代码唯一底层 <see cref="PlayerState"/> 构造入口（仅 <c>CombatJitWarmup</c> 预热豁免）。
    /// </summary>
    public static PlayerState Create(
        string playerId,
        string displayName,
        string hero,
        int initialHealthMax = GameDefaults.StartingHealth,
        int initialPrestige = GameDefaults.StartingPrestige,
        int initialGold = 10,
        int unlockedHandSlots = 10,
        int initialIncome = GameDefaults.StartingIncome,
        int maxEnchantmentSlots = 1,
        RunState? run = null,
        CustomRunRuleSet? customRules = null,
        IReadOnlyCollection<string>? activeHextechIds = null,
        IEnumerable<CardInstance?>? cards = null,
        IEnumerable<CardInstance?>? skills = null,
        IEnumerable<string?>? extraSkillTemplateIds = null,
        bool isMultiEnchantPartition = false,
        bool includeRunCardsFloor = true)
    {
        int effectiveSlots = ComputeEffectiveMaxEnchantmentSlots(
            run: run,
            customRules: customRules,
            activeHextechIds: activeHextechIds,
            cards: cards,
            skills: skills,
            extraSkillTemplateIds: extraSkillTemplateIds,
            explicitSlotFloor: maxEnchantmentSlots,
            isMultiEnchantPartition: isMultiEnchantPartition,
            includeRunCardsFloor: includeRunCardsFloor);

        return new PlayerState(
            playerId: playerId,
            displayName: displayName,
            hero: hero,
            initialHealthMax: initialHealthMax,
            initialPrestige: initialPrestige,
            initialGold: initialGold,
            unlockedHandSlots: unlockedHandSlots,
            initialIncome: initialIncome)
        {
            MaxEnchantmentSlots = effectiveSlots,
        };
    }

    /// <summary>
    /// 从当前对局 <see cref="RunState"/> 构造玩家状态，自动同步局级元数据与 <see cref="PlayerState.MaxEnchantmentSlots"/>。
    /// </summary>
    public static PlayerState CreateFromRun(
        RunState run,
        string playerId = "player",
        string? displayName = null,
        string? heroOverride = null,
        int? initialHealthMax = null,
        int? initialPrestige = null,
        int? initialGold = null,
        int? initialIncome = null,
        int unlockedHandSlots = 10,
        int? dayOverride = null,
        int? hourOverride = null,
        int? levelOverride = null,
        bool? fatesUsedOverride = null,
        CustomRunRuleSet? customRulesOverride = null,
        IEnumerable<CardInstance?>? extraCards = null,
        IEnumerable<CardInstance?>? extraSkills = null,
        RunMetadataOverrides? metadataOverrides = null,
        int explicitSlotFloor = 1,
        bool copyExclusionSet = false,
        bool applyLayeredPlayerState = false,
        ushort? unlockedSlotsMask = null,
        ushort? stashUnlockedMask = null)
    {
        ArgumentNullException.ThrowIfNull(run);

        int hpMax = initialHealthMax ?? run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.HealthMax, GameDefaults.StartingHealth);
        int prestige = initialPrestige ?? run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Prestige, GameDefaults.StartingPrestige);
        int gold = initialGold ?? run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Gold, GameDefaults.StartingGold);
        int income = initialIncome ?? run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Income, GameDefaults.StartingIncome);
        int level = levelOverride ?? run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Level, 1);
        string hero = string.IsNullOrWhiteSpace(heroOverride) ? run.Hero.ToString() : heroOverride;
        string name = string.IsNullOrWhiteSpace(displayName) ? "Player" : displayName;

        var ps = Create(
            playerId: playerId,
            displayName: name,
            hero: hero,
            initialHealthMax: hpMax,
            initialPrestige: prestige,
            initialGold: gold,
            unlockedHandSlots: unlockedHandSlots,
            initialIncome: income,
            maxEnchantmentSlots: explicitSlotFloor,
            run: run,
            customRules: customRulesOverride ?? run.CustomRules,
            activeHextechIds: run.ActiveHextechIds,
            cards: extraCards,
            skills: extraSkills);

        ps.Day = dayOverride ?? (int)run.Day;
        ps.Hour = hourOverride ?? (int)run.Hour;
        ps.Level = level;
        ps.Wins = (int)run.Victories;
        ps.Losses = (int)run.Defeats;
        ps.FatesUsed = fatesUsedOverride ?? run.FatesUsed;
        if (metadataOverrides != null)
            ps.MetadataOverrides = metadataOverrides;

        if (copyExclusionSet && run.ExclusionSetInitialized)
        {
            ps.InitializeExclusionSet(null);
            foreach (string exId in run.ExclusionSet)
                ps.ExclusionSet.Add(exId);
        }

        if (applyLayeredPlayerState)
        {
            int preFloor = ps.MaxEnchantmentSlots;
            run.ApplyLayeredPlayerStateTo(ps);
            // 保底不低于调用前按 ActiveRules / 预览实卡计算出的附魔槽上限
            ps.MaxEnchantmentSlots = Math.Max(ps.MaxEnchantmentSlots, preFloor);
        }

        if (unlockedSlotsMask.HasValue)
            ps.Hand.UnlockedMask = unlockedSlotsMask.Value;
        if (stashUnlockedMask.HasValue)
            ps.Stash.UnlockedMask = stashUnlockedMask.Value;

        return ps;
    }

    /// <summary>
    /// 专供商店货架预览、条件查询与奇遇种子探测构造查询用 <see cref="PlayerState"/>，
    /// 默认同步分层玩家属性、排除集与有效附魔槽位上限。
    /// </summary>
    public static PlayerState CreateForQuery(
        RunState run,
        string playerId = "query",
        string? displayName = null,
        string? heroOverride = null,
        int? initialHealthMax = null,
        int? initialPrestige = null,
        int? initialGold = null,
        int? initialIncome = null,
        int? dayOverride = null,
        int? hourOverride = null,
        int? levelOverride = null,
        CustomRunRuleSet? customRulesOverride = null,
        IEnumerable<CardInstance?>? previewCards = null,
        bool copyExclusionSet = true,
        bool applyLayeredPlayerState = true,
        ushort? unlockedSlotsMask = null,
        ushort? stashUnlockedMask = 1023)
    {
        ArgumentNullException.ThrowIfNull(run);

        return CreateFromRun(
            run: run,
            playerId: playerId,
            displayName: displayName ?? playerId,
            heroOverride: heroOverride,
            initialHealthMax: initialHealthMax,
            initialPrestige: initialPrestige,
            initialGold: initialGold,
            initialIncome: initialIncome,
            unlockedHandSlots: 10,
            dayOverride: dayOverride,
            hourOverride: hourOverride,
            levelOverride: levelOverride,
            fatesUsedOverride: run.HasVisitedFates,
            customRulesOverride: customRulesOverride,
            extraCards: previewCards,
            copyExclusionSet: copyExclusionSet,
            applyLayeredPlayerState: applyLayeredPlayerState,
            unlockedSlotsMask: unlockedSlotsMask,
            stashUnlockedMask: stashUnlockedMask);
    }

    /// <summary>
    /// 专供 PVP 幽灵镜像与锁定盘面保底构造 <see cref="PlayerState"/>。
    /// </summary>
    public static PlayerState CreateFromGhost(
        string playerId,
        string displayName,
        string hero,
        int initialHealthMax,
        int initialPrestige,
        int initialGold,
        int initialIncome = GameDefaults.StartingIncome,
        int unlockedHandSlots = 10,
        int level = 1,
        int wins = 0,
        int losses = 0,
        int initialShield = 0,
        int initialBurn = 0,
        int initialPoison = 0,
        CustomRunRuleSet? customRules = null,
        bool isMultiEnchantPartition = false,
        int explicitSlotFloor = 1)
    {
        var ps = Create(
            playerId: playerId,
            displayName: displayName,
            hero: hero,
            initialHealthMax: initialHealthMax,
            initialPrestige: initialPrestige,
            initialGold: initialGold,
            unlockedHandSlots: unlockedHandSlots,
            initialIncome: initialIncome,
            maxEnchantmentSlots: explicitSlotFloor,
            customRules: customRules,
            isMultiEnchantPartition: isMultiEnchantPartition);

        ps.Level = Math.Max(1, level);
        ps.Wins = Math.Max(0, wins);
        ps.Losses = Math.Max(0, losses);
        ps.InitialCombatShield = Math.Max(0, initialShield);
        ps.InitialCombatBurn = Math.Max(0, initialBurn);
        ps.InitialCombatPoison = Math.Max(0, initialPoison);
        ps.Shield = Math.Max(0, initialShield);
        ps.Burn = Math.Max(0, initialBurn);
        ps.Poison = Math.Max(0, initialPoison);
        ps.Attributes["Income"] = Math.Max(0, initialIncome);
        return ps;
    }

    /// <summary>
    /// 专供 PvE 野怪、兜底野怪与动态镜像 Boss 构造 <see cref="PlayerState"/>（自动置 <c>IsMonster = true</c>）。
    /// </summary>
    public static PlayerState CreateForMonster(
        string playerId,
        string displayName,
        string hero = "Common",
        int initialHealthMax = 100,
        int initialPrestige = 20,
        int initialGold = 0,
        int unlockedHandSlots = 10,
        int initialIncome = GameDefaults.StartingIncome,
        int level = 1,
        int maxEnchantmentSlots = 1,
        RunState? run = null,
        CustomRunRuleSet? customRules = null,
        IEnumerable<CardInstance?>? cards = null,
        IEnumerable<CardInstance?>? skills = null,
        bool includeRunCardsFloor = false)
    {
        var ps = Create(
            playerId: playerId,
            displayName: displayName,
            hero: hero,
            initialHealthMax: initialHealthMax,
            initialPrestige: initialPrestige,
            initialGold: initialGold,
            unlockedHandSlots: unlockedHandSlots,
            initialIncome: initialIncome,
            maxEnchantmentSlots: maxEnchantmentSlots,
            run: run,
            customRules: customRules,
            cards: cards,
            skills: skills,
            includeRunCardsFloor: includeRunCardsFloor);

        ps.IsMonster = true;
        ps.Level = Math.Max(1, level);
        return ps;
    }

    /// <summary>
    /// 专供竞技场（ArenaDuelService）实时盘面、离线 Spec 与对战快照构造 <see cref="PlayerState"/>。
    /// </summary>
    public static PlayerState CreateForArena(
        string playerId,
        string displayName,
        string hero,
        int initialHealthMax,
        int initialPrestige,
        int initialGold,
        int initialIncome = GameDefaults.StartingIncome,
        int unlockedHandSlots = 10,
        int day = 1,
        int hour = 6,
        int level = 1,
        int wins = 0,
        int losses = 0,
        int initialShield = 0,
        int initialBurn = 0,
        int initialPoison = 0,
        RunState? run = null,
        CustomRunRuleSet? customRules = null,
        IEnumerable<CardInstance?>? cards = null,
        IEnumerable<CardInstance?>? skills = null,
        IEnumerable<string?>? extraSkillTemplateIds = null,
        int explicitSlotFloor = 1,
        bool applyLayeredPlayerState = false)
    {
        var ps = Create(
            playerId: playerId,
            displayName: displayName,
            hero: hero,
            initialHealthMax: initialHealthMax,
            initialPrestige: initialPrestige,
            initialGold: initialGold,
            unlockedHandSlots: unlockedHandSlots,
            initialIncome: initialIncome,
            maxEnchantmentSlots: explicitSlotFloor,
            run: run,
            customRules: customRules ?? run?.CustomRules,
            activeHextechIds: run?.ActiveHextechIds,
            cards: cards,
            skills: skills,
            extraSkillTemplateIds: extraSkillTemplateIds);

        ps.Day = Math.Max(1, day);
        ps.Hour = Math.Max(1, hour);
        ps.Level = Math.Max(1, level);
        ps.Wins = Math.Max(0, wins);
        ps.Losses = Math.Max(0, losses);
        ps.InitialCombatShield = Math.Max(0, initialShield);
        ps.InitialCombatBurn = Math.Max(0, initialBurn);
        ps.InitialCombatPoison = Math.Max(0, initialPoison);
        ps.Shield = Math.Max(0, initialShield);
        ps.Burn = Math.Max(0, initialBurn);
        ps.Poison = Math.Max(0, initialPoison);

        if (applyLayeredPlayerState && run != null)
        {
            int preFloor = ps.MaxEnchantmentSlots;
            run.ApplyLayeredPlayerStateTo(ps);
            // 竞技场临时 RunState 的 CustomRules 常为 SandboxLab（默认 1 槽），须保底不低于实卡/覆盖规则槽位
            ps.MaxEnchantmentSlots = Math.Max(ps.MaxEnchantmentSlots, preFloor);
        }

        return ps;
    }
}
