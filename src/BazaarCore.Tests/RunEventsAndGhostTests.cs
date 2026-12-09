using System.Reflection;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarGameShared.Domain.Core.Types;
using BazaarServer.Data;
using BazaarServer.Game;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// 局外触发、卡牌转化与附魔继承专项回归测试（覆盖问题 #2 仙女雕像升级不转化 与 问题 #7 带附魔小圆猪胜利产卡不带附魔，以及全量触类旁通验证）。
/// </summary>
[Collection("GlobalStaticState")]
public sealed class RunEventsAndGhostTests
{
    private static readonly Lazy<GameDataRepository> Repo = new(() => TestInfrastructure.SharedGameDataFixture.Shared.Repo);
    private static readonly Lazy<CardPool> Pool = new(() => TestInfrastructure.SharedGameDataFixture.Shared.Pool);
    private static readonly Lazy<List<BazaarServer.Data.MonsterTemplate>> Monsters =
        new(() => TestInfrastructure.SharedGameDataFixture.Shared.CreateMonstersCopy());
    private static readonly Lazy<LevelUpTable> LevelUps =
        new(() => TestInfrastructure.SharedGameDataFixture.Shared.LevelUps);
    private static readonly Lazy<GameModeConfig> Mode =
        new(() => TestInfrastructure.SharedGameDataFixture.Shared.Mode);

    private const string FairyStatueId = "d19486fe-3222-42d5-a2c6-b885611893d9";
    private const string FairyCircleMonsterId = "0fb054c9-c8e7-4f6e-a5f3-156433577c2d";
    private const string FairyCircleItemId = "a7f36ca3-2ed2-453e-9e44-260ade42500e";
    private const string MakersMarkId = "3a939e5a-4601-40ba-9814-5e2645a4a74a";

    private const string PigglesId = "7fa2b9c8-f038-44f9-8143-a4f8ee7f34bf";
    private const string BluePigglesRId = "1d8d4dea-aaf9-4041-aa54-ae133f552d55";
    private const string BoomerangId = "af43730d-efaa-4a1d-adeb-bf31d536acf0";
    private const string PinataId = "08d9f6b5-c5ab-4e5b-8c1e-9a5edebb8618";
    private const string ShipmentId = "103cd65b-0b3d-418d-92d8-0dfa5f19d7c4";
    private const string ShovelId = "7d55da10-108e-43b6-bf86-4893f5b9060d";
    private const string SodaMachineId = "16005305-bce3-4cae-8c90-8b6560def112";
    private const string FishingNetId = "63e5a09e-ad7c-44ee-ba7d-d1b515ae8e9e";
    private const string FishingRodId = "bb1b65d5-ead6-4828-adb9-688c7e2aabb6";
    private const string PitchforkId = "ce0ee6fc-ff37-488c-95e1-f975339dec75";
    private const string PastaMakerId = "e45d3e01-ed5e-4b13-b50b-668adecd485b";
    private const string SatCommId = "b3ab39e0-c40c-44e7-bda7-09cf9ad63ec9";
    private const string SchematicsId = "f4827638-60ff-4101-a52f-037c04791ee5";
    private const string VendingMachineId = "7827d946-0204-4897-b3e4-bd7cec8e3979";

    private const string PiggyBankId = "855cf2a5-930b-43db-b388-9f814f80a4fb";
    private const string HuntingKnifeId = "9f098979-e499-406c-a6a1-2bc98e88afab";
    private const string GumballMachineId = "c53eff8b-0407-4e8c-adaf-70b2a66b3528";
    private const string MiniFridgeId = "34a537c8-7edd-43db-b701-0263577d59e7";
    private const string JunkyardClubId = "bede53aa-8d47-4d6c-b302-2e684e8c3fcf";
    private const string LumiId = "bd5f3c8e-7703-4db7-a505-aee2ce043798";

    private static PlayerState CreatePlayer(string hero = HeroNames.Pygmalien, int day = 8)
    {
        var p = new PlayerState("p1", "Tester", hero, 1500, 20, 50, 10)
        {
            Day = day,
            Hour = 3,
            Level = day,
        };
        p.Hand.UnlockedMask = 1023;
        p.Stash.UnlockedMask = 1023;
        return p;
    }

    private static bool SupportsEnchantment(CardTemplate tpl, string enchantment)
        => tpl.Enchantments != null && tpl.Enchantments.ContainsKey(enchantment);

    // =========================================================================
    // 问题 #2：仙女雕像（Fairy Statue）升级/传说后不转化 + 野怪掉落非法越阶封堵
    // =========================================================================

    [Fact]
    public void Issue02_FairyStatue_Diamond_AndUpgradedLegendary_BothTransformOnPveWin()
    {
        var repo = Repo.Value;
        var fairyTpl = repo.GetCard(FairyStatueId);
        Assert.NotNull(fairyTpl);

        // 1. 标准 Diamond 仙女雕像：携带击败野怪应原地转化为带附魔的小型伙伴（Diamond）
        {
            var player = CreatePlayer(HeroNames.Vanessa, day: 10);
            var statue = new CardInstance(fairyTpl!, CardTier.Diamond);
            Assert.True(player.Hand.TryPlaceOrShift(statue, 0));

            var batch = OutOfCombatController.OnFightEnded(player, "PVE", "Win", repo, new Random(2026));
            var tr = Assert.Single(batch.TransformedCards);
            Assert.Same(statue, tr.OldCard);
            Assert.NotEqual(FairyStatueId, tr.NewCard.Template.Id);
            Assert.Equal(CardSize.Small, tr.NewCard.Template.CardSize);
            Assert.Contains("Friend", tr.NewCard.Template.Tags, StringComparer.OrdinalIgnoreCase);
            Assert.Equal(CardTier.Diamond, tr.NewCard.Tier);
            Assert.False(string.IsNullOrEmpty(tr.NewCard.Enchantment), "仙女雕像转化出的伙伴必须带有合法附魔");
        }

        // 2. 已越阶升至 Legendary 的仙女雕像（如旧档 / 沙盒 / 曾被战利品品阶+1 升阶）：
        //    过去 SpawnQueryEngine.PickFromGroup 在 inheritTier + Legendary 时仅查 [Legendary] 不向下回退，
        //    被 ConstraintTier(Legendary, IsNot:true) 滤空导致静默不转化；修复后应平滑回落至 Diamond 正常转化。
        {
            var player = CreatePlayer(HeroNames.Vanessa, day: 10);
            var legendaryStatue = new CardInstance(fairyTpl!, CardTier.Legendary);
            Assert.Equal(CardTier.Legendary, legendaryStatue.Tier);
            Assert.True(player.Hand.TryPlaceOrShift(legendaryStatue, 0));

            var batch = OutOfCombatController.OnFightEnded(player, "PVE", "Win", repo, new Random(2027));
            var tr = Assert.Single(batch.TransformedCards);
            Assert.Same(legendaryStatue, tr.OldCard);
            Assert.NotEqual(FairyStatueId, tr.NewCard.Template.Id);
            Assert.Equal(CardSize.Small, tr.NewCard.Template.CardSize);
            Assert.Contains("Friend", tr.NewCard.Template.Tags, StringComparer.OrdinalIgnoreCase);
            Assert.Equal(CardTier.Diamond, tr.NewCard.Tier);
            Assert.False(string.IsNullOrEmpty(tr.NewCard.Enchantment));
        }

        // 3. 带附魔且处于 Legendary 态的仙女雕像：应继承原附魔（若目标支持）并平滑落至 Diamond
        {
            var player = CreatePlayer(HeroNames.Vanessa, day: 10);
            var fieryLegendaryStatue = new CardInstance(fairyTpl!, CardTier.Legendary, "Fiery");
            Assert.True(player.Hand.TryPlaceOrShift(fieryLegendaryStatue, 0));

            var batch = OutOfCombatController.OnFightEnded(player, "PVE", "Win", repo, new Random(2028));
            var tr = Assert.Single(batch.TransformedCards);
            Assert.Equal(CardTier.Diamond, tr.NewCard.Tier);
            if (SupportsEnchantment(tr.NewCard.Template, "Fiery"))
                Assert.Equal("Fiery", tr.NewCard.Enchantment);
            else
                Assert.False(string.IsNullOrEmpty(tr.NewCard.Enchantment));
        }

        // 4. PvP 胜利或 PvE 战败不应误触仙女雕像转化
        {
            var player = CreatePlayer(HeroNames.Vanessa, day: 10);
            var statue = new CardInstance(fairyTpl!, CardTier.Diamond);
            Assert.True(player.Hand.TryPlaceOrShift(statue, 0));

            var pvpBatch = OutOfCombatController.OnFightEnded(player, "PVP", "Win", repo, new Random(2029));
            Assert.Empty(pvpBatch.TransformedCards);
            Assert.Contains(statue, player.Hand.Cards);

            var loseBatch = OutOfCombatController.OnFightEnded(player, "PVE", "Lose", repo, new Random(2030));
            Assert.Empty(loseBatch.TransformedCards);
            Assert.Contains(statue, player.Hand.Cards);
        }
    }

    [Fact]
    public void Issue02_ShopEngine_MonsterLootTierBonus_NeverCreatesPhantomLegendary_ForDiamondOnlyItems()
    {
        var repo = Repo.Value;
        var pool = Pool.Value;
        var fairyMonster = Monsters.Value.FirstOrDefault(m => string.Equals(m.Id, FairyCircleMonsterId, StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(fairyMonster);

        var rules = new CustomRunRuleSet
        {
            MonsterLootChooseOne = true,
            MonsterLootTierBonus = 1,
        }.CloneNormalized();

        var run = new RunState
        {
            RunId = "issue02_monster_loot_tier_cap",
            GameModeId = pool.DefaultGameModeId,
            Hero = EHero.Vanessa,
            Day = 10,
            Hour = 3,
            CustomRules = rules,
        };
        // 同时叠加海克斯「狂欢通行证」（MonsterLootTierBonus: +1），总加成 +2
        run.ActiveHextechIds.Add("hex_g_festival_pass");

        var shop = new ShopEngine(run, pool, repo, rules);
        var p1 = CreatePlayer(HeroNames.Vanessa, day: 10);

        // 分页掉落检查全部页的仙女雕像与普通金装
        shop.DealMonsterVictoryLoot(null, fairyMonster, p1, chooseOne: true);
        var collected = new List<RunState.CardEntry>();
        void CollectCurrentPage()
        {
            foreach (var id in run.SelectionSet)
            {
                if (run.Cards.TryGetValue(id, out var e))
                    collected.Add(e);
            }
        }
        CollectCurrentPage();
        int pageSafety = 0;
        while (pageSafety++ < 8 && shop.TryCycleMonsterLootPage(out _))
        {
            int prev = collected.Count;
            CollectCurrentPage();
            if (collected.Count == prev) break;
        }

        var statueDrop = collected.FirstOrDefault(c =>
            string.Equals(RunState.ResolveCoreTemplateId(c), FairyStatueId, StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(statueDrop);
        Assert.Equal(ETier.Diamond, statueDrop!.Tier);

        var fairyCircleDrop = collected.FirstOrDefault(c =>
            string.Equals(RunState.ResolveCoreTemplateId(c), FairyCircleItemId, StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(fairyCircleDrop);
        Assert.Equal(ETier.Diamond, fairyCircleDrop!.Tier);

        // 5 阶特例卡 Maker's Mark 模板显式声明了 Legendary 键：Diamond +1 仍允许合法升至 Legendary
        var applyMethod = typeof(ShopEngine).GetMethod(
            "ApplyMonsterLootModifiers",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(applyMethod);

        var makersPoolTpl = pool.Get(MakersMarkId);
        Assert.NotNull(makersPoolTpl);
        var makersResult = ((ETier Tier, string? Enchantment))applyMethod!.Invoke(
            shop, [makersPoolTpl!, ETier.Diamond, null, rules, new Random(1)])!;
        Assert.Equal(ETier.Legendary, makersResult.Tier);

        // 纯 Diamond 卡 Fairy Statue 经 ApplyMonsterLootModifiers 必须稳稳封顶在 Diamond
        var fairyPoolTpl = pool.Get(FairyStatueId);
        Assert.NotNull(fairyPoolTpl);
        var fairyResult = ((ETier Tier, string? Enchantment))applyMethod.Invoke(
            shop, [fairyPoolTpl!, ETier.Diamond, null, rules, new Random(1)])!;
        Assert.Equal(ETier.Diamond, fairyResult.Tier);
    }

    // =========================================================================
    // 问题 #7：带附魔的小圆猪（Piggles）战斗胜利产卡继承附魔 + 14 张同类纯透传附魔卡全时机一致
    // =========================================================================

    [Theory]
    [InlineData("Fiery")]
    [InlineData("Heavy")]
    [InlineData("Turbo")]
    [InlineData("Shiny")]
    public void Issue07_EnchantedPiggles_CombatWinSpawn_AndDayStartUpgrade_BothInheritEnchantment(string enchantment)
    {
        var repo = Repo.Value;
        var pigglesTpl = repo.GetCard(PigglesId);
        var bluePiggleTpl = repo.GetCard(BluePigglesRId);
        Assert.NotNull(pigglesTpl);
        Assert.NotNull(bluePiggleTpl);

        // 1. 战斗胜利触发（PVE Win & PVP Win）：带附魔小圆猪产出的小圆猪必须继承相同附魔
        foreach (string combatType in new[] { "PVE", "PVP" })
        {
            var player = CreatePlayer(HeroNames.Pygmalien, day: 5);
            var piggles = new CardInstance(pigglesTpl!, CardTier.Silver, enchantment);
            Assert.True(player.Hand.TryPlaceOrShift(piggles, 0));

            var winBatch = OutOfCombatController.OnFightEnded(player, combatType, "Win", repo, new Random(7001));
            var spawned = Assert.Single(winBatch.SpawnedCards);
            Assert.Equal(enchantment, spawned.Card.Enchantment);
            Assert.Equal(CardTier.Silver, spawned.Card.Tier);
        }

        // 2. 每天开始触发：升级未附魔小圆猪时同样保持继承附魔一致性
        {
            var player = CreatePlayer(HeroNames.Pygmalien, day: 5);
            var piggles = new CardInstance(pigglesTpl!, CardTier.Silver, enchantment);
            var plainChild = new CardInstance(bluePiggleTpl!, CardTier.Bronze);
            Assert.True(player.Hand.TryPlaceOrShift(piggles, 0));
            Assert.True(player.Hand.TryPlaceOrShift(plainChild, 1));

            _ = OutOfCombatController.OnDayStarted(player, repo, new Random(7002));
            Assert.Equal(CardTier.Silver, plainChild.Tier);
            Assert.Equal(enchantment, plainChild.Enchantment);
        }
    }

    [Fact]
    public void Issue07_UnenchantedPiggles_AndGoldenPigglesIfAble_RespectCompatibility()
    {
        var repo = Repo.Value;
        var pigglesTpl = repo.GetCard(PigglesId)!;

        // 未附魔小圆猪：产出的小圆猪不带附魔
        {
            var player = CreatePlayer(HeroNames.Pygmalien, day: 4);
            var piggles = new CardInstance(pigglesTpl, CardTier.Bronze);
            Assert.True(player.Hand.TryPlaceOrShift(piggles, 0));

            var batch = OutOfCombatController.OnFightEnded(player, "PVE", "Win", repo, new Random(7010));
            var spawned = Assert.Single(batch.SpawnedCards);
            Assert.Null(spawned.Card.Enchantment);
        }

        // 黄金小圆猪：仅在产出的子卡本身支持 Golden（如高级小圆猪）时继承 Golden，普通小圆猪（不支持 Golden）安全留空（"if able"）
        {
            for (int seed = 1; seed <= 20; seed++)
            {
                var player = CreatePlayer(HeroNames.Pygmalien, day: 4);
                var goldenPiggles = new CardInstance(pigglesTpl, CardTier.Bronze, "Golden");
                Assert.True(player.Hand.TryPlaceOrShift(goldenPiggles, 0));

                var batch = OutOfCombatController.OnFightEnded(player, "PVE", "Win", repo, new Random(seed));
                var spawned = Assert.Single(batch.SpawnedCards);
                if (SupportsEnchantment(spawned.Card.Template, "Golden"))
                    Assert.Equal("Golden", spawned.Card.Enchantment);
                else
                    Assert.Null(spawned.Card.Enchantment);
            }
        }
    }

    [Fact]
    public void Issue07_PassThroughEnchantedSpawners_ConsistentAcrossWinSoldDayStartAndHourStart()
    {
        var repo = Repo.Value;

        // 0. 核验全库纯透传空附魔产卡物品集合均可被 HasPassThroughEnchantment 精准识别
        string[] allPassThroughSpawnerIds =
        [
            PigglesId, BoomerangId, PinataId, ShipmentId, ShovelId,
            SodaMachineId, FishingNetId, FishingRodId, PitchforkId,
            PastaMakerId, SatCommId, SchematicsId, VendingMachineId,
        ];
        foreach (string id in allPassThroughSpawnerIds)
        {
            var tpl = repo.GetCard(id);
            Assert.NotNull(tpl);
            var fieryCard = new CardInstance(tpl!, tpl!.DefaultTier, "Fiery");
            Assert.True(
                SpawnQueryEngine.HasPassThroughEnchantment(fieryCard),
                $"{tpl.InternalName} ({id}) 的 Fiery 空附魔应被识别为纯透传附魔");
        }

        // 1. 回旋镖（Boomerang，打野胜利产战利品）：纯透传附魔 Fiery 应赋予产出的合法战利品
        {
            var player = CreatePlayer(HeroNames.Pygmalien, day: 6);
            var boomerang = new CardInstance(repo.GetCard(BoomerangId)!, CardTier.Gold, "Fiery");
            Assert.True(player.Hand.TryPlaceOrShift(boomerang, 0));

            var batch = OutOfCombatController.OnFightEnded(player, "PVE", "Win", repo, new Random(7101));
            Assert.NotEmpty(batch.SpawnedCards);
            foreach (var sp in batch.SpawnedCards)
            {
                if (SupportsEnchantment(sp.Card.Template, "Fiery"))
                    Assert.Equal("Fiery", sp.Card.Enchantment);
            }
        }

        // 2. 皮纳塔（Pinata，售卖产玩具）：纯透传附魔 Heavy 应赋予产出的合法玩具
        {
            var player = CreatePlayer(HeroNames.Pygmalien, day: 6);
            var pinata = new CardInstance(repo.GetCard(PinataId)!, CardTier.Silver, "Heavy");
            Assert.True(player.Hand.TryPlaceOrShift(pinata, 0));

            var batch = OutOfCombatController.OnCardSoldOrConsumed(player, pinata, repo, new Random(7102));
            Assert.NotEmpty(batch.SpawnedCards);
            Assert.Contains(batch.SpawnedCards, sp => sp.Card.Enchantment == "Heavy");
            Assert.All(batch.SpawnedCards, sp =>
            {
                if (SupportsEnchantment(sp.Card.Template, "Heavy"))
                    Assert.Equal("Heavy", sp.Card.Enchantment);
            });
        }

        // 3. 货运包裹（Shipment，售卖产跨英雄物品）：纯透传附魔 Turbo 应赋予产出的合法物品
        {
            var player = CreatePlayer(HeroNames.Vanessa, day: 6);
            var shipment = new CardInstance(repo.GetCard(ShipmentId)!, CardTier.Silver, "Turbo");
            Assert.True(player.Hand.TryPlaceOrShift(shipment, 0));

            var batch = OutOfCombatController.OnCardSoldOrConsumed(player, shipment, repo, new Random(7103));
            Assert.NotEmpty(batch.SpawnedCards);
            Assert.Contains(batch.SpawnedCards, sp => sp.Card.Enchantment == "Turbo");
            Assert.All(batch.SpawnedCards, sp =>
            {
                if (SupportsEnchantment(sp.Card.Template, "Turbo"))
                    Assert.Equal("Turbo", sp.Card.Enchantment);
            });
        }

        // 4. 铲子（Shovel，每日开始产物品）：纯透传附魔 Shielded 应赋予产出的合法物品
        {
            var player = CreatePlayer(HeroNames.Vanessa, day: 6);
            var shovel = new CardInstance(repo.GetCard(ShovelId)!, CardTier.Gold, "Shielded");
            Assert.True(player.Hand.TryPlaceOrShift(shovel, 0));

            var batch = OutOfCombatController.OnDayStarted(player, repo, new Random(7104));
            var sp = Assert.Single(batch.SpawnedCards);
            if (SupportsEnchantment(sp.Card.Template, "Shielded"))
                Assert.Equal("Shielded", sp.Card.Enchantment);
        }

        // 5. 汽水机（Soda Machine，每小时开始产饮料）：
        //    - Fiery 为纯透传空附魔 -> 产出饮料若支持 Fiery 应继承 Fiery；
        //    - Shiny 拥有独立能力 e1（额外产出 1 瓶饮料）-> 应产出 2 瓶且绝不错误附带 Shiny！
        {
            var sodaTpl = repo.GetCard(SodaMachineId)!;

            var pFiery = CreatePlayer(HeroNames.Jules, day: 6);
            var fierySoda = new CardInstance(sodaTpl, CardTier.Silver, "Fiery");
            Assert.True(pFiery.Hand.TryPlaceOrShift(fierySoda, 0));
            var fieryBatch = OutOfCombatController.OnHourStarted(pFiery, repo, new Random(7105));
            var fieryDrink = Assert.Single(fieryBatch.SpawnedCards);
            if (SupportsEnchantment(fieryDrink.Card.Template, "Fiery"))
                Assert.Equal("Fiery", fieryDrink.Card.Enchantment);

            var pShiny = CreatePlayer(HeroNames.Jules, day: 6);
            var shinySoda = new CardInstance(sodaTpl, CardTier.Silver, "Shiny");
            Assert.False(SpawnQueryEngine.HasPassThroughEnchantment(shinySoda));
            Assert.True(pShiny.Hand.TryPlaceOrShift(shinySoda, 0));
            var shinyBatch = OutOfCombatController.OnHourStarted(pShiny, repo, new Random(7106));
            Assert.Equal(2, shinyBatch.SpawnedCards.Count);
            Assert.All(shinyBatch.SpawnedCards, sp => Assert.Null(sp.Card.Enchantment));
        }
    }

    [Fact]
    public void Issue07_ExplicitInheritFalse_AndNonEmptyEnchantmentSpawners_DoNotFalselyInheritEnchantment()
    {
        var repo = Repo.Value;

        // 1. 显式 TSpawnBehaviorInheritEnchantment(Inherits=false)：Piggy Bank / Hunting Knife / Gumball Machine 绝不继承附魔
        {
            var player = CreatePlayer(HeroNames.Pygmalien, day: 5);
            var piggy = new CardInstance(repo.GetCard(PiggyBankId)!, CardTier.Silver, "Fiery");
            piggy.ModifyAttribute("SellPrice", "Add", 2, DurationTarget.Permanent);
            Assert.True(player.Hand.TryPlaceOrShift(piggy, 0));

            var batch = OutOfCombatController.OnCardSoldOrConsumed(player, piggy, repo, new Random(7201));
            Assert.NotEmpty(batch.SpawnedCards);
            Assert.All(batch.SpawnedCards, sp => Assert.Null(sp.Card.Enchantment));
        }

        {
            var player = CreatePlayer(HeroNames.Vanessa, day: 5);
            var knife = new CardInstance(repo.GetCard(HuntingKnifeId)!, CardTier.Silver, "Fiery");
            Assert.True(player.Hand.TryPlaceOrShift(knife, 0));

            var batch = OutOfCombatController.OnFightEnded(player, "PVE", "Win", repo, new Random(7202));
            Assert.NotEmpty(batch.SpawnedCards);
            Assert.All(batch.SpawnedCards, sp => Assert.Null(sp.Card.Enchantment));
        }

        {
            var player = CreatePlayer(HeroNames.Pygmalien, day: 5);
            var gumball = new CardInstance(repo.GetCard(GumballMachineId)!, CardTier.Silver, "Heavy");
            Assert.True(player.Hand.TryPlaceOrShift(gumball, 0));

            var batch = OutOfCombatController.OnHourStarted(player, repo, new Random(7203));
            Assert.NotEmpty(batch.SpawnedCards);
            Assert.All(batch.SpawnedCards, sp => Assert.Null(sp.Card.Enchantment));
        }

        // 2. 省略 TSpawnBehaviorInheritEnchantment 但自身附魔含独立战斗效果的卡牌（Mini Fridge / Junkyard Club / Lumi）：绝不误传附魔
        {
            var player = CreatePlayer(HeroNames.Jules, day: 6);
            var fridge = new CardInstance(repo.GetCard(MiniFridgeId)!, CardTier.Silver, "Heavy");
            Assert.False(SpawnQueryEngine.HasPassThroughEnchantment(fridge));
            Assert.True(player.Hand.TryPlaceOrShift(fridge, 0));

            var batch = OutOfCombatController.OnDayStarted(player, repo, new Random(7204));
            Assert.NotEmpty(batch.SpawnedCards);
            Assert.All(batch.SpawnedCards, sp => Assert.Null(sp.Card.Enchantment));
        }

        {
            var player = CreatePlayer(HeroNames.Dooley, day: 6);
            var club = new CardInstance(repo.GetCard(JunkyardClubId)!, CardTier.Silver, "Heavy");
            Assert.False(SpawnQueryEngine.HasPassThroughEnchantment(club));
            Assert.True(player.Hand.TryPlaceOrShift(club, 0));

            var batch = OutOfCombatController.OnCardSoldOrConsumed(player, club, repo, new Random(7205));
            Assert.NotEmpty(batch.SpawnedCards);
            Assert.All(batch.SpawnedCards, sp => Assert.Null(sp.Card.Enchantment));
        }

        {
            var player = CreatePlayer(HeroNames.Hero8, day: 6);
            var lumi = new CardInstance(repo.GetCard(LumiId)!, CardTier.Silver, "Heavy");
            Assert.False(SpawnQueryEngine.HasPassThroughEnchantment(lumi));
            Assert.True(player.Hand.TryPlaceOrShift(lumi, 0));

            var batch = OutOfCombatController.OnCardUpgraded(player, lumi, repo, new Random(7206), isFusion: false);
            Assert.NotEmpty(batch.SpawnedCards);
            Assert.All(batch.SpawnedCards, sp => Assert.Null(sp.Card.Enchantment));
        }
    }

    [Fact]
    public void Issue02_And_Issue07_RunEngine_ApplyOutOfCombatBatch_SyncsTransformedFairyStatue_AndEnchantedPiggle()
    {
        var repo = Repo.Value;
        var pool = Pool.Value;
        var run = new RunState
        {
            RunId = "issue02_07_runengine_sync",
            GameModeId = pool.DefaultGameModeId,
            Hero = EHero.Pygmalien,
            Day = 9,
            Hour = 3,
            UnlockedSlots = 1023,
        };

        var fairyTpl = repo.GetCard(FairyStatueId)!;
        var pigglesTpl = repo.GetCard(PigglesId)!;

        // 模拟已有 Legendary 仙女雕像 + Fiery 小圆猪在手牌中
        var fairyCore = new CardInstance(fairyTpl, CardTier.Legendary, null, "itm_fairy_leg");
        var fairyEntry = new RunState.CardEntry
        {
            InstanceId = "itm_fairy_leg",
            TemplateId = Guid.Parse(FairyStatueId),
            Type = ECardType.Item,
            Size = ECardSize.Small,
            Tier = ETier.Legendary,
            Owner = ECombatantId.Player,
            Section = EInventorySection.Hand,
            Socket = EContainerSocketId.Socket_0,
        };
        fairyEntry.BindAlignedCoreCard(fairyCore);
        run.Cards[fairyEntry.InstanceId] = fairyEntry;
        run.HandGrid.UnlockedMask = 1023;
        Assert.True(run.HandGrid.TryPlaceOrShift(fairyCore, 0));

        var pigglesCore = new CardInstance(pigglesTpl, CardTier.Gold, "Fiery", "itm_piggles_fiery");
        var pigglesEntry = new RunState.CardEntry
        {
            InstanceId = "itm_piggles_fiery",
            TemplateId = Guid.Parse(PigglesId),
            Type = ECardType.Item,
            Size = ECardSize.Small,
            Tier = ETier.Gold,
            Enchantment = EEnchantmentType.Fiery,
            Owner = ECombatantId.Player,
            Section = EInventorySection.Hand,
            Socket = EContainerSocketId.Socket_1,
        };
        pigglesEntry.BindAlignedCoreCard(pigglesCore);
        run.Cards[pigglesEntry.InstanceId] = pigglesEntry;
        Assert.True(run.HandGrid.TryPlaceOrShift(pigglesCore, 1));

        var engine = new RunEngine(run, pool, Monsters.Value, LevelUps.Value, Mode.Value, repo, new PvpGhostPool());
        var buildCore = typeof(RunEngine).GetMethod("BuildCorePlayerFromRun", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var applyBatch = typeof(RunEngine).GetMethod("ApplyOutOfCombatBatch", BindingFlags.Instance | BindingFlags.NonPublic)!;

        var p1Core = (PlayerState)buildCore.Invoke(engine, null)!;
        var fightBatch = OutOfCombatController.OnFightEnded(p1Core, "PVE", "Win", repo, new Random(2077));
        var events = new List<BazaarGameShared.Infra.Messages.GameSimEvents.IGameSimEvent>();
        applyBatch.Invoke(engine, [p1Core, fightBatch, events, null, true, EExperienceType.Combat]);

        // 1. Legendary 仙女雕像已成功从 _run.Cards 摘除并原地替换为带附魔的 Diamond 小型伙伴
        Assert.False(run.Cards.ContainsKey("itm_fairy_leg"));
        var transformedEntry = run.Cards.Values.FirstOrDefault(c =>
            c.Owner == ECombatantId.Player &&
            c.Section == EInventorySection.Hand &&
            c.Socket == EContainerSocketId.Socket_0);
        Assert.NotNull(transformedEntry);
        Assert.NotEqual(Guid.Parse(FairyStatueId), transformedEntry!.TemplateId);
        Assert.Equal(ETier.Diamond, transformedEntry.Tier);
        Assert.NotNull(transformedEntry.Enchantment);

        // 2. Fiery 小圆猪在 PvE 胜利后产出的新小圆猪已落库 _run.Cards 并完整同步 Fiery 附魔与 Gold 品阶
        var spawnedPiggle = run.Cards.Values.FirstOrDefault(c =>
            c.Owner == ECombatantId.Player &&
            c.InstanceId != "itm_piggles_fiery" &&
            c.InstanceId != transformedEntry.InstanceId);
        Assert.NotNull(spawnedPiggle);
        Assert.Equal(ETier.Gold, spawnedPiggle!.Tier);
        Assert.Equal(EEnchantmentType.Fiery, spawnedPiggle.Enchantment);
    }

    // =========================================================================
    // 问题 #4 服务端协同收口：PvP 对手装扮与快照恢复过滤不可装备的卡恩克野兽形态皮肤
    // =========================================================================

    [Fact]
    public void Issue04_RunEngine_AndSnapshotSerializer_StripNonEquippableKarnokBeastSkin()
    {
        const string blockedWithDash = "a416f947-7a14-7134-cb12-74f1c402bcd6";
        const string blockedNoDashUpper = "A416F9477A147134CB1274F1C402BCD6";
        const string normalSkinGuid = "11111111-2222-3333-4444-555555555555";

        Assert.True(RunEngine.IsNonEquippableHeroSkinId(blockedWithDash));
        Assert.True(RunEngine.IsNonEquippableHeroSkinId(blockedNoDashUpper));
        Assert.True(RunEngine.IsNonEquippableHeroSkinId("Skin_KAR_01_Creature"));
        Assert.False(RunEngine.IsNonEquippableHeroSkinId(normalSkinGuid));
        Assert.Null(RunEngine.SanitizeEquippableHeroSkinId(blockedWithDash));
        Assert.Equal(normalSkinGuid, RunEngine.SanitizeEquippableHeroSkinId($" {normalSkinGuid} "));

        // 历史快照中已含误装备的卡恩克野兽形态皮肤：反序列化恢复 CurrentPvpOpponent 时自动清洗
        var run = new RunState
        {
            RunId = "run_issue04_skin_sanitize",
            AccountId = "acc_issue04",
            Hero = EHero.Karnok,
            Day = 5,
            Hour = 6,
            CurrentPvpOpponent = new BazaarGameShared.Infra.Messages.GameSimEvents.SimPvpOpponent(
                name: "KarnokGhost",
                titlePrefix: "Wandering",
                titleSuffix: "Challenger",
                rank: BazaarGameShared.TempoNet.Enums.ERank.Bronze,
                rating: 1000,
                division: 5,
                victories: 2,
                prestige: 15,
                level: 5,
                hero: EHero.Karnok,
                playerLoadoutResponse: new BazaarGameShared.TempoNet.Models.BazaarCollectionLoadout
                {
                    accountId = "ghost_kar",
                    heroSkinIds = [blockedWithDash, normalSkinGuid],
                },
                playerCollection:
                [
                    new BazaarGameShared.TempoNet.Responses.CollectionItemInstanceResponse
                    {
                        Id = Guid.NewGuid(),
                        ItemId = Guid.Parse(blockedWithDash),
                        MintNumber = 1,
                    },
                    new BazaarGameShared.TempoNet.Responses.CollectionItemInstanceResponse
                    {
                        Id = Guid.NewGuid(),
                        ItemId = Guid.Parse(normalSkinGuid),
                        MintNumber = 1,
                    },
                ]),
        };

        string snapshotJson = RunSnapshotSerializer.Serialize(run);
        var restored = RunSnapshotSerializer.Deserialize(snapshotJson, Repo.Value);

        Assert.NotNull(restored.CurrentPvpOpponent);
        Assert.Equal([normalSkinGuid], restored.CurrentPvpOpponent!.PlayerLoadout.heroSkinIds);
        Assert.NotNull(restored.CurrentPvpOpponent.PlayerCollection);
        Assert.Single(restored.CurrentPvpOpponent.PlayerCollection!);
        Assert.Equal(Guid.Parse(normalSkinGuid), restored.CurrentPvpOpponent.PlayerCollection![0].ItemId);
    }

    // =========================================================================
    // 问题 #11 服务端协同收口：RecentPvpOpponentBoardIds 快照持久化与向后兼容
    // =========================================================================

    [Fact]
    public void Issue11_RunSnapshotSerializer_PreservesRecentPvpOpponentBoardIds()
    {
        var run = new RunState
        {
            RunId = "run_issue11_board_history",
            AccountId = "acc_issue11",
            Hero = EHero.Vanessa,
            Day = 4,
            Hour = 6,
        };
        run.RecentPvpOpponentBoardIds.Add("board_day1_aaa");
        run.RecentPvpOpponentBoardIds.Add("board_day2_bbb");

        string json = RunSnapshotSerializer.Serialize(run);
        var restored = RunSnapshotSerializer.Deserialize(json, Repo.Value);
        Assert.Equal(["board_day1_aaa", "board_day2_bbb"], restored.RecentPvpOpponentBoardIds);

        // 旧快照缺省该字段时保持空列表、零异常兼容
        var legacyRun = new RunState { RunId = "run_issue11_legacy", Hero = EHero.Vanessa };
        string legacyJson = RunSnapshotSerializer.Serialize(legacyRun);
        var restoredLegacy = RunSnapshotSerializer.Deserialize(legacyJson, Repo.Value);
        Assert.Empty(restoredLegacy.RecentPvpOpponentBoardIds);
    }
}
