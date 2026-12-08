using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Mods;
using BazaarCore.Runtime;
using BazaarCore.Tests.TestInfrastructure;
using BazaarGameShared.Domain.Core;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarGameShared.Infra.Commands;
using BazaarGameShared.Infra.Messages;
using BazaarGameShared.Infra.Messages.GameSimEvents;
using BazaarServer.Data;
using BazaarServer.Game;
using BazaarServer.Mods;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// 专项回归测试：
/// 1. 商店已有物品严格同级限制（Hand + Stash、Day 6+ 高阶池、固定品阶商人、刷新 Reroll、同名多阶持有、买同级融合升级）；
/// 2. 四叶草（Lucky Clover）在发牌后合法升阶货架同级物品并同步更新买价（不误伤、且排除 Curio/Goldie/Luxe/Silvia）；
/// 3. 收购溢价商人（Quixel 大+3 / Midsworth 中+2 / Barkun 小+1 / Laurel 玩具+1）手牌+储藏箱卡面售价同步、实际卖出金币结算与离店回落；
/// 4. 预设启用 Mod 经 ServerModHost.ToggleMod 禁用后立即热卸载、持久化至 mods_state.json、重启保持关闭，以及工坊前端启停开关校验。
/// </summary>
[Collection("GlobalStaticState")]
public sealed class ShopSameTierCloverBuybackAndWorkshopTests
{
    private const string CutlassId = "1b955b8d-0ea6-4437-935c-d588be5898c1";       // Medium, Bronze, Weapon (Vanessa)
    private const string NarwhalId = "00e3a7ff-af5e-47ce-a2c0-2d4ec31ac7d7";       // Small, Bronze, Weapon/Friend (Vanessa)
    private const string PowderHornId = "03e4c71d-5317-4c35-a0fb-5348356edc03";    // Small, Bronze, Tool (Vanessa)
    private const string RifleId = "1dcc7604-4f84-46e9-bbd1-2456317ec0ed";         // Medium, Bronze, Weapon (Vanessa)
    private const string PortId = "17b00db1-57cd-40f1-ac4a-302915939b97";          // Large, Silver, Property/Aquatic (Vanessa)
    private const string PetRockId = "0abf14a3-8a87-4c87-a7a9-793a3fa3d4db";       // Small, Bronze, Toy/Weapon/Friend (Vanessa)
    private const string PinataId = "08d9f6b5-c5ab-4e5b-8c1e-9a5edebb8618";        // Medium, Bronze, Toy
    private const string LuckyCloverId = "bf232612-7129-43ec-9a1d-bcd83509a9fb";   // Small, Bronze, Lucky Clover

    private const string AilaMerchantId = "dc12f4bd-6c33-41f0-b7ad-d62a0be09a47";      // Bronze Merchant (Weapons)
    private const string MittelMerchantId = "912c8b09-3b76-4aa1-8e21-245e0dfb5046";    // Bronze Merchant (Medium)
    private const string GoldieMerchantId = "1f72700a-fe11-4792-8a47-9e52b9387f29";    // Gold-only Merchant
    private const string SilviaMerchantId = "ec81a27c-590c-43a1-a353-804a23b5e5d9";    // Silver-only Merchant
    private const string CurioMerchantId = "c6cffe25-8e94-4a7b-a821-3e3c7093333b";     // Bronze-only Merchant (Common)

    private const string BarkunMerchantId = "8f0aea10-9894-4ded-a726-72b23142589c";    // Buys Small at +1 value
    private const string MidsworthMerchantId = "b8f55bb0-536e-4d5f-a328-d38f88c6d479"; // Buys Medium at +2 value
    private const string QuixelMerchantId = "323e2c05-f077-4774-84a5-9e89d8d1c9b9";    // Buys Large at +3 value
    private const string LaurelMerchantId = "a8c54f28-4d97-49fc-8186-0ab412d3577a";    // Buys Toys at +1 value

    private static (RunState Run, RunEngine Engine) CreateStartedEngine(
        EHero hero = EHero.Vanessa,
        int gold = 200,
        int day = 1,
        int hour = 1,
        int seed = 8801)
    {
        var fx = SharedGameDataFixture.Shared;
        var run = new RunState
        {
            RunId = "shop_fix_" + Guid.NewGuid().ToString("N")[..8],
            GameModeId = fx.Pool.DefaultGameModeId,
            Hero = hero,
            PlayMode = EPlayMode.Unranked,
            RngSeed = seed,
            CustomRules = new CustomRunRuleSet { StartingGold = gold },
        };
        var engine = new RunEngine(run, fx.Pool, fx.CreateMonstersCopy(), fx.LevelUps, fx.Mode, fx.Repo, fx.Ghosts);
        Assert.Null(engine.StartRun().Error);

        // 收敛至 Choice 状态
        int safety = 0;
        while (run.State != ERunState.Choice && safety++ < 20)
        {
            if (run.SelectionRules.CanExit)
                Assert.Null(engine.Handle(new ExitCurrentStateCommand()).Error);
            else if (run.SelectionSet.Count > 0)
            {
                string firstId = run.SelectionSet[0];
                var c = run.Cards[firstId];
                INetCommand cmd = c.Type == ECardType.Skill
                    ? new SelectSkillCommand { InstanceId = new InstanceId(firstId) }
                    : new SelectItemCommand { InstanceId = new InstanceId(firstId) };
                Assert.Null(engine.Handle(cmd).Error);
            }
        }

        run.Day = (uint)day;
        run.Hour = (uint)hour;
        run.UnlockedSlots = 0b1111111111;
        run.HandGrid.UnlockedMask = 0b1111111111;
        return (run, engine);
    }

    private static RunState.CardEntry AddOwnedItem(
        RunState run,
        string templateId,
        EInventorySection section,
        int slot,
        ETier tier = ETier.Bronze)
    {
        var fx = SharedGameDataFixture.Shared;
        var coreTpl = fx.Repo.GetCard(templateId) ?? throw new InvalidOperationException($"缺失模板 {templateId}");
        var poolTpl = fx.Pool.Get(templateId);
        string instId = "own_" + Guid.NewGuid().ToString("N")[..8];
        var coreCard = new CardInstance(coreTpl, ShopEngine.ToCoreTier(tier), null, instId)
        {
            StartSlot = slot,
        };
        var entry = new RunState.CardEntry
        {
            InstanceId = instId,
            TemplateId = Guid.Parse(templateId),
            Type = ECardType.Item,
            Size = ShopEngine.ParseSize(coreTpl.Size),
            Tier = tier,
            Owner = ECombatantId.Player,
            Section = section,
            Socket = (EContainerSocketId)slot,
            State = ECardState.Alive,
        };
        entry.BindAlignedCoreCard(coreCard);
        RunState.PopulateMetaFromTemplate(entry, poolTpl, coreTpl);
        run.SyncEntryFromCoreCardAndDiff(entry, fx.Repo.GameMode.StandardPrices, emitAuraRefreshEvent: false);
        entry.Attributes[ECardAttributeType.SellPrice] = run.ResolveAuthoritativeSellPrice(entry, fx.Repo.GameMode.StandardPrices);
        run.Cards[instId] = entry;
        var grid = section == EInventorySection.Hand ? run.HandGrid : run.StashGrid;
        Assert.True(grid.TryPlaceOrShift(coreCard, slot), $"无法放置 {coreTpl.InternalName} 到 {section}:{slot}");
        entry.Socket = (EContainerSocketId)Math.Clamp(coreCard.StartSlot, 0, 9);
        return entry;
    }

    private static RunState.CardEntry InjectChoiceEncounter(RunState run, string encounterId)
    {
        var fx = SharedGameDataFixture.Shared;
        var tpl = fx.Pool.Get(encounterId) ?? throw new InvalidOperationException($"缺失遭遇 {encounterId}");
        var shop = new ShopEngine(run, fx.Pool, fx.Repo);
        var entry = shop.CreateEncounterCandidate(tpl, ECardType.EventEncounter, "enc");
        run.State = ERunState.Choice;
        run.SelectionSet.Clear();
        run.Cards[entry.InstanceId] = entry;
        run.SelectionSet.Add(entry.InstanceId);
        return entry;
    }

    [Fact(DisplayName = "ShopSameTier_OwnedBronzeItem_NeverSpawnsSilverOrHigherOnDay6OrHighTierMerchants")]
    public void ShopSameTier_OwnedBronzeItem_NeverSpawnsSilverOrHigherOnDay6OrHighTierMerchants()
    {
        var fx = SharedGameDataFixture.Shared;

        // 1. 直接验证 IsBlockedByOwnedMaxTiers 严格同级语义
        var map = new Dictionary<string, CardTier>(StringComparer.OrdinalIgnoreCase)
        {
            [CutlassId] = CardTier.Bronze,
            [RifleId] = CardTier.Silver,
            [NarwhalId] = CardTier.Diamond,
        };
        Assert.False(ShopEngine.IsBlockedByOwnedMaxTiers(CutlassId, CardTier.Bronze, map));
        Assert.True(ShopEngine.IsBlockedByOwnedMaxTiers(CutlassId, CardTier.Silver, map));
        Assert.True(ShopEngine.IsBlockedByOwnedMaxTiers(CutlassId, CardTier.Gold, map));
        Assert.True(ShopEngine.IsBlockedByOwnedMaxTiers(CutlassId, CardTier.Diamond, map));

        Assert.True(ShopEngine.IsBlockedByOwnedMaxTiers(RifleId, CardTier.Bronze, map));
        Assert.False(ShopEngine.IsBlockedByOwnedMaxTiers(RifleId, CardTier.Silver, map));
        Assert.True(ShopEngine.IsBlockedByOwnedMaxTiers(RifleId, CardTier.Gold, map));
        Assert.True(ShopEngine.IsBlockedByOwnedMaxTiers(RifleId, CardTier.Diamond, map));

        Assert.True(ShopEngine.IsBlockedByOwnedMaxTiers(NarwhalId, CardTier.Bronze, map));
        Assert.True(ShopEngine.IsBlockedByOwnedMaxTiers(NarwhalId, CardTier.Diamond, map));

        // 2. CardPool.RollShopItems 在 Day 6（Bronze=0%, Silver=95%, Gold=5%）绝不刷出已持有青铜卡的白银/黄金版
        var chances = fx.Pool.CreateTierChances();
        var rng = new Random(12345);
        for (int i = 0; i < 40; i++)
        {
            var rolled = fx.Pool.RollShopItems("Vanessa", day: 6, count: 6, chances, map, archetypeResolver: null, rules: null, rngOverride: rng);
            Assert.DoesNotContain(rolled, r => r.Card.Id.Equals(CutlassId, StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(rolled, r => r.Card.Id.Equals(NarwhalId, StringComparison.OrdinalIgnoreCase));
            foreach (var r in rolled.Where(r => r.Card.Id.Equals(RifleId, StringComparison.OrdinalIgnoreCase)))
                Assert.Equal("Silver", r.Tier);
        }

        // 3. RunEngine 端到端：Hand 持有青铜 Cutlass + Stash 持有青铜 Narwhal，Day 6 进 Aila 并多次 Reroll，绝不刷出银/金/钻同名卡
        for (int trial = 0; trial < 12; trial++)
        {
            var (run, eng) = CreateStartedEngine(EHero.Vanessa, gold: 300, day: 6, hour: 2, seed: 9000 + trial);
            AddOwnedItem(run, CutlassId, EInventorySection.Hand, slot: 0, tier: ETier.Bronze);
            AddOwnedItem(run, NarwhalId, EInventorySection.Stash, slot: 0, tier: ETier.Bronze);

            var aila = InjectChoiceEncounter(run, AilaMerchantId);
            Assert.Null(eng.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(aila.InstanceId) }).Error);

            void AssertShelfRespectsSameTier()
            {
                foreach (string sid in run.SelectionSet)
                {
                    if (!run.Cards.TryGetValue(sid, out var entry) || entry.Owner != null || entry.Type != ECardType.Item)
                        continue;
                    string tplId = RunState.ResolveCoreTemplateId(entry);
                    if (tplId.Equals(CutlassId, StringComparison.OrdinalIgnoreCase) ||
                        tplId.Equals(NarwhalId, StringComparison.OrdinalIgnoreCase))
                    {
                        Assert.Equal(ETier.Bronze, entry.Tier);
                    }
                }
            }

            AssertShelfRespectsSameTier();
            if (run.RerollsRemaining > 0)
            {
                Assert.Null(eng.Handle(new RerollCommand()).Error);
                AssertShelfRespectsSameTier();
            }
        }

        // 4. 固定高阶商店（Goldie 仅售 Gold / Silvia 仅售 Silver）遇到玩家持有青铜卡时，将其从候选池排除而绝不越级售卖
        var (runHigh, engHigh) = CreateStartedEngine(EHero.Vanessa, gold: 300, day: 7, hour: 2, seed: 9101);
        AddOwnedItem(runHigh, CutlassId, EInventorySection.Hand, slot: 0, tier: ETier.Bronze);
        AddOwnedItem(runHigh, RifleId, EInventorySection.Stash, slot: 0, tier: ETier.Bronze);
        foreach (string highMerchId in new[] { SilviaMerchantId, GoldieMerchantId })
        {
            var mCard = InjectChoiceEncounter(runHigh, highMerchId);
            Assert.Null(engHigh.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(mCard.InstanceId) }).Error);
            foreach (string sid in runHigh.SelectionSet)
            {
                if (!runHigh.Cards.TryGetValue(sid, out var entry) || entry.Owner != null || entry.Type != ECardType.Item)
                    continue;
                string tplId = RunState.ResolveCoreTemplateId(entry);
                Assert.NotEqual(CutlassId, tplId);
                Assert.NotEqual(RifleId, tplId);
            }
            Assert.Null(engHigh.Handle(new ExitCurrentStateCommand()).Error);
        }
    }

    [Fact(DisplayName = "ShopSameTier_EarlyDay_OffersSameTierAndFusesUpgrade_MultiCopyRespectsHighestOwned")]
    public void ShopSameTier_EarlyDay_OffersSameTierAndFusesUpgrade_MultiCopyRespectsHighestOwned()
    {
        var fx = SharedGameDataFixture.Shared;

        // 1. Day 1（100% Bronze）限定单卡查询：已有青铜 Cutlass 时可正常生成同级青铜 Cutlass，买进后二合一升白银
        var (run, eng) = CreateStartedEngine(EHero.Vanessa, gold: 100, day: 1, hour: 1, seed: 9201);
        var ownedCutlass = AddOwnedItem(run, CutlassId, EInventorySection.Hand, slot: 0, tier: ETier.Bronze);

        var query = new RuleNode
        {
            Type = "TSpawnContextQuery",
            SelectionMethod = "Random",
            Limit = new RuleNode { Type = "TFixedValue", RawValueNode = JsonSerializer.SerializeToElement(1.0) },
            Groups =
            [
                new RuleNode
                {
                    Type = "TSpawnGroup",
                    Filters = [new RuleNode { Type = "TSpawnFilterIdList", Ids = [CutlassId] }],
                    SelectionMethod = "Random",
                },
            ],
        };
        var ps = new PlayerState("p1", "Vanessa", "Vanessa", 400, 20, 100, 10) { Day = 1, Hour = 1 };
        var ctx = new RuleExecutionContext(fx.Repo, RuleScope.OutOfCombat, ps, null, new Random(7)) { CurrentDay = 1, CurrentHour = 1 };
        var spawned = SpawnQueryEngine.SpawnCards(query, ctx, defaultCountOverride: 1, ownedMaxTiers: run.GetOwnedMaxTiers());
        Assert.Single(spawned);
        Assert.Equal(CardTier.Bronze, spawned[0].Tier);

        // 将生成的同级青铜 Cutlass 放到商店货架并购买，验证二合一升阶为 Silver
        var aila = InjectChoiceEncounter(run, AilaMerchantId);
        Assert.Null(eng.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(aila.InstanceId) }).Error);
        var shop = new ShopEngine(run, fx.Pool, fx.Repo);
        var shelfCutlass = shop.CreateEntryFromCoreInstance(spawned[0], isFree: false);
        run.Cards[shelfCutlass.InstanceId] = shelfCutlass;
        run.SelectionSet.Add(shelfCutlass.InstanceId);

        var buyOut = eng.Handle(new SelectItemCommand { InstanceId = new InstanceId(shelfCutlass.InstanceId) });
        Assert.Null(buyOut.Error);
        Assert.Equal(ETier.Silver, ownedCutlass.Tier);
        Assert.Contains(buyOut.Events, e => e is GameSimEventCardFused f && f.FusedInstanceId == ownedCutlass.InstanceId && f.NewTier == ETier.Silver);

        // 2. 同名多件持有（Bronze + Silver）：GetOwnedMaxTiers 返回 Silver，Day 10（Silver 20%/Gold 70%/Diamond 10%）绝不刷出 Gold/Diamond
        var (runMulti, _) = CreateStartedEngine(EHero.Vanessa, gold: 100, day: 10, hour: 1, seed: 9202);
        AddOwnedItem(runMulti, CutlassId, EInventorySection.Hand, slot: 0, tier: ETier.Bronze);
        AddOwnedItem(runMulti, CutlassId, EInventorySection.Stash, slot: 0, tier: ETier.Silver);
        var ownedMulti = runMulti.GetOwnedMaxTiers();
        Assert.Equal(CardTier.Silver, ownedMulti[CutlassId]);

        var ctxDay10 = new RuleExecutionContext(fx.Repo, RuleScope.OutOfCombat, ps, null, new Random(19)) { CurrentDay = 10, CurrentHour = 1 };
        for (int i = 0; i < 30; i++)
        {
            var rolled = SpawnQueryEngine.SpawnCards(query, ctxDay10, defaultCountOverride: 1, ownedMaxTiers: ownedMulti);
            Assert.Single(rolled);
            Assert.Equal(CardTier.Silver, rolled[0].Tier);
        }
    }

    [Fact(DisplayName = "LuckyClover_UpgradesShelfItemsInStash_UpdatesBuyPrice_AndSkipsExcludedCurio")]
    public void LuckyClover_UpgradesShelfItemsInStash_UpdatesBuyPrice_AndSkipsExcludedCurio()
    {
        var fx = SharedGameDataFixture.Shared;
        bool observedCloverUpgrade = false;

        // 1. 背包持有 Diamond Lucky Clover（80% 概率升级 1~3 张商店货架卡）+ 盘面持有青铜 Cutlass，Day 1（正常 100% Bronze）进入常规商人 Aila
        for (int seed = 9300; seed < 9315 && !observedCloverUpgrade; seed++)
        {
            var (run, eng) = CreateStartedEngine(EHero.Vanessa, gold: 200, day: 1, hour: 1, seed: seed);
            AddOwnedItem(run, CutlassId, EInventorySection.Hand, slot: 0, tier: ETier.Bronze);
            AddOwnedItem(run, LuckyCloverId, EInventorySection.Stash, slot: 0, tier: ETier.Diamond);

            var aila = InjectChoiceEncounter(run, AilaMerchantId);
            var enterOut = eng.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(aila.InstanceId) });
            Assert.Null(enterOut.Error);

            var shelfItems = run.SelectionSet
                .Where(id => run.Cards.TryGetValue(id, out var e) && e.Owner == null && e.Type == ECardType.Item)
                .Select(id => run.Cards[id])
                .ToList();
            Assert.NotEmpty(shelfItems);

            var upgradedShelfItems = shelfItems.Where(e => e.Tier >= ETier.Silver).ToList();
            if (upgradedShelfItems.Count > 0)
            {
                observedCloverUpgrade = true;
                foreach (var up in upgradedShelfItems)
                {
                    Assert.Contains(enterOut.Events, ev => ev is GameSimEventCardUpgraded u && u.InstanceId == up.InstanceId && u.NewTier == up.Tier);
                    // 验证四叶草升阶后 BuyPrice 已随新品阶正确重算（而非停留在青铜低价）
                    int expectedBuy = RunState.ComputeCardBuyPrice(up, up.CoreCard!, fx.Repo.GameMode.StandardPrices);
                    int actualBuy = up.Attributes.GetValueOrDefault(ECardAttributeType.BuyPrice, 0);
                    Assert.Equal(expectedBuy, actualBuy);
                    Assert.True(actualBuy >= 3, $"升阶至 {up.Tier} 的货架卡买价应同步上涨，实际={actualBuy}");
                }
            }
        }
        Assert.True(observedCloverUpgrade, "背包持有钻石四叶草进入常规商店后必须合法触发货架升阶且不被同级限制误伤");

        // 2. 四叶草明确排除 Curio（强制青铜商店），即使持有钻石四叶草也不应把 Curio 货架升为白银
        for (int seed = 9350; seed < 9360; seed++)
        {
            var (runCurio, engCurio) = CreateStartedEngine(EHero.Vanessa, gold: 200, day: 3, hour: 1, seed: seed);
            AddOwnedItem(runCurio, LuckyCloverId, EInventorySection.Stash, slot: 0, tier: ETier.Diamond);
            var curio = InjectChoiceEncounter(runCurio, CurioMerchantId);
            Assert.Null(engCurio.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(curio.InstanceId) }).Error);

            var curioItems = runCurio.SelectionSet
                .Where(id => runCurio.Cards.TryGetValue(id, out var e) && e.Owner == null && e.Type == ECardType.Item)
                .Select(id => runCurio.Cards[id])
                .ToList();
            Assert.NotEmpty(curioItems);
            Assert.All(curioItems, item => Assert.Equal(ETier.Bronze, item.Tier));
        }
    }

    [Fact(DisplayName = "MerchantBuybackBonus_AllFourMerchants_SyncSellPricePayBonusGoldAndRevertOnExit")]
    public void MerchantBuybackBonus_AllFourMerchants_SyncSellPricePayBonusGoldAndRevertOnExit()
    {
        // 覆盖全部 4 位官方收购溢价商人：
        //   · Barkun    -> Small +1
        //   · Midsworth -> Medium +2
        //   · Quixel    -> Large +3
        //   · Laurel    -> Toy 标签 +1
        var cases = new[]
        {
            (Name: "Barkun(Small+1)",    MerchantId: BarkunMerchantId,    MatchHandId: PowderHornId, MatchHandTier: ETier.Bronze, MatchStashId: NarwhalId,   MatchStashTier: ETier.Bronze, NonMatchId: CutlassId, NonMatchTier: ETier.Bronze, Bonus: 1),
            (Name: "Midsworth(Medium+2)", MerchantId: MidsworthMerchantId, MatchHandId: CutlassId,    MatchHandTier: ETier.Bronze, MatchStashId: RifleId,     MatchStashTier: ETier.Bronze, NonMatchId: PowderHornId, NonMatchTier: ETier.Bronze, Bonus: 2),
            (Name: "Quixel(Large+3)",    MerchantId: QuixelMerchantId,    MatchHandId: PortId,       MatchHandTier: ETier.Silver, MatchStashId: PortId,      MatchStashTier: ETier.Silver, NonMatchId: CutlassId, NonMatchTier: ETier.Bronze, Bonus: 3),
            (Name: "Laurel(Toy+1)",      MerchantId: LaurelMerchantId,    MatchHandId: PetRockId,    MatchHandTier: ETier.Bronze, MatchStashId: PinataId,    MatchStashTier: ETier.Bronze, NonMatchId: PowderHornId, NonMatchTier: ETier.Bronze, Bonus: 1),
        };

        foreach (var tc in cases)
        {
            var (run, eng) = CreateStartedEngine(EHero.Vanessa, gold: 50, day: 4, hour: 2, seed: 9400 + tc.Bonus);
            var handMatch = AddOwnedItem(run, tc.MatchHandId, EInventorySection.Hand, slot: 0, tier: tc.MatchHandTier);
            var nonMatch = AddOwnedItem(run, tc.NonMatchId, EInventorySection.Hand, slot: 4, tier: tc.NonMatchTier);
            var stashMatch = AddOwnedItem(run, tc.MatchStashId, EInventorySection.Stash, slot: 0, tier: tc.MatchStashTier);

            int baseHandSell = handMatch.Attributes[ECardAttributeType.SellPrice];
            int baseStashSell = stashMatch.Attributes[ECardAttributeType.SellPrice];
            int baseNonMatchSell = nonMatch.Attributes[ECardAttributeType.SellPrice];

            // 1. 进入商人：手牌与储藏箱中匹配物品的卡面 SellPrice 必须立刻上涨 +Bonus，非匹配物品不变，
            //    且发往客户端的增量线缆包（BuildDeltaGameSim）必须携带对应 SellPrice 更新
            _ = run.BuildFullGameSim(); // 建立进店前基线线缆状态，确保增量差分真实触发
            var merchantCard = InjectChoiceEncounter(run, tc.MerchantId);
            var enterOut = eng.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(merchantCard.InstanceId) });
            Assert.Null(enterOut.Error);

            Assert.True(
                handMatch.Attributes[ECardAttributeType.SellPrice] == baseHandSell + tc.Bonus,
                $"{tc.Name}: 手牌匹配物品卡面售价应为 {baseHandSell + tc.Bonus}，实际={handMatch.Attributes[ECardAttributeType.SellPrice]}");
            Assert.True(
                stashMatch.Attributes[ECardAttributeType.SellPrice] == baseStashSell + tc.Bonus,
                $"{tc.Name}: 储藏箱匹配物品卡面售价应为 {baseStashSell + tc.Bonus}，实际={stashMatch.Attributes[ECardAttributeType.SellPrice]}");
            Assert.Equal(baseNonMatchSell, nonMatch.Attributes[ECardAttributeType.SellPrice]);

            var enterDelta = run.BuildDeltaGameSim(enterOut.Events, enterOut.DirtyCardIds);
            Assert.True(enterDelta.Cards.TryGetValue(handMatch.InstanceId, out var handEnterWire), $"{tc.Name}: 进店增量包缺失手牌匹配卡");
            Assert.True(handEnterWire!.Attributes.TryGetValue(ECardAttributeType.SellPrice, out var handEnterSellDelta));
            Assert.Equal(baseHandSell + tc.Bonus, handEnterSellDelta!.Value);
            Assert.True(enterDelta.Cards.TryGetValue(stashMatch.InstanceId, out var stashEnterWire), $"{tc.Name}: 进店增量包缺失储藏箱匹配卡");
            Assert.True(stashEnterWire!.Attributes.TryGetValue(ECardAttributeType.SellPrice, out var stashEnterSellDelta));
            Assert.Equal(baseStashSell + tc.Bonus, stashEnterSellDelta!.Value);

            // 2. 实际卖出储藏箱匹配物品：到账金币与 CardSold 事件必须精确包含 +Bonus，且手牌剩余匹配物品仍维持 +Bonus
            int goldBefore = run.PlayerAttributes[EPlayerAttributeType.Gold];
            var sellOut = eng.Handle(new SellCardCommand { InstanceId = new InstanceId(stashMatch.InstanceId) });
            Assert.Null(sellOut.Error);
            int goldDelta = run.PlayerAttributes[EPlayerAttributeType.Gold] - goldBefore;
            Assert.Equal(baseStashSell + tc.Bonus, goldDelta);
            Assert.Contains(sellOut.Events, e => e is GameSimEventCardSold s && s.InstanceId == stashMatch.InstanceId && s.SellPrice == (uint)(baseStashSell + tc.Bonus));
            Assert.Equal(baseHandSell + tc.Bonus, handMatch.Attributes[ECardAttributeType.SellPrice]);

            // 3. 退出商人后：手牌剩余匹配物品的 SellPrice 必须干净回落至原价，且离店增量包下发回落值
            var exitOut = eng.Handle(new ExitCurrentStateCommand());
            Assert.Null(exitOut.Error);
            Assert.Equal(baseHandSell, handMatch.Attributes[ECardAttributeType.SellPrice]);
            Assert.Equal(baseNonMatchSell, nonMatch.Attributes[ECardAttributeType.SellPrice]);

            var exitDelta = run.BuildDeltaGameSim(exitOut.Events, exitOut.DirtyCardIds);
            Assert.True(exitDelta.Cards.TryGetValue(handMatch.InstanceId, out var handExitWire), $"{tc.Name}: 离店增量包缺失手牌匹配卡回落");
            Assert.True(handExitWire!.Attributes.TryGetValue(ECardAttributeType.SellPrice, out var handExitSellDelta));
            Assert.Equal(baseHandSell, handExitSellDelta!.Value);
        }
    }

    [Fact(DisplayName = "PresetModToggle_DisablesHotUnloadsPersistsAcrossRestart_AndWorkshopUiHasToggle")]
    public void PresetModToggle_DisablesHotUnloadsPersistsAcrossRestart_AndWorkshopUiHasToggle()
    {
        var fx = SharedGameDataFixture.Shared;
        string sampleSrc = Path.Combine(fx.ModsRoot, "bazaar-chronicles-sample");
        Assert.True(Directory.Exists(sampleSrc), $"缺少测试示例 Mod 夹具目录: {sampleSrc}");

        // 严禁写入 C: 盘临时文件，统一落在 E: 仓库测试输出目录下并 finally 清理
        string tempRoot = Path.Combine(fx.RepoRoot, "src", "BazaarCore.Tests", "bin", $"mod_toggle_test_{Guid.NewGuid():N}");
        string modsDir = Path.Combine(tempRoot, "mods");
        string stateDir = Path.Combine(tempRoot, "state");
        try
        {
            CopyDirectory(sampleSrc, Path.Combine(modsDir, "bazaar-chronicles-sample"));
            Directory.CreateDirectory(stateDir);

            var validIds = fx.CreateValidCardIdsCopy();
            var host1 = new ServerModHost(fx.Repo, fx.DataDir, stateDir, validIds, modsRootOverride: modsDir);
            var boundPool = CardPool.FromRepository(host1.ActiveRepository, fx.DataDir, validIds, host1.VisualBindingsByCustomId);
            host1.BindPools(boundPool, (MonsterPoolStore?)null);

            var initialStatus = host1.GetAllModStatuses().Single(s => s.Id == "bazaar-chronicles-sample");
            // Bug 8 根治：示例 Mod 默认关闭防污染标准局；先验证默认关闭，再显式开启进入后续热卸载与持久化验证
            Assert.False(initialStatus.Enabled);
            Assert.False(initialStatus.Loaded);
            var (initFound, initOn, _) = host1.ToggleMod("bazaar-chronicles-sample", enabled: true);
            Assert.True(initFound && initOn);
            var enabledStatus = host1.GetAllModStatuses().Single(s => s.Id == "bazaar-chronicles-sample");
            Assert.True(enabledStatus.Enabled);
            Assert.True(enabledStatus.Loaded);
            var sampleCustomCardIds = host1.Registry.LoadedPackages
                .Single(p => p.Manifest.Id == "bazaar-chronicles-sample")
                .Cards.Select(c => c.CustomId)
                .ToList();
            Assert.NotEmpty(sampleCustomCardIds);
            Assert.All(sampleCustomCardIds, cid => Assert.NotNull(boundPool.Get(cid)));

            // 1. 运行时禁用预设 Mod：立即热卸载 CardPool 与 ActiveRepository，并落盘 mods_state.json
            var (found, enabledAfterOff, _) = host1.ToggleMod("bazaar-chronicles-sample", enabled: false);
            Assert.True(found);
            Assert.False(enabledAfterOff);

            var offStatus = host1.GetAllModStatuses().Single(s => s.Id == "bazaar-chronicles-sample");
            Assert.False(offStatus.Enabled);
            Assert.False(offStatus.Loaded);
            Assert.All(sampleCustomCardIds, cid => Assert.Null(boundPool.Get(cid)));
            Assert.All(sampleCustomCardIds, cid => Assert.Null(host1.ActiveRepository.GetCard(cid)));

            string stateJsonPath = Path.Combine(stateDir, "mods_state.json");
            Assert.True(File.Exists(stateJsonPath));
            var persisted = JsonSerializer.Deserialize<Dictionary<string, bool>>(File.ReadAllText(stateJsonPath));
            Assert.NotNull(persisted);
            Assert.True(persisted!.TryGetValue("bazaar-chronicles-sample", out bool savedFlag) && !savedFlag);

            // 2. 模拟服务端重启：新 ServerModHost 从磁盘加载 mods_state.json，预设 Mod 保持关闭状态
            var host2 = new ServerModHost(fx.Repo, fx.DataDir, stateDir, validIds, modsRootOverride: modsDir);
            var restartedStatus = host2.GetAllModStatuses().Single(s => s.Id == "bazaar-chronicles-sample");
            Assert.False(restartedStatus.Enabled);
            Assert.False(restartedStatus.Loaded);
            Assert.All(sampleCustomCardIds, cid => Assert.Null(host2.ActiveRepository.GetCard(cid)));

            // 3. 重新启用后立刻热恢复
            var (found2, enabledAfterOn, _) = host2.ToggleMod("bazaar-chronicles-sample", enabled: true);
            Assert.True(found2);
            Assert.True(enabledAfterOn);
            Assert.All(sampleCustomCardIds, cid => Assert.NotNull(host2.ActiveRepository.GetCard(cid)));

            // 4. 校验工坊前端 app.js 已为「我的 Mod」渲染启停按钮并对接 POST /api/mods/{modId}/toggle
            string appJsPath = Path.Combine(fx.RepoRoot, "src", "BazaarServer", "wwwroot", "workshop", "app.js");
            string appJs = File.ReadAllText(appJsPath);
            Assert.Contains("btn-mod-toggle", appJs);
            Assert.Contains("toggleModEnabled", appJs);
            Assert.Contains("/api/mods/${encodeURIComponent(modId)}/toggle", appJs);
        }
        finally
        {
            ModRuntimeHooks.ClearAll();
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static void CopyDirectory(string srcDir, string dstDir)
    {
        Directory.CreateDirectory(dstDir);
        foreach (string file in Directory.GetFiles(srcDir))
            File.Copy(file, Path.Combine(dstDir, Path.GetFileName(file)), overwrite: true);
        foreach (string sub in Directory.GetDirectories(srcDir))
            CopyDirectory(sub, Path.Combine(dstDir, Path.GetFileName(sub)));
    }
}
