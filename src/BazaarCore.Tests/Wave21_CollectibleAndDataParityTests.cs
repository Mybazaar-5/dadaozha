using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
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
/// Wave 21.1 服务端与数据层兼容回归行为测试（先红后绿）：
/// 1. 核验 dist/data/valid_collectible_ids.json 已剔除 21.1 catalog.bin 缺失 32 位 GUID Location 的两款残缺英雄皮肤
///    （3809c54a-2d55-af74-0943-4dfa8b0c1631 Skin_PYG_10b 与 638754a0-3b58-16f4-6a8e-905815e8800a Skin_JUL_08b）；
/// 2. 核验 TempoNetEndpoints 与 BazaarSdkV2Endpoints 兜底黑名单在所有过滤/配装/目录入口拦截这两条 GUID；
/// 3. 核验 21.1 SDK V2 会话契约：GET /clients/status 稳定下发非空正数 terms.version，登录/建号/刷新/拉取账号均稳定下发
///    acceptedTermsVersion >= terms.version（确保 BazaarSdk.HasAcceptedTerms == true 且 TermsVersion 非空）；
/// 4. 核验 21.1 NetworkManager.RenewRunSessionAsync 全链路：POST /runs -> GameServerEndpoints 开局 ->
///    POST /sessions (refresh_token) 返回的 player.runs[0].id 严格等于客户端持有的 _runId，且 POST /runs/{runId}/sessions
///    在在线云服与离线单机引导模式下均幂等返回有效可连游戏网关的凭据。
/// </summary>
[Collection("GlobalStaticState")]
public sealed class Wave21_CollectibleAndDataParityTests
{
    private const string MissingAssetPyg10bDashed = "3809c54a-2d55-af74-0943-4dfa8b0c1631";
    private const string MissingAssetPyg10bNorm = "3809c54a2d55af7409434dfa8b0c1631";
    private const string MissingAssetJul08bDashed = "638754a0-3b58-16f4-6a8e-905815e8800a";
    private const string MissingAssetJul08bNorm = "638754a03b5816f46a8e905815e8800a";
    private const string KarnokBeastFormDashed = "a416f947-7a14-7134-cb12-74f1c402bcd6";

    private static readonly JsonSerializerOptions CaseInsensitiveJson = new() { PropertyNameCaseInsensitive = true };

    private static string ResolveRepoRoot()
    {
        foreach (string start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
        {
            var dir = string.IsNullOrWhiteSpace(start) ? null : new DirectoryInfo(start);
            while (dir != null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "Bazaar.sln")))
                    return dir.FullName;
                dir = dir.Parent;
            }
        }
        throw new DirectoryNotFoundException("未能定位仓库根目录（Bazaar.sln）");
    }

    private sealed class Wave21TestHost : IAsyncDisposable
    {
        public string TempDir { get; }
        public Persistence Db { get; }
        public AccountStore Accounts { get; }
        public SessionStore Sessions { get; }
        public CardPool Pool { get; }
        public WebApplication App { get; }
        public HttpClient Http { get; }

        private readonly List<string> _trackedSids = new();

        private Wave21TestHost(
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

        public static async Task<Wave21TestHost> StartAsync()
        {
            var fx = SharedGameDataFixture.Shared;
            string tempDir = Path.Combine(Path.GetTempPath(), "bazaar_wave21_parity_" + Guid.NewGuid().ToString("N"));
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

            BazaarSdkV2Endpoints.Map(app);
            TempoNetEndpoints.Map(app);
            GameServerEndpoints.Map(app);

            await app.StartAsync();
            var http = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
            return new Wave21TestHost(tempDir, db, accounts, sessions, pool, app, http);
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
    // 1. 藏品白名单与双端黑名单兜底过滤（根治 21.1 启动 2 条 InvalidKeyException）
    // =========================================================================

    [Fact]
    public void ValidCollectibleWhitelist_Excludes21_1MissingAssetSkins_AndPreservesValidSkins()
    {
        string whitelistPath = Path.Combine(ResolveRepoRoot(), "dist", "data", "valid_collectible_ids.json");
        Assert.True(File.Exists(whitelistPath), $"缺少客户端藏品白名单: {whitelistPath}");

        var items = JsonSerializer.Deserialize<List<TempoNetEndpoints.ValidCollectibleEntry>>(
            File.ReadAllText(whitelistPath), CaseInsensitiveJson);
        Assert.NotNull(items);
        Assert.Equal(1727, items!.Count);

        var normSet = items
            .Select(x => AccountStore.NormalizeCollectibleId(x.Id))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        Assert.DoesNotContain(MissingAssetPyg10bNorm, normSet);
        Assert.DoesNotContain(MissingAssetJul08bNorm, normSet);
        Assert.DoesNotContain(AccountStore.NormalizeCollectibleId(KarnokBeastFormDashed), normSet);

        var heroSkins = items
            .Where(x => string.Equals(x.Type, "hero_skin", StringComparison.OrdinalIgnoreCase))
            .ToList();
        Assert.Equal(182, heroSkins.Count);
        Assert.Equal(33, heroSkins.Count(x => string.Equals(x.HeroId, "Pygmalien", StringComparison.OrdinalIgnoreCase)));
        Assert.Equal(21, heroSkins.Count(x => string.Equals(x.HeroId, "Jules", StringComparison.OrdinalIgnoreCase)));

        // 相邻同系列合法皮肤 Skin_PYG_10a 与动态皮肤 Skin_KAR_04a 必须完整保留
        Assert.Contains("235e7e688a871f6478fa7ce50395093e", normSet);
        Assert.Contains("759b61d553e8c5b418aa0f2ff2559f2e", normSet);
    }

    [Fact]
    public async Task TempoNetAndSdkV2_BlacklistFilter_RejectsMissingAssetSkins_EvenWithFallbackEntries()
    {
        // A. TempoNetEndpoints 静态兜底黑名单（兼容带横杠/32 位紧凑 GUID 及大小写）
        foreach (string blockedId in new[]
                 {
                     MissingAssetPyg10bDashed,
                     MissingAssetPyg10bNorm,
                     MissingAssetPyg10bNorm.ToUpperInvariant(),
                     MissingAssetJul08bDashed,
                     MissingAssetJul08bNorm,
                     MissingAssetJul08bNorm.ToUpperInvariant(),
                 })
        {
            Assert.True(TempoNetEndpoints.IsBlockedNonEquippableHeroSkinId(blockedId),
                $"TempoNetEndpoints 黑名单必须拦截缺失 21.1 资源的皮肤: {blockedId}");
            Assert.True(TempoNetEndpoints.IsNonEquippableHeroSkin(blockedId, "hero_skin", "Skin_Test"),
                $"IsNonEquippableHeroSkin 必须拦截缺失 21.1 资源的皮肤: {blockedId}");
        }

        // 即使旧白名单或回退表人为置 InClientWhitelist = true，配装槽位校验也必须拒绝
        var forgedPyg = new TempoNetEndpoints.ValidCollectibleEntry
        {
            Id = MissingAssetPyg10bDashed,
            Type = "hero_skin",
            InternalName = "Skin_PYG_10b",
            HeroId = "Pygmalien",
            InClientWhitelist = true,
        };
        var forgedJul = new TempoNetEndpoints.ValidCollectibleEntry
        {
            Id = MissingAssetJul08bDashed,
            Type = "hero_skin",
            InternalName = "Skin_JUL_08b",
            HeroId = "Jules",
            InClientWhitelist = true,
        };
        Assert.False(TempoNetEndpoints.IsCollectibleValidForLoadoutSlot(forgedPyg, "hero_skin", "Pygmalien"));
        Assert.False(TempoNetEndpoints.IsCollectibleValidForLoadoutSlot(forgedJul, "hero_skin", "Jules"));

        // B. 真实 HTTP 端到端核验：SDK V2 /collectibles、TempoNet /api/CollectionItems 与脏存档配装清洗均彻底排除这两条 GUID
        await using var host = await Wave21TestHost.StartAsync();

        // 1) SDK V2 GET /collectibles 不得包含这两条 GUID
        using (var collResp = await host.Http.GetAsync("/collectibles"))
        {
            Assert.Equal(HttpStatusCode.OK, collResp.StatusCode);
            using var collDoc = JsonDocument.Parse(await collResp.Content.ReadAsStringAsync());
            var sourceIds = collDoc.RootElement.EnumerateArray()
                .Select(x => x.GetProperty("sourceId").GetGuid().ToString("N"))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            Assert.NotEmpty(sourceIds);
            Assert.DoesNotContain(MissingAssetPyg10bNorm, sourceIds);
            Assert.DoesNotContain(MissingAssetJul08bNorm, sourceIds);
        }

        // 2) TempoNet 登录、全藏品下发与脏存档自愈清洗
        using var loginResp = await host.Http.PostAsJsonAsync("/api/auth/login/user", new { username = "Wave21SkinTester" });
        loginResp.EnsureSuccessStatusCode();
        var loginJson = JsonNode.Parse(await loginResp.Content.ReadAsStringAsync())!;
        string token = loginJson["AccessToken"]!.GetValue<string>();

        var acc = host.Accounts.FindByAccessToken("Bearer " + token);
        Assert.NotNull(acc);

        // 模拟历史旧档曾经装备过这两款残缺皮肤
        host.Accounts.ApplyEquipLoadout(acc!, "Pygmalien",
            boardId: null, carpetId: null, cardBackId: null, toyId: null,
            stashId: null, bankId: null, albumId: null, heroSkinId: MissingAssetPyg10bNorm);
        host.Accounts.ApplyEquipLoadout(acc!, "Jules",
            boardId: null, carpetId: null, cardBackId: null, toyId: null,
            stashId: null, bankId: null, albumId: null, heroSkinId: MissingAssetJul08bNorm);

        using (var itemsReq = new HttpRequestMessage(HttpMethod.Get, "/api/CollectionItems"))
        {
            itemsReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var itemsResp = await host.Http.SendAsync(itemsReq);
            itemsResp.EnsureSuccessStatusCode();
            var owned = JsonNode.Parse(await itemsResp.Content.ReadAsStringAsync())!
                .AsArray()
                .Select(n => AccountStore.NormalizeCollectibleId(n!.GetValue<string>()))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            Assert.DoesNotContain(MissingAssetPyg10bNorm, owned);
            Assert.DoesNotContain(MissingAssetJul08bNorm, owned);
        }

        // TempoNet 读取配装必须清洗为空串
        foreach (string heroName in new[] { "Pygmalien", "Jules" })
        {
            using var ldReq = new HttpRequestMessage(HttpMethod.Get, $"/api/Loadouts/me/{heroName}");
            ldReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var ldResp = await host.Http.SendAsync(ldReq);
            ldResp.EnsureSuccessStatusCode();
            var ldJson = JsonNode.Parse(await ldResp.Content.ReadAsStringAsync())!;
            Assert.Equal("", ldJson["heroSkinId"]!.GetValue<string>());
        }

        // SDK V2 GET /account 对这两名英雄的 loadout.heroSkinId 也必须为空/省略，绝不回传残缺皮肤
        using (var accReq = new HttpRequestMessage(HttpMethod.Get, "/account"))
        {
            accReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var accResp = await host.Http.SendAsync(accReq);
            Assert.Equal(HttpStatusCode.OK, accResp.StatusCode);
            using var accDoc = JsonDocument.Parse(await accResp.Content.ReadAsStringAsync());
            var heroes = accDoc.RootElement.GetProperty("player").GetProperty("heroes").EnumerateArray().ToList();
            foreach (string heroWire in new[] { "pygmalien", "jules" })
            {
                var hEl = heroes.Single(h => h.GetProperty("id").GetString() == heroWire);
                var loadoutEl = hEl.GetProperty("loadout");
                bool hasSkin = loadoutEl.TryGetProperty("heroSkinId", out var skinEl)
                    && skinEl.ValueKind != JsonValueKind.Null;
                Assert.False(hasSkin, $"SDK V2 GET /account 应清洗历史残缺皮肤，但 {heroWire} 仍返回 heroSkinId");
            }
        }
    }

    // =========================================================================
    // 2. 21.1 SDK V2 条款版本与 HasAcceptedTerms 契约
    // =========================================================================

    [Fact]
    public async Task SdkV2_SessionContract_AlwaysGuaranteesHasAcceptedTermsAndNonEmptyTermsVersion()
    {
        await using var host = await Wave21TestHost.StartAsync();

        // 1) GET /clients/status 必须返回非空正整数 terms.version（对应 AccountSessionCoordinator.TermsVersion）
        short statusTermsVersion;
        using (var statusResp = await host.Http.GetAsync("/clients/status?platform=windows&storefront=steam&version=1.0.14000"))
        {
            Assert.Equal(HttpStatusCode.OK, statusResp.StatusCode);
            using var statusDoc = JsonDocument.Parse(await statusResp.Content.ReadAsStringAsync());
            var termsEl = statusDoc.RootElement.GetProperty("terms");
            Assert.True(termsEl.TryGetProperty("version", out var verEl) && verEl.ValueKind == JsonValueKind.Number);
            statusTermsVersion = verEl.GetInt16();
            Assert.True(statusTermsVersion >= 1, $"terms.version 必须为正数，实际={statusTermsVersion}");
        }

        // 2) POST /sessions（Steam 登录）-> acceptedTermsVersion >= statusTermsVersion（HasAcceptedTerms == true）
        string accessToken;
        string refreshToken;
        string deviceId = Guid.NewGuid().ToString("N");
        using (var req = new HttpRequestMessage(HttpMethod.Post, "/sessions"))
        {
            req.Headers.TryAddWithoutValidation("X-Bazaar-Sdk", "v2");
            req.Headers.TryAddWithoutValidation("X-Bazaar-Username-Utf8", Uri.EscapeDataString("TermsVerifyUser"));
            req.Content = JsonContent.Create(new
            {
                build = new { version = "1.0.14000", platform = "windows", storefront = "steam" },
                previousDeviceId = deviceId,
                identity = new { type = "steam", ticket = "STEAM-TERMS-VERIFY" },
            });
            using var resp = await host.Http.SendAsync(req);
            Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            short accepted = doc.RootElement.GetProperty("account").GetProperty("acceptedTermsVersion").GetInt16();
            Assert.True(accepted >= statusTermsVersion,
                $"POST /sessions 必须保证 acceptedTermsVersion({accepted}) >= terms.version({statusTermsVersion})");
            accessToken = doc.RootElement.GetProperty("session").GetProperty("accessToken").GetString()!;
            refreshToken = doc.RootElement.GetProperty("session").GetProperty("refreshToken").GetString()!;
        }

        // 3) 即使客户端向 PUT /accepted-terms-version 发送 0，服务端也不得将其降级到低于 CurrentTermsVersion
        using (var putReq = new HttpRequestMessage(HttpMethod.Put, "/accepted-terms-version"))
        {
            putReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            putReq.Content = JsonContent.Create(new { version = (short)0 });
            using var putResp = await host.Http.SendAsync(putReq);
            Assert.Equal(HttpStatusCode.NoContent, putResp.StatusCode);
        }

        using (var accReq = new HttpRequestMessage(HttpMethod.Get, "/account"))
        {
            accReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            using var accResp = await host.Http.SendAsync(accReq);
            Assert.Equal(HttpStatusCode.OK, accResp.StatusCode);
            using var accDoc = JsonDocument.Parse(await accResp.Content.ReadAsStringAsync());
            short acceptedAfterPut = accDoc.RootElement.GetProperty("acceptedTermsVersion").GetInt16();
            Assert.True(acceptedAfterPut >= statusTermsVersion);
        }

        // 4) POST /sessions（refresh_token 续签）与 POST /accounts（新建号）同样保证 acceptedTermsVersion >= statusTermsVersion
        using (var refreshReq = new HttpRequestMessage(HttpMethod.Post, "/sessions"))
        {
            refreshReq.Headers.TryAddWithoutValidation("X-Bazaar-Sdk", "v2");
            refreshReq.Content = JsonContent.Create(new
            {
                build = new { version = "1.0.14000", platform = "windows", storefront = "steam" },
                identity = new { type = "refresh_token", deviceId, refreshToken },
            });
            using var refreshResp = await host.Http.SendAsync(refreshReq);
            Assert.Equal(HttpStatusCode.Created, refreshResp.StatusCode);
            using var refreshDoc = JsonDocument.Parse(await refreshResp.Content.ReadAsStringAsync());
            short accepted = refreshDoc.RootElement.GetProperty("account").GetProperty("acceptedTermsVersion").GetInt16();
            Assert.True(accepted >= statusTermsVersion);
        }

        using (var createReq = new HttpRequestMessage(HttpMethod.Post, "/accounts"))
        {
            createReq.Headers.TryAddWithoutValidation("X-Bazaar-Sdk", "v2");
            createReq.Content = JsonContent.Create(new
            {
                build = new { version = "1.0.14000", platform = "android", storefront = "google" },
                identity = new { type = "guest", credential = "guest-cred-terms-check" },
            });
            using var createResp = await host.Http.SendAsync(createReq);
            Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
            using var createDoc = JsonDocument.Parse(await createResp.Content.ReadAsStringAsync());
            short accepted = createDoc.RootElement.GetProperty("account").GetProperty("acceptedTermsVersion").GetInt16();
            Assert.True(accepted >= statusTermsVersion);
        }
    }

    // =========================================================================
    // 3. 21.1 NetworkManager.RenewRunSessionAsync 全链路契约（在线云服 + 离线单机）
    // =========================================================================

    [Fact]
    public async Task SdkV2_RenewRunSessionAsync_PreservesRunIdAndIsIdempotent_OnlineAndOffline()
    {
        await using var host = await Wave21TestHost.StartAsync();

        // --- A. 在线云服全链路：POST /sessions (steam) -> POST /runs -> GameServer /sessions -> RenewRunSession ---
        string deviceId = Guid.NewGuid().ToString("N");
        string accessToken;
        string refreshToken;
        using (var loginReq = new HttpRequestMessage(HttpMethod.Post, "/sessions"))
        {
            loginReq.Headers.TryAddWithoutValidation("X-Bazaar-Sdk", "v2");
            loginReq.Headers.TryAddWithoutValidation("X-Bazaar-Username-Utf8", Uri.EscapeDataString("RenewOnlinePlayer"));
            loginReq.Content = JsonContent.Create(new
            {
                build = new { version = "1.0.14000", platform = "windows", storefront = "steam" },
                previousDeviceId = deviceId,
                identity = new { type = "steam", ticket = "STEAM-RENEW-TEST" },
            });
            using var loginResp = await host.Http.SendAsync(loginReq);
            Assert.Equal(HttpStatusCode.Created, loginResp.StatusCode);
            using var doc = JsonDocument.Parse(await loginResp.Content.ReadAsStringAsync());
            accessToken = doc.RootElement.GetProperty("session").GetProperty("accessToken").GetString()!;
            refreshToken = doc.RootElement.GetProperty("session").GetProperty("refreshToken").GetString()!;
        }

        // 1) 客户端 OpenRun -> POST /runs 获取 sdkRunId（客户端存入 NetworkManager._runId）
        string sdkRunId;
        string runAccessToken;
        using (var openRunReq = new HttpRequestMessage(HttpMethod.Post, "/runs"))
        {
            openRunReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            openRunReq.Content = JsonContent.Create(new { hero = "vanessa", mode = "unranked" });
            using var openRunResp = await host.Http.SendAsync(openRunReq);
            Assert.Equal(HttpStatusCode.Created, openRunResp.StatusCode);
            using var runDoc = JsonDocument.Parse(await openRunResp.Content.ReadAsStringAsync());
            sdkRunId = runDoc.RootElement.GetProperty("runId").GetString()!;
            runAccessToken = runDoc.RootElement.GetProperty("accessToken").GetString()!;
            Assert.False(string.IsNullOrWhiteSpace(sdkRunId));
            Assert.False(string.IsNullOrWhiteSpace(runAccessToken));
        }

        // 2) 客户端紧接着向 GameServerEndpoints 发送 MessagePack InitializeRunCommand 建立真实对局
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
            host.TrackSid(gsResp.Headers.GetValues("sid").First());
        }

        // 3) 模拟 21.1 NetworkManager.RenewRunSessionAsync() -> AccountSessionCoordinator.RenewRunSession(_runId):
        //    先 POST /sessions (refresh_token) 刷新 Player.CurrentRun，强校验 currentRun.Id == _runId（绝不可误报 RunSessionFinished！）
        string refreshedAccess;
        using (var signInReq = new HttpRequestMessage(HttpMethod.Post, "/sessions"))
        {
            signInReq.Headers.TryAddWithoutValidation("X-Bazaar-Sdk", "v2");
            signInReq.Content = JsonContent.Create(new
            {
                build = new { version = "1.0.14000", platform = "windows", storefront = "steam" },
                identity = new { type = "refresh_token", deviceId, refreshToken },
            });
            using var signInResp = await host.Http.SendAsync(signInReq);
            Assert.Equal(HttpStatusCode.Created, signInResp.StatusCode);
            using var signInDoc = JsonDocument.Parse(await signInResp.Content.ReadAsStringAsync());
            refreshedAccess = signInDoc.RootElement.GetProperty("session").GetProperty("accessToken").GetString()!;
            var runs = signInDoc.RootElement.GetProperty("account").GetProperty("player").GetProperty("runs")
                .EnumerateArray().ToList();
            Assert.Single(runs);
            Assert.Equal(sdkRunId, runs[0].GetProperty("id").GetString());
        }

        // 4) 连续两次幂等调用 POST /runs/{sdkRunId}/sessions 均返回 201 + 相同 runId + 可直接重连游戏网关的有效 accessToken
        for (int attempt = 0; attempt < 2; attempt++)
        {
            using var renewReq = new HttpRequestMessage(HttpMethod.Post, $"/runs/{sdkRunId}/sessions");
            renewReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", refreshedAccess);
            using var renewResp = await host.Http.SendAsync(renewReq);
            Assert.Equal(HttpStatusCode.Created, renewResp.StatusCode);
            using var renewDoc = JsonDocument.Parse(await renewResp.Content.ReadAsStringAsync());
            Assert.Equal(sdkRunId, renewDoc.RootElement.GetProperty("runId").GetString());
            string renewedTok = renewDoc.RootElement.GetProperty("accessToken").GetString()!;
            int ttl = renewDoc.RootElement.GetProperty("accessTokenExpiresInSeconds").GetInt32();
            Assert.False(string.IsNullOrWhiteSpace(renewedTok));
            Assert.True(ttl >= 300);
            Assert.NotNull(host.Accounts.FindByAccessToken("Bearer " + renewedTok));
        }

        // 5) 重复调用 POST /runs（网络重试幂等性）也应返回同一个 sdkRunId，不覆盖已绑定映射
        using (var dupRunReq = new HttpRequestMessage(HttpMethod.Post, "/runs"))
        {
            dupRunReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", refreshedAccess);
            dupRunReq.Content = JsonContent.Create(new { hero = "vanessa", mode = "unranked" });
            using var dupRunResp = await host.Http.SendAsync(dupRunReq);
            Assert.Equal(HttpStatusCode.Created, dupRunResp.StatusCode);
            using var dupDoc = JsonDocument.Parse(await dupRunResp.Content.ReadAsStringAsync());
            Assert.Equal(sdkRunId, dupDoc.RootElement.GetProperty("runId").GetString());
        }

        // 6) 离线单机模式零登录墙引导刷新（refreshToken = bazaar-selfhosted-* + X-Bazaar-Username-Utf8）同样能看到同 runId 并幂等续签
        string offlineAccess;
        using (var offlineSignInReq = new HttpRequestMessage(HttpMethod.Post, "/sessions"))
        {
            offlineSignInReq.Headers.TryAddWithoutValidation("X-Bazaar-Sdk", "v2");
            offlineSignInReq.Headers.TryAddWithoutValidation("X-Bazaar-Username-Utf8", Uri.EscapeDataString("RenewOnlinePlayer"));
            offlineSignInReq.Content = JsonContent.Create(new
            {
                build = new { version = "1.0.14000", platform = "android", storefront = "google" },
                identity = new
                {
                    type = "refresh_token",
                    deviceId = Guid.NewGuid().ToString("N"),
                    refreshToken = "bazaar-selfhosted-offline-bootstrap-token-01",
                },
            });
            using var offlineSignInResp = await host.Http.SendAsync(offlineSignInReq);
            Assert.Equal(HttpStatusCode.Created, offlineSignInResp.StatusCode);
            using var offlineDoc = JsonDocument.Parse(await offlineSignInResp.Content.ReadAsStringAsync());
            offlineAccess = offlineDoc.RootElement.GetProperty("session").GetProperty("accessToken").GetString()!;
            var runs = offlineDoc.RootElement.GetProperty("account").GetProperty("player").GetProperty("runs")
                .EnumerateArray().ToList();
            Assert.Single(runs);
            Assert.Equal(sdkRunId, runs[0].GetProperty("id").GetString());
        }

        using (var offlineRenewReq = new HttpRequestMessage(HttpMethod.Post, $"/runs/{sdkRunId}/sessions"))
        {
            offlineRenewReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", offlineAccess);
            using var offlineRenewResp = await host.Http.SendAsync(offlineRenewReq);
            Assert.Equal(HttpStatusCode.Created, offlineRenewResp.StatusCode);
            using var offlineRenewDoc = JsonDocument.Parse(await offlineRenewResp.Content.ReadAsStringAsync());
            Assert.Equal(sdkRunId, offlineRenewDoc.RootElement.GetProperty("runId").GetString());
            string tok = offlineRenewDoc.RootElement.GetProperty("accessToken").GetString()!;
            Assert.NotNull(host.Accounts.FindByAccessToken("Bearer " + tok));
        }

        // 7) DELETE /runs/{sdkRunId} 投降清理后，开启第二局应生成新的 sdkRunId2 且与第二局的 player.runs[0].id 一致
        using (var delReq = new HttpRequestMessage(HttpMethod.Delete, $"/runs/{sdkRunId}"))
        {
            delReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", offlineAccess);
            using var delResp = await host.Http.SendAsync(delReq);
            Assert.Equal(HttpStatusCode.NoContent, delResp.StatusCode);
        }

        string sdkRunId2;
        using (var openRun2Req = new HttpRequestMessage(HttpMethod.Post, "/runs"))
        {
            openRun2Req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", offlineAccess);
            openRun2Req.Content = JsonContent.Create(new { hero = "vanessa", mode = "unranked" });
            using var openRun2Resp = await host.Http.SendAsync(openRun2Req);
            Assert.Equal(HttpStatusCode.Created, openRun2Resp.StatusCode);
            using var doc2 = JsonDocument.Parse(await openRun2Resp.Content.ReadAsStringAsync());
            sdkRunId2 = doc2.RootElement.GetProperty("runId").GetString()!;
            Assert.NotEqual(sdkRunId, sdkRunId2);
        }

        using (var gs2Req = new HttpRequestMessage(HttpMethod.Post, "/sessions")
               {
                   Content = new ByteArrayContent(msgpackPayload),
               })
        {
            gs2Req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            gs2Req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", offlineAccess);
            using var gs2Resp = await host.Http.SendAsync(gs2Req);
            Assert.Equal(HttpStatusCode.OK, gs2Resp.StatusCode);
            host.TrackSid(gs2Resp.Headers.GetValues("sid").First());
        }

        using (var acc2Req = new HttpRequestMessage(HttpMethod.Get, "/account"))
        {
            acc2Req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", offlineAccess);
            using var acc2Resp = await host.Http.SendAsync(acc2Req);
            Assert.Equal(HttpStatusCode.OK, acc2Resp.StatusCode);
            using var acc2Doc = JsonDocument.Parse(await acc2Resp.Content.ReadAsStringAsync());
            var runs2 = acc2Doc.RootElement.GetProperty("player").GetProperty("runs").EnumerateArray().ToList();
            Assert.Single(runs2);
            Assert.Equal(sdkRunId2, runs2[0].GetProperty("id").GetString());
        }
    }
}
