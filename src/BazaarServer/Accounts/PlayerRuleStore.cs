using System.Collections.Concurrent;
using System.Text.Json;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarServer.Mods;
using BazaarServer.Storage;

namespace BazaarServer.Accounts;

/// <summary>
/// 玩家自定义规则内存缓存与 SQLite 持久化存储。
/// 使用 ConcurrentDictionary + 按账号条带锁保证 100-CCU 并发读写安全。
/// </summary>
public sealed class PlayerRuleStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
    };

    private readonly Persistence _persistence;
    private readonly ServerModHost? _modHost;
    private readonly ConcurrentDictionary<string, CustomRunRuleSet> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly object[] _stripeLocks = Enumerable.Range(0, 64).Select(_ => new object()).ToArray();

    public PlayerRuleStore(Persistence persistence, ServerModHost? modHost = null)
    {
        _persistence = persistence ?? throw new ArgumentNullException(nameof(persistence));
        _modHost = modHost;
    }

    public CustomRunRuleSet Get(Guid accountId) => Get(accountId.ToString("D"));

    /// <summary>获取账号归一化后的自定义规则（MonsterLootChooseOne 默认为 true）。</summary>
    public CustomRunRuleSet Get(string accountId)
    {
        string key = NormalizeKey(accountId);
        if (string.IsNullOrEmpty(key))
            return CreateDefaultRules();

        if (_cache.TryGetValue(key, out var cached))
            return NormalizeRules(cached);

        lock (GetStripeLock(key))
        {
            if (_cache.TryGetValue(key, out cached))
                return NormalizeRules(cached);

            string json = _persistence.LoadAccountCustomRules(key);
            var parsed = ParseOrDefault(json, out bool migratedFromLegacy);
            var loaded = NormalizeRules(parsed);
            if (migratedFromLegacy)
            {
                loaded.SchemaVersion = CustomRunRuleSet.CurrentSchemaVersion;
                try
                {
                    _persistence.SaveAccountCustomRules(key, JsonSerializer.Serialize(loaded, JsonOpts));
                }
                catch { }
            }
            _cache[key] = loaded;
            return NormalizeRules(loaded);
        }
    }

    public CustomRunRuleSet Set(Guid accountId, CustomRunRuleSet? rules)
        => Set(accountId.ToString("D"), rules);

    /// <summary>归一化、缓存并持久化保存账号自定义规则（显式写入 CurrentSchemaVersion，绝不误覆盖用户新设的 3 XP）。</summary>
    public CustomRunRuleSet Set(string accountId, CustomRunRuleSet? rules)
    {
        string key = NormalizeKey(accountId);
        if (string.IsNullOrEmpty(key))
            throw new ArgumentException("AccountId cannot be empty.", nameof(accountId));

        var normalized = NormalizeRules(rules);
        normalized.SchemaVersion = CustomRunRuleSet.CurrentSchemaVersion;
        string json = JsonSerializer.Serialize(normalized, JsonOpts);

        lock (GetStripeLock(key))
        {
            _persistence.SaveAccountCustomRules(key, json);
            _cache[key] = normalized;
        }

        return NormalizeRules(normalized);
    }

    private CustomRunRuleSet NormalizeRules(CustomRunRuleSet? rules)
    {
        var source = rules ?? CreateDefaultRules();
        if (_modHost == null)
            return source.CloneNormalized();

        var extra = _modHost.GetAllAvailableMutators(BazaarCore.Mods.RunContentSelection.FromRules(source))
            .ToDictionary(m => m.Id, StringComparer.OrdinalIgnoreCase);
        return source.CloneNormalized(extra, preserveUnregisteredMutators: false);
    }

    public CustomRunRuleSet Reset(Guid accountId) => Reset(accountId.ToString("D"));

    /// <summary>重置账号自定义规则为默认标准配置并返回。</summary>
    public CustomRunRuleSet Reset(string accountId)
        => Set(accountId, CreateDefaultRules());

    /// <summary>使指定账号的内存规则缓存失效（存档导入后立即从 SQLite 重新加载）。</summary>
    public void InvalidateCache(Guid accountId) => InvalidateCache(accountId.ToString("D"));

    /// <summary>使指定账号的内存规则缓存失效（存档导入后立即从 SQLite 重新加载）。</summary>
    public void InvalidateCache(string accountId)
    {
        string key = NormalizeKey(accountId);
        if (string.IsNullOrEmpty(key)) return;
        lock (GetStripeLock(key))
        {
            _cache.TryRemove(key, out _);
        }
    }

    private static CustomRunRuleSet CreateDefaultRules()
        => new() { SchemaVersion = CustomRunRuleSet.CurrentSchemaVersion };

    /// <summary>
    /// 供 PlayerRuleStore 加载与 Persistence Migration #8 共用的历史规则平滑迁移器：
    /// 仅对未携带 schemaVersion（&lt; CurrentSchemaVersion）的历史存档，当 StartingExperience == 3 且
    /// 属于 PureOfficial（除 StartingExperience 外其余强力参数均为官方默认）或 ExtremeRoguelike 时，
    /// 归正为 StartingExperience = 2 并升级 SchemaVersion = CurrentSchemaVersion；
    /// 对已携带 SchemaVersion &gt;= CurrentSchemaVersion 的配置绝不误覆盖。
    /// </summary>
    public static bool TryMigrateLegacyRuleSet(CustomRunRuleSet? rules)
    {
        if (rules == null || rules.SchemaVersion >= CustomRunRuleSet.CurrentSchemaVersion)
            return false;

        bool migrated = false;
        if (rules.StartingExperience == 3)
        {
            if (rules.PresetId == EGameModePreset.PureOfficial && IsStandardPowerExceptStartingExperience(rules))
            {
                rules.StartingExperience = GameDefaults.StartingExperience;
                migrated = true;
            }
            else if (rules.PresetId == EGameModePreset.ExtremeRoguelike)
            {
                rules.StartingExperience = GameDefaults.StartingExperience;
                migrated = true;
            }
        }

        rules.SchemaVersion = CustomRunRuleSet.CurrentSchemaVersion;
        return migrated;
    }

    /// <summary>
    /// 将历史 JSON 文本执行一次性 3→2 迁移（用于 SQLite Migration #8 批量回刷）；
    /// 若该行已是当前 schemaVersion 或无需修改则返回 false。
    /// </summary>
    public static bool TryMigrateLegacyRuleJson(string? rawJson, out string migratedJson)
    {
        migratedJson = rawJson ?? string.Empty;
        if (string.IsNullOrWhiteSpace(rawJson))
            return false;

        try
        {
            var parsed = JsonSerializer.Deserialize<CustomRunRuleSet>(rawJson, JsonOpts);
            if (parsed == null || parsed.SchemaVersion >= CustomRunRuleSet.CurrentSchemaVersion)
                return false;

            bool xpChanged = TryMigrateLegacyRuleSet(parsed);
            if (!xpChanged)
                return false;

            migratedJson = JsonSerializer.Serialize(parsed, JsonOpts);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsStandardPowerExceptStartingExperience(CustomRunRuleSet rules)
    {
        bool isStandardStats =
            rules.StartingGold == GameDefaults.StartingGold &&
            rules.StartingIncome == GameDefaults.StartingIncome &&
            rules.StartingPrestige == GameDefaults.StartingPrestige &&
            rules.StartingHealth == GameDefaults.StartingHealth &&
            Math.Abs(rules.ShopHighTierBonusPct) < 1e-6 &&
            Math.Abs(rules.ShopPriceMultiplier - 1.0) < 1e-6 &&
            rules.MonsterLootBonusChoices == 0 &&
            rules.MonsterLootTierBonus == 0 &&
            Math.Abs(rules.EnemyStatMultiplier - 1.0) < 1e-6 &&
            Math.Abs(rules.ArchetypeWeightMultiplier - 2.0) < 1e-6 &&
            Math.Abs(rules.ArchetypeMultiMatchCap - 3.0) < 1e-6 &&
            !rules.DisableFatesRevive;

        bool noPresetCards =
            (rules.StartingItems == null || rules.StartingItems.Count == 0) &&
            (rules.StartingSkills == null || rules.StartingSkills.Count == 0) &&
            (rules.StartingOfficialEventIds == null || rules.StartingOfficialEventIds.Count == 0) &&
            !rules.AllowMultiplePartnerPortals;

        bool noLootOrBanMods =
            (rules.BannedEncounterIds == null || rules.BannedEncounterIds.Count == 0) &&
            (rules.SelectedModIds == null || rules.SelectedModIds.Count == 0) &&
            (rules.HistoricalCardOverrides == null || rules.HistoricalCardOverrides.Count == 0);

        bool multipliersInStandardRange =
            rules.EncounterCategoryMultipliers == null ||
            rules.EncounterCategoryMultipliers.Values.All(v => v >= 0.8 && v <= 1.25);

        return isStandardStats && noPresetCards && noLootOrBanMods && multipliersInStandardRange;
    }

    private object GetStripeLock(string key)
    {
        int hash = StringComparer.OrdinalIgnoreCase.GetHashCode(key);
        return _stripeLocks[(hash & int.MaxValue) % _stripeLocks.Length];
    }

    private static string NormalizeKey(string accountId)
    {
        if (string.IsNullOrWhiteSpace(accountId)) return string.Empty;
        return Guid.TryParse(accountId, out var g) ? g.ToString("D") : accountId.Trim();
    }

    private static CustomRunRuleSet ParseOrDefault(string? json, out bool migratedFromLegacy)
    {
        migratedFromLegacy = false;
        if (string.IsNullOrWhiteSpace(json))
            return CreateDefaultRules();

        try
        {
            var parsed = JsonSerializer.Deserialize<CustomRunRuleSet>(json, JsonOpts);
            if (parsed == null)
                return CreateDefaultRules();

            if (parsed.SchemaVersion < CustomRunRuleSet.CurrentSchemaVersion)
            {
                migratedFromLegacy = TryMigrateLegacyRuleSet(parsed);
            }
            return parsed;
        }
        catch
        {
            return CreateDefaultRules();
        }
    }
}
