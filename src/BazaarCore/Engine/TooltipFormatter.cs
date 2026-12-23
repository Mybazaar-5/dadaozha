using System.Text.RegularExpressions;
using BazaarCore.Data;
using BazaarCore.Models;
using BazaarCore.Runtime;

namespace BazaarCore.Engine;

/// <summary>
/// 羊皮纸 Tooltip 动态数值文本渲染器：优先使用官方中文词库将 {ability.x} / {aura.x} / {item.x} 解析为实时数值并附带附魔说明。
/// </summary>
public static partial class TooltipFormatter
{
    [GeneratedRegex(@"\{([^}]+)\}")]
    private static partial Regex PlaceholderRegex();

    /// <summary>
    /// 渲染卡牌实例的 Tooltip 文本列表；若提供 <paramref name="localization"/> 或 <c>ctx?.Repo?.Localization</c> 则优先输出官方中文译文。
    /// </summary>
    public static List<string> FormatTooltips(CardInstance card, RuleExecutionContext? ctx = null, ILocalizationStore? localization = null)
        => FormatTooltips(card, ctx, localization, hasQuestMasterOverride: null);

    /// <summary>
    /// 渲染卡牌实例的 Tooltip 文本列表；支持显式传入 <paramref name="hasQuestMasterOverride"/> 透传「速成宗师」任务减半目标。
    /// </summary>
    public static List<string> FormatTooltips(
        CardInstance card,
        RuleExecutionContext? ctx,
        ILocalizationStore? localization,
        bool? hasQuestMasterOverride)
    {
        var lines = new List<string>();
        var loc = localization ?? ctx?.Repo?.Localization;
        var tooltips = card.Template.Localization?.Tooltips;

        if (tooltips != null && tooltips.Count > 0)
        {
            var indices = card.Template.Tiers != null && card.Template.Tiers.TryGetValue(card.Tier.ToString(), out var td) && td.TooltipIds.Count > 0
                ? td.TooltipIds
                : Enumerable.Range(0, tooltips.Count).ToList();

            foreach (int idx in indices.Distinct())
            {
                if (idx < 0 || idx >= tooltips.Count) continue;
                var entry = tooltips[idx];
                var raw = loc?.GetLocalizedText(entry.Content) ?? entry.Content?.Text;
                if (string.IsNullOrWhiteSpace(raw)) continue;

                bool isZh = ContainsCjk(raw);
                var rendered = RenderTemplate(raw, card, ctx, isZh);
                var prefix = entry.TooltipType switch
                {
                    "Active" => "[主动] ",
                    "Passive" => "[被动] ",
                    _ => ""
                };
                lines.Add(prefix + rendered);
            }
        }
        else
        {
            var desc = loc?.GetLocalizedText(card.Template.Localization?.Description) ?? card.Template.Localization?.Description?.Text;
            if (!string.IsNullOrWhiteSpace(desc))
            {
                bool isZh = ContainsCjk(desc);
                lines.Add(RenderTemplate(desc, card, ctx, isZh));
            }
        }

        // 附加当前全部生效附魔（主槽 + 副槽 ExtraEnchantments）效果说明（按各附魔独立作用域解析同名 e1/e2）
        if (card.Template.Enchantments != null)
        {
            var allEnchs = card.GetAllEnchantments();
            for (int ei = 0; ei < allEnchs.Count; ei++)
            {
                var enchName = allEnchs[ei];
                var enchLines = FormatEnchantmentTooltipsForInstance(card, enchName, loc, ctx);
                for (int li = 0; li < enchLines.Count; li++)
                    lines.Add($"[{EnchantmentNames.GetChineseName(enchName)}] {enchLines[li]}");
            }
        }

        // 附加 Quest 进度（P2-02：优先渲染任务条目本地化目标与 Reward.Localization，缺省再回退 AttributeType；支持速成宗师减半目标）
        if (card.Template.Quests != null)
        {
            bool hasQuestMaster = (hasQuestMasterOverride ?? HextechQuestHelper.HasQuestMaster(ctx?.SelfPlayer))
                && HextechQuestHelper.AppliesToCard(card);
            foreach (var q in card.Template.Quests)
            {
                foreach (var entry in q.Entries)
                {
                    double prog = card.GetQuestProgress(entry.AttributeType);
                    bool done = card.IsQuestCompleted(entry.AttributeType);
                    double effectiveTarget = HextechQuestHelper.GetEffectiveQuestTarget(entry.Target, hasQuestMaster);
                    double displayProg = done && hasQuestMaster ? Math.Min(prog, effectiveTarget) : prog;

                    string goalText = FormatQuestGoalTextInternal(card, entry, loc, ctx);
                    string rewardText = FormatQuestRewardTextInternal(card, entry, loc, ctx);

                    if (!string.IsNullOrWhiteSpace(goalText))
                    {
                        string progressTag = done
                            ? $"[任务已完成] {goalText} ({displayProg:0}/{effectiveTarget:0})"
                            : $"[任务进度] {goalText} ({displayProg:0}/{effectiveTarget:0})";
                        lines.Add(!string.IsNullOrWhiteSpace(rewardText)
                            ? $"{progressTag} → {rewardText}"
                            : progressTag);
                    }
                    else
                    {
                        string fallback = done
                            ? $"[任务已完成] {entry.AttributeType} ({displayProg:0}/{effectiveTarget:0})"
                            : $"[任务进度] {entry.AttributeType}: {displayProg:0}/{effectiveTarget:0}";
                        lines.Add(!string.IsNullOrWhiteSpace(rewardText)
                            ? $"{fallback} → {rewardText}"
                            : fallback);
                    }
                }
            }
        }

        return lines;
    }

    /// <summary>
    /// 渲染单条任务的目标文本（优先官方中文词库并动态解析占位符；缺省返回空字符串）。
    /// </summary>
    public static string FormatQuestGoalText(CardInstance card, QuestEntry entry, ILocalizationStore? loc = null)
        => FormatQuestGoalTextInternal(card, entry, loc, null);

    /// <summary>
    /// 渲染单条任务的奖励文本；若任务尚未完成，内部构建无副作用隔离预览副本计算奖励数值，绝不修改原 <paramref name="card"/>。
    /// </summary>
    public static string FormatQuestRewardText(CardInstance card, QuestEntry entry, ILocalizationStore? loc = null)
        => FormatQuestRewardTextInternal(card, entry, loc, null);

    /// <summary>
    /// 渲染指定卡牌模板在给定品阶下某附魔的效果摘要文本（不含 "[附魔名]" 前缀）；附魔不存在或无文案时返回空字符串。
    /// </summary>
    public static string FormatEnchantmentSummary(CardTemplate tpl, string enchantment, CardTier tier, ILocalizationStore? loc = null)
    {
        if (tpl == null || string.IsNullOrWhiteSpace(enchantment) || tpl.Enchantments == null)
            return string.Empty;

        string? canonKey = null;
        EnchantmentData? ench = null;
        if (tpl.Enchantments.TryGetValue(enchantment, out var direct))
        {
            canonKey = enchantment;
            ench = direct;
        }
        else
        {
            foreach (var kv in tpl.Enchantments)
            {
                if (string.Equals(kv.Key, enchantment, StringComparison.OrdinalIgnoreCase))
                {
                    canonKey = kv.Key;
                    ench = kv.Value;
                    break;
                }
            }
        }

        if (ench?.Localization == null || string.IsNullOrEmpty(canonKey))
            return string.Empty;

        var preview = new CardInstance(tpl, tier, canonKey);
        var renderedLines = FormatEnchantmentTooltipsForInstance(preview, canonKey, loc, null);
        if (renderedLines.Count > 0)
            return string.Join(" ", renderedLines);
        return RenderLocalizedBlockFirstLine(ench.Localization, loc, preview, null) ?? string.Empty;
    }

    /// <summary>
    /// 在实时卡牌实例 <paramref name="card"/> 上渲染指定单个附魔 <paramref name="enchantmentName"/> 的全部本地化 Tooltip 行
    /// （优先走中文词库，并严格限定在 <paramref name="enchantmentName"/> 作用域内解析 {ability.e1} / {aura.e2}，彻底根治多附魔同名 e1/e2 数值串台）。
    /// </summary>
    public static List<string> FormatEnchantmentTooltipsForInstance(
        CardInstance card,
        string enchantmentName,
        ILocalizationStore? loc = null,
        RuleExecutionContext? ctx = null)
    {
        var lines = new List<string>();
        if (card?.Template?.Enchantments == null || string.IsNullOrWhiteSpace(enchantmentName))
            return lines;

        string? canonKey = null;
        EnchantmentData? ench = null;
        if (card.Template.Enchantments.TryGetValue(enchantmentName, out var direct))
        {
            canonKey = enchantmentName;
            ench = direct;
        }
        else
        {
            foreach (var kv in card.Template.Enchantments)
            {
                if (string.Equals(kv.Key, enchantmentName, StringComparison.OrdinalIgnoreCase))
                {
                    canonKey = kv.Key;
                    ench = kv.Value;
                    break;
                }
            }
        }

        if (ench?.Localization?.Tooltips == null || string.IsNullOrEmpty(canonKey))
            return lines;

        var effectiveLoc = loc ?? ctx?.Repo?.Localization;
        foreach (var et in ench.Localization.Tooltips)
        {
            var raw = effectiveLoc?.GetLocalizedText(et.Content) ?? et.Content?.Text;
            if (string.IsNullOrWhiteSpace(raw)) continue;
            bool isZh = ContainsCjk(raw);
            string rendered = RenderTemplate(raw, card, ctx, isZh, canonKey);
            if (!string.IsNullOrWhiteSpace(rendered))
                lines.Add(rendered.Trim());
        }
        return lines;
    }

    /// <summary>
    /// 查找指定卡牌模板中不可重复任务的目标进度值（严格跳过 <see cref="QuestDefinition.EffectiveRepeatable"/> 为 true 的任务组）。
    /// 命中时返回 <c>Math.Max(1, entry.Target)</c>；未命中或属于可重复任务组时返回 false。
    /// </summary>
    public static bool TryFindNonRepeatableQuestTarget(CardTemplate? tpl, string? questAttr, out double target)
        => TryFindNonRepeatableQuestTarget(tpl, questAttr, hasQuestMaster: false, out target);

    /// <summary>
    /// 查找指定卡牌模板中不可重复任务的有效目标进度值（支持「速成宗师」减半需求）。
    /// </summary>
    public static bool TryFindNonRepeatableQuestTarget(CardTemplate? tpl, string? questAttr, bool hasQuestMaster, out double target)
    {
        target = 0;
        if (tpl?.Quests == null || string.IsNullOrWhiteSpace(questAttr))
            return false;

        bool applies = hasQuestMaster
            && (string.IsNullOrEmpty(tpl.Type) || string.Equals(tpl.Type, "Item", StringComparison.OrdinalIgnoreCase));
        for (int qi = 0; qi < tpl.Quests.Count; qi++)
        {
            var group = tpl.Quests[qi];
            if (group.EffectiveRepeatable || group.Entries == null)
                continue;

            for (int ei = 0; ei < group.Entries.Count; ei++)
            {
                var entry = group.Entries[ei];
                if (string.Equals(entry.AttributeType, questAttr, StringComparison.OrdinalIgnoreCase))
                {
                    target = HextechQuestHelper.GetEffectiveQuestTarget(entry.Target, applies);
                    return true;
                }
            }
        }

        return false;
    }

    private static string FormatQuestGoalTextInternal(
        CardInstance card,
        QuestEntry entry,
        ILocalizationStore? loc,
        RuleExecutionContext? ctx)
    {
        if (card == null || entry == null) return string.Empty;
        var effectiveLoc = loc ?? ctx?.Repo?.Localization;
        return RenderLocalizedBlockFirstLine(entry.Localization, effectiveLoc, card, ctx) ?? string.Empty;
    }

    private static string FormatQuestRewardTextInternal(
        CardInstance card,
        QuestEntry entry,
        ILocalizationStore? loc,
        RuleExecutionContext? ctx)
    {
        if (card == null || entry?.Reward?.Localization == null) return string.Empty;
        var effectiveLoc = loc ?? ctx?.Repo?.Localization;
        bool done = card.IsQuestCompleted(entry.AttributeType);
        CardInstance evalCard = !done ? BuildQuestRewardPreviewCard(card, entry) : card;
        return RenderLocalizedBlockFirstLine(entry.Reward.Localization, effectiveLoc, evalCard, ctx) ?? string.Empty;
    }

    /// <summary>
    /// 为未完成任务的奖励文本构造轻量级无副作用隔离预览副本：
    /// 保留原卡品阶、附魔、既有已完成任务与持久层修正，仅临时加入当前任务以计算准确奖励数值，绝不修改原 <paramref name="card"/>。
    /// </summary>
    private static CardInstance BuildQuestRewardPreviewCard(CardInstance card, QuestEntry entry)
    {
        var preview = new CardInstance(card.Template, card.Tier, card.Enchantment, card.InstanceId)
        {
            AttachedStandardPrices = card.AttachedStandardPrices
        };
        if (card.ExtraEnchantments.Count > 0)
            preview.SyncPermanentExtraEnchantments(card.ExtraEnchantments);

        foreach (string q in card.CompletedQuests)
            preview.CompletedQuests.Add(q);
        foreach (string q in card.CombatCompletedQuests)
            preview.CombatCompletedQuests.Add(q);
        if (!string.IsNullOrWhiteSpace(entry.AttributeType))
            preview.CompletedQuests.Add(entry.AttributeType);

        preview.RebuildTierAndEnchantmentData();

        CopyDict(card.PermanentAdd, preview.PermanentAdd);
        CopyDict(card.PermanentMult, preview.PermanentMult);
        CopyDict(card.PermanentAdditiveMult, preview.PermanentAdditiveMult);
        CopyDict(card.DayAdd, preview.DayAdd);
        CopyDict(card.DayMult, preview.DayMult);
        CopyDict(card.DayAdditiveMult, preview.DayAdditiveMult);
        CopyDict(card.HourAdd, preview.HourAdd);
        CopyDict(card.HourMult, preview.HourMult);
        CopyDict(card.HourAdditiveMult, preview.HourAdditiveMult);
        CopyDict(card.CombatAdd, preview.CombatAdd);
        CopyDict(card.CombatMult, preview.CombatMult);
        CopyDict(card.CombatAdditiveMult, preview.CombatAdditiveMult);
        CopyDict(card.AuraAdd, preview.AuraAdd);
        CopyDict(card.AuraMult, preview.AuraMult);
        CopyDict(card.AuraAdditiveMult, preview.AuraAdditiveMult);
        CopyDict(card.QuestProgress, preview.QuestProgress);
        CopyDict(card.CombatQuestProgress, preview.CombatQuestProgress);
        foreach (string tag in card.ExtraTags) preview.ExtraTags.Add(tag);
        foreach (string tag in card.DayTags) preview.DayTags.Add(tag);
        foreach (string tag in card.HourTags) preview.HourTags.Add(tag);
        foreach (string tag in card.CombatTags) preview.CombatTags.Add(tag);
        foreach (string tag in card.AuraTags) preview.AuraTags.Add(tag);
        preview.MarkAttributeDirty();
        return preview;
    }

    private static void CopyDict(Dictionary<string, double> src, Dictionary<string, double> dst)
    {
        if (src.Count == 0) return;
        foreach (var (k, v) in src)
            dst[k] = v;
    }

    private static string? RenderLocalizedBlockFirstLine(
        LocalizationBlock? block,
        ILocalizationStore? loc,
        CardInstance card,
        RuleExecutionContext? ctx)
    {
        if (block == null) return null;
        if (block.Tooltips is { Count: > 0 })
        {
            var renderedParts = new List<string>(block.Tooltips.Count);
            for (int i = 0; i < block.Tooltips.Count; i++)
            {
                var raw = loc?.GetLocalizedText(block.Tooltips[i].Content) ?? block.Tooltips[i].Content?.Text;
                if (string.IsNullOrWhiteSpace(raw)) continue;
                renderedParts.Add(RenderTemplate(raw, card, ctx, ContainsCjk(raw)));
            }
            if (renderedParts.Count > 0)
                return string.Join(" ", renderedParts);
        }

        var desc = loc?.GetLocalizedText(block.Description) ?? block.Description?.Text;
        if (!string.IsNullOrWhiteSpace(desc))
            return RenderTemplate(desc, card, ctx, ContainsCjk(desc));

        var title = loc?.GetLocalizedText(block.Title) ?? block.Title?.Text;
        if (!string.IsNullOrWhiteSpace(title))
            return RenderTemplate(title, card, ctx, ContainsCjk(title));

        return null;
    }

    private static string RenderTemplate(string raw, CardInstance card, RuleExecutionContext? ctx, bool isZh, string? scopedEnchantmentName = null)
    {
        return PlaceholderRegex().Replace(raw, m =>
        {
            var tail = raw.AsSpan(m.Index + m.Length).TrimStart();
            bool hasUnitSuffix = tail.StartsWith("秒") || tail.StartsWith("second", StringComparison.OrdinalIgnoreCase);
            return ResolvePlaceholder(m.Groups[1].Value, card, ctx, hasUnitSuffix, isZh, scopedEnchantmentName);
        });
    }

    private static string ResolvePlaceholder(string token, CardInstance card, RuleExecutionContext? ctx, bool hasUnitSuffix, bool isZh, string? scopedEnchantmentName = null)
    {
        var parts = token.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2)
        {
            string kind = parts[0];
            string id = parts[1];
            string? subKind = parts.Length >= 3 ? parts[2] : null;

            if (kind.Equals("ability", StringComparison.OrdinalIgnoreCase))
            {
                var (abilityDef, action) = ResolveAbilityAction(card, id, scopedEnchantmentName);
                if (action != null)
                    return FormatActionToken(action, subKind, card, ctx, hasUnitSuffix, isZh, abilityDef, scopedEnchantmentName);
            }
            else if (kind.Equals("aura", StringComparison.OrdinalIgnoreCase))
            {
                var action = ResolveAuraAction(card, id, scopedEnchantmentName);
                if (action != null)
                    return FormatActionToken(action, subKind, card, ctx, hasUnitSuffix, isZh, null, scopedEnchantmentName);
            }
            else if (kind.Equals("item", StringComparison.OrdinalIgnoreCase))
            {
                var v = card.GetAttribute(id);
                if (IsDurationMsAttribute(id))
                    return hasUnitSuffix ? $"{v / 1000.0:0.##}" : $"{v / 1000.0:0.##}s";
                return $"{Math.Round(v):0.##}";
            }
            else if (kind.Equals("attr", StringComparison.OrdinalIgnoreCase))
            {
                // V13.1：兼容自定义 Mod 卡与客户端 LocalizationOverlayModule 的 {attr.AttributeName} 四阶属性模板占位符
                bool hasDeclared = card.BaseAttributes.ContainsKey(id)
                    || card.CombatAdd.ContainsKey(id)
                    || card.AuraAdd.ContainsKey(id)
                    || card.PermanentAdd.ContainsKey(id)
                    || card.DayAdd.ContainsKey(id)
                    || card.HourAdd.ContainsKey(id);
                double v = card.GetAttribute(id);
                if (!hasDeclared && Math.Abs(v) <= 1e-6)
                    return "?";

                if (IsDurationMsAttribute(id) && Math.Abs(v) >= 100)
                {
                    double sec = v / 1000.0;
                    if (hasUnitSuffix) return $"{sec:0.##}";
                    return isZh ? $"{sec:0.##}秒" : $"{sec:0.##}s";
                }
                return $"{Math.Round(v, 1):0.#}";
            }
        }

        // 兜底尝试按属性直接读取
        double direct = card.GetAttribute(token);
        if (Math.Abs(direct) > 1e-6) return $"{Math.Round(direct):0.##}";
        return "?";
    }

    /// <summary>对齐官方 TooltipExtensions.RequiresConversionToSeconds 精确毫秒时长白名单，显式排除 PercentCooldownReduction / CooldownDisabled。</summary>
    private static bool IsDurationMsAttribute(string? attrName)
    {
        if (string.IsNullOrEmpty(attrName)) return false;
        return attrName.Equals("Cooldown", StringComparison.OrdinalIgnoreCase)
            || attrName.Equals("CooldownMax", StringComparison.OrdinalIgnoreCase)
            || attrName.Equals("FlatCooldownReduction", StringComparison.OrdinalIgnoreCase)
            || attrName.Equals("TempoGainCooldownMax", StringComparison.OrdinalIgnoreCase)
            || attrName.Equals("FlatTempoGainCooldownReduction", StringComparison.OrdinalIgnoreCase)
            || attrName.Equals("Haste", StringComparison.OrdinalIgnoreCase)
            || attrName.Equals("Slow", StringComparison.OrdinalIgnoreCase)
            || attrName.Equals("Freeze", StringComparison.OrdinalIgnoreCase)
            || attrName.Equals("HasteAmount", StringComparison.OrdinalIgnoreCase)
            || attrName.Equals("SlowAmount", StringComparison.OrdinalIgnoreCase)
            || attrName.Equals("FreezeAmount", StringComparison.OrdinalIgnoreCase)
            || attrName.Equals("ChargeAmount", StringComparison.OrdinalIgnoreCase)
            || attrName.EndsWith("Duration", StringComparison.OrdinalIgnoreCase);
    }

    private static (AbilityDefinition? Ability, RuleNode? Action) ResolveAbilityAction(CardInstance card, string id, string? scopedEnchantmentName = null)
    {
        // 多附魔作用域优先：渲染指定附魔 Tooltip 时，先从该附魔自身 Abilities 查找同名 e1/e2，彻底消除多附魔同名冲突
        if (!string.IsNullOrEmpty(scopedEnchantmentName)
            && card.Template.Enchantments != null
            && card.Template.Enchantments.TryGetValue(scopedEnchantmentName, out var scopedEnch))
        {
            if (scopedEnch.Abilities.TryGetValue(id, out var scopedAb) && scopedAb.Action != null)
                return (scopedAb, scopedAb.Action);
            foreach (var scopedAbVal in scopedEnch.Abilities.Values)
            {
                if (string.Equals(scopedAbVal.Id, id, StringComparison.Ordinal) && scopedAbVal.Action != null)
                    return (scopedAbVal, scopedAbVal.Action);
            }
        }
        // D1-P2-02：优先扫描已激活能力（含已完成 Quest 奖励能力与附魔能力），再回退模板/附魔定义
        for (int i = 0; i < card.ActiveAbilities.Count; i++)
        {
            var actAb = card.ActiveAbilities[i];
            if (string.Equals(actAb.Id, id, StringComparison.Ordinal) && actAb.Action != null)
                return (actAb, actAb.Action);
        }
        if (card.Template.Abilities.TryGetValue(id, out var ab) && ab.Action != null)
            return (ab, ab.Action);
        if (!string.IsNullOrEmpty(card.Enchantment) &&
            card.Template.Enchantments != null &&
            card.Template.Enchantments.TryGetValue(card.Enchantment, out var ench) &&
            ench.Abilities.TryGetValue(id, out var eab) && eab.Action != null)
            return (eab, eab.Action);
        // V15.6 B1：第 4 级回退扫描任务奖励能力与一次性完成效果（对齐客户端 TooltipComponentAbility）
        if (card.Template.Quests != null)
        {
            for (int qi = 0; qi < card.Template.Quests.Count; qi++)
            {
                var entries = card.Template.Quests[qi].Entries;
                if (entries == null) continue;
                for (int ei = 0; ei < entries.Count; ei++)
                {
                    var entry = entries[ei];
                    var rewardAbilities = entry.Reward?.Abilities;
                    if (rewardAbilities != null)
                    {
                        if (rewardAbilities.TryGetValue(id, out var qab) && qab.Action != null)
                            return (qab, qab.Action);
                        foreach (var qabVal in rewardAbilities.Values)
                        {
                            if (string.Equals(qabVal.Id, id, StringComparison.Ordinal) && qabVal.Action != null)
                                return (qabVal, qabVal.Action);
                        }
                    }

                    var completionEffects = entry.CompletionEffects;
                    if (completionEffects != null)
                    {
                        if (completionEffects.TryGetValue(id, out var cab) && cab.Action != null)
                            return (cab, cab.Action);
                        foreach (var cabVal in completionEffects.Values)
                        {
                            if (string.Equals(cabVal.Id, id, StringComparison.Ordinal) && cabVal.Action != null)
                                return (cabVal, cabVal.Action);
                        }
                    }
                }
            }
        }
        return (null, null);
    }

    private static RuleNode? ResolveAuraAction(CardInstance card, string id, string? scopedEnchantmentName = null)
    {
        if (!string.IsNullOrEmpty(scopedEnchantmentName)
            && card.Template.Enchantments != null
            && card.Template.Enchantments.TryGetValue(scopedEnchantmentName, out var scopedEnch))
        {
            if (scopedEnch.Auras.TryGetValue(id, out var scopedAu) && scopedAu.Action != null)
                return scopedAu.Action;
            foreach (var scopedAuVal in scopedEnch.Auras.Values)
            {
                if (string.Equals(scopedAuVal.Id, id, StringComparison.Ordinal) && scopedAuVal.Action != null)
                    return scopedAuVal.Action;
            }
        }
        // D1-P2-02：优先扫描已激活光环（含已完成 Quest 奖励光环与附魔光环）
        for (int i = 0; i < card.ActiveAuras.Count; i++)
        {
            var actAu = card.ActiveAuras[i];
            if (string.Equals(actAu.Id, id, StringComparison.Ordinal) && actAu.Action != null)
                return actAu.Action;
        }
        if (card.Template.Auras.TryGetValue(id, out var au) && au.Action != null)
            return au.Action;
        if (!string.IsNullOrEmpty(card.Enchantment) &&
            card.Template.Enchantments != null &&
            card.Template.Enchantments.TryGetValue(card.Enchantment, out var ench) &&
            ench.Auras.TryGetValue(id, out var eau) && eau.Action != null)
            return eau.Action;
        // V15.6 B1：第 4 级回退扫描任务奖励光环（对齐客户端 TooltipComponentAura）
        if (card.Template.Quests != null)
        {
            for (int qi = 0; qi < card.Template.Quests.Count; qi++)
            {
                var entries = card.Template.Quests[qi].Entries;
                if (entries == null) continue;
                for (int ei = 0; ei < entries.Count; ei++)
                {
                    var rewardAuras = entries[ei].Reward?.Auras;
                    if (rewardAuras != null)
                    {
                        if (rewardAuras.TryGetValue(id, out var qau) && qau.Action != null)
                            return qau.Action;
                        foreach (var qauVal in rewardAuras.Values)
                        {
                            if (string.Equals(qauVal.Id, id, StringComparison.Ordinal) && qauVal.Action != null)
                                return qauVal.Action;
                        }
                    }
                }
            }
        }
        return null;
    }

    private static string FormatActionToken(
        RuleNode action,
        string? subKind,
        CardInstance card,
        RuleExecutionContext? ctx,
        bool hasUnitSuffix,
        bool isZh,
        AbilityDefinition? scopedAbility = null,
        string? scopedEnchantmentName = null)
    {
        var evalCtx = BuildEvalCtx(card, ctx);
        var prevAbObj = evalCtx.ActiveExecution.Ability;
        var prevAbId = evalCtx.ActiveExecution.AbilityId;
        if (scopedAbility != null)
        {
            evalCtx.ActiveExecution.Ability = scopedAbility;
            evalCtx.ActiveExecution.AbilityId = scopedAbility.Id;
        }
        try
        {
            if (string.Equals(subKind, "targets", StringComparison.OrdinalIgnoreCase))
            {
                double targets;
                if (action.TargetCount != null)
                {
                    targets = ValueAndConditionEvaluator.EvaluateValue(action.TargetCount, evalCtx, 1);
                }
                else
                {
                    // D1-P2-02：缺少显式 TargetCount 时回退检索对应动作的 *Targets 卡面属性（支持附魔隔离域）
                    string? fallbackTargetsAttr = ResolveFallbackTargetsAttribute(action.Type);
                    targets = (!string.IsNullOrEmpty(fallbackTargetsAttr) && card.HasAttribute(fallbackTargetsAttr))
                        ? ReadScopedCardAttr(card, fallbackTargetsAttr, scopedAbility, scopedEnchantmentName)
                        : 1;
                }
                return $"{Math.Max(1, Math.Round(targets)):0}";
            }

            if (string.Equals(subKind, "mod", StringComparison.OrdinalIgnoreCase))
            {
                var baseNode = action.ReferenceValue ?? action.GetValueNode(Data.GameDatabaseLoader.JsonOptions);
                var modValNode = baseNode?.Modifier?.Value ?? action.Modifier?.Value;
                if (modValNode != null)
                {
                    double modVal = ValueAndConditionEvaluator.EvaluateValue(modValNode, evalCtx);
                    return $"{Math.Round(modVal, 1):0.#}";
                }
            }

            var val = ExtractActionDisplayNumber(action, card, evalCtx, scopedAbility, scopedEnchantmentName);
            return val.HasValue ? FormatNumber(val.Value, action, hasUnitSuffix, isZh) : "?";
        }
        finally
        {
            evalCtx.ActiveExecution.Ability = prevAbObj;
            evalCtx.ActiveExecution.AbilityId = prevAbId;
        }
    }

    private static double ReadScopedCardAttr(
        CardInstance card,
        string attr,
        AbilityDefinition? scopedAbility,
        string? scopedEnchantmentName)
    {
        if (!string.IsNullOrEmpty(scopedEnchantmentName) && card.HasIsolatedEnchantmentAttributeFor(scopedEnchantmentName, attr))
            return card.GetEnchantmentAttribute(attr, scopedEnchantmentName);
        if (scopedAbility != null)
            return card.GetAttributeForAbility(attr, scopedAbility);
        return card.GetAttribute(attr);
    }

    private static string? ResolveFallbackTargetsAttribute(string? actionType) => actionType switch
    {
        "TActionCardHaste" => "HasteTargets",
        "TActionCardSlow" => "SlowTargets",
        "TActionCardFreeze" => "FreezeTargets",
        "TActionCardCharge" => "ChargeTargets",
        "TActionCardReload" => "ReloadTargets",
        "TActionCardFlyingStart" or "TActionCardFlyingStop" or "TActionCardFlyingToggle" => "FlyingTargets",
        "TActionCardForceUse" => "ForceUseTargets",
        "TActionCardUpgrade" => "UpgradeTargets",
        "TActionCardDestroy" => "DestroyTargets",
        "TActionCardDisable" => "DisableTargets",
        "TActionCardEnchant" or "TActionCardEnchantRandom" => "EnchantTargets",
        "TActionCardTransform" or "TActionCardMirrorTransform" => "TransformTargets",
        _ => null
    };

    private static RuleExecutionContext BuildEvalCtx(CardInstance card, RuleExecutionContext? ctx)
    {
        return ctx != null
            ? ctx.WithCards(card, card)
            : new RuleExecutionContext(null!, RuleScope.OutOfCombat, new PlayerState("tmp", "tmp", HeroNames.Common)).WithCards(card, card);
    }

    private static double? ExtractActionDisplayNumber(
        RuleNode action,
        CardInstance card,
        RuleExecutionContext evalCtx,
        AbilityDefinition? scopedAbility = null,
        string? scopedEnchantmentName = null)
    {
        if (action.ReferenceValue != null)
            return ValueAndConditionEvaluator.EvaluateValue(action.ReferenceValue, evalCtx);

        var valNode = action.GetValueNode(Data.GameDatabaseLoader.JsonOptions);
        if (valNode != null)
            return ValueAndConditionEvaluator.EvaluateValue(valNode, evalCtx);

        var fixedNum = action.GetFixedNumericValue();
        if (fixedNum.HasValue) return fixedNum.Value;

        if (action.SpawnContext?.Limit != null)
            return ValueAndConditionEvaluator.EvaluateValue(action.SpawnContext.Limit, evalCtx);

        if (action.Limit != null)
            return ValueAndConditionEvaluator.EvaluateValue(action.Limit, evalCtx);

        if (action.AttributeType != null)
            return ReadScopedCardAttr(card, action.AttributeType, scopedAbility, scopedEnchantmentName);

        // 动作本身没写数值时，和战斗结算一样回落到卡面的默认属性（例如加速读 HasteAmount，优先附魔隔离域）
        string? fallbackAttr = ResolveFallbackAmountAttribute(action.Type);
        if (fallbackAttr != null && card.HasAttribute(fallbackAttr))
            return ReadScopedCardAttr(card, fallbackAttr, scopedAbility, scopedEnchantmentName);

        return null;
    }

    /// <summary>与 AbilityExecutor 结算时的默认数值属性保持一致。</summary>
    private static string? ResolveFallbackAmountAttribute(string? actionType) => actionType switch
    {
        "TActionPlayerDamage" => "DamageAmount",
        "TActionPlayerShieldApply" => "ShieldApplyAmount",
        "TActionPlayerBurnApply" => "BurnApplyAmount",
        "TActionPlayerPoisonApply" => "PoisonApplyAmount",
        "TActionPlayerHeal" or "TActionPlayerReviveHeal" => "HealAmount",
        "TActionPlayerRegenApply" => "RegenApplyAmount",
        "TActionPlayerRageApply" => "RageApplyAmount",
        "TActionPlayerRageRemove" => "RageRemoveAmount",
        "TActionPlayerJoyApply" => "JoyApplyAmount",
        "TActionPlayerJoyRemove" => "JoyRemoveAmount",
        "TActionPlayerTempoApply" => "TempoApplyAmount",
        "TActionPlayerTempoRemove" => "TempoRemoveAmount",
        "TActionPlayerBurnRemove" => "BurnRemoveAmount",
        "TActionPlayerPoisonRemove" => "PoisonRemoveAmount",
        "TActionPlayerShieldRemove" => "ShieldRemoveAmount",
        "TActionPlayerRegenRemove" => "RegenRemoveAmount",
        "TActionCardHaste" => "HasteAmount",
        "TActionCardSlow" => "SlowAmount",
        "TActionCardFreeze" => "FreezeAmount",
        "TActionCardCharge" => "ChargeAmount",
        "TActionCardReload" => "ReloadAmount",
        _ => null,
    };

    private static string FormatNumber(double val, RuleNode action, bool hasUnitSuffix, bool isZh)
    {
        if (action.Type is "TActionCardHaste" or "TActionCardSlow" or "TActionCardFreeze" or "TActionCardCharge"
            || IsDurationMsAttribute(action.AttributeType))
        {
            if (Math.Abs(val) >= 100)
            {
                double sec = val / 1000.0;
                if (hasUnitSuffix) return $"{sec:0.##}";
                return isZh ? $"{sec:0.##}秒" : $"{sec:0.##} second(s)";
            }
        }
        return $"{Math.Round(val, 1):0.#}";
    }

    private static bool ContainsCjk(string text)
    {
        foreach (char ch in text)
        {
            if (ch >= '\u4E00' && ch <= '\u9FFF') return true;
        }
        return false;
    }
}
