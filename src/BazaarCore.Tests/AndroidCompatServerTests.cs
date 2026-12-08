using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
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
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using Xunit;

namespace BazaarCore.Tests;

/// <summary>
/// Phase 1 安卓自建服通用服务端兼容专项测试：
/// 覆盖邮箱 @ 前缀账号互通、SHA-256 双模口令校验、三段式 JWT AccessToken、
/// 移动端缺失路由、ActiveRun 双字段（PlayMode + Type）、路径前缀剥离与稳定 SHA-256 ETag/304。
/// </summary>
[Collection("GlobalStaticState")]
public sealed class AndroidCompatServerTests
{
    private static async Task<(WebApplication App, HttpClient Http, string TempDir, AccountStore Accounts, Persistence Db)> StartTestServerAsync()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "bazaar_android_compat_" + Guid.NewGuid().ToString("N"));
        string dataDir = Path.Combine(tempDir, "data");
        string transDir = Path.Combine(dataDir, "translations");
        Directory.CreateDirectory(transDir);

        File.WriteAllBytes(Path.Combine(dataDir, "GameData.db.zip"), Encoding.UTF8.GetBytes("FAKE_GAMEDATA_ZIP_PAYLOAD_V1"));
        File.WriteAllBytes(Path.Combine(transDir, "zh-CN.bytes"), Encoding.UTF8.GetBytes("FAKE_ZH_CN_TRANSLATION_V1"));
        File.WriteAllText(Path.Combine(dataDir, "maintenance.json"),
            """
            {
              "status": {
                "systems": { "temponet": { "isAvailable": true } },
                "versions": {},
                "locales": [
                  { "id": "de-DE", "displayName": "Deutsch" },
                  { "id": "zh-CN", "displayName": "简体中文" },
                  { "id": "ko-KR", "displayName": "한국어" }
                ]
              }
            }
            """);

        string dbPath = Path.Combine(tempDir, "state.db");
        var persistence = new Persistence(dbPath);
        var accounts = new AccountStore(persistence);
        var sessions = new SessionStore();

        var builder = WebApplication.CreateBuilder(Array.Empty<string>());
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(persistence);
        builder.Services.AddSingleton(accounts);
        builder.Services.AddSingleton(sessions);

        var app = builder.Build();
        BazaarStaticDataPipeline.UseBazaarRoutePrefixStrip(app);
        app.UseRouting();

        TempoNetEndpoints.Map(app);
        BazaarStaticDataPipeline.UseBazaarStaticDataStableEtag(app, dataDir);
        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = new PhysicalFileProvider(dataDir),
            ServeUnknownFileTypes = true,
            DefaultContentType = "application/octet-stream",
        });
        app.MapGet("/healthz", () => Results.Json(new { ok = true }));
        app.MapMethods("/maintenance.json", new[] { HttpMethods.Get, HttpMethods.Head }, (HttpContext ctx) => BazaarStaticDataPipeline.ServeMaintenanceJsonAsync(ctx, dataDir));

        await app.StartAsync();
        string baseUrl = app.Urls.First();
        var http = new HttpClient { BaseAddress = new Uri(baseUrl) };
        return (app, http, tempDir, accounts, persistence);
    }

    private static async Task CleanupAsync(WebApplication app, HttpClient http, string tempDir, AccountStore accounts, Persistence db)
    {
        http.Dispose();
        try { await app.StopAsync(); } catch { }
        try { await app.DisposeAsync(); } catch { }
        try { accounts.Dispose(); } catch { }
        try { db.Dispose(); } catch { }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
    }

    private static string Sha256Hex(string raw)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant();

    [Fact]
    public async Task EmailPrefixLogin_SharesAccountWithPc_AndIssuesValidMobileJwt()
    {
        var (app, http, tempDir, accounts, db) = await StartTestServerAsync();
        try
        {
            // 1. PC 端先用用户名 "Alice" 免密建号登录
            var pcResp = await http.PostAsJsonAsync("/api/auth/login/user", new { username = "Alice" });
            pcResp.EnsureSuccessStatusCode();
            var pcToken = JsonNode.Parse(await pcResp.Content.ReadAsStringAsync())!["AccessToken"]!.GetValue<string>();

            var pcSummaryReq = new HttpRequestMessage(HttpMethod.Get, "/api/Accounts/me/summary");
            pcSummaryReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", pcToken);
            var pcSummary = JsonNode.Parse(await (await http.SendAsync(pcSummaryReq)).Content.ReadAsStringAsync())!;
            string pcAccountId = pcSummary["AccountId"]!.GetValue<string>();

            // 2. 安卓端用 Email="alice@bazaar.local" + 前端 SHA-256 密码登录
            var mobileResp = await http.PostAsJsonAsync("/api/auth/login/user", new
            {
                Email = "alice@bazaar.local",
                Password = Sha256Hex("any-mobile-password"),
            });
            mobileResp.EnsureSuccessStatusCode();
            var mobileLoginJson = JsonNode.Parse(await mobileResp.Content.ReadAsStringAsync())!;
            string mobileToken = mobileLoginJson["AccessToken"]!.GetValue<string>();

            // 3. 校验三段式 JWT 结构与 MobileAuthService.AccountState 所需载荷字段
            string[] jwtParts = mobileToken.Split('.');
            Assert.Equal(3, jwtParts.Length);
            string padded = jwtParts[1].Replace('-', '+').Replace('_', '/');
            padded = padded.PadRight((padded.Length + 3) / 4 * 4, '=');
            var payloadObj = JsonNode.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(padded)))!;
            Assert.False(string.IsNullOrEmpty(payloadObj["email"]?.GetValue<string>()));
            Assert.Equal("true", payloadObj["native_verified"]?.GetValue<string>());

            // 4. 校验与 PC 端完全为同一个 AccountId
            var mobileSummaryReq = new HttpRequestMessage(HttpMethod.Get, "/api/Accounts/me/summary");
            mobileSummaryReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", mobileToken);
            var mobileSummary = JsonNode.Parse(await (await http.SendAsync(mobileSummaryReq)).Content.ReadAsStringAsync())!;
            Assert.Equal(pcAccountId, mobileSummary["AccountId"]!.GetValue<string>());
            Assert.Equal("Alice", mobileSummary["Username"]!.GetValue<string>());

            // 5. 安卓无口令直登不得锁死 PC 免密登录
            var pcRetryResp = await http.PostAsJsonAsync("/api/auth/login/user", new { username = "Alice" });
            Assert.Equal(HttpStatusCode.OK, pcRetryResp.StatusCode);

            // 6. 设置口令保护后，明文与移动端 SHA-256 均可校验通过，错误口令返回 401
            var setPwdReq = new HttpRequestMessage(HttpMethod.Post, "/api/auth/password")
            {
                Content = JsonContent.Create(new { newPassword = "MyStrongPassword123" }),
            };
            setPwdReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", pcToken);
            (await http.SendAsync(setPwdReq)).EnsureSuccessStatusCode();

            var pcPlainOk = await http.PostAsJsonAsync("/api/auth/login/user", new { username = "Alice", password = "MyStrongPassword123" });
            Assert.Equal(HttpStatusCode.OK, pcPlainOk.StatusCode);

            var mobileShaOk = await http.PostAsJsonAsync("/api/auth/login/user", new
            {
                Email = "alice@bazaar.local",
                Password = Sha256Hex("MyStrongPassword123"),
            });
            Assert.Equal(HttpStatusCode.OK, mobileShaOk.StatusCode);

            var mobileWrongPwd = await http.PostAsJsonAsync("/api/auth/login/user", new
            {
                Email = "alice@bazaar.local",
                Password = Sha256Hex("WrongPassword999"),
            });
            Assert.Equal(HttpStatusCode.Unauthorized, mobileWrongPwd.StatusCode);
        }
        finally
        {
            await CleanupAsync(app, http, tempDir, accounts, db);
        }
    }

    [Fact]
    public async Task MobileAuthRoutes_CheckUsername_ExternalAndRegisterEmailAlias_WorkCorrectly()
    {
        var (app, http, tempDir, accounts, db) = await StartTestServerAsync();
        try
        {
            // 1. POST /api/accounts/check-username
            var okCheck = await http.PostAsJsonAsync("/api/accounts/check-username", new { Username = "NewMobileHero" });
            Assert.Equal(HttpStatusCode.OK, okCheck.StatusCode);

            var emptyCheck = await http.PostAsJsonAsync("/api/accounts/check-username", new { Username = "   " });
            Assert.Equal(HttpStatusCode.BadRequest, emptyCheck.StatusCode);

            // 2. GET /api/accounts/check-username 保持向后兼容
            var getCheck = await http.GetAsync("/api/accounts/check-username?username=NewMobileHero");
            Assert.Equal(HttpStatusCode.OK, getCheck.StatusCode);

            // 3. POST /api/auth/external 默认返回 404 + TN-20013
            var extResp = await http.PostAsJsonAsync("/api/auth/external", new { provider = "PlayGamesServices", deviceId = "dev-001" });
            Assert.Equal(HttpStatusCode.NotFound, extResp.StatusCode);
            var extJson = JsonNode.Parse(await extResp.Content.ReadAsStringAsync())!;
            Assert.Equal("TN-20013", extJson["errorCode"]!.GetValue<string>());

            // 4. POST /api/auth/register 绑定不同邮箱别名后，后续用邮箱登录仍能定位原账号
            var regResp = await http.PostAsJsonAsync("/api/auth/register", new
            {
                Username = "DragonRider",
                Email = "player999@example.com",
                Password = Sha256Hex("secretpass"),
            });
            regResp.EnsureSuccessStatusCode();
            string regToken = JsonNode.Parse(await regResp.Content.ReadAsStringAsync())!["AccessToken"]!.GetValue<string>();

            // 5. 已认证状态下 POST /api/auth/external/link 返回 200
            var linkReq = new HttpRequestMessage(HttpMethod.Post, "/api/auth/external/link")
            {
                Content = JsonContent.Create(new { provider = "PlayGamesServices", deviceId = "dev-001" }),
            };
            linkReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", regToken);
            Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(linkReq)).StatusCode);

            // 6. 使用注册邮箱登录应返回 DragonRider 账号
            var relogin = await http.PostAsJsonAsync("/api/auth/login/user", new
            {
                Email = "player999@example.com",
                Password = Sha256Hex("secretpass"),
            });
            relogin.EnsureSuccessStatusCode();
            string reloginToken = JsonNode.Parse(await relogin.Content.ReadAsStringAsync())!["AccessToken"]!.GetValue<string>();
            var sumReq = new HttpRequestMessage(HttpMethod.Get, "/api/Accounts/me/summary");
            sumReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", reloginToken);
            var sumJson = JsonNode.Parse(await (await http.SendAsync(sumReq)).Content.ReadAsStringAsync())!;
            Assert.Equal("DragonRider", sumJson["Username"]!.GetValue<string>());

            // 7. 邮箱校验状态始终为 true，且移动端全英雄解锁与宝石商品接口返回标准结构
            var verifyResp = await http.GetStringAsync("/api/accounts/me/email-verification-status");
            Assert.Equal("true", verifyResp.Trim());

            var heroUnlockJson = JsonNode.Parse(await http.GetStringAsync("/api/purchase/mobile/hero-unlock"))!;
            Assert.True(heroUnlockJson["HasAllHeroes"]!.GetValue<bool>());
            Assert.True(heroUnlockJson["OwnedHeroIds"]!.AsArray().Count >= 7);

            var gemsJson = JsonNode.Parse(await http.GetStringAsync("/api/purchase/mobile/gems"))!;
            Assert.Equal(JsonValueKind.Array, gemsJson.GetValueKind());
        }
        finally
        {
            await CleanupAsync(app, http, tempDir, accounts, db);
        }
    }

    [Fact]
    public async Task ActiveRunDto_OutputsBothPlayModeAndType_ForAndroidResumeCompatibility()
    {
        var (app, http, tempDir, accounts, db) = await StartTestServerAsync();
        try
        {
            var loginResp = await http.PostAsJsonAsync("/api/auth/login/user", new { username = "ResumeTester" });
            loginResp.EnsureSuccessStatusCode();
            string token = JsonNode.Parse(await loginResp.Content.ReadAsStringAsync())!["AccessToken"]!.GetValue<string>();
            var acc = accounts.FindByUsername("ResumeTester")!;

            db.SaveRun(new Persistence.RunRow(
                Guid.NewGuid().ToString("N"),
                acc.AccountId,
                EHero.Vanessa,
                EPlayMode.Ranked,
                Guid.NewGuid(),
                3, 4, 2, 1, 18, 10, 4,
                ERunState.Choice,
                DateTime.UtcNow,
                "{}"));

            var profReq = new HttpRequestMessage(HttpMethod.Get, "/api/PlayerProfiles/me");
            profReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var profJson = JsonNode.Parse(await (await http.SendAsync(profReq)).Content.ReadAsStringAsync())!;
            var activeRun = profJson["ActiveRun"]!;
            Assert.NotNull(activeRun);
            Assert.Equal((int)EPlayMode.Ranked, activeRun["PlayMode"]!.GetValue<int>());
            Assert.Equal((int)EPlayMode.Ranked, activeRun["Type"]!.GetValue<int>());
        }
        finally
        {
            await CleanupAsync(app, http, tempDir, accounts, db);
        }
    }

    [Fact]
    public async Task PrefixStrip_StableSha256Etag304_AndZhCnOnlyMaintenance_WorkEndToEnd()
    {
        var (app, http, tempDir, accounts, db) = await StartTestServerAsync();
        try
        {
            // 1. /bz-enter 与 /bz-server 前缀剥离
            var timeResp = await http.GetAsync("/bz-enter/api/time");
            Assert.Equal(HttpStatusCode.OK, timeResp.StatusCode);

            var healthResp = await http.GetAsync("/bz-server/healthz");
            Assert.Equal(HttpStatusCode.OK, healthResp.StatusCode);

            // 2. /bz-static-data/GameData.db.zip 返回稳定 SHA-256 ETag，且携带 If-None-Match 命中 304 (0 字节)
            string expectedZipEtag = $"\"{Sha256Hex("FAKE_GAMEDATA_ZIP_PAYLOAD_V1")}\"";
            var zipResp = await http.GetAsync("/bz-static-data/GameData.db.zip");
            Assert.Equal(HttpStatusCode.OK, zipResp.StatusCode);
            Assert.Equal(expectedZipEtag, zipResp.Headers.ETag?.ToString());

            var zip304Req = new HttpRequestMessage(HttpMethod.Get, "/bz-static-data/GameData.db.zip");
            zip304Req.Headers.TryAddWithoutValidation("If-None-Match", expectedZipEtag);
            var zip304Resp = await http.SendAsync(zip304Req);
            Assert.Equal(HttpStatusCode.NotModified, zip304Resp.StatusCode);
            Assert.Empty(await zip304Resp.Content.ReadAsByteArrayAsync());

            // 3. /translations/zh-CN.bytes 同样命中稳定 SHA-256 ETag 与 304
            string expectedZhEtag = $"\"{Sha256Hex("FAKE_ZH_CN_TRANSLATION_V1")}\"";
            var zhResp = await http.GetAsync("/bz-static-data/translations/zh-CN.bytes");
            Assert.Equal(HttpStatusCode.OK, zhResp.StatusCode);
            Assert.Equal(expectedZhEtag, zhResp.Headers.ETag?.ToString());

            var zh304Req = new HttpRequestMessage(HttpMethod.Get, "/translations/zh-CN.bytes");
            zh304Req.Headers.TryAddWithoutValidation("If-None-Match", expectedZhEtag);
            var zh304Resp = await http.SendAsync(zh304Req);
            Assert.Equal(HttpStatusCode.NotModified, zh304Resp.StatusCode);
            Assert.Empty(await zh304Resp.Content.ReadAsByteArrayAsync());

            // 4. /maintenance.json 仅保留 zh-CN 且支持 ETag/304
            var maintResp = await http.GetAsync("/bz-static-data/maintenance.json");
            Assert.Equal(HttpStatusCode.OK, maintResp.StatusCode);
            string maintEtag = maintResp.Headers.ETag!.ToString();
            var maintJson = JsonNode.Parse(await maintResp.Content.ReadAsStringAsync())!;
            var locales = maintJson["status"]!["locales"]!.AsArray();
            Assert.Single(locales);
            Assert.Equal("zh-CN", locales[0]!["id"]!.GetValue<string>());

            var maint304Req = new HttpRequestMessage(HttpMethod.Get, "/maintenance.json");
            maint304Req.Headers.TryAddWithoutValidation("If-None-Match", maintEtag);
            var maint304Resp = await http.SendAsync(maint304Req);
            Assert.Equal(HttpStatusCode.NotModified, maint304Resp.StatusCode);

            // 5. HEAD /maintenance.json 必须返回与 GET 完全一致的 SHA-256 ETag（绝不穿透至 StaticFiles）且支持 304
            var maintHeadReq = new HttpRequestMessage(HttpMethod.Head, "/bz-static-data/maintenance.json");
            var maintHeadResp = await http.SendAsync(maintHeadReq);
            Assert.Equal(HttpStatusCode.OK, maintHeadResp.StatusCode);
            Assert.Equal(maintEtag, maintHeadResp.Headers.ETag?.ToString());
            Assert.Empty(await maintHeadResp.Content.ReadAsByteArrayAsync());

            var maintHead304Req = new HttpRequestMessage(HttpMethod.Head, "/maintenance.json");
            maintHead304Req.Headers.TryAddWithoutValidation("If-None-Match", maintEtag);
            var maintHead304Resp = await http.SendAsync(maintHead304Req);
            Assert.Equal(HttpStatusCode.NotModified, maintHead304Resp.StatusCode);
        }
        finally
        {
            await CleanupAsync(app, http, tempDir, accounts, db);
        }
    }

    [Fact]
    public async Task ExternalAutoLogin_RespectsPasswordProtection_AndIssuesSingleTokenPair()
    {
        var (app, http, tempDir, accounts, db) = await StartTestServerAsync();
        string? prevEnv = Environment.GetEnvironmentVariable("BAZAAR_ALLOW_MOBILE_DEVICE_AUTOLOGIN");
        try
        {
            // 先创建受口令保护的账号 "ShieldedUser"
            var loginResp = await http.PostAsJsonAsync("/api/auth/login/user", new { username = "ShieldedUser" });
            loginResp.EnsureSuccessStatusCode();
            string token = JsonNode.Parse(await loginResp.Content.ReadAsStringAsync())!["AccessToken"]!.GetValue<string>();
            var setPwdReq = new HttpRequestMessage(HttpMethod.Post, "/api/auth/password")
            {
                Content = JsonContent.Create(new { newPassword = "TopSecret999" }),
            };
            setPwdReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            (await http.SendAsync(setPwdReq)).EnsureSuccessStatusCode();

            // 验证 SetOrUpdateSecret 对带前后空格的原口令也能正确校验（与登录行为一致）
            var updatePwdReq = new HttpRequestMessage(HttpMethod.Post, "/api/auth/password")
            {
                Content = JsonContent.Create(new { currentPassword = "  TopSecret999  ", newPassword = "NewSecret888" }),
            };
            updatePwdReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(updatePwdReq)).StatusCode);

            Environment.SetEnvironmentVariable("BAZAAR_ALLOW_MOBILE_DEVICE_AUTOLOGIN", "1");

            // 1. 外部自动登录尝试命中已设口令账号时必须返回 401，禁止越权绕过口令保护
            var blockedExt = await http.PostAsJsonAsync("/api/auth/external", new { username = "ShieldedUser", deviceId = "dev-x" });
            Assert.Equal(HttpStatusCode.Unauthorized, blockedExt.StatusCode);

            // 2. 外部自动登录无口令保护的新账号成功，且只签发 1 对持久化令牌（不重复签发浪费配额）
            var okExt = await http.PostAsJsonAsync("/api/auth/external", new { username = "FreshMobileUser", deviceId = "dev-y" });
            Assert.Equal(HttpStatusCode.OK, okExt.StatusCode);
            var freshAcc = accounts.FindByUsername("FreshMobileUser");
            Assert.NotNull(freshAcc);
            var activeAccessTokens = db.LoadActiveAccountTokens()
                .Where(t => t.AccountId == freshAcc!.AccountId && t.TokenType == "access")
                .ToList();
            Assert.Single(activeAccessTokens);
        }
        finally
        {
            Environment.SetEnvironmentVariable("BAZAAR_ALLOW_MOBILE_DEVICE_AUTOLOGIN", prevEnv);
            await CleanupAsync(app, http, tempDir, accounts, db);
        }
    }

    [Fact]
    public void DynamicZhCnOverlay_MergesHashOverrides_AndProducesLoadableSqliteWithStableEtag()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "bazaar-zh-overlay-test-" + Guid.NewGuid().ToString("N"));
        string cacheDir = Path.Combine(tempDir, "cache");
        Directory.CreateDirectory(tempDir);
        string baseZh = Path.Combine(tempDir, "zh-CN.bytes");

        try
        {
            // 1. 构造最小官方结构 SQLite zh-CN.bytes
            using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={baseZh};Pooling=False"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE translation (hash TEXT PRIMARY KEY, text TEXT);
                    INSERT INTO translation(hash, text) VALUES ('h_vanilla', '原版文案');
                    INSERT INTO translation(hash, text) VALUES ('h_override', '旧英文原文');
                    """;
                cmd.ExecuteNonQuery();
            }

            var overrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["h_override"] = "已覆盖中文文案",
                ["h_mod_new"] = "齿轮工坊新词条",
            };

            string merged1 = BazaarStaticDataPipeline.EnsureMergedZhCnBytesFile(baseZh, cacheDir, overrides, "sha_overlay_v1");
            string merged2 = BazaarStaticDataPipeline.EnsureMergedZhCnBytesFile(baseZh, cacheDir, overrides, "sha_overlay_v1");
            Assert.Equal(merged1, merged2);

            string etag1 = BazaarStaticDataPipeline.ComputeCachedFileSha256Etag(merged1);
            Assert.True(BazaarStaticDataPipeline.IsIfNoneMatchSatisfied(etag1, etag1));

            // 2. 用官方 LocalizationLoader 无损读取，验证原版词条保留 + 覆盖词条生效 + 新增 Mod 词条可读
            var loaded = BazaarCore.Data.LocalizationLoader.Load(merged1);
            Assert.True(loaded.TryGetText("h_vanilla", out var t1) && t1 == "原版文案");
            Assert.True(loaded.TryGetText("h_override", out var t2) && t2 == "已覆盖中文文案");
            Assert.True(loaded.TryGetText("h_mod_new", out var t3) && t3 == "齿轮工坊新词条");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    // =========================================================================
    // 阶段四新增：安卓双端同步专项测试（/bz-enter & /bz-server 前缀 + Guid(D/N) + Bearer/X-Planner-Session）
    // =========================================================================

    private sealed class FullAndroidFusionHost : IAsyncDisposable
    {
        public string TempDir { get; }
        public Persistence Db { get; }
        public AccountStore Accounts { get; }
        public PlayerRuleStore RuleStore { get; }
        public SessionStore Sessions { get; }
        public CardPool Pool { get; }
        public GameDataRepository Repo => SharedGameDataFixture.Shared.Repo;
        public EventSeedFinderService SeedFinder { get; }
        public WebApplication App { get; }
        public HttpClient Http { get; }

        private readonly List<string> _trackedSids = new();

        private FullAndroidFusionHost(
            string tempDir, Persistence db, AccountStore accounts, PlayerRuleStore ruleStore,
            SessionStore sessions, CardPool pool, EventSeedFinderService seedFinder,
            WebApplication app, HttpClient http)
        {
            TempDir = tempDir;
            Db = db;
            Accounts = accounts;
            RuleStore = ruleStore;
            Sessions = sessions;
            Pool = pool;
            SeedFinder = seedFinder;
            App = app;
            Http = http;
        }

        public static async Task<FullAndroidFusionHost> StartAsync()
        {
            var fx = SharedGameDataFixture.Shared;
            string tempDir = Path.Combine(Path.GetTempPath(), "bazaar_android_fusion_" + Guid.NewGuid().ToString("N"));
            string modsDir = Path.Combine(tempDir, "mods");
            string stateDir = Path.Combine(tempDir, "state");
            Directory.CreateDirectory(modsDir);
            Directory.CreateDirectory(stateDir);

            var db = new Persistence(Path.Combine(stateDir, "bazaar.db"));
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
            return new FullAndroidFusionHost(tempDir, db, accounts, ruleStore, sessions, pool, seedFinder, app, http);
        }

        public async Task<(string MobileBearer, string PlannerSession, AccountStore.Account Account)> MobileLoginAndIssuePlannerSessionAsync(string username, string email)
        {
            var loginResp = await Http.PostAsJsonAsync("/bz-enter/api/auth/login/user", new
            {
                Email = email,
                Password = Sha256Hex("android-pass-2026"),
            });
            loginResp.EnsureSuccessStatusCode();
            string bearer = JsonNode.Parse(await loginResp.Content.ReadAsStringAsync())!["AccessToken"]!.GetValue<string>();
            Assert.Equal(3, bearer.Split('.').Length);

            var acc = Accounts.FindByUsername(username);
            Assert.NotNull(acc);

            // 通过安卓游戏 Bearer 换取一次性 web-ticket 并兑换为手机浏览器 X-Planner-Session
            using var ticketReq = new HttpRequestMessage(HttpMethod.Post, "/bz-server/api/planner/web-ticket");
            ticketReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            using var ticketResp = await Http.SendAsync(ticketReq);
            ticketResp.EnsureSuccessStatusCode();
            string ticket = JsonNode.Parse(await ticketResp.Content.ReadAsStringAsync())!["ticket"]!.GetValue<string>();

            using var exResp = await Http.PostAsJsonAsync("/bz-server/api/planner/web-ticket/exchange", new { ticket });
            exResp.EnsureSuccessStatusCode();
            var exJson = JsonNode.Parse(await exResp.Content.ReadAsStringAsync())!;
            string plnSession = exJson["token"]!.GetValue<string>();
            Assert.StartsWith("pln_", plnSession);

            // 校验 Guid("D") 与 Guid("N") 双向互通一致性
            string returnedAccId = exJson["accountId"]!.GetValue<string>();
            Assert.True(
                string.Equals(returnedAccId, acc!.AccountId.ToString("D"), StringComparison.OrdinalIgnoreCase) ||
                string.Equals(returnedAccId, acc.AccountId.ToString("N"), StringComparison.OrdinalIgnoreCase));

            return (bearer, plnSession, acc);
        }

        public async Task<(string Sid, long Rid, INetMessage Message)> StartAndroidSessionAsync(
            string bearer, EHero hero, EPlayMode playMode = EPlayMode.Ranked)
        {
            var init = new InitializeRunCommand
            {
                PlayMode = playMode,
                SelectedHero = hero,
                GameModeId = Pool.DefaultGameModeId,
            };
            byte[] payload = MessagePackSerializer.Serialize<INetCommand>(init, Codec.Options);
            using var req = new HttpRequestMessage(HttpMethod.Post, "/bz-server/sessions")
            {
                Content = new ByteArrayContent(payload),
            };
            req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);

            using var resp = await Http.SendAsync(req);
            resp.EnsureSuccessStatusCode();
            string sid = resp.Headers.GetValues("sid").First();
            long rid = long.Parse(resp.Headers.GetValues("rid").First(), CultureInfo.InvariantCulture);
            var msg = MessagePackSerializer.Deserialize<INetMessage>(await resp.Content.ReadAsByteArrayAsync(), Codec.Options);
            if (!ArenaSessionStore.IsArenaSid(sid))
                _trackedSids.Add(sid);
            return (sid, rid, msg);
        }

        public async Task<(HttpStatusCode Status, long Rid, INetMessage? Message)> SendAndroidCommandAsync(
            string bearer, string sid, long rid, INetCommand command)
        {
            byte[] payload = MessagePackSerializer.Serialize<INetCommand>(command, Codec.Options);
            using var req = new HttpRequestMessage(HttpMethod.Post, "/bz-server/commands")
            {
                Content = new ByteArrayContent(payload),
            };
            req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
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

    private static CardTemplate PickAndroidWeapon(GameDataRepository repo, CardPool pool, string? excludeId = null)
        => repo.AllItems.First(c =>
            c.Id != excludeId &&
            c.CardSize == CardSize.Small &&
            pool.IsAssetValid(c.Id) &&
            !(c.InternalName ?? "").Contains("[DEBUG]", StringComparison.OrdinalIgnoreCase) &&
            c.Tiers != null && c.Tiers.Values.Any(td =>
                td.Attributes != null &&
                td.Attributes.TryGetValue("CooldownMax", out double cd) && cd > 0 &&
                td.Attributes.TryGetValue("DamageAmount", out double dmg) && dmg > 0));

    [Fact]
    public async Task AndroidPrefix_Arena3D_Gauntlet1v2_AndActiveRunDtoPreserved_DualAuth()
    {
        await using var host = await FullAndroidFusionHost.StartAsync();
        var (bearer, plnSession, acc) = await host.MobileLoginAndIssuePlannerSessionAsync("andarena", "andarena@bazaar.local");

        var w1 = PickAndroidWeapon(host.Repo, host.Pool);
        var w2 = PickAndroidWeapon(host.Repo, host.Pool, excludeId: w1.Id);

        // 1. 安卓端经 /bz-server/sessions 开启正常排位局，校验 /bz-enter/api/PlayerProfiles/me 返回 PlayMode + Type 双字段
        var (origSid, _, _) = await host.StartAndroidSessionAsync(bearer, EHero.Vanessa, EPlayMode.Ranked);
        string origRunId = SessionRegistry.Get(origSid)!.Run.RunId;

        async Task AssertActiveRunDtoRankedAsync()
        {
            using var profReq = new HttpRequestMessage(HttpMethod.Get, "/bz-enter/api/PlayerProfiles/me");
            profReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            using var profResp = await host.Http.SendAsync(profReq);
            Assert.Equal(HttpStatusCode.OK, profResp.StatusCode);
            var activeRun = JsonNode.Parse(await profResp.Content.ReadAsStringAsync())!["ActiveRun"]!;
            Assert.NotNull(activeRun);
            Assert.Equal((int)EPlayMode.Ranked, activeRun["PlayMode"]!.GetValue<int>());
            Assert.Equal((int)EPlayMode.Ranked, activeRun["Type"]!.GetValue<int>());
        }

        await AssertActiveRunDtoRankedAsync();

        // 2. 安卓手机浏览器携带 X-Planner-Session 经 /bz-server/api/arena/launch-3d 装载 1v2 车轮连播
        var launchBody = new
        {
            sideA = new
            {
                name = "安卓主视角",
                hero = "Vanessa",
                day = 3,
                level = 3,
                healthMax = 800,
                items = new[] { new { templateId = w1.Id, socket = 0, size = "Small", tier = "Gold" } },
                skills = Array.Empty<object>(),
            },
            opponents = new object[]
            {
                new { name = "安卓靶子1", hero = "Dooley", day = 3, level = 3, healthMax = 500, items = new[] { new { templateId = w2.Id, socket = 0, size = "Small", tier = "Bronze" } }, skills = Array.Empty<object>() },
                new { name = "安卓靶子2", hero = "Pygmalien", day = 3, level = 3, healthMax = 600, items = new[] { new { templateId = w2.Id, socket = 1, size = "Small", tier = "Silver" } }, skills = Array.Empty<object>() },
            },
        };

        string arenaSid;
        using (var req = new HttpRequestMessage(HttpMethod.Post, "/bz-server/api/arena/launch-3d")
        {
            Content = JsonContent.Create(launchBody),
        })
        {
            req.Headers.TryAddWithoutValidation("X-Planner-Session", plnSession);
            using var resp = await host.Http.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var json = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!;
            arenaSid = json["arenaSid"]!.GetValue<string>();
            Assert.StartsWith("arena_", arenaSid);
            Assert.Equal(origRunId, json["preservedActiveRunId"]!.GetValue<string>());
        }

        // 3. 安卓 APK 经 /bz-server/sessions 进入 3D 竞技场 + 经 /bz-server/commands 连打 2 轮标准三段包
        var (gotSid, rid, bootMsg) = await host.StartAndroidSessionAsync(bearer, EHero.Vanessa, EPlayMode.Ranked);
        Assert.Equal(arenaSid, gotSid);
        var bootAgg = Assert.IsType<NetMessageAggregate>(bootMsg);
        var r1Dealt = bootAgg.Messages.OfType<NetMessageGameSim>().Single().Data.Events
            .OfType<GameSimEventCardDealt>().First(e => e.Type == ECardType.PvpEncounter);

        var (st1, rid1, m1) = await host.SendAndroidCommandAsync(bearer, arenaSid, rid, new SelectEncounterCommand { InstanceId = new InstanceId(r1Dealt.InstanceId) });
        Assert.Equal(HttpStatusCode.OK, st1);
        var agg1 = Assert.IsType<NetMessageAggregate>(m1);
        Assert.Equal(3, agg1.Messages.Count);
        Assert.IsType<NetMessageCombatSim>(agg1.Messages[1]);
        var r2Dealt = Assert.IsType<NetMessageGameSim>(agg1.Messages[2]).Data.Events
            .OfType<GameSimEventCardDealt>().First(e => e.Type == ECardType.PvpEncounter);

        var (st2, _, m2) = await host.SendAndroidCommandAsync(bearer, arenaSid, rid1, new SelectEncounterCommand { InstanceId = new InstanceId(r2Dealt.InstanceId) });
        Assert.Equal(HttpStatusCode.OK, st2);
        var agg2 = Assert.IsType<NetMessageAggregate>(m2);
        Assert.Equal(3, agg2.Messages.Count);
        Assert.Single(Assert.IsType<NetMessageGameSim>(agg2.Messages[2]).Data.Events.OfType<GameSimEventRunCompleted>());

        // 4. 竞技场退出后队列自动清空，/bz-enter/api/PlayerProfiles/me BuildActiveRunDto 原排位局（PlayMode + Type）100% 完好，且再次 /bz-server/sessions 恢复原局
        using (var actReq = new HttpRequestMessage(HttpMethod.Get, "/bz-server/api/arena/active"))
        {
            actReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            using var actResp = await host.Http.SendAsync(actReq);
            Assert.False(JsonNode.Parse(await actResp.Content.ReadAsStringAsync())!["active"]!.GetValue<bool>());
        }

        await AssertActiveRunDtoRankedAsync();

        var (resumedSid, _, resumedMsg) = await host.StartAndroidSessionAsync(bearer, EHero.Vanessa, EPlayMode.Ranked);
        Assert.False(ArenaSessionStore.IsArenaSid(resumedSid));
        Assert.Equal(origRunId, Assert.IsType<NetMessageAggregate>(resumedMsg).Messages.OfType<NetMessageRunInitialized>().Single().RunId);
        Assert.False(host.Db.LoadRunForAccount(origRunId, acc.AccountId.ToString("N"))!.IsEnded);
    }

    [Fact]
    public async Task AndroidPrefix_OfflineHtmlReports_ListJsonAndDownload_GuidFormatsAndDualAuth()
    {
        await using var host = await FullAndroidFusionHost.StartAsync();
        var (bearer, plnSession, acc) = await host.MobileLoginAndIssuePlannerSessionAsync("andreport", "andreport@bazaar.local");

        var (sid, rid, _) = await host.StartAndroidSessionAsync(bearer, EHero.Vanessa, EPlayMode.Unranked);
        var handle = SessionRegistry.Get(sid)!;
        string runId = handle.Run.RunId;
        var weaponTpl = PickAndroidWeapon(host.Repo, host.Pool);
        var pveEnc = host.Repo.CardsById.Values.First(c =>
            string.Equals(c.Type, "CombatEncounter", StringComparison.OrdinalIgnoreCase) &&
            Guid.TryParse(c.Id, out _) &&
            !string.IsNullOrWhiteSpace(c.CombatantType?.MonsterTemplateId) &&
            host.Repo.MonstersById.TryGetValue(c.CombatantType.MonsterTemplateId!, out var mt) &&
            !MonsterPool.IsExcludedDevOrTestMonsterName(mt.InternalName));

        var session = host.Sessions.Get(sid)!;
        await session.Gate.WaitAsync();
        try
        {
            var r = handle.Run;
            r.Day = 1;
            r.Hour = 3;
            r.State = ERunState.Choice;
            r.StartSelectionDone = true;
            typeof(RunEngine).GetProperty(nameof(RunEngine.StartSelectionDone))!.SetValue(handle.Engine, true);
            r.SelectionSet.Clear();
            r.Cards.Clear();
            r.HandGrid.Cards.Clear();

            var core = new CardInstance(weaponTpl, CardTier.Gold, null, "and_w1") { StartSlot = 2 };
            var entry = new RunState.CardEntry
            {
                InstanceId = "and_w1",
                TemplateId = Guid.Parse(weaponTpl.Id),
                Type = ECardType.Item,
                Size = ShopEngine.ParseSize(weaponTpl.Size),
                Tier = ETier.Gold,
                Owner = ECombatantId.Player,
                Section = EInventorySection.Hand,
                Socket = EContainerSocketId.Socket_2,
                State = ECardState.Alive,
                CoreCard = core,
            };
            r.SyncEntryFromCoreCardAndDiff(entry, host.Repo.GameMode.StandardPrices, emitAuraRefreshEvent: false);
            r.Cards["and_w1"] = entry;
            r.HandGrid.TryPlaceOrShift(core, 2);

            r.Cards["and_pve_1"] = new RunState.CardEntry
            {
                InstanceId = "and_pve_1",
                TemplateId = Guid.Parse(pveEnc.Id),
                Type = ECardType.CombatEncounter,
                Size = ECardSize.Medium,
                Tier = ETier.Bronze,
                Owner = null,
                State = ECardState.Alive,
            };
            r.SelectionSet.Add("and_pve_1");
        }
        finally
        {
            session.Gate.Release();
        }

        var (fStatus, _, _) = await host.SendAndroidCommandAsync(bearer, sid, rid, new SelectEncounterCommand { InstanceId = new InstanceId("and_pve_1") });
        Assert.Equal(HttpStatusCode.OK, fStatus);
        GameServerEndpoints.DrainDeferredPostResponsePersistence(5000);
        host.Db.FlushAllPending();

        // 验证 Guid("D") 与 Guid("N") 均可查到同一条记录
        Assert.NotNull(host.Db.LoadRunForAccount(runId, acc.AccountId.ToString("D")));
        Assert.NotNull(host.Db.LoadRunForAccount(runId, acc.AccountId.ToString("N")));

        // 1. /bz-server/api/runs/reports/mine（X-Planner-Session）
        using (var req = new HttpRequestMessage(HttpMethod.Get, "/bz-server/api/runs/reports/mine?limit=30"))
        {
            req.Headers.TryAddWithoutValidation("X-Planner-Session", plnSession);
            using var resp = await host.Http.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var runs = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!["runs"]!.AsArray();
            Assert.Contains(runs, r => r!["runId"]!.GetValue<string>() == runId && r["daysRecorded"]!.GetValue<int>() >= 1);
        }

        // 2. /bz-enter/api/runs/{runId}/report（Bearer）
        using (var req = new HttpRequestMessage(HttpMethod.Get, $"/bz-enter/api/runs/{runId}/report"))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            using var resp = await host.Http.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var rep = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!;
            Assert.Equal(runId, rep["runId"]!.GetValue<string>());
            Assert.NotEmpty(rep["days"]!.AsArray());
        }

        // 3. /bz-server/api/runs/{runId}/report.html?download=1（X-Planner-Session）
        using (var req = new HttpRequestMessage(HttpMethod.Get, $"/bz-server/api/runs/{runId}/report.html?download=1"))
        {
            req.Headers.TryAddWithoutValidation("X-Planner-Session", plnSession);
            using var resp = await host.Http.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            Assert.Equal("attachment", resp.Content.Headers.ContentDisposition?.DispositionType);
            string html = await resp.Content.ReadAsStringAsync();
            Assert.True(Encoding.UTF8.GetByteCount(html) >= 50 * 1024);
            Assert.Empty(Regex.Matches(html, @"https?://", RegexOptions.IgnoreCase));
            Assert.Contains("BZR1:", html, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task AndroidPrefix_RandomHeroStartSession_FollowsExcludedRandomHeroes()
    {
        await using var host = await FullAndroidFusionHost.StartAsync();
        var (bearer, plnSession, _) = await host.MobileLoginAndIssuePlannerSessionAsync("andrand", "andrand@bazaar.local");

        var excludeAllButPyg = HeroNames.PlayableHeroes
            .Where(h => !string.Equals(h, "Pygmalien", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        // 通过手机浏览器 /bz-server/api/planner/apply-rules 写入排除名单（X-Planner-Session 鉴权）
        using (var req = new HttpRequestMessage(HttpMethod.Post, "/bz-server/api/planner/apply-rules")
        {
            Content = JsonContent.Create(new { excludedRandomHeroes = excludeAllButPyg }),
        })
        {
            req.Headers.TryAddWithoutValidation("X-Planner-Session", plnSession);
            using var resp = await host.Http.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }

        // 安卓客户端经 /bz-server/sessions 以 EHero.Common 连续 10 次开局，100% 抽中 Pygmalien
        for (int i = 0; i < 10; i++)
        {
            var (sid, rid, bootMsg) = await host.StartAndroidSessionAsync(bearer, EHero.Common, EPlayMode.Unranked);
            var sync = Assert.IsType<NetMessageAggregate>(bootMsg).Messages.OfType<NetMessageGameStateSync>().Single();
            Assert.Equal(EHero.Pygmalien, sync.Data.Player.Hero);
            var (abSt, _, _) = await host.SendAndroidCommandAsync(bearer, sid, rid, new AbandonRunCommand());
            Assert.Equal(HttpStatusCode.OK, abSt);
        }
    }

    [Fact]
    public async Task AndroidBrowser_PlannerStaticAssets_AndAdvisorRestSsePreview_WorkUnderPrefixes()
    {
        await using var host = await FullAndroidFusionHost.StartAsync();
        var (bearer, plnSession, _) = await host.MobileLoginAndIssuePlannerSessionAsync("andweb", "andweb@bazaar.local");

        // 1. 安卓手机浏览器静态资源（直连 /planner/ 与代理前缀 /bz-server/planner/）全部 200 OK
        string[] staticPaths =
        {
            "/planner/",
            "/planner/index.html",
            "/planner/fusion.css",
            "/planner/arena.js",
            "/planner/reports.js",
            "/planner/advisor.js",
            "/bz-server/planner/",
            "/bz-server/planner/index.html",
            "/bz-server/planner/fusion.css",
            "/bz-server/planner/arena.js",
            "/bz-server/planner/reports.js",
            "/bz-server/planner/advisor.js",
        };
        foreach (string path in staticPaths)
        {
            using var resp = await host.Http.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            string body = await resp.Content.ReadAsStringAsync();
            Assert.False(string.IsNullOrWhiteSpace(body), $"静态资源 {path} 不应为空");
            if (path.EndsWith("/", StringComparison.Ordinal) || path.EndsWith("index.html", StringComparison.Ordinal))
            {
                Assert.DoesNotContain("{{ASSET_PREFIX}}", body, StringComparison.Ordinal);
                Assert.Contains("fusion.css", body, StringComparison.Ordinal);
                Assert.Contains("arena.js", body, StringComparison.Ordinal);
                Assert.Contains("reports.js", body, StringComparison.Ordinal);
                Assert.Contains("advisor.js", body, StringComparison.Ordinal);
            }
        }

        // 2. 开启活跃局并放置手牌与商店候选，校验 /bz-server/api/advisor/state、/preview、/events SSE
        var (sid, _, _) = await host.StartAndroidSessionAsync(bearer, EHero.Vanessa, EPlayMode.Unranked);
        var handle = SessionRegistry.Get(sid)!;
        string runId = handle.Run.RunId;
        var w1 = PickAndroidWeapon(host.Repo, host.Pool);
        var w2 = PickAndroidWeapon(host.Repo, host.Pool, excludeId: w1.Id);

        var session = host.Sessions.Get(sid)!;
        await session.Gate.WaitAsync();
        try
        {
            var r = handle.Run;
            r.Day = 2;
            r.Hour = 2;
            r.State = ERunState.Encounter;
            r.UnlockedSlots = 0b00_1111_1111;
            r.HandGrid.UnlockedMask = r.UnlockedSlots;
            r.SelectionSet.Clear();
            r.Cards.Clear();
            r.HandGrid.Cards.Clear();

            var core1 = new CardInstance(w1, CardTier.Silver, null, "and_adv_1") { StartSlot = 2 };
            var e1 = new RunState.CardEntry
            {
                InstanceId = "and_adv_1",
                TemplateId = Guid.Parse(w1.Id),
                Type = ECardType.Item,
                Size = ShopEngine.ParseSize(w1.Size),
                Tier = ETier.Silver,
                Owner = ECombatantId.Player,
                Section = EInventorySection.Hand,
                Socket = EContainerSocketId.Socket_2,
                State = ECardState.Alive,
                CoreCard = core1,
            };
            r.SyncEntryFromCoreCardAndDiff(e1, host.Repo.GameMode.StandardPrices, emitAuraRefreshEvent: false);
            r.Cards["and_adv_1"] = e1;
            r.HandGrid.TryPlaceOrShift(core1, 2);

            var coreCand = new CardInstance(w2, CardTier.Silver, null, "and_cand_1");
            r.Cards["and_cand_1"] = new RunState.CardEntry
            {
                InstanceId = "and_cand_1",
                TemplateId = Guid.Parse(w2.Id),
                Type = ECardType.Item,
                Size = ShopEngine.ParseSize(w2.Size),
                Tier = ETier.Silver,
                Owner = null,
                State = ECardState.Alive,
                CoreCard = coreCand,
                Attributes = { [ECardAttributeType.BuyPrice] = 5 },
            };
            r.SelectionSet.Add("and_cand_1");
        }
        finally
        {
            session.Gate.Release();
        }

        // /bz-server/api/advisor/state（X-Planner-Session）
        using (var req = new HttpRequestMessage(HttpMethod.Get, "/bz-server/api/advisor/state"))
        {
            req.Headers.TryAddWithoutValidation("X-Planner-Session", plnSession);
            using var resp = await host.Http.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var st = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!;
            Assert.True(st["hasActiveRun"]!.GetValue<bool>());
            Assert.Equal(runId, st["runId"]!.GetValue<string>());
            Assert.True(st["board"]!["totalDamageCurve"]!.AsArray().Count >= 20);
        }

        // /bz-server/api/advisor/preview（X-Planner-Session）
        using (var req = new HttpRequestMessage(HttpMethod.Post, "/bz-server/api/advisor/preview")
        {
            Content = JsonContent.Create(new { candidateInstanceId = "and_cand_1", candidateType = "ShopItem", horizonSec = 30 }),
        })
        {
            req.Headers.TryAddWithoutValidation("X-Planner-Session", plnSession);
            using var resp = await host.Http.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var pv = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!;
            Assert.True(pv["ok"]!.GetValue<bool>());
            Assert.True(pv["previewTotalDamageCurve"]!.AsArray().Count >= 20);
            Assert.True(pv["deltaDamage"]!.GetValue<double>() > 0);
        }

        // /bz-server/api/advisor/events SSE（同时验证 X-Planner-Session 与 Bearer）
        foreach (var (hdrName, hdrVal) in new[] { ("X-Planner-Session", plnSession), ("Authorization", $"Bearer {bearer}") })
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var req = new HttpRequestMessage(HttpMethod.Get, "/bz-server/api/advisor/events");
            req.Headers.TryAddWithoutValidation(hdrName, hdrVal);
            using var resp = await host.Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            Assert.Equal("text/event-stream", resp.Content.Headers.ContentType?.MediaType);

            await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            string? evName = null;
            string? dataLine = null;
            while (!cts.IsCancellationRequested)
            {
                string? line = await reader.ReadLineAsync(cts.Token);
                if (line == null) break;
                if (line.StartsWith("event:", StringComparison.Ordinal)) evName = line["event:".Length..].Trim();
                else if (line.StartsWith("data:", StringComparison.Ordinal)) dataLine = line["data:".Length..].Trim();
                else if (line.Length == 0 && !string.IsNullOrEmpty(dataLine)) break;
            }
            Assert.Equal("state", evName);
            Assert.Equal(runId, JsonNode.Parse(dataLine!)!["runId"]!.GetValue<string>());
        }
    }
}
