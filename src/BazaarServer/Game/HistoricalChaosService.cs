using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Mods;
using BazaarCore.Runtime;
using BazaarGameShared.Domain.Core.Types;
using BazaarServer.Data;
using BazaarServer.Mods;

namespace BazaarServer.Game;

/// <summary>
/// V4「版本乱战（version_chaos）」全局突变词条与「时空回溯档案馆」统一服务：
/// 1. 提供与沙盒历史热切同源的单一 <see cref="RebindCardsForHistoricalOverrides"/> 重绑入口（含跨尺寸无损重排与灵魂缝合还原）；
/// 2. 驱动每日全库历史版本洗牌、20% 概率「黄金怀旧日」与最右「版本定格锚」/「永恒时空钉」保护；
/// 3. 驱动档案馆 H3 摇号机（费用 2→4→8→16→32... 翻倍）与 H5 永恒时空钉永久锁版 +25% 远古觉醒加成。
/// </summary>
public static class HistoricalChaosService
{
    /// <summary>官方内置奇境扩展包「版本定格锚」模板 ID。</summary>
    public const string VersionAnchorTemplateId = "wonderland-expeditions:item_version_anchor";

    /// <summary>黄金怀旧日默认触发概率（20%）。</summary>
    public const double GoldenNostalgiaChance = 0.20;

    /// <summary>永恒时空钉远古觉醒强化核心输出/护盾属性键集。</summary>
    private static readonly string[] AwakeningOutputKeys =
    [
        "DamageAmount",
        "ShieldApplyAmount",
        "BurnApplyAmount",
        "PoisonApplyAmount",
        "HealAmount"
    ];

    /// <summary>
    /// 供 <c>SandboxEngineService</c> 与 <c>HistoricalChaosService</c> 共享的唯一全盘历史版本重绑入口：
    /// 遍历对局内全部 Item / Skill，将 <see cref="CardInstance"/> 绑定至 <paramref name="newRepo"/> 对应模板，
    /// 完整保留三层附魔（严守 Rule I）、三层属性修正、合法可见标签（严守 Layer 1 禁写 Tiny）、方向反转、灵魂缝合与跨尺寸无损重排。
    /// </summary>
    public static int RebindCardsForHistoricalOverrides(
        RunState run,
        GameDataRepository newRepo,
        ICollection<string>? tierChangedCardIds = null)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(newRepo);

        int maxSlots = run.GetMaxEnchantmentSlots();
        int reboundCount = 0;

        var resizedHandItems = new List<(RunState.CardEntry Entry, int PreferredSlot)>();
        var resizedStashItems = new List<(RunState.CardEntry Entry, int PreferredSlot)>();

        foreach (var entry in run.Cards.Values)
        {
            if (entry.CoreCard == null)
                continue;
            if (entry.Type != ECardType.Item && entry.Type != ECardType.Skill)
                continue;

            string coreTplId = RunState.ResolveCoreTemplateId(entry);
            var newTpl = newRepo.GetCard(coreTplId);
            if (newTpl == null)
                continue;

            var oldCore = entry.CoreCard;
            var oldSize = entry.Size;
            var prevEntryTier = entry.Tier;
            var clampedTier = SpawnQueryEngine.ClampToSupportedTier(newTpl, oldCore.Tier);

            var rebound = new CardInstance(newTpl, clampedTier, enchantment: null, instanceId: entry.InstanceId);

            // 严守 Rule I：全部附魔恢复均走 CardInstance.TryApplyEnchantmentUnified
            if (entry.Type == ECardType.Item)
            {
                for (int i = oldCore.PermanentExtraEnchantments.Count - 1; i >= 0; i--)
                {
                    string extraEnch = oldCore.PermanentExtraEnchantments[i];
                    if (!string.IsNullOrWhiteSpace(extraEnch))
                        rebound.TryApplyEnchantmentUnified(extraEnch, DurationTarget.Permanent, maxSlots, preventOverride: false);
                }
                if (!string.IsNullOrWhiteSpace(oldCore.PermanentEnchantment))
                    rebound.TryApplyEnchantmentUnified(oldCore.PermanentEnchantment, DurationTarget.Permanent, maxSlots, preventOverride: false);

                for (int i = oldCore.DayExtraEnchantments.Count - 1; i >= 0; i--)
                {
                    string dayEnch = oldCore.DayExtraEnchantments[i];
                    if (!string.IsNullOrWhiteSpace(dayEnch))
                        rebound.TryApplyEnchantmentUnified(dayEnch, DurationTarget.Day, maxSlots, preventOverride: false);
                }
                if (!string.IsNullOrWhiteSpace(oldCore.DayEnchantment))
                    rebound.TryApplyEnchantmentUnified(oldCore.DayEnchantment, DurationTarget.Day, maxSlots, preventOverride: false);

                for (int i = oldCore.HourExtraEnchantments.Count - 1; i >= 0; i--)
                {
                    string hourEnch = oldCore.HourExtraEnchantments[i];
                    if (!string.IsNullOrWhiteSpace(hourEnch))
                        rebound.TryApplyEnchantmentUnified(hourEnch, DurationTarget.Hour, maxSlots, preventOverride: false);
                }
                if (!string.IsNullOrWhiteSpace(oldCore.HourEnchantment))
                    rebound.TryApplyEnchantmentUnified(oldCore.HourEnchantment, DurationTarget.Hour, maxSlots, preventOverride: false);
            }

            // 恢复永久/日/小时属性修正（防原版 Small 历史态残留 Tiny 属性）
            foreach (var kv in oldCore.PermanentAdd)
            {
                if (string.Equals(kv.Key, "Tiny", StringComparison.OrdinalIgnoreCase) && newTpl.CardSize == CardSize.Small)
                    continue;
                rebound.PermanentAdd[kv.Key] = kv.Value;
            }
            foreach (var kv in oldCore.PermanentMult) rebound.PermanentMult[kv.Key] = kv.Value;
            foreach (var kv in oldCore.PermanentAdditiveMult) rebound.PermanentAdditiveMult[kv.Key] = kv.Value;
            foreach (var kv in oldCore.DayAdd)
            {
                if (string.Equals(kv.Key, "Tiny", StringComparison.OrdinalIgnoreCase) && newTpl.CardSize == CardSize.Small)
                    continue;
                rebound.DayAdd[kv.Key] = kv.Value;
            }
            foreach (var kv in oldCore.DayMult) rebound.DayMult[kv.Key] = kv.Value;
            foreach (var kv in oldCore.DayAdditiveMult) rebound.DayAdditiveMult[kv.Key] = kv.Value;
            foreach (var kv in oldCore.HourAdd)
            {
                if (string.Equals(kv.Key, "Tiny", StringComparison.OrdinalIgnoreCase) && newTpl.CardSize == CardSize.Small)
                    continue;
                rebound.HourAdd[kv.Key] = kv.Value;
            }
            foreach (var kv in oldCore.HourMult) rebound.HourMult[kv.Key] = kv.Value;
            foreach (var kv in oldCore.HourAdditiveMult) rebound.HourAdditiveMult[kv.Key] = kv.Value;

            // 严守 Layer 1 标签防火墙：仅保留合法可见标签，禁写 Tiny
            foreach (string tag in oldCore.ExtraTags)
            {
                if (CardTagContract.TryAcceptVisibleTag(tag))
                    rebound.ExtraTags.Add(tag.Trim());
            }
            foreach (string tag in oldCore.PermanentRemovedTags) rebound.PermanentRemovedTags.Add(tag);
            foreach (string tag in oldCore.DayTags)
            {
                if (CardTagContract.TryAcceptVisibleTag(tag))
                    rebound.DayTags.Add(tag.Trim());
            }
            foreach (string tag in oldCore.DayRemovedTags) rebound.DayRemovedTags.Add(tag);
            foreach (string tag in oldCore.HourTags)
            {
                if (CardTagContract.TryAcceptVisibleTag(tag))
                    rebound.HourTags.Add(tag.Trim());
            }
            foreach (string tag in oldCore.HourRemovedTags) rebound.HourRemovedTags.Add(tag);

            rebound.IsDirectionReversed = oldCore.IsDirectionReversed;
            if (oldCore.SizeOverride.HasValue)
                rebound.SizeOverride = oldCore.SizeOverride;
            if (oldCore.BaseTagsOverride is { Count: > 0 })
                rebound.BaseTagsOverride = new List<string>(oldCore.BaseTagsOverride);

            // 仅当新模板仍具备 Quests 定义时才保留已完成的同名任务，无任务历史版彻底清除幽灵任务
            if (newTpl.Quests is { Count: > 0 })
            {
                var validQuestKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int qi = 0; qi < newTpl.Quests.Count; qi++)
                {
                    var q = newTpl.Quests[qi];
                    if (q?.Entries == null) continue;
                    for (int ei = 0; ei < q.Entries.Count; ei++)
                    {
                        string attrType = q.Entries[ei]?.AttributeType?.Trim() ?? string.Empty;
                        if (!string.IsNullOrEmpty(attrType))
                            validQuestKeys.Add(attrType);
                    }
                }
                bool anyCompleted = false;
                foreach (string qid in oldCore.CompletedQuests)
                {
                    if (validQuestKeys.Contains(qid))
                    {
                        rebound.CompletedQuests.Add(qid);
                        anyCompleted = true;
                    }
                }
                foreach (var kv in oldCore.QuestProgress)
                {
                    if (validQuestKeys.Contains(kv.Key))
                        rebound.QuestProgress[kv.Key] = kv.Value;
                }
                if (anyCompleted)
                    rebound.RebuildTierAndEnchantmentData();
            }
            else
            {
                entry.SyncedCompletedQuests.Clear();
            }

            // V4 无损保留灵魂缝合状态
            var graftedSnapshot = oldCore.GraftedData ?? entry.GraftedData;
            if (graftedSnapshot != null)
            {
                RunState.RestoreGraftedStateOnCoreCard(rebound, graftedSnapshot, newRepo);
            }

            rebound.MarkAttributeDirty();
            rebound.StartSlot = oldCore.StartSlot;

            var newSize = entry.Type == ECardType.Skill
                ? ShopEngine.ParseSize(newTpl.Size)
                : ToEntryCardSize(rebound.EffectiveSize);
            var newEntryTier = ShopEngine.ParseTier(rebound.Tier.ToString());
            bool tierChanged = newEntryTier != prevEntryTier;
            entry.Tier = newEntryTier;
            entry.Size = newSize;
            entry.BindAlignedCoreCard(rebound);
            EnchantmentConvergenceHub.RegisterEntryEnchantmentState(run, entry, bumpRevisionIfMultiEnchant: false);

            // Bug J 根治：历史版本重绑（跨日版本乱战/摇号/奇境预抽）后必须同步刷新标准买卖价、全量有效属性、标签与强推字典，
            // 并收集品阶被钳制变更的玩家卡牌 ID 供上游向客户端发射 GameSimEventCardUpgraded，防止客户端 Tier/属性与服务端脱节导致商店融合卡死。
            var stdPrices = newRepo.GameMode.StandardPrices;
            if (entry.Type == ECardType.Item)
            {
                var baseSize = ShopEngine.ParseSize(rebound.Template.Size);
                var (buy, sell) = ShopEngine.PriceFor(baseSize, newEntryTier, stdPrices);
                if (!entry.IsFreeCandidate)
                    entry.Attributes[ECardAttributeType.BuyPrice] = buy;
                if (!rebound.BaseAttributes.ContainsKey("SellPrice") && !rebound.PermanentAdd.ContainsKey("SellPrice"))
                    entry.Attributes[ECardAttributeType.SellPrice] = sell;
            }
            else if (entry.Type == ECardType.Skill)
            {
                if (!entry.IsFreeCandidate)
                    entry.Attributes[ECardAttributeType.BuyPrice] = stdPrices.GetSkillBuyPrice(rebound.Tier);
                entry.Attributes[ECardAttributeType.SellPrice] = stdPrices.GetSkillSellPrice(rebound.Tier);
            }
            _ = run.SyncEntryFromCoreCardAndDiff(entry, stdPrices, emitAuraRefreshEvent: false);
            foreach (var (attrType, attrVal) in entry.Attributes)
                entry.PendingForceSyncAttributes[attrType] = attrVal;
            if (tierChanged && entry.Owner == ECombatantId.Player)
                tierChangedCardIds?.Add(entry.InstanceId);

            if (entry.Type == ECardType.Item && entry.Owner == ECombatantId.Player)
            {
                int prefSlot = entry.Socket.HasValue
                    ? Math.Clamp((int)entry.Socket.Value, 0, 9)
                    : Math.Clamp(oldCore.StartSlot, 0, 9);
                if (entry.Section == EInventorySection.Hand)
                {
                    run.HandGrid.Remove(oldCore);
                    if (newSize == oldSize && run.HandGrid.TryPlaceOrShift(rebound, prefSlot))
                    {
                        entry.Socket = (EContainerSocketId)Math.Clamp(rebound.StartSlot, 0, 9);
                    }
                    else
                    {
                        resizedHandItems.Add((entry, prefSlot));
                    }
                }
                else if (entry.Section == EInventorySection.Stash)
                {
                    run.StashGrid.Remove(oldCore);
                    if (newSize == oldSize && run.StashGrid.TryPlaceOrShift(rebound, prefSlot))
                    {
                        entry.Socket = (EContainerSocketId)Math.Clamp(rebound.StartSlot, 0, 9);
                    }
                    else
                    {
                        resizedStashItems.Add((entry, prefSlot));
                    }
                }
            }

            reboundCount++;
        }

        // 处理跨尺寸变动（如 Small <-> Medium）：优先原位/挤位重排，放不下则退储藏箱
        foreach (var (entry, prefSlot) in resizedHandItems)
        {
            var card = entry.CoreCard!;
            if (run.HandGrid.TryPlaceOrShift(card, prefSlot)
                || run.HandGrid.TryPlaceWithDisplaceOrSwap(card, prefSlot)
                || run.HandGrid.TryAddAuto(card))
            {
                entry.Section = EInventorySection.Hand;
                entry.Socket = (EContainerSocketId)Math.Clamp(card.StartSlot, 0, 9);
            }
            else if (run.StashGrid.TryAddAuto(card))
            {
                entry.Section = EInventorySection.Stash;
                entry.Socket = (EContainerSocketId)Math.Clamp(card.StartSlot, 0, 9);
            }
        }

        foreach (var (entry, prefSlot) in resizedStashItems)
        {
            var card = entry.CoreCard!;
            if (run.StashGrid.TryPlaceOrShift(card, prefSlot)
                || run.StashGrid.TryPlaceWithDisplaceOrSwap(card, prefSlot)
                || run.StashGrid.TryAddAuto(card))
            {
                entry.Section = EInventorySection.Stash;
                entry.Socket = (EContainerSocketId)Math.Clamp(card.StartSlot, 0, 9);
            }
            else if (run.HandGrid.TryAddAuto(card))
            {
                entry.Section = EInventorySection.Hand;
                entry.Socket = (EContainerSocketId)Math.Clamp(card.StartSlot, 0, 9);
            }
        }

        return reboundCount;
    }

    /// <summary>计算时空回溯档案馆 H3 摇号机当前费用（2 → 4 → 8 → 16 → 32...）。</summary>
    public static int ComputeVersionRerollCost(int rerollCount)
        => 2 << Math.Clamp(rerollCount, 0, 10);

    /// <summary>判断玩家当前是否受「版本定格锚」或「版本乱战」最右侧保护。</summary>
    public static bool HasRightmostAnchorProtection(RunState run)
    {
        if (run == null) return false;
        if (run.CustomRules?.HasMutator(MutatorCatalog.VersionChaos) == true)
            return true;
        foreach (var entry in run.Cards.Values)
        {
            if (entry.Owner != ECombatantId.Player || entry.Type != ECardType.Item)
                continue;
            string tplId = RunState.ResolveCoreTemplateId(entry);
            if (string.Equals(tplId, VersionAnchorTemplateId, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>定位当前玩家手牌区（Hand）最右侧物品条目（忽略版本定格锚自身优先保护紧邻实体，若只有锚则取锚）。</summary>
    public static RunState.CardEntry? FindRightmostHandItem(RunState run, bool excludeVersionAnchor = false)
    {
        if (run == null) return null;
        var handItems = run.Cards.Values
            .Where(c => c.Owner == ECombatantId.Player
                        && c.Type == ECardType.Item
                        && c.Section == EInventorySection.Hand)
            .OrderByDescending(c => c.Socket.HasValue ? (int)c.Socket.Value : -1)
            .ThenByDescending(c => c.InstanceId, StringComparer.Ordinal)
            .ToList();
        if (handItems.Count == 0)
            return null;
        if (excludeVersionAnchor)
        {
            var nonAnchor = handItems.FirstOrDefault(c =>
                !string.Equals(RunState.ResolveCoreTemplateId(c), VersionAnchorTemplateId, StringComparison.OrdinalIgnoreCase));
            if (nonAnchor != null)
                return nonAnchor;
        }
        return handItems[0];
    }

    /// <summary>
    /// 构建「版本乱战（version_chaos）」每日全库历史版本覆写字典：
    /// 1. 20% 概率触发「黄金怀旧日」（偏爱最早经典/重做版本）；
    /// 2. 严格跳过 <see cref="RunState.PinnedHistoricalTemplates"/> 与受「版本定格锚」保护的最右侧物品模板；
    /// 3. 对其余全部具备 >=2 历史版本的可玩卡牌按确定性种子切换随机历史版本。
    /// </summary>
    public static Dictionary<string, string> BuildDailyVersionChaosOverrides(
        RunState run,
        HistoricalCardCatalog catalog,
        int day,
        out bool isGoldenNostalgiaDay,
        out string summaryZh,
        bool? forceGoldenNostalgia = null)
    {
        ArgumentNullException.ThrowIfNull(run);
        var nextOverrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (catalog == null || !catalog.IsLoaded)
        {
            isGoldenNostalgiaDay = false;
            summaryZh = "历史图鉴未加载，保持当前版本。";
            return nextOverrides;
        }

        int seed = HashCode.Combine(run.RunId ?? string.Empty, run.MasterSeed, day, "version_chaos_daily");
        var rng = new Random(seed);
        isGoldenNostalgiaDay = forceGoldenNostalgia ?? (rng.NextDouble() < GoldenNostalgiaChance);

        var protectedTids = new HashSet<string>(run.PinnedHistoricalTemplates, StringComparer.OrdinalIgnoreCase);
        if (HasRightmostAnchorProtection(run))
        {
            var rightmost = FindRightmostHandItem(run, excludeVersionAnchor: true);
            if (rightmost != null)
            {
                string rightTid = RunState.ResolveCoreTemplateId(rightmost);
                if (!string.IsNullOrWhiteSpace(rightTid))
                    protectedTids.Add(rightTid);
            }
        }

        // 先完整保留受保护卡牌的既有历史覆写（不切换、不丢失）
        var prevOverrides = run.CustomRules?.HistoricalCardOverrides;
        foreach (string ptid in protectedTids)
        {
            if (prevOverrides != null && prevOverrides.TryGetValue(ptid, out string? keptState) && !string.IsNullOrWhiteSpace(keptState))
            {
                nextOverrides[ptid] = keptState;
            }
        }

        // 聚合全库可选历史态：优先利用内存预设表做 O(1) 收集，再对玩家持有卡与缺失预设的条目按需补查详情
        var statesByTemplate = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var presets = catalog.GetPresets();
        for (int pi = 0; pi < presets.Count; pi++)
        {
            var p = presets[pi];
            if (p?.Overrides == null) continue;
            foreach (var (tid, sk) in p.Overrides)
            {
                if (string.IsNullOrWhiteSpace(tid) || string.IsNullOrWhiteSpace(sk)) continue;
                if (string.Equals(sk, "current", StringComparison.OrdinalIgnoreCase)) continue;
                if (!statesByTemplate.TryGetValue(tid, out var list))
                {
                    list = new List<string>(4);
                    statesByTemplate[tid] = list;
                }
                if (!list.Contains(sk, StringComparer.OrdinalIgnoreCase))
                    list.Add(sk);
            }
        }

        // 确保玩家手牌/背包里所有带历史记录的卡牌都从详情加载全部可玩旧版，保证切换丰富度
        var ownedTids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in run.Cards.Values)
        {
            if (entry.Owner != ECombatantId.Player || entry.Type is not (ECardType.Item or ECardType.Skill))
                continue;
            string tid = RunState.ResolveCoreTemplateId(entry);
            if (!string.IsNullOrWhiteSpace(tid))
                ownedTids.Add(tid);
        }

        var entries = catalog.GetEntries();
        bool scanAllDetails = statesByTemplate.Count == 0;
        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            if (e == null || string.IsNullOrWhiteSpace(e.TemplateId)) continue;
            if (e.VersionCount < 2 && !e.HasHistory) continue;
            if (!scanAllDetails && !ownedTids.Contains(e.TemplateId))
                continue;

            if (!catalog.TryGetCardDetail(e.TemplateId, out var detail) || detail == null)
                continue;
            for (int r = 0; r < detail.Revisions.Count; r++)
            {
                var rev = detail.Revisions[r];
                if (rev == null || rev.IsCurrent || !rev.IsPlayable || string.IsNullOrWhiteSpace(rev.StateKey))
                    continue;
                if (!statesByTemplate.TryGetValue(e.TemplateId, out var list))
                {
                    list = new List<string>(4);
                    statesByTemplate[e.TemplateId] = list;
                }
                if (!list.Contains(rev.StateKey, StringComparer.OrdinalIgnoreCase))
                    list.Add(rev.StateKey);
            }
        }

        int switchedCount = 0;
        var sortedTids = statesByTemplate.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();
        for (int i = 0; i < sortedTids.Count; i++)
        {
            string tid = sortedTids[i];
            if (protectedTids.Contains(tid))
                continue;
            var candidates = statesByTemplate[tid];
            if (candidates.Count == 0)
                continue;

            string? prevSk = prevOverrides != null && prevOverrides.TryGetValue(tid, out var ps) ? ps : null;
            string chosen;
            if (isGoldenNostalgiaDay)
            {
                // 黄金怀旧日优先选用最早的经典历史态
                chosen = candidates[0];
            }
            else if (candidates.Count > 1 && !string.IsNullOrWhiteSpace(prevSk))
            {
                var diffPool = candidates.Where(s => !string.Equals(s, prevSk, StringComparison.OrdinalIgnoreCase)).ToList();
                chosen = diffPool.Count > 0 ? diffPool[rng.Next(diffPool.Count)] : candidates[rng.Next(candidates.Count)];
            }
            else
            {
                chosen = candidates[rng.Next(candidates.Count)];
            }

            nextOverrides[tid] = chosen;
            switchedCount++;
        }

        summaryZh = isGoldenNostalgiaDay
            ? $"黄金怀旧日降临！第 {day} 天已将 {switchedCount} 张卡牌回溯至经典旧版（受保护 {protectedTids.Count} 张）。"
            : $"版本乱战第 {day} 天：已将 {switchedCount} 张卡牌随机切换至历史版本（受保护 {protectedTids.Count} 张）。";

        return nextOverrides;
    }

    /// <summary>为单个模板随机抽取一个不同于 <paramref name="excludeStateKey"/> 的可玩历史版本。</summary>
    public static bool TryPickRandomHistoricalRevision(
        HistoricalCardCatalog catalog,
        string templateId,
        string? excludeStateKey,
        Random rng,
        out string? stateKey,
        out string? versionLabel)
    {
        stateKey = null;
        versionLabel = null;
        if (catalog == null || !catalog.IsLoaded || string.IsNullOrWhiteSpace(templateId))
            return false;
        if (!catalog.TryGetCardDetail(templateId.Trim(), out var detail) || detail == null)
            return false;

        var playable = detail.Revisions
            .Where(r => r != null && !r.IsCurrent && r.IsPlayable && !string.IsNullOrWhiteSpace(r.StateKey))
            .ToList();
        if (playable.Count == 0)
            return false;

        var filtered = !string.IsNullOrWhiteSpace(excludeStateKey)
            ? playable.Where(r => !string.Equals(r.StateKey, excludeStateKey, StringComparison.OrdinalIgnoreCase)).ToList()
            : playable;
        var pool = filtered.Count > 0 ? filtered : playable;
        var chosen = pool[rng.Next(pool.Count)];
        stateKey = chosen.StateKey;
        versionLabel = !string.IsNullOrWhiteSpace(chosen.VersionRange)
            ? chosen.VersionRange
            : (!string.IsNullOrWhiteSpace(chosen.VersionTag) ? chosen.VersionTag : chosen.StateKey);
        return true;
    }

    /// <summary>
    /// 档案馆 H5「永恒时空钉」：把当前手牌最右侧物品模板永久钉死在当前版本，并赋予核心输出/护盾属性 +25% 远古觉醒加成。
    /// </summary>
    public static bool TryPinRightmostHistoricalForever(
        RunState run,
        GameDataRepository repo,
        out RunState.CardEntry? pinnedEntry,
        out string messageZh)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(repo);

        pinnedEntry = FindRightmostHandItem(run, excludeVersionAnchor: true);
        if (pinnedEntry == null)
        {
            messageZh = "当前手牌区没有可钉死的物品，改赠 10 金币作为时空补偿。";
            run.AddPlayerGold(10);
            return false;
        }

        string coreTplId = RunState.ResolveCoreTemplateId(pinnedEntry);
        run.PinnedHistoricalTemplates.Add(coreTplId);

        if (pinnedEntry.CoreCard != null)
        {
            var core = pinnedEntry.CoreCard;
            bool boostedAny = false;
            foreach (string key in AwakeningOutputKeys)
            {
                double cur = core.GetAttribute(key, repo.GameMode.StandardPrices);
                if (cur > 0)
                {
                    double bonus = Math.Max(1.0, Math.Round(cur * 0.25));
                    core.PermanentAdd[key] = core.PermanentAdd.GetValueOrDefault(key, 0.0) + bonus;
                    boostedAny = true;
                }
            }
            if (!boostedAny)
            {
                // 无直接输出/护盾属性的辅助卡给予 -15% 冷却或 +25% 价值保底觉醒
                double curCd = core.GetAttribute("CooldownMax", repo.GameMode.StandardPrices);
                if (curCd > 1200)
                {
                    double cdDelta = -Math.Round(curCd * 0.15);
                    core.PermanentAdd["CooldownMax"] = core.PermanentAdd.GetValueOrDefault("CooldownMax", 0.0) + cdDelta;
                }
                else
                {
                    core.PermanentAdd["SellPrice"] = core.PermanentAdd.GetValueOrDefault("SellPrice", 0.0) + 4.0;
                }
            }
            core.MarkAttributeDirty();
        }

        string title = pinnedEntry.CoreCard?.Template.DisplayTitle ?? coreTplId;
        messageZh = $"已用永恒时空钉永久锁死「{title}」当前版本，并赋予 +25% 远古觉醒加成！";
        return true;
    }

    private static ECardSize ToEntryCardSize(CardSize sz) => sz switch
    {
        CardSize.Large => ECardSize.Large,
        CardSize.Medium => ECardSize.Medium,
        _ => ECardSize.Small,
    };
}
