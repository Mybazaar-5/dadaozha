using BazaarCore.Models;

namespace BazaarCore.Data;

/// <summary>
/// 本地化词库存储接口，提供按哈希键与卡牌模板查询官方中文文本的能力。
/// </summary>
public interface ILocalizationStore
{
    /// <summary>已加载的本地化词条总数（含官方底库与外挂/Mod 叠加层）。</summary>
    int EntryCount { get; }

    /// <summary>官方主词库（zh-CN.bytes）实际加载的词条数（不含外挂 custom_zh_overlay.json 与 Mod 词典）。</summary>
    int OfficialBaseEntryCount => EntryCount;

    /// <summary>外挂补缺词典（custom_zh_overlay.json）与 Mod 词典叠加的词条数。</summary>
    int OverlayEntryCount => 0;

    /// <summary>官方主词库是否真正加载且达到健康基线（仅此为 true 时才允许启用官方中文标题白名单过滤）。</summary>
    bool HasOfficialBaseLoaded => OfficialBaseEntryCount > 0;

    /// <summary>官方主词库是否来自磁盘文件（zh-CN.bytes），用于区分实机磁盘词库与单元测试内存微型词库。</summary>
    bool IsFileBackedOfficialBase => false;

    /// <summary>官方主词库原始数据源路径（未加载官库时为 null，绝不误返回外挂 overlay 路径）。</summary>
    string? OfficialBaseSourcePath => SourcePath;

    /// <summary>词库数据源路径。</summary>
    string? SourcePath { get; }

    /// <summary>按翻译哈希键尝试获取本地化文本。</summary>
    bool TryGetText(string? hashKey, out string text);

    /// <summary>判断卡牌模板是否具有官方本地化标题。</summary>
    bool HasOfficialTitle(CardTemplate card);

    /// <summary>获取卡牌模板的本地化标题。</summary>
    string GetLocalizedTitle(CardTemplate card);

    /// <summary>获取本地化文本对象的译文；若无译文则返回原始文本或空。</summary>
    string? GetLocalizedText(LocalizedText? localized);
}
