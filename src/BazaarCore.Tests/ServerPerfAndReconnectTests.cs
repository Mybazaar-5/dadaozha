using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarCore.Tests.TestInfrastructure;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarGameShared.Infra.Commands;
using BazaarGameShared.Infra.Messages;
using BazaarGameShared.Infra.Messages.GameSimEvents;
using BazaarServer.Accounts;
using BazaarServer.Advisor;
using BazaarServer.Data;
using BazaarServer.Endpoints;
using BazaarServer.Game;
using BazaarServer.Mods;
using BazaarServer.Planner;
using BazaarServer.Protocol;
using BazaarServer.Storage;
using BazaarServer.TempoNet;
using BazaarServer.Tournament;
using MessagePack;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;
using Xunit.Abstractions;

namespace BazaarCore.Tests;

/// <summary>
/// 服务端性能与状态机综合回归测试：
/// 1. 军师 SSE 真事件驱动（无锁 O(1) StateVersion 探测零抢锁 + /commands 写回即时推送）；
/// 2. 48,381 镜像池 5 处热路径（单只读 SafeFileHandle 并发读取、零分配 UTF-8 清洗、位掩码 PickFromBucket、关键词索引惰性回收）；
/// 3. SQLite ApplyMigration 真跳过、排行榜 COLLATE NOCASE 索引恢复与排名一致性、CardPool &amp; /healthz 不可变快照；
/// 4. Bug 2 服务端全链路防呆（PvE 胜利即时落盘 → 连续三次崩溃/重启重连战利品非空 → 空 Loot 自愈 → 进商店即时落盘与崩溃重连货架非空 → 空商店自愈 → 10 胜终局重连）；
/// 5. 轻量诊断系统（GET /api/diagnostics/bundle、POST /api/diagnostics/report 脱敏/256KB/限流/轮转）。
/// </summary>
[Collection("GlobalStaticState")]
public sealed class ServerPerfAndReconnectTests
{
    private readonly ITestOutputHelper _output;

    public ServerPerfAndReconnectTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private sealed class ServerHarness : IAsyncDisposable
    {
        public string TempDir { get; }
        public string StateDir { get; }
        public string DbPath { get; }
        public Persistence Db { get; }
        public AccountStore Accounts { get; }
        public PlayerRuleStore RuleStore { get; }
        public SessionStore Sessions { get; }
        public LobbyStore Lobbies { get; }
        public ServerModHost ModHost { get; }
        public CardPool Pool { get; }
        public MonsterPoolStore MonsterStore { get; }
        public ServerRuntimeSnapshotProvider RuntimeSnapshots { get; }
        public PvpGhostPool Ghosts { get; }
        public PlannerSessionStore PlannerSessions { get; }
        public AdvisorService Advisor { get; }
        public DiagnosticsRingBuffer DiagRing { get; }
        public WebApplication App { get; }
        public HttpClient Http { get; }
        public GameDataRepository Repo => SharedGameDataFixture.Shared.Repo;

        private readonly List<string> _trackedSids = new();

        private ServerHarness(
            string tempDir,
            string stateDir,
            string dbPath,
            Persistence db,
            AccountStore accounts,
            PlayerRuleStore ruleStore,
            SessionStore sessions,
            LobbyStore lobbies,
            ServerModHost modHost,
            CardPool pool,
            MonsterPoolStore monsterStore,
            ServerRuntimeSnapshotProvider runtimeSnapshots,
            PvpGhostPool ghosts,
            PlannerSessionStore plannerSessions,
            AdvisorService advisor,
            DiagnosticsRingBuffer diagRing,
            WebApplication app,
            HttpClient http)
        {
            TempDir = tempDir;
            StateDir = stateDir;
            DbPath = dbPath;
            Db = db;
            Accounts = accounts;
            RuleStore = ruleStore;
            Sessions = sessions;
            Lobbies = lobbies;
            ModHost = modHost;
            Pool = pool;
            MonsterStore = monsterStore;
            RuntimeSnapshots = runtimeSnapshots;
            Ghosts = ghosts;
            PlannerSessions = plannerSessions;
            Advisor = advisor;
            DiagRing = diagRing;
            App = app;
            Http = http;
        }

        public static async Task<ServerHarness> StartAsync()
        {
            var fx = SharedGameDataFixture.Shared;
            string tempDir = Path.Combine(Path.GetTempPath(), "bazaar_srv_perf_" + Guid.NewGuid().ToString("N"));
            string modsDir = Path.Combine(tempDir, "mods");
            string stateDir = Path.Combine(tempDir, "state");
            Directory.CreateDirectory(modsDir);
            Directory.CreateDirectory(stateDir);

            string dbPath = Path.Combine(stateDir, "bazaar.db");
            var db = new Persistence(dbPath);
            var pool = fx.CreateIsolatedCardPool();
            var monsters = fx.CreateMonstersCopy();
            var modHost = new ServerModHost(fx.Repo, fx.DataDir, stateDir, fx.CreateValidCardIdsCopy(), modsRootOverride: modsDir);
            var monsterStore = new MonsterPoolStore(monsters, modHost.ActiveRepository);
            modHost.BindPools(pool, monsterStore);
            var runtimeSnapshots = new ServerRuntimeSnapshotProvider(modHost, pool);

            var accounts = new AccountStore(db);
            var ruleStore = new PlayerRuleStore(db, modHost);
            var sessions = new SessionStore();
            var lobbies = new LobbyStore();
            var ghosts = new PvpGhostPool();
            var plannerSessions = new PlannerSessionStore();
            var advisor = new AdvisorService(sessions, modHost, pool, monsterStore, runtimeSnapshots);
            var diagRing = new DiagnosticsRingBuffer();

            sessions.SessionEvicted += evicted =>
            {
                SessionRegistry.Detach(evicted.Sid);
                GameServerEndpoints.DetachRidCache(evicted.Sid);
                try { advisor.ClearForAccount(evicted.AccountId); } catch { }
            };

            long startTs = Stopwatch.GetTimestamp();
            var builder = WebApplication.CreateBuilder(Array.Empty<string>());
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Services.AddSingleton(db);
            builder.Services.AddSingleton(accounts);
            builder.Services.AddSingleton(ruleStore);
            builder.Services.AddSingleton(sessions);
            builder.Services.AddSingleton(lobbies);
            builder.Services.AddSingleton(modHost);
            builder.Services.AddSingleton<GameDataRepository>(modHost.BaseRepository);
            builder.Services.AddSingleton(pool);
            builder.Services.AddSingleton(monsterStore);
            builder.Services.AddTransient<List<BazaarServer.Data.MonsterTemplate>>(sp =>
                sp.GetRequiredService<MonsterPoolStore>().SnapshotList());
            builder.Services.AddSingleton(runtimeSnapshots);
            builder.Services.AddTransient<OverlayLocalizationStore>(sp =>
                sp.GetRequiredService<ServerRuntimeSnapshotProvider>().Current.Localization);
            builder.Services.AddTransient<LevelUpTable>(sp =>
                sp.GetRequiredService<ServerRuntimeSnapshotProvider>().Current.LevelUpTable);
            builder.Services.AddTransient<GameModeConfig>(sp =>
                sp.GetRequiredService<ServerRuntimeSnapshotProvider>().Current.GameModeConfig);
            builder.Services.AddTransient<CardArchetypeIndex>(sp =>
                sp.GetRequiredService<ServerRuntimeSnapshotProvider>().Current.ArchetypeIndex);
            builder.Services.AddSingleton(ghosts);
            builder.Services.AddSingleton(plannerSessions);
            builder.Services.AddSingleton(advisor);
            builder.Services.AddSingleton(diagRing);

            var app = builder.Build();
            app.UseRouting();
            app.Use(async (ctx, next) =>
            {
                var sw = Stopwatch.StartNew();
                try
                {
                    await next();
                }
                catch (Exception ex)
                {
                    sw.Stop();
                    diagRing.RecordException(ctx.Request.Method, ctx.Request.Path.Value ?? "/", ex, sw.ElapsedMilliseconds);
                    throw;
                }
                sw.Stop();
                if (ctx.Response.StatusCode >= 400)
                {
                    diagRing.RecordHttpError(ctx.Request.Method, ctx.Request.Path.Value ?? "/", ctx.Response.StatusCode, sw.ElapsedMilliseconds);
                }
            });

            TempoNetEndpoints.Map(app);
            GameServerEndpoints.Map(app);
            app.MapAdvisorEndpoints();
            DiagnosticsEndpoints.Map(app, stateDir, startTs);

            await app.StartAsync();
            var http = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
            return new ServerHarness(
                tempDir, stateDir, dbPath, db, accounts, ruleStore, sessions, lobbies,
                modHost, pool, monsterStore, runtimeSnapshots, ghosts, plannerSessions, advisor, diagRing, app, http);
        }

        public async Task<(string Bearer, AccountStore.Account Account)> RegisterAsync(string username)
        {
            var loginRes = Accounts.LoginByNameWithSecret(username, "PerfTest#123", allowAutoBindSecret: true);
            Assert.True(loginRes.Ok && loginRes.Account != null, loginRes.ErrorZh ?? "create account failed");
            var resp = await Http.PostAsJsonAsync("/api/auth/login/user", new { username, password = "PerfTest#123" });
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var json = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!;
            string bearer = json["AccessToken"]!.GetValue<string>();
            Assert.False(string.IsNullOrWhiteSpace(bearer));
            return (bearer, loginRes.Account!);
        }

        public async Task<(string Sid, long Rid, INetMessage Message)> PostSessionAsync(
            string bearer,
            EHero hero = EHero.Mak,
            EPlayMode mode = EPlayMode.Unranked)
        {
            var cmd = new InitializeRunCommand
            {
                PlayMode = mode,
                SelectedHero = hero,
                GameModeId = Pool.DefaultGameModeId,
                TournamentSessionId = null,
            };
            using var req = new HttpRequestMessage(HttpMethod.Post, "/sessions")
            {
                Content = new ByteArrayContent(MessagePackSerializer.Serialize<INetCommand>(cmd, Codec.Options)),
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");

            using var resp = await Http.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            string sid = resp.Headers.GetValues("sid").First();
            long rid = long.Parse(resp.Headers.GetValues("rid").First());
            _trackedSids.Add(sid);
            byte[] payload = await resp.Content.ReadAsByteArrayAsync();
            return (sid, rid, MessagePackSerializer.Deserialize<INetMessage>(payload, Codec.Options));
        }

        public async Task<(long Rid, INetMessage Message)> PostCommandAsync(
            string bearer,
            string sid,
            long rid,
            INetCommand cmd)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "/commands")
            {
                Content = new ByteArrayContent(MessagePackSerializer.Serialize<INetCommand>(cmd, Codec.Options)),
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            req.Headers.Add("sid", sid);
            req.Headers.Add("rid", rid.ToString());
            req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");

            using var resp = await Http.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            long respRid = long.Parse(resp.Headers.GetValues("rid").First());
            byte[] payload = await resp.Content.ReadAsByteArrayAsync();
            return (respRid, MessagePackSerializer.Deserialize<INetMessage>(payload, Codec.Options));
        }

        public void SimulateServerRestartClearMemoryOnly(string accountId)
        {
            var s = Sessions.GetByAccount(accountId);
            if (s != null)
            {
                Sessions.Remove(s.Sid);
                SessionRegistry.Detach(s.Sid);
                GameServerEndpoints.DetachRidCache(s.Sid);
            }
        }

        public async ValueTask DisposeAsync()
        {
            foreach (string sid in _trackedSids)
            {
                SessionRegistry.Detach(sid);
                GameServerEndpoints.DetachRidCache(sid);
            }
            Http.Dispose();
            try { await App.StopAsync(); } catch { }
            try { await App.DisposeAsync(); } catch { }
            Ghosts.Dispose();
            Db.Dispose();
            try { if (Directory.Exists(TempDir)) Directory.Delete(TempDir, recursive: true); } catch { }
        }
    }

    // =========================================================================
    // 1. 军师 SSE 真事件驱动：无锁 O(1) 版本检测不抢 session.Gate + 即时唤醒推送
    // =========================================================================

    [Fact]
    public async Task AdvisorSse_EventDriven_LockFreeVersion_AndInstantPushOnCommand()
    {
        await using var srv = await ServerHarness.StartAsync();
        var (bearer, acc) = await srv.RegisterAsync("SseEventDrivenHero");
        string accKey = acc.AccountId.ToString("N");

        var (sid, rid, _) = await srv.PostSessionAsync(bearer, EHero.Vanessa);
        var session = srv.Sessions.Get(sid)!;
        var handle = SessionRegistry.Get(sid)!;
        long v1 = handle.Run.StateVersion;
        Assert.True(v1 >= 2);

        // 1) 验证 PeekQuickStateVersionFast 100% 无锁：即使主线程正持有 session.Gate，依然微秒级完成不阻塞！
        await session.Gate.WaitAsync();
        string quickWhileLocked;
        var lockFreeSw = Stopwatch.StartNew();
        try
        {
            quickWhileLocked = srv.Advisor.PeekQuickStateVersionFast(accKey, null);
        }
        finally
        {
            session.Gate.Release();
        }
        lockFreeSw.Stop();
        Assert.Contains($"|s{v1}|", quickWhileLocked);
        Assert.True(lockFreeSw.ElapsedMilliseconds < 200, $"无锁探测不应阻塞等待 session.Gate，实际耗时={lockFreeSw.ElapsedMilliseconds}ms");

        // 2) 建立真实 SSE 连接，读取首帧后立即发送一条真实 /commands，验证在远小于 SsePollInterval (5s) 内毫秒级推送第 2 帧！
        using var sseCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var sseReq = new HttpRequestMessage(HttpMethod.Get, "/api/advisor/events");
        sseReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        using var sseResp = await srv.Http.SendAsync(sseReq, HttpCompletionOption.ResponseHeadersRead, sseCts.Token);
        Assert.Equal(HttpStatusCode.OK, sseResp.StatusCode);

        await using var stream = await sseResp.Content.ReadAsStreamAsync(sseCts.Token);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        var frame1 = await ReadNextSseStateJsonAsync(reader, sseCts.Token);
        Assert.True(frame1["hasActiveRun"]!.GetValue<bool>());
        string fp1 = frame1["fingerprint"]!.GetValue<string>();

        // 选第一张开局技能/遭遇触发真实 /commands 状态变更
        string firstSel = handle.Run.SelectionSet.First();
        var firstEntry = handle.Run.Cards[firstSel];
        INetCommand cmd = firstEntry.Type switch
        {
            ECardType.Skill => new SelectSkillCommand { InstanceId = new BazaarGameShared.Domain.Core.InstanceId(firstSel) },
            ECardType.Item => new SelectItemCommand { InstanceId = new BazaarGameShared.Domain.Core.InstanceId(firstSel) },
            _ => new SelectEncounterCommand { InstanceId = new BazaarGameShared.Domain.Core.InstanceId(firstSel) },
        };

        var pushSw = Stopwatch.StartNew();
        await srv.PostCommandAsync(bearer, sid, rid, cmd);
        long v2 = handle.Run.StateVersion;
        Assert.True(v2 > v1, $"命令成功后 StateVersion 应单调递增：v1={v1}, v2={v2}");

        var frame2 = await ReadNextSseStateJsonAsync(reader, sseCts.Token);
        pushSw.Stop();
        Assert.NotEqual(fp1, frame2["fingerprint"]!.GetValue<string>());
        Assert.True(pushSw.ElapsedMilliseconds < 2500,
            $"真事件驱动 SSE 应在远小于 5s 兜底周期内唤醒推送，实际耗时={pushSw.ElapsedMilliseconds}ms");
        _output.WriteLine($"[AdvisorSSE] LockFreePeek={lockFreeSw.Elapsed.TotalMicroseconds:F1}us, EventDrivenPush={pushSw.ElapsedMilliseconds}ms (v{v1}->v{v2})");
    }

    private static async Task<JsonNode> ReadNextSseStateJsonAsync(StreamReader reader, CancellationToken ct)
    {
        bool inStateEvent = false;
        while (!ct.IsCancellationRequested)
        {
            string? line = await reader.ReadLineAsync(ct);
            if (line == null)
                throw new EndOfStreamException("SSE 流提前结束");
            if (line.StartsWith("event: state", StringComparison.Ordinal))
            {
                inStateEvent = true;
                continue;
            }
            if (inStateEvent && line.StartsWith("data: ", StringComparison.Ordinal))
            {
                return JsonNode.Parse(line["data: ".Length..])!;
            }
        }
        throw new OperationCanceledException(ct);
    }

    // =========================================================================
    // 2. 48,381 镜像池 5 处热路径：冷启实测 + 共享句柄并发读 + 位掩码选人 + 词典索引惰性回收
    // =========================================================================

    [Fact]
    public async Task PvpGhostPool_Real48kColdStart_SharedHandleConcurrency_BitmaskPick_AndKeywordPrune()
    {
        var fx = SharedGameDataFixture.Shared;
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        long memBefore = GC.GetTotalMemory(true);

        var sw = Stopwatch.StartNew();
        using var pool = PvpGhostPool.Load(fx.DataDir);
        sw.Stop();

        long memAfter = GC.GetTotalMemory(true);
        double memDeltaMb = (memAfter - memBefore) / (1024.0 * 1024.0);
        _output.WriteLine($"[PvpGhostPool] RealLoad boards={pool.Count} (diskIndexed={pool.DiskIndexedCount}) coldStartMs={sw.ElapsedMilliseconds}ms memDelta={memDeltaMb:F2}MB");

        Assert.True(pool.Count > 1000, $"真实镜像池应加载大量合法盘面，实际={pool.Count}");

        // 并发测试共享只读 SafeFileHandle + RandomAccess.Read（多线并发读取不同盘面触发 LRU miss）
        var sampleResult = pool.SearchGhosts(new GhostPoolSearchRequest { Day = 5, Page = 1, PageSize = 20 }, fx.Repo);
        Assert.NotEmpty(sampleResult.Items);
        var sampleIds = sampleResult.Items.Select(x => x.BoardId).Where(id => !string.IsNullOrEmpty(id)).ToList();

        var tasks = new List<Task<PvpGhostPool.GhostBoard?>>();
        for (int i = 0; i < 40; i++)
        {
            string bid = sampleIds[i % sampleIds.Count];
            tasks.Add(Task.Run(() => pool.GetGhostById(bid, fx.Repo)));
        }
        var loaded = await Task.WhenAll(tasks);
        Assert.All(loaded, b => Assert.NotNull(b));

        // 验证 PickFromBucket（byte 位掩码 + 零冗余 HashSet）多天数匹配正常
        var rng = new Random(12345);
        for (int day = 1; day <= 10; day++)
        {
            var opp = pool.PickOpponent(day, playerWins: day - 1, playerLosses: 0, rng, fx.Repo, includeCustomRuleGhosts: false, poolPartition: PvpGhostPool.StandardPartition);
            Assert.NotNull(opp);
            Assert.NotEmpty(opp!.Items);
        }

        // 验证零分配 UTF-8 清洗规则等价性（正常行通过、Casual Day 4 丢弃、三重复物品丢弃、空模板丢弃）
        string tmpDir = Path.Combine(Path.GetTempPath(), "bazaar_ghost_utf8_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            string jsonlPath = Path.Combine(tmpDir, "ghost_pool_balanced.jsonl");
            string itemA = fx.Repo.AllItems[0].Id;
            string itemB = fx.Repo.AllItems[1].Id;
            File.WriteAllLines(jsonlPath, new[]
            {
                $$"""{"boardId":"clean_1","day":4,"hero":"Mak","level":4,"healthMax":700,"wins":3,"powerBucket":"Strong","source":"real_bazaar_1","persona":"Normal","items":[{"templateId":"{{itemA}}","width":3},{"templateId":"{{itemB}}","width":3}],"skills":[{"templateId":"sk1"}]}""",
                $$"""{"boardId":"junk_casual_d4","day":4,"hero":"Mak","level":4,"healthMax":700,"wins":3,"powerBucket":"Normal","source":"synthetic_selfplay","persona":"Casual","items":[{"templateId":"{{itemA}}","width":3},{"templateId":"{{itemB}}","width":3}],"skills":[{"templateId":"sk1"}]}""",
                $$"""{"boardId":"junk_triple","day":4,"hero":"Mak","level":4,"healthMax":700,"wins":3,"powerBucket":"Normal","source":"real_bazaar_1","items":[{"templateId":"{{itemA}}","width":2},{"templateId":"{{itemA}}","width":2},{"templateId":"{{itemA}}","width":2}]}""",
                $$"""{"boardId":"junk_empty_tpl","day":4,"hero":"Mak","level":4,"healthMax":700,"wins":3,"powerBucket":"Normal","source":"real_bazaar_1","items":[{"templateId":"   ","width":3},{"templateId":"{{itemB}}","width":3}]}""",
            }, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            using var miniPool = PvpGhostPool.Load(tmpDir);
            Assert.Equal(1, miniPool.Count);
            Assert.NotNull(miniPool.GetGhostById("clean_1"));
            Assert.Null(miniPool.GetGhostById("junk_casual_d4"));
            Assert.Null(miniPool.GetGhostById("junk_triple"));
            Assert.Null(miniPool.GetGhostById("junk_empty_tpl"));

            // 验证关键词索引触发构建 + PruneIdleKeywordIndex 惰性回收释放内存
            _ = miniPool.SearchGhosts(new GhostPoolSearchRequest { Keyword = fx.Repo.AllItems[0].InternalName ?? "a", Page = 1, PageSize = 10 }, fx.Repo);
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (!miniPool.HasKeywordIndexCached && DateTime.UtcNow < deadline)
                await Task.Delay(25);
            Assert.True(miniPool.HasKeywordIndexCached);

            bool pruned = miniPool.PruneIdleKeywordIndex(TimeSpan.Zero);
            Assert.True(pruned);
            Assert.False(miniPool.HasKeywordIndexCached);
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    // =========================================================================
    // 3. SQLite 迁移跳过 + 排行榜索引与混合大小写兼容 + CardPool & /healthz 快照
    // =========================================================================

    [Fact]
    public void PersistenceMigrationSkip_LeaderboardIndexAndMixedCase_CardPoolAndHealthzSnapshots()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "bazaar_sql_perf_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        string dbPath = Path.Combine(tmpDir, "bazaar.db");

        try
        {
            // 1) 首次初始化建表（应用 #1..#10）
            using (var db1 = new Persistence(dbPath))
            {
                var migrations = db1.GetAppliedMigrations();
                Assert.Contains(migrations, m => m.Version == 10 && m.Name == "v10_leaderboard_account_norm_and_indexes");
            }

            // 2) 验证 ApplyMigration 真跳过：保留 version=8，直接往 accounts 写入旧 3XP JSON；重启 Persistence 不应重跑 #8 改写该行！
            string skipTestAccId = Guid.NewGuid().ToString("D");
            string legacyJson = """{"presetId":"PureOfficial","specialModeId":"Standard","startingGold":15,"startingIncome":5,"startingExperience":3,"startingPrestige":20,"startingHealth":300,"monsterLootChooseOne":true}""";
            using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                conn.Open();
                using var ins = conn.CreateCommand();
                ins.CommandText = """
                    INSERT INTO accounts (account_id, username, identity_key, created_at, last_seen, custom_rules_json)
                    VALUES ($id, 'SkipMigUser', 'name:skipmiguser', $now, $now, $json);
                    """;
                ins.Parameters.AddWithValue("$id", skipTestAccId);
                ins.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
                ins.Parameters.AddWithValue("$json", legacyJson);
                ins.ExecuteNonQuery();

                // 同时模拟老库 v9 混合大小写存量 mode_leaderboards + 删除 version=10 模拟升级
                using var del10 = conn.CreateCommand();
                del10.CommandText = "DELETE FROM schema_migrations WHERE version = 10;";
                del10.ExecuteNonQuery();

                using var insLb = conn.CreateCommand();
                insLb.CommandText = """
                    INSERT INTO mode_leaderboards (
                        board_key, season_id, mode_id, account_id, username, hero, run_id,
                        score, primary_metric, secondary_metric, elapsed_seconds,
                        day_reached, victories, defeats, prestige, is_first_attempt,
                        mutators_json, summary_board_json, achieved_at
                    ) VALUES
                        ('endless:all', 2, 'endless_tower', 'Acc_Alpha_Mix', 'Alpha', 'Mak', 'r_a1', 1000, 15, 10, 400, 15, 10, 2, 10, 1, '[]', '{}', '2026-01-01T00:00:01Z'),
                        ('endless:all', 2, 'endless_tower', 'acc_alpha_mix', 'Alpha', 'Mak', 'r_a2', 1500, 20, 12, 500, 20, 12, 2, 12, 1, '[]', '{}', '2026-01-01T00:00:02Z'),
                        ('endless:all', 2, 'endless_tower', 'ACC_BETA_MIX',  'Beta',  'Vanessa', 'r_b1', 1200, 18, 11, 350, 18, 11, 1, 14, 1, '[]', '{}', '2026-01-01T00:00:03Z'),
                        ('endless:all', 2, 'endless_tower', 'ACC_GAMMA_MIX', 'Gamma', 'Mak', 'r_g1', 1200, 18, 11, 300, 18, 11, 1, 14, 1, '[]', '{}', '2026-01-01T00:00:04Z');
                    """;
                insLb.ExecuteNonQuery();
            }

            // 重启 Persistence：#8 被跳过，#10 执行并规范化存量混合大小写 account_id
            using (var db2 = new Persistence(dbPath))
            {
                using (var conn = new SqliteConnection($"Data Source={dbPath}"))
                {
                    conn.Open();
                    using var sel = conn.CreateCommand();
                    sel.CommandText = "SELECT custom_rules_json FROM accounts WHERE account_id = $id;";
                    sel.Parameters.AddWithValue("$id", skipTestAccId);
                    string actualJson = Convert.ToString(sel.ExecuteScalar())!;
                    Assert.Equal(legacyJson, actualJson); // #8 已应用，启动真正跳过未全表扫改写！

                    // 验证 EXPLAIN QUERY PLAN 使用排行榜索引而非全表扫描
                    using var plan = conn.CreateCommand();
                    plan.CommandText = """
                        EXPLAIN QUERY PLAN
                        SELECT id FROM mode_leaderboards
                        WHERE board_key = 'endless:all' AND account_id = 'acc_alpha_mix' COLLATE NOCASE
                        ORDER BY score DESC, primary_metric DESC, secondary_metric DESC, elapsed_seconds ASC, achieved_at ASC, id ASC
                        LIMIT 1;
                        """;
                    var planLines = new List<string>();
                    using (var r = plan.ExecuteReader())
                    {
                        while (r.Read()) planLines.Add(r.GetString(3));
                    }
                    string fullPlan = string.Join(" | ", planLines);
                    _output.WriteLine("[LeaderboardPlan] " + fullPlan);
                    Assert.Contains("idx_lb_board_account_rank", fullPlan);
                }

                // 验证去重榜单与个人最优名次 100% 一致（Alpha=1500#1, Gamma=1200/300s#2, Beta=1200/350s#3）
                var (items, total) = db2.QueryLeaderboard("endless:all", page: 1, limit: 20);
                Assert.Equal(3, total);
                Assert.Equal(new[] { "acc_alpha_mix", "acc_gamma_mix", "acc_beta_mix" }, items.Select(x => x.AccountId).ToArray());

                var (bestAlpha, rankAlpha) = db2.QueryAccountLeaderboardBest("endless:all", "ACC_ALPHA_MIX");
                var (bestGamma, rankGamma) = db2.QueryAccountLeaderboardBest("endless:all", "acc_gamma_mix");
                var (bestBeta, rankBeta) = db2.QueryAccountLeaderboardBest("endless:all", "Acc_Beta_Mix");
                Assert.NotNull(bestAlpha);
                Assert.Equal(1, rankAlpha);
                Assert.Equal(1500, bestAlpha!.Score);
                Assert.Equal(2, rankGamma);
                Assert.Equal(3, rankBeta);

                // 按英雄筛选（Mak 仅 Alpha#1, Gamma#2）
                var (makItems, makTotal) = db2.QueryLeaderboard("endless:all", heroFilter: "mak", page: 1, limit: 20);
                Assert.Equal(2, makTotal);
                Assert.Equal(new[] { "acc_alpha_mix", "acc_gamma_mix" }, makItems.Select(x => x.AccountId).ToArray());
                var (_, makGammaRank) = db2.QueryAccountLeaderboardBest("endless:all", "ACC_GAMMA_MIX", heroFilter: "MAK");
                Assert.Equal(2, makGammaRank);
            }

            // 3) 验证 CardPool 不可变快照缓存与 /healthz 快照构建器
            var fx = SharedGameDataFixture.Shared;
            var pool = fx.CreateIsolatedCardPool();
            var snap1 = pool.ShopItemsSnapshot("Mak");
            var snap2 = pool.ShopItemsSnapshot("Mak");
            Assert.Same(snap1, snap2);
            Assert.NotEmpty(snap1);

            var mutableCopy = pool.ShopItems("Mak");
            int origCount = snap1.Count;
            mutableCopy.Clear();
            Assert.Equal(origCount, pool.ShopItemsSnapshot("Mak").Count); // 外部修改 List 绝不污染快照

            var sk1 = pool.SkillsSnapshot("Vanessa");
            var sk2 = pool.SkillsSnapshot("Vanessa");
            Assert.Same(sk1, sk2);

            var healthSnap = BazaarServerRuntimeDiagnostics.BuildHealthzStaticSnapshot(fx.Repo, "hash_v1", 123456L);
            Assert.Equal(fx.Repo.CardsById.Count, healthSnap.TotalTemplates);
            Assert.Equal(123456L, healthSnap.GameDataDbBytes);
            Assert.True(healthSnap.Hero8Items >= 0);
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    // =========================================================================
    // 4. Bug 2 全链路防呆测试：
    //    PvE 胜利即时落盘 → 连续三次崩溃重连战利品非空 → 空 Loot 自愈 →
    //    进商店即时落盘与崩溃重连货架非空 → 空商店自愈 → 10 胜结算重连防护
    // =========================================================================

    [Fact]
    public async Task Bug2_VictoryCrashMultiReconnect_LootNonEmpty_ShopNonEmpty_AndTenWinReconnect()
    {
        await using var srv = await ServerHarness.StartAsync();
        var (bearer, acc) = await srv.RegisterAsync("Bug2MakHero");
        string accKey = acc.AccountId.ToString("N");

        var (sid, rid, _) = await srv.PostSessionAsync(bearer, EHero.Mak);
        var handle = SessionRegistry.Get(sid)!;
        var run = handle.Run;

        // 准备玩家一把强力武器并布置一个真实 Day 3 野怪遭遇，确保 PvE 必胜进入 ERunState.Loot
        var strongWeapon = srv.Repo.AllItems.First(c =>
            c.CardSize == CardSize.Medium &&
            c.Tiers != null &&
            c.Tiers.TryGetValue("Diamond", out var diamondTier) &&
            diamondTier?.Attributes != null &&
            diamondTier.Attributes.TryGetValue("DamageAmount", out double dmg) && dmg >= 30);
        var combatEncTpl = srv.Pool.OfTypeSnapshot("CombatEncounter").First(ce =>
            !string.IsNullOrWhiteSpace(ce.MonsterTemplateId)
            && srv.MonsterStore.SnapshotList().Any(m => string.Equals(m.Id, ce.MonsterTemplateId, StringComparison.OrdinalIgnoreCase)));

        var session = srv.Sessions.Get(sid)!;
        await session.Gate.WaitAsync();
        try
        {
            run.Day = 3;
            run.Hour = 3;
            run.State = ERunState.Choice;
            run.StartSelectionDone = true;
            run.UnlockedSlots = 0b11_1111_1111;
            run.SetBasePlayerAttribute(EPlayerAttributeType.HealthMax, 2500);
            run.SetBasePlayerAttribute(EPlayerAttributeType.Health, 2500);
            run.SetBasePlayerAttribute(EPlayerAttributeType.Gold, 50);

            // 放两张强力钻石武器确保碾压获胜
            var ci1 = new CardInstance(strongWeapon, CardTier.Diamond, null, "itm_mak_win_1");
            ci1.PermanentAdd["DamageAmount"] = 800;
            run.HandGrid.TryPlaceOrShift(ci1, 0);
            run.Cards[ci1.InstanceId] = new RunState.CardEntry
            {
                InstanceId = ci1.InstanceId,
                TemplateId = Guid.Parse(strongWeapon.Id),
                Type = ECardType.Item,
                Size = ECardSize.Medium,
                Tier = ETier.Diamond,
                Owner = ECombatantId.Player,
                Section = EInventorySection.Hand,
                Socket = EContainerSocketId.Socket_0,
                State = ECardState.Alive,
                CoreCard = ci1,
            };

            // 清空货架并放入目标 PvE 野怪遭遇卡
            run.SelectionSet.Clear();
            foreach (var oldId in run.Cards.Values.Where(c => c.Owner == null).Select(c => c.InstanceId).ToList())
                run.Cards.Remove(oldId);

            run.Cards["enc_pve_d3"] = new RunState.CardEntry
            {
                InstanceId = "enc_pve_d3",
                TemplateId = Guid.Parse(combatEncTpl.Id),
                Type = ECardType.CombatEncounter,
                Size = ECardSize.Medium,
                Tier = ETier.Bronze,
                Owner = null,
                State = ECardState.Alive,
            };
            run.SelectionSet.Add("enc_pve_d3");
        }
        finally
        {
            session.Gate.Release();
        }

        // 1) 发送 SelectEncounterCommand 触发 PvE 战斗并获胜进入 Loot
        var (ridAfterCombat, combatReply) = await srv.PostCommandAsync(
            bearer, sid, rid, new SelectEncounterCommand { InstanceId = new BazaarGameShared.Domain.Core.InstanceId("enc_pve_d3") });
        Assert.IsType<NetMessageAggregate>(combatReply);
        Assert.Equal(ERunState.Loot, handle.Run.State);
        Assert.NotEmpty(handle.Run.SelectionSet);
        int expectedLootCount = handle.Run.SelectionSet.Count;

        // 2) 零等待立刻校验 SQLite：战斗结算已同步即时落盘（消除 120ms 防抖崩溃丢档窗口！）
        var savedLootRow = srv.Db.LoadLatestActiveRun(acc.AccountId);
        Assert.NotNull(savedLootRow);
        Assert.Equal(ERunState.Loot, savedLootRow!.State);
        Assert.True(RunSnapshotSerializer.TryDeserialize(savedLootRow.Snapshot, srv.Repo, out var dbLootRun, out _));
        Assert.NotNull(dbLootRun);
        Assert.Equal(expectedLootCount, dbLootRun!.SelectionSet.Count);

        // 3) 模拟第 1 次胜利瞬间崩溃重连（内存仍在）→ 验证 StateSync / GameSim / CardDealt 三方战利品全非空一致，
        //    且验证 #84 LootState Resume 契约：服务端权威牌库保留怪物 ActiveEncounterCard，首包 GameStateSync.Cards 排除该卡使客户端原生触发 EncounterPlacedEvent
        var (sid2, rid2, resume1Msg) = await srv.PostSessionAsync(bearer, EHero.Mak);
        AssertResumeShelfNonEmpty(resume1Msg, ERunState.Loot, minShelfCards: 1);
        var lootResumeAgg = Assert.IsType<NetMessageAggregate>(resume1Msg);
        var lootResumeSync = lootResumeAgg.Messages.OfType<NetMessageGameStateSync>().Single().Data;
        var lootResumeSim = lootResumeAgg.Messages.OfType<NetMessageGameSim>().Single().Data;
        var lootHandle2 = SessionRegistry.Get(sid2)!;
        Assert.False(string.IsNullOrEmpty(lootHandle2.Run.ActiveEncounterCardInstanceId));
        Assert.True(lootHandle2.Run.Cards.ContainsKey(lootHandle2.Run.ActiveEncounterCardInstanceId!));
        Assert.DoesNotContain(lootResumeSync.Cards, c => c.InstanceId == lootHandle2.Run.ActiveEncounterCardInstanceId);
        Assert.Contains(lootResumeSim.Events, e =>
            e is GameSimEventStateTransitioned st &&
            st.ToState == ERunState.Loot &&
            Guid.TryParse(st.CurrentEncounterId, out _));

        // 4) 模拟第 2 次崩溃重连（连带内存重启，从 SQLite 冷恢复！）→ 战利品依然完整非空
        srv.SimulateServerRestartClearMemoryOnly(accKey);
        var (sid3, rid3, resume2Msg) = await srv.PostSessionAsync(bearer, EHero.Mak);
        AssertResumeShelfNonEmpty(resume2Msg, ERunState.Loot, minShelfCards: 1);

        // 5) 模拟第 3 次崩溃前快照出现悬空 SelectionSet / 空 Loot 货架 → 验证服务端自愈重建出非空战利品！
        var handle3 = SessionRegistry.Get(sid3)!;
        var run3 = handle3.Run;
        var s3 = srv.Sessions.Get(sid3)!;
        await s3.Gate.WaitAsync();
        try
        {
            foreach (string id in run3.SelectionSet.ToList())
                run3.Cards.Remove(id);
            run3.SelectionSet.Clear();
            run3.SelectionSet.Add("dangling_ghost_loot_id");
            srv.Db.SaveRunSnapshot(run3, accKey, RunSnapshotSerializer.Serialize(run3, startSelectionDone: true));
        }
        finally
        {
            s3.Gate.Release();
        }
        srv.SimulateServerRestartClearMemoryOnly(accKey);
        var (sid4, rid4, healedLootMsg) = await srv.PostSessionAsync(bearer, EHero.Mak);
        AssertResumeShelfNonEmpty(healedLootMsg, ERunState.Loot, minShelfCards: 1);

        // 6) 退出 Loot 进真实商人商店（ERunState.Encounter）→ 验证立即落盘 + 崩溃重启重连商店货架非空！
        var (ridAfterExit, _) = await srv.PostCommandAsync(bearer, sid4, rid4, new ExitCurrentStateCommand());
        var handle4 = SessionRegistry.Get(sid4)!;
        var merchantTpl = srv.Pool.OfTypeSnapshot("EventEncounter").First(e =>
            e.SelectionContext != null &&
            (e.SelectionContext.Rules?.CanExit ?? true) &&
            srv.Pool.IsPlayerSpawnable(e, allowGuidOnly: false));

        var s4 = srv.Sessions.Get(sid4)!;
        await s4.Gate.WaitAsync();
        try
        {
            handle4.Run.State = ERunState.Choice;
            handle4.Run.SelectionSet.Clear();
            foreach (var oldId in handle4.Run.Cards.Values.Where(c => c.Owner == null).Select(c => c.InstanceId).ToList())
                handle4.Run.Cards.Remove(oldId);
            handle4.Run.Cards["enc_shop_1"] = new RunState.CardEntry
            {
                InstanceId = "enc_shop_1",
                TemplateId = Guid.Parse(merchantTpl.Id),
                Type = ECardType.EventEncounter,
                Size = ECardSize.Medium,
                Tier = ETier.Bronze,
                Owner = null,
                State = ECardState.Alive,
            };
            handle4.Run.SelectionSet.Add("enc_shop_1");
        }
        finally
        {
            s4.Gate.Release();
        }

        var (ridInShop, _) = await srv.PostCommandAsync(
            bearer, sid4, ridAfterExit, new SelectEncounterCommand { InstanceId = new BazaarGameShared.Domain.Core.InstanceId("enc_shop_1") });
        Assert.Equal(ERunState.Encounter, handle4.Run.State);
        Assert.NotEmpty(handle4.Run.SelectionSet);

        // 零等待查 DB：进入商店已即时落盘
        var savedShopRow = srv.Db.LoadLatestActiveRun(acc.AccountId);
        Assert.NotNull(savedShopRow);
        Assert.Equal(ERunState.Encounter, savedShopRow!.State);

        // 模拟商店内进程重启崩溃重连 → 商店货架完整非空
        srv.SimulateServerRestartClearMemoryOnly(accKey);
        var (sid5, _, shopResumeMsg) = await srv.PostSessionAsync(bearer, EHero.Mak);
        AssertResumeShelfNonEmpty(shopResumeMsg, ERunState.Encounter, minShelfCards: 1);

        // 模拟空商店悬空快照自愈（未选购却货架全空）→ 服务端自动重建商店货架
        var handle5 = SessionRegistry.Get(sid5)!;
        var s5 = srv.Sessions.Get(sid5)!;
        await s5.Gate.WaitAsync();
        try
        {
            foreach (string id in handle5.Run.SelectionSet.ToList())
                handle5.Run.Cards.Remove(id);
            handle5.Run.SelectionSet.Clear();
            handle5.Run.SelectionSet.Add("dangling_shop_item");
            handle5.Run.SelectionsMadeInCurrentContext = 0;
            srv.Db.SaveRunSnapshot(handle5.Run, accKey, RunSnapshotSerializer.Serialize(handle5.Run, startSelectionDone: true));
        }
        finally
        {
            s5.Gate.Release();
        }
        srv.SimulateServerRestartClearMemoryOnly(accKey);
        var (sid6, _, healedShopMsg) = await srv.PostSessionAsync(bearer, EHero.Mak);
        AssertResumeShelfNonEmpty(healedShopMsg, ERunState.Encounter, minShelfCards: 1);

        // 7) 10 胜结算与重连防护：中断 PvP 战斗重连直达 10 胜终局 → 下发 RunCompleted 且标记 DB 已终结，不复活死局！
        var handle6 = SessionRegistry.Get(sid6)!;
        var s6 = srv.Sessions.Get(sid6)!;
        await s6.Gate.WaitAsync();
        try
        {
            handle6.Run.Day = 10;
            handle6.Run.Hour = 6;
            handle6.Run.Victories = 10;
            handle6.Run.State = ERunState.PVPCombat;
            srv.Db.SaveRunSnapshot(handle6.Run, accKey, RunSnapshotSerializer.Serialize(handle6.Run, startSelectionDone: true));
        }
        finally
        {
            s6.Gate.Release();
        }
        srv.SimulateServerRestartClearMemoryOnly(accKey);
        var (_, _, tenWinResumeMsg) = await srv.PostSessionAsync(bearer, EHero.Mak);
        var tenWinAgg = Assert.IsType<NetMessageAggregate>(tenWinResumeMsg);
        var tenWinSim = tenWinAgg.Messages.OfType<NetMessageGameSim>().Single().Data;
        Assert.Equal(ERunState.EndRunVictory, tenWinSim.CurrentState!.StateName);
        Assert.Contains(tenWinSim.Events, e => e is GameSimEventRunCompleted);

        // 再次查询 /runs/active/summary 必须返回 HasActiveRun = false，严禁复活已 10 胜完结的对局
        using var summaryReq = new HttpRequestMessage(HttpMethod.Get, "/runs/active/summary");
        summaryReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        using var summaryResp = await srv.Http.SendAsync(summaryReq);
        Assert.Equal(HttpStatusCode.OK, summaryResp.StatusCode);
        var summaryJson = JsonNode.Parse(await summaryResp.Content.ReadAsStringAsync())!;
        Assert.False(summaryJson["HasActiveRun"]!.GetValue<bool>());
    }

    private static void AssertResumeShelfNonEmpty(INetMessage msg, ERunState expectedState, int minShelfCards)
    {
        var agg = Assert.IsType<NetMessageAggregate>(msg);
        Assert.Contains(agg.Messages, m => m is NetMessageRunInitialized);
        var sync = agg.Messages.OfType<NetMessageGameStateSync>().Single().Data;
        var sim = agg.Messages.OfType<NetMessageGameSim>().Single().Data;

        Assert.Equal(expectedState, sync.CurrentState!.StateName);
        Assert.Equal(expectedState, sim.CurrentState!.StateName);

        var syncSel = sync.CurrentState.SelectionSet ?? new List<string>();
        var simSel = sim.CurrentState.SelectionSet ?? new List<string>();
        var dealtEvents = sim.Events.OfType<GameSimEventCardDealt>().ToList();

        Assert.True(syncSel.Count >= minShelfCards, $"StateSync.SelectionSet 不应为空（状态={expectedState}）");
        Assert.Equal(syncSel.Count, simSel.Count);
        Assert.Equal(syncSel.Count, dealtEvents.Count);

        var syncCardIds = sync.Cards.Select(c => c.InstanceId).ToHashSet(StringComparer.Ordinal);
        foreach (string selId in syncSel)
        {
            Assert.Contains(selId, syncCardIds);
            Assert.True(sim.Cards.ContainsKey(selId), $"GameSim.Cards 缺少货架卡 {selId}");
            Assert.Contains(dealtEvents, ev => ev.InstanceId == selId);
        }
    }

    // =========================================================================
    // 5. 轻量诊断系统：bundle 汇总脱敏 + report 脱敏/256KB/限流/200 份轮转
    // =========================================================================

    [Fact]
    public async Task DiagnosticsEndpoints_Bundle_Report_Redaction_SizeLimit_RateLimit_AndRotation()
    {
        DiagnosticsEndpoints.ClearRateBucketsForTesting();
        await using var srv = await ServerHarness.StartAsync();
        var (bearer, _) = await srv.RegisterAsync("DiagHero");
        await srv.PostSessionAsync(bearer, EHero.Vanessa);

        // 触发一条 401 错误以写入环形缓冲（同时验证错误记录不泄露任何令牌）
        using (var unauthResp = await srv.Http.GetAsync("/api/advisor/state"))
            Assert.Equal(HttpStatusCode.Unauthorized, unauthResp.StatusCode);

        // 1) GET /api/diagnostics/bundle
        using (var req = new HttpRequestMessage(HttpMethod.Get, "/api/diagnostics/bundle"))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            using var resp = await srv.Http.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            string body = await resp.Content.ReadAsStringAsync();
            Assert.DoesNotContain(bearer, body, StringComparison.OrdinalIgnoreCase);

            var json = JsonNode.Parse(body)!;
            Assert.True(json["ok"]!.GetValue<bool>());
            Assert.False(string.IsNullOrWhiteSpace(json["server"]!["serverVersion"]!.GetValue<string>()));
            Assert.NotEmpty(json["recentErrors"]!.AsArray());
            var activeRun = json["activeRun"]!;
            Assert.NotNull(activeRun);
            Assert.Equal("Vanessa", activeRun["hero"]!.GetValue<string>());
            Assert.True(activeRun["selectionSetCount"]!.GetValue<int>() > 0);
        }

        // 2) POST /api/diagnostics/report 自动脱敏（含嵌套 password/token 与 Bearer 文本）
        using (var req = new HttpRequestMessage(HttpMethod.Post, "/api/diagnostics/report")
        {
            Content = JsonContent.Create(new
            {
                client = "android",
                appVersion = "15.9.1",
                device = "ARM64-Test",
                generatedAtUtc = DateTime.UtcNow.ToString("O"),
                password = "SuperSecretPassword999",
                accessToken = "tok_secret_abcdef",
                bundleText = "Log line: Authorization: Bearer eyJhbGciOiJIUzI1NiJ9.secretpayload and pln_1234567890abcdef",
            }),
        })
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            using var resp = await srv.Http.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var json = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!;
            Assert.True(json["ok"]!.GetValue<bool>());
            string reportId = json["reportId"]!.GetValue<string>();

            string savedPath = Path.Combine(srv.StateDir, "diagnostics", "diag_" + reportId + ".json");
            Assert.True(File.Exists(savedPath));
            Assert.Matches(@"^\d{8}-\d{6}-[0-9a-f]{6}$", reportId);
            string savedText = await File.ReadAllTextAsync(savedPath);
            Assert.DoesNotContain("SuperSecretPassword999", savedText);
            Assert.DoesNotContain("tok_secret_abcdef", savedText);
            Assert.DoesNotContain("eyJhbGciOiJIUzI1NiJ9.secretpayload", savedText);
            Assert.DoesNotContain("pln_1234567890abcdef", savedText);
            Assert.Contains("[REDACTED]", savedText);
        }

        // 2b) 匿名免登录上报（无 Authorization 头，适配单机/离线玩家直接发往远端云服）
        using (var anonResp = await srv.Http.PostAsJsonAsync("/api/diagnostics/report", new
        {
            client = "android_offline",
            appVersion = "15.9.1",
            bundleText = "anonymous crash report without bearer",
        }))
        {
            Assert.Equal(HttpStatusCode.OK, anonResp.StatusCode);
            var anonJson = JsonNode.Parse(await anonResp.Content.ReadAsStringAsync())!;
            Assert.True(anonJson["ok"]!.GetValue<bool>());
            string anonReportId = anonJson["reportId"]!.GetValue<string>();
            Assert.Matches(@"^\d{8}-\d{6}-[0-9a-f]{6}$", anonReportId);
            Assert.True(File.Exists(Path.Combine(srv.StateDir, "diagnostics", "diag_" + anonReportId + ".json")));
        }

        // 3) 超 256 KB 返 413 Payload Too Large
        string oversized = new string('x', DiagnosticsEndpoints.MaxReportBodyBytes + 1024);
        using (var req = new HttpRequestMessage(HttpMethod.Post, "/api/diagnostics/report")
        {
            Content = new StringContent(oversized, Encoding.UTF8, "text/plain"),
        })
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            using var resp = await srv.Http.SendAsync(req);
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, resp.StatusCode);
        }

        // 4) 超过每分钟 5 次限流返 429 Too Many Requests（前面已消费 2 次，再发 3 次成功 + 第 6 次 429）
        for (int i = 0; i < 3; i++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "/api/diagnostics/report")
            {
                Content = JsonContent.Create(new { client = "pc", seq = i }),
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            using var resp = await srv.Http.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }
        using (var limitedReq = new HttpRequestMessage(HttpMethod.Post, "/api/diagnostics/report")
        {
            Content = JsonContent.Create(new { client = "pc", seq = 99 }),
        })
        {
            limitedReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            using var limitedResp = await srv.Http.SendAsync(limitedReq);
            Assert.Equal(HttpStatusCode.TooManyRequests, limitedResp.StatusCode);
        }

        // 5) 轮转保留严格上限验证
        string rotDir = Path.Combine(srv.TempDir, "rot_diag");
        for (int i = 1; i <= 5; i++)
        {
            int kept = DiagnosticsEndpoints.SaveReportWithRotation(
                rotDir,
                $"diag_20261208_00000{i}_000_aaaa000{i}",
                Encoding.UTF8.GetBytes("{}"),
                maxRetained: 3);
            Assert.True(kept <= 3);
        }
        var keptFiles = Directory.GetFiles(rotDir, "diag_*.json").OrderBy(x => x, StringComparer.Ordinal).Select(Path.GetFileName).ToArray();
        Assert.Equal(3, keptFiles.Length);
        Assert.Contains("diag_20261208_000003_000_aaaa0003.json", keptFiles);
        Assert.Contains("diag_20261208_000005_000_aaaa0005.json", keptFiles);
        Assert.DoesNotContain("diag_20261208_000001_000_aaaa0001.json", keptFiles);
    }

    // =========================================================================
    // 6. T2-2 长跑 SQLite 存储维护（终结局旧快照置空 + run_daily_reports 裁剪 + 无阻塞 WAL checkpoint）
    // =========================================================================

    [Fact]
    public void StorageMaintenance_TrimsOldEndedRunSnapshots_PrunesDailyReports_PreservesActiveRuns_AndRunsPassiveWalCheckpoint()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "bazaar_t22_maint_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        string dbPath = Path.Combine(tmpDir, "bazaar.db");

        try
        {
            using var db = new Persistence(dbPath);
            DateTime now = new(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);
            string accId = Guid.NewGuid().ToString("D");
            string bigSnap = "{\"Version\":2,\"Padding\":\"" + new string('A', 4096) + "\"}";

            // 构造：1 局进行中旧局（绝不可触碰）+ 1 局超 7 天终结局 + 4 局 7 天内终结局 + 1 条过期孤儿复盘 + 1 条宽限期内孤儿复盘
            using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
            {
                conn.Open();
                static void InsertRun(SqliteConnection c, string runId, string accountId, int state, int isEnded, string savedAt, string snapshot)
                {
                    using var cmd = c.CreateCommand();
                    cmd.CommandText = """
                        INSERT INTO runs (
                            run_id, account_id, hero, play_mode, game_mode_id,
                            day, hour, victories, defeats, prestige, gold, income,
                            state, saved_at, snapshot, is_ended, ended_reason, career_recorded, started_at, is_custom_rule
                        ) VALUES (
                            $rid, $aid, 1, 0, 'standard',
                            10, 6, 10, 0, 20, 30, 5,
                            $st, $at, $snap, $ended, $reason, 1, $at, 0
                        );
                        """;
                    cmd.Parameters.AddWithValue("$rid", runId);
                    cmd.Parameters.AddWithValue("$aid", accountId);
                    cmd.Parameters.AddWithValue("$st", state);
                    cmd.Parameters.AddWithValue("$at", savedAt);
                    cmd.Parameters.AddWithValue("$snap", snapshot);
                    cmd.Parameters.AddWithValue("$ended", isEnded);
                    cmd.Parameters.AddWithValue("$reason", isEnded == 1 ? "victory" : "");
                    cmd.ExecuteNonQuery();
                }

                static void InsertDailyReport(SqliteConnection c, string runId, int day, string recordedAt)
                {
                    using var cmd = c.CreateCommand();
                    cmd.CommandText = """
                        INSERT INTO run_daily_reports (run_id, day, combat_type, summary_json, recorded_at)
                        VALUES ($rid, $day, 'PVP', '{"win":true}', $at);
                        """;
                    cmd.Parameters.AddWithValue("$rid", runId);
                    cmd.Parameters.AddWithValue("$day", day);
                    cmd.Parameters.AddWithValue("$at", recordedAt);
                    cmd.ExecuteNonQuery();
                }

                // 1) 进行中对局（即便 saved_at 距今 20 天，也绝不可置空 snapshot 或删 run_daily_reports）
                InsertRun(conn, "run_active_old", accId, (int)ERunState.Encounter, 0, now.AddDays(-20).ToString("O"), bigSnap);
                InsertDailyReport(conn, "run_active_old", 1, now.AddDays(-20).ToString("O"));

                // 2) 已终结超 35 天对局：snapshot 与 daily_reports 都应被清理，但 runs 基础元数据行必须保留
                InsertRun(conn, "run_ended_35d", accId, (int)ERunState.EndRunVictory, 1, now.AddDays(-35).ToString("O"), bigSnap);
                InsertDailyReport(conn, "run_ended_35d", 10, now.AddDays(-35).ToString("O"));

                // 3) 已终结 10 天前对局（超过 7 天快照保留期，但在 30 天复盘保留期内）
                InsertRun(conn, "run_ended_10d", accId, (int)ERunState.EndRunDefeat, 1, now.AddDays(-10).ToString("O"), bigSnap);
                InsertDailyReport(conn, "run_ended_10d", 8, now.AddDays(-10).ToString("O"));

                // 4) 7 天内 4 局已终结对局（测试单账号保留上限 maxRetainedEndedRunSnapshotsPerAccount=2 与 maxRetainedDailyReportRunsPerAccount=2）
                InsertRun(conn, "run_recent_1", accId, (int)ERunState.EndRunVictory, 1, now.AddHours(-40).ToString("O"), bigSnap);
                InsertDailyReport(conn, "run_recent_1", 10, now.AddHours(-40).ToString("O"));

                InsertRun(conn, "run_recent_2", accId, (int)ERunState.EndRunVictory, 1, now.AddHours(-30).ToString("O"), bigSnap);
                InsertDailyReport(conn, "run_recent_2", 10, now.AddHours(-30).ToString("O"));

                InsertRun(conn, "run_recent_3", accId, (int)ERunState.EndRunVictory, 1, now.AddHours(-20).ToString("O"), bigSnap);
                InsertDailyReport(conn, "run_recent_3", 10, now.AddHours(-20).ToString("O"));

                InsertRun(conn, "run_recent_4", accId, (int)ERunState.EndRunVictory, 1, now.AddHours(-10).ToString("O"), bigSnap);
                InsertDailyReport(conn, "run_recent_4", 10, now.AddHours(-10).ToString("O"));

                // 5) 孤儿复盘行：1 条早于 5 分钟宽限期（应删除），1 条在宽限期内（应保留防竞态）
                InsertDailyReport(conn, "run_orphan_old", 1, now.AddMinutes(-20).ToString("O"));
                InsertDailyReport(conn, "run_orphan_fresh", 1, now.AddMinutes(-1).ToString("O"));
            }

            var report1 = db.RunStorageMaintenance(
                nowUtc: now,
                endedRunSnapshotRetentionDays: 7,
                maxRetainedEndedRunSnapshotsPerAccount: 2,
                dailyReportRetentionDays: 30,
                maxRetainedDailyReportRunsPerAccount: 2,
                runPassiveWalCheckpoint: true);

            _output.WriteLine($"[T2-2] TrimmedSnapshots={report1.TrimmedEndedRunSnapshots}, DeletedReports={report1.DeletedOldDailyReports}, WalCk={report1.WalCheckpointExecuted}({report1.WalCheckpointCheckpointedPages}/{report1.WalCheckpointLogPages})");

            // 应置空 4 局快照：run_ended_35d、run_ended_10d（超 7 天）+ run_recent_1、run_recent_2（超单账号上限 2）
            Assert.Equal(4, report1.TrimmedEndedRunSnapshots);
            // 应删 5 条复盘：run_ended_35d（超 30 天）+ run_orphan_old（过期孤儿）+ run_ended_10d、run_recent_1、run_recent_2（超单账号上限 2）
            Assert.Equal(5, report1.DeletedOldDailyReports);
            Assert.True(report1.WalCheckpointExecuted);

            // 校验数据库真实行状态
            using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
            {
                conn.Open();
                static string? ReadSnap(SqliteConnection c, string rid)
                {
                    using var cmd = c.CreateCommand();
                    cmd.CommandText = "SELECT snapshot FROM runs WHERE run_id = $rid;";
                    cmd.Parameters.AddWithValue("$rid", rid);
                    object? val = cmd.ExecuteScalar();
                    return val is DBNull or null ? null : Convert.ToString(val);
                }

                static int CountReports(SqliteConnection c, string rid)
                {
                    using var cmd = c.CreateCommand();
                    cmd.CommandText = "SELECT COUNT(*) FROM run_daily_reports WHERE run_id = $rid;";
                    cmd.Parameters.AddWithValue("$rid", rid);
                    return Convert.ToInt32(cmd.ExecuteScalar());
                }

                static int CountRunRow(SqliteConnection c, string rid)
                {
                    using var cmd = c.CreateCommand();
                    cmd.CommandText = "SELECT COUNT(*) FROM runs WHERE run_id = $rid;";
                    cmd.Parameters.AddWithValue("$rid", rid);
                    return Convert.ToInt32(cmd.ExecuteScalar());
                }

                // 进行中对局 100% 完好
                Assert.Equal(bigSnap, ReadSnap(conn, "run_active_old"));
                Assert.Equal(1, CountReports(conn, "run_active_old"));

                // 最新 2 局终结局完整保留快照与复盘
                Assert.Equal(bigSnap, ReadSnap(conn, "run_recent_4"));
                Assert.Equal(bigSnap, ReadSnap(conn, "run_recent_3"));
                Assert.Equal(1, CountReports(conn, "run_recent_4"));
                Assert.Equal(1, CountReports(conn, "run_recent_3"));

                // 被置空快照的旧终结局：snapshot 变 NULL，但元数据行完整保留
                foreach (string trimmedId in new[] { "run_ended_35d", "run_ended_10d", "run_recent_1", "run_recent_2" })
                {
                    Assert.Equal(1, CountRunRow(conn, trimmedId));
                    Assert.Null(ReadSnap(conn, trimmedId));
                    Assert.Equal(0, CountReports(conn, trimmedId));
                }

                // 过期孤儿已删，宽限期内孤儿保留
                Assert.Equal(0, CountReports(conn, "run_orphan_old"));
                Assert.Equal(1, CountReports(conn, "run_orphan_fresh"));
            }

            // 历史复盘列表接口仍可读出全部 7 条 runs 基础元数据（零回归）
            var summaryRows = db.ListAccountRunsForReports(accId, limit: 20);
            Assert.Equal(7, summaryRows.Count);

            // 独立无阻塞 WAL checkpoint 与第二次维护幂等性校验
            var ckOnly = db.TryPassiveWalCheckpoint();
            Assert.True(ckOnly.Executed);

            var report2 = db.RunStorageMaintenance(
                nowUtc: now,
                endedRunSnapshotRetentionDays: 7,
                maxRetainedEndedRunSnapshotsPerAccount: 2,
                dailyReportRetentionDays: 30,
                maxRetainedDailyReportRunsPerAccount: 2,
                runPassiveWalCheckpoint: true);
            Assert.Equal(0, report2.TrimmedEndedRunSnapshots);
            Assert.Equal(0, report2.DeletedOldDailyReports);
            Assert.True(report2.WalCheckpointExecuted);
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    // =========================================================================
    // 7. #138 非阻塞后台战斗引擎 JIT 预热：纯内存 1v1 模拟 + 帧转换 + MessagePack 编解码零副作用
    // =========================================================================

    [Fact]
    public void CombatJitWarmup_ExecutesCleanlyWithoutSideEffects_AndProducesValidShortCombatSim()
    {
        var repo = SharedGameDataFixture.Shared.Repo;
        int cardsCountBefore = repo.CardsById.Count;
        int activeSessionsBefore = SessionRegistry.ActiveCount;

        // 1) 取消令牌预置时应安全跳过且不抛异常
        using (var cts = new CancellationTokenSource())
        {
            cts.Cancel();
            var skipped = CombatJitWarmup.RunWarmup(repo, cts.Token);
            Assert.True(skipped.Skipped);
            Assert.False(skipped.Success);
        }

        // 2) 首次执行应成功跑通 CombatSimulator + CombatSimConverter + Codec.WriteMessage(NetMessageCombatSim)
        var first = CombatJitWarmup.RunWarmup(repo);
        Assert.False(first.Skipped);
        Assert.True(first.Success, $"CombatJitWarmup failed: {first.ErrorMessage}");
        Assert.True(first.FrameCount >= 12, $"预期至少 12 帧，实际={first.FrameCount}");
        Assert.True(first.WireBytesLength > 64, $"预期序列化字节 > 64，实际={first.WireBytesLength}");

        // 3) 二次热态执行极速完成，且绝不污染 repo 或 SessionRegistry
        var second = CombatJitWarmup.RunWarmup(repo);
        Assert.True(second.Success);
        Assert.Equal(first.FrameCount, second.FrameCount);
        Assert.Equal(cardsCountBefore, repo.CardsById.Count);
        Assert.Equal(activeSessionsBefore, SessionRegistry.ActiveCount);
        Assert.DoesNotContain("11111111-1111-4111-8111-111111111101", repo.CardsById.Keys);
        Assert.DoesNotContain("11111111-1111-4111-8111-111111111102", repo.CardsById.Keys);

        _output.WriteLine($"[CombatJitWarmup] first={first.ElapsedMs}ms, second={second.ElapsedMs}ms, frames={first.FrameCount}, bytes={first.WireBytesLength}");
    }
}
