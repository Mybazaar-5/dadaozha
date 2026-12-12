using System.Collections.Frozen;

namespace BazaarCore.Models;

/// <summary>
/// 统一标签与衍生属性状态双轨契约中枢（Layer 1 唯一权威边界）：
/// 1. 严格界定官方客户端协议 <c>ECardTag</c> 的 30 个正式可见卡牌类型标签；
/// 2. 将 <c>Tiny</c> 等原版由属性层（<c>ECardAttributeType.Tiny</c>）承载的缩格/衍生状态与可见类型标签彻底解耦，
///    防止属性变更污染 <c>ExtraTags</c> / <c>DayTags</c> / <c>HourTags</c> / <c>CombatTags</c> / <c>AuraTags</c>，
///    并从源头阻断跨卡复制/继承/融合/快照序列化将内部状态误当作可见标签传染给其他卡牌。
/// </summary>
public static class CardTagContract
{
    /// <summary>官方 BazaarGameShared.Domain.Core.Types.ECardTag 全部 30 个合法可见类型标签（大小写不敏感）。</summary>
    public static FrozenSet<string> OfficialVisibleCardTags { get; } = new[]
    {
        "Weapon", "Property", "Food", "Potion", "Tool", "Vehicle", "Aquatic", "Friend",
        "Core", "Unsellable", "Unstashable", "Merchant", "Event", "Combat", "Loot", "Ray",
        "Dinosaur", "Apparel", "Toy", "Tech", "Dragon", "Ingredient", "Relic", "Reagent",
        "Map", "Key", "Drone", "Sigil", "Trap", "Instrument"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>判断给定字符串是否属于官方 30 个可见 ECardTag（自动剔除 Tiny 等属性衍生状态与隐藏效果标签）。</summary>
    public static bool IsOfficialVisibleCardTag(string? tag)
        => !string.IsNullOrWhiteSpace(tag) && OfficialVisibleCardTags.Contains(tag.Trim());

    /// <summary>判断给定字符串是否为必须由属性层承载、严禁落入持久/临时可见标签集合（*Tags）的缩格衍生状态。</summary>
    public static bool IsAttributeBackedStatePseudoTag(string? tag)
        => !string.IsNullOrWhiteSpace(tag)
           && string.Equals(tag.Trim(), "Tiny", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Layer 1 黑匣子异常计数挂点：校验并放行官方可见标签；若拦截到非法/属性伪标签则记一次 IllegalTagBlocked。
    /// </summary>
    public static bool TryAcceptVisibleTag(string? tag)
    {
        if (IsOfficialVisibleCardTag(tag))
            return true;
        if (!string.IsNullOrWhiteSpace(tag))
            BazaarCore.Combat.CoreAnomalyCounters.RecordIllegalTagBlocked();
        return false;
    }
}
