using BazaarCore.Data;
using BazaarCore.Models;
using BazaarCore.Runtime;

namespace BazaarCore.Engine;

/// <summary>
/// 统一目标解析器：完整对齐官方 BazaarGameShared.dll 全部 11 种 TTarget*（卡片自身/分区/邻接/最边缘/随机/触发源/玩家相对或绝对目标）。
/// 内置深度安全 [ThreadStatic] 栈式缓冲池与原地优先级筛选，消除战斗与蒙特卡洛并发模拟中的高频小 List 与迭代器分配。
/// </summary>
public static class TargetResolver
{
    /// <summary>
    /// 镜渊倒转仪（Polarity Inverter）方向反转统一收口：
    /// 当施放/光环源卡牌 <paramref name="selfCard"/> 携带 <see cref="CardInstance.IsDirectionReversed"/> 时，
    /// 自动互换 LeftCard↔RightCard、AllLeftCards↔AllRightCards、LeftMost(Card)↔RightMost(Card)。
    /// </summary>
    public static string? NormalizeDirectionalMode(string? mode, CardInstance? selfCard)
    {
        if (string.IsNullOrEmpty(mode) || selfCard == null || !selfCard.IsDirectionReversed)
            return mode;
        return mode switch
        {
            "LeftCard" => "RightCard",
            "RightCard" => "LeftCard",
            "AllLeftCards" => "AllRightCards",
            "AllRightCards" => "AllLeftCards",
            "AllLeft" => "AllRight",
            "AllRight" => "AllLeft",
            "LeftMostCard" => "RightMostCard",
            "RightMostCard" => "LeftMostCard",
            "LeftMost" => "RightMost",
            "RightMost" => "LeftMost",
            _ => mode,
        };
    }

    private sealed class ThreadScratchPool
    {
        private const int MaxDepth = 8;
        private readonly List<(CardInstance Card, PlayerState Owner)>?[] _pairStack = new List<(CardInstance, PlayerState)>[MaxDepth];
        private int _pairDepth;

        private readonly List<CardInstance>?[] _cardStack = new List<CardInstance>[MaxDepth];
        private int _cardDepth;

        private readonly List<PlayerState>?[] _playerStack = new List<PlayerState>[MaxDepth];
        private int _playerDepth;

        // 仅在 SelectRandomByTargetingPrioritiesInPlace (effectiveTake > 1) 非重入叶子阶段复用
        public bool PriorityBucketsInUse;
        public readonly List<CardInstance> Tier0 = new(16);
        public readonly List<CardInstance> Tier1 = new(16);
        public readonly List<CardInstance> Tier2 = new(8);
        public readonly List<CardInstance> Tier3 = new(8);

        public List<(CardInstance Card, PlayerState Owner)> RentPairs(out bool pooled)
        {
            int d = _pairDepth;
            if (d < MaxDepth)
            {
                _pairDepth = d + 1;
                pooled = true;
                var list = _pairStack[d] ??= new List<(CardInstance, PlayerState)>(16);
                list.Clear();
                return list;
            }
            pooled = false;
            return new List<(CardInstance, PlayerState)>(16);
        }

        public void ReturnPairs(List<(CardInstance Card, PlayerState Owner)> list, bool pooled)
        {
            list.Clear();
            if (pooled) _pairDepth--;
        }

        public List<CardInstance> RentCards(out bool pooled)
        {
            int d = _cardDepth;
            if (d < MaxDepth)
            {
                _cardDepth = d + 1;
                pooled = true;
                var list = _cardStack[d] ??= new List<CardInstance>(16);
                list.Clear();
                return list;
            }
            pooled = false;
            return new List<CardInstance>(16);
        }

        public void ReturnCards(List<CardInstance> list, bool pooled)
        {
            list.Clear();
            if (pooled) _cardDepth--;
        }

        public List<PlayerState> RentPlayers(out bool pooled)
        {
            int d = _playerDepth;
            if (d < MaxDepth)
            {
                _playerDepth = d + 1;
                pooled = true;
                var list = _playerStack[d] ??= new List<PlayerState>(2);
                list.Clear();
                return list;
            }
            pooled = false;
            return new List<PlayerState>(2);
        }

        public void ReturnPlayers(List<PlayerState> list, bool pooled)
        {
            list.Clear();
            if (pooled) _playerDepth--;
        }
    }

    [ThreadStatic]
    private static ThreadScratchPool? t_pool;

    private static ThreadScratchPool Pool => t_pool ??= new ThreadScratchPool();

    internal static List<CardInstance> RentCardList(out bool pooled) => Pool.RentCards(out pooled);
    internal static void ReturnCardList(List<CardInstance> list, bool pooled) => Pool.ReturnCards(list, pooled);

    internal static List<PlayerState> RentPlayerList(out bool pooled) => Pool.RentPlayers(out pooled);
    internal static void ReturnPlayerList(List<PlayerState> list, bool pooled) => Pool.ReturnPlayers(list, pooled);

    public static PlayerState GetLocalPlayer(RuleExecutionContext ctx)
    {
        // 单人局外上下文下，SelfPlayer 始终代表当前正在结算的本地玩家，避免 PlayerId 为 GUID 时因默认值 "player" 失配
        if (ctx.Scope == RuleScope.OutOfCombat && !ctx.SelfPlayer.IsMonster)
            return ctx.SelfPlayer;
        if (string.Equals(ctx.SelfPlayer.PlayerId, ctx.LocalPlayerId, StringComparison.OrdinalIgnoreCase))
            return ctx.SelfPlayer;
        if (ctx.OpponentPlayer != null && string.Equals(ctx.OpponentPlayer.PlayerId, ctx.LocalPlayerId, StringComparison.OrdinalIgnoreCase))
            return ctx.OpponentPlayer;
        if (!ctx.SelfPlayer.IsMonster)
            return ctx.SelfPlayer;
        if (ctx.OpponentPlayer != null && !ctx.OpponentPlayer.IsMonster)
            return ctx.OpponentPlayer;
        return ctx.SelfPlayer;
    }

    private static PlayerState? GetEncounterPlayer(RuleExecutionContext ctx)
    {
        var local = GetLocalPlayer(ctx);
        return ReferenceEquals(local, ctx.SelfPlayer) ? ctx.OpponentPlayer : ctx.SelfPlayer;
    }

    private static PlayerState? GetRelativeOpponent(RuleExecutionContext ctx, PlayerState? targetingOwner)
    {
        var local = GetLocalPlayer(ctx);
        if (targetingOwner != null && !ReferenceEquals(targetingOwner, local))
            return local;
        return GetEncounterPlayer(ctx);
    }

    public static List<PlayerState> ResolvePlayers(RuleNode? target, RuleExecutionContext ctx)
    {
        var result = new List<PlayerState>(2);
        ResolvePlayersInto(target, ctx, result);
        return result;
    }

    /// <summary>将解析得到的玩家目标直接写入 <paramref name="result"/>，供 AuraEngine/求值器复用缓冲以消除高频 List 分配。</summary>
    internal static void ResolvePlayersInto(RuleNode? target, RuleExecutionContext ctx, List<PlayerState> result)
    {
        result.Clear();
        if (target == null)
        {
            result.Add(ctx.SelfPlayer);
            return;
        }

        string mode = target.TargetMode ?? string.Empty;

        switch (target.Type)
        {
            case "TTargetPlayerAbsolute":
            {
                var local = GetLocalPlayer(ctx);
                var enc = GetEncounterPlayer(ctx);
                if (mode.Equals("Encounter", StringComparison.OrdinalIgnoreCase)
                    || mode.Equals("Opponent", StringComparison.OrdinalIgnoreCase))
                {
                    if (enc != null) result.Add(enc);
                }
                else
                {
                    result.Add(local);
                }
                break;
            }

            case "TTargetPlayer":
            {
                if (ctx.SelfCard == null)
                    return;
                var owner = FindOwner(ctx.SelfCard, ctx);
                if (mode.Equals("Opponent", StringComparison.OrdinalIgnoreCase))
                {
                    var relOpp = GetRelativeOpponent(ctx, owner);
                    if (relOpp != null) result.Add(relOpp);
                }
                else if (mode.Equals("Both", StringComparison.OrdinalIgnoreCase))
                {
                    var local = GetLocalPlayer(ctx);
                    var enc = GetEncounterPlayer(ctx);
                    result.Add(local);
                    if (enc != null && !ReferenceEquals(enc, local))
                        result.Add(enc);
                }
                else if (mode.Equals("AbsolutePlayer", StringComparison.OrdinalIgnoreCase))
                {
                    result.Add(GetLocalPlayer(ctx));
                }
                else
                {
                    result.Add(owner);
                }
                break;
            }

            case "TTargetPlayerRelative":
            {
                if (ctx.SelfCard == null && ctx.ActiveExecution.ActionType == null)
                    return;
                var owner = ctx.SelfCard != null ? FindOwner(ctx.SelfCard, ctx) : ctx.SelfPlayer;
                if (mode.Equals("Opponent", StringComparison.OrdinalIgnoreCase))
                {
                    var relOpp = ctx.SelfCard != null ? GetRelativeOpponent(ctx, owner) : ctx.OpponentPlayer;
                    if (relOpp != null) result.Add(relOpp);
                }
                else
                {
                    result.Add(owner);
                }
                break;
            }

            default:
            {
                if (mode.Equals("Opponent", StringComparison.OrdinalIgnoreCase))
                {
                    if (ctx.OpponentPlayer != null) result.Add(ctx.OpponentPlayer);
                }
                else if (mode.Equals("Both", StringComparison.OrdinalIgnoreCase))
                {
                    result.Add(ctx.SelfPlayer);
                    if (ctx.OpponentPlayer != null && !ReferenceEquals(ctx.OpponentPlayer, ctx.SelfPlayer))
                        result.Add(ctx.OpponentPlayer);
                }
                else
                {
                    result.Add(ctx.SelfPlayer);
                }
                break;
            }
        }

        var cond = target.GetSingleCondition(GameDatabaseLoader.JsonOptions);
        if (cond == null || result.Count == 0)
            return;

        if (cond.Type is not ("TPlayerConditionalAnd" or "TPlayerConditionalOr" or "TPlayerConditionalAttributeHighest" or "TPlayerConditionalAttributeLowest"))
        {
            int write = 0;
            for (int i = 0; i < result.Count; i++)
            {
                if (ValueAndConditionEvaluator.EvaluatePlayerCondition(cond, result[i], ctx))
                    result[write++] = result[i];
            }
            if (write < result.Count)
                result.RemoveRange(write, result.Count - write);
            return;
        }

        var filtered = ValueAndConditionEvaluator.FilterPlayerCandidates(cond, result, ctx);
        result.Clear();
        for (int i = 0; i < filtered.Count; i++)
            result.Add(filtered[i]);
    }

    public static List<CardInstance> ResolveCards(RuleNode? target, RuleExecutionContext ctx, int? maxCount = null)
    {
        var result = new List<CardInstance>();
        ResolveCardsInto(target, ctx, result, maxCount);
        return result;
    }

    /// <summary>
    /// 将解析得到的卡牌目标写入调用方提供的 <paramref name="result"/>，
    /// 供 AuraEngine 与 ValueAndConditionEvaluator 复用缓冲，避免战斗高频调用产生细碎 List 与迭代器垃圾。
    /// </summary>
    internal static void ResolveCardsInto(RuleNode? target, RuleExecutionContext ctx, List<CardInstance> result, int? maxCount = null)
    {
        result.Clear();
        if (target == null) return;

        var cond = target.GetSingleCondition(GameDatabaseLoader.JsonOptions);
        bool excludeSelf = target.ExcludeSelf ?? false;
        string? actionType = ctx.ActiveExecution.ActionType;
        bool isRepairAction = string.Equals(actionType, "TActionCardRepair", StringComparison.Ordinal);
        bool isTransformDestroyedAction = string.Equals(actionType, "TActionCardTransformDestroyed", StringComparison.Ordinal);
        ScanStateConditions(cond, out bool hasDestroyedOrTransformedState, out bool hasDisabledState);
        bool includeDestroyed = hasDestroyedOrTransformedState || isTransformDestroyedAction || isRepairAction;
        bool includeDisabled = hasDisabledState || isRepairAction
                               || isTransformDestroyedAction || ctx.ActiveExecution.IncludeDisabledTargets;

        switch (target.Type)
        {
            case "TTargetCardSelf":
                if (ctx.SelfCard != null
                    && (includeDestroyed || !ctx.SelfCard.IsDestroyed)
                    && (includeDisabled || !ctx.SelfCard.IsDisabled))
                {
                    AddIfMatch(result, ctx.SelfCard, FindOwner(ctx.SelfCard, ctx), cond, ctx);
                }
                break;

            case "TTargetCardTriggerSource":
                if (ctx.TriggerSourceCard != null
                    && (!excludeSelf || !ReferenceEquals(ctx.TriggerSourceCard, ctx.SelfCard))
                    && (actionType == null || ((includeDestroyed || !ctx.TriggerSourceCard.IsDestroyed) && (includeDisabled || !ctx.TriggerSourceCard.IsDisabled))))
                {
                    AddIfMatch(result, ctx.TriggerSourceCard, FindOwner(ctx.TriggerSourceCard, ctx), cond, ctx);
                }
                break;

            case "TTargetCardTriggerTarget":
                if (ctx.TriggerTargetCard != null
                    && (!excludeSelf || !ReferenceEquals(ctx.TriggerTargetCard, ctx.SelfCard))
                    && (actionType == null || ((includeDestroyed || !ctx.TriggerTargetCard.IsDestroyed) && (includeDisabled || !ctx.TriggerTargetCard.IsDisabled))))
                {
                    AddIfMatch(result, ctx.TriggerTargetCard, FindOwner(ctx.TriggerTargetCard, ctx), cond, ctx);
                }
                break;

            case "TTargetCardOccupying":
                if (ctx.SelfCard != null
                    && ctx.SelfCard.StartSlot >= 0
                    && (includeDestroyed || !ctx.SelfCard.IsDestroyed)
                    && (includeDisabled || !ctx.SelfCard.IsDisabled))
                {
                    var owner = FindOwner(ctx.SelfCard, ctx);
                    int selfStart = ctx.SelfCard.StartSlot;
                    int selfEnd = selfStart + ctx.SelfCard.SlotWidth;
                    bool isSocketEffect = IsSocketEffectCard(ctx.SelfCard);
                    var pool = Pool;
                    var occ = pool.RentPairs(out bool pooled);
                    try
                    {
                        if (isSocketEffect)
                        {
                            // D1-P1-06：严格对齐官方 BazaarGameShared.TTargetCardOccupying（仅对 ctx.SelfCard 校验 cardStateFilter，占格目标仅过 Conditions）
                            var handCards = owner.Hand.Cards;
                            for (int i = 0; i < handCards.Count; i++)
                            {
                                var c = handCards[i];
                                if (ReferenceEquals(c, ctx.SelfCard) || c.StartSlot < 0) continue;
                                if (c.StartSlot < selfEnd && selfStart < c.StartSlot + c.SlotWidth)
                                    occ.Add((c, owner));
                            }
                        }
                        else
                        {
                            // 兼容已有单测：当由 Item 反查占据的 SocketEffect 时扫描同槽位 SocketEffects
                            var socketCards = owner.SocketEffects;
                            for (int i = 0; i < socketCards.Count; i++)
                            {
                                var c = socketCards[i];
                                if (ReferenceEquals(c, ctx.SelfCard) || c.StartSlot < 0) continue;
                                if (c.StartSlot < selfEnd && selfStart < c.StartSlot + c.SlotWidth)
                                    occ.Add((c, owner));
                            }
                        }

                        FilterCandidatePairs(occ, cond, ctx, result);
                    }
                    finally
                    {
                        pool.ReturnPairs(occ, pooled);
                    }
                }
                break;

            case "TTargetCardPositional":
            {
                if (ctx.SelfCard == null) break;
                var origin = target.Origin == "TriggerSource" ? ctx.TriggerSourceCard : ctx.SelfCard;
                var pool = Pool;
                var candidates = pool.RentCards(out bool cardsPooled);
                var pairs = pool.RentPairs(out bool pairsPooled);
                try
                {
                    if (origin != null)
                    {
                        var originOwner = FindOwner(origin, ctx);
                        AppendPositionalNeighbors(candidates, originOwner, origin, target.TargetMode, includeDestroyed, includeDisabled);
                    }

                    // D1-P1-06：严格对齐官方 BazaarGameShared.TTargetCardPositional.cs:33-37（IncludeOrigin 始终附加 ctx.SelfCard 且无前置 cardStateFilter，并与 MatchesCard 双向等价）
                    if (target.IncludeOrigin == true && !candidates.Contains(ctx.SelfCard))
                    {
                        candidates.Add(ctx.SelfCard);
                    }

                    for (int i = 0; i < candidates.Count; i++)
                        pairs.Add((candidates[i], FindOwner(candidates[i], ctx)));

                    FilterCandidatePairs(pairs, cond, ctx, result);
                }
                finally
                {
                    pool.ReturnPairs(pairs, pairsPooled);
                    pool.ReturnCards(candidates, cardsPooled);
                }
                break;
            }

            case "TTargetCardXMost":
            {
                var pool = Pool;
                var pairs = pool.RentPairs(out bool pooled);
                try
                {
                    AppendSectionPairs(pairs, target.TargetSection, ctx, excludeSelf, includeDestroyed, includeDisabled);
                    var activeSold = AbilityExecutor.GetActiveSoldCard(ctx);
                    // 过滤未入格卡（StartSlot < 0）及正在出售但尚未从分区摘除的卡牌，防止 -1 或已售卡抢占最左/最右目标
                    for (int i = pairs.Count - 1; i >= 0; i--)
                    {
                        var c = pairs[i].Card;
                        if (c.StartSlot < 0 || (activeSold != null && ReferenceEquals(c, activeSold)))
                            pairs.RemoveAt(i);
                    }
                    // 先滤条件 -> 按官方 TargetingPriorities 筛选最高非空优先级桶（P1-19）-> 再取最左/最右（对齐 TTargetCardXMost.cs:42-84）
                    FilterCandidatePairs(pairs, cond, ctx, result);
                }
                finally
                {
                    pool.ReturnPairs(pairs, pooled);
                }

                if (result.Count > 0 && HasTargetingPriorities(actionType))
                {
                    FilterHighestPriorityBucketForXMostInPlace(result, actionType!);
                }
                if (result.Count > 1)
                {
                    string? effectiveXMostMode = NormalizeDirectionalMode(target.TargetMode, ctx.SelfCard);
                    bool leftMost = string.Equals(effectiveXMostMode, "LeftMostCard", StringComparison.Ordinal)
                        || string.Equals(effectiveXMostMode, "LeftMost", StringComparison.Ordinal);
                    CardInstance chosen = result[0];
                    int bestSlot = chosen.StartSlot;
                    for (int i = 1; i < result.Count; i++)
                    {
                        var cand = result[i];
                        // 稳定序：LeftMost 严格小于才替换（保留最先），RightMost 大于等于才替换（保留最后）
                        if (leftMost ? cand.StartSlot < bestSlot : cand.StartSlot >= bestSlot)
                        {
                            bestSlot = cand.StartSlot;
                            chosen = cand;
                        }
                    }
                    result.Clear();
                    result.Add(chosen);
                }
                break;
            }

            case "TTargetCardSection":
            {
                var pool = Pool;
                var pairs = pool.RentPairs(out bool pooled);
                try
                {
                    AppendSectionPairs(pairs, target.TargetSection, ctx, excludeSelf, includeDestroyed, includeDisabled);
                    FilterCandidatePairs(pairs, cond, ctx, result);
                }
                finally
                {
                    pool.ReturnPairs(pairs, pooled);
                }
                break;
            }

            case "TTargetCardRandom":
            {
                if (ctx.SelfCard == null && actionType == null)
                    break;

                var pool = Pool;
                var pairs = pool.RentPairs(out bool pooled);
                try
                {
                    AppendSectionPairs(pairs, target.TargetSection, ctx, excludeSelf, includeDestroyed, includeDisabled);
                    FilterCandidatePairs(pairs, cond, ctx, result);
                }
                finally
                {
                    pool.ReturnPairs(pairs, pooled);
                }

                int? effectiveTake = maxCount.HasValue
                    ? maxCount.Value
                    : (actionType != null ? 1 : null);

                if (result.Count > 0 && effectiveTake.HasValue && HasTargetingPriorities(actionType))
                {
                    SelectRandomByTargetingPrioritiesInPlace(result, actionType!, effectiveTake.Value, ctx.Rng);
                    return;
                }

                if (effectiveTake.HasValue && effectiveTake.Value > 0 && effectiveTake.Value < result.Count)
                {
                    // 对齐官方 TTargetCardRandom.SelectRandomCards：按 SeedManager.GetNumber(cards.Count) 依次抽取并移除
                    int take = effectiveTake.Value;
                    if (take == 1)
                    {
                        var singlePicked = result[ctx.Rng.Next(result.Count)];
                        result.Clear();
                        result.Add(singlePicked);
                        return;
                    }

                    var picked = pool.RentCards(out bool pickedPooled);
                    try
                    {
                        for (int i = 0; i < take; i++)
                        {
                            int idx = ctx.Rng.Next(result.Count);
                            picked.Add(result[idx]);
                            result.RemoveAt(idx);
                        }
                        result.Clear();
                        for (int i = 0; i < picked.Count; i++)
                            result.Add(picked[i]);
                    }
                    finally
                    {
                        pool.ReturnCards(picked, pickedPooled);
                    }
                    return;
                }
                return;
            }
        }

        if (maxCount.HasValue && maxCount.Value > 0 && result.Count > maxCount.Value)
            result.RemoveRange(maxCount.Value, result.Count - maxCount.Value);
    }

    /// <summary>判断是否属于官方声明 TargetingPriorities 的 7 类卡牌动作（P1-19：含 Upgrade 与 ForceUse）。</summary>
    public static bool HasTargetingPriorities(string? actionType) => actionType is
        "TActionCardReload" or
        "TActionCardCharge" or
        "TActionCardHaste" or
        "TActionCardSlow" or
        "TActionCardFreeze" or
        "TActionCardUpgrade" or
        "TActionCardForceUse";

    /// <summary>按官方 7 类动作 TargetingPriorities 计算候选卡优先级桶（0 最高，数值越大优先级越低）。</summary>
    public static int GetTargetingPriorityTier(CardInstance card, string actionType) => actionType switch
    {
        // Conditionals.CanBeReloaded: Ammo < AmmoMax
        "TActionCardReload" => (card.EffectiveAmmoMax > 0 && card.CurrentAmmo < card.EffectiveAmmoMax) ? 0 : 1,
        // Conditionals.ChargePriorities: [(HasCooldown && (NotAnAmmoItem || UsesAndHasAmmo)), HasCooldown]（不回落至 tier 2 无冷却卡）
        "TActionCardCharge" => card.HasActiveCooldown
            ? ((card.EffectiveAmmoMax <= 0 || card.CurrentAmmo > 0) ? 0 : 1)
            : 2,
        // TActionCardUpgrade: Conditionals.CanUpgrade（含 5 阶特例卡 Maker's Mark）
        "TActionCardUpgrade" => card.CanUpgrade() ? 0 : 1,
        // TActionCardForceUse: Conditionals.NotFrozen + 可激活冷却（优先未冻结有冷却有弹药 -> 未冻结有冷却 -> 已冻结有冷却回退 -> 其他）
        "TActionCardForceUse" => card.HasActiveCooldown
            ? (card.FreezeMs <= 0
                ? ((card.EffectiveAmmoMax <= 0 || card.CurrentAmmo > 0) ? 0 : 1)
                : 2)
            : 3,
        // Haste / Slow / Freeze: Conditionals.Priorities [HasCooldown, HasNoCooldown]
        _ => card.HasActiveCooldown ? 0 : 1
    };

    /// <summary>零分配原地筛选最高优先级桶（严格保持原顺序与 Charge 不回落 tier 2 语义）。</summary>
    private static void FilterHighestPriorityBucketForXMostInPlace(List<CardInstance> result, string actionType)
    {
        int count = result.Count;
        int bestTier = int.MaxValue;
        for (int i = 0; i < count; i++)
        {
            int t = GetTargetingPriorityTier(result[i], actionType);
            if (t < bestTier)
            {
                bestTier = t;
                if (bestTier == 0) break;
            }
        }

        if (actionType == "TActionCardCharge" && bestTier >= 2)
        {
            result.Clear();
            return;
        }

        int write = 0;
        for (int i = 0; i < count; i++)
        {
            var c = result[i];
            if (GetTargetingPriorityTier(c, actionType) == bestTier)
                result[write++] = c;
        }
        if (write < count)
            result.RemoveRange(write, count - write);
    }

    /// <summary>
    /// 零分配原地按优先级桶随机抽取：
    /// - 95% 高频单目标场景（effectiveTake == 1）纯线性双扫描零列表分配，严格保持 RNG 消耗序列一致；
    /// - 多目标场景（effectiveTake &gt; 1）复用非重入 [ThreadStatic] 桶缓冲（带重入回退保护）。
    /// </summary>
    private static void SelectRandomByTargetingPrioritiesInPlace(
        List<CardInstance> result,
        string actionType,
        int effectiveTake,
        Random rng)
    {
        if (effectiveTake <= 0 || result.Count == 0)
        {
            result.Clear();
            return;
        }

        int count = result.Count;
        if (effectiveTake == 1)
        {
            int bestTier = int.MaxValue;
            int bestCount = 0;
            CardInstance? firstBest = null;
            for (int i = 0; i < count; i++)
            {
                var c = result[i];
                int t = GetTargetingPriorityTier(c, actionType);
                if (t < bestTier)
                {
                    bestTier = t;
                    bestCount = 1;
                    firstBest = c;
                }
                else if (t == bestTier)
                {
                    bestCount++;
                }
            }

            if (bestCount == 0 || (actionType == "TActionCardCharge" && bestTier >= 2))
            {
                result.Clear();
                return;
            }

            CardInstance chosen;
            if (bestCount == 1)
            {
                chosen = firstBest!;
            }
            else
            {
                int targetOrdinal = rng.Next(bestCount);
                chosen = firstBest!;
                int seen = 0;
                for (int i = 0; i < count; i++)
                {
                    var c = result[i];
                    if (GetTargetingPriorityTier(c, actionType) == bestTier)
                    {
                        if (seen == targetOrdinal)
                        {
                            chosen = c;
                            break;
                        }
                        seen++;
                    }
                }
            }

            result.Clear();
            result.Add(chosen);
            return;
        }

        // 多目标场景：安全借用 [ThreadStatic] 4 级优先级桶（若发生异常重入则自动回退独立分配）
        var pool = Pool;
        bool usePooled = !pool.PriorityBucketsInUse;
        List<CardInstance> tier0, tier1, tier2, tier3;
        if (usePooled)
        {
            pool.PriorityBucketsInUse = true;
            tier0 = pool.Tier0;
            tier1 = pool.Tier1;
            tier2 = pool.Tier2;
            tier3 = pool.Tier3;
            tier0.Clear();
            tier1.Clear();
            tier2.Clear();
            tier3.Clear();
        }
        else
        {
            tier0 = new List<CardInstance>(count);
            tier1 = new List<CardInstance>(count);
            tier2 = new List<CardInstance>();
            tier3 = new List<CardInstance>();
        }

        try
        {
            for (int i = 0; i < count; i++)
            {
                var c = result[i];
                int t = GetTargetingPriorityTier(c, actionType);
                if (t == 0) tier0.Add(c);
                else if (t == 1) tier1.Add(c);
                else if (t == 2) tier2.Add(c);
                else tier3.Add(c);
            }

            result.Clear();
            DrawFromTier(tier0, result, effectiveTake, rng);
            DrawFromTier(tier1, result, effectiveTake, rng);
            if (actionType != "TActionCardCharge")
            {
                DrawFromTier(tier2, result, effectiveTake, rng);
                DrawFromTier(tier3, result, effectiveTake, rng);
            }
        }
        finally
        {
            if (usePooled)
            {
                tier0.Clear();
                tier1.Clear();
                tier2.Clear();
                tier3.Clear();
                pool.PriorityBucketsInUse = false;
            }
        }
    }

    private static void DrawFromTier(List<CardInstance> bucket, List<CardInstance> picked, int effectiveTake, Random rng)
    {
        if (bucket.Count == 0 || picked.Count >= effectiveTake) return;
        int need = effectiveTake - picked.Count;
        if (need >= bucket.Count)
        {
            for (int i = 0; i < bucket.Count; i++)
                picked.Add(bucket[i]);
            bucket.Clear();
            return;
        }
        for (int i = 0; i < need; i++)
        {
            int idx = rng.Next(bucket.Count);
            picked.Add(bucket[idx]);
            bucket.RemoveAt(idx);
        }
    }

    /// <summary>
    /// 零分配快速目标判定路径（供高频触发过滤 MatchesCardSubject 调用）：
    /// 对 Self / TriggerSource / TriggerTarget / 无极值条件的 Section / Random / Positional / Occupying 直接判定，避免每事件分配完整候选列表。
    /// </summary>
    public static bool MatchesCard(RuleNode? target, CardInstance candidate, RuleExecutionContext ctx)
    {
        if (target == null || candidate == null) return false;

        var cond = target.GetSingleCondition(GameDatabaseLoader.JsonOptions);
        if (cond != null && ValueAndConditionEvaluator.ContainsExtremeCondition(cond))
        {
            var pool = Pool;
            var tmp = pool.RentCards(out bool pooled);
            try
            {
                ResolveCardsInto(target, ctx, tmp);
                return tmp.Contains(candidate);
            }
            finally
            {
                pool.ReturnCards(tmp, pooled);
            }
        }

        bool excludeSelf = target.ExcludeSelf ?? false;
        string? actionType = ctx.ActiveExecution.ActionType;
        bool isRepairAction = string.Equals(actionType, "TActionCardRepair", StringComparison.Ordinal);
        bool isTransformDestroyedAction = string.Equals(actionType, "TActionCardTransformDestroyed", StringComparison.Ordinal);
        ScanStateConditions(cond, out bool hasDestroyedOrTransformedState, out bool hasDisabledState);
        bool includeDestroyed = hasDestroyedOrTransformedState || isTransformDestroyedAction || isRepairAction;
        bool includeDisabled = hasDisabledState || isRepairAction
                               || isTransformDestroyedAction || ctx.ActiveExecution.IncludeDisabledTargets;

        bool IsEligible(CardInstance c) => (includeDestroyed || !c.IsDestroyed) && (includeDisabled || !c.IsDisabled);

        switch (target.Type)
        {
            case "TTargetCardSelf":
                if (!ReferenceEquals(candidate, ctx.SelfCard) || !IsEligible(candidate))
                    return false;
                return cond == null || ValueAndConditionEvaluator.EvaluateCardCondition(cond, candidate, FindOwner(candidate, ctx), ctx);

            case "TTargetCardTriggerSource":
                if (!ReferenceEquals(candidate, ctx.TriggerSourceCard)) return false;
                if (excludeSelf && ReferenceEquals(candidate, ctx.SelfCard)) return false;
                if (actionType != null && !IsEligible(candidate)) return false;
                return cond == null || ValueAndConditionEvaluator.EvaluateCardCondition(cond, candidate, FindOwner(candidate, ctx), ctx);

            case "TTargetCardTriggerTarget":
                if (!ReferenceEquals(candidate, ctx.TriggerTargetCard)) return false;
                if (excludeSelf && ReferenceEquals(candidate, ctx.SelfCard)) return false;
                if (actionType != null && !IsEligible(candidate)) return false;
                return cond == null || ValueAndConditionEvaluator.EvaluateCardCondition(cond, candidate, FindOwner(candidate, ctx), ctx);

            case "TTargetCardSection":
            case "TTargetCardRandom":
            {
                if (target.Type == "TTargetCardRandom" && ctx.SelfCard == null && actionType == null)
                    return false;
                if (excludeSelf && ReferenceEquals(candidate, ctx.SelfCard))
                    return false;
                if (!IsCardInSection(target.TargetSection, candidate, ctx, includeDestroyed, includeDisabled, out var matchedOwner))
                    return false;
                return cond == null || ValueAndConditionEvaluator.EvaluateCardCondition(cond, candidate, matchedOwner!, ctx);
            }

            case "TTargetCardPositional":
            {
                if (ctx.SelfCard == null) return false;
                bool hit = false;
                // D1-P1-06：与 ResolveCards 及官方 TTargetCardPositional.cs:33-37 严格等价
                if (target.IncludeOrigin == true && ReferenceEquals(candidate, ctx.SelfCard))
                {
                    hit = true;
                }
                else
                {
                    var origin = target.Origin == "TriggerSource" ? ctx.TriggerSourceCard : ctx.SelfCard;
                    if (origin != null)
                    {
                        var originOwner = FindOwner(origin, ctx);
                        hit = MatchesPositionalNeighbor(originOwner, origin, candidate, target.TargetMode, includeDestroyed, includeDisabled);
                    }
                }
                if (!hit) return false;
                return cond == null || ValueAndConditionEvaluator.EvaluateCardCondition(cond, candidate, FindOwner(candidate, ctx), ctx);
            }

            case "TTargetCardOccupying":
            {
                if (ctx.SelfCard == null || ctx.SelfCard.StartSlot < 0 || !IsEligible(ctx.SelfCard))
                    return false;
                if (ReferenceEquals(candidate, ctx.SelfCard) || candidate.StartSlot < 0)
                    return false;
                var owner = FindOwner(ctx.SelfCard, ctx);
                int selfStart = ctx.SelfCard.StartSlot;
                int selfEnd = selfStart + ctx.SelfCard.SlotWidth;
                if (!(candidate.StartSlot < selfEnd && selfStart < candidate.StartSlot + candidate.SlotWidth))
                    return false;
                // D1-P1-06：与 ResolveCards 及官方 TTargetCardOccupying.cs:19,28-31 严格等价
                bool inContainer = IsSocketEffectCard(ctx.SelfCard)
                    ? owner.Hand.Cards.Contains(candidate)
                    : owner.SocketEffects.Contains(candidate);
                if (!inContainer) return false;
                return cond == null || ValueAndConditionEvaluator.EvaluateCardCondition(cond, candidate, owner, ctx);
            }

            default:
            {
                var pool = Pool;
                var tmp = pool.RentCards(out bool pooled);
                try
                {
                    ResolveCardsInto(target, ctx, tmp);
                    return tmp.Contains(candidate);
                }
                finally
                {
                    pool.ReturnCards(tmp, pooled);
                }
            }
        }
    }

    private static bool IsCardInSection(
        string? section,
        CardInstance candidate,
        RuleExecutionContext ctx,
        bool includeDestroyed,
        bool includeDisabled,
        out PlayerState? matchedOwner)
    {
        matchedOwner = null;
        bool eligible = (includeDestroyed || !candidate.IsDestroyed) && (includeDisabled || !candidate.IsDisabled);

        var ownerMap = ctx.CardOwnerMap;
        bool InHand(PlayerState? p)
        {
            if (p == null || !eligible) return false;
            if (ownerMap != null) return ownerMap.TryGetValue(candidate, out var loc) && loc.Section == 0 && ReferenceEquals(loc.Owner, p);
            return p.Hand.Cards.Contains(candidate);
        }
        bool InStash(PlayerState? p)
        {
            if (p == null || !eligible) return false;
            if (ownerMap != null) return ownerMap.TryGetValue(candidate, out var loc) && loc.Section == 1 && ReferenceEquals(loc.Owner, p);
            return p.Stash.Cards.Contains(candidate);
        }
        bool InSkills(PlayerState? p)
        {
            if (p == null || !eligible) return false;
            if (ownerMap != null) return ownerMap.TryGetValue(candidate, out var loc) && loc.Section == 2 && ReferenceEquals(loc.Owner, p);
            return p.Skills.Contains(candidate);
        }
        bool InSocketEffects(PlayerState? p)
        {
            if (p == null || !eligible) return false;
            if (ownerMap != null) return ownerMap.TryGetValue(candidate, out var loc) && loc.Section == 3 && ReferenceEquals(loc.Owner, p);
            return p.SocketEffects.Contains(candidate);
        }
        bool InBoard(PlayerState? p)
        {
            if (p == null || !eligible) return false;
            if (ownerMap != null) return ownerMap.TryGetValue(candidate, out var loc) && loc.Section <= 2 && ReferenceEquals(loc.Owner, p);
            return p.Hand.Cards.Contains(candidate) || p.Stash.Cards.Contains(candidate) || p.Skills.Contains(candidate);
        }

        var local = GetLocalPlayer(ctx);
        var oppOfLocal = GetEncounterPlayer(ctx);
        PlayerState selfOwner;
        if (ctx.SelfCard == null)
        {
            selfOwner = ctx.Scope == RuleScope.OutOfCombat ? ctx.SelfPlayer : local;
        }
        else if (IsUnownedSystemCard(ctx.SelfCard))
        {
            selfOwner = ctx.SelfPlayer;
        }
        else if (ownerMap != null)
        {
            selfOwner = ownerMap.TryGetValue(ctx.SelfCard, out var loc)
                && (ReferenceEquals(loc.Owner, ctx.SelfPlayer) || ReferenceEquals(loc.Owner, ctx.OpponentPlayer))
                ? loc.Owner
                : ctx.SelfPlayer;
        }
        else
        {
            bool selfCardUnowned = !OwnsCardLinear(ctx.SelfPlayer, ctx.SelfCard) && !OwnsCardLinear(ctx.OpponentPlayer, ctx.SelfCard);
            selfOwner = selfCardUnowned ? ctx.SelfPlayer : FindOwner(ctx.SelfCard, ctx);
        }
        var relOpponent = ctx.SelfCard != null ? GetRelativeOpponent(ctx, selfOwner) : local;

        switch (section)
        {
            case "SelfHand":
                if (InHand(selfOwner)) { matchedOwner = selfOwner; return true; }
                return false;
            case "SelfBoard":
                if (InBoard(selfOwner)) { matchedOwner = selfOwner; return true; }
                return false;
            case "SelfStash":
                if (InStash(selfOwner)) { matchedOwner = selfOwner; return true; }
                return false;
            case "SelfHandAndStash":
                if (InHand(selfOwner) || InStash(selfOwner)) { matchedOwner = selfOwner; return true; }
                return false;
            case "SelfSocketEffects":
                if (InSocketEffects(selfOwner)) { matchedOwner = selfOwner; return true; }
                return false;
            case "SelfSkills":
                if (InSkills(selfOwner)) { matchedOwner = selfOwner; return true; }
                return false;
            case "AbsolutePlayerHand":
                if (InHand(local)) { matchedOwner = local; return true; }
                return false;
            case "AbsolutePlayerStash":
                if (InStash(local)) { matchedOwner = local; return true; }
                return false;
            case "AbsolutePlayerHandAndStash":
                if (InHand(local) || InStash(local)) { matchedOwner = local; return true; }
                return false;
            case "AbsolutePlayerSkills":
                if (InSkills(local)) { matchedOwner = local; return true; }
                return false;
            case "AbsolutePlayerSocketEffects":
                if (InSocketEffects(local)) { matchedOwner = local; return true; }
                return false;
            case "AbsoluteOpponentHand":
                if (InHand(oppOfLocal)) { matchedOwner = oppOfLocal; return true; }
                return false;
            case "AbsoluteOpponentStash":
                if (InStash(oppOfLocal)) { matchedOwner = oppOfLocal; return true; }
                return false;
            case "AbsoluteOpponentHandAndStash":
                if (InHand(oppOfLocal) || InStash(oppOfLocal)) { matchedOwner = oppOfLocal; return true; }
                return false;
            case "SelfNeighbors":
                if (ctx.SelfCard != null)
                {
                    var owner = FindOwner(ctx.SelfCard, ctx);
                    if (MatchesPositionalNeighbor(owner, ctx.SelfCard, candidate, "Neighbor", includeDestroyed, includeDisabled))
                    {
                        matchedOwner = owner;
                        return true;
                    }
                }
                return false;
            case "TriggerSourceNeighbors":
                if (ctx.TriggerSourceCard != null)
                {
                    var owner = FindOwner(ctx.TriggerSourceCard, ctx);
                    if (MatchesPositionalNeighbor(owner, ctx.TriggerSourceCard, candidate, "Neighbor", includeDestroyed, includeDisabled))
                    {
                        matchedOwner = owner;
                        return true;
                    }
                }
                return false;
            case "OpponentHand":
                if (InHand(relOpponent)) { matchedOwner = relOpponent; return true; }
                return false;
            case "OpponentStash":
                if (InStash(relOpponent)) { matchedOwner = relOpponent; return true; }
                return false;
            case "OpponentHandAndStash":
                if (InHand(relOpponent) || InStash(relOpponent)) { matchedOwner = relOpponent; return true; }
                return false;
            case "OpponentSocketEffects":
                if (InSocketEffects(relOpponent)) { matchedOwner = relOpponent; return true; }
                return false;
            case "OpponentSkills":
                if (InSkills(relOpponent)) { matchedOwner = relOpponent; return true; }
                return false;
            case "OpponentBoard":
                if (InBoard(relOpponent)) { matchedOwner = relOpponent; return true; }
                return false;
            case "AllHands":
                if (InHand(oppOfLocal)) { matchedOwner = oppOfLocal; return true; }
                if (InHand(local)) { matchedOwner = local; return true; }
                return false;
            case "AllStashes":
                if (InStash(oppOfLocal)) { matchedOwner = oppOfLocal; return true; }
                if (InStash(local)) { matchedOwner = local; return true; }
                return false;
            case "AllHandsAndStashes":
                if (InHand(oppOfLocal) || InStash(oppOfLocal)) { matchedOwner = oppOfLocal; return true; }
                if (InHand(local) || InStash(local)) { matchedOwner = local; return true; }
                return false;
            case "AllHandsAndSkills":
                if (InHand(local) || InSkills(local)) { matchedOwner = local; return true; }
                if (InHand(oppOfLocal) || InSkills(oppOfLocal)) { matchedOwner = oppOfLocal; return true; }
                return false;
            case "AllSocketEffects":
                if (InSocketEffects(oppOfLocal)) { matchedOwner = oppOfLocal; return true; }
                if (InSocketEffects(local)) { matchedOwner = local; return true; }
                return false;
            case "AllBoards":
                if (InBoard(local)) { matchedOwner = local; return true; }
                if (InBoard(oppOfLocal)) { matchedOwner = oppOfLocal; return true; }
                return false;
            case "SelectionSet":
                if (ctx.SelectionCards != null)
                {
                    for (int i = 0; i < ctx.SelectionCards.Count; i++)
                    {
                        if (ReferenceEquals(ctx.SelectionCards[i], candidate))
                        {
                            matchedOwner = FindOwner(candidate, ctx);
                            return true;
                        }
                    }
                }
                return false;
            default:
                if (InHand(selfOwner)) { matchedOwner = selfOwner; return true; }
                return false;
        }
    }

    private static bool IsSocketEffectCard(CardInstance card)
        => card.Template.Type is "SocketEffect" or "MusicNoteSocketEffect"
        || card.Template.TypeDiscriminator is "TCardSocketEffect" or "TCardMusicNoteSocketEffect";

    private static void AddIfMatch(List<CardInstance> list, CardInstance c, PlayerState owner, RuleNode? cond, RuleExecutionContext ctx)
    {
        if (cond == null || ValueAndConditionEvaluator.EvaluateCardCondition(cond, c, owner, ctx))
            list.Add(c);
    }

    private static bool IsEligibleCard(CardInstance c, bool includeDestroyed, bool includeDisabled)
        => (includeDestroyed || !c.IsDestroyed) && (includeDisabled || !c.IsDisabled);

    private static void SortCardsByStartSlotStable(List<CardInstance> list, int startIdx)
    {
        for (int i = startIdx + 1; i < list.Count; i++)
        {
            var key = list[i];
            int keySlot = key.StartSlot;
            int j = i - 1;
            while (j >= startIdx && list[j].StartSlot > keySlot)
            {
                list[j + 1] = list[j];
                j--;
            }
            list[j + 1] = key;
        }
    }

    /// <summary>无 yield 迭代器分配的邻接卡牌追加器（同步支持普通棋盘与 SocketEffect）。</summary>
    private static void AppendPositionalNeighbors(
        List<CardInstance> dest,
        PlayerState owner,
        CardInstance origin,
        string? targetMode,
        bool includeDestroyed,
        bool includeDisabled)
    {
        if (owner.SocketEffects.Contains(origin) || IsSocketEffectCard(origin))
        {
            if (origin.StartSlot < 0) return;
            var pool = Pool;
            var activeSockets = pool.RentCards(out bool pooled);
            try
            {
                var allSockets = owner.SocketEffects;
                for (int i = 0; i < allSockets.Count; i++)
                {
                    var se = allSockets[i];
                    if (!se.IsDestroyed && se.StartSlot >= 0)
                        activeSockets.Add(se);
                }
                // 按 StartSlot 稳定插入排序（槽位 <= 10，零委托分配）
                for (int i = 1; i < activeSockets.Count; i++)
                {
                    var key = activeSockets[i];
                    int j = i - 1;
                    while (j >= 0 && activeSockets[j].StartSlot > key.StartSlot)
                    {
                        activeSockets[j + 1] = activeSockets[j];
                        j--;
                    }
                    activeSockets[j + 1] = key;
                }

                int leftIdx = origin.StartSlot - 1;
                int rightIdx = origin.StartSlot + origin.SlotWidth;

                CardInstance? FindSocketAt(int slot)
                {
                    for (int i = 0; i < activeSockets.Count; i++)
                    {
                        var se = activeSockets[i];
                        if (!ReferenceEquals(se, origin) && slot >= se.StartSlot && slot < se.StartSlot + se.SlotWidth)
                            return se;
                    }
                    return null;
                }

                targetMode = NormalizeDirectionalMode(targetMode, origin);
                switch (targetMode)
                {
                    case "LeftCard":
                        if (leftIdx >= 0 && FindSocketAt(leftIdx) is { } ls && IsEligibleCard(ls, includeDestroyed, includeDisabled))
                            dest.Add(ls);
                        break;
                    case "RightCard":
                        if (FindSocketAt(rightIdx) is { } rs && IsEligibleCard(rs, includeDestroyed, includeDisabled))
                            dest.Add(rs);
                        break;
                    case "AllLeftCards":
                        for (int i = 0; i < activeSockets.Count; i++)
                        {
                            var se = activeSockets[i];
                            if (!ReferenceEquals(se, origin) && se.StartSlot + se.SlotWidth <= origin.StartSlot && IsEligibleCard(se, includeDestroyed, includeDisabled))
                                dest.Add(se);
                        }
                        break;
                    case "AllRightCards":
                        for (int i = 0; i < activeSockets.Count; i++)
                        {
                            var se = activeSockets[i];
                            if (!ReferenceEquals(se, origin) && se.StartSlot >= rightIdx && IsEligibleCard(se, includeDestroyed, includeDisabled))
                                dest.Add(se);
                        }
                        break;
                    default:
                        if (leftIdx >= 0 && FindSocketAt(leftIdx) is { } nls && IsEligibleCard(nls, includeDestroyed, includeDisabled))
                            dest.Add(nls);
                        if (FindSocketAt(rightIdx) is { } nrs && IsEligibleCard(nrs, includeDestroyed, includeDisabled))
                            dest.Add(nrs);
                        break;
                }
            }
            finally
            {
                pool.ReturnCards(activeSockets, pooled);
            }
            return;
        }

        BoardGrid? grid = owner.Hand.Cards.Contains(origin)
            ? owner.Hand
            : (owner.Stash.Cards.Contains(origin) ? owner.Stash : null);
        if (grid == null) return;

        targetMode = NormalizeDirectionalMode(targetMode, origin);
        switch (targetMode)
        {
            case "LeftCard":
            {
                var l = grid.GetLeftNeighbor(origin, includeDestroyed: true);
                if (l != null && IsEligibleCard(l, includeDestroyed, includeDisabled)) dest.Add(l);
                break;
            }
            case "RightCard":
            {
                var r = grid.GetRightNeighbor(origin, includeDestroyed: true);
                if (r != null && IsEligibleCard(r, includeDestroyed, includeDisabled)) dest.Add(r);
                break;
            }
            case "AllLeftCards":
            {
                if (origin.StartSlot > 0)
                {
                    int startIdx = dest.Count;
                    var gridCards = grid.Cards;
                    for (int i = 0; i < gridCards.Count; i++)
                    {
                        var c = gridCards[i];
                        if (!ReferenceEquals(c, origin)
                            && c.StartSlot >= 0
                            && c.StartSlot + c.SlotWidth <= origin.StartSlot
                            && IsEligibleCard(c, includeDestroyed, includeDisabled))
                        {
                            dest.Add(c);
                        }
                    }
                    SortCardsByStartSlotStable(dest, startIdx);
                }
                break;
            }
            case "AllRightCards":
            {
                if (origin.StartSlot >= 0)
                {
                    int startIdx = dest.Count;
                    int rightEdge = origin.StartSlot + origin.SlotWidth;
                    var gridCards = grid.Cards;
                    for (int i = 0; i < gridCards.Count; i++)
                    {
                        var c = gridCards[i];
                        if (!ReferenceEquals(c, origin)
                            && c.StartSlot >= rightEdge
                            && IsEligibleCard(c, includeDestroyed, includeDisabled))
                        {
                            dest.Add(c);
                        }
                    }
                    SortCardsByStartSlotStable(dest, startIdx);
                }
                break;
            }
            default:
            {
                var nl = grid.GetLeftNeighbor(origin, includeDestroyed: true);
                if (nl != null && IsEligibleCard(nl, includeDestroyed, includeDisabled)) dest.Add(nl);
                var nr = grid.GetRightNeighbor(origin, includeDestroyed: true);
                if (nr != null && !ReferenceEquals(nr, nl) && IsEligibleCard(nr, includeDestroyed, includeDisabled)) dest.Add(nr);
                break;
            }
        }
    }

    /// <summary>零分配邻接命中判断（供 MatchesCard / IsCardInSection 高频触发过滤调用）。</summary>
    private static bool MatchesPositionalNeighbor(
        PlayerState owner,
        CardInstance origin,
        CardInstance candidate,
        string? targetMode,
        bool includeDestroyed,
        bool includeDisabled)
    {
        targetMode = NormalizeDirectionalMode(targetMode, origin);
        if (!IsEligibleCard(candidate, includeDestroyed, includeDisabled))
            return false;

        if (owner.SocketEffects.Contains(origin) || IsSocketEffectCard(origin))
        {
            var pool = Pool;
            var tmp = pool.RentCards(out bool pooled);
            try
            {
                AppendPositionalNeighbors(tmp, owner, origin, targetMode, includeDestroyed, includeDisabled);
                return tmp.Contains(candidate);
            }
            finally
            {
                pool.ReturnCards(tmp, pooled);
            }
        }

        BoardGrid? grid = owner.Hand.Cards.Contains(origin)
            ? owner.Hand
            : (owner.Stash.Cards.Contains(origin) ? owner.Stash : null);
        if (grid == null) return false;

        switch (targetMode)
        {
            case "LeftCard":
                return ReferenceEquals(grid.GetLeftNeighbor(origin, includeDestroyed: true), candidate);
            case "RightCard":
                return ReferenceEquals(grid.GetRightNeighbor(origin, includeDestroyed: true), candidate);
            case "AllLeftCards":
                return !ReferenceEquals(candidate, origin)
                    && origin.StartSlot > 0
                    && candidate.StartSlot >= 0
                    && candidate.StartSlot + candidate.SlotWidth <= origin.StartSlot
                    && grid.Cards.Contains(candidate);
            case "AllRightCards":
                return !ReferenceEquals(candidate, origin)
                    && origin.StartSlot >= 0
                    && candidate.StartSlot >= origin.StartSlot + origin.SlotWidth
                    && grid.Cards.Contains(candidate);
            default:
                return ReferenceEquals(grid.GetLeftNeighbor(origin, includeDestroyed: true), candidate)
                    || ReferenceEquals(grid.GetRightNeighbor(origin, includeDestroyed: true), candidate);
        }
    }

    private static bool OwnsCardLinear(PlayerState? player, CardInstance card)
        => player != null && (
            player.Hand.Cards.Contains(card) ||
            player.Stash.Cards.Contains(card) ||
            player.Skills.Contains(card) ||
            player.SocketEffects.Contains(card) ||
            player.PlayerEffects.Contains(card));

    private static bool OwnsCard(PlayerState? player, CardInstance card, RuleExecutionContext? ctx = null)
    {
        if (player == null) return false;
        var map = ctx?.CardOwnerMap;
        if (map != null)
            return map.TryGetValue(card, out var loc) && ReferenceEquals(loc.Owner, player);
        return OwnsCardLinear(player, card);
    }

    private static bool IsUnownedSystemCard(CardInstance card)
        => card.Template.Type is "EncounterStep" or "EventEncounter" or "PedestalEncounter" or "CombatEncounter" or "PvpEncounter" or "PlayerEffect";

    public static PlayerState FindOwner(CardInstance card, RuleExecutionContext ctx)
    {
        // 遭遇/步骤/PlayerEffect 系统卡并非棋盘对抗方所有，在 EncounterStepEngine（OpponentPlayer=="shelf"）与常规规则中均应归属当前执行主体 SelfPlayer
        if (IsUnownedSystemCard(card)
            || (string.Equals(ctx.OpponentPlayer?.PlayerId, "shelf", StringComparison.Ordinal) && ReferenceEquals(card, ctx.SelfCard)))
        {
            // 若玩家/对手容器意外显式持有 PlayerEffect，仍尊重所在容器；否则回落到 SelfPlayer
            if (card.Template.Type == "PlayerEffect" && OwnsCard(ctx.OpponentPlayer, card, ctx))
                return ctx.OpponentPlayer!;
            return ctx.SelfPlayer;
        }
        var map = ctx.CardOwnerMap;
        if (map != null)
        {
            if (map.TryGetValue(card, out var loc) && ReferenceEquals(loc.Owner, ctx.OpponentPlayer))
                return ctx.OpponentPlayer!;
            return ctx.SelfPlayer;
        }
        if (OwnsCardLinear(ctx.OpponentPlayer, card))
            return ctx.OpponentPlayer!;
        return ctx.SelfPlayer;
    }

    private static bool HasStateCondition(RuleNode? cond, string stateName)
    {
        if (cond == null) return false;
        if (string.Equals(cond.Type, "TCardConditionalState", StringComparison.Ordinal))
        {
            if (cond.IsNot == true
                || string.Equals(cond.Operator, "None", StringComparison.OrdinalIgnoreCase)
                || cond.States == null)
                return false;
            for (int i = 0; i < cond.States.Count; i++)
            {
                if (string.Equals(cond.States[i], stateName, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }
        if (cond.Type is "TCardConditionalAnd" or "TCardConditionalOr")
        {
            var subs = cond.GetConditionList(GameDatabaseLoader.JsonOptions);
            for (int i = 0; i < subs.Count; i++)
            {
                if (HasStateCondition(subs[i], stateName)) return true;
            }
        }
        return false;
    }

    /// <summary>单遍递归扫描 Destroyed/Transformed/Disabled 状态条件，将原本 3 次独立递归合并为 1 次零分配扫描。</summary>
    private static void ScanStateConditions(RuleNode? cond, out bool hasDestroyedOrTransformed, out bool hasDisabled)
    {
        hasDestroyedOrTransformed = false;
        hasDisabled = false;
        if (cond == null) return;
        string? t = cond.Type;
        if (t == "TCardConditionalState")
        {
            var states = cond.States;
            if (states == null) return;
            for (int i = 0; i < states.Count; i++)
            {
                var st = states[i];
                if (st.Equals("Destroyed", StringComparison.OrdinalIgnoreCase)
                    || st.Equals("Transformed", StringComparison.OrdinalIgnoreCase))
                    hasDestroyedOrTransformed = true;
                else if (st.Equals("Disabled", StringComparison.OrdinalIgnoreCase))
                    hasDisabled = true;
            }
            return;
        }
        if (t is "TCardConditionalAnd" or "TCardConditionalOr")
        {
            var subs = cond.GetConditionList(GameDatabaseLoader.JsonOptions);
            for (int i = 0; i < subs.Count; i++)
            {
                ScanStateConditions(subs[i], out bool subDt, out bool subDis);
                hasDestroyedOrTransformed |= subDt;
                hasDisabled |= subDis;
                if (hasDestroyedOrTransformed && hasDisabled) return;
            }
        }
    }

    private static void FilterCandidatePairs(
        List<(CardInstance Card, PlayerState Owner)> pairs,
        RuleNode? cond,
        RuleExecutionContext ctx,
        List<CardInstance> result)
    {
        if (pairs.Count == 0) return;
        if (cond == null)
        {
            for (int i = 0; i < pairs.Count; i++) result.Add(pairs[i].Card);
            return;
        }

        // 高频无极值条件（含无极值 TCardConditionalAnd/Or）快速路径：零中间 List<(CardInstance, PlayerState)> 分配，直接逐卡求值并原位稳定插入排序
        if (!ValueAndConditionEvaluator.ContainsExtremeCondition(cond))
        {
            int startIdx = result.Count;
            for (int i = 0; i < pairs.Count; i++)
            {
                var (c, owner) = pairs[i];
                if (ValueAndConditionEvaluator.EvaluateCardCondition(cond, c, owner, ctx))
                    result.Add(c);
            }
            int added = result.Count - startIdx;
            if (added > 1)
            {
                for (int i = startIdx + 1; i < result.Count; i++)
                {
                    var key = result[i];
                    int keySlot = key.StartSlot >= 0 ? key.StartSlot : -1;
                    int j = i - 1;
                    while (j >= startIdx)
                    {
                        int prevSlot = result[j].StartSlot >= 0 ? result[j].StartSlot : -1;
                        if (prevSlot <= keySlot) break;
                        result[j + 1] = result[j];
                        j--;
                    }
                    result[j + 1] = key;
                }
            }
            return;
        }

        var filtered = ValueAndConditionEvaluator.FilterCardCandidatePairs(cond, pairs, ctx);
        if (filtered.Count == 0) return;
        if (filtered.Count == 1)
        {
            result.Add(filtered[0].Card);
            return;
        }

        // 对齐官方 TTargetCardBase.FilterByConditions：经条件过滤后按 LeftSocketId（未入格/技能为 null 排最前）稳定升序输出（插入排序保稳定且零额外分配）
        for (int i = 1; i < filtered.Count; i++)
        {
            var key = filtered[i];
            int keySlot = key.Card.StartSlot >= 0 ? key.Card.StartSlot : -1;
            int j = i - 1;
            while (j >= 0)
            {
                int prevSlot = filtered[j].Card.StartSlot >= 0 ? filtered[j].Card.StartSlot : -1;
                if (prevSlot <= keySlot) break;
                filtered[j + 1] = filtered[j];
                j--;
            }
            filtered[j + 1] = key;
        }
        for (int i = 0; i < filtered.Count; i++)
            result.Add(filtered[i].Card);
    }

    /// <summary>无 yield 状态机分配的分区收集器：直接循环追加至池化候选列表。</summary>
    private static void AppendSectionPairs(
        List<(CardInstance Card, PlayerState Owner)> dest,
        string? section,
        RuleExecutionContext ctx,
        bool excludeSelf,
        bool includeDestroyed,
        bool includeDisabled)
    {
        var selfCard = excludeSelf ? ctx.SelfCard : null;

        void AppendList(List<CardInstance> list, PlayerState owner)
        {
            for (int i = 0; i < list.Count; i++)
            {
                var c = list[i];
                if ((includeDestroyed || !c.IsDestroyed)
                    && (includeDisabled || !c.IsDisabled)
                    && (selfCard == null || !ReferenceEquals(c, selfCard)))
                {
                    dest.Add((c, owner));
                }
            }
        }

        void AppendHand(PlayerState? p) { if (p != null) AppendList(p.Hand.Cards, p); }
        void AppendStash(PlayerState? p) { if (p != null) AppendList(p.Stash.Cards, p); }
        void AppendSkills(PlayerState? p) { if (p != null) AppendList(p.Skills, p); }
        void AppendSocketEffects(PlayerState? p) { if (p != null) AppendList(p.SocketEffects, p); }
        void AppendPlayerBoard(PlayerState? p)
        {
            if (p == null) return;
            AppendList(p.Hand.Cards, p);
            AppendList(p.Stash.Cards, p);
            AppendList(p.Skills, p);
        }

        var local = GetLocalPlayer(ctx);
        var oppOfLocal = GetEncounterPlayer(ctx);
        // 无主事件/步骤/临时卡（SelfCard 无棋盘所属）回退到 ctx.SelfPlayer；
        // 当 SelfCard == null 时：局外（OutOfCombat）安全回退到 ctx.SelfPlayer，局内（InCombat）对齐官方 TargetSystem.GetPlayer*(run, null) 使用 local。
        PlayerState selfOwner;
        if (ctx.SelfCard == null)
        {
            selfOwner = ctx.Scope == RuleScope.OutOfCombat ? ctx.SelfPlayer : local;
        }
        else if (IsUnownedSystemCard(ctx.SelfCard))
        {
            selfOwner = ctx.SelfPlayer;
        }
        else if (ctx.CardOwnerMap != null)
        {
            selfOwner = ctx.CardOwnerMap.TryGetValue(ctx.SelfCard, out var loc)
                && (ReferenceEquals(loc.Owner, ctx.SelfPlayer) || ReferenceEquals(loc.Owner, ctx.OpponentPlayer))
                ? loc.Owner
                : ctx.SelfPlayer;
        }
        else
        {
            bool selfCardUnowned = !OwnsCardLinear(ctx.SelfPlayer, ctx.SelfCard) && !OwnsCardLinear(ctx.OpponentPlayer, ctx.SelfCard);
            selfOwner = selfCardUnowned ? ctx.SelfPlayer : FindOwner(ctx.SelfCard, ctx);
        }
        // 对齐官方 TargetSystem.GetRelativeOpponent(run, ctx.TargetingCard?.Owner)：
        // 当 SelfCard == null 时 targetingPlayer 为 null，官方判定 null != run.GetPlayer()，故相对对手回落为绝对本地玩家 local
        var relOpponent = ctx.SelfCard != null ? GetRelativeOpponent(ctx, selfOwner) : local;

        switch (section)
        {
            case "SelfHand":
                AppendHand(selfOwner);
                break;
            case "SelfBoard":
                AppendPlayerBoard(selfOwner);
                break;
            case "SelfStash":
                AppendStash(selfOwner);
                break;
            case "SelfHandAndStash":
                AppendHand(selfOwner);
                AppendStash(selfOwner);
                break;
            case "SelfSocketEffects":
                AppendSocketEffects(selfOwner);
                break;
            case "SelfSkills":
                AppendSkills(selfOwner);
                break;
            case "AbsolutePlayerHand":
                AppendHand(local);
                break;
            case "AbsolutePlayerStash":
                AppendStash(local);
                break;
            case "AbsolutePlayerHandAndStash":
                AppendHand(local);
                AppendStash(local);
                break;
            case "AbsolutePlayerSkills":
                AppendSkills(local);
                break;
            case "AbsolutePlayerSocketEffects":
                AppendSocketEffects(local);
                break;
            case "AbsoluteOpponentHand":
                AppendHand(oppOfLocal);
                break;
            case "AbsoluteOpponentStash":
                AppendStash(oppOfLocal);
                break;
            case "AbsoluteOpponentHandAndStash":
                AppendHand(oppOfLocal);
                AppendStash(oppOfLocal);
                break;
            case "SelfNeighbors":
                if (ctx.SelfCard != null)
                {
                    var owner = FindOwner(ctx.SelfCard, ctx);
                    var pool = Pool;
                    var neighbors = pool.RentCards(out bool nPooled);
                    try
                    {
                        AppendPositionalNeighbors(neighbors, owner, ctx.SelfCard, "Neighbor", includeDestroyed, includeDisabled);
                        for (int i = 0; i < neighbors.Count; i++)
                        {
                            var c = neighbors[i];
                            if (selfCard == null || !ReferenceEquals(c, selfCard))
                                dest.Add((c, owner));
                        }
                    }
                    finally
                    {
                        pool.ReturnCards(neighbors, nPooled);
                    }
                }
                break;
            case "TriggerSourceNeighbors":
                if (ctx.TriggerSourceCard != null)
                {
                    var owner = FindOwner(ctx.TriggerSourceCard, ctx);
                    var pool = Pool;
                    var neighbors = pool.RentCards(out bool nPooled);
                    try
                    {
                        AppendPositionalNeighbors(neighbors, owner, ctx.TriggerSourceCard, "Neighbor", includeDestroyed, includeDisabled);
                        for (int i = 0; i < neighbors.Count; i++)
                        {
                            var c = neighbors[i];
                            if (selfCard == null || !ReferenceEquals(c, selfCard))
                                dest.Add((c, owner));
                        }
                    }
                    finally
                    {
                        pool.ReturnCards(neighbors, nPooled);
                    }
                }
                break;
            case "OpponentHand":
                AppendHand(relOpponent);
                break;
            case "OpponentStash":
                AppendStash(relOpponent);
                break;
            case "OpponentHandAndStash":
                AppendHand(relOpponent);
                AppendStash(relOpponent);
                break;
            case "OpponentSocketEffects":
                AppendSocketEffects(relOpponent);
                break;
            case "OpponentSkills":
                AppendSkills(relOpponent);
                break;
            case "OpponentBoard":
                AppendPlayerBoard(relOpponent);
                break;
            case "AllHands":
                // 对齐 TargetSystem.GetAllHands：OpponentHand 先于 PlayerHand
                AppendHand(oppOfLocal);
                AppendHand(local);
                break;
            case "AllStashes":
                // 对齐 TargetSystem.GetAllStashes：OpponentStash 先于 PlayerStash
                AppendStash(oppOfLocal);
                AppendStash(local);
                break;
            case "AllHandsAndStashes":
                // 对齐 TargetSystem.GetAllHandsAndStashes：GetAllHands().Concat(GetAllStashes())
                AppendHand(oppOfLocal);
                AppendHand(local);
                AppendStash(oppOfLocal);
                AppendStash(local);
                break;
            case "AllHandsAndSkills":
                AppendHand(local);
                AppendSkills(local);
                AppendHand(oppOfLocal);
                AppendSkills(oppOfLocal);
                break;
            case "AllSocketEffects":
                // 对齐 TargetSystem.GetAllSocketEffects：OpponentSocketEffects 先于 PlayerSocketEffects
                AppendSocketEffects(oppOfLocal);
                AppendSocketEffects(local);
                break;
            case "AllBoards":
                AppendPlayerBoard(local);
                AppendPlayerBoard(oppOfLocal);
                break;
            case "SelectionSet":
                if (ctx.SelectionCards != null)
                {
                    for (int i = 0; i < ctx.SelectionCards.Count; i++)
                    {
                        var c = ctx.SelectionCards[i];
                        if (selfCard == null || !ReferenceEquals(c, selfCard))
                            dest.Add((c, FindOwner(c, ctx)));
                    }
                }
                break;
            default:
                AppendHand(selfOwner);
                break;
        }
    }
}
