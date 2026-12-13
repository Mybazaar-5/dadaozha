using System.Net;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Net.Http.Headers;
using BazaarCore.Data;
using BazaarServer.Accounts;
using BazaarServer.Game;
using BazaarServer.Planner;
using BazaarServer.TempoNet;

namespace BazaarServer.Endpoints;

/// <summary>
/// 账号级本地偏好端点（PC BazaarLauncher 原版设置 / PC Hub / 安卓原生设置与启动大厅统一对接）：
/// - <c>GET  /api/account/local-rank</c> / <c>POST /api/account/local-rank</c>：本地段位查询、展示开关与重置；
/// - <c>GET  /api/account/foil-skins</c> / <c>POST /api/account/foil-skins</c>：全 1,241 张闪卡一键解锁/自动装备开关。
/// 鉴权遵循统一鉴权与本地回环免密逻辑（严禁在非回环请求仅凭 X-Account-Id 冒充他人，严禁绕过无效 Bearer Token）。
/// </summary>
public static class AccountPreferencesEndpoints
{
    private const int MaxBodyBytes = 8 * 1024;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public sealed class UpdateLocalRankRequest
    {
        public bool? DisplayEnabled { get; set; }
        public bool? Reset { get; set; }
    }

    public sealed class UpdateFoilSkinsRequest
    {
        public bool? UnlockAllFoilCardSkins { get; set; }
        public bool? AutoEquipAllFoilSkins { get; set; }
        public bool? EquipAll { get; set; }
        public bool? UnequipAll { get; set; }
    }

    public static void Map(WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var accounts = app.Services.GetRequiredService<AccountStore>();
        var plannerSessions = app.Services.GetService<PlannerSessionStore>();
        var sessions = app.Services.GetService<SessionStore>();
        var repo = app.Services.GetService<GameDataRepository>();

        // ── 1. GET /api/account/local-rank ───────────────────────────────────
        app.MapGet("/api/account/local-rank", (HttpContext ctx) =>
        {
            if (!TryResolveAccount(ctx, accounts, plannerSessions, sessions, out var acc, out var err))
                return err!;

            var snap = accounts.GetLocalRankSnapshot(acc!);
            ctx.Response.Headers[HeaderNames.CacheControl] = "no-store";
            return Results.Json(BuildLocalRankResponse(snap), JsonOpts);
        });

        // ── 2. POST /api/account/local-rank ──────────────────────────────────
        app.MapPost("/api/account/local-rank", async (HttpContext ctx) =>
        {
            if (!TryResolveAccount(ctx, accounts, plannerSessions, sessions, out var acc, out var err))
                return err!;

            var (ok, req, parseErr) = await ReadJsonBodyAsync<UpdateLocalRankRequest>(ctx);
            if (!ok) return parseErr!;

            var snap = accounts.UpdateLocalRankSettings(
                acc!,
                displayEnabled: req?.DisplayEnabled,
                reset: req?.Reset == true);
            ctx.Response.Headers[HeaderNames.CacheControl] = "no-store";
            return Results.Json(BuildLocalRankResponse(snap), JsonOpts);
        });

        // ── 3. GET /api/account/foil-skins ───────────────────────────────────
        app.MapGet("/api/account/foil-skins", (HttpContext ctx) =>
        {
            if (!TryResolveAccount(ctx, accounts, plannerSessions, sessions, out var acc, out var err))
                return err!;

            ctx.Response.Headers[HeaderNames.CacheControl] = "no-store";
            return Results.Json(BuildFoilSkinsResponse(acc!, accounts, repo), JsonOpts);
        });

        // ── 4. POST /api/account/foil-skins ──────────────────────────────────
        app.MapPost("/api/account/foil-skins", async (HttpContext ctx) =>
        {
            if (!TryResolveAccount(ctx, accounts, plannerSessions, sessions, out var acc, out var err))
                return err!;

            var (ok, req, parseErr) = await ReadJsonBodyAsync<UpdateFoilSkinsRequest>(ctx);
            if (!ok) return parseErr!;

            accounts.UpdateFoilSkinPreferences(
                acc!,
                unlockAllFoilCardSkins: req?.UnlockAllFoilCardSkins,
                autoEquipAllFoilSkins: req?.AutoEquipAllFoilSkins,
                equipAll: req?.EquipAll == true,
                unequipAll: req?.UnequipAll == true);

            ctx.Response.Headers[HeaderNames.CacheControl] = "no-store";
            return Results.Json(BuildFoilSkinsResponse(acc!, accounts, repo), JsonOpts);
        });
    }

    private static object BuildLocalRankResponse(AccountStore.LocalRankSnapshot snap) => new
    {
        ok = true,
        tier = snap.Tier,
        division = snap.Division,
        rankPoints = snap.RankPoints,
        rating = snap.Rating,
        displayEnabled = snap.DisplayEnabled,
        label = snap.Label,
    };

    private static object BuildFoilSkinsResponse(
        AccountStore.Account acc,
        AccountStore accounts,
        GameDataRepository? repo)
    {
        var prefs = accounts.GetFoilSkinPreferences(acc);
        var (total, owned, opened) = TempoNetEndpoints.GetFoilCardSkinCounts(acc, accounts, repo);
        return new
        {
            ok = true,
            unlockAllFoilCardSkins = prefs.UnlockAllFoilCardSkins,
            autoEquipAllFoilSkins = prefs.AutoEquipAllFoilSkins,
            totalFoilCardSkins = total,
            ownedFoilCardSkins = owned,
            openedFoilCardSkins = opened,
        };
    }

    /// <summary>
    /// 统一鉴权 + 本地回环免密解析：
    /// 1. Bearer Token 永远最高权威（无效即 401，绝不降级）；
    /// 2. X-Planner-Session（网页工作台/安卓端）；
    /// 3. 非严格模式下兼容用户名头（仅限无口令账号，禁止非回环仅凭 X-Account-Id 冒充）；
    /// 4. 非严格模式直连回环（127.0.0.1 / ::1 且无反代头）：无凭证时自动绑定当前活跃本地会话或最近活跃无密账号（兜底 guest）。
    /// </summary>
    public static bool TryResolveAccount(
        HttpContext ctx,
        AccountStore accounts,
        PlannerSessionStore? plannerSessions,
        SessionStore? sessions,
        out AccountStore.Account? account,
        out IResult? errorResult)
    {
        account = null;
        errorResult = null;

        // 1. Authorization: Bearer 优先
        string authHeader = ctx.Request.Headers["Authorization"].ToString().Trim();
        if (!string.IsNullOrEmpty(authHeader))
        {
            var byToken = accounts.FindByAccessToken(authHeader);
            if (byToken != null)
            {
                accounts.TouchActivity(byToken);
                account = byToken;
                return true;
            }
            errorResult = BuildError(StatusCodes.Status401Unauthorized, "INVALID_TOKEN", "登录令牌无效或已过期，请重新登录。");
            return false;
        }

        // 2. X-Planner-Session
        string plannerToken = ctx.Request.Headers["X-Planner-Session"].ToString().Trim();
        if (!string.IsNullOrEmpty(plannerToken) && plannerSessions != null)
        {
            var pAuth = plannerSessions.ResolveAuth(ctx, accounts);
            if (pAuth.IsAuthenticated && pAuth.Principal != null)
            {
                var acc = pAuth.Principal.Account ?? accounts.FindByAccountId(pAuth.Principal.AccountId);
                if (acc != null)
                {
                    accounts.TouchActivity(acc);
                    account = acc;
                    return true;
                }
            }
            errorResult = BuildError(StatusCodes.Status401Unauthorized, "INVALID_PLANNER_SESSION", "会话凭证无效或已过期，请重新登录。");
            return false;
        }

        // 3. 严格模式直接拒绝
        if (AccountAuthResolver.IsStrictAuthEnabled())
        {
            errorResult = BuildError(StatusCodes.Status401Unauthorized, "AUTH_REQUIRED", "当前服务器已开启严格鉴权，请先登录获取有效令牌。");
            return false;
        }

        string claimedAid = ctx.Request.Headers["X-Account-Id"].ToString().Trim();
        if (string.IsNullOrEmpty(claimedAid))
            claimedAid = ctx.Request.Headers["aid"].ToString().Trim();

        string? rawUsername = CustomRuleEndpoints.ResolveUsernameFromHeaders(ctx);
        bool isLoopback = IsDirectLoopbackRequest(ctx);

        // 4. 非回环禁止仅凭 X-Account-Id 冒充
        if (!isLoopback && !string.IsNullOrEmpty(claimedAid) && string.IsNullOrEmpty(rawUsername))
        {
            errorResult = BuildError(StatusCodes.Status401Unauthorized, "ACCOUNT_ID_SPOOF_BLOCKED", "禁止仅凭账号 ID 访问个人设置接口，请先登录获取令牌。");
            return false;
        }

        if (!string.IsNullOrEmpty(rawUsername))
        {
            string cleanName = AccountStore.NormalizeName(rawUsername);
            var existing = accounts.FindByUsername(cleanName);
            if (existing != null && existing.HasSecretProtection)
            {
                errorResult = BuildError(StatusCodes.Status401Unauthorized, "PASSWORD_AUTH_REQUIRED", "该账号已开启口令保护，请使用登录令牌访问。");
                return false;
            }

            var resolved = existing ?? accounts.GetOrCreateByName(cleanName);
            if (!string.IsNullOrEmpty(claimedAid))
            {
                string normClaimed = claimedAid.Replace("-", "").ToLowerInvariant();
                if (!string.Equals(normClaimed, resolved.AccountId.ToString("N"), StringComparison.OrdinalIgnoreCase))
                {
                    errorResult = BuildError(StatusCodes.Status401Unauthorized, "IDENTITY_MISMATCH", "账号标识与用户名不匹配，已拒绝访问。");
                    return false;
                }
            }

            accounts.TouchActivity(resolved);
            account = resolved;
            return true;
        }

        // 5. 本地直连回环免密兜底（PC 原版设置 / Hub / 安卓本机控制台）
        if (isLoopback)
        {
            if (!string.IsNullOrEmpty(claimedAid))
            {
                var byId = accounts.FindByAccountId(claimedAid);
                if (byId != null)
                {
                    if (byId.HasSecretProtection)
                    {
                        errorResult = BuildError(StatusCodes.Status401Unauthorized, "PASSWORD_AUTH_REQUIRED", "该账号已开启口令保护，请使用登录令牌访问。");
                        return false;
                    }
                    accounts.TouchActivity(byId);
                    account = byId;
                    return true;
                }
            }

            // 优先取当前本地唯一活跃游戏会话绑定的账号
            if (sessions != null)
            {
                var liveAcc = sessions.All
                    .Select(s => accounts.FindByAccountId(s.AccountId))
                    .Where(a => a != null && !a.HasSecretProtection)
                    .OrderByDescending(a => a!.LastActiveUtc)
                    .FirstOrDefault();
                if (liveAcc != null)
                {
                    accounts.TouchActivity(liveAcc);
                    account = liveAcc;
                    return true;
                }
            }

            // 其次取最近活跃的非 guest 无密账号
            var recentLocal = accounts.All
                .Where(a => !a.HasSecretProtection && !string.Equals(a.Username, "guest", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(a => a.LastActiveUtc)
                .FirstOrDefault();
            if (recentLocal != null)
            {
                accounts.TouchActivity(recentLocal);
                account = recentLocal;
                return true;
            }

            var fallbackGuest = accounts.GetOrCreateByName("guest");
            accounts.TouchActivity(fallbackGuest);
            account = fallbackGuest;
            return true;
        }

        errorResult = BuildError(StatusCodes.Status401Unauthorized, "AUTH_REQUIRED", "请先登录后再访问个人设置接口。");
        return false;
    }

    private static async Task<(bool Ok, T? Value, IResult? Error)> ReadJsonBodyAsync<T>(HttpContext ctx) where T : class, new()
    {
        if (ctx.Request.Body == null)
            return (true, new T(), null);

        using var ms = new MemoryStream();
        byte[] buf = new byte[4096];
        int total = 0;
        int read;
        while ((read = await ctx.Request.Body.ReadAsync(buf, ctx.RequestAborted).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > MaxBodyBytes)
            {
                return (false, null, BuildError(StatusCodes.Status413PayloadTooLarge, "PAYLOAD_TOO_LARGE", "请求体过大。"));
            }
            ms.Write(buf, 0, read);
        }

        if (total == 0)
            return (true, new T(), null);

        try
        {
            var parsed = JsonSerializer.Deserialize<T>(ms.ToArray(), JsonOpts);
            return (true, parsed ?? new T(), null);
        }
        catch (JsonException)
        {
            return (false, null, BuildError(StatusCodes.Status400BadRequest, "INVALID_JSON", "请求体不是合法 JSON 对象。"));
        }
    }

    private static bool IsDirectLoopbackRequest(HttpContext ctx)
    {
        if (ctx.Request.Headers.ContainsKey("X-Forwarded-For") || ctx.Request.Headers.ContainsKey("X-Real-IP"))
            return false;
        var remoteIp = ctx.Connection.RemoteIpAddress;
        return remoteIp == null || IPAddress.IsLoopback(remoteIp);
    }

    private static IResult BuildError(int statusCode, string code, string messageZh) => Results.Json(new
    {
        ok = false,
        code,
        error = messageZh,
    }, JsonOpts, statusCode: statusCode);
}
