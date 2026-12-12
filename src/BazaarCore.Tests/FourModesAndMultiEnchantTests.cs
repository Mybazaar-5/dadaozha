using System;
using System.Collections.Generic;
using System.Linq;
using BazaarCore.Combat;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarGameShared.Domain.Core.Types;
using BazaarServer.Data;
using BazaarServer.Game;
using Xunit;
using Xunit.Abstractions;

namespace BazaarCore.Tests;

public class FourModesAndMultiEnchantTests
{
    private readonly ITestOutputHelper _out;
    private static readonly Lazy<GameDataRepository> SharedRepo = new(() => TestInfrastructure.SharedGameDataFixture.Shared.Repo);

    private const string MechaDragonId = "894657f8-ab1e-4acf-b52e-538559f00d37";
    private const string LightUpSneakersId = "3f606167-f95b-4622-88ad-53503e6ef8c8";

    public FourModesAndMultiEnchantTests(ITestOutputHelper output) => _out = output;

    private static CardTemplate FindItemWithEnchantments(GameDataRepository repo, params string[] requiredEnchants)
    {
        return repo.CardsById.Values.First(c =>
            string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase)
            && c.Tiers != null
            && c.Tiers.TryGetValue("Gold", out var goldTier)
            && goldTier.Attributes != null
            && goldTier.Attributes.TryGetValue("CooldownMax", out var cd) && cd > 0
            && c.Enchantments != null
            && requiredEnchants.All(e => c.Enchantments.ContainsKey(e)));
    }

    [Fact]
    public void Phase1A_RandomTags_Deterministic_ZeroTagUntouched_19TagPool_And_Presets()
    {
        var repo = SharedRepo.Value;
        var allItems = repo.CardsById.Values
            .Where(c => string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase))
            .ToList();
        Assert.NotEmpty(allItems);

        // 1) 确定性：(RunSeed, TemplateId) 整局锁定
        var ovA = new RunMetadataOverrides(ESpecialModeId.RandomTags, runSeed: 20261212, allTemplates: allItems, hero: "Vanessa");
        var ovB = new RunMetadataOverrides(ESpecialModeId.RandomTags, runSeed: 20261212, allTemplates: allItems, hero: "Vanessa");
        var ovC = new RunMetadataOverrides(ESpecialModeId.RandomTags, runSeed: 20261213, allTemplates: allItems, hero: "Vanessa");

        Assert.True(ovA.HasTagOverrides);
        Assert.Equal(ovA.RunTagsMap.Count, ovB.RunTagsMap.Count);

        var allowedPool = new HashSet<string>(RunMetadataOverrides.RandomTagsPool, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(19, allowedPool.Count);
        Assert.DoesNotContain("Loot", allowedPool);
        Assert.DoesNotContain("Reagent", allowedPool);

        int zeroTagCount = 0;
        int diffSeedMismatch = 0;
        foreach (var tpl in allItems)
        {
            if (tpl.Tags == null || tpl.Tags.Count == 0)
            {
                zeroTagCount++;
                Assert.False(ovA.RunTagsMap.ContainsKey(tpl.Id), $"0-tag item {tpl.InternalName} must not be overridden");
                continue;
            }

            Assert.True(ovA.RunTagsMap.TryGetValue(tpl.Id, out var tagsA));
            Assert.True(ovB.RunTagsMap.TryGetValue(tpl.Id, out var tagsB));
            Assert.Equal(tagsA, tagsB);
            var origDistinct = tpl.Tags
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            foreach (var orig in origDistinct)
                Assert.Contains(orig, tagsA, StringComparer.OrdinalIgnoreCase);
            int addedCount = tagsA.Count - origDistinct.Count;
            Assert.InRange(addedCount, 1, 3);
            Assert.Equal(tagsA.Count, tagsA.Distinct(StringComparer.OrdinalIgnoreCase).Count());
            foreach (var added in tagsA.Skip(origDistinct.Count))
                Assert.Contains(added, allowedPool);

            if (ovC.RunTagsMap.TryGetValue(tpl.Id, out var tagsC) && !tagsA.SequenceEqual(tagsC))
                diffSeedMismatch++;
        }

        Assert.True(zeroTagCount > 0, "Expected 0-tag items in GameData.db");
        Assert.True(diffSeedMismatch > allItems.Count / 4, "Different seeds should produce different tag rolls");

        // 2) 5 个快捷预设验证：纯追加 1/2/3 个随机标签精确命中且完整保留原标签，非默认权重隔离幽灵池与榜单
        Assert.Equal(5, RandomTagCountWeights.QuickPresets.Count);
        var origCountById = allItems
            .Where(t => t.Tags != null && t.Tags.Count > 0)
            .ToDictionary(
                t => t.Id,
                t => t.Tags.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
                StringComparer.OrdinalIgnoreCase);

        var ov1 = new RunMetadataOverrides(ESpecialModeId.RandomTags, 777, allItems, "Vanessa", tagWeights: new RandomTagCountWeights { Weight1 = 100, Weight2 = 0, Weight3 = 0 });
        Assert.All(ov1.RunTagsMap, kv => Assert.Equal(origCountById[kv.Key] + 1, kv.Value.Count));

        var ov2 = new RunMetadataOverrides(ESpecialModeId.RandomTags, 777, allItems, "Vanessa", tagWeights: new RandomTagCountWeights { Weight1 = 0, Weight2 = 100, Weight3 = 0 });
        Assert.All(ov2.RunTagsMap, kv => Assert.Equal(origCountById[kv.Key] + 2, kv.Value.Count));

        var ov3 = new RunMetadataOverrides(ESpecialModeId.RandomTags, 777, allItems, "Vanessa", tagWeights: new RandomTagCountWeights { Weight1 = 0, Weight2 = 0, Weight3 = 100 });
        Assert.All(ov3.RunTagsMap, kv => Assert.Equal(origCountById[kv.Key] + 3, kv.Value.Count));

        var defaultRules = new CustomRunRuleSet { SpecialModeId = ESpecialModeId.RandomTags };
        Assert.False(defaultRules.ShouldSkipGhostPool);
        var customWeightRules = new CustomRunRuleSet
        {
            SpecialModeId = ESpecialModeId.RandomTags,
            RandomTagWeights = new RandomTagCountWeights { Weight1 = 0, Weight2 = 0, Weight3 = 100 }
        };
        Assert.True(customWeightRules.ShouldSkipGhostPool);
        Assert.Equal("custom_random_tag_weights", GameModeCatalog.ResolveIsolationSkipReason(customWeightRules));

        // 3) CardInstance.HasExplicitTag 与 ConstraintTag 查询一致读取覆写标签
        var sampleTpl = allItems.First(t => t.Tags != null && t.Tags.Count > 0 && ov1.RunTagsMap.ContainsKey(t.Id));
        var inst = new CardInstance(sampleTpl, CardTier.Bronze, null, "rt_inst_1");
        ov1.ApplyToCard(inst);
        string assignedTag = ov1.RunTagsMap[sampleTpl.Id][0];
        Assert.True(inst.HasTag(assignedTag));
        var tagConstraint = new RuleNode { Type = "TCardTagConstraint", RawValueNode = System.Text.Json.JsonSerializer.SerializeToElement(assignedTag) };
        Assert.True(ValueAndConditionEvaluator.EvaluateTemplateConstraint(tagConstraint, sampleTpl, "Vanessa", ov1));
    }

    [Fact]
    public void Phase1A_RandomSize_Deterministic_HeroRatioFloor_And_OriginalPricePreserved()
    {
        var repo = SharedRepo.Value;
        var allItems = repo.CardsById.Values
            .Where(c => string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase))
            .ToList();

        var ovA = new RunMetadataOverrides(ESpecialModeId.RandomSize, runSeed: 998877, allTemplates: allItems, hero: "Pygmalien");
        var ovB = new RunMetadataOverrides(ESpecialModeId.RandomSize, runSeed: 998877, allTemplates: allItems, hero: "Pygmalien");
        Assert.True(ovA.HasSizeOverrides);
        Assert.Equal(ovA.RunSizeMap.Count, ovB.RunSizeMap.Count);

        foreach (var kv in ovA.RunSizeMap)
            Assert.Equal(kv.Value, ovB.RunSizeMap[kv.Key]);

        // 英雄池 S/M/L 比例保底（每种尺寸 >= 3 且 >= 10%）
        var heroItems = allItems
            .Where(t => t.Heroes != null && t.Heroes.Contains("Pygmalien", StringComparer.OrdinalIgnoreCase))
            .ToList();
        int cntS = heroItems.Count(t => ovA.RunSizeMap[t.Id] == CardSize.Small);
        int cntM = heroItems.Count(t => ovA.RunSizeMap[t.Id] == CardSize.Medium);
        int cntL = heroItems.Count(t => ovA.RunSizeMap[t.Id] == CardSize.Large);
        int minFloor = Math.Max(3, (int)Math.Floor(heroItems.Count * 0.10));
        _out.WriteLine($"Pygmalien RandomSize counts: S={cntS}, M={cntM}, L={cntL}, total={heroItems.Count}, floor={minFloor}");
        Assert.True(cntS >= minFloor, $"Small count {cntS} below floor {minFloor}");
        Assert.True(cntM >= minFloor, $"Medium count {cntM} below floor {minFloor}");
        Assert.True(cntL >= minFloor, $"Large count {cntL} below floor {minFloor}");

        // 保留原模板价格：找一张原本 Large 被随机成 Small 的物品，验证有效尺寸=Small 但 BuyPrice/SellPrice 仍按原模板 Large 计算
        var largeToSmall = allItems.First(t => t.CardSize == CardSize.Large && ovA.RunSizeMap[t.Id] == CardSize.Small);
        var inst = new CardInstance(largeToSmall, CardTier.Silver, null, "rs_price_1");
        var stdPrices = repo.GameMode.StandardPrices;
        int origSell = inst.GetSellPrice(stdPrices);
        ovA.ApplyToCard(inst);
        Assert.Equal(CardSize.Small, inst.EffectiveSize);
        Assert.Equal(1, inst.BaseSlotWidth);
        Assert.Equal(origSell, inst.GetSellPrice(stdPrices));

        var entry = new RunState.CardEntry
        {
            InstanceId = inst.InstanceId,
            Type = ECardType.Item,
            Size = ECardSize.Small,
            Tier = ETier.Silver,
        };
        entry.BindAlignedCoreCard(inst);
        int computedBuy = RunState.ComputeCardBuyPrice(entry, inst, stdPrices);
        int expectedLargeBuy = ShopEngine.PriceFor(ECardSize.Large, ETier.Silver, stdPrices).Buy;
        if (!inst.BaseAttributes.TryGetValue("BuyPrice", out double explicitBuy) || explicitBuy <= 0)
            Assert.Equal(expectedLargeBuy, computedBuy);
    }

    [Fact]
    public void Phase1B_AllMini_StepDown_Vs_ForceSmall_Partitions_And_Pricing()
    {
        var repo = SharedRepo.Value;
        var allItems = repo.CardsById.Values
            .Where(c => string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase))
            .ToList();

        var largeTpl = allItems.First(t => t.CardSize == CardSize.Large);
        var medTpl = allItems.First(t => t.CardSize == CardSize.Medium);
        var smallTpl = allItems.First(t => t.CardSize == CardSize.Small);

        // 1) StepDown（默认）：大->中(2格)、中->小(1格)、小->小(1格)，分区 all_mini
        var rulesStep = new CustomRunRuleSet
        {
            SpecialModeId = ESpecialModeId.AllMini,
            AllMiniSizePolicy = EAllMiniSizePolicy.StepDown
        };
        Assert.Equal("all_mini", rulesStep.ResolveGhostPoolPartition());
        Assert.Equal("all_mini", GameModeCatalog.ResolveLeaderboardModeKey(rulesStep, isTournament: false));

        var ovStep = new RunMetadataOverrides(ESpecialModeId.AllMini, 1001, allItems, "Vanessa", EAllMiniSizePolicy.StepDown);
        var cL1 = new CardInstance(largeTpl, CardTier.Gold, null, "mini_s_L");
        var cM1 = new CardInstance(medTpl, CardTier.Gold, null, "mini_s_M");
        var cS1 = new CardInstance(smallTpl, CardTier.Gold, null, "mini_s_S");
        ovStep.ApplyToCard(cL1);
        ovStep.ApplyToCard(cM1);
        ovStep.ApplyToCard(cS1);
        Assert.Equal(CardSize.Medium, cL1.EffectiveSize);
        Assert.Equal(2, cL1.BaseSlotWidth);
        Assert.True(cL1.IsTiny);
        Assert.Equal(CardSize.Small, cM1.EffectiveSize);
        Assert.Equal(1, cM1.BaseSlotWidth);
        Assert.True(cM1.IsTiny);
        Assert.Equal(CardSize.Small, cS1.EffectiveSize);
        Assert.Equal(1, cS1.BaseSlotWidth);
        // 原模板已是 Small 的物品绝不写入 Tiny 属性，避免客户端误开 _ISTINY_ON 拉伸卡面
        Assert.False(cS1.IsTiny);
        Assert.Equal(0, (int)Math.Round(cS1.GetAttribute("Tiny")));

        // 2) ForceSmall（极限）：大/中/小全部 1 格 Small，分区 all_mini_1slot
        var rulesForce = new CustomRunRuleSet
        {
            SpecialModeId = ESpecialModeId.AllMini,
            AllMiniSizePolicy = EAllMiniSizePolicy.ForceSmall
        };
        Assert.Equal("all_mini_1slot", rulesForce.ResolveGhostPoolPartition());
        Assert.Equal("all_mini_1slot", GameModeCatalog.ResolveLeaderboardModeKey(rulesForce, isTournament: false));

        var ovForce = new RunMetadataOverrides(ESpecialModeId.AllMini, 1001, allItems, "Vanessa", EAllMiniSizePolicy.ForceSmall);
        var cL2 = new CardInstance(largeTpl, CardTier.Gold, null, "mini_f_L");
        var cS2 = new CardInstance(smallTpl, CardTier.Gold, null, "mini_f_S");
        int origLargeSell = cL2.GetSellPrice(repo.GameMode.StandardPrices);
        ovForce.ApplyToCard(cL2);
        ovForce.ApplyToCard(cS2);
        Assert.Equal(CardSize.Small, cL2.EffectiveSize);
        Assert.Equal(1, cL2.BaseSlotWidth);
        Assert.True(cL2.IsTiny);
        Assert.Equal(origLargeSell, cL2.GetSellPrice(repo.GameMode.StandardPrices));
        Assert.Equal(CardSize.Small, cS2.EffectiveSize);
        Assert.False(cS2.IsTiny);
        Assert.Equal(0, (int)Math.Round(cS2.GetAttribute("Tiny")));

        // 3) CombatModifiers：120s 战斗时长上限与 PvE 强化
        var modStep = CombatModifiers.FromRulesAndDay(rulesStep, day: 6, isBossRush: false, isPve: true);
        var modForce = CombatModifiers.FromRulesAndDay(rulesForce, day: 6, isBossRush: false, isPve: true);
        Assert.Equal(120_000, modStep.MaxDurationMsOverride);
        Assert.Equal(120_000, modForce.MaxDurationMsOverride);
        Assert.True(modStep.OffenseMultiplierP2 > 1.2);
        Assert.True(modForce.OffenseMultiplierP2 > modStep.OffenseMultiplierP2);
    }

    [Fact]
    public void Phase2_MultiEnchant_UnlimitedSet_Dedup_AuraIsolation_And_SharedAttrCards()
    {
        var repo = SharedRepo.Value;

        // 1) MultiEnchant 模式返回无上限槽位（64），同时不破坏既有 AllEnchanted + PrismaticArmory = 3 的兼容性
        var meRules = new CustomRunRuleSet { SpecialModeId = ESpecialModeId.MultiEnchant };
        Assert.Equal(CardInstance.UnlimitedEnchantmentSlots, HextechAugmentCatalog.ComputeMaxEnchantmentSlots(meRules, null));
        Assert.True(GameModeCatalog.Get(ESpecialModeId.MultiEnchant).IsImplementedInGameplay);

        // 2) 同卡叠加 6 种附魔 + 重复附魔去重
        var tpl = FindItemWithEnchantments(repo, "Fiery", "Toxic", "Shielded", "Restorative", "Heavy", "Icy");
        var card = new CardInstance(tpl, CardTier.Gold, null, "me_set_1");
        string[] sixEnchs = { "Fiery", "Toxic", "Shielded", "Restorative", "Heavy", "Icy" };
        foreach (var e in sixEnchs)
            card.ApplyEnchantmentWithSlotLimit(e, DurationTarget.Permanent, preventOverride: false, maxSlots: CardInstance.UnlimitedEnchantmentSlots);
        // 重复施加不增加数量
        card.ApplyEnchantmentWithSlotLimit("Fiery", DurationTarget.Permanent, preventOverride: false, maxSlots: CardInstance.UnlimitedEnchantmentSlots);

        var all = card.GetAllEnchantments();
        Assert.Equal(6, all.Count);
        foreach (var e in sixEnchs)
            Assert.Contains(e, all, StringComparer.OrdinalIgnoreCase);

        // 3) 多附魔 Ability/Aura 的 EnchantmentSource 彻底隔离（e0..e7 不撞车）
        var distinctSources = card.ActiveAbilities
            .Where(a => !string.IsNullOrEmpty(card.GetEnchantmentOwner(a)))
            .Select(a => card.GetEnchantmentOwner(a)!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        Assert.True(distinctSources.Count >= 4, $"Expected multiple distinct EnchantmentSource owners on active abilities, got {distinctSources.Count}");

        // 4) 14 张共享属性槽卡隔离域回归（Belt / Pawn Shop / Atlas / Luxury Tents 等）
        string[] sharedAttrNames = { "Belt", "Pawn Shop", "Luxury Tents", "Atlas" };
        int verifiedSharedCards = 0;
        foreach (var name in sharedAttrNames)
        {
            var sharedTpl = repo.CardsById.Values.FirstOrDefault(c =>
                string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase)
                && string.Equals(c.InternalName, name, StringComparison.OrdinalIgnoreCase)
                && c.Enchantments != null && c.Enchantments.Count >= 4);
            if (sharedTpl == null) continue;
            verifiedSharedCards++;

            var sharedCard = new CardInstance(sharedTpl, CardTier.Diamond, null, $"shared_{name}");
            var pick4 = sharedTpl.Enchantments!.Keys.Where(k => !k.Equals("Tiny", StringComparison.OrdinalIgnoreCase)).Take(4).ToList();
            foreach (var e in pick4)
                sharedCard.ApplyEnchantmentWithSlotLimit(e, DurationTarget.Permanent, preventOverride: false, maxSlots: CardInstance.UnlimitedEnchantmentSlots);

            var p = new PlayerState("p1", "Tester", "Pygmalien", 2000, 20, 50, 10);
            p.Hand.TryAddAuto(sharedCard);
            AuraEngine.RecalculateAuras(p, null, RuleScope.InCombat, day: 8, hour: 5, repo);
            Assert.Equal(pick4.Count, sharedCard.GetAllEnchantments().Count);
        }
        Assert.True(verifiedSharedCards >= 2, "Expected to verify at least 2 shared-attribute cards from GameData.db");
    }

    [Fact]
    public void Phase2_MultiEnchant_FourLayerDuration_MechaDragon_LightUpSneakers_And_NonStandardShiny()
    {
        var repo = SharedRepo.Value;
        var dragonTpl = repo.GetCard(MechaDragonId);
        var sneakersTpl = repo.GetCard(LightUpSneakersId);
        Assert.NotNull(dragonTpl);
        Assert.NotNull(sneakersTpl);

        // 1) 四层持续时间严格隔离（Permanent / Day / Hour / Combat）
        var card = new CardInstance(dragonTpl!, CardTier.Gold, null, "layer_test");
        card.ApplyEnchantmentWithSlotLimit("Shiny", DurationTarget.Permanent, preventOverride: false, maxSlots: CardInstance.UnlimitedEnchantmentSlots);
        card.ApplyEnchantmentWithSlotLimit("Fiery", DurationTarget.Day, preventOverride: false, maxSlots: CardInstance.UnlimitedEnchantmentSlots);
        card.ApplyEnchantmentWithSlotLimit("Toxic", DurationTarget.Hour, preventOverride: false, maxSlots: CardInstance.UnlimitedEnchantmentSlots);
        card.ApplyEnchantmentWithSlotLimit("Heavy", DurationTarget.Combat, preventOverride: false, maxSlots: CardInstance.UnlimitedEnchantmentSlots);

        Assert.Equal(4, card.GetAllEnchantments().Count);

        // 战斗结束仅清 Combat 层
        card.ResetForCombat(repo);
        var afterCombat = card.GetAllEnchantments();
        Assert.Equal(3, afterCombat.Count);
        Assert.DoesNotContain("Heavy", afterCombat, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("Shiny", afterCombat, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("Fiery", afterCombat, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("Toxic", afterCombat, StringComparer.OrdinalIgnoreCase);

        // 小时结束仅清 Hour 层
        card.ClearEndOfHourModifiers();
        var afterHour = card.GetAllEnchantments();
        Assert.Equal(2, afterHour.Count);
        Assert.DoesNotContain("Toxic", afterHour, StringComparer.OrdinalIgnoreCase);

        // 换天仅清 Day 层，Permanent 层稳如磐石
        card.ClearEndOfDayModifiers();
        var afterDay = card.GetAllEnchantments();
        Assert.Single(afterDay);
        Assert.Equal("Shiny", afterDay[0]);

        // 2) 双龙 Mecha Dragon + Light-Up Sneakers 真实战斗回归：战前永久附魔 + 战中自附魔共存，战后零泄漏
        var p1 = new PlayerState("p1", "DragonPlayer", "Jules", 3000, 20, 20, 10);
        var dragon = new CardInstance(dragonTpl!, CardTier.Diamond, null, "mecha_1");
        dragon.ApplyEnchantmentWithSlotLimit("Shiny", DurationTarget.Permanent, preventOverride: false, maxSlots: CardInstance.UnlimitedEnchantmentSlots);
        dragon.ApplyEnchantmentWithSlotLimit("Fiery", DurationTarget.Permanent, preventOverride: false, maxSlots: CardInstance.UnlimitedEnchantmentSlots);
        var sneakers = new CardInstance(sneakersTpl!, CardTier.Diamond, null, "sneakers_1");
        sneakers.ApplyEnchantmentWithSlotLimit("Shiny", DurationTarget.Permanent, preventOverride: false, maxSlots: CardInstance.UnlimitedEnchantmentSlots);
        sneakers.ApplyEnchantmentWithSlotLimit("Turbo", DurationTarget.Permanent, preventOverride: false, maxSlots: CardInstance.UnlimitedEnchantmentSlots);
        p1.Hand.TryAddAuto(dragon);
        p1.Hand.TryAddAuto(sneakers);

        var p2 = new PlayerState("p2", "Dummy", "Vanessa", 3000, 20, 20, 10);
        var dummyItem = FindItemWithEnchantments(repo, "Shielded", "Restorative");
        p2.Hand.TryAddAuto(new CardInstance(dummyItem, CardTier.Gold, "Shielded", "dummy_1"));

        var result = CombatSimulator.Simulate(repo, p1, p2, seed: 4242, combatType: "PvP", recordEvents: false, recordTimeline: false, syncPermanentChanges: false, modifiers: new CombatModifiers { MaxDurationMsOverride = 60_000 });
        Assert.True(result.DurationMs > 0);

        // 模拟战后重置：永久附魔 100% 留存，Combat 临时附魔 0 泄漏
        dragon.ResetForCombat(repo);
        sneakers.ResetForCombat(repo);
        Assert.Equal(2, dragon.GetAllEnchantments().Count);
        Assert.Contains("Shiny", dragon.GetAllEnchantments(), StringComparer.OrdinalIgnoreCase);
        Assert.Contains("Fiery", dragon.GetAllEnchantments(), StringComparer.OrdinalIgnoreCase);
        Assert.Equal(2, sneakers.GetAllEnchantments().Count);
        Assert.Contains("Shiny", sneakers.GetAllEnchantments(), StringComparer.OrdinalIgnoreCase);
        Assert.Contains("Turbo", sneakers.GetAllEnchantments(), StringComparer.OrdinalIgnoreCase);

        // 3) 6 类非标准 Shiny 卡共存冒烟（A: Mecha Dragon/Sneakers, C: Bootstraps/Green Screen, E: Metronome/Duct Tape）
        string[] nonStandardShinyNames = { "Bootstraps", "Green Screen", "Metronome", "Duct Tape" };
        foreach (var name in nonStandardShinyNames)
        {
            var t = repo.CardsById.Values.FirstOrDefault(c =>
                string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase)
                && string.Equals(c.InternalName, name, StringComparison.OrdinalIgnoreCase)
                && c.Enchantments != null && c.Enchantments.ContainsKey("Shiny"));
            if (t == null) continue;
            var ci = new CardInstance(t, CardTier.Gold, null, $"shiny_{name}");
            ci.ApplyEnchantmentWithSlotLimit("Shiny", DurationTarget.Permanent, preventOverride: false, maxSlots: CardInstance.UnlimitedEnchantmentSlots);
            var other = t.Enchantments!.Keys.FirstOrDefault(k => !k.Equals("Shiny", StringComparison.OrdinalIgnoreCase) && !k.Equals("Tiny", StringComparison.OrdinalIgnoreCase));
            if (other != null)
                ci.ApplyEnchantmentWithSlotLimit(other, DurationTarget.Permanent, preventOverride: false, maxSlots: CardInstance.UnlimitedEnchantmentSlots);
            Assert.Contains("Shiny", ci.GetAllEnchantments(), StringComparer.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void Phase2_MultiEnchant_FusionUnion_And_SetLevelInheritance()
    {
        var repo = SharedRepo.Value;
        var tpl = FindItemWithEnchantments(repo, "Fiery", "Toxic", "Shielded", "Restorative");

        // 1) 二合一融合并集：A 含 {Fiery, Toxic}，B 含 {Toxic, Shielded, Restorative} -> 融合后含全部 4 种（去重）
        var cardA = new CardInstance(tpl, CardTier.Silver, null, "fuse_a");
        cardA.ApplyEnchantmentWithSlotLimit("Fiery", DurationTarget.Permanent, preventOverride: false, maxSlots: CardInstance.UnlimitedEnchantmentSlots);
        cardA.ApplyEnchantmentWithSlotLimit("Toxic", DurationTarget.Permanent, preventOverride: false, maxSlots: CardInstance.UnlimitedEnchantmentSlots);

        var cardB = new CardInstance(tpl, CardTier.Silver, null, "fuse_b");
        cardB.ApplyEnchantmentWithSlotLimit("Toxic", DurationTarget.Permanent, preventOverride: false, maxSlots: CardInstance.UnlimitedEnchantmentSlots);
        cardB.ApplyEnchantmentWithSlotLimit("Shielded", DurationTarget.Permanent, preventOverride: false, maxSlots: CardInstance.UnlimitedEnchantmentSlots);
        cardB.ApplyEnchantmentWithSlotLimit("Restorative", DurationTarget.Permanent, preventOverride: false, maxSlots: CardInstance.UnlimitedEnchantmentSlots);

        foreach (var e in cardB.GetAllEnchantments())
            cardA.ApplyEnchantmentWithSlotLimit(e, DurationTarget.Permanent, preventOverride: false, maxSlots: CardInstance.UnlimitedEnchantmentSlots);

        var union = cardA.GetAllEnchantments();
        Assert.Equal(4, union.Count);
        Assert.Contains("Fiery", union, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("Toxic", union, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("Shielded", union, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("Restorative", union, StringComparer.OrdinalIgnoreCase);

        // 2) TActionCardUpgrade 集合级继承（Bootstraps / Green Screen 路径）
        var p = new PlayerState("p1", "InheritTest", "Pygmalien", 1500, 20, 30, 10)
        {
            Day = 5,
            Hour = 3,
            MaxEnchantmentSlots = CardInstance.UnlimitedEnchantmentSlots
        };
        var source = new CardInstance(tpl, CardTier.Silver, null, "src_boot");
        source.ApplyEnchantmentWithSlotLimit("Fiery", DurationTarget.Permanent, preventOverride: false, maxSlots: CardInstance.UnlimitedEnchantmentSlots);
        source.ApplyEnchantmentWithSlotLimit("Toxic", DurationTarget.Permanent, preventOverride: false, maxSlots: CardInstance.UnlimitedEnchantmentSlots);
        source.ApplyEnchantmentWithSlotLimit("Shielded", DurationTarget.Permanent, preventOverride: false, maxSlots: CardInstance.UnlimitedEnchantmentSlots);
        var target = new CardInstance(tpl, CardTier.Bronze, null, "dst_item");
        p.Hand.TryAddAuto(source);
        p.Hand.TryAddAuto(target);

        var upgradeAction = System.Text.Json.JsonSerializer.Deserialize<RuleNode>(
            """{"$type":"TActionCardUpgrade","InheritEnchantment":true,"Target":{"$type":"TTargetCardSection","TargetSection":"SelfHand","ExcludeSelf":true}}""")!;
        var ctx = new RuleExecutionContext(repo, RuleScope.OutOfCombat, p, null, new Random(123));
        AbilityExecutor.ExecuteAction(upgradeAction, source, ctx);

        var inherited = target.GetAllEnchantments();
        Assert.Equal(3, inherited.Count);
        Assert.Contains("Fiery", inherited, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("Toxic", inherited, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("Shielded", inherited, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void HighStress_AntiInfiniteLoop_AllMini_10Slot_MultiEnchant_6Plus_CombatSafety()
    {
        var repo = SharedRepo.Value;
        var richItems = repo.CardsById.Values
            .Where(c => string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase)
                        && c.Tiers != null && c.Tiers.ContainsKey("Diamond")
                        && c.Tiers["Diamond"].Attributes != null
                        && c.Tiers["Diamond"].Attributes.TryGetValue("CooldownMax", out var cd) && cd is >= 1000 and <= 5000
                        && c.Enchantments != null && c.Enchantments.Count >= 6)
            .Take(20)
            .ToList();
        Assert.True(richItems.Count >= 10, "Need at least 10 multi-enchantable items for stress test");

        var p1 = new PlayerState("p1", "Stress1", "Vanessa", 8000, 20, 50, 10);
        var p2 = new PlayerState("p2", "Stress2", "Pygmalien", 8000, 20, 50, 10);

        for (int i = 0; i < 10; i++)
        {
            var c1 = new CardInstance(richItems[i], CardTier.Diamond, null, $"stress_p1_{i}");
            RunMetadataOverrides.ApplyAllMiniToCard(c1, EAllMiniSizePolicy.ForceSmall);
            foreach (var e in richItems[i].Enchantments!.Keys.Where(k => !k.Equals("Tiny", StringComparison.OrdinalIgnoreCase)).Take(6))
                c1.ApplyEnchantmentWithSlotLimit(e, DurationTarget.Permanent, preventOverride: false, maxSlots: CardInstance.UnlimitedEnchantmentSlots);
            Assert.True(p1.Hand.TryAddAuto(c1));

            var c2 = new CardInstance(richItems[(i + 10) % richItems.Count], CardTier.Diamond, null, $"stress_p2_{i}");
            RunMetadataOverrides.ApplyAllMiniToCard(c2, EAllMiniSizePolicy.ForceSmall);
            foreach (var e in richItems[(i + 10) % richItems.Count].Enchantments!.Keys.Where(k => !k.Equals("Tiny", StringComparison.OrdinalIgnoreCase)).Take(6))
                c2.ApplyEnchantmentWithSlotLimit(e, DurationTarget.Permanent, preventOverride: false, maxSlots: CardInstance.UnlimitedEnchantmentSlots);
            Assert.True(p2.Hand.TryAddAuto(c2));
        }

        Assert.Equal(10, p1.Hand.Cards.Count);
        Assert.Equal(10, p2.Hand.Cards.Count);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = CombatSimulator.Simulate(repo, p1, p2, seed: 2026999, combatType: "PvP", recordEvents: false, recordTimeline: false, syncPermanentChanges: false, modifiers: new CombatModifiers { MaxDurationMsOverride = 120_000 });
        sw.Stop();

        _out.WriteLine($"HighStress 10v10 x 6-enchant combat finished in {sw.ElapsedMilliseconds}ms wall-clock (simDuration={result.DurationMs}ms)");
        Assert.True(sw.ElapsedMilliseconds < 15_000, $"Combat took too long ({sw.ElapsedMilliseconds}ms) - possible infinite loop or quadratic stall");
        Assert.InRange(result.DurationMs, 1, 120_000);
    }
}
