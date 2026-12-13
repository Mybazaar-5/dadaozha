using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using BazaarCore.Combat;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarCore.Tests.TestInfrastructure;
using BazaarGameShared.Domain.Core;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarGameShared.Infra.Commands;
using BazaarGameShared.TempoNet.Enums;
using BazaarServer.Data;
using BazaarServer.Game;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// Wave 3（B123 / #2725-#2761）标签光环不动点收敛与全库词条互拷收口回归测试：
/// 1. 复现截图盘面（背包 Cargo Shorts + 场上 Beast of Burden + 双区各自独有词条）验证零排列序乒乓、零假不收敛、双方词条集与 Multicast 100% 一致；
/// 2. 守住群主红线：卖出/移除词条源后下一次快照重算立即同步移除，绝不遗留脏缓存；
/// 3. 验证局外 OOC（RunEngine / OutOfCombatController）、战前快照预求值与战斗中（CombatSimulator + CombatSimConverter）三处口径 100% 一致；
/// 4. 覆盖全库跨区 TAuraActionCardAddTagsBySource 组合（Hunter's Sled ↔ Hunter's Pack、Cauldron ↔ Equipment Van）、
///    超 5 跳技能标签链 + Tiny 属性联动标签重收敛、真实数值成环并存（双炽焰鸡农炮 + 护盾火爪）及非单调增删环安全停机。
/// </summary>
[Collection("ShopEngineStaticState")]
public sealed class Wave3TagAuraConvergenceTests
{
    private const string CargoShortsId = "783cda9d-1550-42d5-9651-51883da5ad66";
    private const string BeastOfBurdenId = "d7cef361-2948-4b18-ad44-9c8b145d22ac";
    private const string TrufflesId = "2aab9e1b-8c8d-49d0-be45-5884731ebb08";
    private const string HandsOfTimeId = "84a27aa9-5606-4418-a2dd-d6e4065e81c9";
    private const string PitchforkId = "ce0ee6fc-ff37-488c-95e1-f975339dec75";
    private const string AbacusId = "a05d23cb-af36-42fa-aab1-568aba7f30c6";
    private const string CrimsonOrchidId = "8df9788e-d7fa-4756-8699-7601749f7b6e";

    private const string HuntersSledId = "035fb538-1939-49de-8219-b6557962f054";
    private const string HuntersPackId = "6e633f92-81a3-4157-912c-bcdb1b9e28f1";
    private const string EquipmentVanId = "e09ba727-16b0-4c9a-a357-73333e9ddbf0";
    private const string CauldronId = "ad02d867-252b-45b5-9625-4480807caeff";

    private const string SeafaringSkillId = "d9bcaba0-0e56-4b62-aec4-d423f33a76cf";
    private const string FriendOfTheSeaSkillId = "ad375e12-445b-4ebf-b33e-f607c06b950c";
    private const string TantiusCarrierId = "2e77aab4-4c38-4f0a-8953-696c55140d8e";
    private const string BestFriendSkillId = "ecd6688d-b319-49d7-858a-33dc778918c7";
    private const string BuddySystemSkillId = "fa2dfc79-67be-4307-95d9-b4279ab58900";

    private const string ChickenCannonId = "d5dd20ef-31ad-4eb7-af8d-3a42eb3008d3";
    private const string FireClawId = "e3070870-881c-497d-879f-2d91e962e0e2";

    private static SharedGameDataFixture.SharedGameDataSnapshot Shared => SharedGameDataFixture.Shared;
    private static GameDataRepository Repo => Shared.Repo;

    private static PlayerState CreatePlayer(string id = "p1", string hero = "Pygmalien", int hp = 5000)
        => new(id, id, hero, initialHealthMax: hp, initialPrestige: 20, initialGold: 100, unlockedHandSlots: 10);

    private static HashSet<string> VisibleTagSet(CardInstance card)
        => card.GetOfficialVisibleTags().ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static CardInstance MakeSyntheticItem(
        string id,
        int width = 1,
        string[]? tags = null,
        Dictionary<string, double>? attrs = null,
        Dictionary<string, AuraDefinition>? auras = null)
    {
        string size = width switch { 3 => "Large", 2 => "Medium", _ => "Small" };
        var baseAttrs = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            ["CooldownMax"] = 5000,
            ["Multicast"] = 1,
        };
        if (attrs != null)
        {
            foreach (var (k, v) in attrs)
                baseAttrs[k] = v;
        }
        var tpl = new CardTemplate
        {
            Id = id,
            InternalName = id,
            Type = "Item",
            Size = size,
            Tags = tags != null ? tags.ToList() : new List<string>(),
            Attributes = baseAttrs,
            Auras = auras ?? new Dictionary<string, AuraDefinition>(),
            Tiers = new Dictionary<string, TierData>
            {
                ["Bronze"] = new TierData
                {
                    Attributes = new Dictionary<string, double>(baseAttrs),
                    AuraIds = auras?.Keys.ToList() ?? new List<string>()
                }
            }
        };
        return new CardInstance(tpl, CardTier.Bronze, instanceId: id);
    }

    private static (RunState Run, RunEngine Engine) CreateRun(EHero hero = EHero.Pygmalien, int seed = 312301)
    {
        var run = new RunState
        {
            RunId = "w3_tag_" + Guid.NewGuid().ToString("N")[..8],
            GameModeId = Shared.Pool.DefaultGameModeId,
            Hero = hero,
            PlayMode = EPlayMode.Unranked,
            Day = 10,
            Hour = 3,
            State = ERunState.Choice,
            UnlockedSlots = 0b11_1111_1111,
            StartSelectionDone = true,
            RngSeed = seed,
        };
        run.PlayerAttributes[EPlayerAttributeType.Gold] = 200;
        run.PlayerAttributes[EPlayerAttributeType.Health] = 4000;
        run.PlayerAttributes[EPlayerAttributeType.HealthMax] = 4000;
        run.PlayerAttributes[EPlayerAttributeType.Level] = 10;
        run.PlayerAttributes[EPlayerAttributeType.Prestige] = 20;

        var shop = new ShopEngine(run, Shared.Pool, Shared.Repo);
        shop.DealHourEncounters();

        var engine = new RunEngine(
            run,
            Shared.Pool,
            Shared.CreateMonstersCopy(),
            Shared.LevelUps,
            Shared.Mode,
            Shared.Repo,
            new PvpGhostPool());
        return (run, engine);
    }

    private static RunState.CardEntry AcquireFreeItemViaEngine(
        RunState run,
        RunEngine engine,
        string templateId,
        CardTier tier)
    {
        var prevState = run.State;
        var prevEnc = run.CurrentEncounterId;
        var savedSelection = run.SelectionSet.ToList();

        var tpl = Repo.GetCard(templateId)!;
        var core = new CardInstance(tpl, tier);
        var shop = new ShopEngine(run, Shared.Pool, Repo);
        var entry = shop.CreateEntryFromCoreInstance(core, isFree: true);
        run.Cards[entry.InstanceId] = entry;
        run.SelectionSet.Clear();
        run.SelectionSet.Add(entry.InstanceId);
        run.State = ERunState.Encounter;
        run.CurrentEncounterId = "b84f1f89-67c3-438e-9b56-48120c317865";

        var res = engine.Handle(new SelectItemCommand { InstanceId = new InstanceId(entry.InstanceId) });
        Assert.Null(res.Error);

        run.State = prevState;
        run.CurrentEncounterId = prevEnc;
        run.SelectionSet.Clear();
        run.SelectionSet.AddRange(savedSelection);
        return run.Cards[entry.InstanceId];
    }

    private static List<EContainerSocketId> SocketsFor(int startSlot, int width)
    {
        var list = new List<EContainerSocketId>(width);
        for (int i = 0; i < width; i++)
            list.Add((EContainerSocketId)(startSlot + i));
        return list;
    }

    [Fact]
    public void B123_CargoShortsStashAndBeastOfBurdenHand_ScreenshotBoard_ConvergesSymmetricallyWithoutNonConvergence()
    {
        var p1 = CreatePlayer("p1_b123");

        // 背包（Stash）：Cargo Shorts(Apparel) + Truffles(Food) + Hands of Time(Relic,Tool) + Pitchfork(Weapon,Tool,带 Tiny 压测 Layer 1)
        var cargo = new CardInstance(Repo.GetCard(CargoShortsId)!, CardTier.Gold, instanceId: "cargo");
        var truffles = new CardInstance(Repo.GetCard(TrufflesId)!, CardTier.Silver, instanceId: "truffles");
        var handsOfTime = new CardInstance(Repo.GetCard(HandsOfTimeId)!, CardTier.Gold, instanceId: "hands_of_time");
        var pitchfork = new CardInstance(Repo.GetCard(PitchforkId)!, CardTier.Gold, instanceId: "pitchfork");
        pitchfork.ModifyAttribute("Tiny", "Add", 1, DurationTarget.Permanent);
        Assert.True(pitchfork.IsTiny);

        Assert.True(p1.Stash.TryPlaceOrShift(cargo, 0));
        Assert.True(p1.Stash.TryPlaceOrShift(truffles, 2));
        Assert.True(p1.Stash.TryPlaceOrShift(handsOfTime, 4));
        Assert.True(p1.Stash.TryPlaceOrShift(pitchfork, 6));

        // 场上（Hand）：Beast of Burden(Weapon,Friend,Vehicle) + Abacus(Tool) + Crimson Orchid(Loot)
        var beast = new CardInstance(Repo.GetCard(BeastOfBurdenId)!, CardTier.Gold, instanceId: "beast");
        var abacus = new CardInstance(Repo.GetCard(AbacusId)!, CardTier.Gold, instanceId: "abacus");
        var orchid = new CardInstance(Repo.GetCard(CrimsonOrchidId)!, CardTier.Diamond, instanceId: "orchid");

        Assert.True(p1.Hand.TryPlaceOrShift(beast, 0));
        Assert.True(p1.Hand.TryPlaceOrShift(abacus, 3));
        Assert.True(p1.Hand.TryPlaceOrShift(orchid, 4));

        long nonConvBefore = CoreAnomalyCounters.Snapshot().AuraNonConvergent;
        AuraEngine.RecalculateAuras(p1, null, RuleScope.OutOfCombat, 15, 3, Repo);
        long nonConvAfter = CoreAnomalyCounters.Snapshot().AuraNonConvergent;

        Assert.Equal(nonConvBefore, nonConvAfter);
        Assert.True(p1.CyclicAuraRuntime == null || !p1.CyclicAuraRuntime.HasActiveCycle,
            "纯标签互拷光环不应误判为数值发散环激活 CyclicAuraRuntime");

        var expectedTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Apparel", "Food", "Relic", "Tool", "Weapon", "Friend", "Vehicle", "Loot"
        };

        var cargoTags = VisibleTagSet(cargo);
        var beastTags = VisibleTagSet(beast);
        Assert.True(expectedTags.SetEquals(cargoTags), $"Cargo Shorts 词条集合不匹配：{string.Join(",", cargoTags)}");
        Assert.True(expectedTags.SetEquals(beastTags), $"Beast of Burden 词条集合不匹配：{string.Join(",", beastTags)}");
        Assert.Equal(9, (int)cargo.GetAttribute("Multicast"));
        Assert.Equal(9, (int)beast.GetAttribute("Multicast"));

        // Layer 1 硬红线：Tiny 绝不污染 AuraTags 或跨卡传染
        Assert.DoesNotContain("Tiny", cargo.AuraTags, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("Tiny", beast.AuraTags, StringComparer.OrdinalIgnoreCase);
        Assert.False(cargo.IsTiny);
        Assert.False(beast.IsTiny);
    }

    [Fact]
    public void B123_SellingOrRemovingTagSource_ImmediatelyDropsTagsWithZeroStaleRetention()
    {
        var p1 = CreatePlayer("p1_sell_redline");

        var cargo = new CardInstance(Repo.GetCard(CargoShortsId)!, CardTier.Gold, instanceId: "cargo");
        var truffles = new CardInstance(Repo.GetCard(TrufflesId)!, CardTier.Silver, instanceId: "truffles");
        var beast = new CardInstance(Repo.GetCard(BeastOfBurdenId)!, CardTier.Gold, instanceId: "beast");
        var orchid = new CardInstance(Repo.GetCard(CrimsonOrchidId)!, CardTier.Diamond, instanceId: "orchid");

        Assert.True(p1.Stash.TryPlaceOrShift(cargo, 0));
        Assert.True(p1.Stash.TryPlaceOrShift(truffles, 2));
        Assert.True(p1.Hand.TryPlaceOrShift(beast, 0));
        Assert.True(p1.Hand.TryPlaceOrShift(orchid, 3));

        AuraEngine.RecalculateAuras(p1, null, RuleScope.OutOfCombat, 10, 2, Repo);
        // 全盘共 6 个词条：Apparel, Food, Weapon, Friend, Vehicle, Loot => Multicast = 1 + 6 = 7
        Assert.Equal(7, (int)cargo.GetAttribute("Multicast"));
        Assert.Equal(7, (int)beast.GetAttribute("Multicast"));
        Assert.Contains("Food", VisibleTagSet(cargo));
        Assert.Contains("Food", VisibleTagSet(beast));

        // 群主红线 #1：卖掉背包里的 Truffles（Food），下一次重算双方立刻同步丢掉 Food，绝不一证永证
        Assert.True(p1.Stash.Remove(truffles));
        AuraEngine.RecalculateAuras(p1, null, RuleScope.OutOfCombat, 10, 2, Repo);

        Assert.DoesNotContain("Food", VisibleTagSet(cargo));
        Assert.DoesNotContain("Food", VisibleTagSet(beast));
        Assert.Equal(6, (int)cargo.GetAttribute("Multicast"));
        Assert.Equal(6, (int)beast.GetAttribute("Multicast"));

        // 群主红线 #2：卖掉背包里的 Cargo Shorts，羊驼立刻不再通过裤子桥接场上 Loot 与裤子 Apparel，只剩自身 3 个词条
        Assert.True(p1.Stash.Remove(cargo));
        AuraEngine.RecalculateAuras(p1, null, RuleScope.OutOfCombat, 10, 2, Repo);

        var beastAfter = VisibleTagSet(beast);
        Assert.Equal(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Weapon", "Friend", "Vehicle" }, beastAfter);
        Assert.Equal(4, (int)beast.GetAttribute("Multicast"));
    }

    [Fact]
    public void B123_EndToEndRunEngine_OocMoveSell_PreCombatSnapshot_AndCombatSim_AllConsistent()
    {
        var (run, engine) = CreateRun(EHero.Pygmalien, seed: 312302);

        // 依次获取并摆入对应区：场上 Beast + Abacus + Crimson Orchid，背包 Cargo Shorts + Truffles + Hands of Time
        var beastEntry = AcquireFreeItemViaEngine(run, engine, BeastOfBurdenId, CardTier.Gold);
        var abacusEntry = AcquireFreeItemViaEngine(run, engine, AbacusId, CardTier.Gold);
        var orchidEntry = AcquireFreeItemViaEngine(run, engine, CrimsonOrchidId, CardTier.Diamond);
        var cargoEntry = AcquireFreeItemViaEngine(run, engine, CargoShortsId, CardTier.Gold);
        var trufflesEntry = AcquireFreeItemViaEngine(run, engine, TrufflesId, CardTier.Silver);
        var handsEntry = AcquireFreeItemViaEngine(run, engine, HandsOfTimeId, CardTier.Gold);

        Assert.Null(engine.Handle(new MoveItemCommand
        {
            InstanceId = new InstanceId(cargoEntry.InstanceId),
            Section = EInventorySection.Stash,
            TargetSockets = SocketsFor(0, 2)
        }).Error);
        Assert.Null(engine.Handle(new MoveItemCommand
        {
            InstanceId = new InstanceId(trufflesEntry.InstanceId),
            Section = EInventorySection.Stash,
            TargetSockets = SocketsFor(2, 1)
        }).Error);
        Assert.Null(engine.Handle(new MoveItemCommand
        {
            InstanceId = new InstanceId(handsEntry.InstanceId),
            Section = EInventorySection.Stash,
            TargetSockets = SocketsFor(3, 2)
        }).Error);

        // 1. 局外 RunEngine / RunState.CardEntry 协议同步态一致（8 词条 => Multicast = 9）
        Assert.True(cargoEntry.Tags.SetEquals(beastEntry.Tags),
            $"RunState 协议标签不一致：Cargo=[{string.Join(",", cargoEntry.Tags)}] vs Beast=[{string.Join(",", beastEntry.Tags)}]");
        Assert.Equal(8, cargoEntry.Tags.Count);
        Assert.Equal(9, cargoEntry.Attributes.GetValueOrDefault(ECardAttributeType.Multicast, 1));
        Assert.Equal(9, beastEntry.Attributes.GetValueOrDefault(ECardAttributeType.Multicast, 1));

        // 2. 局外售出 Truffles（Food），RunState 同步掉词条且双方仍保持一致（7 词条 => Multicast = 8）
        var sellOut = engine.Handle(new SellCardCommand { InstanceId = new InstanceId(trufflesEntry.InstanceId) });
        Assert.Null(sellOut.Error);
        Assert.DoesNotContain(ECardTag.Food, cargoEntry.Tags);
        Assert.DoesNotContain(ECardTag.Food, beastEntry.Tags);
        Assert.True(cargoEntry.Tags.SetEquals(beastEntry.Tags));
        Assert.Equal(7, cargoEntry.Tags.Count);
        Assert.Equal(8, cargoEntry.Attributes.GetValueOrDefault(ECardAttributeType.Multicast, 1));
        Assert.Equal(8, beastEntry.Attributes.GetValueOrDefault(ECardAttributeType.Multicast, 1));

        // 3. 战前快照预求值 + 战斗模拟 CombatSimulator + CombatSimConverter 三处口径 100% 一致（0ms 首帧即满 7 词条 x8，无 50ms 跳变）
        var p1Combat = CreatePlayer("player", "Pygmalien", 4000);
        var p2Combat = CreatePlayer("opponent", "Vanessa", 4000);
        var cBeast = beastEntry.CoreCard!.CloneNonCombatState(beastEntry.InstanceId);
        var cAbacus = abacusEntry.CoreCard!.CloneNonCombatState(abacusEntry.InstanceId);
        var cOrchid = orchidEntry.CoreCard!.CloneNonCombatState(orchidEntry.InstanceId);
        var cCargo = cargoEntry.CoreCard!.CloneNonCombatState(cargoEntry.InstanceId);
        var cHands = handsEntry.CoreCard!.CloneNonCombatState(handsEntry.InstanceId);
        Assert.True(p1Combat.Hand.TryPlaceOrShift(cBeast, 0));
        Assert.True(p1Combat.Hand.TryPlaceOrShift(cAbacus, 3));
        Assert.True(p1Combat.Hand.TryPlaceOrShift(cOrchid, 4));
        Assert.True(p1Combat.Stash.TryPlaceOrShift(cCargo, 0));
        Assert.True(p1Combat.Stash.TryPlaceOrShift(cHands, 2));

        // 战前快照预求值
        AuraEngine.RecalculateAuras(p1Combat, p2Combat, RuleScope.OutOfCombat, 10, 3, Repo);
        Assert.Equal(8, (int)cCargo.GetAttribute("Multicast"));
        Assert.Equal(8, (int)cBeast.GetAttribute("Multicast"));
        Assert.True(VisibleTagSet(cCargo).SetEquals(VisibleTagSet(cBeast)));

        // 战斗中模拟（CombatSimulator）与 CombatSimConverter
        var simRes = CombatSimulator.Simulate(Repo, p1Combat, p2Combat, seed: 312302, combatType: "PVP", recordTimeline: true, recordEvents: true);
        Assert.NotEmpty(simRes.Timeline);
        var frame0 = simRes.Timeline[0];
        var f0Beast = frame0.Cards.First(c => c.InstanceId == cBeast.InstanceId);
        Assert.Equal(8, f0Beast.Multicast);
        Assert.NotNull(f0Beast.Tags);
        Assert.Equal(7, f0Beast.Tags!.Count(CardTagContract.IsOfficialVisibleCardTag));

        if (simRes.Timeline.Count > 1)
        {
            var frame1 = simRes.Timeline[1];
            var f1Beast = frame1.Cards.First(c => c.InstanceId == cBeast.InstanceId);
            Assert.Equal(f0Beast.Multicast, f1Beast.Multicast);
        }

        var p1Entries = new List<RunState.CardEntry> { beastEntry, abacusEntry, orchidEntry, cargoEntry, handsEntry };
        var p1Map = new Dictionary<string, CardInstance>(StringComparer.Ordinal)
        {
            [cBeast.InstanceId] = cBeast,
            [cAbacus.InstanceId] = cAbacus,
            [cOrchid.InstanceId] = cOrchid,
            [cCargo.InstanceId] = cCargo,
            [cHands.InstanceId] = cHands,
        };
        var wireSim = CombatSimConverter.ToCombatSim(
            simRes, Repo, p1Map, new Dictionary<string, CardInstance>(), p1Entries, new List<RunState.CardEntry>());
        Assert.NotEmpty(wireSim.Frames);
    }

    [Fact]
    public void B123_AllCrossZoneAddTagsBySourcePairs_ConvergeSymmetrically()
    {
        // 1. Hunter's Sled (Stash, 抄 Hand) ↔ Hunter's Pack (Hand, 抄 Stash)
        var p1 = CreatePlayer("p1_hunter");
        var sled = new CardInstance(Repo.GetCard(HuntersSledId)!, CardTier.Gold, instanceId: "sled");
        var truffles = new CardInstance(Repo.GetCard(TrufflesId)!, CardTier.Silver, instanceId: "truffles");
        var pack = new CardInstance(Repo.GetCard(HuntersPackId)!, CardTier.Gold, instanceId: "pack");
        var orchid = new CardInstance(Repo.GetCard(CrimsonOrchidId)!, CardTier.Diamond, instanceId: "orchid");

        Assert.True(p1.Stash.TryPlaceOrShift(sled, 0));
        Assert.True(p1.Stash.TryPlaceOrShift(truffles, 2));
        Assert.True(p1.Hand.TryPlaceOrShift(pack, 0));
        Assert.True(p1.Hand.TryPlaceOrShift(orchid, 2));

        AuraEngine.RecalculateAuras(p1, null, RuleScope.OutOfCombat, 8, 2, Repo);

        var expectedHunter = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Vehicle", "Food", "Apparel", "Loot" };
        Assert.True(expectedHunter.SetEquals(VisibleTagSet(sled)));
        Assert.True(expectedHunter.SetEquals(VisibleTagSet(pack)));
        Assert.Equal(5, (int)sled.GetAttribute("Multicast"));

        // 2. Cauldron (Stash, 抄 Hand) ↔ Equipment Van (Hand, 抄 Stash)
        var p2 = CreatePlayer("p2_van");
        var cauldron = new CardInstance(Repo.GetCard(CauldronId)!, CardTier.Gold, instanceId: "cauldron");
        var truffles2 = new CardInstance(Repo.GetCard(TrufflesId)!, CardTier.Silver, instanceId: "truffles2");
        var van = new CardInstance(Repo.GetCard(EquipmentVanId)!, CardTier.Gold, instanceId: "van");
        var orchid2 = new CardInstance(Repo.GetCard(CrimsonOrchidId)!, CardTier.Diamond, instanceId: "orchid2");

        Assert.True(p2.Stash.TryPlaceOrShift(cauldron, 0));
        Assert.True(p2.Stash.TryPlaceOrShift(truffles2, 2));
        Assert.True(p2.Hand.TryPlaceOrShift(van, 0));
        Assert.True(p2.Hand.TryPlaceOrShift(orchid2, 3));

        AuraEngine.RecalculateAuras(p2, null, RuleScope.OutOfCombat, 8, 2, Repo);

        var expectedVan = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Tool", "Food", "Vehicle", "Loot" };
        Assert.True(expectedVan.SetEquals(VisibleTagSet(cauldron)));
        Assert.True(expectedVan.SetEquals(VisibleTagSet(van)));
        // Equipment Van 的 Burn/Shield 均按 4 个词条倍率正确叠算
        double vanCustom0 = van.GetAttribute("Custom_0");
        double vanCustom1 = van.GetAttribute("Custom_1");
        Assert.Equal((int)(van.BaseAttributes.GetValueOrDefault("BurnApplyAmount", 0) + 4 * vanCustom0), (int)van.GetAttribute("BurnApplyAmount"));
        Assert.Equal((int)(van.BaseAttributes.GetValueOrDefault("ShieldApplyAmount", 0) + 4 * vanCustom1), (int)van.GetAttribute("ShieldApplyAmount"));

        // 3. 严格贴合卡面：若 Cargo Shorts 与 Beast of Burden 同时放在场上（Hand），
        //    Beast 只抄 Stash（拿 Food），Cargo 抄 Hand（拿到 Beast 含 Food + 自身 Apparel），不越界互抄
        var p3 = CreatePlayer("p3_both_hand");
        var cargo3 = new CardInstance(Repo.GetCard(CargoShortsId)!, CardTier.Gold, instanceId: "cargo3");
        var beast3 = new CardInstance(Repo.GetCard(BeastOfBurdenId)!, CardTier.Gold, instanceId: "beast3");
        var truffles3 = new CardInstance(Repo.GetCard(TrufflesId)!, CardTier.Silver, instanceId: "truffles3");
        Assert.True(p3.Hand.TryPlaceOrShift(beast3, 0));
        Assert.True(p3.Hand.TryPlaceOrShift(cargo3, 3));
        Assert.True(p3.Stash.TryPlaceOrShift(truffles3, 0));

        AuraEngine.RecalculateAuras(p3, null, RuleScope.OutOfCombat, 8, 2, Repo);
        Assert.Equal(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Weapon", "Friend", "Vehicle", "Food" }, VisibleTagSet(beast3));
        Assert.Equal(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Apparel", "Weapon", "Friend", "Vehicle", "Food" }, VisibleTagSet(cargo3));
        Assert.Equal(5, (int)beast3.GetAttribute("Multicast"));
        Assert.Equal(6, (int)cargo3.GetAttribute("Multicast"));
    }

    [Fact]
    public void B123_LongMultiHopSkillTagChain_AndTinyDependentSeafaring_ConvergePast5Hops()
    {
        var p1 = CreatePlayer("p1_chain");

        // 构造超过 5 跳的真实属性→标签→多技能/物品→跨区互拷→Multicast 全链路：
        // 1) tinyGranter（Medium，属性光环）将右侧中卡 mediumBlank 缩小为 Small（Tiny=1）；
        // 2) Seafaring（Small → Aquatic）命中被缩小的 mediumBlank；
        // 3) Friend of the Sea（Aquatic → Friend）赋予 mediumBlank Friend；
        // 4) Tantius Carrier（Vehicle → Drone）赋予非邻位的 Beast of Burden Drone；
        // 5) Cargo Shorts（Stash 抄 Hand）拿到 Aquatic/Drone 等全部场上词条；
        // 6) Beast of Burden（Hand 抄 Stash）经 Cargo Shorts 桥接拿到 Aquatic 与 Stash 的 Apparel/Food；
        // 7) 双方 Multicast += DistinctTagCount(Self) 精确收敛一致。
        var carrier = new CardInstance(Repo.GetCard(TantiusCarrierId)!, CardTier.Diamond, instanceId: "carrier_chain");
        var tinyGranter = MakeSyntheticItem("tiny_granter", width: 2, tags: Array.Empty<string>(), auras: new()
        {
            ["a0"] = new AuraDefinition
            {
                Id = "a0",
                ActiveIn = "HandOnly",
                WorksIn = "Anywhere",
                Action = JsonSerializer.Deserialize<RuleNode>(
                    """
                    {
                        "$type": "TAuraActionCardModifyAttribute",
                        "AttributeType": "Tiny",
                        "Operation": "Add",
                        "Value": { "$type": "TFixedValue", "Value": 1.0 },
                        "Target": { "$type": "TTargetCardPositional", "Origin": "Self", "TargetMode": "RightCard", "IncludeOrigin": false }
                    }
                    """,
                    GameDatabaseLoader.JsonOptions)!
            }
        });
        var mediumBlank = MakeSyntheticItem("medium_blank", width: 2, tags: Array.Empty<string>());
        var beast = new CardInstance(Repo.GetCard(BeastOfBurdenId)!, CardTier.Gold, instanceId: "beast_chain");
        var cargo = new CardInstance(Repo.GetCard(CargoShortsId)!, CardTier.Gold, instanceId: "cargo_chain");
        var truffles = new CardInstance(Repo.GetCard(TrufflesId)!, CardTier.Silver, instanceId: "truffles_chain");

        Assert.True(p1.Hand.TryPlaceOrShift(carrier, 0));
        Assert.True(p1.Hand.TryPlaceOrShift(tinyGranter, 3));
        Assert.True(p1.Hand.TryPlaceOrShift(mediumBlank, 5));
        Assert.True(p1.Hand.TryPlaceOrShift(beast, 7));
        Assert.True(p1.Stash.TryPlaceOrShift(cargo, 0));
        Assert.True(p1.Stash.TryPlaceOrShift(truffles, 2));

        p1.Skills.Add(new CardInstance(Repo.GetCard(SeafaringSkillId)!, CardTier.Diamond, instanceId: "sk_sea"));
        p1.Skills.Add(new CardInstance(Repo.GetCard(FriendOfTheSeaSkillId)!, CardTier.Diamond, instanceId: "sk_fots"));

        long nonConvBefore = CoreAnomalyCounters.Snapshot().AuraNonConvergent;
        AuraEngine.RecalculateAuras(p1, null, RuleScope.OutOfCombat, 12, 4, Repo);
        long nonConvAfter = CoreAnomalyCounters.Snapshot().AuraNonConvergent;

        Assert.Equal(nonConvBefore, nonConvAfter);
        Assert.True(mediumBlank.IsTiny);
        Assert.Contains("Aquatic", VisibleTagSet(mediumBlank));
        Assert.Contains("Friend", VisibleTagSet(mediumBlank));
        Assert.DoesNotContain("Tiny", mediumBlank.AuraTags, StringComparer.OrdinalIgnoreCase);

        var expected = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Aquatic", "Friend", "Weapon", "Vehicle", "Drone", "Apparel", "Food"
        };
        Assert.True(expected.SetEquals(VisibleTagSet(cargo)), $"Cargo={string.Join(",", VisibleTagSet(cargo))}");
        Assert.True(expected.SetEquals(VisibleTagSet(beast)), $"Beast={string.Join(",", VisibleTagSet(beast))}");
        Assert.Equal(8, (int)cargo.GetAttribute("Multicast"));
        Assert.Equal(8, (int)beast.GetAttribute("Multicast"));

        // 同步验证 Best Friend（场上唯一 Friend → Core）+ Buddy System（Core → Friend）+ Cargo Shorts（Stash 抄 Hand）精准收敛
        var p2 = CreatePlayer("p2_bestfriend");
        var soloFriend = MakeSyntheticItem("solo_friend", width: 2, tags: new[] { "Friend" });
        var cargo2 = new CardInstance(Repo.GetCard(CargoShortsId)!, CardTier.Gold, instanceId: "cargo_bf");
        Assert.True(p2.Hand.TryPlaceOrShift(soloFriend, 0));
        Assert.True(p2.Stash.TryPlaceOrShift(cargo2, 0));
        p2.Skills.Add(new CardInstance(Repo.GetCard(BestFriendSkillId)!, CardTier.Diamond, instanceId: "sk_bf2"));
        p2.Skills.Add(new CardInstance(Repo.GetCard(BuddySystemSkillId)!, CardTier.Diamond, instanceId: "sk_bs2"));
        AuraEngine.RecalculateAuras(p2, null, RuleScope.OutOfCombat, 10, 2, Repo);

        Assert.Contains("Core", VisibleTagSet(soloFriend));
        Assert.Equal(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Apparel", "Friend", "Core" }, VisibleTagSet(cargo2));
        Assert.Equal(4, (int)cargo2.GetAttribute("Multicast"));
    }

    [Fact]
    public void B123_CoexistenceWithRealNumericCyclicAuras_KeepsTagFixedPointAndRespectsSell()
    {
        var p1 = CreatePlayer("p1_numeric_cycle_coexist");

        // 真实数值成环：左炽焰鸡农炮 + 中护盾火爪 + 右炽焰鸡农炮
        var leftCannon = new CardInstance(Repo.GetCard(ChickenCannonId)!, CardTier.Diamond, enchantment: "Fiery", instanceId: "cc_l");
        var fireClaw = new CardInstance(Repo.GetCard(FireClawId)!, CardTier.Diamond, enchantment: "Shielded", instanceId: "fc_m");
        var rightCannon = new CardInstance(Repo.GetCard(ChickenCannonId)!, CardTier.Diamond, enchantment: "Fiery", instanceId: "cc_r");
        var beast = new CardInstance(Repo.GetCard(BeastOfBurdenId)!, CardTier.Gold, instanceId: "beast_c");
        var orchid = new CardInstance(Repo.GetCard(CrimsonOrchidId)!, CardTier.Diamond, instanceId: "orchid_c");

        Assert.True(p1.Hand.TryPlaceOrShift(leftCannon, 0));
        Assert.True(p1.Hand.TryPlaceOrShift(fireClaw, 2));
        Assert.True(p1.Hand.TryPlaceOrShift(rightCannon, 4));
        Assert.True(p1.Hand.TryPlaceOrShift(beast, 6));
        Assert.True(p1.Hand.TryPlaceOrShift(orchid, 9));

        var cargo = new CardInstance(Repo.GetCard(CargoShortsId)!, CardTier.Gold, instanceId: "cargo_c");
        var truffles = new CardInstance(Repo.GetCard(TrufflesId)!, CardTier.Silver, instanceId: "truffles_c");
        Assert.True(p1.Stash.TryPlaceOrShift(cargo, 0));
        Assert.True(p1.Stash.TryPlaceOrShift(truffles, 2));

        // 第 1 次冷启动：数值环正常激活，同时裤子与羊驼首拍即完成标签不动点收敛，双方 Multicast 100% 相等！
        AuraEngine.RecalculateAuras(p1, null, RuleScope.OutOfCombat, 12, 2, Repo);
        Assert.True(p1.CyclicAuraRuntime?.HasActiveCycle == true);
        Assert.True(VisibleTagSet(cargo).SetEquals(VisibleTagSet(beast)));
        int convergedMulti = (int)cargo.GetAttribute("Multicast");
        Assert.Equal(convergedMulti, (int)beast.GetAttribute("Multicast"));
        Assert.Contains("Food", VisibleTagSet(cargo));
        Assert.Contains("Loot", VisibleTagSet(beast));

        // 推进数值环直至 999,999 撞顶停机（IsActivelyGrowing == false；对齐 AuraRandomAndCyclicLoopTests 预置初始灼烧以在 30 步内稳定撞顶）
        fireClaw.PermanentAdd["BurnApplyAmount"] = 250_000;
        for (int s = 0; s < 30 && p1.CyclicAuraRuntime!.IsActivelyGrowing; s++)
            AuraEngine.RecalculateAuras(p1, null, RuleScope.OutOfCombat, 12, 2, Repo);
        Assert.False(p1.CyclicAuraRuntime!.IsActivelyGrowing);
        Assert.Equal(convergedMulti, (int)cargo.GetAttribute("Multicast"));
        Assert.Equal(convergedMulti, (int)beast.GetAttribute("Multicast"));

        // 撞顶停机态下卖掉背包里的 Truffles（Food）：下一次重算仍必须立刻清除双方的 Food 并同步减 1 Multicast！
        Assert.True(p1.Stash.Remove(truffles));
        AuraEngine.RecalculateAuras(p1, null, RuleScope.OutOfCombat, 12, 2, Repo);
        Assert.DoesNotContain("Food", VisibleTagSet(cargo));
        Assert.DoesNotContain("Food", VisibleTagSet(beast));
        Assert.True(VisibleTagSet(cargo).SetEquals(VisibleTagSet(beast)));
        Assert.Equal(convergedMulti - 1, (int)cargo.GetAttribute("Multicast"));
        Assert.Equal(convergedMulti - 1, (int)beast.GetAttribute("Multicast"));
    }

    [Fact]
    public void B123_AdversarialAddAndRemoveTagLoop_TerminatesDeterministicallyWithinCap()
    {
        var p1 = CreatePlayer("p1_adversarial");

        // 构造对抗性非单调增删标签环（A 给没有 Relic 的 B 加 Relic，B 给有 Relic 的自己删 Relic）
        var cardA = MakeSyntheticItem("adv_a", width: 1, tags: new[] { "Tool" }, auras: new()
        {
            ["add_relic"] = new AuraDefinition
            {
                Id = "add_relic",
                ActiveIn = "HandOnly",
                WorksIn = "Anywhere",
                Action = JsonSerializer.Deserialize<RuleNode>(
                    """
                    {
                        "$type": "TAuraActionCardAddTagsList",
                        "Tags": ["Relic"],
                        "Target": {
                            "$type": "TTargetCardPositional",
                            "Origin": "Self",
                            "TargetMode": "RightCard",
                            "IncludeOrigin": false,
                            "Conditions": {
                                "$type": "TCardConditionalTag",
                                "Tags": ["Relic"],
                                "Operator": "None"
                            }
                        }
                    }
                    """,
                    GameDatabaseLoader.JsonOptions)!
            }
        });
        var cardB = MakeSyntheticItem("adv_b", width: 1, tags: new[] { "Weapon" }, auras: new()
        {
            ["rem_relic"] = new AuraDefinition
            {
                Id = "rem_relic",
                ActiveIn = "HandOnly",
                WorksIn = "Anywhere",
                Action = JsonSerializer.Deserialize<RuleNode>(
                    """
                    {
                        "$type": "TAuraActionCardRemoveTagsList",
                        "Tags": ["Relic"],
                        "Target": {
                            "$type": "TTargetCardSelf",
                            "Conditions": {
                                "$type": "TCardConditionalTag",
                                "Tags": ["Relic"],
                                "Operator": "Any"
                            }
                        }
                    }
                    """,
                    GameDatabaseLoader.JsonOptions)!
            }
        });

        Assert.True(p1.Hand.TryPlaceOrShift(cardA, 0));
        Assert.True(p1.Hand.TryPlaceOrShift(cardB, 1));

        // 必须在确定性安全上限内快速结束、零死循环且两次调用结果完全确定性一致
        AuraEngine.RecalculateAuras(p1, null, RuleScope.OutOfCombat, 5, 1, Repo);
        var firstTagsB = VisibleTagSet(cardB);
        AuraEngine.RecalculateAuras(p1, null, RuleScope.OutOfCombat, 5, 1, Repo);
        var secondTagsB = VisibleTagSet(cardB);

        Assert.True(firstTagsB.SetEquals(secondTagsB));
        Assert.Contains("Weapon", secondTagsB);
    }

    [Fact]
    public void B123_HextechDescriptions_UseClearPlayerFacingTagWording()
    {
        foreach (var h in HextechAugmentCatalog.All)
        {
            Assert.DoesNotContain("合法可见词条", h.DescZh);
            Assert.DoesNotContain("合法随机附魔", h.DescZh);
            Assert.DoesNotContain("随机合法附魔", h.DescZh);
        }
    }
}
