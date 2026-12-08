using BazaarCore.Combat;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarGameShared.Domain.Core;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarGameShared.Infra.Commands;
using BazaarGameShared.Infra.Messages.GameSimEvents;
using BazaarServer.Data;
using BazaarServer.Game;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// 商店重掷费用修正与价格光环回归测试（Bug 3：钟形帽 Cloche Hat / 套利 Arbitrage 正负号对齐官方 GameData.db，
/// 以及买卖/升级/附魔/海克斯/连续重掷/五折词条与买卖价折扣光环的触类旁通验证）。
/// </summary>
[Xunit.Collection("ShopEngineStaticState")]
public sealed class ShopRerollCostModifierRegressionTests
{
    private const string ClocheHatId = "28dac6a8-49d7-45f2-98a4-b2d89ff89029";
    private const string ArbitrageId = "113091ab-c543-4745-9dc4-18ab1cdfb3b8";
    private const string GalacticTranslatorId = "43c865e6-0057-44be-a598-05a21d9f55c2";
    private const string AerodromeId = "f1302d1d-24e4-4d17-a434-3550af908ba3";

    private static readonly Lazy<GameDataRepository> Repo = new(() => TestInfrastructure.SharedGameDataFixture.Shared.Repo);
    private static readonly Lazy<CardPool> Pool = new(() => TestInfrastructure.SharedGameDataFixture.Shared.Pool);
    private static readonly Lazy<List<BazaarServer.Data.MonsterTemplate>> Monsters =
        new(() => TestInfrastructure.SharedGameDataFixture.Shared.CreateMonstersCopy());
    private static readonly Lazy<LevelUpTable> LevelUps =
        new(() => TestInfrastructure.SharedGameDataFixture.Shared.LevelUps);
    private static readonly Lazy<GameModeConfig> Mode =
        new(() => TestInfrastructure.SharedGameDataFixture.Shared.Mode);

    private static (RunState Run, RunEngine Engine) CreateStartedRun(
        EHero hero = EHero.Stelle,
        int gold = 50,
        CustomRunRuleSet? customRules = null)
    {
        var run = new RunState
        {
            RunId = "reroll_mod_" + Guid.NewGuid().ToString("N")[..10],
            GameModeId = Pool.Value.DefaultGameModeId,
            Hero = hero,
            Day = 5,
            Hour = 2,
            State = ERunState.Choice,
            UnlockedSlots = 0b11_1111_1111,
            StartSelectionDone = true,
            CustomRules = (customRules ?? new CustomRunRuleSet()).CloneNormalized(),
            RngSeed = 20261208,
        };
        run.HandGrid.UnlockedMask = 0b11_1111_1111;
        run.SetBasePlayerAttribute(EPlayerAttributeType.Gold, gold);
        run.SetBasePlayerAttribute(EPlayerAttributeType.HealthMax, 600);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Health, 600);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Prestige, 20);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Level, 5);

        var engine = new RunEngine(
            run,
            Pool.Value,
            Monsters.Value,
            LevelUps.Value,
            Mode.Value,
            Repo.Value,
            new PvpGhostPool());
        return (run, engine);
    }

    private static RunState.CardEntry AddOwnedItem(
        RunState run,
        string templateId,
        ETier tier,
        EInventorySection section,
        uint socket,
        string? enchantment = null)
    {
        var tpl = Repo.Value.GetCard(templateId)!;
        var poolTpl = Pool.Value.Get(templateId);
        string instId = $"itm_test_{run.NextInstanceSeq++}";
        var core = new CardInstance(tpl, ShopEngine.ToCoreTier(tier), enchantment, instId)
        {
            StartSlot = (int)socket,
        };
        EEnchantmentType? parsedEnch = null;
        if (!string.IsNullOrEmpty(enchantment) && Enum.TryParse<EEnchantmentType>(enchantment, true, out var e))
            parsedEnch = e;

        var entry = new RunState.CardEntry
        {
            InstanceId = instId,
            TemplateId = Guid.Parse(templateId),
            Type = ECardType.Item,
            Size = ShopEngine.ParseSize(tpl.Size),
            Tier = tier,
            Enchantment = parsedEnch,
            Owner = ECombatantId.Player,
            Section = section,
            Socket = (EContainerSocketId)socket,
        };
        entry.BindAlignedCoreCard(core);
        RunState.PopulateMetaFromTemplate(entry, poolTpl, tpl);
        entry.Attributes[ECardAttributeType.SellPrice] =
            run.ResolveAuthoritativeSellPrice(entry, Repo.Value.GameMode.StandardPrices);
        run.Cards[instId] = entry;
        var grid = section == EInventorySection.Hand ? run.HandGrid : run.StashGrid;
        Assert.True(grid.TryPlaceOrShift(core, (int)socket));
        return entry;
    }

    private static RunState.CardEntry AddOwnedSkill(RunState run, string templateId, ETier tier)
    {
        var tpl = Repo.Value.GetCard(templateId)!;
        var poolTpl = Pool.Value.Get(templateId);
        string instId = $"skl_test_{run.NextInstanceSeq++}";
        var core = new CardInstance(tpl, ShopEngine.ToCoreTier(tier), null, instId);
        var entry = new RunState.CardEntry
        {
            InstanceId = instId,
            TemplateId = Guid.Parse(templateId),
            Type = ECardType.Skill,
            Size = ECardSize.Small,
            Tier = tier,
            Owner = ECombatantId.Player,
            Section = null,
        };
        entry.BindAlignedCoreCard(core);
        RunState.PopulateMetaFromTemplate(entry, poolTpl, tpl);
        run.Cards[instId] = entry;
        return entry;
    }

    private static string FindMerchantWithStartingRerollCost(int exactCost)
    {
        foreach (var c in Repo.Value.CardsById.Values)
        {
            if (c.Type != "EventEncounter") continue;
            if (c.InternalName != null && (c.InternalName.Contains("[DEBUG]") || c.InternalName.Contains("Tutorial")))
                continue;
            var rr = c.SelectionContext?.Rules?.RerollRules;
            if (rr != null && rr.GetEffectiveStartingCost() == exactCost && (rr.GetEffectiveAllowedRerolls() ?? 1) >= 1)
                return c.Id;
        }
        throw new InvalidOperationException($"找不到 StartingCost={exactCost} 的非调试商人");
    }

    private static List<string> FindOtherApparelItemIds(int count)
    {
        var ids = new List<string>();
        foreach (var c in Repo.Value.CardsById.Values)
        {
            if (c.Type != "Item" || string.Equals(c.Id, ClocheHatId, StringComparison.OrdinalIgnoreCase)) continue;
            if (c.Tags != null && c.Tags.Contains("Apparel", StringComparer.OrdinalIgnoreCase) &&
                string.Equals(c.Size, "Small", StringComparison.OrdinalIgnoreCase) &&
                Pool.Value.IsAssetValid(c.Id))
            {
                ids.Add(c.Id);
                if (ids.Count >= count) break;
            }
        }
        Assert.True(ids.Count >= count, "GameData.db 中小型 Apparel 物品不足");
        return ids;
    }

    private static void EnterMerchantEncounter(RunState run, RunEngine engine, string merchantId)
    {
        run.State = ERunState.Choice;
        run.SelectionSet.Clear();
        string encInstId = $"enc_test_{run.NextInstanceSeq++}";
        var encTpl = Pool.Value.Get(merchantId);
        var encEntry = new RunState.CardEntry
        {
            InstanceId = encInstId,
            TemplateId = Guid.Parse(merchantId),
            Type = ECardType.EventEncounter,
            Size = ECardSize.Medium,
            Tier = ETier.Silver,
            Owner = null,
        };
        RunState.PopulateMetaFromTemplate(encEntry, encTpl, Repo.Value.GetCard(merchantId));
        run.Cards[encInstId] = encEntry;
        run.SelectionSet.Add(encInstId);

        var outcome = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(encInstId) });
        Assert.Null(outcome.Error);
        Assert.Equal(ERunState.Encounter, run.State);
    }

    [Fact]
    public void ClocheHat_SilverGoldGoldenAndMultipleApparel_ReducesRerollCostAndNeverIncreasesIt()
    {
        // 使用原价 6 金币的常规商人，还原用户截图同款银色钟形帽 + 服饰品场景
        string merchantCost6 = FindMerchantWithStartingRerollCost(6);
        var extraApparels = FindOtherApparelItemIds(2);

        var (run, engine) = CreateStartedRun(gold: 50);
        // 放入银色钟形帽（自身含 Apparel 标签，Custom_0=1）+ 1 件在手牌的服饰 + 1 件在背包的服饰 => 共 3 件 Apparel => 减费 3
        var hat = AddOwnedItem(run, ClocheHatId, ETier.Silver, EInventorySection.Hand, 0);
        AddOwnedItem(run, extraApparels[0], ETier.Bronze, EInventorySection.Hand, 2);
        AddOwnedItem(run, extraApparels[1], ETier.Bronze, EInventorySection.Stash, 0);

        EnterMerchantEncounter(run, engine, merchantCost6);

        Assert.Equal(6u, run.BaseRerollCost);
        Assert.Equal(3, run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.RerollCostModifier, 0));
        // 关键回归断言：6 - 3 = 3（绝不可反加变成 9！）
        Assert.Equal(3u, run.RerollCost);

        // 真正点击重掷时扣除 3 金币而非 6 或 9 金币
        int goldBefore = run.PlayerAttributes[EPlayerAttributeType.Gold];
        var rerollOut = engine.Handle(new RerollCommand());
        Assert.Null(rerollOut.Error);
        Assert.Equal(goldBefore - 3, run.PlayerAttributes[EPlayerAttributeType.Gold]);

        // 升级为黄金钟形帽（Custom_0=2，3 件 Apparel => 减费 6）且重进同商人 => 6 - 6 = 0（下限钳制为 0）
        hat.Tier = ETier.Gold;
        hat.CoreCard!.SetTier(CardTier.Gold, isTemporary: false);
        EnterMerchantEncounter(run, engine, merchantCost6);
        Assert.Equal(6, run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.RerollCostModifier, 0));
        Assert.Equal(0u, run.RerollCost);

        // 黄金附魔银色钟形帽（Custom_0 翻倍 1*2=2，3 件 Apparel => 减费 6），对原价 8 金币的商人应降为 2 金币
        string merchantCost8 = FindMerchantWithStartingRerollCost(8);
        hat.Tier = ETier.Silver;
        hat.Enchantment = EEnchantmentType.Golden;
        hat.CoreCard!.SetTier(CardTier.Silver, isTemporary: false);
        hat.CoreCard!.ApplyEnchantment("Golden");
        EnterMerchantEncounter(run, engine, merchantCost8);
        Assert.Equal(8u, run.BaseRerollCost);
        Assert.Equal(6, run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.RerollCostModifier, 0));
        Assert.Equal(2u, run.RerollCost);
    }

    [Fact]
    public void SellingAndBuyingClocheHatInsideShop_DynamicallyUpdatesRerollCostAndEmitsChangedEvent()
    {
        string merchantCost4 = FindMerchantWithStartingRerollCost(4);
        var (run, engine) = CreateStartedRun(gold: 50);
        var hat = AddOwnedItem(run, ClocheHatId, ETier.Gold, EInventorySection.Hand, 0); // 仅自身 1 件 Apparel，Gold Custom_0=2 => 减费 2

        EnterMerchantEncounter(run, engine, merchantCost4);
        Assert.Equal(4u, run.BaseRerollCost);
        Assert.Equal(2u, run.RerollCost);

        // 店内卖掉钟形帽后，光环清除、RerollCost 立即恢复原价 4 并发射 GameSimEventRunRerollCostChanged(4)
        var sellOut = engine.Handle(new SellCardCommand { InstanceId = new InstanceId(hat.InstanceId) });
        Assert.Null(sellOut.Error);
        Assert.Equal(0, run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.RerollCostModifier, 0));
        Assert.Equal(4u, run.RerollCost);
        Assert.Contains(sellOut.Events.OfType<GameSimEventRunRerollCostChanged>(), e => e.NewCost == 4u);

        // 店内往货架放一张银色钟形帽并买入，买入后 RerollCost 立即由 4 降为 3 并发射 RerollCostChanged(3)
        var shop = new ShopEngine(run, Pool.Value, Repo.Value, run.CustomRules);
        var shelfHat = shop.CreateItemCandidate(Pool.Value.Get(ClocheHatId)!, ETier.Silver, isFree: false);
        run.Cards[shelfHat.InstanceId] = shelfHat;
        run.SelectionSet.Add(shelfHat.InstanceId);

        var buyOut = engine.Handle(new SelectItemCommand
        {
            InstanceId = new InstanceId(shelfHat.InstanceId),
            Section = EInventorySection.Hand,
        });
        Assert.Null(buyOut.Error);
        Assert.Equal(1, run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.RerollCostModifier, 0));
        Assert.Equal(3u, run.RerollCost);
        Assert.Contains(buyOut.Events.OfType<GameSimEventRunRerollCostChanged>(), e => e.NewCost == 3u);
    }

    [Fact]
    public void ArbitrageAndClocheHatAndHextech_StackReductionCleanlyWithZeroFloor()
    {
        string merchantCost6 = FindMerchantWithStartingRerollCost(6);
        var (run, engine) = CreateStartedRun(gold: 50);

        // 套利金阶（+2 减费）+ 银色钟形帽（1 件 Apparel => +1 减费）+ 海克斯商路精算（ShopRerollCostDelta = -1）=> 总减费 4 => 6 - 4 = 2
        AddOwnedSkill(run, ArbitrageId, ETier.Gold);
        AddOwnedItem(run, ClocheHatId, ETier.Silver, EInventorySection.Hand, 0);
        string? rerollHexId = HextechAugmentCatalog.All
            .FirstOrDefault(h => h.ShopRerollCostDelta < 0)?.Id;
        Assert.False(string.IsNullOrWhiteSpace(rerollHexId));
        run.ActiveHextechIds.Add(rerollHexId!);

        EnterMerchantEncounter(run, engine, merchantCost6);
        Assert.Equal(3, run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.RerollCostModifier, 0));
        Assert.Equal(2u, run.RerollCost);

        // 再加一件 Apparel 与 钻石 Arbitrage：总减费超过基价时准确钳制为 0（不下溢）
        var extraApparel = FindOtherApparelItemIds(1)[0];
        AddOwnedItem(run, extraApparel, ETier.Bronze, EInventorySection.Stash, 0);
        AddOwnedSkill(run, ArbitrageId, ETier.Diamond);
        EnterMerchantEncounter(run, engine, merchantCost6);
        Assert.Equal(0u, run.RerollCost);
    }

    [Fact]
    public void ConsecutiveRerollsAtAerodrome_WithClocheHat_DoesNotDoubleSubtractOrCompoundBaseCost()
    {
        // Aerodrome：StartingCost=1, CostIncrease=1, TotalAllowedRerolls=50
        var (run, engine) = CreateStartedRun(gold: 100);
        AddOwnedItem(run, ClocheHatId, ETier.Gold, EInventorySection.Hand, 0); // 1 件 Apparel，Gold => 减费 2

        EnterMerchantEncounter(run, engine, AerodromeId);
        // 第 1 次：Base=1, Effective=max(0, 1-2)=0
        Assert.Equal(1u, run.BaseRerollCost);
        Assert.Equal(0u, run.RerollCost);

        int gold = run.PlayerAttributes[EPlayerAttributeType.Gold];
        Assert.Null(engine.Handle(new RerollCommand()).Error);
        Assert.Equal(gold, run.PlayerAttributes[EPlayerAttributeType.Gold]); // 扣 0
        // 第 2 次：Base=2, Effective=max(0, 2-2)=0
        Assert.Equal(2u, run.BaseRerollCost);
        Assert.Equal(0u, run.RerollCost);

        Assert.Null(engine.Handle(new RerollCommand()).Error);
        Assert.Equal(gold, run.PlayerAttributes[EPlayerAttributeType.Gold]); // 扣 0
        // 第 3 次：Base=3, Effective=max(0, 3-2)=1
        Assert.Equal(3u, run.BaseRerollCost);
        Assert.Equal(1u, run.RerollCost);

        Assert.Null(engine.Handle(new RerollCommand()).Error);
        Assert.Equal(gold - 1, run.PlayerAttributes[EPlayerAttributeType.Gold]); // 准确扣 1
        // 第 4 次：Base=4, Effective=max(0, 4-2)=2
        Assert.Equal(4u, run.BaseRerollCost);
        Assert.Equal(2u, run.RerollCost);
    }

    [Fact]
    public void ShopHalfOff_StillHalvesBaseRerollCostWhenClocheHatReducesInitialCostToZero()
    {
        string merchantCost4 = FindMerchantWithStartingRerollCost(4);
        var rules = new CustomRunRuleSet { MutatorIds = [MutatorCatalog.ShopHalfOff] };
        var (run, engine) = CreateStartedRun(gold: 50, customRules: rules);

        // 钻石钟形帽（+3）+ 1 件额外服饰 => 减费 6，进原价 4 金币商店时初始有效费已为 0
        var hat = AddOwnedItem(run, ClocheHatId, ETier.Diamond, EInventorySection.Hand, 0);
        AddOwnedItem(run, FindOtherApparelItemIds(1)[0], ETier.Bronze, EInventorySection.Stash, 0);

        EnterMerchantEncounter(run, engine, merchantCost4);
        Assert.Equal(0u, run.RerollCost);
        // 即使进店瞬间已被钟形帽减至 0，ShopHalfOff 仍须将 BaseRerollCost 由 4 折半为 2
        Assert.Equal(2u, run.BaseRerollCost);

        // 店内卖掉钟形帽后应恢复至折半后的 2 金币，而不是未折半的 4 金币
        var sellOut = engine.Handle(new SellCardCommand { InstanceId = new InstanceId(hat.InstanceId) });
        Assert.Null(sellOut.Error);
        Assert.Equal(2u, run.RerollCost);
    }

    [Fact]
    public void GetEffectiveRerollCostModifier_RespectsCancelledBasePlusAuraZero()
    {
        var (run, _) = CreateStartedRun();
        var shop = new ShopEngine(run, Pool.Value, Repo.Value, run.CustomRules);

        // 永久基础 +2 被光环 -2 抵消后总值应为 0（不可忽略 Base 而误回退成 -2）
        run.BasePlayerAttributes["RerollCostModifier"] = 2.0;
        run.PlayerAuraAdd["RerollCostModifier"] = -2.0;
        run.PlayerAttributes[EPlayerAttributeType.RerollCostModifier] = 0;

        Assert.Equal(0, shop.GetEffectiveRerollCostModifier());
        Assert.Equal(4u, shop.ComputeEffectiveRerollCost(4));
    }

    [Fact]
    public void GalacticTranslator_ReducesMerchantBuyPriceAndIncreasesSellPriceAndRestoresOnSell()
    {
        string merchantCost3 = FindMerchantWithStartingRerollCost(3);
        var (run, engine) = CreateStartedRun(gold: 100);
        var translator = AddOwnedItem(run, GalacticTranslatorId, ETier.Diamond, EInventorySection.Hand, 0);
        var otherItem = AddOwnedItem(run, FindOtherApparelItemIds(1)[0], ETier.Silver, EInventorySection.Stash, 0);

        // 未进商人前，Galactic Translator 的卖价加成（仅在 Merchant 生效）尚未激活
        int sellPriceOutside = run.ResolveAuthoritativeSellPrice(otherItem, Repo.Value.GameMode.StandardPrices);

        EnterMerchantEncounter(run, engine, merchantCost3);
        // 进入商人后：玩家持有物品卖价 +1，货架商品买价 -1（最低保底 1 金）
        int sellPriceInside = run.ResolveAuthoritativeSellPrice(otherItem, Repo.Value.GameMode.StandardPrices);
        Assert.Equal(sellPriceOutside + 1, sellPriceInside);

        var shelfItems = run.SelectionSet
            .Select(id => run.Cards.GetValueOrDefault(id))
            .Where(c => c != null && c.Type == ECardType.Item && c.CoreCard != null)
            .ToList();
        Assert.NotEmpty(shelfItems);
        foreach (var item in shelfItems)
        {
            Assert.Equal(-1.0, item!.CoreCard!.AuraAdd.GetValueOrDefault("BuyPrice", 0.0));
            Assert.True(item.Attributes[ECardAttributeType.BuyPrice] >= 1);
        }

        // 卖掉 Galactic Translator 后，光环卸载、卖价与货架买价同步恢复
        var sellOut = engine.Handle(new SellCardCommand { InstanceId = new InstanceId(translator.InstanceId) });
        Assert.Null(sellOut.Error);
        Assert.Equal(sellPriceOutside, run.ResolveAuthoritativeSellPrice(otherItem, Repo.Value.GameMode.StandardPrices));
        foreach (var item in shelfItems)
        {
            Assert.Equal(0.0, item!.CoreCard!.AuraAdd.GetValueOrDefault("BuyPrice", 0.0));
        }
    }
}
