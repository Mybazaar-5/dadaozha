using System.Reflection;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarCore.Tests.TestInfrastructure;
using BazaarGameShared.Domain.Core;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarGameShared.Infra.Commands;
using BazaarGameShared.Infra.Messages;
using BazaarGameShared.Infra.Messages.GameSimEvents;
using BazaarServer.Data;
using BazaarServer.Endpoints;
using BazaarServer.Game;
using Xunit;
using Xunit.Abstractions;

namespace BazaarCore.Tests;

[Collection("GlobalStaticState")]
public sealed class UserFeedbackRegressionTests
{
    private readonly ITestOutputHelper _output;

    public UserFeedbackRegressionTests(ITestOutputHelper output) => _output = output;

    private static SharedGameDataFixture.SharedGameDataSnapshot Fx => SharedGameDataFixture.Shared;

    private const string CatalystId = "694a08fe-e8ff-4a45-9693-4c68f11a1f8b";
    private const string EchoCrystalId = "7fcced7f-c73b-4493-b765-457777a2401a";
    private const string SiftingPanId = "22df5bb1-baf3-42f7-aa79-c1a33b22083f";
    private const string AlembicId = "b6b210e5-0e56-4c82-9165-7f526dd5c9ea";
    private const string MortarAndPestleId = "57842875-bc49-4ec9-af82-29c2dbed4087";
    private const string AludelId = "d5a56d21-6892-4a08-b57a-1af53687ff37";
    private const string CellarId = "da0ac18a-ddcc-441f-8f90-c3b17db1b28a";
    private const string PotionPotionId = "bef0a78b-b3b4-4e7b-85d3-7c42aca6379f";
    private const string CalcinatorId = "3e3bda1d-81ba-4719-8772-417d8b834e99";
    private const string RetortId = "c2cc691a-8f35-43be-8951-c65911b08865";
    private const string MoneyTreeId = "49895243-8b5d-407f-9c8c-efdd05b3a34a";
    private const string CashRegisterId = "4c8c35c4-ab16-465c-92be-0113dd99d3df";
    private const string LedgerId = "5a4c4c98-d41e-43f8-aa39-a74847e2ff3c";
    private const string PitchforkId = "ce0ee6fc-ff37-488c-95e1-f975339dec75";
    private const string ScalpelId = "1d8436a7-1b60-4b4e-bed0-4881aebf6590";
    private const string LeechesId = "8019736a-bb1e-4cbd-a3f8-2bfa9b943b6f";
    private const string CrookId = "d903dda8-3a8e-4938-b58a-20b70687272e";
    private const string LionCaneId = "9a7d5711-0f04-465b-b5d1-6217126e45e6";
    private const string SpearId = "a4f9a8ea-e174-41d0-9478-9d25c14f3c84";
    private const string GreatEagleId = "e69fe274-9ef0-4b23-a3a9-2506d3839b3f";
    private const string FlyingSquirrelId = "826bc5e7-3829-424c-bb52-49d0bf18480a";

    [Fact]
    public void Catalyst_Transform_GoldSmallItem_ShouldKeepGoldTier_AndEchoCrystalUpgrades()
    {
        var repo = Fx.Repo;
        var catalystTpl = repo.GetCard(CatalystId)!;
        var echoCrystalTpl = repo.GetCard(EchoCrystalId)!;
        var scalpelTpl = repo.GetCard(ScalpelId)!;

        // 1. 催化剂转化黄金/白银/钻石小型物品，严格保留原卡品阶，绝不降回青铜
        foreach (var expectedTier in new[] { CardTier.Silver, CardTier.Gold, CardTier.Diamond })
        {
            for (int trial = 0; trial < 15; trial++)
            {
                var player = new PlayerState("p1", "Mak", HeroNames.Mak, 500, 20, 20, 10) { Day = 5, Hour = 2 };
                var targetSmall = new CardInstance(scalpelTpl, expectedTier, instanceId: "itm_target");
                var catalyst = new CardInstance(catalystTpl, CardTier.Bronze, instanceId: "itm_catalyst");
                Assert.True(player.Hand.TryPlaceOrShift(targetSmall, 0));
                Assert.True(player.Hand.TryPlaceOrShift(catalyst, 1));

                var batch = OutOfCombatController.OnCardSoldOrConsumed(player, catalyst, repo, new Random(100 + trial + (int)expectedTier * 31));
                Assert.Single(batch.TransformedCards);
                var transformed = batch.TransformedCards[0].NewCard;
                Assert.Equal(expectedTier, transformed.Tier);
            }
        }

        // 2. Echo Crystal（先转化再升级）：黄金物品转化后升级为钻石，而非先降青铜再升白银
        {
            var player = new PlayerState("p1", "Mak", HeroNames.Mak, 500, 20, 20, 10) { Day = 6, Hour = 2 };
            var targetGold = new CardInstance(scalpelTpl, CardTier.Gold, instanceId: "itm_gold");
            var echoCrystal = new CardInstance(echoCrystalTpl, CardTier.Bronze, instanceId: "itm_echo");
            Assert.True(player.Hand.TryPlaceOrShift(targetGold, 0));
            Assert.True(player.Hand.TryPlaceOrShift(echoCrystal, 1));

            var batch = OutOfCombatController.OnCardSoldOrConsumed(player, echoCrystal, repo, new Random(2026));
            Assert.Single(batch.TransformedCards);
            Assert.Equal(CardTier.Diamond, batch.TransformedCards[0].NewCard.Tier);
        }

        // 3. Alembic 跨天转化黄金小型物品为药水时同样保留黄金品阶
        {
            var alembicTpl = repo.GetCard(AlembicId)!;
            var player = new PlayerState("p1", "Mak", HeroNames.Mak, 500, 20, 20, 10) { Day = 4, Hour = 1 };
            var goldLeft = new CardInstance(scalpelTpl, CardTier.Gold, instanceId: "itm_left_gold");
            var alembic = new CardInstance(alembicTpl, CardTier.Silver, instanceId: "itm_alembic");
            Assert.True(player.Hand.TryPlaceOrShift(goldLeft, 0));
            Assert.True(player.Hand.TryPlaceOrShift(alembic, 1));

            var batch = OutOfCombatController.OnDayStarted(player, repo, new Random(99));
            Assert.Contains(batch.SpawnedCards, s => string.Equals(s.Card.Template.Id, CatalystId, StringComparison.OrdinalIgnoreCase));
            var tr = Assert.Single(batch.TransformedCards);
            Assert.Equal(CardTier.Gold, tr.NewCard.Tier);
        }
    }

    [Fact]
    public void Localization_DirtyTranslationKey_NeverOverridesTitleKeyOrOverlayMd5()
    {
        var repo = Fx.Repo;
        string overlayPath = Path.Combine(Fx.DataDir, "translations", "custom_zh_overlay.json");
        var overlayStore = new OverlayLocalizationStore(repo.Localization, overlayPath);

        // 1. 手术刀绝不显示为食人鱼；即使模拟缺失 Title.Key 的旧版 zh-CN.bytes，也绝不回退脏 TranslationKey
        var scalpel = repo.GetCard(ScalpelId)!;
        Assert.Equal("手术刀", overlayStore.GetLocalizedTitle(scalpel));
        Assert.Equal("手术刀", repo.Localization!.GetLocalizedTitle(scalpel));

        var partialZh = new LocalizationLoader("mem", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            // 故意仅保留 Scalpel 脏 TranslationKey（指向食人鱼），模拟旧版词库
            [scalpel.TranslationKey!] = "食人鱼",
        });
        Assert.Equal("Scalpel", partialZh.GetLocalizedTitle(scalpel));
        Assert.False(partialZh.HasOfficialTitle(scalpel));

        // 2. 此前 63 张受脏 TranslationKey 污染导致跳过 custom_zh_overlay.json 的双龙/新卡，现全部命中正确译名
        string[] checkIds =
        [
            "4c0c205b-15c1-443b-a4a8-5cb9cc4c4966", // 核查非空活跃卡不返回脏键
            ScalpelId,
            LeechesId,
            SpearId,
            GreatEagleId,
            FlyingSquirrelId,
        ];
        foreach (string cid in checkIds)
        {
            var tpl = repo.GetCard(cid);
            if (tpl == null) continue;
            string zh = overlayStore.GetLocalizedTitle(tpl);
            Assert.False(string.IsNullOrWhiteSpace(zh));
            if (cid == ScalpelId) Assert.Equal("手术刀", zh);
            if (cid == SpearId) Assert.Equal("长矛", zh);
            if (cid == GreatEagleId) Assert.Equal("巨鹰", zh);
            if (cid == FlyingSquirrelId) Assert.Equal("飞鼠", zh);
        }

        // 3. 核验官方最新卡库：马克水蛭白银起步、双龙本家物品 >= 180 张、动物园与猪头拐杖齐全
        var leeches = repo.GetCard(LeechesId)!;
        Assert.Equal("Silver", leeches.StartingTier);
        int hero8ValidItems = repo.CardsById.Values.Count(c =>
            string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase)
            && Fx.Pool.IsAssetValid(c.Id)
            && c.Heroes.Contains("Hero8", StringComparer.OrdinalIgnoreCase));
        Assert.True(hero8ValidItems >= 180, $"双龙本家可用物品应 >= 180 张，实际 {hero8ValidItems}");

        // 4. 核验每日镜像规划搜索别名（拐杖/五中拐杖/老鹰）命中正确官方译名卡牌
        var aliasMatcher = typeof(PlannerEndpoints).GetMethod("MatchesCatalogSearchQuery", BindingFlags.Static | BindingFlags.NonPublic)!;
        Assert.True((bool)aliasMatcher.Invoke(null, ["五中拐杖", "曲柄杖", "Crook", "Crook", CrookId])!);
        Assert.True((bool)aliasMatcher.Invoke(null, ["拐杖", "曲柄杖", "Crook", "Crook", CrookId])!);
        Assert.True((bool)aliasMatcher.Invoke(null, ["拐杖", "狮首手杖", "Lion Cane", "Lion Cane", LionCaneId])!);
        Assert.True((bool)aliasMatcher.Invoke(null, ["老鹰", "巨鹰", "Great Eagle", "Great Eagle", GreatEagleId])!);
        Assert.False((bool)aliasMatcher.Invoke(null, ["五中拐杖", "手术刀", "Scalpel", "Scalpel", ScalpelId])!);
    }

    [Fact]
    public void AllDayStartCatalystAndEconomyItems_HandStashFullHandAndPvpCrossDay_ShouldSpawnReliably()
    {
        var repo = Fx.Repo;
        var cases = new (string Name, string CardId, string Hero, CardTier Tier, string ExpectedSpawnId)[]
        {
            ("SiftingPan", SiftingPanId, HeroNames.Mak, CardTier.Silver, CatalystId),
            ("Alembic", AlembicId, HeroNames.Mak, CardTier.Silver, CatalystId),
            ("MortarAndPestle", MortarAndPestleId, HeroNames.Mak, CardTier.Bronze, CatalystId),
            ("Aludel", AludelId, HeroNames.Mak, CardTier.Bronze, CatalystId),
            ("Cellar", CellarId, HeroNames.Mak, CardTier.Bronze, CatalystId),
            ("PotionPotion", PotionPotionId, HeroNames.Mak, CardTier.Bronze, CatalystId),
            ("Calcinator", CalcinatorId, HeroNames.Mak, CardTier.Bronze, "ef20ec33-7990-41b8-8d8e-47514b503612"),
            ("Retort", RetortId, HeroNames.Mak, CardTier.Bronze, "ef20ec33-7990-41b8-8d8e-47514b503612"),
            ("MoneyTree", MoneyTreeId, HeroNames.Pygmalien, CardTier.Bronze, "f212afe2-08d1-40e3-978b-762d345bc7e5"),
            ("CashRegister", CashRegisterId, HeroNames.Pygmalien, CardTier.Bronze, "f212afe2-08d1-40e3-978b-762d345bc7e5"),
            ("Ledger", LedgerId, HeroNames.Pygmalien, CardTier.Silver, "2aab9e1b-8c8d-49d0-be45-5884731ebb08"),
            ("Pitchfork", PitchforkId, HeroNames.Pygmalien, CardTier.Bronze, "2aab9e1b-8c8d-49d0-be45-5884731ebb08"),
        };

        foreach (var (name, cardId, hero, tier, expectedSpawnId) in cases)
        {
            var tpl = repo.GetCard(cardId);
            Assert.NotNull(tpl);

            foreach (string mode in new[] { "InHand", "InStash", "FullHandToStash", "AlreadyOwnsSpawned" })
            {
                var p = new PlayerState("p1", "P1", hero, 500, 20, 20, 4) { Day = 2, Hour = 1 };
                var prod = new CardInstance(tpl!, tier, instanceId: "prod_1");
                if (mode == "InStash")
                    Assert.True(p.Stash.TryAddAuto(prod));
                else
                    Assert.True(p.Hand.TryAddAuto(prod));

                if (mode == "FullHandToStash")
                {
                    var fillerTpl = repo.GetCard(ScalpelId)!;
                    while (p.Hand.CountFreeUnlockedSlots() > 0)
                        Assert.True(p.Hand.TryAddAuto(new CardInstance(fillerTpl, CardTier.Bronze, instanceId: "fill_" + p.Hand.Cards.Count)));
                }
                else if (mode == "AlreadyOwnsSpawned")
                {
                    var existingTpl = repo.GetCard(expectedSpawnId)!;
                    Assert.True(p.Stash.TryAddAuto(new CardInstance(existingTpl, CardTier.Bronze, instanceId: "exist_1")));
                }

                var batch = OutOfCombatController.OnDayStarted(p, repo, new Random(42));
                int spawnedCount = batch.SpawnedCards.Count(s => string.Equals(s.Card.Template.Id, expectedSpawnId, StringComparison.OrdinalIgnoreCase));
                Assert.True(spawnedCount >= 1, $"[OOC {name} / {mode}] FAILED to spawn {expectedSpawnId}! logs={string.Join(",", batch.TriggeredAbilityLogs)}");
            }
        }

        // 全库扫描全部无前置条件的 TTriggerOnDayStarted + TActionGameSpawnCards 物品/技能（含 Query 类理财卡）
        int verifiedDynamicDayStart = 0;
        foreach (var tpl in repo.CardsById.Values)
        {
            if (tpl.Type is not ("Item" or "Skill")) continue;
            if (string.Equals(tpl.SpawningEligibility, "Never", StringComparison.OrdinalIgnoreCase)) continue;
            bool hasUnconditionalDayStartSpawn = tpl.Abilities.Values.Any(ab =>
                ab?.Trigger?.Type == "TTriggerOnDayStarted"
                && ab.Action?.Type == "TActionGameSpawnCards"
                && (ab.Prerequisites == null || ab.Prerequisites.Count == 0));
            if (!hasUnconditionalDayStartSpawn) continue;

            string hero = tpl.Heroes.FirstOrDefault(h => !string.Equals(h, "Common", StringComparison.OrdinalIgnoreCase)) ?? HeroNames.Vanessa;
            var p = new PlayerState("p1", "P1", hero, 500, 20, 30, 5) { Day = 5, Hour = 1 };
            var ci = new CardInstance(tpl, tpl.DefaultTier, instanceId: "ds_1");
            if (tpl.Type == "Skill")
                p.Skills.Add(ci);
            else
                Assert.True(p.Hand.TryAddAuto(ci));

            var batch = OutOfCombatController.OnDayStarted(p, repo, new Random(1234));
            _output.WriteLine($"[AllDayStart {tpl.InternalName}] spawned={batch.SpawnedCards.Count} ({string.Join(",", batch.SpawnedCards.Select(s => s.Card.Template.InternalName))})");
            Assert.True(batch.SpawnedCards.Count >= 1, $"跨天产出卡 {tpl.InternalName} ({tpl.Id}) 未能产出任何卡牌！");
            verifiedDynamicDayStart++;
        }
        Assert.True(verifiedDynamicDayStart >= 30, $"应至少覆盖 30 张跨天产出卡，实际 {verifiedDynamicDayStart}");

        // 端到端 RunEngine：PvP 跨天（包含满手牌溢出到背包场景）
        foreach (var (name, cardId, heroEnum, tier, expectedSpawnId, fillHand) in new[]
        {
            ("SiftingPan_Hand", SiftingPanId, EHero.Mak, ETier.Silver, CatalystId, false),
            ("SiftingPan_Stash_FullHand", SiftingPanId, EHero.Mak, ETier.Silver, CatalystId, true),
            ("Mortar_Hand", MortarAndPestleId, EHero.Mak, ETier.Bronze, CatalystId, false),
            ("Alembic_Hand", AlembicId, EHero.Mak, ETier.Silver, CatalystId, false),
            ("MoneyTree_Hand", MoneyTreeId, EHero.Pygmalien, ETier.Bronze, "f212afe2-08d1-40e3-978b-762d345bc7e5", false),
            ("CashRegister_Hand", CashRegisterId, EHero.Pygmalien, ETier.Bronze, "f212afe2-08d1-40e3-978b-762d345bc7e5", false),
            ("Calcinator_Hand", CalcinatorId, EHero.Mak, ETier.Bronze, "ef20ec33-7990-41b8-8d8e-47514b503612", false),
            ("Pitchfork_Hand", PitchforkId, EHero.Pygmalien, ETier.Bronze, "2aab9e1b-8c8d-49d0-be45-5884731ebb08", false),
        })
        {
            var run = new RunState
            {
                RunId = "diag_" + name,
                GameModeId = Fx.Pool.DefaultGameModeId,
                Hero = heroEnum,
                PlayMode = EPlayMode.Unranked,
                RngSeed = 777,
                CustomRules = new CustomRunRuleSet(),
            };
            var engine = new RunEngine(run, Fx.Pool, Fx.CreateMonstersCopy(), Fx.LevelUps, Fx.Mode, Fx.Repo, Fx.Ghosts);
            engine.StartRun();

            var coreTpl = Fx.Repo.GetCard(cardId)!;
            var ci = new CardInstance(coreTpl, ShopEngine.ToCoreTier(tier), instanceId: "itm_prod");
            var sec = name.Contains("Stash") ? EInventorySection.Stash : EInventorySection.Hand;
            int slot = sec == EInventorySection.Stash ? 0 : 3;
            var grid = sec == EInventorySection.Stash ? run.StashGrid : run.HandGrid;
            Assert.True(grid.TryPlaceOrShift(ci, slot));
            var entry = new RunState.CardEntry
            {
                InstanceId = ci.InstanceId,
                TemplateId = Guid.Parse(cardId),
                Type = ECardType.Item,
                Size = ShopEngine.ParseSize(coreTpl.Size),
                Tier = tier,
                Owner = ECombatantId.Player,
                Section = sec,
                Socket = (EContainerSocketId)slot,
            };
            entry.BindAlignedCoreCard(ci);
            run.Cards[entry.InstanceId] = entry;

            if (fillHand)
            {
                var fillerTpl = Fx.Repo.GetCard(ScalpelId)!;
                int idx = 0;
                while (run.HandGrid.CountFreeUnlockedSlots() > 0)
                {
                    var f = new CardInstance(fillerTpl, CardTier.Bronze, instanceId: $"fill_{idx++}");
                    Assert.True(run.HandGrid.TryAddAuto(f));
                    var fe = new RunState.CardEntry
                    {
                        InstanceId = f.InstanceId,
                        TemplateId = Guid.Parse(ScalpelId),
                        Type = ECardType.Item,
                        Size = ECardSize.Small,
                        Tier = ETier.Bronze,
                        Owner = ECombatantId.Player,
                        Section = EInventorySection.Hand,
                        Socket = (EContainerSocketId)f.StartSlot,
                    };
                    fe.BindAlignedCoreCard(f);
                    run.Cards[fe.InstanceId] = fe;
                }
            }

            Assert.Null(engine.Handle(new CheatCommand { Args = ["hour", "6"] }).Error);
            Assert.Null(engine.Handle(new CheatCommand { Args = ["deal"] }).Error);
            var pvpCard = run.Cards[Assert.Single(run.SelectionSet)];
            var pvpOut = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(pvpCard.InstanceId) });
            Assert.Null(pvpOut.Error);

            var despawnEvents = pvpOut.CombatDespawnSim?.Events ?? new List<IGameSimEvent>();
            var spawnedEv = despawnEvents.OfType<GameSimEventCardSpawned>()
                .FirstOrDefault(sp => string.Equals(sp.TemplateId, expectedSpawnId, StringComparison.OrdinalIgnoreCase));
            int inRunCards = run.Cards.Values.Count(c => c.Owner == ECombatantId.Player && string.Equals(c.TemplateId.ToString(), expectedSpawnId, StringComparison.OrdinalIgnoreCase));
            Assert.Equal(2u, run.Day);
            Assert.True(inRunCards >= 1, $"[RunEngine {name}] RunState missing spawned card {expectedSpawnId}");
            Assert.NotNull(spawnedEv);
            if (fillHand)
                Assert.Equal(EInventorySection.Stash, spawnedEv!.Section);
        }
    }

    [Fact]
    public void StartingExperience_DefaultIs2_AndMatchesOfficialDay1Hour4LevelUp()
    {
        Assert.Equal(2, GameDefaults.StartingExperience);
        Assert.Equal(2, new GameModeData().StartingExperience);
        Assert.Equal(2, new CustomRunRuleSet().StartingExperience);
        Assert.False(new CustomRunRuleSet().IsCustomPowerModified());
        Assert.True(new CustomRunRuleSet { StartingExperience = 3 }.IsCustomPowerModified());
        Assert.Equal(2, PresetCatalog.Create(EGameModePreset.PureOfficial).StartingExperience);
        Assert.Equal(2, PresetCatalog.Create(EGameModePreset.ExtremeRoguelike).StartingExperience);
        Assert.Equal(6, PresetCatalog.Create(EGameModePreset.EnhancedFun).StartingExperience);
    }
}
