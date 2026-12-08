using System.Diagnostics;
using System.Text.Json;
using BazaarCore.Combat;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Runtime;
using Xunit;
using Xunit.Abstractions;

namespace BazaarCore.Tests;

/// <summary>
/// Wave 1：BazaarCore 零分配指标埋点、CombatAnalyticsEngine（木桩/野怪/预览/竞技场）与随机英雄排除名单单元测试与性能基准。
/// </summary>
public sealed class CombatAnalyticsEngineTests
{
    private static readonly Lazy<GameDataRepository> Repo = new(() => TestInfrastructure.SharedGameDataFixture.Shared.Repo);
    private readonly ITestOutputHelper _output;

    public CombatAnalyticsEngineTests(ITestOutputHelper output)
    {
        _output = output;
    }

    // =========================================================================
    // 1. 零分配复用与空 Sink 100% 向后兼容性
    // =========================================================================

    [Fact]
    public void NullSinkAndActiveSinkShouldProduceIdenticalCombatResults()
    {
        var repo = Repo.Value;
        var p1 = CreatePlayer("p1", HeroNames.Vanessa, 600);
        var p2 = CreatePlayer("p2", HeroNames.Dooley, 600);

        p1.Hand.TryAddAuto(CreateSimpleActiveItem("p1_sword", 1500, DamageAction(45), extraAttrs: new() { ["CritChance"] = 25 }));
        p1.Hand.TryAddAuto(CreateSimpleActiveItem("p1_burn", 2000, BurnAction(12)));
        p2.Hand.TryAddAuto(CreateSimpleActiveItem("p2_shield", 1500, ShieldAction(40)));
        p2.Hand.TryAddAuto(CreateSimpleActiveItem("p2_poison", 2000, PoisonAction(8)));

        // 原始 8 参向后兼容签名（默认无 sink）
        var legacyRes = CombatSimulator.Simulate(repo, p1, p2, seed: 2026);
        // 扩展签名显式传 null sink
        var nullSinkRes = CombatSimulator.Simulate(repo, p1, p2, seed: 2026, combatType: "PVP", recordTimeline: true, recordEvents: true, syncPermanentChanges: false, modifiers: null, metricsSink: null);
        // 挂载 CombatMetricsSink
        var sink = new CombatMetricsSink();
        var withSinkRes = CombatSimulator.Simulate(repo, p1, p2, seed: 2026, combatType: "PVP", recordTimeline: true, recordEvents: true, syncPermanentChanges: false, modifiers: null, metricsSink: sink);

        Assert.Equal(legacyRes.WinnerPlayerId, nullSinkRes.WinnerPlayerId);
        Assert.Equal(legacyRes.WinnerPlayerId, withSinkRes.WinnerPlayerId);
        Assert.Equal(legacyRes.DurationMs, withSinkRes.DurationMs);
        Assert.Equal(legacyRes.Player1RemainingHp, withSinkRes.Player1RemainingHp);
        Assert.Equal(legacyRes.Player2RemainingHp, withSinkRes.Player2RemainingHp);
        Assert.Equal(legacyRes.Player1TotalDamageDealt, withSinkRes.Player1TotalDamageDealt);
        Assert.Equal(legacyRes.Player2TotalDamageDealt, withSinkRes.Player2TotalDamageDealt);
        Assert.Equal(legacyRes.Player1TotalShieldGained, withSinkRes.Player1TotalShieldGained);
        Assert.Equal(legacyRes.Player2TotalShieldGained, withSinkRes.Player2TotalShieldGained);
        Assert.Equal(legacyRes.Events.Count, withSinkRes.Events.Count);
        Assert.Equal(legacyRes.Timeline.Count, withSinkRes.Timeline.Count);

        var summary = sink.BuildSummary(p1, p2);
        Assert.Equal(legacyRes.Player1TotalDamageDealt, summary.Player1.TotalDamage, precision: 2);
        Assert.Equal(legacyRes.Player2TotalDamageDealt, summary.Player2.TotalDamage, precision: 2);
        Assert.Equal(legacyRes.Player1TotalShieldGained, summary.Player1.TotalShield, precision: 2);
        Assert.Equal(legacyRes.Player2TotalShieldGained, summary.Player2.TotalShield, precision: 2);
    }

    [Fact]
    public void MetricsSinkResetAndReuseShouldAllocateZeroBytes()
    {
        var sink = new CombatMetricsSink(trackCardAndEdgeDetails: true, initialCardCapacity: 16, initialEdgeCapacity: 32);

        void RunSyntheticPass()
        {
            sink.Reset();
            sink.OnFightStart("p1", "p2", HeroNames.Vanessa, HeroNames.Mak, 500, 500);
            for (int t = 500; t <= 15_000; t += 1000)
            {
                sink.OnCardCast(t, 0, "c1", "tpl_c1", false, 1, null);
                sink.OnDamage(t, 0, 1, CombatDamageKind.Direct, 50, 20, 30, false, "c1", "c1");
                sink.OnDefense(t, 0, CombatDefenseKind.Shield, 30, 30, false, "c2", "c1");
                sink.OnDefense(t, 0, CombatDefenseKind.EffectiveHeal, 40, 15, false, "c2", null);
                sink.OnStatusStacksApplied(t, 0, 1, CombatCausalEffectType.Burn, 10, false, "c1", "c1");
                sink.OnDamage(t, 0, 1, CombatDamageKind.Burn, 10, 5, 5, false, null, null);
                sink.OnControl(t, 0, 1, CombatControlKind.Slow, 1000, "c1", "e1", "c1");
                sink.OnControl(t, 0, 0, CombatControlKind.Charge, 500, "c2", "c1", "c2");
            }
            sink.OnFightEnd(15_000, 0, false, false, false, 400, 0);
        }

        // 预热一次以填充内部字典容量与槽位数组
        RunSyntheticPass();

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int iter = 0; iter < 50; iter++)
            RunSyntheticPass();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        _output.WriteLine($"CombatMetricsSink 50 次 Reset + 完整流式写入堆分配：{allocated} bytes");
        Assert.Equal(0L, allocated);
    }

    // =========================================================================
    // 2. 全维度埋点精准校验 + ExtractSummaryFromCombatResult 零二次模拟一致性
    // =========================================================================

    [Fact]
    public void LiveSinkAndExtractSummaryFromCombatResultShouldMatchAcrossAllMetricsAndCausalEdges()
    {
        var repo = Repo.Value;
        var p1 = CreatePlayer("p1", HeroNames.Stelle, 400);
        var p2 = CreatePlayer("p2", HeroNames.Mak, 600);

        // P1-1: 1.0s 武器造成直伤 60 + 吸血（Lifesteal=1），且附加 10 灼烧 + 5 剧毒
        var weapon = CreateSimpleActiveItem(
            "p1_weapon",
            cooldownMs: 1000,
            action: And(DamageAction(60), BurnAction(10), PoisonAction(5)),
            extraAttrs: new() { ["Lifesteal"] = 1 });
        // P1-2: 1.5s 辅助卡提供护盾 30、最大生命 +50、治疗 80（会触发过量治疗钳位）、充能己方武器 500ms、加速己方武器 1000ms
        var support = CreateSimpleActiveItem(
            "p1_support",
            cooldownMs: 1500,
            action: And(
                ShieldAction(30),
                HealthMaxAddAction(50),
                HealAction(80),
                RegenAction(15),
                ChargeOwnCardAction(500),
                HasteOwnCardAction(1000)));
        // P1-3: 2.0s 控制卡减速敌方 1000ms、冰冻敌方 500ms、切换己方飞行、并在第 1 次开火时摧毁敌方一张卡
        var controller = CreateSimpleActiveItem(
            "p1_ctrl",
            cooldownMs: 2000,
            action: And(
                SlowOpponentAction(1000),
                FreezeOpponentAction(500),
                StartFlyingOwnAction(),
                DestroyOpponentCardAction()));
        // P1 技能：当己方物品使用时，被动再补 20 点直伤（测试 TriggerSourceCardInstanceId 因果链！）
        var reactiveSkill = CreateReactiveSkill(
            "p1_passive_skill",
            triggerType: "TTriggerOnItemUsed",
            action: DamageAction(20));

        p1.Hand.TryAddAuto(weapon);
        p1.Hand.TryAddAuto(support);
        p1.Hand.TryAddAuto(controller);
        p1.Skills.Add(reactiveSkill);

        // P2: 护盾 + 直伤（让 P1 真实掉血从而产生非零且受 HealthMax 钳位的 EffectiveHeal / EffectiveRegen / EffectiveLifesteal）
        var enemySword = CreateSimpleActiveItem("p2_sword", 1000, DamageAction(55));
        var enemyShield = CreateSimpleActiveItem("p2_shield", 1200, ShieldAction(40));
        var enemyFodder = CreateSimpleActiveItem("p2_fodder", 3000, ShieldAction(10));
        p2.Hand.TryAddAuto(enemySword);
        p2.Hand.TryAddAuto(enemyShield);
        p2.Hand.TryAddAuto(enemyFodder);

        var liveSink = new CombatMetricsSink(trackCardAndEdgeDetails: true);
        var result = CombatSimulator.Simulate(
            repo, p1, p2,
            seed: 77,
            combatType: "PVP",
            recordTimeline: false,
            recordEvents: true,
            syncPermanentChanges: false,
            modifiers: null,
            sandstormEnabled: true,
            metricsSink: liveSink);

        var liveSummary = liveSink.BuildSummary(p1, p2);
        var extractedSummary = CombatMetricsSink.ExtractSummaryFromCombatResult(result);

        // 1) 伤害三构成与护盾吸收/HP伤害拆账完整对齐
        Assert.True(liveSummary.Player1.TotalDirectDamage > 0);
        Assert.True(liveSummary.Player1.TotalBurnDamage > 0);
        Assert.True(liveSummary.Player1.TotalPoisonDamage > 0);
        Assert.True(liveSummary.Player1.TotalShieldAbsorbedDamage > 0);
        Assert.True(liveSummary.Player1.TotalHpDamage > 0);
        Assert.Equal(liveSummary.Player1.TotalDamage, liveSummary.Player1.TotalShieldAbsorbedDamage + liveSummary.Player1.TotalHpDamage, precision: 2);

        // 2) 防御五构成全部生效，且有效治疗严格 <= 原始治疗（受最大生命钳位）
        Assert.True(liveSummary.Player1.TotalShield > 0);
        Assert.True(liveSummary.Player1.TotalHealthMaxGain > 0);
        Assert.True(liveSummary.Player1.TotalEffectiveHeal > 0);
        Assert.True(liveSummary.Player1.TotalEffectiveHeal <= liveSummary.Player1.TotalRawHeal);
        Assert.True(liveSummary.Player1.TotalEffectiveRegen >= 0);
        Assert.True(liveSummary.Player1.TotalEffectiveRegen <= liveSummary.Player1.TotalRawRegen);
        Assert.True(liveSummary.Player1.TotalEffectiveLifesteal > 0);
        Assert.True(liveSummary.Player1.TotalEffectiveLifesteal <= liveSummary.Player1.TotalRawLifesteal);

        // 3) 控制统计（减速/冰冻/飞行/摧毁/加速/充能）全部准确捕获
        Assert.True(liveSummary.Player1.Control.SlowCount > 0 && liveSummary.Player1.Control.SlowMs > 0);
        Assert.True(liveSummary.Player1.Control.FreezeCount > 0 && liveSummary.Player1.Control.FreezeMs > 0);
        Assert.True(liveSummary.Player1.Control.FlyingChangeCount > 0);
        Assert.True(liveSummary.Player1.Control.DestroyCount > 0);
        Assert.True(liveSummary.Player1.Control.HasteCount > 0 && liveSummary.Player1.Control.HasteMs > 0);
        Assert.True(liveSummary.Player1.Control.ChargeCount > 0 && liveSummary.Player1.Control.ChargeMs > 0);

        // 4) 因果触发边校验：包含武器触发被动技能造成伤害、辅助卡充能/加速、控制卡减速/冰冻/摧毁
        Assert.Contains(liveSummary.CausalEdges, e => e.SourceCardId == weapon.InstanceId && e.TargetCardId == reactiveSkill.InstanceId && e.EffectType == CombatCausalEffectType.Damage && e.Count > 0 && e.TotalValue > 0);
        Assert.Contains(liveSummary.CausalEdges, e => e.SourceCardId == support.InstanceId && e.EffectType == CombatCausalEffectType.Charge && e.TotalDurationMs > 0);
        Assert.Contains(liveSummary.CausalEdges, e => e.SourceCardId == support.InstanceId && e.EffectType == CombatCausalEffectType.Haste && e.TotalDurationMs > 0);
        Assert.Contains(liveSummary.CausalEdges, e => e.SourceCardId == controller.InstanceId && e.EffectType == CombatCausalEffectType.Slow && e.TotalDurationMs > 0);
        Assert.Contains(liveSummary.CausalEdges, e => e.SourceCardId == controller.InstanceId && e.EffectType == CombatCausalEffectType.Freeze && e.TotalDurationMs > 0);
        Assert.Contains(liveSummary.CausalEdges, e => e.SourceCardId == controller.InstanceId && e.EffectType == CombatCausalEffectType.Destroy && e.Count > 0);

        // 5) ExtractSummaryFromCombatResult 零二次模拟与实时 Sink 完全同构对齐
        Assert.Equal(liveSummary.WinnerPlayerId, extractedSummary.WinnerPlayerId);
        Assert.Equal(liveSummary.DurationMs, extractedSummary.DurationMs);
        Assert.Equal(liveSummary.Player1.TotalDirectDamage, extractedSummary.Player1.TotalDirectDamage, precision: 2);
        Assert.Equal(liveSummary.Player1.TotalBurnDamage, extractedSummary.Player1.TotalBurnDamage, precision: 2);
        Assert.Equal(liveSummary.Player1.TotalPoisonDamage, extractedSummary.Player1.TotalPoisonDamage, precision: 2);
        Assert.Equal(liveSummary.Player1.TotalShield, extractedSummary.Player1.TotalShield, precision: 2);
        Assert.Equal(liveSummary.Player1.TotalHealthMaxGain, extractedSummary.Player1.TotalHealthMaxGain, precision: 2);
        Assert.Equal(liveSummary.Player1.TotalEffectiveHeal, extractedSummary.Player1.TotalEffectiveHeal, precision: 2);
        Assert.Equal(liveSummary.Player1.TotalEffectiveRegen, extractedSummary.Player1.TotalEffectiveRegen, precision: 2);
        Assert.Equal(liveSummary.Player1.TotalEffectiveLifesteal, extractedSummary.Player1.TotalEffectiveLifesteal, precision: 2);
        Assert.Equal(liveSummary.Player1.Control.SlowMs, extractedSummary.Player1.Control.SlowMs);
        Assert.Equal(liveSummary.Player1.Control.FreezeMs, extractedSummary.Player1.Control.FreezeMs);
        Assert.Equal(liveSummary.Player1.Control.FlyingChangeCount, extractedSummary.Player1.Control.FlyingChangeCount);
        Assert.Equal(liveSummary.Player1.Control.DestroyCount, extractedSummary.Player1.Control.DestroyCount);
        Assert.Equal(liveSummary.Player1.TotalDamageCurve, extractedSummary.Player1.TotalDamageCurve);
        Assert.Equal(liveSummary.Player1.TotalDefenseCurve, extractedSummary.Player1.TotalDefenseCurve);

        var liveWeapon = liveSummary.Cards.Single(c => c.InstanceId == weapon.InstanceId);
        var extWeapon = extractedSummary.Cards.Single(c => c.InstanceId == weapon.InstanceId);
        Assert.Equal(liveWeapon.FirstCastMs, extWeapon.FirstCastMs);
        Assert.Equal(liveWeapon.CastCount, extWeapon.CastCount);
        Assert.Equal(liveWeapon.GetCastsUpToMs(3000), extWeapon.GetCastsUpToMs(3000));
        Assert.Equal(liveSummary.CausalEdges.Count, extractedSummary.CausalEdges.Count);
    }

    // =========================================================================
    // 3. AnalyzeBoard：木桩曲线、半血被动、斩杀交点与 0–Xs 单卡摘要
    // =========================================================================

    [Fact]
    public void AnalyzeBoardShouldTriggerDummyHalfHpPassiveComputeCurvesAndKillIntersection()
    {
        var repo = Repo.Value;
        var board = CreatePlayer("player", HeroNames.Vanessa, 500);

        // 主输出武器：1.0s 造成 100 伤害（带暴击制造分位带宽）
        var mainWeapon = CreateSimpleActiveItem(
            "board_cannon",
            cooldownMs: 1000,
            action: DamageAction(100),
            extraAttrs: new() { ["CritChance"] = 35 });
        // 充能辅助：1.5s 给我方护盾 40 并充能 500ms
        var charger = CreateSimpleActiveItem(
            "board_charger",
            cooldownMs: 1500,
            action: And(ShieldAction(40), ChargeOwnCardAction(500)));
        // 敌方半血被动技能：当敌方血量跌破一半时立刻额外斩杀 250 伤害（验证木桩正常承伤掉血触发半血被动）
        var halfHpExecuteSkill = CreateHalfHpExecuteSkill("board_half_hp_exec", bonusDamage: 250);

        board.Hand.TryAddAuto(mainWeapon);
        board.Hand.TryAddAuto(charger);
        board.Skills.Add(halfHpExecuteSkill);

        var res = CombatAnalyticsEngine.AnalyzeBoard(
            repo,
            board,
            new BoardAnalysisOptions
            {
                TargetHealth = 800,
                SampleCount = 20,
                BaseSeed = 4242,
                SandstormEnabled = false
            });

        Assert.Equal(20, res.SampleCount);
        Assert.Equal(CombatMetricsSink.BucketCount, res.TotalDamageCurve.Length);
        Assert.Equal(CombatMetricsSink.BucketCount, res.TotalDefenseCurve.Length);
        Assert.Equal(1.0, res.KillRate, precision: 4);
        Assert.NotNull(res.KillTimeMs);
        Assert.True(res.KillTimeMs!.Value > 0 && res.KillTimeMs.Value < 10_000, $"实际斩杀时间异常: {res.KillTimeMs}");

        // 验证半血斩杀技能在木桩跌破 50% 血量时真实触发
        var execCard = res.Cards.FirstOrDefault(c => c.InstanceId == halfHpExecuteSkill.InstanceId);
        Assert.NotNull(execCard);
        Assert.True(execCard!.AvgDirectDamage >= 250, $"半血被动未在木桩掉血时触发：AvgDirectDamage={execCard.AvgDirectDamage}");

        // 曲线单调非减且 P10 <= P50 <= P90
        for (int i = 0; i < CombatMetricsSink.BucketCount; i++)
        {
            if (i > 0)
            {
                Assert.True(res.TotalDamageCurve[i] >= res.TotalDamageCurve[i - 1] - 1e-6);
                Assert.True(res.TotalDefenseCurve[i] >= res.TotalDefenseCurve[i - 1] - 1e-6);
            }
            Assert.True(res.DamageP10Curve[i] <= res.DamageP50Curve[i] + 1e-6);
            Assert.True(res.DamageP50Curve[i] <= res.DamageP90Curve[i] + 1e-6);
        }

        // 任意血量斩杀交点估算单调
        var t400 = res.EstimateKillTimeMsForTargetHp(400);
        var t750 = res.EstimateKillTimeMsForTargetHp(750);
        Assert.NotNull(t400);
        Assert.NotNull(t750);
        Assert.True(t400!.Value < t750!.Value);

        // 单卡 0-Xs 触发次数与 Tooltip 摘要
        var weaponSummary = res.Cards.Single(c => c.InstanceId == mainWeapon.InstanceId);
        Assert.NotNull(weaponSummary.AvgFirstCastMs);
        Assert.True(weaponSummary.AvgCastCount > 0);
        Assert.True(weaponSummary.GetAvgCastsUpToMs(3000) <= weaponSummary.GetAvgCastsUpToMs(10000));
        string tooltip = weaponSummary.FormatTooltipSummary(horizonMs: 10_000);
        Assert.Contains("首动", tooltip);
        Assert.Contains("0-10s", tooltip);

        // 取消令牌立即响应
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() =>
            CombatAnalyticsEngine.AnalyzeBoard(repo, board, new BoardAnalysisOptions { SampleCount = 20 }, cts.Token));
    }

    // =========================================================================
    // 4. AnalyzeMonsterChoices：3 只野怪 × 50 场性能基准 + 追加采样一致性 + 规则修正
    // =========================================================================

    [Fact]
    public void AnalyzeMonsterChoicesShouldMeetPerformanceBudgetSupportModifiersAndMatchAppendedSamplesExactly()
    {
        var repo = Repo.Value;
        var monsters = SelectThreeRealMonsters(repo);
        Assert.Equal(3, monsters.Count);

        var player = BuildRealisticEarlyBoard(repo);

        // 预热 .NET 8 Tier-1 JIT（模拟常驻服务端热态）
        _ = CombatAnalyticsEngine.AnalyzeMonsterChoices(
            repo,
            player,
            monsters,
            new MonsterAnalysisOptions { SampleCount = 20, BaseSeed = 999 });

        // 1) 单只野怪 50 场基准（全核突发对比与默认并发上限）
        var swSingle = Stopwatch.StartNew();
        var single50 = CombatAnalyticsEngine.AnalyzeMonsterChoices(
            repo,
            player,
            [monsters[0]],
            new MonsterAnalysisOptions { SampleCount = 50, BaseSeed = 1337 });
        swSingle.Stop();

        // 2) 3 只野怪各 50 场（共 150 场）并行基准
        var swTriple = Stopwatch.StartNew();
        var triple50 = CombatAnalyticsEngine.AnalyzeMonsterChoices(
            repo,
            player,
            monsters,
            new MonsterAnalysisOptions { SampleCount = 50, BaseSeed = 1337 });
        swTriple.Stop();

        _output.WriteLine($"[基准] CPU={Environment.ProcessorCount}, 默认并发上限={CombatAnalyticsEngine.DefaultMaxDegreeOfParallelism}");
        _output.WriteLine($"[基准] 玩家盘面: {string.Join(", ", player.Hand.Cards.Select(c => $"{c.Template.InternalName}(CD={c.EffectiveCooldownMs}ms,Dmg={c.GetAttribute("DamageAmount")})"))}");
        _output.WriteLine($"[基准] 单只野怪 50 场耗时: {swSingle.Elapsed.TotalMilliseconds:F2} ms (引擎内报 {single50.TotalElapsedMs:F2} ms)");
        _output.WriteLine($"[基准] 三只野怪各 50 场 (150 场) 总耗时: {swTriple.Elapsed.TotalMilliseconds:F2} ms (引擎内报 {triple50.TotalElapsedMs:F2} ms)");
        foreach (var ch in triple50.Choices)
        {
            _output.WriteLine($"  - {ch.MonsterName} (HP={ch.MonsterMaxHp}): 胜率 {ch.WinRate * 100:F1}% ({ch.Wins}:{ch.Losses}), 均时 {ch.AvgDurationMs:F0}ms, 均余血 {ch.AvgPlayerRemainingHp:F1}");
        }

        Assert.Equal(3, triple50.Choices.Count);
        foreach (var ch in triple50.Choices)
        {
            Assert.Equal(50, ch.SampleCount);
            Assert.Equal(50, ch.Wins + ch.Losses + ch.Draws);
            Assert.InRange(ch.WinRate, 0.0, 1.0);
            Assert.True(ch.AvgDurationMs > 0);
        }
        // 在 CI/多核负载下保留合理宽松上界的同时记录真实毫秒数；正常本机应远低于 15ms
        Assert.True(swTriple.Elapsed.TotalMilliseconds < 1500, $"3×50 场野怪模拟耗时异常退化: {swTriple.Elapsed.TotalMilliseconds:F2}ms");

        // 3) 种子偏移追加采样（50 + 50 合并 == 一次 100 场精确一致）
        var targetMonster = monsters[1];
        var first50 = triple50.Choices[1];
        var second50Res = CombatAnalyticsEngine.AnalyzeMonsterChoices(
            repo,
            player,
            [targetMonster],
            new MonsterAnalysisOptions { SampleCount = 50, SeedOffset = 50, BaseSeed = 1337 });
        var merged100 = CombatAnalyticsEngine.MergeMonsterSamples(first50, second50Res.Choices[0]);

        var direct100 = CombatAnalyticsEngine.AnalyzeMonsterChoices(
            repo,
            player,
            [targetMonster],
            new MonsterAnalysisOptions { SampleCount = 100, SeedOffset = 0, BaseSeed = 1337 }).Choices[0];

        Assert.Equal(100, merged100.SampleCount);
        Assert.Equal(direct100.Wins, merged100.Wins);
        Assert.Equal(direct100.Losses, merged100.Losses);
        Assert.Equal(direct100.Draws, merged100.Draws);
        Assert.Equal(direct100.SimultaneousDeaths, merged100.SimultaneousDeaths);
        Assert.Equal(direct100.Timeouts, merged100.Timeouts);
        Assert.Equal(direct100.WinRate, merged100.WinRate, precision: 4);
        Assert.Equal(direct100.AvgDurationMs, merged100.AvgDurationMs, precision: 2);
        Assert.Equal(direct100.AvgPlayerRemainingHp, merged100.AvgPlayerRemainingHp, precision: 2);
        Assert.Equal(direct100.AvgPlayerDamageDealt, merged100.AvgPlayerDamageDealt, precision: 2);
        Assert.Equal(direct100.AvgMonsterDamageDealt, merged100.AvgMonsterDamageDealt, precision: 2);

        // 4) CombatModifiers（如无尽倍率 / 玻璃大炮 / 敌方数值强化）天然生效
        var buffRules = CustomRunRuleSet.CreatePreset(EGameModePreset.ExtremeRoguelike, ESpecialModeId.EndlessTower);
        var endlessMod = CombatModifiers.FromRulesAndDay(buffRules, day: 15, isBossRush: false, isPve: true);
        var endlessRes = CombatAnalyticsEngine.AnalyzeMonsterChoices(
            repo,
            player,
            [monsters[0]],
            new MonsterAnalysisOptions { SampleCount = 20, BaseSeed = 1337, Modifiers = endlessMod });
        Assert.True(endlessRes.Choices[0].AvgMonsterDamageDealt > single50.Choices[0].AvgMonsterDamageDealt
                    || endlessRes.Choices[0].WinRate <= single50.Choices[0].WinRate);
    }

    // =========================================================================
    // 5. AnalyzeCandidatePreview：紫红预览曲线与带符号差值（伤害/防御/斩杀/联动）
    // =========================================================================

    [Fact]
    public void AnalyzeCandidatePreviewShouldComputeSignedDeltasAndSynergyChanges()
    {
        var repo = Repo.Value;
        var baseBoard = CreatePlayer("p1", HeroNames.Dooley, 500);
        var coreWeapon = CreateSimpleActiveItem("core_laser", cooldownMs: 2000, action: DamageAction(80));
        baseBoard.Hand.TryAddAuto(coreWeapon);

        var opts = new BoardAnalysisOptions
        {
            TargetHealth = 800,
            SampleCount = 16,
            BaseSeed = 5150,
            SandstormEnabled = false
        };

        var baseline = CombatAnalyticsEngine.AnalyzeBoard(repo, baseBoard, opts);

        // 候选操作：购买一张 1.5s 护盾 + 加速己方激光 1000ms 的辅助配件
        var boosterTemplate = CreateSimpleActiveItem(
            "cand_booster",
            cooldownMs: 1500,
            action: And(ShieldAction(50), HasteOwnCardAction(1000)));

        var preview = CombatAnalyticsEngine.AnalyzeCandidatePreview(
            repo,
            baseBoard,
            baseline,
            clone => clone.Hand.TryAddAuto(boosterTemplate),
            opts);

        Assert.True(preview.FinalDefenseDelta > 0, $"加入护盾配件后防御差应为正，实际: {preview.FinalDefenseDelta}");
        Assert.NotNull(preview.Baseline.KillTimeMs);
        Assert.NotNull(preview.Candidate.KillTimeMs);
        Assert.NotNull(preview.KillTimeDeltaMs);
        Assert.True(preview.KillTimeDeltaMs!.Value < 0, $"加入加速配件后斩杀时间应缩短（负差值），实际: {preview.KillTimeDeltaMs}");

        // 检查 10s 时点带符号差值
        var at10s = preview.GetDeltaAtMs(10_000);
        Assert.True(at10s.DefenseDelta > 0);
        Assert.True(at10s.DamageDelta >= 0);

        // 检查增量曲线与 Candidate - Baseline 逐桶一致
        for (int i = 0; i < CombatMetricsSink.BucketCount; i++)
        {
            double expected = Math.Round(preview.Candidate.TotalDefenseCurve[i] - preview.Baseline.TotalDefenseCurve[i], 2);
            Assert.Equal(expected, preview.TotalDefenseDeltaCurve[i], precision: 2);
        }

        // 单卡变化列表应标出新增卡，且因果边变化包含新增的 Haste 联动
        Assert.Contains(preview.CardDeltas, d => d.InstanceId == boosterTemplate.InstanceId && d.ChangeKind == CardPreviewChangeKind.Added);
        Assert.Contains(preview.CausalEdgeDeltas, e => e.SourceCardId == boosterTemplate.InstanceId && e.EffectType == CombatCausalEffectType.Haste && e.AvgCountDelta > 0);
    }

    // =========================================================================
    // 6. SimulateArenaMatchup：100 场胜率分布、双边对比曲线与代表性完整对局因果链
    // =========================================================================

    [Fact]
    public void SimulateArenaMatchupShouldRun100FightsAndReturnRepresentativeCombatWithCausalTopology()
    {
        var repo = Repo.Value;
        var sideA = CreatePlayer("arena_a", HeroNames.Vanessa, 650);
        var sideB = CreatePlayer("arena_b", HeroNames.Pygmalien, 700);

        var aSword = CreateSimpleActiveItem("a_sword", 1500, DamageAction(55), extraAttrs: new() { ["CritChance"] = 30 });
        var aHaste = CreateSimpleActiveItem("a_haste", 2000, And(HasteOwnCardAction(1000), ShieldAction(25)));
        var aSkill = CreateReactiveSkill("a_skill", "TTriggerOnItemUsed", DamageAction(15));
        sideA.Hand.TryAddAuto(aSword);
        sideA.Hand.TryAddAuto(aHaste);
        sideA.Skills.Add(aSkill);

        var bHammer = CreateSimpleActiveItem("b_hammer", 1800, DamageAction(60), extraAttrs: new() { ["CritChance"] = 25 });
        var bShield = CreateSimpleActiveItem("b_shield", 1600, And(ShieldAction(45), SlowOpponentAction(500)));
        sideB.Hand.TryAddAuto(bHammer);
        sideB.Hand.TryAddAuto(bShield);

        var arena = CombatAnalyticsEngine.SimulateArenaMatchup(
            repo,
            sideA,
            sideB,
            new ArenaMatchupOptions
            {
                SampleCount = 100,
                BaseSeed = 8888,
                IncludeRepresentativeCombat = true,
                RepresentativeRecordTimeline = true
            });

        _output.WriteLine($"[竞技场 100 场] SideA 胜率 {arena.SideAWinRate * 100:F1}% ({arena.SideAWins}:{arena.SideBWins}), 均时 {arena.AvgDurationMs:F0}ms, 中位 {arena.MedianDurationMs:F0}ms, 总耗时 {arena.ElapsedMs:F2}ms");

        Assert.Equal(100, arena.SampleCount);
        Assert.Equal(100, arena.SideAWins + arena.SideBWins + arena.Draws);
        Assert.Equal(1.0, arena.SideAWinRate + arena.SideBWinRate, precision: 3);
        Assert.True(arena.MinDurationMs <= arena.P10DurationMs);
        Assert.True(arena.P10DurationMs <= arena.MedianDurationMs);
        Assert.True(arena.MedianDurationMs <= arena.P90DurationMs);
        Assert.True(arena.P90DurationMs <= arena.MaxDurationMs);

        Assert.Equal(CombatMetricsSink.BucketCount, arena.SideA.TotalDamageCurve.Length);
        Assert.Equal(CombatMetricsSink.BucketCount, arena.SideB.TotalDamageCurve.Length);
        Assert.True(arena.SideA.AvgTotalDamage > 0 && arena.SideB.AvgTotalDamage > 0);
        Assert.True(arena.SideA.AvgShield > 0 && arena.SideB.AvgShield > 0);
        Assert.True(arena.SideB.Control.AvgSlowMs > 0);
        Assert.Contains(arena.CausalEdges, e => e.SourceCardId == aSword.InstanceId && e.TargetCardId == aSkill.InstanceId && e.EffectType == CombatCausalEffectType.Damage);
        Assert.Contains(arena.CausalEdges, e => e.SourceCardId == aHaste.InstanceId && e.EffectType == CombatCausalEffectType.Haste);

        // 1 场代表性完整 CombatResult（含 Events、Timeline 与因果拓扑）
        Assert.NotNull(arena.RepresentativeSeed);
        Assert.NotNull(arena.RepresentativeCombat);
        Assert.NotEmpty(arena.RepresentativeCombat!.Events);
        Assert.NotEmpty(arena.RepresentativeCombat.Timeline);
        Assert.NotNull(arena.RepresentativeSummary);
        Assert.NotEmpty(arena.RepresentativeSummary!.CausalEdges);

        // 代表性对局通过 ExtractSummaryFromCombatResult 零二次模拟提取后应与 RepresentativeSummary 完全一致
        var reExtracted = CombatMetricsSink.ExtractSummaryFromCombatResult(arena.RepresentativeCombat);
        Assert.Equal(arena.RepresentativeSummary.DurationMs, reExtracted.DurationMs);
        Assert.Equal(arena.RepresentativeSummary.Player1.TotalDamage, reExtracted.Player1.TotalDamage, precision: 2);
        Assert.Equal(arena.RepresentativeSummary.Player2.TotalDamage, reExtracted.Player2.TotalDamage, precision: 2);
        Assert.Equal(arena.RepresentativeSummary.CausalEdges.Count, reExtracted.CausalEdges.Count);
    }

    // =========================================================================
    // 7. CustomRunRuleSet.ExcludedRandomHeroes：规范化、去重、不破标准池与全排除回退
    // =========================================================================

    [Fact]
    public void ExcludedRandomHeroesShouldNormalizeDeduplicateStayStandardAndFallbackWhenAllExcluded()
    {
        var rules = new CustomRunRuleSet
        {
            ExcludedRandomHeroes =
            [
                "  pyg ",
                "PYGMALIEN",
                "The Dragons",
                "双龙",
                "瓦内莎",
                "vanessa",
                "Common",
                "NotARealHero",
                ""
            ]
        };

        var normalized = rules.CloneNormalized();
        Assert.Equal(new[] { HeroNames.Pygmalien, HeroNames.Hero8, HeroNames.Vanessa }, normalized.ExcludedRandomHeroes);

        // 随机英雄排除属于纯大厅偏好，不得导致脱离标准幽灵池
        Assert.False(normalized.IsCustomPowerModified());
        Assert.Equal("standard", normalized.ResolveGhostPoolPartition());

        // 正常过滤剩余 5 位英雄
        var eligible = normalized.GetEligibleRandomHeroes();
        Assert.Equal(HeroNames.PlayableHeroes.Length - 3, eligible.Count);
        Assert.DoesNotContain(HeroNames.Pygmalien, eligible);
        Assert.DoesNotContain(HeroNames.Hero8, eligible);
        Assert.DoesNotContain(HeroNames.Vanessa, eligible);
        Assert.Contains(HeroNames.Dooley, eligible);
        Assert.Contains(HeroNames.Mak, eligible);

        // 边界保护：全部 8 位英雄被排除（含别名混写）时，自动忽略排除名单回退全部合法英雄
        var allExcluded = new CustomRunRuleSet
        {
            ExcludedRandomHeroes =
            [
                "vanessa", "杜利", "pyg", "mak", "karnok", "朱尔斯", "stelle", "the dragons"
            ]
        }.CloneNormalized();
        Assert.Equal(HeroNames.PlayableHeroes.Length, allExcluded.ExcludedRandomHeroes.Count);

        var fallbackEligible = allExcluded.GetEligibleRandomHeroes();
        Assert.Equal(HeroNames.PlayableHeroes.Length, fallbackEligible.Count);
        foreach (var h in HeroNames.PlayableHeroes)
            Assert.Contains(h, fallbackEligible);

        // JSON 往返兼容（camelCase excludedRandomHeroes + 缺省旧 JSON 兼容）
        string json = JsonSerializer.Serialize(normalized);
        Assert.Contains("\"excludedRandomHeroes\"", json);
        var roundTripped = JsonSerializer.Deserialize<CustomRunRuleSet>(json);
        Assert.NotNull(roundTripped);
        Assert.Equal(normalized.ExcludedRandomHeroes, roundTripped!.ExcludedRandomHeroes);

        var legacyEmpty = JsonSerializer.Deserialize<CustomRunRuleSet>("{}");
        Assert.NotNull(legacyEmpty);
        Assert.Empty(legacyEmpty!.ExcludedRandomHeroes);
        Assert.Equal(HeroNames.PlayableHeroes.Length, legacyEmpty.GetEligibleRandomHeroes().Count);
    }

    // =========================================================================
    // 测试构筑辅助方法
    // =========================================================================

    private static List<MonsterTemplate> SelectThreeRealMonsters(GameDataRepository repo)
    {
        return repo.MonstersById.Values
            .Where(m => m.Player.Hand.Items.Count > 0
                        && m.Player.Attributes.GetValueOrDefault("HealthMax", 0) >= 150)
            .OrderBy(m => m.Player.Attributes.GetValueOrDefault("HealthMax", 99999))
            .ThenBy(m => m.Id, StringComparer.Ordinal)
            .Take(3)
            .ToList();
    }

    private static PlayerState BuildRealisticEarlyBoard(GameDataRepository repo)
    {
        var player = CreatePlayer("bench_player", HeroNames.Vanessa, 350);
        var bronzeCandidates = repo.CardsById.Values
            .Where(c => c.Type == "Item"
                        && c.Size == "Small"
                        && c.Heroes.Contains(HeroNames.Vanessa, StringComparer.OrdinalIgnoreCase))
            .OrderBy(c => c.Id, StringComparer.Ordinal)
            .Select(c => new CardInstance(c, CardTier.Bronze))
            .ToList();

        var weapons = bronzeCandidates
            .Where(c => c.HasActiveCooldown
                        && c.EffectiveCooldownMs is >= 1000 and <= 5000
                        && c.GetAttribute("DamageAmount") >= 10
                        && c.EffectiveAmmoMax == 0)
            .OrderByDescending(c => c.GetAttribute("DamageAmount"))
            .Take(3)
            .ToList();

        foreach (var w in weapons)
            player.Hand.TryAddAuto(w);

        var shieldItem = bronzeCandidates
            .Where(c => c.HasActiveCooldown
                        && c.EffectiveCooldownMs is >= 1000 and <= 5000
                        && c.GetAttribute("ShieldApplyAmount") >= 10
                        && !weapons.Contains(c))
            .OrderByDescending(c => c.GetAttribute("ShieldApplyAmount"))
            .FirstOrDefault();

        if (shieldItem != null)
            player.Hand.TryAddAuto(shieldItem);

        if (player.Hand.Cards.Count == 0)
            player.Hand.TryAddAuto(CreateSimpleActiveItem("fallback_blade", 2000, DamageAction(30)));

        return player;
    }

    private static PlayerState CreatePlayer(string id, string hero, int hp)
        => new(id, id, hero, initialHealthMax: hp, initialPrestige: 20, initialGold: 10, unlockedHandSlots: 10);

    private static RuleNode Fixed(double value)
        => new() { Type = "TFixedValue", RawValueNode = JsonSerializer.SerializeToElement(value) };

    private static RuleNode TargetSelf()
        => new() { Type = "TTargetPlayerRelative", TargetMode = "Self" };

    private static RuleNode TargetOpponent()
        => new() { Type = "TTargetPlayerRelative", TargetMode = "Opponent" };

    private static RuleNode And(params RuleNode[] actions)
        => new() { Type = "TActionAnd", Actions = new List<RuleNode>(actions) };

    private static RuleNode DamageAction(double value)
        => new() { Type = "TActionPlayerDamage", Target = TargetOpponent(), ReferenceValue = Fixed(value) };

    private static RuleNode ShieldAction(double value)
        => new() { Type = "TActionPlayerShieldApply", Target = TargetSelf(), ReferenceValue = Fixed(value) };

    private static RuleNode HealAction(double value)
        => new() { Type = "TActionPlayerHeal", Target = TargetSelf(), ReferenceValue = Fixed(value) };

    private static RuleNode BurnAction(double value)
        => new() { Type = "TActionPlayerBurnApply", Target = TargetOpponent(), ReferenceValue = Fixed(value) };

    private static RuleNode PoisonAction(double value)
        => new() { Type = "TActionPlayerPoisonApply", Target = TargetOpponent(), ReferenceValue = Fixed(value) };

    private static RuleNode RegenAction(double value)
        => new() { Type = "TActionPlayerRegenApply", Target = TargetSelf(), ReferenceValue = Fixed(value) };

    private static RuleNode HealthMaxAddAction(double value)
        => new()
        {
            Type = "TActionPlayerModifyAttribute",
            Target = TargetSelf(),
            AttributeType = "HealthMax",
            Operation = "Add",
            RawValueNode = JsonSerializer.SerializeToElement(Fixed(value)),
            Duration = new RuleNode { Type = "TDeterminantDuration", DurationType = "UntilEndOfCombat" }
        };

    private static RuleNode ChargeOwnCardAction(double ms)
        => new()
        {
            Type = "TActionCardCharge",
            Target = new RuleNode { Type = "TTargetCardSection", TargetSection = "SelfHand", ExcludeSelf = true },
            TargetCount = Fixed(1),
            ReferenceValue = Fixed(ms)
        };

    private static RuleNode HasteOwnCardAction(double ms)
        => new()
        {
            Type = "TActionCardHaste",
            Target = new RuleNode { Type = "TTargetCardSection", TargetSection = "SelfHand", ExcludeSelf = true },
            TargetCount = Fixed(1),
            ReferenceValue = Fixed(ms)
        };

    private static RuleNode SlowOpponentAction(double ms)
        => new()
        {
            Type = "TActionCardSlow",
            Target = new RuleNode { Type = "TTargetCardSection", TargetSection = "OpponentHand" },
            TargetCount = Fixed(1),
            ReferenceValue = Fixed(ms)
        };

    private static RuleNode FreezeOpponentAction(double ms)
        => new()
        {
            Type = "TActionCardFreeze",
            Target = new RuleNode { Type = "TTargetCardSection", TargetSection = "OpponentHand" },
            TargetCount = Fixed(1),
            ReferenceValue = Fixed(ms)
        };

    private static RuleNode StartFlyingOwnAction()
        => new()
        {
            Type = "TActionCardFlyingToggle",
            Target = new RuleNode { Type = "TTargetCardSelf" }
        };

    private static RuleNode DestroyOpponentCardAction()
        => new()
        {
            Type = "TActionCardDestroy",
            Target = new RuleNode { Type = "TTargetCardSection", TargetSection = "OpponentHand" },
            TargetCount = Fixed(1)
        };

    private static CardInstance CreateSimpleActiveItem(
        string id,
        int cooldownMs,
        RuleNode action,
        string? enchantment = null,
        Dictionary<string, double>? extraAttrs = null)
    {
        var attrs = new Dictionary<string, double> { ["CooldownMax"] = cooldownMs };
        if (extraAttrs != null)
        {
            foreach (var (k, v) in extraAttrs) attrs[k] = v;
        }

        var tpl = new CardTemplate
        {
            Id = id,
            InternalName = id,
            Type = "Item",
            Size = "Small",
            StartingTier = "Bronze",
            Attributes = attrs,
            Abilities = new Dictionary<string, AbilityDefinition>
            {
                ["0"] = new()
                {
                    Id = "0",
                    Trigger = new RuleNode { Type = "TTriggerOnCardFired" },
                    Action = action
                }
            }
        };
        return new CardInstance(tpl, CardTier.Bronze, enchantment, instanceId: id);
    }

    private static CardInstance CreateReactiveSkill(string id, string triggerType, RuleNode action)
    {
        var tpl = new CardTemplate
        {
            Id = id,
            InternalName = id,
            Type = "Skill",
            Size = "Small",
            StartingTier = "Bronze",
            Abilities = new Dictionary<string, AbilityDefinition>
            {
                ["0"] = new()
                {
                    Id = "0",
                    Priority = "Immediate",
                    Trigger = new RuleNode
                    {
                        Type = triggerType,
                        Subject = new RuleNode { Type = "TTargetCardSection", TargetSection = "SelfHand" }
                    },
                    Action = action
                }
            }
        };
        return new CardInstance(tpl, CardTier.Bronze, instanceId: id);
    }

    private static CardInstance CreateHalfHpExecuteSkill(string id, double bonusDamage)
    {
        var tpl = new CardTemplate
        {
            Id = id,
            InternalName = id,
            Type = "Skill",
            Size = "Small",
            StartingTier = "Bronze",
            Attributes = new Dictionary<string, double> { ["Custom_0"] = 0 },
            Abilities = new Dictionary<string, AbilityDefinition>
            {
                ["0"] = new()
                {
                    Id = "0",
                    Priority = "Immediate",
                    Trigger = new RuleNode
                    {
                        Type = "TTriggerOnPlayerAttributeChanged",
                        AttributeChanged = "Health",
                        ChangeType = "Loss",
                        Subject = new RuleNode
                        {
                            Type = "TTargetPlayerRelative",
                            TargetMode = "Opponent",
                            RawConditionsElement = JsonSerializer.SerializeToElement(new RuleNode
                            {
                                Type = "TPlayerConditionalAttribute",
                                Attribute = "Health",
                                ComparisonOperator = "LessThanOrEqual",
                                RawComparisonValueElement = JsonSerializer.SerializeToElement(Fixed(400))
                            })
                        }
                    },
                    Prerequisites =
                    [
                        new RuleNode
                        {
                            Type = "TPrerequisiteCardCount",
                            Subject = new RuleNode
                            {
                                Type = "TTargetCardSelf",
                                RawConditionsElement = JsonSerializer.SerializeToElement(new RuleNode
                                {
                                    Type = "TCardConditionalAttribute",
                                    Attribute = "Custom_0",
                                    ComparisonOperator = "Equal",
                                    RawComparisonValueElement = JsonSerializer.SerializeToElement(Fixed(0))
                                })
                            },
                            Amount = 1
                        }
                    ],
                    Action = And(
                        DamageAction(bonusDamage),
                        new RuleNode
                        {
                            Type = "TActionCardModifyAttribute",
                            Target = new RuleNode { Type = "TTargetCardSelf" },
                            AttributeType = "Custom_0",
                            Operation = "Add",
                            RawValueNode = JsonSerializer.SerializeToElement(Fixed(1)),
                            Duration = new RuleNode { Type = "TDeterminantDuration", DurationType = "UntilEndOfCombat" }
                        })
                }
            }
        };
        return new CardInstance(tpl, CardTier.Bronze, instanceId: id);
    }
}
