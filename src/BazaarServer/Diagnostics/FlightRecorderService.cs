using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using BazaarCore.Combat;
using BazaarCore.Models;
using BazaarServer.Game;

namespace BazaarServer.Diagnostics;

/// <summary>
/// Layer 2 服务端黑匣子飞行记录中枢（零额外局内 UI，全程后台自动落盘）：
/// 焊死在 <see cref="WireProtocolReconciler"/>、<see cref="RunEngine"/> 与 <see cref="RunSnapshotSerializer"/> 出口，
/// 自动录制轻量化 CommandTape、CombatCheckpoint（复用 RunSnapshotSerializer DTO 防漏字段）与异常事件，
/// 并在崩溃/停服时安全冲刷与滚动保留（最多 50 局 / 15 MB）。
/// </summary>
public sealed class FlightRecorderService
{
    public const int MaxRetainedRunFiles = 50;
    public const long MaxTotalDirectoryBytes = 15L * 1024L * 1024L;
    private const int MaxInMemoryAnomaliesPerRun = 64;
    private const int MaxInMemoryTapePerRun = 160;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };

    /// <summary>全局当前实例，供 WireProtocolReconciler / RunSnapshotSerializer 等静态中枢零侵入调用。</summary>
    public static FlightRecorderService? Current { get; set; }

    private readonly string _flightLogsDir;
    private readonly ConcurrentDictionary<string, RunFlightBuffer> _runs = new(StringComparer.Ordinal);
    private readonly object _diskLock = new();
    private string? _lastActiveRunId;

    public string FlightLogsDir => _flightLogsDir;
    public string? LastActiveRunId => Volatile.Read(ref _lastActiveRunId);
    /// <summary>最近 20 盘完整战斗实战日志持久化滚动仓库（重启不丢、自动轮转）。</summary>
    public RecentCombatDiagStore CombatDiagnostics { get; }

    public FlightRecorderService(string dataDir)
    {
        _flightLogsDir = Path.Combine(dataDir, "flight_logs");
        CombatDiagnostics = new RecentCombatDiagStore(Path.Combine(dataDir, "recent_combats_diag.jsonl"));
        try { Directory.CreateDirectory(_flightLogsDir); } catch { }
    }

    public sealed record FlightAnomalyEntry(
        string TimestampUtc,
        string RunId,
        string Code,
        string Message,
        object? Detail = null);

    private sealed class RunFlightBuffer
    {
        public readonly object Sync = new();
        public readonly Queue<string> RecentLines = new();
        public readonly Queue<FlightAnomalyEntry> RecentAnomalies = new();
        public readonly List<string> PendingDiskLines = new();
        public DateTime LastUpdatedUtc = DateTime.UtcNow;
    }

    public void RecordRunHeader(RunState run, string? serverVersion = null, string? modSetHash = null)
    {
        if (run == null || string.IsNullOrWhiteSpace(run.RunId)) return;
        Volatile.Write(ref _lastActiveRunId, run.RunId);
        var rules = run.CustomRules;
        var entry = new
        {
            kind = "run_header",
            tsUtc = DateTime.UtcNow.ToString("O"),
            runId = run.RunId,
            seed = rules?.FixedRunSeed ?? 0,
            hero = run.Hero.ToString(),
            playMode = run.PlayMode.ToString(),
            primaryMode = rules?.CanonicalPrimaryMode.ToString() ?? "Standard",
            isEndless = rules?.IsEndlessEnabled ?? false,
            selectedModIds = rules?.SelectedModIds is { Count: > 0 } mods ? mods.ToArray() : Array.Empty<string>(),
            modSetHash = modSetHash ?? string.Empty,
            serverVersion = serverVersion ?? string.Empty,
            day = run.Day,
            hour = run.Hour,
            state = run.State.ToString(),
        };
        AppendLine(run.RunId, JsonSerializer.Serialize(entry, JsonOpts), flushNow: true);
    }

    public void RecordCommandTape(
        RunState run,
        string? commandName,
        IReadOnlyList<string>? wireFixups,
        int eventCount,
        bool appendStateSyncAtTail)
    {
        if (run == null || string.IsNullOrWhiteSpace(run.RunId)) return;
        Volatile.Write(ref _lastActiveRunId, run.RunId);

        var entry = new
        {
            kind = "cmd",
            tsUtc = DateTime.UtcNow.ToString("O"),
            runId = run.RunId,
            cmd = string.IsNullOrWhiteSpace(commandName) ? "Unknown" : commandName,
            day = run.Day,
            hour = run.Hour,
            state = run.State.ToString(),
            stateVer = run.StateVersion,
            events = eventCount,
            tailSync = appendStateSyncAtTail ? (bool?)true : null,
            fixups = wireFixups is { Count: > 0 } ? wireFixups : null,
            gold = run.PlayerAttributes.GetValueOrDefault(BazaarGameShared.Domain.Core.Types.EPlayerAttributeType.Gold, 0),
            hp = run.PlayerAttributes.GetValueOrDefault(BazaarGameShared.Domain.Core.Types.EPlayerAttributeType.Health, 0),
            prestige = run.PlayerAttributes.GetValueOrDefault(BazaarGameShared.Domain.Core.Types.EPlayerAttributeType.Prestige, 0),
            board = run.Cards.Count,
            sel = run.SelectionSet.Count,
        };
        AppendLine(run.RunId, JsonSerializer.Serialize(entry, JsonOpts), flushNow: wireFixups is { Count: > 0 });

        if (wireFixups is { Count: > 0 })
        {
            foreach (string fix in wireFixups)
            {
                RecordAnomaly(run.RunId, fix, $"WireProtocolReconciler 自动对账修复: {fix} (cmd={commandName}, state={run.State}, ver={run.StateVersion})");
            }
        }
    }

    public void RecordCombatCheckpoint(
        RunState run,
        CombatResult result,
        string opponentLabel,
        bool isPvp,
        int combatSeed,
        RunSnapshotSerializer.RunSnapshotDto? preCombatDto = null)
    {
        if (run == null || string.IsNullOrWhiteSpace(run.RunId) || result == null) return;
        Volatile.Write(ref _lastActiveRunId, run.RunId);

        // 复用 RunSnapshotSerializer DTO，防止新增字段在黑匣子检查点漏录
        RunSnapshotSerializer.RunSnapshotDto snapshotDto = preCombatDto ?? RunSnapshotSerializer.SerializeToDto(run);
        var entry = new
        {
            kind = "combat_checkpoint",
            tsUtc = DateTime.UtcNow.ToString("O"),
            runId = run.RunId,
            day = run.Day,
            hour = run.Hour,
            isPvp,
            opponent = opponentLabel,
            combatSeed,
            winner = result.WinnerPlayerId ?? (result.IsDraw ? "draw" : "unknown"),
            isDraw = result.IsDraw,
            durationMs = result.DurationMs,
            eventCount = result.Events.Count,
            anomalies = result.Anomalies,
            snapshotSummary = new
            {
                snapshotDto.RunId,
                snapshotDto.Day,
                snapshotDto.Hour,
                snapshotDto.State,
                stateVersion = run.StateVersion,
                snapshotDto.Victories,
                snapshotDto.Defeats,
                cardCount = snapshotDto.Cards.Count,
                primaryMode = snapshotDto.CustomRules?.CanonicalPrimaryMode.ToString() ?? "Standard",
                isEndless = snapshotDto.CustomRules?.IsEndlessEnabled ?? false,
            },
        };
        AppendLine(run.RunId, JsonSerializer.Serialize(entry, JsonOpts), flushNow: true);

        // P0 黑匣子升级：同步抽取并滚动持久化最近 20 盘完整战斗实战日志（0ms/终局全卡明细、附魔、60k/90k 裁切、光环异常增量、Top-5 触发）
        IncidentSnapshotBuilder.RecordCombatFromCheckpoint(
            run,
            result,
            opponentLabel,
            isPvp,
            combatSeed,
            targetStore: CombatDiagnostics);

        if (result.Anomalies is { } a && (a.AnomalyCodes.Count > 0 || a.TotalActionCircuitBroken || a.SandstormAntiStallTicks > 0))
        {
            if (a.TotalActionCircuitBroken)
                RecordAnomaly(run.RunId, "COMBAT_CIRCUIT_BREAKER", $"战斗触发安全熔断 (actions={a.TotalActionsExecuted})", a);
            if (a.EventTruncatedCount > 0)
                RecordAnomaly(run.RunId, "COMBAT_EVENT_TRUNCATED", $"战斗事件流触发硬上限截断 (truncated={a.EventTruncatedCount}, events={result.Events.Count})", a);
            if (a.NumericSanitizedCount > 0)
                RecordAnomaly(run.RunId, "COMBAT_NUMERIC_SANITIZED", $"战斗期间 SafeMath 拦截异常数值 {a.NumericSanitizedCount} 次", a);
            if (a.SandstormAntiStallTicks > 0)
                RecordAnomaly(run.RunId, "COMBAT_SANDSTORM_ANTISTALL", $"战斗触发 90s 沙暴防永动加速 ({a.SandstormAntiStallTicks} ticks)", a);
        }
    }

    public void RecordAnomaly(string runId, string code, string message, object? detail = null)
    {
        if (string.IsNullOrWhiteSpace(runId)) runId = "_global";
        var anomaly = new FlightAnomalyEntry(DateTime.UtcNow.ToString("O"), runId, code, message, detail);
        var buf = _runs.GetOrAdd(runId, _ => new RunFlightBuffer());
        lock (buf.Sync)
        {
            buf.RecentAnomalies.Enqueue(anomaly);
            while (buf.RecentAnomalies.Count > MaxInMemoryAnomaliesPerRun)
                buf.RecentAnomalies.Dequeue();
        }

        var line = JsonSerializer.Serialize(new
        {
            kind = "anomaly",
            tsUtc = anomaly.TimestampUtc,
            runId = anomaly.RunId,
            code = anomaly.Code,
            message = anomaly.Message,
            detail = anomaly.Detail,
        }, JsonOpts);
        AppendLine(runId, line, flushNow: true);
    }

    /// <summary>
    /// 读档（DeserializeFromDto）回放 Diff 自检：
    /// 对比反序列化前后的权威 DTO 关键不变量；若出现字段漂移自动记录 <c>RESUME_STATE_DRIFT</c> 异常（不阻断读档）。
    /// </summary>
    public static List<string> VerifyResumeDiff(RunSnapshotSerializer.RunSnapshotDto originalDto, RunState deserializedRun)
    {
        var diffs = new List<string>();
        if (originalDto == null || deserializedRun == null) return diffs;

        try
        {
            var reserialized = RunSnapshotSerializer.SerializeToDto(deserializedRun);
            if (originalDto.Day != reserialized.Day)
                diffs.Add($"Day:{originalDto.Day}->{reserialized.Day}");
            if (originalDto.Hour != reserialized.Hour)
                diffs.Add($"Hour:{originalDto.Hour}->{reserialized.Hour}");
            if (originalDto.State != reserialized.State)
                diffs.Add($"State:{originalDto.State}->{reserialized.State}");
            if (originalDto.Victories != reserialized.Victories)
                diffs.Add($"Victories:{originalDto.Victories}->{reserialized.Victories}");
            if (originalDto.Defeats != reserialized.Defeats)
                diffs.Add($"Defeats:{originalDto.Defeats}->{reserialized.Defeats}");
            if (originalDto.UnlockedSlots != reserialized.UnlockedSlots)
                diffs.Add($"UnlockedSlots:{originalDto.UnlockedSlots}->{reserialized.UnlockedSlots}");
            if (originalDto.Cards.Count != reserialized.Cards.Count)
                diffs.Add($"Cards.Count:{originalDto.Cards.Count}->{reserialized.Cards.Count}");
            if (originalDto.SelectionSet.Count != reserialized.SelectionSet.Count)
                diffs.Add($"SelectionSet.Count:{originalDto.SelectionSet.Count}->{reserialized.SelectionSet.Count}");

            var origMode = originalDto.CustomRules?.CanonicalPrimaryMode ?? ESpecialModeId.Standard;
            var newMode = reserialized.CustomRules?.CanonicalPrimaryMode ?? ESpecialModeId.Standard;
            if (origMode != newMode)
                diffs.Add($"PrimaryMode:{origMode}->{newMode}");

            bool origEndless = originalDto.CustomRules?.IsEndlessEnabled ?? false;
            bool newEndless = reserialized.CustomRules?.IsEndlessEnabled ?? false;
            if (origEndless != newEndless)
                diffs.Add($"IsEndless:{origEndless}->{newEndless}");

            if (diffs.Count > 0)
            {
                Current?.RecordAnomaly(
                    deserializedRun.RunId,
                    "RESUME_STATE_DRIFT",
                    $"读档快照自检发现 {diffs.Count} 处状态漂移: {string.Join(", ", diffs)}",
                    diffs);
            }
        }
        catch (Exception ex)
        {
            Current?.RecordAnomaly(
                deserializedRun.RunId,
                "RESUME_DIFF_CHECK_ERROR",
                $"读档快照自检异常: {ex.Message}");
        }

        return diffs;
    }

    public List<FlightAnomalyEntry> GetRecentAnomalies(string? runId = null)
    {
        if (!string.IsNullOrWhiteSpace(runId))
        {
            if (_runs.TryGetValue(runId, out var buf))
            {
                lock (buf.Sync) return buf.RecentAnomalies.ToList();
            }
            return new List<FlightAnomalyEntry>();
        }

        var all = new List<FlightAnomalyEntry>();
        foreach (var kv in _runs)
        {
            lock (kv.Value.Sync) all.AddRange(kv.Value.RecentAnomalies);
        }
        all.Sort((a, b) => string.CompareOrdinal(a.TimestampUtc, b.TimestampUtc));
        if (all.Count > 64) all.RemoveRange(0, all.Count - 64);
        return all;
    }

    public List<string> TryReadRunFlightTail(string runId, int maxLines = 120)
    {
        if (string.IsNullOrWhiteSpace(runId)) return new List<string>();
        int cap = Math.Clamp(maxLines, 1, 500);

        if (_runs.TryGetValue(runId, out var buf))
        {
            lock (buf.Sync)
            {
                if (buf.RecentLines.Count > 0)
                {
                    var list = buf.RecentLines.ToList();
                    return list.Count > cap ? list.Skip(list.Count - cap).ToList() : list;
                }
            }
        }

        string safeId = SanitizeFileSegment(runId);
        string plainPath = Path.Combine(_flightLogsDir, safeId + ".jsonl");
        string gzPath = Path.Combine(_flightLogsDir, safeId + ".jsonl.gz");

        lock (_diskLock)
        {
            try
            {
                if (File.Exists(plainPath))
                {
                    var lines = File.ReadAllLines(plainPath, Encoding.UTF8);
                    return lines.Length > cap ? lines[^cap..].ToList() : lines.ToList();
                }
                if (File.Exists(gzPath))
                {
                    using var fs = File.OpenRead(gzPath);
                    using var gz = new GZipStream(fs, CompressionMode.Decompress);
                    using var sr = new StreamReader(gz, Encoding.UTF8);
                    var ring = new Queue<string>(cap + 1);
                    while (sr.ReadLine() is string line)
                    {
                        ring.Enqueue(line);
                        if (ring.Count > cap) ring.Dequeue();
                    }
                    return ring.ToList();
                }
            }
            catch { }
        }
        return new List<string>();
    }

    public void FlushRun(string runId, bool archiveToGzip = false)
    {
        if (string.IsNullOrWhiteSpace(runId)) return;
        if (!_runs.TryGetValue(runId, out var buf)) return;

        List<string> toWrite;
        lock (buf.Sync)
        {
            if (buf.PendingDiskLines.Count == 0 && !archiveToGzip) return;
            toWrite = new List<string>(buf.PendingDiskLines);
            buf.PendingDiskLines.Clear();
        }

        string safeId = SanitizeFileSegment(runId);
        string plainPath = Path.Combine(_flightLogsDir, safeId + ".jsonl");

        lock (_diskLock)
        {
            try
            {
                Directory.CreateDirectory(_flightLogsDir);
                if (toWrite.Count > 0)
                {
                    File.AppendAllLines(plainPath, toWrite, Encoding.UTF8);
                }
                if (archiveToGzip && File.Exists(plainPath))
                {
                    string gzPath = Path.Combine(_flightLogsDir, safeId + ".jsonl.gz");
                    string tmpGz = gzPath + ".tmp";
                    using (var src = File.OpenRead(plainPath))
                    using (var dst = File.Create(tmpGz))
                    using (var gz = new GZipStream(dst, CompressionLevel.Fastest))
                    {
                        src.CopyTo(gz);
                    }
                    File.Move(tmpGz, gzPath, overwrite: true);
                    try { File.Delete(plainPath); } catch { }
                }
                PruneOldFilesLocked();
            }
            catch { }
        }
    }

    public void FlushAll()
    {
        foreach (string runId in _runs.Keys.ToArray())
        {
            FlushRun(runId, archiveToGzip: false);
        }
    }

    private void AppendLine(string runId, string jsonLine, bool flushNow)
    {
        var buf = _runs.GetOrAdd(runId, _ => new RunFlightBuffer());
        bool shouldFlush;
        lock (buf.Sync)
        {
            buf.LastUpdatedUtc = DateTime.UtcNow;
            buf.RecentLines.Enqueue(jsonLine);
            while (buf.RecentLines.Count > MaxInMemoryTapePerRun)
                buf.RecentLines.Dequeue();

            buf.PendingDiskLines.Add(jsonLine);
            shouldFlush = flushNow || buf.PendingDiskLines.Count >= 16;
        }

        if (shouldFlush)
        {
            FlushRun(runId, archiveToGzip: false);
        }
    }

    private void PruneOldFilesLocked()
    {
        try
        {
            if (!Directory.Exists(_flightLogsDir)) return;
            var files = new DirectoryInfo(_flightLogsDir)
                .GetFiles("*.jsonl*")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .ToList();

            long totalBytes = files.Sum(f => f.Length);
            for (int i = files.Count - 1; i >= 0; i--)
            {
                if (i < MaxRetainedRunFiles && totalBytes <= MaxTotalDirectoryBytes) break;
                var f = files[i];
                totalBytes -= f.Length;
                try { f.Delete(); } catch { }
            }
        }
        catch { }
    }

    private static string SanitizeFileSegment(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw)
        {
            if (char.IsLetterOrDigit(c) || c == '-' || c == '_') sb.Append(c);
            else sb.Append('_');
        }
        return sb.Length > 0 ? sb.ToString() : "unknown";
    }
}
