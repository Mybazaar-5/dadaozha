using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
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
using BazaarGameShared.Infra.Messages;
using BazaarGameShared.Infra.Messages.GameSimEvents;
using BazaarServer.Accounts;
using BazaarServer.Advisor;
using BazaarServer.Arena;
using BazaarServer.Data;
using BazaarServer.Endpoints;
using BazaarServer.Game;
using BazaarServer.Mods;
using BazaarServer.Planner;
using BazaarServer.Protocol;
using BazaarServer.Reports;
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

namespace BazaarCore.Tests;

/// <summary>
/// 阶段四全栈融合专项集成测试（无水测、全链路真实 HTTP/SSE/MessagePack/SQLite 验证）：
/// 1. 局内军师 Advisor（盘面曲线、Tooltip、野怪三选一与 50→100→200→500 追加采样、战后 PvE 冻结、严格禁 PvP 胜率、候选预览、SSE 双鉴权）；
/// 2. 背包摘要 StashDigestBuilder（装配线左侧拆解、加密货币估值、任务/升级锤、包裹目标商人高亮）；
/// 3. Advisor 云服三层护栏（指纹 LRU 命中、单账号并发抢占无 500、隔离并发池门控）；
/// 4. 离线交互式 HTML 复盘书与 SQLite Migration #9（真战自动归档、沙盒局隔离、下载头、体积、零外链、BZR1:、防 &lt;/script&gt; 注入、跨账号 403）；
/// 5. 极简 3D 竞技场（sources、1v1/1v2 simulate、1v2 车轮连播最高红线零顶档与三禁五表零污染、DELETE 与场中 Abandon 护档）；
/// 6. 随机英雄排除名单（保存、preset/mode/apply-rules 保活、连续 15 次定向抽取与全排除优雅回退）。
/// </summary>
[Collection("GlobalStaticState")]
public sealed class PureNativeFusionServerTests
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    // =========================================================================
    // 统一轻量级全栈服务端夹具（复用 SharedGameDataFixture，零重复加载 GameData.db）
    // =========================================================================

    private sealed class FusionTestServer : IAsyncDisposable
    {
        public string TempDir { get; }
        public string DbPath { get; }
        public Persistence Db { get; }
        public AccountStore Accounts { get; }
        public PlayerRuleStore RuleStore { get; }
        public SessionStore Sessions { get; }
        public LobbyStore Lobbies { get; }
        public ServerModHost ModHost { get; }
        public CommunityModStore CommunityMods { get; }
        public CardPool Pool { get; }
        public MonsterPoolStore MonsterStore { get; }
        public ServerRuntimeSnapshotProvider RuntimeSnapshots { get; }
        public PvpGhostPool Ghosts { get; }
        public PlannerSessionStore PlannerSessions { get; }
        public GhostLineupStore LineupStore { get; }
        public RunBlueprintService BlueprintService { get; }
        public EventSeedFinderService SeedFinder { get; }
        public AdvisorService Advisor { get; }
        public ArenaSessionStore ArenaSessions { get; }
        public ArenaDuelService ArenaService { get; }
        public WebApplication App { get; }
        public HttpClient Http { get; }
        public GameDataRepository Repo => SharedGameDataFixture.Shared.Repo;

        private readonly List<string> _trackedSids = new();

        private FusionTestServer(
            string tempDir,
            string dbPath,
            Persistence db,
            AccountStore accounts,
            PlayerRuleStore ruleStore,
            SessionStore sessions,
            LobbyStore lobbies,
            ServerModHost modHost,
            CommunityModStore communityMods,
            CardPool pool,
            MonsterPoolStore monsterStore,
            ServerRuntimeSnapshotProvider runtimeSnapshots,
            PvpGhostPool ghosts,
            PlannerSessionStore plannerSessions,
            GhostLineupStore lineupStore,
            RunBlueprintService blueprintService,
            EventSeedFinderService seedFinder,
            AdvisorService advisor,
            ArenaSessionStore arenaSessions,
            ArenaDuelService arenaService,
            WebApplication app,
            HttpClient http)
        {
            TempDir = tempDir;
            DbPath = dbPath;
            Db = db;
            Accounts = accounts;
            RuleStore = ruleStore;
            Sessions = sessions;
            Lobbies = lobbies;
            ModHost = modHost;
            CommunityMods = communityMods;
            Pool = pool;
            MonsterStore = monsterStore;
            RuntimeSnapshots = runtimeSnapshots;
            Ghosts = ghosts;
            PlannerSessions = plannerSessions;
            LineupStore = lineupStore;
            BlueprintService = blueprintService;
            SeedFinder = seedFinder;
            Advisor = advisor;
            ArenaSessions = arenaSessions;
            ArenaService = arenaService;
            App = app;
            Http = http;
        }

        public static async Task<FusionTestServer> StartAsync()
        {
            var fx = SharedGameDataFixture.Shared;
            string tempDir = Path.Combine(Path.GetTempPath(), "bazaar_fusion_" + Guid.NewGuid().ToString("N"));
            string modsDir = Path.Combine(tempDir, "mods");
            string stateDir = Path.Combine(tempDir, "state");
            Directory.CreateDirectory(modsDir);
            Directory.CreateDirectory(stateDir);

            string dbPath = Path.Combine(stateDir, "bazaar.db");
            var db = new Persistence(dbPath);
            var pool = fx.CreateIsolatedCardPool();
            var monsters = fx.CreateMonstersCopy();
            var modHost = new ServerModHost(fx.Repo, fx.DataDir, stateDir, fx.CreateValidCardIdsCopy(), modsRootOverride: modsDir);
            var communityMods = new CommunityModStore(modHost, stateDir);
            var monsterStore = new MonsterPoolStore(monsters, modHost.ActiveRepository);
            modHost.BindPools(pool, monsterStore);
            var runtimeSnapshots = new ServerRuntimeSnapshotProvider(modHost, pool);

            var accounts = new AccountStore(db);
            var ruleStore = new PlayerRuleStore(db, modHost);
            var sessions = new SessionStore();
            var lobbies = new LobbyStore();
            var ghosts = new PvpGhostPool();
            var plannerSessions = new PlannerSessionStore();
            var lineupStore = new GhostLineupStore(db, ruleStore, modHost.BaseRepository, pool, monsterStore, runtimeSnapshots, modHost, communityMods);
            var blueprintService = new RunBlueprintService(db, ruleStore, sessions, modHost, communityMods, pool, monsterStore, runtimeSnapshots);
            var seedFinder = new EventSeedFinderService(modHost, pool, monsterStore, runtimeSnapshots);
            var advisor = new AdvisorService(sessions, modHost, pool, monsterStore, runtimeSnapshots);
            var arenaSessions = new ArenaSessionStore();
            var arenaService = new ArenaDuelService(arenaSessions, db, sessions, ruleStore, lineupStore, blueprintService, modHost, pool, monsterStore, runtimeSnapshots, communityMods);

            var builder = WebApplication.CreateBuilder(Array.Empty<string>());
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Services.AddSingleton(db);
            builder.Services.AddSingleton(accounts);
            builder.Services.AddSingleton(ruleStore);
            builder.Services.AddSingleton(sessions);
            builder.Services.AddSingleton(lobbies);
            builder.Services.AddSingleton(modHost);
            builder.Services.AddSingleton(communityMods);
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
            builder.Services.AddSingleton(lineupStore);
            builder.Services.AddSingleton(blueprintService);
            builder.Services.AddSingleton(seedFinder);
            builder.Services.AddSingleton(advisor);
            builder.Services.AddSingleton(arenaSessions);
            builder.Services.AddSingleton(arenaService);

            var app = builder.Build();
            BazaarStaticDataPipeline.UseBazaarRoutePrefixStrip(app);
            app.UseRouting();

            TempoNetEndpoints.Map(app);
            GameServerEndpoints.Map(app);
            CustomRuleEndpoints.Map(app, ruleStore, accounts, () => runtimeSnapshots.Current.CatalogDto, sessions, db);
            app.MapPlannerEndpoints();
            app.MapAdvisorEndpoints();
            app.MapRunReportEndpoints();
            app.MapArenaEndpoints();

            await app.StartAsync();
            var http = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };

            return new FusionTestServer(
                tempDir, dbPath, db, accounts, ruleStore, sessions, lobbies,
                modHost, communityMods, pool, monsterStore, runtimeSnapshots, ghosts,
                plannerSessions, lineupStore, blueprintService, seedFinder,
                advisor, arenaSessions, arenaService, app, http);
        }

        public async Task<(string Bearer, string PlannerToken, AccountStore.Account Account)> RegisterAndLoginAsync(string username, string password = "Fusion#Pass123")
        {
            var loginRes = Accounts.LoginByNameWithSecret(username, password, allowAutoBindSecret: true);
            Assert.True(loginRes.Ok && loginRes.Account != null, loginRes.ErrorZh ?? "登录创建账号失败");
            var acc = loginRes.Account!;

            var bearerResp = await Http.PostAsJsonAsync("/api/auth/login/user", new { username, password });
            bearerResp.EnsureSuccessStatusCode();
            string bearer = JsonNode.Parse(await bearerResp.Content.ReadAsStringAsync())!["AccessToken"]!.GetValue<string>();

            var plnResp = await Http.PostAsJsonAsync("/api/planner/auth/login", new { username, password });
            plnResp.EnsureSuccessStatusCode();
            string plnToken = JsonNode.Parse(await plnResp.Content.ReadAsStringAsync())!["token"]!.GetValue<string>();

            return (bearer, plnToken, acc);
        }

        public async Task<(string Sid, long Rid, INetMessage Message)> StartSessionAsync(
            string bearerToken,
            EHero hero = EHero.Vanessa,
            EPlayMode playMode = EPlayMode.Unranked,
            string routePrefix = "")
        {
            var init = new InitializeRunCommand
            {
                PlayMode = playMode,
                SelectedHero = hero,
                GameModeId = Pool.DefaultGameModeId,
                TournamentSessionId = null,
            };
            byte[] payload = MessagePackSerializer.Serialize<INetCommand>(init, Codec.Options);
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{routePrefix}/sessions")
            {
                Content = new ByteArrayContent(payload),
            };
            req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);

            using var resp = await Http.SendAsync(req);
            string errHint = resp.IsSuccessStatusCode ? "" : await resp.Content.ReadAsStringAsync();
            Assert.True(resp.IsSuccessStatusCode, $"POST {routePrefix}/sessions 失败: {(int)resp.StatusCode} {errHint}");

            string sid = resp.Headers.TryGetValues("sid", out var sids) ? sids.First() : "";
            long rid = resp.Headers.TryGetValues("rid", out var rids) && long.TryParse(rids.First(), out long parsed) ? parsed : 0;
            byte[] body = await resp.Content.ReadAsByteArrayAsync();
            var msg = MessagePackSerializer.Deserialize<INetMessage>(body, Codec.Options);

            if (!string.IsNullOrEmpty(sid) && !ArenaSessionStore.IsArenaSid(sid))
                _trackedSids.Add(sid);

            return (sid, rid, msg);
        }

        public async Task<(HttpStatusCode Status, long Rid, INetMessage? Message)> SendCommandAsync(
            string bearerToken,
            string sid,
            long rid,
            INetCommand command,
            string routePrefix = "")
        {
            byte[] payload = MessagePackSerializer.Serialize<INetCommand>(command, Codec.Options);
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{routePrefix}/commands")
            {
                Content = new ByteArrayContent(payload),
            };
            req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
            req.Headers.TryAddWithoutValidation("sid", sid);
            req.Headers.TryAddWithoutValidation("rid", rid.ToString(CultureInfo.InvariantCulture));

            using var resp = await Http.SendAsync(req);
            long respRid = resp.Headers.TryGetValues("rid", out var rids) && long.TryParse(rids.First(), out long parsed) ? parsed : rid;
            byte[] body = await resp.Content.ReadAsByteArrayAsync();
            INetMessage? msg = resp.IsSuccessStatusCode && body.Length > 0
                ? MessagePackSerializer.Deserialize<INetMessage>(body, Codec.Options)
                : null;
            return (resp.StatusCode, respRid, msg);
        }

        public HttpRequestMessage CreateBearerRequest(HttpMethod method, string url, string bearer, object? jsonBody = null)
        {
            var req = new HttpRequestMessage(method, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            if (jsonBody != null)
                req.Content = new StringContent(JsonSerializer.Serialize(jsonBody, JsonOpts), Encoding.UTF8, "application/json");
            return req;
        }

        public HttpRequestMessage CreatePlannerRequest(HttpMethod method, string url, string plannerToken, object? jsonBody = null)
        {
            var req = new HttpRequestMessage(method, url);
            req.Headers.TryAddWithoutValidation("X-Planner-Session", plannerToken);
            if (jsonBody != null)
                req.Content = new StringContent(JsonSerializer.Serialize(jsonBody, JsonOpts), Encoding.UTF8, "application/json");
            return req;
        }

        public long QueryScalarInt64(string sql, params (string Name, object Value)[] parameters)
        {
            using var conn = new SqliteConnection($"Data Source={DbPath};Pooling=False");
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (name, val) in parameters)
                cmd.Parameters.AddWithValue(name, val);
            object? scalar = cmd.ExecuteScalar();
            return scalar == null || scalar is DBNull ? 0L : Convert.ToInt64(scalar, CultureInfo.InvariantCulture);
        }

        public async ValueTask DisposeAsync()
        {
            GameServerEndpoints.DrainDeferredPostResponsePersistence(5000);
            foreach (string sid in _trackedSids)
            {
                try { SessionRegistry.Detach(sid); } catch { }
                try { GameServerEndpoints.DetachRidCache(sid); } catch { }
            }
            Http.Dispose();
            try { await App.StopAsync(); } catch { }
            try { await App.DisposeAsync(); } catch { }
            try { SeedFinder.Dispose(); } catch { }
            try { Accounts.Dispose(); } catch { }
            try { Db.Dispose(); } catch { }
            SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(TempDir)) Directory.Delete(TempDir, recursive: true); } catch { }
        }
    }

    // =========================================================================
    // 1. Advisor 全链路：盘面曲线、野怪追加采样(50→100→200→500)、战后冻结、
    //    严禁 PvP 胜率、商店/技能/附魔候选预览、SSE 双鉴权
    // =========================================================================

    [Fact]
    public async Task Advisor_State_MonsterMore_Freeze_NoPvp_Preview_AndSse_EndToEnd()
    {
        await using var srv = await FusionTestServer.StartAsync();
        var (bearer, plnToken, acc) = await srv.RegisterAndLoginAsync("AdvisorHero");

        // 开启真实普通对局
        var (sid, _, _) = await srv.StartSessionAsync(bearer, EHero.Vanessa, EPlayMode.Unranked);
        var handle = SessionRegistry.Get(sid);
        Assert.NotNull(handle);
        var run = handle!.Run;
        var repo = srv.Repo;

        // 选取真实战斗卡：1 张支持附魔的 Small 武器、1 张护盾/辅助卡、1 张商店候选武器、1 张真实技能卡、1 座固定附魔祭坛
        var enchantPedestal = repo.CardsById.Values.First(c =>
            string.Equals(c.Type, "PedestalEncounter", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(c.Behavior?.Type, "TPedestalBehaviorEnchant", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(c.Behavior?.Enchantment));
        string fixedEnch = enchantPedestal.Behavior!.Enchantment!;

        var handWeaponTpl = PickPlayableItem(repo, srv.Pool, c =>
            c.CardSize == CardSize.Small &&
            c.Enchantments != null && c.Enchantments.ContainsKey(fixedEnch) &&
            HasPositiveTierAttr(c, "CooldownMax") &&
            HasPositiveTierAttr(c, "DamageAmount"));
        var handShieldTpl = PickPlayableItem(repo, srv.Pool, c =>
            c.Id != handWeaponTpl.Id &&
            c.CardSize == CardSize.Small &&
            HasPositiveTierAttr(c, "CooldownMax") &&
            HasPositiveTierAttr(c, "ShieldApplyAmount"));
        var shopCandidateTpl = PickPlayableItem(repo, srv.Pool, c =>
            c.Id != handWeaponTpl.Id && c.Id != handShieldTpl.Id &&
            c.CardSize == CardSize.Small &&
            HasPositiveTierAttr(c, "CooldownMax") &&
            HasPositiveTierAttr(c, "DamageAmount"));
        var skillCandidateTpl = repo.CardsById.Values.First(c =>
            string.Equals(c.Type, "Skill", StringComparison.OrdinalIgnoreCase) &&
            srv.Pool.IsAssetValid(c.Id) &&
            !MonsterPool.IsBlockedDebugOrBlankArtSkill(c) &&
            !(c.InternalName ?? "").Contains("[DEBUG]", StringComparison.OrdinalIgnoreCase));

        // 选 3 只真实可模拟 PvE 野怪模板
        var pveMonsters = ResolveRealMonsterEncounters(repo, srv.Pool, 3);
        Assert.Equal(3, pveMonsters.Count);

        // 在活跃局锁内布置真实盘面与野怪三选一（Day 2 Hour 3）
        var session = srv.Sessions.Get(sid)!;
        await session.Gate.WaitAsync();
        try
        {
            run.Day = 2;
            run.Hour = 3;
            run.State = ERunState.Choice;
            run.UnlockedSlots = 0b00_1111_1111; // 解锁 8 格，方便测试空位买卡预览
            run.HandGrid.UnlockedMask = run.UnlockedSlots;
            run.StartSelectionDone = true;
            ClearPlayerAndSelectionCards(run);

            AddItemToRun(run, repo, srv.Pool, handWeaponTpl, ETier.Silver, EInventorySection.Hand, EContainerSocketId.Socket_2, "adv_w1");
            AddItemToRun(run, repo, srv.Pool, handShieldTpl, ETier.Bronze, EInventorySection.Hand, EContainerSocketId.Socket_3, "adv_s1");

            for (int i = 0; i < pveMonsters.Count; i++)
            {
                var (encTpl, _) = pveMonsters[i];
                string encInstId = $"m_enc_{i}";
                run.Cards[encInstId] = new RunState.CardEntry
                {
                    InstanceId = encInstId,
                    TemplateId = Guid.Parse(encTpl.Id),
                    Type = ECardType.CombatEncounter,
                    Size = ECardSize.Medium,
                    Tier = ETier.Bronze,
                    Owner = null,
                    State = ECardState.Alive,
                };
                run.SelectionSet.Add(encInstId);
            }
        }
        finally
        {
            session.Gate.Release();
        }

        // 1. GET /api/advisor/state：盘面曲线、Tooltip、StashDigest、野怪三选一（默认 50 场，frozen=false）
        JsonNode state1;
        using (var req = srv.CreateBearerRequest(HttpMethod.Get, "/api/advisor/state", bearer))
        using (var resp = await srv.Http.SendAsync(req))
        {
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            state1 = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!;
        }

        Assert.True(state1["hasActiveRun"]!.GetValue<bool>());
        Assert.Equal(run.RunId, state1["runId"]!.GetValue<string>());
        Assert.False(string.IsNullOrWhiteSpace(state1["fingerprint"]!.GetValue<string>()));
        var board1 = state1["board"]!;
        Assert.Equal(500, board1["stepMs"]!.GetValue<int>());
        Assert.True(board1["totalDamageCurve"]!.AsArray().Count >= 20);
        Assert.True(board1["totalDefenseCurve"]!.AsArray().Count >= 20);
        Assert.True(board1["totalDamage"]!.GetValue<double>() > 0);
        var cardsArr = board1["cards"]!.AsArray();
        Assert.True(cardsArr.Count >= 2);
        Assert.All(cardsArr, c => Assert.False(string.IsNullOrWhiteSpace(c!["tooltipSummary"]!.GetValue<string>())));
        Assert.NotNull(state1["stashDigest"]);

        var monstersArr = state1["monsters"]!.AsArray();
        Assert.Equal(3, monstersArr.Count);
        foreach (var m in monstersArr)
        {
            Assert.Equal(50, m!["samples"]!.GetValue<int>());
            Assert.False(m["frozen"]!.GetValue<bool>());
            double wr = m["winRate"]!.GetValue<double>();
            Assert.InRange(wr, 0.0, 1.0);
        }

        // 2. POST /api/advisor/monster-more：50 → 100 → 200 及上限 500 钳位
        async Task<int> ExpandMonsterAsync(string encInstId, int targetSamples)
        {
            using var req = srv.CreatePlannerRequest(HttpMethod.Post, "/api/advisor/monster-more", plnToken, new
            {
                encounterInstanceId = encInstId,
                targetSamples,
            });
            using var resp = await srv.Http.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var json = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!;
            Assert.True(json["ok"]!.GetValue<bool>());
            var mon = json["monster"]!;
            int s = mon["samples"]!.GetValue<int>();
            Assert.Equal(s, mon["wins"]!.GetValue<int>() + mon["losses"]!.GetValue<int>() + mon["draws"]!.GetValue<int>());
            return s;
        }

        Assert.Equal(100, await ExpandMonsterAsync("m_enc_0", 100));
        Assert.Equal(200, await ExpandMonsterAsync("m_enc_0", 200));
        Assert.Equal(500, await ExpandMonsterAsync("m_enc_0", 9999)); // 超过 500 强制钳位至 500

        // 3. 战后 PvE 冻结保留（Combat -> Loot 保持 frozen: true 且保留 500 场采样）
        await session.Gate.WaitAsync();
        try
        {
            run.SelectionSet.Clear();
            run.State = ERunState.Combat;
            run.CurrentEncounterId = pveMonsters[0].EncounterTemplate.Id;
        }
        finally
        {
            session.Gate.Release();
        }

        using (var req = srv.CreateBearerRequest(HttpMethod.Get, "/api/advisor/state", bearer))
        using (var resp = await srv.Http.SendAsync(req))
        {
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var json = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!;
            var frozenMonsters = json["monsters"]!.AsArray();
            var m0 = Assert.Single(frozenMonsters)!;
            Assert.True(m0["frozen"]!.GetValue<bool>());
            Assert.Equal(500, m0["samples"]!.GetValue<int>());
        }

        await session.Gate.WaitAsync();
        try
        {
            run.State = ERunState.Loot;
            run.Hour = 3;
        }
        finally
        {
            session.Gate.Release();
        }

        using (var req = srv.CreateBearerRequest(HttpMethod.Get, "/api/advisor/state", bearer))
        using (var resp = await srv.Http.SendAsync(req))
        {
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var json = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!;
            var frozenLoot = json["monsters"]!.AsArray();
            Assert.Single(frozenLoot);
            Assert.True(frozenLoot[0]!["frozen"]!.GetValue<bool>());
        }

        // 4. 严格禁止 PvP 幽灵池胜率：Hour 6 PvP 选项与 PVPCombat 态一律返回空 monsters 列表
        await session.Gate.WaitAsync();
        try
        {
            run.Hour = 6;
            run.State = ERunState.Choice;
            run.CurrentEncounterId = null;
            run.SelectionSet.Clear();
            run.Cards["pvp_enc_h6"] = new RunState.CardEntry
            {
                InstanceId = "pvp_enc_h6",
                TemplateId = Guid.Parse(ShopEngine.Hour6PvpCardId),
                Type = ECardType.PvpEncounter,
                Size = ECardSize.Medium,
                Tier = ETier.Bronze,
                Owner = null,
                State = ECardState.Alive,
            };
            run.SelectionSet.Add("pvp_enc_h6");
        }
        finally
        {
            session.Gate.Release();
        }

        using (var req = srv.CreateBearerRequest(HttpMethod.Get, "/api/advisor/state", bearer))
        using (var resp = await srv.Http.SendAsync(req))
        {
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var json = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!;
            Assert.Empty(json["monsters"]!.AsArray());
        }

        await session.Gate.WaitAsync();
        try
        {
            run.SelectionSet.Clear();
            run.State = ERunState.PVPCombat;
        }
        finally
        {
            session.Gate.Release();
        }

        using (var req = srv.CreateBearerRequest(HttpMethod.Get, "/api/advisor/state", bearer))
        using (var resp = await srv.Http.SendAsync(req))
        {
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var json = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!;
            Assert.Empty(json["monsters"]!.AsArray());
        }

        // 5. POST /api/advisor/preview：商店卡 / 技能 / 固定附魔返回第 4 紫红预览曲线与带符号差值
        await session.Gate.WaitAsync();
        try
        {
            run.Hour = 2;
            run.State = ERunState.Encounter;
            run.CurrentEncounterId = null;
            run.SelectionSet.Clear();

            var shopCore = new CardInstance(shopCandidateTpl, CardTier.Silver, null, "cand_shop_1");
            run.Cards["cand_shop_1"] = new RunState.CardEntry
            {
                InstanceId = "cand_shop_1",
                TemplateId = Guid.Parse(shopCandidateTpl.Id),
                Type = ECardType.Item,
                Size = ShopEngine.ParseSize(shopCandidateTpl.Size),
                Tier = ETier.Silver,
                Owner = null,
                State = ECardState.Alive,
                CoreCard = shopCore,
                Attributes = { [ECardAttributeType.BuyPrice] = 6 },
            };
            run.SelectionSet.Add("cand_shop_1");

            var skillCore = new CardInstance(skillCandidateTpl, CardTier.Bronze, null, "cand_skill_1");
            run.Cards["cand_skill_1"] = new RunState.CardEntry
            {
                InstanceId = "cand_skill_1",
                TemplateId = Guid.Parse(skillCandidateTpl.Id),
                Type = ECardType.Skill,
                Size = ECardSize.Small,
                Tier = ETier.Bronze,
                Owner = null,
                State = ECardState.Alive,
                CoreCard = skillCore,
                Attributes = { [ECardAttributeType.BuyPrice] = 4 },
            };
            run.SelectionSet.Add("cand_skill_1");
        }
        finally
        {
            session.Gate.Release();
        }

        using (var req = srv.CreateBearerRequest(HttpMethod.Get, "/api/advisor/state", bearer))
        using (var resp = await srv.Http.SendAsync(req))
        {
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var json = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!;
            var cands = json["candidates"]!.AsArray();
            Assert.Contains(cands, c => c!["instanceId"]!.GetValue<string>() == "cand_shop_1" && c["candidateType"]!.GetValue<string>() == "ShopItem");
            Assert.Contains(cands, c => c!["instanceId"]!.GetValue<string>() == "cand_skill_1" && c["candidateType"]!.GetValue<string>() == "Skill");
        }

        // 5a) 商店物品预览
        using (var req = srv.CreateBearerRequest(HttpMethod.Post, "/api/advisor/preview", bearer, new
        {
            candidateInstanceId = "cand_shop_1",
            candidateType = "ShopItem",
            horizonSec = 30,
        }))
        using (var resp = await srv.Http.SendAsync(req))
        {
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var pv = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!;
            Assert.True(pv["ok"]!.GetValue<bool>());
            Assert.Equal("ShopItem", pv["candidateType"]!.GetValue<string>());
            Assert.True(pv["previewTotalDamageCurve"]!.AsArray().Count >= 20);
            Assert.True(pv["previewTotalDefenseCurve"]!.AsArray().Count >= 20);
            Assert.True(pv["deltaDamage"]!.GetValue<double>() > 0, "空位上阵额外武器应带来正向伤害增量");
            Assert.False(string.IsNullOrWhiteSpace(pv["summary"]!.GetValue<string>()));
        }

        // 5b) 技能预览
        using (var req = srv.CreatePlannerRequest(HttpMethod.Post, "/api/advisor/preview", plnToken, new
        {
            candidateInstanceId = "cand_skill_1",
            candidateType = "Skill",
            horizonSec = 30,
        }))
        using (var resp = await srv.Http.SendAsync(req))
        {
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var pv = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!;
            Assert.True(pv["ok"]!.GetValue<bool>());
            Assert.Equal("Skill", pv["candidateType"]!.GetValue<string>());
            Assert.True(pv["previewTotalDamageCurve"]!.AsArray().Count >= 20);
            Assert.False(string.IsNullOrWhiteSpace(pv["summary"]!.GetValue<string>()));
        }

        // 5c) 固定附魔祭坛预览
        await session.Gate.WaitAsync();
        try
        {
            run.State = ERunState.Pedestal;
            run.CurrentEncounterId = enchantPedestal.Id;
            run.SelectionSet.Clear();
        }
        finally
        {
            session.Gate.Release();
        }

        using (var req = srv.CreateBearerRequest(HttpMethod.Post, "/api/advisor/preview", bearer, new
        {
            candidateInstanceId = "pedestal:" + enchantPedestal.Id,
            candidateType = "Enchantment",
            targetInstanceId = "adv_w1",
            horizonSec = 30,
        }))
        using (var resp = await srv.Http.SendAsync(req))
        {
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var pv = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!;
            Assert.True(pv["ok"]!.GetValue<bool>());
            Assert.Equal("Enchantment", pv["candidateType"]!.GetValue<string>());
            Assert.True(pv["previewTotalDamageCurve"]!.AsArray().Count >= 20);
            Assert.Contains("附魔", pv["summary"]!.GetValue<string>());
        }

        // 6. GET /api/advisor/events SSE：同时验证 Bearer 与 X-Planner-Session 双鉴权首帧推送 event: state
        await AssertSseFirstStateFrameAsync(srv.Http, "/api/advisor/events", authHeaderName: "Authorization", authHeaderValue: $"Bearer {bearer}", expectedRunId: run.RunId);
        await AssertSseFirstStateFrameAsync(srv.Http, "/api/advisor/events", authHeaderName: "X-Planner-Session", authHeaderValue: plnToken, expectedRunId: run.RunId);
    }

    // =========================================================================
    // 2. StashDigestBuilder 专项测试：装配线左侧拆解、加密货币、任务/锤子、包裹高亮
    // =========================================================================

    [Fact]
    public void StashDigestBuilder_AssemblyLine_Crypto_QuestHammer_AndParcelHighlight()
    {
        var fx = SharedGameDataFixture.Shared;
        var repo = fx.Repo;
        var pool = fx.CreateIsolatedCardPool();

        // 从真实词库中定位四类代表卡
        var assemblyTpl = repo.AllItems.First(c =>
            (c.InternalName ?? "").Contains("Assembly Line", StringComparison.OrdinalIgnoreCase));
        var cryptoTpl = repo.AllItems.First(c =>
            string.Equals(c.InternalName, "Crypto", StringComparison.OrdinalIgnoreCase));
        var hammerTpl = repo.AllItems.First(c =>
            (c.InternalName ?? "").Contains("Upgrade Hammer", StringComparison.OrdinalIgnoreCase));
        var questTpl = repo.AllItems.First(c =>
            c.Quests is { Count: > 0 } &&
            c.Quests.Any(g => g?.Entries is { Count: > 0 } && g.Entries.Any(e => !string.IsNullOrWhiteSpace(e.AttributeType) && e.Target >= 2)) &&
            c.CardSize == CardSize.Small &&
            !(c.InternalName ?? "").Contains("[DEBUG]", StringComparison.OrdinalIgnoreCase));

        // 找一张带 TRunConditionalCurrentEncounter 目标商人条件的真实包裹卡
        var (parcelTpl, targetMerchantId) = FindRealParcelWithTargetEncounter(repo);
        Assert.NotNull(parcelTpl);
        Assert.False(string.IsNullOrWhiteSpace(targetMerchantId));

        var smallFodderTpl = PickPlayableItem(repo, pool, c =>
            c.CardSize == CardSize.Small &&
            c.Id != assemblyTpl.Id && c.Id != cryptoTpl.Id && c.Id != hammerTpl.Id &&
            c.Id != questTpl.Id && c.Id != parcelTpl!.Id);

        var run = new RunState
        {
            RunId = "stash_digest_test",
            GameModeId = pool.DefaultGameModeId,
            Hero = EHero.Vanessa,
            Day = 4,
            Hour = 2,
            State = ERunState.Choice,
        };

        // 手牌放 1 张青铜物品供升级锤瞄准
        AddItemToRun(run, repo, pool, smallFodderTpl, ETier.Bronze, EInventorySection.Hand, EContainerSocketId.Socket_0, "hand_target");

        // 背包放：
        // slot 0: smallFodderTpl（装配线正左侧拆解目标）
        // slot 1..: Assembly Line（识别左侧拆解目标 -> Highlight=true）
        AddItemToRun(run, repo, pool, smallFodderTpl, ETier.Bronze, EInventorySection.Stash, EContainerSocketId.Socket_0, "st_fodder");
        int assemblySlot = 1;
        AddItemToRun(run, repo, pool, assemblyTpl, ETier.Silver, EInventorySection.Stash, (EContainerSocketId)assemblySlot, "st_assembly");

        int nextSlot = assemblySlot + Math.Max(1, assemblyTpl.CardSize.SlotCount());
        // Crypto（抬高权威卖价 -> Highlight=true）
        var cryptoEntry = AddItemToRun(run, repo, pool, cryptoTpl, ETier.Bronze, EInventorySection.Stash, (EContainerSocketId)nextSlot, "st_crypto");
        cryptoEntry.CoreCard!.PermanentAdd["SellPrice"] = 12;
        cryptoEntry.Attributes[ECardAttributeType.SellPrice] = (int)Math.Round(cryptoEntry.CoreCard.GetAttribute("SellPrice"));
        nextSlot += Math.Max(1, cryptoTpl.CardSize.SlotCount());

        // Quest 卡（初始未完成，仅 1 进度）
        var questEntry = AddItemToRun(run, repo, pool, questTpl, ETier.Bronze, EInventorySection.Stash, (EContainerSocketId)nextSlot, "st_quest");
        var firstQuest = questTpl.Quests!.SelectMany(g => g.Entries).First(e => !string.IsNullOrWhiteSpace(e.AttributeType) && e.Target >= 2);
        questEntry.CoreCard!.QuestProgress[firstQuest.AttributeType] = 1;
        nextSlot += Math.Max(1, questTpl.CardSize.SlotCount());

        // Upgrade Hammer（青铜锤瞄准手牌青铜卡 -> Highlight=true）
        AddItemToRun(run, repo, pool, hammerTpl, ETier.Bronze, EInventorySection.Stash, (EContainerSocketId)nextSlot, "st_hammer");
        nextSlot += Math.Max(1, hammerTpl.CardSize.SlotCount());

        // Parcel 包裹（最初商人未出现 -> Highlight=false）
        AddItemToRun(run, repo, pool, parcelTpl!, ETier.Bronze, EInventorySection.Stash, (EContainerSocketId)Math.Min(9, nextSlot), "st_parcel");

        // 场景 A：目标商人尚未出现在 SelectionSet
        var digestA = StashDigestBuilder.Build(run, repo);
        Assert.Equal(6, digestA.StashCount);

        var asmItem = Assert.Single(digestA.Items, x => x.InstanceId == "st_assembly");
        Assert.Equal("AssemblyLine", asmItem.Category);
        Assert.True(asmItem.Highlight);
        Assert.StartsWith("拆解→", asmItem.Badge);

        var cryItem = Assert.Single(digestA.Items, x => x.InstanceId == "st_crypto");
        Assert.Equal("Crypto", cryItem.Category);
        Assert.True(cryItem.Highlight);
        Assert.Contains("金", cryItem.Badge);

        var qItemA = Assert.Single(digestA.Items, x => x.InstanceId == "st_quest");
        Assert.Equal("Quest", qItemA.Category);
        Assert.Contains("1/", qItemA.Badge);

        var hamItem = Assert.Single(digestA.Items, x => x.InstanceId == "st_hammer");
        Assert.Equal("Quest", hamItem.Category);
        Assert.True(hamItem.Highlight);
        Assert.Equal("已就绪", hamItem.Badge);

        var parItemA = Assert.Single(digestA.Items, x => x.InstanceId == "st_parcel");
        Assert.Equal("Parcel", parItemA.Category);
        Assert.False(parItemA.Highlight);

        // 场景 B：完成任务进度 + 目标商人出现在 SelectionSet 中 -> 任务与包裹均 Highlight=true！
        questEntry.CoreCard.QuestProgress[firstQuest.AttributeType] = firstQuest.Target;
        questEntry.CoreCard.CompletedQuests.Add(firstQuest.AttributeType);
        foreach (var qg in questTpl.Quests!)
            foreach (var qe in qg.Entries)
                if (!string.IsNullOrWhiteSpace(qe.AttributeType))
                    questEntry.CoreCard.CompletedQuests.Add(qe.AttributeType);

        run.Cards["sel_target_merchant"] = new RunState.CardEntry
        {
            InstanceId = "sel_target_merchant",
            TemplateId = Guid.Parse(targetMerchantId!),
            Type = ECardType.EventEncounter,
            Size = ECardSize.Medium,
            Tier = ETier.Bronze,
            Owner = null,
            State = ECardState.Alive,
        };
        run.SelectionSet.Add("sel_target_merchant");

        var digestB = StashDigestBuilder.Build(run, repo);
        var parItemB = Assert.Single(digestB.Items, x => x.InstanceId == "st_parcel");
        Assert.Equal("Parcel", parItemB.Category);
        Assert.True(parItemB.Highlight, "包裹对应目标商人出现在 SelectionSet 时必须高亮 highlight=true");
        Assert.Equal("目标商人已出场!", parItemB.Badge);

        var qItemB = Assert.Single(digestB.Items, x => x.InstanceId == "st_quest");
        Assert.True(qItemB.Highlight);
        Assert.Equal("已就绪", qItemB.Badge);

        // 场景 C：已经进入目标商人遭遇（CurrentEncounterId 命中）
        run.SelectionSet.Clear();
        run.CurrentEncounterId = targetMerchantId;
        var digestC = StashDigestBuilder.Build(run, repo);
        var parItemC = Assert.Single(digestC.Items, x => x.InstanceId == "st_parcel");
        Assert.True(parItemC.Highlight);
        Assert.Equal("正在目标商人!", parItemC.Badge);
    }

    // =========================================================================
    // 3. Advisor 云服保护实测：LRU 指纹缓存二次命中、单账号并发抢占无 500、隔离并发池门控
    // =========================================================================

    [Fact]
    public async Task Advisor_CloudGuardrails_LruCacheHit_SingleAccountPreempt_AndConcurrencyGate()
    {
        await using var srv = await FusionTestServer.StartAsync();
        var (bearer, _, _) = await srv.RegisterAndLoginAsync("GuardrailMain");

        // 1. 校验隔离并发池容量公式 Math.Max(2, ProcessorCount / 2)
        Assert.Equal(Math.Max(2, Environment.ProcessorCount / 2), srv.Advisor.MaxAnalysisConcurrency);

        var (sid, _, _) = await srv.StartSessionAsync(bearer, EHero.Vanessa, EPlayMode.Unranked);
        var handle = SessionRegistry.Get(sid)!;
        var weaponTpl = PickPlayableItem(srv.Repo, srv.Pool, c =>
            c.CardSize == CardSize.Small && HasPositiveTierAttr(c, "CooldownMax") && HasPositiveTierAttr(c, "DamageAmount"));
        var session = srv.Sessions.Get(sid)!;
        await session.Gate.WaitAsync();
        try
        {
            ClearPlayerAndSelectionCards(handle.Run);
            handle.Run.Day = 3;
            handle.Run.Hour = 2;
            handle.Run.State = ERunState.Choice;
            AddItemToRun(handle.Run, srv.Repo, srv.Pool, weaponTpl, ETier.Silver, EInventorySection.Hand, EContainerSocketId.Socket_2, "gr_w1");
        }
        finally
        {
            session.Gate.Release();
        }

        // 2. 盘面指纹 LRU 缓存二次命中校验
        Assert.Equal(0, srv.Advisor.CachedBoardCount);
        JsonNode firstState, secondState;
        using (var req1 = srv.CreateBearerRequest(HttpMethod.Get, "/api/advisor/state", bearer))
        using (var resp1 = await srv.Http.SendAsync(req1))
        {
            Assert.Equal(HttpStatusCode.OK, resp1.StatusCode);
            firstState = JsonNode.Parse(await resp1.Content.ReadAsStringAsync())!;
        }
        Assert.Equal(1, srv.Advisor.CachedBoardCount);

        using (var req2 = srv.CreateBearerRequest(HttpMethod.Get, "/api/advisor/state", bearer))
        using (var resp2 = await srv.Http.SendAsync(req2))
        {
            Assert.Equal(HttpStatusCode.OK, resp2.StatusCode);
            secondState = JsonNode.Parse(await resp2.Content.ReadAsStringAsync())!;
        }
        Assert.Equal(1, srv.Advisor.CachedBoardCount); // 命中 LRU，未产生新缓存条目
        Assert.Equal(firstState["fingerprint"]!.GetValue<string>(), secondState["fingerprint"]!.GetValue<string>());
        Assert.Equal(
            firstState["board"]!["totalDamage"]!.GetValue<double>(),
            secondState["board"]!["totalDamage"]!.GetValue<double>());

        // 3. 单账号并发新请求抢占取消旧请求：严禁抛出 500（仅允许 200 OK 或 409 SUPERSEDED）
        var preemptTasks = Enumerable.Range(0, 10).Select(async i =>
        {
            int dummyHp = 1200 + i * 173; // 互不相同以绕过 LRU，真实触发单账号在途槽位抢占
            using var req = srv.CreateBearerRequest(HttpMethod.Get, $"/api/advisor/state?targetDummyHealth={dummyHp}", bearer);
            using var resp = await srv.Http.SendAsync(req);
            string body = await resp.Content.ReadAsStringAsync();
            return (resp.StatusCode, Body: body);
        }).ToArray();

        var preemptResults = await Task.WhenAll(preemptTasks);
        Assert.DoesNotContain(preemptResults, r => (int)r.StatusCode >= 500);
        Assert.All(preemptResults, r =>
        {
            Assert.True(
                r.StatusCode == HttpStatusCode.OK || r.StatusCode == HttpStatusCode.Conflict,
                $"意外状态码 {(int)r.StatusCode}: {r.Body}");
            if (r.StatusCode == HttpStatusCode.Conflict)
            {
                var errJson = JsonNode.Parse(r.Body)!;
                Assert.Equal("SUPERSEDED", errJson["code"]!.GetValue<string>());
            }
        });
        Assert.Contains(preemptResults, r => r.StatusCode == HttpStatusCode.OK);

        // 4. 多账号并发超过 MaxAnalysisConcurrency 触发隔离并发池门控：全部稳定 200 OK 且零死锁
        int multiCount = Math.Min(8, srv.Advisor.MaxAnalysisConcurrency + 3);
        var extraBearers = new List<string>(multiCount);
        for (int i = 0; i < multiCount; i++)
        {
            var (b, _, _) = await srv.RegisterAndLoginAsync($"GuardrailPeer{i}");
            var (psid, _, _) = await srv.StartSessionAsync(b, EHero.Vanessa, EPlayMode.Unranked);
            var ph = SessionRegistry.Get(psid)!;
            var ps = srv.Sessions.Get(psid)!;
            await ps.Gate.WaitAsync();
            try
            {
                ClearPlayerAndSelectionCards(ph.Run);
                AddItemToRun(ph.Run, srv.Repo, srv.Pool, weaponTpl, ETier.Bronze, EInventorySection.Hand, EContainerSocketId.Socket_1, $"gp_{i}");
            }
            finally
            {
                ps.Gate.Release();
            }
            extraBearers.Add(b);
        }

        var peerTasks = extraBearers.Select(async (b, idx) =>
        {
            using var req = srv.CreateBearerRequest(HttpMethod.Get, $"/api/advisor/state?targetDummyHealth={2500 + idx * 100}", b);
            using var resp = await srv.Http.SendAsync(req);
            return resp.StatusCode;
        }).ToArray();

        var peerStatuses = await Task.WhenAll(peerTasks);
        Assert.All(peerStatuses, st => Assert.Equal(HttpStatusCode.OK, st));
    }

    // =========================================================================
    // 4. 离线交互式 HTML 复盘书与 Migration #9（真战归档、沙盒隔离、安全转义、ACL）
    // =========================================================================

    [Fact]
    public async Task OfflineHtmlReport_Migration9_AutoArchive_SandboxExclusion_DownloadSecurity_AndAcl()
    {
        await using var srv = await FusionTestServer.StartAsync();

        // 1. 验证 SQLite Migration #9 已应用，且创建 run_daily_reports 表与 idx_run_daily_reports_recorded 索引
        Assert.Equal(1, srv.QueryScalarInt64("SELECT COUNT(*) FROM schema_migrations WHERE version = 9 AND name = 'v9_run_daily_reports';"));
        Assert.Equal(1, srv.QueryScalarInt64("SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'run_daily_reports';"));
        Assert.Equal(1, srv.QueryScalarInt64("SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = 'idx_run_daily_reports_recorded';"));

        var (bearerA, plnA, accA) = await srv.RegisterAndLoginAsync("ReportOwnerA");
        var (bearerB, plnB, _) = await srv.RegisterAndLoginAsync("ReportIntruderB");

        var weaponTpl = PickPlayableItem(srv.Repo, srv.Pool, c =>
            c.CardSize == CardSize.Small && HasPositiveTierAttr(c, "CooldownMax") && HasPositiveTierAttr(c, "DamageAmount"));
        var pveMonster = ResolveRealMonsterEncounters(srv.Repo, srv.Pool, 1)[0];

        // 2. 真实普通局打完一场 PvE 战斗（走完整 POST /commands -> RunEngine -> SaveRunDailyReportIfEligible 零二次模拟归档）
        var (sidNormal, ridNormal, _) = await srv.StartSessionAsync(bearerA, EHero.Vanessa, EPlayMode.Unranked);
        var normalHandle = SessionRegistry.Get(sidNormal)!;
        string normalRunId = normalHandle.Run.RunId;
        var normalSession = srv.Sessions.Get(sidNormal)!;
        await normalSession.Gate.WaitAsync();
        try
        {
            var r = normalHandle.Run;
            r.Day = 1;
            r.Hour = 3;
            r.State = ERunState.Choice;
            r.StartSelectionDone = true;
            typeof(RunEngine).GetProperty(nameof(RunEngine.StartSelectionDone))!.SetValue(normalHandle.Engine, true);
            ClearPlayerAndSelectionCards(r);
            AddItemToRun(r, srv.Repo, srv.Pool, weaponTpl, ETier.Gold, EInventorySection.Hand, EContainerSocketId.Socket_2, "rep_w1");
            r.Cards["rep_pve_1"] = new RunState.CardEntry
            {
                InstanceId = "rep_pve_1",
                TemplateId = Guid.Parse(pveMonster.EncounterTemplate.Id),
                Type = ECardType.CombatEncounter,
                Size = ECardSize.Medium,
                Tier = ETier.Bronze,
                Owner = null,
                State = ECardState.Alive,
            };
            r.SelectionSet.Add("rep_pve_1");
        }
        finally
        {
            normalSession.Gate.Release();
        }

        var (fightStatus, _, fightMsg) = await srv.SendCommandAsync(
            bearerA, sidNormal, ridNormal,
            new SelectEncounterCommand { InstanceId = new InstanceId("rep_pve_1") });
        Assert.Equal(HttpStatusCode.OK, fightStatus);
        Assert.NotNull(fightMsg);

        // 等待异步战后归档队列排空，验证 run_daily_reports 已有真实战斗归档记录
        GameServerEndpoints.DrainDeferredPostResponsePersistence(5000);
        srv.Db.FlushAllPending();

        var archivedRows = srv.Db.LoadRunDailyReports(normalRunId);
        Assert.NotEmpty(archivedRows);
        Assert.Contains(archivedRows, r => r.Day == 1 && string.Equals(r.CombatType, "PVE", StringComparison.OrdinalIgnoreCase));

        // 3. 沙盒局打完真实战斗后绝不得写入 run_daily_reports，也不得出现在 /api/runs/reports/mine
        using (var modeReq = srv.CreateBearerRequest(HttpMethod.Post, "/custom-rules/me/mode/SandboxLab", bearerA, new { }))
        using (var modeResp = await srv.Http.SendAsync(modeReq))
            Assert.Equal(HttpStatusCode.OK, modeResp.StatusCode);

        // 先结束当前普通局以便开新沙盒局（不删普通局历史记录）
        await srv.SendCommandAsync(bearerA, sidNormal, ridNormal + 1, new AbandonRunCommand());
        GameServerEndpoints.DrainDeferredPostResponsePersistence(5000);

        var (sidSandbox, ridSandbox, _) = await srv.StartSessionAsync(bearerA, EHero.Vanessa, EPlayMode.Unranked);
        var sbHandle = SessionRegistry.Get(sidSandbox)!;
        string sandboxRunId = sbHandle.Run.RunId;
        Assert.Equal(ESpecialModeId.SandboxLab, sbHandle.Run.CustomRules.SpecialModeId);

        var sbSession = srv.Sessions.Get(sidSandbox)!;
        await sbSession.Gate.WaitAsync();
        try
        {
            var r = sbHandle.Run;
            r.Day = 1;
            r.Hour = 3;
            r.State = ERunState.Choice;
            r.StartSelectionDone = true;
            typeof(RunEngine).GetProperty(nameof(RunEngine.StartSelectionDone))!.SetValue(sbHandle.Engine, true);
            ClearPlayerAndSelectionCards(r);
            AddItemToRun(r, srv.Repo, srv.Pool, weaponTpl, ETier.Gold, EInventorySection.Hand, EContainerSocketId.Socket_2, "sb_w1");
            r.Cards["sb_pve_1"] = new RunState.CardEntry
            {
                InstanceId = "sb_pve_1",
                TemplateId = Guid.Parse(pveMonster.EncounterTemplate.Id),
                Type = ECardType.CombatEncounter,
                Size = ECardSize.Medium,
                Tier = ETier.Bronze,
                Owner = null,
                State = ECardState.Alive,
            };
            r.SelectionSet.Add("sb_pve_1");
        }
        finally
        {
            sbSession.Gate.Release();
        }

        var (sbFightStatus, _, _) = await srv.SendCommandAsync(
            bearerA, sidSandbox, ridSandbox,
            new SelectEncounterCommand { InstanceId = new InstanceId("sb_pve_1") });
        Assert.Equal(HttpStatusCode.OK, sbFightStatus);
        GameServerEndpoints.DrainDeferredPostResponsePersistence(5000);
        srv.Db.FlushAllPending();

        Assert.Empty(srv.Db.LoadRunDailyReports(sandboxRunId));

        // 4. 注入 1 条带 </script><img onerror=...> 恶意载荷的 PVP 日报，验证离线 HTML 防注入转义
        var xssDay = new RunReportDayDto
        {
            Day = 1,
            CombatType = "PVP",
            Result = "win",
            DurationMs = 8500,
            OpponentName = "Evil</script><img src=x onerror=alert(1)>",
            OpponentHero = "Dooley",
            PlayerHpStart = 300,
            PlayerHpEnd = 220,
            OpponentHpStart = 300,
            OpponentHpEnd = 0,
            ShareCode = archivedRows[0].SummaryJson.Contains("BZR1:") ? "BZR1:test_dummy_code" : "BZR1:test_dummy_code",
            OpponentShareCode = "BZR1:opp_dummy_code",
        };
        srv.Db.SaveRunDailyReport(normalRunId, 1, "PVP", RunReportBuilder.SerializeDailyRecord(xssDay));

        // 5. GET /api/runs/reports/mine
        using (var req = srv.CreatePlannerRequest(HttpMethod.Get, "/api/runs/reports/mine?limit=30", plnA))
        using (var resp = await srv.Http.SendAsync(req))
        {
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var listJson = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!;
            var runs = listJson["runs"]!.AsArray();
            Assert.Contains(runs, r => r!["runId"]!.GetValue<string>() == normalRunId && r["daysRecorded"]!.GetValue<int>() >= 1);
            Assert.DoesNotContain(runs, r => r!["runId"]!.GetValue<string>() == sandboxRunId);
        }

        // 6. GET /api/runs/{runId}/report
        using (var req = srv.CreateBearerRequest(HttpMethod.Get, $"/api/runs/{normalRunId}/report", bearerA))
        using (var resp = await srv.Http.SendAsync(req))
        {
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var repJson = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!;
            Assert.Equal(normalRunId, repJson["runId"]!.GetValue<string>());
            var days = repJson["days"]!.AsArray();
            Assert.True(days.Count >= 2);
            var pveDay = days.First(d => d!["combatType"]!.GetValue<string>() == "PVE")!;
            Assert.StartsWith("BZR1:", pveDay["shareCode"]!.GetValue<string>());
            Assert.True(pveDay["curves"]!["playerDamage"]!.AsArray().Count >= 1);
        }

        // 7. GET /api/runs/{runId}/report.html 与 ?download=1（验证 Content-Disposition、体积、零外链、BZR1:、防 </script> 注入）
        using (var req = srv.CreateBearerRequest(HttpMethod.Get, $"/api/runs/{normalRunId}/report.html", bearerA))
        using (var resp = await srv.Http.SendAsync(req))
        {
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            Assert.Equal("text/html", resp.Content.Headers.ContentType?.MediaType);
            Assert.Null(resp.Content.Headers.ContentDisposition);
            Assert.Contains("default-src 'none'", resp.Headers.GetValues("Content-Security-Policy").First());
        }

        using (var req = srv.CreatePlannerRequest(HttpMethod.Get, $"/api/runs/{normalRunId}/report.html?download=1", plnA))
        using (var resp = await srv.Http.SendAsync(req))
        {
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            Assert.NotNull(resp.Content.Headers.ContentDisposition);
            Assert.Equal("attachment", resp.Content.Headers.ContentDisposition!.DispositionType);
            Assert.Contains($"bazaar-report-{normalRunId}.html", resp.Content.Headers.ContentDisposition!.FileName ?? "");

            byte[] htmlBytes = await resp.Content.ReadAsByteArrayAsync();
            Assert.InRange(htmlBytes.Length, 50 * 1024, 220 * 1024);

            string html = Encoding.UTF8.GetString(htmlBytes);
            // 零外部 HTTP/HTTPS 链接
            Assert.Empty(Regex.Matches(html, @"https?://", RegexOptions.IgnoreCase));
            // 含 BZR1: 离线分享码
            Assert.Contains("BZR1:", html, StringComparison.Ordinal);
            // 防 </script> 注入转义：原始恶意标签绝不可直接出现，且 <script 与 </script> 成对平衡
            Assert.DoesNotContain("Evil</script><img", html, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(@"Evil\u003c/script\u003e", html, StringComparison.OrdinalIgnoreCase);
            int openScripts = Regex.Matches(html, @"<script\b", RegexOptions.IgnoreCase).Count;
            int closeScripts = Regex.Matches(html, @"</script>", RegexOptions.IgnoreCase).Count;
            Assert.True(openScripts >= 1 && openScripts == closeScripts, $"<script> ({openScripts}) 与 </script> ({closeScripts}) 必须严格闭合平衡");
        }

        // 8. 跨账号越权访问必须返回 403 Forbidden
        using (var req = srv.CreateBearerRequest(HttpMethod.Get, $"/api/runs/{normalRunId}/report", bearerB))
        using (var resp = await srv.Http.SendAsync(req))
            Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);

        using (var req = srv.CreatePlannerRequest(HttpMethod.Get, $"/api/runs/{normalRunId}/report.html", plnB))
        using (var resp = await srv.Http.SendAsync(req))
            Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
    }

    // =========================================================================
    // 5. 极简 3D 竞技场：sources、1v1/1v2 simulate、最高红线 1v2 连播零顶档、
    //    三禁五表零污染、DELETE /api/arena/active 与场中 AbandonRunCommand 护档
    // =========================================================================

    [Fact]
    public async Task Arena3D_Sources_Simulate_Gauntlet1v2_ZeroOverwrite_ThreeBans_AndCancelAbandon()
    {
        await using var srv = await FusionTestServer.StartAsync();
        var (bearer, plnToken, acc) = await srv.RegisterAndLoginAsync("ArenaCommander");
        string accountIdD = acc.AccountId.ToString("D");

        var weaponA = PickPlayableItem(srv.Repo, srv.Pool, c =>
            c.CardSize == CardSize.Small && HasPositiveTierAttr(c, "CooldownMax") && HasPositiveTierAttr(c, "DamageAmount"));
        var shieldA = PickPlayableItem(srv.Repo, srv.Pool, c =>
            c.Id != weaponA.Id && c.CardSize == CardSize.Small && HasPositiveTierAttr(c, "CooldownMax") && HasPositiveTierAttr(c, "ShieldApplyAmount"));
        var weaponB = PickPlayableItem(srv.Repo, srv.Pool, c =>
            c.Id != weaponA.Id && c.Id != shieldA.Id && c.CardSize == CardSize.Small && HasPositiveTierAttr(c, "CooldownMax") && HasPositiveTierAttr(c, "DamageAmount"));

        // 准备 1 条已结束历史局 + 1 条编排台方案，便于验证 GET /api/arena/sources 三源聚合
        string histRunId = "hist_" + Guid.NewGuid().ToString("N")[..10];
        var histBoard = new PvpGhostPool.GhostBoard
        {
            BoardId = "hist_b1",
            Day = 3,
            Hero = "Pygmalien",
            Level = 3,
            HealthMax = 750,
            Prestige = 20,
            Items = new List<PvpGhostPool.GhostItem>
            {
                new() { Slot = 0, Width = 1, TemplateId = weaponB.Id, Tier = "Silver" },
            },
        };
        srv.Db.SaveRun(new Persistence.RunRow(
            histRunId, acc.AccountId, EHero.Pygmalien, EPlayMode.Unranked, srv.Pool.DefaultGameModeId,
            3u, 6u, 3u, 1u, 18, 12, 5, ERunState.EndRunDefeat, DateTime.UtcNow.AddMinutes(-20), "{}",
            IsEnded: true, EndedReason: "defeat"));
        srv.Db.SaveRunGhost(histRunId, 3, "faced", histBoard);

        var lineupCreate = srv.LineupStore.CaptureDayBoard(
            accountIdD, lineupId: null, newLineupName: "竞技场测试方案", targetDay: 3, rawBoard: histBoard, sourceType: "custom", selectedModIds: null);
        Assert.True(lineupCreate.Ok, lineupCreate.ErrorMessage);

        // Step 1: 玩家先开一局正常排位局并推进状态（记录原 runId、day、hour、gold 与手牌）
        var (origSid, _, _) = await srv.StartSessionAsync(bearer, EHero.Vanessa, EPlayMode.Ranked);
        var origHandle = SessionRegistry.Get(origSid)!;
        string origRunId = origHandle.Run.RunId;
        var origSession = srv.Sessions.Get(origSid)!;
        await origSession.Gate.WaitAsync();
        try
        {
            var r = origHandle.Run;
            r.Day = 4;
            r.Hour = 2;
            r.Victories = 3;
            r.Defeats = 1;
            r.State = ERunState.Choice;
            r.StartSelectionDone = true;
            r.SetBasePlayerAttribute(EPlayerAttributeType.Gold, 37);
            r.PlayerAttributes[EPlayerAttributeType.Gold] = 37;
            ClearPlayerAndSelectionCards(r);
            AddItemToRun(r, srv.Repo, srv.Pool, weaponA, ETier.Gold, EInventorySection.Hand, EContainerSocketId.Socket_2, "orig_item_1");
            AddItemToRun(r, srv.Repo, srv.Pool, shieldA, ETier.Silver, EInventorySection.Hand, EContainerSocketId.Socket_4, "orig_item_2");
            r.PublishPublicSummary();
            srv.Db.SaveRun(new Persistence.RunRow(
                r.RunId, acc.AccountId, r.Hero, r.PlayMode, r.GameModeId,
                r.Day, r.Hour, r.Victories, r.Defeats,
                r.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Prestige, 20),
                37, r.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Income, 5),
                r.State, DateTime.UtcNow, RunSnapshotSerializer.Serialize(r, startSelectionDone: true)));
        }
        finally
        {
            origSession.Gate.Release();
        }
        srv.Db.FlushAllPending();

        // A. GET /api/arena/sources：聚合当前局、历史局、编排方案且均含 BZR1:
        using (var req = srv.CreatePlannerRequest(HttpMethod.Get, "/api/arena/sources", plnToken))
        using (var resp = await srv.Http.SendAsync(req))
        {
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var src = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!;
            Assert.Equal(origRunId, src["activeRun"]!["runId"]!.GetValue<string>());
            Assert.StartsWith("BZR1:", src["activeRun"]!["shareCode"]!.GetValue<string>());
            Assert.NotEmpty(src["historyRuns"]!.AsArray());
            Assert.Contains(src["historyRuns"]!.AsArray(), h => h!["runId"]!.GetValue<string>() == histRunId);
            var lineups = src["lineups"]!.AsArray();
            Assert.NotEmpty(lineups);
            Assert.StartsWith("BZR1:", lineups[0]!["shareCode"]!.GetValue<string>());
        }

        // 构造 Side A（2 张卡，方便测开战前拖拽换位）与 2 位对手（1v2 车轮连播）
        var sideASpec = new
        {
            name = "我方精锐",
            hero = "Vanessa",
            day = 4,
            level = 4,
            healthMax = 900,
            items = new object[]
            {
                new { templateId = weaponA.Id, socket = 0, size = "Small", tier = "Gold" },
                new { templateId = shieldA.Id, socket = 1, size = "Small", tier = "Silver" },
            },
            skills = Array.Empty<object>(),
        };
        var opp1Spec = new
        {
            name = "一号靶子",
            hero = "Dooley",
            day = 4,
            level = 4,
            healthMax = 650,
            items = new object[]
            {
                new { templateId = weaponB.Id, socket = 0, size = "Small", tier = "Bronze" },
            },
            skills = Array.Empty<object>(),
        };
        var opp2Spec = new
        {
            name = "二号守关",
            hero = "Pygmalien",
            day = 4,
            level = 4,
            healthMax = 750,
            items = new object[]
            {
                new { templateId = weaponB.Id, socket = 2, size = "Small", tier = "Silver" },
                new { templateId = shieldA.Id, socket = 3, size = "Small", tier = "Bronze" },
            },
            skills = Array.Empty<object>(),
        };

        // B. POST /api/arena/simulate：1v1 与 1v2（各 100 场）
        using (var req1v1 = srv.CreateBearerRequest(HttpMethod.Post, "/api/arena/simulate", bearer, new
        {
            sideA = sideASpec,
            opponents = new[] { opp1Spec },
            simulations = 100,
        }))
        using (var resp = await srv.Http.SendAsync(req1v1))
        {
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var sim1 = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!;
            Assert.True(sim1["ok"]!.GetValue<bool>());
            Assert.Equal(100, sim1["simulations"]!.GetValue<int>());
            Assert.InRange(sim1["overallWinRate"]!.GetValue<double>(), 0.0, 1.0);
            var r0 = Assert.Single(sim1["results"]!.AsArray())!;
            Assert.Equal(100, r0["wins"]!.GetValue<int>() + r0["losses"]!.GetValue<int>() + r0["draws"]!.GetValue<int>());
            Assert.True(r0["sideADamageCurve"]!.AsArray().Count >= 20);
            Assert.True(r0["sideBDamageCurve"]!.AsArray().Count >= 20);
            Assert.NotEmpty(r0["sideACardStats"]!.AsArray());
            Assert.NotNull(r0["synergyEdges"]);
        }

        using (var req1v2 = srv.CreatePlannerRequest(HttpMethod.Post, "/api/arena/simulate", plnToken, new
        {
            sideA = sideASpec,
            opponents = new[] { opp1Spec, opp2Spec },
            simulations = 100,
        }))
        using (var resp = await srv.Http.SendAsync(req1v2))
        {
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var sim2 = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!;
            Assert.True(sim2["ok"]!.GetValue<bool>());
            Assert.Equal(100, sim2["simulations"]!.GetValue<int>());
            var resArr = sim2["results"]!.AsArray();
            Assert.Equal(2, resArr.Count);
            double expectedAvg = (resArr[0]!["winRate"]!.GetValue<double>() + resArr[1]!["winRate"]!.GetValue<double>()) / 2.0;
            Assert.InRange(Math.Abs(sim2["overallWinRate"]!.GetValue<double>() - expectedAvg), 0.0, 0.005);
        }

        // 记录竞技场开打前 5 张核心持久化表基线计数
        long baseGhosts = srv.QueryScalarInt64("SELECT COUNT(*) FROM pvp_ghosts;");
        long baseLeaderboards = srv.QueryScalarInt64("SELECT COUNT(*) FROM mode_leaderboards;");
        long baseReplays = srv.QueryScalarInt64("SELECT COUNT(*) FROM match_history_and_replays;");
        long baseReports = srv.QueryScalarInt64("SELECT COUNT(*) FROM run_daily_reports;");
        long baseCareerRuns = srv.QueryScalarInt64("SELECT runs_completed + victories + defeats + best_day FROM accounts WHERE account_id = $id;", ("$id", accountIdD));

        // Step 2: 调 POST /api/arena/launch-3d 装载 1v2 车轮连播
        string arenaSid;
        using (var req = srv.CreatePlannerRequest(HttpMethod.Post, "/api/arena/launch-3d", plnToken, new
        {
            sideA = sideASpec,
            opponents = new[] { opp1Spec, opp2Spec },
        }))
        using (var resp = await srv.Http.SendAsync(req))
        {
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var launchJson = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!;
            Assert.True(launchJson["ok"]!.GetValue<bool>());
            arenaSid = launchJson["arenaSid"]!.GetValue<string>();
            Assert.StartsWith("arena_", arenaSid);
            Assert.Equal(2, launchJson["totalRounds"]!.GetValue<int>());
            Assert.Equal(origRunId, launchJson["preservedActiveRunId"]!.GetValue<string>());
        }

        using (var req = srv.CreateBearerRequest(HttpMethod.Get, "/api/arena/active", bearer))
        using (var resp = await srv.Http.SendAsync(req))
        {
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var act = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!;
            Assert.True(act["active"]!.GetValue<bool>());
            Assert.Equal(arenaSid, act["arenaSid"]!.GetValue<string>());
            Assert.Equal(origRunId, act["preservedActiveRunId"]!.GetValue<string>());
        }

        // Step 3: 调 POST /sessions 拿到 arena_ 会话与合法 Choice 启动包（含 CardDealt 满足 HasCardsToReveal()）
        var (gotArenaSid, arenaRid, bootMsg) = await srv.StartSessionAsync(bearer, EHero.Vanessa, EPlayMode.Ranked);
        Assert.Equal(arenaSid, gotArenaSid);
        var bootAgg = Assert.IsType<NetMessageAggregate>(bootMsg);
        var bootInit = bootAgg.Messages.OfType<NetMessageRunInitialized>().Single();
        var bootSync = bootAgg.Messages.OfType<NetMessageGameStateSync>().Single();
        var bootSim = bootAgg.Messages.OfType<NetMessageGameSim>().Single();
        Assert.Equal(arenaSid, bootInit.RunId);
        Assert.Equal(ERunState.Choice, bootSync.Data.CurrentState!.StateName);
        var round1Dealt = bootSim.Data.Events.OfType<GameSimEventCardDealt>()
            .FirstOrDefault(e => e.Type == ECardType.PvpEncounter);
        Assert.NotNull(round1Dealt);

        var firstPlayerItem = bootSync.Data.Cards.First(c => c.Owner == ECombatantId.Player && c.Type == ECardType.Item);
        EContainerSocketId targetMoveSocket = EContainerSocketId.Socket_7;

        // Step 4: 开战前 MoveItemCommand 拖拽换位 + 第 1 场 SelectEncounterCommand
        var (moveStatus, ridAfterMove, moveMsg) = await srv.SendCommandAsync(
            bearer, arenaSid, arenaRid,
            new MoveItemCommand
            {
                InstanceId = new InstanceId(firstPlayerItem.InstanceId),
                Section = EInventorySection.Hand,
                TargetSockets = new List<EContainerSocketId> { targetMoveSocket },
            });
        Assert.Equal(HttpStatusCode.OK, moveStatus);
        var moveAgg = Assert.IsType<NetMessageAggregate>(moveMsg);
        var moveSim = moveAgg.Messages.OfType<NetMessageGameSim>().Single();
        Assert.Contains(moveSim.Data.Events.OfType<GameSimEventCardMoved>(),
            ev => ev.InstanceId == firstPlayerItem.InstanceId && ev.ToSocket == targetMoveSocket);

        var (r1Status, ridAfterR1, r1Msg) = await srv.SendCommandAsync(
            bearer, arenaSid, ridAfterMove,
            new SelectEncounterCommand { InstanceId = new InstanceId(round1Dealt!.InstanceId) });
        Assert.Equal(HttpStatusCode.OK, r1Status);
        var r1Agg = Assert.IsType<NetMessageAggregate>(r1Msg);
        Assert.Equal(3, r1Agg.Messages.Count);
        var r1Spawn = Assert.IsType<NetMessageGameSim>(r1Agg.Messages[0]);
        var r1Combat = Assert.IsType<NetMessageCombatSim>(r1Agg.Messages[1]);
        var r1Despawn = Assert.IsType<NetMessageGameSim>(r1Agg.Messages[2]);

        // 回归守卫（3D 竞技场 Bug #4）：对齐 RunEngine 官方 PvP 生命周期，防止第 1 轮头像僵尸滞留遮挡第 2 轮
        Assert.Contains(r1Spawn.Data.Events.OfType<GameSimEventCardPurchased>(),
            p => p.InstanceId == round1Dealt.InstanceId && p.LeftSocketId == null);
        Assert.DoesNotContain(r1Spawn.Data.Events.OfType<GameSimEventCardDisposed>(),
            d => d.InstanceId == round1Dealt.InstanceId);
        Assert.True(r1Spawn.Data.Cards.ContainsKey(round1Dealt.InstanceId));
        var r1EncPlacement = r1Spawn.Data.Cards[round1Dealt.InstanceId].Placement;
        Assert.NotNull(r1EncPlacement);
        Assert.Null(r1EncPlacement!.Owner);
        Assert.Null(r1EncPlacement.Section);
        Assert.Null(r1EncPlacement.Socket);
        Assert.Empty(r1Spawn.Data.CurrentState!.SelectionSet);
        Assert.Equal(round1Dealt.TemplateId, r1Spawn.Data.CurrentState.CurrentEncounterId);
        Assert.Contains(r1Spawn.Data.Events.OfType<GameSimEventStateTransitioned>(),
            e => e.ToState == ERunState.PVPCombat && e.CurrentEncounterId == round1Dealt.TemplateId);

        Assert.NotNull(r1Combat.Data);

        Assert.Contains(r1Despawn.Data.Events.OfType<GameSimEventCardDisposed>(),
            d => d.InstanceId == round1Dealt.InstanceId);
        Assert.False(r1Despawn.Data.Cards.ContainsKey(round1Dealt.InstanceId));
        var round2Dealt = r1Despawn.Data.Events.OfType<GameSimEventCardDealt>()
            .FirstOrDefault(e => e.Type == ECardType.PvpEncounter);
        Assert.NotNull(round2Dealt);
        Assert.NotEqual(round1Dealt.InstanceId, round2Dealt!.InstanceId);
        Assert.Null(r1Despawn.Data.CurrentState!.CurrentEncounterId);
        Assert.Equal([round2Dealt.InstanceId], r1Despawn.Data.CurrentState.SelectionSet);
        Assert.Equal(EHero.Pygmalien, r1Despawn.Data.CurrentState.PvpOpponent?.Hero);
        Assert.Contains(r1Despawn.Data.Events.OfType<GameSimEventStateTransitioned>(),
            e => e.ToState == ERunState.Choice && e.CurrentEncounterId == null);

        // Step 5: 第 2 场 SelectEncounterCommand -> 标准三段包 + 终局事件 + 自动清理 ArenaSessionStore
        var (r2Status, _, r2Msg) = await srv.SendCommandAsync(
            bearer, arenaSid, ridAfterR1,
            new SelectEncounterCommand { InstanceId = new InstanceId(round2Dealt.InstanceId) });
        Assert.Equal(HttpStatusCode.OK, r2Status);
        var r2Agg = Assert.IsType<NetMessageAggregate>(r2Msg);
        Assert.Equal(3, r2Agg.Messages.Count);
        var r2Spawn = Assert.IsType<NetMessageGameSim>(r2Agg.Messages[0]);
        Assert.IsType<NetMessageCombatSim>(r2Agg.Messages[1]);
        var r2Despawn = Assert.IsType<NetMessageGameSim>(r2Agg.Messages[2]);
        Assert.Contains(r2Spawn.Data.Events.OfType<GameSimEventCardPurchased>(),
            p => p.InstanceId == round2Dealt.InstanceId && p.LeftSocketId == null);
        Assert.DoesNotContain(r2Spawn.Data.Events.OfType<GameSimEventCardDisposed>(),
            d => d.InstanceId == round2Dealt.InstanceId);
        Assert.True(r2Spawn.Data.Cards.ContainsKey(round2Dealt.InstanceId));
        Assert.Contains(r2Spawn.Data.Events.OfType<GameSimEventStateTransitioned>(),
            e => e.ToState == ERunState.PVPCombat && e.CurrentEncounterId == round2Dealt.TemplateId);
        Assert.Contains(r2Despawn.Data.Events.OfType<GameSimEventCardDisposed>(),
            d => d.InstanceId == round2Dealt.InstanceId);
        Assert.False(r2Despawn.Data.Cards.ContainsKey(round2Dealt.InstanceId));
        var runCompleted = Assert.Single(r2Despawn.Data.Events.OfType<GameSimEventRunCompleted>());
        Assert.Equal(0, runCompleted.Rewards.XpEarned);
        Assert.Equal(0, runCompleted.Rewards.ChestCount);

        using (var req = srv.CreateBearerRequest(HttpMethod.Get, "/api/arena/active", bearer))
        using (var resp = await srv.Http.SendAsync(req))
        {
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var actAfter = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!;
            Assert.False(actAfter["active"]!.GetValue<bool>());
        }

        // Step 6: 最高红线铁律核验 —— 原排位局 100% 完好未覆盖、5 张表零竞技场污染
        GameServerEndpoints.DrainDeferredPostResponsePersistence(5000);
        srv.Db.FlushAllPending();

        Assert.Equal(0, srv.QueryScalarInt64("SELECT COUNT(*) FROM runs WHERE run_id LIKE 'arena_%';"));
        var origRow = srv.Db.LoadRun(origRunId);
        Assert.NotNull(origRow);
        Assert.False(origRow!.IsEnded);
        Assert.Equal(4u, origRow.Day);
        Assert.Equal(2u, origRow.Hour);
        Assert.Equal(37, origRow.Gold);
        Assert.Equal(EPlayMode.Ranked, origRow.PlayMode);

        using (var req = srv.CreateBearerRequest(HttpMethod.Get, "/runs/active/summary", bearer))
        using (var resp = await srv.Http.SendAsync(req))
        {
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var sum = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!;
            Assert.True((sum["HasActiveRun"] ?? sum["hasActiveRun"])!.GetValue<bool>());
            Assert.Equal(4, (sum["Day"] ?? sum["day"])!.GetValue<int>());
            Assert.Equal(2, (sum["Hour"] ?? sum["hour"])!.GetValue<int>());
            Assert.Equal("Ranked", (sum["PlayMode"] ?? sum["playMode"])!.GetValue<string>());
        }

        // 再次 POST /sessions 续玩必须无缝恢复原排位局（非 arena_、同 runId、手牌与金币 100% 完好）
        var (resumedSid, _, resumedMsg) = await srv.StartSessionAsync(bearer, EHero.Vanessa, EPlayMode.Ranked);
        Assert.False(ArenaSessionStore.IsArenaSid(resumedSid));
        var resumedAgg = Assert.IsType<NetMessageAggregate>(resumedMsg);
        var resumedInit = resumedAgg.Messages.OfType<NetMessageRunInitialized>().Single();
        var resumedSync = resumedAgg.Messages.OfType<NetMessageGameStateSync>().Single();
        Assert.Equal(origRunId, resumedInit.RunId);
        Assert.Equal(4u, resumedSync.Data.Run.Day);
        Assert.Equal(2u, resumedSync.Data.Run.Hour);
        Assert.Equal(37, resumedSync.Data.Player.Attributes[EPlayerAttributeType.Gold]);
        Assert.Contains(resumedSync.Data.Cards, c => c.InstanceId == "orig_item_1");
        Assert.Contains(resumedSync.Data.Cards, c => c.InstanceId == "orig_item_2");

        // 五表零污染铁律
        Assert.Equal(baseGhosts, srv.QueryScalarInt64("SELECT COUNT(*) FROM pvp_ghosts;"));
        Assert.Equal(baseLeaderboards, srv.QueryScalarInt64("SELECT COUNT(*) FROM mode_leaderboards;"));
        Assert.Equal(baseReplays, srv.QueryScalarInt64("SELECT COUNT(*) FROM match_history_and_replays;"));
        Assert.Equal(baseReports, srv.QueryScalarInt64("SELECT COUNT(*) FROM run_daily_reports;"));
        Assert.Equal(baseCareerRuns, srv.QueryScalarInt64("SELECT runs_completed + victories + defeats + best_day FROM accounts WHERE account_id = $id;", ("$id", accountIdD)));

        // Step 7a: DELETE /api/arena/active 取消待执行队列 100% 保护原局
        using (var req = srv.CreateBearerRequest(HttpMethod.Post, "/api/arena/launch-3d", bearer, new { sideA = sideASpec, opponents = new[] { opp1Spec, opp2Spec } }))
        using (var resp = await srv.Http.SendAsync(req))
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        using (var req = srv.CreateBearerRequest(HttpMethod.Delete, "/api/arena/active", bearer))
        using (var resp = await srv.Http.SendAsync(req))
        {
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var delJson = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!;
            Assert.True(delJson["removed"]!.GetValue<bool>());
        }

        Assert.False(srv.Db.LoadRun(origRunId)!.IsEnded);

        // Step 7b: 场中 AbandonRunCommand 提前退出同样 100% 保护原局并自动清理队列
        string arenaSid2;
        using (var req = srv.CreateBearerRequest(HttpMethod.Post, "/api/arena/launch-3d", bearer, new { sideA = sideASpec, opponents = new[] { opp1Spec, opp2Spec } }))
        using (var resp = await srv.Http.SendAsync(req))
        {
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            arenaSid2 = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!["arenaSid"]!.GetValue<string>();
        }

        var (gotArenaSid2, arenaRid2, _) = await srv.StartSessionAsync(bearer, EHero.Vanessa, EPlayMode.Ranked);
        Assert.Equal(arenaSid2, gotArenaSid2);
        var (abStatus, _, abMsg) = await srv.SendCommandAsync(bearer, arenaSid2, arenaRid2, new AbandonRunCommand());
        Assert.Equal(HttpStatusCode.OK, abStatus);
        var abAgg = Assert.IsType<NetMessageAggregate>(abMsg);
        var abCompleted = Assert.Single(abAgg.Messages.OfType<NetMessageGameSim>().Single().Data.Events.OfType<GameSimEventRunCompleted>());
        Assert.Equal(0, abCompleted.Rewards.XpEarned);

        using (var req = srv.CreateBearerRequest(HttpMethod.Get, "/api/arena/active", bearer))
        using (var resp = await srv.Http.SendAsync(req))
            Assert.False(JsonNode.Parse(await resp.Content.ReadAsStringAsync())!["active"]!.GetValue<bool>());

        var (resumedAfterAbandonSid, _, resumedAfterAbandonMsg) = await srv.StartSessionAsync(bearer, EHero.Vanessa, EPlayMode.Ranked);
        Assert.False(ArenaSessionStore.IsArenaSid(resumedAfterAbandonSid));
        Assert.Equal(origRunId, Assert.IsType<NetMessageAggregate>(resumedAfterAbandonMsg).Messages.OfType<NetMessageRunInitialized>().Single().RunId);
        Assert.False(srv.Db.LoadRun(origRunId)!.IsEnded);
    }

    // =========================================================================
    // 6. 随机英雄排除名单：保活、连续 15 次定向 100% 抽中、全排除优雅回退
    // =========================================================================

    [Fact]
    public async Task ExcludedRandomHeroes_PersistenceAcrossPresetModeApplyRules_DeterministicDraw_AndAllExcludedFallback()
    {
        await using var srv = await FusionTestServer.StartAsync();
        var (bearer, plnToken, _) = await srv.RegisterAndLoginAsync("RandomHeroTester");

        // 1. PUT /custom-rules/me 保存 excludedRandomHeroes
        var initialExcluded = new[] { "Pygmalien", "Dooley", "Mak" };
        using (var req = srv.CreateBearerRequest(HttpMethod.Put, "/custom-rules/me", bearer, new
        {
            excludedRandomHeroes = initialExcluded,
        }))
        using (var resp = await srv.Http.SendAsync(req))
        {
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var json = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!;
            var arr = json["excludedRandomHeroes"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
            Assert.Equal(3, arr.Count);
            Assert.Contains("Pygmalien", arr);
            Assert.Contains("Dooley", arr);
            Assert.Contains("Mak", arr);
        }

        // 2. 老客户端 PUT /custom-rules/me（不含 excludedRandomHeroes 字段）必须保活
        using (var req = srv.CreateBearerRequest(HttpMethod.Put, "/custom-rules/me", bearer, new
        {
            startingGoldBonus = 5,
        }))
        using (var resp = await srv.Http.SendAsync(req))
        {
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var arr = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!["excludedRandomHeroes"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
            Assert.Equal(3, arr.Count);
        }

        // 3. POST /custom-rules/me/preset/EnhancedFun 保活
        using (var req = srv.CreateBearerRequest(HttpMethod.Post, "/custom-rules/me/preset/EnhancedFun", bearer, new { }))
        using (var resp = await srv.Http.SendAsync(req))
        {
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var arr = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!["rules"]!["excludedRandomHeroes"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
            Assert.Equal(3, arr.Count);
        }

        // 4. POST /custom-rules/me/mode/EndlessTower 保活
        using (var req = srv.CreateBearerRequest(HttpMethod.Post, "/custom-rules/me/mode/EndlessTower", bearer, new { }))
        using (var resp = await srv.Http.SendAsync(req))
        {
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var arr = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!["rules"]!["excludedRandomHeroes"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
            Assert.Equal(3, arr.Count);
        }

        // 5. POST /api/planner/apply-rules（缺省 excludedRandomHeroes）保活
        using (var req = srv.CreatePlannerRequest(HttpMethod.Post, "/api/planner/apply-rules", plnToken, new
        {
            customSeedText = "S3KZ9QW1",
        }))
        using (var resp = await srv.Http.SendAsync(req))
        {
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var arr = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!["rules"]!["excludedRandomHeroes"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
            Assert.Equal(3, arr.Count);
        }

        // 切回标准模式避免特殊模式影响快速开局
        using (var req = srv.CreateBearerRequest(HttpMethod.Post, "/custom-rules/me/mode/Standard", bearer, new { }))
        using (var resp = await srv.Http.SendAsync(req))
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        // 6. 仅保留 1 个允许英雄（Mak），连续 15 次以 EHero.Common 随机开局必须 100% 抽中 Mak
        var excludeAllButMak = HeroNames.PlayableHeroes
            .Where(h => !string.Equals(h, "Mak", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        using (var req = srv.CreatePlannerRequest(HttpMethod.Post, "/api/planner/apply-rules", plnToken, new
        {
            excludedRandomHeroes = excludeAllButMak,
        }))
        using (var resp = await srv.Http.SendAsync(req))
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        for (int i = 0; i < 15; i++)
        {
            var (sid, rid, bootMsg) = await srv.StartSessionAsync(bearer, EHero.Common, EPlayMode.Unranked);
            var agg = Assert.IsType<NetMessageAggregate>(bootMsg);
            var sync = agg.Messages.OfType<NetMessageGameStateSync>().Single();
            Assert.Equal(EHero.Mak, sync.Data.Player.Hero);

            // 立即投降以便下一轮开启全新对局
            var (abSt, _, _) = await srv.SendCommandAsync(bearer, sid, rid, new AbandonRunCommand());
            Assert.Equal(HttpStatusCode.OK, abSt);
        }

        // 7. 全排除时优雅回退至合法可玩英雄，绝不报错
        using (var req = srv.CreateBearerRequest(HttpMethod.Put, "/custom-rules/me", bearer, new
        {
            excludedRandomHeroes = HeroNames.PlayableHeroes,
        }))
        using (var resp = await srv.Http.SendAsync(req))
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        var (fbSid, fbRid, fbMsg) = await srv.StartSessionAsync(bearer, EHero.Common, EPlayMode.Unranked);
        var fbSync = Assert.IsType<NetMessageAggregate>(fbMsg).Messages.OfType<NetMessageGameStateSync>().Single();
        Assert.NotEqual(EHero.Common, fbSync.Data.Player.Hero);
        Assert.Contains(fbSync.Data.Player.Hero.ToString(), HeroNames.PlayableHeroes, StringComparer.OrdinalIgnoreCase);
        await srv.SendCommandAsync(bearer, fbSid, fbRid, new AbandonRunCommand());
    }

    // =========================================================================
    // 公共测试辅助
    // =========================================================================

    private static async Task AssertSseFirstStateFrameAsync(
        HttpClient http,
        string url,
        string authHeaderName,
        string authHeaderValue,
        string expectedRunId)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation(authHeaderName, authHeaderValue);

        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal("text/event-stream", resp.Content.Headers.ContentType?.MediaType);

        await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        string? eventName = null;
        string? dataJson = null;
        while (!cts.IsCancellationRequested)
        {
            string? line = await reader.ReadLineAsync(cts.Token);
            if (line == null) break;
            if (line.StartsWith("event:", StringComparison.Ordinal))
                eventName = line["event:".Length..].Trim();
            else if (line.StartsWith("data:", StringComparison.Ordinal))
                dataJson = line["data:".Length..].Trim();
            else if (line.Length == 0 && !string.IsNullOrEmpty(dataJson))
                break;
        }

        Assert.Equal("state", eventName);
        Assert.False(string.IsNullOrWhiteSpace(dataJson));
        var payload = JsonNode.Parse(dataJson!)!;
        Assert.True(payload["hasActiveRun"]!.GetValue<bool>());
        Assert.Equal(expectedRunId, payload["runId"]!.GetValue<string>());
    }

    private static CardTemplate PickPlayableItem(GameDataRepository repo, CardPool pool, Func<CardTemplate, bool> predicate)
    {
        var hit = repo.AllItems.FirstOrDefault(c =>
            pool.IsAssetValid(c.Id) &&
            !MonsterPool.IsBlockedDebugOrBlankArtSkill(c) &&
            !(c.InternalName ?? "").Contains("[DEBUG]", StringComparison.OrdinalIgnoreCase) &&
            predicate(c));
        Assert.NotNull(hit);
        return hit!;
    }

    private static bool HasPositiveTierAttr(CardTemplate tpl, string attrKey)
    {
        if (tpl.Tiers == null) return false;
        foreach (var td in tpl.Tiers.Values)
        {
            if (td.Attributes != null && td.Attributes.TryGetValue(attrKey, out double v) && v > 0)
                return true;
        }
        return false;
    }

    private static List<(CardTemplate EncounterTemplate, BazaarCore.Models.MonsterTemplate Monster)> ResolveRealMonsterEncounters(
        GameDataRepository repo,
        CardPool pool,
        int count)
    {
        var list = new List<(CardTemplate, BazaarCore.Models.MonsterTemplate)>();
        var seenMonsterIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var tpl in repo.CardsById.Values)
        {
            if (!string.Equals(tpl.Type, "CombatEncounter", StringComparison.OrdinalIgnoreCase)) continue;
            if (!Guid.TryParse(tpl.Id, out _)) continue;
            if (string.Equals(tpl.Id, ShopEngine.Hour6PvpCardId, StringComparison.OrdinalIgnoreCase)) continue;

            string? mtId = tpl.CombatantType?.MonsterTemplateId;
            if (string.IsNullOrWhiteSpace(mtId))
                continue;
            if (!repo.MonstersById.TryGetValue(mtId, out var monster) || monster == null)
                continue;
            if (MonsterPool.IsExcludedDevOrTestMonsterName(monster.InternalName))
                continue;
            if (!seenMonsterIds.Add(monster.Id))
                continue;

            list.Add((tpl, monster));
            if (list.Count >= count)
                break;
        }
        return list;
    }

    private static (CardTemplate? ParcelTemplate, string? TargetEncounterId) FindRealParcelWithTargetEncounter(GameDataRepository repo)
    {
        foreach (var tpl in repo.AllItems)
        {
            if (tpl.Abilities == null) continue;
            string? found = null;
            void Walk(RuleNode? node, int depth)
            {
                if (node == null || depth > 10 || found != null) return;
                if (string.Equals(node.Type, "TRunConditionalCurrentEncounter", StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrWhiteSpace(node.EncounterId) && Guid.TryParse(node.EncounterId, out _))
                    {
                        found = node.EncounterId.Trim();
                        return;
                    }
                    if (node.EncounterIds != null)
                    {
                        foreach (var eid in node.EncounterIds)
                        {
                            if (!string.IsNullOrWhiteSpace(eid) && Guid.TryParse(eid, out _))
                            {
                                found = eid.Trim();
                                return;
                            }
                        }
                    }
                    foreach (var cond in node.GetConditionList(GameDatabaseLoader.JsonOptions))
                    {
                        if (string.Equals(cond.Type, "TCardConditionalId", StringComparison.OrdinalIgnoreCase) && cond.IsNot != true)
                        {
                            if (!string.IsNullOrWhiteSpace(cond.Id) && Guid.TryParse(cond.Id, out _))
                            {
                                found = cond.Id.Trim();
                                return;
                            }
                            if (cond.Ids != null)
                            {
                                foreach (var cid in cond.Ids)
                                {
                                    if (!string.IsNullOrWhiteSpace(cid) && Guid.TryParse(cid, out _))
                                    {
                                        found = cid.Trim();
                                        return;
                                    }
                                }
                            }
                        }
                    }
                }
                if (node.Prerequisites != null)
                    foreach (var p in node.Prerequisites) Walk(p, depth + 1);
                foreach (var c in node.GetConditionList(GameDatabaseLoader.JsonOptions)) Walk(c, depth + 1);
                Walk(node.Subject, depth + 1);
                Walk(node.Target, depth + 1);
            }

            foreach (var ab in tpl.Abilities.Values)
            {
                if (ab == null) continue;
                if (ab.Prerequisites != null)
                    foreach (var p in ab.Prerequisites) Walk(p, 0);
                Walk(ab.Trigger, 0);
                Walk(ab.Action, 0);
                if (found != null) break;
            }

            if (found != null)
                return (tpl, found);
        }
        return (null, null);
    }

    private static void ClearPlayerAndSelectionCards(RunState run)
    {
        run.SelectionSet.Clear();
        run.Cards.Clear();
        run.HandGrid.Cards.Clear();
        run.StashGrid.Cards.Clear();
    }

    private static RunState.CardEntry AddItemToRun(
        RunState run,
        GameDataRepository repo,
        CardPool pool,
        CardTemplate tpl,
        ETier tier,
        EInventorySection section,
        EContainerSocketId socket,
        string instanceId)
    {
        var core = new CardInstance(tpl, ShopEngine.ToCoreTier(tier), null, instanceId)
        {
            StartSlot = (int)socket,
        };
        var entry = new RunState.CardEntry
        {
            InstanceId = instanceId,
            TemplateId = Guid.Parse(tpl.Id),
            Type = ECardType.Item,
            Size = ShopEngine.ParseSize(tpl.Size),
            Tier = tier,
            Owner = ECombatantId.Player,
            Section = section,
            Socket = socket,
            State = ECardState.Alive,
            CoreCard = core,
        };
        RunState.PopulateMetaFromTemplate(entry, pool.Get(tpl.Id), tpl);
        run.SyncEntryFromCoreCardAndDiff(entry, repo.GameMode.StandardPrices, emitAuraRefreshEvent: false);
        run.Cards[instanceId] = entry;
        if (section == EInventorySection.Hand)
            run.HandGrid.TryPlaceOrShift(core, (int)socket);
        else if (section == EInventorySection.Stash)
            run.StashGrid.TryPlaceOrShift(core, (int)socket);
        return entry;
    }

    private static RunState.CardEntry AddSyntheticItemToRun(
        RunState run,
        GameDataRepository repo,
        CardTemplate tpl,
        ETier tier,
        EInventorySection section,
        EContainerSocketId socket,
        string instanceId)
    {
        var core = new CardInstance(tpl, ShopEngine.ToCoreTier(tier), null, instanceId)
        {
            StartSlot = (int)socket,
        };
        var entry = new RunState.CardEntry
        {
            InstanceId = instanceId,
            TemplateId = Guid.Parse(tpl.Id),
            Type = ECardType.Item,
            Size = ShopEngine.ParseSize(tpl.Size),
            Tier = tier,
            Owner = ECombatantId.Player,
            Section = section,
            Socket = socket,
            State = ECardState.Alive,
            CoreCard = core,
        };
        run.SyncEntryFromCoreCardAndDiff(entry, repo.GameMode.StandardPrices, emitAuraRefreshEvent: false);
        run.Cards[instanceId] = entry;
        if (section == EInventorySection.Hand)
            run.HandGrid.TryPlaceOrShift(core, (int)socket);
        else if (section == EInventorySection.Stash)
            run.StashGrid.TryPlaceOrShift(core, (int)socket);
        return entry;
    }

    private static CardTemplate BuildSyntheticPassiveAuraItemTemplate(string name, string activeIn, double bonusDamage)
    {
        string actionJson = """{"$type":"TAuraActionCardModifyAttribute","AttributeType":"DamageAmount","Operation":"Add","Value":{"$type":"TFixedValue","Value":__BONUS__},"Target":{"$type":"TTargetCardSection","TargetSection":"SelfHand"}}"""
            .Replace("__BONUS__", bonusDamage.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
        var action = JsonSerializer.Deserialize<RuleNode>(actionJson, GameDatabaseLoader.JsonOptions)!;
        return new CardTemplate
        {
            Id = Guid.NewGuid().ToString("D"),
            InternalName = name,
            Type = "Item",
            Size = "Small",
            StartingTier = "Bronze",
            Tiers = new Dictionary<string, TierData>
            {
                ["Bronze"] = new TierData
                {
                    Attributes = new Dictionary<string, double> { ["CooldownMax"] = 0 },
                    AuraIds = ["0"],
                },
            },
            Auras = new Dictionary<string, AuraDefinition>
            {
                ["0"] = new AuraDefinition
                {
                    Id = "0",
                    ActiveIn = activeIn,
                    Action = action,
                },
            },
        };
    }

    private static CardTemplate BuildSyntheticWeakShieldTemplate(string name, double shield, double cooldownMs = 12000)
    {
        var trigger = JsonSerializer.Deserialize<RuleNode>(
            """{"$type":"TTriggerOnCardFired"}""",
            GameDatabaseLoader.JsonOptions)!;
        var action = JsonSerializer.Deserialize<RuleNode>(
            """{"$type":"TActionPlayerShieldApply","Target":{"$type":"TTargetPlayerRelative","TargetMode":"Self"}}""",
            GameDatabaseLoader.JsonOptions)!;
        return new CardTemplate
        {
            Id = Guid.NewGuid().ToString("D"),
            InternalName = name,
            Type = "Item",
            Size = "Small",
            StartingTier = "Bronze",
            Tags = ["Apparel"],
            Tiers = new Dictionary<string, TierData>
            {
                ["Bronze"] = new TierData
                {
                    Attributes = new Dictionary<string, double>
                    {
                        ["CooldownMax"] = cooldownMs,
                        ["ShieldApplyAmount"] = shield,
                    },
                    AbilityIds = ["0"],
                },
            },
            Abilities = new Dictionary<string, AbilityDefinition>
            {
                ["0"] = new AbilityDefinition
                {
                    Id = "0",
                    ActiveIn = "HandOnly",
                    Trigger = trigger,
                    Action = action,
                },
            },
        };
    }

    private static CardTemplate BuildSyntheticWeaponTemplate(string name, double damage, double cooldownMs = 4000)
    {
        var trigger = JsonSerializer.Deserialize<RuleNode>(
            """{"$type":"TTriggerOnCardFired"}""",
            GameDatabaseLoader.JsonOptions)!;
        var action = JsonSerializer.Deserialize<RuleNode>(
            """{"$type":"TActionPlayerDamage","Target":{"$type":"TTargetPlayerRelative","TargetMode":"Opponent"}}""",
            GameDatabaseLoader.JsonOptions)!;
        return new CardTemplate
        {
            Id = Guid.NewGuid().ToString("D"),
            InternalName = name,
            Type = "Item",
            Size = "Small",
            StartingTier = "Bronze",
            Tags = ["Weapon"],
            Tiers = new Dictionary<string, TierData>
            {
                ["Bronze"] = new TierData
                {
                    Attributes = new Dictionary<string, double>
                    {
                        ["CooldownMax"] = cooldownMs,
                        ["DamageAmount"] = damage,
                    },
                    AbilityIds = ["0"],
                },
            },
            Abilities = new Dictionary<string, AbilityDefinition>
            {
                ["0"] = new AbilityDefinition
                {
                    Id = "0",
                    ActiveIn = "HandOnly",
                    Trigger = trigger,
                    Action = action,
                },
            },
        };
    }

    // =========================================================================
    // 7. S029 背包内物品军师替换预览专项回归（6 大核心场景 + Bug #4 顶层遭遇容错）
    // =========================================================================

    [Fact]
    public async Task Advisor_StashPreview_EmptySlotPlacement_NoDoubleAuraAndZeroCandidatesPollution()
    {
        await using var srv = await FusionTestServer.StartAsync();
        var (bearer, _, _) = await srv.RegisterAndLoginAsync("StashEmptyHero");
        var (sid, _, _) = await srv.StartSessionAsync(bearer, EHero.Vanessa, EPlayMode.Unranked);
        var handle = SessionRegistry.Get(sid)!;
        var session = srv.Sessions.Get(sid)!;
        var run = handle.Run;
        var repo = srv.Repo;

        var handWeaponTpl = PickPlayableItem(repo, srv.Pool, c =>
            c.CardSize == CardSize.Small &&
            HasPositiveTierAttr(c, "CooldownMax") &&
            HasPositiveTierAttr(c, "DamageAmount"));
        var stashWeaponTpl = PickPlayableItem(repo, srv.Pool, c =>
            c.Id != handWeaponTpl.Id &&
            c.CardSize == CardSize.Small &&
            HasPositiveTierAttr(c, "CooldownMax") &&
            HasPositiveTierAttr(c, "DamageAmount"));
        var handAndStashAuraTpl = BuildSyntheticPassiveAuraItemTemplate("TestHandAndStashAura", "HandAndStash", bonusDamage: 200.0);

        await session.Gate.WaitAsync();
        try
        {
            run.Day = 3;
            run.Hour = 2;
            run.State = ERunState.Encounter;
            run.UnlockedSlots = 0b00_0111_1110; // 6 个已解锁槽位
            run.HandGrid.UnlockedMask = run.UnlockedSlots;
            ClearPlayerAndSelectionCards(run);

            AddItemToRun(run, repo, srv.Pool, handWeaponTpl, ETier.Silver, EInventorySection.Hand, EContainerSocketId.Socket_1, "hand_w1");
            AddItemToRun(run, repo, srv.Pool, stashWeaponTpl, ETier.Silver, EInventorySection.Stash, EContainerSocketId.Socket_0, "stash_w1");
            AddSyntheticItemToRun(run, repo, handAndStashAuraTpl, ETier.Bronze, EInventorySection.Stash, EContainerSocketId.Socket_1, "stash_aura_both");
        }
        finally
        {
            session.Gate.Release();
        }

        // 1. /api/advisor/state 的 candidates 绝不能混入任何背包物品
        using (var stateReq = srv.CreateBearerRequest(HttpMethod.Get, "/api/advisor/state", bearer))
        using (var stateResp = await srv.Http.SendAsync(stateReq))
        {
            Assert.Equal(HttpStatusCode.OK, stateResp.StatusCode);
            var stJson = JsonNode.Parse(await stateResp.Content.ReadAsStringAsync())!;
            var cands = stJson["candidates"]!.AsArray();
            Assert.DoesNotContain(cands, c => c!["instanceId"]!.GetValue<string>() == "stash_w1");
            Assert.DoesNotContain(cands, c => c!["instanceId"]!.GetValue<string>() == "stash_aura_both");
            Assert.DoesNotContain(cands, c => string.Equals(c!["candidateType"]!.GetValue<string>(), "StashItem", StringComparison.OrdinalIgnoreCase));
        }

        // 2. 背包主动武器空位直上：返回 PlaceInEmptySlot + 正向伤害增量
        using (var pvReq = srv.CreateBearerRequest(HttpMethod.Post, "/api/advisor/preview", bearer, new
        {
            candidateInstanceId = "stash_w1",
            candidateType = "StashItem",
            horizonSec = 30,
        }))
        using (var pvResp = await srv.Http.SendAsync(pvReq))
        {
            Assert.Equal(HttpStatusCode.OK, pvResp.StatusCode);
            var pv = JsonNode.Parse(await pvResp.Content.ReadAsStringAsync())!;
            Assert.True(pv["ok"]!.GetValue<bool>());
            Assert.Equal("StashItem", pv["candidateType"]!.GetValue<string>());
            Assert.Equal("PlaceInEmptySlot", pv["actionKind"]!.GetValue<string>());
            Assert.Contains("空位直上", pv["actionNote"]!.GetValue<string>());
            Assert.True(pv["deltaDamage"]!.GetValue<double>() > 0, "空位直上背包武器应带来正向伤害增量");
            Assert.True(pv["previewTotalDamageCurve"]!.AsArray().Count >= 20);
        }

        // 3. HandAndStash 背包光环卡移入空位：必须先从克隆盘面 Stash 移除防光环双算（ΔDamage ≈ 0，绝不虚增 +200）
        using (var auraReq = srv.CreateBearerRequest(HttpMethod.Post, "/api/advisor/preview", bearer, new
        {
            candidateInstanceId = "stash_aura_both",
            candidateType = "StashItem",
            horizonSec = 30,
        }))
        using (var auraResp = await srv.Http.SendAsync(auraReq))
        {
            Assert.Equal(HttpStatusCode.OK, auraResp.StatusCode);
            var pv = JsonNode.Parse(await auraResp.Content.ReadAsStringAsync())!;
            Assert.True(pv["ok"]!.GetValue<bool>());
            Assert.Equal("StashItem", pv["candidateType"]!.GetValue<string>());
            Assert.Equal("PlaceInEmptySlot", pv["actionKind"]!.GetValue<string>());
            Assert.True(
                Math.Abs(pv["deltaDamage"]!.GetValue<double>()) < 1.0,
                $"HandAndStash 光环卡在背包已生效，移入空位严禁双倍叠算光环，实际 deltaDamage={pv["deltaDamage"]!.GetValue<double>()}");
        }
    }

    [Fact]
    public async Task Advisor_StashPreview_FullBoard_SmartReplacement_ProtectsAuraCoreAndRespectsTinyWidth()
    {
        await using var srv = await FusionTestServer.StartAsync();
        var (bearer, _, _) = await srv.RegisterAndLoginAsync("StashSmartReplaceHero");
        var (sid, _, _) = await srv.StartSessionAsync(bearer, EHero.Vanessa, EPlayMode.Unranked);
        var handle = SessionRegistry.Get(sid)!;
        var session = srv.Sessions.Get(sid)!;
        var run = handle.Run;
        var repo = srv.Repo;

        var strongWeaponTpl = BuildSyntheticWeaponTemplate("TestStrongFastWeapon", damage: 300.0, cooldownMs: 4000);
        var mediumWeaponTpl = PickPlayableItem(repo, srv.Pool, c =>
            c.CardSize == CardSize.Medium &&
            c.Tags.Contains("Weapon", StringComparer.OrdinalIgnoreCase) &&
            !HasPositiveTierAttr(c, "AmmoMax") &&
            HasPositiveTierAttr(c, "CooldownMax") &&
            HasPositiveTierAttr(c, "DamageAmount") &&
            c.Abilities.Values.Any(a =>
                string.Equals(a?.Trigger?.Type, "TTriggerOnCardFired", StringComparison.Ordinal) &&
                string.Equals(a?.Action?.Type, "TActionPlayerDamage", StringComparison.Ordinal)));
        var auraCoreTpl = BuildSyntheticPassiveAuraItemTemplate("TestHandAuraCore", "HandOnly", bonusDamage: 400.0);
        var weak1Tpl = BuildSyntheticWeakShieldTemplate("TestWeakFiller1", shield: 2.0, cooldownMs: 12000);
        var weak2Tpl = BuildSyntheticWeakShieldTemplate("TestWeakFiller2", shield: 3.0, cooldownMs: 12000);

        await session.Gate.WaitAsync();
        try
        {
            run.Day = 4;
            run.Hour = 2;
            run.State = ERunState.Encounter;
            run.UnlockedSlots = 0b00_0001_1110; // 仅 4 格（Socket_1..Socket_4），满盘 0 空位
            run.HandGrid.UnlockedMask = run.UnlockedSlots;
            ClearPlayerAndSelectionCards(run);

            AddSyntheticItemToRun(run, repo, strongWeaponTpl, ETier.Bronze, EInventorySection.Hand, EContainerSocketId.Socket_1, "hand_strong_w");
            AddSyntheticItemToRun(run, repo, auraCoreTpl, ETier.Bronze, EInventorySection.Hand, EContainerSocketId.Socket_2, "hand_aura_core");
            AddSyntheticItemToRun(run, repo, weak1Tpl, ETier.Bronze, EInventorySection.Hand, EContainerSocketId.Socket_3, "hand_weak_1");
            AddSyntheticItemToRun(run, repo, weak2Tpl, ETier.Bronze, EInventorySection.Hand, EContainerSocketId.Socket_4, "hand_weak_2");

            // 背包里放 1 张 2 格中武器并施加 Tiny 缩格 -> 真实 SlotWidth == 1，仅需替换 1 张最弱填充卡！
            var stashMed = AddItemToRun(run, repo, srv.Pool, mediumWeaponTpl, ETier.Gold, EInventorySection.Stash, EContainerSocketId.Socket_0, "stash_tiny_med");
            stashMed.CoreCard!.ModifyAttribute("Tiny", "Add", 1, DurationTarget.Permanent);
            stashMed.CoreCard!.ModifyAttribute("DamageAmount", "Add", 350, DurationTarget.Permanent);
            Assert.True(stashMed.CoreCard.IsTiny);
            Assert.Equal(1, stashMed.CoreCard.SlotWidth);
            run.SyncEntryFromCoreCardAndDiff(stashMed, repo.GameMode.StandardPrices, emitAuraRefreshEvent: false);
        }
        finally
        {
            session.Gate.Release();
        }

        using var pvReq = srv.CreateBearerRequest(HttpMethod.Post, "/api/advisor/preview", bearer, new
        {
            candidateInstanceId = "stash_tiny_med",
            candidateType = "StashItem",
            horizonSec = 30,
        });
        using var pvResp = await srv.Http.SendAsync(pvReq);
        Assert.Equal(HttpStatusCode.OK, pvResp.StatusCode);

        var pv = JsonNode.Parse(await pvResp.Content.ReadAsStringAsync())!;
        Assert.True(pv["ok"]!.GetValue<bool>());
        Assert.Equal("StashItem", pv["candidateType"]!.GetValue<string>());
        Assert.Equal("ReplaceItems", pv["actionKind"]!.GetValue<string>());
        Assert.Contains("替换", pv["actionNote"]!.GetValue<string>());

        var replacedIds = pv["replacedInstanceIds"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
        Assert.Single(replacedIds);
        Assert.DoesNotContain("hand_strong_w", replacedIds);
        Assert.DoesNotContain("hand_aura_core", replacedIds);
        Assert.True(replacedIds[0] is "hand_weak_1" or "hand_weak_2", $"应替换弱填充卡，实际替换={replacedIds[0]}");
        Assert.True(pv["deltaDamage"]!.GetValue<double>() > 50, $"替换弱卡上阵高伤 Tiny 武器应显著提升伤害，实际={pv["deltaDamage"]!.GetValue<double>()}");
    }

    [Fact]
    public async Task Advisor_StashPreview_PureLootAndStashOnlyItems_ReturnsZeroSimNoCombatEffect()
    {
        await using var srv = await FusionTestServer.StartAsync();
        var (bearer, _, _) = await srv.RegisterAndLoginAsync("StashLootOnlyHero");
        var (sid, _, _) = await srv.StartSessionAsync(bearer, EHero.Vanessa, EPlayMode.Unranked);
        var handle = SessionRegistry.Get(sid)!;
        var session = srv.Sessions.Get(sid)!;
        var run = handle.Run;
        var repo = srv.Repo;

        var handWeaponTpl = PickPlayableItem(repo, srv.Pool, c =>
            c.CardSize == CardSize.Small &&
            HasPositiveTierAttr(c, "CooldownMax") &&
            HasPositiveTierAttr(c, "DamageAmount"));
        var pureLootTpl = PickPlayableItem(repo, srv.Pool, c =>
            c.Tags.Contains("Loot", StringComparer.OrdinalIgnoreCase) &&
            !HasPositiveTierAttr(c, "CooldownMax") &&
            c.Auras.Count == 0 &&
            c.Abilities.Values.Any(a => string.Equals(a?.Trigger?.Type, "TTriggerOnCardSold", StringComparison.Ordinal)) &&
            c.Abilities.Values.All(a => string.Equals(a?.Trigger?.Type, "TTriggerOnCardSold", StringComparison.Ordinal)));
        var cryptoTpl = repo.GetCard(StashDigestBuilder.CryptoTemplateId);
        Assert.NotNull(cryptoTpl);

        await session.Gate.WaitAsync();
        try
        {
            run.Day = 3;
            run.Hour = 2;
            run.State = ERunState.Encounter;
            run.UnlockedSlots = 0b00_0111_1110;
            run.HandGrid.UnlockedMask = run.UnlockedSlots;
            ClearPlayerAndSelectionCards(run);

            AddItemToRun(run, repo, srv.Pool, handWeaponTpl, ETier.Bronze, EInventorySection.Hand, EContainerSocketId.Socket_1, "hand_w1");
            AddItemToRun(run, repo, srv.Pool, pureLootTpl, ETier.Bronze, EInventorySection.Stash, EContainerSocketId.Socket_0, "stash_loot_1");
            AddItemToRun(run, repo, srv.Pool, cryptoTpl!, ETier.Bronze, EInventorySection.Stash, EContainerSocketId.Socket_1, "stash_crypto_1");
        }
        finally
        {
            session.Gate.Release();
        }

        // 1. 纯战利品卖出卡 -> NoCombatEffect 零模拟秒返
        using (var lootReq = srv.CreateBearerRequest(HttpMethod.Post, "/api/advisor/preview", bearer, new
        {
            candidateInstanceId = "stash_loot_1",
            candidateType = "StashItem",
            horizonSec = 30,
        }))
        using (var lootResp = await srv.Http.SendAsync(lootReq))
        {
            Assert.Equal(HttpStatusCode.OK, lootResp.StatusCode);
            var pv = JsonNode.Parse(await lootResp.Content.ReadAsStringAsync())!;
            Assert.True(pv["ok"]!.GetValue<bool>());
            Assert.Equal("StashItem", pv["candidateType"]!.GetValue<string>());
            Assert.Equal("NoCombatEffect", pv["actionKind"]!.GetValue<string>());
            Assert.Equal(0.0, pv["deltaDamage"]!.GetValue<double>());
            Assert.Equal(0.0, pv["deltaDefense"]!.GetValue<double>());
            Assert.Contains("战利品", pv["actionNote"]!.GetValue<string>());
        }

        // 2. 纯局外每小时生效卡（加密货币）-> NoCombatEffect 零模拟秒返
        using (var cryptoReq = srv.CreateBearerRequest(HttpMethod.Post, "/api/advisor/preview", bearer, new
        {
            candidateInstanceId = "stash_crypto_1",
            candidateType = "StashItem",
            horizonSec = 30,
        }))
        using (var cryptoResp = await srv.Http.SendAsync(cryptoReq))
        {
            Assert.Equal(HttpStatusCode.OK, cryptoResp.StatusCode);
            var pv = JsonNode.Parse(await cryptoResp.Content.ReadAsStringAsync())!;
            Assert.True(pv["ok"]!.GetValue<bool>());
            Assert.Equal("StashItem", pv["candidateType"]!.GetValue<string>());
            Assert.Equal("NoCombatEffect", pv["actionKind"]!.GetValue<string>());
            Assert.Equal(0.0, pv["deltaDamage"]!.GetValue<double>());
            Assert.Equal(0.0, pv["deltaDefense"]!.GetValue<double>());
            Assert.Contains("背包", pv["actionNote"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task Advisor_StashPreview_InsufficientUnlockedSlots_ReturnsCannotFit()
    {
        await using var srv = await FusionTestServer.StartAsync();
        var (bearer, _, _) = await srv.RegisterAndLoginAsync("StashCannotFitHero");
        var (sid, _, _) = await srv.StartSessionAsync(bearer, EHero.Vanessa, EPlayMode.Unranked);
        var handle = SessionRegistry.Get(sid)!;
        var session = srv.Sessions.Get(sid)!;
        var run = handle.Run;
        var repo = srv.Repo;

        var handWeaponTpl = PickPlayableItem(repo, srv.Pool, c =>
            c.CardSize == CardSize.Small &&
            HasPositiveTierAttr(c, "CooldownMax") &&
            HasPositiveTierAttr(c, "DamageAmount"));
        var largeWeaponTpl = PickPlayableItem(repo, srv.Pool, c =>
            c.CardSize == CardSize.Large &&
            HasPositiveTierAttr(c, "CooldownMax") &&
            HasPositiveTierAttr(c, "DamageAmount"));

        await session.Gate.WaitAsync();
        try
        {
            run.Day = 1;
            run.Hour = 1;
            run.State = ERunState.Encounter;
            run.UnlockedSlots = 0b00_0000_0011; // 仅解锁 2 格，无法放下 3 格大件
            run.HandGrid.UnlockedMask = run.UnlockedSlots;
            ClearPlayerAndSelectionCards(run);

            AddItemToRun(run, repo, srv.Pool, handWeaponTpl, ETier.Bronze, EInventorySection.Hand, EContainerSocketId.Socket_0, "hand_w1");
            AddItemToRun(run, repo, srv.Pool, largeWeaponTpl, ETier.Silver, EInventorySection.Stash, EContainerSocketId.Socket_0, "stash_large_1");
        }
        finally
        {
            session.Gate.Release();
        }

        using var req = srv.CreateBearerRequest(HttpMethod.Post, "/api/advisor/preview", bearer, new
        {
            candidateInstanceId = "stash_large_1",
            candidateType = "StashItem",
            horizonSec = 30,
        });
        using var resp = await srv.Http.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        var pv = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!;
        Assert.True(pv["ok"]!.GetValue<bool>());
        Assert.Equal("StashItem", pv["candidateType"]!.GetValue<string>());
        Assert.Equal("CannotFit", pv["actionKind"]!.GetValue<string>());
        Assert.Equal(0.0, pv["deltaDamage"]!.GetValue<double>());
        Assert.Equal(0.0, pv["deltaDefense"]!.GetValue<double>());
        Assert.Contains("无法上阵", pv["actionNote"]!.GetValue<string>());
    }

    [Fact]
    public async Task Advisor_StashPreview_SingleCardBuffOrUpgrade_InvalidatesPreviewCacheWithoutBoardChange()
    {
        await using var srv = await FusionTestServer.StartAsync();
        var (bearer, _, _) = await srv.RegisterAndLoginAsync("StashCacheBustHero");
        var (sid, _, _) = await srv.StartSessionAsync(bearer, EHero.Vanessa, EPlayMode.Unranked);
        var handle = SessionRegistry.Get(sid)!;
        var session = srv.Sessions.Get(sid)!;
        var run = handle.Run;
        var repo = srv.Repo;

        var handWeaponTpl = PickPlayableItem(repo, srv.Pool, c =>
            c.CardSize == CardSize.Small &&
            HasPositiveTierAttr(c, "CooldownMax") &&
            HasPositiveTierAttr(c, "DamageAmount"));
        var stashWeaponTpl = PickPlayableItem(repo, srv.Pool, c =>
            c.Id != handWeaponTpl.Id &&
            c.CardSize == CardSize.Small &&
            HasPositiveTierAttr(c, "CooldownMax") &&
            HasPositiveTierAttr(c, "DamageAmount"));

        RunState.CardEntry stashEntry;
        await session.Gate.WaitAsync();
        try
        {
            run.Day = 3;
            run.Hour = 2;
            run.State = ERunState.Encounter;
            run.UnlockedSlots = 0b00_0111_1110;
            run.HandGrid.UnlockedMask = run.UnlockedSlots;
            ClearPlayerAndSelectionCards(run);

            AddItemToRun(run, repo, srv.Pool, handWeaponTpl, ETier.Bronze, EInventorySection.Hand, EContainerSocketId.Socket_1, "hand_w1");
            stashEntry = AddItemToRun(run, repo, srv.Pool, stashWeaponTpl, ETier.Bronze, EInventorySection.Stash, EContainerSocketId.Socket_0, "stash_grow_1");
        }
        finally
        {
            session.Gate.Release();
        }

        string fpBefore;
        double deltaBefore;
        using (var req1 = srv.CreateBearerRequest(HttpMethod.Post, "/api/advisor/preview", bearer, new
        {
            candidateInstanceId = "stash_grow_1",
            candidateType = "StashItem",
            horizonSec = 30,
        }))
        using (var resp1 = await srv.Http.SendAsync(req1))
        {
            Assert.Equal(HttpStatusCode.OK, resp1.StatusCode);
            var pv1 = JsonNode.Parse(await resp1.Content.ReadAsStringAsync())!;
            Assert.True(pv1["ok"]!.GetValue<bool>());
            fpBefore = pv1["baselineFingerprint"]!.GetValue<string>();
            deltaBefore = pv1["deltaDamage"]!.GetValue<double>();
        }

        // 仅强化背包内单卡（场上 Hand 纹丝不动，BoardFingerprint 保持完全一致），验证单卡指纹 cfp 立即击穿旧缓存！
        await session.Gate.WaitAsync();
        try
        {
            stashEntry.CoreCard!.ModifyAttribute("DamageAmount", "Add", 450, DurationTarget.Permanent);
            if (stashEntry.CoreCard.CanUpgrade())
                stashEntry.CoreCard.TryUpgrade();
            run.SyncEntryFromCoreCardAndDiff(stashEntry, repo.GameMode.StandardPrices, emitAuraRefreshEvent: false);
        }
        finally
        {
            session.Gate.Release();
        }

        using (var req2 = srv.CreateBearerRequest(HttpMethod.Post, "/api/advisor/preview", bearer, new
        {
            candidateInstanceId = "stash_grow_1",
            candidateType = "StashItem",
            horizonSec = 30,
        }))
        using (var resp2 = await srv.Http.SendAsync(req2))
        {
            Assert.Equal(HttpStatusCode.OK, resp2.StatusCode);
            var pv2 = JsonNode.Parse(await resp2.Content.ReadAsStringAsync())!;
            Assert.True(pv2["ok"]!.GetValue<bool>());
            Assert.Equal(fpBefore, pv2["baselineFingerprint"]!.GetValue<string>());
            double deltaAfter = pv2["deltaDamage"]!.GetValue<double>();
            Assert.True(deltaAfter > deltaBefore + 50, $"背包卡强化后缓存应自动失效并重算增量：before={deltaBefore}, after={deltaAfter}");
        }
    }

    [Fact]
    public async Task Advisor_NonPreviewableTopLevelEncounter_DegradesGracefullyWithout404Flood()
    {
        await using var srv = await FusionTestServer.StartAsync();
        var (bearer, _, _) = await srv.RegisterAndLoginAsync("EncounterGracefulHero");
        var (sid, _, _) = await srv.StartSessionAsync(bearer, EHero.Vanessa, EPlayMode.Unranked);
        var handle = SessionRegistry.Get(sid)!;
        var session = srv.Sessions.Get(sid)!;
        var run = handle.Run;
        var repo = srv.Repo;

        var handWeaponTpl = PickPlayableItem(repo, srv.Pool, c =>
            c.CardSize == CardSize.Small &&
            HasPositiveTierAttr(c, "CooldownMax") &&
            HasPositiveTierAttr(c, "DamageAmount"));
        var eventEncTpl = repo.CardsById.Values.First(c =>
            string.Equals(c.Type, "EventEncounter", StringComparison.OrdinalIgnoreCase) &&
            Guid.TryParse(c.Id, out _));

        await session.Gate.WaitAsync();
        try
        {
            run.Day = 2;
            run.Hour = 1;
            run.State = ERunState.Choice;
            run.UnlockedSlots = 0b00_0111_1110;
            run.HandGrid.UnlockedMask = run.UnlockedSlots;
            ClearPlayerAndSelectionCards(run);

            AddItemToRun(run, repo, srv.Pool, handWeaponTpl, ETier.Bronze, EInventorySection.Hand, EContainerSocketId.Socket_1, "hand_w1");
            AddItemToRun(run, repo, srv.Pool, handWeaponTpl, ETier.Silver, EInventorySection.Stash, EContainerSocketId.Socket_0, "stash_hidden_1");

            run.Cards["choice_evt_1"] = new RunState.CardEntry
            {
                InstanceId = "choice_evt_1",
                TemplateId = Guid.Parse(eventEncTpl.Id),
                Type = ECardType.EventEncounter,
                Size = ECardSize.Medium,
                Tier = ETier.Bronze,
                Owner = null,
                State = ECardState.Alive,
            };
            run.SelectionSet.Add("choice_evt_1");
        }
        finally
        {
            session.Gate.Release();
        }

        // 1. /api/advisor/state 的 candidates 不包含背包卡也不包含顶层 EventEncounter
        using (var stReq = srv.CreateBearerRequest(HttpMethod.Get, "/api/advisor/state", bearer))
        using (var stResp = await srv.Http.SendAsync(stReq))
        {
            Assert.Equal(HttpStatusCode.OK, stResp.StatusCode);
            var stJson = JsonNode.Parse(await stResp.Content.ReadAsStringAsync())!;
            Assert.Empty(stJson["candidates"]!.AsArray());
        }

        // 2. 客户端若发来顶层 EventEncounter，服务端轻量 200 优雅降级（不刷 404 错误环）
        using (var encReq = srv.CreateBearerRequest(HttpMethod.Post, "/api/advisor/preview", bearer, new
        {
            candidateInstanceId = "choice_evt_1",
            candidateType = "event",
            horizonSec = 30,
        }))
        using (var encResp = await srv.Http.SendAsync(encReq))
        {
            Assert.Equal(HttpStatusCode.OK, encResp.StatusCode);
            var pv = JsonNode.Parse(await encResp.Content.ReadAsStringAsync())!;
            Assert.True(pv["ok"]!.GetValue<bool>());
            Assert.Equal("NoCombatEffect", pv["actionKind"]!.GetValue<string>());
        }

        // 3. 真正不存在的未知 ID 仍严格保留 404 CANDIDATE_NOT_FOUND 契约
        using (var badReq = srv.CreateBearerRequest(HttpMethod.Post, "/api/advisor/preview", bearer, new
        {
            candidateInstanceId = "nonexistent_card_id_404",
            candidateType = "ShopItem",
            horizonSec = 30,
        }))
        using (var badResp = await srv.Http.SendAsync(badReq))
        {
            Assert.Equal(HttpStatusCode.NotFound, badResp.StatusCode);
            var err = JsonNode.Parse(await badResp.Content.ReadAsStringAsync())!;
            Assert.False(err["ok"]!.GetValue<bool>());
            Assert.Equal("CANDIDATE_NOT_FOUND", err["code"]!.GetValue<string>());
        }
    }
}
