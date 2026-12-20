using System.Collections.Frozen;
using BazaarCore.Models;

namespace BazaarCore.Data;

/// <summary>S21+ 官方 GameData.db day_hours 表行结构（按遭遇集与天数定义每小时可选遭遇卡池）。</summary>
public sealed record DayHourPoolEntry(
    string Id,
    string SetId,
    int Day,
    IReadOnlyList<string> CardIds);

/// <summary>
/// 内存中已索引的只读全量游戏数据库，供战斗、构筑与大厅逻辑毫秒级检索；
/// 提供多维只读索引（ItemsByHero / SkillsByHero / LevelUpsByLevel / AlwaysSpawnable*）以及不可变 Mod Overlay 合并副本能力。
/// </summary>
public sealed class GameDataRepository
{
    public string SourceZipPath { get; }
    public string? SourceDataPath { get; }
    public ILocalizationStore? Localization { get; }
    public GameModeData GameMode { get; }
    public IReadOnlyDictionary<string, CardTemplate> CardsById { get; }
    public IReadOnlyDictionary<string, MonsterTemplate> MonstersById { get; }
    public IReadOnlyDictionary<int, LevelUpTemplate> LevelUps { get; }
    /// <summary>按等级索引的升级表只读视图（Wave 2/3 契约别名）。</summary>
    public IReadOnlyDictionary<int, LevelUpTemplate> LevelUpsByLevel => LevelUps;
    /// <summary>旧版关键词只读兼容视图（仅含 Keyword 非空的 62 条词条）。</summary>
    public IReadOnlyDictionary<string, string> TooltipGlossary { get; }
    /// <summary>tooltips 整表 136 条 TTooltipSymbol 完整只读索引。</summary>
    public IReadOnlyDictionary<string, TooltipSymbolTemplate> TooltipSymbolsById { get; }
    /// <summary>challenges 整表 80 条每日/每周挑战完整只读索引（Trigger 已预编译）。</summary>
    public IReadOnlyDictionary<string, ChallengeTemplate> ChallengesById { get; }
    /// <summary>全部 IsActive=true 的每日挑战列表（33 条）。</summary>
    public IReadOnlyList<ChallengeTemplate> ActiveDailyChallenges { get; }
    /// <summary>全部 IsActive=true 的每周挑战列表（17 条）。</summary>
    public IReadOnlyList<ChallengeTemplate> ActiveWeeklyChallenges { get; }
    /// <summary>collectibles 整表 1,644 条藏品完整只读索引（含 Rarity/IsFoundInChests/InStore/SeasonId）。</summary>
    public IReadOnlyDictionary<string, CollectibleTemplate> CollectiblesById { get; }
    /// <summary>seasons 整表 21+ 个赛季完整只读索引（Id 1..22+）。</summary>
    public IReadOnlyDictionary<int, SeasonTemplate> SeasonsById { get; }
    /// <summary>S21+ 官方 day_hours 表按 Id 索引的只读每小时遭遇卡池（S20 库自动为空）。</summary>
    public IReadOnlyDictionary<string, DayHourPoolEntry> DayHoursById { get; }
    /// <summary>S21+ 官方 day_hours 表按 (SetId, Day) 分桶的只读索引。</summary>
    public IReadOnlyDictionary<(string SetId, int Day), IReadOnlyList<DayHourPoolEntry>> DayHoursBySetAndDay { get; }
    public IReadOnlySet<string> ObservedRuleTypes { get; }
    public IReadOnlySet<string> UnknownRuleTypes { get; }

    public IReadOnlyList<CardTemplate> AllItems { get; }
    public IReadOnlyList<CardTemplate> AllSkills { get; }
    public IReadOnlyList<CardTemplate> AllEncounters { get; }
    public IReadOnlyList<CardTemplate> AllCombatEncounters { get; }
    public IReadOnlyList<CardTemplate> AllPedestals { get; }
    /// <summary>按 Id 升序预索引的全部 PlayerEffect 系统卡，消除局外注入全库扫描与排序开销。</summary>
    public IReadOnlyList<CardTemplate> PlayerEffects { get; }
    public IReadOnlyList<CardTemplate> AlwaysSpawnableAll { get; }
    public IReadOnlyList<CardTemplate> AlwaysSpawnableItemsAndSkills { get; }
    public IReadOnlyList<CardTemplate> AlwaysSpawnableItems { get; }
    public IReadOnlyList<CardTemplate> AlwaysSpawnableSkills { get; }
    public IReadOnlyList<CardTemplate> AlwaysSpawnableEvents { get; }
    public IReadOnlyList<CardTemplate> AlwaysSpawnableCombats { get; }
    public IReadOnlyList<CardTemplate> AlwaysSpawnablePedestals { get; }

    /// <summary>按英雄分桶的 Always 物品只读索引（毫秒级无锁检索，供 Wave 3 CardPool 复用）。</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<CardTemplate>> ItemsByHero { get; }

    /// <summary>按英雄分桶的 Always 技能只读索引。</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<CardTemplate>> SkillsByHero { get; }

    /// <summary>按卡牌 Type 分桶的只读索引。</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<CardTemplate>> CardsByType { get; }

    private readonly FrozenDictionary<string, CardTemplate> _startRunByHero;

    /// <summary>磁盘官方词库对 Always 物品的最低健康命中率；低于该值自动关闭中文白名单过滤以防错配库误杀全池。</summary>
    public const double MinimumHealthyOfficialZhItemCoverage = 0.50;

    private readonly bool _hasHealthyLocalizationForFilter;
    public int OfficialBaseLocalizationEntryCount { get; }
    public int OverlayLocalizationEntryCount { get; }
    public double? OfficialZhAlwaysItemCoverage { get; }
    public string? LocalizationWhitelistDisabledReason { get; }

    public GameDataRepository(
        string sourceZipPath,
        GameModeData gameMode,
        Dictionary<string, CardTemplate> cards,
        Dictionary<string, MonsterTemplate> monsters,
        Dictionary<int, LevelUpTemplate> levelUps,
        Dictionary<string, string> tooltips,
        HashSet<string> observedRuleTypes,
        HashSet<string> unknownRuleTypes,
        ILocalizationStore? localization = null,
        string? sourceDataPath = null,
        Dictionary<string, ChallengeTemplate>? challenges = null,
        Dictionary<string, CollectibleTemplate>? collectibles = null,
        Dictionary<int, SeasonTemplate>? seasons = null,
        Dictionary<string, TooltipSymbolTemplate>? tooltipSymbols = null,
        Dictionary<string, DayHourPoolEntry>? dayHours = null)
    {
        SourceZipPath = sourceZipPath;
        SourceDataPath = string.IsNullOrEmpty(sourceDataPath) ? sourceZipPath : sourceDataPath;
        Localization = localization;
        GameMode = gameMode;
        ApplyOfficialHeroEligibilityPatches(cards);
        CardsById = cards;
        MonstersById = monsters;
        LevelUps = levelUps;

        var symbolMap = tooltipSymbols ?? new Dictionary<string, TooltipSymbolTemplate>(StringComparer.OrdinalIgnoreCase);
        TooltipSymbolsById = symbolMap;
        if (tooltips.Count == 0 && symbolMap.Count > 0)
        {
            var projected = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in symbolMap)
            {
                if (!string.IsNullOrEmpty(kv.Value.Keyword))
                    projected[kv.Key] = kv.Value.Keyword;
            }
            TooltipGlossary = projected;
        }
        else
        {
            TooltipGlossary = tooltips;
        }

        var challengeMap = challenges ?? new Dictionary<string, ChallengeTemplate>(StringComparer.OrdinalIgnoreCase);
        ChallengesById = challengeMap;
        var activeDaily = new List<ChallengeTemplate>();
        var activeWeekly = new List<ChallengeTemplate>();
        foreach (var ch in challengeMap.Values)
        {
            if (ch == null || !ch.IsActive) continue;
            if (ch.IsDaily) activeDaily.Add(ch);
            else if (ch.IsWeekly) activeWeekly.Add(ch);
        }
        ActiveDailyChallenges = activeDaily;
        ActiveWeeklyChallenges = activeWeekly;

        CollectiblesById = collectibles ?? new Dictionary<string, CollectibleTemplate>(StringComparer.OrdinalIgnoreCase);
        SeasonsById = seasons ?? new Dictionary<int, SeasonTemplate>();
        var dayHourMap = dayHours ?? new Dictionary<string, DayHourPoolEntry>(StringComparer.OrdinalIgnoreCase);
        DayHoursById = dayHourMap;
        var dayHoursGrouped = new Dictionary<(string SetId, int Day), List<DayHourPoolEntry>>();
        foreach (var dh in dayHourMap.Values)
        {
            var key = (dh.SetId.ToLowerInvariant(), dh.Day);
            if (!dayHoursGrouped.TryGetValue(key, out var bucket))
            {
                bucket = new List<DayHourPoolEntry>();
                dayHoursGrouped[key] = bucket;
            }
            bucket.Add(dh);
        }
        DayHoursBySetAndDay = dayHoursGrouped.ToDictionary(
            kv => kv.Key,
            kv => (IReadOnlyList<DayHourPoolEntry>)kv.Value);

        ObservedRuleTypes = observedRuleTypes;
        UnknownRuleTypes = unknownRuleTypes;

        var allItems = new List<CardTemplate>(1600);
        var allSkills = new List<CardTemplate>(640);
        var allEncounters = new List<CardTemplate>(1400);
        var allCombats = new List<CardTemplate>(200);
        var allPedestals = new List<CardTemplate>(64);
        var playerEffects = new List<CardTemplate>(16);
        var alwaysAll = new List<CardTemplate>(2200);
        var alwaysItemsAndSkills = new List<CardTemplate>(1800);
        var alwaysItems = new List<CardTemplate>(1300);
        var alwaysSkills = new List<CardTemplate>(550);
        var alwaysEvents = new List<CardTemplate>(256);
        var alwaysCombats = new List<CardTemplate>(160);
        var alwaysPedestals = new List<CardTemplate>(48);

        var startRunMap = new Dictionary<string, CardTemplate>(StringComparer.OrdinalIgnoreCase);
        var itemsByHeroMut = new Dictionary<string, List<CardTemplate>>(StringComparer.OrdinalIgnoreCase);
        var skillsByHeroMut = new Dictionary<string, List<CardTemplate>>(StringComparer.OrdinalIgnoreCase);
        var cardsByTypeMut = new Dictionary<string, List<CardTemplate>>(StringComparer.OrdinalIgnoreCase);

        foreach (var card in cards.Values)
        {
            if (!cardsByTypeMut.TryGetValue(card.Type, out var typeBucket))
            {
                typeBucket = new List<CardTemplate>();
                cardsByTypeMut[card.Type] = typeBucket;
            }
            typeBucket.Add(card);

            bool isAlways = string.Equals(card.SpawningEligibility, "Always", StringComparison.Ordinal);
            if (isAlways)
                alwaysAll.Add(card);

            if (card.Type == "Item")
            {
                allItems.Add(card);
                if (isAlways)
                {
                    alwaysItems.Add(card);
                    alwaysItemsAndSkills.Add(card);
                    for (int i = 0; i < card.Heroes.Count; i++)
                    {
                        var h = card.Heroes[i];
                        if (!itemsByHeroMut.TryGetValue(h, out var list))
                        {
                            list = new List<CardTemplate>();
                            itemsByHeroMut[h] = list;
                        }
                        list.Add(card);
                    }
                }
            }
            else if (card.Type == "Skill")
            {
                allSkills.Add(card);
                if (isAlways)
                {
                    alwaysSkills.Add(card);
                    alwaysItemsAndSkills.Add(card);
                    for (int i = 0; i < card.Heroes.Count; i++)
                    {
                        var h = card.Heroes[i];
                        if (!skillsByHeroMut.TryGetValue(h, out var list))
                        {
                            list = new List<CardTemplate>();
                            skillsByHeroMut[h] = list;
                        }
                        list.Add(card);
                    }
                }
            }
            else if (string.Equals(card.Type, "PlayerEffect", StringComparison.OrdinalIgnoreCase))
            {
                playerEffects.Add(card);
            }
            else if (card.Type.Contains("Encounter", StringComparison.Ordinal))
            {
                allEncounters.Add(card);
                if (card.Type == "CombatEncounter")
                {
                    allCombats.Add(card);
                    if (isAlways && card.CombatantType?.MonsterTemplateId != null)
                        alwaysCombats.Add(card);
                }
                else if (card.Type == "PedestalEncounter")
                {
                    allPedestals.Add(card);
                    if (isAlways)
                        alwaysPedestals.Add(card);
                }
                else if (card.Type == "EventEncounter")
                {
                    if (isAlways && !card.InternalName.Contains("DEFUNCT", StringComparison.OrdinalIgnoreCase))
                        alwaysEvents.Add(card);
                    if (card.InternalName.Contains("Start Run", StringComparison.OrdinalIgnoreCase))
                    {
                        for (int i = 0; i < card.Heroes.Count; i++)
                        {
                            var h = card.Heroes[i];
                            if (!startRunMap.ContainsKey(h))
                                startRunMap[h] = card;
                        }
                    }
                }
            }
        }

        playerEffects.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Id, b.Id));
        AllItems = allItems;
        AllSkills = allSkills;
        AllEncounters = allEncounters;
        AllCombatEncounters = allCombats;
        AllPedestals = allPedestals;
        PlayerEffects = playerEffects;
        AlwaysSpawnableAll = alwaysAll;
        AlwaysSpawnableItemsAndSkills = alwaysItemsAndSkills;
        AlwaysSpawnableItems = alwaysItems;
        AlwaysSpawnableSkills = alwaysSkills;
        AlwaysSpawnableEvents = alwaysEvents;
        AlwaysSpawnableCombats = alwaysCombats;
        AlwaysSpawnablePedestals = alwaysPedestals;

        _startRunByHero = startRunMap.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
        ItemsByHero = itemsByHeroMut.ToFrozenDictionary(
            kv => kv.Key,
            kv => (IReadOnlyList<CardTemplate>)kv.Value,
            StringComparer.OrdinalIgnoreCase);
        SkillsByHero = skillsByHeroMut.ToFrozenDictionary(
            kv => kv.Key,
            kv => (IReadOnlyList<CardTemplate>)kv.Value,
            StringComparer.OrdinalIgnoreCase);
        CardsByType = cardsByTypeMut.ToFrozenDictionary(
            kv => kv.Key,
            kv => (IReadOnlyList<CardTemplate>)kv.Value,
            StringComparer.OrdinalIgnoreCase);

        OfficialBaseLocalizationEntryCount = localization?.OfficialBaseEntryCount ?? 0;
        OverlayLocalizationEntryCount = localization?.OverlayEntryCount ?? 0;

        if (localization == null)
        {
            _hasHealthyLocalizationForFilter = false;
            LocalizationWhitelistDisabledReason = "localization-null";
        }
        else if (!localization.HasOfficialBaseLoaded)
        {
            _hasHealthyLocalizationForFilter = false;
            LocalizationWhitelistDisabledReason = OfficialBaseLocalizationEntryCount == 0
                ? $"missing-official-zh-bytes (officialBase=0, overlay={OverlayLocalizationEntryCount})"
                : $"below-healthy-baseline (officialBase={OfficialBaseLocalizationEntryCount}, overlay={OverlayLocalizationEntryCount})";
            if (OverlayLocalizationEntryCount > 0 || localization.IsFileBackedOfficialBase)
            {
                Console.WriteLine(
                    $"[GameDataRepository][WARN] 未加载健康官方 zh-CN.bytes（officialBase={OfficialBaseLocalizationEntryCount}, overlay={OverlayLocalizationEntryCount}），已自动关闭中文标题白名单过滤，避免补缺型 custom_zh_overlay.json 误杀原版事件与物品池；外挂中文展示仍正常生效。");
            }
        }
        else if (localization.IsFileBackedOfficialBase && alwaysItems.Count >= 50)
        {
            int matchedAlwaysItems = 0;
            for (int i = 0; i < alwaysItems.Count; i++)
            {
                if (localization.HasOfficialTitle(alwaysItems[i]))
                    matchedAlwaysItems++;
            }
            double coverage = (double)matchedAlwaysItems / alwaysItems.Count;
            OfficialZhAlwaysItemCoverage = coverage;
            if (coverage < MinimumHealthyOfficialZhItemCoverage)
            {
                _hasHealthyLocalizationForFilter = false;
                LocalizationWhitelistDisabledReason =
                    $"low-zh-coverage ({matchedAlwaysItems}/{alwaysItems.Count} = {coverage:P1} < {MinimumHealthyOfficialZhItemCoverage:P0})";
                Console.WriteLine(
                    $"[GameDataRepository][WARN] 检测到官方 zh-CN.bytes 与当前 GameData.db 翻译严重失配（officialBase={OfficialBaseLocalizationEntryCount}, overlay={OverlayLocalizationEntryCount}, Always 物品命中率={matchedAlwaysItems}/{alwaysItems.Count} = {coverage:P1}），已自动关闭中文标题白名单过滤以防止事件/商店空池！");
            }
            else
            {
                _hasHealthyLocalizationForFilter = true;
            }
        }
        else
        {
            _hasHealthyLocalizationForFilter = true;
        }
    }

    /// <summary>
    /// 官服 Patch 20.2 英雄升级资格幂等补齐（LU-02 / LU-03）：
    /// 1) Lv3 Bronze item (1453be13) / Bronze Loot (146907bc) 前置条件放行了 Karnok 但旧 DB 卡牌 Heroes 遗漏 Karnok；
    /// 2) Patch 20.2 Hotfix (2026-11-20) 为暴击训练师 Vermir (Level Up) (922b9031) 补入 Stelle。
    /// 幂等去重，未来 DB 升级自带后自动无操作。
    /// </summary>
    private static void ApplyOfficialHeroEligibilityPatches(Dictionary<string, CardTemplate> cards)
    {
        EnsureHeroTag(cards, "1453be13-1d81-45ea-82a5-7d1ef35ec78b", HeroNames.Karnok); // Bronze item (Level Up)
        EnsureHeroTag(cards, "146907bc-135e-4d54-bf13-f530605ee673", HeroNames.Karnok); // Bronze Loot (Level Up)
        EnsureHeroTag(cards, "922b9031-c859-479c-95c4-18234a366c63", HeroNames.Stelle); // Vermir (Level Up)
    }

    private static void EnsureHeroTag(Dictionary<string, CardTemplate> cards, string cardId, string heroName)
    {
        if (!cards.TryGetValue(cardId, out var tpl) || tpl == null)
            return;
        tpl.Heroes ??= new List<string>();
        for (int i = 0; i < tpl.Heroes.Count; i++)
        {
            if (string.Equals(tpl.Heroes[i], heroName, StringComparison.OrdinalIgnoreCase))
                return;
        }
        tpl.Heroes.Add(heroName);
    }

    /// <summary>
    /// 基于当前只读仓库创建一个叠加自定义卡牌、野怪与本地化存储的新不可变副本（绝不修改原仓库，支持 Mod 热重载与回滚）。
    /// </summary>
    public GameDataRepository CreateWithOverlay(
        IEnumerable<CardTemplate>? additionalCards = null,
        IEnumerable<MonsterTemplate>? additionalMonsters = null,
        ILocalizationStore? localizationOverride = null,
        GameModeData? gameModeOverride = null)
    {
        var mergedCards = new Dictionary<string, CardTemplate>(CardsById, StringComparer.OrdinalIgnoreCase);
        if (additionalCards != null)
        {
            foreach (var card in additionalCards)
            {
                if (card == null || string.IsNullOrWhiteSpace(card.Id)) continue;
                GameDatabaseLoader.PrecompileCardTemplateRules(card);
                mergedCards[card.Id] = card;
            }
        }

        var mergedMonsters = new Dictionary<string, MonsterTemplate>(MonstersById, StringComparer.OrdinalIgnoreCase);
        if (additionalMonsters != null)
        {
            foreach (var m in additionalMonsters)
            {
                if (m == null || string.IsNullOrWhiteSpace(m.Id)) continue;
                mergedMonsters[m.Id] = m;
            }
        }

        return new GameDataRepository(
            SourceZipPath,
            gameModeOverride ?? GameMode,
            mergedCards,
            mergedMonsters,
            new Dictionary<int, LevelUpTemplate>(LevelUps),
            new Dictionary<string, string>(TooltipGlossary, StringComparer.OrdinalIgnoreCase),
            new HashSet<string>(ObservedRuleTypes, StringComparer.Ordinal),
            new HashSet<string>(UnknownRuleTypes, StringComparer.Ordinal),
            localizationOverride ?? Localization,
            SourceDataPath,
            new Dictionary<string, ChallengeTemplate>(ChallengesById, StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, CollectibleTemplate>(CollectiblesById, StringComparer.OrdinalIgnoreCase),
            new Dictionary<int, SeasonTemplate>(SeasonsById),
            new Dictionary<string, TooltipSymbolTemplate>(TooltipSymbolsById, StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, DayHourPoolEntry>(DayHoursById, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 当前仓库是否已加载健康且可用于白名单过滤的官方中文翻译词库（zh-CN.bytes）；
    /// 仅加载补缺型 custom_zh_overlay.json / Mod 词典、或磁盘官库条数/命中率异常时一律返回 false，绝不误杀原版卡池。
    /// </summary>
    public bool HasLocalizationLoaded => _hasHealthyLocalizationForFilter;

    /// <summary>判断指定卡牌模板是否拥有官方简体中文标题。</summary>
    public bool HasOfficialZhTitle(CardTemplate card) => Localization?.HasOfficialTitle(card) ?? false;

    /// <summary>判断指定卡牌模板是否拥有官方简体中文标题（语义同 HasOfficialZhTitle，便于跨模块统一调用）。</summary>
    public bool HasZhTranslation(CardTemplate? card)
        => card != null && (Localization?.HasOfficialTitle(card) ?? false);

    /// <summary>按模板 ID 判断卡牌是否拥有官方简体中文标题。</summary>
    public bool HasZhTranslation(string? cardId)
        => HasZhTranslation(GetCard(cardId));

    /// <summary>判断卡牌模板是否处于游戏模式全局排除集（GameMode.ExclusionSet）中。</summary>
    public bool IsExcluded(string? cardId)
        => !string.IsNullOrWhiteSpace(cardId)
           && GameMode.ExclusionSet != null
           && GameMode.ExclusionSet.Contains(cardId);

    /// <summary>判断是否为单元测试构造的纯内存合成模板（缺少真实本地化键且非 [DEBUG] 卡）。</summary>
    public static bool IsSyntheticTestTemplate(CardTemplate card)
        => card.Localization == null
           && string.IsNullOrEmpty(card.TranslationKey)
           && !card.InternalName.Contains("[DEBUG]", StringComparison.OrdinalIgnoreCase);

    /// <summary>获取卡牌的本地化标题；若未加载词库则回退为模板自带显示标题。</summary>
    public string GetLocalizedTitle(CardTemplate card) => Localization?.GetLocalizedTitle(card) ?? card.DisplayTitle;

    public CardTemplate? GetCard(string? id)
        => string.IsNullOrEmpty(id) ? null : (CardsById.TryGetValue(id, out var card) ? card : null);

    public MonsterTemplate? GetMonster(string? id)
        => string.IsNullOrEmpty(id) ? null : (MonstersById.TryGetValue(id, out var m) ? m : null);

    public ChallengeTemplate? GetChallenge(string? id)
        => string.IsNullOrEmpty(id) ? null : (ChallengesById.TryGetValue(id, out var c) ? c : null);

    public CollectibleTemplate? GetCollectible(string? id)
        => string.IsNullOrEmpty(id) ? null : (CollectiblesById.TryGetValue(id, out var c) ? c : null);

    public SeasonTemplate? GetSeason(int id)
        => SeasonsById.TryGetValue(id, out var s) ? s : null;

    public TooltipSymbolTemplate? GetTooltipSymbol(string? id)
        => string.IsNullOrEmpty(id) ? null : (TooltipSymbolsById.TryGetValue(id, out var t) ? t : null);

    public CardTemplate? GetStartRunEncounter(string hero)
        => _startRunByHero.TryGetValue(hero, out var card) ? card : null;

    public IReadOnlyList<CardTemplate> GetSpawnableItemsForHero(string hero, bool includeCommon = true)
    {
        if (!includeCommon)
            return ItemsByHero.TryGetValue(hero, out var onlyHero) ? onlyHero : [];

        var result = new List<CardTemplate>();
        if (ItemsByHero.TryGetValue(hero, out var heroItems))
            result.AddRange(heroItems);
        if (ItemsByHero.TryGetValue(HeroNames.Common, out var commonItems))
            result.AddRange(commonItems);
        return result;
    }

    public IReadOnlyList<CardTemplate> GetSpawnableSkillsForHero(string hero, bool includeCommon = true)
    {
        if (!includeCommon)
            return SkillsByHero.TryGetValue(hero, out var onlyHero) ? onlyHero : [];

        var result = new List<CardTemplate>();
        if (SkillsByHero.TryGetValue(hero, out var heroSkills))
            result.AddRange(heroSkills);
        if (SkillsByHero.TryGetValue(HeroNames.Common, out var commonSkills))
            result.AddRange(commonSkills);
        return result;
    }
}
