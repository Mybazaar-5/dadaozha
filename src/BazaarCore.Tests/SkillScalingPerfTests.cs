using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using BazaarCore.Combat;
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
using BazaarServer.Advisor;
using BazaarServer.Data;
using BazaarServer.Game;
using BazaarServer.Protocol;
using Xunit;
using Xunit.Abstractions;

namespace BazaarCore.Tests;

/// <summary>
/// 无尽后期高技能数量（100~150 技能）端到端性能与载荷缩放压力基准测试：
/// 精确测量 Simulate / AuraEngine / CombatSimConverter / MsgPack 序列化 / 军师 AnalyzeBoard / 完整 RunEngine 进战耗时与包体。
/// </summary>
[Collection("GlobalStaticState")]
public sealed class SkillScalingPerfTests
{
    private readonly ITestOutputHelper _output;

    public SkillScalingPerfTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private static (PlayerState P1, PlayerState P2, List<RunState.CardEntry> P1Entries, List<RunState.CardEntry> P2Entries, Dictionary<string, CardInstance> P1Map, Dictionary<string, CardInstance> P2Map)
        BuildHighSkillScenario(
            TestInfrastructure.SharedGameDataFixture.SharedGameDataSnapshot shared,
            int p1SkillCount,
            int p2SkillCount,
            int p1Hp = 30950,
            int p2Hp = 30000,
            int day = 29)
    {
        var repo = shared.Repo;
        var pool = shared.Pool;

        var p1 = new PlayerState("player", "PygmalienPlayer", HeroNames.Pygmalien, p1Hp, 20, 1644, 10)
        {
            Day = day,
            Hour = 6,
            Level = 34,
            Wins = 25,
            Losses = 0,
        };
        p1.Attributes["HealthRegen"] = 60;
        p1.Hand.UnlockedMask = 1023;
        p1.Stash.UnlockedMask = 1023;

        var p2 = new PlayerState("opponent", "MakOpponent", HeroNames.Mak, p2Hp, 20, 100, 10)
        {
            Day = day,
            Hour = 6,
            Level = 34,
            Wins = 25,
            Losses = 0,
        };
        p2.Attributes["HealthRegen"] = 40;
        p2.Hand.UnlockedMask = 1023;
        p2.Stash.UnlockedMask = 1023;

        // 选取有主动冷却、涵盖伤害/护盾/治疗/灼烧/剧毒/加速的真实高阶物品铺满 10 格棋盘
        var activeItems = pool.AllItems
            .Where(t => Guid.TryParse(t.Id, out _) && repo.GetCard(t.Id) is { } ct && ct.Abilities is { Count: > 0 })
            .GroupBy(t => t.Id, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .Where(t =>
            {
                var ct = repo.GetCard(t.Id)!;
                var probe = new CardInstance(ct, CardTier.Diamond);
                return probe.HasActiveCooldown && probe.EffectiveCooldownMs is >= 2000 and <= 7000;
            })
            .ToList();

        // 优先挑选涵盖 Shield / Heal / Damage / Burn / Poison / Haste 的多机制活跃物品（贴近 Pygmalien vs Mak Day 29 爽局）
        var p1Items = activeItems
            .Where(t => (t.Size == "Small" || t.Size == "Medium") && (t.Heroes?.Contains("Pygmalien") == true || t.Tags?.Contains("Shield") == true || t.Tags?.Contains("Heal") == true || t.Tags?.Contains("Weapon") == true))
            .Take(8)
            .ToList();
        var p2Items = activeItems
            .Where(t => (t.Size == "Small" || t.Size == "Medium") && (t.Heroes?.Contains("Mak") == true || t.Tags?.Contains("Poison") == true || t.Tags?.Contains("Burn") == true || t.Tags?.Contains("Weapon") == true))
            .Skip(8)
            .Take(8)
            .ToList();

        var p1Entries = new List<RunState.CardEntry>();
        var p2Entries = new List<RunState.CardEntry>();
        var p1Map = new Dictionary<string, CardInstance>(StringComparer.Ordinal);
        var p2Map = new Dictionary<string, CardInstance>(StringComparer.Ordinal);

        void PlaceItems(PlayerState side, ECombatantId owner, List<CardPool.CardTemplate> items, List<RunState.CardEntry> entries, Dictionary<string, CardInstance> map, string prefix)
        {
            int seq = 0;
            foreach (var meta in items)
            {
                var tpl = repo.GetCard(meta.Id);
                if (tpl == null) continue;
                var ci = new CardInstance(tpl, CardTier.Diamond, null, $"{prefix}_itm_{++seq:D2}");
                if (!side.Hand.TryAddAuto(ci)) break;
                var entry = new RunState.CardEntry
                {
                    InstanceId = ci.InstanceId,
                    TemplateId = Guid.Parse(meta.Id),
                    Type = ECardType.Item,
                    Size = ci.SlotWidth == 1 ? ECardSize.Small : (ci.SlotWidth == 2 ? ECardSize.Medium : ECardSize.Large),
                    Tier = ETier.Diamond,
                    Owner = owner,
                    Section = EInventorySection.Hand,
                    Socket = (EContainerSocketId)ci.StartSlot,
                };
                entry.BindAlignedCoreCard(ci);
                RunState.PopulateMetaFromTemplate(entry, meta, tpl);
                entries.Add(entry);
                map[ci.InstanceId] = ci;
            }
        }

        PlaceItems(p1, ECombatantId.Player, p1Items, p1Entries, p1Map, "p1");
        PlaceItems(p2, ECombatantId.Opponent, p2Items, p2Entries, p2Map, "p2");

        // 选取真实 GameData.db 中的技能：优先包含战斗触发器与光环的真实技能，逼近无尽 Day 29 120~150 技能密度
        var distinctSkills = pool.AllSkills
            .Where(s => Guid.TryParse(s.Id, out _)
                     && repo.GetCard(s.Id) is { } ct
                     && !string.Equals(ct.SpawningEligibility, "Never", StringComparison.OrdinalIgnoreCase)
                     && !MonsterPool.IsBlockedDebugOrBlankArtSkill(ct))
            .GroupBy(s => s.Id, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderByDescending(s =>
            {
                var ct = repo.GetCard(s.Id)!;
                int auras = ct.Auras?.Count ?? 0;
                int abs = ct.Abilities?.Count ?? 0;
                return auras * 2 + abs;
            })
            .ToList();

        void AddSkills(PlayerState side, ECombatantId owner, int count, int offset, List<RunState.CardEntry> entries, Dictionary<string, CardInstance> map, string prefix)
        {
            for (int i = 0; i < count && i < distinctSkills.Count; i++)
            {
                var meta = distinctSkills[(i + offset) % distinctSkills.Count];
                var tpl = repo.GetCard(meta.Id)!;
                var ci = new CardInstance(tpl, CardTier.Diamond, null, $"{prefix}_skl_{i + 1:D3}");
                side.Skills.Add(ci);
                var entry = new RunState.CardEntry
                {
                    InstanceId = ci.InstanceId,
                    TemplateId = Guid.Parse(meta.Id),
                    Type = ECardType.Skill,
                    Size = ECardSize.Small,
                    Tier = ETier.Diamond,
                    Owner = owner,
                };
                entry.BindAlignedCoreCard(ci);
                RunState.PopulateMetaFromTemplate(entry, meta, tpl);
                entries.Add(entry);
                map[ci.InstanceId] = ci;
            }
        }

        AddSkills(p1, ECombatantId.Player, p1SkillCount, 0, p1Entries, p1Map, "p1");
        AddSkills(p2, ECombatantId.Opponent, p2SkillCount, 20, p2Entries, p2Map, "p2");

        p1.PrepareForCombat();
        p2.PrepareForCombat();
        return (p1, p2, p1Entries, p2Entries, p1Map, p2Map);
    }

    [Fact]
    public void Profile_SkillScaling_Baseline_6_vs_120_vs_150_Skills()
    {
        var shared = TestInfrastructure.SharedGameDataFixture.Shared;
        var repo = shared.Repo;

        // Warmup JIT
        {
            var warm = BuildHighSkillScenario(shared, 4, 4, p1Hp: 5000, p2Hp: 5000);
            CombatSimulator.Simulate(repo, warm.P1, warm.P2, seed: 1, combatType: "PVP", recordTimeline: true, recordEvents: true);
        }

        foreach (var (p1Skills, p2Skills, label) in new[]
        {
            (6, 6, "Normal_6v6"),
            (60, 20, "MidEndless_60v20"),
            (120, 30, "Screenshot_120v30"),
            (150, 50, "Extreme_150v50"),
        })
        {
            var sc = BuildHighSkillScenario(shared, p1Skills, p2Skills);

            int p1AuraCards = sc.P1.Skills.Count(s => s.ActiveAuras.Count > 0) + sc.P1.Hand.Cards.Count(c => c.ActiveAuras.Count > 0);
            int p1AuraCount = sc.P1.Skills.Sum(s => s.ActiveAuras.Count) + sc.P1.Hand.Cards.Sum(c => c.ActiveAuras.Count);
            int p1AbilityCount = sc.P1.Skills.Sum(s => s.ActiveAbilities.Count) + sc.P1.Hand.Cards.Sum(c => c.ActiveAbilities.Count);

            // 1. OutOfCombat Aura recalculation (10 iterations)
            var swOoc = Stopwatch.StartNew();
            for (int i = 0; i < 10; i++)
                AuraEngine.RecalculateAuras(sc.P1, null, RuleScope.OutOfCombat, 29, 6, repo);
            swOoc.Stop();

            // 2. Headless Simulate (no timeline/events, like Advisor)
            var swHeadless = Stopwatch.StartNew();
            var headlessRes = CombatSimulator.Simulate(repo, sc.P1, sc.P2, seed: 2906, combatType: "PVP", recordTimeline: false, recordEvents: false);
            swHeadless.Stop();

            // 3. Full Simulate (timeline + events, like actual combat entry)
            var auraCounter = new AuraEngine.AuraPerfCounter();
            AuraEngine.ActivePerfCounter = auraCounter;
            var swFull = Stopwatch.StartNew();
            CombatResult fullRes;
            try
            {
                fullRes = CombatSimulator.Simulate(repo, sc.P1, sc.P2, seed: 2906, combatType: "PVP", recordTimeline: true, recordEvents: true);
            }
            finally
            {
                swFull.Stop();
                AuraEngine.ActivePerfCounter = null;
            }
            double auraMs = auraCounter.ElapsedStopwatchTicks * 1000.0 / Stopwatch.Frequency;
            double avgPasses = auraCounter.NonEmptyRecalcCalls > 0 ? (double)auraCounter.TotalPasses / auraCounter.NonEmptyRecalcCalls : 0;

            // 4. CombatSimConverter.ToCombatSim
            var swConv = Stopwatch.StartNew();
            var combatSim = CombatSimConverter.ToCombatSim(fullRes, repo, sc.P1Map, sc.P2Map, sc.P1Entries, sc.P2Entries);
            swConv.Stop();

            // 5. MsgPack serialize (wire payload)
            var swWire = Stopwatch.StartNew();
            byte[] wireBytes = Codec.WriteMessage(new NetMessageCombatSim(combatSim));
            swWire.Stop();

            // 6. Breakdown stats
            var evBreakdown = fullRes.Events
                .GroupBy(e => e.Type)
                .OrderByDescending(g => g.Count())
                .Take(8)
                .Select(g => $"{g.Key}={g.Count()}")
                .ToList();

            int totalSimEvents = combatSim.Frames.Sum(f => f.Events?.Count ?? 0);
            int totalCardUpdates = combatSim.Frames.Sum(f => f.CardUpdates?.Count ?? 0);
            int totalCardAttrUpdates = combatSim.Frames.Sum(f => f.CardUpdates?.Values.Sum(cu => cu.Attributes?.Count ?? 0) ?? 0);
            int totalTimelineCardFrames = fullRes.Timeline.Sum(t => t.Cards.Count);
            var simEvBreakdown = combatSim.Frames
                .SelectMany(f => f.Events ?? Enumerable.Empty<ICombatSimEvent>())
                .GroupBy(e => e.GetType().Name)
                .OrderByDescending(g => g.Count())
                .Take(6)
                .Select(g => $"{g.Key}={g.Count()}")
                .ToList();

            _output.WriteLine($"=== [{label}] P1Items={sc.P1.Hand.Cards.Count} P2Items={sc.P2.Hand.Cards.Count} | P1Skills={p1Skills}(Auras={p1AuraCount}/CardsWithAura={p1AuraCards}, Abilities={p1AbilityCount}) P2Skills={p2Skills} ===");
            Assert.True(sc.P1.Hand.Cards.Count >= 5, "P1 应铺满主动物品");
            Assert.True(sc.P2.Hand.Cards.Count >= 5, "P2 应铺满主动物品");
            _output.WriteLine($"  FightDuration={fullRes.DurationMs}ms | Winner={fullRes.WinnerPlayerId} | P1Hp={fullRes.Player1RemainingHp} | P2Hp={fullRes.Player2RemainingHp}");
            _output.WriteLine($"  OOC Aura x10: {swOoc.Elapsed.TotalMilliseconds:F1}ms ({swOoc.Elapsed.TotalMilliseconds / 10:F2}ms/call)");
            _output.WriteLine($"  Simulate(Headless): {swHeadless.Elapsed.TotalMilliseconds:F1}ms | Simulate(Full): {swFull.Elapsed.TotalMilliseconds:F1}ms | AuraRecalcs={auraCounter.RecalcCalls} (Passes={auraCounter.TotalPasses}, AvgPass={avgPasses:F2}, AuraTime={auraMs:F1}ms = {(swFull.Elapsed.TotalMilliseconds > 0 ? auraMs * 100.0 / swFull.Elapsed.TotalMilliseconds : 0):F1}%)");
            _output.WriteLine($"  ToCombatSim: {swConv.Elapsed.TotalMilliseconds:F1}ms | MsgPack: {swWire.Elapsed.TotalMilliseconds:F1}ms | WireSize: {wireBytes.Length / 1024.0:F1} KB ({wireBytes.Length:N0} B)");
            _output.WriteLine($"  CoreEvents={fullRes.Events.Count:N0} ({string.Join(", ", evBreakdown)})");
            _output.WriteLine($"  TimelineFrames={fullRes.Timeline.Count} (CardFrames={totalTimelineCardFrames:N0}) | SimFrames={combatSim.Frames.Count} | SimCardUpdates={totalCardUpdates:N0} (AttrUpdates={totalCardAttrUpdates:N0})");
            _output.WriteLine($"  SimEvents={totalSimEvents:N0} ({string.Join(", ", simEvBreakdown)}) | VfxKeys={combatSim.VfxKeys?.Count ?? 0}");

            Assert.Equal(headlessRes.WinnerPlayerId, fullRes.WinnerPlayerId);
            Assert.Equal(headlessRes.Player1RemainingHp, fullRes.Player1RemainingHp);
            Assert.Equal(headlessRes.Player2RemainingHp, fullRes.Player2RemainingHp);
            Assert.Equal(headlessRes.DurationMs, fullRes.DurationMs);

            // 回归护栏：确保精准依赖追踪彻底杜绝 100~150 技能下的 1000+ 次无效全量光环重算退化（S21 剔除 Never 技能后 60v20 组合为 ~470 次）
            Assert.True(auraCounter.RecalcCalls <= 550, $"[{label}] AuraRecalcs={auraCounter.RecalcCalls} 超出回归上限 (<=550)，疑似依赖追踪退化");
            Assert.True(swFull.Elapsed.TotalMilliseconds < 5000, $"[{label}] Simulate(Full)={swFull.Elapsed.TotalMilliseconds:F1}ms 超出回归上限 (<5000ms)");
            Assert.True(swConv.Elapsed.TotalMilliseconds < 1500, $"[{label}] ToCombatSim={swConv.Elapsed.TotalMilliseconds:F1}ms 超出回归上限 (<1500ms)");

            // 校验 MsgPack 往返反序列化通过（含 16MB 载荷上限）
            var decoded = Codec.ReadMessage(wireBytes);
            Assert.IsType<NetMessageCombatSim>(decoded);
        }
    }

    [Fact]
    public void Profile_LongTankFight_120v30_WireSizeAndConverter()
    {
        var shared = TestInfrastructure.SharedGameDataFixture.Shared;
        var repo = shared.Repo;
        // 高血量长肉搏：逼近 Day 29 Pygmalien 坦克 vs 高血量无尽对手
        var sc = BuildHighSkillScenario(shared, 120, 30, p1Hp: 350_000, p2Hp: 350_000, day: 29);

        var auraCounter = new AuraEngine.AuraPerfCounter();
        AuraEngine.ActivePerfCounter = auraCounter;
        var swSim = Stopwatch.StartNew();
        CombatResult res;
        try
        {
            res = CombatSimulator.Simulate(repo, sc.P1, sc.P2, seed: 2906, combatType: "PVP", recordTimeline: true, recordEvents: true);
        }
        finally
        {
            swSim.Stop();
            AuraEngine.ActivePerfCounter = null;
        }
        var swConv = Stopwatch.StartNew();
        var sim = CombatSimConverter.ToCombatSim(res, repo, sc.P1Map, sc.P2Map, sc.P1Entries, sc.P2Entries);
        swConv.Stop();
        var swWire = Stopwatch.StartNew();
        byte[] wire = Codec.WriteMessage(new NetMessageCombatSim(sim));
        swWire.Stop();

        double auraMs = auraCounter.ElapsedStopwatchTicks * 1000.0 / Stopwatch.Frequency;
        int simEvents = sim.Frames.Sum(f => f.Events?.Count ?? 0);
        int simCardUpdates = sim.Frames.Sum(f => f.CardUpdates?.Count ?? 0);
        var evTop = res.Events.GroupBy(e => e.Type).OrderByDescending(g => g.Count()).Take(8).Select(g => $"{g.Key}={g.Count()}");
        var simEvTop = sim.Frames.SelectMany(f => f.Events ?? Enumerable.Empty<ICombatSimEvent>()).GroupBy(e => e.GetType().Name).OrderByDescending(g => g.Count()).Take(6).Select(g => $"{g.Key}={g.Count()}");

        _output.WriteLine($"[LongTank 120v30 350k HP] Duration={res.DurationMs}ms Winner={res.WinnerPlayerId} P1Hp={res.Player1RemainingHp} P2Hp={res.Player2RemainingHp}");
        _output.WriteLine($"  Sim={swSim.Elapsed.TotalMilliseconds:F1}ms | AuraRecalcs={auraCounter.RecalcCalls} Passes={auraCounter.TotalPasses} AuraMs={auraMs:F1}ms ({(swSim.Elapsed.TotalMilliseconds > 0 ? auraMs * 100 / swSim.Elapsed.TotalMilliseconds : 0):F1}%)");
        _output.WriteLine($"  ToCombatSim={swConv.Elapsed.TotalMilliseconds:F1}ms | MsgPack={swWire.Elapsed.TotalMilliseconds:F1}ms | WireSize={wire.Length / 1024.0:F1} KB ({wire.Length:N0} B)");
        _output.WriteLine($"  CoreEvents={res.Events.Count:N0} ({string.Join(", ", evTop)})");
        _output.WriteLine($"  SimFrames={sim.Frames.Count} SimCardUpdates={simCardUpdates:N0} SimEvents={simEvents:N0} ({string.Join(", ", simEvTop)})");

        Assert.True(auraCounter.RecalcCalls <= 200, $"LongTank AuraRecalcs={auraCounter.RecalcCalls} 超出上限");
        Assert.True(swSim.Elapsed.TotalMilliseconds < 3000, $"LongTank Sim={swSim.Elapsed.TotalMilliseconds:F1}ms 超出上限");
        Assert.True(swConv.Elapsed.TotalMilliseconds < 1000, $"LongTank ToCombatSim={swConv.Elapsed.TotalMilliseconds:F1}ms 超出上限");
        Assert.IsType<NetMessageCombatSim>(Codec.ReadMessage(wire));
    }

    [Fact]
    public void Profile_AdvisorBoardAnalysis_With120Skills_AndAdaptiveSampling()
    {
        // 验证高技能自适应采样档位（<40 零变化，40+/80+/120+/160+ 阶梯降载护航 /commands 与超深长局防超时）
        Assert.Equal(AdvisorService.DefaultBoardSamples, AdvisorService.ResolveAdaptiveBoardSamples(0));
        Assert.Equal(AdvisorService.DefaultBoardSamples, AdvisorService.ResolveAdaptiveBoardSamples(39));
        Assert.Equal(10, AdvisorService.ResolveAdaptiveBoardSamples(40));
        Assert.Equal(10, AdvisorService.ResolveAdaptiveBoardSamples(79));
        Assert.Equal(6, AdvisorService.ResolveAdaptiveBoardSamples(80));
        Assert.Equal(6, AdvisorService.ResolveAdaptiveBoardSamples(119));
        Assert.Equal(3, AdvisorService.ResolveAdaptiveBoardSamples(120));
        Assert.Equal(3, AdvisorService.ResolveAdaptiveBoardSamples(150));
        Assert.Equal(2, AdvisorService.ResolveAdaptiveBoardSamples(160));

        Assert.Equal(AdvisorService.DefaultMonsterSamples, AdvisorService.ResolveAdaptiveMonsterSamples(0));
        Assert.Equal(AdvisorService.DefaultMonsterSamples, AdvisorService.ResolveAdaptiveMonsterSamples(39));
        Assert.Equal(24, AdvisorService.ResolveAdaptiveMonsterSamples(40));
        Assert.Equal(8, AdvisorService.ResolveAdaptiveMonsterSamples(80));
        Assert.Equal(4, AdvisorService.ResolveAdaptiveMonsterSamples(120));
        Assert.Equal(2, AdvisorService.ResolveAdaptiveMonsterSamples(160));

        var shared = TestInfrastructure.SharedGameDataFixture.Shared;
        var sc = BuildHighSkillScenario(shared, 120, 0);

        int adaptiveSamples = AdvisorService.ResolveAdaptiveBoardSamples(sc.P1.Skills.Count);
        var opts = new BoardAnalysisOptions
        {
            TargetHealth = 30950,
            SampleCount = adaptiveSamples,
            BaseSeed = 2906,
            HorizonMs = CombatMetricsSink.HorizonMs,
            SandstormEnabled = false,
            CombatType = "PVE",
            MaxDegreeOfParallelism = Math.Max(1, Math.Min(2, Environment.ProcessorCount)),
        };

        var sw = Stopwatch.StartNew();
        var analysis = CombatAnalyticsEngine.AnalyzeBoard(shared.Repo, sc.P1, opts);
        sw.Stop();

        _output.WriteLine($"[Advisor AnalyzeBoard 120 skills, {adaptiveSamples} adaptive samples, DOP={opts.MaxDegreeOfParallelism}] elapsed={sw.Elapsed.TotalMilliseconds:F1}ms, samples={analysis.SampleCount}, cards={analysis.Cards.Count}");
        Assert.Equal(adaptiveSamples, analysis.SampleCount);
        Assert.True(sw.Elapsed.TotalMilliseconds < 3000, $"120 技能军师分析耗时 {sw.Elapsed.TotalMilliseconds:F1}ms 超出上限");
    }

    [Fact]
    public void MaintenanceJson_TimeoutFloors_AndCodecLimit_HardenedAgainstDisconnect()
    {
        Assert.True(Codec.MaxMessagePayloadBytes >= 16 * 1024 * 1024);

        string tmpDir = Path.Combine(Path.GetTempPath(), "bz_maint_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            // 1. 缺失 maintenance.json 时默认下发 >=120s 局内命令超时
            byte[] missingBytes = BazaarStaticDataPipeline.BuildNormalizedMaintenanceJsonBytes(tmpDir);
            var missingRoot = JsonNode.Parse(missingBytes)!.AsObject();
            Assert.True(missingRoot["httpGameClientTimeouts"]!["inRunCommandSeconds"]!.GetValue<int>() >= 120);
            Assert.True(missingRoot["httpGameClientTimeouts"]!["defaultRequestSeconds"]!.GetValue<int>() >= 90);
            Assert.True(missingRoot["status"]!["httpGameClientTimeouts"]!["inRunCommandSeconds"]!.GetValue<int>() >= 120);

            // 2. 磁盘遗留旧版 60s 配置时同样自动抬升至 >=120s，避免老部署升级后仍 60s 误判超时断连
            File.WriteAllText(
                Path.Combine(tmpDir, "maintenance.json"),
                """{"status":{"httpGameClientTimeouts":{"defaultRequestSeconds":60,"inRunCommandSeconds":60,"deleteSessionSeconds":60}},"httpGameClientTimeouts":{"defaultRequestSeconds":60,"inRunCommandSeconds":60,"deleteSessionSeconds":60}}""");
            byte[] legacyBytes = BazaarStaticDataPipeline.BuildNormalizedMaintenanceJsonBytes(tmpDir);
            var legacyRoot = JsonNode.Parse(legacyBytes)!.AsObject();
            Assert.True(legacyRoot["httpGameClientTimeouts"]!["inRunCommandSeconds"]!.GetValue<int>() >= 120);
            Assert.True(legacyRoot["httpGameClientTimeouts"]!["defaultRequestSeconds"]!.GetValue<int>() >= 90);
            Assert.True(legacyRoot["status"]!["httpGameClientTimeouts"]!["inRunCommandSeconds"]!.GetValue<int>() >= 120);
            Assert.True(legacyRoot["status"]!["httpGameClientTimeouts"]!["defaultRequestSeconds"]!.GetValue<int>() >= 90);

            // 3. 异常/浮点/字符串格式超时配置不得抛异常，并安全回退底线或保留合法高值
            File.WriteAllText(
                Path.Combine(tmpDir, "maintenance.json"),
                """{"status":{"httpGameClientTimeouts":{"defaultRequestSeconds":"150","inRunCommandSeconds":180.5,"deleteSessionSeconds":"bad"}},"httpGameClientTimeouts":{"defaultRequestSeconds":null,"inRunCommandSeconds":true,"deleteSessionSeconds":30.0}}""");
            byte[] mixedBytes = BazaarStaticDataPipeline.BuildNormalizedMaintenanceJsonBytes(tmpDir);
            var mixedRoot = JsonNode.Parse(mixedBytes)!.AsObject();
            Assert.Equal(150, mixedRoot["status"]!["httpGameClientTimeouts"]!["defaultRequestSeconds"]!.GetValue<int>());
            Assert.Equal(180, mixedRoot["status"]!["httpGameClientTimeouts"]!["inRunCommandSeconds"]!.GetValue<int>());
            Assert.Equal(60, mixedRoot["status"]!["httpGameClientTimeouts"]!["deleteSessionSeconds"]!.GetValue<int>());
            Assert.Equal(90, mixedRoot["httpGameClientTimeouts"]!["defaultRequestSeconds"]!.GetValue<int>());
            Assert.Equal(120, mixedRoot["httpGameClientTimeouts"]!["inRunCommandSeconds"]!.GetValue<int>());
            Assert.Equal(60, mixedRoot["httpGameClientTimeouts"]!["deleteSessionSeconds"]!.GetValue<int>());
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void VerifierAudit_AuraAliases_And_RegenNormalization_And_MidCombatSpawn_CorrectlyTracked()
    {
        static CardTemplate ParseTpl(string json)
            => System.Text.Json.JsonSerializer.Deserialize<CardTemplate>(json, GameDatabaseLoader.JsonOptions)!;

        // 1. 验证审计发现 #2：Regen 归一化、TempoCost 三联、Cooldown 五联与跨光环 Pass 2 收敛
        var p1 = new PlayerState("p1", "Hero1", HeroNames.Pygmalien, 1000, 20, 10, 0);
        var p2 = new PlayerState("p2", "Hero2", HeroNames.Vanessa, 1000, 20, 10, 0);
        p1.Hand.UnlockedMask = 1023;
        p2.Hand.UnlockedMask = 1023;

        var regenWriterTpl = ParseTpl("""
        {
          "Id": "test-regen-writer",
          "InternalName": "TestRegenWriter",
          "Type": "Skill",
          "Size": "Small",
          "Auras": {
            "a1": {
              "Id": "a1",
              "Action": {
                "$type": "TAuraActionPlayerModifyAttribute",
                "AttributeType": "Regen",
                "Operation": "Add",
                "Target": { "$type": "TTargetPlayerRelative", "TargetMode": "Self" },
                "Value": { "$type": "TFixedValue", "Value": 25 }
              }
            }
          }
        }
        """);

        var regenReaderTpl = ParseTpl("""
        {
          "Id": "test-regen-reader",
          "InternalName": "TestRegenReader",
          "Type": "Item",
          "Size": "Small",
          "Tiers": {
            "Bronze": { "Attributes": { "DamageAmount": 10, "CooldownMax": 3000 } }
          },
          "Auras": {
            "a2": {
              "Id": "a2",
              "Action": {
                "$type": "TAuraActionCardModifyAttribute",
                "AttributeType": "DamageAmount",
                "Operation": "Add",
                "Target": { "$type": "TTargetCardSelf" },
                "Value": {
                  "$type": "TReferenceValuePlayerAttribute",
                  "AttributeType": "HealthRegen",
                  "Target": { "$type": "TTargetPlayerRelative", "TargetMode": "Self" }
                }
              }
            }
          }
        }
        """);

        var tempoCostItemTpl = ParseTpl("""
        {
          "Id": "test-tempocost-item",
          "InternalName": "TestTempoCostItem",
          "Type": "Item",
          "Size": "Small",
          "Tiers": {
            "Bronze": { "Attributes": { "TempoCost": 2, "DamageAmount": 5, "CooldownMax": 3000 } }
          },
          "Auras": {
            "tc_red": {
              "Id": "tc_red",
              "Action": {
                "$type": "TAuraActionCardModifyAttribute",
                "AttributeType": "FlatTempoCostReduction",
                "Operation": "Add",
                "Target": { "$type": "TTargetCardSelf" },
                "Value": { "$type": "TFixedValue", "Value": 2 }
              }
            },
            "tc_cond": {
              "Id": "tc_cond",
              "Action": {
                "$type": "TAuraActionCardModifyAttribute",
                "AttributeType": "DamageAmount",
                "Operation": "Add",
                "Target": {
                  "$type": "TTargetCardSection",
                  "TargetSection": "SelfHand",
                  "Conditions": {
                    "$type": "TCardConditionalAttribute",
                    "Attribute": "TempoCost",
                    "ComparisonOperator": "Equal",
                    "ComparisonValue": { "$type": "TFixedValue", "Value": 0 }
                  }
                },
                "Value": { "$type": "TFixedValue", "Value": 100 }
              }
            }
          }
        }
        """);

        var regenSkill = new CardInstance(regenWriterTpl, CardTier.Bronze, null, "sk_regen");
        var dmgItem = new CardInstance(regenReaderTpl, CardTier.Bronze, null, "it_dmg");
        var tcItem = new CardInstance(tempoCostItemTpl, CardTier.Bronze, null, "it_tc");
        p1.Skills.Add(regenSkill);
        p1.Hand.TryAddAuto(dmgItem);
        p1.Hand.TryAddAuto(tcItem);

        AuraEngine.RecalculateAuras(p1, p2, RuleScope.InCombat, 1, 1);

        Assert.Equal(25, p1.GetAttribute("HealthRegen"));
        Assert.Equal(35, dmgItem.GetAttribute("DamageAmount")); // Base 10 + Pass 2 Regen->HealthRegen +25
        Assert.Equal(0, tcItem.GetAttribute("TempoCost"));
        Assert.Equal(105, tcItem.GetAttribute("DamageAmount")); // Base 5 + Pass 2 TempoCost==0 光环 +100

        // 2. 验证审计发现 #1：战中 TActionAnd 第 1 步 Spawn 新卡后，第 2 步沿用同一活跃子 ctx.CardOwnerMap 立即识别新卡且新卡立刻吃到场内光环
        var shared = TestInfrastructure.SharedGameDataFixture.Shared;
        var realSmallWeapon = shared.Pool.AllItems
            .Select(m => shared.Repo.GetCard(m.Id))
            .First(ct => ct != null && ct.Size == "Small" && ct.Tags.Contains("Weapon", StringComparer.OrdinalIgnoreCase))!;

        var spawnerTpl = ParseTpl($$"""
        {
          "Id": "test-and-spawner",
          "InternalName": "TestAndSpawner",
          "Type": "Skill",
          "Size": "Small",
          "Abilities": {
            "ab_start": {
              "Id": "ab_start",
              "Trigger": { "$type": "TTriggerOnFightStarted" },
              "Action": {
                "$type": "TActionAnd",
                "Actions": [
                  {
                    "$type": "TActionGameSpawnCards",
                    "Id": "{{realSmallWeapon.Id}}",
                    "SpawnCount": 1,
                    "TargetPlayer": { "$type": "TTargetPlayerRelative", "TargetMode": "Self" }
                  },
                  {
                    "$type": "TActionCardModifyAttribute",
                    "AttributeType": "DamageAmount",
                    "Operation": "Add",
                    "Duration": { "$type": "TDeterminantDuration", "DurationType": "UntilEndOfCombat" },
                    "Target": {
                      "$type": "TTargetCardSection",
                      "TargetSection": "SelfHand",
                      "Conditions": { "$type": "TCardConditionalId", "Id": "{{realSmallWeapon.Id}}" }
                    },
                    "Value": { "$type": "TFixedValue", "Value": 77 }
                  }
                ]
              }
            }
          },
          "Auras": {
            "aura_buff": {
              "Id": "aura_buff",
              "Action": {
                "$type": "TAuraActionCardModifyAttribute",
                "AttributeType": "DamageAmount",
                "Operation": "Add",
                "Target": {
                  "$type": "TTargetCardSection",
                  "TargetSection": "SelfHand",
                  "Conditions": { "$type": "TCardConditionalTag", "Tags": ["Weapon"], "Operator": "Any" }
                },
                "Value": { "$type": "TFixedValue", "Value": 33 }
              }
            }
          }
        }
        """);

        var sp1 = new PlayerState("sp1", "P1", HeroNames.Pygmalien, 500, 20, 10, 0);
        var sp2 = new PlayerState("sp2", "P2", HeroNames.Vanessa, 500, 20, 10, 0);
        sp1.Hand.UnlockedMask = 1023;
        sp2.Hand.UnlockedMask = 1023;
        sp1.Skills.Add(new CardInstance(spawnerTpl, CardTier.Bronze, null, "sk_spawner"));
        sp1.PrepareForCombat();
        sp2.PrepareForCombat();

        var simRes = CombatSimulator.Simulate(shared.Repo, sp1, sp2, seed: 42, combatType: "PVP", recordTimeline: false, recordEvents: true);
        // 第 2 步 TActionCardModifyAttribute 必须通过活跃 ctx.CardOwnerMap 命中刚 Spawn 的武器并写入 +77 伤害事件
        Assert.Contains(simRes.Events, e => e.Type == CombatEventType.CardAttributeModified && e.Detail == "DamageAmount" && Math.Abs(e.Value - 77) < 1e-6);
    }
}
