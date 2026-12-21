using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json.Nodes;
using BazaarCore.Combat;
using BazaarCore.Data;
using BazaarCore.Engine;
using BazaarCore.Models;
using BazaarCore.Mods;
using BazaarCore.Runtime;
using BazaarCore.Tests.TestInfrastructure;
using BazaarGameShared.Domain.Core;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarGameShared.Infra.Commands;
using BazaarGameShared.Infra.Messages;
using BazaarGameShared.Infra.Messages.GameSimEvents;
using BazaarGameShared.Infra.Messages.Shared;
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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;
using Xunit.Abstractions;

namespace BazaarCore.Tests;

/// <summary>
/// v17.9 服务端 RunEngine / 奇遇事件 / 商店 / 镜中对决 / 历史卡升级全链路红测与回归套件：
/// - Bug A (BUG-G4D8 / BUG-5HPU / BUG-M5QB):
///   1) 慢命令持锁 session.Gate 时 DELETE/POST /sessions 不得死等阻塞并需隔离陈旧会话写回（Fencing）；
///   2) 无尽 Day 41 150 技能 + 10 件多附魔钻石物品进入镜中对决最终关（DayStartPlayerMirror）全链路耗时与稳定性；
/// - Bug C (RunEngine 跨员协同): 仅开 AutoEquipAllFoilSkins（不开 UnlockAllFoilCardSkins）时 PvP 对手也应装配已拥有白名单闪卡；
/// - Bug D (Chum 鱼饵 + 绝境守赢 Fate's Legacy): 奇遇步骤批量/定向升级物品时必须统一派发 OnCardUpgraded(isFusion:false) 生成食人鱼；
/// - Bug F (双龙 Hero8 + 巡演大巴 Tour Bus + 街头庆典 Street Festival): 必须出现专属选项 Visit a Hero Merchant 并发出 3 名英雄商人；
/// - Bug H (航空站 Aerodrome): 连续刷新与切换下一遭遇时旧 EventEncounter 必须干净清理、协议无残留；
/// - Bug J (版本乱战历史版 Yo-Yo): 低起始品阶历史版物品在商店二合一升级后协议完整、不卡死商店；
/// - Item 6 (断网开局核查): POST /sessions + StartRun 纯本地零外网阻塞完成。
/// </summary>
[Collection("GlobalStaticState")]
public sealed class Wave179_ServerRunEventsMirrorTests
{
    private const string ChumId = "c7435ab5-dd8b-4c78-a5a4-6b2795dacaf3";
    private const string PiranhaId = "840b6bc5-4786-40bc-b864-cc5c2b78641a";
    private const string FatesLegacyStepId = "d324197c-24e4-4c78-bbd6-38070494b27f";
    private const string TourBusId = "d1edc0f5-8c49-4c4a-b65b-6924a26888d9";
    private const string StreetFestivalId = "2ee65e2b-c679-41b6-812d-5dd59a5cb27a";
    private const string VisitHeroMerchantStepId = "add086f3-625f-49fa-847c-7ebd09bc3941";
    private const string DragonsHeroMerchantId = "85cdd52b-12c2-4b64-b308-a5788f791b81";
    private const string AerodromeId = "f1302d1d-24e4-4d17-a434-3550af908ba3";
    private const string FinnsBigBiteId = "0623cedd-f24b-4117-a6b8-5fc41064a00d";
    private const string YoYoId = "84b74f1e-0960-4c71-bb4f-d35e114250c2";

    private readonly ITestOutputHelper _output;

    public Wave179_ServerRunEventsMirrorTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private static string RepoRoot => TestDataLocator.ResolveRepoRoot();

    private static (RunState Run, RunEngine Engine) CreateStandaloneRun(
        EHero hero = EHero.Vanessa,
        uint day = 6,
        uint hour = 2,
        int gold = 300,
        int seed = 20261221,
        CustomRunRuleSet? customRules = null,
        AccountStore? accounts = null,
        ServerModHost? modHost = null,
        GameDataRepository? repoOverride = null,
        CardPool? poolOverride = null,
        ServerModHost.RunModContext? runModContext = null,
        ModRuntimeContext? modRuntimeContext = null)
    {
        var fx = SharedGameDataFixture.Shared;
        var repo = repoOverride ?? fx.Repo;
        var pool = poolOverride ?? fx.Pool;
        var run = new RunState
        {
            RunId = "w179_" + Guid.NewGuid().ToString("N")[..10],
            GameModeId = pool.DefaultGameModeId,
            Hero = hero,
            Day = day,
            Hour = hour,
            State = ERunState.Choice,
            UnlockedSlots = 0b11_1111_1111,
            StartSelectionDone = true,
            CustomRules = (customRules ?? new CustomRunRuleSet()).CloneNormalized(),
            RngSeed = seed,
            MasterSeed = seed,
        };
        run.HandGrid.UnlockedMask = 0b11_1111_1111;
        run.SetBasePlayerAttribute(EPlayerAttributeType.Gold, gold);
        run.SetBasePlayerAttribute(EPlayerAttributeType.HealthMax, 2000);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Health, 2000);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Prestige, 20);
        run.SetBasePlayerAttribute(EPlayerAttributeType.Level, 8);

        var engine = new RunEngine(
            run,
            pool,
            fx.CreateMonstersCopy(),
            fx.LevelUps,
            fx.Mode,
            repo,
            new PvpGhostPool(),
            accounts: accounts,
            modRuntimeContext: modRuntimeContext,
            modHost: modHost,
            runModContext: runModContext);
        return (run, engine);
    }

    private static RunState.CardEntry AddOwnedItem(
        RunState run,
        GameDataRepository repo,
        CardPool pool,
        string templateId,
        ETier tier,
        EInventorySection section,
        EContainerSocketId socket,
        EEnchantmentType? enchantment = null)
    {
        var tpl = repo.GetCard(templateId);
        Assert.NotNull(tpl);
        var coreTier = Enum.Parse<CardTier>(tier.ToString(), ignoreCase: true);
        string instId = $"itm_w179_{run.NextInstanceSeq++}";
        var core = new CardInstance(tpl!, coreTier, enchantment?.ToString(), instId)
        {
            StartSlot = (int)socket,
        };
        var entry = new RunState.CardEntry
        {
            InstanceId = instId,
            TemplateId = Guid.Parse(templateId),
            Type = ECardType.Item,
            Size = Enum.Parse<ECardSize>(tpl!.Size ?? "Small", ignoreCase: true),
            Tier = tier,
            Owner = ECombatantId.Player,
            Section = section,
            Socket = socket,
            State = ECardState.Alive,
            Enchantment = enchantment,
            CoreCard = core,
        };
        RunState.PopulateMetaFromTemplate(entry, pool.Get(templateId), tpl);
        run.Cards[instId] = entry;
        if (section == EInventorySection.Hand)
            Assert.True(run.HandGrid.TryAddAuto(core), $"放置手牌失败: {templateId}");
        else
            Assert.True(run.StashGrid.TryAddAuto(core), $"放置储藏箱失败: {templateId}");
        entry.Socket = (EContainerSocketId)core.StartSlot;
        return entry;
    }

    private static RunState.CardEntry PutSelectionCard(
        RunState run,
        GameDataRepository repo,
        CardPool pool,
        string templateId,
        ECardType cardType,
        ETier tier = ETier.Silver)
    {
        string instId = $"sel_w179_{run.NextInstanceSeq++}";
        var coreTpl = repo.GetCard(templateId);
        var poolTpl = pool.Get(templateId);
        var entry = new RunState.CardEntry
        {
            InstanceId = instId,
            TemplateId = Guid.Parse(templateId),
            Type = cardType,
            Size = coreTpl != null && Enum.TryParse<ECardSize>(coreTpl.Size, true, out var sz) ? sz : ECardSize.Medium,
            Tier = tier,
            Owner = null,
        };
        if (cardType == ECardType.Item && coreTpl != null)
        {
            var coreTier = Enum.Parse<CardTier>(tier.ToString(), ignoreCase: true);
            var core = new CardInstance(coreTpl, coreTier, null, instId);
            entry.CoreCard = core;
        }
        RunState.PopulateMetaFromTemplate(entry, poolTpl, coreTpl);
        run.Cards[instId] = entry;
        run.SelectionSet.Add(instId);
        return entry;
    }

    private sealed class MiniServerHarness : IAsyncDisposable
    {
        public string TempDir { get; }
        public Persistence Db { get; }
        public AccountStore Accounts { get; }
        public SessionStore Sessions { get; }
        public CardPool Pool { get; }
        public ServerModHost ModHost { get; }
        public WebApplication App { get; }
        public HttpClient Http { get; }
        private readonly List<string> _sids = new();

        private MiniServerHarness(
            string tempDir,
            Persistence db,
            AccountStore accounts,
            SessionStore sessions,
            CardPool pool,
            ServerModHost modHost,
            WebApplication app,
            HttpClient http)
        {
            TempDir = tempDir;
            Db = db;
            Accounts = accounts;
            Sessions = sessions;
            Pool = pool;
            ModHost = modHost;
            App = app;
            Http = http;
        }

        public static async Task<MiniServerHarness> StartAsync()
        {
            var fx = SharedGameDataFixture.Shared;
            string tempDir = Path.Combine(Path.GetTempPath(), "bazaar_w179_" + Guid.NewGuid().ToString("N"));
            string modsDir = Path.Combine(tempDir, "mods");
            string stateDir = Path.Combine(tempDir, "state");
            Directory.CreateDirectory(modsDir);
            Directory.CreateDirectory(stateDir);

            var db = new Persistence(Path.Combine(stateDir, "bazaar.db"));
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
            TempoNetEndpoints.Map(app);
            GameServerEndpoints.Map(app);
            await app.StartAsync();

            var http = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
            return new MiniServerHarness(tempDir, db, accounts, sessions, pool, modHost, app, http);
        }

        public async Task<(string Bearer, AccountStore.Account Account)> RegisterAsync(string username)
        {
            var loginRes = Accounts.LoginByNameWithSecret(username, "Wave179#Pass", allowAutoBindSecret: true);
            Assert.True(loginRes.Ok && loginRes.Account != null, loginRes.ErrorZh ?? "login failed");
            var resp = await Http.PostAsJsonAsync("/api/auth/login/user", new { username, password = "Wave179#Pass" });
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var json = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!;
            return (json["AccessToken"]!.GetValue<string>(), loginRes.Account!);
        }

        public async Task<(HttpStatusCode Status, string? Sid, long Rid, INetMessage? Message)> PostSessionAsync(
            string bearer,
            EHero hero = EHero.Vanessa,
            CancellationToken ct = default)
        {
            var cmd = new InitializeRunCommand
            {
                PlayMode = EPlayMode.Unranked,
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

            using var resp = await Http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
                return (resp.StatusCode, null, 0, null);
            string sid = resp.Headers.GetValues("sid").First();
            long rid = long.Parse(resp.Headers.GetValues("rid").First());
            _sids.Add(sid);
            byte[] payload = await resp.Content.ReadAsByteArrayAsync(ct);
            return (resp.StatusCode, sid, rid, MessagePackSerializer.Deserialize<INetMessage>(payload, Codec.Options));
        }

        public async Task<HttpStatusCode> DeleteSessionAsync(string bearer, string sid, CancellationToken ct = default)
        {
            using var req = new HttpRequestMessage(HttpMethod.Delete, "/sessions");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            req.Headers.Add("sid", sid);
            using var resp = await Http.SendAsync(req, ct);
            return resp.StatusCode;
        }

        public async Task<HttpStatusCode> ConcedeActiveAsync(string bearer, CancellationToken ct = default)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "/runs/active/concede");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            using var resp = await Http.SendAsync(req, ct);
            return resp.StatusCode;
        }

        public async Task<(HttpStatusCode Status, INetMessage? Message)> PostCommandAsync(
            string bearer,
            string sid,
            long rid,
            INetCommand cmd,
            CancellationToken ct = default)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "/commands")
            {
                Content = new ByteArrayContent(MessagePackSerializer.Serialize<INetCommand>(cmd, Codec.Options)),
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            req.Headers.Add("sid", sid);
            req.Headers.Add("rid", rid.ToString());
            req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            using var resp = await Http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
                return (resp.StatusCode, null);
            byte[] payload = await resp.Content.ReadAsByteArrayAsync(ct);
            return (resp.StatusCode, MessagePackSerializer.Deserialize<INetMessage>(payload, Codec.Options));
        }

        public async ValueTask DisposeAsync()
        {
            foreach (string sid in _sids)
            {
                SessionRegistry.Detach(sid);
                GameServerEndpoints.DetachRidCache(sid);
            }
            Http.Dispose();
            try { await App.StopAsync(); } catch { }
            await App.DisposeAsync();
            try { Db.Dispose(); } catch { }
            try { if (Directory.Exists(TempDir)) Directory.Delete(TempDir, recursive: true); } catch { }
        }
    }

    // ── 1. Bug A（重连死锁侧）：旧会话持锁 session.Gate 时 POST /sessions 不得死等 18s ──

    [Fact]
    public async Task BugA_PostSessions_DoesNotDeadlock_WhenExistingSessionGateIsHeldBySlowCommand()
    {
        await using var srv = await MiniServerHarness.StartAsync();
        var (bearer, _) = await srv.RegisterAsync("w179_mirror_reconnect");

        var (st1, sid1, _, msg1) = await srv.PostSessionAsync(bearer, EHero.Vanessa);
        Assert.Equal(HttpStatusCode.OK, st1);
        Assert.False(string.IsNullOrWhiteSpace(sid1));
        Assert.NotNull(msg1);

        var sess1 = srv.Sessions.Get(sid1!);
        Assert.NotNull(sess1);
        string originalRunId = sess1!.RunId;

        // 模拟镜中对决最终关慢命令正在 session.Gate 内长时间执行
        await sess1.Gate.WaitAsync();
        try
        {
            // 客户端超时断连，先发 DELETE /sessions（仅 500ms 等待并 MarkDetachRequested），再立刻发 POST /sessions 重连
            var delStatus = await srv.DeleteSessionAsync(bearer, sid1!);
            Assert.Equal(HttpStatusCode.OK, delStatus);
            Assert.True(sess1.IsDetachRequested);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var sw = Stopwatch.StartNew();
            var (st2, sid2, _, msg2) = await srv.PostSessionAsync(bearer, EHero.Vanessa, cts.Token);
            sw.Stop();

            _output.WriteLine($"[BugA-Reconnect] DELETE->POST /sessions elapsed={sw.ElapsedMilliseconds}ms, status={st2}, sid2={sid2}");
            Assert.Equal(HttpStatusCode.OK, st2);
            Assert.False(string.IsNullOrWhiteSpace(sid2));
            Assert.NotEqual(sid1, sid2);
            Assert.NotNull(msg2);
            Assert.True(sw.ElapsedMilliseconds < 2000, $"重连 POST /sessions 不应被旧 Gate 拖慢：{sw.ElapsedMilliseconds}ms");

            var sess2 = srv.Sessions.Get(sid2!);
            Assert.NotNull(sess2);
            Assert.Equal(originalRunId, sess2!.RunId);
            var handle2 = SessionRegistry.Get(sid2!);
            Assert.NotNull(handle2);
            Assert.Equal(originalRunId, handle2!.Run.RunId);
            // 旧会话必须已被驱逐，不再占坑 SessionStore
            Assert.Null(srv.Sessions.Get(sid1!));
        }
        finally
        {
            sess1.Gate.Release();
        }
    }

    [Fact]
    public async Task BugA_ConcedeAndSupersededCommand_DoNotDeadlock_AndFenceStaleSessionWrites()
    {
        await using var srv = await MiniServerHarness.StartAsync();
        var (bearer, acc) = await srv.RegisterAsync("w179_fence_and_concede");

        var (st1, sid1, rid1, _) = await srv.PostSessionAsync(bearer, EHero.Vanessa);
        Assert.Equal(HttpStatusCode.OK, st1);
        var sess1 = srv.Sessions.Get(sid1!);
        Assert.NotNull(sess1);
        var handle1 = SessionRegistry.Get(sid1!);
        Assert.NotNull(handle1);

        // 1. 模拟旧会话 Gate 被慢命令占住期间客户端发起重连，随后挂在旧 Gate 上的慢命令才获锁放行
        await sess1!.Gate.WaitAsync();
        Task<(HttpStatusCode Status, INetMessage? Message)> staleCmdTask;
        string? sid2;
        try
        {
            staleCmdTask = srv.PostCommandAsync(bearer, sid1!, rid1 + 1, new ExitCurrentStateCommand());

            using var ctsReconnect = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var (st2, newSid, _, _) = await srv.PostSessionAsync(bearer, EHero.Vanessa, ctsReconnect.Token);
            Assert.Equal(HttpStatusCode.OK, st2);
            sid2 = newSid;
            Assert.NotNull(sid2);
            Assert.NotEqual(sid1, sid2);

            // 在新会话上推进明确可观测的权威状态并写入 SQLite
            var handle2 = SessionRegistry.Get(sid2!);
            Assert.NotNull(handle2);
            handle2!.Run.SetBasePlayerAttribute(EPlayerAttributeType.Gold, 777);
            srv.Db.SaveRunSnapshot(handle2.Run, acc.AccountId.ToString("N"));
            // 故意让旧内存句柄带着陈旧 Gold=123，若旧命令未被 Fence 拦截将把数据库冲成 123
            handle1!.Run.SetBasePlayerAttribute(EPlayerAttributeType.Gold, 123);
        }
        finally
        {
            sess1.Gate.Release();
        }

        var (staleStatus, _) = await staleCmdTask;
        _output.WriteLine($"[BugA-Fence] staleCommand status={staleStatus}, sid1={sid1}, sid2={sid2}");
        Assert.Equal(HttpStatusCode.Gone, staleStatus);

        var latestRow = srv.Db.LoadLatestActiveRun(acc.AccountId);
        Assert.NotNull(latestRow);
        Assert.True(RunSnapshotSerializer.TryDeserialize(latestRow!.Snapshot, SharedGameDataFixture.Shared.Repo, out var loadedRun, out _));
        Assert.Equal(777, loadedRun!.PlayerAttributes.GetValueOrDefault(EPlayerAttributeType.Gold, 0));

        // 2. 验证 POST /runs/active/concede 遭遇慢命令持锁 Gate 时同样不得死等
        var sess2 = srv.Sessions.Get(sid2!);
        Assert.NotNull(sess2);
        await sess2!.Gate.WaitAsync();
        try
        {
            using var ctsConcede = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var sw = Stopwatch.StartNew();
            var concedeStatus = await srv.ConcedeActiveAsync(bearer, ctsConcede.Token);
            sw.Stop();
            _output.WriteLine($"[BugA-Concede] elapsed={sw.ElapsedMilliseconds}ms, status={concedeStatus}");
            Assert.Equal(HttpStatusCode.OK, concedeStatus);
            Assert.True(sw.ElapsedMilliseconds < 2000, $"投降接口不应被旧 Gate 死等阻塞：{sw.ElapsedMilliseconds}ms");
            Assert.Null(srv.Db.LoadLatestActiveRun(acc.AccountId));
        }
        finally
        {
            sess2.Gate.Release();
        }
    }

    // ── 2. Bug A（性能侧）：无尽 Day 41 150 技能 + 10 满附魔钻石物品进入镜中对决最终关 ──

    [Fact]
    public void BugA_Day41MirrorWorldFinalBoss_150Skills_10MultiEnchantItems_BenchmarkAndBudget()
    {
        var fx = SharedGameDataFixture.Shared;
        string modsRoot = Path.Combine(RepoRoot, "mods");
        string modDir = Path.Combine(modsRoot, "mirror-world");
        Assert.True(Directory.Exists(modDir), $"Missing mirror-world mod at {modDir}");

        var issues = new List<ModValidationIssue>();
        var pkg = ModLoader.LoadSinglePackage(modDir, "mirror-world", issues);
        Assert.NotNull(pkg);

        var registry = ModRegistry.CreateIsolated(fx.Repo, fx.CreateValidCardIdsCopy());
        var loadReport = registry.LoadPackages([pkg!], modsRoot, fx.Repo, fx.CreateValidCardIdsCopy(), keepPreviousOnError: false);
        Assert.True(loadReport.Succeeded, string.Join(" | ", loadReport.Issues.Select(i => $"{i.Code}:{i.Message}")));
        var mergedRepo = registry.ActiveRepository;
        var mergedMechs = registry.MechanicsById;
        var encTpl = mergedRepo.GetCard("mirror-world:enc_mirror_boss");
        Assert.NotNull(encTpl);

        var p1 = PlayerStateFactory.Create(
            playerId: "p1",
            displayName: "Day41Endless",
            hero: "Vanessa",
            initialHealthMax: 50000,
            unlockedHandSlots: 10);

        // 10 件小尺寸高触发钻石物品，每件挂 2~3 个常见附魔模拟无尽 Day 41 满编
        var sampleItems = mergedRepo.CardsById.Values
            .Where(c => string.Equals(c.Type, "Item", StringComparison.OrdinalIgnoreCase)
                && string.Equals(c.Size, "Small", StringComparison.OrdinalIgnoreCase)
                && c.Tiers.ContainsKey("Diamond")
                && c.Tiers["Diamond"].Attributes.GetValueOrDefault("CooldownMax", 0) is >= 2000 and <= 5000
                && c.Enchantments is { Count: >= 3 })
            .Take(10)
            .ToList();
        Assert.Equal(10, sampleItems.Count);
        for (int i = 0; i < sampleItems.Count; i++)
        {
            var enchNames = sampleItems[i].Enchantments!.Keys.Take(3).ToList();
            var inst = new CardInstance(sampleItems[i], CardTier.Diamond, enchNames[0], $"p1_d41_itm_{i}");
            foreach (string extra in enchNames.Skip(1))
            {
                inst.PermanentExtraEnchantments.Add(extra);
                inst.ExtraEnchantments.Add(extra);
            }
            Assert.True(p1.Hand.TryAddAuto(inst));
        }

        // 150 个真实技能（复现 BUG-5HPU 中 GetOpponentBoardTargets(164) 级别的技能密度）
        var sampleSkills = mergedRepo.CardsById.Values
            .Where(c => string.Equals(c.Type, "Skill", StringComparison.OrdinalIgnoreCase)
                && c.Tiers.Count > 0
                && !c.Id.StartsWith("hex_", StringComparison.OrdinalIgnoreCase))
            .Take(150)
            .ToList();
        Assert.True(sampleSkills.Count >= 120);
        for (int i = 0; i < sampleSkills.Count; i++)
        {
            var tier = SpawnQueryEngine.ClampToSupportedTier(sampleSkills[i], CardTier.Diamond);
            p1.Skills.Add(new CardInstance(sampleSkills[i], tier, null, $"p1_d41_sk_{i}"));
        }
        p1.PrepareForCombat();

        var swBuild = Stopwatch.StartNew();
        var frozen = PlayerStateFactory.ClonePlayerStateForMirrorSnapshot(p1);
        var mirrorBoss = PlayerStateFactory.BuildDayStartMirrorBossPlayer(encTpl!, frozen, p1, mergedRepo);
        swBuild.Stop();

        var swAura = Stopwatch.StartNew();
        AuraEngine.RecalculateAuras(p1, mirrorBoss, RuleScope.OutOfCombat, day: 41, hour: 1, mergedRepo);
        swAura.Stop();

        var swSim = Stopwatch.StartNew();
        var result = CombatSimulator.Simulate(
            mergedRepo,
            p1,
            mirrorBoss,
            seed: 20261221,
            combatType: "PVE",
            recordTimeline: true,
            recordEvents: true,
            syncPermanentChanges: false,
            modifiers: null,
            mechanicDefinitionsOverride: mergedMechs);
        swSim.Stop();

        _output.WriteLine(
            $"[BugA-Day41Mirror] p1Skills={p1.Skills.Count}, bossSkills={mirrorBoss.Skills.Count}, " +
            $"build={swBuild.ElapsedMilliseconds}ms, aura={swAura.ElapsedMilliseconds}ms, sim={swSim.ElapsedMilliseconds}ms, " +
            $"durationMs={result.DurationMs}, events={result.Events.Count}, frames={result.Timeline.Count}");

        Assert.True(result.Timeline.Count > 0);
        Assert.True(
            swBuild.ElapsedMilliseconds + swAura.ElapsedMilliseconds + swSim.ElapsedMilliseconds < 5000,
            $"Day 41 镜像最终关耗时超预算：build={swBuild.ElapsedMilliseconds}ms, aura={swAura.ElapsedMilliseconds}ms, sim={swSim.ElapsedMilliseconds}ms");
    }

    // ── 3. Bug C（跨员协同 RunEngine.cs:15048）：单开自动装备闪卡时 PvP 对手应带全部已拥有闪卡 ──

    [Fact]
    public void BugC_BuildRichSimPvpOpponent_AutoEquipWithoutUnlockAll_UsesAllOwnedWhitelistedFoilSkins()
    {
        var fx = SharedGameDataFixture.Shared;
        string tempDir = Path.Combine(Path.GetTempPath(), "bazaar_w179_bugc_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            using var db = new Persistence(Path.Combine(tempDir, "bazaar.db"));
            var accounts = new AccountStore(db);

            // 先用临时账号查询真实白名单内的合法闪卡皮肤 ID
            var probe = accounts.LoginByNameWithSecret("foil_probe", "Pass#1234", allowAutoBindSecret: true).Account!;
            accounts.UpdateFoilSkinPreferences(probe, unlockAllFoilCardSkins: true, autoEquipAllFoilSkins: true);
            var whitelistedSkins = TempoNetEndpoints.ResolveEffectiveHeroCardSkinIds(probe, accounts, null, fx.Repo);
            Assert.True(whitelistedSkins.Length >= 2, "白名单应至少包含 2 张合法闪卡皮肤");
            string skin1 = whitelistedSkins[0];
            string skin2 = whitelistedSkins[1];

            // 目标账号：UnlockAll=false, AutoEquip=true；已真实拥有 skin1 + skin2，但手动 Loadout 仅配了 skin1
            var target = accounts.LoginByNameWithSecret("foil_target", "Pass#1234", allowAutoBindSecret: true).Account!;
            target.OpenedCardSkinIds.Add(skin1);
            target.OpenedCardSkinIds.Add(skin2);
            target.HeroLoadouts["Vanessa"] = new AccountStore.HeroLoadoutState
            {
                CardSkinIds = new List<string> { skin1 },
            };
            accounts.UpdateFoilSkinPreferences(target, unlockAllFoilCardSkins: false, autoEquipAllFoilSkins: true);

            var (_, engine) = CreateStandaloneRun(hero: EHero.Vanessa, accounts: accounts);
            var method = typeof(RunEngine).GetMethod("BuildRichSimPvpOpponent", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(method);

            var simOpp = (SimPvpOpponent)method!.Invoke(engine, new object[]
            {
                target.Username,
                target.AccountId.ToString(),
                EHero.Vanessa,
                5u,
                15,
                8,
                1200,
            })!;

            var equipped = simOpp.PlayerLoadout?.cardSkinIds ?? Array.Empty<string>();
            _output.WriteLine($"[BugC] equippedCount={equipped.Length}, hasSkin1={equipped.Contains(skin1, StringComparer.OrdinalIgnoreCase)}, hasSkin2={equipped.Contains(skin2, StringComparer.OrdinalIgnoreCase)}");
            Assert.Contains(skin1, equipped, StringComparer.OrdinalIgnoreCase);
            Assert.Contains(skin2, equipped, StringComparer.OrdinalIgnoreCase);
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    // ── 4. Bug D：鱼饵 Chum 在声望 1/20 绝境守赢（Fate's Legacy 升级全部物品至黄金）时应触发生成食人鱼 ──

    [Theory]
    [InlineData(EInventorySection.Hand)]
    [InlineData(EInventorySection.Stash)]
    public void BugD_Chum_UpgradedByFatesLegacy_DispatchesOnCardUpgraded_AndSpawnsPiranha(EInventorySection chumSection)
    {
        var fx = SharedGameDataFixture.Shared;
        var (run, engine) = CreateStandaloneRun(hero: EHero.Vanessa, day: 8, gold: 50, seed: 20261221);
        run.State = ERunState.Encounter;
        run.CurrentEncounterId = "2a43c50c-a622-4f4c-ae7c-3a6a4d4c9c33"; // Fates context
        run.SelectionRules = new TSelectionContextRules
        {
            SelectionIsFree = true,
            CanSelectMultiple = false,
            CanExit = false,
        };

        var chum = AddOwnedItem(
            run,
            fx.Repo,
            fx.Pool,
            ChumId,
            ETier.Silver,
            chumSection,
            EContainerSocketId.Socket_0,
            enchantment: EEnchantmentType.Fiery);

        var fatesStep = PutSelectionCard(run, fx.Repo, fx.Pool, FatesLegacyStepId, ECardType.EncounterStep, ETier.Diamond);

        var outcome = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(fatesStep.InstanceId) });
        Assert.Null(outcome.Error);

        Assert.Equal(ETier.Gold, chum.Tier);

        var piranhas = run.Cards.Values
            .Where(c => c.Owner == ECombatantId.Player && c.TemplateId == Guid.Parse(PiranhaId))
            .ToList();
        _output.WriteLine($"[BugD-{chumSection}] chumTier={chum.Tier}, piranhaCount={piranhas.Count}, events={string.Join(",", outcome.Events.Select(e => e.GetType().Name))}");

        Assert.NotEmpty(piranhas);
        Assert.Equal(ETier.Gold, piranhas[0].Tier);
    }

    [Fact]
    public void BugD_Chum_UpgradedByStepUpgradeStashItems_DispatchesOnCardUpgraded_AndSpawnsPiranha()
    {
        var fx = SharedGameDataFixture.Shared;
        string modsRoot = Path.Combine(RepoRoot, "mods");
        string modDir = Path.Combine(modsRoot, "wonderland-expeditions");
        Assert.True(Directory.Exists(modDir), $"Missing wonderland-expeditions mod at {modDir}");

        var issues = new List<ModValidationIssue>();
        var pkg = ModLoader.LoadSinglePackage(modDir, "wonderland-expeditions", issues);
        Assert.NotNull(pkg);

        var registry = ModRegistry.CreateIsolated(fx.Repo, fx.CreateValidCardIdsCopy());
        var loadReport = registry.LoadPackages([pkg!], modsRoot, fx.Repo, fx.CreateValidCardIdsCopy(), keepPreviousOnError: false);
        Assert.True(loadReport.Succeeded, string.Join(" | ", loadReport.Issues.Select(i => $"{i.Code}:{i.Message}")));

        var mergedRepo = registry.ActiveRepository;
        var mergedPool = fx.CreateIsolatedCardPool();
        mergedPool.ApplyRepositoryOverlay(mergedRepo);

        var (run, engine) = CreateStandaloneRun(
            hero: EHero.Vanessa,
            day: 8,
            gold: 50,
            seed: 20261221,
            repoOverride: mergedRepo,
            poolOverride: mergedPool);
        run.State = ERunState.Encounter;
        run.CurrentEncounterId = "wonderland-expeditions:enc_4d_stash";
        run.SelectionRules = new TSelectionContextRules
        {
            SelectionIsFree = true,
            CanSelectMultiple = false,
            CanExit = false,
        };

        var chum = AddOwnedItem(
            run,
            mergedRepo,
            mergedPool,
            ChumId,
            ETier.Silver,
            EInventorySection.Stash,
            EContainerSocketId.Socket_0);

        const string stepId = "wonderland-expeditions:step_4d_upgrade_stash";
        var stepTpl = mergedRepo.GetCard(stepId);
        Assert.NotNull(stepTpl);
        var stepEntry = new RunState.CardEntry
        {
            InstanceId = "stp_bugd_stash_upg",
            TemplateId = StandaloneCardIdentity.ResolveWireGuid(stepId),
            CustomCardId = stepId,
            Type = ECardType.EncounterStep,
            Size = ECardSize.Medium,
            Tier = ETier.Diamond,
            CoreCard = new CardInstance(stepTpl!, CardTier.Diamond, null, "stp_bugd_stash_upg"),
        };
        run.Cards[stepEntry.InstanceId] = stepEntry;
        run.SelectionSet.Clear();
        run.SelectionSet.Add(stepEntry.InstanceId);

        var outcome = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(stepEntry.InstanceId) });
        Assert.Null(outcome.Error);
        Assert.Equal(ETier.Gold, chum.Tier);

        var piranhas = run.Cards.Values
            .Where(c => c.Owner == ECombatantId.Player && c.TemplateId == Guid.Parse(PiranhaId))
            .ToList();
        _output.WriteLine($"[BugD-UpgradeStash] chumTier={chum.Tier}, piranhaCount={piranhas.Count}");
        Assert.NotEmpty(piranhas);
        Assert.Equal(ETier.Gold, piranhas[0].Tier);
    }

    // ── 5. Bug F：双龙 Hero8 持有巡演大巴 Tour Bus 进入街头庆典 Street Festival 必须出现专属选项 ──

    [Theory]
    [InlineData(EInventorySection.Hand, ETier.Silver)]
    [InlineData(EInventorySection.Stash, ETier.Silver)]
    [InlineData(EInventorySection.Hand, ETier.Diamond)]
    public void BugF_Hero8WithTourBus_AtStreetFestival_OffersVisitHeroMerchant_AndDealsHeroMerchants(
        EInventorySection tourBusSection,
        ETier tourBusTier)
    {
        var fx = SharedGameDataFixture.Shared;
        var (run, engine) = CreateStandaloneRun(hero: EHero.Hero8, day: 6, hour: 2, gold: 100, seed: 20261221);
        AddOwnedItem(run, fx.Repo, fx.Pool, TourBusId, tourBusTier, tourBusSection, EContainerSocketId.Socket_0);

        run.State = ERunState.Choice;
        run.SelectionSet.Clear();
        var festivalCard = PutSelectionCard(run, fx.Repo, fx.Pool, StreetFestivalId, ECardType.EventEncounter, ETier.Gold);

        var enterOutcome = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(festivalCard.InstanceId) });
        Assert.Null(enterOutcome.Error);
        Assert.Equal(ERunState.Encounter, run.State);

        var shelfCards = run.SelectionSet
            .Where(id => !string.Equals(id, run.ActiveEncounterCardInstanceId, StringComparison.Ordinal))
            .Select(id => run.Cards[id])
            .ToList();
        _output.WriteLine(
            $"[BugF-{tourBusSection}-{tourBusTier}] Street Festival dealt ({shelfCards.Count}): " +
            string.Join(" | ", shelfCards.Select(c => $"{c.TemplateId}({fx.Repo.GetCard(c.TemplateId.ToString())?.InternalName})[{c.Type}]")));

        var visitStep = shelfCards.FirstOrDefault(c => c.TemplateId == Guid.Parse(VisitHeroMerchantStepId));
        Assert.NotNull(visitStep);

        var selectStepOutcome = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(visitStep!.InstanceId) });
        Assert.Null(selectStepOutcome.Error);

        var heroMerchants = run.SelectionSet
            .Where(id => !string.Equals(id, run.ActiveEncounterCardInstanceId, StringComparison.Ordinal))
            .Select(id => run.Cards[id])
            .ToList();
        _output.WriteLine(
            $"[BugF-HeroMerchants] count={heroMerchants.Count}: " +
            string.Join(" | ", heroMerchants.Select(c => $"{c.TemplateId}({fx.Repo.GetCard(c.TemplateId.ToString())?.InternalName})")));

        Assert.Equal(3, heroMerchants.Count);
        Assert.DoesNotContain(heroMerchants, c => c.TemplateId == Guid.Parse(DragonsHeroMerchantId));
    }

    // ── 6. Bug H：航空站 Aerodrome 连续刷新与切换下一遭遇不得残留旧 EventEncounter 卡 ──

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BugH_Aerodrome_ConsecutiveRerollsAndEnterNextEncounter_NeverRetainsStaleEncounterCard(bool enableEndlessExtraSlots)
    {
        var fx = SharedGameDataFixture.Shared;
        var rules = new CustomRunRuleSet
        {
            IsEndless = enableEndlessExtraSlots,
        };

        var (run, engine) = CreateStandaloneRun(
            hero: EHero.Vanessa,
            day: 21,
            hour: 2,
            gold: 500,
            seed: 20261221,
            customRules: rules);

        run.State = ERunState.Choice;
        run.SelectionSet.Clear();
        var aeroCard = PutSelectionCard(run, fx.Repo, fx.Pool, AerodromeId, ECardType.EventEncounter, ETier.Diamond);

        var enterOutcome = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(aeroCard.InstanceId) });
        Assert.Null(enterOutcome.Error);
        Assert.Equal(ERunState.Encounter, run.State);

        List<string> GetNonParentShelfIds() => run.SelectionSet
            .Where(id => !string.Equals(id, run.ActiveEncounterCardInstanceId, StringComparison.Ordinal))
            .ToList();

        List<RunState.CardEntry> GetUnownedNonParentCards() => run.Cards.Values
            .Where(c => c.Owner == null && !string.Equals(c.InstanceId, run.ActiveEncounterCardInstanceId, StringComparison.Ordinal))
            .ToList();

        var initialShelf = GetNonParentShelfIds();
        _output.WriteLine($"[BugH extra={enableEndlessExtraSlots}] enter shelf={initialShelf.Count}, unownedNonParent={GetUnownedNonParentCards().Count}");
        Assert.Single(initialShelf);
        Assert.Single(GetUnownedNonParentCards());

        string prevInstanceId = initialShelf[0];
        for (int r = 1; r <= 5; r++)
        {
            var rerollOutcome = engine.Handle(new RerollCommand());
            Assert.Null(rerollOutcome.Error);

            var shelfAfter = GetNonParentShelfIds();
            var unownedAfter = GetUnownedNonParentCards();
            var preEvents = rerollOutcome.PreSplitGameSim?.Events ?? new List<IGameSimEvent>();
            var postEvents = rerollOutcome.SecondaryGameSimEvents ?? rerollOutcome.Events;
            var allEvents = preEvents.Concat(postEvents).ToList();
            var disposedIds = allEvents.OfType<GameSimEventCardDisposed>().Select(e => e.InstanceId).ToList();
            var dealtIds = allEvents.OfType<GameSimEventCardDealt>().Select(e => e.InstanceId).ToList();
            bool hasPreStateTransition = preEvents.Any(e => e is GameSimEventStateTransitioned st && st.ToState == ERunState.Encounter);
            bool preHasDispose = preEvents.Any(e => e is GameSimEventCardDisposed d && d.InstanceId == prevInstanceId);
            bool preHasDealt = preEvents.Any(e => e is GameSimEventCardDealt);
            bool postHasDealt = postEvents.Any(e => e is GameSimEventCardDealt);
            bool hasTailSync = rerollOutcome.AppendStateSyncAtTail;

            _output.WriteLine(
                $"[BugH extra={enableEndlessExtraSlots}] reroll#{r}: prev={prevInstanceId}, shelf={shelfAfter.Count}({string.Join(",", shelfAfter)}), " +
                $"unowned={unownedAfter.Count}, preSplit={rerollOutcome.PreSplitGameSim != null}, preDispose={preHasDispose}, " +
                $"preStateTrans={hasPreStateTransition}, preDealt={preHasDealt}, postDealt={postHasDealt}, tailSync={hasTailSync}");

            Assert.Single(shelfAfter);
            Assert.Single(unownedAfter);
            Assert.Contains(prevInstanceId, disposedIds);
            Assert.DoesNotContain(prevInstanceId, run.Cards.Keys);
            Assert.DoesNotContain(prevInstanceId, run.SelectionSet);

            // Bug H 核心线缆契约：非商品（EventEncounter）刷新必须走 2 帧拆包：
            // Frame 1 (PreSplitGameSim): CardDisposed(旧EventEncounter) + StateTransitioned(Encounter, Aerodrome)，且不得提前包含新卡；
            // Frame 2 (SecondaryGameSimEvents): CardDealt(新EventEncounter) + RerollCostChanged，且不得强挂破坏性 GameStateSync。
            Assert.NotNull(rerollOutcome.PreSplitGameSim);
            Assert.NotNull(rerollOutcome.SecondaryGameSimEvents);
            Assert.True(preHasDispose, "Frame 1 必须先销毁旧 EventEncounter 卡");
            Assert.True(hasPreStateTransition, "Frame 1 必须发射 StateTransitioned(Encounter) 触发客户端 CleanupVisibleCardsMissingFromEntities 同步清理旧卡");
            Assert.False(preHasDealt, "Frame 1 严禁混入新 CardDealt");
            Assert.False(rerollOutcome.PreSplitGameSim!.Cards.ContainsKey(shelfAfter[0]), "Frame 1 Cards 快照严禁提前泄漏新发遭遇卡");
            Assert.True(postHasDealt, "Frame 2 必须发射新 EventEncounter 的 CardDealt");
            Assert.False(hasTailSync, "不得强挂尾部 GameStateSync 撞毁 SpawnCards");
            Assert.Single(dealtIds);
            prevInstanceId = shelfAfter[0];
        }

        // 进入当前选出的下一个遭遇
        var enterNextOutcome = engine.Handle(new SelectEncounterCommand { InstanceId = new InstanceId(prevInstanceId) });
        Assert.Null(enterNextOutcome.Error);
        Assert.DoesNotContain(
            run.Cards.Values,
            c => c.Owner == null && string.Equals(c.InstanceId, aeroCard.InstanceId, StringComparison.Ordinal));
    }

    // ── 7. Bug J：版本乱战历史版 Yo-Yo（v5_1.0.0 青铜起始 / v30_5.0.0 黄金起始）商店合并升级不卡死 ──

    [Theory]
    [InlineData("v5_1.0.0", ETier.Bronze, ETier.Silver)]
    [InlineData("v30_5.0.0", ETier.Gold, ETier.Diamond)]
    public void BugJ_VersionChaos_HistoricalYoYo_BuyFuseUpgrade_SucceedsAndKeepsShopResponsive(
        string stateKey,
        ETier startTier,
        ETier expectedUpgradedTier)
    {
        var fx = SharedGameDataFixture.Shared;
        string tempDir = Path.Combine(Path.GetTempPath(), "bazaar_w179_bugj_" + Guid.NewGuid().ToString("N"));
        string modsDir = Path.Combine(tempDir, "mods");
        string stateDir = Path.Combine(tempDir, "state");
        Directory.CreateDirectory(modsDir);
        Directory.CreateDirectory(stateDir);
        try
        {
            var pool = fx.CreateIsolatedCardPool();
            var monsters = fx.CreateMonstersCopy();
            var modHost = new ServerModHost(fx.Repo, fx.DataDir, stateDir, fx.CreateValidCardIdsCopy(), modsRootOverride: modsDir);
            var monsterStore = new MonsterPoolStore(monsters, modHost.ActiveRepository);
            modHost.BindPools(pool, monsterStore);

            Assert.True(modHost.HistoricalCatalog.IsLoaded, "历史卡目录应加载成功");

            var rules = new CustomRunRuleSet
            {
                MutatorIds = new List<string> { MutatorCatalog.VersionChaos },
                HistoricalCardOverrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    [YoYoId] = stateKey,
                },
            };
            var selection = RunContentSelection.FromRules(rules);
            var runModCtx = modHost.ResolveRunModContext(
                selection,
                pool,
                monsters,
                CardArchetypeIndex.Build(pool, fx.Repo));

            var (run, engine) = CreateStandaloneRun(
                hero: EHero.Pygmalien,
                day: 5,
                gold: 100,
                seed: 20261221,
                customRules: rules,
                modHost: modHost,
                repoOverride: runModCtx.Repository,
                poolOverride: runModCtx.Pool,
                runModContext: runModCtx,
                modRuntimeContext: runModCtx.RuntimeContext);

            // 模拟进入真实商人商店（解析真实存在的商人模板）
            var realMerchant = engine.ActiveRepository.CardsById.Values.First(c =>
                string.Equals(c.Type, "EventEncounter", StringComparison.OrdinalIgnoreCase)
                && c.Tags.Contains("Merchant", StringComparer.OrdinalIgnoreCase)
                && !string.Equals(c.SpawningEligibility, "Never", StringComparison.OrdinalIgnoreCase));
            run.State = ERunState.Encounter;
            run.CurrentEncounterId = realMerchant.Id;
            run.SelectionRules = new TSelectionContextRules
            {
                CanSelectMultiple = true,
                SelectionIsFree = false,
                CanExit = true,
            };

            var handYoYo = AddOwnedItem(run, engine.ActiveRepository, engine.ActivePool, YoYoId, startTier, EInventorySection.Hand, EContainerSocketId.Socket_0);
            var shelfYoYo = PutSelectionCard(run, engine.ActiveRepository, engine.ActivePool, YoYoId, ECardType.Item, startTier);
            shelfYoYo.Attributes[ECardAttributeType.BuyPrice] = 4;

            // 额外放一件普通商品用于验证升级后商店仍可正常买卡不卡死
            var otherTpl = engine.ActiveRepository.CardsById.Values.First(c =>
                c.Type == "Item" && c.Size == "Small" && c.Tiers.ContainsKey("Bronze") && !string.Equals(c.Id, YoYoId, StringComparison.OrdinalIgnoreCase));
            var shelfOther = PutSelectionCard(run, engine.ActiveRepository, engine.ActivePool, otherTpl.Id, ECardType.Item, ETier.Bronze);
            shelfOther.Attributes[ECardAttributeType.BuyPrice] = 2;

            var fuseOutcome = engine.Handle(new SelectItemCommand
            {
                InstanceId = new InstanceId(shelfYoYo.InstanceId),
                Section = EInventorySection.Hand,
            });
            Assert.Null(fuseOutcome.Error);

            _output.WriteLine(
                $"[BugJ-{stateKey}] handTier={handYoYo.Tier}, events={string.Join(",", fuseOutcome.Events.Select(e => e.GetType().Name))}, " +
                $"remainingShelf={run.SelectionSet.Count}");

            Assert.Equal(expectedUpgradedTier, handYoYo.Tier);
            Assert.Contains(fuseOutcome.Events, e => e is GameSimEventCardFused f && f.FusedInstanceId == handYoYo.InstanceId && f.NewTier == expectedUpgradedTier);
            Assert.Contains(fuseOutcome.Events, e => e is GameSimEventCardDisposed d && d.InstanceId == shelfYoYo.InstanceId);
            Assert.DoesNotContain(shelfYoYo.InstanceId, run.SelectionSet);
            Assert.DoesNotContain(shelfYoYo.InstanceId, run.Cards.Keys);

            // 关键：升级后立刻继续在商店买另一件商品，必须成功且不卡死
            var nextBuyOutcome = engine.Handle(new SelectItemCommand
            {
                InstanceId = new InstanceId(shelfOther.InstanceId),
                Section = EInventorySection.Hand,
            });
            Assert.Null(nextBuyOutcome.Error);
            Assert.Equal(ECombatantId.Player, shelfOther.Owner);
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void BugJ_VersionChaos_HistoricalRebindTierClamp_SyncsAttributesAndEmitsCardUpgradedEvent()
    {
        var fx = SharedGameDataFixture.Shared;
        string tempDir = Path.Combine(Path.GetTempPath(), "bazaar_w179_bugj_rebind_" + Guid.NewGuid().ToString("N"));
        string modsDir = Path.Combine(tempDir, "mods");
        string stateDir = Path.Combine(tempDir, "state");
        Directory.CreateDirectory(modsDir);
        Directory.CreateDirectory(stateDir);
        try
        {
            var pool = fx.CreateIsolatedCardPool();
            var monsters = fx.CreateMonstersCopy();
            var modHost = new ServerModHost(fx.Repo, fx.DataDir, stateDir, fx.CreateValidCardIdsCopy(), modsRootOverride: modsDir);
            var monsterStore = new MonsterPoolStore(monsters, modHost.ActiveRepository);
            modHost.BindPools(pool, monsterStore);
            Assert.True(modHost.HistoricalCatalog.IsLoaded);

            // Day 1: 玩家持有 v5_1.0.0（青铜起步）的 Bronze Yo-Yo
            var rules = new CustomRunRuleSet
            {
                MutatorIds = new List<string> { MutatorCatalog.VersionChaos },
                HistoricalCardOverrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    [YoYoId] = "v5_1.0.0",
                },
            };
            var ctxDay1 = modHost.ResolveRunModContext(
                RunContentSelection.FromRules(rules),
                pool,
                monsters,
                CardArchetypeIndex.Build(pool, fx.Repo));

            var (run, engine) = CreateStandaloneRun(
                hero: EHero.Pygmalien,
                day: 1,
                hour: 6,
                gold: 100,
                seed: 20261221,
                customRules: rules,
                modHost: modHost,
                repoOverride: ctxDay1.Repository,
                poolOverride: ctxDay1.Pool,
                runModContext: ctxDay1,
                modRuntimeContext: ctxDay1.RuntimeContext);

            var handYoYo = AddOwnedItem(run, engine.ActiveRepository, engine.ActivePool, YoYoId, ETier.Bronze, EInventorySection.Hand, EContainerSocketId.Socket_0);
            int bronzeBuyPrice = handYoYo.Attributes.GetValueOrDefault(ECardAttributeType.BuyPrice, 0);
            handYoYo.PendingForceSyncAttributes.Clear();

            // 模拟跨天版本乱战把 Yo-Yo 切换到 v30_5.0.0（黄金起步），检查 Rebind + 同步事件
            run.CustomRules.HistoricalCardOverrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [YoYoId] = "v30_5.0.0",
            };
            var dayAdvanceEvents = new List<IGameSimEvent>();
            var applyMethod = typeof(RunEngine).GetMethod("ApplyCurrentHistoricalOverridesInPlace", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(applyMethod);
            var pars = applyMethod!.GetParameters();
            if (pars.Length == 1)
                applyMethod.Invoke(engine, new object?[] { dayAdvanceEvents });
            else
                applyMethod.Invoke(engine, Array.Empty<object>());

            int goldBuyPrice = handYoYo.Attributes.GetValueOrDefault(ECardAttributeType.BuyPrice, 0);
            bool emittedUpgrade = dayAdvanceEvents.Any(e => e is GameSimEventCardUpgraded u && u.InstanceId == handYoYo.InstanceId && u.NewTier == ETier.Gold);
            _output.WriteLine(
                $"[BugJ-Rebind] tier={handYoYo.Tier}, buyPrice={bronzeBuyPrice}->{goldBuyPrice}, " +
                $"pendingForceSync={handYoYo.PendingForceSyncAttributes.Count}, emittedUpgrade={emittedUpgrade}");

            Assert.Equal(ETier.Gold, handYoYo.Tier);
            Assert.True(goldBuyPrice > bronzeBuyPrice, $"重绑升阶后 BuyPrice 必须同步更新：{bronzeBuyPrice}->{goldBuyPrice}");
            Assert.NotEmpty(handYoYo.PendingForceSyncAttributes);
            Assert.True(emittedUpgrade, "历史版本重绑导致品阶钳制变更时必须在事件流发射 GameSimEventCardUpgraded，防止客户端 CanFuse() 失步卡死商店");
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void BugJ_WonderlandShop_PreRollHistoricalRevisions_NotifiesOverrideMutationToAlignRunRepo()
    {
        var fx = SharedGameDataFixture.Shared;
        string tempDir = Path.Combine(Path.GetTempPath(), "bazaar_w179_bugj_preroll_" + Guid.NewGuid().ToString("N"));
        string modsDir = Path.Combine(tempDir, "mods");
        string stateDir = Path.Combine(tempDir, "state");
        Directory.CreateDirectory(modsDir);
        Directory.CreateDirectory(stateDir);
        try
        {
            var pool = fx.CreateIsolatedCardPool();
            var monsters = fx.CreateMonstersCopy();
            var modHost = new ServerModHost(fx.Repo, fx.DataDir, stateDir, fx.CreateValidCardIdsCopy(), modsRootOverride: modsDir);
            var monsterStore = new MonsterPoolStore(monsters, modHost.ActiveRepository);
            modHost.BindPools(pool, monsterStore);
            Assert.True(modHost.HistoricalCatalog.IsLoaded);

            var (run, _) = CreateStandaloneRun(
                hero: EHero.Pygmalien,
                day: 5,
                gold: 100,
                seed: 20261221,
                modHost: modHost,
                repoOverride: modHost.ActiveRepository,
                poolOverride: pool);

            var shop = new ShopEngine(run, pool, modHost.ActiveRepository, run.CustomRules)
            {
                HistoricalCatalog = modHost.HistoricalCatalog,
            };

            // 验证 ShopEngine 具备 OnHistoricalOverridesMutated 回调且 PreRollHistoricalRevisions 改写覆写表时会触发同步
            var callbackProp = typeof(ShopEngine).GetProperty("OnHistoricalOverridesMutated", BindingFlags.Instance | BindingFlags.Public);
            Assert.NotNull(callbackProp);
            int notified = 0;
            callbackProp!.SetValue(shop, new Action(() => notified++));

            var dealMethod = typeof(ShopEngine).GetMethod("DealWonderlandRuleShopItems", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(dealMethod);
            var shopRules = new EncounterShopRules
            {
                PreRollHistoricalRevisions = true,
            };
            var dealtList = new List<RunState.CardEntry>();
            var usedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            object?[] invokeArgs =
            {
                shopRules,
                "Pygmalien",
                5,
                dealtList,
                usedIds,
                0,
                null,
                0.0,
                new Random(20261221),
                null,
            };
            dealMethod!.Invoke(shop, invokeArgs);

            _output.WriteLine($"[BugJ-PreRoll] dealt={dealtList.Count}, overrides={run.CustomRules.HistoricalCardOverrides?.Count ?? 0}, notified={notified}");
            Assert.NotEmpty(dealtList);
            Assert.True((run.CustomRules.HistoricalCardOverrides?.Count ?? 0) > 0);
            Assert.True(notified > 0, "PreRollHistoricalRevisions 改写 HistoricalCardOverrides 后必须通知 RunEngine 刷新仓库与重绑已持有卡牌");
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    // ── 8. Item 6：纯本地离线开局核查（POST /sessions 无任何外网依赖或阻塞） ──

    [Fact]
    public async Task Item6_OfflineSessionStart_CompletesLocallyWithoutExternalNetwork()
    {
        await using var srv = await MiniServerHarness.StartAsync();
        var (bearer, _) = await srv.RegisterAsync("w179_offline_user");

        var sw = Stopwatch.StartNew();
        var (status, sid, rid, msg) = await srv.PostSessionAsync(bearer, EHero.Vanessa);
        sw.Stop();

        _output.WriteLine($"[Item6-Offline] POST /sessions elapsed={sw.ElapsedMilliseconds}ms, status={status}, sid={sid}, rid={rid}");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.False(string.IsNullOrWhiteSpace(sid));
        Assert.NotNull(msg);
        Assert.True(sw.ElapsedMilliseconds < 3000, $"本地开局不应阻塞：{sw.ElapsedMilliseconds}ms");
    }
}
