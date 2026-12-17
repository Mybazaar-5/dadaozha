using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using BazaarCore.Data;
using BazaarServer.Accounts;
using BazaarServer.Planner;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace BazaarServer.Advisor;

/// <summary>
/// 局内军师分析与实时伴生 HTTP / SSE 端点（严格对齐全栈冻结契约 #6）：
/// - 统一走 <see cref="PlannerSessionStore.ResolveAuth"/> 鉴权，同时兼容 PC `Authorization: Bearer ...`
///   与手机/Web `X-Planner-Session: pln_...`；
/// - 暴露 4 个端点：
///   1) `GET /api/advisor/state`
///   2) `GET /api/advisor/events`（SSE，首次立刻推送当前 state，随后监听变更通知与 400ms 轻量指纹探测，15s 心跳）
///   3) `POST /api/advisor/monster-more`（50→100→200→500 上限 500 场无损追加采样）
///   4) `POST /api/advisor/preview`（商店/技能/融合升阶/附魔/事件第 4 紫红预览曲线与带符号差值）
/// </summary>
public static class AdvisorEndpoints
{
    public const int MaxRequestBodyBytes = 32 * 1024;
    /// <summary>真事件驱动下的低频安全兜底巡检周期（日常变更由 NotifyAccountUpdated 毫秒级唤醒，静默期仅做 O(1) 无锁 StateVersion 校验）。</summary>
    public static readonly TimeSpan SsePollInterval = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan SseHeartbeatInterval = TimeSpan.FromSeconds(15);

    private static readonly byte[] HeartbeatFrameBytes = Encoding.UTF8.GetBytes(": heartbeat\n\n");

    public static readonly JsonSerializerOptions AdvisorJsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DictionaryKeyPolicy = null,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>注册全部 `/api/advisor/*` 端点（兼容 `AdvisorEndpoints.Map(app)` 调用风格）。</summary>
    public static void Map(WebApplication app) => app.MapAdvisorEndpoints();

    /// <summary>注册全部 `/api/advisor/*` 端点。</summary>
    public static void MapAdvisorEndpoints(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var accounts = app.Services.GetRequiredService<AccountStore>();
        var plannerSessions = app.Services.GetRequiredService<PlannerSessionStore>();
        var advisor = app.Services.GetRequiredService<AdvisorService>();

        // ── 1. GET /api/advisor/state ─────────────────────────────────────────
        app.MapGet("/api/advisor/state", async (HttpContext ctx) =>
        {
            var auth = plannerSessions.ResolveAuth(ctx, accounts);
            if (!auth.IsAuthenticated || auth.Principal == null)
                return AuthError(auth);

            int? targetDummyHealth = TryParseOptionalPositiveInt(ctx.Request.Query["targetDummyHealth"].FirstOrDefault());

            try
            {
                var state = await advisor.GetStateAsync(
                    auth.Principal.AccountId,
                    targetDummyHealth,
                    ctx.RequestAborted);
                return Results.Json(state, AdvisorJsonOpts);
            }
            catch (OperationCanceledException) when (!ctx.RequestAborted.IsCancellationRequested)
            {
                return JsonError(
                    StatusCodes.Status409Conflict,
                    "SUPERSEDED",
                    "已有更新的分析请求，本次分析已自动取消。");
            }
            catch (OperationCanceledException)
            {
                return Results.Empty;
            }
        });

        // ── 2. GET /api/advisor/events（SSE 实时伴生推送） ────────────────────
        app.MapGet("/api/advisor/events", async (HttpContext ctx) =>
        {
            var auth = plannerSessions.ResolveAuth(ctx, accounts);
            if (!auth.IsAuthenticated || auth.Principal == null)
            {
                await WriteAuthErrorDirectlyAsync(ctx, auth);
                return;
            }

            string accountId = auth.Principal.AccountId;
            int? targetDummyHealth = TryParseOptionalPositiveInt(ctx.Request.Query["targetDummyHealth"].FirstOrDefault());
            var ct = ctx.RequestAborted;

            ctx.Response.StatusCode = StatusCodes.Status200OK;
            ctx.Response.ContentType = "text/event-stream; charset=utf-8";
            ctx.Response.Headers["Cache-Control"] = "no-cache, no-store";
            ctx.Response.Headers["Connection"] = "keep-alive";
            ctx.Response.Headers["X-Accel-Buffering"] = "no";
            ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";

            var (notifyReader, unsubscribe) = advisor.SubscribeAccountUpdates(accountId);
            try
            {
                string? lastQuickVersion = null;
                string? lastSentFingerprint = null;
                DateTime lastWriteUtc = DateTime.UtcNow;

                // 首次连接立刻推送当前 state
                try
                {
                    lastQuickVersion = advisor.PeekQuickStateVersionFast(accountId, targetDummyHealth);
                    var initialState = await advisor.GetStateAsync(accountId, targetDummyHealth, ct);
                    await WriteSseStateFrameAsync(ctx.Response, initialState, ct);
                    lastSentFingerprint = initialState.Fingerprint;
                    lastWriteUtc = DateTime.UtcNow;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    // 若首次恰逢同账号悬停预览抢占，先发一条心跳保活，下一次通知或兜底周期立即补推
                    lastQuickVersion = null;
                    await WriteSseHeartbeatFrameAsync(ctx.Response, ct);
                    lastWriteUtc = DateTime.UtcNow;
                }

                while (!ct.IsCancellationRequested)
                {
                    using (var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    {
                        waitCts.CancelAfter(SsePollInterval);
                        try
                        {
                            if (await notifyReader.WaitToReadAsync(waitCts.Token))
                            {
                                while (notifyReader.TryRead(out _)) { }
                            }
                        }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                        {
                            // 低频兜底巡检到期（用于 15s 心跳与无锁版本校验）
                        }
                    }

                    if (ct.IsCancellationRequested)
                        break;

                    // O(1) 无锁快速版本比对：无状态变更时绝不获取 session.Gate、绝不深拷贝盘面或计算 SHA-256
                    string quickVersion = advisor.PeekQuickStateVersionFast(accountId, targetDummyHealth);
                    bool changed = lastQuickVersion == null
                        || !string.Equals(quickVersion, lastQuickVersion, StringComparison.Ordinal);

                    if (changed)
                    {
                        try
                        {
                            var state = await advisor.GetStateAsync(accountId, targetDummyHealth, ct);
                            lastQuickVersion = quickVersion;

                            if (!string.Equals(state.Fingerprint, lastSentFingerprint, StringComparison.Ordinal))
                            {
                                await WriteSseStateFrameAsync(ctx.Response, state, ct);
                                lastSentFingerprint = state.Fingerprint;
                                lastWriteUtc = DateTime.UtcNow;
                                continue;
                            }
                        }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                        {
                            // 被同账号更新的请求（如悬停预览）打断时不掉线，留待下一轮补推
                        }
                    }

                    if (DateTime.UtcNow - lastWriteUtc >= SseHeartbeatInterval)
                    {
                        await WriteSseHeartbeatFrameAsync(ctx.Response, ct);
                        lastWriteUtc = DateTime.UtcNow;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // 客户端主动断开 SSE
            }
            catch (IOException)
            {
                // 传输连接中断
            }
            finally
            {
                unsubscribe();
            }
        });

        // ── 3. POST /api/advisor/monster-more ─────────────────────────────────
        app.MapPost("/api/advisor/monster-more", async (HttpContext ctx) =>
        {
            var auth = plannerSessions.ResolveAuth(ctx, accounts);
            if (!auth.IsAuthenticated || auth.Principal == null)
                return AuthError(auth);

            var (ok, errResult, req) = await ReadJsonModelAsync<AdvisorMonsterMoreRequest>(ctx, MaxRequestBodyBytes);
            if (!ok) return errResult!;

            try
            {
                var (status, resp) = await advisor.ExpandMonsterSamplesAsync(
                    auth.Principal.AccountId,
                    req,
                    ctx.RequestAborted);
                return Results.Json(resp, AdvisorJsonOpts, statusCode: status);
            }
            catch (OperationCanceledException) when (!ctx.RequestAborted.IsCancellationRequested)
            {
                return JsonError(
                    StatusCodes.Status409Conflict,
                    "SUPERSEDED",
                    "已有更新的分析请求，本次追加采样已自动取消。");
            }
            catch (OperationCanceledException)
            {
                return Results.Empty;
            }
        });

        // ── 4. POST /api/advisor/preview ──────────────────────────────────────
        app.MapPost("/api/advisor/preview", async (HttpContext ctx) =>
        {
            var auth = plannerSessions.ResolveAuth(ctx, accounts);
            if (!auth.IsAuthenticated || auth.Principal == null)
                return AuthError(auth);

            var (ok, errResult, req) = await ReadJsonModelAsync<AdvisorPreviewRequest>(ctx, MaxRequestBodyBytes);
            if (!ok) return errResult!;

            try
            {
                var (status, resp) = await advisor.AnalyzePreviewAsync(
                    auth.Principal.AccountId,
                    req,
                    ctx.RequestAborted);
                return Results.Json(resp, AdvisorJsonOpts, statusCode: status);
            }
            catch (OperationCanceledException) when (!ctx.RequestAborted.IsCancellationRequested)
            {
                return JsonError(
                    StatusCodes.Status409Conflict,
                    "SUPERSEDED",
                    "已有更新的预览请求，本次预览已自动取消。");
            }
            catch (OperationCanceledException)
            {
                return Results.Empty;
            }
        });

        // ── 5. GET /api/advisor/card-enchantments（PC + 安卓共享全附魔中文效果一览）────
        app.MapGet("/api/advisor/card-enchantments", (HttpContext ctx) =>
        {
            var auth = plannerSessions.ResolveAuth(ctx, accounts);
            if (!auth.IsAuthenticated || auth.Principal == null)
                return AuthError(auth);

            string? templateId = ctx.Request.Query["templateId"].FirstOrDefault();
            string? tier = ctx.Request.Query["tier"].FirstOrDefault();
            var fallbackRepo = app.Services.GetService<GameDataRepository>();
            var (status, resp) = advisor.GetCardEnchantments(
                auth.Principal.AccountId,
                templateId,
                tier,
                fallbackRepo);
            return Results.Json(resp, AdvisorJsonOpts, statusCode: status);
        });

        // ── 6. GET /api/advisor/encounter-preview（PC + 安卓共享非战斗奇遇/祭坛只读预览）────
        app.MapGet("/api/advisor/encounter-preview", (HttpContext ctx) =>
        {
            var auth = plannerSessions.ResolveAuth(ctx, accounts);
            if (!auth.IsAuthenticated || auth.Principal == null)
                return AuthError(auth);

            string? templateId = ctx.Request.Query["templateId"].FirstOrDefault();
            var fallbackRepo = app.Services.GetService<GameDataRepository>();
            var (status, resp) = advisor.GetEncounterPreview(
                auth.Principal.AccountId,
                templateId,
                fallbackRepo);
            return Results.Json(resp, AdvisorJsonOpts, statusCode: status);
        });
    }

    private static async Task WriteSseStateFrameAsync(HttpResponse response, AdvisorStateDto state, CancellationToken ct)
    {
        string json = JsonSerializer.Serialize(state, AdvisorJsonOpts);
        byte[] payload = Encoding.UTF8.GetBytes($"event: state\ndata: {json}\n\n");
        await response.Body.WriteAsync(payload, ct);
        await response.Body.FlushAsync(ct);
    }

    private static async Task WriteSseHeartbeatFrameAsync(HttpResponse response, CancellationToken ct)
    {
        await response.Body.WriteAsync(HeartbeatFrameBytes, ct);
        await response.Body.FlushAsync(ct);
    }

    private static int? TryParseOptionalPositiveInt(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return int.TryParse(raw.Trim(), out int val) && val > 0 ? val : null;
    }

    private static IResult AuthError(PlannerAuthResolution auth)
        => JsonError(
            auth.FailureStatusCode > 0 ? auth.FailureStatusCode : StatusCodes.Status401Unauthorized,
            string.IsNullOrWhiteSpace(auth.ErrorCode) ? "AUTH_REQUIRED" : auth.ErrorCode!,
            string.IsNullOrWhiteSpace(auth.ErrorMessageZh) ? "请先登录后再访问局内军师服务。" : auth.ErrorMessageZh!);

    private static async Task WriteAuthErrorDirectlyAsync(HttpContext ctx, PlannerAuthResolution auth)
    {
        int status = auth.FailureStatusCode > 0 ? auth.FailureStatusCode : StatusCodes.Status401Unauthorized;
        string code = string.IsNullOrWhiteSpace(auth.ErrorCode) ? "AUTH_REQUIRED" : auth.ErrorCode!;
        string error = string.IsNullOrWhiteSpace(auth.ErrorMessageZh) ? "请先登录后再访问局内军师服务。" : auth.ErrorMessageZh!;

        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
        string json = JsonSerializer.Serialize(new { ok = false, code, error }, AdvisorJsonOpts);
        await ctx.Response.WriteAsync(json, Encoding.UTF8, ctx.RequestAborted);
    }

    private static IResult JsonError(int statusCode, string code, string error)
        => Results.Json(new { ok = false, code, error }, AdvisorJsonOpts, statusCode: statusCode);

    private static async Task<(bool Ok, IResult? ErrorResult, T? Model)> ReadJsonModelAsync<T>(HttpContext ctx, int maxBytes)
        where T : class
    {
        if (ctx.Request.ContentLength is long cl && cl > maxBytes)
            return (false, JsonError(StatusCodes.Status413PayloadTooLarge, "PAYLOAD_TOO_LARGE", "请求体过大。"), null);

        using var ms = new MemoryStream();
        byte[] buffer = new byte[4096];
        int total = 0;
        while (true)
        {
            int read = await ctx.Request.Body.ReadAsync(buffer, ctx.RequestAborted);
            if (read <= 0) break;
            total += read;
            if (total > maxBytes)
                return (false, JsonError(StatusCodes.Status413PayloadTooLarge, "PAYLOAD_TOO_LARGE", "请求体过大。"), null);
            ms.Write(buffer, 0, read);
        }

        if (total == 0)
            return (false, JsonError(StatusCodes.Status400BadRequest, "BAD_REQUEST", "请求体不能为空。"), null);

        try
        {
            var model = JsonSerializer.Deserialize<T>(ms.ToArray(), AdvisorJsonOpts);
            if (model == null)
                return (false, JsonError(StatusCodes.Status400BadRequest, "BAD_REQUEST", "请求体格式无效。"), null);
            return (true, null, model);
        }
        catch (JsonException)
        {
            return (false, JsonError(StatusCodes.Status400BadRequest, "BAD_JSON", "JSON 格式无效，请检查字段类型与语法。"), null);
        }
    }
}
