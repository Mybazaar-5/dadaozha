using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using BazaarCore.Data;
using BazaarCore.Models;
using BazaarCore.Runtime;
using BazaarCore.Tests.TestInfrastructure;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Infra.Commands;
using BazaarGameShared.Infra.Messages;
using BazaarServer.Accounts;
using BazaarServer.Data;
using BazaarServer.Endpoints;
using BazaarServer.Game;
using BazaarServer.Mods;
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

namespace BazaarCore.Tests;

/// <summary>
/// S21 PTR (v1.0.13631+) 双版本协议共存与 PC 客户端自适应全链路契约测试：
/// 1. 验证 GET /clients/status 与全部 11 个公开目录（含 ETag / If-None-Match 304、全模式解锁 progression、有效赛季、atlas 首字段 type、黑名单皮肤剔除）；
/// 2. 验证 POST /client-challenges 返回 201 且 100% 满足 ClientChallengeSolver 强格式与 0 难度 SHA-256 校验；
/// 3. 验证 POST /sessions、POST /accounts、GET /account、POST /tokens、PUT /accepted-terms-version、DELETE /sessions/{deviceId} 账号与令牌生命周期，以及中文 UTF-8 用户名透传与全 8 英雄（含 the_dragons）全解锁；
/// 4. 验证同一服务端上 POST /sessions 的双协议零冲突分流（JSON -> V2 账号登录；MessagePack 二进制 -> GameServerEndpoints 真实对局初始化），以及旧版 /api/* 正式服与安卓链路零回归；
/// 5. 验证 POST /runs -> POST /runs/{runId}/sessions -> GameServerEndpoints Bearer 互通 -> GET /account 活跃对局 -> DELETE /runs/{runId}，以及 PATCH /heroes/{hero}/loadout 持久化；
/// 6. 验证其余 V2 辅助端点（tutorials / messages / rankings / leaderboards / achievements / stamps / title / username / rental / purchases / account deletion）；
/// 7. 锁定 PC 客户端关键 S21 PTR 自适应源码契约（NoSteam、BazaarSdkV2Bridge、Unlocker、SpawnCards 5/6/7 参、GenerateUICard 3/4 参）。
/// </summary>
[Collection("GlobalStaticState")]
public sealed class BazaarSdkV2AndPtrAdaptTests
{
    private sealed class DualProtocolTestHost : IAsyncDisposable
    {
        public string TempDir { get; }
        public Persistence Db { get; }
        public AccountStore Accounts { get; }
        public SessionStore Sessions { get; }
        public CardPool Pool { get; }
        public WebApplication App { get; }
        public HttpClient Http { get; }

        private readonly List<string> _trackedSids = new();

        private DualProtocolTestHost(
            string tempDir,
            Persistence db,
            AccountStore accounts,
            SessionStore sessions,
            CardPool pool,
            WebApplication app,
            HttpClient http)
        {
            TempDir = tempDir;
            Db = db;
            Accounts = accounts;
            Sessions = sessions;
            Pool = pool;
            App = app;
            Http = http;
        }

        public void TrackSid(string sid)
        {
            if (!string.IsNullOrWhiteSpace(sid))
                _trackedSids.Add(sid);
        }

        public static async Task<DualProtocolTestHost> StartAsync()
        {
            var fx = SharedGameDataFixture.Shared;
            string tempDir = Path.Combine(Path.GetTempPath(), "bazaar_sdk_v2_ptr_" + Guid.NewGuid().ToString("N"));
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

            var app = builder.Build();
            BazaarStaticDataPipeline.UseBazaarRoutePrefixStrip(app);
            app.UseRouting();

            // 严格模拟 Program.cs 真实挂载顺序：V2 根路径 + 旧版 /api/* + MessagePack 游戏网关
            BazaarSdkV2Endpoints.Map(app);
            TempoNetEndpoints.Map(app);
            GameServerEndpoints.Map(app);

            await app.StartAsync();
            var http = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
            return new DualProtocolTestHost(tempDir, db, accounts, sessions, pool, app, http);
        }

        public async Task<(string AccessToken, string RefreshToken, string DeviceId, JsonDocument AuthDoc)> LoginViaSdkV2SteamAsync(
            string username,
            string? ticket = null,
            string? deviceId = null)
        {
            string dev = deviceId ?? ("dev-" + Guid.NewGuid().ToString("N")[..12]);
            using var req = new HttpRequestMessage(HttpMethod.Post, "/sessions");
            req.Headers.TryAddWithoutValidation("X-Bazaar-Sdk", "v2");
            req.Headers.TryAddWithoutValidation("X-Bazaar-Username-Utf8", Uri.EscapeDataString(username));
            req.Headers.TryAddWithoutValidation("X-Username", Uri.EscapeDataString(username));
            req.Content = JsonContent.Create(new
            {
                build = new
                {
                    version = "1.0.13631",
                    platform = "windows",
                    storefront = "steam",
                },
                previousDeviceId = dev,
                identity = new
                {
                    type = "steam",
                    ticket = ticket ?? ("FAKE-STEAM-TICKET-" + Guid.NewGuid().ToString("N")),
                },
            });

            using var resp = await Http.SendAsync(req);
            Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
            string json = await resp.Content.ReadAsStringAsync();
            var doc = JsonDocument.Parse(json);
            var sess = doc.RootElement.GetProperty("session");
            return (
                sess.GetProperty("accessToken").GetString()!,
                sess.GetProperty("refreshToken").GetString()!,
                sess.GetProperty("deviceId").GetString()!,
                doc);
        }

        public async ValueTask DisposeAsync()
        {
            foreach (string sid in _trackedSids)
            {
                try { SessionRegistry.Detach(sid); } catch { }
                try { GameServerEndpoints.DetachRidCache(sid); } catch { }
                try { Sessions.Remove(sid); } catch { }
            }
            try { Http.Dispose(); } catch { }
            try { await App.StopAsync(); } catch { }
            try { await App.DisposeAsync(); } catch { }
            try { SqliteConnection.ClearAllPools(); } catch { }
            try
            {
                if (Directory.Exists(TempDir))
                    Directory.Delete(TempDir, recursive: true);
            }
            catch { }
        }
    }

    // =========================================================================
    // 1. 客户端状态与全部 11 个公开目录（含 ETag / 304 与关键 Schema 约束）
    // =========================================================================

    [Fact]
    public async Task ClientsStatus_AndAllElevenCatalogs_MatchSdkSchemaAndEtag304()
    {
        await using var host = await DualProtocolTestHost.StartAsync();

        using var statusResp = await host.Http.GetAsync("/clients/status?platform=windows&storefront=steam&version=1.0.13631");
        Assert.Equal(HttpStatusCode.OK, statusResp.StatusCode);
        Assert.Contains("max-age=", statusResp.Headers.CacheControl?.ToString() ?? "", StringComparison.OrdinalIgnoreCase);

        using var statusDoc = JsonDocument.Parse(await statusResp.Content.ReadAsStringAsync());
        var root = statusDoc.RootElement;

        Assert.Equal("supported", root.GetProperty("client").GetProperty("status").GetString());
        Assert.Equal("1.0.13631", root.GetProperty("client").GetProperty("recommendedVersion").GetString());
        Assert.Equal("available", root.GetProperty("service").GetProperty("status").GetString());
        Assert.Equal((short)1, root.GetProperty("terms").GetProperty("version").GetInt16());

        var catalogsEl = root.GetProperty("catalogs");
        string[] expectedCatalogKeys =
        [
            "achievements",
            "announcements",
            "atlas",
            "cards",
            "collectibles",
            "offers",
            "progression",
            "rankLadder",
            "rewardCampaigns",
            "seasons",
            "titles",
        ];

        foreach (string key in expectedCatalogKeys)
        {
            var entry = catalogsEl.GetProperty(key);
            string href = entry.GetProperty("href").GetString()!;
            string tag = entry.GetProperty("tag").GetString()!;
            Assert.StartsWith("/", href, StringComparison.Ordinal);
            Assert.False(string.IsNullOrWhiteSpace(tag));

            // 首次 GET 必须 200 OK 且 ETag 与 /clients/status 中 tag 完全一致
            using var catResp = await host.Http.GetAsync(href);
            Assert.Equal(HttpStatusCode.OK, catResp.StatusCode);
            Assert.Equal(tag, catResp.Headers.ETag?.Tag);
            string catBody = await catResp.Content.ReadAsStringAsync();
            using var catDoc = JsonDocument.Parse(catBody);

            // 带 If-None-Match 二次请求必须 304 Not Modified
            using var req304 = new HttpRequestMessage(HttpMethod.Get, href);
            req304.Headers.TryAddWithoutValidation("If-None-Match", tag);
            using var resp304 = await host.Http.SendAsync(req304);
            Assert.Equal(HttpStatusCode.NotModified, resp304.StatusCode);

            // 逐项检验关键目录的结构不变式
            if (key == "progression")
            {
                Assert.True(catDoc.RootElement.GetProperty("pointsPerLevel").GetInt32() > 0);
                // levels 为空数组保证 BazaarSdk.HasUnlocked(RunMode/Screen) 恒返回 true
                Assert.Equal(0, catDoc.RootElement.GetProperty("levels").GetArrayLength());
            }
            else if (key == "seasons")
            {
                var seasons = catDoc.RootElement.EnumerateArray().ToList();
                Assert.NotEmpty(seasons);
                var s0 = seasons[0];
                string startsRaw = s0.GetProperty("startsAt").GetString()!;
                string endsRaw = s0.GetProperty("endsAt").GetString()!;
                // Bazaar.Sdk.Domain.JsonReader.ReadDateTimeOffset 硬编码 ExpectTimeToken(90='Z')，拒绝 "+00:00"
                Assert.EndsWith("Z", startsRaw, StringComparison.Ordinal);
                Assert.EndsWith("Z", endsRaw, StringComparison.Ordinal);
                Assert.DoesNotContain("+00:00", catBody, StringComparison.Ordinal);
                DateTimeOffset now = DateTimeOffset.UtcNow;
                Assert.True(s0.GetProperty("startsAt").GetDateTimeOffset() <= now);
                Assert.True(s0.GetProperty("endsAt").GetDateTimeOffset() >= now);
            }
            else if (key == "titles")
            {
                var titles = catDoc.RootElement.EnumerateArray().ToList();
                Assert.Contains(titles, t => t.GetProperty("id").GetInt16() == 0);
            }
            else if (key == "atlas")
            {
                var categories = catDoc.RootElement.GetProperty("categories").EnumerateArray().ToList();
                Assert.Equal(4, categories.Count);
                // StampRuleDtoJson.ReadType 严格要求 rule 对象的第一个属性必须是 "type"
                foreach (var c in categories)
                {
                    var firstProp = c.GetProperty("rule").EnumerateObject().First();
                    Assert.Equal("type", firstProp.Name);
                    Assert.Equal("count", firstProp.Value.GetString());
                }
            }
            else if (key == "rankLadder")
            {
                Assert.Equal(5, catDoc.RootElement.GetProperty("divisions").GetInt32());
                Assert.Equal(5, catDoc.RootElement.GetProperty("rules").GetArrayLength());
            }
            else if (key == "cards")
            {
                Assert.True(catDoc.RootElement.GetArrayLength() > 0, "真实 GameData.db 应产出非空 /cards 目录");
            }
            else if (key == "collectibles")
            {
                var items = catDoc.RootElement.EnumerateArray().ToList();
                Assert.True(items.Count > 0, "真实 GameData.db + 白名单应产出非空 /collectibles 目录");
                // 严禁下发战斗变身黑名单皮肤 a416f9477a147134cb1274f1c402bcd6
                Assert.DoesNotContain(items, it =>
                    string.Equals(
                        it.GetProperty("sourceId").GetGuid().ToString("N"),
                        "a416f9477a147134cb1274f1c402bcd6",
                        StringComparison.OrdinalIgnoreCase));
            }
        }
    }

    // =========================================================================
    // 2. 客户端工作量证明挑战（POST /client-challenges -> 201 + 合法 SHA-256 格式）
    // =========================================================================

    [Fact]
    public async Task ClientChallenges_Returns201_SatisfiesSdkSolverConstraints()
    {
        await using var host = await DualProtocolTestHost.StartAsync();

        using var resp = await host.Http.PostAsJsonAsync("/client-challenges", new { });
        Assert.Equal(HttpStatusCode.Created, resp.StatusCode);

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var root = doc.RootElement;
        string id = root.GetProperty("id").GetString()!;
        string nonce = root.GetProperty("nonce").GetString()!;
        int difficulty = root.GetProperty("difficulty").GetInt32();
        int expires = root.GetProperty("expiresInSeconds").GetInt32();

        // 对齐 Bazaar.Sdk ClientChallengeSolver 强校验
        Assert.Equal(32, id.Length);
        Assert.All(id, ch => Assert.InRange(ch, ' ', '~'));
        Assert.Equal(44, nonce.Length);
        byte[] nonceBytes = Convert.FromBase64String(nonce);
        Assert.Equal(32, nonceBytes.Length);
        Assert.Equal(0, difficulty);
        Assert.True(expires > 0);
    }

    // =========================================================================
    // 3. 账号登录 / 注册 / 刷新 / 协议同意 / 登出与全 8 英雄全解锁
    // =========================================================================

    [Fact]
    public async Task AuthLifecycle_SteamUtf8Username_UnlocksAll8HeroesAndRefreshesTokens()
    {
        await using var host = await DualProtocolTestHost.StartAsync();
        const string zhName = "大盗扎测试玩家";

        var (accessToken, refreshToken, deviceId, authDoc) = await host.LoginViaSdkV2SteamAsync(zhName);
        using (authDoc)
        {
            var root = authDoc.RootElement;
            Assert.False(root.GetProperty("client").GetProperty("upgradeRecommended").GetBoolean());

            var accEl = root.GetProperty("account");
            Assert.True(accEl.GetProperty("id").GetInt64() > 0);
            Assert.Equal("active", accEl.GetProperty("state").GetString());
            Assert.Equal("full", accEl.GetProperty("gameAccess").GetString());
            Assert.Equal((short)1, accEl.GetProperty("acceptedTermsVersion").GetInt16());

            var playerEl = accEl.GetProperty("player");
            Assert.Equal(zhName, playerEl.GetProperty("profile").GetProperty("username").GetString());
            Assert.Equal("legendary", playerEl.GetProperty("unlockedDifficulty").GetString());

            // 全部 8 个英雄（含 Hero8 -> the_dragons）全部拥有且非租借态
            var heroes = playerEl.GetProperty("heroes").EnumerateArray().ToList();
            string[] expectedHeroes = ["vanessa", "pygmalien", "dooley", "mak", "stelle", "jules", "karnok", "the_dragons"];
            Assert.Equal(expectedHeroes.Length, heroes.Count);
            foreach (string h in expectedHeroes)
            {
                var matched = heroes.Single(x => x.GetProperty("id").GetString() == h);
                Assert.False(matched.TryGetProperty("rentedRuns", out var rented) && rented.ValueKind != JsonValueKind.Null,
                    $"英雄 {h} 的 rentedRuns 必须为 null 才代表永久解锁");
            }

            Assert.True(playerEl.GetProperty("collectibles").GetArrayLength() > 0);
        }

        // AccountStore 中必须直接查到同一中文账号，保障 PTR 与正式服/启动器存档无缝延续
        var boundAccount = host.Accounts.FindByAccessToken("Bearer " + accessToken);
        Assert.NotNull(boundAccount);
        Assert.Equal(zhName, boundAccount!.Username);

        // GET /account 未带鉴权必须 401，带 Bearer 必须 200
        using (var unauthResp = await host.Http.GetAsync("/account"))
            Assert.Equal(HttpStatusCode.Unauthorized, unauthResp.StatusCode);

        using (var accReq = new HttpRequestMessage(HttpMethod.Get, "/account"))
        {
            accReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            using var accResp = await host.Http.SendAsync(accReq);
            Assert.Equal(HttpStatusCode.OK, accResp.StatusCode);
            using var accDoc = JsonDocument.Parse(await accResp.Content.ReadAsStringAsync());
            Assert.Equal(zhName, accDoc.RootElement.GetProperty("player").GetProperty("profile").GetProperty("username").GetString());
        }

        // PUT /accepted-terms-version -> 204
        using (var termsReq = new HttpRequestMessage(HttpMethod.Put, "/accepted-terms-version"))
        {
            termsReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            termsReq.Content = JsonContent.Create(new { version = 1 });
            using var termsResp = await host.Http.SendAsync(termsReq);
            Assert.Equal(HttpStatusCode.NoContent, termsResp.StatusCode);
        }

        // POST /tokens 刷新 -> 200 + 新 accessToken 生效
        string refreshedAccess;
        using (var tokResp = await host.Http.PostAsJsonAsync("/tokens", new { deviceId, refreshToken }))
        {
            Assert.Equal(HttpStatusCode.OK, tokResp.StatusCode);
            using var tokDoc = JsonDocument.Parse(await tokResp.Content.ReadAsStringAsync());
            refreshedAccess = tokDoc.RootElement.GetProperty("accessToken").GetString()!;
            Assert.False(string.IsNullOrWhiteSpace(refreshedAccess));
            Assert.Equal(deviceId, tokDoc.RootElement.GetProperty("deviceId").GetString());
        }
        Assert.NotNull(host.Accounts.FindByAccessToken("Bearer " + refreshedAccess));

        // POST /accounts 建号 -> 201
        using (var createAccResp = await host.Http.PostAsJsonAsync("/accounts", new
        {
            build = new { version = "1.0.13631", platform = "windows", storefront = "steam" },
            identity = new { type = "steam", ticket = "STEAM-NEW-ACC-TICKET" },
        }))
        {
            Assert.Equal(HttpStatusCode.Created, createAccResp.StatusCode);
        }

        // DELETE /sessions/{deviceId} -> 204 并撤销原令牌
        using (var delReq = new HttpRequestMessage(HttpMethod.Delete, $"/sessions/{deviceId}"))
        {
            delReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", refreshedAccess);
            using var delResp = await host.Http.SendAsync(delReq);
            Assert.Equal(HttpStatusCode.NoContent, delResp.StatusCode);
        }
        Assert.Null(host.Accounts.FindByAccessToken("Bearer " + refreshedAccess));
    }

    // =========================================================================
    // 4. 双协议核心铁律：POST /sessions JSON 与 MessagePack 零冲突 + 旧 /api/* 无回归
    // =========================================================================

    [Fact]
    public async Task DualProtocol_PostSessionsCoexistence_AndEndToEndPtrRunBridge()
    {
        await using var host = await DualProtocolTestHost.StartAsync();

        // A. PTR V2 JSON 登录（POST /sessions + application/json -> 201）
        var (v2AccessToken, _, _, authDoc) = await host.LoginViaSdkV2SteamAsync("PtrDualCoexistPlayer");
        authDoc.Dispose();

        // B. 旧版正式服/安卓端 /api/* 路由完好无损
        using (var timeResp = await host.Http.GetAsync("/api/time"))
            Assert.Equal(HttpStatusCode.OK, timeResp.StatusCode);

        using (var legacyLoginResp = await host.Http.PostAsJsonAsync("/api/auth/login/user", new
        {
            Email = "legacy-android@local.test",
            Password = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("pass-123"))).ToLowerInvariant(),
        }))
        {
            Assert.Equal(HttpStatusCode.OK, legacyLoginResp.StatusCode);
        }

        // C. PTR 选英雄配装 PATCH /heroes/vanessa/loadout -> 204，随后 GET /account 持久化可见
        short? chosenBoardShortId = null;
        using (var collResp = await host.Http.GetAsync("/collectibles"))
        {
            Assert.Equal(HttpStatusCode.OK, collResp.StatusCode);
            using var collDoc = JsonDocument.Parse(await collResp.Content.ReadAsStringAsync());
            foreach (var c in collDoc.RootElement.EnumerateArray())
            {
                if (c.GetProperty("type").GetString() == "board")
                {
                    chosenBoardShortId = c.GetProperty("id").GetInt16();
                    break;
                }
            }
        }
        Assert.True(chosenBoardShortId.HasValue, "藏品目录中应至少包含一个 board 用于配装持久化测试");

        using (var patchLoadoutReq = new HttpRequestMessage(HttpMethod.Patch, "/heroes/vanessa/loadout"))
        {
            patchLoadoutReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", v2AccessToken);
            patchLoadoutReq.Content = JsonContent.Create(new { boardId = chosenBoardShortId.Value });
            using var patchResp = await host.Http.SendAsync(patchLoadoutReq);
            Assert.Equal(HttpStatusCode.NoContent, patchResp.StatusCode);
        }

        using (var verifyAccReq = new HttpRequestMessage(HttpMethod.Get, "/account"))
        {
            verifyAccReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", v2AccessToken);
            using var verifyAccResp = await host.Http.SendAsync(verifyAccReq);
            Assert.Equal(HttpStatusCode.OK, verifyAccResp.StatusCode);
            using var accDoc = JsonDocument.Parse(await verifyAccResp.Content.ReadAsStringAsync());
            var vanessa = accDoc.RootElement.GetProperty("player").GetProperty("heroes")
                .EnumerateArray().Single(h => h.GetProperty("id").GetString() == "vanessa");
            Assert.Equal(chosenBoardShortId.Value, vanessa.GetProperty("loadout").GetProperty("boardId").GetInt16());
        }

        // D. PTR 建局 POST /runs -> 201 RunSessionDto，返回可直连游戏网关的 Bearer Token
        string v2RunId;
        string runAccessToken;
        using (var openRunReq = new HttpRequestMessage(HttpMethod.Post, "/runs"))
        {
            openRunReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", v2AccessToken);
            openRunReq.Content = JsonContent.Create(new
            {
                hero = "vanessa",
                mode = "unranked",
            });
            using var openRunResp = await host.Http.SendAsync(openRunReq);
            Assert.Equal(HttpStatusCode.Created, openRunResp.StatusCode);
            using var runDoc = JsonDocument.Parse(await openRunResp.Content.ReadAsStringAsync());
            v2RunId = runDoc.RootElement.GetProperty("runId").GetString()!;
            runAccessToken = runDoc.RootElement.GetProperty("accessToken").GetString()!;
            Assert.False(string.IsNullOrWhiteSpace(v2RunId));
            Assert.False(string.IsNullOrWhiteSpace(runAccessToken));
            Assert.True(runDoc.RootElement.GetProperty("accessTokenExpiresInSeconds").GetInt32() > 0);
        }

        // E. 关键端到端分流验证：拿着 RunSessionDto.accessToken 向同一个 POST /sessions
        //    发送 MessagePack InitializeRunCommand（application/octet-stream，无 X-Bazaar-Sdk 头）
        //    必须透传至 GameServerEndpoints 成功开局返回 200 + sid + MessagePack INetMessage！
        var initCmd = new InitializeRunCommand
        {
            PlayMode = EPlayMode.Unranked,
            SelectedHero = EHero.Vanessa,
            GameModeId = host.Pool.DefaultGameModeId,
        };
        byte[] msgpackPayload = MessagePackSerializer.Serialize<INetCommand>(initCmd, Codec.Options);
        using (var gsReq = new HttpRequestMessage(HttpMethod.Post, "/sessions")
        {
            Content = new ByteArrayContent(msgpackPayload),
        })
        {
            gsReq.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            gsReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", runAccessToken);
            using var gsResp = await host.Http.SendAsync(gsReq);
            Assert.Equal(HttpStatusCode.OK, gsResp.StatusCode);
            string sid = gsResp.Headers.GetValues("sid").First();
            Assert.False(string.IsNullOrWhiteSpace(sid));
            host.TrackSid(sid);
            var netMsg = MessagePackSerializer.Deserialize<INetMessage>(await gsResp.Content.ReadAsByteArrayAsync(), Codec.Options);
            Assert.NotNull(netMsg);
        }

        // F. 此时 GET /account 应能直接看见该玩家正在进行中的对局，且 POST /runs/{runId}/sessions -> 201
        string activeRunId;
        using (var activeReq = new HttpRequestMessage(HttpMethod.Get, "/account"))
        {
            activeReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", v2AccessToken);
            using var activeResp = await host.Http.SendAsync(activeReq);
            Assert.Equal(HttpStatusCode.OK, activeResp.StatusCode);
            using var activeDoc = JsonDocument.Parse(await activeResp.Content.ReadAsStringAsync());
            var runs = activeDoc.RootElement.GetProperty("player").GetProperty("runs").EnumerateArray().ToList();
            Assert.Single(runs);
            activeRunId = runs[0].GetProperty("id").GetString()!;
            Assert.Equal("vanessa", runs[0].GetProperty("hero").GetString());
        }

        using (var resumeReq = new HttpRequestMessage(HttpMethod.Post, $"/runs/{activeRunId}/sessions"))
        {
            resumeReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", v2AccessToken);
            using var resumeResp = await host.Http.SendAsync(resumeReq);
            Assert.Equal(HttpStatusCode.Created, resumeResp.StatusCode);
            using var resumeDoc = JsonDocument.Parse(await resumeResp.Content.ReadAsStringAsync());
            Assert.Equal(activeRunId, resumeDoc.RootElement.GetProperty("runId").GetString());
        }

        // G. DELETE /runs/{runId} -> 204，随后 GET /account 活跃对局清空
        using (var delRunReq = new HttpRequestMessage(HttpMethod.Delete, $"/runs/{activeRunId}"))
        {
            delRunReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", v2AccessToken);
            using var delRunResp = await host.Http.SendAsync(delRunReq);
            Assert.Equal(HttpStatusCode.NoContent, delRunResp.StatusCode);
        }

        using (var afterDelReq = new HttpRequestMessage(HttpMethod.Get, "/account"))
        {
            afterDelReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", v2AccessToken);
            using var afterDelResp = await host.Http.SendAsync(afterDelReq);
            Assert.Equal(HttpStatusCode.OK, afterDelResp.StatusCode);
            using var afterDelDoc = JsonDocument.Parse(await afterDelResp.Content.ReadAsStringAsync());
            Assert.Equal(0, afterDelDoc.RootElement.GetProperty("player").GetProperty("runs").GetArrayLength());
        }
    }

    // =========================================================================
    // 5. 其余 V2 辅助端点全绿契约（教程 / 榜单 / 成就 / 称号 / 邮件 / 商店 / 账户删除）
    // =========================================================================

    [Fact]
    public async Task AuxiliarySdkV2Endpoints_ReturnExpectedStatusCodesAndSchemas()
    {
        await using var host = await DualProtocolTestHost.StartAsync();
        var (token, _, _, authDoc) = await host.LoginViaSdkV2SteamAsync("SdkAuxTester");
        authDoc.Dispose();

        HttpRequestMessage Authed(HttpMethod method, string url, object? body = null)
        {
            var req = new HttpRequestMessage(method, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (body != null) req.Content = JsonContent.Create(body);
            return req;
        }

        using (var r = await host.Http.SendAsync(Authed(HttpMethod.Patch, "/tutorials", new { completed = new[] { "main" }, reset = Array.Empty<string>() })))
            Assert.Equal(HttpStatusCode.NoContent, r.StatusCode);

        using (var r = await host.Http.SendAsync(Authed(HttpMethod.Get, "/messages")))
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);

        using (var r = await host.Http.SendAsync(Authed(HttpMethod.Patch, "/messages", new { ids = Array.Empty<string>() })))
            Assert.Equal(HttpStatusCode.NoContent, r.StatusCode);

        using (var r = await host.Http.SendAsync(Authed(HttpMethod.Get, "/rankings")))
        {
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
            var arr = doc.RootElement.EnumerateArray().ToList();
            Assert.Single(arr);
            Assert.Equal("rating", arr[0].GetProperty("type").GetString());
        }

        foreach (string lbQuery in new[] { "type=rating", "type=hero&hero=vanessa", "type=ten_win_streak", "type=perfect_streak" })
        {
            using var r = await host.Http.GetAsync($"/leaderboards?{lbQuery}");
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
            Assert.Single(doc.RootElement.EnumerateArray().ToList());
        }

        using (var r = await host.Http.SendAsync(Authed(HttpMethod.Get, "/player-achievements")))
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);

        using (var r = await host.Http.SendAsync(Authed(HttpMethod.Post, "/achievements/1/claims")))
            Assert.Equal(HttpStatusCode.NoContent, r.StatusCode);

        using (var r = await host.Http.SendAsync(Authed(HttpMethod.Get, "/platform-achievements")))
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);

        using (var r = await host.Http.SendAsync(Authed(HttpMethod.Get, "/player-card-stamps")))
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);

        using (var r = await host.Http.SendAsync(Authed(HttpMethod.Put, "/profile/active-title", new { titleId = (short)1 })))
            Assert.Equal(HttpStatusCode.NoContent, r.StatusCode);

        using (var r = await host.Http.SendAsync(Authed(HttpMethod.Get, "/usernames/candidate_user")))
            Assert.Equal(HttpStatusCode.NoContent, r.StatusCode);

        using (var r = await host.Http.SendAsync(Authed(HttpMethod.Put, "/profile/username", new { username = "candidate_user" })))
            Assert.Equal(HttpStatusCode.NoContent, r.StatusCode);

        using (var r = await host.Http.SendAsync(Authed(HttpMethod.Post, "/heroes/vanessa/rental")))
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);

        using (var r = await host.Http.SendAsync(Authed(HttpMethod.Post, "/transactions", new { })))
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);

        using (var r = await host.Http.SendAsync(Authed(HttpMethod.Post, "/purchases", new { })))
            Assert.Equal(HttpStatusCode.Created, r.StatusCode);

        using (var r = await host.Http.SendAsync(Authed(HttpMethod.Put, "/purchases/test-purchase-1", new { })))
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);

        using (var r = await host.Http.SendAsync(Authed(HttpMethod.Post, "/purchases/restore", new { })))
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);

        using (var r = await host.Http.SendAsync(Authed(HttpMethod.Delete, "/account")))
            Assert.Equal(HttpStatusCode.Accepted, r.StatusCode);

        using (var r = await host.Http.SendAsync(Authed(HttpMethod.Delete, "/account/deletion")))
            Assert.Equal(HttpStatusCode.NoContent, r.StatusCode);

        using (var r = await host.Http.SendAsync(Authed(HttpMethod.Post, "/account-exports")))
            Assert.Equal(HttpStatusCode.Created, r.StatusCode);
    }

    // =========================================================================
    // 6. PC Launcher S21 PTR 双版本自适应源码结构防退化契约
    // =========================================================================

    [Fact]
    public void PcLauncher_PtrDualVersionContracts_StayIntactAndZeroHardSdkDependency()
    {
        string repoRoot = FindRepoRoot();
        string launcherDir = Path.Combine(repoRoot, "src", "BazaarLauncher");

        string noSteam = File.ReadAllText(Path.Combine(launcherDir, "NoSteam.cs"));
        Assert.Contains("InitializePlatform", noSteam, StringComparison.Ordinal);
        Assert.Contains("SteamAuthentication", noSteam, StringComparison.Ordinal);
        Assert.Contains("AuthenticateAsync", noSteam, StringComparison.Ordinal);
        Assert.Contains("ReleaseTicket", noSteam, StringComparison.Ordinal);
        Assert.Contains("BazaarSdkV2Bridge.Apply", noSteam, StringComparison.Ordinal);

        string bridge = File.ReadAllText(Path.Combine(launcherDir, "Modules", "BazaarSdkV2Bridge.cs"));
        Assert.Contains("Bazaar.ServerAddresses", bridge, StringComparison.Ordinal);
        Assert.Contains("Bazaar.UnityWebRequestTransport", bridge, StringComparison.Ordinal);
        Assert.Contains("AccountSessionCoordinator", bridge, StringComparison.Ordinal);
        Assert.Contains("X-Bazaar-Sdk", bridge, StringComparison.Ordinal);
        Assert.Contains("X-Bazaar-Username-Utf8", bridge, StringComparison.Ordinal);
        // 严禁对新版 Bazaar.Sdk*.dll 产生编译期硬依赖，确保单 BazaarLauncher.dll 兼容旧版与 PTR
        Assert.DoesNotContain("using Bazaar;", bridge, StringComparison.Ordinal);

        string unlocker = File.ReadAllText(Path.Combine(launcherDir, "Unlocker.cs"));
        Assert.DoesNotContain("cm.GetHeroLoadout(", unlocker, StringComparison.Ordinal);
        Assert.Contains("TryResolveEquippedHeroSkinIdDualVersion", unlocker, StringComparison.Ordinal);

        string upperArea = File.ReadAllText(Path.Combine(launcherDir, "CompatAuditPatch.UpperAreaRootFix.cs"));
        Assert.DoesNotContain("await bm.SpawnCards(", upperArea, StringComparison.Ordinal);
        Assert.Contains("InvokeSpawnCardsCompatAsync", upperArea, StringComparison.Ordinal);

        string userFixes = File.ReadAllText(Path.Combine(launcherDir, "CompatAuditPatch.UserFeedbackFixes.cs"));
        Assert.Contains("ps.Length >= 6", userFixes, StringComparison.Ordinal);
        Assert.Contains("typeof(TCardInstance)", userFixes, StringComparison.Ordinal);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "src", "BazaarLauncher")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("无法从测试输出目录向上定位仓库根目录 e:\\thebazaar");
    }
}
