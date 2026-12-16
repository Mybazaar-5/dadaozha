using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using BazaarCore.Combat;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Mods;
using BazaarCore.Runtime;
using BazaarGameShared.Domain.Core;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarGameShared.Infra.Commands;
using BazaarGameShared.Infra.Messages;
using BazaarGameShared.Infra.Messages.CombatSimEvents;
using BazaarGameShared.Infra.Messages.GameSimEvents;
using BazaarGameShared.Infra.Messages.Shared;
using BazaarGameShared.TempoNet.Enums;
using BazaarGameShared.TempoNet.Models;
using BazaarGameShared.TempoNet.Responses;
using BazaarServer.Accounts;
using BazaarServer.Data;
using BazaarServer.Endpoints;
using BazaarServer.Game;
using BazaarServer.Mods;
using BazaarServer.Planner;
using BazaarServer.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace BazaarServer.Arena;

// =============================================================================
// HTTP / JSON 请求与响应 DTO（严格对齐 #6 冻结契约，camelCase 序列化）
// =============================================================================

/// <summary>竞技场服务统一操作结果封装。</summary>
public sealed class ArenaOpResult<T>
{
    public bool Ok { get; init; }
    public int HttpStatus { get; init; } = 200;
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
    public T? Data { get; init; }

    public static ArenaOpResult<T> Success(T data)
        => new() { Ok = true, HttpStatus = 200, Data = data };

    public static ArenaOpResult<T> Fail(int status, string code, string message)
        => new() { Ok = false, HttpStatus = status, ErrorCode = code, ErrorMessage = message };
}

public sealed class ArenaSourcesResponse
{
    public ArenaActiveRunSourceDto? ActiveRun { get; set; }
    public List<ArenaHistoryRunSourceDto> HistoryRuns { get; set; } = new();
    public List<ArenaLineupSourceDto> Lineups { get; set; } = new();
}

public sealed class ArenaActiveRunSourceDto
{
    public string RunId { get; set; } = string.Empty;
    public string Hero { get; set; } = "Vanessa";
    public string PlayMode { get; set; } = "Unranked";
    public int Day { get; set; }
    public int Hour { get; set; }
    public int Victories { get; set; }
    public int Defeats { get; set; }
    public string Name { get; set; } = string.Empty;
    public ArenaBoardSpec Board { get; set; } = new();
    public string ShareCode { get; set; } = string.Empty;
}

public sealed class ArenaDayBoardSourceDto
{
    public int Day { get; set; }
    public string Kind { get; set; } = "faced"; // faced | lineup | player
    public string Name { get; set; } = string.Empty;
    public string Hero { get; set; } = "Vanessa";
    public ArenaBoardSpec Board { get; set; } = new();
    public string ShareCode { get; set; } = string.Empty;
}

public sealed class ArenaHistoryRunSourceDto
{
    public string RunId { get; set; } = string.Empty;
    public string Hero { get; set; } = "Vanessa";
    public string PlayMode { get; set; } = "Unranked";
    public int Day { get; set; }
    public int Victories { get; set; }
    public int Defeats { get; set; }
    public bool IsEnded { get; set; }
    public string EndedReason { get; set; } = string.Empty;
    public DateTime SavedAt { get; set; }
    public string Name { get; set; } = string.Empty;
    public ArenaBoardSpec? Board { get; set; }
    public string ShareCode { get; set; } = string.Empty;
    public List<ArenaDayBoardSourceDto> Days { get; set; } = new();
}

public sealed class ArenaLineupSourceDto
{
    public string LineupId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string SourceType { get; set; } = "custom";
    public DateTime UpdatedAtUtc { get; set; }
    public ArenaBoardSpec? Board { get; set; }
    public string ShareCode { get; set; } = string.Empty;
    public List<ArenaDayBoardSourceDto> Days { get; set; } = new();
}

public sealed class ArenaSimulateRequest
{
    public ArenaBoardSpec? SideA { get; set; }
    public List<ArenaBoardSpec>? Opponents { get; set; }
    public int? Simulations { get; set; }
}

public sealed class ArenaCardStatDto
{
    public string InstanceId { get; set; } = string.Empty;
    public string TemplateId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public bool IsSkill { get; set; }
    public double? FirstCastMs { get; set; }
    public double CastCount { get; set; }
    public double Damage { get; set; }
    public double Defense { get; set; }
    public double BurnApplied { get; set; }
    public double PoisonApplied { get; set; }
    public string TooltipSummary { get; set; } = string.Empty;
}

public sealed class ArenaSynergyEdgeDto
{
    public string SourceId { get; set; } = string.Empty;
    public string SourceName { get; set; } = string.Empty;
    public string TargetId { get; set; } = string.Empty;
    public string TargetName { get; set; } = string.Empty;
    public int SourceSide { get; set; }
    public int TargetSide { get; set; }
    public string EffectType { get; set; } = string.Empty;
    public double Count { get; set; }
    public double Value { get; set; }
    public double DurationMs { get; set; }
}

public sealed class ArenaMatchupItemDto
{
    public int Index { get; set; }
    public string OpponentName { get; set; } = string.Empty;
    public string OpponentHero { get; set; } = "Vanessa";
    public int Wins { get; set; }
    public int Losses { get; set; }
    public int Draws { get; set; }
    public double WinRate { get; set; }
    public double AvgDurationMs { get; set; }
    public double MedianDurationMs { get; set; }
    public int StepMs { get; set; } = CombatMetricsSink.BucketSizeMs;
    public double[] SideADamageCurve { get; set; } = Array.Empty<double>();
    public double[] SideADefenseCurve { get; set; } = Array.Empty<double>();
    public double[] SideBDamageCurve { get; set; } = Array.Empty<double>();
    public double[] SideBDefenseCurve { get; set; } = Array.Empty<double>();
    public List<ArenaCardStatDto> SideACardStats { get; set; } = new();
    public List<ArenaCardStatDto> SideBCardStats { get; set; } = new();
    public List<ArenaSynergyEdgeDto> SynergyEdges { get; set; } = new();
}

public sealed class ArenaSimulateResponse
{
    public bool Ok { get; set; } = true;
    public int Simulations { get; set; }
    public double OverallWinRate { get; set; }
    public List<ArenaMatchupItemDto> Results { get; set; } = new();
}

public sealed class ArenaLaunch3DRequest
{
    public ArenaBoardSpec? SideA { get; set; }
    public List<ArenaBoardSpec>? Opponents { get; set; }
}

public sealed class ArenaLaunch3DResponse
{
    public bool Ok { get; set; } = true;
    public string ArenaSid { get; set; } = string.Empty;
    public int TotalRounds { get; set; }
    public string Hero { get; set; } = "Vanessa";
    public string? PreservedActiveRunId { get; set; }
    public string Message { get; set; } = string.Empty;
}

public sealed class ArenaActiveStatusResponse
{
    public bool Ok { get; set; } = true;
    public bool Active { get; set; }
    public string? ArenaSid { get; set; }
    public bool IsActivated { get; set; }
    public int RoundIndex { get; set; }
    public int TotalRounds { get; set; }
    public int Wins { get; set; }
    public int Losses { get; set; }
    public int Draws { get; set; }
    public string? Hero { get; set; }
    public string? SideAName { get; set; }
    public string? CurrentOpponentName { get; set; }
    public List<string> Opponents { get; set; } = new();
    public string? PreservedActiveRunId { get; set; }
    public DateTime? ExpiresAtUtc { get; set; }
}

/// <summary>
/// 极简 3D 竞技场核心领域服务：
/// 1) 聚合当前活跃局、近期历史对局（runs + run_ghosts）与 /planner 编排方案（GhostLineupStore）；
/// 2) 兼容解析明文 BoardSpec 与 BZR1:/BZ-XXXX-XXXX 分享码（含全部社区 Mod 卡与自定义机制）；
/// 3) 独立并发池保护的 1v1 / 1vN 100 场模拟（CombatAnalyticsEngine.SimulateArenaMatchup）；
/// 4) 原生 PC + 安卓 3D 同步协议状态机（1v1 / 1vN 车轮连播、拖卡调位、三禁隔离且 100% 绝不写库不顶档）。
/// </summary>
public sealed class ArenaDuelService
{
    public const int DefaultSimulations = 100;
    public const int MaxSimulations = 200;
    public const int MaxOpponents = 10;
    public const int MaxHistoryRuns = 15;
    public const int MaxSynergyEdgesReturned = 80;
    private const ushort AllTenSlotsMask = 0b0000_0011_1111_1111;

    private static readonly JsonSerializerOptions CodecJsonOpts = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly JsonSerializerOptions BoundedDecodeJsonOpts = new()
    {
        MaxDepth = 16,
        PropertyNameCaseInsensitive = true,
    };

    private readonly ArenaSessionStore _arenaSessions;
    private readonly Persistence _db;
    private readonly SessionStore _gameSessions;
    private readonly PlayerRuleStore _ruleStore;
    private readonly GhostLineupStore _lineupStore;
    private readonly RunBlueprintService _blueprintService;
    private readonly ServerModHost _modHost;
    private readonly CommunityModStore? _communityMods;
    private readonly CardPool _basePool;
    private readonly Func<List<BazaarServer.Data.MonsterTemplate>> _monstersProvider;
    private readonly Func<CardArchetypeIndex> _archetypesProvider;

    /// <summary>与主对局隔离的独立并发模拟池（防止大量模拟请求挤占主服游戏线程）。</summary>
    private readonly SemaphoreSlim _simConcurrencyGate =
        new(Math.Max(2, Environment.ProcessorCount / 2), Math.Max(2, Environment.ProcessorCount / 2));

    /// <summary>单账号同时仅允许 1 个在途竞技场模拟任务（新请求自动取消旧请求）。</summary>
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _inFlightSimByAccount =
        new(StringComparer.Ordinal);

    private CommunityModStore? EffectiveCommunityStore => _communityMods ?? _modHost.CommunityStore;

    [ActivatorUtilitiesConstructor]
    public ArenaDuelService(
        ArenaSessionStore arenaSessions,
        Persistence db,
        SessionStore gameSessions,
        PlayerRuleStore ruleStore,
        GhostLineupStore lineupStore,
        RunBlueprintService blueprintService,
        ServerModHost modHost,
        CardPool basePool,
        MonsterPoolStore monsterPoolStore,
        ServerRuntimeSnapshotProvider runtimeSnapshots,
        CommunityModStore? communityMods = null)
        : this(
            arenaSessions,
            db,
            gameSessions,
            ruleStore,
            lineupStore,
            blueprintService,
            modHost,
            basePool,
            () => monsterPoolStore.SnapshotList(),
            () => runtimeSnapshots.Current.ArchetypeIndex,
            communityMods)
    {
    }

    public ArenaDuelService(
        ArenaSessionStore arenaSessions,
        Persistence db,
        SessionStore gameSessions,
        PlayerRuleStore ruleStore,
        GhostLineupStore lineupStore,
        RunBlueprintService blueprintService,
        ServerModHost modHost,
        CardPool basePool,
        List<BazaarServer.Data.MonsterTemplate> baseMonsters,
        CardArchetypeIndex baseArchetypes,
        CommunityModStore? communityMods = null)
        : this(
            arenaSessions,
            db,
            gameSessions,
            ruleStore,
            lineupStore,
            blueprintService,
            modHost,
            basePool,
            () => baseMonsters,
            () => baseArchetypes,
            communityMods)
    {
    }

    private ArenaDuelService(
        ArenaSessionStore arenaSessions,
        Persistence db,
        SessionStore gameSessions,
        PlayerRuleStore ruleStore,
        GhostLineupStore lineupStore,
        RunBlueprintService blueprintService,
        ServerModHost modHost,
        CardPool basePool,
        Func<List<BazaarServer.Data.MonsterTemplate>> monstersProvider,
        Func<CardArchetypeIndex> archetypesProvider,
        CommunityModStore? communityMods)
    {
        _arenaSessions = arenaSessions ?? throw new ArgumentNullException(nameof(arenaSessions));
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _gameSessions = gameSessions ?? throw new ArgumentNullException(nameof(gameSessions));
        _ruleStore = ruleStore ?? throw new ArgumentNullException(nameof(ruleStore));
        _lineupStore = lineupStore ?? throw new ArgumentNullException(nameof(lineupStore));
        _blueprintService = blueprintService ?? throw new ArgumentNullException(nameof(blueprintService));
        _modHost = modHost ?? throw new ArgumentNullException(nameof(modHost));
        _basePool = basePool ?? throw new ArgumentNullException(nameof(basePool));
        _monstersProvider = monstersProvider ?? throw new ArgumentNullException(nameof(monstersProvider));
        _archetypesProvider = archetypesProvider ?? throw new ArgumentNullException(nameof(archetypesProvider));
        _communityMods = communityMods ?? modHost.CommunityStore;
    }

    // =========================================================================
    // 1. GET /api/arena/sources：聚合当前活跃局 / 历史对局各天 / 编排方案
    // =========================================================================

    public async Task<ArenaSourcesResponse> GetSourcesAsync(string accountId, CancellationToken ct = default)
    {
        var resp = new ArenaSourcesResponse();
        if (string.IsNullOrWhiteSpace(accountId))
            return resp;

        var rules = _ruleStore.Get(accountId);
        var defaultRepo = _modHost.ActiveRepository;

        // 1) 当前活跃局快照（优先内存，其次 SQLite 未终结局）
        resp.ActiveRun = await TryLoadActiveRunSourceAsync(accountId, ct);

        // 2) 近期历史对局（runs 表最近 N 局 + run_ghosts 的已交手对手各天）
        resp.HistoryRuns = LoadHistoryRunSources(accountId, defaultRepo);

        // 3) /planner 编排方案（GhostLineupStore）
        var summaries = _lineupStore.ListLineups(accountId);
        foreach (var summary in summaries)
        {
            ct.ThrowIfCancellationRequested();
            var full = _lineupStore.GetLineup(accountId, summary.LineupId);
            if (full == null || full.Days == null || full.Days.Count == 0)
                continue;

            var lineupModIds = full.ModEnvironment?.Mods?
                .Where(m => m != null && !string.IsNullOrWhiteSpace(m.ModId))
                .Select(m => m.ModId.Trim())
                .ToList();
            var lineupSelection = lineupModIds != null
                ? new BazaarCore.Mods.RunContentSelection(lineupModIds, rules.HistoricalCardOverrides, rules.HistoricalPresetId)
                : BazaarCore.Mods.RunContentSelection.FromRules(rules);
            var lineupRepo = ResolveRepositoryForSelection(lineupSelection);

            var dayNodes = new List<ArenaDayBoardSourceDto>(full.Days.Count);
            foreach (var (day, ghost) in full.Days.OrderBy(kv => kv.Key))
            {
                if (ghost == null) continue;
                var spec = ConvertGhostBoardToSpec(
                    ghost,
                    lineupRepo,
                    fallbackName: !string.IsNullOrWhiteSpace(ghost.DisplayName)
                        ? ghost.DisplayName!
                        : $"{full.Name} · 第{day}天");
                string code = EncodeBoardShareCode(spec, lineupRepo, lineupModIds);
                spec.ShareCode = code;
                dayNodes.Add(new ArenaDayBoardSourceDto
                {
                    Day = day,
                    Kind = "lineup",
                    Name = spec.Name,
                    Hero = spec.Hero,
                    Board = spec,
                    ShareCode = code,
                });
            }

            if (dayNodes.Count == 0) continue;
            var latestDay = dayNodes[^1];
            resp.Lineups.Add(new ArenaLineupSourceDto
            {
                LineupId = full.LineupId,
                Name = full.Name,
                Description = full.Description,
                SourceType = full.SourceType,
                UpdatedAtUtc = full.UpdatedAtUtc,
                Board = latestDay.Board,
                ShareCode = latestDay.ShareCode,
                Days = dayNodes,
            });
        }

        return resp;
    }

    private async Task<ArenaActiveRunSourceDto?> TryLoadActiveRunSourceAsync(string accountId, CancellationToken ct)
    {
        // 1a. 先检查内存活跃普通局（在 session.Gate 内只做极快只读盘面导出并立刻释放）
        var memSession = FindGameSessionForAccount(accountId);
        if (memSession != null)
        {
            try
            {
                await memSession.Gate.WaitAsync(ct);
                try
                {
                    var handle = SessionRegistry.Get(memSession.Sid);
                    if (handle != null && !Persistence.IsTerminalState(handle.Run.State))
                    {
                        var run = handle.Run;
                        var runSelection = BazaarCore.Mods.RunContentSelection.FromRules(run.CustomRules);
                        var modIds = runSelection.SelectedModIds?.ToList();
                        var repo = ResolveRepositoryForSelection(runSelection);
                        var ghost = PvpGhostPool.SnapshotBoardFromRun(
                            run,
                            repo,
                            (int)Math.Max(1u, run.Day),
                            displayName: $"{PlannerCatalogConstants.GetHeroNameZh(run.Hero.ToString())} · 当前局第{run.Day}天");
                        var spec = ConvertGhostBoardToSpec(ghost, repo, ghost.DisplayName);
                        string code = EncodeBoardShareCode(spec, repo, modIds);
                        spec.ShareCode = code;
                        return new ArenaActiveRunSourceDto
                        {
                            RunId = run.RunId,
                            Hero = spec.Hero,
                            PlayMode = run.PlayMode.ToString(),
                            Day = (int)run.Day,
                            Hour = (int)run.Hour,
                            Victories = (int)run.Victories,
                            Defeats = (int)run.Defeats,
                            Name = spec.Name,
                            Board = spec,
                            ShareCode = code,
                        };
                    }
                }
                finally
                {
                    try { memSession.Gate.Release(); } catch (ObjectDisposedException) { }
                }
            }
            catch (ObjectDisposedException)
            {
                // 会话刚释放，安全回退到 SQLite 读取
            }
        }

        // 1b. 回退查 SQLite 最近活跃局
        if (!Guid.TryParse(accountId, out var accGuid))
            return null;

        var activeRow = _db.LoadLatestActiveRun(accGuid);
        if (activeRow == null || string.IsNullOrWhiteSpace(activeRow.Snapshot))
            return null;

        var restored = TryDeserializeRunSnapshot(activeRow.Snapshot, activeRow.RulesJson, out var restoredRepo, out var restoredMods);
        if (restored == null || Persistence.IsTerminalState(restored.State))
            return null;

        var dbGhost = PvpGhostPool.SnapshotBoardFromRun(
            restored,
            restoredRepo,
            (int)Math.Max(1u, restored.Day),
            displayName: $"{PlannerCatalogConstants.GetHeroNameZh(restored.Hero.ToString())} · 当前局第{restored.Day}天");
        var dbSpec = ConvertGhostBoardToSpec(dbGhost, restoredRepo, dbGhost.DisplayName);
        string dbCode = EncodeBoardShareCode(dbSpec, restoredRepo, restoredMods);
        dbSpec.ShareCode = dbCode;

        return new ArenaActiveRunSourceDto
        {
            RunId = restored.RunId,
            Hero = dbSpec.Hero,
            PlayMode = restored.PlayMode.ToString(),
            Day = (int)restored.Day,
            Hour = (int)restored.Hour,
            Victories = (int)restored.Victories,
            Defeats = (int)restored.Defeats,
            Name = dbSpec.Name,
            Board = dbSpec,
            ShareCode = dbCode,
        };
    }

    private List<ArenaHistoryRunSourceDto> LoadHistoryRunSources(string accountId, GameDataRepository fallbackRepo)
    {
        var list = new List<ArenaHistoryRunSourceDto>();
        var (aidD, aidN) = ResolveAccountIdCandidates(accountId);
        if (string.IsNullOrEmpty(aidD))
            return list;

        var rows = _db.ExecuteRead(conn =>
        {
            var items = new List<(string RunId, int Hero, int PlayMode, int Day, int Victories, int Defeats, bool IsEnded, string EndedReason, DateTime SavedAt, string Snapshot, string RulesJson)>();
            using var cmd = conn.CreateCommand();
            if (aidN != null)
            {
                cmd.CommandText = """
                    SELECT run_id, hero, play_mode, day, victories, defeats, is_ended, ended_reason, saved_at, snapshot, rules_json
                    FROM runs
                    WHERE account_id IN ($aidD, $aidN)
                      AND snapshot IS NOT NULL
                      AND TRIM(snapshot) LIKE '{%'
                    ORDER BY saved_at DESC
                    LIMIT $lim;
                    """;
                cmd.Parameters.AddWithValue("$aidD", aidD);
                cmd.Parameters.AddWithValue("$aidN", aidN);
            }
            else
            {
                cmd.CommandText = """
                    SELECT run_id, hero, play_mode, day, victories, defeats, is_ended, ended_reason, saved_at, snapshot, rules_json
                    FROM runs
                    WHERE account_id = $aid
                      AND snapshot IS NOT NULL
                      AND TRIM(snapshot) LIKE '{%'
                    ORDER BY saved_at DESC
                    LIMIT $lim;
                    """;
                cmd.Parameters.AddWithValue("$aid", aidD);
            }
            cmd.Parameters.AddWithValue("$lim", MaxHistoryRuns);

            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                DateTime savedAt = DateTime.UtcNow;
                string rawSaved = r.IsDBNull(8) ? "" : r.GetString(8);
                if (!string.IsNullOrWhiteSpace(rawSaved) &&
                    DateTime.TryParse(rawSaved, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsedDt))
                {
                    savedAt = parsedDt.Kind == DateTimeKind.Utc ? parsedDt : parsedDt.ToUniversalTime();
                }

                items.Add((
                    RunId: r.GetString(0),
                    Hero: r.IsDBNull(1) ? 0 : r.GetInt32(1),
                    PlayMode: r.IsDBNull(2) ? 0 : r.GetInt32(2),
                    Day: r.IsDBNull(3) ? 1 : r.GetInt32(3),
                    Victories: r.IsDBNull(4) ? 0 : r.GetInt32(4),
                    Defeats: r.IsDBNull(5) ? 0 : r.GetInt32(5),
                    IsEnded: !r.IsDBNull(6) && r.GetInt32(6) != 0,
                    EndedReason: r.IsDBNull(7) ? "" : r.GetString(7),
                    SavedAt: savedAt,
                    Snapshot: r.IsDBNull(9) ? "" : r.GetString(9),
                    RulesJson: r.IsDBNull(10) ? "" : r.GetString(10)));
            }
            return items;
        });

        foreach (var row in rows)
        {
            var runState = TryDeserializeRunSnapshot(row.Snapshot, row.RulesJson, out var runRepo, out var runModIds);
            runRepo ??= fallbackRepo;

            string heroStr = runState != null
                ? (runState.Hero == EHero.Common ? "Vanessa" : runState.Hero.ToString())
                : (((EHero)row.Hero) == EHero.Common ? "Vanessa" : ((EHero)row.Hero).ToString());
            string heroZh = PlannerCatalogConstants.GetHeroNameZh(heroStr);
            string runTitle = $"{heroZh} · 第{Math.Max(1, row.Day)}天 ({row.Victories}胜{row.Defeats}负)";

            ArenaBoardSpec? finalBoard = null;
            string finalCode = string.Empty;
            if (runState != null)
            {
                var snapGhost = PvpGhostPool.SnapshotBoardFromRun(runState, runRepo, Math.Max(1, row.Day), displayName: runTitle);
                if (snapGhost.Items.Count > 0 || snapGhost.Skills.Count > 0)
                {
                    finalBoard = ConvertGhostBoardToSpec(snapGhost, runRepo, runTitle);
                    finalCode = EncodeBoardShareCode(finalBoard, runRepo, runModIds);
                    finalBoard.ShareCode = finalCode;
                }
            }

            var dayBoards = new List<ArenaDayBoardSourceDto>();
            var facedGhosts = _db.LoadRunGhosts(row.RunId, "faced");
            foreach (var (d, ghost) in facedGhosts.OrderBy(kv => kv.Key))
            {
                if (ghost == null || (ghost.Items.Count == 0 && ghost.Skills.Count == 0))
                    continue;
                string oppLabel = !string.IsNullOrWhiteSpace(ghost.DisplayName)
                    ? $"第{d}天对手 · {ghost.DisplayName}"
                    : $"第{d}天对手 · {PlannerCatalogConstants.GetHeroNameZh(ghost.Hero)}";
                var daySpec = ConvertGhostBoardToSpec(ghost, runRepo, oppLabel);
                string dayCode = EncodeBoardShareCode(daySpec, runRepo, runModIds);
                daySpec.ShareCode = dayCode;
                dayBoards.Add(new ArenaDayBoardSourceDto
                {
                    Day = d,
                    Kind = "faced",
                    Name = daySpec.Name,
                    Hero = daySpec.Hero,
                    Board = daySpec,
                    ShareCode = dayCode,
                });
            }

            if (finalBoard == null && dayBoards.Count == 0)
                continue;

            list.Add(new ArenaHistoryRunSourceDto
            {
                RunId = row.RunId,
                Hero = heroStr,
                PlayMode = Enum.IsDefined(typeof(EPlayMode), row.PlayMode) ? ((EPlayMode)row.PlayMode).ToString() : "Unranked",
                Day = Math.Max(1, row.Day),
                Victories = Math.Max(0, row.Victories),
                Defeats = Math.Max(0, row.Defeats),
                IsEnded = row.IsEnded,
                EndedReason = row.EndedReason,
                SavedAt = row.SavedAt,
                Name = runTitle,
                Board = finalBoard,
                ShareCode = finalCode,
                Days = dayBoards,
            });
        }

        return list;
    }

    // =========================================================================
    // 2. POST /api/arena/simulate：100 场秒算胜率、0-60s 双曲线与因果拓扑
    // =========================================================================

    public async Task<ArenaOpResult<ArenaSimulateResponse>> SimulateAsync(
        string accountId,
        ArenaSimulateRequest? req,
        CancellationToken ct = default)
    {
        if (req == null)
            return ArenaOpResult<ArenaSimulateResponse>.Fail(400, "BAD_REQUEST", "请求体不能为空。");
        if (req.SideA == null)
            return ArenaOpResult<ArenaSimulateResponse>.Fail(400, "SIDE_A_REQUIRED", "请先选择或配置我方阵容（sideA）。");
        if (req.Opponents == null || req.Opponents.Count == 0)
            return ArenaOpResult<ArenaSimulateResponse>.Fail(400, "OPPONENTS_REQUIRED", "请至少选择 1 套敌方阵容（最多 10 套）。");
        if (req.Opponents.Count > MaxOpponents)
            return ArenaOpResult<ArenaSimulateResponse>.Fail(400, "TOO_MANY_OPPONENTS", $"单次最多同时对抗 {MaxOpponents} 套敌方阵容。");

        int simulations = Math.Clamp(req.Simulations ?? DefaultSimulations, 1, MaxSimulations);
        var resolved = ResolveMatchupSpecs(accountId, req.SideA, req.Opponents);
        if (!resolved.Ok || resolved.Data == null)
            return ArenaOpResult<ArenaSimulateResponse>.Fail(resolved.HttpStatus, resolved.ErrorCode ?? "BOARD_INVALID", resolved.ErrorMessage ?? "阵容解析失败。");

        var (sideA, opponents, modCtx) = resolved.Data;
        var repo = modCtx.Repository;
        string accountKey = ArenaSessionStore.NormalizeAccountKey(accountId);

        // 单账号在途取消护栏：同账号新模拟请求自动取消上一条未完成的模拟请求
        using var localCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (!string.IsNullOrEmpty(accountKey))
        {
            var prev = _inFlightSimByAccount.AddOrUpdate(accountKey, localCts, (_, oldCts) =>
            {
                try { oldCts.Cancel(); } catch { }
                return localCts;
            });
            _ = prev;
        }

        bool gateAcquired = false;
        try
        {
            await _simConcurrencyGate.WaitAsync(localCts.Token).ConfigureAwait(false);
            gateAcquired = true;

            var accountRules = !string.IsNullOrWhiteSpace(accountId) ? _ruleStore.Get(accountId) : null;
            var sideAState = BuildPlayerStateFromSpec(sideA, "player", "ap", repo, customRules: accountRules);
            var results = new List<ArenaMatchupItemDto>(opponents.Count);
            double winRateSum = 0.0;

            int dop = CombatAnalyticsEngine.DefaultMaxDegreeOfParallelism;
            for (int idx = 0; idx < opponents.Count; idx++)
            {
                localCts.Token.ThrowIfCancellationRequested();
                var oppSpec = opponents[idx];
                var oppState = BuildPlayerStateFromSpec(oppSpec, $"arena_opp_{idx}", $"ao{idx}", repo, customRules: accountRules);

                var opt = new ArenaMatchupOptions
                {
                    SampleCount = simulations,
                    BaseSeed = 2026 + idx * 97,
                    CombatType = "PVP",
                    SandstormEnabled = true,
                    IncludeRepresentativeCombat = true,
                    RepresentativeRecordTimeline = false,
                    MaxDegreeOfParallelism = dop,
                    MechanicDefinitionsOverride = modCtx.RuntimeContext.MechanicsById,
                    PipelineInterceptorsOverride = modCtx.RuntimeContext.PipelineInterceptors,
                };

                var simResult = CombatAnalyticsEngine.SimulateArenaMatchup(
                    repo,
                    sideAState,
                    oppState,
                    opt,
                    localCts.Token);

                winRateSum += simResult.SideAWinRate;

                var cardNameById = BuildLocalizedCardNameLookup(sideAState, oppState, repo);
                results.Add(new ArenaMatchupItemDto
                {
                    Index = idx,
                    OpponentName = string.IsNullOrWhiteSpace(oppSpec.Name)
                        ? PlannerCatalogConstants.GetHeroNameZh(oppSpec.Hero)
                        : oppSpec.Name,
                    OpponentHero = oppSpec.Hero,
                    Wins = simResult.SideAWins,
                    Losses = simResult.SideBWins,
                    Draws = simResult.Draws,
                    WinRate = simResult.SideAWinRate,
                    AvgDurationMs = simResult.AvgDurationMs,
                    MedianDurationMs = simResult.MedianDurationMs,
                    StepMs = simResult.BucketSizeMs,
                    SideADamageCurve = simResult.SideA.TotalDamageCurve,
                    SideADefenseCurve = simResult.SideA.TotalDefenseCurve,
                    SideBDamageCurve = simResult.SideB.TotalDamageCurve,
                    SideBDefenseCurve = simResult.SideB.TotalDefenseCurve,
                    SideACardStats = ProjectCardStats(simResult.SideA.Cards, cardNameById, repo),
                    SideBCardStats = ProjectCardStats(simResult.SideB.Cards, cardNameById, repo),
                    SynergyEdges = ProjectSynergyEdges(simResult.CausalEdges, cardNameById),
                });
            }

            double overallWinRate = results.Count > 0 ? Math.Round(winRateSum / results.Count, 4) : 0.0;
            return ArenaOpResult<ArenaSimulateResponse>.Success(new ArenaSimulateResponse
            {
                Ok = true,
                Simulations = simulations,
                OverallWinRate = overallWinRate,
                Results = results,
            });
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return ArenaOpResult<ArenaSimulateResponse>.Fail(499, "SUPERSEDED", "已收到更新的模拟请求，旧请求已自动取消。");
        }
        finally
        {
            if (gateAcquired)
                _simConcurrencyGate.Release();
            if (!string.IsNullOrEmpty(accountKey))
                _inFlightSimByAccount.TryRemove(new KeyValuePair<string, CancellationTokenSource>(accountKey, localCts));
        }
    }

    // =========================================================================
    // 3. POST /api/arena/launch-3d & GET/DELETE /api/arena/active
    // =========================================================================

    public ArenaOpResult<ArenaLaunch3DResponse> Launch3D(
        string accountId,
        string username,
        ArenaLaunch3DRequest? req)
    {
        if (req == null)
            return ArenaOpResult<ArenaLaunch3DResponse>.Fail(400, "BAD_REQUEST", "请求体不能为空。");
        if (req.SideA == null)
            return ArenaOpResult<ArenaLaunch3DResponse>.Fail(400, "SIDE_A_REQUIRED", "请先选择或配置我方阵容（sideA）。");
        if (req.Opponents == null || req.Opponents.Count == 0)
            return ArenaOpResult<ArenaLaunch3DResponse>.Fail(400, "OPPONENTS_REQUIRED", "请至少选择 1 套敌方阵容（最多 10 套）。");
        if (req.Opponents.Count > MaxOpponents)
            return ArenaOpResult<ArenaLaunch3DResponse>.Fail(400, "TOO_MANY_OPPONENTS", $"3D 车轮连播最多支持 {MaxOpponents} 套敌方阵容。");

        var resolved = ResolveMatchupSpecs(accountId, req.SideA, req.Opponents);
        if (!resolved.Ok || resolved.Data == null)
            return ArenaOpResult<ArenaLaunch3DResponse>.Fail(resolved.HttpStatus, resolved.ErrorCode ?? "BOARD_INVALID", resolved.ErrorMessage ?? "阵容校验失败。");

        var (sideA, opponents, modCtx) = resolved.Data;

        // 仅只读探查当前账号是否存在进行中的普通/排位局，绝不修改、不覆盖、不移除！
        string? preservedRunId = DetectPreservedNormalActiveRunId(accountId);

        var arena = _arenaSessions.Arm(
            accountId,
            username,
            sideA,
            opponents,
            modIds: modCtx.ActiveModIds,
            preservedActiveRunId: preservedRunId);

        string preserveNote = !string.IsNullOrEmpty(preservedRunId)
            ? $"原有普通/排位对局存档（{preservedRunId}）已安全隔离保留，打完退出竞技场即可继续原局。"
            : "本模式完全三禁隔离，不影响战绩、榜单与镜像池。";

        return ArenaOpResult<ArenaLaunch3DResponse>.Success(new ArenaLaunch3DResponse
        {
            Ok = true,
            ArenaSid = arena.Sid,
            TotalRounds = arena.TotalRounds,
            Hero = sideA.Hero,
            PreservedActiveRunId = preservedRunId,
            Message = $"3D 竞技场队列已就绪（共 {arena.TotalRounds} 轮），请切回游戏点击「开始」或「继续」进入原生 3D 对战！{preserveNote}",
        });
    }

    public ArenaActiveStatusResponse GetActiveStatus(string accountId)
    {
        var arena = _arenaSessions.GetByAccount(accountId);
        if (arena == null)
            return new ArenaActiveStatusResponse { Ok = true, Active = false };

        return new ArenaActiveStatusResponse
        {
            Ok = true,
            Active = true,
            ArenaSid = arena.Sid,
            IsActivated = arena.IsActivated,
            RoundIndex = arena.RoundIndex,
            TotalRounds = arena.TotalRounds,
            Wins = arena.Wins,
            Losses = arena.Losses,
            Draws = arena.Draws,
            Hero = arena.SideA.Hero,
            SideAName = string.IsNullOrWhiteSpace(arena.SideA.Name) ? PlannerCatalogConstants.GetHeroNameZh(arena.SideA.Hero) : arena.SideA.Name,
            CurrentOpponentName = arena.CurrentOpponent != null ? FormatArenaOpponentBannerName(arena.CurrentOpponent, arena.RoundIndex, arena.TotalRounds) : null,
            Opponents = arena.Opponents.Select((o, i) => FormatArenaOpponentBannerName(o, i, arena.TotalRounds)).ToList(),
            PreservedActiveRunId = arena.PreservedActiveRunId,
            ExpiresAtUtc = arena.ExpiresAtUtc,
        };
    }

    public bool CancelActive(string accountId) => _arenaSessions.RemoveByAccount(accountId);

    // =========================================================================
    // 4. 3D 竞技场原生协议状态机（POST /sessions 与 POST /commands）
    //    严格三禁隔离：纯内存临时 RunState，绝不写任何 SQLite 表！
    // =========================================================================

    /// <summary>
    /// 供 POST /sessions 在命中 ArenaSessionStore 时调用：
    /// 构建客户端 StartRunAppState 严格要求的 [RunInitialized, GameStateSync, GameSim] 三件套，
    /// 确保 PC 与安卓原生 APK 满足 BoardManager.HasCardsToReveal() == true 并丝滑进入 3D 棋盘。
    /// </summary>
    public (INetMessage Message, RunState Run) BuildSessionBootstrapMessage(
        ArenaDuelSession arena,
        Guid gameModeId,
        EPlayMode playMode)
    {
        ArgumentNullException.ThrowIfNull(arena);
        var modCtx = ResolveModContextForIds(arena.ModIds);

        if (arena.CurrentRun == null)
        {
            arena.CurrentRun = BuildEphemeralArenaRunState(arena, gameModeId, playMode, modCtx);
        }

        var run = arena.CurrentRun;
        // 若因异常状态 SelectionSet 为空且尚未结束，自动补发本轮对手遭遇卡确保 HasCardsToReveal() == true
        if (!arena.IsCompleted && run.State == ERunState.Choice && run.SelectionSet.Count == 0 && arena.CurrentOpponent != null)
        {
            DealRoundOpponentEncounterCard(arena, run, arena.CurrentOpponent, modCtx.Pool, modCtx.Repository);
        }

        // 复用经 PC + 安卓实测验证的 BuildResumeEvents：
        // 依次发出 PlayerInitialized(Player/Opponent) -> SocketsUnlocked(10格) -> CardSpawned/PlayerSkillEquipped -> CardDealt(PvpEncounter) -> StateTransitioned(Choice)
        var events = RunSnapshotSerializer.BuildResumeEvents(run, stateSyncAlreadyCarriesBoard: true);
        var msgs = new List<INetMessage>
        {
            run.BuildRunInitialized(),
            new NetMessageGameStateSync(run.BuildSnapshot()),
            new NetMessageGameSim(run.BuildFullGameSim(events)),
        };

        return (new NetMessageAggregate(msgs), run);
    }

    /// <summary>
    /// 供 POST /commands 在收到 arena_ 前缀 sid 时调用：
    /// 完整处理点击对手开战（1v1/1vN 三段式标准官方战斗包）、拖拽换位、随时退出与衔接保护。
    /// </summary>
    public (INetMessage Reply, long ResponseRid, RunState? Run) HandleCommand(
        ArenaDuelSession arena,
        INetCommand cmd,
        bool hasReqRid,
        long reqRid)
    {
        ArgumentNullException.ThrowIfNull(arena);
        ArgumentNullException.ThrowIfNull(cmd);

        long rid = hasReqRid
            ? Math.Max(arena.RequestId + 1, reqRid + 1)
            : arena.RequestId + 1;
        arena.RequestId = rid;
        arena.Touch(DateTime.UtcNow, ArenaSessionStore.DefaultTtl);

        var modCtx = ResolveModContextForIds(arena.ModIds);
        if (arena.CurrentRun == null)
        {
            arena.CurrentRun = BuildEphemeralArenaRunState(arena, _basePool.DefaultGameModeId, EPlayMode.Unranked, modCtx);
        }

        var run = arena.CurrentRun;

        return cmd switch
        {
            SelectEncounterCommand selEnc => (HandleSelectEncounter(arena, run, selEnc, modCtx, rid), rid, run),
            SelectItemCommand selEncItem when !string.IsNullOrEmpty(selEncItem.InstanceId.Value)
                && run.SelectionSet.Contains(selEncItem.InstanceId.Value)
                && run.Cards.TryGetValue(selEncItem.InstanceId.Value, out var encCard)
                && encCard.Type == ECardType.PvpEncounter
                => (HandleSelectEncounter(arena, run, new SelectEncounterCommand { InstanceId = selEncItem.InstanceId }, modCtx, rid), rid, run),
            MoveItemCommand moveCmd => (HandleMoveItem(arena, run, moveCmd.InstanceId.Value, moveCmd.TargetSockets, moveCmd.Section, modCtx, rid), rid, run),
            SelectItemCommand selItem when !string.IsNullOrEmpty(selItem.InstanceId.Value)
                && run.Cards.TryGetValue(selItem.InstanceId.Value, out var owned)
                && owned.Owner == ECombatantId.Player
                => (HandleMoveItem(arena, run, selItem.InstanceId.Value, selItem.TargetSockets, selItem.Section ?? EInventorySection.Hand, modCtx, rid), rid, run),
            AbandonRunCommand => (HandleAbandon(arena, run), rid, run),
            ExitCurrentStateCommand => (HandleExitCurrentState(arena, run, modCtx), rid, run),
            _ => (BuildArenaErrorReply(cmd, run, rid, "3D 竞技场仅支持拖拽调整站位、点击对手开战或退出竞技场。"), rid, run),
        };
    }

    private INetMessage HandleSelectEncounter(
        ArenaDuelSession arena,
        RunState run,
        SelectEncounterCommand cmd,
        ServerModHost.RunModContext modCtx,
        long rid)
    {
        if (arena.IsCompleted || run.State is ERunState.EndRunVictory or ERunState.EndRunDefeat or ERunState.Shutdown)
            return BuildArenaErrorReply(cmd, run, rid, "当前竞技场对战已结束。");

        var oppSpec = arena.CurrentOpponent;
        if (oppSpec == null)
            return HandleAbandon(arena, run);

        string clickedId = cmd.InstanceId.Value;
        string? encId = !string.IsNullOrEmpty(clickedId) && run.SelectionSet.Contains(clickedId)
            ? clickedId
            : (arena.CurrentEncounterInstanceId ?? run.SelectionSet.FirstOrDefault());

        if (string.IsNullOrEmpty(encId) || !run.Cards.ContainsKey(encId))
            return BuildArenaErrorReply(cmd, run, rid, "未找到本轮竞技场对手遭遇卡，已刷新当前盘面。");

        var repo = modCtx.Repository;
        var pool = modCtx.Pool;
        int roundIdx = arena.RoundIndex;
        int totalRounds = arena.TotalRounds;

        // 1. 激活本轮点击的 PvP 对手遭遇卡（100% 对齐 RunEngine.cs L2595-2623 官方 PvP 生命周期）：
        //    CombatSpawnSim 严禁提前 Dispose 本轮 PvpEncounter，须保留于 run.Cards（Placement 全空、脱离 SelectionSet）
        //    并设为 ActiveEncounterCardInstanceId / CurrentEncounterId，再发射 CardPurchased(Socket=null)，
        //    触发客户端 BoardManager.OnCardPurchased -> BeginPVPTransition + AssignNewEncounterToPortrait 挂入顶部对手头像槽；
        //    待战后 CombatDespawnSim 再统一发射 CardDisposed 销毁回收。
        var spawnEvents = new List<IGameSimEvent>();
        var selectedEncCard = run.Cards[encId];
        if (!string.IsNullOrEmpty(run.ActiveEncounterCardInstanceId) &&
            !string.Equals(run.ActiveEncounterCardInstanceId, selectedEncCard.InstanceId, StringComparison.Ordinal) &&
            run.Cards.Remove(run.ActiveEncounterCardInstanceId, out var oldActiveEnc))
        {
            spawnEvents.Add(new GameSimEventCardDisposed(oldActiveEnc.InstanceId, ECardDisposalReason.Cleared));
        }

        run.SelectionSet.Remove(selectedEncCard.InstanceId);
        foreach (string strayId in run.SelectionSet.ToList())
        {
            run.Cards.Remove(strayId);
            spawnEvents.Add(new GameSimEventCardDisposed(strayId, ECardDisposalReason.Cleared));
        }
        run.SelectionSet.Clear();

        selectedEncCard.Owner = null;
        selectedEncCard.Section = null;
        selectedEncCard.Socket = null;
        selectedEncCard.State = ECardState.Alive;
        run.Cards[selectedEncCard.InstanceId] = selectedEncCard;
        run.ActiveEncounterCardInstanceId = selectedEncCard.InstanceId;
        run.CurrentEncounterId = RunState.ResolveCoreTemplateId(selectedEncCard);
        arena.CurrentEncounterInstanceId = null;

        spawnEvents.Add(new GameSimEventCardPurchased(
            selectedEncCard.InstanceId,
            0u,
            null,
            null,
            null));

        // 2. 克隆全新 Side A 战斗态（保留玩家开打前的拖拽站位，且绝不污染 arena.CurrentRun 的活卡实例）
        var accountRules = !string.IsNullOrWhiteSpace(arena.AccountId) ? _ruleStore.Get(arena.AccountId) : null;
        var p1BoardEntries = run.Cards.Values
            .Where(c => c.Owner == ECombatantId.Player &&
                        c.Type is ECardType.Item or ECardType.Skill or ECardType.SocketEffect)
            .ToList();
        var p1Core = BuildFreshCombatSideAFromRun(run, arena.SideA, p1BoardEntries, accountRules);

        // 3. 构建本轮全新对手 p2Core 与临时对手卡牌实体（带轮次唯一前缀，杜绝连播卡 ID 撞客户端 DisposedCards）
        var p2Core = BuildPlayerStateFromSpec(
            oppSpec,
            "opponent",
            $"aopp_r{roundIdx}",
            repo,
            customRules: accountRules,
            maxEnchantmentSlotsOverride: p1Core.MaxEnchantmentSlots);
        var oppEntries = BuildTransientOpponentEntries(p2Core, run, pool, repo);

        // 记录对手 Mod 自定义卡实例，确保战斗中与回放时正常显示自定义贴图与文案
        bool hadPrevOppCustom = run.ActiveCombatOpponentCustomCardIds.Count > 0;
        run.ActiveCombatOpponentCustomCardIds.Clear();
        for (int i = 0; i < oppEntries.Count; i++)
        {
            var oe = oppEntries[i];
            if (!string.IsNullOrWhiteSpace(oe.InstanceId) && !string.IsNullOrWhiteSpace(oe.CustomCardId))
                run.ActiveCombatOpponentCustomCardIds[oe.InstanceId] = oe.CustomCardId!;
        }
        if (hadPrevOppCustom || run.ActiveCombatOpponentCustomCardIds.Count > 0)
            run.VisualBindingsRevision++;

        var p2InitialAttributes = new Dictionary<string, double>(p2Core.Attributes, StringComparer.OrdinalIgnoreCase);

        // 4. 运行权威 BazaarCore 战斗模拟（50ms 步长，支持全部社区 Mod 机制与拦截器）
        int combatSeed = Random.Shared.Next(1, int.MaxValue);
        var combatResult = CombatSimulator.Simulate(
            repo,
            p1Core,
            p2Core,
            seed: combatSeed,
            combatType: "PVP",
            recordTimeline: true,
            recordEvents: true,
            syncPermanentChanges: false,
            modifiers: null,
            sandstormEnabled: true,
            timelineSampleIntervalMs: CombatSimConverter.FrameStepMs,
            mechanicDefinitionsOverride: modCtx.RuntimeContext.MechanicsById,
            pipelineInterceptorsOverride: modCtx.RuntimeContext.PipelineInterceptors);

        bool isDraw = combatResult.IsDraw;
        bool win = !isDraw && string.Equals(combatResult.WinnerPlayerId, "player", StringComparison.OrdinalIgnoreCase);
        if (isDraw) arena.Draws++;
        else if (win) arena.Wins++;
        else arena.Losses++;

        run.Victories = (uint)arena.Wins;
        run.Defeats = (uint)arena.Losses;

        // 5. 构造第 1 条消息：CombatSpawnSim（PVPCombat 状态 + 对手英雄/属性 + 对手盘面卡）
        EHero oppHero = PvpGhostPool.ParseHero(oppSpec.Hero);
        var pvpInfo = BuildArenaSimPvpOpponent(oppSpec, roundIdx, totalRounds, arena.Sid);
        run.State = ERunState.PVPCombat;
        run.CurrentPvpOpponent = pvpInfo;
        run.OpponentHero = oppHero;
        run.OpponentAttributes = RunState.CreateDefaultCombatantAttributes(
            p2Core.HealthMax,
            p2Core.HealthMax,
            prestige: Math.Clamp(oppSpec.Prestige ?? 20, 1, 99),
            level: Math.Max(1, p2Core.Level),
            gold: Math.Max(0, p2Core.Gold),
            income: Math.Max(0, p2Core.Income));
        foreach (var (attrKey, attrVal) in p2InitialAttributes)
        {
            if (string.Equals(attrKey, "Health", StringComparison.OrdinalIgnoreCase)) continue;
            if (Enum.TryParse<EPlayerAttributeType>(attrKey, ignoreCase: true, out var attrEnum))
                run.OpponentAttributes[attrEnum] = (int)Math.Round(attrVal);
        }
        run.OpponentAttributes[EPlayerAttributeType.HealthMax] = p2Core.HealthMax;
        run.OpponentAttributes[EPlayerAttributeType.Health] = p2Core.HealthMax;

        if (combatResult.Timeline.Count > 0)
        {
            var initBase = CombatSimConverter.CreateInitialPlayerBaseline(combatResult.Timeline[0], combatResult.Events);
            if (initBase.P2MaxHp > 0)
            {
                run.OpponentAttributes[EPlayerAttributeType.HealthMax] = initBase.P2MaxHp;
                run.OpponentAttributes[EPlayerAttributeType.Health] = initBase.P2Hp > 0
                    ? Math.Min(initBase.P2Hp, initBase.P2MaxHp)
                    : initBase.P2MaxHp;
            }
            if (initBase.P2Shield > 0) run.OpponentAttributes[EPlayerAttributeType.Shield] = initBase.P2Shield;
            if (initBase.P2Burn > 0) run.OpponentAttributes[EPlayerAttributeType.Burn] = initBase.P2Burn;
            if (initBase.P2Poison > 0) run.OpponentAttributes[EPlayerAttributeType.Poison] = initBase.P2Poison;
            if (initBase.P2Regen > 0) run.OpponentAttributes[EPlayerAttributeType.HealthRegen] = initBase.P2Regen;
            if (initBase.P2PercentDamageReduction > 0) run.OpponentAttributes[EPlayerAttributeType.PercentDamageReduction] = initBase.P2PercentDamageReduction;
            run.OpponentAttributes[EPlayerAttributeType.RageMax] = initBase.P2RageMax;
            if (initBase.P2EnragedDurationMax > 0) run.OpponentAttributes[EPlayerAttributeType.EnragedDurationMax] = initBase.P2EnragedDurationMax;
            if (initBase.P2TempoGainCooldownMax > 0) run.OpponentAttributes[EPlayerAttributeType.TempoGainCooldownMax] = initBase.P2TempoGainCooldownMax;
        }

        spawnEvents.Add(new GameSimEventPlayerInitialized
        {
            CombatantId = ECombatantId.Opponent,
            Hero = oppHero,
        });
        spawnEvents.Add(new GameSimEventStateTransitioned(ERunState.PVPCombat, run.ResolveWireCurrentEncounterId()));
        foreach (var oe in oppEntries)
        {
            spawnEvents.Add(new GameSimEventCardSpawned(
                oe.InstanceId,
                oe.TemplateId.ToString(),
                oe.Type,
                ECombatantId.Opponent,
                oe.Section,
                oe.Socket));
        }

        var combatSpawnSim = run.BuildFullGameSim(spawnEvents, oppEntries, pvpInfo);

        // 6. 构造第 2 条消息：标准官方 50ms CombatSim
        var p1ByInst = BuildSafeCoreCardMap(p1BoardEntries, "p1");
        var p2ByInst = BuildSafeCoreCardMap(oppEntries, "p2");
        var combatSim = CombatSimConverter.ToCombatSim(
            combatResult,
            repo,
            p1ByInst,
            p2ByInst,
            p1BoardEntries,
            oppEntries,
            pveGoldReceived: 0,
            pveXpReceived: 0,
            isDrawOverride: isDraw ? true : null,
            resolveWireTemplateGuid: id => ResolveSafeWireGuid(id, ECardType.Item, pool),
            spawnP1MaxHp: run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.HealthMax, p1Core.HealthMax),
            spawnP2MaxHp: run.OpponentAttributes.GetValueOrDefault(EPlayerAttributeType.HealthMax, p2Core.HealthMax));

        // 7. 构造第 3 条消息：CombatDespawnSim（清场 + 销毁本轮活跃 PvP 遭遇卡 + 恢复全新 Side A + 连播下一轮或完美终局清理）
        var despawnEvents = new List<IGameSimEvent>();
        foreach (var oe in oppEntries)
            despawnEvents.Add(new GameSimEventCardDisposed(oe.InstanceId, ECardDisposalReason.Cleared));

        // 战后统一销毁本轮活跃 PvP 对手遭遇卡，清空 ActiveEncounterCardInstanceId / CurrentEncounterId（对齐 RunEngine.cs L4686/4694）
        if (!string.IsNullOrEmpty(run.ActiveEncounterCardInstanceId) &&
            run.Cards.Remove(run.ActiveEncounterCardInstanceId, out var finishedActiveEnc))
        {
            despawnEvents.Add(new GameSimEventCardDisposed(finishedActiveEnc.InstanceId, ECardDisposalReason.Cleared));
        }
        run.ActiveEncounterCardInstanceId = null;
        run.CurrentEncounterId = null;

        // 清空非战斗态对手属性（避免退战重置 100/100 触发客户端虚假最大生命飘字）
        run.ClearNonCombatOpponentState();

        // 恢复我方满血基线（确保连播每轮开打前我方状态纯净如初）
        int sideAMaxHp = Math.Max(1, arena.SideA.HealthMax);
        run.SetBasePlayerAttribute(EPlayerAttributeType.HealthMax, sideAMaxHp);
        run.PlayerAttributes[EPlayerAttributeType.Health] = sideAMaxHp;
        run.PlayerAttributes[EPlayerAttributeType.Shield] = Math.Max(0, arena.SideA.Shield);
        run.PlayerAttributes[EPlayerAttributeType.Burn] = Math.Max(0, arena.SideA.Burn);
        run.PlayerAttributes[EPlayerAttributeType.Poison] = Math.Max(0, arena.SideA.Poison);

        GameSim combatDespawnSim;
        if (arena.RoundIndex + 1 < arena.Opponents.Count)
        {
            // 1vN 连播：推进至下一轮、切回 Choice 并发出下一号对手头像卡
            arena.RoundIndex++;
            var nextOpp = arena.Opponents[arena.RoundIndex];
            EHero nextHero = PvpGhostPool.ParseHero(nextOpp.Hero);

            run.Day = (uint)(arena.RoundIndex + 1);
            run.Hour = 6;
            run.State = ERunState.Choice;
            run.CurrentEncounterId = null;
            run.SelectionRules = new TSelectionContextRules
            {
                CanSelectMultiple = false,
                SelectionIsFree = true,
                CanExit = false,
            };

            var nextPvpInfo = BuildArenaSimPvpOpponent(nextOpp, arena.RoundIndex, arena.TotalRounds, arena.Sid);
            run.CurrentPvpOpponent = nextPvpInfo;
            run.OpponentHero = nextHero;

            var nextEnc = DealRoundOpponentEncounterCard(arena, run, nextOpp, pool, repo);

            despawnEvents.Add(new GameSimEventRunDayChanged(run.Day));
            despawnEvents.Add(new GameSimEventPlayerInitialized
            {
                CombatantId = ECombatantId.Opponent,
                Hero = nextHero,
            });
            despawnEvents.Add(new GameSimEventCardDealt(nextEnc.InstanceId, nextEnc.TemplateId.ToString(), ECardType.PvpEncounter));
            despawnEvents.Add(new GameSimEventStateTransitioned(ERunState.Choice, null));

            combatDespawnSim = run.BuildFullGameSim(despawnEvents, pvpOpponent: nextPvpInfo);
        }
        else
        {
            // 末轮结算：跃迁至 EndRunVictory / EndRunDefeat + RunCompleted（0 XP / 0 宝箱），立即清除竞技场会话！
            bool overallVictory = arena.TotalRounds == 1
                ? win
                : (arena.Wins > arena.Losses || (arena.Wins == arena.Losses && win));
            ERunState endState = overallVictory ? ERunState.EndRunVictory : ERunState.EndRunDefeat;
            run.State = endState;

            despawnEvents.Add(new GameSimEventStateTransitioned(endState, null));
            despawnEvents.Add(new GameSimEventRunCompleted(new CompleteRunResult
            {
                XpEarned = 0,
                ChestCount = 0,
                TournamentEndRun = null,
            }));

            combatDespawnSim = run.BuildFullGameSim(despawnEvents);

            arena.IsCompleted = true;
            _arenaSessions.RemoveBySid(arena.Sid);
        }

        return new NetMessageAggregate(new List<INetMessage>
        {
            new NetMessageGameSim(combatSpawnSim),
            new NetMessageCombatSim(combatSim),
            new NetMessageGameSim(combatDespawnSim),
        });
    }

    private INetMessage HandleMoveItem(
        ArenaDuelSession arena,
        RunState run,
        string instanceId,
        List<EContainerSocketId>? targetSockets,
        EInventorySection targetSection,
        ServerModHost.RunModContext modCtx,
        long rid)
    {
        if (arena.IsCompleted || run.State != ERunState.Choice)
            return BuildArenaErrorReply(new MoveItemCommand(), run, rid, "仅可在开战前拖拽调整站位。");

        if (string.IsNullOrEmpty(instanceId) || !run.Cards.TryGetValue(instanceId, out var card) ||
            card.Owner != ECombatantId.Player || card.Type != ECardType.Item || card.CoreCard == null)
        {
            return BuildArenaErrorReply(new MoveItemCommand(), run, rid, "未找到可移动的我方物品。");
        }

        // 竞技场所有物品保持在 Hand（10 格全开）内自由换位，避免拖进空储藏箱导致战斗缺卡
        if (targetSection == EInventorySection.Stash)
            return BuildArenaErrorReply(new MoveItemCommand(), run, rid, "3D 竞技场仅支持在场上 10 格内调整站位。");

        run.HandGrid.UnlockedMask = AllTenSlotsMask;
        var coreCard = card.CoreCard;
        int desiredSlot = targetSockets is { Count: > 0 } ? targetSockets.Min(s => (int)s) : -1;

        var preSlots = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var c in run.Cards.Values)
        {
            if (c.Owner == ECombatantId.Player && c.Type == ECardType.Item && c.Section == EInventorySection.Hand && c.Socket.HasValue)
                preSlots[c.InstanceId] = (int)c.Socket.Value;
        }

        List<int>? officialSockets = null;
        if (targetSockets is { Count: > 0 })
        {
            officialSockets = targetSockets.Select(s => (int)s).ToList();
        }
        else if (desiredSlot >= 0)
        {
            officialSockets = new List<int>(coreCard.SlotWidth);
            for (int i = 0; i < coreCard.SlotWidth; i++)
                officialSockets.Add(desiredSlot + i);
        }

        bool movedOk = false;
        if (officialSockets != null)
            movedOk = run.HandGrid.TryMoveSameGridSocketOps(coreCard, officialSockets);
        if (!movedOk && desiredSlot >= 0)
            movedOk = run.HandGrid.TryPlaceWithDisplaceOrSwap(coreCard, desiredSlot);

        if (!movedOk)
            return BuildArenaErrorReply(new MoveItemCommand(), run, rid, "目标槽位空间不足，无法移动该物品。");

        var events = new List<IGameSimEvent>();
        var dirtyCardIds = new HashSet<string>(StringComparer.Ordinal) { card.InstanceId };

        foreach (var gc in run.HandGrid.Cards)
        {
            if (!run.Cards.TryGetValue(gc.InstanceId, out var entry)) continue;
            int newSlot = Math.Clamp(gc.StartSlot, 0, 9);
            entry.Section = EInventorySection.Hand;
            entry.Socket = (EContainerSocketId)newSlot;
            if (!preSlots.TryGetValue(entry.InstanceId, out int oldSlot) || oldSlot != newSlot ||
                string.Equals(entry.InstanceId, card.InstanceId, StringComparison.Ordinal))
            {
                dirtyCardIds.Add(entry.InstanceId);
                events.Add(new GameSimEventCardMoved(entry.InstanceId, ECombatantId.Player, EInventorySection.Hand, (EContainerSocketId)newSlot));
            }

            // 同步更新 arena.SideA.Items 对应槽位，确保连播与重连均保留玩家刚摆好的站位
            if (arena.PlayerItemIndexByInstanceId.TryGetValue(entry.InstanceId, out int specIdx) &&
                arena.SideA.Items != null && specIdx >= 0 && specIdx < arena.SideA.Items.Count)
            {
                arena.SideA.Items[specIdx].Socket = newSlot;
                arena.SideA.Items[specIdx].Slot = newSlot;
            }
        }

        // 实时重算局外光环（邻接加成/炉灶冰柜温控等）并增量刷新卡牌面板数值
        var moveAccountRules = !string.IsNullOrWhiteSpace(arena.AccountId) ? _ruleStore.Get(arena.AccountId) : null;
        RecalculateArenaOutOfCombatAuras(run, modCtx.Repository, events, dirtyCardIds, moveAccountRules);

        return new NetMessageAggregate(new List<INetMessage>
        {
            new NetMessageGameSim(run.BuildDeltaGameSim(events, dirtyCardIds)),
        });
    }

    private INetMessage HandleAbandon(ArenaDuelSession arena, RunState run)
    {
        var events = new List<IGameSimEvent>();
        if (!arena.IsCompleted && run.State is not (ERunState.EndRunVictory or ERunState.EndRunDefeat or ERunState.Shutdown))
        {
            run.State = ERunState.EndRunDefeat;
            events.Add(new GameSimEventStateTransitioned(ERunState.EndRunDefeat, null));
            events.Add(new GameSimEventRunCompleted(new CompleteRunResult
            {
                XpEarned = 0,
                ChestCount = 0,
                TournamentEndRun = null,
            }));
        }

        arena.IsCompleted = true;
        _arenaSessions.RemoveBySid(arena.Sid);

        return new NetMessageAggregate(new List<INetMessage>
        {
            new NetMessageGameSim(run.BuildFullGameSim(events)),
        });
    }

    private INetMessage HandleExitCurrentState(
        ArenaDuelSession arena,
        RunState run,
        ServerModHost.RunModContext modCtx)
    {
        var events = new List<IGameSimEvent>();
        if (!arena.IsCompleted && run.State == ERunState.Choice && run.SelectionSet.Count == 0 && arena.CurrentOpponent != null)
        {
            var nextEnc = DealRoundOpponentEncounterCard(arena, run, arena.CurrentOpponent, modCtx.Pool, modCtx.Repository);
            events.Add(new GameSimEventCardDealt(nextEnc.InstanceId, nextEnc.TemplateId.ToString(), ECardType.PvpEncounter));
            events.Add(new GameSimEventStateTransitioned(ERunState.Choice, null));
        }

        return new NetMessageAggregate(new List<INetMessage>
        {
            new NetMessageGameSim(run.BuildFullGameSim(events)),
        });
    }

    private static INetMessage BuildArenaErrorReply(INetCommand cmd, RunState run, long rid, string message)
    {
        var err = new NetMessageError($"arena_{rid}_err", EResponseErrorType.NotAllowed, message);
        if (GameServerEndpoints.ShouldAttachStateSyncOnCommandError(cmd, run.State))
        {
            return new NetMessageAggregate(new List<INetMessage>
            {
                err,
                new NetMessageGameStateSync(run.BuildSnapshot()),
            });
        }
        return err;
    }

    // =========================================================================
    // 5. 临时 RunState 构建、分享码编解码与盘面转换辅助
    // =========================================================================

    private RunState BuildEphemeralArenaRunState(
        ArenaDuelSession arena,
        Guid gameModeId,
        EPlayMode playMode,
        ServerModHost.RunModContext modCtx)
    {
        var repo = modCtx.Repository;
        var pool = modCtx.Pool;
        var sideA = arena.SideA;
        EHero hero = PvpGhostPool.ParseHero(sideA.Hero);
        int maxHp = Math.Max(1, sideA.HealthMax);
        int prestige = Math.Clamp(sideA.Prestige ?? 20, 1, 99);
        int level = Math.Max(1, sideA.Level);
        int gold = Math.Max(0, sideA.Gold);
        int income = Math.Max(0, sideA.Income ?? GameDefaults.StartingIncome);

        var run = new RunState
        {
            RunId = arena.Sid,
            GameModeId = gameModeId == Guid.Empty ? pool.DefaultGameModeId : gameModeId,
            Hero = hero,
            PlayMode = playMode == EPlayMode.Tournament ? EPlayMode.Unranked : playMode,
            AccountId = arena.AccountId,
            Username = arena.Username,
            Day = (uint)(arena.RoundIndex + 1),
            Hour = 6,
            Victories = (uint)arena.Wins,
            Defeats = (uint)arena.Losses,
            State = ERunState.Choice,
            StartSelectionDone = true,
            HandSocketUnlockMask = AllTenSlotsMask,
            CustomRules = new CustomRunRuleSet
            {
                SpecialModeId = ESpecialModeId.SandboxLab,
                SelectedModIds = arena.ModIds.ToList(),
            },
            SelectionRules = new TSelectionContextRules
            {
                CanSelectMultiple = false,
                SelectionIsFree = true,
                CanExit = false,
            },
        };

        run.SetBasePlayerAttribute(EPlayerAttributeType.HealthMax, maxHp);
        run.PlayerAttributes[EPlayerAttributeType.Health] = maxHp;
        run.SetBasePlayerAttribute(EPlayerAttributeType.Prestige, prestige);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Level, level);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Gold, gold);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Income, income);
        if (sideA.HealthRegen > 0) run.SetBasePlayerAttribute(EPlayerAttributeType.HealthRegen, sideA.HealthRegen);
        if (sideA.Shield > 0) run.PlayerAttributes[EPlayerAttributeType.Shield] = sideA.Shield;
        if (sideA.Burn > 0) run.PlayerAttributes[EPlayerAttributeType.Burn] = sideA.Burn;
        if (sideA.Poison > 0) run.PlayerAttributes[EPlayerAttributeType.Poison] = sideA.Poison;
        if (sideA.PercentDamageReduction > 0) run.SetBasePlayerAttribute(EPlayerAttributeType.PercentDamageReduction, Math.Clamp(sideA.PercentDamageReduction, 0, 100));

        // 构建 Side A 物品、技能与插槽效果，写入 run.Cards 与 run.HandGrid
        var accountRules = !string.IsNullOrWhiteSpace(arena.AccountId) ? _ruleStore.Get(arena.AccountId) : null;
        arena.PlayerItemIndexByInstanceId.Clear();
        var sideACore = BuildPlayerStateFromSpec(sideA, "player", "ap", repo, arena.PlayerItemIndexByInstanceId, customRules: accountRules);

        foreach (var itemCi in sideACore.Hand.Cards)
        {
            var entry = CreateOwnedArenaEntry(itemCi, ECardType.Item, ECombatantId.Player, EInventorySection.Hand, (EContainerSocketId)Math.Clamp(itemCi.StartSlot, 0, 9), run, pool, repo);
            run.Cards[entry.InstanceId] = entry;
            if (!run.HandGrid.TryPlaceOrShift(itemCi, Math.Clamp(itemCi.StartSlot, 0, 9)))
                run.HandGrid.TryAddAuto(itemCi);
        }
        foreach (var placedCi in run.HandGrid.Cards)
        {
            if (run.Cards.TryGetValue(placedCi.InstanceId, out var placedEntry))
                placedEntry.Socket = (EContainerSocketId)Math.Clamp(placedCi.StartSlot, 0, 9);
        }

        foreach (var skillCi in sideACore.Skills)
        {
            var entry = CreateOwnedArenaEntry(skillCi, ECardType.Skill, ECombatantId.Player, null, null, run, pool, repo);
            run.Cards[entry.InstanceId] = entry;
        }

        foreach (var seCi in sideACore.SocketEffects)
        {
            var entry = CreateOwnedArenaEntry(seCi, ECardType.SocketEffect, ECombatantId.Player, EInventorySection.Hand, (EContainerSocketId)Math.Clamp(seCi.StartSlot, 0, 9), run, pool, repo);
            run.Cards[entry.InstanceId] = entry;
        }

        // 重算局外光环，使进入 3D 棋盘时玩家卡牌面板呈现真实光环后数值
        RecalculateArenaOutOfCombatAuras(run, repo, events: null, dirtyCardIds: null, customRulesOverride: accountRules);

        // 发出当前轮 PvP 对手遭遇卡并配置对手头像信息
        if (arena.CurrentOpponent != null)
        {
            var opp = arena.CurrentOpponent;
            run.CurrentPvpOpponent = BuildArenaSimPvpOpponent(opp, arena.RoundIndex, arena.TotalRounds, arena.Sid);
            run.OpponentHero = PvpGhostPool.ParseHero(opp.Hero);
            DealRoundOpponentEncounterCard(arena, run, opp, pool, repo);
        }

        return run;
    }

    private static RunState.CardEntry DealRoundOpponentEncounterCard(
        ArenaDuelSession arena,
        RunState run,
        ArenaBoardSpec oppSpec,
        CardPool pool,
        GameDataRepository repo)
    {
        var pvpTpl = pool.Get(ShopEngine.Hour6PvpCardId)
            ?? pool.OfType("PvpEncounter").FirstOrDefault()
            ?? new CardPool.CardTemplate
            {
                Id = ShopEngine.Hour6PvpCardId,
                InternalName = "Hour 6 PvP",
                Type = "PvpEncounter",
                Size = "Medium",
                StartingTier = "Bronze",
                Heroes = ["Common"],
                SpawningEligibility = "Always",
            };

        Guid wireGuid = ResolveSafeWireGuid(pvpTpl.Id, ECardType.PvpEncounter, pool);
        string instId = $"arena_enc_r{arena.RoundIndex}_{Guid.NewGuid():N}"[..24];
        var entry = new RunState.CardEntry
        {
            InstanceId = instId,
            TemplateId = wireGuid,
            Type = ECardType.PvpEncounter,
            Size = ShopEngine.ParseSize(pvpTpl.Size),
            Tier = ShopEngine.ParseTier(pvpTpl.StartingTier),
            Owner = null,
            Section = null,
            Socket = null,
            State = ECardState.Alive,
        };
        RunState.PopulateMetaFromTemplate(entry, pvpTpl, repo.GetCard(pvpTpl.Id));

        run.Cards[entry.InstanceId] = entry;
        run.SelectionSet.Clear();
        run.SelectionSet.Add(entry.InstanceId);
        arena.CurrentEncounterInstanceId = entry.InstanceId;
        run.CurrentPvpOpponent = BuildArenaSimPvpOpponent(oppSpec, arena.RoundIndex, arena.TotalRounds, arena.Sid);
        return entry;
    }

    /// <summary>
    /// 计算竞技场盘面所需的最小安全附魔槽位上限：
    /// 综合对局/账号自定义规则、激活海克斯（含盘面技能里的虚拟海克斯）、外部保底值与盘面所有卡牌当前已持有的最大非 Tiny 附魔层数，
    /// 确保多附魔阵容在竞技场预览与对战中绝不被静默截断为单槽。
    /// </summary>
    private static int ResolveArenaMaxEnchantmentSlots(
        RunState? run = null,
        CustomRunRuleSet? customRules = null,
        IEnumerable<CardInstance?>? cards = null,
        IEnumerable<CardInstance?>? skills = null,
        IEnumerable<ArenaSkillSpec>? specSkills = null,
        int explicitSlotFloor = 1)
    {
        return PlayerStateFactory.ComputeEffectiveMaxEnchantmentSlots(
            run: run,
            customRules: customRules,
            cards: cards,
            skills: skills,
            extraSkillTemplateIds: specSkills?.Select(s => s?.TemplateId),
            explicitSlotFloor: explicitSlotFloor,
            includeRunCardsFloor: false);
    }

    private static PlayerState BuildFreshCombatSideAFromRun(
        RunState run,
        ArenaBoardSpec sideASpec,
        List<RunState.CardEntry> p1BoardEntries,
        CustomRunRuleSet? customRulesOverride = null)
    {
        int hpMax = Math.Max(1, sideASpec.HealthMax);
        int prestige = Math.Clamp(sideASpec.Prestige ?? 20, 1, 99);
        int gold = Math.Max(0, sideASpec.Gold);
        int income = Math.Max(0, sideASpec.Income ?? GameDefaults.StartingIncome);
        string heroStr = (run.Hero == EHero.Common ? EHero.Vanessa : run.Hero).ToString();
        int maxEnchantmentSlots = ResolveArenaMaxEnchantmentSlots(
            run: run,
            customRules: customRulesOverride ?? run.CustomRules,
            cards: p1BoardEntries.Select(e => e.CoreCard),
            skills: p1BoardEntries.Where(e => e.Type == ECardType.Skill).Select(e => e.CoreCard));

        var ps = PlayerStateFactory.CreateForArena(
            playerId: "player",
            displayName: string.IsNullOrWhiteSpace(sideASpec.Name) ? run.Username : sideASpec.Name,
            hero: heroStr,
            initialHealthMax: hpMax,
            initialPrestige: prestige,
            initialGold: gold,
            initialIncome: income,
            unlockedHandSlots: 10,
            day: (int)Math.Max(1u, run.Day),
            hour: 6,
            level: Math.Max(1, sideASpec.Level),
            wins: Math.Max(0, sideASpec.Wins),
            losses: Math.Max(0, sideASpec.Losses),
            initialShield: Math.Max(0, sideASpec.Shield),
            initialBurn: Math.Max(0, sideASpec.Burn),
            initialPoison: Math.Max(0, sideASpec.Poison),
            run: run,
            customRules: customRulesOverride ?? run.CustomRules,
            cards: p1BoardEntries.Select(e => e.CoreCard),
            skills: p1BoardEntries.Where(e => e.Type == ECardType.Skill).Select(e => e.CoreCard),
            explicitSlotFloor: maxEnchantmentSlots);
        ps.Attributes["Income"] = income;
        if (sideASpec.HealthRegen > 0) ps.Attributes["HealthRegen"] = sideASpec.HealthRegen;
        if (sideASpec.CritChance > 0) ps.Attributes["CritChance"] = Math.Clamp(sideASpec.CritChance, 0, 100);
        if (sideASpec.PercentDamageReduction > 0) ps.Attributes["PercentDamageReduction"] = Math.Clamp(sideASpec.PercentDamageReduction, 0, 100);
        ps.Hand.UnlockedMask = AllTenSlotsMask;

        foreach (var entry in p1BoardEntries
                     .Where(e => e.Type == ECardType.Item && e.Section != EInventorySection.Stash && e.CoreCard != null)
                     .OrderBy(e => e.Socket.HasValue ? (int)e.Socket.Value : 99))
        {
            var clone = entry.CoreCard.CloneNonCombatState(entry.InstanceId);
            clone.RefillAmmoToMax();
            int slot = entry.Socket.HasValue ? (int)entry.Socket.Value : Math.Clamp(clone.StartSlot, 0, 9);
            if (!ps.Hand.TryPlaceOrShift(clone, slot))
                ps.Hand.TryAddAuto(clone);
        }

        foreach (var entry in p1BoardEntries.Where(e => e.Type == ECardType.Skill && e.CoreCard != null))
        {
            ps.Skills.Add(entry.CoreCard.CloneNonCombatState(entry.InstanceId));
        }

        foreach (var entry in p1BoardEntries.Where(e => e.Type == ECardType.SocketEffect && e.CoreCard != null))
        {
            var clone = entry.CoreCard.CloneNonCombatState(entry.InstanceId);
            clone.StartSlot = entry.Socket.HasValue ? (int)entry.Socket.Value : Math.Clamp(clone.StartSlot, 0, 9);
            ps.SocketEffects.Add(clone);
        }

        ps.PrepareForCombat();
        return ps;
    }

    private static PlayerState BuildArenaOutOfCombatLivePlayerState(
        RunState run,
        CustomRunRuleSet? customRulesOverride = null)
    {
        var ownedEntries = run.Cards.Values
            .Where(c => c.Owner == ECombatantId.Player && c.CoreCard != null)
            .ToList();
        int maxEnchantmentSlots = ResolveArenaMaxEnchantmentSlots(
            run: run,
            customRules: customRulesOverride ?? run.CustomRules,
            cards: ownedEntries.Select(c => c.CoreCard),
            skills: ownedEntries.Where(c => c.Type == ECardType.Skill).Select(c => c.CoreCard));

        var p1Live = PlayerStateFactory.CreateForArena(
            playerId: "player",
            displayName: run.Username,
            hero: (run.Hero == EHero.Common ? EHero.Vanessa : run.Hero).ToString(),
            initialHealthMax: Math.Max(1, run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.HealthMax, GameDefaults.StartingHealth)),
            initialPrestige: run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Prestige, 20),
            initialGold: run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Gold, 0),
            initialIncome: run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Income, GameDefaults.StartingIncome),
            unlockedHandSlots: 10,
            day: (int)Math.Max(1u, run.Day),
            hour: (int)Math.Max(1u, run.Hour),
            level: Math.Max(1, run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Level, 1)),
            run: run,
            customRules: customRulesOverride ?? run.CustomRules,
            cards: ownedEntries.Select(c => c.CoreCard),
            skills: ownedEntries.Where(c => c.Type == ECardType.Skill).Select(c => c.CoreCard),
            explicitSlotFloor: maxEnchantmentSlots,
            applyLayeredPlayerState: true);
        p1Live.Hand.UnlockedMask = run.UnlockedSlots;
        return p1Live;
    }

    private static void RecalculateArenaOutOfCombatAuras(
        RunState run,
        GameDataRepository repo,
        List<IGameSimEvent>? events,
        HashSet<string>? dirtyCardIds,
        CustomRunRuleSet? customRulesOverride = null)
    {
        var p1Live = BuildArenaOutOfCombatLivePlayerState(run, customRulesOverride);

        foreach (var entry in run.Cards.Values
                     .Where(c => c.Owner == ECombatantId.Player && c.Type == ECardType.Item && c.CoreCard != null)
                     .OrderBy(c => c.Socket.HasValue ? (int)c.Socket.Value : 99))
        {
            int slot = entry.Socket.HasValue ? (int)entry.Socket.Value : Math.Clamp(entry.CoreCard.StartSlot, 0, 9);
            if (!p1Live.Hand.TryPlaceOrShift(entry.CoreCard, slot))
                p1Live.Hand.TryAddAuto(entry.CoreCard);
        }
        foreach (var entry in run.Cards.Values.Where(c => c.Owner == ECombatantId.Player && c.Type == ECardType.Skill && c.CoreCard != null))
            p1Live.Skills.Add(entry.CoreCard);
        foreach (var entry in run.Cards.Values.Where(c => c.Owner == ECombatantId.Player && c.Type == ECardType.SocketEffect && c.CoreCard != null))
        {
            if (entry.Socket.HasValue) entry.CoreCard.StartSlot = (int)entry.Socket.Value;
            p1Live.SocketEffects.Add(entry.CoreCard);
        }

        var batch = OutOfCombatController.RecalculateOutOfCombatAuras(
            p1Live,
            repo,
            activeEncounterCard: null,
            selectionCards: null,
            captureAuraSnapshots: true);

        var covered = run.EmitOutOfCombatAuraDiffs(batch.FinalAuraSnapshots, events, dirtyCardIds: dirtyCardIds);
        var diffs = run.SyncAllEntriesFromCoreCardsAndDiff(
            repo.GameMode.StandardPrices,
            dirtyCardIds: dirtyCardIds,
            emitSyntheticRefreshEvent: events != null,
            alreadyCoveredByRealAuraIds: covered);
        events?.AddRange(diffs);
    }

    private static List<RunState.CardEntry> BuildTransientOpponentEntries(
        PlayerState p2Core,
        RunState run,
        CardPool pool,
        GameDataRepository repo)
    {
        var entries = new List<RunState.CardEntry>(p2Core.Hand.Cards.Count + p2Core.Skills.Count + p2Core.SocketEffects.Count);
        foreach (var c in p2Core.Hand.Cards)
        {
            entries.Add(CreateOwnedArenaEntry(
                c, ECardType.Item, ECombatantId.Opponent, EInventorySection.Hand,
                (EContainerSocketId)Math.Clamp(c.StartSlot, 0, 9), run, pool, repo));
        }
        foreach (var s in p2Core.Skills)
        {
            if (MonsterPool.IsBlockedDebugOrBlankArtSkill(s.Template)) continue;
            entries.Add(CreateOwnedArenaEntry(s, ECardType.Skill, ECombatantId.Opponent, null, null, run, pool, repo));
        }
        foreach (var se in p2Core.SocketEffects)
        {
            entries.Add(CreateOwnedArenaEntry(
                se, ECardType.SocketEffect, ECombatantId.Opponent, EInventorySection.Hand,
                (EContainerSocketId)Math.Clamp(se.StartSlot, 0, 9), run, pool, repo));
        }
        return entries;
    }

    private static RunState.CardEntry CreateOwnedArenaEntry(
        CardInstance ci,
        ECardType type,
        ECombatantId owner,
        EInventorySection? section,
        EContainerSocketId? socket,
        RunState run,
        CardPool pool,
        GameDataRepository repo)
    {
        var poolTpl = pool.Get(ci.Template.Id);
        Guid wireGuid = ResolveSafeWireGuid(ci.Template.Id, type, pool);
        string? customCardId = RunState.ResolveCustomCardId(ci.Template.Id, wireGuid, poolTpl);
        if (!string.IsNullOrWhiteSpace(customCardId))
            run.VisualBindingsRevision++;

        var entry = new RunState.CardEntry
        {
            InstanceId = ci.InstanceId,
            TemplateId = wireGuid,
            CustomCardId = customCardId,
            Type = type,
            Size = ci.EffectiveSize switch
            {
                CardSize.Small => ECardSize.Small,
                CardSize.Large => ECardSize.Large,
                _ => ECardSize.Medium,
            },
            Tier = ShopEngine.ParseTier(ci.Tier.ToString()),
            Enchantment = !string.IsNullOrWhiteSpace(ci.Enchantment) && Enum.TryParse<EEnchantmentType>(ci.Enchantment, true, out var ench) ? ench : null,
            Owner = owner,
            Section = section,
            Socket = socket,
            State = ECardState.Alive,
        };
        entry.BindAlignedCoreCard(ci);
        RunState.PopulateMetaFromTemplate(entry, poolTpl, ci.Template);
        run.SyncEntryFromCoreCardAndDiff(entry, repo.GameMode.StandardPrices, emitAuraRefreshEvent: false);
        return entry;
    }

    public static SimPvpOpponent BuildArenaSimPvpOpponent(
        ArenaBoardSpec oppSpec,
        int roundIndex,
        int totalRounds,
        string arenaSid)
    {
        EHero oppHero = PvpGhostPool.ParseHero(oppSpec.Hero);
        string bannerName = FormatArenaOpponentBannerName(oppSpec, roundIndex, totalRounds);
        string uniqueOppAccId = $"{arenaSid}_r{roundIndex}_{oppHero}";

        // Wave 2：竞技场匿名/无账号对手统一留空串回退官方纯净默认藏品，严禁塞入 "default_cardback_bazaar" 等非 GUID 伪串
        var loadout = new BazaarCollectionLoadout
        {
            accountId = uniqueOppAccId,
            boardId = "",
            carpetId = "",
            cardBackId = "",
        };
        var collection = new List<CollectionItemInstanceResponse>();

        return new SimPvpOpponent(
            name: bannerName,
            titlePrefix: "Arena",
            titleSuffix: totalRounds > 1 ? $"Round {roundIndex + 1}/{totalRounds}" : "Duel",
            rank: ERank.Gold,
            rating: 1500,
            division: 1,
            victories: (uint)Math.Max(0, oppSpec.Wins),
            prestige: Math.Clamp(oppSpec.Prestige ?? 20, 1, 99),
            level: Math.Max(1, oppSpec.Level),
            hero: oppHero,
            playerLoadoutResponse: loadout,
            playerCollection: collection);
    }

    private static string FormatArenaOpponentBannerName(ArenaBoardSpec oppSpec, int roundIndex, int totalRounds)
    {
        string rawName = !string.IsNullOrWhiteSpace(oppSpec.Name)
            ? AccountStore.SanitizeDisplayText(oppSpec.Name, 20)
            : PlannerCatalogConstants.GetHeroNameZh(oppSpec.Hero);
        if (string.IsNullOrWhiteSpace(rawName))
            rawName = oppSpec.Hero;
        return $"竞技场 {roundIndex + 1}/{Math.Max(1, totalRounds)} · {rawName}";
    }

    public static void AddArenaCollectionEntry(List<CollectionItemInstanceResponse> list, string? rawItemId)
    {
        if (string.IsNullOrWhiteSpace(rawItemId)) return;
        if (!Guid.TryParse(rawItemId.Trim(), out var itemGuid) || itemGuid == Guid.Empty) return;
        if (list.Any(x => x.ItemId == itemGuid || x.Id == itemGuid)) return;
        list.Add(new CollectionItemInstanceResponse
        {
            // 对齐原版 Data.UpdateOpponentCollectibles() 契约（x.Id == loadoutId -> x.ItemId）
            Id = itemGuid,
            ItemId = itemGuid,
            MintNumber = 1,
        });
    }

    // =========================================================================
    // 6. BoardSpec 校验、Mod 解析、PlayerState 构造与分享码编解码
    // =========================================================================

    private sealed record ResolvedMatchup(
        ArenaBoardSpec SideA,
        List<ArenaBoardSpec> Opponents,
        ServerModHost.RunModContext ModCtx);

    private ArenaOpResult<ResolvedMatchup> ResolveMatchupSpecs(
        string accountId,
        ArenaBoardSpec rawSideA,
        IReadOnlyList<ArenaBoardSpec> rawOpponents)
    {
        var rules = !string.IsNullOrWhiteSpace(accountId) ? _ruleStore.Get(accountId) : new CustomRunRuleSet();
        var modIdsHint = new List<string>(rules.SelectedModIds ?? new List<string>());

        var sideARes = ResolveSingleBoardSpec(rawSideA, "我方阵容", modIdsHint);
        if (!sideARes.Ok || sideARes.Data == null)
            return ArenaOpResult<ResolvedMatchup>.Fail(
                sideARes.HttpStatus, sideARes.ErrorCode ?? "BOARD_INVALID", sideARes.ErrorMessage ?? "我方阵容解析失败。");

        var resolvedOpps = new List<ArenaBoardSpec>(rawOpponents.Count);
        for (int i = 0; i < rawOpponents.Count; i++)
        {
            var oppRes = ResolveSingleBoardSpec(rawOpponents[i], $"第 {i + 1} 位敌方阵容", modIdsHint);
            if (!oppRes.Ok || oppRes.Data == null)
                return ArenaOpResult<ResolvedMatchup>.Fail(
                    oppRes.HttpStatus, oppRes.ErrorCode ?? "BOARD_INVALID", oppRes.ErrorMessage ?? $"第 {i + 1} 位敌方阵容解析失败。");
            resolvedOpps.Add(oppRes.Data);
        }

        // 收集所有引用到的模板 ID 并自动补充定义它们的已安装社区 Mod
        var allTemplateIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        CollectBoardTemplateIds(sideARes.Data, allTemplateIds);
        foreach (var o in resolvedOpps) CollectBoardTemplateIds(o, allTemplateIds);

        var modCtx = ResolveEffectiveModContextForTemplates(
            BazaarCore.Mods.RunContentSelection.FromRules(rules),
            allTemplateIds);
        var repo = modCtx.Repository;

        // 校验双方至少各含 1 张存在于有效仓库中的卡牌
        if (!HasAnyValidCardInRepo(sideARes.Data, repo))
            return ArenaOpResult<ResolvedMatchup>.Fail(
                400, "SIDE_A_EMPTY", "我方阵容未包含任何有效物品或技能（或缺少对应社区 Mod）。");

        for (int i = 0; i < resolvedOpps.Count; i++)
        {
            if (!HasAnyValidCardInRepo(resolvedOpps[i], repo))
                return ArenaOpResult<ResolvedMatchup>.Fail(
                    400, "OPPONENT_EMPTY", $"第 {i + 1} 位敌方阵容未包含任何有效物品或技能（或缺少对应社区 Mod）。");
        }

        // 补齐展示名称与默认血量
        NormalizeResolvedBoard(sideARes.Data, repo, "我方阵容");
        for (int i = 0; i < resolvedOpps.Count; i++)
            NormalizeResolvedBoard(resolvedOpps[i], repo, $"敌方 {i + 1}");

        return ArenaOpResult<ResolvedMatchup>.Success(new ResolvedMatchup(sideARes.Data, resolvedOpps, modCtx));
    }

    private ArenaOpResult<ArenaBoardSpec> ResolveSingleBoardSpec(
        ArenaBoardSpec? raw,
        string roleLabel,
        List<string> modIdsSink)
    {
        if (raw == null)
            return ArenaOpResult<ArenaBoardSpec>.Fail(400, "BOARD_INVALID", $"{roleLabel}不能为空。");

        bool hasExplicitCards = (raw.Items is { Count: > 0 }) || (raw.Skills is { Count: > 0 });
        if (!hasExplicitCards && !string.IsNullOrWhiteSpace(raw.ShareCode))
        {
            var decoded = DecodeShareCodeToBoardSpec(raw.ShareCode, raw.Day > 0 ? raw.Day : null, modIdsSink);
            if (!decoded.Ok || decoded.Data == null)
                return ArenaOpResult<ArenaBoardSpec>.Fail(decoded.HttpStatus, decoded.ErrorCode ?? "CODE_INVALID", $"{roleLabel}分享码解析失败：{decoded.ErrorMessage}");

            var fromCode = decoded.Data;
            if (!string.IsNullOrWhiteSpace(raw.Name))
                fromCode.Name = AccountStore.SanitizeDisplayText(raw.Name, 32);
            return ArenaOpResult<ArenaBoardSpec>.Success(fromCode);
        }

        var copy = raw.Clone();
        if (copy.Items == null && copy.Skills == null)
            return ArenaOpResult<ArenaBoardSpec>.Fail(400, "BOARD_EMPTY", $"{roleLabel}缺少物品/技能或有效的分享码。");

        return ArenaOpResult<ArenaBoardSpec>.Success(copy);
    }

    /// <summary>
    /// 解码 BZR1: 离线码 / BZ-XXXX-XXXX 短码 / 原始 JSON 为标准 ArenaBoardSpec：
    /// 1) 优先复用 RunBlueprintService.DecodeAndValidateCode（防压缩炸弹、深层 JSON 与 Mod 环境解析）；
    /// 2) 兼容直接压缩的单盘面 ArenaBoardSpec / GhostBoard JSON。
    /// </summary>
    public ArenaOpResult<ArenaBoardSpec> DecodeShareCodeToBoardSpec(
        string? rawCode,
        int? preferredDay = null,
        List<string>? modIdsSink = null)
    {
        if (string.IsNullOrWhiteSpace(rawCode))
            return ArenaOpResult<ArenaBoardSpec>.Fail(400, "CODE_INVALID", "分享码不能为空。");

        string trimmed = rawCode.Trim();

        // 1. 优先走官方编排台 RunBlueprintService（覆盖 BZ-XXXX-XXXX 与 BZR1: 完整蓝图）
        if (_blueprintService.DecodeAndValidateCode(
                trimmed,
                out _,
                out _,
                out var pkg,
                out _,
                out int errStatus,
                out string errCode,
                out string errMsg) && pkg != null)
        {
            if (pkg.ModEnvironment?.Mods is { Count: > 0 } && modIdsSink != null)
            {
                foreach (var m in pkg.ModEnvironment.Mods)
                {
                    if (m != null && !string.IsNullOrWhiteSpace(m.ModId) &&
                        !modIdsSink.Contains(m.ModId.Trim(), StringComparer.OrdinalIgnoreCase))
                    {
                        modIdsSink.Add(m.ModId.Trim());
                    }
                }
            }

            if (pkg.DayGhosts == null || pkg.DayGhosts.Count == 0)
                return ArenaOpResult<ArenaBoardSpec>.Fail(400, "NO_BOARD_IN_CODE", "该分享码仅包含对局种子，未包含任何盘面阵容。");

            PvpGhostPool.GhostBoard chosenBoard;
            if (preferredDay.HasValue && pkg.DayGhosts.TryGetValue(preferredDay.Value, out var exactBoard) && exactBoard != null)
            {
                chosenBoard = exactBoard;
            }
            else
            {
                int latestDay = pkg.DayGhosts.Keys.Max();
                chosenBoard = pkg.DayGhosts[latestDay];
            }

            var repo = ResolveRepositoryForMods(modIdsSink);
            string? fallbackName = !string.IsNullOrWhiteSpace(chosenBoard.DisplayName)
                ? chosenBoard.DisplayName
                : (!string.IsNullOrWhiteSpace(pkg.Title) ? pkg.Title : null);
            var spec = ConvertGhostBoardToSpec(chosenBoard, repo, fallbackName);
            spec.ShareCode = trimmed;
            return ArenaOpResult<ArenaBoardSpec>.Success(spec);
        }

        // 2. 兜底支持直接编码的单盘面 BZR1:/BZB1: 或原始 JSON
        if (TryDecodeDirectBoardPayload(trimmed, out var directSpec) && directSpec != null)
        {
            directSpec.ShareCode = trimmed;
            return ArenaOpResult<ArenaBoardSpec>.Success(directSpec);
        }

        return ArenaOpResult<ArenaBoardSpec>.Fail(
            errStatus > 0 ? errStatus : 400,
            string.IsNullOrWhiteSpace(errCode) ? "CODE_INVALID" : errCode,
            string.IsNullOrWhiteSpace(errMsg) ? "无法解析该分享码。" : errMsg);
    }

    private static bool TryDecodeDirectBoardPayload(string trimmed, out ArenaBoardSpec? spec)
    {
        spec = null;
        byte[] jsonBytes;

        if (trimmed.StartsWith("BZR1:", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("BZB1:", StringComparison.OrdinalIgnoreCase))
        {
            if (trimmed.Length > RunBlueprintService.MaxOfflineCodeChars)
                return false;
            if (!TryBase64UrlDecode(trimmed[5..], out byte[] compressed))
                return false;
            if (!RunBlueprintService.TryDecompressGzipBounded(compressed, RunBlueprintService.MaxDecompressedBytes, out jsonBytes, out _))
                return false;
        }
        else if (trimmed.StartsWith('{'))
        {
            if (Encoding.UTF8.GetByteCount(trimmed) > RunBlueprintService.MaxDecompressedBytes)
                return false;
            jsonBytes = Encoding.UTF8.GetBytes(trimmed);
        }
        else
        {
            return false;
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<ArenaBoardSpec>(jsonBytes, BoundedDecodeJsonOpts);
            if (parsed != null && ((parsed.Items is { Count: > 0 }) || (parsed.Skills is { Count: > 0 })))
            {
                spec = parsed;
                return true;
            }
        }
        catch { }

        return false;
    }

    /// <summary>
    /// 将单张 ArenaBoardSpec 编码为 100% 兼容 RunBlueprintService 的标准 BZR1: 离线分享码。
    /// </summary>
    public string EncodeBoardShareCode(
        ArenaBoardSpec board,
        GameDataRepository? repo = null,
        IReadOnlyList<string>? modIds = null)
    {
        ArgumentNullException.ThrowIfNull(board);
        var effectiveRepo = repo ?? _modHost.ActiveRepository;
        var ghost = ConvertSpecToGhostBoard(board, effectiveRepo);
        int day = Math.Clamp(board.Day > 0 ? board.Day : 1, 1, PlannerCatalogConstants.MaxLineupDays);
        string hero = CustomRunRuleSet.NormalizePlayableHeroName(board.Hero)
            ?? PlannerCatalogConstants.NormalizeHeroId(board.Hero)
            ?? "Vanessa";

        int detSeed = ComputeDeterministicBoardSeed(ghost);
        var collectedMods = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (modIds != null)
        {
            foreach (var m in modIds)
                if (!string.IsNullOrWhiteSpace(m)) collectedMods.Add(m.Trim());
        }
        CollectBoardTemplateModOrigins(board, effectiveRepo, collectedMods);

        var modEnv = PlannerCatalogConstants.BuildModEnvironmentSpec(
            collectedMods.ToList(),
            _modHost,
            effectiveRepo,
            customModeId: null);

        var pkg = new RunBlueprintPackage
        {
            SchemaVersion = 1,
            SeedAlgoVersion = SeedAlgo.Current,
            ExportScope = "events_and_ghosts",
            Title = AccountStore.SanitizeDisplayText(board.Name, PlannerCatalogConstants.MaxLineupName),
            CreatorUsername = string.Empty,
            CreatedAtUtc = DateTime.UtcNow,
            Hero = hero,
            MasterSeed = detSeed,
            SeedText = DailyChallengeSeedGenerator.FormatSeedCode(detSeed),
            IncludeRules = false,
            SourceSpecialModeId = nameof(ESpecialModeId.Standard),
            RuleSetSnapshot = null,
            ModEnvironment = modEnv,
            DayGhosts = new Dictionary<int, PvpGhostPool.GhostBoard> { [day] = ghost },
        };

        byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(pkg, CodecJsonOpts);
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
        {
            gz.Write(jsonBytes, 0, jsonBytes.Length);
        }
        return "BZR1:" + Base64UrlEncode(ms.ToArray());
    }

    public static ArenaBoardSpec ConvertGhostBoardToSpec(
        PvpGhostPool.GhostBoard ghost,
        GameDataRepository? repo,
        string? fallbackName = null)
    {
        string hero = CustomRunRuleSet.NormalizePlayableHeroName(ghost.Hero)
            ?? PlannerCatalogConstants.NormalizeHeroId(ghost.Hero)
            ?? "Vanessa";
        int day = Math.Clamp(ghost.Day > 0 ? ghost.Day : 1, 1, 30);
        string name = !string.IsNullOrWhiteSpace(fallbackName)
            ? AccountStore.SanitizeDisplayText(fallbackName, 40)
            : (!string.IsNullOrWhiteSpace(ghost.DisplayName)
                ? AccountStore.SanitizeDisplayText(ghost.DisplayName, 40)
                : $"{PlannerCatalogConstants.GetHeroNameZh(hero)} · 第{day}天");

        var items = new List<ArenaItemSpec>(ghost.Items?.Count ?? 0);
        if (ghost.Items != null)
        {
            foreach (var it in ghost.Items)
            {
                if (it == null || string.IsNullOrWhiteSpace(it.TemplateId)) continue;
                var tpl = repo?.GetCard(it.TemplateId);
                string sizeStr = tpl != null
                    ? tpl.Size
                    : (it.Width >= 3 ? "Large" : (it.Width == 2 ? "Medium" : "Small"));
                items.Add(new ArenaItemSpec
                {
                    TemplateId = it.TemplateId,
                    Name = ResolveCardLocalizedName(tpl, repo, it.ZhName, it.InternalName, it.TemplateId),
                    Socket = Math.Clamp(it.Slot, 0, 9),
                    Size = sizeStr,
                    Width = Math.Clamp(it.Width > 0 ? it.Width : ParseWidthFromSize(sizeStr), 1, 3),
                    Tier = string.IsNullOrWhiteSpace(it.Tier) ? (tpl?.StartingTier ?? "Bronze") : it.Tier,
                    Enchantment = string.IsNullOrWhiteSpace(it.Enchantment) ? null : it.Enchantment,
                    ExtraEnchantments = NormalizeExtraEnchantments(it.ExtraEnchantments, it.Enchantment),
                    Attributes = it.PermanentAttributes is { Count: > 0 }
                        ? new Dictionary<string, int>(it.PermanentAttributes, StringComparer.OrdinalIgnoreCase)
                        : null,
                    PermanentAdd = it.PermanentAdd is { Count: > 0 }
                        ? new Dictionary<string, double>(it.PermanentAdd, StringComparer.OrdinalIgnoreCase)
                        : null,
                    PermanentMult = it.PermanentMult is { Count: > 0 }
                        ? new Dictionary<string, double>(it.PermanentMult, StringComparer.OrdinalIgnoreCase)
                        : null,
                    CompletedQuests = it.CompletedQuests is { Count: > 0 } ? new List<string>(it.CompletedQuests) : null,
                    QuestProgress = it.QuestProgress is { Count: > 0 }
                        ? new Dictionary<string, double>(it.QuestProgress, StringComparer.OrdinalIgnoreCase)
                        : null,
                    ExtraTags = it.ExtraTags is { Count: > 0 } ? new List<string>(it.ExtraTags) : null,
                });
            }
        }

        var skills = new List<ArenaSkillSpec>(ghost.Skills?.Count ?? 0);
        if (ghost.Skills != null)
        {
            foreach (var sk in ghost.Skills)
            {
                if (sk == null || string.IsNullOrWhiteSpace(sk.TemplateId)) continue;
                var tpl = repo?.GetCard(sk.TemplateId);
                skills.Add(new ArenaSkillSpec
                {
                    TemplateId = sk.TemplateId,
                    Name = ResolveCardLocalizedName(tpl, repo, sk.ZhName, sk.InternalName, sk.TemplateId),
                    Tier = string.IsNullOrWhiteSpace(sk.Tier) ? (tpl?.StartingTier ?? "Bronze") : sk.Tier,
                    Attributes = sk.PermanentAttributes is { Count: > 0 }
                        ? new Dictionary<string, int>(sk.PermanentAttributes, StringComparer.OrdinalIgnoreCase)
                        : null,
                    PermanentAdd = sk.PermanentAdd is { Count: > 0 }
                        ? new Dictionary<string, double>(sk.PermanentAdd, StringComparer.OrdinalIgnoreCase)
                        : null,
                    PermanentMult = sk.PermanentMult is { Count: > 0 }
                        ? new Dictionary<string, double>(sk.PermanentMult, StringComparer.OrdinalIgnoreCase)
                        : null,
                    ExtraTags = sk.ExtraTags is { Count: > 0 } ? new List<string>(sk.ExtraTags) : null,
                });
            }
        }

        var socketEffects = new List<ArenaSocketEffectSpec>(ghost.SocketEffects?.Count ?? 0);
        if (ghost.SocketEffects != null)
        {
            foreach (var se in ghost.SocketEffects)
            {
                if (se == null || string.IsNullOrWhiteSpace(se.TemplateId)) continue;
                socketEffects.Add(new ArenaSocketEffectSpec
                {
                    Socket = Math.Clamp(se.Slot, 0, 9),
                    EffectType = ResolveSocketEffectTypeName(se.TemplateId),
                    TemplateId = se.TemplateId,
                    Tier = string.IsNullOrWhiteSpace(se.Tier) ? "Diamond" : se.Tier,
                    Enchantment = string.IsNullOrWhiteSpace(se.Enchantment) ? null : se.Enchantment,
                    Attributes = se.PermanentAttributes is { Count: > 0 }
                        ? new Dictionary<string, int>(se.PermanentAttributes, StringComparer.OrdinalIgnoreCase)
                        : null,
                });
            }
        }

        return new ArenaBoardSpec
        {
            Name = name,
            Hero = hero,
            Day = day,
            Level = Math.Clamp(ghost.Level > 0 ? ghost.Level : Math.Max(1, day), 1, 99),
            HealthMax = Math.Clamp(ghost.HealthMax > 0 ? ghost.HealthMax : PvpGhostPool.GetExpectedMedianHealthForDay(day), 1, 1_000_000),
            HealthRegen = Math.Max(0, ghost.HealthRegen),
            Shield = Math.Max(0, ghost.Shield),
            Gold = Math.Max(0, ghost.Gold),
            Income = ghost.Income,
            CritChance = Math.Clamp(ghost.CritChance, 0, 100),
            PercentDamageReduction = Math.Clamp(ghost.PercentDamageReduction, 0, 100),
            Burn = Math.Max(0, ghost.Burn),
            Poison = Math.Max(0, ghost.Poison),
            Prestige = Math.Clamp(ghost.Prestige > 0 ? ghost.Prestige : 20, 0, 100),
            Wins = Math.Max(0, ghost.Wins),
            Losses = Math.Max(0, ghost.Losses),
            UnlockedSlotsMask = AllTenSlotsMask,
            Items = items,
            Skills = skills,
            SocketEffects = socketEffects,
        };
    }

    private static PvpGhostPool.GhostBoard ConvertSpecToGhostBoard(ArenaBoardSpec spec, GameDataRepository? repo)
    {
        int day = Math.Clamp(spec.Day > 0 ? spec.Day : 1, 1, 30);
        string hero = CustomRunRuleSet.NormalizePlayableHeroName(spec.Hero)
            ?? PlannerCatalogConstants.NormalizeHeroId(spec.Hero)
            ?? "Vanessa";

        var items = new List<PvpGhostPool.GhostItem>(spec.Items?.Count ?? 0);
        if (spec.Items != null)
        {
            foreach (var it in spec.Items)
            {
                if (it == null || string.IsNullOrWhiteSpace(it.TemplateId)) continue;
                var tpl = repo?.GetCard(it.TemplateId.Trim());
                int width = it.Width is >= 1 and <= 3
                    ? it.Width.Value
                    : (tpl != null ? (int)tpl.CardSize : ParseWidthFromSize(it.Size));
                var flatAttrs = it.Attributes ?? it.PermanentAttributes ?? new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                items.Add(new PvpGhostPool.GhostItem
                {
                    Slot = Math.Clamp(it.EffectiveSocket, 0, 9),
                    Width = Math.Clamp(width, 1, 3),
                    TemplateId = it.TemplateId.Trim(),
                    InternalName = tpl?.InternalName ?? "",
                    ZhName = ResolveCardLocalizedName(tpl, repo, it.Name, tpl?.InternalName, it.TemplateId),
                    Tier = string.IsNullOrWhiteSpace(it.Tier) ? (tpl?.StartingTier ?? "Bronze") : it.Tier.Trim(),
                    Enchantment = string.IsNullOrWhiteSpace(it.Enchantment) ? null : it.Enchantment.Trim(),
                    ExtraEnchantments = NormalizeExtraEnchantments(it.ExtraEnchantments, it.Enchantment),
                    PermanentAttributes = new Dictionary<string, int>(flatAttrs, StringComparer.OrdinalIgnoreCase),
                    PermanentAdd = it.PermanentAdd is { Count: > 0 } ? new Dictionary<string, double>(it.PermanentAdd, StringComparer.OrdinalIgnoreCase) : null,
                    PermanentMult = it.PermanentMult is { Count: > 0 } ? new Dictionary<string, double>(it.PermanentMult, StringComparer.OrdinalIgnoreCase) : null,
                    CompletedQuests = it.CompletedQuests is { Count: > 0 } ? new List<string>(it.CompletedQuests) : null,
                    QuestProgress = it.QuestProgress is { Count: > 0 } ? new Dictionary<string, double>(it.QuestProgress, StringComparer.OrdinalIgnoreCase) : null,
                    ExtraTags = it.ExtraTags is { Count: > 0 } ? new List<string>(it.ExtraTags) : null,
                });
            }
        }

        var skills = new List<PvpGhostPool.GhostSkill>(spec.Skills?.Count ?? 0);
        if (spec.Skills != null)
        {
            foreach (var sk in spec.Skills)
            {
                if (sk == null || string.IsNullOrWhiteSpace(sk.TemplateId)) continue;
                var tpl = repo?.GetCard(sk.TemplateId.Trim());
                var flatAttrs = sk.Attributes ?? sk.PermanentAttributes;
                skills.Add(new PvpGhostPool.GhostSkill
                {
                    TemplateId = sk.TemplateId.Trim(),
                    InternalName = tpl?.InternalName ?? "",
                    ZhName = ResolveCardLocalizedName(tpl, repo, sk.Name, tpl?.InternalName, sk.TemplateId),
                    Tier = string.IsNullOrWhiteSpace(sk.Tier) ? (tpl?.StartingTier ?? "Bronze") : sk.Tier.Trim(),
                    PermanentAttributes = flatAttrs is { Count: > 0 } ? new Dictionary<string, int>(flatAttrs, StringComparer.OrdinalIgnoreCase) : null,
                    PermanentAdd = sk.PermanentAdd is { Count: > 0 } ? new Dictionary<string, double>(sk.PermanentAdd, StringComparer.OrdinalIgnoreCase) : null,
                    PermanentMult = sk.PermanentMult is { Count: > 0 } ? new Dictionary<string, double>(sk.PermanentMult, StringComparer.OrdinalIgnoreCase) : null,
                    ExtraTags = sk.ExtraTags is { Count: > 0 } ? new List<string>(sk.ExtraTags) : null,
                });
            }
        }

        var sockets = new List<PvpGhostPool.GhostSocketEffect>(spec.SocketEffects?.Count ?? 0);
        if (spec.SocketEffects != null)
        {
            foreach (var se in spec.SocketEffects)
            {
                if (se == null) continue;
                string? tid = ResolveSocketEffectTemplateId(se);
                if (string.IsNullOrWhiteSpace(tid)) continue;
                sockets.Add(new PvpGhostPool.GhostSocketEffect
                {
                    Slot = Math.Clamp(se.EffectiveSocket, 0, 9),
                    TemplateId = tid,
                    Tier = string.IsNullOrWhiteSpace(se.Tier) ? "Diamond" : se.Tier.Trim(),
                    Enchantment = string.IsNullOrWhiteSpace(se.Enchantment) ? null : se.Enchantment.Trim(),
                    PermanentAttributes = se.Attributes is { Count: > 0 } ? new Dictionary<string, int>(se.Attributes, StringComparer.OrdinalIgnoreCase) : null,
                });
            }
        }

        return new PvpGhostPool.GhostBoard
        {
            BoardId = $"arena_{hero.ToLowerInvariant()}_d{day}",
            Day = day,
            SourceDay = day,
            TargetDay = day,
            Hero = hero,
            Level = Math.Clamp(spec.Level > 0 ? spec.Level : day, 1, 99),
            HealthMax = Math.Clamp(spec.HealthMax > 0 ? spec.HealthMax : PvpGhostPool.GetExpectedMedianHealthForDay(day), 1, 1_000_000),
            HealthRegen = Math.Max(0, spec.HealthRegen),
            Shield = Math.Max(0, spec.Shield),
            Gold = Math.Max(0, spec.Gold),
            Income = spec.Income,
            CritChance = Math.Clamp(spec.CritChance, 0, 100),
            PercentDamageReduction = Math.Clamp(spec.PercentDamageReduction, 0, 100),
            Burn = Math.Max(0, spec.Burn),
            Poison = Math.Max(0, spec.Poison),
            Prestige = Math.Clamp(spec.Prestige ?? 20, 0, 100),
            Wins = Math.Max(0, spec.Wins),
            Losses = Math.Max(0, spec.Losses),
            UnlockedSlotsMask = AllTenSlotsMask,
            Source = "custom",
            DisplayName = string.IsNullOrWhiteSpace(spec.Name) ? null : AccountStore.SanitizeDisplayText(spec.Name, PlannerCatalogConstants.MaxDisplayName),
            Items = items,
            Skills = skills,
            SocketEffects = sockets.Count > 0 ? sockets : null,
        };
    }

    public static PlayerState BuildPlayerStateFromSpec(
        ArenaBoardSpec spec,
        string playerId,
        string cardIdPrefix,
        GameDataRepository repo,
        Dictionary<string, int>? itemSpecIndexByInstanceId = null,
        CustomRunRuleSet? customRules = null,
        int? maxEnchantmentSlotsOverride = null)
    {
        int safeDay = Math.Clamp(spec.Day > 0 ? spec.Day : 1, 1, 30);
        int safeLevel = Math.Clamp(spec.Level > 0 ? spec.Level : safeDay, 1, 99);
        int safeHp = Math.Clamp(spec.HealthMax > 0 ? spec.HealthMax : PvpGhostPool.GetExpectedMedianHealthForDay(safeDay), 1, 1_000_000);
        string safeHero = CustomRunRuleSet.NormalizePlayableHeroName(spec.Hero)
            ?? PlannerCatalogConstants.NormalizeHeroId(spec.Hero)
            ?? "Vanessa";
        string displayName = string.IsNullOrWhiteSpace(spec.Name) ? safeHero : spec.Name;
        int income = Math.Max(0, spec.Income ?? GameDefaults.StartingIncome);
        int initialMaxEnchantmentSlots = ResolveArenaMaxEnchantmentSlots(
            customRules: customRules,
            specSkills: spec.Skills,
            explicitSlotFloor: maxEnchantmentSlotsOverride ?? 1);

        var ps = PlayerStateFactory.CreateForArena(
            playerId: playerId,
            displayName: displayName,
            hero: safeHero,
            initialHealthMax: safeHp,
            initialPrestige: Math.Clamp(spec.Prestige ?? 20, 0, 100),
            initialGold: Math.Max(0, spec.Gold),
            initialIncome: income,
            unlockedHandSlots: 10,
            day: safeDay,
            hour: 6,
            level: safeLevel,
            wins: Math.Max(0, spec.Wins),
            losses: Math.Max(0, spec.Losses),
            initialShield: Math.Max(0, spec.Shield),
            initialBurn: Math.Max(0, spec.Burn),
            initialPoison: Math.Max(0, spec.Poison),
            customRules: customRules,
            extraSkillTemplateIds: spec.Skills?.Select(s => s?.TemplateId),
            explicitSlotFloor: initialMaxEnchantmentSlots);
        ps.Attributes["Income"] = income;
        if (spec.HealthRegen > 0) ps.Attributes["HealthRegen"] = spec.HealthRegen;
        if (spec.CritChance > 0) ps.Attributes["CritChance"] = Math.Clamp(spec.CritChance, 0, 100);
        if (spec.PercentDamageReduction > 0) ps.Attributes["PercentDamageReduction"] = Math.Clamp(spec.PercentDamageReduction, 0, 100);
        ps.Hand.UnlockedMask = AllTenSlotsMask;

        if (spec.Items != null)
        {
            for (int i = 0; i < spec.Items.Count; i++)
            {
                var it = spec.Items[i];
                if (it == null || string.IsNullOrWhiteSpace(it.TemplateId)) continue;
                var tpl = repo.GetCard(it.TemplateId.Trim());
                if (tpl == null) continue;

                CardTier tier = TierHelper.ParseTier(it.Tier);
                if (tier < tpl.DefaultTier) tier = tpl.DefaultTier;

                string shortTpl = tpl.Id.Length >= 6 ? tpl.Id[..6] : tpl.Id;
                string instId = $"{cardIdPrefix}_i{i}_{Math.Clamp(it.EffectiveSocket, 0, 9)}_{shortTpl}";
                var card = new CardInstance(tpl, tier, string.IsNullOrWhiteSpace(it.Enchantment) ? null : it.Enchantment.Trim(), instId);

                ApplyCardCustomizations(
                    card,
                    it.Attributes ?? it.PermanentAttributes,
                    it.PermanentAdd,
                    it.PermanentMult,
                    it.QuestProgress,
                    it.CompletedQuests,
                    it.ExtraTags);

                if (it.ExtraEnchantments is { Count: > 0 })
                    card.SyncPermanentExtraEnchantments(it.ExtraEnchantments);

                card.RefillAmmoToMax();
                if (!ps.Hand.TryPlaceOrShift(card, Math.Clamp(it.EffectiveSocket, 0, 9)))
                    ps.Hand.TryAddAuto(card);

                if (itemSpecIndexByInstanceId != null)
                    itemSpecIndexByInstanceId[instId] = i;
            }
        }

        if (spec.Skills != null)
        {
            for (int i = 0; i < spec.Skills.Count; i++)
            {
                var sk = spec.Skills[i];
                if (sk == null || string.IsNullOrWhiteSpace(sk.TemplateId)) continue;
                var tpl = repo.GetCard(sk.TemplateId.Trim());
                if (tpl == null) continue;

                CardTier tier = TierHelper.ParseTier(sk.Tier);
                if (tier < tpl.DefaultTier) tier = tpl.DefaultTier;

                string shortTpl = tpl.Id.Length >= 6 ? tpl.Id[..6] : tpl.Id;
                string instId = $"{cardIdPrefix}_s{i}_{shortTpl}";
                var skillCard = new CardInstance(tpl, tier, null, instId);
                ApplyCardCustomizations(
                    skillCard,
                    sk.Attributes ?? sk.PermanentAttributes,
                    sk.PermanentAdd,
                    sk.PermanentMult,
                    questProgress: null,
                    completedQuests: null,
                    extraTags: sk.ExtraTags);
                ps.Skills.Add(skillCard);
            }
        }

        if (spec.SocketEffects != null)
        {
            for (int i = 0; i < spec.SocketEffects.Count; i++)
            {
                var se = spec.SocketEffects[i];
                if (se == null) continue;
                string? tid = ResolveSocketEffectTemplateId(se);
                if (string.IsNullOrWhiteSpace(tid)) continue;
                var tpl = repo.GetCard(tid);
                if (tpl == null) continue;

                int slot = Math.Clamp(se.EffectiveSocket, 0, 9);
                string shortTpl = tpl.Id.Length >= 6 ? tpl.Id[..6] : tpl.Id;
                string instId = $"{cardIdPrefix}_se{i}_{slot}_{shortTpl}";
                var seCard = new CardInstance(tpl, TierHelper.ParseTier(string.IsNullOrWhiteSpace(se.Tier) ? "Diamond" : se.Tier), se.Enchantment, instId)
                {
                    StartSlot = slot,
                };
                ApplyCardCustomizations(seCard, se.Attributes, null, null, null, null, null);
                ps.SocketEffects.Add(seCard);
            }
        }

        ps.MaxEnchantmentSlots = ResolveArenaMaxEnchantmentSlots(
            customRules: customRules,
            cards: ps.Hand.Cards.Concat(ps.Skills).Concat(ps.SocketEffects),
            skills: ps.Skills,
            specSkills: spec.Skills,
            explicitSlotFloor: ps.MaxEnchantmentSlots);
        ps.PrepareForCombat();
        return ps;
    }

    private static void ApplyCardCustomizations(
        CardInstance card,
        Dictionary<string, int>? flatAttrs,
        Dictionary<string, double>? permAdd,
        Dictionary<string, double>? permMult,
        Dictionary<string, double>? questProgress,
        List<string>? completedQuests,
        List<string>? extraTags)
    {
        if (questProgress is { Count: > 0 })
        {
            foreach (var (qk, qv) in questProgress)
            {
                if (!string.IsNullOrWhiteSpace(qk) && double.IsFinite(qv))
                    card.QuestProgress[qk.Trim()] = qv;
            }
        }

        if (completedQuests is { Count: > 0 })
        {
            bool any = false;
            foreach (string qid in completedQuests)
            {
                if (string.IsNullOrWhiteSpace(qid)) continue;
                string clean = qid.Trim();
                card.CompletedQuests.Add(clean);
                any = true;
                if (TooltipFormatter.TryFindNonRepeatableQuestTarget(card.Template, clean, out double qTarget) &&
                    card.QuestProgress.GetValueOrDefault(clean, 0) < qTarget)
                {
                    card.QuestProgress[clean] = qTarget;
                }
            }
            if (any)
                card.RebuildTierAndEnchantmentData();
        }

        bool hasLayered = (permAdd is { Count: > 0 }) || (permMult is { Count: > 0 });
        if (hasLayered)
        {
            if (permAdd != null)
            {
                foreach (var (ak, av) in permAdd)
                {
                    if (!IsSkippedDerivedAttr(ak) && double.IsFinite(av) && Math.Abs(av) > 1e-6)
                        card.PermanentAdd[ak] = av;
                }
            }
            if (permMult != null)
            {
                foreach (var (ak, mv) in permMult)
                {
                    if (!IsSkippedDerivedAttr(ak) && double.IsFinite(mv) && Math.Abs(mv - 1.0) > 1e-6)
                        card.PermanentMult[ak] = mv;
                }
            }
        }
        else if (flatAttrs is { Count: > 0 })
        {
            foreach (var (ak, av) in flatAttrs)
            {
                if (IsSkippedDerivedAttr(ak)) continue;
                double baseVal = card.BaseAttributes.GetValueOrDefault(ak, 0);
                double delta = av - baseVal;
                if (Math.Abs(delta) > 0.001)
                    card.PermanentAdd[ak] = delta;
            }
        }

        if (extraTags is { Count: > 0 })
        {
            bool hasTiny = false;
            foreach (string t in extraTags)
            {
                if (string.IsNullOrWhiteSpace(t)) continue;
                string clean = t.Trim();
                card.ExtraTags.Add(clean);
                if (string.Equals(clean, "Tiny", StringComparison.OrdinalIgnoreCase))
                    hasTiny = true;
            }
            if (hasTiny && (!card.PermanentAdd.TryGetValue("Tiny", out double curTiny) || curTiny <= 0))
                card.PermanentAdd["Tiny"] = 1;
        }
    }

    private static List<string>? NormalizeExtraEnchantments(IEnumerable<string>? raw, string? primaryEnchantment = null)
    {
        if (raw == null) return null;
        string? primary = string.IsNullOrWhiteSpace(primaryEnchantment) ? null : primaryEnchantment.Trim();
        List<string>? result = null;
        HashSet<string>? seen = null;
        foreach (string entry in raw)
        {
            if (string.IsNullOrWhiteSpace(entry)) continue;
            string clean = entry.Trim();
            if (string.Equals(clean, "Tiny", StringComparison.OrdinalIgnoreCase)) continue;
            if (primary != null && string.Equals(clean, primary, StringComparison.OrdinalIgnoreCase)) continue;
            seen ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!seen.Add(clean)) continue;
            result ??= new List<string>();
            result.Add(clean);
        }
        return result is { Count: > 0 } ? result : null;
    }

    private static bool IsSkippedDerivedAttr(string? key)
        => string.IsNullOrWhiteSpace(key)
        || string.Equals(key, "Ammo", StringComparison.OrdinalIgnoreCase)
        || string.Equals(key, "BuyPrice", StringComparison.OrdinalIgnoreCase)
        || string.Equals(key, "QuestCompletedCount", StringComparison.OrdinalIgnoreCase);

    private static string? ResolveSocketEffectTemplateId(ArenaSocketEffectSpec se)
    {
        if (!string.IsNullOrWhiteSpace(se.TemplateId))
            return se.TemplateId.Trim();
        if (string.IsNullOrWhiteSpace(se.EffectType))
            return null;
        string eff = se.EffectType.Trim();
        if (Guid.TryParse(eff, out _))
            return eff;
        return eff.ToLowerInvariant() switch
        {
            "stove" or "heated" or "fire" or "hot" => PvpGhostPool.JulesStoveSocketEffectId,
            "cooler" or "chilled" or "cold" or "ice" => PvpGhostPool.JulesCoolerSocketEffectId,
            _ => eff,
        };
    }

    private static string ResolveSocketEffectTypeName(string templateId)
    {
        if (string.Equals(templateId, PvpGhostPool.JulesStoveSocketEffectId, StringComparison.OrdinalIgnoreCase))
            return "Stove";
        if (string.Equals(templateId, PvpGhostPool.JulesCoolerSocketEffectId, StringComparison.OrdinalIgnoreCase))
            return "Cooler";
        return templateId;
    }

    private static void NormalizeResolvedBoard(ArenaBoardSpec board, GameDataRepository repo, string defaultName)
    {
        board.Hero = CustomRunRuleSet.NormalizePlayableHeroName(board.Hero)
            ?? PlannerCatalogConstants.NormalizeHeroId(board.Hero)
            ?? "Vanessa";
        board.Day = Math.Clamp(board.Day > 0 ? board.Day : 1, 1, 30);
        board.Level = Math.Clamp(board.Level > 0 ? board.Level : board.Day, 1, 99);
        board.HealthMax = Math.Clamp(
            board.HealthMax > 0 ? board.HealthMax : PvpGhostPool.GetExpectedMedianHealthForDay(board.Day),
            1, 1_000_000);
        board.Name = string.IsNullOrWhiteSpace(board.Name)
            ? $"{defaultName} · {PlannerCatalogConstants.GetHeroNameZh(board.Hero)}"
            : AccountStore.SanitizeDisplayText(board.Name, 40);
        board.Items ??= new List<ArenaItemSpec>();
        board.Skills ??= new List<ArenaSkillSpec>();
        board.SocketEffects ??= new List<ArenaSocketEffectSpec>();

        foreach (var it in board.Items)
        {
            if (it == null || string.IsNullOrWhiteSpace(it.TemplateId)) continue;
            var tpl = repo.GetCard(it.TemplateId.Trim());
            it.Socket = Math.Clamp(it.EffectiveSocket, 0, 9);
            it.Slot = it.Socket;
            if (tpl != null)
            {
                it.Name = ResolveCardLocalizedName(tpl, repo, it.Name, tpl.InternalName, it.TemplateId);
                if (string.IsNullOrWhiteSpace(it.Size)) it.Size = tpl.Size;
                if (string.IsNullOrWhiteSpace(it.Tier)) it.Tier = tpl.StartingTier;
            }
        }
        foreach (var sk in board.Skills)
        {
            if (sk == null || string.IsNullOrWhiteSpace(sk.TemplateId)) continue;
            var tpl = repo.GetCard(sk.TemplateId.Trim());
            if (tpl != null)
            {
                sk.Name = ResolveCardLocalizedName(tpl, repo, sk.Name, tpl.InternalName, sk.TemplateId);
                if (string.IsNullOrWhiteSpace(sk.Tier)) sk.Tier = tpl.StartingTier;
            }
        }
    }

    private static bool HasAnyValidCardInRepo(ArenaBoardSpec board, GameDataRepository repo)
    {
        if (board.Items != null)
        {
            foreach (var it in board.Items)
            {
                if (it != null && !string.IsNullOrWhiteSpace(it.TemplateId) && repo.GetCard(it.TemplateId.Trim()) != null)
                    return true;
            }
        }
        if (board.Skills != null)
        {
            foreach (var sk in board.Skills)
            {
                if (sk != null && !string.IsNullOrWhiteSpace(sk.TemplateId) && repo.GetCard(sk.TemplateId.Trim()) != null)
                    return true;
            }
        }
        return false;
    }

    private static void CollectBoardTemplateIds(ArenaBoardSpec board, HashSet<string> sink)
    {
        if (board.Items != null)
            foreach (var it in board.Items)
                if (it != null && !string.IsNullOrWhiteSpace(it.TemplateId)) sink.Add(it.TemplateId.Trim());
        if (board.Skills != null)
            foreach (var sk in board.Skills)
                if (sk != null && !string.IsNullOrWhiteSpace(sk.TemplateId)) sink.Add(sk.TemplateId.Trim());
        if (board.SocketEffects != null)
            foreach (var se in board.SocketEffects)
            {
                if (se == null) continue;
                string? tid = ResolveSocketEffectTemplateId(se);
                if (!string.IsNullOrWhiteSpace(tid)) sink.Add(tid);
            }
    }

    private static void CollectBoardTemplateModOrigins(ArenaBoardSpec board, GameDataRepository repo, HashSet<string> sink)
    {
        void Check(string? tid)
        {
            if (string.IsNullOrWhiteSpace(tid)) return;
            var tpl = repo.GetCard(tid.Trim());
            if (tpl != null && tpl.IsCustomModCard && !string.IsNullOrWhiteSpace(tpl.CustomModOrigin))
                sink.Add(tpl.CustomModOrigin.Trim());
        }
        if (board.Items != null) foreach (var it in board.Items) Check(it?.TemplateId);
        if (board.Skills != null) foreach (var sk in board.Skills) Check(sk?.TemplateId);
        if (board.SocketEffects != null) foreach (var se in board.SocketEffects) Check(se != null ? ResolveSocketEffectTemplateId(se) : null);
    }

    private ServerModHost.RunModContext ResolveModContextForSelection(BazaarCore.Mods.RunContentSelection selection)
        => _modHost.ResolveRunModContext(selection, _basePool, _monstersProvider(), _archetypesProvider());

    private ServerModHost.RunModContext ResolveModContextForIds(IReadOnlyList<string>? modIds)
        => ResolveModContextForSelection(BazaarCore.Mods.RunContentSelection.FromModIds(modIds));

    private ServerModHost.RunModContext ResolveEffectiveModContextForTemplates(
        BazaarCore.Mods.RunContentSelection selection,
        HashSet<string> referencedTemplateIds)
    {
        var baseCtx = ResolveModContextForSelection(selection);
        if (referencedTemplateIds.Count == 0)
            return baseCtx;

        var missing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string tid in referencedTemplateIds)
        {
            if (baseCtx.Repository.GetCard(tid) == null)
                missing.Add(tid);
        }
        if (missing.Count == 0)
            return baseCtx;

        var extraMods = FindInstalledCommunityModIdsDefiningCards(missing);
        if (extraMods.Count == 0)
            return baseCtx;

        var merged = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (selection.SelectedModIds != null)
            foreach (var m in selection.SelectedModIds)
                if (!string.IsNullOrWhiteSpace(m) && seen.Add(m.Trim())) merged.Add(m.Trim());
        foreach (var m in extraMods)
            if (seen.Add(m)) merged.Add(m);

        return ResolveModContextForSelection(new BazaarCore.Mods.RunContentSelection(
            SelectedModIds: merged,
            HistoricalCardOverrides: selection.HistoricalCardOverrides,
            HistoricalPresetId: selection.HistoricalPresetId));
    }

    private ServerModHost.RunModContext ResolveEffectiveModContextForTemplates(
        IReadOnlyList<string>? selectedModIds,
        HashSet<string> referencedTemplateIds)
        => ResolveEffectiveModContextForTemplates(
            BazaarCore.Mods.RunContentSelection.FromModIds(selectedModIds),
            referencedTemplateIds);

    private List<string> FindInstalledCommunityModIdsDefiningCards(HashSet<string> missingTemplateIds)
    {
        var found = new List<string>();
        var store = EffectiveCommunityStore;
        if (missingTemplateIds.Count == 0 || store == null)
            return found;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var catalog = store.ListCatalog(requesterAccountId: null, isAdmin: true);
        foreach (var item in catalog)
        {
            if (string.IsNullOrWhiteSpace(item.ModId)) continue;
            if (!item.IsInCommunityStore && !item.IsServerDefault) continue;

            ModPackage? pkg = store.FindCommunityPackage(item.ModId)
                ?? (item.IsServerDefault ? _modHost.FindDiscoveredPackage(item.ModId) : null);
            if (pkg?.Cards is not { Count: > 0 }) continue;

            foreach (var cardDef in pkg.Cards)
            {
                if (cardDef != null && !string.IsNullOrWhiteSpace(cardDef.CustomId) &&
                    missingTemplateIds.Contains(cardDef.CustomId.Trim()))
                {
                    string mid = pkg.Manifest.Id.Trim();
                    if (seen.Add(mid)) found.Add(mid);
                    break;
                }
            }
        }
        return found;
    }

    private GameDataRepository ResolveRepositoryForSelection(BazaarCore.Mods.RunContentSelection selection)
    {
        if ((selection.SelectedModIds == null || selection.SelectedModIds.Count == 0) && !selection.HasHistoricalOverrides)
            return _modHost.ActiveRepository;
        try
        {
            return _modHost.ResolveEffectiveRegistryForMods(selection).ActiveRepository;
        }
        catch
        {
            return _modHost.ActiveRepository;
        }
    }

    private GameDataRepository ResolveRepositoryForMods(IReadOnlyList<string>? modIds)
        => ResolveRepositoryForSelection(BazaarCore.Mods.RunContentSelection.FromModIds(modIds));

    private RunState? TryDeserializeRunSnapshot(
        string snapshotJson,
        string? rulesJson,
        out GameDataRepository repo,
        out List<string>? modIds)
    {
        repo = _modHost.ActiveRepository;
        modIds = null;
        if (string.IsNullOrWhiteSpace(snapshotJson))
            return null;

        try
        {
            RunSnapshotSerializer.TryReadHeader(snapshotJson, rulesJson, out var header);
            var headerSelection = BazaarCore.Mods.RunContentSelection.FromRules(header?.CustomRules);
            modIds = headerSelection.SelectedModIds?.ToList();
            var effRegistry = _modHost.ResolveEffectiveRegistryForMods(headerSelection);
            repo = effRegistry.ActiveRepository;
            if (RunSnapshotSerializer.TryDeserialize(
                    snapshotJson,
                    repo,
                    out var restored,
                    out _,
                    extraMutators: effRegistry.CustomMutatorsById) && restored != null)
            {
                return restored;
            }
        }
        catch { }
        return null;
    }

    private string? DetectPreservedNormalActiveRunId(string accountId)
    {
        var memSession = FindGameSessionForAccount(accountId);
        if (memSession != null)
        {
            var handle = SessionRegistry.Get(memSession.Sid);
            if (handle != null && !handle.Run.PublicSummary.IsTerminal)
                return handle.Run.PublicSummary.RunId;
        }

        if (Guid.TryParse(accountId, out var accGuid))
        {
            var row = _db.LoadLatestActiveRun(accGuid);
            if (row != null && !row.IsEnded && !Persistence.IsTerminalState(row.State))
                return row.RunId;
        }

        return null;
    }

    private Session? FindGameSessionForAccount(string accountId)
    {
        if (string.IsNullOrWhiteSpace(accountId)) return null;
        string trimmed = accountId.Trim();
        if (Guid.TryParse(trimmed, out var g))
            return _gameSessions.GetByAccount(g.ToString("N")) ?? _gameSessions.GetByAccount(g.ToString("D"));
        return _gameSessions.GetByAccount(trimmed);
    }

    private static (string CanonicalD, string? AltNoDash) ResolveAccountIdCandidates(string? accountId)
    {
        if (string.IsNullOrWhiteSpace(accountId))
            return (string.Empty, null);
        string trimmed = accountId.Trim();
        if (Guid.TryParse(trimmed, out var g))
            return (g.ToString("D"), g.ToString("N"));
        return (trimmed, null);
    }

    private static Dictionary<string, string> BuildLocalizedCardNameLookup(
        PlayerState sideA,
        PlayerState sideB,
        GameDataRepository repo)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        void AddAll(PlayerState ps)
        {
            foreach (var c in ps.Hand.Cards)
                map[c.InstanceId] = ResolveCardLocalizedName(c.Template, repo, null, c.Template.InternalName, c.Template.Id);
            foreach (var s in ps.Skills)
                map[s.InstanceId] = ResolveCardLocalizedName(s.Template, repo, null, s.Template.InternalName, s.Template.Id);
            foreach (var se in ps.SocketEffects)
                map[se.InstanceId] = ResolveCardLocalizedName(se.Template, repo, null, se.Template.InternalName, se.Template.Id);
        }
        AddAll(sideA);
        AddAll(sideB);
        return map;
    }

    private static List<ArenaCardStatDto> ProjectCardStats(
        List<CardAnalyticsSummary> cards,
        Dictionary<string, string> nameLookup,
        GameDataRepository repo)
    {
        var list = new List<ArenaCardStatDto>(cards.Count);
        foreach (var c in cards)
        {
            string displayName = nameLookup.TryGetValue(c.InstanceId, out var locName) && !string.IsNullOrWhiteSpace(locName)
                ? locName
                : ResolveCardLocalizedName(c.TemplateId != null ? repo.GetCard(c.TemplateId) : null, repo, null, c.CardName, c.InstanceId);

            list.Add(new ArenaCardStatDto
            {
                InstanceId = c.InstanceId,
                TemplateId = c.TemplateId ?? string.Empty,
                Name = displayName,
                IsSkill = c.IsSkill,
                FirstCastMs = c.AvgFirstCastMs,
                CastCount = c.AvgCastCount,
                Damage = Math.Round(c.AvgDirectDamage, 2),
                Defense = Math.Round(c.AvgDefenseTotal, 2),
                BurnApplied = Math.Round(c.AvgBurnApplied, 2),
                PoisonApplied = Math.Round(c.AvgPoisonApplied, 2),
                TooltipSummary = c.FormatTooltipSummary(),
            });
        }
        return list;
    }

    private static List<ArenaSynergyEdgeDto> ProjectSynergyEdges(
        List<AveragedCausalEdge> edges,
        Dictionary<string, string> nameLookup)
    {
        int cap = Math.Min(edges.Count, MaxSynergyEdgesReturned);
        var list = new List<ArenaSynergyEdgeDto>(cap);
        for (int i = 0; i < cap; i++)
        {
            var e = edges[i];
            list.Add(new ArenaSynergyEdgeDto
            {
                SourceId = e.SourceCardId,
                SourceName = nameLookup.TryGetValue(e.SourceCardId, out var sn) && !string.IsNullOrWhiteSpace(sn) ? sn : e.SourceCardName,
                TargetId = e.TargetCardId,
                TargetName = nameLookup.TryGetValue(e.TargetCardId, out var tn) && !string.IsNullOrWhiteSpace(tn) ? tn : e.TargetCardName,
                SourceSide = e.SourceSide,
                TargetSide = e.TargetSide,
                EffectType = e.EffectType.ToString(),
                Count = e.AvgCount,
                Value = e.AvgValue,
                DurationMs = e.AvgDurationMs,
            });
        }
        return list;
    }

    private static string ResolveCardLocalizedName(
        BazaarCore.Models.CardTemplate? tpl,
        GameDataRepository? repo,
        string? explicitName,
        string? fallbackInternal,
        string fallbackId)
    {
        if (tpl != null)
        {
            string? locTitle = repo?.Localization?.GetLocalizedTitle(tpl);
            if (!string.IsNullOrWhiteSpace(locTitle)) return locTitle;
            string? locText = repo?.Localization?.GetLocalizedText(tpl.Localization?.Title);
            if (!string.IsNullOrWhiteSpace(locText)) return locText;
            if (!string.IsNullOrWhiteSpace(tpl.DisplayTitle)) return tpl.DisplayTitle;
            if (!string.IsNullOrWhiteSpace(tpl.InternalName)) return tpl.InternalName;
        }
        if (!string.IsNullOrWhiteSpace(explicitName)) return explicitName.Trim();
        if (!string.IsNullOrWhiteSpace(fallbackInternal)) return fallbackInternal.Trim();
        return fallbackId;
    }

    private static Guid ResolveSafeWireGuid(string? templateId, ECardType fallbackType, CardPool pool)
    {
        string safe = pool.ResolveSafeWireTemplateId(templateId);
        if (Guid.TryParse(safe, out var g) && g != Guid.Empty)
            return g;
        return StandaloneCardIdentity.ResolveWireGuid(templateId);
    }

    private static Dictionary<string, CardInstance> BuildSafeCoreCardMap(
        IEnumerable<RunState.CardEntry> entries,
        string sidePrefix)
    {
        var map = new Dictionary<string, CardInstance>(StringComparer.Ordinal);
        int dupSeq = 0;
        foreach (var entry in entries)
        {
            if (entry.CoreCard == null) continue;
            string key = !string.IsNullOrWhiteSpace(entry.InstanceId) ? entry.InstanceId : $"{sidePrefix}_anon_{dupSeq++}";
            if (!map.ContainsKey(key))
                map[key] = entry.CoreCard;
        }
        return map;
    }

    private static int ParseWidthFromSize(string? size) => (size ?? "").Trim().ToLowerInvariant() switch
    {
        "large" or "3" => 3,
        "medium" or "2" => 2,
        _ => 1,
    };

    private static int ComputeDeterministicBoardSeed(PvpGhostPool.GhostBoard ghost)
    {
        unchecked
        {
            uint h = 2166136261u;
            void Mix(string? s)
            {
                if (string.IsNullOrEmpty(s)) return;
                for (int i = 0; i < s.Length; i++) { h ^= s[i]; h *= 16777619u; }
            }
            Mix(ghost.Hero);
            h ^= (uint)ghost.Day; h *= 16777619u;
            h ^= (uint)ghost.HealthMax; h *= 16777619u;
            if (ghost.Items != null)
            {
                foreach (var it in ghost.Items)
                {
                    Mix(it.TemplateId);
                    Mix(it.Tier);
                    Mix(it.Enchantment);
                    if (it.ExtraEnchantments is { Count: > 0 })
                    {
                        foreach (string extraEnch in it.ExtraEnchantments)
                            Mix(extraEnch);
                    }
                    h ^= (uint)it.Slot; h *= 16777619u;
                }
            }
            if (ghost.Skills != null)
            {
                foreach (var sk in ghost.Skills)
                {
                    Mix(sk.TemplateId);
                    Mix(sk.Tier);
                }
            }
            int seed = (int)(h & 0x7fffffffu);
            return seed == 0 ? 1 : seed;
        }
    }

    private static string Base64UrlEncode(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static bool TryBase64UrlDecode(string input, out byte[] bytes)
    {
        bytes = Array.Empty<byte>();
        if (string.IsNullOrWhiteSpace(input)) return false;
        string compact = string.Concat(input.Where(c => !char.IsWhiteSpace(c)));
        if (compact.Length == 0) return false;
        string s = compact.Replace('-', '+').Replace('_', '/');
        int mod = s.Length % 4;
        if (mod == 1) return false;
        if (mod == 2) s += "==";
        else if (mod == 3) s += "=";
        try
        {
            bytes = Convert.FromBase64String(s);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
