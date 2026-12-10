using BazaarCore.Models;
using Microsoft.Data.Sqlite;

namespace BazaarCore.Data;

/// <summary>
/// 官方简体中文翻译词库加载器：从 zh-CN.bytes 只读加载哈希词典并提供多级回退查词能力。
/// </summary>
public sealed class LocalizationLoader : ILocalizationStore
{
    /// <summary>
    /// 磁盘官方简体中文词库（zh-CN.bytes）健康词条数最低基线：
    /// 官方完整 zh-CN.bytes 约 9,200+ 条，外挂补缺词典 custom_zh_overlay.json 仅 ~957 条；
    /// 若磁盘文件低于此阈值则判定为残缺/错配词库，自动禁用会误杀原版池的中文标题白名单过滤。
    /// </summary>
    public const int HealthyOfficialEntryBaseline = 2000;

    private readonly Dictionary<string, string> _translations;

    /// <summary>空词库实例（当本地不存在 zh-CN.bytes 时使用）。</summary>
    public static LocalizationLoader Empty { get; } = new(null, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), loadedFromFile: false);

    /// <inheritdoc />
    public int EntryCount => _translations.Count;

    /// <inheritdoc />
    public int OfficialBaseEntryCount => _translations.Count;

    /// <inheritdoc />
    public int OverlayEntryCount => 0;

    /// <inheritdoc />
    public bool IsFileBackedOfficialBase { get; }

    /// <inheritdoc />
    public bool HasOfficialBaseLoaded
        => IsFileBackedOfficialBase
            ? _translations.Count >= HealthyOfficialEntryBaseline
            : _translations.Count > 0;

    /// <inheritdoc />
    public string? SourcePath { get; }

    /// <inheritdoc />
    public string? OfficialBaseSourcePath => SourcePath;

    public LocalizationLoader(string? sourcePath, Dictionary<string, string> translations)
        : this(sourcePath, translations, loadedFromFile: false)
    {
    }

    internal LocalizationLoader(string? sourcePath, Dictionary<string, string> translations, bool loadedFromFile)
    {
        SourcePath = sourcePath;
        _translations = translations ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        IsFileBackedOfficialBase = loadedFromFile;
    }

    /// <summary>
    /// 只读加载官方简体中文翻译库 zh-CN.bytes；若目标文件不存在则返回空词库且不抛出异常。
    /// </summary>
    public static LocalizationLoader Load(string? customPath = null)
    {
        var resolvedPath = SteamPathResolver.ResolveZhCnTranslationPath(customPath);
        if (string.IsNullOrWhiteSpace(resolvedPath) || !File.Exists(resolvedPath))
            return Empty;

        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var connStr = new SqliteConnectionStringBuilder
        {
            DataSource = resolvedPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString();

        using var conn = new SqliteConnection(connStr);
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT hash, text FROM translation";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (reader.IsDBNull(0) || reader.IsDBNull(1)) continue;
            var hash = reader.GetString(0);
            var text = reader.GetString(1);
            if (!string.IsNullOrWhiteSpace(hash) && !string.IsNullOrEmpty(text))
                dict[hash] = text;
        }

        if (dict.Count < HealthyOfficialEntryBaseline)
        {
            Console.WriteLine(
                $"[LocalizationLoader][WARN] 检测到 zh-CN.bytes 词条数异常偏低（{dict.Count} < 健康基线 {HealthyOfficialEntryBaseline}，路径：{resolvedPath}），将自动关闭中文标题白名单过滤以防止误杀原版卡池。");
        }

        return new LocalizationLoader(resolvedPath, dict, loadedFromFile: true);
    }

    /// <summary>
    /// 在官方 zh-CN.bytes 基础上叠加外挂 custom_zh_overlay.json，返回支持四层查词、热刷新与合并导出的 <see cref="OverlayLocalizationStore"/>。
    /// </summary>
    public static OverlayLocalizationStore LoadWithOverlay(
        string? customTranslationPath = null,
        string? customOverlayJsonPath = null,
        IEnumerable<LocalizationOverlayDocument>? modOverlays = null)
    {
        var official = Load(customTranslationPath);
        var overlayPath = SteamPathResolver.ResolveCustomZhOverlayPath(customOverlayJsonPath);
        return new OverlayLocalizationStore(official, overlayPath, initialFileOverlay: null, initialModOverlays: modOverlays);
    }

    /// <summary>导出官方词库只读键值视图（供合并与体检对比使用）。</summary>
    public IReadOnlyDictionary<string, string> ExportAllEntries() => _translations;

    /// <inheritdoc />
    public bool TryGetText(string? hashKey, out string text)
    {
        if (string.IsNullOrWhiteSpace(hashKey))
        {
            text = string.Empty;
            return false;
        }

        if (_translations.TryGetValue(hashKey, out var found) && !string.IsNullOrEmpty(found))
        {
            text = found;
            return true;
        }

        text = string.Empty;
        return false;
    }

    /// <inheritdoc />
    public bool HasOfficialTitle(CardTemplate card)
    {
        if (card == null) return false;
        var titleKey = card.Localization?.Title?.Key;
        if (TryGetText(titleKey, out var titleText) && !string.IsNullOrWhiteSpace(titleText))
            return true;
        if (!string.IsNullOrEmpty(card.DisplayTitle) &&
            TryGetText(OverlayLocalizationStore.ComputeOfficialMd5Hash(card.DisplayTitle), out var md5Text) &&
            !string.IsNullOrWhiteSpace(md5Text))
            return true;
        if (string.IsNullOrWhiteSpace(titleKey) && TryGetText(card.TranslationKey, out var fallbackText) && !string.IsNullOrWhiteSpace(fallbackText))
            return true;
        return false;
    }

    /// <inheritdoc />
    public string GetLocalizedTitle(CardTemplate card)
    {
        if (card == null) return string.Empty;
        var titleKey = card.Localization?.Title?.Key;
        if (TryGetText(titleKey, out var titleText) && !string.IsNullOrWhiteSpace(titleText))
            return titleText;
        var rawTitle = card.DisplayTitle;
        if (!string.IsNullOrEmpty(rawTitle) &&
            TryGetText(OverlayLocalizationStore.ComputeOfficialMd5Hash(rawTitle), out var md5Text) &&
            !string.IsNullOrWhiteSpace(md5Text))
            return md5Text;
        if (string.IsNullOrWhiteSpace(titleKey) && TryGetText(card.TranslationKey, out var fallbackText) && !string.IsNullOrWhiteSpace(fallbackText))
            return fallbackText;
        return rawTitle;
    }

    /// <inheritdoc />
    public string? GetLocalizedText(LocalizedText? localized)
    {
        if (localized == null) return null;
        if (TryGetText(localized.Key, out var translated) && !string.IsNullOrWhiteSpace(translated))
            return translated;
        return localized.Text;
    }
}
