using BazaarCore.Combat;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Mods;
using BazaarCore.Runtime;
using BazaarGameShared.Domain.Core.Types;
using BazaarServer.Data;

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
        PopulateActiveHextechIds(ps, run, activeHextechIds, ps.Skills, extraSkillTemplateIds);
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

        var ps = new PlayerState(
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

        PopulateActiveHextechIds(ps, run, activeHextechIds, skills, extraSkillTemplateIds);
        return ps;
    }

    private static void PopulateActiveHextechIds(
        PlayerState ps,
        RunState? run,
        IReadOnlyCollection<string>? activeHextechIds,
        IEnumerable<CardInstance?>? skills,
        IEnumerable<string?>? extraSkillTemplateIds)
    {
        if (run?.ActiveHextechIds is { Count: > 0 })
        {
            foreach (string hid in run.ActiveHextechIds)
            {
                if (!string.IsNullOrWhiteSpace(hid))
                    ps.ActiveHextechIds.Add(hid.Trim());
            }
        }
        if (activeHextechIds is { Count: > 0 })
        {
            foreach (string hid in activeHextechIds)
            {
                if (!string.IsNullOrWhiteSpace(hid))
                    ps.ActiveHextechIds.Add(hid.Trim());
            }
        }
        if (skills != null)
        {
            foreach (string hid in HextechAugmentCatalog.ExtractActiveIdsFromSkills(skills.Where(s => s != null)!))
            {
                if (!string.IsNullOrWhiteSpace(hid))
                    ps.ActiveHextechIds.Add(hid.Trim());
            }
        }
        if (extraSkillTemplateIds != null)
        {
            foreach (string? rawTplId in extraSkillTemplateIds)
            {
                if (string.IsNullOrWhiteSpace(rawTplId)) continue;
                var hexMeta = HextechAugmentCatalog.TryGet(rawTplId);
                if (hexMeta != null)
                    ps.ActiveHextechIds.Add(hexMeta.Id);
            }
        }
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

    /// <summary>
    /// Layer 1 统一判定遭遇模板是否为开天镜像 Boss（<c>DayStartPlayerMirror</c>），供 <see cref="RunEngine"/> 与 <see cref="BazaarServer.Advisor.AdvisorService"/> 同源复用。
    /// </summary>
    public static bool IsDayStartPlayerMirrorEncounter(CardTemplate? encTpl)
        => string.Equals(encTpl?.ModBossType, "DayStartPlayerMirror", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Layer 1 统一判定遭遇模板是否为池镜像 Boss（<c>PoolGhostBoss</c>），供四大奇境 Boss 战与军师预览同源复用。
    /// </summary>
    public static bool IsPoolGhostBossEncounter(CardTemplate? encTpl)
        => string.Equals(encTpl?.ModBossType, "PoolGhostBoss", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// V4 四维背包支援：将玩家当前 Stash 全部 Item 深拷贝为只读快照写入 <see cref="PlayerState.CombatStashSnapshot"/>，
    /// 供 <c>ProjectStashToHand</c> 与 <c>ProxyFireStashCard</c> 在战斗中零污染安全读取。
    /// </summary>
    public static void AttachCombatStashSnapshot(PlayerState ps)
    {
        ArgumentNullException.ThrowIfNull(ps);
        if (ps.Stash.Cards.Count == 0)
        {
            ps.CombatStashSnapshot = Array.Empty<CardInstance>();
            return;
        }
        var snapshot = new List<CardInstance>(ps.Stash.Cards.Count);
        for (int i = 0; i < ps.Stash.Cards.Count; i++)
        {
            var card = ps.Stash.Cards[i];
            if (card == null || !string.Equals(card.Template.Type, "Item", StringComparison.OrdinalIgnoreCase))
                continue;
            snapshot.Add(card.CloneNonCombatState(card.InstanceId));
        }
        ps.CombatStashSnapshot = snapshot;
    }

    /// <summary>
    /// V4 奇境探险 <c>PoolGhostBoss</c> 唯一构造工厂：
    /// 从 <see cref="PvpGhostPool"/> 按 <c>day + combatRules.PoolGhostDayOffset</c> 抽取温和/高分镜像作为 Boss 底盘，
    /// 并完整执行全部 <see cref="EncounterCombatRules"/> 扩展改造（随机切历史版本、全部缩为 Small 1 格微缩怪胎、顶配两卡现场灵魂缝合）。
    /// </summary>
    public static PlayerState BuildPoolGhostBossPlayer(
        CardTemplate encTpl,
        int runDay,
        PvpGhostPool? ghosts,
        GameDataRepository repo,
        int combatSeed,
        HistoricalCardCatalog? historicalCatalog,
        Func<PlayerState>? fallbackBuilder,
        out Dictionary<string, GraftedCardData>? opponentGraftedOut,
        out Dictionary<string, string>? opponentHistoricalOut)
    {
        ArgumentNullException.ThrowIfNull(encTpl);
        ArgumentNullException.ThrowIfNull(repo);

        opponentGraftedOut = null;
        opponentHistoricalOut = null;

        var rules = encTpl.CombatRules;
        int targetDay = Math.Clamp(runDay + (rules?.PoolGhostDayOffset ?? 0), 1, 99);
        var rng = new Random(HashCode.Combine(combatSeed, targetDay, encTpl.Id, "pool_ghost_boss"));

        PvpGhostPool.GhostBoard? pickedGhost = null;
        if (ghosts != null)
        {
            pickedGhost = ghosts.PickTieredOpponentForDay(targetDay, maxTier: 1, rng, repo, minTier: 1)
                ?? ghosts.PickTieredOpponentForDay(targetDay, maxTier: 2, rng, repo)
                ?? ghosts.PickOpponent(targetDay, 0, 0, rng, repo);
        }

        PlayerState boss;
        if (pickedGhost != null)
        {
            boss = PvpGhostPool.ToPlayerState(pickedGhost, repo);
            boss.IsMonster = true;
        }
        else
        {
            boss = fallbackBuilder?.Invoke() ?? CreateForMonster(
                playerId: "pool_ghost_boss",
                displayName: encTpl.Localization?.Title?.Text ?? "奇境守护者",
                hero: "Common",
                initialHealthMax: Math.Max(200, runDay * 220),
                level: Math.Max(1, runDay));
            boss.IsMonster = true;
        }

        string title = encTpl.Localization?.Title?.Text ?? encTpl.InternalName;
        if (!string.IsNullOrWhiteSpace(title))
            boss.DisplayName = title;

        if (encTpl.ModBossHpMultiplier is > 0.1 && Math.Abs(encTpl.ModBossHpMultiplier.Value - 1.0) > 1e-6)
        {
            double baseHp = boss.Attributes.TryGetValue("HealthMax", out double hpAttr) && double.IsFinite(hpAttr) && hpAttr > 0
                ? hpAttr
                : Math.Max(1.0, boss.HealthMax);
            int scaledHp = Math.Max(1, SafeMath.ToSafeInt(Math.Round(baseHp * encTpl.ModBossHpMultiplier.Value), 1, EndlessTowerScaler.MaxEnemyHealthCap));
            boss.Attributes["HealthMax"] = scaledHp;
            boss.CurrentHealth = scaledHp;
        }

        // 扩展 1：PoolGhostRandomizeHistorical — 对手整盘拥有历史版本的卡牌随机切换至历史版本
        if (rules?.PoolGhostRandomizeHistorical == true && historicalCatalog is { IsLoaded: true })
        {
            var itemsCopy = boss.Hand.Cards.ToList();
            for (int i = 0; i < itemsCopy.Count; i++)
            {
                var orig = itemsCopy[i];
                if (!historicalCatalog.TryGetCardDetail(orig.Template.Id, out var detail) || detail == null)
                    continue;
                var playableRevs = detail.Revisions
                    .Where(r => r != null && !r.IsCurrent && r.IsPlayable && !string.IsNullOrWhiteSpace(r.StateKey))
                    .ToList();
                if (playableRevs.Count == 0)
                    continue;

                var chosenRev = playableRevs[rng.Next(playableRevs.Count)];
                if (!historicalCatalog.TryBuildPatch(orig.Template.Id, chosenRev.StateKey, out var patch) || patch == null)
                    continue;

                var patchedTpl = patch.ApplyToTemplate(orig.Template, HistoricalCardCatalog.SyntheticModId);
                var clampedTier = SpawnQueryEngine.ClampToSupportedTier(patchedTpl, orig.Tier);
                var replaced = new CardInstance(patchedTpl, clampedTier, orig.Enchantment, orig.InstanceId);
                int slot = orig.StartSlot;
                boss.Hand.Remove(orig);
                if (!boss.Hand.TryPlaceOrShift(replaced, Math.Clamp(slot, 0, 9)))
                    boss.Hand.TryAddAuto(replaced);

                opponentHistoricalOut ??= new Dictionary<string, string>(StringComparer.Ordinal);
                opponentHistoricalOut[replaced.InstanceId] = $"hist:{orig.Template.Id}@{chosenRev.StateKey}";
            }
        }

        // 扩展 2：PoolGhostShrinkAllToSmall — 对手大/中卡全部微缩为 1 格，若腾出空位则补齐 1 格小件形成微缩满盘
        if (rules?.PoolGhostShrinkAllToSmall == true && boss.Hand.Cards.Count > 0)
        {
            var existingItems = boss.Hand.Cards.ToList();
            foreach (var it in existingItems)
                boss.Hand.Remove(it);
            for (int i = 0; i < existingItems.Count; i++)
            {
                existingItems[i].SizeOverride = CardSize.Small;
                boss.Hand.TryAddAuto(existingItems[i]);
            }

            int freeSlots = boss.Hand.CountFreeUnlockedSlots();
            if (freeSlots > 0)
            {
                var usedIds = new HashSet<string>(boss.Hand.Cards.Select(c => c.Template.Id), StringComparer.OrdinalIgnoreCase);
                var fillPool = repo.AlwaysSpawnableItems
                    .Where(t => !usedIds.Contains(t.Id) && !MonsterPool.IsExcludedDevOrTestMonsterName(t.InternalName))
                    .ToList();
                var targetTier = targetDay <= 3 ? CardTier.Bronze : (targetDay <= 6 ? CardTier.Silver : (targetDay <= 9 ? CardTier.Gold : CardTier.Diamond));
                int addCap = Math.Min(freeSlots, 3);
                for (int a = 0; a < addCap && fillPool.Count > 0; a++)
                {
                    int idx = rng.Next(fillPool.Count);
                    var pick = fillPool[idx];
                    fillPool.RemoveAt(idx);
                    var clamped = SpawnQueryEngine.ClampToSupportedTier(pick, targetTier);
                    var extra = new CardInstance(pick, clamped, null, $"pgb_mini_{targetDay}_{a}_{rng.Next(10000)}");
                    extra.SizeOverride = CardSize.Small;
                    if (!boss.Hand.TryAddAuto(extra))
                        break;
                }
            }
        }

        // 扩展 3：PoolGhostAutoGraftTopTwo — 现场将对手价值最高的两件物品灵魂缝合为一张紫金缝合大哥
        if (rules?.PoolGhostAutoGraftTopTwo == true && boss.Hand.Cards.Count >= 2)
        {
            static double ScoreItemForGraft(CardInstance ci)
            {
                double tierScore = ((int)ci.Tier + 1) * 100.0;
                double widthScore = ci.SlotWidth * 20.0;
                double activeScore = ci.ActiveAbilities.Count * 15.0;
                double enchScore = ci.NonTinyEnchantmentCount * 40.0;
                return tierScore + widthScore + activeScore + enchScore;
            }

            var ranked = boss.Hand.Cards
                .OrderByDescending(ScoreItemForGraft)
                .ThenBy(c => c.StartSlot)
                .ToList();
            var host = ranked[0];
            var donor = ranked[1];
            int graftMaxSlots = Math.Max(2, boss.MaxEnchantmentSlots);
            var donorEnchs = donor.GetAllEnchantments()
                .Where(e => !string.IsNullOrWhiteSpace(e) && !string.Equals(e, "Tiny", StringComparison.OrdinalIgnoreCase))
                .ToList();
            var grafted = host.ApplyGraftedSoul(
                donor.Template,
                GraftedCardData.RecipeDualCore,
                maxEnchantSlots: graftMaxSlots,
                donorTier: donor.Tier,
                donorEnchantments: donorEnchs.Count > 0 ? donorEnchs : null,
                donorAttrSnapshot: donor.BaseAttributes);
            boss.Hand.Remove(donor);
            opponentGraftedOut ??= new Dictionary<string, GraftedCardData>(StringComparer.Ordinal);
            opponentGraftedOut[host.InstanceId] = grafted.Clone();
        }

        if (encTpl.ModBossBonusSkillIds is { Count: > 0 })
        {
            var existingSk = new HashSet<string>(boss.Skills.Select(s => s.Template.Id), StringComparer.OrdinalIgnoreCase);
            int bonusIdx = boss.Skills.Count;
            foreach (var bonusSkId in encTpl.ModBossBonusSkillIds)
            {
                if (string.IsNullOrWhiteSpace(bonusSkId) || !existingSk.Add(bonusSkId.Trim())) continue;
                var skTpl = repo.GetCard(bonusSkId.Trim());
                if (skTpl == null) continue;
                var tier = SpawnQueryEngine.ClampToSupportedTier(skTpl, CardTier.Legendary);
                boss.Skills.Add(new CardInstance(skTpl, tier, null, $"pgb_bonus_sk_{bonusIdx++}"));
            }
        }

        boss.Skills.RemoveAll(s => MonsterPool.IsBlockedDebugOrBlankArtSkill(s.Template));
        boss.PrepareForCombat();
        return boss;
    }

    /// <summary>
    /// Layer 1 唯一「镜中之我（DayStartPlayerMirror）」战斗修正器构造入口（供 <see cref="RunEngine"/> 与
    /// <see cref="BazaarServer.Advisor.AdvisorService"/> 同源复用）：
    /// 彻底剔除无尽爬塔（Day 11+ 1.5x~33x 血量 / 1.3x~13x 攻 / 28% CDR）、AllMini PvE 补偿、BossRush 波次缩放与
    /// 单边 <see cref="CustomRunRuleSet.EnemyStatMultiplier"/>，仅保留双边对称突变词条与双方各自海克斯强化，
    /// 根治 BUG-MVH8 无尽模式镜像倍率暴走与 999999 撞顶。
    /// </summary>
    public static CombatModifiers BuildMirrorBossCombatModifiers(
        CustomRunRuleSet? rules,
        int day,
        IReadOnlyDictionary<string, MutatorMetadata>? customMutators = null,
        IReadOnlyCollection<string>? p1HextechIds = null,
        IReadOnlyCollection<string>? p2HextechIds = null)
    {
        int clampedDay = Math.Max(1, day);
        CustomRunRuleSet? mirrorRules = null;
        if (rules != null)
        {
            mirrorRules = rules.CloneNormalized(extraMutators: null, preserveUnregisteredMutators: true);
            mirrorRules.EnemyStatMultiplier = 1.0;
        }

        return CombatModifiers.FromRulesAndDay(
            mirrorRules,
            clampedDay,
            isBossRush: false,
            isPve: false,
            bossRushWave: 0,
            isSymmetricHumanPvp: false,
            endlessGhostSourceDay: clampedDay,
            customMutators: customMutators,
            activeHextechIds: p1HextechIds,
            p2HextechIds: p2HextechIds);
    }

    /// <summary>
    /// Layer 1 同源只读克隆玩家快照用于开天镜像冻结或军师并发模拟（严格经 <see cref="CreateForMonster"/> 构造，不裸写 <c>new PlayerState(</c>）。
    /// BUG-MVH8 根治：仅基于 <paramref name="source"/> 的非光环基础生命（<c>Attributes["HealthMax"]</c>）与非光环 Day/Hour 层按
    /// <paramref name="hpMultiplier"/> 缩放，绝不把已包含腰带/典当行/技能光环乘区的有效 <c>source.HealthMax</c> 烘焙回基础血量，
    /// 保证冻结克隆、镜像 Boss 构造与战前 <c>AuraEngine.RecalculateAuras</c> 严格幂等且永不重复叠乘光环。
    /// </summary>
    public static PlayerState ClonePlayerStateForMirrorSnapshot(
        PlayerState source,
        string playerId = "mirror_boss",
        string displayName = "镜中之我",
        double hpMultiplier = 1.0,
        string cardIdPrefix = "mir_")
    {
        ArgumentNullException.ThrowIfNull(source);
        double effectiveHpMult = (double.IsFinite(hpMultiplier) && hpMultiplier > 0.01) ? hpMultiplier : 1.0;
        double rawBaseHp = source.Attributes.TryGetValue("HealthMax", out double attrHp) && double.IsFinite(attrHp) && attrHp > 0
            ? attrHp
            : Math.Max(1.0, source.HealthMax);
        int scaledHp = Math.Max(1, SafeMath.ToSafeInt(Math.Round(rawBaseHp * effectiveHpMult), 1, EndlessTowerScaler.MaxEnemyHealthCap));

        var clone = CreateForMonster(
            playerId: playerId,
            displayName: string.IsNullOrWhiteSpace(displayName) ? "镜中之我" : displayName,
            hero: source.Hero,
            initialHealthMax: scaledHp,
            initialPrestige: source.Prestige,
            initialGold: source.Gold,
            unlockedHandSlots: 10,
            initialIncome: source.Income,
            level: source.Level,
            maxEnchantmentSlots: source.MaxEnchantmentSlots,
            cards: source.Hand.Cards,
            skills: source.Skills);

        clone.Day = source.Day;
        clone.Hour = source.Hour;
        clone.Wins = source.Wins;
        clone.Losses = source.Losses;
        clone.Hand.UnlockedMask = source.Hand.UnlockedMask;
        clone.Stash.UnlockedMask = source.Stash.UnlockedMask;

        // 保留其余永久基础属性（不覆盖已缩放的 HealthMax / Health，且严禁把 AuraAdd / AuraMult 写回永久层）
        foreach (var (k, v) in source.Attributes)
        {
            if (string.IsNullOrWhiteSpace(k) || !double.IsFinite(v)) continue;
            if (k.Equals("HealthMax", StringComparison.OrdinalIgnoreCase) || k.Equals("Health", StringComparison.OrdinalIgnoreCase))
                continue;
            clone.Attributes[k] = v;
        }

        // 复制非光环限时层（Hour / Day），若存在临时 HealthMax 加值则按同倍率缩放，确保多次克隆完全幂等
        CopyNonAuraPlayerLayer(source.HourAdd, source.HourAdditiveMult, source.HourMult, effectiveHpMult, clone, isHourLayer: true);
        CopyNonAuraPlayerLayer(source.DayAdd, source.DayAdditiveMult, source.DayMult, effectiveHpMult, clone, isHourLayer: false);

        int itIdx = 0;
        foreach (var item in source.Hand.Cards)
            clone.Hand.TryAddAuto(item.CloneNonCombatState($"{cardIdPrefix}itm_{itIdx++}"));
        int stIdx = 0;
        foreach (var st in source.Stash.Cards)
            clone.Stash.TryAddAuto(st.CloneNonCombatState($"{cardIdPrefix}st_{stIdx++}"));
        int skIdx = 0;
        foreach (var sk in source.Skills)
            clone.Skills.Add(sk.CloneNonCombatState($"{cardIdPrefix}sk_{skIdx++}"));
        int seIdx = 0;
        foreach (var se in source.SocketEffects)
            clone.SocketEffects.Add(se.CloneNonCombatState($"{cardIdPrefix}se_{seIdx++}"));

        clone.PrepareForCombat();
        return clone;
    }

    private static void CopyNonAuraPlayerLayer(
        Dictionary<string, double> srcAdd,
        Dictionary<string, double> srcAdditiveMult,
        Dictionary<string, double> srcMult,
        double hpMult,
        PlayerState target,
        bool isHourLayer)
    {
        if (srcAdd.Count == 0 && srcAdditiveMult.Count == 0 && srcMult.Count == 0)
            return;

        Dictionary<string, double> effectiveAdd = srcAdd;
        if (Math.Abs(hpMult - 1.0) > 1e-6 && srcAdd.TryGetValue("HealthMax", out double hpLayerAdd) && Math.Abs(hpLayerAdd) > 1e-9)
        {
            effectiveAdd = new Dictionary<string, double>(srcAdd, StringComparer.OrdinalIgnoreCase)
            {
                ["HealthMax"] = Math.Round(hpLayerAdd * hpMult),
            };
        }

        if (isHourLayer)
            PlayerLayerModifierBridge.ApplyHourLayer(target, effectiveAdd, srcMult, srcAdditiveMult);
        else
            PlayerLayerModifierBridge.ApplyDayLayer(target, effectiveAdd, srcMult, srcAdditiveMult);
    }

    /// <summary>
    /// Layer 1 同源构造开天镜像终局 Boss（<c>DayStartPlayerMirror</c>）：
    /// 供 <see cref="RunEngine"/> 实战与 <see cref="BazaarServer.Advisor.AdvisorService"/> 军师预览共享唯一真源，
    /// 彻底杜绝军师误读静态 3600 血兜底怪。
    /// </summary>
    public static PlayerState BuildDayStartMirrorBossPlayer(
        CardTemplate encTpl,
        PlayerState? frozenDayStartSnapshot,
        PlayerState currentPlayer,
        GameDataRepository repo,
        Func<PlayerState>? t1FallbackBuilder = null)
    {
        ArgumentNullException.ThrowIfNull(encTpl);
        ArgumentNullException.ThrowIfNull(currentPlayer);
        ArgumentNullException.ThrowIfNull(repo);

        PlayerState source;
        // #6394 根治：允许合法 1 卡单核构筑正常镜像自身，仅在真正空盘（0 卡）时回退 T1 幽灵兜底
        if (frozenDayStartSnapshot != null && frozenDayStartSnapshot.Hand.Cards.Count >= 1)
        {
            source = frozenDayStartSnapshot;
        }
        else if (currentPlayer.Hand.Cards.Count >= 1)
        {
            source = currentPlayer;
        }
        else
        {
            source = t1FallbackBuilder?.Invoke() ?? currentPlayer;
        }

        double hpMult = encTpl.ModBossHpMultiplier is > 0.1 ? encTpl.ModBossHpMultiplier.Value : 1.25;
        string displayName = encTpl.Localization?.Title?.Text ?? "镜中之我";
        var boss = ClonePlayerStateForMirrorSnapshot(
            source,
            playerId: "mirror_boss",
            displayName: displayName,
            hpMultiplier: hpMult,
            cardIdPrefix: "mir_boss_");

        if (encTpl.ModBossBonusSkillIds is { Count: > 0 })
        {
            var existing = new HashSet<string>(boss.Skills.Select(s => s.Template.Id), StringComparer.OrdinalIgnoreCase);
            int bonusIdx = boss.Skills.Count;
            foreach (var bonusSkId in encTpl.ModBossBonusSkillIds)
            {
                if (string.IsNullOrWhiteSpace(bonusSkId) || !existing.Add(bonusSkId.Trim())) continue;
                var skTpl = repo.GetCard(bonusSkId.Trim());
                if (skTpl == null) continue;
                var tier = SpawnQueryEngine.ClampToSupportedTier(skTpl, CardTier.Legendary);
                string instId = $"mir_boss_bonus_sk_{bonusIdx++}";
                boss.Skills.Add(new CardInstance(skTpl, tier, null, instId));
            }
        }

        boss.Skills.RemoveAll(s => MonsterPool.IsBlockedDebugOrBlankArtSkill(s.Template));
        boss.PrepareForCombat();
        return boss;
    }
}
