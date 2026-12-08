using System.Text;
using System.Text.Json;
using BazaarServer.Accounts;
using BazaarServer.Mods;
using BazaarServer.Planner;
using BazaarServer.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Net.Http.Headers;

namespace BazaarServer.Reports;

/// <summary>
/// 整局离线交互式 HTML 复盘书 REST 端点（对齐 Wave 2 全栈冻结契约）：
/// - GET /api/runs/reports/mine?limit=30
/// - GET /api/runs/{runId}/report
/// - GET /api/runs/{runId}/report.html（支持 ?download=1）
/// 统一使用 PlannerSessionStore.ResolveAuth 鉴权，并严格校验 runId 归属当前登录账号。
/// </summary>
public static class RunReportEndpoints
{
    /// <summary>
    /// 面向单文件零外链离线复盘书的专属 CSP：
    /// 允许内联脚本/样式与 data:/blob: 图片（用于离线交互与本地 Canvas 导出 PNG 长图），
    /// 禁止一切外联资源（connect-src/default-src 'none'），并允许同源 /planner 嵌入 iframe 预览。
    /// </summary>
    public const string ReportHtmlCspHeader =
        "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; img-src data: blob:; connect-src 'none'; object-src 'none'; base-uri 'none'; frame-ancestors 'self'";

    /// <summary>注册全部复盘书端点（兼容 RunReportEndpoints.Map(app) 调用风格）。</summary>
    public static void Map(WebApplication app) => app.MapRunReportEndpoints();

    /// <summary>注册全部复盘书端点（兼容 app.MapRunReportEndpoints() 扩展方法风格）。</summary>
    public static void MapRunReportEndpoints(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var accounts = app.Services.GetRequiredService<AccountStore>();
        var plannerSessions = app.Services.GetRequiredService<PlannerSessionStore>();
        var db = app.Services.GetRequiredService<Persistence>();
        var modHost = app.Services.GetRequiredService<ServerModHost>();

        // 1. 查询当前账号近期可复盘对局列表
        app.MapGet("/api/runs/reports/mine", async (HttpContext ctx) =>
        {
            var auth = plannerSessions.ResolveAuth(ctx, accounts);
            if (!auth.IsAuthenticated || auth.Principal == null)
            {
                await WriteAuthFailureAsync(ctx, auth);
                return;
            }

            int limit = 30;
            string rawLimit = ctx.Request.Query["limit"].ToString().Trim();
            if (!string.IsNullOrEmpty(rawLimit) && int.TryParse(rawLimit, out int parsedLimit))
                limit = Math.Clamp(parsedLimit, 1, 100);

            var rows = db.ListAccountRunsForReports(auth.Principal.AccountId, limit);
            var payload = RunReportBuilder.BuildRunListResponse(rows);
            await WriteJsonAsync(ctx, StatusCodes.Status200OK, payload);
        });

        // 2. 获取指定对局完整复盘 JSON 数据
        app.MapGet("/api/runs/{runId}/report", async (HttpContext ctx, string runId) =>
        {
            var (ok, ownedRun) = await AuthorizeAndLoadOwnedRunAsync(ctx, runId, plannerSessions, accounts, db);
            if (!ok || ownedRun == null)
                return;

            var report = RunReportBuilder.BuildRunReport(ownedRun, db, modHost);
            await WriteJsonAsync(ctx, StatusCodes.Status200OK, report);
        });

        // 3. 获取或下载指定对局单文件零外链离线交互式 HTML 复盘书（同时支持 GET / HEAD）
        app.MapMethods("/api/runs/{runId}/report.html", new[] { HttpMethods.Get, HttpMethods.Head }, async (HttpContext ctx, string runId) =>
        {
            var (ok, ownedRun) = await AuthorizeAndLoadOwnedRunAsync(ctx, runId, plannerSessions, accounts, db);
            if (!ok || ownedRun == null)
                return;

            var report = RunReportBuilder.BuildRunReport(ownedRun, db, modHost);
            string html = RunReportBuilder.RenderStandaloneHtml(report);
            byte[] htmlBytes = Encoding.UTF8.GetBytes(html);

            ctx.Response.StatusCode = StatusCodes.Status200OK;
            ctx.Response.ContentType = "text/html; charset=utf-8";
            ctx.Response.Headers["Content-Security-Policy"] = ReportHtmlCspHeader;
            ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
            ctx.Response.Headers[HeaderNames.CacheControl] = "no-store";

            string downloadParam = ctx.Request.Query["download"].ToString().Trim();
            bool forceDownload = string.Equals(downloadParam, "1", StringComparison.OrdinalIgnoreCase)
                || string.Equals(downloadParam, "true", StringComparison.OrdinalIgnoreCase);
            if (forceDownload)
            {
                string safeId = SanitizeFilenameToken(ownedRun.RunId);
                ctx.Response.Headers[HeaderNames.ContentDisposition] =
                    $"attachment; filename=\"bazaar-report-{safeId}.html\"";
            }

            ctx.Response.ContentLength = htmlBytes.Length;
            if (HttpMethods.IsHead(ctx.Request.Method))
                return;

            await ctx.Response.Body.WriteAsync(htmlBytes, ctx.RequestAborted);
        });
    }

    private static async Task<(bool Ok, Persistence.RunRow? Run)> AuthorizeAndLoadOwnedRunAsync(
        HttpContext ctx,
        string? runId,
        PlannerSessionStore plannerSessions,
        AccountStore accounts,
        Persistence db)
    {
        var auth = plannerSessions.ResolveAuth(ctx, accounts);
        if (!auth.IsAuthenticated || auth.Principal == null)
        {
            await WriteAuthFailureAsync(ctx, auth);
            return (false, null);
        }

        string trimmedRunId = (runId ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmedRunId) || trimmedRunId.Length > 128)
        {
            await WriteErrorAsync(ctx, StatusCodes.Status400BadRequest, "INVALID_RUN_ID", "无效的对局 ID");
            return (false, null);
        }

        var owned = db.LoadRunForAccount(trimmedRunId, auth.Principal.AccountId);
        if (owned != null)
            return (true, owned);

        // 区分对局不存在与越权访问他人对局
        if (db.LoadRun(trimmedRunId) != null)
        {
            await WriteErrorAsync(ctx, StatusCodes.Status403Forbidden, "FORBIDDEN", "无权查看他人对局复盘书");
            return (false, null);
        }

        await WriteErrorAsync(ctx, StatusCodes.Status404NotFound, "RUN_NOT_FOUND", "未找到该对局记录");
        return (false, null);
    }

    private static string SanitizeFilenameToken(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "run";

        var sb = new StringBuilder(Math.Min(raw.Length, 64));
        foreach (char ch in raw)
        {
            if ((ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9') || ch == '-' || ch == '_')
            {
                sb.Append(ch);
                if (sb.Length >= 64) break;
            }
        }
        return sb.Length > 0 ? sb.ToString() : "run";
    }

    private static Task WriteAuthFailureAsync(HttpContext ctx, PlannerAuthResolution auth)
    {
        int status = auth.FailureStatusCode > 0 ? auth.FailureStatusCode : StatusCodes.Status401Unauthorized;
        string code = string.IsNullOrWhiteSpace(auth.ErrorCode) ? "AUTH_REQUIRED" : auth.ErrorCode;
        string message = string.IsNullOrWhiteSpace(auth.ErrorMessageZh) ? "请先登录后再访问复盘书" : auth.ErrorMessageZh;
        return WriteErrorAsync(ctx, status, code, message);
    }

    private static Task WriteErrorAsync(HttpContext ctx, int statusCode, string code, string error)
        => WriteJsonAsync(ctx, statusCode, new { code, error });

    private static async Task WriteJsonAsync<T>(HttpContext ctx, int statusCode, T payload)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(payload, RunReportBuilder.ReportJsonOpts);
        ctx.Response.StatusCode = statusCode;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
        ctx.Response.Headers[HeaderNames.CacheControl] = "no-store";
        ctx.Response.ContentLength = bytes.Length;
        if (!HttpMethods.IsHead(ctx.Request.Method))
            await ctx.Response.Body.WriteAsync(bytes, ctx.RequestAborted);
    }
}
