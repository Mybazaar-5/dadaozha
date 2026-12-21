using System.Collections.Concurrent;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BazaarCore.Models;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarGameShared.Infra.Commands;
using BazaarGameShared.Infra.Messages;
using BazaarGameShared.Infra.Messages.GameSimEvents;
using BazaarServer.Accounts;
using BazaarServer.Arena;
using BazaarServer.Data;
using BazaarServer.Game;
using BazaarServer.Mods;
using BazaarServer.Protocol;
using BazaarServer.Storage;
using BazaarServer.TempoNet;

namespace BazaarServer.Endpoints;

public static class GameServerEndpoints
{
    /// <summary>P0-21：按 runId 维度跨 sid 保留最近 8 条幂等命令指纹 (reqRid, commandSha256, responsePayload)。</summary>
    public const int MaxRidCacheEntriesPerRun = 8;
    private const int MaxRidCacheRuns = 1024;
    private const long OrphanRunRidCacheExpireMs = 60L * 60 * 1000;

    private sealed class CachedCommandResponse
    {
        public required byte[] CommandSha256 { get; init; }
        public required byte[] Payload { get; init; }
        public required long ResponseRid { get; init; }
    }

    private sealed class RunRidCache
    {
        private readonly object _sync = new();
        private readonly Dictionary<long, CachedCommandResponse> _entries = new();
        private readonly Queue<long> _order = new();
        public long LastAccessTick { get; private set; } = Environment.TickCount64;

        public bool TryGetMatch(long reqRid, ReadOnlySpan<byte> commandSha256, out CachedCommandResponse? cached)
        {
            lock (_sync)
            {
                LastAccessTick = Environment.TickCount64;
                if (_entries.TryGetValue(reqRid, out var entry) &&
                    CryptographicOperations.FixedTimeEquals(entry.CommandSha256, commandSha256))
                {
                    cached = entry;
                    return true;
                }
                cached = null;
                return false;
            }
        }

        public void Store(long reqRid, byte[] commandSha256, byte[] payload, long responseRid)
        {
            lock (_sync)
            {
                LastAccessTick = Environment.TickCount64;
                if (!_entries.ContainsKey(reqRid))
                {
                    while (_order.Count >= MaxRidCacheEntriesPerRun)
                    {
                        long oldest = _order.Dequeue();
                        _entries.Remove(oldest);
                    }
                    _order.Enqueue(reqRid);
                }
                _entries[reqRid] = new CachedCommandResponse
                {
                    CommandSha256 = commandSha256,
                    Payload = payload,
                    ResponseRid = responseRid,
                };
            }
        }
    }

    // P0-21：幂等指纹缓存按 runId 维度存储以跨 sid 存活；另维护 sid -> runId 索引与 ReestablishSession 后首包强同步标记
    private static readonly ConcurrentDictionary<string, RunRidCache> RunRidCaches = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, string> SidToRunId = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, byte> PendingPostResumeSyncSids = new(StringComparer.Ordinal);
    // P1-37 & D8-P2-05：固定 128 条带账号会话互斥锁（无符号 32 位 FNV-1a 映射，严禁 Math.Abs(GetHashCode())，杜绝长跑无界字典泄漏）
    private const int AccountSessionLockStripeCount = 128;
    private static readonly SemaphoreSlim[] AccountSessionLockStripes = Enumerable.Range(0, AccountSessionLockStripeCount)
        .Select(_ => new SemaphoreSlim(1, 1))
        .ToArray();
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = false };
    private static readonly bool VerboseCommandLog =
        string.Equals(Environment.GetEnvironmentVariable("BAZAAR_VERBOSE_CMD_LOG"), "1", StringComparison.Ordinal);
    private static readonly PropertyInfo? StartSelectionDoneProp =
        typeof(RunEngine).GetProperty(nameof(RunEngine.StartSelectionDone), BindingFlags.Public | BindingFlags.Instance);

    // P0-7：追踪战后异步持久化队列（PvP 幽灵提交、战斗回放、对手幽灵落库等），供停服与 FlushAllPending 排空等待
    private static readonly object PostResponseSync = new();
    private static int _inFlightPostResponseCount;
    private static readonly ManualResetEventSlim PostResponseIdle = new(true);

    /// <summary>P0-7：等待所有已入队的战后异步持久化任务落盘完成（停服或测试主动 Flush 时调用）。</summary>
    public static bool DrainDeferredPostResponsePersistence(int timeoutMs = 5000)
        => PostResponseIdle.Wait(Math.Max(0, timeoutMs));

    private static void QueueTrackedPostResponsePersistence(Action work, string tag)
    {
        lock (PostResponseSync)
        {
            _inFlightPostResponseCount++;
            PostResponseIdle.Reset();
        }

        try
        {
            ThreadPool.UnsafeQueueUserWorkItem(_ =>
            {
                try
                {
                    work();
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[GameServerEndpoints] 战后异步持久化异常 ({tag}): {ex.Message}");
                }
                finally
                {
                    lock (PostResponseSync)
                    {
                        _inFlightPostResponseCount = Math.Max(0, _inFlightPostResponseCount - 1);
                        if (_inFlightPostResponseCount == 0)
                            PostResponseIdle.Set();
                    }
                }
            }, state: null);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[GameServerEndpoints] 战后异步持久化入队失败 ({tag}): {ex.Message}");
            lock (PostResponseSync)
            {
                _inFlightPostResponseCount = Math.Max(0, _inFlightPostResponseCount - 1);
                if (_inFlightPostResponseCount == 0)
                    PostResponseIdle.Set();
            }
        }
    }

    private static uint ComputeFnv1a32(string value)
    {
        uint hash = 2166136261u;
        for (int i = 0; i < value.Length; i++)
        {
            char ch = char.ToLowerInvariant(value[i]);
            hash ^= (byte)(ch & 0xFF);
            hash *= 16777619u;
            if (ch > 0xFF)
            {
                hash ^= (byte)(ch >> 8);
                hash *= 16777619u;
            }
        }
        return hash;
    }

    /// <summary>P1-37 &amp; D8-P2-05：获取指定账号的会话生命周期条带互斥锁（加锁顺序恒为 AccountLock → Session.Gate）。</summary>
    public static SemaphoreSlim GetAccountSessionLock(string accountIdKey)
    {
        string norm = string.IsNullOrWhiteSpace(accountIdKey) ? "_anonymous" : accountIdKey.Trim();
        uint stripe = ComputeFnv1a32(norm) % (uint)AccountSessionLockStripes.Length;
        return AccountSessionLockStripes[stripe];
    }

    /// <summary>
    /// 移除指定会话 sid 的绑定与首包标记，但保留 runId 维度的幂等缓存以支撑 410 / ReestablishSession 跨 sid 重放。
    /// </summary>
    public static void DetachRidCache(string sid)
    {
        if (string.IsNullOrEmpty(sid)) return;
        SidToRunId.TryRemove(sid, out _);
        PendingPostResumeSyncSids.TryRemove(sid, out _);
    }

    /// <summary>显式释放指定对局 runId 的幂等缓存（用于投降/终局销毁或测试清理）。</summary>
    public static void DetachRunRidCache(string? runId)
    {
        if (!string.IsNullOrEmpty(runId))
            RunRidCaches.TryRemove(runId, out _);
    }

    /// <summary>标记某会话刚刚完成 /sessions 恢复（ReestablishSession），其首次命令拒单需强制附带 GameStateSync。</summary>
    public static void MarkSessionReestablished(string sid, string runId)
    {
        if (!string.IsNullOrEmpty(sid))
        {
            if (!string.IsNullOrEmpty(runId))
                SidToRunId[sid] = runId;
            PendingPostResumeSyncSids[sid] = 1;
        }
    }

    /// <summary>消费并清除某会话的 ReestablishSession 后首次命令标记。</summary>
    public static bool ConsumeSessionReestablished(string sid)
        => !string.IsNullOrEmpty(sid) && PendingPostResumeSyncSids.TryRemove(sid, out _);

    /// <summary>按 runId 查询 (reqRid, commandSha256) 幂等命中记录（跨 sid 生效）。</summary>
    public static bool TryReplayIdempotentCommand(
        string runId,
        long reqRid,
        ReadOnlySpan<byte> commandSha256,
        out byte[]? payload,
        out long responseRid)
    {
        if (!string.IsNullOrEmpty(runId) &&
            RunRidCaches.TryGetValue(runId, out var cache) &&
            cache.TryGetMatch(reqRid, commandSha256, out var cached) &&
            cached != null)
        {
            payload = cached.Payload;
            responseRid = cached.ResponseRid;
            return true;
        }
        payload = null;
        responseRid = 0;
        return false;
    }

    /// <summary>按 runId 记录最近 8 条命令响应的幂等指纹。</summary>
    public static void RecordIdempotentResponse(
        string runId,
        long reqRid,
        byte[] commandSha256,
        byte[] payload,
        long responseRid)
    {
        if (string.IsNullOrEmpty(runId)) return;
        var cache = RunRidCaches.GetOrAdd(runId, _ => new RunRidCache());
        cache.Store(reqRid, commandSha256, payload, responseRid);
        EnforceRidCacheCapacity();
    }

    /// <summary>按活跃会话存在性批量清理孤儿 sid 映射及长期失活的 runId 幂等缓存。</summary>
    public static int PurgeOrphanRidCaches(Func<string, bool> exists)
    {
        int removed = 0;
        var activeRunIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var kv in SidToRunId)
        {
            if (!exists(kv.Key))
            {
                if (SidToRunId.TryRemove(kv.Key, out _))
                    removed++;
                PendingPostResumeSyncSids.TryRemove(kv.Key, out _);
            }
            else if (!string.IsNullOrEmpty(kv.Value))
            {
                activeRunIds.Add(kv.Value);
            }
        }
        foreach (string sid in PendingPostResumeSyncSids.Keys)
        {
            if (!exists(sid))
                PendingPostResumeSyncSids.TryRemove(sid, out _);
        }

        long now = Environment.TickCount64;
        foreach (var kv in RunRidCaches)
        {
            if (!activeRunIds.Contains(kv.Key) &&
                now - kv.Value.LastAccessTick >= OrphanRunRidCacheExpireMs &&
                RunRidCaches.TryRemove(kv.Key, out _))
            {
                removed++;
            }
        }
        return removed;
    }

    private static void EnforceRidCacheCapacity()
    {
        if (RunRidCaches.Count <= MaxRidCacheRuns) return;
        int over = RunRidCaches.Count - (MaxRidCacheRuns * 3 / 4);
        var victims = RunRidCaches
            .OrderBy(kv => kv.Value.LastAccessTick)
            .Take(Math.Max(1, over))
            .Select(kv => kv.Key)
            .ToList();
        foreach (string runId in victims)
            RunRidCaches.TryRemove(runId, out _);
    }

    /// <summary>
    /// P0-17、P0-21 &amp; Wave5A P0-01/P0-02：判断命令拒单是否需要在响应末尾附加 NetMessageGameStateSync 强制对齐客户端乐观盘面。
    /// 战斗态（Combat/PVPCombat）、终局态（EndRun*/Shutdown）以及活跃祭坛态（Pedestal）绝不附加 GameStateSync；
    /// 同时 CommitToPedestalCommand 拒单（含服务端已切离 Pedestal 但客户端仍在播 6s 退场/CleanUp 的重复提交）仅返回轻量 Error，
    /// 避免向活跃祭坛展示状态机注入全量同步炸弹触发 10s+10s 连环硬锁死与孤儿 3D 遮罩。
    /// </summary>
    public static bool ShouldAttachStateSyncOnCommandError(
        INetCommand cmd,
        ERunState currentState,
        bool isFirstAfterReestablish = false)
    {
        if (currentState is ERunState.Combat or ERunState.PVPCombat
            or ERunState.EndRunVictory or ERunState.EndRunDefeat or ERunState.Shutdown
            or ERunState.Pedestal)
        {
            return false;
        }

        // P0-01 & P0-02：校验拒单或过时重复的 CommitToPedestalCommand 一律不附发重型 GameStateSync
        if (cmd is CommitToPedestalCommand)
        {
            return false;
        }

        if (isFirstAfterReestablish)
            return true;

        return cmd is SelectItemCommand
            or MoveItemCommand
            or SellCardCommand
            or SelectSkillCommand
            or SelectEncounterCommand
            or ExitCurrentStateCommand
            or RerollCommand;
    }

    /// <summary>
    /// 统一构造 /commands 下行消息：
    /// - 拒单时对可触发乐观变更的命令或 ReestablishSession 首包过期拒单包装 [Error, GameStateSync]（GameStateSync 居尾且后无 GameSim）；
    /// - 正常响应透传 ExtraSimCards（P0-19 技能融合源卡）；
    /// - 降级落位（AppendStateSyncAtTail）返回 [GameSim, GameStateSync]（GameStateSync 居尾不吞 GameSim）。
    /// </summary>
    public static INetMessage BuildCommandReply(
        INetCommand cmd,
        RunState run,
        RunEngine.Outcome outcome,
        ERunState stateBefore,
        bool isOwnedSelectMove,
        bool isFirstAfterReestablish,
        out bool isPureBoardMove,
        out bool isCombatSequence)
    {
        isCombatSequence = false;

        if (outcome.Error != null)
        {
            isPureBoardMove = false;
            if (ShouldAttachStateSyncOnCommandError(cmd, run.State, isFirstAfterReestablish))
            {
                return new NetMessageAggregate(new List<INetMessage>
                {
                    outcome.Error,
                    new NetMessageGameStateSync(run.BuildSnapshot()),
                });
            }
            return outcome.Error;
        }

        if (outcome.CombatSpawnSim != null && outcome.Combat != null && outcome.CombatDespawnSim != null)
        {
            isPureBoardMove = false;
            isCombatSequence = true;
            return new NetMessageAggregate(new List<INetMessage>
            {
                new NetMessageGameSim(outcome.CombatSpawnSim),
                new NetMessageCombatSim(outcome.Combat),
                new NetMessageGameSim(outcome.CombatDespawnSim),
            });
        }

        bool hasStructuralEvent = outcome.Events.Any(e =>
            e is GameSimEventCardSpawned
            or GameSimEventCardDisposed
            or GameSimEventCardDealt
            or GameSimEventCardTransformed
            or GameSimEventCardTransformReverted
            or GameSimEventBoardOverridden
            or GameSimEventStateTransitioned
            or GameSimEventSocketsUnlocked
            or GameSimEventPlayerSkillEquipped);

        isPureBoardMove = (cmd is MoveItemCommand || isOwnedSelectMove) &&
            run.State == stateBefore &&
            !Persistence.IsTerminalState(run.State) &&
            outcome.CombatSpawnSim == null &&
            outcome.Combat == null &&
            !outcome.ForceStateSync &&
            !outcome.AppendStateSyncAtTail &&
            !hasStructuralEvent;

        if (isPureBoardMove)
        {
            // V13.1 拖拽加速（Top 7）：MoveItem 返回增量 GameSim（仅打包被移动/挤位/光环变更卡），削减 80%+ 包体与客户端刷新开销
            return new NetMessageAggregate(new List<INetMessage>
            {
                new NetMessageGameSim(run.BuildDeltaGameSim(outcome.Events, outcome.DirtyCardIds)),
            });
        }

        if (outcome.PreSplitGameSim != null)
        {
            isPureBoardMove = false;
            // P2-32 & 多段拆包守卫：依序发送 PreSplitGameSim -> AdditionalPreSplitGameSims -> SecondaryGameSimEvents，
            // 避免 Pedestal 链式跳转或嵌套拆包在尾帧为空时被丢弃，同时透传 ExtraSimCards，且确保 CardSpawned/PlayerSkillEquipped 与 CardDealt 永不同包混发。
            var splitList = new List<INetMessage>
            {
                new NetMessageGameSim(outcome.PreSplitGameSim),
            };
            if (outcome.AdditionalPreSplitGameSims is { Count: > 0 })
            {
                foreach (var extraPre in outcome.AdditionalPreSplitGameSims)
                    splitList.Add(new NetMessageGameSim(extraPre));
            }
            if (outcome.SecondaryGameSimEvents is { Count: > 0 })
            {
                var splitExtraCards = outcome.ExtraSimCards.Count > 0 ? outcome.ExtraSimCards : null;
                splitList.Add(new NetMessageGameSim(run.BuildFullGameSim(outcome.SecondaryGameSimEvents, splitExtraCards, incremental: true)));
            }
            if (outcome.Combat != null) splitList.Add(new NetMessageCombatSim(outcome.Combat));
            if ((outcome.ForceStateSync || outcome.AppendStateSyncAtTail) &&
                run.State is not (ERunState.Combat or ERunState.PVPCombat or ERunState.EndRunVictory or ERunState.EndRunDefeat or ERunState.Shutdown))
            {
                splitList.Add(new NetMessageGameStateSync(run.BuildSnapshot()));
            }
            return new NetMessageAggregate(splitList);
        }

        var extraCards = outcome.ExtraSimCards.Count > 0 ? outcome.ExtraSimCards : null;
        var list = new List<INetMessage>
        {
            new NetMessageGameSim(run.BuildFullGameSim(outcome.Events, extraCards, incremental: true)),
        };
        if (outcome.Combat != null) list.Add(new NetMessageCombatSim(outcome.Combat));
        if ((outcome.ForceStateSync || outcome.AppendStateSyncAtTail) &&
            run.State is not (ERunState.Combat or ERunState.PVPCombat or ERunState.EndRunVictory or ERunState.EndRunDefeat or ERunState.Shutdown))
        {
            // P1-26：与官方客户端 NetMessageAggregate 串行顺序一致，GameStateSync 必须位于 GameSim 之后，
            // 避免先全量覆盖再播增量事件导致二次触发，同时对 ForceStateSync / AppendStateSyncAtTail 自动去重
            list.Add(new NetMessageGameStateSync(run.BuildSnapshot()));
        }
        return new NetMessageAggregate(list);
    }

    /// <summary>
    /// Bug A（重连防死锁）：对旧会话 Gate 执行有界短等待（默认 500ms）。
    /// 若旧会话已被 DELETE /sessions 标记摘除或已被 supersede，直接 0ms 尝试抢锁不死等，彻底根除慢战斗持锁导致重连/投降 18s 超时。
    /// </summary>
    private static async Task<bool> TryAcquireSessionGateBoundedAsync(
        Session session,
        int timeoutMs,
        CancellationToken ct)
    {
        if (session.IsDetachRequested || session.IsSuperseded)
            return session.Gate.Wait(0);
        if (await session.Gate.WaitAsync(timeoutMs, ct))
            return true;
        return session.Gate.Wait(0);
    }

    public static void Map(WebApplication app)
    {
        // D2-P2-04：不在启动期闭包捕获 CardArchetypeIndex，每次 /sessions 按需经 RequestServices 获取最新热重载快照
        var playerRules = app.Services.GetService<PlayerRuleStore>();
        var lobbies = app.Services.GetService<BazaarServer.Tournament.LobbyStore>();
        var diSessions = app.Services.GetService<SessionStore>();
        var pvpCoordinator = app.Services.GetService<ITournamentPvpCoordinator>();
        var socialSink = app.Services.GetService<ISocialAndReplaySink>();
        var spectateRecorder = app.Services.GetService<ISpectateFrameRecorder>();
        var sseHub = app.Services.GetService<BazaarServer.Tournament.SseEventHub>();
        var modHost = app.Services.GetService<ServerModHost>();
        var advisorService = app.Services.GetService<BazaarServer.Advisor.AdvisorService>();
        var diagnosticsRing = app.Services.GetService<DiagnosticsRingBuffer>();

        // 自动协同注入 Persistence，在服务启动映射路由时先清理历史超血旧脏标准镜像，再热加载 SQLite 真人 PvP 幽灵镜像池
        try
        {
            var startupDb = app.Services.GetRequiredService<Persistence>();
            var startupGhosts = app.Services.GetRequiredService<PvpGhostPool>();
            startupDb.RegisterFlushCallback(() => DrainDeferredPostResponsePersistence(5000));
            startupDb.PurgeCorruptedPvpGhosts();
            startupGhosts.LoadFromDb(startupDb);
        }
        catch (Exception ex)
        {
            Console.WriteLine("[GameServerEndpoints] PvpGhostPool.LoadFromDb failed: " + ex.Message);
        }

        // 进程优雅退出时先排空战后异步持久化，再冲刷 Persistence 防抖队列，保证零状态丢失
        app.Lifetime.ApplicationStopping.Register(() =>
        {
            try
            {
                DrainDeferredPostResponsePersistence(5000);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("[GameServerEndpoints] ApplicationStopping 排空战后异步任务失败: " + ex.Message);
            }
            try
            {
                var stopDb = app.Services.GetRequiredService<Persistence>();
                stopDb.FlushAllPending();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("[GameServerEndpoints] ApplicationStopping FlushAllPending 失败: " + ex.Message);
            }
        });

        // ── /sessions ────────────────────────────────────────────────────────
        app.MapPost("/sessions", async (
            HttpContext ctx,
            SessionStore sessions,
            AccountStore accounts,
            Persistence db,
            CardPool pool,
            List<BazaarServer.Data.MonsterTemplate> monsters,
            LevelUpTable levelUps,
            GameModeConfig mode,
            BazaarCore.Data.GameDataRepository fallbackRepo,
            PvpGhostPool ghosts,
            ILogger<Program> log) =>
        {
            byte[] body = await ReadAll(ctx);
            INetCommand cmd;
            try { cmd = Codec.ReadCommand(body); }
            catch (Exception ex)
            {
                log.LogError(ex, "/sessions: 解码命令失败 ({n} bytes)", body.Length);
                ctx.Response.StatusCode = 400;
                return;
            }

            if (cmd is not InitializeRunCommand init)
            {
                log.LogWarning("/sessions: 预期 InitializeRunCommand，实际收到 {t}", cmd.GetType().Name);
                ctx.Response.StatusCode = 400;
                return;
            }

            if (!TryResolveAccount(ctx, accounts, out var account, out var authFailure))
            {
                await WriteAuthFailureAsync(ctx, authFailure!);
                return;
            }
            string accountIdKey = account!.AccountId.ToString("N");
            var archetypeIndex = ctx.RequestServices.GetService<CardArchetypeIndex>();
            var (desiredRules, hasAuthoritativeLobby) = ResolveDesiredRulesForAccount(accountIdKey, init, playerRules, lobbies);
            var runModCtx = modHost?.ResolveRunModContext(BazaarCore.Mods.RunContentSelection.FromRules(desiredRules), pool, monsters, archetypeIndex);
            var activeRepo = runModCtx?.Repository ?? modHost?.ActiveRepository ?? fallbackRepo;
            var runPool = runModCtx?.Pool ?? pool;
            var runMonsters = runModCtx?.Monsters ?? monsters;
            var runArchetypeIndex = runModCtx?.ArchetypeIndex ?? archetypeIndex;
            var challengeService = app.Services.GetService<ChallengeService>() ?? TempoNetEndpoints.SharedChallengeService;

            // P1-37：账号级互斥锁串行化 /sessions 与 /runs/active/concede（加锁顺序恒为 AccountLock → Session.Gate）
            var accountLock = GetAccountSessionLock(accountIdKey);
            await accountLock.WaitAsync(ctx.RequestAborted);
            try
            {
                bool initIsTourney = init.PlayMode == EPlayMode.Tournament
                    || (init.TournamentSessionId.HasValue && init.TournamentSessionId.Value != Guid.Empty);
                Guid tourneyTid = init.TournamentSessionId ?? Guid.Empty;

                // 0. 极简 3D 竞技场零顶档路由（非锦标赛开局且账号已装载 3D 竞技场队列时激活）：
                //    绝对不移除/不覆盖/不完结普通与排位活跃局，仅顺手把内存普通局安全落盘后直接返回 arena_ 独立会话。
                if (!initIsTourney)
                {
                    var arenaStore = ctx.RequestServices.GetService<ArenaSessionStore>();
                    var arenaService = ctx.RequestServices.GetService<ArenaDuelService>();
                    if (arenaStore != null && arenaService != null &&
                        arenaStore.TryActivateOrResume(accountIdKey, out var arena) && arena != null)
                    {
                        var existingNormal = sessions.GetByAccount(accountIdKey);
                        if (existingNormal != null)
                        {
                            bool acquiredNormal = await TryAcquireSessionGateBoundedAsync(existingNormal, 500, ctx.RequestAborted);
                            if (acquiredNormal)
                            {
                                try
                                {
                                    var normalHandle = SessionRegistry.Get(existingNormal.Sid);
                                    if (normalHandle != null)
                                    {
                                        try { db.FlushRunImmediate(normalHandle.Run.RunId, callerHoldsSessionGate: true); } catch { }
                                    }
                                }
                                finally
                                {
                                    existingNormal.Gate.Release();
                                }
                            }
                            else
                            {
                                log.LogWarning(
                                    "/sessions [ARENA-3D]: 旧普通会话 Gate 持锁超时（>500ms），跳过同步落盘以避免阻塞竞技场进局 sid={sid} account={acc}",
                                    existingNormal.Sid, account.Username);
                            }
                        }

                        byte[] arenaPayload;
                        long arenaRid;
                        long? arenaVisualRev;
                        string arenaModHash;
                        int arenaRound;
                        int arenaTotalRounds;
                        string arenaHero;

                        await arena.Gate.WaitAsync(ctx.RequestAborted);
                        try
                        {
                            var arenaPlayMode = init.PlayMode == EPlayMode.Tournament ? EPlayMode.Unranked : init.PlayMode;
                            var (arenaMsg, arenaRun) = arenaService.BuildSessionBootstrapMessage(
                                arena,
                                init.GameModeId ?? pool.DefaultGameModeId,
                                arenaPlayMode);
                            arenaRid = ++arena.RequestId;
                            arena.Touch(DateTime.UtcNow, ArenaSessionStore.DefaultTtl);
                            arenaPayload = Codec.WriteMessage(arenaMsg);
                            if (DebugDump.Enabled)
                            {
                                DebugDump.Write(arena.Sid, arenaRid, arenaPayload, arenaMsg);
                            }
                            arenaVisualRev = arenaRun.VisualBindingsRevision;
                            arenaModHash = ComputeEffectiveModSetHashLocalForSelection(BazaarCore.Mods.RunContentSelection.FromRules(arenaRun.CustomRules), modHost);
                            arenaRound = arena.RoundIndex + 1;
                            arenaTotalRounds = arena.TotalRounds;
                            arenaHero = arenaRun.Hero.ToString();
                        }
                        finally
                        {
                            arena.Gate.Release();
                        }

                        log.LogInformation(
                            "/sessions [ARENA-3D]: sid={sid} account={acc} hero={hero} round={round}/{total} preservedRunId={preserved}",
                            arena.Sid, account.Username, arenaHero, arenaRound, arenaTotalRounds, arena.PreservedActiveRunId ?? "-");

                        await WriteSerializedPayload(ctx, arenaPayload, arena.Sid, arenaRid, arenaVisualRev, arenaModHash);
                        return;
                    }
                }

                // P0-15 / P0-42：锦标赛请求先短持 L5a 采集只读成员权威快照（严格 L1 -> L5a 锁序）
                var tourneyLobby = (initIsTourney && tourneyTid != Guid.Empty)
                    ? lobbies?.FindLobbyForRun(tourneyTid, accountIdKey)
                    : null;
                var tourneyMember = tourneyLobby != null
                    ? lobbies!.TryGetMemberSnapshot(tourneyLobby, accountIdKey)
                    : null;
                bool memberFinishedTourney = tourneyMember is { HasFinishedRun: true };
                bool tournamentRunAlreadyFinished = memberFinishedTourney;
                Persistence.RunRow? endedTourneyRow = null;

                // 1. 优先检查内存中或 SQLite 是否存在该账号的未完结活跃对局（Resume Run / 410 重连恢复，严格防串局）
                RunState? resumedRun = null;
                bool? resumedStarterDone = null;
                ServerModHost.RunModContext? resumedModCtx = null;

                var existingSession = sessions.GetByAccount(accountIdKey);
                if (existingSession != null)
                {
                    bool acquiredExisting = await TryAcquireSessionGateBoundedAsync(existingSession, 500, ctx.RequestAborted);
                    if (acquiredExisting)
                    {
                        try
                        {
                            var existingHandle = SessionRegistry.Get(existingSession.Sid);
                            if (existingHandle != null)
                            {
                                // 新会话创建/恢复前先冲刷该局挂起防抖写入任务，保证内存与 SQLite 完全同步
                                try { db.FlushRunImmediate(existingHandle.Run.RunId, callerHoldsSessionGate: true); } catch { }
                                bool sameTourneyAsMem = initIsTourney && tourneyTid != Guid.Empty
                                    && existingHandle.Run.TournamentSessionId == tourneyTid;

                                if (sameTourneyAsMem && memberFinishedTourney)
                                {
                                    // 该锦标赛成员已被 AFK 淘汰/完赛：严禁从内存热会话复活，幂等落盘终局并标记阻断
                                    tournamentRunAlreadyFinished = true;
                                    try
                                    {
                                        var endState = tourneyMember!.FinalIsChampion ? ERunState.EndRunVictory : ERunState.EndRunDefeat;
                                        string reason = string.IsNullOrWhiteSpace(tourneyMember.RemovalReason) ? "afk_eliminated" : tourneyMember.RemovalReason;
                                        db.MarkRunEnded(existingHandle.Run.RunId, endState, reason);
                                    }
                                    catch { }
                                    DetachRunRidCache(existingHandle.Run.RunId);
                                }
                                else if (!Persistence.IsTerminalState(existingHandle.Run.State) &&
                                    CanResumeRunForInit(existingHandle.Run, init, desiredRules, hasAuthoritativeLobby))
                                {
                                    resumedRun = existingHandle.Run;
                                    resumedStarterDone = existingHandle.Engine.StartSelectionDone;
                                }
                                else if (Persistence.IsTerminalState(existingHandle.Run.State))
                                {
                                    if (sameTourneyAsMem)
                                        tournamentRunAlreadyFinished = true;
                                    DetachRunRidCache(existingHandle.Run.RunId);
                                }
                            }
                            SessionRegistry.Detach(existingSession.Sid);
                            DetachRidCache(existingSession.Sid);
                            if (tournamentRunAlreadyFinished)
                                sessions.Remove(existingSession.Sid);
                        }
                        finally
                        {
                            existingSession.Gate.Release();
                        }
                    }
                    else
                    {
                        // Bug A 根治：旧会话 Gate 正被在途慢战斗占用时绝不死等 18s 拖垮重连；
                        // 立即标记 Superseded + DetachRequested 并摘除会话映射，由下方 SQLite 权威快照无阻塞恢复，
                        // 在途旧命令执行完毕后将触发 POST /commands Fencing 丢弃全部副作用（0 脑裂、0 覆写）。
                        existingSession.MarkDetachRequested();
                        existingSession.MarkSuperseded();
                        existingSession.CommandLog.Clear();
                        sessions.Remove(existingSession.Sid);
                        SessionRegistry.Detach(existingSession.Sid);
                        DetachRidCache(existingSession.Sid);
                        log.LogWarning(
                            "/sessions: 旧会话 Gate 持锁超时（>500ms），已标记 Superseded 并即时驱逐，改由 SQLite 权威快照无阻塞恢复 oldSid={oldSid} account={acc}",
                            existingSession.Sid, account.Username);
                    }
                }

                if (resumedRun == null)
                {
                    // P0-15：锦标赛强制路由 LoadLatestTournamentRun，绝不落入 LoadLatestActiveRun 拉错单人局！
                    var savedRow = (initIsTourney && tourneyTid != Guid.Empty)
                        ? db.LoadLatestTournamentRun(account.AccountId, tourneyTid)
                        : db.LoadLatestActiveRun(account.AccountId);

                    if (initIsTourney && tourneyTid != Guid.Empty && savedRow != null)
                    {
                        bool dbRowIsEnded = savedRow.IsEnded || Persistence.IsTerminalState(savedRow.State);
                        if (dbRowIsEnded || memberFinishedTourney)
                        {
                            tournamentRunAlreadyFinished = true;
                            endedTourneyRow = savedRow;
                            if (!savedRow.IsEnded)
                            {
                                try
                                {
                                    var endState = tourneyMember?.FinalIsChampion == true ? ERunState.EndRunVictory : ERunState.EndRunDefeat;
                                    string reason = string.IsNullOrWhiteSpace(tourneyMember?.RemovalReason) ? "afk_eliminated" : tourneyMember!.RemovalReason;
                                    db.MarkRunEnded(savedRow.RunId, endState, reason);
                                }
                                catch { }
                            }
                            savedRow = null;
                        }
                    }

                    // P0-15 两阶段反序列化：阶段 1 轻量只读头解析校验 -> 阶段 2 按快照自身 SelectedModIds 解析权威 Mod 上下文后再重建 CoreCard！
                    if (savedRow != null &&
                        RunSnapshotSerializer.TryReadHeader(savedRow.Snapshot, savedRow.RulesJson, out var header) &&
                        header != null &&
                        !Persistence.IsTerminalState(header.State) &&
                        CanResumeHeaderForInit(header, init, desiredRules, hasAuthoritativeLobby))
                    {
                        resumedModCtx = modHost?.ResolveRunModContext(
                            BazaarCore.Mods.RunContentSelection.FromRules(header.CustomRules), pool, monsters, archetypeIndex);
                        var resumedRepo = resumedModCtx?.Repository ?? modHost?.ActiveRepository ?? fallbackRepo;

                        if (RunSnapshotSerializer.TryDeserialize(
                                savedRow.Snapshot,
                                resumedRepo,
                                out var restored,
                                out var snapDto,
                                extraMutators: resumedModCtx?.CustomMutatorsById ?? modHost?.Registry.RuntimeContext.EffectiveCustomMutatorsById) &&
                            restored != null &&
                            !Persistence.IsTerminalState(restored.State) &&
                            CanResumeRunForInit(restored, init, desiredRules, hasAuthoritativeLobby))
                        {
                            resumedRun = restored;
                            resumedStarterDone = snapDto?.StartSelectionDone ?? header.StartSelectionDone;
                        }
                    }
                }

                // P0-15 × P0-42：在开启全新对局前硬拦截同场已终结/已 AFK 淘汰锦标赛成员，返回 HTTP 409 Conflict 绝不开 Day 1 僵尸局！
                if (resumedRun == null && initIsTourney && tourneyTid != Guid.Empty && tournamentRunAlreadyFinished)
                {
                    bool isChampion = tourneyMember?.FinalIsChampion ?? (endedTourneyRow?.State == ERunState.EndRunVictory);
                    bool isEliminated = tourneyMember?.FinalIsEliminated ?? !isChampion;
                    string reason = !string.IsNullOrWhiteSpace(tourneyMember?.RemovalReason)
                        ? tourneyMember!.RemovalReason
                        : (!string.IsNullOrWhiteSpace(endedTourneyRow?.EndedReason) ? endedTourneyRow!.EndedReason! : (isChampion ? "champion" : "ended"));

                    log.LogInformation(
                        "/sessions [BLOCKED_FINISHED_TOURNAMENT]: account={acc} tid={tid} reason={reason} elim={elim} champ={champ}",
                        account.Username, tourneyTid, reason, isEliminated, isChampion);

                    ctx.Response.StatusCode = StatusCodes.Status409Conflict;
                    ctx.Response.ContentType = "application/json; charset=utf-8";
                    await ctx.Response.WriteAsync(JsonSerializer.Serialize(new
                    {
                        error = "tournament_run_finished",
                        tournamentSessionId = tourneyTid,
                        reason,
                        isEliminated,
                        isChampion,
                    }, JsonOpts), ctx.RequestAborted);
                    return;
                }

                var session = sessions.Create(accountIdKey, account.Username, init, existingRunId: resumedRun?.RunId);

                if (resumedRun != null)
                {
                    if (string.IsNullOrWhiteSpace(resumedRun.AccountId))
                        resumedRun.AccountId = accountIdKey;
                    if (string.IsNullOrWhiteSpace(resumedRun.Username))
                        resumedRun.Username = account.Username;
                    if (!resumedRun.TournamentSessionId.HasValue && init.TournamentSessionId.HasValue)
                        resumedRun.TournamentSessionId = init.TournamentSessionId;

                    // P0-42 重连端二次保险：若锦标赛大厅托管已将成员进度向前推进，先对齐 resumedRun 再构造 RunEngine 防止倒流
                    if (tourneyMember != null && tourneyMember.CurrentDay > resumedRun.Day && !Persistence.IsTerminalState(resumedRun.State))
                    {
                        resumedRun.Day = tourneyMember.CurrentDay;
                        resumedRun.Hour = 1;
                        resumedRun.State = ERunState.Choice;
                        resumedRun.CurrentEncounterId = null;
                        resumedRun.ActiveEncounterCardInstanceId = null;
                        resumedRun.SelectionSet.Clear();
                        resumedRun.SuspendedStates.Clear();
                        resumedRun.Victories = Math.Max(resumedRun.Victories, (uint)Math.Max(0, tourneyMember.FinalVictories));
                        resumedRun.Defeats = Math.Max(resumedRun.Defeats, (uint)Math.Max(0, tourneyMember.FinalDefeats));
                        uint authCompletedDay = tourneyMember.LastCompletedPvpDay > 0
                            ? tourneyMember.LastCompletedPvpDay
                            : (tourneyMember.CurrentDay > 1 ? tourneyMember.CurrentDay - 1 : 0u);
                        resumedRun.LastCompletedPvpDay = Math.Max(resumedRun.LastCompletedPvpDay, authCompletedDay);
                        int curPrestige = resumedRun.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Prestige, tourneyMember.FinalPrestige);
                        resumedRun.SetBasePlayerAttribute(EPlayerAttributeType.Prestige, Math.Max(0, Math.Min(curPrestige, tourneyMember.FinalPrestige)));
                    }

                    bool starterDone = resumedStarterDone ?? resumedRun.StartSelectionDone;
                    resumedRun.StartSelectionDone = starterDone;

                    resumedModCtx ??= modHost?.ResolveRunModContext(BazaarCore.Mods.RunContentSelection.FromRules(resumedRun.CustomRules), pool, monsters, archetypeIndex);
                    var resumedEngine = new RunEngine(
                        resumedRun,
                        resumedModCtx?.Pool ?? runPool,
                        resumedModCtx?.Monsters ?? runMonsters,
                        levelUps, mode,
                        resumedModCtx?.Repository ?? activeRepo,
                        ghosts,
                        resumedModCtx?.ArchetypeIndex ?? runArchetypeIndex,
                        playerRules, lobbies, diSessions ?? sessions,
                        pvpCoordinator, socialSink, accounts, challengeService, db,
                        resumedModCtx?.RuntimeContext ?? modHost?.Registry.RuntimeContext,
                        modHost: modHost,
                        runVisualBindings: resumedModCtx?.VisualBindingsByCustomId,
                        runModContext: resumedModCtx);
                    if (starterDone)
                    {
                        StartSelectionDoneProp?.SetValue(resumedEngine, true);
                    }
                    resumedEngine.DeferPostResponsePersistence = true;

                    resumedRun.PublishPublicSummary();
                    resumedRun.BumpStateVersion();
                    SessionRegistry.Attach(session.Sid, resumedRun, resumedEngine);
                    MarkSessionReestablished(session.Sid, resumedRun.RunId);
                    try { SaveSnapshotImmediate(db, resumedRun, session, resumedEngine); } catch { }
                    try { advisorService?.NotifyAccountUpdated(accountIdKey); } catch { }
                    try
                    {
                        var tLobby = lobbies?.FindLobbyForRun(resumedRun.TournamentSessionId, accountIdKey);
                        if (tLobby != null)
                            lobbies!.RecordRunProgress(tLobby, accountIdKey, resumedRun);
                    }
                    catch { }

                    // D2-P1-04：紧前下发的 NetMessageGameStateSync 已携权威 Board = resumedRun.CurrentBoardId，跳过重复 BoardOverridden 避免撞客户端锁
                    // 问题 3 修复：Resume 首包 GameStateSync.Cards 排除 ActiveEncounterCard（服务端仍完整保留），
                    // 使客户端处理紧随其后的 StateTransitioned 时原生触发 EncounterPlacedEvent 正确挂出祭坛/奇遇顶栏肖像
                    var resumeEvents = RunSnapshotSerializer.BuildResumeEvents(resumedRun, stateSyncAlreadyCarriesBoard: true);
                    var resumeMsgs = new List<INetMessage>
                    {
                        resumedRun.BuildRunInitialized(),
                        new NetMessageGameStateSync(RunSnapshotSerializer.BuildResumeStateSyncSnapshot(resumedRun)),
                        new NetMessageGameSim(resumedRun.BuildFullGameSim(resumeEvents)),
                    };

                    log.LogInformation(
                        "/sessions [RESUME]: sid={sid} runId={runId} account={acc} hero={hero} mode={spMode} day={day} hour={hour} state={state} cards={cards}",
                        session.Sid, resumedRun.RunId, account.Username, resumedRun.Hero,
                        resumedRun.CustomRules.SpecialModeId, resumedRun.Day, resumedRun.Hour, resumedRun.State, resumedRun.Cards.Count);

                    byte[] resumePayload = await WriteMessageAndReturnPayload(
                        ctx, new NetMessageAggregate(resumeMsgs), session, resumedRun, modHost);
                    try
                    {
                        var resumeSseHub = ctx.RequestServices?.GetService<BazaarServer.Tournament.SseEventHub>();
                        if (ShouldRecordSpectate(spectateRecorder, resumeSseHub, accountIdKey))
                        {
                            spectateRecorder!.RecordBootstrapSnapshot(
                                accountIdKey, resumedRun.RunId, resumedRun.TournamentSessionId, session.RequestId, resumePayload);
                        }
                    }
                    catch { }
                    return;
                }

                // 2. 无可复用的活跃对局 → 开启全新对局（若为随机英雄 Common，则按 ExcludedRandomHeroes 规则在服务端权威抽角）
                EHero effectiveHero = ResolveEffectiveStartHero(init.SelectedHero, desiredRules);
                log.LogInformation("/sessions [NEW]: sid={sid} account={acc} requestedHero={reqHero} hero={hero} mode={mode} special={spMode} tournament={tid}",
                    session.Sid, account.Username, init.SelectedHero, effectiveHero, init.PlayMode, desiredRules.SpecialModeId, init.TournamentSessionId);

                var run = new RunState
                {
                    RunId = session.RunId,
                    GameModeId = init.GameModeId ?? pool.DefaultGameModeId,
                    Hero = effectiveHero,
                    PlayMode = init.PlayMode,
                    AccountId = accountIdKey,
                    Username = account.Username,
                    TournamentSessionId = init.TournamentSessionId,
                    CustomRules = desiredRules.CloneNormalized(runModCtx?.CustomMutatorsById ?? modHost?.Registry.RuntimeContext.EffectiveCustomMutatorsById),
                };
                var engine = new RunEngine(
                    run, runPool, runMonsters, levelUps, mode, activeRepo, ghosts,
                    runArchetypeIndex, playerRules, lobbies, diSessions ?? sessions,
                    pvpCoordinator, socialSink, accounts, challengeService, db,
                    runModCtx?.RuntimeContext ?? modHost?.Registry.RuntimeContext,
                    modHost: modHost,
                    runVisualBindings: runModCtx?.VisualBindingsByCustomId,
                    runModContext: runModCtx);
                engine.DeferPostResponsePersistence = true;

                // 开局：发起始技能三选一 / Day 1 Hour 1 遭遇
                var startOutcome = engine.StartRun();

                // 首次响应：RunInitialized + 全量快照 + 首个 GameSim（含开局事件）
                // S-P0-1 协议稳定说明（详见 docs/audit/v15_7_starting_attrs_and_jules_socket_audit.md 2.4-2.5 节）：
                // 官方客户端 StartRunAppState.OnGameSimMessage 采用单字段覆写（AppState._cachedGameSim = message），
                // 严禁将 startOutcome.PreSplitGameSim 作为第二条 NetMessageGameSim 插入同包（会被后一条直接覆写丢弃），
                // 亦严禁撤回 P1-10 把开局 Item/Skill 的 CardSpawned 混回 Choice CardDealt（会触发客户端并发重入崩溃并破坏 Wave5A 契约）；
                // 开局权威实体已全部写入下方 NetMessageGameStateSync，由 PC/安卓双端方案 A1 在 StartRunAppState 就绪后安全补建并完成双遍容器对齐。
                // 与 /sessions [RESUME] 对齐：若 StartRun 开局直接落入 Encounter/Pedestal（如神秘传送门/海克斯），
                // 首包 GameStateSync.Cards 排除 ActiveEncounterCard，使紧随其后的 GameSim StateTransitioned 原生触发 EncounterPlacedEvent
                var msgs = new List<INetMessage>
                {
                    run.BuildRunInitialized(),
                    new NetMessageGameStateSync(RunSnapshotSerializer.BuildResumeStateSyncSnapshot(run)),
                    new NetMessageGameSim(run.BuildFullGameSim(startOutcome.Events)),
                };

                run.BumpStateVersion();
                SessionRegistry.Attach(session.Sid, run, engine);
                SidToRunId[session.Sid] = run.RunId;
                try { SaveSnapshotImmediate(db, run, session, engine); } catch { }
                try { advisorService?.NotifyAccountUpdated(accountIdKey); } catch { }
                try
                {
                    var tLobby = lobbies?.FindLobbyForRun(run.TournamentSessionId, accountIdKey);
                    if (tLobby != null)
                        lobbies!.RecordRunProgress(tLobby, accountIdKey, run);
                }
                catch { }

                byte[] startPayload = await WriteMessageAndReturnPayload(
                    ctx, new NetMessageAggregate(msgs), session, run, modHost);
                try
                {
                    var startSseHub = ctx.RequestServices?.GetService<BazaarServer.Tournament.SseEventHub>();
                    if (ShouldRecordSpectate(spectateRecorder, startSseHub, accountIdKey))
                    {
                        spectateRecorder!.RecordBootstrapSnapshot(
                            accountIdKey, run.RunId, run.TournamentSessionId, session.RequestId, startPayload);
                    }
                }
                catch { }
            }
            finally
            {
                accountLock.Release();
            }
        });

        // ── /commands ────────────────────────────────────────────────────────
        app.MapPost("/commands", async (
            HttpContext ctx,
            SessionStore sessions,
            AccountStore accounts,
            Persistence db,
            PvpGhostPool ghosts,
            ILogger<Program> log) =>
        {
            string sid = ctx.Request.Headers["sid"].ToString();

            // 极简 3D 竞技场独立路由（arena_ 前缀）：三禁隔离，绝不写 runs / pvp_ghosts / 排行榜 / 生涯 / 观战帧
            if (ArenaSessionStore.IsArenaSid(sid))
            {
                var arenaStore = ctx.RequestServices.GetService<ArenaSessionStore>();
                var arenaService = ctx.RequestServices.GetService<ArenaDuelService>();
                var arena = arenaStore?.GetBySid(sid);
                if (arena == null || arenaService == null)
                {
                    ctx.Response.StatusCode = 410;
                    return;
                }

                if (!TryValidateAccountBearerIfPresent(ctx, accounts, arena.AccountId, out var arenaBearerFailure))
                {
                    await WriteAuthFailureAsync(ctx, arenaBearerFailure!);
                    return;
                }

                byte[] arenaBody = await ReadAll(ctx);
                INetCommand arenaCmd;
                try { arenaCmd = Codec.ReadCommand(arenaBody); }
                catch (Exception ex)
                {
                    log.LogError(ex, "/commands [ARENA-3D]: 解码失败 sid={sid} ({n} bytes)", sid, arenaBody.Length);
                    ctx.Response.StatusCode = 400;
                    return;
                }

                string rawArenaRid = ctx.Request.Headers["rid"].ToString();
                bool hasArenaReqRid = long.TryParse(rawArenaRid, out long arenaReqRid) && arenaReqRid >= 0;

                byte[] arenaRespPayload;
                long arenaRespRid;
                long? arenaVisualRev;
                string arenaModHash;

                await arena.Gate.WaitAsync(ctx.RequestAborted);
                try
                {
                    var (arenaReply, respRid, arenaRun) = arenaService.HandleCommand(arena, arenaCmd, hasArenaReqRid, arenaReqRid);
                    arenaRespRid = respRid;
                    arenaRespPayload = Codec.WriteMessage(arenaReply);
                    if (DebugDump.Enabled)
                    {
                        DebugDump.Write(arena.Sid, arenaRespRid, arenaRespPayload, arenaReply);
                    }
                    arenaVisualRev = arenaRun?.VisualBindingsRevision;
                    arenaModHash = ComputeEffectiveModSetHashLocalForSelection(BazaarCore.Mods.RunContentSelection.FromRules(arenaRun?.CustomRules), modHost);
                }
                finally
                {
                    arena.Gate.Release();
                }

                log.LogInformation(
                    "/commands [ARENA-3D]: sid={sid} cmd={cmd} round={round}/{total} completed={done} rid={rid}",
                    sid, arenaCmd.GetType().Name, Math.Min(arena.RoundIndex + 1, Math.Max(1, arena.TotalRounds)), arena.TotalRounds, arena.IsCompleted, arenaRespRid);

                await WriteSerializedPayload(ctx, arenaRespPayload, arena.Sid, arenaRespRid, arenaVisualRev, arenaModHash);
                return;
            }

            var session = sessions.Get(sid);
            if (session == null)
            {
                ctx.Response.StatusCode = 410; // Gone → 客户端会用最后一次 InitializeRunCommand 重建会话
                return;
            }

            if (!TryValidateSessionBearerIfPresent(ctx, accounts, session, out var bearerFailure))
            {
                await WriteAuthFailureAsync(ctx, bearerFailure!);
                return;
            }

            byte[] body = await ReadAll(ctx);
            INetCommand cmd;
            try { cmd = Codec.ReadCommand(body); }
            catch (Exception ex)
            {
                log.LogError(ex, "/commands: 解码失败 sid={sid} ({n} bytes)", sid, body.Length);
                ctx.Response.StatusCode = 400;
                return;
            }

            string rawRid = ctx.Request.Headers["rid"].ToString();
            bool hasReqRid = long.TryParse(rawRid, out long reqRid) && reqRid >= 0;
            byte[] commandSha256 = hasReqRid ? SHA256.HashData(body) : Array.Empty<byte>();

            // P0-7：在释放 session.Gate 之后再执行网络写回，避免客户端慢网或半开连接长期霸占会话互斥锁
            byte[]? responsePayload = null;
            string responseSid = session.Sid;
            long responseRid = 0;
            long? responseVisualRev = null;
            string? responseModHash = null;
            bool shouldNotifyAdvisor = false;
            bool fencedOut = false;

            await session.Gate.WaitAsync(ctx.RequestAborted);
            try
            {
                // Bug A Fencing 前置屏障：等锁期间若旧会话已被重连/投降接管，直接返回 410 不再执行 Handle 或污染状态
                if (session.IsSuperseded || !ReferenceEquals(sessions.Get(sid), session))
                {
                    fencedOut = true;
                    session.CommandLog.Clear();
                    SessionRegistry.Detach(sid);
                    DetachRidCache(sid);
                    log.LogWarning(
                        "/commands [FENCED-PRE]: sid={sid} cmd={cmd} 等锁期间已被重连/投降接管，跳过执行并返回 410",
                        sid, cmd.GetType().Name);
                }

                var handle = fencedOut ? null : SessionRegistry.Get(sid);
                if (!fencedOut && handle == null)
                {
                    fencedOut = true;
                }

                if (!fencedOut && handle != null)
                {
                string runId = handle.Run.RunId;
                SidToRunId[sid] = runId;
                bool isFirstAfterReestablish = ConsumeSessionReestablished(sid);

                if (hasReqRid &&
                    TryReplayIdempotentCommand(runId, reqRid, commandSha256, out var cachedPayload, out long cachedRespRid) &&
                    cachedPayload != null)
                {
                    session.LastCommandAt = DateTime.UtcNow;
                    session.RequestId = Math.Max(session.RequestId, cachedRespRid);
                    log.LogInformation("/commands [RID-REPLAY]: sid={sid} runId={runId} reqRid={reqRid} respRid={respRid} cmd={cmd}",
                        sid, runId, reqRid, cachedRespRid, cmd.GetType().Name);
                    responsePayload = cachedPayload;
                    responseSid = session.Sid;
                    responseRid = cachedRespRid;
                    responseVisualRev = handle.Run.VisualBindingsRevision;
                    responseModHash = ComputeEffectiveModSetHashLocalForSelection(BazaarCore.Mods.RunContentSelection.FromRules(handle.Run.CustomRules), modHost);
                }
                else
                {
                    long prevRid = session.RequestId;
                    // P2-35：强制单调递增 session.RequestId，防止乱序旧 reqRid 导致 rid 回退
                    long rid = hasReqRid
                        ? Math.Max(session.RequestId + 1, reqRid + 1)
                        : session.RequestId + 1;
                    session.RequestId = rid;
                    session.LastCommandAt = DateTime.UtcNow;

                    int goldBefore = handle.Run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Gold, 0);
                    var stateBefore = handle.Run.State;
                    bool wasTerminalBefore = Persistence.IsTerminalState(handle.Run.State);
                    bool isOwnedSelectMove = cmd is SelectItemCommand selCmd &&
                        !string.IsNullOrEmpty(selCmd.InstanceId.Value) &&
                        handle.Run.Cards.TryGetValue(selCmd.InstanceId.Value, out var targetEntry) &&
                        targetEntry.Owner == ECombatantId.Player;

                    RunEngine.Outcome outcome;
                    if (cmd is CheatCommand cheatCmd && IsHttpCheatBlocked(handle.Run, cheatCmd))
                    {
                        outcome = new RunEngine.Outcome
                        {
                            Error = new NetMessageError(
                                $"cmd_{rid}_cheat_blocked",
                                EResponseErrorType.NotAllowed,
                                "当前模式（锦标赛/每日挑战或服务器配置）已禁用调试指令"),
                        };
                    }
                    else if (cmd is AbandonRunCommand && wasTerminalBefore)
                    {
                        outcome = new RunEngine.Outcome
                        {
                            Error = new NetMessageError(
                                $"cmd_{rid}_abandon_terminal",
                                EResponseErrorType.NotAllowed,
                                $"对局已处于终局状态（{handle.Run.State}），无法重复放弃"),
                        };
                    }
                    else
                    {
                        outcome = handle.Engine.Handle(cmd);
                    }

                    // Bug A Fencing 后置屏障：若慢命令执行期间该会话已被重连/投降接管，严禁回写 SQLite / 生涯 / 幽灵 / 锦标赛 / RID 缓存，彻底消灭双活覆盖
                    if (session.IsSuperseded || !ReferenceEquals(sessions.Get(sid), session))
                    {
                        fencedOut = true;
                        session.CommandLog.Clear();
                        SessionRegistry.Detach(sid);
                        DetachRidCache(sid);
                        log.LogWarning(
                            "/commands [FENCED-POST]: sid={sid} rid={rid} cmd={cmd} 执行期间已被重连/投降接管，已丢弃全部落盘与副作用",
                            sid, rid, cmd.GetType().Name);
                    }

                    if (!fencedOut)
                    {
                    // 仅保留最近 32 条轻量命令摘要，彻底消除全量 GameSim JSON 序列化造成的 LOH 与内存泄漏
                    AppendBoundedCommandLog(session, rid, cmd, handle.Run, outcome.Error == null);
                    if (outcome.Error != null)
                    {
                        diagnosticsRing?.RecordCommandError(cmd.GetType().Name, handle.Run.State.ToString(), outcome.Error.Message);
                    }

                    PvpGhostPool.PreparedPlayerGhost? preparedGhost = null;
                    if (outcome.Error == null)
                    {
                        shouldNotifyAdvisor = true;
                        var acc = accounts.FindByAccountId(session.AccountId);
                        bool isSandbox = handle.Run.IsSandboxRun || handle.Run.CustomRules.ShouldSkipGhostPool;

                        // Hour 6 PvP 战斗发生时，通过 P0-30 单一统一入口解析分区，先在 Session.Gate 内提取轻量不可变镜像快照，
                        // 再交由受追踪后台队列落库 SQLite 并单桶增量更新 PvpGhostPool（消除响应前同步写盘阻塞）
                        if (!isSandbox &&
                            outcome.CombatSpawnSim != null &&
                            outcome.CombatSpawnSim.CurrentState?.StateName == ERunState.PVPCombat)
                        {
                            bool hasTrueCustomCard = PvpGhostPool.HasTrueCustomCard(handle.Run);
                            string partition = PvpGhostPool.ResolveGhostPoolPartitionLocal(
                                handle.Run.CustomRules,
                                hasTrueCustomCard,
                                modHost);
                            bool isNonStandardPartition = !string.Equals(partition, PvpGhostPool.StandardPartition, StringComparison.OrdinalIgnoreCase);

                            int curHpMax = handle.Run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.HealthMax, BazaarCore.Runtime.GameDefaults.StartingHealth);
                            if (!string.Equals(partition, "none", StringComparison.OrdinalIgnoreCase) &&
                                (handle.Run.IsCustomRuleRun || isNonStandardPartition || Persistence.IsSaneGhostForDay((int)handle.Run.Day, curHpMax)))
                            {
                                try
                                {
                                    preparedGhost = ghosts.PreparePlayerGhost(
                                        handle.Run,
                                        isCustomRule: handle.Run.IsCustomRuleRun || isNonStandardPartition,
                                        poolPartition: partition);
                                }
                                catch { }
                            }
                        }

                        // 实时同步锦标赛房间成员进度（Day / Hour / Hour6 PvP 就位标记）并推送 SSE 驱动同步屏障
                        try
                        {
                            var syncLobby = lobbies?.FindLobbyForRun(handle.Run.TournamentSessionId, session.AccountId);
                            if (syncLobby != null)
                                lobbies!.RecordRunProgress(syncLobby, session.AccountId, handle.Run);
                        }
                        catch { }

                        // 局内生涯统计增量（严格遵守沙盒三禁隔离：SandboxLab 不计生涯统计）
                        if (acc != null && !handle.Run.IsSandboxRun && !handle.Run.CustomRules.ShouldSkipCareerAndLeaderboard)
                        {
                            try { RecordInRunCareerDeltas(accounts, acc, cmd, handle.Run, outcome, goldBefore); } catch { }
                        }
                    }

                    // 兜底消费沙盒外部修改挂起的同步事件与全量同步标记（若玩家在播战斗跳过 sandbox_sync，下一次任意命令自动合并下发）
                    if (outcome.Error == null &&
                        (handle.Run.PendingExternalSyncEvents.Count > 0 || handle.Run.PendingExternalForceStateSync))
                    {
                        bool extForce = outcome.ForceStateSync;
                        handle.Run.ConsumePendingExternalSync(outcome.Events, ref extForce);
                        if (extForce)
                            outcome.ForceStateSync = true;
                    }

                    INetMessage reply = BuildCommandReply(
                        cmd,
                        handle.Run,
                        outcome,
                        stateBefore,
                        isOwnedSelectMove,
                        isFirstAfterReestablish,
                        out bool isPureBoardMove,
                        out bool isCombatSequence);

                    if (VerboseCommandLog || outcome.Error != null || handle.Run.State != stateBefore)
                    {
                        log.LogInformation("/commands: sid={sid} rid={rid} cmd={cmd} ok={ok} state={state} hour={hour} day={day}",
                            sid, rid, cmd.GetType().Name, outcome.Error == null,
                            handle.Run.State, handle.Run.Hour, handle.Run.Day);
                    }

                    // 终局或局内放弃（EndRunVictory / EndRunDefeat / Shutdown）：仅首次从非终局跃迁时标记终局并结算生涯
                    bool reachedTerminal = outcome.Error == null && !wasTerminalBefore && Persistence.IsTerminalState(handle.Run.State);
                    if (reachedTerminal)
                    {
                        handle.Run.SnapshotDirty = false;
                        try { SaveSnapshotImmediate(db, handle.Run, session, handle.Engine); } catch { }
                        try
                        {
                            bool isConceded = cmd is AbandonRunCommand;
                            string endReason = isConceded
                                ? "conceded"
                                : (handle.Run.State == ERunState.EndRunVictory ? "victory" : "defeat");
                            db.MarkRunEnded(handle.Run.RunId, handle.Run.State, endReason);

                            // 沙盒实验室三禁隔离：不计入生涯胜负
                            if (!handle.Run.IsSandboxRun && !handle.Run.CustomRules.ShouldSkipCareerAndLeaderboard)
                            {
                                var acc = accounts.FindByAccountId(session.AccountId);
                                if (acc != null)
                                {
                                    int elapsed = ComputeElapsedSeconds(db, handle.Run.RunId, session.CreatedAt);
                                    accounts.RecordRunCompleted(acc, handle.Run, isConceded: isConceded, elapsedSeconds: elapsed);
                                }
                            }
                            session.CommandLog.Clear();

                            var tLobby = lobbies?.FindLobbyForRun(handle.Run.TournamentSessionId, session.AccountId);
                            if (tLobby != null)
                                lobbies!.RecordRunProgress(tLobby, session.AccountId, handle.Run);
                        }
                        catch { }
                    }
                    else if (isPureBoardMove)
                    {
                        // 高频拖拽换位走 Persistence 1500ms 惰性防抖合批：热路径零 JSON 序列化、零 SQLite I/O，停服与切局自动冲刷
                        handle.Run.SnapshotDirty = true;
                        try
                        {
                            db.SaveRunSnapshotDebounced(
                                handle.Run,
                                session.AccountId,
                                session.Gate,
                                isCustomRule: handle.Run.IsCustomRuleRun,
                                delayMs: Persistence.DefaultSaveDebounceMs);
                        }
                        catch { }
                    }
                    else if (outcome.Error == null && (isCombatSequence || handle.Run.State != stateBefore))
                    {
                        // Bug 2 防呆加固：战斗结算（PvE 战利品/PvP 战果）及核心状态跃迁（进入 Loot/Encounter/Pedestal/LevelUp/Choice）
                        // 立即同步落盘 SQLite，彻底消除客户端在胜利或切店瞬间闪退导致 120ms 防抖快照丢失的窗口
                        handle.Run.SnapshotDirty = false;
                        try { SaveSnapshotImmediate(db, handle.Run, session, handle.Engine); } catch { }
                    }
                    else
                    {
                        // 同态常规交互（商店内连续买卖/刷新等）走 120ms 惰性防抖写盘：响应前零序列化与零写盘阻塞，连续快操作自动合并
                        handle.Run.SnapshotDirty = true;
                        try
                        {
                            db.SaveRunSnapshotDebounced(
                                handle.Run,
                                session.AccountId,
                                session.Gate,
                                isCustomRule: handle.Run.IsCustomRuleRun,
                                delayMs: 120);
                        }
                        catch { }
                    }

                    byte[] replyPayload = SerializeAndRecordResponse(session, runId, reqRid, hasReqRid, commandSha256, reply);
                    responsePayload = replyPayload;
                    responseSid = session.Sid;
                    responseRid = session.RequestId;
                    responseVisualRev = handle.Run.VisualBindingsRevision;
                    responseModHash = ComputeEffectiveModSetHashLocalForSelection(BazaarCore.Mods.RunContentSelection.FromRules(handle.Run.CustomRules), modHost);

                    // P0-7：在写网络响应之前先将战后异步持久化入队（并纳入全局排空计数），
                    // 即使客户端随后在写响应瞬间断连抛出 IOException/OperationCanceledException，幽灵/回放/锦标赛落盘也不会丢失
                    var deferredActions = outcome.DeferredPostResponseActions;
                    if (preparedGhost != null || deferredActions is { Count: > 0 })
                    {
                        var ghostToCommit = preparedGhost;
                        var actionsToRun = deferredActions;
                        string persistTag = $"run={runId},cmd={cmd.GetType().Name}";
                        QueueTrackedPostResponsePersistence(() =>
                        {
                            if (ghostToCommit != null)
                            {
                                try
                                {
                                    ghosts.CommitPreparedPlayerGhost(ghostToCommit, db);
                                }
                                catch (Exception ex)
                                {
                                    Console.Error.WriteLine($"[GameServerEndpoints] CommitPreparedPlayerGhost 失败 ({persistTag}): {ex.Message}");
                                }
                            }
                            if (actionsToRun != null)
                            {
                                for (int i = 0; i < actionsToRun.Count; i++)
                                {
                                    try
                                    {
                                        actionsToRun[i]();
                                    }
                                    catch (Exception ex)
                                    {
                                        Console.Error.WriteLine($"[GameServerEndpoints] DeferredPostResponseAction[{i}] 失败 ({persistTag}): {ex.Message}");
                                    }
                                }
                            }
                        }, persistTag);
                    }

                    // P0-44 精准观战门控：仅当目标账号存在活跃 SSE 棋盘订阅者或有效 HTTP 观战租约时才执行录制，彻底消除无观战者 LOH 浪费
                    if (outcome.Error == null && spectateRecorder != null)
                    {
                        if (ShouldRecordSpectate(spectateRecorder, sseHub, session.AccountId))
                        {
                            string recAccountId = session.AccountId;
                            string recRunId = handle.Run.RunId;
                            Guid? recTourneyId = handle.Run.TournamentSessionId;
                            long recFromRid = hasReqRid ? reqRid : prevRid;
                            long recRid = session.RequestId;
                            bool recCombat = isCombatSequence;
                            ThreadPool.UnsafeQueueUserWorkItem(_ =>
                            {
                                try
                                {
                                    spectateRecorder.RecordCommandDelta(
                                        recAccountId,
                                        recRunId,
                                        recTourneyId,
                                        recFromRid,
                                        recRid,
                                        replyPayload,
                                        recCombat);
                                }
                                catch { }
                            }, state: null);
                        }
                    }
                    // 若等待期间客户端已通过 DELETE /sessions 发起短超时退局请求，趁仍持有 session.Gate 原地安全收尾落盘并摘除会话，
                    // 彻底消灭 60s 堵死同时保证 0 脑裂、0 丢档
                    if (session.IsDetachRequested)
                    {
                        FinalizeDetachedSessionLocked(
                            session,
                            sid,
                            db,
                            sessions,
                            spectateRecorder,
                            forceSaveIfNonTerminal: false);
                        shouldNotifyAdvisor = true;
                    }
                    }
                }
                }
            }
            finally
            {
                session.Gate.Release();
            }

            if (fencedOut)
            {
                ctx.Response.StatusCode = 410;
                return;
            }

            if (shouldNotifyAdvisor)
            {
                try { advisorService?.NotifyAccountUpdated(session.AccountId); } catch { }
            }

            if (responsePayload != null)
            {
                await WriteSerializedPayload(ctx, responsePayload, responseSid, responseRid, responseVisualRev, responseModHash);
            }
        });

        static void FinalizeDetachedSessionLocked(
            Session session,
            string sid,
            Persistence db,
            SessionStore sessions,
            ISpectateFrameRecorder? spectateRecorder,
            bool forceSaveIfNonTerminal)
        {
            var handle = SessionRegistry.Get(sid);
            if (handle != null)
            {
                if (!Persistence.IsTerminalState(handle.Run.State))
                {
                    if (forceSaveIfNonTerminal || handle.Run.SnapshotDirty)
                    {
                        handle.Run.SnapshotDirty = false;
                        try { SaveSnapshotImmediate(db, handle.Run, session, handle.Engine); } catch { }
                    }
                }
                else
                {
                    handle.Run.SnapshotDirty = false;
                    try { db.FlushRunImmediate(handle.Run.RunId, callerHoldsSessionGate: true); } catch { }
                }
            }
            session.CommandLog.Clear();
            sessions.Remove(sid);
            SessionRegistry.Detach(sid);
            DetachRidCache(sid);
            if (sessions.GetByAccount(session.AccountId) == null)
            {
                try { spectateRecorder?.ClearForAccount(session.AccountId); } catch { }
            }
        }

        static bool ShouldRecordSpectate(ISpectateFrameRecorder? recorder, BazaarServer.Tournament.SseEventHub? hub, string accountId)
            => recorder is SpectateFrameStore store
                ? store.ShouldRecordForAccount(accountId)
                : (hub != null && hub.HasBoardSubscribers(accountId));

        // ── DELETE /sessions ─────────────────────────────────────────────────
        app.MapDelete("/sessions", async (HttpContext ctx, SessionStore sessions, AccountStore accounts, Persistence db) =>
        {
            string sid = ctx.Request.Headers["sid"].ToString();

            // 3D 竞技场会话清理：仅从 ArenaSessionStore 移除，绝不触碰普通/排位活跃局或数据库
            if (ArenaSessionStore.IsArenaSid(sid))
            {
                var arenaStore = ctx.RequestServices.GetService<ArenaSessionStore>();
                var arena = arenaStore?.GetBySid(sid);
                if (!TryValidateAccountBearerIfPresent(ctx, accounts, arena?.AccountId, out var arenaDelBearerFailure))
                {
                    await WriteAuthFailureAsync(ctx, arenaDelBearerFailure!);
                    return;
                }
                arenaStore?.RemoveBySid(sid);
                ctx.Response.StatusCode = 200;
                return;
            }

            var session = sessions.Get(sid);
            if (!TryValidateSessionBearerIfPresent(ctx, accounts, session, out var bearerFailure))
            {
                await WriteAuthFailureAsync(ctx, bearerFailure!);
                return;
            }
            if (session != null)
            {
                // 500ms 短超时抢锁：若当前会话被慢战斗 /commands 占住，不死等 60s 堵死「退至主菜单」与 L2 重进；
                // 改置 MarkDetachRequested 并在 Wait(0) 封闭擦肩竞态，交由在途命令收尾落盘后锁内原地摘除（0 脑裂 0 丢档）
                bool acquired = await session.Gate.WaitAsync(TimeSpan.FromMilliseconds(500), ctx.RequestAborted);
                if (!acquired)
                {
                    session.MarkDetachRequested();
                    acquired = session.Gate.Wait(0);
                }

                if (acquired)
                {
                    try
                    {
                        FinalizeDetachedSessionLocked(
                            session,
                            sid,
                            db,
                            sessions,
                            spectateRecorder,
                            forceSaveIfNonTerminal: true);
                    }
                    finally
                    {
                        session.Gate.Release();
                    }
                    try { advisorService?.NotifyAccountUpdated(session.AccountId); } catch { }
                }
            }
            else
            {
                sessions.Remove(sid);
                SessionRegistry.Detach(sid);
                DetachRidCache(sid);
            }
            ctx.Response.StatusCode = 200;
        });

        // ── 当前局摘要（主菜单会拉）──────────────────────────────────────────
        app.MapGet("/runs/active/summary", (
            HttpContext ctx,
            AccountStore accounts,
            SessionStore sessions,
            Persistence db,
            GameModeConfig mode) =>
        {
            if (!TryResolveAccount(ctx, accounts, out var acc, out var authFailure))
                return AccountAuthResolver.ErrorResult(authFailure!, JsonOpts);

            // 1. 优先查内存活跃对局（D8-P1-02：读取不可变 volatile RunPublicSummarySnapshot；D6-P1-17：返回真实 StartingPrestige）
            var memSession = sessions.GetByAccount(acc!.AccountId.ToString("N"));
            if (memSession != null)
            {
                var handle = SessionRegistry.Get(memSession.Sid);
                if (handle != null)
                {
                    var summary = handle.Run.PublicSummary;
                    if (!summary.IsTerminal)
                    {
                        var (initPrestige, maxPrestige) = ResolveEffectivePrestigeBounds(summary.RulesSnapshot, mode, summary.Prestige);
                        return Results.Json(new
                        {
                            HasActiveRun = true,
                            RunId = (Guid?)ToGuidOrDeterministic(summary.RunId),
                            PlayMode = summary.PlayMode.ToString(),
                            SpecialModeId = summary.SpecialModeIdName,
                            Hero = summary.Hero.ToString(),
                            Day = summary.Day,
                            Hour = summary.Hour,
                            CurrentPrestige = summary.Prestige,
                            InitialPrestige = initPrestige,
                            MaxPrestige = maxPrestige,
                            Victories = summary.Victories,
                            Defeats = summary.Defeats,
                        }, JsonOpts);
                    }
                }
            }

            // 2. 查 SQLite 未完结对局（P2-35 & D6-P1-17：解析真实 StartingPrestige 与 SpecialModeId）
            var row = db.LoadLatestActiveRun(acc.AccountId);
            if (row != null)
            {
                CustomRunRuleSet? rowRules = TryDeserializeRunRowRules(row);
                var (initPrestige, maxPrestige) = ResolveEffectivePrestigeBounds(rowRules, mode, row.Prestige);
                return Results.Json(new
                {
                    HasActiveRun = true,
                    RunId = (Guid?)ToGuidOrDeterministic(row.RunId),
                    PlayMode = row.PlayMode.ToString(),
                    SpecialModeId = ResolveRunRowSpecialModeId(row),
                    Hero = row.Hero.ToString(),
                    Day = row.Day,
                    Hour = row.Hour,
                    CurrentPrestige = row.Prestige,
                    InitialPrestige = initPrestige,
                    MaxPrestige = maxPrestige,
                    Victories = row.Victories,
                    Defeats = row.Defeats,
                }, JsonOpts);
            }

            return Results.Json(new
            {
                HasActiveRun = false,
                RunId = (Guid?)null,
                PlayMode = (string?)null,
                SpecialModeId = (string?)null,
                Hero = (string?)null,
                Day = 0u,
                Hour = 0u,
                CurrentPrestige = 0,
                InitialPrestige = mode.PrestigeInitial,
                MaxPrestige = mode.PrestigeMax,
                Victories = 0u,
                Defeats = 0u,
            }, JsonOpts);
        });

        // ── 主动投降当前活跃对局 ─────────────────────────────────────────────
        app.MapPost("/runs/active/concede", async (
            HttpContext ctx,
            AccountStore accounts,
            SessionStore sessions,
            Persistence db,
            ILogger<Program> log) =>
        {
            if (!TryResolveAccount(ctx, accounts, out var acc, out var authFailure))
                return AccountAuthResolver.ErrorResult(authFailure!, JsonOpts);

            string accountIdKey = acc!.AccountId.ToString("N");
            string concededRunId = "";

            // P1-37：与 /sessions 共享同账号互斥锁（AccountLock → Session.Gate），杜绝并发建局/投降竞态
            var accountLock = GetAccountSessionLock(accountIdKey);
            await accountLock.WaitAsync(ctx.RequestAborted);
            try
            {
                // 投降前有界抢锁并冲刷挂起的异步写盘任务；若旧会话 Gate 被慢命令占住超时（>500ms），
                // 立即标记 Superseded 并驱逐旧会话，交由下方 SQLite ConcedeActiveRuns 完成终局投降（0 死等、0 脑裂）。
                var memSession = sessions.GetByAccount(accountIdKey);
                if (memSession != null)
                {
                    bool acquiredConcede = await TryAcquireSessionGateBoundedAsync(memSession, 500, ctx.RequestAborted);
                    if (acquiredConcede)
                    {
                        try
                        {
                            var handle = SessionRegistry.Get(memSession.Sid);
                            if (handle != null)
                            {
                                concededRunId = handle.Run.RunId;
                                try { db.FlushRunImmediate(concededRunId, callerHoldsSessionGate: true); } catch { }
                                if (!Persistence.IsTerminalState(handle.Run.State))
                                {
                                    handle.Run.State = ERunState.EndRunDefeat;
                                    handle.Run.PublishPublicSummary();
                                    handle.Run.BumpStateVersion();
                                    try
                                    {
                                        SaveSnapshotImmediate(db, handle.Run, memSession, handle.Engine);
                                        db.MarkRunEnded(handle.Run.RunId, ERunState.EndRunDefeat, "conceded");
                                        if (!handle.Run.IsSandboxRun && !handle.Run.CustomRules.ShouldSkipCareerAndLeaderboard)
                                        {
                                            int elapsed = ComputeElapsedSeconds(db, handle.Run.RunId, memSession.CreatedAt);
                                            accounts.RecordRunCompleted(acc, handle.Run, isConceded: true, elapsedSeconds: elapsed);
                                        }
                                    }
                                    catch { }
                                }
                                var tLobby = lobbies?.FindLobbyForRun(handle.Run.TournamentSessionId, accountIdKey);
                                if (tLobby != null)
                                    lobbies!.RecordRunProgress(tLobby, accountIdKey, handle.Run);
                            }
                            memSession.MarkSuperseded();
                            memSession.CommandLog.Clear();
                            sessions.Remove(memSession.Sid);
                            SessionRegistry.Detach(memSession.Sid);
                            DetachRidCache(memSession.Sid);
                            DetachRunRidCache(concededRunId);
                            try { spectateRecorder?.ClearForAccount(accountIdKey); } catch { }
                        }
                        finally
                        {
                            memSession.Gate.Release();
                        }
                    }
                    else
                    {
                        concededRunId = memSession.RunId;
                        memSession.MarkDetachRequested();
                        memSession.MarkSuperseded();
                        memSession.CommandLog.Clear();
                        sessions.Remove(memSession.Sid);
                        SessionRegistry.Detach(memSession.Sid);
                        DetachRidCache(memSession.Sid);
                        DetachRunRidCache(concededRunId);
                        try { spectateRecorder?.ClearForAccount(accountIdKey); } catch { }
                        log.LogWarning(
                            "/runs/active/concede: 旧会话 Gate 持锁超时（>500ms），已标记 Superseded 并驱逐，改由 SQLite 落盘投降 sid={sid} account={acc}",
                            memSession.Sid, acc.Username);
                    }
                    try { advisorService?.NotifyAccountUpdated(accountIdKey); } catch { }
                }
                else if (db.PendingDebounceCount > 0)
                {
                    try { db.FlushAccountPendingSaves(acc.AccountId); } catch { }
                }

                var dbConceded = db.ConcedeActiveRuns(acc.AccountId);
                if (dbConceded != null)
                {
                    if (string.IsNullOrEmpty(concededRunId)) concededRunId = dbConceded.RunId;
                    bool skipDbCareer = IsSnapshotSandboxRun(dbConceded.Snapshot);
                    if (!skipDbCareer)
                    {
                        try
                        {
                            int elapsed = ComputeElapsedSeconds(db, dbConceded.RunId, dbConceded.SavedAt);
                            accounts.RecordRunCompleted(
                                acc,
                                dbConceded.RunId,
                                dbConceded.Hero,
                                dbConceded.PlayMode,
                                dbConceded.Day,
                                dbConceded.Victories,
                                dbConceded.Defeats,
                                dbConceded.Prestige,
                                ERunState.EndRunDefeat,
                                isConceded: true,
                                elapsedSeconds: elapsed);
                        }
                        catch { }
                    }
                }

                log.LogInformation("/runs/active/concede: account={acc} runId={rid}", acc.Username, concededRunId);
                return Results.Json(new { AccountId = acc.AccountId.ToString("D"), RunId = concededRunId }, JsonOpts);
            }
            finally
            {
                accountLock.Release();
            }
        });

        // ── 开发用：自动驾驶（官方也有这个端点）─────────────────────────────
        app.MapPost("/dev/autopilot/next", (HttpContext ctx) =>
        {
            ctx.Response.StatusCode = 204;
        });
    }

    /// <summary>
    /// 断线重连防串局校验（P0-15）：
    /// - 锦标赛请求绝不恢复普通对局，且必须同 TournamentSessionId；
    /// - 非锦标赛请求绝不恢复未完结的锦标赛对局；
    /// - 玩家在大厅切换了 SpecialModeId 或规范化 SelectedModIds 后，单人局不强行续玩旧档；
    /// - 锦标赛局仅在命中权威内存大厅时校验 lobby.Rules.SelectedModIds（重启恢复窗口不受个人单人厅 Mod 勾选干扰）；
    /// - 每日挑战跨日后不再续玩昨日对局。
    /// </summary>
    private static bool CanResumeRunForInit(
        RunState candidate,
        InitializeRunCommand init,
        CustomRunRuleSet desiredRules,
        bool hasAuthoritativeLobby = false)
        => CanResumeCoreForInit(
            candidate.PlayMode,
            candidate.TournamentSessionId,
            candidate.CustomRules,
            init,
            desiredRules,
            hasAuthoritativeLobby);

    private static bool CanResumeHeaderForInit(
        RunSnapshotSerializer.RunSnapshotHeader header,
        InitializeRunCommand init,
        CustomRunRuleSet desiredRules,
        bool hasAuthoritativeLobby = false)
        => CanResumeCoreForInit(
            header.PlayMode,
            header.TournamentSessionId,
            header.CustomRules,
            init,
            desiredRules,
            hasAuthoritativeLobby);

    private static bool CanResumeCoreForInit(
        EPlayMode candPlayMode,
        Guid? candTourneyId,
        CustomRunRuleSet? candRules,
        InitializeRunCommand init,
        CustomRunRuleSet desiredRules,
        bool hasAuthoritativeLobby)
    {
        bool initIsTourney = init.PlayMode == EPlayMode.Tournament
            || (init.TournamentSessionId.HasValue && init.TournamentSessionId.Value != Guid.Empty);
        bool candIsTourney = candPlayMode == EPlayMode.Tournament
            || (candTourneyId.HasValue && candTourneyId.Value != Guid.Empty);

        if (initIsTourney != candIsTourney)
            return false;

        if (initIsTourney &&
            init.TournamentSessionId.HasValue &&
            init.TournamentSessionId.Value != Guid.Empty &&
            candTourneyId.HasValue &&
            candTourneyId.Value != Guid.Empty &&
            init.TournamentSessionId.Value != candTourneyId.Value)
        {
            return false;
        }

        if (!initIsTourney)
        {
            // Phase 0 漏洞 #5 根治：按三层架构权威 (CanonicalPrimaryMode, IsEndlessEnabled) 校验防串局
            var candPrimary = candRules?.CanonicalPrimaryMode ?? ESpecialModeId.Standard;
            var desiredPrimary = desiredRules.CanonicalPrimaryMode;
            if (candPrimary != desiredPrimary)
                return false;

            bool candEndless = candRules?.IsEndlessEnabled ?? false;
            if (candEndless != desiredRules.IsEndlessEnabled)
                return false;

            if (candPrimary == ESpecialModeId.DailyChallenge)
            {
                string today = BazaarCore.Engine.DailyChallengeSeedGenerator.GetTodayDateKeyUtc8();
                string? candDate = candRules?.DailyChallengeDate;
                if (!string.IsNullOrWhiteSpace(candDate) &&
                    !string.Equals(candDate, today, StringComparison.Ordinal))
                {
                    return false;
                }
            }

            if (!RunSnapshotSerializer.AreModSetsEqual(candRules?.SelectedModIds, desiredRules.SelectedModIds))
                return false;
        }
        else if (hasAuthoritativeLobby)
        {
            // 锦标赛仅在命中权威内存大厅时校验大厅 Mod 集，避免重启恢复窗口回退个人 playerRules 导致误拒合法锦标赛重连
            if (!RunSnapshotSerializer.AreModSetsEqual(candRules?.SelectedModIds, desiredRules.SelectedModIds))
                return false;
        }

        return true;
    }

    private static (CustomRunRuleSet Rules, bool HasAuthoritativeLobby) ResolveDesiredRulesForAccount(
        string accountIdKey,
        InitializeRunCommand init,
        PlayerRuleStore? playerRules,
        BazaarServer.Tournament.LobbyStore? lobbies)
    {
        var lobby = lobbies?.FindLobbyForRun(init.TournamentSessionId, accountIdKey);
        if (lobby != null)
            return (lobby.Rules.CloneNormalized(), true);

        if (playerRules != null)
            return (playerRules.Get(accountIdKey).CloneNormalized(), false);

        return (new CustomRunRuleSet(), false);
    }

    /// <summary>D6-P1-17：结构化 JSON 判定快照是否属于 SandboxLab（彻底消除昵称/卡名包含 "SandboxLab" 误杀生涯记账）。</summary>
    public static bool IsSnapshotSandboxRun(string? snapshotJson)
    {
        if (string.IsNullOrWhiteSpace(snapshotJson)) return false;
        try
        {
            using var doc = JsonDocument.Parse(snapshotJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (!prop.Name.Equals("CustomRules", StringComparison.OrdinalIgnoreCase)) continue;
                if (prop.Value.ValueKind != JsonValueKind.Object) return false;
                foreach (var rp in prop.Value.EnumerateObject())
                {
                    if (!rp.Name.Equals("SpecialModeId", StringComparison.OrdinalIgnoreCase)) continue;
                    if (rp.Value.ValueKind == JsonValueKind.String)
                    {
                        string? s = rp.Value.GetString();
                        return string.Equals(s, nameof(ESpecialModeId.SandboxLab), StringComparison.OrdinalIgnoreCase)
                            || string.Equals(s, "sandbox_lab", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(s, "sandbox", StringComparison.OrdinalIgnoreCase);
                    }
                    if (rp.Value.ValueKind == JsonValueKind.Number && rp.Value.TryGetInt32(out int num))
                    {
                        return num == (int)ESpecialModeId.SandboxLab;
                    }
                }
                return false;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>D6-P1-17：按对局真实 CustomRules 与 GameModeConfig 计算权威初始与最大声望（含 IronmanNoFates 截断）。</summary>
    public static (int InitialPrestige, int MaxPrestige) ResolveEffectivePrestigeBounds(
        CustomRunRuleSet? rules,
        GameModeConfig mode,
        int currentPrestige = 0)
    {
        int baseInit = mode?.PrestigeInitial > 0 ? mode.PrestigeInitial : BazaarCore.Runtime.GameDefaults.StartingPrestige;
        int initPrestige = rules != null && rules.StartingPrestige != BazaarCore.Runtime.GameDefaults.StartingPrestige
            ? Math.Max(1, rules.StartingPrestige)
            : baseInit;
        if (rules != null && rules.HasMutator(MutatorCatalog.IronmanNoFates))
            initPrestige = Math.Min(initPrestige, 10);
        int baseMax = mode?.PrestigeMax > 0 ? mode.PrestigeMax : BazaarCore.Runtime.GameDefaults.StartingPrestige;
        int maxPrestige = Math.Max(baseMax, Math.Max(initPrestige, currentPrestige));
        return (initPrestige, maxPrestige);
    }

    private static CustomRunRuleSet? TryDeserializeRunRowRules(Persistence.RunRow row)
    {
        if (!string.IsNullOrWhiteSpace(row.RulesJson))
        {
            try
            {
                var r = JsonSerializer.Deserialize<CustomRunRuleSet>(row.RulesJson, JsonOpts);
                if (r != null) return r.CloneNormalized();
            }
            catch { }
        }
        if (!string.IsNullOrWhiteSpace(row.Snapshot))
        {
            try
            {
                using var doc = JsonDocument.Parse(row.Snapshot);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var p in doc.RootElement.EnumerateObject())
                    {
                        if (p.Name.Equals("CustomRules", StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.Object)
                        {
                            var r = JsonSerializer.Deserialize<CustomRunRuleSet>(p.Value.GetRawText(), JsonOpts);
                            if (r != null) return r.CloneNormalized();
                        }
                    }
                }
            }
            catch { }
        }
        return null;
    }

    private static void AppendBoundedCommandLog(
        Session session, long rid, INetCommand cmd, RunState run, bool ok)
    {
        session.AddCommandLog(
            $"{rid}|{cmd.GetType().Name}|state={run.State}|d={run.Day}h={run.Hour}|ok={ok}");
    }

    private static void SaveSnapshotImmediate(Persistence db, RunState run, Session session, RunEngine? engine = null)
    {
        bool startDone = engine?.StartSelectionDone ?? run.StartSelectionDone;
        string snapshotJson = RunSnapshotSerializer.Serialize(
            run,
            startSelectionDone: startDone,
            pendingLevelUp: run.PendingLevelUp);
        db.SaveRunSnapshot(run, session.AccountId, snapshotJson, isCustomRule: run.IsCustomRuleRun);
    }

    private static void RecordInRunCareerDeltas(
        AccountStore accounts,
        AccountStore.Account acc,
        INetCommand cmd,
        RunState run,
        RunEngine.Outcome outcome,
        int goldBefore)
    {
        int goldAfter = run.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Gold, 0);
        int coinsSpent = cmd is SelectItemCommand or SelectSkillCommand or RerollCommand
            ? Math.Max(0, goldBefore - goldAfter)
            : 0;

        int itemsSold = cmd is SellCardCommand ? 1 : 0;
        int eventsCompleted = cmd is SelectEncounterCommand && outcome.CombatSpawnSim == null ? 1 : 0;
        int monsterVictories = 0;
        int monsterDefeats = 0;
        long damageDealt = 0;

        if (outcome.CombatSpawnSim != null && outcome.Combat != null)
        {
            bool isPvp = outcome.CombatSpawnSim.CurrentState?.StateName == ERunState.PVPCombat;
            if (!isPvp)
            {
                if (outcome.Combat.Winner == ECombatantId.Player) monsterVictories = 1;
                else monsterDefeats = 1;
            }

            if (outcome.Combat.Frames != null)
            {
                foreach (var frame in outcome.Combat.Frames)
                {
                    if (frame.OpponentUpdates?.Attributes != null &&
                        frame.OpponentUpdates.Attributes.TryGetValue(EPlayerAttributeType.Health, out var hpUpd) &&
                        hpUpd.PreviousValue > hpUpd.CurrentValue)
                    {
                        damageDealt += hpUpd.PreviousValue - hpUpd.CurrentValue;
                    }
                }
            }
        }

        if (coinsSpent > 0 || itemsSold > 0 || eventsCompleted > 0 ||
            monsterVictories > 0 || monsterDefeats > 0 || damageDealt > 0)
        {
            accounts.RecordInRunProgress(
                acc,
                run.Hero,
                monsterVictoriesDelta: monsterVictories,
                monsterDefeatsDelta: monsterDefeats,
                itemsSoldDelta: itemsSold,
                coinsSpentDelta: coinsSpent,
                eventsCompletedDelta: eventsCompleted,
                damageDealtDelta: damageDealt);
        }
    }

    private static int ComputeElapsedSeconds(Persistence db, string runId, DateTime fallbackStartUtc)
    {
        DateTime start = db.GetRunStartedAt(runId) ?? fallbackStartUtc;
        return Math.Max(0, (int)Math.Round((DateTime.UtcNow - start).TotalSeconds));
    }

    private static Guid ToGuidOrDeterministic(string rawId)
    {
        if (Guid.TryParse(rawId, out var g)) return g;
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes("run:" + (rawId ?? "")));
        byte[] bytes = new byte[16];
        Array.Copy(hash, bytes, 16);
        return new Guid(bytes);
    }

    /// <summary>
    /// P0-5：统一接入 AccountAuthResolver 防止仅凭 aid / X-Account-Id 冒充他人或绕过口令保护；
    /// 仅在非严格模式且完全匿名（未携带任何身份头）且 guest 未设口令保护时兼容降级至 guest。
    /// </summary>
    private static bool TryResolveAccount(
        HttpContext ctx,
        AccountStore accounts,
        out AccountStore.Account? account,
        out AccountAuthResolver.AuthResolution? failure)
    {
        var res = AccountAuthResolver.Resolve(ctx, accounts, requireAuth: false);
        if (res.HasExplicitFailure)
        {
            account = null;
            failure = res;
            return false;
        }
        if (res.Account != null)
        {
            account = res.Account;
            failure = null;
            return true;
        }

        if (AccountAuthResolver.IsStrictAuthEnabled())
        {
            account = null;
            failure = new AccountAuthResolver.AuthResolution(
                null,
                AccountAuthResolver.AuthStrength.None,
                StatusCodes.Status401Unauthorized,
                "AUTH_REQUIRED",
                "请先登录后再执行此操作。");
            return false;
        }

        var existingGuest = accounts.FindByUsername("guest");
        if (existingGuest != null && existingGuest.HasSecretProtection)
        {
            account = null;
            failure = new AccountAuthResolver.AuthResolution(
                null,
                AccountAuthResolver.AuthStrength.None,
                StatusCodes.Status401Unauthorized,
                "PASSWORD_AUTH_REQUIRED",
                "该账号已开启口令保护，请使用登录令牌访问。");
            return false;
        }

        account = existingGuest ?? accounts.GetOrCreateByName("guest");
        failure = null;
        return true;
    }

    /// <summary>
    /// 解析开局最终生效英雄：当客户端选择随机英雄（<see cref="EHero.Common"/>）时，
    /// 依据 <see cref="CustomRunRuleSet.ExcludedRandomHeroes"/> 过滤后权威随机抽取（全排除自动回退全部合法英雄）。
    /// </summary>
    public static EHero ResolveEffectiveStartHero(EHero selectedHero, CustomRunRuleSet? rules, Random? rng = null)
    {
        if (selectedHero != EHero.Common)
            return selectedHero;

        var eligible = rules != null
            ? rules.GetEligibleRandomHeroes()
            : CustomRunRuleSet.ResolveEligibleRandomHeroes(null);

        var validHeroes = new List<EHero>(eligible.Count);
        for (int i = 0; i < eligible.Count; i++)
        {
            if (Enum.TryParse<EHero>(eligible[i], ignoreCase: true, out var parsed) && parsed != EHero.Common)
                validHeroes.Add(parsed);
        }

        if (validHeroes.Count == 0)
        {
            for (int i = 0; i < HeroNames.PlayableHeroes.Length; i++)
            {
                if (Enum.TryParse<EHero>(HeroNames.PlayableHeroes[i], ignoreCase: true, out var parsed) && parsed != EHero.Common)
                    validHeroes.Add(parsed);
            }
        }

        if (validHeroes.Count == 0)
            return EHero.Vanessa;

        var rand = rng ?? Random.Shared;
        return validHeroes[rand.Next(validHeroes.Count)];
    }

    /// <summary>
    /// P0-5：校验 /commands 与 DELETE /sessions 请求中若携带 Authorization Bearer 头，则必须合法且与目标 session.AccountId 一致。
    /// 不带 Authorization 头的原生游戏协议客户端仅凭高熵 sid 放行以保持完全兼容。
    /// </summary>
    private static bool TryValidateSessionBearerIfPresent(
        HttpContext ctx,
        AccountStore accounts,
        Session? session,
        out AccountAuthResolver.AuthResolution? failure)
        => TryValidateAccountBearerIfPresent(ctx, accounts, session?.AccountId, out failure);

    /// <summary>校验请求中可选 Authorization Bearer 令牌是否合法并与目标账号（支持有无横杠 GUID）匹配。</summary>
    private static bool TryValidateAccountBearerIfPresent(
        HttpContext ctx,
        AccountStore accounts,
        string? expectedAccountId,
        out AccountAuthResolver.AuthResolution? failure)
    {
        string authHeader = ctx.Request.Headers["Authorization"].ToString().Trim();
        if (string.IsNullOrEmpty(authHeader))
        {
            failure = null;
            return true;
        }

        var bearerAcc = accounts.FindByAccessToken(authHeader);
        if (bearerAcc == null)
        {
            failure = new AccountAuthResolver.AuthResolution(
                null,
                AccountAuthResolver.AuthStrength.None,
                StatusCodes.Status401Unauthorized,
                "INVALID_TOKEN",
                "登录令牌无效或已过期，请重新登录。");
            return false;
        }

        if (!string.IsNullOrEmpty(expectedAccountId))
        {
            string expectedNorm = ArenaSessionStore.NormalizeAccountKey(expectedAccountId);
            string bearerNorm = bearerAcc.AccountId.ToString("N");
            if (!string.Equals(bearerNorm, expectedNorm, StringComparison.OrdinalIgnoreCase))
            {
                failure = new AccountAuthResolver.AuthResolution(
                    null,
                    AccountAuthResolver.AuthStrength.None,
                    StatusCodes.Status403Forbidden,
                    "SESSION_ACCOUNT_MISMATCH",
                    "登录账号与当前对局会话归属不一致，已拒绝操作。");
                return false;
            }
        }

        failure = null;
        return true;
    }

    private static async Task WriteAuthFailureAsync(HttpContext ctx, AccountAuthResolver.AuthResolution failure)
    {
        int code = failure.FailureStatusCode > 0 ? failure.FailureStatusCode : StatusCodes.Status401Unauthorized;
        ctx.Response.StatusCode = code;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        var payload = new
        {
            error = failure.ErrorMessageZh ?? "身份认证失败，请重新登录。",
            code = failure.ErrorCode ?? "AUTH_REQUIRED",
        };
        await JsonSerializer.SerializeAsync(ctx.Response.Body, payload, JsonOpts, ctx.RequestAborted);
    }

    private static async Task<byte[]> ReadAll(HttpContext ctx)
    {
        long? contentLength = ctx.Request.ContentLength;
        if (contentLength == 0)
            return Array.Empty<byte>();
        if (contentLength is > 0 and <= 1024 * 1024)
        {
            int expected = (int)contentLength.Value;
            byte[] buffer = new byte[expected];
            int offset = 0;
            while (offset < expected)
            {
                int n = await ctx.Request.Body.ReadAsync(buffer.AsMemory(offset, expected - offset), ctx.RequestAborted);
                if (n == 0) break;
                offset += n;
            }
            if (offset == expected)
                return buffer;
            var trimmed = new byte[offset];
            Buffer.BlockCopy(buffer, 0, trimmed, 0, offset);
            return trimmed;
        }
        using var ms = new MemoryStream(contentLength is > 0 and <= int.MaxValue ? (int)Math.Min(contentLength.Value, 65536) : 256);
        await ctx.Request.Body.CopyToAsync(ms, ctx.RequestAborted);
        return ms.ToArray();
    }

    /// <summary>
    /// D6-P1-11：全模式作弊门禁严格 6 级优先级：
    /// 1) 沙盒 sandbox_sync 零副作用同步永远放行；
    /// 2) BAZAAR_DISABLE_CHEATS == "1" 运维硬禁用高于一切逃生变量；
    /// 3) SandboxLab 放行；
    /// 4) BAZAAR_ALLOW_CHEATS_ALL_MODES == "1" 全模式开发逃生；
    /// 5) Tournament + BAZAAR_ALLOW_TOURNAMENT_CHEATS == "1" 兼容旧逃生；
    /// 6) 其余全部 8 大正式/上榜模式默认严格拦截。
    /// </summary>
    public static bool IsHttpCheatBlocked(RunState run, CheatCommand? cmd = null)
    {
        // 1. 沙盒对局的 sandbox_sync 是零副作用状态同步通道，不受通用调试开关限制
        if (run.IsSandboxRun &&
            cmd?.Args is { Count: > 0 } &&
            string.Equals(cmd.Args[0], "sandbox_sync", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        // 2. 运维硬禁用开关最高优先（高于全部开发逃生变量）
        if (string.Equals(Environment.GetEnvironmentVariable("BAZAAR_DISABLE_CHEATS"), "1", StringComparison.Ordinal))
            return true;
        // 3. 沙盒实验室放行常规调试指令
        if (run.IsSandboxRun)
            return false;
        // 4. 全模式开发逃生变量
        if (string.Equals(Environment.GetEnvironmentVariable("BAZAAR_ALLOW_CHEATS_ALL_MODES"), "1", StringComparison.Ordinal))
            return false;
        // 5. 锦标赛旧逃生变量兼容
        if (run.PlayMode == EPlayMode.Tournament &&
            string.Equals(Environment.GetEnvironmentVariable("BAZAAR_ALLOW_TOURNAMENT_CHEATS"), "1", StringComparison.Ordinal))
        {
            return false;
        }
        // 6. 默认拦截全部正式与上榜模式（Standard / Ranked / DailyChallenge / EndlessTower / BossRush / CrossHeroMayhem / MutatorChallenge / Tournament）
        return true;
    }

    /// <summary>D3-P1-12（合流胶水 #5）：统一委托 ServerModHost.ComputeEffectiveModSetHashForSelection（含递归依赖闭包、历史版本覆写指纹与 cosmetic 过滤）。</summary>
    public static string ComputeEffectiveModSetHashLocalForSelection(BazaarCore.Mods.RunContentSelection? selection, ServerModHost? modHost)
        => ServerModHost.ComputeEffectiveModSetHashForSelection(selection, modHost);

    /// <summary>向后兼容重载（纯 Mod ID 列表；不与 RunContentSelection 产生 null 字面量二义性）。</summary>
    public static string ComputeEffectiveModSetHashLocal(IReadOnlyList<string>? selectedModIds, ServerModHost? modHost)
        => ServerModHost.ComputeEffectiveModSetHashForSelection(BazaarCore.Mods.RunContentSelection.FromModIds(selectedModIds), modHost);

    private static byte[] SerializeAndRecordResponse(
        Session session,
        string runId,
        long reqRid,
        bool hasReqRid,
        byte[] commandSha256,
        INetMessage message)
    {
        byte[] payload = Codec.WriteMessage(message);
        if (DebugDump.Enabled)
        {
            DebugDump.Write(session.Sid, session.RequestId, payload, message);
        }
        if (hasReqRid)
        {
            RecordIdempotentResponse(runId, reqRid, commandSha256, payload, session.RequestId);
        }
        return payload;
    }

    private static Task WriteSerializedPayload(
        HttpContext ctx,
        byte[] payload,
        string sid,
        long responseRid,
        RunState? run,
        ServerModHost? modHost)
    {
        long? visualRev = run != null ? run.VisualBindingsRevision : null;
        string effectiveModHash = ComputeEffectiveModSetHashLocalForSelection(BazaarCore.Mods.RunContentSelection.FromRules(run?.CustomRules), modHost);
        return WriteSerializedPayload(ctx, payload, sid, responseRid, visualRev, effectiveModHash, run?.RunId, run?.StateVersion);
    }

    private static async Task WriteSerializedPayload(
        HttpContext ctx,
        byte[] payload,
        string sid,
        long responseRid,
        long? visualBindingsRevision,
        string? effectiveModHash,
        string? runId = null,
        long? stateVersion = null)
    {
        ctx.Response.StatusCode = 200;
        ctx.Response.ContentType = "application/msgpack";
        ctx.Response.Headers["sid"] = sid;
        ctx.Response.Headers["rid"] = responseRid.ToString();
        ctx.Response.Headers["X-Bazaar-Trace-Id"] = ctx.TraceIdentifier;
        ctx.Response.Headers["X-Bazaar-Rid"] = responseRid.ToString();
        if (!string.IsNullOrEmpty(runId))
            ctx.Response.Headers["X-Bazaar-Run-Id"] = runId;
        if (stateVersion.HasValue)
            ctx.Response.Headers["X-Bazaar-State-Ver"] = stateVersion.Value.ToString();
        if (visualBindingsRevision.HasValue)
            ctx.Response.Headers["X-Visual-Bindings-Rev"] = visualBindingsRevision.Value.ToString();
        if (!string.IsNullOrEmpty(effectiveModHash))
            ctx.Response.Headers["X-Mod-Set-Hash"] = effectiveModHash;
        ctx.Response.ContentLength = payload.Length;
        await ctx.Response.Body.WriteAsync(payload, 0, payload.Length);
    }

    private static async Task<byte[]> WriteMessageAndReturnPayload(
        HttpContext ctx,
        INetMessage message,
        Session session,
        RunState? run,
        ServerModHost? modHost)
    {
        byte[] payload = Codec.WriteMessage(message);

        if (DebugDump.Enabled)
        {
            DebugDump.Write(session.Sid, session.RequestId, payload, message);
        }

        await WriteSerializedPayload(ctx, payload, session.Sid, session.RequestId, run, modHost);
        return payload;
    }

    /// <summary>P2-11：限流错误统一填充官方客户端 NetErrorHandler 识别的 MessageId="RateLimited"。</summary>
    public static NetMessageError CreateRateLimitedError(string message = "Too many requests.")
        => new("RateLimited", EResponseErrorType.NotAllowed, message);

    /// <summary>P2-35 &amp; D6-P1-17：从 SQLite RunRow（优先 RulesJson，次之 ModeId）解析活跃局摘要所需的 SpecialModeId 名称。</summary>
    public static string ResolveRunRowSpecialModeId(Persistence.RunRow row)
    {
        if (!string.IsNullOrWhiteSpace(row.RulesJson))
        {
            try
            {
                var rules = JsonSerializer.Deserialize<CustomRunRuleSet>(row.RulesJson, JsonOpts);
                if (rules != null)
                    return rules.SpecialModeId.ToString();
            }
            catch
            {
                // 忽略旧格式 JSON 解析失败，回退至 ModeId 映射
            }
        }

        if (!string.IsNullOrWhiteSpace(row.ModeId))
            return GameModeCatalog.NormalizeModeName(row.ModeId);

        return nameof(ESpecialModeId.Standard);
    }
}

public sealed class TournamentStatusDto
{
    public Guid TournamentSessionId { get; set; }
    public string Phase { get; set; } = "DayFlow";
    public uint CurrentDay { get; set; } = 1;
    public int TotalPlayers { get; set; } = 1;
    public int ActivePlayers { get; set; } = 1;
    public int ReadyPlayers { get; set; }
    public DateTime? DeadlineAt { get; set; }
    public bool PlayerReadyForPvp { get; set; }
    public bool ForcedTransition { get; set; }
    public bool CombatSubmitted { get; set; }
    public bool CanStartPvp { get; set; }
    public bool WaitingForOtherPlayers { get; set; }
    public bool IsEliminated { get; set; }
    public bool IsChampion { get; set; }
    public int? Place { get; set; }
    public bool Concede { get; set; }
    public bool EndRun { get; set; }
    public string AssignedOpponentAccountId { get; set; } = "";
    public string AssignedOpponentUsername { get; set; } = "";
    public bool WaitingForHumanDayStart { get; set; }
    public object[] Players { get; set; } = Array.Empty<object>();
    public string ExitReason { get; set; } = "";

    public static TournamentStatusDto Default() => new();
}
