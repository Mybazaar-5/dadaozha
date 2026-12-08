using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using BazaarServer.Accounts;
using BazaarServer.Planner;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace BazaarServer.Arena;

/// <summary>
/// 极简 3D 竞技场 REST 端点（严格对齐协议契约）：
/// - GET    /api/arena/sources   聚合当前活跃局、近期历史对局与 /planner 编排方案
/// - POST   /api/arena/simulate  1v1 / 1vN 数值多场模拟（默认 100 场，上限 200 场）
/// - POST   /api/arena/launch-3d 装载 1v1 / 1vN 3D 竞技场队列（三禁隔离、绝不顶档）
/// - GET    /api/arena/active    查询当前 3D 竞技场队列状态
/// - DELETE /api/arena/active    取消当前 3D 竞技场队列（绝不触碰普通/排位局）
/// 全部端点统一复用 PlannerSessionStore.ResolveAuth（同时兼容游戏 Bearer 与 Web 端 X-Planner-Session，支持 PC + 安卓浏览器）。
/// </summary>
public static class ArenaEndpoints
{
    public const int MaxArenaBodyBytes = 512 * 1024;

    public static readonly JsonSerializerOptions ArenaJsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DictionaryKeyPolicy = null,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>注册全部 `/api/arena/*` 端点（兼容 `ArenaEndpoints.Map(app)` 调用风格）。</summary>
    public static void Map(WebApplication app) => app.MapArenaEndpoints();

    /// <summary>注册全部 `/api/arena/*` 端点。</summary>
    public static void MapArenaEndpoints(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var accounts = app.Services.GetRequiredService<AccountStore>();
        var plannerSessions = app.Services.GetRequiredService<PlannerSessionStore>();
        var arenaService = app.Services.GetRequiredService<ArenaDuelService>();

        // 1. GET /api/arena/sources —— 聚合当前活跃局、历史对局各天与 /planner 编排方案
        app.MapGet("/api/arena/sources", async (HttpContext ctx) =>
        {
            ApplyNoStoreHeaders(ctx);
            var auth = plannerSessions.ResolveAuth(ctx, accounts);
            if (!auth.IsAuthenticated || auth.Principal == null)
                return JsonError(auth.FailureStatusCode, auth.ErrorCode ?? "AUTH_REQUIRED", auth.ErrorMessageZh ?? "请先登录后再访问竞技场。");

            try
            {
                var result = await arenaService.GetSourcesAsync(auth.Principal.AccountId, ctx.RequestAborted);
                return Results.Json(result, ArenaJsonOpts);
            }
            catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested)
            {
                return Results.StatusCode(499);
            }
        });

        // 2. POST /api/arena/simulate —— 1v1 / 1vN 多场战斗数值模拟与对比曲线
        app.MapPost("/api/arena/simulate", async (HttpContext ctx) =>
        {
            ApplyNoStoreHeaders(ctx);
            var auth = plannerSessions.ResolveAuth(ctx, accounts);
            if (!auth.IsAuthenticated || auth.Principal == null)
                return JsonError(auth.FailureStatusCode, auth.ErrorCode ?? "AUTH_REQUIRED", auth.ErrorMessageZh ?? "请先登录后再运行竞技场模拟。");

            var (readOk, readErr, req) = await ReadJsonAsync<ArenaSimulateRequest>(ctx, MaxArenaBodyBytes);
            if (!readOk || req == null)
                return readErr ?? JsonError(StatusCodes.Status400BadRequest, "INVALID_JSON", "请求体格式无效，请提供合法的 JSON 对象。");

            try
            {
                var op = await arenaService.SimulateAsync(auth.Principal.AccountId, req, ctx.RequestAborted);
                if (!op.Ok || op.Data == null)
                    return JsonError(op.HttpStatus, op.ErrorCode ?? "ARENA_SIMULATE_FAILED", op.ErrorMessage ?? "竞技场模拟失败。");

                return Results.Json(op.Data, ArenaJsonOpts);
            }
            catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested)
            {
                return Results.StatusCode(499);
            }
        });

        // 3. POST /api/arena/launch-3d —— 装载 3D 竞技场车轮连播队列（PC + 安卓原生通用，三禁隔离绝不顶档）
        app.MapPost("/api/arena/launch-3d", async (HttpContext ctx) =>
        {
            ApplyNoStoreHeaders(ctx);
            var auth = plannerSessions.ResolveAuth(ctx, accounts);
            if (!auth.IsAuthenticated || auth.Principal == null)
                return JsonError(auth.FailureStatusCode, auth.ErrorCode ?? "AUTH_REQUIRED", auth.ErrorMessageZh ?? "请先登录后再发起 3D 对战。");

            var (readOk, readErr, req) = await ReadJsonAsync<ArenaLaunch3DRequest>(ctx, MaxArenaBodyBytes);
            if (!readOk || req == null)
                return readErr ?? JsonError(StatusCodes.Status400BadRequest, "INVALID_JSON", "请求体格式无效，请提供合法的 JSON 对象。");

            var op = arenaService.Launch3D(auth.Principal.AccountId, auth.Principal.Username, req);
            if (!op.Ok || op.Data == null)
                return JsonError(op.HttpStatus, op.ErrorCode ?? "ARENA_LAUNCH_FAILED", op.ErrorMessage ?? "装载 3D 竞技场队列失败。");

            return Results.Json(op.Data, ArenaJsonOpts);
        });

        // 4. GET /api/arena/active —— 查询当前 3D 竞技场待执行/进行中队列状态
        app.MapGet("/api/arena/active", (HttpContext ctx) =>
        {
            ApplyNoStoreHeaders(ctx);
            var auth = plannerSessions.ResolveAuth(ctx, accounts);
            if (!auth.IsAuthenticated || auth.Principal == null)
                return JsonError(auth.FailureStatusCode, auth.ErrorCode ?? "AUTH_REQUIRED", auth.ErrorMessageZh ?? "请先登录后再查询竞技场状态。");

            var status = arenaService.GetActiveStatus(auth.Principal.AccountId);
            return Results.Json(status, ArenaJsonOpts);
        });

        // 5. DELETE /api/arena/active —— 取消当前 3D 竞技场队列（绝不触碰任何普通/排位对局）
        app.MapDelete("/api/arena/active", (HttpContext ctx) =>
        {
            ApplyNoStoreHeaders(ctx);
            var auth = plannerSessions.ResolveAuth(ctx, accounts);
            if (!auth.IsAuthenticated || auth.Principal == null)
                return JsonError(auth.FailureStatusCode, auth.ErrorCode ?? "AUTH_REQUIRED", auth.ErrorMessageZh ?? "请先登录后再取消竞技场队列。");

            bool removed = arenaService.CancelActive(auth.Principal.AccountId);
            return Results.Json(new
            {
                ok = true,
                removed,
                message = removed
                    ? "已取消当前 3D 竞技场队列，原有普通/排位对局存档完好保留。"
                    : "当前没有待执行的 3D 竞技场队列。",
            }, ArenaJsonOpts);
        });
    }

    private static void ApplyNoStoreHeaders(HttpContext ctx)
    {
        ctx.Response.Headers["Cache-Control"] = "no-store";
        ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
    }

    private static IResult JsonError(int statusCode, string code, string message)
    {
        int effectiveStatus = statusCode >= 400 && statusCode <= 599
            ? statusCode
            : StatusCodes.Status400BadRequest;
        return Results.Json(new
        {
            ok = false,
            error = message,
            code = string.IsNullOrWhiteSpace(code) ? "ARENA_ERROR" : code,
        }, ArenaJsonOpts, statusCode: effectiveStatus);
    }

    private static async Task<(bool Ok, IResult? Error, T? Value)> ReadJsonAsync<T>(HttpContext ctx, int maxBytes)
        where T : class
    {
        if (ctx.Request.ContentLength is > 0 && ctx.Request.ContentLength.Value > maxBytes)
        {
            return (false, JsonError(
                StatusCodes.Status413PayloadTooLarge,
                "PAYLOAD_TOO_LARGE",
                $"请求体过大（上限 {maxBytes / 1024} KB）。"), null);
        }

        using var ms = new MemoryStream();
        byte[] buffer = new byte[Math.Min(16384, maxBytes)];
        long total = 0;
        while (true)
        {
            int n = await ctx.Request.Body.ReadAsync(buffer, ctx.RequestAborted);
            if (n <= 0)
                break;
            total += n;
            if (total > maxBytes)
            {
                return (false, JsonError(
                    StatusCodes.Status413PayloadTooLarge,
                    "PAYLOAD_TOO_LARGE",
                    $"请求体过大（上限 {maxBytes / 1024} KB）。"), null);
            }
            ms.Write(buffer, 0, n);
        }

        if (total == 0)
        {
            return (false, JsonError(
                StatusCodes.Status400BadRequest,
                "EMPTY_BODY",
                "请求体不能为空。"), null);
        }

        ms.Position = 0;
        try
        {
            var value = await JsonSerializer.DeserializeAsync<T>(ms, ArenaJsonOpts, ctx.RequestAborted);
            if (value == null)
            {
                return (false, JsonError(
                    StatusCodes.Status400BadRequest,
                    "INVALID_JSON",
                    "请求体 JSON 不能为空对象。"), null);
            }
            return (true, null, value);
        }
        catch (JsonException)
        {
            return (false, JsonError(
                StatusCodes.Status400BadRequest,
                "INVALID_JSON",
                "请求体 JSON 格式不正确，请检查字段类型。"), null);
        }
    }
}
