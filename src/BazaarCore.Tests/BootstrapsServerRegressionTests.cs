using System.Text.Json;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarCore.Tests.TestInfrastructure;
using BazaarGameShared.Domain.Core;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarGameShared.Infra.Commands;
using BazaarGameShared.Infra.Messages.GameSimEvents;
using BazaarGameShared.Infra.Messages.Shared;
using BazaarServer.Data;
using BazaarServer.Game;
using Xunit;
using Xunit.Abstractions;

namespace BazaarCore.Tests;

/// <summary>
/// #104 / #105「自力更升靴（Bootstraps, 9c97827a）」服务端全链路回归测试：
/// 1. 商店重掷 + 买卡分次消费跨 50 金币（20 + 20 + 15 = 55），验证手牌低阶物品真实升阶并下发 GameSimEventCardUpgraded，且 Custom_1 精准余 5；
/// 2. 钻阶 Bootstraps 跨 50 金币升级 Stash 中金阶物品至钻石阶（覆盖 SelfHandAndStash）；
/// 3. 奇遇步骤（SelectEncounterStep）花金币触发 DispatchPlayerAttributeChanged("Gold") 并正常触发 Bootstraps 升级。
/// </summary>
[Collection("ShopEngineStaticState")]
public sealed class BootstrapsServerRegressionTests
{
    private const string BootstrapsId = "9c97827a-f6c3-4abd-b7c1-bc1b37cc82f0";

    private readonly ITestOutputHelper _output;

    public BootstrapsServerRegressionTests(ITestOutputHelper output) => _output = output;

    private static GameDataRepository Repo => SharedGameDataFixture.Shared.Repo;
    private static CardPool Pool => SharedGameDataFixture.Shared.Pool;
    private static LevelUpTable LevelUps => SharedGameDataFixture.Shared.LevelUps;
    private static GameModeConfig Mode => SharedGameDataFixture.Shared.Mode;

    private static ETier ToWireTier(CardTier tier) => tier switch
    {
        CardTier.Bronze => ETier.Bronze,
        CardTier.Silver => ETier.Silver,
        CardTier.Gold => ETier.Gold,
        CardTier.Diamond => ETier.Diamond,
        CardTier.Legendary => ETier.Legendary,
        _ => ETier.Bronze,
    };

    private static CardTemplate FindUpgradeableSmallItem(int skip = 0)
    {
        return Repo.AlwaysSpawnableItems
            .Where(c => c.CardSize == CardSize.Small
                && Guid.TryParse(c.Id, out _)
                && !string.Equals(c.Id, BootstrapsId, StringComparison.OrdinalIgnoreCase)
                && c.Tiers != null
                && c.Tiers.ContainsKey("Bronze")
                && c.Tiers.ContainsKey("Silver")
                && c.Tiers.ContainsKey("Gold")
                && c.Tiers.ContainsKey("Diamond"))
            .Skip(skip)
            .First();
    }

    private static (RunState Run, RunEngine Engine) CreateShopRun(
        int startingGold = 120,
        int rerollCost = 20,
        int rerollsRemaining = 5)
    {
        var run = new RunState
        {
            RunId = "bootstraps_" + Guid.NewGuid().ToString("N")[..10],
            GameModeId = Pool.DefaultGameModeId,
            Hero = EHero.Pygmalien,
            PlayMode = EPlayMode.Unranked,
            Day = 6,
            Hour = 2,
            State = ERunState.Encounter,
            UnlockedSlots = 0b11_1111_1111,
            CustomRules = new CustomRunRuleSet().CloneNormalized(),
            RngSeed = 20261209,
        };
        run.HandGrid.UnlockedMask = run.UnlockedSlots;
        run.SetBasePlayerAttribute(EPlayerAttributeType.Gold, startingGold);
        run.SetBasePlayerAttribute(EPlayerAttributeType.HealthMax, 1200);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Health, 1200);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Prestige, 20);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Level, 6);

        var merchant = Pool.OfTypeSnapshot("EventEncounter").First(e =>
            e.SelectionContext?.Rules?.RerollRules != null &&
            (e.SelectionContext.Rules.CanExit) &&
            Pool.IsPlayerSpawnable(e, allowGuidOnly: false));
        run.CurrentEncounterId = merchant.Id;

        var engine = new RunEngine(
            run,
            Pool,
            SharedGameDataFixture.Shared.CreateMonstersCopy(),
            LevelUps,
            Mode,
            Repo,
            new PvpGhostPool());

        typeof(RunEngine)
            .GetProperty(nameof(RunEngine.StartSelectionDone))!
            .SetValue(engine, true);

        // 在 RunEngine 构造（完成 Resume 自愈）之后设置受控的重掷费用与规则，确保精确验证跨 50 金币余数逻辑
        run.SelectionRules = new TSelectionContextRules
        {
            CanSelectMultiple = true,
            SelectionIsFree = false,
            CanExit = true,
            RerollRules = new RerollRules
            {
                StartingCost = rerollCost,
                CostIncrease = 0,
                TotalAllowedRerolls = rerollsRemaining,
                CostMax = rerollCost,
            },
        };
        run.BaseRerollCost = (uint)rerollCost;
        run.RerollCost = (uint)rerollCost;
        run.RerollsRemaining = (uint)rerollsRemaining;

        return (run, engine);
    }

    private static RunState.CardEntry AddOwnedItem(
        RunState run,
        CardTemplate tpl,
        string instanceId,
        CardTier tier,
        EInventorySection section,
        int slot)
    {
        var core = new CardInstance(tpl, tier, null, instanceId);
        var grid = section == EInventorySection.Stash ? run.StashGrid : run.HandGrid;
        Assert.True(grid.TryPlaceOrShift(core, slot), $"无法放置 {tpl.InternalName} 到 {section}:{slot}");

        var entry = new RunState.CardEntry
        {
            InstanceId = instanceId,
            TemplateId = Guid.Parse(tpl.Id),
            Type = ECardType.Item,
            Size = ShopEngine.ParseSize(tpl.Size),
            Tier = ToWireTier(tier),
            Owner = ECombatantId.Player,
            Section = section,
            Socket = (EContainerSocketId)core.StartSlot,
            State = ECardState.Alive,
            CoreCard = core,
        };
        run.SyncEntryFromCoreCardAndDiff(entry, Repo.GameMode.StandardPrices, emitAuraRefreshEvent: false);
        run.Cards[instanceId] = entry;
        return entry;
    }

    // =========================================================================
    // 1. Gold Bootstraps：分次重掷 + 买卡累计花 55 金币（20 + 20 + 15）→ 升级手牌低阶卡且 Custom_1 精准余 5
    // =========================================================================

    [Fact]
    public void Bootstraps_Gold_Spend50AcrossShopRerollAndPurchase_UpgradesHandItemAndPreservesRemainder5()
    {
        var bootstrapsTpl = Repo.GetCard(BootstrapsId);
        Assert.NotNull(bootstrapsTpl);
        var lowItemTpl = FindUpgradeableSmallItem(0);
        var highShopItemTpl = FindUpgradeableSmallItem(1);

        var (run, engine) = CreateShopRun(startingGold: 120, rerollCost: 20, rerollsRemaining: 5);
        var bootsEntry = AddOwnedItem(run, bootstrapsTpl!, "itm_bootstraps_gold", CardTier.Gold, EInventorySection.Hand, slot: 0);
        var lowItemEntry = AddOwnedItem(run, lowItemTpl, "itm_low_bronze", CardTier.Bronze, EInventorySection.Hand, slot: 4);

        // 第 1 次重掷花 20 金币：Custom_1 = 20，未满 50 不升级
        var r1 = engine.Handle(new RerollCommand());
        Assert.Null(r1.Error);
        Assert.Equal(100, run.PlayerAttributes[EPlayerAttributeType.Gold]);
        Assert.Equal(ETier.Bronze, lowItemEntry.Tier);
        Assert.Equal(20.0, bootsEntry.CoreCard!.GetAttribute("Custom_1"), precision: 3);

        // 第 2 次重掷再花 20 金币：Custom_1 = 40，仍未满 50 不升级
        var r2 = engine.Handle(new RerollCommand());
        Assert.Null(r2.Error);
        Assert.Equal(80, run.PlayerAttributes[EPlayerAttributeType.Gold]);
        Assert.Equal(ETier.Bronze, lowItemEntry.Tier);
        Assert.Equal(40.0, bootsEntry.CoreCard.GetAttribute("Custom_1"), precision: 3);

        // 在货架上放一件 Gold 阶（不低于 Gold Bootstraps，不会被选中升级）售价 15 金币的商店物品并买入：累计花 55 金币 >= 50！
        var shopCore = new CardInstance(highShopItemTpl, CardTier.Gold, null, "shop_high_gold_15");
        var shopEntry = new RunState.CardEntry
        {
            InstanceId = "shop_high_gold_15",
            TemplateId = Guid.Parse(highShopItemTpl.Id),
            Type = ECardType.Item,
            Size = ShopEngine.ParseSize(highShopItemTpl.Size),
            Tier = ETier.Gold,
            Owner = null,
            State = ECardState.Alive,
            CoreCard = shopCore,
        };
        shopEntry.Attributes[ECardAttributeType.BuyPrice] = 15;
        run.Cards[shopEntry.InstanceId] = shopEntry;
        run.SelectionSet.Add(shopEntry.InstanceId);

        var buyOut = engine.Handle(new SelectItemCommand
        {
            InstanceId = new InstanceId(shopEntry.InstanceId),
            Section = EInventorySection.Hand,
            TargetSockets = [EContainerSocketId.Socket_6],
        });
        Assert.Null(buyOut.Error);
        Assert.Equal(65, run.PlayerAttributes[EPlayerAttributeType.Gold]);

        // 核心验收：手牌 Bronze 物品真实升级为 Silver + 发射 GameSimEventCardUpgraded + Bootstraps Custom_1 精准余 5！
        Assert.Equal(ETier.Silver, lowItemEntry.Tier);
        Assert.Equal(CardTier.Silver, lowItemEntry.CoreCard!.Tier);
        Assert.Contains(buyOut.Events, e =>
            e is GameSimEventCardUpgraded u &&
            u.InstanceId == lowItemEntry.InstanceId &&
            u.NewTier == ETier.Silver);
        Assert.Equal(5.0, bootsEntry.CoreCard.GetAttribute("Custom_1"), precision: 3);
        Assert.Equal(5, bootsEntry.Attributes.GetValueOrDefault(ECardAttributeType.Custom_1, -1));
        _output.WriteLine($"[Bootstraps Gold E2E] Upgraded {lowItemEntry.InstanceId} Bronze->Silver, Custom_1={bootsEntry.CoreCard.GetAttribute("Custom_1")}");
    }

    // =========================================================================
    // 2. Diamond Bootstraps：跨 50 金币升级 Stash 中金阶物品至钻石阶（覆盖 SelfHandAndStash）
    // =========================================================================

    [Fact]
    public void Bootstraps_Diamond_Spend50_UpgradesGoldItemInStashToDiamond()
    {
        var bootstrapsTpl = Repo.GetCard(BootstrapsId)!;
        var stashItemTpl = FindUpgradeableSmallItem(2);

        var (run, engine) = CreateShopRun(startingGold: 120, rerollCost: 27, rerollsRemaining: 5);
        var bootsEntry = AddOwnedItem(run, bootstrapsTpl, "itm_bootstraps_diamond", CardTier.Diamond, EInventorySection.Hand, slot: 0);
        var stashGoldEntry = AddOwnedItem(run, stashItemTpl, "itm_stash_gold", CardTier.Gold, EInventorySection.Stash, slot: 0);

        // 27 + 27 = 54 >= 50
        Assert.Null(engine.Handle(new RerollCommand()).Error);
        Assert.Equal(ETier.Gold, stashGoldEntry.Tier);
        Assert.Equal(27.0, bootsEntry.CoreCard!.GetAttribute("Custom_1"), precision: 3);

        var r2 = engine.Handle(new RerollCommand());
        Assert.Null(r2.Error);
        Assert.Equal(ETier.Diamond, stashGoldEntry.Tier);
        Assert.Equal(CardTier.Diamond, stashGoldEntry.CoreCard!.Tier);
        Assert.Contains(r2.Events, e =>
            e is GameSimEventCardUpgraded u &&
            u.InstanceId == stashGoldEntry.InstanceId &&
            u.NewTier == ETier.Diamond);
        Assert.Equal(4.0, bootsEntry.CoreCard.GetAttribute("Custom_1"), precision: 3);
    }

    // =========================================================================
    // 3. 奇遇步骤（SelectEncounterStep）花金币触发 DispatchPlayerAttributeChanged("Gold") 并升级
    // =========================================================================

    [Fact]
    public void Bootstraps_EncounterStepSpendGold_DispatchesGoldLossAndTriggersUpgrade()
    {
        var bootstrapsTpl = Repo.GetCard(BootstrapsId)!;
        var lowItemTpl = FindUpgradeableSmallItem(3);

        // 选取真实 GameData.db 中的一个无复杂前置条件、安全执行的 EncounterStep（如单纯加生命/加属性/退出步骤）并设其 BuyPrice = 15
        var simpleStepTpl = Repo.CardsById.Values.First(c =>
            string.Equals(c.Type, "EncounterStep", StringComparison.OrdinalIgnoreCase) &&
            Guid.TryParse(c.Id, out _) &&
            c.Abilities.Values.Any(a =>
                a.Trigger?.Type == "TTriggerOnCardSelected" &&
                (a.Prerequisites == null || a.Prerequisites.Count == 0) &&
                a.Action?.Type == "TActionPlayerModifyAttribute" &&
                string.Equals(a.Action.AttributeType, "HealthMax", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(a.Action.Operation, "Add", StringComparison.OrdinalIgnoreCase)));

        var (run, engine) = CreateShopRun(startingGold: 120, rerollCost: 20, rerollsRemaining: 5);
        var bootsEntry = AddOwnedItem(run, bootstrapsTpl, "itm_bootstraps_step", CardTier.Gold, EInventorySection.Hand, slot: 0);
        var lowItemEntry = AddOwnedItem(run, lowItemTpl, "itm_step_low_bronze", CardTier.Bronze, EInventorySection.Hand, slot: 4);

        // 先通过 2 次重掷消费 40 金币（Custom_1 = 40）
        Assert.Null(engine.Handle(new RerollCommand()).Error);
        Assert.Null(engine.Handle(new RerollCommand()).Error);
        Assert.Equal(40.0, bootsEntry.CoreCard!.GetAttribute("Custom_1"), precision: 3);

        // 放置售价 15 金币的 EncounterStep：点选后累计消费 55 >= 50，经 ExecuteEncounterStepSelection 补发的 DispatchPlayerAttributeChanged("Gold") 触发 Bootstraps 升级！
        run.SelectionSet.Clear();
        foreach (var oldId in run.Cards.Values.Where(c => c.Owner == null).Select(c => c.InstanceId).ToList())
            run.Cards.Remove(oldId);

        var stepEntry = new RunState.CardEntry
        {
            InstanceId = "stp_paid_bootstraps",
            TemplateId = Guid.Parse(simpleStepTpl.Id),
            Type = ECardType.EncounterStep,
            Size = ECardSize.Medium,
            Tier = ETier.Bronze,
            Owner = null,
            State = ECardState.Alive,
        };
        stepEntry.Attributes[ECardAttributeType.BuyPrice] = 15;
        run.Cards[stepEntry.InstanceId] = stepEntry;
        run.SelectionSet.Add(stepEntry.InstanceId);

        var stepOut = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(stepEntry.InstanceId) });
        Assert.Null(stepOut.Error);
        Assert.Equal(65, run.PlayerAttributes[EPlayerAttributeType.Gold]);

        // 验证奇遇步骤花钱成功计入 Bootstraps 并触发低阶物品升级且余 5！
        Assert.Equal(ETier.Silver, lowItemEntry.Tier);
        Assert.Equal(CardTier.Silver, lowItemEntry.CoreCard!.Tier);
        Assert.Contains(stepOut.Events, e =>
            e is GameSimEventCardUpgraded u &&
            u.InstanceId == lowItemEntry.InstanceId &&
            u.NewTier == ETier.Silver);
        Assert.Equal(5.0, bootsEntry.CoreCard.GetAttribute("Custom_1"), precision: 3);
        _output.WriteLine($"[Bootstraps EncounterStep E2E] Step={simpleStepTpl.InternalName} paid=15 -> Upgraded Bronze->Silver, Custom_1={bootsEntry.CoreCard.GetAttribute("Custom_1")}");
    }

    // =========================================================================
    // 辅助构造器：用于验证买卡返金/额外扣金、买技能返金、奇遇溢出折卖/退费等服务端边界
    // =========================================================================

    private static RuleNode ParseRule(string json)
        => JsonSerializer.Deserialize<RuleNode>(json, GameDatabaseLoader.JsonOptions)!;

    private static CardTemplate CreateSyntheticOnPurchaseGoldCard(
        string id,
        string name,
        string operation,
        int goldAmount,
        string cardType = "Item")
    {
        var ab = new AbilityDefinition
        {
            Id = "0",
            ActiveIn = "HandAndStash",
            Priority = "Medium",
            WorksIn = "Anywhere",
            Trigger = ParseRule("""
                {
                    "$type": "TTriggerOnCardPurchased",
                    "Subject": {
                        "$type": "TTargetCardSection",
                        "TargetSection": "SelfBoard"
                    }
                }
                """),
            Action = ParseRule($$"""
                {
                    "$type": "TActionPlayerModifyAttribute",
                    "AttributeType": "Gold",
                    "Operation": "{{operation}}",
                    "Value": { "$type": "TFixedValue", "Value": {{goldAmount}}.0 },
                    "Target": { "$type": "TTargetPlayerRelative", "TargetMode": "Self" }
                }
                """),
        };
        return new CardTemplate
        {
            Id = id,
            InternalName = name,
            Type = cardType,
            Size = "Small",
            StartingTier = "Gold",
            Attributes = new Dictionary<string, double> { ["BuyPrice"] = 10, ["SellPrice"] = 5 },
            Abilities = new Dictionary<string, AbilityDefinition> { ["0"] = ab },
            Tiers = new Dictionary<string, TierData>
            {
                ["Bronze"] = new TierData { AbilityIds = ["0"] },
                ["Silver"] = new TierData { AbilityIds = ["0"] },
                ["Gold"] = new TierData { AbilityIds = ["0"] },
                ["Diamond"] = new TierData { AbilityIds = ["0"] },
            },
        };
    }

    private static CardTemplate CreateSyntheticGoldGainTrackerItem(string id)
    {
        var ab = new AbilityDefinition
        {
            Id = "0",
            ActiveIn = "HandAndStash",
            Priority = "Medium",
            WorksIn = "Anywhere",
            Trigger = ParseRule("""
                {
                    "$type": "TTriggerOnPlayerAttributeChanged",
                    "Subject": { "$type": "TTargetPlayerRelative", "TargetMode": "Self" },
                    "AttributeType": "Gold",
                    "ChangeType": "Gain"
                }
                """),
            Action = ParseRule("""
                {
                    "$type": "TActionCardModifyAttribute",
                    "AttributeType": "Custom_1",
                    "Operation": "Add",
                    "Value": { "$type": "TReferenceValueAttributeChange", "DefaultValue": 0.0 },
                    "Target": { "$type": "TTargetCardSelf" }
                }
                """),
        };
        return new CardTemplate
        {
            Id = id,
            InternalName = "Gold Gain Tracker",
            Type = "Item",
            Size = "Small",
            StartingTier = "Gold",
            Attributes = new Dictionary<string, double> { ["Custom_1"] = 0 },
            Abilities = new Dictionary<string, AbilityDefinition> { ["0"] = ab },
            Tiers = new Dictionary<string, TierData>
            {
                ["Gold"] = new TierData { Attributes = new Dictionary<string, double> { ["Custom_1"] = 0 }, AbilityIds = ["0"] },
            },
        };
    }

    private static RunState.CardEntry AddShelfItem(
        RunState run,
        CardTemplate tpl,
        string instanceId,
        CardTier tier,
        int buyPrice)
    {
        var core = new CardInstance(tpl, tier, null, instanceId);
        core.BaseAttributes["BuyPrice"] = buyPrice;
        var entry = new RunState.CardEntry
        {
            InstanceId = instanceId,
            TemplateId = Guid.Parse(tpl.Id),
            Type = ECardType.Item,
            Size = ShopEngine.ParseSize(tpl.Size),
            Tier = ToWireTier(tier),
            Owner = null,
            State = ECardState.Alive,
            CoreCard = core,
        };
        entry.Attributes[ECardAttributeType.BuyPrice] = buyPrice;
        run.Cards[instanceId] = entry;
        run.SelectionSet.Add(instanceId);
        return entry;
    }

    private static CardTemplate FindUpgradeableSkill()
    {
        return Repo.AllSkills.First(c =>
            Guid.TryParse(c.Id, out _) &&
            c.Tiers != null &&
            c.Tiers.ContainsKey("Silver") &&
            c.Tiers.ContainsKey("Gold"));
    }

    // =========================================================================
    // 4. Bug 1：买卡触发同步返金（返金 == 买价 & 返金 < 买价 & 融合买卡返金）仍按真实买价推进 Bootstraps 并触发升阶
    // =========================================================================

    [Theory]
    [InlineData(15, 15, false)] // 常规买卡：返金 == 买价（净余额不变，仍必须计入 15 金）
    [InlineData(15, 6, false)]  // 常规买卡：返金 < 买价（净降 9 金，仍必须计入完整 15 金）
    [InlineData(15, 15, true)]  // 融合买卡：返金 == 买价（融合路径同样必须计入 15 金）
    public void Bootstraps_BuyItemWithSameFrameCashback_AdvancesFullBuyPriceAndUpgrades(
        int buyPrice,
        int cashbackGold,
        bool isFusion)
    {
        var bootstrapsTpl = Repo.GetCard(BootstrapsId)!;
        var lowItemTpl = FindUpgradeableSmallItem(4);
        var shopItemTpl = FindUpgradeableSmallItem(5);
        var cashbackTpl = CreateSyntheticOnPurchaseGoldCard(
            "77777777-0001-0001-0001-000000000001", "Synthetic Cashback", "Add", cashbackGold);

        var (run, engine) = CreateShopRun(startingGold: 100, rerollCost: 20, rerollsRemaining: 5);
        var bootsEntry = AddOwnedItem(run, bootstrapsTpl, "itm_boots_cb", CardTier.Gold, EInventorySection.Hand, slot: 0);
        var lowItemEntry = AddOwnedItem(run, lowItemTpl, "itm_low_cb", CardTier.Bronze, EInventorySection.Hand, slot: 4);
        AddOwnedItem(run, cashbackTpl, "itm_cashback", CardTier.Gold, EInventorySection.Stash, slot: 0);

        RunState.CardEntry? fuseTarget = null;
        CardTier shopTier = CardTier.Gold;
        if (isFusion)
        {
            // 同名金阶物品在手牌，买入货架同名金阶卡将进入 OnSelectItem 融合分支（升至 Diamond）
            fuseTarget = AddOwnedItem(run, shopItemTpl, "itm_fuse_target", CardTier.Gold, EInventorySection.Hand, slot: 6);
        }

        // 预置已花 40 金（2 次重掷）
        Assert.Null(engine.Handle(new RerollCommand()).Error);
        Assert.Null(engine.Handle(new RerollCommand()).Error);
        Assert.Equal(60, run.PlayerAttributes[EPlayerAttributeType.Gold]);
        Assert.Equal(40.0, bootsEntry.CoreCard!.GetAttribute("Custom_1"), precision: 3);

        var shelfEntry = AddShelfItem(run, shopItemTpl, "shop_cb_item", shopTier, buyPrice);
        var buyOut = engine.Handle(new SelectItemCommand
        {
            InstanceId = new InstanceId(shelfEntry.InstanceId),
            Section = EInventorySection.Hand,
            TargetSockets = [EContainerSocketId.Socket_8],
        });
        Assert.Null(buyOut.Error);

        // 余额精确等于 60 - buyPrice + cashbackGold
        Assert.Equal(60 - buyPrice + cashbackGold, run.PlayerAttributes[EPlayerAttributeType.Gold]);
        if (isFusion)
            Assert.Equal(ETier.Diamond, fuseTarget!.Tier);

        // 核心验收：同帧返金绝不抵消 Gold Loss，Bootstraps 吃满 buyPrice=15（40 + 15 = 55）升级 lowItemEntry 且精准余 5！
        Assert.Equal(ETier.Silver, lowItemEntry.Tier);
        Assert.Equal(CardTier.Silver, lowItemEntry.CoreCard!.Tier);
        Assert.Contains(buyOut.Events, e =>
            e is GameSimEventCardUpgraded u &&
            u.InstanceId == lowItemEntry.InstanceId &&
            u.NewTier == ETier.Silver);
        Assert.Equal(5.0, bootsEntry.CoreCard.GetAttribute("Custom_1"), precision: 3);
    }

    // =========================================================================
    // 5. Bug 1：买卡触发额外扣金（如 TTriggerOnCardPurchased 扣 5 金）绝不双算
    // =========================================================================

    [Fact]
    public void Bootstraps_BuyItemTriggeringExtraGoldSpend_DoesNotDoubleCountGoldLoss()
    {
        var bootstrapsTpl = Repo.GetCard(BootstrapsId)!;
        var lowItemTpl = FindUpgradeableSmallItem(6);
        var shopItemTpl = FindUpgradeableSmallItem(7);
        var extraSpendTpl = CreateSyntheticOnPurchaseGoldCard(
            "77777777-0001-0001-0001-000000000002", "Synthetic Extra Spend", "Subtract", 5);

        var (run, engine) = CreateShopRun(startingGold: 100, rerollCost: 20, rerollsRemaining: 5);
        var bootsEntry = AddOwnedItem(run, bootstrapsTpl, "itm_boots_extra", CardTier.Gold, EInventorySection.Hand, slot: 0);
        var lowItemEntry = AddOwnedItem(run, lowItemTpl, "itm_low_extra", CardTier.Bronze, EInventorySection.Hand, slot: 4);
        AddOwnedItem(run, extraSpendTpl, "itm_extra_spend", CardTier.Gold, EInventorySection.Stash, slot: 0);

        // 先重掷 1 次花 20 金 -> Custom_1 = 20
        Assert.Null(engine.Handle(new RerollCommand()).Error);
        Assert.Equal(80, run.PlayerAttributes[EPlayerAttributeType.Gold]);
        Assert.Equal(20.0, bootsEntry.CoreCard!.GetAttribute("Custom_1"), precision: 3);

        // 买入 15 金商品 + 购买触发额外扣 5 金（实花 20 金）：
        // 累计应精确为 20 + 15 + 5 = 40（< 50，绝不可双算成 45 或 55 提前升阶！）
        var shelf1 = AddShelfItem(run, shopItemTpl, "shop_extra_1", CardTier.Gold, buyPrice: 15);
        var out1 = engine.Handle(new SelectItemCommand
        {
            InstanceId = new InstanceId(shelf1.InstanceId),
            Section = EInventorySection.Hand,
            TargetSockets = [EContainerSocketId.Socket_6],
        });
        Assert.Null(out1.Error);
        Assert.Equal(60, run.PlayerAttributes[EPlayerAttributeType.Gold]);
        Assert.Equal(ETier.Bronze, lowItemEntry.Tier);
        Assert.Equal(40.0, bootsEntry.CoreCard.GetAttribute("Custom_1"), precision: 3);

        // 再买一件 10 金商品 + 额外扣 5 金（实花 15 金）：40 + 15 = 55 >= 50 -> 精确升 1 阶且余 5！
        var shopItemTpl2 = FindUpgradeableSmallItem(8);
        var shelf2 = AddShelfItem(run, shopItemTpl2, "shop_extra_2", CardTier.Gold, buyPrice: 10);
        var out2 = engine.Handle(new SelectItemCommand
        {
            InstanceId = new InstanceId(shelf2.InstanceId),
            Section = EInventorySection.Hand,
            TargetSockets = [EContainerSocketId.Socket_7],
        });
        Assert.Null(out2.Error);
        Assert.Equal(45, run.PlayerAttributes[EPlayerAttributeType.Gold]);
        Assert.Equal(ETier.Silver, lowItemEntry.Tier);
        Assert.Equal(5.0, bootsEntry.CoreCard.GetAttribute("Custom_1"), precision: 3);
    }

    // =========================================================================
    // 6. Bug 1：买技能（常规购买 & 技能融合）扣金与同步返金正确推进 Bootstraps
    // =========================================================================

    [Theory]
    [InlineData(false)] // 常规新买技能 + 同步全额返金
    [InlineData(true)]  // 同名同阶技能融合 + 同步全额返金
    public void Bootstraps_BuySkillAndSkillFuse_WithSameFrameCashback_StillAdvancesBootstrapsAndUpgrades(bool isFusion)
    {
        var bootstrapsTpl = Repo.GetCard(BootstrapsId)!;
        var lowItemTpl = FindUpgradeableSmallItem(9);
        var skillTpl = FindUpgradeableSkill();
        var cashbackTpl = CreateSyntheticOnPurchaseGoldCard(
            "77777777-0001-0001-0001-000000000003", "Synthetic Skill Cashback", "Add", 15);

        var (run, engine) = CreateShopRun(startingGold: 100, rerollCost: 20, rerollsRemaining: 5);
        var bootsEntry = AddOwnedItem(run, bootstrapsTpl, "itm_boots_skl", CardTier.Gold, EInventorySection.Hand, slot: 0);
        var lowItemEntry = AddOwnedItem(run, lowItemTpl, "itm_low_skl", CardTier.Bronze, EInventorySection.Hand, slot: 4);
        AddOwnedItem(run, cashbackTpl, "itm_skl_cb", CardTier.Gold, EInventorySection.Stash, slot: 0);

        RunState.CardEntry? existingSkill = null;
        if (isFusion)
        {
            var ownedSkCore = new CardInstance(skillTpl, CardTier.Silver, null, "skl_owned_silver");
            existingSkill = new RunState.CardEntry
            {
                InstanceId = "skl_owned_silver",
                TemplateId = Guid.Parse(skillTpl.Id),
                Type = ECardType.Skill,
                Size = ECardSize.Medium,
                Tier = ETier.Silver,
                Owner = ECombatantId.Player,
                State = ECardState.Alive,
                CoreCard = ownedSkCore,
            };
            run.Cards[existingSkill.InstanceId] = existingSkill;
        }

        // 先花 40 金
        Assert.Null(engine.Handle(new RerollCommand()).Error);
        Assert.Null(engine.Handle(new RerollCommand()).Error);
        Assert.Equal(40.0, bootsEntry.CoreCard!.GetAttribute("Custom_1"), precision: 3);

        // 货架放置售价 15 金的银阶技能并购买
        var shelfSkCore = new CardInstance(skillTpl, CardTier.Silver, null, "skl_shelf_15");
        shelfSkCore.BaseAttributes["BuyPrice"] = 15;
        var shelfSk = new RunState.CardEntry
        {
            InstanceId = "skl_shelf_15",
            TemplateId = Guid.Parse(skillTpl.Id),
            Type = ECardType.Skill,
            Size = ECardSize.Medium,
            Tier = ETier.Silver,
            Owner = null,
            State = ECardState.Alive,
            CoreCard = shelfSkCore,
        };
        shelfSk.Attributes[ECardAttributeType.BuyPrice] = 15;
        run.Cards[shelfSk.InstanceId] = shelfSk;
        run.SelectionSet.Add(shelfSk.InstanceId);

        var skOut = engine.Handle(new SelectItemCommand
        {
            InstanceId = new InstanceId(shelfSk.InstanceId),
        });
        Assert.Null(skOut.Error);

        // 同步全额返金 15 金后余额仍为 60，但 Bootstraps 依然推进 15 金（40+15=55）触发升级且余 5！
        Assert.Equal(60, run.PlayerAttributes[EPlayerAttributeType.Gold]);
        if (isFusion)
            Assert.Equal(ETier.Gold, existingSkill!.Tier);
        Assert.Equal(ETier.Silver, lowItemEntry.Tier);
        Assert.Contains(skOut.Events, e =>
            e is GameSimEventCardUpgraded u &&
            u.InstanceId == lowItemEntry.InstanceId &&
            u.NewTier == ETier.Silver);
        Assert.Equal(5.0, bootsEntry.CoreCard.GetAttribute("Custom_1"), precision: 3);
    }

    // =========================================================================
    // 7. Bug 1：奇遇步骤满槽溢出 —— OverflowAutoSell 仍计入 Bootstraps 且触发 Gold Gain；OverflowPaidRefund 不误计
    // =========================================================================

    [Fact]
    public void Bootstraps_EncounterStepOverflow_AutoSellCountsAsSpendWhilePaidRefundDoesNot()
    {
        var bootstrapsTpl = Repo.GetCard(BootstrapsId)!;
        var lowItemTpl = FindUpgradeableSmallItem(10);
        var fillerTpl = FindUpgradeableSmallItem(11);
        var gainTrackerTpl = CreateSyntheticGoldGainTrackerItem("77777777-0001-0001-0001-000000000004");

        // 选取一件 Pygmalien/Common 且具有正向权威卖价的物品用于 OverflowAutoSell，及原生零卖价口香糖球用于 OverflowPaidRefund
        var sellableSpawnTpl = Repo.AlwaysSpawnableItems.First(c =>
            c.CardSize == CardSize.Small &&
            Guid.TryParse(c.Id, out _) &&
            !string.Equals(c.Id, BootstrapsId, StringComparison.OrdinalIgnoreCase) &&
            (c.Heroes.Contains("Pygmalien", StringComparer.OrdinalIgnoreCase) ||
             c.Heroes.Contains("Common", StringComparer.OrdinalIgnoreCase)) &&
            c.Tiers != null &&
            c.Tiers.ContainsKey("Gold"));
        var probeCore = new CardInstance(sellableSpawnTpl, CardTier.Gold, null, "probe_sellable");
        var probeEntry = new RunState.CardEntry
        {
            InstanceId = "probe_sellable",
            TemplateId = Guid.Parse(sellableSpawnTpl.Id),
            Type = ECardType.Item,
            Size = ShopEngine.ParseSize(sellableSpawnTpl.Size),
            Tier = ETier.Gold,
            CoreCard = probeCore,
        };
        int expectedSellGold = RunState.ResolveAuthoritativeSellPrice(probeEntry, probeCore, Repo.GameMode.StandardPrices, null);
        Assert.True(expectedSellGold > 0, $"预期所选 Pygmalien 金阶卡具备正向卖价，实际={expectedSellGold}");
        // 使买价精确等于自动折卖卖价（净金币差严格为 0！），直观验证 OverflowAutoSell 绝不抵消真实 buyPrice
        int stepBuyPrice = expectedSellGold;
        const string gumballId = "6d6199b4-82a4-441d-9329-f4164737ac6b";
        Assert.NotNull(Repo.GetCard(gumballId));

        CardTemplate MakeSpawnStepTpl(string stepId, string spawnTargetId, string? fixedTier = null)
        {
            string behaviorsJson = fixedTier != null
                ? $$"""[{"$type":"TSpawnBehaviorIgnoreHero"},{"$type":"TSpawnBehaviorFixedTier","Tier":"{{fixedTier}}"}]"""
                : """[{"$type":"TSpawnBehaviorIgnoreHero"}]""";
            return new()
            {
                Id = stepId,
                InternalName = "Spawn Overflow Step",
                Type = "EncounterStep",
                Abilities = new Dictionary<string, AbilityDefinition>
                {
                    ["0"] = new AbilityDefinition
                    {
                        Id = "0",
                        Trigger = ParseRule("""{"$type":"TTriggerOnCardSelected"}"""),
                        Action = ParseRule($$"""
                            {
                                "$type": "TActionGameSpawnCards",
                                "SpawnContext": {
                                    "$type": "TSpawnContextQuery",
                                    "SelectionMethod": "Sequential",
                                    "Limit": { "$type": "TFixedValue", "Value": 1.0 },
                                    "Behaviors": {{behaviorsJson}},
                                    "Groups": [{
                                        "$type": "TSpawnGroup",
                                        "Filters": [{ "$type": "TSpawnFilterIdList", "Ids": ["{{spawnTargetId}}"] }],
                                        "SelectionMethod": "Sequential",
                                        "Limit": { "$type": "TFixedValue", "Value": 1.0 }
                                    }]
                                }
                            }
                            """),
                    },
                },
            };
        }

        void FillHandAndStash(RunState run, out RunState.CardEntry bootsEntry, out RunState.CardEntry lowEntry, out RunState.CardEntry gainTrackerEntry)
        {
            // 按 Bootstraps 实际槽宽占满 Hand 10 格与 Stash 10 格（全部 filler 为 Gold 阶，避免抢占 Gold Bootstraps 的升级目标）
            bootsEntry = AddOwnedItem(run, bootstrapsTpl, "itm_ovf_boots", CardTier.Gold, EInventorySection.Hand, slot: 0);
            int nextSlot = bootsEntry.CoreCard!.SlotWidth;
            lowEntry = AddOwnedItem(run, lowItemTpl, "itm_ovf_low", CardTier.Bronze, EInventorySection.Hand, slot: nextSlot);
            nextSlot += lowEntry.CoreCard!.SlotWidth;
            gainTrackerEntry = AddOwnedItem(run, gainTrackerTpl, "itm_ovf_tracker", CardTier.Gold, EInventorySection.Hand, slot: nextSlot);
            nextSlot += gainTrackerEntry.CoreCard!.SlotWidth;
            for (int s = nextSlot; s < 10; s++)
                AddOwnedItem(run, fillerTpl, $"itm_ovf_h_{s}", CardTier.Gold, EInventorySection.Hand, slot: s);
            for (int s = 0; s < 10; s++)
                AddOwnedItem(run, fillerTpl, $"itm_ovf_s_{s}", CardTier.Gold, EInventorySection.Stash, slot: s);
        }

        // (A) OverflowAutoSell：付费 stepBuyPrice 生成等卖价金卡，满槽自动折卖后净余额不变（60->60），但 Bootstraps 仍吃满支出并升阶且触发 Gold Gain
        {
            int preSpend = Math.Max(0, 50 - stepBuyPrice + 1);
            var (run, engine) = CreateShopRun(startingGold: 120, rerollCost: preSpend, rerollsRemaining: 5);
            FillHandAndStash(run, out var bootsEntry, out var lowEntry, out var gainTrackerEntry);

            if (preSpend > 0)
                Assert.Null(engine.Handle(new RerollCommand()).Error);
            int goldBeforeStep = run.PlayerAttributes[EPlayerAttributeType.Gold];
            Assert.Equal(preSpend, bootsEntry.CoreCard!.GetAttribute("Custom_1"), precision: 3);

            var stepTpl = MakeSpawnStepTpl("77777777-0002-0002-0002-000000000001", sellableSpawnTpl.Id, fixedTier: "Gold");
            var stepEntry = new RunState.CardEntry
            {
                InstanceId = "stp_ovf_autosell",
                TemplateId = Guid.Parse(stepTpl.Id),
                Type = ECardType.EncounterStep,
                Size = ECardSize.Medium,
                Tier = ETier.Bronze,
                Owner = null,
                State = ECardState.Alive,
                CoreCard = new CardInstance(stepTpl, CardTier.Bronze, null, "stp_ovf_autosell"),
            };
            stepEntry.Attributes[ECardAttributeType.BuyPrice] = stepBuyPrice;
            run.SelectionSet.Clear();
            run.Cards[stepEntry.InstanceId] = stepEntry;
            run.SelectionSet.Add(stepEntry.InstanceId);

            var outAutoSell = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(stepEntry.InstanceId) });
            Assert.Null(outAutoSell.Error);

            int finalGold = run.PlayerAttributes[EPlayerAttributeType.Gold];
            int autoSoldGold = finalGold - (goldBeforeStep - stepBuyPrice);
            Assert.True(autoSoldGold > 0, $"预期触发 OverflowAutoSell 正向入账，实际 autoSoldGold={autoSoldGold}");

            // 核心验收：自动折卖返金绝不抵消 stepBuyPrice 支出 -> Bootstraps 升阶且精准留余；同时 Gold Gain 监听器收到 autoSoldGold！
            int expectedRemainder = (preSpend + stepBuyPrice) - 50;
            Assert.Equal(ETier.Silver, lowEntry.Tier);
            Assert.Contains(outAutoSell.Events, e =>
                e is GameSimEventCardUpgraded u &&
                u.InstanceId == lowEntry.InstanceId &&
                u.NewTier == ETier.Silver);
            Assert.Equal(expectedRemainder, bootsEntry.CoreCard.GetAttribute("Custom_1"), precision: 3);
            Assert.Equal(autoSoldGold, gainTrackerEntry.CoreCard!.GetAttribute("Custom_1"), precision: 3);
        }

        // (B) OverflowPaidRefund：付费 stepBuyPrice 生成零卖价口香糖球，满槽退费后余额不变 -> 不计入 Bootstraps，不误触发 Gold Gain
        {
            int preSpend = Math.Max(0, 50 - stepBuyPrice + 1);
            var (run, engine) = CreateShopRun(startingGold: 120, rerollCost: preSpend, rerollsRemaining: 5);
            FillHandAndStash(run, out var bootsEntry, out var lowEntry, out var gainTrackerEntry);

            if (preSpend > 0)
                Assert.Null(engine.Handle(new RerollCommand()).Error);
            int goldBeforeStep = run.PlayerAttributes[EPlayerAttributeType.Gold];
            Assert.Equal(preSpend, bootsEntry.CoreCard!.GetAttribute("Custom_1"), precision: 3);

            var stepTpl = MakeSpawnStepTpl("77777777-0002-0002-0002-000000000002", gumballId);
            var stepEntry = new RunState.CardEntry
            {
                InstanceId = "stp_ovf_refund",
                TemplateId = Guid.Parse(stepTpl.Id),
                Type = ECardType.EncounterStep,
                Size = ECardSize.Medium,
                Tier = ETier.Bronze,
                Owner = null,
                State = ECardState.Alive,
                CoreCard = new CardInstance(stepTpl, CardTier.Bronze, null, "stp_ovf_refund"),
            };
            stepEntry.Attributes[ECardAttributeType.BuyPrice] = stepBuyPrice;
            run.SelectionSet.Clear();
            run.Cards[stepEntry.InstanceId] = stepEntry;
            run.SelectionSet.Add(stepEntry.InstanceId);

            var outRefund = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(stepEntry.InstanceId) });
            Assert.Null(outRefund.Error);

            // 全额退费：金币维持 goldBeforeStep，Bootstraps 保持 preSpend 不升阶，Gold Gain 保持 0
            Assert.Equal(goldBeforeStep, run.PlayerAttributes[EPlayerAttributeType.Gold]);
            Assert.Equal(ETier.Bronze, lowEntry.Tier);
            Assert.Equal(preSpend, bootsEntry.CoreCard.GetAttribute("Custom_1"), precision: 3);
            Assert.Equal(0.0, gainTrackerEntry.CoreCard!.GetAttribute("Custom_1"), precision: 3);
        }
    }

    // =========================================================================
    // 8. Diamond Bootstraps 在 Stash 中通过 RunEngine.Handle(SelectItemCommand) 满 50 金升级手牌/背包金卡并传递附魔
    // =========================================================================

    [Theory]
    [InlineData(EInventorySection.Hand)]
    [InlineData(EInventorySection.Stash)]
    public void Bootstraps_DiamondInStash_SelectItemCommandCrosses50Gold_UpgradesGoldItemAndInheritsEnchantment(
        EInventorySection targetSection)
    {
        var bootstrapsTpl = Repo.GetCard(BootstrapsId)!;
        // 选取支持 Fiery 附魔且具备 Gold/Diamond 阶的小件物品
        var enchantableGoldTpl = Repo.AlwaysSpawnableItems.First(c =>
            c.CardSize == CardSize.Small &&
            Guid.TryParse(c.Id, out _) &&
            !string.Equals(c.Id, BootstrapsId, StringComparison.OrdinalIgnoreCase) &&
            c.Tiers != null &&
            c.Tiers.ContainsKey("Gold") &&
            c.Tiers.ContainsKey("Diamond") &&
            c.Enchantments != null &&
            c.Enchantments.ContainsKey("Fiery"));
        var shopItemTpl = FindUpgradeableSmallItem(13);

        var (run, engine) = CreateShopRun(startingGold: 120, rerollCost: 20, rerollsRemaining: 5);
        // 钻阶 Bootstraps 放在 Stash 且带永久 Fiery 附魔
        var bootsEntry = AddOwnedItem(run, bootstrapsTpl, "itm_stash_diamond_boots", CardTier.Diamond, EInventorySection.Stash, slot: 0);
        bootsEntry.CoreCard!.ApplyEnchantment("Fiery", DurationTarget.Permanent, preventOverride: false);
        bootsEntry.Enchantment = EEnchantmentType.Fiery;

        // 目标金阶卡放在 Hand 或 Stash（无附魔）
        var targetGoldEntry = AddOwnedItem(
            run,
            enchantableGoldTpl,
            "itm_target_gold_ench",
            CardTier.Gold,
            targetSection,
            slot: targetSection == EInventorySection.Stash ? 4 : 0);
        Assert.Null(targetGoldEntry.Enchantment);

        // 货架放一件 Diamond 阶（不可被 Bootstraps 选中）售价 55 金的物品，经 SelectItemCommand 单次消费直接跨 50 金！
        var shelfEntry = AddShelfItem(run, shopItemTpl, "shop_diamond_55", CardTier.Diamond, buyPrice: 55);
        var buyOut = engine.Handle(new SelectItemCommand
        {
            InstanceId = new InstanceId(shelfEntry.InstanceId),
            Section = EInventorySection.Hand,
            TargetSockets = [EContainerSocketId.Socket_6],
        });
        Assert.Null(buyOut.Error);
        Assert.Equal(65, run.PlayerAttributes[EPlayerAttributeType.Gold]);

        // 核心验收：金卡升级为 Diamond + 下发 CardUpgraded + 继承 Bootstraps 的 Fiery 附魔并下发 CardEnchanted + Custom_1 余 5！
        Assert.Equal(ETier.Diamond, targetGoldEntry.Tier);
        Assert.Equal(CardTier.Diamond, targetGoldEntry.CoreCard!.Tier);
        Assert.Equal(EEnchantmentType.Fiery, targetGoldEntry.Enchantment);
        Assert.Equal("Fiery", targetGoldEntry.CoreCard.Enchantment);
        Assert.Contains(buyOut.Events, e =>
            e is GameSimEventCardUpgraded u &&
            u.InstanceId == targetGoldEntry.InstanceId &&
            u.NewTier == ETier.Diamond);
        Assert.Contains(buyOut.Events, e =>
            e is GameSimEventCardEnchanted en &&
            en.InstanceId == targetGoldEntry.InstanceId &&
            en.EnchantmentType == EEnchantmentType.Fiery &&
            !en.IsReverted);
        Assert.Equal(5.0, bootsEntry.CoreCard.GetAttribute("Custom_1"), precision: 3);
    }

    // =========================================================================
    // 9. 端到端 Bug 2 + 附魔继承：经 RunEngine.Handle(SelectItemCommand) 单次消费跨 ≥100 金
    //    同帧连升手牌 + 背包 2 件金卡至钻石阶并同时传递附魔，验证完整下发 2×CardUpgraded + 2×CardEnchanted 与精准留余
    // =========================================================================

    [Fact]
    public void Bootstraps_DiamondInStash_SingleSelectItemCommandOver100Gold_UpgradesTwoGoldItemsWithEnchantmentAndEmitsBothEvents()
    {
        var bootstrapsTpl = Repo.GetCard(BootstrapsId)!;
        var enchantableGoldTpls = Repo.AlwaysSpawnableItems
            .Where(c =>
                c.CardSize == CardSize.Small &&
                Guid.TryParse(c.Id, out _) &&
                !string.Equals(c.Id, BootstrapsId, StringComparison.OrdinalIgnoreCase) &&
                c.Tiers != null &&
                c.Tiers.ContainsKey("Gold") &&
                c.Tiers.ContainsKey("Diamond") &&
                c.Enchantments != null &&
                c.Enchantments.ContainsKey("Fiery"))
            .Take(2)
            .ToList();
        Assert.Equal(2, enchantableGoldTpls.Count);
        var shopItemTpl = FindUpgradeableSmallItem(14);

        var (run, engine) = CreateShopRun(startingGold: 200, rerollCost: 20, rerollsRemaining: 5);
        var bootsEntry = AddOwnedItem(run, bootstrapsTpl, "itm_stash_diamond_boots_115", CardTier.Diamond, EInventorySection.Stash, slot: 0);
        bootsEntry.CoreCard!.ApplyEnchantment("Fiery", DurationTarget.Permanent, preventOverride: false);
        bootsEntry.Enchantment = EEnchantmentType.Fiery;

        // 手牌与背包各放 1 件无附魔金卡（Diamond Bootstraps 每跨 50 金升 1 件金卡至 Diamond，升完后该卡不再满足 Gold 筛选，必连升两件）
        var handGoldEntry = AddOwnedItem(run, enchantableGoldTpls[0], "itm_e2e_hand_gold", CardTier.Gold, EInventorySection.Hand, slot: 0);
        var stashGoldEntry = AddOwnedItem(run, enchantableGoldTpls[1], "itm_e2e_stash_gold", CardTier.Gold, EInventorySection.Stash, slot: 4);
        Assert.Null(handGoldEntry.Enchantment);
        Assert.Null(stashGoldEntry.Enchantment);

        // 货架放一件 Diamond 阶售价 115 金的物品：单次 SelectItemCommand 跨越 2 档 50 金，应连升 2 件并余 15！
        var shelfEntry = AddShelfItem(run, shopItemTpl, "shop_diamond_115", CardTier.Diamond, buyPrice: 115);
        var buyOut = engine.Handle(new SelectItemCommand
        {
            InstanceId = new InstanceId(shelfEntry.InstanceId),
            Section = EInventorySection.Hand,
            TargetSockets = [EContainerSocketId.Socket_6],
        });
        Assert.Null(buyOut.Error);
        Assert.Equal(85, run.PlayerAttributes[EPlayerAttributeType.Gold]);

        // 核心验收：2 件金卡全部升级为 Diamond 且均继承 Fiery 附魔
        Assert.Equal(ETier.Diamond, handGoldEntry.Tier);
        Assert.Equal(CardTier.Diamond, handGoldEntry.CoreCard!.Tier);
        Assert.Equal(EEnchantmentType.Fiery, handGoldEntry.Enchantment);
        Assert.Equal("Fiery", handGoldEntry.CoreCard.Enchantment);

        Assert.Equal(ETier.Diamond, stashGoldEntry.Tier);
        Assert.Equal(CardTier.Diamond, stashGoldEntry.CoreCard!.Tier);
        Assert.Equal(EEnchantmentType.Fiery, stashGoldEntry.Enchantment);
        Assert.Equal("Fiery", stashGoldEntry.CoreCard.Enchantment);

        // 协议事件验收：发往客户端的 Outcome.Events 完整包含 2 个 GameSimEventCardUpgraded 与 2 个 GameSimEventCardEnchanted
        var upgradedEvents = buyOut.Events.OfType<GameSimEventCardUpgraded>().ToList();
        Assert.Equal(2, upgradedEvents.Count);
        Assert.Contains(upgradedEvents, u => u.InstanceId == handGoldEntry.InstanceId && u.NewTier == ETier.Diamond);
        Assert.Contains(upgradedEvents, u => u.InstanceId == stashGoldEntry.InstanceId && u.NewTier == ETier.Diamond);

        var enchantedEvents = buyOut.Events.OfType<GameSimEventCardEnchanted>().Where(e => !e.IsReverted).ToList();
        Assert.Equal(2, enchantedEvents.Count);
        Assert.Contains(enchantedEvents, en => en.InstanceId == handGoldEntry.InstanceId && en.EnchantmentType == EEnchantmentType.Fiery);
        Assert.Contains(enchantedEvents, en => en.InstanceId == stashGoldEntry.InstanceId && en.EnchantmentType == EEnchantmentType.Fiery);

        // 余数验收：115 - 50 - 50 = 15
        Assert.Equal(15.0, bootsEntry.CoreCard.GetAttribute("Custom_1"), precision: 3);
        Assert.Equal(15, bootsEntry.Attributes.GetValueOrDefault(ECardAttributeType.Custom_1, -1));
    }
}
