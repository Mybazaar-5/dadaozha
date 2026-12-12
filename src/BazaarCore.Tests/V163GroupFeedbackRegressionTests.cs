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
using Xunit.Abstractions;

namespace BazaarCore.Tests;

public class V163GroupFeedbackRegressionTests
{
    private readonly ITestOutputHelper _out;
    private static readonly Lazy<GameDataRepository> SharedRepo = new(() => TestInfrastructure.SharedGameDataFixture.Shared.Repo);

    public V163GroupFeedbackRegressionTests(ITestOutputHelper output) => _out = output;

    [Fact]
    public void T1_TractorBeam_DestroysOnlyNextItemToTheRightPerFire()
    {
        var repo = SharedRepo.Value;
        var p1 = new PlayerState("p1", "P1", "Dooley", 5000) { Day = 6, Hour = 1 };
        var p2 = new PlayerState("p2", "P2", "Vanessa", 5000) { Day = 6, Hour = 1 };

        var tbTpl = repo.GetCard("f929af85-1186-456a-89df-3474b32b443f")!;
        var smallItem = repo.CardsById.Values.First(c => c.Type == "Item" && c.Size == "Small" && c.StartingTier == "Bronze");

        var tb = new CardInstance(tbTpl, CardTier.Gold, null, "tb_1");
        var r1 = new CardInstance(smallItem, CardTier.Bronze, null, "r_1");
        var r2 = new CardInstance(smallItem, CardTier.Bronze, null, "r_2");
        var r3 = new CardInstance(smallItem, CardTier.Bronze, null, "r_3");

        Assert.True(p1.Hand.TryAddAuto(tb));
        Assert.True(p1.Hand.TryAddAuto(r1));
        Assert.True(p1.Hand.TryAddAuto(r2));
        Assert.True(p1.Hand.TryAddAuto(r3));

        var sim = CombatSimulator.Simulate(repo, p1, p2, seed: 101, recordEvents: true);
        var destroyedEvents = sim.Events.Where(e => e.Type == CombatEventType.CardDestroyed && e.SourceCardInstanceId == "tb_1").ToList();
        _out.WriteLine($"TractorBeam destroyed events: {string.Join(", ", destroyedEvents.Select(e => $"{e.TimeMs}ms:{e.TargetCardInstanceId}"))}");

        Assert.True(destroyedEvents.Count >= 1);
        int firstTime = destroyedEvents[0].TimeMs;
        var atFirstTime = destroyedEvents.Where(e => e.TimeMs == firstTime).ToList();
        Assert.Single(atFirstTime);
        Assert.Equal("r_1", atFirstTime[0].TargetCardInstanceId);

        if (destroyedEvents.Count >= 2)
        {
            Assert.True(destroyedEvents[1].TimeMs > firstTime);
            Assert.Equal("r_2", destroyedEvents[1].TargetCardInstanceId);
        }
    }

    [Fact]
    public void T3_InfernalGreatsword_Toxic_PoisonUsesPostEnemyBurnDamage()
    {
        var repo = SharedRepo.Value;
        var p1 = new PlayerState("p1", "P1", "Vanessa", 5000) { Day = 10, Hour = 1 };
        var p2 = new PlayerState("p2", "P2", "Pygmalien", 5000) { Day = 10, Hour = 1 };
        p2.Burn = 100;

        var swordTpl = repo.GetCard("3c9c0a73-ea2e-4ff2-be75-fd4363f72d37")!;
        var sword = new CardInstance(swordTpl, CardTier.Diamond, "Toxic", "sword_1");
        Assert.True(p1.Hand.TryAddAuto(sword));

        var sim = CombatSimulator.Simulate(repo, p1, p2, seed: 202, recordEvents: true);
        foreach (var e in sim.Events.Where(e => e.SourceCardInstanceId == "sword_1").Take(15))
        {
            _out.WriteLine($"{e.TimeMs}ms {e.Type} val={e.Value} detail={e.Detail}");
        }
        var firstPoison = sim.Events.FirstOrDefault(e => e.Type == CombatEventType.PoisonApplied && e.SourceCardInstanceId == "sword_1");
        var firstBurn = sim.Events.FirstOrDefault(e => e.Type == CombatEventType.BurnApplied && e.SourceCardInstanceId == "sword_1");
        Assert.NotNull(firstBurn);
        Assert.NotNull(firstPoison);
        _out.WriteLine($"First Burn={firstBurn!.Value}, First Poison={firstPoison!.Value}, Final sword Damage={sword.GetAttribute("DamageAmount")}, BurnApply={sword.GetAttribute("BurnApplyAmount")}, PoisonApply={sword.GetAttribute("PoisonApplyAmount")}");
        Assert.True(firstPoison.Value > firstBurn.Value, $"Expected Toxic Poison ({firstPoison.Value}) > initial Burn ({firstBurn.Value}) after Ability 2 gained Opponent Burn.");
    }

    [Fact]
    public void T4_BookOfSecrets_SpawnsSkillEvenWith45SkillsOwned()
    {
        var repo = SharedRepo.Value;
        var p1 = new PlayerState("p1", "P1", "Vanessa", 2000) { Day = 20, Hour = 1 };
        var allNonLegSkills = repo.CardsById.Values.Where(c => c.Type == "Skill" && c.StartingTier != "Legendary").Take(45).ToList();
        int idx = 0;
        foreach (var sk in allNonLegSkills)
            p1.Skills.Add(new CardInstance(sk, CardTier.Gold, null, $"sk_{idx++}"));

        var bookTpl = repo.CardsById.Values.First(c => c.Id.StartsWith("a34b3465", StringComparison.OrdinalIgnoreCase));
        var book = new CardInstance(bookTpl, CardTier.Gold, null, "book_1");
        Assert.True(p1.Hand.TryAddAuto(book));

        var batch = OutOfCombatController.OnDayStarted(p1, repo, new Random(303));
        _out.WriteLine($"BookOfSecrets skills before=45, after={p1.Skills.Count}, spawned={batch.SpawnedCards.Count}, logs={string.Join(";", batch.TriggeredAbilityLogs)}");
        Assert.Equal(46, p1.Skills.Count);
    }

    [Fact]
    public void T6_Endless80Skills_CombatAndAuraPerfProfile()
    {
        var repo = SharedRepo.Value;
        var p1 = new PlayerState("p1", "P1", "Vanessa", 8000) { Day = 46, Hour = 6 };
        var p2 = new PlayerState("p2", "P2", "Pygmalien", 8000) { Day = 46, Hour = 6 };

        var items = repo.CardsById.Values
            .Where(c => c.Type == "Item" && c.Size == "Small" && c.StartingTier != "Legendary" && c.Abilities.Count > 0)
            .Take(16).ToList();
        for (int i = 0; i < 8; i++) p1.Hand.TryAddAuto(new CardInstance(items[i], CardTier.Diamond, null, $"p1i_{i}"));
        for (int i = 8; i < 16; i++) p2.Hand.TryAddAuto(new CardInstance(items[i], CardTier.Diamond, null, $"p2i_{i}"));

        var skills = repo.CardsById.Values
            .Where(c => c.Type == "Skill" && (c.Abilities.Count > 0 || c.Auras.Count > 0))
            .Take(100).ToList();
        for (int i = 0; i < 80 && i < skills.Count; i++)
            p1.Skills.Add(new CardInstance(skills[i], CardTier.Diamond, null, $"p1sk_{i}"));
        for (int i = 80; i < 100 && i < skills.Count; i++)
            p2.Skills.Add(new CardInstance(skills[i], CardTier.Diamond, null, $"p2sk_{i}"));

        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (int r = 0; r < 10; r++)
            AuraEngine.RecalculateAuras(p1, null, RuleScope.OutOfCombat, 46, 6, repo);
        long oocAuraMs = sw.ElapsedMilliseconds;

        var perf = new AuraEngine.AuraPerfCounter();
        AuraEngine.ActivePerfCounter = perf;
        sw.Restart();
        var sim = CombatSimulator.Simulate(repo, p1, p2, seed: 4646, recordEvents: true);
        long combatMs = sw.ElapsedMilliseconds;
        AuraEngine.ActivePerfCounter = null;
        double auraMs = perf.ElapsedStopwatchTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        _out.WriteLine($"[Endless80Skills] 10x OOC Aura={oocAuraMs}ms, CombatSim={combatMs}ms (Aura={auraMs:F1}ms, RecalcCalls={perf.RecalcCalls}, NonEmpty={perf.NonEmptyRecalcCalls}, Passes={perf.TotalPasses}, AppliedEvals={perf.AppliedAurasEvaluated}), DurationMs={sim.DurationMs}, Events={sim.Events.Count}");
        Assert.True(combatMs < 15000, $"Combat simulation with 80 skills took too long: {combatMs}ms");
    }

    private static (RunState Run, RunEngine Engine) CreateStartedServerEngine(int seed = 16301)
    {
        var fx = TestInfrastructure.SharedGameDataFixture.Shared;
        var run = new RunState
        {
            RunId = "v163_" + Guid.NewGuid().ToString("N")[..8],
            GameModeId = fx.Pool.DefaultGameModeId != Guid.Empty ? fx.Pool.DefaultGameModeId : Guid.NewGuid(),
            Hero = EHero.Vanessa,
            PlayMode = EPlayMode.Ranked,
            RngSeed = seed,
        };
        var engine = new RunEngine(run, fx.Pool, fx.CreateMonstersCopy(), fx.LevelUps, fx.Mode, fx.Repo, new PvpGhostPool());
        var startOut = engine.StartRun();
        Assert.Null(startOut.Error);
        return (run, engine);
    }

    private static RunState.CardEntry AddOwnedServerItem(RunState run, string templateId, int slot, ETier tier = ETier.Silver)
    {
        var fx = TestInfrastructure.SharedGameDataFixture.Shared;
        var coreTpl = fx.Repo.GetCard(templateId)!;
        var core = new CardInstance(coreTpl, ShopEngine.ToCoreTier(tier), null, $"owned_{Guid.NewGuid():N}") { StartSlot = slot };
        run.HandGrid.UnlockedMask = run.UnlockedSlots;
        Assert.True(run.HandGrid.TryPlaceOrShift(core, slot));
        var entry = new RunState.CardEntry
        {
            InstanceId = core.InstanceId,
            TemplateId = Guid.Parse(templateId),
            Type = ECardType.Item,
            Size = ShopEngine.ParseSize(coreTpl.Size),
            Tier = tier,
            Owner = ECombatantId.Player,
            Section = EInventorySection.Hand,
            Socket = (EContainerSocketId)core.StartSlot,
            CoreCard = core,
        };
        RunState.PopulateMetaFromTemplate(entry, fx.Pool.Get(templateId), coreTpl);
        run.SyncEntryFromCoreCardAndDiff(entry, fx.Repo.GameMode.StandardPrices, emitAuraRefreshEvent: false);
        run.Cards[entry.InstanceId] = entry;
        return entry;
    }

    [Fact]
    public void T2a_CompassAndRerollToken_SoldDuringEncounterChoice_RerollsThreeEncounters()
    {
        // #1449：在 Hour 1~5 正常遭遇选择界面卖出罗盘 / 重随代币，必须正确重抽 3 个遭遇并下发 GameSimEventCardDealt
        const string compassId = "6cf87784-bca9-4735-a431-15bc88c97f78";
        const string tokenId = "4889700a-9a3b-4edc-bccb-b2c5b849d917";

        var (run, engine) = CreateStartedServerEngine(16301);
        Assert.Equal(ERunState.Choice, run.State);
        Assert.True(run.Hour <= 5);
        var beforeEncIds = run.SelectionSet.ToList();
        Assert.Equal(3, beforeEncIds.Count);

        var compass = AddOwnedServerItem(run, compassId, slot: 2, tier: ETier.Silver);
        var sellCompassOut = engine.Handle(new SellCardCommand { InstanceId = new InstanceId(compass.InstanceId) });
        Assert.Null(sellCompassOut.Error);
        Assert.Equal(ERunState.Choice, run.State);
        Assert.Equal(3, run.SelectionSet.Count);
        Assert.DoesNotContain(beforeEncIds[0], run.SelectionSet);
        Assert.Contains(sellCompassOut.Events, e => e is GameSimEventCardDealt);
        _out.WriteLine($"Compass reroll OK: before={string.Join(",", beforeEncIds)} -> after={string.Join(",", run.SelectionSet)}");

        var afterCompassEncIds = run.SelectionSet.ToList();
        var token = AddOwnedServerItem(run, tokenId, slot: 2, tier: ETier.Silver);
        var sellTokenOut = engine.Handle(new SellCardCommand { InstanceId = new InstanceId(token.InstanceId) });
        Assert.Null(sellTokenOut.Error);
        Assert.Equal(ERunState.Choice, run.State);
        Assert.Equal(3, run.SelectionSet.Count);
        Assert.DoesNotContain(afterCompassEncIds[0], run.SelectionSet);
        Assert.Contains(sellTokenOut.Events, e => e is GameSimEventCardDealt);
        _out.WriteLine($"RerollToken reroll OK: before={string.Join(",", afterCompassEncIds)} -> after={string.Join(",", run.SelectionSet)}");
    }

    [Fact]
    public void T2b_CompassSoldDuringItemPickupShelf_DoesNotWipePickupItems()
    {
        // #1594：当 Choice 货架上放的是待拾取物品（非遭遇卡）时，卖出罗盘绝不能把货架上的待拾取物品刷没
        const string compassId = "6cf87784-bca9-4735-a431-15bc88c97f78";
        var fx = TestInfrastructure.SharedGameDataFixture.Shared;
        var (run, engine) = CreateStartedServerEngine(16302);

        // 模拟进入拾取物品货架（ERunState.Choice 且 SelectionSet 为 Item 卡）
        foreach (string sid in run.SelectionSet.ToList())
        {
            run.SelectionSet.Remove(sid);
            run.Cards.Remove(sid);
        }
        var pickupItems = fx.Repo.CardsById.Values
            .Where(c => c.Type == "Item" && c.Size == "Small" && c.StartingTier == "Bronze")
            .Take(2).ToList();
        var expectedPickupIds = new List<string>();
        for (int i = 0; i < pickupItems.Count; i++)
        {
            var tpl = pickupItems[i];
            var entry = new RunState.CardEntry
            {
                InstanceId = $"pickup_item_{i}",
                TemplateId = Guid.Parse(tpl.Id),
                Type = ECardType.Item,
                Size = ECardSize.Small,
                Tier = ETier.Bronze,
                Owner = null,
                Section = null,
                Socket = null,
            };
            run.Cards[entry.InstanceId] = entry;
            run.SelectionSet.Add(entry.InstanceId);
            expectedPickupIds.Add(entry.InstanceId);
        }

        var compass = AddOwnedServerItem(run, compassId, slot: 2, tier: ETier.Silver);
        var sellOut = engine.Handle(new SellCardCommand { InstanceId = new InstanceId(compass.InstanceId) });
        Assert.Null(sellOut.Error);
        Assert.Equal(ERunState.Choice, run.State);
        Assert.Equal(expectedPickupIds, run.SelectionSet);
        foreach (var id in expectedPickupIds)
            Assert.True(run.Cards.ContainsKey(id), $"待拾取物品 {id} 不应被罗盘误刷消失");
        _out.WriteLine($"Pickup shelf preserved after selling Compass: {string.Join(",", run.SelectionSet)}");
    }

    [Fact]
    public void T8_B075_LuxuryKiuas_EventPropertyTag_BalconyAndMasterSalesman()
    {
        const string kiuasId = "25035a36-1105-4ef9-81b0-c5bb6926415b";
        const string balconyId = "d7a66bfb-963f-4c13-8c2b-0bef35a650c8";
        const string masterSalesmanId = "b3c7f45e-23f3-44c8-adca-3ca99376e848";

        var repo = SharedRepo.Value;
        var p1 = new PlayerState("p1", "P1", "Pygmalien", 50000) { Day = 10, Hour = 1 };
        var p2 = new PlayerState("p2", "P2", "Vanessa", 500000) { Day = 10, Hour = 1 };

        var kiuas = new CardInstance(repo.GetCard(kiuasId)!, CardTier.Diamond, null, "kiuas_1");
        kiuas.AddTag("Property", DurationTarget.Permanent);
        kiuas.PermanentAdd["SellPrice"] = 58000;
        kiuas.MarkAttributeDirty();

        var balcony = new CardInstance(repo.GetCard(balconyId)!, CardTier.Diamond, null, "balcony_1");
        var salesman = new CardInstance(repo.GetCard(masterSalesmanId)!, CardTier.Diamond, null, "salesman_1");

        Assert.True(p1.Hand.TryAddAuto(kiuas));
        Assert.True(p1.Hand.TryAddAuto(balcony));
        p1.Skills.Add(salesman);

        int preSell = (int)kiuas.GetAttribute("SellPrice");
        int preBurn = preSell;
        double preCd = kiuas.GetAttribute("CooldownMax");
        _out.WriteLine($"PRE-COMBAT: SellPrice={preSell}, BurnApplyAmount={preBurn}, CooldownMax={preCd}, HasProperty={kiuas.HasTag("Property")}");

        var sim = CombatSimulator.Simulate(repo, p1, p2, seed: 7501, recordEvents: true, recordTimeline: true);
        var f0 = sim.Timeline[0].Cards.First(c => c.InstanceId == "kiuas_1");
        var f1 = sim.Timeline.Count > 1 ? sim.Timeline[1].Cards.First(c => c.InstanceId == "kiuas_1") : f0;
        var burnEv = sim.Events.FirstOrDefault(e => e.Type == CombatEventType.BurnApplied && e.SourceCardInstanceId == "kiuas_1");
        _out.WriteLine($"FRAME0: SellPrice={f0.SellPrice}, BurnApplyAmount={f0.BurnApplyAmount}, CooldownMaxMs={f0.CooldownMaxMs}");
        _out.WriteLine($"FRAME1: SellPrice={f1.SellPrice}, BurnApplyAmount={f1.BurnApplyAmount}, CooldownMaxMs={f1.CooldownMaxMs}");
        _out.WriteLine($"FIRST BURN EVENT: {burnEv?.Value} at {burnEv?.TimeMs}ms");

        Assert.True(f0.SellPrice >= preSell * 4 - 10, $"Expected 4x SellPrice in combat (Balcony 2x * MasterSalesman 2x), got {f0.SellPrice} vs pre {preSell}");
        Assert.True(f0.BurnApplyAmount >= preBurn * 4 - 10, $"Expected 4x BurnApplyAmount in combat, got {f0.BurnApplyAmount} vs pre {preBurn}");

        // 同步验证 CombatSimConverter.ToCombatSim 首帧是否把翻倍后的 SellPrice 与 BurnApplyAmount 下发给客户端
        var kiuasEntry = new RunState.CardEntry
        {
            InstanceId = "kiuas_1",
            TemplateId = Guid.Parse(kiuasId),
            Type = ECardType.Item,
            Size = ECardSize.Medium,
            Tier = ETier.Diamond,
            Owner = ECombatantId.Player,
            Section = EInventorySection.Hand,
            Socket = EContainerSocketId.Socket_0,
            CoreCard = kiuas,
        };
        kiuasEntry.Attributes[ECardAttributeType.SellPrice] = preSell;
        kiuasEntry.Attributes[ECardAttributeType.BurnApplyAmount] = preBurn;

        var wireSim = CombatSimConverter.ToCombatSim(
            sim,
            repo,
            new Dictionary<string, CardInstance> { ["kiuas_1"] = kiuas, ["balcony_1"] = balcony, ["salesman_1"] = salesman },
            new Dictionary<string, CardInstance>(),
            new[] { kiuasEntry },
            Array.Empty<RunState.CardEntry>());

        Assert.True(wireSim.Frames.Count > 0);
        Assert.True(wireSim.Frames[0].CardUpdates.TryGetValue(new InstanceId("kiuas_1"), out var f0Cu), "Frame 0 必须下发炉子属性更新");
        Assert.True(f0Cu!.Attributes.TryGetValue(ECardAttributeType.SellPrice, out var sellUpd), "Frame 0 必须下发翻倍后的 SellPrice");
        Assert.True(f0Cu.Attributes.TryGetValue(ECardAttributeType.BurnApplyAmount, out var burnUpd), "Frame 0 必须下发翻倍后的 BurnApplyAmount");
        _out.WriteLine($"WIRE FRAME0: SellPrice {sellUpd!.PreviousValue}->{sellUpd.CurrentValue}, BurnApplyAmount {burnUpd!.PreviousValue}->{burnUpd.CurrentValue}");
        Assert.Equal(f0.SellPrice, sellUpd.CurrentValue);
        Assert.Equal(f0.BurnApplyAmount, burnUpd.CurrentValue);
    }

    [Fact]
    public void EndlessTower_Day48_EnemyAmbush_ExemptsOffenseMultiplierP2_AndUsesTargetHealthMax()
    {
        var shared = TestInfrastructure.SharedGameDataFixture.Shared;
        var repo = shared.Repo;

        var ambushTpl = repo.GetCard("dfe40f90-61de-46dc-b807-0da587140e9d");
        Assert.NotNull(ambushTpl);

        // 找一把普通非 HealthMax 百分比武器，验证常规武器仍正常享受 OffenseMultiplierP2
        var normalWeaponTpl = repo.AllItems.First(t =>
            t.Tiers != null
            && t.Tiers.TryGetValue("Gold", out var td)
            && td.Attributes != null
            && td.Attributes.TryGetValue("DamageAmount", out var dVal) && dVal > 0
            && td.Attributes.TryGetValue("CooldownMax", out var cdVal) && cdVal is >= 1000 and <= 5000
            && !CombatSimulator.IsHealthMaxPercentDamageCard(new CardInstance(t, CardTier.Gold, null, "chk_w")));

        var p1 = new PlayerState("player", "Vanessa", "Vanessa", 242_400, 10, 0, 10) { Day = 48 };
        var p2 = new PlayerState("pvp_endless_d48_test", "Pygmalien", "Pygmalien", 1_622_870, 10, 0, 10) { Day = 48 };
        var ambush = new CardInstance(ambushTpl!, CardTier.Diamond, null, "oppskl_ambush");
        var weapon = new CardInstance(normalWeaponTpl, CardTier.Gold, null, "opp_normal_weapon");
        p2.Skills.Add(ambush);
        Assert.True(p2.Hand.TryAddAuto(weapon));

        Assert.True(CombatSimulator.IsHealthMaxPercentDamageCard(ambush));
        Assert.False(CombatSimulator.IsHealthMaxPercentDamageCard(weapon));

        // 模拟 Day 48 无尽高攻防倍率 OffenseMultiplierP2 = 17.872
        var mods = new CombatModifiers { OffenseMultiplierP2 = 17.872 };
        var sim = CombatSimulator.Simulate(repo, p1, p2, seed: 4801, combatType: "PvP", recordEvents: true, recordTimeline: false, syncPermanentChanges: false, modifiers: mods);

        var ambushDmgEv = sim.Events.FirstOrDefault(e =>
            e.Type == CombatEventType.DamageApplied && e.SourceCardInstanceId == "oppskl_ambush");
        Assert.NotNull(ambushDmgEv);
        Assert.Equal(0, ambushDmgEv!.TimeMs);

        // 预期：仅按 P1 最大生命 242,400 的 30% = 72,720（Custom_0 * 0.0100001 四舍五入为 72,721），
        // 严禁乘以 OffenseMultiplierP2 (17.872x -> 1,299,652)，也严禁误取 P2 最大生命 (1,622,870)
        Assert.InRange(ambushDmgEv.Value, 72_700, 72_750);
        Assert.True(p1.CurrentHealth > 0 || sim.DurationMs > 0, "伏击不应在 t=0 直接秒杀满血玩家");

        // 同时验证普通武器在首次命中时确实享受到 OffenseMultiplierP2 放大
        var weaponDmgEv = sim.Events.FirstOrDefault(e =>
            e.Type == CombatEventType.DamageApplied && e.SourceCardInstanceId == "opp_normal_weapon");
        if (weaponDmgEv != null)
        {
            double baseWeaponDmg = normalWeaponTpl.Tiers!["Gold"].Attributes!["DamageAmount"];
            Assert.True(weaponDmgEv.Value >= baseWeaponDmg * 10.0,
                $"普通武器应继续受 OffenseMultiplierP2 加成，实际={weaponDmgEv.Value}, 基础={baseWeaponDmg}");
        }
    }

    [Fact]
    public void NonMerchantSkillEvent_WithOwnedDiamondSkills_NeverRedealsMaxedDiamondSkills()
    {
        var shared = TestInfrastructure.SharedGameDataFixture.Shared;
        var run = new RunState
        {
            RunId = "run_non_merchant_skill_dedup",
            GameModeId = shared.Pool.DefaultGameModeId,
            Hero = EHero.Vanessa,
            PlayMode = EPlayMode.Unranked,
            RngSeed = 4802,
            MasterSeed = 4802,
        };
        var engine = new RunEngine(run, shared.Pool, shared.CreateMonstersCopy(), shared.LevelUps, shared.Mode, shared.Repo, ghosts: shared.Ghosts);
        Assert.Null(engine.StartRun().Error);
        Assert.Null(engine.Handle(new CheatCommand { Args = ["skipstart"] }).Error);

        // 模拟无尽后期：给玩家塞入 60 个钻石技能（覆盖大量 Strength Training / 常见技能）
        var allSkills = shared.Pool.AllSkills
            .Where(s => Guid.TryParse(s.Id, out _) && shared.Repo.GetCard(s.Id) != null)
            .GroupBy(s => s.Id, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .Take(60)
            .ToList();
        var ownedDiamondIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int seq = 0;
        foreach (var sk in allSkills)
        {
            var coreTpl = shared.Repo.GetCard(sk.Id)!;
            var ci = new CardInstance(coreTpl, CardTier.Diamond, null, $"skl_dia_{++seq:D3}");
            run.Cards[ci.InstanceId] = new RunState.CardEntry
            {
                InstanceId = ci.InstanceId,
                TemplateId = Guid.Parse(sk.Id),
                Type = ECardType.Skill,
                Size = ECardSize.Small,
                Tier = ETier.Diamond,
                Owner = ECombatantId.Player,
                CoreCard = ci,
            };
            ownedDiamondIds.Add(sk.Id);
        }

        // 用非商人技能事件（Strength Training）反复发牌 15 次，严禁再发出已满钻石阶的技能
        var shop = new ShopEngine(run, shared.Pool, shared.Repo);
        const string strengthTrainingId = "224c96ea-da68-4761-bd9d-ecbe46759bb4";
        for (int round = 0; round < 15; round++)
        {
            run.SelectionSet.Clear();
            run.CurrentEncounterSeenTemplateIds.Clear();
            var dealtEvents = shop.DealEncounterShelf(strengthTrainingId, isReroll: false);
            var dealtSkillIds = dealtEvents
                .OfType<GameSimEventCardDealt>()
                .Where(e => e.Type == ECardType.Skill)
                .Select(e => e.TemplateId)
                .ToList();
            foreach (var tid in dealtSkillIds)
            {
                Assert.DoesNotContain(tid, ownedDiamondIds);
            }
        }
    }
}
