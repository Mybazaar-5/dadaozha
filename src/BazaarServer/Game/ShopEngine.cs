using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Text.Json;
using BazaarCore.Combat;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Mods;
using BazaarCore.Runtime;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarGameShared.Infra.Messages.GameSimEvents;
using BazaarServer.Data;

namespace BazaarServer.Game;

/// <summary>
/// 战败按伤比例折算结果（供 RunEngine 与战斗金币/经验跳字展示使用）。
/// </summary>
public readonly record struct MonsterDefeatRewardResult(
    double DamageRatio,
    int GoldAwarded,
    int XpAwarded,
    int BaseCombatGold,
    int BaseCombatXp,
    int BaseDefeatGold,
    int BaseDefeatXp);

/// <summary>
/// 商店 / 遭遇 / 升级 / 战利品 发牌引擎。
///
/// 严格遵循客户端反编译状态机协议：
///   · 候选卡一律设置 Owner = null, Socket = null, Section = null，并通过 GameSimEventCardDealt 下发，
///     且严格保留模板真实 ECardType（Item / Skill / EncounterStep / EventEncounter / PedestalEncounter / CombatEncounter）。
///   · Choice 态专用于选遭遇（CanExit = false）；
///     选中商人或事件后切 Encounter 态（携带真实 CurrentEncounterId 及完整的 SelectionContextRules）。
/// </summary>
public sealed class ShopEngine
{
    public const string Hour6PvpCardId = "f39e9af2-989b-41f8-b212-5333415edd23";
    public const string NufuEncounterId = "210003fa-a20d-4ad1-9ada-d5fad5bf9f89";
    public const string TinyFurryCreatureEncounterId = "54b6cf27-ab0f-4a57-bb0a-83c08de10d5a";
    public const string WishingFountainEncounterId = "3212ade4-8e23-49cd-b9b5-f729280ba0b5";
    public const float MerchantItemDiscountChance = 0.12f;
    public const int MerchantItemDiscountPercent = 25;
    public const int EmptyFreeDealFallbackGold = 3;
    public const uint UnlimitedRerollsCount = 999;
    public const int MaxMonsterLootSlotsPerPage = 10;
    public const int MaxShelfSlotWidth = 10;

    /// <summary>分页怪物战利品自选模式下的单张候选战利品元数据（完整透传 IsTiny）。</summary>
    public sealed record MonsterLootCandidate(
        CardPool.CardTemplate Template,
        ETier Tier,
        string? Enchantment,
        int SlotCost,
        bool IsTiny = false);

    /// <summary>商人货架单卡 25% 折扣绿标元信息（与 BuyPrice 协同生效，Reroll 时随货架清空重掷）。</summary>
    public sealed record MerchantDiscountInfo(
        string InstanceId,
        string TemplateId,
        int BasePrice,
        int DiscountedPrice,
        int DiscountPercent,
        double PriceMultiplier);

    // 官方各英雄开局房间/包模板 ID（均以白名单验证为终准）
    private static readonly IReadOnlyDictionary<EHero, string> HeroStarterEncounterIds =
        new Dictionary<EHero, string>
        {
            [EHero.Pygmalien] = "5df1c571-e80e-492d-ae4c-78e4fb1e1ee8", // Pygmalien's Loft (Start Skill)
            [EHero.Dooley] = "69bc6d15-487a-43cd-9b7f-d0652853d991",    // Dooley's Crib (Start Run)
            [EHero.Mak] = "054e937d-553e-41a5-951b-62550f870f93",       // Zosima (Level Up)（S21 移除 Mak's Laboratory，改用资产完备的 Mak 技能遭遇）
            [EHero.Stelle] = "210003fa-a20d-4ad1-9ada-d5fad5bf9f89",    // Nufu（S21 移除 Stelle's Workshop，改用资产完备的通用技能遭遇）
            [EHero.Jules] = "c4e01347-bcbc-e164-c848-544774f80599",     // Nonna (Jules 专属资产有效技能开局)
            // Vanessa's Quarters (6e33409d / b10b084f) 的 ArtKey (c85a98b4c88018cd07424b5007424b50) 缺失于 catalog.bin，
            // 在 ResolveValidStarterEncounterId 中将被白名单自动拦下并切往 Nufu，同时仍复用 6e33409d 的精选技能列表，避免客户端 InvalidKeyException。
            [EHero.Vanessa] = "6e33409d-d390-4764-969f-f96e96629213",
            [EHero.Karnok] = "de175e34-df34-4581-a13a-46767e1c7c6b",  // Kelsa (Level Up)（Karnok 官方资产有效技能开局）
            [EHero.Hero8] = "d33129a9-5df2-47e5-9b6a-7469743fe5a8",     // The Dragons' Hideout
        };

    private const string DooleyCoreInitializationId = "1596d1df-e943-48b4-bfc6-df2edb9dfe55";
    private const string DooleyCribEncounterId = "2e0acd01-e0b2-4c0d-a7aa-84914c0cbb94";
    private const string VanessaCuratedSkillListId = "6e33409d-d390-4764-969f-f96e96629213";

    private static readonly string[] ValidRandomEnchantments =
    [
        "Heavy", "Icy", "Turbo", "Shielded", "Restorative", "Toxic", "Fiery", "Deadly", "Radiant", "Obsidian"
    ];

    private readonly RunState _run;
    private readonly CardPool _pool;
    private readonly GameDataRepository _repo;
    private readonly TierChances _chances;
    private RunRandom? _rr;
    private readonly Dictionary<string, MerchantDiscountInfo> _activeShelfDiscounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<List<MonsterLootCandidate>> _monsterLootPages = new();
    private CardArchetypeIndex? _cachedArchetypeIndex;

    /// <summary>本局统一随机数入口（RunEngine 注入共享实例；独立 new ShopEngine 的单测惰性创建）。</summary>
    public RunRandom Rng
    {
        get => _rr ??= new RunRandom(_run);
        set => _rr = value;
    }

    /// <summary>V4 可选历史图鉴目录引用（供档案馆 H2 PreRollHistoricalRevisions 商店预掷历史旧版使用）。</summary>
    public HistoricalCardCatalog? HistoricalCatalog { get; set; }

    /// <summary>V4 奇境商店预抽历史版本（PreRollHistoricalRevisions）改写 HistoricalCardOverrides 后回调 RunEngine 刷新仓库与全盘重绑。</summary>
    public Action? OnHistoricalOverridesMutated { get; set; }

    /// <summary>判定指定商店规则是否声明了奇境商品商店模式（而非仅用于 TagBlindChoice 的候选标签池）。</summary>
    public static bool IsShopRulesMerchant(EncounterShopRules? shopRules)
        => shopRules != null && (
            shopRules.BlindBoxCards
            || shopRules.FreeRerolls > 0
            || shopRules.DiscountPct > 0
            || shopRules.PurchaseDirectToStash
            || shopRules.PreRollHistoricalRevisions
            || shopRules.CrossHeroRatio > 0.0);

    public ShopEngine(RunState run, CardPool pool, GameDataRepository repo)
    {
        _run = run;
        _pool = pool;
        _repo = repo;
        _chances = pool.CreateTierChances();
        RestoreMonsterLootPagesFromRun();
        RestoreActiveShelfDiscountsFromRun();
    }

    /// <summary>P1-33 / D2-P1-14：从 RunState.ActiveShelfDiscounts 与显式 ActiveShelfOriginalPrices 恢复持久化折扣缓存（彻底消除反推 origPrice = discountedPrice + 1 失真）。</summary>
    public void RestoreActiveShelfDiscountsFromRun()
    {
        _activeShelfDiscounts.Clear();
        if (_run.ActiveShelfDiscounts.Count == 0)
            return;

        foreach (var (instanceId, discountedPrice) in _run.ActiveShelfDiscounts)
        {
            if (!_run.Cards.TryGetValue(instanceId, out var entry) || entry.Owner != null)
                continue;

            int origPrice;
            if (_run.ActiveShelfOriginalPrices.TryGetValue(instanceId, out int recordedOrig) && recordedOrig > discountedPrice)
            {
                origPrice = recordedOrig;
            }
            else if (entry.CoreCard != null)
            {
                // 兼容历史旧快照（无 ActiveShelfOriginalPrices）：先暂拆 HourMult["BuyPrice"] 计算真实未打折原价，再无损放回
                bool hadHourBuyMult = entry.CoreCard.HourMult.TryGetValue("BuyPrice", out double savedBuyMult);
                if (hadHourBuyMult)
                    entry.CoreCard.HourMult.Remove("BuyPrice");
                int computedUnscaled = RunState.ComputeCardBuyPrice(entry, entry.CoreCard, _repo.GameMode.StandardPrices);
                if (hadHourBuyMult)
                    entry.CoreCard.HourMult["BuyPrice"] = savedBuyMult;
                origPrice = Math.Max(discountedPrice + 1, computedUnscaled);
            }
            else
            {
                origPrice = Math.Max(discountedPrice + 1, entry.Attributes.GetValueOrDefault(ECardAttributeType.BuyPrice, discountedPrice));
            }
            if (!_run.ActiveShelfOriginalPrices.ContainsKey(instanceId) &&
                entry.Attributes.TryGetValue(ECardAttributeType.BuyPrice, out int curPrice) && curPrice > discountedPrice)
            {
                origPrice = curPrice;
            }

            int pct = origPrice > 0
                ? Math.Clamp((int)Math.Round((1.0 - (double)discountedPrice / origPrice) * 100.0), 1, 99)
                : MerchantItemDiscountPercent;
            double mult = origPrice > 0 ? Math.Clamp((double)discountedPrice / origPrice, 0.01, 1.0) : (1.0 - pct / 100.0);
            if (entry.CoreCard != null && !entry.CoreCard.HourMult.ContainsKey("BuyPrice"))
            {
                entry.CoreCard.HourMult["BuyPrice"] = mult;
            }
            entry.Attributes[ECardAttributeType.BuyPrice] = discountedPrice;
            _activeShelfDiscounts[instanceId] = new MerchantDiscountInfo(
                instanceId,
                entry.TemplateId.ToString(),
                origPrice,
                discountedPrice,
                pct,
                mult);
        }
    }

    /// <summary>P1-18：计算玩家当前生效的刷新费用减免值 RerollCostModifier（官方 GameData.db 约定正数表示降费，如 Arbitrage / Cloche Hat；含基础 + 光环 + 限时层，杜绝重复叠算）。</summary>
    public int GetEffectiveRerollCostModifier()
    {
        if (_run.PlayerAttributes.TryGetValue(EPlayerAttributeType.RerollCostModifier, out int effectiveAttr) &&
            effectiveAttr != 0)
        {
            return effectiveAttr;
        }
        double baseVal = _run.BasePlayerAttributes.GetValueOrDefault("RerollCostModifier", 0.0);
        double add = _run.PlayerAuraAdd.GetValueOrDefault("RerollCostModifier", 0.0)
                   + _run.PlayerHourAdd.GetValueOrDefault("RerollCostModifier", 0.0)
                   + _run.PlayerDayAdd.GetValueOrDefault("RerollCostModifier", 0.0);
        double addMult = _run.PlayerAuraAdditiveMult.GetValueOrDefault("RerollCostModifier", 0.0)
                       + _run.PlayerHourAdditiveMult.GetValueOrDefault("RerollCostModifier", 0.0)
                       + _run.PlayerDayAdditiveMult.GetValueOrDefault("RerollCostModifier", 0.0);
        double pureMult = _run.PlayerAuraMult.GetValueOrDefault("RerollCostModifier", 1.0)
                        * _run.PlayerHourMult.GetValueOrDefault("RerollCostModifier", 1.0)
                        * _run.PlayerDayMult.GetValueOrDefault("RerollCostModifier", 1.0);
        double effectiveMult = Math.Max(0.0, 1.0 + addMult) * pureMult;
        return (int)Math.Round((baseVal + add) * effectiveMult);
    }

    /// <summary>P1-18：对刷新原始基价减去玩家 RerollCostModifier 减免（如 Arbitrage / Cloche Hat，官方均为正向 Add）并叠加海克斯差值，下限钳制为 0。</summary>
    public uint ComputeEffectiveRerollCost(uint baseCost)
    {
        if (_run.FreeFirstShopRerollPending || _run.PendingShopFreeRerollsRemaining > 0)
            return 0;

        var effectiveCustomRules = ActiveRules ?? _run.CustomRules;
        if (effectiveCustomRules != null)
        {
            if ((effectiveCustomRules.IsSandboxRun && effectiveCustomRules.SandboxFreeInfiniteReroll) ||
                effectiveCustomRules.HasMutator(MutatorCatalog.BloodMarket))
            {
                return 0;
            }
        }
        int adjusted = (int)baseCost - GetEffectiveRerollCostModifier() + ResolveActiveHextechSummary().ShopRerollCostDelta;
        return (uint)Math.Max(0, adjusted);
    }

    /// <summary>P1-18 / P2-14：在局外光环重算或刷新前按当前 BaseRerollCost + RerollCostModifier 重新同步 _run.RerollCost，费用变更时自动发射 RerollCostChanged。</summary>
    public bool RefreshEffectiveRerollCost(List<IGameSimEvent>? events = null)
    {
        if (_run.RerollsRemaining == 0)
            return false;
        if (_run.SelectionRules?.RerollRules == null && !_run.BaseRerollCost.HasValue)
            return false;
        if (!_run.BaseRerollCost.HasValue)
            _run.BaseRerollCost = _run.RerollCost;
        uint nextCost = ComputeEffectiveRerollCost(_run.BaseRerollCost.Value);
        return _run.SetRerollCost(nextCost, events);
    }

    /// <summary>
    /// 为每日同种子挑战（DailyChallenge）或固定种子对局按流标签派生互不干扰的子种子 RNG，
    /// 保证同日全服玩家在同一时间点的遭遇/商店/野怪/升级序列完全一致且不受刷新次数偏移。
    /// </summary>
    private Random ResolveStreamRng(string streamTag, int index = 0)
    {
        var s = Rng.Stream(streamTag, index);
        if (s != null) return s;

        var rules = ActiveRules ?? _run.CustomRules;
        if (rules != null && (rules.SpecialModeId == ESpecialModeId.DailyChallenge || rules.FixedRunSeed.HasValue))
        {
            int masterSeed = rules.FixedRunSeed
                ?? DailyChallengeSeedGenerator.ComputeMasterSeed(
                    rules.DailyChallengeDate ?? DailyChallengeSeedGenerator.GetTodayDateKeyUtc8());
            int day = (int)_run.Day;
            int hour = (int)_run.Hour;
            int stamp = day * 100 + hour;
            if (_run.StreamOccurrenceStamp != stamp)
            {
                _run.StreamOccurrences.Clear();
                _run.StreamOccurrenceStamp = stamp;
            }
            string key = $"{streamTag}|{index}";
            int occ = _run.StreamOccurrences.TryGetValue(key, out int n) ? n : 0;
            _run.StreamOccurrences[key] = occ + 1;
            string effTag = occ == 0 ? streamTag : $"{streamTag}#{occ}";
            return DailyChallengeSeedGenerator.CreateStreamRng(masterSeed, effTag, day, hour, index);
        }
        return Rng.Main;
    }

    /// <summary>
    /// 零借壳解析可安全写入 MessagePack 的合法模板 GUID：
    /// 原版卡与原位 Patch 卡原样返回自身 GUID；系统海克斯与 Mod 自定义卡确定性映射为独立 RFC 4122 UUIDv5，
    /// 回传 <paramref name="customCardId"/> 并递增绑定版本号，绝不再借壳回退到其他原版卡。
    /// </summary>
    private Guid ResolveWireTemplateGuid(string logicalTemplateId, out string? customCardId)
    {
        customCardId = null;
        if (string.IsNullOrWhiteSpace(logicalTemplateId))
            return Guid.Empty;

        var poolTpl = _pool.Get(logicalTemplateId);
        // P0-25：原位 Patch 卡绝不误判为自定义卡，亦不递增 VisualBindingsRevision
        if (poolTpl != null && poolTpl.IsPatchOverride)
        {
            if (Guid.TryParse(logicalTemplateId, out var patchDirect) && patchDirect != Guid.Empty)
                return patchDirect;
        }

        string safeWireId = _pool.ResolveSafeWireTemplateId(logicalTemplateId);
        if (!Guid.TryParse(safeWireId, out var wireGuid) || wireGuid == Guid.Empty)
            wireGuid = StandaloneCardIdentity.ResolveWireGuid(logicalTemplateId);

        customCardId = RunState.ResolveCustomCardId(logicalTemplateId, wireGuid, poolTpl);
        if (customCardId != null)
            _run.VisualBindingsRevision++;

        return wireGuid;
    }

    internal static bool IsDeprecatedEnchantmentName(string? name)
        => string.Equals(name, "Ethereal", StringComparison.OrdinalIgnoreCase)
           || string.Equals(name, "Mystical", StringComparison.OrdinalIgnoreCase);

    public static bool HasLegalEnchantment(BazaarCore.Models.CardTemplate? coreTpl)
    {
        if (coreTpl?.Enchantments is not { Count: > 0 } supported)
            return false;
        for (int i = 0; i < EnchantmentNames.All.Length; i++)
        {
            if (supported.ContainsKey(EnchantmentNames.All[i]))
                return true;
        }
        foreach (string key in supported.Keys)
        {
            if (!IsDeprecatedEnchantmentName(key))
                return true;
        }
        return false;
    }

    public static string? PickRandomLegalEnchantment(
        BazaarCore.Models.CardTemplate? coreTpl,
        Random rng,
        IReadOnlyCollection<string>? excludeEnchantments = null)
    {
        if (coreTpl != null)
        {
            if (coreTpl.Enchantments is not { Count: > 0 } supported)
                return null;
            bool IsExcluded(string name)
            {
                if (excludeEnchantments == null || excludeEnchantments.Count == 0) return false;
                foreach (var ex in excludeEnchantments)
                {
                    if (string.Equals(ex, name, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                return false;
            }
            var eligible = new List<string>(supported.Count);
            for (int i = 0; i < EnchantmentNames.All.Length; i++)
            {
                string e = EnchantmentNames.All[i];
                if (supported.ContainsKey(e) && !IsExcluded(e))
                    eligible.Add(e);
            }
            if (eligible.Count > 0)
                return eligible[rng.Next(eligible.Count)];
            var customKeys = supported.Keys
                .Where(k => !IsDeprecatedEnchantmentName(k) && !IsExcluded(k))
                .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
                .ToList();
            return customKeys.Count > 0 ? customKeys[rng.Next(customKeys.Count)] : null;
        }
        return null;
    }

    private HextechActiveSummary ResolveActiveHextechSummary()
        => _run.ActiveHextechIds.Count > 0
            ? HextechAugmentCatalog.ResolveSummary(_run.ActiveHextechIds)
            : HextechActiveSummary.Empty;

    public void ApplyModeAndMutatorModifiersToEntry(RunState.CardEntry entry, bool isFree, bool isMerchant, Random rng)
        => ApplyModeAndMutatorModifiersToEntryCore(entry, isFree, isMerchant, rng, preResolvedHexSummary: null, preResolvedMutatorShopMult: null, sharedPreview: null, needsDeferredShelfSync: false);

    private void ApplyModeAndMutatorModifiersToEntryCore(
        RunState.CardEntry entry,
        bool isFree,
        bool isMerchant,
        Random rng,
        HextechActiveSummary? preResolvedHexSummary,
        double? preResolvedMutatorShopMult,
        PlayerState? sharedPreview,
        bool needsDeferredShelfSync)
    {
        var rules = ActiveRules ?? _run.CustomRules;
        var hexSummary = preResolvedHexSummary ?? ResolveActiveHextechSummary();
        bool enchantedNow = false;
        if (rules != null || _run.ActiveHextechIds.Count > 0)
        {
            // 1. 万物附魔（all_enchanted）或海克斯附魔概率（秘法锻造 50% / 棱彩军械库 100%）
            if (entry.Type == ECardType.Item && !entry.Enchantment.HasValue)
            {
                bool shouldEnchant = (rules?.HasMutator(MutatorCatalog.AllEnchanted) == true)
                    || hexSummary.ShopEnchantChance >= 1.0 - 1e-9
                    || (hexSummary.ShopEnchantChance > 0.0 && rng.NextDouble() < hexSummary.ShopEnchantChance);
                if (shouldEnchant)
                {
                    var coreTpl = entry.CoreCard?.Template ?? _repo.GetCard(RunState.ResolveCoreTemplateId(entry));
                    string? chosenEnch = PickRandomLegalEnchantment(coreTpl, rng);
                    if (!string.IsNullOrWhiteSpace(chosenEnch))
                    {
                        ApplyOptionalEnchantment(entry, chosenEnch, sharedPreview, isFreeOverride: isFree);
                        enchantedNow = true;
                    }
                }
            }
        }

        // G-12（#5568-#5579）：若创建阶段为避免“先算无附魔再算附魔”延迟了局部光环同步，但本卡未触发附魔，在此补跑单次同步确保属性/价格完整
        if (needsDeferredShelfSync && !enchantedNow && entry.CoreCard != null)
        {
            ApplyLocalShelfAuraAndSyncWithCache(entry, entry.CoreCard, isFree, sharedPreview);
        }

        if (rules == null && _run.ActiveHextechIds.Count == 0) return;

        // 2. 商店买价修正：沙盒 0 元商店 / shop_half_off 五折 / 预设物价倍率 / 海克斯折扣倍率
        //    直接写入 CoreCard.PermanentMult["BuyPrice"]，防止 SyncShelfEntriesDiff 重算时把五折/倍率/0 元覆盖蒸发。
        //    覆盖所有非免费物品/技能购买遭遇（含常规商人及 S21 改版后无 Merchant 标签但直售付费门票的旅行代理人 002d8f6d）。
        if (!isFree && entry.Type is ECardType.Item or ECardType.Skill)
        {
            if (rules != null && rules.IsSandboxRun && rules.SandboxZeroShopPrice)
            {
                if (entry.CoreCard != null)
                    entry.CoreCard.PermanentMult["BuyPrice"] = 0.0;
                entry.Attributes[ECardAttributeType.BuyPrice] = 0;
                return;
            }

            int baseBuy = entry.Attributes.GetValueOrDefault(ECardAttributeType.BuyPrice, 0);
            if (baseBuy > 0)
            {
                double mult = (rules != null && rules.ShopPriceMultiplier > 0) ? rules.ShopPriceMultiplier : 1.0;
                if (rules?.HasMutator(MutatorCatalog.ShopHalfOff) == true)
                    mult *= 0.50;
                // P0-22（合流胶水 #4）：叠乘自定义突变词条声明的商店物价倍率
                double mutShopMult = preResolvedMutatorShopMult ?? ResolveActiveMutatorSummary(rules).ShopPriceMultiplier;
                if (Math.Abs(mutShopMult - 1.0) > 1e-6)
                    mult *= mutShopMult;
                if (Math.Abs(hexSummary.ShopPriceMultiplier - 1.0) > 1e-6)
                    mult *= hexSummary.ShopPriceMultiplier;
                if (Math.Abs(mult - 1.0) > 1e-6)
                {
                    if (entry.CoreCard != null)
                    {
                        double existingMult = entry.CoreCard.PermanentMult.GetValueOrDefault("BuyPrice", 1.0);
                        entry.CoreCard.PermanentMult["BuyPrice"] = existingMult * mult;
                        entry.Attributes[ECardAttributeType.BuyPrice] =
                            RunState.ComputeCardBuyPrice(entry, entry.CoreCard, _repo.GameMode.StandardPrices);
                    }
                    else
                    {
                        int adjusted = Math.Max(1, (int)Math.Round(baseBuy * mult));
                        entry.Attributes[ECardAttributeType.BuyPrice] = adjusted;
                    }
                }
            }
        }
    }

    public ShopEngine(
        RunState run,
        CardPool pool,
        GameDataRepository repo,
        CustomRunRuleSet? activeRules,
        CardArchetypeIndex? archetypeIndex = null)
        : this(run, pool, repo)
    {
        ActiveRules = activeRules;
        ArchetypeIndex = archetypeIndex;
    }

    /// <summary>当前生效的自定义规则集（默认 null 表示完全采用官方标准规则）。</summary>
    public CustomRunRuleSet? ActiveRules { get; set; }

    /// <summary>可选外部注入的流派与遭遇分类索引；未设置且规则需要时按需懒构建。</summary>
    public CardArchetypeIndex? ArchetypeIndex { get; set; }

    /// <summary>P0-22（合流胶水 #4）：可选局级 Mod 运行上下文（提供自定义词条规则汇总与 IGameModeHook）。</summary>
    public BazaarCore.Mods.ModRuntimeContext? ModRuntimeContext { get; set; }

    /// <summary>P0-22（合流胶水 #4）：可选服务端单局 Mod 上下文。</summary>
    public BazaarServer.Mods.ServerModHost.RunModContext? RunModContext { get; set; }

    /// <summary>P0-22（合流胶水 #4）：自定义模式钩子声明的首刷免费标记。</summary>
    public bool CustomModeFreeFirstShopReroll { get; set; }

    private CustomMutatorRuleSummary ResolveActiveMutatorSummary(CustomRunRuleSet? rules)
    {
        var eff = rules ?? ActiveRules ?? _run.CustomRules;
        if (RunModContext != null)
            return RunModContext.ResolveMutatorRuleSummary(eff);
        return MutatorCatalog.ResolveRuleSummary(eff?.MutatorIds, ModRuntimeContext?.EffectiveCustomMutatorsById);
    }

    private BazaarCore.Mods.IGameModeHook? ResolveActiveGameModeHook(CustomRunRuleSet? rules)
    {
        var eff = rules ?? ActiveRules ?? _run.CustomRules;
        string? modeId = !string.IsNullOrWhiteSpace(eff?.CustomModeId)
            ? eff!.CustomModeId!.Trim()
            : (eff != null && eff.SpecialModeId != ESpecialModeId.Standard ? eff.SpecialModeId.ToString() : null);
        if (string.IsNullOrWhiteSpace(modeId))
            return null;
        if (RunModContext != null && RunModContext.TryGetGameModeHook(modeId, out var runHook) && runHook != null)
            return runHook;
        if (ModRuntimeContext?.ModeHooks != null && ModRuntimeContext.ModeHooks.TryGetValue(modeId, out var ctxHook))
            return ctxHook;
        return null;
    }

    /// <summary>分页怪物战利品自选模式下当前缓存的全部页数据（未启用分页时为空）。</summary>
    public IReadOnlyList<IReadOnlyList<MonsterLootCandidate>> MonsterLootPages => _monsterLootPages;

    /// <summary>当前展示的怪物战利品页索引（从 0 开始）。</summary>
    public int CurrentMonsterLootPageIndex { get; private set; }

    /// <summary>当前货架上已命中的商人 25% 折扣卡明细（实例 ID -> 折扣记录）。</summary>
    public IReadOnlyDictionary<string, MerchantDiscountInfo> ActiveShelfDiscounts => _activeShelfDiscounts;

    /// <summary>当前遭遇显式配置的 MaxSelections 上限（持久化于 RunState，null 表示未显式限制）。</summary>
    public int? CurrentMaxSelections
    {
        get => _run.CurrentMaxSelections;
        private set => _run.CurrentMaxSelections = value;
    }

    /// <summary>当前选择上下文的有效可选次数上限（非多选默认 1，多选未设 MaxSelections 时为 null）。</summary>
    public int? EffectiveMaxSelections => CurrentMaxSelections ?? (_run.SelectionRules.CanSelectMultiple ? null : 1);

    public bool TryGetShelfDiscount(string instanceId, out MerchantDiscountInfo? info)
        => _activeShelfDiscounts.TryGetValue(instanceId, out info);

    public bool HasReachedMaxSelections(int selectionsMadeInCurrentContext)
        => EffectiveMaxSelections is int max && selectionsMadeInCurrentContext >= max;

    internal void SetCurrentMaxSelections(int? maxSelections)
        => CurrentMaxSelections = maxSelections.HasValue ? Math.Max(1, maxSelections.Value) : null;

    public string NewId(string prefix) => $"{prefix}_{(_run.NextInstanceSeq++):X4}_{DateTime.UtcNow.Ticks % 100000:X5}";

    /// <summary>清掉所有待选临时卡（SelectionSet 或 Owner == null 的卡）、重置货架折扣及战利品分页。</summary>
    public List<IGameSimEvent> ClearShelf()
        => ClearShelfInternal(clearMonsterLootPages: true);

    private List<IGameSimEvent> ClearShelfInternal(bool clearMonsterLootPages)
    {
        var events = new List<IGameSimEvent>();
        var toRemove = _run.Cards.Values
            .Where(c => c.Owner == null || _run.SelectionSet.Contains(c.InstanceId))
            .Select(c => c.InstanceId)
            .Distinct()
            .ToList();

        foreach (string id in toRemove)
        {
            _run.Cards.Remove(id);
            events.Add(new GameSimEventCardDisposed(id, ECardDisposalReason.Cleared));
        }
        _run.SelectionSet.Clear();
        _activeShelfDiscounts.Clear();
        _run.ActiveShelfDiscounts.Clear();
        _run.ActiveShelfOriginalPrices.Clear();
        if (_run.BlindBoxInstanceIds.Count > 0)
        {
            _run.BlindBoxInstanceIds.Clear();
            _run.RemoveStageEffect("BlindBoxCards");
            _run.VisualBindingsRevision++;
        }
        if (_run.DynamicStepTextOverrides.Count > 0)
        {
            _run.DynamicStepTextOverrides.Clear();
        }
        if (clearMonsterLootPages)
        {
            // P1-33 / Bug 2：清空货架时默认重置 CurrentMaxSelections、BaseRerollCost 与本次遭遇已见模板集，
            // 防止上游多选上限或旧商店去重集泄漏至 LevelUp 或下一遭遇
            CurrentMaxSelections = null;
            _run.BaseRerollCost = null;
            _run.PendingShopFreeRerollsRemaining = 0;
            _run.CurrentEncounterSeenTemplateIds.Clear();
            _monsterLootPages.Clear();
            CurrentMonsterLootPageIndex = 0;
            _run.MonsterLootPages.Clear();
            _run.MonsterLootPageIndex = 0;
        }
        return events;
    }

    public void RestoreMonsterLootPagesFromRun()
    {
        if (_run.MonsterLootPages.Count == 0)
            return;

        _monsterLootPages.Clear();
        foreach (var page in _run.MonsterLootPages)
        {
            var restoredPage = new List<MonsterLootCandidate>();
            foreach (var item in page)
            {
                var tpl = _pool.Get(item.TemplateId);
                if (tpl == null) continue;
                bool isTiny = item.IsTiny
                    && string.Equals(tpl.Type, "Item", StringComparison.OrdinalIgnoreCase)
                    && ParseSize(tpl.Size) != ECardSize.Small;
                int slotCost = item.SlotCost > 0
                    ? item.SlotCost
                    : GetMonsterLootSlotCost(tpl, isTiny);
                restoredPage.Add(new MonsterLootCandidate(
                    tpl,
                    ParseTier(item.Tier),
                    item.Enchantment,
                    Math.Max(1, slotCost),
                    isTiny));
            }
            if (restoredPage.Count > 0)
                _monsterLootPages.Add(restoredPage);
        }

        CurrentMonsterLootPageIndex = _monsterLootPages.Count > 0
            ? Math.Clamp(_run.MonsterLootPageIndex, 0, _monsterLootPages.Count - 1)
            : 0;
    }

    private void SyncMonsterLootPagesToRun()
    {
        _run.MonsterLootPages.Clear();
        foreach (var page in _monsterLootPages)
        {
            _run.MonsterLootPages.Add(page
                .Select(c => new RunState.MonsterLootPageItemState(
                    c.Template.Id,
                    c.Tier.ToString(),
                    c.Enchantment,
                    c.SlotCost,
                    c.IsTiny))
                .ToList());
        }
        _run.MonsterLootPageIndex = CurrentMonsterLootPageIndex;
    }

    private CardArchetypeIndex GetOrBuildArchetypeIndex()
        => ArchetypeIndex ?? (_cachedArchetypeIndex ??= CardArchetypeIndex.Build(_pool, _repo));

    private Func<string, ulong>? ResolveArchetypeResolver(CustomRunRuleSet? rules, CardArchetypeIndex? explicitIndex = null)
    {
        if (rules == null || rules.SelectedArchetypeMask == 0UL)
            return null;
        var index = explicitIndex ?? GetOrBuildArchetypeIndex();
        return index.GetArchetypeMask;
    }

    /// <summary>
    /// 返回英雄官方开局遭遇模板 ID（严格经过客户端 Addressables 资产白名单校验；
    /// 若该英雄专属房间资产在本地包中缺失或无独立配置，则安全回退至资产完备的 Nufu）。
    /// </summary>
    public static string GetStarterEncounterId(EHero hero)
        => HeroStarterEncounterIds.TryGetValue(hero, out var id) ? id : NufuEncounterId;

    /// <summary>实例级开局遭遇 ID 解析（结合 CardPool 白名单校验确保 0 InvalidKeyException）。</summary>
    public string ResolveValidStarterEncounterId(EHero hero)
    {
        if (HeroStarterEncounterIds.TryGetValue(hero, out var id) &&
            _pool.Get(id) != null &&
            _pool.IsAssetValid(id))
        {
            return id;
        }
        return _pool.IsAssetValid(NufuEncounterId) ? NufuEncounterId : GetStarterEncounterId(hero);
    }

    /// <summary>
    /// 开局起始青铜技能三选一（在各英雄资产完备的官方开局房间中免费选 1 个，经白名单严格过滤）。
    /// 保留原有方法签名以兼容 RunEngine.StartRun 与 cheat restart。
    /// </summary>
    public List<IGameSimEvent> DealStarterSkills(int count = 3)
    {
        var events = new List<IGameSimEvent>();
        events.AddRange(ClearShelf());
        CurrentMaxSelections = null;

        string starterEncId = ResolveValidStarterEncounterId(_run.Hero);
        _run.State = ERunState.Encounter;
        _run.CurrentEncounterId = starterEncId;
        _run.RerollCost = 0;
        _run.RerollsRemaining = 0;
        _run.SelectionRules = new TSelectionContextRules
        {
            CanSelectMultiple = false,
            SelectionIsFree = true,
            CanExit = false,
        };

        string hero = _run.Hero.ToString();
        var usedTemplateIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var candidates = new List<CardPool.CardTemplate>();
        var effectiveRules = ActiveRules;
        var archetypeResolver = ResolveArchetypeResolver(effectiveRules);

        // 1. 优先尝试从官方开局模板 SpawnContext（例如 Pygmalien's Loft / Vanessa's Quarters 精选技能池）抽取
        string curatedSourceId = _run.Hero == EHero.Vanessa ? VanessaCuratedSkillListId : starterEncId;
        var curatedCore = _repo.GetCard(curatedSourceId);
        if (curatedCore?.SelectionContext?.SpawnContext != null)
        {
            var queryPlayer = BuildDummyQueryPlayer(hero, (int)_run.Day);
            var ctx = new RuleExecutionContext(_repo, RuleScope.OutOfCombat, queryPlayer, queryPlayer, Rng.Main)
            {
                CurrentDay = (int)_run.Day,
                CurrentHour = (int)_run.Hour,
                CurrentEncounterId = starterEncId,
                PlayMode = _run.PlayMode.ToString(),
            };
            var spawned = SpawnQueryEngine.SpawnCards(
                NormalizeSequentialSingleGroupQuery(curatedCore.SelectionContext.SpawnContext),
                ctx,
                count,
                ownedMaxTiers: null,
                validAssetIds: null,
                archetypeResolver,
                effectiveRules);
            var curatedNonBronze = new List<CardPool.CardTemplate>();
            foreach (var inst in spawned)
            {
                if (!string.Equals(inst.Template.Type, "Skill", StringComparison.OrdinalIgnoreCase)) continue;
                if (!_pool.IsPlayerSpawnableId(inst.Template.Id, allowGuidOnly: true)) continue;
                var poolTpl = _pool.Get(inst.Template.Id);
                if (poolTpl == null) continue;
                // 开局 3 选 1 优先精选青铜技能，避免 Kelsa/Nonna 的升级过滤器在 Day 1 直接塞入高阶技能
                if (string.Equals(poolTpl.StartingTier, "Bronze", StringComparison.OrdinalIgnoreCase))
                {
                    if (usedTemplateIds.Add(poolTpl.Id))
                        candidates.Add(poolTpl);
                }
                else
                {
                    curatedNonBronze.Add(poolTpl);
                }
            }
            if (candidates.Count < count && curatedNonBronze.Count > 0)
            {
                // 若精选本身偏向青铜以下补足，仍留到步骤 2 优先从本英雄青铜技能池补满，此处仅作最后兜底
                foreach (var extra in curatedNonBronze)
                {
                    if (!_pool.Skills(hero).Any(s => string.Equals(s.StartingTier, "Bronze", StringComparison.OrdinalIgnoreCase)))
                    {
                        if (candidates.Count < count && usedTemplateIds.Add(extra.Id))
                            candidates.Add(extra);
                    }
                }
            }
        }

        // 2. 不足时从白名单过滤后的英雄青铜技能池（英雄专属优先，再通用技能）补全至 count 张
        if (candidates.Count < count)
        {
            var allSkills = _pool.Skills(hero);
            var heroBronze = allSkills
                .Where(c => c.Heroes.Contains(hero, StringComparer.OrdinalIgnoreCase) &&
                            string.Equals(c.StartingTier, "Bronze", StringComparison.OrdinalIgnoreCase))
                .ToList();
            var anyBronze = allSkills
                .Where(c => string.Equals(c.StartingTier, "Bronze", StringComparison.OrdinalIgnoreCase))
                .ToList();

            foreach (var pool in new[] { heroBronze, anyBronze, allSkills })
            {
                while (candidates.Count < count)
                {
                    var pick = PickRandomUnused(pool, usedTemplateIds, archetypeResolver, effectiveRules);
                    if (pick == null) break;
                    candidates.Add(pick);
                }
                if (candidates.Count >= count) break;
            }
        }

        foreach (var card in candidates.Take(count))
        {
            var entry = CreateSkillCandidate(card, ParseTier(card.StartingTier), isFree: true);
            _run.Cards[entry.InstanceId] = entry;
            _run.SelectionSet.Add(entry.InstanceId);
            events.Add(new GameSimEventCardDealt(entry.InstanceId, entry.TemplateId.ToString(), ECardType.Skill));
        }

        events.Add(new GameSimEventStateTransitioned(ERunState.Encounter, _run.CurrentEncounterId));
        return events;
    }

    /// <summary>
    /// 发放原生 3 选 1 海克斯强化货架（零小时消耗，复用原生 ERunState.Encounter + Skill 选卡界面与免费 RerollCommand）。
    /// 每张海克斯以独立原生 RFC 4122 UUIDv5 写入动态 GameData.db，并绑定 CustomCardId = "sys_hextech:&lt;id&gt;" 与零副作用虚拟 CoreCard。
    /// </summary>
    public List<IGameSimEvent> DealHextechAugmentOffer(int stage, bool isReroll = false)
    {
        var events = new List<IGameSimEvent>();
        events.AddRange(ClearShelf());
        CurrentMaxSelections = 1;

        var rules = ActiveRules ?? _run.CustomRules;
        bool isSandboxUnlimited = rules != null && rules.IsSandboxRun && rules.SandboxFreeInfiniteReroll;
        if (!isReroll)
        {
            _run.PendingHextechStage = Math.Max(1, stage);
            _run.HextechRerollCountInStage = 0;
            _run.HextechRerollsLeft = isSandboxUnlimited ? (int)UnlimitedRerollsCount : HextechAugmentCatalog.DefaultRerollsPerStage;
        }

        // 基于 MasterSeed 派生独立确定性随机流（同 S 种子码同阶段同次刷新结果 100% 一致）
        int masterSeed = _run.MasterSeed != 0 ? _run.MasterSeed : _run.RngSeed;
        var hexRng = DailyChallengeSeedGenerator.CreateStreamRng(
            masterSeed,
            "hextech",
            Math.Max(1, (int)_run.Day),
            Math.Max(1, stage),
            _run.HextechRerollCountInStage);

        HextechTier? forcedTier = null;
        if (isReroll && _run.HextechOfferIds.Count > 0)
        {
            // 同阶段刷新保持与当前阶段同品阶，确保“白银换白银、棱彩换棱彩”的直觉体验
            var firstPrev = HextechAugmentCatalog.TryGet(_run.HextechOfferIds[0]);
            if (firstPrev != null) forcedTier = firstPrev.Tier;
        }

        var prevOffer = isReroll ? new List<string>(_run.HextechOfferIds) : null;
        var offered = HextechAugmentCatalog.RollOffer(
            stage,
            _run.ActiveHextechIds,
            prevOffer,
            hexRng,
            forcedTier: forcedTier,
            count: 3);

        string anchorEncId = ResolveValidStarterEncounterId(_run.Hero);
        _run.State = ERunState.Encounter;
        _run.CurrentEncounterId = anchorEncId;
        _run.IsInHextechSelection = true;
        _run.HextechOfferIds.Clear();
        bool isEmptyOffer = offered.Count == 0;
        int effectiveRerollsLeft = isEmptyOffer ? 0 : Math.Max(0, _run.HextechRerollsLeft);
        _run.ConfigureRerollWindow(
            cost: 0,
            remaining: (uint)effectiveRerollsLeft,
            canSelectMultiple: false,
            selectionIsFree: true,
            canExit: isEmptyOffer,
            preserveRerollRulesWhenExhausted: isReroll && !isEmptyOffer);

        foreach (var aug in offered)
        {
            var entry = CreateHextechSkillCandidate(aug);
            _run.Cards[entry.InstanceId] = entry;
            _run.SelectionSet.Add(entry.InstanceId);
            _run.HextechOfferIds.Add(aug.Id);
            events.Add(new GameSimEventCardDealt(entry.InstanceId, entry.TemplateId.ToString(), ECardType.Skill));
        }

        _run.VisualBindingsRevision++;
        // R1：海克斯免费刷新（isReroll=true）保持在同一 Encounter 内换货，严禁发射冗余 StateTransitioned(Encounter)，
        // 避免客户端 GameSimHandler.ProcessEvents 先于 CardDisposed 触发 TransitionOut/ClearBoard 导致旧海克斯火焰球残影叠压。
        if (!isReroll)
        {
            events.Add(new GameSimEventStateTransitioned(ERunState.Encounter, anchorEncId));
            // B031-A：与战利品翻页/普通商店对齐，带免费刷新次数进入海克斯/开局技能三选一时主动下发刷新费用事件
            if (effectiveRerollsLeft > 0)
            {
                events.Add(new GameSimEventRunRerollCostChanged(_run.RerollCost));
            }
        }
        return events;
    }

    private RunState.CardEntry CreateHextechSkillCandidate(HextechAugmentMetadata aug)
    {
        string instId = NewId("skl");
        ETier tier = aug.Tier switch
        {
            HextechTier.Silver => ETier.Silver,
            HextechTier.Gold => ETier.Gold,
            _ => ETier.Diamond
        };
        var coreTier = ToCoreTier(tier);
        var virtualTpl = HextechAugmentCatalog.TryGetVirtualSkillTemplate(aug.Id)!;
        var coreInst = new CardInstance(virtualTpl, coreTier, enchantment: null, instanceId: instId);
        coreInst.BaseAttributes["BuyPrice"] = 0;
        coreInst.BaseAttributes["SellPrice"] = 0;

        var entry = new RunState.CardEntry
        {
            InstanceId = instId,
            TemplateId = StandaloneCardIdentity.ResolveWireGuid(aug.VisualBindingId),
            CustomCardId = aug.VisualBindingId,
            Type = ECardType.Skill,
            Size = ECardSize.Small,
            Tier = tier,
            Owner = null,
            Socket = null,
            Section = null,
            IsFreeCandidate = true,
            CoreCard = coreInst,
        };
        entry.Attributes[ECardAttributeType.BuyPrice] = 0;
        entry.Attributes[ECardAttributeType.SellPrice] = 0;
        return entry;
    }

    /// <summary>
    /// 官方 1.0.13122 Day 1 Hour 1 开局入口：所有英雄直接进入白昼遭遇 3 选 1（Choice 态）。
    /// （Dooley 的 Core Initialization 为 Lv2 升级必出奖励，Dooley's Crib 为高阶遭遇。）
    /// </summary>
    public List<IGameSimEvent> DealInitialState(PlayerState? playerState = null)
        => DealHourEncounters(playerState);

    /// <summary>
    /// 英雄开局发牌入口（对齐官方 1.0.13122：不再强制塞入伪造的 3 技能开局，直接进入 Day 1 Hour 1 Choice）。
    /// 保留原有方法签名以兼容既有调用方。
    /// </summary>
    public List<IGameSimEvent> DealHeroStarterEncounter(bool allowEventPackages = true, int count = 3)
        => DealHourEncounters(playerState: null);

    /// <summary>
    /// 为当前 Day / Hour 在地图 ChoiceState 发遭遇选项：
    ///   · Hour 1, 2, 4, 5 → 3 个白昼遭遇（商人 + 真实事件奇遇 + Day 3+ 混入 Pedestal 基座）
    ///   · Hour 3          → 3 个匹配天数的 PvE 野怪战斗遭遇
    ///   · Hour 6          → 晚间 PvP 遭遇卡
    /// 可选传入 <paramref name="visitedTodayIds"/> 执行同日跨小时去重（若当前合法池耗尽则优雅回退，保持 3 槽布局）。
    /// </summary>
    public List<IGameSimEvent> DealHourEncounters()
        => DealHourEncounters(playerState: null, visitedTodayIds: null);

    public List<IGameSimEvent> DealHourEncounters(PlayerState? playerState, ISet<string>? visitedTodayIds = null)
        => DealHourEncounters(playerState, visitedTodayIds, ActiveRules, ArchetypeIndex, spawnCountOverride: null);

    public List<IGameSimEvent> DealHourEncounters(
        PlayerState? playerState,
        ISet<string>? visitedTodayIds,
        CustomRunRuleSet? rules,
        CardArchetypeIndex? archetypeIndex = null,
        int? spawnCountOverride = null,
        bool omitStateTransition = false,
        bool advanceRerollStream = false)
    {
        uint hour = _run.Hour;
        List<string>? prevHour3MonsterIds = null;
        if (hour == 3 && _run.SelectionSet.Count > 0)
        {
            foreach (string selId in _run.SelectionSet)
            {
                if (_run.Cards.TryGetValue(selId, out var prevCard) &&
                    prevCard.Type == ECardType.CombatEncounter)
                {
                    string prevTplId = string.IsNullOrWhiteSpace(prevCard.CustomCardId)
                        ? prevCard.TemplateId.ToString()
                        : prevCard.CustomCardId!;
                    if (!string.IsNullOrWhiteSpace(prevTplId))
                    {
                        prevHour3MonsterIds ??= new List<string>(3);
                        prevHour3MonsterIds.Add(prevTplId);
                    }
                }
            }
        }

        var events = new List<IGameSimEvent>();
        events.AddRange(ClearShelf());
        CurrentMaxSelections = null;
        int targetChoiceCount = spawnCountOverride is > 0 ? Math.Min(spawnCountOverride.Value, 10) : 3;

        string hero = _run.Hero.ToString();
        int day = (int)_run.Day;
        int maxDays = Math.Max(1, _repo.GameMode.NumberOfDays);
        int effectiveDay = Math.Clamp(day, 1, maxDays);
        _chances.CurrentDay = day;

        // D2-P1-13：仅跨天或小时真实回退时清空当日已展示去重集，同小时不推进/重抽绝不清空
        if (hour != (uint)_repo.GameMode.HoursInADay)
        {
            if (_run.OfferedDayEncounterDay != _run.Day || _run.Hour < _run.OfferedDayEncounterLastHour)
            {
                _run.ClearOfferedDayEncounters();
            }
        }

        HashSet<string>? dailyVisited = null;
        if (visitedTodayIds is { Count: > 0 } || _run.OfferedDayEncounterIds.Count > 0 || prevHour3MonsterIds is { Count: > 0 })
        {
            dailyVisited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (visitedTodayIds != null)
            {
                foreach (string id in visitedTodayIds)
                {
                    if (!string.IsNullOrWhiteSpace(id))
                        dailyVisited.Add(id);
                }
            }
            foreach (string id in _run.OfferedDayEncounterIds)
            {
                if (!string.IsNullOrWhiteSpace(id))
                    dailyVisited.Add(id);
            }
            if (prevHour3MonsterIds != null)
            {
                foreach (string id in prevHour3MonsterIds)
                    dailyVisited.Add(id);
            }
        }

        var effectiveRules = rules ?? ActiveRules ?? _run.CustomRules;
        HashSet<string>? bannedIds = effectiveRules?.BannedEncounterIds is { Count: > 0 }
            ? new HashSet<string>(effectiveRules.BannedEncounterIds, StringComparer.OrdinalIgnoreCase)
            : null;
        bool IsBanned(string id) => bannedIds != null && bannedIds.Contains(id);

        bool hasEndlessLateWeights = effectiveRules?.IsEndlessEnabled == true && day >= EndlessLateEncounterWeightStartDay;
        var hexSummary = ResolveActiveHextechSummary();
        bool hasMultipliers = (effectiveRules?.EncounterCategoryMultipliers is { Count: > 0 })
                           || (effectiveRules?.HasMutator(MutatorCatalog.EventCarnival) == true)
                           || Math.Abs(hexSummary.EventAndPedestalWeightMultiplier - 1.0) > 1e-6
                           || hasEndlessLateWeights;
        var effectiveIndex = hasMultipliers ? (archetypeIndex ?? GetOrBuildArchetypeIndex()) : archetypeIndex;

        double GetCategoryMultiplier(EEncounterWeightCategory category)
        {
            double mult = 1.0;
            if (effectiveRules?.EncounterCategoryMultipliers is { Count: > 0 })
            {
                string key = EncounterWeightCategoryCatalog.ByCategory.TryGetValue(category, out var meta)
                    ? meta.Key
                    : category.ToString();
                if (effectiveRules.EncounterCategoryMultipliers.TryGetValue(key, out double m) && double.IsFinite(m))
                    mult = Math.Max(0.0, m);
            }
            bool isEventOrPedestal = category is
                EEncounterWeightCategory.PedestalEnchant or EEncounterWeightCategory.PedestalEnchantRandom
                or EEncounterWeightCategory.PedestalUpgrade or EEncounterWeightCategory.EventCultAndMystery
                or EEncounterWeightCategory.EventExpeditionAgent or EEncounterWeightCategory.EventEconomyStats
                or EEncounterWeightCategory.EventFreeDealTransform;
            // 肉鸽词条 event_carnival：白昼奇遇事件与附魔/升阶祭坛出现权重 ×2.5
            if (effectiveRules?.HasMutator(MutatorCatalog.EventCarnival) == true && isEventOrPedestal)
            {
                mult *= 2.5;
            }
            // 海克斯强化（行商直通 1.5x / 狂欢通行证 2.0x）
            if (isEventOrPedestal && Math.Abs(hexSummary.EventAndPedestalWeightMultiplier - 1.0) > 1e-6)
            {
                mult *= hexSummary.EventAndPedestalWeightMultiplier;
            }
            return mult;
        }

        double GetEncounterMultiplier(CardPool.CardTemplate tpl)
        {
            double mult = 1.0;
            if (hasMultipliers)
            {
                var cat = effectiveIndex != null && effectiveIndex.TryGetEncounterCategory(tpl.Id, out var c)
                    ? c
                    : CardArchetypeIndex.ClassifyEncounter(tpl, _repo.GetCard(tpl.Id));
                mult = GetCategoryMultiplier(cat);
                if (hasEndlessLateWeights && mult > 0.0)
                {
                    mult *= ComputeEndlessLateEncounterWeightMultiplier(tpl, cat, Math.Max(1, day), effectiveRules);
                }
            }
            if (tpl.ModSpawnWeight.HasValue && double.IsFinite(tpl.ModSpawnWeight.Value))
            {
                mult *= Math.Max(0.0, tpl.ModSpawnWeight.Value);
            }
            return mult;
        }

        _run.State = ERunState.Choice;
        _run.CurrentEncounterId = null;
        _run.RerollCost = 0;
        _run.RerollsRemaining = 0;
        _run.SelectionRules = new TSelectionContextRules
        {
            CanSelectMultiple = false,
            SelectionIsFree = true,
            CanExit = false,
        };

        string streamTag = hour == 3 ? DailyChallengeSeedGenerator.StreamMonster : DailyChallengeSeedGenerator.StreamEncounter;
        var streamRng = ResolveStreamRng(streamTag);
        if (advanceRerollStream && hour != (uint)_repo.GameMode.HoursInADay)
        {
            // 非 Choice 态挂起的重掷请求：推进一条独立随机流（无主种子时前移主随机），确保进入本小时遭遇时拿到真正的重抽结果
            var nextStreamRng = ResolveStreamRng(streamTag);
            if (ReferenceEquals(nextStreamRng, Rng.Main))
                _ = nextStreamRng.Next();
            streamRng = nextStreamRng;
        }

        // P1-01：处于活跃替换遭遇集（ActiveReplacementSetId / 兼容 ActiveExpeditionId）中时，
        // Hour 2–5 严格由数据驱动替换集注册表发牌；Hour 6 / Hour 1 或自然结束时清空替换集并复位切板。
        if (hour is >= 2 and <= 5 &&
            (!string.IsNullOrWhiteSpace(_run.ActiveReplacementSetId) || !string.IsNullOrWhiteSpace(_run.ActiveExpeditionId)) &&
            TryDealActiveExpeditionHourChoices((int)hour, events))
        {
            if (!omitStateTransition)
                events.Add(new GameSimEventStateTransitioned(ERunState.Choice, null));
            return events;
        }
        else if (hour is 1 or 6 &&
                 (!string.IsNullOrWhiteSpace(_run.ActiveReplacementSetId) ||
                  !string.IsNullOrWhiteSpace(_run.ActiveExpeditionId) ||
                  !string.IsNullOrWhiteSpace(_run.CurrentBoardId)))
        {
            _run.ClearActiveReplacementSet();
            if (!string.IsNullOrWhiteSpace(_run.CurrentBoardId))
            {
                _run.CurrentBoardId = null;
                events.Add(new GameSimEventBoardOverridden(null, null));
            }
        }

        if (hour == 3)
        {
            // Boss 车轮战模式（BossRush）：使用 BossRushCatalog 10 波强化传奇 Boss 专属编排
            List<CardPool.CardTemplate> picks;
            if (effectiveRules?.SpecialModeId == ESpecialModeId.BossRush)
            {
                picks = RollBossRushWaveMonsters(Math.Max(1, day), 3, streamRng, bannedIds, dailyVisited);
            }
            else
            {
                // Day 11+ 无尽/加时天数保留真实 day，避免被 NumberOfDays=10 截断导致 Lv12~15 后期野怪永不出场；D6-P1-10 透传 streamRng
                picks = RollDayMatchedMonsters(Math.Max(1, day), 3, dailyVisited, bannedIds, streamRng);
            }
            _run.OfferedDayEncounterDay = _run.Day;
            _run.OfferedDayEncounterLastHour = _run.Hour;
            foreach (var card in picks)
            {
                var entry = CreateEncounterCandidate(card, ECardType.CombatEncounter, "cbt");
                _run.Cards[entry.InstanceId] = entry;
                _run.SelectionSet.Add(entry.InstanceId);
                events.Add(new GameSimEventCardDealt(entry.InstanceId, entry.TemplateId.ToString(), ECardType.CombatEncounter));
                string offeredMonsterId = string.IsNullOrWhiteSpace(entry.CustomCardId)
                    ? entry.TemplateId.ToString()
                    : entry.CustomCardId!;
                if (!string.IsNullOrWhiteSpace(offeredMonsterId))
                    _run.OfferedDayEncounterIds.Add(offeredMonsterId);
            }
        }
        else if (hour == 6)
        {
            // V13.1 Hour 6 保底：三级查找（精确 Hour6PvpCardId -> 任意 PvpEncounter -> 名称含 PvP 的 CombatEncounter），
            // 全部缺失时使用权威 Hour6PvpCardId 合成保底模板，数学上保证 Hour 6 永远至少发 1 张 PvpEncounter。
            var pvpTpl = _pool.Get(Hour6PvpCardId)
                         ?? _pool.OfType("PvpEncounter").FirstOrDefault()
                         ?? _pool.OfType("CombatEncounter").FirstOrDefault(c => c.InternalName.Contains("PvP", StringComparison.OrdinalIgnoreCase))
                         ?? new CardPool.CardTemplate
                         {
                             Id = Hour6PvpCardId,
                             InternalName = "Hour 6 PvP",
                             Type = "PvpEncounter",
                             Size = "Medium",
                             StartingTier = "Bronze",
                             Heroes = ["Common"],
                             SpawningEligibility = "Always",
                         };
            var entry = CreateEncounterCandidate(pvpTpl, ECardType.PvpEncounter, "pvp");
            _run.Cards[entry.InstanceId] = entry;
            _run.SelectionSet.Add(entry.InstanceId);
            events.Add(new GameSimEventCardDealt(entry.InstanceId, entry.TemplateId.ToString(), ECardType.PvpEncounter));
        }
        else
        {
            var pickedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int actualDay = Math.Max(1, day);
            PlayerState? lazyQueryPlayer = playerState;
            PlayerState GetQueryPlayer() => lazyQueryPlayer ??= BuildDummyQueryPlayer(hero, actualDay);
            EnsureRunExclusionSetInitialized();
            ETier maxDayTier = GetMaxEncounterTierForDay(actualDay);

            double travelAgentMult = GetCategoryMultiplier(EEncounterWeightCategory.EventExpeditionAgent);
            bool allowAmplifiedTravelAgent = travelAgentMult > 1.0;

            // 无尽模式 Day 13+：附魔祭坛（The Artist / 12 座野外定向附魔祭坛）、Tok's Clocks 与常驻高价值特殊事件不再被单局唯一永久锁死，
            // 仍严格遵守同日不重复（dailyVisited）、同小时不重复（pickedIds）与官方天数窗，根治无尽几十天后彻底刷不到词条点/特殊事件（Bug-09）。
            HashSet<string>? effectiveVisitedSingleSpawn = _run.VisitedSingleSpawnEncounterIds;
            if (hasEndlessLateWeights && _run.VisitedSingleSpawnEncounterIds.Count > 0)
            {
                HashSet<string>? filteredSingleSpawn = null;
                foreach (string vid in _run.VisitedSingleSpawnEncounterIds)
                {
                    var vTpl = _pool.Get(vid);
                    if (!IsEndlessRepeatableLateEncounter(vTpl, actualDay, effectiveRules))
                    {
                        filteredSingleSpawn ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        filteredSingleSpawn.Add(vid);
                    }
                }
                effectiveVisitedSingleSpawn = filteredSingleSpawn ?? EmptySingleSpawnSet;
            }
            bool IsBlockedBySingleSpawn(CardPool.CardTemplate? enc)
                => enc != null
                   && effectiveVisitedSingleSpawn != null
                   && IsEffectiveSingleSpawnEncounter(enc)
                   && effectiveVisitedSingleSpawn.Contains(enc.Id);

            bool IsExcludedInRun(string encId)
            {
                if (string.IsNullOrWhiteSpace(encId)) return false;
                if (playerState != null && (playerState.ExclusionSetInitialized || playerState.ExclusionSet.Count > 0))
                    return playerState.ExclusionSet.Contains(encId);
                return _run.ExclusionSet.Contains(encId);
            }

            bool IsEligibleEncounter(CardPool.CardTemplate enc)
            {
                if (IsExcludedInRun(enc.Id) || IsBanned(enc.Id) || IsNextDayOpeningManagedEncounter(enc.Id)) return false;
                if (!IsWithinOfficialDayWindow(enc, actualDay, (int)hour, hero, allowAmplifiedTravelAgent))
                    return false;
                if (IsBlockedBySingleSpawn(enc))
                    return false;
                if (CardPool.IsExcludedDevOrStoryTemplate(enc) ||
                    string.Equals(enc.Type, "CombatEncounter", StringComparison.OrdinalIgnoreCase))
                    return false;
                var core = _repo.GetCard(enc.Id);
                // 热路径优化：90%+ 白昼遭遇无 SelectionRequirements 且无 TPrerequisiteRun，无需分配 CardInstance 与 RuleExecutionContext
                if (!HasEncounterRuntimePrerequisites(enc, core))
                    return true;
                var qp = GetQueryPlayer();
                var checkCtx = new RuleExecutionContext(_repo, RuleScope.OutOfCombat, qp, qp, streamRng)
                {
                    CurrentDay = actualDay,
                    CurrentHour = (int)hour,
                    CurrentEncounterId = enc.Id,
                    PlayMode = _run.PlayMode.ToString(),
                    SelfCard = core != null ? new CardInstance(core) : null,
                };
                return CheckEncounterRequirements(enc, core, checkCtx);
            }

            var rawHourlyEvents = _pool.HourlyEncounters(hero, "EventEncounter");
            if (rawHourlyEvents.Count == 0)
                rawHourlyEvents = _pool.Encounters(hero, "EventEncounter");

            // 支持常规事件链（如 Burn it Down -> Burning Library）在运行期动态移除 GameMode.ExclusionSet 后豁免 maxDayTier 解锁入池；
            // 由次日开日独立托管的事件（如 Thieves Guild）严禁提前混入当日普通小时池（BUG-D8ME）。
            var unlockedExclusionIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var tierExemptIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var allHourlyEvents = rawHourlyEvents.Where(IsEligibleEncounter).ToList();
            TryIncludeDynamicallyUnlockedExclusionEvents(
                allHourlyEvents,
                "EventEncounter",
                hero,
                IsExcludedInRun,
                IsEligibleEncounter,
                unlockedExclusionIds);
            foreach (string uId in unlockedExclusionIds)
                tierExemptIds.Add(uId);

            if (allHourlyEvents.Count == 0)
                allHourlyEvents = rawHourlyEvents
                    .Where(e => !IsExcludedInRun(e.Id) &&
                                !IsBanned(e.Id) &&
                                !IsNextDayOpeningManagedEncounter(e.Id) &&
                                IsWithinOfficialDayWindow(e, actualDay, (int)hour, hero, allowAmplifiedTravelAgent) &&
                                !CardPool.IsExcludedDevOrStoryTemplate(e) &&
                                !string.Equals(e.Type, "CombatEncounter", StringComparison.OrdinalIgnoreCase))
                    .ToList();

            var includedEventIds = new HashSet<string>(allHourlyEvents.Count + 64, StringComparer.OrdinalIgnoreCase);
            foreach (var ev in allHourlyEvents)
                includedEventIds.Add(ev.Id);

            // P0-16 / P2：接入数据驱动的 GuidOnly 白昼遭遇目录（37 套右槽四阶免费物品按确定性 streamRng 重叠天混出 + 分天事件 + 独立有效特殊事件 + Deadly Duel/Epic Battle）
            var guidOnlyBonusChallenges = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (guidCard, guidRole, guidTierExempt) in _pool.GetGuidOnlyHourlyCatalog().ResolveForHeroAndDay(hero, actualDay, streamRng, _pool.TierChancesByDay))
            {
                if (includedEventIds.Contains(guidCard.Id))
                    continue;
                if (!IsEligibleEncounter(guidCard))
                    continue;
                includedEventIds.Add(guidCard.Id);
                allHourlyEvents.Add(guidCard);
                if (guidTierExempt)
                    tierExemptIds.Add(guidCard.Id);
                if (guidRole == GuidOnlyEncounterRole.BonusCombatChallenge)
                    guidOnlyBonusChallenges.Add(guidCard.Id);
            }

            // Patch 20.2：按天接入右槽 3 套高频分天经济卡（Candy Stash / Look for Spare Change / Cache of Riches）
            foreach (string econId in OfficialEncounterSchedule.GetRightSlotEconomyIdsForDay(actualDay))
            {
                if (TryIncludeGuidOnlyEvent(allHourlyEvents, includedEventIds, econId, IsEligibleEncounter))
                    tierExemptIds.Add(econId);
            }

            // Patch 20.2：Mysterious Portal（实测 Day 6+）与 The Cult（实测 Day 6+）接入中槽奇遇池（S21 已移除 Grand Opening）
            double cultMysteryMult = GetCategoryMultiplier(EEncounterWeightCategory.EventCultAndMystery);
            if (actualDay >= 6 && cultMysteryMult > 0.0)
            {
                TryIncludeGuidOnlyEvent(
                    allHourlyEvents,
                    includedEventIds,
                    CardArchetypeIndex.MysteriousPortalEncounterId,
                    IsEligibleEncounter);
                if (TryIncludeGuidOnlyEvent(
                    allHourlyEvents,
                    includedEventIds,
                    CardArchetypeIndex.TheCultEncounterId,
                    IsEligibleEncounter,
                    effectiveVisitedSingleSpawn))
                {
                    tierExemptIds.Add(CardArchetypeIndex.TheCultEncounterId);
                }
            }

            // Patch 20.2 & B049：The Travel Agent（标准模式严格 Days 2–5 并入中槽；自定义放大时放宽至 Day 2–9；
            // Day 10+ 所有探险门票已过期，无论常规局还是无尽模式均彻底禁刷，严防刷出空货架卖票商人）
            if (travelAgentMult > 0.0
                && CardPool.HasAnyUnexpiredExpeditionTicket(actualDay, (int)hour)
                && ((actualDay is >= 2 and <= 5) || (allowAmplifiedTravelAgent && actualDay is >= 2 and <= 9)))
            {
                if (TryIncludeGuidOnlyEvent(
                    allHourlyEvents,
                    includedEventIds,
                    CardPool.TravelAgentEncounterId,
                    IsEligibleEncounter))
                {
                    tierExemptIds.Add(CardPool.TravelAgentEncounterId);
                }
            }

            // 凡已在 OfficialEncounterSchedule 核验且满足官方天数窗的遭遇，自动豁免粗粒度 maxDayTier 拦截
            // （如 Day 1 的 Wishing Fountain / Finn's Big Bite / Piano、Day 2 的 Farai / Photo Booth、Day 3 的 Apothecary / Library、Day 4 的 Salvage Yard、Day 6 的跨英雄钻商等）
            foreach (var evItem in allHourlyEvents)
            {
                if (OfficialEncounterSchedule.TryGetRule(evItem, out var schedRule) &&
                    schedRule != null &&
                    schedRule.ExemptFromMaxDayTier)
                {
                    tierExemptIds.Add(evItem.Id);
                }
            }

            // P0-15：IsTakeover 单次专属奇遇调度器（Star Chart Treasure + 全 8 英雄专属传奇单次奇遇）
            CardPool.CardTemplate? preRolledTakeover =
                TryRollTakeoverEncounter(hero, actualDay, playerState, streamRng, IsEligibleEncounter, GetEncounterMultiplier, dailyVisited);

            bool hasCustomWeights = hasMultipliers || allHourlyEvents.Any(e => e.ModSpawnWeight.HasValue);
            Func<CardPool.CardTemplate, double>? weightFn = hasCustomWeights ? GetEncounterMultiplier : null;
            var nonZeroEvents = hasCustomWeights
                ? allHourlyEvents.Where(e => GetEncounterMultiplier(e) > 0.0).ToList()
                : allHourlyEvents;

            // Patch 20.2 官方三槽分池（21.3 万局实测总账验证：左槽 ~400% 商人 / 中槽 ~400% 奇遇+地图基座 / 右槽 ~400% 四阶免费物品+保底恢复经济）
            var leftMerchants = new List<CardPool.CardTemplate>(48);
            var middleEvents = new List<CardPool.CardTemplate>(64);
            var rightEvents = new List<CardPool.CardTemplate>(64);
            var nonMerchants = new List<CardPool.CardTemplate>(128);

            foreach (var e in nonZeroEvents)
            {
                bool isMerch = IsMerchantEncounter(e);
                var slot = OfficialEncounterSchedule.ClassifySlot(e, isMerch);
                if (slot == EOfficialEncounterSlot.LeftMerchant)
                {
                    leftMerchants.Add(e);
                }
                else if (!HasPlayableEncounterPayload(e))
                {
                    continue;
                }
                else
                {
                    nonMerchants.Add(e);

                    if (slot is EOfficialEncounterSlot.RightFreeItem or EOfficialEncounterSlot.RightUtility)
                    {
                        // 额外野怪挑战（Deadly Duel / Epic Battle）归中槽，绝不落入右槽免费池
                        if (guidOnlyBonusChallenges.Contains(e.Id))
                            middleEvents.Add(e);
                        else
                            rightEvents.Add(e);
                    }
                    else
                    {
                        middleEvents.Add(e);
                    }
                }
            }

            // P0-3 / P2：对右槽同 NormalizedKey 的多阶 Always 变体（Gunpowder Cache / Moonlit Meadow 等）按当天合法品阶
            // 折叠为【唯一 1 张】入池，彻底消除多变体同池碰撞导致的权重 2~4 倍膨胀
            CollapseDuplicateRightFreeVariants(rightEvents, actualDay, streamRng);

            var activeEventPool = nonZeroEvents.Count > 0 ? nonZeroEvents : allHourlyEvents;
            var activeWeightFn = nonZeroEvents.Count > 0 ? weightFn : null;

            // ── 槽位 0（左槽 / Left Slot）：固定 1 名商人（Patch 20.2 天数窗 + 同日不重复 + BazaarDB 实测 Hazard 加权）──
            ETier maxMerchantDayTier = GetMaxMerchantTierForDay(actualDay);
            CardPool.CardTemplate? m1 = null;
            if (leftMerchants.Count > 0)
            {
                m1 = RollEmpiricalSlotEncounterWithDailyDedup(leftMerchants, maxMerchantDayTier, pickedIds, effectiveVisitedSingleSpawn, dailyVisited, allowExceedDayCap: false, allowDailyFallback: false, weightFn, bannedIds, tierExemptIds, actualDay, isMerchantPool: true, streamRng)
                  ?? RollEmpiricalSlotEncounterWithDailyDedup(leftMerchants, maxMerchantDayTier, pickedIds, effectiveVisitedSingleSpawn, dailyVisited, allowExceedDayCap: true, allowDailyFallback: false, weightFn, bannedIds, tierExemptIds, actualDay, isMerchantPool: true, streamRng)
                  ?? RollEmpiricalSlotEncounterWithDailyDedup(leftMerchants, maxMerchantDayTier, pickedIds, effectiveVisitedSingleSpawn, dailyVisited, allowExceedDayCap: true, allowDailyFallback: true, weightFn, bannedIds, tierExemptIds, actualDay, isMerchantPool: true, streamRng)
                  ?? RollEmpiricalSlotEncounterWithDailyDedup(leftMerchants, maxMerchantDayTier, pickedIds, visitedSingleSpawn: null, dailyVisited, allowExceedDayCap: true, allowDailyFallback: true, weightFn, bannedIds, tierExemptIds, actualDay, isMerchantPool: true, streamRng);
            }
            else if (!hasMultipliers)
            {
                var allMerchants = allHourlyEvents
                    .Where(e => OfficialEncounterSchedule.ClassifySlot(e, IsMerchantEncounter(e)) == EOfficialEncounterSlot.LeftMerchant)
                    .ToList();
                m1 = RollEmpiricalSlotEncounterWithDailyDedup(allMerchants, maxMerchantDayTier, pickedIds, effectiveVisitedSingleSpawn, dailyVisited, allowExceedDayCap: true, allowDailyFallback: false, weightMultiplier: null, bannedIds, tierExemptIds, actualDay, isMerchantPool: true, streamRng)
                  ?? RollEmpiricalSlotEncounterWithDailyDedup(allMerchants, maxMerchantDayTier, pickedIds, effectiveVisitedSingleSpawn, dailyVisited, allowExceedDayCap: true, allowDailyFallback: true, weightMultiplier: null, bannedIds, tierExemptIds, actualDay, isMerchantPool: true, streamRng)
                  ?? RollEmpiricalSlotEncounterWithDailyDedup(allMerchants, maxMerchantDayTier, pickedIds, visitedSingleSpawn: null, dailyVisited, allowExceedDayCap: true, allowDailyFallback: true, weightMultiplier: null, bannedIds, tierExemptIds, actualDay, isMerchantPool: true, streamRng);
            }

            if (m1 == null)
            {
                m1 = RollEmpiricalSlotEncounterWithDailyDedup(middleEvents, maxDayTier, pickedIds, effectiveVisitedSingleSpawn, dailyVisited, allowExceedDayCap: false, allowDailyFallback: true, weightFn, bannedIds, tierExemptIds, actualDay, isMerchantPool: false, streamRng)
                  ?? RollEmpiricalSlotEncounterWithDailyDedup(activeEventPool, maxDayTier, pickedIds, effectiveVisitedSingleSpawn, dailyVisited, allowExceedDayCap: true, allowDailyFallback: true, activeWeightFn, bannedIds, tierExemptIds, actualDay, isMerchantPool: false, streamRng)
                  ?? RollEmpiricalSlotEncounterWithDailyDedup(activeEventPool, maxDayTier, pickedIds, visitedSingleSpawn: null, dailyVisited, allowExceedDayCap: true, allowDailyFallback: true, activeWeightFn, bannedIds, tierExemptIds, actualDay, isMerchantPool: false, streamRng);
            }
            if (m1 != null)
            {
                var entry = CreateEncounterCandidate(m1, ECardType.EventEncounter, "enc");
                _run.Cards[entry.InstanceId] = entry;
                _run.SelectionSet.Add(entry.InstanceId);
                events.Add(new GameSimEventCardDealt(entry.InstanceId, entry.TemplateId.ToString(), ECardType.EventEncounter));
            }

            // ── 槽位 1（中槽 / Middle Slot）：动态解锁链 -> Takeover 奇遇 -> 官方常规地图基座（占用中槽配额）-> 中槽奇遇池（实测 Hazard 加权）──
            List<CardPool.CardTemplate>? lazyNonMerchantFallback = null;
            List<CardPool.CardTemplate> GetNonMerchantFallbackPool()
            {
                if (lazyNonMerchantFallback != null)
                    return lazyNonMerchantFallback;
                if (!hasCustomWeights && nonMerchants.Count > 0)
                    return lazyNonMerchantFallback = nonMerchants;
                var nonMerchantAll = allHourlyEvents
                    .Where(e => OfficialEncounterSchedule.ClassifySlot(e, IsMerchantEncounter(e)) != EOfficialEncounterSlot.LeftMerchant && HasPlayableEncounterPayload(e))
                    .ToList();
                return lazyNonMerchantFallback = nonMerchantAll.Count > 0
                    ? nonMerchantAll
                    : allHourlyEvents.Where(e => OfficialEncounterSchedule.ClassifySlot(e, IsMerchantEncounter(e)) != EOfficialEncounterSlot.LeftMerchant).ToList();
            }

            List<CardPool.CardTemplate> effectiveMiddlePool = middleEvents.Count > 0
                ? middleEvents
                : (nonMerchants.Count > 0 ? nonMerchants : GetNonMerchantFallbackPool());

            // 动态排除解锁类遭遇（如 Burn it Down 解锁 Burning Library）仅受当日实际访问 visitedTodayIds 约束，
            // 不被自然发牌去重集 OfferedDayEncounterIds 阻塞；但严格排除次日开日托管事件（如 Thieves Guild，BUG-D8ME）
            var prioritizedUnlocked = nonMerchants
                .Where(e => unlockedExclusionIds.Contains(e.Id) &&
                            !IsNextDayOpeningManagedEncounter(e.Id) &&
                            !IsBlockedBySingleSpawn(e) &&
                            (visitedTodayIds == null || !visitedTodayIds.Contains(e.Id)))
                .ToList();

            HashSet<string>? visitedTodaySet = visitedTodayIds switch
            {
                null => null,
                HashSet<string> hs => hs,
                _ => new HashSet<string>(visitedTodayIds, StringComparer.OrdinalIgnoreCase),
            };
            CardPool.CardTemplate? midPick = prioritizedUnlocked.Count > 0
                ? RollEmpiricalSlotEncounterWithDailyDedup(prioritizedUnlocked, maxDayTier, pickedIds, effectiveVisitedSingleSpawn, visitedTodaySet, allowExceedDayCap: false, allowDailyFallback: false, weightFn, bannedIds, tierExemptIds, actualDay, isMerchantPool: false, streamRng)
                : null;
            ECardType midPickType = ECardType.EventEncounter;

            if (midPick == null && preRolledTakeover != null && !pickedIds.Contains(preRolledTakeover.Id))
            {
                pickedIds.Add(preRolledTakeover.Id);
                midPick = preRolledTakeover;
            }

            // 常规地图基座（B1&B2 Day 3/5、Sterling Day 6–8、Forja Day 9+、The Artist Day 8+）以及
            // 运行期动态解锁子基座（如 Partner Portal - Forja，自 Day 2 起即可随伙伴技能解锁入池）归属中槽配额。
            bool guaranteedPedestalHour =
                hour == 2 &&
                (effectiveRules?.SpecialModeId == ESpecialModeId.BossRush ||
                 (effectiveRules?.IsEndlessEnabled == true &&
                  EndlessTowerScaler.Compute((int)day, effectiveRules.EndlessMaxDay).IsMilestoneDay));
            bool skipRegularPedestalForAmplifiedAgent = !guaranteedPedestalHour && allowAmplifiedTravelAgent && travelAgentMult >= 4.0;

            if (midPick == null && (guaranteedPedestalHour || (actualDay >= 2 && !skipRegularPedestalForAmplifiedAgent)) && _run.SelectionSet.Count < targetChoiceCount)
            {
                var rawPedestals = _pool.HourlyEncounters(hero, "PedestalEncounter");
                List<CardPool.CardTemplate> eligiblePedestals;
                bool relaxedSingleSpawnForGuaranteed = false;
                bool IsBaseGuaranteedPedestalValid(CardPool.CardTemplate p, bool enforceMinDay, bool enforceSingleSpawn)
                {
                    if (IsExcludedInRun(p.Id) || IsBanned(p.Id) || CardPool.IsExcludedDevOrStoryTemplate(p))
                        return false;
                    if (actualDay < 10 && CardPool.NonHourlyMilestoneEnchantPedestalIds.Contains(p.Id))
                        return false;
                    if (enforceSingleSpawn && IsBlockedBySingleSpawn(p))
                        return false;
                    if (enforceMinDay)
                        return IsWithinOfficialDayWindow(p, actualDay, (int)hour, hero, allowAmplifiedTravelAgent);
                    // 即使在早期 BossRush 放宽 MinDay，也严守官方 MaxDay / AllowedDays 上限，绝不将过期青铜/白银升阶基座（B1&B2 / Sterling）漏入高天数
                    return !IsExpiredByOfficialMaxDay(p, actualDay);
                }

                if (guaranteedPedestalHour)
                {
                    // 修复 Day 10+ / 无尽里程碑日（guaranteedPedestalHour）绕过 IsWithinOfficialDayWindow 刷出 B1&B2（仅限 Day 3/5）/ Sterling（仅限 Day 6-8）的缺陷：
                    // 1) 优先严格遵守官方天数窗与单局唯一约束（Day 10+ 自然包含 Forja / The Artist / 12 座野外附魔祭坛并彻底屏蔽 B1&B2 与 Sterling）；
                    // 2) BossRush 早期（Day 1/2/4）若当日官方窗口无基座，仅放宽 MinDay 而不放宽 MaxDay（严禁把过期低阶基座漏入高天数）；
                    // 3) 若高天无尽已耗尽全部单局唯一附魔祭坛，再放宽单局唯一约束回退至合法高天基座（仍绝不放行 B1&B2 / Sterling）。
                    eligiblePedestals = rawPedestals
                        .Where(p => IsBaseGuaranteedPedestalValid(p, enforceMinDay: true, enforceSingleSpawn: true))
                        .ToList();
                    if (eligiblePedestals.Count == 0 && actualDay < 9)
                    {
                        eligiblePedestals = rawPedestals
                            .Where(p => IsBaseGuaranteedPedestalValid(p, enforceMinDay: false, enforceSingleSpawn: true))
                            .ToList();
                    }
                    if (eligiblePedestals.Count == 0)
                    {
                        relaxedSingleSpawnForGuaranteed = true;
                        eligiblePedestals = rawPedestals
                            .Where(p => IsBaseGuaranteedPedestalValid(p, enforceMinDay: true, enforceSingleSpawn: false))
                            .ToList();
                    }
                }
                else
                {
                    eligiblePedestals = rawPedestals.Where(IsEligibleEncounter).ToList();
                }

                // 官方地图基座（Forja Day 9+ / The Artist Day 8+ / B1&B2 / Sterling）豁免 maxDayTier
                foreach (var p in eligiblePedestals)
                {
                    if (OfficialEncounterSchedule.TryGetRule(p, out var pr) && pr != null && pr.ExemptFromMaxDayTier)
                        tierExemptIds.Add(p.Id);
                }

                TryIncludeDynamicallyUnlockedExclusionEvents(
                    eligiblePedestals,
                    "PedestalEncounter",
                    hero,
                    IsExcludedInRun,
                    IsEligibleEncounter,
                    tierExemptIds);

                // 机制层基座资格校验（SelectionCriteria）：
                // 当玩家已持有至少 1 件物品时，过滤掉玩家当前无任何合法可提交目标的废基座（如全身无青铜物时拦截 B1&B2、全身无青铜/白银物时拦截 Sterling、全身已满阶钻石时拦截 Forja）；
                // 对无物品的裸测状态保持放行；guaranteedPedestalHour 在 Day 10+ 若当前剩余池全无匹配（例如单局唯一附魔祭坛已耗尽且全身满阶钻石导致仅剩 Forja），
                // 优先放宽单局唯一约束重筛当日合法高阶基座（仍严守 MaxDay，绝不回退 B1&B2/Sterling），仅全池均无匹配时平滑保底以防里程碑失约。
                var pedestalCheckPlayer = playerState ?? BuildOwnedItemsCheckPlayerFromRun(hero, actualDay);
                if (eligiblePedestals.Count > 0 && pedestalCheckPlayer != null &&
                    (pedestalCheckPlayer.Hand.Cards.Count > 0 || pedestalCheckPlayer.Stash.Cards.Count > 0))
                {
                    var criteriaMatched = eligiblePedestals
                        .Where(p => HasEligibleOwnedItemForPedestal(p, _repo.GetCard(p.Id), pedestalCheckPlayer, actualDay, (int)hour, streamRng))
                        .ToList();
                    if (criteriaMatched.Count == 0 && guaranteedPedestalHour && actualDay >= 10 && !relaxedSingleSpawnForGuaranteed)
                    {
                        var relaxedPool = rawPedestals
                            .Where(p => IsBaseGuaranteedPedestalValid(p, enforceMinDay: true, enforceSingleSpawn: false))
                            .ToList();
                        foreach (var p in relaxedPool)
                        {
                            if (OfficialEncounterSchedule.TryGetRule(p, out var pr) && pr != null && pr.ExemptFromMaxDayTier)
                                tierExemptIds.Add(p.Id);
                        }
                        var relaxedMatched = relaxedPool
                            .Where(p => HasEligibleOwnedItemForPedestal(p, _repo.GetCard(p.Id), pedestalCheckPlayer, actualDay, (int)hour, streamRng))
                            .ToList();
                        if (relaxedMatched.Count > 0)
                        {
                            relaxedSingleSpawnForGuaranteed = true;
                            criteriaMatched = relaxedMatched;
                        }
                    }
                    if (criteriaMatched.Count > 0 || !guaranteedPedestalHour)
                        eligiblePedestals = criteriaMatched;
                }

                var nonZeroPedestals = hasMultipliers
                    ? eligiblePedestals.Where(p => GetEncounterMultiplier(p) > 0.0).ToList()
                    : eligiblePedestals;

                // 仅基于当日尚未访问的剩余合法基座动态计算本小时触发率（杜绝 Day 8 抽走 Sterling 后剩余小时高概率强刷 The Artist）
                var unvisitedPedestals = guaranteedPedestalHour
                    ? nonZeroPedestals
                    : nonZeroPedestals.Where(p => !pickedIds.Contains(p.Id) && (dailyVisited == null || !dailyVisited.Contains(p.Id))).ToList();

                if (unvisitedPedestals.Count > 0)
                {
                    double basePedestalChance = guaranteedPedestalHour
                        ? 1.0
                        : OfficialEncounterSchedule.ComputeDynamicMiddlePedestalHourChance(unvisitedPedestals, actualDay);
                    double effectivePedChance = basePedestalChance;
                    if (hasMultipliers && !guaranteedPedestalHour)
                    {
                        double avgPedMult = unvisitedPedestals.Average(GetEncounterMultiplier);
                        effectivePedChance = Math.Clamp(basePedestalChance * avgPedMult, 0.0, 0.80);
                    }

                    if (effectivePedChance > 0.0 && (guaranteedPedestalHour || streamRng.NextDouble() < effectivePedChance))
                    {
                        var ped = RollEmpiricalSlotEncounterWithDailyDedup(
                            unvisitedPedestals,
                            maxDayTier,
                            pickedIds,
                            relaxedSingleSpawnForGuaranteed ? null : effectiveVisitedSingleSpawn,
                            dailyVisited,
                            allowExceedDayCap: true,
                            allowDailyFallback: guaranteedPedestalHour,
                            weightFn,
                            bannedIds,
                            tierExemptIds,
                            actualDay,
                            isMerchantPool: false,
                            streamRng);
                        if (ped != null)
                        {
                            midPick = ped;
                            midPickType = ECardType.PedestalEncounter;
                        }
                    }
                }
            }

            if (midPick == null)
            {
                // P2-28：回退链优先放宽 allowDailyFallback 与 allowExceedDayCap，严格保留 visitedSingleSpawn，仅整池为空时再放宽
                midPick = RollEmpiricalSlotEncounterWithDailyDedup(effectiveMiddlePool, maxDayTier, pickedIds, effectiveVisitedSingleSpawn, dailyVisited, allowExceedDayCap: false, allowDailyFallback: false, weightFn, bannedIds, tierExemptIds, actualDay, isMerchantPool: false, streamRng)
                       ?? RollEmpiricalSlotEncounterWithDailyDedup(effectiveMiddlePool, maxDayTier, pickedIds, effectiveVisitedSingleSpawn, dailyVisited, allowExceedDayCap: false, allowDailyFallback: true, weightFn, bannedIds, tierExemptIds, actualDay, isMerchantPool: false, streamRng)
                       ?? RollEmpiricalSlotEncounterWithDailyDedup(GetNonMerchantFallbackPool(), maxDayTier, pickedIds, effectiveVisitedSingleSpawn, dailyVisited, allowExceedDayCap: true, allowDailyFallback: true, weightMultiplier: null, bannedIds, tierExemptIds, actualDay, isMerchantPool: false, streamRng)
                       ?? RollEmpiricalSlotEncounterWithDailyDedup(GetNonMerchantFallbackPool(), maxDayTier, pickedIds, visitedSingleSpawn: null, dailyVisited, allowExceedDayCap: true, allowDailyFallback: true, weightMultiplier: null, bannedIds, tierExemptIds, actualDay, isMerchantPool: false, streamRng);
            }
            if (midPick == null && GetNonMerchantFallbackPool().Count == 0)
            {
                midPick = RollEmpiricalSlotEncounterWithDailyDedup(activeEventPool, maxDayTier, pickedIds, effectiveVisitedSingleSpawn, dailyVisited, allowExceedDayCap: true, allowDailyFallback: true, weightMultiplier: null, bannedIds, tierExemptIds, actualDay, isMerchantPool: false, streamRng)
                       ?? RollEmpiricalSlotEncounterWithDailyDedup(activeEventPool, maxDayTier, pickedIds, visitedSingleSpawn: null, dailyVisited, allowExceedDayCap: true, allowDailyFallback: true, weightMultiplier: null, bannedIds, tierExemptIds, actualDay, isMerchantPool: false, streamRng);
            }
            if (midPick != null && _run.SelectionSet.Count < targetChoiceCount)
            {
                string prefix = midPickType == ECardType.PedestalEncounter ? "ped" : "enc";
                var entry = CreateEncounterCandidate(midPick, midPickType, prefix);
                _run.Cards[entry.InstanceId] = entry;
                _run.SelectionSet.Add(entry.InstanceId);
                events.Add(new GameSimEventCardDealt(entry.InstanceId, entry.TemplateId.ToString(), midPickType));
            }

            // ── 槽位 2（右槽 / Right Slot）：37 组四阶免费物品遭遇（Right Side Options）+ 10 组保底恢复/经济成长选项 ──
            if (_run.SelectionSet.Count < targetChoiceCount && rightEvents.Count > 0)
            {
                var rightEv = RollEmpiricalSlotEncounterWithDailyDedup(rightEvents, maxDayTier, pickedIds, effectiveVisitedSingleSpawn, dailyVisited, allowExceedDayCap: false, allowDailyFallback: false, weightFn, bannedIds, tierExemptIds, actualDay, isMerchantPool: false, streamRng)
                           ?? RollEmpiricalSlotEncounterWithDailyDedup(rightEvents, maxDayTier, pickedIds, effectiveVisitedSingleSpawn, dailyVisited, allowExceedDayCap: false, allowDailyFallback: true, weightFn, bannedIds, tierExemptIds, actualDay, isMerchantPool: false, streamRng);
                if (rightEv != null)
                {
                    var entry = CreateEncounterCandidate(rightEv, ECardType.EventEncounter, "enc");
                    _run.Cards[entry.InstanceId] = entry;
                    _run.SelectionSet.Add(entry.InstanceId);
                    events.Add(new GameSimEventCardDealt(entry.InstanceId, entry.TemplateId.ToString(), ECardType.EventEncounter));
                }
            }

            // 兜底补齐至 targetChoiceCount（例如玩家自定义规则把右槽所有类别倍率设为 0，或启用了 >3 槽特殊规则）
            while (_run.SelectionSet.Count < targetChoiceCount)
            {
                var ev = RollEmpiricalSlotEncounterWithDailyDedup(effectiveMiddlePool, maxDayTier, pickedIds, effectiveVisitedSingleSpawn, dailyVisited, allowExceedDayCap: false, allowDailyFallback: false, weightFn, bannedIds, tierExemptIds, actualDay, isMerchantPool: false, streamRng)
                      ?? RollEmpiricalSlotEncounterWithDailyDedup(effectiveMiddlePool, maxDayTier, pickedIds, effectiveVisitedSingleSpawn, dailyVisited, allowExceedDayCap: false, allowDailyFallback: true, weightFn, bannedIds, tierExemptIds, actualDay, isMerchantPool: false, streamRng)
                      ?? RollEmpiricalSlotEncounterWithDailyDedup(GetNonMerchantFallbackPool(), maxDayTier, pickedIds, effectiveVisitedSingleSpawn, dailyVisited, allowExceedDayCap: true, allowDailyFallback: true, weightMultiplier: null, bannedIds, tierExemptIds, actualDay, isMerchantPool: false, streamRng)
                      ?? RollEmpiricalSlotEncounterWithDailyDedup(GetNonMerchantFallbackPool(), maxDayTier, pickedIds, visitedSingleSpawn: null, dailyVisited, allowExceedDayCap: true, allowDailyFallback: true, weightMultiplier: null, bannedIds, tierExemptIds, actualDay, isMerchantPool: false, streamRng);
                if (ev == null && GetNonMerchantFallbackPool().Count == 0)
                {
                    ev = RollEmpiricalSlotEncounterWithDailyDedup(allHourlyEvents, maxDayTier, pickedIds, effectiveVisitedSingleSpawn, dailyVisited, allowExceedDayCap: true, allowDailyFallback: true, weightMultiplier: null, bannedIds, tierExemptIds, actualDay, isMerchantPool: false, streamRng)
                      ?? RollEmpiricalSlotEncounterWithDailyDedup(allHourlyEvents, maxDayTier, pickedIds, visitedSingleSpawn: null, dailyVisited, allowExceedDayCap: true, allowDailyFallback: true, weightMultiplier: null, bannedIds, tierExemptIds, actualDay, isMerchantPool: false, streamRng);
                }
                if (ev == null) break;
                var entry = CreateEncounterCandidate(ev, ECardType.EventEncounter, "enc");
                _run.Cards[entry.InstanceId] = entry;
                _run.SelectionSet.Add(entry.InstanceId);
                events.Add(new GameSimEventCardDealt(entry.InstanceId, entry.TemplateId.ToString(), ECardType.EventEncounter));
            }

            // 探险入口卡（Hour 1）：统一消费 EncounterStepEngine.BuildDayStartExpeditionPlan 单一真源——
            // 前 10 天（Day 1~10）严格遵循原版固定日（Day 6 坠毁点 / Day 9 丛林神庙 / Day 10 微缩世界）开放单入口；
            // 10 天后（Day 11+）启用「持票次日生效（一票进一次）」开放全部合法候选入口（仍受禁用表、同小时与同日去重约束）。
            if (hour == 1)
            {
                var expPlan = EncounterStepEngine.BuildDayStartExpeditionPlan(_run, _pool, _repo);
                if (expPlan.ShouldTrigger && expPlan.CandidateRoomEncounterIds.Count > 0)
                {
                    foreach (string expRoomId in expPlan.CandidateRoomEncounterIds)
                    {
                        if (string.IsNullOrWhiteSpace(expRoomId) ||
                            IsBanned(expRoomId) ||
                            pickedIds.Contains(expRoomId) ||
                            (dailyVisited?.Contains(expRoomId) ?? false))
                        {
                            continue;
                        }
                        var expTpl = _pool.GetIfAssetValid(expRoomId);
                        if (expTpl == null) continue;

                        pickedIds.Add(expTpl.Id);
                        var expEntry = CreateEncounterCandidate(expTpl, ECardType.EventEncounter, "exp");
                        expEntry.Attributes[ECardAttributeType.BuyPrice] = 0;
                        _run.Cards[expEntry.InstanceId] = expEntry;
                        _run.SelectionSet.Add(expEntry.InstanceId);
                        events.Add(new GameSimEventCardDealt(expEntry.InstanceId, expEntry.TemplateId.ToString(), ECardType.EventEncounter));
                    }
                }
            }

            // Part A & V4：Mod ReplacementSets 右侧第 4 槽免费必遇入口（支持 FixedDay 与多探险防撞轮换池 RotatingExpeditionPool / RandomFromDayPool）
            var activeModRepSets = ModReplacementSets ?? (RunModContext?.ReplacementSetsById.Count > 0 ? RunModContext.ReplacementSetsById.Values.ToList() : null);
            if (activeModRepSets != null && activeModRepSets.Count > 0)
            {
                bool isEndlessRun = effectiveRules?.IsEndlessEnabled == true;
                var pickedModRep = SelectModReplacementSetForSlot4(
                    activeModRepSets,
                    (int)day,
                    (int)hour,
                    isEndlessRun,
                    _run,
                    IsBanned,
                    pickedIds,
                    dailyVisited);
                if (pickedModRep != null)
                {
                    string entId = (pickedModRep.EntranceEncounterId ?? string.Empty).Trim();
                    var modEntTpl = _pool.GetIfAssetValid(entId) ?? _pool.Get(entId);
                    if (modEntTpl != null)
                    {
                        pickedIds.Add(modEntTpl.Id);
                        var modEntEntry = CreateEncounterCandidate(modEntTpl, ECardType.EventEncounter, "modrep");
                        if (pickedModRep.FreeEntrance)
                            modEntEntry.Attributes[ECardAttributeType.BuyPrice] = 0;
                        _run.Cards[modEntEntry.InstanceId] = modEntEntry;
                        _run.SelectionSet.Add(modEntEntry.InstanceId);
                        events.Add(new GameSimEventCardDealt(modEntEntry.InstanceId, modEntEntry.TemplateId.ToString(), ECardType.EventEncounter));
                    }
                }
            }

            // 官方「同日刷出即锁定（Once-Per-Day）」：常规白昼发出的所有遭遇模板 ID 立即记入 OfferedDayEncounterIds，
            // 哪怕玩家跳过未点击，当天后续小时也不会自然重复刷出同一商人/奇遇/右槽套系。
            _run.OfferedDayEncounterDay = _run.Day;
            _run.OfferedDayEncounterLastHour = _run.Hour;
            foreach (string selId in _run.SelectionSet)
            {
                if (_run.Cards.TryGetValue(selId, out var offeredCard) &&
                    offeredCard.Type is ECardType.EventEncounter or ECardType.PedestalEncounter or ECardType.CombatEncounter)
                {
                    string offeredTplId = string.IsNullOrWhiteSpace(offeredCard.CustomCardId)
                        ? offeredCard.TemplateId.ToString()
                        : offeredCard.CustomCardId!;
                    if (!string.IsNullOrWhiteSpace(offeredTplId))
                        _run.OfferedDayEncounterIds.Add(offeredTplId);
                }
            }
        }

        if (!omitStateTransition)
            events.Add(new GameSimEventStateTransitioned(ERunState.Choice, null));
        return events;
    }

    /// <summary>P1-01：数据驱动替换遭遇集（Replacement Set）单小时条目定义。</summary>
    public sealed record ReplacementSetEntry(string TemplateId, ECardType ExpectedType);

    /// <summary>P1-01：数据驱动替换遭遇集（Replacement Set）定义（统一收敛官方 NewSetIdOnExit 5 个 GUID 与 Mod 扩展）。</summary>
    public sealed record ReplacementSetDefinition(
        string SetId,
        string? ExpeditionRoomId,
        string? Variant,
        IReadOnlyDictionary<int, IReadOnlyList<ReplacementSetEntry>> Hours);

    // D2-P1-13：默认官方 5 集采用不可变 FrozenDictionary，动态扩展采用线程安全 ConcurrentDictionary，并支持按实例隔离覆盖表
    private static readonly FrozenDictionary<string, ReplacementSetDefinition> DefaultReplacementSetRegistry =
        CreateDefaultReplacementSetRegistry().ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private static readonly ConcurrentDictionary<string, ReplacementSetDefinition> DynamicReplacementSetRegistry =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>可选实例级替换遭遇集覆盖表（房间/单局隔离 Mod 优先查询，绝不污染全局注册表）。</summary>
    public IReadOnlyDictionary<string, ReplacementSetDefinition>? InstanceReplacementSets { get; set; }

    /// <summary>Part A：本局有效 Mod 声明的多小时替换遭遇集（含 Day 12 / 无尽每 15 天复刷右侧第 4 槽入口）。</summary>
    public IReadOnlyList<BazaarCore.Mods.CustomReplacementSetDefinition>? ModReplacementSets { get; set; }

    /// <summary>将当前对局有效 Mod 的 ReplacementSets 绑定到单局隔离表（绝不污染全局默认注册表）。</summary>
    public void ConfigureModReplacementSets(IReadOnlyCollection<BazaarCore.Mods.CustomReplacementSetDefinition>? modSets)
    {
        if (modSets == null || modSets.Count == 0)
        {
            ModReplacementSets = null;
            return;
        }
        var list = new List<BazaarCore.Mods.CustomReplacementSetDefinition>(modSets.Count);
        var instMap = InstanceReplacementSets != null
            ? new Dictionary<string, ReplacementSetDefinition>(InstanceReplacementSets, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, ReplacementSetDefinition>(StringComparer.OrdinalIgnoreCase);

        foreach (var ms in modSets)
        {
            if (ms == null || string.IsNullOrWhiteSpace(ms.SetId)) continue;
            list.Add(ms);
            var hoursMap = new Dictionary<int, IReadOnlyList<ReplacementSetEntry>>();
            if (ms.Hours != null)
            {
                foreach (var (hr, entries) in ms.Hours)
                {
                    if (entries == null || entries.Count == 0) continue;
                    var mapped = new List<ReplacementSetEntry>(entries.Count);
                    foreach (var e in entries)
                    {
                        if (string.IsNullOrWhiteSpace(e?.TemplateId)) continue;
                        ECardType ct = ParseReplacementCardType(e.ExpectedType);
                        mapped.Add(new ReplacementSetEntry(e.TemplateId.Trim(), ct));
                    }
                    if (mapped.Count > 0)
                        hoursMap[hr] = mapped;
                }
            }
            instMap[ms.SetId.Trim()] = new ReplacementSetDefinition(
                ms.SetId.Trim(),
                string.IsNullOrWhiteSpace(ms.EntranceEncounterId) ? null : ms.EntranceEncounterId.Trim(),
                Variant: null,
                Hours: hoursMap);
        }

        ModReplacementSets = list;
        InstanceReplacementSets = instMap;
    }

    private static ECardType ParseReplacementCardType(string? expectedType) => expectedType?.Trim() switch
    {
        "CombatEncounter" => ECardType.CombatEncounter,
        "PedestalEncounter" => ECardType.PedestalEncounter,
        "EncounterStep" => ECardType.EncounterStep,
        _ => ECardType.EventEncounter,
    };

    /// <summary>官方固定远征日（Day 6/9/10）与镜中世界固定日（Day 12）：轮换奇境池严禁撞日。</summary>
    public static readonly IReadOnlySet<int> RotatingPoolBlockedDays = new HashSet<int> { 6, 9, 10, 12 };

    private static bool IsRotatingScheduleMode(CustomReplacementSetDefinition? def)
    {
        if (def == null) return false;
        string mode = def.ScheduleMode?.Trim() ?? string.Empty;
        if (string.Equals(mode, "RotatingExpeditionPool", StringComparison.OrdinalIgnoreCase)
            || string.Equals(mode, "RandomFromDayPool", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return string.IsNullOrEmpty(mode) && def.DayPool is { Count: > 0 } && def.ForcedDay <= 0;
    }

    /// <summary>
    /// V4 多探险轮换防撞池：判定指定天数是否命中 Mod ReplacementSet 的发牌日。
    /// - FixedDay：保持原 ForcedDay + 无尽复刷逻辑；
    /// - RotatingExpeditionPool / RandomFromDayPool：检查 DayPool（严避官方 Day 6/9/10 与镜中世界 Day 12），
    ///   无尽模式在 day > max(DayPool) 时按 EndlessRepeatIntervalDays（默认 6）轮换开放。
    /// </summary>
    public static bool MatchesModReplacementSetDay(
        int day,
        BazaarCore.Mods.CustomReplacementSetDefinition def,
        bool isEndless)
    {
        if (def == null || day <= 0) return false;

        if (!IsRotatingScheduleMode(def))
        {
            if (def.ForcedDay <= 0 || day < def.ForcedDay) return false;
            if (day == def.ForcedDay) return true;
            if (isEndless && def.EndlessRepeatIntervalDays > 0)
                return (day - def.ForcedDay) % def.EndlessRepeatIntervalDays == 0;
            return false;
        }

        // 轮换池严格避让官方远征日 Day 6/9/10 与镜中世界 Day 12
        if (RotatingPoolBlockedDays.Contains(day))
            return false;

        if (def.DayPool == null || def.DayPool.Count == 0)
            return false;

        int maxPoolDay = 0;
        bool directHit = false;
        for (int i = 0; i < def.DayPool.Count; i++)
        {
            int d = def.DayPool[i];
            if (d <= 0 || RotatingPoolBlockedDays.Contains(d)) continue;
            if (d > maxPoolDay) maxPoolDay = d;
            if (d == day) directHit = true;
        }
        if (directHit) return true;
        if (maxPoolDay <= 0) return false;

        if (isEndless && day > maxPoolDay)
        {
            int interval = def.EndlessRepeatIntervalDays > 0 ? def.EndlessRepeatIntervalDays : 6;
            return (day - maxPoolDay) % interval == 0;
        }
        return false;
    }

    /// <summary>
    /// V4 第 4 槽多探险防撞抽选器：
    /// 1. 优先命中 FixedDay 固定日入口（如 Day 12 镜中世界）；
    /// 2. 否则从满足当天的 RotatingExpeditionPool / RandomFromDayPool 候选中过滤 OncePerRun 已完成项，
    ///    按确定性种子（RunId + Day）加权抽选 1 个入口发入第 4 槽；
    /// 3. 无尽模式 day > max(DayPool) 且全部奇境已完成一轮后，按确定性洗牌序轮换全部已启奇境不重样。
    /// </summary>
    public static CustomReplacementSetDefinition? SelectModReplacementSetForSlot4(
        IReadOnlyList<CustomReplacementSetDefinition> allSets,
        int day,
        int hour,
        bool isEndless,
        RunState run,
        Func<string, bool>? isBanned = null,
        IReadOnlySet<string>? pickedIds = null,
        IReadOnlySet<string>? dailyVisited = null)
    {
        if (allSets == null || allSets.Count == 0 || run == null)
            return null;

        bool IsValidCandidate(CustomReplacementSetDefinition def)
        {
            if (def == null || hour != def.ForcedHour) return false;
            if (!MatchesModReplacementSetDay(day, def, isEndless)) return false;
            string entId = (def.EntranceEncounterId ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(entId)) return false;
            if (isBanned != null && isBanned(entId)) return false;
            if (pickedIds != null && pickedIds.Contains(entId)) return false;
            if (dailyVisited != null && dailyVisited.Contains(entId)) return false;
            return true;
        }

        // 1. FixedDay 优先（保证 Day 12 镜中世界等固定日不被轮换池挤占）
        for (int i = 0; i < allSets.Count; i++)
        {
            var def = allSets[i];
            if (IsRotatingScheduleMode(def)) continue;
            if (!IsValidCandidate(def)) continue;
            if (!isEndless && def.OncePerRun && run.CompletedExpeditionSetIds.Contains(def.SetId, StringComparer.OrdinalIgnoreCase))
                continue;
            return def;
        }

        // 2. 轮换池候选收集
        var allRotatingEligible = new List<CustomReplacementSetDefinition>();
        int maxPoolDay = 0;
        int minEndlessInterval = int.MaxValue;
        for (int i = 0; i < allSets.Count; i++)
        {
            var def = allSets[i];
            if (!IsRotatingScheduleMode(def)) continue;
            if (!IsValidCandidate(def)) continue;
            allRotatingEligible.Add(def);
            if (def.DayPool != null)
            {
                for (int j = 0; j < def.DayPool.Count; j++)
                {
                    int d = def.DayPool[j];
                    if (d > maxPoolDay && !RotatingPoolBlockedDays.Contains(d))
                        maxPoolDay = d;
                }
            }
            int iv = def.EndlessRepeatIntervalDays > 0 ? def.EndlessRepeatIntervalDays : 6;
            if (iv < minEndlessInterval) minEndlessInterval = iv;
        }
        if (allRotatingEligible.Count == 0)
            return null;

        // 按 SetId 升序归一化保证确定性不受加载顺序影响
        allRotatingEligible.Sort((a, b) => string.Compare(a.SetId, b.SetId, StringComparison.OrdinalIgnoreCase));

        bool IsSetCompletedInRun(CustomReplacementSetDefinition s)
        {
            if (run.CompletedExpeditionSetIds.Contains(s.SetId, StringComparer.OrdinalIgnoreCase))
                return true;
            // 兼顾分支路线（如 set_graft_focused 与 set_graft_chaos 共享同一入口 enc_graft_entrance）
            if (!string.IsNullOrWhiteSpace(s.EntranceEncounterId)
                && run.CompletedExpeditionSetIds.Contains(s.EntranceEncounterId.Trim(), StringComparer.OrdinalIgnoreCase))
            {
                return true;
            }
            return false;
        }

        var uncompleted = allRotatingEligible
            .Where(s => !s.OncePerRun || !IsSetCompletedInRun(s))
            .ToList();

        if (uncompleted.Count > 0)
        {
            int seed = HashCode.Combine(run.RunId ?? string.Empty, day, "rotating_expedition_pool");
            var rng = new Random(seed);
            double totalWeight = 0.0;
            for (int i = 0; i < uncompleted.Count; i++)
                totalWeight += Math.Max(0.01, uncompleted[i].Weight);
            double roll = rng.NextDouble() * totalWeight;
            double acc = 0.0;
            for (int i = 0; i < uncompleted.Count; i++)
            {
                acc += Math.Max(0.01, uncompleted[i].Weight);
                if (roll <= acc)
                    return uncompleted[i];
            }
            return uncompleted[^1];
        }

        // 无尽复刷轮换：当 day > maxPoolDay 且全部探险均已完成一轮后，按 RunId 确定性洗牌序轮换不重样
        if (isEndless && maxPoolDay > 0 && day > maxPoolDay)
        {
            int interval = minEndlessInterval == int.MaxValue ? 6 : Math.Max(1, minEndlessInterval);
            int endlessSlotIndex = Math.Max(0, ((day - maxPoolDay) / interval) - 1);
            var shuffled = new List<CustomReplacementSetDefinition>(allRotatingEligible);
            var orderRng = new Random(HashCode.Combine(run.RunId ?? string.Empty, "endless_expedition_rotation"));
            for (int i = shuffled.Count - 1; i > 0; i--)
            {
                int j = orderRng.Next(i + 1);
                (shuffled[i], shuffled[j]) = (shuffled[j], shuffled[i]);
            }
            return shuffled[endlessSlotIndex % shuffled.Count];
        }

        return null;
    }

    /// <summary>判定当天开天前是否需要为活跃 Mod 替换集冻结玩家镜像快照（仅对 FixedDay 如镜中世界 Day 12/27/42 生效）。</summary>
    public bool ShouldFreezeMirrorSnapshotOnDay(int day, bool isEndless)
    {
        var sets = ModReplacementSets ?? RunModContext?.ReplacementSetsById.Values.ToList();
        if (sets == null || sets.Count == 0) return false;
        foreach (var s in sets)
        {
            if (IsRotatingScheduleMode(s)) continue;
            if (MatchesModReplacementSetDay(day, s, isEndless))
                return true;
        }
        return false;
    }

    private static Dictionary<string, ReplacementSetDefinition> CreateDefaultReplacementSetRegistry()
    {
        static IReadOnlyList<ReplacementSetEntry> List(params (string Id, ECardType Type)[] items)
            => items.Select(x => new ReplacementSetEntry(x.Id, x.Type)).ToArray();

        var reg = new Dictionary<string, ReplacementSetDefinition>(StringComparer.OrdinalIgnoreCase);

        // 1. Day 6 Crash Site Expedition (NewSetIdOnExit = bc2ca2fe)
        //    P1-24：严格官方线性顺序：H2 Crystal Growth Chamber -> H3 3 Boss -> H4 Command Nexus -> H5 Cargo Hold
        reg[CardPool.ReplacementSetCrashSiteId] = new ReplacementSetDefinition(
            CardPool.ReplacementSetCrashSiteId,
            CardPool.CrashSiteExpeditionRoomId,
            Variant: null,
            Hours: new Dictionary<int, IReadOnlyList<ReplacementSetEntry>>
            {
                [2] = List(("2950afee-ce0e-40c1-becb-735570e560c5", ECardType.EventEncounter)), // Crystal Growth Chamber
                [3] = List(
                    ("10504dc3-99cf-46be-b8ac-ea0be24c7b0b", ECardType.CombatEncounter), // Augmented Hellbilly
                    ("7718437a-cc2e-44d0-b3f1-4a370ea84fdc", ECardType.CombatEncounter), // Conspiracy Theorist
                    ("4ef60802-3b84-482a-8ba5-640534a94c64", ECardType.CombatEncounter)), // The Vessel
                [4] = List(("54a0e045-36fe-4de4-92fb-9254fa73c48f", ECardType.EventEncounter)), // Command Nexus
                [5] = List(("07139793-c844-4fbb-ad90-9f279843cdc8", ECardType.EventEncounter)), // Cargo Hold
            });

        // 2. Day 9 Jungle Temple Expedition — Fiery Door (NewSetIdOnExit = ffc6b072)
        var templeBosses = List(
            ("d1dc075f-f5d4-4bb7-9655-55591e123941", ECardType.CombatEncounter), // Greenheart Guardian
            ("4ce6d441-4aed-455b-b83f-0b057b462515", ECardType.CombatEncounter), // Mythkeeper
            ("a5103989-fb08-4ac6-a5e8-6a610e0b1d46", ECardType.CombatEncounter)); // Qomatz
        var templeReliquary = List(("5852a0ba-c097-419b-98b7-dadd8bd7ae6e", ECardType.EventEncounter));

        reg[CardPool.ReplacementSetJungleFieryId] = new ReplacementSetDefinition(
            CardPool.ReplacementSetJungleFieryId,
            CardPool.JungleExpeditionRoomId,
            Variant: "Fiery",
            Hours: new Dictionary<int, IReadOnlyList<ReplacementSetEntry>>
            {
                [2] = List(
                    ("14854ca0-bd1f-4f63-951b-97c1afb3af3b", ECardType.CombatEncounter), // Blowguns Monster (Fiery)
                    ("16a97acb-0b8c-4d04-b30a-c861a52a82e2", ECardType.CombatEncounter), // Caltrops Monster (Fiery)
                    ("3b0b8b93-75bd-4a2d-8001-1cb8171e71bb", ECardType.CombatEncounter)), // Boulder Monster (Fiery)
                [3] = List(("a1d43a69-6798-41a2-b356-211a726eee9d", ECardType.EventEncounter)), // Temple Vault (Fiery)
                [4] = templeBosses,
                [5] = templeReliquary,
            });

        // 3. Day 9 Jungle Temple Expedition — Toxic Door (NewSetIdOnExit = fc9adb79)
        reg[CardPool.ReplacementSetJungleToxicId] = new ReplacementSetDefinition(
            CardPool.ReplacementSetJungleToxicId,
            CardPool.JungleExpeditionRoomId,
            Variant: "Toxic",
            Hours: new Dictionary<int, IReadOnlyList<ReplacementSetEntry>>
            {
                [2] = List(
                    ("7570c77c-7d47-4ab2-ab33-a140bcdf4b70", ECardType.CombatEncounter), // Blowguns Monster (Toxic)
                    ("e915e6f0-93c1-46cc-a546-3867f192bb17", ECardType.CombatEncounter), // Caltrops Monster (Toxic)
                    ("374416cd-89ed-451d-a131-e3839400432e", ECardType.CombatEncounter)), // Boulder Monster (Toxic)
                [3] = List(("810acb8e-e60a-4a84-b773-431d4d10a071", ECardType.EventEncounter)), // Temple Vault (Toxic)
                [4] = templeBosses,
                [5] = templeReliquary,
            });

        // 4. Day 9 Jungle Temple Expedition — Obsidian Door (NewSetIdOnExit = 3e44be75)
        reg[CardPool.ReplacementSetJungleObsidianId] = new ReplacementSetDefinition(
            CardPool.ReplacementSetJungleObsidianId,
            CardPool.JungleExpeditionRoomId,
            Variant: "Obsidian",
            Hours: new Dictionary<int, IReadOnlyList<ReplacementSetEntry>>
            {
                [2] = List(
                    ("9283b658-2d0b-4c0a-8e62-b185a8ac6ad0", ECardType.CombatEncounter), // Blowguns Monster (Obsidian)
                    ("967508d9-5c1b-4084-a445-23e53a3839bc", ECardType.CombatEncounter), // Caltrops Monster (Obsidian)
                    ("b654d08b-cd50-44af-b92c-ebf189d81547", ECardType.CombatEncounter)), // Boulder Monster (Obsidian)
                [3] = List(("7a6ce8eb-3098-403f-96d4-faa47048272b", ECardType.EventEncounter)), // Temple Vault (Obsidian)
                [4] = templeBosses,
                [5] = templeReliquary,
            });

        // 5. Day 10 Tiny World Expedition (NewSetIdOnExit = e40c7e1f)
        //    官方 Patch 20.0 完整 5 小时探险日程：
        //      H1 Tiny World Expedition (You have been shrunk! 获 Depleted Device)
        //      -> H2 Where am I? (Barnacle Bigwig / 持指定物品绕过)
        //      -> H3 Sprout (微型世界专属免费物品池)
        //      -> H4 Bananniboss (远征首领战)
        //      -> H5 Ethergy Nexus (Charge the Depleted Device -> 充能变形为 Sizeinator)
        reg[CardPool.ReplacementSetTinyWorldId] = new ReplacementSetDefinition(
            CardPool.ReplacementSetTinyWorldId,
            CardPool.TinyWorldExpeditionRoomId,
            Variant: null,
            Hours: new Dictionary<int, IReadOnlyList<ReplacementSetEntry>>
            {
                [2] = List(("875caea4-93c5-440b-a9fd-2886eeaa0fc5", ECardType.EventEncounter)), // Where am I?
                [3] = List((CardPool.SproutEncounterId, ECardType.EventEncounter)),              // Sprout
                [4] = List(("1a3f7d6a-3f24-42dc-ba27-9d4bf199d0b8", ECardType.CombatEncounter)), // Bananniboss
                [5] = List(("f418a73c-d442-4ee1-aa7f-ec43f0418d9f", ECardType.EventEncounter)),  // Ethergy Nexus
            });

        return reg;
    }

    public static bool TryGetReplacementSet(string? setId, out ReplacementSetDefinition? definition)
    {
        if (!string.IsNullOrWhiteSpace(setId))
        {
            if (DynamicReplacementSetRegistry.TryGetValue(setId, out var dynDef))
            {
                definition = dynDef;
                return true;
            }
            if (DefaultReplacementSetRegistry.TryGetValue(setId, out var def))
            {
                definition = def;
                return true;
            }
        }
        definition = null;
        return false;
    }

    public bool TryGetInstanceOrGlobalReplacementSet(string? setId, out ReplacementSetDefinition? definition)
    {
        if (!string.IsNullOrWhiteSpace(setId)
            && InstanceReplacementSets != null
            && InstanceReplacementSets.TryGetValue(setId, out var instDef))
        {
            definition = instDef;
            return true;
        }
        return TryGetReplacementSet(setId, out definition);
    }

    /// <summary>供 Mod/扩展线程安全注册自定义 NewSetIdOnExit 替换遭遇集。</summary>
    public static void RegisterReplacementSet(ReplacementSetDefinition definition)
    {
        if (definition != null && !string.IsNullOrWhiteSpace(definition.SetId))
            DynamicReplacementSetRegistry[definition.SetId] = definition;
    }

    /// <summary>向后兼容：由旧存档 ActiveExpeditionId + ActiveExpeditionVariant 推导对应的官方 ReplacementSetId。</summary>
    public static string? TryResolveReplacementSetIdForExpedition(string? expeditionRoomId, string? variant)
    {
        if (string.IsNullOrWhiteSpace(expeditionRoomId)) return null;
        if (expeditionRoomId.Equals(CardPool.CrashSiteExpeditionRoomId, StringComparison.OrdinalIgnoreCase))
            return CardPool.ReplacementSetCrashSiteId;
        if (expeditionRoomId.Equals(CardPool.TinyWorldExpeditionRoomId, StringComparison.OrdinalIgnoreCase))
            return CardPool.ReplacementSetTinyWorldId;
        if (expeditionRoomId.Equals(CardPool.JungleExpeditionRoomId, StringComparison.OrdinalIgnoreCase))
        {
            if (string.Equals(variant, "Toxic", StringComparison.OrdinalIgnoreCase))
                return CardPool.ReplacementSetJungleToxicId;
            if (string.Equals(variant, "Obsidian", StringComparison.OrdinalIgnoreCase))
                return CardPool.ReplacementSetJungleObsidianId;
            return CardPool.ReplacementSetJungleFieryId;
        }
        return null;
    }

    /// <summary>
    /// P1-01 / P1-23 / P1-24：统一基于数据驱动 ReplacementSetRegistry（优先 ActiveReplacementSetId，兼顾旧快照 ActiveExpeditionId）
    /// 调度多小时探险/替换遭遇集；自然结束或无可用房时清空替换集并按需发射 GameSimEventBoardOverridden(null, null) 复位切板。
    /// </summary>
    private bool TryDealActiveExpeditionHourChoices(int hour, List<IGameSimEvent> events)
    {
        string? setId = _run.ActiveReplacementSetId;
        if (string.IsNullOrWhiteSpace(setId))
            setId = TryResolveReplacementSetIdForExpedition(_run.ActiveExpeditionId, _run.ActiveExpeditionVariant);
        if (string.IsNullOrWhiteSpace(setId)) return false;

        if (!TryGetInstanceOrGlobalReplacementSet(setId, out var repSet) || repSet == null)
        {
            ExitReplacementSetAndResetBoardIfNeeded(events);
            return false;
        }

        if (!repSet.Hours.TryGetValue(hour, out var entries) || entries == null || entries.Count == 0)
        {
            ExitReplacementSetAndResetBoardIfNeeded(events);
            return false;
        }

        int dealtCount = 0;
        foreach (var item in entries)
        {
            var tpl = _pool.GetIfAssetValid(item.TemplateId);
            if (tpl == null) continue;
            ECardType actualType = ParseCardType(tpl.Type);
            if (actualType == ECardType.Item) actualType = item.ExpectedType;
            string prefix = actualType == ECardType.CombatEncounter ? "cbt" : "exp";
            var entry = CreateEncounterCandidate(tpl, actualType, prefix);
            entry.Attributes[ECardAttributeType.BuyPrice] = 0;
            _run.Cards[entry.InstanceId] = entry;
            _run.SelectionSet.Add(entry.InstanceId);
            events.Add(new GameSimEventCardDealt(entry.InstanceId, entry.TemplateId.ToString(), actualType));
            dealtCount++;
        }

        if (dealtCount == 0)
        {
            ExitReplacementSetAndResetBoardIfNeeded(events);
            return false;
        }
        return true;
    }

    private void ExitReplacementSetAndResetBoardIfNeeded(List<IGameSimEvent> events)
    {
        _run.ClearActiveReplacementSet();
        if (!string.IsNullOrWhiteSpace(_run.CurrentBoardId))
        {
            _run.CurrentBoardId = null;
            events.Add(new GameSimEventBoardOverridden(null, null));
        }
    }

    private void EnsureRunExclusionSetInitialized()
    {
        if (_run.ExclusionSetInitialized) return;
        if (_repo.GameMode?.ExclusionSet != null)
        {
            foreach (string id in _repo.GameMode.ExclusionSet)
            {
                if (!string.IsNullOrWhiteSpace(id))
                    _run.ExclusionSet.Add(id);
            }
        }
        _run.ExclusionSetInitialized = true;
    }

    /// <summary>盗贼行会遭遇模板 ID（官服规则：卖出盗贼行会徽章后严格于次日开局 0 耗时触发，不进入当日普通小时池）。</summary>
    public const string ThievesGuildEncounterId = "e792b6a6-2f85-4190-8e3c-002d2736d03d";

    /// <summary>
    /// 经全库 GameData.db 扫描确认：由次日开局队列（EnqueueScheduledOfficialEventsForDay）独立托管的 ExclusionSet 解锁事件。
    /// 这些事件从 ExclusionSet 解锁后严禁在解锁当天被常规小时池或 prioritizedUnlocked 提前抽走（BUG-D8ME）。
    /// </summary>
    internal static readonly HashSet<string> NextDayOpeningManagedExclusionEventIds = new(StringComparer.OrdinalIgnoreCase)
    {
        ThievesGuildEncounterId,
    };

    public static bool IsNextDayOpeningManagedEncounter(string? encounterId)
        => !string.IsNullOrWhiteSpace(encounterId) && NextDayOpeningManagedExclusionEventIds.Contains(encounterId);

    private void TryIncludeDynamicallyUnlockedExclusionEvents(
        List<CardPool.CardTemplate> targetPool,
        string expectedType,
        string hero,
        Func<string, bool> isExcludedInRun,
        Func<CardPool.CardTemplate, bool> isEligible,
        HashSet<string>? unlockedIds = null)
    {
        var baseExclusions = _repo.GameMode?.ExclusionSet;
        if (baseExclusions == null || baseExclusions.Count == 0) return;

        foreach (string id in baseExclusions)
        {
            if (string.IsNullOrWhiteSpace(id)) continue;
            // BUG-D8ME：次日开日独立托管的事件（如 Thieves Guild）严禁在卖出当天提前塞入普通小时池与 prioritizedUnlocked
            if (IsNextDayOpeningManagedEncounter(id)) continue;
            // 仅当某模板原本位于 GameMode.ExclusionSet、却在运行期被常规事件（如 Burn it Down -> Burning Library）移出时才解锁加入，并豁免 maxDayTier 拦截
            if (isExcludedInRun(id)) continue;

            var tpl = _pool.GetIfAssetValid(id);
            if (tpl == null || !_pool.IsPlayerSpawnable(tpl, allowGuidOnly: true)) continue;
            if (!string.Equals(tpl.Type, expectedType, StringComparison.OrdinalIgnoreCase)) continue;
            if (!MatchesHeroOrCommon(tpl, hero)) continue;
            if (tpl.IsSingleSpawn && _run.VisitedSingleSpawnEncounterIds.Contains(tpl.Id)) continue;
            if (!isEligible(tpl)) continue;

            unlockedIds?.Add(tpl.Id);
            if (!targetPool.Any(e => e.Id.Equals(tpl.Id, StringComparison.OrdinalIgnoreCase)))
                targetPool.Add(tpl);
        }
    }

    /// <summary>判断 SpawnContext 中是否存在显式列出目标模板 ID 的 TSpawnFilterIdList（用于区分远征/剧情定点子卡与 Portal/Aerodrome 随机查询）。</summary>
    internal static bool HasExplicitIdListFor(RuleNode? spawnCtx, string? templateId)
    {
        if (spawnCtx == null || string.IsNullOrWhiteSpace(templateId)) return false;

        static bool FiltersContainId(IReadOnlyList<RuleNode>? filters, string id)
        {
            if (filters == null) return false;
            for (int i = 0; i < filters.Count; i++)
            {
                var f = filters[i];
                if (f != null &&
                    string.Equals(f.Type, "TSpawnFilterIdList", StringComparison.OrdinalIgnoreCase) &&
                    f.Ids != null &&
                    f.Ids.Any(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }
            return false;
        }

        if (FiltersContainId(spawnCtx.Filters, templateId))
            return true;

        if (spawnCtx.Groups != null)
        {
            for (int i = 0; i < spawnCtx.Groups.Count; i++)
            {
                if (FiltersContainId(spawnCtx.Groups[i]?.Filters, templateId))
                    return true;
            }
        }
        return false;
    }

    private static bool MatchesHeroOrCommon(CardPool.CardTemplate tpl, string hero)
    {
        if (tpl.Heroes == null || tpl.Heroes.Length == 0) return true;
        return tpl.Heroes.Any(h =>
            h.Equals(hero, StringComparison.OrdinalIgnoreCase) ||
            h.Equals("Common", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Patch 20.2 官方 Day 1 合法放行的 10 位银阶商人 GUID（向后兼容旧属性名，直接引用 <see cref="OfficialEncounterSchedule.Day1AllowedSilverMerchantIds"/>）。
    /// 包含 Valpak / Herma / Shelter Shelby / The Tester / Tinker / Eli / Colt / Nautica / Aero / Laurel；
    /// Curio / Midsworth / Quixel 为 Day 2+，Barkun / Silvia 为 Day 3+，Orion 为 Day 4+。
    /// </summary>
    public static IReadOnlySet<string> Day1AllowedNeutralSilverMerchantIds => OfficialEncounterSchedule.Day1AllowedSilverMerchantIds;

    /// <summary>Patch 20.2 官方 Day 1 合法放行的 10 位银阶商人 GUID（语义清晰别名）。</summary>
    public static IReadOnlySet<string> Day1AllowedSilverMerchantIds => OfficialEncounterSchedule.Day1AllowedSilverMerchantIds;

    /// <summary>
    /// P2-28：是否启用人工扩展的单局唯一基座约束（B1&amp;B2 / Sterling 在官方 DB 与 2025-07-09 Hotfix 中均非单局唯一，默认关闭；
    /// 可按需开启以启用人工单局唯一限制）。
    /// </summary>
    public static bool EnforceArtificialSingleSpawnPedestals { get; set; } = false;

    /// <summary>P2-28：可配置的人工单局唯一基座 ID 集合（仅在 <see cref="EnforceArtificialSingleSpawnPedestals"/> 为 true 时生效）。</summary>
    public static HashSet<string> ArtificialSingleSpawnPedestalIds { get; } = new(StringComparer.OrdinalIgnoreCase)
    {
        CardPool.PedestalB1B2Id,
        CardPool.PedestalSterlingId,
    };

    /// <summary>
    /// 判断遭遇（常规基座、商人、中槽奇遇或右槽免费/保底事件）是否处于 Patch 20.2 官方允许的天数与小时窗口内。
    /// 全部 170 条官方遭遇规则统一托管于 <see cref="OfficialEncounterSchedule"/>。
    /// </summary>
    public static bool IsWithinOfficialDayWindow(CardPool.CardTemplate? enc, int day, int hour)
        => IsWithinOfficialDayWindow(enc, day, hour, hero: null, allowAmplifiedTravelAgent: false);

    /// <summary>带英雄上下文与自定义旅行社放大开关的官方天数/小时窗口校验（支持 Pol Pyg Day 4+ / 非 Pyg Day 6+ 及 Mod 自定义天数窗）。</summary>
    public static bool IsWithinOfficialDayWindow(
        CardPool.CardTemplate? enc,
        int day,
        int hour,
        string? hero,
        bool allowAmplifiedTravelAgent = false)
    {
        if (enc != null && (enc.ModMinDay.HasValue || enc.ModMaxDay.HasValue || enc.ModAllowedHours is { Length: > 0 }))
        {
            // P0-24：Mod 显式声明了天数窗或允许小时列表时优先尊重 Mod 调度规则
            if (enc.ModMinDay.HasValue && day < enc.ModMinDay.Value) return false;
            if (enc.ModMaxDay.HasValue && day > enc.ModMaxDay.Value) return false;
            if (enc.ModAllowedHours is { Length: > 0 } && !enc.ModAllowedHours.Contains(hour)) return false;
            return true;
        }
        return OfficialEncounterSchedule.IsWithinWindow(enc, day, hour, hero, allowAmplifiedTravelAgent);
    }

    /// <summary>
    /// 判断遭遇是否应按单局唯一（SingleSpawn）追踪：优先遵循 DB 原生 IsSingleSpawn（含 The Artist / The Cult / Takeover 奇遇）；
    /// P2-28：将无 DB 依据的人工唯一基座（B1&amp;B2 / Sterling）收敛至可配置开关 <see cref="EnforceArtificialSingleSpawnPedestals"/>。
    /// </summary>
    public static bool IsEffectiveSingleSpawnEncounter(CardPool.CardTemplate? tpl, BazaarCore.Models.CardTemplate? coreTpl = null)
    {
        if ((tpl?.IsSingleSpawn ?? false) || (coreTpl?.IsSingleSpawn ?? false))
            return true;
        string? id = tpl?.Id ?? coreTpl?.Id;
        if (string.IsNullOrWhiteSpace(id)) return false;
        if (id.Equals(CardPool.PedestalTheArtistId, StringComparison.OrdinalIgnoreCase) ||
            CardPool.NonHourlyMilestoneEnchantPedestalIds.Contains(id))
            return true;
        return EnforceArtificialSingleSpawnPedestals && ArtificialSingleSpawnPedestalIds.Contains(id);
    }

    private static readonly HashSet<string> EmptySingleSpawnSet = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>无尽模式后期特殊事件与高阶词条店权重倾斜、单局唯一放宽的起始天数（严格不影响标准模式 Day 1–10 分布）。</summary>
    public const int EndlessLateEncounterWeightStartDay = 13;

    private static readonly HashSet<string> EndlessLowCeilingMiddleFillerKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "gumballmachine",
        "julescafe",
        "mandala",
        "finnsbigbite",
        "eatingcontest",
    };

    private static readonly HashSet<string> EndlessKeywordOrEnchantMerchantKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "luxe",
        "serafina",
        "chronos",
        "cobweb",
        "flex",
        "freiya",
        "hef",
        "knightshade",
        "toksclocks",
        "aimbot",
        "gaseo",
        "goldie",
        "pinfeather",
        "privatepitchfork",
        "stickybeans",
        "tatiana",
        "theantiquarian",
    };

    /// <summary>
    /// 判断指定遭遇在无尽后期（Day 13+）是否应解除“单局唯一（IsSingleSpawn）”永久锁死，
    /// 允许跨天反复刷新（仍严格受当日去重 <c>dailyVisited</c>、同小时去重、禁用表与官方天数窗约束）。
    /// 覆盖：The Artist / 12 座野外附魔祭坛、Tok's Clocks、以及常驻高价值中槽特殊事件（The Cult / Aldric / Form / Haddy / Wink 等）；
    /// 严禁放行已过期的早期限时事件（Bex / Likit / Travel Agent / B1&amp;B2 / Sterling）与远征房间。
    /// </summary>
    public static bool IsEndlessRepeatableLateEncounter(
        CardPool.CardTemplate? tpl,
        int actualDay,
        CustomRunRuleSet? rules)
    {
        if (tpl == null || rules?.IsEndlessEnabled != true || actualDay < EndlessLateEncounterWeightStartDay)
            return false;
        if (CardPool.IsExpeditionRoomTemplate(tpl.Id))
            return false;
        if (IsExpiredByOfficialMaxDay(tpl, actualDay))
            return false;

        if (string.Equals(tpl.Type, "PedestalEncounter", StringComparison.OrdinalIgnoreCase))
            return true;

        if (OfficialEncounterSchedule.TryGetRule(tpl, out var rule) && rule != null)
        {
            if (rule.MaxDay != int.MaxValue || rule.Slot == EOfficialEncounterSlot.ExpeditionOrMilestone)
                return false;
            return rule.Slot is EOfficialEncounterSlot.LeftMerchant
                or EOfficialEncounterSlot.MiddleEvent
                or EOfficialEncounterSlot.MiddlePedestal;
        }

        // 未收录于官方表的常驻事件/商人（如自定义 Mod 事件）若未过 MaxDay 亦允许无尽后期复刷
        return string.Equals(tpl.Type, "EventEncounter", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 无尽模式后期（Day 13+）遭遇权重调节曲线：
    /// 显著抬升附魔祭坛、高阶词条/附魔/跨英雄商店与高价值特殊事件占比，温和压低普通青铜杂货店与中槽重复水事件占比，
    /// 并随天数从 Day 13 平滑过渡至 Day 25+；对非无尽模式或 Day 1–12 恒返回 1.0（零扰动官方实测分布）。
    /// </summary>
    public static double ComputeEndlessLateEncounterWeightMultiplier(
        CardPool.CardTemplate? tpl,
        EEncounterWeightCategory category,
        int actualDay,
        CustomRunRuleSet? rules)
    {
        if (tpl == null || rules?.IsEndlessEnabled != true || actualDay < EndlessLateEncounterWeightStartDay)
            return 1.0;

        static double Lerp(double start, double end, double alpha) => start + (end - start) * alpha;
        double t = Math.Clamp((actualDay - EndlessLateEncounterWeightStartDay) / 12.0, 0.0, 1.0);
        string key = OfficialEncounterSchedule.NormalizeKey(tpl.InternalName);
        ETier tier = ParseTier(tpl.StartingTier);
        bool isMerchant = category is EEncounterWeightCategory.MerchantItems or EEncounterWeightCategory.MerchantSkillsRare;

        if (isMerchant)
        {
            // 左槽商店：压低普通青铜/白银基础杂货店，显著抬升钻石附魔/词条/跨英雄商与黄金词条商
            if (tier >= ETier.Diamond
                || category == EEncounterWeightCategory.MerchantSkillsRare
                || key.Equals("luxe", StringComparison.OrdinalIgnoreCase)
                || key.Equals("serafina", StringComparison.OrdinalIgnoreCase)
                || key.Equals("toksclocks", StringComparison.OrdinalIgnoreCase))
            {
                return Lerp(4.5, 7.0, t);
            }
            if (tier == ETier.Gold || EndlessKeywordOrEnchantMerchantKeys.Contains(key))
            {
                return Lerp(2.4, 3.6, t);
            }
            if (tier == ETier.Bronze)
            {
                return Lerp(0.32, 0.16, t);
            }
            return Lerp(0.65, 0.42, t);
        }

        // 附魔祭坛（The Artist + 12 座野外定向附魔祭坛）：无尽后期大幅拉高
        if (category is EEncounterWeightCategory.PedestalEnchant or EEncounterWeightCategory.PedestalEnchantRandom)
        {
            return Lerp(3.0, 4.5, t);
        }

        // 中槽高价值神秘/异教/稀缺特殊事件（The Cult / Mysterious Portal / Shrouded Figure / Monster Ranch / BazaarCON 等）
        if (category == EEncounterWeightCategory.EventCultAndMystery)
        {
            return Lerp(3.5, 5.5, t);
        }

        // 中槽低上限重复水事件（糖果机 / 咖啡馆 / 曼陀罗等）：压低占比腾出空间给特殊事件
        if (EndlessLowCeilingMiddleFillerKeys.Contains(key))
        {
            return Lerp(0.35, 0.20, t);
        }

        // 其余中槽高阶特殊事件（Epic Battle / Form / Haddy / Wink / Aldric / Aurora Dome / Nufu / Zurphin's Safari / Advanced Training 等）
        if (OfficialEncounterSchedule.TryGetRule(tpl, out var rule) && rule?.Slot == EOfficialEncounterSlot.MiddleEvent)
        {
            if (tier >= ETier.Diamond)
                return Lerp(3.0, 4.8, t);
            if (tier == ETier.Gold)
                return Lerp(2.2, 3.4, t);
        }

        return 1.0;
    }

    private bool TryIncludeGuidOnlyEvent(
        List<CardPool.CardTemplate> targetPool,
        HashSet<string> includedIds,
        string templateId,
        Func<CardPool.CardTemplate, bool> isEligible,
        HashSet<string>? visitedSingleSpawnOverride = null)
    {
        if (includedIds.Contains(templateId)) return true;

        var tpl = _pool.GetIfAssetValid(templateId);
        if (tpl == null || !_pool.IsPlayerSpawnable(tpl, allowGuidOnly: true)) return false;
        if (!MatchesHeroOrCommon(tpl, _run.Hero.ToString())) return false;
        var singleSpawnSet = visitedSingleSpawnOverride ?? _run.VisitedSingleSpawnEncounterIds;
        if (tpl.IsSingleSpawn && singleSpawnSet != null && singleSpawnSet.Contains(tpl.Id)) return false;
        if (!isEligible(tpl)) return false;

        includedIds.Add(tpl.Id);
        targetPool.Add(tpl);
        return true;
    }

    private void TryIncludeGuidOnlyEvent(
        List<CardPool.CardTemplate> targetPool,
        string templateId,
        Func<CardPool.CardTemplate, bool> isEligible)
    {
        if (targetPool.Any(e => e.Id.Equals(templateId, StringComparison.OrdinalIgnoreCase))) return;

        var tpl = _pool.GetIfAssetValid(templateId);
        if (tpl == null || !_pool.IsPlayerSpawnable(tpl, allowGuidOnly: true)) return;
        if (!MatchesHeroOrCommon(tpl, _run.Hero.ToString())) return;
        if (tpl.IsSingleSpawn && _run.VisitedSingleSpawnEncounterIds.Contains(tpl.Id)) return;
        if (!isEligible(tpl)) return;

        targetPool.Add(tpl);
    }

    private void TryIncludeAmplifiedGuidOnlyEvent(
        List<CardPool.CardTemplate> targetPool,
        string templateId,
        double multiplier,
        ETier maxDayTier,
        Func<CardPool.CardTemplate, bool> isEligible)
    {
        if (multiplier <= 1.0) return;

        var tpl = _pool.GetIfAssetValid(templateId);
        if (tpl == null) return;
        // 绝不在有效天数解锁门槛前放行高阶 GuidOnly 奇遇（如 Diamond 阶需 Day >= 7）
        if (ParseTier(tpl.StartingTier) > maxDayTier) return;
        TryIncludeGuidOnlyEvent(targetPool, templateId, isEligible);
    }

    /// <summary>
    /// P0-15：消费 IsTakeover 字段的单次专属奇遇调度器：
    /// 接入全部 8 英雄专属传奇 GuidOnly IsTakeover 单次奇遇（Karnok Hidden Lake 自 Day 7+、Stelle Family Reunion 自 Day 8+、其余 6 英雄 Diamond 阶自 Day 6+，严格按英雄归属与 IsSingleSpawn 调度）。
    /// （注：Star Chart Treasure 34c27d0d 经 Patch 20.2 多源核验确认已淘汰 0 样本，现行 Star Chart 联动位于 The Docks，不再主动触发。）
    /// </summary>
    private CardPool.CardTemplate? TryRollTakeoverEncounter(
        string hero,
        int effectiveDay,
        PlayerState? queryPlayer,
        Random streamRng,
        Func<CardPool.CardTemplate, bool> isEligible,
        Func<CardPool.CardTemplate, double> getEncounterMultiplier,
        ISet<string>? dailyVisited)
    {
        // 8 英雄专属传奇 GuidOnly IsTakeover 单次奇遇（含 SpawningChance / SpawningChanceIncrement 局内递增表）
        var heroTakeovers = _pool.GetHeroTakeoverEncounters(hero);
        if (heroTakeovers.Count == 0) return null;

        var eligibleTakeovers = new List<CardPool.CardTemplate>();
        foreach (var tk in heroTakeovers)
        {
            if (_run.VisitedSingleSpawnEncounterIds.Contains(tk.Id)) continue;
            if (dailyVisited?.Contains(tk.Id) == true) continue;
            ETier tkTier = ParseTier(tk.StartingTier);
            int minUnlockDay = tkTier <= ETier.Silver ? 3 : 6;
            if (effectiveDay < minUnlockDay) continue;
            if (getEncounterMultiplier(tk) <= 0.0) continue;
            if (!isEligible(tk)) continue;
            eligibleTakeovers.Add(tk);
        }

        if (eligibleTakeovers.Count == 0) return null;

        var chosen = eligibleTakeovers.Count == 1
            ? eligibleTakeovers[0]
            : eligibleTakeovers[streamRng.Next(eligibleTakeovers.Count)];
        double tkMult = getEncounterMultiplier(chosen);
        // P0-1：废弃硬编码 defaultBaseChance=0.12（会导致 ~40%/天），改按 OfficialEncounterSchedule.DailyOfferedPct[day]
        // 反算单小时独立触发率 p_hour = 1 - (1 - p_day)^0.25，并兼容自定义倍率与 SpawningChance > 0 的卡
        double scheduleHourChance = OfficialEncounterSchedule.ComputeTakeoverHourChance(
            chosen,
            effectiveDay,
            fallbackHourChance: 0.005);
        return RollTakeoverChanceWithIncrement(chosen, defaultBaseChance: scheduleHourChance, tkMult, streamRng, maxChance: 0.95)
            ? chosen
            : null;
    }

    /// <summary>
    /// P0-3 / P2：对右槽候选池中同 NormalizedKey 的多阶 Always 变体（Gunpowder Cache / Moonlit Meadow 等）
    /// 按当天合法品阶与确定性 <paramref name="streamRng"/> 折叠为【唯一 1 张】入池，彻底消除同键多卡重复领权重导致的权重膨胀。
    /// </summary>
    private void CollapseDuplicateRightFreeVariants(
        List<CardPool.CardTemplate> rightEvents,
        int effectiveDay,
        Random streamRng)
    {
        if (rightEvents.Count <= 1) return;

        Dictionary<string, List<CardPool.CardTemplate>>? groupsByKey = null;
        var seenFirstByKey = new Dictionary<string, CardPool.CardTemplate>(rightEvents.Count, StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < rightEvents.Count; i++)
        {
            var ev = rightEvents[i];
            string key = OfficialEncounterSchedule.NormalizeKey(ev.InternalName);
            if (string.IsNullOrEmpty(key)) continue;

            if (seenFirstByKey.TryGetValue(key, out var first))
            {
                groupsByKey ??= new Dictionary<string, List<CardPool.CardTemplate>>(StringComparer.OrdinalIgnoreCase);
                if (!groupsByKey.TryGetValue(key, out var list))
                {
                    list = new List<CardPool.CardTemplate>(4) { first };
                    groupsByKey[key] = list;
                }
                list.Add(ev);
            }
            else
            {
                seenFirstByKey[key] = ev;
            }
        }

        if (groupsByKey == null) return;

        var chosenByKey = new Dictionary<string, CardPool.CardTemplate>(groupsByKey.Count, StringComparer.OrdinalIgnoreCase);
        foreach (string key in groupsByKey.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
        {
            var variants = groupsByKey[key];
            variants.Sort((a, b) =>
            {
                int tc = ParseTier(a.StartingTier).CompareTo(ParseTier(b.StartingTier));
                return tc != 0 ? tc : StringComparer.OrdinalIgnoreCase.Compare(a.Id, b.Id);
            });
            chosenByKey[key] = OfficialEncounterSchedule.PickRightFreeTierVariant(
                key,
                variants,
                effectiveDay,
                streamRng,
                _pool.TierChancesByDay);
        }

        var emittedKeys = new HashSet<string>(chosenByKey.Count, StringComparer.OrdinalIgnoreCase);
        int writeIdx = 0;
        for (int i = 0; i < rightEvents.Count; i++)
        {
            var ev = rightEvents[i];
            string key = OfficialEncounterSchedule.NormalizeKey(ev.InternalName);
            if (!string.IsNullOrEmpty(key) && chosenByKey.TryGetValue(key, out var chosen))
            {
                if (emittedKeys.Add(key))
                    rightEvents[writeIdx++] = chosen;
            }
            else
            {
                rightEvents[writeIdx++] = ev;
            }
        }

        if (writeIdx < rightEvents.Count)
            rightEvents.RemoveRange(writeIdx, rightEvents.Count - writeIdx);
    }

    /// <summary>
    /// P2-26：专用于 IsTakeover 遭遇的独立掷骰与局内 SpawningChanceIncrement 累积概率表：
    /// 命中后重置该遭遇的累积增量，未命中且配置了 SpawningChanceIncrement &gt; 0 时将增量写入 <see cref="RunState.TakeoverChanceBonuses"/>。
    /// </summary>
    public bool RollTakeoverChanceWithIncrement(
        CardPool.CardTemplate tpl,
        double defaultBaseChance,
        double mult,
        Random streamRng,
        double maxChance = 1.0)
    {
        double baseChance = tpl.SpawningChance > 0 ? tpl.SpawningChance : defaultBaseChance;
        double bonus = _run.TakeoverChanceBonuses.GetValueOrDefault(tpl.Id, 0.0);
        double effectiveChance = Math.Clamp((baseChance + bonus) * mult, 0.0, maxChance);
        if (streamRng.NextDouble() < effectiveChance)
        {
            _run.TakeoverChanceBonuses.Remove(tpl.Id);
            return true;
        }
        if (tpl.SpawningChanceIncrement > 0)
        {
            _run.TakeoverChanceBonuses[tpl.Id] = Math.Min(1.0, bonus + tpl.SpawningChanceIncrement);
        }
        return false;
    }

    private bool HasOwnedItemTemplate(string templateId, PlayerState? queryPlayer)
    {
        if (string.IsNullOrWhiteSpace(templateId)) return false;
        foreach (var entry in _run.Cards.Values)
        {
            // D3-P1-10：始终按逻辑模板 ID（ResolveCoreTemplateId）比对，避免借壳自定义卡误拦原版底座卡
            if (entry.Owner == ECombatantId.Player &&
                entry.Type == ECardType.Item &&
                RunState.ResolveCoreTemplateId(entry).Equals(templateId, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        if (queryPlayer != null)
        {
            if (queryPlayer.Hand.Cards.Any(c => c.Template.Id.Equals(templateId, StringComparison.OrdinalIgnoreCase)) ||
                queryPlayer.Stash.Cards.Any(c => c.Template.Id.Equals(templateId, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Patch 20.2 官方实测 Hazard 加权抽签（带同小时 + 同日规范名去重、单局唯一保护与阶梯回退链）：
    /// 结合 <see cref="OfficialEncounterSchedule.GetEmpiricalDrawWeight"/>（21.3 万局英雄归一化实测权重）、
    /// <c>game_modes.EncounterSpawnTierPercentages</c> 动态缩放系数与自定义倍率 <paramref name="weightMultiplier"/>，
    /// 使单日 4 轮无放回抽签的日级出现率精准收敛到官服实测分布。
    /// </summary>
    private CardPool.CardTemplate? RollEmpiricalSlotEncounterWithDailyDedup(
        IReadOnlyList<CardPool.CardTemplate> pool,
        ETier maxDayTier,
        HashSet<string> pickedIds,
        HashSet<string>? visitedSingleSpawn,
        HashSet<string>? dailyVisited,
        bool allowExceedDayCap,
        bool allowDailyFallback,
        Func<CardPool.CardTemplate, double>? weightMultiplier,
        ISet<string>? bannedIds,
        ISet<string>? tierExemptIds,
        int effectiveDay,
        bool isMerchantPool,
        Random rng)
    {
        if (pool.Count == 0) return null;

        var pickedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string pid in pickedIds)
        {
            var pt = _pool.Get(pid);
            string k = OfficialEncounterSchedule.NormalizeKey(pt?.InternalName);
            if (!string.IsNullOrEmpty(k))
                pickedKeys.Add(k);
        }

        if (dailyVisited is { Count: > 0 })
        {
            var visitedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string vid in dailyVisited)
            {
                var vt = _pool.Get(vid);
                string k = OfficialEncounterSchedule.NormalizeKey(vt?.InternalName);
                if (!string.IsNullOrEmpty(k))
                    visitedKeys.Add(k);
            }

            var unvisited = pool.Where(c =>
            {
                if (dailyVisited.Contains(c.Id)) return false;
                string ck = OfficialEncounterSchedule.NormalizeKey(c.InternalName);
                return string.IsNullOrEmpty(ck) || !visitedKeys.Contains(ck);
            }).ToList();

            if (unvisited.Count > 0)
            {
                var pick = RollEmpiricalSlotEncounter(
                    unvisited, maxDayTier, pickedIds, visitedSingleSpawn, allowExceedDayCap: false,
                    weightMultiplier, bannedIds, tierExemptIds, effectiveDay, isMerchantPool, pickedKeys, rng);
                if (pick != null) return pick;

                // 先在未出现池内放宽品阶上限，绝不抢先回退到当天已刷出过的遭遇
                if (allowExceedDayCap)
                {
                    pick = RollEmpiricalSlotEncounter(
                        unvisited, maxDayTier, pickedIds, visitedSingleSpawn, allowExceedDayCap: true,
                        weightMultiplier, bannedIds, tierExemptIds, effectiveDay, isMerchantPool, pickedKeys, rng);
                    if (pick != null) return pick;
                }
            }
            if (!allowDailyFallback) return null;
        }

        return RollEmpiricalSlotEncounter(
            pool, maxDayTier, pickedIds, visitedSingleSpawn, allowExceedDayCap,
            weightMultiplier, bannedIds, tierExemptIds, effectiveDay, isMerchantPool, pickedKeys, rng);
    }

    private CardPool.CardTemplate? RollEmpiricalSlotEncounter(
        IReadOnlyList<CardPool.CardTemplate> pool,
        ETier maxDayTier,
        HashSet<string> pickedIds,
        HashSet<string>? visitedSingleSpawn,
        bool allowExceedDayCap,
        Func<CardPool.CardTemplate, double>? weightMultiplier,
        ISet<string>? bannedIds,
        ISet<string>? tierExemptIds,
        int effectiveDay,
        bool isMerchantPool,
        ISet<string>? pickedKeys,
        Random rng)
    {
        if (pool.Count == 0) return null;

        var unpicked = pool
            .Where(c => !pickedIds.Contains(c.Id) &&
                        (pickedKeys == null || string.IsNullOrWhiteSpace(c.InternalName) || !pickedKeys.Contains(OfficialEncounterSchedule.NormalizeKey(c.InternalName))) &&
                        (bannedIds == null || !bannedIds.Contains(c.Id)) &&
                        (visitedSingleSpawn == null || !visitedSingleSpawn.Contains(c.Id)) &&
                        (weightMultiplier == null || weightMultiplier(c) > 0.0))
            .ToList();
        if (unpicked.Count == 0) return null;

        var available = unpicked
            .Where(e => ParseTier(e.StartingTier) <= maxDayTier ||
                        (tierExemptIds != null && tierExemptIds.Contains(e.Id)))
            .ToList();
        if (available.Count == 0)
        {
            if (!allowExceedDayCap) return null;
            ETier minRemainingTier = unpicked.Min(e => ParseTier(e.StartingTier));
            available = unpicked.Where(e => ParseTier(e.StartingTier) == minRemainingTier).ToList();
        }

        // 构建个体最终权重 = OfficialEncounterSchedule 实测 Hazard 权重 × DB 品阶配置缩放 × 自定义倍率
        double DbTierScale(ETier tier)
        {
            var pct = _repo.GameMode.EncounterSpawnTierPercentages;
            double canonicalDb = tier switch
            {
                ETier.Bronze => 0.4,
                ETier.Silver => 0.3,
                ETier.Gold => 0.2,
                ETier.Diamond => 0.1,
                _ => 0.05,
            };
            if (pct != null && pct.TryGetValue(tier.ToString(), out double rawDb) && rawDb >= 0 && canonicalDb > 0)
                return rawDb / canonicalDb;
            return 1.0;
        }

        var weighted = new List<(CardPool.CardTemplate Card, double Weight)>(available.Count);
        double total = 0.0;
        foreach (var c in available)
        {
            ETier tier = ParseTier(c.StartingTier);
            // 自定义 Mod 遭遇与合成测试遭遇给予中性基准权重（0.35），保障玩家自制 Mod 遭遇正常出场且不稀释原版官方分布；
            // 原版少量未收录事件链/兜底卡仍保持温和回退（0.12×品阶基线），并尊重模板自带的 SpawningChance 权重
            double fallbackW = (c.IsCustomModCard || c.IsSyntheticTestTemplate)
                ? 0.35
                : GetEncounterTierBaseWeight(effectiveDay, tier, isMerchantPool) * 0.12;
            if (c.SpawningChance > 0.0 && double.IsFinite(c.SpawningChance))
                fallbackW *= c.SpawningChance;
            double empW = OfficialEncounterSchedule.GetEmpiricalDrawWeight(c, effectiveDay, fallbackWeight: fallbackW);
            double dbScale = DbTierScale(tier);
            double customMult = weightMultiplier != null ? Math.Max(0.0, weightMultiplier(c)) : 1.0;
            double finalW = empW * dbScale * customMult;
            if (double.IsFinite(finalW) && finalW > 0.0)
            {
                weighted.Add((c, finalW));
                total += finalW;
            }
        }

        if (weighted.Count == 0 || total <= 0.0)
            return null;

        double r = rng.NextDouble() * total;
        double acc = 0.0;
        foreach (var (card, w) in weighted)
        {
            acc += w;
            if (r <= acc)
            {
                pickedIds.Add(card.Id);
                return card;
            }
        }

        var last = weighted[^1].Card;
        pickedIds.Add(last.Id);
        return last;
    }

    private CardPool.CardTemplate? RollDayTieredEncounterWithDailyDedup(
        IReadOnlyList<CardPool.CardTemplate> pool,
        ETier maxDayTier,
        HashSet<string> pickedIds,
        HashSet<string>? visitedSingleSpawn,
        HashSet<string>? dailyVisited,
        bool allowExceedDayCap = false,
        bool allowDailyFallback = true,
        Func<CardPool.CardTemplate, double>? weightMultiplier = null,
        ISet<string>? bannedIds = null,
        ISet<string>? tierExemptIds = null,
        int effectiveDay = 1,
        bool isMerchantPool = false)
    {
        if (pool.Count == 0) return null;

        // 收集本小时已抽中与本日已访问的遭遇 InternalName，防止同名多阶事件（如 Gunpowder Cache 银/金/钻、Moonlit Meadow 四阶）同小时/同日重刷
        var pickedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string pid in pickedIds)
        {
            var pt = _pool.Get(pid);
            if (!string.IsNullOrWhiteSpace(pt?.InternalName))
                pickedNames.Add(pt.InternalName);
        }

        if (dailyVisited is { Count: > 0 })
        {
            var visitedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string vid in dailyVisited)
            {
                var vt = _pool.Get(vid);
                if (!string.IsNullOrWhiteSpace(vt?.InternalName))
                    visitedNames.Add(vt.InternalName);
            }

            var unvisited = pool.Where(c =>
                !dailyVisited.Contains(c.Id) &&
                (string.IsNullOrWhiteSpace(c.InternalName) || !visitedNames.Contains(c.InternalName)))
                .ToList();
            if (unvisited.Count > 0)
            {
                var pick = RollDayTieredEncounter(unvisited, maxDayTier, pickedIds, visitedSingleSpawn, allowExceedDayCap: false, weightMultiplier, bannedIds, tierExemptIds, effectiveDay, isMerchantPool, pickedNames);
                if (pick != null) return pick;
            }
            if (!allowDailyFallback) return null;
        }

        return RollDayTieredEncounter(pool, maxDayTier, pickedIds, visitedSingleSpawn, allowExceedDayCap, weightMultiplier, bannedIds, tierExemptIds, effectiveDay, isMerchantPool, pickedNames);
    }

    /// <summary>在 ChoiceState 下发指定的 Day-start Expedition 房间候选项（供持票进入探索时选择）。</summary>
    public List<IGameSimEvent> DealExpeditionRoomChoices(IReadOnlyList<string> roomEncounterIds)
    {
        var events = new List<IGameSimEvent>();
        events.AddRange(ClearShelf());
        CurrentMaxSelections = 1;

        _run.State = ERunState.Choice;
        _run.CurrentEncounterId = null;
        _run.RerollCost = 0;
        _run.RerollsRemaining = 0;
        _run.SelectionRules = new TSelectionContextRules
        {
            CanSelectMultiple = false,
            SelectionIsFree = true,
            CanExit = false,
        };

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string roomId in roomEncounterIds)
        {
            if (string.IsNullOrWhiteSpace(roomId) || !seen.Add(roomId)) continue;
            var tpl = _pool.GetIfAssetValid(roomId);
            if (tpl == null) continue;
            var entry = CreateEncounterCandidate(tpl, ECardType.EventEncounter, "exp");
            // 持有门票进入房间时置零费用，绕过 DB 中默认占位高价 BuyPrice=9999999
            entry.Attributes[ECardAttributeType.BuyPrice] = 0;
            _run.Cards[entry.InstanceId] = entry;
            _run.SelectionSet.Add(entry.InstanceId);
            events.Add(new GameSimEventCardDealt(entry.InstanceId, entry.TemplateId.ToString(), ECardType.EventEncounter));
        }

        events.Add(new GameSimEventStateTransitioned(ERunState.Choice, null));
        return events;
    }

    /// <summary>
    /// V13.2 非商人事件阶级天数开放曲线（对照 GameData.db + BazaarDB / HowBazaar / Steam 社区实测）：
    ///   · Day 1–3：Bronze + Silver（基础事件与中前期事件；绝不在 Day 2–3 刷出金阶事件如 Grandmaster/Nufu/Library，仅官方特例 Travel Agent 豁免）；
    ///   · Day 4–6：开放至 Gold（Forja D4–10、Mountain Pass D4+、Farai D5+、The Artist D6+ 豁免）；
    ///   · Day 7+：全面开放至 Diamond / Legendary。
    /// </summary>
    private static ETier GetMaxEncounterTierForDay(int day) => day switch
    {
        <= 3 => ETier.Silver,
        <= 6 => ETier.Gold,
        _ => ETier.Legendary,
    };

    /// <summary>
    /// Patch 20.2 商人阶级天数上限：
    ///   · Day 1–5：Bronze + Silver 商人（单商精确起始/截止天由 OfficialEncounterSchedule 细粒度控制，如 Day 1 仅放行 10 名官方银商、Curio D2–5、Silvia D3–5、Pol Pyg D4+）；
    ///   · Day 6+：全面开放至 Gold / Diamond 商人（Aimbot/Goldie/Gaseo/Chronos/8 跨英雄钻商等集体 Day 6 解锁，Luxe/Serafina 由单卡规则锁定 Day 8+）。
    /// </summary>
    private static ETier GetMaxMerchantTierForDay(int day) => day switch
    {
        <= 5 => ETier.Silver,
        _ => ETier.Legendary,
    };

    public double GetEncounterTierBaseWeight(int effectiveDay, ETier tier, bool isMerchantPool = false)
    {
        // P2-26：读取 game_modes.EncounterSpawnTierPercentages（官方基线 Bronze:0.4 / Silver:0.3 / Gold:0.2 / Diamond:0.1），
        // 令前中期分段权重支持按配置表相对官方基线按比例缩放（标准 DB 下 scale=1.0 保持零回归，改表/Mod 即时生效）。
        var pct = _repo.GameMode.EncounterSpawnTierPercentages;
        double canonicalDb = tier switch
        {
            ETier.Bronze => 0.4,
            ETier.Silver => 0.3,
            ETier.Gold => 0.2,
            ETier.Diamond => 0.1,
            _ => 0.05,
        };
        double rawDb = 0;
        bool hasDbEntry = pct != null && pct.TryGetValue(tier.ToString(), out rawDb) && rawDb >= 0;
        double configuredDb = hasDbEntry ? rawDb : canonicalDb;
        double dbScale = canonicalDb > 0 ? configuredDb / canonicalDb : 1.0;

        if (isMerchantPool)
        {
            if (effectiveDay <= 1)
                return (tier == ETier.Bronze ? 0.80 : (tier == ETier.Silver ? 0.20 : 0.02)) * dbScale;
            if (effectiveDay <= 2)
                return (tier == ETier.Bronze ? 0.55 : (tier == ETier.Silver ? 0.45 : 0.02)) * dbScale;
            if (effectiveDay <= 4)
                return (tier == ETier.Bronze ? 0.35 : (tier == ETier.Silver ? 0.65 : 0.02)) * dbScale;
            if (effectiveDay <= 6)
                return (tier switch
                {
                    ETier.Bronze => 0.15,
                    ETier.Silver => 0.55,
                    ETier.Gold => 0.30,
                    _ => 0.02,
                }) * dbScale;
            if (effectiveDay <= 8)
                return (tier switch
                {
                    ETier.Bronze => 0.08,
                    ETier.Silver => 0.35,
                    ETier.Gold => 0.37,
                    ETier.Diamond => 0.20,
                    _ => 0.05,
                }) * dbScale;
        }
        else
        {
            if (effectiveDay <= 1)
                return (tier == ETier.Bronze ? 0.55 : (tier == ETier.Silver ? 0.45 : 0.02)) * dbScale;
            if (effectiveDay <= 3)
                return (tier == ETier.Bronze ? 0.40 : (tier == ETier.Silver ? 0.60 : 0.02)) * dbScale;
            if (effectiveDay <= 6)
                return (tier switch
                {
                    ETier.Bronze => 0.22,
                    ETier.Silver => 0.46,
                    ETier.Gold => 0.32,
                    _ => 0.05,
                }) * dbScale;
        }

        // Day 7+ 事件 / Day 9+ 商人回归官方 game_modes.EncounterSpawnTierPercentages (0.4 / 0.3 / 0.2 / 0.1)
        return (hasDbEntry && configuredDb > 0) ? configuredDb : 0.05;
    }

    private CardPool.CardTemplate? RollDayTieredEncounter(
        IReadOnlyList<CardPool.CardTemplate> pool,
        ETier maxDayTier,
        HashSet<string> pickedIds,
        HashSet<string>? visitedSingleSpawn,
        bool allowExceedDayCap = false,
        Func<CardPool.CardTemplate, double>? weightMultiplier = null,
        ISet<string>? bannedIds = null,
        ISet<string>? tierExemptIds = null,
        int effectiveDay = 1,
        bool isMerchantPool = false,
        ISet<string>? pickedNames = null)
    {
        if (pool.Count == 0) return null;

        var unpicked = pool
            .Where(c => !pickedIds.Contains(c.Id) &&
                        (pickedNames == null || string.IsNullOrWhiteSpace(c.InternalName) || !pickedNames.Contains(c.InternalName)) &&
                        (bannedIds == null || !bannedIds.Contains(c.Id)) &&
                        (visitedSingleSpawn == null || !visitedSingleSpawn.Contains(c.Id)) &&
                        (weightMultiplier == null || weightMultiplier(c) > 0.0))
            .ToList();
        if (unpicked.Count == 0) return null;

        // 严格只从不高于当日阶级上限（或已豁免天数阶级拦截的动态解锁/TravelAgent/Forja）的未抽选候选中抽取；
        // 仅当整池符合上限的候选全部被抽光且显式允许兜底（如极简测试 DB）时，才按最低可用阶补足空位。
        var available = unpicked
            .Where(e => ParseTier(e.StartingTier) <= maxDayTier ||
                        (tierExemptIds != null && tierExemptIds.Contains(e.Id)))
            .ToList();
        if (available.Count == 0)
        {
            if (!allowExceedDayCap) return null;
            ETier minRemainingTier = unpicked.Min(e => ParseTier(e.StartingTier));
            available = unpicked.Where(e => ParseTier(e.StartingTier) == minRemainingTier).ToList();
        }

        var byTier = available.GroupBy(c => ParseTier(c.StartingTier))
                              .ToDictionary(g => g.Key, g => (IReadOnlyList<CardPool.CardTemplate>)g.ToList());

        var weightedTiers = new List<(ETier Tier, double Weight)>();
        foreach (var (tier, tierCards) in byTier)
        {
            double basePct = GetEncounterTierBaseWeight(effectiveDay, tier, isMerchantPool);
            // V13.2 池容平滑系数：当多阶共存且某一阶仅剩 1~3 张卡（例如 Day 1 凡妮莎青铜非商事件仅 2 张、或银商仅 Curio 1 张）时，
            // 按 sqrt(count / 4) 温和折算桶权，杜绝极少数卡吃掉 70% 权重反复刷屏。
            if (byTier.Count > 1 && tierCards.Count < 4)
            {
                basePct *= Math.Sqrt(tierCards.Count / 4.0);
            }
            double tierWeight = basePct;
            if (weightMultiplier != null)
            {
                double sumBase = 0.0;
                double sumWeighted = 0.0;
                foreach (var c in tierCards)
                {
                    // P2-26：不再将 SpawningChance 误作普通池相对权重
                    const double baseW = 1.0;
                    double mult = Math.Max(0.0, weightMultiplier(c));
                    sumBase += baseW;
                    sumWeighted += baseW * mult;
                }
                tierWeight = sumBase > 0.0 ? basePct * (sumWeighted / sumBase) : basePct;
            }
            if (tierWeight > 0.0)
                weightedTiers.Add((tier, tierWeight));
        }

        double total = weightedTiers.Sum(t => t.Weight);
        if (total > 0)
        {
            double roll = Rng.Main.NextDouble() * total;
            double acc = 0;
            ETier chosenTier = weightedTiers[0].Tier;
            foreach (var (tier, w) in weightedTiers)
            {
                acc += w;
                if (roll < acc)
                {
                    chosenTier = tier;
                    break;
                }
            }

            if (byTier.TryGetValue(chosenTier, out var tierList))
            {
                var pick = _pool.RollWeightedEncounter(tierList, pickedIds, visitedSingleSpawn, Rng.Main, weightMultiplier, bannedIds);
                if (pick != null) return pick;
            }
        }

        return _pool.RollWeightedEncounter(available, pickedIds, visitedSingleSpawn, Rng.Main, weightMultiplier, bannedIds);
    }

    /// <summary>
    /// 进入商人或事件遭遇后（ERunState.Encounter），严格按该遭遇的 SelectionContext（SpawnContext + Rules）
    /// 与英雄/Day/Hour/当前盘面条件抽取真实选项，并完整映射 SelectionContextRules。
    /// 彻底移除给无商品纯随机奇遇塞 3 件普通商店物品的兜底逻辑（仅当确为商店模板且池空时回退同英雄商店池）。
    /// </summary>
    public List<IGameSimEvent> DealEncounterShelf(string encounterTemplateId, bool isReroll = false)
        => DealEncounterShelf(encounterTemplateId, isReroll, playerState: null, ownedMaxTiers: null);

    public List<IGameSimEvent> DealEncounterShelf(
        string encounterTemplateId,
        bool isReroll,
        PlayerState? playerState,
        IReadOnlyDictionary<string, CardTier>? ownedMaxTiers = null)
        => DealEncounterShelf(encounterTemplateId, isReroll, playerState, ownedMaxTiers, ActiveRules, ArchetypeIndex);

    public List<IGameSimEvent> DealEncounterShelf(
        string encounterTemplateId,
        bool isReroll,
        PlayerState? playerState,
        IReadOnlyDictionary<string, CardTier>? ownedMaxTiers,
        CustomRunRuleSet? customRules,
        CardArchetypeIndex? archetypeIndex = null,
        bool applySyntheticDiscounts = true,
        int? spawnCountOverride = null)
    {
        // 问题 6 & Bug 2 修复：isReroll == true 时保留刷新前非空 CurrentMaxSelections、BaseRerollCost，
        // 以及本次访问累计已展示过的逻辑模板 ID（含刷新前仍在货架上的商品与此前已买走的商品），
        // 防止 ClearShelf() 清空状态导致重掷刷出刷新前同卡或刷价/上限异常
        int? preservedMaxSelections = isReroll ? CurrentMaxSelections : null;
        uint? preservedBaseRerollCost = isReroll ? _run.BaseRerollCost : null;
        int preservedFreeShopRerolls = isReroll ? _run.PendingShopFreeRerollsRemaining : 0;
        HashSet<string>? previousShelfTemplateIds = null;
        HashSet<string>? preservedSeenTemplateIds = null;
        if (isReroll)
        {
            previousShelfTemplateIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string selId in _run.SelectionSet)
            {
                if (string.Equals(selId, _run.ActiveEncounterCardInstanceId, StringComparison.Ordinal))
                    continue;
                if (_run.Cards.TryGetValue(selId, out var prevEntry))
                {
                    string prevTplId = RunState.ResolveCoreTemplateId(prevEntry);
                    if (!string.IsNullOrWhiteSpace(prevTplId))
                        previousShelfTemplateIds.Add(prevTplId);
                }
            }
            bool sameEncounter = string.IsNullOrEmpty(_run.CurrentEncounterId)
                || string.Equals(_run.CurrentEncounterId, encounterTemplateId, StringComparison.OrdinalIgnoreCase);
            preservedSeenTemplateIds = sameEncounter
                ? new HashSet<string>(_run.CurrentEncounterSeenTemplateIds, StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            preservedSeenTemplateIds.UnionWith(previousShelfTemplateIds);
        }

        // G-11b（WIRE_W3_REROLL_EVENT_FILL）：在清货架与覆写 SelectionRules 之前记录原状态与原线缆刷新能力，
        // 供退场时准确判定“同态 Encounter->Encounter 刷新能力从有变无”，由上游主动补发 RerollCostChanged。
        var prevStateForWireReroll = _run.State;
        var prevWireReroll = _run.ResolveWireRerollFields();

        var events = new List<IGameSimEvent>();
        events.AddRange(ClearShelf());

        var coreTpl = _repo.GetCard(encounterTemplateId);
        var poolTpl = _pool.Get(encounterTemplateId);
        var shopRules = coreTpl?.ShopRules;
        bool isWonderlandShop = IsShopRulesMerchant(shopRules);
        bool isMerchant = isWonderlandShop || IsMerchantEncounter(poolTpl, coreTpl);

        // V4 领域舞台特效登记（进入奇境/事件时自动挂上对应舞台特效）
        if (coreTpl?.StageEffects is { Count: > 0 })
        {
            bool stageChanged = false;
            foreach (string eff in coreTpl.StageEffects)
            {
                if (_run.AddStageEffect(eff))
                    stageChanged = true;
            }
            if (stageChanged)
                _run.VisualBindingsRevision++;
        }

        var rules = coreTpl?.SelectionContext?.Rules ?? poolTpl?.SelectionContext?.Rules;
        if (isWonderlandShop)
        {
            int freeRerolls = Math.Max(0, shopRules!.FreeRerolls);
            int totalRerolls = Math.Max(3, 3 + freeRerolls);
            ApplySelectionContextRules(
                new SelectionRulesData
                {
                    CanSelectMultiple = true,
                    SelectionIsFree = false,
                    CanExit = true,
                    RerollRules = new RerollRulesData
                    {
                        TotalAllowedRerolls = totalRerolls,
                        StartingCost = 2,
                        CostIncrease = 0,
                        CostMax = 2,
                    }
                },
                isMerchantFallback: true,
                isReroll: isReroll);
            if (!isReroll)
            {
                _run.PendingShopFreeRerollsRemaining = freeRerolls;
                _run.BaseRerollCost = 2;
                _run.RerollCost = ComputeEffectiveRerollCost(2);
                _run.RerollsRemaining = (uint)totalRerolls;
            }
        }
        else
        {
            ApplySelectionContextRules(rules, isMerchant, isReroll);
        }
        if (isReroll)
        {
            if (preservedMaxSelections.HasValue)
                CurrentMaxSelections = preservedMaxSelections;
            if (preservedBaseRerollCost.HasValue)
                _run.BaseRerollCost = preservedBaseRerollCost;
            if (preservedFreeShopRerolls > 0)
            {
                _run.PendingShopFreeRerollsRemaining = preservedFreeShopRerolls;
                _run.RerollCost = ComputeEffectiveRerollCost(_run.BaseRerollCost ?? _run.RerollCost);
            }
            if (preservedSeenTemplateIds != null)
            {
                foreach (string seenId in preservedSeenTemplateIds)
                    _run.CurrentEncounterSeenTemplateIds.Add(seenId);
            }
        }

        _run.State = ERunState.Encounter;
        _run.CurrentEncounterId = encounterTemplateId;

        int day = (int)_run.Day;
        _chances.CurrentDay = day;
        string hero = _run.Hero.ToString();

        var ownedSkillMaxTiers = BuildOwnedSkillMaxTiers(playerState);
        // G-09（BUG-THK5 / M04A078B25DF2）：仅商人商店才按玩家已持有物品最高品阶过滤货池；
        // 非商人免费物品事件（如微缩世界小芽 Sprout）绝不因调用方传入 ownedMaxTiers 而误过滤玩家背包已有掉落物！
        var effectiveOwnedMaxTiers = isMerchant
            ? (ownedMaxTiers != null
                ? new Dictionary<string, CardTier>(ownedMaxTiers, StringComparer.OrdinalIgnoreCase)
                : BuildOwnedMaxTiers(_run, playerState))
            : null;
        if (isMerchant && effectiveOwnedMaxTiers != null)
        {
            foreach (var (skId, skTier) in ownedSkillMaxTiers)
            {
                var coreSkTier = ToCoreTier(skTier);
                if (!effectiveOwnedMaxTiers.TryGetValue(skId, out var curTier) || coreSkTier > curTier)
                    effectiveOwnedMaxTiers[skId] = coreSkTier;
            }
        }
        else if (!isMerchant && ownedSkillMaxTiers.Count > 0)
        {
            // 非商人技能事件（如黄金技能事件/免费技能三选一）：将已满阶（Diamond+）技能纳入 SpawnQueryEngine 过滤，
            // 防止无尽后期反复刷出已满阶技能（不提示升级且点买会被拦截，令玩家误以为旧技能被挤掉）；
            // 未满阶技能保留由 tryAcceptCard 按 CanOfferOwnedSkill(offeredTier >= ownedTier) 放行合法升阶。
            foreach (var (skId, skTier) in ownedSkillMaxTiers)
            {
                if (skTier >= ETier.Diamond)
                {
                    effectiveOwnedMaxTiers ??= new Dictionary<string, CardTier>(StringComparer.OrdinalIgnoreCase);
                    effectiveOwnedMaxTiers[skId] = ToCoreTier(skTier);
                }
            }
        }
        IReadOnlySet<string>? validAssetIds = _pool.GetEffectiveValidAssetIds();
        var effectiveCustomRules = customRules ?? ActiveRules ?? _run.CustomRules;
        var archetypeResolver = ResolveArchetypeResolver(effectiveCustomRules, archetypeIndex);
        var shelfRng = ResolveStreamRng(
            isReroll ? DailyChallengeSeedGenerator.StreamReroll : DailyChallengeSeedGenerator.StreamShop,
            isReroll ? _run.DailyRerollSequence : 0);

        // 商店刷新策略扩展：沙盒无限免刷 / 血色黑市 0 金刷（消耗生命上限）/ 商店全折刷费减半 / BossRush Hour 1 首刷免费 / 海克斯首刷免费 / P0-22 自定义词条与模式首刷免费
        var customMutSummary = ResolveActiveMutatorSummary(effectiveCustomRules);
        var hexSummary = ResolveActiveHextechSummary();
        double effectiveHighTierBonusPct = Math.Clamp(
            (effectiveCustomRules?.ShopHighTierBonusPct ?? 0.0) + hexSummary.ShopHighTierBonusPct,
            0.0, 100.0);
        if (isReroll)
        {
            _run.FreeFirstShopRerollPending = false;
        }
        else if (isMerchant && (effectiveCustomRules != null || hexSummary.FreeFirstShopReroll))
        {
            bool isSkillMerchant = IsSkillMerchantEncounter(poolTpl, coreTpl);
            ApplyMerchantEntryRerollMutators(effectiveCustomRules, customMutSummary, hexSummary, isSkillMerchant);
        }
        else
        {
            _run.FreeFirstShopRerollPending = false;
        }

        var dealtList = new List<RunState.CardEntry>();
        var usedTemplateIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool isPaidContext = !_run.SelectionRules.SelectionIsFree;
        int usedWidth = 0;
        // G-12（#5568-#5579）：万物附魔/海克斯 100% 附魔商店下，先跳过入池前的未附魔局部光环预演，
        // 统一在 2c 附魔落地后复用单份 PlayerState 预览容器一次性完成同步，消除每卡两次重建与重复光环计算。
        bool deferItemLocalAuraSync = effectiveCustomRules?.HasMutator(MutatorCatalog.AllEnchanted) == true
            || hexSummary.ShopEnchantChance >= 1.0 - 1e-9;
        PlayerState? sharedShelfPreview = null;
        PlayerState GetOrCreateSharedShelfPreview()
            => sharedShelfPreview ??= CreateLocalShelfPreviewPlayerState(inst: null);

        // 1. 按 EventEncounter 的 SelectionRequirements 与 SelectionContext.SpawnContext 抽取真实选项
        var queryPlayer = playerState ?? BuildDummyQueryPlayer(hero, day);
        var ctx = new RuleExecutionContext(_repo, RuleScope.OutOfCombat, queryPlayer, queryPlayer, shelfRng)
        {
            CurrentDay = day,
            CurrentHour = (int)_run.Hour,
            CurrentEncounterId = encounterTemplateId,
            PlayMode = _run.PlayMode.ToString(),
            SelfCard = coreTpl != null ? new CardInstance(coreTpl) : null,
        };

        var spawnContext = coreTpl?.SelectionContext?.SpawnContext ?? poolTpl?.SelectionContext?.SpawnContext;
        var goodsKind = ResolveMerchantGoodsKind(poolTpl, coreTpl, spawnContext, isMerchant);

        // S21 旅行社（The Travel Agent）改版为直出 3 张探险门票，带官方 Day < 6 / < 9 / < 10 过期前置；
        // 按自建服「远征门票永不过期」规则，Day 6+ / 无尽高天进旅行社时统一按 Day 5 评估门票前置，确保 3 张门票全天可买。
        if (string.Equals(encounterTemplateId, CardPool.TravelAgentEncounterId, StringComparison.OrdinalIgnoreCase) && day >= 6)
        {
            ctx.CurrentDay = 5;
        }

        // V13.1 问题 #6：无尽/加时天数（Day > NumberOfDays，如 Day 11+）遇 Wishing Fountain 等仅定义 Day 1..10 分支的事件时，
        // 若原始天数无法命中任何 TPrerequisiteRun 天数分支、而钳制至 NumberOfDays（Day 10）可命中，则优雅回退至上限日，
        // 彻底根治 Wishing Fountain 在 Day 11+ 退化为 1 个选项的缺陷。
        int maxBaseDays = Math.Max(1, _repo.GameMode.NumberOfDays);
        if (day > maxBaseDays && spawnContext?.Groups is { Count: > 0 } rawGroups)
        {
            bool hasRunDayGroups = rawGroups.Any(g =>
                g.Prerequisites != null &&
                g.Prerequisites.Any(p => string.Equals(p.Type, "TPrerequisiteRun", StringComparison.Ordinal)));
            if (hasRunDayGroups)
            {
                int matchedAtActualDay = rawGroups.Count(g =>
                    g.Prerequisites != null &&
                    g.Prerequisites.Any(p => string.Equals(p.Type, "TPrerequisiteRun", StringComparison.Ordinal)) &&
                    ValueAndConditionEvaluator.EvaluatePrerequisites(g.Prerequisites, ctx));
                if (matchedAtActualDay == 0)
                {
                    ctx.CurrentDay = maxBaseDays;
                }
            }
        }

        bool allowDuplicates = (_run.SelectionRules.SelectionIsFree && _run.SelectionRules.CanSelectMultiple)
                            || HasAllowDuplicatesBehavior(spawnContext);
        bool allowPlayerDuplicates = HasAllowPlayerDuplicatesBehavior(spawnContext);

        // Bug 2（方案 A1）：同次进店重掷优先排除本次访问累计已见模板（含已买与未买）；
        // 常规单刷商店（TotalAllowedRerolls == 1）严格对齐官方允许小池少于 3 张（仅在 0 张空店时兜底回退）；
        // 多次/无限重掷商店（Pearl's Dig Site / Aerodrome / 沙盒无限刷 / 血色黑市）抽干后自动清空更早轮开启新一轮循环，同时尽量避开紧邻上一轮货架。
        bool useVisitRerollDedup = isReroll && !allowDuplicates && _run.CurrentEncounterSeenTemplateIds.Count > 0;
        bool isMultiRerollShop =
            (effectiveCustomRules?.IsSandboxRun == true && effectiveCustomRules.SandboxFreeInfiniteReroll)
            || effectiveCustomRules?.HasMutator(MutatorCatalog.BloodMarket) == true
            || _run.SelectionRules.RerollRules == null
            || _run.SelectionRules.RerollRules.TotalAllowedRerolls == null
            || _run.SelectionRules.RerollRules.TotalAllowedRerolls > 1;
        bool didCycleReset = false;

        IReadOnlySet<string>? BuildFilteredValidAssetIds(IReadOnlySet<string>? excludedIds)
        {
            if (excludedIds == null || excludedIds.Count == 0)
                return validAssetIds;
            return new ExcludedAssetIdSetView(validAssetIds, _repo.CardsById, excludedIds);
        }

        // 若存在海克斯商店高阶概率加成，为本次 SpawnQueryEngine 与物品商空池回退统一派生叠加后的规则视图
        CustomRunRuleSet? rulesForSpawn = effectiveCustomRules;
        if (hexSummary.ShopHighTierBonusPct > 1e-6)
        {
            rulesForSpawn = (effectiveCustomRules ?? new CustomRunRuleSet()).CloneNormalized(
                extraMutators: null,
                preserveUnregisteredMutators: true);
            rulesForSpawn.ShopHighTierBonusPct = effectiveHighTierBonusPct;
        }

        if (isWonderlandShop && shopRules != null)
        {
            DealWonderlandRuleShopItems(
                shopRules,
                hero,
                day,
                dealtList,
                usedTemplateIds,
                ref usedWidth,
                effectiveOwnedMaxTiers,
                effectiveHighTierBonusPct,
                shelfRng,
                useVisitRerollDedup ? _run.CurrentEncounterSeenTemplateIds : null);
        }
        else if (spawnContext != null && CheckEncounterRequirements(poolTpl, coreTpl, ctx))
        {
            if (string.Equals(spawnContext.Type, "TSpawnContextMirror", StringComparison.OrdinalIgnoreCase))
            {
                int limit = spawnCountOverride is > 0
                    ? spawnCountOverride.Value
                    : (int)Math.Round(ValueAndConditionEvaluator.EvaluateValue(spawnContext.Limit, ctx, 3));
                if (limit <= 0) limit = 3;
                // D6-P1-10 + D3-P1-10：先按 InstanceId 确定性排序再经 shelfRng Fisher-Yates 洗牌，并按逻辑模板 ID 解析自定义卡
                var ownedItems = _run.Cards.Values
                    .Where(c => c.Owner == ECombatantId.Player &&
                                c.Type == ECardType.Item &&
                                _pool.IsAssetValid(RunState.ResolveCoreTemplateId(c)))
                    .OrderBy(c => c.InstanceId, StringComparer.Ordinal)
                    .ToList();
                for (int si = ownedItems.Count - 1; si > 0; si--)
                {
                    int sj = shelfRng.Next(si + 1);
                    (ownedItems[si], ownedItems[sj]) = (ownedItems[sj], ownedItems[si]);
                }

                void DealMirrorPass(IReadOnlySet<string>? excludedIds)
                {
                    foreach (var src in ownedItems)
                    {
                        if (dealtList.Count >= limit) break;
                        string srcTplId = RunState.ResolveCoreTemplateId(src);
                        if (!allowDuplicates && usedTemplateIds.Contains(srcTplId)) continue;
                        if (excludedIds != null && excludedIds.Contains(srcTplId)) continue;
                        var srcCore = _repo.GetCard(srcTplId);
                        if (srcCore == null) continue;
                        // P0-03 + Layer 1B：镜像候选卡改走 CloneNonCombatState 完整保留玩家原卡全部副附魔与永久成长，并透传统一 InstanceId
                        string copyInstId = NewId("itm");
                        CardInstance copyInst;
                        if (src.CoreCard != null)
                        {
                            EnchantmentConvergenceHub.RestoreCoreEnchantmentsFromEntry(src.CoreCard, src);
                            copyInst = src.CoreCard.CloneNonCombatState(copyInstId);
                        }
                        else
                        {
                            copyInst = new CardInstance(srcCore, ToCoreTier(src.Tier), src.Enchantment?.ToString(), copyInstId);
                            EnchantmentConvergenceHub.RestoreCoreEnchantmentsFromEntry(copyInst, src);
                        }
                        _run.MetadataOverrides?.ApplyToCard(copyInst);
                        int slotWidth = GetShelfSlotWidth(copyInst);
                        if (usedWidth + slotWidth > MaxShelfSlotWidth) continue;
                        var entry = CreateEntryFromCoreInstance(copyInst, _run.SelectionRules.SelectionIsFree, explicitInstanceId: copyInstId);
                        if (isPaidContext && entry.Attributes.GetValueOrDefault(ECardAttributeType.BuyPrice, 0) <= 0)
                            continue;
                        if (!allowDuplicates)
                            usedTemplateIds.Add(srcTplId);
                        dealtList.Add(entry);
                        usedWidth += slotWidth;
                    }
                }

                DealMirrorPass(useVisitRerollDedup ? _run.CurrentEncounterSeenTemplateIds : null);
                if (useVisitRerollDedup)
                {
                    bool hasOlderRounds = previousShelfTemplateIds != null
                        && _run.CurrentEncounterSeenTemplateIds.Count > previousShelfTemplateIds.Count;
                    if (isMultiRerollShop)
                    {
                        if ((dealtList.Count == 0 || (dealtList.Count < limit && usedWidth < MaxShelfSlotWidth)) && hasOlderRounds)
                        {
                            didCycleReset = true;
                            DealMirrorPass(previousShelfTemplateIds);
                        }
                        if (dealtList.Count == 0)
                        {
                            didCycleReset = true;
                            DealMirrorPass(null);
                        }
                    }
                    else if (dealtList.Count == 0)
                    {
                        if (hasOlderRounds)
                            DealMirrorPass(previousShelfTemplateIds);
                        if (dealtList.Count == 0)
                            DealMirrorPass(null);
                    }
                }
            }
            else
            {
                // V13.1 问题 #6：保持官方 Sequential 原始分组顺序，优先保底全部无条件基础项不被多条件项挤出 Limit；
                // 并仅对 Item 货架应用 MaxShelfSlotWidth=10 截断，对 EncounterStep/EventEncounter/PedestalEncounter 严格尊重模板 Limit。
                var prioritizedSpawnCtx = PrioritizeSequentialConditionalGroups(spawnContext, ctx);
                var normalizedCtx = NormalizeSequentialSingleGroupQuery(prioritizedSpawnCtx);
                normalizedCtx = EncounterStepEngine.FilterExpiredExpeditionTicketsInSpawnContext(
                    normalizedCtx,
                    day,
                    (int)_run.Hour);
                var spawnCtxForRoll = spawnCountOverride is > 0
                    ? new RuleNode
                    {
                        Type = normalizedCtx.Type,
                        SelectionMethod = normalizedCtx.SelectionMethod,
                        Limit = new RuleNode { Type = "TFixedValue", RawValueNode = JsonSerializer.SerializeToElement((double)spawnCountOverride.Value) },
                        Behaviors = normalizedCtx.Behaviors,
                        Groups = normalizedCtx.Groups,
                        Filters = normalizedCtx.Filters,
                        Prerequisites = normalizedCtx.Prerequisites,
                    }
                    : normalizedCtx;
                int targetSpawnCount = spawnCountOverride is > 0
                    ? spawnCountOverride.Value
                    : Math.Max(1, (int)Math.Round(ValueAndConditionEvaluator.EvaluateValue(spawnCtxForRoll.Limit, ctx, 3)));
                // V15.3 问题 1 根治：将后置校验作为 tryAcceptCard 接入 SpawnQueryEngine，
                // 当商店/事件抽到已拥有更高阶物品、超货架宽度、或 BuyPrice<=0 时自动继续重抽回补至目标 Limit，不再无声缺失货架格子！
                void RunSpawnQueryPass(IReadOnlySet<string>? excludedIds, int? countOverrideForPass)
                {
                    var passValidAssetIds = BuildFilteredValidAssetIds(excludedIds);
                    SpawnQueryEngine.SpawnCards(
                        spawnCtxForRoll,
                        ctx,
                        defaultCountOverride: countOverrideForPass,
                        ownedMaxTiers: effectiveOwnedMaxTiers,
                        validAssetIds: passValidAssetIds,
                        archetypeResolver,
                        rulesForSpawn,
                        maxItemSlotWidthProvider: () => Math.Max(0, MaxShelfSlotWidth - usedWidth),
                        spawnAppliesTiny: false,
                        tryAcceptCard: inst =>
                        {
                            var itemPoolTpl = _pool.Get(inst.Template.Id);
                            if (!_pool.IsPlayerSpawnableId(inst.Template.Id, allowGuidOnly: true) &&
                                !IsFaraiExplicitPackageOption(encounterTemplateId, inst.Template))
                            {
                                return false;
                            }
                            // P1-25：过滤已过期探险门票
                            if (CardPool.IsExpeditionTicketExpired(inst.Template.Id, day, (int)_run.Hour))
                                return false;
                            // P0-13 + Patch 20.2 + Layer 2 统一动态遭遇门控：
                            // 拦截 ExclusionSet、已淘汰/系统卡、超出官方 MaxDay 上限的过期前期遭遇（含 B1&B2 / Sterling / Curio / Silvia 等）以及无匹配持有物的基座
                            if (inst.Template.Type is "EventEncounter" or "PedestalEncounter" &&
                                !IsAllowedInDynamicEncounterSpawn(itemPoolTpl, inst.Template, spawnCtxForRoll, day, (int)_run.Hour, queryPlayer, shelfRng))
                            {
                                return false;
                            }
                            // 对子遭遇/步骤选项（如 EncounterStep）在发牌阶段即校验天数/局外 Run 前置条件
                            if (inst.Template.Type is "EncounterStep" or "EventEncounter" or "PedestalEncounter" or "CombatEncounter" &&
                                !CheckChildOptionRunPrerequisites(itemPoolTpl, inst.Template, ctx))
                            {
                                return false;
                            }
                            if (isPaidContext && inst.Template.Type is "Item" or "Skill" &&
                                IsZeroBuyPriceOrFreePackage(itemPoolTpl, inst.Template, inst.Tier.ToString()))
                            {
                                return false;
                            }
                            if (isMerchant && !allowPlayerDuplicates &&
                                inst.Template.Type is "Item" or "Skill" &&
                                IsBlockedByOwnedMaxTiers(inst.Template.Id, inst.Tier, effectiveOwnedMaxTiers))
                            {
                                return false;
                            }
                            if (!isMerchant && !allowPlayerDuplicates &&
                                string.Equals(inst.Template.Type, "Skill", StringComparison.OrdinalIgnoreCase) &&
                                !CanOfferOwnedSkill(inst.Template.Id, ParseTier(inst.Tier.ToString()), ownedSkillMaxTiers))
                            {
                                return false;
                            }
                            if (excludedIds != null && excludedIds.Contains(inst.Template.Id))
                                return false;
                            if (!allowDuplicates && usedTemplateIds.Contains(inst.Template.Id))
                                return false;

                            bool isItemShelfCard = string.Equals(inst.Template.Type, "Item", StringComparison.OrdinalIgnoreCase);
                            bool isSkillShelfCard = string.Equals(inst.Template.Type, "Skill", StringComparison.OrdinalIgnoreCase);
                            int slotWidth = isItemShelfCard ? GetShelfSlotWidth(inst) : (isSkillShelfCard ? 2 : 0);
                            if (isItemShelfCard && usedWidth + slotWidth > MaxShelfSlotWidth)
                                return false;

                            var entry = CreateEntryFromCoreInstance(
                                inst,
                                _run.SelectionRules.SelectionIsFree,
                                deferLocalAuraSync: deferItemLocalAuraSync && isItemShelfCard && string.IsNullOrEmpty(inst.Enchantment),
                                reusablePreview: deferItemLocalAuraSync && isItemShelfCard ? null : (inst.ActiveAuras.Count > 0 ? GetOrCreateSharedShelfPreview() : null));
                            if (isPaidContext && entry.Type is ECardType.Item or ECardType.Skill &&
                                entry.Attributes.GetValueOrDefault(ECardAttributeType.BuyPrice, 0) <= 0)
                            {
                                return false;
                            }
                            if (!allowDuplicates)
                                usedTemplateIds.Add(inst.Template.Id);
                            dealtList.Add(entry);
                            if (slotWidth > 0)
                                usedWidth += slotWidth;
                            return true;
                        },
                        excludedTemplateIds: excludedIds);
                }

                RunSpawnQueryPass(useVisitRerollDedup ? _run.CurrentEncounterSeenTemplateIds : null, spawnCountOverride);
                if (useVisitRerollDedup)
                {
                    bool hasOlderRounds = previousShelfTemplateIds != null
                        && _run.CurrentEncounterSeenTemplateIds.Count > previousShelfTemplateIds.Count;
                    if (isMultiRerollShop)
                    {
                        if ((dealtList.Count == 0 || (dealtList.Count < targetSpawnCount && usedWidth < MaxShelfSlotWidth)) && hasOlderRounds)
                        {
                            didCycleReset = true;
                            int remaining = Math.Max(1, targetSpawnCount - dealtList.Count);
                            RunSpawnQueryPass(previousShelfTemplateIds, remaining);
                        }
                        if (dealtList.Count == 0)
                        {
                            didCycleReset = true;
                            RunSpawnQueryPass(null, spawnCountOverride);
                        }
                    }
                    else if (dealtList.Count == 0)
                    {
                        // 常规 1 次重掷商店仅在 0 件全空时兜底回退（小池 1~2 件不补旧货，严格对齐官方）
                        if (hasOlderRounds)
                            RunSpawnQueryPass(previousShelfTemplateIds, spawnCountOverride);
                        if (dealtList.Count == 0)
                            RunSpawnQueryPass(null, spawnCountOverride);
                    }
                }
            }
        }

        // 2. 仅当确为对应类型商店且池空时按商品类型回退（物品商回退物品池、技能商回退技能池，绝不向技能商或事件遭遇塞入物品！）
        //    B024 根治：当 Mittel / Ande / Pol / Barkun / Quixel / Midsworth 或标签专卖商触发兜底时，
        //    必须先严格保留原商人的 ConstraintSize 与标签约束（本英雄 -> 跨职业同尺寸），严禁中型商店兜底直接乱发小型物品；
        //    仅当所有保留约束层级均为空时才逐级放宽并输出明确告警日志。
        if (dealtList.Count == 0 && isMerchant && goodsKind is MerchantGoodsKind.Item or MerchantGoodsKind.None)
        {
            var fallbackConstraints = ExtractMerchantFallbackConstraints(spawnContext, ctx, _run.MetadataOverrides);
            Console.WriteLine(
                $"[ShopEngine][WARN] 商人主查询返回 0 件商品，进入约束保留兜底：encounter={encounterTemplateId} ({poolTpl?.InternalName ?? coreTpl?.InternalName ?? "?"}), " +
                $"hero={hero}, day={day}, isReroll={isReroll}, sizes=[{(fallbackConstraints.AllowedSizes != null ? string.Join(",", fallbackConstraints.AllowedSizes) : "any")}], " +
                $"tags=[{(fallbackConstraints.AllowedTags != null ? string.Join(",", fallbackConstraints.AllowedTags) : "")}{(fallbackConstraints.AllowedHiddenTags != null ? (fallbackConstraints.AllowedTags != null ? "|" : "") + string.Join(",", fallbackConstraints.AllowedHiddenTags) : "")}], " +
                $"zhFilter={_pool.ZhTranslationLoaded}, whitelist={_pool.WhitelistEnabled}");

            void RunHeroShopFallbackPass(
                IReadOnlySet<string>? excludedIds,
                int countToRoll,
                IReadOnlyDictionary<string, CardTier>? ownedMaxTiersOverride,
                Func<CardPool.CardTemplate, bool>? constraintFilter = null)
            {
                var fallback = _pool.RollShopItems(hero, day, countToRoll, _chances, ownedMaxTiersOverride, archetypeResolver, rulesForSpawn, shelfRng, excludedIds, constraintFilter);
                foreach (var (tpl, tierStr) in fallback)
                {
                    if (isPaidContext && IsZeroBuyPriceOrFreePackage(tpl, _repo.GetCard(tpl.Id), tierStr))
                        continue;
                    if (excludedIds != null && excludedIds.Contains(tpl.Id)) continue;
                    if (!usedTemplateIds.Add(tpl.Id)) continue;
                    int slotWidth = GetEffectiveTemplateSlotWidth(tpl);
                    if (usedWidth + slotWidth > MaxShelfSlotWidth) continue;
                    var entry = CreateItemCandidate(tpl, ParseTier(tierStr), isFree: _run.SelectionRules.SelectionIsFree);
                    if (isPaidContext && entry.Attributes.GetValueOrDefault(ECardAttributeType.BuyPrice, 0) <= 0)
                        continue;
                    dealtList.Add(entry);
                    usedWidth += slotWidth;
                }
            }

            void RunCrossHeroItemFallbackPass(Func<CardPool.CardTemplate, bool>? constraintFilter)
            {
                var crossItems = _pool.OfType("Item")
                    .Where(t => _pool.IsPlayerSpawnable(t, allowGuidOnly: false)
                             && !usedTemplateIds.Contains(t.Id)
                             && (constraintFilter == null || constraintFilter(t))
                             && t.Heroes.Any(h => HeroNames.PlayableHeroes.Contains(h, StringComparer.OrdinalIgnoreCase)))
                    .ToList();
                int attempts = 0;
                int maxAttempts = Math.Max(12, crossItems.Count * 2);
                while (dealtList.Count < 3 && crossItems.Count > 0 && usedWidth < MaxShelfSlotWidth && attempts++ < maxAttempts)
                {
                    var cand = crossItems[shelfRng.Next(crossItems.Count)];
                    crossItems.Remove(cand);
                    string tierStr = _chances.Roll(shelfRng, effectiveHighTierBonusPct);
                    var rolledTier = ClampTierForTemplate(cand, _repo.GetCard(cand.Id), ParseTier(tierStr));
                    if (isPaidContext && IsZeroBuyPriceOrFreePackage(cand, _repo.GetCard(cand.Id), rolledTier.ToString()))
                        continue;
                    int slotWidth = GetEffectiveTemplateSlotWidth(cand);
                    if (usedWidth + slotWidth > MaxShelfSlotWidth) continue;
                    var entry = CreateItemCandidate(cand, rolledTier, isFree: _run.SelectionRules.SelectionIsFree);
                    if (isPaidContext && entry.Attributes.GetValueOrDefault(ECardAttributeType.BuyPrice, 0) <= 0)
                        continue;
                    if (!usedTemplateIds.Add(cand.Id)) continue;
                    dealtList.Add(entry);
                    usedWidth += slotWidth;
                }
            }

            void RunTieredHeroFallbackWithDedup(Func<CardPool.CardTemplate, bool>? constraintFilter)
            {
                RunHeroShopFallbackPass(useVisitRerollDedup ? _run.CurrentEncounterSeenTemplateIds : null, 3, effectiveOwnedMaxTiers, constraintFilter);
                if (useVisitRerollDedup)
                {
                    bool hasOlderRounds = previousShelfTemplateIds != null
                        && _run.CurrentEncounterSeenTemplateIds.Count > previousShelfTemplateIds.Count;
                    if (isMultiRerollShop)
                    {
                        if ((dealtList.Count == 0 || (dealtList.Count < 3 && usedWidth < MaxShelfSlotWidth)) && hasOlderRounds)
                        {
                            didCycleReset = true;
                            RunHeroShopFallbackPass(previousShelfTemplateIds, Math.Max(1, 3 - dealtList.Count), effectiveOwnedMaxTiers, constraintFilter);
                        }
                        if (dealtList.Count == 0)
                        {
                            didCycleReset = true;
                            RunHeroShopFallbackPass(null, 3, effectiveOwnedMaxTiers, constraintFilter);
                        }
                    }
                    else if (dealtList.Count == 0)
                    {
                        if (hasOlderRounds)
                            RunHeroShopFallbackPass(previousShelfTemplateIds, 3, effectiveOwnedMaxTiers, constraintFilter);
                        if (dealtList.Count == 0)
                            RunHeroShopFallbackPass(null, 3, effectiveOwnedMaxTiers, constraintFilter);
                    }
                }
                if (dealtList.Count == 0 && effectiveOwnedMaxTiers != null)
                {
                    didCycleReset = true;
                    RunHeroShopFallbackPass(null, 3, ownedMaxTiersOverride: null, constraintFilter);
                }
            }

            // 第 1 级：完整保留原商人的尺寸 + 标签约束（本英雄 -> 跨职业同约束）
            if (fallbackConstraints.HasAnyConstraint)
            {
                RunTieredHeroFallbackWithDedup(fallbackConstraints.MatchesAll);
                if (dealtList.Count == 0)
                {
                    didCycleReset = true;
                    RunCrossHeroItemFallbackPass(fallbackConstraints.MatchesAll);
                }
            }

            // 第 2 级：若同时带尺寸与标签约束仍为空，优先保留尺寸约束（绝不让 Mittel/Pol/Ande 等尺寸商人优先破尺寸）
            if (dealtList.Count == 0 && fallbackConstraints.HasSizeConstraint && fallbackConstraints.HasTagConstraint)
            {
                Console.WriteLine(
                    $"[ShopEngine][WARN] 商人尺寸+标签联合兜底为空，放宽标签并继续严守尺寸约束：encounter={encounterTemplateId}, sizes=[{string.Join(",", fallbackConstraints.AllowedSizes!)}]");
                RunTieredHeroFallbackWithDedup(fallbackConstraints.MatchesSize);
                if (dealtList.Count == 0)
                {
                    didCycleReset = true;
                    RunCrossHeroItemFallbackPass(fallbackConstraints.MatchesSize);
                }
            }

            // 第 3 级：终极防空兜底（常规无约束商人直接走此层；带约束商人仅在全英雄池均无合法尺寸/标签商品时才放宽并告警）
            if (dealtList.Count == 0)
            {
                if (fallbackConstraints.HasAnyConstraint)
                {
                    Console.WriteLine(
                        $"[ShopEngine][WARN] 商人保留约束兜底后货架仍为空，降级放宽全部尺寸/标签约束以防空商店：encounter={encounterTemplateId} ({poolTpl?.InternalName ?? coreTpl?.InternalName ?? "?"}), hero={hero}, day={day}");
                }
                RunTieredHeroFallbackWithDedup(constraintFilter: null);
            }
            if (dealtList.Count == 0)
            {
                didCycleReset = true;
                RunCrossHeroItemFallbackPass(constraintFilter: null);
            }
        }
        else if (dealtList.Count == 0 && goodsKind == MerchantGoodsKind.Skill && (isMerchant || _run.SelectionRules.SelectionIsFree))
        {
            void RunHeroSkillFallbackPass(
                IReadOnlySet<string>? excludedIds,
                int countToRoll,
                bool ignoreOwnedMaxTiers = false)
            {
                void FillFromPool(List<CardPool.CardTemplate> pool)
                {
                    int attempts = 0;
                    int maxAttempts = Math.Max(12, pool.Count * 2);
                    while (dealtList.Count < countToRoll && pool.Count > 0 && usedWidth + 2 <= MaxShelfSlotWidth && attempts++ < maxAttempts)
                    {
                        var cand = pool[shelfRng.Next(pool.Count)];
                        pool.Remove(cand);
                        var candCore = _repo.GetCard(cand.Id);
                        string tierStr = _chances.Roll(shelfRng, effectiveHighTierBonusPct);
                        var rolledTier = ClampTierForTemplate(cand, candCore, ParseTier(tierStr));
                        if (!ignoreOwnedMaxTiers && !allowPlayerDuplicates && effectiveOwnedMaxTiers != null &&
                            effectiveOwnedMaxTiers.TryGetValue(cand.Id, out var ownedTier))
                        {
                            if (ownedTier >= CardTier.Diamond)
                                continue;
                            // 若玩家已有非满阶同名技能，对齐至可融合的同品阶而非直接丢弃
                            rolledTier = ClampTierForTemplate(cand, candCore, ParseTier(ownedTier.ToString()));
                        }
                        if (!ignoreOwnedMaxTiers && !allowPlayerDuplicates &&
                            IsBlockedByOwnedMaxTiers(cand.Id, ToCoreTier(rolledTier), effectiveOwnedMaxTiers))
                            continue;
                        if (isPaidContext && IsZeroBuyPriceOrFreePackage(cand, candCore, rolledTier.ToString()))
                            continue;
                        var entry = CreateSkillCandidate(cand, rolledTier, isFree: _run.SelectionRules.SelectionIsFree);
                        if (isPaidContext && entry.Attributes.GetValueOrDefault(ECardAttributeType.BuyPrice, 0) <= 0)
                            continue;
                        if (!usedTemplateIds.Add(cand.Id)) continue;
                        dealtList.Add(entry);
                        usedWidth += 2;
                    }
                }

                // #238 修复：先尝试本英雄技能池；若在无尽后期因已拥有大量满阶技能导致本英雄未凑满货架，
                // 必须自动继续向跨职业可玩技能池补位（此前因未先过滤已满阶技能导致 skillPool.Count > 0 永远不走跨职业回退，直接刷出空技能商！）
                var heroSkillPool = _pool.Skills(hero)
                    .Where(t => _pool.IsPlayerSpawnable(t, allowGuidOnly: false)
                             && !usedTemplateIds.Contains(t.Id)
                             && (excludedIds == null || !excludedIds.Contains(t.Id)))
                    .ToList();
                FillFromPool(heroSkillPool);

                if (dealtList.Count < countToRoll && usedWidth + 2 <= MaxShelfSlotWidth)
                {
                    var crossSkillPool = _pool.OfType("Skill")
                        .Where(t => _pool.IsPlayerSpawnable(t, allowGuidOnly: false)
                                 && !usedTemplateIds.Contains(t.Id)
                                 && (excludedIds == null || !excludedIds.Contains(t.Id))
                                 && t.Heroes.Any(h => HeroNames.PlayableHeroes.Contains(h, StringComparer.OrdinalIgnoreCase)))
                        .ToList();
                    FillFromPool(crossSkillPool);
                }

                if (dealtList.Count < countToRoll && usedWidth + 2 <= MaxShelfSlotWidth)
                {
                    var commonSkillPool = _pool.OfType("Skill")
                        .Where(t => _pool.IsPlayerSpawnable(t, allowGuidOnly: false)
                                 && !usedTemplateIds.Contains(t.Id)
                                 && (excludedIds == null || !excludedIds.Contains(t.Id)))
                        .ToList();
                    FillFromPool(commonSkillPool);
                }
            }

            int fallbackSkillTarget = spawnCountOverride is > 0 ? spawnCountOverride.Value : 3;
            RunHeroSkillFallbackPass(useVisitRerollDedup ? _run.CurrentEncounterSeenTemplateIds : null, fallbackSkillTarget);
            if (useVisitRerollDedup)
            {
                bool hasOlderRounds = previousShelfTemplateIds != null
                    && _run.CurrentEncounterSeenTemplateIds.Count > previousShelfTemplateIds.Count;
                if (isMultiRerollShop)
                {
                    if ((dealtList.Count == 0 || (dealtList.Count < fallbackSkillTarget && usedWidth + 2 <= MaxShelfSlotWidth)) && hasOlderRounds)
                    {
                        didCycleReset = true;
                        RunHeroSkillFallbackPass(previousShelfTemplateIds, fallbackSkillTarget);
                    }
                    if (dealtList.Count == 0)
                    {
                        didCycleReset = true;
                        RunHeroSkillFallbackPass(null, fallbackSkillTarget);
                    }
                }
                else if (dealtList.Count == 0)
                {
                    if (hasOlderRounds)
                        RunHeroSkillFallbackPass(previousShelfTemplateIds, fallbackSkillTarget);
                    if (dealtList.Count == 0)
                        RunHeroSkillFallbackPass(null, fallbackSkillTarget);
                }
            }

            // 终极防空：即使全职业技能均已满阶，也放宽 ownedMaxTiers 保底发牌，严禁技能商出现 0 张技能卡
            if (dealtList.Count == 0)
            {
                didCycleReset = true;
                RunHeroSkillFallbackPass(null, fallbackSkillTarget, ignoreOwnedMaxTiers: true);
            }
        }

        IReadOnlySet<string>? extraSlotExcludedIds = useVisitRerollDedup
            ? (didCycleReset ? previousShelfTemplateIds : _run.CurrentEncounterSeenTemplateIds)
            : null;

        // 2b. Bug 7 修复：肉鸽词条 cross_hero_chaos 与海克斯「跨界掮客」仅作用于物品商店（goodsKind == Item），
        // 严禁向技能商人（Nufu / Statia / Zurphin's Safari / 升级技能商）或事件步骤商店（Advanced Training / Aerodrome / Financial District）混入物品，
        // 同时排除已归属本英雄的多英雄物品并按剩余货架宽度精确筛选候选，杜绝跨类污染与宽度溢出。
        int totalExtraCrossHero = 0;
        if (isMerchant && goodsKind == MerchantGoodsKind.Item && effectiveCustomRules?.HasMutator(MutatorCatalog.CrossHeroChaos) == true)
            totalExtraCrossHero += shelfRng.Next(1, 3);
        if (isMerchant && goodsKind == MerchantGoodsKind.Item && hexSummary.ExtraCrossHeroShopItems > 0)
            totalExtraCrossHero += hexSummary.ExtraCrossHeroShopItems;
        if (totalExtraCrossHero > 0 && usedWidth < MaxShelfSlotWidth)
        {
            var crossPool = _pool.OfType("Item")
                .Where(t => _pool.IsPlayerSpawnable(t, allowGuidOnly: false)
                         && !usedTemplateIds.Contains(t.Id)
                         && (extraSlotExcludedIds == null || !extraSlotExcludedIds.Contains(t.Id))
                         && !t.Heroes.Contains(hero, StringComparer.OrdinalIgnoreCase)
                         && t.Heroes.Any(h => HeroNames.PlayableHeroes.Contains(h, StringComparer.OrdinalIgnoreCase)))
                .ToList();
            int addedCrossHero = 0;
            int crossAttempts = 0;
            int maxCrossAttempts = Math.Max(16, totalExtraCrossHero * 8);
            while (addedCrossHero < totalExtraCrossHero && crossPool.Count > 0 && usedWidth < MaxShelfSlotWidth && crossAttempts++ < maxCrossAttempts)
            {
                int remainingWidth = MaxShelfSlotWidth - usedWidth;
                var fittingIndices = new List<int>(crossPool.Count);
                for (int ci = 0; ci < crossPool.Count; ci++)
                {
                    if (Math.Clamp((int)ParseSize(crossPool[ci].Size), 1, 3) <= remainingWidth)
                        fittingIndices.Add(ci);
                }
                if (fittingIndices.Count == 0) break;

                int pickIdx = fittingIndices[shelfRng.Next(fittingIndices.Count)];
                var cand = crossPool[pickIdx];
                crossPool.RemoveAt(pickIdx);
                string tierStr = _chances.Roll(shelfRng, Math.Max(20.0, effectiveHighTierBonusPct));
                var rolledTier = ClampTierForTemplate(cand, _repo.GetCard(cand.Id), ParseTier(tierStr));
                if (IsBlockedByOwnedMaxTiers(cand.Id, ToCoreTier(rolledTier), effectiveOwnedMaxTiers))
                    continue;
                if (isPaidContext && IsZeroBuyPriceOrFreePackage(cand, _repo.GetCard(cand.Id), rolledTier.ToString()))
                    continue;
                int slotWidth = GetEffectiveTemplateSlotWidth(cand);
                if (usedWidth + slotWidth > MaxShelfSlotWidth) continue;
                var entry = CreateItemCandidate(cand, rolledTier, isFree: _run.SelectionRules.SelectionIsFree);
                if (isPaidContext && entry.Attributes.GetValueOrDefault(ECardAttributeType.BuyPrice, 0) <= 0)
                    continue;
                usedTemplateIds.Add(cand.Id);
                dealtList.Add(entry);
                usedWidth += slotWidth;
                addedCrossHero++;
            }
        }

        // 2b-mod. P0-22（合流胶水 #4）& Bug 7：自定义突变词条 ExtraShopSlots 与 BoostModCardWeight 严格按商店商品类型分流
        // （物品商追加合法物品、技能商追加合法技能、事件步骤商不注入），严守 10 格货架上限
        if (isMerchant && goodsKind == MerchantGoodsKind.Item && spawnCountOverride == null && customMutSummary.ExtraShopSlots > 0 && usedWidth < MaxShelfSlotWidth)
        {
            var extraPool = _pool.ShopItems(hero)
                .Where(t => _pool.IsPlayerSpawnable(t, allowGuidOnly: false)
                         && !usedTemplateIds.Contains(t.Id)
                         && (extraSlotExcludedIds == null || !extraSlotExcludedIds.Contains(t.Id)))
                .ToList();
            double modWeightBoost = Math.Clamp(customMutSummary.BoostModCardWeight, 0.1, 10.0);
            for (int ex = 0; ex < customMutSummary.ExtraShopSlots && extraPool.Count > 0 && usedWidth < MaxShelfSlotWidth; ex++)
            {
                double totalW = 0.0;
                for (int idx = 0; idx < extraPool.Count; idx++)
                    totalW += extraPool[idx].IsCustomModCard ? modWeightBoost : 1.0;
                double pickRoll = shelfRng.NextDouble() * Math.Max(1e-6, totalW);
                double accW = 0.0;
                var cand = extraPool[0];
                for (int idx = 0; idx < extraPool.Count; idx++)
                {
                    accW += extraPool[idx].IsCustomModCard ? modWeightBoost : 1.0;
                    if (pickRoll <= accW)
                    {
                        cand = extraPool[idx];
                        break;
                    }
                }
                extraPool.Remove(cand);
                string tierStr = _chances.Roll(shelfRng, effectiveHighTierBonusPct);
                var rolledTier = ClampTierForTemplate(cand, _repo.GetCard(cand.Id), ParseTier(tierStr));
                if (IsBlockedByOwnedMaxTiers(cand.Id, ToCoreTier(rolledTier), effectiveOwnedMaxTiers))
                    continue;
                if (isPaidContext && IsZeroBuyPriceOrFreePackage(cand, _repo.GetCard(cand.Id), rolledTier.ToString()))
                    continue;
                int slotWidth = GetEffectiveTemplateSlotWidth(cand);
                if (usedWidth + slotWidth > MaxShelfSlotWidth) continue;
                var entry = CreateItemCandidate(cand, rolledTier, isFree: _run.SelectionRules.SelectionIsFree);
                if (isPaidContext && entry.Attributes.GetValueOrDefault(ECardAttributeType.BuyPrice, 0) <= 0)
                    continue;
                usedTemplateIds.Add(cand.Id);
                dealtList.Add(entry);
                usedWidth += slotWidth;
            }
        }
        else if (isMerchant && goodsKind == MerchantGoodsKind.Skill && spawnCountOverride == null && customMutSummary.ExtraShopSlots > 0 && usedWidth + 2 <= MaxShelfSlotWidth)
        {
            var extraSkillPool = _pool.Skills(hero)
                .Where(t => _pool.IsPlayerSpawnable(t, allowGuidOnly: false)
                         && !usedTemplateIds.Contains(t.Id)
                         && (extraSlotExcludedIds == null || !extraSlotExcludedIds.Contains(t.Id)))
                .ToList();
            double modWeightBoost = Math.Clamp(customMutSummary.BoostModCardWeight, 0.1, 10.0);
            for (int ex = 0; ex < customMutSummary.ExtraShopSlots && extraSkillPool.Count > 0 && usedWidth + 2 <= MaxShelfSlotWidth; ex++)
            {
                double totalW = 0.0;
                for (int idx = 0; idx < extraSkillPool.Count; idx++)
                    totalW += extraSkillPool[idx].IsCustomModCard ? modWeightBoost : 1.0;
                double pickRoll = shelfRng.NextDouble() * Math.Max(1e-6, totalW);
                double accW = 0.0;
                var cand = extraSkillPool[0];
                for (int idx = 0; idx < extraSkillPool.Count; idx++)
                {
                    accW += extraSkillPool[idx].IsCustomModCard ? modWeightBoost : 1.0;
                    if (pickRoll <= accW)
                    {
                        cand = extraSkillPool[idx];
                        break;
                    }
                }
                extraSkillPool.Remove(cand);
                string tierStr = _chances.Roll(shelfRng, effectiveHighTierBonusPct);
                var rolledTier = ClampTierForTemplate(cand, _repo.GetCard(cand.Id), ParseTier(tierStr));
                if (!allowPlayerDuplicates && IsBlockedByOwnedMaxTiers(cand.Id, ToCoreTier(rolledTier), effectiveOwnedMaxTiers))
                    continue;
                if (isPaidContext && IsZeroBuyPriceOrFreePackage(cand, _repo.GetCard(cand.Id), rolledTier.ToString()))
                    continue;
                var entry = CreateSkillCandidate(cand, rolledTier, isFree: _run.SelectionRules.SelectionIsFree);
                if (isPaidContext && entry.Attributes.GetValueOrDefault(ECardAttributeType.BuyPrice, 0) <= 0)
                    continue;
                usedTemplateIds.Add(cand.Id);
                dealtList.Add(entry);
                usedWidth += 2;
            }
        }

        // G-09（M04A078B25DF2 + BUG-THK5）：小芽（Sprout）在 10 槽宽下若因 1 大件(3)+3 中件(6)=9 格卡死仅给出 4 件，
        // 优先补入同池 1 格小件凑齐 10 格 5 件，或将 1 件 3 格大件平滑替换为同池未重复 2 格中件并补齐第 5 件，严格守住总槽宽 <= 10 且 Group 1 上限 <= 2。
        if (string.Equals(encounterTemplateId, CardPool.SproutEncounterId, StringComparison.OrdinalIgnoreCase) &&
            spawnContext != null &&
            dealtList.Count > 0 &&
            dealtList.Count < 5)
        {
            EnsureSproutFiveItemsWithinShelfWidth(
                dealtList,
                usedTemplateIds,
                ref usedWidth,
                spawnContext,
                ctx,
                validAssetIds,
                deferItemLocalAuraSync,
                () => GetOrCreateSharedShelfPreview());
        }

        // 2c. 应用模式与词条修正（万物附魔 / 五折商店 / 预设物价倍率 / 沙盒 0 元商店 / 自定义词条物价倍率）
        double preResolvedMutShopMult = customMutSummary.ShopPriceMultiplier;
        foreach (var entry in dealtList)
        {
            bool needsDeferred = deferItemLocalAuraSync && entry.Type == ECardType.Item && !entry.Enchantment.HasValue;
            ApplyModeAndMutatorModifiersToEntryCore(
                entry,
                _run.SelectionRules.SelectionIsFree,
                isMerchant,
                shelfRng,
                preResolvedHexSummary: hexSummary,
                preResolvedMutatorShopMult: preResolvedMutShopMult,
                sharedPreview: (needsDeferred || entry.CoreCard?.ActiveAuras.Count > 0 || effectiveCustomRules?.HasMutator(MutatorCatalog.AllEnchanted) == true || hexSummary.ShopEnchantChance > 0.0)
                    ? GetOrCreateSharedShelfPreview()
                    : null,
                needsDeferredShelfSync: needsDeferred);
        }

        // 3. 非免费商人单品 25%-off 绿标折扣掷骰（奇境折扣商店按 shopRules.DiscountPct 统一折价并记录原价；Reroll 时随 ClearShelf 重新独立掷骰）
        if (isWonderlandShop && shopRules != null && shopRules.DiscountPct > 0 && !_run.SelectionRules.SelectionIsFree && dealtList.Count > 0)
        {
            ApplyUniformWonderlandShopDiscount(dealtList, shopRules.DiscountPct);
        }
        else if (applySyntheticDiscounts && isMerchant && !_run.SelectionRules.SelectionIsFree && dealtList.Count > 0
            && !(effectiveCustomRules?.IsSandboxRun == true && effectiveCustomRules.SandboxZeroShopPrice))
        {
            ApplyMerchantDiscounts(dealtList, shelfRng);
        }

        // 3b. P0-22（合流胶水 #4）：自定义模式 IGameModeHook.OnShopGenerated 回调（带异常隔离；允许观测或追加合法商店卡）
        if (isMerchant)
        {
            var modeHook = ResolveActiveGameModeHook(effectiveCustomRules);
            if (modeHook != null)
            {
                var offeredIds = dealtList.Select(RunState.ResolveCoreTemplateId).ToList();
                int originalCount = offeredIds.Count;
                try
                {
                    modeHook.OnShopGenerated(day, (int)_run.Hour, offeredIds);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[ShopEngine] IGameModeHook({modeHook.ModeId}).OnShopGenerated failed: {ex.Message}");
                }
                if (offeredIds.Count > originalCount && usedWidth < MaxShelfSlotWidth)
                {
                    for (int ai = originalCount; ai < offeredIds.Count && usedWidth < MaxShelfSlotWidth; ai++)
                    {
                        string addId = offeredIds[ai];
                        if (string.IsNullOrWhiteSpace(addId) || usedTemplateIds.Contains(addId)) continue;
                        var addTpl = _pool.GetIfAssetValid(addId);
                        if (addTpl == null || !_pool.IsPlayerSpawnable(addTpl, allowGuidOnly: false)) continue;

                        bool isItem = string.Equals(addTpl.Type, "Item", StringComparison.OrdinalIgnoreCase);
                        bool isSkill = string.Equals(addTpl.Type, "Skill", StringComparison.OrdinalIgnoreCase);
                        if (!isItem && !isSkill) continue;
                        // 仅禁止向事件/步骤遭遇（EventOrStep）注入商品卡；保留 IGameModeHook.OnShopGenerated 向商人货架注入合法物品或技能的 Mod SDK 契约
                        if (goodsKind == MerchantGoodsKind.EventOrStep) continue;

                        int slotWidth = isSkill ? 2 : GetEffectiveTemplateSlotWidth(addTpl);
                        if (usedWidth + slotWidth > MaxShelfSlotWidth) continue;

                        string addTier = _chances.Roll(shelfRng, effectiveCustomRules?.ShopHighTierBonusPct ?? 0.0);
                        ETier parsedAddTier = ParseTier(addTier);
                        if (!allowPlayerDuplicates &&
                            IsBlockedByOwnedMaxTiers(addTpl.Id, ToCoreTier(parsedAddTier), effectiveOwnedMaxTiers))
                        {
                            continue;
                        }
                        var addEntry = isSkill
                            ? CreateSkillCandidate(addTpl, parsedAddTier, isFree: _run.SelectionRules.SelectionIsFree)
                            : CreateItemCandidate(addTpl, parsedAddTier, isFree: _run.SelectionRules.SelectionIsFree);
                        ApplyModeAndMutatorModifiersToEntry(addEntry, _run.SelectionRules.SelectionIsFree, isMerchant: true, shelfRng);
                        usedTemplateIds.Add(addTpl.Id);
                        dealtList.Add(addEntry);
                        usedWidth += slotWidth;
                    }
                }
            }
        }

        // 4. 免费发牌奇遇若因池空未产出任何卡，给予安全金币补偿并确保 CanExit=true 防止软锁
        if (!isMerchant && dealtList.Count == 0 && spawnContext != null && _run.SelectionRules.SelectionIsFree)
        {
            _run.AddPlayerGold(EmptyFreeDealFallbackGold);
            if (!_run.SelectionRules.CanExit)
            {
                var unlockedRules = RunState.CloneRules(_run.SelectionRules);
                unlockedRules.CanExit = true;
                _run.SelectionRules = unlockedRules;
            }
        }
        else if (dealtList.Count == 0 && !_run.SelectionRules.CanExit)
        {
            var unlockedRules = RunState.CloneRules(_run.SelectionRules);
            unlockedRules.CanExit = true;
            _run.SelectionRules = unlockedRules;
        }

        if (didCycleReset)
            _run.CurrentEncounterSeenTemplateIds.Clear();

        foreach (var entry in dealtList)
        {
            _run.Cards[entry.InstanceId] = entry;
            _run.SelectionSet.Add(entry.InstanceId);
            string seenTplId = RunState.ResolveCoreTemplateId(entry);
            if (!string.IsNullOrWhiteSpace(seenTplId))
                _run.CurrentEncounterSeenTemplateIds.Add(seenTplId);
            events.Add(new GameSimEventCardDealt(entry.InstanceId, entry.TemplateId.ToString(), entry.Type));
        }

        // V4 盲盒商店登记盲盒货架实例 ID 与舞台特效；奇境动态步骤实时生成实例级中文预览覆写
        if (isWonderlandShop && shopRules?.BlindBoxCards == true && dealtList.Count > 0)
        {
            _run.BlindBoxInstanceIds.Clear();
            foreach (var entry in dealtList)
            {
                if (entry.Type == ECardType.Item)
                    _run.BlindBoxInstanceIds.Add(entry.InstanceId);
            }
            _run.AddStageEffect("BlindBoxCards");
            _run.VisualBindingsRevision++;
        }
        else if (!isWonderlandShop && dealtList.Count > 0)
        {
            PrepareDynamicWonderlandStepPreviews(coreTpl, dealtList, shelfRng);
        }

        // #5 & #18：免费多选遭遇未显式声明 MaxSelections 时，按本次实际发出的卡牌数量锁定上限，避免拿 1 件就关或拿满未自动结束
        if (!isMerchant &&
            _run.SelectionRules.CanSelectMultiple &&
            _run.SelectionRules.SelectionIsFree &&
            CurrentMaxSelections == null &&
            dealtList.Count > 0)
        {
            CurrentMaxSelections = dealtList.Count;
        }

        if (!isReroll)
        {
            events.Add(new GameSimEventStateTransitioned(ERunState.Encounter, encounterTemplateId));
            // BUG-YEWW + G-11b（WIRE_W3_REROLL_EVENT_FILL）：
            // 1) 首次进入具备有效刷新能力的商店/遭遇时主动下发 GameSimEventRunRerollCostChanged；
            // 2) 同态 Encounter -> Encounter 从“有刷新能力”切入“无刷新能力”时同样主动下发归零通知，
            //    彻底消灭 WireProtocolReconciler W3 同态补发告警。
            bool hasActiveWireReroll = _run.HasActiveWireRerollCapability();
            bool exhaustedSameState = !hasActiveWireReroll
                && prevWireReroll.RerollCost.HasValue
                && prevStateForWireReroll == ERunState.Encounter;
            if (hasActiveWireReroll || exhaustedSameState)
            {
                events.Add(new GameSimEventRunRerollCostChanged(_run.RerollCost));
            }
        }
        return events;
    }

    private void EnsureSproutFiveItemsWithinShelfWidth(
        List<RunState.CardEntry> dealtList,
        HashSet<string> usedTemplateIds,
        ref int usedWidth,
        RuleNode spawnContext,
        RuleExecutionContext ctx,
        IReadOnlySet<string>? validAssetIds,
        bool deferLocalAuraSync,
        Func<PlayerState> previewProvider)
    {
        if (spawnContext.Groups is not { Count: >= 1 } groups)
            return;

        // 提取各组显式 IdList（Group 0 主池 + Group 1 限额池，如 Limit=2）
        var groupInfos = new List<(HashSet<string> Ids, int? Limit)>();
        foreach (var grp in groups)
        {
            var idSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (grp.Filters != null)
            {
                foreach (var f in grp.Filters)
                {
                    if (string.Equals(f.Type, "TSpawnFilterIdList", StringComparison.OrdinalIgnoreCase) && f.Ids != null)
                    {
                        foreach (string id in f.Ids)
                            if (!string.IsNullOrWhiteSpace(id)) idSet.Add(id);
                    }
                }
            }
            if (idSet.Count == 0) continue;
            int? gLim = grp.Limit != null
                ? Math.Max(1, (int)Math.Round(ValueAndConditionEvaluator.EvaluateValue(grp.Limit, ctx, 1)))
                : null;
            groupInfos.Add((idSet, gLim));
        }
        if (groupInfos.Count == 0) return;

        int CountUsedInGroup(int groupIdx)
        {
            var ids = groupInfos[groupIdx].Ids;
            int count = 0;
            foreach (var e in dealtList)
                if (ids.Contains(RunState.ResolveCoreTemplateId(e))) count++;
            return count;
        }

        CardInstance? TryInstantiateSproutCandidate(int maxAllowedWidth, int? preferredGroupIdx = null)
        {
            var order = new List<int>();
            if (preferredGroupIdx.HasValue && preferredGroupIdx.Value >= 0 && preferredGroupIdx.Value < groupInfos.Count)
                order.Add(preferredGroupIdx.Value);
            for (int gi = 0; gi < groupInfos.Count; gi++)
                if (!order.Contains(gi)) order.Add(gi);

            foreach (int gi in order)
            {
                var (ids, gLim) = groupInfos[gi];
                if (gLim.HasValue && CountUsedInGroup(gi) >= gLim.Value)
                    continue;

                var pool = new List<BazaarCore.Models.CardTemplate>();
                foreach (string id in ids)
                {
                    if (usedTemplateIds.Contains(id)) continue;
                    if (validAssetIds != null && !validAssetIds.Contains(id)) continue;
                    var tpl = _repo.GetCard(id);
                    if (tpl == null || !string.Equals(tpl.Type, "Item", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!_pool.IsPlayerSpawnableId(id, allowGuidOnly: true)) continue;
                    int w = GetEffectiveTemplateSlotWidth(_pool.Get(id), tpl);
                    if (w <= maxAllowedWidth)
                        pool.Add(tpl);
                }
                if (pool.Count == 0) continue;
                var pickedTpl = pool[ctx.Rng.Next(pool.Count)];
                string rolledTierStr = _chances.Roll(ctx.Rng, 0.0);
                var tier = SpawnQueryEngine.ClampToSupportedTier(pickedTpl, ToCoreTier(ParseTier(rolledTierStr)));
                var sproutCard = new CardInstance(pickedTpl, tier);
                PlayerLayerModifierBridge.SetAttachedStandardPrices(sproutCard, _repo.GameMode.StandardPrices);
                return sproutCard;
            }
            return null;
        }

        int GetEffectiveTemplateSlotWidth(CardPool.CardTemplate? pTpl, BazaarCore.Models.CardTemplate cTpl)
            => ParseSize(cTpl.Size) switch { ECardSize.Small => 1, ECardSize.Large => 3, _ => 2 };

        // 1) 若剩余槽宽已能放下合法小件/中件，直接补齐至 5 件
        int safety = 0;
        while (dealtList.Count < 5 && usedWidth < MaxShelfSlotWidth && safety++ < 8)
        {
            int rem = MaxShelfSlotWidth - usedWidth;
            var cand = TryInstantiateSproutCandidate(rem);
            if (cand == null) break;
            int w = GetShelfSlotWidth(cand);
            var entry = CreateEntryFromCoreInstance(
                cand,
                _run.SelectionRules.SelectionIsFree,
                deferLocalAuraSync: deferLocalAuraSync && string.IsNullOrEmpty(cand.Enchantment),
                reusablePreview: deferLocalAuraSync ? null : (cand.ActiveAuras.Count > 0 ? previewProvider() : null));
            usedTemplateIds.Add(cand.Template.Id);
            dealtList.Add(entry);
            usedWidth += w;
        }

        // 2) 若仍不足 5 件且因 3 格大件占据导致剩 1 格卡死（如 M+M+L+M=9），将 1 件 3 格大件平滑换为同池 2 格中件后再补第 5 件（总宽恰好 10）
        while (dealtList.Count < 5 && safety++ < 16)
        {
            int largeIdx = dealtList.FindIndex(e => GetShelfSlotWidth(e) >= 3);
            if (largeIdx < 0) break;

            var oldLarge = dealtList[largeIdx];
            string oldTplId = RunState.ResolveCoreTemplateId(oldLarge);
            int oldWidth = GetShelfSlotWidth(oldLarge);
            int oldGroupIdx = groupInfos.FindIndex(g => g.Ids.Contains(oldTplId));

            // 临时移除大件后，先找 1 件 2 格中件替代，再尝试补 1 件 2 格（或更小）物品
            dealtList.RemoveAt(largeIdx);
            usedWidth -= oldWidth;
            usedTemplateIds.Remove(oldTplId);

            var replacement = TryInstantiateSproutCandidate(2, oldGroupIdx >= 0 ? oldGroupIdx : null);
            if (replacement == null)
            {
                // 无法替换则原样恢复，绝不丢卡
                dealtList.Insert(largeIdx, oldLarge);
                usedWidth += oldWidth;
                usedTemplateIds.Add(oldTplId);
                break;
            }

            var repEntry = CreateEntryFromCoreInstance(
                replacement,
                _run.SelectionRules.SelectionIsFree,
                deferLocalAuraSync: deferLocalAuraSync && string.IsNullOrEmpty(replacement.Enchantment),
                reusablePreview: deferLocalAuraSync ? null : (replacement.ActiveAuras.Count > 0 ? previewProvider() : null));
            dealtList.Insert(largeIdx, repEntry);
            usedWidth += GetShelfSlotWidth(replacement);
            usedTemplateIds.Add(replacement.Template.Id);

            int remAfterSwap = MaxShelfSlotWidth - usedWidth;
            if (remAfterSwap >= 1)
            {
                var fifth = TryInstantiateSproutCandidate(remAfterSwap);
                if (fifth != null)
                {
                    var fifthEntry = CreateEntryFromCoreInstance(
                        fifth,
                        _run.SelectionRules.SelectionIsFree,
                        deferLocalAuraSync: deferLocalAuraSync && string.IsNullOrEmpty(fifth.Enchantment),
                        reusablePreview: deferLocalAuraSync ? null : (fifth.ActiveAuras.Count > 0 ? previewProvider() : null));
                    dealtList.Add(fifthEntry);
                    usedWidth += GetShelfSlotWidth(fifth);
                    usedTemplateIds.Add(fifth.Template.Id);
                }
            }
        }
    }

    /// <summary>从 RunState 与可选 PlayerState 汇总玩家当前已持有物品与技能的最高品质（供商店过滤低阶与满阶重复卡使用）。</summary>
    public static Dictionary<string, CardTier> BuildOwnedMaxTiers(RunState run, PlayerState? playerState = null)
    {
        var map = new Dictionary<string, CardTier>(StringComparer.OrdinalIgnoreCase);

        void Record(string? templateId, CardTier tier)
        {
            if (string.IsNullOrWhiteSpace(templateId)) return;
            if (!map.TryGetValue(templateId, out var existing) || tier > existing)
                map[templateId] = tier;
        }

        foreach (var entry in run.Cards.Values)
        {
            if (entry.Owner != ECombatantId.Player || entry.Type is not (ECardType.Item or ECardType.Skill)) continue;
            if (entry.CoreCard is { IsDestroyed: true }) continue;
            Record(RunState.ResolveCoreTemplateId(entry), ToCoreTier(entry.Tier));
        }

        if (playerState != null)
        {
            foreach (var c in playerState.EnumerateAllOwnedCards())
            {
                if (c.IsDestroyed || c.Template.Type is not ("Item" or "Skill")) continue;
                Record(c.Template.Id, c.Tier);
            }
        }

        return map;
    }

    internal void ClearShelfDiscount(string instanceId)
    {
        if (!string.IsNullOrEmpty(instanceId))
        {
            _activeShelfDiscounts.Remove(instanceId);
            _run.ActiveShelfDiscounts.Remove(instanceId);
            _run.ActiveShelfOriginalPrices.Remove(instanceId);
        }
    }

    internal void RegisterExternalShelfDiscount(RunState.CardEntry entry, int originalBuyPrice, int discountedBuyPrice)
    {
        if (entry.Type != ECardType.Item || originalBuyPrice <= 0 || discountedBuyPrice <= 0 || discountedBuyPrice >= originalBuyPrice)
            return;

        int discountPct = Math.Clamp((int)Math.Round((1.0 - (double)discountedBuyPrice / originalBuyPrice) * 100.0), 1, 99);
        double mult = Math.Clamp((double)discountedBuyPrice / originalBuyPrice, 0.01, 1.0);
        _activeShelfDiscounts[entry.InstanceId] = new MerchantDiscountInfo(
            entry.InstanceId,
            entry.TemplateId.ToString(),
            originalBuyPrice,
            discountedBuyPrice,
            discountPct,
            mult);
        _run.ActiveShelfDiscounts[entry.InstanceId] = discountedBuyPrice;
        _run.ActiveShelfOriginalPrices[entry.InstanceId] = originalBuyPrice;
    }

    internal Dictionary<string, ETier> BuildOwnedSkillMaxTiers(PlayerState? playerState = null)
    {
        var map = new Dictionary<string, ETier>(StringComparer.OrdinalIgnoreCase);

        void Record(string? templateId, ETier tier)
        {
            if (string.IsNullOrWhiteSpace(templateId)) return;
            if (!map.TryGetValue(templateId, out var existing) || tier > existing)
                map[templateId] = tier;
        }

        foreach (var entry in _run.Cards.Values)
        {
            if (entry.Owner != ECombatantId.Player || entry.Type != ECardType.Skill) continue;
            if (entry.CoreCard is { IsDestroyed: true }) continue;
            Record(RunState.ResolveCoreTemplateId(entry), entry.Tier);
        }

        if (playerState != null)
        {
            foreach (var c in playerState.Skills)
            {
                if (c.IsDestroyed) continue;
                Record(c.Template.Id, ParseTier(c.Tier.ToString()));
            }
        }

        return map;
    }

    internal static bool CanOfferOwnedSkill(string templateId, ETier offeredTier, IReadOnlyDictionary<string, ETier>? ownedSkills)
    {
        if (ownedSkills == null || !ownedSkills.TryGetValue(templateId, out var ownedTier))
            return true;
        if (ownedTier >= ETier.Diamond)
            return false;
        return offeredTier >= ownedTier;
    }

    /// <summary>
    /// 判断候选物品/技能是否应被商店已有品阶约束过滤：
    ///   · 玩家已持有满阶（Diamond/Legendary）→ 禁止重复刷出；
    ///   · 玩家已持有未满阶（Bronze/Silver/Gold）→ 仅允许生成与已有品阶严格相同的同级卡（绝不允许普通商店越级刷出更高阶或低阶同名卡；仅四叶草等发牌后触发器可将货架同级卡合法升阶）。
    /// </summary>
    public static bool IsBlockedByOwnedMaxTiers(
        string? templateId,
        CardTier candidateTier,
        IReadOnlyDictionary<string, CardTier>? ownedMaxTiers)
    {
        if (ownedMaxTiers == null || string.IsNullOrWhiteSpace(templateId)) return false;
        if (!ownedMaxTiers.TryGetValue(templateId, out var ownedTier)) return false;
        if (ownedTier >= CardTier.Diamond) return true;
        return candidateTier != ownedTier;
    }

    /// <summary>计算单件商品享受 25%-off 折扣后的购买价格（B046：采用常规四舍五入 AwayFromZero，如 6×0.75=4.5 -> 5 金）。</summary>
    public static int ComputeDiscountedBuyPrice(int basePrice, int discountPercent = MerchantItemDiscountPercent)
    {
        if (basePrice <= 0) return 0;
        double multiplier = Math.Clamp(1.0 - discountPercent / 100.0, 0.0, 1.0);
        return Math.Max(1, (int)Math.Round(basePrice * multiplier, MidpointRounding.AwayFromZero));
    }

    /// <summary>对非免费商人货架物品逐一按 MerchantItemDiscountChance (12%) 掷骰 25%-off 绿标折扣（D6-P1-10 支持透传确定性子流）。</summary>
    public List<MerchantDiscountInfo> ApplyMerchantDiscounts(IEnumerable<RunState.CardEntry> shelfEntries, Random? rngOverride = null)
    {
        var rng = rngOverride ?? Rng.Main;
        var applied = new List<MerchantDiscountInfo>();
        foreach (var entry in shelfEntries)
        {
            if (entry.Type != ECardType.Item) continue;
            int basePrice = entry.Attributes.GetValueOrDefault(ECardAttributeType.BuyPrice, 0);
            if (basePrice <= 0) continue;
            if (rng.NextDouble() >= MerchantItemDiscountChance) continue;

            var info = ApplyMerchantItemDiscount(entry, MerchantItemDiscountPercent);
            if (info != null)
                applied.Add(info);
        }
        return applied;
    }

    /// <summary>对单个货架物品应用指定百分比折扣（更新 BuyPrice、CoreCard 价格修饰与 ActiveShelfDiscounts 标记）。</summary>
    public MerchantDiscountInfo? ApplyMerchantItemDiscount(RunState.CardEntry entry, int discountPercent = MerchantItemDiscountPercent)
    {
        if (entry.Type != ECardType.Item) return null;
        int basePrice = entry.Attributes.GetValueOrDefault(ECardAttributeType.BuyPrice, 0);
        if (basePrice <= 0) return null;

        double multiplier = Math.Clamp(1.0 - discountPercent / 100.0, 0.0, 1.0);
        bool hadPrevHourMult = false;
        double prevHourMult = 1.0;
        if (entry.CoreCard != null)
        {
            hadPrevHourMult = entry.CoreCard.HourMult.TryGetValue("BuyPrice", out prevHourMult);
            // G-07：以叠乘方式写入 HourMult["BuyPrice"]（而非直接覆写），避免冲掉已有小时级价格乘区；
            // 同时不写 HourAdd["BuyPrice"]，防止同步重算时价格异常波动。
            entry.CoreCard.HourMult["BuyPrice"] = hadPrevHourMult ? prevHourMult * multiplier : multiplier;
        }

        int discountedPrice = entry.CoreCard != null
            ? RunState.ComputeCardBuyPrice(entry, entry.CoreCard, _repo.GameMode.StandardPrices)
            : ComputeDiscountedBuyPrice(basePrice, discountPercent);

        // G-07：严格守卫“打折绝不变贵”不变量：
        // 1) 折后价 > 原价一律撤回；
        // 2) 1 金商品或 >= 3 金商品折后未实际降价同样撤回并拒绝注册伪折扣（保留 2g 银行家舍入契约）。
        if (discountedPrice <= 0
            || discountedPrice > basePrice
            || (basePrice <= 1 && discountedPrice >= basePrice)
            || (basePrice >= 3 && discountedPrice >= basePrice))
        {
            if (entry.CoreCard != null)
            {
                if (hadPrevHourMult)
                    entry.CoreCard.HourMult["BuyPrice"] = prevHourMult;
                else
                    entry.CoreCard.HourMult.Remove("BuyPrice");
            }
            return null;
        }

        entry.Attributes[ECardAttributeType.BuyPrice] = discountedPrice;

        var info = new MerchantDiscountInfo(
            entry.InstanceId,
            entry.TemplateId.ToString(),
            basePrice,
            discountedPrice,
            discountPercent,
            multiplier);
        _activeShelfDiscounts[entry.InstanceId] = info;
        _run.ActiveShelfDiscounts[entry.InstanceId] = discountedPrice;
        _run.ActiveShelfOriginalPrices[entry.InstanceId] = basePrice;
        return info;
    }

    /// <summary>将 DB RerollRulesData 规范化为权威 RerollRules 与初始费用/次数。</summary>
    public static (RerollRules? Rules, uint StartingCost, uint RerollsRemaining) ResolveRerollSettings(RerollRulesData? rrData)
    {
        if (rrData == null)
            return (null, 0, 0);

        int? allowed = rrData.GetEffectiveAllowedRerolls();
        int startingCost = rrData.GetEffectiveStartingCost();
        int costIncrease = rrData.GetEffectiveCostIncrease();

        var mapped = new RerollRules
        {
            TotalAllowedRerolls = allowed,
            CostIncrease = costIncrease,
            StartingCost = startingCost,
            CostMax = rrData.CostMax,
        };
        uint rerollsRemaining = allowed.HasValue ? (uint)allowed.Value : UnlimitedRerollsCount;
        return (mapped, (uint)startingCost, rerollsRemaining);
    }

    public bool IsCurrentEncounterSkillMerchant()
    {
        if (string.IsNullOrWhiteSpace(_run.CurrentEncounterId)) return false;
        var coreTpl = _repo.GetCard(_run.CurrentEncounterId);
        var poolTpl = _pool.Get(_run.CurrentEncounterId);
        return IsMerchantEncounter(poolTpl, coreTpl) && IsSkillMerchantEncounter(poolTpl, coreTpl);
    }

    public static bool IsSkillMerchantEncounter(CardPool.CardTemplate? poolTpl, CardTemplate? coreTpl)
    {
        var spawnCtx = coreTpl?.SelectionContext?.SpawnContext ?? poolTpl?.SelectionContext?.SpawnContext;
        if (spawnCtx?.Groups is { Count: > 0 } groups)
        {
            foreach (var g in groups)
            {
                if (g.Filters == null) continue;
                foreach (var f in g.Filters)
                {
                    if (!string.Equals(f.Type, "TSpawnFilterQuery", StringComparison.OrdinalIgnoreCase))
                        continue;
                    var cons = f.GetSingleConstraint(GameDatabaseLoader.JsonOptions);
                    if (ConstraintTargetsSkill(cons)) return true;
                }
            }
        }
        return false;
    }

    private static bool ConstraintTargetsSkill(RuleNode? node)
    {
        if (node == null) return false;
        if (string.Equals(node.Type, "ConstraintCardType", StringComparison.OrdinalIgnoreCase) &&
            node.IsNot != true &&
            node.Types != null &&
            node.Types.Contains("Skill", StringComparer.OrdinalIgnoreCase))
            return true;
        if (node.Type is "ConstraintAnd" or "ConstraintOr")
        {
            foreach (var ch in node.GetConstraintList(GameDatabaseLoader.JsonOptions))
                if (ConstraintTargetsSkill(ch)) return true;
        }
        return false;
    }

    public static (uint Step1, uint Step2, uint Step3) GetEndlessSkillShopRerollSchedule(int day)
        => day >= 30 ? (10u, 30u, 75u) : (6u, 18u, 45u);

    public static bool TryComputeNextEndlessSkillRerollCost(int day, uint currentBase, bool hasShopHalfOff, out uint nextBase)
    {
        var (s1, s2, s3) = GetEndlessSkillShopRerollSchedule(day);
        if (hasShopHalfOff)
        {
            s1 = (uint)Math.Max(1, (int)Math.Round(s1 * 0.5));
            s2 = (uint)Math.Max(1, (int)Math.Round(s2 * 0.5));
            s3 = (uint)Math.Max(1, (int)Math.Round(s3 * 0.5));
        }
        if (currentBase < s2) { nextBase = s2; return true; }
        nextBase = s3;
        return true;
    }

    private void ApplyMerchantEntryRerollMutators(
        CustomRunRuleSet? effectiveCustomRules,
        CustomMutatorRuleSummary customMutSummary,
        HextechActiveSummary hexSummary,
        bool isSkillMerchant = false)
    {
        // 无尽模式 Day 11+ 技能商店方案 A：硬封顶 3 次陡峭涨价刷新（Day 11-29: 6->18->45g；Day 30+: 10->30->75g）+ 店内去重
        if (isSkillMerchant &&
            (effectiveCustomRules?.IsEndlessEnabled == true || effectiveCustomRules?.SpecialModeId == ESpecialModeId.BossRush) &&
            _run.Day >= 11 &&
            !(effectiveCustomRules.IsSandboxRun && effectiveCustomRules.SandboxFreeInfiniteReroll) &&
            !effectiveCustomRules.HasMutator(MutatorCatalog.BloodMarket))
        {
            var (s1, s2, s3) = GetEndlessSkillShopRerollSchedule((int)_run.Day);
            bool halfOff = effectiveCustomRules.HasMutator(MutatorCatalog.ShopHalfOff);
            uint effStart = halfOff ? (uint)Math.Max(1, (int)Math.Round(s1 * 0.5)) : s1;
            uint effMax = halfOff ? (uint)Math.Max(1, (int)Math.Round(s3 * 0.5)) : s3;
            bool hasFreeFirst = customMutSummary.FreeFirstShopReroll || hexSummary.FreeFirstShopReroll || CustomModeFreeFirstShopReroll;
            _run.BaseRerollCost = effStart;
            _run.FreeFirstShopRerollPending = hasFreeFirst;
            _run.RerollCost = hasFreeFirst ? 0u : ComputeEffectiveRerollCost(effStart);
            _run.RerollsRemaining = 3;
            _run.SelectionRules = _run.SelectionRules with
            {
                RerollRules = new RerollRules
                {
                    TotalAllowedRerolls = 3,
                    StartingCost = (int)effStart,
                    CostIncrease = (int)(s2 - s1),
                    CostMax = (int)effMax,
                },
            };
            return;
        }

        if (effectiveCustomRules?.IsSandboxRun == true && effectiveCustomRules.SandboxFreeInfiniteReroll)
        {
            _run.FreeFirstShopRerollPending = false;
            _run.BaseRerollCost = 0;
            _run.RerollCost = 0;
            _run.RerollsRemaining = UnlimitedRerollsCount;
            _run.SelectionRules = _run.SelectionRules with
            {
                RerollRules = new RerollRules
                {
                    TotalAllowedRerolls = (int)_run.RerollsRemaining,
                    StartingCost = 0,
                    CostIncrease = 0,
                    CostMax = 0,
                },
            };
        }
        else if (effectiveCustomRules?.HasMutator(MutatorCatalog.BloodMarket) == true)
        {
            // 特殊模式 #7 修复：血色黑市与 BossRush Hour 1 / 海克斯 / 自定义首刷免费并存时保留首次免费标记，首刷不扣血
            bool hasFreeFirstReroll = (effectiveCustomRules.SpecialModeId == ESpecialModeId.BossRush && _run.Hour == 1)
                || customMutSummary.FreeFirstShopReroll
                || hexSummary.FreeFirstShopReroll
                || CustomModeFreeFirstShopReroll;
            _run.FreeFirstShopRerollPending = hasFreeFirstReroll;
            _run.BaseRerollCost = 0;
            _run.RerollCost = 0;
            if (_run.RerollsRemaining == 0)
                _run.RerollsRemaining = UnlimitedRerollsCount;
            // 同步覆盖已有 RerollRules 的 StartingCost/CostIncrease/CostMax 为 0，避免客户端读到旧金币起始价与 RerollCost=0 冲突
            var existingRr = _run.SelectionRules.RerollRules;
            _run.SelectionRules = _run.SelectionRules with
            {
                RerollRules = new RerollRules
                {
                    TotalAllowedRerolls = existingRr?.TotalAllowedRerolls ?? (int)_run.RerollsRemaining,
                    StartingCost = 0,
                    CostIncrease = 0,
                    CostMax = 0,
                },
            };
        }
        else if ((effectiveCustomRules?.SpecialModeId == ESpecialModeId.BossRush && _run.Hour == 1)
                 || customMutSummary.FreeFirstShopReroll
                 || hexSummary.FreeFirstShopReroll
                 || CustomModeFreeFirstShopReroll)
        {
            // P1-7：保留商店原始 BaseRerollCost（为空时默认 2u），通过独立一次性标记实现首刷 0 元而不破坏后续刷新基价递推
            if (!_run.BaseRerollCost.HasValue)
            {
                int ruleStart = _run.SelectionRules.RerollRules?.StartingCost ?? 0;
                _run.BaseRerollCost = ruleStart > 0 ? (uint)ruleStart : 2u;
            }
            if (effectiveCustomRules?.HasMutator(MutatorCatalog.ShopHalfOff) == true && _run.BaseRerollCost.Value > 0)
            {
                _run.BaseRerollCost = (uint)Math.Max(1, (int)Math.Round(_run.BaseRerollCost.Value * 0.5));
            }
            _run.FreeFirstShopRerollPending = true;
            _run.RerollCost = 0;
            if (_run.RerollsRemaining == 0)
                _run.RerollsRemaining = 3;
            if (_run.SelectionRules.RerollRules == null)
            {
                _run.SelectionRules = _run.SelectionRules with
                {
                    RerollRules = new RerollRules
                    {
                        TotalAllowedRerolls = (int)_run.RerollsRemaining,
                        StartingCost = (int)_run.BaseRerollCost.Value,
                        CostIncrease = 1,
                        CostMax = null,
                    },
                };
            }
            else if (effectiveCustomRules?.HasMutator(MutatorCatalog.ShopHalfOff) == true)
            {
                // 仅同步 StartingCost 至减半后的 BaseRerollCost；保留原 CostIncrease/CostMax 交由 OnReroll 统一折半防二次折算
                var prevRr = _run.SelectionRules.RerollRules;
                _run.SelectionRules = _run.SelectionRules with
                {
                    RerollRules = new RerollRules
                    {
                        TotalAllowedRerolls = prevRr.TotalAllowedRerolls,
                        StartingCost = (int)_run.BaseRerollCost.Value,
                        CostIncrease = prevRr.CostIncrease,
                        CostMax = prevRr.CostMax,
                    },
                };
            }
        }
        else if (effectiveCustomRules?.HasMutator(MutatorCatalog.ShopHalfOff) == true &&
                 (_run.BaseRerollCost ?? _run.RerollCost) > 0)
        {
            _run.FreeFirstShopRerollPending = false;
            uint halfBase = (uint)Math.Max(1, (int)Math.Round((_run.BaseRerollCost ?? _run.RerollCost) * 0.5));
            _run.BaseRerollCost = halfBase;
            _run.RerollCost = ComputeEffectiveRerollCost(halfBase);
            if (_run.SelectionRules.RerollRules is { } prevRr)
            {
                // 同步线缆 SelectionContextRules.RerollRules.StartingCost 与实际 RerollCost 一致（保留原 CostIncrease/CostMax 防二次折半）
                _run.SelectionRules = _run.SelectionRules with
                {
                    RerollRules = new RerollRules
                    {
                        TotalAllowedRerolls = prevRr.TotalAllowedRerolls,
                        StartingCost = (int)halfBase,
                        CostIncrease = prevRr.CostIncrease,
                        CostMax = prevRr.CostMax,
                    },
                };
            }
        }
        else
        {
            _run.FreeFirstShopRerollPending = false;
        }
    }

    /// <summary>
    /// 统一将当前局的沙盒免刷 / 血色黑市 / 商店全折词条同步到 EncounterStep 子步下发的 RerollRules，
    /// 消除子步货架（TActionGameDealCards）与主商店（DealEncounterShelf）的词条口径差异。
    /// </summary>
    internal RerollRules ApplyMutatorOverridesToStepRerollRules(
        RerollRules resolvedRules,
        uint startingCost,
        uint rerollsRemaining)
    {
        var effectiveCustomRules = ActiveRules ?? _run.CustomRules;
        _run.FreeFirstShopRerollPending = false;

        if (effectiveCustomRules?.IsSandboxRun == true && effectiveCustomRules.SandboxFreeInfiniteReroll)
        {
            _run.BaseRerollCost = 0;
            _run.RerollCost = 0;
            _run.RerollsRemaining = UnlimitedRerollsCount;
            return new RerollRules
            {
                TotalAllowedRerolls = (int)UnlimitedRerollsCount,
                StartingCost = 0,
                CostIncrease = 0,
                CostMax = 0,
            };
        }

        if (effectiveCustomRules?.HasMutator(MutatorCatalog.BloodMarket) == true)
        {
            _run.BaseRerollCost = 0;
            _run.RerollCost = 0;
            _run.RerollsRemaining = rerollsRemaining > 0 ? rerollsRemaining : UnlimitedRerollsCount;
            return new RerollRules
            {
                TotalAllowedRerolls = resolvedRules.TotalAllowedRerolls ?? (int)_run.RerollsRemaining,
                StartingCost = 0,
                CostIncrease = 0,
                CostMax = 0,
            };
        }

        uint effectiveBase = startingCost;
        if (effectiveCustomRules?.HasMutator(MutatorCatalog.ShopHalfOff) == true && startingCost > 0)
        {
            effectiveBase = (uint)Math.Max(1, (int)Math.Round(startingCost * 0.5));
        }

        _run.BaseRerollCost = effectiveBase;
        _run.RerollCost = ComputeEffectiveRerollCost(effectiveBase);
        _run.RerollsRemaining = rerollsRemaining;
        return new RerollRules
        {
            TotalAllowedRerolls = resolvedRules.TotalAllowedRerolls,
            StartingCost = (int)effectiveBase,
            CostIncrease = resolvedRules.CostIncrease,
            CostMax = resolvedRules.CostMax,
        };
    }

    /// <summary>
    /// 完整映射 SelectionContextRules 到 RunState.SelectionRules，并同步 RerollCost / RerollsRemaining 与 MaxSelections。
    /// </summary>
    public void ApplySelectionContextRules(
        SelectionRulesData? rulesData,
        bool isMerchantFallback = true,
        bool isReroll = false)
    {
        var (mappedReroll, resolvedStartingCost, resolvedRerollsRemaining) = ResolveRerollSettings(rulesData?.RerollRules);

        Guid? nextOnExit = null;
        if (rulesData?.NextEncounterOnExit is JsonElement nextEl &&
            nextEl.ValueKind == JsonValueKind.String &&
            Guid.TryParse(nextEl.GetString(), out var parsedNext))
        {
            nextOnExit = parsedNext;
        }

        if (rulesData != null)
        {
            int? maxSelections = rulesData.MaxSelections.HasValue
                ? Math.Max(1, rulesData.MaxSelections.Value)
                : null;
            bool canSelectMultiple = rulesData.CanSelectMultiple;
            if (maxSelections is int maxSel)
                canSelectMultiple = maxSel > 1;
            else if (!isMerchantFallback && !canSelectMultiple)
                maxSelections = 1;

            CurrentMaxSelections = maxSelections;

            _run.SelectionRules = new TSelectionContextRules
            {
                CanSelectMultiple = canSelectMultiple,
                SelectionIsFree = rulesData.SelectionIsFree,
                CanExit = rulesData.CanExit,
                RerollRules = mappedReroll,
                WillAutoSellOnExit = rulesData.WillAutoSellOnExit,
                NextEncounterOnExit = nextOnExit,
            };
        }
        else
        {
            CurrentMaxSelections = isMerchantFallback ? null : 1;
            _run.SelectionRules = new TSelectionContextRules
            {
                CanSelectMultiple = isMerchantFallback,
                SelectionIsFree = !isMerchantFallback,
                CanExit = true,
                // P1-7：无 Rules 商人回退同步补齐非空 RerollRules，确保 HasActiveWireRerollCapability() 返回 true 不锁死前端按钮
                RerollRules = isMerchantFallback
                    ? new RerollRules
                    {
                        TotalAllowedRerolls = 3,
                        StartingCost = 2,
                        CostIncrease = 1,
                        CostMax = null,
                    }
                    : null,
            };
        }

        if (!isReroll)
        {
            _run.FreeFirstShopRerollPending = false;
            if (rulesData != null)
            {
                if (rulesData.RerollRules != null)
                {
                    _run.BaseRerollCost = resolvedStartingCost;
                    _run.RerollCost = ComputeEffectiveRerollCost(resolvedStartingCost);
                    _run.RerollsRemaining = resolvedRerollsRemaining;
                }
                else
                {
                    _run.BaseRerollCost = null;
                    _run.RerollCost = 0;
                    _run.RerollsRemaining = 0;
                }
            }
            else if (isMerchantFallback)
            {
                _run.BaseRerollCost = 2;
                _run.RerollCost = ComputeEffectiveRerollCost(2);
                _run.RerollsRemaining = 3;
            }
            else
            {
                _run.BaseRerollCost = null;
                _run.RerollCost = 0;
                _run.RerollsRemaining = 0;
            }
        }
    }

    /// <summary>同步更新当前商店生效的流派倾向位掩码（仅用于开场一次确认锁定，不改变当前货架已生成的卡）。</summary>
    public void UpdateActiveArchetypeMask(ulong normalizedMask)
    {
        ActiveRules ??= new CustomRunRuleSet();
        ActiveRules.SelectedArchetypeMask = normalizedMask;
    }

    /// <summary>向后兼容旧签名：委托至 DealMonsterVictoryLoot，保留野怪专属物品与技能掉落。</summary>
    public List<IGameSimEvent> DealMonsterLoot(BazaarServer.Data.MonsterTemplate? monster)
    {
        var encTpl = !string.IsNullOrEmpty(_run.CurrentEncounterId) ? _pool.Get(_run.CurrentEncounterId) : null;
        return DealMonsterVictoryLoot(encTpl, monster, p1Core: null);
    }

    /// <summary>
    /// 战斗胜利后按官方完整 RewardVictory 逻辑发放战利品：
    ///   · 默认（<c>chooseOne = false</c>）：保留官方随机 1 掉落（优先 RewardVictory.SpawnContext，次选 AllLootCandidates 随机 1 项，保底商店 1 项）；
    ///   · 开启分页自选（<c>chooseOne = true</c>）：委托至 <see cref="PreparePaginatedMonsterLoot"/> 分页展示全部去重战利品并免费 1 选 1。
    /// </summary>
    public List<IGameSimEvent> DealMonsterVictoryLoot(
        CardPool.CardTemplate? combatEncounterTpl,
        BazaarServer.Data.MonsterTemplate? monster,
        PlayerState? p1Core = null)
        => DealMonsterVictoryLoot(combatEncounterTpl, monster, p1Core, chooseOne: ActiveRules?.MonsterLootChooseOne ?? true);

    public List<IGameSimEvent> DealMonsterVictoryLoot(
        CardPool.CardTemplate? combatEncounterTpl,
        BazaarServer.Data.MonsterTemplate? monster,
        PlayerState? p1Core,
        bool chooseOne)
    {
        var coreCombatTpl = combatEncounterTpl != null ? _repo.GetCard(combatEncounterTpl.Id) : null;
        var rewardVictory = coreCombatTpl?.RewardVictory ?? combatEncounterTpl?.RewardVictory;
        bool hasExplicitVictorySpawn = rewardVictory?.SpawnContext != null;

        // P0-02：无论 MonsterLootChooseOne 是否开启，只要配置了显式 RewardVictory.SpawnContext
        // （如 9 只丛林陷阱怪 Exit Trap Room、Sparring Partner 固定 Scrap、教程怪），均优先执行 RewardVictory.SpawnContext
        if (chooseOne && !hasExplicitVictorySpawn)
            return PreparePaginatedMonsterLoot(monster, combatEncounterTpl, p1Core);

        var events = new List<IGameSimEvent>();
        events.AddRange(ClearShelf());

        _run.State = ERunState.Loot;
        if (combatEncounterTpl != null && string.IsNullOrEmpty(_run.CurrentEncounterId))
            _run.CurrentEncounterId = combatEncounterTpl.Id;

        var rules = rewardVictory?.SelectionContextRules;

        ApplySelectionContextRules(
            rules ?? new SelectionRulesData
            {
                CanSelectMultiple = true,
                SelectionIsFree = true,
                CanExit = true,
            },
            isMerchantFallback: false,
            isReroll: false);

        var dealtList = new List<RunState.CardEntry>();
        var usedTemplateIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ownedSkills = BuildOwnedSkillMaxTiers(p1Core);
        bool allowDuplicates = (_run.SelectionRules.SelectionIsFree && _run.SelectionRules.CanSelectMultiple)
                            || HasAllowDuplicatesBehavior(rewardVictory?.SpawnContext);
        int usedWidth = 0;
        var effectiveLootRules = ActiveRules ?? _run.CustomRules;
        var lootRng = ResolveStreamRng(DailyChallengeSeedGenerator.StreamLoot);

        // 1. 若 RewardVictory.SpawnContext 存在，先使用 SpawnQueryEngine 结合野怪上下文候选池执行
        if (rewardVictory?.SpawnContext != null)
        {
            var queryPlayer = p1Core ?? BuildDummyQueryPlayer(_run.Hero.ToString(), (int)_run.Day);
            var monsterState = BuildMonsterLootPlayerState(monster);
            var ctx = new RuleExecutionContext(_repo, RuleScope.OutOfCombat, queryPlayer, monsterState, lootRng)
            {
                CurrentDay = (int)_run.Day,
                CurrentHour = (int)_run.Hour,
                CurrentEncounterId = combatEncounterTpl?.Id ?? _run.CurrentEncounterId,
                SelfCard = coreCombatTpl != null ? new CardInstance(coreCombatTpl) : null,
                ArchetypeResolver = ResolveArchetypeResolver(effectiveLootRules, ArchetypeIndex),
                CustomRules = effectiveLootRules,
            };

            var spawned = SpawnQueryEngine.SpawnCards(NormalizeSequentialSingleGroupQuery(rewardVictory.SpawnContext), ctx, defaultCountOverride: null);
            foreach (var inst in spawned)
            {
                bool spawnable = _pool.IsPlayerSpawnableId(inst.Template.Id, allowGuidOnly: true)
                    || (string.Equals(inst.Template.Type, "EncounterStep", StringComparison.OrdinalIgnoreCase) && _pool.IsAssetValid(inst.Template.Id));
                if (!spawnable) continue;
                if (string.Equals(inst.Template.Type, "Skill", StringComparison.OrdinalIgnoreCase) &&
                    !CanOfferOwnedSkill(inst.Template.Id, ParseTier(inst.Tier.ToString()), ownedSkills))
                    continue;
                if (!allowDuplicates && !usedTemplateIds.Add(inst.Template.Id)) continue;
                bool isItemLoot = string.Equals(inst.Template.Type, "Item", StringComparison.OrdinalIgnoreCase);
                int slotWidth = isItemLoot ? GetShelfSlotWidth(inst) : 0;
                if (isItemLoot && usedWidth + slotWidth > MaxShelfSlotWidth) continue;
                dealtList.Add(CreateEntryFromCoreInstance(inst, _run.SelectionRules.SelectionIsFree));
                if (isItemLoot) usedWidth += slotWidth;
            }
        }

        // 若开启分页自选且显式 RewardVictory.SpawnContext 意外未产出任何卡，则平滑回落到分页战利品
        if (dealtList.Count == 0 && chooseOne && hasExplicitVictorySpawn)
        {
            events.AddRange(PreparePaginatedMonsterLoot(monster, combatEncounterTpl, p1Core));
            return events;
        }

        // 2. 从野怪完整战利品池（专属装备 + 专属圆形 Skill + 背包消耗品）抽取（D6-P1-10 + D6-P1-14 + Bug-01 透传实例 Tiny 属性）
        if (dealtList.Count == 0 && monster != null)
        {
            var monsterCandidates = new List<(CardPool.CardTemplate Tpl, ETier Tier, string? Enchantment, bool IsTiny)>();
            foreach (var cand in monster.AllLootCandidates())
            {
                var tpl = _pool.GetIfAssetValid(cand.TemplateId);
                if (tpl == null || !_pool.IsPlayerSpawnable(tpl, allowGuidOnly: true)) continue;
                if (tpl.Type != "Item" && tpl.Type != "Skill") continue;
                var tier = ParseTier(!string.IsNullOrEmpty(cand.Tier) ? cand.Tier : tpl.StartingTier);
                if (tpl.Type == "Skill" && !CanOfferOwnedSkill(tpl.Id, tier, ownedSkills)) continue;
                bool isTiny = IsMonsterLootCandidateTiny(cand, tpl);
                monsterCandidates.Add((tpl, tier, cand.EnchantmentType, isTiny));
            }

            if (monsterCandidates.Count > 0)
            {
                int desiredCount = Math.Min(ResolveConfiguredMonsterLootMaxSelections(), monsterCandidates.Count);
                var poolCopy = new List<(CardPool.CardTemplate Tpl, ETier Tier, string? Enchantment, bool IsTiny)>(monsterCandidates);
                for (int k = 0; k < desiredCount && poolCopy.Count > 0; k++)
                {
                    int idx = lootRng.Next(poolCopy.Count);
                    var rawPick = poolCopy[idx];
                    poolCopy.RemoveAt(idx);
                    var (finalTier, finalEnch) = ApplyMonsterLootModifiers(rawPick.Tpl, rawPick.Tier, rawPick.Enchantment, effectiveLootRules, lootRng);

                    RunState.CardEntry entry;
                    if (rawPick.Tpl.Type == "Skill")
                    {
                        entry = CreateSkillCandidate(rawPick.Tpl, finalTier, isFree: _run.SelectionRules.SelectionIsFree);
                    }
                    else
                    {
                        entry = CreateItemCandidate(rawPick.Tpl, finalTier, isFree: _run.SelectionRules.SelectionIsFree);
                        ApplyOptionalEnchantment(entry, finalEnch);
                        if (rawPick.IsTiny)
                            ApplyPermanentTinyToLootEntry(entry);
                    }
                    int slotWidth = GetMonsterLootSlotCost(rawPick.Tpl, rawPick.IsTiny);
                    if (dealtList.Count > 0 && usedWidth + slotWidth > MaxShelfSlotWidth) break;
                    dealtList.Add(entry);
                    usedWidth += slotWidth;
                }
            }
        }

        // 3. 极少数无怪物且无 SpawnContext 的降级情形，按天品质表兜底物品（D6-P1-10 透传 lootRng + D6-P1-14 应用规则强化）
        if (dealtList.Count == 0)
        {
            int desiredFallback = Math.Max(1, ResolveConfiguredMonsterLootMaxSelections());
            var fallback = _pool.RollShopItems(_run.Hero.ToString(), (int)_run.Day, desiredFallback, _chances, ownedMaxTiers: null, archetypeResolver: null, rules: effectiveLootRules, rngOverride: lootRng);
            foreach (var (tpl, tierStr) in fallback)
            {
                var (finalTier, finalEnch) = ApplyMonsterLootModifiers(tpl, ParseTier(tierStr), null, effectiveLootRules, lootRng);
                var entry = CreateItemCandidate(tpl, finalTier, isFree: _run.SelectionRules.SelectionIsFree);
                ApplyOptionalEnchantment(entry, finalEnch);
                dealtList.Add(entry);
            }
        }

        // 仅空货架兜底才强制允许退出；否则严格尊重 RewardVictory.SelectionContextRules.CanExit
        if (dealtList.Count == 0 && !_run.SelectionRules.CanExit)
        {
            var unlockedRules = RunState.CloneRules(_run.SelectionRules);
            unlockedRules.CanExit = true;
            _run.SelectionRules = unlockedRules;
        }

        foreach (var entry in dealtList)
        {
            _run.Cards[entry.InstanceId] = entry;
            _run.SelectionSet.Add(entry.InstanceId);
            events.Add(new GameSimEventCardDealt(entry.InstanceId, entry.TemplateId.ToString(), entry.Type));
        }

        if (_run.SelectionRules.CanSelectMultiple &&
            _run.SelectionRules.SelectionIsFree &&
            CurrentMaxSelections == null &&
            dealtList.Count > 0)
        {
            CurrentMaxSelections = dealtList.Count;
        }

        events.Add(new GameSimEventStateTransitioned(ERunState.Loot, _run.CurrentEncounterId));
        if (_run.HasActiveWireRerollCapability())
        {
            events.Add(new GameSimEventRunRerollCostChanged(_run.RerollCost));
        }
        return events;
    }

    /// <summary>
    /// P0-02：PvE 战败后消费官方 <c>RewardDefeat.SpawnContext</c> 与 <c>SelectionContextRules</c>
    /// （覆盖三大远征 17 只 Boss/陷阱怪战败退场步骤如 You Awaken Later 及 5 只教程怪固定奖励）。
    /// 当未配置或未产出有效选项时返回 false，保持 RunState 不受破坏。
    /// </summary>
    public bool TryDealMonsterDefeatLoot(
        CardPool.CardTemplate? combatEncounterTpl,
        BazaarServer.Data.MonsterTemplate? monster,
        PlayerState? p1Core,
        out List<IGameSimEvent> events)
    {
        events = new List<IGameSimEvent>();
        var coreCombatTpl = combatEncounterTpl != null ? _repo.GetCard(combatEncounterTpl.Id) : null;
        var rewardDefeat = coreCombatTpl?.RewardDefeat ?? combatEncounterTpl?.RewardDefeat;
        if (rewardDefeat?.SpawnContext == null)
            return false;

        var rulesData = rewardDefeat.SelectionContextRules ?? new SelectionRulesData
        {
            CanSelectMultiple = false,
            SelectionIsFree = true,
            CanExit = true,
        };

        var queryPlayer = p1Core ?? BuildDummyQueryPlayer(_run.Hero.ToString(), (int)_run.Day);
        var monsterState = BuildMonsterLootPlayerState(monster);
        var effectiveDefeatRules = ActiveRules ?? _run.CustomRules;
        var defeatLootRng = ResolveStreamRng(DailyChallengeSeedGenerator.StreamLoot);
        var ctx = new RuleExecutionContext(_repo, RuleScope.OutOfCombat, queryPlayer, monsterState, defeatLootRng)
        {
            CurrentDay = (int)_run.Day,
            CurrentHour = (int)_run.Hour,
            CurrentEncounterId = combatEncounterTpl?.Id ?? _run.CurrentEncounterId,
            SelfCard = coreCombatTpl != null ? new CardInstance(coreCombatTpl) : null,
            ArchetypeResolver = ResolveArchetypeResolver(effectiveDefeatRules, ArchetypeIndex),
            CustomRules = effectiveDefeatRules,
        };

        var spawned = SpawnQueryEngine.SpawnCards(NormalizeSequentialSingleGroupQuery(rewardDefeat.SpawnContext), ctx, defaultCountOverride: null);
        var dealtList = new List<RunState.CardEntry>();
        var usedTemplateIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ownedSkills = BuildOwnedSkillMaxTiers(p1Core);
        bool allowDuplicates = (rulesData.SelectionIsFree && rulesData.CanSelectMultiple)
                            || HasAllowDuplicatesBehavior(rewardDefeat.SpawnContext);
        int usedWidth = 0;

        foreach (var inst in spawned)
        {
            bool spawnable = _pool.IsPlayerSpawnableId(inst.Template.Id, allowGuidOnly: true)
                || (string.Equals(inst.Template.Type, "EncounterStep", StringComparison.OrdinalIgnoreCase) && _pool.IsAssetValid(inst.Template.Id));
            if (!spawnable) continue;
            if (string.Equals(inst.Template.Type, "Skill", StringComparison.OrdinalIgnoreCase) &&
                !CanOfferOwnedSkill(inst.Template.Id, ParseTier(inst.Tier.ToString()), ownedSkills))
                continue;
            if (!allowDuplicates && !usedTemplateIds.Add(inst.Template.Id)) continue;
            bool isItemLoot = string.Equals(inst.Template.Type, "Item", StringComparison.OrdinalIgnoreCase);
            int slotWidth = isItemLoot ? GetShelfSlotWidth(inst) : 0;
            if (isItemLoot && usedWidth + slotWidth > MaxShelfSlotWidth) continue;
            dealtList.Add(CreateEntryFromCoreInstance(inst, rulesData.SelectionIsFree));
            if (isItemLoot) usedWidth += slotWidth;
        }

        if (dealtList.Count == 0)
            return false;

        events.AddRange(ClearShelf());
        _run.State = ERunState.Loot;
        if (combatEncounterTpl != null)
            _run.CurrentEncounterId = combatEncounterTpl.Id;
        _run.SelectionsMadeInCurrentContext = 0;

        ApplySelectionContextRules(rulesData, isMerchantFallback: false, isReroll: false);

        foreach (var entry in dealtList)
        {
            _run.Cards[entry.InstanceId] = entry;
            _run.SelectionSet.Add(entry.InstanceId);
            events.Add(new GameSimEventCardDealt(entry.InstanceId, entry.TemplateId.ToString(), entry.Type));
        }

        if (_run.SelectionRules.CanSelectMultiple &&
            _run.SelectionRules.SelectionIsFree &&
            CurrentMaxSelections == null &&
            dealtList.Count > 0)
        {
            CurrentMaxSelections = dealtList.Count;
        }

        events.Add(new GameSimEventStateTransitioned(ERunState.Loot, _run.CurrentEncounterId));
        if (_run.HasActiveWireRerollCapability())
        {
            events.Add(new GameSimEventRunRerollCostChanged(_run.RerollCost));
        }
        return true;
    }

    /// <summary>
    /// 启用怪物战利品分页自选模式：收集 <paramref name="monster"/> 全部去重且合法的
    /// 物品/技能/背包战利品，按每页 ≤10 地毯格（Small=1, Medium=2, Large=3, Skill=2）确定性分页，
    /// 立即发第 0 页并设置 <c>MaxSelections = 1</c>（多页时设 <c>RerollCost = 0</c> 与 <c>RerollsRemaining = 999</c>）。
    /// </summary>
    public List<IGameSimEvent> PreparePaginatedMonsterLoot(
        BazaarServer.Data.MonsterTemplate? monster,
        CardPool.CardTemplate? combatEncounterTpl = null,
        PlayerState? p1Core = null)
    {
        var events = new List<IGameSimEvent>();
        events.AddRange(ClearShelf());

        _run.State = ERunState.Loot;
        if (combatEncounterTpl != null && string.IsNullOrEmpty(_run.CurrentEncounterId))
            _run.CurrentEncounterId = combatEncounterTpl.Id;

        var effectiveRules = ActiveRules ?? _run.CustomRules;
        var lootRng = ResolveStreamRng(DailyChallengeSeedGenerator.StreamLoot);
        var candidates = CollectPaginatedMonsterLootCandidates(monster, p1Core, effectiveRules);
        if (candidates.Count == 0)
        {
            var fallback = _pool.RollShopItems(_run.Hero.ToString(), (int)_run.Day, 1, _chances, ownedMaxTiers: null, archetypeResolver: null, rules: effectiveRules, rngOverride: lootRng);
            foreach (var (tpl, tierStr) in fallback)
            {
                candidates.Add(new MonsterLootCandidate(
                    tpl,
                    ParseTier(tierStr),
                    null,
                    GetMonsterLootSlotCost(tpl)));
            }
        }

        int lootMaxSelections = ResolveConfiguredMonsterLootMaxSelections();

        // 若启用掉落品阶加成（如 ExtremeRoguelike +1 阶）或万物附魔，经统一 ApplyMonsterLootModifiers 强化战利品候选
        for (int i = 0; i < candidates.Count; i++)
        {
            var c = candidates[i];
            var (upgradedTier, ench) = ApplyMonsterLootModifiers(c.Template, c.Tier, c.Enchantment, effectiveRules, lootRng);
            candidates[i] = c with { Tier = upgradedTier, Enchantment = ench };
        }

        PackMonsterLootPages(candidates, _monsterLootPages);
        CurrentMonsterLootPageIndex = 0;
        SyncMonsterLootPagesToRun();

        bool hasMultiplePages = _monsterLootPages.Count > 1;
        CurrentMaxSelections = Math.Min(Math.Max(1, lootMaxSelections), Math.Max(1, candidates.Count));
        _run.SelectionRules = new TSelectionContextRules
        {
            CanSelectMultiple = CurrentMaxSelections > 1,
            SelectionIsFree = true,
            CanExit = true,
            RerollRules = hasMultiplePages
                ? new RerollRules
                {
                    TotalAllowedRerolls = (int)UnlimitedRerollsCount,
                    StartingCost = 0,
                    CostIncrease = 0,
                    CostMax = 0,
                }
                : null,
        };
        _run.RerollCost = 0;
        _run.RerollsRemaining = hasMultiplePages ? UnlimitedRerollsCount : 0;

        if (_monsterLootPages.Count > 0)
            DealMonsterLootPage(0, events);

        if (hasMultiplePages)
            events.Add(new GameSimEventRunRerollCostChanged(_run.RerollCost));

        events.Add(new GameSimEventStateTransitioned(ERunState.Loot, _run.CurrentEncounterId));
        return events;
    }

    /// <summary>Boss 车轮战模式（BossRush）：按波次从 <see cref="BossRushCatalog"/> 映射合法可实战传奇 Boss 遭遇。</summary>
    private List<CardPool.CardTemplate> RollBossRushWaveMonsters(
        int wave,
        int count,
        Random rng,
        ISet<string>? bannedIds,
        ISet<string>? visitedTodayIds = null)
    {
        var waveMonsters = BossRushCatalog.ResolveWaveMonsters(wave, _repo);
        var combatCardsByMonsterId = new Dictionary<string, CardPool.CardTemplate>(StringComparer.OrdinalIgnoreCase);
        foreach (var ce in _pool.OfType("CombatEncounter"))
        {
            if (string.IsNullOrWhiteSpace(ce.MonsterTemplateId)) continue;
            if (!MonsterPool.IsPlayableCombatEncounter(ce, _pool, _repo, requireAlwaysSpawning: false)) continue;
            if (bannedIds != null && bannedIds.Contains(ce.Id)) continue;
            if (!combatCardsByMonsterId.ContainsKey(ce.MonsterTemplateId))
                combatCardsByMonsterId[ce.MonsterTemplateId] = ce;
        }

        var matched = new List<CardPool.CardTemplate>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in waveMonsters)
        {
            if (combatCardsByMonsterId.TryGetValue(m.Id, out var ce) && used.Add(ce.Id))
                matched.Add(ce);
        }

        // 打乱候选取 count 只 Boss，优先避开当次重抽前已刷出的 Boss，不足再回退放行
        for (int i = matched.Count - 1; i > 0; i--)
        {
            int j = rng.Next(i + 1);
            (matched[i], matched[j]) = (matched[j], matched[i]);
        }

        var fresh = visitedTodayIds is { Count: > 0 }
            ? matched.Where(c => !visitedTodayIds.Contains(c.Id)).ToList()
            : matched;
        var result = fresh.Take(count).ToList();
        if (result.Count < count && fresh.Count < matched.Count)
        {
            var pickedIds = new HashSet<string>(result.Select(r => r.Id), StringComparer.OrdinalIgnoreCase);
            foreach (var c in matched)
            {
                if (result.Count >= count) break;
                if (pickedIds.Add(c.Id)) result.Add(c);
            }
        }
        if (result.Count < count)
        {
            var fallback = RollDayMatchedMonsters(Math.Max(wave, 8), count, visitedTodayIds, bannedIds, rng);
            var pickedIds = new HashSet<string>(result.Select(r => r.Id), StringComparer.OrdinalIgnoreCase);
            foreach (var fb in fallback)
            {
                if (result.Count >= count) break;
                if (pickedIds.Add(fb.Id)) result.Add(fb);
            }
        }
        return result;
    }

    private (ETier Tier, string? Enchantment) ApplyMonsterLootModifiers(
        CardPool.CardTemplate tpl,
        ETier baseTier,
        string? baseEnchantment,
        CustomRunRuleSet? effectiveRules,
        Random lootRng)
    {
        var hexSummary = ResolveActiveHextechSummary();
        ETier upgradedTier = baseTier;
        int tierBonus = Math.Max(0, (effectiveRules?.MonsterLootTierBonus ?? 0) + hexSummary.MonsterLootTierBonus);
        if (tierBonus > 0)
        {
            var coreTpl = _repo.GetCard(tpl.Id);
            ETier maxUpgradeTier = ResolveMaxUpgradeableTier(tpl, coreTpl, baseTier);
            int nextIdx = Math.Min((int)maxUpgradeTier, (int)baseTier + tierBonus);
            upgradedTier = ClampTierForTemplate(tpl, coreTpl, (ETier)nextIdx);
        }
        string? ench = baseEnchantment;
        bool shouldEnchant = (effectiveRules?.HasMutator(MutatorCatalog.AllEnchanted) == true)
            || hexSummary.ShopEnchantChance >= 1.0 - 1e-9
            || (hexSummary.ShopEnchantChance > 0.0 && lootRng.NextDouble() < hexSummary.ShopEnchantChance);
        if (shouldEnchant && string.IsNullOrWhiteSpace(ench) && string.Equals(tpl.Type, "Item", StringComparison.OrdinalIgnoreCase))
        {
            ench = PickRandomLegalEnchantment(_repo.GetCard(tpl.Id), lootRng);
        }
        return (upgradedTier, ench);
    }

    private int ResolveConfiguredMonsterLootMaxSelections()
    {
        var effectiveRules = ActiveRules ?? _run.CustomRules;
        var hexSummary = ResolveActiveHextechSummary();
        int bonusChoices = Math.Max(0, (effectiveRules?.MonsterLootBonusChoices ?? 0) + hexSummary.MonsterLootBonusChoices);
        // D6-P1-14：BossRush 基础选择数同样叠加 MonsterLootBonusChoices，避免自定义多选被吞
        if (effectiveRules?.SpecialModeId == ESpecialModeId.BossRush)
        {
            return Math.Max(1, BossRushCatalog.GetWave(Math.Max(1, (int)_run.Day)).VictoryLootChoices) + bonusChoices;
        }
        return 1 + bonusChoices;
    }

    /// <summary>当前分页怪物战利品池中是否仍有未领完的剩余候选卡。</summary>
    public bool HasRemainingMonsterLootCandidates()
    {
        if (_monsterLootPages.Count == 0 && _run.MonsterLootPages.Count > 0)
            RestoreMonsterLootPagesFromRun();
        return _monsterLootPages.Any(p => p.Count > 0);
    }

    /// <summary>
    /// P0-20：在分页怪物战利品模式下选中某件战利品后，立即从对应分页缓存中移除该卡并同步至 RunState，
    /// 防止玩家翻页切回后重复领取同一件奖励；若当前页被拿空则自动清理空页并重算翻页可用性。
    /// </summary>
    public bool ConsumeMonsterLootSelection(RunState.CardEntry selectedCard)
    {
        if (_run.State != ERunState.Loot) return false;
        if (_monsterLootPages.Count == 0 && _run.MonsterLootPages.Count > 0)
            RestoreMonsterLootPagesFromRun();
        if (_monsterLootPages.Count == 0) return false;

        string targetTplId = RunState.ResolveCoreTemplateId(selectedCard);
        string? targetEnch = selectedCard.Enchantment?.ToString();
        bool targetIsTiny = selectedCard.CoreCard?.IsTiny
            ?? (selectedCard.Attributes.GetValueOrDefault(ECardAttributeType.Tiny, 0) > 0);

        bool TryRemoveFromPage(int pageIdx)
        {
            if (pageIdx < 0 || pageIdx >= _monsterLootPages.Count) return false;
            var page = _monsterLootPages[pageIdx];
            int idx = page.FindIndex(c =>
                string.Equals(c.Template.Id, targetTplId, StringComparison.OrdinalIgnoreCase) &&
                c.Tier == selectedCard.Tier &&
                c.IsTiny == targetIsTiny &&
                string.Equals(c.Enchantment ?? "", targetEnch ?? "", StringComparison.OrdinalIgnoreCase));
            if (idx < 0)
            {
                idx = page.FindIndex(c =>
                    string.Equals(c.Template.Id, targetTplId, StringComparison.OrdinalIgnoreCase) &&
                    c.Tier == selectedCard.Tier &&
                    string.Equals(c.Enchantment ?? "", targetEnch ?? "", StringComparison.OrdinalIgnoreCase));
            }
            if (idx < 0)
            {
                idx = page.FindIndex(c =>
                    string.Equals(c.Template.Id, targetTplId, StringComparison.OrdinalIgnoreCase));
            }
            if (idx < 0) return false;
            page.RemoveAt(idx);
            if (page.Count == 0)
                _monsterLootPages.RemoveAt(pageIdx);
            return true;
        }

        bool removed = TryRemoveFromPage(CurrentMonsterLootPageIndex);
        if (!removed)
        {
            for (int p = 0; p < _monsterLootPages.Count; p++)
            {
                if (p == CurrentMonsterLootPageIndex) continue;
                if (TryRemoveFromPage(p))
                {
                    removed = true;
                    break;
                }
            }
        }

        if (!removed) return false;

        if (_monsterLootPages.Count == 0)
        {
            CurrentMonsterLootPageIndex = 0;
        }
        else if (CurrentMonsterLootPageIndex >= _monsterLootPages.Count)
        {
            CurrentMonsterLootPageIndex = 0;
        }

        SyncMonsterLootPagesToRun();

        bool hasMultiplePages = _monsterLootPages.Count > 1;
        _run.RerollCost = 0;
        _run.RerollsRemaining = hasMultiplePages ? UnlimitedRerollsCount : 0;
        if (!hasMultiplePages && _run.SelectionRules.RerollRules != null)
        {
            var cur = _run.SelectionRules;
            _run.SelectionRules = new TSelectionContextRules
            {
                CanSelectMultiple = cur.CanSelectMultiple,
                SelectionIsFree = cur.SelectionIsFree,
                CanExit = cur.CanExit,
                WillAutoSellOnExit = cur.WillAutoSellOnExit,
                NextEncounterOnExit = cur.NextEncounterOnExit,
                RerollRules = null,
            };
        }

        return true;
    }

    /// <summary>当多选战利品当前页已拿空但其它分页仍有候选卡时，自动翻至下一个非空分页继续领取。</summary>
    public bool TryDealCurrentMonsterLootPage(out List<IGameSimEvent> events)
    {
        if (_monsterLootPages.Count == 0 && _run.MonsterLootPages.Count > 0)
            RestoreMonsterLootPagesFromRun();

        _monsterLootPages.RemoveAll(p => p.Count == 0);
        if (_run.State != ERunState.Loot || _monsterLootPages.Count == 0)
        {
            events = new List<IGameSimEvent>();
            return false;
        }

        CurrentMonsterLootPageIndex = Math.Clamp(CurrentMonsterLootPageIndex, 0, _monsterLootPages.Count - 1);
        SyncMonsterLootPagesToRun();
        events = ClearShelfInternal(clearMonsterLootPages: false);
        DealMonsterLootPage(CurrentMonsterLootPageIndex, events);
        return true;
    }

    /// <summary>
    /// 在多页怪物战利品自选状态下免费循环切换至下一页（<c>(page + 1) % pages.Count</c>）。
    /// 保留 RunState.CurrentMaxSelections（仅当为空时按当前模式/规则重算），杜绝多选模式翻页吞奖软锁。
    /// </summary>
    public bool TryCycleMonsterLootPage(out List<IGameSimEvent> events)
    {
        if (_monsterLootPages.Count == 0 && _run.MonsterLootPages.Count > 0)
            RestoreMonsterLootPagesFromRun();

        _monsterLootPages.RemoveAll(p => p.Count == 0);

        if (_run.State != ERunState.Loot || _monsterLootPages.Count <= 1)
        {
            events = new List<IGameSimEvent>();
            return false;
        }

        events = ClearShelfInternal(clearMonsterLootPages: false);
        CurrentMonsterLootPageIndex = (CurrentMonsterLootPageIndex + 1) % _monsterLootPages.Count;
        _run.MonsterLootPageIndex = CurrentMonsterLootPageIndex;
        if (CurrentMaxSelections == null || CurrentMaxSelections <= 0)
        {
            int totalAvailable = _run.SelectionsMadeInCurrentContext + _monsterLootPages.Sum(p => p.Count);
            CurrentMaxSelections = Math.Min(ResolveConfiguredMonsterLootMaxSelections(), Math.Max(1, totalAvailable));
        }
        _run.RerollCost = 0;
        _run.RerollsRemaining = UnlimitedRerollsCount;
        DealMonsterLootPage(CurrentMonsterLootPageIndex, events);
        events.Add(new GameSimEventRunRerollCostChanged(_run.RerollCost));
        return true;
    }

    /// <summary>
    /// Bug-01 统一判定野怪盘面物品是否携带有效实例级 <c>Tiny</c>（如八臂达维 8 把中型金色弯刀 <c>Attributes["Tiny"]=1</c>）：
    /// 严格遵守 <see cref="CardTagContract"/>，仅允许 Medium/Large 物品继承 Tiny，绝不对原版 Small 物品或技能写入 Tiny。
    /// </summary>
    public static bool IsMonsterLootCandidateTiny(BazaarServer.Data.MonsterTemplate.MonsterItem cand, CardPool.CardTemplate tpl)
    {
        if (cand == null || tpl == null)
            return false;
        if (!string.Equals(tpl.Type, "Item", StringComparison.OrdinalIgnoreCase))
            return false;
        if (ParseSize(tpl.Size) == ECardSize.Small)
            return false;
        if (cand.Attributes != null && cand.Attributes.TryGetValue("Tiny", out int tinyVal) && tinyVal > 0)
            return true;
        return string.Equals(cand.EnchantmentType, "Tiny", StringComparison.OrdinalIgnoreCase);
    }

    private List<MonsterLootCandidate> CollectPaginatedMonsterLootCandidates(
        BazaarServer.Data.MonsterTemplate? monster,
        PlayerState? p1Core = null,
        CustomRunRuleSet? effectiveRules = null)
    {
        var result = new List<MonsterLootCandidate>();
        if (monster == null) return result;

        var ownedSkills = BuildOwnedSkillMaxTiers(p1Core);
        int tierBonus = Math.Max(0, (effectiveRules?.MonsterLootTierBonus ?? 0) + ResolveActiveHextechSummary().MonsterLootTierBonus);
        var seenIndexById = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var cand in monster.AllLootCandidates())
        {
            var tpl = _pool.GetIfAssetValid(cand.TemplateId);
            if (tpl == null || !_pool.IsPlayerSpawnable(tpl, allowGuidOnly: true)) continue;
            if (tpl.Type != "Item" && tpl.Type != "Skill") continue;

            var tier = ParseTier(!string.IsNullOrEmpty(cand.Tier) ? cand.Tier : tpl.StartingTier);
            var coreTpl = _repo.GetCard(tpl.Id);
            var effectiveOfferTier = tierBonus > 0
                ? ClampTierForTemplate(tpl, coreTpl, (ETier)Math.Min((int)ResolveMaxUpgradeableTier(tpl, coreTpl, tier), (int)tier + tierBonus))
                : tier;
            if (tpl.Type == "Skill" && !CanOfferOwnedSkill(tpl.Id, effectiveOfferTier, ownedSkills)) continue;

            bool isTiny = IsMonsterLootCandidateTiny(cand, tpl);
            int slotCost = GetMonsterLootSlotCost(tpl, isTiny);
            var built = new MonsterLootCandidate(tpl, tier, cand.EnchantmentType, slotCost, isTiny);

            if (seenIndexById.TryGetValue(tpl.Id, out int existingIdx))
            {
                // 同模板若后续条目携带 Tiny 而前条目未携带，优先保留缩格变体（不产生重复卡）
                if (isTiny && !result[existingIdx].IsTiny)
                    result[existingIdx] = built;
                continue;
            }

            seenIndexById[tpl.Id] = result.Count;
            result.Add(built);
        }

        return result;
    }

    private static int GetMonsterLootSlotCost(CardPool.CardTemplate tpl, bool isTiny = false)
    {
        if (string.Equals(tpl.Type, "Skill", StringComparison.OrdinalIgnoreCase))
            return 2;
        int baseCost = Math.Max(1, (int)ParseSize(tpl.Size));
        return isTiny ? Math.Max(1, baseCost - 1) : baseCost;
    }

    private static void PackMonsterLootPages(
        List<MonsterLootCandidate> candidates,
        List<List<MonsterLootCandidate>> targetPages)
    {
        targetPages.Clear();
        if (candidates.Count == 0) return;

        var currentPage = new List<MonsterLootCandidate>();
        int currentSlots = 0;
        foreach (var cand in candidates)
        {
            int cost = Math.Max(1, cand.SlotCost);
            if (currentPage.Count > 0 && currentSlots + cost > MaxMonsterLootSlotsPerPage)
            {
                targetPages.Add(currentPage);
                currentPage = new List<MonsterLootCandidate>();
                currentSlots = 0;
            }
            currentPage.Add(cand);
            currentSlots += cost;
        }

        if (currentPage.Count > 0)
            targetPages.Add(currentPage);
    }

    private void DealMonsterLootPage(int pageIndex, List<IGameSimEvent> events)
    {
        if (pageIndex < 0 || pageIndex >= _monsterLootPages.Count) return;

        foreach (var cand in _monsterLootPages[pageIndex])
        {
            RunState.CardEntry entry;
            if (cand.Template.Type == "Skill")
            {
                entry = CreateSkillCandidate(cand.Template, cand.Tier, isFree: true);
            }
            else
            {
                entry = CreateItemCandidate(cand.Template, cand.Tier, isFree: true);
                ApplyOptionalEnchantment(entry, cand.Enchantment);
                if (cand.IsTiny)
                    ApplyPermanentTinyToLootEntry(entry);
            }

            _run.Cards[entry.InstanceId] = entry;
            _run.SelectionSet.Add(entry.InstanceId);
            events.Add(new GameSimEventCardDealt(entry.InstanceId, entry.TemplateId.ToString(), entry.Type));
        }
    }

    /// <summary>独立上下文调用入口：用于测试或无实例场景直接发放野怪战利品。</summary>
    public static List<IGameSimEvent> DealMonsterVictoryLoot(
        RunState run,
        CardPool pool,
        GameDataRepository repo,
        CardPool.CardTemplate? combatEncounterTpl,
        BazaarServer.Data.MonsterTemplate? monster,
        PlayerState? p1Core = null)
        => DealMonsterVictoryLoot(run, pool, repo, combatEncounterTpl, monster, p1Core, chooseOne: run.CustomRules?.MonsterLootChooseOne ?? true);

    public static List<IGameSimEvent> DealMonsterVictoryLoot(
        RunState run,
        CardPool pool,
        GameDataRepository repo,
        CardPool.CardTemplate? combatEncounterTpl,
        BazaarServer.Data.MonsterTemplate? monster,
        PlayerState? p1Core,
        bool chooseOne)
    {
        var engine = new ShopEngine(run, pool, repo, run.CustomRules);
        return engine.DealMonsterVictoryLoot(combatEncounterTpl, monster, p1Core, chooseOne);
    }

    /// <summary>
    /// 战败按原版 BazaarCardDealer (N+1) 血条阈值分段公式精确折算金币与经验：
    ///   damageRatio = Clamp((monsterMaxHp - monsterRemainingHp) / (double)monsterMaxHp, 0.0, 1.0)
    ///   跨过第 k/(N+1) 掉血节点即发 k 份奖励（血条上越过几个币/经验节点就精确给几个）：
    ///   gold = Min(baseCombatGold, Floor(damageRatio * (baseCombatGold + 1) + 1e-9)) + rewardDefeatGold
    ///   xp   = Min(baseCombatXp,   Floor(damageRatio * (baseCombatXp   + 1) + 1e-9)) + rewardDefeatXp
    /// </summary>
    public static MonsterDefeatRewardResult CalculateMonsterDefeatRewards(
        int monsterMaxHp,
        int monsterRemainingHp,
        int rewardCombatGold,
        int rewardCombatXp,
        int rewardDefeatGold = 0,
        int rewardDefeatXp = 0)
    {
        int safeMaxHp = Math.Max(1, monsterMaxHp);
        int clampedRem = Math.Clamp(monsterRemainingHp, 0, safeMaxHp);
        double damageRatio = Math.Clamp((safeMaxHp - clampedRem) / (double)safeMaxHp, 0.0, 1.0);

        int baseCombatGold = Math.Max(0, rewardCombatGold);
        int baseCombatXp = Math.Max(0, rewardCombatXp);
        int baseDefeatGold = Math.Max(0, rewardDefeatGold);
        int baseDefeatXp = Math.Max(0, rewardDefeatXp);

        int combatGoldAwarded = baseCombatGold > 0
            ? Math.Min(baseCombatGold, (int)Math.Floor(damageRatio * (baseCombatGold + 1) + 1e-9))
            : 0;
        int combatXpAwarded = baseCombatXp > 0
            ? Math.Min(baseCombatXp, (int)Math.Floor(damageRatio * (baseCombatXp + 1) + 1e-9))
            : 0;

        int goldAwarded = combatGoldAwarded + baseDefeatGold;
        int xpAwarded = combatXpAwarded + baseDefeatXp;

        return new MonsterDefeatRewardResult(
            DamageRatio: damageRatio,
            GoldAwarded: goldAwarded,
            XpAwarded: xpAwarded,
            BaseCombatGold: baseCombatGold,
            BaseCombatXp: baseCombatXp,
            BaseDefeatGold: baseDefeatGold,
            BaseDefeatXp: baseDefeatXp);
    }

    /// <summary>从野怪 CombatEncounter 模板直接读取基础奖池并按伤血比例折算战败奖励。</summary>
    public static MonsterDefeatRewardResult CalculateMonsterDefeatRewards(
        int monsterMaxHp,
        int monsterRemainingHp,
        CardPool.CardTemplate? combatEncounterTpl)
    {
        int combatGold = combatEncounterTpl?.RewardCombatGold ?? 3;
        int combatXp = combatEncounterTpl?.RewardCombatXp ?? 2;
        int defeatGold = combatEncounterTpl?.RewardDefeat?.GoldReward ?? combatEncounterTpl?.RewardDefeatGold ?? 0;
        int defeatXp = combatEncounterTpl?.RewardDefeat?.ExperienceReward ?? combatEncounterTpl?.RewardDefeatXp ?? 0;
        return CalculateMonsterDefeatRewards(monsterMaxHp, monsterRemainingHp, combatGold, combatXp, defeatGold, defeatXp);
    }

    /// <summary>升级奖励（从 level_ups 官方 30 级 141 组抽卡，结合真实 PlayerState 评估条件必出与加权组，免费选 1 项）。</summary>
    public List<IGameSimEvent> DealLevelUpChoices(int level, LevelUpTable? levelUps, PlayerState? playerState = null)
    {
        var events = new List<IGameSimEvent>();
        events.AddRange(ClearShelf());

        _run.State = ERunState.LevelUp;
        _run.CurrentEncounterId = null;
        _run.RerollCost = 0;
        _run.RerollsRemaining = 0;
        CurrentMaxSelections = 1;
        _run.SelectionRules = new TSelectionContextRules
        {
            CanSelectMultiple = false,
            SelectionIsFree = true,
            CanExit = true,
        };

        var levelRng = ResolveStreamRng(DailyChallengeSeedGenerator.StreamLevelUp, level);
        var queryPlayer = playerState ?? BuildDummyQueryPlayer(_run.Hero.ToString(), (int)_run.Day);
        var effectiveLevelRules = ActiveRules ?? _run.CustomRules;
        var ctx = new RuleExecutionContext(_repo, RuleScope.OutOfCombat, queryPlayer, queryPlayer, levelRng)
        {
            CurrentDay = (int)_run.Day,
            CurrentHour = (int)_run.Hour,
            CurrentEncounterId = null,
            PlayMode = _run.PlayMode.ToString(),
            ArchetypeResolver = ResolveArchetypeResolver(effectiveLevelRules, ArchetypeIndex),
            CustomRules = effectiveLevelRules,
        };

        // 修复 P1-12 & Bug 1：消费 LevelUpTable.RollRewardsWithTier 保留真实掷出品阶；
        // 若因外部资产白名单或简中译名漂移触发显式 IdList Pass B 自愈，不再二次因 IsAssetValid/HasZhTranslation 丢弃，
        // 仍严格保留 tpl!=null、IsExcludedDevOrStoryTemplate、非合成 Never 与去重硬拦截，彻底阻断误坠 L4526 3 技能兜底。
        bool usedExplicitFallback = false;
        var rewardPicks = levelUps != null
            ? levelUps.RollRewardsWithTier(
                level, ctx, isTutorial: false,
                id => _pool.IsPlayerSpawnableId(id, allowGuidOnly: true),
                pickCountOverride: null,
                out usedExplicitFallback)
            : new List<(string TemplateId, CardTier Tier)>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, rolledCoreTier) in rewardPicks)
        {
            var tpl = _pool.Get(id);
            if (tpl == null) continue;
            if (!_pool.IsPlayerSpawnable(tpl, allowGuidOnly: true))
            {
                bool isSyntheticEncounterStep = tpl.IsSyntheticTestTemplate
                    && string.Equals(tpl.Type, "EncounterStep", StringComparison.OrdinalIgnoreCase);
                bool hardAllowed = usedExplicitFallback
                    && !CardPool.IsExcludedDevOrStoryTemplate(tpl)
                    && (isSyntheticEncounterStep || !string.Equals(tpl.SpawningEligibility, "Never", StringComparison.OrdinalIgnoreCase));
                if (!hardAllowed) continue;
            }
            if (!used.Add(tpl.Id)) continue;
            var coreTpl = _repo.GetCard(tpl.Id);
            if (coreTpl != null)
            {
                var effectiveCoreTier = SpawnQueryEngine.ClampToSupportedTier(coreTpl, rolledCoreTier);
                // P0-03：升级候选卡透传同一 InstanceId，杜绝 CoreCard 退化为随机 32 位 UUID
                string instId = NewId(ResolveInstancePrefixForCardType(ParseCardType(coreTpl.Type)));
                var inst = new CardInstance(coreTpl, effectiveCoreTier, null, instId);
                var entry = CreateEntryFromCoreInstance(inst, isFree: true, explicitInstanceId: instId);
                ApplyModeAndMutatorModifiersToEntry(entry, isFree: true, isMerchant: false, levelRng);
                _run.Cards[entry.InstanceId] = entry;
                _run.SelectionSet.Add(entry.InstanceId);
                events.Add(new GameSimEventCardDealt(entry.InstanceId, entry.TemplateId.ToString(), entry.Type));
            }
            else if (tpl.Type == "Skill")
            {
                var entry = CreateSkillCandidate(tpl, ParseTier(rolledCoreTier.ToString()), isFree: true);
                _run.Cards[entry.InstanceId] = entry;
                _run.SelectionSet.Add(entry.InstanceId);
                events.Add(new GameSimEventCardDealt(entry.InstanceId, entry.TemplateId.ToString(), ECardType.Skill));
            }
            else if (tpl.Type == "Item")
            {
                var entry = CreateItemCandidate(tpl, ParseTier(rolledCoreTier.ToString()), isFree: true);
                ApplyModeAndMutatorModifiersToEntry(entry, isFree: true, isMerchant: false, levelRng);
                _run.Cards[entry.InstanceId] = entry;
                _run.SelectionSet.Add(entry.InstanceId);
                events.Add(new GameSimEventCardDealt(entry.InstanceId, entry.TemplateId.ToString(), ECardType.Item));
            }
        }

        // 彻底移除对 Lv10/Lv12 等升级奖励硬塞随机青铜/白银垃圾技能的兜底逻辑（对齐官方 BazaarCardDealer.DealLevelUpRewards）；
        // 仅保留防彻底卡死底线：当整次升级抽卡被过滤到一张不剩（_run.SelectionSet.Count == 0）时，才补 1~3 张同英雄合法技能，
        // 并按当前天数/目标等级限制最高品阶（Lv<=2 / Day 1-2 严格优先 Bronze，绝不越阶发出 Silver/Gold/Diamond）同时打 [WARN] 告警。
        if (_run.SelectionSet.Count == 0)
        {
            string heroStr = _run.Hero.ToString();
            int day = Math.Max(1, (int)_run.Day);
            ETier maxTierByDay = day switch
            {
                <= 2 => ETier.Bronze,
                <= 5 => ETier.Silver,
                <= 8 => ETier.Gold,
                _ => ETier.Diamond,
            };
            ETier maxAllowedTier = level <= 2 ? ETier.Bronze : maxTierByDay;
            Console.WriteLine(
                $"[ShopEngine][WARN] DealLevelUpChoices empty selection fallback triggered: " +
                $"Hero={heroStr}, TargetLevel={level}, Day={day}, LevelUpsCount={levelUps?.Count ?? 0}, " +
                $"RewardPicksCount={rewardPicks.Count}, UsedExplicitFallback={usedExplicitFallback}, MaxFallbackTier={maxAllowedTier}");

            var ownedSkills = BuildOwnedSkillMaxTiers(playerState);
            var rawAllSkills = _pool.Skills(heroStr);
            var eligibleAllSkills = rawAllSkills
                .Where(s => CanOfferOwnedSkill(s.Id, ParseTier(s.StartingTier), ownedSkills))
                .ToList();
            var allSkills = eligibleAllSkills.Count > 0 ? eligibleAllSkills : rawAllSkills;
            var heroExclusiveSkills = allSkills
                .Where(s => s.Heroes.Contains(heroStr, StringComparer.OrdinalIgnoreCase))
                .ToList();
            var heroTierCapped = heroExclusiveSkills
                .Where(s => ParseTier(s.StartingTier) <= maxAllowedTier)
                .ToList();
            var anyTierCapped = allSkills
                .Where(s => ParseTier(s.StartingTier) <= maxAllowedTier)
                .ToList();

            var effectiveRules = ActiveRules;
            var archetypeResolver = ResolveArchetypeResolver(effectiveRules);
            foreach (var fallbackPool in new[] { heroTierCapped, anyTierCapped, heroExclusiveSkills, allSkills })
            {
                while (_run.SelectionSet.Count < 3)
                {
                    var sk = PickRandomUnused(fallbackPool, used, archetypeResolver, effectiveRules, levelRng);
                    if (sk == null) break;
                    var entry = CreateSkillCandidate(sk, ParseTier(sk.StartingTier), isFree: true);
                    _run.Cards[entry.InstanceId] = entry;
                    _run.SelectionSet.Add(entry.InstanceId);
                    events.Add(new GameSimEventCardDealt(entry.InstanceId, entry.TemplateId.ToString(), ECardType.Skill));
                }
                if (_run.SelectionSet.Count >= 3) break;
            }
        }

        events.Add(new GameSimEventStateTransitioned(ERunState.LevelUp, null));
        return events;
    }

    // ── 辅助构造器 ──────────────────────────────────────────────────────────

    public RunState.CardEntry CreateEncounterCandidate(CardPool.CardTemplate tpl, ECardType type, string prefix)
    {
        var coreTpl = _repo.GetCard(tpl.Id);
        Guid wireGuid = ResolveWireTemplateGuid(tpl.Id, out string? customCardId);
        var entry = new RunState.CardEntry
        {
            InstanceId = NewId(prefix),
            TemplateId = wireGuid,
            CustomCardId = customCardId,
            Type = type,
            Size = ParseSize(tpl.Size),
            Tier = ParseTier(tpl.StartingTier),
            Owner = null,
            Socket = null,
            Section = null,
        };
        RunState.PopulateMetaFromTemplate(entry, tpl, coreTpl);
        return entry;
    }

    /// <summary>
    /// 返回卡牌通过战利品品阶加成（MonsterLootTierBonus）可升阶的最高合法品阶（与 CardInstance.CanUpgrade 同源）：
    /// 仅当模板 Tiers 显式包含 Legendary（如 5 阶特例卡 Maker's Mark 或原生传说卡）时允许升至 Legendary，
    /// 常规 4 阶卡与纯 Diamond 卡（如 Fairy Statue 仙女雕像）封顶于其最高已定义品阶 Diamond，严禁造出非法伪传说卡。
    /// </summary>
    private static ETier ResolveMaxUpgradeableTier(
        CardPool.CardTemplate? poolTpl,
        BazaarCore.Models.CardTemplate? coreTpl,
        ETier baseTier)
    {
        ETier maxTier = baseTier;
        if (coreTpl?.Tiers is { Count: > 0 } coreTiers)
        {
            foreach (var key in coreTiers.Keys)
            {
                ETier parsed = ParseTier(key);
                if (parsed > maxTier) maxTier = parsed;
            }
            return maxTier;
        }
        if (poolTpl?.TierAttributes is { Count: > 0 } poolTiers)
        {
            foreach (var key in poolTiers.Keys)
            {
                ETier parsed = ParseTier(key);
                if (parsed > maxTier) maxTier = parsed;
            }
            return maxTier;
        }
        return maxTier > ETier.Diamond ? maxTier : ETier.Diamond;
    }

    private ETier ClampTierForTemplate(CardPool.CardTemplate? poolTpl, BazaarCore.Models.CardTemplate? coreTpl, ETier requestedTier)
    {
        var reqCoreTier = ToCoreTier(requestedTier);
        if (coreTpl != null)
        {
            var clamped = SpawnQueryEngine.ClampToSupportedTier(coreTpl, reqCoreTier);
            return ParseTier(clamped.ToString());
        }
        if (poolTpl == null) return requestedTier;
        if (poolTpl.TierAttributes.Count > 0 && !poolTpl.TierAttributes.ContainsKey(requestedTier.ToString()))
        {
            if (poolTpl.TierAttributes.ContainsKey(poolTpl.StartingTier))
                return ParseTier(poolTpl.StartingTier);
            foreach (ETier candidate in new[] { ETier.Bronze, ETier.Silver, ETier.Gold, ETier.Diamond, ETier.Legendary })
            {
                if (candidate >= requestedTier && poolTpl.TierAttributes.ContainsKey(candidate.ToString()))
                    return candidate;
            }
            return ParseTier(poolTpl.StartingTier);
        }
        return requestedTier < ParseTier(poolTpl.StartingTier) ? ParseTier(poolTpl.StartingTier) : requestedTier;
    }

    public RunState.CardEntry CreateSkillCandidate(CardPool.CardTemplate tpl, ETier tier, bool isFree)
    {
        var coreTpl = _repo.GetCard(tpl.Id);
        ETier effectiveTier = ClampTierForTemplate(tpl, coreTpl, tier);
        var coreTier = ToCoreTier(effectiveTier);
        // P0-03：先生成 InstanceId 并透传至 CardInstance，确保 entry.CoreCard.InstanceId == entry.InstanceId
        string instId = NewId("skl");
        var coreCard = coreTpl != null ? new CardInstance(coreTpl, coreTier, null, instId) : null;
        Guid wireGuid = ResolveWireTemplateGuid(tpl.Id, out string? customCardId);
        var entry = new RunState.CardEntry
        {
            InstanceId = instId,
            TemplateId = wireGuid,
            CustomCardId = customCardId,
            Type = ECardType.Skill,
            Size = ParseSize(tpl.Size),
            Tier = effectiveTier,
            Owner = null,
            Socket = null,
            Section = null,
            IsFreeCandidate = isFree,
        };
        entry.BindAlignedCoreCard(coreCard);
        RunState.PopulateMetaFromTemplate(entry, tpl, coreTpl);
        if (tpl.TierAttributes.TryGetValue(effectiveTier.ToString(), out var attrs) ||
            tpl.TierAttributes.TryGetValue(tpl.StartingTier, out attrs))
        {
            foreach (var kv in attrs)
                if (Enum.TryParse<ECardAttributeType>(kv.Key, true, out var at))
                    entry.Attributes[at] = kv.Value;
        }

        if (entry.CoreCard != null)
        {
            ApplyLocalShelfAuraAndSync(entry, entry.CoreCard, isFree);
        }
        else
        {
            var prices = _repo.GameMode.StandardPrices;
            entry.Attributes[ECardAttributeType.BuyPrice] = isFree ? 0 : prices.GetSkillBuyPrice(coreTier);
            int stdSell = prices.GetSkillSellPrice(coreTier);
            if ((ActiveRules ?? _run.CustomRules)?.HasMutator(MutatorCatalog.DoubleEconomy) == true)
                stdSell *= 2;
            entry.Attributes[ECardAttributeType.SellPrice] = stdSell;
        }
        return entry;
    }

    public RunState.CardEntry CreateItemCandidate(CardPool.CardTemplate tpl, ETier tier, bool isFree)
    {
        var coreTpl = _repo.GetCard(tpl.Id);
        ETier effectiveTier = ClampTierForTemplate(tpl, coreTpl, tier);
        var coreTier = ToCoreTier(effectiveTier);
        // P0-03：先生成 InstanceId 并透传至 CardInstance，确保 entry.CoreCard.InstanceId == entry.InstanceId
        string instId = NewId("itm");
        var coreCard = coreTpl != null ? new CardInstance(coreTpl, coreTier, null, instId) : null;
        if (coreCard != null)
            _run.MetadataOverrides?.ApplyToCard(coreCard);
        ECardSize size = coreCard != null ? ParseSize(coreCard.EffectiveSize.ToString()) : ParseSize(tpl.Size);
        Guid wireGuid = ResolveWireTemplateGuid(tpl.Id, out string? customCardId);
        var entry = new RunState.CardEntry
        {
            InstanceId = instId,
            TemplateId = wireGuid,
            CustomCardId = customCardId,
            Type = ECardType.Item,
            Size = size,
            Tier = effectiveTier,
            Owner = null,
            Socket = null,
            Section = null,
            IsFreeCandidate = isFree,
        };
        entry.BindAlignedCoreCard(coreCard);
        RunState.PopulateMetaFromTemplate(entry, tpl, coreTpl);

        string tierKey = effectiveTier.ToString();
        if (!tpl.TierAttributes.TryGetValue(tierKey, out var attrs))
            tpl.TierAttributes.TryGetValue(tpl.StartingTier, out attrs);
        if (attrs != null)
        {
            foreach (var kv in attrs)
                if (Enum.TryParse<ECardAttributeType>(kv.Key, true, out var at))
                    entry.Attributes[at] = kv.Value;
        }

        if (entry.CoreCard != null)
        {
            ApplyLocalShelfAuraAndSync(entry, entry.CoreCard, isFree);
        }
        else
        {
            var (buy, sell) = PriceFor(size, effectiveTier, _repo.GameMode.StandardPrices);
            if (isFree)
                entry.Attributes[ECardAttributeType.BuyPrice] = 0;
            else if (!entry.Attributes.TryGetValue(ECardAttributeType.BuyPrice, out int existingBuy) || existingBuy <= 0)
                entry.Attributes[ECardAttributeType.BuyPrice] = Math.Max(1, buy);
            else
                entry.Attributes[ECardAttributeType.BuyPrice] = Math.Max(1, existingBuy);
            if (!entry.Attributes.TryGetValue(ECardAttributeType.SellPrice, out int existingSell) || existingSell <= 0)
                existingSell = sell;
            if ((ActiveRules ?? _run.CustomRules)?.HasMutator(MutatorCatalog.DoubleEconomy) == true && existingSell > 0)
                existingSell *= 2;
            entry.Attributes[ECardAttributeType.SellPrice] = existingSell;
        }
        return entry;
    }

    private static string ResolveInstancePrefixForCardType(ECardType cardType) => cardType switch
    {
        ECardType.Skill => "skl",
        ECardType.SocketEffect => "skt",
        ECardType.EncounterStep => "stp",
        ECardType.EventEncounter => "enc",
        ECardType.PedestalEncounter => "ped",
        ECardType.CombatEncounter => "cbt",
        ECardType.PvpEncounter => "pvp",
        _ => "itm",
    };

    /// <summary>
    /// 根据 BazaarCore CardInstance 创建候选区 CardEntry，
    /// 严格钳制不支持的过低阶级（防止 StartingTier=Gold 的卡以 Bronze 实例化导致 Custom_0 等属性归零），
    /// 强制对齐 CoreCard.InstanceId == entry.InstanceId（P0-03），
    /// 并保留模板真实 ECardType（禁止再把 EncounterStep / EventEncounter / PedestalEncounter / CombatEncounter 错标为 Item）。
    /// </summary>
    public RunState.CardEntry CreateEntryFromCoreInstance(
        CardInstance inst,
        bool isFree,
        string? explicitInstanceId = null,
        bool deferLocalAuraSync = false,
        PlayerState? reusablePreview = null)
    {
        var tpl = _pool.Get(inst.Template.Id);
        ECardType cardType = ParseCardType(inst.Template.Type);
        string prefix = ResolveInstancePrefixForCardType(cardType);
        string instId = !string.IsNullOrWhiteSpace(explicitInstanceId) ? explicitInstanceId : NewId(prefix);

        var clampedTier = SpawnQueryEngine.ClampToSupportedTier(inst.Template, inst.Tier);
        if (clampedTier != inst.Tier)
        {
            // D2-P2-06 & P0-03：仅当必须钳制品阶时才克隆重建，同步复制源实例 BaseAttributes 中外部覆写键（如 Tiny）防丢属性
            var rebuilt = inst.CloneNonCombatState(instId);
            rebuilt.IsFlying = inst.IsFlying;
            rebuilt.Heated = inst.Heated;
            rebuilt.Chilled = inst.Chilled;
            rebuilt.SetTier(clampedTier, isTemporary: false);
            foreach (var kv in inst.BaseAttributes)
            {
                if (!rebuilt.BaseAttributes.ContainsKey(kv.Key) ||
                    string.Equals(kv.Key, "Tiny", StringComparison.OrdinalIgnoreCase))
                {
                    rebuilt.BaseAttributes[kv.Key] = kv.Value;
                }
            }
            rebuilt.MarkAttributeDirty();
            rebuilt.RefillAmmoToMax();
            inst = rebuilt;
        }
        else if (!string.Equals(inst.InstanceId, instId, StringComparison.Ordinal))
        {
            // P0-03：同阶时原地重签 InstanceId，既严格守护 CoreCard.InstanceId == entry.InstanceId，
            // 又 100% 保持调用方对象引用与自定义覆写的 BaseAttributes（如 Tiny / BuyPrice）不分裂
            inst.ReassignInstanceId(instId);
        }

        if (cardType == ECardType.Item)
            _run.MetadataOverrides?.ApplyToCard(inst);
        ETier tier = ParseTier(inst.Tier.ToString());
        ECardSize size = cardType == ECardType.Item
            ? ParseSize(inst.EffectiveSize.ToString())
            : ParseSize(inst.Template.Size);

        EEnchantmentType? parsedEnchant = null;
        if (!string.IsNullOrEmpty(inst.Enchantment) &&
            Enum.TryParse<EEnchantmentType>(inst.Enchantment, true, out var e))
        {
            parsedEnchant = e;
        }

        Guid wireGuid = ResolveWireTemplateGuid(inst.Template.Id, out string? customCardId);
        var entry = new RunState.CardEntry
        {
            InstanceId = instId,
            TemplateId = wireGuid,
            CustomCardId = customCardId,
            Type = cardType,
            Size = size,
            Tier = tier,
            Enchantment = parsedEnchant,
            Owner = null,
            Socket = null,
            Section = null,
            IsFreeCandidate = isFree,
        };
        entry.BindAlignedCoreCard(inst);
        EnchantmentConvergenceHub.RegisterEntryEnchantmentState(_run, entry);
        RunState.PopulateMetaFromTemplate(entry, tpl, entry.CoreCard.Template);
        if (!deferLocalAuraSync)
        {
            ApplyLocalShelfAuraAndSyncWithCache(entry, entry.CoreCard, isFree, reusablePreview);
        }
        else if (entry.Type is ECardType.Item or ECardType.Skill)
        {
            // 延迟局部光环同步路径仍先写入权威买价供付费池 BuyPrice > 0 准入校验使用
            var prices = _repo.GameMode.StandardPrices;
            entry.Attributes[ECardAttributeType.BuyPrice] = isFree ? 0 : RunState.ComputeCardBuyPrice(entry, entry.CoreCard, prices);
        }
        return entry;
    }

    private int GetEffectiveMaxEnchantmentSlots(CardInstance? previewCard = null)
    {
        return PlayerStateFactory.ComputeEffectiveMaxEnchantmentSlots(
            run: _run,
            customRules: ActiveRules ?? _run.CustomRules,
            activeHextechIds: _run.ActiveHextechIds,
            cards: previewCard != null ? new[] { previewCard } : null,
            includeRunCardsFloor: false);
    }

    private PlayerState CreateLocalShelfPreviewPlayerState(CardInstance? inst = null)
    {
        int maxHp = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.HealthMax, GameDefaults.StartingHealth);
        int prestige = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Prestige, GameDefaults.StartingPrestige);
        int gold = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Gold, 0);
        int income = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Income, GameDefaults.StartingIncome);
        int maxEnchantmentSlots = GetEffectiveMaxEnchantmentSlots(inst);
        // SA-05 & Layer 1 唯一工厂收口：统一同步 Base/Hour/Day/Aura 全部 9 层与有效附魔槽上限
        var preview = PlayerStateFactory.CreateForQuery(
            run: _run,
            playerId: "shelf_preview",
            displayName: "shelf_preview",
            initialHealthMax: maxHp,
            initialPrestige: prestige,
            initialGold: gold,
            initialIncome: income,
            levelOverride: Math.Max(1, _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Level, 1)),
            customRulesOverride: ActiveRules ?? _run.CustomRules,
            previewCards: inst != null ? new[] { inst } : null,
            copyExclusionSet: false,
            applyLayeredPlayerState: true,
            unlockedSlotsMask: null,
            stashUnlockedMask: null);
        // 保底不低于 ShopEngine.ActiveRules 与预览卡实际多附魔层数
        preview.MaxEnchantmentSlots = Math.Max(preview.MaxEnchantmentSlots, maxEnchantmentSlots);
        return preview;
    }

    private void ApplyPermanentTinyToLootEntry(RunState.CardEntry entry)
    {
        if (entry == null || entry.Type != ECardType.Item)
            return;
        // 严守 CardTagContract：统一经 Layer 1B EnchantmentConvergenceHub -> CardInstance.TryApplyEnchantmentUnified("Tiny")
        // 写入永久属性层 Tiny=1（自动拦截原版 Small 物品、绝不写 ExtraTags["Tiny"]、不覆盖既有普通附魔）
        var mut = EnchantmentConvergenceHub.ApplyToEntry(
            _run,
            entry,
            "Tiny",
            DurationTarget.Permanent,
            preventOverride: false);
        if (mut.Applied && entry.CoreCard != null)
        {
            bool isFree = entry.IsFreeCandidate || (entry.Attributes.TryGetValue(ECardAttributeType.BuyPrice, out int bp) && bp == 0);
            ApplyLocalShelfAuraAndSync(entry, entry.CoreCard, isFree);
        }
    }

    private void ApplyOptionalEnchantment(
        RunState.CardEntry entry,
        string? enchantmentName,
        PlayerState? reusablePreview = null,
        bool? isFreeOverride = null)
    {
        if (string.IsNullOrWhiteSpace(enchantmentName)) return;
        int maxSlots = GetEffectiveMaxEnchantmentSlots(entry.CoreCard);
        var mut = EnchantmentConvergenceHub.ApplyToEntry(
            _run,
            entry,
            enchantmentName,
            DurationTarget.Permanent,
            preventOverride: false,
            maxSlotsOverride: maxSlots);
        if (mut.Applied && entry.CoreCard != null)
        {
            bool isFree = isFreeOverride ?? (entry.IsFreeCandidate || (entry.Attributes.TryGetValue(ECardAttributeType.BuyPrice, out int bp) && bp == 0));
            ApplyLocalShelfAuraAndSyncWithCache(entry, entry.CoreCard, isFree, reusablePreview);
        }
    }

    /// <summary>保持唯一 3 参方法名与签名以兼容反射单测与外部调用；内部转调带可复用预览缓存的高性能实现。</summary>
    private void ApplyLocalShelfAuraAndSync(
        RunState.CardEntry entry,
        CardInstance inst,
        bool isFree)
        => ApplyLocalShelfAuraAndSyncWithCache(entry, inst, isFree, reusablePreview: null);

    /// <summary>
    /// P1-1 &amp; P1-2 + Top #8 + G-12 附魔模式商店性能优化：
    /// 1) 仅当候选卡自身真实存在 ActiveAuras（已汇总本体及全部主/副附魔光环）时才执行局部光环预演，
    ///    无光环的附魔物品（仅含基础附魔数值/主动能力）直走零分配 O(1) 快路径；
    /// 2) 当批次传入 reusablePreview 时复用同一 PlayerState，避免每张附魔卡重复深拷贝 9 层玩家属性字典。
    /// </summary>
    private void ApplyLocalShelfAuraAndSyncWithCache(
        RunState.CardEntry entry,
        CardInstance inst,
        bool isFree,
        PlayerState? reusablePreview)
    {
        bool needsLocalAuraPreview = entry.Type is ECardType.Item or ECardType.Skill or ECardType.SocketEffect
            && inst.ActiveAuras.Count > 0;
        if (needsLocalAuraPreview)
        {
            int origSlot = inst.StartSlot;
            var preview = reusablePreview ?? CreateLocalShelfPreviewPlayerState(inst);
            if (reusablePreview != null)
            {
                preview.Hand.Cards.Clear();
                preview.Skills.Clear();
                preview.SocketEffects.Clear();
                preview.AuraAdd.Clear();
                preview.AuraMult.Clear();
                preview.AuraAdditiveMult.Clear();
                int reqSlots = GetEffectiveMaxEnchantmentSlots(inst);
                if (reqSlots > preview.MaxEnchantmentSlots)
                    preview.MaxEnchantmentSlots = reqSlots;
            }
            if (entry.Type == ECardType.Skill)
                preview.Skills.Add(inst);
            else if (entry.Type == ECardType.SocketEffect)
                preview.SocketEffects.Add(inst);
            else
                preview.Hand.TryAddAuto(inst);

            // SA-05：单卡局部光环预演会清空 preview.AuraAdd 后仅计算候选卡自身光环（刻意保持快路径不挂全棋盘），
            // 同时完整保留由 ApplyLayeredPlayerStateTo 同步进来的 Base/Hour/Day 修饰层与 Custom_* 玩家属性。
            AuraEngine.RecalculateAuras(preview, null, RuleScope.OutOfCombat, (int)_run.Day, (int)_run.Hour, _repo);
            if (reusablePreview != null)
            {
                preview.Hand.Cards.Clear();
                preview.Skills.Clear();
                preview.SocketEffects.Clear();
            }
            inst.StartSlot = origSlot;
        }
        else if (inst.AuraAdd.Count > 0 || inst.AuraMult.Count > 0 || inst.AuraAdditiveMult.Count > 0
            || inst.EnchantmentAuraAdd.Count > 0 || inst.EnchantmentAuraMult.Count > 0 || inst.EnchantmentAuraAdditiveMult.Count > 0)
        {
            inst.AuraAdd.Clear();
            inst.AuraMult.Clear();
            inst.AuraAdditiveMult.Clear();
            inst.EnchantmentAuraAdd.Clear();
            inst.EnchantmentAuraMult.Clear();
            inst.EnchantmentAuraAdditiveMult.Clear();
        }

        if (entry.Type == ECardType.Item)
            entry.Size = ParseSize(inst.EffectiveSize.ToString());

        // Wave 4A #6：统一复用 CardInstance.EnumeratePresentAttributeKeys()，完整覆盖附魔独立隔离层与限时层，
        // 根治货架附魔物品（如 Fiery/Toxic/Shielded/Restorative/Obsidian 等）衍生属性显示 0、买进手牌才正常的分裂问题
        foreach (string k in inst.EnumeratePresentAttributeKeys())
        {
            if (k.Equals("Value", StringComparison.OrdinalIgnoreCase)) continue;
            if (!Enum.TryParse<ECardAttributeType>(k, true, out var at)) continue;
            if (at is ECardAttributeType.BuyPrice or ECardAttributeType.SellPrice) continue;
            int val = at == ECardAttributeType.Flying
                ? Math.Max(inst.IsFlying ? 1 : 0, (int)Math.Round(inst.GetAttribute(k)))
                : (int)Math.Round(inst.GetAttribute(k));
            if (val != 0 || entry.Attributes.ContainsKey(at) || inst.BaseAttributes.ContainsKey(k) || inst.EnchantmentBaseAttributes.ContainsKey(k))
                entry.Attributes[at] = val;
        }
        if (inst.IsFlying)
            entry.Attributes[ECardAttributeType.Flying] = 1;

        var prices = _repo.GameMode.StandardPrices;
        var effectiveRules = ActiveRules ?? _run.CustomRules;
        if (entry.Type == ECardType.Item)
        {
            int buy = isFree ? 0 : RunState.ComputeCardBuyPrice(entry, inst, prices);
            entry.Attributes[ECardAttributeType.BuyPrice] = buy;
            entry.Attributes[ECardAttributeType.SellPrice] =
                RunState.ResolveAuthoritativeSellPrice(entry, inst, prices, effectiveRules, _run.ActiveHextechIds);
        }
        else if (entry.Type == ECardType.Skill)
        {
            entry.Attributes[ECardAttributeType.BuyPrice] = isFree ? 0 : RunState.ComputeCardBuyPrice(entry, inst, prices);
            entry.Attributes[ECardAttributeType.SellPrice] =
                RunState.ResolveAuthoritativeSellPrice(entry, inst, prices, effectiveRules, _run.ActiveHextechIds);
        }
        else
        {
            if (isFree)
            {
                entry.Attributes[ECardAttributeType.BuyPrice] = 0;
            }
            else
            {
                int customBuy = (int)Math.Round(inst.GetAttribute("BuyPrice"));
                if (customBuy > 0)
                    entry.Attributes[ECardAttributeType.BuyPrice] = customBuy;
            }
        }
    }

    public static RuleNode NormalizeSequentialSingleGroupQuery(RuleNode spawnContext)
    {
        if (spawnContext.Groups is not { Count: 1 } groups) return spawnContext;
        if (!string.Equals(spawnContext.SelectionMethod, "Sequential", StringComparison.OrdinalIgnoreCase))
            return spawnContext;
        var grp = groups[0];
        if (grp.Limit != null || spawnContext.Limit == null) return spawnContext;

        var clonedGroup = new RuleNode
        {
            Type = grp.Type,
            Filters = grp.Filters,
            SelectionMethod = grp.SelectionMethod,
            Limit = spawnContext.Limit,
            Prerequisites = grp.Prerequisites,
            RandomWeight = grp.RandomWeight,
            Behaviors = grp.Behaviors,
        };
        return new RuleNode
        {
            Type = spawnContext.Type,
            SelectionMethod = spawnContext.SelectionMethod,
            Limit = spawnContext.Limit,
            Behaviors = spawnContext.Behaviors,
            Groups = new List<RuleNode> { clonedGroup },
        };
    }

    internal const string FaraiEncounterId = "412fb3ec-88de-40b4-a475-10e583189d8a";
    internal const string FaraiIGotThisStepId = "c9f2c3e1-2fb1-4d7a-ae95-3a4c51b8a902";

    internal bool IsFaraiExplicitPackageOption(string? encounterOrStepTemplateId, BazaarCore.Models.CardTemplate instTpl)
        => (string.Equals(encounterOrStepTemplateId, FaraiEncounterId, StringComparison.OrdinalIgnoreCase)
            || string.Equals(encounterOrStepTemplateId, FaraiIGotThisStepId, StringComparison.OrdinalIgnoreCase))
        && string.Equals(instTpl.Type, "Item", StringComparison.OrdinalIgnoreCase)
        && (instTpl.InternalName?.Contains("Package", StringComparison.OrdinalIgnoreCase) == true)
        && _pool.IsAssetValid(instTpl.Id);

    private static bool IsSpecialConditionalGroup(RuleNode grp)
    {
        if (grp.Prerequisites is not { Count: > 0 } prereqs)
            return false;
        // 若仅包含 TPrerequisiteRun（如 Wishing Fountain 按天分支 Make a Wish 2/3）或“未拥有某卡”负面兜底，
        // 视为常规序列组，避免打乱官方选项顺序。
        bool onlyRunOrNegativeFallback = prereqs.All(p =>
            string.Equals(p.Type, "TPrerequisiteRun", StringComparison.Ordinal) ||
            (string.Equals(p.Type, "TPrerequisiteCardCount", StringComparison.Ordinal) &&
             string.Equals(p.Comparison, "Equal", StringComparison.Ordinal) &&
             (p.Amount ?? 0) == 0));
        return !onlyRunOrNegativeFallback;
    }

    private static RuleNode PrioritizeSequentialConditionalGroups(RuleNode spawnContext, RuleExecutionContext ctx)
    {
        if (!string.Equals(spawnContext.SelectionMethod, "Sequential", StringComparison.OrdinalIgnoreCase) ||
            spawnContext.Groups is not { Count: > 1 } groups)
        {
            return spawnContext;
        }

        // V13.1 问题 #6 根治：
        // 1. 先按原始声明顺序筛出所有命中前置条件的分组；
        // 2. 若命中分组数 <= totalLimit，严格按原始顺序全部保留（不重排、不丢失、不倒序）；
        // 3. 若命中分组数 > totalLimit（例如 Tiny Furry Creature 同持 3~5 种标签命中 5~7 组，而 Limit=4），
        //    优先保底全部无条件/常规基础组（如 Pet It / Scare It），再用剩余名额按原序补满条件解锁组，
        //    绝不再允许条件组把无条件基础必出选项挤出 Limit 导致丢失！
        var eligible = new List<RuleNode>(groups.Count);
        foreach (var grp in groups)
        {
            if (ValueAndConditionEvaluator.EvaluatePrerequisites(grp.Prerequisites, ctx))
                eligible.Add(grp);
        }

        if (eligible.Count == 0)
            return spawnContext;

        int totalLimit = (int)Math.Round(ValueAndConditionEvaluator.EvaluateValue(spawnContext.Limit, ctx, eligible.Count));
        if (totalLimit <= 0) totalLimit = eligible.Count;

        if (eligible.Count <= totalLimit)
        {
            return new RuleNode
            {
                Type = spawnContext.Type,
                SelectionMethod = spawnContext.SelectionMethod,
                Limit = spawnContext.Limit,
                Behaviors = spawnContext.Behaviors,
                Groups = eligible,
            };
        }

        var baseGroups = new List<RuleNode>();
        var conditionalGroups = new List<RuleNode>();
        foreach (var grp in eligible)
        {
            if (IsSpecialConditionalGroup(grp))
                conditionalGroups.Add(grp);
            else
                baseGroups.Add(grp);
        }

        var ordered = new List<RuleNode>(eligible.Count);
        ordered.AddRange(baseGroups);
        ordered.AddRange(conditionalGroups);

        return new RuleNode
        {
            Type = spawnContext.Type,
            SelectionMethod = spawnContext.SelectionMethod,
            Limit = spawnContext.Limit,
            Behaviors = spawnContext.Behaviors,
            Groups = ordered,
        };
    }

    private static readonly JsonSerializerOptions RequirementJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>P2-06：统一展平单对象与数组（CombinedSelectionRequirements）两种形式的 SelectionRequirements 条目列表。</summary>
    internal static IEnumerable<RuleNode> EnumerateSelectionRequirementNodes(
        CardPool.CardTemplate? poolTpl,
        BazaarCore.Models.CardTemplate? coreTpl)
    {
        bool yieldedFromCore = false;
        if (coreTpl?.SelectionRequirements != null)
        {
            if (coreTpl.SelectionRequirements.CombinedSelectionRequirements is { Count: > 0 } combined)
            {
                foreach (var item in combined)
                {
                    if (item != null)
                    {
                        yieldedFromCore = true;
                        yield return item;
                    }
                }
            }
            else
            {
                yieldedFromCore = true;
                yield return coreTpl.SelectionRequirements;
            }
        }

        if (!yieldedFromCore && poolTpl?.SelectionRequirements is { Count: > 0 })
        {
            foreach (var req in poolTpl.SelectionRequirements)
            {
                if (req != null)
                    yield return req;
            }
        }
    }

    /// <summary>P2-06：从 TSelectionRequirement.ExtensionData["Consumes"] 解析官方 TTargetCardBase 消耗目标。</summary>
    internal static RuleNode? TryExtractConsumesTarget(RuleNode? req)
    {
        if (req?.ExtensionData == null) return null;
        if (!req.ExtensionData.TryGetValue("Consumes", out var el) || el.ValueKind != JsonValueKind.Object)
            return null;
        try
        {
            return el.Deserialize<RuleNode>(RequirementJsonOptions);
        }
        catch
        {
            return null;
        }
    }

    internal static bool EvaluateRequirementNode(RuleNode? req, RuleExecutionContext ctx)
    {
        if (req == null) return true;
        if (req.CombinedSelectionRequirements is { Count: > 0 } combined)
            return combined.All(item => EvaluateRequirementNode(item, ctx));
        if (string.Equals(req.Type, "TSelectionRequirement", StringComparison.Ordinal))
        {
            bool prereqsOk = req.Prerequisites == null || req.Prerequisites.All(p => EvaluateRequirementNode(p, ctx));
            if (!prereqsOk) return false;
            var consumesTarget = TryExtractConsumesTarget(req);
            if (consumesTarget != null)
            {
                var matched = TargetResolver.ResolveCards(consumesTarget, ctx);
                if (matched.Count == 0)
                    return false;
            }
            return true;
        }
        if (req.Type.StartsWith("TPrerequisite", StringComparison.Ordinal))
            return ValueAndConditionEvaluator.EvaluatePrerequisite(req, ctx);
        return ValueAndConditionEvaluator.EvaluateRunOrPlayerCondition(req, ctx);
    }

    internal static bool CheckChildOptionRunPrerequisites(
        CardPool.CardTemplate? poolTpl,
        BazaarCore.Models.CardTemplate? coreTpl,
        RuleExecutionContext ctx)
    {
        static bool PassesRunOnly(RuleNode? node, RuleExecutionContext runCtx)
        {
            if (node == null) return true;
            if (node.CombinedSelectionRequirements is { Count: > 0 } combined)
                return combined.All(item => PassesRunOnly(item, runCtx));
            if (string.Equals(node.Type, "TSelectionRequirement", StringComparison.Ordinal))
                return node.Prerequisites == null || node.Prerequisites.All(p => PassesRunOnly(p, runCtx));
            if (string.Equals(node.Type, "TPrerequisiteRun", StringComparison.Ordinal))
                return ValueAndConditionEvaluator.EvaluatePrerequisite(node, runCtx);
            return true;
        }

        foreach (var req in EnumerateSelectionRequirementNodes(poolTpl, coreTpl))
        {
            if (!PassesRunOnly(req, ctx))
                return false;
        }
        return true;
    }

    private static bool HasEligibleRunPrerequisitesInSpawnGroups(
        RuleNode? spawnContext,
        RuleExecutionContext ctx)
    {
        if (spawnContext?.Groups is not { Count: > 0 } groups)
            return true;

        bool sawAnyRunPrereq = false;
        foreach (var grp in groups)
        {
            var runPrereqs = grp.Prerequisites?
                .Where(p => string.Equals(p.Type, "TPrerequisiteRun", StringComparison.Ordinal))
                .ToList();
            if (runPrereqs == null || runPrereqs.Count == 0)
                return true;

            sawAnyRunPrereq = true;
            if (runPrereqs.All(p => ValueAndConditionEvaluator.EvaluatePrerequisite(p, ctx)))
                return true;
        }
        return !sawAnyRunPrereq;
    }

    internal static bool HasEncounterRuntimePrerequisites(
        CardPool.CardTemplate? poolTpl,
        BazaarCore.Models.CardTemplate? coreTpl)
    {
        if (coreTpl?.SelectionRequirements != null) return true;
        if (poolTpl?.SelectionRequirements is { Count: > 0 }) return true;
        var spawnContext = coreTpl?.SelectionContext?.SpawnContext ?? poolTpl?.SelectionContext?.SpawnContext;
        if (spawnContext?.Groups is { Count: > 0 } groups)
        {
            for (int i = 0; i < groups.Count; i++)
            {
                var prereqs = groups[i].Prerequisites;
                if (prereqs is { Count: > 0 })
                {
                    for (int j = 0; j < prereqs.Count; j++)
                    {
                        if (string.Equals(prereqs[j].Type, "TPrerequisiteRun", StringComparison.Ordinal))
                            return true;
                    }
                }
            }
        }
        return false;
    }

    internal bool CheckEncounterRequirements(
        CardPool.CardTemplate? poolTpl,
        BazaarCore.Models.CardTemplate? coreTpl,
        RuleExecutionContext ctx)
    {
        foreach (var req in EnumerateSelectionRequirementNodes(poolTpl, coreTpl))
        {
            if (!EvaluateRequirementNode(req, ctx))
                return false;
        }

        var spawnContext = coreTpl?.SelectionContext?.SpawnContext ?? poolTpl?.SelectionContext?.SpawnContext;
        if (!HasEligibleRunPrerequisitesInSpawnGroups(spawnContext, ctx))
            return false;

        return true;
    }

    /// <summary>
    /// 轻量构建包含玩家当前 Hand/Stash 物品的查询 PlayerState（当调用方未传入完整 playerState 时供基座 SelectionCriteria 校验复用）。
    /// </summary>
    private PlayerState? BuildOwnedItemsCheckPlayerFromRun(string hero, int day)
    {
        bool hasAnyOwnedItem = false;
        foreach (var c in _run.Cards.Values)
        {
            if (c.Owner == ECombatantId.Player && c.Type == ECardType.Item)
            {
                hasAnyOwnedItem = true;
                break;
            }
        }
        if (!hasAnyOwnedItem)
            return null;

        var ps = BuildDummyQueryPlayer(hero, day);
        foreach (var c in _run.Cards.Values)
        {
            if (c.Owner != ECombatantId.Player || c.Type != ECardType.Item)
                continue;
            var ci = c.CoreCard;
            if (ci == null)
            {
                var tpl = _repo.GetCard(RunState.ResolveCoreTemplateId(c));
                if (tpl == null) continue;
                ci = new CardInstance(tpl, ToCoreTier(c.Tier), c.Enchantment?.ToString(), c.InstanceId);
                EnchantmentConvergenceHub.RestoreCoreEnchantmentsFromEntry(ci, c);
            }
            if (c.Section == EInventorySection.Stash)
                ps.Stash.Cards.Add(ci);
            else
                ps.Hand.Cards.Add(ci);
        }
        return ps;
    }

    /// <summary>
    /// 机制层校验玩家是否至少持有 1 件满足基座 <c>SelectionCriteria</c>（以及升阶基座 <c>CanUpgrade()</c>）的物品，
    /// 避免在全身无青铜物时刷出 B1&amp;B2、全身无青铜/白银物时刷出 Sterling、或全身已满阶钻石时刷出无用升阶基座。
    /// </summary>
    public bool HasEligibleOwnedItemForPedestal(
        CardPool.CardTemplate? poolTpl,
        BazaarCore.Models.CardTemplate? coreTpl,
        PlayerState player,
        int day,
        int hour,
        Random rng)
    {
        var criteria = coreTpl?.SelectionCriteria ?? poolTpl?.SelectionCriteria;
        var behavior = coreTpl?.Behavior ?? poolTpl?.Behavior;
        if (criteria == null && behavior == null)
            return true;

        bool isUpgradePedestal = string.Equals(behavior?.Type, "TPedestalBehaviorUpgrade", StringComparison.OrdinalIgnoreCase);
        bool isFixedEnchantPedestal = string.Equals(behavior?.Type, "TPedestalBehaviorEnchant", StringComparison.OrdinalIgnoreCase);
        bool isRandomEnchantPedestal = string.Equals(behavior?.Type, "TPedestalBehaviorEnchantRandom", StringComparison.OrdinalIgnoreCase);
        string? fixedPedestalEnch = isFixedEnchantPedestal ? behavior?.Enchantment : null;
        var randomWeightedEnchs = isRandomEnchantPedestal ? behavior?.GetWeightedEnchantments() : null;

        var checkCtx = new RuleExecutionContext(_repo, RuleScope.OutOfCombat, player, player, rng)
        {
            CurrentDay = day,
            CurrentHour = hour,
            CurrentEncounterId = poolTpl?.Id ?? coreTpl?.Id,
            PlayMode = _run.PlayMode.ToString(),
            SelfCard = coreTpl != null ? new CardInstance(coreTpl) : null,
        };

        bool HasAnyAvailablePedestalEnchantment(CardInstance item)
        {
            var tpl = item.Template;
            bool allowArbitrary = GameDataRepository.IsSyntheticTestTemplate(tpl) || tpl.IsCustomModCard;

            if (isFixedEnchantPedestal && !string.IsNullOrWhiteSpace(fixedPedestalEnch))
            {
                if (item.HasEnchantment(fixedPedestalEnch))
                    return false;
                if (!allowArbitrary && (tpl.Enchantments == null || !tpl.Enchantments.Keys.Any(k => string.Equals(k, fixedPedestalEnch, StringComparison.OrdinalIgnoreCase))))
                    return false;
                return true;
            }

            if (isRandomEnchantPedestal)
            {
                int effectiveMaxSlots = Math.Max(player.MaxEnchantmentSlots, GetEffectiveMaxEnchantmentSlots(item));
                IEnumerable<string> pool;
                if (randomWeightedEnchs is { Count: > 0 })
                {
                    var weightedNames = randomWeightedEnchs.Select(w => w.Enchantment);
                    // BUG-2VQG：多附魔模式下与 RunEngine.TryPickPedestalEnchantment 完全对齐——
                    // 12 项随机加权池满后允许回退至模板全量合法附魔（含第 13 项 Golden），全 13 项集齐后再拦截空转祭坛。
                    if (effectiveMaxSlots > 1)
                    {
                        IEnumerable<string> fallbackPool = tpl.Enchantments is { Count: > 0 }
                            ? tpl.Enchantments.Keys
                            : (allowArbitrary ? EnchantmentNames.All : Enumerable.Empty<string>());
                        pool = weightedNames.Concat(fallbackPool);
                    }
                    else
                    {
                        pool = weightedNames;
                    }
                }
                else if (tpl.Enchantments is { Count: > 0 })
                {
                    pool = tpl.Enchantments.Keys;
                }
                else if (allowArbitrary)
                {
                    pool = EnchantmentNames.All;
                }
                else
                {
                    return false;
                }

                foreach (var cand in pool)
                {
                    if (string.IsNullOrWhiteSpace(cand) || string.Equals(cand, "Tiny", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (!Enum.TryParse<EEnchantmentType>(cand, ignoreCase: true, out var parsed) || parsed == EEnchantmentType.Tiny)
                        continue;
                    if (!allowArbitrary && (tpl.Enchantments == null || !tpl.Enchantments.Keys.Any(k => string.Equals(k, cand, StringComparison.OrdinalIgnoreCase))))
                        continue;
                    if (!item.HasEnchantment(cand))
                        return true;
                }
                return false;
            }

            return true;
        }

        bool MatchList(IReadOnlyList<CardInstance> list)
        {
            for (int i = 0; i < list.Count; i++)
            {
                var item = list[i];
                if (item == null || item.IsDestroyed) continue;
                if (isUpgradePedestal && !item.CanUpgrade()) continue;
                if ((isFixedEnchantPedestal || isRandomEnchantPedestal) && !HasAnyAvailablePedestalEnchantment(item)) continue;
                if (criteria == null || ValueAndConditionEvaluator.EvaluateCardCondition(criteria, item, player, checkCtx))
                    return true;
            }
            return false;
        }

        return MatchList(player.Hand.Cards) || MatchList(player.Stash.Cards);
    }

    private static readonly System.Text.RegularExpressions.Regex ExplicitDayTagMaxRegex = new(
        @"\(Day\s+(\d+)(?:(?:\s*-\s*|\s+to\s+)(\d+)|(\+))?\)",
        System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>
    /// 判定遭遇模板在指定天数是否已超出官方封闭截止天（MaxDay / AllowedDays 最大天 / 显式 (Day X-Y) 上限 / 过期右槽青铜白银变体）。
    /// 仅拦截“已过期前期遭遇”（如 Day 6+ 的 B1&amp;B2、Day 9+ 的 Sterling、Day 6+ 的 Curio/Silvia/Lost Crate/Travel Agent），
    /// 不拦截高阶前瞻遭遇（保留 Mysterious Portal 等前期窥探高阶遭遇的官方特性）。
    /// </summary>
    public static bool IsExpiredByOfficialMaxDay(CardPool.CardTemplate? tpl, int day)
    {
        if (tpl == null || day < 1) return false;
        if (tpl.ModMaxDay.HasValue)
            return day > tpl.ModMaxDay.Value;

        if (!string.IsNullOrWhiteSpace(tpl.InternalName) &&
            tpl.InternalName.Contains("(Day ", StringComparison.OrdinalIgnoreCase))
        {
            var m = ExplicitDayTagMaxRegex.Match(tpl.InternalName);
            if (m.Success)
            {
                int tagMin = int.Parse(m.Groups[1].Value);
                int tagMax = m.Groups[2].Success
                    ? int.Parse(m.Groups[2].Value)
                    : (m.Groups[3].Success || tagMin >= 10 ? int.MaxValue : tagMin);
                if (day > tagMax)
                    return true;
            }
        }

        if (OfficialEncounterSchedule.TryGetRule(tpl, out var rule) && rule != null)
        {
            if (day > rule.MaxDay)
                return true;
            if (rule.AllowedDays is { Length: > 0 } && day > rule.AllowedDays.Max())
                return true;
            if (rule.Slot == EOfficialEncounterSlot.RightFreeItem &&
                OfficialEncounterSchedule.TryExtractTierSuffix(tpl.InternalName, out string tierSuffix) &&
                !OfficialEncounterSchedule.IsRightFreeTierAllowedOnDay(rule.NormalizedKey, tierSuffix, day) &&
                (tierSuffix.Equals("Bronze", StringComparison.OrdinalIgnoreCase) ||
                 tierSuffix.Equals("Silver", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Layer 2 统一动态遭遇校验中枢（供 ShopEngine.DealEncounterShelf、EncounterStepEngine.TActionGameDealCards
    /// 与 EncounterStepEngine.ApplyDealtCardsToSelection 三处共享）：
    /// 拦截 ExclusionSet、开发/剧情/已淘汰卡，并对非显式 TSpawnFilterIdList 抽出的 EventEncounter / PedestalEncounter
    /// 强制执行官方 MaxDay 过期上限（彻底阻断 Day 10+ / 无尽模式偷跑 B1&amp;B2、Sterling、Curio、Silvia 等前期遭遇）
    /// 及基座持有物品资格预检（HasEligibleOwnedItemForPedestal）。
    /// </summary>
    public bool IsAllowedInDynamicEncounterSpawn(
        CardPool.CardTemplate? poolTpl,
        BazaarCore.Models.CardTemplate coreTpl,
        RuleNode? spawnContext,
        int day,
        int hour,
        PlayerState? player,
        Random rng)
    {
        if (_run.ExclusionSet.Contains(coreTpl.Id)) return false;
        if (poolTpl != null && CardPool.IsExcludedDevOrStoryTemplate(poolTpl)) return false;
        if (coreTpl.InternalName is string evName &&
            (evName.Contains("DEFUNCT", StringComparison.OrdinalIgnoreCase) ||
             evName.Contains("Tutorial", StringComparison.OrdinalIgnoreCase) ||
             evName.Contains("[DEBUG]", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        bool isExplicitId = HasExplicitIdListFor(spawnContext, coreTpl.Id);
        if (!isExplicitId)
        {
            if (IsNextDayOpeningManagedEncounter(coreTpl.Id))
                return false;

            if (CardPool.IsExcludedFromDynamicEncounterPool(coreTpl.Id, coreTpl.InternalName, poolTpl))
                return false;

            if (poolTpl != null && IsExpiredByOfficialMaxDay(poolTpl, day))
                return false;

            if (string.Equals(coreTpl.Type, "PedestalEncounter", StringComparison.OrdinalIgnoreCase))
            {
                if (day < 10 && CardPool.NonHourlyMilestoneEnchantPedestalIds.Contains(coreTpl.Id))
                    return false;
                var checkPlayer = player ?? BuildOwnedItemsCheckPlayerFromRun(_run.Hero.ToString(), day);
                if (checkPlayer != null &&
                    (checkPlayer.Hand.Cards.Count > 0 || checkPlayer.Stash.Cards.Count > 0) &&
                    !HasEligibleOwnedItemForPedestal(poolTpl, coreTpl, checkPlayer, day, hour, rng))
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>
    /// P0-16：校验事件遭遇是否具备可执行载荷（除 SpawnContext / NextEncounterOnSelection 外，
    /// 同步放行含 TTriggerOnCardSelected 直效动作或 ExperienceAwardUponSelection &gt; 0 的 10 张直效/纯 XP 卡）。
    /// </summary>
    public bool HasPlayableEncounterPayload(CardPool.CardTemplate tpl)
    {
        if (tpl.SelectionContext?.SpawnContext != null) return true;
        if (tpl.NextEncounterOnSelection is { Count: > 0 }) return true;
        if (tpl.ExperienceAwardUponSelection > 0) return true;
        var core = _repo.GetCard(tpl.Id);
        if (core == null) return false;
        if (core.SelectionContext?.SpawnContext != null) return true;
        if (core.NextEncounterOnSelection is { Count: > 0 }) return true;
        if ((core.ExperienceAwardUponSelection ?? 0) > 0) return true;
        return core.Abilities.Values.Any(a =>
            a.Trigger != null &&
            string.Equals(a.Trigger.Type, "TTriggerOnCardSelected", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>计算单张候选卡在货架上占用的格子宽度（Small/Tiny=1, Medium=2, Large=3）。</summary>
    public static int GetShelfSlotWidth(CardInstance inst)
    {
        if (inst == null) return 2;
        if (string.Equals(inst.Template.Type, "Item", StringComparison.OrdinalIgnoreCase))
            return Math.Clamp(inst.SlotWidth, 1, 3);
        return Math.Clamp((int)ParseSize(inst.Template.Size), 1, 3);
    }

    /// <summary>计算单张候选 CardEntry 在货架上占用的格子宽度（Small/Tiny=1, Medium=2, Large=3）。</summary>
    public static int GetShelfSlotWidth(RunState.CardEntry entry)
    {
        if (entry == null) return 2;
        if (entry.CoreCard != null && entry.Type == ECardType.Item)
            return Math.Clamp(entry.CoreCard.SlotWidth, 1, 3);
        return Math.Clamp((int)entry.Size, 1, 3);
    }

    /// <summary>检查 SpawnContext 是否显式声明允许同模板重复生成（如三战利品事件）。</summary>
    public static bool HasAllowDuplicatesBehavior(RuleNode? spawnContext)
        => spawnContext?.Behaviors != null &&
           spawnContext.Behaviors.Any(b =>
               string.Equals(b.Type, "TSpawnBehaviorAllowDuplicates", StringComparison.OrdinalIgnoreCase) &&
               (b.AllowDuplicates ?? true));

    /// <summary>检查 SpawnContext 是否显式允许刷新出玩家已拥有的同模板卡牌。</summary>
    public static bool HasAllowPlayerDuplicatesBehavior(RuleNode? spawnContext)
        => spawnContext?.Behaviors != null &&
           spawnContext.Behaviors.Any(b =>
               string.Equals(b.Type, "TSpawnBehaviorAllowPlayerDuplicates", StringComparison.OrdinalIgnoreCase) &&
               (b.AllowPlayerDuplicates ?? true));

    /// <summary>判断模板在对应品阶下是否为显式 0 元物品/免费包裹（付费商店禁止上架）。</summary>
    public bool IsZeroBuyPriceOrFreePackage(CardPool.CardTemplate? poolTpl, BazaarCore.Models.CardTemplate? coreTpl, string? tier = null)
    {
        string effTier = !string.IsNullOrWhiteSpace(tier)
            ? tier!
            : (poolTpl?.StartingTier ?? coreTpl?.StartingTier ?? "Bronze");

        if (CardPool.HasExplicitZeroOrNegativeBuyPrice(poolTpl, effTier))
            return true;

        if (coreTpl?.Tiers != null)
        {
            if (coreTpl.Tiers.TryGetValue(effTier, out var td) &&
                td.Attributes != null &&
                td.Attributes.TryGetValue("BuyPrice", out double bp) &&
                bp <= 0)
            {
                return true;
            }
            if (!string.IsNullOrWhiteSpace(coreTpl.StartingTier) &&
                coreTpl.Tiers.TryGetValue(coreTpl.StartingTier, out var st) &&
                st.Attributes != null &&
                st.Attributes.TryGetValue("BuyPrice", out double sbp) &&
                sbp <= 0)
            {
                return true;
            }
        }

        bool isPackage = (poolTpl?.HiddenTags.Any(t => t.Equals("Package", StringComparison.OrdinalIgnoreCase)) ?? false)
                      || (poolTpl?.Tags.Any(t => t.Equals("Package", StringComparison.OrdinalIgnoreCase)) ?? false)
                      || (coreTpl?.HiddenTags.Any(t => t.Equals("Package", StringComparison.OrdinalIgnoreCase)) ?? false)
                      || (coreTpl?.Tags.Any(t => t.Equals("Package", StringComparison.OrdinalIgnoreCase)) ?? false);
        return isPackage && (poolTpl == null || CardPool.HasExplicitZeroOrNegativeBuyPrice(poolTpl, effTier));
    }

    private int GetMonsterHealthMax(CardPool.CardTemplate enc)
        => MonsterPool.GetMonsterHealthMax(enc, _repo);

    private static bool IsDevOrTestMonsterName(string? name)
        => MonsterPool.IsExcludedDevOrTestMonsterName(name);

    private bool IsNormalPlayableMonsterEncounter(CardPool.CardTemplate c)
        => MonsterPool.IsPlayableCombatEncounter(c, _pool, _repo, requireAlwaysSpawning: true);

    private List<CardPool.CardTemplate> RollDayMatchedMonsters(
        int day,
        int count,
        ISet<string>? visitedTodayIds = null,
        ISet<string>? bannedIds = null,
        Random? rngOverride = null)
        => OfficialDaySchedule.SelectDayMonsters(
            day, count, _pool, _repo, rngOverride ?? Rng.Main, visitedTodayIds, bannedIds,
            isEndlessMode: _run.CustomRules.IsEndlessEnabled);

    private int GetEffectiveTemplateSlotWidth(CardPool.CardTemplate tpl)
    {
        if (_run.MetadataOverrides != null && _run.MetadataOverrides.HasAnyOverride)
            return _run.MetadataOverrides.ResolveEffectiveSlotWidth(tpl.Id, tpl.Size);
        return Math.Clamp((int)ParseSize(tpl.Size), 1, 3);
    }

    private sealed class MerchantFallbackConstraints
    {
        public static readonly MerchantFallbackConstraints Empty = new(null, null, null, null);

        public HashSet<string>? AllowedSizes { get; }
        public HashSet<string>? AllowedTags { get; }
        public HashSet<string>? AllowedHiddenTags { get; }
        private readonly RunMetadataOverrides? _metadataOverrides;

        public bool HasSizeConstraint => AllowedSizes is { Count: > 0 };
        public bool HasTagConstraint => AllowedTags is { Count: > 0 } || AllowedHiddenTags is { Count: > 0 };
        public bool HasAnyConstraint => HasSizeConstraint || HasTagConstraint;

        public MerchantFallbackConstraints(
            HashSet<string>? allowedSizes,
            HashSet<string>? allowedTags,
            HashSet<string>? allowedHiddenTags,
            RunMetadataOverrides? metadataOverrides = null)
        {
            AllowedSizes = allowedSizes is { Count: > 0 } ? allowedSizes : null;
            AllowedTags = allowedTags is { Count: > 0 } ? allowedTags : null;
            AllowedHiddenTags = allowedHiddenTags is { Count: > 0 } ? allowedHiddenTags : null;
            _metadataOverrides = metadataOverrides;
        }

        public bool MatchesSize(CardPool.CardTemplate tpl)
        {
            if (AllowedSizes == null) return true;
            string effectiveSize = _metadataOverrides != null
                ? _metadataOverrides.ResolveEffectiveSizeForShopConstraint(tpl.Id, tpl.Size)
                : tpl.Size;
            return AllowedSizes.Contains(effectiveSize);
        }

        public bool MatchesTags(CardPool.CardTemplate tpl)
        {
            if (!HasTagConstraint) return true;
            var effectiveTags = _metadataOverrides != null
                ? _metadataOverrides.ResolveEffectiveTags(tpl.Id, tpl.Tags)
                : tpl.Tags;
            if (AllowedTags != null && effectiveTags.Any(t => AllowedTags.Contains(t)))
                return true;
            if (AllowedHiddenTags != null && tpl.HiddenTags.Any(ht => AllowedHiddenTags.Contains(ht)))
                return true;
            return false;
        }

        public bool MatchesAll(CardPool.CardTemplate tpl)
            => MatchesSize(tpl) && MatchesTags(tpl);
    }

    private static MerchantFallbackConstraints ExtractMerchantFallbackConstraints(
        RuleNode? spawnContext,
        RuleExecutionContext ctx,
        RunMetadataOverrides? metadataOverrides = null)
    {
        if (spawnContext?.Groups is not { Count: > 0 } allGroups)
            return MerchantFallbackConstraints.Empty;

        var eligibleGroups = allGroups
            .Where(g => g.Prerequisites == null || ValueAndConditionEvaluator.EvaluatePrerequisites(g.Prerequisites, ctx))
            .ToList();
        var targetGroups = eligibleGroups.Count > 0 ? eligibleGroups : allGroups;

        var groupSizesList = new List<HashSet<string>?>();
        var groupTagsList = new List<HashSet<string>?>();
        var groupHiddenTagsList = new List<HashSet<string>?>();

        foreach (var grp in targetGroups)
        {
            if (grp.Filters == null) continue;
            foreach (var f in grp.Filters)
            {
                if (!string.Equals(f.Type, "TSpawnFilterQuery", StringComparison.OrdinalIgnoreCase))
                    continue;
                var rootCons = f.GetSingleConstraint(GameDatabaseLoader.JsonOptions);
                if (rootCons == null) continue;

                var posSizes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var negSizes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var posTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var posHiddenTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                bool hasItemType = false;

                void WalkConstraint(RuleNode? node, bool inverted)
                {
                    if (node == null) return;
                    bool curInv = inverted ^ (node.IsNot == true);
                    switch (node.Type)
                    {
                        case "ConstraintCardType":
                            if (!curInv && node.Types != null && node.Types.Contains("Item", StringComparer.OrdinalIgnoreCase))
                                hasItemType = true;
                            break;
                        case "ConstraintSize":
                            if (node.Sizes != null)
                            {
                                foreach (var sz in node.Sizes)
                                {
                                    if (string.IsNullOrWhiteSpace(sz)) continue;
                                    if (curInv) negSizes.Add(sz);
                                    else posSizes.Add(sz);
                                }
                            }
                            break;
                        case "ConstraintTag":
                            if (!curInv && node.Tags != null)
                            {
                                foreach (var tg in node.Tags)
                                {
                                    if (!string.IsNullOrWhiteSpace(tg)) posTags.Add(tg);
                                }
                            }
                            break;
                        case "ConstraintHiddenTag":
                            if (!curInv && node.HiddenTags != null)
                            {
                                foreach (var ht in node.HiddenTags)
                                {
                                    if (!string.IsNullOrWhiteSpace(ht)) posHiddenTags.Add(ht);
                                }
                            }
                            break;
                        case "ConstraintAnd":
                        case "ConstraintOr":
                            foreach (var child in node.GetConstraintList(GameDatabaseLoader.JsonOptions))
                                WalkConstraint(child, curInv);
                            break;
                    }
                }

                WalkConstraint(rootCons, inverted: false);
                if (!hasItemType)
                    continue;

                HashSet<string>? effSizes = null;
                if (posSizes.Count > 0)
                {
                    effSizes = posSizes;
                }
                else if (negSizes.Count > 0)
                {
                    effSizes = new HashSet<string>(new[] { "Small", "Medium", "Large" }, StringComparer.OrdinalIgnoreCase);
                    effSizes.ExceptWith(negSizes);
                }

                groupSizesList.Add(effSizes);
                groupTagsList.Add(posTags.Count > 0 ? posTags : null);
                groupHiddenTagsList.Add(posHiddenTags.Count > 0 ? posHiddenTags : null);
            }
        }

        if (groupSizesList.Count == 0)
            return MerchantFallbackConstraints.Empty;

        HashSet<string>? finalSizes = null;
        if (groupSizesList.All(s => s is { Count: > 0 }))
        {
            finalSizes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in groupSizesList)
                finalSizes.UnionWith(s!);
        }

        HashSet<string>? finalTags = null;
        HashSet<string>? finalHiddenTags = null;
        bool everyGroupHasTagOrHiddenTag = true;
        for (int i = 0; i < groupTagsList.Count; i++)
        {
            if (groupTagsList[i] == null && groupHiddenTagsList[i] == null)
            {
                everyGroupHasTagOrHiddenTag = false;
                break;
            }
        }
        if (everyGroupHasTagOrHiddenTag)
        {
            foreach (var t in groupTagsList)
            {
                if (t == null) continue;
                finalTags ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                finalTags.UnionWith(t);
            }
            foreach (var ht in groupHiddenTagsList)
            {
                if (ht == null) continue;
                finalHiddenTags ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                finalHiddenTags.UnionWith(ht);
            }
        }

        return new MerchantFallbackConstraints(finalSizes, finalTags, finalHiddenTags, metadataOverrides);
    }

    public enum MerchantGoodsKind
    {
        None,
        Item,
        Skill,
        EventOrStep,
    }

    /// <summary>
    /// Bug 7 根治：基于遭遇模板的 SpawnContext 正向卡种约束与 TSpawnFilterIdList 真实目标类型，
    /// 严格区分物品商人（Item）、技能商人（Skill）与事件/步骤遭遇（EventOrStep），
    /// 避免 CrossHeroChaos / ExtraShopSlots / 空货架兜底误把物品塞进技能商人（如 Nufu）或事件步骤遭遇（如 Advanced Training / Financial District）。
    /// </summary>
    public MerchantGoodsKind ResolveMerchantGoodsKind(
        CardPool.CardTemplate? poolTpl,
        BazaarCore.Models.CardTemplate? coreTpl,
        RuleNode? spawnContext,
        bool isMerchant)
    {
        if (spawnContext != null)
        {
            if (string.Equals(spawnContext.Type, "TSpawnContextMirror", StringComparison.OrdinalIgnoreCase))
                return MerchantGoodsKind.Item;

            bool hasItem = false;
            bool hasSkill = false;
            bool hasEventOrStep = false;
            if (spawnContext.Groups is { Count: > 0 } groups)
            {
                foreach (var grp in groups)
                {
                    if (grp.Filters == null) continue;
                    foreach (var f in grp.Filters)
                    {
                        if (string.Equals(f.Type, "TSpawnFilterQuery", StringComparison.OrdinalIgnoreCase) &&
                            f.RawConstraintsElement.HasValue)
                        {
                            var el = f.RawConstraintsElement.Value;
                            if (CardArchetypeIndex.HasPositiveCardTypeConstraint(el, "Item"))
                                hasItem = true;
                            if (CardArchetypeIndex.HasPositiveCardTypeConstraint(el, "Skill"))
                                hasSkill = true;
                            if (CardArchetypeIndex.HasPositiveCardTypeConstraint(el, "EventEncounter") ||
                                CardArchetypeIndex.HasPositiveCardTypeConstraint(el, "EncounterStep") ||
                                CardArchetypeIndex.HasPositiveCardTypeConstraint(el, "PedestalEncounter") ||
                                CardArchetypeIndex.HasPositiveCardTypeConstraint(el, "CombatEncounter"))
                            {
                                hasEventOrStep = true;
                            }
                        }
                        else if (string.Equals(f.Type, "TSpawnFilterIdList", StringComparison.OrdinalIgnoreCase) &&
                                 f.Ids is { Count: > 0 })
                        {
                            foreach (string refId in f.Ids)
                            {
                                string? refType = _repo.GetCard(refId)?.Type ?? _pool.Get(refId)?.Type;
                                if (string.Equals(refType, "Item", StringComparison.OrdinalIgnoreCase))
                                    hasItem = true;
                                else if (string.Equals(refType, "Skill", StringComparison.OrdinalIgnoreCase))
                                    hasSkill = true;
                                else if (refType is "EventEncounter" or "EncounterStep" or "PedestalEncounter" or "CombatEncounter")
                                    hasEventOrStep = true;
                            }
                        }
                        else if (string.Equals(f.Type, "TSpawnFilterUpgrade", StringComparison.OrdinalIgnoreCase) &&
                                 !string.IsNullOrWhiteSpace(f.CardType))
                        {
                            if (string.Equals(f.CardType, "Item", StringComparison.OrdinalIgnoreCase))
                                hasItem = true;
                            else if (string.Equals(f.CardType, "Skill", StringComparison.OrdinalIgnoreCase))
                                hasSkill = true;
                        }
                    }
                }
            }

            if (hasSkill && !hasItem && !hasEventOrStep)
                return MerchantGoodsKind.Skill;
            if (hasItem && !hasSkill && !hasEventOrStep)
                return MerchantGoodsKind.Item;
            if (hasEventOrStep && !hasItem && !hasSkill)
                return MerchantGoodsKind.EventOrStep;
            if (hasItem || hasSkill || hasEventOrStep)
                return MerchantGoodsKind.None;
        }

        if (!isMerchant)
            return MerchantGoodsKind.None;

        string id = poolTpl?.Id ?? coreTpl?.Id ?? string.Empty;
        if (id.Equals(CardArchetypeIndex.NufuEncounterId, StringComparison.OrdinalIgnoreCase) ||
            id.Equals(CardArchetypeIndex.ZurphinsSafariEncounterId, StringComparison.OrdinalIgnoreCase))
        {
            return MerchantGoodsKind.Skill;
        }
        if (id.Equals(CardArchetypeIndex.AdvancedTrainingEncounterId, StringComparison.OrdinalIgnoreCase))
        {
            return MerchantGoodsKind.EventOrStep;
        }

        if ((poolTpl?.Tags.Any(t => t.Equals("Merchant", StringComparison.OrdinalIgnoreCase)) == true) ||
            (coreTpl?.Tags.Any(t => t.Equals("Merchant", StringComparison.OrdinalIgnoreCase)) == true))
        {
            return MerchantGoodsKind.Item;
        }

        return MerchantGoodsKind.None;
    }

    private bool IsMerchantEncounter(CardPool.CardTemplate? tpl, BazaarCore.Models.CardTemplate? coreTpl = null)
    {
        string id = tpl?.Id ?? coreTpl?.Id ?? string.Empty;
        coreTpl ??= tpl != null ? _repo.GetCard(tpl.Id) : null;
        string name = tpl?.InternalName ?? coreTpl?.InternalName ?? string.Empty;
        return CardArchetypeIndex.IsMerchantEncounterTemplate(id, name, tpl, coreTpl);
    }

    private CardPool.CardTemplate? PickRandomUnused(
        IReadOnlyList<CardPool.CardTemplate> list,
        HashSet<string> used,
        Func<string, ulong>? archetypeResolver = null,
        CustomRunRuleSet? rules = null,
        Random? rngOverride = null)
    {
        if (list.Count == 0) return null;
        var avail = list.Where(c => !used.Contains(c.Id)).ToList();
        if (avail.Count == 0) return null;

        var pick = SpawnQueryEngine.PickWeightedByArchetype(avail, c => c.Id, rngOverride ?? Rng.Main, archetypeResolver, rules)!;
        used.Add(pick.Id);
        return pick;
    }

    private PlayerState BuildDummyQueryPlayer(string hero, int day)
    {
        EnsureRunExclusionSetInitialized();
        int hpMax = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.HealthMax, GameDefaults.StartingHealth);
        int prestige = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Prestige, GameDefaults.StartingPrestige);
        int gold = _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Gold, GameDefaults.StartingGold);
        int maxEnchantmentSlots = GetEffectiveMaxEnchantmentSlots();
        // D2-P1-08 & Layer 1 唯一工厂收口：装齐 Hour/Day/Aura 全部 9 层修饰字典、ExclusionSet 与有效附魔槽上限
        var ps = PlayerStateFactory.CreateForQuery(
            run: _run,
            playerId: "query",
            displayName: "query",
            heroOverride: hero,
            initialHealthMax: hpMax,
            initialPrestige: prestige,
            initialGold: gold,
            dayOverride: day,
            hourOverride: (int)_run.Hour,
            levelOverride: _run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Level, 1),
            customRulesOverride: ActiveRules ?? _run.CustomRules,
            copyExclusionSet: true,
            applyLayeredPlayerState: true,
            unlockedSlotsMask: _run.UnlockedSlots,
            stashUnlockedMask: 1023);
        ps.MaxEnchantmentSlots = Math.Max(ps.MaxEnchantmentSlots, maxEnchantmentSlots);

        foreach (var c in _run.Cards.Values
            .Where(c => c.Owner == ECombatantId.Player && c.CoreCard != null)
            .OrderBy(c => c.Socket.HasValue ? (int)c.Socket.Value : int.MaxValue))
        {
            var copy = CloneCardForQuery(c.CoreCard!, c.Socket);
            if (copy.NonTinyEnchantmentCount > ps.MaxEnchantmentSlots)
                ps.MaxEnchantmentSlots = Math.Clamp(copy.NonTinyEnchantmentCount, 1, CardInstance.UnlimitedEnchantmentSlots);
            if (c.Type == ECardType.SocketEffect)
            {
                ps.SocketEffects.Add(copy);
            }
            else if (c.Type == ECardType.Skill)
            {
                ps.Skills.Add(copy);
            }
            else if (c.Section == EInventorySection.Stash)
            {
                int slot = c.Socket.HasValue ? (int)c.Socket.Value : 0;
                if (!ps.Stash.TryPlaceOrShift(copy, slot))
                    ps.Stash.TryAddAuto(copy);
            }
            else
            {
                int slot = c.Socket.HasValue ? (int)c.Socket.Value : 3;
                if (!ps.Hand.TryPlaceOrShift(copy, slot))
                    ps.Hand.TryAddAuto(copy);
            }
        }

        AuraEngine.RecalculateAuras(ps, null, RuleScope.OutOfCombat, day, (int)_run.Hour, _repo);
        return ps;
    }

    private static CardInstance CloneCardForQuery(CardInstance src, EContainerSocketId? socket)
    {
        var copy = src.CloneForCombat();
        copy.StartSlot = socket.HasValue ? (int)socket.Value : src.StartSlot;
        foreach (var (k, v) in src.HourAdd) copy.HourAdd[k] = v;
        foreach (var (k, v) in src.HourMult) copy.HourMult[k] = v;
        foreach (var (k, v) in src.DayAdd) copy.DayAdd[k] = v;
        foreach (var (k, v) in src.DayMult) copy.DayMult[k] = v;
        return copy;
    }

    private PlayerState? BuildMonsterLootPlayerState(BazaarServer.Data.MonsterTemplate? monster)
    {
        if (monster == null) return null;
        if (_repo.MonstersById.TryGetValue(monster.Id, out var coreMonster))
            return CombatSimulator.BuildMonsterPlayerState(_repo, coreMonster);

        var ps = PlayerStateFactory.CreateForMonster(
            playerId: "monster_" + monster.Id,
            displayName: monster.InternalName ?? "Monster",
            hero: "Common",
            initialHealthMax: Math.Max(10, monster.HealthMax),
            initialPrestige: monster.Prestige,
            initialGold: 0,
            unlockedHandSlots: 10,
            level: monster.Level);
        foreach (var it in monster.Items)
        {
            var tpl = _repo.GetCard(it.TemplateId);
            if (tpl == null) continue;
            var ci = new CardInstance(tpl, TierHelper.ParseTier(it.Tier ?? "Bronze"), it.EnchantmentType);
            if (it.Attributes != null)
            {
                foreach (var (ak, av) in it.Attributes)
                {
                    if (string.Equals(ak, "Tiny", StringComparison.OrdinalIgnoreCase))
                    {
                        if (av > 0)
                            ci.TryApplyEnchantmentUnified("Tiny", DurationTarget.Permanent, 1, preventOverride: false);
                    }
                    else
                    {
                        double baseVal = ResolveImplicitBaseAttribute(ci, ak);
                        double diff = av - baseVal;
                        if (Math.Abs(diff) > 1e-6)
                            ci.PermanentAdd[ak] = diff;
                    }
                }
            }
            ps.Hand.TryAddAuto(ci);
        }
        foreach (var sk in monster.Skills)
        {
            var tpl = _repo.GetCard(sk.TemplateId);
            if (tpl != null) ps.Skills.Add(new CardInstance(tpl, TierHelper.ParseTier(sk.Tier ?? "Bronze")));
        }
        foreach (var st in monster.StashItems)
        {
            var tpl = _repo.GetCard(st.TemplateId);
            if (tpl == null) continue;
            var ci = new CardInstance(tpl, TierHelper.ParseTier(st.Tier ?? "Bronze"), st.EnchantmentType);
            if (st.Attributes != null)
            {
                foreach (var (ak, av) in st.Attributes)
                {
                    if (string.Equals(ak, "Tiny", StringComparison.OrdinalIgnoreCase))
                    {
                        if (av > 0)
                            ci.TryApplyEnchantmentUnified("Tiny", DurationTarget.Permanent, 1, preventOverride: false);
                    }
                    else
                    {
                        double baseVal = ResolveImplicitBaseAttribute(ci, ak);
                        double diff = av - baseVal;
                        if (Math.Abs(diff) > 1e-6)
                            ci.PermanentAdd[ak] = diff;
                    }
                }
            }
            ps.Stash.TryAddAuto(ci);
        }
        return ps;
    }

    /// <summary>
    /// G-01 服务端侧（#28）：解析卡牌重建时的真实有效基数（对未在 Tiers 显式声明 Multicast 的主动冷却物品，隐含基数为 1 而非 0）。
    /// </summary>
    internal static double ResolveImplicitBaseAttribute(CardInstance ci, string attrKey)
    {
        if (ci.BaseAttributes.TryGetValue(attrKey, out double bv))
            return bv;
        if (attrKey.Equals("Multicast", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(ci.Template.Type, "Item", StringComparison.OrdinalIgnoreCase) &&
            ci.BaseAttributes.GetValueOrDefault("CooldownMax", 0) > 0)
        {
            return 1.0;
        }
        return 0.0;
    }

    public static ECardType ParseCardType(string? type) => type switch
    {
        "Skill" => ECardType.Skill,
        "CombatEncounter" => ECardType.CombatEncounter,
        "EncounterStep" => ECardType.EncounterStep,
        "EventEncounter" => ECardType.EventEncounter,
        "PedestalEncounter" => ECardType.PedestalEncounter,
        "PvpEncounter" => ECardType.PvpEncounter,
        "SocketEffect" => ECardType.SocketEffect,
        "PlayerEffect" => ECardType.PlayerEffect,
        _ => ECardType.Item,
    };

    private static readonly StandardPricesSettings DefaultStandardPrices = new();

    public static CardSize ToCoreSize(ECardSize s) => s switch
    {
        ECardSize.Small => CardSize.Small,
        ECardSize.Large => CardSize.Large,
        _ => CardSize.Medium,
    };

    /// <summary>P2-38：统一收口至 GameMode.StandardPrices 单一信源（缺省回退 StandardPricesSettings 官方默认表，消除双轨硬编码）。</summary>
    public static (int Buy, int Sell) PriceFor(ECardSize size, ETier tier, StandardPricesSettings? prices = null)
    {
        var effectivePrices = prices ?? DefaultStandardPrices;
        var coreSize = ToCoreSize(size);
        var coreTier = ToCoreTier(tier);
        return (effectivePrices.GetItemBuyPrice(coreSize, coreTier),
                effectivePrices.GetItemSellPrice(coreSize, coreTier));
    }

    public static ECardSize ParseSize(string s) => s switch
    {
        "Small" => ECardSize.Small,
        "Large" => ECardSize.Large,
        _ => ECardSize.Medium,
    };

    public static ETier ParseTier(string? s) => s switch
    {
        "Silver" => ETier.Silver,
        "Gold" => ETier.Gold,
        "Diamond" => ETier.Diamond,
        "Legendary" => ETier.Legendary,
        _ => ETier.Bronze,
    };

    public static CardTier ToCoreTier(ETier t) => t switch
    {
        ETier.Silver => CardTier.Silver,
        ETier.Gold => CardTier.Gold,
        ETier.Diamond => CardTier.Diamond,
        ETier.Legendary => CardTier.Legendary,
        _ => CardTier.Bronze,
    };

    private static readonly string[] DefaultTagBlindChoicePool =
    [
        "Weapon", "Tool", "Friend", "Aquatic", "Tech", "Food", "Property", "Vehicle", "Potion", "Relic"
    ];

    private static readonly Dictionary<string, string> TagDisplayZhMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Weapon"] = "武器",
        ["Tool"] = "工具",
        ["Friend"] = "伙伴",
        ["Aquatic"] = "水系",
        ["Tech"] = "科技",
        ["Food"] = "食物",
        ["Property"] = "地产",
        ["Vehicle"] = "载具",
        ["Potion"] = "药水",
        ["Relic"] = "遗物",
        ["Apparel"] = "服饰",
        ["Loot"] = "战利品",
        ["Ray"] = "射线",
        ["Core"] = "核心",
        ["Reagent"] = "试剂",
        ["Dinosaur"] = "恐龙",
        ["Dragon"] = "巨龙",
        ["Toy"] = "玩具",
        ["Drone"] = "无人机",
    };

    /// <summary>将英文流派标签转为简体中文玩家可读名称。</summary>
    public static string TranslateTagToZh(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return "未知";
        string clean = tag.Trim();
        return TagDisplayZhMap.TryGetValue(clean, out string? zh) ? zh : clean;
    }

    private string ResolveCardDisplayTitleZh(RunState.CardEntry? entry)
    {
        if (entry == null) return "未知物品";
        string tplId = RunState.ResolveCoreTemplateId(entry);
        var coreTpl = entry.CoreCard?.Template ?? _repo.GetCard(tplId);
        if (coreTpl != null && _repo.Localization != null)
        {
            string zh = _repo.Localization.GetLocalizedTitle(coreTpl);
            if (!string.IsNullOrWhiteSpace(zh)) return zh;
        }
        return coreTpl?.DisplayTitle ?? coreTpl?.InternalName ?? tplId;
    }

    /// <summary>V4 奇境商店发牌核心：处理盲盒标签筛选、跨界比例、历史版本预掷与高附魔概率。</summary>
    private void DealWonderlandRuleShopItems(
        EncounterShopRules shopRules,
        string hero,
        int day,
        List<RunState.CardEntry> dealtList,
        HashSet<string> usedTemplateIds,
        ref int usedWidth,
        IReadOnlyDictionary<string, CardTier>? ownedMaxTiers,
        double effectiveHighTierBonusPct,
        Random shelfRng,
        IReadOnlySet<string>? excludedIds)
    {
        int targetCount = 4;
        var allSpawnable = _pool.OfType("Item")
            .Where(t => _pool.IsPlayerSpawnable(t, allowGuidOnly: false)
                     && !usedTemplateIds.Contains(t.Id)
                     && (excludedIds == null || !excludedIds.Contains(t.Id)))
            .ToList();
        if (allSpawnable.Count == 0)
        {
            allSpawnable = _pool.OfType("Item")
                .Where(t => _pool.IsPlayerSpawnable(t, allowGuidOnly: false) && !usedTemplateIds.Contains(t.Id))
                .ToList();
        }

        // 1. 盲盒黑市标签筛选（优先命中 ActiveTagFilter，空池自动回退全池）
        List<CardPool.CardTemplate> candidatePool = allSpawnable;
        if (shopRules.BlindBoxCards && !string.IsNullOrWhiteSpace(_run.ActiveTagFilter))
        {
            string filterTag = _run.ActiveTagFilter.Trim();
            var tagMatched = allSpawnable
                .Where(t => t.Tags != null && t.Tags.Any(tg => string.Equals(tg, filterTag, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            if (tagMatched.Count > 0)
                candidatePool = tagMatched;
        }

        // 2. 档案馆怀旧集市优先挑具备历史版本的卡牌
        HashSet<string>? historicalTidSet = null;
        if (shopRules.PreRollHistoricalRevisions && HistoricalCatalog is { IsLoaded: true })
        {
            historicalTidSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var hEntries = HistoricalCatalog.GetEntries();
            for (int i = 0; i < hEntries.Count; i++)
            {
                if (hEntries[i].HasHistory && hEntries[i].VersionCount >= 2 && !string.IsNullOrWhiteSpace(hEntries[i].TemplateId))
                    historicalTidSet.Add(hEntries[i].TemplateId);
            }
            var histOnly = candidatePool.Where(t => historicalTidSet.Contains(t.Id)).ToList();
            if (histOnly.Count >= 3)
                candidatePool = histOnly;
        }

        var heroPool = candidatePool
            .Where(t => MatchesHeroOrCommon(t, hero))
            .ToList();
        var crossHeroPool = candidatePool
            .Where(t => !t.Heroes.Contains(hero, StringComparer.OrdinalIgnoreCase)
                     && t.Heroes.Any(h => HeroNames.PlayableHeroes.Contains(h, StringComparer.OrdinalIgnoreCase)))
            .ToList();

        int attempts = 0;
        int maxAttempts = Math.Max(40, candidatePool.Count * 2);
        bool mutatedHistoricalOverrides = false;
        while (dealtList.Count < targetCount && usedWidth < MaxShelfSlotWidth && attempts++ < maxAttempts)
        {
            bool wantCrossHero = shopRules.CrossHeroRatio > 0.0 && shelfRng.NextDouble() < Math.Clamp(shopRules.CrossHeroRatio, 0.0, 1.0);
            List<CardPool.CardTemplate> pickPool;
            if (wantCrossHero && crossHeroPool.Count > 0)
                pickPool = crossHeroPool;
            else if (heroPool.Count > 0)
                pickPool = heroPool;
            else
                pickPool = candidatePool;

            if (pickPool.Count == 0) break;

            int pickIdx = shelfRng.Next(pickPool.Count);
            var cand = pickPool[pickIdx];
            pickPool.RemoveAt(pickIdx);
            if (usedTemplateIds.Contains(cand.Id)) continue;

            var coreTpl = _repo.GetCard(cand.Id);
            string tierStr = _chances.Roll(shelfRng, Math.Max(15.0, effectiveHighTierBonusPct));
            var rolledTier = ClampTierForTemplate(cand, coreTpl, ParseTier(tierStr));
            if (IsBlockedByOwnedMaxTiers(cand.Id, ToCoreTier(rolledTier), ownedMaxTiers))
                continue;
            if (IsZeroBuyPriceOrFreePackage(cand, coreTpl, rolledTier.ToString()))
                continue;

            int slotWidth = GetEffectiveTemplateSlotWidth(cand);
            if (usedWidth + slotWidth > MaxShelfSlotWidth) continue;

            RunState.CardEntry entry;
            if (shopRules.PreRollHistoricalRevisions
                && HistoricalCatalog is { IsLoaded: true }
                && coreTpl != null
                && (historicalTidSet == null || historicalTidSet.Contains(cand.Id))
                && HistoricalChaosService.TryPickRandomHistoricalRevision(HistoricalCatalog, cand.Id, null, shelfRng, out string? revKey, out _)
                && !string.IsNullOrWhiteSpace(revKey)
                && HistoricalCatalog.TryBuildPatch(cand.Id, revKey!, out var histPatch)
                && histPatch != null)
            {
                var patchedTpl = histPatch.ApplyToTemplate(coreTpl, HistoricalCardCatalog.SyntheticModId);
                var clampedCoreTier = SpawnQueryEngine.ClampToSupportedTier(patchedTpl, ToCoreTier(rolledTier));
                var patchedInst = new CardInstance(patchedTpl, clampedCoreTier, enchantment: null, instanceId: NewId("itm"));
                entry = CreateEntryFromCoreInstance(patchedInst, isFree: false, explicitInstanceId: patchedInst.InstanceId);
                // 登记该模板的历史覆写态（若未被钉死或锚定），保证购入后与客户端视觉保持一致
                if (!_run.PinnedHistoricalTemplates.Contains(cand.Id))
                {
                    _run.CustomRules.HistoricalCardOverrides ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    _run.CustomRules.HistoricalCardOverrides[cand.Id] = revKey!;
                    mutatedHistoricalOverrides = true;
                }
            }
            else
            {
                entry = CreateItemCandidate(cand, rolledTier, isFree: false);
            }

            // 禁忌缝合工坊跨界黑市赋予更高随机附魔概率（35%）提升缝合素材质量
            if (shopRules.CrossHeroRatio > 0.0
                && !entry.Enchantment.HasValue
                && entry.CoreCard != null
                && shelfRng.NextDouble() < 0.35)
            {
                string? legalEnch = PickRandomLegalEnchantment(entry.CoreCard.Template, shelfRng, null);
                if (!string.IsNullOrWhiteSpace(legalEnch))
                {
                    ApplyOptionalEnchantment(entry, legalEnch);
                }
            }

            if (entry.Attributes.GetValueOrDefault(ECardAttributeType.BuyPrice, 0) <= 0)
                continue;

            usedTemplateIds.Add(cand.Id);
            dealtList.Add(entry);
            usedWidth += slotWidth;
        }

        if (mutatedHistoricalOverrides)
        {
            OnHistoricalOverridesMutated?.Invoke();
        }
    }

    /// <summary>V4 奇境折扣商店统一折价（例如四维背包 H2 7 折清仓 DiscountPct = 30）。</summary>
    private void ApplyUniformWonderlandShopDiscount(List<RunState.CardEntry> dealtList, int discountPct)
    {
        int clampedPct = Math.Clamp(discountPct, 1, 80);
        double mult = (100.0 - clampedPct) / 100.0;
        for (int i = 0; i < dealtList.Count; i++)
        {
            var entry = dealtList[i];
            if (entry.Type is not (ECardType.Item or ECardType.Skill)) continue;
            int origPrice = entry.Attributes.GetValueOrDefault(ECardAttributeType.BuyPrice, 0);
            if (origPrice <= 1) continue;
            int discounted = Math.Max(1, (int)Math.Round(origPrice * mult, MidpointRounding.AwayFromZero));
            if (discounted >= origPrice) continue;
            entry.Attributes[ECardAttributeType.BuyPrice] = discounted;
            if (entry.CoreCard != null)
            {
                entry.CoreCard.BaseAttributes["BuyPrice"] = discounted;
                entry.CoreCard.MarkAttributeDirty();
            }
            _run.ActiveShelfDiscounts[entry.InstanceId] = discounted;
            _run.ActiveShelfOriginalPrices[entry.InstanceId] = origPrice;
            _activeShelfDiscounts[entry.InstanceId] = new MerchantDiscountInfo(
                entry.InstanceId,
                RunState.ResolveCoreTemplateId(entry),
                origPrice,
                discounted,
                clampedPct,
                mult);
        }
    }

    /// <summary>
    /// V4 奇境动态步骤实时实例级预览生成器（TagBlindChoice / PreviewAndSwapThreeItems / VersionRerollRightmost / ExecuteSoulGraft）：
    /// 写入 <see cref="RunState.DynamicStepTextOverrides"/> 供 /api/mods/active-bindings 精准下发双端，零污染全局词典。
    /// </summary>
    public void PrepareDynamicWonderlandStepPreviews(
        CardTemplate? encounterCoreTpl,
        IReadOnlyList<RunState.CardEntry> dealtSteps,
        Random? rng = null)
    {
        if (dealtSteps == null || dealtSteps.Count == 0)
            return;

        string? encAction = encounterCoreTpl?.SpecialAction;
        bool hasTagBlind = string.Equals(encAction, "TagBlindChoice", StringComparison.OrdinalIgnoreCase)
            || dealtSteps.Any(s => string.Equals(_repo.GetCard(RunState.ResolveCoreTemplateId(s))?.SpecialAction, "TagBlindChoice", StringComparison.OrdinalIgnoreCase));
        bool hasSwapPreview = string.Equals(encAction, "PreviewAndSwapThreeItems", StringComparison.OrdinalIgnoreCase)
            || dealtSteps.Any(s => string.Equals(_repo.GetCard(RunState.ResolveCoreTemplateId(s))?.SpecialAction, "PreviewAndSwapThreeItems", StringComparison.OrdinalIgnoreCase));
        bool hasVersionReroll = string.Equals(encAction, "VersionRerollRightmost", StringComparison.OrdinalIgnoreCase)
            || dealtSteps.Any(s => string.Equals(_repo.GetCard(RunState.ResolveCoreTemplateId(s))?.SpecialAction, "VersionRerollRightmost", StringComparison.OrdinalIgnoreCase));
        bool hasSoulGraft = string.Equals(encAction, "ExecuteSoulGraft", StringComparison.OrdinalIgnoreCase)
            || dealtSteps.Any(s => string.Equals(_repo.GetCard(RunState.ResolveCoreTemplateId(s))?.SpecialAction, "ExecuteSoulGraft", StringComparison.OrdinalIgnoreCase));

        bool updatedAny = false;

        if (hasTagBlind)
        {
            IEnumerable<string> rawTagPool = encounterCoreTpl?.ShopRules?.FilterTagChoicePool is { Count: >= 3 } configuredPool
                ? configuredPool
                : DefaultTagBlindChoicePool;
            var tagPool = rawTagPool
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .Select(t => t.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var handTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in _run.Cards.Values)
            {
                if (c.Owner != ECombatantId.Player || c.Type != ECardType.Item || c.Section != EInventorySection.Hand)
                    continue;
                if (c.CoreCard != null)
                {
                    foreach (string tg in c.CoreCard.GetOfficialVisibleTags())
                        handTags.Add(tg);
                }
                else
                {
                    foreach (var tg in c.Tags)
                        handTags.Add(tg.ToString());
                }
            }

            var pickRng = new Random(HashCode.Combine(_run.RunId ?? string.Empty, _run.MasterSeed, _run.Day, "tag_blind_choice"));
            var chosenTags = new List<string>(3);
            var matchedHandTags = tagPool.Where(t => handTags.Contains(t)).ToList();
            if (matchedHandTags.Count > 0)
            {
                string guaranteed = matchedHandTags[pickRng.Next(matchedHandTags.Count)];
                chosenTags.Add(guaranteed);
            }
            var remainingPool = tagPool.Where(t => !chosenTags.Contains(t, StringComparer.OrdinalIgnoreCase)).ToList();
            while (chosenTags.Count < 3 && remainingPool.Count > 0)
            {
                int idx = pickRng.Next(remainingPool.Count);
                chosenTags.Add(remainingPool[idx]);
                remainingPool.RemoveAt(idx);
            }
            while (chosenTags.Count < 3)
                chosenTags.Add(DefaultTagBlindChoicePool[chosenTags.Count % DefaultTagBlindChoicePool.Length]);

            _run.PendingTagBlindChoices.Clear();
            _run.PendingTagBlindChoices.AddRange(chosenTags);

            int slotIdx = 0;
            foreach (var step in dealtSteps)
            {
                var stepTpl = _repo.GetCard(RunState.ResolveCoreTemplateId(step));
                if (!string.Equals(stepTpl?.SpecialAction, "TagBlindChoice", StringComparison.OrdinalIgnoreCase))
                    continue;
                string tag = chosenTags[Math.Clamp(slotIdx, 0, chosenTags.Count - 1)];
                string tagZh = TranslateTagToZh(tag);
                bool hitHand = handTags.Contains(tag);
                _run.DynamicStepTextOverrides[step.InstanceId] = new RunState.DynamicStepBindingOverride
                {
                    TitleZh = $"选择标签：{tagZh}",
                    TitleEn = $"Choose Tag: {tag}",
                    DescZh = hitHand
                        ? $"锁定「{tagZh}」流派标签（命中当前手牌体系）并直达黄雾盲盒黑市，货架全部刷出该标签物品！"
                        : $"锁定「{tagZh}」流派标签并直达黄雾盲盒黑市，货架全部刷出该标签物品！",
                };
                slotIdx++;
                updatedAny = true;
            }
        }

        if (hasSwapPreview)
        {
            BuildThreeValidHandSwapPlans();
            string[] labels = ["A", "B", "C"];
            int slotIdx = 0;
            foreach (var step in dealtSteps)
            {
                var stepTpl = _repo.GetCard(RunState.ResolveCoreTemplateId(step));
                if (!string.Equals(stepTpl?.SpecialAction, "PreviewAndSwapThreeItems", StringComparison.OrdinalIgnoreCase))
                    continue;
                int planIdx = Math.Clamp(slotIdx, 0, Math.Max(0, _run.PendingHandSwapPlans.Count - 1));
                string label = labels[Math.Clamp(slotIdx, 0, 2)];
                string desc = _run.PendingHandSwapPlans.Count > 0
                    ? _run.PendingHandSwapPlans[planIdx].SummaryZh
                    : $"方案 {label}：维持当前阵型并立即焊死手牌直至今日对决结束。";
                _run.DynamicStepTextOverrides[step.InstanceId] = new RunState.DynamicStepBindingOverride
                {
                    TitleZh = $"换位方案 {label}",
                    TitleEn = $"Swap Plan {label}",
                    DescZh = desc,
                };
                slotIdx++;
                updatedAny = true;
            }
        }

        if (hasVersionReroll)
        {
            RefreshVersionRerollStepPreview(dealtSteps);
            updatedAny = true;
        }

        if (hasSoulGraft)
        {
            RefreshSoulGraftStepPreview(dealtSteps);
            updatedAny = true;
        }

        if (updatedAny)
            _run.VisualBindingsRevision++;
    }

    /// <summary>在玩家拖拽手牌或完成一次摇号后，实时刷新当前遭遇内的动态步骤预览文案（摇号费用 / 灵魂缝合左右主副卡预览）。</summary>
    public void RefreshDynamicWonderlandStepPreviewsForCurrentShelf()
    {
        if (_run.State != ERunState.Encounter || _run.SelectionSet.Count == 0)
            return;

        var shelfSteps = new List<RunState.CardEntry>();
        foreach (string selId in _run.SelectionSet)
        {
            if (_run.Cards.TryGetValue(selId, out var ce) && ce.Type == ECardType.EncounterStep)
                shelfSteps.Add(ce);
        }
        if (shelfSteps.Count == 0) return;

        bool hasVersionReroll = shelfSteps.Any(s => string.Equals(_repo.GetCard(RunState.ResolveCoreTemplateId(s))?.SpecialAction, "VersionRerollRightmost", StringComparison.OrdinalIgnoreCase));
        bool hasSoulGraft = shelfSteps.Any(s => string.Equals(_repo.GetCard(RunState.ResolveCoreTemplateId(s))?.SpecialAction, "ExecuteSoulGraft", StringComparison.OrdinalIgnoreCase));
        bool changed = false;

        if (hasVersionReroll)
        {
            RefreshVersionRerollStepPreview(shelfSteps);
            changed = true;
        }
        if (hasSoulGraft)
        {
            RefreshSoulGraftStepPreview(shelfSteps);
            changed = true;
        }
        if (changed)
            _run.VisualBindingsRevision++;
    }

    private void RefreshVersionRerollStepPreview(IReadOnlyList<RunState.CardEntry> steps)
    {
        int cost = HistoricalChaosService.ComputeVersionRerollCost(_run.VersionRerollCount);
        var rightmost = HistoricalChaosService.FindRightmostHandItem(_run, excludeVersionAnchor: true);
        string rightTitle = rightmost != null ? ResolveCardDisplayTitleZh(rightmost) : "无可用物品";
        string curVersionLabel = "当前版";
        if (rightmost != null)
        {
            string rightTid = RunState.ResolveCoreTemplateId(rightmost);
            if (_run.CustomRules?.HistoricalCardOverrides != null
                && _run.CustomRules.HistoricalCardOverrides.TryGetValue(rightTid, out string? curSk)
                && !string.IsNullOrWhiteSpace(curSk))
            {
                curVersionLabel = curSk;
                if (HistoricalCatalog is { IsLoaded: true } && HistoricalCatalog.TryGetCardDetail(rightTid, out var detail) && detail != null)
                {
                    var rev = detail.Revisions.FirstOrDefault(r => string.Equals(r.StateKey, curSk, StringComparison.OrdinalIgnoreCase));
                    if (rev != null)
                        curVersionLabel = !string.IsNullOrWhiteSpace(rev.VersionRange) ? rev.VersionRange : (rev.VersionTag ?? curSk);
                }
            }
        }

        foreach (var step in steps)
        {
            var stepTpl = _repo.GetCard(RunState.ResolveCoreTemplateId(step));
            if (!string.Equals(stepTpl?.SpecialAction, "VersionRerollRightmost", StringComparison.OrdinalIgnoreCase))
                continue;
            step.Attributes[ECardAttributeType.BuyPrice] = 0;
            _run.DynamicStepTextOverrides[step.InstanceId] = new RunState.DynamicStepBindingOverride
            {
                TitleZh = $"摇号重掷（{cost} 金）",
                TitleEn = $"Reroll Revision ({cost}g)",
                DescZh = rightmost != null
                    ? $"花费 {cost} 金币将最右侧「{rightTitle}」（当前：{curVersionLabel}）切换至另一个历史版本，下轮费用翻倍至 {cost * 2} 金。"
                    : "当前手牌区无可用物品，请先放入物品或点击离开摇号机。",
            };
        }
    }

    private void RefreshSoulGraftStepPreview(IReadOnlyList<RunState.CardEntry> steps)
    {
        var handItems = _run.Cards.Values
            .Where(c => c.Owner == ECombatantId.Player && c.Type == ECardType.Item && c.Section == EInventorySection.Hand)
            .OrderBy(c => c.Socket.HasValue ? (int)c.Socket.Value : 99)
            .ThenBy(c => c.InstanceId, StringComparer.Ordinal)
            .ToList();

        string recipeId = string.IsNullOrWhiteSpace(_run.ActiveGraftRecipeId)
            ? GraftedCardData.RecipeDualCore
            : _run.ActiveGraftRecipeId!;
        string recipeZh = recipeId switch
        {
            GraftedCardData.RecipeCompactCarrier => "极致压缩载具",
            GraftedCardData.RecipeMutantCatalyst => "变异催化剂（+1 多重触发）",
            _ => "双核完全体（100% 数值叠加）",
        };

        string titleZh;
        string descZh;
        if (handItems.Count >= 2)
        {
            var host = handItems[0];
            var donor = handItems[^1];
            string hostName = ResolveCardDisplayTitleZh(host);
            string donorName = ResolveCardDisplayTitleZh(donor);
            ECardSize resultSize = string.Equals(recipeId, GraftedCardData.RecipeCompactCarrier, StringComparison.OrdinalIgnoreCase)
                ? ((int)host.Size <= (int)donor.Size ? host.Size : donor.Size)
                : host.Size;
            string sizeZh = resultSize switch { ECardSize.Small => "1格·小", ECardSize.Large => "3格·大", _ => "2格·中" };
            double hostCd = host.CoreCard?.GetAttribute("CooldownMax", _repo.GameMode.StandardPrices)
                ?? host.Attributes.GetValueOrDefault(ECardAttributeType.CooldownMax, 0);
            double donorCd = donor.CoreCard?.GetAttribute("CooldownMax", _repo.GameMode.StandardPrices)
                ?? donor.Attributes.GetValueOrDefault(ECardAttributeType.CooldownMax, 0);
            double previewCd = hostCd;
            if (string.Equals(recipeId, GraftedCardData.RecipeCompactCarrier, StringComparison.OrdinalIgnoreCase))
            {
                double minCd = (hostCd > 0 && donorCd > 0) ? Math.Min(hostCd, donorCd) : Math.Max(hostCd, donorCd);
                previewCd = minCd > 0 ? Math.Max(1000.0, Math.Round(_run.GraftStabilizerOwned ? minCd : minCd * 1.15)) : 0;
            }
            else if (hostCd <= 0 && donorCd > 0)
            {
                previewCd = Math.Max(1000.0, donorCd);
            }
            string cdText = previewCd > 0 ? $"{previewCd / 1000.0:0.#}秒" : "被动无冷却";
            var mergedTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (host.CoreCard != null) foreach (var t in host.CoreCard.GetOfficialVisibleTags()) mergedTags.Add(TranslateTagToZh(t));
            if (donor.CoreCard != null) foreach (var t in donor.CoreCard.GetOfficialVisibleTags()) mergedTags.Add(TranslateTagToZh(t));
            string tagsText = mergedTags.Count > 0 ? string.Join("/", mergedTags.Take(5)) : "无";

            var mergedEnchs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (host.CoreCard != null) foreach (var e in host.CoreCard.GetAllEnchantments()) mergedEnchs.Add(e);
            if (donor.CoreCard != null) foreach (var e in donor.CoreCard.GetAllEnchantments()) mergedEnchs.Add(e);
            string enchText = mergedEnchs.Count > 0 ? string.Join("+", mergedEnchs) : "无";
            string stabHint = _run.GraftStabilizerOwned ? "（稳定器生效：免疫冷却惩罚）" : string.Empty;

            titleZh = $"【缝合预览】{hostName} × {donorName}";
            descZh = $"【缝合预览】{hostName} × {donorName}｜配方：{recipeZh}{stabHint}｜尺寸：{sizeZh}｜冷却：{cdText}｜合并标签：{tagsText}｜合并附魔：{enchText}｜主卡将完整吸收副卡双段词条与主动/光环效果！";
        }
        else
        {
            titleZh = "灵魂缝合（不足 2 件 → 补偿 15 金）";
            descZh = "当前手牌区不足 2 件物品，无法执行灵魂缝合。点击确认将安全发放 15 金币补偿并离开工坊。";
        }

        foreach (var step in steps)
        {
            var stepTpl = _repo.GetCard(RunState.ResolveCoreTemplateId(step));
            if (!string.Equals(stepTpl?.SpecialAction, "ExecuteSoulGraft", StringComparison.OrdinalIgnoreCase))
                continue;
            _run.DynamicStepTextOverrides[step.InstanceId] = new RunState.DynamicStepBindingOverride
            {
                TitleZh = titleZh,
                TitleEn = "Soul Graft Preview",
                DescZh = descZh,
            };
        }
    }

    /// <summary>为奇境一 H2 预生成 3 套经过 BoardGrid 实测校验的合法 3 物品轮换方案（严保跨尺寸 0 叠格）。</summary>
    private void BuildThreeValidHandSwapPlans()
    {
        _run.PendingHandSwapPlans.Clear();
        var handItems = _run.Cards.Values
            .Where(c => c.Owner == ECombatantId.Player && c.Type == ECardType.Item && c.Section == EInventorySection.Hand)
            .OrderBy(c => c.Socket.HasValue ? (int)c.Socket.Value : 99)
            .ThenBy(c => c.InstanceId, StringComparer.Ordinal)
            .ToList();
        var stashItems = _run.Cards.Values
            .Where(c => c.Owner == ECombatantId.Player && c.Type == ECardType.Item && c.Section == EInventorySection.Stash)
            .OrderBy(c => c.Socket.HasValue ? (int)c.Socket.Value : 99)
            .ThenBy(c => c.InstanceId, StringComparer.Ordinal)
            .ToList();

        string[] labels = ["A", "B", "C"];
        if (handItems.Count < 2 && (handItems.Count + stashItems.Count) < 2)
        {
            for (int p = 0; p < 3; p++)
            {
                _run.PendingHandSwapPlans.Add(new RunState.PlannedHandSwapOption
                {
                    OptionIndex = p,
                    SummaryZh = $"方案 {labels[p]}：当前场上物品不足 2 件，保持原位并立即锁死手牌直至今日对决结束。",
                });
            }
            return;
        }

        var planRng = new Random(HashCode.Combine(_run.RunId ?? string.Empty, _run.MasterSeed, _run.Day, "fog_swap_three_plans"));
        var seenSignatures = new HashSet<string>(StringComparer.Ordinal);

        for (int p = 0; p < 3; p++)
        {
            RunState.PlannedHandSwapOption? built = null;
            for (int attempt = 0; attempt < 24 && built == null; attempt++)
            {
                built = TrySimulateSingleSwapPlan(p, labels[p], handItems, stashItems, planRng, seenSignatures);
            }
            if (built == null)
            {
                // 保底方案：原位锁定或简单两两对调
                built = new RunState.PlannedHandSwapOption
                {
                    OptionIndex = p,
                    SummaryZh = $"方案 {labels[p]}：保持当前手牌槽位排列，确认后立即锁死手牌直至今日对决结束。",
                    InvolvedInstanceIds = handItems.Select(x => x.InstanceId).ToList(),
                    TargetSlots = handItems.Select(x => x.Socket.HasValue ? (int)x.Socket.Value : 0).ToList(),
                };
            }
            _run.PendingHandSwapPlans.Add(built);
        }
    }

    private RunState.PlannedHandSwapOption? TrySimulateSingleSwapPlan(
        int optionIdx,
        string label,
        List<RunState.CardEntry> handItems,
        List<RunState.CardEntry> stashItems,
        Random rng,
        HashSet<string> seenSignatures)
    {
        var simGrid = new BoardGrid(_run.UnlockedSlots);
        var clonesByEntryId = new Dictionary<string, CardInstance>(StringComparer.Ordinal);
        var origSlotByEntryId = new Dictionary<string, int>(StringComparer.Ordinal);
        var allCandidates = new List<RunState.CardEntry>(handItems);

        foreach (var h in handItems)
        {
            var srcCore = h.CoreCard ?? new CardInstance(_repo.GetCard(RunState.ResolveCoreTemplateId(h)) ?? new CardTemplate { Id = h.TemplateId.ToString(), Size = h.Size.ToString() }, ToCoreTier(h.Tier), h.Enchantment?.ToString(), h.InstanceId);
            var clone = srcCore.CloneNonCombatState(h.InstanceId);
            int slot = h.Socket.HasValue ? (int)h.Socket.Value : Math.Clamp(srcCore.StartSlot, 0, 9);
            if (!simGrid.TryPlaceOrShift(clone, slot))
                simGrid.TryAddAuto(clone);
            clonesByEntryId[h.InstanceId] = clone;
            origSlotByEntryId[h.InstanceId] = clone.StartSlot;
        }

        // 不足 3 件时尝试从 Stash 补入
        if (allCandidates.Count < 3 && stashItems.Count > 0)
        {
            int needed = 3 - allCandidates.Count;
            foreach (var st in stashItems)
            {
                if (needed <= 0) break;
                var stCore = st.CoreCard ?? new CardInstance(_repo.GetCard(RunState.ResolveCoreTemplateId(st)) ?? new CardTemplate { Id = st.TemplateId.ToString(), Size = st.Size.ToString() }, ToCoreTier(st.Tier), st.Enchantment?.ToString(), st.InstanceId);
                var stClone = stCore.CloneNonCombatState(st.InstanceId);
                if (simGrid.TryAddAuto(stClone))
                {
                    clonesByEntryId[st.InstanceId] = stClone;
                    origSlotByEntryId[st.InstanceId] = -1;
                    allCandidates.Add(st);
                    needed--;
                }
            }
        }

        if (allCandidates.Count < 2)
            return null;

        // 选取 3 件（或全部 2 件）执行槽位轮换
        var shuffled = new List<RunState.CardEntry>(allCandidates);
        for (int i = shuffled.Count - 1; i > 0; i--)
        {
            int j = rng.Next(i + 1);
            (shuffled[i], shuffled[j]) = (shuffled[j], shuffled[i]);
        }
        int pickCount = Math.Min(3, shuffled.Count);
        var picked = shuffled.Take(pickCount).ToList();
        var pickedSlots = picked.Select(e => clonesByEntryId[e.InstanceId].StartSlot).ToList();

        // 先将选中的卡从模拟网格移出，再按轮换后的目标槽位通过 BoardGrid.TryPlaceWithDisplaceOrSwap 安全落位
        foreach (var pe in picked)
            simGrid.Remove(clonesByEntryId[pe.InstanceId]);

        int shift = (optionIdx % 2 == 0) ? 1 : (pickCount - 1);
        for (int i = 0; i < pickCount; i++)
        {
            var cardClone = clonesByEntryId[picked[i].InstanceId];
            int targetSlot = pickedSlots[(i + shift) % pickCount];
            if (!simGrid.TryPlaceWithDisplaceOrSwap(cardClone, targetSlot) && !simGrid.TryAddAuto(cardClone))
                return null;
        }

        if (!simGrid.ValidateInvariants(out _))
            return null;

        // 校验全部条目均已合法落位且至少发生 1 处真实位移或从背包补入
        var involvedIds = new List<string>(allCandidates.Count);
        var targetSlots = new List<int>(allCandidates.Count);
        var moveParts = new List<string>(pickCount);
        bool anyChange = false;
        foreach (var entry in allCandidates)
        {
            var c = clonesByEntryId[entry.InstanceId];
            if (!simGrid.Cards.Contains(c))
                return null;
            involvedIds.Add(entry.InstanceId);
            targetSlots.Add(c.StartSlot);
            int origSlot = origSlotByEntryId[entry.InstanceId];
            if (origSlot != c.StartSlot)
                anyChange = true;
        }
        if (!anyChange && seenSignatures.Count > 0)
            return null;

        string sig = string.Join("|", involvedIds.Zip(targetSlots, (id, sl) => $"{id}:{sl}"));
        if (!seenSignatures.Add(sig))
            return null;

        foreach (var pe in picked)
        {
            int orig = origSlotByEntryId[pe.InstanceId];
            int dest = clonesByEntryId[pe.InstanceId].StartSlot;
            string name = ResolveCardDisplayTitleZh(pe);
            string fromText = orig >= 0 ? $"槽{orig}" : "背包";
            moveParts.Add($"{name}({fromText})→槽{dest}");
        }

        return new RunState.PlannedHandSwapOption
        {
            OptionIndex = optionIdx,
            SummaryZh = $"方案 {label}：{string.Join("、", moveParts)}（确认后手牌焊死至今日对决结束）",
            InvolvedInstanceIds = involvedIds,
            TargetSlots = targetSlots,
        };
    }

    /// <summary>
    /// P2-1：零拷贝只读资产 ID 排除视图（避免每次商店刷新拷贝 3,355+ 条目 HashSet；实现 <see cref="ICaseInsensitiveReadOnlySet"/> 以供 <see cref="SpawnQueryEngine.SpawnCards"/> 零拷贝直通）。
    /// </summary>
    internal sealed class ExcludedAssetIdSetView : ICaseInsensitiveReadOnlySet
    {
        private readonly IReadOnlySet<string>? _baseSet;
        private readonly IReadOnlyDictionary<string, BazaarCore.Models.CardTemplate> _fallbackCardsById;
        private readonly IReadOnlySet<string> _excluded;
        private int _cachedCount = -1;

        public ExcludedAssetIdSetView(
            IReadOnlySet<string>? baseSet,
            IReadOnlyDictionary<string, BazaarCore.Models.CardTemplate> fallbackCardsById,
            IReadOnlySet<string> excluded)
        {
            _baseSet = baseSet is null || (baseSet is HashSet<string> bhs && bhs.Comparer == StringComparer.OrdinalIgnoreCase) || baseSet is ICaseInsensitiveReadOnlySet
                ? baseSet
                : new HashSet<string>(baseSet, StringComparer.OrdinalIgnoreCase);
            _fallbackCardsById = fallbackCardsById;
            _excluded = (excluded is HashSet<string> ehs && ehs.Comparer == StringComparer.OrdinalIgnoreCase) || excluded is ICaseInsensitiveReadOnlySet
                ? excluded
                : new HashSet<string>(excluded, StringComparer.OrdinalIgnoreCase);
        }

        public int Count
        {
            get
            {
                if (_cachedCount < 0)
                {
                    int baseCount = _baseSet != null ? _baseSet.Count : _fallbackCardsById.Count;
                    int excludedInBase = 0;
                    foreach (string ex in _excluded)
                    {
                        if (ContainsInBase(ex))
                            excludedInBase++;
                    }
                    _cachedCount = Math.Max(0, baseCount - excludedInBase);
                }
                return _cachedCount;
            }
        }

        private bool ContainsInBase(string item)
            => _baseSet != null ? _baseSet.Contains(item) : _fallbackCardsById.ContainsKey(item);

        public bool Contains(string item)
            => item != null && !_excluded.Contains(item) && ContainsInBase(item);

        public IEnumerator<string> GetEnumerator()
        {
            IEnumerable<string> source = _baseSet != null ? _baseSet : _fallbackCardsById.Keys;
            foreach (string id in source)
            {
                if (!_excluded.Contains(id))
                    yield return id;
            }
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

        public bool IsSubsetOf(IEnumerable<string> other)
        {
            var otherSet = other as IReadOnlySet<string> ?? new HashSet<string>(other, StringComparer.OrdinalIgnoreCase);
            foreach (string item in this)
            {
                if (!otherSet.Contains(item)) return false;
            }
            return true;
        }

        public bool IsSupersetOf(IEnumerable<string> other)
        {
            foreach (string item in other)
            {
                if (!Contains(item)) return false;
            }
            return true;
        }

        public bool IsProperSubsetOf(IEnumerable<string> other)
        {
            var otherSet = other as IReadOnlySet<string> ?? new HashSet<string>(other, StringComparer.OrdinalIgnoreCase);
            return Count < otherSet.Count && IsSubsetOf(otherSet);
        }

        public bool IsProperSupersetOf(IEnumerable<string> other)
        {
            int uniqueOther = 0;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string item in other)
            {
                if (!Contains(item)) return false;
                if (seen.Add(item)) uniqueOther++;
            }
            return Count > uniqueOther;
        }

        public bool Overlaps(IEnumerable<string> other)
        {
            foreach (string item in other)
            {
                if (Contains(item)) return true;
            }
            return false;
        }

        public bool SetEquals(IEnumerable<string> other)
        {
            int uniqueOther = 0;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string item in other)
            {
                if (!Contains(item)) return false;
                if (seen.Add(item)) uniqueOther++;
            }
            return uniqueOther == Count;
        }
    }
}
