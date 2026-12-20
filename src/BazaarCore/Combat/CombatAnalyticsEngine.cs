using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Serialization;
using BazaarCore.Data;
using BazaarCore.Models;
using BazaarCore.Mods;
using BazaarCore.Runtime;

namespace BazaarCore.Combat;

/// <summary>
/// 基于唯一权威 <see cref="CombatSimulator"/> 的多线程零分配战斗分析引擎。
/// 严格覆盖 4 大纯净原生分析场景：
/// 1) <see cref="AnalyzeBoard"/>：对抗指定血量无反击木桩的 0–60s 伤害/防御/控制曲线、斩杀交点与单卡 0–Xs 触发链；
/// 2) <see cref="AnalyzeMonsterChoices"/>：野怪三选一战前胜率并行模拟（支持种子偏移无损追加采样与全部 Mod/规则修正）；
/// 3) <see cref="AnalyzeCandidatePreview"/>：商店/技能/升阶/附魔/事件候选紫红预览曲线与带符号差值；
/// 4) <see cref="SimulateArenaMatchup"/>：竞技场 100 场胜率与双边对比曲线 + 1 场代表性完整对局因果拓扑。
/// 严禁做排列暴力寻优、严禁做幽灵池 PvP 预测、严禁拉起外部进程。
/// </summary>
public static class CombatAnalyticsEngine
{
    /// <summary>默认木桩目标血量（未显式指定时使用）。</summary>
    public const int DefaultDummyTargetHealth = 2500;

    /// <summary>默认受控并发上限，保护服务端主对局算力。</summary>
    public static int DefaultMaxDegreeOfParallelism => Math.Max(2, Environment.ProcessorCount / 2);

    /// <summary>
    /// 依据基准种子、采样序号与通道盐生成确定性正整数种子（跨并发调度顺序无关，支持任意分段追加采样完全一致）。
    /// </summary>
    public static int ComputeDeterministicSampleSeed(int baseSeed, int sampleIndex, int channelSalt = 0)
    {
        unchecked
        {
            uint h = (uint)baseSeed * 2654435761u
                   ^ (uint)(sampleIndex + 1) * 2246822519u
                   ^ (uint)(channelSalt + 1) * 3266489917u;
            h ^= h >> 15;
            h *= 0x85ebca6bu;
            h ^= h >> 13;
            h *= 0xc2b2ae35u;
            h ^= h >> 16;
            return (int)(h & 0x7fffffffu);
        }
    }

    private static int StableStringHash(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return 0;
        unchecked
        {
            uint hash = 2166136261u;
            for (int i = 0; i < text.Length; i++)
            {
                hash ^= text[i];
                hash *= 16777619u;
            }
            return (int)hash;
        }
    }

    private static int ResolveParallelism(int? requested, int workItems)
    {
        int cap = requested is > 0 ? requested.Value : DefaultMaxDegreeOfParallelism;
        return Math.Max(1, Math.Min(cap, Math.Max(1, workItems)));
    }

    private static PlayerState BuildTargetDummyState(int targetHealth, int day, int hour)
    {
        int safeHp = Math.Max(1, targetHealth);
        var dummy = new PlayerState(
            playerId: "analytics_dummy",
            displayName: "Training Dummy",
            hero: HeroNames.Common,
            initialHealthMax: safeHp,
            initialPrestige: 20,
            initialGold: 0,
            unlockedHandSlots: 10,
            initialIncome: 0)
        {
            IsMonster = true,
            Day = Math.Max(1, day),
            Hour = Math.Max(1, hour)
        };
        dummy.PrepareForCombat();
        return dummy;
    }

    private static CombatModifiers BuildBoardDummyModifiers(CombatModifiers? baseMod, int horizonMs, bool sandstormEnabled)
    {
        int clampedHorizon = Math.Clamp(horizonMs, CombatMetricsSink.BucketSizeMs, CombatMetricsSink.HorizonMs);
        if (baseMod == null)
        {
            return new CombatModifiers
            {
                SandstormEnabled = sandstormEnabled,
                MaxDurationMsOverride = clampedHorizon
            };
        }

        int effectiveMaxDur = baseMod.MaxDurationMsOverride is > 0
            ? Math.Min(baseMod.MaxDurationMsOverride.Value, clampedHorizon)
            : clampedHorizon;

        var dummyPeriodicEffects = baseMod.PeriodicEffects.Count == 0
            ? Array.Empty<PeriodicCombatMutatorEffect>()
            : baseMod.PeriodicEffects.Where(pe => pe.TargetSide != 2).ToArray();

        return new CombatModifiers
        {
            CooldownReductionPct = baseMod.CooldownReductionPct,
            CooldownReductionP1Pct = baseMod.CooldownReductionP1Pct,
            MinCooldownFloorMs = baseMod.MinCooldownFloorMs,
            MinCooldownFloorP1Ms = baseMod.MinCooldownFloorP1Ms,
            MinCooldownFloorP2Ms = null,
            DamageAndDotMultiplier = baseMod.DamageAndDotMultiplier,
            DamageAndDotMultiplierP1 = baseMod.DamageAndDotMultiplierP1,
            DamageAndDotMultiplierP2 = 1.0,
            HealthMultiplierP1 = baseMod.HealthMultiplierP1,
            // 木桩严格保持调用方指定的 TargetHealth 与中性防御/属性，不受敌方血量缩放或 P2 侧海克斯干扰
            HealthMultiplierP2 = 1.0,
            EnemyHealthCap = baseMod.EnemyHealthCap,
            OffenseMultiplierP2 = 1.0,
            CooldownReductionP2Pct = 0.0,
            BonusMulticastAll = baseMod.BonusMulticastAll,
            BonusMulticastP1 = baseMod.BonusMulticastP1,
            BonusMulticastP2 = 0,
            MaxBonusMulticastCap = baseMod.MaxBonusMulticastCap,
            BonusCritChance = baseMod.BonusCritChance,
            BonusCritChanceP1 = baseMod.BonusCritChanceP1,
            BonusCritChanceP2 = 0,
            CritPercentMultiplierOverride = baseMod.CritPercentMultiplierOverride,
            CritPercentMultiplierOverrideP1 = baseMod.CritPercentMultiplierOverrideP1,
            CritPercentMultiplierOverrideP2 = null,
            ShieldAndRegenMultiplier = baseMod.ShieldAndRegenMultiplier,
            ShieldAndRegenMultiplierP1 = baseMod.ShieldAndRegenMultiplierP1,
            ShieldAndRegenMultiplierP2 = 1.0,
            SandstormStartOffsetMs = baseMod.SandstormStartOffsetMs,
            SandstormEnabled = sandstormEnabled && baseMod.SandstormEnabled,
            PeriodicFreezeIntervalMs = baseMod.PeriodicFreezeIntervalMs,
            PeriodicFreezeDurationMs = baseMod.PeriodicFreezeDurationMs,
            TimelineSampleIntervalMs = baseMod.TimelineSampleIntervalMs,
            MaxDurationMsOverride = effectiveMaxDur,
            PeriodicEffects = dummyPeriodicEffects
        };
    }

    // =========================================================================
    // 1. AnalyzeBoard：对抗指定血量无反击木桩（默认 20 场并行）
    // =========================================================================

    /// <summary>
    /// 对当前玩家盘面进行木桩模拟分析（木桩正常承伤掉血以触发半血/斩杀类被动，但不主动攻击）。
    /// 输出 0–60s（500ms × 120 桶）平均与分位伤害/防御曲线、伤害三构成与防御五构成、控制统计、斩杀交点时间及单卡 0–Xs 触发关系摘要。
    /// </summary>
    public static BoardAnalysisResult AnalyzeBoard(
        GameDataRepository repo,
        PlayerState playerBoard,
        BoardAnalysisOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(repo);
        ArgumentNullException.ThrowIfNull(playerBoard);
        cancellationToken.ThrowIfCancellationRequested();

        var sw = Stopwatch.StartNew();
        var opt = options ?? new BoardAnalysisOptions();
        int sampleCount = Math.Clamp(opt.SampleCount, 1, 500);
        int targetHealth = Math.Max(1, opt.TargetHealth);
        int horizonMs = Math.Clamp(opt.HorizonMs, CombatMetricsSink.BucketSizeMs, CombatMetricsSink.HorizonMs);
        var dummy = BuildTargetDummyState(targetHealth, playerBoard.Day, playerBoard.Hour);
        var effectiveMod = BuildBoardDummyModifiers(opt.Modifiers, horizonMs, opt.SandstormEnabled);

        var samples = new BoardSampleRecord[sampleCount];
        int dop = ResolveParallelism(opt.MaxDegreeOfParallelism, sampleCount);

        var parallelOpts = new ParallelOptions
        {
            MaxDegreeOfParallelism = dop,
            CancellationToken = cancellationToken
        };

        Parallel.For(
            0,
            sampleCount,
            parallelOpts,
            () => new CombatMetricsSink(trackCardAndEdgeDetails: true),
            (sampleIdx, _, sink) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                sink.Reset();
                int seed = ComputeDeterministicSampleSeed(opt.BaseSeed, sampleIdx, channelSalt: 17);

                var res = CombatSimulator.Simulate(
                    repo,
                    playerBoard,
                    dummy,
                    seed: seed,
                    combatType: opt.CombatType,
                    recordTimeline: false,
                    recordEvents: false,
                    syncPermanentChanges: false,
                    modifiers: effectiveMod,
                    sandstormEnabled: effectiveMod.SandstormEnabled,
                    timelineSampleIntervalMs: CombatSimulator.TickMs,
                    mechanicDefinitionsOverride: opt.MechanicDefinitionsOverride,
                    pipelineInterceptorsOverride: opt.PipelineInterceptorsOverride,
                    metricsSink: sink,
                    computePostCombatSyncSummary: false);

                samples[sampleIdx] = CaptureBoardSample(sink, res, sideIndex: 0);
                return sink;
            },
            static _ => { });

        var cardMeta = BuildCardMetaLookup(playerBoard, sideIndex: 0);
        var sideAgg = AggregateSideSamples(samples, cardMeta, sideFilter: 0);

        int killedCount = 0;
        var killTimes = new List<double>(sampleCount);
        double durationSum = 0;
        for (int i = 0; i < sampleCount; i++)
        {
            durationSum += samples[i].DurationMs;
            if (samples[i].DummyKilled)
            {
                killedCount++;
                killTimes.Add(samples[i].DurationMs);
            }
        }

        double? meanKillMs = null;
        double? medianKillMs = null;
        double? p10KillMs = null;
        double? p90KillMs = null;
        if (killTimes.Count > 0)
        {
            killTimes.Sort();
            double sumK = 0;
            for (int i = 0; i < killTimes.Count; i++) sumK += killTimes[i];
            meanKillMs = Math.Round(sumK / killTimes.Count, 1);
            var arrK = killTimes.ToArray();
            medianKillMs = Math.Round(ComputePercentile(arrK, 0.50), 1);
            p10KillMs = Math.Round(ComputePercentile(arrK, 0.10), 1);
            p90KillMs = Math.Round(ComputePercentile(arrK, 0.90), 1);
        }

        sw.Stop();
        return new BoardAnalysisResult
        {
            PlayerId = playerBoard.PlayerId,
            Hero = playerBoard.Hero,
            PlayerInitialMaxHp = playerBoard.HealthMax,
            TargetHealth = targetHealth,
            SampleCount = sampleCount,
            BaseSeed = opt.BaseSeed,
            HorizonMs = horizonMs,
            SandstormEnabled = effectiveMod.SandstormEnabled,
            CombatType = opt.CombatType,
            BucketSizeMs = CombatMetricsSink.BucketSizeMs,
            BucketCount = CombatMetricsSink.BucketCount,
            AvgDurationMs = Math.Round(durationSum / sampleCount, 1),
            KillRate = Math.Round((double)killedCount / sampleCount, 4),
            KillTimeMs = meanKillMs,
            MedianKillTimeMs = medianKillMs,
            P10KillTimeMs = p10KillMs,
            P90KillTimeMs = p90KillMs,
            TotalDamageCurve = sideAgg.TotalDamageCurve,
            DirectDamageCurve = sideAgg.DirectDamageCurve,
            BurnDamageCurve = sideAgg.BurnDamageCurve,
            PoisonDamageCurve = sideAgg.PoisonDamageCurve,
            DamageP10Curve = sideAgg.DamageP10Curve,
            DamageP50Curve = sideAgg.DamageP50Curve,
            DamageP90Curve = sideAgg.DamageP90Curve,
            TotalDefenseCurve = sideAgg.TotalDefenseCurve,
            ShieldCurve = sideAgg.ShieldCurve,
            HealthMaxGainCurve = sideAgg.HealthMaxGainCurve,
            EffectiveHealCurve = sideAgg.EffectiveHealCurve,
            EffectiveRegenCurve = sideAgg.EffectiveRegenCurve,
            EffectiveLifestealCurve = sideAgg.EffectiveLifestealCurve,
            DefenseP10Curve = sideAgg.DefenseP10Curve,
            DefenseP50Curve = sideAgg.DefenseP50Curve,
            DefenseP90Curve = sideAgg.DefenseP90Curve,
            AvgTotalDamage = sideAgg.AvgTotalDamage,
            AvgDirectDamage = sideAgg.AvgDirectDamage,
            AvgBurnDamage = sideAgg.AvgBurnDamage,
            AvgPoisonDamage = sideAgg.AvgPoisonDamage,
            AvgShieldAbsorbedDamage = sideAgg.AvgShieldAbsorbedDamage,
            AvgHpDamage = sideAgg.AvgHpDamage,
            AvgTotalDefense = sideAgg.AvgTotalDefense,
            AvgShield = sideAgg.AvgShield,
            AvgHealthMaxGain = sideAgg.AvgHealthMaxGain,
            AvgEffectiveHeal = sideAgg.AvgEffectiveHeal,
            AvgEffectiveRegen = sideAgg.AvgEffectiveRegen,
            AvgEffectiveLifesteal = sideAgg.AvgEffectiveLifesteal,
            AvgRawHeal = sideAgg.AvgRawHeal,
            AvgRawRegen = sideAgg.AvgRawRegen,
            AvgRawLifesteal = sideAgg.AvgRawLifesteal,
            Control = sideAgg.Control,
            Cards = sideAgg.Cards,
            CausalEdges = sideAgg.CausalEdges,
            AppliedModifiers = opt.Modifiers,
            ElapsedMs = Math.Round(sw.Elapsed.TotalMilliseconds, 3)
        };
    }

    // =========================================================================
    // 2. AnalyzeMonsterChoices：并行模拟 1~N 只野怪（默认每只 50 场，< 15ms）
    // =========================================================================

    /// <summary>
    /// 便捷重载：直接传入 <see cref="MonsterTemplate"/> 列表并行模拟野怪三选一胜率。
    /// </summary>
    public static MonsterChoicesAnalysisResult AnalyzeMonsterChoices(
        GameDataRepository repo,
        PlayerState playerBoard,
        IReadOnlyList<MonsterTemplate> monsters,
        MonsterAnalysisOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(monsters);
        var inputs = new MonsterChoiceInput[monsters.Count];
        for (int i = 0; i < monsters.Count; i++)
            inputs[i] = MonsterChoiceInput.FromTemplate(monsters[i]);
        return AnalyzeMonsterChoices(repo, playerBoard, inputs, options, cancellationToken);
    }

    /// <summary>
    /// 并行模拟 1~N 只野怪对抗当前玩家盘面（默认每只 50 场），支持通过 <see cref="MonsterAnalysisOptions.SeedOffset"/>
    /// 与 <see cref="MonsterAnalysisOptions.SampleCount"/> 进行无损追加采样，天然支持全部社区 Mod 与 <see cref="CombatModifiers"/>。
    /// </summary>
    public static MonsterChoicesAnalysisResult AnalyzeMonsterChoices(
        GameDataRepository repo,
        PlayerState playerBoard,
        IReadOnlyList<MonsterChoiceInput> monsters,
        MonsterAnalysisOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(repo);
        ArgumentNullException.ThrowIfNull(playerBoard);
        ArgumentNullException.ThrowIfNull(monsters);
        cancellationToken.ThrowIfCancellationRequested();

        var sw = Stopwatch.StartNew();
        var opt = options ?? new MonsterAnalysisOptions();
        int sampleCount = Math.Clamp(opt.SampleCount, 1, 1000);
        int seedOffset = Math.Max(0, opt.SeedOffset);

        if (monsters.Count == 0)
        {
            sw.Stop();
            return new MonsterChoicesAnalysisResult
            {
                Choices = Array.Empty<MonsterMatchupResult>(),
                TotalElapsedMs = Math.Round(sw.Elapsed.TotalMilliseconds, 3)
            };
        }

        int mCount = monsters.Count;
        var builtStates = new PlayerState[mCount];
        var monsterSalts = new int[mCount];
        var monsterMods = new CombatModifiers?[mCount];
        for (int m = 0; m < mCount; m++)
        {
            var entry = monsters[m];
            if (entry.PrebuiltState != null)
            {
                builtStates[m] = entry.PrebuiltState;
            }
            else if (entry.Template != null)
            {
                builtStates[m] = CombatSimulator.BuildMonsterPlayerState(repo, entry.Template);
            }
            else
            {
                throw new ArgumentException($"第 {m} 项野怪输入既未提供 Template 也未提供 PrebuiltState。", nameof(monsters));
            }
            monsterSalts[m] = StableStringHash(entry.MonsterId);
            monsterMods[m] = entry.ModifiersOverride ?? opt.Modifiers;
        }

        int totalJobs = mCount * sampleCount;
        var jobOutcomes = new MonsterSampleOutcome[totalJobs];
        int dop = ResolveParallelism(opt.MaxDegreeOfParallelism, totalJobs);

        // 仅当玩家当前手牌/背包/技能存在未完成战斗推进型任务卡时开启轻量任务统计（0 额外模拟局数；无任务卡时完全 null，零分配）
        var trackedQuests = CollectUnfinishedCombatQuests(playerBoard, repo);
        int questSpecCount = trackedQuests?.Count ?? 0;
        bool[]? jobQuestCompleted = questSpecCount > 0 ? new bool[totalJobs * questSpecCount] : null;
        double[]? jobQuestProjected = questSpecCount > 0 ? new double[totalJobs * questSpecCount] : null;

        var parallelOpts = new ParallelOptions
        {
            MaxDegreeOfParallelism = dop,
            CancellationToken = cancellationToken
        };

        int rangeSize = Math.Max(1, (totalJobs + dop - 1) / dop);
        Parallel.ForEach(Partitioner.Create(0, totalJobs, rangeSize), parallelOpts, range =>
        {
            var probe = questSpecCount > 0 ? new CombatQuestSampleProbe(trackedQuests!) : null;
            for (int jobIdx = range.Item1; jobIdx < range.Item2; jobIdx++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int mIdx = jobIdx / sampleCount;
                int localSampleIdx = jobIdx - (mIdx * sampleCount);
                int globalSampleIdx = seedOffset + localSampleIdx;
                int seed = ComputeDeterministicSampleSeed(opt.BaseSeed, globalSampleIdx, monsterSalts[mIdx]);

                probe?.Reset();
                var mod = monsterMods[mIdx];
                var res = CombatSimulator.Simulate(
                    repo,
                    playerBoard,
                    builtStates[mIdx],
                    seed: seed,
                    combatType: "PVE",
                    recordTimeline: false,
                    recordEvents: false,
                    syncPermanentChanges: false,
                    modifiers: mod,
                    sandstormEnabled: opt.SandstormEnabled,
                    timelineSampleIntervalMs: CombatSimulator.TickMs,
                    mechanicDefinitionsOverride: opt.MechanicDefinitionsOverride,
                    pipelineInterceptorsOverride: opt.PipelineInterceptorsOverride,
                    metricsSink: null,
                    computePostCombatSyncSummary: false,
                    questProbe: probe);

                bool p1Won = string.Equals(res.WinnerPlayerId, playerBoard.PlayerId, StringComparison.Ordinal);
                jobOutcomes[jobIdx] = new MonsterSampleOutcome(
                    P1Won: p1Won,
                    IsDraw: res.IsDraw,
                    IsSimultaneousDeath: res.IsSimultaneousDeath,
                    IsTimeout: res.IsTimeout,
                    DurationMs: res.DurationMs,
                    PlayerRemainingHp: res.Player1RemainingHp,
                    MonsterRemainingHp: res.Player2RemainingHp,
                    PlayerDamageDealt: res.Player1TotalDamageDealt,
                    MonsterDamageDealt: res.Player2TotalDamageDealt,
                    PlayerShieldGained: res.Player1TotalShieldGained);

                if (probe != null && jobQuestCompleted != null && jobQuestProjected != null)
                {
                    int qOffset = jobIdx * questSpecCount;
                    for (int qi = 0; qi < questSpecCount; qi++)
                    {
                        jobQuestCompleted[qOffset + qi] = probe.Completed[qi];
                        jobQuestProjected[qOffset + qi] = probe.EndValue[qi];
                    }
                }
            }
        });

        sw.Stop();
        double totalMs = sw.Elapsed.TotalMilliseconds;
        var results = new MonsterMatchupResult[mCount];

        for (int m = 0; m < mCount; m++)
        {
            int wins = 0;
            int losses = 0;
            int draws = 0;
            int simDeaths = 0;
            int timeouts = 0;
            double durSum = 0;
            double pHpSum = 0;
            double pHpWinSum = 0;
            double mHpSum = 0;
            double pDmgSum = 0;
            double mDmgSum = 0;
            double pShieldSum = 0;

            int[]? qCompletedSums = questSpecCount > 0 ? new int[questSpecCount] : null;
            double[]? qProjectedSums = questSpecCount > 0 ? new double[questSpecCount] : null;

            int baseOffset = m * sampleCount;
            for (int s = 0; s < sampleCount; s++)
            {
                int jobIdx = baseOffset + s;
                ref readonly var o = ref jobOutcomes[jobIdx];
                if (o.IsDraw) draws++;
                else if (o.P1Won)
                {
                    wins++;
                    pHpWinSum += o.PlayerRemainingHp;
                }
                else losses++;

                if (o.IsSimultaneousDeath) simDeaths++;
                if (o.IsTimeout) timeouts++;

                durSum += o.DurationMs;
                pHpSum += o.PlayerRemainingHp;
                mHpSum += o.MonsterRemainingHp;
                pDmgSum += o.PlayerDamageDealt;
                mDmgSum += o.MonsterDamageDealt;
                pShieldSum += o.PlayerShieldGained;

                if (qCompletedSums != null && qProjectedSums != null && jobQuestCompleted != null && jobQuestProjected != null)
                {
                    int qOffset = jobIdx * questSpecCount;
                    for (int qi = 0; qi < questSpecCount; qi++)
                    {
                        if (jobQuestCompleted[qOffset + qi])
                            qCompletedSums[qi]++;
                        qProjectedSums[qi] += jobQuestProjected[qOffset + qi];
                    }
                }
            }

            List<MonsterQuestPreviewResult>? questPreviews = null;
            if (questSpecCount > 0 && trackedQuests != null && qCompletedSums != null && qProjectedSums != null)
            {
                questPreviews = new List<MonsterQuestPreviewResult>(questSpecCount);
                for (int qi = 0; qi < questSpecCount; qi++)
                {
                    var spec = trackedQuests[qi];
                    int compCount = qCompletedSums[qi];
                    double sumProj = qProjectedSums[qi];
                    double ratePct = Math.Round(100.0 * compCount / sampleCount, 1);
                    double avgProj = Math.Round(sumProj / sampleCount, 1);
                    questPreviews.Add(new MonsterQuestPreviewResult
                    {
                        CardInstanceId = spec.CardInstanceId,
                        CardTemplateId = spec.CardTemplateId,
                        CardName = spec.CardName,
                        QuestKey = spec.QuestKey,
                        QuestLabel = spec.QuestLabel,
                        IsAttributeThreshold = spec.IsAttributeThreshold,
                        CompletionRatePct = ratePct,
                        CurrentValue = Math.Round(spec.CurrentValue, 1),
                        ProjectedValue = avgProj,
                        TargetValue = Math.Round(spec.TargetValue, 1),
                        LikelyCompletes = ratePct >= 50.0,
                        CompletedSamples = compCount,
                        SumProjectedValue = sumProj,
                    });
                }
                questPreviews.Sort(static (a, b) =>
                {
                    int lc = b.LikelyCompletes.CompareTo(a.LikelyCompletes);
                    if (lc != 0) return lc;
                    int rc = b.CompletionRatePct.CompareTo(a.CompletionRatePct);
                    if (rc != 0) return rc;
                    double ra = a.TargetValue > 0 ? a.ProjectedValue / a.TargetValue : 0;
                    double rb = b.TargetValue > 0 ? b.ProjectedValue / b.TargetValue : 0;
                    int pc = rb.CompareTo(ra);
                    if (pc != 0) return pc;
                    return string.CompareOrdinal(a.CardInstanceId, b.CardInstanceId);
                });
            }

            var input = monsters[m];
            results[m] = new MonsterMatchupResult
            {
                MonsterId = input.MonsterId,
                MonsterName = input.MonsterName,
                MonsterMaxHp = builtStates[m].HealthMax,
                SampleCount = sampleCount,
                SeedOffset = seedOffset,
                Wins = wins,
                Losses = losses,
                Draws = draws,
                SimultaneousDeaths = simDeaths,
                Timeouts = timeouts,
                WinRate = Math.Round((double)wins / sampleCount, 4),
                AvgDurationMs = Math.Round(durSum / sampleCount, 2),
                AvgPlayerRemainingHp = Math.Round(pHpSum / sampleCount, 2),
                AvgPlayerRemainingHpOnWin = wins > 0 ? Math.Round(pHpWinSum / wins, 2) : 0.0,
                AvgMonsterRemainingHp = Math.Round(mHpSum / sampleCount, 2),
                AvgPlayerDamageDealt = Math.Round(pDmgSum / sampleCount, 2),
                AvgMonsterDamageDealt = Math.Round(mDmgSum / sampleCount, 2),
                AvgPlayerShieldGained = Math.Round(pShieldSum / sampleCount, 2),
                SumDurationMs = durSum,
                SumPlayerRemainingHp = pHpSum,
                SumPlayerRemainingHpOnWin = pHpWinSum,
                SumMonsterRemainingHp = mHpSum,
                SumPlayerDamageDealt = pDmgSum,
                SumMonsterDamageDealt = mDmgSum,
                SumPlayerShieldGained = pShieldSum,
                QuestPreviews = questPreviews,
                ElapsedMs = Math.Round(totalMs / mCount, 3)
            };
        }

        return new MonsterChoicesAnalysisResult
        {
            Choices = results,
            TotalElapsedMs = Math.Round(totalMs, 3)
        };
    }

    /// <summary>
    /// 将同一野怪的初始采样结果与通过 <see cref="MonsterAnalysisOptions.SeedOffset"/> 追加采样得到的结果做无损合并（如 50→100→200→500）。
    /// </summary>
    public static MonsterMatchupResult MergeMonsterSamples(MonsterMatchupResult existing, MonsterMatchupResult appended)
    {
        ArgumentNullException.ThrowIfNull(existing);
        ArgumentNullException.ThrowIfNull(appended);

        int totalSamples = existing.SampleCount + appended.SampleCount;
        if (totalSamples <= 0)
            return existing;

        int wins = existing.Wins + appended.Wins;
        int losses = existing.Losses + appended.Losses;
        int draws = existing.Draws + appended.Draws;
        int simDeaths = existing.SimultaneousDeaths + appended.SimultaneousDeaths;
        int timeouts = existing.Timeouts + appended.Timeouts;

        double sumDur = existing.SumDurationMs + appended.SumDurationMs;
        double sumPHp = existing.SumPlayerRemainingHp + appended.SumPlayerRemainingHp;
        double sumPHpWin = existing.SumPlayerRemainingHpOnWin + appended.SumPlayerRemainingHpOnWin;
        double sumMHp = existing.SumMonsterRemainingHp + appended.SumMonsterRemainingHp;
        double sumPDmg = existing.SumPlayerDamageDealt + appended.SumPlayerDamageDealt;
        double sumMDmg = existing.SumMonsterDamageDealt + appended.SumMonsterDamageDealt;
        double sumPSh = existing.SumPlayerShieldGained + appended.SumPlayerShieldGained;

        return new MonsterMatchupResult
        {
            MonsterId = existing.MonsterId,
            MonsterName = existing.MonsterName,
            MonsterMaxHp = existing.MonsterMaxHp,
            SampleCount = totalSamples,
            SeedOffset = Math.Min(existing.SeedOffset, appended.SeedOffset),
            Wins = wins,
            Losses = losses,
            Draws = draws,
            SimultaneousDeaths = simDeaths,
            Timeouts = timeouts,
            WinRate = Math.Round((double)wins / totalSamples, 4),
            AvgDurationMs = Math.Round(sumDur / totalSamples, 2),
            AvgPlayerRemainingHp = Math.Round(sumPHp / totalSamples, 2),
            AvgPlayerRemainingHpOnWin = wins > 0 ? Math.Round(sumPHpWin / wins, 2) : 0.0,
            AvgMonsterRemainingHp = Math.Round(sumMHp / totalSamples, 2),
            AvgPlayerDamageDealt = Math.Round(sumPDmg / totalSamples, 2),
            AvgMonsterDamageDealt = Math.Round(sumMDmg / totalSamples, 2),
            AvgPlayerShieldGained = Math.Round(sumPSh / totalSamples, 2),
            SumDurationMs = sumDur,
            SumPlayerRemainingHp = sumPHp,
            SumPlayerRemainingHpOnWin = sumPHpWin,
            SumMonsterRemainingHp = sumMHp,
            SumPlayerDamageDealt = sumPDmg,
            SumMonsterDamageDealt = sumMDmg,
            SumPlayerShieldGained = sumPSh,
            QuestPreviews = MergeQuestPreviews(existing.QuestPreviews, appended.QuestPreviews, existing.SampleCount, appended.SampleCount, totalSamples),
            ElapsedMs = Math.Round(existing.ElapsedMs + appended.ElapsedMs, 3)
        };
    }

    private static IReadOnlyList<MonsterQuestPreviewResult>? MergeQuestPreviews(
        IReadOnlyList<MonsterQuestPreviewResult>? existing,
        IReadOnlyList<MonsterQuestPreviewResult>? appended,
        int existingSamples,
        int appendedSamples,
        int totalSamples)
    {
        if (existing is not { Count: > 0 } && appended is not { Count: > 0 })
            return null;
        if (existing is not { Count: > 0 })
            return appended;
        if (appended is not { Count: > 0 })
            return existing;

        var byKey = new Dictionary<(string InstId, string QuestKey), MonsterQuestPreviewResult>(appended.Count);
        for (int i = 0; i < appended.Count; i++)
        {
            var a = appended[i];
            byKey[(a.CardInstanceId, a.QuestKey)] = a;
        }

        var merged = new List<MonsterQuestPreviewResult>(existing.Count);
        for (int i = 0; i < existing.Count; i++)
        {
            var e = existing[i];
            if (byKey.TryGetValue((e.CardInstanceId, e.QuestKey), out var a))
            {
                int eComp = e.CompletedSamples > 0 || e.CompletionRatePct <= 0
                    ? e.CompletedSamples
                    : (int)Math.Round(e.CompletionRatePct / 100.0 * existingSamples);
                int aComp = a.CompletedSamples > 0 || a.CompletionRatePct <= 0
                    ? a.CompletedSamples
                    : (int)Math.Round(a.CompletionRatePct / 100.0 * appendedSamples);
                double eSum = Math.Abs(e.SumProjectedValue) > 1e-9 || Math.Abs(e.ProjectedValue) <= 1e-9
                    ? e.SumProjectedValue
                    : e.ProjectedValue * existingSamples;
                double aSum = Math.Abs(a.SumProjectedValue) > 1e-9 || Math.Abs(a.ProjectedValue) <= 1e-9
                    ? a.SumProjectedValue
                    : a.ProjectedValue * appendedSamples;

                int totComp = Math.Clamp(eComp + aComp, 0, totalSamples);
                double totSum = eSum + aSum;
                double ratePct = Math.Round(100.0 * totComp / totalSamples, 1);
                double avgProj = Math.Round(totSum / totalSamples, 1);
                merged.Add(new MonsterQuestPreviewResult
                {
                    CardInstanceId = e.CardInstanceId,
                    CardTemplateId = e.CardTemplateId,
                    CardName = e.CardName,
                    QuestKey = e.QuestKey,
                    QuestLabel = e.QuestLabel,
                    IsAttributeThreshold = e.IsAttributeThreshold,
                    CompletionRatePct = ratePct,
                    CurrentValue = e.CurrentValue,
                    ProjectedValue = avgProj,
                    TargetValue = e.TargetValue,
                    LikelyCompletes = ratePct >= 50.0,
                    CompletedSamples = totComp,
                    SumProjectedValue = totSum,
                });
            }
            else
            {
                merged.Add(e);
            }
        }
        return merged;
    }

    /// <summary>
    /// 扫描玩家手牌/背包/技能中全部未完成的战斗推进型任务卡（全机制驱动，覆盖火炬/生命导管/腐朽神像/白板/古墓/保险箱/雷达穹顶等全 13 张及 Mod 任务卡）。
    /// 无未完成战斗任务卡时返回 null（零分配快路径）。
    /// </summary>
    public static List<CombatTrackedQuestSpec>? CollectUnfinishedCombatQuests(
        PlayerState playerBoard,
        GameDataRepository repo)
    {
        if (playerBoard == null || repo == null) return null;
        List<CombatTrackedQuestSpec>? specs = null;
        var prices = repo.GameMode.StandardPrices;

        void ScanList(List<CardInstance> cards, bool inStash)
        {
            for (int i = 0; i < cards.Count; i++)
            {
                var card = cards[i];
                if (card.IsDestroyed || card.Template.Quests == null || card.Template.Quests.Count == 0)
                    continue;
                string rawTitle = card.Template.Localization?.Title?.Text ?? card.Template.InternalName ?? card.Template.Id;
                if (rawTitle.Contains("[DEBUG]", StringComparison.OrdinalIgnoreCase))
                    continue;

                for (int qi = 0; qi < card.Template.Quests.Count; qi++)
                {
                    var q = card.Template.Quests[qi];
                    if (q.Entries == null || q.Entries.Count == 0) continue;
                    if (!q.EffectiveRepeatable && q.Entries.Any(e => card.IsQuestCompleted(e.AttributeType)))
                        continue;

                    for (int ei = 0; ei < q.Entries.Count; ei++)
                    {
                        var entry = q.Entries[ei];
                        if (card.IsQuestCompleted(entry.AttributeType) || entry.Trigger == null)
                            continue;

                        if (inStash && IsTriggerHandOnly(entry.Trigger))
                            continue;

                        if (!TryClassifyCombatQuestTrigger(
                                entry,
                                out bool isPveWinFightEnded,
                                out bool isAttrThreshold,
                                out string? thresholdAttr,
                                out double thresholdTarget))
                        {
                            continue;
                        }

                        double currentVal;
                        double targetVal;
                        if (isAttrThreshold && !string.IsNullOrEmpty(thresholdAttr))
                        {
                            currentVal = card.GetAttribute(thresholdAttr, prices);
                            targetVal = thresholdTarget;
                        }
                        else
                        {
                            currentVal = card.GetQuestProgress(entry.AttributeType);
                            targetVal = Math.Max(1.0, entry.Target);
                        }

                        specs ??= new List<CombatTrackedQuestSpec>(2);
                        specs.Add(new CombatTrackedQuestSpec
                        {
                            CardInstanceId = card.InstanceId,
                            CardTemplateId = card.Template.Id,
                            CardName = rawTitle,
                            QuestKey = entry.AttributeType,
                            QuestLabel = BuildQuestLabelZh(entry, isAttrThreshold, thresholdAttr, targetVal),
                            IsAttributeThreshold = isAttrThreshold,
                            ThresholdAttribute = thresholdAttr,
                            IsPveWinFightEnded = isPveWinFightEnded,
                            CurrentValue = currentVal,
                            TargetValue = targetVal,
                        });
                    }
                }
            }
        }

        ScanList(playerBoard.Hand.Cards, inStash: false);
        ScanList(playerBoard.Stash.Cards, inStash: true);
        ScanList(playerBoard.Skills, inStash: false);
        return specs;
    }

    private static bool IsTriggerHandOnly(RuleNode trigger)
    {
        if (trigger.ExtensionData != null
            && trigger.ExtensionData.TryGetValue("ActiveIn", out var aiEl)
            && aiEl.ValueKind == System.Text.Json.JsonValueKind.String
            && string.Equals(aiEl.GetString(), "HandOnly", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return false;
    }

    private static bool TryClassifyCombatQuestTrigger(
        QuestEntry entry,
        out bool isPveWinFightEnded,
        out bool isAttrThreshold,
        out string? thresholdAttr,
        out double thresholdTarget)
    {
        isPveWinFightEnded = false;
        isAttrThreshold = false;
        thresholdAttr = null;
        thresholdTarget = 0;

        if (entry.Trigger == null)
            return false;

        if (TryExtractAttributeThreshold(entry.Prerequisites, out var preAttr, out var preTarget))
        {
            isAttrThreshold = true;
            thresholdAttr = preAttr;
            thresholdTarget = preTarget;
            return true;
        }

        return HasCombatQuestTrigger(entry.Trigger, ref isPveWinFightEnded);
    }

    private static bool HasCombatQuestTrigger(RuleNode? trigger, ref bool isPveWinFightEnded)
    {
        if (trigger == null) return false;
        string t = trigger.Type ?? string.Empty;
        if (string.Equals(t, "TTriggerOr", StringComparison.Ordinal) && trigger.Triggers != null)
        {
            for (int i = 0; i < trigger.Triggers.Count; i++)
            {
                if (HasCombatQuestTrigger(trigger.Triggers[i], ref isPveWinFightEnded))
                    return true;
            }
            return false;
        }

        if (string.Equals(t, "TTriggerOnFightEnded", StringComparison.Ordinal))
        {
            string ct = trigger.CombatType ?? string.Empty;
            string co = trigger.CombatOutcome ?? string.Empty;
            bool pveOk = string.IsNullOrEmpty(ct)
                || string.Equals(ct, "PVE", StringComparison.OrdinalIgnoreCase)
                || string.Equals(ct, "Any", StringComparison.OrdinalIgnoreCase);
            bool outcomeOk = string.IsNullOrEmpty(co)
                || string.Equals(co, "Win", StringComparison.OrdinalIgnoreCase)
                || string.Equals(co, "Any", StringComparison.OrdinalIgnoreCase);
            if (pveOk && outcomeOk)
            {
                isPveWinFightEnded = true;
                return true;
            }
            return false;
        }

        if (string.Equals(t, "TTriggerOnCardAttributeChanged", StringComparison.Ordinal))
        {
            string? attr = trigger.ResolveAttributeChangedFilter(isPlayer: false);
            if (string.IsNullOrEmpty(attr)) return false;
            // 排除仅由局外买/卖食物转发的 Quest_* 自增监听（如 Basket）
            if (attr.StartsWith("Quest_", StringComparison.OrdinalIgnoreCase))
                return false;
            return attr is "BurnApplyAmount" or "PoisonApplyAmount" or "RegenApplyAmount"
                or "DamageAmount" or "ShieldApplyAmount" or "HealAmount" or "CritChance" or "Flying";
        }

        return t is "TTriggerOnItemUsed"
            or "TTriggerOnCardFired"
            or "TTriggerOnCardCrit"
            or "TTriggerOnCardPerformedPoison"
            or "TTriggerOnCardPerformedRegen"
            or "TTriggerOnCardPerformedBurn"
            or "TTriggerOnCardPerformedSlow"
            or "TTriggerOnCardPerformedFreeze"
            or "TTriggerOnCardPerformedHaste"
            or "TTriggerOnCardPerformedDestruction"
            or "TTriggerOnCardPerformedHeal"
            or "TTriggerOnCardPerformedShield"
            or "TTriggerOnCardPerformedDamage"
            or "TTriggerOnCardStartedFlying"
            or "TTriggerOnCardStartsFlying"
            or "TTriggerOnCardStoppedFlying"
            or "TTriggerOnCardQuestCompleted"
            or "TTriggerOnFightStarted";
    }

    private static bool TryExtractAttributeThreshold(
        List<RuleNode>? prerequisites,
        out string? attrName,
        out double thresholdValue)
    {
        attrName = null;
        thresholdValue = 0;
        if (prerequisites == null || prerequisites.Count == 0)
            return false;

        var opts = GameDatabaseLoader.JsonOptions;
        for (int i = 0; i < prerequisites.Count; i++)
        {
            var pre = prerequisites[i];
            if (pre == null) continue;
            if (TryFindConditionalAttributeThreshold(pre.Subject?.GetSingleCondition(opts), opts, out attrName, out thresholdValue))
                return true;
            var subjConds = pre.Subject?.GetConditionList(opts);
            if (subjConds != null)
            {
                for (int j = 0; j < subjConds.Count; j++)
                {
                    if (TryFindConditionalAttributeThreshold(subjConds[j], opts, out attrName, out thresholdValue))
                        return true;
                }
            }
            if (TryFindConditionalAttributeThreshold(pre, opts, out attrName, out thresholdValue))
                return true;
        }
        return false;
    }

    private static bool TryFindConditionalAttributeThreshold(
        RuleNode? node,
        System.Text.Json.JsonSerializerOptions opts,
        out string? attrName,
        out double thresholdValue)
    {
        attrName = null;
        thresholdValue = 0;
        if (node == null) return false;

        if (string.Equals(node.Type, "TCardConditionalAttribute", StringComparison.Ordinal))
        {
            string? attr = node.Attribute ?? node.AttributeType;
            string? op = node.ComparisonOperator ?? node.Comparison;
            double? cmp = node.GetFixedComparisonValue()
                ?? node.GetComparisonValueNode(opts)?.GetFixedNumericValue();
            if (!string.IsNullOrEmpty(attr) && cmp.HasValue && cmp.Value > 0
                && (string.IsNullOrEmpty(op)
                    || string.Equals(op, "GreaterThanOrEqual", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(op, "GreaterThan", StringComparison.OrdinalIgnoreCase)))
            {
                attrName = attr;
                thresholdValue = string.Equals(op, "GreaterThan", StringComparison.OrdinalIgnoreCase)
                    ? cmp.Value + 1.0
                    : cmp.Value;
                return true;
            }
        }

        var nested = node.GetConditionList(opts);
        if (nested != null && nested.Count > 0)
        {
            for (int i = 0; i < nested.Count; i++)
            {
                if (TryFindConditionalAttributeThreshold(nested[i], opts, out attrName, out thresholdValue))
                    return true;
            }
        }
        return false;
    }

    private static string BuildQuestLabelZh(
        QuestEntry entry,
        bool isAttrThreshold,
        string? thresholdAttr,
        double targetVal)
    {
        string tStr = Math.Abs(targetVal - Math.Round(targetVal)) < 1e-6
            ? ((int)Math.Round(targetVal)).ToString()
            : targetVal.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);

        if (isAttrThreshold && !string.IsNullOrEmpty(thresholdAttr))
        {
            string attrZh = thresholdAttr switch
            {
                "BurnApplyAmount" => "灼烧",
                "RegenApplyAmount" => "再生",
                "PoisonApplyAmount" => "剧毒",
                "DamageAmount" => "伤害",
                "ShieldApplyAmount" => "护盾",
                "HealAmount" => "治疗",
                "CritChance" => "暴击率",
                _ => thresholdAttr,
            };
            return $"{attrZh} ≥ {tStr}";
        }

        string triggerType = entry.Trigger?.Type ?? string.Empty;
        if (string.Equals(triggerType, "TTriggerOr", StringComparison.Ordinal) && entry.Trigger?.Triggers is { Count: > 0 })
            triggerType = entry.Trigger.Triggers[0].Type ?? string.Empty;

        string? subjectTag = ExtractFirstTagHint(entry.Trigger?.Subject);

        return triggerType switch
        {
            "TTriggerOnFightEnded" => $"击败野怪 {tStr}次",
            "TTriggerOnCardPerformedPoison" => $"施加剧毒 {tStr}次",
            "TTriggerOnCardPerformedRegen" => $"施加再生 {tStr}次",
            "TTriggerOnCardPerformedBurn" => $"施加灼烧 {tStr}次",
            "TTriggerOnCardPerformedSlow" => $"施加减速 {tStr}次",
            "TTriggerOnCardPerformedFreeze" => $"施加冰冻 {tStr}次",
            "TTriggerOnCardPerformedHaste" => $"施加加速 {tStr}次",
            "TTriggerOnCardPerformedDestruction" => $"摧毁 {tStr}次",
            "TTriggerOnCardQuestCompleted" => $"完成其他任务 {tStr}次",
            "TTriggerOnItemUsed" => subjectTag switch
            {
                "Food" => $"使用食物 {tStr}次",
                "Weapon" => $"使用武器 {tStr}次",
                _ => $"使用物品 {tStr}次",
            },
            "TTriggerOnCardStartedFlying" or "TTriggerOnCardStartsFlying" => subjectTag switch
            {
                "Weapon" => $"武器飞行 {tStr}次",
                "Shield" => $"护盾物品飞行 {tStr}次",
                "Burn" => $"灼烧物品飞行 {tStr}次",
                _ => $"物品飞行 {tStr}次",
            },
            _ => entry.Localization?.Tooltips?.FirstOrDefault()?.Content?.Text is { Length: > 0 } tip
                ? tip
                : $"{entry.AttributeType} ({tStr})",
        };
    }

    private static string? ExtractFirstTagHint(RuleNode? subject)
    {
        if (subject == null) return null;
        var opts = GameDatabaseLoader.JsonOptions;
        var cond = subject.GetSingleCondition(opts);
        if (cond != null)
        {
            if (cond.Tags is { Count: > 0 }) return cond.Tags[0];
            if (cond.HiddenTags is { Count: > 0 }) return cond.HiddenTags[0];
        }
        var list = subject.GetConditionList(opts);
        if (list != null)
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].Tags is { Count: > 0 }) return list[i].Tags![0];
                if (list[i].HiddenTags is { Count: > 0 }) return list[i].HiddenTags![0];
            }
        }
        return null;
    }

    // =========================================================================
    // 3. AnalyzeCandidatePreview：紫红预览曲线与带符号差值（配对同种子低方差）
    // =========================================================================

    /// <summary>
    /// 基于已算好的基础盘面分析与变更后的克隆盘面（商店购买/技能获取升级/融合升阶/附魔/事件选项），
    /// 使用配对种子计算候选预览曲线与带符号差值（伤害差、防御差、斩杀时间差、单卡联动变化）。
    /// </summary>
    public static CandidatePreviewResult AnalyzeCandidatePreview(
        GameDataRepository repo,
        BoardAnalysisResult baseline,
        PlayerState candidateBoard,
        BoardAnalysisOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(repo);
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(candidateBoard);
        cancellationToken.ThrowIfCancellationRequested();

        var pairedOptions = options ?? new BoardAnalysisOptions
        {
            TargetHealth = baseline.TargetHealth,
            SampleCount = baseline.SampleCount,
            BaseSeed = baseline.BaseSeed,
            HorizonMs = baseline.HorizonMs,
            SandstormEnabled = baseline.SandstormEnabled,
            CombatType = baseline.CombatType,
            Modifiers = baseline.AppliedModifiers
        };

        var candidate = AnalyzeBoard(repo, candidateBoard, pairedOptions, cancellationToken);
        return BuildCandidatePreviewResult(baseline, candidate);
    }

    /// <summary>
    /// 回调克隆重载：自动深拷贝 <paramref name="baselineBoard"/> 并执行 <paramref name="mutateCandidateClone"/> 构造候选盘面，
    /// 若未提供 <paramref name="precomputedBaseline"/> 则自动先算基础盘面再输出完整带符号差值。
    /// </summary>
    public static CandidatePreviewResult AnalyzeCandidatePreview(
        GameDataRepository repo,
        PlayerState baselineBoard,
        BoardAnalysisResult? precomputedBaseline,
        Action<PlayerState> mutateCandidateClone,
        BoardAnalysisOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(repo);
        ArgumentNullException.ThrowIfNull(baselineBoard);
        ArgumentNullException.ThrowIfNull(mutateCandidateClone);
        cancellationToken.ThrowIfCancellationRequested();

        var effectiveBaseline = precomputedBaseline ?? AnalyzeBoard(repo, baselineBoard, options, cancellationToken);
        var candidateClone = baselineBoard.CloneForCombat();
        mutateCandidateClone(candidateClone);
        return AnalyzeCandidatePreview(repo, effectiveBaseline, candidateClone, options, cancellationToken);
    }

    private static CandidatePreviewResult BuildCandidatePreviewResult(
        BoardAnalysisResult baseline,
        BoardAnalysisResult candidate)
    {
        int buckets = CombatMetricsSink.BucketCount;
        var dmgDeltaCurve = new double[buckets];
        var defDeltaCurve = new double[buckets];
        for (int i = 0; i < buckets; i++)
        {
            double bDmg = i < baseline.TotalDamageCurve.Length ? baseline.TotalDamageCurve[i] : 0;
            double cDmg = i < candidate.TotalDamageCurve.Length ? candidate.TotalDamageCurve[i] : 0;
            dmgDeltaCurve[i] = Math.Round(cDmg - bDmg, 2);

            double bDef = i < baseline.TotalDefenseCurve.Length ? baseline.TotalDefenseCurve[i] : 0;
            double cDef = i < candidate.TotalDefenseCurve.Length ? candidate.TotalDefenseCurve[i] : 0;
            defDeltaCurve[i] = Math.Round(cDef - bDef, 2);
        }

        double finalDmgDelta = Math.Round(candidate.AvgTotalDamage - baseline.AvgTotalDamage, 2);
        double finalDefDelta = Math.Round(candidate.AvgTotalDefense - baseline.AvgTotalDefense, 2);
        double dmgPct = baseline.AvgTotalDamage > 1e-6 ? Math.Round(finalDmgDelta / baseline.AvgTotalDamage * 100.0, 2) : 0.0;
        double defPct = baseline.AvgTotalDefense > 1e-6 ? Math.Round(finalDefDelta / baseline.AvgTotalDefense * 100.0, 2) : 0.0;

        double? killDeltaMs = (baseline.KillTimeMs.HasValue && candidate.KillTimeMs.HasValue)
            ? Math.Round(candidate.KillTimeMs.Value - baseline.KillTimeMs.Value, 1)
            : null;

        // 单卡变化对比
        var baseCards = new Dictionary<string, CardAnalyticsSummary>(StringComparer.Ordinal);
        for (int i = 0; i < baseline.Cards.Count; i++)
            baseCards[baseline.Cards[i].InstanceId] = baseline.Cards[i];

        var candCards = new Dictionary<string, CardAnalyticsSummary>(StringComparer.Ordinal);
        for (int i = 0; i < candidate.Cards.Count; i++)
            candCards[candidate.Cards[i].InstanceId] = candidate.Cards[i];

        var allCardIds = new HashSet<string>(baseCards.Keys, StringComparer.Ordinal);
        foreach (var id in candCards.Keys) allCardIds.Add(id);

        var cardDeltas = new List<CardPreviewDelta>(allCardIds.Count);
        foreach (var cid in allCardIds)
        {
            bool inBase = baseCards.TryGetValue(cid, out var bc);
            bool inCand = candCards.TryGetValue(cid, out var cc);

            CardPreviewChangeKind changeKind;
            if (!inBase && inCand) changeKind = CardPreviewChangeKind.Added;
            else if (inBase && !inCand) changeKind = CardPreviewChangeKind.Removed;
            else
            {
                bool changed = Math.Abs(cc!.AvgCastCount - bc!.AvgCastCount) > 0.01
                            || Math.Abs(cc.AvgDirectDamage - bc.AvgDirectDamage) > 0.1
                            || Math.Abs(cc.AvgDefenseTotal - bc.AvgDefenseTotal) > 0.1
                            || Math.Abs(cc.OutgoingEdges.Count - bc.OutgoingEdges.Count) > 0
                            || Math.Abs(cc.IncomingEdges.Count - bc.IncomingEdges.Count) > 0;
                changeKind = changed ? CardPreviewChangeKind.Modified : CardPreviewChangeKind.Unchanged;
            }

            var refCard = cc ?? bc!;
            double? firstCastDelta = (bc?.AvgFirstCastMs != null && cc?.AvgFirstCastMs != null)
                ? Math.Round(cc.AvgFirstCastMs.Value - bc.AvgFirstCastMs.Value, 1)
                : null;

            int baseEdgeCnt = (bc?.OutgoingEdges.Count ?? 0) + (bc?.IncomingEdges.Count ?? 0);
            int candEdgeCnt = (cc?.OutgoingEdges.Count ?? 0) + (cc?.IncomingEdges.Count ?? 0);

            cardDeltas.Add(new CardPreviewDelta
            {
                InstanceId = cid,
                TemplateId = refCard.TemplateId,
                CardName = refCard.CardName,
                IsSkill = refCard.IsSkill,
                ChangeKind = changeKind,
                CastCountDelta = Math.Round((cc?.AvgCastCount ?? 0) - (bc?.AvgCastCount ?? 0), 2),
                FirstCastMsDelta = firstCastDelta,
                DamageDelta = Math.Round((cc?.AvgDirectDamage ?? 0) - (bc?.AvgDirectDamage ?? 0), 2),
                DefenseDelta = Math.Round((cc?.AvgDefenseTotal ?? 0) - (bc?.AvgDefenseTotal ?? 0), 2),
                CausalEdgeCountDelta = candEdgeCnt - baseEdgeCnt
            });
        }

        cardDeltas.Sort(static (a, b) =>
        {
            int kindCmp = a.ChangeKind.CompareTo(b.ChangeKind);
            if (kindCmp != 0) return kindCmp;
            int impCmp = (Math.Abs(b.DamageDelta) + Math.Abs(b.DefenseDelta)).CompareTo(Math.Abs(a.DamageDelta) + Math.Abs(a.DefenseDelta));
            if (impCmp != 0) return impCmp;
            return string.CompareOrdinal(a.InstanceId, b.InstanceId);
        });

        // 因果联动边变化对比
        var baseEdges = new Dictionary<(string, string, CombatCausalEffectType), AveragedCausalEdge>();
        for (int i = 0; i < baseline.CausalEdges.Count; i++)
        {
            var e = baseline.CausalEdges[i];
            baseEdges[(e.SourceCardId, e.TargetCardId, e.EffectType)] = e;
        }
        var candEdges = new Dictionary<(string, string, CombatCausalEffectType), AveragedCausalEdge>();
        for (int i = 0; i < candidate.CausalEdges.Count; i++)
        {
            var e = candidate.CausalEdges[i];
            candEdges[(e.SourceCardId, e.TargetCardId, e.EffectType)] = e;
        }

        var edgeKeys = new HashSet<(string, string, CombatCausalEffectType)>(baseEdges.Keys);
        foreach (var k in candEdges.Keys) edgeKeys.Add(k);

        var edgeDeltas = new List<CausalEdgePreviewDelta>(edgeKeys.Count);
        foreach (var key in edgeKeys)
        {
            baseEdges.TryGetValue(key, out var be);
            candEdges.TryGetValue(key, out var ce);
            double cntDelta = Math.Round((ce?.AvgCount ?? 0) - (be?.AvgCount ?? 0), 2);
            double valDelta = Math.Round((ce?.AvgValue ?? 0) - (be?.AvgValue ?? 0), 2);
            double durDelta = Math.Round((ce?.AvgDurationMs ?? 0) - (be?.AvgDurationMs ?? 0), 1);
            if (Math.Abs(cntDelta) < 0.01 && Math.Abs(valDelta) < 0.01 && Math.Abs(durDelta) < 0.1)
                continue;

            var refEdge = ce ?? be!;
            edgeDeltas.Add(new CausalEdgePreviewDelta
            {
                SourceCardId = key.Item1,
                TargetCardId = key.Item2,
                SourceCardName = refEdge.SourceCardName,
                TargetCardName = refEdge.TargetCardName,
                EffectType = key.Item3,
                BaselineAvgCount = be?.AvgCount ?? 0,
                CandidateAvgCount = ce?.AvgCount ?? 0,
                AvgCountDelta = cntDelta,
                AvgValueDelta = valDelta,
                AvgDurationMsDelta = durDelta
            });
        }

        edgeDeltas.Sort(static (a, b) =>
        {
            int c = Math.Abs(b.AvgCountDelta).CompareTo(Math.Abs(a.AvgCountDelta));
            if (c != 0) return c;
            return Math.Abs(b.AvgDurationMsDelta).CompareTo(Math.Abs(a.AvgDurationMsDelta));
        });

        return new CandidatePreviewResult
        {
            Baseline = baseline,
            Candidate = candidate,
            TotalDamageDeltaCurve = dmgDeltaCurve,
            TotalDefenseDeltaCurve = defDeltaCurve,
            FinalDamageDelta = finalDmgDelta,
            FinalDamageDeltaPct = dmgPct,
            FinalDefenseDelta = finalDefDelta,
            FinalDefenseDeltaPct = defPct,
            KillTimeDeltaMs = killDeltaMs,
            KillRateDelta = Math.Round(candidate.KillRate - baseline.KillRate, 4),
            ControlSlowMsDelta = Math.Round(candidate.Control.AvgSlowMs - baseline.Control.AvgSlowMs, 1),
            ControlFreezeMsDelta = Math.Round(candidate.Control.AvgFreezeMs - baseline.Control.AvgFreezeMs, 1),
            ControlFlyingChangeDelta = Math.Round(candidate.Control.AvgFlyingChangeCount - baseline.Control.AvgFlyingChangeCount, 2),
            ControlDestroyDelta = Math.Round(candidate.Control.AvgDestroyCount - baseline.Control.AvgDestroyCount, 2),
            CardDeltas = cardDeltas,
            CausalEdgeDeltas = edgeDeltas
        };
    }

    // =========================================================================
    // 4. SimulateArenaMatchup：并行 100 场我方 vs 敌方 + 1 场代表性完整对局
    // =========================================================================

    /// <summary>
    /// 并行模拟我方 vs 敌方（默认 100 场），返回胜率分布、双方 0–60s 对比曲线、平均/中位时长、单卡输出/防御/控制贡献，
    /// 以及 1 场代表性完整 <see cref="CombatResult"/>（含 Events 与因果拓扑边，供 CombatSimConverter 或前端拓扑展示）。
    /// </summary>
    public static ArenaMatchupResult SimulateArenaMatchup(
        GameDataRepository repo,
        PlayerState sideA,
        PlayerState sideB,
        ArenaMatchupOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(repo);
        ArgumentNullException.ThrowIfNull(sideA);
        ArgumentNullException.ThrowIfNull(sideB);
        cancellationToken.ThrowIfCancellationRequested();

        var sw = Stopwatch.StartNew();
        var opt = options ?? new ArenaMatchupOptions();
        int sampleCount = Math.Clamp(opt.SampleCount, 1, 1000);
        int channelSalt = StableStringHash(sideA.PlayerId) ^ (StableStringHash(sideB.PlayerId) * 397);

        var samplesA = new BoardSampleRecord[sampleCount];
        var samplesB = new BoardSampleRecord[sampleCount];
        var outcomes = new ArenaSampleOutcome[sampleCount];
        int dop = ResolveParallelism(opt.MaxDegreeOfParallelism, sampleCount);

        var parallelOpts = new ParallelOptions
        {
            MaxDegreeOfParallelism = dop,
            CancellationToken = cancellationToken
        };

        Parallel.For(
            0,
            sampleCount,
            parallelOpts,
            () => new CombatMetricsSink(trackCardAndEdgeDetails: true),
            (sampleIdx, _, sink) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                sink.Reset();
                int seed = ComputeDeterministicSampleSeed(opt.BaseSeed, sampleIdx, channelSalt);

                var res = CombatSimulator.Simulate(
                    repo,
                    sideA,
                    sideB,
                    seed: seed,
                    combatType: opt.CombatType,
                    recordTimeline: false,
                    recordEvents: false,
                    syncPermanentChanges: false,
                    modifiers: opt.Modifiers,
                    sandstormEnabled: opt.SandstormEnabled,
                    timelineSampleIntervalMs: CombatSimulator.TickMs,
                    mechanicDefinitionsOverride: opt.MechanicDefinitionsOverride,
                    pipelineInterceptorsOverride: opt.PipelineInterceptorsOverride,
                    metricsSink: sink,
                    computePostCombatSyncSummary: false);

                bool sideAWon = string.Equals(res.WinnerPlayerId, sideA.PlayerId, StringComparison.Ordinal);
                outcomes[sampleIdx] = new ArenaSampleOutcome(
                    SampleIndex: sampleIdx,
                    Seed: seed,
                    SideAWon: sideAWon,
                    IsDraw: res.IsDraw,
                    IsSimultaneousDeath: res.IsSimultaneousDeath,
                    IsTimeout: res.IsTimeout,
                    DurationMs: res.DurationMs,
                    SideARemainingHp: res.Player1RemainingHp,
                    SideBRemainingHp: res.Player2RemainingHp);

                samplesA[sampleIdx] = CaptureBoardSample(sink, res, sideIndex: 0);
                samplesB[sampleIdx] = CaptureBoardSample(sink, res, sideIndex: 1);
                return sink;
            },
            static _ => { });

        int sideAWins = 0;
        int sideBWins = 0;
        int draws = 0;
        int simDeaths = 0;
        int timeouts = 0;
        double durSum = 0;
        double aHpSum = 0;
        double bHpSum = 0;
        var allDurations = new double[sampleCount];

        for (int i = 0; i < sampleCount; i++)
        {
            ref readonly var o = ref outcomes[i];
            if (o.IsDraw) draws++;
            else if (o.SideAWon) sideAWins++;
            else sideBWins++;

            if (o.IsSimultaneousDeath) simDeaths++;
            if (o.IsTimeout) timeouts++;

            durSum += o.DurationMs;
            allDurations[i] = o.DurationMs;
            aHpSum += o.SideARemainingHp;
            bHpSum += o.SideBRemainingHp;
        }

        Array.Sort(allDurations);
        double avgDur = Math.Round(durSum / sampleCount, 1);
        double medianDur = Math.Round(ComputePercentile(allDurations, 0.50), 1);
        double p10Dur = Math.Round(ComputePercentile(allDurations, 0.10), 1);
        double p90Dur = Math.Round(ComputePercentile(allDurations, 0.90), 1);

        var combinedMeta = BuildCardMetaLookup(sideA, sideIndex: 0);
        MergeCardMetaLookup(combinedMeta, sideB, sideIndex: 1);

        var aggA = AggregateSideSamples(samplesA, combinedMeta, sideFilter: 0);
        var aggB = AggregateSideSamples(samplesB, combinedMeta, sideFilter: 1);
        var allCausalEdges = MergeAllCausalEdges(samplesA, combinedMeta, sampleCount);

        // 挑选 1 场代表性完整对局（与主流胜负一致且持续时间最接近该胜负中位时长的场次）
        int? repSeed = null;
        CombatResult? repCombat = null;
        CombatMetricsSummary? repSummary = null;
        if (opt.IncludeRepresentativeCombat)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool targetSideAWon = sideAWins >= sideBWins;
            var matchingDurations = new List<double>(sampleCount);
            for (int i = 0; i < sampleCount; i++)
            {
                if (!outcomes[i].IsDraw && outcomes[i].SideAWon == targetSideAWon)
                    matchingDurations.Add(outcomes[i].DurationMs);
            }
            double targetMedianDur = matchingDurations.Count > 0
                ? ComputePercentile(matchingDurations.OrderBy(x => x).ToArray(), 0.50)
                : medianDur;

            int bestIdx = 0;
            double bestDist = double.MaxValue;
            bool foundMatchingOutcome = false;
            for (int i = 0; i < sampleCount; i++)
            {
                bool matches = !outcomes[i].IsDraw && outcomes[i].SideAWon == targetSideAWon;
                if (foundMatchingOutcome && !matches) continue;
                double dist = Math.Abs(outcomes[i].DurationMs - targetMedianDur);
                if ((!foundMatchingOutcome && matches) || dist < bestDist - 1e-9)
                {
                    foundMatchingOutcome = matches;
                    bestDist = dist;
                    bestIdx = i;
                }
            }

            repSeed = outcomes[bestIdx].Seed;
            var repSink = new CombatMetricsSink(trackCardAndEdgeDetails: true);
            repCombat = CombatSimulator.Simulate(
                repo,
                sideA,
                sideB,
                seed: repSeed.Value,
                combatType: opt.CombatType,
                recordTimeline: opt.RepresentativeRecordTimeline,
                recordEvents: true,
                syncPermanentChanges: false,
                modifiers: opt.Modifiers,
                sandstormEnabled: opt.SandstormEnabled,
                timelineSampleIntervalMs: opt.RepresentativeTimelineSampleIntervalMs,
                mechanicDefinitionsOverride: opt.MechanicDefinitionsOverride,
                pipelineInterceptorsOverride: opt.PipelineInterceptorsOverride,
                metricsSink: repSink,
                computePostCombatSyncSummary: false);
            repSummary = repSink.BuildSummary(sideA, sideB);
        }

        sw.Stop();
        return new ArenaMatchupResult
        {
            SampleCount = sampleCount,
            SideAWins = sideAWins,
            SideBWins = sideBWins,
            Draws = draws,
            SimultaneousDeaths = simDeaths,
            Timeouts = timeouts,
            SideAWinRate = Math.Round((double)sideAWins / sampleCount, 4),
            SideBWinRate = Math.Round((double)sideBWins / sampleCount, 4),
            AvgDurationMs = avgDur,
            MedianDurationMs = medianDur,
            MinDurationMs = allDurations[0],
            MaxDurationMs = allDurations[^1],
            P10DurationMs = p10Dur,
            P90DurationMs = p90Dur,
            AvgSideARemainingHp = Math.Round(aHpSum / sampleCount, 2),
            AvgSideBRemainingHp = Math.Round(bHpSum / sampleCount, 2),
            BucketSizeMs = CombatMetricsSink.BucketSizeMs,
            BucketCount = CombatMetricsSink.BucketCount,
            SideA = new ArenaSideAnalytics
            {
                PlayerId = sideA.PlayerId,
                DisplayName = sideA.DisplayName,
                Hero = sideA.Hero,
                InitialMaxHp = sideA.HealthMax,
                TotalDamageCurve = aggA.TotalDamageCurve,
                DirectDamageCurve = aggA.DirectDamageCurve,
                BurnDamageCurve = aggA.BurnDamageCurve,
                PoisonDamageCurve = aggA.PoisonDamageCurve,
                DamageP10Curve = aggA.DamageP10Curve,
                DamageP50Curve = aggA.DamageP50Curve,
                DamageP90Curve = aggA.DamageP90Curve,
                TotalDefenseCurve = aggA.TotalDefenseCurve,
                ShieldCurve = aggA.ShieldCurve,
                HealthMaxGainCurve = aggA.HealthMaxGainCurve,
                EffectiveHealCurve = aggA.EffectiveHealCurve,
                EffectiveRegenCurve = aggA.EffectiveRegenCurve,
                EffectiveLifestealCurve = aggA.EffectiveLifestealCurve,
                DefenseP10Curve = aggA.DefenseP10Curve,
                DefenseP50Curve = aggA.DefenseP50Curve,
                DefenseP90Curve = aggA.DefenseP90Curve,
                AvgTotalDamage = aggA.AvgTotalDamage,
                AvgDirectDamage = aggA.AvgDirectDamage,
                AvgBurnDamage = aggA.AvgBurnDamage,
                AvgPoisonDamage = aggA.AvgPoisonDamage,
                AvgShieldAbsorbedDamage = aggA.AvgShieldAbsorbedDamage,
                AvgHpDamage = aggA.AvgHpDamage,
                AvgTotalDefense = aggA.AvgTotalDefense,
                AvgShield = aggA.AvgShield,
                AvgHealthMaxGain = aggA.AvgHealthMaxGain,
                AvgEffectiveHeal = aggA.AvgEffectiveHeal,
                AvgEffectiveRegen = aggA.AvgEffectiveRegen,
                AvgEffectiveLifesteal = aggA.AvgEffectiveLifesteal,
                Control = aggA.Control,
                Cards = aggA.Cards
            },
            SideB = new ArenaSideAnalytics
            {
                PlayerId = sideB.PlayerId,
                DisplayName = sideB.DisplayName,
                Hero = sideB.Hero,
                InitialMaxHp = sideB.HealthMax,
                TotalDamageCurve = aggB.TotalDamageCurve,
                DirectDamageCurve = aggB.DirectDamageCurve,
                BurnDamageCurve = aggB.BurnDamageCurve,
                PoisonDamageCurve = aggB.PoisonDamageCurve,
                DamageP10Curve = aggB.DamageP10Curve,
                DamageP50Curve = aggB.DamageP50Curve,
                DamageP90Curve = aggB.DamageP90Curve,
                TotalDefenseCurve = aggB.TotalDefenseCurve,
                ShieldCurve = aggB.ShieldCurve,
                HealthMaxGainCurve = aggB.HealthMaxGainCurve,
                EffectiveHealCurve = aggB.EffectiveHealCurve,
                EffectiveRegenCurve = aggB.EffectiveRegenCurve,
                EffectiveLifestealCurve = aggB.EffectiveLifestealCurve,
                DefenseP10Curve = aggB.DefenseP10Curve,
                DefenseP50Curve = aggB.DefenseP50Curve,
                DefenseP90Curve = aggB.DefenseP90Curve,
                AvgTotalDamage = aggB.AvgTotalDamage,
                AvgDirectDamage = aggB.AvgDirectDamage,
                AvgBurnDamage = aggB.AvgBurnDamage,
                AvgPoisonDamage = aggB.AvgPoisonDamage,
                AvgShieldAbsorbedDamage = aggB.AvgShieldAbsorbedDamage,
                AvgHpDamage = aggB.AvgHpDamage,
                AvgTotalDefense = aggB.AvgTotalDefense,
                AvgShield = aggB.AvgShield,
                AvgHealthMaxGain = aggB.AvgHealthMaxGain,
                AvgEffectiveHeal = aggB.AvgEffectiveHeal,
                AvgEffectiveRegen = aggB.AvgEffectiveRegen,
                AvgEffectiveLifesteal = aggB.AvgEffectiveLifesteal,
                Control = aggB.Control,
                Cards = aggB.Cards
            },
            CausalEdges = allCausalEdges,
            RepresentativeSeed = repSeed,
            RepresentativeCombat = repCombat,
            RepresentativeSummary = repSummary,
            ElapsedMs = Math.Round(sw.Elapsed.TotalMilliseconds, 3)
        };
    }

    // =========================================================================
    // 内部样本采集与统计聚合（无锁并行归约）
    // =========================================================================

    private readonly record struct MonsterSampleOutcome(
        bool P1Won,
        bool IsDraw,
        bool IsSimultaneousDeath,
        bool IsTimeout,
        int DurationMs,
        int PlayerRemainingHp,
        int MonsterRemainingHp,
        double PlayerDamageDealt,
        double MonsterDamageDealt,
        double PlayerShieldGained);

    private readonly record struct ArenaSampleOutcome(
        int SampleIndex,
        int Seed,
        bool SideAWon,
        bool IsDraw,
        bool IsSimultaneousDeath,
        bool IsTimeout,
        int DurationMs,
        int SideARemainingHp,
        int SideBRemainingHp);

    private readonly record struct CardMeta(
        string TemplateId,
        string CardName,
        int SideIndex,
        bool IsSkill,
        int StartSlot,
        string Tier,
        string? Enchantment);

    private sealed class SampleCardSnapshot
    {
        public string InstanceId = string.Empty;
        public string? TemplateId;
        public int SideIndex;
        public bool IsSkill;
        public int FirstCastMs;
        public int CastCount;
        public ushort[] CastBuckets = Array.Empty<ushort>();
        public double DirectDamage;
        public double Damage15;
        public double Damage30;
        public double Damage45;
        public double ShieldAbsorbedDamage;
        public double HpDamage;
        public double ShieldGained;
        public double HealthMaxGain;
        public double EffectiveHeal;
        public double EffectiveLifesteal;
        public double Defense15;
        public double Defense30;
        public double Defense45;
        public double BurnApplied;
        public double PoisonApplied;
        public double RegenApplied;
        public int HasteCount;
        public long HasteMs;
        public int SlowCount;
        public long SlowMs;
        public int FreezeCount;
        public long FreezeMs;
        public int ChargeCount;
        public long ChargeMs;
        public int FlyingChangeCount;
        public int DestroyCount;
    }

    private readonly record struct SampleEdgeSnapshot(
        string SourceCardId,
        string TargetCardId,
        int SourceSide,
        int TargetSide,
        CombatCausalEffectType EffectType,
        int Count,
        double TotalValue,
        long TotalDurationMs,
        int FirstTimeMs);

    private sealed class BoardSampleRecord
    {
        public int DurationMs;
        public bool DummyKilled;
        public double[] CumDirectDmg = Array.Empty<double>();
        public double[] CumBurnDmg = Array.Empty<double>();
        public double[] CumPoisonDmg = Array.Empty<double>();
        public double[] CumTotalDmg = Array.Empty<double>();

        public double[] CumShield = Array.Empty<double>();
        public double[] CumHpMaxGain = Array.Empty<double>();
        public double[] CumEffHeal = Array.Empty<double>();
        public double[] CumEffRegen = Array.Empty<double>();
        public double[] CumEffLifesteal = Array.Empty<double>();
        public double[] CumTotalDef = Array.Empty<double>();

        public double TotalDirectDmg;
        public double TotalBurnDmg;
        public double TotalPoisonDmg;
        public double TotalShieldAbsorbedDmg;
        public double TotalHpDmg;

        public double TotalShield;
        public double TotalHpMaxGain;
        public double TotalEffHeal;
        public double TotalEffRegen;
        public double TotalEffLifesteal;
        public double TotalRawHeal;
        public double TotalRawRegen;
        public double TotalRawLifesteal;

        public int SlowCount;
        public long SlowMs;
        public int FreezeCount;
        public long FreezeMs;
        public int HasteCount;
        public long HasteMs;
        public int ChargeCount;
        public long ChargeMs;
        public int FlyingChangeCount;
        public int DestroyCount;

        public SampleCardSnapshot[] Cards = Array.Empty<SampleCardSnapshot>();
        public SampleEdgeSnapshot[] Edges = Array.Empty<SampleEdgeSnapshot>();
    }

    private static BoardSampleRecord CaptureBoardSample(CombatMetricsSink sink, CombatResult res, int sideIndex)
    {
        var side = sink.GetSide(sideIndex);
        int n = CombatMetricsSink.BucketCount;

        var cumDirect = new double[n];
        var cumBurn = new double[n];
        var cumPoison = new double[n];
        var cumTotalDmg = new double[n];

        var cumShield = new double[n];
        var cumHpMax = new double[n];
        var cumHeal = new double[n];
        var cumRegen = new double[n];
        var cumLs = new double[n];
        var cumTotalDef = new double[n];

        double rDirect = 0, rBurn = 0, rPoison = 0;
        double rShield = 0, rHpMax = 0, rHeal = 0, rRegen = 0, rLs = 0;
        for (int b = 0; b < n; b++)
        {
            rDirect += side.DirectDamage[b];
            rBurn += side.BurnDamage[b];
            rPoison += side.PoisonDamage[b];
            cumDirect[b] = rDirect;
            cumBurn[b] = rBurn;
            cumPoison[b] = rPoison;
            cumTotalDmg[b] = rDirect + rBurn + rPoison;

            rShield += side.Shield[b];
            rHpMax += side.HealthMaxGain[b];
            rHeal += side.EffectiveHeal[b];
            rRegen += side.EffectiveRegen[b];
            rLs += side.EffectiveLifesteal[b];
            cumShield[b] = rShield;
            cumHpMax[b] = rHpMax;
            cumHeal[b] = rHeal;
            cumRegen[b] = rRegen;
            cumLs[b] = rLs;
            cumTotalDef[b] = rShield + rHpMax + rHeal + rRegen + rLs;
        }

        var cardsSpan = sink.CardsSpan;
        int matchCards = 0;
        for (int i = 0; i < cardsSpan.Length; i++)
            if (cardsSpan[i].SideIndex == sideIndex) matchCards++;

        var cardSnapshots = matchCards > 0 ? new SampleCardSnapshot[matchCards] : Array.Empty<SampleCardSnapshot>();
        int ci = 0;
        for (int i = 0; i < cardsSpan.Length; i++)
        {
            ref readonly var c = ref cardsSpan[i];
            if (c.SideIndex != sideIndex) continue;
            var castCopy = new ushort[n];
            if (c.CastBuckets != null)
                Array.Copy(c.CastBuckets, castCopy, n);
            cardSnapshots[ci++] = new SampleCardSnapshot
            {
                InstanceId = c.InstanceId,
                TemplateId = c.TemplateId,
                SideIndex = c.SideIndex,
                IsSkill = c.IsSkill,
                FirstCastMs = c.FirstCastMs,
                CastCount = c.CastCount,
                CastBuckets = castCopy,
                DirectDamage = c.DirectDamage,
                Damage15 = c.Damage15,
                Damage30 = c.Damage30,
                Damage45 = c.Damage45,
                ShieldAbsorbedDamage = c.ShieldAbsorbedDamage,
                HpDamage = c.HpDamage,
                ShieldGained = c.ShieldGained,
                HealthMaxGain = c.HealthMaxGain,
                EffectiveHeal = c.EffectiveHeal,
                EffectiveLifesteal = c.EffectiveLifesteal,
                Defense15 = c.Defense15,
                Defense30 = c.Defense30,
                Defense45 = c.Defense45,
                BurnApplied = c.BurnApplied,
                PoisonApplied = c.PoisonApplied,
                RegenApplied = c.RegenApplied,
                HasteCount = c.HasteCount,
                HasteMs = c.HasteMs,
                SlowCount = c.SlowCount,
                SlowMs = c.SlowMs,
                FreezeCount = c.FreezeCount,
                FreezeMs = c.FreezeMs,
                ChargeCount = c.ChargeCount,
                ChargeMs = c.ChargeMs,
                FlyingChangeCount = c.FlyingChangeCount,
                DestroyCount = c.DestroyCount
            };
        }

        // sideIndex == 0 完整保存全部因果边（双边竞技场归约时仅需从 samplesA 读取一次即可覆盖全量边）
        var edgesSpan = sink.EdgesSpan;
        SampleEdgeSnapshot[] edgeSnapshots;
        if (sideIndex == 0)
        {
            edgeSnapshots = edgesSpan.Length > 0 ? new SampleEdgeSnapshot[edgesSpan.Length] : Array.Empty<SampleEdgeSnapshot>();
            for (int i = 0; i < edgesSpan.Length; i++)
            {
                ref readonly var e = ref edgesSpan[i];
                edgeSnapshots[i] = new SampleEdgeSnapshot(
                    e.SourceCardId, e.TargetCardId, e.SourceSide, e.TargetSide,
                    e.EffectType, e.Count, e.TotalValue, e.TotalDurationMs, e.FirstTimeMs);
            }
        }
        else
        {
            int matchEdges = 0;
            for (int i = 0; i < edgesSpan.Length; i++)
                if (edgesSpan[i].SourceSide == sideIndex || edgesSpan[i].TargetSide == sideIndex) matchEdges++;
            edgeSnapshots = matchEdges > 0 ? new SampleEdgeSnapshot[matchEdges] : Array.Empty<SampleEdgeSnapshot>();
            int ei = 0;
            for (int i = 0; i < edgesSpan.Length; i++)
            {
                ref readonly var e = ref edgesSpan[i];
                if (e.SourceSide != sideIndex && e.TargetSide != sideIndex) continue;
                edgeSnapshots[ei++] = new SampleEdgeSnapshot(
                    e.SourceCardId, e.TargetCardId, e.SourceSide, e.TargetSide,
                    e.EffectType, e.Count, e.TotalValue, e.TotalDurationMs, e.FirstTimeMs);
            }
        }

        return new BoardSampleRecord
        {
            DurationMs = res.DurationMs,
            DummyKilled = res.Player2RemainingHp <= 0,
            CumDirectDmg = cumDirect,
            CumBurnDmg = cumBurn,
            CumPoisonDmg = cumPoison,
            CumTotalDmg = cumTotalDmg,
            CumShield = cumShield,
            CumHpMaxGain = cumHpMax,
            CumEffHeal = cumHeal,
            CumEffRegen = cumRegen,
            CumEffLifesteal = cumLs,
            CumTotalDef = cumTotalDef,
            TotalDirectDmg = side.TotalDirectDamage,
            TotalBurnDmg = side.TotalBurnDamage,
            TotalPoisonDmg = side.TotalPoisonDamage,
            TotalShieldAbsorbedDmg = side.TotalShieldAbsorbedDamage,
            TotalHpDmg = side.TotalHpDamage,
            TotalShield = side.TotalShield,
            TotalHpMaxGain = side.TotalHealthMaxGain,
            TotalEffHeal = side.TotalEffectiveHeal,
            TotalEffRegen = side.TotalEffectiveRegen,
            TotalEffLifesteal = side.TotalEffectiveLifesteal,
            TotalRawHeal = side.TotalRawHeal,
            TotalRawRegen = side.TotalRawRegen,
            TotalRawLifesteal = side.TotalRawLifesteal,
            SlowCount = side.SlowCount,
            SlowMs = side.SlowMs,
            FreezeCount = side.FreezeCount,
            FreezeMs = side.FreezeMs,
            HasteCount = side.HasteCount,
            HasteMs = side.HasteMs,
            ChargeCount = side.ChargeCount,
            ChargeMs = side.ChargeMs,
            FlyingChangeCount = side.FlyingChangeCount,
            DestroyCount = side.DestroyCount,
            Cards = cardSnapshots,
            Edges = edgeSnapshots
        };
    }

    private sealed class SideAggregation
    {
        public double[] TotalDamageCurve = Array.Empty<double>();
        public double[] DirectDamageCurve = Array.Empty<double>();
        public double[] BurnDamageCurve = Array.Empty<double>();
        public double[] PoisonDamageCurve = Array.Empty<double>();
        public double[] DamageP10Curve = Array.Empty<double>();
        public double[] DamageP50Curve = Array.Empty<double>();
        public double[] DamageP90Curve = Array.Empty<double>();

        public double[] TotalDefenseCurve = Array.Empty<double>();
        public double[] ShieldCurve = Array.Empty<double>();
        public double[] HealthMaxGainCurve = Array.Empty<double>();
        public double[] EffectiveHealCurve = Array.Empty<double>();
        public double[] EffectiveRegenCurve = Array.Empty<double>();
        public double[] EffectiveLifestealCurve = Array.Empty<double>();
        public double[] DefenseP10Curve = Array.Empty<double>();
        public double[] DefenseP50Curve = Array.Empty<double>();
        public double[] DefenseP90Curve = Array.Empty<double>();

        public double AvgTotalDamage;
        public double AvgDirectDamage;
        public double AvgBurnDamage;
        public double AvgPoisonDamage;
        public double AvgShieldAbsorbedDamage;
        public double AvgHpDamage;

        public double AvgTotalDefense;
        public double AvgShield;
        public double AvgHealthMaxGain;
        public double AvgEffectiveHeal;
        public double AvgEffectiveRegen;
        public double AvgEffectiveLifesteal;
        public double AvgRawHeal;
        public double AvgRawRegen;
        public double AvgRawLifesteal;

        public AveragedControlSummary Control = new();
        public List<CardAnalyticsSummary> Cards = new();
        public List<AveragedCausalEdge> CausalEdges = new();
    }

    private sealed class CardAggregateAcc
    {
        public string InstanceId = string.Empty;
        public string? TemplateId;
        public int SideIndex;
        public bool IsSkill;
        public double FirstCastMsSum;
        public int FirstCastObservedSamples;
        public double CastCountSum;
        public readonly double[] CastBucketsSum = new double[CombatMetricsSink.BucketCount];
        public double DirectDamageSum;
        public double Damage15Sum;
        public double Damage30Sum;
        public double Damage45Sum;
        public double ShieldAbsorbedSum;
        public double HpDamageSum;
        public double ShieldGainedSum;
        public double HealthMaxGainSum;
        public double EffectiveHealSum;
        public double EffectiveLifestealSum;
        public double Defense15Sum;
        public double Defense30Sum;
        public double Defense45Sum;
        public double BurnAppliedSum;
        public double PoisonAppliedSum;
        public double RegenAppliedSum;
        public double HasteCountSum;
        public double HasteMsSum;
        public double SlowCountSum;
        public double SlowMsSum;
        public double FreezeCountSum;
        public double FreezeMsSum;
        public double ChargeCountSum;
        public double ChargeMsSum;
        public double FlyingChangeSum;
        public double DestroySum;
    }

    private sealed class EdgeAggregateAcc
    {
        public string SourceCardId = string.Empty;
        public string TargetCardId = string.Empty;
        public int SourceSide;
        public int TargetSide;
        public CombatCausalEffectType EffectType;
        public double CountSum;
        public double ValueSum;
        public double DurationMsSum;
        public double FirstTimeMsSum;
        public int ObservedSamples;
    }

    private static SideAggregation AggregateSideSamples(
        BoardSampleRecord[] samples,
        Dictionary<string, CardMeta> cardMeta,
        int sideFilter)
    {
        int sampleCount = samples.Length;
        int buckets = CombatMetricsSink.BucketCount;

        var directCurve = new double[buckets];
        var burnCurve = new double[buckets];
        var poisonCurve = new double[buckets];
        var totalDmgCurve = new double[buckets];
        var dmgP10 = new double[buckets];
        var dmgP50 = new double[buckets];
        var dmgP90 = new double[buckets];

        var shieldCurve = new double[buckets];
        var hpMaxCurve = new double[buckets];
        var healCurve = new double[buckets];
        var regenCurve = new double[buckets];
        var lsCurve = new double[buckets];
        var totalDefCurve = new double[buckets];
        var defP10 = new double[buckets];
        var defP50 = new double[buckets];
        var defP90 = new double[buckets];

        var colScratch = new double[sampleCount];

        for (int b = 0; b < buckets; b++)
        {
            double sDir = 0, sBurn = 0, sPoi = 0;
            double sSh = 0, sHpMax = 0, sHeal = 0, sReg = 0, sLs = 0;

            for (int i = 0; i < sampleCount; i++)
            {
                var smp = samples[i];
                sDir += smp.CumDirectDmg[b];
                sBurn += smp.CumBurnDmg[b];
                sPoi += smp.CumPoisonDmg[b];
                colScratch[i] = smp.CumTotalDmg[b];
            }
            Array.Sort(colScratch);
            directCurve[b] = Math.Round(sDir / sampleCount, 2);
            burnCurve[b] = Math.Round(sBurn / sampleCount, 2);
            poisonCurve[b] = Math.Round(sPoi / sampleCount, 2);
            totalDmgCurve[b] = Math.Round((sDir + sBurn + sPoi) / sampleCount, 2);
            dmgP10[b] = Math.Round(ComputePercentile(colScratch, 0.10), 2);
            dmgP50[b] = Math.Round(ComputePercentile(colScratch, 0.50), 2);
            dmgP90[b] = Math.Round(ComputePercentile(colScratch, 0.90), 2);

            for (int i = 0; i < sampleCount; i++)
            {
                var smp = samples[i];
                sSh += smp.CumShield[b];
                sHpMax += smp.CumHpMaxGain[b];
                sHeal += smp.CumEffHeal[b];
                sReg += smp.CumEffRegen[b];
                sLs += smp.CumEffLifesteal[b];
                colScratch[i] = smp.CumTotalDef[b];
            }
            Array.Sort(colScratch);
            shieldCurve[b] = Math.Round(sSh / sampleCount, 2);
            hpMaxCurve[b] = Math.Round(sHpMax / sampleCount, 2);
            healCurve[b] = Math.Round(sHeal / sampleCount, 2);
            regenCurve[b] = Math.Round(sReg / sampleCount, 2);
            lsCurve[b] = Math.Round(sLs / sampleCount, 2);
            totalDefCurve[b] = Math.Round((sSh + sHpMax + sHeal + sReg + sLs) / sampleCount, 2);
            defP10[b] = Math.Round(ComputePercentile(colScratch, 0.10), 2);
            defP50[b] = Math.Round(ComputePercentile(colScratch, 0.50), 2);
            defP90[b] = Math.Round(ComputePercentile(colScratch, 0.90), 2);
        }

        double tDir = 0, tBurn = 0, tPoi = 0, tAbs = 0, tHpDmg = 0;
        double tSh = 0, tHpMax = 0, tHeal = 0, tReg = 0, tLs = 0, tRawHeal = 0, tRawReg = 0, tRawLs = 0;
        double slowCnt = 0, slowMs = 0, freezeCnt = 0, freezeMs = 0, hasteCnt = 0, hasteMs = 0, chargeCnt = 0, chargeMs = 0, flyCnt = 0, destCnt = 0;

        var cardAccs = new Dictionary<string, CardAggregateAcc>(StringComparer.Ordinal);
        // 预先登记当前盘面手牌与技能（保证零触发的静态光环卡/低速卡也出现在单卡列表）
        foreach (var (cid, meta) in cardMeta)
        {
            if (meta.SideIndex != sideFilter) continue;
            cardAccs[cid] = new CardAggregateAcc
            {
                InstanceId = cid,
                TemplateId = meta.TemplateId,
                SideIndex = meta.SideIndex,
                IsSkill = meta.IsSkill
            };
        }

        var edgeAccs = new Dictionary<(string, string, CombatCausalEffectType), EdgeAggregateAcc>();

        for (int i = 0; i < sampleCount; i++)
        {
            var smp = samples[i];
            tDir += smp.TotalDirectDmg;
            tBurn += smp.TotalBurnDmg;
            tPoi += smp.TotalPoisonDmg;
            tAbs += smp.TotalShieldAbsorbedDmg;
            tHpDmg += smp.TotalHpDmg;

            tSh += smp.TotalShield;
            tHpMax += smp.TotalHpMaxGain;
            tHeal += smp.TotalEffHeal;
            tReg += smp.TotalEffRegen;
            tLs += smp.TotalEffLifesteal;
            tRawHeal += smp.TotalRawHeal;
            tRawReg += smp.TotalRawRegen;
            tRawLs += smp.TotalRawLifesteal;

            slowCnt += smp.SlowCount;
            slowMs += smp.SlowMs;
            freezeCnt += smp.FreezeCount;
            freezeMs += smp.FreezeMs;
            hasteCnt += smp.HasteCount;
            hasteMs += smp.HasteMs;
            chargeCnt += smp.ChargeCount;
            chargeMs += smp.ChargeMs;
            flyCnt += smp.FlyingChangeCount;
            destCnt += smp.DestroyCount;

            for (int ci = 0; ci < smp.Cards.Length; ci++)
            {
                var c = smp.Cards[ci];
                if (!cardAccs.TryGetValue(c.InstanceId, out var acc))
                {
                    acc = new CardAggregateAcc
                    {
                        InstanceId = c.InstanceId,
                        TemplateId = c.TemplateId,
                        SideIndex = c.SideIndex,
                        IsSkill = c.IsSkill
                    };
                    cardAccs[c.InstanceId] = acc;
                }
                if (c.FirstCastMs >= 0)
                {
                    acc.FirstCastMsSum += c.FirstCastMs;
                    acc.FirstCastObservedSamples++;
                }
                acc.CastCountSum += c.CastCount;
                for (int b = 0; b < c.CastBuckets.Length; b++)
                    acc.CastBucketsSum[b] += c.CastBuckets[b];

                acc.DirectDamageSum += c.DirectDamage;
                acc.Damage15Sum += c.Damage15;
                acc.Damage30Sum += c.Damage30;
                acc.Damage45Sum += c.Damage45;
                acc.ShieldAbsorbedSum += c.ShieldAbsorbedDamage;
                acc.HpDamageSum += c.HpDamage;
                acc.ShieldGainedSum += c.ShieldGained;
                acc.HealthMaxGainSum += c.HealthMaxGain;
                acc.EffectiveHealSum += c.EffectiveHeal;
                acc.EffectiveLifestealSum += c.EffectiveLifesteal;
                acc.Defense15Sum += c.Defense15;
                acc.Defense30Sum += c.Defense30;
                acc.Defense45Sum += c.Defense45;
                acc.BurnAppliedSum += c.BurnApplied;
                acc.PoisonAppliedSum += c.PoisonApplied;
                acc.RegenAppliedSum += c.RegenApplied;
                acc.HasteCountSum += c.HasteCount;
                acc.HasteMsSum += c.HasteMs;
                acc.SlowCountSum += c.SlowCount;
                acc.SlowMsSum += c.SlowMs;
                acc.FreezeCountSum += c.FreezeCount;
                acc.FreezeMsSum += c.FreezeMs;
                acc.ChargeCountSum += c.ChargeCount;
                acc.ChargeMsSum += c.ChargeMs;
                acc.FlyingChangeSum += c.FlyingChangeCount;
                acc.DestroySum += c.DestroyCount;
            }

            for (int ei = 0; ei < smp.Edges.Length; ei++)
            {
                var e = smp.Edges[ei];
                if (e.SourceSide != sideFilter && e.TargetSide != sideFilter)
                    continue;
                var key = (e.SourceCardId, e.TargetCardId, e.EffectType);
                if (!edgeAccs.TryGetValue(key, out var eAcc))
                {
                    eAcc = new EdgeAggregateAcc
                    {
                        SourceCardId = e.SourceCardId,
                        TargetCardId = e.TargetCardId,
                        SourceSide = e.SourceSide,
                        TargetSide = e.TargetSide,
                        EffectType = e.EffectType
                    };
                    edgeAccs[key] = eAcc;
                }
                eAcc.CountSum += e.Count;
                eAcc.ValueSum += e.TotalValue;
                eAcc.DurationMsSum += e.TotalDurationMs;
                eAcc.FirstTimeMsSum += e.FirstTimeMs;
                eAcc.ObservedSamples++;
            }
        }

        var edges = FinalizeEdges(edgeAccs, cardMeta, sampleCount);
        var outgoingByCard = new Dictionary<string, List<AveragedCausalEdge>>(StringComparer.Ordinal);
        var incomingByCard = new Dictionary<string, List<AveragedCausalEdge>>(StringComparer.Ordinal);
        for (int i = 0; i < edges.Count; i++)
        {
            var e = edges[i];
            if (!outgoingByCard.TryGetValue(e.SourceCardId, out var ol))
            {
                ol = new List<AveragedCausalEdge>(4);
                outgoingByCard[e.SourceCardId] = ol;
            }
            ol.Add(e);

            if (!incomingByCard.TryGetValue(e.TargetCardId, out var il))
            {
                il = new List<AveragedCausalEdge>(4);
                incomingByCard[e.TargetCardId] = il;
            }
            il.Add(e);
        }

        var cards = new List<CardAnalyticsSummary>(cardAccs.Count);
        foreach (var acc in cardAccs.Values)
        {
            cardMeta.TryGetValue(acc.InstanceId, out var meta);
            var avgCastBuckets = new double[buckets];
            for (int b = 0; b < buckets; b++)
                avgCastBuckets[b] = Math.Round(acc.CastBucketsSum[b] / sampleCount, 3);

            outgoingByCard.TryGetValue(acc.InstanceId, out var outList);
            incomingByCard.TryGetValue(acc.InstanceId, out var inList);

            cards.Add(new CardAnalyticsSummary
            {
                InstanceId = acc.InstanceId,
                TemplateId = !string.IsNullOrEmpty(acc.TemplateId) ? acc.TemplateId : meta.TemplateId,
                CardName = !string.IsNullOrEmpty(meta.CardName) ? meta.CardName : (acc.TemplateId ?? acc.InstanceId),
                SideIndex = acc.SideIndex,
                IsSkill = acc.IsSkill || meta.IsSkill,
                StartSlot = !string.IsNullOrEmpty(meta.TemplateId) ? meta.StartSlot : -1,
                Tier = meta.Tier,
                Enchantment = meta.Enchantment,
                AvgFirstCastMs = acc.FirstCastObservedSamples > 0
                    ? Math.Round(acc.FirstCastMsSum / acc.FirstCastObservedSamples, 1)
                    : null,
                AvgCastCount = Math.Round(acc.CastCountSum / sampleCount, 2),
                AvgCastBuckets = avgCastBuckets,
                AvgDirectDamage = Math.Round(acc.DirectDamageSum / sampleCount, 2),
                Damage15 = Math.Round(acc.Damage15Sum / sampleCount, 2),
                Damage30 = Math.Round(acc.Damage30Sum / sampleCount, 2),
                Damage45 = Math.Round(acc.Damage45Sum / sampleCount, 2),
                AvgShieldAbsorbedDamage = Math.Round(acc.ShieldAbsorbedSum / sampleCount, 2),
                AvgHpDamage = Math.Round(acc.HpDamageSum / sampleCount, 2),
                AvgShieldGained = Math.Round(acc.ShieldGainedSum / sampleCount, 2),
                AvgHealthMaxGain = Math.Round(acc.HealthMaxGainSum / sampleCount, 2),
                AvgEffectiveHeal = Math.Round(acc.EffectiveHealSum / sampleCount, 2),
                AvgEffectiveLifesteal = Math.Round(acc.EffectiveLifestealSum / sampleCount, 2),
                Defense15 = Math.Round(acc.Defense15Sum / sampleCount, 2),
                Defense30 = Math.Round(acc.Defense30Sum / sampleCount, 2),
                Defense45 = Math.Round(acc.Defense45Sum / sampleCount, 2),
                AvgBurnApplied = Math.Round(acc.BurnAppliedSum / sampleCount, 2),
                AvgPoisonApplied = Math.Round(acc.PoisonAppliedSum / sampleCount, 2),
                AvgRegenApplied = Math.Round(acc.RegenAppliedSum / sampleCount, 2),
                AvgHasteCount = Math.Round(acc.HasteCountSum / sampleCount, 2),
                AvgHasteMs = Math.Round(acc.HasteMsSum / sampleCount, 1),
                AvgSlowCount = Math.Round(acc.SlowCountSum / sampleCount, 2),
                AvgSlowMs = Math.Round(acc.SlowMsSum / sampleCount, 1),
                AvgFreezeCount = Math.Round(acc.FreezeCountSum / sampleCount, 2),
                AvgFreezeMs = Math.Round(acc.FreezeMsSum / sampleCount, 1),
                AvgChargeCount = Math.Round(acc.ChargeCountSum / sampleCount, 2),
                AvgChargeMs = Math.Round(acc.ChargeMsSum / sampleCount, 1),
                AvgFlyingChangeCount = Math.Round(acc.FlyingChangeSum / sampleCount, 2),
                AvgDestroyCount = Math.Round(acc.DestroySum / sampleCount, 2),
                OutgoingEdges = outList ?? new List<AveragedCausalEdge>(0),
                IncomingEdges = inList ?? new List<AveragedCausalEdge>(0)
            });
        }

        cards.Sort(static (a, b) =>
        {
            int skillCmp = a.IsSkill.CompareTo(b.IsSkill);
            if (skillCmp != 0) return skillCmp;
            int slotCmp = a.StartSlot.CompareTo(b.StartSlot);
            if (slotCmp != 0) return slotCmp;
            return string.CompareOrdinal(a.InstanceId, b.InstanceId);
        });

        return new SideAggregation
        {
            TotalDamageCurve = totalDmgCurve,
            DirectDamageCurve = directCurve,
            BurnDamageCurve = burnCurve,
            PoisonDamageCurve = poisonCurve,
            DamageP10Curve = dmgP10,
            DamageP50Curve = dmgP50,
            DamageP90Curve = dmgP90,
            TotalDefenseCurve = totalDefCurve,
            ShieldCurve = shieldCurve,
            HealthMaxGainCurve = hpMaxCurve,
            EffectiveHealCurve = healCurve,
            EffectiveRegenCurve = regenCurve,
            EffectiveLifestealCurve = lsCurve,
            DefenseP10Curve = defP10,
            DefenseP50Curve = defP50,
            DefenseP90Curve = defP90,
            AvgTotalDamage = Math.Round((tDir + tBurn + tPoi) / sampleCount, 2),
            AvgDirectDamage = Math.Round(tDir / sampleCount, 2),
            AvgBurnDamage = Math.Round(tBurn / sampleCount, 2),
            AvgPoisonDamage = Math.Round(tPoi / sampleCount, 2),
            AvgShieldAbsorbedDamage = Math.Round(tAbs / sampleCount, 2),
            AvgHpDamage = Math.Round(tHpDmg / sampleCount, 2),
            AvgTotalDefense = Math.Round((tSh + tHpMax + tHeal + tReg + tLs) / sampleCount, 2),
            AvgShield = Math.Round(tSh / sampleCount, 2),
            AvgHealthMaxGain = Math.Round(tHpMax / sampleCount, 2),
            AvgEffectiveHeal = Math.Round(tHeal / sampleCount, 2),
            AvgEffectiveRegen = Math.Round(tReg / sampleCount, 2),
            AvgEffectiveLifesteal = Math.Round(tLs / sampleCount, 2),
            AvgRawHeal = Math.Round(tRawHeal / sampleCount, 2),
            AvgRawRegen = Math.Round(tRawReg / sampleCount, 2),
            AvgRawLifesteal = Math.Round(tRawLs / sampleCount, 2),
            Control = new AveragedControlSummary
            {
                AvgSlowCount = Math.Round(slowCnt / sampleCount, 2),
                AvgSlowMs = Math.Round(slowMs / sampleCount, 1),
                AvgFreezeCount = Math.Round(freezeCnt / sampleCount, 2),
                AvgFreezeMs = Math.Round(freezeMs / sampleCount, 1),
                AvgHasteCount = Math.Round(hasteCnt / sampleCount, 2),
                AvgHasteMs = Math.Round(hasteMs / sampleCount, 1),
                AvgChargeCount = Math.Round(chargeCnt / sampleCount, 2),
                AvgChargeMs = Math.Round(chargeMs / sampleCount, 1),
                AvgFlyingChangeCount = Math.Round(flyCnt / sampleCount, 2),
                AvgDestroyCount = Math.Round(destCnt / sampleCount, 2)
            },
            Cards = cards,
            CausalEdges = edges
        };
    }

    private static List<AveragedCausalEdge> MergeAllCausalEdges(
        BoardSampleRecord[] samplesWithAllEdges,
        Dictionary<string, CardMeta> cardMeta,
        int sampleCount)
    {
        var edgeAccs = new Dictionary<(string, string, CombatCausalEffectType), EdgeAggregateAcc>();
        for (int i = 0; i < samplesWithAllEdges.Length; i++)
        {
            var edges = samplesWithAllEdges[i].Edges;
            for (int ei = 0; ei < edges.Length; ei++)
            {
                var e = edges[ei];
                var key = (e.SourceCardId, e.TargetCardId, e.EffectType);
                if (!edgeAccs.TryGetValue(key, out var acc))
                {
                    acc = new EdgeAggregateAcc
                    {
                        SourceCardId = e.SourceCardId,
                        TargetCardId = e.TargetCardId,
                        SourceSide = e.SourceSide,
                        TargetSide = e.TargetSide,
                        EffectType = e.EffectType
                    };
                    edgeAccs[key] = acc;
                }
                acc.CountSum += e.Count;
                acc.ValueSum += e.TotalValue;
                acc.DurationMsSum += e.TotalDurationMs;
                acc.FirstTimeMsSum += e.FirstTimeMs;
                acc.ObservedSamples++;
            }
        }
        return FinalizeEdges(edgeAccs, cardMeta, sampleCount);
    }

    private static List<AveragedCausalEdge> FinalizeEdges(
        Dictionary<(string, string, CombatCausalEffectType), EdgeAggregateAcc> edgeAccs,
        Dictionary<string, CardMeta> cardMeta,
        int sampleCount)
    {
        var list = new List<AveragedCausalEdge>(edgeAccs.Count);
        foreach (var acc in edgeAccs.Values)
        {
            cardMeta.TryGetValue(acc.SourceCardId, out var sm);
            cardMeta.TryGetValue(acc.TargetCardId, out var tm);
            list.Add(new AveragedCausalEdge
            {
                SourceCardId = acc.SourceCardId,
                TargetCardId = acc.TargetCardId,
                SourceCardName = !string.IsNullOrEmpty(sm.CardName) ? sm.CardName : acc.SourceCardId,
                TargetCardName = !string.IsNullOrEmpty(tm.CardName) ? tm.CardName : acc.TargetCardId,
                SourceSide = acc.SourceSide,
                TargetSide = acc.TargetSide,
                EffectType = acc.EffectType,
                AvgCount = Math.Round(acc.CountSum / sampleCount, 2),
                AvgValue = Math.Round(acc.ValueSum / sampleCount, 2),
                AvgDurationMs = Math.Round(acc.DurationMsSum / sampleCount, 1),
                AvgFirstTimeMs = acc.ObservedSamples > 0 ? Math.Round(acc.FirstTimeMsSum / acc.ObservedSamples, 1) : 0
            });
        }
        list.Sort(static (a, b) =>
        {
            int c = b.AvgCount.CompareTo(a.AvgCount);
            if (c != 0) return c;
            int d = b.AvgDurationMs.CompareTo(a.AvgDurationMs);
            if (d != 0) return d;
            int v = b.AvgValue.CompareTo(a.AvgValue);
            if (v != 0) return v;
            int s = string.CompareOrdinal(a.SourceCardId, b.SourceCardId);
            if (s != 0) return s;
            int t = string.CompareOrdinal(a.TargetCardId, b.TargetCardId);
            if (t != 0) return t;
            return a.EffectType.CompareTo(b.EffectType);
        });
        return list;
    }

    private static Dictionary<string, CardMeta> BuildCardMetaLookup(PlayerState side, int sideIndex)
    {
        var map = new Dictionary<string, CardMeta>(StringComparer.Ordinal);
        MergeCardMetaLookup(map, side, sideIndex);
        return map;
    }

    private static void MergeCardMetaLookup(Dictionary<string, CardMeta> map, PlayerState side, int sideIndex)
    {
        void AddList(List<CardInstance> cards, bool isSkill)
        {
            for (int i = 0; i < cards.Count; i++)
            {
                var c = cards[i];
                string name = c.Template.Localization?.Title?.Text
                              ?? (!string.IsNullOrWhiteSpace(c.Template.InternalName) ? c.Template.InternalName : c.Template.Id);
                map[c.InstanceId] = new CardMeta(
                    TemplateId: c.Template.Id,
                    CardName: name,
                    SideIndex: sideIndex,
                    IsSkill: isSkill || string.Equals(c.Template.Type, "Skill", StringComparison.OrdinalIgnoreCase),
                    StartSlot: c.StartSlot,
                    Tier: c.Tier.ToString(),
                    Enchantment: c.Enchantment);
            }
        }

        AddList(side.Hand.Cards, isSkill: false);
        AddList(side.Skills, isSkill: true);
        AddList(side.SocketEffects, isSkill: false);
    }

    internal static double ComputePercentile(double[] sortedValues, double percentile01)
    {
        if (sortedValues.Length == 0) return 0.0;
        if (sortedValues.Length == 1) return sortedValues[0];
        double p = Math.Clamp(percentile01, 0.0, 1.0);
        double pos = p * (sortedValues.Length - 1);
        int lo = (int)Math.Floor(pos);
        int hi = (int)Math.Ceiling(pos);
        if (lo == hi) return sortedValues[lo];
        return sortedValues[lo] + (sortedValues[hi] - sortedValues[lo]) * (pos - lo);
    }
}

// =============================================================================
// 选项与返回结果数据模型（全部支持 camelCase JSON 序列化，供服务端与客户端共用）
// =============================================================================

/// <summary>木桩盘面分析选项。</summary>
public sealed class BoardAnalysisOptions
{
    public int TargetHealth { get; init; } = CombatAnalyticsEngine.DefaultDummyTargetHealth;
    public int SampleCount { get; init; } = 20;
    public int BaseSeed { get; init; } = 1001;
    public int HorizonMs { get; init; } = CombatMetricsSink.HorizonMs;
    /// <summary>木桩分析是否开启沙暴（默认 false 以获取纯净无反击输出曲线；开启后可用于评估沙暴期有效治疗/生存）。</summary>
    public bool SandstormEnabled { get; init; } = false;
    public string CombatType { get; init; } = "PVE";
    public CombatModifiers? Modifiers { get; init; }
    public int? MaxDegreeOfParallelism { get; init; }
    public IReadOnlyDictionary<string, MechanicDefinition>? MechanicDefinitionsOverride { get; init; }
    public IReadOnlyList<ICombatPipelineInterceptor>? PipelineInterceptorsOverride { get; init; }
}

/// <summary>单只野怪模拟输入描述（支持直接传 <see cref="MonsterTemplate"/> 或预先构筑的 <see cref="PlayerState"/>）。</summary>
public sealed class MonsterChoiceInput
{
    public string MonsterId { get; init; } = string.Empty;
    public string MonsterName { get; init; } = string.Empty;
    public MonsterTemplate? Template { get; init; }
    public PlayerState? PrebuiltState { get; init; }
    public CombatModifiers? ModifiersOverride { get; init; }

    public static MonsterChoiceInput FromTemplate(MonsterTemplate template, CombatModifiers? modifiersOverride = null)
    {
        ArgumentNullException.ThrowIfNull(template);
        return new MonsterChoiceInput
        {
            MonsterId = template.Id,
            MonsterName = !string.IsNullOrWhiteSpace(template.InternalName) ? template.InternalName : template.Id,
            Template = template,
            ModifiersOverride = modifiersOverride
        };
    }

    public static MonsterChoiceInput FromPlayerState(
        string monsterId,
        string monsterName,
        PlayerState state,
        CombatModifiers? modifiersOverride = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        return new MonsterChoiceInput
        {
            MonsterId = monsterId,
            MonsterName = monsterName,
            PrebuiltState = state,
            ModifiersOverride = modifiersOverride
        };
    }
}

/// <summary>野怪三选一战前胜率分析选项。</summary>
public sealed class MonsterAnalysisOptions
{
    public int SampleCount { get; init; } = 50;
    public int SeedOffset { get; init; } = 0;
    public int BaseSeed { get; init; } = 1337;
    public bool SandstormEnabled { get; init; } = true;
    public CombatModifiers? Modifiers { get; init; }
    public int? MaxDegreeOfParallelism { get; init; }
    public IReadOnlyDictionary<string, MechanicDefinition>? MechanicDefinitionsOverride { get; init; }
    public IReadOnlyList<ICombatPipelineInterceptor>? PipelineInterceptorsOverride { get; init; }
}

/// <summary>竞技场 100 场对战模拟选项。</summary>
public sealed class ArenaMatchupOptions
{
    public int SampleCount { get; init; } = 100;
    public int BaseSeed { get; init; } = 2026;
    public string CombatType { get; init; } = "PVP";
    public bool SandstormEnabled { get; init; } = true;
    public CombatModifiers? Modifiers { get; init; }
    public bool IncludeRepresentativeCombat { get; init; } = true;
    public bool RepresentativeRecordTimeline { get; init; } = true;
    public int RepresentativeTimelineSampleIntervalMs { get; init; } = CombatSimulator.TickMs;
    public int? MaxDegreeOfParallelism { get; init; }
    public IReadOnlyDictionary<string, MechanicDefinition>? MechanicDefinitionsOverride { get; init; }
    public IReadOnlyList<ICombatPipelineInterceptor>? PipelineInterceptorsOverride { get; init; }
}

/// <summary>多场平均控制统计。</summary>
public sealed class AveragedControlSummary
{
    public double AvgSlowCount { get; init; }
    public double AvgSlowMs { get; init; }
    public double AvgFreezeCount { get; init; }
    public double AvgFreezeMs { get; init; }
    public double AvgHasteCount { get; init; }
    public double AvgHasteMs { get; init; }
    public double AvgChargeCount { get; init; }
    public double AvgChargeMs { get; init; }
    public double AvgFlyingChangeCount { get; init; }
    public double AvgDestroyCount { get; init; }
}

/// <summary>多场平均因果触发聚合边。</summary>
public sealed class AveragedCausalEdge
{
    public string SourceCardId { get; init; } = string.Empty;
    public string TargetCardId { get; init; } = string.Empty;
    public string SourceCardName { get; init; } = string.Empty;
    public string TargetCardName { get; init; } = string.Empty;
    public int SourceSide { get; init; }
    public int TargetSide { get; init; }
    public CombatCausalEffectType EffectType { get; init; }
    public double AvgCount { get; init; }
    public double AvgValue { get; init; }
    public double AvgDurationMs { get; init; }
    public double AvgFirstTimeMs { get; init; }
}

/// <summary>多场平均单卡统计（含 0–Xs 触发次数查询与原生 Tooltip 精简摘要生成）。</summary>
public sealed class CardAnalyticsSummary
{
    public string InstanceId { get; init; } = string.Empty;
    public string? TemplateId { get; init; }
    public string CardName { get; init; } = string.Empty;
    public int SideIndex { get; init; }
    public bool IsSkill { get; init; }
    public int StartSlot { get; init; } = -1;
    public string? Tier { get; init; }
    public string? Enchantment { get; init; }

    public double? AvgFirstCastMs { get; init; }
    public double AvgCastCount { get; init; }
    /// <summary>500ms × 120 桶场均施放次数，供零二次模拟瞬时查询任意 0–Xs 触发次数。</summary>
    public double[] AvgCastBuckets { get; init; } = Array.Empty<double>();

    public double AvgDirectDamage { get; init; }
    public double Damage15 { get; init; }
    public double Damage30 { get; init; }
    public double Damage45 { get; init; }
    public double AvgShieldAbsorbedDamage { get; init; }
    public double AvgHpDamage { get; init; }
    public double AvgShieldGained { get; init; }
    public double AvgHealthMaxGain { get; init; }
    public double AvgEffectiveHeal { get; init; }
    public double AvgEffectiveLifesteal { get; init; }
    public double Defense15 { get; init; }
    public double Defense30 { get; init; }
    public double Defense45 { get; init; }
    public double AvgBurnApplied { get; init; }
    public double AvgPoisonApplied { get; init; }
    public double AvgRegenApplied { get; init; }

    public double AvgHasteCount { get; init; }
    public double AvgHasteMs { get; init; }
    public double AvgSlowCount { get; init; }
    public double AvgSlowMs { get; init; }
    public double AvgFreezeCount { get; init; }
    public double AvgFreezeMs { get; init; }
    public double AvgChargeCount { get; init; }
    public double AvgChargeMs { get; init; }
    public double AvgFlyingChangeCount { get; init; }
    public double AvgDestroyCount { get; init; }

    public List<AveragedCausalEdge> OutgoingEdges { get; init; } = new();
    public List<AveragedCausalEdge> IncomingEdges { get; init; } = new();

    [JsonIgnore]
    public double AvgDefenseTotal => AvgShieldGained + AvgHealthMaxGain + AvgEffectiveHeal + AvgEffectiveLifesteal;

    /// <summary>返回 0 至 <paramref name="horizonMs"/> 毫秒内的场均累计施放次数。</summary>
    public double GetAvgCastsUpToMs(int horizonMs)
    {
        if (AvgCastBuckets.Length == 0 || horizonMs <= 0)
            return 0.0;
        if (horizonMs >= CombatMetricsSink.HorizonMs)
            return AvgCastCount;
        int maxBucket = Math.Min(AvgCastBuckets.Length - 1, CombatMetricsSink.HorizonMsToMaxBucketInclusive(horizonMs));
        double sum = 0;
        for (int i = 0; i <= maxBucket; i++)
            sum += AvgCastBuckets[i];
        return Math.Round(sum, 2);
    }

    /// <summary>
    /// 生成面向 PC 原生 Tooltip 尾部的 1–2 行紧凑实战统计（首次发动时间、0–Xs 触发次数与主要充能/加速/减速/冰冻/治疗/伤害联动）。
    /// </summary>
    public string FormatTooltipSummary(int horizonMs = 15_000, int maxLinks = 2)
    {
        int sec = Math.Clamp(horizonMs / 1000, 1, 60);
        double casts = GetAvgCastsUpToMs(sec * 1000);
        var sb = new StringBuilder(96);

        if (AvgFirstCastMs.HasValue)
            sb.Append($"首动 {AvgFirstCastMs.Value / 1000.0:0.0}s · 0-{sec}s 触发 {casts:0.#}次");
        else if (AvgCastCount > 0)
            sb.Append($"0-{sec}s 触发 {casts:0.#}次");
        else
            sb.Append("被动/光环生效");

        if (maxLinks > 0 && (OutgoingEdges.Count > 0 || IncomingEdges.Count > 0))
        {
            int added = 0;
            for (int i = 0; i < OutgoingEdges.Count && added < maxLinks; i++)
            {
                var e = OutgoingEdges[i];
                if (e.AvgCount < 0.1) continue;
                sb.Append(" · ");
                sb.Append(FormatEffectShortZh(e.EffectType));
                sb.Append('→');
                sb.Append(e.TargetCardName);
                if (e.AvgDurationMs >= 100)
                    sb.Append($" {e.AvgDurationMs / 1000.0:0.#}s");
                else
                    sb.Append($" ×{e.AvgCount:0.#}");
                added++;
            }
            for (int i = 0; i < IncomingEdges.Count && added < maxLinks; i++)
            {
                var e = IncomingEdges[i];
                if (e.AvgCount < 0.1) continue;
                sb.Append(" · ←");
                sb.Append(e.SourceCardName);
                sb.Append(' ');
                sb.Append(FormatEffectShortZh(e.EffectType));
                added++;
            }
        }

        return sb.ToString();
    }

    private static string FormatEffectShortZh(CombatCausalEffectType effect) => effect switch
    {
        CombatCausalEffectType.Charge => "充能",
        CombatCausalEffectType.Haste => "加速",
        CombatCausalEffectType.Slow => "减速",
        CombatCausalEffectType.Freeze => "冰冻",
        CombatCausalEffectType.Damage => "伤害",
        CombatCausalEffectType.Shield => "护盾",
        CombatCausalEffectType.Heal => "治疗",
        CombatCausalEffectType.Burn => "灼烧",
        CombatCausalEffectType.Poison => "剧毒",
        CombatCausalEffectType.Regen => "再生",
        CombatCausalEffectType.Lifesteal => "吸血",
        CombatCausalEffectType.HealthMaxGain => "加血上限",
        CombatCausalEffectType.FlyingChanged => "飞行",
        CombatCausalEffectType.Destroy => "摧毁",
        CombatCausalEffectType.ForceUse => "连携触发",
        _ => "联动"
    };
}

/// <summary>木桩盘面分析结果。</summary>
public sealed class BoardAnalysisResult
{
    public string PlayerId { get; init; } = string.Empty;
    public string Hero { get; init; } = string.Empty;
    public int PlayerInitialMaxHp { get; init; }
    public int TargetHealth { get; init; }
    public int SampleCount { get; init; }
    public int BaseSeed { get; init; }
    public int HorizonMs { get; init; }
    public bool SandstormEnabled { get; init; }
    public string CombatType { get; init; } = "PVE";
    public int BucketSizeMs { get; init; } = CombatMetricsSink.BucketSizeMs;
    public int BucketCount { get; init; } = CombatMetricsSink.BucketCount;

    public double AvgDurationMs { get; init; }
    public double KillRate { get; init; }
    /// <summary>击杀目标血量木桩的平均斩杀时间（毫秒）；60s 内未能击杀则为 null。</summary>
    public double? KillTimeMs { get; init; }
    public double? MedianKillTimeMs { get; init; }
    public double? P10KillTimeMs { get; init; }
    public double? P90KillTimeMs { get; init; }

    public double[] TotalDamageCurve { get; init; } = Array.Empty<double>();
    public double[] DirectDamageCurve { get; init; } = Array.Empty<double>();
    public double[] BurnDamageCurve { get; init; } = Array.Empty<double>();
    public double[] PoisonDamageCurve { get; init; } = Array.Empty<double>();
    public double[] DamageP10Curve { get; init; } = Array.Empty<double>();
    public double[] DamageP50Curve { get; init; } = Array.Empty<double>();
    public double[] DamageP90Curve { get; init; } = Array.Empty<double>();

    public double[] TotalDefenseCurve { get; init; } = Array.Empty<double>();
    public double[] ShieldCurve { get; init; } = Array.Empty<double>();
    public double[] HealthMaxGainCurve { get; init; } = Array.Empty<double>();
    public double[] EffectiveHealCurve { get; init; } = Array.Empty<double>();
    public double[] EffectiveRegenCurve { get; init; } = Array.Empty<double>();
    public double[] EffectiveLifestealCurve { get; init; } = Array.Empty<double>();
    public double[] DefenseP10Curve { get; init; } = Array.Empty<double>();
    public double[] DefenseP50Curve { get; init; } = Array.Empty<double>();
    public double[] DefenseP90Curve { get; init; } = Array.Empty<double>();

    public double AvgTotalDamage { get; init; }
    public double AvgDirectDamage { get; init; }
    public double AvgBurnDamage { get; init; }
    public double AvgPoisonDamage { get; init; }
    public double AvgShieldAbsorbedDamage { get; init; }
    public double AvgHpDamage { get; init; }

    public double AvgTotalDefense { get; init; }
    public double AvgShield { get; init; }
    public double AvgHealthMaxGain { get; init; }
    public double AvgEffectiveHeal { get; init; }
    public double AvgEffectiveRegen { get; init; }
    public double AvgEffectiveLifesteal { get; init; }
    public double AvgRawHeal { get; init; }
    public double AvgRawRegen { get; init; }
    public double AvgRawLifesteal { get; init; }

    public AveragedControlSummary Control { get; init; } = new();
    public List<CardAnalyticsSummary> Cards { get; init; } = new();
    public List<AveragedCausalEdge> CausalEdges { get; init; } = new();

    [JsonIgnore]
    public CombatModifiers? AppliedModifiers { get; init; }

    public double ElapsedMs { get; init; }

    /// <summary>
    /// 零二次模拟估算平均累计伤害曲线与任意目标血量基准线 <paramref name="referenceTargetHp"/> 的斩杀交点毫秒（桶内线性插值）。
    /// </summary>
    public double? EstimateKillTimeMsForTargetHp(double referenceTargetHp)
    {
        if (referenceTargetHp <= 0 || TotalDamageCurve.Length == 0)
            return null;
        for (int i = 0; i < TotalDamageCurve.Length; i++)
        {
            double cur = TotalDamageCurve[i];
            if (cur >= referenceTargetHp)
            {
                double prev = i > 0 ? TotalDamageCurve[i - 1] : 0.0;
                double span = cur - prev;
                double frac = span > 1e-9 ? Math.Clamp((referenceTargetHp - prev) / span, 0.0, 1.0) : 1.0;
                return Math.Round((i + frac) * BucketSizeMs, 1);
            }
        }
        return null;
    }

    /// <summary>读取指定毫秒时点（0..60000）上的平均累计伤害与防御快照。</summary>
    public (double Damage, double Defense) SampleAtMs(int horizonMs)
    {
        if (TotalDamageCurve.Length == 0 || horizonMs <= 0)
            return (0, 0);
        int idx = Math.Clamp(CombatMetricsSink.HorizonMsToMaxBucketInclusive(horizonMs), 0, TotalDamageCurve.Length - 1);
        double dmg = TotalDamageCurve[idx];
        double def = idx < TotalDefenseCurve.Length ? TotalDefenseCurve[idx] : 0;
        return (dmg, def);
    }
}

/// <summary>单只野怪模拟中，玩家某张未完成战斗推进型任务卡的完成率与预计值/峰值预览。</summary>
public sealed class MonsterQuestPreviewResult
{
    public string CardInstanceId { get; init; } = string.Empty;
    public string CardTemplateId { get; init; } = string.Empty;
    public string CardName { get; init; } = string.Empty;
    public string QuestKey { get; init; } = string.Empty;
    public string QuestLabel { get; init; } = string.Empty;
    public bool IsAttributeThreshold { get; init; }
    public double CompletionRatePct { get; init; }
    public double CurrentValue { get; init; }
    public double ProjectedValue { get; init; }
    public double TargetValue { get; init; }
    public bool LikelyCompletes { get; init; }

    [JsonIgnore] public int CompletedSamples { get; init; }
    [JsonIgnore] public double SumProjectedValue { get; init; }
}

/// <summary>单只野怪的战前胜率分析结果。</summary>
public sealed class MonsterMatchupResult
{
    public string MonsterId { get; init; } = string.Empty;
    public string MonsterName { get; init; } = string.Empty;
    public int MonsterMaxHp { get; init; }
    public int SampleCount { get; init; }
    public int SeedOffset { get; init; }
    public int Wins { get; init; }
    public int Losses { get; init; }
    public int Draws { get; init; }
    public int SimultaneousDeaths { get; init; }
    public int Timeouts { get; init; }
    public double WinRate { get; init; }
    public double AvgDurationMs { get; init; }
    public double AvgPlayerRemainingHp { get; init; }
    public double AvgPlayerRemainingHpOnWin { get; init; }
    public double AvgMonsterRemainingHp { get; init; }
    public double AvgPlayerDamageDealt { get; init; }
    public double AvgMonsterDamageDealt { get; init; }
    public double AvgPlayerShieldGained { get; init; }
    public double ElapsedMs { get; init; }

    /// <summary>玩家存在未完成战斗任务卡时的完成率与预计值/峰值预览；无未完成战斗任务卡时恒为 null。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<MonsterQuestPreviewResult>? QuestPreviews { get; init; }

    // 精确累计和，供 MergeMonsterSamples 做零舍入误差追加合并
    [JsonIgnore] public double SumDurationMs { get; init; }
    [JsonIgnore] public double SumPlayerRemainingHp { get; init; }
    [JsonIgnore] public double SumPlayerRemainingHpOnWin { get; init; }
    [JsonIgnore] public double SumMonsterRemainingHp { get; init; }
    [JsonIgnore] public double SumPlayerDamageDealt { get; init; }
    [JsonIgnore] public double SumMonsterDamageDealt { get; init; }
    [JsonIgnore] public double SumPlayerShieldGained { get; init; }
}

/// <summary>野怪三选一批量模拟汇总结果。</summary>
public sealed class MonsterChoicesAnalysisResult
{
    public IReadOnlyList<MonsterMatchupResult> Choices { get; init; } = Array.Empty<MonsterMatchupResult>();
    public double TotalElapsedMs { get; init; }
}

/// <summary>候选预览中单卡变化类型。</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum CardPreviewChangeKind
{
    Added = 0,
    Removed = 1,
    Modified = 2,
    Unchanged = 3
}

/// <summary>候选预览单卡带符号差值。</summary>
public sealed class CardPreviewDelta
{
    public string InstanceId { get; init; } = string.Empty;
    public string? TemplateId { get; init; }
    public string CardName { get; init; } = string.Empty;
    public bool IsSkill { get; init; }
    public CardPreviewChangeKind ChangeKind { get; init; }
    public double CastCountDelta { get; init; }
    public double? FirstCastMsDelta { get; init; }
    public double DamageDelta { get; init; }
    public double DefenseDelta { get; init; }
    public int CausalEdgeCountDelta { get; init; }
}

/// <summary>候选预览因果触发边带符号差值。</summary>
public sealed class CausalEdgePreviewDelta
{
    public string SourceCardId { get; init; } = string.Empty;
    public string TargetCardId { get; init; } = string.Empty;
    public string SourceCardName { get; init; } = string.Empty;
    public string TargetCardName { get; init; } = string.Empty;
    public CombatCausalEffectType EffectType { get; init; }
    public double BaselineAvgCount { get; init; }
    public double CandidateAvgCount { get; init; }
    public double AvgCountDelta { get; init; }
    public double AvgValueDelta { get; init; }
    public double AvgDurationMsDelta { get; init; }
}

/// <summary>候选预览结果（紫红预览曲线 + 全量带符号差值）。</summary>
public sealed class CandidatePreviewResult
{
    public BoardAnalysisResult Baseline { get; init; } = new();
    public BoardAnalysisResult Candidate { get; init; } = new();

    public double[] TotalDamageDeltaCurve { get; init; } = Array.Empty<double>();
    public double[] TotalDefenseDeltaCurve { get; init; } = Array.Empty<double>();

    public double FinalDamageDelta { get; init; }
    public double FinalDamageDeltaPct { get; init; }
    public double FinalDefenseDelta { get; init; }
    public double FinalDefenseDeltaPct { get; init; }
    /// <summary>斩杀时间差（Candidate - Baseline，毫秒；负值表示斩杀更快/更优）。</summary>
    public double? KillTimeDeltaMs { get; init; }
    public double KillRateDelta { get; init; }

    public double ControlSlowMsDelta { get; init; }
    public double ControlFreezeMsDelta { get; init; }
    public double ControlFlyingChangeDelta { get; init; }
    public double ControlDestroyDelta { get; init; }

    public List<CardPreviewDelta> CardDeltas { get; init; } = new();
    public List<CausalEdgePreviewDelta> CausalEdgeDeltas { get; init; } = new();

    /// <summary>获取任意 0–Xs 观察时点上的带符号伤害/防御差值。</summary>
    public (double DamageDelta, double DefenseDelta, double BaselineDamage, double CandidateDamage, double BaselineDefense, double CandidateDefense) GetDeltaAtMs(int horizonMs)
    {
        var (bDmg, bDef) = Baseline.SampleAtMs(horizonMs);
        var (cDmg, cDef) = Candidate.SampleAtMs(horizonMs);
        return (Math.Round(cDmg - bDmg, 2), Math.Round(cDef - bDef, 2), bDmg, cDmg, bDef, cDef);
    }
}

/// <summary>竞技场单侧 100 场平均/分位对比曲线与单卡贡献摘要。</summary>
public sealed class ArenaSideAnalytics
{
    public string PlayerId { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string Hero { get; init; } = string.Empty;
    public int InitialMaxHp { get; init; }

    public double[] TotalDamageCurve { get; init; } = Array.Empty<double>();
    public double[] DirectDamageCurve { get; init; } = Array.Empty<double>();
    public double[] BurnDamageCurve { get; init; } = Array.Empty<double>();
    public double[] PoisonDamageCurve { get; init; } = Array.Empty<double>();
    public double[] DamageP10Curve { get; init; } = Array.Empty<double>();
    public double[] DamageP50Curve { get; init; } = Array.Empty<double>();
    public double[] DamageP90Curve { get; init; } = Array.Empty<double>();

    public double[] TotalDefenseCurve { get; init; } = Array.Empty<double>();
    public double[] ShieldCurve { get; init; } = Array.Empty<double>();
    public double[] HealthMaxGainCurve { get; init; } = Array.Empty<double>();
    public double[] EffectiveHealCurve { get; init; } = Array.Empty<double>();
    public double[] EffectiveRegenCurve { get; init; } = Array.Empty<double>();
    public double[] EffectiveLifestealCurve { get; init; } = Array.Empty<double>();
    public double[] DefenseP10Curve { get; init; } = Array.Empty<double>();
    public double[] DefenseP50Curve { get; init; } = Array.Empty<double>();
    public double[] DefenseP90Curve { get; init; } = Array.Empty<double>();

    public double AvgTotalDamage { get; init; }
    public double AvgDirectDamage { get; init; }
    public double AvgBurnDamage { get; init; }
    public double AvgPoisonDamage { get; init; }
    public double AvgShieldAbsorbedDamage { get; init; }
    public double AvgHpDamage { get; init; }

    public double AvgTotalDefense { get; init; }
    public double AvgShield { get; init; }
    public double AvgHealthMaxGain { get; init; }
    public double AvgEffectiveHeal { get; init; }
    public double AvgEffectiveRegen { get; init; }
    public double AvgEffectiveLifesteal { get; init; }

    public AveragedControlSummary Control { get; init; } = new();
    public List<CardAnalyticsSummary> Cards { get; init; } = new();
}

/// <summary>竞技场 100 场对比分析完整结果（含 1 场代表性完整 CombatResult 与因果拓扑）。</summary>
public sealed class ArenaMatchupResult
{
    public int SampleCount { get; init; }
    public int SideAWins { get; init; }
    public int SideBWins { get; init; }
    public int Draws { get; init; }
    public int SimultaneousDeaths { get; init; }
    public int Timeouts { get; init; }
    public double SideAWinRate { get; init; }
    public double SideBWinRate { get; init; }

    public double AvgDurationMs { get; init; }
    public double MedianDurationMs { get; init; }
    public double MinDurationMs { get; init; }
    public double MaxDurationMs { get; init; }
    public double P10DurationMs { get; init; }
    public double P90DurationMs { get; init; }
    public double AvgSideARemainingHp { get; init; }
    public double AvgSideBRemainingHp { get; init; }

    public int BucketSizeMs { get; init; } = CombatMetricsSink.BucketSizeMs;
    public int BucketCount { get; init; } = CombatMetricsSink.BucketCount;

    public ArenaSideAnalytics SideA { get; init; } = new();
    public ArenaSideAnalytics SideB { get; init; } = new();
    public List<AveragedCausalEdge> CausalEdges { get; init; } = new();

    public int? RepresentativeSeed { get; init; }
    [JsonIgnore]
    public CombatResult? RepresentativeCombat { get; init; }
    public CombatMetricsSummary? RepresentativeSummary { get; init; }
    public double ElapsedMs { get; init; }
}
