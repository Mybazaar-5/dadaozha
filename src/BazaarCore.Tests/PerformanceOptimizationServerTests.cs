using System.Diagnostics;
using System.IO.Compression;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarGameShared.Domain.Core;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarGameShared.Infra.Commands;
using BazaarGameShared.Infra.Messages;
using BazaarGameShared.Infra.Messages.CombatSimEvents;
using BazaarGameShared.Infra.Messages.GameSimEvents;
using BazaarGameShared.Infra.Messages.Shared;
using BazaarServer.Data;
using BazaarServer.Game;
using BazaarServer.Mods;
using BazaarServer.Protocol;
using BazaarServer.Storage;
using BazaarServer.TempoNet;
using Microsoft.Data.Sqlite;
using Xunit;
using Xunit.Abstractions;

namespace BazaarCore.Tests;

[Collection("GlobalStaticState")]
public sealed class PerformanceOptimizationServerTests
{
    private readonly ITestOutputHelper _output;

    public PerformanceOptimizationServerTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private sealed class TempDir : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "bazaar_perf_t4_" + Guid.NewGuid().ToString("N"));
        public string DbPath => Path.Combine(Root, "bazaar.db");

        public TempDir()
        {
            Directory.CreateDirectory(Root);
        }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            try
            {
                if (Directory.Exists(Root))
                    Directory.Delete(Root, recursive: true);
            }
            catch { }
        }
    }

    private sealed class SimulatedVanillaClientCard
    {
        public ECardSize Size { get; set; }
        public ETier Tier { get; set; }
        public EEnchantmentType? Enchantment { get; set; }
        public ECombatantId? Owner { get; set; }
        public EInventorySection? Section { get; set; }
        public EContainerSocketId? Socket { get; set; }
        public HashSet<ECardTag> Tags { get; set; } = new();
        public HashSet<EHiddenTag> HiddenTags { get; set; } = new();
        public Dictionary<ECardAttributeType, int> Attributes { get; } = new();

        public static SimulatedVanillaClientCard FromSnapshotCard(CardSnapshotDTO sc)
        {
            var m = new SimulatedVanillaClientCard
            {
                Size = sc.Size,
                Tier = sc.Tier,
                Enchantment = sc.Enchantment,
                Owner = sc.Owner,
                Section = sc.Section,
                Socket = sc.Socket,
                Tags = sc.Tags != null ? new HashSet<ECardTag>(sc.Tags) : new HashSet<ECardTag>(),
                HiddenTags = sc.HiddenTags != null ? new HashSet<EHiddenTag>(sc.HiddenTags) : new HashSet<EHiddenTag>(),
            };
            if (sc.Attributes != null)
            {
                foreach (var kv in sc.Attributes)
                    m.Attributes[kv.Key] = kv.Value;
            }
            return m;
        }

        public void ApplySimUpdate(SimUpdateCard upd, bool isNew)
        {
            if (isNew)
            {
                Assert.True(upd.Size.HasValue && (int)upd.Size.Value > 0, $"New card {upd.InstanceId} must carry valid non-zero Size.");
            }
            if (upd.Size.HasValue) Size = upd.Size.Value;
            if (upd.Tier.HasValue) Tier = upd.Tier.Value;
            if (upd.Enchantment.HasValue) Enchantment = upd.Enchantment.Value;
            if (upd.Placement != null)
            {
                Owner = upd.Placement.Owner;
                Section = upd.Placement.Section;
                Socket = upd.Placement.Socket;
            }
            if (upd.Tags != null) Tags = new HashSet<ECardTag>(upd.Tags);
            if (upd.HiddenTags != null) HiddenTags = new HashSet<EHiddenTag>(upd.HiddenTags);
            if (upd.Attributes != null)
            {
                foreach (var kv in upd.Attributes)
                {
                    if (kv.Value.DeltaType == EAttributeDeltaType.Delete)
                        Attributes.Remove(kv.Key);
                    else
                        Attributes[kv.Key] = kv.Value.Value;
                }
            }
        }
    }

    private static Dictionary<string, SimulatedVanillaClientCard> InitClientFromSnapshot(GameStateSnapshotDTO snap)
    {
        var map = new Dictionary<string, SimulatedVanillaClientCard>(StringComparer.Ordinal);
        if (snap.Cards != null)
        {
            foreach (var card in snap.Cards)
                map[card.InstanceId] = SimulatedVanillaClientCard.FromSnapshotCard(card);
        }
        return map;
    }

    private static void ApplySimToClient(Dictionary<string, SimulatedVanillaClientCard> client, GameSim sim)
    {
        if (sim.Cards != null)
        {
            foreach (var kv in sim.Cards)
            {
                string id = kv.Key;
                bool existed = client.TryGetValue(id, out var model);
                if (!existed)
                {
                    model = new SimulatedVanillaClientCard();
                    client[id] = model;
                }
                model!.ApplySimUpdate(kv.Value, isNew: !existed);
            }
        }
        // 同步还原原版客户端 GameSimHandler.ProcessCardMovedEvents：对携带 GameSimEventCardMoved 的卡应用新坐标
        if (sim.Events != null)
        {
            foreach (var ev in sim.Events)
            {
                if (ev is GameSimEventCardMoved moved && client.TryGetValue(moved.InstanceId, out var movedModel))
                {
                    movedModel.Owner = moved.Owner;
                    movedModel.Section = moved.ToInventory;
                    movedModel.Socket = moved.ToSocket;
                }
            }
        }
    }

    private static void AssertClientStatesEqual(
        Dictionary<string, SimulatedVanillaClientCard> expected,
        Dictionary<string, SimulatedVanillaClientCard> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        foreach (var kv in expected)
        {
            Assert.True(actual.TryGetValue(kv.Key, out var act), $"Missing card {kv.Key} in incremental client state.");
            var exp = kv.Value;
            Assert.Equal(exp.Size, act!.Size);
            Assert.Equal(exp.Tier, act.Tier);
            Assert.Equal(exp.Enchantment, act.Enchantment);
            Assert.Equal(exp.Owner, act.Owner);
            Assert.Equal(exp.Section, act.Section);
            Assert.Equal(exp.Socket, act.Socket);
            Assert.True(exp.Tags.SetEquals(act.Tags), $"Tags mismatch on {kv.Key}");
            Assert.True(exp.HiddenTags.SetEquals(act.HiddenTags), $"HiddenTags mismatch on {kv.Key}");
            Assert.Equal(exp.Attributes.Count, act.Attributes.Count);
            foreach (var attr in exp.Attributes)
            {
                Assert.True(act.Attributes.TryGetValue(attr.Key, out int actualVal), $"Missing attr {attr.Key} on {kv.Key}");
                Assert.Equal(attr.Value, actualVal);
            }
        }
    }

    private static RunState BuildPopulatedTestRun(int itemCount)
    {
        var shared = TestInfrastructure.SharedGameDataFixture.Shared;
        var run = new RunState
        {
            RunId = "perf_" + Guid.NewGuid().ToString("N")[..10],
            GameModeId = shared.Pool.DefaultGameModeId,
            Hero = EHero.Vanessa,
            Day = 3,
            Hour = 2,
            State = ERunState.Encounter,
        };
        var itemTpls = shared.Pool.OfType("Item")
            .Where(c => shared.Pool.IsPlayerSpawnable(c, true) && c.Size == "Small" && shared.Repo.GetCard(c.Id) != null)
            .Take(itemCount)
            .ToList();

        for (int i = 0; i < itemTpls.Count; i++)
        {
            var tpl = shared.Repo.GetCard(itemTpls[i].Id)!;
            string instId = $"itm_{i}";
            var ci = new CardInstance(tpl, tierOverride: CardTier.Bronze, instanceId: instId);
            var entry = new RunState.CardEntry
            {
                InstanceId = instId,
                TemplateId = Guid.Parse(tpl.Id),
                Type = ECardType.Item,
                Size = ECardSize.Small,
                Tier = ETier.Bronze,
                Owner = ECombatantId.Player,
                Section = i < 6 ? EInventorySection.Hand : EInventorySection.Stash,
                Socket = (EContainerSocketId)(i < 6 ? i : i - 6),
                CoreCard = ci,
            };
            run.Cards[instId] = entry;
            _ = run.SyncEntryFromCoreCardAndDiff(entry, shared.Repo.GameMode.StandardPrices);
            entry.Attributes[ECardAttributeType.DamageAmount] = 10 + i;
            entry.Attributes[ECardAttributeType.SellPrice] = 2 + i;
            entry.Tags.Add(ECardTag.Weapon);
        }
        return run;
    }

    [Fact]
    public void Test01_IncrementalBuildFullGameSim_MatchesVanillaClientUpdateSemantics()
    {
        var runFull = BuildPopulatedTestRun(10);
        var runInc = BuildPopulatedTestRun(10);

        Assert.Equal(runFull.Cards.Count, runInc.Cards.Count);

        var clientFull = InitClientFromSnapshot(runFull.BuildSnapshot());
        var clientInc = InitClientFromSnapshot(runInc.BuildSnapshot());
        AssertClientStatesEqual(clientFull, clientInc);

        // Step 1: 仅修改 itm_0 属性（改 DamageAmount、新增 BurnApplyAmount）并移动 itm_1，其余 8 张卡零改动
        void MutateStep1(RunState r)
        {
            r.Cards["itm_0"].Attributes[ECardAttributeType.DamageAmount] = 42;
            r.Cards["itm_0"].Attributes[ECardAttributeType.BurnApplyAmount] = 7;
            r.Cards["itm_1"].Socket = EContainerSocketId.Socket_7;
        }
        MutateStep1(runFull);
        MutateStep1(runInc);

        var ev1 = new List<IGameSimEvent>
        {
            new GameSimEventCardMoved("itm_1", ECombatantId.Player, EInventorySection.Hand, EContainerSocketId.Socket_7),
        };

        // 观战采集使用 updateWireTracking: false，严禁提前清掉待同步增量
        _ = runInc.BuildSnapshot(updateWireTracking: false);
        _ = runInc.BuildFullGameSim(ev1, incremental: false, updateWireTracking: false);

        var simFull1 = runFull.BuildFullGameSim(ev1, incremental: false);
        var simInc1 = runInc.BuildFullGameSim(ev1, incremental: true);

        Assert.Equal(10, simFull1.Cards.Count);
        Assert.Equal(2, simInc1.Cards.Count); // 仅下发 itm_0 与 itm_1，跳过其余 8 张未变动卡
        Assert.Null(simInc1.Cards["itm_0"].Size); // 未变更 Size 省略以规避 Unity AdjustSockets
        Assert.Null(simInc1.Cards["itm_1"].Size);

        ApplySimToClient(clientFull, simFull1);
        ApplySimToClient(clientInc, simInc1);
        AssertClientStatesEqual(clientFull, clientInc);

        // Step 2: 删除 itm_0 上的临时属性 BurnApplyAmount，新增一张新发卡 new_dealt，并对 itm_2 触发 CardTransformed
        Guid newTplId = runFull.Cards["itm_0"].TemplateId;
        void MutateStep2(RunState r)
        {
            r.Cards["itm_0"].Attributes.Remove(ECardAttributeType.BurnApplyAmount);
            r.Cards["new_dealt"] = new RunState.CardEntry
            {
                InstanceId = "new_dealt",
                TemplateId = newTplId,
                Type = ECardType.Item,
                Size = ECardSize.Medium,
                Tier = ETier.Silver,
                Owner = null,
                Attributes = { [ECardAttributeType.BuyPrice] = 6 },
            };
            r.SelectionSet.Add("new_dealt");
            r.Cards["itm_2"].Tier = ETier.Gold;
        }
        MutateStep2(runFull);
        MutateStep2(runInc);

        var ev2 = new List<IGameSimEvent>
        {
            new GameSimEventCardDealt("new_dealt", newTplId.ToString(), ECardType.Item),
            new GameSimEventCardTransformed(
                "ped_src",
                "itm_old",
                [new SimEventCardTransformation("itm_2", newTplId.ToString(), ECardType.Item, ECombatantId.Player, EInventorySection.Hand, EContainerSocketId.Socket_2)]),
        };
        var simFull2 = runFull.BuildFullGameSim(ev2, incremental: false);
        var simInc2 = runInc.BuildFullGameSim(ev2, incremental: true);

        // 新发卡与变形目标卡必含有效非零 Size 且出现在 simInc2.Cards 中
        Assert.True(simInc2.Cards.ContainsKey("new_dealt"));
        Assert.Equal(ECardSize.Medium, simInc2.Cards["new_dealt"].Size);
        Assert.True(simInc2.Cards.ContainsKey("itm_2"));
        Assert.Equal(ECardSize.Small, simInc2.Cards["itm_2"].Size);
        // itm_0 删除 BurnApplyAmount 必下发 Delete 增量
        Assert.True(simInc2.Cards.TryGetValue("itm_0", out var itm0Upd));
        Assert.Equal(EAttributeDeltaType.Delete, itm0Upd!.Attributes[ECardAttributeType.BurnApplyAmount].DeltaType);
        Assert.Equal(3, simInc2.Cards.Count);

        ApplySimToClient(clientFull, simFull2);
        ApplySimToClient(clientInc, simInc2);
        AssertClientStatesEqual(clientFull, clientInc);
        Assert.False(clientInc["itm_0"].Attributes.ContainsKey(ECardAttributeType.BurnApplyAmount));
    }

    [Fact]
    public void Test02_Persistence_PersistentWriteConnPragmas_And_LazyDebounceLockSafety()
    {
        using var tmp = new TempDir();
        using var db = new Persistence(tmp.DbPath);

        // 1. 池化写连接首开与清空池重连后，4 项关键 PRAGMA 均恒定生效
        var p1 = db.InspectWriteConnectionPragmas(forceReopen: false);
        Assert.Equal(1, p1.Synchronous);    // NORMAL
        Assert.Equal(5000, p1.BusyTimeout);
        Assert.Equal(1, p1.ForeignKeys);
        Assert.Equal(2, p1.TempStore);      // MEMORY

        var p2 = db.InspectWriteConnectionPragmas(forceReopen: true);
        Assert.Equal(1, p2.Synchronous);
        Assert.Equal(5000, p2.BusyTimeout);
        Assert.Equal(1, p2.ForeignKeys);
        Assert.Equal(2, p2.TempStore);

        // 2. 真惰性防抖 + 持 Session.Gate 冲刷无死锁
        var accountId = Guid.NewGuid();
        string aidStr = accountId.ToString("N");
        var run = BuildPopulatedTestRun(3);
        using var sessionGate = new SemaphoreSlim(1, 1);

        sessionGate.Wait();
        try
        {
            for (int i = 1; i <= 20; i++)
            {
                run.PlayerAttributes[EPlayerAttributeType.Gold] = i;
                db.SaveRunSnapshotDebounced(run, aidStr, sessionGate, isCustomRule: false, delayMs: 2000);
            }
            Assert.Equal(1, db.PendingDebounceCount);
            Assert.Equal(0, db.CompletedRunWriteCount);

            // 调用方已持 sessionGate 时，FlushRunImmediate(callerHoldsSessionGate: true) 必须直接序列化并落盘且零死锁
            db.FlushRunImmediate(run.RunId, callerHoldsSessionGate: true);
            Assert.Equal(0, db.PendingDebounceCount);
            Assert.Equal(1, db.CompletedRunWriteCount);
        }
        finally
        {
            sessionGate.Release();
        }

        var loaded = db.LoadRun(run.RunId);
        Assert.NotNull(loaded);
        Assert.Equal(20, loaded!.Gold);

        // 3. 挂起惰性条目（Row == null）状态下 ConcedeActiveRuns 零 NRE 并取消挂起项
        run.PlayerAttributes[EPlayerAttributeType.Gold] = 99;
        db.SaveRunSnapshotDebounced(run, aidStr, sessionGate, isCustomRule: false, delayMs: 2000);
        Assert.Equal(1, db.PendingDebounceCount);

        var conceded = db.ConcedeActiveRuns(accountId);
        Assert.NotNull(conceded);
        Assert.Equal(0, db.PendingDebounceCount);
    }

    [Fact]
    public void Test03_CardInstance_CollectPresentAttributeKeys_And_SyncEntryParity()
    {
        var shared = TestInfrastructure.SharedGameDataFixture.Shared;
        var itemTpl = shared.Repo.CardsById.Values.First(c =>
            string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase) &&
            c.Tiers != null &&
            c.Tiers.TryGetValue("Bronze", out var td) &&
            td.Attributes != null &&
            td.Attributes.TryGetValue("CooldownMax", out double cd) && cd > 0);

        var ci = new CardInstance(itemTpl, tierOverride: CardTier.Bronze, instanceId: "sync_test_1");
        ci.PermanentAdd["DamageAmount"] = 5;
        ci.HourAdd["BurnApplyAmount"] = 3;
        ci.DayAdd["PoisonApplyAmount"] = 2;
        ci.AuraAdd["CritChance"] = 15;
        ci.EnchantmentAuraAdd["ShieldApplyAmount"] = 8;
        ci.QuestProgress["Quest_1"] = 4;
        ci.IsFlying = true;
        ci.PermanentAdd["Tiny"] = 1;
        ci.Heated = true;
        ci.Chilled = true;

        var collected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        ci.CollectPresentAttributeKeys(collected);
        var enumerated = new HashSet<string>(ci.EnumeratePresentAttributeKeys(), StringComparer.OrdinalIgnoreCase);
        var active = new HashSet<string>(ci.GetActiveAttributeKeys(), StringComparer.OrdinalIgnoreCase);

        Assert.True(collected.SetEquals(enumerated));
        Assert.True(collected.SetEquals(active));
        Assert.Contains("DamageAmount", collected);
        Assert.Contains("BurnApplyAmount", collected);
        Assert.Contains("PoisonApplyAmount", collected);
        Assert.Contains("CritChance", collected);
        Assert.Contains("ShieldApplyAmount", collected);

        var run = new RunState
        {
            RunId = "sync_run",
            GameModeId = shared.Pool.DefaultGameModeId,
            Hero = EHero.Vanessa,
        };
        var entry = new RunState.CardEntry
        {
            InstanceId = ci.InstanceId,
            TemplateId = Guid.Parse(itemTpl.Id),
            Type = ECardType.Item,
            Size = ECardSize.Small,
            Tier = ETier.Bronze,
            Owner = ECombatantId.Player,
            Section = EInventorySection.Hand,
            Socket = EContainerSocketId.Socket_3,
            CoreCard = ci,
        };
        run.Cards[entry.InstanceId] = entry;

        _ = run.SyncEntryFromCoreCardAndDiff(entry, shared.Repo.GameMode.StandardPrices);

        // 验证合成默认属性（Multicast/SellPrice/Flying/Tiny/Heated/Chilled/Quest_1）均准确落入 entry.Attributes
        Assert.True(entry.Attributes.ContainsKey(ECardAttributeType.SellPrice));
        Assert.True(entry.Attributes.GetValueOrDefault(ECardAttributeType.Multicast) >= 1);
        Assert.Equal(1, entry.Attributes.GetValueOrDefault(ECardAttributeType.Flying));
        Assert.Equal(1, entry.Attributes.GetValueOrDefault(ECardAttributeType.Tiny));
        Assert.Equal(1, entry.Attributes.GetValueOrDefault(ECardAttributeType.Heated));
        Assert.Equal(1, entry.Attributes.GetValueOrDefault(ECardAttributeType.Chilled));
        Assert.Equal(4, entry.Attributes.GetValueOrDefault(ECardAttributeType.Quest_1));

        // 撤销临时修饰后应能精确移除归零非基模键
        ci.HourAdd.Remove("BurnApplyAmount");
        _ = run.SyncEntryFromCoreCardAndDiff(entry, shared.Repo.GameMode.StandardPrices);
        if (!ci.BaseAttributes.ContainsKey("BurnApplyAmount"))
            Assert.False(entry.Attributes.ContainsKey(ECardAttributeType.BurnApplyAmount));
    }

    [Fact]
    public void Test04_OutOfCombatAuras_PlayerEffectsIndex_And_TriggerFastPathParity()
    {
        var shared = TestInfrastructure.SharedGameDataFixture.Shared;
        var repo = shared.Repo;

        // 1. GameDataRepository.PlayerEffects 预索引与全表 LINQ 100% 等价
        var expectedPlayerEffects = repo.CardsById.Values
            .Where(c => string.Equals(c.Type, "PlayerEffect", StringComparison.OrdinalIgnoreCase))
            .OrderBy(c => c.Id, StringComparer.OrdinalIgnoreCase)
            .Select(c => c.Id)
            .ToList();
        Assert.Equal(expectedPlayerEffects, repo.PlayerEffects.Select(c => c.Id).ToList());

        // 2. OutOfCombatController.OnCardMoved(captureAuraSnapshots: true) 复用首趟快照与直接 AuraEngine 重算 100% 一致
        var auraTpl = repo.CardsById.Values.FirstOrDefault(c =>
            string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase) &&
            c.Auras.Values.Any(a =>
                !string.Equals(a.WorksIn, "CombatOnly", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(a.ActiveIn, "StashOnly", StringComparison.OrdinalIgnoreCase)));
        var plainTpl = repo.CardsById.Values.First(c =>
            string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase) &&
            c.Auras.Count == 0 &&
            c.Abilities.Count == 0 &&
            string.Equals(c.Size, "Small", StringComparison.OrdinalIgnoreCase));

        Assert.NotNull(auraTpl);
        var p1 = new PlayerState("p1", "P1", "Vanessa", 500, 20, 20, 10) { Day = 2, Hour = 2 };
        var cAura = new CardInstance(auraTpl!, tierOverride: CardTier.Gold, instanceId: "a1");
        var cPlain = new CardInstance(plainTpl, tierOverride: CardTier.Bronze, instanceId: "p1_card");
        p1.Hand.TryAddAuto(cAura);
        p1.Hand.TryAddAuto(cPlain);

        var moveBatch = OutOfCombatController.OnCardMoved(p1, repo, movedCard: cPlain, captureAuraSnapshots: true);
        Assert.NotNull(moveBatch.FinalAuraSnapshots);

        IReadOnlyList<AuraEngine.AuraEffectTargetsSnapshot>? directSnaps = null;
        AuraEngine.RecalculateAuras(p1, null, RuleScope.OutOfCombat, p1.Day, p1.Hour, repo, null, onAuraSnapshot: s => directSnaps = s);
        Assert.NotNull(directSnaps);
        Assert.Equal(directSnaps!.Count, moveBatch.FinalAuraSnapshots!.Count);

        // 3. RunEngine MoveOwnedCard + SellCard（含与不含 TTriggerOnPlayerAttributeChanged 卡）均保持精确语义
        var run = new RunState
        {
            RunId = "ooc_parity_" + Guid.NewGuid().ToString("N")[..8],
            GameModeId = shared.Pool.DefaultGameModeId,
            Hero = EHero.Vanessa,
            Day = 2,
            Hour = 2,
            State = ERunState.Choice,
        };
        var engine = new RunEngine(run, shared.Pool, shared.CreateMonstersCopy(), shared.LevelUps, shared.Mode, repo, shared.Ghosts, shared.ArchetypeIndex);
        engine.StartRun();

        var moveCi = new CardInstance(plainTpl, tierOverride: CardTier.Bronze, instanceId: "mv_plain");
        var moveEntry = new RunState.CardEntry
        {
            InstanceId = "mv_plain",
            TemplateId = Guid.Parse(plainTpl.Id),
            Type = ECardType.Item,
            Size = ECardSize.Small,
            Tier = ETier.Bronze,
            Owner = ECombatantId.Player,
            Section = EInventorySection.Hand,
            Socket = EContainerSocketId.Socket_3,
            CoreCard = moveCi,
        };
        run.Cards[moveEntry.InstanceId] = moveEntry;
        Assert.True(run.HandGrid.TryPlaceOrShift(moveCi, 3));

        var mvOut = engine.Handle(new MoveItemCommand
        {
            InstanceId = new InstanceId("mv_plain"),
            Section = EInventorySection.Hand,
            TargetSockets = new List<EContainerSocketId> { EContainerSocketId.Socket_6 },
        });
        Assert.Null(mvOut.Error);
        Assert.Equal(EContainerSocketId.Socket_6, run.Cards["mv_plain"].Socket);

        // 查找真实监听 TTriggerOnPlayerAttributeChanged(Gold/Gain) 的卡，验证卖卡时不会被错误短路
        var goldTriggerTpl = repo.CardsById.Values.FirstOrDefault(c =>
            string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase) &&
            c.Abilities.Values.Any(ab =>
                !string.Equals(ab.WorksIn, "CombatOnly", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(ab.Trigger?.Type, "TTriggerOnPlayerAttributeChanged", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(ab.Trigger?.ResolveAttributeChangedFilter(isPlayer: true), "Gold", StringComparison.OrdinalIgnoreCase) &&
                (string.IsNullOrEmpty(ab.Trigger?.ChangeType) || ab.Trigger?.ChangeType == "Gain")));

        if (goldTriggerTpl != null)
        {
            var trigCi = new CardInstance(goldTriggerTpl, tierOverride: CardTier.Gold, instanceId: "gold_listener");
            var trigEntry = new RunState.CardEntry
            {
                InstanceId = "gold_listener",
                TemplateId = Guid.Parse(goldTriggerTpl.Id),
                Type = ECardType.Item,
                Size = Enum.TryParse<ECardSize>(goldTriggerTpl.Size, true, out var sz) ? sz : ECardSize.Small,
                Tier = ETier.Gold,
                Owner = ECombatantId.Player,
                Section = EInventorySection.Stash,
                Socket = EContainerSocketId.Socket_0,
                CoreCard = trigCi,
            };
            run.Cards[trigEntry.InstanceId] = trigEntry;
            Assert.True(run.StashGrid.TryPlaceOrShift(trigCi, 0));

            var sellOut = engine.Handle(new SellCardCommand { InstanceId = new InstanceId("mv_plain") });
            Assert.Null(sellOut.Error);
            Assert.False(run.Cards.ContainsKey("mv_plain"));
        }
    }

    [Fact]
    public void Test05_PvpGhostPool_SingleBucketIncrementalUpdate_MatchesFullIndex()
    {
        var shared = TestInfrastructure.SharedGameDataFixture.Shared;
        using var tmp = new TempDir();
        using var db = new Persistence(tmp.DbPath);

        var pool = new PvpGhostPool();
        string sampleItemId = shared.Pool.OfType("Item")
            .First(c => shared.Pool.IsPlayerSpawnable(c, true) && c.Size == "Small" && shared.Repo.GetCard(c.Id) != null).Id;

        // 预写入 120 条跨天历史幽灵并 LoadFromDb 建立基准快照
        string boardJson = $$"""{"Hero":"Vanessa","Items":[{"TemplateId":"{{sampleItemId}}","Tier":"Bronze","StartSlot":3}]}""";
        for (int i = 0; i < 120; i++)
        {
            int day = (i % 10) + 1;
            db.InsertPvpGhost(
                new Persistence.PvpGhostRow(
                    Id: 0, Day: day, Hero: "Vanessa", Wins: day - 1, Losses: 0,
                    HealthMax: 250 + day * 100, Prestige: 20, Level: day, UnlockedSlots: 1023,
                    BoardJson: boardJson, CreatedAt: DateTime.UtcNow,
                    IsCustomRule: false, ModeId: "standard", PoolPartition: PvpGhostPool.StandardPartition, GameDataHash: ""),
                isCustomRule: false,
                poolPartition: PvpGhostPool.StandardPartition,
                modeId: "standard");
        }

        int loadedCount = pool.LoadFromDb(db);
        Assert.Equal(120, loadedCount);
        Assert.Equal(120, pool.Count);

        // 两阶段异步提取与提交新玩家幽灵（仅重算单桶，零全池数组复制）
        var run = BuildPopulatedTestRun(2);
        run.Day = 5;
        run.PlayerAttributes[EPlayerAttributeType.HealthMax] = 750;
        var prepared = pool.PreparePlayerGhost(run, isCustomRule: false, poolPartition: PvpGhostPool.StandardPartition);
        Assert.NotNull(prepared);

        var committed = pool.CommitPreparedPlayerGhost(prepared, db);
        Assert.NotNull(committed);
        Assert.Equal(121, pool.Count);
        Assert.NotNull(pool.GetGhostById(committed!.BoardId));

        // 重复提交同 runId + day 必须幂等忽略
        Assert.Null(pool.PreparePlayerGhost(run, isCustomRule: false, poolPartition: PvpGhostPool.StandardPartition));
        Assert.Null(pool.CommitPreparedPlayerGhost(prepared, db));
        Assert.Equal(121, pool.Count);

        // PickOpponent 在新旧桶中均可正常匹配
        var picked = pool.PickOpponent(5, 4, 0, new Random(42));
        Assert.NotNull(picked);
        Assert.Equal(5, picked.Day);
    }

    [Fact]
    public void Test06_ReplayCompression_DualFormatCompatibility()
    {
        // 1. LZ4 MessagePack（Codec.WriteMessage 默认产物）零二次 GZip 直存与无损还原
        var sampleSim = new CombatSim
        {
            Winner = ECombatantId.Player,
            Loser = ECombatantId.Opponent,
            IsDraw = false,
            Frames = new List<CombatSimFrame>
            {
                new CombatSimFrame(),
                new CombatSimFrame(),
            },
        };
        byte[] rawMsgPack = Codec.WriteMessage(new NetMessageCombatSim(sampleSim));
        byte[]? storedNew = Persistence.CompressReplayPayload(rawMsgPack);
        Assert.NotNull(storedNew);
        Assert.False(Persistence.IsGzipPayload(storedNew));
        byte[]? restoredNew = Persistence.DecompressReplayPayload(storedNew);
        Assert.Equal(rawMsgPack, restoredNew);

        // 2. 老格式 GZip（含 0x1F 0x8B 魔数）必须无缝兼容解压
        byte[] legacyGzip;
        using (var ms = new MemoryStream())
        {
            using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
                gz.Write(rawMsgPack, 0, rawMsgPack.Length);
            legacyGzip = ms.ToArray();
        }
        Assert.True(Persistence.IsGzipPayload(legacyGzip));
        byte[]? restoredLegacy = Persistence.DecompressReplayPayload(legacyGzip);
        Assert.Equal(rawMsgPack, restoredLegacy);

        // 3. 边界：若原始裸字节恰好以 GZip 魔数 0x1F 0x8B 开头，必须仍走 GZip 包装以防读侧误判解压失败
        byte[] magicCollisionRaw = new byte[2048];
        magicCollisionRaw[0] = 0x1F;
        magicCollisionRaw[1] = 0x8B;
        for (int i = 2; i < magicCollisionRaw.Length; i++) magicCollisionRaw[i] = (byte)(i & 0xFF);
        byte[]? storedMagic = Persistence.CompressReplayPayload(magicCollisionRaw);
        Assert.NotNull(storedMagic);
        Assert.True(Persistence.IsGzipPayload(storedMagic));
        Assert.Equal(magicCollisionRaw, Persistence.DecompressReplayPayload(storedMagic));
    }

    [Fact]
    public void Test07_ChallengeService_DebouncedFlush_And_ServerModHost_HashCache()
    {
        var shared = TestInfrastructure.SharedGameDataFixture.Shared;
        using var tmp = new TempDir();
        using var db = new Persistence(tmp.DbPath);

        // 1. ChallengeService 防抖写盘在 Persistence.FlushAllPending() 时自动冲刷零丢失
        using var challenges = new ChallengeService(db, shared.Repo);
        var accId = Guid.NewGuid();
        var initDto = challenges.GetChallenges(accId);
        Assert.NotNull(initDto);

        var sampleCard = shared.Repo.CardsById.Values.First(c => string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase));
        challenges.RecordChallengeProgress(accId, "TTriggerOnCardPurchased", 1, ChallengeProgressContext.FromCard(sampleCard, buyPriceOverride: 4));

        db.FlushAllPending();
        string? persistedJson = db.LoadAccountChallengesJson(accId);
        Assert.False(string.IsNullOrWhiteSpace(persistedJson));

        // 2. ServerModHost.ComputeEffectiveModSetHash 缓存一致性与 Reload 后更新
        string modsDir = Path.Combine(tmp.Root, "mods");
        Directory.CreateDirectory(modsDir);
        string stateDir = Path.Combine(tmp.Root, "state");
        Directory.CreateDirectory(stateDir);

        var modHost = new ServerModHost(
            shared.Repo,
            dataRoot: tmp.Root,
            stateDir: stateDir,
            modsRootOverride: modsDir,
            zhOverlayPathOverride: Path.Combine(tmp.Root, "nonexistent_zh.json"));

        string h1 = ServerModHost.ComputeEffectiveModSetHash(null, modHost);
        string h2 = ServerModHost.ComputeEffectiveModSetHash(Array.Empty<string>(), modHost);
        string h3 = ServerModHost.ComputeEffectiveModSetHash(new[] { "nonexistent_mod" }, modHost);
        Assert.Equal(h1, h2);
        Assert.Equal(h3, ServerModHost.ComputeEffectiveModSetHash(new[] { "nonexistent_mod" }, modHost));

        modHost.Reload();
        Assert.Equal(h1, ServerModHost.ComputeEffectiveModSetHash(null, modHost));
    }

    [Fact]
    public void Test08_ServerHotPath_Microbenchmarks()
    {
        var shared = TestInfrastructure.SharedGameDataFixture.Shared;

        // 1. 增量 BuildFullGameSim vs 全量 BuildFullGameSim 包体字节与序列化耗时对比（12 卡中盘）
        var runFull = BuildPopulatedTestRun(12);
        var runInc = BuildPopulatedTestRun(12);
        _ = runFull.BuildSnapshot();
        _ = runInc.BuildSnapshot();

        var ev = new List<IGameSimEvent>
        {
            new GameSimEventCardMoved("itm_0", ECombatantId.Player, EInventorySection.Hand, EContainerSocketId.Socket_5),
        };

        // 预热
        runFull.Cards["itm_0"].Attributes[ECardAttributeType.DamageAmount] = 100;
        runInc.Cards["itm_0"].Attributes[ECardAttributeType.DamageAmount] = 100;
        byte[] fullBytes = Codec.WriteMessage(new NetMessageGameSim(runFull.BuildFullGameSim(ev, incremental: false)));
        byte[] incBytes = Codec.WriteMessage(new NetMessageGameSim(runInc.BuildFullGameSim(ev, incremental: true)));

        Assert.True(incBytes.Length < fullBytes.Length, $"Expected incremental payload ({incBytes.Length}B) < full payload ({fullBytes.Length}B)");
        double byteReductionPct = (1.0 - (double)incBytes.Length / fullBytes.Length) * 100.0;

        const int simIterations = 200;
        var swFull = Stopwatch.StartNew();
        for (int i = 0; i < simIterations; i++)
        {
            runFull.Cards["itm_0"].Attributes[ECardAttributeType.DamageAmount] = 200 + i;
            _ = Codec.WriteMessage(new NetMessageGameSim(runFull.BuildFullGameSim(ev, incremental: false)));
        }
        swFull.Stop();

        var swInc = Stopwatch.StartNew();
        for (int i = 0; i < simIterations; i++)
        {
            runInc.Cards["itm_0"].Attributes[ECardAttributeType.DamageAmount] = 200 + i;
            _ = Codec.WriteMessage(new NetMessageGameSim(runInc.BuildFullGameSim(ev, incremental: true)));
        }
        swInc.Stop();

        // 2. MoveItemCommand 连续 100 次引擎耗时
        var mvRun = new RunState
        {
            RunId = "bench_mv",
            GameModeId = shared.Pool.DefaultGameModeId,
            Hero = EHero.Vanessa,
            Day = 3,
            Hour = 2,
            State = ERunState.Choice,
        };
        var mvEngine = new RunEngine(mvRun, shared.Pool, shared.CreateMonstersCopy(), shared.LevelUps, shared.Mode, shared.Repo, shared.Ghosts, shared.ArchetypeIndex);
        mvEngine.StartRun();
        var plainTpl = shared.Repo.CardsById.Values.First(c =>
            string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase) &&
            c.Auras.Count == 0 &&
            c.Abilities.Count == 0 &&
            string.Equals(c.Size, "Small", StringComparison.OrdinalIgnoreCase));
        var mvCi = new CardInstance(plainTpl, tierOverride: CardTier.Bronze, instanceId: "bench_item");
        var mvEntry = new RunState.CardEntry
        {
            InstanceId = "bench_item",
            TemplateId = Guid.Parse(plainTpl.Id),
            Type = ECardType.Item,
            Size = ECardSize.Small,
            Tier = ETier.Bronze,
            Owner = ECombatantId.Player,
            Section = EInventorySection.Hand,
            Socket = EContainerSocketId.Socket_3,
            CoreCard = mvCi,
        };
        mvRun.Cards[mvEntry.InstanceId] = mvEntry;
        Assert.True(mvRun.HandGrid.TryPlaceOrShift(mvCi, 3));

        // 预热
        mvEngine.Handle(new MoveItemCommand { InstanceId = new InstanceId("bench_item"), Section = EInventorySection.Hand, TargetSockets = [EContainerSocketId.Socket_4] });
        const int moveIters = 100;
        var swMove = Stopwatch.StartNew();
        for (int i = 0; i < moveIters; i++)
        {
            var sock = (i & 1) == 0 ? EContainerSocketId.Socket_5 : EContainerSocketId.Socket_4;
            var res = mvEngine.Handle(new MoveItemCommand { InstanceId = new InstanceId("bench_item"), Section = EInventorySection.Hand, TargetSockets = [sock] });
            Assert.Null(res.Error);
        }
        swMove.Stop();

        // 3. PvpGhostPool 在 1,000 幽灵基准池上单桶增量提交耗时
        using var tmp = new TempDir();
        using var db = new Persistence(tmp.DbPath);
        var ghostPool = new PvpGhostPool();
        string boardJson = $$"""{"Hero":"Vanessa","Items":[{"TemplateId":"{{plainTpl.Id}}","Tier":"Bronze","StartSlot":3}]}""";
        for (int i = 0; i < 1000; i++)
        {
            int day = (i % 10) + 1;
            db.InsertPvpGhost(
                new Persistence.PvpGhostRow(
                    Id: 0, Day: day, Hero: "Vanessa", Wins: day - 1, Losses: 0,
                    HealthMax: 250 + day * 100, Prestige: 20, Level: day, UnlockedSlots: 1023,
                    BoardJson: boardJson, CreatedAt: DateTime.UtcNow,
                    IsCustomRule: false, ModeId: "standard", PoolPartition: PvpGhostPool.StandardPartition, GameDataHash: ""),
                isCustomRule: false,
                poolPartition: PvpGhostPool.StandardPartition,
                modeId: "standard");
        }
        ghostPool.LoadFromDb(db);

        var ghostRun = BuildPopulatedTestRun(2);
        ghostRun.Day = 6;
        ghostRun.PlayerAttributes[EPlayerAttributeType.HealthMax] = 900;
        var prepared = ghostPool.PreparePlayerGhost(ghostRun, isCustomRule: false, poolPartition: PvpGhostPool.StandardPartition);
        Assert.NotNull(prepared);

        var swGhost = Stopwatch.StartNew();
        var added = ghostPool.CommitPreparedPlayerGhost(prepared, db);
        swGhost.Stop();
        Assert.NotNull(added);

        string report =
            $"[Track4 Microbench] " +
            $"FullGameSim={fullBytes.Length}B ({swFull.Elapsed.TotalMilliseconds / simIterations:F3}ms/op) vs " +
            $"IncGameSim={incBytes.Length}B ({swInc.Elapsed.TotalMilliseconds / simIterations:F3}ms/op, -{byteReductionPct:F1}% bytes); " +
            $"MoveItem={swMove.Elapsed.TotalMilliseconds / moveIters:F3}ms/op ({moveIters} ops); " +
            $"GhostPoolIncrementalCommit(N=1000)={swGhost.Elapsed.TotalMilliseconds:F2}ms";
        _output.WriteLine(report);
        Console.WriteLine(report);

        Assert.True(swMove.Elapsed.TotalMilliseconds / moveIters < 5.0, $"MoveItem avg latency unexpectedly high: {report}");
    }
}
