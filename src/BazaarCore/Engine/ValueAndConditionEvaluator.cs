using System.Runtime.CompilerServices;
using BazaarCore.Data;
using BazaarCore.Models;
using BazaarCore.Runtime;

namespace BazaarCore.Engine;

/// <summary>
/// 统一求值器：对齐官方 BazaarGameShared.dll 实现全部 Value / Modifier / Conditional / Prerequisite 与 Spawn Constraint 求值。
/// </summary>
public static class ValueAndConditionEvaluator
{
    /// <summary>统一委托至 <see cref="CardTagContract.IsOfficialVisibleCardTag"/>（单一权威可见 ECardTag 契约）。</summary>
    internal static bool IsOfficialVisibleCardTag(string? tag)
        => CardTagContract.IsOfficialVisibleCardTag(tag);

    // 为测试与扩展运行时提供轻量化遭遇访问记录与沙暴状态覆盖（不改动 ExecutionContext 公共签名）
    private static readonly ConditionalWeakTable<RuleExecutionContext, HashSet<string>> VisitedEncounterOverrides = new();
    private static readonly ConditionalWeakTable<RuleExecutionContext, StrongBox<bool>> SandstormOverrides = new();

    internal static void SetVisitedEncounters(RuleExecutionContext ctx, IEnumerable<string> encounterIds)
    {
        var set = new HashSet<string>(encounterIds, StringComparer.OrdinalIgnoreCase);
        VisitedEncounterOverrides.AddOrUpdate(ctx, set);
    }

    internal static void SetSandstormActive(RuleExecutionContext ctx, bool isActive)
    {
        ctx.SandstormActiveOverride = isActive;
    }

    public static double EvaluateValue(RuleNode? node, RuleExecutionContext ctx, double fallback = 0)
    {
        if (node == null) return fallback;

        if (string.Equals(node.Type, "TReferenceValueAttributeChange", StringComparison.Ordinal))
        {
            // 对齐官方 TReferenceValueAttributeChange：若无事件增量则对 DefaultValue 应用 Modifier，有增量则先应用 Modifier 再取绝对值
            if (HasDeltaEventFlag(ctx))
                return Math.Abs(ApplyModifier(node.Modifier, ctx, ctx.LastAttributeChangeDelta));
            return ApplyModifier(node.Modifier, ctx, node.DefaultValue ?? fallback);
        }

        double val = node.Type switch
        {
            "TFixedValue" => node.GetFixedNumericValue() is double fv ? (float)fv : fallback,
            "TRangeValue" => EvaluateRangeValue(node, ctx),
            "TReferenceValueCardAttribute" => EvaluateCardAttr(node, ctx, unscaled: false, aggregate: false),
            "TReferenceValueCardAttributeUnscaled" => EvaluateCardAttr(node, ctx, unscaled: true, aggregate: false),
            "TReferenceValueCardAttributeAggregate" => EvaluateCardAttr(node, ctx, unscaled: false, aggregate: true),
            "TReferenceValuePlayerAttribute" => EvaluatePlayerAttr(node, ctx, unscaled: false),
            "TReferenceValuePlayerAttributeUnscaled" => EvaluatePlayerAttr(node, ctx, unscaled: true),
            "TReferenceValueCardCount" => EvaluateCardCount(node, ctx),
            "TReferenceValueUniqueCardCount" => EvaluateUniqueCardCount(node, ctx),
            "TReferenceValueCardTagCount" => EvaluateTagCount(node, ctx),
            "TReferenceValueCardHeroCount" => EvaluateHeroCount(node, ctx),
            _ => node.GetFixedNumericValue() ?? node.DefaultValue ?? fallback
        };

        // TFixedValue 在官方语义中不挂载 Modifier；其余 TRangeValue / TReferenceValue* 统一应用 Modifier
        if (!string.Equals(node.Type, "TFixedValue", StringComparison.Ordinal))
            val = ApplyModifier(node.Modifier, ctx, val);

        return val;
    }

    // 说明：供 HasDeltaEvent 判定的无侵入辅助属性扩展，默认以 LastAttributeChangeDelta != 0 为准
    private static readonly ConditionalWeakTable<RuleExecutionContext, StrongBox<bool>> DeltaEventOverrides = new();

    internal static void SetHasDeltaEvent(RuleExecutionContext ctx, bool hasDeltaEvent)
    {
        DeltaEventOverrides.AddOrUpdate(ctx, new StrongBox<bool>(hasDeltaEvent));
    }

    private static bool HasDeltaEventFlag(RuleExecutionContext ctx)
        => (DeltaEventOverrides.TryGetValue(ctx, out var box) && box.Value)
           || Math.Abs(ctx.LastAttributeChangeDelta) > 0;

    private static double EvaluateValueWithExplicitTargets(RuleNode node, IReadOnlyList<CardInstance> targets, RuleExecutionContext ctx)
    {
        double val = targets.Count == 0
            ? (node.DefaultValue ?? 0)
            : node.Type switch
            {
                "TReferenceValueCardAttribute" => targets[0].HasAttribute(node.ResolveCardAttributeName("Ammo"))
                    ? GetCardAttr(targets[0], node.ResolveCardAttributeName("Ammo"), ctx, unscaled: false)
                    : (node.DefaultValue ?? 0),
                "TReferenceValueCardAttributeUnscaled" => targets[0].HasAttribute(node.ResolveCardAttributeName("Ammo"))
                    ? GetCardAttr(targets[0], node.ResolveCardAttributeName("Ammo"), ctx, unscaled: true)
                    : (node.DefaultValue ?? 0),
                "TReferenceValueCardAttributeAggregate" => targets.Sum(c => c.HasAttribute(node.ResolveCardAttributeName("Ammo")) ? GetCardAttr(c, node.ResolveCardAttributeName("Ammo"), ctx, unscaled: false) : 0),
                "TReferenceValueCardCount" => targets.Count,
                "TReferenceValueUniqueCardCount" => targets.Select(c => c.Template.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
                "TReferenceValueCardTagCount" => CountTags(targets, node.Distinct ?? true),
                "TReferenceValueCardHeroCount" => CountHeroes(targets, node.IncludeCommon ?? true),
                _ => node.DefaultValue ?? 0
            };

        return ApplyModifier(node.Modifier, ctx, val);
    }

    private static double ApplyModifier(ValueModifierNode? modifier, RuleExecutionContext ctx, double originalValue)
    {
        if (modifier?.Value == null) return originalValue;
        // 对齐官方 TValueModifier.GetModifiedValue(float, ...) 单精度浮点运算与取整口径
        float orig = (float)originalValue;
        float modVal = (float)EvaluateValue(modifier.Value, ctx, 0);
        bool shouldRound = modifier.ShouldRound ?? true;
        return modifier.ModifyMode switch
        {
            "Subtract" => orig - modVal,
            "Multiply" => shouldRound ? OfficialRound(orig * modVal) : (orig * modVal),
            "Divide" => modVal == 0f
                ? orig
                : (shouldRound ? OfficialRound(orig / modVal) : (orig / modVal)),
            _ => orig + modVal
        };
    }

    private static double OfficialRound(float value)
    {
        if (float.IsNaN(value)) return 0;
        if (value > 0f && value < 1f) return 1;
        return SafeMath.ToSafeInt(value, -SafeMath.DefaultCombatMax, SafeMath.DefaultCombatMax, MidpointRounding.AwayFromZero);
    }

    private static double EvaluateRangeValue(RuleNode node, RuleExecutionContext ctx)
    {
        double min = node.MinValue ?? 0;
        double max = node.MaxValue ?? 1;
        double maxExclusive = max + 1.0;
        if (maxExclusive <= min) return min;
        double raw = Math.Floor(min + ctx.Rng.NextDouble() * (maxExclusive - min));
        double cap = Math.Floor(maxExclusive - 1.0);
        if (cap >= min && raw > cap) raw = cap;
        return raw;
    }

    private static double GetCardAttr(CardInstance card, string attr, RuleExecutionContext ctx, bool unscaled = false)
    {
        var prices = ctx.Repo?.GameMode.StandardPrices;
        // 多附魔隔离域读取：当正在执行该卡某附魔的专属 Ability，且该附魔对 attr（如 Atlas/Globe 等共享 Custom_1 或同名动作参数）
        // 建立了独立隔离底值时，优先读取该附魔专属隔离域，防止多附魔间累加膨胀或跨附魔串台。
        if (!unscaled
            && ReferenceEquals(card, ctx.SelfCard)
            && ctx.ActiveExecution.Ability != null)
        {
            string? ownerEnch = card.GetEnchantmentOwner(ctx.ActiveExecution.Ability);
            if (!string.IsNullOrEmpty(ownerEnch) && card.HasIsolatedEnchantmentAttributeFor(ownerEnch, attr))
                return Math.Round(card.GetEnchantmentAttribute(attr, ownerEnch), MidpointRounding.AwayFromZero);
        }
        double raw = unscaled ? card.GetAttributeUnscaled(attr, prices) : card.GetAttribute(attr, prices);
        return Math.Round(raw, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// 递归检查数值表达式节点及其 Modifier 子树是否包含 Target == null 的卡牌引用节点（修复 P0-06：
    /// 覆盖 Eagle Sigil、Sunderer、Streaming Setup、Clean Storefront 与 [Shrouded Figure] Absorb Memories）。
    /// </summary>
    internal static bool ContainsNullTargetCardRef(RuleNode? node, int depth = 0)
    {
        if (node == null || depth > 8) return false;
        if (node.Target == null
            && node.Type is "TReferenceValueCardAttribute"
                or "TReferenceValueCardAttributeUnscaled"
                or "TReferenceValueCardAttributeAggregate"
                or "TReferenceValueCardTagCount"
                or "TReferenceValueCardHeroCount"
                or "TReferenceValueCardCount"
                or "TReferenceValueUniqueCardCount")
        {
            return true;
        }
        if (node.Modifier?.Value != null && ContainsNullTargetCardRef(node.Modifier.Value, depth + 1))
            return true;
        if (node.ReferenceValue != null && ContainsNullTargetCardRef(node.ReferenceValue, depth + 1))
            return true;
        var innerVal = node.GetValueNode(GameDatabaseLoader.JsonOptions);
        if (innerVal != null && ContainsNullTargetCardRef(innerVal, depth + 1))
            return true;
        return false;
    }

    private static List<CardInstance> ResolveValueTargets(RuleNode? target, RuleExecutionContext ctx)
    {
        if (target == null)
            return ctx.CurrentTargetCard != null ? [ctx.CurrentTargetCard] : [];
        return AbilityExecutor.ResolveActionTargets(target, ctx, int.MaxValue);
    }

    private static double EvaluateCardAttr(RuleNode node, RuleExecutionContext ctx, bool unscaled, bool aggregate)
    {
        var attr = node.ResolveCardAttributeName("Ammo");
        if (node.Target == null)
        {
            var cur = ctx.CurrentTargetCard;
            if (cur == null) return node.DefaultValue ?? 0;
            if (aggregate)
                return cur.HasAttribute(attr) ? GetCardAttr(cur, attr, ctx, unscaled) : 0;
            return cur.HasAttribute(attr) ? GetCardAttr(cur, attr, ctx, unscaled) : (node.DefaultValue ?? 0);
        }

        var cards = TargetResolver.RentCardList(out bool pooled);
        try
        {
            AbilityExecutor.ResolveActionTargetsInto(node.Target, ctx, cards, int.MaxValue);
            if (cards.Count == 0) return node.DefaultValue ?? 0;

            if (aggregate)
            {
                double sum = 0;
                for (int i = 0; i < cards.Count; i++)
                {
                    if (cards[i].HasAttribute(attr))
                        sum += GetCardAttr(cards[i], attr, ctx, unscaled);
                }
                return sum;
            }

            return cards[0].HasAttribute(attr)
                ? GetCardAttr(cards[0], attr, ctx, unscaled)
                : (node.DefaultValue ?? 0);
        }
        finally
        {
            TargetResolver.ReturnCardList(cards, pooled);
        }
    }

    private static double EvaluatePlayerAttr(RuleNode node, RuleExecutionContext ctx, bool unscaled)
    {
        if (node.Target == null) return node.DefaultValue ?? 0;
        var attr = node.ResolvePlayerAttributeName("Burn");
        var players = TargetResolver.RentPlayerList(out bool pooled);
        try
        {
            TargetResolver.ResolvePlayersInto(node.Target, ctx, players);
            if (players.Count == 0) return node.DefaultValue ?? 0;
            double raw = unscaled ? players[0].GetAttributeUnscaled(attr) : players[0].GetAttribute(attr);
            return Math.Round(raw, MidpointRounding.AwayFromZero);
        }
        finally
        {
            TargetResolver.ReturnPlayerList(players, pooled);
        }
    }

    private static double EvaluateCardCount(RuleNode node, RuleExecutionContext ctx)
    {
        if (node.Target == null)
            return ctx.CurrentTargetCard != null ? 1 : (node.DefaultValue ?? 0);
        var cards = TargetResolver.RentCardList(out bool pooled);
        try
        {
            AbilityExecutor.ResolveActionTargetsInto(node.Target, ctx, cards, int.MaxValue);
            return cards.Count == 0 ? (node.DefaultValue ?? 0) : cards.Count;
        }
        finally
        {
            TargetResolver.ReturnCardList(cards, pooled);
        }
    }

    private static double EvaluateUniqueCardCount(RuleNode node, RuleExecutionContext ctx)
    {
        if (node.Target == null)
            return ctx.CurrentTargetCard != null ? 1 : (node.DefaultValue ?? 0);
        var cards = TargetResolver.RentCardList(out bool pooled);
        try
        {
            AbilityExecutor.ResolveActionTargetsInto(node.Target, ctx, cards, int.MaxValue);
            if (cards.Count == 0) return node.DefaultValue ?? 0;
            if (cards.Count == 1) return 1;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < cards.Count; i++)
                seen.Add(cards[i].Template.Id);
            return seen.Count;
        }
        finally
        {
            TargetResolver.ReturnCardList(cards, pooled);
        }
    }

    private static double EvaluateTagCount(RuleNode node, RuleExecutionContext ctx)
    {
        if (node.Target == null)
        {
            if (ctx.CurrentTargetCard == null) return node.DefaultValue ?? 0;
            var single = TargetResolver.RentCardList(out bool sPooled);
            try
            {
                single.Add(ctx.CurrentTargetCard);
                return CountTags(single, node.Distinct ?? true);
            }
            finally
            {
                TargetResolver.ReturnCardList(single, sPooled);
            }
        }
        var cards = TargetResolver.RentCardList(out bool pooled);
        try
        {
            AbilityExecutor.ResolveActionTargetsInto(node.Target, ctx, cards, int.MaxValue);
            if (cards.Count == 0) return node.DefaultValue ?? 0;
            return CountTags(cards, node.Distinct ?? true);
        }
        finally
        {
            TargetResolver.ReturnCardList(cards, pooled);
        }
    }

    private static double EvaluateHeroCount(RuleNode node, RuleExecutionContext ctx)
    {
        if (node.Target == null)
        {
            if (ctx.CurrentTargetCard == null) return node.DefaultValue ?? 0;
            var single = TargetResolver.RentCardList(out bool sPooled);
            try
            {
                single.Add(ctx.CurrentTargetCard);
                return CountHeroes(single, node.IncludeCommon ?? true);
            }
            finally
            {
                TargetResolver.ReturnCardList(single, sPooled);
            }
        }
        var cards = TargetResolver.RentCardList(out bool pooled);
        try
        {
            AbilityExecutor.ResolveActionTargetsInto(node.Target, ctx, cards, int.MaxValue);
            if (cards.Count == 0) return node.DefaultValue ?? 0;
            return CountHeroes(cards, node.IncludeCommon ?? true);
        }
        finally
        {
            TargetResolver.ReturnCardList(cards, pooled);
        }
    }

    private static int CountTags(IReadOnlyList<CardInstance> cards, bool distinct)
    {
        if (distinct)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in cards)
            {
                foreach (var t in EnumerateOfficialCardTags(c))
                    set.Add(t);
            }
            return set.Count;
        }

        int total = 0;
        foreach (var c in cards)
        {
            foreach (var _ in EnumerateOfficialCardTags(c))
                total++;
        }
        return total;
    }

    private static IEnumerable<string> EnumerateOfficialCardTags(CardInstance c)
    {
        // D1-P1-02 (#124-5)：复用 CardInstance.GetAllTags() 逐层正/负标签叠算结果，再过滤为官方可见标签集合
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in c.GetAllTags())
        {
            if (CardTagContract.IsOfficialVisibleCardTag(t))
                seen.Add(t);
        }
        return seen;
    }

    private static int CountHeroes(IReadOnlyList<CardInstance> cards, bool includeCommon)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in cards)
        {
            foreach (var h in c.Template.Heroes)
            {
                if (!includeCommon && string.Equals(h, "Common", StringComparison.OrdinalIgnoreCase))
                    continue;
                set.Add(h);
            }
        }
        return set.Count;
    }

    public static bool Compare(double left, string? op, double right) => op switch
    {
        "Equal" => Math.Abs(left - right) < 1e-6,
        "NotEqual" => Math.Abs(left - right) >= 1e-6,
        "GreaterThan" => left > right,
        "GreaterThanOrEqual" => left >= right,
        "LessThan" => left < right,
        "LessThanOrEqual" => left <= right,
        _ => Math.Abs(left - right) < 1e-6
    };

    public static bool EvaluatePrerequisites(List<RuleNode>? prereqs, RuleExecutionContext ctx)
    {
        if (prereqs == null || prereqs.Count == 0) return true;
        foreach (var p in prereqs)
        {
            if (!EvaluatePrerequisite(p, ctx)) return false;
        }
        return true;
    }

    private static readonly RuleNode DefaultSelfCardTarget = new() { Type = "TTargetCardSelf" };
    private static readonly RuleNode DefaultAbsPlayerTarget = new() { Type = "TTargetPlayerAbsolute", TargetMode = "Player" };

    public static bool EvaluatePrerequisite(RuleNode p, RuleExecutionContext ctx)
    {
        switch (p.Type)
        {
            case "TPrerequisiteCardCount":
            {
                var cards = TargetResolver.RentCardList(out bool pooled);
                try
                {
                    AbilityExecutor.ResolveActionTargetsInto(p.Subject ?? DefaultSelfCardTarget, ctx, cards, int.MaxValue);
                    return Compare(cards.Count, p.ResolveComparisonOperator(preferComparisonField: true), p.Amount ?? 0);
                }
                finally
                {
                    TargetResolver.ReturnCardList(cards, pooled);
                }
            }
            case "TPrerequisitePlayer":
            {
                var players = TargetResolver.RentPlayerList(out bool pooled);
                try
                {
                    TargetResolver.ResolvePlayersInto(p.Subject ?? DefaultAbsPlayerTarget, ctx, players);
                    return players.Count > 0;
                }
                finally
                {
                    TargetResolver.ReturnPlayerList(players, pooled);
                }
            }
            case "TPrerequisiteRun":
            {
                var cond = p.GetSingleCondition(GameDatabaseLoader.JsonOptions);
                return cond == null || EvaluateRunOrPlayerCondition(cond, ctx);
            }
            case "TPrerequisiteCardAttributeComparator":
            {
                var op = p.ResolveComparisonOperator("Equal", preferComparisonField: true);
                if (p.SubjectOther == null && string.IsNullOrEmpty(p.AttributeOther))
                {
                    return op is "Equal" or "GreaterThanOrEqual" or "LessThanOrEqual";
                }

                var leftCards = AbilityExecutor.ResolveActionTargets(p.Subject ?? DefaultSelfCardTarget, ctx, int.MaxValue);
                var rightCards = p.SubjectOther == null
                    ? leftCards
                    : AbilityExecutor.ResolveActionTargets(p.SubjectOther, ctx, int.MaxValue);

                var leftAttr = p.ResolveCardAttributeName("Ammo", preferAttributeField: true);
                var rightAttr = string.IsNullOrWhiteSpace(p.AttributeOther) ? leftAttr : p.AttributeOther;
                var leftVals = leftCards.Select(c => GetCardAttr(c, leftAttr, ctx)).ToList();
                var rightVals = rightCards.Select(c => GetCardAttr(c, rightAttr, ctx)).ToList();
                return leftVals.All(a => rightVals.All(o => Compare(a, op, o)));
            }
            default:
                return true;
        }
    }

    internal static bool ContainsExtremeCondition(RuleNode? cond)
    {
        if (cond == null) return false;
        if (cond.Type is "TCardConditionalAttributeHighest" or "TCardConditionalAttributeLowest"
            or "TCardConditionalSizeLargest" or "TCardConditionalSizeSmallest")
            return true;
        if (cond.Type is "TCardConditionalAnd" or "TCardConditionalOr")
        {
            foreach (var sub in cond.GetConditionList(GameDatabaseLoader.JsonOptions))
            {
                if (ContainsExtremeCondition(sub)) return true;
            }
        }
        return false;
    }

    internal static bool EvaluateCardConditionNonExtreme(RuleNode? cond, CardInstance card, PlayerState owner, RuleExecutionContext ctx)
    {
        if (cond == null) return true;
        if (cond.Type is "TCardConditionalAttributeHighest" or "TCardConditionalAttributeLowest"
            or "TCardConditionalSizeLargest" or "TCardConditionalSizeSmallest")
            return true;

        if (cond.Type == "TCardConditionalAnd")
        {
            return cond.GetConditionList(GameDatabaseLoader.JsonOptions)
                .All(c => EvaluateCardConditionNonExtreme(c, card, owner, ctx));
        }
        if (cond.Type == "TCardConditionalOr")
        {
            var subs = cond.GetConditionList(GameDatabaseLoader.JsonOptions);
            if (subs.Any(ContainsExtremeCondition))
                return true;
            return subs.Any(c => EvaluateCardConditionNonExtreme(c, card, owner, ctx));
        }
        return EvaluateCardCondition(cond, card, owner, ctx);
    }

    /// <summary>
    /// 完全复刻官方 ITCardConditional.Filter 与 SortedCardConditionalSet 分层集合过滤语义：
    /// TCardConditionalAnd 先执行 Normal（含 SizeLargest/Smallest）再 Composite 再 Aggregate（AttributeHighest/Lowest）；
    /// TCardConditionalOr 在同层原始输入集上求并集；其余叶子节点按条件过滤，其中极值条件在当前过滤池内求胜者。
    /// </summary>
    internal static List<(CardInstance Card, PlayerState Owner)> FilterCardCandidatePairs(
        RuleNode cond,
        List<(CardInstance Card, PlayerState Owner)> pairs,
        RuleExecutionContext ctx)
    {
        if (pairs.Count == 0) return [];

        switch (cond.Type)
        {
            case "TCardConditionalAnd":
            {
                var subs = cond.GetConditionList(GameDatabaseLoader.JsonOptions);
                var current = new List<(CardInstance Card, PlayerState Owner)>(pairs);
                // 3 遍原位索引分类（Normal -> Composite -> Aggregate），彻底消除 3 个临时 List<RuleNode> 分配
                for (int i = 0; i < subs.Count && current.Count > 0; i++)
                {
                    var sub = subs[i];
                    if (sub.Type is not ("TCardConditionalAnd" or "TCardConditionalOr" or "TCardConditionalAttributeHighest" or "TCardConditionalAttributeLowest"))
                        current = FilterCardCandidatePairs(sub, current, ctx);
                }
                for (int i = 0; i < subs.Count && current.Count > 0; i++)
                {
                    var sub = subs[i];
                    if (sub.Type is "TCardConditionalAnd" or "TCardConditionalOr")
                        current = FilterCardCandidatePairs(sub, current, ctx);
                }
                for (int i = 0; i < subs.Count && current.Count > 0; i++)
                {
                    var sub = subs[i];
                    if (sub.Type is "TCardConditionalAttributeHighest" or "TCardConditionalAttributeLowest")
                        current = FilterCardCandidatePairs(sub, current, ctx);
                }
                return current;
            }

            case "TCardConditionalOr":
            {
                var subs = cond.GetConditionList(GameDatabaseLoader.JsonOptions);
                var matched = new HashSet<CardInstance>(ReferenceEqualityComparer.Instance);
                for (int i = 0; i < subs.Count; i++)
                {
                    var sub = subs[i];
                    if (sub.Type is not ("TCardConditionalAnd" or "TCardConditionalOr" or "TCardConditionalAttributeHighest" or "TCardConditionalAttributeLowest"))
                    {
                        var part = FilterCardCandidatePairs(sub, pairs, ctx);
                        for (int k = 0; k < part.Count; k++) matched.Add(part[k].Card);
                    }
                }
                for (int i = 0; i < subs.Count; i++)
                {
                    var sub = subs[i];
                    if (sub.Type is "TCardConditionalAnd" or "TCardConditionalOr")
                    {
                        var part = FilterCardCandidatePairs(sub, pairs, ctx);
                        for (int k = 0; k < part.Count; k++) matched.Add(part[k].Card);
                    }
                }
                for (int i = 0; i < subs.Count; i++)
                {
                    var sub = subs[i];
                    if (sub.Type is "TCardConditionalAttributeHighest" or "TCardConditionalAttributeLowest")
                    {
                        var part = FilterCardCandidatePairs(sub, pairs, ctx);
                        for (int k = 0; k < part.Count; k++) matched.Add(part[k].Card);
                    }
                }

                var res = new List<(CardInstance, PlayerState)>(matched.Count);
                for (int i = 0; i < pairs.Count; i++)
                {
                    if (matched.Contains(pairs[i].Card)) res.Add(pairs[i]);
                }
                return res;
            }

            case "TCardConditionalAttributeHighest":
            {
                // 严格对齐官方反编译 TCardConditionalAttributeHighest.cs:20-29（int num = 0; val > num；全员 <= 0 返回空集）
                string attr = cond.ResolveCardAttributeName("Ammo");
                int bestIdx = -1;
                double bestVal = 0;
                for (int i = 0; i < pairs.Count; i++)
                {
                    double v = GetCardAttr(pairs[i].Card, attr, ctx);
                    if (v > bestVal)
                    {
                        bestVal = v;
                        bestIdx = i;
                    }
                }
                return bestIdx < 0 ? [] : [pairs[bestIdx]];
            }

            case "TCardConditionalAttributeLowest":
            {
                string attr = cond.ResolveCardAttributeName("Ammo");
                int bestIdx = -1;
                double bestVal = 0;
                for (int i = 0; i < pairs.Count; i++)
                {
                    if (!pairs[i].Card.HasAttribute(attr)) continue;
                    double v = GetCardAttr(pairs[i].Card, attr, ctx);
                    if (bestIdx < 0 || v < bestVal)
                    {
                        bestVal = v;
                        bestIdx = i;
                    }
                }
                return bestIdx < 0 ? [] : [pairs[bestIdx]];
            }

            case "TCardConditionalSizeLargest":
            {
                int maxSize = (int)CardSize.Small;
                for (int i = 0; i < pairs.Count; i++)
                {
                    int sz = (int)pairs[i].Card.EffectiveSize;
                    if (sz > maxSize) maxSize = sz;
                }
                var res = new List<(CardInstance, PlayerState)>(pairs.Count);
                for (int i = 0; i < pairs.Count; i++)
                {
                    if ((int)pairs[i].Card.EffectiveSize == maxSize) res.Add(pairs[i]);
                }
                return res;
            }

            case "TCardConditionalSizeSmallest":
            {
                int minSize = (int)CardSize.Large;
                for (int i = 0; i < pairs.Count; i++)
                {
                    int sz = (int)pairs[i].Card.EffectiveSize;
                    if (sz < minSize) minSize = sz;
                }
                var res = new List<(CardInstance, PlayerState)>(pairs.Count);
                for (int i = 0; i < pairs.Count; i++)
                {
                    if ((int)pairs[i].Card.EffectiveSize == minSize) res.Add(pairs[i]);
                }
                return res;
            }

            default:
            {
                var res = new List<(CardInstance, PlayerState)>(pairs.Count);
                foreach (var (c, owner) in pairs)
                {
                    if (EvaluateCardCondition(cond, c, owner, ctx))
                        res.Add((c, owner));
                }
                return res;
            }
        }
    }

    public static bool EvaluateCardCondition(RuleNode? cond, CardInstance card, PlayerState owner, RuleExecutionContext ctx)
    {
        if (cond == null) return true;
        return cond.Type switch
        {
            "TCardConditionalAnd" => EvaluateCardConditionList(cond.GetConditionList(GameDatabaseLoader.JsonOptions), card, owner, ctx, requireAll: true),
            "TCardConditionalOr" => EvaluateCardConditionList(cond.GetConditionList(GameDatabaseLoader.JsonOptions), card, owner, ctx, requireAll: false),
            "TCardConditionalTag" => MatchListOperator(cond.Tags, cond.Operator, t => CardTagContract.IsOfficialVisibleCardTag(t) && card.HasTag(t)),
            "TCardConditionalHiddenTag" => MatchListOperator(cond.Tags ?? cond.HiddenTags, cond.Operator, t => card.HasHiddenTag(t)),
            "TCardConditionalId" => EvaluateCardIdCondition(cond, card),
            "TCardConditionalAttribute" => EvaluateCardAttributeCondition(cond, card, ctx),
            "TCardConditionalTier" => ApplyNegation(
                cond.Tiers != null && cond.Tiers.Contains(TierToName(card.Tier), StringComparer.OrdinalIgnoreCase),
                cond.IsNot),
            "TCardConditionalSize" => ApplyNegation(
                cond.Sizes != null && cond.Sizes.Contains(SizeToName(card.EffectiveSize), StringComparer.OrdinalIgnoreCase),
                cond.IsNot),
            "TCardConditionalSizeComparison" => EvaluateSizeComparison(cond, card, ctx),
            "TCardConditionalType" => ApplyNegation(
                string.Equals(card.Template.Type, cond.CardType, StringComparison.OrdinalIgnoreCase),
                cond.IsNot),
            "TCardConditionalCanCrit" => ApplyNegation(EvaluateCanCrit(card), cond.IsNot),
            // 对齐原版 TCardConditionalHasEnchantment.cs：Skill/SocketEffect 非 IEnchantable 时 Enchantment 视为 null
            "TCardConditionalHasEnchantment" => ApplyNegation(
                EvaluateHasEnchantment(cond, card),
                cond.IsNot),
            "TCardConditionalEnchantmentEligible" => ApplyNegation(
                !string.IsNullOrEmpty(cond.Enchantment)
                && card.Template.Enchantments != null
                && (card.Template.Enchantments.ContainsKey(cond.Enchantment)
                    || card.Template.Enchantments.Keys.Any(k => string.Equals(k, cond.Enchantment, StringComparison.OrdinalIgnoreCase))),
                cond.IsNot),
            "TCardConditionalHero" => MatchListOperator(
                cond.Heroes,
                cond.Operator,
                h => card.Template.Heroes.Contains(h, StringComparer.OrdinalIgnoreCase)),
            "TCardConditionalPlayerHero" => EvaluateCardPlayerHero(cond, card, ctx),
            "TCardConditionalTriggerSource" => ApplyNegation(ReferenceEquals(card, ctx.TriggerSourceCard), cond.IsNot),
            "TCardConditionalTriggerEffectOwner" => EvaluateTriggerEffectOwner(cond, ctx),
            "TCardConditionalState" => MatchListOperator(cond.States, cond.Operator, st => MatchCardState(card, st)),
            "TCardConditionalAttributeHighest" => IsExtremeAttr(card, owner, cond.ResolveCardAttributeName("Ammo"), highest: true, ctx),
            "TCardConditionalAttributeLowest" => IsExtremeAttr(card, owner, cond.ResolveCardAttributeName("Ammo"), highest: false, ctx),
            "TCardConditionalSizeLargest" => IsExtremeSize(card, owner, largest: true, ctx),
            "TCardConditionalSizeSmallest" => IsExtremeSize(card, owner, largest: false, ctx),
            "TCardConditionalPosition" => EvaluateCardPositionCondition(cond, card, ctx),
            _ => true
        };
    }

    /// <summary>
    /// 评估候选卡是否位于指定分区（如 SelfHand）的最左/最右端（支持 IsNot 取反，如历史卡「除己方最左侧物品外的所有物品」）。
    /// 严格对齐 TargetResolver.NormalizeDirectionalMode，自动兼容镜渊倒转仪方向反转。
    /// </summary>
    private static bool EvaluateCardPositionCondition(RuleNode cond, CardInstance card, RuleExecutionContext ctx)
    {
        if (card.StartSlot < 0)
            return ApplyNegation(false, cond.IsNot);

        var sectionName = string.IsNullOrWhiteSpace(cond.TargetSection) ? "SelfHand" : cond.TargetSection!;
        var selfPlayer = ctx.SelfCard != null ? TargetResolver.FindOwner(ctx.SelfCard, ctx) : ctx.SelfPlayer;
        var oppPlayer = ReferenceEquals(selfPlayer, ctx.SelfPlayer) ? ctx.OpponentPlayer : ctx.SelfPlayer;

        List<CardInstance>? pool = sectionName switch
        {
            "SelfHand" => selfPlayer.Hand.Cards,
            "SelfStash" => selfPlayer.Stash.Cards,
            "OpponentHand" => oppPlayer?.Hand.Cards,
            "OpponentStash" => oppPlayer?.Stash.Cards,
            _ => selfPlayer.Hand.Cards
        };
        if (pool == null || pool.Count == 0)
            return ApplyNegation(false, cond.IsNot);

        string? effectiveMode = TargetResolver.NormalizeDirectionalMode(cond.TargetMode ?? "LeftMostCard", ctx.SelfCard);
        bool leftMost = string.Equals(effectiveMode, "LeftMostCard", StringComparison.OrdinalIgnoreCase)
            || string.Equals(effectiveMode, "LeftMost", StringComparison.OrdinalIgnoreCase);

        CardInstance? extreme = null;
        int bestSlot = leftMost ? int.MaxValue : int.MinValue;
        for (int i = 0; i < pool.Count; i++)
        {
            var c = pool[i];
            if (c.StartSlot < 0 || c.IsDestroyed || c.IsDisabled)
                continue;
            if (cond.ExcludeSelf == true && ReferenceEquals(c, ctx.SelfCard))
                continue;
            if (extreme == null || (leftMost ? c.StartSlot < bestSlot : c.StartSlot >= bestSlot))
            {
                extreme = c;
                bestSlot = c.StartSlot;
            }
        }

        bool isMatch = extreme != null && ReferenceEquals(card, extreme);
        return ApplyNegation(isMatch, cond.IsNot);
    }

    private static bool EvaluateCardAttributeCondition(RuleNode cond, CardInstance card, RuleExecutionContext ctx)
    {
        var attr = cond.ResolveCardAttributeName("Ammo", preferAttributeField: true);
        var op = cond.ResolveComparisonOperator();
        if (!card.HasAttribute(attr))
        {
            // 被动无冷却卡（未声明 CooldownMax 或 CooldownMax<=0）在显式判等 CooldownMax == 0 时按 0 匹配，
            // 同时 <= N 与 TCardConditionalAttributeLowest(CooldownMax) 仍严格排除无冷却被动卡
            if (attr.Equals("CooldownMax", StringComparison.OrdinalIgnoreCase)
                && string.Equals(op, "Equal", StringComparison.OrdinalIgnoreCase))
            {
                return Math.Abs(EvaluateCardConditionalComparisonValue(cond, card, ctx, 0)) < 1e-9;
            }
            return false;
        }
        return Compare(
            GetCardAttr(card, attr, ctx),
            op,
            EvaluateCardConditionalComparisonValue(cond, card, ctx, 0));
    }

    private static bool EvaluateCardConditionList(List<RuleNode> list, CardInstance card, PlayerState owner, RuleExecutionContext ctx, bool requireAll)
    {
        if (requireAll)
        {
            for (int i = 0; i < list.Count; i++)
                if (!EvaluateCardCondition(list[i], card, owner, ctx)) return false;
            return true;
        }
        for (int i = 0; i < list.Count; i++)
            if (EvaluateCardCondition(list[i], card, owner, ctx)) return true;
        return false;
    }

    private static bool ApplyNegation(bool raw, bool? isNot) => isNot == true ? !raw : raw;

    private static bool EvaluateCardIdCondition(RuleNode cond, CardInstance card)
    {
        bool raw;
        if (cond.Ids != null && cond.Ids.Count > 0)
        {
            raw = MatchListOperator(cond.Ids, cond.Operator, id => IdMatches(card.Template.Id, id));
        }
        else
        {
            raw = IdMatches(card.Template.Id, cond.Id);
        }
        return ApplyNegation(raw, cond.IsNot);
    }

    private static bool IdMatches(string? templateId, string? targetId)
    {
        if (string.IsNullOrEmpty(templateId) || string.IsNullOrEmpty(targetId))
            return false;
        if (Guid.TryParse(templateId, out var g1) && Guid.TryParse(targetId, out var g2))
            return g1 == g2;
        return string.Equals(templateId, targetId, StringComparison.OrdinalIgnoreCase);
    }

    private static bool EvaluateHasEnchantment(RuleNode cond, CardInstance card)
    {
        // 支持多附魔槽（棱彩军械库 / 万物附魔 / 多重附魔）：
        // 1) 未指定附魔名时：检查卡牌是否没有任何非 Tiny 附魔（兼容 Skill/SocketEffect 与正交 Tiny 属性）；
        // 2) 指定附魔名时：遍历主附魔与所有 ExtraEnchantments（HasEnchantment 大小写无关），避免副槽附魔漏判。
        return string.IsNullOrEmpty(cond.Enchantment)
            ? card.NonTinyEnchantmentCount == 0
            : card.HasEnchantment(cond.Enchantment);
    }

    private static string TierToName(CardTier tier) => tier switch
    {
        CardTier.Bronze => "Bronze",
        CardTier.Silver => "Silver",
        CardTier.Gold => "Gold",
        CardTier.Diamond => "Diamond",
        CardTier.Legendary => "Legendary",
        _ => tier.ToString()
    };

    private static string SizeToName(CardSize size) => size switch
    {
        CardSize.Small => "Small",
        CardSize.Medium => "Medium",
        CardSize.Large => "Large",
        _ => size.ToString()
    };

    private static readonly Func<CardInstance, bool> ComputeCanCritDelegate = ComputeCanCritUncached;

    private static bool EvaluateCanCrit(CardInstance card)
        => card.GetCachedCanCrit(ComputeCanCritDelegate);

    private static bool ComputeCanCritUncached(CardInstance card)
    {
        if (card.HasHiddenTag("CanCrit")) return true;
        if (!string.Equals(card.Template.Type, "Item", StringComparison.OrdinalIgnoreCase)) return false;
        foreach (var ab in card.ActiveAbilities)
        {
            if (ab.Trigger?.Type == "TTriggerOnCardFired" && ActionContainsCritCapableEffect(ab.Action))
            {
                return true;
            }
        }

        // 向后兼容极简合成测试卡（MakeSimpleWeapon：无任何 Ability/Aura，但模板 BaseAttributes 自带 CooldownMax 与攻防基础值；真实 GameData.db 中此类卡数为 0）
        if (card.ActiveAbilities.Count == 0
            && (card.Template.Auras == null || card.Template.Auras.Count == 0)
            && card.BaseAttributes.GetValueOrDefault("CooldownMax", 0) > 0)
        {
            return card.BaseAttributes.GetValueOrDefault("DamageAmount", 0) > 0
                || card.BaseAttributes.GetValueOrDefault("ShieldApplyAmount", 0) > 0
                || card.BaseAttributes.GetValueOrDefault("HealAmount", 0) > 0
                || card.BaseAttributes.GetValueOrDefault("BurnApplyAmount", 0) > 0
                || card.BaseAttributes.GetValueOrDefault("PoisonApplyAmount", 0) > 0;
        }

        return false;
    }

    /// <summary>递归检测动作节点（含 TActionAnd 等复合动作容器）是否包含可暴击的攻防/状态数值动作。</summary>
    private static bool ActionContainsCritCapableEffect(RuleNode? action, int depth = 0)
    {
        if (action == null || depth > 8) return false;
        if (action.Type is "TActionPlayerDamage" or "TActionPlayerShieldApply" or "TActionPlayerHeal"
            or "TActionPlayerReviveHeal" or "TActionPlayerBurnApply" or "TActionPlayerPoisonApply"
            or "TActionPlayerRegenApply")
        {
            return true;
        }
        if (action.Actions is { Count: > 0 })
        {
            for (int i = 0; i < action.Actions.Count; i++)
            {
                if (ActionContainsCritCapableEffect(action.Actions[i], depth + 1))
                    return true;
            }
        }
        return false;
    }

    private static bool EvaluateCardPlayerHero(RuleNode cond, CardInstance card, RuleExecutionContext ctx)
    {
        if (ctx.SelfCard == null) return false;
        var targetingOwner = TargetResolver.FindOwner(ctx.SelfCard, ctx);
        bool sameAsHero = cond.IsSameAsPlayerHero ?? false;
        bool containsHero = card.Template.Heroes.Contains(targetingOwner.Hero, StringComparer.OrdinalIgnoreCase);
        return sameAsHero ? containsHero : !containsHero;
    }

    private static bool EvaluateTriggerEffectOwner(RuleNode cond, RuleExecutionContext ctx)
    {
        PlayerState? srcOwner = ctx.TriggerSourceCard != null ? TargetResolver.FindOwner(ctx.TriggerSourceCard, ctx) : null;
        PlayerState? selfOwner = ctx.SelfCard != null ? TargetResolver.FindOwner(ctx.SelfCard, ctx) : null;
        string mode = cond.OwnerComparison ?? cond.TriggerEffectOwner ?? "SameOwner";
        return mode switch
        {
            "DifferentOwner" => !ReferenceEquals(srcOwner, selfOwner),
            _ => ReferenceEquals(srcOwner, selfOwner)
        };
    }

    private static bool EvaluateSizeComparison(RuleNode cond, CardInstance card, RuleExecutionContext ctx)
    {
        if (cond.Target == null) return true;
        // 对齐官方 TCardConditionalSizeComparison.cs：构造 new TargetingContext(Run, TriggerSource)，EventContext 为 null
        var targetingCtx = ctx.WithCards(ctx.TriggerSourceCard);
        targetingCtx.TriggerSourceCard = null;
        targetingCtx.TriggerTargetCard = null;
        var compareTargets = TargetResolver.ResolveCards(cond.Target, targetingCtx, int.MaxValue);
        string op = cond.ResolveComparisonOperator("LessThan", preferComparisonField: true)!;
        int mySize = (int)card.EffectiveSize;
        foreach (var t in compareTargets)
        {
            if (!Compare(mySize, op, (int)t.EffectiveSize))
                return false;
        }
        return true;
    }

    private static double EvaluateCardConditionalComparisonValue(RuleNode cond, CardInstance candidateCard, RuleExecutionContext ctx, double fallback)
    {
        var node = cond.GetComparisonValueNode(GameDatabaseLoader.JsonOptions);
        if (node != null)
        {
            if (node.Target == null && node.Type is "TReferenceValueCardAttribute" or "TReferenceValueCardAttributeUnscaled"
                or "TReferenceValueCardAttributeAggregate" or "TReferenceValueCardCount"
                or "TReferenceValueUniqueCardCount" or "TReferenceValueCardTagCount" or "TReferenceValueCardHeroCount")
            {
                return EvaluateValueWithExplicitTargets(node, [candidateCard], ctx);
            }
            return EvaluateValue(node, ctx, fallback);
        }
        return cond.GetFixedComparisonValue() ?? fallback;
    }

    internal static List<PlayerState> FilterPlayerCandidates(
        RuleNode cond,
        List<PlayerState> players,
        RuleExecutionContext ctx)
    {
        if (players.Count == 0) return [];

        switch (cond.Type)
        {
            case "TPlayerConditionalAnd":
            {
                var subs = cond.GetConditionList(GameDatabaseLoader.JsonOptions);
                var current = new List<PlayerState>(players);
                for (int i = 0; i < subs.Count && current.Count > 0; i++)
                {
                    var sub = subs[i];
                    if (sub.Type is not ("TPlayerConditionalAnd" or "TPlayerConditionalOr" or "TPlayerConditionalAttributeHighest" or "TPlayerConditionalAttributeLowest"))
                        current = FilterPlayerCandidates(sub, current, ctx);
                }
                for (int i = 0; i < subs.Count && current.Count > 0; i++)
                {
                    var sub = subs[i];
                    if (sub.Type is "TPlayerConditionalAnd" or "TPlayerConditionalOr")
                        current = FilterPlayerCandidates(sub, current, ctx);
                }
                for (int i = 0; i < subs.Count && current.Count > 0; i++)
                {
                    var sub = subs[i];
                    if (sub.Type is "TPlayerConditionalAttributeHighest" or "TPlayerConditionalAttributeLowest")
                        current = FilterPlayerCandidates(sub, current, ctx);
                }
                return current;
            }

            case "TPlayerConditionalOr":
            {
                var subs = cond.GetConditionList(GameDatabaseLoader.JsonOptions);
                var matched = new HashSet<PlayerState>(ReferenceEqualityComparer.Instance);
                for (int i = 0; i < subs.Count; i++)
                {
                    var sub = subs[i];
                    if (sub.Type is not ("TPlayerConditionalAnd" or "TPlayerConditionalOr" or "TPlayerConditionalAttributeHighest" or "TPlayerConditionalAttributeLowest"))
                    {
                        var part = FilterPlayerCandidates(sub, players, ctx);
                        for (int k = 0; k < part.Count; k++) matched.Add(part[k]);
                    }
                }
                for (int i = 0; i < subs.Count; i++)
                {
                    var sub = subs[i];
                    if (sub.Type is "TPlayerConditionalAnd" or "TPlayerConditionalOr")
                    {
                        var part = FilterPlayerCandidates(sub, players, ctx);
                        for (int k = 0; k < part.Count; k++) matched.Add(part[k]);
                    }
                }
                for (int i = 0; i < subs.Count; i++)
                {
                    var sub = subs[i];
                    if (sub.Type is "TPlayerConditionalAttributeHighest" or "TPlayerConditionalAttributeLowest")
                    {
                        var part = FilterPlayerCandidates(sub, players, ctx);
                        for (int k = 0; k < part.Count; k++) matched.Add(part[k]);
                    }
                }

                var res = new List<PlayerState>(matched.Count);
                for (int i = 0; i < players.Count; i++)
                {
                    if (matched.Contains(players[i])) res.Add(players[i]);
                }
                return res;
            }

            case "TPlayerConditionalAttributeHighest":
            {
                // 严格对齐官方反编译 TPlayerConditionalAttributeHighest.cs:51-60（int num = 0; val > num）
                string attr = cond.ResolvePlayerAttributeName("HealthMax");
                PlayerState? best = null;
                double bestVal = 0;
                for (int i = 0; i < players.Count; i++)
                {
                    var p = players[i];
                    double v = Math.Round(p.GetAttribute(attr), MidpointRounding.AwayFromZero);
                    if (v > bestVal)
                    {
                        bestVal = v;
                        best = p;
                    }
                }
                return best == null ? [] : [best];
            }

            case "TPlayerConditionalAttributeLowest":
            {
                string attr = cond.ResolvePlayerAttributeName("HealthMax");
                PlayerState? best = null;
                double bestVal = 0;
                for (int i = 0; i < players.Count; i++)
                {
                    var p = players[i];
                    double v = Math.Round(p.GetAttribute(attr), MidpointRounding.AwayFromZero);
                    if (best == null || v < bestVal)
                    {
                        bestVal = v;
                        best = p;
                    }
                }
                return best == null ? [] : [best];
            }

            default:
            {
                var res = new List<PlayerState>(players.Count);
                for (int i = 0; i < players.Count; i++)
                {
                    if (EvaluatePlayerCondition(cond, players[i], ctx))
                        res.Add(players[i]);
                }
                return res;
            }
        }
    }

    public static bool EvaluatePlayerCondition(RuleNode? cond, PlayerState player, RuleExecutionContext ctx, IReadOnlyList<PlayerState>? poolOverride = null)
    {
        if (cond == null) return true;
        return cond.Type switch
        {
            "TPlayerConditionalAnd" => cond.GetConditionList(GameDatabaseLoader.JsonOptions).All(c => EvaluatePlayerCondition(c, player, ctx, poolOverride)),
            "TPlayerConditionalOr" => cond.GetConditionList(GameDatabaseLoader.JsonOptions).Any(c => EvaluatePlayerCondition(c, player, ctx, poolOverride)),
            "TPlayerConditionalAttribute" => Compare(
                Math.Round(player.GetAttribute(cond.ResolvePlayerAttributeName("Burn", preferAttributeField: true)), MidpointRounding.AwayFromZero),
                cond.ResolveComparisonOperator(),
                EvaluateComparisonValue(cond, ctx, 0)),
            "TPlayerConditionalAttributeHighest" => IsExtremePlayerAttr(player, cond.ResolvePlayerAttributeName("HealthMax"), highest: true, ctx, poolOverride),
            "TPlayerConditionalAttributeLowest" => IsExtremePlayerAttr(player, cond.ResolvePlayerAttributeName("HealthMax"), highest: false, ctx, poolOverride),
            _ => EvaluateRunOrPlayerCondition(cond, ctx)
        };
    }

    private static bool IsExtremePlayerAttr(PlayerState player, string attr, bool highest, RuleExecutionContext ctx, IReadOnlyList<PlayerState>? poolOverride)
    {
        var pool = poolOverride ?? BuildDefaultPlayerPool(ctx);
        if (pool.Count == 0) return false;
        if (highest)
        {
            // 严格对齐官方反编译 TPlayerConditionalAttributeHighest.cs:30-38（int num = 0; val > num）
            PlayerState? best = null;
            double bestVal = 0;
            for (int i = 0; i < pool.Count; i++)
            {
                var p = pool[i];
                double v = Math.Round(p.GetAttribute(attr), MidpointRounding.AwayFromZero);
                if (v > bestVal)
                {
                    bestVal = v;
                    best = p;
                }
            }
            return ReferenceEquals(player, best);
        }
        else
        {
            PlayerState? best = null;
            double bestVal = 0;
            for (int i = 0; i < pool.Count; i++)
            {
                var p = pool[i];
                double v = Math.Round(p.GetAttribute(attr), MidpointRounding.AwayFromZero);
                if (best == null || v < bestVal)
                {
                    bestVal = v;
                    best = p;
                }
            }
            return ReferenceEquals(player, best);
        }
    }

    private static List<PlayerState> BuildDefaultPlayerPool(RuleExecutionContext ctx)
    {
        var local = TargetResolver.GetLocalPlayer(ctx);
        var opp = ReferenceEquals(local, ctx.SelfPlayer) ? ctx.OpponentPlayer : ctx.SelfPlayer;
        return opp != null ? [local, opp] : [local];
    }

    public static bool EvaluateRunOrPlayerCondition(RuleNode? cond, RuleExecutionContext ctx)
    {
        if (cond == null) return true;
        return cond.Type switch
        {
            "TRunConditionalAnd" => cond.GetConditionList(GameDatabaseLoader.JsonOptions).All(c => EvaluateRunOrPlayerCondition(c, ctx)),
            "TRunConditionalOr" => cond.GetConditionList(GameDatabaseLoader.JsonOptions).Any(c => EvaluateRunOrPlayerCondition(c, ctx)),
            "TRunConditionalCurrentDay" => Compare(ctx.CurrentDay, cond.ResolveComparisonOperator(), cond.CurrentDay ?? 0),
            "TRunConditionalCurrentHour" => Compare(ctx.CurrentHour, cond.ResolveComparisonOperator(), cond.CurrentHour ?? 0),
            "TRunConditionalPlayerHero" => MatchListOperator(
                cond.Heroes,
                cond.Operator,
                h => string.Equals(TargetResolver.GetLocalPlayer(ctx).Hero, h, StringComparison.OrdinalIgnoreCase)),
            "TRunConditionalPlayMode" => MatchListOperator(
                cond.PlayModes,
                cond.Operator,
                m => string.Equals(ctx.PlayMode, m, StringComparison.OrdinalIgnoreCase)),
            "TRunConditionalCurrentEncounter" => EvaluateCurrentEncounter(cond, ctx),
            "TRunConditionalMusicNoteHasValidSocket" => EvaluateMusicNoteHasValidSocket(cond, ctx),
            "TRunConditionalGameMode" => EvaluateRunGameMode(cond, ctx),
            "TRunConditionalHasVisitedEncounter" => EvaluateHasVisitedEncounter(cond, ctx),
            "TRunConditionalSandstorm" => EvaluateSandstormCondition(cond, ctx),
            "TPlayerConditionalAnd" or "TPlayerConditionalOr" or "TPlayerConditionalAttribute"
                or "TPlayerConditionalAttributeHighest" or "TPlayerConditionalAttributeLowest"
                => EvaluatePlayerCondition(cond, ctx.SelfPlayer, ctx),
            _ => true
        };
    }

    private static bool EvaluateMusicNoteHasValidSocket(RuleNode cond, RuleExecutionContext ctx)
    {
        int noteIdx = SocketPlacementHelper.TryParseMusicNote(cond.MusicNote, out int parsed) ? parsed : 0;
        bool valid = SocketPlacementHelper.CanPlaceMusicNote(TargetResolver.GetLocalPlayer(ctx), noteIdx);
        return ApplyNegation(valid, cond.IsNot);
    }

    private static bool EvaluateRunGameMode(RuleNode cond, RuleExecutionContext ctx)
    {
        string? gmId = ctx.Repo?.GameMode.Id;
        var list = cond.GameModeIds ?? (string.IsNullOrEmpty(cond.GameMode) ? null : new List<string> { cond.GameMode });
        return MatchListOperator(list, cond.Operator, id => IdMatches(gmId, id));
    }

    private static bool EvaluateHasVisitedEncounter(RuleNode cond, RuleExecutionContext ctx)
    {
        // D1-P1-06：优先读取 RuleExecutionContext.VisitedEncounterIds，再回退旧 ConditionalWeakTable
        IReadOnlyCollection<string>? visited = ctx.VisitedEncounterIds;
        if (visited == null && VisitedEncounterOverrides.TryGetValue(ctx, out var overrideSet))
            visited = overrideSet;
        var list = cond.EncounterIds ?? (string.IsNullOrEmpty(cond.EncounterId) ? null : new List<string> { cond.EncounterId });
        return MatchListOperator(list, cond.Operator, id =>
        {
            if (visited == null || visited.Count == 0) return false;
            if (visited is HashSet<string> hs && hs.Contains(id)) return true;
            foreach (var v in visited)
            {
                if (string.Equals(v, id, StringComparison.OrdinalIgnoreCase)) return true;
            }
            if (Guid.TryParse(id, out var g))
                return visited.Any(v => Guid.TryParse(v, out var vg) && vg == g);
            return false;
        });
    }

    private static bool EvaluateSandstormCondition(RuleNode cond, RuleExecutionContext ctx)
    {
        bool active;
        if (ctx.SandstormActiveOverride.HasValue)
        {
            active = ctx.SandstormActiveOverride.Value;
        }
        else if (SandstormOverrides.TryGetValue(ctx, out var box))
        {
            active = box.Value;
        }
        else
        {
            int startMs = (ctx.Repo?.GameMode.Sandstorm.CountdownStartTime ?? 20000)
                        + (ctx.Repo?.GameMode.Sandstorm.CountdownDuration ?? 10000);
            active = ctx.Scope == RuleScope.InCombat && ctx.TimeMs >= startMs;
        }
        return active == (cond.IsActive ?? false);
    }

    private static double EvaluateComparisonValue(RuleNode cond, RuleExecutionContext ctx, double fallback = 0)
    {
        var node = cond.GetComparisonValueNode(GameDatabaseLoader.JsonOptions);
        if (node != null) return EvaluateValue(node, ctx, fallback);
        return cond.GetFixedComparisonValue() ?? fallback;
    }

    private static bool MatchCardState(CardInstance card, string state) => state switch
    {
        "Alive" => !card.IsDestroyed && !card.IsDisabled,
        "Destroyed" => card.IsDestroyed,
        "Disabled" => !card.IsDestroyed && card.IsDisabled,
        "Transformed" => card.WasTransformed || !string.IsNullOrEmpty(card.TransformedFromInstanceId),
        "Casting" => card.IsCasting,
        _ => false
    };

    private static bool EvaluateCurrentEncounter(RuleNode cond, RuleExecutionContext ctx)
    {
        bool isNot = cond.IsNot == true;
        if (string.IsNullOrEmpty(ctx.CurrentEncounterId) || ctx.Repo == null) return isNot;
        var enc = ctx.Repo.GetCard(ctx.CurrentEncounterId);
        if (enc == null) return isNot;
        var inner = cond.GetSingleCondition(GameDatabaseLoader.JsonOptions);
        bool satisfied = inner == null
            || EvaluateCardCondition(inner, new CardInstance(enc), TargetResolver.GetLocalPlayer(ctx), ctx);
        return isNot ? !satisfied : satisfied;
    }

    public static bool EvaluateTemplateConstraint(RuleNode? constraint, CardTemplate template, string playerHero, RunMetadataOverrides? metadataOverrides = null)
    {
        if (constraint == null) return true;
        bool negate = constraint.IsNot == true;
        bool raw = constraint.Type switch
        {
            "ConstraintAnd" => constraint.GetConstraintList(GameDatabaseLoader.JsonOptions).All(c => EvaluateTemplateConstraint(c, template, playerHero, metadataOverrides)),
            "ConstraintOr" => constraint.GetConstraintList(GameDatabaseLoader.JsonOptions).Any(c => EvaluateTemplateConstraint(c, template, playerHero, metadataOverrides)),
            "ConstraintCardType" => constraint.Types == null || constraint.Types.Contains(template.Type, StringComparer.OrdinalIgnoreCase),
            "ConstraintTag" => constraint.Tags != null && constraint.Tags.Any(t => (metadataOverrides?.ResolveEffectiveTags(template) ?? template.Tags).Contains(t, StringComparer.OrdinalIgnoreCase)),
            "ConstraintHiddenTag" => constraint.HiddenTags != null && constraint.HiddenTags.Any(t => template.HiddenTags.Contains(t, StringComparer.OrdinalIgnoreCase)),
            "ConstraintSize" => constraint.Sizes != null && constraint.Sizes.Contains(metadataOverrides != null ? metadataOverrides.ResolveEffectiveSizeForShopConstraint(template).ToString() : template.Size, StringComparer.OrdinalIgnoreCase),
            "ConstraintTier" => constraint.Tiers != null && constraint.Tiers.Contains(template.StartingTier, StringComparer.OrdinalIgnoreCase),
            "ConstraintHero" => constraint.Heroes != null && constraint.Heroes.Any(h => template.Heroes.Contains(h, StringComparer.OrdinalIgnoreCase)),
            "ConstraintIsOnlyHero" => constraint.Heroes != null && template.Heroes.Count == 1 && constraint.Heroes.Contains(template.Heroes[0], StringComparer.OrdinalIgnoreCase),
            "ConstraintId" => constraint.Ids != null && constraint.Ids.Contains(template.Id, StringComparer.OrdinalIgnoreCase),
            "ConstraintEnchantmentEligible" => constraint.GetWeightedEnchantments().Any(e => template.Enchantments != null && template.Enchantments.ContainsKey(e.Enchantment)),
            _ => true
        };
        return negate ? !raw : raw;
    }

    private static bool MatchListOperator(List<string>? items, string? op, Func<string, bool> predicate)
    {
        if (items == null || items.Count == 0)
        {
            return op is "All" or "None";
        }
        if (op == "All")
        {
            for (int i = 0; i < items.Count; i++)
                if (!predicate(items[i])) return false;
            return true;
        }
        if (op == "None")
        {
            for (int i = 0; i < items.Count; i++)
                if (predicate(items[i])) return false;
            return true;
        }
        for (int i = 0; i < items.Count; i++)
            if (predicate(items[i])) return true;
        return false;
    }

    private static IReadOnlyList<CardInstance> BuildDefaultExtremePool(CardInstance card, PlayerState owner, RuleExecutionContext ctx)
    {
        var soldCard = AbilityExecutor.GetActiveSoldCard(ctx);
        var pool = new List<CardInstance>(owner.Hand.Cards.Count + owner.Stash.Cards.Count + owner.Skills.Count + owner.SocketEffects.Count);
        void AddList(List<CardInstance> cards)
        {
            for (int i = 0; i < cards.Count; i++)
            {
                var c = cards[i];
                if (!c.IsDestroyed && !ReferenceEquals(c, soldCard))
                    pool.Add(c);
            }
        }
        AddList(owner.Hand.Cards);
        AddList(owner.Stash.Cards);
        AddList(owner.Skills);
        AddList(owner.SocketEffects);
        if (!card.IsDestroyed && !pool.Contains(card))
            pool.Add(card);
        return pool;
    }

    private static bool IsExtremeAttr(CardInstance card, PlayerState owner, string attr, bool highest, RuleExecutionContext ctx)
    {
        IReadOnlyList<CardInstance> pool = ctx.ExtremeCandidatePool ?? BuildDefaultExtremePool(card, owner, ctx);
        if (pool.Count == 0) return false;

        if (highest)
        {
            // 严格对齐官方反编译 TCardConditionalAttributeHighest.cs:54-65（int num = 0; val > num）
            CardInstance? best = null;
            double bestVal = 0;
            for (int i = 0; i < pool.Count; i++)
            {
                var c = pool[i];
                double v = GetCardAttr(c, attr, ctx);
                if (v > bestVal)
                {
                    bestVal = v;
                    best = c;
                }
            }
            return ReferenceEquals(card, best);
        }
        else
        {
            CardInstance? best = null;
            double bestVal = 0;
            for (int i = 0; i < pool.Count; i++)
            {
                var c = pool[i];
                if (!c.HasAttribute(attr)) continue;
                double v = GetCardAttr(c, attr, ctx);
                if (best == null || v < bestVal)
                {
                    bestVal = v;
                    best = c;
                }
            }
            return best != null && ReferenceEquals(card, best);
        }
    }

    private static bool IsExtremeSize(CardInstance card, PlayerState owner, bool largest, RuleExecutionContext ctx)
    {
        IReadOnlyList<CardInstance> pool = ctx.ExtremeCandidatePool ?? BuildDefaultExtremePool(card, owner, ctx);
        if (pool.Count == 0) return false;
        int mySize = (int)card.EffectiveSize;
        if (largest)
        {
            int maxSize = (int)CardSize.Small;
            foreach (var c in pool)
            {
                int sz = (int)c.EffectiveSize;
                if (sz > maxSize) maxSize = sz;
            }
            return mySize == maxSize;
        }
        else
        {
            int minSize = (int)CardSize.Large;
            foreach (var c in pool)
            {
                int sz = (int)c.EffectiveSize;
                if (sz < minSize) minSize = sz;
            }
            return mySize == minSize;
        }
    }
}
