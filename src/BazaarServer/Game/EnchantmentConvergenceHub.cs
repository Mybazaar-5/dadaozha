using System.Collections;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarGameShared.Domain.Core;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Infra.Messages.GameSimEvents;

namespace BazaarServer.Game;

/// <summary>
/// Layer 1B 服务端唯一附魔收口中枢（对标 <see cref="PlayerStateFactory"/>）：
/// 全 <c>BazaarServer</c> 唯一允许业务写入 <c>CardEntry.Enchantment</c> 与同步多附魔侧带修订号的权威写者。
/// 统一收口祭坛附魔、二合一融合、沙盒改卡/清附魔、奇遇步/光环差分、商店可选附魔、新生/变形/镜像卡登记、
/// <c>CoreCard == null</c> 副附魔无损还原与战后回放缓存重置，彻底消灭各业务模块散装裸写与多附魔修订号漏增。
/// </summary>
public static class EnchantmentConvergenceHub
{
    /// <summary>解析当前对局有效的附魔槽位上限（支持显式覆写，否则统一走 <see cref="RunState.GetMaxEnchantmentSlots"/>）。</summary>
    public static int ResolveEffectiveMaxEnchantmentSlots(RunState? run, int? maxSlotsOverride = null)
    {
        if (maxSlotsOverride.HasValue)
            return Math.Clamp(maxSlotsOverride.Value, 1, CardInstance.UnlimitedEnchantmentSlots);
        if (run == null)
            return 1;
        return Math.Clamp(run.GetMaxEnchantmentSlots(), 1, CardInstance.UnlimitedEnchantmentSlots);
    }

    /// <summary>解析协议层附魔枚举（忽略大小写；Tiny 永远正交走属性层，严禁落入 <c>CardEntry.Enchantment</c>）。</summary>
    public static EEnchantmentType? ParseEnchantmentOrNull(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        string clean = raw.Trim();
        if (string.Equals(clean, "Tiny", StringComparison.OrdinalIgnoreCase))
            return null;
        return Enum.TryParse<EEnchantmentType>(clean, ignoreCase: true, out var parsed) && parsed != EEnchantmentType.Tiny
            ? parsed
            : null;
    }

    /// <summary>构造单卡完整附魔内容指纹（<c>Primary|Extra1|Extra2...</c>），用于精确识别满槽替换与 W8b 兜底比对。</summary>
    public static string BuildFullEnchantmentContentKey(RunState.CardEntry? entry)
    {
        if (entry == null)
            return string.Empty;
        if (entry.CoreCard != null)
        {
            string primary = entry.CoreCard.Enchantment ?? string.Empty;
            string extras = RunState.BuildExtraEnchantmentsKey(entry.CoreCard);
            return string.IsNullOrEmpty(extras) ? primary : string.Concat(primary, "|", extras);
        }
        string dtoPrimary = entry.Enchantment.HasValue && entry.Enchantment.Value != EEnchantmentType.Tiny
            ? entry.Enchantment.Value.ToString()
            : string.Empty;
        string cachedExtras = BuildCachedExtraEnchantmentsKey(entry);
        return string.IsNullOrEmpty(cachedExtras) ? dtoPrimary : string.Concat(dtoPrimary, "|", cachedExtras);
    }

    /// <summary>
    /// 服务端唯一附魔施加入口：
    /// 自动还原缺失副槽 → 调用 <see cref="CardInstance.TryApplyEnchantmentUnified"/> → 原子同步
    /// <c>entry.Enchantment</c> / <c>CachedExtraEnchantments</c> / <c>LastSyncedExtraEnchantmentsKey</c> / <c>Tags</c> / <c>HiddenTags</c> / <c>Size</c> →
    /// 凡主/副附魔或完整内容键变化即递增 <c>run.VisualBindingsRevision</c> → 按需发射真实生效表层 <see cref="GameSimEventCardEnchanted"/>。
    /// </summary>
    public static EnchantmentMutationResult ApplyToEntry(
        RunState run,
        RunState.CardEntry entry,
        string? enchantment,
        DurationTarget duration = DurationTarget.Permanent,
        bool preventOverride = false,
        int? maxSlotsOverride = null,
        IList? events = null,
        bool emitCardEnchantedEvent = false)
    {
        if (entry == null)
        {
            return new EnchantmentMutationResult(
                Applied: false,
                EffectivePrimaryEnchantment: null,
                PreviousPrimaryEnchantment: null,
                TinyApplied: false,
                PrimaryChanged: false,
                ExtraEnchantmentsChanged: false,
                RejectedReason: "null_entry");
        }

        int maxSlots = ResolveEffectiveMaxEnchantmentSlots(run, maxSlotsOverride);
        EEnchantmentType? prevEntryEnch = entry.Enchantment;
        string prevExtraKey = entry.LastSyncedExtraEnchantmentsKey ?? BuildCachedExtraEnchantmentsKey(entry);
        string beforeFullKey = BuildFullEnchantmentContentKey(entry);

        if (entry.CoreCard != null)
        {
            var core = entry.CoreCard;
            // 若 CoreCard 曾被外部重建且尚未恢复副附魔，先从 entry.CachedExtraEnchantments 无损还原
            if (core.PermanentExtraEnchantments.Count == 0 && entry.CachedExtraEnchantments is { Count: > 0 })
            {
                RestoreCoreEnchantmentsFromEntry(core, entry);
                prevExtraKey = RunState.BuildExtraEnchantmentsKey(core);
                beforeFullKey = BuildFullEnchantmentContentKey(entry);
            }

            var result = core.TryApplyEnchantmentUnified(enchantment, duration, maxSlots, preventOverride);
            if (!result.Applied)
                return result;

            SyncEntryCachedExtrasAndMetadata(entry, core, syncTagsAndSize: true);

            string curExtraKey = RunState.BuildExtraEnchantmentsKey(core);
            string afterFullKey = BuildFullEnchantmentContentKey(entry);
            bool primaryChanged = prevEntryEnch != entry.Enchantment || result.PrimaryChanged;
            bool extraChanged = result.ExtraEnchantmentsChanged
                || !string.Equals(prevExtraKey, curExtraKey, StringComparison.OrdinalIgnoreCase);
            bool contentChanged = !string.Equals(beforeFullKey, afterFullKey, StringComparison.OrdinalIgnoreCase);

            if (!result.TinyApplied && (primaryChanged || extraChanged || contentChanged))
            {
                BumpRevisionForEnchantmentChange(run);
            }

            if (emitCardEnchantedEvent
                && events != null
                && !result.TinyApplied
                && (primaryChanged || extraChanged))
            {
                events.Add(new GameSimEventCardEnchanted
                {
                    InstanceId = entry.InstanceId,
                    EnchantmentType = entry.Enchantment,
                    IsReverted = false,
                });
            }

            return new EnchantmentMutationResult(
                Applied: true,
                EffectivePrimaryEnchantment: core.Enchantment,
                PreviousPrimaryEnchantment: result.PreviousPrimaryEnchantment,
                TinyApplied: result.TinyApplied,
                PrimaryChanged: primaryChanged,
                ExtraEnchantmentsChanged: extraChanged,
                RejectedReason: null);
        }

        // 无 CoreCard 轻量 DTO 条目兜底（保持与 Core 相同的 Tiny 正交、原版 Small 禁缩与多槽保留不变量）
        if (string.IsNullOrWhiteSpace(enchantment))
        {
            return new EnchantmentMutationResult(false, prevEntryEnch?.ToString(), prevEntryEnch?.ToString(), false, false, false, "empty_enchantment");
        }

        string trimmed = enchantment.Trim();
        if (string.Equals(trimmed, "Tiny", StringComparison.OrdinalIgnoreCase))
        {
            if (entry.Type != ECardType.Item)
                return new EnchantmentMutationResult(false, prevEntryEnch?.ToString(), prevEntryEnch?.ToString(), false, false, false, "tiny_non_item");
            bool alreadyTiny = entry.Attributes.GetValueOrDefault(ECardAttributeType.Tiny, 0) > 0;
            if (alreadyTiny)
                return new EnchantmentMutationResult(true, entry.Enchantment?.ToString(), prevEntryEnch?.ToString(), true, false, false, null);
            if (entry.Size == ECardSize.Small)
                return new EnchantmentMutationResult(false, prevEntryEnch?.ToString(), prevEntryEnch?.ToString(), false, false, false, "tiny_rejected_small_item");

            entry.Attributes[ECardAttributeType.Tiny] = 1;
            if (Enum.TryParse<EHiddenTag>("Tiny", ignoreCase: true, out var tinyHiddenTag))
                entry.HiddenTags.Add(tinyHiddenTag);
            entry.Size = entry.Size == ECardSize.Large ? ECardSize.Medium : ECardSize.Small;
            return new EnchantmentMutationResult(true, entry.Enchantment?.ToString(), prevEntryEnch?.ToString(), true, false, false, null);
        }

        var parsed = ParseEnchantmentOrNull(trimmed);
        if (!parsed.HasValue)
            return new EnchantmentMutationResult(false, prevEntryEnch?.ToString(), prevEntryEnch?.ToString(), false, false, false, "unsupported_enchantment");

        int existingCount = (entry.Enchantment.HasValue ? 1 : 0) + (entry.CachedExtraEnchantments?.Count ?? 0);
        if (preventOverride && existingCount >= maxSlots)
            return new EnchantmentMutationResult(false, prevEntryEnch?.ToString(), prevEntryEnch?.ToString(), false, false, false, "prevent_override");

        string nextName = parsed.Value.ToString();
        int maxExtras = Math.Max(0, maxSlots - 1);
        if (maxExtras > 0)
        {
            var extras = entry.CachedExtraEnchantments != null
                ? new List<string>(entry.CachedExtraEnchantments)
                : new List<string>();
            extras.RemoveAll(e => string.Equals(e, nextName, StringComparison.OrdinalIgnoreCase));
            if (prevEntryEnch.HasValue && prevEntryEnch.Value != parsed.Value)
                extras.Insert(0, prevEntryEnch.Value.ToString());
            while (extras.Count > maxExtras)
                extras.RemoveAt(extras.Count - 1);
            entry.CachedExtraEnchantments = extras.Count > 0 ? extras : null;
        }
        else
        {
            entry.CachedExtraEnchantments = null;
        }

        entry.Enchantment = parsed.Value;
        string dtoCurExtraKey = BuildCachedExtraEnchantmentsKey(entry);
        entry.LastSyncedExtraEnchantmentsKey = dtoCurExtraKey;

        bool dtoPrimaryChanged = prevEntryEnch != entry.Enchantment;
        bool dtoExtraChanged = !string.Equals(prevExtraKey, dtoCurExtraKey, StringComparison.OrdinalIgnoreCase);
        if (dtoPrimaryChanged || dtoExtraChanged)
        {
            BumpRevisionForEnchantmentChange(run);
        }

        if (emitCardEnchantedEvent && events != null && (dtoPrimaryChanged || dtoExtraChanged))
        {
            events.Add(new GameSimEventCardEnchanted
            {
                InstanceId = entry.InstanceId,
                EnchantmentType = entry.Enchantment,
                IsReverted = false,
            });
        }

        return new EnchantmentMutationResult(
            Applied: true,
            EffectivePrimaryEnchantment: entry.Enchantment?.ToString(),
            PreviousPrimaryEnchantment: prevEntryEnch?.ToString(),
            TinyApplied: false,
            PrimaryChanged: dtoPrimaryChanged,
            ExtraEnchantmentsChanged: dtoExtraChanged,
            RejectedReason: null);
    }

    /// <summary>
    /// 服务端唯一清附魔入口（沙盒清附魔与 <c>Disenchant</c> 专用）：按持久层清空附魔与副附魔槽，绝不触碰 <c>Tiny</c>。
    /// </summary>
    public static EnchantmentMutationResult ClearOnEntry(
        RunState run,
        RunState.CardEntry entry,
        DurationTarget duration = DurationTarget.Permanent,
        IList? events = null,
        bool emitCardEnchantedEvent = false)
    {
        if (entry == null)
        {
            return new EnchantmentMutationResult(false, null, null, false, false, false, "null_entry");
        }

        int maxSlots = ResolveEffectiveMaxEnchantmentSlots(run);
        EEnchantmentType? prevEntryEnch = entry.Enchantment;
        string prevExtraKey = entry.LastSyncedExtraEnchantmentsKey ?? BuildCachedExtraEnchantmentsKey(entry);

        if (entry.CoreCard != null)
        {
            var core = entry.CoreCard;
            var result = core.TryRemoveEnchantmentUnified(duration);
            SyncEntryCachedExtrasAndMetadata(entry, core, syncTagsAndSize: true);

            string curExtraKey = RunState.BuildExtraEnchantmentsKey(core);
            bool primaryChanged = prevEntryEnch != entry.Enchantment || result.PrimaryChanged;
            bool extraChanged = result.ExtraEnchantmentsChanged
                || !string.Equals(prevExtraKey, curExtraKey, StringComparison.OrdinalIgnoreCase);

            if (primaryChanged || extraChanged)
            {
                BumpRevisionForEnchantmentChange(run);
            }

            if (emitCardEnchantedEvent && events != null && primaryChanged)
            {
                events.Add(new GameSimEventCardEnchanted
                {
                    InstanceId = entry.InstanceId,
                    EnchantmentType = entry.Enchantment,
                    IsReverted = true,
                });
            }

            return new EnchantmentMutationResult(
                Applied: result.Applied || primaryChanged || extraChanged,
                EffectivePrimaryEnchantment: core.Enchantment,
                PreviousPrimaryEnchantment: result.PreviousPrimaryEnchantment ?? prevEntryEnch?.ToString(),
                TinyApplied: false,
                PrimaryChanged: primaryChanged,
                ExtraEnchantmentsChanged: extraChanged,
                RejectedReason: (result.Applied || primaryChanged || extraChanged) ? null : result.RejectedReason);
        }

        bool hadAny = prevEntryEnch.HasValue || (entry.CachedExtraEnchantments?.Count ?? 0) > 0;
        entry.Enchantment = null;
        entry.CachedExtraEnchantments = null;
        entry.LastSyncedExtraEnchantmentsKey = string.Empty;

        if (hadAny)
        {
            BumpRevisionForEnchantmentChange(run);
        }

        if (emitCardEnchantedEvent && events != null && prevEntryEnch.HasValue)
        {
            events.Add(new GameSimEventCardEnchanted
            {
                InstanceId = entry.InstanceId,
                EnchantmentType = null,
                IsReverted = true,
            });
        }

        return new EnchantmentMutationResult(
            Applied: hadAny,
            EffectivePrimaryEnchantment: null,
            PreviousPrimaryEnchantment: prevEntryEnch?.ToString(),
            TinyApplied: false,
            PrimaryChanged: prevEntryEnch.HasValue,
            ExtraEnchantmentsChanged: !string.IsNullOrEmpty(prevExtraKey),
            RejectedReason: hadAny ? null : "nothing_to_remove");
    }

    /// <summary>
    /// 服务端唯一二合一融合附魔合并入口（彻底取代 <c>RunEngine</c> 两处 45 行复制粘贴块）：
    /// 按有效附魔槽位上限合并双方永久附魔，按完整内容键变化（含满槽置换）判定递增 <c>run.VisualBindingsRevision</c>。
    /// </summary>
    public static EnchantmentMutationResult MergeOnFusion(
        RunState run,
        RunState.CardEntry target,
        RunState.CardEntry? donor,
        IList? events = null)
    {
        if (target == null)
        {
            return new EnchantmentMutationResult(false, null, null, false, false, false, "null_target");
        }

        int maxSlots = ResolveEffectiveMaxEnchantmentSlots(run);
        if (target.CoreCard != null && target.CoreCard.PermanentExtraEnchantments.Count == 0 && target.CachedExtraEnchantments is { Count: > 0 })
            RestoreCoreEnchantmentsFromEntry(target.CoreCard, target);
        if (donor?.CoreCard != null && donor.CoreCard.PermanentExtraEnchantments.Count == 0 && donor.CachedExtraEnchantments is { Count: > 0 })
            RestoreCoreEnchantmentsFromEntry(donor.CoreCard, donor);

        EEnchantmentType? prevEntryEnch = target.Enchantment;
        string prevExtraKey = target.LastSyncedExtraEnchantmentsKey ?? BuildCachedExtraEnchantmentsKey(target);
        string beforeFullKey = BuildFullEnchantmentContentKey(target);

        if (target.CoreCard != null)
        {
            var core = target.CoreCard;
            var result = core.TryMergePermanentEnchantmentsUnified(
                donor?.CoreCard,
                donor?.Enchantment?.ToString(),
                maxSlots);

            // 若供体无 CoreCard 但有持久化副附魔镜像，继续按上限逐条吸收，绝不丢供体副槽
            if (donor != null && donor.CoreCard == null && donor.CachedExtraEnchantments is { Count: > 0 })
            {
                bool anyExtraMerged = result.Applied;
                bool anyExtraChanged = result.ExtraEnchantmentsChanged;
                bool anyPrimaryChanged = result.PrimaryChanged;
                foreach (var donorExtra in donor.CachedExtraEnchantments)
                {
                    if (core.GetAllPermanentEnchantments().Count >= maxSlots)
                        break;
                    var sub = core.TryMergePermanentEnchantmentsUnified(null, donorExtra, maxSlots);
                    if (sub.Applied) anyExtraMerged = true;
                    if (sub.PrimaryChanged) anyPrimaryChanged = true;
                    if (sub.ExtraEnchantmentsChanged) anyExtraChanged = true;
                }
                result = new EnchantmentMutationResult(
                    Applied: anyExtraMerged,
                    EffectivePrimaryEnchantment: core.Enchantment,
                    PreviousPrimaryEnchantment: result.PreviousPrimaryEnchantment,
                    TinyApplied: false,
                    PrimaryChanged: anyPrimaryChanged,
                    ExtraEnchantmentsChanged: anyExtraChanged,
                    RejectedReason: anyExtraMerged ? null : result.RejectedReason);
            }

            SyncEntryCachedExtrasAndMetadata(target, core, syncTagsAndSize: true);

            string curExtraKey = RunState.BuildExtraEnchantmentsKey(core);
            string afterFullKey = BuildFullEnchantmentContentKey(target);
            bool primaryChanged = prevEntryEnch != target.Enchantment || result.PrimaryChanged;
            bool extraChanged = result.ExtraEnchantmentsChanged
                || !string.Equals(prevExtraKey, curExtraKey, StringComparison.OrdinalIgnoreCase);
            bool contentChanged = !string.Equals(beforeFullKey, afterFullKey, StringComparison.OrdinalIgnoreCase);

            if (primaryChanged || extraChanged || contentChanged)
            {
                BumpRevisionForEnchantmentChange(run);
            }

            return new EnchantmentMutationResult(
                Applied: result.Applied || contentChanged,
                EffectivePrimaryEnchantment: core.Enchantment,
                PreviousPrimaryEnchantment: prevEntryEnch?.ToString(),
                TinyApplied: false,
                PrimaryChanged: primaryChanged,
                ExtraEnchantmentsChanged: extraChanged,
                RejectedReason: (result.Applied || contentChanged) ? null : result.RejectedReason);
        }

        // target 无 CoreCard 的极端回退：按 DTO 主/副附魔合并
        var donorList = new List<string>();
        if (donor?.CoreCard != null)
        {
            donorList.AddRange(donor.CoreCard.GetAllPermanentEnchantments());
        }
        else if (donor != null)
        {
            if (donor.Enchantment.HasValue && donor.Enchantment.Value != EEnchantmentType.Tiny)
                donorList.Add(donor.Enchantment.Value.ToString());
            if (donor.CachedExtraEnchantments is { Count: > 0 })
                donorList.AddRange(donor.CachedExtraEnchantments);
        }

        var merged = new List<string>(maxSlots);
        if (target.Enchantment.HasValue && target.Enchantment.Value != EEnchantmentType.Tiny)
            merged.Add(target.Enchantment.Value.ToString());
        if (target.CachedExtraEnchantments is { Count: > 0 })
        {
            foreach (var e in target.CachedExtraEnchantments)
            {
                if (merged.Count >= maxSlots) break;
                if (!string.IsNullOrWhiteSpace(e) && !merged.Contains(e, StringComparer.OrdinalIgnoreCase))
                    merged.Add(e);
            }
        }
        foreach (var e in donorList)
        {
            if (merged.Count >= maxSlots) break;
            if (!string.IsNullOrWhiteSpace(e)
                && !string.Equals(e, "Tiny", StringComparison.OrdinalIgnoreCase)
                && !merged.Contains(e, StringComparer.OrdinalIgnoreCase))
            {
                merged.Add(e);
            }
        }

        target.Enchantment = merged.Count > 0 ? ParseEnchantmentOrNull(merged[0]) : null;
        target.CachedExtraEnchantments = merged.Count > 1 ? merged.GetRange(1, merged.Count - 1) : null;
        string dtoExtraKey = BuildCachedExtraEnchantmentsKey(target);
        target.LastSyncedExtraEnchantmentsKey = dtoExtraKey;
        string dtoAfterKey = BuildFullEnchantmentContentKey(target);
        bool dtoChanged = !string.Equals(beforeFullKey, dtoAfterKey, StringComparison.OrdinalIgnoreCase);

        if (dtoChanged)
        {
            BumpRevisionForEnchantmentChange(run);
        }

        return new EnchantmentMutationResult(
            Applied: dtoChanged,
            EffectivePrimaryEnchantment: target.Enchantment?.ToString(),
            PreviousPrimaryEnchantment: prevEntryEnch?.ToString(),
            TinyApplied: false,
            PrimaryChanged: prevEntryEnch != target.Enchantment,
            ExtraEnchantmentsChanged: !string.Equals(prevExtraKey, dtoExtraKey, StringComparison.OrdinalIgnoreCase),
            RejectedReason: dtoChanged ? null : "no_change");
    }

    /// <summary>
    /// 服务端唯一 CoreCard → CardEntry 附魔差分同步入口：
    /// 统一收口 <c>RunState.SyncEntryFromCoreCardAndDiffInternal</c> 与 <c>EncounterStepEngine.SyncOwnedCardsBack / SyncShelfChangesBack</c>，
    /// 消除双份差分漂移并保证多附魔变更必增 <c>VisualBindingsRevision</c>。
    /// </summary>
    public static EnchantmentMutationResult SyncEntryFromCore(
        RunState? run,
        RunState.CardEntry entry,
        bool emitDiffEvents = false,
        IList? events = null,
        bool treatEnchantmentChangeAsRevert = false,
        string? baselinePrimaryEnchantment = null,
        string? baselineExtraEnchantmentsKey = null,
        int? maxSlotsOverride = null)
    {
        if (entry?.CoreCard == null)
        {
            return new EnchantmentMutationResult(false, entry?.Enchantment?.ToString(), entry?.Enchantment?.ToString(), false, false, false, "null_core_card");
        }

        var core = entry.CoreCard;
        int maxSlots = ResolveEffectiveMaxEnchantmentSlots(run, maxSlotsOverride);

        string? prevPrimaryStr = baselinePrimaryEnchantment ?? entry.Enchantment?.ToString();
        EEnchantmentType? prevWireEnch = baselinePrimaryEnchantment != null
            ? ParseEnchantmentOrNull(baselinePrimaryEnchantment)
            : entry.Enchantment;
        EEnchantmentType? nextWireEnch = ParseEnchantmentOrNull(core.Enchantment);

        string prevExtraKey = baselineExtraEnchantmentsKey
            ?? entry.LastSyncedExtraEnchantmentsKey
            ?? BuildCachedExtraEnchantmentsKey(entry);
        string curExtraKey = RunState.BuildExtraEnchantmentsKey(core);

        bool wirePrimaryChanged = prevWireEnch != nextWireEnch;
        bool primaryChanged = wirePrimaryChanged
            || !string.Equals(prevPrimaryStr ?? string.Empty, core.Enchantment ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        bool extraChanged = !string.Equals(prevExtraKey, curExtraKey, StringComparison.OrdinalIgnoreCase);

        entry.Enchantment = nextWireEnch;
        entry.CachedExtraEnchantments = core.PermanentExtraEnchantments.Count > 0
            ? new List<string>(core.PermanentExtraEnchantments)
            : null;
        entry.LastSyncedExtraEnchantmentsKey = curExtraKey;

        if (emitDiffEvents && events != null && wirePrimaryChanged)
        {
            bool isReverted = treatEnchantmentChangeAsRevert || (prevWireEnch.HasValue && !nextWireEnch.HasValue);
            events.Add(new GameSimEventCardEnchanted
            {
                InstanceId = entry.InstanceId,
                EnchantmentType = nextWireEnch,
                IsReverted = isReverted,
            });
        }

        if (primaryChanged || extraChanged)
        {
            BumpRevisionForEnchantmentChange(run);
        }

        return new EnchantmentMutationResult(
            Applied: primaryChanged || extraChanged,
            EffectivePrimaryEnchantment: core.Enchantment,
            PreviousPrimaryEnchantment: prevPrimaryStr,
            TinyApplied: false,
            PrimaryChanged: primaryChanged,
            ExtraEnchantmentsChanged: extraChanged,
            RejectedReason: null);
    }

    /// <summary>
    /// 统一登记新生成 / 变形 / 镜像克隆 / 批处理发牌条目的附魔与副附魔镜像：
    /// 只要存在副附魔，或在多附魔槽位局下存在任一非 Tiny 主附魔，即内在递增 <c>run.VisualBindingsRevision</c>，
    /// 彻底消除纯原版单/多附魔新卡与变形卡依赖出口 W8b 兜底擦屁股的隐患。
    /// </summary>
    public static void RegisterEntryEnchantmentState(
        RunState? run,
        RunState.CardEntry entry,
        bool bumpRevisionIfMultiEnchant = true)
    {
        if (entry == null)
            return;

        bool hasPrimaryEnchant;
        bool hasMultiEnchant;
        if (entry.CoreCard != null)
        {
            var core = entry.CoreCard;
            entry.Enchantment = ParseEnchantmentOrNull(core.Enchantment);
            entry.CachedExtraEnchantments = core.PermanentExtraEnchantments.Count > 0
                ? new List<string>(core.PermanentExtraEnchantments)
                : null;
            entry.LastSyncedExtraEnchantmentsKey = RunState.BuildExtraEnchantmentsKey(core);
            hasPrimaryEnchant = entry.Enchantment.HasValue;
            hasMultiEnchant = core.ExtraEnchantments.Count > 0 || core.PermanentExtraEnchantments.Count > 0;
        }
        else
        {
            entry.LastSyncedExtraEnchantmentsKey = BuildCachedExtraEnchantmentsKey(entry);
            hasPrimaryEnchant = entry.Enchantment.HasValue && entry.Enchantment.Value != EEnchantmentType.Tiny;
            hasMultiEnchant = entry.CachedExtraEnchantments is { Count: > 0 };
        }

        if (bumpRevisionIfMultiEnchant
            && run != null
            && (hasMultiEnchant || (hasPrimaryEnchant && run.GetMaxEnchantmentSlots() > 1)))
        {
            BumpRevisionForEnchantmentChange(run);
        }
    }

    /// <summary>
    /// 当玩家买入、卖掉或销毁一件带附魔的持有物品时，在附魔中枢内主动推进 <c>run.VisualBindingsRevision</c>
    /// （供 <c>RunEngine</c> 买卖/移除路径调用，保证多附魔侧带指纹变化 100% 由源头递增，不依赖 W8b 出口补救）。
    /// </summary>
    public static bool NotifyOwnedEnchantmentOwnershipChanged(RunState? run, RunState.CardEntry? entry)
    {
        if (run == null || entry == null || entry.Type != ECardType.Item)
            return false;
        string fullKey = BuildFullEnchantmentContentKey(entry);
        if (string.IsNullOrEmpty(fullKey))
            return false;
        if (run.GetMaxEnchantmentSlots() > 1 || fullKey.Contains('|'))
        {
            BumpRevisionForEnchantmentChange(run);
            return true;
        }
        return false;
    }

    private static void BumpRevisionForEnchantmentChange(RunState? run)
    {
        if (run != null)
            run.VisualBindingsRevision++;
    }

    /// <summary>
    /// 统一收口全部 <c>CoreCard == null</c> 重建路径（<c>EnsureCoreCard</c> / <c>EnsureSandboxCoreCard</c> /
    /// <c>EncounterStepEngine</c> / <c>ShopEngine</c> / 对称镜像克隆），从 <c>entry.CachedExtraEnchantments</c> 无损还原全部副附魔。
    /// </summary>
    public static void RestoreCoreEnchantmentsFromEntry(CardInstance core, RunState.CardEntry entry)
    {
        if (core == null || entry == null)
            return;

        if (string.IsNullOrEmpty(core.PermanentEnchantment)
            && entry.Enchantment.HasValue
            && entry.Enchantment.Value != EEnchantmentType.Tiny)
        {
            int cap = Math.Max(1, 1 + (entry.CachedExtraEnchantments?.Count ?? 0));
            core.TryApplyEnchantmentUnified(entry.Enchantment.Value.ToString(), DurationTarget.Permanent, cap, preventOverride: false);
        }

        if (entry.CachedExtraEnchantments is { Count: > 0 } && core.PermanentExtraEnchantments.Count == 0)
        {
            core.SyncPermanentExtraEnchantments(entry.CachedExtraEnchantments);
        }

        if (ReferenceEquals(entry.CoreCard, core) || entry.CoreCard == null)
        {
            entry.LastSyncedExtraEnchantmentsKey = RunState.BuildExtraEnchantmentsKey(core);
        }
    }

    /// <summary>
    /// 战后回放强制下发原永久附魔缓存失效入口（收口 <c>RunEngine</c> B044，消灭业务层裸写 <c>.Enchantment =</c>）。
    /// </summary>
    public static void InvalidateWireEnchantmentCache(RunState.CardEntry entry)
    {
        if (entry?.LastEmittedWireState != null)
        {
            entry.LastEmittedWireState.Enchantment = null;
        }
    }

    private static string BuildCachedExtraEnchantmentsKey(RunState.CardEntry entry)
        => entry.CachedExtraEnchantments is { Count: > 0 }
            ? string.Join("|", entry.CachedExtraEnchantments)
            : string.Empty;

    private static void SyncEntryCachedExtrasAndMetadata(
        RunState.CardEntry entry,
        CardInstance core,
        bool syncTagsAndSize)
    {
        entry.Enchantment = ParseEnchantmentOrNull(core.Enchantment);
        entry.CachedExtraEnchantments = core.PermanentExtraEnchantments.Count > 0
            ? new List<string>(core.PermanentExtraEnchantments)
            : null;
        entry.LastSyncedExtraEnchantmentsKey = RunState.BuildExtraEnchantmentsKey(core);

        if (!syncTagsAndSize)
            return;

        if (entry.Type == ECardType.Item)
        {
            entry.Size = core.EffectiveSize switch
            {
                CardSize.Large => ECardSize.Large,
                CardSize.Medium => ECardSize.Medium,
                _ => ECardSize.Small,
            };
            if (core.IsTiny)
            {
                entry.Attributes[ECardAttributeType.Tiny] = 1;
            }
            else if (entry.Attributes.ContainsKey(ECardAttributeType.Tiny) && !core.BaseAttributes.ContainsKey("Tiny"))
            {
                entry.Attributes.Remove(ECardAttributeType.Tiny);
            }
        }

        var expectedTags = new HashSet<ECardTag>();
        foreach (string rawTag in core.GetAllTags())
        {
            if (Enum.TryParse<ECardTag>(rawTag, ignoreCase: true, out var parsedTag))
                expectedTags.Add(parsedTag);
        }
        if (!entry.Tags.SetEquals(expectedTags))
        {
            entry.Tags.Clear();
            foreach (var t in expectedTags)
                entry.Tags.Add(t);
        }

        var expectedHidden = new HashSet<EHiddenTag>();
        foreach (string rawHidden in core.GetAllHiddenTags())
        {
            if (Enum.TryParse<EHiddenTag>(rawHidden, ignoreCase: true, out var parsedHidden))
                expectedHidden.Add(parsedHidden);
        }
        if (!entry.HiddenTags.SetEquals(expectedHidden))
        {
            entry.HiddenTags.Clear();
            foreach (var ht in expectedHidden)
                entry.HiddenTags.Add(ht);
        }
    }
}
