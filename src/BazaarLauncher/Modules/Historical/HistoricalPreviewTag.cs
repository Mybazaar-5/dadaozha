using System;
using System.Runtime.CompilerServices;

namespace BazaarLauncher.Modules.Historical;

/// <summary>
/// 历史图鉴预览专用隔离标记（挂载于合成 Card / CardTooltipData / TCardBase 等预览对象）。
/// 供 LocalizationOverlayModule、CustomContentVisualModule、CardQuestsData 与 LegendCacheKey 做 O(1) 直通隔离，
/// 确保历史预览文本、属性、附魔与任务与当前局 20.3 覆盖层 100% 物理隔离。
/// </summary>
public sealed class HistoricalPreviewTag
{
    public string TemplateId { get; }
    public string StateKey { get; }
    public string VersionTag { get; }
    public int HistoryVersionHash { get; }
    public bool ClearQuests { get; }

    public HistoricalPreviewTag(
        string templateId = "",
        string stateKey = "",
        string versionTag = "",
        bool clearQuests = false)
    {
        TemplateId = templateId ?? string.Empty;
        StateKey = stateKey ?? string.Empty;
        VersionTag = versionTag ?? string.Empty;
        ClearQuests = clearQuests;
        HistoryVersionHash = ComputeStableHash(TemplateId, StateKey, VersionTag);
    }

    private static int ComputeStableHash(string templateId, string stateKey, string versionTag)
    {
        unchecked
        {
            int h = 17;
            h = (h * 31) + StringComparer.Ordinal.GetHashCode(templateId ?? string.Empty);
            h = (h * 31) + StringComparer.Ordinal.GetHashCode(stateKey ?? string.Empty);
            h = (h * 31) + StringComparer.Ordinal.GetHashCode(versionTag ?? string.Empty);
            return h == 0 ? 1 : h;
        }
    }
}

/// <summary>
/// 基于 ConditionalWeakTable 的零泄漏弱引用注册表，用于 O(1) 判定对象是否属于历史图鉴预览实例。
/// </summary>
public static class HistoricalPreviewRegistry
{
    private static readonly ConditionalWeakTable<object, HistoricalPreviewTag> s_tags = new();

    public static void Mark(object target, HistoricalPreviewTag tag)
    {
        if (target == null) return;
        s_tags.AddOrUpdate(target, tag ?? new HistoricalPreviewTag());
    }

    public static void Mark(
        object target,
        string templateId,
        string stateKey = "",
        string versionTag = "",
        bool clearQuests = false)
    {
        if (target == null) return;
        s_tags.AddOrUpdate(target, new HistoricalPreviewTag(templateId, stateKey, versionTag, clearQuests));
    }

    public static void Unmark(object target)
    {
        if (target == null) return;
        s_tags.Remove(target);
    }

    public static bool TryGet(object target, out HistoricalPreviewTag tag)
    {
        if (target == null)
        {
            tag = null;
            return false;
        }
        return s_tags.TryGetValue(target, out tag);
    }

    public static bool IsMarked(object target)
    {
        return target != null && s_tags.TryGetValue(target, out _);
    }
}
