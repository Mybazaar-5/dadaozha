using System.Runtime.CompilerServices;
using System.Text.Json;
using BazaarCore.Data;
using BazaarCore.Models;
using BazaarServer.Game;
using Microsoft.Data.Sqlite;

namespace BazaarServer.Data;

/// <summary>
/// 野怪模板（来自 GameData.db 的 monsters 表）。
///
/// 结构（实测）：
///   { "Id": "...", "InternalName": "Flame Juggler", "Version": "5.0.0",
///     "Player": {
///        "Attributes": { "Prestige": 50, "HealthMax": 1200, "Level": 1, ... },
///        "Hand": { "UnlockedSlots": 252,
///                  "Items": [ { "SocketId": "Socket_2", "TemplateId": "24dc340b-...", "Tier": "Legendary", ... } ] },
///        "Skills": [ { "TemplateId": "...", "Tier": "Bronze", ... } ],
///        "Stash": { "Items": [ ... ] },
///        "SocketEffects": [ ... ] } }
/// </summary>
public sealed class MonsterTemplate
{
    public string Id { get; init; }
    public string InternalName { get; init; }
    public int Prestige { get; init; }
    public int HealthMax { get; init; }
    public int Level { get; init; }
    public Dictionary<string, int> Attributes { get; init; } = new();
    public List<MonsterItem> Items { get; init; } = new();
    /// <summary>野怪装备的专属圆形技能卡列表（来自 Player.Skills）。</summary>
    public List<MonsterItem> Skills { get; init; } = new();
    /// <summary>野怪背包物品列表（来自 Player.Stash.Items）。</summary>
    public List<MonsterItem> StashItems { get; init; } = new();
    public List<MonsterItem> SocketEffects { get; init; } = new();

    public sealed class MonsterItem
    {
        public string SocketId { get; init; }
        public string TemplateId { get; init; }
        public string Tier { get; init; }
        public string EnchantmentType { get; init; }
        /// <summary>该 item 在 Tier 下的额外属性覆盖（通常为空，用模板默认值）。</summary>
        public Dictionary<string, int> Attributes { get; init; } = new();
    }

    /// <summary>枚举该野怪可供胜利战利品池抽取的所有候选物品、专属技能与背包物品。</summary>
    public IEnumerable<MonsterItem> AllLootCandidates()
    {
        foreach (var it in Items) yield return it;
        foreach (var sk in Skills) yield return sk;
        foreach (var st in StashItems) yield return st;
    }
}

public static class MonsterPool
{
    /// <summary>
    /// 判断怪物模板名称是否属于测试/教学/调试/占位模板，供 MonsterPool 与 ShopEngine 统一过滤。
    /// </summary>
    public static bool IsExcludedDevOrTestMonsterName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        return name.Contains("PvP", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Tutorial", StringComparison.OrdinalIgnoreCase)
            || name.Contains("[DEBUG]", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Training Dummy", StringComparison.OrdinalIgnoreCase)
            || name.Contains("QA Test", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Sparring Partner", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Monster_Battle_Player_Template", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Skill Board Test", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Art Test", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Design Testing", StringComparison.OrdinalIgnoreCase)
            || name.Contains("LOADOUT TEMPLATE", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Greenheart", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Test Subject Alpha", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Big Bad Wolf", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Perf Stress", StringComparison.OrdinalIgnoreCase);
    }

    // P3-08：官方 GameData.db 已知 Never + 空 ArtKey 调试/占位技能 ID 集合（含非 [DEBUG] 命名的遗留占位卡 Virulent Research）
    private static readonly HashSet<string> OfficialKnownBlankArtPlaceholderSkillIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "11f9bd3f-4868-4554-bef9-ed19f685ad15", // [DEBUG] Tempo Cooldown Reduction
        "4ab58b91-0aab-48fd-9812-58a3fb2c93ed", // [DEBUG] TempoCostReduction
        "cc822ee3-0c6c-4ff9-9883-d451a27d433a", // [DEBUG] Rage Extender
        "d562bfda-d926-44da-9e64-95ce81e3e6a9", // SkillCard - Speed
        "e78b1599-ca80-47b0-b386-04ae403994d5", // Virulent Research
    };

    /// <summary>
    /// P3-08（RC-OFFICIAL-BLANK-SKILL-ARTKEY）：精准判断技能模板是否为应被服务端过滤的官方空图调试/占位技能
    /// （Type=="Skill"、ArtKey 为空，且属于 [DEBUG] / "SkillCard -" 占位命名或官方已知空图占位技能如 Virulent Research），
    /// 绝不误杀玩家已持有或测试/Mod 显式挂载的普通合成技能。
    /// </summary>
    public static bool IsBlockedDebugOrBlankArtSkill(BazaarCore.Models.CardTemplate? tpl)
    {
        if (tpl == null) return true;
        if (!string.Equals(tpl.Type, "Skill", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.IsNullOrWhiteSpace(tpl.ArtKey))
            return false;

        string name = tpl.InternalName ?? string.Empty;
        if (name.Contains("[DEBUG]", StringComparison.OrdinalIgnoreCase))
            return true;

        bool isNever = string.Equals(tpl.SpawningEligibility, "Never", StringComparison.OrdinalIgnoreCase);
        if (!isNever)
            return false;

        if (name.StartsWith("SkillCard -", StringComparison.OrdinalIgnoreCase))
            return true;
        if (!string.IsNullOrWhiteSpace(tpl.Id) && OfficialKnownBlankArtPlaceholderSkillIds.Contains(tpl.Id.Trim()))
            return true;
        if (string.Equals(name.Trim(), "Virulent Research", StringComparison.OrdinalIgnoreCase))
            return true;
        // S21+ 官方 DB 中所有 SpawningEligibility=="Never" 且显式为空字符串 ArtKey=""、具备官方 Localization 的未实装技能
        // （人工构造的合成测试卡 ArtKey=null/Localization=null 及 Mod 自定义卡 IsCustomModCard=true 绝不误杀）
        if (!tpl.IsCustomModCard && tpl.ArtKey != null && tpl.Localization?.Title != null)
            return true;

        return false;
    }

    /// <summary>P3-08：按模板 ID 查询仓库并判断是否为应过滤的空 ArtKey 调试技能。</summary>
    public static bool IsBlockedDebugOrBlankArtSkill(string? templateId, GameDataRepository? repo)
    {
        if (string.IsNullOrWhiteSpace(templateId) || repo == null) return false;
        var tpl = repo.GetCard(templateId);
        return tpl != null && IsBlockedDebugOrBlankArtSkill(tpl);
    }

    /// <summary>
    /// 判断独立 MonsterTemplate 是否为可实战野怪（排除 20HP/10000HP 等占位怪与调试名）。
    /// </summary>
    public static bool IsPlayableMonsterTemplate(MonsterTemplate? monster)
    {
        if (monster == null) return false;
        if (IsExcludedDevOrTestMonsterName(monster.InternalName)) return false;
        return monster.HealthMax > 30 && monster.HealthMax < 10000;
    }

    /// <summary>
    /// 从权威仓库读取野怪遭遇的最大生命值（HealthMax）；不存在时返回 0。
    /// </summary>
    public static int GetMonsterHealthMax(CardPool.CardTemplate? enc, GameDataRepository repo)
    {
        if (enc == null || repo == null || string.IsNullOrEmpty(enc.MonsterTemplateId))
            return 0;
        if (repo.MonstersById.TryGetValue(enc.MonsterTemplateId, out var coreMonster) &&
            coreMonster.Player?.Attributes != null &&
            coreMonster.Player.Attributes.TryGetValue("HealthMax", out double hp))
        {
            return (int)Math.Round(hp);
        }
        return 0;
    }

    /// <summary>读取野怪遭遇卡的品阶枚举（Bronze &lt; Silver &lt; Gold &lt; Diamond &lt; Legendary）。</summary>
    public static CardTier GetMonsterTier(CardPool.CardTemplate? enc)
        => TierHelper.ParseTier(enc?.StartingTier);

    /// <summary>
    /// 读取野怪遭遇的有效等级（优先使用卡表 MonsterLevel，其次回退怪物模板自身 Level，默认 1）。
    /// </summary>
    public static int GetEffectiveMonsterLevel(CardPool.CardTemplate? enc, GameDataRepository repo)
    {
        if (enc == null) return 1;
        if (enc.MonsterLevel > 0) return enc.MonsterLevel;
        if (repo != null &&
            !string.IsNullOrEmpty(enc.MonsterTemplateId) &&
            repo.MonstersById.TryGetValue(enc.MonsterTemplateId, out var coreMonster) &&
            coreMonster.Player?.Attributes != null &&
            coreMonster.Player.Attributes.TryGetValue("Level", out double lv) &&
            lv > 0)
        {
            return (int)Math.Round(lv);
        }
        return 1;
    }

    /// <summary>
    /// 官方 GameData.db 中虽标注 SpawningEligibility="Always"、但实为事件/远征独占的非常规 PvE 野怪兜底集合：
    /// - b988bbe5（Aleppa Tantius）：Stelle 专属单次奇遇 Family Reunion（d0697c4c）独占怪；
    /// - 2048fa32（Bananniboss）：微型世界远征 Day 10 Hour 4 首领基础卡（与 GuidOnly 远征版 1a3f7d6a 共享同一 MonsterTemplateId）。
    /// </summary>
    public static readonly IReadOnlySet<string> KnownEventOrExpeditionExclusiveCombatIds =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "b988bbe5-35cf-445e-bea5-ec54b8daf54a", // Aleppa Tantius (Family Reunion, Stelle-only)
            "2048fa32-9254-4858-8ec4-ad2815977e0b", // Bananniboss (Tiny World Expedition Boss base card)
        };

    private static readonly ConditionalWeakTable<CardPool, HashSet<string>> EventOrExpeditionExclusiveCache = new();

    /// <summary>
    /// 机制层判定某张 <c>CombatEncounter</c> 是否为事件/远征独占怪（严禁进入常规 Hour 3 PvE 三选一与回退野怪池）：
    /// 1. 命中已知事件/远征独占兜底集合；
    /// 2. 与任一非 Always 的远征（InternalName 含 Expedition）CombatEncounter 共享同一 MonsterTemplateId；
    /// 3. 仅被英雄专属（Heroes 非空且不含 Common）EventEncounter 引用、未被任何 Common 通用战斗事件引用。
    /// 注：显式事件入口（如 Family Reunion）、远征 ReplacementSet、BossRush 等路径使用 requireAlwaysSpawning: false 或按 ID 直发，不受影响。
    /// </summary>
    public static bool IsEventOrExpeditionExclusiveCombatEncounter(CardPool.CardTemplate? card, CardPool? pool)
    {
        if (card == null || string.IsNullOrWhiteSpace(card.Id))
            return false;
        if (KnownEventOrExpeditionExclusiveCombatIds.Contains(card.Id))
            return true;
        if (pool == null)
            return false;
        var excluded = EventOrExpeditionExclusiveCache.GetValue(pool, BuildEventOrExpeditionExclusiveCombatIds);
        return excluded.Contains(card.Id);
    }

    private static HashSet<string> BuildEventOrExpeditionExclusiveCombatIds(CardPool pool)
    {
        var excluded = new HashSet<string>(KnownEventOrExpeditionExclusiveCombatIds, StringComparer.OrdinalIgnoreCase);

        // 规则 1：收集所有非 Always 远征 CombatEncounter（如 [Tiny World Expedition] Bananniboss / [Jungle Expedition] *）的 MonsterTemplateId
        var expeditionMonsterTemplateIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var alwaysCombats = new List<CardPool.CardTemplate>();
        foreach (var c in pool.OfType("CombatEncounter"))
        {
            if (string.Equals(c.SpawningEligibility, "Always", StringComparison.OrdinalIgnoreCase))
            {
                alwaysCombats.Add(c);
                continue;
            }

            if (!string.IsNullOrWhiteSpace(c.MonsterTemplateId) &&
                !string.IsNullOrWhiteSpace(c.InternalName) &&
                c.InternalName.Contains("Expedition", StringComparison.OrdinalIgnoreCase))
            {
                expeditionMonsterTemplateIds.Add(c.MonsterTemplateId);
            }
        }

        if (expeditionMonsterTemplateIds.Count > 0)
        {
            foreach (var c in alwaysCombats)
            {
                if (!string.IsNullOrWhiteSpace(c.MonsterTemplateId) &&
                    expeditionMonsterTemplateIds.Contains(c.MonsterTemplateId))
                {
                    excluded.Add(c.Id);
                }
            }
        }

        // 规则 2：扫描所有 EventEncounter 的 SelectionContext.SpawnContext.Groups[*].Filters[*].Ids：
        // 若某张 Always CombatEncounter 仅被非 Common 英雄专属事件（如 Stelle 的 Family Reunion）引用，则视为事件独占怪。
        var alwaysCombatIdSet = new HashSet<string>(alwaysCombats.Select(c => c.Id), StringComparer.OrdinalIgnoreCase);
        var commonEventCombatIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var heroOnlyEventCombatIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var ev in pool.OfType("EventEncounter"))
        {
            var groups = ev.SelectionContext?.SpawnContext?.Groups;
            if (groups == null || groups.Count == 0) continue;

            bool isHeroExclusiveEvent = ev.Heroes is { Length: > 0 } &&
                !ev.Heroes.Any(h => string.Equals(h, "Common", StringComparison.OrdinalIgnoreCase));

            foreach (var grp in groups)
            {
                var filters = grp?.Filters;
                if (filters == null) continue;
                foreach (var flt in filters)
                {
                    var ids = flt?.Ids;
                    if (ids == null) continue;
                    foreach (var refId in ids)
                    {
                        if (string.IsNullOrWhiteSpace(refId) || !alwaysCombatIdSet.Contains(refId))
                            continue;
                        if (isHeroExclusiveEvent)
                            heroOnlyEventCombatIds.Add(refId);
                        else
                            commonEventCombatIds.Add(refId);
                    }
                }
            }
        }

        foreach (var id in heroOnlyEventCombatIds)
        {
            if (!commonEventCombatIds.Contains(id))
                excluded.Add(id);
        }

        return excluded;
    }

    /// <summary>
    /// 判断一张 <c>CombatEncounter</c> 卡牌是否为正式可实战野怪：
    /// 必须存在于 DB、通过资源白名单校验、非测试/教学/占位名、对应真实 MonsterTemplate 且拥有非空 Hand 盘面及合理 HP（31..9999）；
    /// 当 <paramref name="requireAlwaysSpawning"/> 为 true（常规 Hour 3 PvE 选怪与回退池）时，还必须为 Always 且非事件/远征独占怪。
    /// </summary>
    public static bool IsPlayableCombatEncounter(
        CardPool.CardTemplate? card,
        CardPool pool,
        GameDataRepository repo,
        bool requireAlwaysSpawning = true)
    {
        if (card == null || pool == null || repo == null)
            return false;
        if (!string.Equals(card.Type, "CombatEncounter", StringComparison.OrdinalIgnoreCase))
            return false;
        if (requireAlwaysSpawning)
        {
            if (!string.Equals(card.SpawningEligibility, "Always", StringComparison.OrdinalIgnoreCase))
                return false;
            if (IsEventOrExpeditionExclusiveCombatEncounter(card, pool))
                return false;
        }
        if (!pool.IsAssetValid(card.Id))
            return false;
        if (string.IsNullOrWhiteSpace(card.MonsterTemplateId) ||
            string.Equals(card.Id, ShopEngine.Hour6PvpCardId, StringComparison.OrdinalIgnoreCase))
            return false;
        if (CardPool.IsExcludedDevOrStoryTemplate(card) || IsExcludedDevOrTestMonsterName(card.InternalName))
            return false;
        if (!repo.MonstersById.TryGetValue(card.MonsterTemplateId, out var coreMonster))
            return false;
        if (IsExcludedDevOrTestMonsterName(coreMonster.InternalName))
            return false;
        if (coreMonster.Player?.Hand?.Items is not { Count: > 0 })
            return false;

        int hp = GetMonsterHealthMax(card, repo);
        return hp > 30 && hp < 10000;
    }

    /// <summary>
    /// 收集全库通过资产与实战校验的 <c>CombatEncounter</c> 池，并按可选 <paramref name="bannedIds"/> 过滤。
    /// </summary>
    public static List<CardPool.CardTemplate> CollectPlayableCombatEncounters(
        CardPool pool,
        GameDataRepository repo,
        ISet<string>? bannedIds = null)
    {
        var all = pool.OfType("CombatEncounter")
            .Where(c => IsPlayableCombatEncounter(c, pool, repo, requireAlwaysSpawning: true))
            .ToList();

        if (bannedIds is { Count: > 0 })
        {
            var unbanned = all.Where(c => !bannedIds.Contains(c.Id)).ToList();
            if (unbanned.Count > 0) return unbanned;
        }
        return all;
    }

    /// <summary>
    /// 返回 PvE 野怪遭遇卡的规范去重身份键（优先 MonsterTemplateId，缺省回退去品阶后缀的归一化名称或 Id），
    /// 彻底根治 GameData.db 中 9 对共享同一 MonsterTemplateId 的多品阶双卡（如 Ferros Khan Gold/Bronze、Oasis Guardian、Infernal 等）在三选一中同屏重复。
    /// </summary>
    public static string GetMonsterDedupKey(CardPool.CardTemplate? enc)
    {
        if (enc == null) return string.Empty;
        if (!string.IsNullOrWhiteSpace(enc.MonsterTemplateId))
            return "mt:" + enc.MonsterTemplateId.Trim();
        string rawName = !string.IsNullOrWhiteSpace(enc.InternalName) ? enc.InternalName : enc.Id;
        int parenIdx = rawName.IndexOf('(');
        string baseName = (parenIdx > 0 ? rawName[..parenIdx] : rawName).Trim();
        return string.IsNullOrWhiteSpace(baseName)
            ? "id:" + enc.Id
            : "name:" + baseName;
    }

    /// <summary>检查候选野怪是否与已选集合（含模板 ID 或规范怪物身份键）冲突。</summary>
    public static bool IsMonsterAlreadyUsed(CardPool.CardTemplate? enc, ISet<string> used)
    {
        if (enc == null) return true;
        if (used.Contains(enc.Id)) return true;
        string dedupKey = GetMonsterDedupKey(enc);
        return !string.IsNullOrEmpty(dedupKey) && used.Contains(dedupKey);
    }

    /// <summary>登记已选野怪的模板 ID 与规范怪物身份键，确保同池所有后续槽位均不会抽到同怪异阶变体。</summary>
    public static void MarkMonsterUsed(CardPool.CardTemplate? enc, ISet<string> used)
    {
        if (enc == null) return;
        used.Add(enc.Id);
        string dedupKey = GetMonsterDedupKey(enc);
        if (!string.IsNullOrEmpty(dedupKey))
            used.Add(dedupKey);
    }

    /// <summary>
    /// 当某一天的精选怪表因禁用或精简数据库不足时，按 V10/官方等级与血量梯度从 <see cref="MonsterPool"/> 全池中回退选怪。
    /// </summary>
    public static CardPool.CardTemplate? SelectSlotFallback(
        int day,
        EMonsterSlotTier slot,
        IReadOnlyList<CardPool.CardTemplate> all,
        HashSet<string> used,
        GameDataRepository repo,
        Random rng,
        ISet<string>? visitedTodayIds,
        int minLevel,
        int minHp,
        bool preferStrictlyHigherHp,
        CardTier minTier = CardTier.Bronze)
    {
        CardPool.CardTemplate? Pick(IReadOnlyList<CardPool.CardTemplate> primary, IReadOnlyList<CardPool.CardTemplate>? secondary = null)
        {
            var pool = primary.Where(c => !IsMonsterAlreadyUsed(c, used)).ToList();
            if (pool.Count == 0 && secondary != null)
                pool = secondary.Where(c => !IsMonsterAlreadyUsed(c, used)).ToList();
            if (pool.Count == 0) return null;

            if (visitedTodayIds is { Count: > 0 })
            {
                var unvisited = pool.Where(c => !visitedTodayIds.Contains(c.Id)).ToList();
                if (unvisited.Count > 0) pool = unvisited;
            }
            return pool[rng.Next(pool.Count)];
        }

        // V13.1 问题 #3：回退分桶目标品阶与等级严格对齐官方公式：
        //   · Day 1：Left=Lv1 Bronze / Mid=Lv1 Bronze / Right=Lv2 Silver；
        //   · Day 2..10：Left=Lv(D) Bronze / Mid=Lv(D+1) Silver / Right=Lv(D+2) Gold+；
        //   · Day 11：Left=Lv11 Silver / Mid=Lv12 Gold / Right=Lv13 Diamond+；
        //   · Day 12+：Left=Lv12 Gold / Mid=Lv13 Diamond / Right=Lv15 Legendary。
        CardTier desiredSlotTier = day switch
        {
            <= 1 => slot == EMonsterSlotTier.RightGold ? CardTier.Silver : CardTier.Bronze,
            11 => slot switch
            {
                EMonsterSlotTier.LeftBronze => CardTier.Silver,
                EMonsterSlotTier.MidSilver => CardTier.Gold,
                _ => CardTier.Diamond,
            },
            >= 12 => slot switch
            {
                EMonsterSlotTier.LeftBronze => CardTier.Gold,
                EMonsterSlotTier.MidSilver => CardTier.Diamond,
                _ => CardTier.Legendary,
            },
            _ => slot switch
            {
                EMonsterSlotTier.LeftBronze => CardTier.Bronze,
                EMonsterSlotTier.MidSilver => CardTier.Silver,
                _ => CardTier.Gold,
            },
        };

        bool allowHigherTierForSlot = slot == EMonsterSlotTier.RightGold;

        List<CardPool.CardTemplate> PreferTierAndMonotonic(IReadOnlyList<CardPool.CardTemplate> source)
        {
            var exactSlot = source
                .Where(c => GetMonsterTier(c) >= minTier
                         && (allowHigherTierForSlot ? GetMonsterTier(c) >= desiredSlotTier : GetMonsterTier(c) == desiredSlotTier))
                .ToList();
            if (exactSlot.Count > 0) return exactSlot;

            var monotonic = source.Where(c => GetMonsterTier(c) >= minTier).ToList();
            return monotonic.Count > 0 ? monotonic : source.ToList();
        }

        if (day <= 1)
        {
            return slot switch
            {
                EMonsterSlotTier.LeftBronze => Pick(
                    PreferTierAndMonotonic(all.Where(c => GetEffectiveMonsterLevel(c, repo) == 1 && GetMonsterTier(c) == CardTier.Bronze).ToList()),
                    PreferTierAndMonotonic(all.Where(c => GetEffectiveMonsterLevel(c, repo) == 1).ToList())),
                EMonsterSlotTier.MidSilver => Pick(
                    PreferTierAndMonotonic(all.Where(c => GetEffectiveMonsterLevel(c, repo) == 1 && GetMonsterTier(c) == CardTier.Bronze).ToList()),
                    PreferTierAndMonotonic(all.Where(c => GetEffectiveMonsterLevel(c, repo) is 1 or 2).ToList())),
                _ => Pick(
                    PreferTierAndMonotonic(all.Where(c => GetEffectiveMonsterLevel(c, repo) == 2 && GetMonsterTier(c) == CardTier.Silver).ToList()),
                    PreferTierAndMonotonic(all.Where(c => GetEffectiveMonsterLevel(c, repo) == 2).ToList())),
            };
        }

        int maxAvailLv = all.Count > 0 ? all.Max(c => GetEffectiveMonsterLevel(c, repo)) : Math.Max(day + 2, 15);
        List<CardPool.CardTemplate> GetBucketWithDirection(int targetLv, int dir)
        {
            for (int step = 0; step <= 4; step++)
            {
                int probe = targetLv + dir * step;
                if (probe >= 1 && probe <= maxAvailLv)
                {
                    var found = all.Where(c => GetEffectiveMonsterLevel(c, repo) == probe).ToList();
                    if (found.Count > 0) return found;
                }
                if (step > 0)
                {
                    int opp = targetLv - dir * step;
                    if (opp >= 1 && opp <= maxAvailLv)
                    {
                        var found = all.Where(c => GetEffectiveMonsterLevel(c, repo) == opp).ToList();
                        if (found.Count > 0) return found;
                    }
                }
            }
            return all.OrderBy(c => Math.Abs(GetEffectiveMonsterLevel(c, repo) - targetLv)).ToList();
        }

        var (targetLevel, dir) = day switch
        {
            11 => slot switch
            {
                EMonsterSlotTier.LeftBronze => (11, -1),
                EMonsterSlotTier.MidSilver => (12, -1),
                _ => (13, +1),
            },
            >= 12 => slot switch
            {
                EMonsterSlotTier.LeftBronze => (12, -1),
                EMonsterSlotTier.MidSilver => (13, -1),
                _ => (15, +1),
            },
            _ => slot switch
            {
                EMonsterSlotTier.LeftBronze => (day, -1),
                EMonsterSlotTier.MidSilver => (day + 1, -1),
                _ => (day + 2, +1),
            },
        };

        var bucket = GetBucketWithDirection(targetLevel, dir);
        var orderedPref = PreferTierAndMonotonic(
            bucket.Where(c => GetMonsterTier(c) >= minTier
                           && GetEffectiveMonsterLevel(c, repo) >= minLevel)
                  .ToList());
        if (orderedPref.Count == 0)
        {
            orderedPref = PreferTierAndMonotonic(
                all.Where(c => !IsMonsterAlreadyUsed(c, used)
                            && GetMonsterTier(c) >= minTier
                            && GetEffectiveMonsterLevel(c, repo) >= minLevel)
                   .OrderBy(c => Math.Abs(GetEffectiveMonsterLevel(c, repo) - targetLevel))
                   .Take(6)
                   .ToList());
        }
        return Pick(orderedPref, PreferTierAndMonotonic(bucket));
    }

    /// <summary>若过滤条件过于严苛导致槽位不足，按最接近当前天数补足剩余无重复战斗槽位。</summary>
    public static void FillMissingSlotsNearestDay(
        int day,
        int targetCount,
        List<CardPool.CardTemplate> slots,
        HashSet<string> used,
        IReadOnlyList<CardPool.CardTemplate> all,
        GameDataRepository repo)
    {
        if (slots.Count >= targetCount) return;
        var nearest = all
            .Where(c => !IsMonsterAlreadyUsed(c, used))
            .OrderBy(c => Math.Abs(GetEffectiveMonsterLevel(c, repo) - day))
            .ThenBy(c => GetMonsterHealthMax(c, repo))
            .ToList();
        foreach (var c in nearest)
        {
            if (slots.Count >= targetCount) break;
            if (!IsMonsterAlreadyUsed(c, used))
            {
                MarkMonsterUsed(c, used);
                slots.Add(c);
            }
        }
    }

    /// <summary>
    /// 直接从已单次加载的 <see cref="GameDataRepository"/> 映射全部野怪模板（零 SQLite IO 与零二次 JSON 反序列化）。
    /// </summary>
    public static List<MonsterTemplate> FromRepository(GameDataRepository repo)
    {
        ArgumentNullException.ThrowIfNull(repo);
        var list = new List<MonsterTemplate>(repo.MonstersById.Count);
        foreach (var core in repo.MonstersById.Values)
        {
            if (core == null || string.IsNullOrWhiteSpace(core.Id)) continue;
            var allPlayerAttrs = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            if (core.Player?.Attributes != null)
            {
                foreach (var kv in core.Player.Attributes)
                    allPlayerAttrs[kv.Key] = (int)Math.Round(kv.Value);
            }

            List<MonsterTemplate.MonsterItem> MapEntries(IReadOnlyList<MonsterCardEntry>? src, bool filterBlockedSkills = false)
            {
                var res = new List<MonsterTemplate.MonsterItem>(src?.Count ?? 0);
                if (src == null) return res;
                for (int i = 0; i < src.Count; i++)
                {
                    var it = src[i];
                    if (it == null || string.IsNullOrWhiteSpace(it.TemplateId)) continue;
                    if (filterBlockedSkills && IsBlockedDebugOrBlankArtSkill(it.TemplateId, repo)) continue;
                    var itemAttrs = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    if (it.Attributes != null)
                    {
                        foreach (var kv in it.Attributes)
                            itemAttrs[kv.Key] = (int)Math.Round(kv.Value);
                    }
                    res.Add(new MonsterTemplate.MonsterItem
                    {
                        SocketId = it.SocketId ?? string.Empty,
                        TemplateId = it.TemplateId,
                        Tier = it.Tier ?? "Bronze",
                        EnchantmentType = it.EnchantmentType ?? string.Empty,
                        Attributes = itemAttrs,
                    });
                }
                return res;
            }

            list.Add(new MonsterTemplate
            {
                Id = core.Id,
                InternalName = core.InternalName ?? string.Empty,
                Prestige = allPlayerAttrs.GetValueOrDefault("Prestige", 20),
                HealthMax = allPlayerAttrs.GetValueOrDefault("HealthMax", 100),
                Level = allPlayerAttrs.GetValueOrDefault("Level", 1),
                Attributes = allPlayerAttrs,
                Items = MapEntries(core.Player?.Hand?.Items),
                Skills = MapEntries(core.Player?.Skills, filterBlockedSkills: true),
                StashItems = MapEntries(core.Player?.Stash?.Items),
                SocketEffects = MapEntries(core.Player?.GetEffectiveSocketEffects()),
            });
        }
        Console.WriteLine($"[MonsterPool] (shared repo) mapped {list.Count} monsters (withSkills={list.Count(m => m.Skills.Count > 0)})");
        return list;
    }

    public static List<MonsterTemplate> Load(string dbPath)
    {
        var list = new List<MonsterTemplate>();
        if (!File.Exists(dbPath)) return list;

        using var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Id, Data FROM monsters";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            string id = r.GetString(0);
            byte[] blob = (byte[])r.GetValue(1);
            var m = Parse(id, System.Text.Encoding.UTF8.GetString(blob));
            if (m != null) list.Add(m);
        }
        Console.WriteLine($"[MonsterPool] loaded {list.Count} monsters (withSkills={list.Count(m => m.Skills.Count > 0)})");
        return list;
    }

    private static MonsterTemplate Parse(string id, string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var player = root.TryGetProperty("Player", out var p) ? p : default;

            var attrsEl = player.ValueKind == JsonValueKind.Object &&
                          player.TryGetProperty("Attributes", out var a) ? a : default;

            var allPlayerAttrs = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            if (attrsEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var kv in attrsEl.EnumerateObject())
                {
                    if (kv.Value.ValueKind == JsonValueKind.Number && kv.Value.TryGetInt32(out int av))
                        allPlayerAttrs[kv.Name] = av;
                }
            }

            int prestige = GetInt(attrsEl, "Prestige", 20);
            int health = GetInt(attrsEl, "HealthMax", 100);
            int level = GetInt(attrsEl, "Level", 1);

            var items = player.ValueKind == JsonValueKind.Object &&
                        player.TryGetProperty("Hand", out var hand) &&
                        hand.TryGetProperty("Items", out var itemsEl)
                ? ParseCardList(itemsEl)
                : new List<MonsterTemplate.MonsterItem>();

            var stashItems = player.ValueKind == JsonValueKind.Object &&
                             player.TryGetProperty("Stash", out var stash) &&
                             stash.TryGetProperty("Items", out var stashItemsEl)
                ? ParseCardList(stashItemsEl)
                : new List<MonsterTemplate.MonsterItem>();

            var skills = player.ValueKind == JsonValueKind.Object &&
                         player.TryGetProperty("Skills", out var skillsEl)
                ? ParseCardList(skillsEl)
                : new List<MonsterTemplate.MonsterItem>();

            var socketEffects = new List<MonsterTemplate.MonsterItem>();
            if (player.ValueKind == JsonValueKind.Object &&
                player.TryGetProperty("Socket", out var socketEl) &&
                socketEl.ValueKind == JsonValueKind.Object &&
                socketEl.TryGetProperty("Effects", out var nestedSeEl))
            {
                socketEffects.AddRange(ParseCardList(nestedSeEl));
            }
            if (player.ValueKind == JsonValueKind.Object &&
                player.TryGetProperty("SocketEffects", out var legacySeEl))
            {
                foreach (var legacyItem in ParseCardList(legacySeEl))
                {
                    bool dup = socketEffects.Any(x =>
                        string.Equals(x.SocketId, legacyItem.SocketId, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(x.TemplateId, legacyItem.TemplateId, StringComparison.OrdinalIgnoreCase));
                    if (!dup)
                        socketEffects.Add(legacyItem);
                }
            }

            return new MonsterTemplate
            {
                Id = id,
                InternalName = GetStr(root, "InternalName"),
                Prestige = prestige,
                HealthMax = health,
                Level = level,
                Attributes = allPlayerAttrs,
                Items = items,
                Skills = skills,
                StashItems = stashItems,
                SocketEffects = socketEffects,
            };
        }
        catch { return null; }
    }

    private static List<MonsterTemplate.MonsterItem> ParseCardList(JsonElement arr)
    {
        var list = new List<MonsterTemplate.MonsterItem>();
        if (arr.ValueKind != JsonValueKind.Array) return list;

        foreach (var it in arr.EnumerateArray())
        {
            if (it.ValueKind != JsonValueKind.Object) continue;
            var itemAttrs = new Dictionary<string, int>();
            if (it.TryGetProperty("Attributes", out var ia) && ia.ValueKind == JsonValueKind.Object)
            {
                foreach (var kv in ia.EnumerateObject())
                    if (kv.Value.ValueKind == JsonValueKind.Number && kv.Value.TryGetInt32(out int v))
                        itemAttrs[kv.Name] = v;
            }
            string tid = GetStr(it, "TemplateId");
            if (string.IsNullOrWhiteSpace(tid)) continue;
            list.Add(new MonsterTemplate.MonsterItem
            {
                SocketId = GetStr(it, "SocketId"),
                TemplateId = tid,
                Tier = GetStr(it, "Tier"),
                EnchantmentType = GetStr(it, "EnchantmentType"),
                Attributes = itemAttrs,
            });
        }
        return list;
    }

    private static string GetStr(JsonElement el, string name)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;

    private static int GetInt(JsonElement el, string name, int fallback)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) &&
           v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int i) ? i : fallback;
}
