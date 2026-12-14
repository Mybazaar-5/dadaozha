using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
using BazaarGameShared.Infra.Messages.GameSimEvents;
using BazaarServer.Data;
using BazaarServer.Diagnostics;
using BazaarServer.Endpoints;
using BazaarServer.Game;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// BUG-YEWW 服务端诊断与协议出口回归测试：
/// 1. 吸血章鱼（Vampire Squid）等单卡自增益光环（TTargetCardSelf：srcId -> srcId）不得被误报为
///    <c>CyclicAura=True(吸血章鱼->吸血章鱼)</c> 或 <c>RecentCombatAuraNonConv=True</c>；
/// 2. 真实跨卡 2 卡成环光环仍保留 <c>HasActiveCyclicAura=True</c>，但当近期战斗 <c>AuraNonConvergentCount==0</c> 时
///    <c>AnyRecentCombatAuraNonConvergent</c> 必须为 <c>false</c>（两者严格解耦，仅真实不收敛 > 0 时报 true）；
/// 3. 正常进入具备刷新能力的商人商店与重掷货架，必须由业务引擎主动下发 <c>GameSimEventRunRerollCostChanged</c>，
///    不再每次进店落入 <c>WireProtocolReconciler</c> 的 <c>WIRE_W3_REROLL_EVENT_FILL</c> 异常补发；
/// 4. 多页野怪战利品 <c>PreparePaginatedMonsterLoot</c> 仅下发 1 条 <c>GameSimEventRunRerollCostChanged</c>（无重复下发）。
/// </summary>
[Collection("GlobalStaticState")]
public sealed class BugYewwDiagnosticsAndRerollTests
{
    private const string VampireSquidId = "2fd7332d-9033-452a-81e4-151b0c966077";

    private static (RunState Run, RunEngine Engine) CreateStartedRun(EHero hero = EHero.Vanessa, int gold = 50)
    {
        var shared = SharedGameDataFixture.Shared;
        var run = new RunState
        {
            RunId = "bug_yeww_" + Guid.NewGuid().ToString("N")[..10],
            GameModeId = shared.Pool.DefaultGameModeId,
            Hero = hero,
            PlayMode = EPlayMode.Unranked,
            Day = 1,
            Hour = 4,
            State = ERunState.Choice,
            UnlockedSlots = 0b00_1111_1111,
            StartSelectionDone = true,
            RngSeed = 20261214,
        };
        run.HandGrid.UnlockedMask = run.UnlockedSlots;
        run.SetBasePlayerAttribute(EPlayerAttributeType.Gold, gold);
        run.SetBasePlayerAttribute(EPlayerAttributeType.HealthMax, 500);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Health, 500);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Prestige, 20);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Level, 1);

        var engine = new RunEngine(
            run,
            shared.Pool,
            shared.CreateMonstersCopy(),
            shared.LevelUps,
            shared.Mode,
            shared.Repo,
            new PvpGhostPool());
        return (run, engine);
    }

    private static RunState.CardEntry PlaceOwnedItem(
        RunState run,
        string templateId,
        ETier tier,
        EInventorySection section,
        uint socket)
    {
        var shared = SharedGameDataFixture.Shared;
        var tpl = shared.Repo.GetCard(templateId)!;
        var poolTpl = shared.Pool.Get(templateId);
        string instId = $"itm_yeww_{run.NextInstanceSeq++}";
        var core = new CardInstance(tpl, ShopEngine.ToCoreTier(tier), null, instId)
        {
            StartSlot = (int)socket,
        };
        var entry = new RunState.CardEntry
        {
            InstanceId = instId,
            TemplateId = Guid.Parse(templateId),
            Type = ECardType.Item,
            Size = ShopEngine.ParseSize(tpl.Size),
            Tier = tier,
            Owner = ECombatantId.Player,
            Section = section,
            Socket = (EContainerSocketId)socket,
        };
        entry.BindAlignedCoreCard(core);
        RunState.PopulateMetaFromTemplate(entry, poolTpl, tpl);
        run.Cards[instId] = entry;
        var grid = section == EInventorySection.Hand ? run.HandGrid : run.StashGrid;
        Assert.True(grid.TryPlaceOrShift(core, (int)socket));
        return entry;
    }

    private static CombatResult BuildSyntheticCombatResult(int auraNonConvergentCount)
    {
        return new CombatResult
        {
            WinnerPlayerId = "player",
            LoserPlayerId = "opponent",
            Player1Hero = "Vanessa",
            Player2Hero = "Common",
            DurationMs = 4500,
            Player1RemainingHp = 420,
            Player2RemainingHp = 0,
            Player1TotalDamageDealt = 250,
            Player2TotalDamageDealt = 80,
            Events = new List<CombatEvent>(),
            Timeline = new List<CombatTickState>
            {
                new CombatTickState
                {
                    TimeMs = 0,
                    P1Hp = 500, P1MaxHp = 500,
                    P2Hp = 250, P2MaxHp = 250,
                },
                new CombatTickState
                {
                    TimeMs = 4500,
                    P1Hp = 420, P1MaxHp = 500,
                    P2Hp = 0, P2MaxHp = 250,
                },
            },
            Anomalies = new CombatAnomalySummary(
                StatGainBudgetHits: 0,
                TickActionBudgetHits: 0,
                DispatchDepthHits: 0,
                IcdQueueDropped: 0,
                EventTruncatedCount: 0,
                NumericSanitizedCount: 0,
                AuraNonConvergentCount: auraNonConvergentCount,
                SandstormAntiStallTicks: 0,
                TotalActionCircuitBroken: false,
                TotalActionsExecuted: 10,
                AnomalyCodes: new List<string>()),
        };
    }

    private const string AndeMerchantId = "705c0d8e-8513-49ce-82e8-81782cdac316";

    private static string FindActiveRerollMerchantId(GameDataRepository repo)
    {
        // 优先复现 BUG-YEWW 现场商人安德（Ande），若不可用再回退扫描首个具备有效刷新规则的非调试商人
        var ande = repo.GetCard(AndeMerchantId);
        if (ande?.SelectionContext?.Rules?.RerollRules is { } andeRr
            && andeRr.GetEffectiveStartingCost() >= 1
            && (andeRr.GetEffectiveAllowedRerolls() ?? int.MaxValue) >= 1)
        {
            return ande.Id;
        }
        foreach (var c in repo.CardsById.Values)
        {
            if (c.Type != "EventEncounter") continue;
            if (c.InternalName != null && (c.InternalName.Contains("[DEBUG]") || c.InternalName.Contains("Tutorial")))
                continue;
            var rr = c.SelectionContext?.Rules?.RerollRules;
            if (rr != null && rr.GetEffectiveStartingCost() >= 1 && (rr.GetEffectiveAllowedRerolls() ?? int.MaxValue) >= 1)
                return c.Id;
        }
        throw new InvalidOperationException("未能在 GameData.db 中找到具备有效刷新规则的非调试商人");
    }

    [Fact]
    public void IncidentSnapshot_SingleCardSelfAura_VampireSquid_NotReportedAsCyclicOrNonConvergent()
    {
        var fx = SharedGameDataFixture.Shared;
        var (run, engine) = CreateStartedRun(EHero.Vanessa);
        var squid = PlaceOwnedItem(run, VampireSquidId, ETier.Silver, EInventorySection.Hand, 3);

        // 触发真实局外光环刷新（手牌位 3 -> 4），确认 Vampire Squid 的自增益光环确实写入了自边
        var moveOut = engine.Handle(new MoveItemCommand
        {
            InstanceId = new InstanceId(squid.InstanceId),
            Section = EInventorySection.Hand,
            TargetSockets = [EContainerSocketId.Socket_4],
        });
        Assert.Null(moveOut.Error);

        // 即便手动补充自边，单卡自增益也严禁被判为跨卡反馈环
        if (!run.LastOutOfCombatAuraTargets.Values.Any(s => s.Contains("C:" + squid.InstanceId)))
        {
            run.LastOutOfCombatAuraTargets[$"{squid.InstanceId}|aura_0"] =
                new HashSet<string>(StringComparer.Ordinal) { "C:" + squid.InstanceId };
        }

        string tempDir = Path.Combine(Path.GetTempPath(), "bazaar_yeww_squid_" + Guid.NewGuid().ToString("N"));
        try
        {
            var recorder = new FlightRecorderService(tempDir);
            IncidentSnapshotBuilder.BindRuntimeServices(fx.Repo, null);
            recorder.RecordRunHeader(run);
            recorder.RecordCombatCheckpoint(
                run,
                BuildSyntheticCombatResult(auraNonConvergentCount: 0),
                opponentLabel: "Banannabal",
                isPvp: false,
                combatSeed: 1214);

            var combatRec = Assert.Single(recorder.CombatDiagnostics.GetRecent(5));
            Assert.False(combatRec.HasCyclicAura);
            Assert.Equal(0, combatRec.AuraNonConvergentCount);

            var snap = IncidentSnapshotBuilder.BuildSnapshot(
                activeRun: run,
                activeSession: null,
                repo: fx.Repo,
                modHost: null,
                ghostPool: null,
                errorRing: new DiagnosticsRingBuffer(),
                flightRecorder: recorder,
                persistence: null,
                serverStartTimestamp: 0,
                maxCombats: 10,
                maxFlightEvents: 40);

            Assert.NotNull(snap.ActiveRun);
            Assert.True(snap.ActiveRun!.AuraState.OutOfCombatAuraSources >= 1);
            Assert.False(snap.ActiveRun.AuraState.HasActiveCyclicAura);
            Assert.Empty(snap.ActiveRun.AuraState.CyclicAuraCardNames);
            Assert.False(snap.ActiveRun.AuraState.AnyRecentCombatAuraNonConvergent);

            string text = IncidentSnapshotBuilder.RenderCompactText(snap);
            Assert.Contains("CyclicAura=False", text);
            Assert.Contains("RecentCombatAuraNonConv=False", text);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void IncidentSnapshot_TwoCardOocCycle_DecouplesHasCyclicAura_FromRecentCombatAuraNonConvergent()
    {
        var fx = SharedGameDataFixture.Shared;
        var (run, _) = CreateStartedRun(EHero.Vanessa);
        var smallItems = fx.Repo.AllItems
            .Where(c => string.Equals(c.Size, "Small", StringComparison.OrdinalIgnoreCase))
            .Take(2)
            .ToList();
        Assert.Equal(2, smallItems.Count);

        var cardA = PlaceOwnedItem(run, smallItems[0].Id, ETier.Silver, EInventorySection.Hand, 0);
        var cardB = PlaceOwnedItem(run, smallItems[1].Id, ETier.Silver, EInventorySection.Hand, 1);

        // 构造真实 2 卡互相指向的跨卡局外光环闭环
        run.LastOutOfCombatAuraTargets[$"{cardA.InstanceId}|aura_a"] =
            new HashSet<string>(StringComparer.Ordinal) { "C:" + cardB.InstanceId };
        run.LastOutOfCombatAuraTargets[$"{cardB.InstanceId}|aura_b"] =
            new HashSet<string>(StringComparer.Ordinal) { "C:" + cardA.InstanceId };

        string tempDir = Path.Combine(Path.GetTempPath(), "bazaar_yeww_cycle_" + Guid.NewGuid().ToString("N"));
        try
        {
            var recorder = new FlightRecorderService(tempDir);
            IncidentSnapshotBuilder.BindRuntimeServices(fx.Repo, null);

            // 1. 近期战斗 AuraNonConvergentCount == 0 时：HasActiveCyclicAura 必须为 true，但 AnyRecentCombatAuraNonConvergent 必须为 false
            recorder.RecordCombatCheckpoint(
                run,
                BuildSyntheticCombatResult(auraNonConvergentCount: 0),
                opponentLabel: "OppZeroNonConv",
                isPvp: false,
                combatSeed: 1001);

            var snapZero = IncidentSnapshotBuilder.BuildSnapshot(
                activeRun: run,
                activeSession: null,
                repo: fx.Repo,
                modHost: null,
                ghostPool: null,
                errorRing: new DiagnosticsRingBuffer(),
                flightRecorder: recorder,
                persistence: null,
                serverStartTimestamp: 0);

            Assert.True(snapZero.ActiveRun!.AuraState.HasActiveCyclicAura);
            Assert.True(snapZero.ActiveRun.AuraState.CyclicAuraCardNames.Count >= 2);
            Assert.False(snapZero.ActiveRun.AuraState.AnyRecentCombatAuraNonConvergent);

            // 2. 近期战斗真实出现 AuraNonConvergentCount > 0 时：AnyRecentCombatAuraNonConvergent 才转为 true
            recorder.RecordCombatCheckpoint(
                run,
                BuildSyntheticCombatResult(auraNonConvergentCount: 2),
                opponentLabel: "OppRealNonConv",
                isPvp: false,
                combatSeed: 1002);

            var snapReal = IncidentSnapshotBuilder.BuildSnapshot(
                activeRun: run,
                activeSession: null,
                repo: fx.Repo,
                modHost: null,
                ghostPool: null,
                errorRing: new DiagnosticsRingBuffer(),
                flightRecorder: recorder,
                persistence: null,
                serverStartTimestamp: 0);

            Assert.True(snapReal.ActiveRun!.AuraState.HasActiveCyclicAura);
            Assert.True(snapReal.ActiveRun.AuraState.AnyRecentCombatAuraNonConvergent);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void RunEngine_NormalMerchantEntry_AndReroll_EmitRerollCostChanged_WithZeroWireW3Anomalies()
    {
        var fx = SharedGameDataFixture.Shared;
        string merchantId = FindActiveRerollMerchantId(fx.Repo);
        var (run, engine) = CreateStartedRun(EHero.Vanessa, gold: 50);

        string encInstId = $"enc_yeww_{run.NextInstanceSeq++}";
        var encEntry = new RunState.CardEntry
        {
            InstanceId = encInstId,
            TemplateId = Guid.Parse(merchantId),
            Type = ECardType.EventEncounter,
            Size = ECardSize.Medium,
            Tier = ETier.Silver,
            Owner = null,
        };
        RunState.PopulateMetaFromTemplate(encEntry, fx.Pool.Get(merchantId), fx.Repo.GetCard(merchantId));
        run.Cards[encInstId] = encEntry;
        run.SelectionSet.Add(encInstId);

        string tempDir = Path.Combine(Path.GetTempPath(), "bazaar_yeww_w3_" + Guid.NewGuid().ToString("N"));
        var prevRecorder = FlightRecorderService.Current;
        try
        {
            var recorder = new FlightRecorderService(tempDir);
            FlightRecorderService.Current = recorder;

            var enterOut = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(encInstId) });
            Assert.Null(enterOut.Error);
            Assert.Equal(ERunState.Encounter, run.State);
            Assert.True(run.HasActiveWireRerollCapability());
            Assert.Contains(
                enterOut.Events.OfType<GameSimEventRunRerollCostChanged>(),
                e => e.NewCost == run.RerollCost);

            var rerollOut = engine.Handle(new RerollCommand());
            Assert.Null(rerollOut.Error);
            Assert.Contains(
                rerollOut.Events.OfType<GameSimEventRunRerollCostChanged>(),
                e => e.NewCost == run.RerollCost);

            var snap = IncidentSnapshotBuilder.BuildSnapshot(
                activeRun: run,
                activeSession: null,
                repo: fx.Repo,
                modHost: null,
                ghostPool: null,
                errorRing: new DiagnosticsRingBuffer(),
                flightRecorder: recorder,
                persistence: null,
                serverStartTimestamp: 0);

            Assert.DoesNotContain(
                snap.FlightEvents,
                e => string.Equals(e.Code, "WIRE_W3_REROLL_EVENT_FILL", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            FlightRecorderService.Current = prevRecorder;
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ShopEngine_PreparePaginatedMonsterLoot_MultiPage_EmitsSingleRerollCostChanged_NoDuplicate()
    {
        var fx = SharedGameDataFixture.Shared;
        var (run, _) = CreateStartedRun(EHero.Vanessa, gold: 30);
        run.Day = 8;
        var shop = new ShopEngine(run, fx.Pool, fx.Repo, run.CustomRules);

        // 挑选包含足够多物品/技能以分成多页（> 10 槽宽）的真实高天野怪
        var multiPageMonster = fx.CreateMonstersCopy()
            .OrderByDescending(m => (m.Items?.Count ?? 0) * 2 + (m.Skills?.Count ?? 0) * 2)
            .First();

        var events = shop.PreparePaginatedMonsterLoot(multiPageMonster);
        Assert.True(shop.MonsterLootPages.Count > 1, "所选测试野怪应具备多页战利品");
        Assert.True(run.HasActiveWireRerollCapability());

        var rerollEvs = events.OfType<GameSimEventRunRerollCostChanged>().ToList();
        Assert.Single(rerollEvs);
        Assert.Equal(run.RerollCost, rerollEvs[0].NewCost);
    }
}
