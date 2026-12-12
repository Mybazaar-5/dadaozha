using System;
using System.Collections.Generic;
using System.Threading;

namespace BazaarCore.Combat;

/// <summary>
/// 战斗因果追踪级别：线上默认 Off（零开销），离线 BazaarCli 复现排查开启 Forensic（输出逐帧触发与 SKIPPED 原因）。
/// </summary>
public enum CombatTraceLevel
{
    Off = 0,
    Forensic = 1
}

/// <summary>
/// Layer 1 核心引擎全局轻量异常计数器（无锁 Interlocked，0 堆分配，供黑匣子诊断包直接读取）。
/// 焊死在 CardTagContract / AuraEngine / SafeMath / CombatSimulator 唯一收敛中枢上。
/// </summary>
public static class CoreAnomalyCounters
{
    private static long _illegalTagBlocked;
    private static long _auraNaNDetected;
    private static long _auraNonConvergent;
    private static long _numericSanitized;
    private static long _combatBudgetHit;
    private static long _combatEventTruncated;
    private static long _combatActionCircuitBroken;
    private static long _sandstormAntiStallTriggered;

    public static void RecordIllegalTagBlocked() => Interlocked.Increment(ref _illegalTagBlocked);
    public static void RecordAuraNaN() => Interlocked.Increment(ref _auraNaNDetected);
    public static void RecordAuraNonConvergent() => Interlocked.Increment(ref _auraNonConvergent);
    public static void RecordNumericSanitized() => Interlocked.Increment(ref _numericSanitized);
    public static void RecordCombatBudgetHit() => Interlocked.Increment(ref _combatBudgetHit);
    public static void RecordCombatEventTruncated() => Interlocked.Increment(ref _combatEventTruncated);
    public static void RecordCombatActionCircuitBroken() => Interlocked.Increment(ref _combatActionCircuitBroken);
    public static void RecordSandstormAntiStall() => Interlocked.Increment(ref _sandstormAntiStallTriggered);

    public static CoreAnomalyCounterSnapshot Snapshot() => new(
        IllegalTagBlocked: Interlocked.Read(ref _illegalTagBlocked),
        AuraNaNDetected: Interlocked.Read(ref _auraNaNDetected),
        AuraNonConvergent: Interlocked.Read(ref _auraNonConvergent),
        NumericSanitized: Interlocked.Read(ref _numericSanitized),
        CombatBudgetHit: Interlocked.Read(ref _combatBudgetHit),
        CombatEventTruncated: Interlocked.Read(ref _combatEventTruncated),
        CombatActionCircuitBroken: Interlocked.Read(ref _combatActionCircuitBroken),
        SandstormAntiStallTriggered: Interlocked.Read(ref _sandstormAntiStallTriggered));
}

public sealed record CoreAnomalyCounterSnapshot(
    long IllegalTagBlocked,
    long AuraNaNDetected,
    long AuraNonConvergent,
    long NumericSanitized,
    long CombatBudgetHit,
    long CombatEventTruncated,
    long CombatActionCircuitBroken,
    long SandstormAntiStallTriggered);

/// <summary>
/// 单场战斗轻量异常采集器（零热路径堆分配，仅维护整型计数，供 CombatCheckpoint 与黑匣子 v2 直接归档）。
/// </summary>
public sealed class CombatAnomalyCollector
{
    public int StatGainBudgetHits;
    public int TickActionBudgetHits;
    public int DispatchDepthHits;
    public int IcdQueueDropped;
    public int EventTruncatedCount;
    public int NumericSanitizedCount;
    public int AuraNonConvergentCount;
    public int SandstormAntiStallTicks;
    public bool TotalActionCircuitBroken;
    public int TotalActionsExecuted;

    public bool HasAnyAnomaly =>
        StatGainBudgetHits > 0
        || TickActionBudgetHits > 0
        || DispatchDepthHits > 0
        || IcdQueueDropped > 0
        || EventTruncatedCount > 0
        || NumericSanitizedCount > 0
        || AuraNonConvergentCount > 0
        || TotalActionCircuitBroken;

    public List<string> ToAnomalyCodes()
    {
        var codes = new List<string>();
        if (StatGainBudgetHits > 0 || TickActionBudgetHits > 0 || DispatchDepthHits > 0 || IcdQueueDropped > 0 || TotalActionCircuitBroken)
            codes.Add("COMBAT_BUDGET_HIT");
        if (AuraNonConvergentCount > 0)
            codes.Add("COMBAT_AURA_NON_CONVERGENT");
        if (NumericSanitizedCount > 0)
            codes.Add("COMBAT_NUMERIC_SANITIZED");
        if (EventTruncatedCount > 0)
            codes.Add("COMBAT_EVENT_TRUNCATED");
        return codes;
    }

    public CombatAnomalySummary ToSummary() => new(
        StatGainBudgetHits,
        TickActionBudgetHits,
        DispatchDepthHits,
        IcdQueueDropped,
        EventTruncatedCount,
        NumericSanitizedCount,
        AuraNonConvergentCount,
        SandstormAntiStallTicks,
        TotalActionCircuitBroken,
        TotalActionsExecuted,
        ToAnomalyCodes());
}

public sealed record CombatAnomalySummary(
    int StatGainBudgetHits,
    int TickActionBudgetHits,
    int DispatchDepthHits,
    int IcdQueueDropped,
    int EventTruncatedCount,
    int NumericSanitizedCount,
    int AuraNonConvergentCount,
    int SandstormAntiStallTicks,
    bool TotalActionCircuitBroken,
    int TotalActionsExecuted,
    List<string> AnomalyCodes);

/// <summary>
/// 离线法医级战斗因果追踪记录（记录 EXECUTED 与 SKIPPED 精确原因）。
/// </summary>
public readonly record struct ForensicTraceEntry(
    int TimeMs,
    string Side,
    string CardInstanceId,
    string CardTitle,
    string AbilityId,
    string TriggerType,
    string Decision,
    string Reason);

public interface ICombatForensicSink
{
    void Record(in ForensicTraceEntry entry);
}

public sealed class ListCombatForensicSink : ICombatForensicSink
{
    public List<ForensicTraceEntry> Entries { get; } = new();
    private readonly int _maxEntries;

    public ListCombatForensicSink(int maxEntries = 20_000)
    {
        _maxEntries = Math.Max(100, maxEntries);
    }

    public void Record(in ForensicTraceEntry entry)
    {
        if (Entries.Count < _maxEntries)
            Entries.Add(entry);
    }
}
