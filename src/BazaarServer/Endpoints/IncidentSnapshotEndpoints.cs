using System.Diagnostics;
using System.Net;
using System.Text.Encodings.Web;
using System.Text.Json;
using BazaarCore.Data;
using BazaarServer.Accounts;
using BazaarServer.Data;
using BazaarServer.Diagnostics;
using BazaarServer.Game;
using BazaarServer.Mods;
using BazaarServer.Planner;
using BazaarServer.Storage;
using Microsoft.Net.Http.Headers;

namespace BazaarServer.Endpoints;

/// <summary>
/// 全要素实战黑匣子取证端点（Layer 2 只读中枢）：
/// <c>GET /api/diagnostics/incident-snapshot?format=text|json&amp;combats=20&amp;flightLimit=40&amp;maxBytes=196608</c>
/// - 遵循统一安全策略：有效 Bearer Token / X-Planner-Session 最高权威（无效立即 401，绝不降级）；
///   非回环未鉴权一律 401；本机直连回环（无反代头）免密开放单机诊断读取；
/// - 非回环多租户请求严格按已鉴权账号哈希隔离活跃对局与最近 20 盘战斗日志，杜绝越权窥探他人盘面；
/// - 全部输出经 <see cref="IncidentSnapshotRedactor"/> 强脱敏与二次自校验，严禁泄露 Token / 密码哈希 / 邮箱 / 非回环私服 IP。
/// </summary>
public static class IncidentSnapshotEndpoints
{
    private static readonly long EndpointMappedTimestamp = Stopwatch.GetTimestamp();

    private static readonly JsonSerializerOptions ErrorJsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static void Map(WebApplication app, RecentCombatDiagStore? combatStoreOverride = null)
    {
        ArgumentNullException.ThrowIfNull(app);

        var modHost = app.Services.GetService<ServerModHost>();
        var baseRepo = modHost?.ActiveRepository ?? app.Services.GetService<GameDataRepository>();
        IncidentSnapshotBuilder.BindRuntimeServices(baseRepo, modHost);

        app.MapGet("/api/diagnostics/incident-snapshot", async (HttpContext ctx) =>
        {
            var accounts = app.Services.GetService<AccountStore>();
            var plannerSessions = app.Services.GetService<PlannerSessionStore>();
            var sessions = app.Services.GetService<SessionStore>();
            var ghostPool = app.Services.GetService<PvpGhostPool>();
            var liveModHost = app.Services.GetService<ServerModHost>();
            var liveRepo = liveModHost?.ActiveRepository ?? app.Services.GetService<GameDataRepository>();
            var errorRing = app.Services.GetService<DiagnosticsRingBuffer>();
            var persistence = app.Services.GetService<Persistence>();

            // 1. 严格鉴权与多租户隔离（回环免密 + Bearer 优先 + 非回环必鉴权）
            if (!TryResolveCaller(ctx, accounts, plannerSessions, out string? accountId, out bool isLoopback, out IResult? authErr))
            {
                return authErr!;
            }

            // 2. 解析查询参数
            string formatRaw = ctx.Request.Query["format"].ToString().Trim();
            bool wantText = string.Equals(formatRaw, "text", StringComparison.OrdinalIgnoreCase)
                || string.Equals(formatRaw, "txt", StringComparison.OrdinalIgnoreCase);

            int combatsLimit = IncidentSnapshotBuilder.DefaultRecentCombatsLimit;
            if (int.TryParse(ctx.Request.Query["combats"], out int parsedCombats))
                combatsLimit = Math.Clamp(parsedCombats, 0, RecentCombatDiagStore.MaxRecentCombats);

            int flightLimit = IncidentSnapshotBuilder.DefaultFlightEventsLimit;
            if (int.TryParse(ctx.Request.Query["flightLimit"], out int parsedFlight))
                flightLimit = Math.Clamp(parsedFlight, 0, 100);

            int maxBytes = IncidentSnapshotBuilder.DefaultTextMaxBytes;
            if (int.TryParse(ctx.Request.Query["maxBytes"], out int parsedMaxBytes))
                maxBytes = Math.Clamp(parsedMaxBytes, 4096, IncidentSnapshotBuilder.HardMaxTextBytes);

            // 3. 定位当前活跃对局（安全加锁读取，超时或失败绝不阻断 20 盘历史战斗与基础诊断返回）
            Session? session = null;
            if (sessions != null && !string.IsNullOrWhiteSpace(accountId))
            {
                session = FindSessionForAccount(sessions, accountId);
            }
            else if (sessions != null && isLoopback)
            {
                session = sessions.All
                    .OrderByDescending(s => s.LastCommandAt)
                    .FirstOrDefault();
            }

            // 非回环多租户必须限定 accountHashScope；直连回环单机允许查本机全部最近 20 盘战斗
            string? accountHashScope = !isLoopback && !string.IsNullOrWhiteSpace(accountId)
                ? DiagnosticsRedactor.HashIdentifierShort(accountId)
                : null;

            IncidentSnapshotBuilder.IncidentSnapshotDto snapshot;
            if (session != null)
            {
                bool enteredGate = false;
                try
                {
                    enteredGate = await session.Gate.WaitAsync(1500, ctx.RequestAborted).ConfigureAwait(false);
                    var handle = enteredGate ? SessionRegistry.Get(session.Sid) : null;
                    var runRepo = handle?.Engine?.ActiveRepository ?? liveRepo;
                    snapshot = IncidentSnapshotBuilder.BuildSnapshot(
                        activeRun: handle?.Run,
                        activeSession: session,
                        repo: runRepo,
                        modHost: liveModHost,
                        ghostPool: ghostPool,
                        errorRing: errorRing,
                        flightRecorder: FlightRecorderService.Current,
                        persistence: persistence,
                        serverStartTimestamp: EndpointMappedTimestamp,
                        maxCombats: combatsLimit,
                        maxFlightEvents: flightLimit,
                        accountHashScope: accountHashScope,
                        combatStoreOverride: combatStoreOverride);
                }
                catch (OperationCanceledException)
                {
                    return Results.Empty;
                }
                finally
                {
                    if (enteredGate)
                    {
                        try { session.Gate.Release(); } catch (ObjectDisposedException) { }
                    }
                }
            }
            else
            {
                // 本机回环若未通过 SessionStore 登记但 SessionRegistry 存在单测/单机句柄，安全兜底读取
                var fallbackHandle = isLoopback ? SessionRegistry.TryGetSingleOrLatest() : null;
                snapshot = IncidentSnapshotBuilder.BuildSnapshot(
                    activeRun: fallbackHandle?.Run,
                    activeSession: null,
                    repo: fallbackHandle?.Engine?.ActiveRepository ?? liveRepo,
                    modHost: liveModHost,
                    ghostPool: ghostPool,
                    errorRing: errorRing,
                    flightRecorder: FlightRecorderService.Current,
                    persistence: persistence,
                    serverStartTimestamp: EndpointMappedTimestamp,
                    maxCombats: combatsLimit,
                    maxFlightEvents: flightLimit,
                    accountHashScope: accountHashScope,
                    combatStoreOverride: combatStoreOverride);
            }

            ctx.Response.Headers[HeaderNames.CacheControl] = "no-store";
            if (wantText)
            {
                string text = IncidentSnapshotBuilder.RenderCompactText(snapshot, maxBytes);
                return Results.Text(text, "text/plain; charset=utf-8");
            }

            string safeJson = IncidentSnapshotBuilder.RenderSafeJson(snapshot);
            return Results.Text(safeJson, "application/json; charset=utf-8");
        });
    }

    private static bool TryResolveCaller(
        HttpContext ctx,
        AccountStore? accounts,
        PlannerSessionStore? plannerSessions,
        out string? accountId,
        out bool isLoopback,
        out IResult? errorResult)
    {
        accountId = null;
        errorResult = null;
        isLoopback = IsDirectLoopbackRequest(ctx);

        // 1. Authorization: Bearer 永远最高权威（若携带且无效，立即 401 绝不降级）
        string authHeader = ctx.Request.Headers["Authorization"].ToString().Trim();
        if (!string.IsNullOrEmpty(authHeader))
        {
            if (accounts != null)
            {
                var acc = accounts.FindByAccessToken(authHeader);
                if (acc != null)
                {
                    accountId = acc.AccountId.ToString("N");
                    return true;
                }
            }
            errorResult = BuildAuthError("INVALID_TOKEN", "登录令牌无效或已过期，请重新登录。");
            return false;
        }

        // 2. X-Planner-Session
        string plannerToken = ctx.Request.Headers["X-Planner-Session"].ToString().Trim();
        if (!string.IsNullOrEmpty(plannerToken))
        {
            if (accounts != null && plannerSessions != null)
            {
                var pAuth = plannerSessions.ResolveAuth(ctx, accounts);
                if (pAuth.IsAuthenticated && pAuth.Principal != null)
                {
                    accountId = pAuth.Principal.AccountId;
                    return true;
                }
            }
            errorResult = BuildAuthError("INVALID_PLANNER_SESSION", "会话凭证无效或已过期，请重新登录。");
            return false;
        }

        // 3. 本机直连回环免密（单机桌面/安卓本机引擎直连）
        if (isLoopback)
        {
            if (accounts != null)
            {
                string claimedAid = ctx.Request.Headers["X-Account-Id"].ToString().Trim();
                if (string.IsNullOrEmpty(claimedAid))
                    claimedAid = ctx.Request.Headers["aid"].ToString().Trim();
                if (!string.IsNullOrEmpty(claimedAid))
                {
                    var byId = accounts.FindByAccountId(claimedAid);
                    if (byId != null && !byId.HasSecretProtection)
                    {
                        accountId = byId.AccountId.ToString("N");
                        return true;
                    }
                }

                string? rawUsername = CustomRuleEndpoints.ResolveUsernameFromHeaders(ctx);
                if (!string.IsNullOrEmpty(rawUsername))
                {
                    var byName = accounts.FindByUsername(AccountStore.NormalizeName(rawUsername));
                    if (byName != null && !byName.HasSecretProtection)
                    {
                        accountId = byName.AccountId.ToString("N");
                        return true;
                    }
                }
            }
            return true;
        }

        // 4. 非回环无凭证一律拒绝
        errorResult = BuildAuthError("AUTH_REQUIRED", "远程获取实战诊断快照需要有效登录令牌（Bearer Token）。");
        return false;
    }

    private static bool IsDirectLoopbackRequest(HttpContext ctx)
    {
        if (ctx.Request.Headers.ContainsKey("X-Forwarded-For") || ctx.Request.Headers.ContainsKey("X-Real-IP"))
            return false;
        var remoteIp = ctx.Connection.RemoteIpAddress;
        return remoteIp == null || IPAddress.IsLoopback(remoteIp);
    }

    private static Session? FindSessionForAccount(SessionStore sessions, string accountId)
    {
        if (Guid.TryParse(accountId, out var parsed))
        {
            return sessions.GetByAccount(parsed.ToString("N"))
                ?? sessions.GetByAccount(parsed.ToString("D"));
        }
        return sessions.GetByAccount(accountId);
    }

    private static IResult BuildAuthError(string code, string messageZh) => Results.Json(new
    {
        ok = false,
        code,
        error = messageZh,
    }, ErrorJsonOpts, statusCode: StatusCodes.Status401Unauthorized);
}
