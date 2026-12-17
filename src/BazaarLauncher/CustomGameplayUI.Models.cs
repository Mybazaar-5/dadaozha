using System;
using System.Collections.Generic;
using Newtonsoft.Json;

namespace BazaarLauncher;

/// <summary>对手模式既接受字符串（"Random" / "FixedLineup"）也接受数字（0 / 1），服务端换序列化方式也不会解析失败。</summary>
internal sealed class GhostOpponentModeJsonConverter : JsonConverter
{
    public override bool CanConvert(Type objectType) => objectType == typeof(string);

    public override object ReadJson(JsonReader reader, Type objectType, object existingValue, JsonSerializer serializer)
    {
        switch (reader.TokenType)
        {
            case JsonToken.Integer:
                return Convert.ToInt64(reader.Value) == 1 ? "FixedLineup" : "Random";
            case JsonToken.String:
                string s = (string)reader.Value;
                return string.Equals(s, "FixedLineup", StringComparison.OrdinalIgnoreCase) || s == "1" ? "FixedLineup" : "Random";
            default:
                return "Random";
        }
    }

    public override void WriteJson(JsonWriter writer, object value, JsonSerializer serializer)
        => writer.WriteValue(value as string ?? "Random");
}

internal sealed class StartingItemRule
{
    [JsonProperty("templateId")] public string TemplateId { get; set; } = string.Empty;
    [JsonProperty("tier")] public string Tier { get; set; } = "Bronze";
    [JsonProperty("enchantment")] public string Enchantment { get; set; }
}

internal sealed class StartingSkillRule
{
    [JsonProperty("templateId")] public string TemplateId { get; set; } = string.Empty;
    [JsonProperty("tier")] public string Tier { get; set; } = "Bronze";
}

/// <summary>
/// 客户端多模式与自定义玩法规则集（完整对齐服务端 CustomRuleModels，支持 21 项 Wave 2/3 字段、边界钳制与零序列化手写深拷贝）。
/// </summary>
internal sealed class CustomRunRuleSet
{
    [JsonProperty("selectedArchetypeMask")] public ulong SelectedArchetypeMask { get; set; }
    [JsonProperty("archetypeWeightMultiplier")] public double ArchetypeWeightMultiplier { get; set; } = 2.0;
    [JsonProperty("archetypeMultiMatchCap")] public double ArchetypeMultiMatchCap { get; set; } = 3.0;
    [JsonProperty("allowTendencySelection")] public bool AllowTendencySelection { get; set; } = true;
    [JsonProperty("promptTendencyBeforeRun")] public bool PromptTendencyBeforeRun { get; set; } = true;
    [JsonProperty("startingGold")] public int StartingGold { get; set; } = 15;
    [JsonProperty("startingIncome")] public int StartingIncome { get; set; } = 5;
    [JsonProperty("startingExperience")] public int StartingExperience { get; set; } = 2;
    [JsonProperty("startingPrestige")] public int StartingPrestige { get; set; } = 20;
    [JsonProperty("startingHealth")] public int StartingHealth { get; set; } = 300;
    [JsonProperty("startingItems")] public List<StartingItemRule> StartingItems { get; set; } = new();
    [JsonProperty("startingSkills")] public List<StartingSkillRule> StartingSkills { get; set; } = new();
    [JsonProperty("monsterLootChooseOne")] public bool MonsterLootChooseOne { get; set; } = true;
    [JsonProperty("mirrorLootEnabled")] public bool MirrorLootEnabled { get; set; } = false;
    [JsonProperty("allEnchantedMaxSlots")] public int AllEnchantedMaxSlots { get; set; } = 2;
    [JsonProperty("encounterCategoryMultipliers")] public Dictionary<string, double> EncounterCategoryMultipliers { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    [JsonProperty("bannedEncounterIds")] public List<string> BannedEncounterIds { get; set; } = new();
    [JsonProperty("playerCap")] public int PlayerCap { get; set; } = 8;
    [JsonProperty("botNonLethalPrestigeLock")] public bool BotNonLethalPrestigeLock { get; set; } = true;
    [JsonProperty("humanMatchEvery4Rounds")] public bool HumanMatchEvery4Rounds { get; set; } = true;
    [JsonProperty("lastHumanStandingMode")] public bool LastHumanStandingMode { get; set; } = true;
    [JsonProperty("isCustomPowerModified")] public bool IsCustomPowerModified { get; set; }

    // Wave 2/3 新增：预设档位 + 7 大模式 + 14 突变词条 + 经济/掉率/种子调参（完整对齐服务端 CustomRuleModels）
    [JsonProperty("presetId")] public string PresetId { get; set; } = "PureOfficial";
    [JsonProperty("specialModeId")] public string SpecialModeId { get; set; } = "Standard";
    [JsonProperty("mutatorIds")] public List<string> MutatorIds { get; set; } = new();
    [JsonProperty("dailyChallengeDate")] public string DailyChallengeDate { get; set; }
    [JsonProperty("fixedRunSeed")] public int? FixedRunSeed { get; set; }
    [JsonProperty("endlessMaxDay")] public int EndlessMaxDay { get; set; } = 99;
    [JsonProperty("crossHeroOwnHeroBias")] public double CrossHeroOwnHeroBias { get; set; } = 0.40;
    [JsonProperty("bossRushTotalWaves")] public int BossRushTotalWaves { get; set; } = 10;
    [JsonProperty("bossRushIncludeMilestonePvp")] public bool BossRushIncludeMilestonePvp { get; set; } = true;
    [JsonProperty("sandboxFreeInfiniteReroll")] public bool SandboxFreeInfiniteReroll { get; set; } = true;
    [JsonProperty("sandboxZeroShopPrice")] public bool SandboxZeroShopPrice { get; set; } = false;
    [JsonProperty("shopHighTierBonusPct")] public double ShopHighTierBonusPct { get; set; } = 0.0;
    [JsonProperty("shopPriceMultiplier")] public double ShopPriceMultiplier { get; set; } = 1.0;
    [JsonProperty("monsterLootBonusChoices")] public int MonsterLootBonusChoices { get; set; } = 0;
    [JsonProperty("monsterLootTierBonus")] public int MonsterLootTierBonus { get; set; } = 0;
    [JsonProperty("enemyStatMultiplier")] public double EnemyStatMultiplier { get; set; } = 1.0;
    [JsonProperty("disableFatesRevive")] public bool DisableFatesRevive { get; set; } = false;
    [JsonProperty("selectedModIds")] public List<string> SelectedModIds { get; set; } = new();

    // ── v4 种子与每日对手剧本 ──
    // 这三项只由「种子与每日对手」卡片通过 /api/planner/apply-rules 修改；整份保存（PUT /custom-rules/me）时
    // 故意不发送（ShouldSerialize 返回 false），服务端按「没带就保留」处理，避免面板里旧的副本把网页刚改的设置冲掉。
    [JsonProperty("customSeedText")] public string CustomSeedText { get; set; }
    [JsonProperty("ghostOpponentMode")][JsonConverter(typeof(GhostOpponentModeJsonConverter))] public string GhostOpponentMode { get; set; } = "Random";
    [JsonProperty("selectedGhostLineupId")] public string SelectedGhostLineupId { get; set; }
    public bool ShouldSerializeCustomSeedText() => false;
    public bool ShouldSerializeGhostOpponentMode() => false;
    public bool ShouldSerializeSelectedGhostLineupId() => false;

    // Mod 自定义玩法模式：以前客户端不认识这个字段，整份保存时会把它冲掉，这里补上让它原样往返
    [JsonProperty("customModeId")] public string CustomModeId { get; set; }

    // 随机英雄排除名单：与服务端 account_custom_rules / CustomRunRuleSet.ExcludedRandomHeroes 双向同步（不影响对局强度标记）
    [JsonProperty("excludedRandomHeroes")] public List<string> ExcludedRandomHeroes { get; set; } = new();

    // 需求2：官方活动初始（最多 8 项，跨非每日挑战模式保留）与多搭档传送门杂交开关
    [JsonProperty("startingOfficialEventIds")] public List<string> StartingOfficialEventIds { get; set; } = new();
    [JsonProperty("allowMultiplePartnerPortals")] public bool AllowMultiplePartnerPortals { get; set; } = false;
    /// <summary>第 2 层无尽延展独立开关（Phase 0 三层模式架构）。</summary>
    [JsonProperty("isEndless")] public bool IsEndless { get; set; } = false;
    /// <summary>Phase 1B 全员迷你尺寸策略（StepDown=官方 Tiny 降1阶 / ForceSmall=全员1格）。</summary>
    [JsonProperty("allMiniSizePolicy")] public string AllMiniSizePolicy { get; set; } = "StepDown";
    /// <summary>Phase 1A 随机标签 1/2/3 标签数量权重配置。</summary>
    [JsonProperty("randomTagWeights")] public RandomTagCountWeightsDto RandomTagWeights { get; set; } = new();
    [JsonIgnore] public bool IsEndlessEnabled => string.Equals(SpecialModeId, "EndlessTower", StringComparison.OrdinalIgnoreCase) || (IsEndless && ModeAllowsEndless(SpecialModeId));
    public static bool ModeAllowsEndless(string modeId) => !string.Equals(modeId, "DailyChallenge", StringComparison.OrdinalIgnoreCase) && !string.Equals(modeId, "SandboxLab", StringComparison.OrdinalIgnoreCase);

    /// <summary>该核心玩法是否允许叠加自由爽玩调节（词条/微调）；每日同种子锁定官方每日配方。</summary>
    public static bool ModeAllowsFlavorAdjustments(string modeId)
        => !string.Equals(modeId, "DailyChallenge", StringComparison.OrdinalIgnoreCase);

    /// <summary>该核心玩法是否适用「原版平衡 / 爽玩增强 / 极限肉鸽」快捷资源节奏档（每日同种子锁死配方、沙盒自带 999 金）。</summary>
    public static bool ModeAllowsResourcePresets(string modeId)
        => !string.Equals(modeId, "DailyChallenge", StringComparison.OrdinalIgnoreCase)
           && !string.Equals(modeId, "SandboxLab", StringComparison.OrdinalIgnoreCase);

    /// <summary>将模式 ID 规范化为区块 1「核心玩法（10 选 1）」对应的权威 ID（历史别名 EndlessTower / MutatorChallenge 归位至 Standard）。</summary>
    public static string NormalizeUiPrimaryModeId(string modeId)
    {
        if (string.IsNullOrWhiteSpace(modeId)) return "Standard";
        string clean = modeId.Trim();
        if (string.Equals(clean, "EndlessTower", StringComparison.OrdinalIgnoreCase)
            || string.Equals(clean, "MutatorChallenge", StringComparison.OrdinalIgnoreCase))
            return "Standard";
        if (string.Equals(clean, "hextech", StringComparison.OrdinalIgnoreCase)
            || string.Equals(clean, "hextech_augments", StringComparison.OrdinalIgnoreCase)
            || string.Equals(clean, "hextechaugments", StringComparison.OrdinalIgnoreCase))
            return "HextechAugments";
        return clean;
    }

    internal bool UsesFixedLineup
        => string.Equals(GhostOpponentMode, "FixedLineup", StringComparison.OrdinalIgnoreCase)
           && !string.IsNullOrWhiteSpace(SelectedGhostLineupId);

    public void EnsureCollections()
    {
        StartingItems ??= new List<StartingItemRule>();
        StartingSkills ??= new List<StartingSkillRule>();
        EncounterCategoryMultipliers ??= new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        BannedEncounterIds ??= new List<string>();
        MutatorIds ??= new List<string>();
        SelectedModIds ??= new List<string>();
        ExcludedRandomHeroes ??= new List<string>();
        StartingOfficialEventIds ??= new List<string>();
        RandomTagWeights ??= new RandomTagCountWeightsDto();
        if (!string.Equals(AllMiniSizePolicy, "ForceSmall", StringComparison.OrdinalIgnoreCase))
            AllMiniSizePolicy = "StepDown";
        else
            AllMiniSizePolicy = "ForceSmall";
        AllEnchantedMaxSlots = Math.Clamp(AllEnchantedMaxSlots <= 0 ? 2 : AllEnchantedMaxSlots, 1, 5);
        if (string.IsNullOrWhiteSpace(PresetId)) PresetId = "PureOfficial";
        if (string.IsNullOrWhiteSpace(SpecialModeId)) SpecialModeId = "Standard";
        if (string.IsNullOrWhiteSpace(GhostOpponentMode)) GhostOpponentMode = "Random";
    }

    /// <summary>D6-P1-02：统一默认重置入口（彻底清空全部 Wave 2/3 扩展字段与旧预设残留）。</summary>
    public void ResetToDefaults() => ResetToStandardValues(preserveArchetypeAndLobbyFlags: false);

    public void ResetToStandardValues(bool preserveArchetypeAndLobbyFlags = false)
    {
        ulong mask = preserveArchetypeAndLobbyFlags ? SelectedArchetypeMask : 0UL;
        bool allowTend = !preserveArchetypeAndLobbyFlags || AllowTendencySelection;
        bool promptBefore = !preserveArchetypeAndLobbyFlags || PromptTendencyBeforeRun;
        int cap = preserveArchetypeAndLobbyFlags ? Math.Clamp(PlayerCap, 2, 16) : 8;
        bool botLock = !preserveArchetypeAndLobbyFlags || BotNonLethalPrestigeLock;
        bool match4 = !preserveArchetypeAndLobbyFlags || HumanMatchEvery4Rounds;
        bool lastHuman = !preserveArchetypeAndLobbyFlags || LastHumanStandingMode;

        SelectedArchetypeMask = mask;
        ArchetypeWeightMultiplier = 2.0;
        ArchetypeMultiMatchCap = 3.0;
        AllowTendencySelection = allowTend;
        PromptTendencyBeforeRun = promptBefore;
        StartingGold = 15;
        StartingIncome = 5;
        StartingExperience = 2;
        StartingPrestige = 20;
        StartingHealth = 300;
        StartingItems = new List<StartingItemRule>();
        StartingSkills = new List<StartingSkillRule>();
        MonsterLootChooseOne = true;
        MirrorLootEnabled = false;
        AllEnchantedMaxSlots = 2;
        EncounterCategoryMultipliers = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        BannedEncounterIds = new List<string>();
        PlayerCap = cap;
        BotNonLethalPrestigeLock = botLock;
        HumanMatchEvery4Rounds = match4;
        LastHumanStandingMode = lastHuman;
        PresetId = "PureOfficial";
        SpecialModeId = "Standard";
        MutatorIds = new List<string>();
        DailyChallengeDate = null;
        FixedRunSeed = null;
        EndlessMaxDay = 99;
        CrossHeroOwnHeroBias = 0.40;
        BossRushTotalWaves = 10;
        BossRushIncludeMilestonePvp = true;
        SandboxFreeInfiniteReroll = true;
        SandboxZeroShopPrice = false;
        ShopHighTierBonusPct = 0.0;
        ShopPriceMultiplier = 1.0;
        MonsterLootBonusChoices = 0;
        MonsterLootTierBonus = 0;
        EnemyStatMultiplier = 1.0;
        DisableFatesRevive = false;
        SelectedModIds = new List<string>();
        CustomModeId = null;
        StartingOfficialEventIds = new List<string>();
        AllowMultiplePartnerPortals = false;
        IsEndless = false;
        AllMiniSizePolicy = "StepDown";
        RandomTagWeights = new RandomTagCountWeightsDto();
        if (!preserveArchetypeAndLobbyFlags)
        {
            ExcludedRandomHeroes = new List<string>();
        }
        else
        {
            ExcludedRandomHeroes ??= new List<string>();
        }
        // 种子与对手剧本不在这里清：它们由服务端保管、只在「种子与每日对手」卡片里改，
        // 本地清掉而服务端没清会让卡片显示和实际不一致（「一键恢复官方默认」走服务端重置，会一起清）。
        IsCustomPowerModified = false;
    }

    /// <summary>D6-P1-02/03：对齐服务端 CustomRuleModels.CloneNormalized() 的全部数值上下界与 PlayerCap(2..16)。</summary>
    public void NormalizeBounds()
    {
        EnsureCollections();
        ArchetypeWeightMultiplier = Math.Clamp(ArchetypeWeightMultiplier, 0.0, 10.0);
        ArchetypeMultiMatchCap = Math.Clamp(ArchetypeMultiMatchCap, 0.0, 10.0);
        // 上限与服务端 CustomRunRuleSet.CloneNormalized 一致（血量/金币最高 100 万，收入最高 10 万）
        StartingGold = Math.Clamp(StartingGold, 0, 1_000_000);
        StartingIncome = Math.Clamp(StartingIncome, 0, 100_000);
        StartingExperience = Math.Clamp(StartingExperience, 0, 2_000);
        StartingPrestige = Math.Clamp(StartingPrestige, 1, 999);
        StartingHealth = Math.Clamp(StartingHealth, 50, 1_000_000);
        PlayerCap = Math.Clamp(PlayerCap, 2, 16);
        EndlessMaxDay = Math.Clamp(EndlessMaxDay, 11, 99);
        CrossHeroOwnHeroBias = Math.Clamp(CrossHeroOwnHeroBias, 0.0, 1.0);
        BossRushTotalWaves = Math.Clamp(BossRushTotalWaves, 1, 50);
        ShopHighTierBonusPct = Math.Clamp(ShopHighTierBonusPct, 0.0, 100.0);
        ShopPriceMultiplier = Math.Clamp(ShopPriceMultiplier, 0.1, 5.0);
        MonsterLootBonusChoices = Math.Clamp(MonsterLootBonusChoices, 0, 5);
        MonsterLootTierBonus = Math.Clamp(MonsterLootTierBonus, 0, 3);
        EnemyStatMultiplier = Math.Clamp(EnemyStatMultiplier, 0.25, 10.0);
        if (CustomSeedText != null)
        {
            string s = CustomSeedText.Trim();
            CustomSeedText = s.Length == 0 ? null : (s.Length > 48 ? s.Substring(0, 48) : s);
        }
        if (!string.Equals(GhostOpponentMode, "FixedLineup", StringComparison.OrdinalIgnoreCase)) GhostOpponentMode = "Random";
        else GhostOpponentMode = "FixedLineup";
        if (SelectedGhostLineupId != null && (SelectedGhostLineupId.Trim().Length == 0 || SelectedGhostLineupId.Length > 64)) SelectedGhostLineupId = null;
        if (string.IsNullOrWhiteSpace(CustomModeId)) CustomModeId = null;
        if (string.Equals(SpecialModeId, "hextech", StringComparison.OrdinalIgnoreCase)
            || string.Equals(SpecialModeId, "hextech_augments", StringComparison.OrdinalIgnoreCase)
            || string.Equals(SpecialModeId, "hextechaugments", StringComparison.OrdinalIgnoreCase))
        {
            SpecialModeId = "HextechAugments";
        }
        RandomTagWeights?.NormalizeInPlace();
        AllMiniSizePolicy = string.Equals(AllMiniSizePolicy, "ForceSmall", StringComparison.OrdinalIgnoreCase) ? "ForceSmall" : "StepDown";
        AllEnchantedMaxSlots = Math.Clamp(AllEnchantedMaxSlots <= 0 ? 2 : AllEnchantedMaxSlots, 1, 5);
        NormalizeExcludedRandomHeroesInPlace();
        NormalizeStartingOfficialEventsInPlace();
        RefreshPowerFlag();
    }

    /// <summary>规范化并去重官方活动初始列表（大小写无关去重、最多 8 项）。</summary>
    public void NormalizeStartingOfficialEventsInPlace()
    {
        EnsureCollections();
        if (StartingOfficialEventIds.Count == 0) return;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var clean = new List<string>(Math.Min(StartingOfficialEventIds.Count, CustomGameplayUI.MaxOfficialStartingEvents));
        for (int i = 0; i < StartingOfficialEventIds.Count; i++)
        {
            string raw = (StartingOfficialEventIds[i] ?? string.Empty).Trim();
            if (raw.Length == 0) continue;
            if (seen.Add(raw))
            {
                clean.Add(raw);
                if (clean.Count >= CustomGameplayUI.MaxOfficialStartingEvents) break;
            }
        }
        StartingOfficialEventIds = clean;
    }

    /// <summary>规范化并去重随机英雄排除名单（大小写无关去重、剔除空白/Common）。</summary>
    public void NormalizeExcludedRandomHeroesInPlace()
    {
        EnsureCollections();
        if (ExcludedRandomHeroes.Count == 0) return;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var clean = new List<string>(ExcludedRandomHeroes.Count);
        for (int i = 0; i < ExcludedRandomHeroes.Count; i++)
        {
            string raw = (ExcludedRandomHeroes[i] ?? string.Empty).Trim();
            if (raw.Length == 0 || string.Equals(raw, "Common", StringComparison.OrdinalIgnoreCase)) continue;
            if (seen.Add(raw)) clean.Add(raw);
        }
        ExcludedRandomHeroes = clean;
    }

    /// <summary>仅应用指定节奏档位（PureOfficial / EnhancedFun / ExtremeRoguelike）的资源/掉落/商店/遭遇倍率数值，绝不触碰 SpecialModeId / IsEndless / MutatorIds。</summary>
    private void ApplyNumericPresetValuesOnly(string normPreset)
    {
        EncounterCategoryMultipliers.Clear();
        if (string.Equals(normPreset, "EnhancedFun", StringComparison.OrdinalIgnoreCase))
        {
            StartingGold = 25;
            StartingIncome = 7;
            StartingExperience = 6;
            StartingPrestige = 25;
            StartingHealth = 350;
            MonsterLootChooseOne = true;
            MonsterLootBonusChoices = 1;
            MonsterLootTierBonus = 0;
            ShopHighTierBonusPct = 15.0;
            ShopPriceMultiplier = 1.0;
            EnemyStatMultiplier = 1.0;
            DisableFatesRevive = false;
            EncounterCategoryMultipliers["PedestalEnchant"] = 1.4;
            EncounterCategoryMultipliers["PedestalEnchantRandom"] = 1.4;
            EncounterCategoryMultipliers["PedestalUpgrade"] = 1.4;
            EncounterCategoryMultipliers["EventCultAndMystery"] = 1.4;
            EncounterCategoryMultipliers["EventExpeditionAgent"] = 1.4;
            EncounterCategoryMultipliers["EventEconomyStats"] = 1.4;
            EncounterCategoryMultipliers["EventFreeDealTransform"] = 1.4;
            return;
        }

        if (string.Equals(normPreset, "ExtremeRoguelike", StringComparison.OrdinalIgnoreCase))
        {
            StartingGold = 12;
            StartingIncome = 4;
            StartingExperience = 2;
            StartingPrestige = 12;
            StartingHealth = 220;
            MonsterLootChooseOne = true;
            MonsterLootBonusChoices = 0;
            MonsterLootTierBonus = 1;
            ShopHighTierBonusPct = 20.0;
            ShopPriceMultiplier = 1.10;
            EnemyStatMultiplier = 1.25;
            DisableFatesRevive = false;
            EncounterCategoryMultipliers["PedestalEnchant"] = 1.6;
            EncounterCategoryMultipliers["PedestalEnchantRandom"] = 1.6;
            EncounterCategoryMultipliers["PedestalUpgrade"] = 1.6;
            EncounterCategoryMultipliers["EventCultAndMystery"] = 1.6;
            EncounterCategoryMultipliers["EventExpeditionAgent"] = 1.6;
            EncounterCategoryMultipliers["EventEconomyStats"] = 1.6;
            EncounterCategoryMultipliers["EventFreeDealTransform"] = 1.6;
            EncounterCategoryMultipliers["Monsters"] = 1.25;
            return;
        }

        StartingGold = 15;
        StartingIncome = 5;
        StartingExperience = 2;
        StartingPrestige = 20;
        StartingHealth = 300;
        MonsterLootChooseOne = true;
        MonsterLootBonusChoices = 0;
        MonsterLootTierBonus = 0;
        ShopHighTierBonusPct = 0.0;
        ShopPriceMultiplier = 1.0;
        EnemyStatMultiplier = 1.0;
        DisableFatesRevive = false;
    }

    /// <summary>
    /// 区块 1「核心玩法（单选）」切换入口：仅切换核心主玩法，严格保留兼容的无尽开关、资源节奏预设与已选词条，绝不静默重置玩家叠加配置。
    /// </summary>
    public void ApplyCoreModeSelection(string newModeId)
    {
        EnsureCollections();
        bool wasSandbox = string.Equals(SpecialModeId, "SandboxLab", StringComparison.OrdinalIgnoreCase);
        bool wasDaily = string.Equals(SpecialModeId, "DailyChallenge", StringComparison.OrdinalIgnoreCase);
        string rawMode = string.IsNullOrWhiteSpace(newModeId) ? "Standard" : newModeId.Trim();

        if (string.Equals(rawMode, "EndlessTower", StringComparison.OrdinalIgnoreCase))
        {
            SpecialModeId = "Standard";
            IsEndless = true;
        }
        else
        {
            SpecialModeId = NormalizeUiPrimaryModeId(rawMode);
            if (!ModeAllowsEndless(SpecialModeId))
            {
                IsEndless = false;
            }
        }

        if (string.Equals(SpecialModeId, "DailyChallenge", StringComparison.OrdinalIgnoreCase))
        {
            PresetId = "PureOfficial";
            MutatorIds.Clear();
            StartingOfficialEventIds.Clear();
            AllowMultiplePartnerPortals = false;
            FixedRunSeed = null;
            ApplyNumericPresetValuesOnly("PureOfficial");
            NormalizeBounds();
            return;
        }

        DailyChallengeDate = null;
        if (string.Equals(SpecialModeId, "SandboxLab", StringComparison.OrdinalIgnoreCase))
        {
            FixedRunSeed = null;
            EncounterCategoryMultipliers.Clear();
            StartingGold = 999;
            StartingIncome = 100;
            StartingExperience = 2;
            StartingHealth = 1000;
            StartingPrestige = 99;
            SandboxFreeInfiniteReroll = true;
            SandboxZeroShopPrice = false;
            ShopHighTierBonusPct = 0.0;
            ShopPriceMultiplier = 1.0;
            MonsterLootBonusChoices = 0;
            MonsterLootTierBonus = 0;
            EnemyStatMultiplier = 1.0;
            DisableFatesRevive = false;
            NormalizeBounds();
            return;
        }

        // 从沙盒实验室切回常规/特色玩法时，把沙盒 999 金/99 声望恢复为当前预设对应数值（若当前是 Custom 则回到原版平衡）
        if (wasSandbox || wasDaily)
        {
            string targetPreset = string.Equals(PresetId, "EnhancedFun", StringComparison.OrdinalIgnoreCase)
                || string.Equals(PresetId, "ExtremeRoguelike", StringComparison.OrdinalIgnoreCase)
                ? PresetId
                : "PureOfficial";
            PresetId = targetPreset;
            ApplyNumericPresetValuesOnly(targetPreset);
        }

        NormalizeBounds();
    }

    /// <summary>
    /// 区块 3「快捷资源节奏档」切换入口：仅切换资源/掉落/强度数值档位，绝对保留当前核心玩法、无尽开关与已选词条！
    /// 每日同种子与沙盒实验室返回 false，绝不偷偷把核心玩法切回 Standard。
    /// </summary>
    public bool ApplyFlavorPresetKeepingCoreMode(string newPresetId)
    {
        EnsureCollections();
        if (!ModeAllowsResourcePresets(SpecialModeId))
        {
            return false;
        }

        string normPreset = string.IsNullOrWhiteSpace(newPresetId) ? "PureOfficial" : newPresetId.Trim();
        if (!string.Equals(normPreset, "EnhancedFun", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(normPreset, "ExtremeRoguelike", StringComparison.OrdinalIgnoreCase))
        {
            normPreset = "PureOfficial";
        }

        PresetId = normPreset;
        ApplyNumericPresetValuesOnly(normPreset);
        NormalizeBounds();
        return true;
    }

    /// <summary>D6-P1-02：统一预设/特殊模式本地默认值应用（向后兼容调用方；非每日挑战不再误清用户已选词条）。</summary>
    public void ApplyLocalPresetDefaults(string presetId, string specialModeId)
    {
        EnsureCollections();
        string normPreset = string.IsNullOrWhiteSpace(presetId) ? "PureOfficial" : presetId.Trim();
        string normMode = string.IsNullOrWhiteSpace(specialModeId) ? "Standard" : specialModeId.Trim();

        PresetId = normPreset;
        SpecialModeId = normMode;
        if (string.Equals(normMode, "EndlessTower", StringComparison.OrdinalIgnoreCase)) IsEndless = true;
        else if (!ModeAllowsEndless(normMode)) IsEndless = false;

        if (string.Equals(normMode, "DailyChallenge", StringComparison.OrdinalIgnoreCase))
        {
            PresetId = "PureOfficial";
            MutatorIds.Clear();
            StartingOfficialEventIds.Clear();
            AllowMultiplePartnerPortals = false;
            FixedRunSeed = null;
            ApplyNumericPresetValuesOnly("PureOfficial");
            NormalizeBounds();
            return;
        }

        DailyChallengeDate = null;
        FixedRunSeed = null;

        if (string.Equals(normMode, "SandboxLab", StringComparison.OrdinalIgnoreCase))
        {
            MutatorIds.Clear();
            EncounterCategoryMultipliers.Clear();
            StartingGold = 999;
            StartingIncome = 100;
            StartingExperience = 2;
            StartingHealth = 1000;
            StartingPrestige = 99;
            SandboxFreeInfiniteReroll = true;
            SandboxZeroShopPrice = false;
            ShopHighTierBonusPct = 0.0;
            ShopPriceMultiplier = 1.0;
            MonsterLootBonusChoices = 0;
            MonsterLootTierBonus = 0;
            EnemyStatMultiplier = 1.0;
            DisableFatesRevive = false;
            NormalizeBounds();
            return;
        }

        if (string.Equals(normMode, "Standard", StringComparison.OrdinalIgnoreCase))
        {
            MutatorIds.Clear();
        }

        ApplyNumericPresetValuesOnly(normPreset);
        NormalizeBounds();
    }

    public bool ComputeCustomPowerModified()
    {
        EnsureCollections();
        if (!string.Equals(SpecialModeId, "Standard", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(PresetId, "PureOfficial", StringComparison.OrdinalIgnoreCase)
            || MutatorIds.Count > 0
            || SelectedModIds.Count > 0
            || StartingOfficialEventIds.Count > 0
            || AllowMultiplePartnerPortals
            || MirrorLootEnabled
            || IsEndless
            || !string.IsNullOrWhiteSpace(CustomModeId))
        {
            // 与服务端一致：种子 / 对手剧本不算改强度，只有 Mod 自定义模式算
            return true;
        }
        if (StartingGold != 15 || StartingIncome != 5 || StartingExperience != 2
            || StartingPrestige != 20 || StartingHealth != 300
            || Math.Abs(ShopHighTierBonusPct) > 1e-6
            || Math.Abs(ShopPriceMultiplier - 1.0) > 1e-6
            || MonsterLootBonusChoices != 0
            || MonsterLootTierBonus != 0
            || Math.Abs(EnemyStatMultiplier - 1.0) > 1e-6
            || Math.Abs(ArchetypeWeightMultiplier - 2.0) > 0.01
            || Math.Abs(ArchetypeMultiMatchCap - 3.0) > 0.01
            || DisableFatesRevive)
        {
            return true;
        }
        if (StartingItems.Count > 0 || StartingSkills.Count > 0) return true;
        if (BannedEncounterIds.Count > 0) return true;
        foreach (var kv in EncounterCategoryMultipliers)
        {
            if (kv.Value < 0.8 || kv.Value > 1.25) return true;
        }
        return false;
    }

    public void RefreshPowerFlag() => IsCustomPowerModified = ComputeCustomPowerModified();

    /// <summary>高性能手写成员深拷贝（零 JSON 序列化 GC）。</summary>
    public CustomRunRuleSet Clone()
    {
        EnsureCollections();
        var copy = new CustomRunRuleSet
        {
            SelectedArchetypeMask = SelectedArchetypeMask,
            ArchetypeWeightMultiplier = ArchetypeWeightMultiplier,
            ArchetypeMultiMatchCap = ArchetypeMultiMatchCap,
            AllowTendencySelection = AllowTendencySelection,
            PromptTendencyBeforeRun = PromptTendencyBeforeRun,
            StartingGold = StartingGold,
            StartingIncome = StartingIncome,
            StartingExperience = StartingExperience,
            StartingPrestige = StartingPrestige,
            StartingHealth = StartingHealth,
            StartingItems = new List<StartingItemRule>(StartingItems.Count),
            StartingSkills = new List<StartingSkillRule>(StartingSkills.Count),
            MonsterLootChooseOne = MonsterLootChooseOne,
            MirrorLootEnabled = MirrorLootEnabled,
            AllEnchantedMaxSlots = Math.Clamp(AllEnchantedMaxSlots <= 0 ? 2 : AllEnchantedMaxSlots, 1, 5),
            EncounterCategoryMultipliers = new Dictionary<string, double>(EncounterCategoryMultipliers, StringComparer.OrdinalIgnoreCase),
            BannedEncounterIds = new List<string>(BannedEncounterIds),
            PlayerCap = PlayerCap,
            BotNonLethalPrestigeLock = BotNonLethalPrestigeLock,
            HumanMatchEvery4Rounds = HumanMatchEvery4Rounds,
            LastHumanStandingMode = LastHumanStandingMode,
            PresetId = PresetId,
            SpecialModeId = SpecialModeId,
            MutatorIds = new List<string>(MutatorIds),
            DailyChallengeDate = DailyChallengeDate,
            FixedRunSeed = FixedRunSeed,
            EndlessMaxDay = EndlessMaxDay,
            CrossHeroOwnHeroBias = CrossHeroOwnHeroBias,
            BossRushTotalWaves = BossRushTotalWaves,
            BossRushIncludeMilestonePvp = BossRushIncludeMilestonePvp,
            SandboxFreeInfiniteReroll = SandboxFreeInfiniteReroll,
            SandboxZeroShopPrice = SandboxZeroShopPrice,
            ShopHighTierBonusPct = ShopHighTierBonusPct,
            ShopPriceMultiplier = ShopPriceMultiplier,
            MonsterLootBonusChoices = MonsterLootBonusChoices,
            MonsterLootTierBonus = MonsterLootTierBonus,
            EnemyStatMultiplier = EnemyStatMultiplier,
            DisableFatesRevive = DisableFatesRevive,
            SelectedModIds = new List<string>(SelectedModIds),
            CustomSeedText = CustomSeedText,
            GhostOpponentMode = GhostOpponentMode,
            SelectedGhostLineupId = SelectedGhostLineupId,
            CustomModeId = CustomModeId,
            ExcludedRandomHeroes = new List<string>(ExcludedRandomHeroes),
            StartingOfficialEventIds = new List<string>(StartingOfficialEventIds),
            AllowMultiplePartnerPortals = AllowMultiplePartnerPortals,
            IsEndless = IsEndless,
            AllMiniSizePolicy = AllMiniSizePolicy,
            RandomTagWeights = RandomTagWeights != null
                ? new RandomTagCountWeightsDto
                {
                    Weight1 = RandomTagWeights.Weight1,
                    Weight2 = RandomTagWeights.Weight2,
                    Weight3 = RandomTagWeights.Weight3,
                }
                : new RandomTagCountWeightsDto(),
        };

        for (int i = 0; i < StartingItems.Count; i++)
        {
            var it = StartingItems[i];
            if (it != null)
            {
                copy.StartingItems.Add(new StartingItemRule
                {
                    TemplateId = it.TemplateId,
                    Tier = it.Tier,
                    Enchantment = it.Enchantment,
                });
            }
        }

        for (int i = 0; i < StartingSkills.Count; i++)
        {
            var sk = StartingSkills[i];
            if (sk != null)
            {
                copy.StartingSkills.Add(new StartingSkillRule
                {
                    TemplateId = sk.TemplateId,
                    Tier = sk.Tier,
                });
            }
        }

        copy.RefreshPowerFlag();
        return copy;
    }
}

/// <summary>D6-P1-12：战报回放观看视角解析结果。</summary>
internal sealed class ReplayPerspectiveResult
{
    public string LabelZh { get; set; } = string.Empty;
    public string OpponentName { get; set; } = string.Empty;
    public bool IsWin { get; set; }
    public bool IsDraw { get; set; }
}

/// <summary>
/// D6-P1-12：按当前查看账号视角判定战报回放的「胜利 / 落败 / 平局」与对手昵称，
/// 大小写无关兼容 Player1/Player2/Draw 与 p1/p2/draw 及 winnerAccountId == "__draw__"。
/// </summary>
internal static class ReplayOutcomeResolver
{
    internal static ReplayPerspectiveResult ResolvePerspective(
        string viewerAccountId,
        string p1AccountId,
        string p2AccountId,
        string opponentAccountId,
        string p1Name,
        string p2Name,
        string winnerAccountId,
        string winnerSide,
        bool? isDraw)
    {
        string v = NormalizeId(viewerAccountId);
        string p1 = NormalizeId(p1AccountId);
        string p2 = NormalizeId(p2AccountId);
        string oppAcc = NormalizeId(opponentAccountId);
        string winAcc = NormalizeId(winnerAccountId);
        string ws = (winnerSide ?? string.Empty).Trim();

        bool viewerIsP1 = !string.IsNullOrEmpty(v) && !string.IsNullOrEmpty(p1)
            && string.Equals(v, p1, StringComparison.OrdinalIgnoreCase);
        bool viewerIsP2 = !viewerIsP1 && !string.IsNullOrEmpty(v) && !string.IsNullOrEmpty(p2)
            && string.Equals(v, p2, StringComparison.OrdinalIgnoreCase);
        if (!viewerIsP1 && !viewerIsP2 && !string.IsNullOrEmpty(oppAcc) && !string.IsNullOrEmpty(p1)
            && string.Equals(oppAcc, p1, StringComparison.OrdinalIgnoreCase))
        {
            viewerIsP2 = true;
        }

        string oppName = viewerIsP2
            ? (!string.IsNullOrWhiteSpace(p1Name) ? p1Name.Trim() : "对手")
            : (!string.IsNullOrWhiteSpace(p2Name) ? p2Name.Trim() : "对手");

        bool draw = isDraw == true
            || string.Equals(winnerAccountId?.Trim(), "__draw__", StringComparison.OrdinalIgnoreCase)
            || string.Equals(ws, "draw", StringComparison.OrdinalIgnoreCase);

        bool isWin = false;
        if (!draw)
        {
            if (!string.IsNullOrEmpty(winAcc) && !string.IsNullOrEmpty(v))
            {
                isWin = string.Equals(winAcc, v, StringComparison.OrdinalIgnoreCase);
            }
            else
            {
                bool p1Won = string.Equals(ws, "Player1", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(ws, "p1", StringComparison.OrdinalIgnoreCase);
                bool p2Won = string.Equals(ws, "Player2", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(ws, "p2", StringComparison.OrdinalIgnoreCase);
                isWin = viewerIsP2 ? p2Won : p1Won;
            }
        }

        return new ReplayPerspectiveResult
        {
            LabelZh = draw ? "平局" : (isWin ? "胜利" : "落败"),
            OpponentName = oppName,
            IsWin = !draw && isWin,
            IsDraw = draw,
        };
    }

    private static string NormalizeId(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        return raw.Replace("-", string.Empty).Trim();
    }
}

/// <summary>
/// CustomGameplayUI 数据模型、规则摘要与零序列化手写深拷贝工具（完整对齐 Wave 2/3 的 3 套预设档位 + 7 大玩法模式 + 14 条肉鸽突变词条）。
/// </summary>
internal sealed partial class CustomGameplayUI
{
    internal enum UiTab
    {
        Normal = 0,
        Tournament = 1,
        Workshop = 2,
        Social = 3,
        Performance = 4,
        Sandbox = 5,
    }

    /// <summary>Phase 2 双端 100% 同构 F8 扁平 4 栏契约（同名、同位、同序）。</summary>
    internal static readonly string[] UnifiedF8TabTitles =
    {
        "模式玩法",
        "沙盒发卡",
        "Mod",
        "社交",
    };

    /// <summary>Phase 2 双端 100% 同构主大厅精选 5 核心主模式 ID 契约。</summary>
    internal static readonly string[] CoreFiveModeIds =
    {
        "Standard",
        "HextechAugments",
        "CrossHeroMayhem",
        "BossRush",
        "SandboxLab",
    };

    /// <summary>区块 1「核心玩法（单选 · 10 选 1）」平铺卡片元数据（严格对齐 GameModeCatalog.SelectablePrimaryModes，绝不折叠、不含镜像开关）。</summary>
    internal static readonly (string ModeId, string TitleZh, string ShortDescZh)[] SelectableTenCoreModes =
    {
        ("Standard", "标准经典", "1:1 原版平衡规则"),
        ("HextechAugments", "海克斯强化", "三选一银金棱彩强化"),
        ("CrossHeroMayhem", "跨职业大乱斗", "全英雄跨界混池"),
        ("BossRush", "Boss车轮战", "10 波首领连战"),
        ("SandboxLab", "沙盒实验室", "无限刷新自由发卡"),
        ("AllMini", "全员迷你", "全物品缩格混战"),
        ("MultiEnchant", "多重附魔", "单件叠加多种附魔"),
        ("RandomTags", "随机标签", "额外追加类型标签"),
        ("RandomSize", "随机尺寸", "重随大小原价不变"),
        ("DailyChallenge", "每日同种子", "每日统一配方冲榜"),
    };

    /// <summary>区块 3「自由爽玩调节」快捷资源节奏档元数据（只调资源与掉落数值，绝不改动区块 1 核心玩法）。</summary>
    internal static readonly (string PresetId, string TitleZh, string ShortDescZh)[] ResourceFlavorPresets =
    {
        ("PureOfficial", "原版平衡", "15金 / 5收入 / 300血 · 官方默认数值"),
        ("EnhancedFun", "爽玩增强", "25金 / 7收入 / 350血 · 野怪多1选 · 奇遇高阶+"),
        ("ExtremeRoguelike", "极限肉鸽", "12金 / 4收入 / 220血 · 敌强1.25x · 掉落+1阶"),
    };

    internal sealed class ArchetypeCatalogEntry
    {
        [JsonProperty("bit")] public int Bit { get; set; }
        [JsonProperty("key")] public string Key { get; set; } = string.Empty;
        [JsonProperty("nameZh")] public string NameZh { get; set; } = string.Empty;
        [JsonProperty("descZh")] public string DescZh { get; set; } = string.Empty;
        [JsonProperty("heroCounts")] public Dictionary<string, int> HeroCounts { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        public int GetHeroCount(string hero)
        {
            if (HeroCounts == null || string.IsNullOrWhiteSpace(hero)) return 0;
            if (HeroCounts.TryGetValue(hero, out int c)) return c;
            foreach (var kv in HeroCounts)
            {
                if (string.Equals(kv.Key, hero, StringComparison.OrdinalIgnoreCase)) return kv.Value;
            }
            return 0;
        }
    }

    internal sealed class EncounterCategoryEntry
    {
        [JsonProperty("key")] public string Key { get; set; } = string.Empty;
        [JsonProperty("groupZh")] public string GroupZh { get; set; } = string.Empty;
        [JsonProperty("nameZh")] public string NameZh { get; set; } = string.Empty;
        [JsonProperty("defaultMult")] public double DefaultMult { get; set; } = 1.0;
    }

    internal sealed class CatalogCardEntry
    {
        [JsonProperty("id")] public string Id { get; set; } = string.Empty;
        [JsonProperty("nameZh")] public string NameZh { get; set; } = string.Empty;
        [JsonProperty("hero")] public string Hero { get; set; } = string.Empty;
        [JsonProperty("size")] public string Size { get; set; } = string.Empty;
        [JsonProperty("startingTier")] public string StartingTier { get; set; } = "Bronze";
        [JsonProperty("archetypeMask")] public ulong ArchetypeMask { get; set; }
    }

    internal sealed class MutatorCatalogItem
    {
        [JsonProperty("id")] public string Id { get; set; } = string.Empty;
        [JsonProperty("nameZh")] public string NameZh { get; set; } = string.Empty;
        [JsonProperty("descZh")] public string DescZh { get; set; } = string.Empty;
        [JsonProperty("conflictGroup")] public string ConflictGroup { get; set; }
        [JsonProperty("scoreMultiplierDelta")] public double ScoreMultiplierDelta { get; set; }
        [JsonProperty("isPositive")] public bool? IsPositive { get; set; }
        [JsonProperty("source")] public string Source { get; set; } = string.Empty;
    }

    internal sealed class PresetCatalogItem
    {
        private string _id = string.Empty;

        /// <summary>兼容服务端 presetId / key 与旧版 id 三种字段名，避免反序列化恒为空。</summary>
        [JsonProperty("id")]
        public string Id
        {
            get => !string.IsNullOrWhiteSpace(_id) ? _id
                : (!string.IsNullOrWhiteSpace(PresetId) ? PresetId : Key);
            set => _id = value ?? string.Empty;
        }

        [JsonProperty("presetId")] public string PresetId { get; set; } = string.Empty;
        [JsonProperty("key")] public string Key { get; set; } = string.Empty;
        [JsonProperty("nameZh")] public string NameZh { get; set; } = string.Empty;
        [JsonProperty("descZh")] public string DescZh { get; set; } = string.Empty;
        [JsonProperty("scoreMultiplier")] public double ScoreMultiplier { get; set; } = 1.0;
        [JsonProperty("allowsStandardGhostPool")] public bool AllowsStandardGhostPool { get; set; }
    }

    internal sealed class SpecialModeCatalogItem
    {
        private string _id = string.Empty;

        /// <summary>兼容服务端 modeId / key 与旧版 id 三种字段名，避免反序列化恒为空。</summary>
        [JsonProperty("id")]
        public string Id
        {
            get => !string.IsNullOrWhiteSpace(_id) ? _id
                : (!string.IsNullOrWhiteSpace(ModeId) ? ModeId : Key);
            set => _id = value ?? string.Empty;
        }

        [JsonProperty("modeId")] public string ModeId { get; set; } = string.Empty;
        [JsonProperty("key")] public string Key { get; set; } = string.Empty;
        [JsonProperty("category")] public string Category { get; set; } = string.Empty;
        [JsonProperty("nameZh")] public string NameZh { get; set; } = string.Empty;
        [JsonProperty("descZh")] public string DescZh { get; set; } = string.Empty;
        [JsonProperty("badgeZh")] public string BadgeZh { get; set; } = string.Empty;
        [JsonProperty("allowsStandardGhostPool")] public bool AllowsStandardGhostPool { get; set; }
        [JsonProperty("allowsLeaderboard")] public bool AllowsLeaderboard { get; set; } = true;
    }

    /// <summary>每日同种子挑战当日词条详情项（对齐 /custom-rules/catalog 与 /api/daily-challenge/today）。</summary>
    internal sealed class DailyChallengeMutatorDetail
    {
        [JsonProperty("id")] public string Id { get; set; } = string.Empty;
        [JsonProperty("nameZh")] public string NameZh { get; set; } = string.Empty;
        [JsonProperty("descZh")] public string DescZh { get; set; } = string.Empty;
        [JsonProperty("scoreMultiplierDelta")] public double ScoreMultiplierDelta { get; set; }
        [JsonProperty("isPositive")] public bool? IsPositive { get; set; }
    }

    /// <summary>每日同种子挑战今日配方元数据（由 /custom-rules/catalog 的 dailyChallengeInfo 下发）。</summary>
    internal sealed class DailyChallengeCatalogInfo
    {
        [JsonProperty("dateKey")] public string DateKey { get; set; } = string.Empty;
        [JsonProperty("masterSeed")] public int MasterSeed { get; set; }
        [JsonProperty("seedCode")] public string SeedCode { get; set; } = string.Empty;
        [JsonProperty("featuredHero")] public string FeaturedHero { get; set; } = string.Empty;
        [JsonProperty("mutatorIds")] public List<string> MutatorIds { get; set; } = new();
        [JsonProperty("mutatorDetails")] public List<DailyChallengeMutatorDetail> MutatorDetails { get; set; } = new();
        [JsonProperty("nextResetUtc")] public DateTimeOffset? NextResetUtc { get; set; }
        [JsonProperty("secondsUntilReset")] public long SecondsUntilReset { get; set; }
        [JsonProperty("scoreMultiplier")] public double ScoreMultiplier { get; set; } = 1.0;
        [JsonProperty("ruleSet")] public CustomRunRuleSet RuleSet { get; set; }

        public string GetDisplaySeedText()
        {
            if (!string.IsNullOrWhiteSpace(SeedCode)) return SeedCode.Trim();
            if (!string.IsNullOrWhiteSpace(RuleSet?.CustomSeedText)) return RuleSet.CustomSeedText.Trim();
            return MasterSeed != 0 ? $"#{MasterSeed}" : "-";
        }
    }

    /// <summary>需求2：官方活动初始目录项（对齐 /custom-rules/catalog 的 officialStartingEvents）。</summary>
    internal sealed class OfficialStartingEventCatalogItem
    {
        [JsonProperty("id")] public string Id { get; set; } = string.Empty;
        [JsonProperty("cardId")] public string CardId { get; set; } = string.Empty;
        [JsonProperty("nameZh")] public string NameZh { get; set; } = string.Empty;
        [JsonProperty("nameEn")] public string NameEn { get; set; } = string.Empty;
        [JsonProperty("descZh")] public string DescZh { get; set; } = string.Empty;
        [JsonProperty("category")] public string Category { get; set; } = string.Empty;
        [JsonProperty("categoryZh")] public string CategoryZh { get; set; } = string.Empty;
        [JsonProperty("iconHint")] public string IconHint { get; set; } = string.Empty;
        [JsonProperty("supportsHybrid")] public bool SupportsHybrid { get; set; } = true;
        [JsonProperty("grantType")] public string GrantType { get; set; } = string.Empty;
        [JsonProperty("triggerDay")] public int TriggerDay { get; set; } = 1;
    }

    /// <summary>需求3：海克斯强化目录项（对齐 /custom-rules/catalog 的 hextechAugments）。</summary>
    internal sealed class HextechAugmentCatalogItem
    {
        [JsonProperty("id")] public string Id { get; set; } = string.Empty;
        [JsonProperty("tier")] public string Tier { get; set; } = "Silver";
        [JsonProperty("tierZh")] public string TierZh { get; set; } = string.Empty;
        [JsonProperty("nameZh")] public string NameZh { get; set; } = string.Empty;
        [JsonProperty("nameEn")] public string NameEn { get; set; } = string.Empty;
        [JsonProperty("descZh")] public string DescZh { get; set; } = string.Empty;
        [JsonProperty("conflictGroup")] public string ConflictGroup { get; set; }
        [JsonProperty("scoreMultiplierDelta")] public double ScoreMultiplierDelta { get; set; }
        [JsonProperty("visualBindingId")] public string VisualBindingId { get; set; } = string.Empty;
    }

    /// <summary>需求3：活跃局已选海克斯强化详情（对齐 GET /custom-rules/me/active-run-tendency 的 activeHextechDetails）。</summary>
    internal sealed class ActiveHextechDetailItem
    {
        [JsonProperty("id")] public string Id { get; set; } = string.Empty;
        [JsonProperty("tier")] public string Tier { get; set; } = "Silver";
        [JsonProperty("tierZh")] public string TierZh { get; set; } = string.Empty;
        [JsonProperty("nameZh")] public string NameZh { get; set; } = string.Empty;
        [JsonProperty("descZh")] public string DescZh { get; set; } = string.Empty;
    }

    internal sealed class CustomRulesCatalog
    {
        [JsonProperty("archetypes")] public List<ArchetypeCatalogEntry> Archetypes { get; set; } = new();
        [JsonProperty("encounterCategories")] public List<EncounterCategoryEntry> EncounterCategories { get; set; } = new();
        [JsonProperty("items")] public List<CatalogCardEntry> Items { get; set; } = new();
        [JsonProperty("skills")] public List<CatalogCardEntry> Skills { get; set; } = new();
        [JsonProperty("mutators")] public List<MutatorCatalogItem> Mutators { get; set; } = new();
        [JsonProperty("maxMutators")] public int MaxMutators { get; set; } = DefaultMaxSelectedMutators;
        [JsonProperty("presets")] public List<PresetCatalogItem> Presets { get; set; } = new();
        [JsonProperty("specialModes")] public List<SpecialModeCatalogItem> SpecialModes { get; set; } = new();
        [JsonProperty("dailyChallengeInfo")] public DailyChallengeCatalogInfo DailyChallengeInfo { get; set; }
        [JsonProperty("officialStartingEvents")] public List<OfficialStartingEventCatalogItem> OfficialStartingEvents { get; set; } = new();
        [JsonProperty("hextechAugments")] public List<HextechAugmentCatalogItem> HextechAugments { get; set; } = new();
    }

    internal sealed class LobbyMemberSummary
    {
        public string AccountId { get; set; } = string.Empty;
        public string Username { get; set; } = string.Empty;
        public string Hero { get; set; } = string.Empty;
        public string State { get; set; } = string.Empty;
        public bool IsAi { get; set; }
    }

    internal sealed class RequiredModEntry
    {
        public string ModId { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Version { get; set; } = string.Empty;
        public string Author { get; set; } = string.Empty;
        public int CustomCardCount { get; set; }
        public int CustomEventCount { get; set; }
        public int AssetCount { get; set; }
        public bool AvailableOnServer { get; set; } = true;
        public string DownloadUrl { get; set; } = string.Empty;
    }

    internal sealed class LobbyDetailSnapshot
    {
        public string LobbyId { get; set; } = string.Empty;
        public string Code { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string HostAccountId { get; set; } = string.Empty;
        public int PlayerCap { get; set; } = 8;
        public List<LobbyMemberSummary> Members { get; set; } = new();
        public List<RequiredModEntry> RequiredMods { get; set; } = new();
        public CustomRunRuleSet Rules { get; set; }
    }

    internal sealed class RuleEditorBuffer
    {
        public string GoldText = "15";
        public string IncomeText = "5";
        public string ExperienceText = "2";
        public string PrestigeText = "20";
        public string HealthText = "300";

        public string ItemSearch = string.Empty;
        public bool ItemHeroFilterOnly = true;
        public int ItemTierIdx;
        public int ItemEnchantIdx;

        public string SkillSearch = string.Empty;
        public bool SkillHeroFilterOnly = true;
        public int SkillTierIdx;

        public void SyncFromRules(CustomRunRuleSet rules)
        {
            if (rules == null) return;
            GoldText = rules.StartingGold.ToString();
            IncomeText = rules.StartingIncome.ToString();
            ExperienceText = rules.StartingExperience.ToString();
            PrestigeText = rules.StartingPrestige.ToString();
            HealthText = rules.StartingHealth.ToString();
        }
    }

    internal readonly struct RuleActivationSummary
    {
        public readonly bool IsCustomActive;
        public readonly bool IsPowerModified;
        public readonly int ActiveCount;
        public readonly string SummaryText;

        public RuleActivationSummary(bool isCustomActive, bool isPowerModified, int activeCount, string summaryText)
        {
            IsCustomActive = isCustomActive;
            IsPowerModified = isPowerModified;
            ActiveCount = activeCount;
            SummaryText = summaryText;
        }
    }

    internal const int DefaultMaxSelectedMutators = 16;
    internal const int MaxSelectedMutators = DefaultMaxSelectedMutators;
    internal const int MaxOfficialStartingEvents = 8;

    internal static int ResolveMaxSelectedMutators(CustomRulesCatalog catalog)
        => (catalog != null && catalog.MaxMutators > 0)
            ? Math.Clamp(catalog.MaxMutators, 1, 64)
            : DefaultMaxSelectedMutators;

    internal static OfficialStartingEventCatalogItem FindOfficialStartingEventMetadata(string eventId, CustomRulesCatalog catalog)
    {
        if (string.IsNullOrWhiteSpace(eventId) || catalog?.OfficialStartingEvents == null) return null;
        string target = eventId.Trim();
        for (int i = 0; i < catalog.OfficialStartingEvents.Count; i++)
        {
            var item = catalog.OfficialStartingEvents[i];
            if (item != null && string.Equals(item.Id, target, StringComparison.OrdinalIgnoreCase))
                return item;
        }
        return null;
    }

    internal static string GetModeDisplayZh(string modeId, string presetId)
    {
        if (string.Equals(modeId, "EndlessTower", StringComparison.OrdinalIgnoreCase)) return "标准经典 · 无尽";
        if (string.Equals(modeId, "CrossHeroMayhem", StringComparison.OrdinalIgnoreCase)) return "跨职业大乱斗";
        if (string.Equals(modeId, "DailyChallenge", StringComparison.OrdinalIgnoreCase)) return "每日同种子";
        if (string.Equals(modeId, "MutatorChallenge", StringComparison.OrdinalIgnoreCase)) return "标准经典";
        if (string.Equals(modeId, "HextechAugments", StringComparison.OrdinalIgnoreCase)
            || string.Equals(modeId, "hextech", StringComparison.OrdinalIgnoreCase)
            || string.Equals(modeId, "hextech_augments", StringComparison.OrdinalIgnoreCase)) return "海克斯强化";
        if (string.Equals(modeId, "RandomTags", StringComparison.OrdinalIgnoreCase)) return "随机标签";
        if (string.Equals(modeId, "RandomSize", StringComparison.OrdinalIgnoreCase)) return "随机尺寸";
        if (string.Equals(modeId, "AllMini", StringComparison.OrdinalIgnoreCase)) return "全员迷你";
        if (string.Equals(modeId, "MultiEnchant", StringComparison.OrdinalIgnoreCase)) return "多重附魔";
        if (string.Equals(modeId, "BossRush", StringComparison.OrdinalIgnoreCase)) return "Boss 车轮战";
        if (string.Equals(modeId, "SandboxLab", StringComparison.OrdinalIgnoreCase)) return "沙盒实验室";
        return "标准经典";
    }

    internal static string GetPresetDisplayZh(string presetId)
    {
        if (string.Equals(presetId, "EnhancedFun", StringComparison.OrdinalIgnoreCase)) return "爽玩增强";
        if (string.Equals(presetId, "ExtremeRoguelike", StringComparison.OrdinalIgnoreCase)) return "极限肉鸽";
        if (string.Equals(presetId, "Custom", StringComparison.OrdinalIgnoreCase)) return "自定义调节";
        return "原版平衡";
    }

    /// <summary>生成三区块直观组合摘要（如「海克斯强化 · 无尽 · 爽玩增强 · 2 条词条」），清晰表达当前实际生效配置。</summary>
    internal static string FormatCombinedModeSummaryZh(CustomRunRuleSet rules)
    {
        if (rules == null) return "标准经典 · 原版平衡";
        rules.EnsureCollections();
        string normMode = CustomRunRuleSet.NormalizeUiPrimaryModeId(rules.SpecialModeId);
        string modeZh = GetModeDisplayZh(normMode, rules.PresetId);
        var parts = new List<string>(4) { modeZh };

        if (rules.IsEndlessEnabled && !modeZh.Contains("无尽"))
        {
            parts.Add($"无尽(至{rules.EndlessMaxDay}天)");
        }

        if (CustomRunRuleSet.ModeAllowsResourcePresets(normMode))
        {
            string presetZh = GetPresetDisplayZh(rules.PresetId);
            if (!string.Equals(rules.PresetId, "PureOfficial", StringComparison.OrdinalIgnoreCase)
                || (string.Equals(normMode, "Standard", StringComparison.OrdinalIgnoreCase) && !rules.IsEndlessEnabled && rules.MutatorIds.Count == 0))
            {
                parts.Add(presetZh);
            }
        }

        if (rules.MutatorIds.Count > 0 && CustomRunRuleSet.ModeAllowsFlavorAdjustments(normMode))
        {
            parts.Add($"{rules.MutatorIds.Count} 条词条");
        }

        return string.Join(" · ", parts);
    }

    /// <summary>判定指定玩法模式是否与锦标赛多人同步赛制冲突（冲突模式在锦标赛页签禁止选用）。</summary>
    internal static bool IsTournamentIncompatibleMode(string modeId)
    {
        if (string.IsNullOrWhiteSpace(modeId)) return false;
        return string.Equals(modeId, "SandboxLab", StringComparison.OrdinalIgnoreCase)
            || string.Equals(modeId, "BossRush", StringComparison.OrdinalIgnoreCase)
            || string.Equals(modeId, "DailyChallenge", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>翻译词条冲突组键为中文说明。</summary>
    internal static string TranslateConflictGroupZh(string conflictGroup)
    {
        if (string.IsNullOrWhiteSpace(conflictGroup)) return string.Empty;
        string key = conflictGroup.Trim();
        if (string.Equals(key, "pace", StringComparison.OrdinalIgnoreCase)) return "节奏组";
        if (string.Equals(key, "econ", StringComparison.OrdinalIgnoreCase)) return "经济组";
        if (string.Equals(key, "vitality", StringComparison.OrdinalIgnoreCase)) return "体魄组";
        if (string.Equals(key, "start", StringComparison.OrdinalIgnoreCase)) return "开局组";
        return key + "组";
    }

    /// <summary>格式化词条积分倍率增量（如 +0.25x / -0.1x / 0x）。</summary>
    internal static string FormatMutatorScoreDelta(double delta)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        if (delta > 0.0001) return "+" + delta.ToString("0.##", inv) + "x";
        if (delta < -0.0001) return delta.ToString("0.##", inv) + "x";
        return "0x";
    }

    /// <summary>格式化倒计时秒数为清晰纯中文文本。</summary>
    internal static string FormatCountdownZh(long remainingSeconds)
    {
        if (remainingSeconds <= 0) return "即将重置";
        long h = remainingSeconds / 3600;
        long m = (remainingSeconds % 3600) / 60;
        long s = remainingSeconds % 60;
        if (h > 0) return $"{h}时{m:00}分{s:00}秒";
        if (m > 0) return $"{m}分{s:00}秒";
        return $"{s}秒";
    }

    /// <summary>优先从服务端实时目录（含 Mod 词条）查找词条元数据，缺失时回落内置 14 条官方词条兜底表。</summary>
    internal static MutatorCatalogItem FindMutatorMetadata(string mutatorId, CustomRulesCatalog catalog)
    {
        if (string.IsNullOrWhiteSpace(mutatorId)) return null;
        string target = mutatorId.Trim();
        if (catalog?.Mutators != null)
        {
            for (int i = 0; i < catalog.Mutators.Count; i++)
            {
                var item = catalog.Mutators[i];
                if (item != null && string.Equals(item.Id, target, StringComparison.OrdinalIgnoreCase))
                    return item;
            }
        }
        for (int i = 0; i < FallbackOfficialMutators.Count; i++)
        {
            var fb = FallbackOfficialMutators[i];
            if (string.Equals(fb.Id, target, StringComparison.OrdinalIgnoreCase))
                return fb;
        }
        return null;
    }

    /// <summary>将词条 ID 格式化为「中文名（倍率 · 效果描述）」，杜绝锦标赛摘要与局内徽章裸显英文 ID。</summary>
    internal static string FormatMutatorDisplayWithDescZh(string mutatorId, CustomRulesCatalog catalog)
    {
        if (string.IsNullOrWhiteSpace(mutatorId)) return string.Empty;
        var meta = FindMutatorMetadata(mutatorId, catalog);
        if (meta == null) return mutatorId.Trim();
        string name = string.IsNullOrWhiteSpace(meta.NameZh) ? meta.Id : meta.NameZh;
        string delta = FormatMutatorScoreDelta(meta.ScoreMultiplierDelta);
        if (string.IsNullOrWhiteSpace(meta.DescZh))
            return $"{name}（{delta}）";
        return $"{name}（{delta}：{meta.DescZh}）";
    }

    /// <summary>计算无尽爬塔当前层数、动态倍率与里程碑提示文本（严格对齐服务端 EndlessTowerScaler 公式）。</summary>
    internal static string BuildEndlessProgressDetailZh(int day, int maxDay, int victories)
    {
        int clampedMax = Math.Clamp(maxDay, 11, 99);
        int clampedDay = Math.Clamp(Math.Max(1, day), 1, clampedMax);
        int k = Math.Max(0, clampedDay - 10);
        var inv = System.Globalization.CultureInfo.InvariantCulture;

        string line1 = $"无尽进度：第 {clampedDay}/{clampedMax} 层 · 已胜 {Math.Max(0, victories)} 场";
        if (k <= 0)
        {
            return $"{line1}\n第 11 层起激活高层缩放，下个里程碑：第 15 层";
        }

        double hpMult = Math.Min(120.0, 1.0 + 0.22 * k + 0.018 * k * k);
        double offMult = Math.Min(35.0, 1.0 + 0.14 * k + 0.008 * k * k);
        double cdrPct = Math.Min(0.40, (k / 5) * 0.04);
        string scalePart = cdrPct > 0.001
            ? $"高层缩放：敌血 {hpMult.ToString("0.##", inv)}x · 攻防 {offMult.ToString("0.##", inv)}x · 冷却 -{Math.Round(cdrPct * 100)}%"
            : $"高层缩放：敌血 {hpMult.ToString("0.##", inv)}x · 攻防 {offMult.ToString("0.##", inv)}x";

        bool isMilestone = clampedDay >= 15 && clampedDay % 5 == 0;
        string milestonePart;
        if (isMilestone)
        {
            int bonusGold = 10 + 2 * k;
            milestonePart = $"本层为里程碑层（+3 声望 / +{bonusGold} 金币）";
        }
        else
        {
            int nextM = clampedDay < 15 ? 15 : ((clampedDay / 5) + 1) * 5;
            milestonePart = nextM <= clampedMax
                ? $"下个里程碑：第 {nextM} 层（回声望与奖金）"
                : "已进入最终冲顶阶段";
        }
        return $"{line1}\n{scalePart}\n{milestonePart}";
    }

    /// <summary>计算 Boss 车轮战当前波次、倍率与超时终局风险提示（严格对齐服务端 BossRushCatalog 与 RunEngine 规则）。</summary>
    internal static string BuildBossRushProgressDetailZh(int day, int totalWaves, int victories, bool includeMilestonePvp, int? clearedWaves = null)
    {
        int target = Math.Clamp(totalWaves, 1, 30);
        int curDay = Math.Max(1, day);
        int deadlineDay = target + 5;
        int cleared = clearedWaves ?? Math.Max(0, victories);
        var inv = System.Globalization.CultureInfo.InvariantCulture;

        string waveName;
        double hpMult;
        double offMult;
        switch (curDay)
        {
            case 1: waveName = "初阶试炼 I"; hpMult = 0.45; offMult = 0.75; break;
            case 2: waveName = "初阶试炼 II"; hpMult = 0.60; offMult = 0.85; break;
            case 3: waveName = "初阶试炼 III"; hpMult = 0.75; offMult = 0.95; break;
            case 4: waveName = "中坚对决 I"; hpMult = 0.85; offMult = 1.00; break;
            case 5: waveName = "中坚对决 II · 巅峰试炼"; hpMult = 0.98; offMult = 1.05; break;
            case 6: waveName = "中坚对决 III"; hpMult = 1.10; offMult = 1.12; break;
            case 7: waveName = "传奇挑战 I"; hpMult = 1.15; offMult = 1.20; break;
            case 8: waveName = "传奇挑战 II"; hpMult = 1.30; offMult = 1.30; break;
            case 9: waveName = "传奇挑战 III"; hpMult = 1.45; offMult = 1.40; break;
            case 10: waveName = "终极守关 · 巅峰决战"; hpMult = 1.65; offMult = 1.55; break;
            default:
                int extra = Math.Max(1, curDay - 10);
                waveName = $"无尽首领第 {curDay} 波";
                hpMult = Math.Min(120.0, 1.65 + 0.30 * extra + 0.02 * extra * extra);
                offMult = Math.Min(35.0, 1.55 + 0.18 * extra + 0.01 * extra * extra);
                break;
        }

        string pvpTag = (includeMilestonePvp && curDay % 5 == 0) ? " · 本波含巅峰镜像 PvP" : string.Empty;
        string line1 = $"Boss 车轮：第 {curDay} 波「{waveName}」· 目标 {target} 波（已胜 {cleared}）";
        string line2 = $"首领倍率：血 {hpMult.ToString("0.##", inv)}x / 攻防 {offMult.ToString("0.##", inv)}x{pvpTag}";
        if (curDay > target)
        {
            return $"{line1}\n{line2}\n超时警示：第 {deadlineDay} 天后未清波将直接判负！";
        }
        return $"{line1}\n{line2}\n上限截止：第 {deadlineDay} 天前清满 {target} 波获胜";
    }

    internal static string TranslateTierZh(string tier)
    {
        if (string.IsNullOrWhiteSpace(tier)) return ResolveOfficialZh("Bronze", "青铜");
        if (string.Equals(tier, "Bronze", StringComparison.OrdinalIgnoreCase)) return ResolveOfficialZh("Bronze", "青铜");
        if (string.Equals(tier, "Silver", StringComparison.OrdinalIgnoreCase)) return ResolveOfficialZh("Silver", "白银");
        if (string.Equals(tier, "Gold", StringComparison.OrdinalIgnoreCase)) return ResolveOfficialZh("Gold", "黄金");
        if (string.Equals(tier, "Diamond", StringComparison.OrdinalIgnoreCase)) return ResolveOfficialZh("Diamond", "钻石");
        if (string.Equals(tier, "Legendary", StringComparison.OrdinalIgnoreCase)) return ResolveOfficialZh("Legendary", "传奇");
        return ResolveOfficialZh(tier, tier);
    }

    internal static string TranslateSizeZh(string size)
    {
        if (string.IsNullOrWhiteSpace(size)) return ResolveOfficialZh("Small", "小型");
        if (string.Equals(size, "Small", StringComparison.OrdinalIgnoreCase)) return ResolveOfficialZh("Small", "小型");
        if (string.Equals(size, "Medium", StringComparison.OrdinalIgnoreCase)) return ResolveOfficialZh("Medium", "中型");
        if (string.Equals(size, "Large", StringComparison.OrdinalIgnoreCase)) return ResolveOfficialZh("Large", "大型");
        return ResolveOfficialZh(size, size);
    }

    internal static string TranslateCardTypeZh(string cardType)
    {
        if (string.Equals(cardType, "Item", StringComparison.OrdinalIgnoreCase)) return "物品";
        if (string.Equals(cardType, "Skill", StringComparison.OrdinalIgnoreCase)) return "技能";
        return string.IsNullOrWhiteSpace(cardType) ? "卡牌" : cardType;
    }

    internal static RuleActivationSummary SummarizeRules(CustomRunRuleSet rules, bool isTournament)
    {
        if (rules == null)
        {
            return new RuleActivationSummary(false, false, 0, "经典官方");
        }
        rules.EnsureCollections();

        var tags = new List<string>(8);

        string normMode = CustomRunRuleSet.NormalizeUiPrimaryModeId(rules.SpecialModeId);
        string modeLabel = GetModeDisplayZh(normMode, rules.PresetId);
        if (!string.Equals(normMode, "Standard", StringComparison.OrdinalIgnoreCase))
        {
            tags.Add(modeLabel);
        }

        if (rules.IsEndlessEnabled)
        {
            tags.Add("无尽模式");
        }

        if (CustomRunRuleSet.ModeAllowsResourcePresets(normMode)
            && !string.Equals(rules.PresetId, "PureOfficial", StringComparison.OrdinalIgnoreCase))
        {
            tags.Add(GetPresetDisplayZh(rules.PresetId));
        }

        if (rules.MutatorIds.Count > 0)
        {
            tags.Add($"词条×{rules.MutatorIds.Count}");
        }

        if (rules.StartingOfficialEventIds.Count > 0)
        {
            tags.Add($"官方活动×{rules.StartingOfficialEventIds.Count}");
        }

        if (rules.AllowMultiplePartnerPortals)
        {
            tags.Add("多搭档杂交");
        }

        int archCount = CountBits(rules.SelectedArchetypeMask);
        if (archCount > 0)
        {
            tags.Add($"流派倾向×{archCount}");
        }

        if (rules.StartingGold != 15 || rules.StartingIncome != 5 || rules.StartingExperience != 2
            || rules.StartingPrestige != 20 || rules.StartingHealth != 300)
        {
            tags.Add("开局预设");
        }

        int cardCount = rules.StartingItems.Count + rules.StartingSkills.Count;
        if (cardCount > 0)
        {
            tags.Add($"固定发牌×{cardCount}");
        }

        if (!rules.MonsterLootChooseOne)
        {
            tags.Add("野怪单掉");
        }

        if (rules.MirrorLootEnabled)
        {
            tags.Add("夺舍镜像");
        }

        if (rules.MutatorIds.Exists(id => string.Equals(id, "all_enchanted", StringComparison.OrdinalIgnoreCase))
            && rules.AllEnchantedMaxSlots != 2)
        {
            tags.Add($"万物附魔×{Math.Clamp(rules.AllEnchantedMaxSlots, 1, 5)}槽");
        }

        if (string.Equals(rules.SpecialModeId, "AllMini", StringComparison.OrdinalIgnoreCase)
            && string.Equals(rules.AllMiniSizePolicy, "ForceSmall", StringComparison.OrdinalIgnoreCase))
        {
            tags.Add("全员1格");
        }

        bool hasMultOverride = false;
        foreach (var kv in rules.EncounterCategoryMultipliers)
        {
            if (Math.Abs(kv.Value - 1.0) > 0.001)
            {
                hasMultOverride = true;
                break;
            }
        }
        if (hasMultOverride || rules.BannedEncounterIds.Count > 0)
        {
            tags.Add("事件调整");
        }

        if (rules.MonsterLootBonusChoices > 0 || rules.MonsterLootTierBonus > 0
            || Math.Abs(rules.ShopHighTierBonusPct) > 0.01
            || Math.Abs(rules.ShopPriceMultiplier - 1.0) > 0.01
            || Math.Abs(rules.EnemyStatMultiplier - 1.0) > 0.01
            || Math.Abs(rules.ArchetypeWeightMultiplier - 2.0) > 0.01
            || Math.Abs(rules.ArchetypeMultiMatchCap - 3.0) > 0.01
            || rules.DisableFatesRevive)
        {
            tags.Add("进阶调参");
        }

        if (!isTournament)
        {
            // 每日挑战用当天官方种子，自填的种子不生效，就不标了
            bool isDaily = string.Equals(rules.SpecialModeId, "DailyChallenge", StringComparison.OrdinalIgnoreCase);
            if (!isDaily && !string.IsNullOrWhiteSpace(rules.CustomSeedText)) tags.Add("固定种子");
            if (rules.UsesFixedLineup) tags.Add("固定对手方案");
        }

        if (isTournament && (rules.PlayerCap != 8 || !rules.BotNonLethalPrestigeLock
                             || !rules.HumanMatchEvery4Rounds || !rules.LastHumanStandingMode
                             || !rules.AllowTendencySelection))
        {
            tags.Add(rules.PlayerCap != 8 ? $"{rules.PlayerCap}人赛制" : "赛制调整");
        }

        bool powerMod = rules.ComputeCustomPowerModified();
        bool customActive = tags.Count > 0;
        string summary = customActive ? string.Join(" / ", tags) : "经典官方";
        return new RuleActivationSummary(customActive, powerMod, tags.Count, summary);
    }

    internal static readonly string[] Tiers = { "Bronze", "Silver", "Gold", "Diamond", "Legendary" };
    internal static readonly string[] TierLabelsZh = { "青铜", "白银", "黄金", "钻石", "传奇" };

    internal static readonly string[] LeaderboardBoardKeys =
    {
        "endless",
        "boss_rush",
        "daily:today",
        "ranked",
        "mutator",
        "hextech",
        "cross_hero",
        "tournament",
    };

    internal static readonly (string Key, string LabelZh)[] LeaderboardBoards =
    {
        ("endless", "无尽爬塔榜"),
        ("boss_rush", "Boss车轮榜"),
        ("daily:today", "每日挑战榜"),
        ("ranked", "赛季排位榜"),
        ("mutator", "肉鸽词条榜"),
        ("hextech", "海克斯强化榜"),
        ("cross_hero", "跨职业大乱斗榜"),
        ("tournament", "锦标赛冠军榜"),
    };

    // 兜底译名严格对齐官方 zh-CN.bytes；运行时优先通过 ResolveOfficialZh 实时查游戏内 LocalizationService 预载表自动同步官方更新
    // 包含现行官方有效的 13 种附魔与迷你（Tiny，缩小体积机制）（+无附魔）；Mystical / Ethereal 为废弃零效果附魔，不向玩家选择器暴露
    private static readonly (string Key, string LabelZh)[] Enchantments =
    {
        ("", "无附魔"),
        ("Fiery", "炽焰"),
        ("Toxic", "毒素"),
        ("Shielded", "护盾"),
        ("Heavy", "沉重"),
        ("Icy", "寒冰"),
        ("Turbo", "疾速"),
        ("Restorative", "回复"),
        ("Deadly", "致命"),
        ("Golden", "黄金"),
        ("Radiant", "辉耀"),
        ("Obsidian", "黑曜石"),
        ("Shiny", "闪亮"),
        ("Mossy", "长青"),
        ("Tiny", "迷你"),
    };

    // 历史/废弃附魔中文兜底映射：仅供反序列化展示旧规则/旧存档及官方译名查表，不参与玩家附魔选择器
    private static readonly Dictionary<string, string> LegacyEnchantmentFallbackZh = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Mystical"] = "神秘",
        ["Ethereal"] = "空灵",
    };

    private static readonly (string Key, string ShortZh)[] QuickSwitchHeroes =
    {
        ("Vanessa", "瓦内莎"),
        ("Pygmalien", "皮格马利翁"),
        ("Dooley", "杜利"),
        ("Mak", "马克"),
        ("Jules", "朱尔斯"),
        ("Stelle", "斯黛尔"),
        ("Karnok", "卡诺克"),
        ("Hero8", "双龙"),
    };

    private static readonly Dictionary<string, string> HeroNameZh = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Vanessa"] = "瓦内莎",
        ["Pygmalien"] = "皮格马利翁",
        ["Dooley"] = "杜利",
        ["Mak"] = "马克",
        ["Stelle"] = "斯黛尔",
        ["Jules"] = "朱尔斯",
        ["Karnok"] = "卡诺克",
        ["Hero8"] = "双龙",
        ["Common"] = "通用",
    };

    /// <summary>
    /// 优先从游戏运行期预载的官方 zh-CN.bytes 词库查中文译名；仅当词库尚未就绪或官方未收录该键（如 Hero8 / Common）时回退静态兜底表。
    /// </summary>
    internal static string ResolveOfficialZh(string englishKey, string fallbackZh)
    {
        if (!string.IsNullOrEmpty(englishKey)
            && Modules.VanillaRuntimeHotpathPatches.TryLookupOfficialTranslation(englishKey, out string official)
            && !string.IsNullOrWhiteSpace(official))
        {
            return official;
        }
        return fallbackZh;
    }

    internal static string GetEnchantDisplayZh(int index)
    {
        int clamped = Math.Clamp(index, 0, Enchantments.Length - 1);
        var entry = Enchantments[clamped];
        return string.IsNullOrEmpty(entry.Key)
            ? entry.LabelZh
            : ResolveOfficialZh(entry.Key, entry.LabelZh);
    }

    /// <summary>内置 14 条官方肉鸽突变词条兜底元数据（服务端目录就绪前或冷恢复场景仍可清晰展示中文名与量化描述）。</summary>
    private static readonly List<MutatorCatalogItem> FallbackOfficialMutators = new()
    {
        new() { Id = "turbo_frenzy", NameZh = "极速狂潮", DescZh = "全员物品冷却 -35%（下限 500ms），沙暴提前 5 秒启动", ConflictGroup = "pace", ScoreMultiplierDelta = 0.25, IsPositive = false, Source = "official" },
        new() { Id = "all_enchanted", NameZh = "万物附魔", DescZh = "商店、战利品、奇遇生成的所有物品 100% 附带合法随机附魔", ConflictGroup = null, ScoreMultiplierDelta = 0.15, IsPositive = true, Source = "official" },
        new() { Id = "double_economy", NameZh = "双倍经济", DescZh = "初始金币、每日收入、战斗与卖卡金币全部 ×2，物价不变", ConflictGroup = "econ", ScoreMultiplierDelta = -0.10, IsPositive = true, Source = "official" },
        new() { Id = "glass_cannon", NameZh = "玻璃大炮", DescZh = "双方生命上限 -40%，所有伤害、灼烧与剧毒施加量 +80%", ConflictGroup = "vitality", ScoreMultiplierDelta = 0.35, IsPositive = false, Source = "official" },
        new() { Id = "golden_start", NameZh = "全金开局", DescZh = "Day 1 解锁 8 格手牌，自动发放 2 件随机 Gold 物品与 1 个 Gold 技能", ConflictGroup = "start", ScoreMultiplierDelta = -0.15, IsPositive = true, Source = "official" },
        new() { Id = "shop_half_off", NameZh = "商店全折", DescZh = "商人买价统一 5 折（最低 1 金），刷新费用 -50%", ConflictGroup = "econ", ScoreMultiplierDelta = -0.10, IsPositive = true, Source = "official" },
        new() { Id = "double_trigger", NameZh = "双倍触发", DescZh = "全员所有主动物品默认 Multicast +1（单卡额外加成封顶 +2）", ConflictGroup = null, ScoreMultiplierDelta = 0.30, IsPositive = true, Source = "official" },
        new() { Id = "blood_market", NameZh = "血色黑市", DescZh = "商店刷新 0 金币，但每次刷新消耗 5% 当前生命上限（下限 50 HP）", ConflictGroup = "econ", ScoreMultiplierDelta = 0.25, IsPositive = false, Source = "official" },
        new() { Id = "titan_vitality", NameZh = "泰坦巨躯", DescZh = "双方生命上限 ×2.5，护盾与再生效能 +50%，沙暴延后 10 秒", ConflictGroup = "vitality", ScoreMultiplierDelta = 0.20, IsPositive = true, Source = "official" },
        new() { Id = "crit_overload", NameZh = "暴击过载", DescZh = "全员基础暴击率 +50%，暴击倍率由 200% 提升至 275%", ConflictGroup = null, ScoreMultiplierDelta = 0.25, IsPositive = true, Source = "official" },
        new() { Id = "frozen_wasteland", NameZh = "冰霜荒原", DescZh = "战斗每 4 秒随机冻结双方各 1 件未冻结物品 1.0 秒", ConflictGroup = null, ScoreMultiplierDelta = 0.30, IsPositive = false, Source = "official" },
        new() { Id = "event_carnival", NameZh = "奇遇狂欢", DescZh = "白昼奇遇事件与附魔/升阶祭坛出现权重 ×2.5", ConflictGroup = null, ScoreMultiplierDelta = 0.15, IsPositive = true, Source = "official" },
        new() { Id = "ironman_no_fates", NameZh = "铁人无悔", DescZh = "禁用 Fates 濒死复活、初始声望降为 10", ConflictGroup = null, ScoreMultiplierDelta = 0.60, IsPositive = false, Source = "official" },
        new() { Id = "cross_hero_chaos", NameZh = "跨界异变", DescZh = "每家常规商店额外混入 1~2 件跨英雄高阶物品", ConflictGroup = null, ScoreMultiplierDelta = 0.20, IsPositive = true, Source = "official" },
    };

    private static readonly List<EncounterCategoryEntry> FallbackEncounterCategories = new()
    {
        new() { Key = "PedestalEnchant", GroupZh = "祭坛强化", NameZh = "指定附魔祭坛", DefaultMult = 1.0 },
        new() { Key = "PedestalEnchantRandom", GroupZh = "祭坛强化", NameZh = "随机附魔祭坛", DefaultMult = 1.0 },
        new() { Key = "PedestalUpgrade", GroupZh = "祭坛强化", NameZh = "升阶改造祭坛", DefaultMult = 1.0 },
        new() { Key = "EventCultAndMystery", GroupZh = "奇遇事件", NameZh = "邪教与神秘事件", DefaultMult = 1.0 },
        new() { Key = "EventExpeditionAgent", GroupZh = "奇遇事件", NameZh = "探险与特工事件", DefaultMult = 1.0 },
        new() { Key = "EventEconomyStats", GroupZh = "奇遇事件", NameZh = "经济与属性事件", DefaultMult = 1.0 },
        new() { Key = "EventFreeDealTransform", GroupZh = "奇遇事件", NameZh = "免费交易与变形事件", DefaultMult = 1.0 },
        new() { Key = "MerchantItems", GroupZh = "商店商人", NameZh = "常规物品商人", DefaultMult = 1.0 },
        new() { Key = "MerchantSkillsRare", GroupZh = "商店商人", NameZh = "技能与稀有商人", DefaultMult = 1.0 },
        new() { Key = "Monsters", GroupZh = "野怪战斗", NameZh = "PvE 野怪遭遇", DefaultMult = 1.0 },
    };
}

internal sealed class RandomTagCountWeightsDto
{
    [JsonProperty("weight1")] public int Weight1 { get; set; } = 34;
    [JsonProperty("weight2")] public int Weight2 { get; set; } = 33;
    [JsonProperty("weight3")] public int Weight3 { get; set; } = 33;

    [JsonIgnore]
    public bool IsDefault => Weight1 == 34 && Weight2 == 33 && Weight3 == 33;

    public void NormalizeInPlace()
    {
        Weight1 = Math.Clamp(Weight1, 0, 100);
        Weight2 = Math.Clamp(Weight2, 0, 100);
        Weight3 = Math.Clamp(Weight3, 0, 100);
        if (Weight1 + Weight2 + Weight3 <= 0)
        {
            Weight1 = 34;
            Weight2 = 33;
            Weight3 = 33;
        }
    }

    public string FormatSummaryZh()
    {
        NormalizeInPlace();
        double sum = Weight1 + Weight2 + Weight3;
        int p1 = (int)Math.Round(Weight1 * 100.0 / sum);
        int p2 = (int)Math.Round(Weight2 * 100.0 / sum);
        int p3 = Math.Max(0, 100 - p1 - p2);
        string tag = IsDefault ? "默认均衡（计入幽灵池与榜单）" : "自定义权重（独立局，不入榜单/幽灵池）";
        return $"当前 1/2/3 标签占比：{p1}% / {p2}% / {p3}% · {tag}";
    }
}
