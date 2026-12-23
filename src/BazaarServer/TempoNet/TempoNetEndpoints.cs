using System.Collections.Concurrent;
using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BazaarCore.Data;
using BazaarCore.Models;
using BazaarGameShared.Domain.Core.Types;
using BazaarGameShared.Domain.Runs;
using BazaarGameShared.TempoNet.Enums;
using BazaarServer.Accounts;
using BazaarServer.Endpoints;
using BazaarServer.Game;
using BazaarServer.Storage;
using BazaarServer.Tournament;

namespace BazaarServer.TempoNet;

public static class TempoNetEndpoints
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = null,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.Never,
    };

    /// <summary>官方公示宝箱稀有度掉率权重（Bronze 55% / Silver 25% / Gold 13% / Diamond 5% / Legendary 2%）。</summary>
    public static readonly (string Rarity, int Weight)[] OfficialChestRarityWeights =
    [
        ("Bronze", 55),
        ("Silver", 25),
        ("Gold", 13),
        ("Diamond", 5),
        ("Legendary", 2),
    ];

    /// <summary>收藏者每日特惠单日默认展示槽位数。</summary>
    public const int DailySpecialSlotCount = 6;

    /// <summary>宝箱商店单箱基准宝石价格（非标准礼包数量按单价结算）。</summary>
    public const int ChestUnitGemCost = 100;

    /// <summary>宝箱商店单次购买数量上限（对齐客户端 PurchaseChestsView.MaxQuantityChests = 500）。</summary>
    public const int MaxChestStorePurchaseQuantity = 500;

    /// <summary>单次批量开箱请求数量上限（放宽至 200 以支持一键全开/大批量秒开，向后兼容官方 1/10 协议）。</summary>
    public const int MaxChestOpenBatchCount = 200;

    /// <summary>宝箱商店标准礼包价目表（1/5/10/25 箱阶梯折扣，对齐客户端 PurchaseChestsView）。</summary>
    public static readonly ChestBundleDto[] OfficialChestStoreBundles =
    [
        new ChestBundleDto { quantity = 1,  gemCost = 100,  discount = 0f },
        new ChestBundleDto { quantity = 5,  gemCost = 475,  discount = 0.05f },
        new ChestBundleDto { quantity = 10, gemCost = 900,  discount = 0.10f },
        new ChestBundleDto { quantity = 25, gemCost = 2000, discount = 0.20f },
    ];

    /// <summary>
    /// 赛季详情响应 DTO：完整兼容官方 SeasonResponse 全部 5 字段，并附带 GameData.db seasons 表的真实资产 ID。
    /// </summary>
    public sealed class SeasonDetailDto
    {
        public int id { get; set; }
        public string name { get; set; } = "";
        public string title { get; set; } = "";
        public DateTime start { get; set; }
        public int allowBundleChestAfterSeasonId { get; set; }
        public string version { get; set; } = "";
        public string textSeasonalAssetId { get; set; } = "";
        public string spriteSeasonalAssetId { get; set; } = "";
        public string chestSeasonalAssetId { get; set; } = "";
    }

    private static readonly ConcurrentDictionary<Guid, Queue<long>> ChestGrantRateMap = new();
    private static readonly ConditionalWeakTable<GameDataRepository, CollectibleCatalogSnapshot> CatalogByRepo = new();
    private static readonly Lazy<GameDataRepository?> FallbackRepoLazy = new(TryLoadFallbackRepository, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>P1-02：暴露已初始化的 ChallengeService 单例供 GameServerEndpoints/RunEngine 局内事件实时驱动。</summary>
    internal static ChallengeService? SharedChallengeService { get; private set; }

    /// <summary>P1-13：当前激活赛季 ID，供 RunEngine 完赛结算通行证 XP 时落盘。</summary>
    internal static int ActiveSeasonId { get; private set; } = 1;

    private static readonly string[] ReservedExtendedPrefixes =
    [
        "social/", "replays/", "leaderboards/", "sandbox/", "spectate/",
        "lobbies/", "daily-challenge/", "account/", "ping"
    ];

    public static void Map(WebApplication app)
    {
        var repo = app.Services.GetService<GameDataRepository>() ?? FallbackRepoLazy.Value;
        var persistence = app.Services.GetRequiredService<Persistence>();
        var accountStore = app.Services.GetService<AccountStore>();
        var challengeService = app.Services.GetService<ChallengeService>()
            ?? (repo != null ? new ChallengeService(persistence, repo, accountStore) : null);
        SharedChallengeService = challengeService;
        var configuration = app.Configuration;
        CollectibleCatalogSnapshot ResolveCatalog() => GetCollectibleCatalog(repo);
        int ResolveSeasonId() => ResolveCurrentSeasonId(repo, overrideSeasonId: null, configuration: configuration);
        ActiveSeasonId = ResolveSeasonId();
        // ── 时间 ─────────────────────────────────────────────────────────────
        // 客户端把响应体当裸字符串喂给 DateTime.Parse()，这里必须返回纯文本 ISO-8601。
        app.MapGet("/api/time", () =>
            Results.Text(DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ")));

        // ── 登录（无 Steam 版：支持 Steam 票据、用户名 + 可选口令/设备密钥与多端并存）──
        app.MapPost("/api/auth/login/silent", async (HttpContext ctx, AccountStore accounts, ILogger<Program> log) =>
        {
            string raw = await ReadBoundedBodyAsync(ctx, 16 * 1024);
            string ticket = ExtractTicket(raw);
            string clientKind = ExtractStringProperty(raw, "clientKind", "client_kind")
                ?? ctx.Request.Headers["X-Client-Kind"].ToString();
            string deviceId = ExtractStringProperty(raw, "deviceId", "device_id")
                ?? ctx.Request.Headers["X-Device-Id"].ToString();
            string? secret = ExtractStringProperty(raw, "password", "Password", "passphrase", "deviceSecret", "secret");

            AccountStore.Account acc;
            AccountStore.IssuedTokenPair? issued = null;
            if (!string.IsNullOrEmpty(ticket))
            {
                acc = accounts.GetOrCreateBySteamTicket(ticket, clientKind, deviceId);
                log.LogInformation("login/silent: steam ticket -> {user}", acc.Username);
            }
            else
            {
                string name = ctx.Request.Headers["uid"].ToString();
                if (string.IsNullOrWhiteSpace(name)) name = ExtractName(raw) ?? "";
                string? email = ExtractStringProperty(raw, "email", "Email");
                bool isEmailOrMobileHash = !string.IsNullOrWhiteSpace(email) || AccountStore.IsSha256Hex(secret);
                var login = accounts.LoginByNameWithSecret(name, secret, clientKind, deviceId, allowAutoBindSecret: !isEmailOrMobileHash, boundEmail: email);
                if (!login.Ok || login.Account == null)
                    return Results.Json(new { error = login.ErrorZh ?? "登录失败，请检查用户名或口令。", code = "LOGIN_FAILED" }, Json, statusCode: 401);
                acc = login.Account;
                issued = login.Tokens;
                log.LogInformation("login/silent: name '{name}' -> {user}", name, acc.Username);
            }

            return Results.Json(new LoginResponseDto
            {
                AccessToken = issued?.AccessToken ?? acc.AccessToken,
                RefreshToken = issued?.RefreshToken ?? acc.RefreshToken,
                AlternateRefreshToken = issued?.RefreshToken ?? acc.RefreshToken,
                AccessTokenExpiresAt = issued?.AccessExpiresAt ?? acc.AccessExpiresAt,
                CurrentTime = DateTime.UtcNow,
            }, Json);
        });

        // ── 直接按名字/邮箱登录（PC 启动器与移动端双兼容，多端并发不互踢）────────
        app.MapPost("/api/auth/login/user", async (HttpContext ctx, AccountStore accounts, ILogger<Program> log) =>
        {
            string raw = await ReadBoundedBodyAsync(ctx, 16 * 1024);
            string name = ExtractName(raw) ?? "";
            if (string.IsNullOrWhiteSpace(name)) name = ctx.Request.Headers["uid"].ToString();
            string? email = ExtractStringProperty(raw, "email", "Email");
            string clientKind = ExtractStringProperty(raw, "clientKind", "client_kind")
                ?? ctx.Request.Headers["X-Client-Kind"].ToString();
            string deviceId = ExtractStringProperty(raw, "deviceId", "device_id")
                ?? ctx.Request.Headers["X-Device-Id"].ToString();
            string? secret = ExtractStringProperty(raw, "password", "Password", "passphrase", "deviceSecret", "secret");
            bool isEmailOrMobileHash = !string.IsNullOrWhiteSpace(email) || AccountStore.IsSha256Hex(secret);

            var login = accounts.LoginByNameWithSecret(name, secret, clientKind, deviceId, allowAutoBindSecret: !isEmailOrMobileHash, boundEmail: email);
            if (!login.Ok || login.Account == null || login.Tokens == null)
                return Results.Json(new { error = login.ErrorZh ?? "账号登录失败。", code = "LOGIN_FAILED", errorCode = "TN-20013" }, Json, statusCode: 401);

            log.LogInformation("login/user: '{name}' -> {user} ({kind})", name, login.Account.Username, login.Tokens.ClientKind);
            return Results.Json(new LoginResponseDto
            {
                AccessToken = login.Tokens.AccessToken,
                RefreshToken = login.Tokens.RefreshToken,
                AlternateRefreshToken = login.Tokens.RefreshToken,
                AccessTokenExpiresAt = login.Tokens.AccessExpiresAt,
                CurrentTime = DateTime.UtcNow,
            }, Json);
        });

        // ── 注册（名字可用性检查 + 注册即登录，兼容移动端邮箱/SHA-256 口令）──────
        app.MapPost("/api/auth/register", async (HttpContext ctx, AccountStore accounts) =>
        {
            string raw = await ReadBoundedBodyAsync(ctx, 16 * 1024);
            string name = ExtractName(raw) ?? "";
            string? email = ExtractStringProperty(raw, "email", "Email");
            string clientKind = ExtractStringProperty(raw, "clientKind", "client_kind")
                ?? ctx.Request.Headers["X-Client-Kind"].ToString();
            string deviceId = ExtractStringProperty(raw, "deviceId", "device_id")
                ?? ctx.Request.Headers["X-Device-Id"].ToString();
            string? secret = ExtractStringProperty(raw, "password", "Password", "passphrase", "deviceSecret", "secret");
            bool isEmailOrMobileHash = !string.IsNullOrWhiteSpace(email) || AccountStore.IsSha256Hex(secret);
            // P0-6：新注册建号分支即使通过邮箱/移动端 SHA-256 注册也必须正常落盘口令哈希，仅对已存在无密旧账号保留静默绑密保护
            string lookupIdentity = !string.IsNullOrWhiteSpace(name) ? name : (email ?? "");
            bool isNewRegistration = accounts.FindByUsername(lookupIdentity) == null
                && (string.IsNullOrWhiteSpace(email) || accounts.FindByUsername(email) == null);

            var login = accounts.LoginByNameWithSecret(
                name,
                secret,
                clientKind,
                deviceId,
                allowAutoBindSecret: isNewRegistration || !isEmailOrMobileHash,
                boundEmail: email);
            if (!login.Ok || login.Account == null || login.Tokens == null)
                return Results.Json(new { error = login.ErrorZh ?? "注册失败。", code = "REGISTER_FAILED" }, Json, statusCode: 401);

            return Results.Json(new LoginResponseDto
            {
                AccessToken = login.Tokens.AccessToken,
                RefreshToken = login.Tokens.RefreshToken,
                AlternateRefreshToken = login.Tokens.RefreshToken,
                AccessTokenExpiresAt = login.Tokens.AccessExpiresAt,
                CurrentTime = DateTime.UtcNow,
            }, Json);
        });

        // ── 移动端外部平台登录与绑定（Google Play Games / Game Center）──────────
        app.MapPost("/api/auth/external", async (HttpContext ctx, AccountStore accounts, ILogger<Program> log) =>
        {
            string raw = await ReadBoundedBodyAsync(ctx, 16 * 1024);
            string? deviceId = ExtractStringProperty(raw, "deviceId", "DeviceId", "device_id")
                ?? ctx.Request.Headers["X-Device-Id"].ToString();
            string? username = ExtractStringProperty(raw, "username", "Username", "userName", "UserName");

            if (IsMobileDeviceAutoLoginEnabled() &&
                (!string.IsNullOrWhiteSpace(username) || !string.IsNullOrWhiteSpace(deviceId)))
            {
                string resolvedName = !string.IsNullOrWhiteSpace(username)
                    ? username!
                    : "mobile_" + AccountStore.Fingerprint(deviceId!)[..8];
                // 统一走 LoginByNameWithSecret（不自动绑口令），既只签发单次令牌避免占用双倍配额，又杜绝绕过已设口令保护账号
                var login = accounts.LoginByNameWithSecret(
                    resolvedName,
                    secret: null,
                    clientKind: "game",
                    deviceId: deviceId ?? "",
                    allowAutoBindSecret: false);
                if (!login.Ok || login.Account == null || login.Tokens == null)
                {
                    return Results.Json(new
                    {
                        errorCode = "TN-20013",
                        code = "LOGIN_FAILED",
                        message = "Protected account requires Tempo password login.",
                        error = login.ErrorZh ?? "该账号已开启口令保护，请使用账号密码登录。",
                    }, Json, statusCode: StatusCodes.Status401Unauthorized);
                }
                var acc = login.Account;
                var pair = login.Tokens;
                log.LogInformation("auth/external: auto-login -> {user} (device={dev})", acc.Username, deviceId);
                return Results.Json(new LoginResponseDto
                {
                    AccessToken = pair.AccessToken,
                    RefreshToken = pair.RefreshToken,
                    AlternateRefreshToken = pair.RefreshToken,
                    AccessTokenExpiresAt = pair.AccessExpiresAt,
                    CurrentTime = DateTime.UtcNow,
                }, Json);
            }

            return Results.Json(new
            {
                errorCode = "TN-20013",
                code = "TN-20013",
                message = "No external account linked. Please sign in with Tempo email.",
                error = "未绑定外部平台账号，请使用邮箱/账号登录。",
            }, Json, statusCode: StatusCodes.Status404NotFound);
        });

        app.MapPost("/api/auth/external/link", (HttpContext ctx, AccountStore accounts) =>
        {
            var auth = AccountAuthResolver.Resolve(ctx, accounts, requireAuth: false);
            if (auth.IsAuthenticated)
            {
                return Results.Json(new { ok = true }, Json);
            }
            return Results.Json(new
            {
                errorCode = "TN-20013",
                code = "TN-20013",
                message = "Please sign in with Tempo account first.",
                error = "请先登录后再绑定外部账号。",
            }, Json, statusCode: StatusCodes.Status404NotFound);
        });

        // ── 设置/修改账号登录口令（需已认证身份）─────────────────────────────
        app.MapPost("/api/auth/password", async (HttpContext ctx, AccountStore accounts) =>
        {
            var auth = AccountAuthResolver.Resolve(ctx, accounts, requireAuth: true);
            if (!auth.IsAuthenticated) return AccountAuthResolver.ErrorResult(auth, Json);

            string raw = await ReadBoundedBodyAsync(ctx, 8 * 1024);
            string? currentSecret = ExtractStringProperty(raw, "currentPassword", "oldPassword", "currentSecret");
            string? newSecret = ExtractStringProperty(raw, "newPassword", "password", "Password", "passphrase", "newSecret");
            if (string.IsNullOrWhiteSpace(newSecret))
                return Results.Json(new { error = "请提供新的账号口令。", code = "INVALID_PASSWORD" }, Json, statusCode: 400);

            var (ok, err) = accounts.SetOrUpdateSecret(
                auth.Account!,
                currentSecret,
                newSecret,
                keepCurrentAccessToken: ctx.Request.Headers["Authorization"].ToString());
            if (!ok)
                return Results.Json(new { error = err ?? "口令设置失败。", code = "PASSWORD_UPDATE_FAILED" }, Json, statusCode: 400);

            return Results.Json(new { ok = true, message = "账号口令保护已更新。" }, Json);
        });

        // ── 登出并吊销当前 AccessToken 及可选 RefreshToken ────────────────────
        app.MapPost("/api/auth/logout", async (HttpContext ctx, AccountStore accounts) =>
        {
            string token = ctx.Request.Headers["Authorization"].ToString();
            var authedAcc = accounts.FindByAccessToken(token);
            accounts.RevokeToken(token);

            string raw = await ReadBoundedBodyAsync(ctx, 4 * 1024);
            string? refreshToken = ExtractStringProperty(
                raw,
                "refreshToken",
                "RefreshToken",
                "refresh_token",
                "alternateRefreshToken",
                "AlternateRefreshToken");
            if (!string.IsNullOrWhiteSpace(refreshToken))
                accounts.RevokeToken(refreshToken);

            string headerRefresh = ctx.Request.Headers["X-Refresh-Token"].ToString();
            if (!string.IsNullOrWhiteSpace(headerRefresh))
                accounts.RevokeToken(headerRefresh);

            if (authedAcc != null && !string.IsNullOrWhiteSpace(raw))
            {
                try
                {
                    using var doc = JsonDocument.Parse(raw);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var prop in doc.RootElement.EnumerateObject())
                        {
                            if (prop.Name.Equals("revokeAll", StringComparison.OrdinalIgnoreCase) &&
                                prop.Value.ValueKind == JsonValueKind.True)
                            {
                                accounts.RevokeAllTokensForAccount(authedAcc.AccountId);
                                break;
                            }
                        }
                    }
                }
                catch { }
            }

            return Results.Json(new { ok = true, message = "当前会话已退出登录。" }, Json);
        });

        app.MapGet("/api/accounts/check-username", (HttpContext ctx, AccountStore accounts) =>
        {
            string name = ctx.Request.Query["username"].ToString();
            var existing = accounts.FindByUsername(name);
            return Results.Json(new
            {
                available = existing == null,
                username = name,
                hasPassword = existing?.HasSecretProtection ?? false,
            }, Json);
        });

        app.MapPost("/api/accounts/check-username", async (HttpContext ctx, AccountStore accounts) =>
        {
            string raw = await ReadBoundedBodyAsync(ctx, 4 * 1024);
            string? name = ExtractStringProperty(raw, "Username", "username", "UserName", "userName", "name", "Name");
            if (string.IsNullOrWhiteSpace(name))
            {
                return Results.Json(new
                {
                    available = false,
                    errorCode = "TN-20001",
                    code = "INVALID_USERNAME",
                    error = "用户名不能为空。",
                }, Json, statusCode: StatusCodes.Status400BadRequest);
            }

            string clean = AccountStore.NormalizeName(name);
            var existing = accounts.FindByUsername(clean);
            if (existing != null && existing.HasSecretProtection)
            {
                return Results.Json(new
                {
                    available = false,
                    username = clean,
                    hasPassword = true,
                    errorCode = "TN-20002",
                    code = "USERNAME_TAKEN",
                    error = "该用户名已被口令保护，请直接登录或更换用户名。",
                }, Json, statusCode: StatusCodes.Status400BadRequest);
            }

            return Results.Json(new
            {
                available = true,
                username = clean,
                hasPassword = false,
            }, Json);
        });

        // ── 令牌刷新（支持 Body 或 Authorization Header，真正轮换新令牌并落盘）──
        app.MapPost("/api/auth/refreshtokens", async (HttpContext ctx, AccountStore accounts) =>
        {
            string raw = await ReadBoundedBodyAsync(ctx, 8 * 1024);
            string? tokenFromBody = ExtractStringProperty(raw, "refreshToken", "RefreshToken", "token", "Token");
            string token = !string.IsNullOrWhiteSpace(tokenFromBody)
                ? tokenFromBody
                : ctx.Request.Headers["Authorization"].ToString();
            string clientKind = ExtractStringProperty(raw, "clientKind", "client_kind")
                ?? ctx.Request.Headers["X-Client-Kind"].ToString();
            string deviceId = ExtractStringProperty(raw, "deviceId", "device_id")
                ?? ctx.Request.Headers["X-Device-Id"].ToString();

            var refreshed = accounts.TryRefreshTokens(token, clientKind, deviceId);
            if (!refreshed.Ok || refreshed.Tokens == null)
            {
                return Results.Json(new { error = refreshed.ErrorZh ?? "刷新令牌无效或已过期。", code = "INVALID_TOKEN" }, Json, statusCode: 401);
            }

            return Results.Json(new RefreshTokenResponseDto
            {
                AccessToken = refreshed.Tokens.AccessToken,
                RefreshToken = refreshed.Tokens.RefreshToken,
                AccessTokenExpiresAt = refreshed.Tokens.AccessExpiresAt,
                CurrentTime = DateTime.UtcNow,
            }, Json);
        });

        app.MapPost("/api/auth/playerprofile", () => Results.Json(new { ok = true }, Json));

        // ── Bootstrap ────────────────────────────────────────────────────────
        app.MapGet("/api/Bootstrap/app", (HttpContext ctx, AccountStore accounts, SessionStore sessions, Persistence db, ILogger<Program> log) =>
        {
            if (!TryResolveForRead(ctx, accounts, out var acc, out var err)) return err!;
            log.LogInformation("Bootstrap/app (GET) for {user}", acc!.Username);
            return Results.Json(BuildBootstrap(acc, sessions, db, accounts, repo, challengeService, ResolveCatalog(), ResolveSeasonId()), Json);
        });
        app.MapPost("/api/Bootstrap/app", (HttpContext ctx, AccountStore accounts, SessionStore sessions, Persistence db, ILogger<Program> log) =>
        {
            if (!TryResolveForRead(ctx, accounts, out var acc, out var err)) return err!;
            log.LogInformation("Bootstrap/app (POST) for {user}", acc!.Username);
            return Results.Json(BuildBootstrap(acc, sessions, db, accounts, repo, challengeService, ResolveCatalog(), ResolveSeasonId()), Json);
        });

        app.MapGet("/api/Bootstrap/post-run", (HttpContext ctx, AccountStore accounts, SessionStore sessions, Persistence db) =>
        {
            if (!TryResolveForRead(ctx, accounts, out var acc, out var err)) return err!;
            return Results.Json(BuildPostRunBootstrap(acc!, sessions, db, accounts, repo, challengeService, ResolveSeasonId()), Json);
        });
        app.MapPost("/api/Bootstrap/post-run", (HttpContext ctx, AccountStore accounts, SessionStore sessions, Persistence db) =>
        {
            if (!TryResolveForRead(ctx, accounts, out var acc, out var err)) return err!;
            return Results.Json(BuildPostRunBootstrap(acc!, sessions, db, accounts, repo, challengeService, ResolveSeasonId()), Json);
        });

        // ── 账号 ─────────────────────────────────────────────────────────────
        app.MapGet("/api/Accounts/me/summary", (HttpContext ctx, AccountStore accounts) =>
        {
            if (!TryResolveForRead(ctx, accounts, out var acc, out var err)) return err!;
            return Results.Json(BuildAccountSummary(acc!, accounts, ResolveCatalog()), Json);
        });

        app.MapGet("/api/Accounts/feature-access", (HttpContext ctx, AccountStore accounts) =>
        {
            if (!TryResolveForRead(ctx, accounts, out var acc, out var err)) return err!;
            return Results.Json(AllAccess(acc!), Json);
        });
        app.MapGet("/api/accounts/me/email-verification-status", () => Results.Json(true, Json));
        app.MapPost("/api/accounts/me/credentials", (HttpContext ctx, AccountStore accounts) =>
        {
            var auth = AccountAuthResolver.Resolve(ctx, accounts, requireAuth: true);
            if (!auth.IsAuthenticated) return AccountAuthResolver.ErrorResult(auth, Json);
            return Results.Json(new { ok = true }, Json);
        });
        app.MapGet("/api/accounts/me/deletion-status", () =>
            Results.Json(new { isPendingDeletion = false }, Json));
        app.MapGet("/api/purchase/mobile/hero-unlock", () => Results.Json(new
        {
            ProductId = "",
            HasAllHeroes = true,
            OwnedHeroIds = PlayableHeroes.Select(h => h.Id).ToArray(),
            Enabled = false,
        }, Json));
        app.MapPost("/api/purchase/mobile/hero-unlock", () => Results.Json(new
        {
            ProductId = "",
            HasAllHeroes = true,
            OwnedHeroIds = PlayableHeroes.Select(h => h.Id).ToArray(),
            Enabled = false,
        }, Json));
        app.MapGet("/api/purchase/mobile/gems", () => Results.Json(Array.Empty<object>(), Json));

        // ── 档案 / 排名 / 钱包 ───────────────────────────────────────────────
        app.MapGet("/api/PlayerProfiles/me", (HttpContext ctx, AccountStore accounts, SessionStore sessions, Persistence db) =>
        {
            if (!TryResolveForRead(ctx, accounts, out var acc, out var err)) return err!;
            int curSeasonId = ResolveSeasonId();
            return Results.Json(new PlayerProfileDto
            {
                AccountId = acc!.AccountId,
                Username = acc.Username,
                TitlePrefix = "",
                TitleSuffix = "",
                SeasonRank = BuildRankDto(acc, accounts, curSeasonId),
                ActiveRun = BuildActiveRunDto(acc, sessions, db),
            }, Json);
        });

        app.MapGet("/api/PlayerProfiles/me/career", (HttpContext ctx, AccountStore accounts) =>
        {
            if (!TryResolveForRead(ctx, accounts, out var acc, out var err)) return err!;
            int curSeasonId = ResolveSeasonId();
            return Results.Json(new PlayerProfileCareerDto
            {
                AccountId = acc!.AccountId,
                HasCompletedTutorial = true,
                SeasonRanks = BuildCareerSeasonRanks(acc, accounts, curSeasonId),
                Heroes = BuildCareerHeroArray(acc, accounts),
            }, Json);
        });

        app.MapGet("/api/PlayerProfiles/{accountId:guid}/career", (Guid accountId, AccountStore accounts) =>
        {
            var acc = accounts.FindByAccountId(accountId.ToString("N"));
            if (acc == null)
            {
                return Results.Json(new
                {
                    accountId = accountId.ToString("D"),
                    heroes = Array.Empty<object>(),
                    seasonRanks = new Dictionary<string, object>(),
                }, Json);
            }
            int curSeasonId = ResolveSeasonId();
            return Results.Json(new
            {
                accountId = acc.AccountId.ToString("D"),
                heroes = BuildCareerHeroArray(acc, accounts),
                seasonRanks = BuildCareerSeasonRanks(acc, accounts, curSeasonId),
            }, Json);
        });

        app.MapGet("/api/PlayerProfiles/career", (HttpContext ctx, AccountStore accounts) =>
        {
            string queryName = ctx.Request.Query["userName"].ToString();
            AccountStore.Account? acc;
            if (!string.IsNullOrWhiteSpace(queryName))
            {
                acc = accounts.FindByUsername(queryName);
            }
            else
            {
                var auth = AccountAuthResolver.Resolve(ctx, accounts, requireAuth: false);
                if (auth.HasExplicitFailure) return AccountAuthResolver.ErrorResult(auth, Json);
                acc = auth.Account;
            }

            if (acc == null)
                return Results.Json(new { accountId = Guid.Empty.ToString("D"), heroes = Array.Empty<object>(), seasonRanks = new Dictionary<string, object>() }, Json);

            int curSeasonId = ResolveSeasonId();
            return Results.Json(new
            {
                accountId = acc.AccountId.ToString("D"),
                userName = acc.Username,
                runs = acc.RunsCompleted,
                victories = acc.Victories,
                defeats = acc.Defeats,
                bestDay = acc.BestDay,
                heroes = BuildCareerHeroArray(acc, accounts),
                seasonRanks = BuildCareerSeasonRanks(acc, accounts, curSeasonId),
            }, Json);
        });

        app.MapGet("/api/PlayerRanks/me", (HttpContext ctx, AccountStore accounts) =>
        {
            if (!TryResolveForRead(ctx, accounts, out var acc, out var err)) return err!;
            int seasonId = int.TryParse(ctx.Request.Query["seasonId"], out int qid) && qid > 0 ? qid : ResolveSeasonId();
            return Results.Json(BuildPlayerRankDto(acc!, accounts, seasonId), Json);
        });

        app.MapGet("/api/PlayerRanks", (HttpContext ctx, AccountStore accounts) =>
        {
            int seasonId = int.TryParse(ctx.Request.Query["seasonId"], out int qid) && qid > 0 ? qid : ResolveSeasonId();
            string queryName = ctx.Request.Query["userName"].ToString().Trim();
            AccountStore.Account? targetAcc = !string.IsNullOrWhiteSpace(queryName)
                ? accounts.FindByUsername(queryName)
                : null;
            if (targetAcc == null)
            {
                if (!TryResolveForRead(ctx, accounts, out var selfAcc, out var err)) return err!;
                targetAcc = selfAcc;
            }
            return Results.Json(BuildPlayerRankDto(targetAcc!, accounts, seasonId), Json);
        });

        app.MapGet("/api/Wallets/me", (HttpContext ctx, AccountStore accounts) =>
        {
            if (!TryResolveForRead(ctx, accounts, out var acc, out var err)) return err!;
            return Results.Json(BuildWallet(acc!, accounts), Json);
        });

        // ── 赛季（P1-06：由 GameDataRepository.SeasonsById 21 个赛季与当前赛季配置驱动）──
        app.MapGet("/api/Seasons", () => Results.Json(BuildAllSeasonDetails(repo), Json));
        app.MapGet("/api/Seasons/current", () => Results.Json(BuildSeasonDetail(ResolveSeasonId(), repo), Json));
        app.MapGet("/api/Seasons/{id:int}", (int id) =>
        {
            if (repo?.SeasonsById is { Count: > 0 } && !repo.SeasonsById.ContainsKey(id))
                return Results.Json(new { error = $"未找到赛季 {id}。", id }, Json, statusCode: 404);
            return Results.Json(BuildSeasonDetail(id, repo), Json);
        });
        app.MapGet("/api/SeasonTracks/{id:int}", (int id) => Results.Json(BuildSeasonTrack(id), Json));
        app.MapGet("/api/SeasonTrackProgressions/me", (HttpContext ctx, AccountStore accounts) =>
        {
            if (!TryResolveForRead(ctx, accounts, out var acc, out var err)) return err!;
            int seasonId = int.TryParse(ctx.Request.Query["seasonId"], out int qid) && qid > 0 ? qid : ResolveSeasonId();
            return Results.Json(BuildSeasonTrackProgressionDto(acc!, accounts, seasonId), Json);
        });
        // 注意（P2-2）：当前 BuildSeasonTrack 全部 50 档均为 EmptyReward()，以下 claimall / claim 两条 POST 路由仅作为客户端协议兼容的只读状态回显桩，
        // 不会修改账户已领档位或发放资产。后续若填充真实通行证奖励，务必在此处持久化已领档位并做幂等防重领校验，切勿直接复用无状态回显！
        app.MapPost("/api/app/seasontrackprogressions/claimall/{seasonId:int}", (int seasonId, HttpContext ctx, AccountStore accounts) =>
        {
            var auth = AccountAuthResolver.Resolve(ctx, accounts, requireAuth: true);
            if (!auth.IsAuthenticated) return AccountAuthResolver.ErrorResult(auth, Json);
            int resolvedSeasonId = seasonId > 0 ? seasonId : ResolveSeasonId();
            return Results.Json(BuildClaimAllSeasonRewardsResponse(auth.Account!, accounts, resolvedSeasonId), Json);
        });
        app.MapPost("/api/app/seasontrackprogressions/claim", async (HttpContext ctx, AccountStore accounts) =>
        {
            var auth = AccountAuthResolver.Resolve(ctx, accounts, requireAuth: true);
            if (!auth.IsAuthenticated) return AccountAuthResolver.ErrorResult(auth, Json);
            string raw = await ReadBoundedBodyAsync(ctx, 4 * 1024);
            int reqSeasonId = ExtractIntProperty(raw, 0, "seasonId", "SeasonId");
            int resolvedSeasonId = reqSeasonId > 0 ? reqSeasonId : ResolveSeasonId();
            return Results.Json(new StateDeltaResponseDto
            {
                Wallet = BuildWallet(auth.Account!, accounts),
                SeasonTrackProgression = BuildSeasonTrackProgressionDto(auth.Account!, accounts, resolvedSeasonId),
            }, Json);
        });
        app.MapGet("/api/SeasonRankRewards", () => Results.Json(Array.Empty<object>(), Json));

        // ── 挑战（P1-02：由 GameData.db challenges 80 条 + ChallengeService 持久化驱动全部 5 接口）──
        app.MapGet("/api/Challenges/me", (HttpContext ctx, AccountStore accounts) =>
        {
            if (!TryResolveForRead(ctx, accounts, out var acc, out var err)) return err!;
            return Results.Json(challengeService?.GetChallenges(acc!.AccountId) ?? new ChallengesDto(), Json);
        });
        app.MapPost("/api/Challenges/acknowledge/{id}", (string id, HttpContext ctx, AccountStore accounts) =>
        {
            var auth = AccountAuthResolver.Resolve(ctx, accounts, requireAuth: true);
            if (!auth.IsAuthenticated) return AccountAuthResolver.ErrorResult(auth, Json);
            if (!Guid.TryParse(id, out var challengeGuid) || challengeGuid == Guid.Empty)
                return Results.Json(new { error = "无效的挑战 ID。", id }, Json, statusCode: 400);
            if (challengeService == null)
                return Results.Json(new { ok = true }, Json);

            int curSeasonId = ResolveSeasonId();
            var res = challengeService.AcknowledgeChallenge(auth.Account!.AccountId, challengeGuid, curSeasonId);
            if (!res.Ok)
                return Results.Json(new { error = res.Error ?? "无法领取该挑战奖励。", challengeId = challengeGuid }, Json, statusCode: 400);

            return Results.Json(new
            {
                ok = true,
                acknowledged = true,
                challengeId = challengeGuid,
                xpGranted = res.XpGranted,
                seasonId = curSeasonId,
                seasonExperience = res.NewSeasonExperience,
            }, Json);
        });
        app.MapPost("/api/Challenges/daily/reroll", async (HttpContext ctx, AccountStore accounts) =>
        {
            var auth = AccountAuthResolver.Resolve(ctx, accounts, requireAuth: true);
            if (!auth.IsAuthenticated) return AccountAuthResolver.ErrorResult(auth, Json);
            string raw = await ReadBoundedBodyAsync(ctx, 4 * 1024);
            string? idStr = ExtractStringProperty(raw, "dailyChallengeId", "DailyChallengeId", "challengeId", "ChallengeId", "id", "Id");
            if (!Guid.TryParse(idStr, out var challengeGuid) || challengeGuid == Guid.Empty)
                return Results.Json(new { error = "请提供有效的 dailyChallengeId。" }, Json, statusCode: 400);
            if (challengeService == null)
                return Results.Json(new ChallengesDto(), Json);

            var res = challengeService.RerollDaily(auth.Account!.AccountId, challengeGuid);
            if (!res.Ok)
                return Results.Json(new { error = res.Error ?? "每日挑战重随失败。", challenges = res.Snapshot }, Json, statusCode: 400);

            return Results.Json(res.Snapshot, Json);
        });
        app.MapPost("/api/Challenges/weekly/reroll", async (HttpContext ctx, AccountStore accounts) =>
        {
            var auth = AccountAuthResolver.Resolve(ctx, accounts, requireAuth: true);
            if (!auth.IsAuthenticated) return AccountAuthResolver.ErrorResult(auth, Json);
            string raw = await ReadBoundedBodyAsync(ctx, 4 * 1024);
            string? idStr = ExtractStringProperty(raw, "weeklyChallengeId", "WeeklyChallengeId", "challengeId", "ChallengeId", "id", "Id");
            if (!Guid.TryParse(idStr, out var challengeGuid) || challengeGuid == Guid.Empty)
                return Results.Json(new { error = "请提供有效的 weeklyChallengeId。" }, Json, statusCode: 400);
            if (challengeService == null)
                return Results.Json(new ChallengesDto(), Json);

            var res = challengeService.RerollWeekly(auth.Account!.AccountId, challengeGuid);
            if (!res.Ok)
                return Results.Json(new { error = res.Error ?? "每周挑战重随失败。", challenges = res.Snapshot }, Json, statusCode: 400);

            return Results.Json(res.Snapshot, Json);
        });

        // ── 英雄（全部拥有）─────────────────────────────────────────────────
        app.MapGet("/api/Heroes/owned", () => Results.Json(AllHeroes(), Json));
        app.MapGet("/api/Heroes/listings", (HttpContext ctx, AccountStore accounts) =>
        {
            if (!TryResolveForRead(ctx, accounts, out var acc, out var err)) return err!;
            return Results.Json(BuildHeroListings(acc!), Json);
        });
        app.MapGet("/api/Heroes/purchase", () => Results.Json(new PurchaseHeroListingsDto(), Json));
        app.MapGet("/api/purchase/listings/Hero", () => Results.Json(new PurchaseHeroListingsDto(), Json));

        // ── 藏品 / 装备（写操作强制鉴权，防止伪造 X-Account-Id 篡改他人配装）──
        app.MapGet("/api/CollectionItems", (HttpContext ctx, AccountStore accounts) =>
        {
            if (!TryResolveForRead(ctx, accounts, out var acc, out var err)) return err!;
            return Results.Json(GetOwnedCollectionGuids(acc!, accounts, ResolveCatalog()), Json);
        });
        app.MapGet("/api/collectionitems/duplicate-rates", () => Results.Json(new Dictionary<string, int>
        {
            ["Bronze"] = 50,
            ["Silver"] = 50,
            ["Gold"] = 50,
            ["Diamond"] = 50,
            ["Legendary"] = 50,
        }, Json));

        app.MapGet("/api/Loadouts/me", (HttpContext ctx, AccountStore accounts) =>
        {
            if (!TryResolveForRead(ctx, accounts, out var acc, out var err)) return err!;
            return Results.Json(BuildHeroLoadoutsResponse(acc!, accounts, ResolveCatalog()), Json);
        });
        app.MapGet("/api/Loadouts/me/{heroId}", (string heroId, HttpContext ctx, AccountStore accounts) =>
        {
            if (!TryResolveForRead(ctx, accounts, out var acc, out var err)) return err!;
            var catalog = ResolveCatalog();
            var state = accounts.GetHeroLoadout(acc!, heroId);
            return Results.Json(ToHeroLoadoutDto(acc!, accounts, state, catalog), Json);
        });
        app.MapPost("/api/Loadouts/hero/{heroId}/equip/{collectibleId}", (string heroId, string collectibleId, HttpContext ctx, AccountStore accounts) =>
        {
            var auth = AccountAuthResolver.Resolve(ctx, accounts, requireAuth: true);
            if (!auth.IsAuthenticated) return AccountAuthResolver.ErrorResult(auth, Json);
            var catalog = ResolveCatalog();
            var entry = FindCollectible(collectibleId, catalog);
            if (entry == null || !entry.InClientWhitelist)
            {
                return Results.Json(new { error = "藏品不在客户端有效资产目录中。", collectibleId }, Json, statusCode: 404);
            }
            string canonicalType = CanonicalizeCollectibleSlotType(entry.Type);
            if (string.IsNullOrEmpty(canonicalType))
            {
                return Results.Json(new { error = "该藏品类型不支持装备到英雄配装槽位。", collectibleId, type = entry.Type }, Json, statusCode: 400);
            }
            if (canonicalType == "hero_skin" &&
                !string.IsNullOrWhiteSpace(entry.HeroId) &&
                !string.Equals(entry.HeroId.Trim(), (heroId ?? "").Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return Results.Json(
                    new { error = "英雄皮肤与目标英雄不匹配。", collectibleId, heroId, expectedHeroId = entry.HeroId },
                    Json,
                    statusCode: 400);
            }
            var state = accounts.EquipCollectible(auth.Account!, heroId, entry.Id, entry.Type);
            return Results.Json(ToHeroLoadoutDto(auth.Account!, accounts, state, catalog), Json);
        });
        app.MapPost("/api/Loadouts/hero/{heroId}/unequip/{collectibleId}", (string heroId, string collectibleId, HttpContext ctx, AccountStore accounts) =>
        {
            var auth = AccountAuthResolver.Resolve(ctx, accounts, requireAuth: true);
            if (!auth.IsAuthenticated) return AccountAuthResolver.ErrorResult(auth, Json);
            var catalog = ResolveCatalog();
            var state = accounts.UnequipCollectible(auth.Account!, heroId, collectibleId);
            return Results.Json(ToHeroLoadoutDto(auth.Account!, accounts, state, catalog), Json);
        });
        app.MapPost("/api/Loadouts/hero/{heroId}/equip-loadout", async (string heroId, HttpContext ctx, AccountStore accounts) =>
        {
            var auth = AccountAuthResolver.Resolve(ctx, accounts, requireAuth: true);
            if (!auth.IsAuthenticated) return AccountAuthResolver.ErrorResult(auth, Json);
            string raw = await ReadBoundedBodyAsync(ctx, 16 * 1024);
            EquipLoadoutRequestDto? req = null;
            if (!string.IsNullOrWhiteSpace(raw))
            {
                try { req = JsonSerializer.Deserialize<EquipLoadoutRequestDto>(raw, CaseInsensitiveJson); }
                catch { }
            }
            req ??= new EquipLoadoutRequestDto();
            var catalog = ResolveCatalog();
            var state = accounts.ApplyEquipLoadout(
                auth.Account!, heroId,
                SanitizeEquipLoadoutRequestSlot(req.boardId, "board", heroId, catalog),
                SanitizeEquipLoadoutRequestSlot(req.carpetId, "carpet", heroId, catalog),
                SanitizeEquipLoadoutRequestSlot(req.cardBackId, "card_back", heroId, catalog),
                SanitizeEquipLoadoutRequestSlot(req.toyId, "toy", heroId, catalog),
                SanitizeEquipLoadoutRequestSlot(req.stashId, "stash", heroId, catalog),
                SanitizeEquipLoadoutRequestSlot(req.bankId, "bank", heroId, catalog),
                SanitizeEquipLoadoutRequestSlot(req.albumId, "album", heroId, catalog),
                SanitizeEquipLoadoutRequestSlot(req.heroSkinId, "hero_skin", heroId, catalog));
            return Results.Json(ToHeroLoadoutDto(auth.Account!, accounts, state, catalog), Json);
        });

        // ── 箱子 / 商店 / 待领奖励（加固 MP-P1-10：鉴权 + 频率与开关限制）────────
        app.MapGet("/api/Chests/unopened", (HttpContext ctx, AccountStore accounts) =>
        {
            if (!TryResolveForRead(ctx, accounts, out var acc, out var err)) return err!;
            return Results.Json(BuildUnopenedChests(acc!, accounts), Json);
        });
        app.MapGet("/api/Chests/drop-rates/{seasonId:int}", (int seasonId) =>
            Results.Json(BuildDropRates(seasonId), Json));
        app.MapGet("/api/Chests/store-prices", () => Results.Json(OfficialChestStoreBundles, Json));
        app.MapPost("/api/Chests/grant", async (HttpContext ctx, AccountStore accounts) =>
        {
            var auth = AccountAuthResolver.Resolve(ctx, accounts, requireAuth: true);
            if (!auth.IsAuthenticated) return AccountAuthResolver.ErrorResult(auth, Json);

            if (!IsFreeChestGrantAllowed())
            {
                return Results.Json(new { error = "服务器已关闭自由发放宝箱功能。", code = "CHEST_GRANT_DISABLED" }, Json, statusCode: 403);
            }

            if (!CheckChestGrantRateLimit(auth.Account!.AccountId))
            {
                return Results.Json(new { error = "领取宝箱过于频繁，请稍后再试。", code = "RATE_LIMITED" }, Json, statusCode: 429);
            }

            string raw = await ReadBoundedBodyAsync(ctx, 4 * 1024);
            int count = ExtractIntProperty(raw, 10, "count", "Count", "quantity", "Quantity");
            accounts.AddUnopenedChests(auth.Account, Math.Clamp(count, 1, 50));
            return Results.Json(Array.Empty<ChestResponseDto>(), Json);
        });
        app.MapPost("/api/app/chests/store-purchase", async (HttpContext ctx, AccountStore accounts) =>
            await HandleStorePurchaseChestsAsync(ctx, accounts, ResolveSeasonId()));
        app.MapPost("/api/Chests/store-purchase", async (HttpContext ctx, AccountStore accounts) =>
            await HandleStorePurchaseChestsAsync(ctx, accounts, ResolveSeasonId()));
        app.MapPost("/api/app/chests/open", async (HttpContext ctx, AccountStore accounts) =>
            await HandleOpenChestsAsync(ctx, accounts, ResolveCatalog(), ResolveSeasonId()));
        app.MapPost("/api/app/chests/open-bundled", async (HttpContext ctx, AccountStore accounts) =>
            await HandleOpenChestsAsync(ctx, accounts, ResolveCatalog(), ResolveSeasonId()));
        app.MapGet("/api/PendingRewards/me", () => Results.Json(Array.Empty<object>(), Json));
        app.MapGet("/api/RunRewardLevels", () => Results.Json(BuildRunRewardLevels(), Json));
        app.MapGet("/api/MarketplaceListings/specials/daily/me", (HttpContext ctx, AccountStore accounts) =>
        {
            if (!TryResolveForRead(ctx, accounts, out var acc, out var err)) return err!;
            var specials = BuildDailySpecialsForAccount(acc!, accounts, ResolveCatalog(), out string dateKey);
            accounts.MarkDailySpecialViewed(acc!, dateKey);
            // 严格遵守客户端 StoreMediator.CacheDailySpecials 契约：全拥有（无候选藏品）时必须返回 HTTP 204 NoContent
            if (specials == null || specials.Listings.Length == 0)
                return Results.NoContent();
            return Results.Json(specials, Json);
        });
        app.MapPost("/api/app/marketplacelistings/specials/daily/purchase/gems/{listingId}", (string listingId, HttpContext ctx, AccountStore accounts) =>
            HandlePurchaseDailySpecialWithGems(listingId, ctx, accounts, ResolveCatalog()));
        app.MapGet("/api/CurrencyListings/{type}", () => Results.Json(new CurrencyListingsDto(), Json));
        app.MapGet("/api/Leaderboards/position/me", () => Results.Json(new LeaderboardPositionDto(), Json));

        // ── 好友 / 玩家列表（修复 MP-P1-10：分页 + 关键字搜索 + 真实在线态）──
        app.MapGet("/api/Players", (HttpContext ctx, AccountStore accounts, SessionStore sessions) =>
        {
            int page = int.TryParse(ctx.Request.Query["page"], out int p) ? Math.Max(1, p) : 1;
            int limit = int.TryParse(ctx.Request.Query["limit"], out int l) ? Math.Clamp(l, 1, 100) : 50;
            string q = ctx.Request.Query["q"].ToString().Trim();
            bool onlineOnly = string.Equals(ctx.Request.Query["onlineOnly"], "true", StringComparison.OrdinalIgnoreCase);

            var query = accounts.All.Select(a =>
            {
                bool hasSession = sessions.GetByAccount(a.AccountId.ToString("N")) != null;
                bool isOnline = hasSession || accounts.IsRecentlyOnline(a);
                return new
                {
                    accountId = a.AccountId,
                    username = a.Username,
                    online = isOnline,
                    inRun = hasSession,
                    victories = a.Victories,
                    defeats = a.Defeats,
                    bestDay = a.BestDay,
                    lastPingMs = a.LastPingMs,
                };
            });

            if (!string.IsNullOrEmpty(q))
                query = query.Where(x => x.username.Contains(q, StringComparison.OrdinalIgnoreCase));
            if (onlineOnly)
                query = query.Where(x => x.online);

            var list = query
                .OrderByDescending(x => x.online)
                .ThenByDescending(x => x.victories)
                .Skip((page - 1) * limit)
                .Take(limit)
                .ToArray();

            return Results.Json(list, Json);
        });

        // ── 遥测 / 存档兼容 / 受控兜底路由 ──────────────────────────────────
        app.MapPost("/api/telemetry", () => Results.Json(new { ok = true }, Json));
        app.MapPost("/api/game/feedback", () => Results.Json(new { ok = true }, Json));
        app.MapPost("/api/app/challenges/progress", async (HttpContext ctx, AccountStore accounts) =>
        {
            var auth = AccountAuthResolver.Resolve(ctx, accounts, requireAuth: true);
            if (!auth.IsAuthenticated) return AccountAuthResolver.ErrorResult(auth, Json);
            int curSeasonId = ResolveSeasonId();
            if (challengeService == null)
                return Results.Json(new StateDeltaResponseDto { Challenges = new ChallengesDto() }, Json);

            string raw = await ReadBoundedBodyAsync(ctx, 16 * 1024);
            // P0-9：公网远端请求或严格模式下直接忽略客户端外部写入，仅返回服务端权威挑战进度
            if (!string.IsNullOrWhiteSpace(raw) && IsClientChallengeProgressAllowed(ctx))
            {
                ApplyExternalChallengeProgressPayload(challengeService, auth.Account!.AccountId, raw);
            }

            return Results.Json(challengeService.BuildProgressStateDelta(auth.Account!.AccountId, curSeasonId), Json);
        });
        app.MapGet("/api/game/loadgame", () => Results.Json(new { ok = true, save = (object?)null }, Json));
        app.MapPost("/api/game/savegame", () => Results.Json(new { ok = true }, Json));
        app.MapDelete("/api/game/deleteactivesave", async (HttpContext ctx, AccountStore accounts, SessionStore sessions, Persistence db) =>
        {
            var auth = AccountAuthResolver.Resolve(ctx, accounts, requireAuth: true);
            if (!auth.IsAuthenticated) return AccountAuthResolver.ErrorResult(auth, Json);

            var acc = auth.Account!;
            string key = acc.AccountId.ToString("N");
            var lobbies = ctx.RequestServices.GetService<LobbyStore>();
            var spectateRecorder = ctx.RequestServices.GetService<ISpectateFrameRecorder>();
            // 遵循与 GameServerEndpoints 一致的全局锁序：AccountLock -> Session.Gate，防止并发命令在退赛后把旧快照写回复活
            var accountLock = GameServerEndpoints.GetAccountSessionLock(key);
            await accountLock.WaitAsync(ctx.RequestAborted);
            try
            {
                string? concededRunId = null;
                var mem = sessions.GetByAccount(key);
                if (mem != null)
                {
                    await mem.Gate.WaitAsync(ctx.RequestAborted);
                    try
                    {
                        var handle = SessionRegistry.Get(mem.Sid);
                        if (handle != null)
                        {
                            concededRunId = handle.Run.RunId;
                            try { db.FlushRunImmediate(concededRunId, callerHoldsSessionGate: true); } catch { }
                            if (!Persistence.IsTerminalState(handle.Run.State))
                            {
                                handle.Run.State = ERunState.EndRunDefeat;
                                handle.Run.PublishPublicSummary();
                                try
                                {
                                    bool startDone = handle.Engine?.StartSelectionDone ?? handle.Run.StartSelectionDone;
                                    string snapshotJson = RunSnapshotSerializer.Serialize(
                                        handle.Run,
                                        startSelectionDone: startDone,
                                        pendingLevelUp: handle.Run.PendingLevelUp);
                                    db.SaveRunSnapshot(handle.Run, mem.AccountId, snapshotJson, isCustomRule: handle.Run.IsCustomRuleRun);
                                    db.MarkRunEnded(handle.Run.RunId, ERunState.EndRunDefeat, "conceded");
                                    if (!handle.Run.IsSandboxRun && !handle.Run.CustomRules.ShouldSkipCareerAndLeaderboard)
                                    {
                                        DateTime startedAt = db.GetRunStartedAt(handle.Run.RunId) ?? mem.CreatedAt;
                                        int elapsed = Math.Max(0, (int)Math.Round((DateTime.UtcNow - startedAt).TotalSeconds));
                                        accounts.RecordRunCompleted(acc, handle.Run, isConceded: true, elapsedSeconds: elapsed);
                                    }
                                }
                                catch { }
                            }
                            var tLobby = lobbies?.FindLobbyForRun(handle.Run.TournamentSessionId, key);
                            if (tLobby != null)
                                lobbies!.RecordRunProgress(tLobby, key, handle.Run);
                        }
                        mem.CommandLog.Clear();
                        sessions.Remove(mem.Sid);
                        SessionRegistry.Detach(mem.Sid);
                        GameServerEndpoints.DetachRidCache(mem.Sid);
                        GameServerEndpoints.DetachRunRidCache(concededRunId);
                        try { spectateRecorder?.ClearForAccount(key); } catch { }
                    }
                    finally
                    {
                        mem.Gate.Release();
                    }
                }

                var dbConceded = db.ConcedeActiveRuns(acc.AccountId);
                if (dbConceded != null)
                {
                    if (string.IsNullOrEmpty(concededRunId)) concededRunId = dbConceded.RunId;
                    if (!GameServerEndpoints.IsSnapshotSandboxRun(dbConceded.Snapshot))
                    {
                        try
                        {
                            DateTime startedAt = db.GetRunStartedAt(dbConceded.RunId) ?? dbConceded.SavedAt;
                            int elapsed = Math.Max(0, (int)Math.Round((DateTime.UtcNow - startedAt).TotalSeconds));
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
                if (mem == null)
                {
                    try { spectateRecorder?.ClearForAccount(key); } catch { }
                }
                return Results.Json(new { ok = true }, Json);
            }
            finally
            {
                accountLock.Release();
            }
        });
        app.MapPost("/api/game/addghost", () => Results.Json(new { ok = true }, Json));
        app.MapGet("/api/game/getghost", () => Results.Json(new { ok = true, ghost = (object?)null }, Json));

        app.Map("/api/{**unmatched}", (HttpContext ctx, string unmatched, ILogger<Program> log) =>
        {
            string normalized = (unmatched ?? "").TrimStart('/');
            foreach (string prefix in ReservedExtendedPrefixes)
            {
                if (normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    return Results.Json(
                        new { error = $"接口 /api/{normalized} 不存在或请求方法不受支持。", code = "NOT_FOUND" },
                        Json,
                        statusCode: StatusCodes.Status404NotFound);
                }
            }

            log.LogDebug("Fallback /api/{path} ({method})", unmatched, ctx.Request.Method);
            return Results.Json(new { ok = true }, Json);
        });
    }

    // ── helpers ─────────────────────────────────────────────────────────────

    private static bool TryResolveForRead(
        HttpContext ctx,
        AccountStore accounts,
        out AccountStore.Account? account,
        out IResult? errorResult)
    {
        var auth = AccountAuthResolver.Resolve(ctx, accounts, requireAuth: AccountAuthResolver.IsStrictAuthEnabled());
        if (auth.HasExplicitFailure)
        {
            account = null;
            errorResult = AccountAuthResolver.ErrorResult(auth, Json);
            return false;
        }
        if (auth.Account != null)
        {
            account = auth.Account;
            errorResult = null;
            return true;
        }

        // 仅在非严格模式的兼容读取接口中允许本地无头探针退回到只读默认游客档案，写操作绝不调用此路径
        account = accounts.GetOrCreateByName("guest");
        errorResult = null;
        return true;
    }

    private const int MaxChestGrantRateBuckets = 4096;

    /// <summary>D8-P2-05：清理已过 60 秒窗口期的空宝箱发奖限流桶，防长跑内存无限增长。</summary>
    public static int PurgeStaleRateBuckets()
    {
        long nowMs = Environment.TickCount64;
        int removed = 0;
        foreach (var (aid, q) in ChestGrantRateMap)
        {
            bool empty;
            lock (q)
            {
                while (q.Count > 0 && nowMs - q.Peek() > 60_000)
                    q.Dequeue();
                empty = q.Count == 0;
            }
            if (empty && ChestGrantRateMap.TryRemove(aid, out _))
                removed++;
        }
        return removed;
    }

    private static bool CheckChestGrantRateLimit(Guid accountId)
    {
        if (ChestGrantRateMap.Count >= MaxChestGrantRateBuckets && !ChestGrantRateMap.ContainsKey(accountId))
            PurgeStaleRateBuckets();
        long nowMs = Environment.TickCount64;
        var queue = ChestGrantRateMap.GetOrAdd(accountId, _ => new Queue<long>());
        lock (queue)
        {
            while (queue.Count > 0 && nowMs - queue.Peek() > 60_000)
                queue.Dequeue();
            if (queue.Count >= 5)
                return false;
            queue.Enqueue(nowMs);
            return true;
        }
    }

    private static async Task<string> ReadBoundedBodyAsync(HttpContext ctx, int maxBytes)
    {
        if (ctx.Request.Body == null) return string.Empty;
        using var ms = new MemoryStream();
        byte[] buffer = new byte[4096];
        int total = 0;
        while (true)
        {
            int read = await ctx.Request.Body.ReadAsync(buffer, 0, Math.Min(buffer.Length, maxBytes - total + 1));
            if (read <= 0) break;
            total += read;
            if (total > maxBytes)
                return string.Empty;
            ms.Write(buffer, 0, read);
        }
        return System.Text.Encoding.UTF8.GetString(ms.ToArray());
    }

    public static object? BuildActiveRunDto(AccountStore.Account acc, SessionStore sessions, Persistence db)
    {
        var memSession = sessions.GetByAccount(acc.AccountId.ToString("N"));
        if (memSession != null)
        {
            var handle = SessionRegistry.Get(memSession.Sid);
            if (handle != null)
            {
                // D8-P1-02：读取不可变 volatile RunPublicSummarySnapshot，彻底消除无锁跨线程直读他人 RunState 与 PlayerAttributes
                var summary = handle.Run.PublicSummary;
                if (summary.IsTerminal)
                    return null;

                return new
                {
                    AccountId = acc.AccountId,
                    PlayMode = summary.PlayMode,
                    Type = summary.PlayMode,
                    TournamentSessionId = memSession.TournamentSessionId ?? summary.TournamentSessionId,
                    HeroID = (summary.Hero == EHero.Common ? EHero.Vanessa : summary.Hero).ToString(),
                    PlayerVictories = (int)summary.Victories,
                    RunId = summary.RunId,
                    Day = summary.Day,
                    Hour = summary.Hour,
                    CurrentPrestige = summary.Prestige,
                    Victories = summary.Victories,
                    Defeats = summary.Defeats,
                };
            }
        }

        var row = db.LoadLatestActiveRun(acc.AccountId);
        if (row != null)
        {
            Guid? tsid = Guid.TryParse(row.TournamentSessionId, out var g) && g != Guid.Empty ? g : null;
            return new
            {
                AccountId = acc.AccountId,
                PlayMode = row.PlayMode,
                Type = row.PlayMode,
                TournamentSessionId = tsid,
                HeroID = (row.Hero == EHero.Common ? EHero.Vanessa : row.Hero).ToString(),
                PlayerVictories = (int)row.Victories,
                RunId = row.RunId,
                Day = row.Day,
                Hour = row.Hour,
                CurrentPrestige = row.Prestige,
                Victories = row.Victories,
                Defeats = row.Defeats,
            };
        }

        return null;
    }

    private static object[] BuildCareerHeroArray(AccountStore.Account acc, AccountStore accounts)
    {
        var list = accounts.GetAllHeroCareerStats(acc);
        return list.Select(s => (object)new
        {
            heroId = s.Hero,
            gamesPlayed = s.GamesPlayed,
            rankedGamesPlayed = s.RankedGamesPlayed,
            chestsEarned = s.ChestsEarned,
            playerVictories = s.PlayerVictories,
            monsterVictories = s.MonsterVictories,
            daysPlayed = s.DaysPlayed,
            bestDay = s.BestDay,
            runsWon = s.RunsWon,
            runsLost = s.RunsLost,
            tenWinTrophies = s.TenWinTrophies,
            eventsCompleted = s.EventsCompleted,
            merchantsVisited = s.MerchantsVisited,
            coinsSpent = s.CoinsSpent,
            livesLost = s.LivesLost,
            secondsSpentPlaying = s.SecondsSpentPlaying,
            itemsSold = s.ItemsSold,
            damageDealt = s.DamageDealt,
            legendaryItemsAcquired = s.LegendaryItemsAcquired,
            ghostBattles = s.GhostBattles,
            ghostVictories = s.GhostVictories,
            ghostRunsEnded = s.GhostRunsEnded,
            trophies = new Dictionary<string, int>
            {
                ["bronze"] = s.BronzeTrophies,
                ["silver"] = s.SilverTrophies,
                ["gold"] = s.GoldTrophies,
                ["diamond"] = s.DiamondTrophies,
            },
        }).ToArray();
    }

    private static string? ExtractTicket(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (doc.RootElement.TryGetProperty("SteamTicket", out var t) &&
                    t.ValueKind == JsonValueKind.Object &&
                    t.TryGetProperty("TicketAsString", out var s))
                {
                    return s.GetString();
                }
                if (doc.RootElement.TryGetProperty("steamTicket", out var t2) &&
                    t2.ValueKind == JsonValueKind.Object &&
                    t2.TryGetProperty("ticketAsString", out var s2))
                {
                    return s2.GetString();
                }
            }
        }
        catch { }
        return null;
    }

    private static string? ExtractName(string raw)
        => ExtractStringProperty(raw, "username", "Username", "userName", "UserName", "name", "Name", "email", "Email");

    private static string ResolveAccountEmail(AccountStore.Account acc)
        => !string.IsNullOrWhiteSpace(acc.BoundEmail) ? acc.BoundEmail : acc.Username + "@bazaar.local";

    private static bool IsMobileDeviceAutoLoginEnabled()
    {
        string? raw = Environment.GetEnvironmentVariable("BAZAAR_ALLOW_MOBILE_DEVICE_AUTOLOGIN");
        return string.Equals(raw?.Trim(), "1", StringComparison.OrdinalIgnoreCase)
            || string.Equals(raw?.Trim(), "true", StringComparison.OrdinalIgnoreCase);
    }

    private static string? ExtractStringProperty(string raw, params string[] keys)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            foreach (var key in keys)
            {
                if (doc.RootElement.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String)
                {
                    return v.GetString();
                }
            }
        }
        catch { }
        return null;
    }

    private static FeatureAccessDto AllAccess(AccountStore.Account acc) => new()
    {
        accountId = acc.AccountId,
        chestPurchases = true,
        prizePasses = true,
        subscriptions = true,
    };

    private static GameDataRepository? TryLoadFallbackRepository()
    {
        try
        {
            return GameDatabaseLoader.Load();
        }
        catch
        {
            return null;
        }
    }

    private static bool IsUnlockAllNonCardSkinsEnabled()
    {
        string? raw = Environment.GetEnvironmentVariable("BAZAAR_UNLOCK_ALL_NON_CARD_SKINS");
        if (string.IsNullOrWhiteSpace(raw)) return true;
        return !string.Equals(raw.Trim(), "0", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(raw.Trim(), "false", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 解析当前活跃赛季 ID：优先取显式覆盖参数，其次读取配置项（IConfiguration["BAZAAR_CURRENT_SEASON_ID" / "CurrentSeasonId"]）
    /// 与环境变量 BAZAAR_CURRENT_SEASON_ID / BAZAAR_SEASON_ID，未配置或非法时默认回退 Season 2（"Season 1"），100% 兼容既有行为。
    /// </summary>
    public static int ResolveCurrentSeasonId(
        GameDataRepository? repo = null,
        int? overrideSeasonId = null,
        IConfiguration? configuration = null)
    {
        int? candidate = overrideSeasonId;
        if (!candidate.HasValue)
        {
            string? cfgVal = configuration?["BAZAAR_CURRENT_SEASON_ID"]
                ?? configuration?["BAZAAR_SEASON_ID"]
                ?? configuration?["CurrentSeasonId"]
                ?? Environment.GetEnvironmentVariable("BAZAAR_CURRENT_SEASON_ID")
                ?? Environment.GetEnvironmentVariable("BAZAAR_SEASON_ID");
            if (!string.IsNullOrWhiteSpace(cfgVal) && int.TryParse(cfgVal.Trim(), out int parsed) && parsed > 0)
                candidate = parsed;
        }

        if (candidate.HasValue && candidate.Value > 0)
        {
            if (repo?.SeasonsById is { Count: > 0 })
            {
                if (repo.SeasonsById.ContainsKey(candidate.Value))
                    return candidate.Value;
            }
            else
            {
                return candidate.Value;
            }
        }

        if (repo?.SeasonsById is { Count: > 0 })
        {
            if (repo.SeasonsById.ContainsKey(2)) return 2;
            return repo.SeasonsById.Keys.OrderBy(k => k).First();
        }
        return 2;
    }

    private static bool IsFreeChestGrantAllowed()
    {
        string? allowGrant = Environment.GetEnvironmentVariable("BAZAAR_ALLOW_FREE_CHEST_GRANT");
        return !string.Equals(allowGrant, "0", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(allowGrant, "false", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsClientChallengeProgressAllowed(HttpContext ctx)
    {
        if (AccountAuthResolver.IsStrictAuthEnabled())
            return false;

        string? env = Environment.GetEnvironmentVariable("BAZAAR_ALLOW_CLIENT_CHALLENGE_PROGRESS");
        if (string.Equals(env, "0", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(env, "false", StringComparison.OrdinalIgnoreCase))
            return false;

        if (string.Equals(env, "1", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(env, "true", StringComparison.OrdinalIgnoreCase))
            return true;

        var remoteIp = ctx.Connection.RemoteIpAddress;
        return remoteIp == null || IPAddress.IsLoopback(remoteIp);
    }

    private static void ApplyExternalChallengeProgressPayload(ChallengeService service, Guid accountId, string raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return;
            var root = doc.RootElement;

            int rawDelta = ExtractIntProperty(raw, 1, "delta", "Delta", "amount", "Amount", "increment", "Increment");
            if (rawDelta <= 0) return;
            int delta = Math.Clamp(rawDelta, 1, 10000);
            string? challengeIdStr = ExtractStringProperty(raw, "challengeId", "ChallengeId", "id", "Id");
            if (Guid.TryParse(challengeIdStr, out var cid) && cid != Guid.Empty)
            {
                service.RecordChallengeProgressById(accountId, cid, delta);
                return;
            }

            string? triggerType = ExtractStringProperty(raw, "triggerType", "TriggerType", "trigger", "Trigger");
            if (!string.IsNullOrWhiteSpace(triggerType))
            {
                var ctx = new ChallengeProgressContext
                {
                    CardType = ExtractStringProperty(raw, "cardType", "CardType"),
                    CardSize = ExtractStringProperty(raw, "cardSize", "CardSize"),
                    CardTier = ExtractStringProperty(raw, "cardTier", "CardTier"),
                    AttributeType = ExtractStringProperty(raw, "attributeType", "AttributeType"),
                    ChangeType = ExtractStringProperty(raw, "changeType", "ChangeType"),
                    CombatType = ExtractStringProperty(raw, "combatType", "CombatType"),
                    CombatOutcome = ExtractStringProperty(raw, "combatOutcome", "CombatOutcome"),
                    RunOutcome = ExtractStringProperty(raw, "runOutcome", "RunOutcome", "outcome", "Outcome"),
                    NewLevel = root.TryGetProperty("newLevel", out var nlEl) && nlEl.TryGetInt32(out int nl) ? nl : null,
                    Amount = delta,
                };
                service.RecordChallengeProgress(accountId, triggerType, delta, ctx);
            }
        }
        catch { }
    }

    private static DateTime DeriveSeasonStartUtc(int seasonId) => seasonId switch
    {
        <= 1 => new DateTime(2024, 10, 30, 0, 0, 0, DateTimeKind.Utc),
        2 => new DateTime(2025, 4, 1, 0, 0, 0, DateTimeKind.Utc),
        _ => new DateTime(2025, 4, 1, 0, 0, 0, DateTimeKind.Utc).AddMonths(seasonId - 2),
    };

    private static SeasonDetailDto BuildSeasonDetail(int id, GameDataRepository? repo)
    {
        if (repo?.SeasonsById != null && repo.SeasonsById.TryGetValue(id, out var tpl))
        {
            string name = string.IsNullOrWhiteSpace(tpl.InternalName) ? $"Season {Math.Max(1, id - 1)}" : tpl.InternalName;
            return new SeasonDetailDto
            {
                id = tpl.Id,
                name = name,
                title = name,
                start = DeriveSeasonStartUtc(tpl.Id),
                allowBundleChestAfterSeasonId = 0,
                version = tpl.Version ?? "",
                textSeasonalAssetId = tpl.TextSeasonalAssetId ?? "",
                spriteSeasonalAssetId = tpl.SpriteSeasonalAssetId ?? "",
                chestSeasonalAssetId = tpl.ChestSeasonalAssetId ?? "",
            };
        }

        var fallback = Season(id);
        return new SeasonDetailDto
        {
            id = fallback.id,
            name = fallback.name,
            title = fallback.title,
            start = fallback.start,
            allowBundleChestAfterSeasonId = fallback.allowBundleChestAfterSeasonId,
        };
    }

    private static SeasonDetailDto[] BuildAllSeasonDetails(GameDataRepository? repo)
    {
        if (repo?.SeasonsById is { Count: > 0 })
        {
            return repo.SeasonsById.Values
                .OrderBy(s => s.Id)
                .Select(s => BuildSeasonDetail(s.Id, repo))
                .ToArray();
        }
        return [BuildSeasonDetail(1, null), BuildSeasonDetail(2, null)];
    }

    private static SeasonDto BuildSeasonDto(int id, GameDataRepository? repo)
    {
        var detail = BuildSeasonDetail(id, repo);
        return new SeasonDto
        {
            id = detail.id,
            name = detail.name,
            title = detail.title,
            start = detail.start,
            allowBundleChestAfterSeasonId = detail.allowBundleChestAfterSeasonId,
        };
    }

    private static SeasonDto[] BuildAllSeasonDtos(GameDataRepository? repo)
    {
        if (repo?.SeasonsById is { Count: > 0 })
        {
            return repo.SeasonsById.Values
                .OrderBy(s => s.Id)
                .Select(s => BuildSeasonDto(s.Id, repo))
                .ToArray();
        }
        return [Season(1), Season(2)];
    }

    private static SeasonTrackProgressionDto BuildSeasonTrackProgressionDto(
        AccountStore.Account acc,
        AccountStore accounts,
        int seasonId)
    {
        var row = accounts.GetSeasonTrackProgress(acc, seasonId);
        return new SeasonTrackProgressionDto
        {
            accountId = acc.AccountId,
            seasonId = row.SeasonId,
            isPaid = row.IsPaid,
            experience = row.Experience,
            claimedFreeRewardTiers = row.ClaimedFreeRewardTiers,
            claimedPaidRewardTiers = row.ClaimedPaidRewardTiers,
            claimedFreeInfiniteTierCount = row.ClaimedFreeInfiniteTierCount,
            claimedPaidInfiniteTierCount = row.ClaimedPaidInfiniteTierCount,
        };
    }

    private static SeasonDto Season(int id)
    {
        string name = id switch
        {
            1 => "Beta Season",
            2 => "Season 1",
            _ => "Season " + Math.Max(1, id - 1),
        };
        return new SeasonDto
        {
            id = id,
            name = name,
            title = name,
            start = DeriveSeasonStartUtc(id),
            allowBundleChestAfterSeasonId = 0,
        };
    }

    private static object EmptyReward() => new
    {
        collectionItemIds = Array.Empty<Guid>(),
        currencies = Array.Empty<object>(),
        titlePrefixIds = Array.Empty<int>(),
        titleSuffixIds = Array.Empty<int>(),
        chests = 0,
    };

    private static SeasonTrackDto BuildSeasonTrack(int id) => new()
    {
        seasonId = id,
        tiers = Enumerable.Range(1, 50).Select(i => (object)new
        {
            rarity = i % 10 == 0 ? "Legendary" : i % 5 == 0 ? "Diamond" : i % 3 == 0 ? "Gold" : "Bronze",
            requiredXp = i * 100,
            freeRewards = EmptyReward(),
            paidRewards = EmptyReward(),
        }).ToArray(),
        infiniteTier = new
        {
            rarity = "Legendary",
            requiredXp = 1000,
            freeRewards = EmptyReward(),
            paidRewards = EmptyReward(),
        },
        subscriptionXpMultiplier = 1,
        expansionPrice = new CurrencyDto(),
        tierSkipPrice = new CurrencyDto(),
    };

    private static readonly (string Id, DateTime ReleaseDate)[] PlayableHeroes =
    [
        ("Pygmalien", new DateTime(2024, 10, 30, 0, 0, 0, DateTimeKind.Utc)),
        ("Vanessa",   new DateTime(2024, 10, 30, 0, 0, 0, DateTimeKind.Utc)),
        ("Dooley",    new DateTime(2024, 10, 30, 0, 0, 0, DateTimeKind.Utc)),
        ("Mak",       new DateTime(2025, 4,  2,  0, 0, 0, DateTimeKind.Utc)),
        ("Stelle",    new DateTime(2025, 8,  13, 0, 0, 0, DateTimeKind.Utc)),
        ("Jules",     new DateTime(2025, 11, 5,  0, 0, 0, DateTimeKind.Utc)),
        ("Karnok",    new DateTime(2026, 2,  1,  0, 0, 0, DateTimeKind.Utc)),
        ("Hero8",     new DateTime(2026, 4,  15, 0, 0, 0, DateTimeKind.Utc)),
    ];

    private static OwnedHeroDto[] AllHeroes() => PlayableHeroes.Select(h => new OwnedHeroDto
    {
        heroId = h.Id,
        releaseDate = h.ReleaseDate,
        owned = true,
        unlockedAt = h.ReleaseDate.ToString("O"),
    }).ToArray();

    private static HeroListingsDto BuildHeroListings(AccountStore.Account acc) => new()
    {
        accountId = acc.AccountId.ToString("D"),
        purchaseCount = 0,
        discountRates = Array.Empty<float>(),
        heroes = PlayableHeroes.Select(h => new ClientHeroListingDto
        {
            heroId = h.Id,
            releaseDate = h.ReleaseDate,
            price = 0,
            isPurchasable = false,
        }).ToArray(),
    };

    private static readonly JsonSerializerOptions CaseInsensitiveJson = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    public sealed class ValidCollectibleEntry
    {
        public string Id { get; set; } = "";
        public string Type { get; set; } = "";
        public string InternalName { get; set; } = "";
        public string Name { get; set; } = "";
        public string HeroId { get; set; } = "";
        public string SeasonId { get; set; } = "";
        public string Rarity { get; set; } = "";
        public bool IsFoundInChests { get; set; }
        public bool InStore { get; set; } = true;
        public bool InClientWhitelist { get; set; } = true;
    }

    private sealed class CollectibleCatalogSnapshot
    {
        public List<ValidCollectibleEntry> All { get; init; } = new();
        public Dictionary<string, ValidCollectibleEntry> ByNormalizedId { get; init; } = new(StringComparer.OrdinalIgnoreCase);
        public Guid[] NonCardSkinGuids { get; init; } = Array.Empty<Guid>();
        public HashSet<string> NonCardSkinNormIds { get; init; } = new(StringComparer.OrdinalIgnoreCase);
        public Guid[] WhitelistedCardSkinGuids { get; init; } = Array.Empty<Guid>();
        public string[] WhitelistedCardSkinNormIds { get; init; } = Array.Empty<string>();
        public HashSet<string> WhitelistedCardSkinNormIdSet { get; init; } = new(StringComparer.OrdinalIgnoreCase);
        public List<(ValidCollectibleEntry Entry, Guid ParsedGuid, string NormId)> CardSkinEntries { get; init; } = new();
        public List<(ValidCollectibleEntry Entry, Guid ParsedGuid, string NormId)> ChestEntries { get; init; } = new();
        public List<(ValidCollectibleEntry Entry, Guid ParsedGuid, string NormId)> AllGuidEntries { get; init; } = new();
    }

    private static readonly Lazy<CollectibleCatalogSnapshot> WhitelistOnlyCatalogLazy =
        new(() => BuildCollectibleCatalog(null), LazyThreadSafetyMode.ExecutionAndPublication);

    private static CollectibleCatalogSnapshot GetCollectibleCatalog(GameDataRepository? repo)
    {
        if (repo == null) return WhitelistOnlyCatalogLazy.Value;
        return CatalogByRepo.GetValue(repo, r => BuildCollectibleCatalog(r));
    }

    private static string? FindWhitelistPath()
    {
        var candidates = new List<string>();
        string? envData = Environment.GetEnvironmentVariable("BAZAAR_DATA");
        if (!string.IsNullOrWhiteSpace(envData))
        {
            candidates.Add(Path.Combine(envData, "valid_collectible_ids.json"));
        }
        candidates.Add(Path.Combine(AppContext.BaseDirectory, "data", "valid_collectible_ids.json"));
        candidates.Add(Path.Combine(AppContext.BaseDirectory, "..", "data", "valid_collectible_ids.json"));
        candidates.Add(Path.Combine(AppContext.BaseDirectory, "..", "..", "data", "valid_collectible_ids.json"));
        candidates.Add(Path.Combine(Environment.CurrentDirectory, "data", "valid_collectible_ids.json"));
        candidates.Add(Path.Combine(Environment.CurrentDirectory, "dist", "data", "valid_collectible_ids.json"));
        candidates.Add("/home/ubuntu/bazaar/data/valid_collectible_ids.json");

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

        foreach (string path in candidates)
        {
            try
            {
                string full = Path.GetFullPath(path);
                if (File.Exists(full)) return full;
            }
            catch { }
        }
        return null;
    }

    private static Dictionary<string, ValidCollectibleEntry> TryLoadClientWhitelistMap()
    {
        var map = new Dictionary<string, ValidCollectibleEntry>(StringComparer.OrdinalIgnoreCase);
        string? path = FindWhitelistPath();
        if (string.IsNullOrEmpty(path)) return map;

        try
        {
            string raw = File.ReadAllText(path);
            var list = JsonSerializer.Deserialize<List<ValidCollectibleEntry>>(raw, CaseInsensitiveJson);
            if (list == null) return map;
            foreach (var e in list)
            {
                if (e == null || !Guid.TryParse(e.Id, out var g)) continue;
                map[g.ToString("N")] = e;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine("[CollectibleCatalog] 加载客户端藏品白名单失败: " + ex.Message);
        }
        return map;
    }

    private static CollectibleCatalogSnapshot BuildCollectibleCatalog(GameDataRepository? repo)
    {
        var whitelistMap = TryLoadClientWhitelistMap();
        bool hasWhitelist = whitelistMap.Count > 0;

        var merged = new List<ValidCollectibleEntry>();
        var byNorm = new Dictionary<string, ValidCollectibleEntry>(StringComparer.OrdinalIgnoreCase);
        var nonCardGuids = new List<Guid>();
        var nonCardNorms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var whitelistedCardSkinGuids = new List<Guid>();
        var whitelistedCardSkinNorms = new List<string>();
        var whitelistedCardSkinNormSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cardSkins = new List<(ValidCollectibleEntry, Guid, string)>();
        var chestEntries = new List<(ValidCollectibleEntry, Guid, string)>();
        var allGuids = new List<(ValidCollectibleEntry, Guid, string)>();
        var seenNonCard = new HashSet<Guid>();

        void RegisterEntry(ValidCollectibleEntry entry, Guid parsedGuid, string norm)
        {
            if (IsNonEquippableHeroSkin(norm, entry.Type, entry.InternalName))
                entry.InClientWhitelist = false;

            merged.Add(entry);
            byNorm[norm] = entry;
            allGuids.Add((entry, parsedGuid, norm));

            bool isCardSkin = string.Equals(entry.Type, "card_skin", StringComparison.OrdinalIgnoreCase)
                || string.Equals(entry.Type, "CardSkin", StringComparison.OrdinalIgnoreCase);
            if (isCardSkin)
            {
                cardSkins.Add((entry, parsedGuid, norm));
                if (entry.InClientWhitelist && whitelistedCardSkinNormSet.Add(norm))
                {
                    whitelistedCardSkinGuids.Add(parsedGuid);
                    whitelistedCardSkinNorms.Add(norm);
                }
            }
            else if (entry.InClientWhitelist && seenNonCard.Add(parsedGuid))
            {
                nonCardGuids.Add(parsedGuid);
                nonCardNorms.Add(norm);
            }

            if (entry.IsFoundInChests && entry.InClientWhitelist)
            {
                chestEntries.Add((entry, parsedGuid, norm));
            }
        }

        if (repo?.CollectiblesById is { Count: > 0 })
        {
            foreach (var tpl in repo.CollectiblesById.Values)
            {
                if (tpl == null || !Guid.TryParse(tpl.Id, out var g)) continue;
                string norm = g.ToString("N");
                bool inWl = !hasWhitelist || whitelistMap.ContainsKey(norm);
                var entry = new ValidCollectibleEntry
                {
                    Id = tpl.Id,
                    Type = tpl.GetCanonicalCategoryKey(),
                    InternalName = tpl.InternalName ?? "",
                    Name = tpl.Name ?? "",
                    HeroId = tpl.HeroId ?? "",
                    SeasonId = tpl.SeasonId ?? "",
                    Rarity = string.IsNullOrWhiteSpace(tpl.Rarity) ? "Bronze" : tpl.Rarity,
                    IsFoundInChests = tpl.IsFoundInChests,
                    InStore = tpl.InStore,
                    InClientWhitelist = inWl,
                };
                RegisterEntry(entry, g, norm);
            }

            // 兼容补入仅存在于白名单中的边缘条目（热更差集防御）
            foreach (var kv in whitelistMap)
            {
                if (byNorm.ContainsKey(kv.Key) || !Guid.TryParse(kv.Value.Id, out var g)) continue;
                var extra = new ValidCollectibleEntry
                {
                    Id = kv.Value.Id,
                    Type = kv.Value.Type ?? "",
                    InternalName = kv.Value.InternalName ?? "",
                    Name = kv.Value.Name ?? "",
                    HeroId = kv.Value.HeroId ?? "",
                    SeasonId = kv.Value.SeasonId ?? "",
                    Rarity = string.IsNullOrWhiteSpace(kv.Value.Rarity) ? "Bronze" : kv.Value.Rarity,
                    IsFoundInChests = kv.Value.IsFoundInChests,
                    InStore = kv.Value.InStore,
                    InClientWhitelist = true,
                };
                RegisterEntry(extra, g, kv.Key);
            }

            Console.WriteLine(
                $"[CollectibleCatalog] 已融合 DB 藏品 {repo.CollectiblesById.Count} 条与客户端白名单 {whitelistMap.Count} 条" +
                $"（总计 {merged.Count}，宝箱可开 {chestEntries.Count}，客户端有效非皮肤 {nonCardGuids.Count}，卡牌皮肤 {cardSkins.Count}）");
        }
        else if (hasWhitelist)
        {
            foreach (var kv in whitelistMap)
            {
                if (!Guid.TryParse(kv.Value.Id, out var g)) continue;
                var entry = new ValidCollectibleEntry
                {
                    Id = kv.Value.Id,
                    Type = kv.Value.Type ?? "",
                    InternalName = kv.Value.InternalName ?? "",
                    Name = kv.Value.Name ?? "",
                    HeroId = kv.Value.HeroId ?? "",
                    SeasonId = kv.Value.SeasonId ?? "",
                    Rarity = string.IsNullOrWhiteSpace(kv.Value.Rarity) ? "Bronze" : kv.Value.Rarity,
                    IsFoundInChests = true, // 无 DB 兜底时维持旧兼容池
                    InStore = true,
                    InClientWhitelist = true,
                };
                RegisterEntry(entry, g, kv.Key);
            }
            Console.WriteLine($"[CollectibleCatalog] 回退白名单加载 {merged.Count} 条藏品（非皮肤 {nonCardGuids.Count}，卡牌皮肤 {cardSkins.Count}）");
        }

        return new CollectibleCatalogSnapshot
        {
            All = merged,
            ByNormalizedId = byNorm,
            NonCardSkinGuids = nonCardGuids.ToArray(),
            NonCardSkinNormIds = nonCardNorms,
            WhitelistedCardSkinGuids = whitelistedCardSkinGuids.ToArray(),
            WhitelistedCardSkinNormIds = whitelistedCardSkinNorms.ToArray(),
            WhitelistedCardSkinNormIdSet = whitelistedCardSkinNormSet,
            CardSkinEntries = cardSkins,
            ChestEntries = chestEntries,
            AllGuidEntries = allGuids,
        };
    }

    private static ValidCollectibleEntry? FindCollectible(string? collectibleId, CollectibleCatalogSnapshot snap)
    {
        string norm = AccountStore.NormalizeCollectibleId(collectibleId);
        if (string.IsNullOrEmpty(norm)) return null;
        return snap.ByNormalizedId.TryGetValue(norm, out var entry) ? entry : null;
    }

    /// <summary>构造面向官方客户端的 PlayerRankDto：当 LocalRankDisplayEnabled == false 时安全返回默认空段位隐藏展示，绝不抹除累计进度。</summary>
    public static PlayerRankDto BuildPlayerRankDto(AccountStore.Account acc, AccountStore accounts, int seasonId)
    {
        var snap = accounts.GetLocalRankSnapshot(acc);
        if (!snap.DisplayEnabled)
        {
            return new PlayerRankDto
            {
                AccountId = acc.AccountId,
                SeasonID = seasonId,
            };
        }
        return new PlayerRankDto
        {
            AccountId = acc.AccountId,
            SeasonID = seasonId,
            Rank = snap.Tier,
            Division = snap.Division,
            RankPoints = snap.RankPoints,
            Rating = snap.Tier >= AccountStore.LocalRankLegendTier ? snap.Rating : 0,
        };
    }

    /// <summary>构造 PlayerProfileDto.SeasonRank 摘要（遵循 LocalRankDisplayEnabled 开关）。</summary>
    public static RankDto BuildRankDto(AccountStore.Account acc, AccountStore accounts, int seasonId)
    {
        var snap = accounts.GetLocalRankSnapshot(acc);
        if (!snap.DisplayEnabled)
        {
            return new RankDto { SeasonId = seasonId.ToString() };
        }
        return new RankDto
        {
            SeasonId = seasonId.ToString(),
            Rank = snap.Tier,
            Division = snap.Division,
            RankPoints = snap.RankPoints,
            Rating = snap.Tier >= AccountStore.LocalRankLegendTier ? snap.Rating : 0,
        };
    }

    /// <summary>
    /// 构造三处 `/career` 端点共用的 `SeasonRanks` 字典（与 `/api/PlayerRanks/me` 100% 同源，对齐官方 `PlayerProfileCareerResponse.SeasonRanks`）：
    /// 当 `LocalRankDisplayEnabled == false` 时返回空字典隐藏段位展示；开启展示时填入当前赛季的 `Rank`/`Division`/`RankPoints`/`Rating`/`LeaderboardPosition`。
    /// </summary>
    public static Dictionary<string, object> BuildCareerSeasonRanks(AccountStore.Account acc, AccountStore accounts, int seasonId)
    {
        var snap = accounts.GetLocalRankSnapshot(acc);
        if (!snap.DisplayEnabled)
        {
            return new Dictionary<string, object>();
        }

        int safeSeasonId = seasonId > 0 ? seasonId : 1;
        var playerRank = BuildPlayerRankDto(acc, accounts, safeSeasonId);
        return new Dictionary<string, object>(1, StringComparer.Ordinal)
        {
            [safeSeasonId.ToString(System.Globalization.CultureInfo.InvariantCulture)] = new
            {
                Rank = playerRank.Rank,
                Division = playerRank.Division,
                RankPoints = playerRank.RankPoints,
                Rating = playerRank.Rating,
                LeaderboardPosition = (int?)null,
            },
        };
    }

    /// <summary>统计全量白名单闪卡总数、当前账号生效已拥有闪卡数，以及玩家真实开箱获得的闪卡数。</summary>
    public static (int TotalFoilCardSkins, int OwnedFoilCardSkins, int OpenedFoilCardSkins) GetFoilCardSkinCounts(
        AccountStore.Account acc,
        AccountStore accounts,
        GameDataRepository? repo = null)
    {
        var catalog = GetCollectibleCatalog(repo);
        int total = catalog.WhitelistedCardSkinNormIds.Length;
        var opened = accounts.GetOpenedCardSkinIds(acc);
        int openedFoil = 0;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string sid in opened)
        {
            string norm = AccountStore.NormalizeCollectibleId(sid);
            if (!string.IsNullOrEmpty(norm)
                && catalog.WhitelistedCardSkinNormIdSet.Contains(norm)
                && seen.Add(norm))
            {
                openedFoil++;
            }
        }
        var prefs = accounts.GetFoilSkinPreferences(acc);
        int owned = prefs.UnlockAllFoilCardSkins ? total : openedFoil;
        return (total, owned, openedFoil);
    }

    /// <summary>返回账号当前生效的全部已拥有藏品 GUID（含可选全闪卡动态并入，供接口与单测统一调用）。</summary>
    public static Guid[] GetEffectiveOwnedCollectionGuids(
        AccountStore.Account acc,
        AccountStore accounts,
        GameDataRepository? repo = null)
        => GetOwnedCollectionGuids(acc, accounts, GetCollectibleCatalog(repo));

    /// <summary>
    /// 解析英雄/局内最终生效的卡牌皮肤 ID 列表（单卡手工配置永远第 0 位最高优先）：
    /// - AutoEquipAllFoilSkins=true 且 UnlockAllFoilCardSkins=true：动态并入全部 1,241 张白名单闪卡；
    /// - AutoEquipAllFoilSkins=true 且 UnlockAllFoilCardSkins=false：仅动态并入玩家已真实开出的白名单闪卡（绝不偷开未解锁闪卡）；
    /// - AutoEquipAllFoilSkins=false：仅保留手工配置项，关闭开关后立即平滑回退，不破坏玩家真实开箱数据。
    /// </summary>
    public static string[] ResolveEffectiveHeroCardSkinIds(
        AccountStore.Account acc,
        AccountStore accounts,
        IEnumerable<string>? manualCardSkinIds,
        GameDataRepository? repo = null)
        => ResolveEffectiveHeroCardSkinIdsCore(acc, accounts, manualCardSkinIds, GetCollectibleCatalog(repo));

    private static string[] ResolveEffectiveHeroCardSkinIdsCore(
        AccountStore.Account acc,
        AccountStore accounts,
        IEnumerable<string>? manualCardSkinIds,
        CollectibleCatalogSnapshot catalog)
    {
        var prefs = accounts.GetFoilSkinPreferences(acc);
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (manualCardSkinIds != null)
        {
            foreach (string raw in manualCardSkinIds)
            {
                string sanitized = SanitizeLoadoutSlotValue(raw, "card_skin", null, catalog);
                if (!string.IsNullOrEmpty(sanitized) && seen.Add(sanitized))
                    result.Add(sanitized);
            }
        }

        if (prefs.AutoEquipAllFoilSkins)
        {
            if (prefs.UnlockAllFoilCardSkins)
            {
                var allFoils = catalog.WhitelistedCardSkinNormIds;
                for (int i = 0; i < allFoils.Length; i++)
                {
                    if (seen.Add(allFoils[i]))
                        result.Add(allFoils[i]);
                }
            }
            else
            {
                var opened = accounts.GetOpenedCardSkinIds(acc);
                for (int i = 0; i < opened.Count; i++)
                {
                    string sanitized = SanitizeLoadoutSlotValue(opened[i], "card_skin", null, catalog);
                    if (!string.IsNullOrEmpty(sanitized) && seen.Add(sanitized))
                        result.Add(sanitized);
                }
            }
        }

        return result.ToArray();
    }

    /// <summary>供单测或内部调用直接获取当前账号全英雄配装快照。</summary>
    public static HeroLoadoutsResponseDto BuildEffectiveHeroLoadoutsResponse(
        AccountStore.Account acc,
        AccountStore accounts,
        GameDataRepository? repo = null)
        => BuildHeroLoadoutsResponse(acc, accounts, GetCollectibleCatalog(repo));

    private static Guid[] GetOwnedCollectionGuids(AccountStore.Account acc, AccountStore accounts, CollectibleCatalogSnapshot snap)
    {
        var opened = accounts.GetOpenedCardSkinIds(acc);
        var foilPrefs = accounts.GetFoilSkinPreferences(acc);
        bool unlockNonCards = IsUnlockAllNonCardSkinsEnabled();
        bool unlockAllFoils = foilPrefs.UnlockAllFoilCardSkins;

        if (opened.Count == 0 && !unlockAllFoils)
            return unlockNonCards ? snap.NonCardSkinGuids : Array.Empty<Guid>();

        var set = unlockNonCards ? new HashSet<Guid>(snap.NonCardSkinGuids) : new HashSet<Guid>();
        if (unlockAllFoils)
        {
            for (int i = 0; i < snap.WhitelistedCardSkinGuids.Length; i++)
                set.Add(snap.WhitelistedCardSkinGuids[i]);
        }
        foreach (string sid in opened)
        {
            if (snap.ByNormalizedId.TryGetValue(sid, out var entry) &&
                entry.InClientWhitelist &&
                Guid.TryParseExact(sid, "N", out var g))
            {
                set.Add(g);
            }
        }
        return set.ToArray();
    }

    internal static string CanonicalizeCollectibleSlotType(string? rawType)
    {
        return (rawType ?? "").Trim().ToLowerInvariant() switch
        {
            "hero_skin" or "heroskin" or "heroskins" => "hero_skin",
            "board" or "boards" => "board",
            "carpet" or "carpets" => "carpet",
            "card_back" or "cardback" or "cardbacks" => "card_back",
            "toy" or "toys" => "toy",
            "stash" or "stashes" => "stash",
            "bank" or "banks" => "bank",
            "album" or "albums" => "album",
            "card_skin" or "cardskin" or "cardskins" => "card_skin",
            _ => "",
        };
    }

    /// <summary>问题 #4：仅供战内变身演出、严禁玩家/对手装备的内部英雄形态皮肤黑名单（规范化无横杠小写）。</summary>
    public const string KarnokBeastFormNonEquippableSkinNormId = "a416f9477a147134cb1274f1c402bcd6";

    /// <summary>21.1 catalog.bin 缺失 32 位 GUID SkinAssetDataSO Location 的残缺皮肤黑名单（下发必抛 Addressables InvalidKeyException）。</summary>
    public const string MissingAssetPyg10bSkinNormId = "3809c54a2d55af7409434dfa8b0c1631";
    public const string MissingAssetJul08bSkinNormId = "638754a03b5816f46a8e905815e8800a";

    private static readonly HashSet<string> BlockedHeroSkinNormIds = new(StringComparer.OrdinalIgnoreCase)
    {
        KarnokBeastFormNonEquippableSkinNormId,
        MissingAssetPyg10bSkinNormId,
        MissingAssetJul08bSkinNormId,
    };

    /// <summary>判定指定藏品 ID 是否属于严禁装备/下发的英雄皮肤黑名单（含战内变身形态与 21.1 缺失 Addressables 资源的残缺皮肤）。</summary>
    public static bool IsBlockedNonEquippableHeroSkinId(string? collectibleId)
    {
        string norm = AccountStore.NormalizeCollectibleId(collectibleId);
        return !string.IsNullOrEmpty(norm) && BlockedHeroSkinNormIds.Contains(norm);
    }

    /// <summary>判定藏品条目是否为不可装备的内部变身英雄皮肤（显式黑名单或 hero_skin 且 InternalName 含 _Creature 变身形态标记）。</summary>
    public static bool IsNonEquippableHeroSkin(string? collectibleId, string? rawType, string? internalName)
    {
        if (IsBlockedNonEquippableHeroSkinId(collectibleId))
            return true;
        if (string.Equals(CanonicalizeCollectibleSlotType(rawType), "hero_skin", StringComparison.Ordinal)
            && !string.IsNullOrWhiteSpace(internalName))
        {
            string name = internalName.Trim();
            if (name.EndsWith("_Creature", StringComparison.OrdinalIgnoreCase)
                || name.Contains("_Creature_", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    public static bool IsCollectibleValidForLoadoutSlot(
        ValidCollectibleEntry? entry,
        string expectedSlotType,
        string? heroId)
    {
        if (entry == null || !entry.InClientWhitelist) return false;
        if (IsNonEquippableHeroSkin(entry.Id, entry.Type, entry.InternalName)) return false;
        string canonicalExpected = CanonicalizeCollectibleSlotType(expectedSlotType);
        string canonicalActual = CanonicalizeCollectibleSlotType(entry.Type);
        if (string.IsNullOrEmpty(canonicalExpected) ||
            !string.Equals(canonicalExpected, canonicalActual, StringComparison.Ordinal))
        {
            return false;
        }

        if (canonicalExpected == "hero_skin" &&
            !string.IsNullOrWhiteSpace(entry.HeroId) &&
            !string.IsNullOrWhiteSpace(heroId) &&
            !string.Equals(entry.HeroId.Trim(), heroId.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    private static string SanitizeLoadoutSlotValue(
        string? rawId,
        string expectedSlotType,
        string? heroId,
        CollectibleCatalogSnapshot catalog)
    {
        string norm = AccountStore.NormalizeCollectibleId(rawId);
        if (string.IsNullOrEmpty(norm)) return "";
        if (IsBlockedNonEquippableHeroSkinId(norm)) return "";
        if (catalog.ByNormalizedId.Count == 0) return norm;
        var entry = FindCollectible(norm, catalog);
        return IsCollectibleValidForLoadoutSlot(entry, expectedSlotType, heroId) ? norm : "";
    }

    private static string? SanitizeEquipLoadoutRequestSlot(
        string? rawId,
        string expectedSlotType,
        string? heroId,
        CollectibleCatalogSnapshot catalog)
    {
        // null 表示本次批量配装未修改该槽位；空串表示显式卸下回默认；非法/非白名单/错槽位/跨英雄 ID 自动清空回默认
        if (rawId == null) return null;
        if (string.IsNullOrWhiteSpace(rawId)) return "";
        return SanitizeLoadoutSlotValue(rawId, expectedSlotType, heroId, catalog);
    }

    private static HeroLoadoutDto ToHeroLoadoutDto(
        AccountStore.Account acc,
        AccountStore accounts,
        AccountStore.HeroLoadoutState s,
        CollectibleCatalogSnapshot? catalog = null)
    {
        catalog ??= GetCollectibleCatalog(null);
        string heroId = s.HeroId ?? "";
        var sanitizedCardSkins = ResolveEffectiveHeroCardSkinIdsCore(acc, accounts, s.CardSkinIds, catalog);
        return new HeroLoadoutDto
        {
            accountId = acc.AccountId.ToString("N"),
            heroId = heroId,
            boardId = SanitizeLoadoutSlotValue(s.BoardId, "board", heroId, catalog),
            carpetId = SanitizeLoadoutSlotValue(s.CarpetId, "carpet", heroId, catalog),
            cardBackId = SanitizeLoadoutSlotValue(s.CardBackId, "card_back", heroId, catalog),
            toyId = SanitizeLoadoutSlotValue(s.ToyId, "toy", heroId, catalog),
            stashId = SanitizeLoadoutSlotValue(s.StashId, "stash", heroId, catalog),
            bankId = SanitizeLoadoutSlotValue(s.BankId, "bank", heroId, catalog),
            albumId = SanitizeLoadoutSlotValue(s.AlbumId, "album", heroId, catalog),
            heroSkinId = SanitizeLoadoutSlotValue(s.HeroSkinId, "hero_skin", heroId, catalog),
            cardSkinIds = sanitizedCardSkins,
            randomizeLoadout = s.RandomizeLoadout,
        };
    }

    private static HeroLoadoutsResponseDto BuildHeroLoadoutsResponse(
        AccountStore.Account acc,
        AccountStore accounts,
        CollectibleCatalogSnapshot? catalog = null)
    {
        catalog ??= GetCollectibleCatalog(null);
        var states = accounts.GetAllHeroLoadouts(acc, PlayableHeroes.Select(h => h.Id));
        var loadoutDtos = states.Select(s => ToHeroLoadoutDto(acc, accounts, s, catalog)).ToList();
        var primary = loadoutDtos.FirstOrDefault(s => string.Equals(s.heroId, "Vanessa", StringComparison.OrdinalIgnoreCase))
                      ?? loadoutDtos.FirstOrDefault()
                      ?? new HeroLoadoutDto { heroId = "Vanessa" };
        var foilPrefs = accounts.GetFoilSkinPreferences(acc);
        var collectionCardSkinList = new List<string>();
        var collectionCardSkinSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string raw in accounts.GetOpenedCardSkinIds(acc))
        {
            string norm = SanitizeLoadoutSlotValue(raw, "card_skin", null, catalog);
            if (!string.IsNullOrEmpty(norm) && collectionCardSkinSeen.Add(norm))
                collectionCardSkinList.Add(norm);
        }
        if (foilPrefs.UnlockAllFoilCardSkins)
        {
            for (int i = 0; i < catalog.WhitelistedCardSkinNormIds.Length; i++)
            {
                string foilNorm = catalog.WhitelistedCardSkinNormIds[i];
                if (collectionCardSkinSeen.Add(foilNorm))
                    collectionCardSkinList.Add(foilNorm);
            }
        }
        return new HeroLoadoutsResponseDto
        {
            loadouts = loadoutDtos,
            collection = new CollectionLoadoutDto
            {
                accountId = acc.AccountId.ToString("N"),
                boardId = primary.boardId ?? "",
                carpetId = primary.carpetId ?? "",
                cardBackId = primary.cardBackId ?? "",
                toyId = primary.toyId ?? "",
                stashId = primary.stashId ?? "",
                bankId = primary.bankId ?? "",
                albumId = primary.albumId ?? "",
                heroSkinIds = loadoutDtos.Select(s => s.heroSkinId).Where(x => !string.IsNullOrEmpty(x)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                cardSkinIds = collectionCardSkinList.ToArray(),
            },
        };
    }

    private static WalletDto BuildWallet(AccountStore.Account acc, AccountStore accounts) => new()
    {
        AccountId = acc.AccountId,
        Gems = accounts.GetGems(acc),
        RankedVouchers = 999999,
        DailyRankedVouchers = 999999,
    };

    private static AccountSummaryDto BuildAccountSummary(
        AccountStore.Account acc,
        AccountStore accounts,
        CollectibleCatalogSnapshot? catalog = null,
        bool? hasDailySpecials = null)
    {
        var (dateKey, _) = GetDailySpecialWindowUtc();
        bool viewed = accounts.HasViewedDailySpecialToday(acc, dateKey);
        if (!viewed)
        {
            bool anySpecials = hasDailySpecials
                ?? (catalog == null || BuildDailySpecialsForAccount(acc, accounts, catalog, out _) != null);
            if (!anySpecials)
                viewed = true;
        }

        return new AccountSummaryDto
        {
            UserName = acc.Username,
            Username = acc.Username,
            Email = ResolveAccountEmail(acc),
            IsEmailVerified = true,
            AccountId = acc.AccountId,
            CountryCode = "CN",
            HasViewedDailySpecial = viewed,
        };
    }

    /// <summary>根据购买数量计算宝箱商店所需宝石总额（命中标准礼包按折扣价，其余按单箱基准价结算）。</summary>
    public static int ResolveChestStoreGemCost(int quantity)
    {
        if (quantity <= 0) return 0;
        for (int i = 0; i < OfficialChestStoreBundles.Length; i++)
        {
            if (OfficialChestStoreBundles[i].quantity == quantity)
                return OfficialChestStoreBundles[i].gemCost;
        }
        return checked(quantity * ChestUnitGemCost);
    }

    /// <summary>返回当前可进入收藏者每日特惠商店的全部候选藏品规范化 ID 列表（仅含客户端白名单且允许上架藏品）。</summary>
    public static IReadOnlyList<string> GetDailySpecialCandidateIds(GameDataRepository? repo = null)
    {
        var catalog = GetCollectibleCatalog(repo);
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (entry, _, normId) in catalog.AllGuidEntries)
        {
            if (entry == null || !entry.InClientWhitelist || !entry.InStore)
                continue;
            if (seen.Add(normId))
                result.Add(normId);
        }
        return result;
    }

    private static (string DateKey, DateTime ExpiresAtUtc) GetDailySpecialWindowUtc(DateTime? utcNow = null)
    {
        DateTime now = (utcNow ?? DateTime.UtcNow).ToUniversalTime();
        DateTime dayStart = new DateTime(now.Year, now.Month, now.Day, 0, 0, 0, DateTimeKind.Utc);
        return (dayStart.ToString("yyyy-MM-dd"), dayStart.AddDays(1));
    }

    private static (int GemCost, float Price) ResolveDailySpecialPrice(string? rarity)
    {
        return (rarity ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "legendary" => (2500, 24.99f),
            "diamond"   => (1500, 14.99f),
            "gold"      => (1000, 9.99f),
            "silver"    => (500,  4.99f),
            _           => (250,  2.49f),
        };
    }

    private static DailySpecialCollectibleType ResolveDailyCollectibleType(ValidCollectibleEntry entry)
        => entry.IsFoundInChests
            ? DailySpecialCollectibleType.Chest
            : DailySpecialCollectibleType.Season;

    private static (ulong RankKey, int RawListingId) ComputeDailySpecialSlotHash(Guid accountId, string dateKey, string normId)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes($"daily-special:{accountId:N}:{dateKey}:{normId}"));
        ulong rankKey = BitConverter.ToUInt64(hash, 0);
        int rawId = (int)(BitConverter.ToUInt32(hash, 8) & 0x7FFF_FFFFu);
        if (rawId <= 0) rawId = 1;
        return (rankKey, rawId);
    }

    /// <summary>
    /// 为指定账号生成当日 UTC 有效的收藏者每日特惠列表（含次日零点 UTC ExpiresAt）：
    /// - 严格筛选客户端白名单内允许上架且尚未拥有的藏品（同时保留当日已购槽位以显示已购状态并支撑防重购校验）；
    /// - 当账号已拥有全部候选藏品且当日无可展示项时返回 null，由调用方严格输出 HTTP 204 NoContent（Bootstrap 侧输出 null）。
    /// </summary>
    private static DailySpecialsDto? BuildDailySpecialsForAccount(
        AccountStore.Account acc,
        AccountStore accounts,
        CollectibleCatalogSnapshot catalog,
        out string dateKey,
        DateTime? utcNow = null)
    {
        var (resolvedDateKey, expiresAtUtc) = GetDailySpecialWindowUtc(utcNow);
        dateKey = resolvedDateKey;

        if (catalog.AllGuidEntries.Count == 0)
            return null;

        bool unlockNonCards = IsUnlockAllNonCardSkinsEnabled();
        var ownedNormIds = new HashSet<string>(accounts.GetOpenedCardSkinIds(acc), StringComparer.OrdinalIgnoreCase);
        if (unlockNonCards)
        {
            foreach (string nonCardNorm in catalog.NonCardSkinNormIds)
                ownedNormIds.Add(nonCardNorm);
        }

        var purchasedToday = accounts.GetDailySpecialPurchasedIds(acc, dateKey);
        bool hasViewedToday = accounts.HasViewedDailySpecialToday(acc, dateKey);

        var eligible = new List<(ValidCollectibleEntry Entry, Guid ParsedGuid, string NormId, bool IsPurchasedToday, ulong RankKey, int RawListingId)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (entry, parsedGuid, normId) in catalog.AllGuidEntries)
        {
            if (entry == null || !entry.InClientWhitelist || !entry.InStore)
                continue;
            if (!seen.Add(normId))
                continue;

            bool isPurchasedToday = purchasedToday.Contains(normId);
            if (!isPurchasedToday && ownedNormIds.Contains(normId))
                continue;

            var (rankKey, rawListingId) = ComputeDailySpecialSlotHash(acc.AccountId, dateKey, normId);
            eligible.Add((entry, parsedGuid, normId, isPurchasedToday, rankKey, rawListingId));
        }

        if (eligible.Count == 0)
            return null;

        // 按账号 + 当日 UTC 日期的确定性哈希排序，确保同日刷新/重启列表与 ListingID 稳定不变
        eligible.Sort((a, b) =>
        {
            int cmp = a.RankKey.CompareTo(b.RankKey);
            return cmp != 0 ? cmp : string.Compare(a.NormId, b.NormId, StringComparison.OrdinalIgnoreCase);
        });

        int takeCount = Math.Min(DailySpecialSlotCount, eligible.Count);
        var usedListingIds = new HashSet<int>();
        var listings = new DailySpecialListingDto[takeCount];

        for (int i = 0; i < takeCount; i++)
        {
            var item = eligible[i];
            int listingId = item.RawListingId;
            while (!usedListingIds.Add(listingId))
            {
                listingId = listingId == int.MaxValue ? 1 : listingId + 1;
            }

            var (gemCost, price) = ResolveDailySpecialPrice(item.Entry.Rarity);
            listings[i] = new DailySpecialListingDto
            {
                SlotNumber = i + 1,
                ListingID = listingId,
                CollectionItemID = item.ParsedGuid.ToString("D"),
                CollectionItemName = string.IsNullOrWhiteSpace(item.Entry.Name) ? item.Entry.InternalName : item.Entry.Name,
                GemCost = gemCost,
                Price = price,
                HasViewed = hasViewedToday,
                IsPurchased = item.IsPurchasedToday,
                CollectibleType = ResolveDailyCollectibleType(item.Entry),
            };
        }

        return new DailySpecialsDto
        {
            Listings = listings,
            ExpiresAt = expiresAtUtc.ToString("O"),
        };
    }

    /// <summary>处理收藏者每日特惠宝石购买：校验鉴权/商品有效性/重复购买/宝石余额，原子扣钻入库并返回标准 StateDelta。</summary>
    private static IResult HandlePurchaseDailySpecialWithGems(
        string listingId,
        HttpContext ctx,
        AccountStore accounts,
        CollectibleCatalogSnapshot catalog)
    {
        var auth = AccountAuthResolver.Resolve(ctx, accounts, requireAuth: true);
        if (!auth.IsAuthenticated) return AccountAuthResolver.ErrorResult(auth, Json);
        var acc = auth.Account!;

        if (!int.TryParse(listingId, out int parsedListingId) || parsedListingId <= 0)
        {
            return Results.Json(new
            {
                error = "无效的每日特惠商品编号。",
                code = "TN-1010302",
                errorCode = "TN-1010302",
                listingId,
            }, Json, statusCode: StatusCodes.Status400BadRequest);
        }

        string rawCollectibleType = ctx.Request.Query["collectibleType"].ToString();
        if (!string.IsNullOrWhiteSpace(rawCollectibleType) &&
            (!Enum.TryParse<DailySpecialCollectibleType>(rawCollectibleType, ignoreCase: true, out var parsedType) ||
             !Enum.IsDefined(typeof(DailySpecialCollectibleType), parsedType)))
        {
            return Results.Json(new
            {
                error = "无效的每日特惠藏品类型参数。",
                code = "TN-1010302",
                errorCode = "TN-1010302",
                collectibleType = rawCollectibleType,
            }, Json, statusCode: StatusCodes.Status400BadRequest);
        }

        var daily = BuildDailySpecialsForAccount(acc, accounts, catalog, out string dateKey);
        var listing = daily?.Listings.FirstOrDefault(x => x.ListingID == parsedListingId);
        if (listing == null)
        {
            return Results.Json(new
            {
                error = "该每日特惠商品不存在或已过期。",
                code = "TN-1010302",
                errorCode = "TN-1010302",
                listingId = parsedListingId,
            }, Json, statusCode: StatusCodes.Status404NotFound);
        }

        if (listing.IsPurchased)
        {
            return Results.Json(new
            {
                error = "该每日特惠藏品今日已购买，请勿重复购买。",
                code = "TN-1010301",
                errorCode = "TN-1010301",
                listingId = parsedListingId,
            }, Json, statusCode: StatusCodes.Status409Conflict);
        }

        if (!Guid.TryParse(listing.CollectionItemID, out var itemGuid) || itemGuid == Guid.Empty)
        {
            return Results.Json(new
            {
                error = "每日特惠藏品标识异常，无法完成购买。",
                code = "TN-1010302",
                errorCode = "TN-1010302",
                listingId = parsedListingId,
            }, Json, statusCode: StatusCodes.Status400BadRequest);
        }

        string normId = itemGuid.ToString("N");
        bool alreadyOwnedByDefaultPool = IsUnlockAllNonCardSkinsEnabled() && catalog.NonCardSkinNormIds.Contains(normId);

        var purchase = accounts.TryPurchaseDailySpecial(
            acc,
            listing.CollectionItemID,
            listing.GemCost,
            dateKey,
            alreadyOwnedByDefaultPool);

        if (!purchase.Ok)
        {
            return purchase.FailReason switch
            {
                AccountStore.StorePurchaseFailReason.AlreadyPurchased => Results.Json(new
                {
                    error = "您已拥有该藏品，无需重复购买。",
                    code = "TN-1010301",
                    errorCode = "TN-1010301",
                    listingId = parsedListingId,
                }, Json, statusCode: StatusCodes.Status409Conflict),
                AccountStore.StorePurchaseFailReason.InsufficientGems => Results.Json(new
                {
                    error = $"宝石余额不足，需要 {listing.GemCost} 宝石，当前仅有 {purchase.RemainingGems} 宝石。",
                    code = "TN-40001",
                    errorCode = "TN-40001",
                    requiredGems = listing.GemCost,
                    currentGems = purchase.RemainingGems,
                }, Json, statusCode: StatusCodes.Status400BadRequest),
                _ => Results.Json(new
                {
                    error = "每日特惠购买参数无效。",
                    code = "TN-1010302",
                    errorCode = "TN-1010302",
                }, Json, statusCode: StatusCodes.Status400BadRequest),
            };
        }

        return Results.Json(new AppPurchaseDailySpecialResponseDto
        {
            CollectionItemId = itemGuid.ToString("D"),
            PurchaseAmount = listing.GemCost,
            PurchaseDate = DateTime.UtcNow,
            State = new StateDeltaResponseDto
            {
                Wallet = BuildWallet(acc, accounts),
                CollectionItemsAdded = new[] { itemGuid },
                DailySpecialPurchased = new DailySpecialPurchasedDeltaDto
                {
                    ListingId = listing.ListingID,
                    CollectibleType = listing.CollectibleType,
                },
            },
        }, Json);
    }

    /// <summary>处理宝箱商店宝石购买：校验鉴权、数量范围与宝石余额，按标准礼包阶梯价原子扣钻并入库未开宝箱。</summary>
    private static async Task<IResult> HandleStorePurchaseChestsAsync(
        HttpContext ctx,
        AccountStore accounts,
        int currentSeasonId)
    {
        var auth = AccountAuthResolver.Resolve(ctx, accounts, requireAuth: true);
        if (!auth.IsAuthenticated) return AccountAuthResolver.ErrorResult(auth, Json);
        var acc = auth.Account!;

        string raw = await ReadBoundedBodyAsync(ctx, 4 * 1024);
        if (!TryExtractRequestedChestQuantity(raw, out int qty))
        {
            return Results.Json(new
            {
                error = $"购买宝箱数量必须为 1 到 {MaxChestStorePurchaseQuantity} 之间的整数。",
                code = "INVALID_QUANTITY",
            }, Json, statusCode: StatusCodes.Status400BadRequest);
        }

        int gemCost = ResolveChestStoreGemCost(qty);
        var purchase = accounts.TryPurchaseStoreChests(acc, qty, gemCost);
        if (!purchase.Ok)
        {
            if (purchase.FailReason == AccountStore.StorePurchaseFailReason.InsufficientGems)
            {
                return Results.Json(new
                {
                    error = $"宝石余额不足，购买 {qty} 个宝箱需要 {gemCost} 宝石，当前仅有 {purchase.RemainingGems} 宝石。",
                    code = "TN-40001",
                    errorCode = "TN-40001",
                    requiredGems = gemCost,
                    currentGems = purchase.RemainingGems,
                }, Json, statusCode: StatusCodes.Status400BadRequest);
            }

            return Results.Json(new
            {
                error = "宝箱购买参数无效。",
                code = "INVALID_PURCHASE",
            }, Json, statusCode: StatusCodes.Status400BadRequest);
        }

        return Results.Json(new AppStorePurchaseChestsResponseDto
        {
            accountId = acc.AccountId,
            cost = new ClientChestCurrencyDto { CurrencyType = "Gem", Amount = gemCost },
            State = new StateDeltaResponseDto
            {
                Wallet = BuildWallet(acc, accounts),
                BundledChestsGranted = new BundledChestsGrantDto { count = qty, seasonId = currentSeasonId },
            },
        }, Json);
    }

    private static bool TryExtractRequestedChestQuantity(string raw, out int quantity)
    {
        quantity = 1;
        if (string.IsNullOrWhiteSpace(raw))
            return true;

        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return false;

            foreach (string key in new[] { "quantity", "Quantity", "count", "Count" })
            {
                if (doc.RootElement.TryGetProperty(key, out var prop))
                {
                    if (prop.ValueKind != JsonValueKind.Number || !prop.TryGetInt32(out int parsed))
                        return false;
                    if (parsed < 1 || parsed > MaxChestStorePurchaseQuantity)
                        return false;
                    quantity = parsed;
                    return true;
                }
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static UnopenedChestsDto BuildUnopenedChests(AccountStore.Account acc, AccountStore accounts) => new()
    {
        bundledUnopenedCount = accounts.GetUnopenedChestCount(acc),
        legacyChests = Array.Empty<ChestResponseDto>(),
    };

    private static ChestDropRatesResponseDto BuildDropRates(int seasonId) => new()
    {
        seasonId = seasonId,
        itemRarities = new object[]
        {
            new { rarity = "Bronze", rate = 55 },
            new { rarity = "Silver", rate = 25 },
            new { rarity = "Gold", rate = 13 },
            new { rarity = "Diamond", rate = 5 },
            new { rarity = "Legendary", rate = 2 },
        },
        currencies = new object[]
        {
            new { currencyType = "Gem", amount = 50, rate = 100 },
        },
        bonuses = Array.Empty<object>(),
        lootTables = new Dictionary<string, object[]>(),
    };

    /// <summary>
    /// 按官方公示掉率权重（Bronze 55% / Silver 25% / Gold 13% / Diamond 5% / Legendary 2%）从严格过滤
    /// <see cref="ValidCollectibleEntry.IsFoundInChests"/> == true 的宝箱池中分桶抽取 1 件藏品。
    /// </summary>
    public static (ValidCollectibleEntry Entry, Guid ParsedGuid, string NormId, bool IsDuplicate)? RollChestCollectible(
        IReadOnlyList<(ValidCollectibleEntry Entry, Guid ParsedGuid, string NormId)> candidatePool,
        IReadOnlySet<string>? ownedNormalizedIds = null,
        Random? rng = null,
        bool preferUnowned = true)
    {
        if (candidatePool == null || candidatePool.Count == 0)
            return null;

        rng ??= Random.Shared;
        var allBuckets = new Dictionary<string, List<(ValidCollectibleEntry Entry, Guid ParsedGuid, string NormId)>>(StringComparer.OrdinalIgnoreCase);
        var unownedBuckets = new Dictionary<string, List<(ValidCollectibleEntry Entry, Guid ParsedGuid, string NormId)>>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < candidatePool.Count; i++)
        {
            var item = candidatePool[i];
            if (item.Entry == null || !item.Entry.IsFoundInChests) continue;

            string rarity = string.IsNullOrWhiteSpace(item.Entry.Rarity) ? "Bronze" : item.Entry.Rarity;
            if (!allBuckets.TryGetValue(rarity, out var allList))
            {
                allList = new List<(ValidCollectibleEntry, Guid, string)>();
                allBuckets[rarity] = allList;
            }
            allList.Add(item);

            bool owned = ownedNormalizedIds != null && ownedNormalizedIds.Contains(item.NormId);
            if (!owned)
            {
                if (!unownedBuckets.TryGetValue(rarity, out var unownedList))
                {
                    unownedList = new List<(ValidCollectibleEntry, Guid, string)>();
                    unownedBuckets[rarity] = unownedList;
                }
                unownedList.Add(item);
            }
        }

        if (allBuckets.Count == 0)
            return null;

        static (ValidCollectibleEntry Entry, Guid ParsedGuid, string NormId)? PickWeightedFromBuckets(
            Dictionary<string, List<(ValidCollectibleEntry Entry, Guid ParsedGuid, string NormId)>> buckets,
            Random random)
        {
            int totalWeight = 0;
            for (int i = 0; i < OfficialChestRarityWeights.Length; i++)
            {
                var (rarity, weight) = OfficialChestRarityWeights[i];
                if (weight > 0 && buckets.TryGetValue(rarity, out var list) && list.Count > 0)
                    totalWeight += weight;
            }

            if (totalWeight > 0)
            {
                int roll = random.Next(totalWeight);
                int acc = 0;
                for (int i = 0; i < OfficialChestRarityWeights.Length; i++)
                {
                    var (rarity, weight) = OfficialChestRarityWeights[i];
                    if (weight <= 0 || !buckets.TryGetValue(rarity, out var list) || list.Count == 0)
                        continue;
                    acc += weight;
                    if (roll < acc)
                        return list[random.Next(list.Count)];
                }
            }

            // 兜底：存在未知稀有度名时等权抽取
            var fallback = buckets.Values.SelectMany(v => v).ToList();
            return fallback.Count > 0 ? fallback[random.Next(fallback.Count)] : null;
        }

        if (preferUnowned && unownedBuckets.Count > 0)
        {
            var pick = PickWeightedFromBuckets(unownedBuckets, rng);
            if (pick.HasValue)
                return (pick.Value.Entry, pick.Value.ParsedGuid, pick.Value.NormId, IsDuplicate: false);
        }

        var rawPick = PickWeightedFromBuckets(allBuckets, rng);
        if (!rawPick.HasValue) return null;
        bool isDup = ownedNormalizedIds != null && ownedNormalizedIds.Contains(rawPick.Value.NormId);
        return (rawPick.Value.Entry, rawPick.Value.ParsedGuid, rawPick.Value.NormId, IsDuplicate: isDup);
    }

    /// <summary>
    /// 赛季通行证「一键领取」响应构造桩（P2-2 防误用提醒：当前全 50 档奖励均为 EmptyReward()，本方法仅为只读状态回显，不落盘已领档位也不发放资产；
    /// 后续若接入真实奖励，必须先在持久化层原子记录已领档位再发奖，杜绝重复刷奖）。
    /// </summary>
    internal static AppClaimAllRewardsResponseDto BuildClaimAllSeasonRewardsResponse(
        AccountStore.Account acc,
        AccountStore accounts,
        int seasonId)
    {
        int resolvedSeasonId = seasonId > 0 ? seasonId : 2;
        return new AppClaimAllRewardsResponseDto
        {
            State = new StateDeltaResponseDto
            {
                Wallet = BuildWallet(acc, accounts),
                SeasonTrackProgression = BuildSeasonTrackProgressionDto(acc, accounts, resolvedSeasonId),
            },
        };
    }

    internal static ChestOpenSummaryDto BuildChestOpenSummary(
        IReadOnlyList<AccountStore.ChestOpenDraw> draws,
        int remainingChests,
        int totalGems,
        IReadOnlyDictionary<string, ValidCollectibleEntry>? catalogByNormalizedId)
    {
        var rarityCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["Bronze"] = 0,
            ["Silver"] = 0,
            ["Gold"] = 0,
            ["Diamond"] = 0,
            ["Legendary"] = 0,
        };

        var newItems = new List<ChestOpenSummaryItemDto>();
        var addedIds = new List<string>();
        var seenAdded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int duplicateCount = 0;
        int gemsAwarded = 0;

        for (int i = 0; i < draws.Count; i++)
        {
            var d = draws[i];
            ValidCollectibleEntry? entry = null;
            if (catalogByNormalizedId != null && !string.IsNullOrEmpty(d.NormalizedId))
            {
                catalogByNormalizedId.TryGetValue(d.NormalizedId, out entry);
            }

            string rarity = string.IsNullOrWhiteSpace(entry?.Rarity) ? "Bronze" : entry.Rarity;
            rarityCounts[rarity] = rarityCounts.TryGetValue(rarity, out int prevCnt) ? prevCnt + 1 : 1;

            if (d.IsDuplicate)
            {
                duplicateCount++;
                gemsAwarded += Math.Max(0, d.GemsAwarded);
            }
            else
            {
                string norm = d.NormalizedId ?? string.Empty;
                if (!string.IsNullOrEmpty(norm) && seenAdded.Add(norm))
                {
                    addedIds.Add(norm);
                }

                string displayName = !string.IsNullOrWhiteSpace(entry?.Name)
                    ? entry.Name
                    : (!string.IsNullOrWhiteSpace(entry?.InternalName) ? entry.InternalName : d.CollectibleGuid.ToString("D"));
                string itemType = !string.IsNullOrWhiteSpace(entry?.Type)
                    ? entry.Type
                    : (d.IsCardSkin ? "card_skin" : "collectible");

                newItems.Add(new ChestOpenSummaryItemDto
                {
                    id = d.CollectibleGuid.ToString("D"),
                    normalizedId = norm,
                    name = displayName,
                    type = itemType,
                    rarity = rarity,
                    heroId = entry?.HeroId ?? "",
                    isCardSkin = d.IsCardSkin,
                });
            }
        }

        return new ChestOpenSummaryDto
        {
            openedCount = draws.Count,
            remainingChests = Math.Max(0, remainingChests),
            newCount = newItems.Count,
            duplicateCount = duplicateCount,
            gemsAwarded = gemsAwarded,
            totalGems = Math.Max(0, totalGems),
            rarityCounts = rarityCounts,
            addedCollectionIds = addedIds.ToArray(),
            newItems = newItems.ToArray(),
        };
    }

    private static async Task<IResult> HandleOpenChestsAsync(
        HttpContext ctx,
        AccountStore accounts,
        CollectibleCatalogSnapshot snap,
        int currentSeasonId)
    {
        var auth = AccountAuthResolver.Resolve(ctx, accounts, requireAuth: true);
        if (!auth.IsAuthenticated) return AccountAuthResolver.ErrorResult(auth, Json);
        var acc = auth.Account!;

        string raw = await ReadBoundedBodyAsync(ctx, 8 * 1024);
        int requested = ExtractOpenChestCount(raw);
        var requestedLegacyChestIds = ExtractRequestedChestIds(raw);
        int effectiveSeasonId = Math.Max(1, currentSeasonId);

        // P1-03：严格使用 IsFoundInChests == true 的宝箱可开池（彻底排除 561 张非宝箱皮肤与全部非宝箱限定藏品）
        var chestPool = snap.ChestEntries;
        if (chestPool.Count == 0)
        {
            return Results.Json(new { error = "宝箱奖池暂不可用，请稍后重试。" }, Json, statusCode: 400);
        }

        bool unlockAllNonCards = IsUnlockAllNonCardSkinsEnabled();
        var (ok, draws, remainingChests, totalGems) = accounts.TryOpenChests(acc, requested, ownedOpenedIds =>
        {
            var effectiveOwned = new HashSet<string>(ownedOpenedIds, StringComparer.OrdinalIgnoreCase);
            if (unlockAllNonCards)
            {
                foreach (string nonCardNorm in snap.NonCardSkinNormIds)
                    effectiveOwned.Add(nonCardNorm);
            }

            var rolled = RollChestCollectible(chestPool, effectiveOwned, Random.Shared, preferUnowned: true);
            if (rolled.HasValue)
            {
                bool isCardSkin = string.Equals(rolled.Value.Entry.Type, "card_skin", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(rolled.Value.Entry.Type, "CardSkin", StringComparison.OrdinalIgnoreCase);
                return new AccountStore.ChestOpenDraw(
                    rolled.Value.ParsedGuid,
                    rolled.Value.NormId,
                    IsCardSkin: isCardSkin,
                    IsDuplicate: rolled.Value.IsDuplicate,
                    GemsAwarded: rolled.Value.IsDuplicate ? 50 : 0);
            }

            var fallback = chestPool[Random.Shared.Next(chestPool.Count)];
            return new AccountStore.ChestOpenDraw(fallback.ParsedGuid, fallback.NormId, IsCardSkin: false, IsDuplicate: true, GemsAwarded: 50);
        });

        if (!ok || draws.Count == 0)
        {
            return Results.Json(new { error = "当前没有可开启的宝箱。" }, Json, statusCode: 400);
        }

        var now = DateTime.UtcNow;
        var chests = draws.Select((d, idx) => new ClientChestOpenResponseDto
        {
            id = idx < requestedLegacyChestIds.Length ? requestedLegacyChestIds[idx] : Guid.NewGuid(),
            ownerId = acc.AccountId,
            seasonId = effectiveSeasonId,
            collectionItemId = d.CollectibleGuid,
            openedAt = now,
            isDuplicate = d.IsDuplicate,
            gemsAwarded = d.GemsAwarded,
            currencies = d.IsDuplicate
                ? new[] { new ClientChestCurrencyDto { CurrencyType = "Gem", Amount = d.GemsAwarded } }
                : Array.Empty<ClientChestCurrencyDto>(),
            children = Array.Empty<Guid>(),
            awardedChildChest = false,
        }).ToArray();

        var addedGuids = draws
            .Where(d => !d.IsDuplicate)
            .Select(d => d.CollectibleGuid)
            .Distinct()
            .ToArray();

        var removedLegacyIds = requestedLegacyChestIds.Length > 0
            ? requestedLegacyChestIds.Take(draws.Count).ToArray()
            : null;

        var summary = BuildChestOpenSummary(draws, remainingChests, totalGems, snap.ByNormalizedId);

        return Results.Json(new AppOpenChestsResponseDto
        {
            Chests = chests,
            State = new StateDeltaResponseDto
            {
                Wallet = BuildWallet(acc, accounts),
                CollectionItemsAdded = addedGuids,
                ChestsRemoved = removedLegacyIds,
            },
            summary = summary,
            remainingChests = Math.Max(0, remainingChests),
            unopenedChests = BuildUnopenedChests(acc, accounts),
        }, Json);
    }

    public static Guid[] ExtractRequestedChestIds(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return Array.Empty<Guid>();
        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return Array.Empty<Guid>();
            foreach (string key in new[] { "IncludedChestIDs", "includedChestIDs" })
            {
                if (!doc.RootElement.TryGetProperty(key, out var arr) || arr.ValueKind != JsonValueKind.Array)
                    continue;
                var ids = new List<Guid>();
                foreach (var item in arr.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && Guid.TryParse(item.GetString(), out var g) && g != Guid.Empty)
                        ids.Add(g);
                }
                if (ids.Count > 0)
                    return ids.Take(MaxChestOpenBatchCount).ToArray();
            }
        }
        catch { }
        return Array.Empty<Guid>();
    }

    internal static int ExtractOpenChestCount(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return 1;
        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (string key in new[] { "count", "Count", "quantity", "Quantity" })
                {
                    if (doc.RootElement.TryGetProperty(key, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out int v) && v > 0)
                        return Math.Clamp(v, 1, MaxChestOpenBatchCount);
                }
                if (doc.RootElement.TryGetProperty("IncludedChestIDs", out var arr) && arr.ValueKind == JsonValueKind.Array && arr.GetArrayLength() > 0)
                    return Math.Clamp(arr.GetArrayLength(), 1, MaxChestOpenBatchCount);
                if (doc.RootElement.TryGetProperty("includedChestIDs", out var arr2) && arr2.ValueKind == JsonValueKind.Array && arr2.GetArrayLength() > 0)
                    return Math.Clamp(arr2.GetArrayLength(), 1, MaxChestOpenBatchCount);
            }
        }
        catch { }
        return 1;
    }

    private static int ExtractIntProperty(string raw, int defaultVal, params string[] names)
    {
        if (string.IsNullOrWhiteSpace(raw)) return defaultVal;
        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (string n in names)
                {
                    if (doc.RootElement.TryGetProperty(n, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out int v) && v > 0)
                        return v;
                }
            }
        }
        catch { }
        return defaultVal;
    }

    private static RunRewardLevelDto[] BuildRunRewardLevels() => new[]
    {
        new RunRewardLevelDto
        {
            WinThreshold = 4,
            UnrankedChestCount = 1,
            RankedChestCount = 1,
            SubscriptionMultiplier = 2,
            UnrankedCurrencyRewards = Array.Empty<CurrencyDto>(),
            RankedCurrencyRewards = Array.Empty<CurrencyDto>(),
        },
        new RunRewardLevelDto
        {
            WinThreshold = 7,
            UnrankedChestCount = 1,
            RankedChestCount = 2,
            SubscriptionMultiplier = 2,
            UnrankedCurrencyRewards = Array.Empty<CurrencyDto>(),
            RankedCurrencyRewards = Array.Empty<CurrencyDto>(),
        },
        new RunRewardLevelDto
        {
            WinThreshold = 10,
            UnrankedChestCount = 1,
            RankedChestCount = 3,
            SubscriptionMultiplier = 2,
            UnrankedCurrencyRewards = Array.Empty<CurrencyDto>(),
            RankedCurrencyRewards = Array.Empty<CurrencyDto>(),
        },
    };

    private static PostRunBootstrapResponseDto BuildPostRunBootstrap(
        AccountStore.Account acc,
        SessionStore sessions,
        Persistence db,
        AccountStore accounts,
        GameDataRepository? repo,
        ChallengeService? challengeService,
        int curSeasonId)
    {
        return new PostRunBootstrapResponseDto
        {
            wallet = BuildWallet(acc, accounts),
            challenges = challengeService?.GetChallenges(acc.AccountId) ?? new ChallengesDto(),
            profile = new PlayerProfileDto
            {
                AccountId = acc.AccountId,
                Username = acc.Username,
                TitlePrefix = "",
                TitleSuffix = "",
                SeasonRank = BuildRankDto(acc, accounts, curSeasonId),
                ActiveRun = BuildActiveRunDto(acc, sessions, db),
            },
            playerRank = BuildPlayerRankDto(acc, accounts, curSeasonId),
            featureAccess = AllAccess(acc),
            accountSummary = BuildAccountSummary(acc, accounts),
            seasonTrack = BuildSeasonTrack(curSeasonId),
            seasonTrackProgression = BuildSeasonTrackProgressionDto(acc, accounts, curSeasonId),
            chests = BuildUnopenedChests(acc, accounts),
            errors = Array.Empty<object>(),
            hasErrors = false,
        };
    }

    private static BootstrapResponseDto BuildBootstrap(
        AccountStore.Account acc,
        SessionStore sessions,
        Persistence db,
        AccountStore accounts,
        GameDataRepository? repo,
        ChallengeService? challengeService,
        CollectibleCatalogSnapshot catalog,
        int curSeasonId)
    {
        var currentSeason = BuildSeasonDto(curSeasonId, repo);
        var allSeasons = BuildAllSeasonDtos(repo);
        var dailySpecials = BuildDailySpecialsForAccount(acc, accounts, catalog, out _);
        return new BootstrapResponseDto
        {
            serverTime = DateTime.UtcNow,
            account = new BootstrapAccountDto
            {
                summary = BuildAccountSummary(acc, accounts, catalog, hasDailySpecials: dailySpecials != null),
                featureAccess = AllAccess(acc),
            },
            profile = new BootstrapProfileDto
            {
                playerProfile = new PlayerProfileDto
                {
                    AccountId = acc.AccountId,
                    Username = acc.Username,
                    TitlePrefix = "",
                    TitleSuffix = "",
                    SeasonRank = BuildRankDto(acc, accounts, curSeasonId),
                    ActiveRun = BuildActiveRunDto(acc, sessions, db),
                },
            },
            wallet = BuildWallet(acc, accounts),
            playerRank = BuildPlayerRankDto(acc, accounts, curSeasonId),
            season = new BootstrapSeasonDto
            {
                current = currentSeason,
                all = allSeasons,
                track = BuildSeasonTrack(curSeasonId),
                trackProgression = BuildSeasonTrackProgressionDto(acc, accounts, curSeasonId),
            },
            challenges = challengeService?.GetChallenges(acc.AccountId) ?? new ChallengesDto(),
            heroes = new BootstrapHeroesDto
            {
                owned = AllHeroes(),
                listings = BuildHeroListings(acc),
                purchaseListings = new PurchaseHeroListingsDto(),
            },
            collection = new BootstrapCollectionDto
            {
                items = GetOwnedCollectionGuids(acc, accounts, catalog),
                loadouts = BuildHeroLoadoutsResponse(acc, accounts, catalog),
            },
            chests = BuildUnopenedChests(acc, accounts),
            marketplace = new BootstrapMarketplaceDto
            {
                dailySpecials = dailySpecials,
            },
            leaderboard = new LeaderboardPositionDto(),
            pendingRewards = Array.Empty<object>(),
            runRewardLevels = BuildRunRewardLevels().Cast<object>().ToArray(),
            errors = Array.Empty<object>(),
            hasErrors = false,
        };
    }
}
