using System;
using System.Collections.Generic;
using BazaarCore.Data;
using BazaarCore.Models;
using BazaarCore.Runtime;

namespace BazaarCore.Engine;

/// <summary>
/// 同卡自修改 <c>Custom_*</c> 计数器能力的语义角色分类，用于统一协调局外（<see cref="OutOfCombatController"/>）
/// 与战斗（<see cref="Combat.CombatSimulator"/>）内同触发器多能力的执行先后。
/// </summary>
internal enum SelfCounterAbilityKind : byte
{
    /// <summary>普通能力、无条件 Reset-Before-Roll（如 Assembly Line / Lucky Clover / 商人随机骰点）或无同事件兄弟联动。</summary>
    None = 0,

    /// <summary>
    /// 阈值触发型自增计数（如 Bootstraps Ab[0]、Shield Bash / Flurry of Blows / Alacrity 等 28 个战斗技能 Ab[1]、Grabinator）：
    /// 本卡同事件兄弟检查同一 <c>Custom_*</c> 的下界阈值（<c>GreaterThanOrEqual</c> / <c>GreaterThan</c>）且无上界限次兄弟，
    /// 必须在同事件循环中先于兄弟前置条件评估就地立即递增（不进延迟队列，不进 250ms ICD）。
    /// </summary>
    ThresholdIncrement = 1,

    /// <summary>
    /// 上界限次型自增计数（如 Hard Shell / Memento Mori / Rigged / Healthy Jolt / Jack of All Trades / Fiery Rebirth 等 164+ 个限次能力）：
    /// 本卡同事件兄弟检查同一 <c>Custom_*</c> 的上界限次（<c>LessThan</c> 或固定 <c>Equal 0</c>，且非 <c>TRangeValue</c> 随机骰点），
    /// 必须在触发当刻评估自身前置条件后延迟至同轮事件末尾递增，确保前 N 次（含首次）主效果顺利通过门控。
    /// </summary>
    LimiterIncrement = 2,

    /// <summary>
    /// 条件触发后的计数重置（如 Bootstraps Ab[4]、28 个战斗技能 Ab[2]、Tour Schedule Ab[3]、Treasure Map Ab[3]）：
    /// 动作为 <c>Subtract</c> / <c>Set</c> / <c>Multiply 0</c>，且自身 <c>Prerequisites</c> 显式检查同一 <c>Custom_*</c>
    /// （严格排除 <c>Prerequisites == null</c> 的 Reset-Before-Roll 卡牌），同时同卡同事件存在读取该 <c>Custom_*</c> 的非重置兄弟；
    /// 必须延迟至同轮事件末尾并在执行前实时重估 <c>Prerequisites</c>，防止 <c>Priority=Immediate</c> 在主效果消费前抢先清零/扣减。
    /// </summary>
    ConditionalPostReset = 3,
}

/// <summary>
/// 面向 <see cref="OutOfCombatController"/> 与 <see cref="Combat.CombatSimulator"/> 的零分配统一
/// <c>Custom_*</c> 计数器能力分类器。
/// </summary>
internal static class SelfCounterAbilityClassifier
{
    [Flags]
    private enum CounterBoundFlags : byte
    {
        None = 0,
        Any = 1 << 0,
        UpperLimiter = 1 << 1,    // LessThan，或 Equal 且固定比较值 == 0
        LowerThreshold = 1 << 2,  // GreaterThanOrEqual 或 GreaterThan
        LessThanOrEqual = 1 << 3, // LessThanOrEqual（仅在无下界分桶且非 TRangeValue 时视为上界）
    }

    /// <summary>
    /// 识别能力 <paramref name="ab"/> 在事件 <paramref name="eventType"/> 下的自修改 <c>Custom_*</c> 计数器角色。
    /// 热路径上对非 <c>TActionCardModifyAttribute(TTargetCardSelf, Custom_*)</c> 能力 O(1) 零分配直接返回 <see cref="SelfCounterAbilityKind.None"/>。
    /// </summary>
    public static SelfCounterAbilityKind Classify(
        CardInstance card,
        AbilityDefinition ab,
        string eventType,
        bool isCombat)
    {
        if (!TryGetSelfCustomModifier(ab, out string customAttr, out string operation, out RuleNode act, out RuleNode? valueNode))
            return SelfCounterAbilityKind.None;

        bool isReset = IsResetOperation(operation, act, valueNode);
        bool isAdd = !isReset && string.Equals(operation, "Add", StringComparison.OrdinalIgnoreCase);
        if (!isReset && !isAdd)
            return SelfCounterAbilityKind.None;

        // 1) 重置操作（Subtract / Set / Multiply 0）：
        //    仅当自身 Prerequisites 显式检查同一 Custom_* 时才可能属于「条件触发后重置」。
        //    Prerequisites == null 或未检查该 Custom_* 的能力（Assembly Line Ab[7]、Lucky Clover Ab[0]、
        //    Salvage Yard Ab[0]、商人 Random Chance Ab[0]）属于 Reset-Before-Roll，绝不延迟！
        if (isReset)
        {
            CounterBoundFlags selfFlags = InspectPrereqBoundsOnAttr(ab.Prerequisites, customAttr);
            if ((selfFlags & CounterBoundFlags.Any) == 0)
                return SelfCounterAbilityKind.None;

            var abilities = card.ActiveAbilities;
            for (int i = 0; i < abilities.Count; i++)
            {
                var sib = abilities[i];
                if (ReferenceEquals(sib, ab)) continue;
                if (!IsSiblingCompatible(ab, sib, eventType, isCombat)) continue;
                if (IsSameAttrResetAbility(sib, customAttr)) continue;

                CounterBoundFlags sibFlags = InspectPrereqBoundsOnAttr(sib.Prerequisites, customAttr);
                if ((sibFlags & CounterBoundFlags.Any) != 0)
                    return SelfCounterAbilityKind.ConditionalPostReset;
            }
            return SelfCounterAbilityKind.None;
        }

        // 2) 自增操作（Add）：
        //    随机骰点（TRangeValue，如 Assembly Line Ab[8]、Lucky Clover Ab[1]、商人 Random Chance Ab[1]）
        //    绝不是限次器或延迟计数器，按正常优先级立即写入供后续分支消费。
        if (valueNode != null && string.Equals(valueNode.Type, "TRangeValue", StringComparison.Ordinal))
            return SelfCounterAbilityKind.None;

        CounterBoundFlags siblingFlags = CounterBoundFlags.None;
        var activeAbilities = card.ActiveAbilities;
        for (int i = 0; i < activeAbilities.Count; i++)
        {
            var sib = activeAbilities[i];
            if (ReferenceEquals(sib, ab)) continue;
            if (!IsSiblingCompatible(ab, sib, eventType, isCombat)) continue;

            siblingFlags |= InspectPrereqBoundsOnAttr(sib.Prerequisites, customAttr);
        }

        if (siblingFlags == CounterBoundFlags.None)
            return SelfCounterAbilityKind.None;

        // 上界限次判定：LessThan 或固定 Equal 0（不误伤 Equal 2.0/5.0/10.0/15.0），
        // 或纯 LessThanOrEqual（不存在 LowerThreshold 分桶，避免误伤范围分区卡）。
        bool hasUpperLimiter = (siblingFlags & CounterBoundFlags.UpperLimiter) != 0
            || ((siblingFlags & CounterBoundFlags.LessThanOrEqual) != 0
                && (siblingFlags & CounterBoundFlags.LowerThreshold) == 0);
        if (hasUpperLimiter)
            return SelfCounterAbilityKind.LimiterIncrement;

        if ((siblingFlags & CounterBoundFlags.LowerThreshold) != 0)
            return SelfCounterAbilityKind.ThresholdIncrement;

        return SelfCounterAbilityKind.None;
    }

    /// <summary>
    /// 提取自修改 <c>Custom_*</c> 计数器能力所操作的目标属性名（如 <c>Custom_1</c>）。
    /// 供局外多阈值连续结算（Carry-Over）识别并追踪计数器的单调收敛。
    /// </summary>
    public static bool TryGetSelfCustomModifierAttribute(AbilityDefinition ab, out string customAttr)
    {
        return TryGetSelfCustomModifier(ab, out customAttr, out _, out _, out _);
    }

    /// <summary>
    /// 判断 <paramref name="candidateAb"/> 是否为同一卡牌在同事件下、读取同一计数器 <paramref name="customAttr"/>
    /// 下界阈值（<c>GreaterThanOrEqual</c> / <c>GreaterThan</c>）的非重置、非累加器消费兄弟能力
    /// （如 Bootstraps 的 Ab[2]/Ab[3]，严格排除 Ab[0] 累加器、限次器与任意自修改该计数器的能力）。
    /// </summary>
    public static bool IsLowerThresholdConsumerSibling(
        CardInstance card,
        AbilityDefinition resetAb,
        AbilityDefinition candidateAb,
        string customAttr,
        string eventType,
        bool isCombat)
    {
        if (ReferenceEquals(candidateAb, resetAb)) return false;
        if (!IsSiblingCompatible(resetAb, candidateAb, eventType, isCombat)) return false;

        // 严禁重跑任何自修改该计数器的能力（如 Ab[0] 累加器或同属性重置能力）以及限次器/重置器
        if (TryGetSelfCustomModifier(candidateAb, out string candAttr, out _, out _, out _)
            && string.Equals(candAttr, customAttr, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (Classify(card, candidateAb, eventType, isCombat) != SelfCounterAbilityKind.None)
            return false;

        CounterBoundFlags candFlags = InspectPrereqBoundsOnAttr(candidateAb.Prerequisites, customAttr);
        return (candFlags & CounterBoundFlags.LowerThreshold) != 0;
    }

    private static bool TryGetSelfCustomModifier(
        AbilityDefinition ab,
        out string customAttr,
        out string operation,
        out RuleNode act,
        out RuleNode? valueNode)
    {
        customAttr = string.Empty;
        operation = string.Empty;
        valueNode = null;

        var action = ab.Action;
        if (action == null || !string.Equals(action.Type, "TActionCardModifyAttribute", StringComparison.Ordinal))
        {
            act = null!;
            return false;
        }
        if (!string.Equals(action.Target?.Type, "TTargetCardSelf", StringComparison.Ordinal))
        {
            act = null!;
            return false;
        }

        string? attr = !string.IsNullOrEmpty(action.AttributeType) ? action.AttributeType : action.Attribute;
        if (string.IsNullOrEmpty(attr) || !attr.StartsWith("Custom_", StringComparison.OrdinalIgnoreCase))
        {
            act = null!;
            return false;
        }

        act = action;
        customAttr = attr;
        operation = string.IsNullOrEmpty(action.Operation) ? "Add" : action.Operation;
        valueNode = action.GetValueNode(GameDatabaseLoader.JsonOptions);
        return true;
    }

    private static bool IsResetOperation(string operation, RuleNode act, RuleNode? valueNode)
    {
        if (string.Equals(operation, "Subtract", StringComparison.OrdinalIgnoreCase)
            || string.Equals(operation, "Set", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (string.Equals(operation, "Multiply", StringComparison.OrdinalIgnoreCase))
        {
            if (act.GetFixedNumericValue() is double directNum && Math.Abs(directNum) < 1e-9)
                return true;
            if (IsFixedZeroValue(valueNode))
                return true;
        }
        return false;
    }

    private static bool IsSameAttrResetAbility(AbilityDefinition sib, string customAttr)
    {
        return TryGetSelfCustomModifier(sib, out string sibAttr, out string sibOp, out RuleNode sibAct, out RuleNode? sibVal)
            && string.Equals(sibAttr, customAttr, StringComparison.OrdinalIgnoreCase)
            && IsResetOperation(sibOp, sibAct, sibVal);
    }

    private static bool IsSiblingCompatible(
        AbilityDefinition ab,
        AbilityDefinition sib,
        string eventType,
        bool isCombat)
    {
        if (sib.Trigger == null) return false;
        if (isCombat)
        {
            if (string.Equals(sib.WorksIn, "OutOfCombatOnly", StringComparison.OrdinalIgnoreCase))
                return false;
        }
        else
        {
            if (string.Equals(sib.WorksIn, "CombatOnly", StringComparison.OrdinalIgnoreCase))
                return false;
        }

        if (!TriggerMatchesEventType(sib.Trigger, eventType))
            return false;

        // 若两者均为具体属性变化触发器且各自声明了 AttributeType / ChangeType，则要求监听同一属性与变化方向
        var trgA = ab.Trigger;
        var trgB = sib.Trigger;
        if (trgA != null
            && string.Equals(trgA.Type, eventType, StringComparison.Ordinal)
            && string.Equals(trgB.Type, eventType, StringComparison.Ordinal))
        {
            string? attrA = !string.IsNullOrEmpty(trgA.AttributeType) ? trgA.AttributeType : trgA.Attribute;
            string? attrB = !string.IsNullOrEmpty(trgB.AttributeType) ? trgB.AttributeType : trgB.Attribute;
            if (!string.IsNullOrEmpty(attrA) && !string.IsNullOrEmpty(attrB)
                && !string.Equals(attrA, attrB, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            if (!string.IsNullOrEmpty(trgA.ChangeType) && !string.IsNullOrEmpty(trgB.ChangeType)
                && !string.Equals(trgA.ChangeType, trgB.ChangeType, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TriggerMatchesEventType(RuleNode? trigger, string eventType, int depth = 0)
    {
        if (trigger == null || depth > 4) return false;
        if (string.Equals(trigger.Type, "TTriggerOr", StringComparison.Ordinal))
        {
            var subs = trigger.Triggers;
            if (subs == null) return false;
            for (int i = 0; i < subs.Count; i++)
            {
                if (TriggerMatchesEventType(subs[i], eventType, depth + 1))
                    return true;
            }
            return false;
        }
        return string.Equals(trigger.Type, eventType, StringComparison.Ordinal);
    }

    private static CounterBoundFlags InspectPrereqBoundsOnAttr(List<RuleNode>? prerequisites, string attr)
    {
        if (prerequisites == null || prerequisites.Count == 0)
            return CounterBoundFlags.None;

        CounterBoundFlags flags = CounterBoundFlags.None;
        for (int i = 0; i < prerequisites.Count; i++)
            flags |= InspectNodeBoundsOnAttr(prerequisites[i], attr, depth: 0);
        return flags;
    }

    private static CounterBoundFlags InspectNodeBoundsOnAttr(RuleNode? node, string attr, int depth)
    {
        if (node == null || depth > 8) return CounterBoundFlags.None;

        // 仅追踪针对自身的 TPrerequisiteCardCount（避免将敌方/他卡的 Custom_* 条件误算到自身）
        if (string.Equals(node.Type, "TPrerequisiteCardCount", StringComparison.Ordinal))
        {
            if (node.Subject == null || !string.Equals(node.Subject.Type, "TTargetCardSelf", StringComparison.Ordinal))
                return CounterBoundFlags.None;
            return InspectNodeBoundsOnAttr(node.Subject, attr, depth + 1);
        }

        string? nodeAttr = !string.IsNullOrEmpty(node.Attribute) ? node.Attribute : node.AttributeType;
        if (string.Equals(node.Type, "TCardConditionalAttribute", StringComparison.Ordinal)
            && string.Equals(nodeAttr, attr, StringComparison.OrdinalIgnoreCase))
        {
            CounterBoundFlags f = CounterBoundFlags.Any;
            string? cmp = !string.IsNullOrEmpty(node.ComparisonOperator) ? node.ComparisonOperator : node.Comparison;
            if (string.Equals(cmp, "LessThan", StringComparison.OrdinalIgnoreCase))
            {
                f |= CounterBoundFlags.UpperLimiter;
            }
            else if (string.Equals(cmp, "LessThanOrEqual", StringComparison.OrdinalIgnoreCase))
            {
                f |= CounterBoundFlags.LessThanOrEqual;
            }
            else if (string.Equals(cmp, "Equal", StringComparison.OrdinalIgnoreCase))
            {
                // 收紧规则：仅当 Equal 的比较值为固定 0（TFixedValue == 0 或数值 0）时才视为上界限次，
                // 避免把 Bubble Gum / Dandelion Carriage (Equal 2.0) 或 Business Card (Equal 5/10/15) 误判为限次器。
                if (IsFixedZeroComparisonValue(node))
                    f |= CounterBoundFlags.UpperLimiter;
            }
            else if (string.Equals(cmp, "GreaterThanOrEqual", StringComparison.OrdinalIgnoreCase)
                     || string.Equals(cmp, "GreaterThan", StringComparison.OrdinalIgnoreCase))
            {
                f |= CounterBoundFlags.LowerThreshold;
            }
            return f;
        }

        CounterBoundFlags nested = CounterBoundFlags.None;
        if (node.Subject != null)
            nested |= InspectNodeBoundsOnAttr(node.Subject, attr, depth + 1);

        var single = node.GetSingleCondition(GameDatabaseLoader.JsonOptions);
        if (single != null)
            nested |= InspectNodeBoundsOnAttr(single, attr, depth + 1);

        var list = node.GetConditionList(GameDatabaseLoader.JsonOptions);
        for (int i = 0; i < list.Count; i++)
            nested |= InspectNodeBoundsOnAttr(list[i], attr, depth + 1);

        return nested;
    }

    private static bool IsFixedZeroComparisonValue(RuleNode condNode)
    {
        if (condNode.GetFixedComparisonValue() is double directNum)
            return Math.Abs(directNum) < 1e-9;
        return IsFixedZeroValue(condNode.GetComparisonValueNode(GameDatabaseLoader.JsonOptions));
    }

    private static bool IsFixedZeroValue(RuleNode? node)
    {
        return node != null
            && string.Equals(node.Type, "TFixedValue", StringComparison.Ordinal)
            && Math.Abs(node.GetFixedNumericValue() ?? 0.0) < 1e-9;
    }
}
