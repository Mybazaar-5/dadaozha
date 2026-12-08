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
}
