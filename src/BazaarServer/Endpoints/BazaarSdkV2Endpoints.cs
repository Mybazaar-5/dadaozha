using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using BazaarCore.Data;
using BazaarCore.Models;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarServer.Accounts;
using BazaarServer.Game;
using BazaarServer.Mods;
using BazaarServer.Storage;
using BazaarServer.TempoNet;

namespace BazaarServer.Endpoints;

/// <summary>
/// S21 PTR (v1.0.13631+) 新版 Bazaar.Sdk V2 HTTP 根路径协议实现。
/// 与旧版正式服/安卓端 /api/* (TempoNetEndpoints) 及游戏对局网关 (GameServerEndpoints) 100% 和平共存：
/// - 对唯一同路径 POST /sessions 通过 Content-Type: application/json / X-Bazaar-Sdk 头精准分流至 V2 账号登录，
///   其余 MessagePack 二进制请求透传给 GameServerEndpoints.MapPost("/sessions")；
/// - 所有 JSON 字段名、枚举 snake_case 字符串、HTTP 状态码 (200/201/202/204/304) 与 ETag 均严格对齐
///   Bazaar.Sdk.Application / Bazaar.Sdk.Infra.Json 反编译契约；
/// - 共享 AccountStore / SessionStore / Persistence / GameDataRepository 单一真源，自建服默认全英雄、全藏品、全模式解锁。
/// </summary>
public static class BazaarSdkV2Endpoints
{
    private const short CurrentTermsVersion = 1;
    private const int DefaultAccessTokenTtlSeconds = 12 * 3600;
    private const int DefaultRefreshTokenTtlSeconds = 30 * 24 * 3600;
    private const int DefaultChallengeTtlSeconds = 300;
    private const int MaxBodyBytes = 64 * 1024;

    /// <summary>与 TempoNetEndpoints / Unlocker 一致的不可装备/缺失 21.1 Addressables 资源的英雄皮肤黑名单（防止旧客户端或回退表下发）。</summary>
    private static readonly HashSet<string> NonEquippableHeroSkinIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "a416f9477a147134cb1274f1c402bcd6", // Skin_KAR_01_Creature (战内变身形态)
        "3809c54a2d55af7409434dfa8b0c1631", // Skin_PYG_10b (21.1 catalog.bin 缺失 SkinAssetDataSO Location)
        "638754a03b5816f46a8e905815e8800a", // Skin_JUL_08b (21.1 catalog.bin 缺失 SkinAssetDataSO Location)
    };

    private static readonly string[] AllSdkHeroWires =
    [
        "vanessa",
        "pygmalien",
        "dooley",
        "mak",
        "stelle",
        "jules",
        "karnok",
        "the_dragons",
    ];

    private static readonly string[] AllDefaultTutorials =
    [
        "main",
        "pve_defeat",
        "pve_victory",
        "pvp_defeat",
        "pvp_victory",
        "pvp_bronze_victory",
        "pvp_silver_victory",
        "sandstorm",
        "hero_jules",
        "hero_karnok",
        "hero_the_dragons",
    ];

    /// <summary>
    /// Bazaar.Sdk.Domain.JsonReader.ReadDateTimeOffset 硬编码要求末尾为 ASCII 'Z'（拒绝 "+00:00"）。
    /// 统一在 V2 JsonOpts 中将所有 DateTimeOffset 序列化为 UTC 'Z' 格式，全接口零畸形。
    /// </summary>
    private sealed class UtcZDateTimeOffsetConverter : JsonConverter<DateTimeOffset>
    {
        public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => DateTimeOffset.Parse(reader.GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

        public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options)
            => writer.WriteStringValue(value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));
    }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = null,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
        Converters = { new UtcZDateTimeOffsetConverter() },
    };

    private sealed class CatalogEntryPayload
    {
        public required string Href { get; init; }
        public required byte[] Bytes { get; init; }
        public required string ETag { get; init; }
    }

    private sealed class CollectibleIndexItem
    {
        public required short ShortId { get; init; }
        public required Guid SourceId { get; init; }
        public required string NormalizedGuid { get; init; }
        public required string TypeWire { get; init; }
        public required string Name { get; init; }
        public required string RarityWire { get; init; }
        public string? ApplicableHeroWire { get; init; }
    }

    private sealed class SdkCatalogSnapshot
    {
        public required CatalogEntryPayload Achievements { get; init; }
        public required CatalogEntryPayload Announcements { get; init; }
        public required CatalogEntryPayload Atlas { get; init; }
        public required CatalogEntryPayload Cards { get; init; }
        public required CatalogEntryPayload Collectibles { get; init; }
        public required CatalogEntryPayload Offers { get; init; }
        public required CatalogEntryPayload Progression { get; init; }
        public required CatalogEntryPayload RankLadder { get; init; }
        public required CatalogEntryPayload RewardCampaigns { get; init; }
        public required CatalogEntryPayload Seasons { get; init; }
        public required CatalogEntryPayload Titles { get; init; }

        public required IReadOnlyList<CollectibleIndexItem> CollectibleItems { get; init; }
        public required IReadOnlyDictionary<short, CollectibleIndexItem> CollectibleByShortId { get; init; }
        public required IReadOnlyDictionary<string, CollectibleIndexItem> CollectibleByNormGuid { get; init; }
        public required short ActiveSeasonId { get; init; }
    }

    private sealed class AccountV2RuntimeState
    {
        public readonly object Sync = new();
        public short AcceptedTermsVersion = CurrentTermsVersion;
        public short ActiveTitleId = 0;
        public HashSet<string> CompletedTutorials = new(AllDefaultTutorials, StringComparer.OrdinalIgnoreCase);
        public DateTimeOffset? ScheduledDeletionAt;
        public string? PendingRunId;
        public string? BoundActualRunId;
        public string? BoundSdkRunId;
        public string? PendingRunHeroWire;
        public string? PendingRunModeWire;
        public DateTimeOffset PendingRunCreatedAt;
    }

    private static readonly ConcurrentDictionary<Guid, AccountV2RuntimeState> RuntimeStates = new();

    private static AccountV2RuntimeState GetState(Guid accountId)
        => RuntimeStates.GetOrAdd(accountId, _ => new AccountV2RuntimeState());

    public static void Map(WebApplication app)
    {
        var accounts = app.Services.GetRequiredService<AccountStore>();
        var sessions = app.Services.GetRequiredService<SessionStore>();
        var db = app.Services.GetRequiredService<Persistence>();
        var modHost = app.Services.GetService<ServerModHost>();
        var baseRepo = app.Services.GetService<GameDataRepository>();
        var logger = app.Services.GetService<ILoggerFactory>()?.CreateLogger("BazaarSdkV2");

        // 懒加载且线程安全的目录快照，首次请求时基于 GameDataRepository + valid_collectible_ids.json 构建
        var catalogLazy = new Lazy<SdkCatalogSnapshot>(
            () => BuildCatalogSnapshot(modHost?.ActiveRepository ?? baseRepo),
            LazyThreadSafetyMode.ExecutionAndPublication);

        SdkCatalogSnapshot GetCatalog() => catalogLazy.Value;

        // ── 1. 唯一同路径冲突分流中间件：POST /sessions (JSON -> V2 登录；二进制 MessagePack -> GameServerEndpoints) ──
        app.Use(async (ctx, next) =>
        {
            if (HttpMethods.IsPost(ctx.Request.Method)
                && ctx.Request.Path.Equals("/sessions", StringComparison.OrdinalIgnoreCase)
                && IsSdkV2JsonSessionRequest(ctx.Request))
            {
                await HandleCreateSessionOrAccountAsync(ctx, accounts, sessions, db, GetCatalog(), logger, isAccountCreation: false);
                return;
            }
            await next();
        });

        // ── 2. 客户端状态与 11 个公开目录 (BazaarSdk.Init 并行拉取) ────────────────────────
        app.MapGet("/clients/status", (HttpContext ctx) =>
        {
            var cat = GetCatalog();
            string reqVer = ctx.Request.Query["version"].ToString();
            if (string.IsNullOrWhiteSpace(reqVer))
                reqVer = "1.0.13631";

            var payload = new
            {
                client = new
                {
                    status = "supported",
                    minimumSupportedVersion = "1.0.0",
                    recommendedVersion = reqVer,
                },
                service = new
                {
                    status = "available",
                },
                terms = new
                {
                    version = CurrentTermsVersion,
                },
                catalogs = new
                {
                    achievements = new { href = cat.Achievements.Href, tag = cat.Achievements.ETag },
                    announcements = new { href = cat.Announcements.Href, tag = cat.Announcements.ETag },
                    atlas = new { href = cat.Atlas.Href, tag = cat.Atlas.ETag },
                    cards = new { href = cat.Cards.Href, tag = cat.Cards.ETag },
                    collectibles = new { href = cat.Collectibles.Href, tag = cat.Collectibles.ETag },
                    offers = new { href = cat.Offers.Href, tag = cat.Offers.ETag },
                    progression = new { href = cat.Progression.Href, tag = cat.Progression.ETag },
                    rankLadder = new { href = cat.RankLadder.Href, tag = cat.RankLadder.ETag },
                    rewardCampaigns = new { href = cat.RewardCampaigns.Href, tag = cat.RewardCampaigns.ETag },
                    seasons = new { href = cat.Seasons.Href, tag = cat.Seasons.ETag },
                    titles = new { href = cat.Titles.Href, tag = cat.Titles.ETag },
                },
            };

            ctx.Response.Headers.CacheControl = "public, max-age=300";
            return Results.Json(payload, JsonOpts, statusCode: StatusCodes.Status200OK);
        });

        app.MapGet("/achievements", (HttpContext ctx) => ServeCatalogPayload(ctx, GetCatalog().Achievements));
        app.MapGet("/announcements", (HttpContext ctx) => ServeCatalogPayload(ctx, GetCatalog().Announcements));
        app.MapGet("/atlas", (HttpContext ctx) => ServeCatalogPayload(ctx, GetCatalog().Atlas));
        app.MapGet("/cards", (HttpContext ctx) => ServeCatalogPayload(ctx, GetCatalog().Cards));
        app.MapGet("/collectibles", (HttpContext ctx) => ServeCatalogPayload(ctx, GetCatalog().Collectibles));
        app.MapGet("/offers", (HttpContext ctx) => ServeCatalogPayload(ctx, GetCatalog().Offers));
        app.MapGet("/progression", (HttpContext ctx) => ServeCatalogPayload(ctx, GetCatalog().Progression));
        app.MapGet("/rank-ladder", (HttpContext ctx) => ServeCatalogPayload(ctx, GetCatalog().RankLadder));
        app.MapGet("/reward-campaigns", (HttpContext ctx) => ServeCatalogPayload(ctx, GetCatalog().RewardCampaigns));
        app.MapGet("/seasons", (HttpContext ctx) => ServeCatalogPayload(ctx, GetCatalog().Seasons));
        app.MapGet("/titles", (HttpContext ctx) => ServeCatalogPayload(ctx, GetCatalog().Titles));

        // ── 3. 客户端工作量证明挑战 (POST /client-challenges -> 201) ───────────────────────
        // ClientChallengeSolver 强校验：id.Length == 32 (ASCII), nonce.Length == 44 (32B Base64), difficulty ∈ [0..256]
        // difficulty = 0 可在 0ms 内以 counter=0 通过 SHA-256 校验，彻底消除自建服无意义算力等待。
        app.MapPost("/client-challenges", async (HttpContext ctx) =>
        {
            _ = await ReadBoundedBodyAsync(ctx, MaxBodyBytes);
            byte[] nonceBytes = RandomNumberGenerator.GetBytes(32);
            var challenge = new
            {
                id = Guid.NewGuid().ToString("N"),
                nonce = Convert.ToBase64String(nonceBytes),
                difficulty = 0,
                expiresInSeconds = DefaultChallengeTtlSeconds,
            };
            return Results.Json(challenge, JsonOpts, statusCode: StatusCodes.Status201Created);
        });

        // ── 4. 账号与会话生命周期 (POST /accounts, GET/DELETE /account, POST /tokens, DELETE /sessions/{deviceId}) ──
        app.MapPost("/accounts", async (HttpContext ctx) =>
        {
            await HandleCreateSessionOrAccountAsync(ctx, accounts, sessions, db, GetCatalog(), logger, isAccountCreation: true);
        });

        app.MapGet("/account", (HttpContext ctx) =>
        {
            var acc = ResolveBearerAccount(ctx, accounts);
            if (acc == null) return Results.StatusCode(StatusCodes.Status401Unauthorized);
            var cat = GetCatalog();
            string deviceId = NormalizeDeviceId(ctx.Request.Headers["X-Device-Id"].ToString());
            return Results.Json(BuildAccountDto(acc, accounts, sessions, db, cat, deviceId), JsonOpts, statusCode: StatusCodes.Status200OK);
        });

        app.MapDelete("/account", (HttpContext ctx) =>
        {
            var acc = ResolveBearerAccount(ctx, accounts);
            if (acc == null) return Results.StatusCode(StatusCodes.Status401Unauthorized);
            var st = GetState(acc.AccountId);
            var scheduledAt = DateTimeOffset.UtcNow.AddDays(30);
            lock (st.Sync) st.ScheduledDeletionAt = scheduledAt;
            return Results.Json(new { scheduledDeletionAt = scheduledAt }, JsonOpts, statusCode: StatusCodes.Status202Accepted);
        });

        app.MapDelete("/account/deletion", (HttpContext ctx) =>
        {
            var acc = ResolveBearerAccount(ctx, accounts);
            if (acc == null) return Results.StatusCode(StatusCodes.Status401Unauthorized);
            var st = GetState(acc.AccountId);
            lock (st.Sync) st.ScheduledDeletionAt = null;
            return Results.StatusCode(StatusCodes.Status204NoContent);
        });

        app.MapPost("/account-exports", (HttpContext ctx) =>
        {
            var acc = ResolveBearerAccount(ctx, accounts);
            if (acc == null) return Results.StatusCode(StatusCodes.Status401Unauthorized);
            var payload = new
            {
                accountId = acc.AccountId.ToString("N"),
                username = acc.Username,
                exportedAt = DateTimeOffset.UtcNow,
            };
            return Results.Json(payload, JsonOpts, statusCode: StatusCodes.Status201Created);
        });

        app.MapPost("/tokens", async (HttpContext ctx) =>
        {
            string raw = await ReadBoundedBodyAsync(ctx, MaxBodyBytes);
            string? refreshToken = null;
            string? reqDeviceId = null;
            TryParseJsonObject(raw, root =>
            {
                refreshToken = GetString(root, "refreshToken");
                reqDeviceId = GetString(root, "deviceId");
            });

            string deviceId = NormalizeDeviceId(reqDeviceId);
            if (!string.IsNullOrWhiteSpace(refreshToken))
            {
                var refreshed = accounts.TryRefreshTokens(refreshToken, clientKind: "game", deviceId: deviceId);
                if (refreshed.Ok && refreshed.Account != null && refreshed.Tokens != null)
                {
                    return Results.Json(BuildSessionDto(deviceId, refreshed.Tokens), JsonOpts, statusCode: StatusCodes.Status200OK);
                }
            }

            // 回退：若带有效 Bearer Token 或自建服客户端身份头 / 首启引导令牌，平滑续发避免切服/重启或安卓首启无故掉线
            var fallbackAcc = ResolveBearerAccount(ctx, accounts);
            if (fallbackAcc != null)
            {
                var issued = accounts.IssuePersistentTokens(fallbackAcc, clientKind: "game", deviceId: deviceId);
                return Results.Json(BuildSessionDto(deviceId, issued), JsonOpts, statusCode: StatusCodes.Status200OK);
            }

            string? tokenHeaderUser = ExtractUsernameFromHeaders(ctx.Request);
            bool isSelfHostedBootstrap = !string.IsNullOrWhiteSpace(refreshToken)
                && refreshToken.StartsWith("bazaar-selfhosted-", StringComparison.Ordinal);
            if (!string.IsNullOrWhiteSpace(tokenHeaderUser) || isSelfHostedBootstrap)
            {
                string resolvedName = ResolveSelfHostedBootstrapUsername(accounts, tokenHeaderUser);
                var accByHdr = accounts.GetOrCreateByName(resolvedName, clientKind: "game", deviceId: deviceId);
                var issued = accounts.IssuePersistentTokens(accByHdr, clientKind: "game", deviceId: deviceId);
                return Results.Json(BuildSessionDto(deviceId, issued), JsonOpts, statusCode: StatusCodes.Status200OK);
            }

            return Results.StatusCode(StatusCodes.Status401Unauthorized);
        });

        app.MapDelete("/sessions/{deviceId}", (string deviceId, HttpContext ctx) =>
        {
            string authHeader = ctx.Request.Headers["Authorization"].ToString();
            if (!string.IsNullOrWhiteSpace(authHeader))
            {
                accounts.RevokeToken(authHeader);
            }
            return Results.StatusCode(StatusCodes.Status204NoContent);
        });

        app.MapPut("/accepted-terms-version", async (HttpContext ctx) =>
        {
            var acc = ResolveBearerAccount(ctx, accounts);
            if (acc == null) return Results.StatusCode(StatusCodes.Status401Unauthorized);

            string raw = await ReadBoundedBodyAsync(ctx, MaxBodyBytes);
            short ver = CurrentTermsVersion;
            TryParseJsonObject(raw, root =>
            {
                if (root.TryGetProperty("version", out var vEl) && vEl.TryGetInt16(out short parsed))
                    ver = parsed;
            });

            var st = GetState(acc.AccountId);
            lock (st.Sync) st.AcceptedTermsVersion = Math.Max(ver, CurrentTermsVersion);
            return Results.StatusCode(StatusCodes.Status204NoContent);
        });

        // 身份证明 / 绑定 / 邮箱验证 / 重置密码占位兼容
        app.MapPost("/identity-proofs", (HttpContext ctx) =>
        {
            var acc = ResolveBearerAccount(ctx, accounts);
            if (acc == null) return Results.StatusCode(StatusCodes.Status401Unauthorized);
            return Results.Json(new { proof = Guid.NewGuid().ToString("N") }, JsonOpts, statusCode: StatusCodes.Status201Created);
        });
        app.MapPost("/identities", (HttpContext ctx) =>
        {
            var acc = ResolveBearerAccount(ctx, accounts);
            if (acc == null) return Results.StatusCode(StatusCodes.Status401Unauthorized);
            return Results.StatusCode(StatusCodes.Status201Created);
        });
        app.MapDelete("/identities/{provider}", (string provider, HttpContext ctx) =>
        {
            var acc = ResolveBearerAccount(ctx, accounts);
            if (acc == null) return Results.StatusCode(StatusCodes.Status401Unauthorized);
            return Results.StatusCode(StatusCodes.Status204NoContent);
        });
        app.MapPut("/identities/email", (HttpContext ctx) =>
            ResolveBearerAccount(ctx, accounts) == null ? Results.StatusCode(StatusCodes.Status401Unauthorized) : Results.StatusCode(StatusCodes.Status204NoContent));
        app.MapPut("/identities/email/password", (HttpContext ctx) =>
            ResolveBearerAccount(ctx, accounts) == null ? Results.StatusCode(StatusCodes.Status401Unauthorized) : Results.StatusCode(StatusCodes.Status204NoContent));
        app.MapPost("/email-verifications", () =>
            Results.Json(new { id = Guid.NewGuid().ToString("N"), expiresInSeconds = 600 }, JsonOpts, statusCode: StatusCodes.Status200OK));
        app.MapPost("/password-resets", () =>
            Results.Json(new { id = Guid.NewGuid().ToString("N"), expiresInSeconds = 600 }, JsonOpts, statusCode: StatusCodes.Status200OK));
        app.MapPut("/password-resets/{id}", () => Results.StatusCode(StatusCodes.Status204NoContent));

        // ── 5. 对局创建 / 续局 / 删除 (POST /runs, POST /runs/{runId}/sessions, DELETE /runs/{runId}) ──
        // 关键对接点：返回的 RunSessionDto.accessToken 即当前账号的 AccountStore 有效 Bearer Token，
        // 客户端拿到后会直接经由 HttpGameClient(Config.SocketURL).Initialize(runSession.AccessToken)
        // 调用 GameServerEndpoints 的 MessagePack POST /sessions + /commands！
        app.MapPost("/runs", async (HttpContext ctx) =>
        {
            var acc = ResolveBearerAccount(ctx, accounts, out string rawBearerToken);
            if (acc == null) return Results.StatusCode(StatusCodes.Status401Unauthorized);

            var cat = GetCatalog();
            string raw = await ReadBoundedBodyAsync(ctx, MaxBodyBytes);
            string heroWire = "vanessa";
            string modeWire = "unranked";
            TryParseJsonObject(raw, root =>
            {
                string? h = GetString(root, "hero");
                if (!string.IsNullOrWhiteSpace(h)) heroWire = h;
                string? m = GetString(root, "mode");
                if (!string.IsNullOrWhiteSpace(m)) modeWire = m;

                if (root.TryGetProperty("loadout", out var loadoutEl) && loadoutEl.ValueKind == JsonValueKind.Object)
                {
                    ApplySdkLoadoutUpdate(acc, accounts, cat, heroWire, loadoutEl);
                }
            });

            var st = GetState(acc.AccountId);
            string? actualActiveRunId = ResolveExistingActiveRunId(acc, sessions, db);
            string runId;
            if (!string.IsNullOrWhiteSpace(actualActiveRunId))
            {
                runId = ResolveExposedRunId(st, actualActiveRunId) ?? actualActiveRunId;
            }
            else
            {
                runId = Guid.NewGuid().ToString("N");
                lock (st.Sync)
                {
                    st.PendingRunId = runId;
                    st.BoundActualRunId = null;
                    st.BoundSdkRunId = null;
                    st.PendingRunHeroWire = NormalizeHeroWire(heroWire);
                    st.PendingRunModeWire = NormalizeRunModeWire(modeWire);
                    st.PendingRunCreatedAt = DateTimeOffset.UtcNow;
                }
            }

            var (tokenForRun, tokenTtlSeconds) = ResolveOrRefreshRunAccessToken(ctx, acc, accounts, rawBearerToken);

            logger?.LogInformation("[BazaarSdkV2] POST /runs -> user={User}, hero={Hero}, mode={Mode}, runId={RunId}",
                acc.Username, heroWire, modeWire, runId);

            return Results.Json(new
            {
                runId,
                accessToken = tokenForRun,
                accessTokenExpiresInSeconds = tokenTtlSeconds,
            }, JsonOpts, statusCode: StatusCodes.Status201Created);
        });

        app.MapPost("/runs/{runId}/sessions", (string runId, HttpContext ctx) =>
        {
            var acc = ResolveBearerAccount(ctx, accounts, out string rawBearerToken);
            if (acc == null) return Results.StatusCode(StatusCodes.Status401Unauthorized);

            var st = GetState(acc.AccountId);
            string? exposedActiveRunId = ResolveExposedRunId(st, ResolveExistingActiveRunId(acc, sessions, db));
            string effectiveRunId = string.IsNullOrWhiteSpace(runId)
                ? (exposedActiveRunId ?? Guid.NewGuid().ToString("N"))
                : runId.Trim();

            var (tokenForRun, tokenTtlSeconds) = ResolveOrRefreshRunAccessToken(ctx, acc, accounts, rawBearerToken);

            logger?.LogInformation("[BazaarSdkV2] POST /runs/{RunId}/sessions -> user={User}", effectiveRunId, acc.Username);

            return Results.Json(new
            {
                runId = effectiveRunId,
                accessToken = tokenForRun,
                accessTokenExpiresInSeconds = tokenTtlSeconds,
            }, JsonOpts, statusCode: StatusCodes.Status201Created);
        });

        app.MapDelete("/runs/{runId}", async (string runId, HttpContext ctx) =>
        {
            var acc = ResolveBearerAccount(ctx, accounts);
            if (acc == null) return Results.StatusCode(StatusCodes.Status401Unauthorized);

            string accountKey = acc.AccountId.ToString("N");
            var accountLock = GameServerEndpoints.GetAccountSessionLock(accountKey);
            await accountLock.WaitAsync(ctx.RequestAborted);
            try
            {
                var mem = sessions.GetByAccount(accountKey);
                if (mem != null)
                {
                    await mem.Gate.WaitAsync(ctx.RequestAborted);
                    try
                    {
                        string? activeRunId = null;
                        var handle = SessionRegistry.Get(mem.Sid);
                        if (handle != null)
                        {
                            activeRunId = handle.Run.RunId;
                            try { db.FlushRunImmediate(activeRunId, callerHoldsSessionGate: true); } catch { }
                            if (!Persistence.IsTerminalState(handle.Run.State))
                            {
                                handle.Run.State = ERunState.EndRunDefeat;
                                handle.Run.PublishPublicSummary();
                                handle.Run.BumpStateVersion();
                            }
                            try { db.MarkRunEnded(activeRunId, ERunState.EndRunDefeat, "conceded"); } catch { }
                        }
                        mem.CommandLog.Clear();
                        sessions.Remove(mem.Sid);
                        SessionRegistry.Detach(mem.Sid);
                        GameServerEndpoints.DetachRidCache(mem.Sid);
                        if (!string.IsNullOrWhiteSpace(activeRunId))
                        {
                            GameServerEndpoints.DetachRunRidCache(activeRunId);
                        }
                    }
                    finally
                    {
                        mem.Gate.Release();
                    }
                }
                else if (db.PendingDebounceCount > 0)
                {
                    try { db.FlushAccountPendingSaves(acc.AccountId); } catch { }
                }

                if (!string.IsNullOrWhiteSpace(runId))
                {
                    string trimmedRunId = runId.Trim();
                    try { db.MarkRunEnded(trimmedRunId, ERunState.EndRunDefeat, "conceded"); } catch { }
                    GameServerEndpoints.DetachRunRidCache(trimmedRunId);
                }

                var dbConceded = db.ConcedeActiveRuns(acc.AccountId);
                if (dbConceded != null)
                {
                    GameServerEndpoints.DetachRunRidCache(dbConceded.RunId);
                }

                var st = GetState(acc.AccountId);
                string? boundActualToClose = null;
                lock (st.Sync)
                {
                    if (!string.IsNullOrWhiteSpace(st.BoundActualRunId))
                        boundActualToClose = st.BoundActualRunId;
                    st.PendingRunId = null;
                    st.BoundActualRunId = null;
                    st.BoundSdkRunId = null;
                    st.PendingRunHeroWire = null;
                    st.PendingRunModeWire = null;
                }
                if (!string.IsNullOrWhiteSpace(boundActualToClose))
                {
                    try { db.MarkRunEnded(boundActualToClose, ERunState.EndRunDefeat, "conceded"); } catch { }
                    GameServerEndpoints.DetachRunRidCache(boundActualToClose);
                }
            }
            finally
            {
                accountLock.Release();
            }

            return Results.StatusCode(StatusCodes.Status204NoContent);
        });

        // ── 6. 英雄配装 / 租借 / 教程 / 称号 / 昵称 / 排行榜 / 成就 / 邮件 / 商店 ───────────
        app.MapPatch("/heroes/{hero}/loadout", async (string hero, HttpContext ctx) =>
        {
            var acc = ResolveBearerAccount(ctx, accounts);
            if (acc == null) return Results.StatusCode(StatusCodes.Status401Unauthorized);

            string raw = await ReadBoundedBodyAsync(ctx, MaxBodyBytes);
            var cat = GetCatalog();
            TryParseJsonObject(raw, root => ApplySdkLoadoutUpdate(acc, accounts, cat, hero, root));
            return Results.StatusCode(StatusCodes.Status204NoContent);
        });

        // 兼容文档/外部调用使用 PUT 的情况
        app.MapPut("/heroes/{hero}/loadout", async (string hero, HttpContext ctx) =>
        {
            var acc = ResolveBearerAccount(ctx, accounts);
            if (acc == null) return Results.StatusCode(StatusCodes.Status401Unauthorized);

            string raw = await ReadBoundedBodyAsync(ctx, MaxBodyBytes);
            var cat = GetCatalog();
            TryParseJsonObject(raw, root => ApplySdkLoadoutUpdate(acc, accounts, cat, hero, root));
            return Results.StatusCode(StatusCodes.Status204NoContent);
        });

        app.MapPost("/heroes/{hero}/rental", (string hero, HttpContext ctx) =>
        {
            var acc = ResolveBearerAccount(ctx, accounts);
            if (acc == null) return Results.StatusCode(StatusCodes.Status401Unauthorized);
            return Results.Json(new { runs = 1, remainingGems = acc.Gems }, JsonOpts, statusCode: StatusCodes.Status200OK);
        });

        app.MapPatch("/tutorials", async (HttpContext ctx) =>
        {
            var acc = ResolveBearerAccount(ctx, accounts);
            if (acc == null) return Results.StatusCode(StatusCodes.Status401Unauthorized);

            string raw = await ReadBoundedBodyAsync(ctx, MaxBodyBytes);
            var st = GetState(acc.AccountId);
            TryParseJsonObject(raw, root =>
            {
                lock (st.Sync)
                {
                    if (root.TryGetProperty("completed", out var compEl) && compEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in compEl.EnumerateArray())
                        {
                            string? val = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
                            if (!string.IsNullOrWhiteSpace(val)) st.CompletedTutorials.Add(val.Trim());
                        }
                    }
                    if (root.TryGetProperty("reset", out var resetEl) && resetEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in resetEl.EnumerateArray())
                        {
                            string? val = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
                            if (!string.IsNullOrWhiteSpace(val)) st.CompletedTutorials.Remove(val.Trim());
                        }
                    }
                }
            });
            return Results.StatusCode(StatusCodes.Status204NoContent);
        });

        app.MapPost("/tutorials", async (HttpContext ctx) =>
        {
            var acc = ResolveBearerAccount(ctx, accounts);
            if (acc == null) return Results.StatusCode(StatusCodes.Status401Unauthorized);
            _ = await ReadBoundedBodyAsync(ctx, MaxBodyBytes);
            return Results.StatusCode(StatusCodes.Status204NoContent);
        });

        app.MapGet("/messages", (HttpContext ctx) =>
        {
            var acc = ResolveBearerAccount(ctx, accounts);
            if (acc == null) return Results.StatusCode(StatusCodes.Status401Unauthorized);
            return Results.Json(Array.Empty<object>(), JsonOpts, statusCode: StatusCodes.Status200OK);
        });

        app.MapPatch("/messages", (HttpContext ctx) =>
        {
            var acc = ResolveBearerAccount(ctx, accounts);
            if (acc == null) return Results.StatusCode(StatusCodes.Status401Unauthorized);
            return Results.StatusCode(StatusCodes.Status204NoContent);
        });

        app.MapGet("/rankings", (HttpContext ctx) =>
        {
            var acc = ResolveBearerAccount(ctx, accounts);
            if (acc == null) return Results.StatusCode(StatusCodes.Status401Unauthorized);
            return Results.Json(BuildRankingsArray(acc), JsonOpts, statusCode: StatusCodes.Status200OK);
        });

        app.MapGet("/leaderboards", (HttpContext ctx) =>
        {
            var cat = GetCatalog();
            string type = ctx.Request.Query["type"].ToString();
            if (string.IsNullOrWhiteSpace(type)) type = "rating";
            short seasonId = cat.ActiveSeasonId;
            if (short.TryParse(ctx.Request.Query["season"].ToString(), out short qs) && qs > 0)
                seasonId = qs;
            int page = 1;
            if (int.TryParse(ctx.Request.Query["page"].ToString(), out int qp) && qp > 0)
                page = qp;

            string heroParam = ctx.Request.Query["hero"].ToString();
            object board = type switch
            {
                "hero" => new
                {
                    type = "hero",
                    season = seasonId,
                    hero = NormalizeHeroWire(heroParam),
                    page,
                    pageCount = 1,
                    entries = Array.Empty<object>(),
                },
                "ten_win_streak" => new
                {
                    type = "ten_win_streak",
                    page,
                    pageCount = 1,
                    entries = Array.Empty<object>(),
                },
                "perfect_streak" => new
                {
                    type = "perfect_streak",
                    page,
                    pageCount = 1,
                    entries = Array.Empty<object>(),
                },
                _ => new
                {
                    type = "rating",
                    season = seasonId,
                    page,
                    pageCount = 1,
                    entries = Array.Empty<object>(),
                },
            };

            return Results.Json(new[] { board }, JsonOpts, statusCode: StatusCodes.Status200OK);
        });

        app.MapGet("/player-achievements", (HttpContext ctx) =>
            ResolveBearerAccount(ctx, accounts) == null
                ? Results.StatusCode(StatusCodes.Status401Unauthorized)
                : Results.Json(Array.Empty<object>(), JsonOpts, statusCode: StatusCodes.Status200OK));

        app.MapPost("/achievements/{id}/claims", (string id, HttpContext ctx) =>
            ResolveBearerAccount(ctx, accounts) == null
                ? Results.StatusCode(StatusCodes.Status401Unauthorized)
                : Results.StatusCode(StatusCodes.Status204NoContent));

        app.MapGet("/platform-achievements", (HttpContext ctx) =>
            ResolveBearerAccount(ctx, accounts) == null
                ? Results.StatusCode(StatusCodes.Status401Unauthorized)
                : Results.Json(Array.Empty<object>(), JsonOpts, statusCode: StatusCodes.Status200OK));

        app.MapPost("/platform-achievements", (HttpContext ctx) =>
            ResolveBearerAccount(ctx, accounts) == null
                ? Results.StatusCode(StatusCodes.Status401Unauthorized)
                : Results.StatusCode(StatusCodes.Status204NoContent));

        app.MapGet("/player-card-stamps", (HttpContext ctx) =>
            ResolveBearerAccount(ctx, accounts) == null
                ? Results.StatusCode(StatusCodes.Status401Unauthorized)
                : Results.Json(Array.Empty<object>(), JsonOpts, statusCode: StatusCodes.Status200OK));

        app.MapPut("/profile/active-title", async (HttpContext ctx) =>
        {
            var acc = ResolveBearerAccount(ctx, accounts);
            if (acc == null) return Results.StatusCode(StatusCodes.Status401Unauthorized);
            string raw = await ReadBoundedBodyAsync(ctx, MaxBodyBytes);
            var st = GetState(acc.AccountId);
            TryParseJsonObject(raw, root =>
            {
                if (root.TryGetProperty("titleId", out var tEl) && tEl.TryGetInt16(out short tid))
                {
                    lock (st.Sync) st.ActiveTitleId = tid;
                }
            });
            return Results.StatusCode(StatusCodes.Status204NoContent);
        });

        app.MapGet("/usernames/{username}", (string username, HttpContext ctx) =>
        {
            if (ResolveBearerAccount(ctx, accounts) == null)
                return Results.StatusCode(StatusCodes.Status401Unauthorized);
            return Results.StatusCode(StatusCodes.Status204NoContent);
        });

        app.MapPut("/profile/username", async (HttpContext ctx) =>
        {
            var acc = ResolveBearerAccount(ctx, accounts);
            if (acc == null) return Results.StatusCode(StatusCodes.Status401Unauthorized);
            _ = await ReadBoundedBodyAsync(ctx, MaxBodyBytes);
            return Results.StatusCode(StatusCodes.Status204NoContent);
        });

        app.MapPost("/transactions", (HttpContext ctx) =>
        {
            var acc = ResolveBearerAccount(ctx, accounts);
            if (acc == null) return Results.StatusCode(StatusCodes.Status401Unauthorized);
            return Results.Json(new { rewards = Array.Empty<object>(), remainingGems = acc.Gems }, JsonOpts, statusCode: StatusCodes.Status200OK);
        });

        app.MapPost("/purchases", (HttpContext ctx) =>
        {
            var acc = ResolveBearerAccount(ctx, accounts);
            if (acc == null) return Results.StatusCode(StatusCodes.Status401Unauthorized);
            return Results.Json(new { id = Guid.NewGuid().ToString("N"), checkout = "" }, JsonOpts, statusCode: StatusCodes.Status201Created);
        });

        app.MapPut("/purchases/{purchaseId}", (string purchaseId, HttpContext ctx) =>
        {
            var acc = ResolveBearerAccount(ctx, accounts);
            if (acc == null) return Results.StatusCode(StatusCodes.Status401Unauthorized);
            return Results.Json(new { rewards = Array.Empty<object>(), remainingGems = acc.Gems }, JsonOpts, statusCode: StatusCodes.Status200OK);
        });

        app.MapPost("/purchases/restore", (HttpContext ctx) =>
        {
            var acc = ResolveBearerAccount(ctx, accounts);
            if (acc == null) return Results.StatusCode(StatusCodes.Status401Unauthorized);
            return Results.Json(new { rewards = Array.Empty<object>() }, JsonOpts, statusCode: StatusCodes.Status200OK);
        });

        app.MapPost("/cheats/rewards", (HttpContext ctx) =>
            ResolveBearerAccount(ctx, accounts) == null ? Results.StatusCode(StatusCodes.Status401Unauthorized) : Results.StatusCode(StatusCodes.Status204NoContent));
        app.MapPut("/cheats/game-access", (HttpContext ctx) =>
            ResolveBearerAccount(ctx, accounts) == null ? Results.StatusCode(StatusCodes.Status401Unauthorized) : Results.StatusCode(StatusCodes.Status204NoContent));

        // 21.0 客户端主菜单锦标赛轮询与 SSE 事件流接口（自建单机/联机均平滑返回空闲态，彻底消除每 4 秒 404 报错）
        app.MapGet("/tournaments/membership", () =>
            Results.Json(new
            {
                state = "none",
                lobbyId = (string?)null,
                sessionId = (string?)null,
                removal = (object?)null
            }, JsonOpts, statusCode: StatusCodes.Status200OK));

        app.MapGet("/tournaments/queue", () =>
            Results.Json(new
            {
                inQueue = false,
                queueSize = 0
            }, JsonOpts, statusCode: StatusCodes.Status200OK));

        app.MapGet("/tournaments/lobbies", () =>
            Results.Json(Array.Empty<object>(), JsonOpts, statusCode: StatusCodes.Status200OK));

        app.MapGet("/tournaments/events", async (HttpContext ctx) =>
        {
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            ctx.Response.ContentType = "text/event-stream; charset=utf-8";
            ctx.Response.Headers["Cache-Control"] = "no-cache";
            try
            {
                await ctx.Response.WriteAsync(": connected\n\n", ctx.RequestAborted);
                await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
                while (!ctx.RequestAborted.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromSeconds(20), ctx.RequestAborted);
                    await ctx.Response.WriteAsync(": keepalive\n\n", ctx.RequestAborted);
                    await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
                }
            }
            catch (OperationCanceledException)
            {
                // 客户端切换场景主动取消 SSE 连接属正常行为
            }
        });
    }

    /// <summary>
    /// 安卓/PC 自建服零登录墙引导认证（refresh_token 以 bazaar-selfhosted- 开头）解析目标用户名：
    /// 1) 优先采用请求头显式传入的 X-Username / X-Bazaar-Username-Utf8；
    /// 2) 未传时优先继承本机已有最活跃账号（避免老玩家从 18.0 升级到 21.x SDK V2 后被切到全新的 "Player" 空白档）；
    /// 3) 全新设备无历史账号时回退 "Player"。
    /// </summary>
    private static string ResolveSelfHostedBootstrapUsername(AccountStore accounts, string? headerUsername)
    {
        if (!string.IsNullOrWhiteSpace(headerUsername))
            return headerUsername.Trim();

        var existing = accounts.All
            .Where(a => !string.IsNullOrWhiteSpace(a.Username))
            .OrderByDescending(a => !string.Equals(a.Username, "Player", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(a => a.LastActiveUtc)
            .FirstOrDefault();

        return existing != null ? existing.Username : "Player";
    }

    // ── 核心登录 / 注册处理（POST /sessions 与 POST /accounts 共用）─────────────────────────

    private static bool IsSdkV2JsonSessionRequest(HttpRequest req)
    {
        if (!string.IsNullOrWhiteSpace(req.Headers["X-Bazaar-Sdk"].ToString()))
            return true;
        string ct = req.ContentType ?? "";
        return ct.IndexOf("application/json", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static async Task HandleCreateSessionOrAccountAsync(
        HttpContext ctx,
        AccountStore accounts,
        SessionStore sessions,
        Persistence db,
        SdkCatalogSnapshot cat,
        ILogger? logger,
        bool isAccountCreation)
    {
        string raw = await ReadBoundedBodyAsync(ctx, MaxBodyBytes);
        string identityType = "";
        string? ticket = null;
        string? email = null;
        string? password = null;
        string? refreshToken = null;
        string? reqDeviceId = null;
        string? prevDeviceId = null;
        string? externalToken = null;
        string? guestCred = null;
        string buildPlatform = "windows";
        string buildStorefront = "steam";
        string buildVersion = "1.0.13631";

        TryParseJsonObject(raw, root =>
        {
            prevDeviceId = GetString(root, "previousDeviceId");
            if (root.TryGetProperty("build", out var buildEl) && buildEl.ValueKind == JsonValueKind.Object)
            {
                buildPlatform = GetString(buildEl, "platform") ?? buildPlatform;
                buildStorefront = GetString(buildEl, "storefront") ?? buildStorefront;
                buildVersion = GetString(buildEl, "version") ?? buildVersion;
            }
            if (root.TryGetProperty("identity", out var idEl) && idEl.ValueKind == JsonValueKind.Object)
            {
                identityType = (GetString(idEl, "type") ?? "").Trim().ToLowerInvariant();
                ticket = GetString(idEl, "ticket");
                email = GetString(idEl, "email");
                password = GetString(idEl, "password");
                refreshToken = GetString(idEl, "refreshToken");
                reqDeviceId = GetString(idEl, "deviceId");
                guestCred = GetString(idEl, "credential");
                externalToken = GetString(idEl, "token") ?? GetString(idEl, "code") ?? GetString(idEl, "assertion");
            }
        });

        string deviceId = NormalizeDeviceId(reqDeviceId ?? prevDeviceId ?? ctx.Request.Headers["X-Device-Id"].ToString());
        string? headerUsername = ExtractUsernameFromHeaders(ctx.Request);

        AccountStore.Account? acc = null;
        AccountStore.IssuedTokenPair? issued = null;

        switch (identityType)
        {
            case "refresh_token":
            {
                if (!string.IsNullOrWhiteSpace(refreshToken))
                {
                    var refreshed = accounts.TryRefreshTokens(refreshToken, clientKind: "game", deviceId: deviceId);
                    if (refreshed.Ok && refreshed.Account != null && refreshed.Tokens != null)
                    {
                        acc = refreshed.Account;
                        issued = refreshed.Tokens;
                    }
                }
                if (acc == null && (!string.IsNullOrWhiteSpace(headerUsername)
                    || (!string.IsNullOrWhiteSpace(refreshToken)
                        && refreshToken.StartsWith("bazaar-selfhosted-", StringComparison.Ordinal))))
                {
                    string resolvedName = ResolveSelfHostedBootstrapUsername(accounts, headerUsername);
                    acc = accounts.GetOrCreateByName(resolvedName, clientKind: "game", deviceId: deviceId);
                    issued = accounts.IssuePersistentTokens(acc, clientKind: "game", deviceId: deviceId);
                }
                if (acc == null)
                {
                    ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return;
                }
                break;
            }
            case "email_password":
            case "email_code":
            {
                string loginName = !string.IsNullOrWhiteSpace(email) ? email! : (headerUsername ?? "Player");
                var res = accounts.LoginByNameWithSecret(
                    loginName,
                    password,
                    clientKind: "game",
                    deviceId: deviceId,
                    allowAutoBindSecret: isAccountCreation,
                    boundEmail: email);
                if (!res.Ok || res.Account == null || res.Tokens == null)
                {
                    ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return;
                }
                acc = res.Account;
                issued = res.Tokens;
                break;
            }
            case "steam":
            {
                // 优先采用启动器注入的 UTF-8 用户名，确保 PTR 玩家无缝延续旧正式服/启动器的既有账号与存档
                if (!string.IsNullOrWhiteSpace(headerUsername))
                {
                    acc = accounts.GetOrCreateByName(headerUsername, clientKind: "game", deviceId: deviceId);
                }
                else if (TryExtractEmbeddedUsernameFromTicket(ticket, out string embeddedUser))
                {
                    acc = accounts.GetOrCreateByName(embeddedUser, clientKind: "game", deviceId: deviceId);
                }
                else if (!string.IsNullOrWhiteSpace(ticket))
                {
                    acc = accounts.GetOrCreateBySteamTicket(ticket, clientKind: "game", deviceId: deviceId);
                }
                else
                {
                    acc = accounts.GetOrCreateByName("Player", clientKind: "game", deviceId: deviceId);
                }
                issued = accounts.IssuePersistentTokens(acc, clientKind: "game", deviceId: deviceId);
                break;
            }
            default:
            {
                // guest / google_play_games / apple_game_center / google_id / apple_id / 空体兜底
                if (!string.IsNullOrWhiteSpace(headerUsername))
                {
                    acc = accounts.GetOrCreateByName(headerUsername, clientKind: "game", deviceId: deviceId);
                }
                else
                {
                    string seed = externalToken ?? guestCred ?? deviceId;
                    string fallbackName = "Player_" + AccountStore.Fingerprint(seed)[..6];
                    acc = accounts.GetOrCreateByName(fallbackName, clientKind: "game", deviceId: deviceId);
                }
                issued = accounts.IssuePersistentTokens(acc, clientKind: "game", deviceId: deviceId);
                break;
            }
        }

        var authDto = new
        {
            account = BuildAccountDto(acc, accounts, sessions, db, cat, deviceId, buildVersion, buildPlatform, buildStorefront),
            session = BuildSessionDto(deviceId, issued!),
            client = new
            {
                upgradeRecommended = false,
            },
        };

        logger?.LogInformation(
            "[BazaarSdkV2] {Route} ({IdentityType}) -> user={User}, accountId={AccountId}, deviceId={DeviceId}",
            isAccountCreation ? "POST /accounts" : "POST /sessions",
            string.IsNullOrEmpty(identityType) ? "guest" : identityType,
            acc.Username,
            acc.AccountId.ToString("N"),
            deviceId);

        ctx.Response.StatusCode = StatusCodes.Status201Created;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        await JsonSerializer.SerializeAsync(ctx.Response.Body, authDto, JsonOpts, ctx.RequestAborted);
    }

    // ── DTO 构造辅助（100% 严格对齐 *DtoJson.cs 字段与类型）────────────────────────────────

    private static object BuildSessionDto(string deviceId, AccountStore.IssuedTokenPair tokens)
    {
        int accessTtl = Math.Max(300, (int)(tokens.AccessExpiresAt - DateTime.UtcNow).TotalSeconds);
        int refreshTtl = Math.Max(3600, (int)(tokens.RefreshExpiresAt - DateTime.UtcNow).TotalSeconds);
        return new
        {
            deviceId,
            accessToken = tokens.AccessToken,
            accessTokenExpiresInSeconds = accessTtl > 0 ? accessTtl : DefaultAccessTokenTtlSeconds,
            refreshToken = tokens.RefreshToken,
            refreshTokenExpiresInSeconds = refreshTtl > 0 ? refreshTtl : DefaultRefreshTokenTtlSeconds,
        };
    }

    private static object BuildAccountDto(
        AccountStore.Account acc,
        AccountStore accounts,
        SessionStore sessions,
        Persistence db,
        SdkCatalogSnapshot cat,
        string deviceId,
        string buildVersion = "1.0.13631",
        string platform = "windows",
        string storefront = "steam")
    {
        var st = GetState(acc.AccountId);
        short acceptedTerms;
        short activeTitle;
        string[] tutorials;
        DateTimeOffset? scheduledDeletion;
        lock (st.Sync)
        {
            acceptedTerms = Math.Max(st.AcceptedTermsVersion, CurrentTermsVersion);
            activeTitle = st.ActiveTitleId;
            tutorials = st.CompletedTutorials.ToArray();
            scheduledDeletion = st.ScheduledDeletionAt;
        }

        DateTimeOffset createdAt = new(DateTime.SpecifyKind(acc.CreatedAt, DateTimeKind.Utc));
        long numericAccountId = ComputeStablePositiveInt64(acc.AccountId);

        var identities = new List<object>
        {
            new
            {
                type = "steam",
                subject = ComputeStableSteamSubject(acc.Username),
                linkedAt = createdAt,
            },
        };
        if (!string.IsNullOrWhiteSpace(acc.BoundEmail))
        {
            identities.Add(new
            {
                type = "email",
                email = acc.BoundEmail,
                linkedAt = createdAt,
            });
        }

        var heroDtos = new List<object>(AllSdkHeroWires.Length);
        foreach (string heroWire in AllSdkHeroWires)
        {
            string clientHeroName = SdkHeroWireToClientHeroName(heroWire);
            var loadout = accounts.GetHeroLoadout(acc, clientHeroName);
            heroDtos.Add(new
            {
                id = heroWire,
                loadout = BuildLoadoutDto(loadout, cat),
                stats = Array.Empty<object>(),
                rentedRuns = (int?)null,
            });
        }

        var ownedCollectibles = new List<object>(cat.CollectibleItems.Count);
        foreach (var item in cat.CollectibleItems)
        {
            ownedCollectibles.Add(new
            {
                id = item.ShortId,
                grantSource = "rewarded",
                grantedAt = createdAt,
            });
        }

        var ownedTitles = new object[]
        {
            new { id = (short)0, grantSource = "rewarded", grantedAt = createdAt },
            new { id = (short)1, grantSource = "rewarded", grantedAt = createdAt },
        };

        var activeRuns = BuildActiveRunsArray(acc, sessions, db);

        return new
        {
            id = numericAccountId,
            state = "active",
            acceptedTermsVersion = acceptedTerms,
            gameAccess = "full",
            createdAt,
            scheduledDeletionAt = scheduledDeletion,
            identities,
            sessions = new object[]
            {
                new
                {
                    deviceId,
                    buildVersion,
                    issuedAt = DateTimeOffset.UtcNow,
                    platform,
                    storefront,
                },
            },
            player = new
            {
                gems = acc.Gems,
                profile = new
                {
                    username = acc.Username,
                    activeTitleId = activeTitle,
                },
                levelPoints = 1000,
                unlockedDifficulty = "legendary",
                heroes = heroDtos,
                heroRentals = Array.Empty<object>(),
                collectibles = ownedCollectibles,
                titles = ownedTitles,
                runs = activeRuns,
                tutorials,
                gemPacks = Array.Empty<string>(),
                rankings = BuildRankingsArray(acc),
                messages = Array.Empty<object>(),
            },
        };
    }

    private static object BuildLoadoutDto(AccountStore.HeroLoadoutState loadout, SdkCatalogSnapshot cat)
    {
        short? ResolveShortId(string? normGuid)
        {
            if (string.IsNullOrWhiteSpace(normGuid)) return null;
            string clean = normGuid.Replace("-", "").Trim().ToLowerInvariant();
            if (NonEquippableHeroSkinIds.Contains(clean)) return null;
            return cat.CollectibleByNormGuid.TryGetValue(clean, out var item) ? item.ShortId : null;
        }

        return new
        {
            albumId = ResolveShortId(loadout.AlbumId),
            bankId = ResolveShortId(loadout.BankId),
            boardId = ResolveShortId(loadout.BoardId),
            cardBackId = ResolveShortId(loadout.CardBackId),
            carpetId = ResolveShortId(loadout.CarpetId),
            heroSkinId = ResolveShortId(loadout.HeroSkinId),
            stashId = ResolveShortId(loadout.StashId),
        };
    }

    private static object[] BuildActiveRunsArray(AccountStore.Account acc, SessionStore sessions, Persistence db)
    {
        var st = GetState(acc.AccountId);
        var memSession = sessions.GetByAccount(acc.AccountId.ToString("N"));
        if (memSession != null)
        {
            var handle = SessionRegistry.Get(memSession.Sid);
            if (handle != null)
            {
                var summary = handle.Run.PublicSummary;
                if (!summary.IsTerminal)
                {
                    DateTimeOffset now = DateTimeOffset.UtcNow;
                    string exposedId = ResolveExposedRunId(st, summary.RunId) ?? summary.RunId;
                    return
                    [
                        new
                        {
                            id = exposedId,
                            hero = ClientHeroToSdkHeroWire(summary.Hero),
                            mode = PlayModeToSdkRunModeWire(summary.PlayMode),
                            createdAt = now,
                            updatedAt = now,
                            victories = (int)summary.Victories,
                            defeats = (int)summary.Defeats,
                            day = (int)summary.Day,
                        },
                    ];
                }
            }
        }

        var row = db.LoadLatestActiveRun(acc.AccountId);
        if (row != null)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            string exposedId = ResolveExposedRunId(st, row.RunId) ?? row.RunId;
            return
            [
                new
                {
                    id = exposedId,
                    hero = ClientHeroToSdkHeroWire(row.Hero),
                    mode = PlayModeToSdkRunModeWire(row.PlayMode),
                    createdAt = now,
                    updatedAt = now,
                    victories = (int)row.Victories,
                    defeats = (int)row.Defeats,
                    day = (int)row.Day,
                },
            ];
        }

        _ = ResolveExposedRunId(st, null);
        return Array.Empty<object>();
    }

    private static object[] BuildRankingsArray(AccountStore.Account acc)
    {
        string rankWire = acc.LocalRankTier switch
        {
            0 => "bronze",
            1 => "silver",
            2 => "gold",
            3 => "diamond",
            _ => "legendary",
        };
        int division = Math.Clamp(acc.LocalRankDivision, 1, 5);
        int points = Math.Max(0, acc.LocalRankPoints);
        int rating = Math.Max(0, acc.LocalRankRating);

        return
        [
            new
            {
                type = "rating",
                standing = new
                {
                    rank = rankWire,
                    progress = new
                    {
                        division,
                        points,
                    },
                },
                score = rating,
                position = (int?)null,
            },
        ];
    }

    private static void ApplySdkLoadoutUpdate(
        AccountStore.Account acc,
        AccountStore accounts,
        SdkCatalogSnapshot cat,
        string heroWire,
        JsonElement loadoutEl)
    {
        string clientHeroName = SdkHeroWireToClientHeroName(heroWire);

        string? ResolveField(string propName)
        {
            if (!loadoutEl.TryGetProperty(propName, out var el))
                return null; // 未包含该字段，不覆盖
            if (el.ValueKind == JsonValueKind.Null)
                return string.Empty; // 显式置空 = 卸下恢复默认
            if (el.TryGetInt16(out short sid) && cat.CollectibleByShortId.TryGetValue(sid, out var item))
                return item.NormalizedGuid;
            if (el.ValueKind == JsonValueKind.String)
            {
                string raw = el.GetString() ?? string.Empty;
                string clean = raw.Replace("-", "").Trim().ToLowerInvariant();
                if (NonEquippableHeroSkinIds.Contains(clean))
                    return string.Empty;
                return raw;
            }
            return null;
        }

        string? boardId = ResolveField("boardId");
        string? carpetId = ResolveField("carpetId");
        string? cardBackId = ResolveField("cardBackId");
        string? stashId = ResolveField("stashId");
        string? bankId = ResolveField("bankId");
        string? albumId = ResolveField("albumId");
        string? heroSkinId = ResolveField("heroSkinId");

        if (boardId != null || carpetId != null || cardBackId != null ||
            stashId != null || bankId != null || albumId != null || heroSkinId != null)
        {
            accounts.ApplyEquipLoadout(
                acc,
                clientHeroName,
                boardId: boardId,
                carpetId: carpetId,
                cardBackId: cardBackId,
                toyId: null,
                stashId: stashId,
                bankId: bankId,
                albumId: albumId,
                heroSkinId: heroSkinId);
        }
    }

    // ── 11 个公开目录构建与 ETag/304 分发 ────────────────────────────────────────────────

    private static SdkCatalogSnapshot BuildCatalogSnapshot(GameDataRepository? repo)
    {
        var cardsList = new List<object>();
        if (repo?.CardsById is { Count: > 0 })
        {
            short nextCardId = 1;
            foreach (var tpl in repo.CardsById.Values.OrderBy(c => c.Id, StringComparer.OrdinalIgnoreCase))
            {
                if (nextCardId >= short.MaxValue) break;
                if (tpl == null || !Guid.TryParse(tpl.Id, out var g)) continue;
                string cardTypeWire = MapCardTypeToWire(tpl.Type);
                string title = !string.IsNullOrWhiteSpace(tpl.DisplayTitle) ? tpl.DisplayTitle : (tpl.InternalName ?? tpl.Id);
                cardsList.Add(new
                {
                    id = nextCardId++,
                    sourceId = g,
                    type = cardTypeWire,
                    name = title,
                });
            }
        }

        // 藏品目录：按 valid_collectible_ids.json 白名单优先过滤，确保客户端 Addressables 100% 存在
        var whitelist = TryLoadCollectibleWhitelist();
        bool hasWhitelist = whitelist.Count > 0;
        var collectibleItems = new List<CollectibleIndexItem>();
        var byShortId = new Dictionary<short, CollectibleIndexItem>();
        var byNormGuid = new Dictionary<string, CollectibleIndexItem>(StringComparer.OrdinalIgnoreCase);

        void TryAddCollectible(Guid sourceId, string rawType, string name, string rarity, string? heroId)
        {
            if (collectibleItems.Count >= short.MaxValue - 1) return;
            string norm = sourceId.ToString("N");
            if (NonEquippableHeroSkinIds.Contains(norm) || byNormGuid.ContainsKey(norm)) return;
            string? typeWire = MapCollectibleTypeToWire(rawType);
            if (typeWire == null) return;

            short sid = (short)(collectibleItems.Count + 1);
            string? applicableHero = typeWire == "hero_skin" ? TryParseHeroWireNullable(heroId) : null;
            var item = new CollectibleIndexItem
            {
                ShortId = sid,
                SourceId = sourceId,
                NormalizedGuid = norm,
                TypeWire = typeWire,
                Name = string.IsNullOrWhiteSpace(name) ? norm : name,
                RarityWire = NormalizeRarityWire(rarity),
                ApplicableHeroWire = applicableHero,
            };
            collectibleItems.Add(item);
            byShortId[sid] = item;
            byNormGuid[norm] = item;
        }

        if (repo?.CollectiblesById is { Count: > 0 })
        {
            foreach (var tpl in repo.CollectiblesById.Values.OrderBy(c => c.Id, StringComparer.OrdinalIgnoreCase))
            {
                if (tpl == null || !Guid.TryParse(tpl.Id, out var g)) continue;
                string norm = g.ToString("N");
                if (hasWhitelist && !whitelist.ContainsKey(norm)) continue;
                string rawName = !string.IsNullOrWhiteSpace(tpl.Name) ? tpl.Name : tpl.InternalName;
                TryAddCollectible(g, tpl.GetCanonicalCategoryKey(), rawName, tpl.Rarity, tpl.HeroId);
            }
        }

        // 若 repo 为空（极少数单测场景），直接从白名单兜底
        if (collectibleItems.Count == 0 && hasWhitelist)
        {
            foreach (var kv in whitelist.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (!Guid.TryParse(kv.Key, out var g)) continue;
                TryAddCollectible(g, kv.Value.Type, kv.Value.Name, kv.Value.Rarity, kv.Value.HeroId);
            }
        }

        var collectiblesDto = collectibleItems.Select(item => (object)new
        {
            id = item.ShortId,
            sourceId = item.SourceId,
            type = item.TypeWire,
            name = item.Name,
            rarity = item.RarityWire,
            isPurchasable = true,
            applicableHero = item.ApplicableHeroWire,
        }).ToList();

        short activeSeasonId = (short)Math.Clamp(TempoNetEndpoints.ActiveSeasonId, 1, short.MaxValue);
        DateTimeOffset seasonStart = new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
        DateTimeOffset seasonEnd = new(2035, 1, 1, 0, 0, 0, TimeSpan.Zero);

        var seasonsDto = new object[]
        {
            new
            {
                id = activeSeasonId,
                name = $"Season {activeSeasonId}",
                startsAt = seasonStart,
                endsAt = seasonEnd,
                rewards = Array.Empty<object>(),
                rankRewards = Array.Empty<object>(),
            },
        };

        var titlesDto = new object[]
        {
            new { id = (short)0, name = "" },
            new { id = (short)1, name = "Founder" },
        };

        // levels 为空数组 => ProgressionStore.Get(mode/screen) 恒为 null => HasUnlocked(mode/screen) 全返回 true！
        var progressionDto = new
        {
            pointsPerLevel = 100,
            rules = Array.Empty<object>(),
            levels = Array.Empty<object>(),
            runGemRules = Array.Empty<object>(),
        };

        var rankLadderDto = new
        {
            divisions = 5,
            pointsPerDivision = 5,
            rules = new object[]
            {
                new { rank = "bronze", resetsTo = "bronze", pointChanges = BuildDefaultRankPointChanges() },
                new { rank = "silver", resetsTo = "bronze", pointChanges = BuildDefaultRankPointChanges() },
                new { rank = "gold", resetsTo = "silver", pointChanges = BuildDefaultRankPointChanges() },
                new { rank = "diamond", resetsTo = "gold", pointChanges = BuildDefaultRankPointChanges() },
                new { rank = "legendary", resetsTo = "diamond", pointChanges = BuildDefaultRankPointChanges() },
            },
        };

        var atlasDto = new
        {
            categories = new object[]
            {
                new { category = "item", rule = new { type = "count", thresholds = new short[] { 1, 5, 10, 25, 50 }, category = "item" } },
                new { category = "skill", rule = new { type = "count", thresholds = new short[] { 1, 5, 10, 25, 50 }, category = "skill" } },
                new { category = "monster", rule = new { type = "count", thresholds = new short[] { 1, 5, 10, 25, 50 }, category = "monster" } },
                new { category = "encounter", rule = new { type = "count", thresholds = new short[] { 1, 5, 10, 25, 50 }, category = "encounter" } },
            },
        };

        return new SdkCatalogSnapshot
        {
            Achievements = PackCatalog("/achievements", Array.Empty<object>()),
            Announcements = PackCatalog("/announcements", Array.Empty<object>()),
            Atlas = PackCatalog("/atlas", atlasDto),
            Cards = PackCatalog("/cards", cardsList),
            Collectibles = PackCatalog("/collectibles", collectiblesDto),
            Offers = PackCatalog("/offers", Array.Empty<object>()),
            Progression = PackCatalog("/progression", progressionDto),
            RankLadder = PackCatalog("/rank-ladder", rankLadderDto),
            RewardCampaigns = PackCatalog("/reward-campaigns", Array.Empty<object>()),
            Seasons = PackCatalog("/seasons", seasonsDto),
            Titles = PackCatalog("/titles", titlesDto),
            CollectibleItems = collectibleItems,
            CollectibleByShortId = byShortId,
            CollectibleByNormGuid = byNormGuid,
            ActiveSeasonId = activeSeasonId,
        };
    }

    private static object[] BuildDefaultRankPointChanges() =>
    [
        new { victories = 4, points = 1 },
        new { victories = 7, points = 2 },
        new { victories = 10, points = 3 },
    ];

    private static CatalogEntryPayload PackCatalog(string href, object payload)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOpts);
        byte[] hash = SHA256.HashData(bytes);
        string etag = $"\"{Convert.ToHexString(hash, 0, 12).ToLowerInvariant()}\"";
        return new CatalogEntryPayload
        {
            Href = href,
            Bytes = bytes,
            ETag = etag,
        };
    }

    private static IResult ServeCatalogPayload(HttpContext ctx, CatalogEntryPayload entry)
    {
        ctx.Response.Headers.ETag = entry.ETag;
        ctx.Response.Headers.CacheControl = "public, max-age=300";
        if (BazaarStaticDataPipeline.IsIfNoneMatchSatisfied(ctx.Request.Headers.IfNoneMatch, entry.ETag))
        {
            return Results.StatusCode(StatusCodes.Status304NotModified);
        }
        return Results.Bytes(entry.Bytes, "application/json; charset=utf-8");
    }

    // ── 工具函数 ───────────────────────────────────────────────────────────────────────────

    private static AccountStore.Account? ResolveBearerAccount(HttpContext ctx, AccountStore accounts)
        => ResolveBearerAccount(ctx, accounts, out _);

    private static AccountStore.Account? ResolveBearerAccount(HttpContext ctx, AccountStore accounts, out string rawToken)
    {
        rawToken = string.Empty;
        string header = ctx.Request.Headers["Authorization"].ToString();
        if (string.IsNullOrWhiteSpace(header)) return null;
        string trimmed = header.Trim();
        rawToken = trimmed.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? trimmed["Bearer ".Length..].Trim()
            : trimmed;
        return accounts.FindByAccessToken(trimmed);
    }

    /// <summary>
    /// 维护 POST /runs 预先下发给客户端的 SDK RunId 与 GameServerEndpoints 实际开局 RunId（run_xxx）的稳定映射：
    /// 确保 21.1 NetworkManager.RenewRunSessionAsync() 先经 POST /sessions 刷新 Player.CurrentRun 时，
    /// currentRun.Id 与客户端持有的 _runId 严格一致，绝不误判 RunSessionFinished 踢回主菜单。
    /// </summary>
    private static string? ResolveExposedRunId(AccountV2RuntimeState st, string? actualRunId)
    {
        lock (st.Sync)
        {
            if (string.IsNullOrWhiteSpace(actualRunId))
            {
                if (!string.IsNullOrWhiteSpace(st.BoundActualRunId))
                {
                    st.BoundActualRunId = null;
                    st.BoundSdkRunId = null;
                    st.PendingRunId = null;
                }
                return null;
            }

            if (string.Equals(st.BoundActualRunId, actualRunId, StringComparison.Ordinal))
            {
                return !string.IsNullOrWhiteSpace(st.BoundSdkRunId) ? st.BoundSdkRunId : actualRunId;
            }

            if (!string.IsNullOrWhiteSpace(st.PendingRunId) && string.IsNullOrWhiteSpace(st.BoundActualRunId))
            {
                st.BoundActualRunId = actualRunId;
                st.BoundSdkRunId = st.PendingRunId;
                return st.BoundSdkRunId;
            }

            st.BoundActualRunId = null;
            st.BoundSdkRunId = null;
            st.PendingRunId = null;
            return actualRunId;
        }
    }

    private static (string AccessToken, int ExpiresInSeconds) ResolveOrRefreshRunAccessToken(
        HttpContext ctx,
        AccountStore.Account acc,
        AccountStore accounts,
        string rawBearerToken)
    {
        int remainingSec = (int)(acc.AccessExpiresAt - DateTime.UtcNow).TotalSeconds;
        if (!string.IsNullOrWhiteSpace(rawBearerToken) && remainingSec >= 300)
        {
            return (rawBearerToken, remainingSec);
        }

        string deviceId = NormalizeDeviceId(ctx.Request.Headers["X-Device-Id"].ToString());
        var issued = accounts.IssuePersistentTokens(acc, clientKind: "game", deviceId: deviceId);
        int ttl = Math.Max(300, (int)(issued.AccessExpiresAt - DateTime.UtcNow).TotalSeconds);
        return (issued.AccessToken, ttl > 0 ? ttl : DefaultAccessTokenTtlSeconds);
    }

    private static string? ResolveExistingActiveRunId(AccountStore.Account acc, SessionStore sessions, Persistence db)
    {
        var mem = sessions.GetByAccount(acc.AccountId.ToString("N"));
        if (mem != null)
        {
            var handle = SessionRegistry.Get(mem.Sid);
            if (handle != null && !handle.Run.PublicSummary.IsTerminal)
            {
                return handle.Run.PublicSummary.RunId;
            }
        }
        var row = db.LoadLatestActiveRun(acc.AccountId);
        return row?.RunId;
    }

    private static string? ExtractUsernameFromHeaders(HttpRequest req)
    {
        string utf8Header = req.Headers["X-Bazaar-Username-Utf8"].ToString();
        if (!string.IsNullOrWhiteSpace(utf8Header))
        {
            try
            {
                string decoded = Uri.UnescapeDataString(utf8Header.Trim());
                if (!string.IsNullOrWhiteSpace(decoded)) return decoded;
            }
            catch { }
        }
        string rawHeader = req.Headers["X-Username"].ToString();
        if (!string.IsNullOrWhiteSpace(rawHeader))
        {
            try
            {
                string decoded = Uri.UnescapeDataString(rawHeader.Trim());
                if (!string.IsNullOrWhiteSpace(decoded)) return decoded;
            }
            catch
            {
                return rawHeader.Trim();
            }
        }
        return null;
    }

    private static bool TryExtractEmbeddedUsernameFromTicket(string? ticket, out string username)
    {
        username = string.Empty;
        if (string.IsNullOrWhiteSpace(ticket)) return false;
        const string prefix = "bazaar-user:";
        if (!ticket.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            string decoded = Uri.UnescapeDataString(ticket[prefix.Length..].Trim());
            if (!string.IsNullOrWhiteSpace(decoded))
            {
                username = decoded;
                return true;
            }
        }
        catch { }
        return false;
    }

    private static string NormalizeDeviceId(string? raw)
    {
        if (!string.IsNullOrWhiteSpace(raw) && Guid.TryParse(raw.Trim(), out var g))
            return g.ToString("N");
        return Guid.NewGuid().ToString("N");
    }

    private static long ComputeStablePositiveInt64(Guid guid)
    {
        byte[] bytes = guid.ToByteArray();
        ulong v = BitConverter.ToUInt64(bytes, 0) & 0x7FFF_FFFF_FFFF_FFFFUL;
        return v == 0 ? 1L : (long)v;
    }

    private static string ComputeStableSteamSubject(string username)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes("bazaar-steam:" + (username ?? "Player")));
        ulong offset = BitConverter.ToUInt64(hash, 0) & 0x0000_0000_FFFF_FFFFUL;
        return (76561198000000000UL + offset).ToString();
    }

    private static string NormalizeHeroWire(string? raw)
    {
        return (raw ?? "").Trim().ToLowerInvariant() switch
        {
            "vanessa" => "vanessa",
            "pygmalien" => "pygmalien",
            "dooley" => "dooley",
            "mak" => "mak",
            "stelle" => "stelle",
            "jules" => "jules",
            "karnok" => "karnok",
            "the_dragons" or "thedragons" or "hero8" => "the_dragons",
            _ => "vanessa",
        };
    }

    private static string? TryParseHeroWireNullable(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return raw.Trim().ToLowerInvariant() switch
        {
            "vanessa" => "vanessa",
            "pygmalien" => "pygmalien",
            "dooley" => "dooley",
            "mak" => "mak",
            "stelle" => "stelle",
            "jules" => "jules",
            "karnok" => "karnok",
            "the_dragons" or "thedragons" or "hero8" => "the_dragons",
            _ => null,
        };
    }

    private static string SdkHeroWireToClientHeroName(string? heroWire)
    {
        return (heroWire ?? "").Trim().ToLowerInvariant() switch
        {
            "vanessa" => "Vanessa",
            "pygmalien" => "Pygmalien",
            "dooley" => "Dooley",
            "mak" => "Mak",
            "stelle" => "Stelle",
            "jules" => "Jules",
            "karnok" => "Karnok",
            "the_dragons" or "thedragons" or "hero8" => "Hero8",
            _ => "Vanessa",
        };
    }

    private static string ClientHeroToSdkHeroWire(EHero hero)
    {
        return hero switch
        {
            EHero.Vanessa => "vanessa",
            EHero.Pygmalien => "pygmalien",
            EHero.Dooley => "dooley",
            EHero.Mak => "mak",
            EHero.Stelle => "stelle",
            EHero.Jules => "jules",
            EHero.Karnok => "karnok",
            EHero.Hero8 => "the_dragons",
            _ => "vanessa",
        };
    }

    private static string NormalizeRunModeWire(string? raw)
    {
        return (raw ?? "").Trim().ToLowerInvariant() switch
        {
            "ranked" => "ranked",
            "solo" => "solo",
            "tournament" => "tournament",
            _ => "unranked",
        };
    }

    private static string PlayModeToSdkRunModeWire(EPlayMode mode)
    {
        return mode switch
        {
            EPlayMode.Ranked => "ranked",
            EPlayMode.Tournament => "tournament",
            _ => "unranked",
        };
    }

    private static string MapCardTypeToWire(string? rawType)
    {
        return (rawType ?? "").Trim().ToLowerInvariant() switch
        {
            "item" => "item",
            "skill" => "skill",
            "combatencounter" or "combat_encounter" => "combat_encounter",
            "encounterstep" or "encounter_step" => "encounter_step",
            "eventencounter" or "event_encounter" => "event_encounter",
            "pedestalencounter" or "pedestal_encounter" => "pedestal_encounter",
            "socketeffect" or "socket_effect" => "socket_effect",
            "playereffect" or "player_effect" => "player_effect",
            _ => "item",
        };
    }

    private static string? MapCollectibleTypeToWire(string? rawType)
    {
        return (rawType ?? "").Trim().ToLowerInvariant() switch
        {
            "album" or "albums" => "album",
            "bank" or "banks" => "bank",
            "board" or "boards" => "board",
            "card_back" or "cardback" or "cardbacks" => "card_back",
            "card_skin" or "cardskin" or "cardskins" => "card_skin",
            "carpet" or "carpets" => "carpet",
            "hero_skin" or "heroskin" or "heroskins" => "hero_skin",
            "stash" or "stashes" => "stash",
            _ => null,
        };
    }

    private static string NormalizeRarityWire(string? rawRarity)
    {
        return (rawRarity ?? "").Trim().ToLowerInvariant() switch
        {
            "silver" => "silver",
            "gold" => "gold",
            "diamond" => "diamond",
            "legendary" => "legendary",
            _ => "bronze",
        };
    }

    private sealed class WhitelistRecord
    {
        public string Id { get; set; } = "";
        public string Type { get; set; } = "";
        public string Name { get; set; } = "";
        public string Rarity { get; set; } = "";
        public string HeroId { get; set; } = "";
    }

    private static Dictionary<string, WhitelistRecord> TryLoadCollectibleWhitelist()
    {
        var map = new Dictionary<string, WhitelistRecord>(StringComparer.OrdinalIgnoreCase);
        var candidates = new List<string>();
        string? envData = Environment.GetEnvironmentVariable("BAZAAR_DATA");
        if (!string.IsNullOrWhiteSpace(envData))
            candidates.Add(Path.Combine(envData, "valid_collectible_ids.json"));
        candidates.Add(Path.Combine(AppContext.BaseDirectory, "data", "valid_collectible_ids.json"));
        candidates.Add(Path.Combine(AppContext.BaseDirectory, "..", "data", "valid_collectible_ids.json"));
        candidates.Add(Path.Combine(Environment.CurrentDirectory, "data", "valid_collectible_ids.json"));
        candidates.Add(Path.Combine(Environment.CurrentDirectory, "dist", "data", "valid_collectible_ids.json"));
        foreach (string start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
        {
            var dir = new DirectoryInfo(start);
            for (int depth = 0; depth < 7 && dir != null; depth++)
            {
                candidates.Add(Path.Combine(dir.FullName, "dist", "data", "valid_collectible_ids.json"));
                candidates.Add(Path.Combine(dir.FullName, "data", "valid_collectible_ids.json"));
                dir = dir.Parent;
            }
        }

        string? found = null;
        foreach (string path in candidates)
        {
            try
            {
                string full = Path.GetFullPath(path);
                if (File.Exists(full)) { found = full; break; }
            }
            catch { }
        }
        if (found == null) return map;

        try
        {
            var list = JsonSerializer.Deserialize<List<WhitelistRecord>>(
                File.ReadAllText(found),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (list != null)
            {
                foreach (var item in list)
                {
                    if (item != null && Guid.TryParse(item.Id, out var g))
                        map[g.ToString("N")] = item;
                }
            }
        }
        catch { }
        return map;
    }

    private static async Task<string> ReadBoundedBodyAsync(HttpContext ctx, int maxBytes)
    {
        using var ms = new MemoryStream();
        byte[] buf = new byte[4096];
        int total = 0;
        while (true)
        {
            int read = await ctx.Request.Body.ReadAsync(buf, 0, Math.Min(buf.Length, maxBytes - total), ctx.RequestAborted);
            if (read <= 0) break;
            ms.Write(buf, 0, read);
            total += read;
            if (total >= maxBytes) break;
        }
        return total == 0 ? string.Empty : Encoding.UTF8.GetString(ms.ToArray());
    }

    private static void TryParseJsonObject(string raw, Action<JsonElement> onObject)
    {
        if (string.IsNullOrWhiteSpace(raw)) return;
        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
                onObject(doc.RootElement);
        }
        catch { }
    }

    private static string? GetString(JsonElement obj, string propName)
    {
        if (obj.TryGetProperty(propName, out var el) && el.ValueKind == JsonValueKind.String)
            return el.GetString();
        return null;
    }
}
